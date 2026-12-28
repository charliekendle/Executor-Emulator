using Emulator.Luau;

namespace Emulator.Core.Api;

/// <summary>
/// The <c>Drawing</c> group: <c>Drawing.new</c> and the four globals sUNC documents
/// beside it - <c>isrenderobj</c>, <c>getrenderproperty</c>, <c>setrenderproperty</c>
/// and <c>cleardrawcache</c>.
/// </summary>
/// <remarks>
/// None of it draws. The library needs a renderer over a Roblox viewport and this
/// emulator never attaches to Roblox, so there is nothing to draw on - the objection in
/// docs/roadmap.md, unchanged.
///
/// What changed is the failure. Leaving <c>Drawing</c> absent made a script that reached
/// for it die on "attempt to index nil with 'new'", which names neither the library nor
/// the reason, and at line 1 of a minified chunk names nothing at all. That is the
/// opaque failure this project's "name the reason" rule exists to prevent, and the rule
/// was simply not applied here because the global was missing rather than refusing.
///
/// Two of the five answer rather than refuse, because with no Drawing object in
/// existence they have a true answer rather than a plausible-looking one:
/// <c>isrenderobj</c> is false of every value, and <c>cleardrawcache</c> has nothing to
/// clear and clears it. The two that take a Drawing object cannot be reached with one,
/// so they refuse naming why.
/// </remarks>
public sealed class DrawingApi : IApiModule
{
    public string Name => "drawing";

    private const string Reason =
        "the Drawing library needs a renderer, and this emulator never attaches to " +
        "Roblox, so there is no viewport to draw over";

    public void Install(Lua L, ExecutorContext context)
    {
        L.NewTable();

        context.Vm.HostFunctionScope = "Drawing";

        L.SetHostFunction(-1, "new", lua =>

        {
            // The type string is read first so an invalid one is still reported as
            // invalid: a script passing "Sqaure" should learn that before it learns the
            // library is unavailable, because the typo is its bug either way.
            string kind = lua.CheckString(1);

            if (!IsDrawingType(kind))
                return lua.RaiseError($"Drawing.new: '{kind}' is not a Drawing type");

            context.NoteApproximated("Drawing.new", $"not supported: {Reason}");
            return lua.RaiseError($"Drawing.new is not supported by this emulator: {Reason}");
        });

        context.Vm.HostFunctionScope = null;

        L.SetGlobal("Drawing");

        // True of nothing, because Drawing.new never returns an object. This is the
        // answer a real executor gives for a non-drawing, not a stand-in for one.
        L.SetGlobalHostFunction("isrenderobj", lua =>
        {
            lua.PushBoolean(false);
            return 1;
        });

        L.SetGlobalHostFunction("getrenderproperty", lua =>
        {
            context.NoteApproximated("getrenderproperty", $"not supported: {Reason}");
            return lua.RaiseError(
                "getrenderproperty is not supported by this emulator: " + Reason +
                ", so there is no Drawing object to read a property from");
        });

        L.SetGlobalHostFunction("setrenderproperty", lua =>
        {
            context.NoteApproximated("setrenderproperty", $"not supported: {Reason}");
            return lua.RaiseError(
                "setrenderproperty is not supported by this emulator: " + Reason +
                ", so there is no Drawing object to assign a property on");
        });

        // Nothing to clear, and clearing nothing is what it does. Refusing here would
        // fail a script during its own cleanup over a library it never managed to use.
        L.SetGlobalHostFunction("cleardrawcache", _ => 0);
    }

    /// <summary>The seven type strings sUNC documents for <c>Drawing.new</c>.</summary>
    private static bool IsDrawingType(string kind) => kind is
        "Line" or "Text" or "Image" or "Circle" or "Square" or "Quad" or "Triangle";
}
