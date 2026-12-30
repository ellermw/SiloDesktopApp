using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Playback;

namespace SiloPlayer.Core.Services.WatchCompanion;

/// <summary>
/// The Watch Companion of one player (official <c>useCompanion</c>). The player tells it what plays, where the playhead is and what
/// the server accepted; it reads and asks for what the viewer can see and publishes it as <see cref="View"/>.
///
/// Nothing shows until the server says the companion is available to this viewer. Without recaps or Ask (no text provider, a
/// library that is off, which the recap sections report as <c>off</c>, or one whose state this play has not learned yet) the panel
/// and the card hold "Just said" alone. A recap or a question asked of a library that is off is refused, so both wait for an answer
/// of this play. The last answer decides: a later read that fails changes nothing.
///
/// Safe to call from any thread. <see cref="Changed"/> is raised on the thread that caused the change, outside the lock.
/// </summary>
public sealed class WatchCompanionSession : IDisposable
{
    /// <summary>"So far" is for a point at least this far in, in seconds.</summary>
    public const int SoFarFloorSeconds = 120;
    /// <summary>The server stores "So far" at multiples of this many seconds.</summary>
    public const int PointStepSeconds = 30;
    /// <summary>The start chip shows only while the playhead is in the first three minutes.</summary>
    public const int ChipWindowSeconds = 180;
    /// <summary>A replay from "Just said" starts this long before the line, so its first words are heard whole.</summary>
    public const double JustSaidLeadSeconds = 1;
    /// <summary>How many more times a recap request is sent after a busy or failed answer.</summary>
    private const int RecapRetries = 2;

    private readonly CompanionStore _store = new();
    private readonly IWatchCompanionApi _api;
    private readonly WatchCompanionCapabilityCache _capabilities;
    private readonly IWatchCompanionHost _host;
    private readonly TimeProvider _clock;
    private readonly PausePointTracker _pause;
    private readonly AskConversation _ask;

    private bool _disposed;
    private WatchCompanionView _view = WatchCompanionView.Hidden;

    // What the player says.
    private WatchCompanionPlay? _play;
    private bool _enabled = true;
    private bool _canSeek = true;
    private bool _inRoom, _roomWaiting;
    private PlayerSeek? _seek;
    private double? _seekTarget;
    private bool _overlayShowing;
    private double _position;
    private string? _language;
    private AcceptedProgressReport? _lastReport;
    private string? _startedSession;

    // What the server says of this play.
    private CancellationTokenSource _playEnded = new();
    private WatchCompanionCapability? _capability;
    private (bool On, bool Movie)? _library;
    private CompanionRead<WatchCompanionSections>? _sections, _sectionsOriginal, _lastSeason, _lastSeasonOriginal, _soFar, _soFarOriginal;
    private CompanionRead<WatchDialogueLines>? _panelLines, _cardLines;
    // Requests outlive the panel and the minimized player: one already sent for this attempt is not sent again.
    private readonly HashSet<string> _requested = [];
    private readonly HashSet<string> _refused = [];
    private readonly Dictionary<string, long> _accepted = [];
    private string? _lastSeasonBehind;

    // What the viewer opened.
    private bool _open;
    private CompanionTab _tab = CompanionTab.JustSaid;
    // The place "Just said" is for. It moves back with the playhead: its lines would be ones to come.
    private int _point;
    private CompanionPlayhead _said;
    private bool _lastSeasonOpen;
    private CompanionTab? _shownTab;
    private bool _originalPreviously, _originalLastSeason, _originalSoFar;
    private bool _paging;
    private WatchEarlierEpisode[] _earlier = [];
    private string? _earlierCursor;
    private int _earlierPages;
    private bool _earlierFailed, _refreshEarlier;
    private CancellationTokenSource? _earlierRequest;

    public WatchCompanionSession(IWatchCompanionApi api, WatchCompanionCapabilityCache capabilities, IWatchCompanionHost host, TimeProvider? clock = null)
    {
        _api = api;
        _capabilities = capabilities;
        _host = host;
        _clock = clock ?? TimeProvider.System;
        _pause = new(_store, _clock);
        _ask = new(_store, _clock, api, host);
        _store.Settle = Settle;
        _store.Changed += () => Changed?.Invoke();
    }

    public event Action? Changed;
    public WatchCompanionView View => Volatile.Read(ref _view);
    /// <summary>The question field and its answer. What it shows is <see cref="WatchCompanionView.Ask"/>.</summary>
    public AskConversation Ask => _ask;

    // -- What the player says --

    /// <summary>What plays now, or null when nothing does. Call it again when the session or attempt changes for the same file.</summary>
    public void SetPlay(WatchCompanionPlay? play) => Change(() =>
    {
        if (play != null && play.SameFile(_play))
        {
            _play = play;
            _ask.SetPlay(play);
            FeedPause();
            return;
        }
        var sameOwner = play != null && _play?.Owner == play.Owner;
        _store.Cancel(_playEnded);
        _playEnded = new();
        ResetText();
        _library = null;
        _requested.Clear();
        _refused.Clear();
        _accepted.Clear();
        _open = _lastSeasonOpen = _paging = false;
        _seek = null;
        _seekTarget = null;
        _pause.Reset();
        if (!sameOwner)
        {
            _capability = null;
            _tab = CompanionTab.JustSaid;
        }
        _play = play;
        _ask.SetPlay(play);
        FeedPause();
        if (_enabled) ReadCapability();
    });

