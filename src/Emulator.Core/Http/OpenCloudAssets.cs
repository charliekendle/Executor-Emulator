using System.Text.Json;

namespace Emulator.Core.Http;

/// <summary>
/// Asks Roblox's Open Cloud for the address of an asset's original file, with the user's key.
/// </summary>
/// <remarks>
/// <c>asset-delivery-api</c> rather than <c>assets/v1</c>, which returns an asset's metadata
/// and never its content. Roblox marks the endpoint experimental, and its page does not say
/// whether a key can reach an asset its owner did not upload.
/// </remarks>
public sealed class OpenCloudAssets(HttpInterceptor http, string? endpoint = null)
{
    public const string DefaultEndpoint = "https://apis.roblox.com/asset-delivery-api/v1/assetId/{0}";

    /// <summary>The permission a key needs, as Creator Hub names it.</summary>
    public const string RequiredScope = "legacy-asset:manage";

    private readonly string _endpoint = endpoint ?? DefaultEndpoint;

    /// <param name="Location">The temporary address of the file, or null if there is none.</param>
    public sealed record LocateResult(string? Location, string Message)
    {
        public bool Success => Location is not null;
    }

    public async Task<LocateResult> LocateAsync(
        string key, long assetId, CancellationToken cancellationToken = default)
    {
        HttpExchange exchange = await http.SendAsync(
            HttpApiSource.Emulator,
            "GET",
            string.Format(_endpoint, assetId),
            null,
            null,
            cancellationToken,
            new KeyValuePair<string, string>("x-api-key", key)).ConfigureAwait(false);

        if (exchange.State is HttpExchangeState.Denied or HttpExchangeState.Failed)
            return new LocateResult(null, $"the request did not go through: {exchange.Error}");

        if (!exchange.IsSuccessStatus)
            return new LocateResult(null, Explain(exchange, assetId));

        try
        {
            using JsonDocument document = JsonDocument.Parse(exchange.ResponseBody);

            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("location", out JsonElement location) &&
                location.GetString() is { Length: > 0 } address)
            {
                return new LocateResult(address, $"the key can download asset {assetId}");
            }
        }
        catch (JsonException)
        {
        }

        return new LocateResult(null, $"Roblox answered HTTP {exchange.StatusCode} without a download address");
    }

    /// <summary>
    /// Roblox's own text is quoted because one status covers several causes: a mistyped key,
    /// an expired one and a missing permission do not have statuses of their own.
    /// </summary>
    private static string Explain(HttpExchange exchange, long assetId)
    {
        string hint = exchange.StatusCode switch
        {
            401 => "the key was not accepted. It may be mistyped or expired; Roblox expires a key left unused for 60 days",
            403 => $"the key is not allowed to fetch asset {assetId}. It may lack the {RequiredScope} permission, or access to that asset",
            404 => $"asset {assetId} was not found",
            429 => "too many requests; wait a minute and try again",
            _ => "the request failed",
        };

        string body = System.Text.Encoding.UTF8.GetString(exchange.ResponseBody).ReplaceLineEndings(" ").Trim();

        if (body.Length > 200)
            body = body[..200] + "...";

        return body.Length == 0
            ? $"HTTP {exchange.StatusCode}: {hint}"
            : $"HTTP {exchange.StatusCode}: {hint}. Roblox said: {body}";
    }
}
