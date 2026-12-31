// Function hooking, namecall interception and thread tagging.
//
// These need Luau's internal object layout rather than only its public API, which is
// why they live apart from luauhost.cpp. Nothing here is a Roblox engine detail - it is
// all plain Luau - so it is available to the emulator simply because the VM is linked
// statically.
//
// What hooking actually does: a Luau function value is a `Closure`, and calling it
// dispatches on the closure's body (a Proto for a Lua closure, a C function pointer for
// a C closure). Replacing the body in place makes every existing reference to that
// function call the replacement, which is exactly what hookfunction promises.

#define LUAUHOST_BUILD 1

#include "luauhost.h"

#include "lua.h"
#include "lualib.h"

// Luau internals. Available because LuauHost statically links Luau.VM.
#include "lobject.h"
#include "lstate.h"
#include "lgc.h"
#include "lfunc.h"
#include "lstring.h"
#include "lmem.h"

#include <stdlib.h>
#include <string.h>

// ---------------------------------------------------------------------------
// thread tagging
//
// Used by checkcaller: the emulator marks the threads it creates to run user
// scripts, and every thread one of those makes inherits the mark (lh_userthread).
// ---------------------------------------------------------------------------

LH_API void LH_CALL lh_setthreaddata(lua_State* L, void* data)
{
    lua_setthreaddata(L, data);
}

LH_API void* LH_CALL lh_getthreaddata(lua_State* L)
{
    return lua_getthreaddata(L);
}

// ---------------------------------------------------------------------------
// namecall
//
// Luau dispatches `obj:Method(...)` through the __namecall metamethod when one is
// present, passing the method name out of band rather than as a string on the stack.
// lua_namecallatom retrieves it, which is all getnamecallmethod needs.
// ---------------------------------------------------------------------------

LH_API const char* LH_CALL lh_namecallatom(lua_State* L)
{
    int atom = 0;
    return lua_namecallatom(L, &atom);
}

// ---------------------------------------------------------------------------
// hooking
// ---------------------------------------------------------------------------

/// Forwards a call to the function stored in upvalue 1.
///
/// Used when a C closure is hooked with a Lua function: the closure keeps its C body
/// (its allocation shape cannot change) and that body becomes this forwarder.
static int lh_hook_forward(lua_State* L)
{
    int nargs = lua_gettop(L);

    lua_pushvalue(L, lua_upvalueindex(1));
    lua_insert(L, 1);

    // LUA_MULTRET so the hook can return any number of values.
    lua_call(L, nargs, LUA_MULTRET);

    return lua_gettop(L);
}

// Defined with the newcclosure machinery below; a clone of a wrapper has to inherit the
// wrapper's target or it would forward to nothing.
static int lh_cclosure_forward(lua_State* L);
static int lh_engine_forward(lua_State* L);
static int lh_forwardtarget(lua_State* L, int idx);

// Both forwarders keep their target in the same side table. Code that copies or rebinds one
// (a clone, a hook) treats them alike; only isexecutorclosure tells them apart.
static bool lh_isforwarder(lua_CFunction f)
{
    return f == lh_cclosure_forward || f == lh_engine_forward;
}

static int lh_cclosure_cont(lua_State* L, int status);

/// A newcclosure, as against an engine function. See lh_isexecutorcclosure for why the
/// continuation is what is compared.
static bool lh_isnewcclosure(Closure* cl)
{
    return cl->c.f == lh_cclosure_forward && cl->c.cont == lh_cclosure_cont;
}
static void lh_cclosure_bind(lua_State* L, int wrapperIdx, int targetIdx);

static Closure* lh_closure_at(lua_State* L, int idx)
{
    if (lua_type(L, idx) != LUA_TFUNCTION)
        return NULL;

    // lua_topointer returns the collectable object for a function, which is the Closure.
    return (Closure*)lua_topointer(L, idx);
}

/// Builds a new C closure with the same body and upvalues as the one at `idx`.
///
/// Luau's lua_clonefunction covers Lua closures only, so without this there is no way to
/// keep a callable copy of a C function before its body is replaced - and a hook that
/// cannot return a working original is not much use. The upvalues are pushed with the
/// public lua_getupvalue; only the body pointers need the internal layout.
///
/// Returns 1 having pushed the clone, or 0 if `idx` is not a C closure.
LH_API int32_t LH_CALL lh_clonecclosure(lua_State* L, int32_t idx)
{
    Closure* cl = lh_closure_at(L, idx);
    if (!cl || !cl->isC)
        return 0;

    int nup = cl->nupvalues;

    if (!lua_checkstack(L, nup + 1))
        return 0;

    // Capture the body before pushing anything: the stack moves, the closure does not.
    lua_CFunction f = cl->c.f;
    lua_Continuation cont = cl->c.cont;
    const char* debugname = cl->c.debugname ? getstr(cl->c.debugname) : NULL;

    int absolute = lua_absindex(L, idx);

    for (int i = 1; i <= nup; i++)
    {
        if (!lua_getupvalue(L, absolute, i))
        {
            lua_pop(L, i - 1);
            return 0;
        }
    }

    lua_pushcclosurek(L, f, debugname, nup, cont);

    // A newcclosure wrapper keeps its target in a side table keyed by the closure
    // itself, so the copy needs its own entry or calling it would find nothing.
    if (lh_isforwarder(f))
    {
        if (lh_forwardtarget(L, absolute))
        {
            lh_cclosure_bind(L, -2, -1);
            lua_pop(L, 1);
        }
    }

    return 1;
}

