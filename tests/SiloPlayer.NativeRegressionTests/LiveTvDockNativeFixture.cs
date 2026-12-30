using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.LiveTv;
using SiloPlayer.Core.Services.Tv;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;
using Windows.Foundation;
using Windows.System;

/// <summary>
/// A channel that keeps playing while the app is browsed: the bar above the pages, the picture in it, and the Live page
/// beside the picture. The real shell, player, controls script and Live page, off-screen; keys and presses are window
/// messages to the app's own windows, and buttons are invoked through automation. No pointer of the machine's is moved.
/// </summary>
internal static partial class LiveTvPlaybackNativeFixture
{
    internal static async Task RunDockAsync()
    {
        using var server = new LiveTvPlaybackServer(
        [
            new("a", "Harbour One", "5.1", "blue", 210) { Program = "The Lighthouse", Group = "Coast" },
            new("b", "Garden", "6", "green", 100) { Program = "The Kitchen Garden" },
            new("c", "News Now", "7", "red", 0) { Program = "Evening Report" },
        ], await LogoAsync())
        {
            Lists = new() { OnAir = channel => new(channel.Program) },
        };
        await WatchAsync(server, viewer => viewer.RunDockAsync(), AddTray);
    }

    private sealed partial class Viewer
    {
        private const int NKey = 0x4E, EscapeKey = 0x1B;

        internal Task RunDockAsync() => StepsAsync(TheNKeyDocksThePlayingChannel, TheBarPausesAndTheAppIsBrowsed, TheBarFollowsTheWindow,
            EscapeAndAPressGoBackToThePlayer, TheBarSaysWhyThereIsNoPicture, OnNowStandsBesideThePicture, GoingElsewhereLeavesTheBar,
            ShellDestinationsRevealTheCurrentRoute, StopLeavesForWhereTheGuideWas, ReconnectAndStopOverRetainedLive, StopVisitsKeepTheirFilters,
            StopRespectsNewerNavigation, DockChoicesBeforeCapabilities, RevokingLiveAccessClosesTheGuide, NothingOfTheLibraryWasAsked, NoAddressWasLogged);

        // ---- the bar ---------------------------------------------------------------------------------------------------

        private FrameworkElement Root => (FrameworkElement)window.Content;
        private IntPtr Main => WinRT.Interop.WindowNative.GetWindowHandle(window);
        private Frame Pages => (Frame)Root.FindName("ContentFrame");
        private Border DockRow => (Border)Root.FindName("LiveDockRow");
        private Border GuideHost => (Border)Root.FindName("LiveDockGuideHost");
        private Grid? Bar => (Grid?)Get(window, "_liveDockBar");
        private T Part<T>(string name) => (T)Prop(Bar ?? throw new InvalidOperationException("There is no bar."), name)!;
        private FrameworkElement Slot => Part<FrameworkElement>("Picture");
        private Button Back => Part<Button>("ReturnButton");
        private Button PlayOrPause => Part<Button>("PlayPauseButton");
        private Button StopIt => Part<Button>("StopButton");
        private string BarChannel => Part<TextBlock>("ChannelText").Text;
        private string Line => Part<TextBlock>("LineText").Text;
        private LiveDockLayout Expected => LiveDockLayout.For(Root.ActualWidth, Root.ActualHeight);
        private FrameworkElement ViewAsBanner => (FrameworkElement)Root.FindName("ViewAsBannerControl");

        private void CheckActivityBelowBanner(double dockHeight)
        {
            var activity = (FrameworkElement)Root.FindName("MainServerActivityButton");
            Require(ViewAsBanner.Visibility == Visibility.Visible && ViewAsBanner.ActualHeight > 0 &&
                Math.Abs(activity.Margin.Top - 24 - ViewAsBanner.ActualHeight - dockHeight) < 1,
                $"Server Activity at {activity.Margin.Top} did not clear the banner ({ViewAsBanner.ActualHeight}) and dock ({dockHeight}).");
        }

        private Windows.Foundation.Rect Bounds(FrameworkElement element)
            => element.TransformToVisual(null).TransformBounds(new(0, 0, element.ActualWidth, element.ActualHeight));

        /// <summary>The video window stands exactly over the room the bar keeps for it.</summary>
        private bool PictureInSlot()
        {
            if (Bar == null || Slot.ActualWidth <= 0 || !IsWindowVisible(screen.Video.Hwnd) || !GetWindowRect(screen.Video.Hwnd, out var video)) return false;
            var origin = new DockPoint();
            ClientToScreen(Main, ref origin);
            var room = Bounds(Slot);
            var scale = Root.XamlRoot.RasterizationScale;
            return Math.Abs(video.Left - (origin.X + room.X * scale)) <= 2 && Math.Abs(video.Top - (origin.Y + room.Y * scale)) <= 2
                && Math.Abs(video.Right - video.Left - room.Width * scale) <= 2 && Math.Abs(video.Bottom - video.Top - room.Height * scale) <= 2;
        }

        private bool BarFits() => Bar is { } bar && Math.Abs(bar.ActualHeight - Expected.Height) < 1 && Math.Abs(Slot.ActualWidth - Expected.PictureWidth) < 1
            && Math.Abs(Slot.ActualHeight - Expected.PictureHeight) < 1;

