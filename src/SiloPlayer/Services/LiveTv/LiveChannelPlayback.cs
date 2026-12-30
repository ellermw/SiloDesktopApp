using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.LiveTv;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services.LiveTv;
using LiveBrowse = SiloPlayer.Core.Services.Tv.LiveBrowse;
using LiveTimeText = SiloPlayer.Core.Services.Tv.LiveTimeText;

namespace SiloPlayer.Services.LiveTv;

/// <summary>What the channel's own player does on the screen and in mpv. Called on the clock's thread, unless a member says otherwise.</summary>
public interface ILivePlayerSurface
{
    /// <summary>Plays this relay in place of what mpv has. Returns at once; calls keep their order.</summary>
    /// <param name="load">Comes back with a failure of this load.</param>
    void Load(string url, long load, bool direct);
    void SelectLiveCaptions(string url);
    void SetPaused(bool paused);
    /// <summary>Seconds on the timeline of the relay.</summary>
    double Position { get; }
    /// <summary>The picture at playback restart, or null if still seeking. Read on mpv's thread.</summary>
    double? RestartPosition => Position;
    /// <summary>Seconds loaded past the picture.</summary>
    double LoadedAhead { get; }
    /// <summary>To this second of the relay's timeline, whether or not mpv has it loaded. The picture stays until the new one is there, and a paused one stays paused.</summary>
    void Seek(double seconds);
    /// <summary>A picture that ran out of video goes on once this much is loaded.</summary>
    void SetRefill(double seconds);
    /// <summary>False once mpv has given up on the picture of the file it opened, and plays the sound alone.</summary>
    bool HasVideo => true;
    bool HasDirectVideo(string url) => HasVideo;
    /// <summary>Whether mpv plays this address now. Called from mpv's own thread.</summary>
    bool IsCurrentInput(string url);
    /// <summary>
    /// Freezes the picture and lays a blurred copy of it under the cover. Done once the copy is made, or
    /// could not be: only then may the picture's stream go.
    /// </summary>
    Task HoldPictureAsync();
    /// <summary>The channel the tile and, with no picture yet, the glow are for.</summary>
    void ShowChannel(TvPlayChannel? channel);
    /// <summary>A message to the on-screen controls.</summary>
    void Send(string message, params string[] arguments);
    /// <summary>
    /// Gets the image of a scheduled channel's on-screen logo, which the controls then ask for at the size
    /// they draw it. Completes when the first requested bitmap is published or the image fails.
    /// </summary>
    Task<bool> PrepareScreenLogoAsync(ScreenLogoImage image) => Task.FromResult(false);
    void ClearScreenLogo() { }
    void Toast(string message, bool isError, int milliseconds = 4000);
    void SetTitle(string title);
    /// <summary>Draws the captions inside the picture in the profile's subtitle look, or stops drawing them.</summary>
    void ShowCaptions(bool shown) => Send("osc-live-captions", shown ? "true" : "false");
    /// <summary>A picture is running: the display stays awake.</summary>
    void SetRunning(bool running);
    /// <summary>What the player measures of itself, for the playback information. Read in turn, off the clock's thread.</summary>
    Task<LivePlayerReading> ReadPlayerAsync() => Task.FromResult(new LivePlayerReading());
    /// <summary>Leaves the player, as the viewer's Exit does.</summary>
    void Close();
}

/// <summary>What a viewer can do with time on a channel. Without a window there is only live.</summary>
public interface ILiveTransport
{
    void Skip(bool back);
    void GoLive();
    /// <summary>Goes to this many seconds behind live.</summary>
    void SeekBehind(double seconds);
}

/// <summary>The channel list beside the picture. Its button shows only when one is registered.</summary>
public interface ITvChannelTray
{
    void Toggle(LiveChannelPlayback channel);
    /// <summary>A digit typed while watching: the list opens on that number, or goes on with the one being typed in it.</summary>
    void Type(LiveChannelPlayback channel, string digit);
    /// <summary>The current address of a guide opened for this tune, not a dock carried over from an earlier tune.</summary>
    string? FollowingGuide => null;
    void ChannelChanged(string channelId, LiveBrowse? restore = null) => Close();
    void Close();
}

/// <summary>
/// Plays the programs of scheduled channels, each a file of the library. Without one, such a channel says
/// that it cannot be played. Called on the clock's thread; what becomes of a start is told to the channel.
/// </summary>
public interface IScheduledChannelPlayer
{
    /// <param name="vacated">The stream before it has been given back to the server, or was waited for long enough: an account may have only one.</param>
    void Start(LiveChannelPlayback channel, ProgramStart start, Task vacated);
    /// <summary>
    /// Ends the program that was started last. Nothing is heard of it from here on, and the server is told
    /// at once. The answer lets go of its stream, for when the picture that still stands is not wanted.
    /// </summary>
    Action Stop();
    /// <summary>What the program shows now; null while there is nothing to tell.</summary>
    ProgramPicture? Picture { get; }
    /// <summary>The marked ranges of the program's file (intro, recap, credits, preview), which its logo may stay away from.</summary>
    IReadOnlyList<LogoQuietSpan> Marked => [];
    /// <summary>To this second of the file, to play on from there.</summary>
    void PlayFrom(double seconds);
    Task<WatchDetailResponse?> ReadAheadAsync(string contentId, CancellationToken token) => Task.FromResult<WatchDetailResponse?>(null);
}

/// <summary>What is known of the session on screen, for the playback information.</summary>
public sealed record LiveSnapshot(string? ChannelId, TvPlaySession? Session, TvPlayStalls Stalls, double Position, LiveWindow? Window, bool HasPicture);

/// <summary>What the player of channels needs from outside. The routes are called as the profile that opened the player.</summary>
public sealed class LiveChannelDeps
{
    public required Func<string, CancellationToken, Task<TvPlayTune>> Tune { get; init; }
    public required Func<TvPlayChannelQuery, CancellationToken, Task<TvPlayChannelList>> Channels { get; init; }
    public required Func<string, CancellationToken, Task<TvPlayOnNow>> OnNow { get; init; }
    public required Func<string, bool, Task> SetFavorite { get; init; }
    /// <summary>The session's calls. The player adds what it wants to hear of a session itself.</summary>
    public required Func<LiveSessionHooks, LiveSessionDeps> Session { get; init; }
    /// <summary>The session's relative address on its server, absolute; null when it cannot be one.</summary>
    public required Func<string?, Uri?> Resolve { get; init; }
    public required Func<Uri, long, TvPlaySession, ILiveRelay> Relay { get; init; }
    /// <summary>The viewer stayed on this channel: it is where Live opens next time.</summary>
    public required Action<string> Remember { get; init; }
    /// <summary>What trying the channel showed: it plays here, or its stream cannot be played.</summary>
    public required Action<string, bool> Found { get; init; }
    /// <summary>An answer said that live channels are off.</summary>
    public Action? OnDisabled { get; init; }
    /// <summary>The profile's skip steps in seconds, the library player's own.</summary>
    public Func<(int Back, int Forward)> SkipSeconds { get; init; } = static () => (10, 30);
    public required Func<LiveTimes> Times { get; init; }
    /// <summary>The zone in a few letters at this moment.</summary>
    public required Func<DateTimeOffset, string> ZoneLabel { get; init; }
    public Action? OpenGuide { get; init; }
    /// <summary>Opens the guide at a channel and a time. Null without a guide.</summary>
    public Action<string, DateTimeOffset>? ShowInGuide { get; init; }
    public ITvChannelTray? Tray { get; init; }
    public IScheduledChannelPlayer? Scheduled { get; init; }
    /// <summary>Reads <c>tv.on_screen_logos</c>: whether this viewer's player draws channel logos. Fails when it cannot be read.</summary>
    public Func<Task<bool>>? ScreenLogos { get; init; }
    public bool Online { get; init; } = true;
}

/// <summary>What the player of channels hears of its session.</summary>
public sealed record LiveSessionHooks(Func<bool> Offline, Func<bool> Hidden, Action<string> OnUnsupported, Action OnLineupChanged, Action<Task> OnStopping, int? MaxTimeshiftSeconds);

/// <summary>
/// The viewer's time with live channels, from opening one to leaving: which channel they are on, its
/// session, the relay and mpv's file, and everything the controls and the cover say. The rules of each
/// part are in Core (<see cref="ChannelTuner"/>, <see cref="LiveSessionController"/>,
/// <see cref="ChannelSwitching"/>, <see cref="ChannelNowPlaying"/>); this ties them to one player, as
/// the WebUI's <c>TVWatch.tsx</c>, <c>LiveChannel.tsx</c> and <c>LivePlayer.tsx</c> do.
///
/// It lives on the clock's thread, without a lock. mpv's events and the relay's come from other threads
/// and are posted there with the load they are about; what an earlier load says is dropped.
///
/// A viewer is at live while they follow it: the timeline's thumb is then at its end and stays there,
/// whatever the few seconds the picture trails by. Pausing, going back or dragging leaves live; going
/// to live, a move that reaches it, or playing on within a few seconds of it, returns to it.
/// </summary>
public sealed partial class LiveChannelPlayback : ILiveTransport
{
    /// <summary>How much rewind a session is asked for; null asks for the server's own window.</summary>
    public static int? TimeshiftSeconds => null;