// ---------------------------------------------------------------------------
// newcclosure
//
// sUNC requires the wrapper to be a genuine C closure that is yieldable, reports zero
// upvalues, and is not built on a coroutine. Zero upvalues means the target cannot be
// stored on the closure, so it goes in a side table and the forwarder identifies itself
// from its own call frame to look it up.
//
// Yieldability is not something this code arranges; it is a property Luau grants to a
// C closure that was pushed with a continuation. luaD_callint bumps baseCcalls when the
// calling frame is such a closure, and lua_pcallyieldable returns -1 to propagate a
// yield, after which the VM calls the continuation on resume. Hence the pcallyieldable
// rather than a plain lua_call, which could not tell a yield from a return.
// ---------------------------------------------------------------------------

// Registry field holding the wrapper -> target map. Weak keys, so a wrapper nothing
// refers to any more takes its entry with it.
#define LH_CCLOSURE_MAP "LuauHost.newcclosure"

/// Pushes the wrapper -> target map, creating it on first use.
static void lh_cclosure_pushmap(lua_State* L)
{
    lua_getfield(L, LUA_REGISTRYINDEX, LH_CCLOSURE_MAP);

    if (lua_istable(L, -1))
        return;

    lua_pop(L, 1);

    lua_newtable(L);

    lua_newtable(L);
    lua_pushstring(L, "k");
    lua_setfield(L, -2, "__mode");
    lua_setmetatable(L, -2);

    lua_pushvalue(L, -1);
    lua_setfield(L, LUA_REGISTRYINDEX, LH_CCLOSURE_MAP);
}

/// Runs after the wrapped call finishes, whether it yielded first or not.
///
/// On success the results already sit at the base of this frame, which is what
/// lua_gettop counts. On failure the error object is the only thing there, and raising
/// it again is what makes the wrapper transparent: the script sees the error the
/// wrapped function raised, not a wrapper's report of it.
static int lh_cclosure_cont(lua_State* L, int status)
{
    if (status != 0)
        lua_error(L);

    return lua_gettop(L);
}

/// Moves the target of the running forwarder under its arguments. Shared by both forwarders.
static void lh_forward_prepare(lua_State* L, int nargs)
{

    if (!lua_checkstack(L, 3))
        luaL_errorL(L, "%s", "newcclosure: not enough stack to forward the call");

    // Level 0 with "f" pushes the running function - this closure. It is the only way
    // to reach the target when the closure is required to have no upvalues.
    lua_Debug ar;
    if (!lua_getinfo(L, 0, "f", &ar))
        luaL_errorL(L, "%s", "newcclosure: the wrapper could not identify itself");

    lh_cclosure_pushmap(L);
    lua_pushvalue(L, nargs + 1);
    lua_rawget(L, -2);

    if (!lua_isfunction(L, -1))
        luaL_errorL(L, "%s", "newcclosure: the wrapped function is no longer registered");

    lua_replace(L, nargs + 1); // target over the wrapper
    lua_pop(L, 1);             // the map
    lua_insert(L, 1);          // target below the arguments
}

static int lh_cclosure_forward(lua_State* L)
{
    int nargs = lua_gettop(L);
    lh_forward_prepare(L, nargs);
    return lua_pcallyieldable(L, nargs, LUA_MULTRET, 0);
}

// ---------------------------------------------------------------------------
// engine functions
//
// The prelude writes Roblox's value types in Luau, where a client's are C functions, and a
// script can tell: debug.info(Vector2.new, "s") said "RobloxPrelude" where a client says
// "[C]", with a line, parameters and no vararg. Luraph's anti-tamper checks all four. Each
// function the prelude exports is therefore this forwarder, a real C closure, as newcclosure
// makes one, but not an executor closure.
//
// What a C function also does is raise with luaL_error, positioned at its caller. The Luau
// body raises with error(msg, 2) and the like, which now lands on this C frame and so has no
// position, or names a line of the prelude. The continuation puts the caller's position on
// instead: a prelude position is taken off, and a message with no position gets luaL_where's.
// An error that already names another chunk - a script's, raised in a callback the prelude
// called - passes through unchanged.
// ---------------------------------------------------------------------------

