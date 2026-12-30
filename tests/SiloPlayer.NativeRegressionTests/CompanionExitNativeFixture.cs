using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using SiloPlayer;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.WatchCompanion;
using SiloPlayer.Helpers;
using SiloPlayer.Player;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;

internal static class CompanionExitNativeFixture
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static bool _mainClosed;
    private static bool _playerWindowsClosed;
    private static bool _rendererStillOwnedItsWindow;
    private static IDisposable? _nativeCall;
    private static TcpClient? _playlistRequest;
    private static Task? _playlistCommand;

    internal static bool Selected => Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") is
        "companion-exit" or "companion-update-exit" or "companion-update-exit-pending" or "player-windows-exit-pending";

    internal static async Task StartAsync()
    {
        Application.Current.Resources.MergedDictionaries.Add(new XamlControlsResources());
        Application.Current.Resources.MergedDictionaries.Add((ResourceDictionary)XamlReader.Load(
            File.ReadAllText(Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_THEME_PATH")!)));

        var api = new SiloApiClient(new HttpClient());
        var local = new SettingsService(Path.Combine(Program.ResultDirectory, "settings"));
        var settings = local.Load();
        settings.SiloCastEnabled = false;
        local.Save(settings);
        var services = new ServiceCollection()
            .AddSingleton(api).AddSingleton(local)
            .AddSingleton<CredentialStore>().AddSingleton<AuthApi>().AddSingleton<AuthService>()
            .AddSingleton<SettingsApi>().AddSingleton<CatalogApi>().AddSingleton<RequestsApi>()
            .AddSingleton<NotificationsApi>().AddSingleton<PlaybackApi>().AddSingleton<HistoryImportApi>().AddSingleton<WatchProvidersApi>()
            .AddSingleton<EventChannelClient>().AddSingleton<ThemeService>().AddSingleton<AccessibilityService>()
            .AddSingleton<NavigationService>().AddSingleton<MainViewModel>().AddSingleton<SettingsViewModel>()
            .AddSingleton<CardOverlayService>().AddSingleton<UICustomizationService>().AddSingleton<ToastService>()
            .AddSingleton<EpisodeSpoilerPreferences>().AddSingleton<PlayerService>()
            .AddSingleton<SiloPlayer.Services.SiloCast.SiloCastReceiverService>()
            .AddSingleton(new ImageService(Path.Combine(Program.ResultDirectory, "images")))
            .AddSingleton<ItemDetailPrefetchCache>();
        var scenario = Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY");
        var update = scenario is "companion-update-exit" or "companion-update-exit-pending";
        var extraWindows = scenario == "player-windows-exit-pending";
        if (update)
        {
            Environment.SetEnvironmentVariable("SILO_NATIVE_UPDATE_EXIT", "staged-drain-complete");
            AppUpdateNativeFixture.Configure(services);
        }
        var provider = services.BuildServiceProvider();
        typeof(App).GetField("_services", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, provider);
        var main = new MainWindow();
        typeof(App).GetProperty(nameof(App.MainWindowInstance))!.SetValue(null, main);
        var root = (FrameworkElement)main.Content;
        var nav = (NavigationView)root.FindName("NavView");
        nav.Loaded -= (RoutedEventHandler)typeof(MainWindow).GetMethod("NavView_Loaded", Private)!
            .CreateDelegate(typeof(RoutedEventHandler), main);
        var shellLoaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        root.Loaded += (_, _) => shellLoaded.TrySetResult();
        main.AppWindow.MoveAndResize(new(-20000, -20000, 1440, 900));
        main.AppWindow.Show(false);
        await shellLoaded.Task.WaitAsync(TimeSpan.FromSeconds(8));

        var player = provider.GetRequiredService<PlayerService>();
        Call(player, "EnsureMpvInitialized");
        var video = (MpvVideoWindow)typeof(PlayerService).GetField("_videoWindow", Private)!.GetValue(player)!;
        video.Show();
        Call(player, "FollowCompanionVideo", true);
        Call(player, "Companion");
        Call(player, "ShowCompanionCard", new CompanionPauseCard(new(60, "Previously on this episode"), null, null));
        var card = typeof(PlayerService).GetField("_companionCard", Private)!.GetValue(player)
            ?? throw new InvalidOperationException("The Watch Companion card was not created.");
        var surface = card.GetType().BaseType!;
        bool Shown() => (bool)surface.GetProperty("Shown", Private)!.GetValue(card)!;
        bool Closed() => (bool)surface.GetProperty("Closed", Private)!.GetValue(card)!;
        await WaitForSurfaceAsync(card);
        if (!Shown()) throw new InvalidOperationException("The Watch Companion card never showed.");
        Call(player, "ShowCompanionCard", (object?)null);

        object? panel = null;
        var dialogHost = IntPtr.Zero;
        if (extraWindows)
        {
            Call(player, "ShowCompanionPanel", new WatchCompanionView { Available = true, Open = true });
            panel = typeof(PlayerService).GetField("_companionPanel", Private)!.GetValue(player)
                ?? throw new InvalidOperationException("The Watch Companion panel was not created.");
            await WaitForSurfaceAsync(panel);
            if (!(bool)surface.GetProperty("Shown", Private)!.GetValue(panel)!)
                throw new InvalidOperationException("The Watch Companion panel never showed.");
            Call(player, "ShowCompanionPanel", WatchCompanionView.Hidden);
            dialogHost = await ShowDialogAsync(video);
            Program.Log("PASS: The player also retained a hidden Companion panel and a playback dialog host.");
        }

        video.Hide();
        if (Shown() || Closed() || player.State != PlayerState.Idle)
            throw new InvalidOperationException("Expected an idle player retaining a previously shown, hidden Watch Companion card.");
        Program.Log("PASS: The idle player retained a hidden Watch Companion card after it had been shown and laid out.");

        var verifyHandoff = update ? await AppUpdateNativeFixture.PrepareCompanionExitUpdateAsync(main, provider) : null;
        if (scenario == "companion-update-exit-pending")
            await StallNativeTransitionAsync(player.Mpv!);
        else if (extraWindows)
        {
            // Use the existing native-teardown fixture's lease to keep a real renderer
            // alive past the shutdown deadline. No change to the app's close path.
            _nativeCall = (IDisposable)typeof(MpvPlayer).GetMethod("EnterNative", Private)!.Invoke(player.Mpv, null)!;
        }
        main.Closed += (_, _) =>
        {
            verifyHandoff?.Invoke();
            _mainClosed = true;
            var panelClosed = panel is null || (bool)surface.GetProperty("Closed", Private)!.GetValue(panel)!;
            var dialogClosed = dialogHost == IntPtr.Zero || !IsWindow(dialogHost);
            _playerWindowsClosed = Closed() && panelClosed && dialogClosed;
            _rendererStillOwnedItsWindow = video.Hwnd != IntPtr.Zero && IsWindow(video.Hwnd);
            Program.Log($"PASS: MainWindow closed. Card closed={Closed()}, panel closed={panelClosed}, dialog closed={dialogClosed}, video HWND alive={_rendererStillOwnedItsWindow}.");
        };
        var watchdog = main.DispatcherQueue.CreateTimer();
        watchdog.Interval = TimeSpan.FromSeconds(15);
        watchdog.IsRepeating = false;
        watchdog.Tick += (_, _) =>
        {
            Program.Log($"FAIL: WinUI still dispatches after the close request. MainWindow closed={_mainClosed}, Watch Companion card closed={Closed()}, video retired={video.Hwnd == IntPtr.Zero}.");
            Environment.ExitCode = 1;
            Application.Current.Exit();
        };
        watchdog.Start();
        SendMessage(WinRT.Interop.WindowNative.GetWindowHandle(main), 0x10, IntPtr.Zero, IntPtr.Zero);
    }

    private static async Task StallNativeTransitionAsync(MpvPlayer mpv)
    {
        // Withhold the playlist response inside a synchronous mpv_command on
        // the same transition gate as Stop. A dispatcher-side Stop would hang.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var url = $"http://{listener.LocalEndpoint}/pending.m3u";
        var command = typeof(MpvPlayer).GetMethod("Command", Private)!;
        var transition = typeof(MpvPlayer).GetMethod("SubmitSubtitleFileTransition", Private)!;
        Action load = () => command.Invoke(mpv, [new[] { "loadlist", url }]);
        _playlistCommand = Task.Run(() => transition.Invoke(mpv, [load]));
        _playlistRequest = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    internal static void CheckLoopExited()
    {
        var commandReturned = _playlistCommand?.IsCompleted == true;
        _playlistRequest?.Dispose();
        _nativeCall?.Dispose();
        if (Environment.ExitCode != 0) return;
        if (commandReturned) throw new InvalidOperationException("WinUI did not exit while the native playlist command was stalled.");
        if (!_mainClosed) throw new InvalidOperationException("The WinUI loop exited without observing MainWindow.Closed.");
        if (!_playerWindowsClosed) throw new InvalidOperationException("MainWindow closed before the player windows were closed.");
        if ((_nativeCall is not null || _playlistCommand is not null) && !_rendererStillOwnedItsWindow)
            throw new InvalidOperationException("The shutdown destroyed the video HWND while a native caller still held a lease.");
        Program.Log("PASS: WinUI returned naturally from Application.Start.");
        Program.Log("PASS: native regression run completed.");
    }

    private static async Task WaitForSurfaceAsync(object surface)
    {
        var root = (FrameworkElement)surface.GetType().GetProperty("Root", Private)!.GetValue(surface)!;
        if (root.IsLoaded) return;
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        root.Loaded += (_, _) => loaded.TrySetResult();
        await loaded.Task.WaitAsync(TimeSpan.FromSeconds(8));
    }

    private static async Task<IntPtr> ShowDialogAsync(MpvVideoWindow video)
    {
        var opened = new TaskCompletionSource<IntPtr>(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Show(XamlRoot root, IntPtr hwnd)
        {
            var dialog = new ContentDialog { XamlRoot = root, Title = "Playback fixture", CloseButtonText = "Close" };
            dialog.Opened += (_, _) => opened.TrySetResult(hwnd);
            await dialog.ShowAsync();
        }
        var host = typeof(PlayerService).Assembly.GetType("SiloPlayer.Services.PlaybackDialogHost", throwOnError: true)!;
        var showing = (Task<bool>)host.GetMethod("ShowAsync")!.Invoke(null, [video.Hwnd, (Func<XamlRoot, IntPtr, Task>)Show, false, null])!;
        if (await Task.WhenAny(opened.Task, showing).WaitAsync(TimeSpan.FromSeconds(8)) == showing)
        {
            await showing;
            throw new InvalidOperationException("The playback dialog closed before it opened.");
        }
        return await opened.Task;
    }

    private static object? Call(PlayerService player, string method, params object?[] args) =>
        typeof(PlayerService).GetMethod(method, Private)!.Invoke(player, args);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hwnd);
}
