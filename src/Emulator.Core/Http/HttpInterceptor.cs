using System.Diagnostics;
using System.Net;
using System.Text;

namespace Emulator.Core.Http;

/// <summary>Details the UI needs to ask the user whether a request may go out.</summary>
public sealed record HttpApprovalRequest(string Method, string Url, string Host, HttpApiSource Source);

/// <summary>
/// Performs every outbound request on behalf of emulated executor APIs, and records it.
/// </summary>
/// <remarks>
/// Nothing in the emulator reaches the network except through here, so the HTTP
/// Inspector sees every request a script makes by construction rather than by each API
/// remembering to report itself. The emulator's own requests to Roblox are left out of it;
/// see <see cref="IsHiddenFromInspector"/>.
///
/// Two behaviours are deliberate and differ from a real executor:
/// error statuses are returned to the script as-is (a 403 stays a 403 rather than
/// becoming an empty string), and redirects are not followed by default so the
/// inspector shows the real 301/302.
/// </remarks>
public sealed class HttpInterceptor : IDisposable
{
    private readonly EmulatorSettings _settings;
    private readonly ConsoleSink _console;
    private readonly HttpClient _client;
    private readonly List<HttpExchange> _history = [];
    private readonly Lock _historyLock = new();
    private int _nextId;

    /// <summary>
    /// Asks the user to approve a host. Set by the UI; when null, requests to
    /// unapproved hosts are refused rather than silently allowed.
    /// </summary>
    public Func<HttpApprovalRequest, bool>? ApprovalHandler { get; set; }

    /// <summary>
    /// A snapshot-friendly view of every exchange. The UI keeps its own observable
    /// collection fed by <see cref="ExchangeRecorded"/> marshalled onto the dispatcher,
    /// because this list is written from the script thread and WPF will not accept
    /// cross-thread collection changes.
    /// </summary>
    public IReadOnlyList<HttpExchange> History
    {
        get
        {
            lock (_historyLock)
            {
                return _history.ToArray();
            }
        }
    }

    /// <summary>Whether anything may go out at all.</summary>
    internal bool IsEnabled => _settings.AllowHttp;

    public event Action<HttpExchange>? ExchangeRecorded;

    public event Action<HttpExchange>? ExchangeCompleted;

    /// <summary>
    /// Raised once for every exchange when it is settled - completed, failed or denied -
    /// including the ones the Inspector does not show.
    /// </summary>
    /// <remarks>
    /// For the environment log, which decides for itself what it records. Raised on
    /// whichever thread finished the request, which for a script's request is a pool
    /// thread while the VM thread waits on it, so a handler must not touch the VM.
    /// </remarks>
    public event Action<HttpExchange>? ExchangeFinished;

