using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.LiveTv;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.LiveTv;
using SiloPlayer.Core.Services.Tv;
using SiloPlayer.Player;
using SiloPlayer.Services.LiveTv;
using Windows.Networking.Connectivity;

namespace SiloPlayer.Services;

// Live channels in the one player surface: opening and leaving them, and what reaches them from
// around the player. A live channel has no playback session, no progress and no watch detail; while
// one is on, none of the library machinery runs (each of its entry points looks at _live first).
// A program of a scheduled channel is the exception: PlayerService.TvSchedule.cs.
public partial class PlayerService
{
    // Set from the press to the exit.
    private volatile LiveChannelPlayback? _channel;
    // The same while mpv is the channel's own, and null while a scheduled channel's program has it: the
    // library's machinery plays that. Read by mpv's thread.
    private volatile LiveChannelPlayback? _live;
    private LiveSurface? _liveSurface;
    private IDisposable? _liveEvents;
    private Task _liveStopping = Task.CompletedTask;
    private LatestSettingsWriter<(SettingsIdentityContext Owner, string ChannelId)>? _lastChannelWriter;
    private Task _liveOutput = Task.CompletedTask;
    private ApiIdentityContext _liveOwner;
    // Where the channel was picked, as an address of the Live page.
    private string? _liveBrowse;
    private TimeZoneInfo _liveZone = TimeZoneInfo.Local;
    private (string Zone, long HalfHour, string Language, string Label)? _liveZoneLabel;
    private bool _liveSnapshotSeen;

    /// <summary>A live channel is on, from the press to the exit.</summary>
    public bool IsLiveTv => _channel != null;

    /// <summary>The channel on, for the parts of the player that stand beside it.</summary>
    internal LiveChannelPlayback? LiveChannel => _channel;

    private static TvPlaybackGate LiveGate => App.Services.GetRequiredService<TvPlaybackGate>();

    /// <summary>
    /// Opens a channel, or goes to it from the channel that is on. Returns once it is being opened:
    /// what becomes of it is the player's to show. Call it on the window's thread.
    /// </summary>
    /// <param name="restored">It is the channel last watched, which may be gone; the first one then takes its place.</param>
    internal Task WatchChannelAsync(LiveChannelRequest request, bool restored = false, CancellationToken cancellationToken = default)
        => OpenLiveChannelAsync(request, restored, cancellationToken);

    /// <summary>Live without a channel named: the one last watched on this device, else the first of the lineup. False when there is none.</summary>
    internal Task<bool> WatchLastChannelAsync(CancellationToken cancellationToken = default)
        => OpenLiveChannelAsync(null, false, cancellationToken);