        private async Task DockedAsync()
        {
            await Until(() => service.State == PlayerState.Minimized && Bar is { ActualHeight: > 0 }, "The channel was not docked.");
            await Until(() => BarFits() && PictureInSlot(), "The picture did not go into the bar.");
        }

        private async Task ExpandedAsync(string message)
        {
            await Until(() => service.State == PlayerState.Expanded && service.IsLiveTv, message);
            Require(Bar == null && DockRow.Visibility == Visibility.Collapsed && GuideHost.Child == null && Pages.Visibility == Visibility.Visible, "The bar stayed over the player.");
            GetClientRect(Main, out var client);
            await Until(() => GetWindowRect(screen.Video.Hwnd, out var video) && video.Right - video.Left == client.Right, "The picture did not take the window back.");
        }

        private async Task PictureRuns()
        {
            var at = Mpv.GetPropertyDouble("time-pos");
            await Until(() => Mpv.GetPropertyDouble("time-pos") > at + 0.3, "The docked picture does not move.");
        }

        // A page of its own for each name, so that the frame really goes there.
        private async Task OpenAnotherPageAsync(string name)
        {
            var before = Pages.Content;
            provider.GetRequiredService<NavigationService>().Navigate(typeof(Page), name);
            await Until(() => Pages.Content is Page && !ReferenceEquals(Pages.Content, before), "The other page did not open.");
        }

        private async Task TheNKeyDocksThePlayingChannel()
        {
            await provider.GetRequiredService<ILiveChannelPlayer>().OpenAsync(new("a", auth.SelectedProfileId));
            await Watching("a");
            var session = server.Latest;
            var loads = session.MasterReads;
            var head = Bounds(Pages).Y;
            Press(NKey);
            await DockedAsync();
            var (row, pages) = (Bounds(DockRow), Bounds(Pages));
            Require(Math.Abs(row.Height - Expected.Height) < 1 && Math.Abs(row.Y - head) < 1 && Math.Abs(pages.Y - (row.Y + row.Height)) < 1,
                $"The bar is not a row above the pages: bar {row}, pages {pages}, pages began at {head}.");
            await Until(() => BarChannel == "5.1 Harbour One" && Line == "The Lighthouse", $"The bar does not name its channel: {BarChannel} / {Line}.");
            Require(((FrameworkElement)Root.FindName("MiniPlayerBarControl")).Visibility == Visibility.Collapsed, "The mini player stands beside the bar.");
            var activity = (FrameworkElement)Root.FindName("MainServerActivityButton");
            Require(Math.Abs(activity.Margin.Top - 24 - Expected.Height) < 1, "Server Activity stayed over the bar.");
            await PictureRuns();
            Require(server.Latest == session && session.MasterReads == loads && session.EndReason == null, "Docking loaded the stream again.");
            await CaptureShellAsync("live-dock-wide.png");
            Program.Log("PASS: N docks a playing channel in a bar above the pages, its picture in the bar's own room, without a new load.");
        }

        private async Task TheBarPausesAndTheAppIsBrowsed()
        {
            string Said() => Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(PlayOrPause);
            Require(Said() == "Pause", "The button of a running picture is not Pause: " + Said());
            Invoke(PlayOrPause);
            await Until(() => Mpv.IsPaused && service.IsPaused && Said() == "Play", "The bar did not pause the channel.");
            await CaptureShellAsync("live-dock-paused.png");
            Invoke(PlayOrPause);
            await Until(() => !Mpv.IsPaused && Said() == "Pause", "The bar did not play the channel on.");
            var bar = Bar;
            await OpenAnotherPageAsync("elsewhere");
            Require(service.IsLiveDocked && ReferenceEquals(Bar, bar), "Another page took the bar.");
            await Until(PictureInSlot, "The picture left the bar as another page came.");
            await PictureRuns();
            Program.Log("PASS: the bar pauses and plays the channel, and stays with its picture while another page is opened.");
        }

        private async Task TheBarFollowsTheWindow()
        {
            foreach (var (width, height, name) in new[] { (620, 700, "live-dock-narrow.png"), (460, 640, "live-dock-tight.png") })
            {
                window.AppWindow.ResizeClient(new(width, height));
                await Until(() => Root.ActualWidth * Root.XamlRoot.RasterizationScale <= width + 1 && BarFits() && PictureInSlot(), $"The bar did not follow the window to {width}.");
                var label = Descendants(Back).OfType<TextBlock>().Single();
                Require(label.Visibility == (Expected.ReturnLabelled ? Visibility.Visible : Visibility.Collapsed), "The way back is labelled for another width.");
                var (stop, bar) = (Bounds(StopIt), Bounds(Bar!));
                Require(stop.X + stop.Width <= bar.X + bar.Width + 0.5 && Bounds(PlayOrPause).X >= Bounds(Part<TextBlock>("ChannelText")).X + 40, "The bar's buttons do not fit.");
                await CaptureShellAsync(name);
            }
            window.AppWindow.ResizeClient(new(1440, 900));
            await Until(() => Root.ActualWidth * Root.XamlRoot.RasterizationScale > 1400 && BarFits() && PictureInSlot(), "The bar did not follow the window back.");
            window.AppWindow.Move(new(-19000, -19000));
            await Until(PictureInSlot, "The picture did not move with the window.");
            window.AppWindow.Move(new(-20000, -20000));
            await Until(PictureInSlot, "The picture did not move back with the window.");
            Program.Log("PASS: the bar and its picture follow the window's size and place, to a narrow window's.");
        }

