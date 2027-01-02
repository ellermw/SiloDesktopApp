using Microsoft.Extensions.DependencyInjection;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Core.Services.Updates;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views.Admin;
using System.IO.Pipes;
using System.Text;

namespace SiloPlayer;

public partial class App : Application
{
    private static IServiceProvider? _services;
    private Window? _window;
    private UiStallMonitor? _uiStallMonitor;
    private Mutex? _singleInstanceMutex;
    private CancellationTokenSource? _activationPipeCts;
    private readonly EarlyActivations _earlyActivations = new();
    private AppInstanceNames _instanceNames = AppInstanceNames.Create(null);

    public static IServiceProvider Services =>
        _services ?? throw new InvalidOperationException("Service provider not initialized.");

    public static MainWindow? MainWindowInstance { get; private set; }

    public App()
    {
        StartupTiming.Current?.AppConstructing();
        TaskbarIdentity.InitializeProcess();
        RequestedTheme = ThemeService.NativeTheme;
        this.InitializeComponent();
        _services = ConfigureServices();

        // Apply saved theme before the first window renders
        try
        {
            var themeService = _services.GetRequiredService<ThemeService>();
            themeService.ApplySavedTheme();
        }
        catch { /* first launch, no saved theme */ }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs e)
    {
        if (Environment.ProcessPath is { } executable && SiloPlayer.Core.Services.Updates.AppUpdateInstallGate.InstallationInProgress(executable))
        {
            SiloPlayer.Helpers.AppUpdateNotice.Show();
            Exit();
            return;
        }
        _instanceNames = AppInstanceNames.Create(Environment.GetEnvironmentVariable("SILO_QA_INSTANCE_ID"));
        _singleInstanceMutex = new Mutex(
            initiallyOwned: true,
            name: _instanceNames.MutexName,
            createdNew: out var isPrimaryInstance);
        if (!isPrimaryInstance)
        {
            ForwardActivationToPrimary(e.Arguments);
            LocalLog.AppendLine("auth_startup.txt", "secondary_instance_blocked | activation_forwarded");
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
            Exit();
            return;
        }
        // Listen before the window is built. A second launch (a link or a sign-in callback) gives
        // up after two seconds; when the listener only started after the window was shown, a launch
        // during a slow start lost its argument.
        StartActivationPipeListener();

        // Global unhandled exception handler -- write to crash log instead of silently dying.
        // Walks the entire InnerException chain so XamlParseException reasons (which are
        // usually nested) are captured, not just the top-level "RangeBase.Value" message.
        this.UnhandledException += (sender, args) =>
        {
            args.Handled = true;
            // The process can still end after this handler; queued lines would be lost.
            using var writeThrough = LocalLog.BeginWriteThrough();
            LocalLog.AppendLines("crash.txt", new[]
            {
                $"utc={DateTime.UtcNow:O} version={typeof(App).Assembly.GetName().Version}",
                "message=" + LocalLog.RedactDiagnosticText(args.Message),
                "last UI operation=" + LocalLog.RedactDiagnosticText(PerfBreadcrumb),
            });
            LocalLog.AppendLines("crash.txt", GetUiDiagnosticSnapshot());
            if (args.Exception != null)
                LocalLog.AppendException("crash.txt", args.Exception, "App.UnhandledException");

            // Write the crash record before a queue flush can stall.
            try { PlayerService.FlushLogs(); }
            catch { /* Best-effort trace flush. */ }
        };

        // Exceptions on worker threads bypass Application.UnhandledException and end the process.
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            using var writeThrough = LocalLog.BeginWriteThrough();
            LocalLog.AppendLines("crash.txt", new[]
            {
                $"utc={DateTime.UtcNow:O} version={typeof(App).Assembly.GetName().Version} terminating={args.IsTerminating}",
                "last UI operation=" + LocalLog.RedactDiagnosticText(PerfBreadcrumb),
            });
            if (args.ExceptionObject is Exception exception)
                LocalLog.AppendException("crash.txt", exception, "AppDomain.UnhandledException");

            try { PlayerService.FlushLogs(); }
            catch { /* Best-effort trace flush. */ }
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
            LocalLog.AppendException("errors.txt", args.Exception, "TaskScheduler.UnobservedTaskException");

        // Seed the interface language before the first window paints: the cached
        // profile choice or the device languages, until a profile's setting loads.
        try { Services.GetRequiredService<SiloPlayer.Core.Localization.AppLocaleCoordinator>().ApplyBeforeSettings(); }
        catch (Exception ex) { LocalLog.AppendException("errors.txt", ex, "app_language_startup"); }
        // Start cache maintenance only after this process owns the instance mutex.
        PlayerService.ClearLiveArtwork();
        var images = Services.GetRequiredService<ImageService>();
        _window = new MainWindow();
        StartupTiming.Current?.WindowCreated(_window);
        MainWindowInstance = (MainWindow)_window;
        // Set the update restart frame before either activation path can show the window.
        MainWindowInstance.ApplyRelaunchPlacement();
        MainWindowInstance.ActivateFromArgument(e.Arguments);
        _window.Activate();
        StartupTiming.Current?.WindowActivated();
        // Arguments a second launch forwarded while this window was being built.
        foreach (var argument in _earlyActivations.Release())
            MainWindowInstance.ActivateFromArgument(argument);
        StartDirectConnections(Services);
        _window.Closed += (_, _) =>
        {
            // On the UI thread: a log disk that does not answer must not keep the window from closing.
            PlayerService.FlushLogsWithTimeout(TimeSpan.FromSeconds(2));
            PlayerService.ClearLiveArtwork();
            images.Dispose();
            _activationPipeCts?.Cancel();
            StopDirectConnections();
            _activationPipeCts?.Dispose();
            _activationPipeCts = null;
        };

        StartUiThreadLagDetector();
    }

