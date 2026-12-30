using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.LiveTv;
using static SiloPlayer.Core.Services.LiveTv.LiveSessionRules;

namespace SiloPlayer.Core.Services.LiveTv;

/// <summary>
/// One player's live channel session, from the press on a channel to the stop. A live channel plays
/// through a session the server makes: the player starts one, waits until it is ready, plays the
/// address it is given, says it is still watching, and stops it when it leaves. This is that life,
/// with no drawing and no player in it. It follows the WebUI's <c>liveSession.ts</c> rule by rule:
/// <list type="bullet">
/// <item>Every start the viewer makes has a new attempt id. The same id is sent again only to repeat
/// a start that got no answer, for ten minutes, further apart each time.</item>
/// <item>The address is handed out only once the session is ready.</item>
/// <item>Going to another channel releases the source as soon as the server supports it. Otherwise
/// the start names the session to replace and keeps it alive until the new one is ready. In either
/// case, a refusal names the channel to go back to.</item>
/// <item>A pick never waits for the one before. A start the viewer moved on from is let go, and what
/// it made is stopped when it answers. So every start ends adopted, replaced or stopped, and none is
/// left holding a stream nobody watches.</item>
/// <item>An answer counts only for the start or the session it was asked of.</item>
/// <item>Nothing is asked in a loop: every retry waits longer than the one before, as long as the
/// server says, and stops after a bound.</item>
/// <item>A paused picture whose session ends, or whose player fails, rests as it is until Play.</item>
/// </list>
/// Everything runs on the clock's thread.
/// </summary>
public sealed class LiveSessionController
{
    private enum Wait { Retry, Poll, Recover, Away, Settle }

    /// <summary>A session this player has on the server.</summary>
    private sealed class Held(string channelId, TvPlaySession session, bool hevc, long sinceMs)
    {
        public string ChannelId { get; } = channelId;
        public TvPlaySession Session { get; set; } = session;
        /// <summary>Its start said that the player takes HEVC.</summary>
        public bool Hevc { get; } = hevc;
        /// <summary>When its start answered: a channel's time to become ready counts from here.</summary>
        public long SinceMs { get; set; } = sinceMs;
        public IDisposable? Heartbeat { get; set; }
        public TvPlayStalls Stalls { get; set; }
        // Ended answers can omit the delivery. Remember what actually played.
        public bool Direct { get; set; } = session.IsDirect;
        public CancellationTokenSource? Reading { get; set; }
        public bool RefusesHeld { get; set; }
        public long RetryAtMs { get; set; }
        public bool NotHeld { get; set; }
        /// <summary>It may have ended, or its player failed, since it was last read: read before it is loaded again.</summary>
        public bool Suspect { get; set; }
        /// <summary>A start the viewer moved on from named it as the one to replace and may still end it: going back to its channel is a start.</summary>
        public bool Promised { get; set; }
    }

    /// <summary>
    /// One start. A request of it that got no answer may have landed all the same, so it is sent again
    /// exactly as it was: the server answers the session the first one made.
    /// </summary>
    private sealed class Flight(string channelId, string attemptId, string? replaceSessionId, Task<IReadOnlyDictionary<string, object?>> capabilities)
    {
        public string ChannelId { get; } = channelId;
        public string AttemptId { get; } = attemptId;
        public string? ReplaceSessionId { get; } = replaceSessionId;
        /// <summary>Asked once: a repeat has to say the same.</summary>
        public Task<IReadOnlyDictionary<string, object?>> Capabilities { get; } = capabilities;
        public bool Hevc { get; set; }
        public bool Direct { get; set; }
        /// <summary>How many requests went out: only one that did can have made a session.</summary>
        public int Requests { get; set; }
        /// <summary>Requests in a row with no answer, for the wait before the next.</summary>
        public int Lost { get; set; }
        public long? LostSinceMs { get; set; }
        /// <summary>The start has been settled or let go; a later answer belongs to nobody.</summary>
        public bool Over { get; set; }
    }

