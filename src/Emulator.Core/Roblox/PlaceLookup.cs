using System.Text.Json;
using Emulator.Core.Http;

namespace Emulator.Core.Roblox;

/// <summary>
/// Fills in a <see cref="GameIdentity"/> from a place id using Roblox's public API.
/// </summary>
/// <remarks>
/// Optional, and it goes through <see cref="HttpInterceptor"/> like any other request,
/// so these lookups appear in the HTTP Inspector too. Hiding the emulator's own traffic
/// while showing the script's would make the inspector misleading.
///
/// Both endpoints are public and unauthenticated. A private or deleted place returns
/// 404 and the identity is left with just the place id the user typed, which is still
/// enough for a script's PlaceId check.
/// </remarks>
public sealed class PlaceLookup(HttpInterceptor http)
{
    private const string UniverseEndpoint = "https://apis.roblox.com/universes/v1/places/{0}/universe";
    private const string GamesEndpoint = "https://games.roblox.com/v1/games?universeIds={1}";

    public sealed record LookupResult(bool Success, string Message);

    /// <summary>
    /// Resolves the universe id, place name and creator for <paramref name="identity"/>.
    /// Mutates the identity in place on success.
    /// </summary>
    public async Task<LookupResult> ResolveAsync(GameIdentity identity, CancellationToken cancellationToken = default)
    {
        if (identity.PlaceId <= 0)
            return new LookupResult(false, "enter a place id first");

        HttpExchange universeExchange = await http.SendAsync(
            HttpApiSource.HttpGet,
            "GET",
            string.Format(UniverseEndpoint, identity.PlaceId),
            null,
            null,
            cancellationToken).ConfigureAwait(false);

        if (universeExchange.State == HttpExchangeState.Denied)
            return new LookupResult(false, $"lookup blocked: {universeExchange.Error}");

        if (universeExchange.State == HttpExchangeState.Failed)
            return new LookupResult(false, $"lookup failed: {universeExchange.Error}");

        if (!universeExchange.IsSuccessStatus)
        {
            return new LookupResult(false,
                $"Roblox returned HTTP {universeExchange.StatusCode} for place {identity.PlaceId}; " +
                "the place may be private or may not exist. The place id is still set.");
        }

        long universeId;
        try
        {
            using JsonDocument document = JsonDocument.Parse(universeExchange.ResponseBody);
            if (!document.RootElement.TryGetProperty("universeId", out JsonElement element))
                return new LookupResult(false, "the universe response did not contain a universeId");

            universeId = element.GetInt64();
        }
        catch (JsonException ex)
        {
            return new LookupResult(false, $"could not parse the universe response: {ex.Message}");
        }

        identity.GameId = universeId;

        // The games endpoint carries the name and creator. A failure here is not fatal -
        // the ids are the part scripts actually branch on.
        HttpExchange gameExchange = await http.SendAsync(
            HttpApiSource.HttpGet,
            "GET",
            string.Format(GamesEndpoint, identity.PlaceId, universeId),
            null,
            null,
            cancellationToken).ConfigureAwait(false);

        if (gameExchange.IsSuccessStatus)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(gameExchange.ResponseBody);

                if (document.RootElement.TryGetProperty("data", out JsonElement data) &&
                    data.ValueKind == JsonValueKind.Array &&
                    data.GetArrayLength() > 0)
                {
                    JsonElement game = data[0];

                    if (game.TryGetProperty("name", out JsonElement name))
                        identity.PlaceName = name.GetString() ?? identity.PlaceName;

                    if (game.TryGetProperty("creator", out JsonElement creator))
                    {
                        if (creator.TryGetProperty("name", out JsonElement creatorName))
                            identity.CreatorName = creatorName.GetString() ?? "";

                        if (creator.TryGetProperty("id", out JsonElement creatorId))
                            identity.CreatorId = creatorId.GetInt64();

                        if (creator.TryGetProperty("type", out JsonElement creatorType))
                            identity.CreatorType = creatorType.GetString() ?? "User";
                    }
                }
            }
            catch (JsonException)
            {
                // Keep the universe id; the descriptive fields are a convenience.
            }
        }

        identity.Resolved = true;

        return new LookupResult(true,
            $"resolved place {identity.PlaceId}: \"{identity.PlaceName}\" (universe {identity.GameId})");
    }
}