    private async Task<bool> OpenLiveChannelAsync(LiveChannelRequest? request, bool restored, CancellationToken cancellationToken)
    {
        // A superseded press is not an empty lineup: only the latter should show a toast.
        if (cancellationToken.IsCancellationRequested) return true;
        using var intent = BeginPlayIntent();
        var closeGeneration = Volatile.Read(ref _closeGeneration);
        var client = _localAuthority.ApiClient;
        var settingsOwner = client.CaptureSettingsIdentityContext();
        var owner = settingsOwner.Identity;
        bool Current() => ReferenceEquals(intent, Volatile.Read(ref _latestPlayIntent)) && !cancellationToken.IsCancellationRequested
            && closeGeneration == Volatile.Read(ref _closeGeneration) && client.CaptureSettingsIdentityContext() == settingsOwner;
        if (request == null)
        {
            var last = await ReadLastChannelAsync(settingsOwner, cancellationToken);
            if (!Current()) return true;
            restored = !string.IsNullOrWhiteSpace(last);
            if (!restored)
            {
                var known = await LiveGate.ReadAsync(cancellationToken);
                if (!Current()) return true;
                var page = await App.Services.GetRequiredService<TvPlaybackApi>().ChannelsAsync(owner,
                    new(1) { Mode = known?.PlaysScheduled == true ? null : "live" }, cancellationToken);
                if (!Current()) return true;
                last = page.Items?.FirstOrDefault()?.Id;
            }
            if (string.IsNullOrWhiteSpace(last)) return false;
            request = new(last, owner.ProfileId);
        }
        if (!_closing && _channel is { IsStopped: false } current && owner == _liveOwner)
        {
            var browse = request.ProfileId == owner.ProfileId ? request.Browse : null;
            current.Pick(request.ChannelId, browse == null ? null : LiveBrowse.Parse(browse));
            if (browse != null) _liveBrowse = browse;
            if (State == PlayerState.Minimized) SetState(PlayerState.Expanded);
            return true;
        }
        var capabilities = await LiveGate.ReadAsync(cancellationToken);
        if (!Current()) return true;
        if (capabilities == null)
        {
            var disabled = LiveRefusalText.For(new(LiveRefusalKind.Disabled));
            App.Services.GetRequiredService<ToastService>().Error(disabled.Title.Localized);
            return true;
        }
        if (!await ConfirmSoloStartAsync(intent, closeGeneration, cancellationToken) || !Current()) return true;
        await _authoritySwitchGate.WaitAsync(cancellationToken);
        try
        {
            if (!Current()) return true;
            // A title that plays is stopped first: both take a stream of the account.
            if (_closing || State != PlayerState.Idle || _channel != null || _playbackManager != null || _playbackCts != null)
            {
                var closing = CloseAsync();
                // Close advances the generation synchronously. Accept our close, not a later one.
                closeGeneration = Volatile.Read(ref _closeGeneration);
                await closing;
                if (!Current()) return true;
            }
            // A new player instance cannot replace the previous instance's stream on the server.
            await Volatile.Read(ref _liveStopping).WaitAsync(cancellationToken);
            if (!Current()) return true;
            if (_authorityLifetimeCts.IsCancellationRequested)
            {
                _authorityLifetimeCts.Dispose();
                _authorityLifetimeCts = new();
            }
            App.Services.GetService<ThemeMusicService>()?.Interrupt();
            try { BeginLiveChannel(request, restored, settingsOwner, capabilities); }
            catch (Exception error)
            {
                // The guide is told nothing of it: the viewer is.
                LogToFile("state_trace.txt", $"Live channel not opened: {error.GetType().Name}");
                await CloseAsync();
                var failed = LiveRefusalText.For(new(LiveRefusalKind.Error));
                App.Services.GetRequiredService<ToastService>().Error(failed.Title.Localized + "\n" + failed.Detail?.Localized);
            }
        }
        finally { _authoritySwitchGate.Release(); }
        return true;
    }

    private async Task<string?> ReadLastChannelAsync(SettingsIdentityContext owner, CancellationToken cancellationToken)
    {
        try
        {
            var values = await _localAuthority.SettingsApi.GetContractEffectiveSettingsAsync(owner, ["tv.last_channel"], ct: cancellationToken);
            return values.Settings.FirstOrDefault(setting => setting.Key == "tv.last_channel")?.Value is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            LogToFile("state_trace.txt", $"Last channel not read: {error.GetType().Name}");
            return null;
        }
    }