    /// <summary>False while the player is minimized or in the corner. Nothing shows and nothing polls; the panel is as it was on return.</summary>
    public void SetEnabled(bool enabled) => Change(() =>
    {
        if (_enabled == enabled) return;
        _enabled = enabled;
        if (!enabled) return;
        ReadCapability();
        _sections?.Refresh();
    });

    /// <summary>False for a Watch Party guest, who cannot seek. <paramref name="inRoom"/> is true in any room, hosting or not.</summary>
    /// <param name="waiting">The room holds everyone paused until all are ready: that is no pause of the viewer's.</param>
    public void SetRoom(bool inRoom, bool canSeek, bool waiting = false) => Change(() =>
    {
        if (inRoom) _seekTarget = null;
        (_inRoom, _canSeek, _roomWaiting) = (inRoom, canSeek, inRoom && waiting);
    });

    /// <summary>True while a skip pill, the marker editor or post-roll shows: the start chip waits.</summary>
    public void SetOverlayShowing(bool showing) => Change(() => _overlayShowing = showing);

    /// <summary>The language of the active text subtitle track, or null when none is on. A tag the server would refuse is left out.</summary>
    public void SetSubtitleLanguage(string? language) => Change(() => _language = AppLanguageMatcher.Canonicalize(language));

    /// <summary>The playhead the viewer sees, in seconds from the start of the video.</summary>
    public void SetPosition(double seconds)
    {
        if (!double.IsFinite(seconds)) return;
        Change(() =>
        {
            _position = Math.Max(0, seconds);
            if (_position == _seekTarget) _seekTarget = null;
        });
    }

    /// <summary>
    /// Whether the viewer sees the video paused, with <see cref="PlaybackManager.PauseNumber"/> of that moment. A freeze of the
    /// player's own (a reload, a seek) is not a pause, and neither is the end of the file, which pauses the video by itself.
    /// </summary>
    public void SetPaused(bool paused, long pauseNumber, bool ended = false) => Change(() =>
    {
        // A receipt can precede the pause notification, even across the first decoded frame.
        var now = EffectivePosition;
        var atSeek = !_inRoom && _seek is { Replay: false } seek && seek.To == now;
        _pause.Observe(paused, pauseNumber, now, ended, atSeek ? now : null);
    });

    /// <summary>A progress report the server accepted (<see cref="PlaybackManager.ProgressAccepted"/>).</summary>
    public void NoteProgressAccepted(AcceptedProgressReport report) => Change(() =>
    {
        // Until a report of play was accepted the server has no sample for the attempt and refuses a request that names it.
        if (!report.IsPaused) _startedSession = report.SessionId;
        _lastReport = report;
        FeedPause();
    });

    /// <summary>
    /// A seek the viewer made, with the position asked for. Automatic skips and room commands are not. One of this session's own
    /// (<see cref="IWatchCompanionHost.Seek"/>) is a replay: it plays what is shown, so it takes nothing away.
    /// </summary>
    /// <returns>Report the solo seek's decoded media position, or null on refusal. Another seek or file supersedes it.</returns>
    public Action<double?> NoteViewerSeek(double seconds, bool replay = false)
    {
        var seek = new PlayerSeek(seconds, replay);
        Change(() =>
        {
            _seekTarget = _inRoom ? null : seconds;
            _ask.NoteSeek(_seek = seek);
        });
        return landed => Change(() =>
        {
            if (_inRoom || !ReferenceEquals(_seek, seek)) return;
            _seekTarget = null;
            if (landed is { } at && double.IsFinite(at)) _position = Math.Max(0, at);
            // A fast seek may have landed before both the lines and a retained pause. Recheck both
            // without counting another viewer action in Ask or taking away a replay's own text.
            _seek = new(_position, replay);
        });
    }

    /// <summary>The events connection reported that the account's access changed: nothing read or answered before it stays.</summary>
    public void AccessChanged() => Change(() =>
    {
        ResetText();
        _ask.AccessChanged();
    });

    /// <summary>Revalidate after an events reconnect. Keep the visible answers until their replacements arrive.</summary>
    public void Reload() => Change(() =>
    {
        _sections?.Invalidate();
        _sectionsOriginal?.Invalidate();
        _lastSeason?.Invalidate();
        _lastSeasonOriginal?.Invalidate();
        _soFar?.Invalidate();
        _soFarOriginal?.Invalidate();
        _panelLines?.Invalidate();
        _cardLines?.Invalidate();
        _refreshEarlier = _earlierPages > 0;
        _earlierFailed = false;
    });

    /// <summary>Reads in the previous interface language cannot be reused.</summary>
    public void LanguageChanged() => Change(ResetText);

    // -- What the viewer does --

    /// <summary>The control-bar button. Opening never changes play state.</summary>
    public void Toggle() => Change(() =>
    {
        if (!_open) SetPoint(Now);
        _open = !_open;
    });

    public void Close() => Change(() => _open = false);

    public void SelectTab(CompanionTab tab) => Change(() =>
    {
        if (tab == CompanionTab.JustSaid && _tab != CompanionTab.JustSaid) SetPoint(Now);
        _tab = tab;
    });

    /// <summary>The start chip opens "Previously on"; the one that names last season opens that group too.</summary>
    public void OpenChip() => Change(() =>
    {
        if (_view.Chip is { } chip) OpenAt(Now, CompanionTab.Previously, chip.LastSeason);
    });

    /// <summary>A row of the pause card opens its tab at the point of that pause.</summary>
    public void OpenCard(CompanionTab tab, bool lastSeason = false) => Change(() => OpenAt(_pause.Point ?? Now, tab, lastSeason));

    /// <summary>Closes the pause card for this pause only.</summary>
    public void DismissCard() => Change(_pause.Dismiss);