    private readonly LiveSessionDeps _deps;
    private readonly ILiveClock _clock;
    // One per player, kept for the player's life: a session is replaced only by its own player.
    private readonly string _playerInstanceId;
    /// <summary>The session with the picture, or that had it last: the channel a refused change goes back to, also when the server has ended the session for it.</summary>
    private Held? _held;
    /// <summary>The session of the channel the viewer is on that is not ready yet, on top of <see cref="_held"/>.</summary>
    private Held? _opening;
    /// <summary>The session of a channel the viewer has moved on from before it was ready, until the next start has answered.</summary>
    private string? _unfinishedId;
    /// <summary>The start on its way, for the channel the viewer is on.</summary>
    private Flight? _flight;
    /// <summary>The channel the viewer is on; null after <see cref="Leave"/>.</summary>
    private string? _target;
    /// <summary>Bumped by every change of target, so a poll or a retry of an earlier one is dropped.</summary>
    private long _generation;
    /// <summary>When the viewer last picked a channel: picks close together settle on the last.</summary>
    private long? _pickedAtMs;
    private bool _paused;
    /// <summary>Sound or picture has been running here, and the viewer has not paused it since.</summary>
    private bool _running;
    private readonly Dictionary<Wait, IDisposable> _timers = [];
    /// <summary>What a retry that is waiting will do, to do it sooner when the network is back.</summary>
    private readonly Dictionary<Wait, (Action Run, long NotBeforeMs)> _waiting = [];
    private int _unavailableFailures;
    private long? _unavailableSinceMs;
    private int _restarts;
    private bool _askedInstallation;
    private int _playerFailures;
    private long? _playerFailingSinceMs;
    private int _loads;
    // A direct failure lasts for this selection, including automatic restarts and the viewer's Retry.
    private bool _withoutDirect;
    private Task _releasing = Task.CompletedTask;

    public LiveSessionController(LiveSessionDeps deps, ILiveClock clock)
    {
        _deps = deps;
        _clock = clock;
        _playerInstanceId = deps.NewId();
    }

    public LiveState State { get; private set; } = new LiveIdle();

    public event Action<LiveState>? Changed;

    /// <summary>The viewer is on this live channel: go on with the session held for it, or start one.</summary>
    public void Watch(string channelId)
    {
        // Back on a channel that says what it is: nothing is waiting to be given up.
        Clear(Wait.Away);
        if (_target == channelId && State is not LiveIdle &&
            !(State is LivePlaying && _held?.Session.HasEnded == true)) return;
        ReleaseForChange(channelId);
        _withoutDirect = false;
        var now = _clock.NowMs;
        // Close on the heels of a pick that has not been answered: more may follow.
        var quick = (_flight != null || _opening != null || _timers.ContainsKey(Wait.Settle))
            && now - _pickedAtMs < QuickPickMs;
        _pickedAtMs = now;
        LetGo();
        Retarget(channelId);
        if (Resume(channelId)) return;
        // The server ends an unfinished start itself when this player's next one arrives. It is
        // stopped only after that, so the next waits for nothing.
        _unfinishedId = _opening?.Session.Id ?? _unfinishedId;
        Drop(_opening);
        _opening = null;
        if (!quick)
        {
            Begin(channelId);
            return;
        }
        Set(new LiveStarting(channelId, now));
        _timers[Wait.Settle] = _clock.After(QuickPickMs, () =>
        {
            _timers.Remove(Wait.Settle);
            Begin(channelId);
        });
    }

    /// <summary>
    /// The viewer is on a channel that has not said yet whether it is a live one (its tune is on its
    /// way, or keeps failing). The session of the channel they left is kept for the switch that may
    /// follow, but not for good.
    /// </summary>
    public void Unsettled(string channelId)
    {
        if (_target == channelId)
        {
            // Back on the channel that is playing, whose own re-check is pending.
            Clear(Wait.Away);
            return;
        }
        if (_target == null) return;
        ReleaseForChange(channelId);
        // Nothing to keep: a channel that was refused is not tried again behind the viewer's back.
        if (Kept != null || State is LivePlaying || _opening != null || _flight != null) LeaveLater();
        else Leave();
    }

    /// <summary>The picture is gone already. Let the provider see the disconnect while the next tune settles.</summary>
    private void ReleaseForChange(string channelId)
    {
        if (Kept is not { } held || held.ChannelId == channelId || (!held.Direct && !_deps.Capabilities.SupportsDirect)) return;
        Drop(held);
        Clear(Wait.Recover);
        if (_opening == null) Clear(Wait.Poll);
        held.Session = held.Session with { State = TvPlaySessionStates.Ended, EndReason = "stopped" };
        _releasing = StopAsync(held.Session.Id, release: true);
    }

    private void LeaveLater()
    {
        if (_timers.ContainsKey(Wait.Away)) return;
        _timers[Wait.Away] = _clock.After(LeftBehindMs, () =>
        {
            _timers.Remove(Wait.Away);
            Leave();
        });
    }

