using SiloPlayer.Core.Models.LiveTv;

namespace SiloPlayer.Core.Services.LiveTv;

/// <summary>A tune that answered <c>on_air</c>, with the fields that answer always carries.</summary>
/// <param name="MediaItemId">The catalog item the file belongs to; absent from a server that does not name it.</param>
/// <param name="ReceivedAtMs">This device's clock when the answer arrived.</param>
/// <param name="ClockOffsetMs">Server time minus this device's clock at that moment.</param>
public sealed record OnAirTune(long FileId, string? MediaItemId, double StartPositionSeconds, long SlotEndAtMs,
    TvPlayProgram Program, string? LineupRevision, long ReceivedAtMs, long ClockOffsetMs)
{
    /// <summary>Seconds into the file where the channel is at <paramref name="nowMs"/> on this device's clock.</summary>
    public double LivePositionSeconds(long nowMs) => StartPositionSeconds + Math.Max(0, nowMs - ReceivedAtMs) / 1000.0;
}

public abstract record TunerState(string ChannelId);

public sealed record TunerTuning(string ChannelId) : TunerState(ChannelId);

/// <param name="PlayKey">Names one play of one program: it changes exactly when the player must start a new play, and the player hands it back with <see cref="ChannelTuner.ProgramEnded"/>.</param>
public sealed record TunerOnAir(string ChannelId, OnAirTune Tune, string PlayKey) : TunerState(ChannelId);

/// <param name="Between">The file ended before its slot did, rather than the schedule holding nothing the profile may play.</param>
public sealed record TunerUnavailable(string ChannelId, bool Between, long RetryAtMs) : TunerState(ChannelId)
{
    public OnAirTune? EndedTune { get; init; }
}

/// <summary>A live channel: it plays through a live session, not a file. The tuner only says what is on air.</summary>
public sealed record TunerLive(string ChannelId, TvPlayProgram? Program) : TunerState(ChannelId);

/// <summary>The channel is not in the profile's lineup.</summary>
public sealed record TunerNotFound(string ChannelId) : TunerState(ChannelId);

public sealed record TunerError(string ChannelId, Exception Error, long RetryAtMs) : TunerState(ChannelId);

/// <summary>
/// Keeps one channel tuned; the WebUI's <c>channelTuner.ts</c>. It holds no player. The end of a slot
/// and the end of a file both lead to the same tune, asked once: at most one tune is in flight, an
/// answer is applied only by the channel it was asked for, and a file's end counts only for the play
/// it came from. An answer that names the program already playing keeps its play key, so the player
/// is left alone.
/// </summary>
/// <param name="onTuneFailed">A tune failed for another reason than "not found". Also called while a channel still plays, when no state changes: "TV channels are off" has to be heard there too.</param>
public sealed class ChannelTuner(ILiveClock clock, Func<string, CancellationToken, Task<TvPlayTune>> tune, Action<Exception>? onTuneFailed = null)
{
    // The tune after a slot ends waits this long past the boundary, so the server's clock has crossed it too.
    private const long SlotEndSlackMs = 400;
    // A tune that still names a slot this device thinks is over is asked again no sooner than this.
    private const long MinRetuneMs = 1_000;
    // A live channel with no program on air, or a long one, is asked again this often.
    private const long LiveReaskMs = 5 * 60_000;
    private static readonly long[] ErrorRetryMs = [2_000, 5_000, 15_000, 30_000, 60_000];
    // A due time is checked against the wall clock at least this often: a timer does not count the time a device sleeps.
    private const long TimerTickMs = 30_000;
    // Schedule events that arrive within this long are answered by one tune.
    private const long EventSettleMs = 1_500;
    // A file that ends this close to the end of its slot is the ordinary case of a slot as long as its
    // file: the picture holds its last frame until the next program.
    private const long BetweenGraceMs = 5_000 + SlotEndSlackMs;

    /// <summary>The play the tuner last handed to the player.</summary>
    private sealed class Broadcast(string programId, long fileId, string playKey)
    {
        public string ProgramId { get; } = programId;
        public long FileId { get; } = fileId;
        public string PlayKey { get; } = playKey;
        /// <summary>The player reached the end of this play's file.</summary>
        public bool Ended { get; set; }
    }

