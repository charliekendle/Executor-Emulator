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
/// They are the one source that does not write a completion line to the console, and the
/// one that skips the per-host prompt for Roblox's own hosts - both because the user
/// pressing Resolve, or typing an id, has already asked for exactly these four requests.
/// Neither changes what the inspector holds, which is the part this paragraph is about.
///
/// Both endpoints are public and unauthenticated. A private or deleted place returns
/// 404 and the identity is left with just the place id the user typed, which is still
/// enough for a script's PlaceId check.
/// </remarks>
public sealed class PlaceLookup(HttpInterceptor http, PlaceLookup.Endpoints? endpoints = null)
{
    private readonly Endpoints _endpoints = endpoints ?? new Endpoints();

    /// <summary>The addresses to ask, each with a place or universe id to fill in.</summary>
    public sealed record Endpoints
    {
        public string Universe { get; init; } = "https://apis.roblox.com/universes/v1/places/{0}/universe";

        public string Games { get; init; } = "https://games.roblox.com/v1/games?universeIds={0}";

        public string Icon { get; init; } =
            "https://thumbnails.roblox.com/v1/games/icons?universeIds={0}&size=150x150&format=Png&isCircular=false";
    }

    /// <param name="Icon">
    /// The place's icon as PNG bytes, or null if there was none to fetch or fetching it
    /// failed. Never a reason to call the lookup itself failed.
    /// </param>
    public sealed record LookupResult(bool Success, string Message, byte[]? Icon = null);

    /// <summary>
    /// Resolves the universe id, place name and creator for <paramref name="identity"/>.
    /// Mutates the identity in place on success.
    /// </summary>
    /// <remarks>
    /// The identity is shared, and can move to another place while a request is out. So the
    /// id is read once, and the answers are applied only if the identity is still at the
    /// place they are about.
    /// <para>
    /// The awaits here deliberately come back to the caller's context. The window calls
    /// this from the UI thread, which is also where the id is edited, so the check and the
    /// writes after it cannot have an edit land between them.
    /// </para>
    /// </remarks>
    public async Task<LookupResult> ResolveAsync(GameIdentity identity, CancellationToken cancellationToken = default)
    {
        long placeId = identity.PlaceId;

        if (placeId <= 0)
            return new LookupResult(false, "enter a place id first");

        HttpExchange universeExchange = await http.SendAsync(
            HttpApiSource.Emulator,
            "GET",
            string.Format(_endpoints.Universe, placeId),
            null,
            null,
            cancellationToken);

        if (universeExchange.State == HttpExchangeState.Denied)
            return new LookupResult(false, $"lookup blocked: {universeExchange.Error}");

        if (universeExchange.State == HttpExchangeState.Failed)
            return new LookupResult(false, $"lookup failed: {universeExchange.Error}");

        if (!universeExchange.IsSuccessStatus)
        {
            return new LookupResult(false,
                $"Roblox returned HTTP {universeExchange.StatusCode} for place {placeId}; " +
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

        // The games endpoint carries the name and creator. A failure here is not fatal -
        // the ids are the part scripts actually branch on.
        HttpExchange gameExchange = await http.SendAsync(
            HttpApiSource.Emulator,
            "GET",
            string.Format(_endpoints.Games, universeId),
            null,
            null,
            cancellationToken);

        if (identity.PlaceId != placeId)
            return Superseded(placeId);

        identity.GameId = universeId;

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

        string message = $"resolved place {placeId}: \"{identity.PlaceName}\" (universe {universeId})";

        (string Url, byte[] Image)? icon = await FetchIconAsync(universeId, cancellationToken);

        if (identity.PlaceId != placeId)
            return Superseded(placeId);

        identity.IconUrl = icon?.Url ?? "";

        return new LookupResult(true, message, icon?.Image);
    }

    private static LookupResult Superseded(long placeId) =>
        new(false, $"the place id changed while {placeId} was being looked up; its details were discarded");

    /// <summary>
    /// Fetches the place's icon: the thumbnails endpoint for its CDN address, then the
    /// image itself.
    /// </summary>
    /// <remarks>
    /// Two requests, both through the interceptor, so both appear in the HTTP Inspector
    /// like every other request the emulator makes. Neither prompts: an
    /// <see cref="HttpApiSource.Emulator"/> request to a Roblox host is pre-approved,
    /// which is what stopped one place lookup from asking about four hosts in a row.
    /// <para>
    /// Nothing here is fatal. An icon is decoration on an identity that is already
    /// resolved, so every failure returns null and leaves the lookup successful.
    /// </para>
    /// <para>
    /// Note the endpoint answers HTTP 200 with a placeholder icon for a universe id that
    /// does not exist, so the response cannot be used to tell a real universe from a
    /// made-up one. It is only ever called with an id the universes endpoint just gave us.
    /// </para>
    /// </remarks>
    private async Task<(string Url, byte[] Image)?> FetchIconAsync(long universeId, CancellationToken cancellationToken)
    {
        HttpExchange iconExchange = await http.SendAsync(
            HttpApiSource.Emulator,
            "GET",
            string.Format(_endpoints.Icon, universeId),
            null,
            null,
            cancellationToken).ConfigureAwait(false);

        if (!iconExchange.IsSuccessStatus)
            return null;

        string? imageUrl = ReadIconUrl(iconExchange.ResponseBody);

        if (string.IsNullOrEmpty(imageUrl))
            return null;

        HttpExchange imageExchange = await http.SendAsync(
            HttpApiSource.Emulator,
            "GET",
            imageUrl,
            null,
            null,
            cancellationToken).ConfigureAwait(false);

        if (!imageExchange.IsSuccessStatus || imageExchange.ResponseBody.Length == 0)
            return null;

        return (imageUrl, imageExchange.ResponseBody);
    }

    /// <summary>
    /// Reads the image address out of a thumbnails response, or null if there is not one
    /// to read.
    /// </summary>
    /// <remarks>
    /// Separate from the fetch because this is where the decisions are. The endpoint
    /// answers 200 in several shapes that carry no usable image, and each has to be told
    /// from a real one: an empty <c>data</c> array, and a <c>state</c> of <c>Pending</c>
    /// (the icon is still being generated) or <c>Blocked</c> (moderation removed it), both
    /// of which still carry an <c>imageUrl</c> pointing at a placeholder. Taking the URL
    /// without checking the state would put Roblox's grey placeholder in the toolbar and
    /// call it the place's icon.
    /// </remarks>
    public static string? ReadIconUrl(byte[] response)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(response);

            if (!document.RootElement.TryGetProperty("data", out JsonElement data) ||
                data.ValueKind != JsonValueKind.Array ||
                data.GetArrayLength() == 0)
            {
                return null;
            }

            JsonElement entry = data[0];

            if (!entry.TryGetProperty("state", out JsonElement state) ||
                state.GetString() != "Completed")
            {
                return null;
            }

            return entry.TryGetProperty("imageUrl", out JsonElement url) ? url.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