    /// <summary>Tries the channel again after a refusal or an end, or plays on from a picture at rest: the viewer's own try.</summary>
    public void Retry()
    {
        if (_target is not { } channelId || _flight != null) return;
        var resting = State is LivePlaying { Resting: true };
        _paused = false;
        Retarget(channelId);
        if (_held?.ChannelId == channelId) _held.Suspect = true;
        // The session may still be alive: it is read, not replaced. Not from a paused picture:
        // Play is at live, in a new one, however that one ended.
        if (resting || !Resume(channelId)) Begin(channelId);
    }

    /// <summary>The viewer left live channels: the session is stopped. Safe to call twice.</summary>
    public void Leave()
    {
        _target = null;
        _generation++;
        Clear(Wait.Retry, Wait.Poll, Wait.Recover, Wait.Away, Wait.Settle);
        // A start still on its way is not waited for: the player is free for the next channel at
        // once, and what that start makes is stopped as it answers.
        LetGo();
        foreach (var mine in new[] { _opening, _held })
        {
            Drop(mine);
            if (mine != null && !mine.Session.HasEnded) Stop(mine.Session.Id, mine.Direct);
        }
        _opening = null;
        _held = null;
        // Left before the next start answered: nothing else will end it.
        StopUnfinished();
        Set(new LiveIdle());
    }

    /// <summary>Whether the viewer has the picture paused, for the next heartbeat.</summary>
    public void SetPaused(bool paused)
    {
        _paused = paused;
        if (paused) _running = false;
    }

    /// <summary>The picture stood still this much longer, waiting for more.</summary>
    public void Stalled(LiveStallPiece piece)
    {
        if (_held != null) _held.Stalls = LiveRefill.Add(_held.Stalls, piece);
    }

    /// <summary>The stalls in all, of the session on screen.</summary>
    public TvPlayStalls Stalls => _held?.Stalls ?? default;

    /// <summary>The player has sound or a picture, now or again.</summary>
    public void PlaybackRunning() => _running = true;

    /// <summary>Resets the failures only after sustained progress on the current load.</summary>
    public void PlaybackSettled(string loadKey)
    {
        if (State is not LivePlaying playing || playing.LoadKey != loadKey) return;
        _restarts = 0;
        _playerFailures = 0;
        _playerFailingSinceMs = null;
    }

    /// <summary>The network is back: a retry that waits goes out now, unless the server asked for the wait, and waits begin small again.</summary>
    public void NetworkBack()
    {
        _playerFailures = 0;
        if (_flight != null) _flight.Lost = 0;
        foreach (var (name, wait) in _waiting.ToArray())
        {
            if (_clock.NowMs < wait.NotBeforeMs || !_waiting.TryGetValue(name, out var still) || still.Run != wait.Run) continue;
            Clear(name);
            wait.Run();
        }
    }

    /// <summary>The server said a session of this profile ended (the events socket).</summary>
    public void SessionEnded(string sessionId, string reason)
    {
        // One that never became ready says more than its reason: it is read.
        if (_opening?.Session.Id == sessionId) ReadAgain(_opening);
        else if (Kept is { } held && held.Session.Id == sessionId) Ended(held, reason);
    }

    /// <summary>
    /// The player met an error it cannot play through. Nothing is loaded again at once: after a wait
    /// the session is read. It may have ended, with a reason to show; or it lives, and the same
    /// address is loaded in a new player. Each failure in a row waits longer, and after ten minutes of
    /// them the next try is the viewer's.
    /// </summary>
    /// <param name="noPicture">The form the player was given failed to show a picture.</param>
    /// <param name="directUnavailable">An older node did not recognize the direct stream route.</param>
    /// <param name="retryAtMs">The direct stream asked not to be reopened before this time.</param>
    public void PlayerFailed(bool noPicture = false, bool directUnavailable = false, long retryAtMs = 0)
    {
        if (_held is not { } held || _target != held.ChannelId || State is not LivePlaying playing) return;
        if ((noPicture || directUnavailable) && (held.Direct || held.Session.IsHevc))
        {
            if (held.Direct)
            {
                _withoutDirect = true;
                if (directUnavailable) _deps.Capabilities.Invalidate();
            }
            else _deps.Capabilities.HevcFailed(held.ChannelId);
            // Nothing to go back to when the replacement is refused: it would fail again.
            Drop(held);
            _held = null;
            _unfinishedId = held.Session.Id;
            if (!_paused)
            {
                Begin(held.ChannelId);
                return;
            }
        }
        held.RetryAtMs = Math.Max(held.RetryAtMs, retryAtMs);
        held.Suspect = true;
        if (_paused)
        {
            Set(playing with { Resting = true });
            return;
        }
        Set(new LiveRecovering(held.ChannelId));
        FailedOnce(held);
    }