    public void SetLastSeasonOpen(bool open) => Change(() =>
    {
        _lastSeasonOpen = open;
        if (open) _lastSeason?.Refresh();
        else _originalLastSeason = false;
    });

    /// <summary>Switches "Previously on" between its translation and the original, or loads an original that failed again.</summary>
    public void ToggleOriginalPreviously() => Change(() => ToggleOriginal(ref _originalPreviously, _sectionsOriginal, read => read.Previously));
    public void ToggleOriginalLastSeason() => Change(() => ToggleOriginal(ref _originalLastSeason, _lastSeasonOriginal, read => read.LastSeason));
    public void ToggleOriginalSoFar() => Change(() => ToggleOriginal(ref _originalSoFar, _soFarOriginal, read => read.SoFar));

    /// <summary>Shows the pages of episodes before the recap in its place.</summary>
    public void ShowEarlier() => Change(() =>
    {
        _paging = true;
        // A first page that failed is asked for again.
        if (_earlierPages == 0) _earlierFailed = false;
    });

    /// <summary>The next page, or the same one again after it failed.</summary>
    public void ReadMoreEarlier() => Change(() =>
    {
        if (_paging && (_earlierCursor != null || _earlierPages == 0)) ReadEarlier();
    });

    public void BackToRecap() => Change(() => _paging = false);

    /// <summary>Replays a line of "Just said". The list stays as it was.</summary>
    public void ReplayLine(WatchDialogueLine line)
    {
        if (View.CanSeek) _host.Seek(Math.Max(0, line.StartSeconds - JustSaidLeadSeconds), line.StartSeconds);
    }

    /// <summary>Jumps to the line a "So far" event rests on, exactly.</summary>
    public void JumpTo(WatchRecapLine line)
    {
        if (View.CanSeek) _host.Seek(Math.Max(0, line.StartSeconds), line.StartSeconds);
    }

    /// <summary>
    /// How to play a cited line of another file, with the way back; the panel closes. Null when the line is in this file, in a
    /// Watch Party, or when the answer is gone.
    /// </summary>
    public CitedLinePlay? TakeCitedLine(WatchAnswerSource source)
    {
        CitedLinePlay? start = null;
        Change(() =>
        {
            if (_play is not { } play || !CanPlayElsewhere(source, play) || _ask.Exchange is not { } asked) return;
            start = CitedLinePlay.For(source, new(play.ContentId, play.FileId, asked.At));
            if (start != null) _open = false;
        });
        return start;
    }

    /// <summary>Whether a source is in the file playing: only such a line can be replayed here.</summary>
    public bool IsPlaying(WatchAnswerSource source) => _store.Read(() => _play is { } play && InFile(source, play));

    public void Dispose()
    {
        _store.Mutate(() =>
        {
            if (_disposed) return;
            _store.Cancel(_playEnded);
            ResetText();
            _pause.Reset();
            _play = null;
            _ask.SetPlay(null);
            _ask.Follow(_position, false);
            _disposed = true;
        });
    }

    // -- State. Everything below runs under the store's lock, requests aside. --

    private void Change(Action change) => _store.Mutate(() => { if (!_disposed) change(); });

    private double EffectivePosition => _seekTarget ?? _position;
    private int Now => (int)Math.Floor(Math.Min(EffectivePosition, int.MaxValue));
    private bool Live => _play != null && _enabled && _capability?.IsAvailable == true;
    private bool Recaps => Live && _capability!.Recaps && _library?.On == true;
    private bool AskOffered => Live && _capability!.Ask == true && _library?.On == true;
    private bool PlayStarted => _play != null && _startedSession == _play.SessionId;
    private bool CardShowing => Live && _pause is { Holding: true, Dismissed: false, Point: >= SoFarFloorSeconds } && !_open;
    private bool CanPlayElsewhere(WatchAnswerSource source, WatchCompanionPlay play) => !_inRoom && !InFile(source, play);
    private static bool InFile(WatchAnswerSource source, WatchCompanionPlay play) =>
        source.FileId == play.FileId.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private void SetPoint(int at) => (_point, _said) = (at, CompanionPlayhead.At(at, _seek));

    private void OpenAt(int point, CompanionTab tab, bool lastSeason)
    {
        SetPoint(point);
        _tab = tab;
        if (lastSeason) _lastSeasonOpen = true;
        _open = true;
    }

    private void FeedPause() => _pause.Accept(_lastReport is { IsPaused: true } report && report.SessionId == _play?.SessionId
        ? (report.PauseNumber, report.Position) : null);

    // Text that can quote episodes the viewer may no longer see, or in a language they left. What is on screen is read again.
    private void ResetText()
    {
        Retire(ref _sections);
        Retire(ref _sectionsOriginal);
        Retire(ref _lastSeason);
        Retire(ref _lastSeasonOriginal);
        Retire(ref _soFar);
        Retire(ref _soFarOriginal);
        Retire(ref _panelLines);
        Retire(ref _cardLines);
        _lastSeasonBehind = null;
        _store.Cancel(_earlierRequest);
        _earlierRequest = null;
        _earlier = [];
        _earlierCursor = null;
        _earlierPages = 0;
        _refreshEarlier = _earlierFailed = false;
    }

    private static void Retire<T>(ref CompanionRead<T>? read) where T : class
    {
        read?.Retire();
        read = null;
    }

    private static void ToggleOriginal(ref bool asked, CompanionRead<WatchCompanionSections>? original, Func<WatchCompanionSections, WatchRecapSection?> part)
    {
        var showing = asked && original?.Data is { } data && part(data) != null;
        asked = !showing;
        if (asked && original is { Failed: true }) original.Start();
    }