#define LH_PRELUDE_SOURCE "RobloxPrelude:"

/// Whether `s` begins with a "source:line: " position, on its first line.
static bool lh_haspos(const char* s)
{
    for (const char* p = s; *p && *p != '\n'; p++)
    {
        if (*p != ':' || p == s)
            continue;

        const char* q = p + 1;
        if (*q < '0' || *q > '9')
            continue;

        while (*q >= '0' && *q <= '9')
            q++;

        if (q[0] == ':' && q[1] == ' ')
            return true;
    }

    return false;
}

static int lh_engine_cont(lua_State* L, int status)
{
    if (status == 0)
        return lua_gettop(L);

    if (lua_type(L, -1) == LUA_TSTRING)
    {
        const char* message = lua_tostring(L, -1);
        const char* body = message;

        size_t prefix = sizeof(LH_PRELUDE_SOURCE) - 1;
        if (strncmp(message, LH_PRELUDE_SOURCE, prefix) == 0)
        {
            const char* p = message + prefix;
            const char* digits = p;

            while (*p >= '0' && *p <= '9')
                p++;

            if (p > digits && p[0] == ':' && p[1] == ' ')
                body = p + 2;
        }

        if (!lh_haspos(body))
        {
            lua_rawcheckstack(L, 2);
            luaL_where(L, 1);
            lua_pushstring(L, body);
            lua_concat(L, 2);
            lua_remove(L, -2);
        }
        else if (body != message)
        {
            lua_pushstring(L, body);
            lua_remove(L, -2);
        }
    }

    lua_error(L);
}

static int lh_engine_forward(lua_State* L)
{
    int nargs = lua_gettop(L);
    lh_forward_prepare(L, nargs);
    return lua_pcallyieldable(L, nargs, LUA_MULTRET, 0);
}

LH_API int32_t LH_CALL lh_pushenginefunction(lua_State* L, const char* debugname)
{
    if (lua_type(L, -1) != LUA_TFUNCTION)
        return 0;

    if (!lua_checkstack(L, 4))
        return 0;

    int targetIdx = lua_absindex(L, -1);

    lua_pushcclosurek(L, lh_engine_forward, debugname, 0, lh_engine_cont);
    lh_cclosure_bind(L, -1, targetIdx);

    lua_replace(L, targetIdx);
    return 1;
}

/// Records `target` (at the given index) as the function `wrapper` (on top) forwards to.
static void lh_cclosure_bind(lua_State* L, int wrapperIdx, int targetIdx)
{
    wrapperIdx = lua_absindex(L, wrapperIdx);
    targetIdx = lua_absindex(L, targetIdx);

    lh_cclosure_pushmap(L);
    lua_pushvalue(L, wrapperIdx);
    lua_pushvalue(L, targetIdx);
    lua_rawset(L, -3);
    lua_pop(L, 1);
}

LH_API int32_t LH_CALL lh_pushnewcclosure(lua_State* L, const char* debugname)
{
    if (lua_type(L, -1) != LUA_TFUNCTION)
        return 0;

    if (!lua_checkstack(L, 4))
        return 0;

    int targetIdx = lua_absindex(L, -1);

    lua_pushcclosurek(L, lh_cclosure_forward, debugname, 0, lh_cclosure_cont);
    lh_cclosure_bind(L, -1, targetIdx);

    lua_replace(L, targetIdx); // the wrapper takes the target's place
    return 1;
}

LH_API int32_t LH_CALL lh_getcclosuretarget(lua_State* L, int32_t idx)
{
    // newcclosure's alone: an engine function's Luau body is not the script's business.
    Closure* cl = lh_closure_at(L, idx);
    if (!cl || !cl->isC || !lh_isnewcclosure(cl))
        return 0;

    return lh_forwardtarget(L, idx);
}

/// Pushes the function either forwarder at `idx` calls, or returns 0 having pushed nothing.
static int lh_forwardtarget(lua_State* L, int idx)
{
    Closure* cl = lh_closure_at(L, idx);
    if (!cl || !cl->isC || !lh_isforwarder(cl->c.f))
        return 0;

    if (!lua_checkstack(L, 2))
        return 0;

    int absolute = lua_absindex(L, idx);

    lh_cclosure_pushmap(L);
    lua_pushvalue(L, absolute);
    lua_rawget(L, -2);
    lua_remove(L, -2);

    if (!lua_isfunction(L, -1))
    {
        lua_pop(L, 1);
        return 0;
    }

    return 1;
}

LH_API int32_t LH_CALL lh_isexecutorcclosure(lua_State* L, int32_t idx)
{
    Closure* cl = lh_closure_at(L, idx);
    if (!cl || !cl->isC)
        return 0;

    // By the continuation as well as the body: the two forwarders' bodies are identical, and
    // the linker's identical-code folding gives them one address, which made every engine
    // function an executor closure. Their continuations differ, so they cannot be folded.
    return lh_isnewcclosure(cl) ? 1 : 0;
}

