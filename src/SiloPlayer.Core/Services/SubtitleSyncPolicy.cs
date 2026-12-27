using System.Globalization;
using System.Text.RegularExpressions;
using SiloPlayer.Core.Models.Playback;

namespace SiloPlayer.Core.Services;

public static class SubtitleSyncPolicy
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan PollLifetime = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan ApplyingLifetime = TimeSpan.FromSeconds(8);
    public static bool IsKey(string key) => Regex.IsMatch(key, "^(stored-[1-9][0-9]*|external-[0-9a-f]{64})$", RegexOptions.CultureInvariant);
    public static bool InProgress(SubtitleSyncJob? job) => job?.Status is "pending" or "running";
    public static bool CanApplyObservation(long sentRevision, long currentRevision) => sentRevision == currentRevision;
    public static bool ShouldAnnounceAppliedTiming(SubtitleSyncState state, string? watchedJobId, string? announcedJobId, SubtitleTiming? loadedTiming)
        => state.Sync is { Status: "synced" } job && job.Id == watchedJobId && job.Id == announcedJobId &&
            state.Timing == loadedTiming && job.Result == loadedTiming;
    public static bool ShouldPoll(SubtitleSyncJob? job, DateTimeOffset started, DateTimeOffset? pushed, DateTimeOffset now)
        => InProgress(job) && now - started < PollLifetime && (!pushed.HasValue || now - pushed.Value >= TimeSpan.FromSeconds(4));
    public static bool AcceptJob(SubtitleSyncJob? current, SubtitleSyncJob? incoming)
    {
        if (current == null) return true;
        if (incoming == null) return false;
        if (current.Id != incoming.Id) return incoming.CreatedAt > current.CreatedAt ||
            (incoming.CreatedAt == current.CreatedAt && long.TryParse(incoming.Id, out var nextId) && long.TryParse(current.Id, out var oldId) && nextId > oldId);
        static int Stage(SubtitleSyncJob job) => job.Status switch { "pending" => 0, "running" => 1, _ => 2 };
        // A fresh snapshot can restart at zero on another audio track.
        // Phase and percentage do not establish observation order.
        return Stage(incoming) >= Stage(current);
    }
    public static string? Key(SubtitleTrackInfo track)
    {
        if (track.Source is not ("downloaded" or "external")) return null;
        if (!string.IsNullOrWhiteSpace(track.SyncKey)) return IsKey(track.SyncKey) ? track.SyncKey : null;
        if (track.Source != "downloaded") return null;
        var match = Regex.Match(track.Url ?? "", @"[?&]downloaded_subtitle_id=([1-9][0-9]*)(?:&|$)");
        return match.Success ? "stored-" + match.Groups[1].Value : null;
    }
    public static string Failure(string? failure) => failure switch
    {
        "subtitle_changed" => "The subtitle changed while it was syncing. Try again.",
        "no_audio" => "This video has no audio Silo can read.",
        "unavailable" => "The server is busy. Try again in a few minutes.",
        _ => "Sync failed. Try again."
    };
    public static string Phase(SubtitleSyncJob job) => job.Phase switch
    {
        "analyzing" => "Listening to the audio…", "matching" => "Matching lines to speech…",
        _ when job.Status == "running" => "Syncing subtitles…", _ => "Waiting to start…"
    };
    public static int? ProgressPercent(SubtitleSyncJob job) => job.Progress is double progress
        ? (int)Math.Round(Math.Clamp(progress, 0, 1) * 100) : null;
    public static string Describe(SubtitleTiming timing)
    {
        var parts = new List<string>();
        if (timing.OffsetMs != 0) parts.Add((timing.OffsetMs > 0 ? "+" : "−") + (Math.Abs((double)timing.OffsetMs) / 1000).ToString("0.0", CultureInfo.InvariantCulture) + " s");
        if (Math.Abs(timing.Scale - 1) >= 0.000001)
        {
            double[] frames = [23.976, 24, 25, 29.97, 30, 50, 59.94, 60];
            string? ratio = null;
            foreach (var from in frames) foreach (var to in frames)
                if (from != to && Math.Abs(from / to - timing.Scale) < 0.000001)
                    ratio ??= from.ToString(CultureInfo.InvariantCulture) + "→" + to.ToString(CultureInfo.InvariantCulture) + " fps";
            parts.Add(ratio ?? "×" + timing.Scale.ToString("0.####", CultureInfo.InvariantCulture));
        }
        return parts.Count == 0 ? "Original timing" : string.Join(" · ", parts);
    }
    public static string Status(SubtitleSyncState state) => state.Sync?.Status switch
    {
        "pending" or "running" => Phase(state.Sync),
        "already_synced" => "Already in sync", "no_match" => "Doesn't match this video",
        "failed" => "Sync failed", "synced" when !state.Timing.IsIdentity => "Synced " + Describe(state.Timing),
        _ => state.Timing.IsIdentity ? "Original timing" : "Timing adjusted " + Describe(state.Timing)
    };
}

