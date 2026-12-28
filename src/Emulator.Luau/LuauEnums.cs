namespace Emulator.Luau;

/// <summary>Luau value types, matching <c>enum lua_Type</c> in VM/include/lua.h.</summary>
public enum LuaType
{
    None = -1,
    Nil = 0,
    Boolean = 1,
    LightUserdata = 2,
    Number = 3,
    Vector = 4,
    String = 5,
    Table = 6,
    Function = 7,
    Userdata = 8,
    Thread = 9,
    Buffer = 10,
}

/// <summary>Thread/call status, matching <c>enum lua_Status</c>.</summary>
public enum LuaStatus
{
    Ok = 0,
    Yield = 1,
    ErrRun = 2,
    ErrSyntax = 3,
    ErrMem = 4,
    ErrErr = 5,
    Break = 6,
}

/// <summary>Coroutine status, matching <c>enum lua_CoStatus</c>.</summary>
public enum LuaCoStatus
{
    Running = 0,
    Suspended = 1,
    Normal = 2,
    Finished = 3,
    Error = 4,
}

/// <summary>
/// Outcome of replacing a function's body.
/// </summary>
/// <remarks>
/// The failures reflect Luau's closure layout rather than a policy choice: a closure's
/// upvalue array is sized when it is allocated, so a replacement needing more upvalues
/// than the target was built with has nowhere to store them.
/// </remarks>
public enum HookResult
{
    Ok = 0,
    NotAFunction = -1,
    TooManyUpvalues = -2,
    NoUpvalueSlot = -3,
    NeedsLuaWrapper = -4,
}

/// <summary>
/// Outcome of a <c>debug.*</c> internals call.
/// </summary>
/// <remarks>
/// These report rather than raise. A Luau error raised inside the native accessor would
/// unwind through the managed frame that called it, so the managed side turns the code
/// into a Luau error from inside its own host function instead.
///
/// Positive values are not errors: an accessor that pushes a value returns 1.
/// </remarks>
public enum DebugResult
{
    Ok = 0,
    NotAFunction = -1,

    /// <summary>A C closure, which has no prototype to read.</summary>
    CClosure = -2,
    OutOfRange = -3,

    /// <summary>No call frame at that level.</summary>
    NoLevel = -4,

    /// <summary>
    /// A constant slot holding a table template or a nested prototype, neither of which
    /// has a value a script could be handed.
    /// </summary>
    OpaqueConstant = -5,

    /// <summary>
    /// <c>setconstant</c> with a value of a different type than the slot already holds.
    /// </summary>
    TypeMismatch = -6,
    NoStack = -7,
}

/// <summary>What is ending the current run early, matching <c>LH_CONTROL_*</c>.</summary>
public enum RunLimit
{
    None = 0,
    Stopped = 1,
    TimedOut = 2,
}

/// <summary>
/// Reasons a script run ended. Distinguishes a user stop and a timeout from an
/// ordinary runtime error, because the UI reports them very differently.
/// </summary>
public enum ScriptOutcome
{
    Completed,
    CompileError,
    RuntimeError,
    TimedOut,
    Stopped,
}

/// <summary>
/// What <c>lua_Debug</c> says about one function, as <c>debug.getinfo</c> reports it.
/// </summary>
/// <remarks>
/// <paramref name="What"/> is the VM's own word - "Lua" or "C" - rather than anything
/// decided here, and <paramref name="Source"/> for a C closure is "=[C]".
/// </remarks>
public readonly record struct LuaFunctionInfo(
    string Source,
    string ShortSource,
    string Name,
    string What,
    int CurrentLine,
    int Upvalues,
    int Parameters,
    bool IsVararg);
