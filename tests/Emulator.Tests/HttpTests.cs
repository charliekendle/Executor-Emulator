using System.Net;
using System.Text;
using Emulator.Core.Http;
using Xunit;

namespace Emulator.Tests;

/// <summary>
/// HTTP interception, against a real local server.
/// </summary>
/// <remarks>
/// A loopback <see cref="HttpListener"/> rather than a mocked handler, so the full path
/// is exercised: real sockets, real status lines, real headers. Tests that assert on
/// status handling are only meaningful if something actually returned that status.
/// </remarks>
public sealed class HttpTests : IClassFixture<EmulatorFixture>, IDisposable
{
    private readonly EmulatorFixture _fixture;
    private readonly HttpListener _listener;
    private readonly string _prefix;
    private readonly CancellationTokenSource _shutdown = new();

    public HttpTests(EmulatorFixture fixture)
    {
        _fixture = fixture;

        int port = GetFreePort();
        _prefix = $"http://127.0.0.1:{port}/";

        _listener = new HttpListener();
        _listener.Prefixes.Add(_prefix);
        _listener.Start();

        _ = Task.Run(ServeAsync);

        // The tests drive the network deliberately, so approve it up front rather than
        // going through the interactive prompt.
        fixture.Settings.AllowHttp = true;
        fixture.Settings.PromptPerHost = false;
        fixture.Settings.ApprovedHosts.Add("127.0.0.1");
        fixture.Http.ClearHistory();
    }