    // The picture is looked at this often.
    private const long SampleMs = 500;
    // The timeline is, while its bar is seen.
    private const long BarMs = 250;
    // mpv names the second it was sent to within this long, or has gone somewhere else.
    private const long SeekNamedMs = 3_000;
    private const double SeekNamedSeconds = 1.5;
    // A held picture lets go close to when enough is loaded.
    private const long RefillCheckMs = 100;
    /// <summary>A picture that does not move for this long has failed, and so has one that does not start.</summary>
    private const long GiveUpMs = LiveSessionRules.StartGiveUpMs;
    // The master playlist is loaded again in place this often, and then the session is asked.
    private const int ReloadsInSpan = 3;
    private const long ReloadSpanMs = 60_000;
    // After this long the wait is said to be a long one, not a stuck one.
    private const long LongStartMs = 10_000;
    // A stall shorter than this shows nothing: it would only flash. One of three seconds is said in words.
    private const long StallShownMs = 300;
    private const long StallSaidMs = 3_000;
    // The copy of the last picture is not waited for any longer than this.
    private const long HoldMs = 80;
    private const long RememberAfterMs = 5_000;
    // Between two looks at the picture: this much more, and the device slept.
    private const long SleptMs = 60_000;
    private const int LimitToastMs = 10_000;
    // What a picture that ran out of video waits for, before it is held longer.
    private const double FirstBitSeconds = 0.5;

    private enum Stall { None, Briefly, Long }

    /// <summary>One file of mpv's: a relay and what has come of it.</summary>
    private sealed class Loaded(long number, ILiveRelay relay, string url, long nowMs)
    {
        public long Number { get; } = number;
        public ILiveRelay Relay { get; } = relay;
        /// <summary>mpv received a whole picture segment and no picture failure explains its loss.</summary>
        public bool PictureDelivered => Relay.PicturesSent > 0 && !Relay.PictureDeliveryFailed;
        public string Url { get; set; } = url;
        /// <summary>It is the source's own HEVC.</summary>
        public bool Hevc { get; set; }
        public bool Direct => Relay is ILiveDirectRelay;
        public bool WatchPicture => Direct || Hevc;
        /// <summary>mpv has been given the address.</summary>
        public bool Submitted { get; set; }
        public bool FileLoaded { get; set; }
        public long? NoVideoSinceMs { get; set; }
        /// <summary>The first picture has shown.</summary>
        public bool Started { get; set; }
        /// <summary>Its stream is over under a paused picture, which stays until Play.</summary>
        public bool Over { get; set; }
        public long LastAdvanceMs { get; set; } = nowMs;
        public long LastSampleMs { get; set; } = nowMs;
        public double LastPosition { get; set; }
        public double PlayedMs { get; set; }
        public bool Settled { get; set; }
    }

    private readonly ILiveClock _clock;
    private readonly ILivePlayerSurface _surface;
    private readonly LiveChannelDeps _deps;
    private readonly TvServerClock _serverClock;
    private readonly TvLineupRevision _revision = new();
    private readonly ChannelLineup _lineup;
    private readonly ChannelLineup _beside;
    private readonly ChannelSwitching _switching;
    private readonly ChannelTuner _tuner;
    private readonly ChannelNowPlaying _nowPlaying;
    private readonly LiveSessionController _controller;
    private readonly LiveRefill _refill = new();
    private readonly List<Task> _stops = [];
    private readonly List<long> _reloads = [];

    private string? _channelId;
    private LiveBrowse? _pendingBrowse;
    // A session can become ready while the tuner is already looking up the next pick. Keep the
    // controller's candidate and its held session separate from the viewer's latest pick.
    private (string ChannelId, LiveBrowse Address)? _startingBrowse, _heldBrowse;
    internal LiveBrowse Browse { get; private set; } = LiveBrowse.Everything;
    // The dock follows ChannelId immediately, but a refused switch still has its old list to return to.
    internal LiveBrowse GuideAddress => (_pendingBrowse ?? Browse).ReopenGuide();
    // Counts every change of channel: what was begun for the one before is dropped.
    private long _goes;
    private int _moving;
    /// <summary>The channel gone to, as the list it was picked from had it.</summary>
    private TvPlayChannel? _picked;
    /// <summary>The channel is the one last watched, which may have left the lineup: the first listed one then takes its place.</summary>
    private bool _restored;
    private LiveState _session = new LiveIdle();
    private string? _loadKey;
    private long _loads;
    // Read by mpv's thread.
    private volatile Loaded? _load;
    /// <summary>What waits for the copy of the last picture; null while none is being made.</summary>
    private List<Action>? _afterHold;
    private bool _paused;
    private long _pausedAtMs;
    private bool _pausedBehind;
    /// <summary>The viewer follows live, rather than having paused or gone back.</summary>
    private bool _following = true;
    private readonly LiveEdge _edge = new();
    /// <summary>The second mpv was sent to last, until it says that it is there: the next move counts from it.</summary>
    private double? _seekTo;
    private long _seekAtMs;
    // Each request has its own identity, even for two seeks to the same second.
    private sealed record PendingSeek(double Target);
    private volatile PendingSeek? _pendingSeek;
    private bool _buffering;
    /// <summary>How far back the last session on screen could go, to see one that shrinks.</summary>
    private double _lastWindow;
    /// <summary>The distance behind live last shown.</summary>
    private double? _shownBehind;
    /// <summary>After a stall the picture follows live from this much further back than it has to.</summary>
    private double _cushion;
    /// <summary>The stream was set up anew under a paused picture: Play loads it.</summary>
    private bool _reloadOnPlay;
    /// <summary>Play brought back a channel that had ended under a paused picture, which is said once it shows.</summary>
    private bool _rejoining;
    /// <summary>A refused change is going back: the cover says nothing of it, a toast does.</summary>
    private bool _returning;
    private bool _disabled;
    private bool _online;
    private bool _shown = true;
    private bool _controlsShown = true;
    private bool _browsing;
    // What the list takes of the window: a share of its right, or of its bottom.
    private (double Right, double Bottom) _besideList;
    private Stall _stall;
    private IDisposable? _sampler;
    private IDisposable? _refillTimer;
    private IDisposable? _stallTimer;
    private IDisposable? _coverTimer;
    private IDisposable? _headTimer;
    private IDisposable? _barTimer;
    private IDisposable? _rememberTimer;
    private string? _remembered;
    private readonly Dictionary<string, bool> _favoriting = [];
    private string _saidHud = "";
    private string _saidCover = "";
    private string _saidStall = "";
    private LiveBar? _saidBar;
    private string _saidTitle = "";
    private string _saidBrowsing = "false";
    // mpv waits for a few seconds of video, not for the first bit.
    private bool _heldLonger;
    private TvPlayChannel? _saidChannel;
    private bool _stopped;
    private Task _stopping = Task.CompletedTask;

    public LiveChannelPlayback(ILiveClock clock, ILivePlayerSurface surface, LiveChannelDeps deps)
    {
        _clock = clock;
        _surface = surface;
        _deps = deps;
        _online = deps.Online;
        _serverClock = new(clock);
        // Where scheduled channels have no player, channel up and down pass over them.
        var mode = deps.Scheduled == null ? "live" : null;
        _lineup = new(clock, deps.Channels, _revision, mode);
        _beside = new(clock, deps.Channels, _revision, mode);
        _switching = new(clock, _lineup, _beside, (channel, move) => Go(channel.Id, move, channel, LiveBrowse.Everything));
        _tuner = new(clock, deps.Tune, OnReadFailed);
        _nowPlaying = new(clock, _serverClock, deps.OnNow, OnReadFailed);
        _controller = new(deps.Session(new(() => !_online, () => !_shown, OnUnsupported, () => _switching.Reload(), Track, TimeshiftSeconds)), clock);
        Transport = this;
        _programs = NewPrograms();

        _tuner.Changed += OnTuner;
        _controller.Changed += OnSession;
        _switching.Changed += Publish;
        _nowPlaying.Changed += Publish;
        _lineup.Changed += OnLineup;
        _revision.Moved += () =>
        {
            _tuner.ScheduleMayHaveChanged(lineupChanged: true);
            _nowPlaying.Refresh();
        };
    }

    /// <summary>Skips, the timeline and the way back to live.</summary>
    public ILiveTransport Transport { get; set; }

    /// <summary>Drawn between the volume and fullscreen: an id, the icon's name, and whether it is lit.</summary>
    public IReadOnlyList<LiveExtraButton> ExtraButtons { get; private set; } = [];

    public string? ChannelId => _channelId;
    public bool IsStopped => _stopped;
    public bool IsPaused => _paused;

    public LiveSnapshot Snapshot() => new(_channelId, (Mine as LivePlaying)?.Session, _controller.Stalls,
        _load is { Started: true } ? _surface.Position : 0, _load?.Relay.Window, _load is { Started: true });

    /// <summary>What the session says of the channel the viewer is on; null while it says nothing of it.</summary>
    private LiveState? Mine => _channelId is { } id && _session.ChannelId == id ? _session : null;

    private bool HasPicture => _load is { Started: true } || _programs is { HasPicture: true };

    // --- the viewer's channel

    /// <summary>Opens the player on a channel.</summary>
    /// <param name="restored">It is the channel last watched, not one the viewer picked.</param>
    public void Start(string channelId, bool restored = false, LiveBrowse? browse = null)
    {
        // Home and the last-channel shortcut have no filter. Do not restore a later dock choice over them.
        Browse = browse ?? LiveBrowse.Everything;
        Go(channelId, ChannelMove.Pick);
        _restored = restored;
        Publish();
    }

    /// <summary>The viewer picked a channel, in a list or the guide.</summary>
    public void Pick(string channelId) => Pick(channelId, LiveBrowse.Everything);

