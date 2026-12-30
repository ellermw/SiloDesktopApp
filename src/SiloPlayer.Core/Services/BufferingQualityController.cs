using System.Globalization;
using SiloPlayer.Core.Models.Playback;

namespace SiloPlayer.Core.Services;

public sealed record BufferingQualityPlan(string PlanId, string AdoptionId, string Quality,
    string ActiveQuality, int DeliveredKbps, IReadOnlyList<PlaybackQualityV3> Qualities,
    bool ReductionUnavailable = false);
public sealed record BufferingObservation(long AtMs, bool Waiting, bool Paused, bool Seeking,
    bool Outage, bool WatchParty, double BufferedSeconds, int? MeasuredKbps, bool Obscured = false,
    bool HasOutput = true, bool Ended = false, bool TransportTrouble = false, double? PositionSeconds = null);
public sealed record BufferingQualityAction(string Kind, PlaybackBufferingReplan? Replan = null);
public sealed class BufferingPlanSummary
{
    public long PlayedMs { get; set; }
    public int StallCount { get; set; }
    public long StallTotalMs { get; set; }
    public long StallLongestMs { get; set; }
    public string BufferingMode { get; set; } = "always";
    public string BufferingAction { get; set; } = "none";
    public int? ThroughputKbps { get; set; }
    public long CleanPlayedMs { get; internal set; }
    internal BufferingPlanSummary Snapshot() => (BufferingPlanSummary)MemberwiseClone();
    internal void RecordStall(long duration, bool count)
    {
        StallTotalMs += duration;
        StallLongestMs = Math.Max(StallLongestMs, duration);
        if (count && duration >= 1_000) StallCount++;
    }
    public IReadOnlyDictionary<string, string> Diagnostics(int deliveredKbps, bool recoveryEnabled = false, int? headroomKbps = null)
    {
        var diagnostics = new Dictionary<string, string>
        {
            ["played_ms"] = PlayedMs.ToString(CultureInfo.InvariantCulture),
            ["stall_count"] = StallCount.ToString(CultureInfo.InvariantCulture),
            ["stall_total_ms"] = StallTotalMs.ToString(CultureInfo.InvariantCulture),
            ["stall_longest_ms"] = StallLongestMs.ToString(CultureInfo.InvariantCulture),
            ["delivered_kbps"] = deliveredKbps.ToString(CultureInfo.InvariantCulture),
            ["buffering_mode"] = BufferingMode, ["buffering_action"] = BufferingAction,
        };
        if (ThroughputKbps is int rate) diagnostics["throughput_kbps"] = rate.ToString(CultureInfo.InvariantCulture);
        if (recoveryEnabled)
        {
            diagnostics["clean_played_ms"] = CleanPlayedMs.ToString(CultureInfo.InvariantCulture);
            if (CleanPlayedMs >= MediaRecoveryMeter.MinimumCleanPlayedMs && headroomKbps is int headroom)
                diagnostics["headroom_kbps"] = headroom.ToString(CultureInfo.InvariantCulture);
        }
        return diagnostics;
    }
}

