using System.Collections.Concurrent;

namespace SiloPlayer.Core.Services;

/// <summary>
/// Defers log file writes off hot paths. Lines keep the time they were
/// recorded, so a delayed flush cannot misdate them against logs written
/// directly to the same file, and serialized flushes keep their own order.
/// </summary>
public sealed class QueuedLocalLog(string? logDirectory = null, Func<DateTime>? clock = null)
{
    private readonly ConcurrentQueue<(string File, DateTime RecordedAt, string Line)> _queue = new();
    private readonly object _flushGate = new();
    private readonly Func<DateTime> _clock = clock ?? (() => DateTime.Now);

    public void Enqueue(string fileName, string line) => _queue.Enqueue((fileName, _clock(), line));

    public void Flush()
    {
        // Wait rather than skip: an explicit flush must not return while a
        // timer flush still holds dequeued lines that are not yet written.
        lock (_flushGate)
        {
            FlushPending();
        }
    }

    /// <summary>
    /// An explicit flush for a caller that must not hang, such as the UI thread while the window
    /// closes. The flush runs on a worker and this waits for it up to <paramref name="limit"/>. A
    /// flush still running after that is not abandoned: it finishes when the disk answers. False
    /// means it was still running when the wait ended.
    /// </summary>
    public bool Flush(TimeSpan limit)
    {
        var flush = Task.Run(Flush);
        try { return flush.Wait(limit); }
        catch (AggregateException error) when (error.InnerException != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException).Throw();
            throw;
        }
    }

    /// <summary>Periodic callers skip an active flush instead of occupying another worker while disk I/O stalls.</summary>
    public bool TryFlush()
    {
        if (!Monitor.TryEnter(_flushGate)) return false;
        try { FlushPending(); return true; }
        finally { Monitor.Exit(_flushGate); }
    }

    private void FlushPending()
    {
        if (_queue.IsEmpty) return;
        var batches = new Dictionary<string, List<(DateTime, string)>>();
        while (_queue.TryDequeue(out var entry))
        {
            if (!batches.TryGetValue(entry.File, out var list))
                batches[entry.File] = list = [];
            list.Add((entry.RecordedAt, entry.Line));
        }
        foreach (var (fileName, lines) in batches)
            LocalLog.AppendTimestampedLinesAndWait(fileName, lines, logDirectory);
    }
}