    public HttpInterceptor(EmulatorSettings settings, ConsoleSink console)
    {
        _settings = settings;
        _console = console;

        _client = CreateClient();
    }

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            // Followed by SendAsync instead. The handler would go wherever the server
            // pointed without asking, and every host has to pass IsPermitted.
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            // Scripts commonly hit the same host repeatedly; pooling avoids a fresh TLS
            // handshake per call and keeps the inspector's timings meaningful.
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            UseCookies = false,
        };

        return new HttpClient(handler, disposeHandler: true);
    }

    /// <summary>
    /// Runs a request, blocking the calling thread until it completes.
    /// </summary>
    /// <remarks>
    /// Executor HTTP APIs are synchronous from a script's point of view, so this blocks
    /// the script thread. It must never be called on the UI thread - the script thread
    /// is a dedicated background thread for exactly this reason.
    /// </remarks>
    public HttpExchange Send(HttpApiSource source, string method, string url, IDictionary<string, string>? headers, string? body)
    {
        return SendAsync(source, method, url, headers, body).GetAwaiter().GetResult();
    }

    /// <param name="secretHeader">
    /// A credential of the user's to send to the first host only. It is put on the request
    /// and not on the <see cref="HttpExchange"/>, so nothing that shows, saves or logs an
    /// exchange can carry it.
    /// </param>
    public async Task<HttpExchange> SendAsync(
        HttpApiSource source,
        string method,
        string url,
        IDictionary<string, string>? headers,
        string? body,
        CancellationToken cancellationToken = default,
        KeyValuePair<string, string>? secretHeader = null)
    {
        var exchange = new HttpExchange
        {
            Id = Interlocked.Increment(ref _nextId),
            Timestamp = DateTime.Now,
            Source = source,
            Method = method.ToUpperInvariant(),
            Url = url,
            RequestBody = body,
        };

        try
        {
            return await SendCoreAsync(exchange, url, headers, body, cancellationToken, secretHeader)
                .ConfigureAwait(false);
        }
        finally
        {
            ExchangeFinished?.Invoke(exchange);
        }
    }

    private async Task<HttpExchange> SendCoreAsync(
        HttpExchange exchange,
        string url,
        IDictionary<string, string>? headers,
        string? body,
        CancellationToken cancellationToken,
        KeyValuePair<string, string>? secretHeader)
    {
        if (headers is not null)
        {
            foreach (KeyValuePair<string, string> header in headers)
                exchange.RequestHeaders[header.Key] = header.Value;
        }

        Record(exchange);

        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            Fail(exchange, $"'{url}' is not an absolute URL");
            return exchange;
        }

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            Fail(exchange, $"the '{uri.Scheme}' scheme is not supported; only http and https are");
            return exchange;
        }

        if (!IsPermitted(exchange, uri, url, out string denyReason))
        {
            Deny(exchange, url, denyReason);
            return exchange;
        }

        long startedAt = Stopwatch.GetTimestamp();
        HttpResponseMessage? response = null;

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            var verb = new HttpMethod(exchange.Method);
            Uri target = uri;

            for (int redirects = 0; ; redirects++)
            {
                timeoutCts.CancelAfter(_settings.HttpTimeout);

                using HttpRequestMessage request = BuildRequest(exchange, verb, target, uri, body, secretHeader);

                response = await _client
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                    .ConfigureAwait(false);

                if (!_settings.FollowRedirects ||
                    redirects == MaxRedirects ||
                    RedirectTarget(response, target) is not { } next)
                {
                    break;
                }

                // Asking can put a prompt on screen, and the time the user takes to read it
                // is not the server's.
                timeoutCts.CancelAfter(Timeout.InfiniteTimeSpan);

                if (!IsPermitted(exchange, next, next.AbsoluteUri, out denyReason))
                {
                    exchange.Elapsed = Stopwatch.GetElapsedTime(startedAt);
                    Deny(exchange, next.AbsoluteUri, $"{url} redirected to it, and {denyReason}");
                    return exchange;
                }

                // As browsers do, and as HttpClient did here: a redirected POST becomes a
                // GET, except for 307 and 308, which exist to say that it must not.
                bool becomesGet = response.StatusCode switch
                {
                    HttpStatusCode.SeeOther => verb != HttpMethod.Head,
                    HttpStatusCode.Moved or HttpStatusCode.Found or HttpStatusCode.Ambiguous => verb == HttpMethod.Post,
                    _ => false,
                };

                if (becomesGet)
                {
                    verb = HttpMethod.Get;
                    body = null;
                }

                target = next;
                response.Dispose();
                response = null;
            }

            exchange.StatusCode = (int)response.StatusCode;
            exchange.StatusText = response.ReasonPhrase ?? response.StatusCode.ToString();
            exchange.FinalUrl = target.ToString();

            foreach (var header in response.Headers)
                exchange.ResponseHeaders[header.Key] = string.Join(", ", header.Value);

            foreach (var header in response.Content.Headers)
                exchange.ResponseHeaders[header.Key] = string.Join(", ", header.Value);

            exchange.ResponseBody = await ReadLimitedAsync(response, exchange, timeoutCts.Token).ConfigureAwait(false);
            exchange.State = HttpExchangeState.Completed;
            exchange.Elapsed = Stopwatch.GetElapsedTime(startedAt);

            LogCompletion(exchange);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            exchange.Elapsed = Stopwatch.GetElapsedTime(startedAt);
            Fail(exchange, $"timed out after {_settings.HttpTimeout.TotalSeconds:F0}s");
        }
        catch (HttpRequestException ex)
        {
            exchange.Elapsed = Stopwatch.GetElapsedTime(startedAt);
            Fail(exchange, ex.InnerException?.Message ?? ex.Message);
        }
        catch (Exception ex)
        {
            exchange.Elapsed = Stopwatch.GetElapsedTime(startedAt);
            Fail(exchange, $"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            response?.Dispose();
        }

        if (!IsHiddenFromInspector(exchange))
            ExchangeCompleted?.Invoke(exchange);

        return exchange;
    }

    private const int MaxRedirects = 5;

    /// <summary>Where a response redirects to, or null if it is not one to follow.</summary>
    private static Uri? RedirectTarget(HttpResponseMessage response, Uri from)
    {
        if (response.StatusCode is not (HttpStatusCode.Ambiguous or HttpStatusCode.Moved or HttpStatusCode.Found
                or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect) ||
            response.Headers.Location is not { } location)
        {
            return null;
        }

        Uri target = location.IsAbsoluteUri ? location : new Uri(from, location);

        // Never from https down to http, which would expose what the first request kept
        // private, and never to a scheme that is not HTTP at all.
        bool followable = target.Scheme == Uri.UriSchemeHttps ||
            (target.Scheme == Uri.UriSchemeHttp && from.Scheme == Uri.UriSchemeHttp);

        return followable ? target : null;
    }

    private HttpRequestMessage BuildRequest(
        HttpExchange exchange, HttpMethod method, Uri target, Uri original, string? body,
        KeyValuePair<string, string>? secretHeader)
    {
        var request = new HttpRequestMessage(method, target);

        if (body is not null)
        {
            string contentType = exchange.RequestHeaders.TryGetValue("Content-Type", out string? ct)
                ? ct
                : "application/json";

            request.Content = new StringContent(body, Encoding.UTF8);
            request.Content.Headers.ContentType =
                System.Net.Http.Headers.MediaTypeHeaderValue.Parse(contentType);
        }

        bool sameOrigin = Uri.Compare(
            target, original, UriComponents.SchemeAndServer, UriFormat.Unescaped,
            StringComparison.OrdinalIgnoreCase) == 0;

        ApplyHeaders(request, exchange, sameOrigin);

        if (sameOrigin && secretHeader is { } secret)
            request.Headers.TryAddWithoutValidation(secret.Key, secret.Value);

        return request;
    }

    private void ApplyHeaders(HttpRequestMessage request, HttpExchange exchange, bool sameOrigin)
    {
        bool sawUserAgent = false;

        foreach (KeyValuePair<string, string> header in exchange.RequestHeaders)
        {
            // Credentials were given for the host the script named, not for wherever that
            // host chose to send the request next.
            if (!sameOrigin && CredentialHeaders.Contains(header.Key, StringComparer.OrdinalIgnoreCase))
                continue;

            if (string.Equals(header.Key, "Content-Type", StringComparison.OrdinalIgnoreCase))
                continue; // already applied to the content

            if (string.Equals(header.Key, "User-Agent", StringComparison.OrdinalIgnoreCase))
                sawUserAgent = true;

            // Content headers must go on the content, not the request; TryAddWithoutValidation
            // on the wrong collection silently drops them.
            if (!request.Headers.TryAddWithoutValidation(header.Key, header.Value))
                request.Content?.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        if (!sawUserAgent)
        {
            string agent = UserAgentFor(exchange.Source);
            request.Headers.TryAddWithoutValidation("User-Agent", agent);
            exchange.RequestHeaders["User-Agent"] = agent;
        }
    }

    /// <summary>
    /// Which User-Agent a request identifies itself with, by what made it.
    /// </summary>
    /// <remarks>
    /// Three different things make requests here and a real executor presents them as
    /// three different clients, so collapsing them into one string is what broke
    /// Luarmor. The engine's own fetches are the Roblox client; <c>request</c> is the
    /// executor, which sUNC documents as carrying an "Executor name and version string";
    /// and the emulator's own lookups are the emulator, which is nobody's script.
    /// </remarks>
    private string UserAgentFor(HttpApiSource source) => source switch
    {
        HttpApiSource.Emulator => _settings.UserAgent,
        HttpApiSource.Request or HttpApiSource.HttpRequest or HttpApiSource.SynRequest =>
            $"{_settings.ExecutorName}/{_settings.ExecutorVersion}",
        _ => _settings.ClientUserAgent,
    };

    private static readonly string[] CredentialHeaders = ["Authorization", "Cookie", "x-api-key"];

    /// <summary>
    /// Reads the body up to the configured cap.
    /// </summary>
    /// <remarks>
    /// Content-Length is not trusted as the limit: it can be absent on a chunked
    /// response and can lie. The stream is read incrementally and cut off at the cap,
    /// with <see cref="HttpExchange.Truncated"/> set so the UI can say so.
    /// </remarks>
    private async Task<byte[]> ReadLimitedAsync(HttpResponseMessage response, HttpExchange exchange, CancellationToken cancellationToken)
    {
        long limit = _settings.MaxResponseBytes;

        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();

        byte[] chunk = new byte[81920];
        while (true)
        {
            int read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0)
                break;

            long remaining = limit - buffer.Length;
            if (read >= remaining)
            {
                buffer.Write(chunk, 0, (int)remaining);
                exchange.Truncated = true;
                break;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    /// <param name="url">What to show the user: the address about to be requested.</param>
    private bool IsPermitted(HttpExchange exchange, Uri uri, string url, out string reason)
    {
        if (!_settings.AllowHttp)
        {
            reason = "outbound HTTP is disabled; enable it in Settings";
            return false;
        }

        string host = uri.Host;

        if (_settings.BlockedHosts.Contains(host))
        {
            reason = $"'{host}' was refused earlier in this session";
            return false;
        }

        if (!_settings.PromptPerHost || _settings.ApprovedHosts.Contains(host))
        {
            reason = "";
            return true;
        }

        // The emulator's own lookups to Roblox go without asking. Pressing Resolve is
        // already the decision the prompt would be asking for, and it asked four times -
        // the universes, games, thumbnails and CDN hosts - for one button press.
        //
        // Deliberately narrow on both sides. Only Emulator-sourced requests qualify, so a
        // script calling httpget on the same host still prompts; and only Roblox's own
        // domains qualify, so this is not a general "trust the emulator" hole. It is still
        // under AllowHttp, which is the switch that means no network at all.
        //
        // ScriptBlox is the one other host, for the executor names in Settings. Opening
        // that dropdown is the decision there. The whole host is matched, not subdomains.
        if (exchange.Source == HttpApiSource.Emulator &&
            (IsRobloxHost(host) || host.Equals(ExecutorListHost, StringComparison.OrdinalIgnoreCase)))
        {
            reason = "";
            return true;
        }

        // ContentProvider:PreloadAsync goes without asking to Roblox's hosts too, at the
        // user's request, and only there. It does not open the route the comment above
        // closes: a script names an asset number and never a URL. The thumbnail service's
        // address is fixed, and the download is whatever Roblox answered, which ImageAssets
        // follows only to a Roblox host. See IsPreloadFromRoblox for the rest of the rule.
        if (exchange.Source == HttpApiSource.ContentProvider && IsRobloxHost(host))
        {
            reason = "";
            return true;
        }

        Func<HttpApprovalRequest, bool>? handler = ApprovalHandler;
        if (handler is null)
        {
            // No UI attached to ask. Refusing is the safe default - a headless caller
            // that wants network access can turn PromptPerHost off explicitly.
            reason = $"'{host}' is not approved and there is no way to ask";
            return false;
        }

        bool approved = handler(new HttpApprovalRequest(exchange.Method, url, host, exchange.Source));

        if (approved)
        {
            _settings.ApprovedHosts.Add(host);
            _console.Security($"approved requests to {host} for this session");
            reason = "";
            return true;
        }

        _settings.BlockedHosts.Add(host);
        reason = $"'{host}' was refused";
        return false;
    }

    /// <summary>
    /// Roblox's own domains, for the pre-approval above.
    /// </summary>
    /// <remarks>
    /// Matched on a dot boundary or the whole host, never as a substring: a bare
    /// <c>EndsWith("roblox.com")</c> would also match <c>notroblox.com</c>, and a
    /// <c>Contains</c> would match <c>roblox.com.example.net</c>, which is an attacker's
    /// host with Roblox's name in front of it. Both are the classic way this check is got
    /// wrong, and both would hand a script's chosen host a free pass.
    /// </remarks>
    internal static bool IsRobloxHost(string host)
    {
        foreach (string domain in RobloxDomains)
        {
            if (host.Equals(domain, StringComparison.OrdinalIgnoreCase))
                return true;

            if (host.Length > domain.Length
                && host[^(domain.Length + 1)] == '.'
                && host.EndsWith(domain, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static readonly string[] RobloxDomains = ["roblox.com", "rbxcdn.com"];

    private static readonly string ExecutorListHost = new Uri(ExecutorList.DefaultUrl).Host;

    /// <summary>
    /// Writes a request's result to the console, unless it was one of the emulator's own.
    /// </summary>
    /// <remarks>
    /// A place lookup is four requests, and four lines of someone else's HTTP between a
    /// script's own output is noise - the user asked for a place id, not for a transcript
    /// of how it was found.
    /// <para>
    /// This is about the console alone. What the HTTP Inspector shows is decided by
    /// <see cref="IsHiddenFromInspector"/>, and the two answer separately.
    /// </para>
    /// <para>
    /// Failures are not suppressed - see <see cref="Fail"/>. A lookup that did not work is
    /// exactly when someone needs to know a request was made.
    /// </para>
    /// </remarks>
    private void LogCompletion(HttpExchange exchange)
    {
        if (exchange.Source == HttpApiSource.Emulator || IsPreloadFromRoblox(exchange))
            return;

        string note = exchange.Truncated ? " (truncated)" : "";
        string message =
            $"{exchange.Method} {exchange.Url} -> {exchange.StatusCode} {exchange.StatusText}, " +
            $"{exchange.ResponseBytes:N0} bytes in {exchange.Elapsed.TotalMilliseconds:F0} ms{note}";

        if (exchange.IsSuccessStatus)
            _console.Info(message);
        else
            _console.Warning(message);
    }

    private void Deny(HttpExchange exchange, string url, string reason)
    {
        exchange.State = HttpExchangeState.Denied;
        exchange.Error = reason;

        if (!IsSilent(exchange))
            _console.Security($"blocked {exchange.Method} {url} — {reason}");

        if (!IsHiddenFromInspector(exchange))
            ExchangeCompleted?.Invoke(exchange);
    }

    private void Fail(HttpExchange exchange, string error)
    {
        exchange.State = HttpExchangeState.Failed;
        exchange.Error = error;

        if (!IsSilent(exchange))
            _console.Error($"{exchange.Method} {exchange.Url} failed: {error}");
    }

    private void Record(HttpExchange exchange)
    {
        lock (_historyLock)
        {
            _history.Add(exchange);
        }

        if (!IsHiddenFromInspector(exchange))
            ExchangeRecorded?.Invoke(exchange);
    }

    /// <summary>
    /// Requests that write nothing to the console either, failures included.
    /// </summary>
    /// <remarks>
    /// Only for requests that serve the emulator's own settings and say nothing about a
    /// script. Matched on the whole URL and the source, so a script fetching the same
    /// address is still shown.
    /// </remarks>
    private static readonly string[] HiddenUrls = [ExecutorList.DefaultUrl];

    private static bool IsSilent(HttpExchange exchange) =>
        exchange.Source == HttpApiSource.Emulator && HiddenUrls.Contains(exchange.Url);

    /// <summary>
    /// Whether an exchange is left out of the HTTP Inspector and the request list. It stays
    /// in <see cref="History"/>.
    /// </summary>
    /// <remarks>
    /// The emulator's own requests to Roblox: place lookups, icons and image assets. The
    /// inspector is for reading what a script did. Both halves of the test matter - a
    /// script's request to the same host is always shown.
    /// </remarks>
    private static bool IsHiddenFromInspector(HttpExchange exchange) =>
        IsSilent(exchange) ||
        (exchange.Source == HttpApiSource.Emulator &&
            Uri.TryCreate(exchange.Url, UriKind.Absolute, out Uri? uri) && IsRobloxHost(uri.Host)) ||
        IsPreloadFromRoblox(exchange);

    /// <summary>
    /// A <c>ContentProvider:PreloadAsync</c> fetch from Roblox's own hosts, which the user asked
    /// to be treated like the Viewport's: no prompt, no Inspector entry and no console line,
    /// because a GUI preloading its images produces a stream of them and the script chose
    /// none of the addresses. Failures still reach the console. A preload anywhere else is
    /// prompted for and shown like any script request.
    /// </summary>
    private static bool IsPreloadFromRoblox(HttpExchange exchange) =>
        exchange.Source == HttpApiSource.ContentProvider &&
        Uri.TryCreate(exchange.Url, UriKind.Absolute, out Uri? uri) && IsRobloxHost(uri.Host);

    public void ClearHistory()
    {
        lock (_historyLock)
        {
            _history.Clear();
        }
    }

    public void Dispose()
    {
        _client.Dispose();
    }
}