        private async Task EscapeAndAPressGoBackToThePlayer()
        {
            var session = server.Latest;
            var loads = session.MasterReads;
            // Escape in the shell, where the keys are once the channel is docked.
            await ShellKeyAsync(VirtualKey.Escape, () => service.State == PlayerState.Expanded, "Escape did not go back to the player.");
            await ExpandedAsync("Escape did not go back to the player.");
            await Watching("a");

            Press(NKey);
            await DockedAsync();
            SendMessageW(screen.Video.Hwnd, 0x0201, new(1), new IntPtr(10 << 16 | 10));
            await ExpandedAsync("A press on the picture did not go back to the player.");
            await Watching("a");

            Press(NKey);
            await DockedAsync();
            // Escape on the picture's own window must not leave the channel.
            Press(EscapeKey);
            await ExpandedAsync("Escape on the docked picture did not go back to the player.");

            Press(NKey);
            await DockedAsync();
            Invoke(Back);
            await ExpandedAsync("Return to player did not.");
            await Watching("a");
            Require(server.Latest == session && session.MasterReads == loads && session.EndReason == null, "Docking and returning cost the stream a load.");
            Program.Log("PASS: Escape, a press on the picture, Escape on its window and Return to player each go back to the full player, on the same stream.");
        }

        private async Task TheBarSaysWhyThereIsNoPicture()
        {
            Press(NKey);
            await DockedAsync();
            var (bar, slot) = (Bounds(Bar!), Bounds(Slot));
            server.Latest.End("stopped_by_admin");
            await Until(() => !PlayOrPause.IsHitTestVisible && Line != "The Lighthouse" && Line.Length > 0, "The bar does not say that the channel ended.", 14);
            var said = Line;
            Require(Bounds(Bar!) == bar && Bounds(Slot) == slot && BarChannel == "5.1 Harbour One", "The bar moved as its words changed.");
            await CaptureShellAsync("live-dock-ended.png");
            Invoke(Back);
            await ExpandedAsync("Return to player did not.");
            var state = await screen.Until(state => state.Cover && state.Retry, "The full player does not offer to try again.");
            Require(state.Title == said, $"The bar said \"{said}\", the player says \"{state.Title}\".");
            await ClickAsync("btn_live_retry");
            await Watching("a");
            Program.Log("PASS: a docked channel that ends says so in the bar, which does not move; the player it returns to offers to try again.");
        }

        // ---- the guide beside the picture ------------------------------------------------------------------------------

        private async Task OnNowBesideAsync()
        {
            await screen.ShowControls();
            using var hud = System.Text.Json.JsonDocument.Parse((string)Get(service.LiveChannelForTests()!, "_saidHud")!);
            Require(hud.RootElement.GetProperty("guide_text").GetString() == "Full Guide", "The player did not offer the Full Guide.");
            // The guide button opens the stage tray for an expanded live channel. Exercise the shell dock here.
            Call(service, "DockLiveChannel", new LiveBrowse { View = LiveView.OnNow }.ToString());
            await Until(() => service.IsLiveDocked && GuideHost.Visibility == Visibility.Visible && GuideHost.Child != null, "On Now did not dock the channel.");
            await DockedAsync();
        }

        private bool GuideHas(string text) => Descendants(GuideHost).OfType<TextBlock>().Any(block => block.Text.Contains(text, StringComparison.Ordinal));

        private void Reconnect()
        {
            var client = provider.GetRequiredService<SiloApiClient>();
            Require(client.TryInvalidateAccessContext(client.CaptureContext(), out _, transportCatchUp: true), "Could not simulate catch-up.");
            Call(window, "OnReadCatchUpRequested", client.CaptureContext());
        }