/// <summary>Replayable native adapter of official buffering-quality v1. Owns no player or timers.</summary>
public sealed class BufferingQualityController(string mode, Action? onCleanWindowRestart = null)
{
    public string Mode { get; set; } = NormalizeMode(mode);
    public static string NormalizeMode(string? mode) => mode is "ask" or "never" ? mode : "always";
    public string? Pill { get; private set; }
    public long PillRemainingMs { get; private set; }
    public int? KeptEstimateKbps { get; private set; }
    public BufferingPlanSummary Summary { get; private set; } = new();
    public BufferingQualityPlan? Plan { get; private set; }
    private long _last, _grace, _blocked, _reoffer;
    private long? _stall, _pendingAt;
    private bool _played, _answered, _paused, _waiting, _outage, _room, _rendererWait;
    private long _pendingBitrate;
    private bool _pendingUndo, _pendingRestore;
    private bool _cantLowerShown;
    private BufferingObservation? _lastObservation;
    private string? _lastQuality;
    private long? _outageEndedAt;
    private int? _candidateThroughputKbps, _stallThroughputKbps, _promptThroughputKbps;
    private enum RecoveryWait { None, Renderer, Data, Excluded }
    private RecoveryWait _cleanWait;
    private readonly Queue<BufferingObservation> _pendingWatchdogs = new();
    private readonly Queue<BufferingObservation> _pendingTransitions = new();
    private bool _rendererSilent;
    private double? _cleanPosition;
    private long _cleanPositionAt, _rendererDeadline;
    private long _cleanAt, _startupGrace;
    private long? _cleanStallAt;
    private bool _cleanPlaying, _cleanPaused, _cleanOutage;
    private bool _summaryEnded;
    private readonly Queue<(long Ended, bool IsLong, int? ThroughputKbps)> _stalls = new();
    public void Adopt(BufferingQualityPlan plan, long atMs)
    {
        if (plan.AdoptionId == Plan?.AdoptionId) return;
        var pending = _pendingAt != null;
        if (!pending && _lastQuality != plan.Quality) { _answered = false; KeptEstimateKbps = null; }
        _lastQuality = plan.Quality;
        Plan = plan; Summary = new() { BufferingMode = Mode };
        _summaryEnded = false;
        _cleanAt = atMs;
        _cleanWait = RecoveryWait.None;
        _pendingWatchdogs.Clear();
        _pendingTransitions.Clear();
        _rendererSilent = false;
        _cleanPosition = null;
        _cleanStallAt = null;
        _cleanPlaying = _cleanPaused = _cleanOutage = false;
        RestartCleanWindow();
        _last = atMs; _grace = _startupGrace = atMs + 10000; _lastObservation = null;
        _paused = _waiting = _rendererWait = false; Pill = null; _blocked = 0;
        ResetHistory(atMs);
        if (pending && !_pendingRestore)
        {
            if (plan.DeliveredKbps >= _pendingBitrate || plan.ReductionUnavailable)
            { Summary.BufferingAction = "cant_lower"; _blocked = atMs + 300000; Pill = "cant_lower"; PillRemainingMs = 15000; }
            else if (_pendingUndo) { Pill = "undo"; PillRemainingMs = 15000; }
            else { Pill = "lowered"; PillRemainingMs = 15000; }
        }
        _pendingAt = null;
    }
    public BufferingQualityAction? Observe(BufferingObservation sample, bool cacheTransitionPending = false,
        bool qualityPositionJump = false)
    {
        RecordRecovery(sample, native: false, cacheTransitionPending);
        // Native transitions may already have accounted for this jump on the recovery clock.
        if (qualityPositionJump) sample = sample with { Seeking = true };
        var previous = _lastObservation;
        _lastObservation = sample;
        var now = sample.AtMs; var delta = Math.Max(0, now - _last); _last = now;
        var skipMeasurement = sample.Seeking || !double.IsFinite(sample.BufferedSeconds);
        if (_outage && !sample.Paused && !skipMeasurement && !sample.Outage && !sample.WatchParty)
        { _grace = Math.Max(_grace, now + 6000); _outageEndedAt = now; _outage = false; }
        Summary.BufferingMode = Mode;
        if (!_paused && !_waiting && _played) Summary.PlayedMs += delta;
        var measured = ValidThroughput(sample.MeasuredKbps);
        if (measured != null && !sample.Paused && !skipMeasurement && !sample.Outage)
            Summary.ThroughputKbps = measured;
        if (Pill != null && !sample.Paused && !sample.Obscured)
        {
            PillRemainingMs -= delta;
            if (PillRemainingMs <= 0)
            {
                if (Pill == "prompt") { Summary.BufferingAction = "timed_out"; _reoffer = now + 105000; ResetHistory(now); }
                Pill = null;
            }
        }
        if (_pendingAt is long sent && now - sent >= 60000) { _pendingAt = null; ResetHistory(now); }
        if (_room != sample.WatchParty)
        {
            _room = sample.WatchParty; ResetHistory(now); Pill = null; _pendingAt = null;
            if (_room) { KeptEstimateKbps = null; Summary.BufferingAction = "none"; }
        }
        _paused = sample.Paused;
        if (sample.Paused || skipMeasurement || sample.Outage || sample.WatchParty)
        {
            FinishStall(now, false);
            _waiting = false;
            _outage = sample.Outage;
            return null;
        }
        if (sample.Waiting)
        {
            if (sample.BufferedSeconds >= 5 || (!_waiting && sample.BufferedSeconds > 1))
            {
                FinishStall(now, false);
                _rendererWait = true;
            }
            if (_rendererWait && sample.BufferedSeconds <= 1) _rendererWait = false;
            if (!_rendererWait)
            {
                _stall ??= Math.Max(now, _grace);
                // Both edges of a burst can include silence. Only trust a waiting
                // interval with valid rates on both sides in this stall.
                if (measured != null && previous is { Waiting: true } && previous.AtMs >= _stall &&
                    previous.AtMs < now && ValidThroughput(previous.MeasuredKbps) != null)
                {
                    if (_candidateThroughputKbps is int confirmed) _stallThroughputKbps = confirmed;
                    _candidateThroughputKbps = measured;
                }
                else _candidateThroughputKbps = null;
            }
            _waiting = true;
        }
        else
        {
            // A fast resume can follow a partly silent burst, so only a slow resume confirms the last waiting interval.
            if (measured < Plan?.DeliveredKbps && previous is { Waiting: true } && previous.AtMs < now &&
                _candidateThroughputKbps is int confirmed) _stallThroughputKbps = confirmed;
            FinishStall(now, true); _waiting = _rendererWait = false; _played = true;
        }
        while (_stalls.TryPeek(out var ended) && now - ended.Ended >= 120000) _stalls.Dequeue();
        if (Plan == null || _room || _answered || _pendingAt != null || Pill != null || now < _blocked ||
            (!_played && (sample.MeasuredKbps == null || sample.MeasuredKbps >= Plan.DeliveredKbps))) return null;
        var longStall = _stall is long start && now - start >= 6000;
        if (!longStall && _stalls.Count < 2 && !(_stalls.TryPeek(out var only) && only.IsLong)) return null;
        if (Mode == "never") { Summary.BufferingAction = "ignored"; return null; }
        if (LowerRung() == null || (Plan.Quality == "auto" && Plan.DeliveredKbps * 7 / 10 < 100))
        { _blocked = now + 300000; Summary.BufferingAction = "cant_lower"; if (_cantLowerShown) return null; _cantLowerShown = true; return new("cant_lower"); }
        // A long stall stands on its own. For short stalls use the last valid rate in
        // the counted window, not the playback sample that ended the wait.
        var throughput = longStall ? _stallThroughputKbps
            : _stalls.LastOrDefault(s => s.IsLong || s.ThroughputKbps != null).ThroughputKbps;
        if (Mode == "always" && Plan.Quality == "auto") return Lower(now, true, throughput);
        if (now < _reoffer) return null;
        _promptThroughputKbps = throughput;
        Pill = "prompt"; PillRemainingMs = 15000; return new("prompt");
    }
    public BufferingQualityAction? Accept(long now) => Pill == "prompt" ? Lower(now, false, _promptThroughputKbps) : null;
    public void Keep() { if (Pill == "prompt") { _answered = true; Summary.BufferingAction = "kept"; } Pill = null; }
    public BufferingQualityAction? Restore(long now)
    {
        if (Pill != "undo" || Plan == null) return null;
        Pill = null; _answered = true; KeptEstimateKbps = null; Summary.BufferingAction = "restored";
        _pendingAt = now; _pendingRestore = true;
        return new("replan", new("auto", LearnedLimit: "clear"));
    }
    public void QualityPicked() { Pill = null; _answered = false; KeptEstimateKbps = null; _pendingAt = null; ResetHistory(_last); }
    public BufferingQualityAction? StartDeadlinePassed(long now)
    {
        if (Plan?.Quality != "auto" || Mode != "always" || _answered || _pendingAt != null || _room || now < _blocked ||
            (_outageEndedAt is long recovered && now - recovered < 6000) ||
            _lastObservation is not { Paused:false, Seeking:false, Outage:false, WatchParty:false, MeasuredKbps: int rate } || rate >= Plan.DeliveredKbps || LowerRung() == null) return null;
        return Lower(now, true, _stallThroughputKbps);
    }
    public void ReplanFailed(bool unsent) { if (unsent) { _pendingAt = null; KeptEstimateKbps = null; } }
    // Native cache transitions and the watchdog share one clock and one set of
    // exclusions. Room playback tracks recovery but never triggers a quality action.
    public void ObserveRecovery(BufferingObservation sample, bool watchdogPending = false)
        => RecordRecovery(sample, native: true, watchdogPending);

