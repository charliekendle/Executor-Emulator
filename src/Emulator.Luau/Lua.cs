using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Emulator.Luau;

/// <summary>
/// A non-owning handle to a <c>lua_State*</c> exposing the Luau stack API.
/// </summary>
/// <remarks>
/// This is a struct on purpose: host functions are called on the VM's hot path and
/// are handed a <see cref="Lua"/> per call, so it must not allocate. It does not own
/// the state - <see cref="LuauVm"/> does. A <see cref="Lua"/> is only valid for the
/// duration of the call that produced it, because the underlying thread may be
/// collected afterwards.
///
/// String methods take and return .NET strings for convenience, but Luau strings are
/// byte strings. Round-tripping through UTF-8 is lossy for scripts that store raw
/// binary in strings; <see cref="ToBytes"/> and <see cref="PushBytes"/> preserve it.
/// </remarks>
public readonly unsafe struct Lua(IntPtr state)
{
    /// <summary>Marks "no argument supplied" distinctly from "nil supplied".</summary>
    public const int NoRef = -1;

    public IntPtr State { get; } = state;

    public bool IsNull => State == IntPtr.Zero;

    // Pseudo-indices are derived from LUAI_MAXCSTACK in native code, so they are read
    // once at startup rather than hardcoded.
    public static readonly int RegistryIndex = LuauNative.RegistryIndex();
    public static readonly int EnvironIndex = LuauNative.EnvironIndex();
    public static readonly int GlobalsIndex = LuauNative.GlobalsIndex();

    public static int UpvalueIndex(int i) => GlobalsIndex - i;

    /// <summary>
    /// The index of upvalue <paramref name="i"/> of the host function now running,
    /// counting the ones its caller pushed from 1.
    /// </summary>
    /// <remarks>
    /// Not <see cref="UpvalueIndex"/>, which is Luau's own numbering. Every host function
    /// is the one native trampoline, and <c>lh_pushhostfunction</c> slides the managed
    /// function's id in underneath as Luau upvalue 1 so the trampoline can read it without
    /// knowing how many the caller pushed - so the caller's first upvalue is Luau's
    /// second.
    ///
    /// Getting this wrong hands back the id, which is a light userdata, and a release
    /// build of Luau checks no types (landmine 14): <c>lua_rawgetfield</c> on it reads the
    /// light userdata's pointer as a table and takes the process down with 0xC0000005.
    /// That is exactly what happened the first time <see cref="PushHostFunction"/>'s
    /// upvalue parameter was used, in the twenty-ninth round - it had had no caller until
    /// then. Check the upvalue's type before indexing it even so.
    /// </remarks>
    public static int HostUpvalueIndex(int i) => UpvalueIndex(i + 1);

    public static string NativeVersion => Marshal.PtrToStringAnsi(LuauNative.Version()) ?? "unknown";

    public static double Clock() => LuauNative.Clock();

    // ----------------------------------------------------------------- stack

    public int Top
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => LuauNative.GetTop(State);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        set => LuauNative.SetTop(State, value);
    }

    public int AbsIndex(int idx) => LuauNative.AbsIndex(State, idx);

    public void Pop(int n = 1) => LuauNative.Pop(State, n);

    public void PushValue(int idx) => LuauNative.PushValue(State, idx);

    public void Remove(int idx) => LuauNative.Remove(State, idx);

    public void Insert(int idx) => LuauNative.Insert(State, idx);

    public void Replace(int idx) => LuauNative.Replace(State, idx);

    public bool CheckStack(int n) => LuauNative.CheckStack(State, n) != 0;

    public void RawCheckStack(int n) => LuauNative.RawCheckStack(State, n);

    public void XMove(Lua to, int n) => LuauNative.XMove(State, to.State, n);

    public void XPush(Lua to, int idx) => LuauNative.XPush(State, to.State, idx);

    // ----------------------------------------------------------------- types

    public LuaType TypeOf(int idx) => (LuaType)LuauNative.Type(State, idx);

    public string TypeName(int idx) =>
        Marshal.PtrToStringAnsi(LuauNative.TypeName(State, LuauNative.Type(State, idx))) ?? "unknown";

    public string TypeNameOfType(LuaType t) =>
        Marshal.PtrToStringAnsi(LuauNative.TypeName(State, (int)t)) ?? "unknown";

    public bool IsNil(int idx) => TypeOf(idx) == LuaType.Nil;

    public bool IsNoneOrNil(int idx) => TypeOf(idx) is LuaType.Nil or LuaType.None;

    public bool IsTable(int idx) => TypeOf(idx) == LuaType.Table;

    public bool IsFunction(int idx) => TypeOf(idx) == LuaType.Function;

    public bool IsNumber(int idx) => LuauNative.IsNumber(State, idx) != 0;

    public bool IsString(int idx) => LuauNative.IsString(State, idx) != 0;

    public bool IsUserdata(int idx) => LuauNative.IsUserdata(State, idx) != 0;

    public bool IsBoolean(int idx) => TypeOf(idx) == LuaType.Boolean;

    /// <summary>Compares as <c>==</c> does, honouring <c>__eq</c>.</summary>
    public bool Equal(int a, int b) => ThrowIfRaised(LuauNative.Equal(State, a, b)) != 0;

    public bool RawEqual(int a, int b) => LuauNative.RawEqual(State, a, b) != 0;

    public bool LessThan(int a, int b) => LuauNative.LessThan(State, a, b) != 0;

    public int ObjLen(int idx) => LuauNative.ObjLen(State, idx);

    // --------------------------------------------------------------- reading

    public double ToNumber(int idx)
    {
        int ok;
        return LuauNative.ToNumberX(State, idx, &ok);
    }

    public bool TryToNumber(int idx, out double value)
    {
        int ok;
        value = LuauNative.ToNumberX(State, idx, &ok);
        return ok != 0;
    }

    public int ToInteger(int idx)
    {
        int ok;
        return LuauNative.ToIntegerX(State, idx, &ok);
    }

    public bool ToBoolean(int idx) => LuauNative.ToBoolean(State, idx) != 0;

    /// <summary>Reads a Luau string as raw bytes. Does not convert numbers.</summary>
    public byte[]? ToBytes(int idx)
    {
        byte* p = LuauNative.ToLString(State, idx, out nuint len);
        if (p is null)
            return null;

        var result = new byte[(int)len];
        new ReadOnlySpan<byte>(p, (int)len).CopyTo(result);
        return result;
    }

    /// <summary>
    /// Reads a string, coercing numbers as Luau does. Returns null if the value is
    /// neither a string nor a number.
    /// </summary>
    /// <remarks>
    /// Note this mutates the stack slot when coercing a number to a string, which is
    /// how the underlying lua_tolstring behaves; avoid it mid-iteration over a table.
    /// </remarks>
    public string? ToStringValue(int idx)
    {
        byte* p = LuauNative.ToLString(State, idx, out nuint len);
        return p is null ? null : Encoding.UTF8.GetString(p, (int)len);
    }

    /// <summary>
    /// Converts any value to a string the way <c>tostring()</c> does, honouring
    /// <c>__tostring</c>. Pushes and pops a temporary, so it is safe on tables.
    /// </summary>
    public string ToDisplayString(int idx)
    {
        byte* p = LuauNative.ToStringMeta(State, idx, out nuint len);
        if (p is null)
            throw LuauRaisedException.Take(this);

        string s = Encoding.UTF8.GetString(p, (int)len);
        Pop(); // luaL_tolstring pushes its result
        return s;
    }

    public IntPtr ToUserdata(int idx) => LuauNative.ToUserdata(State, idx);

    public IntPtr ToUserdataTagged(int idx, int tag) => LuauNative.ToUserdataTagged(State, idx, tag);

    public IntPtr ToLightUserdata(int idx) => LuauNative.ToLightUserdata(State, idx);

    public int UserdataTag(int idx) => LuauNative.UserdataTag(State, idx);

    public Lua ToThread(int idx) => new(LuauNative.ToThread(State, idx));

    public IntPtr ToPointer(int idx) => LuauNative.ToPointer(State, idx);

    public bool TryToVector(int idx, out float x, out float y, out float z)
    {
        float* buf = stackalloc float[4];
        int n = LuauNative.ToVector(State, idx, buf);
        x = n > 0 ? buf[0] : 0;
        y = n > 1 ? buf[1] : 0;
        z = n > 2 ? buf[2] : 0;
        return n > 0;
    }

    // --------------------------------------------------------------- writing

    public void PushNil() => LuauNative.PushNil(State);

    public void PushNumber(double n) => LuauNative.PushNumber(State, n);

    public void PushInteger(int n) => LuauNative.PushInteger(State, n);

    public void PushBoolean(bool b) => LuauNative.PushBoolean(State, b ? 1 : 0);

    public void PushVector(float x, float y, float z) => LuauNative.PushVector(State, x, y, z);

    public void PushLightUserdata(IntPtr p) => LuauNative.PushLightUserdata(State, p);

    public bool PushThread() => LuauNative.PushThread(State) != 0;

    public void PushString(string? s)
    {
        if (s is null)
        {
            PushNil();
            return;
        }

        int byteCount = Encoding.UTF8.GetByteCount(s);
        if (byteCount <= 512)
        {
            byte* buf = stackalloc byte[byteCount];
            Encoding.UTF8.GetBytes(s, new Span<byte>(buf, byteCount));
            LuauNative.PushLString(State, buf, (nuint)byteCount);
            return;
        }

        byte[] rented = Encoding.UTF8.GetBytes(s);
        fixed (byte* p = rented)
        {
            LuauNative.PushLString(State, p, (nuint)rented.Length);
        }
    }

    public void PushBytes(ReadOnlySpan<byte> bytes)
    {
        fixed (byte* p = bytes)
        {
            LuauNative.PushLString(State, p, (nuint)bytes.Length);
        }
    }

    public void PushBuffer(ReadOnlySpan<byte> bytes)
    {
        byte* p = LuauNative.NewBuffer(State, (nuint)bytes.Length);
        bytes.CopyTo(new Span<byte>(p, bytes.Length));
    }

    /// <summary>A copy of a buffer's bytes, or null if the value is not a buffer.</summary>
    public byte[]? ToBufferBytes(int idx)
    {
        byte* p = LuauNative.ToBuffer(State, idx, out nuint len);
        if (p is null)
            return null;

        return new ReadOnlySpan<byte>(p, (int)len).ToArray();
    }

    public IntPtr NewUserdata(int size, int tag = 0) =>
        LuauNative.NewUserdataTagged(State, (nuint)size, tag);

    /// <summary>
    /// Creates a tagged userdata already carrying the metatable registered for that tag
    /// by <see cref="SetUserdataMetatable"/>.
    /// </summary>
    /// <remarks>
    /// This is the correct pairing for per-tag metatables. SetUserdataMetatable registers
    /// a tag's metatable and pops a table; it does not attach one to a value, so creating
    /// a userdata and then calling it would have Luau pop the userdata as if it were the
    /// table and corrupt the stack.
    /// </remarks>
    public IntPtr NewUserdataWithMetatable(int size, int tag) =>
        LuauNative.NewUserdataTaggedWithMetatable(State, (nuint)size, tag);

    public void Concat(int n) => LuauNative.Concat(State, n);

    // ------------------------------------------------------ hooking support

    /// <summary>True if the function at <paramref name="idx"/> is a C closure.</summary>
    public bool IsCClosure(int idx) => LuauNative.IsCFunctionRaw(State, idx) == 1;

    /// <summary>Upvalue count of the function at <paramref name="idx"/>, or -1.</summary>
    public int UpvalueCount(int idx) => LuauNative.NUpvalues(State, idx);

    /// <summary>
    /// Replaces the body of the function at <paramref name="targetIdx"/> with that of
    /// <paramref name="replacementIdx"/>, so every existing reference calls the new one.
    /// </summary>
    public HookResult HookFunction(int targetIdx, int replacementIdx) =>
        (HookResult)LuauNative.HookFunction(State, targetIdx, replacementIdx);

    /// <summary>Pushes a callable copy of the Lua closure at <paramref name="idx"/>.</summary>
    public void CloneFunction(int idx) => LuauNative.CloneFunction(State, idx);

    /// <summary>
    /// Pushes a new C closure with the same body and upvalues as the one at
    /// <paramref name="idx"/>. Returns false if it is not a C closure.
    /// </summary>
    public bool CloneCClosure(int idx) => LuauNative.CloneCClosure(State, idx) == 1;

    /// <summary>
    /// Replaces the function on top of the stack with a C closure that forwards to it.
    /// </summary>
    /// <remarks>
    /// The wrapper is a real C closure with no upvalues, and it is yieldable: the
    /// wrapped function may call <c>task.wait</c>. Nothing about it is coroutine-based.
    /// Returns false, leaving the stack alone, if the top is not a function.
    /// </remarks>
    public bool PushNewCClosure(string debugName)
    {
        using Utf8Buffer name = new(debugName);
        return LuauNative.PushNewCClosure(State, name.Pointer) == 1;
    }

    /// <summary>
    /// Replaces the function on top with a C closure named <paramref name="debugName"/> that
    /// calls it: how the prelude's engine functions come to be C functions, as a client's are.
    /// Unlike <see cref="PushNewCClosure"/>, not an executor closure, and its errors are
    /// positioned at its caller as luaL_error's are.
    /// </summary>
    public bool PushEngineFunction(string debugName)
    {
        using Utf8Buffer name = new(debugName);
        return LuauNative.PushEngineFunction(State, name.Pointer) == 1;
    }

    /// <summary>
    /// Pushes the function wrapped by the C closure at <paramref name="idx"/>.
    /// </summary>
    /// <remarks>
    /// False, having pushed nothing, if that closure did not come from
    /// <see cref="PushNewCClosure"/>.
    /// </remarks>
    public bool PushCClosureTarget(int idx) => LuauNative.GetCClosureTarget(State, idx) == 1;

    /// <summary>
    /// True if the C closure at <paramref name="idx"/> is one the emulator created.
    /// </summary>
    /// <remarks>
    /// Two kinds qualify, and neither is a guess from the closure's name or shape. A
    /// <c>newcclosure</c> wrapper is recognised by its body, which is one shared
    /// forwarder. A host function is recognised by its id - host functions also share one
    /// body, so the id is what distinguishes them - and the registry knows from that id
    /// whether the function is the executor's own or a stand-in for something the Roblox
    /// engine provides. The engine's are not executor closures, which is why
    /// <c>print</c> is not one even though the emulator supplies it.
    /// </remarks>
    public bool IsExecutorCClosure(int idx)
    {
        if (LuauNative.IsExecutorCClosure(State, idx) == 1)
            return true;

        int id = LuauNative.HostFunctionId(State, idx);
        return id >= 0 && HostFunctionRegistry.IsExecutorApi(id);
    }

    /// <summary>
    /// The constants and instructions of the Lua closure at <paramref name="idx"/>, in
    /// that order, or null if it is not a Lua closure.
    /// </summary>
    public byte[]? ProtoBytes(int idx)
    {
        // Every Lua proto has at least a RETURN, so zero means "not a Lua closure".
        int needed = LuauNative.ProtoBytes(State, idx, null, 0);
        if (needed <= 0)
            return null;

        var buffer = new byte[needed];

        fixed (byte* p = buffer)
        {
            int written = LuauNative.ProtoBytes(State, idx, p, needed);

            // A proto cannot change size between the two calls; a mismatch would mean the
            // value at idx is no longer the function that was measured.
            if (written != needed)
                return null;
        }

        return buffer;
    }

    /// <summary>
    /// Pushes a callable copy of any function, whichever kind it is.
    /// </summary>
    /// <remarks>
    /// The copy is a distinct object, so replacing the original's body afterwards does
    /// not change it. That is what makes a hook able to hand back a working original.
    /// </remarks>
    public bool CloneAnyFunction(int idx)
    {
        if (!IsFunction(idx))
            return false;

        if (IsCClosure(idx))
            return CloneCClosure(idx);

        CloneFunction(idx);
        return true;
    }

    /// <summary>The method name of the __namecall currently being dispatched, if any.</summary>
    public string? NamecallMethod()
    {
        IntPtr name = LuauNative.NamecallAtom(State);
        return name == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(name);
    }

    // ------------------------------------------------------- debug internals

    /// <summary>
    /// Number of constants in the prototype of the Lua closure at <paramref name="idx"/>,
    /// or a negative <see cref="DebugResult"/>.
    /// </summary>
    public int ConstantCount(int idx) => LuauNative.ProtoSizeK(State, idx);

    /// <summary>
    /// Pushes constant <paramref name="n"/> (1-based) of the Lua closure at
    /// <paramref name="idx"/>. Returns 1 having pushed it, or a negative
    /// <see cref="DebugResult"/> having pushed nothing.
    /// </summary>
    public int PushConstant(int idx, int n) => LuauNative.ProtoGetConstant(State, idx, n);

    /// <summary>
    /// Writes the value at <paramref name="valueIdx"/> over constant <paramref name="n"/>.
    /// </summary>
    /// <remarks>
    /// The replacement must have the same type as the constant it replaces. The
    /// instruction that reads a constant slot assumes its type, so a string constant
    /// reached by NAMECALL or GETTABLEKS becoming a number would be a type confusion
    /// inside the VM rather than a script-level mistake.
    /// </remarks>
    public DebugResult SetConstant(int idx, int n, int valueIdx) =>
        (DebugResult)LuauNative.ProtoSetConstant(State, AbsIndex(idx), n, AbsIndex(valueIdx));

    /// <summary>
    /// Number of prototypes nested in the Lua closure at <paramref name="idx"/>, or a
    /// negative <see cref="DebugResult"/>.
    /// </summary>
    public int ProtoCount(int idx) => LuauNative.ProtoSizeP(State, idx);

    /// <summary>
    /// Pushes a closure over nested prototype <paramref name="n"/> (1-based).
    /// </summary>
    /// <remarks>
    /// Its upvalues are nil: a prototype's upvalues are bound only when the enclosing
    /// function runs, so this is a view of the prototype rather than a working function.
    /// </remarks>
    public int PushProto(int idx, int n) => LuauNative.ProtoPushProto(State, idx, n);

    /// <summary>
    /// Pushes a table of the closures currently alive over nested prototype
    /// <paramref name="n"/>, which may be empty.
    /// </summary>
    public int PushActiveProtos(int idx, int n) => LuauNative.ProtoPushActive(State, idx, n);

    /// <summary>
    /// Upvalue count of the <em>prototype</em> of the Lua closure at
    /// <paramref name="idx"/>, which is what bounds <see cref="PushUpvalue"/>.
    /// </summary>
    /// <remarks>
    /// Distinct from <see cref="UpvalueCount"/>, which reports the closure's own count -
    /// after a hook that can be more than the prototype uses.
    /// </remarks>
    public int ProtoUpvalueCount(int idx) => LuauNative.ProtoNUps(State, idx);

    /// <summary>
    /// Number of stack slots in the frame <paramref name="level"/> steps below the
    /// running one, or a negative <see cref="DebugResult"/>.
    /// </summary>
    /// <remarks>
    /// Level 0 is the running function, so inside a host function it is that host
    /// function's own C closure and the answer is <see cref="DebugResult.CClosure"/>.
    /// </remarks>
    public int FrameSlotCount(int level) => LuauNative.StackSize(State, level);

    /// <summary>Pushes slot <paramref name="slot"/> (1-based) of frame <paramref name="level"/>.</summary>
    public int PushFrameSlot(int level, int slot) => LuauNative.StackGet(State, level, slot);

    /// <summary>Writes the value at <paramref name="valueIdx"/> into a frame's stack slot.</summary>
    public DebugResult SetFrameSlot(int level, int slot, int valueIdx) =>
        (DebugResult)LuauNative.StackSet(State, level, slot, AbsIndex(valueIdx));

    /// <summary>
    /// Pushes the function running at <paramref name="level"/>, 0 being the running one.
    /// False, having pushed nothing, if there is no such frame.
    /// </summary>
    public bool PushFunctionAtLevel(int level) => LuauNative.PushFunctionAtLevel(State, level) == 1;

    /// <summary>
    /// Pushes upvalue <paramref name="n"/> (1-based) of the function at
    /// <paramref name="idx"/>. False, having pushed nothing, for an invalid index.
    /// </summary>
    public bool PushUpvalue(int idx, int n) => LuauNative.GetUpvalue(State, AbsIndex(idx), n) == 1;

    /// <summary>
    /// Pops the value on top into upvalue <paramref name="n"/> of the function at
    /// <paramref name="idx"/>. False, leaving the value in place, for an invalid index.
    /// </summary>
    public bool SetUpvalue(int idx, int n) => LuauNative.SetUpvalue(State, AbsIndex(idx), n) == 1;

    /// <summary>Tags this thread so the emulator can tell its own threads apart.</summary>
    public void SetThreadData(IntPtr data) => LuauNative.SetThreadData(State, data);

    public IntPtr GetThreadData() => LuauNative.GetThreadData(State);

    // ---------------------------------------------------------------- tables

    public void CreateTable(int narr = 0, int nrec = 0) => LuauNative.CreateTable(State, narr, nrec);

    public void NewTable() => LuauNative.CreateTable(State, 0, 0);

    /// <summary>
    /// Converts an operation that raised a Luau error into an exception carrying it.
    /// </summary>
    /// <remarks>
    /// The native side has already contained the unwind. An exception is the legal way to
    /// carry the error the rest of the way up through managed frames, and the dispatcher
    /// raises it again, unchanged, on the far side of them.
    /// </remarks>
    private int ThrowIfRaised(int result)
    {
        const int Raised = -100; // LH_RAISED

        return result == Raised ? throw LuauRaisedException.Take(this) : result;
    }

    public LuaType GetTable(int idx) => (LuaType)ThrowIfRaised(LuauNative.GetTable(State, idx));

    public LuaType GetField(int idx, string k)
    {
        using Utf8Buffer key = new(k);
        return (LuaType)ThrowIfRaised(LuauNative.GetField(State, idx, key.Pointer));
    }

    public LuaType RawGet(int idx) => (LuaType)LuauNative.RawGet(State, idx);

    public LuaType RawGetI(int idx, int n) => (LuaType)LuauNative.RawGetI(State, idx, n);

    public LuaType RawGetField(int idx, string k)
    {
        using Utf8Buffer key = new(k);
        return (LuaType)LuauNative.RawGetField(State, idx, key.Pointer);
    }

    public void SetTable(int idx) => ThrowIfRaised(LuauNative.SetTable(State, idx));

    public void SetField(int idx, string k)
    {
        using Utf8Buffer key = new(k);
        ThrowIfRaised(LuauNative.SetField(State, idx, key.Pointer));
    }

    public void RawSet(int idx) => ThrowIfRaised(LuauNative.RawSet(State, idx));

    public void RawSetI(int idx, int n) => ThrowIfRaised(LuauNative.RawSetI(State, idx, n));

    public void RawSetField(int idx, string k)
    {
        using Utf8Buffer key = new(k);
        ThrowIfRaised(LuauNative.RawSetField(State, idx, key.Pointer));
    }

    public bool Next(int idx) => ThrowIfRaised(LuauNative.Next(State, idx)) != 0;

    public int RawIter(int idx, int iter) => LuauNative.RawIter(State, idx, iter);

    public void ClearTable(int idx) => LuauNative.ClearTable(State, idx);

    public LuaType GetGlobal(string k)
    {
        using Utf8Buffer key = new(k);
        return (LuaType)ThrowIfRaised(LuauNative.GetGlobal(State, key.Pointer));
    }

    public void SetGlobal(string k)
    {
        using Utf8Buffer key = new(k);
        ThrowIfRaised(LuauNative.SetGlobal(State, key.Pointer));
    }

    /// <summary>Sets a field on the table at <paramref name="idx"/> to a host function.</summary>
    public void SetHostFunction(int idx, string name, HostFunction fn)
    {
        int tableIdx = AbsIndex(idx);
        PushHostFunction(name, fn);
        SetField(tableIdx, name);
    }

    public void SetGlobalHostFunction(string name, HostFunction fn)
    {
        PushHostFunction(name, fn);
        SetGlobal(name);
    }

    public void PushHostFunction(string name, HostFunction fn, int upvalues = 0)
    {
        int id = HostFunctionRegistry.Register(State, name, fn);
        using Utf8Buffer debugName = new(name);
        LuauNative.PushHostFunction(State, id, debugName.Pointer, upvalues);
    }

    // ------------------------------------------------------------ metatables

    public bool GetMetatable(int idx) => LuauNative.GetMetatable(State, idx) != 0;

    public bool SetMetatable(int idx) => ThrowIfRaised(LuauNative.SetMetatable(State, idx)) != 0;

    /// <summary>
    /// Marks the metatable at <paramref name="idx"/> as belonging to a type a script must see
    /// as userdata, which is what <see cref="PushTypeFunction"/>'s <c>type</c> then calls it.
    /// </summary>
    public void MarkOpaque(int idx)
    {
        CheckTable(idx);
        LuauNative.MarkOpaque(State, idx);
    }

    /// <summary>Pushes the <c>type</c> that knows about <see cref="MarkOpaque"/>.</summary>
    public void PushTypeFunction() => LuauNative.PushTypeFunction(State);

    /// <summary>
    /// Pushes <c>seal(table, metatable)</c>, which sets the metatable and makes the table
    /// read-only. For the prelude alone.
    /// </summary>
    public void PushSealFunction() => LuauNative.PushSealFunction(State);

    public void SetReadOnly(int idx, bool enabled) => LuauNative.SetReadOnly(State, idx, enabled ? 1 : 0);

    public bool GetReadOnly(int idx) => LuauNative.GetReadOnly(State, idx) != 0;

    public void SetSafeEnv(int idx, bool enabled) => LuauNative.SetSafeEnv(State, idx, enabled ? 1 : 0);

    public void GetFEnv(int idx) => LuauNative.GetFEnv(State, idx);

    public bool SetFEnv(int idx) => LuauNative.SetFEnv(State, idx) != 0;

    public void SetUserdataMetatable(int tag) => LuauNative.SetUserdataMetatable(State, tag);

    public void GetUserdataMetatable(int tag) => LuauNative.GetUserdataMetatable(State, tag);

    // -------------------------------------------------------------- registry

    public int Ref(int idx) => LuauNative.Ref(State, idx);

    public void Unref(int reference) => LuauNative.Unref(State, reference);

    public LuaType GetRef(int reference) => (LuaType)LuauNative.GetRef(State, reference);

    // --------------------------------------------------------------- calling

    public LuaStatus PCall(int nargs, int nresults, int errfunc = 0) =>
        (LuaStatus)LuauNative.PCall(State, nargs, nresults, errfunc);

    public void Call(int nargs, int nresults) => LuauNative.CallFn(State, nargs, nresults);

    public LuaStatus Resume(Lua from, int nargs) =>
        (LuaStatus)LuauNative.Resume(State, from.State, nargs);

    /// <summary>
    /// Resumes this thread on the emulator's behalf and reports it to the environment log,
    /// which is how a line knows which handler or spawned thread it ran in.
    /// </summary>
    /// <param name="reason">What is running it (<see cref="IEnvironmentTracer.ThreadResuming"/>).</param>
    /// <remarks>
    /// Use this, not the two-argument form, wherever the emulated engine runs a script's
    /// thread. With no tracer attached it costs the same one check the dispatcher pays.
    /// </remarks>
    public LuaStatus Resume(Lua from, int nargs, string reason) =>
        HostFunctionRegistry.TracedResume(this, from, nargs, reason);

    public LuaStatus Status() => (LuaStatus)LuauNative.Status(State);

    public LuaCoStatus CoStatus(Lua co) => (LuaCoStatus)LuauNative.CoStatus(State, co.State);

    public bool IsYieldable => LuauNative.IsYieldable(State) != 0;

    /// <summary>
    /// Whether the emulator is resuming this thread right now through
    /// <see cref="Resume(Lua, int, string)"/>, rather than a script through <c>coroutine.resume</c>.
    /// </summary>
    public bool IsResumedByHost => HostFunctionRegistry.IsResumedByHost(this);

    /// <summary>
    /// Pushes a new thread, which starts with this thread's <see cref="GetThreadData"/>.
    /// </summary>
    public Lua NewThread() => new(LuauNative.NewThread(State));

    /// <summary>
    /// Closes this thread, so that nothing can resume it. Only legal for one that is
    /// suspended, has not started, or has finished.
    /// </summary>
    public void ResetThread() => LuauNative.ResetThread(State);

    public Lua MainThread => new(LuauNative.MainThread(State));

    public void SandboxThread() => LuauNative.SandboxThread(State);

    // ----------------------------------------------------------------- debug

    public string DebugTrace() => Marshal.PtrToStringAnsi(LuauNative.DebugTrace(State)) ?? "";

    public int StackDepth => LuauNative.StackDepth(State);

    /// <summary>Resolves the source and line for a stack level; level 0 is the running function.</summary>
    public bool GetInfo(int level, out string source, out string name, out int currentLine)
    {
        byte* src = stackalloc byte[256];
        byte* nm = stackalloc byte[128];
        using Utf8Buffer what = new("sln");

        int ok = LuauNative.GetInfo(State, level, what.Pointer, src, 256, nm, 128, out currentLine);
        if (ok == 0)
        {
            source = "";
            name = "";
            currentLine = 0;
            return false;
        }

        source = Marshal.PtrToStringUTF8((IntPtr)src) ?? "";
        name = Marshal.PtrToStringUTF8((IntPtr)nm) ?? "";
        return true;
    }

    /// <summary>
    /// The innermost Lua closure at or above <paramref name="level"/>, as an identity
    /// only. <see cref="IntPtr.Zero"/> when the stack holds no Lua closure there.
    /// </summary>
    /// <remarks>
    /// Pushes nothing, which is the whole point: the environment log's tracer runs inside
    /// host frames, where a pushed value shifts results the host function has already
    /// counted (landmine 22). The pointer is an identity to compare, never dereferenced
    /// on this side.
    ///
    /// Level numbering is <c>lua_getinfo</c>'s: 0 is the running function, which inside a
    /// host function is the native trampoline, so 1 means "whoever called in".
    /// </remarks>
    public IntPtr EnclosingLuaClosure(int level) => LuauNative.EnclosingLuaClosure(State, level);

    /// <summary>
    /// Every live string in the VM with a length in [<paramref name="minLength"/>,
    /// <paramref name="maxLength"/>], as UTF-8 decoded text, for the environment log.
    /// </summary>
    /// <remarks>
    /// A heap walk in native code (<c>lh_visitstrings</c>): it pushes nothing, allocates
    /// nothing in the VM and runs no Luau code, so it cannot raise and does not disturb the
    /// stack. A string that is not valid UTF-8 comes back with replacement characters,
    /// which is what lets the caller tell text from binary.
    /// </remarks>
    public unsafe List<string> LiveStrings(int minLength, int maxLength)
    {
        var found = new List<string>();
        GCHandle handle = GCHandle.Alloc(found);

        try
        {
            LuauNative.VisitStrings(State, minLength, maxLength, &CollectString, GCHandle.ToIntPtr(handle));
        }
        finally
        {
            handle.Free();
        }

        return found;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static unsafe void CollectString(IntPtr context, byte* data, int length)
    {
        // Nothing may escape into the native walk as an exception.
        try
        {
            var found = (List<string>)GCHandle.FromIntPtr(context).Target!;
            found.Add(System.Text.Encoding.UTF8.GetString(data, length));
        }
        catch (Exception)
        {
        }
    }

    /// <summary>
    /// Everything <c>lua_Debug</c> carries about one function, for <c>debug.getinfo</c>.
    /// </summary>
    /// <remarks>
    /// A negative <paramref name="level"/> is a stack index holding a function, which is
    /// how <c>lua_getinfo</c> accepts a function rather than a frame; -1 is the top of the
    /// stack. A C closure is described rather than refused - it answers "C" for
    /// <c>what</c>, 0 parameters and variadic, which is what the VM says about one.
    /// </remarks>
    public bool GetInfoEx(int level, out LuaFunctionInfo info)
    {
        byte* src = stackalloc byte[512];
        byte* shortSrc = stackalloc byte[256];
        byte* nm = stackalloc byte[128];
        byte* what = stackalloc byte[16];

        int ok = LuauNative.GetInfoEx(
            State, level, src, 512, shortSrc, 256, nm, 128, what, 16,
            out int currentLine, out int upvalues, out int parameters, out int isVararg);

        if (ok == 0)
        {
            info = default;
            return false;
        }

        info = new LuaFunctionInfo(
            Marshal.PtrToStringUTF8((IntPtr)src) ?? "",
            Marshal.PtrToStringUTF8((IntPtr)shortSrc) ?? "",
            Marshal.PtrToStringUTF8((IntPtr)nm) ?? "",
            Marshal.PtrToStringUTF8((IntPtr)what) ?? "",
            currentLine,
            upvalues,
            parameters,
            isVararg != 0);

        return true;
    }

    // ------------------------------------------------------------- gc / misc

    public int Gc(int what, int data) => LuauNative.Gc(State, what, data);

    public long TotalBytes(int category = 0) => (long)LuauNative.TotalBytes(State, category);

    /// <summary>
    /// Pushes <paramref name="message"/> and returns -1, the signal the native
    /// trampoline uses to raise a Luau error from a host function.
    /// </summary>
    public int RaiseError(string message)
    {
        PushString(ErrorPosition() + message);
        return -1;
    }

    /// <summary>
    /// <c>luaL_where(L, 1)</c>: "source:line: " for the Luau frame that called the running
    /// host function, or empty when that caller is not Luau code.
    /// </summary>
    /// <remarks>
    /// A real client raises its errors through <c>luaL_error</c>, which puts this in front of
    /// the message, and so does Luau's own library (<c>Script:6: missing argument #1 to
    /// 'rep'</c>). Every host function here raised the bare message instead, which a script can
    /// tell: Luraph v15.2 reads the line number out of the errors of a dozen bad calls and
    /// spins in its detection loop when there is none. Only a new error gets it. An error
    /// object passed on from a script (<see cref="LuauRaisedException"/>) is raised unchanged,
    /// as <c>lua_error</c> does. Native and runs no script code, so it cannot raise
    /// (landmine 13's bar).
    /// </remarks>
    public string ErrorPosition()
    {
        // A function called on a script's behalf by another host function, as __namecall
        // calls the method it resolved, has that forwarder between it and the script. A
        // client has no such frame, so the script's line is one level further up.
        int level = _forwarded is { Count: > 0 } forwarded && forwarded.Contains((State, StackDepth)) ? 2 : 1;
        return GetInfo(level, out string source, out _, out int line) && line > 0 ? $"{source}:{line}: " : "";
    }

    /// <summary>
    /// <see cref="PCall"/> for a host function that only forwards a script's call to the
    /// function it resolved, so that an error the callee raises is positioned at the script's
    /// line (<see cref="ErrorPosition"/>) rather than at the forwarder, which is not Luau.
    /// </summary>
    public LuaStatus PCallForwarding(int nargs, int nresults)
    {
        (IntPtr, int) callee = (State, StackDepth + 1);
        bool added = (_forwarded ??= []).Add(callee);

        try
        {
            return PCall(nargs, nresults);
        }
        finally
        {
            if (added)
                _forwarded.Remove(callee);
        }
    }

    [ThreadStatic]
    private static HashSet<(IntPtr, int)>? _forwarded;

    /// <summary>
    /// The return value that makes the trampoline yield the calling thread with no results
    /// (<c>LH_HOST_YIELD</c>). The arguments of the resume that wakes it become the host
    /// function's results. Only legal when <see cref="IsYieldable"/> is true; check first.
    /// </summary>
    public const int YieldReturn = -2;

    // --------------------------------------------------------- argument help

    public string CheckString(int arg)
    {
        if (!IsString(arg))
            throw new LuauArgumentException(arg, "string", TypeName(arg));

        return ToStringValue(arg) ?? "";
    }

    public string OptString(int arg, string fallback) =>
        IsNoneOrNil(arg) ? fallback : CheckString(arg);

    public double CheckNumber(int arg)
    {
        if (!TryToNumber(arg, out double v))
            throw new LuauArgumentException(arg, "number", TypeName(arg));

        return v;
    }

    public double OptNumber(int arg, double fallback) =>
        IsNoneOrNil(arg) ? fallback : CheckNumber(arg);

    public int CheckInteger(int arg) => (int)CheckNumber(arg);

    public int OptInteger(int arg, int fallback) => IsNoneOrNil(arg) ? fallback : CheckInteger(arg);

    public bool CheckBoolean(int arg)
    {
        if (!IsBoolean(arg))
            throw new LuauArgumentException(arg, "boolean", TypeName(arg));

        return ToBoolean(arg);
    }

    public bool OptBoolean(int arg, bool fallback) => IsNoneOrNil(arg) ? fallback : ToBoolean(arg);

    public void CheckTable(int arg)
    {
        if (!IsTable(arg))
            throw new LuauArgumentException(arg, "table", TypeName(arg));
    }
}
