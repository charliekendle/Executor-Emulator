// LuauHost - a narrow, stable C ABI over the Luau VM and compiler.
//
// Luau's own headers declare their functions with `LUA_API extern`, which under a
// C++ compiler yields C++-mangled symbols. Rather than enabling LUAU_EXTERN_C and
// depending on Luau's export shape, this library statically links the Luau VM,
// compiler and AST and re-publishes the subset the emulator needs behind an
// explicit, versioned `lh_` prefix with C linkage and cdecl.
//
// Two things here are not simple pass-throughs:
//   * host functions  - managed code cannot be a lua_CFunction directly without
//                       risking a managed exception unwinding through the VM, so
//                       calls route through lh_trampoline (see luauhost.cpp).
//   * execution control - the interrupt callback fires at every loop back edge, so
//                       it must never call into managed code. It polls a plain
//                       struct instead (lh_Control).
#pragma once

#include <stddef.h>
#include <stdint.h>

#if defined(_WIN32)
#if defined(LUAUHOST_BUILD)
#define LH_API extern "C" __declspec(dllexport)
#else
#define LH_API extern "C" __declspec(dllimport)
#endif
#else
#define LH_API extern "C" __attribute__((visibility("default")))
#endif

#define LH_CALL __cdecl

typedef struct lua_State lua_State;

// Cooperative stop/timeout flag polled by the VM at safepoints.
// Laid out so the managed side can write `cancel` from another thread.
typedef struct lh_Control
{
    volatile int32_t cancel;      // non-zero => raise "execution stopped" at next safepoint
    volatile double deadline;     // absolute lh_clock() value; <= 0 disables the timeout
    volatile int32_t timedOut;    // set by the VM when the deadline tripped
} lh_Control;

// Managed dispatch entry point. `id` identifies which host function was called.
// Return >= 0 for the number of results, or -1 to signal "error object is on top
// of the stack" - the trampoline then raises it from native code - or LH_HOST_YIELD
// to yield the calling thread with no results.
#define LH_HOST_YIELD (-2)
typedef int32_t(LH_CALL* lh_HostDispatch)(lua_State* L, int32_t id);

// -------------------------------------------------------- hooking results
// Outcomes of lh_hookfunction. The failures are shape constraints of Luau's closure
// layout, not policy: a closure's upvalue array is sized at allocation.
#define LH_HOOK_OK                 0
#define LH_HOOK_NOT_FUNCTION      -1
#define LH_HOOK_TOO_MANY_UPVALUES -2
#define LH_HOOK_NO_UPVALUE_SLOT   -3
#define LH_HOOK_NEEDS_LUA_WRAPPER -4

LH_API int32_t LH_CALL lh_hookfunction(lua_State* L, int32_t targetIdx, int32_t replIdx);
LH_API int32_t LH_CALL lh_isc_function(lua_State* L, int32_t idx);
LH_API int32_t LH_CALL lh_clonecclosure(lua_State* L, int32_t idx);
LH_API int32_t LH_CALL lh_nupvalues(lua_State* L, int32_t idx);
LH_API const char* LH_CALL lh_namecallatom(lua_State* L);
LH_API void LH_CALL lh_setthreaddata(lua_State* L, void* data);
LH_API void* LH_CALL lh_getthreaddata(lua_State* L);
// Clones a Lua closure, giving a callable copy of the original before it is hooked.
// Luau only permits this for Lua closures; check lh_isc_function first.
LH_API void LH_CALL lh_clonefunction(lua_State* L, int32_t idx);

// Replaces the function on top of the stack with a C closure that forwards to it.
// The wrapper carries ZERO upvalues - the target lives in a weak-keyed registry table
// and the forwarder finds it from its own stack frame - and is yieldable, because it
// is pushed with a continuation and calls through lua_pcallyieldable.
// Returns 1, or 0 without touching the stack if the top is not a function.
LH_API int32_t LH_CALL lh_pushnewcclosure(lua_State* L, const char* debugname);

// The same for an engine function the prelude writes in Luau: a C closure as a client's is,
// that isexecutorclosure does not claim and whose errors carry its caller's position.
LH_API int32_t LH_CALL lh_pushenginefunction(lua_State* L, const char* debugname);

// Pushes the function wrapped by the C closure at `idx`, or returns 0 having pushed
// nothing if it is not one of ours.
LH_API int32_t LH_CALL lh_getcclosuretarget(lua_State* L, int32_t idx);

// The address of the one trampoline every host function runs through, so the hooking
// unit can recognise a closure the emulator created without reaching across files.
LH_API void* LH_CALL lh_trampoline_address(void);

