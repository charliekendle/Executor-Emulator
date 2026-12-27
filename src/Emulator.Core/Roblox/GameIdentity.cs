namespace Emulator.Core.Roblox;

/// <summary>
/// The place and universe a script is told it is running in.
/// </summary>
/// <remarks>
/// A great deal of published script code gates on <c>game.PlaceId</c> - a hub script
/// picks which game-specific module to load, or refuses to run outside the place it was
/// written for. Without a configurable identity those scripts take their "wrong game"
/// branch and nothing useful happens, so this is set before a run and read back through
/// <c>game.PlaceId</c>, <c>game.GameId</c> and <c>game.JobId</c>.
///
/// This is identity only. It is not a connection, a session or any form of
/// authentication: nothing here makes the emulator a client of that place, and a script
/// that tries to talk to the place's servers will still fail. The values exist so that a
/// script's own branching can be exercised and inspected.
/// </remarks>
public sealed class GameIdentity
{
    /// <summary>The place id reported as <c>game.PlaceId</c>. Zero means "not in a place".</summary>
    public long PlaceId { get; set; }

    /// <summary>
    /// The universe id reported as <c>game.GameId</c>.
    /// </summary>
    /// <remarks>
    /// In Roblox these are different numbers and a place id is not a universe id. When
    /// only a place id is known, this is left at zero rather than being set to the place
    /// id, because a script comparing the two would otherwise see a relationship that
    /// does not hold. <see cref="PlaceLookup"/> can fill it in from the public API.
    /// </remarks>
    public long GameId { get; set; }

    /// <summary>
    /// The per-server job id reported as <c>game.JobId</c>.
    /// </summary>
    /// <remarks>
    /// Roblox issues a fresh GUID per server instance. A new one is generated per
    /// emulator session so that a script treating it as a server fingerprint sees
    /// something well-formed and stable for the session.
    /// </remarks>
    public string JobId { get; set; } = Guid.NewGuid().ToString();

    public int PlaceVersion { get; set; } = 1;

    /// <summary>The place name, used as <c>game.Name</c> and shown in the explorer.</summary>
    public string PlaceName { get; set; } = DefaultPlaceName;

    private const string DefaultPlaceName = "Place";

    public string CreatorName { get; set; } = "";

    public long CreatorId { get; set; }

    /// <summary>Matches Roblox's Enum.CreatorType; "User" or "Group".</summary>
    public string CreatorType { get; set; } = DefaultCreatorType;

    private const string DefaultCreatorType = "User";

    /// <summary>True once the details came from the Roblox public API rather than being typed in.</summary>
    public bool Resolved { get; set; }

    /// <summary>
    /// The CDN address of the place's icon, filled in by <see cref="PlaceLookup"/>.
    /// </summary>
    /// <remarks>
    /// The address rather than the image: this is persisted with the rest of the identity,
    /// and settings.json is no place for a PNG. The window fetches the bytes when it has
    /// them to show.
    /// </remarks>
    public string IconUrl { get; set; } = "";

    /// <summary>The local player's identity, read through <c>Players.LocalPlayer</c>.</summary>
    public long LocalUserId { get; set; } = 1;

    public string LocalUserName { get; set; } = "EmulatorUser";

    public string LocalDisplayName { get; set; } = "Emulator User";

    public GameIdentity Clone() => (GameIdentity)MemberwiseClone();

    /// <summary>
    /// Moves to another place, forgetting everything that described the last one. Returns
    /// false, having changed nothing, if it is the same place.
    /// </summary>
    /// <remarks>
    /// The universe, name, creator and icon belong to the place they were looked up for.
    /// Keeping any of them would describe the new id with the old place's details, and with
    /// HTTP off nothing would ever come along to correct it. A different place also means a
    /// different server, so a script fingerprinting the JobId sees that change too.
    /// </remarks>
    public bool ChangePlace(long placeId)
    {
        if (placeId == PlaceId)
            return false;

        PlaceId = placeId;
        GameId = 0;
        PlaceName = DefaultPlaceName;
        CreatorName = "";
        CreatorId = 0;
        CreatorType = DefaultCreatorType;
        IconUrl = "";
        Resolved = false;
        NewJobId();

        return true;
    }

    /// <summary>Starts a new server session, as reconnecting to a place would.</summary>
    public void NewJobId() => JobId = Guid.NewGuid().ToString();

    public string Describe() =>
        PlaceId == 0
            ? "no place set"
            : $"PlaceId {PlaceId}" +
              (GameId != 0 ? $", GameId {GameId}" : "") +
              (Resolved ? $" ({PlaceName})" : "");
}
