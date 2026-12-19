using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Models.Playback;

namespace SiloPlayer.Core.Services;

/// <summary>Owns a server shuffle separately from decoder/session recovery.</summary>
public sealed class ShufflePlaybackController(ShufflesApi api, SiloApiClient client)
{
    private long _revision;
    private long _pendingStartRevision;
    private long _readRevision;
    private long? _pendingMutationRevision;
    private Shuffle? _playingDuringAdvance;
    private Shuffle? _pendingAdvance;
    private readonly object _gate = new();
    private ApiRequestContext? _context;
    public long PendingStartRevision { get { lock (_gate) return _pendingStartRevision; } }
    public string? Id { get; private set; }
    public Shuffle? Snapshot { get; private set; }
    public bool Exhausted { get; private set; }
    public bool CanPickAnother
    {
        get { lock (_gate) return IsActive && Snapshot != null && !Exhausted && _playingDuringAdvance == null; }
    }
    public bool NeedsAdvanceRefresh
    {
        get { lock (_gate) return IsActive && !Exhausted && _playingDuringAdvance != null && _pendingAdvance == null && !_pendingMutationRevision.HasValue; }
    }
    public bool IsActive
    {
        get { lock (_gate) return Id != null && _context is { } context && client.IsCurrentContext(context); }
    }

    public async Task<Shuffle> StartAsync(ShuffleScopeRequest scope, CancellationToken ct = default)
    {
        var start = BeginStart(scope, ct);
        var result = await start.Creation;
        if (!TryCommit(start)) throw new OperationCanceledException("Shuffle start superseded.", ct);
        return result;
    }

    // Keep the creation owner available even when delivery fails, and leave the
    // playing shuffle intact while the viewer decides whether to switch.
    public sealed class PendingStart
    {
        internal readonly ShufflePlaybackController Owner;
        internal readonly long Revision;
        internal readonly ApiRequestContext Context;
        internal readonly CancellationToken Token;
        public Task<Shuffle> Creation { get; }

        internal PendingStart(ShufflePlaybackController owner, long revision, ApiRequestContext context,
            CancellationToken token, Task<Shuffle> creation)
            => (Owner, Revision, Context, Token, Creation) = (owner, revision, context, token, creation);
    }

    public PendingStart BeginStart(ShuffleScopeRequest scope, CancellationToken ct = default)
    {
        var context = client.CaptureContext();
        long revision;
        // Creation is independent of reads and writes on the outgoing shuffle.
        lock (_gate) revision = ++_pendingStartRevision;
        return new(this, revision, context, ct, CreateAsync());

        async Task<Shuffle> CreateAsync() => await api.CreateAsync(scope, context, ct);
    }

    public bool IsCurrent(PendingStart start)
    {
        lock (_gate) return ReferenceEquals(start.Owner, this) && start.Revision == _pendingStartRevision &&
            !start.Token.IsCancellationRequested && client.IsCurrentContext(start.Context);
    }

    public bool TryCommit(PendingStart start)
    {
        lock (_gate)
        {
            if (!IsCurrent(start) || !start.Creation.IsCompletedSuccessfully) return false;
            var result = start.Creation.Result;
            Leave(); // Consume this start and retire outstanding work on the old shuffle.
            _context = start.Context; Id = result.Id; Snapshot = result; Exhausted = false;
            return true;
        }
    }

    public void Attach(string id, string? contentId = null)
    {
        lock (_gate)
        {
            if (IsActive && Id == id)
            {
                if (_pendingAdvance is { } pick && pick.Current.ContentId == contentId)
                {
                    Snapshot = pick;
                    _playingDuringAdvance = _pendingAdvance = null;
                }
                return;
            }
            Detach(); _context = client.CaptureContext(); Id = id;
        }
    }

    // The server can be one item ahead while playback waits for admission.
    // Until that item starts, even a refresh must show it as next. Retrying
    // advance from the playing item is idempotent on the server.
    private void ApplySnapshot(Shuffle result)
    {
        Exhausted = false;
        if (_playingDuringAdvance is { } playing && playing.Current.ContentId != result.Current.ContentId)
        {
            _pendingAdvance = result;
            playing.Next = result.Current;
            Snapshot = playing;
            return;
        }
        _playingDuringAdvance = _pendingAdvance = null;
        Snapshot = result;
    }

    public MediaItem? NextFor(string? currentContentId)
    {
        lock (_gate) return IsActive && !Exhausted && Snapshot?.Next is { } next && next.ContentId != currentContentId ? next : null;
    }

    public Task RefreshAsync(CancellationToken ct = default) => RefreshCoreAsync(ct);