// Pushes a `type` that answers "userdata" for a table whose metatable lh_markopaque marked.
// Roblox's value types are userdata, and this emulator's are tables.
LH_API void LH_CALL lh_pushtypefunction(lua_State* L);

// Pushes seal(table, metatable), for the prelude alone: a script could use it to change the
// metatable of a table that has a protected one.
LH_API void LH_CALL lh_pushsealfunction(lua_State* L);

// Marks the metatable at `idx`, which must be a table that is not read-only: nothing here
// checks (landmine 14).
LH_API void LH_CALL lh_markopaque(lua_State* L, int32_t idx);

// 1 if the C closure at `idx` is a newcclosure wrapper. 0 for anything else.
LH_API int32_t LH_CALL lh_isexecutorcclosure(lua_State* L, int32_t idx);

// The managed id of the host function at `idx`, or -1 if it is not a host function.
// Host functions share one body, so the id is what tells them apart; the managed
// registry knows from it whether the function is the executor's own or a stand-in for
// something the Roblox engine provides.
LH_API int32_t LH_CALL lh_hostfunctionid(lua_State* L, int32_t idx);

// Serialises the Lua closure at `idx` as its constants followed by its instructions,
// which is what sUNC specifies getfunctionhash to hash. Returns the number of bytes the
// function needs - which may exceed `cap`, in which case nothing was written and the
// caller should retry with a larger buffer - or 0 if `idx` is not a Lua closure.
LH_API int32_t LH_CALL lh_protobytes(lua_State* L, int32_t idx, uint8_t* out, int32_t cap);

// --------------------------------------------------------- debug library
// Outcomes of the lh_proto_* / lh_stack_* calls. They report rather than raise: a Luau
// error raised here would unwind through the managed caller, so the managed side turns
// the code into a Luau error from inside its host function.
#define LH_DBG_OK                0
#define LH_DBG_NOT_FUNCTION     -1
#define LH_DBG_C_CLOSURE        -2  // the value is a C closure, which has no Proto
#define LH_DBG_OUT_OF_RANGE     -3
#define LH_DBG_NO_LEVEL         -4  // no such call frame
#define LH_DBG_OPAQUE_CONSTANT  -5  // a table template or nested closure: no script value
#define LH_DBG_TYPE_MISMATCH    -6  // setconstant with a type the slot does not already hold
#define LH_DBG_NO_STACK         -7

// Constants and nested prototypes of a Lua closure, 1-based. The size calls return a
// count, or a negative LH_DBG_* code. lh_proto_getconstant and lh_proto_pushproto
// return 1 having pushed a value.
LH_API int32_t LH_CALL lh_proto_sizek(lua_State* L, int32_t idx);
LH_API int32_t LH_CALL lh_proto_getconstant(lua_State* L, int32_t idx, int32_t n);
// `valueIdx` must be positive and absolute. The replacement must have the same type as
// the constant it replaces; the instruction reading that slot assumes its type.
LH_API int32_t LH_CALL lh_proto_setconstant(lua_State* L, int32_t idx, int32_t n, int32_t valueIdx);
LH_API int32_t LH_CALL lh_proto_sizep(lua_State* L, int32_t idx);
LH_API int32_t LH_CALL lh_proto_pushproto(lua_State* L, int32_t idx, int32_t n);
// Pushes a table of the closures currently alive over nested prototype `n`. A real heap
// walk - a prototype does not record which closures were built from it.
LH_API int32_t LH_CALL lh_proto_pushactive(lua_State* L, int32_t idx, int32_t n);
// The prototype's upvalue count, which is what bounds lh_getupvalue. Distinct from
// lh_nupvalues, which reports the closure's own count: after a hook that can be more.
LH_API int32_t LH_CALL lh_proto_nups(lua_State* L, int32_t idx);
// The innermost Lua closure at or above `level`, as an opaque identity, pushing nothing.
LH_API const void* LH_CALL lh_enclosingluaclosure(lua_State* L, int32_t level);

// Calls `visit` once for every live string in the VM whose length is in [minLen, maxLen],
// for the environment log's decoded strings. Pushes nothing, allocates nothing and runs no
// Luau code; `visit` must not touch the VM. Returns how many strings were visited.
typedef void (LH_CALL* lh_string_visitor)(void* context, const char* data, int32_t len);
LH_API int32_t LH_CALL lh_visitstrings(lua_State* L, int32_t minLen, int32_t maxLen, lh_string_visitor visit, void* context);