    private static int GetFreePort()
    {
        using var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private async Task ServeAsync()
    {
        while (!_shutdown.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (HttpListenerException)
            {
                return; // listener stopped
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            try
            {
                Respond(context);
            }
            catch (HttpListenerException)
            {
                // Client went away mid-response; not a test failure.
            }
        }
    }

    private static void Respond(HttpListenerContext context)
    {
        HttpListenerRequest request = context.Request;
        HttpListenerResponse response = context.Response;

        string path = request.Url?.AbsolutePath ?? "/";
        byte[] body;

        switch (path)
        {
            case "/script.lua":
                response.StatusCode = 200;
                response.ContentType = "text/plain";
                body = "print('downloaded script ran')"u8.ToArray();
                break;

            case "/forbidden":
                response.StatusCode = 403;
                body = "<html>Forbidden</html>"u8.ToArray();
                break;

            case "/missing":
                response.StatusCode = 404;
                body = "not found"u8.ToArray();
                break;

            case "/echo":
            {
                response.StatusCode = 200;
                response.ContentType = "application/json";

                using var reader = new StreamReader(request.InputStream, Encoding.UTF8);
                string received = reader.ReadToEnd();

                string headerEcho = request.Headers["X-Test-Header"] ?? "";
                body = Encoding.UTF8.GetBytes(
                    $$"""{"method":"{{request.HttpMethod}}","body":{{System.Text.Json.JsonSerializer.Serialize(received)}},"header":"{{headerEcho}}"}""");
                break;
            }

            case "/headers":
                response.StatusCode = 200;
                response.AddHeader("X-Custom-Response", "present");
                body = "ok"u8.ToArray();
                break;

            // Reports what the server was actually told about the client, which is the
            // only side of the User-Agent that matters: a script delivery service reads
            // this, not the exchange the Inspector recorded.
            case "/identity":
            {
                response.StatusCode = 200;

                string Match(string suffix) => request.Headers.AllKeys
                    .FirstOrDefault(key => key is not null && key.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                    is { } found
                        ? $"{found}={request.Headers[found]}"
                        : $"no {suffix}";

                body = Encoding.UTF8.GetBytes(string.Join(
                    "|",
                    $"ua={request.Headers["User-Agent"]}",
                    Match("-Fingerprint"),
                    Match("-User-Identifier")));
                break;
            }

            case "/redirect":
                response.StatusCode = 302;
                response.AddHeader("Location", "/script.lua");
                body = [];
                break;

            case "/page":
                // Longer than the environment log keeps a value whole, shorter than the
                // longest string it lists as decoded.
                response.StatusCode = 200;
                body = Encoding.UTF8.GetBytes(PageBody);
                break;

            case "/large":
                response.StatusCode = 200;
                body = Encoding.UTF8.GetBytes(new string('x', 200_000));
                break;

            case "/binary":
                response.StatusCode = 200;
                response.ContentType = "application/octet-stream";
                body = [0, 1, 2, 0, 255, 128];
                break;

            default:
                response.StatusCode = 200;
                body = "default"u8.ToArray();
                break;
        }

        response.ContentLength64 = body.Length;
        response.OutputStream.Write(body);
        response.OutputStream.Close();
    }

    private string Url(string path) => _prefix.TrimEnd('/') + path;

    // ----------------------------------------------------------- HttpGet

    [Fact]
    public void HttpGetIsReachableUnderEveryCommonSpelling()
    {
        Assert.Equal("ok", _fixture.Single($$"""
            local url = "{{Url("/script.lua")}}"
            local expected = "print('downloaded script ran')"
            assert(game:HttpGet(url) == expected, "game:HttpGet")
            assert(game:HttpGetAsync(url) == expected, "game:HttpGetAsync")
            assert(HttpGet(url) == expected, "HttpGet")
            assert(game:GetService("HttpService"):GetAsync(url) == expected, "HttpService:GetAsync")
            print("ok")
            """));
    }

    [Fact]
    public void HttpGetSurfacesErrorStatusesInsteadOfReturningTheErrorPage()
    {
        // The point of the rule: a 403 must not come back looking like script source.
        string error = _fixture.Error($"game:HttpGet('{Url("/forbidden")}')");

        Assert.Contains("403", error);
        Assert.DoesNotContain("<html>", error);
    }

    [Fact]
    public void A404IsRecordedWithItsBodyForInspection()
    {
        _fixture.Run($"pcall(function() game:HttpGet('{Url("/missing")}') end)");

        HttpExchange exchange = _fixture.Http.History.Last(e => e.Url.EndsWith("/missing"));

        Assert.Equal(404, exchange.StatusCode);
        Assert.Equal("not found", exchange.BodyAsText());
        Assert.Equal(HttpExchangeState.Completed, exchange.State);
    }

    // ----------------------------------------------------------- request

    [Fact]
    public void RequestReturnsTheResponseTable()
    {
        Assert.Equal("true 200 OK", _fixture.Single($$"""
            local r = request({ Url = "{{Url("/script.lua")}}", Method = "GET" })
            print(r.Success, r.StatusCode, r.StatusMessage)
            """));
    }

    [Fact]
    public void RequestSendsMethodBodyAndHeaders()
    {
        Assert.Equal("POST payload sent-value", _fixture.Single($$"""
            local http = game:GetService("HttpService")
            local r = request({
                Url = "{{Url("/echo")}}",
                Method = "POST",
                Headers = { ["X-Test-Header"] = "sent-value", ["Content-Type"] = "text/plain" },
                Body = "payload",
            })
            local decoded = http:JSONDecode(r.Body)
            print(decoded.method, decoded.body, decoded.header)
            """));
    }

    [Fact]
    public void RequestAcceptsLowercaseFieldNames()
    {
        // Published scripts use both spellings; both must work.
        Assert.Equal("200", _fixture.Single($$"""
            print(request({ url = "{{Url("/script.lua")}}", method = "GET" }).StatusCode)
            """));
    }

    [Fact]
    public void RequestExposesResponseHeaders()
    {
        Assert.Equal("present", _fixture.Single($$"""
            local r = request({ Url = "{{Url("/headers")}}" })
            print(r.Headers["X-Custom-Response"])
            """));
    }

    [Fact]
    public void TheEngineAndTheExecutorIdentifyThemselvesSeparately()
    {
        // Luarmor's CDN serves a "your executor is not supported" stub to any User-Agent
        // but the real client's, so game:HttpGet has to be the client and request has to
        // be the executor. One string for both is what broke every loader built on it.
        string name = _fixture.Settings.ExecutorName;
        string version = _fixture.Settings.ExecutorVersion;
        string url = Url("/identity");

        Assert.Equal($"ua=Roblox/WinInet|no -Fingerprint|no -User-Identifier",
            _fixture.Single($"print(game:HttpGet('{url}'))"));

        Assert.Equal(
            $"ua={name}/{version}|{name}-Fingerprint={_fixture.Settings.Hwid}|" +
            $"{name}-User-Identifier={_fixture.Settings.UserIdentifier}",
            _fixture.Single($"print(request({{ Url = '{url}' }}).Body)"));

        // A header the script set itself wins, as on a real executor.
        Assert.Equal(
            $"ua=mine|{name}-Fingerprint=spoofed|{name}-User-Identifier={_fixture.Settings.UserIdentifier}",
            _fixture.Single($$"""
                print(request({
                    Url = '{{url}}',
                    Headers = { ["User-Agent"] = "mine", ["{{name}}-Fingerprint"] = "spoofed" },
                }).Body)
                """));
    }

    [Fact]
    public void RequestReportsAnErrorStatusWithoutRaising()
    {
        // request() is routinely called without pcall, so it must not throw on a 403.
        Assert.Equal("false 403", _fixture.Single($$"""
            local r = request({ Url = "{{Url("/forbidden")}}" })
            print(r.Success, r.StatusCode)
            """));
    }

    [Fact]
    public void SynAndHttpNamespacesShareTheImplementation()
    {
        Assert.Equal("200 200 200", _fixture.Single($$"""
            local url = "{{Url("/script.lua")}}"
            print(syn.request({ Url = url }).StatusCode,
                  http.request({ Url = url }).StatusCode,
                  http_request({ Url = url }).StatusCode)
            """));
    }

    // ------------------------------------------------------- permissions

    [Fact]
    public void RequestsAreRefusedWhenHttpIsDisabled()
    {
        _fixture.Settings.AllowHttp = false;

        try
        {
            string error = _fixture.Error($"game:HttpGet('{Url("/script.lua")}')");

            Assert.Contains("blocked", error);
            Assert.Contains("disabled", error);
        }
        finally
        {
            _fixture.Settings.AllowHttp = true;
        }
    }

    [Fact]
    public void UnapprovedHostsAreRefusedWhenThereIsNoWayToAsk()
    {
        _fixture.Settings.PromptPerHost = true;
        _fixture.Http.ApprovalHandler = null;

        try
        {
            Assert.Contains("not approved", _fixture.Error("game:HttpGet('http://example.invalid/x')"));
        }
        finally
        {
            _fixture.Settings.PromptPerHost = false;
        }
    }

    [Fact]
    public void ADeclinedHostIsRememberedAndNotAskedTwice()
    {
        _fixture.Settings.PromptPerHost = true;

        int prompts = 0;
        _fixture.Http.ApprovalHandler = _ =>
        {
            prompts++;
            return false;
        };

        try
        {
            _fixture.Run("pcall(function() game:HttpGet('http://declined.invalid/a') end)");
            _fixture.Run("pcall(function() game:HttpGet('http://declined.invalid/b') end)");

            Assert.Equal(1, prompts);
        }
        finally
        {
            _fixture.Settings.PromptPerHost = false;
            _fixture.Http.ApprovalHandler = null;
            _fixture.Settings.BlockedHosts.Clear();
        }
    }

    [Fact]
    public void ApprovingAHostCoversLaterRequestsToIt()
    {
        _fixture.Settings.PromptPerHost = true;
        _fixture.Settings.ApprovedHosts.Remove("127.0.0.1");

        int prompts = 0;
        _fixture.Http.ApprovalHandler = _ =>
        {
            prompts++;
            return true;
        };

        try
        {
            _fixture.Run($"game:HttpGet('{Url("/script.lua")}')");
            _fixture.Run($"game:HttpGet('{Url("/headers")}')");

            Assert.Equal(1, prompts);
        }
        finally
        {
            _fixture.Settings.PromptPerHost = false;
            _fixture.Http.ApprovalHandler = null;
            _fixture.Settings.ApprovedHosts.Add("127.0.0.1");
        }
    }

    // ------------------------------------------------------------ limits

    [Fact]
    public void OversizedResponsesAreTruncatedAndFlagged()
    {
        _fixture.Settings.MaxResponseBytes = 1000;

        try
        {
            _fixture.Run($"pcall(function() return game:HttpGet('{Url("/large")}') end)");

            HttpExchange exchange = _fixture.Http.History.Last(e => e.Url.EndsWith("/large"));

            Assert.True(exchange.Truncated);
            Assert.Equal(1000, exchange.ResponseBytes);
        }
        finally
        {
            _fixture.Settings.MaxResponseBytes = 16 * 1024 * 1024;
        }
    }

    [Fact]
    public void TransportFailuresAreReportedNotSwallowed()
    {
        _fixture.Settings.ApprovedHosts.Add("no-such-host.invalid");

        string error = _fixture.Error("game:HttpGet('http://no-such-host.invalid/thing')");

        Assert.Contains("failed", error);
    }

    [Fact]
    public void RedirectsAreVisibleRatherThanFollowedByDefault()
    {
        _fixture.Run($"pcall(function() game:HttpGet('{Url("/redirect")}') end)");

        HttpExchange exchange = _fixture.Http.History.Last(e => e.Url.EndsWith("/redirect"));

        Assert.Equal(302, exchange.StatusCode);
        Assert.Equal("/script.lua", exchange.ResponseHeaders["Location"]);
    }

    [Fact]
    public void BinaryResponsesArePreservedAndNotRenderedAsText()
    {
        _fixture.Run($"pcall(function() return game:HttpGet('{Url("/binary")}') end)");

        HttpExchange exchange = _fixture.Http.History.Last(e => e.Url.EndsWith("/binary"));

        Assert.Equal<byte[]>([0, 1, 2, 0, 255, 128], exchange.ResponseBody);
        Assert.Contains("binary content", exchange.BodyAsText());
    }

    // --------------------------------------------------------- inspection

    [Fact]
    public void EveryRequestIsRecorded()
    {
        _fixture.Http.ClearHistory();

        _fixture.Run($$"""
            game:HttpGet('{{Url("/script.lua")}}')
            request({ Url = '{{Url("/echo")}}', Method = 'POST', Body = 'x' })
            """);

        Assert.Equal(2, _fixture.Http.History.Count);
        Assert.Contains(_fixture.Http.History, e => e.Source == HttpApiSource.HttpGet);
        Assert.Contains(_fixture.Http.History, e => e.Source == HttpApiSource.Request && e.Method == "POST");
    }

    [Fact]
    public void RecordedExchangesCarryWhatTheInspectorShows()
    {
        _fixture.Http.ClearHistory();
        _fixture.Run($"game:HttpGet('{Url("/script.lua")}')");

        HttpExchange exchange = _fixture.Http.History.Single();

        Assert.Equal("GET", exchange.Method);
        Assert.Equal(200, exchange.StatusCode);
        Assert.Equal("print('downloaded script ran')", exchange.BodyAsText());
        Assert.True(exchange.Elapsed > TimeSpan.Zero);
        Assert.Contains("User-Agent", exchange.RequestHeaders.Keys);
    }

    [Fact]
    public void DownloadedSourceIsNotExecutedAutomatically()
    {
        // Fetching a script must have no side effect beyond returning its text.
        IReadOnlyList<string> output = _fixture.Output($"""
            local src = game:HttpGet('{Url("/script.lua")}')
            print("fetched " .. #src .. " bytes")
            """);

        Assert.Single(output);
        Assert.StartsWith("fetched", output[0]);
        Assert.DoesNotContain(output, line => line.Contains("downloaded script ran"));
    }

    /// <summary>
    /// The environment log's HTTP lines say how each request ended, taken from the
    /// Inspector's own record: the status, the size, a redirect, a block.
    /// </summary>
    /// <remarks>
    /// Against the real server, because a status read from anywhere but a response would
    /// prove nothing. The request settles on a pool thread while the VM thread waits, so
    /// this also covers the log being written from off the VM thread.
    /// </remarks>
    [Fact]
    public async Task TheEnvironmentLogSaysHowEachRequestEnded()
    {
        _fixture.Settings.BlockedHosts.Add("blocked.invalid");
        bool followed = _fixture.Settings.FollowRedirects;
        _fixture.Settings.FollowRedirects = true;
        Emulator.Core.Logging.EnvironmentLog log = _fixture.Host.Log!;
        log.Clear();
        await _fixture.Host.SetEnvironmentLogging(true);

        try
        {
            Emulator.Core.ScriptRunCompleted done = await _fixture.Host.ExecuteAsync($$"""
                game:HttpGet("{{Url("/script.lua")}}")
                request({ Url = "{{Url("/forbidden")}}", Method = "GET" })
                game:HttpGet("{{Url("/redirect")}}")
                pcall(function() game:HttpGet("http://blocked.invalid/x") end)
                """, "Test");
            Assert.Equal("Completed", $"{done.Result.Outcome} {done.Result.Error}".TrimEnd());
        }
        finally
        {
            await _fixture.Host.SetEnvironmentLogging(false);
            _fixture.Settings.BlockedHosts.Remove("blocked.invalid");
            _fixture.Settings.FollowRedirects = followed;
        }

        var events = new List<Emulator.Core.Logging.EnvEvent>();
        for (var batch = log.Drain(); batch.Count > 0; batch = log.Drain())
            events.AddRange(batch);

        string[] lines = [.. Emulator.Core.Logging.EnvironmentLines.Build(events)
            .Where(l => l.Kind == Emulator.Core.Logging.EnvLineKind.Http)
            .Select(l => l.Text)];

        Assert.Equal(
        [
            $"HTTP GET \"{Url("/script.lua")}\" via game:HttpGet -> 200 OK, 30 bytes",
            $"HTTP GET \"{Url("/forbidden")}\" via request -> 403 Forbidden, 22 bytes",
            $"HTTP GET \"{Url("/redirect")}\" via game:HttpGet -> 200 OK, 30 bytes (redirected to \"{Url("/script.lua")}\")",
        ], lines[..3]);
        Assert.StartsWith("HTTP GET \"http://blocked.invalid/x\" via game:HttpGet -> blocked: ", lines[3]);
        Assert.Equal(4, lines.Length);

        string json = Emulator.Core.Logging.EnvironmentLines.WriteJsonLines(events);
        Assert.Contains("\"status\":403", json);
        Assert.Contains("\"state\":\"Denied\"", json);
    }

    private static readonly string PageBody =
        string.Concat(Enumerable.Range(1, 40).Select(i => $"line {i} of a page the script downloaded\n"));

    /// <summary>
    /// A downloaded body is the emulator's string, not one the script decoded, so it is not
    /// listed as a STRING line - even though it is too long for the log to keep the call's
    /// result whole, which is what the user's run showed.
    /// </summary>
    [Fact]
    public async Task ADownloadedBodyIsNotListedAsADecodedString()
    {
        Emulator.Core.Logging.EnvironmentLog log = _fixture.Host.Log!;
        log.Clear();
        log.RecordDecodedStrings = true;
        await _fixture.Host.SetEnvironmentLogging(true);

        try
        {
            Emulator.Core.ScriptRunCompleted done = await _fixture.Host.ExecuteAsync(
                $"getgenv().Page = game:HttpGet('{Url("/page")}')", "Test");
            Assert.Equal("Completed", $"{done.Result.Outcome} {done.Result.Error}".TrimEnd());
        }
        finally
        {
            await _fixture.Host.SetEnvironmentLogging(false);
        }

        var events = new List<Emulator.Core.Logging.EnvEvent>();
        for (var batch = log.Drain(); batch.Count > 0; batch = log.Drain())
            events.AddRange(batch);

        Assert.Contains(events, e => e.Kind == Emulator.Core.Logging.EnvEventKind.Return
            && e.Args is [Emulator.Core.Logging.EnvValue.Str { Truncated: > 0 }]);
        Assert.DoesNotContain(
            Emulator.Core.Logging.EnvironmentLines.Build(events),
            l => l.Kind == Emulator.Core.Logging.EnvLineKind.String && l.Text.Contains("line 1 of a page", StringComparison.Ordinal));
    }

    public void Dispose()
    {
        _shutdown.Cancel();

        try
        {
            _listener.Stop();
            _listener.Close();
        }
        catch (ObjectDisposedException)
        {
        }

        _shutdown.Dispose();
    }
}
