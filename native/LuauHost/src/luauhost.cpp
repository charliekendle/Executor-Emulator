#define LUAUHOST_BUILD 1

#include "luauhost.h"

#include "lua.h"
#include "lualib.h"
#include "luacode.h"

#include <stdlib.h>
#include <string.h>

// ---------------------------------------------------------------------------
// host function bridge
//
// A managed delegate must never be the lua_CFunction itself: Luau raises errors
// by unwinding (C++ throw or longjmp depending on build), and tearing through a
// managed frame that way is undefined. So every host function is this one native
// trampoline. Upvalue 1 carries the integer id of the managed implementation;
// the managed side returns -1 to mean "I pushed an error object", and the raise
// then happens here, in a native frame the VM can legally unwind.
//
// -2 means "yield this thread with no results", for the same reason: lua_yield has to
// be the C function's own return value, which a managed frame cannot be. The values a
// later lua_resume passes become the host function's results, as coroutine.yield's do.
// The managed side asks only when lua_isyieldable says it may.
// ---------------------------------------------------------------------------

static lh_HostDispatch g_dispatch = NULL;

static int lh_trampoline(lua_State* L)
{
    if (!g_dispatch)
    {
        lua_pushstring(L, "LuauHost: no managed dispatch registered");
        lua_error(L);
    }

    int id = (int)(intptr_t)lua_tolightuserdata(L, lua_upvalueindex(1));
    int r = g_dispatch(L, (int32_t)id);

    if (r == LH_HOST_YIELD)
        return lua_yield(L, 0);

    if (r < 0)
        lua_error(L); // error object was left on the stack by the managed side

    return r;
}

// The key marking a metatable whose tables `type` calls userdata. Its address, so no script
// can make an equal one.
static char lh_opaque_key;

// Luau's `type`, except that a table marked by lh_markopaque answers "userdata". Native,
// because a script reads `type` constantly, and may ask where it is defined.
static int lh_type(lua_State* L)
{
    luaL_checkany(L, 1);

    if (lua_type(L, 1) == LUA_TTABLE && lua_getmetatable(L, 1))
    {
        lua_pushlightuserdata(L, &lh_opaque_key);
        lua_rawget(L, -2);

        if (!lua_isnil(L, -1))
        {
            lua_pushstring(L, "userdata");
            return 1;
        }
    }

    // Not luaL_typename, which answers with a __type.
    lua_pushstring(L, lua_typename(L, lua_type(L, 1)));
    return 1;
}

LH_API void LH_CALL lh_pushtypefunction(lua_State* L)
{
    lua_pushcfunction(L, lh_type, "type");
}

// Gives a new table its metatable and makes it read-only, returning it. table.freeze refuses
// a table whose metatable is protected, and setmetatable refuses one that is read-only.
static int lh_seal(lua_State* L)
{
    luaL_checktype(L, 1, LUA_TTABLE);
    luaL_checktype(L, 2, LUA_TTABLE);
    lua_settop(L, 2);
    lua_setmetatable(L, 1);
    lua_setreadonly(L, 1, 1);
    return 1;
}

LH_API void LH_CALL lh_pushsealfunction(lua_State* L)
{
    lua_pushcfunction(L, lh_seal, "seal");
}

LH_API void LH_CALL lh_markopaque(lua_State* L, int32_t idx)
{
    int absolute = lua_absindex(L, idx);

    lua_pushlightuserdata(L, &lh_opaque_key);
    lua_pushboolean(L, 1);
    lua_rawset(L, absolute);
}

LH_API void* LH_CALL lh_trampoline_address(void)
{
    return (void*)lh_trampoline;
}

LH_API void LH_CALL lh_set_host_dispatch(lh_HostDispatch fn)
{
    g_dispatch = fn;
}

LH_API void LH_CALL lh_pushhostfunction(lua_State* L, int32_t id, const char* debugname, int32_t nup)
{
    // The caller has already pushed `nup` upvalues. Slide the id underneath them
    // so the trampoline can always read it as upvalue 1 without knowing nup.
    lua_pushlightuserdata(L, (void*)(intptr_t)id);
    if (nup > 0)
        lua_insert(L, -(nup + 1));

    lua_pushcclosurek(L, lh_trampoline, debugname, nup + 1, NULL);
}