// Stack slots of a call frame. Level 0 is the running function, so inside a host
// function it is always that host function's own C closure.
LH_API int32_t LH_CALL lh_stack_size(lua_State* L, int32_t level);
LH_API int32_t LH_CALL lh_stack_get(lua_State* L, int32_t level, int32_t slot);
LH_API int32_t LH_CALL lh_stack_set(lua_State* L, int32_t level, int32_t slot, int32_t valueIdx);

// Pushes the function running at `level` (0 is the running one), which is what lets the
// debug library accept a stack level wherever it accepts a function.
LH_API int32_t LH_CALL lh_pushfunctionatlevel(lua_State* L, int32_t level);

// Upvalues, 1-based, over the public lua_getupvalue / lua_setupvalue. 1 on success;
// lh_setupvalue pops the value only when it succeeds.
LH_API int32_t LH_CALL lh_getupvalue(lua_State* L, int32_t idx, int32_t n);
LH_API int32_t LH_CALL lh_setupvalue(lua_State* L, int32_t idx, int32_t n);

// ---------------------------------------------------------------- library info
LH_API const char* LH_CALL lh_version(void);
LH_API double LH_CALL lh_clock(void);

// Pseudo-indices are derived from LUAI_MAXCSTACK, so they are queried rather than
// hardcoded on the managed side.
LH_API int32_t LH_CALL lh_registryindex(void);
LH_API int32_t LH_CALL lh_environindex(void);
LH_API int32_t LH_CALL lh_globalsindex(void);
LH_API int32_t LH_CALL lh_upvalueindex(int32_t i);

// ------------------------------------------------------------ state life cycle
LH_API lua_State* LH_CALL lh_newstate(void);
LH_API void LH_CALL lh_close(lua_State* L);
LH_API void LH_CALL lh_openlibs(lua_State* L);
LH_API void LH_CALL lh_sandbox(lua_State* L);
LH_API void LH_CALL lh_sandboxthread(lua_State* L);
LH_API lua_State* LH_CALL lh_newthread(lua_State* L);
LH_API lua_State* LH_CALL lh_mainthread(lua_State* L);
LH_API void LH_CALL lh_resetthread(lua_State* L);

// --------------------------------------------------------- execution control

// lh_control_poll results.
#define LH_CONTROL_RUNNING 0
#define LH_CONTROL_CANCELLED 1
#define LH_CONTROL_TIMED_OUT 2

// Returned by an operation that raised a Luau error, which is left on top of the
// stack. Clear of every lua_Type and boolean these functions otherwise return.
#define LH_RAISED (-100)

LH_API lh_Control* LH_CALL lh_control_create(void);
LH_API void LH_CALL lh_control_free(lh_Control* c);
LH_API void LH_CALL lh_control_cancel(lh_Control* c);
LH_API void LH_CALL lh_control_reset(lh_Control* c);
LH_API void LH_CALL lh_control_set_timeout(lh_Control* c, double seconds);
LH_API int32_t LH_CALL lh_control_poll(lh_Control* c);
LH_API void LH_CALL lh_attach_control(lua_State* L, lh_Control* c);

// ------------------------------------------------------------ host functions
LH_API void LH_CALL lh_set_host_dispatch(lh_HostDispatch fn);
LH_API void LH_CALL lh_pushhostfunction(lua_State* L, int32_t id, const char* debugname, int32_t nup);

// ------------------------------------------------------------ compile and load
// Returns malloc'd bytecode (free with lh_free). On a compile error the bytecode
// encodes the message and lh_load surfaces it as a normal load failure.
LH_API char* LH_CALL lh_compile(const char* source, size_t sourceLen, int32_t optimizationLevel, int32_t debugLevel, size_t* outSize);
LH_API void LH_CALL lh_free(void* p);
LH_API int32_t LH_CALL lh_load(lua_State* L, const char* chunkname, const char* data, size_t size, int32_t env);

// ------------------------------------------------------------------- calling
LH_API int32_t LH_CALL lh_pcall(lua_State* L, int32_t nargs, int32_t nresults, int32_t errfunc);
LH_API void LH_CALL lh_call(lua_State* L, int32_t nargs, int32_t nresults);
LH_API int32_t LH_CALL lh_resume(lua_State* L, lua_State* from, int32_t narg);
LH_API int32_t LH_CALL lh_status(lua_State* L);
LH_API int32_t LH_CALL lh_costatus(lua_State* L, lua_State* co);
LH_API int32_t LH_CALL lh_isyieldable(lua_State* L);