        private async Task OnNowStandsBesideThePicture()
        {
            var session = server.Latest;
            var covered = Pages.Content;
            Reconnect();
            await Until(() => (bool)Get(window, "_pendingAccessRefresh")!, "The covered route did not defer its refresh.");
            await OnNowBesideAsync();
            Require(!ReferenceEquals(covered, Pages.Content) && Pages.Visibility == Visibility.Collapsed
                && LiveBrowse.Parse(service.GetType().GetProperty("LiveDockGuide", Private)!.GetValue(service) as string).View == LiveView.OnNow,
                "The deferred refresh displaced On Now.");
            var (bar, host) = (Bounds(Bar!), Bounds(GuideHost));
            await Until(() => GuideHas("The Kitchen Garden"), "The page beside the picture never had its channels.");
            Require(Descendants(GuideHost).OfType<FrameworkElement>().Any(view => view.GetType().Name == "OnNowView" && Shown(view)), "On Now was not rendered.");
            Require(Bounds(Bar!) == bar && Bounds(GuideHost) == host && Math.Abs(host.Y - (bar.Y + bar.Height)) < 1, $"The bar or the page moved as the page loaded: {bar} {host}.");
            await PictureRuns();
            await CaptureShellAsync("live-dock-guide.png");
            window.AppWindow.ResizeClient(new(620, 700));
            await Until(() => Root.ActualWidth * Root.XamlRoot.RasterizationScale <= 621 && BarFits() && PictureInSlot(), "The bar did not follow the window.");
            await Task.Delay(600);
            await CaptureShellAsync("live-dock-guide-narrow.png");
            // Page Down pressed outside the page scrolls it.
            var scroller = Descendants(GuideHost).OfType<ScrollViewer>().First(viewer => viewer.ScrollableHeight > 0);
            await ShellKeyAsync(VirtualKey.PageDown, () => scroller.VerticalOffset > 0, "Page Down did not scroll the page beside the picture.");
            scroller.ChangeView(null, 0, null, true);
            await PickerAndPaneCoverThePicture();
            window.AppWindow.ResizeClient(new(1440, 900));
            await Until(() => Root.ActualWidth * Root.XamlRoot.RasterizationScale > 1400 && BarFits() && PictureInSlot(), "The bar did not follow the window back.");

            // A digit typed outside the page goes to its search.
            var search = Descendants(GuideHost).OfType<TextBox>().First();
            await ShellKeyAsync(VirtualKey.Number7, () => search.Text.Length > 0, "A digit did not reach the guide's search.");
            await Task.Delay(300);
            Require(search.Text == "7", "The digit reached the search as " + search.Text);

            // What picking a channel on that page does.
            await provider.GetRequiredService<ILiveChannelPlayer>().OpenAsync(new("b", auth.SelectedProfileId, "view=grid", Replace: true));
            await ExpandedAsync("A pick in the guide did not play full size.");
            await Watching("b");
            Require(server.Latest != session && server.Latest.ChannelId == "b", "The picked channel is not the one playing.");
            Program.Log("PASS: On Now keeps the picture beside the Live page, under a bar that does not move; its search takes a digit; a pick plays full size.");
        }

        private async Task PickerAndPaneCoverThePicture()
        {
            window.AppWindow.ResizeClient(new((int)Math.Round(460 * Scale), (int)Math.Round(640 * Scale)));
            await Until(() => Math.Abs(Root.ActualWidth - 460) < 2 && PictureInSlot(), "The tight dock did not settle.");
            FrameworkElement? Scrim() => VisualTreeHelper.GetOpenPopupsForXamlRoot(Root.XamlRoot).Select(popup => popup.Child)
                .OfType<FrameworkElement>().FirstOrDefault(element => element.GetType().Name == "DialogRoot");
            Button Named(FrameworkElement root, string name) => Descendants(root).OfType<Button>().First(button => Shown(button) && AutomationProperties.GetName(button) == name);
            Invoke(Named(GuideHost, "Collections and groups"));
            await Until(() => Scrim() is { ActualWidth: > 0 } && !IsWindowVisible(screen.Video.Hwnd), "The picture covered the picker.");
            var scrim = Scrim()!;
            var slot = Bounds(Slot);
            var point = new Windows.Foundation.Point(slot.X + 4, slot.Y + slot.Height / 2);
            Require(VisualTreeHelper.FindElementsInHostCoordinates(point, scrim).FirstOrDefault() == scrim, "The scrim did not take the edge of the picture slot.");
            Invoke(Named(scrim, "Close"));
            await Until(() => Scrim() == null && PictureInSlot(), "Closing the picker did not restore the docked picture.");

            Call(window, "RememberDesktopSidebarState", true);
            nav.IsPaneOpen = true;
            await Until(() => !IsWindowVisible(screen.Video.Hwnd), "The picture covered the mobile pane.");
            window.AppWindow.ResizeClient(new((int)Math.Round(1200 * Scale), (int)Math.Round(800 * Scale)));
            bool Inline() => nav.PaneDisplayMode == NavigationViewPaneDisplayMode.Left && nav.IsPaneOpen && PictureInSlot();
            await Until(Inline, "The open pane went inline without restoring the picture.");
            ViewAsBanner.Visibility = Visibility.Visible;
            await Until(() => ViewAsBanner.ActualHeight > 0 && PictureInSlot(), "The View as banner did not settle above the dock.");
            var bannerWidth = ViewAsBanner.ActualWidth;
            Call(window, "RememberDesktopSidebarState", false);
            Call(window, "SynchronizeDesktopPaneState");
            await Until(() => nav.PaneDisplayMode == NavigationViewPaneDisplayMode.LeftCompact && !nav.IsPaneOpen && PictureInSlot(), "The rail did not settle.");
            await Until(() => ViewAsBanner.ActualWidth > bannerWidth, "The banner did not widen beside the rail.");
            CheckActivityBelowBanner(Expected.Height);
            ViewAsBanner.Visibility = Visibility.Collapsed;
            Call(window, "RememberDesktopSidebarState", true);
            nav.IsPaneOpen = true;
            await Until(Inline, "Expanding the icon rail left the picture hidden.");
        }