LH_API int32_t LH_CALL lh_hostfunctionid(lua_State* L, int32_t idx)
{
    Closure* cl = lh_closure_at(L, idx);
    if (!cl || !cl->isC || (void*)cl->c.f != lh_trampoline_address() || cl->nupvalues < 1)
        return -1;

    // Host functions all share one body, so which one this is comes from upvalue 1: the
    // managed id lh_pushhostfunction slid in underneath the caller's own upvalues.
    int absolute = lua_absindex(L, idx);

    if (!lua_getupvalue(L, absolute, 1))
        return -1;

    void* id = lua_tolightuserdata(L, -1);
    lua_pop(L, 1);

    return (int32_t)(intptr_t)id;
}

// ---------------------------------------------------------------------------
// function hashing
// ---------------------------------------------------------------------------

// Appends to `out` when there is room, and counts what the caller would need either way.
typedef struct lh_ByteSink
{
    uint8_t* out;
    int32_t cap;
    int32_t needed;
} lh_ByteSink;

static void lh_sink_write(lh_ByteSink* sink, const void* data, size_t size)
{
    if (sink->out && sink->needed + (int32_t)size <= sink->cap)
        memcpy(sink->out + sink->needed, data, size);

    sink->needed += (int32_t)size;
}

static void lh_sink_byte(lh_ByteSink* sink, uint8_t value)
{
    lh_sink_write(sink, &value, 1);
}

/// Writes one constant: its type, then its value for the types that have one.
///
/// Types without a serialisable payload - a table template, a nested closure - contribute
/// only their tag. That is enough for sUNC's requirement, which is that two functions
/// differing only in a string or number constant hash differently.
static void lh_write_constant(lh_ByteSink* sink, const TValue* k)
{
    int type = ttype(k);
    lh_sink_byte(sink, (uint8_t)type);

    switch (type)
    {
    case LUA_TBOOLEAN:
    {
        lh_sink_byte(sink, (uint8_t)(bvalue(k) ? 1 : 0));
        break;
    }
    case LUA_TNUMBER:
    {
        double n = nvalue(k);
        lh_sink_write(sink, &n, sizeof(n));
        break;
    }
    case LUA_TVECTOR:
    {
        const float* v = vvalue(k);
        lh_sink_write(sink, v, sizeof(float) * LUA_VECTOR_SIZE);
        break;
    }
    case LUA_TSTRING:
    {
        TString* s = tsvalue(k);
        uint32_t length = (uint32_t)s->len;

        // The length goes in too, so that "ab".."c" and "a".."bc" as separate constants
        // cannot collide once concatenated into the hash input.
        lh_sink_write(sink, &length, sizeof(length));
        lh_sink_write(sink, getstr(s), s->len);
        break;
    }
    default:
        break;
    }
}

LH_API int32_t LH_CALL lh_protobytes(lua_State* L, int32_t idx, uint8_t* out, int32_t cap)
{
    Closure* cl = lh_closure_at(L, idx);
    if (!cl || cl->isC)
        return 0;

    Proto* p = cl->l.p;

    lh_ByteSink sink;
    sink.out = out;
    sink.cap = cap;
    sink.needed = 0;

    // Constants first, then the instructions: the order sUNC specifies.
    for (int i = 0; i < p->sizek; i++)
        lh_write_constant(&sink, &p->k[i]);

    lh_sink_write(&sink, p->code, sizeof(Instruction) * (size_t)p->sizecode);

    return sink.needed;
}

LH_API int32_t LH_CALL lh_isc_function(lua_State* L, int32_t idx)
{
    Closure* cl = lh_closure_at(L, idx);
    return cl ? cl->isC : -1;
}

LH_API int32_t LH_CALL lh_nupvalues(lua_State* L, int32_t idx)
{
    Closure* cl = lh_closure_at(L, idx);
    return cl ? cl->nupvalues : -1;
}