    /// <summary>The held session, unless the server has ended it: then it is only remembered.</summary>
    private Held? Kept => _held?.Session.HasEnded == true ? null : _held;

    // --- the channel on screen

    private void Retarget(string channelId)
    {
        _target = channelId;
        _generation++;
        Clear(Wait.Retry, Wait.Poll, Wait.Recover, Wait.Settle);
        _unavailableFailures = 0;
        _unavailableSinceMs = null;
        _restarts = 0;
        _askedInstallation = false;
        _playerFailures = 0;
        _playerFailingSinceMs = null;
    }

    /// <summary>Goes on with the session held for the channel; false when there is none to go on with.</summary>
    private bool Resume(string channelId)
    {
        if (_held is not { } held || held.ChannelId != channelId || held.Session.HasEnded || held.Promised) return false;
        // The channel the viewer turned back from would replace it once ready.
        _unfinishedId = _opening?.Session.Id ?? _unfinishedId;
        if (_unfinishedId != null)
        {
            Drop(_opening);
            _opening = null;
            StopUnfinished();
            held.Suspect = true;
        }
        if (held.Suspect)
        {
            Set(new LiveRecovering(channelId));
            RecoverAfter(0, held);
        }
        else Follow(held);
        return true;
    }

    /// <summary>The viewer moved on from the start on its way: nothing waits for it, and nothing is asked again.</summary>
    private void LetGo()
    {
        if (_flight is not { } flight) return;
        Settle(flight);
        if (flight.Requests > 0 && _held != null) _held.Promised = true;
    }

    // --- starting

    private void Begin(string channelId)
    {
        if (_flight != null) return;
        if (State is not LiveStarting starting || starting.ChannelId != channelId)
            Set(new LiveStarting(channelId, _clock.NowMs));
        Task<IReadOnlyDictionary<string, object?>> capabilities;
        try { capabilities = _deps.Capabilities.ForStartAsync(channelId, allowDirect: !_withoutDirect); }
        catch (Exception error) { capabilities = Task.FromException<IReadOnlyDictionary<string, object?>>(error); }
        // The server finds an unfinished one by itself; named only when there is no other.
        _flight = new Flight(channelId, _deps.NewId(), Kept?.Session.Id ?? _unfinishedId, capabilities);
        Send(_flight);
    }

    /// <summary>
    /// One request of a start, with a deadline: a request that never answers must not hold the player
    /// for good. One the viewer moved on from is left to answer, so that what it made can be stopped.
    /// </summary>
    private void Send(Flight flight)
    {
        var cancel = new CancellationTokenSource();
        var waiting = true;
        var deadline = _clock.After(flight.Requests == 0 ? StartDeadlineMs : RepeatDeadlineMs, () =>
        {
            waiting = false;
            cancel.Cancel();
            Unanswered(flight);
        });
        async Task<(IReadOnlyDictionary<string, object?> Capabilities, string Installation)> Prepare()
        {
            var installation = _deps.InstallationId();
            // Do not let a lost DELETE hold a channel change indefinitely. The tune, installation and
            // capability reads can all run while the previous stream is being released.
            if (!_releasing.IsCompleted)
                try { await _releasing.WaitAsync(TimeSpan.FromSeconds(3), cancel.Token).ConfigureAwait(false); }
                catch (TimeoutException) { }
            return (await flight.Capabilities.ConfigureAwait(false), await installation.ConfigureAwait(false));
        }
        void Failure(Exception error)
        {
            deadline.Dispose();
            if (waiting) Failed(flight, error);
        }
        _clock.Observe(Prepare, ready =>
        {
            // Let go before anything was sent: nothing is sent.
            if (!waiting || flight.Over)
            {
                deadline.Dispose();
                return;
            }
            flight.Requests++;
            flight.Hevc = ready.Capabilities.ContainsKey("video_codecs");
            flight.Direct = ready.Capabilities.ContainsKey("direct");
            var start = new TvPlaySessionStart(ready.Installation, _playerInstanceId, flight.AttemptId, ready.Capabilities,
                flight.ReplaceSessionId, _deps.MaxTimeshiftSeconds);
            _clock.Observe(() => _deps.Start(flight.ChannelId, start, cancel.Token), session =>
            {
                deadline.Dispose();
                // Also one that comes after its deadline: every request of a start gets the same session.
                Answered(flight, session);
            }, Failure);
        }, Failure);
    }

    /// <summary>The start is over: nothing of it is asked again, and a later answer belongs to nobody.</summary>
    private void Settle(Flight flight)
    {
        flight.Over = true;
        _flight = null;
        Clear(Wait.Retry);
    }