        private async Task GoingElsewhereLeavesTheBar()
        {
            await OnNowBesideAsync();
            var bar = Bar;
            var guide = GuideHost.Child;
            var covered = Pages.Content;
            // Reproduce Admin's hidden shell pane without loading the admin dashboard in the playback fixture.
            nav.IsPaneVisible = false;
            try
            {
                await ReconnectWithFailedGroups();
                Require(!nav.IsPaneVisible && ReferenceEquals(covered, Pages.Content) && ReferenceEquals(guide, GuideHost.Child),
                    "Dock recovery refreshed the covered route with the shell pane hidden.");
            }
            finally { nav.IsPaneVisible = true; }
            Reconnect();
            await Until(() => !ReferenceEquals(covered, Pages.Content), "The covered route did not refresh.");
            Require(ReferenceEquals(GuideHost.Child, guide) && Pages.Visibility == Visibility.Collapsed, "Reconnect dismissed the guide.");
            covered = Pages.Content;
            static void Cancel(object sender, Microsoft.UI.Xaml.Navigation.NavigatingCancelEventArgs e) => e.Cancel = true;
            Pages.Navigating += Cancel;
            try { provider.GetRequiredService<NavigationService>().Navigate(typeof(Page), "canceled"); }
            finally { Pages.Navigating -= Cancel; }
            Require(ReferenceEquals(Pages.Content, covered) && ReferenceEquals(GuideHost.Child, guide), "A canceled navigation dismissed the guide.");
            await OpenAnotherPageAsync("past the guide");
            await Until(() => GuideHost.Child == null && GuideHost.Visibility == Visibility.Collapsed && Pages.Visibility == Visibility.Visible, "The guide stayed over another page.");
            Require(service.IsLiveDocked && ReferenceEquals(Bar, bar), "Going elsewhere took the bar.");
            try { await Until(PictureInSlot, "The picture left the bar."); }
            catch (InvalidOperationException)
            {
                GetWindowRect(screen.Video.Hwnd, out var video);
                Program.Log($"Dock after navigation: picture visible {IsWindowVisible(screen.Video.Hwnd)}, HWND {video.Left},{video.Top}-{video.Right},{video.Bottom}, slot {Bounds(Slot)}, pane {nav.PaneDisplayMode}/{nav.IsPaneVisible}/{nav.IsPaneOpen}, placement {Get(window, "_liveDockPlaced")}.");
                throw;
            }
            await CaptureShellAsync("live-dock-after-navigation.png");
            Invoke(Back);
            await ExpandedAsync("Return to player did not.");
            await Watching("b");
            Program.Log("PASS: going to another page puts the guide away and keeps the bar.");
        }

        private async Task ShellDestinationsRevealTheCurrentRoute()
        {
            var navigation = provider.GetRequiredService<NavigationService>();
            var header = (FrameworkElement)Root.FindName("MobileShellHeader");
            var page = Pages.Content;
            var parameter = Get(navigation, "_currentParameter");
            foreach (var (target, buttonName) in new[] { (typeof(HomePage), "Sidebar logo"), (typeof(HomePage), "Home"), (typeof(SearchPage), "Search"), (typeof(SettingsPage), "Playback settings") })
            {
                await OnNowBesideAsync();
                if (buttonName != "Sidebar logo")
                {
                    window.AppWindow.ResizeClient(new(620, 700));
                    await Until(() => Shown(header) && PictureInSlot(), "The mobile header did not appear.");
                }
                // The playback fixture hosts a blank Page instead of loading the library. Give it the exact
                // route key the header will request, so the real NavigationService takes its no-op path.
                Set(navigation, "_currentPageType", target);
                Set(navigation, "_currentParameter", null);
                try
                {
                    if (buttonName == "Sidebar logo") window.NavigateToHome();
                    else Invoke(Descendants(header).OfType<Button>().Single(button => AutomationProperties.GetName(button) == buttonName));
                    await Until(() => GuideHost.Child == null && Pages.Visibility == Visibility.Visible, buttonName + " did not reveal the current page.");
                    await Task.Yield(); // ShowPlaybackError posts its overlay.
                    Require(((FrameworkElement)Root.FindName("LoadingOverlay")).Visibility != Visibility.Visible
                        || ((FrameworkElement)Root.FindName("ErrorState")).Visibility != Visibility.Visible, buttonName + " reported a navigation failure.");
                    Require(ReferenceEquals(page, Pages.Content) && service.IsLiveDocked, buttonName + " remounted the page or closed the player.");
                }
                finally
                {
                    Set(navigation, "_currentPageType", typeof(Page));
                    Set(navigation, "_currentParameter", parameter);
                }
                window.AppWindow.ResizeClient(new(1440, 900));
                await Until(() => Root.ActualWidth * Scale > 1400 && PictureInSlot(), "The wide dock did not settle.");
                Invoke(Back);
                await ExpandedAsync("The dock did not return after selecting " + buttonName);
            }
        }