    private void RecordRecovery(BufferingObservation sample, bool native, bool otherReadPending)
    {
        if (Plan == null || _summaryEnded || sample.AtMs < _cleanAt) return;
        if (!otherReadPending && _pendingTransitions.Count == 0 && _pendingWatchdogs.Count == 0)
        {
            ApplyRecovery(sample);
            return;
        }
        (native ? _pendingTransitions : _pendingWatchdogs).Enqueue(sample);
        if (!otherReadPending) FlushPendingRecovery();
    }

    // Each producer is serial, but either mpv read can finish first. Native events
    // own wait boundaries; a watchdog can supply a transient seek on either side
    // of the start, or update a still-waiting renderer before its resume.
    public void FlushPendingRecovery()
    {
        bool? waiting = null;
        while (_pendingTransitions.TryDequeue(out var transition))
        {
            waiting = transition.Waiting;
            while (_pendingWatchdogs.TryPeek(out var tick) && tick.AtMs <= transition.AtMs)
            {
                _pendingWatchdogs.Dequeue();
                if (tick.AtMs < _cleanAt) continue;
                if (!transition.Waiting && tick.Waiting) ApplyRecovery(tick);
                else if (transition.Waiting && tick.Seeking && !tick.Ended)
                    transition = transition with { Seeking = true };
            }
            if (transition.Waiting && _pendingWatchdogs.TryPeek(out var next) && next.Seeking && !next.Ended &&
                (!_pendingTransitions.TryPeek(out var resume) || next.AtMs < resume.AtMs || (next.AtMs == resume.AtMs && next.Waiting)))
                transition = transition with { Seeking = true };
            ApplyRecovery(transition);
        }
        // A tick after a resume cannot supply silence for the wait that ended.
        while (_pendingWatchdogs.TryDequeue(out var remaining))
            if (waiting == null || (waiting.Value && remaining.Waiting)) ApplyRecovery(remaining);
    }

