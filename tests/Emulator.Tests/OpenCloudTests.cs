using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Emulator.Core.Data;
using Emulator.Core.Http;
using Xunit;

namespace Emulator.Tests;

/// <summary>
/// The user's Open Cloud key: how it is stored, and where it goes.
/// </summary>
/// <remarks>
/// The server is one loopback listener under two names, so a redirect from 127.0.0.1 to
/// localhost crosses hosts. Nothing here reaches Roblox.
/// </remarks>
public sealed class OpenCloudTests : IDisposable
{
    private const string Key = "test-key-Zm9vYmFy";

    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "EmulatorOpenCloudTests", Guid.NewGuid().ToString("N"));

    private readonly EmulatorFixture _fixture = new();
    private readonly HttpListener _listener = new();
    private readonly ConcurrentQueue<string> _keysSeen = new();
    private readonly int _port;

    private int _status = 200;
    private string _body = """{"location":"https://example.test/file"}""";

    public OpenCloudTests()
    {
        Directory.CreateDirectory(_root);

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
    }

    private async Task ServeAsync()
    {
        try
        {
            while (true)
            {
                HttpListenerContext context = await _listener.GetContextAsync();
                _keysSeen.Enqueue(context.Request.Headers["x-api-key"] ?? "none");

                if (context.Request.Url!.AbsolutePath == "/away")
                {
                    context.Response.StatusCode = 302;
                    context.Response.AddHeader("Location", $"http://localhost:{_port}/asset");
                }
                else
                {
                    context.Response.StatusCode = _status;
                    context.Response.OutputStream.Write(Encoding.UTF8.GetBytes(_body));
                }

                context.Response.Close();
            }
        }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
        {
        }
    }

    private Task<OpenCloudAssets.LocateResult> Locate(string path = "/asset") =>
        new OpenCloudAssets(_fixture.Http, $"http://127.0.0.1:{_port}{path}?id={{0}}").LocateAsync(Key, 1818);

    // ------------------------------------------------------------- storage

    [Fact]
    public void TheKeyRoundTripsAndIsNotReadableOnDisk()
    {
        var store = new OpenCloudKeyStore(_root);
        Assert.False(store.HasKey);
        Assert.Null(store.Load());

        store.Save($"  {Key}\r\n");

        Assert.Equal(Key, new OpenCloudKeyStore(_root).Load());

        byte[] onDisk = File.ReadAllBytes(Assert.Single(Directory.GetFiles(_root)));
        Assert.True(onDisk.AsSpan().IndexOf(Encoding.UTF8.GetBytes(Key)) < 0);
        Assert.True(onDisk.AsSpan().IndexOf(Encoding.Unicode.GetBytes(Key)) < 0);
    }

    [Fact]
    public void RemovingTheKeyRemovesTheFile()
    {
        var store = new OpenCloudKeyStore(_root);
        store.Save(Key);
        store.Delete();

        Assert.False(store.HasKey);
        Assert.Empty(Directory.GetFiles(_root));
    }

    [Theory]
    [InlineData("   ")]
    [InlineData("two\nlines")]
    public void AKeyThatCouldNotBeSentIsRefused(string key)
    {
        var store = new OpenCloudKeyStore(_root);

        Assert.Throws<ArgumentException>(() => store.Save(key));
        Assert.False(store.HasKey);
    }

    // ------------------------------------------------------------- sending

    [Fact]
    public async Task TheKeyIsSentButNotRecordedOnTheExchange()
    {
        OpenCloudAssets.LocateResult result = await Locate();

        Assert.Equal("https://example.test/file", result.Location);
        Assert.Equal([Key], _keysSeen);

        HttpExchange exchange = Assert.Single(_fixture.Http.History);
        Assert.DoesNotContain(exchange.RequestHeaders, header => header.Value.Contains(Key));
        Assert.DoesNotContain(_fixture.Console.Drain(), entry => entry.Text.Contains(Key));
    }

    [Fact]
    public async Task TheKeyDoesNotFollowARedirectToAnotherHost()
    {
        await Locate("/away");

        Assert.Equal([Key, "none"], _keysSeen);
    }

    [Fact]
    public void AScriptsOwnApiKeyHeaderDoesNotFollowOneEither()
    {
        _fixture.Http.Send(
            HttpApiSource.Request, "GET", $"http://127.0.0.1:{_port}/away",
            new Dictionary<string, string> { ["X-API-Key"] = "script-key" }, null);

        Assert.Equal(["script-key", "none"], _keysSeen);
    }

    [Theory]
    [InlineData(401, "expired")]
    [InlineData(403, OpenCloudAssets.RequiredScope)]
    [InlineData(404, "not found")]
    public async Task ARefusalNamesItsReasonAndQuotesRoblox(int status, string reason)
    {
        _status = status;
        _body = """{"message":"their words"}""";

        OpenCloudAssets.LocateResult result = await Locate();

        Assert.False(result.Success);
        Assert.Contains(reason, result.Message);
        Assert.Contains("their words", result.Message);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("[]")]
    public async Task AnAnswerWithoutAnAddressIsNotASuccess(string body)
    {
        _body = body;

        Assert.False((await Locate()).Success);
    }

    public void Dispose()
    {
        _listener.Close();
        _fixture.Dispose();
        Directory.Delete(_root, recursive: true);
    }
}