/// Replaces the body of the function at `targetIdx` with that of `replIdx`.
///
/// Returns one of the LH_HOOK_* codes. The caller is responsible for having already
/// taken a clone of the target if it wants to hand the original back.
///
/// The upvalue-count constraint is inherent rather than an implementation shortcut: a
/// closure's upvalue array is sized when it is allocated, so a body needing more
/// upvalues than the target was built with has nowhere to put them.
LH_API int32_t LH_CALL lh_hookfunction(lua_State* L, int32_t targetIdx, int32_t replIdx)
{
    Closure* target = lh_closure_at(L, targetIdx);
    Closure* repl = lh_closure_at(L, replIdx);

    if (!target || !repl)
        return LH_HOOK_NOT_FUNCTION;

    if (target == repl)
        return LH_HOOK_OK;

    targetIdx = lua_absindex(L, targetIdx);
    replIdx = lua_absindex(L, replIdx);

    // `nupvalues` is never lowered below. It is how Luau knows the closure's size when it
    // frees it, and how many CAPTURE instructions to step over when it reuses it, so a
    // smaller count corrupts the allocator and the instruction pointer. A slot the new body
    // does not use holds nil instead. That also leaves room to put the original back.

    if (!target->isC && !repl->isC)
    {
        // Lua over Lua: swap the prototype and the upvalue references.
        if (repl->nupvalues > target->nupvalues)
            return LH_HOOK_TOO_MANY_UPVALUES;

        target->l.p = repl->l.p;

        for (int i = 0; i < repl->nupvalues; i++)
        {
            setobj2n(L, &target->l.uprefs[i], &repl->l.uprefs[i]);
            luaC_barrier(L, target, &repl->l.uprefs[i]);
        }

        for (int i = repl->nupvalues; i < target->nupvalues; i++)
            setnilvalue(&target->l.uprefs[i]);

        target->stacksize = repl->stacksize;

        luaC_objbarrier(L, target, repl->l.p);
        return LH_HOOK_OK;
    }

    if (target->isC && repl->isC)
    {
        if (repl->nupvalues > target->nupvalues)
            return LH_HOOK_TOO_MANY_UPVALUES;

        // A newcclosure finds its function by its own identity, and the target is another
        // closure, so it needs its own entry.
        if (lh_isforwarder(repl->c.f))
        {
            if (!lua_checkstack(L, 4) || !lh_forwardtarget(L, replIdx))
                return LH_HOOK_NOT_FUNCTION;

            lh_cclosure_bind(L, targetIdx, -1);
            lua_pop(L, 1);
        }

        target->c.f = repl->c.f;
        target->c.cont = repl->c.cont;
        target->c.debugname = repl->c.debugname;

        for (int i = 0; i < repl->nupvalues; i++)
        {
            setobj2n(L, &target->c.upvals[i], &repl->c.upvals[i]);
            luaC_barrier(L, target, &repl->c.upvals[i]);
        }

        for (int i = repl->nupvalues; i < target->nupvalues; i++)
            setnilvalue(&target->c.upvals[i]);

        return LH_HOOK_OK;
    }

    if (target->isC && !repl->isC)
    {
        // A newcclosure has no upvalue slot and does not need one: its function is in the
        // side table, so point its entry at the replacement.
        if (lh_isforwarder(target->c.f))
        {
            if (!lua_checkstack(L, 4))
                return LH_HOOK_NO_UPVALUE_SLOT;

            lh_cclosure_bind(L, targetIdx, replIdx);
            return LH_HOOK_OK;
        }

        // A C closure cannot become a Lua one in place, so keep it a C closure whose
        // body forwards to the Lua replacement held in its first upvalue. Needs a slot.
        if (target->nupvalues < 1)
            return LH_HOOK_NO_UPVALUE_SLOT;

        target->c.f = lh_hook_forward;
        target->c.cont = NULL;

        StkId replSlot = L->base + (replIdx - 1);

        setobj2n(L, &target->c.upvals[0], replSlot);
        luaC_barrier(L, target, replSlot);

        for (int i = 1; i < target->nupvalues; i++)
            setnilvalue(&target->c.upvals[i]);

        return LH_HOOK_OK;
    }

    // Lua target with a C replacement. The managed side wraps the C function in a Lua
    // closure and retries, so this path only reports that the wrap is required.
    return LH_HOOK_NEEDS_LUA_WRAPPER;
}

// ---------------------------------------------------------------------------
// debug library
//
// getconstant(s), getproto(s), getstack, getupvalue(s) and their setters read and
// write the parts of a Luau function the public API keeps private: the Proto's
// constant and nested-prototype arrays, and the stack slots of a frame other than
// the running one.
//
// Everything here reports a negative LH_DBG_* code rather than raising. Raising from
// one of these would unwind through the managed caller (landmine 1), so the managed
// side turns the code into a Luau error from inside a host function instead.
// ---------------------------------------------------------------------------

/// Resolves the Proto of the Lua closure at `idx`, or reports why it has none.
///
/// Deliberately `cl->l.p` rather than lfunc.h's `getproto`, which would promote an
/// optimised Proto in passing and renumber the constants under the caller's feet.
static Proto* lh_proto_at(lua_State* L, int32_t idx, int32_t* status)
{
    Closure* cl = lh_closure_at(L, idx);

    if (!cl)
    {
        *status = LH_DBG_NOT_FUNCTION;
        return NULL;
    }

    if (cl->isC)
    {
        *status = LH_DBG_C_CLOSURE;
        return NULL;
    }

    *status = LH_DBG_OK;
    return cl->l.p;
}

