using System.Collections.Concurrent;
using System.Net;
using Emulator.Core.Http;
using Xunit;

namespace Emulator.Tests;

/// <summary>
/// That following a redirect asks the same questions as making a request.
/// </summary>
/// <remarks>
/// One loopback server under two names, 127.0.0.1 and localhost, which the block list
/// sees as two hosts.
/// </remarks>
public sealed class RedirectTests : IDisposable
{
    private readonly EmulatorFixture _fixture = new();
    private readonly HttpListener _listener = new();
    private readonly ConcurrentQueue<string> _requests = new();
    private readonly int _port;

    public RedirectTests()
    {
        using (var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            _port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        _listener.Prefixes.Add($"http://127.0.0.1:{_port}/");
        _listener.Prefixes.Add($"http://localhost:{_port}/");
        _listener.Start();
        _ = Task.Run(ServeAsync);

        _fixture.Settings.AllowHttp = true;
        _fixture.Settings.PromptPerHost = false;
        _fixture.Settings.FollowRedirects = true;
        _fixture.Settings.ApprovedHosts.Add("127.0.0.1");
    }

    private string Approved(string path) => $"http://127.0.0.1:{_port}{path}";

    private string Other(string path) => $"http://localhost:{_port}{path}";

    private async Task ServeAsync()
    {
        try
        {
            while (true)
            {
                HttpListenerContext context = await _listener.GetContextAsync();
                HttpListenerRequest request = context.Request;

                _requests.Enqueue(
                    $"{request.HttpMethod} {request.UserHostName.Split(':')[0]}{request.Url!.AbsolutePath}" +
                    $" auth={request.Headers["Authorization"] ?? "none"}");

                // /<status>?to=<address> redirects there.
                if (request.Url.AbsolutePath == "/loop")
                {
                    context.Response.StatusCode = 302;
                    context.Response.AddHeader("Location", "/loop");
                }
                else if (request.QueryString["to"] is { } target)
                {
                    context.Response.StatusCode = int.Parse(request.Url.AbsolutePath.Trim('/'));
                    context.Response.AddHeader("Location", target);
                }
                else
                {
                    context.Response.OutputStream.Write("secret"u8);
                }

                context.Response.Close();
            }
        }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
        {
        }
    }

    private HttpExchange Send(string url, string method = "GET", string? body = null, Dictionary<string, string>? headers = null) =>
        _fixture.Http.Send(HttpApiSource.Request, method, url, headers, body);

    [Fact]
    public void ARedirectToABlockedHostIsRefusedBeforeItIsContacted()
    {
        _fixture.Settings.BlockedHosts.Add("localhost");

        HttpExchange exchange = Send(Approved($"/302?to={Other("/secret")}"));

        Assert.Equal(HttpExchangeState.Denied, exchange.State);
        Assert.Contains("redirected", exchange.Error);
        Assert.Empty(exchange.ResponseBody ?? []);
        Assert.DoesNotContain(_requests, r => r.Contains("/secret"));
    }

    [Fact]
    public void AnAllowedRedirectIsFollowed()
    {
        _fixture.Settings.ApprovedHosts.Add("localhost");

        HttpExchange exchange = Send(Approved($"/302?to={Other("/page")}"));

        Assert.Equal("secret", System.Text.Encoding.UTF8.GetString(exchange.ResponseBody!));
        Assert.Equal(Other("/page"), exchange.FinalUrl);
    }

    [Theory]
    [InlineData(302, "GET")]
    [InlineData(303, "GET")]
    [InlineData(307, "POST")]
    [InlineData(308, "POST")]
    public void ARedirectedPostKeepsItsMethodOnlyWhenTheStatusSaysSo(int status, string expected)
    {
        Send(Approved($"/{status}?to=/page"), "POST", "{}");

        Assert.StartsWith($"{expected} 127.0.0.1/page", _requests.Last());
    }

    [Fact]
    public void CredentialsAreNotForwardedToAnotherHost()
    {
        _fixture.Settings.ApprovedHosts.Add("localhost");
        var headers = new Dictionary<string, string> { ["Authorization"] = "token" };

        Send(Approved($"/302?to={Other("/page")}"), headers: headers);
        Assert.Contains("auth=none", _requests.Last());

        Send(Approved("/302?to=/page"), headers: headers);
        Assert.Contains("auth=token", _requests.Last());
    }

    [Fact]
    public void ARedirectLoopEnds()
    {
        HttpExchange exchange = Send(Approved("/loop"));

        Assert.Equal(302, exchange.StatusCode);
        Assert.Equal(6, _requests.Count);
    }

    public void Dispose()
    {
        _listener.Close();
        _fixture.Dispose();
    }
}
