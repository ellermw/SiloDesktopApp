using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;
using System.Runtime.ExceptionServices;

namespace SiloPlayer.Core.Services;

/// <summary>
/// App-lifetime ownership of metadata writes, independent of any editor opening.
/// An observer can leave without canceling an accepted write or its reconciliation.
/// </summary>
public sealed class ItemMetadataWriteRegistry
{
    private readonly object _gate = new();
    private readonly Dictionary<(ApiIdentityContext Owner, string ItemId), Entry> _entries = [];
    private long _revision;
    public long Revision => Volatile.Read(ref _revision);
    public event Action<ApiIdentityContext, string>? WriteStarted;

    public readonly record struct Settlement(MediaItemDetail? Detail, bool RequiresRefresh);

    private sealed class Entry
    {
        public int Count;
        public long CommitSequence;
        public MediaItemDetail? Refreshed;
        public TaskCompletionSource<Settlement> Settled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public bool IsPending(ApiIdentityContext owner, string itemId)
    {
        lock (_gate) return _entries.ContainsKey((owner, itemId));
    }

    public async Task<MediaItemDetail?> WaitForIdleAsync(ApiIdentityContext owner, string itemId, CancellationToken ct)
        => PendingSettlement(owner, itemId) is { } pending ? (await pending.WaitAsync(ct).ConfigureAwait(false)).Detail : null;

    public Task<Settlement>? PendingSettlement(ApiIdentityContext owner, string itemId)
    {
        lock (_gate)
            return _entries.TryGetValue((owner, itemId), out var entry)
                ? entry.Settled.Task : null;
    }

    // A preflight may return a validated snapshot to skip the write, or null to proceed.
    // Failures before dispatch release the reservation without reconciling a non-write.
    public async Task<MediaItemDetail?> RunAsync(ApiIdentityContext owner, string itemId,
        Func<CancellationToken, Task> write, Func<CancellationToken, Task<MediaItemDetail>> refetch,
        CancellationToken dialogLifetime, CancellationToken authority = default,
        Func<CancellationToken, Task<MediaItemDetail?>>? preflight = null)
    {
        // The dialog token admits the operation; it does not own an HTTP write
        // that may already be changing server state when the dialog closes.
        dialogLifetime.ThrowIfCancellationRequested();
        authority.ThrowIfCancellationRequested();
        var key = (owner, itemId);
        Entry entry;
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out entry!)) _entries.Add(key, entry = new());
            entry.Count++;
        }
        MediaItemDetail? refreshed = null;
        MediaItemDetail? noWriteDetail = null;
        Exception? failure = null;
        long refetchSequence = 0;
        bool dispatched = false, waitForOtherWriters = false;
        try
        {
            WriteStarted?.Invoke(owner, itemId);
            using (var writeLifetime = CancellationTokenSource.CreateLinkedTokenSource(authority))
            {
                writeLifetime.CancelAfter(TimeSpan.FromMinutes(2));
                try
                {
                    if (preflight != null)
                    {
                        using var read = CancellationTokenSource.CreateLinkedTokenSource(writeLifetime.Token, dialogLifetime);
                        // Keep the dispatch check and invocation on the caller's context (the UI for editors).
                        var detail = await preflight(read.Token);
                        read.Token.ThrowIfCancellationRequested();
                        noWriteDetail = detail;
                    }
                    if (noWriteDetail == null)
                    {
                        writeLifetime.Token.ThrowIfCancellationRequested();
                        dialogLifetime.ThrowIfCancellationRequested();
                        dispatched = true;
                        Interlocked.Increment(ref _revision);
                        await write(writeLifetime.Token).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) { failure = ex; }
            }
            if (dispatched)
            {
                lock (_gate)
                {
                    // Even an ambiguous write may have committed. Invalidate reads
                    // started before this write finished, regardless of finish order.
                    refetchSequence = ++entry.CommitSequence;
                    entry.Refreshed = null;
                }
                // Never replay a mutation after an uncertain outcome.
                using var readLifetime = CancellationTokenSource.CreateLinkedTokenSource(authority);
                readLifetime.CancelAfter(TimeSpan.FromSeconds(30));
                try { refreshed = await refetch(readLifetime.Token).ConfigureAwait(false); }
                catch (Exception) { /* Observers handle reconciliation through load-error/Retry. */ }
            }
        }
        finally
        {
            lock (_gate)
            {
                if (dispatched && refetchSequence == entry.CommitSequence && refreshed != null)
                    entry.Refreshed = refreshed;
                else if (noWriteDetail != null && entry.CommitSequence == 0)
                    entry.Refreshed = noWriteDetail;
                refreshed = entry.Refreshed;
                if (dispatched) Interlocked.Increment(ref _revision);
                if (--entry.Count == 0)
                {
                    _entries.Remove(key);
                    entry.Settled.TrySetResult(new(entry.Refreshed, entry.CommitSequence != 0 && entry.Refreshed == null));
                }
                else waitForOtherWriters = noWriteDetail != null;
            }
        }
        if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
        return waitForOtherWriters ? (await entry.Settled.Task.WaitAsync(dialogLifetime).ConfigureAwait(false)).Detail : refreshed;
    }
}