// ---------------------------------------------------------------------------
// execution control
//
// interrupt() runs at every loop back edge and call/return. Calling managed code
// from here would dominate run time, so it only reads a plain struct.
// ---------------------------------------------------------------------------

LH_API int32_t LH_CALL lh_control_poll(lh_Control* c)
{
    if (!c)
        return LH_CONTROL_RUNNING;

    if (c->cancel)
        return LH_CONTROL_CANCELLED;

    double deadline = c->deadline;
    if (deadline > 0 && lua_clock() > deadline)
        c->timedOut = 1;

    return c->timedOut ? LH_CONTROL_TIMED_OUT : LH_CONTROL_RUNNING;
}

static void lh_interrupt(lua_State* L, int gc)
{
    if (gc >= 0)
        return; // gc step, not a safepoint we care about

    lh_Control* c = (lh_Control*)lua_callbacks(L)->userdata;
    if (!c)
        return;

    // The interrupt stays armed after raising. A script can catch this error with
    // pcall, and disarming here would leave everything it did next - the rest of the
    // loop around that pcall, or work it had deferred - with nothing able to stop it.
    // Raising again at every safepoint is what gets out past a script that keeps
    // catching: the loop's own back edge is not inside the pcall.
    int32_t state = lh_control_poll(c);
    if (state == LH_CONTROL_CANCELLED)
        luaL_errorL(L, "%s", "execution stopped");

    if (state == LH_CONTROL_TIMED_OUT)
        luaL_errorL(L, "%s", "execution timed out");
}

/// A thread belongs to whoever created it, so it starts with its creator's tag.
/// Without this a coroutine an executor script makes answers checkcaller() as though
/// the emulated engine had started it.
static void lh_userthread(lua_State* parent, lua_State* L)
{
    if (parent)
        lua_setthreaddata(L, lua_getthreaddata(parent));
}

LH_API lh_Control* LH_CALL lh_control_create(void)
{
    lh_Control* c = (lh_Control*)calloc(1, sizeof(lh_Control));
    return c;
}

LH_API void LH_CALL lh_control_free(lh_Control* c)
{
    free(c);
}

LH_API void LH_CALL lh_control_cancel(lh_Control* c)
{
    if (c)
        c->cancel = 1;
}

LH_API void LH_CALL lh_control_reset(lh_Control* c)
{
    if (c)
    {
        c->cancel = 0;
        c->deadline = 0;
        c->timedOut = 0;
    }
}

LH_API void LH_CALL lh_control_set_timeout(lh_Control* c, double seconds)
{
    if (c)
        c->deadline = seconds > 0 ? lua_clock() + seconds : 0;
}

LH_API void LH_CALL lh_attach_control(lua_State* L, lh_Control* c)
{
    lua_Callbacks* cb = lua_callbacks(L);
    cb->userdata = c;
    cb->interrupt = c ? lh_interrupt : NULL;
    cb->userthread = c ? lh_userthread : NULL;
}

// ---------------------------------------------------------------- library info

// Luau publishes no version macro of its own; CMake stamps the tag it built from.
#ifndef LUAUHOST_LUAU_VERSION
#define LUAUHOST_LUAU_VERSION "unknown"
#endif

LH_API const char* LH_CALL lh_version(void)
{
    return "LuauHost 1.0.0 / Luau " LUAUHOST_LUAU_VERSION;
}

LH_API double LH_CALL lh_clock(void)
{
    return lua_clock();
}

LH_API int32_t LH_CALL lh_registryindex(void)
{
    return LUA_REGISTRYINDEX;
}

LH_API int32_t LH_CALL lh_environindex(void)
{
    return LUA_ENVIRONINDEX;
}

LH_API int32_t LH_CALL lh_globalsindex(void)
{
    return LUA_GLOBALSINDEX;
}

LH_API int32_t LH_CALL lh_upvalueindex(int32_t i)
{
    return lua_upvalueindex(i);
}

