using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Emulator.Core.Http;
using Emulator.Core.Roblox;
using Xunit;

namespace Emulator.Tests;

/// <summary>
/// Where the Viewport's images come from, and what a script that chooses them cannot reach.
/// Against a loopback server: nothing here asks Roblox.
/// </summary>
public sealed class ImageAssetsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "EmulatorImageTests", Guid.NewGuid().ToString("N"));
    private readonly EmulatorFixture _fixture = new();
    private readonly HttpListener _listener = new();
    private readonly ConcurrentQueue<(string Path, string? Key)> _seen = new();
    private readonly string _server;
    private readonly ImageAssets.Options _options;

    private string? _key;
    private byte[] _original = Png(64, 32);
    private int _pending;

    public ImageAssetsTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "content", "textures"));
        File.WriteAllBytes(Path.Combine(_root, "content", "textures", "a.png"), Png(8, 9));
        File.WriteAllBytes(Path.Combine(_root, "secret.png"), Png(1, 1));

        using (var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            _server = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}";
        }

        _listener.Prefixes.Add(_server + "/");
        _listener.Start();
        _ = Task.Run(ServeAsync);

        _fixture.Settings.AllowHttp = true;
        _fixture.Settings.PromptPerHost = false;

        _options = new ImageAssets.Options
        {
            Thumbnails = _server + "/batch",
            OpenCloud = _server + "/locate/{0}",
            ContentFolders = [Path.Combine(_root, "content")],
            MayDownload = address => address.AbsoluteUri.StartsWith(_server, StringComparison.Ordinal),
            BatchDelay = TimeSpan.FromMilliseconds(30),
            PendingDelay = TimeSpan.FromMilliseconds(10),
        };
    }

    private static byte[] Png(int width, int height)
    {
        byte[] file = [0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10, 0, 0, 0, 13, .. "IHDR"u8, .. new byte[8]];
        BinaryPrimitives.WriteInt32BigEndian(file.AsSpan(16), width);
        BinaryPrimitives.WriteInt32BigEndian(file.AsSpan(20), height);
        return file;
    }

    private async Task ServeAsync()
    {
        try
        {
            while (true)
            {
                HttpListenerContext context = await _listener.GetContextAsync();
                string path = context.Request.Url!.AbsolutePath;
                _seen.Enqueue((path, context.Request.Headers["x-api-key"]));

                byte[] answer = path switch
                {
                    "/batch" => Batch(context.Request),
                    "/locate/66" => """{"location":"https://example.test/file"}"""u8.ToArray(),
                    "/original" => _original,
                    "/thumbnail" => Png(420, 210),
                    _ => Encoding.UTF8.GetBytes($$"""{"location":"{{_server}}/original"}"""),
                };

                context.Response.OutputStream.Write(answer);
                context.Response.Close();
            }
        }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
        {
        }
    }

    private byte[] Batch(HttpListenerRequest request)
    {
        using JsonDocument asked = JsonDocument.Parse(request.InputStream);

        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            data = asked.RootElement.EnumerateArray().Reverse().Select(entry => new
            {
                requestId = entry.GetProperty("requestId").GetString(),
                state = entry.GetProperty("targetId").GetInt64() switch
                {
                    13 => "Blocked",
                    14 when Interlocked.Decrement(ref _pending) >= 0 => "Pending",
                    _ => "Completed",
                },
                imageUrl = _server + "/thumbnail",
            }).ToArray(),
        });
    }

    private ImageAssets Assets(ImageAssets.Options? options = null) => new(_fixture.Http, () => _key, options ?? _options);

    private static ImageAsset Load(ImageAssets assets, string uri)
    {
        Assert.True(
            SpinWait.SpinUntil(() => assets.Get(uri).State != ImageAssetState.Loading, TimeSpan.FromSeconds(10)),
            $"{uri} never finished loading");
        return assets.Get(uri);
    }

    [Fact]
    public void ALocalImageIsReadFromTheContentFolderAndNothingOutsideItIs()
    {
        ImageAssets assets = Assets();
        ImageAsset found = Load(assets, "rbxasset://textures/a.png");
        Assert.Equal((ImageAssetState.Ready, 8, 9), (found.State, found.Width, found.Height));

        foreach (string outside in (string[])["../secret.png", @"..\secret.png", "textures/../../secret.png",
            Path.Combine(_root, "secret.png"), @"\\127.0.0.1\share\a.png", "textures/a.png:stream"])
        {
            ImageAsset refused = Load(assets, "rbxasset://" + outside);
            Assert.True(refused.State == ImageAssetState.Failed, outside);
        }

        Assert.Contains("inside Roblox's content folder", Load(assets, "rbxasset://../secret.png").Reason);
        Assert.Contains("no such file", Load(assets, "rbxasset://textures/b.png").Reason);
        Assert.Empty(_seen);
    }

    /// <summary>
    /// getcustomasset hands back an address the image loader answers from a copy taken then,
    /// without writing to Roblox or reading anything else under that name; and
    /// GetUserThumbnailAsync's address is the one a Studio playtest returned.
    /// </summary>
    [Fact]
    public async Task ACustomAssetIsDrawnFromItsCopyAndAThumbnailAddressIsRoblox()
    {
        ImageAssets assets = Assets();
        await _fixture.Host.InvokeAsync(env => env.Roblox.Images = assets);
        string file = Path.Combine(_fixture.Workspace.RootPath, "pic.png");

        File.WriteAllBytes(file, Png(2, 3));
        string first = _fixture.Single("print(getcustomasset('pic.png'))");
        File.WriteAllBytes(file, Png(5, 4));
        string second = _fixture.Single("print(getcustomasset('pic.png'))");

        Assert.Equal(("rbxasset://customassets/1/pic.png", "rbxasset://customassets/2/pic.png"), (first, second));
        Assert.Equal((2, 3), (Load(assets, first).Width, Load(assets, first).Height));
        Assert.Equal((5, 4), (Load(assets, second).Width, Load(assets, second).Height));
        Assert.Contains("getcustomasset", Load(assets, "rbxasset://customassets/9/pic.png").Reason);
        Assert.Contains("does not exist in the workspace", _fixture.Error("getcustomasset('missing.png')"));

        Assert.Equal(
            "rbxthumb://type=AvatarHeadShot&id=1&w=150&h=150 true | rbxthumb://type=Avatar&id=-5&w=48&h=48",
            _fixture.Single("""
                local players = game:GetService("Players")
                local id, ready = players:GetUserThumbnailAsync(1, Enum.ThumbnailType.HeadShot, Enum.ThumbnailSize.Size150x150)
                print(id .. " " .. tostring(ready) .. " | " .. players:GetUserThumbnailAsync(-5, "AvatarThumbnail", "Size48x48"))
                """));
        Assert.Contains("Argument 3 missing or nil", _fixture.Error("game:GetService('Players'):GetUserThumbnailAsync(1, Enum.ThumbnailType.HeadShot)"));
    }

    [Fact]
    public void WithoutAKeyIdsAreAskedAboutTogetherAndComeAsThumbnails()
    {
        _pending = 2;
        ImageAssets assets = Assets();
        string[] uris = ["rbxassetid://11", "http://www.roblox.com/asset/?id=12", "rbxassetid://13",
            "rbxthumb://type=AvatarHeadShot&id=1&w=150&h=150"];

        foreach (string uri in uris)
            assets.Get(uri);

        ImageAsset[] loaded = [.. uris.Select(uri => Load(assets, uri))];

        Assert.Single(_seen, request => request.Path == "/batch");
        Assert.All(_seen, request => Assert.Null(request.Key));
        Assert.Equal((420, 210, true), (loaded[0].Width, loaded[0].Height, loaded[0].IsThumbnail));
        Assert.True(loaded[1].IsThumbnail);
        Assert.Contains("moderation", loaded[2].Reason);

        // rbxthumb:// asked for the thumbnail, so nothing is missing from it.
        Assert.Equal((ImageAssetState.Ready, false), (loaded[3].State, loaded[3].IsThumbnail));

        Assert.Equal(ImageAssetState.Ready, Load(assets, "rbxassetid://14").State);
        Assert.True(_pending < 0, "a pending thumbnail was not asked for again");
    }

    [Fact]
    public void SavingAKeyReplacesTheThumbnailsAndTheKeyGoesToTheApiOnly()
    {
        ImageAssets assets = Assets();
        Assert.True(Load(assets, "rbxassetid://11").IsThumbnail);

        _key = "test-key";
        assets.KeyChanged();
        ImageAsset original = Load(assets, "rbxassetid://11");

        Assert.Equal((64, 32, false), (original.Width, original.Height, original.IsThumbnail));
        Assert.Equal([("/locate/11", "test-key"), ("/original", null)], _seen.TakeLast(2));

        // A Decal's id answers with a model file, and 66 with an address that is not Roblox's.
        _original = "<roblox!"u8.ToArray();

        foreach ((string uri, string reason) in new[] { ("rbxassetid://12", "not a PNG"), ("rbxassetid://66", "not one of its own") })
        {
            ImageAsset fallback = Load(assets, uri);
            Assert.True(fallback.IsThumbnail);
            Assert.Contains(reason, fallback.Reason);
        }
    }

    [Fact]
    public void WhatAScriptWritesIsNeverRequestedAsItIs()
    {
        ImageAssets assets = Assets();

        foreach (string uri in (string[])[_server + "/original", "https://example.test/asset/?id=5",
            "rbxassetid://5/../6", "rbxassetid://-5", "rbxassetid://99999999999999999999", "file:///C:/Windows/a.png",
            "rbxthumb://type=../x&id=1&w=150&h=150", "nonsense"])
        {
            Assert.True(Load(assets, uri).State == ImageAssetState.Failed, uri);
        }

        Assert.Empty(_seen);

        // The defaults, rather than this class's loopback stand-in.
        var defaults = new ImageAssets.Options();
        Assert.True(defaults.MayDownload(new Uri("https://tr.rbxcdn.com/x")));
        Assert.False(defaults.MayDownload(new Uri("http://tr.rbxcdn.com/x")));
        Assert.False(defaults.MayDownload(new Uri("https://rbxcdn.com.example.net/x")));
    }

    [Fact]
    public void ARunHasALimitAndHttpBeingOffIsSaidAndRetried()
    {
        _fixture.Settings.AllowHttp = false;
        ImageAssets assets = Assets(_options with { MaxPerRun = 2 });

        Assert.Contains("HTTP is off", Load(assets, "rbxassetid://11").Reason);
        Assert.Contains("HTTP is off", Load(assets, "rbxassetid://12").Reason);
        Assert.Contains("limit", Load(assets, "rbxassetid://15").Reason);
        Assert.Empty(_fixture.Http.History);

        _fixture.Settings.AllowHttp = true;
        assets.BeginRun();
        Assert.Equal(ImageAssetState.Ready, Load(assets, "rbxassetid://11").State);

        var box = new GuiBox(0, 0, 10, 10);
        GuiItem Item(string uri) => new("", "ImageLabel", box, System.Numerics.Matrix3x2.Identity, box, 1)
        {
            Picture = new GuiPicture(uri, default, 1),
        };

        Load(assets, "nonsense");
        IReadOnlyList<string> gaps = assets.Describe(
            new GuiScene(10, 10, [Item("rbxassetid://11"), Item("rbxassetid://11"), Item("nonsense")], []));
        Assert.Equal(2, gaps.Count);
        Assert.StartsWith("1 image (not a Roblox", gaps[0]);
        Assert.StartsWith("1 image in full, only as Roblox's thumbnail", gaps[1]);
    }

    [Fact]
    public void AnImageTooLargeToDecodeIsRefusedFromItsHeader()
    {
        File.WriteAllBytes(Path.Combine(_root, "content", "bomb.png"), Png(50_000, 50_000));
        Assert.Contains("50,000", Load(Assets(), "rbxasset://bomb.png").Reason);

        byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0, 4, 1, 2, 0xFF, 0xFF, 0xC2, 0, 17, 8, 0, 30, 0, 40, 3];
        Assert.Equal((40, 30), ImageHeader.Read(jpeg));
        Assert.Equal((5, 6), ImageHeader.Read([.. "GIF89a"u8, 5, 0, 6, 0]));
        Assert.Equal((7, 8), ImageHeader.Read(
            [.. "BM"u8, .. new byte[12], 40, 0, 0, 0, 7, 0, 0, 0, 0xF8, 0xFF, 0xFF, 0xFF]));

        // Cut short at every length: a wrong answer is allowed, reading past the end is not.
        for (int length = 0; length < jpeg.Length; length++)
            ImageHeader.Read(jpeg.AsSpan(0, length));
    }

    /// <summary>
    /// ContentProvider:PreloadAsync through the Viewport's loader, against the shapes measured
    /// in Studio: the callback once per occurrence, only the properties the engine reads, the
    /// status left behind, and the changed signal passing new then old.
    /// </summary>
    [Fact]
    public async Task PreloadAsyncReportsEachAssetAsTheScriptAndNeverWithTheKey()
    {
        // Saved, so that leaving it out is a decision and not an accident.
        _key = "test-key";
        ImageAssets assets = Assets();
        await _fixture.Host.InvokeAsync(env => env.Roblox.Images = assets);

        IReadOnlyList<string> lines = _fixture.Output("""
            local cp = game:GetService("ContentProvider")
            local f = Instance.new("Frame")
            local a = Instance.new("ImageLabel") a.Image = "rbxassetid://11" a.Parent = f
            local b = Instance.new("ImageButton") b.Image = "rbxassetid://11" b.HoverImage = "rbxassetid://20" b.Parent = f
            local s = Instance.new("Sound") s.SoundId = "rbxassetid://30" s.Parent = f
            Instance.new("ImageLabel").Parent = f

            local changes = {}
            cp:GetAssetFetchStatusChangedSignal("rbxassetid://13"):Connect(function(new, old)
                table.insert(changes, new.Name .. "<" .. old.Name)
            end)
            print(cp:GetAssetFetchStatus("rbxassetid://13").Name, cp:GetAssetFetchStatus("notaurl").Name)

            local got = {}
            local returned = table.pack(cp:PreloadAsync({ f, "rbxassetid://13", "rbxasset://textures/a.png", "notaurl" },
                function(id, status) table.insert(got, id .. "=" .. status.Name) end))
            table.sort(got)
            print(returned.n, table.concat(got, " "))
            print(cp:GetAssetFetchStatus("rbxassetid://13").Name, cp:GetAssetFetchStatus("rbxassetid://11").Name,
                cp.RequestQueueSize, table.concat(changes, " "))

            -- An error in the callback is reported and does not stop the call.
            cp:PreloadAsync({ "rbxassetid://11" }, function() error("boom") end)
            print("after")
            """);

        Assert.Equal(
        [
            "None Failure",
            "0 notaurl=Failure rbxasset://textures/a.png=Success rbxassetid://11=Success rbxassetid://11=Success " +
                "rbxassetid://13=Failure rbxassetid://30=Failure",
            "Failure Success 0 Loading<None Failure<Loading",
            "after",
        ], lines);

        Assert.Contains(_fixture.Diagnostics, entry => entry.Text.Contains("failed to load rbxassetid://30"));
        Assert.Contains(_fixture.Diagnostics, entry => entry.Text.Contains("boom"));

        // The script's requests are its own: labelled, keyless, and never for HoverImage.
        Assert.All(_seen, request => Assert.Null(request.Key));
        Assert.DoesNotContain(_seen, request => request.Path.StartsWith("/locate", StringComparison.Ordinal));
        Assert.Contains(_fixture.Http.History, exchange =>
            exchange.Source == HttpApiSource.ContentProvider && exchange.Url.EndsWith("/batch", StringComparison.Ordinal));
        Assert.DoesNotContain(_fixture.Http.History, exchange => exchange.Source == HttpApiSource.Emulator);
    }

    [Fact]
    public void PreloadAsyncCastsAsTheEngineDoesAndFailsWithoutALoader()
    {
        // No loader given: the fixture has no window.
        Assert.Equal("rbxassetid://11=Failure Failure", _fixture.Single("""
            local cp = game:GetService("ContentProvider")
            local got = ""
            cp:PreloadAsync({ "rbxassetid://11" }, function(id, status) got = id .. "=" .. status.Name end)
            print(got, cp:GetAssetFetchStatus("rbxassetid://11").Name)
            """));

        foreach ((string call, string expected) in new[]
        {
            ("cp:PreloadAsync('x')", "Unable to cast string to Array"),
            ("cp:PreloadAsync(5)", "Unable to cast double to Array"),
            ("cp:PreloadAsync({ 5 })", "Unable to cast double to ContentId"),
            ("cp:PreloadAsync({ true })", "Unable to cast bool to ContentId"),
            ("cp:PreloadAsync({ {} })", "Unable to cast Array to ContentId"),
            ("cp:PreloadAsync({}, 5)", "Unable to cast double to Function"),
            ("cp:GetAssetFetchStatus(5)", "Unable to cast double to ContentId"),
            ("cp:ListEncryptedAssets()", "asset encryption keys"),
            ("cp:GetFailedRequests()", "RobloxScriptSecurity"),
        })
        {
            Assert.Contains(expected, _fixture.Error($"local cp = game:GetService('ContentProvider') {call}"));
        }
    }

    public void Dispose()
    {
        _listener.Close();
        _fixture.Dispose();
        Directory.Delete(_root, recursive: true);
    }
}
