using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;
using SiloPlayer.Services;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Messaging;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;

internal static class Program
{
    internal static string AppDirectory => Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_APP_DIRECTORY")!;
    internal static string ResultDirectory => Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_RESULT_DIRECTORY")!;

    [STAThread]
    private static void Main()
    {
        // Tests load the real published controls without constructing Silo.App,
        // starting its auth/navigation, or using the user's application data.
        Environment.SetEnvironmentVariable(LocalLog.LogDirectoryEnvironmentVariable, ResultDirectory);
        Environment.SetEnvironmentVariable("SILOPLAYER_READER_CACHE_DIRECTORY", Path.Combine(ResultDirectory, "reader-cache"));
        AssemblyLoadContext.Default.Resolving += (context, name) =>
        {
            var path = Path.Combine(AppDirectory, name.Name + ".dll");
            return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
        };
        // SiloPlayer.dll is copied beside this host, but its native engine stays
        // in the published app directory. Managed resolution does not cover P/Invoke.
        AssemblyLoadContext.Default.ResolvingUnmanagedDll += (assembly, name) =>
            assembly == typeof(SiloPlayer.Player.MpvInterop).Assembly && name == "libmpv-2.dll"
                ? NativeLibrary.Load(Path.Combine(AppDirectory, name))
                : IntPtr.Zero;
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log(e.ExceptionObject.ToString()!);
        try
        {
            NativeDisplayState.Start();
            WinRT.ComWrappersSupport.InitializeComWrappers();
            Application.Start(_ =>
            {
                SynchronizationContext.SetSynchronizationContext(
                    new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
                new RegressionApp();
            });
            if (CompanionExitNativeFixture.Selected) CompanionExitNativeFixture.CheckLoopExited();
        }
        catch (Exception ex)
        {
            Log(ex.ToString());
            Environment.ExitCode = 1;
        }
    }

    private static readonly object LogGate = new();
    internal static void Log(string message)
    {
        lock (LogGate)
            File.AppendAllText(Path.Combine(ResultDirectory, "results.txt"), message + Environment.NewLine);
    }
}

internal sealed class RegressionApp : Application, IXamlMetadataProvider
{
    private readonly SiloPlayer.SiloPlayer_XamlTypeInfo.XamlMetaDataProvider _provider = new();
    private Window? _window;
    private static readonly string[] NativeQualityBaseCases = ["normal", "retired", "release", "successor-failure", "successor-success",
        "busy-quality-invalidation", "busy-quality-file-loaded", "busy-audio-invalidation", "busy-audio-file-loaded",
        "busy-version-file-loaded", "busy-legacy-invalidation", "busy-legacy-file-loaded"];
    private static readonly string[] NativeQualityReviewCases = ["legacy-version", "legacy-quality", "republish", "room-modes", "room-explanation", "terminal", "version-room-race", "terminal-legacy-version", "terminal-legacy-quality",
        "quality-access-refresh", "version-access-refresh", "quality-noop-invalidation", "version-noop-invalidation",
        "quality-off-server-error", "quality-off-timeout", "quality-off-invalid-url", "subtitle-dialog-unavailable"];
    private static readonly string[] NativeAudioCases = ["", "keyboard-click", "compact-keyboard-click", "retired-replan", "retired-success", "retired-cancellation",
        "successor-seek", "successor-recovery", "live-successor-seek", "live-successor-recovery",
        "live-successor-success-seek", "late-preference", "retired-presentation", "own-load-failure", "access-refresh", "noop-invalidation",
        "earlier-file-loaded", "earlier-file-loaded-failure", "quality-audio-successor",
        "access-refresh-replan", "accepted-version", "quality-second-step-failure", "quality-second-step-cancellation",
        "audio-plan-invalidation", "quality-plan-invalidation", "terminal-held-failure", "alternate-file"];
    public IXamlType GetXamlType(Type type) => _provider.GetXamlType(type);
    public IXamlType GetXamlType(string name) => _provider.GetXamlType(name);
    public XmlnsDefinition[] GetXmlnsDefinitions() => _provider.GetXmlnsDefinitions();