// ------------------------------------------------------------ state life cycle

LH_API lua_State* LH_CALL lh_newstate(void)
{
    return luaL_newstate();
}

LH_API void LH_CALL lh_close(lua_State* L)
{
    lua_close(L);
}

LH_API void LH_CALL lh_openlibs(lua_State* L)
{
    luaL_openlibs(L);
}

LH_API void LH_CALL lh_sandbox(lua_State* L)
{
    luaL_sandbox(L);
}

LH_API void LH_CALL lh_sandboxthread(lua_State* L)
{
    luaL_sandboxthread(L);
}

LH_API lua_State* LH_CALL lh_newthread(lua_State* L)
{
    return lua_newthread(L);
}

LH_API lua_State* LH_CALL lh_mainthread(lua_State* L)
{
    return lua_mainthread(L);
}

LH_API void LH_CALL lh_resetthread(lua_State* L)
{
    lua_resetthread(L);
}

// ------------------------------------------------------------ compile and load

LH_API char* LH_CALL lh_compile(const char* source, size_t sourceLen, int32_t optimizationLevel, int32_t debugLevel, size_t* outSize)
{
    lua_CompileOptions opts;
    memset(&opts, 0, sizeof(opts));
    opts.optimizationLevel = optimizationLevel;
    opts.debugLevel = debugLevel;

    return luau_compile(source, sourceLen, &opts, outSize);
}

LH_API void LH_CALL lh_free(void* p)
{
    free(p);
}

LH_API int32_t LH_CALL lh_load(lua_State* L, const char* chunkname, const char* data, size_t size, int32_t env)
{
    return luau_load(L, chunkname, data, size, env);
}

// ------------------------------------------------------------------- calling

LH_API int32_t LH_CALL lh_pcall(lua_State* L, int32_t nargs, int32_t nresults, int32_t errfunc)
{
    return lua_pcall(L, nargs, nresults, errfunc);
}

LH_API void LH_CALL lh_call(lua_State* L, int32_t nargs, int32_t nresults)
{
    lua_call(L, nargs, nresults);
}

LH_API int32_t LH_CALL lh_resume(lua_State* L, lua_State* from, int32_t narg)
{
    return lua_resume(L, from, narg);
}

LH_API int32_t LH_CALL lh_status(lua_State* L)
{
    return lua_status(L);
}

LH_API int32_t LH_CALL lh_costatus(lua_State* L, lua_State* co)
{
    return lua_costatus(L, co);
}

LH_API int32_t LH_CALL lh_isyieldable(lua_State* L)
{
    return lua_isyieldable(L);
}

// ---------------------------------------------------------------------------
// protected operations
//
// Everything below can run a metamethod or raise on its own account - a readonly
// table, a bad key - and every one of them is called from managed code. An error
// raised here would unwind through that managed frame, so each runs under lua_pcall
// and reports LH_RAISED with the error object on top of the stack. The managed side
// turns that into an exception, which the dispatcher turns back into the same error.
//
// The common case is a plain table with no metatable, which cannot raise. It is
// tested for and served directly, because a protected call allocates a closure.
// ---------------------------------------------------------------------------

static bool lh_has_metatable(lua_State* L, int idx)
{
    if (!lua_getmetatable(L, idx))
        return false;

    lua_pop(L, 1);
    return true;
}

static bool lh_plain_table(lua_State* L, int idx)
{
    return lua_type(L, idx) == LUA_TTABLE && !lh_has_metatable(L, idx);
}

static bool lh_plain_writable(lua_State* L, int idx)
{
    return lh_plain_table(L, idx) && !lua_getreadonly(L, idx);
}

static bool lh_valid_key(lua_State* L, int idx)
{
    if (lua_isnoneornil(L, idx))
        return false;

    if (lua_type(L, idx) != LUA_TNUMBER)
        return true;

    double n = lua_tonumber(L, idx);
    return n == n;
}

static int lh_do_tostring(lua_State* L)
{
    luaL_tolstring(L, 1, NULL);
    return 1;
}

static int lh_do_gettable(lua_State* L)
{
    lua_gettable(L, 1);
    return 1;
}

