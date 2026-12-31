using System.Runtime.InteropServices;

namespace Emulator.Luau;

/// <summary>
/// Raw P/Invoke surface for LuauHost.dll. Every entry point is cdecl and uses the
/// <c>lh_</c> prefix published by native/LuauHost/include/luauhost.h.
/// </summary>
/// <remarks>
/// Strings crossing this boundary are byte strings, not UTF-16: Luau strings may
/// contain embedded NULs and are not required to be valid UTF-8. Everything here
/// therefore takes <c>byte*</c>/length pairs and conversion lives in <see cref="Lua"/>.
/// </remarks>
internal static unsafe partial class LuauNative
{
    internal const string Library = "LuauHost";

    static LuauNative()
    {
        NativeLibraryResolver.Register();
    }

    // ------------------------------------------------------------ library info

    [LibraryImport(Library, EntryPoint = "lh_version")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial IntPtr Version();

    [LibraryImport(Library, EntryPoint = "lh_clock")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial double Clock();

    [LibraryImport(Library, EntryPoint = "lh_registryindex")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int RegistryIndex();

    [LibraryImport(Library, EntryPoint = "lh_environindex")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int EnvironIndex();

    [LibraryImport(Library, EntryPoint = "lh_globalsindex")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int GlobalsIndex();

    [LibraryImport(Library, EntryPoint = "lh_upvalueindex")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int UpvalueIndex(int i);

    // ------------------------------------------------------- state life cycle

    [LibraryImport(Library, EntryPoint = "lh_newstate")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial IntPtr NewState();

    [LibraryImport(Library, EntryPoint = "lh_close")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void Close(IntPtr L);

    [LibraryImport(Library, EntryPoint = "lh_openlibs")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void OpenLibs(IntPtr L);

    [LibraryImport(Library, EntryPoint = "lh_pushtypefunction")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void PushTypeFunction(IntPtr L);

    [LibraryImport(Library, EntryPoint = "lh_pushsealfunction")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void PushSealFunction(IntPtr L);

    [LibraryImport(Library, EntryPoint = "lh_markopaque")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void MarkOpaque(IntPtr L, int idx);

    [LibraryImport(Library, EntryPoint = "lh_sandbox")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void Sandbox(IntPtr L);

    [LibraryImport(Library, EntryPoint = "lh_sandboxthread")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void SandboxThread(IntPtr L);

    [LibraryImport(Library, EntryPoint = "lh_newthread")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial IntPtr NewThread(IntPtr L);

    [LibraryImport(Library, EntryPoint = "lh_mainthread")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial IntPtr MainThread(IntPtr L);

    [LibraryImport(Library, EntryPoint = "lh_resetthread")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void ResetThread(IntPtr L);

    // ------------------------------------------------------ execution control

    [LibraryImport(Library, EntryPoint = "lh_control_create")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial IntPtr ControlCreate();

    [LibraryImport(Library, EntryPoint = "lh_control_free")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void ControlFree(IntPtr c);

    [LibraryImport(Library, EntryPoint = "lh_control_cancel")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void ControlCancel(IntPtr c);

    [LibraryImport(Library, EntryPoint = "lh_control_reset")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void ControlReset(IntPtr c);

    [LibraryImport(Library, EntryPoint = "lh_control_set_timeout")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void ControlSetTimeout(IntPtr c, double seconds);

    [LibraryImport(Library, EntryPoint = "lh_control_poll")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int ControlPoll(IntPtr c);

    [LibraryImport(Library, EntryPoint = "lh_attach_control")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void AttachControl(IntPtr L, IntPtr c);

    // ---------------------------------------------------------- host functions

    [LibraryImport(Library, EntryPoint = "lh_set_host_dispatch")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void SetHostDispatch(delegate* unmanaged[Cdecl]<IntPtr, int, int> fn);

    [LibraryImport(Library, EntryPoint = "lh_pushhostfunction")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void PushHostFunction(IntPtr L, int id, byte* debugname, int nup);

    // ---------------------------------------------------------- compile / load

    [LibraryImport(Library, EntryPoint = "lh_compile")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial IntPtr Compile(byte* source, nuint sourceLen, int optimizationLevel, int debugLevel, out nuint outSize);

    [LibraryImport(Library, EntryPoint = "lh_free")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void Free(IntPtr p);

    [LibraryImport(Library, EntryPoint = "lh_load")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int Load(IntPtr L, byte* chunkname, byte* data, nuint size, int env);

    // ----------------------------------------------------------------- calling

    [LibraryImport(Library, EntryPoint = "lh_pcall")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int PCall(IntPtr L, int nargs, int nresults, int errfunc);

    [LibraryImport(Library, EntryPoint = "lh_call")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void CallFn(IntPtr L, int nargs, int nresults);

    [LibraryImport(Library, EntryPoint = "lh_resume")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int Resume(IntPtr L, IntPtr from, int narg);

    [LibraryImport(Library, EntryPoint = "lh_status")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int Status(IntPtr L);

    [LibraryImport(Library, EntryPoint = "lh_costatus")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int CoStatus(IntPtr L, IntPtr co);

    [LibraryImport(Library, EntryPoint = "lh_isyieldable")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int IsYieldable(IntPtr L);

    // ------------------------------------------------------------------- stack

    [LibraryImport(Library, EntryPoint = "lh_absindex")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int AbsIndex(IntPtr L, int idx);

    [LibraryImport(Library, EntryPoint = "lh_gettop")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int GetTop(IntPtr L);

    [LibraryImport(Library, EntryPoint = "lh_settop")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void SetTop(IntPtr L, int idx);

    [LibraryImport(Library, EntryPoint = "lh_pop")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void Pop(IntPtr L, int n);

    [LibraryImport(Library, EntryPoint = "lh_pushvalue")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void PushValue(IntPtr L, int idx);

    [LibraryImport(Library, EntryPoint = "lh_remove")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void Remove(IntPtr L, int idx);

    [LibraryImport(Library, EntryPoint = "lh_insert")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void Insert(IntPtr L, int idx);

    [LibraryImport(Library, EntryPoint = "lh_replace")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void Replace(IntPtr L, int idx);

    [LibraryImport(Library, EntryPoint = "lh_checkstack")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int CheckStack(IntPtr L, int sz);

    [LibraryImport(Library, EntryPoint = "lh_rawcheckstack")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void RawCheckStack(IntPtr L, int sz);

    [LibraryImport(Library, EntryPoint = "lh_xmove")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void XMove(IntPtr from, IntPtr to, int n);

    [LibraryImport(Library, EntryPoint = "lh_xpush")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void XPush(IntPtr from, IntPtr to, int idx);

    // ------------------------------------------------------------------- types

    [LibraryImport(Library, EntryPoint = "lh_type")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int Type(IntPtr L, int idx);

    [LibraryImport(Library, EntryPoint = "lh_typename")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial IntPtr TypeName(IntPtr L, int tp);

    [LibraryImport(Library, EntryPoint = "lh_isnumber")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int IsNumber(IntPtr L, int idx);

    [LibraryImport(Library, EntryPoint = "lh_isstring")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int IsString(IntPtr L, int idx);

    [LibraryImport(Library, EntryPoint = "lh_iscfunction")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int IsCFunction(IntPtr L, int idx);

    [LibraryImport(Library, EntryPoint = "lh_isLfunction")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int IsLFunction(IntPtr L, int idx);

    [LibraryImport(Library, EntryPoint = "lh_isuserdata")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int IsUserdata(IntPtr L, int idx);

    [LibraryImport(Library, EntryPoint = "lh_equal")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int Equal(IntPtr L, int a, int b);

    [LibraryImport(Library, EntryPoint = "lh_rawequal")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int RawEqual(IntPtr L, int a, int b);

    [LibraryImport(Library, EntryPoint = "lh_lessthan")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int LessThan(IntPtr L, int a, int b);

    [LibraryImport(Library, EntryPoint = "lh_objlen")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int ObjLen(IntPtr L, int idx);

    // ----------------------------------------------------------------- reading

    [LibraryImport(Library, EntryPoint = "lh_tonumberx")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial double ToNumberX(IntPtr L, int idx, int* isnum);

    [LibraryImport(Library, EntryPoint = "lh_tointegerx")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int ToIntegerX(IntPtr L, int idx, int* isnum);

    [LibraryImport(Library, EntryPoint = "lh_toboolean")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int ToBoolean(IntPtr L, int idx);

    [LibraryImport(Library, EntryPoint = "lh_tolstring")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial byte* ToLString(IntPtr L, int idx, out nuint len);

    [LibraryImport(Library, EntryPoint = "lh_touserdata")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial IntPtr ToUserdata(IntPtr L, int idx);

    [LibraryImport(Library, EntryPoint = "lh_touserdatatagged")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial IntPtr ToUserdataTagged(IntPtr L, int idx, int tag);

    [LibraryImport(Library, EntryPoint = "lh_tolightuserdata")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial IntPtr ToLightUserdata(IntPtr L, int idx);

    [LibraryImport(Library, EntryPoint = "lh_tothread")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial IntPtr ToThread(IntPtr L, int idx);

    [LibraryImport(Library, EntryPoint = "lh_topointer")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial IntPtr ToPointer(IntPtr L, int idx);

    [LibraryImport(Library, EntryPoint = "lh_tovector")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int ToVector(IntPtr L, int idx, float* outv);

    [LibraryImport(Library, EntryPoint = "lh_userdatatag")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int UserdataTag(IntPtr L, int idx);

    [LibraryImport(Library, EntryPoint = "lh_tostringmeta")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial byte* ToStringMeta(IntPtr L, int idx, out nuint len);

    // ----------------------------------------------------------------- writing

    [LibraryImport(Library, EntryPoint = "lh_pushnil")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void PushNil(IntPtr L);

    [LibraryImport(Library, EntryPoint = "lh_pushnumber")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void PushNumber(IntPtr L, double n);

    [LibraryImport(Library, EntryPoint = "lh_pushinteger")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void PushInteger(IntPtr L, int n);

    [LibraryImport(Library, EntryPoint = "lh_pushboolean")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void PushBoolean(IntPtr L, int b);

    [LibraryImport(Library, EntryPoint = "lh_pushlstring")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void PushLString(IntPtr L, byte* s, nuint len);

    [LibraryImport(Library, EntryPoint = "lh_pushvector")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void PushVector(IntPtr L, float x, float y, float z);

    [LibraryImport(Library, EntryPoint = "lh_pushlightuserdata")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void PushLightUserdata(IntPtr L, IntPtr p);

    [LibraryImport(Library, EntryPoint = "lh_pushthread")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int PushThread(IntPtr L);

    [LibraryImport(Library, EntryPoint = "lh_newuserdatatagged")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial IntPtr NewUserdataTagged(IntPtr L, nuint sz, int tag);

    [LibraryImport(Library, EntryPoint = "lh_newuserdatataggedwithmetatable")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial IntPtr NewUserdataTaggedWithMetatable(IntPtr L, nuint sz, int tag);

    [LibraryImport(Library, EntryPoint = "lh_newbuffer")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial byte* NewBuffer(IntPtr L, nuint sz);

    [LibraryImport(Library, EntryPoint = "lh_tobuffer")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial byte* ToBuffer(IntPtr L, int idx, out nuint len);

    // ------------------------------------------------------- hooking / namecall

    [LibraryImport(Library, EntryPoint = "lh_hookfunction")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int HookFunction(IntPtr L, int targetIdx, int replIdx);

    [LibraryImport(Library, EntryPoint = "lh_isc_function")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int IsCFunctionRaw(IntPtr L, int idx);

    [LibraryImport(Library, EntryPoint = "lh_clonecclosure")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int CloneCClosure(IntPtr L, int idx);

    [LibraryImport(Library, EntryPoint = "lh_pushnewcclosure")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int PushNewCClosure(IntPtr L, byte* debugname);

    [LibraryImport(Library, EntryPoint = "lh_pushenginefunction")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int PushEngineFunction(IntPtr L, byte* debugname);

    [LibraryImport(Library, EntryPoint = "lh_getcclosuretarget")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int GetCClosureTarget(IntPtr L, int idx);

    [LibraryImport(Library, EntryPoint = "lh_isexecutorcclosure")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int IsExecutorCClosure(IntPtr L, int idx);

    [LibraryImport(Library, EntryPoint = "lh_hostfunctionid")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int HostFunctionId(IntPtr L, int idx);

    [LibraryImport(Library, EntryPoint = "lh_protobytes")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int ProtoBytes(IntPtr L, int idx, byte* buffer, int capacity);

    [LibraryImport(Library, EntryPoint = "lh_nupvalues")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int NUpvalues(IntPtr L, int idx);

    [LibraryImport(Library, EntryPoint = "lh_namecallatom")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial IntPtr NamecallAtom(IntPtr L);

    [LibraryImport(Library, EntryPoint = "lh_setthreaddata")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void SetThreadData(IntPtr L, IntPtr data);

    [LibraryImport(Library, EntryPoint = "lh_getthreaddata")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial IntPtr GetThreadData(IntPtr L);

    [LibraryImport(Library, EntryPoint = "lh_clonefunction")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void CloneFunction(IntPtr L, int idx);

    [LibraryImport(Library, EntryPoint = "lh_concat")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void Concat(IntPtr L, int n);

    // ------------------------------------------------------------------ tables

    [LibraryImport(Library, EntryPoint = "lh_createtable")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void CreateTable(IntPtr L, int narr, int nrec);

    [LibraryImport(Library, EntryPoint = "lh_gettable")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int GetTable(IntPtr L, int idx);

    [LibraryImport(Library, EntryPoint = "lh_getfield")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int GetField(IntPtr L, int idx, byte* k);

    [LibraryImport(Library, EntryPoint = "lh_rawget")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int RawGet(IntPtr L, int idx);

    [LibraryImport(Library, EntryPoint = "lh_rawgeti")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int RawGetI(IntPtr L, int idx, int n);

    [LibraryImport(Library, EntryPoint = "lh_rawgetfield")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int RawGetField(IntPtr L, int idx, byte* k);

    [LibraryImport(Library, EntryPoint = "lh_settable")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int SetTable(IntPtr L, int idx);

    [LibraryImport(Library, EntryPoint = "lh_setfield")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int SetField(IntPtr L, int idx, byte* k);

    [LibraryImport(Library, EntryPoint = "lh_rawset")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int RawSet(IntPtr L, int idx);

    [LibraryImport(Library, EntryPoint = "lh_rawseti")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int RawSetI(IntPtr L, int idx, int n);

    [LibraryImport(Library, EntryPoint = "lh_rawsetfield")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int RawSetField(IntPtr L, int idx, byte* k);

    [LibraryImport(Library, EntryPoint = "lh_next")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int Next(IntPtr L, int idx);

    [LibraryImport(Library, EntryPoint = "lh_rawiter")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int RawIter(IntPtr L, int idx, int iter);

    [LibraryImport(Library, EntryPoint = "lh_cleartable")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void ClearTable(IntPtr L, int idx);

    [LibraryImport(Library, EntryPoint = "lh_getglobal")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int GetGlobal(IntPtr L, byte* k);

    [LibraryImport(Library, EntryPoint = "lh_setglobal")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int SetGlobal(IntPtr L, byte* k);

    // -------------------------------------------------------------- metatables

    [LibraryImport(Library, EntryPoint = "lh_getmetatable")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int GetMetatable(IntPtr L, int idx);

    [LibraryImport(Library, EntryPoint = "lh_setmetatable")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int SetMetatable(IntPtr L, int idx);

    [LibraryImport(Library, EntryPoint = "lh_setreadonly")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void SetReadOnly(IntPtr L, int idx, int enabled);

    [LibraryImport(Library, EntryPoint = "lh_getreadonly")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int GetReadOnly(IntPtr L, int idx);

    [LibraryImport(Library, EntryPoint = "lh_setsafeenv")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void SetSafeEnv(IntPtr L, int idx, int enabled);

    [LibraryImport(Library, EntryPoint = "lh_getfenv")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void GetFEnv(IntPtr L, int idx);

    [LibraryImport(Library, EntryPoint = "lh_setfenv")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int SetFEnv(IntPtr L, int idx);

    [LibraryImport(Library, EntryPoint = "lh_setuserdatametatable")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void SetUserdataMetatable(IntPtr L, int tag);

    [LibraryImport(Library, EntryPoint = "lh_getuserdatametatable")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void GetUserdataMetatable(IntPtr L, int tag);

    // ---------------------------------------------------------------- registry

    [LibraryImport(Library, EntryPoint = "lh_ref")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int Ref(IntPtr L, int idx);

    [LibraryImport(Library, EntryPoint = "lh_unref")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void Unref(IntPtr L, int reference);

    [LibraryImport(Library, EntryPoint = "lh_getref")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int GetRef(IntPtr L, int reference);

    // ---------------------------------------------------------------------- gc

    [LibraryImport(Library, EntryPoint = "lh_gc")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int Gc(IntPtr L, int what, int data);

    [LibraryImport(Library, EntryPoint = "lh_totalbytes")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial nuint TotalBytes(IntPtr L, int category);

    // ------------------------------------------------------------------- debug

    [LibraryImport(Library, EntryPoint = "lh_debugtrace")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial IntPtr DebugTrace(IntPtr L);

    [LibraryImport(Library, EntryPoint = "lh_stackdepth")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int StackDepth(IntPtr L);

    // ------------------------------------------------- debug library internals

    [LibraryImport(Library, EntryPoint = "lh_proto_sizek")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int ProtoSizeK(IntPtr L, int idx);

    [LibraryImport(Library, EntryPoint = "lh_proto_getconstant")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int ProtoGetConstant(IntPtr L, int idx, int n);

    [LibraryImport(Library, EntryPoint = "lh_proto_setconstant")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int ProtoSetConstant(IntPtr L, int idx, int n, int valueIdx);

    [LibraryImport(Library, EntryPoint = "lh_proto_sizep")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int ProtoSizeP(IntPtr L, int idx);

    [LibraryImport(Library, EntryPoint = "lh_proto_pushproto")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int ProtoPushProto(IntPtr L, int idx, int n);

    [LibraryImport(Library, EntryPoint = "lh_proto_pushactive")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int ProtoPushActive(IntPtr L, int idx, int n);

    [LibraryImport(Library, EntryPoint = "lh_proto_nups")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int ProtoNUps(IntPtr L, int idx);

    [LibraryImport(Library, EntryPoint = "lh_visitstrings")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int VisitStrings(
        IntPtr L, int minLen, int maxLen, delegate* unmanaged[Cdecl]<IntPtr, byte*, int, void> visit, IntPtr context);

    [LibraryImport(Library, EntryPoint = "lh_enclosingluaclosure")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial IntPtr EnclosingLuaClosure(IntPtr L, int level);

    [LibraryImport(Library, EntryPoint = "lh_stack_size")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int StackSize(IntPtr L, int level);

    [LibraryImport(Library, EntryPoint = "lh_stack_get")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int StackGet(IntPtr L, int level, int slot);

    [LibraryImport(Library, EntryPoint = "lh_stack_set")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int StackSet(IntPtr L, int level, int slot, int valueIdx);

    [LibraryImport(Library, EntryPoint = "lh_pushfunctionatlevel")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int PushFunctionAtLevel(IntPtr L, int level);

    [LibraryImport(Library, EntryPoint = "lh_getupvalue")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int GetUpvalue(IntPtr L, int idx, int n);

    [LibraryImport(Library, EntryPoint = "lh_setupvalue")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int SetUpvalue(IntPtr L, int idx, int n);

    [LibraryImport(Library, EntryPoint = "lh_getinfo")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int GetInfo(
        IntPtr L, int level, byte* what, byte* source, int sourceLen, byte* name, int nameLen, out int currentline);

    [LibraryImport(Library, EntryPoint = "lh_getinfoex")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int GetInfoEx(
        IntPtr L,
        int level,
        byte* source,
        int sourceLen,
        byte* shortSrc,
        int shortSrcLen,
        byte* name,
        int nameLen,
        byte* what,
        int whatLen,
        out int currentline,
        out int nupvals,
        out int nparams,
        out int isvararg);
}
