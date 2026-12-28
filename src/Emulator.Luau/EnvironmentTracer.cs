namespace Emulator.Luau;

/// <summary>
/// Watches everything that crosses the boundary between a script and the emulated
/// environment: host function calls, their results, and reads and writes of globals.
/// </summary>
/// <remarks>
/// Implemented in the executor layer, because describing a value usefully needs to know
/// what an instance userdata is, and that knowledge is not here. This layer only reports
/// that something happened and leaves the stack where the implementation can read it.
///
/// Every method runs <em>inside</em> a host function frame on the VM thread, which puts
/// two hard requirements on an implementation:
///
/// <list type="bullet">
/// <item>It must not call back into Luau - no <c>GetField</c>, no <c>ToDisplayString</c>,
/// nothing that can run a metamethod. A Luau error unwinding through the managed frame
/// is landmine 1, and here it would be reachable from every call a script makes.</item>
/// <item>It must leave the stack exactly as it found it. On the way out of a host
/// function the results are on top and their count is already decided, so a stray push
/// would hand Luau the wrong values. <see cref="HostFunctionRegistry"/> checks this and
/// reports a violation through <see cref="Failed"/> rather than trusting it.</item>
/// </list>
///
/// A tracer is attached by setting <see cref="LuauVm.Tracer"/>, and detached by setting
/// it to null. Detaching rather than flipping a flag inside the implementation is
/// deliberate: with no tracer attached the dispatcher's cost is one dictionary emptiness
/// check, so an unused logger costs nothing on the path every script call takes.
/// </remarks>
public interface IEnvironmentTracer
{
    /// <summary>
    /// A host function is about to run. Its arguments are at stack indices 1 to
    /// <see cref="Lua.Top"/>.
    /// </summary>
    /// <param name="isExecutorApi">
    /// True for the executor's own API, false for a stand-in for something the Roblox
    /// engine provides - the same distinction <c>isexecutorclosure</c> answers from.
    /// </param>
    void HostCall(Lua L, string name, bool isExecutorApi, int depth);

    /// <summary>
    /// A host function returned <paramref name="resultCount"/> values, which are the
    /// topmost ones on the stack.
    /// </summary>
    void HostReturn(Lua L, string name, int resultCount, int depth);

    /// <summary>A host function is raising a Luau error instead of returning.</summary>
    void HostError(string name, string message, int depth);

    /// <summary>
    /// A script read a global that the shared executor table does not hold.
    /// </summary>
    /// <param name="defined">
    /// Whether the standard globals answered it. False means the script read something
    /// nothing in this emulator defines, which is what
    /// <see cref="LuauVm.UndefinedGlobalRead"/> reports to the console.
    /// </param>
    /// <param name="where">The reading script's source and line, where there is one.</param>
    /// <remarks>The value being returned to the script is on top of the stack.</remarks>
    void GlobalRead(Lua L, string name, bool defined, string? where);

    /// <summary>
    /// A script assigned a global that the shared executor table did not already hold.
    /// The value is at stack index 3.
    /// </summary>
    /// <remarks>
    /// Only the first assignment of a name is seen. A later write finds the key present
    /// and never reaches the metamethod, which is Lua's rule for <c>__newindex</c> and
    /// not a limitation of this hook.
    /// </remarks>
    void GlobalWrite(Lua L, string name, string? where);

    /// <summary>
    /// The tracer itself threw, or left the stack unbalanced. Reported rather than
    /// swallowed, but never raised into the script: a broken diagnostic must not change
    /// the run it is diagnosing.
    /// </summary>
    void Failed(string name, string problem);
}