static int lh_do_settable(lua_State* L)
{
    lua_settable(L, 1);
    return 0;
}

static int lh_do_rawset(lua_State* L)
{
    lua_rawset(L, 1);
    return 0;
}

static int lh_do_setmetatable(lua_State* L)
{
    lua_setmetatable(L, 1);
    return 0;
}

static int lh_do_equal(lua_State* L)
{
    lua_pushboolean(L, lua_equal(L, 1, 2));
    return 1;
}

static int lh_do_next(lua_State* L)
{
    return lua_next(L, 1) ? 2 : 0;
}

/// Calls fn protected with the value at idx, then the top `moved` values, which are
/// consumed whether or not it raises. False means the error object is on top.
static bool lh_protect(lua_State* L, lua_CFunction fn, int idx, int moved, int nresults)
{
    idx = lua_absindex(L, idx);
    lua_rawcheckstack(L, 3);

    int first = lua_gettop(L) - moved + 1;

    lua_pushcfunction(L, fn, NULL);
    lua_insert(L, first);
    lua_pushvalue(L, idx);
    lua_insert(L, first + 1);

    return lua_pcall(L, moved + 1, nresults, 0) == LUA_OK;
}

// --------------------------------------------------------------------- stack

LH_API int32_t LH_CALL lh_absindex(lua_State* L, int32_t idx)
{
    return lua_absindex(L, idx);
}

LH_API int32_t LH_CALL lh_gettop(lua_State* L)
{
    return lua_gettop(L);
}

LH_API void LH_CALL lh_settop(lua_State* L, int32_t idx)
{
    lua_settop(L, idx);
}

LH_API void LH_CALL lh_pop(lua_State* L, int32_t n)
{
    lua_pop(L, n);
}

LH_API void LH_CALL lh_pushvalue(lua_State* L, int32_t idx)
{
    lua_pushvalue(L, idx);
}

LH_API void LH_CALL lh_remove(lua_State* L, int32_t idx)
{
    lua_remove(L, idx);
}

LH_API void LH_CALL lh_insert(lua_State* L, int32_t idx)
{
    lua_insert(L, idx);
}

LH_API void LH_CALL lh_replace(lua_State* L, int32_t idx)
{
    lua_replace(L, idx);
}

LH_API int32_t LH_CALL lh_checkstack(lua_State* L, int32_t sz)
{
    return lua_checkstack(L, sz);
}

LH_API void LH_CALL lh_rawcheckstack(lua_State* L, int32_t sz)
{
    lua_rawcheckstack(L, sz);
}

LH_API void LH_CALL lh_xmove(lua_State* from, lua_State* to, int32_t n)
{
    lua_xmove(from, to, n);
}

LH_API void LH_CALL lh_xpush(lua_State* from, lua_State* to, int32_t idx)
{
    lua_xpush(from, to, idx);
}

// --------------------------------------------------------------------- types

LH_API int32_t LH_CALL lh_type(lua_State* L, int32_t idx)
{
    return lua_type(L, idx);
}

LH_API const char* LH_CALL lh_typename(lua_State* L, int32_t tp)
{
    return lua_typename(L, tp);
}

LH_API int32_t LH_CALL lh_isnumber(lua_State* L, int32_t idx)
{
    return lua_isnumber(L, idx);
}

LH_API int32_t LH_CALL lh_isstring(lua_State* L, int32_t idx)
{
    return lua_isstring(L, idx);
}

LH_API int32_t LH_CALL lh_iscfunction(lua_State* L, int32_t idx)
{
    return lua_iscfunction(L, idx);
}

LH_API int32_t LH_CALL lh_isLfunction(lua_State* L, int32_t idx)
{
    return lua_isLfunction(L, idx);
}

LH_API int32_t LH_CALL lh_isuserdata(lua_State* L, int32_t idx)
{
    return lua_isuserdata(L, idx);
}