    private void BeginLiveChannel(LiveChannelRequest request, bool restored, SettingsIdentityContext settingsOwner, TvPlayCapabilities capabilities)
    {
        EnsureMpvInitialized();
        if (_mpv is not { } mpv) return;
        var dispatcher = App.MainWindowInstance?.DispatcherQueue ?? _nativeMenuDispatcher ?? DispatcherQueue.GetForCurrentThread();
        var client = _localAuthority.ApiClient;
        var api = App.Services.GetRequiredService<TvPlaybackApi>();
        var settings = _localAuthority.SettingsApi;
        var owner = settingsOwner.Identity;
        var takesStalls = capabilities.LiveStallReports == true;
        // A page address made for another profile is not this one's way back.
        _liveBrowse = request.ProfileId == owner.ProfileId ? request.Browse : null;
        var browse = _liveBrowse == null ? null : LiveBrowse.Parse(_liveBrowse);
        var page = App.Services.GetService<ILivePage>();
        // Whether the source's own HEVC and HDR may come. The viewer's limit for it is read while the channel is tuned.
        var forms = App.Services.GetService<ILiveCapabilityProvider>();

        PublishPlaybackHudPreferences(mpv);
        // The skips of a channel are the profile's own steps, which only a title has asked for so far.
        PublishSeekPreferences();
        _ = RefreshSeekPreferencesAsync();
        ConfigureAudioOutput(mpv);
        mpv.SetProperty("aid", "auto");
        mpv.SetSubtitleTrack(0);
        mpv.SetProperty("speed", "1");

        KeepVideoOutput(mpv, true);
        _liveOwner = owner;
        _liveSnapshotSeen = false;
        var clock = new SynchronizationContextLiveClock(new DispatcherQueueSynchronizationContext(dispatcher));
        var surface = _liveSurface = new(this);
        var live = new LiveChannelPlayback(clock, surface, new()
        {
            Tune = (id, ct) =>
            {
                forms?.Prepare();
                return api.TuneAsync(owner, id, ct);
            },
            Channels = (query, ct) => api.ChannelsAsync(owner, query, ct),
            OnNow = (id, ct) => api.OnNowAsync(owner, id, ct),
            SetFavorite = (id, favorite) => api.SetFavoriteAsync(owner, id, favorite),
            Session = hooks => LiveSessionDeps.For(api, owner, () => takesStalls, forms,
                hooks.MaxTimeshiftSeconds, hooks.Hidden, hooks.Offline, hooks.OnUnsupported, hooks.OnLineupChanged, hooks.OnStopping),
            Resolve = address => Uri.TryCreate(client.ResolveServerUrl(address), UriKind.Absolute, out var master) ? master : null,
            Relay = (address, load, session) => session.IsDirect
                ? new LiveDirectRelay(address, load, session.TimeshiftWindowSeconds,
                    () => PlaybackArtworkDirectory("LiveTvRewind"), new Uri(owner.BaseUrl))
                : new LiveHlsProxy(address, load, new Uri(owner.BaseUrl)),
            Remember = id => _ = RememberChannelAsync(settingsOwner, id),
            Found = (id, plays) => LiveChannelFindings.Note(owner.ProfileId, id, plays),
            OnDisabled = LiveGate.Invalidate,
            SkipSeconds = () => (SeekIntervals.VideoBack, SeekIntervals.VideoForward),
            Times = LiveTimesNow,
            ZoneLabel = LiveZoneLabel,
            // Reopen in the list of the latest tune, not at a one-shot program destination.
            OpenGuide = page == null ? null : () => OpenLiveGuide(page, null),
            // A search in the player is always of the whole lineup, not the list playback started in.
            ShowInGuide = page?.CanShowInGuide != true ? null
                : (id, at) => OpenLiveGuide(page, LiveBrowse.Everything.ShowInGuide(id, at)),
            Tray = App.Services.GetService<ITvChannelTray>(),
            Scheduled = capabilities.PlaysScheduled ? App.Services.GetService<IScheduledChannelPlayer>() : null,
            ScreenLogos = () => ReadScreenLogosAsync(settings, settingsOwner),
            Online = IsLiveOnline(owner.BaseUrl),
        });
        surface.Channel = live;
        live.BrowsingStarted += () =>
        {
            if (_channel == live) _playbackInfoAnnouncements?.Suspend();
        };
        _channel = _live = live;
        _liveEvents = SubscribeLiveEvents(live, dispatcher);
        SetState(PlayerState.Expanded);
        live.Start(request.ChannelId, restored, browse);
        _ = ReadLiveZoneAsync(live, settings, settingsOwner);
        LogToFile("state_trace.txt", "Live channel opened");
    }