    /// <summary>Follows from a change: starts the reads something on screen needs, asks for what is not written yet, and says what shows.</summary>
    private bool Settle()
    {
        if (!_disposed) Follow();
        var view = _disposed ? WatchCompanionView.Hidden : BuildView();
        if (view == _view) return false;
        Volatile.Write(ref _view, view);
        return true;
    }

    // Nothing shown is from after the playhead: when it goes back before the point of a pause, or before the lines of "Just said",
    // the point goes and the lines are read again at the new place.
    private void FollowPlayhead()
    {
        _pause.Follow(_position, _seek, _inRoom, _enabled && !_roomWaiting);
        (_said, var behind) = _said.Follow(_point, _position, _seek, _inRoom);
        if (behind) _point = (int)Math.Floor(_said.Seen);
    }

    private void Follow()
    {
        var play = _play;
        FollowPlayhead();
        // The sections of the file say whether the library is on, so they are read once without anything open. They are read again
        // while the chip, the card or the panel waits for them.
        var offered = Live && (_capability!.Recaps || _capability.Ask == true);
        if (offered) Keep(ref _sections, "", () => SectionsRead(play!));
        var pendingRead = PendingSectionRead(WatchRecapRequest.Previously, _sections?.Data?.Previously)
            || PendingSectionRead(WatchRecapRequest.LastSeason, _sections?.Data?.LastSeason);
        _sections?.Drive(offered, _open || CardShowing || _position < ChipWindowSeconds, pendingRead);
        if (_sections is { Data: { } answer, Failed: false })
            _library = (!(answer.Previously.State == WatchCompanionStates.Off && answer.LastSeason.State == WatchCompanionStates.Off), IsMovie(answer));

        FollowShownTab();
        FollowRecapStart();
        FollowPreviously();
        FollowSoFar();
        FollowJustSaid();
        _ask.Follow(_position, _shownTab == CompanionTab.Ask);
    }

    private static bool IsMovie(WatchCompanionSections answer) =>
        answer.Previously is { State: WatchCompanionStates.Empty, Reason: WatchCompanionStates.NotAnEpisode };

    private CompanionTabs Tabs
    {
        get
        {
            // Without recaps or Ask there is one tab, and no rail to choose from.
            var tabs = CompanionTabs.JustSaid;
            if (AskOffered) tabs |= CompanionTabs.Ask;
            if (!Recaps) return tabs;
            tabs |= CompanionTabs.SoFar;
            return _library?.Movie == true ? tabs : tabs | CompanionTabs.Previously;
        }
    }

    private CompanionTab ActiveTab => Tabs.Has(_tab) ? _tab : CompanionTab.JustSaid;

    private void FollowShownTab()
    {
        CompanionTab? shown = Live && _open ? ActiveTab : null;
        if (shown == _shownTab) return;
        // A tab that was left starts over: as translated, and on its first screen.
        if (_shownTab == CompanionTab.Previously) _originalPreviously = _originalLastSeason = _paging = false;
        if (_shownTab == CompanionTab.SoFar) _originalSoFar = false;
        // Initial discovery can fail before the tabs it enables are reachable.
        if (_shownTab == null && shown != null && _sections is { Data: null, TransientFailure: true }) _sections.Refresh();
        _shownTab = shown;
        if (shown == CompanionTab.SoFar && _soFar is { Failed: true, Fetching: false }) _soFar.Start();
        if (shown == CompanionTab.Previously)
        {
            _sections?.Refresh();
            if (_lastSeasonOpen) _lastSeason?.Refresh();
        }
        // The lines of this point may be kept from an earlier look at it.
        if (shown == CompanionTab.JustSaid && _panelLines?.Key == LinesKey(_point)) _panelLines.Refresh();
    }

    // Asks for the recaps of the file playing, once per attempt and kind, after the first accepted report of play. A recap the
    // server holds, is writing or has refused is not asked for again. A ready one in another language than the interface's is
    // asked for once more, to have it translated. One that is not started any more in the language it was asked in, because the
    // server could not read the subtitles it meant to use, is another recap and is asked for in its turn.
    private void FollowRecapStart()
    {
        if (!Recaps || !PlayStarted || _play is not { AttemptId.Length: > 0 } play || _sections?.Data is not { } data) return;
        AskFor(WatchRecapRequest.Previously, data.Previously);
        // Last season only answers on a season's first episode.
        AskFor(WatchRecapRequest.LastSeason, data.LastSeason);
        var key = RecapKey(play, WatchRecapRequest.Previously);
        if (TranslationWanted(data.Previously, key)) RequestTranslation(play, WatchRecapRequest.Previously, null, ReadSections);

        void AskFor(string kind, WatchRecapSection section)
        {
            var name = InLanguage(RecapKey(play, kind), section);
            if (section.State != WatchCompanionStates.NotStarted || !_requested.Add(name)) return;
            RequestRecap(play, kind, null, name, ReadSections);
        }
    }

    // The read of the moment, which can be a newer one than the request saw.
    private Task ReadSections() => _sections?.Start() ?? Task.CompletedTask;

    // A failed follow-up can leave the not_started answer from before the request was accepted.
    private bool PendingSectionRead(string kind, WatchRecapSection? section) =>
        section?.State == WatchCompanionStates.NotStarted && _play is { } play &&
        _accepted.TryGetValue(InLanguage(RecapKey(play, kind), section), out var accepted) && _sections?.DataOrder < accepted;