LH_API int32_t LH_CALL lh_equal(lua_State* L, int32_t a, int32_t b)
{
    a = lua_absindex(L, a);
    b = lua_absindex(L, b);

    if (lua_isnone(L, a) || lua_isnone(L, b))
        return 0;

    lua_rawcheckstack(L, 1);
    lua_pushvalue(L, b);

    if (!lh_protect(L, lh_do_equal, a, 1, 1))
        return LH_RAISED;

    int32_t equal = lua_toboolean(L, -1);
    lua_pop(L, 1);
    return equal;
}

LH_API int32_t LH_CALL lh_rawequal(lua_State* L, int32_t a, int32_t b)
{
    return lua_rawequal(L, a, b);
}

LH_API int32_t LH_CALL lh_lessthan(lua_State* L, int32_t a, int32_t b)
{
    return lua_lessthan(L, a, b);
}

LH_API int32_t LH_CALL lh_objlen(lua_State* L, int32_t idx)
{
    return lua_objlen(L, idx);
}

// ------------------------------------------------------------------- reading

LH_API double LH_CALL lh_tonumberx(lua_State* L, int32_t idx, int32_t* isnum)
{
    int n = 0;
    double v = lua_tonumberx(L, idx, &n);
    if (isnum)
        *isnum = n;
    return v;
}

LH_API int32_t LH_CALL lh_tointegerx(lua_State* L, int32_t idx, int32_t* isnum)
{
    int n = 0;
    int v = lua_tointegerx(L, idx, &n);
    if (isnum)
        *isnum = n;
    return v;
}

LH_API int32_t LH_CALL lh_toboolean(lua_State* L, int32_t idx)
{
    return lua_toboolean(L, idx);
}

LH_API const char* LH_CALL lh_tolstring(lua_State* L, int32_t idx, size_t* len)
{
    return lua_tolstring(L, idx, len);
}

LH_API void* LH_CALL lh_touserdata(lua_State* L, int32_t idx)
{
    return lua_touserdata(L, idx);
}

LH_API void* LH_CALL lh_touserdatatagged(lua_State* L, int32_t idx, int32_t tag)
{
    return lua_touserdatatagged(L, idx, tag);
}

LH_API void* LH_CALL lh_tolightuserdata(lua_State* L, int32_t idx)
{
    return lua_tolightuserdata(L, idx);
}

LH_API lua_State* LH_CALL lh_tothread(lua_State* L, int32_t idx)
{
    return lua_tothread(L, idx);
}

LH_API const void* LH_CALL lh_topointer(lua_State* L, int32_t idx)
{
    return lua_topointer(L, idx);
}

LH_API int32_t LH_CALL lh_tovector(lua_State* L, int32_t idx, float* out)
{
    const LUA_VECTOR_TYPE* v = lua_tovector(L, idx);
    if (!v || !out)
        return 0;

    for (int i = 0; i < LUA_VECTOR_SIZE; i++)
        out[i] = (float)v[i];

    return LUA_VECTOR_SIZE;
}

LH_API int32_t LH_CALL lh_userdatatag(lua_State* L, int32_t idx)
{
    return lua_userdatatag(L, idx);
}

LH_API const char* LH_CALL lh_tostringmeta(lua_State* L, int32_t idx, size_t* len)
{
    if (!lh_has_metatable(L, idx))
        return luaL_tolstring(L, idx, len);

    if (!lh_protect(L, lh_do_tostring, idx, 0, 1))
        return NULL;

    return lua_tolstring(L, -1, len);
}

// ------------------------------------------------------------------- writing

LH_API void LH_CALL lh_pushnil(lua_State* L)
{
    lua_pushnil(L);
}

LH_API void LH_CALL lh_pushnumber(lua_State* L, double n)
{
    lua_pushnumber(L, n);
}

LH_API void LH_CALL lh_pushinteger(lua_State* L, int32_t n)
{
    lua_pushinteger(L, n);
}

LH_API void LH_CALL lh_pushboolean(lua_State* L, int32_t b)
{
    lua_pushboolean(L, b);
}

LH_API void LH_CALL lh_pushlstring(lua_State* L, const char* s, size_t len)
{
    lua_pushlstring(L, s, len);
}

