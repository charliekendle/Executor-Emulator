using System.Net;
using System.Text;
using Emulator.Core.Roblox;
using Xunit;

namespace Emulator.Tests;

/// <summary>That one place's details never end up under another place's id.</summary>
public sealed class PlaceLookupTests : IDisposable
{
    private readonly EmulatorFixture _fixture = new();
    private readonly HttpListener _listener = new();
    private readonly string _prefix;
    private readonly PlaceLookup _lookup;

    /// <summary>Runs just before the server answers the named request.</summary>
    private Action<string>? _beforeAnswer;

    public PlaceLookupTests()
    {
        int port;
        using (var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        _prefix = $"http://127.0.0.1:{port}/";
        _listener.Prefixes.Add(_prefix);
        _listener.Start();
        _ = Task.Run(ServeAsync);

        _fixture.Settings.AllowHttp = true;
        _fixture.Settings.PromptPerHost = false;
        _fixture.Settings.ApprovedHosts.Add("127.0.0.1");

        _lookup = new PlaceLookup(_fixture.Http, new PlaceLookup.Endpoints
        {
            Universe = _prefix + "universe/{0}",
            Games = _prefix + "games/{0}",
            Icon = _prefix + "icon/{0}",
        });
    }

    private async Task ServeAsync()
    {
        try
        {
            while (true)
            {
                HttpListenerContext context = await _listener.GetContextAsync();
                string[] path = context.Request.Url!.AbsolutePath.Trim('/').Split('/');
                _beforeAnswer?.Invoke(path[0]);

                // Universe ids are the place id plus 1000.
                string body = path[0] switch
                {
                    "universe" => $$"""{"universeId":{{long.Parse(path[1]) + 1000}}}""",
                    "games" => $$$"""{"data":[{"name":"Game {{{path[1]}}}","creator":{"id":7,"name":"Maker","type":"Group"}}]}""",
                    _ => """{"data":[]}""",
                };

                context.Response.OutputStream.Write(Encoding.UTF8.GetBytes(body));
                context.Response.Close();
            }
        }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
        {
        }
    }

    [Fact]
    public async Task ALookupFillsInTheIdentity()
    {
        var identity = new GameIdentity { PlaceId = 1 };

        PlaceLookup.LookupResult result = await _lookup.ResolveAsync(identity);

        Assert.True(result.Success, result.Message);
        Assert.Equal((1001, "Game 1001", "Maker", "Group"),
            (identity.GameId, identity.PlaceName, identity.CreatorName, identity.CreatorType));
    }

    [Theory]
    [InlineData("universe")]
    [InlineData("games")]
    public async Task AnAnswerForAPlaceThatHasBeenLeftIsDiscarded(string during)
    {
        var identity = new GameIdentity { PlaceId = 1 };
        _beforeAnswer = request =>
        {
            if (request == during)
                identity.PlaceId = 2;
        };

        PlaceLookup.LookupResult result = await _lookup.ResolveAsync(identity);

        Assert.False(result.Success);
        Assert.Equal((2, 0, "Place", false),
            (identity.PlaceId, identity.GameId, identity.PlaceName, identity.Resolved));
    }

    [Fact]
    public async Task ChangingPlaceForgetsTheLastOne()
    {
        var identity = new GameIdentity { PlaceId = 1 };
        await _lookup.ResolveAsync(identity);
        string jobId = identity.JobId;

        Assert.True(identity.ChangePlace(2));

        Assert.Equal((2, 0, "Place", "", 0, "User", "", false),
            (identity.PlaceId, identity.GameId, identity.PlaceName, identity.CreatorName,
                identity.CreatorId, identity.CreatorType, identity.IconUrl, identity.Resolved));
        Assert.NotEqual(jobId, identity.JobId);
    }

    [Fact]
    public void ReenteringTheSamePlaceKeepsItsDetails()
    {
        var identity = new GameIdentity { PlaceId = 1, GameId = 5, PlaceName = "Named" };

        Assert.False(identity.ChangePlace(1));
        Assert.Equal((5, "Named"), (identity.GameId, identity.PlaceName));
    }

    public void Dispose()
    {
        _listener.Close();
        _fixture.Dispose();
    }
}