    private async Task RefreshCoreAsync(CancellationToken ct, long? failedAdvance = null)
    {
        string id; long revision, readRevision; ApiRequestContext context;
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            // An EOF can reopen post-roll while Advance is on the wire. Its
            // passive refresh must neither retire that write nor show a view
            // of the server from before the write completes.
            if (!IsActive || _pendingMutationRevision.HasValue || failedAdvance.HasValue && failedAdvance != _revision) return;
            id = Id!; revision = _revision; readRevision = ++_readRevision; context = _context!.Value;
        }
        try
        {
            var result = await api.GetAsync(id, context, ct);
            lock (_gate)
            {
                EnsureReadCurrent(revision, readRevision, context, ct);
                ApplySnapshot(result);
            }
        }
        catch (ApiException error) when (error.StatusCode == 409)
        {
            lock (_gate)
            {
                EnsureReadCurrent(revision, readRevision, context, ct); _pendingAdvance = Snapshot = null; Exhausted = true;
            }
        }
        // Other failures retain the last pick; advance revalidates on server.
    }

    public async Task<Shuffle?> AdvanceAsync(string fromContentId, CancellationToken ct = default, bool deferUntilPlayback = false)
    {
        string id; long revision; ApiRequestContext context;
        lock (_gate)
        {
            if (!IsActive || NextFor(fromContentId) == null) return null;
            // Delivery can fail after the server commits. Keep the playing card
            // until a read confirms no change or Attach adopts the server pick.
            if (deferUntilPlayback) _playingDuringAdvance = Snapshot;
            revision = BeginMutation(); context = _context!.Value; id = Id!;
        }
        var applied = false;
        try
        {
            var result = await api.AdvanceAsync(id, fromContentId, context, ct);
            lock (_gate)
            {
                EnsureCurrent(revision, context, ct);
                if (!deferUntilPlayback) _playingDuringAdvance = null;
                ApplySnapshot(result);
                applied = true;
                return result;
            }
        }
        finally
        {
            EndMutation(revision);
            // An EOF refresh may have been suppressed by this write. Reconcile
            // only this mutation's shuffle and preserve the original failure.
            if (deferUntilPlayback && !applied && !ct.IsCancellationRequested)
            {
                try { await RefreshCoreAsync(ct, revision); }
                catch { /* The overlay can retry the read without skipping a possibly committed pick. */ }
            }
        }
    }

    public async Task<bool> PickAnotherAsync(CancellationToken ct = default)
    {
        string id, nextId; long revision; ApiRequestContext context;
        lock (_gate)
        {
            // A deferred pick is already current on the server, not skippable.
            if (!CanPickAnother || Snapshot == null) return false;
            revision = BeginMutation(); context = _context!.Value; id = Id!; nextId = Snapshot.Next.ContentId;
        }
        try
        {
            var result = await api.SkipAsync(id, nextId, context, ct);
            lock (_gate) { EnsureCurrent(revision, context, ct); ApplySnapshot(result); }
            return true;
        }
        finally { EndMutation(revision); }
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        string? id; ApiRequestContext? context;
        lock (_gate) { id = Id; context = _context; Leave(); }
        if (id != null && context.HasValue && client.IsCurrentContext(context.Value))
            await api.DeleteAsync(id, context.Value, ct);
    }

    public void Leave()
    {
        lock (_gate)
        {
            CancelPendingStart();
            Detach();
        }
    }

    public bool CancelPendingStart(long? expectedRevision = null)
    {
        lock (_gate)
        {
            if (expectedRevision.HasValue && expectedRevision != _pendingStartRevision) return false;
            ++_pendingStartRevision;
            return true;
        }
    }

    // Completing an earlier play must not cancel a start queued behind it.
    public void Detach()
    {
        lock (_gate)
        {
            ++_revision; ++_readRevision; _pendingMutationRevision = null;
            _context = null; Id = null; _playingDuringAdvance = _pendingAdvance = Snapshot = null; Exhausted = false;
        }
    }

    private long BeginMutation()
    {
        var revision = ++_revision;
        _pendingMutationRevision = revision;
        return revision;
    }

    private void EndMutation(long revision)
    {
        lock (_gate) if (_pendingMutationRevision == revision) _pendingMutationRevision = null;
    }

    private void EnsureReadCurrent(long revision, long readRevision, ApiRequestContext context, CancellationToken ct)
    {
        EnsureCurrent(revision, context, ct);
        if (readRevision != _readRevision) throw new OperationCanceledException("A newer shuffle read superseded this one.", ct);
    }

    private void EnsureCurrent(long revision, ApiRequestContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (revision != _revision || !client.IsCurrentContext(context))
            throw new OperationCanceledException("Shuffle authority or playback changed.", ct);
    }
}
