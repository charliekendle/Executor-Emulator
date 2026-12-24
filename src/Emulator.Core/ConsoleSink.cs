using System.Collections.Concurrent;

namespace Emulator.Core;

public enum ConsoleSeverity
{
    Output,
    Info,
    Warning,
    Error,
    Security,
}

public readonly record struct ConsoleEntry(DateTime Timestamp, ConsoleSeverity Severity, string Text);

/// <summary>
/// Collects console output from the script thread for the UI to drain.
/// </summary>
/// <remarks>
/// Scripts can produce output far faster than WPF can render it, so writes are queued
/// here rather than marshalled to the UI thread one line at a time. The UI drains the
/// queue on a timer and appends in batches, which keeps a <c>for i=1,100000 do print(i) end</c>
/// from freezing the window. The queue is bounded for the same reason - past the limit
/// the oldest entries are dropped and the drop is reported, instead of growing until
/// the process dies.
/// </remarks>
public sealed class ConsoleSink
{
    private readonly ConcurrentQueue<ConsoleEntry> _pending = new();
    private readonly int _maxPending;
    private int _dropped;

    public ConsoleSink(int maxPending = 50_000)
    {
        _maxPending = maxPending;
    }

    /// <summary>Raised on the writing thread when output arrives; use for cheap signalling only.</summary>
    public event Action? Written;

    public void Write(ConsoleSeverity severity, string text)
    {
        if (_pending.Count >= _maxPending)
        {
            // Drop oldest rather than newest: the tail of a runaway loop is more useful
            // than its head when diagnosing why it ran away.
            if (_pending.TryDequeue(out _))
                Interlocked.Increment(ref _dropped);
        }

        _pending.Enqueue(new ConsoleEntry(DateTime.Now, severity, text));
        Written?.Invoke();
    }

    public void Output(string text) => Write(ConsoleSeverity.Output, text);

    public void Info(string text) => Write(ConsoleSeverity.Info, text);

    public void Warning(string text) => Write(ConsoleSeverity.Warning, text);

    public void Error(string text) => Write(ConsoleSeverity.Error, text);

    public void Security(string text) => Write(ConsoleSeverity.Security, text);

    public int PendingCount => _pending.Count;

    /// <summary>
    /// Removes up to <paramref name="max"/> entries for display. Returns an empty list
    /// when there is nothing to show, so the caller can skip the UI work entirely.
    /// </summary>
    public List<ConsoleEntry> Drain(int max = 2000)
    {
        var batch = new List<ConsoleEntry>();

        int dropped = Interlocked.Exchange(ref _dropped, 0);
        if (dropped > 0)
        {
            batch.Add(new ConsoleEntry(
                DateTime.Now,
                ConsoleSeverity.Warning,
                $"[{dropped} console line(s) dropped: output is being produced faster than it can be displayed]"));
        }

        while (batch.Count < max && _pending.TryDequeue(out ConsoleEntry entry))
            batch.Add(entry);

        return batch;
    }

    public void Clear()
    {
        while (_pending.TryDequeue(out _))
        {
        }

        Interlocked.Exchange(ref _dropped, 0);
    }
}