    internal void Pick(string channelId, LiveBrowse? browse)
    {
        if (_stopped) return;
        browse ??= LiveBrowse.Everything;
        if (channelId == _channelId && !_returning)
        {
            // Already there. One that did not start is tried again.
            _pendingBrowse = browse;
            if (_startingBrowse?.ChannelId == channelId) _startingBrowse = (channelId, browse);
            CommitBrowse();
            if (_programs is { HasPicture: true } || (_programs != null && _session is LiveIdle && _switching.PictureOn == _channelId))
                CommitProgramBrowse();
            if (Mine is LiveRefused or LiveEnded) _controller.Retry();
            return;
        }
        Go(channelId, ChannelMove.Pick, browse: browse);
    }

    // A refusal returns to the last playing session. Never replace its list with a pending pick's.
    private void CommitBrowse()
    {
        if (_session is not LivePlaying playing) return;
        if (_startingBrowse is { } starting && starting.ChannelId == playing.ChannelId)
        {
            _heldBrowse = starting;
            _startingBrowse = null;
        }
        if (_channelId == playing.ChannelId && _pendingBrowse != null)
        {
            Browse = _pendingBrowse;
            _heldBrowse = (playing.ChannelId, Browse);
            _pendingBrowse = null;
        }
    }

    /// <param name="held">The key repeats because it is held.</param>
    public void Step(ChannelStep step, bool held = false)
    {
        if (!_stopped) _switching.Press(step, held);
    }

    private void Go(string channelId, ChannelMove by, TvPlayChannel? channel = null, LiveBrowse? browse = null)
    {
        if (_stopped) return;
        LiveBrowse? restore = null;
        if (by == ChannelMove.Return)
        {
            var following = _deps.Tray?.FollowingGuide == GuideAddress.ToString();
            if (_heldBrowse is { } held && held.ChannelId == channelId) Browse = held.Address;
            if (following) restore = Browse.ReopenGuide();
        }
        _pendingBrowse = browse;
        // Said once, when everything is of the new channel: nothing of the last one may show under its name.
        _moving++;
        try { Move(channelId, by, channel, restore); }
        finally { _moving--; }
        Publish();
    }

    private void Move(string channelId, ChannelMove by, TvPlayChannel? channel, LiveBrowse? restore)
    {
        var go = ++_goes;
        _retryAfterProgram = null;
        // The list is of the channel it was opened from.
        var previous = _channelId;
        CancelProgramReadAhead();
        _channelId = channelId;
        if (previous != null && previous != channelId)
            _deps.Tray?.ChannelChanged(channelId, restore);
        _picked = channel;
        _restored = _returning = _rejoining = _disabled = false;
        _rememberTimer?.Dispose();
        _rememberTimer = null;
        DropPicture();
        // A place in the channel before is none in this one.
        _leftAtMs = null;
        _programs?.Reset();
        // It may go on to the next channel of a run of presses, from in here.
        _switching.On(channelId, by);
        if (go != _goes) return;
        _nowPlaying.Watch(channelId);
        _tuner.Start(channelId);
    }

    private void OnTuner(TunerState state)
    {
        if (_stopped || state.ChannelId != _channelId) return;
        if (state is not (TunerTuning or TunerError)) _disabled = false;
        switch (state)
        {
            case TunerLive live:
                CancelProgramReadAhead();
                _programs?.Off();
                Remember(state.ChannelId);
                _startingBrowse = (state.ChannelId, _pendingBrowse ?? Browse);
                if (_session is LiveIdle && !_programStop.IsCompleted)
                    WatchAfterProgram(live, _goes, _programStop);
                else
                {
                    WatchLive(state.ChannelId);
                    // A reused session need not raise OnSession again.
                    CommitBrowse();
                }
                break;
            case TunerTuning or TunerError:
                _programs?.Off();
                _controller.Unsettled(state.ChannelId);
                break;
            case TunerOnAir onAir when _programs != null:
                PlayProgram(onAir);
                break;
            default:
                DropPicture();
                _programs?.Off();
                _controller.Leave();
                if (state is TunerNotFound) FallBack();
                break;
        }
        Publish();
    }

    /// <summary>The channel last watched is gone from this profile's lineup: the first listed one takes its place.</summary>
    private bool FallBack()
    {
        if (!_restored || _tuner.State is not TunerNotFound || _lineup.View.First is not { } first || first.Id == _channelId) return false;
        Go(first.Id, ChannelMove.Pick, first, LiveBrowse.Everything);
        return true;
    }

    private void OnLineup()
    {
        if (!FallBack()) Publish();
    }

    private void OnReadFailed(Exception error)
    {
        if (!LiveSessionRules.IsProblem(error, "capability_disabled") || _disabled) return;
        _disabled = true;
        _deps.OnDisabled?.Invoke();
        Publish();
    }

    private void OnUnsupported(string channelId) => _deps.Found(channelId, false);

    /// <summary>Once the viewer has stayed on it, and once for each time they are put on it.</summary>
    private void Remember(string channelId)
    {
        if (_rememberTimer != null) return;
        _rememberTimer = _clock.After(RememberAfterMs, () =>
        {
            if (_channelId != channelId || _remembered == channelId) return;
            _remembered = channelId;
            _deps.Remember(channelId);
        });
    }

    // --- the session

    private void WatchLive(string channelId)
    {
        _controller.Watch(channelId);
        // Turned back to before its session was let go: nothing new is said of it, and its picture was dropped.
        if (_load == null && Mine is LivePlaying { Resting: false } playing) Load(playing.Session);
    }

    private void OnSession(LiveState state)
    {
        if (_stopped) return;
        if (state is LiveRefused { Refusal.Limit: LiveStreamLimit.Account } refused &&
            state.ChannelId == _channelId && _retryAfterProgram is { } stopping)
        {
            _retryAfterProgram = null;
            _ = RetryAfterProgramAsync(refused, _goes, stopping);
            return;
        }
        if (state is LivePlaying or LiveIdle or LiveRefused or LiveEnded) _retryAfterProgram = null;
        _session = state;
        CommitBrowse();
        if (_switching.On(state) is { } back)
        {
            // The channel that was playing is gone back to, once this turn is over: its session is asked anew.
            _returning = true;
            DropPicture();
            var go = _goes;
            _clock.Post(() =>
            {
                if (_stopped || go != _goes) return;
                SayRefused(back);
                Go(back.BackTo, ChannelMove.Return);
            });
            Publish();
            return;
        }
        switch (Mine)
        {
            case LivePlaying playing when playing.LoadKey != _loadKey:
                _loadKey = playing.LoadKey;
                Load(playing.Session);
                return;
            case LivePlaying same:
                // Its stream may have been set up anew in the other form.
                if (_load is { } load)
                {
                    load.Hevc = same.Session.IsHevc;
                    if (load.Relay is ILiveDirectRelay direct) direct.SetWindow(same.Session.TimeshiftWindowSeconds);
                }
                FitWindow();
                break;
            case LiveEnded { Reason: "outranked" }:
                // Starting it again would most likely be refused: the viewer goes back to where they came from, and is told there.
                var ended = LiveEndText.For("outranked");
                _surface.Toast(ended.Title.Localized + "\n" + ended.Detail?.Localized, true, LimitToastMs);
                _surface.Close();
                return;
            case LiveRefused or LiveEnded:
                _rejoining = false;
                DropPicture();
                break;
            case LiveStarting or LiveRecovering:
                DropPicture();
                break;
        }
        Publish();
    }

    private void SayRefused(ChannelReturn back)
    {
        var message = LiveRefusalText.For(back.Refusal);
        var reason = (message.Detail ?? message.Title).Localized;
        var asked = back.AskedFor ?? (_picked?.Id == back.AskedForId ? _picked : null);
        if (asked == null)
        {
            _surface.Toast(reason, true);
            return;
        }
        var name = NameOf(asked);
        _surface.Toast(AppStrings.Get("tv.live.switchFailed", new Dictionary<string, object?> { ["channel"] = name }, $"Couldn’t switch to {name}") + "\n" + reason, true);
    }

    /// <summary>A channel as one phrase: its number, when it has one, and its name.</summary>
    private static string NameOf(TvPlayChannel channel) => string.IsNullOrEmpty(channel.Number) ? channel.Name : channel.Number + " " + channel.Name;

    /// <summary>The viewer's own try after a refusal or an end.</summary>
    public void Retry()
    {
        if (_stopped) return;
        if (Mine is LiveRefused or LiveEnded or LivePlaying { Resting: true }) _controller.Retry();
        else if (_tuner.State is TunerError or TunerUnavailable) _tuner.Verify();
    }

