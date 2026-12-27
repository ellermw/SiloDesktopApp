using SiloPlayer.Core.Models.Playback;

namespace SiloPlayer.Core.Services;

internal enum SubtitleSyncUpdate { Ignored, Confirm, Applied }

// One per subtitle key. The player serializes reads and events under its sync gate.
internal class SubtitleSyncObservation
{
    public SubtitleSyncState State = new();
    public long Revision;
    public DateTimeOffset? LastPush;
    public bool Reading;
    public bool ReadAgain => _pendingConfirmation.HasValue;
    public string? WatchedJobId, AnnouncedJobId;
    private bool _watchOnRead, _confirming, _timingReadPending;
    private bool? _pendingConfirmation;
    public SubtitleSyncJob? WatchedJob => State.Sync is { } job && job.Id == WatchedJobId ? job : null;

    // A shared retry is quiet only if every queued request is a confirmation.
    private void QueueRead(bool confirming) => _pendingConfirmation = (_pendingConfirmation ?? true) && confirming;

    public bool TryBeginRead(bool watch = false, bool confirming = false)
    {
        _watchOnRead |= watch;
        if (Reading) { QueueRead(confirming); return false; }
        Reading = true;
        _confirming = confirming;
        return true;
    }

    public bool FinishRead()
    {
        if (_pendingConfirmation is bool confirming)
        {
            _confirming = confirming;
            _pendingConfirmation = null;
            return true;
        }
        Reading = false;
        return false;
    }

    public bool CanApplyRead(long sentRevision)
    {
        if (SubtitleSyncPolicy.CanApplyObservation(sentRevision, Revision)) return true;
        QueueRead(_confirming);
        return false;
    }

    // A reset can change timing without replacing the finished job.
    public void MarkTimingChanged()
    {
        _timingReadPending = true;
        Revision++;
    }

    public bool ShouldReportReadFailure(long sentRevision) => !_confirming &&
        SubtitleSyncPolicy.CanApplyObservation(sentRevision, Revision) &&
        (_timingReadPending || State.Sync == null || SubtitleSyncPolicy.InProgress(State.Sync));

    public SubtitleSyncUpdate Observe(SubtitleSyncState next, bool realtime = false, long? readRevision = null)
    {
        if (readRevision is long sent && !CanApplyRead(sent)) return SubtitleSyncUpdate.Ignored;
        if (next.Sync != null && !SubtitleSyncPolicy.AcceptJob(State.Sync, next.Sync))
            return SubtitleSyncUpdate.Ignored;
        if (realtime)
        {
            // Events have no observation sequence. Don't publish a possible replay
            // or postpone polling until a status read confirms the track restart.
            if (NeedsConfirmation(State.Sync, next.Sync)) return SubtitleSyncUpdate.Confirm;
            LastPush = DateTimeOffset.UtcNow;
        }
        if (readRevision.HasValue && _watchOnRead)
        {
            if (next.Sync != null) WatchedJobId = next.Sync.Id;
            _watchOnRead = false;
        }
        _timingReadPending = false;
        State = next;
        Revision++;
        return SubtitleSyncUpdate.Applied;
    }

    private static bool NeedsConfirmation(SubtitleSyncJob? current, SubtitleSyncJob? next)
    {
        if (!SubtitleSyncPolicy.InProgress(current)) return false;
        if (next == null) return true;
        if (current!.Id != next.Id || current.Status != next.Status) return false;
        static int Phase(string? phase) => phase switch { "matching" => 2, "analyzing" => 1, _ => 0 };
        return Phase(next.Phase) < Phase(current.Phase) ||
            (current.Progress.HasValue && (!next.Progress.HasValue || next.Progress < current.Progress));
    }
}