LH_API void LH_CALL lh_pushvector(lua_State* L, float x, float y, float z)
{
#if LUA_VECTOR_SIZE == 4
    lua_pushvector(L, (LUA_VECTOR_TYPE)x, (LUA_VECTOR_TYPE)y, (LUA_VECTOR_TYPE)z, 0);
#else
    lua_pushvector(L, (LUA_VECTOR_TYPE)x, (LUA_VECTOR_TYPE)y, (LUA_VECTOR_TYPE)z);
#endif
}

LH_API void LH_CALL lh_pushlightuserdata(lua_State* L, void* p)
{
    lua_pushlightuserdata(L, p);
}

LH_API int32_t LH_CALL lh_pushthread(lua_State* L)
{
    return lua_pushthread(L);
}

LH_API void* LH_CALL lh_newuserdatatagged(lua_State* L, size_t sz, int32_t tag)
{
    return lua_newuserdatatagged(L, sz, tag);
}

LH_API void* LH_CALL lh_newuserdatataggedwithmetatable(lua_State* L, size_t sz, int32_t tag)
{
    return lua_newuserdatataggedwithmetatable(L, sz, tag);
}

LH_API void* LH_CALL lh_newbuffer(lua_State* L, size_t sz)
{
    return lua_newbuffer(L, sz);
}

LH_API void* LH_CALL lh_tobuffer(lua_State* L, int32_t idx, size_t* len)
{
    return lua_tobuffer(L, idx, len);
}

LH_API void LH_CALL lh_clonefunction(lua_State* L, int32_t idx)
{
    lua_clonefunction(L, idx);
}

LH_API void LH_CALL lh_concat(lua_State* L, int32_t n)
{
    lua_concat(L, n);
}

// -------------------------------------------------------------------- tables

LH_API void LH_CALL lh_createtable(lua_State* L, int32_t narr, int32_t nrec)
{
    lua_createtable(L, narr, nrec);
}

LH_API int32_t LH_CALL lh_gettable(lua_State* L, int32_t idx)
{
    if (lh_plain_table(L, idx))
        return lua_gettable(L, idx);

    return lh_protect(L, lh_do_gettable, idx, 1, 1) ? lua_type(L, -1) : LH_RAISED;
}

LH_API int32_t LH_CALL lh_getfield(lua_State* L, int32_t idx, const char* k)
{
    if (lh_plain_table(L, idx))
        return lua_getfield(L, idx, k);

    idx = lua_absindex(L, idx);
    lua_pushstring(L, k);
    return lh_gettable(L, idx);
}

LH_API int32_t LH_CALL lh_rawget(lua_State* L, int32_t idx)
{
    return lua_rawget(L, idx);
}

LH_API int32_t LH_CALL lh_rawgeti(lua_State* L, int32_t idx, int32_t n)
{
    return lua_rawgeti(L, idx, n);
}

LH_API int32_t LH_CALL lh_rawgetfield(lua_State* L, int32_t idx, const char* k)
{
    return lua_rawgetfield(L, idx, k);
}

LH_API int32_t LH_CALL lh_settable(lua_State* L, int32_t idx)
{
    if (lh_plain_writable(L, idx) && lh_valid_key(L, -2))
    {
        lua_settable(L, idx);
        return 0;
    }

    return lh_protect(L, lh_do_settable, idx, 2, 0) ? 0 : LH_RAISED;
}

LH_API int32_t LH_CALL lh_setfield(lua_State* L, int32_t idx, const char* k)
{
    if (lh_plain_writable(L, idx))
    {
        lua_setfield(L, idx, k);
        return 0;
    }

    idx = lua_absindex(L, idx);
    lua_pushstring(L, k);
    lua_insert(L, -2);
    return lh_settable(L, idx);
}

LH_API int32_t LH_CALL lh_rawset(lua_State* L, int32_t idx)
{
    if (!lua_getreadonly(L, idx) && lh_valid_key(L, -2))
    {
        lua_rawset(L, idx);
        return 0;
    }

    return lh_protect(L, lh_do_rawset, idx, 2, 0) ? 0 : LH_RAISED;
}

