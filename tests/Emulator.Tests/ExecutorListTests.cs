using System.Net;
using System.Text;
using Emulator.Core;
using Emulator.Core.Http;
using Xunit;

namespace Emulator.Tests;

/// <summary>The names offered for what <c>identifyexecutor()</c> returns.</summary>
public sealed class ExecutorListTests
{
    private static IReadOnlyList<ExecutorList.Executor> Read(string json) =>
        ExecutorList.Read(Encoding.UTF8.GetBytes(json));

    private static readonly ExecutorList.Executor Volt = new("Volt", "1.4");
    private static readonly ExecutorList.Executor Wave = new("Wave", "");

    [Fact]
    public void NamesAreSortedAndAnExecutorOnTwoPlatformsIsListedOnce()
    {
        Assert.Equal([new("Delta", "2.840"), Volt, Wave], Read(
            """
            [{"name":"Wave","version":null},{"name":"Delta","version":"2.840"},
             {"name":"Volt","version":"1.4"},{"name":"Delta","version":"2.838"}]
            """));
    }

    [Theory]
    [InlineData("""{"message":"Internal error"}""")]
    [InlineData("<html>Just a moment...</html>")]
    [InlineData("")]
    [InlineData("""[{"version":"1"},{"name":null},{"name":"  "},"Wave"]""")]
    public void AResponseWithoutNamesReadsAsNone(string response) => Assert.Empty(Read(response));

    [Fact]
    public void TheEmulatorsOwnNameIsAlwaysOffered()
    {
        Assert.Equal(["ExecutorEmulator"], ExecutorList.Choices("ExecutorEmulator", []));
        Assert.Equal(["ExecutorEmulator", "Volt", "Wave"], ExecutorList.Choices("Wave", [Volt, Wave]));
    }

    [Fact]
    public void ASavedNameTheListLacksIsStillOffered()
    {
        Assert.Equal(["ExecutorEmulator", "Mine", "Volt"], ExecutorList.Choices("Mine", [Volt]));
    }

    [Fact]
    public void TheVersionIsTheExecutorsOrElseTheEmulators()
    {
        Assert.Equal("1.4", ExecutorList.VersionOf("Volt", [Volt, Wave]));
        Assert.Equal(BuildInfo.Version, ExecutorList.VersionOf("Wave", [Volt, Wave]));
        Assert.Equal(BuildInfo.Version, ExecutorList.VersionOf("Mine", [Volt, Wave]));
        Assert.Equal(BuildInfo.Version, ExecutorList.VersionOf(
            "ExecutorEmulator", [new("ExecutorEmulator", "9.9")]));
    }

    [Theory]
    [InlineData(200, """[{"name":"Volt"}]""", "Volt", null)]
    [InlineData(503, """{"message":"down"}""", "", "ScriptBlox returned HTTP 503")]
    [InlineData(200, "[]", "", "ScriptBlox's response held no executor names")]
    public async Task AFetchAnswersWithNamesOrAReason(int status, string body, string names, string? error)
    {
        int port;
        using (var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        Task serve = Task.Run(async () =>
        {
            HttpListenerContext context = await listener.GetContextAsync();
            context.Response.StatusCode = status;
            context.Response.OutputStream.Write(Encoding.UTF8.GetBytes(body));
            context.Response.Close();
        });

        using var http = new HttpInterceptor(
            new EmulatorSettings { AllowHttp = true, PromptPerHost = false }, new ConsoleSink());

        ExecutorList.FetchResult result =
            await new ExecutorList(http, $"http://127.0.0.1:{port}/list").FetchAsync();
        await serve;

        Assert.Equal(names, string.Join(",", result.Executors.Select(executor => executor.Name)));
        Assert.Equal(error, result.Error);
        Assert.Equal(HttpApiSource.Emulator, Assert.Single(http.History).Source);
    }

    [Fact]
    public async Task WithHttpOffNothingIsSentAndTheReasonIsGiven()
    {
        using var http = new HttpInterceptor(new EmulatorSettings(), new ConsoleSink());

        ExecutorList.FetchResult result = await new ExecutorList(http).FetchAsync();

        Assert.Empty(result.Executors);
        Assert.Contains("HTTP is disabled", result.Error);
        Assert.Equal(HttpExchangeState.Denied, Assert.Single(http.History).State);
    }
}