    private void ApplyRecovery(BufferingObservation sample)
    {
        var now = sample.AtMs;
        if (Plan == null || _summaryEnded || now < _cleanAt) return;
        AdvanceCleanTime(now);
        var seeking = sample.Seeking;
        if (sample.PositionSeconds is double position)
        {
            seeking |= NativeBufferingSignalPolicy.IsPositionJump(_cleanPosition, _cleanPositionAt, position, now);
            _cleanPosition = position;
            _cleanPositionAt = now;
        }
        // A full cache can go silent normally. Seek and ample-buffer waits
        // stay excluded until playback resumes, even if mpv clears Seeking.
        if (!sample.Waiting || sample.Ended || sample.Paused) _cleanWait = RecoveryWait.None;
        else if (seeking) _cleanWait = RecoveryWait.Excluded;
        else if (double.IsFinite(sample.BufferedSeconds) && _cleanWait != RecoveryWait.Excluded)
        {
            if (sample.BufferedSeconds >= 5) _cleanWait = RecoveryWait.Excluded;
            else if (sample.BufferedSeconds <= 1) _cleanWait = RecoveryWait.Data;
            // mpv's cache-pause-wait is two seconds. Only time spent below it qualifies.
            else if (_cleanWait == RecoveryWait.Renderer && sample.BufferedSeconds >= 2)
                _cleanWait = RecoveryWait.None;
            else if (_cleanWait == RecoveryWait.None && sample.BufferedSeconds < 2)
            {
                _cleanWait = RecoveryWait.Renderer;
                _rendererDeadline = now + 3_000;
            }
        }
        _rendererSilent = _cleanWait == RecoveryWait.Renderer && sample.Outage;
        if (!sample.Ended)
        {
            SetRecoveryPaused(sample.Paused, now);
            UpdateRecoveryTrouble(sample.TransportTrouble || (sample.Outage && _cleanWait == RecoveryWait.Data));
        }
        _cleanPlaying = sample.HasOutput && !sample.Waiting && !sample.Paused && !sample.Ended;
        if (sample.Ended || sample.Paused || seeking || _cleanOutage)
            _cleanStallAt = null;
        else if (!sample.Waiting) FinishRecoveryStall(now, count: true);
        else if (_cleanWait != RecoveryWait.Data) _cleanStallAt = null;
        // The post-outage quality cooldown does not extend startup grace.
        else _cleanStallAt ??= Math.Max(now, _startupGrace);
    }
    public void ReportRecoveryMediaTrouble(long now)
    {
        if (Plan == null || _summaryEnded) return;
        AdvanceCleanTime(now);
        _cleanStallAt = null;
        RestartCleanWindow();
    }
    public void SetRecoveryPaused(bool paused, long now)
    {
        if (Plan == null || _summaryEnded || _cleanPaused == paused) return;
        AdvanceCleanTime(now);
        _cleanPaused = paused;
        _cleanPlaying = false;
        if (paused) { _cleanStallAt = null; _cleanWait = RecoveryWait.None; _rendererSilent = false; }
        RestartCleanWindow();
    }
    public void SetRecoveryTrouble(bool outage, long now)
    {
        if (Plan == null || _summaryEnded || now < _cleanAt) return;
        AdvanceCleanTime(now);
        if (!outage) _rendererSilent = false;
        UpdateRecoveryTrouble(outage);
    }
    private void UpdateRecoveryTrouble(bool outage)
    {
        if (_cleanOutage == outage) return;
        _cleanOutage = outage;
        if (!outage) return;
        _cleanStallAt = null;
        RestartCleanWindow();
    }
    public void SetRecoveryPlaying(long now)
    {
        if (Plan == null || _summaryEnded || _cleanPaused || now < _cleanAt) return;
        if (_pendingTransitions.Count != 0 || _pendingWatchdogs.Count != 0)
        {
            ObserveRecovery(new(now, false, false, false, false, false, 0, null),
                watchdogPending: _pendingTransitions.Count != 0);
            return;
        }
        AdvanceCleanTime(now);
        _cleanWait = RecoveryWait.None;
        _rendererSilent = _cleanOutage = false;
        FinishRecoveryStall(now, count: true);
        _cleanPlaying = true;
    }
    // A replacement START can be refused. Report once, without splitting an
    // in-progress stall or retiring the outgoing plan's controls and history.
    public BufferingPlanSummary? EndSummary(long now, bool ended = false)
    {
        if (Plan == null || _summaryEnded) return null;
        FlushPendingRecovery();
        _summaryEnded = true;
        AdvanceCleanTime(now);
        FinishRecoveryStall(now, count: !ended);
        var snapshot = Summary.Snapshot();
        if (_stall is long start) snapshot.RecordStall(Math.Max(0, now - start), count: true);
        return snapshot;
    }
    public BufferingPlanSummary Stop(long now, bool ended = false)
    {
        Summary = EndSummary(now, ended) ?? Summary;
        _stall = null;
        _cleanPlaying = false;
        Plan = null;
        Pill = null;
        return Summary;
    }
    private void AdvanceCleanTime(long now)
    {
        // A resume or summary can be the first sample after the renderer deadline.
        if (_cleanWait == RecoveryWait.Renderer && now >= _rendererDeadline)
        {
            _cleanWait = RecoveryWait.Data;
            if (_rendererSilent) UpdateRecoveryTrouble(true);
            _rendererSilent = false;
            if (!_cleanOutage) _cleanStallAt = Math.Max(_rendererDeadline, _startupGrace);
        }
        if (_cleanPlaying) Summary.CleanPlayedMs += Math.Max(0, now - _cleanAt);
        _cleanAt = Math.Max(now, _cleanAt);
    }
    private void RestartCleanWindow()
    {
        Summary.CleanPlayedMs = 0;
        onCleanWindowRestart?.Invoke();
    }
    private PlaybackQualityV3? LowerRung()
    {
        var named = Plan?.Qualities.FirstOrDefault(q => q.Label == Plan.ActiveQuality)?.BitrateKbps;
        var ceiling = Math.Min(named is > 0 ? named.Value : int.MaxValue, Plan?.DeliveredKbps ?? 0);
        return Plan?.Qualities.Where(q => !q.PreservesSource && q.BitrateKbps > 0 && q.BitrateKbps < ceiling).OrderByDescending(q => q.BitrateKbps).FirstOrDefault();
    }
    private static int? ValidThroughput(int? rate) => rate is >= 100 and <= 1000000 ? rate : null;
    private BufferingQualityAction? Lower(long now, bool undo, int? throughputKbps)
    {
        var rung = LowerRung(); if (Plan == null || rung == null) return null;
        Pill = null; _pendingAt = now; _pendingBitrate = Plan.DeliveredKbps; _pendingUndo = undo; _pendingRestore = false;
        Summary.BufferingAction = undo ? "lowered" : "accepted";
        if (Plan.Quality != "auto") return new("replan", new(rung.Label));
        KeptEstimateKbps = Plan.DeliveredKbps * 7 / 10;
        // Only media that arrived more slowly than it plays shows a slow link, and teaches the server a limit for this device. Without that the stall
        // may have been the server's: the server plans under the estimate and learns nothing (official #6921).
        return throughputKbps is int arrived && arrived < Plan.DeliveredKbps
            ? new("replan", new("auto", KeptEstimateKbps, "observed_rebuffer", arrived))
            : new("replan", new("auto", KeptEstimateKbps));
    }
    private void ResetHistory(long now)
    {
        _stalls.Clear();
        _candidateThroughputKbps = _stallThroughputKbps = null;
        _stall = _waiting ? Math.Max(now, _grace) : null;
    }
    private void FinishStall(long now, bool count)
    {
        if (_stall is not long start) return;
        var duration = Math.Max(0, now - start);
        Summary.RecordStall(duration, count);
        if (duration >= 1000 && count) _stalls.Enqueue((now, duration >= 6000, _stallThroughputKbps));
        _candidateThroughputKbps = _stallThroughputKbps = null;
        _stall = null;
    }
    private void FinishRecoveryStall(long now, bool count)
    {
        if (now < _cleanAt) return;
        if (count && _cleanStallAt is long began && now - began >= 1_000) RestartCleanWindow();
        _cleanStallAt = null;
    }
}
