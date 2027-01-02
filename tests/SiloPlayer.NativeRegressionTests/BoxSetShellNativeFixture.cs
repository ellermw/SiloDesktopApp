using System.Net.WebSockets;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer;
using SiloPlayer.Controls;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.Views;

internal static partial class EpisodeQuickPlayNativeFixture
{
    internal static async Task VerifyBoxSetShellRefreshAsync(bool stress = false)
    {
        await using var scope = new LifecycleScope(); await scope.ShowAsync();
        var navigation = scope.Services.GetRequiredService<NavigationService>();
        var events = scope.Services.GetRequiredService<EventChannelClient>();
        // Keep shell decoration synthetic and avoid starting a real event socket/prewarm.
        SetField(events, "_reconnectSuppressed", true);
        SetField(scope.Window, "_playerPrewarmed", true);
        SetField(scope.Window, "_hydratedShellKey", typeof(MainWindow).GetMethod("GetAuthenticatedShellKey", Private)!.Invoke(scope.Window, null));
        var nav = (NavigationView)((FrameworkElement)scope.Window.Content).FindName("NavView");
        // Exercise the saved open browsing sidebar. Detail routes compact it
        // temporarily, so entering and leaving them tests real pane transitions.
        scope.Window.ShowMainNavigation();
        bool BrowsingSidebarOpen() => nav.IsLoaded && nav.IsPaneVisible && nav.IsPaneOpen &&
            nav.PaneDisplayMode == NavigationViewPaneDisplayMode.Left;
        await Until(BrowsingSidebarOpen);
        var invalidations = stress ? Enumerable.Repeat("catch-up", 60) : new[] { "access", "catch-up", "language" };
        var boundaries = stress ? new[] { "watch" } : new[] { "watch", "start" };
        foreach (var invalidation in invalidations)
        foreach (var boundary in boundaries)
        foreach (var initialState in invalidation == "language" ? new[] { PlayerState.Idle } : new[] { PlayerState.Idle, PlayerState.Minimized })
        {
            Program.Log($"TRACE: box-set shell {invalidation} during held {boundary} from {initialState} begins.");
            await scope.ResetAsync();
            scope.Player.SetState(initialState);
            Check(navigation.Navigate<BoxSetPage>(new BoxSetNavigationArgs("7", "73")), "Box-set shell route was rejected.");
            await Until(() => scope.Frame.Content is BoxSetPage { IsLoaded: true, ViewModel.Detail: not null, ViewModel.IsLoading: false });
            var page = (BoxSetPage)scope.Frame.Content;
            var play = Descendants<Button>(page).Single(x => x.Name == "BoxSetPlay");
            var members = Descendants<PosterCard>(page).ToArray();
            var lifetime = ((CancellationTokenSource)GetField(page.ViewModel, "_playLifetime")!).Token;
            var backCount = scope.Frame.BackStack.Count;
            var reads = scope.Wire.BoxSetReads;
            scope.Wire.AcceptStart = true;
            scope.Wire.HoldWatch = boundary == "watch" ? "boxset-film" : null;
            scope.Wire.HoldStart = boundary == "start";
            Invoke(play);
            try
            {
                await (boundary == "watch" ? scope.Wire.WatchStarted.Task : scope.Wire.BoundaryStarted.Task).WaitAsync(TimeSpan.FromSeconds(3));
                Check(scope.Player.State is PlayerState.Idle or PlayerState.Minimized, "Fixture missed the pre-Expanded refresh window.");
                Check(members[0].Focus(FocusState.Keyboard), "Member focus could not be established before shell refresh.");
                var scroll = Descendants<ScrollViewer>(page).First();
                // Keyboard focus scrolls a clipped card into view on a later layout
                // pass (the Minimized mini player shortens the viewport by 132 px).
                // Measure the refresh against the offset after that settles.
                double offset;
                do { offset = scroll.VerticalOffset; await Task.Delay(100); } while (offset != scroll.VerticalOffset);
                // Exercise the event publisher and MainWindow subscribers, not direct catalog invalidation.
                if (invalidation == "language")
                {
                    typeof(MainWindow).GetMethod("EnsureNotificationSubscription", Private)!
                        .Invoke(scope.Window, [GetField(scope.Window, "_hydratedShellKey")]);
                    var generation = scope.Client.LocalizedReads.Generation;
                    using var socket = new ClientWebSocket();
                    await (Task)typeof(EventChannelClient).GetMethod("DispatchFrame", Private)!.Invoke(events,
                        [socket, """{"type":"event","channel":"user_settings","event":"user_settings.changed","data":{"profile_id":"fixture","key":"catalog.metadata_language"}}""", CancellationToken.None])!;
                    Check(scope.Client.LocalizedReads.Generation == generation + 1, "Shell did not publish the realtime language invalidation.");
                    // The page's read can finish before the shell's 100 ms debounce.
                    // Keep playback held until that shell refresh has actually completed.
                    await Until(() => GetField(scope.Window, "_localizedRefreshCts") != null);
                    await Until(() => GetField(scope.Window, "_localizedRefreshCts") == null);
                    Check(!(bool)GetField(scope.Window, "_localizedRefreshPending")! && scope.Player.State == PlayerState.Idle,
                        "Localized shell refresh did not complete during the held Idle start.");
                }
                else
                {
                    var published = typeof(EventChannelClient).GetMethod("PublishAccessInvalidation", Private)!
                        .Invoke(events, [scope.Client.CaptureContext(), null, invalidation == "catch-up"]);
                    Check(published is true, "Synthetic access/catch-up event was not published.");
                }
                await Until(() => scope.Wire.BoxSetReads > reads && !page.ViewModel.IsLoading);
                var lost = new (bool Kept, string Name)[]
                {
                    (ReferenceEquals(scope.Frame.Content, page), "visit"), (scope.Frame.BackStack.Count == backCount, "back stack"),
                    (ReferenceEquals(play, Descendants<Button>(page).Single(x => x.Name == "BoxSetPlay")), "play button"),
                    (Descendants<PosterCard>(page).SequenceEqual(members), "cards"),
                    (members[0].FocusState == FocusState.Keyboard, "focus " + members[0].FocusState),
                    (scroll.VerticalOffset == offset, $"scroll {offset}->{scroll.VerticalOffset}"), (!lifetime.IsCancellationRequested, "accepted start"),
                }.Where(x => !x.Kept).Select(x => x.Name).ToArray();
                Check(lost.Length == 0, "Shell refresh replaced the box-set visit, cards, focus or accepted start: " + string.Join(", ", lost) + ".");
            }
            finally { scope.Wire.ReleaseWatch.TrySetResult(); scope.Wire.ReleaseBoundary.TrySetResult(); }
            // The start is accepted once its session reaches the expanded player.
            // IsLoading then waits for mpv's FILE_LOADED, which this scope never
            // delivers: its injected mpv has no PlayerService event wiring and the
            // fixture serves no media bytes.
            await Until(() => scope.Player.State == PlayerState.Expanded && scope.Player.Manager?.CurrentSession != null
                && scope.Player.ContentId == "boxset-film");
            Check(scope.Player.Manager?.CurrentSession != null && scope.Player.ContentId == "boxset-film"
                && scope.Wire.Starts.Count == 1 && !lifetime.IsCancellationRequested,
                "Shell refresh silently abandoned the accepted movie start.");
            Program.Log($"PASS: box-set shell {invalidation} during held {boundary} from {initialState} preserves visit and starts the movie.");
        }
        await VerifyMovieMembershipAccessRefreshAsync(scope);
        await VerifyBoxSetPendingSaveActivationAsync(scope);
        await scope.ResetAsync();
        await Until(BrowsingSidebarOpen);
    }