/// True for the constant types a script can be handed as a value.
///
/// A table template or a nested closure also lives in the constant array, and there is
/// no value to give for one: the template is not a table yet, and the closure constant
/// is a Proto rather than a function. Those slots read as absent.
static int lh_constant_is_readable(const TValue* k)
{
    switch (ttype(k))
    {
    case LUA_TNIL:
    case LUA_TBOOLEAN:
    case LUA_TNUMBER:
    case LUA_TVECTOR:
    case LUA_TSTRING:
        return 1;
    default:
        return 0;
    }
}

LH_API int32_t LH_CALL lh_proto_sizek(lua_State* L, int32_t idx)
{
    int32_t status;
    Proto* p = lh_proto_at(L, idx, &status);
    return p ? p->sizek : status;
}

/// Pushes constant `n` (1-based) of the Lua closure at `idx`.
///
/// Returns 1 having pushed it, LH_DBG_OPAQUE_CONSTANT for a slot with no script value,
/// or another negative LH_DBG_* code having pushed nothing.
LH_API int32_t LH_CALL lh_proto_getconstant(lua_State* L, int32_t idx, int32_t n)
{
    int32_t status;
    Proto* p = lh_proto_at(L, idx, &status);

    if (!p)
        return status;

    if (n < 1 || n > p->sizek)
        return LH_DBG_OUT_OF_RANGE;

    const TValue* k = &p->k[n - 1];

    if (!lh_constant_is_readable(k))
        return LH_DBG_OPAQUE_CONSTANT;

    if (!lua_checkstack(L, 1))
        return LH_DBG_NO_STACK;

    // Pushed through the public API rather than copied as a TValue: every readable
    // constant type has a push for it, and going through them keeps the GC barriers
    // Luau's own code applies.
    switch (ttype(k))
    {
    case LUA_TNIL:
        lua_pushnil(L);
        break;
    case LUA_TBOOLEAN:
        lua_pushboolean(L, bvalue(k));
        break;
    case LUA_TNUMBER:
        lua_pushnumber(L, nvalue(k));
        break;
    case LUA_TVECTOR:
    {
        const float* v = vvalue(k);
        lua_pushvector(L, v[0], v[1], v[2]);
        break;
    }
    case LUA_TSTRING:
    {
        TString* s = tsvalue(k);
        lua_pushlstring(L, getstr(s), s->len);
        break;
    }
    default:
        return LH_DBG_OPAQUE_CONSTANT;
    }

    return 1;
}

/// Replaces constant `n` of the Lua closure at `idx` with the value at `valueIdx`.
///
/// `valueIdx` must be a positive, absolute index. The replacement must have the same
/// type as the constant it replaces: the instruction reading a constant slot assumes
/// its type, and a NAMECALL or GETTABLEKS reading what it believes is a string would
/// be a type confusion in the VM rather than a script-level mistake.
LH_API int32_t LH_CALL lh_proto_setconstant(lua_State* L, int32_t idx, int32_t n, int32_t valueIdx)
{
    int32_t status;
    Proto* p = lh_proto_at(L, idx, &status);

    if (!p)
        return status;

    if (n < 1 || n > p->sizek)
        return LH_DBG_OUT_OF_RANGE;

    if (valueIdx < 1 || L->base + (valueIdx - 1) >= L->top)
        return LH_DBG_NO_STACK;

    TValue* k = &p->k[n - 1];
    StkId v = L->base + (valueIdx - 1);

    if (!lh_constant_is_readable(v))
        return LH_DBG_OPAQUE_CONSTANT;

    if (ttype(k) != ttype(v))
        return LH_DBG_TYPE_MISMATCH;

    setobj(L, k, v);
    luaC_barrier(L, p, v);

    return LH_DBG_OK;
}

LH_API int32_t LH_CALL lh_proto_sizep(lua_State* L, int32_t idx)
{
    int32_t status;
    Proto* p = lh_proto_at(L, idx, &status);
    return p ? p->sizep : status;
}

/// Pushes a closure over nested prototype `n` (1-based) of the closure at `idx`.
///
/// The closure is built with the parent's environment and nil upvalues, because the
/// upvalues of a prototype are only bound when the parent actually runs NEWCLOSURE.
/// It is therefore a faithful view of the prototype and not a working function - sUNC
/// says as much, and `activated` exists for when a working one is wanted.
LH_API int32_t LH_CALL lh_proto_pushproto(lua_State* L, int32_t idx, int32_t n)
{
    Closure* cl = lh_closure_at(L, idx);

    if (!cl)
        return LH_DBG_NOT_FUNCTION;

    if (cl->isC)
        return LH_DBG_C_CLOSURE;

    Proto* p = cl->l.p;

    if (n < 1 || n > p->sizep)
        return LH_DBG_OUT_OF_RANGE;

    if (!lua_checkstack(L, 1))
        return LH_DBG_NO_STACK;

    Proto* nested = p->p[n - 1];

    // Allocating may run a GC step, which is why nothing unrooted is held across it:
    // `cl` and `nested` are both reachable from the function still sitting at `idx`.
    Closure* child = luaF_newLclosure(L, nested->nups, cl->env, nested);

    luaC_threadbarrier(L);
    setclvalue(L, L->top, child);
    L->top++;

    return 1;
}

