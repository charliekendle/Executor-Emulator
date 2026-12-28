using Emulator.Luau;

namespace Emulator.Core.Roblox;

/// <summary>
/// <c>Player:Kick</c>.
/// </summary>
/// <remarks>
/// Reports the message and returns. The message is usually the only account a loader gives of
/// why it stopped, so it goes to the console on every call. The run is not ended: Kick closes
/// a connection rather than stopping scripts, and what a script does next is worth seeing.
/// Roblox's page does not say whether scripts carry on.
///
/// Held in a table rather than made with <c>CustomMethod</c>, which builds a new closure for
/// each read: <c>hookfunction(player.Kick, ...)</c> would then hook a function nobody else has.
/// </remarks>
public sealed partial class RobloxApi
{
    private int _playerMethodsRef = -1;

    private static bool IsPlayerMethod(RobloxInstance self, string key) =>
        key == "Kick" && self.ClassName == "Player";

    private void InstallPlayerMethods(Lua L)
    {
        L.CreateTable(0, 1);

        L.SetHostFunction(-1, "Kick", lua =>
        {
            RobloxInstance self = _bridge.CheckInstance(lua, 1);

            if (!ReferenceEquals(self, _localPlayer))
                return lua.RaiseError("Player:Kick can only kick the local player when it is called from a client");

            string? message = lua.IsNoneOrNil(2) ? null : lua.CheckString(2);

            _context.NoteApproximated(
                "Player:Kick",
                "there is no server to be disconnected from, so the message is shown here and the script carries on");

            _context.Console.Warning(message is null
                ? "The script kicked the player, with no message"
                : $"The script kicked the player: {message}");

            return 0;
        });

        _playerMethodsRef = L.Ref(-1);
        L.Pop();
    }
}