LH_API int32_t LH_CALL lh_rawseti(lua_State* L, int32_t idx, int32_t n)
{
    if (!lua_getreadonly(L, idx))
    {
        lua_rawseti(L, idx, n);
        return 0;
    }

    idx = lua_absindex(L, idx);
    lua_pushinteger(L, n);
    lua_insert(L, -2);
    return lh_rawset(L, idx);
}

LH_API int32_t LH_CALL lh_rawsetfield(lua_State* L, int32_t idx, const char* k)
{
    if (!lua_getreadonly(L, idx))
    {
        lua_rawsetfield(L, idx, k);
        return 0;
    }

    idx = lua_absindex(L, idx);
    lua_pushstring(L, k);
    lua_insert(L, -2);
    return lh_rawset(L, idx);
}

LH_API int32_t LH_CALL lh_next(lua_State* L, int32_t idx)
{
    int before = lua_gettop(L) - 1; // the key is consumed either way

    if (!lh_protect(L, lh_do_next, idx, 1, LUA_MULTRET))
        return LH_RAISED;

    return lua_gettop(L) > before;
}

LH_API int32_t LH_CALL lh_rawiter(lua_State* L, int32_t idx, int32_t iter)
{
    return lua_rawiter(L, idx, iter);
}

LH_API void LH_CALL lh_cleartable(lua_State* L, int32_t idx)
{
    lua_cleartable(L, idx);
}

LH_API int32_t LH_CALL lh_getglobal(lua_State* L, const char* k)
{
    return lh_getfield(L, LUA_GLOBALSINDEX, k);
}

LH_API int32_t LH_CALL lh_setglobal(lua_State* L, const char* k)
{
    return lh_setfield(L, LUA_GLOBALSINDEX, k);
}

// ---------------------------------------------------------------- metatables

LH_API int32_t LH_CALL lh_getmetatable(lua_State* L, int32_t idx)
{
    return lua_getmetatable(L, idx);
}

LH_API int32_t LH_CALL lh_setmetatable(lua_State* L, int32_t idx)
{
    if (lua_type(L, idx) == LUA_TTABLE && lua_getreadonly(L, idx))
        return lh_protect(L, lh_do_setmetatable, idx, 1, 0) ? 1 : LH_RAISED;

    return lua_setmetatable(L, idx);
}

// Luau checks that these are handed a table only in a debug build. In release it
// reads whatever is at idx as one, which is an access violation for anything else.

LH_API void LH_CALL lh_setreadonly(lua_State* L, int32_t idx, int32_t enabled)
{
    if (lua_type(L, idx) == LUA_TTABLE)
        lua_setreadonly(L, idx, enabled);
}

LH_API int32_t LH_CALL lh_getreadonly(lua_State* L, int32_t idx)
{
    return lua_type(L, idx) == LUA_TTABLE && lua_getreadonly(L, idx);
}

LH_API void LH_CALL lh_setsafeenv(lua_State* L, int32_t idx, int32_t enabled)
{
    lua_setsafeenv(L, idx, enabled);
}

LH_API void LH_CALL lh_getfenv(lua_State* L, int32_t idx)
{
    lua_getfenv(L, idx);
}

LH_API int32_t LH_CALL lh_setfenv(lua_State* L, int32_t idx)
{
    return lua_setfenv(L, idx);
}

LH_API void LH_CALL lh_setuserdatametatable(lua_State* L, int32_t tag)
{
    lua_setuserdatametatable(L, tag);
}

LH_API void LH_CALL lh_getuserdatametatable(lua_State* L, int32_t tag)
{
    lua_getuserdatametatable(L, tag);
}

// ----------------------------------------------------------------- registry

LH_API int32_t LH_CALL lh_ref(lua_State* L, int32_t idx)
{
    return lua_ref(L, idx);
}

LH_API void LH_CALL lh_unref(lua_State* L, int32_t ref)
{
    lua_unref(L, ref);
}

LH_API int32_t LH_CALL lh_getref(lua_State* L, int32_t ref)
{
    return lua_getref(L, ref);
}

// ----------------------------------------------------------------------- gc