/// Collects the live closures built from one prototype.
typedef struct lh_ProtoSearch
{
    global_State* g;
    Proto* proto;
    Closure** out;
    int32_t cap;
    int32_t count;
} lh_ProtoSearch;

static bool lh_visit_closure(void* context, lua_Page* page, GCObject* gco)
{
    (void)page;

    lh_ProtoSearch* search = (lh_ProtoSearch*)context;

    if (gco->gch.tt != LUA_TFUNCTION || isdead(search->g, gco))
        return false; // false: this visitor never removes anything

    Closure* cl = gco2cl(gco);

    if (cl->isC || cl->l.p != search->proto)
        return false;

    if (search->out && search->count < search->cap)
        search->out[search->count] = cl;

    search->count++;
    return false;
}

/// Pushes a table of the closures currently alive over nested prototype `n`.
///
/// A real heap walk, because that is the only way to answer it: a prototype does not
/// know which closures were built from it. Table and buffer are both sized before the
/// collecting pass, so no allocation happens while raw Closure pointers are held -
/// they are not GC roots, and an allocation between collecting and pushing could free
/// one.
LH_API int32_t LH_CALL lh_proto_pushactive(lua_State* L, int32_t idx, int32_t n)
{
    Closure* cl = lh_closure_at(L, idx);

    if (!cl)
        return LH_DBG_NOT_FUNCTION;

    if (cl->isC)
        return LH_DBG_C_CLOSURE;

    Proto* p = cl->l.p;

    if (n < 1 || n > p->sizep)
        return LH_DBG_OUT_OF_RANGE;

    if (!lua_checkstack(L, 2))
        return LH_DBG_NO_STACK;

    Proto* nested = p->p[n - 1];

    lh_ProtoSearch search;
    search.g = L->global;
    search.proto = nested;
    search.out = NULL;
    search.cap = 0;
    search.count = 0;

    luaM_visitgco(L, &search, lh_visit_closure);

    int32_t capacity = search.count;
    Closure** found = capacity > 0 ? (Closure**)malloc(sizeof(Closure*) * (size_t)capacity) : NULL;

    if (capacity > 0 && !found)
        return LH_DBG_NO_STACK;

    // Exact-sized, so the rawseti loop below cannot trigger a rehash and therefore
    // cannot allocate.
    lua_createtable(L, capacity, 0);
    int tableIdx = lua_gettop(L);

    search.out = found;
    search.cap = capacity;
    search.count = 0;

    luaM_visitgco(L, &search, lh_visit_closure);

    for (int32_t i = 0; i < search.count; i++)
    {
        luaC_threadbarrier(L);
        setclvalue(L, L->top, found[i]);
        L->top++;
        lua_rawseti(L, tableIdx, i + 1);
    }

    free(found);
    return 1;
}

/// Resolves the frame `level` steps below the running one, or reports why it cannot.
///
/// Level 0 is the running function, which inside a host function is always the C
/// closure implementing debug.getstack itself - hence sUNC's note that getstack(0)
/// errors.
static CallInfo* lh_frame_at(lua_State* L, int32_t level, int32_t* status)
{
    if (level < 0)
    {
        *status = LH_DBG_NO_LEVEL;
        return NULL;
    }

    CallInfo* ci = L->ci - level;

    if (ci < L->base_ci || !ttisfunction(ci->func))
    {
        *status = LH_DBG_NO_LEVEL;
        return NULL;
    }

    if (clvalue(ci->func)->isC)
    {
        *status = LH_DBG_C_CLOSURE;
        return NULL;
    }

    *status = LH_DBG_OK;
    return ci;
}

/// The number of stack slots frame `level` has, or a negative LH_DBG_* code.
LH_API int32_t LH_CALL lh_stack_size(lua_State* L, int32_t level)
{
    int32_t status;
    CallInfo* ci = lh_frame_at(L, level, &status);

    return ci ? (int32_t)(ci->top - ci->base) : status;
}