    private void ForwardActivationToPrimary(string? argument)
    {
        if (string.IsNullOrWhiteSpace(argument)) return;
        try
        {
            using var pipe = new NamedPipeClientStream(
                ".",
                _instanceNames.PipeName,
                PipeDirection.Out,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            pipe.ConnectAsync(timeout.Token).GetAwaiter().GetResult();
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: false)
            {
                AutoFlush = true,
            };
            writer.WriteLine(Convert.ToBase64String(Encoding.UTF8.GetBytes(argument)));
        }
        catch (Exception ex)
        {
            LocalLog.AppendLine("auth_startup.txt", $"activation_forward_failed | type={ex.GetType().Name}");
        }
    }

    private void StartActivationPipeListener()
    {
        _activationPipeCts = new CancellationTokenSource();
        var token = _activationPipeCts.Token;
        // Off the UI thread, so a forwarded argument is read while the window is still being built.
        _ = Task.Run(() => ListenForActivationsAsync(token));
    }

    private async Task ListenForActivationsAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream(
                    _instanceNames.PipeName,
                    PipeDirection.In,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(ct);
                using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
                var encoded = await reader.ReadLineAsync(ct);
                if (string.IsNullOrWhiteSpace(encoded)) continue;
                var argument = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
                if (_earlyActivations.TryHold(argument)) continue;
                MainWindowInstance?.DispatcherQueue.TryEnqueue(
                    () => MainWindowInstance?.ActivateFromArgument(argument));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                LocalLog.AppendLine("auth_startup.txt", $"activation_receive_failed | type={ex.GetType().Name}");
            }
        }
    }

    /// <summary>The last named interface operation (ui_lag.txt and crash reports).</summary>
    public static string PerfBreadcrumb => UiStallLog.Shared.Breadcrumb;

    // Kept in memory and written only on an unhandled exception. Record counts,
    // indices and lifecycle events rather than media titles or credentials.
    private static readonly Queue<string> UiDiagnosticEvents = new();

    public static string[] GetUiDiagnosticSnapshot()
    {
        lock (UiDiagnosticEvents)
            return UiDiagnosticEvents.Select(LocalLog.RedactDiagnosticText).ToArray();
    }

    public static void RecordUiDiagnostic(string value)
    {
        lock (UiDiagnosticEvents)
        {
            while (UiDiagnosticEvents.Count >= 64)
                UiDiagnosticEvents.Dequeue();
            UiDiagnosticEvents.Enqueue($"{DateTime.Now:HH:mm:ss.fff} {value}");
        }
    }

    public static void SetPerfBreadcrumb(string value) => UiStallLog.Shared.SetBreadcrumb(value);

    private void StartUiThreadLagDetector()
    {
        // Each ui_lag.txt line names the page, the last navigation or input, playback and the
        // longest measured interface operation; nothing is written while the thread keeps up.
        _uiStallMonitor = new UiStallMonitor(UiStallLog.Shared, () => Services.GetService<NavigationService>()?.Frame, PlaybackForStallLog);
        _uiStallMonitor.Start();
    }

    private static string PlaybackForStallLog()
    {
        var player = Services.GetService<PlayerService>();
        return player is null || player.State == PlayerState.Idle ? "idle" : player.IsPaused ? "paused" : "playing";
    }

    // A stamp mismatch disables semantic channel identity; it must not fail
    // service resolution (and with it MainWindow construction) at startup.
    private static SiloPlayer.Core.Models.Updates.ReleaseVersion? ReadInstalledReleaseVersion()
    {
        try { return SiloPlayer.Core.Models.Updates.ReleaseVersion.FromAssembly(typeof(App).Assembly); }
        catch (InvalidDataException ex)
        {
            LocalLog.AppendLine("updates.txt", "installed_identity_invalid " + ex.Message);
            return null;
        }
    }

    private static string? ReadInstallationRoot()
    {
        try { return UpdateInstallation.FindRegisteredRoot(Environment.ProcessPath!); }
        catch (Exception ex)
        {
            LocalLog.AppendLine("updates.txt", "installation_root_invalid kind=" + ex.GetType().Name);
            return null;
        }
    }

    private static bool PreferIncrementalUpdates(string? root)
    {
        try
        {
            return root != null && SideBySideInstallation.ReadState(root) is not null;
        }
        catch (Exception ex)
        {
            LocalLog.AppendLine("updates.txt", "installation_state_invalid kind=" + ex.GetType().Name);
            return false;
        }
    }

    private static IServiceProvider ConfigureServices()
    {
        var services = new ServiceCollection();

        // App data directory
        var appDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SiloPlayer");

        var imageCacheDir = Path.Combine(appDataDir, "ImageCache");

        // Core services
        services.AddSingleton(new SettingsService(appDataDir));
        services.AddSingleton(provider =>
        {
            var installationRoot = ReadInstallationRoot();
            return new SiloPlayer.Core.Services.Updates.AppUpdateService(
                new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, AutomaticDecompression = System.Net.DecompressionMethods.None })
                    { Timeout = Timeout.InfiniteTimeSpan },
                Path.Combine(appDataDir, "updates"), typeof(App).Assembly.GetName().Version!,
                message => LocalLog.AppendLine("updates.txt", message))
                {Channel=provider.GetRequiredService<SettingsService>().Load().UpdateChannel,
                    PersistChannel=channel =>
                    {
                        var preferences=provider.GetRequiredService<SettingsService>(); var settings=preferences.Load();
                        var previous=settings.UpdateChannel;
                        settings.UpdateChannel=channel;
                        try { preferences.Save(settings); }
                        catch { settings.UpdateChannel=previous; throw; }
                    },
                    InstalledReleaseVersion=ReadInstalledReleaseVersion(),
                    PreferIncrementalUpdates=PreferIncrementalUpdates(installationRoot),
                    InstalledPayloadDirectory=AppContext.BaseDirectory,InstallationRoot=installationRoot};
        });
        services.AddSingleton<IAppUpdateInstaller>(new WindowsAppUpdateInstaller(Path.Combine(appDataDir, "updates")));
        services.AddSingleton<CredentialStore>();
        services.AddSingleton<ICredentialStore>(sp => sp.GetRequiredService<CredentialStore>());

        // HTTP client and API
        services.AddSingleton<HttpClient>(_ =>
        {
            // Browser fetch automatically negotiates compressed responses and
            // modern HTTP versions. Match that transport behavior so large
            // catalog/search payloads are not downloaded uncompressed or
            // serialized behind an HTTP/1.1 connection.
            return SiloHttpClientFactory.CreateClient();
        });
        services.AddSingleton<SiloApiClient>(sp =>
        {
            var http = sp.GetRequiredService<HttpClient>();
            var client = new SiloApiClient(http, SiloHttpClientFactory.CreateBackupsClient());

            // Pre-set base URL from saved server if available
            var settingsService = sp.GetRequiredService<SettingsService>();
            var settings = settingsService.Load();
            if (string.IsNullOrWhiteSpace(settings.DeviceId))
            {
                settings.DeviceId = $"silo-desktop-{Guid.NewGuid():N}";
                settingsService.Save(settings);
            }
            client.SetDeviceMetadata(
                settings.DeviceId,
                Environment.MachineName,
                "windows");
            client.SetClientMetadata(
                SiloApiClient.DefaultClientName,
                SiloPlayer.Core.Services.InstalledClientVersion.Current);

            if (settings.Servers.Count > 0)
            {
                var serverUrl = settings.Servers.OrderByDescending(s => s.LastUsed).First().Url;
                client.SetBaseUrl(serverUrl);
            }
            client.Artwork.Restore(settings.ArtworkLadders);

            return client;
        });

        // API wrappers
        services.AddSingleton<AuthApi>(sp => new AuthApi(sp.GetRequiredService<SiloApiClient>()));
        services.AddSingleton<HomeApi>(sp => new HomeApi(sp.GetRequiredService<SiloApiClient>()));
        services.AddSingleton<CatalogApi>(sp => new CatalogApi(sp.GetRequiredService<SiloApiClient>()));
        services.AddSingleton<NotInterestedService>(sp => Controls.NotInterestedActions.CreateService(sp.GetRequiredService<CatalogApi>()));
        services.AddSingleton<SettingsApi>(sp => new SettingsApi(sp.GetRequiredService<SiloApiClient>()));
        // Interface language: Core chooses, the window applies. First resolved on the UI thread in OnLaunched.
        services.AddSingleton(SiloPlayer.Core.Localization.LocaleService.Shared);
        services.AddSingleton(sp => new SiloPlayer.Core.Localization.AppLanguagePreference(sp.GetRequiredService<SettingsApi>()));
        services.AddSingleton(sp => new SiloPlayer.Core.Localization.AppLocaleCoordinator(
            sp.GetRequiredService<SiloPlayer.Core.Localization.AppLanguagePreference>(), SiloPlayer.Core.Localization.LocaleService.Shared,
            sp.GetRequiredService<SettingsService>(), AppLocalization.DeviceLanguages, AppLocalization.DeviceFormatCulture,
            AppLocalization.PostTo(Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread())));
        services.AddSingleton<WebhookSyncApi>(sp => new WebhookSyncApi(sp.GetRequiredService<SiloApiClient>()));
        services.AddSingleton<PlexBrowserAuthApi>();
        services.AddSingleton<PlaybackApi>(sp => new PlaybackApi(sp.GetRequiredService<SiloApiClient>()));
        services.AddSingleton<IWatchCompanionApi>(sp => new WatchCompanionApi(sp.GetRequiredService<SiloApiClient>()));
        services.AddSingleton(sp => new SiloPlayer.Core.Services.WatchCompanion.WatchCompanionCapabilityCache(sp.GetRequiredService<IWatchCompanionApi>()));
        services.AddSingleton<MediaMaintenanceApi>(sp => new MediaMaintenanceApi(sp.GetRequiredService<SiloApiClient>()));
        services.AddSingleton<EpisodeOrderApi>();
        services.AddSingleton(new EpisodeOrderActivity());
        services.AddSingleton<PeopleApi>(sp => new PeopleApi(sp.GetRequiredService<SiloApiClient>()));
        services.AddSingleton<CollectionsApi>(sp => new CollectionsApi(sp.GetRequiredService<SiloApiClient>()));
        services.AddSingleton<DownloadsApi>(sp => new DownloadsApi(sp.GetRequiredService<SiloApiClient>()));
        services.AddSingleton<RequestsApi>(sp => new RequestsApi(sp.GetRequiredService<SiloApiClient>(), sp.GetRequiredService<AuthService>()));
        // Media issue reports: the viewer API and the one shared "can this viewer report" status.
        services.AddSingleton<IssuesApi>(sp => new IssuesApi(sp.GetRequiredService<SiloApiClient>()));
        services.AddSingleton(sp => new SiloPlayer.Core.Services.IssueStatusStore(sp.GetRequiredService<IssuesApi>(),
            sp.GetRequiredService<SiloApiClient>(), sp.GetRequiredService<AuthService>()));
        // Live TV: the viewer's reads, whether the profile has it, and the page. The player registers ILiveChannelPlayer.
        services.AddLiveTv();
        // Live TV's On Now rows on Home and in Customize Home; the store shares one capability read.
        services.AddSingleton(sp => new SiloPlayer.Core.Services.HomeOnNow.HomeOnNowStore(
            new SiloPlayer.Core.Services.HomeOnNow.HomeOnNowApi(sp.GetRequiredService<SiloApiClient>()),
            tv: sp.GetRequiredService<SiloPlayer.Core.Services.Tv.TvReadCoordinator>()));
        services.AddSingleton<NotificationsApi>(sp => new NotificationsApi(sp.GetRequiredService<SiloApiClient>()));
        services.AddSingleton<HistoryImportApi>(sp => new HistoryImportApi(sp.GetRequiredService<SiloApiClient>()));
        services.AddSingleton<RecommendationsApi>(sp => new RecommendationsApi(sp.GetRequiredService<SiloApiClient>()));
        services.AddSingleton<ApiKeysApi>(sp => new ApiKeysApi(sp.GetRequiredService<SiloApiClient>()));
        services.AddSingleton<WatchProvidersApi>(sp => new WatchProvidersApi(sp.GetRequiredService<SiloApiClient>()));
        services.AddSingleton<EbooksApi>(sp => new EbooksApi(sp.GetRequiredService<SiloApiClient>()));
        services.AddTransient<PlaybackManager>();

        // Auth service
        services.AddSingleton<AuthService>(sp => new AuthService(
            sp.GetRequiredService<SiloApiClient>(),
            sp.GetRequiredService<AuthApi>(),
            sp.GetRequiredService<ICredentialStore>()));

        // Event channel client (realtime WebSocket for history_import, sessions, etc.)
        services.AddSingleton<EventChannelClient>();

        // The Admin Monitor placements share one authority owner and event-channel lease.
        services.AddSingleton<AdminMonitorApi>();
        // Insights reads (no page yet) and the one refresh window every Insights read shares.
        services.AddSingleton<AdminInsightsApi>();
        services.AddSingleton<AdminInsightsRefreshGate>();
        services.AddSingleton<AdminPluginAppsApi>();
        services.AddSingleton<AdminMonitorAuthority>();
        AdminConfigureServices.Add(services);
        services.AddAdminSignInSecurity();
        services.AddAdminTvAccess();
        services.AddAdminPlaybackAudit();
        services.AddAdminInsights();
        services.AddSingleton(new SiloPlayer.Core.Services.Admin.AdminInsightsProblemsPreferences(Path.Combine(appDataDir, "monitor-ui")));
        services.AddAdminSubtitleFiles();
        services.AddAdminLiveViewers();
        services.AddAdminUsers();
        services.AddAdminLibraries();
        services.AddAdminTvChannelPage();
        services.AddAdminPlugins();
        services.AddAdminTvSourceChannels();
        services.AddAdminTvSources();
        services.AddAdminAutoscanSources();
        services.AddAdminTvSchedule();
        services.AddAdminAutoscanSettings();
        services.AddAdminAutoscanActivity();
        services.AddAdminPreparedFiles();
        services.AddAdminTvGenreChannels();
        services.AddAdminCollections();
        services.AddAdminTvChannels();
        services.AddAdminHomeSections();
        services.AddAdminTvCollections();
        services.AddAdminUserResources();
        services.AddAdminRequests();
        services.AddAdminTvSources();
        services.AddAdminIssues();
        services.AddAdminLiveTvSettings();

        services.AddSingleton<LogsStreamClient>();
        services.AddSingleton(sp => new ServerActivityStore(
            sp.GetRequiredService<AdminMonitorApi>(), sp.GetRequiredService<AdminMonitorAuthority>(),
            new EventChannelAdminRealtime(sp.GetRequiredService<EventChannelClient>()), new SystemAdminScheduler()));

        // Image service
        services.AddSingleton(sp => new ImageService(imageCacheDir,
            resolveServerUrl: sp.GetRequiredService<SiloApiClient>().ResolveServerUrl));

        // Theme service
        services.AddSingleton<ThemeService>();

        // Navigation
        services.AddSingleton<NavigationService>();

        // F2: Application-wide toast notifications. MainWindow registers its
        // ToastContainer with this service on construction.
        services.AddSingleton<ToastService>();

        // Card overlay prefs (kill switch + admin defaults + user override).
        // Populated lazily on first PosterCard bind.
        services.AddSingleton<CardOverlayService>();
        services.AddSingleton<UICustomizationService>();
        services.AddSingleton(provider =>
        {
            var cache = new ItemDetailPrefetchCache(
                provider.GetRequiredService<CatalogApi>(),
                provider.GetRequiredService<AuthService>());
            provider.GetRequiredService<PlaybackApi>().SubtitlePreferenceChanged +=
                preferenceId => cache.InvalidateUserState([preferenceId], [preferenceId]);
            provider.GetRequiredService<SettingsApi>().LocalProfileSettingChanged += key =>
            {
                if (key is SubtitleSelectionSettings.LanguageKey or SubtitleSelectionSettings.ModeKey
                    or SubtitleSelectionSettings.FallbackKey or SubtitleSelectionSettings.ForcedKey) cache.Clear();
            };
            DetailCacheInvalidation.Attach(cache,
                isCurrentIdentity: provider.GetRequiredService<SiloApiClient>().IsCurrentIdentityContext);
            return cache;
        });
        // Remote catalog item changes: drop cached detail and refresh an open detail page.
        services.AddSingleton(provider => new DetailMetadataChangeHub(
            provider.GetRequiredService<ItemDetailPrefetchCache>()));
        services.AddSingleton<EpisodeSpoilerPreferences>();

        // Player service (owns mpv lifecycle, not tied to page navigation)
        // Direct connections: the routing always exists (it answers "regular" until a helper is attached); the service
        // itself is built off the UI thread after the first window (App.DirectConnections.cs).
        services.AddSingleton(provider => new DirectConnectionsApi(
            provider.GetRequiredService<SiloApiClient>()));
        services.AddSingleton(CreateDirectMediaRouting);
        services.AddSingleton<PlayerService>();
        // Live channels: whether this profile has them, their routes, and the player the guide opens them in.
        services.AddSingleton(sp => new SiloPlayer.Core.Api.TvPlaybackApi(sp.GetRequiredService<SiloApiClient>()));
        services.AddSingleton(sp => new SiloPlayer.Core.Services.LiveTv.TvPlaybackGate(sp.GetRequiredService<SiloApiClient>(), sp.GetRequiredService<TvPlaybackApi>()));
        services.AddSingleton<SiloPlayer.Core.Services.Tv.ILiveChannelPlayer, LiveChannelPlayer>();
        services.AddSingleton<SiloPlayer.Services.LiveTv.IScheduledChannelPlayer, ScheduledChannelPlayer>();
        services.AddSingleton<SiloPlayer.Services.LiveTv.ITvChannelTray, SiloPlayer.Services.LiveTv.LiveChannelTray>();
        // One for the app's life: a channel whose HEVC failed here is not asked for it again.
        services.AddSingleton<SiloPlayer.Core.Services.LiveTv.ILiveCapabilityProvider>(sp => SiloPlayer.Core.Services.LiveTv.LiveHevcCapabilities.For(
            sp.GetRequiredService<SiloApiClient>(), sp.GetRequiredService<SiloPlayer.Core.Services.LiveTv.TvPlaybackGate>(),
            static () => PlaybackConnectionNetwork.CaptureForQuality().Metered));
        services.AddSingleton<SiloPlayer.Services.SiloCast.SiloCastReceiverService>();
        services.AddSingleton<AccessibilityService>();

        // Watch-Together coordinator — bridges room VM and PlayerService so
        // synced transport commands reach mpv. Must be constructed on the UI
        // thread; resolved lazily by WatchTogetherRoomPage on load.
        services.AddSingleton<WatchTogetherCoordinator>();

        // ViewModels
        services.AddTransient<ServerSelectViewModel>();
        services.AddTransient<LoginViewModel>();
        services.AddTransient<SignupViewModel>();
        services.AddTransient<InviteClaimViewModel>();
        services.AddTransient<ActivateDeviceViewModel>();
        services.AddTransient<ProfileSelectViewModel>();
        services.AddTransient<MainViewModel>();
        services.AddTransient<HomeViewModel>();
        services.AddSingleton<ThemeMusicService>();
        services.AddTransient<LibraryViewModel>();
        services.AddTransient<ItemDetailViewModel>();
        services.AddTransient<SearchViewModel>();
        services.AddTransient<FavoritesViewModel>();
        services.AddTransient<WatchlistViewModel>();
        services.AddTransient<HistoryViewModel>();
        services.AddTransient<RecommendationsViewModel>();
        services.AddTransient<RecommendationSectionViewModel>();
        services.AddTransient<CalendarViewModel>();
        services.AddTransient<PersonDetailViewModel>();
        services.AddTransient<CollectionsViewModel>();
        services.AddTransient<CollectionEditorViewModel>();
        services.AddTransient<SmartCollectionWizardViewModel>();
        services.AddTransient<DownloadsViewModel>();
        services.AddTransient<RequestsViewModel>();
        services.AddTransient<NotificationsViewModel>();
        services.AddTransient<IssuesListViewModel>(sp => new IssuesListViewModel(sp.GetRequiredService<IssuesApi>()));
        services.AddTransient<SettingsViewModel>();
        services.AddTransient<WatchTogetherJoinViewModel>();
        services.AddTransient<WatchTogetherRoomViewModel>();
        services.AddTransient<SiloPlayer.ViewModels.TasteSeedViewModel>();
        services.AddTransient<SiloPlayer.ViewModels.NotificationSettingsViewModel>();

        var provider = services.BuildServiceProvider();

        // Wire automatic token refresh on 401 responses
        var apiClient = provider.GetRequiredService<SiloApiClient>();
        var authService = provider.GetRequiredService<AuthService>();
        apiClient.SetTokenRefresher(ct => authService.TryRefreshAsync(ct));
        apiClient.SetProfileVerificationRequiredHandler(authService.HandleProfileVerificationRequired);

        return provider;
    }
}