    private void OpenLiveGuide(ILivePage page, LiveBrowse? address)
    {
        if (_channel is not { IsStopped: false } live || _closing) return;
        var browse = (address ?? (page.CanShowInGuide ? live.GuideAddress : new LiveBrowse { View = LiveView.OnNow })).ToString();
        // The registered guide can stand on the live stage. Other hosts and scheduled programs use the shell dock.
        if (page is LivePageHost && ReferenceEquals(live, _live) && State == PlayerState.Expanded && LiveStage != null
            && App.Services.GetService<ITvChannelTray>() is LiveChannelTray tray && tray.TryOpenGuide(live, page, browse)) return;
        DockLiveChannel(browse);
    }

    /// <summary>
    /// Leaves live channels, when one is on. The relay lets go of mpv before mpv is told to stop, or it
    /// would wait for a stream that hangs. The session's stop goes out as the profile that started it,
    /// and is waited for on reopening Live or closing the app.
    /// </summary>
    private async Task StopLiveChannelAsync()
    {
        if (_channel is not { } live) return;
        var dispatcher = App.MainWindowInstance?.DispatcherQueue ?? _nativeMenuDispatcher;
        if (dispatcher is { HasThreadAccess: false })
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (dispatcher.TryEnqueue(() =>
            {
                try { StopLiveChannel(live); done.TrySetResult(); }
                catch (Exception error) { done.TrySetException(error); }
            })) await done.Task;
            return;
        }
        StopLiveChannel(live);
    }

    private void StopLiveChannel(LiveChannelPlayback live)
    {
        if (!ReferenceEquals(live, _channel)) return;
        _liveEvents?.Dispose();
        _liveEvents = null;
        // Invalidate background bitmap publication before StopAsync sends osc-live-clear.
        _liveSurface?.Retire();
        var stopping = live.StopAsync();
        _liveStopping = Task.WhenAll(_liveStopping, stopping);
        _liveSurface = null;
        // The outgoing file's end is still the channel's to ignore; the next title is not.
        // Terminal close retires the entire host; do not synchronously stop a stalled core first.
        if (!_nativeShutdown && _mpv is { } mpv)
        {
            mpv.Stop();
            KeepVideoOutput(mpv, false);
        }
        _live = null;
        _channel = null;
        LogToFile("state_trace.txt", "Live channel left");
    }

    /// <summary>
    /// mpv draws nothing without a video output, and by itself it has none before a first picture: the
    /// cover of a channel that opens, or that is refused, would be a black window without an Exit.
    /// Making one takes mpv a moment, so it is told in turn and off the UI thread.
    /// </summary>
    private void KeepVideoOutput(MpvPlayer mpv, bool keep)
        => _liveOutput = _liveOutput.ContinueWith(_ =>
        {
            try { mpv.SetProperty("force-window", keep ? "yes" : "no"); }
            catch (ObjectDisposedException) { }
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);

    private Task RememberChannelAsync(SettingsIdentityContext owner, string channelId)
    {
        // Keep one writer across player lifetimes. Resolve request authority only when the write gets its turn.
        _lastChannelWriter ??= new((save, ct) =>
        {
            if (_localAuthority.ApiClient.CaptureSettingsContext(save.Owner) is not { } current) return Task.CompletedTask;
            return _localAuthority.SettingsApi.SetContractSettingValueAsync(current.Request, "tv.last_channel", "profile_device",
                save.ChannelId, ct: ct);
        }, error =>
        {
            if (error != null) LogToFile("state_trace.txt", $"Last channel not kept: {error.GetType().Name}");
        }, TimeSpan.Zero);
        return _lastChannelWriter.SaveAsync((owner, channelId), CancellationToken.None);
    }

    // --- times

    private LiveTimes LiveTimesNow()
    {
        string? preference;
        try { preference = _settingsService.Load().UiTimeFormat; }
        catch { preference = null; }
        return new(_liveZone, preference);
    }

    // It changes only with the zone's own clock changes: the half hour is enough to follow them.
    private string LiveZoneLabel(DateTimeOffset at)
    {
        var halfHour = at.ToUnixTimeSeconds() / 1800;
        if (_liveZoneLabel is { } known && known.Zone == _liveZone.Id && known.HalfHour == halfHour && known.Language == AppStrings.Language) return known.Label;
        var label = LiveZone.Abbreviation(_liveZone, at, AppStrings.Language);
        _liveZoneLabel = (_liveZone.Id, halfHour, AppStrings.Language, label);
        return label;
    }

    /// <summary>The zone the profile picked for Live. The setting's default is a zone nobody chose: this device's reads better.</summary>
    private async Task ReadLiveZoneAsync(LiveChannelPlayback live, SettingsApi settings, SettingsIdentityContext owner)
    {
        try
        {
            var values = await settings.GetContractEffectiveSettingsAsync(owner, ["tv.timezone"]);
            var chosen = values.Settings.FirstOrDefault(setting => setting.Key == "tv.timezone");
            var zone = chosen is { Source: not "default", Value.ValueKind: JsonValueKind.String } ? LiveZone.Find(chosen.Value.GetString()) : null;
            zone ??= TimeZoneInfo.Local;
            if (!ReferenceEquals(live, _channel) || zone.Id == _liveZone.Id) return;
            _liveZone = zone;
            live.Refresh();
        }
        catch (Exception error) { LogToFile("state_trace.txt", $"Live time zone not read: {error.GetType().Name}"); }
    }

    // --- what the server and Windows say meanwhile

    private static bool IsLiveOnline(string serverAddress)
    {
        // A server on this machine needs no network.
        if (Uri.TryCreate(serverAddress, UriKind.Absolute, out var server) && server.IsLoopback) return true;
        try { return NetworkInformation.GetInternetConnectionProfile() != null; }
        catch { return true; }
    }

    private sealed class LiveSubscription(Action release) : IDisposable
    {
        private Action? _release = release;
        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }

    private IDisposable SubscribeLiveEvents(LiveChannelPlayback live, DispatcherQueue dispatcher)
    {
        var events = App.Services.GetRequiredService<EventChannelClient>();
        void Run(Action act) => dispatcher.TryEnqueue(() =>
        {
            if (ReferenceEquals(live, _channel)) act();
        });
        void OnSnapshot(string channel, JsonElement data)
        {
            if (channel != "tv") return;
            var revision = LineupRevision(data);
            Run(() =>
            {
                // The first one says what is known already; a later one follows a gap in which anything may have been said.
                live.GuideChanged(revision, onlyLineup: !_liveSnapshotSeen);
                _liveSnapshotSeen = true;
            });
        }
        void OnEvent(string channel, string name, JsonElement data)
        {
            if (channel != "tv") return;
            switch (name)
            {
                case "tv.guide_changed":
                    LiveGate.Invalidate();
                    var guide = LineupRevision(data);
                    Run(() => live.GuideChanged(guide));
                    break;
                case "tv.collections_changed":
                    var lineup = LineupRevision(data);
                    Run(() => live.GuideChanged(lineup, onlyLineup: true));
                    break;
                case "tv.session_ended" when Text(data, "session_id") is { } session:
                    var reason = Text(data, "reason") ?? "";
                    Run(() => live.SessionEnded(session, reason));
                    break;
            }
        }
        void OnNetwork(object sender)
        {
            var online = IsLiveOnline(_liveOwner.BaseUrl);
            Run(() => live.SetOnline(online));
        }
        void OnLanguage(object? sender, AppLocaleChangedEventArgs args) => Run(live.Refresh);
        // Another profile or account: its channels are not this one's.
        void OnOwner()
        {
            if (!_localAuthority.ApiClient.IsCurrentIdentityContext(_liveOwner)) Run(() => _ = CloseAsync());
        }
        events.SnapshotReceived += OnSnapshot;
        events.EventReceived += OnEvent;
        NetworkInformation.NetworkStatusChanged += OnNetwork;
        LocaleService.Shared.Changed += OnLanguage;
        _localAuthority.Auth.ProfileChanged += OnOwner;
        _localAuthority.Auth.UserChanged += OnOwner;
        var subscription = events.Subscribe("tv");
        return new LiveSubscription(() =>
        {
            events.SnapshotReceived -= OnSnapshot;
            events.EventReceived -= OnEvent;
            NetworkInformation.NetworkStatusChanged -= OnNetwork;
            LocaleService.Shared.Changed -= OnLanguage;
            _localAuthority.Auth.ProfileChanged -= OnOwner;
            _localAuthority.Auth.UserChanged -= OnOwner;
            subscription.Dispose();
        });
    }

    private static string? LineupRevision(JsonElement data) => Text(data, "lineup_revision");

    private static string? Text(JsonElement data, string name)
        => data.ValueKind == JsonValueKind.Object && data.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    // --- mpv's events while a channel is on; each comes on mpv's thread

    private void OnLivePauseChanged(bool paused)
    {
        IsPaused = paused;
        InvokeSubscribersSafely(PauseChanged, paused, nameof(PauseChanged));
    }

    /// <summary>A press on the live controls.</summary>
    private void OnLiveScriptMessage(string[] args)
    {
        if (_channel is not { } live) return;
        switch (args[0])
        {
            case "silo-live-channel" when args.Length > 1:
                live.Step(args[1] == "up" ? ChannelStep.Up : ChannelStep.Down, held: args.Length > 2 && args[2] == "true");
                break;
            case "silo-live-favorite": live.ToggleFavorite(); break;
            case "silo-live-guide": live.OpenGuide(); break;
            case "silo-live-list" when args.Length < 2: live.ToggleList(); break;
            case "silo-live-list" when args[1] == "close": live.CloseList(); break;
            case "silo-live-list": live.TypeNumber(args[1]); break;
            case "silo-live-golive": live.Transport.GoLive(); break;
            case "silo-live-skip" when args.Length > 1: live.Transport.Skip(back: args[1] == "back"); break;
            case "silo-live-seek" when args.Length > 1:
                if (args[1] == "earliest") live.Transport.SeekBehind(double.PositiveInfinity);
                else if (double.TryParse(args[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var behind)) live.Transport.SeekBehind(behind);
                break;
            case "silo-live-retry": live.Retry(); break;
            case "silo-live-button" when args.Length > 1: live.PressExtra(args[1]); break;
            case "silo-live-controls" when args.Length > 1: live.SetControlsShown(args[1] == "true"); break;
            case "silo-live-layout": _liveSurface?.SetLayout(args); break;
            case "silo-live-info" when args.Length > 1: live.SetInfoShown(args[1] == "true"); break;
            case "silo-live-logo-box" when args.Length > 2: _liveSurface?.SetScreenLogoBox(args[1], args[2]); break;
            case "silo-live-logo-received" when args.Length > 3: _liveSurface?.ScreenLogoReceived(args[1], args[2], args[3]); break;
            case "silo-live-logo-shown" when args.Length > 1 && int.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var serial):
                live.ScreenLogoShown(serial);
                break;
        }
    }
}

/// <summary>Opens channels for the guide, the Home rows and the sidebar.</summary>
public sealed class LiveChannelPlayer(PlayerService player) : ILiveChannelPlayer
{
    public Task OpenAsync(LiveChannelRequest request, CancellationToken cancellationToken = default)
    {
        var dispatcher = App.MainWindowInstance?.DispatcherQueue;
        if (dispatcher is null or { HasThreadAccess: true }) return player.WatchChannelAsync(request, cancellationToken: cancellationToken);
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!dispatcher.TryEnqueue(async () =>
        {
            try
            {
                await player.WatchChannelAsync(request, cancellationToken: cancellationToken);
                opened.TrySetResult();
            }
            catch (OperationCanceledException) { opened.TrySetCanceled(CancellationToken.None); }
            catch (Exception error) { opened.TrySetException(error); }
        })) opened.TrySetResult();
        return opened.Task;
    }
}