    private void FollowPreviously()
    {
        var play = _play;
        var shown = _shownTab == CompanionTab.Previously;
        if (shown && _paging && (_refreshEarlier || (_earlierPages == 0 && !_earlierFailed))) ReadEarlier();
        if (shown && _originalPreviously) Keep(ref _sectionsOriginal, "", () => SectionsRead(play!, original: true));
        _sectionsOriginal?.Drive(shown && _originalPreviously, true);

        // Closed, the group reads nothing of last season and is not translated, so a group nobody opens costs nothing.
        var section = _sections?.Data?.LastSeason;
        var opened = shown && _lastSeasonOpen && section != null && ShowsGroup(section);
        if (opened) Keep(ref _lastSeason, "", () => SectionsRead(play!, openLastSeason: true));
        _lastSeason?.Drive(opened, true);
        if (opened && _originalLastSeason) Keep(ref _lastSeasonOriginal, "", () => SectionsRead(play!, openLastSeason: true, original: true));
        _lastSeasonOriginal?.Drive(opened && _originalLastSeason, true);

        // An opened read that found nothing started is not polled. Once the closed read moves on (the recap was asked for), it is
        // read again and then follows the recap until it is ready.
        var behind = opened && _lastSeason?.Data?.LastSeason.State == WatchCompanionStates.NotStarted && section!.State != WatchCompanionStates.NotStarted
            ? section.State : null;
        if (behind != null && behind != _lastSeasonBehind) _lastSeason!.Start();
        _lastSeasonBehind = behind;

        if (!opened || play is not { AttemptId.Length: > 0 } || _lastSeason?.Data is not { } data) return;
        if (TranslationWanted(data.LastSeason, RecapKey(play, WatchRecapRequest.LastSeason)))
            RequestTranslation(play, WatchRecapRequest.LastSeason, null, () => _lastSeason?.Start() ?? Task.CompletedTask);
    }

    private static bool ShowsGroup(WatchRecapSection section) => section.State is not (WatchCompanionStates.Empty or WatchCompanionStates.Off or "");

    // "So far" for the point the viewer paused at: what the server holds for it, an earlier stored point standing in at once, and a
    // request for the point itself when it is neither stored nor being written. Points are asked for by 30-second step, once per
    // attempt, file and step, and a refusal answers every pause in its step.
    private void FollowSoFar()
    {
        var play = _play;
        var point = _pause.Point;
        var usable = Recaps && point >= SoFarFloorSeconds;
        var key = point?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "";
        // A point the viewer comes back to is read again: its answer may be from before its recap was asked for.
        if (point == null) Retire(ref _soFar);
        if (usable) Keep(ref _soFar, key, () => SectionsRead(play!, at: point));
        // A new read in an accepted step may fail before it even knows the section's language.
        var pendingRead = SoFarStep is { } requested && _accepted.TryGetValue(requested, out var accepted) && _soFar?.DataOrder < accepted;
        _soFar?.Drive(usable, _open || CardShowing, pendingRead);

        var original = usable && _originalSoFar && _shownTab == CompanionTab.SoFar;
        if (original) Keep(ref _soFarOriginal, key, () => SectionsRead(play!, original: true, at: point));
        else if (_soFarOriginal?.Key != key) Retire(ref _soFarOriginal);
        _soFarOriginal?.Drive(original, true);

        if (!usable || _soFar?.Data?.SoFar is not { } section || SoFarStep is not { } step) return;
        var wanted = InLanguage(step, section);
        if (section.State == WatchCompanionStates.NotStarted && _requested.Add(wanted))
            RequestRecap(play!, WatchRecapRequest.SoFar, point, wanted, AfterSoFar, step);
        if (TranslationWanted(section, step)) RequestTranslation(play!, WatchRecapRequest.SoFar, point, AfterSoFar);

        // Two pauses in one step share its request, so its answer is for both, and the read of the later pause is the one to make
        // again. An answer for an earlier step starts nothing for this one.
        Task AfterSoFar() => SoFarStep == step && _soFar is { } read ? read.Start() : Task.CompletedTask;
    }

    private string? SoFarStep => _play is { AttemptId.Length: > 0 } play && _pause.Point is { } point
        ? RecapKey(play, $"{WatchRecapRequest.SoFar}:{point - point % PointStepSeconds}") : null;

    private void FollowJustSaid()
    {
        var play = _play;
        var inPanel = _shownTab == CompanionTab.JustSaid;
        var onCard = CardShowing;
        if (inPanel) KeepLines(ref _panelLines, _cardLines, _point, play!);
        if (onCard) KeepLines(ref _cardLines, _panelLines, _pause.Point!.Value, play!);
        // The card and the panel it opened share one read of the same point.
        if (ReferenceEquals(_panelLines, _cardLines)) _panelLines?.Drive(inPanel || onCard, true);
        else
        {
            _panelLines?.Drive(inPanel, true);
            _cardLines?.Drive(onCard, true);
        }
    }

    private void KeepLines(ref CompanionRead<WatchDialogueLines>? read, CompanionRead<WatchDialogueLines>? other, int at, WatchCompanionPlay play)
    {
        var key = LinesKey(at);
        if (read?.Key == key) return;
        if (!ReferenceEquals(read, other)) read?.Retire();
        var language = _language;
        read = other?.Key == key ? other
            : new(_store, _clock, key, ct => _api.GetDialogueLinesAsync(play.Owner, play.ContentId, play.FileId, at, language, ct),
                lines => lines.State == WatchCompanionStates.Preparing);
    }

    private string LinesKey(int at) => $"{at}:{_language}";