/// Pushes slot `slot` (1-based) of frame `level`.
LH_API int32_t LH_CALL lh_stack_get(lua_State* L, int32_t level, int32_t slot)
{
    // Before resolving the frame: growing the stack rewrites every CallInfo's base.
    if (!lua_checkstack(L, 1))
        return LH_DBG_NO_STACK;

    int32_t status;
    CallInfo* ci = lh_frame_at(L, level, &status);

    if (!ci)
        return status;

    if (slot < 1 || slot > (int32_t)(ci->top - ci->base))
        return LH_DBG_OUT_OF_RANGE;

    luaC_threadbarrier(L);
    setobj2s(L, L->top, ci->base + (slot - 1));
    L->top++;

    return 1;
}

/// Writes the value at `valueIdx` into slot `slot` of frame `level`.
///
/// `valueIdx` must be a positive, absolute index.
LH_API int32_t LH_CALL lh_stack_set(lua_State* L, int32_t level, int32_t slot, int32_t valueIdx)
{
    int32_t status;
    CallInfo* ci = lh_frame_at(L, level, &status);

    if (!ci)
        return status;

    if (slot < 1 || slot > (int32_t)(ci->top - ci->base))
        return LH_DBG_OUT_OF_RANGE;

    if (valueIdx < 1 || L->base + (valueIdx - 1) >= L->top)
        return LH_DBG_NO_STACK;

    luaC_threadbarrier(L);
    setobj(L, ci->base + (slot - 1), L->base + (valueIdx - 1));

    return LH_DBG_OK;
}

/// Upvalue count of the Lua closure at `idx`.
///
/// `lh_nupvalues` reports the closure's own count, which can exceed the prototype's after a hook; this
/// is the prototype's, which is what bounds lua_getupvalue.
LH_API int32_t LH_CALL lh_proto_nups(lua_State* L, int32_t idx)
{
    int32_t status;
    Proto* p = lh_proto_at(L, idx, &status);
    return p ? p->nups : status;
}

// ---------------------------------------------------------------------------
// call attribution, for the environment log's script view
//
// The log reconstructs a script as Luau, which means a call has to be filed under the
// function that made it rather than under the order it arrived in. That needs the
// identity of the Lua closure running when the call came in, and it needs it without
// pushing anything: the tracer runs inside host frames, where a pushed value shifts the
// results the host function has already counted (landmine 22).
//
// So this returns the closure as an opaque pointer rather than on the stack. It runs no
// script code and allocates nothing, which is the same bar lh_getinfo clears.
// ---------------------------------------------------------------------------

/// The innermost **Lua** closure at or above `level`, as an opaque identity, or NULL if
/// there is none (the whole stack is C functions, or the level is past the stack).
///
/// `level` follows lua_getinfo: 0 is the running function, which inside a host function
/// is the trampoline itself, so the caller passes 1 to mean "whoever called in".
LH_API const void* LH_CALL lh_enclosingluaclosure(lua_State* L, int32_t level)
{
    if (level < 0)
        return NULL;

    int32_t depth = (int32_t)(L->ci - L->base_ci);

    for (int32_t i = level; i < depth; i++)
    {
        CallInfo* ci = L->ci - i;

        if (!ttisfunction(ci->func))
            continue;

        Closure* cl = clvalue(ci->func);

        if (!cl->isC)
            return cl;
    }

    return NULL;
}

// ---------------------------------------------------------------------------
// The strings a run built (the environment log's STRING lines)
//
// An obfuscated script decodes its strings at run time, so they are nowhere in its source
// and appear in the log only if something hands them to the environment. The heap has all
// of them. This walks it once and reports each live string; the managed side decides which
// were made by the run. It runs no script code and allocates nothing in the VM, so it is
// safe between runs and from inside a tracer, and cannot raise.
// ---------------------------------------------------------------------------

typedef struct lh_StringVisit
{
    global_State* g;
    int32_t minLen;
    int32_t maxLen;
    lh_string_visitor visit;
    void* context;
    int32_t count;
} lh_StringVisit;

static bool lh_visit_string(void* context, lua_Page* page, GCObject* gco)
{
    (void)page;

    lh_StringVisit* walk = (lh_StringVisit*)context;

    if (gco->gch.tt != LUA_TSTRING || isdead(walk->g, gco))
        return false; // false: this visitor never removes anything

    TString* ts = gco2ts(gco);

    if ((int32_t)ts->len < walk->minLen || (int32_t)ts->len > walk->maxLen)
        return false;

    walk->visit(walk->context, getstr(ts), (int32_t)ts->len);
    walk->count++;
    return false;
}

LH_API int32_t LH_CALL lh_visitstrings(lua_State* L, int32_t minLen, int32_t maxLen, lh_string_visitor visit, void* context)
{
    if (!visit || minLen < 0 || maxLen < minLen)
        return 0;

    lh_StringVisit walk;
    walk.g = L->global;
    walk.minLen = minLen;
    walk.maxLen = maxLen;
    walk.visit = visit;
    walk.context = context;
    walk.count = 0;

    luaM_visitgco(L, &walk, lh_visit_string);
    return walk.count;
}
