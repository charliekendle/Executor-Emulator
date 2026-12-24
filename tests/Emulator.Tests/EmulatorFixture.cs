using Emulator.Core;
using Emulator.Core.Http;
using Emulator.Core.Roblox;
using Emulator.Luau;

namespace Emulator.Tests;

/// <summary>
/// A complete emulator environment on its own thread, with a temporary workspace.
/// </summary>
/// <remarks>
/// Tests run scripts through this rather than against a bare <see cref="LuauVm"/> so
/// they exercise the same wiring the application uses. Each fixture gets its own
/// workspace directory, so filesystem tests cannot interfere with one another.
/// </remarks>
public sealed class EmulatorFixture : IDisposable
{
    public EmulatorSettings Settings { get; }

    public EmulatorWorkspace Workspace { get; }

    public ConsoleSink Console { get; }

    public HttpInterceptor Http { get; }

    public GameIdentity Identity { get; }

    public ScriptHost Host { get; }

    private readonly string _workspaceRoot;

    public EmulatorFixture()
    {
        _workspaceRoot = Path.Combine(Path.GetTempPath(), "rbxemu-tests", Guid.NewGuid().ToString("N"));

        Settings = new EmulatorSettings
        {
            ScriptTimeout = TimeSpan.FromSeconds(10),
            WarnOnDangerousCalls = false,
        };

        Workspace = new EmulatorWorkspace(_workspaceRoot);
        Console = new ConsoleSink();
        Http = new HttpInterceptor(Settings, Console);
        Identity = new GameIdentity();

        Host = new ScriptHost(Settings, Workspace, Console, Http, Identity);
    }

    /// <summary>
    /// Runs a script and returns everything it printed, failing the test if the script
    /// itself failed. Use <see cref="Run"/> when the failure is what is being tested.
    /// </summary>
    public IReadOnlyList<string> Output(string source)
    {
        Console.Clear();

        ScriptRunCompleted completed = Host.ExecuteAsync(source, "Test").GetAwaiter().GetResult();

        if (completed.Result.Outcome != ScriptOutcome.Completed)
        {
            throw new InvalidOperationException(
                $"the script failed ({completed.Result.Outcome}): {completed.Result.Error}");
        }

        return Drain();
    }

    /// <summary>Runs a script and returns the result without asserting on it.</summary>
    public ScriptResult Run(string source)
    {
        Console.Clear();
        ScriptResult result = Host.ExecuteAsync(source, "Test").GetAwaiter().GetResult().Result;

        // Drain here as well, so Diagnostics reflects the run whether the caller used
        // Run or Output.
        Drain();

        return result;
    }

    /// <summary>Runs a script expected to fail, returning the error message.</summary>
    public string Error(string source)
    {
        ScriptResult result = Run(source);

        if (result.Outcome == ScriptOutcome.Completed)
            throw new InvalidOperationException("the script was expected to fail but completed");

        return result.Error ?? "";
    }

    /// <summary>The single printed line a script produced.</summary>
    public string Single(string source)
    {
        IReadOnlyList<string> lines = Output(source);

        if (lines.Count != 1)
        {
            throw new InvalidOperationException(
                $"expected exactly one line of output, got {lines.Count}: {string.Join(" | ", lines)}");
        }

        return lines[0];
    }

    /// <summary>
    /// Only what the script itself printed.
    /// </summary>
    /// <remarks>
    /// The sink also carries the emulator's own diagnostics - the interceptor logs every
    /// request, the sandbox logs refusals - so tests asserting on script output filter to
    /// <see cref="ConsoleSeverity.Output"/>. Use <see cref="Diagnostics"/> for the rest.
    /// </remarks>
    public IReadOnlyList<string> Drain()
    {
        // ConsoleSink.Drain caps each call so the UI can batch; keep going until the
        // queue is empty or a high-volume script would appear to have printed only 2000
        // lines.
        _lastDrain = [];

        while (true)
        {
            List<ConsoleEntry> batch = Console.Drain();
            if (batch.Count == 0)
                break;

            _lastDrain.AddRange(batch);
        }

        return _lastDrain.Where(e => e.Severity == ConsoleSeverity.Output).Select(e => e.Text).ToList();
    }

    private List<ConsoleEntry> _lastDrain = [];

    /// <summary>Emulator diagnostics from the most recent <see cref="Drain"/>.</summary>
    public IReadOnlyList<ConsoleEntry> Diagnostics =>
        _lastDrain.Where(e => e.Severity != ConsoleSeverity.Output).ToList();

    public void Dispose()
    {
        Host.Dispose();
        Http.Dispose();

        try
        {
            if (Directory.Exists(_workspaceRoot))
                Directory.Delete(_workspaceRoot, recursive: true);
        }
        catch (IOException)
        {
            // A test that left a handle open should not fail the run over cleanup.
        }
    }
}
