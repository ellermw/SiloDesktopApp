using SiloPlayer.Core.Models.Playback;

namespace SiloPlayer.Core.Services;

internal enum SubtitleSyncUpdate { Ignored, Confirm, Applied }

// One per subtitle key. The player serializes reads and events under its sync gate.
internal class SubtitleSyncObservation
{
    public SubtitleSyncState State = new();
    public long Revision;
    public DateTimeOffset? LastPush;
    public bool Reading, ReadAgain;
    public string? WatchedJobId, AnnouncedJobId;
    private bool _watchOnRead;
    public SubtitleSyncJob? WatchedJob => State.Sync is { } job && job.Id == WatchedJobId ? job : null;

    public bool TryBeginRead(bool watch = false)
    {
        _watchOnRead |= watch;
        if (Reading) { ReadAgain = true; return false; }
        Reading = true;
        return true;
    }

    public SubtitleSyncUpdate Observe(SubtitleSyncState next, bool realtime = false, long? readRevision = null)
    {
        if (readRevision is long sent && !SubtitleSyncPolicy.CanApplyObservation(sent, Revision))
        {
            ReadAgain = true;
            return SubtitleSyncUpdate.Ignored;
        }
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