internal enum SubtitleSyncUpdate { Ignored, ReadCurrent, Applied }

// Per-key observations are serialized by the player's subtitle sync gate.
internal class SubtitleSyncObservation
{
    private const string ReadError = "Couldn't check sync status. Reload to try again.";
    private const string DeadlineError = "Sync is taking longer than expected. Reload its status to check again.";
    public SubtitleSyncState State = new();
    public long Revision;
    public DateTimeOffset Started;
    public long PollGeneration { get; private set; }
    public DateTimeOffset? LastPush;
    public bool TimedOut { get; private set; }
    public bool PollStopped => TimedOut || _readFailed;
    private bool _readFailed, _confirmationPending;
    public string? Error, WatchedJobId;

    public void RestartPolling(DateTimeOffset now)
    {
        PollGeneration++;
        Started = now;
        ClearPollingState();
    }

    private void ClearPollingState()
    {
        TimedOut = _readFailed = _confirmationPending = false;
        if (Error is ReadError or DeadlineError) Error = null;
    }

    public bool TryExpire(DateTimeOffset now)
    {
        if (TimedOut || !SubtitleSyncPolicy.InProgress(State.Sync) || now - Started < SubtitleSyncPolicy.PollLifetime) return false;
        TimedOut = true;
        _confirmationPending = false;
        if (Error is null or ReadError) Error = DeadlineError;
        return true;
    }

    // A fresh push only delays fallback. A failed read needs a new confirmation first.
    public bool AwaitingPoll => !TimedOut && (!_readFailed || _confirmationPending) && SubtitleSyncPolicy.InProgress(State.Sync);

    // Checking eligibility must not consume a confirmation while all slots are busy.
    public bool CanPoll(DateTimeOffset now) => AwaitingPoll &&
        now - Started < SubtitleSyncPolicy.PollLifetime &&
        (_confirmationPending || SubtitleSyncPolicy.ShouldPoll(State.Sync, Started, LastPush, now));

    public bool TryBeginPoll(DateTimeOffset now)
    {
        if (!CanPoll(now)) return false;
        _confirmationPending = false;
        return true;
    }

    public SubtitleSyncUpdate Observe(SubtitleSyncState next, bool fromPush)
    {
        if ((fromPush || next.Sync != null) && !SubtitleSyncPolicy.AcceptJob(State.Sync, next.Sync))
            return SubtitleSyncUpdate.Ignored;

        // HTTP and realtime have no common progress sequence. Even a higher
        // percentage can be from the previous track after an HTTP-observed retry.
        if (fromPush && State.Sync is { Status: "running" } current &&
            next.Sync is { Status: "running" } incoming && current.Id == incoming.Id)
        {
            if (!TimedOut) _confirmationPending = true;
            return SubtitleSyncUpdate.ReadCurrent;
        }

        if (State.Sync?.Id != next.Sync?.Id) RestartPolling(DateTimeOffset.UtcNow);
        else if (!SubtitleSyncPolicy.InProgress(next.Sync)) ClearPollingState();
        else if (!fromPush || (!TimedOut && State.Sync?.Status == "pending" && next.Sync?.Status == "running"))
        {
            if (fromPush && _readFailed) _confirmationPending = true;
            _readFailed = false;
            if (Error == ReadError) Error = null;
        }
        if (fromPush) LastPush = DateTimeOffset.UtcNow;
        State = next;
        Revision++;
        return SubtitleSyncUpdate.Applied;
    }

    public bool TryFailRead(SubtitleSyncObservation? current, long sentRevision)
    {
        if (!ReferenceEquals(this, current) || !SubtitleSyncPolicy.CanApplyObservation(sentRevision, Revision)) return false;
        _readFailed = true;
        Error ??= ReadError;
        return true;
    }
}