    private void Answered(Flight flight, TvPlaySession session)
    {
        // The viewer moved on, or left, while it started: nobody watches what it made.
        if (flight.Over)
        {
            StopUnheld(session.Id);
            return;
        }
        Settle(flight);
        var ranOut = session.HasEnded && session.Refusal == null && Restarts(session.EndReason);
        if (flight.Requests > 1 && ranOut && _restarts < MaxRestarts)
        {
            // Its answers were lost until then. Nobody refused the channel.
            _restarts++;
            Begin(flight.ChannelId);
            return;
        }
        _opening = new Held(flight.ChannelId, session, flight.Hevc, _clock.NowMs);
        StopUnfinished();
        KeepAlive(_opening);
        Follow(_opening);
    }

    private void Failed(Flight flight, Exception error)
    {
        if (flight.Over) return;
        if (IsUnanswered(error))
        {
            Unanswered(flight, RetryAfterSeconds(error));
            return;
        }
        Settle(flight);
        // A node behind the one that supplied capabilities. Do this before HEVC refusal handling.
        // A specific refusal such as tv_source_refused is still final.
        if (flight.Direct && !_withoutDirect && error is ApiException { StatusCode: 422, ProblemType: null or "validation_failed" })
        {
            _withoutDirect = true;
            _deps.Capabilities.Invalidate();
            Begin(flight.ChannelId);
            return;
        }
        // The server may have refused it before it gave the unfinished one up.
        StopUnfinished();
        if (IsProblem(error, "installation_changed") && !_askedInstallation)
        {
            _askedInstallation = true;
            _deps.InstallationChanged?.Invoke();
            Begin(flight.ChannelId);
            return;
        }
        Refuse(flight.ChannelId, RefusalOf(error, _clock.NowMs, _unavailableFailures), flight.Hevc);
    }

    /// <summary>A request of the start got no answer: the same start is asked again after a wait, or given up.</summary>
    private void Unanswered(Flight flight, double retryAfterSeconds = 0)
    {
        if (flight.Over) return;
        var now = _clock.NowMs;
        flight.LostSinceMs ??= now;
        if (now - flight.LostSinceMs >= UnavailableGiveUpMs)
        {
            Unreachable(flight.ChannelId);
            return;
        }
        Set(new LiveRecovering(flight.ChannelId));
        var wait = ReconnectWaitMs(flight.Lost, retryAfterSeconds, _deps.Random());
        flight.Lost++;
        Later(Wait.Retry, wait, () => Send(flight), retryAfterSeconds * 1000);
    }

    /// <summary>
    /// The player has given up on the server. The sessions are stopped, as far as a stop can get
    /// through, and no longer kept alive, so their streams are free.
    /// </summary>
    private void Unreachable(string channelId)
    {
        if (_flight != null) Settle(_flight);
        var held = _held;
        Drop(held);
        _held = null;
        if (held != null) Stop(held.Session.Id);
        StopUnfinished();
        Set(new LiveRefused(channelId, new(LiveRefusalKind.Unreachable)));
    }

    private void StopUnfinished()
    {
        if (_unfinishedId != null) StopUnheld(_unfinishedId);
        _unfinishedId = null;
    }

    /// <summary>Stops what a start made that nobody waits for; never a session in use (a repeat may have taken it).</summary>
    private void StopUnheld(string sessionId)
    {
        if (_held?.Session.Id != sessionId && _opening?.Session.Id != sessionId) Stop(sessionId);
    }

    /// <summary>Shows a session once it is ready; reads it again while it is not.</summary>
    private void Follow(Held mine)
    {
        var session = mine.Session;
        if (session.HasEnded)
        {
            if (mine == _opening) OpeningOver(session);
            else Ended(mine, session.EndReason ?? "expired");
            return;
        }
        // One without an address cannot be played, whatever it calls itself.
        if (session.State != TvPlaySessionStates.Starting && !string.IsNullOrWhiteSpace(session.MediaUrl))
        {
            mine.Direct = session.IsDirect;
            if (mine == _opening)
            {
                // The change is made: the session it replaced is over on the server.
                Drop(_held);
                _held = mine;
                _opening = null;
            }
            ShowHeld();
            return;
        }
        if (State is not LiveStarting starting || starting.ChannelId != mine.ChannelId)
            Set(new LiveStarting(mine.ChannelId, _clock.NowMs));
        // From its own start, not from when the viewer picked it.
        var remaining = StartGiveUpMs - (_clock.NowMs - mine.SinceMs);
        if (remaining <= 0)
        {
            Drop(mine);
            if (mine == _opening) _opening = null;
            else _held = null;
            Stop(session.Id);
            Refuse(mine.ChannelId, NotStarting(_clock.NowMs, _unavailableFailures), mine.Hevc);
            return;
        }
        Clear(Wait.Poll);
        _timers[Wait.Poll] = _clock.After(HeldRead(mine) && !mine.NotHeld ? 0 : Math.Min(StartPollMs, remaining), () =>
        {
            _timers.Remove(Wait.Poll);
            ReadAgain(mine);
        });
    }

