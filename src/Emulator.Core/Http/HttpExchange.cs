using System.Text;

namespace Emulator.Core.Http;

/// <summary>Which emulated API a request came from, so the inspector can show it.</summary>
public enum HttpApiSource
{
    HttpGet,
    HttpPost,
    Request,
    HttpRequest,
    SynRequest,
    HttpService,

    /// <summary>
    /// <c>ContentProvider:PreloadAsync</c> fetching what a script named. An engine fetch, so
    /// it identifies as the client, but the script chose it, so it stays in the Inspector.
    /// </summary>
    ContentProvider,

    /// <summary>
    /// The emulator's own request, not a script's: the place lookup behind the Resolve
    /// button and the icon fetch that follows it.
    /// </summary>
    /// <remarks>
    /// Separate from the script sources for two reasons. It labels the request honestly in
    /// the Inspector - these were previously filed as <c>HttpGet</c>, which reads as a
    /// script having called <c>httpget</c>. And it is what lets
    /// <see cref="HttpInterceptor"/> skip the per-host prompt for Roblox's own hosts: the
    /// user pressing Resolve is already the decision the prompt would be asking for.
    /// </remarks>
    Emulator,
}

public enum HttpExchangeState
{
    Pending,
    Completed,
    Failed,
    Denied,
}

/// <summary>
/// One intercepted HTTP request and its response, as shown in the HTTP Inspector.
/// </summary>
/// <remarks>
/// The response body is kept as bytes rather than a string. Scripts fetch Lua source,
/// but they also fetch images and binary blobs, and decoding those as UTF-8 for storage
/// would corrupt what the user is trying to inspect or save.
/// </remarks>
public sealed class HttpExchange
{
    public required int Id { get; init; }

    public required DateTime Timestamp { get; init; }

    public required HttpApiSource Source { get; init; }

    public required string Method { get; init; }

    public required string Url { get; init; }

    public Dictionary<string, string> RequestHeaders { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    public string? RequestBody { get; init; }

    public HttpExchangeState State { get; set; } = HttpExchangeState.Pending;

    public int StatusCode { get; set; }

    public string StatusText { get; set; } = "";

    public Dictionary<string, string> ResponseHeaders { get; } = new(StringComparer.OrdinalIgnoreCase);

    public byte[] ResponseBody { get; set; } = [];

    /// <summary>Set when the body hit <see cref="EmulatorSettings.MaxResponseBytes"/> and was cut short.</summary>
    public bool Truncated { get; set; }

    /// <summary>Transport-level failure (DNS, TLS, timeout). Distinct from an HTTP error status.</summary>
    public string? Error { get; set; }

    public TimeSpan Elapsed { get; set; }

    public string? FinalUrl { get; set; }

    public long ResponseBytes => ResponseBody.LongLength;

    /// <summary>True for 2xx. A 403 or 404 is a completed exchange, not a failure.</summary>
    public bool IsSuccessStatus => StatusCode is >= 200 and < 300;

    public string ContentType =>
        ResponseHeaders.TryGetValue("Content-Type", out string? value) ? value : "";

    /// <summary>
    /// Decodes the body as text for display. Returns a placeholder for binary content
    /// rather than a screen of replacement characters.
    /// </summary>
    public string BodyAsText()
    {
        if (ResponseBody.Length == 0)
            return "";

        if (LooksBinary())
            return $"<{ResponseBody.Length:N0} bytes of binary content ({ContentType})>";

        return DecodeText(ResponseBody);
    }

    /// <summary>
    /// Decodes the body honouring a UTF-8/UTF-16 BOM if present.
    /// </summary>
    /// <remarks>
    /// Scripts hosted on some paste sites are served UTF-8 with a BOM; decoding that as
    /// plain UTF-8 leaves a leading U+FEFF, which makes Luau fail on line 1 with a
    /// confusing "Expected identifier" rather than loading.
    /// </remarks>
    public static string DecodeText(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);

        return Encoding.UTF8.GetString(bytes);
    }

    /// <summary>
    /// Heuristic for "do not try to show this as text": a NUL byte in the first part of
    /// the body. Content-Type is not trusted alone, since plain text is frequently
    /// served as application/octet-stream.
    /// </summary>
    private bool LooksBinary()
    {
        int limit = Math.Min(ResponseBody.Length, 1024);
        for (int i = 0; i < limit; i++)
        {
            if (ResponseBody[i] == 0)
                return true;
        }

        return false;
    }

    /// <summary>A one-line summary for the inspector list.</summary>
    public string Summary =>
        State switch
        {
            HttpExchangeState.Pending => $"{Method} {Url} — pending",
            HttpExchangeState.Denied => $"{Method} {Url} — denied",
            HttpExchangeState.Failed => $"{Method} {Url} — {Error}",
            _ => $"{StatusCode} {Method} {Url} — {ResponseBytes:N0} bytes in {Elapsed.TotalMilliseconds:F0} ms",
        };
}