// --------------------------------------------------------------------- stack
LH_API int32_t LH_CALL lh_absindex(lua_State* L, int32_t idx);
LH_API int32_t LH_CALL lh_gettop(lua_State* L);
LH_API void LH_CALL lh_settop(lua_State* L, int32_t idx);
LH_API void LH_CALL lh_pop(lua_State* L, int32_t n);
LH_API void LH_CALL lh_pushvalue(lua_State* L, int32_t idx);
LH_API void LH_CALL lh_remove(lua_State* L, int32_t idx);
LH_API void LH_CALL lh_insert(lua_State* L, int32_t idx);
LH_API void LH_CALL lh_replace(lua_State* L, int32_t idx);
LH_API int32_t LH_CALL lh_checkstack(lua_State* L, int32_t sz);
LH_API void LH_CALL lh_rawcheckstack(lua_State* L, int32_t sz);
LH_API void LH_CALL lh_xmove(lua_State* from, lua_State* to, int32_t n);
LH_API void LH_CALL lh_xpush(lua_State* from, lua_State* to, int32_t idx);

// --------------------------------------------------------------------- types
LH_API int32_t LH_CALL lh_type(lua_State* L, int32_t idx);
LH_API const char* LH_CALL lh_typename(lua_State* L, int32_t tp);
LH_API int32_t LH_CALL lh_isnumber(lua_State* L, int32_t idx);
LH_API int32_t LH_CALL lh_isstring(lua_State* L, int32_t idx);
LH_API int32_t LH_CALL lh_iscfunction(lua_State* L, int32_t idx);
LH_API int32_t LH_CALL lh_isLfunction(lua_State* L, int32_t idx);
LH_API int32_t LH_CALL lh_isuserdata(lua_State* L, int32_t idx);
LH_API int32_t LH_CALL lh_equal(lua_State* L, int32_t a, int32_t b);
LH_API int32_t LH_CALL lh_rawequal(lua_State* L, int32_t a, int32_t b);
LH_API int32_t LH_CALL lh_lessthan(lua_State* L, int32_t a, int32_t b);
LH_API int32_t LH_CALL lh_objlen(lua_State* L, int32_t idx);

// ------------------------------------------------------------------- reading
LH_API double LH_CALL lh_tonumberx(lua_State* L, int32_t idx, int32_t* isnum);
LH_API int32_t LH_CALL lh_tointegerx(lua_State* L, int32_t idx, int32_t* isnum);
LH_API int32_t LH_CALL lh_toboolean(lua_State* L, int32_t idx);
LH_API const char* LH_CALL lh_tolstring(lua_State* L, int32_t idx, size_t* len);
LH_API void* LH_CALL lh_touserdata(lua_State* L, int32_t idx);
LH_API void* LH_CALL lh_touserdatatagged(lua_State* L, int32_t idx, int32_t tag);
LH_API void* LH_CALL lh_tolightuserdata(lua_State* L, int32_t idx);
LH_API lua_State* LH_CALL lh_tothread(lua_State* L, int32_t idx);
LH_API const void* LH_CALL lh_topointer(lua_State* L, int32_t idx);
LH_API int32_t LH_CALL lh_tovector(lua_State* L, int32_t idx, float* out);
LH_API int32_t LH_CALL lh_userdatatag(lua_State* L, int32_t idx);
// luaL_tolstring: __tostring-aware conversion, pushes the result.
LH_API const char* LH_CALL lh_tostringmeta(lua_State* L, int32_t idx, size_t* len);

// ------------------------------------------------------------------- writing
LH_API void LH_CALL lh_pushnil(lua_State* L);
LH_API void LH_CALL lh_pushnumber(lua_State* L, double n);
LH_API void LH_CALL lh_pushinteger(lua_State* L, int32_t n);
LH_API void LH_CALL lh_pushboolean(lua_State* L, int32_t b);
LH_API void LH_CALL lh_pushlstring(lua_State* L, const char* s, size_t len);
LH_API void LH_CALL lh_pushvector(lua_State* L, float x, float y, float z);
LH_API void LH_CALL lh_pushlightuserdata(lua_State* L, void* p);
LH_API int32_t LH_CALL lh_pushthread(lua_State* L);
LH_API void* LH_CALL lh_newuserdatatagged(lua_State* L, size_t sz, int32_t tag);
// Creates a tagged userdata already wearing the metatable registered for that tag with
// lh_setuserdatametatable. Use this rather than creating the userdata and then trying to
// attach a metatable: lh_setuserdatametatable REGISTERS a tag's metatable (popping a
// table), it does not apply one to a value.
LH_API void* LH_CALL lh_newuserdatataggedwithmetatable(lua_State* L, size_t sz, int32_t tag);
// Pushes a zero-filled buffer of `sz` bytes and returns its storage.
LH_API void* LH_CALL lh_newbuffer(lua_State* L, size_t sz);
// A buffer's storage and length, or NULL for any other type - safe on anything.
LH_API void* LH_CALL lh_tobuffer(lua_State* L, int32_t idx, size_t* len);
LH_API void LH_CALL lh_concat(lua_State* L, int32_t n);