    private bool HeldRead(Held mine) => mine.Session.State == TvPlaySessionStates.Starting &&
        !mine.RefusesHeld && _deps.Capabilities.HoldsReads;

    /// <summary>Only the latest read owns the answer, even if the server ignores cancellation.</summary>
    private void Read(Held mine, int? wait, Action<TvPlaySession> done, Action<Exception> failed)
    {
        CancelRead(mine);
        var reading = mine.Reading = new CancellationTokenSource();
        bool Latest()
        {
            if (mine.Reading != reading) return false;
            mine.Reading = null;
            reading.Dispose();
            return true;
        }
        _clock.Observe(() => _deps.Read(mine.Session.Id, wait, reading.Token),
            session => { if (Latest()) done(session); }, error => { if (Latest()) failed(error); });
    }

    private static void CancelRead(Held mine)
    {
        var reading = mine.Reading;
        mine.Reading = null;
        if (reading != null) _ = CancelAsync(reading);

        static async Task CancelAsync(CancellationTokenSource previous)
        {
            using (previous) await previous.CancelAsync().ConfigureAwait(false);
        }
    }

    /// <summary>While starting, a capable server can wake the player as soon as the channel opens.</summary>
    private void ReadAgain(Held mine)
    {
        Clear(Wait.Poll);
        var generation = _generation;
        var asked = _clock.NowMs;
        var remaining = StartGiveUpMs - (asked - mine.SinceMs);
        if (remaining <= 0)
        {
            Follow(mine);
            return;
        }
        var held = HeldRead(mine);
        bool Current() => generation == _generation && (mine == _opening || mine == _held);
        // A plain GET can hang too, including after a node refused wait_seconds.
        _timers[Wait.Poll] = _clock.After(remaining, () =>
        {
            if (Current()) Follow(mine);
        });
        Read(mine, held ? StartWaitSeconds : null, next =>
        {
            if (!Current()) return;
            Clear(Wait.Poll);
            mine.NotHeld = _clock.NowMs - asked < HeldReadMs;
            mine.Session = next;
            Follow(mine);
        }, _ =>
        {
            if (!Current()) return;
            if (held) mine.RefusesHeld = true;
            Follow(mine);
        });
    }

    /// <summary>A start that was answered, and then came to nothing: a refusal like any other.</summary>
    private void OpeningOver(TvPlaySession session)
    {
        if (_opening is not { } opening) return;
        Drop(opening);
        _opening = null;
        if (Overtaken(session.EndReason) && _restarts < MaxRestarts)
        {
            _restarts++;
            Begin(opening.ChannelId);
            return;
        }
        Refuse(opening.ChannelId, RefusalOfSession(session, _clock.NowMs, _unavailableFailures), opening.Hevc);
    }

    /// <summary>
    /// Whether a session ended for a change of the viewer's own that came to nothing, or that they had
    /// moved on from: that channel is started again, not shown as over. A session replaced any other
    /// way stays ended.
    /// </summary>
    private bool Overtaken(string? reason) => reason == "replaced" && _clock.NowMs - _pickedAtMs < OvertakenMs;

    private void ShowHeld()
    {
        if (_held is not { } held) return;
        _paused = false;
        _loads++;
        Set(new LivePlaying(held.ChannelId, held.Session, $"{held.Session.Id}:{_loads}"));
    }