    private static void Keep(ref CompanionRead<WatchCompanionSections>? read, string key, Func<CompanionRead<WatchCompanionSections>> create)
    {
        if (read?.Key == key) return;
        read?.Retire();
        read = create();
    }

    private CompanionRead<WatchCompanionSections> SectionsRead(WatchCompanionPlay play, bool openLastSeason = false, bool original = false, int? at = null)
    {
        var request = new WatchCompanionReadRequest(play.ContentId, play.FileId, AppStrings.Language, openLastSeason, original, at);
        return new(_store, _clock, at?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "",
            ct => _api.GetSectionsAsync(play.Owner, request, ct), data => IsWriting(data.Previously) || IsWriting(data.LastSeason) || IsWriting(data.SoFar));

        static bool IsWriting(WatchRecapSection? section) =>
            section?.State == WatchCompanionStates.Preparing || section?.Translation?.State == WatchCompanionStates.Preparing;
    }

    // -- Requests --

    private void ReadCapability()
    {
        if (_play is not { } play) return;
        var ended = _playEnded.Token;
        _store.Defer(() => _ = ReadAsync());

        async Task ReadAsync()
        {
            WatchCompanionCapability capability;
            try { capability = await _capabilities.GetAsync(play.Owner, ended).ConfigureAwait(false); }
            catch (Exception) { return; } // Without an answer the companion stays as it was: absent on a first read.
            Change(() => { if (_play?.Owner == play.Owner) _capability = capability; });
        }
    }

    private static string RecapKey(WatchCompanionPlay play, string kind) => $"{play.AttemptId}:{play.FileId}:{kind}";
    /// <summary>What a recap was asked for as, refused as and accepted as. The request for its translation is named apart.</summary>
    private static string InLanguage(string recap, WatchRecapSection? section) => $"{recap}:in:{section?.Language}";

    private bool TranslationWanted(WatchRecapSection section, string key) =>
        section is { State: WatchCompanionStates.Ready, Translation: { State: WatchCompanionStates.NotStarted } translation } &&
        _requested.Add($"{key}:translation:{translation.Language}");

    /// <summary>Sends a recap request and reads again once it is answered. A refusal is final.</summary>
    private void RequestRecap(WatchCompanionPlay play, string kind, int? at, string key, Func<Task> readAgain, string? step = null)
    {
        var ended = _playEnded.Token;
        _store.Defer(() => _ = SendAsync());

        async Task SendAsync()
        {
            try { await SendRecapAsync(play, kind, at, ended).ConfigureAwait(false); }
            catch (Exception)
            {
                if (!ended.IsCancellationRequested) Change(() => _refused.Add(key));
                return;
            }
            var accepted = CompanionOrder.Next();
            await ReadAgainAsync(readAgain, ended).ConfigureAwait(false);
            Change(() =>
            {
                if (ended.IsCancellationRequested) return;
                _accepted[key] = accepted;
                if (step != null) _accepted[step] = Math.Max(accepted, _accepted.GetValueOrDefault(step));
            });
        }
    }

    /// <summary>The recap's own request, sent again, starts its translation. A refusal is final, and the recap shows as written.</summary>
    private void RequestTranslation(WatchCompanionPlay play, string kind, int? at, Func<Task> readAgain)
    {
        var ended = _playEnded.Token;
        _store.Defer(() => _ = SendAsync());

        async Task SendAsync()
        {
            try { await SendRecapAsync(play, kind, at, ended).ConfigureAwait(false); }
            catch (Exception) { return; }
            await ReadAgainAsync(readAgain, ended).ConfigureAwait(false);
        }
    }

    private Task ReadAgainAsync(Func<Task> readAgain, CancellationToken ended)
    {
        var read = Task.CompletedTask;
        Change(() => { if (!ended.IsCancellationRequested) read = readAgain(); });
        return read;
    }

