using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Emulator.Core.Http;
using Emulator.Core.Logging;
using Emulator.Core.Roblox;
using Xunit;

namespace Emulator.Tests;

/// <summary>
/// Sounds with an asset id, from a loopback server in Roblox's place. Asset 1 is a sound, 2 is
/// refused, 3 is answered with somebody else's address and 4 is not audio.
/// </summary>
public sealed class SoundDownloadTests : IDisposable
{
    private const string Key = "test-key-Zm9vYmFy";

    private readonly EmulatorFixture _fixture = new();
    private readonly HttpListener _listener = new();
    private readonly ConcurrentQueue<string> _requests = new();
    private readonly int _port;
    private string? _key = Key;

    public SoundDownloadTests()
    {
        using (var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            _port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        _listener.Prefixes.Add($"http://127.0.0.1:{_port}/");
        _listener.Start();
        _ = Task.Run(ServeAsync);

        _fixture.Settings.AllowHttp = true;
        _fixture.Settings.PromptPerHost = false;
        Downloads = new SoundDownloads(_fixture.Http, () => _key, _announced.Enqueue, new SoundDownloads.Options
        {
            OpenCloud = $"http://127.0.0.1:{_port}/locate/{{0}}",
            MayDownload = address => address.Port == _port,
            MaxPerRun = 4,
        });
        _fixture.Host.InvokeAsync(env =>
        {
            env.Roblox.SoundDownloads = Downloads;
            env.Roblox.SoundOutput = _told.Enqueue;
        }).GetAwaiter().GetResult();
    }

    private readonly ConcurrentQueue<string> _announced = new();
    private readonly ConcurrentQueue<IReadOnlyList<SoundVoice>> _told = new();

    private SoundDownloads Downloads { get; }

    private async Task ServeAsync()
    {
        try
        {
            while (true)
            {
                HttpListenerContext context = await _listener.GetContextAsync();
                string path = context.Request.Url!.AbsolutePath;
                _requests.Enqueue($"{path} {context.Request.Headers["x-api-key"] ?? "no key"}");

                byte[] body = [];

                if (path == "/locate/2")
                    context.Response.StatusCode = 403;
                else if (path == "/locate/3")
                    body = """{"location":"http://127.0.0.1:1/file/3"}"""u8.ToArray();
                else if (path.StartsWith("/locate/", StringComparison.Ordinal))
                    body = Encoding.UTF8.GetBytes($$"""{"location":"http://127.0.0.1:{{_port}}/file/{{path[8..]}}"}""");
                else if (path == "/file/1")
                    body = Wave(4000);
                else
                    body = "<html>"u8.ToArray();

                if (path.StartsWith("/file/", StringComparison.Ordinal))
                    await Task.Delay(150);

                context.Response.OutputStream.Write(body);
                context.Response.Close();
            }
        }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
        {
        }
    }

    /// <summary>Silence, at 8000 samples a second.</summary>
    private static byte[] Wave(int samples)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(36 + samples);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(8000);
        writer.Write(8000);
        writer.Write((short)1);
        writer.Write((short)8);
        writer.Write("data"u8);
        writer.Write(samples);
        writer.Write(Enumerable.Repeat((byte)128, samples).ToArray());
        return stream.ToArray();
    }

    /// <summary>
    /// The key goes with the first request and not with the second, one download serves both
    /// spellings of the address, and a script that has ended is waited for.
    /// </summary>
    [Fact]
    public void ASoundWithAnAssetIdLoadsAndPlays()
    {
        Assert.Equal(
            ["false 0 true", "loaded 0.5", "ended", "true 0.5"],
            _fixture.Output("""
                local s = Instance.new("Sound")
                s.SoundId = "rbxassetid://1" s.Parent = workspace
                s.Loaded:Connect(function() print("loaded", s.TimeLength) end)
                s.Ended:Connect(function()
                    print("ended")
                    local again = Instance.new("Sound")
                    again.SoundId = "http://www.roblox.com/asset/?id=1" again.Parent = workspace
                    print(again.IsLoaded, again.TimeLength)
                end)
                s:Play() print(s.IsLoaded, s.TimeLength, s.Playing)
                """));

        Assert.Equal([$"/locate/1 {Key}", "/file/1 no key"], _requests);
        Assert.Equal(["downloading audio asset 1 with your Open Cloud key"], _announced);
        Assert.Contains(_told, voices => voices is [{ Asset.Length: 0.5, Position: 0 }]);
        Assert.All(_fixture.Http.History, exchange => Assert.Equal(HttpApiSource.Emulator, exchange.Source));
        Assert.DoesNotContain(_fixture.Http.History, exchange => exchange.RequestHeaders.Any(header => header.Value.Contains(Key)));
    }

    /// <summary>PlayLocalSound is heard when the audio arrives, though the Sound is in no place that loads it.</summary>
    [Fact]
    public void PlayLocalSoundWaitsForTheAudio()
    {
        _fixture.Output("""
            local s = Instance.new("Sound") s.SoundId = "rbxassetid://1"
            game:GetService("SoundService"):PlayLocalSound(s)
            """);

        Assert.Contains(_told, voices => voices is [{ Asset.Length: 0.5 }]);
    }

    /// <summary>Each says why, and none is asked for twice in a run.</summary>
    [Fact]
    public void WhatDoesNotLoadSaysWhy()
    {
        const string Script = """
            for _ = 1, 2 do
                for id = 2, 6 do
                    local s = Instance.new("Sound") s.SoundId = "rbxassetid://" .. id s.Parent = workspace s:Play()
                    if id == 6 then task.wait(0.6) print(s.Playing, s.IsLoaded, s.TimePosition) end
                end
            end
            """;

        Assert.Equal(["true false 0", "true false 0"], _fixture.Output(Script));
        string said = string.Join("\n", _fixture.Diagnostics);
        Assert.Contains("HTTP 403", said);
        Assert.Contains("not one of its own", said);
        Assert.Contains("not MP3, OGG, WAV or FLAC", said);
        Assert.Contains("limit on sounds in one run", said);
        Assert.DoesNotContain(Key, said);
        Assert.Equal(4, _requests.Count(request => request.StartsWith("/locate/", StringComparison.Ordinal)));
        Assert.DoesNotContain(_requests, request => request.StartsWith("/file/3", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NothingIsRequestedWithoutAKeyOrWithHttpOff()
    {
        _key = null;
        Assert.Contains("needs an Open Cloud key", (await Downloads.Get(1)).Reason);

        // A key saved meanwhile is used at the next run.
        _key = Key;
        Downloads.Reset();
        _fixture.Settings.AllowHttp = false;
        Assert.Contains("HTTP is off", (await Downloads.Get(1)).Reason);
        Assert.Empty(_requests);

        _fixture.Settings.AllowHttp = true;
        Downloads.Reset();
        Assert.NotNull((await Downloads.Get(1)).Bytes);
    }

    public void Dispose()
    {
        _listener.Close();
        _fixture.Dispose();
    }
}