    /// <param name="hevc">The start that was refused said that the player takes HEVC.</param>
    private void Refuse(string channelId, LiveRefusal refused, bool hevc)
    {
        var refusal = _deps.Capabilities.AfterRefusal(channelId, refused, hevc);
        if (refusal.Kind == LiveRefusalKind.AskOther)
        {
            Begin(channelId);
            return;
        }
        if (refusal.Kind == LiveRefusalKind.Unsupported) _deps.OnUnsupported?.Invoke(channelId);
        if (_held is { } back && back.ChannelId != channelId)
        {
            // The channel that was playing is gone back to. The server may have ended its session to
            // make room for this one: it is read first.
            back.Suspect = true;
            LeaveLater();
            Set(new LiveRefused(channelId, refusal, back.ChannelId));
            return;
        }
        if (_held is { Session.HasEnded: false } same)
        {
            // The viewer had turned back to this channel, and its new start came to nothing: the
            // session it had is gone on with if it is still there.
            same.Promised = false;
            Set(new LiveRecovering(channelId));
            RecoverAfter(0, same);
            return;
        }
        if (refusal.Kind != LiveRefusalKind.Unavailable || refusal.RetryAtMs is not { } retryAtMs)
        {
            Set(new LiveRefused(channelId, refusal));
            return;
        }
        var now = _clock.NowMs;
        _unavailableSinceMs ??= now;
        if (now - _unavailableSinceMs >= UnavailableGiveUpMs)
        {
            // A channel that has not started for this long is not asked all day.
            Set(new LiveRefused(channelId, new(LiveRefusalKind.Unavailable)));
            return;
        }
        Set(new LiveRefused(channelId, refusal));
        _unavailableFailures++;
        BeginAfter(Math.Max(0, retryAtMs - now), channelId);
    }

    /// <summary>Starts the channel again, if the viewer is still on it then. The network coming back makes no difference to the wait.</summary>
    private void BeginAfter(double waitMs, string channelId)
    {
        var generation = _generation;
        Later(Wait.Retry, waitMs, () =>
        {
            if (generation == _generation && _target == channelId) Begin(channelId);
        }, waitMs);
    }

    // --- a running session

    private void KeepAlive(Held mine)
        => mine.Heartbeat = _clock.After(Math.Max(1, mine.Session.HeartbeatIntervalSeconds) * 1000, () => Beat(mine));

    /// <summary>No longer this player's to keep alive.</summary>
    private static void Drop(Held? mine)
    {
        if (mine == null) return;
        mine.Heartbeat?.Dispose();
        mine.Heartbeat = null;
        CancelRead(mine);
    }

    private void Beat(Held mine)
    {
        bool Current() => (_held == mine || _opening == mine) && !mine.Session.HasEnded;
        if (!Current()) return;
        var known = mine.Session;
        if (_deps.Offline?.Invoke() == true)
        {
            // Nothing can be asked. If the session runs out meanwhile, the next heartbeat that gets through says so.
            KeepAlive(mine);
            return;
        }
        // One that never answers must not be the last: with none, the session runs out on the server
        // while the player still shows it.
        _clock.ObserveWithin(HeartbeatDeadlineMs, ct => _deps.Heartbeat(mine.Session.Id, _paused, mine.Stalls, ct), session =>
        {
            if (!Current()) return;
            // One that is not ready yet is followed by its reads.
            if (mine == _held && session.HasEnded)
            {
                Ended(mine, session.EndReason ?? "expired");
                return;
            }
            // Older than what a read has said meanwhile: nothing to learn from it.
            if (mine == _held && ReferenceEquals(mine.Session, known))
            {
                // The stream is being set up anew under the session: its time to become ready counts from now.
                if (session.State == TvPlaySessionStates.Starting && known.State != TvPlaySessionStates.Starting) mine.SinceMs = _clock.NowMs;
                mine.Session = session;
                // The state, the window and what the stream carries may have moved.
                if (State is LivePlaying playing && playing.ChannelId == mine.ChannelId) Set(playing with { Session = session });
            }
            if (Current()) KeepAlive(mine);
        }, error =>
        {
            if (!Current()) return;
            if (!IsProblem(error, "tv_session_ended") && !IsProblem(error, "not_found"))
            {
                // A heartbeat that failed in passing: the next one, an interval on, says more.
                KeepAlive(mine);
                return;
            }
            if (mine == _opening)
            {
                ReadAgain(mine);
                return;
            }
            void Over(string? reason)
            {
                if (mine == _held && Current()) Ended(mine, reason ?? "expired");
            }
            // When the record is gone too, it ended and nobody can say why.
            Read(mine, null, read => Over(read.EndReason), _ => Over(null));
        });
    }

    /// <summary>One more failure of the player or of the read after it: wait longer, or stop asking.</summary>
    private void FailedOnce(Held held, double retryAfterSeconds = 0)
    {
        var now = _clock.NowMs;
        _playerFailingSinceMs ??= now;
        if (now - _playerFailingSinceMs >= UnavailableGiveUpMs)
        {
            Unreachable(held.ChannelId);
            return;
        }
        var wait = ReconnectWaitMs(_playerFailures, retryAfterSeconds, _deps.Random());
        _playerFailures++;
        RecoverAfter(wait, held, retryAfterSeconds * 1000);
    }