        private async Task StopLeavesForWhereTheGuideWas()
        {
            await OnNowBesideAsync();
            var session = server.Latest;
            Invoke(StopIt);
            await Until(() => service.State == PlayerState.Idle && !service.IsLiveTv && Pages.Content is LivePage, "Stop did not leave for the Live page.");
            Require(Bar == null && DockRow.Visibility == Visibility.Collapsed && GuideHost.Child == null && Pages.Visibility == Visibility.Visible
                && !IsWindowVisible(screen.Video.Hwnd), "Something of the docked channel stayed after Stop.");
            Require(((FrameworkElement)Root.FindName("MainServerActivityButton")).Margin.Top == 24, "Server Activity stayed where the bar was.");
            await Until(() => server.Count("DELETE", "/api/v2/tv/sessions/" + session.Id) == 1, "Stop left the session running.");

            ViewAsBanner.Visibility = Visibility.Visible;
            await Until(() => ViewAsBanner.ActualHeight > 0, "The View as banner did not appear before docking.");
            await provider.GetRequiredService<ILiveChannelPlayer>().OpenAsync(new("a", auth.SelectedProfileId));
            await Watching("a");
            var page = Pages.Content;
            Press(NKey);
            await DockedAsync();
            CheckActivityBelowBanner(Expected.Height);
            Invoke(StopIt);
            await Until(() => service.State == PlayerState.Idle && !service.IsLiveTv && Bar == null, "Stop did not close the docked channel.");
            CheckActivityBelowBanner(0);
            ViewAsBanner.Visibility = Visibility.Collapsed;
            Require(ReferenceEquals(Pages.Content, page) && !IsWindowVisible(screen.Video.Hwnd), "Stop without the guide went somewhere.");
            Program.Log("PASS: Stop closes the channel and its session, for the Live page where the guide stood beside it, and in place otherwise.");
        }

        private async Task ReconnectAndStopOverRetainedLive()
        {
            var page = (LivePage)Pages.Content;
            var cached = (LiveViewModel)Get(Get(page, "_browser")!, "_model")!;
            cached.PickFavorites();
            cached.PickLayout(OnNowLayout.Cards);
            await provider.GetRequiredService<ILiveChannelPlayer>().OpenAsync(new("a", auth.SelectedProfileId));
            await Watching("a");
            await OnNowBesideAsync();
            var browser = Descendants(GuideHost).Single(view => view.GetType().Name == "LiveBrowserView");
            var dock = (LiveViewModel)Get(browser, "_model")!;
            Require(dock.Browse.Favorites && Get(cached, "_channels") == null, "The dock did not take over Live.");
            dock.ShowAll();
            dock.PickLayout(OnNowLayout.List);
            await provider.GetRequiredService<TvReadCoordinator>().SetFavoriteAsync("b", true);
            await Until(() => dock.FavoriteCount == 1 && cached.FavoriteCount == 0, "The favorite count did not change in the dock alone.");
            await ReconnectWithFailedGroups();
            Require(ReferenceEquals(Pages.Content, page) && Get(cached, "_channels") == null && ReferenceEquals(Get(browser, "_model"), dock), "Reconnect replaced a Live browser.");
            Invoke(StopIt);
            await Until(() => service.State == PlayerState.Idle && cached.Browse.ShowsAll && cached.Layout == OnNowLayout.List, "Stop restored stale filters or layout.");
            Require(ReferenceEquals(page, Pages.Content) && Pages.Visibility == Visibility.Visible, "Stop did not return to the retained Live page.");

            var fresh = RemountLive();
            Require(fresh.Browse.ShowsAll && fresh.Layout == OnNowLayout.List && fresh.FavoriteCount == 1, "Idle overwrote the dock's saved choices.");
            fresh.PickFavorites();
            fresh.PickLayout(OnNowLayout.Cards);
            var refreshed = RemountLive();
            Require(refreshed.Browse.Favorites && refreshed.Layout == OnNowLayout.Cards, "A refresh replayed the old Stop visit.");
        }

        private LiveViewModel LivePageModel => (LiveViewModel)Get(Get(Pages.Content, "_browser")!, "_model")!;

        private LiveViewModel RemountLive()
        {
            var previous = Pages.Content;
            Require(provider.GetRequiredService<NavigationService>().RefreshCurrentEntry() && !ReferenceEquals(previous, Pages.Content), "Live did not remount.");
            return LivePageModel;
        }