// -------------------------------------------------------------------- tables
LH_API void LH_CALL lh_createtable(lua_State* L, int32_t narr, int32_t nrec);
LH_API int32_t LH_CALL lh_gettable(lua_State* L, int32_t idx);
LH_API int32_t LH_CALL lh_getfield(lua_State* L, int32_t idx, const char* k);
LH_API int32_t LH_CALL lh_rawget(lua_State* L, int32_t idx);
LH_API int32_t LH_CALL lh_rawgeti(lua_State* L, int32_t idx, int32_t n);
LH_API int32_t LH_CALL lh_rawgetfield(lua_State* L, int32_t idx, const char* k);
LH_API int32_t LH_CALL lh_settable(lua_State* L, int32_t idx);
LH_API int32_t LH_CALL lh_setfield(lua_State* L, int32_t idx, const char* k);
LH_API int32_t LH_CALL lh_rawset(lua_State* L, int32_t idx);
LH_API int32_t LH_CALL lh_rawseti(lua_State* L, int32_t idx, int32_t n);
LH_API int32_t LH_CALL lh_rawsetfield(lua_State* L, int32_t idx, const char* k);
LH_API int32_t LH_CALL lh_next(lua_State* L, int32_t idx);
LH_API int32_t LH_CALL lh_rawiter(lua_State* L, int32_t idx, int32_t iter);
LH_API void LH_CALL lh_cleartable(lua_State* L, int32_t idx);
LH_API int32_t LH_CALL lh_getglobal(lua_State* L, const char* k);
LH_API int32_t LH_CALL lh_setglobal(lua_State* L, const char* k);

// ---------------------------------------------------------------- metatables
LH_API int32_t LH_CALL lh_getmetatable(lua_State* L, int32_t idx);
LH_API int32_t LH_CALL lh_setmetatable(lua_State* L, int32_t idx);
LH_API void LH_CALL lh_setreadonly(lua_State* L, int32_t idx, int32_t enabled);
LH_API int32_t LH_CALL lh_getreadonly(lua_State* L, int32_t idx);
LH_API void LH_CALL lh_setsafeenv(lua_State* L, int32_t idx, int32_t enabled);
LH_API void LH_CALL lh_getfenv(lua_State* L, int32_t idx);
LH_API int32_t LH_CALL lh_setfenv(lua_State* L, int32_t idx);
LH_API void LH_CALL lh_setuserdatametatable(lua_State* L, int32_t tag);
LH_API void LH_CALL lh_getuserdatametatable(lua_State* L, int32_t tag);

// ----------------------------------------------------------------- registry
LH_API int32_t LH_CALL lh_ref(lua_State* L, int32_t idx);
LH_API void LH_CALL lh_unref(lua_State* L, int32_t ref);
LH_API int32_t LH_CALL lh_getref(lua_State* L, int32_t ref);

// ----------------------------------------------------------------------- gc
LH_API int32_t LH_CALL lh_gc(lua_State* L, int32_t what, int32_t data);
LH_API size_t LH_CALL lh_totalbytes(lua_State* L, int32_t category);

// -------------------------------------------------------------------- debug
LH_API const char* LH_CALL lh_debugtrace(lua_State* L);
LH_API int32_t LH_CALL lh_stackdepth(lua_State* L);
// Fills caller-supplied buffers; returns 1 on success. `what` follows lua_getinfo.
LH_API int32_t LH_CALL lh_getinfo(lua_State* L, int32_t level, const char* what, char* source, int32_t sourceLen, char* name, int32_t nameLen, int32_t* currentline);
// Everything lua_Debug carries, for debug.getinfo. A negative level is a stack index
// holding a function, as lua_getinfo defines it. 1 on success.
LH_API int32_t LH_CALL lh_getinfoex(lua_State* L, int32_t level, char* source, int32_t sourceLen, char* shortSrc,
    int32_t shortSrcLen, char* name, int32_t nameLen, char* what, int32_t whatLen, int32_t* currentline, int32_t* nupvals,
    int32_t* nparams, int32_t* isvararg);