LH_API int32_t LH_CALL lh_gc(lua_State* L, int32_t what, int32_t data)
{
    return lua_gc(L, what, data);
}

LH_API size_t LH_CALL lh_totalbytes(lua_State* L, int32_t category)
{
    return lua_totalbytes(L, category);
}

// -------------------------------------------------------------------- debug

LH_API const char* LH_CALL lh_debugtrace(lua_State* L)
{
    return lua_debugtrace(L);
}

LH_API int32_t LH_CALL lh_stackdepth(lua_State* L)
{
    return lua_stackdepth(L);
}

static void lh_copy_str(char* dst, int32_t cap, const char* src)
{
    if (!dst || cap <= 0)
        return;

    if (!src)
    {
        dst[0] = '\0';
        return;
    }

    strncpy(dst, src, (size_t)cap - 1);
    dst[cap - 1] = '\0';
}

LH_API int32_t LH_CALL lh_getinfo(
    lua_State* L, int32_t level, const char* what, char* source, int32_t sourceLen, char* name, int32_t nameLen, int32_t* currentline)
{
    lua_Debug ar;
    memset(&ar, 0, sizeof(ar));

    if (!lua_getinfo(L, level, what, &ar))
        return 0;

    lh_copy_str(source, sourceLen, ar.short_src);
    lh_copy_str(name, nameLen, ar.name);

    if (currentline)
        *currentline = ar.currentline;

    return 1;
}

/// Everything lua_Debug carries, in one call, for debug.getinfo. The managed side wants
/// nine fields and lh_getinfo returns three; asking for them one letter at a time would
/// walk the call stack once per field.
///
/// `source` and `what` are the VM's own: "=[C]" and "C" for a C closure, the chunk's
/// source and "Lua" otherwise. A C closure reaches here deliberately - UNC's getinfo
/// describes one, unlike the rest of the debug library, which refuses it for want of a
/// prototype.
LH_API int32_t LH_CALL lh_getinfoex(lua_State* L, int32_t level, char* source, int32_t sourceLen, char* shortSrc,
    int32_t shortSrcLen, char* name, int32_t nameLen, char* what, int32_t whatLen, int32_t* currentline, int32_t* nupvals,
    int32_t* nparams, int32_t* isvararg)
{
    lua_Debug ar;
    memset(&ar, 0, sizeof(ar));

    if (!lua_getinfo(L, level, "slnau", &ar))
        return 0;

    lh_copy_str(source, sourceLen, ar.source);
    lh_copy_str(shortSrc, shortSrcLen, ar.short_src);
    lh_copy_str(name, nameLen, ar.name);
    lh_copy_str(what, whatLen, ar.what);

    if (currentline)
        *currentline = ar.currentline;

    if (nupvals)
        *nupvals = ar.nupvals;

    if (nparams)
        *nparams = ar.nparams;

    if (isvararg)
        *isvararg = ar.isvararg;

    return 1;
}

/// Pushes upvalue `n` (1-based) of the function at `idx`. 1 on success, 0 on a bad
/// index having pushed nothing.
LH_API int32_t LH_CALL lh_getupvalue(lua_State* L, int32_t idx, int32_t n)
{
    return lua_getupvalue(L, idx, n) != NULL ? 1 : 0;
}

/// Pops the value on top of the stack into upvalue `n` of the function at `idx`.
/// 1 on success; 0 having left the value in place if the index is not a valid upvalue.
LH_API int32_t LH_CALL lh_setupvalue(lua_State* L, int32_t idx, int32_t n)
{
    return lua_setupvalue(L, idx, n) != NULL ? 1 : 0;
}

/// Pushes the function running at `level` (0 is the running one). 1 on success, 0
/// having pushed nothing if there is no such frame.
///
/// This is what lets the debug library accept a stack level where it accepts a
/// function: it resolves the level to the function itself and everything downstream
/// works on the function.
LH_API int32_t LH_CALL lh_pushfunctionatlevel(lua_State* L, int32_t level)
{
    lua_Debug ar;
    memset(&ar, 0, sizeof(ar));

    return lua_getinfo(L, level, "f", &ar);
}