        private async Task StopVisitsKeepTheirFilters()
        {
            async Task<LiveBrowse> StopAt(string channel, string search, string? kind, bool favorites)
            {
                await provider.GetRequiredService<ILiveChannelPlayer>().OpenAsync(new(channel, auth.SelectedProfileId));
                await Watching(channel);
                await OnNowBesideAsync();
                var browser = Descendants(GuideHost).Single(view => view.GetType().Name == "LiveBrowserView");
                var dock = (LiveViewModel)Get(browser, "_model")!;
                dock.ShowAll();
                if (favorites) dock.PickFavorites();
                dock.SetSearch(search);
                dock.PickKind(kind);
                var address = dock.Browse;
                Invoke(StopIt);
                await Until(() => service.State == PlayerState.Idle && LivePageModel.Browse == address, "Stop lost the guide's filters.");
                return address;
            }

            var garden = await StopAt("a", "Garden", "series", favorites: false);
            var all = await StopAt("a", "", null, favorites: false);
            var news = await StopAt("b", "News", "news", favorites: true);
            var navigation = provider.GetRequiredService<NavigationService>();
            navigation.GoBackImmediately();
            Require(LivePageModel.Browse == all && LivePageModel.Choices.Favorites, "Back did not separate All from the saved Favorites choice.");
            navigation.GoBackImmediately();
            Require(LivePageModel.Browse == garden, "Back did not restore the first Stop visit.");
            navigation.GoForwardImmediately();
            Require(LivePageModel.Browse == all, "Forward did not restore All.");
            navigation.GoForwardImmediately();
            Require(LivePageModel.Browse == news, "Forward did not restore the Favorites visit.");

            var fresh = RemountLive();
            Require(fresh.Browse == news, "A refresh lost the dock's search or program type.");
            fresh.SetSearch("Harbour");
            fresh.PickKind("movie");
            var edited = fresh.Browse;
            Require(RemountLive().Browse == edited, "A refresh lost the edited search or program type.");

            navigation.GoBackImmediately();
            var retained = LivePageModel;
            var retainedBrowser = Get(Pages.Content, "_browser")!;
            Require(retained.Browse == all && retained.Choices.Favorites, "Back lost All after refresh.");
            await OpenAnotherPageAsync("text scale");
            var local = provider.GetRequiredService<SettingsService>();
            var settings = local.Load();
            var scale = settings.UiTextScale;
            try
            {
                settings.UiTextScale = scale == "large" ? "default" : "large";
                local.Save(settings);
                navigation.GoBackImmediately();
                Require(ReferenceEquals(retainedBrowser, Get(Pages.Content, "_browser")) && !ReferenceEquals(retained, LivePageModel),
                    "The cached Live browser did not rebuild at the new text scale.");
                Require(LivePageModel.Browse == all && LivePageModel.Choices.Favorites,
                    "A text-scale rebuild replaced All or replayed the dock preferences.");
            }
            finally
            {
                settings = local.Load();
                settings.UiTextScale = scale;
                local.Save(settings);
            }
            var scaled = LivePageModel;
            Call(retainedBrowser, "OnViewerChanged");
            await Until(() => !ReferenceEquals(scaled, LivePageModel), "The same-profile browser did not rebuild.");
            Require(LivePageModel.Browse == all && LivePageModel.Choices.Favorites, "A same-profile rebuild replaced All or replayed the dock preferences.");

            await OpenAnotherPageAsync("between Live visits");
            Require(navigation.NavigateImmediately(typeof(LivePage)), "A plain Live visit did not open.");
            var plain = LivePageModel;
            plain.PickLayout(OnNowLayout.Cards);
            navigation.GoBackImmediately();
            using (var guide = provider.GetRequiredService<ILivePage>().CreateDock("a", all.ToString()))
            {
                var separate = (LiveViewModel)Get(((Border)guide.View).Child!, "_model")!;
                separate.PickLayout(OnNowLayout.List);
            }
            navigation.GoBackImmediately();
            Require(ReferenceEquals(plain, LivePageModel) && LivePageModel.Browse == all && LivePageModel.Choices.Favorites
                && LivePageModel.Layout == OnNowLayout.List, "Back to an older Stop visit lost All or ignored the separate dock's layout.");
        }

        private async Task ReconnectWithFailedGroups()
        {
            var groups = provider.GetRequiredService<TvReadCoordinator>().Groups();
            Lists.GroupsOffline = true;
            try { await groups.RefreshAsync(); }
            finally { Lists.GroupsOffline = false; }
            Require(groups.State.Error != null, "The group read did not fail.");
            Reconnect();
            await Until(() => groups.State.Error == null && !groups.State.IsFetching, "The dock did not retry the failed groups with an unchanged lineup.");
        }

        private async Task StopRespectsNewerNavigation()
        {
            await provider.GetRequiredService<ILiveChannelPlayer>().OpenAsync(new("b", auth.SelectedProfileId));
            await Watching("b");
            await OnNowBesideAsync();
            var navigation = provider.GetRequiredService<NavigationService>();
            object? destination = null;
            // The shell subscribed first. Select another page after its Idle teardown, before CloseAsync returns.
            void DuringClose(PlayerState state)
            {
                if (state != PlayerState.Idle) return;
                void Select()
                {
                    navigation.Navigate(typeof(Page), "during stop");
                    destination = Pages.Content;
                }
                if (window.DispatcherQueue.HasThreadAccess) Select();
                else window.DispatcherQueue.TryEnqueue(Select);
            }
            service.StateChanged += DuringClose;
            try
            {
                Invoke(StopIt);
                await Until(() => destination != null && Bar == null, "Stop did not reach the intervening navigation.");
                await Task.Yield();
                Require(destination is Page and not LivePage && ReferenceEquals(destination, Pages.Content), "Stop replaced the newer destination with Live.");
            }
            finally { service.StateChanged -= DuringClose; }
        }