    private static async Task VerifyMovieMembershipAccessRefreshAsync(LifecycleScope scope)
    {
        await scope.ResetAsync();
        var navigation = scope.Services.GetRequiredService<NavigationService>();
        Check(navigation.Navigate<ItemDetailPage>(new ItemDetailNavigationArgs("boxset-film", 73)), "Movie route was rejected.");
        await Until(() => scope.Frame.Content is ItemDetailPage { IsLoaded: true, ViewModel.BoxSet: not null } arriving
            && Descendants<PosterCard>((DependencyObject)arriving.FindName("BoxSetMovies")).Any());
        var page = (ItemDetailPage)scope.Frame.Content;
        var row = (DependencyObject)page.FindName("BoxSetMovies");
        var cards = Descendants<PosterCard>(row).ToArray();
        var visible = page.ViewModel.BoxSet;
        Check(cards[0].Focus(FocusState.Keyboard), "Movie membership card could not receive keyboard focus.");
        scope.Wire.HoldMembership = true;
        scope.Wire.MembershipStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        scope.Wire.ReleaseMembership = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            scope.Client.InvalidateAccessContext(); scope.Catalog.InvalidateLibraryCache();
            await scope.Wire.MembershipStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            // Let queued row renders run while the replacement response is held.
            await Task.Delay(60);
            Check(ReferenceEquals(page.ViewModel.BoxSet, visible)
                && Descendants<PosterCard>(row).SequenceEqual(cards) && cards[0].FocusState == FocusState.Keyboard
                && ((FrameworkElement)page.FindName("BoxSetSection")).Visibility == Visibility.Visible,
                "An access revision unmounted the movie membership row or lost keyboard focus.");
            scope.Wire.BoxSetPlayed = true; scope.Wire.HoldMembership = false; scope.Wire.ReleaseMembership.TrySetResult();
            await Until(() => page.ViewModel.BoxSet?.PlayedCount == 1 && cards[0].MediaItem?.UserState?.Played == true);
            Check(Descendants<PosterCard>(row).SequenceEqual(cards) && cards[0].FocusState == FocusState.Keyboard,
                "The replacement membership read rebuilt the movie row instead of updating its cards.");
            Program.Log("PASS: same-viewer access revision preserves the mounted movie membership row and keyboard focus during a held read.");
        }
        finally { scope.Wire.HoldMembership = false; scope.Wire.ReleaseMembership.TrySetResult(); scope.Wire.BoxSetPlayed = false; }
    }

    private static async Task VerifyBoxSetPendingSaveActivationAsync(LifecycleScope scope)
    {
        var navigation = scope.Services.GetRequiredService<NavigationService>();
        var events = scope.Services.GetRequiredService<EventChannelClient>();
        foreach (var destination in new[] { "detail", "view-all" })
        {
            await scope.ResetAsync(); scope.Wire.BoxSetPlayed = false;
            Check(navigation.Navigate<ItemDetailPage>(new ItemDetailNavigationArgs("boxset-film", 73)), "Movie route was rejected.");
            await Until(() => scope.Frame.Content is ItemDetailPage { IsLoaded: true, ViewModel.BoxSet: not null } arriving
                && Descendants<PosterCard>((DependencyObject)arriving.FindName("BoxSetMovies")).Any());
            var original = (ItemDetailPage)scope.Frame.Content;
            // Attach a real synthetic movie session without loading remote media.
            scope.Wire.AcceptStart = true;
            var manager = new PlaybackManager(scope.Playback, scope.Catalog, scope.Auth, scope.Client);
            manager.UseWatchDetail(new() { ContentId = "boxset-film", Type = "movie", Versions = [new() { FileId = 42, Duration = 1200 }] });
            await manager.StartSessionAsync(42, 1190);
            SetField(scope.Player, "_playbackManager", manager);
            typeof(PlayerService).GetProperty("ContentId")!.SetValue(scope.Player, "boxset-film");
            typeof(PlayerService).GetProperty("Position")!.SetValue(scope.Player, 1190d);
            typeof(PlayerService).GetProperty("Duration")!.SetValue(scope.Player, 1200d);
            scope.Player.SetState(PlayerState.Expanded);
            var published = typeof(EventChannelClient).GetMethod("PublishAccessInvalidation", Private)!
                .Invoke(events, [scope.Client.CaptureContext(), null, true]);
            Check(published is true, "Catch-up event was not published.");
            // Since #69 a catch-up over a mounted detail is queued as a detail
            // catch-up; a movie detail cannot be preserved, so it must remount.
            await Until(() => (bool)GetField(scope.Window, "_pendingDetailCatchUp")!
                && (bool)GetField(scope.Window, "_pendingDetailCatchUpRequiresRemount")!);
            scope.Wire.HoldStop = true;
            scope.Wire.StopStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            scope.Wire.ReleaseStop = new(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                await scope.Player.CloseAsync();
                await scope.Wire.StopStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Check(!scope.Player.PendingProgressSave.IsCompleted, "Fixture did not hold the final stop write.");
                await Until(() => scope.Frame.Content is ItemDetailPage { IsLoaded: true, ViewModel.BoxSet: not null } replacement
                    && !ReferenceEquals(replacement, original)
                    && Descendants<PosterCard>((DependencyObject)replacement.FindName("BoxSetMovies")).Any());
                var page = (ItemDetailPage)scope.Frame.Content;
                Check(page.ViewModel.BoxSet!.PlayedCount == 0, "Replacement detail did not read pre-save state.");
                if (destination == "view-all")
                {
                    var viewAll = Descendants<Button>((DependencyObject)page.FindName("BoxSetSection")).Single(x => x.Content as string == "View all");
                    Invoke(viewAll);
                    await Until(() => scope.Frame.Content is BoxSetPage { IsLoaded: true, ViewModel.Detail: not null, ViewModel.IsLoading: false });
                    var setPage = (BoxSetPage)scope.Frame.Content;
                    Check(setPage.ViewModel.Detail!.PlayedCount == 0, "View all did not first read pre-save state.");
                    var reads = scope.Wire.BoxSetReads;
                    scope.Wire.ReleaseStop.TrySetResult(); await scope.Player.PendingProgressSave;
                    await Until(() => scope.Wire.BoxSetReads > reads && setPage.ViewModel.Detail?.PlayedCount == 1
                        && Descendants<PosterCard>(setPage).All(x => x.MediaItem?.UserState?.Played == true));
                    Check(Descendants<TextBlock>(setPage).Any(x => x.Text.Contains("1 / 1 watched")), "View all retained pre-save counts.");
                }
                else
                {
                    var reads = scope.Wire.MembershipReads;
                    scope.Wire.ReleaseStop.TrySetResult(); await scope.Player.PendingProgressSave;
                    await Until(() => scope.Wire.MembershipReads > reads && page.ViewModel.BoxSet?.PlayedCount == 1
                        && Descendants<PosterCard>((DependencyObject)page.FindName("BoxSetMovies")).All(x => x.MediaItem?.UserState?.Played == true));
                }
                Program.Log($"PASS: pending catch-up at Idle replaces movie detail; {destination} first activation re-reads membership after the held stop write.");
            }
            finally
            {
                scope.Wire.ReleaseStop.TrySetResult(); await scope.Player.PendingProgressSave;
                scope.Wire.HoldStop = false; scope.Wire.BoxSetPlayed = false;
            }
        }
    }

    internal static async Task VerifyBoxSetPointerAsync()
    {
        await using var scope = new LifecycleScope(); await scope.ShowAsync();
        var navigation = scope.Services.GetRequiredService<NavigationService>();
        var card = new PosterCard
        {
            Width = 170, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            MediaItem = new() { Type = "box_set", ContentId = "box_set:7", BoxSet = new() { Id = "7", LibraryId = "73", Title = "Pointer collection", MovieCount = 1 } },
        };
        Check(navigation.NavigateImmediately(typeof(Page)), "Could not navigate to the aggregate pointer fixture.");
        ((Page)scope.Frame.Content).Content = card;
        var navigations = 0; var bubbledTaps = 0; var aggregateClicks = 0;
        navigation.Navigated += (_, e) => { if (e.SourcePageType == typeof(BoxSetPage)) navigations++; };
        card.Tapped += (_, _) => bubbledTaps++;
        var window = scope.Window;
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        var presenter = window.AppWindow.Presenter as Microsoft.UI.Windowing.OverlappedPresenter;
        var wasOnTop = presenter?.IsAlwaysOnTop ?? false;
        // Unlike InvokeProvider, real mouse input exercises Button.Click plus routed Tapped.
        Check(BoxSetGetCursorPos(out var originalCursor), "Could not read the pointer position.");
        try
        {
            window.AppWindow.Move(new(40, 40));
            window.AppWindow.ResizeClient(new(900, 700));
            if (presenter != null) presenter.IsAlwaysOnTop = true;
            window.AppWindow.Show(true);
            window.Activate();
            await Until(() => card.Content is BoxSetCard { IsLoaded: true, ActualWidth: > 0, ActualHeight: > 0 });
            var aggregate = (BoxSetCard)card.Content;
            aggregate.Click += (_, _) => aggregateClicks++;
            var root = (FrameworkElement)window.Content;
            var reads = scope.Wire.BoxSetReads; var backCount = scope.Frame.BackStack.Count;
            bool TryTarget(out BoxSetPoint screen) => TryGetOwnedClickPoint(root, aggregate, hwnd, out screen);
            for (var attempt = 0; attempt < 3 && aggregateClicks == 0 && scope.Frame.Content is not BoxSetPage; attempt++)
            {
                await Until(() => aggregateClicks > 0 || scope.Frame.Content is BoxSetPage || TryTarget(out _));
                if (aggregateClicks != 0 || scope.Frame.Content is BoxSetPage) break;
                Check(TryTarget(out var screen) && BoxSetSetCursorPos(screen.X, screen.Y) &&
                    BoxSetGetCursorPos(out var placed) && placed.X == screen.X && placed.Y == screen.Y &&
                    BoxSetGetAncestor(BoxSetWindowFromPoint(placed), 2) == hwnd, "The aggregate is not under the pointer in the owned window.");
                var activating = BoxSetGetForegroundWindow() != hwnd;
                BoxSetMouseEvent(0x0002, 0, 0, 0, UIntPtr.Zero); // left down
                try { await Task.Delay(40); }
                finally { BoxSetMouseEvent(0x0004, 0, 0, 0, UIntPtr.Zero); } // left up
                if (!activating) break;
                // An inactive window can consume the first click for activation.
                for (var i = 0; i < 17 && aggregateClicks == 0 && scope.Frame.Content is not BoxSetPage; i++)
                    await Task.Delay(20);
            }
            try
            {
                await Until(() => scope.Frame.Content is BoxSetPage { IsLoaded: true, ViewModel.Detail: not null, ViewModel.IsLoading: false });
            }
            catch (InvalidOperationException error)
            {
                throw new InvalidOperationException($"The aggregate pointer input did not open a loaded box set. Clicks: {aggregateClicks}, navigations: {navigations}, reads: {scope.Wire.BoxSetReads - reads}, parent taps: {bubbledTaps}.", error);
            }
            Check(aggregateClicks == 1 && navigations == 1 && scope.Wire.BoxSetReads == reads + 1 && scope.Frame.BackStack.Count == backCount + 1
                && bubbledTaps == 0, $"One aggregate tap must navigate, load and add history once without bubbling. Clicks: {aggregateClicks}, navigations: {navigations}, reads: {scope.Wire.BoxSetReads - reads}, history: {scope.Frame.BackStack.Count - backCount}, parent taps: {bubbledTaps}.");
            Program.Log("PASS: actual aggregate mouse tap is consumed by BoxSetCard and opens/loads exactly one box-set page.");
        }
        finally
        {
            BoxSetSetCursorPos(originalCursor.X, originalCursor.Y);
            if (presenter != null) presenter.IsAlwaysOnTop = wasOnTop;
            window.AppWindow.Move(new(-20000, -20000));
        }
    }

    internal static async Task VerifyDesktopSidebarToggleAsync(MainWindow window, NavigationView nav, SidebarPresentationState sidebar)
    {
        var root = (FrameworkElement)window.Content;
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        var presenter = (Microsoft.UI.Windowing.OverlappedPresenter)window.AppWindow.Presenter;
        var wasOnTop = presenter.IsAlwaysOnTop;
        var position = window.AppWindow.Position;
        Check(BoxSetGetCursorPos(out var originalCursor), "Could not read the pointer position.");
        try
        {
            window.AppWindow.Move(new(40, 40));
            presenter.IsAlwaysOnTop = true;
            window.AppWindow.Show(true);
            window.Activate();
            foreach (var open in new[] { true, false })
            {
                var mode = open ? NavigationViewPaneDisplayMode.Left : NavigationViewPaneDisplayMode.LeftCompact;
                bool Settled() => nav.IsPaneOpen == open && nav.PaneDisplayMode == mode && sidebar.BrowsingOpen == open;
                var clicks = 0;
                var presses = 0;
                void Clicked(object sender, RoutedEventArgs args) => clicks++;
                Microsoft.UI.Xaml.Input.PointerEventHandler pressed = (_, _) => presses++;
                Button? FindToggle() => Descendants<Button>(nav).FirstOrDefault(button => button.Name == "TogglePaneButton" &&
                    TryGetOwnedClickPoint(root, button, hwnd, out _));
                var settings = App.Services.GetRequiredService<SettingsService>();
                // Before closing, use a separate pass for gestures that should not click.
                for (var attempt = open ? 0 : -1; attempt < 3 && clicks == 0 && sidebar.BrowsingOpen != open; attempt++)
                {
                    await Until(() => FindToggle() != null);
                    var toggle = FindToggle()!;
                    Check(TryGetOwnedClickPoint(root, toggle, hwnd, out var point), "The sidebar toggle lost its native target.");
                    // A layout change can replace the control beneath a stationary pointer.
                    // Move away and re-enter the live toggle so XAML updates its input target.
                    var away = new BoxSetPoint { X = point.X + 70, Y = point.Y };
                    if (BoxSetGetAncestor(BoxSetWindowFromPoint(away), 2) == hwnd)
                    {
                        BoxSetSetCursorPos(away.X, away.Y);
                        await Task.Delay(40);
                    }
                    await Until(() => FindToggle() != null);
                    toggle = FindToggle()!;
                    Check(TryGetOwnedClickPoint(root, toggle, hwnd, out var screen) && BoxSetSetCursorPos(screen.X, screen.Y) &&
                        BoxSetGetCursorPos(out var placed) && placed.X == screen.X && placed.Y == screen.Y &&
                        BoxSetGetAncestor(BoxSetWindowFromPoint(placed), 2) == hwnd, "The sidebar toggle is not under the pointer in the owned window.");
                    toggle.Click += Clicked;
                    toggle.AddHandler(UIElement.PointerPressedEvent, pressed, handledEventsToo: true);
                    try
                    {
                        if (attempt < 0)
                        {
                            // Neither a secondary click nor a primary press released outside the button commits a toggle.
                            foreach (var secondary in new[] { true, false })
                            {
                                var before = presses;
                                Check(TryGetOwnedClickPoint(root, toggle, hwnd, out var target) && BoxSetGetCursorPos(out var cursor) &&
                                    target.X == cursor.X && target.Y == cursor.Y, "Lost the owned toggle before the uncommitted press.");
                                BoxSetMouseEvent(secondary ? 0x0008u : 0x0002u, 0, 0, 0, UIntPtr.Zero);
                                try
                                {
                                    await Until(() => presses > before);
                                    if (!secondary)
                                    {
                                        Check(BoxSetGetAncestor(BoxSetWindowFromPoint(away), 2) == hwnd && BoxSetSetCursorPos(away.X, away.Y),
                                            "Could not move off the toggle within the owned window.");
                                        await Task.Delay(60);
                                    }
                                }
                                finally { BoxSetMouseEvent(secondary ? 0x0010u : 0x0004u, 0, 0, 0, UIntPtr.Zero); }
                                await Task.Delay(100);
                                Check(clicks == 0 && sidebar.BrowsingOpen && nav.IsPaneOpen && settings.Load().DesktopSidebarOpen,
                                    $"An uncommitted press changed the sidebar (secondary={secondary}).");
                            }
                            presses = 0;
                            continue; // Reacquire the live toggle before the real click.
                        }
                        BoxSetMouseEvent(0x0002, 0, 0, 0, UIntPtr.Zero);
                        try { await Task.Delay(40); }
                        finally { BoxSetMouseEvent(0x0004, 0, 0, 0, UIntPtr.Zero); }
                        for (var i = 0; i < 17 && clicks == 0; i++) await Task.Delay(20);
                    }
                    finally
                    {
                        toggle.Click -= Clicked;
                        toggle.RemoveHandler(UIElement.PointerPressedEvent, pressed);
                    }
                }
                var deadline = Environment.TickCount64 + 4000;
                while (!Settled() && Environment.TickCount64 < deadline) await Task.Delay(20);
                Check(Settled() && settings.Load().DesktopSidebarOpen == open && presses > 0 && clicks == 1,
                    $"Actual mouse click did not settle the desktop sidebar to {mode}; saw {nav.PaneDisplayMode}, open={nav.IsPaneOpen}, preference={sidebar.BrowsingOpen}, presses={presses}, clicks={clicks}.");
            }
            Program.Log("PASS: real desktop sidebar toggle opens and closes both the native pane and the browsing preference.");
        }
        finally
        {
            BoxSetSetCursorPos(originalCursor.X, originalCursor.Y);
            presenter.IsAlwaysOnTop = wasOnTop;
            window.AppWindow.Move(position);
        }
    }

    private static bool TryGetOwnedClickPoint(FrameworkElement root, FrameworkElement target, IntPtr hwnd, out BoxSetPoint screen)
    {
        screen = default;
        if (!target.IsLoaded) return false;
        var point = target.TransformToVisual(root).TransformPoint(new(target.ActualWidth / 2, target.ActualHeight / 2));
        DependencyObject? hit = VisualTreeHelper.FindElementsInHostCoordinates(point, root).FirstOrDefault();
        while (hit != null && hit != target) hit = VisualTreeHelper.GetParent(hit);
        var scale = root.XamlRoot.RasterizationScale;
        screen = new BoxSetPoint { X = (int)Math.Round(point.X * scale), Y = (int)Math.Round(point.Y * scale) };
        return hit == target && BoxSetClientToScreen(hwnd, ref screen) &&
            BoxSetGetAncestor(BoxSetWindowFromPoint(screen), 2) == hwnd;
    }

    [StructLayout(LayoutKind.Sequential)] private struct BoxSetPoint { public int X, Y; }
    [DllImport("user32.dll", EntryPoint = "GetCursorPos")] private static extern bool BoxSetGetCursorPos(out BoxSetPoint point);
    [DllImport("user32.dll", EntryPoint = "ClientToScreen")] private static extern bool BoxSetClientToScreen(IntPtr window, ref BoxSetPoint point);
    [DllImport("user32.dll", EntryPoint = "SetCursorPos")] private static extern bool BoxSetSetCursorPos(int x, int y);
    [DllImport("user32.dll", EntryPoint = "WindowFromPoint")] private static extern IntPtr BoxSetWindowFromPoint(BoxSetPoint point);
    [DllImport("user32.dll", EntryPoint = "GetAncestor")] private static extern IntPtr BoxSetGetAncestor(IntPtr window, uint flag);
    [DllImport("user32.dll", EntryPoint = "GetForegroundWindow")] private static extern IntPtr BoxSetGetForegroundWindow();
    [DllImport("user32.dll", EntryPoint = "mouse_event")] private static extern void BoxSetMouseEvent(uint flags, uint dx, uint dy, uint data, UIntPtr extraInfo);
}