    /// <summary>A busy server or a lost connection is asked again, after its <c>Retry-After</c>. Any other refusal is thrown at once.</summary>
    private async Task SendRecapAsync(WatchCompanionPlay play, string kind, int? at, CancellationToken ended)
    {
        var request = new WatchRecapRequest(play.ContentId, play.FileId, kind, play.AttemptId!, AppStrings.Language, at);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await _api.RequestRecapAsync(play.Owner, request, ended).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (attempt < RecapRetries && !ended.IsCancellationRequested && WatchCompanionErrors.IsTransient(ex))
            {
                // The request is bound to its owner: after a profile switch it is refused here instead of asking in another name.
                await Task.Delay(WatchCompanionErrors.RetryDelay(ex, attempt), _clock, ended).ConfigureAwait(false);
            }
        }
    }

    private void ReadEarlier()
    {
        if (_play is not { } play || _earlierRequest != null) return;
        var request = _earlierRequest = new();
        // Rebuild the loaded prefix using fresh server cursors, then publish all pages together.
        var refresh = _refreshEarlier;
        var pages = refresh ? _earlierPages : 1;
        var cursor = refresh ? null : _earlierCursor;
        _refreshEarlier = _earlierFailed = false;
        _store.Defer(() => _ = ReadAsync());

        async Task ReadAsync()
        {
            var items = new List<WatchEarlierEpisode>();
            var loaded = 0;
            while (loaded < pages && !request.IsCancellationRequested)
            {
                var page = await ReadPageAsync().ConfigureAwait(false);
                if (page == null) break;
                items.AddRange(page.Items);
                loaded++;
                cursor = page.Page is { HasMore: true, NextCursor: { Length: > 0 } next } ? next : null;
                if (cursor == null) break;
            }
            Change(() =>
            {
                if (!ReferenceEquals(_earlierRequest, request)) return;
                _earlierRequest = null;
                if (loaded == 0 || (loaded < pages && cursor != null))
                {
                    _earlierFailed = !refresh;
                    return;
                }
                _earlierPages = refresh ? loaded : _earlierPages + loaded;
                _earlier = refresh ? [.. items] : [.. _earlier, .. items];
                _earlierCursor = cursor;
            });
        }

        async Task<WatchEarlierEpisodes?> ReadPageAsync()
        {
            WatchEarlierEpisodes? page = null;
            for (var failures = 0; page == null; failures++)
            {
                try { page = await _api.GetEarlierAsync(play.Owner, play.ContentId, play.FileId, cursor, request.Token).ConfigureAwait(false); }
                catch (Exception ex)
                {
                    if (request.IsCancellationRequested) return null;
                    if (failures >= 1 || !WatchCompanionErrors.IsTransient(ex)) break;
                    try { await Task.Delay(WatchCompanionErrors.RetryDelay(ex, failures), _clock, request.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return null; }
                }
            }
            return page;
        }
    }

    // -- What shows --

    private WatchCompanionView BuildView()
    {
        if (!Live || _play is not { } play) return WatchCompanionView.Hidden;
        return new()
        {
            Available = true,
            Open = _open,
            Tabs = Tabs,
            ActiveTab = ActiveTab,
            CanSeek = _canSeek,
            InRoom = _inRoom,
            Movie = _library?.Movie == true,
            SplitFilm = play.SplitFilm,
            LaterPart = play.LaterPart,
            Previously = _shownTab == CompanionTab.Previously ? BuildPreviously() : null,
            SoFar = _shownTab == CompanionTab.SoFar ? BuildSoFar() : null,
            JustSaid = _shownTab == CompanionTab.JustSaid && _panelLines is { } lines
                ? new(_point, lines.Data, lines.Failed && lines.Data?.State != WatchCompanionStates.Ready) : null,
            Ask = _shownTab == CompanionTab.Ask ? new(_ask.Draft, _ask.CanSend, Now, _ask.Exchange) : null,
            Chip = BuildChip(),
            Card = CardShowing ? BuildCard() : null,
        };
    }

    // A recap asked for that will not be written: the server refused it, or its writer is gone. The server accepted the request, and
    // an answer read since still says nothing is being written, as after a node stopped. It is not asked for again.
    private bool Unwritable(WatchRecapSection? section, long readOrder, string? key) => key != null &&
        (_refused.Contains(key) || (section?.State == WatchCompanionStates.NotStarted && _accepted.TryGetValue(key, out var accepted) && readOrder >= accepted));

    private bool Unwritable(string kind, Func<WatchCompanionSections, WatchRecapSection> part)
    {
        if (_sections is not { } read || _play is not { } play) return false;
        var section = read.Data is { } data ? part(data) : null;
        return Unwritable(section, read.DataOrder, InLanguage(RecapKey(play, kind), section));
    }

    // A terminal poll failure leaves the previous answer cached, but there is no writer left to follow.
    private static bool PollStopped(CompanionRead<WatchCompanionSections>? read, WatchRecapSection? section) =>
        read is { Failed: true, TransientFailure: false } && section?.State is WatchCompanionStates.Preparing or WatchCompanionStates.NotStarted;

    private static RecapNotice NoticeFor(WatchRecapSection section, bool lastSeason, bool refused) => section.State switch
    {
        WatchCompanionStates.Ready => RecapNotice.None,
        // It is being asked for, until the server says no.
        WatchCompanionStates.NotStarted => refused ? RecapNotice.Failed : RecapNotice.Preparing,
        WatchCompanionStates.Failed => RecapNotice.Failed,
        WatchCompanionStates.Off => RecapNotice.Off,
        WatchCompanionStates.Empty => section.Reason == WatchCompanionStates.NotAPremiere ? RecapNotice.NotAPremiere
            : lastSeason ? RecapNotice.NoEarlierSeason : RecapNotice.NothingEarlier,
        _ => RecapNotice.Preparing,
    };

    // The row describes the text on screen: it stays the translation's until the original arrives.
    private static RecapTranslation TranslationOf(WatchRecapSection? translated, bool asked, CompanionRead<WatchCompanionSections>? original,
        Func<WatchCompanionSections, WatchRecapSection?> part)
    {
        if (translated?.Translation is not { } translation) return default;
        switch (translation.State)
        {
            case WatchCompanionStates.Preparing: return new(RecapTranslationState.Translating);
            case WatchCompanionStates.Failed: return new(RecapTranslationState.Failed);
            case WatchCompanionStates.Ready when !string.IsNullOrEmpty(translated.Language):
                var showing = asked && original?.Data is { } data && part(data) != null;
                return showing ? new(RecapTranslationState.Original, translated.Language)
                    : new(RecapTranslationState.Translated, translated.Language, asked && original?.Failed == true);
            default: return default;
        }
    }

    private CompanionPreviously BuildPreviously()
    {
        var earlier = _paging ? new CompanionEarlier(_earlier, _earlierRequest != null, _earlierFailed, _earlierCursor != null) : null;
        if (_sections?.Data is not { } data)
            return new(null, _sections?.Failed == true ? RecapNotice.Failed : RecapNotice.Preparing, null, default, false, null, false, earlier);
        // The original answers a moment after the switch; the translation stays until then.
        var shown = _originalPreviously && _sectionsOriginal?.Data != null ? _sectionsOriginal : _sections;
        var section = shown.Data!.Previously;
        var ready = section.State == WatchCompanionStates.Ready;
        var group = ShowsGroup(data.LastSeason) ? BuildLastSeason(data.LastSeason) : null;
        var notice = PollStopped(shown, section) ? RecapNotice.Failed
            : NoticeFor(section, false, Unwritable(WatchRecapRequest.Previously, read => read.Previously));
        return new(section, notice,
            ready ? RecapSpan.Of(section.Bullets) : null,
            ready ? TranslationOf(data.Previously, _originalPreviously, _sectionsOriginal, read => read.Previously) : default,
            data.EarlierAvailable, group, ready || (_lastSeasonOpen && group != null && data.LastSeason.State == WatchCompanionStates.Ready), earlier);
    }

    private CompanionLastSeason BuildLastSeason(WatchRecapSection closed)
    {
        if (!_lastSeasonOpen) return new(closed.Range, false, null, RecapNotice.None, default);
        var translated = _lastSeason?.Data?.LastSeason;
        if (_lastSeason?.Failed == true && translated?.State != WatchCompanionStates.Ready)
            return new(closed.Range, true, null, RecapNotice.Failed, default);
        if (translated == null) return new(closed.Range, true, null, RecapNotice.Preparing, default);
        var section = _originalLastSeason && _lastSeasonOriginal?.Data is { } original ? original.LastSeason : translated;
        var notice = section.State == WatchCompanionStates.NotStarted && PollStopped(_sections, section) ? RecapNotice.Failed
            : NoticeFor(section, true, Unwritable(WatchRecapRequest.LastSeason, read => read.LastSeason));
        return new(closed.Range, true, section, notice,
            section.State == WatchCompanionStates.Ready
                ? TranslationOf(translated, _originalLastSeason, _lastSeasonOriginal, read => read.LastSeason) : default);
    }

    /// <summary>Whether the point is being written or about to be, and whether it will not be, whatever earlier point stands in.</summary>
    private (bool Writing, bool Refused) SoFarProgress(WatchRecapSection? section)
    {
        if (section?.State == WatchCompanionStates.Failed || PollStopped(_soFar, section)) return (false, true);
        var refused = section?.State == WatchCompanionStates.NotStarted &&
            Unwritable(section, _soFar!.DataOrder, SoFarStep is { } step ? InLanguage(step, section) : null);
        return (section?.State == WatchCompanionStates.Preparing || (section?.State == WatchCompanionStates.NotStarted && SoFarStep != null && !refused), refused);
    }

    private CompanionSoFar BuildSoFar()
    {
        if (_pause.Point is not { } point || point < SoFarFloorSeconds)
            return new(_pause.Point, (_pause.Point ?? Now) < SoFarFloorSeconds ? SoFarBody.TooEarly : SoFarBody.NotStarted, null, 0, null, false, default);
        var translated = _soFar?.Data?.SoFar;
        var section = _originalSoFar && _soFarOriginal?.Data?.SoFar is { } original ? original : translated;
        var (writing, refused) = SoFarProgress(translated);
        if (section?.Events is { Count: > 0 })
            return new(point, SoFarBody.Events, section, section.UpToSeconds ?? point, writing ? point - point % PointStepSeconds : null,
                refused || section.State == WatchCompanionStates.Failed, TranslationOf(translated, _originalSoFar, _soFarOriginal, read => read.SoFar));
        var body = writing ? SoFarBody.Writing
            : _soFar?.Data == null && _soFar?.Failed != true ? SoFarBody.Loading
            : _soFar?.Data == null || refused || section?.State == WatchCompanionStates.Failed ? SoFarBody.Failed
            : section?.State == WatchCompanionStates.Off ? SoFarBody.Off
            : section?.State == WatchCompanionStates.Empty ? SoFarBody.Empty : SoFarBody.NotStarted;
        return new(point, body, section, point, null, refused, default);
    }

    private CompanionChip? BuildChip()
    {
        if (!Recaps || !PlayStarted || _open || _overlayShowing || CardShowing || _position >= ChipWindowSeconds) return null;
        if (_sections?.Data is not { ChipHidden: false } data) return null;
        if (data.Previously.State == WatchCompanionStates.Ready) return new(false, RecapSpan.Of(data.Previously.Bullets), null);
        return data.LastSeason.State == WatchCompanionStates.Ready ? new(true, null, data.LastSeason.Range?.Season) : null;
    }

    private CompanionPauseCard? BuildCard()
    {
        // The card shows once, whole: a row that came in above another would move it. Rows still being written say so in place.
        if (_cardLines is { Data: null, Failed: false } || (Recaps && _soFar is { Data: null, Failed: false })) return null;
        var read = Recaps ? _soFar?.Data : null;
        CompanionSoFarRow? soFar = null;
        if (read?.SoFar is { } section)
        {
            if (section.Events is { Count: > 0 } events) soFar = new(section.UpToSeconds ?? _pause.Point ?? 0, events[^1].Text);
            else if (SoFarProgress(section).Writing) soFar = new(_pause.Point ?? 0, null);
        }
        CompanionRecapRow? recap = null;
        if (read?.Previously is { State: WatchCompanionStates.Ready } previously)
            recap = new(false, RecapSpan.Of(previously.Bullets), 0, 0, previously.Bullets?.FirstOrDefault()?.Text);
        else if (read?.LastSeason is { State: WatchCompanionStates.Ready, Range: { } range })
            recap = new(true, null, range.Season, range.EpisodeCount, null);
        var lines = _cardLines?.Data is { State: WatchCompanionStates.Ready, Lines: { Count: > 0 } said } ? new CompanionLinesRow(said.Count, said[^1].Text) : null;
        return soFar == null && recap == null && lines == null ? null : new(soFar, recap, lines);
    }
}
