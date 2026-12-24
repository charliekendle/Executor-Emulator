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
/// Inspector sees every request by construction rather than by each API remembering to
/// report itself.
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
    private readonly HttpClient _redirectingClient;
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

    public event Action<HttpExchange>? ExchangeRecorded;

    public event Action<HttpExchange>? ExchangeCompleted;

    public HttpInterceptor(EmulatorSettings settings, ConsoleSink console)
    {
        _settings = settings;
        _console = console;

        _client = CreateClient(followRedirects: false);
        _redirectingClient = CreateClient(followRedirects: true);
    }

    private HttpClient CreateClient(bool followRedirects)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = followRedirects,
            MaxAutomaticRedirections = 5,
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

    public async Task<HttpExchange> SendAsync(
        HttpApiSource source,
        string method,
        string url,
        IDictionary<string, string>? headers,
        string? body,
        CancellationToken cancellationToken = default)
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

        if (!IsPermitted(exchange, uri, out string denyReason))
        {
            exchange.State = HttpExchangeState.Denied;
            exchange.Error = denyReason;
            _console.Security($"blocked {exchange.Method} {url} — {denyReason}");
            ExchangeCompleted?.Invoke(exchange);
            return exchange;
        }

        long startedAt = Stopwatch.GetTimestamp();

        try
        {
            using var request = new HttpRequestMessage(new HttpMethod(exchange.Method), uri);

            if (body is not null)
            {
                string contentType = exchange.RequestHeaders.TryGetValue("Content-Type", out string? ct)
                    ? ct
                    : "application/json";

                request.Content = new StringContent(body, Encoding.UTF8);
                request.Content.Headers.ContentType =
                    System.Net.Http.Headers.MediaTypeHeaderValue.Parse(contentType);
            }

            ApplyHeaders(request, exchange);

            HttpClient client = _settings.FollowRedirects ? _redirectingClient : _client;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(_settings.HttpTimeout);

            using HttpResponseMessage response = await client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);

            exchange.StatusCode = (int)response.StatusCode;
            exchange.StatusText = response.ReasonPhrase ?? response.StatusCode.ToString();
            exchange.FinalUrl = response.RequestMessage?.RequestUri?.ToString() ?? url;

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

        ExchangeCompleted?.Invoke(exchange);
        return exchange;
    }

    private void ApplyHeaders(HttpRequestMessage request, HttpExchange exchange)
    {
        bool sawUserAgent = false;

        foreach (KeyValuePair<string, string> header in exchange.RequestHeaders)
        {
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
            request.Headers.TryAddWithoutValidation("User-Agent", _settings.UserAgent);
            exchange.RequestHeaders["User-Agent"] = _settings.UserAgent;
        }
    }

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

    private bool IsPermitted(HttpExchange exchange, Uri uri, out string reason)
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

        Func<HttpApprovalRequest, bool>? handler = ApprovalHandler;
        if (handler is null)
        {
            // No UI attached to ask. Refusing is the safe default - a headless caller
            // that wants network access can turn PromptPerHost off explicitly.
            reason = $"'{host}' is not approved and there is no way to ask";
            return false;
        }

        bool approved = handler(new HttpApprovalRequest(exchange.Method, exchange.Url, host, exchange.Source));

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

    private void LogCompletion(HttpExchange exchange)
    {
        string note = exchange.Truncated ? " (truncated)" : "";
        string message =
            $"{exchange.Method} {exchange.Url} -> {exchange.StatusCode} {exchange.StatusText}, " +
            $"{exchange.ResponseBytes:N0} bytes in {exchange.Elapsed.TotalMilliseconds:F0} ms{note}";

        if (exchange.IsSuccessStatus)
            _console.Info(message);
        else
            _console.Warning(message);
    }

    private void Fail(HttpExchange exchange, string error)
    {
        exchange.State = HttpExchangeState.Failed;
        exchange.Error = error;
        _console.Error($"{exchange.Method} {exchange.Url} failed: {error}");
    }

    private void Record(HttpExchange exchange)
    {
        lock (_historyLock)
        {
            _history.Add(exchange);
        }

        ExchangeRecorded?.Invoke(exchange);
    }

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
        _redirectingClient.Dispose();
    }
}