        private async Task DockChoicesBeforeCapabilities()
        {
            var navigation = provider.GetRequiredService<NavigationService>();
            var capability = provider.GetRequiredService<LiveTvCapabilityStore>();
            var address = new LiveBrowse { Search = "Garden", View = LiveView.OnNow };
            async Task OpenPendingStopAsync()
            {
                navigation.InvalidateLocalizedPageCaches(); // A fresh Live page has no browser until access is known.
                provider.GetRequiredService<SiloApiClient>().InvalidateAccessContext();
                provider.GetRequiredService<ILivePage>().OpenFromDock(new(address.ToString(), new() { Layout = OnNowLayout.Cards }), auth.SelectedProfileId);
                await Until(() => Pages.Content is LivePage, "The Stop visit did not open.");
                Require(capability.Current == null && Get(Pages.Content, "_browser") == null, "The Stop visit already mounted a browser.");
            }

            using (Hold("/api/v2/tv/capabilities"))
            {
                await OpenPendingStopAsync();
                await OpenAnotherPageAsync("before capabilities");
            }
            await capability.GetAsync();
            Require(navigation.NavigateImmediately(typeof(LivePage)), "A plain Live visit did not open.");
            LivePageModel.PickLayout(OnNowLayout.List);
            LivePageModel.PickFavorites();
            navigation.GoBackImmediately();
            navigation.GoBackImmediately();
            Require(LivePageModel.Browse == address && LivePageModel.Layout == OnNowLayout.List && LivePageModel.Choices.Favorites,
                "Back replayed an unmounted Stop visit's preferences or lost its exact address.");
            navigation.GoBackImmediately();

            using (Hold("/api/v2/tv/capabilities"))
            {
                await OpenPendingStopAsync();
                var previous = Pages.Content;
                Require(navigation.RefreshCurrentEntry() && !ReferenceEquals(previous, Pages.Content), "The pending Stop visit did not remount.");
                Require(Get(Pages.Content, "_browser") == null, "The refreshed visit already mounted a browser.");
            }
            await Until(() => Get(Pages.Content, "_browser") != null, "The refreshed Stop visit did not mount a browser.");
            Require(LivePageModel.Browse == address && LivePageModel.Layout == OnNowLayout.Cards,
                "Refreshing before capabilities lost the dock's address or first-opening layout.");
            navigation.GoBackImmediately();
        }

        private async Task RevokingLiveAccessClosesTheGuide()
        {
            await provider.GetRequiredService<ILiveChannelPlayer>().OpenAsync(new("a", auth.SelectedProfileId));
            await Watching("a");
            await OnNowBesideAsync();
            var client = provider.GetRequiredService<SiloApiClient>();
            var capability = provider.GetRequiredService<LiveTvCapabilityStore>();
            var guide = GuideHost.Child;
            using (Hold("/api/v2/tv/capabilities"))
            {
                server.TvAllowed = false;
                Call(window, "OnAccessChanged", client.InvalidateAccessContext());
                await Task.Yield();
                Require(capability.Current == null && ReferenceEquals(guide, GuideHost.Child), "Unknown capability dismissed the dock.");
            }
            await Until(() => capability.Current is { IsAvailable: false } && GuideHost.Child == null && Pages.Visibility == Visibility.Visible,
                "The same profile could still browse the dock after Live access was withdrawn.");
            await service.CloseAsync();
        }

        // ---- the windows -----------------------------------------------------------------------------------------------

        /// <summary>A key posted to the shell's own keyboard window, with the focus on the bar.</summary>
        private async Task ShellKeyAsync(VirtualKey key, Func<bool> took, string message)
        {
            SetActiveWindow(Main);
            Require(Back.Focus(FocusState.Programmatic), "The bar did not take the focus.");
            await Until(() => GetAncestor(GetFocus(), 2) == Main, "The shell's window did not take the keys.");
            var target = GetFocus();
            PostMessageW(target, 0x0100, new((int)key), new(1));
            PostMessageW(target, 0x0101, new((int)key), unchecked((nint)0xC0000001u));
            await Until(took, message);
        }

        /// <summary>The shell as XAML draws it, with the video window's picture where Windows has that window.</summary>
        private async Task CaptureShellAsync(string name)
        {
            await Task.Delay(500);
            var bitmap = new RenderTargetBitmap();
            await bitmap.RenderAsync(Root);
            var pixels = (await bitmap.GetPixelsAsync()).ToArray();
            var (width, height) = (bitmap.PixelWidth, bitmap.PixelHeight);
            if (IsWindowVisible(screen.Video.Hwnd) && GetWindowRect(screen.Video.Hwnd, out var video))
            {
                var picture = await Task.Run(screen.Shot);
                var origin = new DockPoint();
                ClientToScreen(Main, ref origin);
                var (left, top) = (video.Left - origin.X, video.Top - origin.Y);
                for (var y = 0; y < picture.Height && top + y < height; y++)
                    if (top + y >= 0 && left >= 0 && left < width)
                        picture.Pixels.AsSpan(y * picture.Width * 4, Math.Min(picture.Width, width - left) * 4).CopyTo(pixels.AsSpan(((top + y) * width + left) * 4));
            }
            await Screen.SaveAsync(name, pixels, width, height);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DockPoint { public int X, Y; }

    [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr hwnd, ref DockPoint point);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
}
