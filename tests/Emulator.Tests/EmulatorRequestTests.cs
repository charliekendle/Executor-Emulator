using Emulator.Core;
using Emulator.Core.Http;
using Xunit;

namespace Emulator.Tests;

/// <summary>
/// The emulator's own lookups go to Roblox without the per-host prompt; a script's do not.
/// </summary>
/// <remarks>
/// These assert on whether the approval handler was <em>asked</em>, not on what came back
/// from the network, because being asked is the behaviour. The hosts used are subdomains
/// that do not exist, so a permitted request fails at DNS instead of reaching Roblox —
/// the decision under test has already been made by then, and the tests read the same
/// offline.
/// <para>
/// The negative cases are the point of the whole file. <c>notroblox.com</c> and
/// <c>roblox.com.example.net</c> are what a substring check would wave through, and a
/// script that picks its own URL would then be choosing which host skips the prompt.
/// </para>
/// </remarks>
public sealed class EmulatorRequestTests : IDisposable
{
    private readonly EmulatorSettings _settings = new()
    {
        AllowHttp = true,
        PromptPerHost = true,
        HttpTimeout = TimeSpan.FromSeconds(5),
    };

    private readonly ConsoleSink _console = new();
    private readonly HttpInterceptor _http;

    private int _timesAsked;

    public EmulatorRequestTests()
    {
        _http = new HttpInterceptor(_settings, _console)
        {
            // Refuses everything it is asked about, so "was it asked" and "did it go" are
            // the same question and neither can pass by accident.
            ApprovalHandler = _ =>
            {
                _timesAsked++;
                return false;
            },
        };
    }

    private HttpExchange Send(HttpApiSource source, string url) =>
        _http.Send(source, "GET", url, null, null);

    [Theory]
    [InlineData("https://no-such-host.roblox.com/v1/x")]
    [InlineData("https://no-such-host.rbxcdn.com/image.png")]
    public void TheEmulatorsOwnLookupsToRobloxAreNotPromptedFor(string url)
    {
        HttpExchange exchange = Send(HttpApiSource.Emulator, url);

        Assert.Equal(0, _timesAsked);
        Assert.NotEqual(HttpExchangeState.Denied, exchange.State);
    }

    [Fact]
    public void TheBareDomainCountsAsRobloxToo()
    {
        Send(HttpApiSource.Emulator, "https://roblox.com/");

        Assert.Equal(0, _timesAsked);
    }

    [Theory]
    [InlineData("https://notroblox.com/x")]
    [InlineData("https://roblox.com.example.net/x")]
    [InlineData("https://myrbxcdn.com/x")]
    [InlineData("https://notscriptblox.com/x")]
    [InlineData("https://no-such-host.scriptblox.com/x")]
    public void AHostThatOnlyLooksPreApprovedIsStillPromptedFor(string url)
    {
        // A suffix check without the dot boundary passes the first of these; a substring
        // check passes the second. Both would let a chosen host skip the prompt.
        HttpExchange exchange = Send(HttpApiSource.Emulator, url);

        Assert.Equal(1, _timesAsked);
        Assert.Equal(HttpExchangeState.Denied, exchange.State);
    }

    [Theory]
    [InlineData(HttpApiSource.HttpGet)]
    [InlineData(HttpApiSource.Request)]
    [InlineData(HttpApiSource.HttpService)]
    public void AScriptReachingTheSameRobloxHostIsStillPromptedFor(HttpApiSource source)
    {
        // The pre-approval is about who asked, not where. Otherwise every script would
        // have a free route to Roblox's API by picking the host.
        HttpExchange exchange = Send(source, "https://no-such-host.roblox.com/v1/x");

        Assert.Equal(1, _timesAsked);
        Assert.Equal(HttpExchangeState.Denied, exchange.State);
    }

    [Fact]
    public void TheExecutorListIsNotPromptedForButAScriptOnItsHostIs()
    {
        // Port 1 refuses the connection, so the permitted request never reaches ScriptBlox.
        HttpExchange own = Send(HttpApiSource.Emulator, "https://scriptblox.com:1/x");

        Assert.Equal(0, _timesAsked);
        Assert.NotEqual(HttpExchangeState.Denied, own.State);

        HttpExchange script = Send(HttpApiSource.HttpGet, "https://scriptblox.com:1/x");

        Assert.Equal(1, _timesAsked);
        Assert.Equal(HttpExchangeState.Denied, script.State);
    }

    [Fact]
    public void TheMasterSwitchStillWins()
    {
        // Not asking is not the same as not checking: with HTTP off, nothing goes out, the
        // emulator's own requests included.
        _settings.AllowHttp = false;

        HttpExchange exchange = Send(HttpApiSource.Emulator, "https://no-such-host.roblox.com/v1/x");

        Assert.Equal(HttpExchangeState.Denied, exchange.State);
        Assert.Equal(0, _timesAsked);
    }

    [Fact]
    public void AFailedEmulatorRequestStillSaysSo()
    {
        // The completion line is suppressed; a failure is not. A lookup that did not work
        // is exactly when someone needs to know a request was made.
        Send(HttpApiSource.Emulator, "https://no-such-host.roblox.com/v1/x");

        Assert.Contains(
            _console.Drain(),
            entry => entry.Severity == ConsoleSeverity.Error && entry.Text.Contains("no-such-host.roblox.com"));
    }

    [Fact]
    public void AnEmulatorRequestIsStillRecordedForTheInspector()
    {
        // Quiet in the console, present in the history. Hiding the emulator's own traffic
        // from the inspector would make the inspector a lie.
        Send(HttpApiSource.Emulator, "https://no-such-host.roblox.com/v1/x");

        HttpExchange recorded = Assert.Single(_http.History);
        Assert.Equal(HttpApiSource.Emulator, recorded.Source);
        Assert.Equal("https://no-such-host.roblox.com/v1/x", recorded.Url);
    }

    [Theory]
    [InlineData(HttpApiSource.Emulator, 0)]
    [InlineData(HttpApiSource.HttpGet, 1)]
    public void OnlyTheEmulatorsOwnExecutorListRequestIsHidden(HttpApiSource source, int shown)
    {
        // Blocked, so nothing is sent; a denial raises both events and a console line.
        _settings.BlockedHosts.Add("scriptblox.com");
        int recorded = 0, completed = 0;
        _http.ExchangeRecorded += _ => recorded++;
        _http.ExchangeCompleted += _ => completed++;

        Send(source, ExecutorList.DefaultUrl);

        Assert.Equal((shown, shown, shown), (recorded, completed, _console.Drain().Count));
        Assert.Single(_http.History);
    }

    [Fact]
    public void AHostRefusedEarlierStaysRefusedForTheEmulatorToo()
    {
        _settings.BlockedHosts.Add("no-such-host.roblox.com");

        HttpExchange exchange = Send(HttpApiSource.Emulator, "https://no-such-host.roblox.com/v1/x");

        Assert.Equal(HttpExchangeState.Denied, exchange.State);
    }

    public void Dispose() => _http.Dispose();
}