    /// <summary>Reads the held session after a wait, and loads its address again when it lives.</summary>
    private void RecoverAfter(double delayMs, Held held, double askedMs = 0)
    {
        var generation = _generation;
        bool Current() => _held == held && generation == _generation;
        askedMs = Math.Max(askedMs, held.RetryAtMs - _clock.NowMs);
        Later(Wait.Recover, Math.Max(delayMs, askedMs), () =>
        {
            if (!Current()) return;
            Read(held, null, session =>
            {
                if (!Current()) return;
                held.Session = session;
                held.Suspect = false;
                // The server set the stream up anew under the session and says it is starting: its time
                // to become ready counts from now, not from when the viewer first tuned in.
                if (session.State == TvPlaySessionStates.Starting) held.SinceMs = _clock.NowMs;
                Follow(held);
            }, error =>
            {
                if (!Current()) return;
                // Gone without a trace: the session is over for a reason nobody can read.
                if (IsProblem(error, "not_found") || IsProblem(error, "tv_session_ended")) Ended(held, "expired");
                else FailedOnce(held, RetryAfterSeconds(error));
            });
        }, askedMs);
    }

    /// <summary>The held session is over on the server.</summary>
    private void Ended(Held held, string reason)
    {
        Drop(held);
        if (reason == "source_changed") _deps.OnLineupChanged?.Invoke();
        var starting = _flight != null || _opening != null || _timers.ContainsKey(Wait.Settle);
        if (_target != held.ChannelId || starting)
        {
            // Not what is on screen: the viewer is changing channel, or has turned back and this
            // channel's own start is on its way. Nothing is shown as over, and it stays the channel a
            // refused change goes back to.
            held.Session = held.Session with { State = TvPlaySessionStates.Ended, EndReason = reason };
            return;
        }
        _held = null;
        _generation++;
        Clear(Wait.Retry, Wait.Poll, Wait.Recover);
        if (_timers.ContainsKey(Wait.Away))
        {
            // The viewer is on another channel, waiting for it to say what it is: the one they left is
            // not started again behind their back.
            Clear(Wait.Away);
            _target = null;
            Set(new LiveIdle());
            return;
        }
        // However it ended: only the viewer's Play goes on from a paused picture.
        if (_paused && State is LivePlaying playing)
        {
            Set(playing with { Resting = true });
            return;
        }
        if (reason == "unsupported_source")
        {
            Refuse(held.ChannelId, new(LiveRefusalKind.Unsupported), held.Hevc);
            return;
        }
        if ((Restarts(reason) || Overtaken(reason) || (reason == "source_changed" && held.Direct)) && _restarts < MaxRestarts)
        {
            _restarts++;
            // Retire the old load now: the restart may wait indefinitely for the network.
            Set(new LiveRecovering(held.ChannelId));
            BeginAfter(0, held.ChannelId);
            return;
        }
        Set(new LiveEnded(held.ChannelId, reason));
    }

    private void Stop(string sessionId, bool release = false) => _ = StopAsync(sessionId, release);

    private async Task StopAsync(string sessionId, bool release)
    {
        try { await _deps.Stop(sessionId, release).ConfigureAwait(false); }
        catch (Exception) { /* Without heartbeats a session the stop could not reach will expire. */ }
    }

    /// <summary>
    /// Runs a retry after a wait. While there is no network, or nobody is looking and nothing was
    /// running, it holds still and looks again. Such a player gives a start or a session up after ten
    /// minutes. The first <paramref name="askedMs"/> are the server's own wish: the network coming
    /// back does not cut them short.
    /// </summary>
    private void Later(Wait name, double delayMs, Action run, double askedMs = 0)
    {
        Clear(name);
        var since = _clock.NowMs;
        void Fire()
        {
            _timers.Remove(name);
            var offline = _deps.Offline?.Invoke() == true;
            if (offline || (_deps.Hidden?.Invoke() == true && !_running))
            {
                var waits = _flight?.ChannelId ?? Kept?.ChannelId;
                if (!offline && waits != null && _clock.NowMs - since >= UnavailableGiveUpMs) Unreachable(waits);
                else
                {
                    _waiting[name] = (Fire, since + (long)askedMs);
                    _timers[name] = _clock.After(SuspendedCheckMs, Fire);
                }
                return;
            }
            _waiting.Remove(name);
            run();
        }
        _waiting[name] = (Fire, since + (long)askedMs);
        _timers[name] = _clock.After(delayMs, Fire);
    }

    private void Clear(params ReadOnlySpan<Wait> names)
    {
        foreach (var name in names)
        {
            if (_timers.Remove(name, out var timer)) timer.Dispose();
            _waiting.Remove(name);
        }
    }

    private void Set(LiveState state)
    {
        State = state;
        Changed?.Invoke(state);
    }
}