    private void Track(Task stopping)
    {
        _stops.RemoveAll(stop => stop.IsCompleted);
        // Whether it worked makes no difference to the wait.
        _stops.Add(stopping.ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default));
    }

    // --- the stream in mpv

    private void Load(TvPlaySession session, ILiveRelay? previous = null)
    {
        DropPicture();
        if (_deps.Resolve(session.MediaUrl) is not { } address)
        {
            FailLater(session.IsDirect);
            return;
        }
        ILiveRelay relay;
        string url;
        try
        {
            relay = _deps.Relay(address, ++_loads, session);
            if (previous != null) relay.ContinueFrom(previous);
            relay.Raised += OnRelay;
            url = relay is ILiveDirectRelay ? "" : relay.Start();
        }
        catch (Exception error) when (error is System.Net.Sockets.SocketException or IOException or InvalidOperationException or ArgumentException)
        {
            FailLater(session.IsDirect);
            return;
        }
        var load = _load = new(_loads, relay, url, _clock.NowMs) { Hevc = session.IsHevc };
        _lastWindow = SessionWindow;
        void Submit(string local) => AfterHold(() =>
        {
            if (_load != load) return;
            load.Url = local;
            load.Submitted = true;
            load.LastAdvanceMs = load.LastSampleMs = _clock.NowMs;
            _surface.Load(local, load.Number, load.Direct);
        });
        if (relay is ILiveDirectRelay opening)
            _clock.Observe(opening.StartAsync, Submit, _ => { if (_load == load) Fail(load, noPicture: true); });
        else Submit(url);
        _sampler?.Dispose();
        _sampler = _clock.After(SampleMs, Sample);
        Publish();
    }

    private void FailLater(bool direct)
    {
        var key = _loadKey;
        _clock.Post(() =>
        {
            if (!_stopped && _load == null && _loadKey == key) _controller.PlayerFailed(noPicture: direct);
        });
        Publish();
    }

    /// <summary>The same session's stream again, at live.</summary>
    private void Reload()
    {
        if (Mine is LivePlaying playing) Load(playing.Session, _load?.Relay);
        // What a viewer who had gone back was watching went with the stream before.
        _leftAtMs = null;
    }

    /// <summary>
    /// The picture on screen is not the channel's any more. It freezes under the cover; its relay goes
    /// once the cover has its copy.
    /// </summary>
    private void DropPicture()
    {
        if (_load is { } leaving) NotePlace(leaving);
        _sampler?.Dispose();
        _sampler = null;
        // No wait of the abandoned picture's may show over the next.
        _pendingSeek = null;
        _buffering = false;
        EndStall(count: false);
        // A quick return can reuse this session, but not the abandoned picture's pause.
        if (_paused) _controller.SetPaused(false);
        _paused = _reloadOnPlay = false;
        _following = true;
        _cushion = 0;
        _edge.Reset();
        _seekTo = _shownBehind = null;
        if (_load is not { } load) return;
        _load = null;
        if (load.Started) HoldPicture();
        else _surface.SetPaused(true);
        _surface.SetRunning(false);
        load.Relay.Raised -= OnRelay;
        if (load.Relay is ILiveDirectRelay direct)
        {
            // The old picture is copied from mpv. Its source can be released at once.
            direct.Stop();
            Track(direct.Stopped);
        }
        else AfterHold(load.Relay.Stop);
    }

    private void HoldPicture()
    {
        var hold = _surface.HoldPictureAsync();
        if (hold.IsCompleted) return;
        var waiting = _afterHold ??= [];
        _clock.ObserveWithin(HoldMs, async _ => { await hold.ConfigureAwait(false); return true; }, _ => Done(), _ => Done());
        void Done()
        {
            if (_afterHold != waiting) return;
            _afterHold = null;
            foreach (var run in waiting) run();
        }
    }

    private void AfterHold(Action run)
    {
        if (_afterHold is { } waiting) waiting.Add(run);
        else run();
    }

    /// <summary>mpv opened a file. Called from its thread.</summary>
    public void OnFileLoaded() => OfLoad(load =>
    {
        load.FileLoaded = true;
        if (load.Direct) _surface.SelectLiveCaptions(load.Url);
        if (!_paused) _surface.SetPaused(false);
    });

    /// <summary>mpv has a picture, at the start or after a seek. Called from its thread.</summary>
    public void OnPictureShown()
    {
        // A restart can be for an earlier seek or cache recovery. Check the actual picture,
        // not At (which can still be the requested second), and keep its identity across Post.
        var seek = _pendingSeek;
        var restart = seek == null ? null : _surface.RestartPosition;
        // A direct seek has a new file identity and starts on the preceding random access picture.
        if (seek != null && _load?.Direct != true &&
            (restart is not { } at || Math.Abs(at - seek.Target) > SeekNamedSeconds)) return;
        OfLoad(load => PictureShown(load, seek, restart));
    }

    private void PictureShown(Loaded load, PendingSeek? seek, double? restart = null)
    {
        if (!ReferenceEquals(seek, _pendingSeek)) return;
        // A seek of a paused picture shows it and runs nothing.
        if (!_paused) _controller.PlaybackRunning();
        if (load.Started)
        {
            if (seek == null) return;
            _pendingSeek = null;
            if (load.Direct)
            {
                // The observed time-pos briefly reads zero when the local file changes. Keep the
                // thumb on the actual restart picture until mpv's position event catches up.
                if (restart is > 0) _seekTo = restart;
                load.LastAdvanceMs = load.LastSampleMs = _clock.NowMs;
                load.LastPosition = At;
                _surface.SetRunning(!_paused);
            }
            EndWait();
            // What it was sent to is there, and more is still waited for.
            if (_buffering) BeginStall();
            Publish();
            return;
        }
        if (seek == null && ReturnsToPlace(load)) return;
        if (seek != null)
        {
            _pendingSeek = null;
            EndWait();
        }
        load.LastAdvanceMs = _clock.NowMs;
        load.Started = true;
        load.LastPosition = _surface.Position;
        load.LastSampleMs = _clock.NowMs;
        if (_channelId is { } id) _deps.Found(id, true);
        if (_rejoining) SayRestarted();
        _rejoining = false;
        _surface.SetRunning(!_paused);
        SettleCaptionsButton();
        Publish();
    }

    /// <summary>mpv could not play a load, or not any further. Called from its thread.</summary>
    public void OnInputFailed(long number, PlaybackRouteFailure failure = PlaybackRouteFailure.MediaLoad) => _clock.Post(() =>
    {
        if (_load is { } load && load.Number == number)
            Fail(load, noPicture: load.WatchPicture && (failure == PlaybackRouteFailure.Decoder ||
                failure == PlaybackRouteFailure.NothingToPlay && (!load.Started || load.Direct) && load.PictureDelivered));
    });

    /// <summary>mpv came to the end of a file: a live stream has none. Called from its thread.</summary>
    public void OnEnded()
    {
        var at = _load;
        _clock.Post(() =>
        {
            if (at is { FileLoaded: true } && _load == at) Fail(at);
        });
    }

    /// <summary>mpv waits for more video, or has it. Called from its thread.</summary>
    public void OnBuffering(bool buffering) => _clock.Post(() =>
    {
        if (_load is not { Started: true }) return;
        _buffering = buffering;
        if (!buffering) EndStall(count: true);
        // Where the viewer's own move has nothing loaded, the wait is the move's.
        else if (_pendingSeek == null) BeginStall();
    });

    private void OfLoad(Action<Loaded> run)
    {
        var load = _load;
        if (load is not { Submitted: true } || !_surface.IsCurrentInput(load.Url)) return;
        _clock.Post(() =>
        {
            if (_load == load) run(load);
        });
    }

    private void OnRelay(ILiveRelay relay, LiveRelayEvent what)
    {
        _clock.Post(() =>
        {
            if (_load is not { } load || load.Relay != relay) return;
            if (what == LiveRelayEvent.Advanced)
            {
                if (relay.Window is { } window) _edge.Note(window, _clock.NowMs);
                return;
            }
            if (what == LiveRelayEvent.SessionGone)
            {
                Fail(load);
                return;
            }
            if (what == LiveRelayEvent.Captions)
            {
                if (load.FileLoaded) _surface.SelectLiveCaptions(load.Url);
                if (!_controlsShown) SettleCaptionsButton();
                Publish();
                return;
            }
            if (what is LiveRelayEvent.NoPicture or LiveRelayEvent.DirectUnavailable)
            {
                Fail(load, noPicture: true, directUnavailable: what == LiveRelayEvent.DirectUnavailable);
                return;
            }
            // The stream was set up anew under the session, and the master names where it is now.
            if (_paused)
            {
                // Loading it would take the paused picture away for nothing.
                _reloadOnPlay = true;
                PublishBar();
                return;
            }
            if (!MayReload())
            {
                Fail(load);
                return;
            }
            // What a viewer who had gone back was watching went with the old stream.
            if (!_following) SayRestarted();
            Reload();
        });
    }

    private bool MayReload()
    {
        var now = _clock.NowMs;
        _reloads.RemoveAll(at => now - at >= ReloadSpanMs);
        if (_reloads.Count >= ReloadsInSpan) return false;
        _reloads.Add(now);
        return true;
    }

    /// <summary>This stream plays no further: the session is read before anything is loaded again.</summary>
    /// <param name="noPicture">Its picture could not be shown.</param>
    private void Fail(Loaded load, bool noPicture = false, bool directUnavailable = false)
    {
        if (load.Over) return;
        // A paused picture stays as it is, and Play goes on from it.
        if (_paused) load.Over = true;
        else DropPicture();
        _controller.PlayerFailed(noPicture, directUnavailable, (load.Relay as ILiveDirectRelay)?.RetryAtMs ?? 0);
        Publish();
    }

    // --- following the picture

    private void Sample()
    {
        _sampler = null;
        if (_stopped || _load is not { } load) return;
        _sampler = _clock.After(SampleMs, Sample);
        if (!load.Submitted) return;
        var now = _clock.NowMs;
        var elapsed = now - load.LastSampleMs;
        load.LastSampleMs = now;
        if (elapsed >= SleptMs)
        {
            // The device slept: neither a stall nor a picture that failed. What is on, and whether the session lives, is asked.
            EndStall(count: false);
            load.LastAdvanceMs = now;
            load.LastPosition = _surface.Position;
            _tuner.Verify();
            _nowPlaying.Refresh();
            return;
        }
        // Even a paused seek can fail without producing a restart.
        if (_pendingSeek != null && now - _seekAtMs >= GiveUpMs)
        {
            _pendingSeek = null;
            EndWait();
            Publish();
        }
        if (_paused || load.Over)
        {
            load.NoVideoSinceMs = null;
            load.LastAdvanceMs = now;
            return;
        }
        // During the initial restoration, At can still be the requested second rather than the picture.
        var position = load.Started ? At : _surface.Position;
        var advanced = (position - load.LastPosition) * 1000;
        load.LastPosition = position;
        // A jump is not playing.
        var moving = advanced > 0 && advanced <= elapsed * 1.25 + 250;
        if (!load.Started && _pendingSeek is { } restoring && moving && now - _seekAtMs >= SeekNamedMs)
        {
            // The restart was missed or the seek ignored. Don't hide a playing replacement until the watchdog fires.
            _seekTo = null;
            if (position < restoring.Target - SeekNamedSeconds || position > restoring.Target + (now - _seekAtMs) / 1000d + SeekNamedSeconds)
            {
                _following = true;
                SayRestarted();
            }
            PictureShown(load, restoring);
            return;
        }
        if (load.Started && moving)
        {
            load.LastAdvanceMs = now;
            load.PlayedMs += advanced;
            // A seek that mpv never took up: the picture just plays on.
            if (_pendingSeek != null && !_buffering && now - _seekAtMs >= SeekNamedMs)
            {
                _pendingSeek = null;
                EndWait();
                Publish();
            }
            if (!load.Settled && load.PlayedMs >= LiveSessionRules.SettledMs && _loadKey is { } key)
            {
                load.Settled = true;
                _controller.PlaybackSettled(key);
            }
        }
        else if (now - load.LastAdvanceMs >= GiveUpMs)
        {
            Fail(load, noPicture: load.Direct && !load.Started && load.PictureDelivered);
            return;
        }
        if (load.WatchPicture && load.FileLoaded && !(load.Direct ? _surface.HasDirectVideo(load.Url) : _surface.HasVideo))
        {
            // mpv can drop the track while the relay is still sending the first segment.
            if (load.Relay.PicturesSent == 0 && !load.Relay.PictureDeliveryFailed)
            {
                load.NoVideoSinceMs ??= now;
                if (now - load.NoVideoSinceMs.Value < PictureMissingMs) return;
            }
            Fail(load, noPicture: load.Direct || load.PictureDelivered);
            return;
        }
        load.NoVideoSinceMs = null;
        if (PictureMissing(load, now))
        {
            Fail(load, noPicture: true);
            return;
        }
        // Until it has played, mpv may still name a second of the file before.
        if (load.PlayedMs <= 0 || (load.Direct && _pendingSeek != null) ||
            Followed is not { } window || Place() is not { } place) return;
        KeepInWindow(window, place);
        PublishBar();
    }

    /// <summary>Keeps a picture that plays where the channel still holds it, and one that follows live near it.</summary>
    private void KeepInWindow(LiveWindow window, LivePosition now)
    {
        // One that plays along the window's start dips under it by a segment between readings, and is left alone.
        var slack = 2 * window.Segment;
        if (_following)
        {
            // Far behind after stalls that added up, or no longer held at all.
            // A direct follower reads its own buffered input. Without a store, Start is
            // just the nominal live point, not a boundary on what the decoder still has.
            if (!window.Direct && now.At < window.Start - slack) GoLive();
            else if (!_refill.Active && now.End - now.At > LiveFollow.For(window.Segment, window.HoldBack).Lost &&
                (!window.Direct || MayReload())) JumpToLive();
        }
        else if (now.LiveNow - now.At < 1)
        {
            // It has come up to live: the channel's source stood still for a while.
            _following = true;
            _shownBehind = null;
        }
        else if (now.At < now.Earliest - slack)
        {
            // The window moved past it while it stood waiting.
            Seek(now.Earliest);
            _surface.Toast(AppStrings.Get("web.tv.live.leftWindow", null, "This channel no longer keeps that moment. Playing from the earliest point it still has."), false);
        }
    }

    /// <summary>
    /// How far back the session on screen may go; 0 for the live edge only. A stream whose times could
    /// not be put on the timeline has no places to go back to.
    /// </summary>
    private double WindowSeconds => _load?.Relay.Window is { ReliableSeeks: false } ? 0 : SessionWindow;

    private double SessionWindow => Mine is LivePlaying playing ? playing.Session.TimeshiftWindowSeconds : 0;

    /// <summary>The playlist, with "live" as far from its end as this viewer follows it.</summary>
    private LiveWindow? Followed => _load?.Relay.Window is not { } window ? null
        : _cushion <= 0 ? window : window with { HoldBack = LiveFollow.For(window.Segment, window.HoldBack).Delay + _cushion };

    /// <summary>Where the picture is, or is on its way to: mpv names a seek's second a moment after it was asked.</summary>
    private double At
    {
        get
        {
            var position = _surface.Position;
            if (_seekTo is not { } to) return position;
            if (_load?.Direct == true && _pendingSeek != null) return to;
            if (Math.Abs(position - to) > SeekNamedSeconds && _clock.NowMs - _seekAtMs < SeekNamedMs) return to;
            _seekTo = null;
            return position;
        }
    }

    /// <summary>The picture's place on the timeline; null while it has none that can be told.</summary>
    private LivePosition? Place()
        => _load is { Started: true } && Followed is { ReliableSeeks: true } window ? LivePosition.Of(window, _edge.End(_clock.NowMs), At, WindowSeconds) : null;

    /// <summary>Moves the picture. It stays what it was until the new one is there.</summary>
    private void Seek(double seconds)
    {
        if (_load is not { } load) return;
        // Whatever it waited for is not waited for any more.
        EndStall(count: false);
        _seekTo = load.LastPosition = seconds;
        _seekAtMs = load.LastSampleMs = _clock.NowMs;
        _shownBehind = null;
        _pendingSeek = new(seconds);
        BeginWait();
        if (load.Relay is ILiveDirectRelay direct) OpenDirect(load, direct, seconds);
        else _surface.Seek(seconds);
    }

    /// <summary>A plain stream has no byte ranges. Replace just the decoder input, keeping the
    /// session, its relay, timeline, controls, paused picture and caption choice.</summary>
    private void OpenDirect(Loaded previous, ILiveDirectRelay direct, double? seconds)
    {
        var load = _load = new Loaded(++_loads, direct, direct.PlayAt(seconds), _clock.NowMs)
        {
            Started = true, Submitted = true, Settled = previous.Settled, PlayedMs = previous.PlayedMs,
            LastPosition = _surface.Position, Hevc = previous.Hevc,
        };
        _buffering = false;
        _surface.Load(load.Url, load.Number, direct: true);
    }

    /// <summary>
    /// The server can shrink the window under a running session. A picture further behind than it now
    /// allows is not left there to run out, and with too little window to show where it is neither: it goes to live.
    /// </summary>
    private void FitWindow()
    {
        var (before, seconds) = (_lastWindow, SessionWindow);
        _lastWindow = seconds;
        if (seconds >= before || OnPlayStartsAnew || Place() is not { } now) return;
        if (now.At >= now.Earliest && (_following || seconds >= LiveTimelineView.MinWindowSeconds || now.At >= now.Live)) return;
        JumpToLive();
        // A paused picture stays paused, and so is not at live.
        if (!_paused) _following = true;
    }

    private void BeginStall()
    {
        if (_paused || _refill.Active) return;
        var now = _clock.NowMs;
        _refill.Stopped(now, SessionWindow, Place() is { } place ? place.End - place.At : 0);
        if (_heldLonger = _refill.Holds(now, _surface.LoadedAhead)) _surface.SetRefill(LiveRefill.RefillSeconds);
        _refillTimer = _clock.After(RefillCheckMs, CheckRefill);
        BeginWait();
    }

    /// <summary>A picture that stands still is shown to once that has lasted, and said once it is no passing one.</summary>
    private void BeginWait()
    {
        _stallTimer?.Dispose();
        _stallTimer = _clock.After(StallShownMs, () =>
        {
            _stall = Stall.Briefly;
            Publish();
            _stallTimer = _clock.After(StallSaidMs - StallShownMs, () =>
            {
                _stall = Stall.Long;
                Publish();
            });
        });
    }

    private void EndWait()
    {
        _stallTimer?.Dispose();
        _stallTimer = null;
        _stall = Stall.None;
    }

    private void CheckRefill()
    {
        _refillTimer = null;
        if (!_refill.Active) return;
        var now = _clock.NowMs;
        if (_refill.Stalled(now) is { } piece) _controller.Stalled(piece);
        // Held for long enough: it goes on with what there is.
        if (_heldLonger && !_refill.Holds(now, _surface.LoadedAhead)) LetGo();
        _refillTimer = _clock.After(RefillCheckMs, CheckRefill);
    }

    private void LetGo()
    {
        if (!_heldLonger) return;
        _heldLonger = false;
        _surface.SetRefill(FirstBitSeconds);
    }

    /// <param name="count">The picture goes on: what it stood still counts, and "live" is where it is now.</param>
    private void EndStall(bool count)
    {
        _refillTimer?.Dispose();
        _refillTimer = null;
        if (_pendingSeek == null) EndWait();
        if (!_refill.Active) return;
        if (_refill.Stalled(_clock.NowMs) is { } piece) _controller.Stalled(piece);
        _refill.Ended();
        LetGo();
        if (!count) return;
        if (_following && Place() is { } now)
        {
            var further = now.End - now.At - now.Delay;
            if (further > 0) _cushion += further;
        }
        Publish();
    }

    // --- what the viewer does

    public void TogglePause() => SetPaused(!_paused);

    public void SetPaused(bool paused)
    {
        // Before the first picture there is nothing to pause: it would leave the cover up for good.
        if (_stopped || _load is not { Started: true } load || paused == _paused) return;
        if (paused)
        {
            EndStall(count: false);
            _paused = true;
            _pausedAtMs = _clock.NowMs;
            _pausedBehind = !_following;
            _following = false;
            _shownBehind = null;
            _surface.SetPaused(true);
            _surface.SetRunning(false);
            _controller.SetPaused(true);
            Publish();
            return;
        }
        if (Mine is LivePlaying { Resting: true })
        {
            // Nothing is left to play on from: the channel comes back at live.
            _controller.Retry();
            _rejoining = true;
            return;
        }
        _paused = false;
        _controller.SetPaused(false);
        if (_reloadOnPlay)
        {
            Reload();
            _rejoining = true;
            return;
        }
        load.LastAdvanceMs = load.LastSampleMs = _clock.NowMs;
        _shownBehind = null;
        PlayOn();
        if (_load == load)
        {
            _surface.SetPaused(false);
            _surface.SetRunning(true);
            _controller.PlaybackRunning();
        }
        Publish();
    }

    /// <summary>Where a picture that was paused goes on.</summary>
    private void PlayOn()
    {
        if (Followed is not { } window)
        {
            _following = true;
            return;
        }
        var follow = LiveFollow.For(window.Segment, window.HoldBack);
        var place = Place();
        if (place is not { } now || WindowSeconds < LiveTimelineView.MinWindowSeconds)
        {
            // Nothing is kept to go on from, or too little to show where the picture would be: a longer pause picks up at live.
            _following = true;
            var behind = place != null ? place.Live - place.At : (_clock.NowMs - _pausedAtMs) / 1000d;
            if (behind > follow.TooFar || (!window.ReliableSeeks && _pausedBehind))
                _surface.Toast(AppStrings.Get("web.tv.live.pausedNoWindow", null, "This channel has no rewind, so it picks up at live."), false);
            else if (_load?.Direct != true && (WindowSeconds <= 0 || behind <= 0)) return;
            _cushion = 0;
            JumpToLive();
        }
        else if (now.At < now.Earliest)
        {
            // Paused for longer than the channel keeps.
            Seek(now.Earliest);
            _surface.Toast(AppStrings.Get("web.tv.live.pausedPastWindow", null, "You were paused for longer than this channel keeps. Playing from the earliest point it still has."), false);
        }
        // A pause of a few seconds is still within what "live" trails by.
        else if (now.LiveNow - now.At <= follow.Tolerance) _following = true;
    }

    /// <summary>Nothing is left to play on from under a paused picture: Play brings the channel back at live, and until then the picture stays.</summary>
    private bool OnPlayStartsAnew => _reloadOnPlay || _load is { Over: true } || Mine is LivePlaying { Resting: true };

    /// <summary>As close to live as the channel is played from the start.</summary>
    public void GoLive()
    {
        if (GoLiveInProgram()) return;
        if (_stopped || _load is not { Started: true } load) return;
        if (Mine is LivePlaying { Resting: true } || _reloadOnPlay)
        {
            SetPaused(false);
            return;
        }
        EndStall(count: false);
        _cushion = 0;
        var wasFollowing = _following;
        _following = true;
        _shownBehind = null;
        var resume = _paused;
        _paused = false;
        if (resume) _controller.SetPaused(false);
        // Never back, and not for less than the end of the playlist moves at a time. A time past the end is an old one.
        if (load.Direct && (resume || !wasFollowing) ||
            load.Relay.Window is { } window && (Place() is { } now ? now.At < now.Live - window.Segment || now.At > now.End : resume || !wasFollowing))
            JumpToLive();
        if (resume && _load == load)
        {
            load.LastAdvanceMs = load.LastSampleMs = _clock.NowMs;
            _surface.SetPaused(false);
            _surface.SetRunning(true);
            _controller.PlaybackRunning();
        }
        Publish();
    }

    /// <summary>
    /// The profile's skip. Back stops at the earliest second there is; forward does nothing at live, and
    /// one that would pass live lands on it.
    /// </summary>
    public void Skip(bool back)
    {
        if (Reachable() is not { } now) return;
        var (backSeconds, forwardSeconds) = _deps.SkipSeconds();
        if (back)
        {
            // From the live point for a viewer ahead of it, and never forward for one who trails it.
            var from = _following || now.At > now.End ? Math.Min(now.Live, now.At) : now.At;
            if (from - now.Earliest < 1) return;
            MoveTo(Math.Max(now.Earliest, from - backSeconds));
        }
        else if (!_following)
        {
            // From the earliest second there is, for a picture paused until the channel left it behind.
            var target = Math.Max(now.Earliest, now.At) + forwardSeconds;
            if (target >= now.Live - LiveTimelineView.SnapToLiveSeconds) GoLive();
            else MoveTo(target);
        }
    }

    /// <summary>To this many seconds behind live: never before the earliest second there is, and to live itself when that is where it ends.</summary>
    public void SeekBehind(double seconds)
    {
        if (double.IsNaN(seconds) || Reachable() is not { } now) return;
        // As far back as the bar goes is the earliest second there is, to the second.
        var available = LiveTimelineView.Of(now, _following, WindowSeconds).Available;
        var target = seconds >= available - 1 ? now.Earliest : now.LiveNow - seconds;
        if (seconds <= LiveTimelineView.SnapToLiveSeconds || target >= now.Live) GoLive();
        else MoveTo(target);
    }

    /// <summary>The place of a picture that the viewer can move; null when there is nowhere to go.</summary>
    private LivePosition? Reachable()
        => _stopped || OnPlayStartsAnew || WindowSeconds < LiveTimelineView.MinWindowSeconds ? null : Place();

    private void MoveTo(double seconds)
    {
        Seek(seconds);
        if (_paused) _pausedBehind = true;
        _following = false;
        Publish();
    }

    /// <summary>
    /// To the live point, as close as the channel is played from the start. A stream whose times are not
    /// the timeline's is loaded anew, which begins there.
    /// </summary>
    private void JumpToLive()
    {
        if (_load?.Relay.Window is not { } window) return;
        if (_load is { Relay: ILiveDirectRelay direct } load)
        {
            EndStall(count: false);
            _seekTo = window.End;
            _seekAtMs = _clock.NowMs;
            _pendingSeek = new(window.End);
            BeginWait();
            OpenDirect(load, direct, null);
        }
        else if (window.ReliableSeeks) Seek(LivePosition.Of(Followed ?? window, null, 0, 0).Live);
        else if (MayReload()) Reload();
        else _following = false;
    }

    private void SayRestarted()
        => _surface.Toast(AppStrings.Get("web.tv.live.restarted", null, "The channel's stream restarted, so it picks up at live."), false);

    /// <summary>Turns the channel's star, at once; it turns back when the server does not take it.</summary>
    public void ToggleFavorite()
    {
        if (_stopped || Known is not { } channel) return;
        var favorite = !channel.Favorite;
        if (!_favoriting.TryAdd(channel.Id, favorite)) return;
        Turn(favorite);
        _clock.Observe(async () =>
        {
            await _deps.SetFavorite(channel.Id, favorite).ConfigureAwait(false);
            return true;
        }, _ =>
        {
            _favoriting.Remove(channel.Id);
            if (_stopped) return;
            _switching.Reload();
            _nowPlaying.Refresh();
        }, _ =>
        {
            _favoriting.Remove(channel.Id);
            if (_stopped) return;
            Turn(!favorite);
            _surface.Toast(AppStrings.Get("web.tv.favorite.saveFailed", null, "Couldn’t update favorites."), true);
        });
        void Turn(bool on)
        {
            _lineup.SetFavorite(channel.Id, on);
            _beside.SetFavorite(channel.Id, on);
            _nowPlaying.SetFavorite(channel.Id, on);
            if (_picked?.Id == channel.Id) _picked = _picked with { Favorite = on };
            Publish();
        }
    }

    public void OpenGuide() => _deps.OpenGuide?.Invoke();
    public bool CanShowInGuide => _deps.ShowInGuide != null;
    public void ShowInGuide(string channelId, DateTimeOffset at) => _deps.ShowInGuide?.Invoke(channelId, at);

    public void ToggleList() => _deps.Tray?.Toggle(this);
    public void CloseList() => _deps.Tray?.Close();

    /// <summary>A digit typed while watching opens the list on that number, where there are channels to list.</summary>
    public void TypeNumber(string digit)
    {
        if (!_stopped && digit is [>= '0' and <= '9'] && (_browsing || _lineup.View.HasLineup)) _deps.Tray?.Type(this, digit);
    }

    /// <summary>The group of the channel on, as its source names it: empty for none, null while the channel is not known.</summary>
    public string? ChannelGroup => (Known ?? _picked) is { } channel ? channel.Group ?? "" : null;

    internal bool IsBrowsing => _browsing;
    internal event Action? BrowsingStarted;

    /// <summary>The channel list is open: the controls go, and the cover keeps to the part of the window the picture has.</summary>
    /// <param name="right">The share of the window's width the list takes at its right.</param>
    /// <param name="bottom">The share of its height a list under the picture takes.</param>
    public void SetBrowsing(bool browsing, double right = 0, double bottom = 0)
    {
        var entering = browsing && !_browsing;
        _browsing = browsing;
        if (entering) BrowsingStarted?.Invoke();
        _besideList = browsing ? (right, bottom) : default;
        Publish();
    }

    /// <summary>One of <see cref="ExtraButtons"/> was pressed, by its id.</summary>
    public event Action<string>? ExtraPressed;
    public void PressExtra(string id)
    {
        if (id == CaptionsButton) ToggleCaptions();
        else ExtraPressed?.Invoke(id);
    }

    public void SetExtraButtons(IReadOnlyList<LiveExtraButton> buttons)
    {
        ExtraButtons = buttons;
        Publish();
    }

    // --- what happens around the player

    /// <summary>The window is on screen, or minimized: a schedule nobody sees is not read.</summary>
    public void SetShown(bool shown)
    {
        if (_stopped || shown == _shown) return;
        _shown = shown;
        _nowPlaying.SetShown(shown);
        if (shown)
        {
            _tuner.Verify();
            PlanProgramReadAhead();
        }
        else CancelProgramReadAhead();
    }

    /// <summary>The controls came up or went: their clock runs only while they are seen.</summary>
    public void SetControlsShown(bool shown)
    {
        if (_controlsShown == shown) return;
        _controlsShown = shown;
        if (shown)
        {
            SettleCaptionsButton();
            Publish();
        }
        else
        {
            _barTimer?.Dispose();
            _barTimer = null;
        }
    }

    public void SetOnline(bool online)
    {
        if (_stopped || online == _online) return;
        _online = online;
        if (online)
        {
            _switching.Reload();
            _controller.NetworkBack();
            _tuner.Verify();
            _nowPlaying.Refresh();
        }
        Publish();
    }

    /// <summary>The server said that the guide or the lineup may have changed; without a revision, that the lineup did.</summary>
    public void GuideChanged(string? lineupRevision, bool onlyLineup = false)
    {
        if (_stopped) return;
        var moved = _revision.Push(lineupRevision);
        if (!moved && string.IsNullOrEmpty(lineupRevision)) _switching.Reload();
        if (moved || onlyLineup) return;
        _tuner.ScheduleMayHaveChanged(lineupChanged: string.IsNullOrEmpty(lineupRevision));
        _nowPlaying.Refresh();
    }

    public void SessionEnded(string sessionId, string reason)
    {
        if (!_stopped) _controller.SessionEnded(sessionId, reason);
    }

    /// <summary>The interface language or the clock changed: everything is said again.</summary>
    public void Refresh()
    {
        _saidHud = _saidCover = _saidStall = "";
        _saidBar = null;
        _saidProgram = null;
        _saidLogo = "";
        Publish();
    }

    /// <summary>
    /// The viewer leaves: the relay lets go of mpv, and the session is stopped as the profile that
    /// started it. The task ends when the server has heard it, or after three seconds.
    /// </summary>
    public Task StopAsync()
    {
        if (_stopped) return _stopping;
        _stopped = true;
        foreach (var timer in new[] { _sampler, _refillTimer, _stallTimer, _coverTimer, _headTimer, _barTimer, _rememberTimer, _infoTimer }) timer?.Dispose();
        if (_load is { } load)
        {
            _load = null;
            load.Relay.Raised -= OnRelay;
            load.Relay.Stop();
            if (load.Relay is ILiveDirectRelay direct) Track(direct.Stopped);
        }
        // So does the one before it, which waits for a copy nobody will look at.
        if (_afterHold is { } waiting)
        {
            _afterHold = null;
            foreach (var run in waiting) run();
        }
        StopPrograms();
        CancelProgramReadAhead();
        _tuner.Stop();
        _switching.Stop();
        _nowPlaying.Stop();
        _controller.Leave();
        CloseList();
        _surface.SetRunning(false);
        _surface.Send("osc-live-clear");
        return _stopping = WaitForRelease(Task.WhenAll(_stops));
    }

    // --- what is said

    private TvPlayChannel? Known => (_lineup.View.Channel ?? _nowPlaying.View.Channel) is { } known && known.Id == _channelId ? known : null;

    private TvPlayProgram? Program
    {
        get
        {
            // The tune says what plays. Until it has, the channel's own read may.
            var program = _tuner.State switch
            {
                TunerLive live => live.Program,
                TunerOnAir onAir => onAir.Tune.Program,
                TunerTuning => _nowPlaying.View.Now?.Program,
                _ => null,
            };
            // Time no listing covers has no program to name.
            return program is { IsUnlisted: false } ? program : null;
        }
    }

    private void Publish()
    {
        if (_stopped || _moving > 0 || _channelId == null) return;
        var channel = Known ?? _picked;
        var title = channel?.Name is { Length: > 0 } name ? name : AppStrings.Get("web.tv.title", null, "Live");
        if (title != _saidTitle) _surface.SetTitle(_saidTitle = title);
        if (channel != _saidChannel) _surface.ShowChannel(_saidChannel = channel);
        // The name first: the cover is drawn as it is told of.
        PublishHead(channel);
        PlanProgramReadAhead();
        // The library's controls are up before the cover goes, and the cover is before they go.
        if (_programs is { HasPicture: true }) PublishProgram();
        PublishCover();
        PublishProgram();
        PublishLogo();
        // After the cover: under it the last channel's bar may go.
        PublishBar();
        PublishStall();
        PublishCaptions();
        var browsing = _browsing ? FormattableString.Invariant($"true {_besideList.Right:0.####} {_besideList.Bottom:0.####}") : "false";
        if (browsing != _saidBrowsing) _surface.Send("osc-live-browsing", (_saidBrowsing = browsing).Split(' '));
        TellDock();
    }

    private void PublishHead(TvPlayChannel? channel)
    {
        _headTimer?.Dispose();
        _headTimer = null;
        // Retire the subscription even when the controls are hidden (the I key still works).
        var infoKey = Mine is LivePlaying { Resting: false } playing ? playing.LoadKey : "";
        if (infoKey != _infoKey)
        {
            SetInfoShown(false);
            _infoKey = infoKey;
        }
        else if (!_controlsShown && HasPicture) return;
        var now = _serverClock.NowMs;
        var times = _deps.Times();
        var color = ChannelTile.ColorOf(channel?.Color);
        var program = Program;
        var badge = program == null ? ProgramBadge.None : LiveHudText.BadgeOf(program, now);
        var listed = _nowPlaying.View.Listed;
        var next = LiveHudText.NextAfter(program, listed)?.Program;
        var nextSummary = LiveHudText.NextAfter(program, listed)?.Summary;
        var nextEpisode = next == null ? "" : LiveHudText.EpisodeLine(next);
        // The tune names the year of what it plays; with none there, the channel's own read may have it.
        var year = program?.Year is > 0 ? program.Year : listed.FirstOrDefault(slot => slot.Program.Id == program?.Id)?.Summary?.Year;
        var hud = new Dictionary<string, object?>
        {
            ["channel_sequence"] = _goes,
            ["number"] = channel?.Number ?? "",
            ["name"] = channel?.Name is { Length: > 0 } name ? name : AppStrings.Get("web.tv.title", null, "Live"),
            ["monogram"] = channel == null ? "" : ChannelTile.Monogram(channel.Name),
            ["tile"] = Hex(color?.Tile ?? ChannelTile.PlainTile),
            ["edge"] = color is { Edged: true } edged ? Hex(edged.Accent) : color == null ? "plain" : "",
            ["program"] = program == null ? "" : ProgramHeading.WithYear(program.Title, year),
            // Between the press and the first answer nothing is said of the listings.
            ["unlisted"] = program == null && _tuner.State is TunerLive ? AppStrings.Get("tv.guide.noListings", null, "No listings") : "",
            ["badge"] = AppStrings.Uppercase(LiveHudText.BadgeText(badge)),
            ["badge_live"] = badge == ProgramBadge.Live,
            ["times"] = program == null ? "" : LiveHudText.Range(program, times) + " " + _deps.ZoneLabel(program.StartAt),
            ["episode"] = program == null ? "" : LiveHudText.EpisodeLine(program),
            ["left"] = program == null ? "" : LiveHudText.TimeLeft(program, now),
            ["next_label"] = next == null ? "" : AppStrings.Get("web.tv.onNow.upNext", null, "Up next"),
            ["next_time"] = next == null ? "" : LiveHudText.StartTime(next, times),
            ["next_title"] = next == null ? "" : ProgramHeading.WithYear(next.Title, nextSummary?.Year)
                + (nextEpisode.Length > 0 ? LiveHudText.Separator + nextEpisode : ""),
            // The room of what comes next is kept until it is known that nothing does.
            ["next_room"] = program != null && (next != null || !_nowPlaying.View.Known),
            ["up"] = _switching.Up != null,
            ["down"] = _switching.Down != null,
            // Another channel's completed save can refresh the lineup while this one is still pending.
            ["favorite"] = Known is { } known ? _favoriting.GetValueOrDefault(known.Id, known.Favorite) ? "on" : "off" : "",
            ["guide"] = _deps.OpenGuide != null,
            ["channels"] = _deps.Tray != null,
            // Playback information is of a session that plays; it closes when this changes.
            ["info"] = _infoKey,
            ["live"] = AppStrings.Get("web.tv.player.live", null, "Live"),
            ["live_text"] = AppStrings.Uppercase(AppStrings.Get("web.tv.player.live", null, "Live")),
            ["golive_text"] = AppStrings.Uppercase(AppStrings.Get("web.tv.player.goLive", null, "Go to live")),
            ["guide_text"] = _deps.ShowInGuide == null ? AppStrings.Get("web.tv.view.onNow", null, "On Now")
                : AppStrings.Get("web.tv.view.fullGuide", null, "Full Guide"),
            ["channels_text"] = AppStrings.Get("web.tv.player.channels", null, "Channels"),
            ["buttons"] = Buttons().Select(button => new Dictionary<string, object?>
            {
                ["id"] = button.Id, ["icon"] = button.Icon, ["on"] = button.On, ["enabled"] = button.Enabled,
            }).ToArray(),
        };
        Say("osc-live-set", hud, ref _saidHud);
        if (program != null && LiveHudText.NextTickMs(program, now) is { } wait) _headTimer = _clock.After(wait, Publish);
    }

    /// <summary>
    /// The timeline: read again while its bar is seen. Hidden controls keep their last available span,
    /// but captions still need to know when the relay lets go of older segments.
    /// </summary>
    private void PublishBar()
    {
        if (_stopped || _moving > 0 || _channelId == null) return;
        // A paused picture is not at live, wherever it stands: live moves on without it.
        var view = LiveTimelineView.Of(Place(), _following && !_paused, WindowSeconds, _load?.Direct == true);
        _shownBehind = view.AtLive ? null : LiveTimelineView.Steady(_shownBehind, view.Behind, !_paused);
        var behind = Math.Round(_shownBehind ?? 0, MidpointRounding.AwayFromZero);
        var available = _controlsShown || _saidBar == null ? Math.Round(view.Available, MidpointRounding.AwayFromZero) : _saidBar.Available;
        var seekable = view.Seekable && !OnPlayStartsAnew;
        var bar = new LiveBar(seekable, view.AtLive, _cushion > 0, view.CanBack && seekable, view.CanForward && seekable,
            behind, behind < 1 ? "" : LiveTimelineView.Clock(behind), available, view.Span,
            _captionsWanted && HasCaptions ? _load?.Relay.RetainedStart : null);
        if (bar != _saidBar) _surface.Send("osc-live-bar", JsonSerializer.Serialize(_saidBar = bar, BarJson));
        _barTimer?.Dispose();
        _barTimer = _controlsShown && seekable && HasPicture ? _clock.After(BarMs, PublishBar) : null;
    }

    /// <summary>The timeline as the controls draw it, in whole seconds behind live.</summary>
    /// <param name="Behind">Where the thumb is.</param>
    /// <param name="Clock">The same as a clock; empty at live.</param>
    /// <param name="Available">What of the bar can be reached, from its live end.</param>
    /// <param name="Span">All of the bar.</param>
    /// <param name="RetainedStart">For caption history only: an absolute media time, not seconds behind live.</param>
    private sealed record LiveBar(bool Seekable, bool AtLive, bool CanGoCloser, bool Back, bool Forward, double Behind, string Clock, double Available, double Span, double? RetainedStart);
    private static readonly JsonSerializerOptions BarJson = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    /// <summary>What stands in place of the picture until the first one shows, and whenever there is none.</summary>
    private void PublishCover()
    {
        _coverTimer?.Dispose();
        _coverTimer = null;
        var cover = _coverSaid = HasPicture ? null : Cover();
        Say("osc-live-cover", new Dictionary<string, object?>
        {
            ["on"] = cover != null,
            ["busy"] = cover?.Busy == true,
            ["title"] = cover?.Title ?? "",
            ["detail"] = cover?.Detail ?? "",
            ["reason"] = cover?.Reason ?? "",
            ["next_label"] = cover?.Next == null ? "" : AppStrings.Get("web.tv.onNow.upNext", null, "Up next"),
            ["next_time"] = cover?.Next?.Time ?? "",
            ["next_title"] = cover?.Next?.Title ?? "",
            ["status"] = cover?.Status ?? "",
            ["retry"] = cover?.Retry == true ? AppStrings.Get("web.tv.live.retry", null, "Try again") : "",
        }, ref _saidCover);
    }

    private sealed record CoverNext(string Time, string Title);

    /// <param name="Busy">Something is being waited for: a progress line shows once the wait has lasted a moment.</param>
    private sealed record CoverText(bool Busy, string Title = "", string Detail = "", string Status = "", bool Retry = false,
        string? Reason = null, CoverNext? Next = null)
    {
        public static CoverText Waiting(string key, string english) => new(true, Status: AppStrings.Get(key, null, english));
        public static CoverText Of(LiveMessage message, bool busy = false)
            => new(busy, message.Title.Localized, message.Detail?.Localized ?? "", Retry: message.Retry);
    }

    private CoverNext? NextOnCover(TvPlayProgram? onAir)
    {
        var schedule = _nowPlaying.View;
        var next = onAir == null ? schedule.Upcoming.FirstOrDefault() : LiveHudText.NextAfter(onAir, schedule.Listed);
        if (next == null || next.Program.IsUnlisted) return null;
        var now = DateTimeOffset.FromUnixTimeMilliseconds(_serverClock.NowMs);
        var times = _deps.Times();
        var words = new LiveTimeText(times.Zone.Id, times.ClockPreference);
        return new(words.Upcoming(next.Program.StartAt, now),
            ProgramHeading.WithYear(next.Program.Title, next.Summary?.Year ?? next.Program.Year));
    }

    private CoverText Cover()
    {
        var tuning = CoverText.Waiting("web.tv.player.tuning", "Tuning…");
        if (_disabled) return CoverText.Of(LiveRefusalText.For(new(LiveRefusalKind.Disabled)));
        switch (_tuner.State)
        {
            case TunerError:
                return CoverText.Of(new(new LiveText("web.tv.player.unreachable.title", "Can’t reach the channel"),
                    new LiveText("web.tv.player.unreachable.body", "Trying again…")), busy: true);
            case TunerUnavailable unavailable:
                var next = NextOnCover(null);
                return CoverText.Of(new(new LiveText("web.tv.player.nothingPlaying.title", "Nothing playing right now"),
                    next != null ? null : unavailable.Between
                        ? new LiveText("web.tv.player.nothingPlaying.between", "The next program starts soon.")
                        : new LiveText("web.tv.player.nothingPlaying.body", "This channel has nothing scheduled. It starts by itself when something comes on."))) with { Next = next };
            case TunerNotFound:
                // Not said gone while its place is still being found out: the first channel may yet take over.
                return _restored && _lineup.View.ResolvingFirst ? tuning : CoverText.Of(LiveRefusalText.ChannelGone);
            case TunerOnAir when _programs != null:
                return ProgramCover(_programs);
            case TunerOnAir:
                return CoverText.Of(new(new LiveText("web.tv.player.startFailed.title", "This program can’t be played right now")));
            case not TunerLive:
                return tuning;
        }
        var reconnecting = _online ? CoverText.Waiting("web.tv.live.reconnecting", "Reconnecting to the channel")
            : CoverText.Waiting("web.tv.live.offline", "You’re offline. The channel continues when you’re back.");
        switch (Mine)
        {
            case LiveStarting starting:
                var left = starting.SinceMs + LongStartMs - _clock.NowMs;
                if (left <= 0) return CoverText.Waiting("web.tv.live.starting.long", "Still opening. This can take up to half a minute.");
                _coverTimer = _clock.After(left, Publish);
                return CoverText.Waiting("web.tv.live.cover.connecting", "Connecting to the channel");
            case LiveRecovering:
                return reconnecting;
            case LivePlaying playing:
                return playing.Session.State == TvPlaySessionStates.Reconnecting ? reconnecting
                    : CoverText.Waiting("web.tv.live.cover.loading", "Loading the picture");
            case LiveRefused when _returning:
                return tuning;
            case LiveRefused { Refusal: var refusal }:
                var text = CoverText.Of(LiveRefusalText.For(refusal));
                if (refusal.Kind != LiveRefusalKind.Unavailable || refusal.RetryAtMs is not { } retryAt) return text;
                // Tried again by itself: a wait, so it shows as one, and a long one is told in minutes.
                _coverTimer = _clock.After(1_000, Publish);
                return text with { Busy = true, Status = LiveRefusalText.WaitText(retryAt, _clock.NowMs) };
            case LiveEnded ended:
                return CoverText.Of(LiveEndText.For(ended.Reason));
            default:
                return tuning;
        }
    }

    /// <summary>
    /// A picture that stands still, and why. The picture plays on from what is loaded: the words come
    /// first, the dark layer once it has stopped. A paused picture stands still by itself.
    /// </summary>
    private void PublishStall()
    {
        var stopped = HasPicture && !_paused && _stall != Stall.None;
        // A program's waits are the library player's own to show.
        var trouble = _load is not { Started: true } ? ""
            : !_online ? AppStrings.Get("web.tv.live.offline", null, "You’re offline. The channel continues when you’re back.")
            : (Mine is LivePlaying { Resting: false, Session.State: TvPlaySessionStates.Reconnecting }) || (stopped && _stall == Stall.Long)
                ? AppStrings.Get("web.tv.live.reconnecting", null, "Reconnecting to the channel") : "";
        Say("osc-live-stall", new Dictionary<string, object?> { ["ring"] = stopped, ["text"] = trouble }, ref _saidStall);
    }

    private void Say(string message, Dictionary<string, object?> what, ref string said)
    {
        var json = JsonSerializer.Serialize(what);
        if (json == said) return;
        said = json;
        _surface.Send(message, json);
    }

    private static string Hex(int rgb) => rgb.ToString("X6", System.Globalization.CultureInfo.InvariantCulture);
}

/// <param name="Icon">A glyph the on-screen controls know: "captions", "captions-off" or "info".</param>
public sealed record LiveExtraButton(string Id, string Icon, bool On = false, bool Enabled = true);