    public RegressionApp()
    {
        RequestedTheme = SiloPlayer.Services.ThemeService.NativeTheme;
        UnhandledException += (_, e) =>
        {
            Program.Log(e.Exception.ToString());
            Environment.ExitCode = 1;
            e.Handled = true;
            Exit();
        };
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        if (CompanionExitNativeFixture.Selected)
        {
            await CompanionExitNativeFixture.StartAsync();
            return;
        }
        if (Environment.GetEnvironmentVariable("SILO_NATIVE_OTHER_WINDOW") == "panel")
        {
            try { await AppUpdateNativeFixture.RunPresentationPeerAsync(); }
            catch (Exception ex) { Program.Log(ex.ToString()); Environment.ExitCode=1; }
            Exit(); return;
        }
        if (Environment.GetEnvironmentVariable("SILO_NATIVE_OTHER_WINDOW") == "1")
        {
            _window = new Window { Title = "Synthetic updater focus peer", Content = new Grid() };
            _window.AppWindow.Move(new(100, 100)); _window.AppWindow.Resize(new(240, 200));
            _window.Closed += (_, _) => Exit();
            _window.Activate();
            return;
        }
        try
        {
            Resources.MergedDictionaries.Add(new XamlControlsResources());
            Resources.MergedDictionaries.Add((ResourceDictionary)XamlReader.Load(
                File.ReadAllText(Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_THEME_PATH")!)));

            using var imageService = new ImageService(Path.Combine(Program.ResultDirectory, "image-cache"));
            using var http = new HttpClient(new FixtureHandler());
            var api = new SiloApiClient(http);
            api.SetBaseUrl("https://fixture.invalid");
            var overlays = new CardOverlayService(new SettingsApi(api));
            // Overlay preferences are unrelated to artwork and must not issue
            // requests. This is an isolated fixture service, not user state.
            typeof(CardOverlayService).GetField("_initialized", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(overlays, true);
            await using var services = new ServiceCollection()
                .AddSingleton(new SettingsService(Program.ResultDirectory))
                .AddSingleton(imageService)
                .AddSingleton(http)
                .AddSingleton(api)
                .AddSingleton(new CatalogApi(api))
                .AddSingleton(new MediaMaintenanceApi(api))
                .AddSingleton(new AuthService(api, new AuthApi(api)))
                .AddSingleton(new ToastService())
                .AddSingleton<WatchTogetherCoordinator>()
                .AddSingleton<SiloPlayer.Services.SiloCast.SiloCastReceiverService>()
                .AddSingleton(new UICustomizationService(new SettingsApi(api)))
                .AddSingleton(new RecommendationsApi(api))
                .AddSingleton(new ItemDetailPrefetchCache((_, _) => throw new InvalidOperationException("Unexpected detail fetch")))
                .AddTransient<ItemDetailViewModel>()
                .AddTransient(_ => new CalendarViewModel(new CatalogApi(api), new SettingsService(Program.ResultDirectory)) { HasLoaded = true })
                .AddSingleton(new PlayerService(new PlaybackApi(api), new CatalogApi(api),
                    new AuthService(api, new AuthApi(api)), api, new SettingsService(Program.ResultDirectory), new SettingsApi(api)))
                .AddSingleton(overlays)
                .AddAccountSettingsFixture()
                .AddMediaParityFixture()
                .BuildServiceProvider();
            typeof(SiloPlayer.App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!
                .SetValue(null, services);

            var parent = new StackPanel();
            var section = new StackPanel { Orientation = Orientation.Horizontal };
            parent.Children.Add(section);
            // A hidden native window runs the real WinUI load/unload/decoding
            // lifecycle while leaving the user's running player untouched.
            _window = new Window { Content = parent };
            _window.AppWindow.Move(new Windows.Graphics.PointInt32(-20000, -20000));
            _window.AppWindow.Show(false);
            await Task.Delay(150); // Allow the hidden native tree to acquire its XamlRoot.
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "detail-rating-also-in")
            {
                await DetailRatingAlsoInNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "home-badges-hero-heading")
            {
                await HomeBadgesHeroHeadingNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "home-loading-layout")
            {
                await HomeLoadingLayoutNativeFixture.RunPageAsync(_window, parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "home-hero-title-logo")
            {
                await HeroTitleLogoNativeFixture.RunAsync(_window, parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "viewer-text-size")
            {
                await ViewerTextSizeNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "accent-marks")
            {
                await AccentMarksNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "detail-studio-audio-season")
            {
                await DetailStudioAudioSeasonNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "audiobook-mini-narrow")
            {
                await AudiobookMiniBarNarrowNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "subtitle-dialog")
            {
                await SubtitleDialogFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "subtitle-upload-reject")
            {
                await SubtitleUploadRejectNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "profile-transfer-final")
            {
                await ProfileTransferFinalNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "profile-transfer-blocker")
            {
                Environment.SetEnvironmentVariable("SILO_NATIVE_PERSONAL_CASE", "notification-construction");
                await PersonalListsNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "playback-popup-layout")
            {
                await PlaybackPopupLayoutNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "video-speed")
            {
                await VideoPlaybackRateNativeFixture.RunAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "native-speed-presentation")
            {
                await PlaybackSpeedMenuNativeFixture.RunAsync(_window, presentationOnly: true);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "native-speed-menu")
            {
                await PlaybackSpeedMenuNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "native-speed-all")
            {
                await VideoPlaybackRateNativeFixture.RunAsync();
                await PlaybackSpeedMenuNativeFixture.RunAsync(_window);
                foreach (var mode in new[] { "normal", "retired", "release", "successor-failure", "successor-success" })
                    await PlaybackQualityMenuNativeFixture.RunAsync(_window, mode);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") is "artwork-motion" or "artwork-review" or "artwork-first-mount" or "artwork-pressure")
            {
                await ArtworkMotionNativeFixture.RunAsync(parent, _window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "library-unavailable")
            {
                await LibraryUnavailableNativeFixture.RunAsync(parent, _window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "library-policy")
            {
                await LibraryLettersNativeFixture.RunAsync(parent, _window, verifyPolicy: true);
                await LibraryLettersNativeFixture.RunAsync(parent, _window);
                await LibraryCursorNativeFixture.RunAsync(parent, _window);
                await LibraryReconnectNativeFixture.RunAsync(parent, _window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "episode-overview")
            {
                await EpisodeOverviewNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") is "boxset-search" or "boxset-search-quick" or "boxset-search-selection")
            {
                await BoxSetSearchNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "search-results")
            {
                await SearchResultsNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "boxset-menu-admission")
            {
                await EpisodeQuickPlayNativeFixture.VerifyMenuAdmissionAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "boxset-menu-lifecycle")
            {
                await EpisodeQuickPlayNativeFixture.VerifyMenuAdmissionAsync(parent, controls: true);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "boxset-menu")
            {
                await EpisodeQuickPlayNativeFixture.VerifyBoxSetMenuScopeAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "boxset-menu-owner")
            {
                await EpisodeQuickPlayNativeFixture.VerifyBoxSetMenuScopeAsync(parent, retiredOwnerChecks: true);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "boxset-unscoped")
            {
                await BoxSetUnscopedNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "boxsets-write")
            {
                await BoxSetNativeFixture.RunAsync(parent, invalidMemberChecks: false);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "boxset-room")
            {
                await BoxSetRoomNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            var boxSetSelector = Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY");
            if (boxSetSelector is "boxset-shell" or "boxset-shell-stress")
            {
                await EpisodeQuickPlayNativeFixture.VerifyBoxSetShellRefreshAsync(stress: boxSetSelector == "boxset-shell-stress");
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "boxset-pointer")
            {
                await EpisodeQuickPlayNativeFixture.VerifyBoxSetPointerAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "boxsets")
            {
                await BoxSetNativeFixture.RunAsync(parent);
                await BoxSetUnscopedNativeFixture.RunAsync(parent);
                await EpisodeQuickPlayNativeFixture.VerifyBoxSetShellRefreshAsync();
                await EpisodeQuickPlayNativeFixture.VerifyBoxSetPointerAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "native-party-refreshed")
            {
                await PlaybackAudioMenuNativeFixture.RunPartyAsync(_window, "menu");
                await PlaybackAudioMenuNativeFixture.RunPartyAsync(_window, "stale");
                var failures = new List<Exception>();
                foreach (var mode in new[] { "legacy-version", "legacy-quality", "republish", "room-modes", "room-explanation", "terminal", "version-room-race", "terminal-legacy-version", "terminal-legacy-quality" })
                {
                    try { await PlaybackQualityMenuNativeFixture.RunAsync(_window, mode); }
                    catch (Exception error) { Program.Log($"FAIL [{mode}]: {error.Message}"); failures.Add(error); }
                }
                if (failures.Count > 0) throw new AggregateException("Combined Party/Quality checks failed.", failures);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "native-party-actions")
            {
                await NativePartyActionsFixture.RunAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") is "native-party-menu" or "native-party-end" or "native-party-stale" or "native-party-direct")
            {
                await PlaybackAudioMenuNativeFixture.RunPartyAsync(_window, Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY")![13..]);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") is "library-selection" or "synced-sort-direction" or "collections-title-search" or "collections-mdblist-own" or "collections-mdblist-order")
            {
                await CollectionsAcceptanceNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "native-more-menu")
            {
                await PlaybackChapterMenuNativeFixture.RunMoreAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "native-chapters-menu")
            {
                await PlaybackChapterMenuNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "native-subtitle-dialogs")
            {
                await PlaybackAudioMenuNativeFixture.RunSubtitleDialogsAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") is "native-subtitle-menu" or "native-subtitle-failure" or "subtitle-exact-failed-sidecar")
            {
                await PlaybackAudioMenuNativeFixture.RunSubtitleAsync(_window, Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "native-subtitle-failure");
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") is "native-menu-geometry" or "native-menu-resize")
            {
                var previous = Environment.GetEnvironmentVariable("SILO_NATIVE_AUDIO_CASE");
                try
                {
                    Environment.SetEnvironmentVariable("SILO_NATIVE_AUDIO_CASE", Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "native-menu-geometry" ? "geometry" : "resize");
                    await PlaybackAudioMenuNativeFixture.RunAsync(_window);
                }
                finally { Environment.SetEnvironmentVariable("SILO_NATIVE_AUDIO_CASE", previous); }
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "native-quality-delivery")
            {
                foreach (var mode in NativeQualityBaseCases.Concat(NativeQualityReviewCases))
                    await PlaybackQualityMenuNativeFixture.RunAsync(_window, mode);
                var originalAudioCase = Environment.GetEnvironmentVariable("SILO_NATIVE_AUDIO_CASE");
                try
                {
                    foreach (var audioCase in NativeAudioCases.Concat(new[] { "geometry", "resize" }))
                    {
                        Environment.SetEnvironmentVariable("SILO_NATIVE_AUDIO_CASE", audioCase);
                        await PlaybackAudioMenuNativeFixture.RunAsync(_window);
                    }
                }
                finally { Environment.SetEnvironmentVariable("SILO_NATIVE_AUDIO_CASE", originalAudioCase); }
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "native-quality-all")
            {
                foreach (var mode in NativeQualityBaseCases)
                    await PlaybackQualityMenuNativeFixture.RunAsync(_window, mode);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") is "native-quality-review" or "native-quality-terminal-legacy")
            {
                var failures = new List<Exception>();
                var modes = Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "native-quality-terminal-legacy"
                    ? new[] { "terminal-legacy-version", "terminal-legacy-quality" }
                    : NativeQualityReviewCases;
                foreach (var mode in modes)
                {
                    try { await PlaybackQualityMenuNativeFixture.RunAsync(_window, mode); }
                    catch (Exception error) { Program.Log($"FAIL [{mode}]: {error.Message}"); failures.Add(error); }
                }
                if (failures.Count > 0) throw new AggregateException("Native Quality review regressions failed.", failures);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "native-touch-settings")
            {
                await PlaybackQualityMenuNativeFixture.RunAsync(_window, "touch-settings");
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "native-quality-menu")
            {
                await PlaybackQualityMenuNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "native-quality-sources")
            {
                await PlaybackQualityMenuNativeFixture.RunAsync(_window, "sources");
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "native-quality-retired")
            {
                await PlaybackQualityMenuNativeFixture.RunAsync(_window, "retired");
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "native-quality-release")
            {
                await PlaybackQualityMenuNativeFixture.RunAsync(_window, "release");
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "native-quality-successors")
            {
                await PlaybackQualityMenuNativeFixture.RunAsync(_window, "successor-failure");
                await PlaybackQualityMenuNativeFixture.RunAsync(_window, "successor-success");
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "native-audio-menu")
            {
                var selectedAudioCase = Environment.GetEnvironmentVariable("SILO_NATIVE_AUDIO_CASE");
                var audioCases = string.IsNullOrEmpty(selectedAudioCase)
                    ? NativeAudioCases
                    : new[] { selectedAudioCase };
                try
                {
                    foreach (var audioCase in audioCases)
                    {
                        Environment.SetEnvironmentVariable("SILO_NATIVE_AUDIO_CASE", audioCase);
                        await PlaybackAudioMenuNativeFixture.RunAsync(_window);
                    }
                }
                finally { Environment.SetEnvironmentVariable("SILO_NATIVE_AUDIO_CASE", selectedAudioCase); }
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "hud-completion-scope")
            {
                await PlaybackScopeNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "seek-previews")
            {
                await PlaybackSeekPreviewNativeFixture.RunAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") is "hud-completion" or "episode-air-date-next" or "live-playback-settings" or "next-up-off")
            {
                await PlaybackHudCompletionNativeFixture.RunAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "episode-air-date-party")
            {
                await PartyPickerNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "episode-air-date-ui")
            {
                await EpisodeAirDateNativeFixture.RunAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") is "playback-localization" or "episode-air-date-playback")
            {
                await PlaybackLocalizationNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "hud-nov12")
            {
                await PlaybackHudNov12SettingsNativeFixture.RunAsync(parent);
                await PlaybackHudNov12NativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "planned-copy-seeks")
            {
                await ActualTransportReloadNativeFixture.PlannedCopiesAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "transport-reload-actual")
            {
                await ActualTransportReloadNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "hls-abandoned-request")
            {
                await ActualTransportReloadNativeFixture.VerifyAbandonedHlsRequestAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "live-tv-first-picture")
            {
                await LiveTvFirstPictureNativeFixture.RunAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "live-tv-direct")
            {
                await LiveTvPlaybackNativeFixture.RunDirectAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "live-tv-playback")
            {
                await LiveTvPlaybackNativeFixture.RunAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "live-tv-dock")
            {
                await LiveTvPlaybackNativeFixture.RunDockAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "live-tv-tray")
            {
                await LiveTvPlaybackNativeFixture.RunTrayAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "live-tv-timeshift")
            {
                await LiveTvPlaybackNativeFixture.RunTimeshiftAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "live-tv-info")
            {
                await LiveTvPlaybackNativeFixture.RunInfoAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "live-tv-logo")
            {
                await LiveTvPlaybackNativeFixture.RunLogoAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "live-tv-hevc")
            {
                await LiveTvPlaybackNativeFixture.RunHevcAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "live-tv-scheduled")
            {
                await LiveTvPlaybackNativeFixture.RunScheduledAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "live-tv-captions")
            {
                await LiveTvPlaybackNativeFixture.RunCaptionsAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "transport-reload-controls")
            {
                await TransportReloadControlsNativeFixture.RunAsync(_window);

                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "osc-input-bindings")
            {
                await OscHudStatesNativeFixture.VerifyInputBindingsAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "mpv-pipeline-snapshots")
            {
                await OscHudStatesNativeFixture.VerifyPipelineSnapshotsAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "mpv-teardown-window")
            {
                await OscHudStatesNativeFixture.VerifyDeferredTeardownAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "osc-hud-states")
            {
                var reviewCase = Environment.GetEnvironmentVariable("SILO_HUD_REVIEW_CASE");
                if (string.IsNullOrEmpty(reviewCase))
                    await OscHudStatesNativeFixture.RunAsync(_window);
                await OscHudStatesNativeFixture.RunAsync(_window, reviewCase ?? "all");
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "direct-connection-playback")
            {
                await ActualTransportReloadNativeFixture.DirectPathAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "osc-direct-connection")
            {
                await OscHudStatesNativeFixture.VerifyDirectConnectionAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "osc-tick-lifecycle")
            {
                await OscHudStatesNativeFixture.VerifyOscTickLifecycleAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "episode-air-date-start-party")
            {
                await MediaInteractionsNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "watch-party-policy")
            {
                await MediaInteractionsNativeFixture.RunAsync(parent, policyOnly: true);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "intro-reoffer")
            {
                await OscHudStatesNativeFixture.RunAsync(_window, introOnly: true);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "watch-companion")
            {
                await WatchCompanionNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "player-marker-editor")
            {
                await PlayerMarkerEditorNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "home-row-review")
            {
                await HomeRowReviewNativeFixture.RunAsync(parent);
                await HomeRowWindowNativeFixture.RunAsync(parent);
                await HomeCurrentNativeFixture.RunAsync(parent);
                await HomeDismissalNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "home-continue-duplicate")
            {
                await Oct24HomeNativeFixture.RunAsync(parent, continueWatching: true);
                await HomeReconcileNativeFixture.ContinueWatchingDuplicateAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "home-reconcile-data")
            {
                await HomeReconcileNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "home-reconcile")
            {
                // This opt-in group runs the strict checks: activate the
                // off-screen window so the focus-restore check can take
                // keyboard focus, and require the mid-layout rejection.
                _window.AppWindow.Move(new Windows.Graphics.PointInt32(-20000, -20000));
                _window.AppWindow.Show(true);
                _window.Activate();
                await Task.Delay(100);
                await HomeReconcileNativeFixture.RunAsync(parent, strict: true);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "home-row-window")
            {
                await HomeRowWindowNativeFixture.RunAsync(parent);
                await HomeCurrentNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "home-leave-return")
            {
                await HomeLeaveReturnNativeFixture.RunAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "episode-rail")
            {
                await EpisodeQuickPlayNativeFixture.VerifyRailNavigationAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "series-screen")
            {
                await SeriesScreenNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") is "detail-first-navigation" or "series-loading")
            {
                await DetailFirstNavigationNativeFixture.RunAsync(parent,
                    seriesLoading: Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "series-loading");
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "detail-presentation")
            {
                await DetailPresentationNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "episode-quickplay-review")
            {
                await EpisodeQuickPlayNativeFixture.VerifyReviewAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "episode-quickplay-owner")
            {
                await EpisodeQuickPlayNativeFixture.VerifyQueuedOwnerAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "episode-quickplay")
            {
                await EpisodeQuickPlayNativeFixture.RunAsync(parent);
                await EpisodeQuickPlayNativeFixture.VerifyQueuedOwnerAsync();
                await WatchPartyNativeFixture.RunAsync();
                await EpisodeQuickPlayNativeFixture.VerifyReviewAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "match-split-online")
            {
                await MatchSplitScopeNativeFixture.RunAsync(parent, onlineOnly: true);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "match-split-spec")
            {
                await MatchSplitScopeNativeFixture.RunAsync(parent, specOnly: true);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "match-split-review")
            {
                await MatchSplitScopeNativeFixture.RunAsync(parent, reviewOnly: true);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "marker-cache")
            {
                await MediaToolsDialogsNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "match-split-scope")
            {
                await MatchSplitScopeNativeFixture.RunAsync(parent);
                await MatchSplitScopeNativeFixture.RunAsync(parent, reviewOnly: true);
                await MatchSplitScopeNativeFixture.RunAsync(parent, specOnly: true);
                await MatchSplitScopeNativeFixture.RunAsync(parent, onlineOnly: true);
                await MediaToolsDialogsNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "app-device-return")
            {
                await AppDeviceReturnNativeFixture.RunAsync(parent);
                await AccountLatestNativeFixture.RunAsync(parent, deviceReturn: true);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "password-sessions")
            {
                await PasswordSessionsNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "history-import-emby-url")
            {
                await HistoryImportEmbyUrlNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "live-tv-settings")
            {
                await LiveTvSettingsNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "settings-errors")
            {
                await SettingsErrorsNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "history-import-auth")
            {
                await HistoryImportAuthNativeFixture.RunAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "dolby-vision-oct24")
            {
                await DolbyVisionOct24NativeFixture.RunAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "settings-visual-oct24")
            {
                await SettingsVisualOct24NativeFixture.RunAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "household-contracts")
            {
                await HouseholdContractsNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "profiles-metadata")
            {
                await ProfilesMetadataNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") is "title-allowances" or "title-allowances-header")
            {
                await TitleAllowancesNativeFixture.RunAsync(parent);
                if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "title-allowances")
                {
                    await ProfilesMetadataNativeFixture.RunAsync(parent);
                    await MediaMoreActionsNativeFixture.RunAsync(parent);
                }
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "current-caption-metadata")
            {
                await CurrentCaptionMetadataNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "request-discover-current")
            {
                await RequestDiscoverCurrentNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "requests-for-you-stall")
            {
                await RequestsForYouStallNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "for-you-refresh")
            {
                await RequestsForYouStallNativeFixture.RunAsync(parent, verifyRefresh: true);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "comic-svg-security")
            {
                await SvgComicSecurityNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed.");
                Application.Current.Exit();
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "security-origins")
            {
                await ServerOriginSecurityNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "reader-interop")
            {
                await ReaderInteropFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "book-detail-parity")
            {
                await BookDetailParityNativeFixture.RunAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "audiobook-detail-interactions")
            {
                await AudiobookDetailInteractionsNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "plugin-cutover")
            {
                await PluginCutoverNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "trailer-playback")
            {
                await TrailerPlaybackNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "detail-leave-return")
            {
                await DetailLeaveReturnNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-plugin-apps")
            {
                await AdminPluginAppsNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "playback-startup-failure")
            {
                await PlaybackStartupFailureNativeFixture.RunAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "playback-startup-abandoned")
            {
                await PlaybackStartupFailureNativeFixture.RunAsync("abandoned");
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "playback-start-outage")
            {
                await PlaybackStartupFailureNativeFixture.RunAsync("outage");
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "playback-startup-timeout")
            {
                await PlaybackStartupFailureNativeFixture.RunAsync("timeout");
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "paused-playback-timeout")
            {
                await PausedPlaybackTimeoutNativeFixture.RunAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") is "live-page" or "live-guide" or "live-guide-mouse" or "scroll-smoothness-guide" or "sidebar-publication" or "sidebar-detached-publication" or "sidebar-removed-rows" or "sidebar-shortcut-pins" ||
                Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY")?.StartsWith("sidebar-review-", StringComparison.Ordinal) == true)
            {
                await ProfileMenuNavigationNativeFixture.RunAsync();
                Program.Log("PASS: native regression run completed.");
                Exit();
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "audiobook-mini-sidebar")
            {
                await ProfileMenuNavigationNativeFixture.RunAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") is "profile-menu-navigation" or "profile-history" or "grid-columns" or "impersonation-shell")
            {
                await ProfileMenuNavigationNativeFixture.RunAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "app-updates")
            {
                Environment.SetEnvironmentVariable("SILO_NATIVE_TEST_UPDATES", "1");
                await ProfileMenuNavigationNativeFixture.RunAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "wrapped")
            {
                await WrappedNativeFixture.RunAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "wrapped-shell")
            {
                await ProfileMenuNavigationNativeFixture.RunAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "wrapped")
            {
                await WrappedNativeFixture.RunAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "wrapped-shell")
            {
                await ProfileMenuNavigationNativeFixture.RunAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "catch-me-up")
            {
                await CatchMeUpNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "detail-action-hover")
            {
                await DetailActionHoverNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "control-socket-reuse")
            {
                ActualTransportReloadNativeFixture.VerifyControlSocketReuse();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "oct24-connection-transport")
            {
                await ConnectionTransportOct24NativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "connection-test-oct24")
            {
                await ConnectionSpeedTestOct24NativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "oct24-connection")
            {
                await ConnectionQualityOct24NativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "oct24-track-choices")
            {
                await Oct24TrackChoicesNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "marker-details")
            {
                await MarkerDetailsNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "marker-review")
            {
                await MarkerDetailsNativeFixture.RunReviewAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "subtitle-bidi-probe")
            {
                await SubtitleFontsNativeFixture.ObservePlainTextDirectionAsync(_window);
                await SubtitleFontsNativeFixture.ObserveAuthoredSidecarAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "subtitle-compatibility")
            {
                await SubtitleIdentityNativeFixture.RunAsync(_window, parent);
                await SubtitleIdentityNativeFixture.RunAsync(_window, parent, unresolvedOnly: true);
                await SubtitleIdentityNativeFixture.RunAsync(_window, parent, regionalOnly: true);
                await Oct24SubtitleAdoptionNativeFixture.RunAsync(parent);
                await BurnedInSubtitleSwitchNativeFixture.RunAsync(parent);
                await WatchPartyNativeFixture.RunAsync();
                await WatchPartyTimingNativeFixture.RunAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "subtitle-regional")
            {
                await SubtitleIdentityNativeFixture.RunAsync(_window, parent, regionalOnly: true);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "subtitle-unresolved")
            {
                await SubtitleIdentityNativeFixture.RunAsync(_window, parent, unresolvedOnly: true);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") is "expired-session-resume" or "profile-switch-playback")
            {
                await ExpiredSessionResumeNativeFixture.RunAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "subtitle-identity")
            {
                await SubtitleIdentityNativeFixture.RunAsync(_window, parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "playback-subtitle-job-cancellation")
            {
                await SubtitleIdentityNativeFixture.RunAsync(_window, parent, presentationCase: "presentation-ai-cancelled");
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "subtitle-cue-authority")
            {
                await SubtitleCueAuthorityNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "subtitle-fonts")
            {
                await SubtitleFontsNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "burned-in-subtitle-switch")
            {
                await BurnedInSubtitleSwitchNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "oct24-subtitle-adoption")
            {
                await Oct24SubtitleAdoptionNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "subtitle-reconciliation")
            {
                await SubtitleSidecarOwnershipNativeFixture.RunReconciliationAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "subtitle-burn-readiness")
            {
                await SubtitleSidecarOwnershipNativeFixture.RunBurnReadinessAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "subtitle-accepted-reload")
            {
                await SubtitleSidecarOwnershipNativeFixture.RunAcceptedReloadAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "subtitle-bitmap-ownership")
            {
                await SubtitleSidecarOwnershipNativeFixture.RunBitmapOwnershipAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "subtitle-ai-refresh-ownership")
            {
                await SubtitleSidecarOwnershipNativeFixture.RunAiRefreshOwnershipAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "subtitle-sidecar-busy")
            {
                await SubtitleSidecarOwnershipNativeFixture.RunBusyAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "subtitle-sidecar-ownership")
            {
                await SubtitleSidecarOwnershipNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "relay-load-ownership")
            {
                await RelayLoadOwnershipNativeFixture.RunAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "oct24-shell")
            {
                await Oct24ShellNativeFixture.RunAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "oct24-ui")
            {
                await Oct24UiControlsNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "hero-rail-count")
            {
                await HomeBadgesHeroHeadingNativeFixture.RunHeroRailCountAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "oct24-hero")
            {
                await HeroContentSizingNativeFixture.RunAsync(_window);
                await Oct24UiNativeFixture.RunHeroAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "oct24-home")
            {
                await Oct24HomeNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "issue8-profile-shell")
            {
                await ProtectedProfileShellNativeFixture.RunAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "issue8-profile-pin")
            {
                await ProtectedProfileIssue8NativeFixture.RunAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "oct20-calendar-date")
            {
                await CalendarDateOct20NativeFixture.RunAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "viewer-localization")
            {
                await ViewerLocalizationNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "activate-device")
            {
                await ActivateDeviceNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "taste-picker")
            {
                await TastePickerNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "invite-link-entry")
            {
                await InviteLinkEntryNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "tour-subtitles")
            {
                await TourSubtitleNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "shell-localization")
            {
                await ShellLocalizationNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "collections-localization")
            {
                await CollectionsLocalizationNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "media-tools-dialogs")
            {
                await MediaToolsDialogsNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "episode-order-dialog")
            {
                await EpisodeOrderDialogNativeFixture.RunAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "episode-order-preview")
            {
                await EpisodeOrderDialogNativeFixture.RunAsync(preview: true);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "season-arranger")
            {
                await EpisodeOrderDialogNativeFixture.RunAsync(arranger: true);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "conditional-editors")
            {
                await ConditionalEditorsNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "media-localization")
            {
                await MediaLocalizationNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "media-catalog-localization")
            {
                await MediaLocalizationNativeFixture.RunCatalogAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "localized-properties")
            {
                await LocalizedPropertiesNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "collection-membership")
            {
                await SettingsLocalizationNativeFixture.RunAsync(parent, membershipOnly: true);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "settings-localization")
            {
                await SettingsLocalizationNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "reader-party-language")
            {
                await ReaderPartyLanguageNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "app-language-catch-up")
            {
                await EpisodeQuickPlayNativeFixture.VerifyAppLanguageCatchUpAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") is "app-language" or "app-language-review")
            {
                await AppLanguageNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "calendar-culture")
            {
                await CalendarCultureNativeFixture.RunAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "buffering-gate")
            {
                await BufferingGateNativeFixture.RunAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "collection-thumbnails")
            {
                await CollectionThumbnailNativeFixture.RunAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "save-picker")
            {
                await SavePickerNativeFixture.RunAsync(parent, _window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "queued-player-log")
            {
                await QueuedPlayerLogNativeFixture.RunAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "watch-party-upgrades")
            {
                await WatchPartyShelvesNativeFixture.RunAsync(parent, upgrades: true);
                await WatchPartyUpgradesSocketFixture.RunAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "watch-party-source-fallback")
            {
                await WatchPartySourceFallbackNativeFixture.RunAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "leave-party-confirm")
            {
                await LeavePartyConfirmNativeFixture.RunAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "room-navigation-ownership")
            {
                await RoomNavigationOwnershipNativeFixture.RunAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "profile-avatar")
            {
                await ProfileAvatarNativeFixture.RunAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "queued-player-log-periodic")
            {
                await QueuedPlayerLogNativeFixture.RunPeriodicAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "oct20-detail-cards")
            {
                await Oct20DetailCardsNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "oct20-playback")
            {
                await Oct20PlaybackNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "home-on-now")
            {
                await HomeOnNowNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "home-on-now-editor")
            {
                await HomeOnNowNativeFixture.RunEditorAsync(parent, _window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "home-rows-collections")
            {
                await HomeRowsCollectionsNativeFixture.RunAsync(parent, _window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "oct20-home-rows")
            {
                await October20HomeRowsNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "realtime-series-state")
            {
                await RealtimeSeriesStateNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "oct20-watched")
            {
                await WatchedStateOct20NativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "oct20-defaults")
            {
                await InheritedDefaultsOct20NativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "poster-captions")
            {
                await PosterCaptionNativeFixture.RunAsync(parent, _window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "oct18-ui")
            {
                await UpstreamOct18UiNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "oct18-quality")
            {
                await UpstreamOct18QualityNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "subtitle-preferences")
            {
                await SubtitlePreferencesNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed.");
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "new-episodes-first")
            {
                await NewEpisodesFirstNativeFixture.RunAsync(parent, _window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "picker-management")
            {
                await PickerManagementNativeFixture.RunAsync(parent, _window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "notifications-parity")
            {
                await NotificationsParityNativeFixture.RunAsync(parent, _window);
                // Issue notices (official #5579): their own file, so the inbox layout checks above stay as they are.
                await NotificationIssueNoticesNativeFixture.RunAsync(parent, _window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "issues-list")
            {
                // The page on a detached frame, then the sidebar entry in a real shell (one shell per process).
                await IssuesListNativeFixture.RunAsync(parent, _window);
                await ProfileMenuNavigationNativeFixture.RunAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "issue-detail")
            {
                await IssueDetailNativeFixture.RunAsync(parent, _window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "report-issue-dialog")
            {
                await ReportIssueDialogNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "notification-series")
            {
                await NotificationSeriesNativeFixture.RunAsync(parent, _window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "not-interested")
            {
                await NotInterestedNativeFixture.RunAsync(parent, _window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "room-timing")
            {
                await WatchPartyNativeFixture.RunAsync();
                await WatchPartyTimingNativeFixture.RunAsync();
                Program.Log("PASS: native regression run completed.");
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "shared-appearance")
            {
                await SharedAppearanceNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed.");
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") is "upstream-shell" or "notification-read-all")
            {
                await UpstreamShellNativeFixture.RunAsync();
                Program.Log("PASS: native regression run completed.");
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "retained-library")
            {
                await RetainedLibraryNativeFixture.RunAsync(parent, _window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "retained-library-review")
            {
                await RetainedLibraryNativeFixture.RunAsync(parent, _window, reviewOnly: true);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "retained-library-recovery")
            {
                await RetainedLibraryNativeFixture.RunAsync(parent, _window, recoveryOnly: true);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-playback-audit")
            {
                await AdminPlaybackAuditNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-new-profile-subtitles")
            {
                await AdminPlaybackAdministrationNativeFixture.RunAsync(_window, subtitleDefaultsOnly: true);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-playback-administration")
            {
                await AdminPlaybackAdministrationNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-libraries")
            {
                await AdminLibrariesNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-tv-channel-page")
            {
                await AdminTvChannelPageNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-autoscan-activity")
            {
                await AdminAutoscanActivityNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-collections")
            {
                await AdminCollectionsNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-tv-channels")
            {
                await AdminTvChannelsNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-autoscan-sources")
            {
                await AdminAutoscanSourcesNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-tv-schedule")
            {
                await AdminTvScheduleNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-field-theme")
            {
                await AdminUserResourcesNativeFixture.RunAsync(_window, fieldsOnly: true);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-history-import")
            {
                await AdminUserResourcesNativeFixture.RunAsync(_window, historyOnly: true);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-user-resources")
            {
                await AdminUserResourcesNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-home-sections")
            {
                await AdminHomeSectionsNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "api-keys")
            {
                await ApiKeysNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-tv-collections")
            {
                await AdminTvCollectionsNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-requests-management")
            {
                await AdminRequestsManagementNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-requests-corrections")
            {
                await AdminRequestsManagementNativeFixture.RunCorrectionsAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "settings-search-clear")
            {
                await SearchClearNativeFixture.RunAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-tv-genre")
            {
                await AdminTvGenreNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-plugins")
            {
                await AdminPluginsNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-subtitles")
            {
                await AdminSubtitlesNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-prepared-files")
            {
                await AdminPreparedFilesNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }

            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-tv-source-channels")
            {
                await AdminTvSourceChannelsNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-manage-foundation")
            {
                await AdminManageFoundationNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-tv-access")
            {
                await AdminTvAccessNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-tv-sources")
            {
                await AdminTvSourcesNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-users")
            {
                await AdminUsersNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-user-subtitle-preferences")
            {
                await AdminUsersNativeFixture.RunAsync(_window, subtitlePreferencesOnly: true);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-configure-general")
            {
                await AdminGeneralSettingsNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-live-settings")
            {
                await AdminLiveTvSettingsNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-issues")
            {
                await AdminIssuesNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-configure-issues")
            {
                await AdminIssueSettingsNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-configure-appearance")
            {
                await AdminAppearanceSettingsNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-configure-email")
            {
                await AdminEmailSettingsNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-signin-security")
            {
                await AdminSignInSecurityNativeFixture.RunAsync(_window);
                await AdminSignInProvisioningNativeFixture.RunAsync(_window);
                await AdminSignInGroupMappingNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-autoscan-settings")
            {
                await AdminAutoscanSettingsNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "notification-toast")
            {
                await NotificationToastNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-configure-notifications")
            {
                await AdminNotificationSettingsNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-configure-security")
            {
                await AdminSecuritySettingsNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-configure-search")
            {
                await AdminSearchSettingsNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-configure-network-access")
            {
                await AdminNetworkAccessNativeFixture.RunAsync(_window);
                await AdminDirectConnectionsNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-configure-integrations")
            {
                await AdminIntegrationsNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-configure-providers")
            {
                await AdminProvidersNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-manage-download-settings")
            {
                await AdminDownloadSettingsNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-manage-library-settings")
            {
                await AdminLibrarySettingsNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-configure-maintenance")
            {
                await AdminMaintenanceNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-configure-storage")
            {
                await AdminStorageSettingsNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-configure-scheduled-tasks")
            {
                await AdminScheduledTasksNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-configure-backups")
            {
                await AdminBackupsNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }

            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") is "scroll-smoothness" or "scroll-smoothness-plain" or "scroll-smoothness-home" or "scroll-smoothness-home-custom-badges" or "scroll-smoothness-dashboard")
            {
                var scrollSelector = Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY")!;
                await ScrollSmoothnessNativeFixture.RunAsync(_window, scrollSelector == "scroll-smoothness" ? "all" : scrollSelector["scroll-smoothness-".Length..]);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-live-monitoring")
            {
                await AdminLiveMonitoringNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") is "admin-dashboard" or "admin-dashboard-health-strip" or "admin-text-size-cost")
            {
                await AdminDashboardNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "scaled-display-layout")
            {
                await ScaledDisplayLayoutNativeFixture.RunAsync(parent, _window!);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-text-size-navigation")
            {
                await AdminHeaderClearanceNativeFixture.RunAsync(_window, textSizeNavigation: true);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-header-clearance")
            {
                await AdminHeaderClearanceNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-monitor-logs")
            {
                await AdminMonitorLogsNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "server-wrapped")
            {
                Environment.SetEnvironmentVariable("SILO_NATIVE_ADMIN_CASE", "insights-wrapped");
                await AdminMonitorShellNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-insights-problems")
            {
                Environment.SetEnvironmentVariable("SILO_NATIVE_ADMIN_CASE", "insights-problems");
                await AdminMonitorShellNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-insights-live")
            {
                Environment.SetEnvironmentVariable("SILO_NATIVE_ADMIN_CASE", "insights-live");
                await AdminMonitorShellNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-insights-ai")
            {
                Environment.SetEnvironmentVariable("SILO_NATIVE_ADMIN_CASE", "insights-ai");
                await AdminMonitorShellNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-insights-downloads")
            {
                Environment.SetEnvironmentVariable("SILO_NATIVE_ADMIN_CASE", "insights-downloads");
                await AdminMonitorShellNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-subtitle-jobs")
            {
                Environment.SetEnvironmentVariable("SILO_NATIVE_ADMIN_CASE", "subtitle-jobs");
                await AdminMonitorShellNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") is "admin-monitor" or "admin-monitor-activity-correction")
            {
                if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-monitor-activity-correction")
                    Environment.SetEnvironmentVariable("SILO_NATIVE_ADMIN_CASE", "activity-correction");
                await AdminMonitorShellNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "library-letters")
            {
                await LibraryLettersNativeFixture.RunAsync(parent, _window);
                Program.Log("PASS: native regression run completed.");
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "library-letter-feedback")
            {
                await LibraryLettersNativeFixture.RunAsync(parent, _window, verifyImmediateFeedback: true);
                Program.Log("PASS: native regression run completed.");
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "library-scan-refresh")
            {
                await LibraryLettersNativeFixture.RunAsync(parent, _window, verifyScanRefresh: true);
                Program.Log("PASS: native regression run completed.");
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "library-letter-ownership")
            {
                await LibraryLettersNativeFixture.RunAsync(parent, _window, verifyOwnership: true);
                Program.Log("PASS: native regression run completed.");
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "library-letter-dispatch")
            {
                await LibraryLettersNativeFixture.RunAsync(parent, _window, verifySecondBoundary: true);
                Program.Log("PASS: native regression run completed.");
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "library-letter-recovery")
            {
                await LibraryLettersNativeFixture.RunAsync(parent, _window, verifyCursorRecovery: true);
                Program.Log("PASS: native regression run completed.");
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "library-cursor")
            {
                await LibraryCursorNativeFixture.RunAsync(parent, _window);
                parent.Children.Clear(); await Task.Delay(100);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "library-filter-clear")
            {
                await LibraryFilterClearNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "library-studio-link")
            {
                await LibraryFilterClearNativeFixture.RunAsync(parent, studioLinkOnly: true);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "library-reconnect")
            {
                await LibraryReconnectNativeFixture.RunAsync(parent, _window);
                parent.Children.Clear(); await Task.Delay(100);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "taskbar-identity")
            {
                await TaskbarIdentityNativeFixture.RunAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "server-favicon")
            {
                await TaskbarIdentityNativeFixture.RunAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "subtitle-selection")
            {
                await SettingsVisualRegressionFixture.RunSubtitleSelectionAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "settings-visual-regressions")
            {
                await SettingsVisualRegressionFixture.RunAsync(parent, _window);
                parent.Children.Clear();
                await Task.Delay(100);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "toast-diagnostics")
            {
                await ToastDiagnosticsNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "playback-toasts")
            {
                await PlaybackToastNativeFixture.RunAsync(_window, parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "home-dismissal")
            {
                await HomeDismissalNativeFixture.RunAsync(parent);
                parent.Children.Clear();
                await Task.Delay(100);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "viewer-actions")
            {
                await ViewerActionsNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "overlay-pill")
            {
                await OverlayPillNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "books-library-groups")
            {
                await BooksLibraryNativeFixture.RunPageBehaviorAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "books-library")
            {
                await BooksLibraryNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "card-badge-fit")
            {
                await CardBadgeFitNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "custom-card-overlays")
            {
                await CustomCardOverlaysNativeFixture.RunAsync(parent, _window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "overlay-revisions")
            {
                await CardOverlayRevisionNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-custom-overlays")
            {
                await AdminCustomOverlaysNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-appearance-overlays")
            {
                await AdminAppearanceOverlayNativeFixture.RunAsync(_window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "advanced-overlays")
            {
                await AdvancedOverlayNativeFixture.RunAsync(parent, _window);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ACCESS_NAVIGATION") == "1" || Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "access-navigation")
            {
                await AccessNavigationNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "personal-lists")
            {
                await PersonalListsNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "request-authority-review")
            {
                _window.AppWindow.Move(new Windows.Graphics.PointInt32(-20000, -20000));
                _window.AppWindow.Show(false);
                var reviewCase = Environment.GetEnvironmentVariable("SILO_NATIVE_REQUEST_REVIEW_CASE");
                if (reviewCase == "season-reconnect") await RequestInteractionNativeFixture.RunAsync(parent);
                else if (reviewCase is "disabled-title" or "denied-follow" or "retained-bookmark") await ProfileRequestsNativeFixture.RunAsync(parent);
                else if (reviewCase == "remote-profile-access") await RequestProfileAccessNativeFixture.RunAsync();
                else await RequestViewerNativeFixture.RunAsync(parent);
                Program.Log("PASS: native request authority review case completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "request-permissions-review")
            {
                _window.AppWindow.Move(new Windows.Graphics.PointInt32(-20000, -20000));
                _window.AppWindow.Show(false);
                await ProfileRequestsNativeFixture.RunAsync(parent);
                await RequestDiscoverCurrentNativeFixture.RunAsync(parent);
                await RequestViewerNativeFixture.RunAsync(parent);
                await RequestsLifecycleNativeFixture.RunAsync(parent);
                await RequestInteractionNativeFixture.RunAsync(parent);
                await RequestRemovalNativeFixture.RunAsync(parent);
                await RequestDetailParityNativeFixture.RunAsync(parent);
                await RequestDetailPollingNativeFixture.RunAsync(parent);
                await RequestDetailActionsNativeFixture.RunAsync(parent);
                Program.Log("PASS: native request permission review completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "profile-requests")
            {
                _window.AppWindow.Move(new Windows.Graphics.PointInt32(-20000, -20000));
                _window.AppWindow.Show(false);
                await ProfileRequestsNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "request-removal")
            {
                _window.AppWindow.Move(new Windows.Graphics.PointInt32(-20000, -20000));
                _window.AppWindow.Show(false);
                await RequestRemovalNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed.");
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "request-interactions")
            {
                _window.AppWindow.Move(new Windows.Graphics.PointInt32(-20000, -20000));
                _window.AppWindow.Show(false);
                await RequestsLifecycleNativeFixture.RunAsync(parent);
                await RequestInteractionNativeFixture.RunAsync(parent);
                await RequestRemovalNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed.");
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "ui-stall-log")
            {
                await UiStallNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed.");
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "ui-stall-pointer-physical")
            {
                await UiStallNativeFixture.VerifyPhysicalPointerBackAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "person-missing-titles")
            {
                await PersonMissingTitlesNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed.");
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "kept-detail-pages")
            {
                await KeptDetailPagesNativeFixture.RunAsync();
                Program.Log("PASS: native regression run completed.");
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "collections-presentation")
            {
                await CollectionsPresentationNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed.");
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "download-limit")
            {
                await DownloadLimitNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed.");
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "downloads-page")
            {
                await DownloadsPageNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed.");
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "batch-downloads")
            {
                await BatchDownloadsNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed.");
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "browse-parity")
            {
                await BrowseParityNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed.");
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "browse-acceptance")
            {
                if (Environment.GetEnvironmentVariable("SILO_NATIVE_HOME_CURRENT") == "1")
                {
                    await HomeCurrentNativeFixture.RunAsync(parent);
                    Program.Log("PASS: native regression run completed.");
                    return;
                }
                if (Environment.GetEnvironmentVariable("SILO_NATIVE_BROWSE_WIZARD_PRESENTATION") == "1")
                {
                    await BrowseWizardPresentationNativeFixture.RunAsync(parent);
                    Program.Log("PASS: native regression run completed.");
                    return;
                }
                if (Environment.GetEnvironmentVariable("SILO_NATIVE_BROWSE_LIBRARY_STATE") == "1")
                {
                    await BrowseLibraryStateNativeFixture.RunAsync(parent);
                    Program.Log("PASS: native regression run completed.");
                    return;
                }
                if (Environment.GetEnvironmentVariable("SILO_NATIVE_LIBRARY_FILTER_CLEAR") == "1")
                {
                    await LibraryFilterClearNativeFixture.RunAsync(parent);
                    Program.Log("PASS: native regression run completed.");
                    return;
                }
                if (Environment.GetEnvironmentVariable("SILO_NATIVE_BROWSE_CALLER_GRIDS") == "1")
                {
                    await BrowseCallerGridsNativeFixture.RunAsync(parent);
                    Program.Log("PASS: native regression run completed.");
                    return;
                }
                if (Environment.GetEnvironmentVariable("SILO_NATIVE_COLLECTIONS_ACCEPTANCE") == "1")
                {
                    await CollectionsAcceptanceNativeFixture.RunAsync(parent);
                    Program.Log("PASS: native regression run completed.");
                    return;
                }
                await BrowseAcceptanceNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed.");
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "account-latest")
            {
                if (Environment.GetEnvironmentVariable("SILO_ACCOUNT_LATEST_CASE") == "device-binding")
                {
                    await DeviceBindingNativeFixture.RunAsync(parent);
                    Program.Log("PASS: native regression run completed.");
                    return;
                }
                if (Environment.GetEnvironmentVariable("SILO_ACCOUNT_LATEST_CASE") == "network-login")
                {
                    await NetworkAuthNativeFixture.RunAsync(parent);
                    Program.Log("PASS: native regression run completed.");
                    return;
                }
                await AccountLatestNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed.");
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "request-detail-parity")
            {
                await RequestDetailParityNativeFixture.RunAsync(parent);
                await RequestDetailPollingNativeFixture.RunAsync(parent);
                await RequestDetailActionsNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed.");
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "shared-destructive-theme")
            {
                await SharedDestructiveThemeNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed.");
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "official-small-changes-2")
            {
                await OfficialSmallChanges2NativeFixture.RunAsync(Environment.GetEnvironmentVariable("SILO_NATIVE_SMALL2_PART") ?? "");
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "shared-controls")
            {
                if (Environment.GetEnvironmentVariable("SILO_NATIVE_SHARED_CURRENT") == "1") await SharedCurrentNativeFixture.RunAsync(parent);
                else await SharedControlsNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed.");
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "conditional-dialogs")
            {
                await ConditionalDialogsNativeFixture.RunAsync(parent);
                await ConditionalInspectionNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed.");
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "metadata-workspace")
            {
                await ConditionalEditorsNativeFixture.RunMetadataWorkspaceAsync();
                Program.Log("PASS: native regression run completed.");
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "theme-music-cache")
            {
                await MediaParityNativeFixture.VerifyThemeReadCacheAsync();
                Program.Log("PASS: native regression run completed."); Exit(); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "media-parity")
            {
                await MediaParityNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed.");
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "account-parity")
            {
                await AccountParityNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed.");
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "home-layout-baseline")
            {
                // The Home layout import preview, run through the actual Settings page of the account-coverage host.
                Environment.SetEnvironmentVariable("SILO_ACCOUNT_COVERAGE_CASE", "advanced");
                Environment.SetEnvironmentVariable("SILO_ACCOUNT_ADVANCED_CASE", "home-layout-baseline");
                await AccountCoverageNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed.");
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "home-save")
            {
                // The Home row editor's save bodies (listed_ids, official #5826), through the actual Settings page of the account-coverage host.
                Environment.SetEnvironmentVariable("SILO_ACCOUNT_COVERAGE_CASE", "advanced");
                Environment.SetEnvironmentVariable("SILO_ACCOUNT_ADVANCED_CASE", "home-save");
                await AccountCoverageNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed.");
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "settings-webui-icons")
            {
                // The PIN key on Connect Apps and the audiobooks tour step, through the actual Settings page of the account-coverage host.
                Environment.SetEnvironmentVariable("SILO_ACCOUNT_COVERAGE_CASE", "webui-icons");
                await AccountCoverageNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed.");
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "account-taste-picker")
            {
                // The picker opened from Settings, through the actual Settings page of the account-coverage host.
                Environment.SetEnvironmentVariable("SILO_ACCOUNT_COVERAGE_CASE", "taste");
                await AccountCoverageNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed.");
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "account-coverage")
            {
                await AccountCoverageNativeFixture.RunAsync(parent);
                Program.Log("PASS: native regression run completed.");
                return;
            }
            // Only an empty selector means the whole default suite. An unknown one must not run it and report success.
            var unknownGroup = Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY");
            if (!string.IsNullOrEmpty(unknownGroup))
                throw new InvalidOperationException($"Unknown native test group: {unknownGroup}");
            await HomeRefreshPreservesCards(parent);
            Program.Log("PASS: Continue Watching refreshes preserve unchanged native cards.");
            await RenewedArtworkRetriesOnlyMissingImages(parent);
            Program.Log("PASS: renewed artwork retries failed images and preserves loaded images across Home card types.");
            await CalendarNavigatorRemainsVisible(parent);
            Program.Log("PASS: calendar week navigation remains visible while scrolling at narrow and desktop widths.");
            await AccountSettingsNativeFixture.RunAsync(parent);
            Program.Log("PASS: account password form and history import state/progress verified in actual SettingsPage controls.");
            // WebView2 needs a loaded native window. Show the isolated fixture
            // off-screen without activation so the user's app keeps focus.
            _window.AppWindow.Move(new Windows.Graphics.PointInt32(-20000, -20000));
            _window.AppWindow.Show(false);
            await Task.Delay(100);
            await ReaderInteropFixture.RunAsync(parent);
            _window.AppWindow.Show(false);
            Program.Log("PASS: local EPUB/PDF location interoperability verified in native WebView2.");
            // The window stays unactivated here, so focus restore and the
            // mid-layout rejection are checked when available and logged as
            // skipped otherwise; SILO_NATIVE_TEST_ONLY=home-reconcile is strict.
            await HomeReconcileNativeFixture.RunAsync(parent);
            await WatchPartyNativeFixture.RunAsync();
            Program.Log("PASS: published Watch Party coordinator and player transport integration.");
            await SharedAppearanceNativeFixture.RunAsync(parent);
            await SharedControlsNativeFixture.RunAsync(parent);
            Program.Log("PASS: shared appearance and accessibility verified in native resources and settings controls.");
            await RequestViewerNativeFixture.RunAsync(parent);
            await RequestsLifecycleNativeFixture.RunAsync(parent);
            await RequestInteractionNativeFixture.RunAsync(parent);
            await RequestRemovalNativeFixture.RunAsync(parent);
            await PersonalListsNativeFixture.RunAsync(parent);
            await DetailPresentationNativeFixture.RunAsync(parent);
            await MediaParityNativeFixture.RunAsync(parent);
            await ConditionalDialogsNativeFixture.RunAsync(parent);
            await ConditionalInspectionNativeFixture.RunAsync(parent);
            await BrowseParityNativeFixture.RunAsync(parent);
            await RequestDetailParityNativeFixture.RunAsync(parent);
            await AccountAccessNativeFixture.RunAsync(parent);
            await AccountParityNativeFixture.RunAsync(parent);
            await AccountCoverageNativeFixture.RunAsync(parent);
            await SubtitleDialogFixture.RunAsync(parent);
            Program.Log("PASS: native subtitle dialog preserves upload and gates online search for player/detail entry points.");
            await WatchedActionUpdatesAfterCompletionAndRevisit(parent);
            Program.Log("PASS: movie/episode completion updates the real watched button, including return navigation and manual state changes.");
            await EpisodeArtworkSurvivesSectionReattachment(parent, section);
            Program.Log("PASS: episode artwork survives reattachment and is released on real detach.");
            Program.Log("PASS: native regression run completed.");
        }
        catch (LivePageNativeFixture.GuideInputUnavailableException ex)
        {
            Program.Log("UNAVAILABLE: " + ex.Message);
            Environment.ExitCode = 2;
        }
        catch (Exception ex)
        {
            Program.Log("FAIL: " + ex);
            Environment.ExitCode = 1;
        }
        finally
        {
            _window?.Close();
            Exit();
        }
    }

    private static async Task CalendarNavigatorRemainsVisible(StackPanel parent)
    {
        foreach (var width in new[] { 600d, 1280d })
        {
            var page = new CalendarPage { Width = width, Height = 650 };
            parent.Children.Add(page);
            var rows = (StackPanel)page.FindName("DaysPanel");
            await Task.Delay(150);
            page.ViewModel.IsEmpty = true;
            foreach (var preset in new[] { "following", "trending", "everything" })
            {
                page.ViewModel.Filter = preset;
                await Task.Delay(50);
                foreach (var (name, value) in new[] { ("EmptyFollowingButton", "following"),
                    ("EmptyTrendingButton", "trending"), ("EmptyEverythingButton", "everything") })
                {
                    var button = (Button)page.FindName(name);
                    if (button.Visibility != (value == preset ? Visibility.Collapsed : Visibility.Visible))
                        throw new InvalidOperationException($"Calendar {preset} offers the wrong alternate preset {value}.");
                }
            }
            page.ViewModel.IsEmpty = false;
            rows.Children.Add(new Border { Height = 2400 });
            page.Measure(new Windows.Foundation.Size(width, 650));
            page.Arrange(new Windows.Foundation.Rect(0, 0, width, 650));
            page.UpdateLayout();
            await Task.Delay(150);
            var scroll = (ScrollViewer)page.FindName("ContentScrollViewer");
            var navigator = (Border)page.FindName("WeekNavigatorBorder");
            scroll.ChangeView(null, 700, null, true);
            await Task.Delay(150);
            page.UpdateLayout();
            var top = navigator.TransformToVisual(page).TransformPoint(new Windows.Foundation.Point()).Y;
            if (scroll.VerticalOffset < 600 || top < 0 || top > 20 || navigator.ActualHeight < 40)
                throw new InvalidOperationException($"Calendar at width {width}: offset={scroll.VerticalOffset}, extent={scroll.ExtentHeight}, viewport={scroll.ViewportHeight}, rows={rows.Children.Count}, navigator top={top}, height={navigator.ActualHeight}");
            scroll.ChangeView(null, 0, null, true);
            await Task.Delay(150);
            page.UpdateLayout();
            if (navigator.TransformToVisual(page).TransformPoint(new Windows.Foundation.Point()).Y < 50)
                throw new InvalidOperationException("Calendar navigator did not return below its heading");
            parent.Children.Remove(page);
        }
        Program.Log("PASS: native Calendar empty views offer only the other presets at narrow and wide sizes.");
    }

    private static async Task WatchedActionUpdatesAfterCompletionAndRevisit(StackPanel parent)
    {
        foreach (var type in new[] { "movie", "episode" })
        {
            var frame = new Frame { CacheSize = 2 };
            parent.Children.Add(frame);
            frame.Navigate(typeof(ItemDetailPage)); // No content parameter: no server loads.
            var detail = (ItemDetailPage)frame.Content;
            detail.NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Required;
            detail.ViewModel.Item = new MediaItemDetail { ContentId = "watched-fixture", Type = type };
            var label = (TextBlock)detail.FindName("WatchedText");
            detail.ViewModel.Receive(new PlaybackProgressUpdated("watched-fixture", 99, 100, true));
            await DrainDispatcherAsync();
            if (label.Text != "Mark Unwatched")
                throw new InvalidOperationException($"{type} completion label: {label.Text}");

            frame.Navigate(typeof(Page));
            frame.GoBack();
            detail = (ItemDetailPage)frame.Content;
            detail.ViewModel.Item = new MediaItemDetail { ContentId = "watched-fixture", Type = type };
            label = (TextBlock)detail.FindName("WatchedText");
            detail.ViewModel.Receive(new MediaSurfaceChanged(MediaSurfaceChangeKind.WatchedMarked, "watched-fixture"));
            await DrainDispatcherAsync();
            if (label.Text != "Mark Unwatched") throw new InvalidOperationException("Revisited page did not observe watched state");
            detail.ViewModel.Receive(new MediaSurfaceChanged(MediaSurfaceChangeKind.WatchedCleared, "watched-fixture"));
            await DrainDispatcherAsync();
            if (label.Text != "Mark Watched") throw new InvalidOperationException("Revisited page did not observe unwatched state");
            detail.ViewModel.Receive(new PlaybackProgressUpdated("watched-fixture", 99, 100, true));
            await DrainDispatcherAsync();
            if (label.Text != "Mark Unwatched") throw new InvalidOperationException("Revisited page did not observe completion");
            frame.Navigate(typeof(Page));
            parent.Children.Remove(frame);
        }
    }

    private static Task DrainDispatcherAsync()
    {
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        DispatcherQueue.GetForCurrentThread().TryEnqueue(() => drained.SetResult());
        return drained.Task;
    }

    private static async Task HomeRefreshPreservesCards(StackPanel parent)
    {
        var failures = new List<string>();
        foreach (var scenario in new[] { "omitted-source", "renewed-artwork", "progress" })
        {
            HomeSectionWithItems Response(int iteration) => new()
            {
                Id = "continue-watching", SectionType = "continue_watching", Title = "Continue Watching",
                LoadCompleted = true, TotalCount = 3, ItemLimit = 20,
                Items = new(Enumerable.Range(0, 3).Select(i => new MediaItem
                {
                    ContentId = "episode-" + i, Type = "episode", Title = "Episode " + i,
                    ItemSource = scenario == "omitted-source" ? null : "continue_watching",
                    BackdropUrl = scenario == "renewed-artwork" ? "https://fixture.invalid/still.png?signature=" + iteration : null,
                    DurationSeconds = 1800, PositionSeconds = scenario == "progress" && i == 0 ? 120 + iteration : 120,
                })),
            };
            var mounted = Response(0);
            var row = new SectionRow { Section = mounted, Width = 1200 };
            parent.Children.Add(row);
            row.Measure(new Windows.Foundation.Size(1200, 500));
            row.Arrange(new Windows.Foundation.Rect(0, 0, 1200, 500));
            row.UpdateLayout();
            await Task.Delay(250);
            var repeater = (ItemsRepeater)row.FindName("CardsRepeater");
            var original = Enumerable.Range(0, 3).Select(i => repeater.TryGetElement(i)).ToArray();
            if (original.Any(card => card == null)) throw new InvalidOperationException("Home fixture did not realize cards.");
            var prepared = 0;
            repeater.ElementPrepared += (_, _) => prepared++;
            for (var iteration = 1; iteration <= 3; iteration++)
            {
                HomeSectionReconciler.Apply(mounted, Response(iteration));
                await DrainDispatcherAsync();
                row.UpdateLayout();
                await Task.Delay(100);
            }
            Program.Log($"Home refresh {scenario}: {prepared} card preparations across 3 refreshes.");
            // Progress legitimately changes one card. Unchanged responses and
            // renewed signatures must leave the entire mounted row intact.
            if (prepared > (scenario == "progress" ? 3 : 0))
                failures.Add($"{scenario}: {prepared} card preparations");
            var firstStable = scenario == "progress" ? 1 : 0;
            for (var i = firstStable; i < 3; i++)
                if (!ReferenceEquals(original[i], repeater.TryGetElement(i)))
                    failures.Add($"{scenario}: unchanged card {i} was recreated");
            parent.Children.Remove(row);
            await DrainDispatcherAsync();
        }
        if (failures.Count > 0) throw new InvalidOperationException(string.Join("; ", failures));
    }

    private static async Task RenewedArtworkRetriesOnlyMissingImages(StackPanel parent)
    {
        foreach (var kind in new[] { "landscape", "poster", "audiobook" })
        {
            MediaItem Item(string signature) => new()
            {
                ContentId = "renewal-" + kind, Type = kind == "audiobook" ? "audiobook" : "movie",
                Title = "Renewal fixture", PosterUrl = "https://fixture.invalid/still.png?signature=" + signature,
            };
            var mounted = Item("expired");
            var items = new System.Collections.ObjectModel.ObservableCollection<MediaItem> { mounted };
            FrameworkElement card = kind switch
            {
                "landscape" => new LandscapeCard { MediaItem = mounted },
                "poster" => new PosterCard { MediaItem = mounted },
                _ => new AudiobookSquareCard { MediaItem = mounted },
            };
            parent.Children.Add(card);
            var imageName = kind == "landscape" ? "BackdropImage" : kind == "poster" ? "PosterImage" : "CoverImage";
            var image = (Image)card.FindName(imageName);
            await Task.Delay(700);
            if (image.Source != null) throw new InvalidOperationException(kind + ": expired fixture unexpectedly loaded");
            MediaItemCollectionReconciler.Apply(items, new[] { Item("fresh") });
            for (var wait = 0; wait < 30 && image.Source is not BitmapImage { PixelWidth: > 0 }; wait++)
                await Task.Delay(100);
            if (image.Source is not BitmapImage { PixelWidth: > 0 })
                throw new InvalidOperationException(kind + ": renewed URL did not retry failed artwork");
            await Task.Delay(300);
            var decoded = image.Source;
            MediaItemCollectionReconciler.Apply(items, new[] { Item("newer") });
            await Task.Delay(400);
            if (!ReferenceEquals(decoded, image.Source) || image.Opacity != 1)
                throw new InvalidOperationException(kind + ": renewal cleared or faded an already loaded image");
            parent.Children.Remove(card);
            await Task.Delay(100);
            var observers = (Delegate?)typeof(MediaItem).GetField("ArtworkUrlsChanged", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(mounted);
            if (observers?.GetInvocationList().Length > 0)
                throw new InvalidOperationException(kind + ": detached card retained artwork subscription");
            Program.Log($"Home artwork {kind}: failed load recovered; decoded image retained; subscription released.");
        }
    }

    private static async Task EpisodeArtworkSurvivesSectionReattachment(StackPanel parent, StackPanel section)
    {
        var staleUnloads = 0;
        var failures = new List<string>();
        var imageField = typeof(LandscapeCard).GetField(
            "BackdropImage", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
        var cards = new List<LandscapeCard>();
        var images = new List<Image>();

        for (var iteration = 0; iteration < 12; iteration++)
        {
            section.Children.Clear();
            cards.Clear();
            images.Clear();
            for (var i = 0; i < 22; i++)
            {
                var card = new LandscapeCard
                {
                    MediaItem = new MediaItem
                    {
                        ContentId = "episode-" + i,
                        Title = "Episode " + (i + 1),
                        EpisodeNumber = i + 1,
                        ItemSource = "episode_carousel",
                        Type = "episode",
                        BackdropUrl = "https://fixture.invalid/still.png",
                    },
                };
                card.SetCardWidth(240);
                card.Unloaded += (_, _) => { if (card.IsLoaded) staleUnloads++; };
                cards.Add(card);
                images.Add((Image)imageField.GetValue(card)!);
                section.Children.Add(card);
            }

            // The detail page reorders its sections during episode enrichment.
            // Exercise this before, during and after the delayed image load.
            await Task.Delay(iteration % 4 * 150);
            parent.Children.Remove(section);
            parent.Children.Add(section);
            await Task.Delay(1200);

            var visible = images.Count(image => image.Source is BitmapImage { PixelWidth: > 0 } && image.Opacity == 1);
            Program.Log($"episode transition {iteration + 1}: {visible}/22 artwork images visible; stale unloads={staleUnloads}");
            if (visible != 22 || cards.Any(card => !card.IsLoaded))
                failures.Add($"transition {iteration + 1}: {visible}/22 visible artwork images");
        }

        parent.Children.Remove(section);
        await Task.Delay(300);
        if (cards.Any(card => card.IsLoaded) || images.Any(image => image.Source != null))
            failures.Add("a genuinely detached card retained its artwork");
        if (staleUnloads == 0)
            failures.Add("the native runtime did not exercise a deferred stale Unloaded event");
        if (failures.Count > 0)
            throw new InvalidOperationException(string.Join("; ", failures));
    }

    private sealed class FixtureHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri?.GetLeftPart(UriPartial.Path) != "https://fixture.invalid/still.png")
                throw new InvalidOperationException("Unexpected fixture request.");
            if (request.RequestUri.Query.Contains("signature=expired", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden));
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Convert.FromBase64String(
                    "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jT1sAAAAASUVORK5CYII=")),
            });
        }
    }
}