    private Broadcast? _broadcast;
    private CancellationTokenSource? _abort;
    private bool _asking;
    // Ask once more when the tune in flight lands: something changed after it left.
    private bool _askAgain;
    private IDisposable? _timer;
    private long? _dueAtMs;
    private IDisposable? _eventTimer;
    private int _errorCount;
    private int _playCount;
    // Bumped by Start and Stop; an answer from before it is dropped.
    private long _generation;

    /// <summary>What the channel is; null before <see cref="Start"/> and after <see cref="Stop"/>.</summary>
    public TunerState? State { get; private set; }

    public event Action<TunerState>? Changed;

    /// <summary>Tunes the channel, dropping whatever was tuned before.</summary>
    public void Start(string channelId)
    {
        Reset();
        Set(new TunerTuning(channelId));
        Ask();
    }

    public void Stop()
    {
        Reset();
        State = null;
    }

    /// <summary>Checks the channel again: the window is back, the network is back. Also catches a slot that ended while timers were not running.</summary>
    public void Verify()
    {
        if (State is null or TunerNotFound) return;
        Ask();
    }

    /// <summary>Asks now, whatever is playing: the play the tuner named could not start for good, so the schedule may no longer hold it.</summary>
    public void Recheck()
    {
        if (State is null or TunerNotFound) return;
        if (_asking) _askAgain = true;
        else Ask();
    }

    /// <summary>
    /// The schedule may have changed. Events that arrive close together are answered by one tune, and
    /// none of them cuts a tune in flight short. A schedule rebuild keeps the slot on air, so while a
    /// program plays nothing is asked. A change to the lineup can take the channel itself away, or
    /// bring one back that was gone, and is always asked about.
    /// </summary>
    public void ScheduleMayHaveChanged(bool lineupChanged)
    {
        if (State == null) return;
        if (State is TunerNotFound && !lineupChanged) return;
        if (State is TunerOnAir && _broadcast is { Ended: false } && !lineupChanged) return;
        if (_eventTimer != null) return;
        // The tune at the end of the slot is about to ask anyway.
        if (_dueAtMs is { } due && due - clock.NowMs <= EventSettleMs) return;
        _eventTimer = clock.After(EventSettleMs, () =>
        {
            _eventTimer = null;
            if (_asking) _askAgain = true;
            else Ask();
        });
    }

    /// <summary>The player reached the end of the file of the play named <paramref name="playKey"/>.</summary>
    public void ProgramEnded(string playKey)
    {
        // An end that outlived its program says nothing about this one.
        if (State is not TunerOnAir state || _broadcast is not { Ended: false } broadcast || broadcast.PlayKey != playKey) return;
        broadcast.Ended = true;
        // The tune in flight decides what follows.
        if (_asking) return;
        var slotEndsAtMs = SlotEndsAt(state.Tune);
        var now = clock.NowMs;
        if (now >= slotEndsAtMs)
        {
            Ask();
            return;
        }
        // The tune already due at the end of the slot is moments away.
        if (slotEndsAtMs - now <= BetweenGraceMs) return;
        // The file is shorter than its slot. The tune already due at the slot's end brings the next program.
        Set(new TunerUnavailable(state.ChannelId, Between: true, slotEndsAtMs) { EndedTune = state.Tune });
        Schedule(slotEndsAtMs);
    }

    private void Reset()
    {
        _generation++;
        _abort?.Cancel();
        _abort = null;
        _asking = false;
        _askAgain = false;
        _broadcast = null;
        _errorCount = 0;
        ClearTimer();
        _eventTimer?.Dispose();
        _eventTimer = null;
    }

    private void Set(TunerState state)
    {
        State = state;
        Changed?.Invoke(state);
    }

    private void ClearTimer()
    {
        _timer?.Dispose();
        _timer = null;
        _dueAtMs = null;
    }

    /// <summary>Asks again at <paramref name="atMs"/> on this device's clock, however long the device sleeps before then.</summary>
    private void Schedule(long atMs)
    {
        ClearTimer();
        _dueAtMs = atMs;
        ArmTimer(atMs);
    }

    private void ArmTimer(long dueAtMs)
        => _timer = clock.After(Math.Min(TimerTickMs, Math.Max(0, dueAtMs - clock.NowMs)), () =>
        {
            _timer = null;
            if (clock.NowMs < dueAtMs) ArmTimer(dueAtMs);
            else Ask();
        });

