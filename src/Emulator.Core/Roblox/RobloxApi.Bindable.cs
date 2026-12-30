using Emulator.Luau;

namespace Emulator.Core.Roblox;

/// <summary>
/// <c>BindableEvent:Fire</c> and <c>BindableFunction:Invoke</c>.
/// </summary>
/// <remarks>
/// Unlike the remotes, these never leave the client, so nothing about them needs a server
/// and there is no reason to refuse them: both ends are the script's own.
///
/// Fired inline, as <c>firesignal</c> is and for the reason given there. That is also what
/// Roblox does unless a place opts in to deferred signals.
/// </remarks>
public sealed partial class RobloxApi
{
    private int _bindableMethodsRef = -1;

    private static bool IsBindableMethod(RobloxInstance self, string key) =>
        (key == "Fire" && self.IsA("BindableEvent")) || (key == "Invoke" && self.IsA("BindableFunction"));

    private void InstallBindableMethods(Lua L)
    {
        L.CreateTable(0, 2);

        L.SetHostFunction(-1, "Fire", lua =>
        {
            RobloxInstance self = _bridge.CheckInstance(lua, 1);

            NoteSharedTables(lua, "BindableEvent:Fire");
            FireInline(lua, self.GetOrCreateSignal("Event"), 2, lua.Top - 1);
            return 0;
        });

        L.SetHostFunction(-1, "Invoke", lua =>
        {
            RobloxInstance self = _bridge.CheckInstance(lua, 1);

            NoteSharedTables(lua, "BindableFunction:Invoke");
            _bridge.PushValue(lua, self.Callbacks.GetValueOrDefault("OnInvoke"));

            // Only nil waits. Anything else is called, so a callable table works and a number
            // fails with Luau's own error, both as in a real client.
            if (lua.IsNil(-1))
            {
                return lua.RaiseError(
                    $"{self.GetFullName()}:Invoke() would yield forever: Roblox waits for OnInvoke to be " +
                    "set, and it is not. Set it before calling Invoke.");
            }

            // The callback takes the place of self, leaving callback(args...).
            lua.Replace(1);

            return lua.PCall(lua.Top - 1, -1 /* LUA_MULTRET */) == LuaStatus.Ok ? lua.Top : -1;
        });

        _bindableMethodsRef = L.Ref(-1);
        L.Pop();
    }

    /// <summary>
    /// Says so, once, when a plain table is passed through a bindable. Roblox hands the
    /// other side a copy; here it is the same table, so a change made there shows here.
    /// </summary>
    private void NoteSharedTables(Lua L, string api)
    {
        for (int i = 2; i <= L.Top; i++)
        {
            if (!L.IsTable(i))
                continue;

            // The value types are tables too, and are immutable, so sharing one is invisible.
            if (L.GetMetatable(i))
            {
                L.Pop();
                continue;
            }

            _context.NoteApproximated(
                api, "tables are passed by reference; Roblox passes a copy, so changes would not be shared");
            return;
        }
    }
}