    /// <summary>Sends one tune, unless one is already on its way.</summary>
    private void Ask()
    {
        if (State is not { ChannelId: var channelId } || _asking) return;
        _asking = true;
        ClearTimer();
        var generation = _generation;
        var abort = _abort = new CancellationTokenSource();
        void Settled(Action apply)
        {
            if (generation != _generation) return;
            _asking = false;
            _abort = null;
            apply();
            // What the answer set off may have tuned another channel.
            if (generation != _generation || !_askAgain) return;
            _askAgain = false;
            Ask();
        }
        clock.Observe(() => tune(channelId, abort.Token),
            answer => Settled(() => ApplyAnswer(channelId, answer)),
            error => Settled(() => ApplyFailure(channelId, error)));
    }

    private void ApplyFailure(string channelId, Exception error)
    {
        if (LiveSessionRules.IsProblem(error, "not_found"))
        {
            _broadcast = null;
            Set(new TunerNotFound(channelId));
            return;
        }
        var generation = _generation;
        onTuneFailed?.Invoke(error);
        if (generation != _generation) return;
        var retryAtMs = clock.NowMs + ErrorRetryMs[Math.Min(_errorCount, ErrorRetryMs.Length - 1)];
        _errorCount++;
        // A failed re-tune leaves a program that is still playing alone. A live channel's picture is its
        // session's, which goes on by itself.
        var playing = State is TunerLive || (State is TunerOnAir && _broadcast is { Ended: false });
        if (!playing) Set(new TunerError(channelId, error, retryAtMs));
        if (generation == _generation) Schedule(retryAtMs);
    }

    private void ApplyAnswer(string channelId, TvPlayTune answer)
    {
        _errorCount = 0;
        var now = clock.NowMs;
        var generation = _generation;
        void Show(TunerState state, long askAtMs)
        {
            Set(state);
            if (generation == _generation) Schedule(askAtMs);
        }
        if (answer.Status == "session_required")
        {
            // Asked again when the program on air ends, so the header follows the guide. How long it
            // still runs is by the server's own clock: the device's may be minutes off, and a program
            // that looks over would be asked about every second.
            var askInMs = answer.Program is { } program && answer.ServerTime != default
                ? Math.Min(Math.Max(program.EndAt.ToUnixTimeMilliseconds() - answer.ServerTime.ToUnixTimeMilliseconds(), MinRetuneMs), LiveReaskMs)
                : LiveReaskMs;
            _broadcast = null;
            Show(new TunerLive(channelId, answer.Program), now + askInMs);
            return;
        }
        if (OnAirFrom(answer, now) is not { } onAir)
        {
            var retryAtMs = now + (long)(Math.Clamp(answer.RetryAfterSeconds ?? 300, 1, 300) * 1000);
            _broadcast = null;
            Show(new TunerUnavailable(channelId, Between: false, retryAtMs), retryAtMs);
            return;
        }
        var nextAskAtMs = Math.Max(SlotEndsAt(onAir), now + MinRetuneMs);
        var same = _broadcast is { } current && current.ProgramId == onAir.Program.Id && current.FileId == onAir.FileId;
        if (same && _broadcast!.Ended)
        {
            // The file is over and the schedule still names it: nothing plays until the slot ends.
            Show(new TunerUnavailable(channelId, Between: true, nextAskAtMs) { EndedTune = onAir }, nextAskAtMs);
            return;
        }
        if (!same) _broadcast = new(onAir.Program.Id, onAir.FileId, $"tv:{channelId}:{onAir.Program.Id}:{++_playCount}");
        Show(new TunerOnAir(channelId, onAir, _broadcast!.PlayKey), nextAskAtMs);
    }

    private static OnAirTune? OnAirFrom(TvPlayTune answer, long receivedAtMs)
    {
        if (answer.Status != "on_air" || answer.Program == null || answer.SlotEndAt is not { } slotEnd) return null;
        if (!long.TryParse(answer.FileId, System.Globalization.CultureInfo.InvariantCulture, out var fileId) || fileId <= 0) return null;
        return new(fileId, answer.MediaItemId, answer.StartPositionSeconds ?? 0, slotEnd.ToUnixTimeMilliseconds(), answer.Program,
            answer.LineupRevision, receivedAtMs, answer.ServerTime == default ? 0 : answer.ServerTime.ToUnixTimeMilliseconds() - receivedAtMs);
    }

    /// <summary>When the tuned slot is over, on this device's clock, with the slack added.</summary>
    private static long SlotEndsAt(OnAirTune tune) => tune.SlotEndAtMs - tune.ClockOffsetMs + SlotEndSlackMs;
}
