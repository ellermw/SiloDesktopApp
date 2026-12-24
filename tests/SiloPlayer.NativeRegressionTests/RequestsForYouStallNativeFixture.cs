using System.Diagnostics;
using CommunityToolkit.Mvvm.Messaging;
using SiloPlayer.Messaging;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Models.Requests;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;
using VirtualKey = Windows.System.VirtualKey;

internal static class RequestsForYouStallNativeFixture
{
    private const int DiscoveryRows = 10;
    private const int TitlesPerDiscoveryRow = 24;
    private const int ForYouRows = 4;
    private const double MountedRequestsGapLimitMs = 600;
    private const double CachedRequestsGapLimitMs = 400;
    private const double GapLimitMs = 180;
    private static readonly TimeSpan RailWindowTimeout = TimeSpan.FromSeconds(2);

    internal static async Task RunAsync(StackPanel parent, bool verifyRefresh = false)
    {
        using var wire = new Wire();
        using var http = new HttpClient(wire);
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://requests-for-you.invalid");
        using var auth = new AuthService(client, new AuthApi(client), credentialStore: null);
        var outer = App.Services;
        var navigation = new NavigationService();
        using var services = new ServiceCollection()
            .AddSingleton(http).AddSingleton(client).AddSingleton(auth).AddSingleton(navigation)
            .AddSingleton<RequestsApi>().AddSingleton<HomeApi>().AddSingleton<CatalogApi>()
            .AddSingleton<RecommendationsApi>().AddSingleton<SettingsApi>().AddSingleton<EventChannelClient>()
            .AddSingleton<UICustomizationService>().AddSingleton<CardOverlayService>()
            .AddSingleton(outer.GetRequiredService<SettingsService>()).AddSingleton(outer.GetRequiredService<ImageService>())
            .AddSingleton(outer.GetRequiredService<PlayerService>())
            .AddTransient<HomeViewModel>().AddTransient<RequestsViewModel>().AddTransient<RecommendationsViewModel>()
            .BuildServiceProvider();
        var field = typeof(App).GetField("_services", BindingFlags.Static | BindingFlags.NonPublic)!;
        var frame = new Frame { Width = 1200, Height = 800 };
        navigation.Frame = frame;
        field.SetValue(null, services);
        parent.Children.Add(frame);
        RequestsPage? requests = null;
        try
        {
            if (verifyRefresh)
            {
                auth.SelectProfile("discovery-viewer");
                await VerifyRefreshAsync(navigation, frame, client, wire);
                return;
            }

            navigation.Navigate<HomePage>();
            var home = (HomePage)frame.Content;
            await UntilAsync(() => home.IsLoaded && !home.ViewModel.LoadCommand.IsRunning, "Home");

            var homeToRequests = await MeasureAsync(frame.DispatcherQueue, "Home to Requests", async () =>
            {
                navigation.Navigate<RequestsPage>();
                requests = (RequestsPage)frame.Content;
                await Task.WhenAll(wire.MineStarted.Task, wire.DiscoveryStarted.Task).WaitAsync(TimeSpan.FromSeconds(10));
            });

            var requestsPage = requests!;
            var requestsLoad = requestsPage.ViewModel.LoadCommand.ExecutionTask!;
            var discovery = (StackPanel)requestsPage.FindName("DiscoveryList");
            RecommendationsPage? recommendations = null;
            var coldForYou = await MeasureAsync(frame.DispatcherQueue, "Requests to cold For You (Requests held)", async () =>
            {
                Require(!requestsLoad.IsCompleted && requestsPage.ViewModel.IsLoadingDiscovery && requestsPage.ViewModel.IsLoadingMine,
                    "Requests must still have both reads in flight at departure.");
                navigation.Navigate<RecommendationsPage>();
                recommendations = (RecommendationsPage)frame.Content;
                var rows = (StackPanel)recommendations.FindName("RowsPanel");
                await UntilAsync(() => recommendations.IsLoaded && rows.Children.Count == ForYouRows,
                    "cold For You recommendation rows");
                await UntilAsync(() => rows.Visibility == Visibility.Visible && rows.Children.OfType<FrameworkElement>().All(row => row.IsLoaded),
                    "For You rows published");
                await UntilAsync(() => rows.Children.Cast<SlicedContent>().All(slot => slot.Children.Count == 1) &&
                    rows.Children.Cast<SlicedContent>().Take(2).All(slot => CardsReady((ItemsRepeater)((SectionRow)slot.Children[0]).FindName("CardsRepeater"))),
                    "For You viewport cards");
                Require(((FrameworkElement)recommendations.FindName("LoadingState")).Visibility == Visibility.Collapsed,
                    "For You must replace the loading surface with the completed rows.");
                Require(rows.Children.Cast<SlicedContent>().Select(slot => ((SectionRow)slot.Children[0]).Section?.Title)
                    .SequenceEqual(Enumerable.Range(1, ForYouRows).Select(row => $"Recommendations {row}")),
                    "For You must publish every row in server order.");
                await UntilAsync(() => !requestsPage.IsLoaded, "Requests unload");
            });

            var detachedRowsBefore = discovery.Children.Count;
            var gap = await MeasureAsync(frame.DispatcherQueue, "late Requests responses on For You", async () =>
            {
                wire.ReleaseRequests.TrySetResult();
                await requestsLoad.WaitAsync(TimeSpan.FromSeconds(10));
            });
            Require(requestsPage.ViewModel.DiscoverySections.Sum(section => section.Results.Count) == DiscoveryRows * TitlesPerDiscoveryRow,
                "The held discovery payload did not reach the Requests model.");
            Program.Log($"Detached Requests discovery controls before/after response: {detachedRowsBefore}/{discovery.Children.Count}.");
            await MediaParityNativeFixture.CaptureAsync(recommendations!, "for-you-at-rest.png");
            await PageHeaderNativeCheck.RequireAsync(recommendations!, "HeaderTitleText", fullBleed: true, "header-for-you-1200.png");
            RequireTasteProfile(recommendations!, besideTitle: true);
            var titles = ((StackPanel)recommendations!.FindName("RowsPanel")).Children.OfType<SlicedContent>().Take(2)
                .Select(slot => (SectionRow)slot.Children[0]).ToArray();
            var rowGap = titles[1].TransformToVisual(titles[0]).TransformPoint(default).Y
                - ((FrameworkElement)titles[0].FindName("RootGrid")).ActualHeight;
            Require(Math.Abs(rowGap - 40) <= 1, $"For You rows must be 40 apart, as on Home (official #6404); gap {rowGap:0.#}.");

            var cachedRequests = await MeasureAsync(frame.DispatcherQueue, "cached Requests return", async () =>
            {
                navigation.Navigate<RequestsPage>();
                Require(ReferenceEquals(frame.Content, requestsPage), "The Frame must reuse the cached Requests page.");
                await UntilAsync(() => requestsPage.IsLoaded && discovery.Children.Count == DiscoveryRows, "retained Requests discovery");
                await UntilAsync(() => DiscoveryReady(discovery), "retained Requests viewport cards");
            });
            await MediaParityNativeFixture.CaptureAsync(requestsPage, "requests-at-rest.png");
            await PageHeaderNativeCheck.RequireAsync(requestsPage, "PageTitleText", fullBleed: true, "header-requests-1200.png");
            var firstRail = DiscoveryScroller(discovery.Children[0])!;
            var firstCards = (ItemsRepeater)firstRail.Content;
            Require(firstCards.ItemsSourceView.Count == TitlesPerDiscoveryRow && firstCards.TryGetElement(TitlesPerDiscoveryRow - 1) == null,
                "Requests must retain every title and keep its distant cards virtualized.");
            Require(firstRail.ChangeView(firstRail.ScrollableWidth, null, null, true), "Requests discovery rail must be horizontally scrollable.");
            await UntilAsync(() => BuiltCard(firstCards, TitlesPerDiscoveryRow - 1) != null,
                "last discovery card after scrolling");
            navigation.Navigate<RecommendationsPage>();
            Require(ReferenceEquals(frame.Content, recommendations), "The Frame must reuse the cached For You page.");
            await UntilAsync(() => recommendations!.IsLoaded, "retained For You");

            requestsPage.NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Disabled;
            wire.ResetRequests();
            navigation.Navigate<RequestsPage>();
            requests = (RequestsPage)frame.Content;
            Require(!ReferenceEquals(requests, requestsPage), "Mounted response phase requires a fresh Requests page.");
            await Task.WhenAll(wire.MineStarted.Task, wire.DiscoveryStarted.Task).WaitAsync(TimeSpan.FromSeconds(10));
            var mountedRequests = await MeasureAsync(frame.DispatcherQueue, "Requests responses while mounted", async () =>
            {
                wire.ReleaseRequests.TrySetResult();
                await requests.ViewModel.LoadCommand.ExecutionTask!.WaitAsync(TimeSpan.FromSeconds(10));
                var mountedRows = (StackPanel)requests.FindName("DiscoveryList");
                await UntilAsync(() => mountedRows.Children.Count == DiscoveryRows, "mounted Requests discovery");
                await UntilAsync(() => DiscoveryReady(mountedRows), "mounted Requests viewport cards");
            });
            Require(requests.ViewModel.MyRequests.Count == 50, "Mounted response phase requires all 50 account requests.");
            Require(mountedRequests <= MountedRequestsGapLimitMs, $"Mounted Requests responses interrupted the dispatcher for {mountedRequests:F1} ms (limit {MountedRequestsGapLimitMs:F0} ms).");
            Require(cachedRequests <= CachedRequestsGapLimitMs, $"Cached Requests interrupted the dispatcher for {cachedRequests:F1} ms (limit {CachedRequestsGapLimitMs:F0} ms).");
            Require(gap < GapLimitMs, $"Late Requests responses interrupted the For You dispatcher for {gap:F1} ms (limit {GapLimitMs:F0} ms).");
            await VerifyPartialRailsAsync(frame, navigation, requests, recommendations!, auth, client, wire);
            await VerifyTabResumeAsync(requests);
            await VerifyBuildFailureAsync(parent);
            VerifyDuplicateRecommendationRows(services.GetRequiredService<RecommendationsViewModel>());
            // Last: a new width rebuilds the discovery rows the checks above hold.
            navigation.Navigate<RequestsPage>();
            var narrowPage = (RequestsPage)frame.Content;
            frame.Width = 480;
            await UntilAsync(() => narrowPage.IsLoaded && narrowPage.ActualWidth <= 480 && narrowPage.ActualWidth > 0, "narrow Requests");
            await PageHeaderNativeCheck.RequireAsync(narrowPage, "PageTitleText", fullBleed: true, "header-requests-480.png");
            Program.Log($"PASS: mounted, cached, and late Requests gap limits met and cached pages retain their content. Home to Requests {homeToRequests:F1} ms, cold For You {coldForYou:F1} ms (observations).");
        }
        finally
        {
            wire.HoldDiscover?.TrySetResult();
            wire.ReleaseRequests.TrySetResult();
            await RequestFixtureLifecycle.DetachAsync(frame, () =>
            {
                navigation.NavigateImmediately(typeof(Page));
                parent.Children.Remove(frame);
                navigation.Frame = null;
            }, requests);
            // Poster cards can receive Unloaded after their containing page.
            // Let their handlers access the fixture services while they drain.
            await Task.Delay(150);
            field.SetValue(null, outer);
        }
    }

    // The taste profile card is the header's action: at the right gutter, level with the title when it fits beside it
    // and under the title block when it does not.
    private static void RequireTasteProfile(RecommendationsPage page, bool besideTitle)
    {
        var card = (FrameworkElement)page.FindName("TasteProfilePanel");
        var titles = (FrameworkElement)page.FindName("HeaderTitlePanel");
        Require(card.Visibility == Visibility.Visible && card.ActualWidth > 0, "For You must show the fixture's taste profile.");
        var cardAt = card.TransformToVisual(page).TransformBounds(new(0, 0, card.ActualWidth, card.ActualHeight));
        var titlesAt = titles.TransformToVisual(page).TransformBounds(new(0, 0, titles.ActualWidth, titles.ActualHeight));
        var gutter = SiloPlayer.Core.Services.PageHeaderMetrics.Gutter(page.ActualWidth);
        Require(Math.Abs(cardAt.Right - (page.ActualWidth - gutter)) <= 1 && cardAt.Left >= gutter - 1,
            $"The taste profile must end at the page gutter and stay inside it: {cardAt.Left:0}..{cardAt.Right:0} of {page.ActualWidth:0}.");
        Require(besideTitle ? Math.Abs(cardAt.Top - titlesAt.Top) <= 1 && cardAt.Left >= titlesAt.Right : cardAt.Top >= titlesAt.Bottom,
            $"The taste profile is misplaced: card {cardAt.Left:0},{cardAt.Top:0}; title block ends at {titlesAt.Right:0},{titlesAt.Bottom:0}.");
    }

    private static async Task VerifyRefreshAsync(NavigationService navigation, Frame frame, SiloApiClient client, Wire wire)
    {
        wire.DiscoverScope = "same";
        navigation.Navigate<RecommendationsPage>();
        var page = (RecommendationsPage)frame.Content;
        var vm = page.ViewModel;
        var rows = (StackPanel)page.FindName("RowsPanel");
        var retry = (Button)page.FindName("RefreshRetry");
        var notice = (Border)page.FindName("RefreshNotice");
        var error = (StackPanel)page.FindName("ErrorState");
        await UntilAsync(() => rows.Visibility == Visibility.Visible && rows.Children.Count == ForYouRows &&
            !vm.LoadCommand.IsRunning, "scoped recommendations");
        var mounted = (SlicedContent)rows.Children[0];
        await UntilAsync(() => mounted.Children.FirstOrDefault() is SectionRow row &&
            CardsReady((ItemsRepeater)row.FindName("CardsRepeater")), "the first recommendation posters were rendered before refresh");
        var cards = (ItemsRepeater)((SectionRow)mounted.Children[0]).FindName("CardsRepeater");
        var firstPoster = BuiltCard(cards, 0) as PosterCard;
        Require(firstPoster?.MediaItem?.ContentId == "pick-1-1", "The starting recommendation was missing.");

        wire.DiscoverStatus = HttpStatusCode.ServiceUnavailable;
        WeakReferenceMessenger.Default.Send(new RecommendationsInvalidated(client.CaptureIdentityContext()));
        await UntilAsync(() => notice.Visibility == Visibility.Visible && retry.IsEnabled && retry.IsLoaded,
            "inline retry for the same viewer policy");
        Require(error.Visibility == Visibility.Collapsed && rows.Visibility == Visibility.Visible &&
            ReferenceEquals(rows.Children[0], mounted) && ReferenceEquals(firstPoster, BuiltCard(cards, 0)) &&
            firstPoster?.IsLoaded == true, "Confirmed refresh replaced or hid the retained recommendation poster.");
        await MediaParityNativeFixture.CaptureAsync(page, "for-you-refresh-desktop.png");
        frame.Width = 410;
        await UntilAsync(() => page.ActualWidth <= 410 && Grid.GetRow(retry) == 1, "narrow retry layout");
        await MediaParityNativeFixture.CaptureAsync(page, "for-you-refresh-narrow.png");
        await PageHeaderNativeCheck.RequireAsync(page, "HeaderTitleText", fullBleed: true, "header-for-you-410.png");
        RequireTasteProfile(page, besideTitle: false);
        Program.Log("PASS: matching refresh scope retains the mounted rows and shows a responsive inline retry.");

        wire.DiscoverStatus = HttpStatusCode.OK;
        wire.HoldDiscover = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Invoke(retry);
        await UntilAsync(() => wire.RetryStarted.Task.IsCompleted && !retry.IsEnabled, "disabled retry while pending");
        wire.HoldDiscover.SetResult();
        await UntilAsync(() => notice.Visibility == Visibility.Collapsed && !vm.LoadCommand.IsRunning, "retry recovery");
        Require(rows.Visibility == Visibility.Visible && ReferenceEquals(rows.Children[0], mounted),
            "Retry did not reconcile the confirmed rows in place.");
        wire.DiscoverScope = "changed";
        wire.DiscoverStatus = HttpStatusCode.TooManyRequests;
        WeakReferenceMessenger.Default.Send(new RecommendationsInvalidated(client.CaptureIdentityContext()));
        await UntilAsync(() => rows.Visibility == Visibility.Collapsed && rows.Children.Count == 0 &&
            error.Visibility == Visibility.Visible, "changed policy clearing rows");
        Require(notice.Visibility == Visibility.Collapsed, "Inline retry remained after losing the viewer policy.");
        await MediaParityNativeFixture.CaptureAsync(page, "for-you-refresh-unconfirmed.png");
        Program.Log("PASS: retry recovers in place and a changed scope removes all cards.");

        wire.DiscoverStatus = HttpStatusCode.OK;
        Invoke(error.Children.OfType<Button>().Single());
        await UntilAsync(() => rows.Visibility == Visibility.Visible && !vm.LoadCommand.IsRunning, "full retry recovery");
        wire.DiscoverStatus = HttpStatusCode.ServiceUnavailable;
        var reads = wire.DiscoverReads;
        client.InvalidateAccessContext();
        Require(navigation.RefreshCurrentEntry() && ReferenceEquals(page, frame.Content), "The shell remounted For You.");
        await UntilAsync(() => error.Visibility == Visibility.Visible && rows.Children.Count == 0, "access invalidation");
        Require(wire.DiscoverReads == reads + 1, "The shell refresh and access notification sent duplicate reads.");
        Require(vm.Rows.Count == 0 && vm.RefreshError == null, "The previous viewer policy survived an access change.");
        Program.Log("PASS: an access change retires displayed rows before new ownership is confirmed.");
    }

    private static async Task VerifyPartialRailsAsync(Frame frame, NavigationService navigation, RequestsPage requests,
        RecommendationsPage recommendations, AuthService auth, SiloApiClient client, Wire wire)
    {
        var rows = (StackPanel)requests.FindName("DiscoveryList");
        var scroll = DiscoveryScroller(rows.Children[0])!;
        var cards = (ItemsRepeater)scroll.Content;
        Require(rows.Children.Select((row, index) => ((IReadOnlyList<RequestMediaResult>)((ItemsRepeater)DiscoveryScroller(row)!.Content).ItemsSource)
                .Select(item => item.TmdbId).SequenceEqual(Enumerable.Range(1, TitlesPerDiscoveryRow).Select(id => (index + 1) * 100 + id))).All(ordered => ordered),
            "All ten discovery rails must retain the server's complete title order.");
        Require(scroll.IsTabStop && PressRailKey((CarouselRail)scroll.Parent, VirtualKey.Right), "The Requests rail must offer a keyboard stop and accept Right.");
        await UntilAsync(() => scroll.HorizontalOffset > 200 && BuiltCard(cards, 7) != null, "Right arrow into a previously unrealized card window");

        var end = TitlesPerDiscoveryRow - 1;
        var pending = await JumpToPendingEndAsync(scroll);
        var reservedWidth = pending.Width;
        var reservedHeight = pending.MinHeight;
        navigation.Navigate<RecommendationsPage>();
        await UntilAsync(() => !requests.IsLoaded && recommendations.IsLoaded, "departure with a pending card");
        await Task.Delay(80);
        Require(BuiltCard(pending) == null, "A pending Requests card built after departure.");

        var routes = new List<(Type Page, object? Parameter)>();
        bool CaptureRoute(Type page, object? parameter) { routes.Add((page, parameter)); return true; }
        navigation.NavigationRequestHandler = CaptureRoute;
        try
        {
            var forYouRows = (StackPanel)recommendations.FindName("RowsPanel");
            var firstRecommendation = (SectionRow)((SlicedContent)forYouRows.Children[0]).Children[0];
            var recommendationCards = (ItemsRepeater)firstRecommendation.FindName("CardsRepeater");
            var recommendationScroll = (ScrollViewer)firstRecommendation.FindName("CardsScrollViewer");
            Require(PressRailKey(firstRecommendation, VirtualKey.End), "For You must accept End with additional posters unrealized.");
            await UntilAsync(() => recommendationScroll.HorizontalOffset > 0 && BuiltCard(recommendationCards, 11) is PosterCard { MediaItem.ContentId: "pick-1-12" },
                "For You tail poster after End");
            Invoke((Button)firstRecommendation.FindName("TitleLinkBtn"));
            await UntilAsync(() => routes.Any(route => route.Page == typeof(RecommendationSectionPage) &&
                route.Parameter is RecommendationSectionNavigationArgs { Kind: "cluster", Key: "cluster-1", Title: "Recommendations 1" }),
                "For You View section route");
        }
        finally { navigation.NavigationRequestHandler = null; }

        navigation.Navigate<RequestsPage>();
        Require(ReferenceEquals(frame.Content, requests), "The cached Requests page must resume with its existing rails.");
        await UntilAsync(() => requests.IsLoaded && scroll.ScrollableWidth > 1, "cached Requests rail reattached");
        var jump = Stopwatch.GetTimestamp();
        scroll.ChangeView(scroll.ScrollableWidth, null, null, true);
        await UntilAsync(() => RailWindowReady(scroll, reservedWidth, end),
            "correct cards across the end viewport after cached return", RailWindowTimeout - Stopwatch.GetElapsedTime(jump));
        var horizontalWait = Stopwatch.GetElapsedTime(jump).TotalMilliseconds;
        var endSlot = (SlicedContent)cards.TryGetElement(end)!;
        Require(Math.Abs(endSlot.ActualWidth - reservedWidth) < 1 && Math.Abs(endSlot.ActualHeight - reservedHeight) < 1.5,
            "A realized discovery card must occupy its reserved slot.");
        var detailButton = DiscoveryButton(cards, end);
        navigation.NavigationRequestHandler = CaptureRoute;
        try
        {
            Invoke(detailButton);
            await UntilAsync(() => routes.Contains((typeof(RequestDetailPage), new RequestDetailNavigation("movie", 124))),
                "a newly realized card can immediately route to the correct title");
        }
        finally { navigation.NavigationRequestHandler = null; }

        var pageScroll = (ScrollViewer)requests.FindName("PageScrollViewer");
        var bottomScroll = DiscoveryScroller(rows.Children[DiscoveryRows - 1])!;
        var vertical = Stopwatch.GetTimestamp();
        Require(pageScroll.ChangeView(null, pageScroll.ScrollableHeight, null, true), "Requests must scroll to later rails.");
        await UntilAsync(() => pageScroll.VerticalOffset > 0 && RailWindowReady(bottomScroll, reservedWidth, 0),
            "correct cards across the bottom rail viewport after a page jump", RailWindowTimeout - Stopwatch.GetElapsedTime(vertical));
        var verticalWait = Stopwatch.GetElapsedTime(vertical).TotalMilliseconds;

        // Preserve the simultaneous return that left a hole among visible slots.
        var simultaneous = Stopwatch.GetTimestamp();
        var pageReturn = pageScroll.ChangeView(null, 0, null, true);
        var railReturn = scroll.ChangeView(0, null, null, true);
        await UntilAsync(() => pageScroll.VerticalOffset < 1 && scroll.HorizontalOffset < 1 && RailWindowReady(scroll, reservedWidth, 0),
            $"correct cards after the simultaneous return (ChangeView returned page={pageReturn}, rail={railReturn})",
            RailWindowTimeout - Stopwatch.GetElapsedTime(simultaneous));
        var simultaneousWait = Stopwatch.GetElapsedTime(simultaneous).TotalMilliseconds;

        async Task JumpAsync(double offset, int index, string window)
        {
            var started = Stopwatch.GetTimestamp();
            var accepted = scroll.ChangeView(offset, null, null, true);
            await UntilAsync(() => Math.Abs(scroll.HorizontalOffset - offset) < 1 && cards.TryGetElement(index) != null,
                $"{window} viewport to be realized (rail ChangeView returned {accepted})",
                RailWindowTimeout - Stopwatch.GetElapsedTime(started));
        }

        // Reverse as soon as the repeater realizes the requested window, while
        // the other slots can still be queued. Only the final window must finish.
        await JumpAsync(scroll.ScrollableWidth, end, "far");
        await JumpAsync(0, 0, "near");
        await JumpAsync(scroll.ScrollableWidth, end, "far");
        var returnStarted = Stopwatch.GetTimestamp();
        var returned = scroll.ChangeView(0, null, null, true);
        await UntilAsync(() => scroll.HorizontalOffset < 1 && RailWindowReady(scroll, reservedWidth, 0),
            $"correct cards after the final jump (rail ChangeView returned {returned})",
            RailWindowTimeout - Stopwatch.GetElapsedTime(returnStarted));
        var returnWait = Stopwatch.GetElapsedTime(returnStarted).TotalMilliseconds;
        Program.Log($"PASS: cached slices paused and resumed, arrow keys reached new cards, and a new card invoked its real route. " +
            $"Every visible slot showed its own title within 2 seconds after each jump sequence. " +
            $"End viewport {horizontalWait:F0} ms, bottom viewport {verticalWait:F0} ms, simultaneous return {simultaneousWait:F0} ms, final return {returnWait:F0} ms.");

        var names = RailWindow(scroll, reservedWidth).Select(index => new ButtonAutomationPeer(DiscoveryButton(cards, index)).GetName()).ToArray();
        Require(names.Select((name, index) => name.EndsWith($"Discovery title {index + 1}", StringComparison.Ordinal)).All(matches => matches) &&
            names.Distinct().Count() == names.Length, "The visible accessibility names must follow the collection order, once each.");

        var oldButton = DiscoveryButton(cards, 0);
        var retired = await JumpToPendingEndAsync(DiscoveryScroller(rows.Children[1])!);
        var routesBefore = routes.Count;
        navigation.NavigationRequestHandler = CaptureRoute;
        try
        {
            auth.SelectProfile("slice-replacement-profile");
            client.SetBaseUrl("https://replacement-requests.invalid");
            Invoke(oldButton);
            await Task.Delay(80);
            Require(BuiltCard(retired) == null && routes.Count == routesBefore,
                "Changing profile and server must block pending old cards and old card activation before the refresh paints.");

            wire.UseReplacementDiscovery();
            requests.ViewModel.InvalidateCache();
            await requests.ViewModel.RefreshAsync();
            await UntilAsync(() => DiscoveryReady(rows) && rows.Children[0] is StackPanel first &&
                ((TextBlock)((Grid)first.Children[0]).Children[0]).Text == "Replacement 1", "refreshed discovery rows under the new context");
            Require(rows.Children.Count == DiscoveryRows && rows.Children.Select((row, index) =>
                ((TextBlock)((Grid)((StackPanel)row).Children[0]).Children[0]).Text == $"Replacement {index + 1}").All(matches => matches),
                "Refresh must publish the replacement rail order once, without old rows.");
            var explore = ((Grid)((StackPanel)rows.Children[0]).Children[0]).Children.OfType<Button>().Single();
            Require(explore.Visibility == Visibility.Visible, "A trimmed Requests rail must expose Explore All.");
            Invoke(explore);
            await UntilAsync(() => routes.Contains((typeof(RequestBrowsePage), new RequestBrowseNavigation("section", "chart-1"))),
                "Requests Explore All route for a trimmed rail");
        }
        finally { navigation.NavigationRequestHandler = null; }
        Program.Log("PASS: virtualized accessibility names are ordered, stale work retired before refresh, replacement rows are unique, and both section routes remain reachable.");
    }

    private static async Task VerifyTabResumeAsync(RequestsPage requests)
    {
        var rows = (StackPanel)requests.FindName("DiscoveryList");
        var section = (FrameworkElement)requests.FindName("DiscoverySection");
        var scroll = DiscoveryScroller(rows.Children[0])!;
        var pending = await JumpToPendingEndAsync(scroll);
        var width = pending.Width;
        var click = typeof(RequestsPage).GetMethod("RequestTab_Click", BindingFlags.Instance | BindingFlags.NonPublic)!;

        click.Invoke(requests, [requests.FindName("YoursTabButton"), new RoutedEventArgs()]);
        Require(section.Visibility == Visibility.Collapsed, "Yours must hide the discovery section.");
        await Task.Delay(80); // Let queued slices encounter the inactive tab.
        Require(BuiltCard(pending) == null, "A pending discovery card built while Yours was selected.");

        click.Invoke(requests, [requests.FindName("DiscoverTabButton"), new RoutedEventArgs()]);
        Require(section.Visibility == Visibility.Visible, "Discover must show the discovery section again.");
        await UntilAsync(() => RailWindowReady(scroll, width, RailWindow(scroll, width).FirstOrDefault()),
            "the discovery viewport to finish building after a tab switch without scrolling", RailWindowTimeout);
    }

    private static async Task VerifyBuildFailureAsync(StackPanel parent)
    {
        var failing = new SlicedContent { MinHeight = 10 };
        var following = new SlicedContent { MinHeight = 10 };
        var host = new StackPanel { Children = { failing, following } };
        parent.Children.Add(host);
        try
        {
            await UntilAsync(() => failing.IsLoaded && following.IsLoaded, "the queue test slots to load");
            var prepare = typeof(SlicedContent).GetMethod("Prepare", BindingFlags.Instance | BindingFlags.NonPublic)!;
            Func<UIElement> build = () => new Border();
            Func<bool> current = () => true;
            var attempts = 0;
            Action<UIElement> fail = _ => { attempts++; throw new InvalidOperationException("Fixture slice binding failure."); };
            prepare.Invoke(failing, [build, current, fail]);
            prepare.Invoke(following, [build, current, null]);
            await UntilAsync(() => attempts > 0 && following.Children.Count == 1, "the following slice to build after a failed bind");
            Require(attempts == 1 && failing.Children.Count == 0, "The failed slice must not retry or publish partial content.");
        }
        finally { parent.Children.Remove(host); }
    }

    private static void VerifyDuplicateRecommendationRows(RecommendationsViewModel viewModel)
    {
        var reconcile = typeof(RecommendationsViewModel).GetMethod("ReconcileRows", BindingFlags.Instance | BindingFlags.NonPublic)!;
        static RecommendationRowDisplay Row(string id) => new()
        {
            Type = "cluster", Label = "Shared label", Items = { new MediaItem { ContentId = id, Type = "movie", Title = id } },
        };

        RecommendationRowDisplay[] mounted = [Row("first"), Row("second")];
        reconcile.Invoke(viewModel, [mounted]);
        reconcile.Invoke(viewModel, [new[] { Row("first refresh"), Row("second refresh") }]);
        Require(viewModel.Rows.SequenceEqual(mounted) && viewModel.Rows.Select(row => row.Items.Single().ContentId)
            .SequenceEqual(new[] { "first refresh", "second refresh" }),
            "Refreshing duplicate recommendation labels must preserve both row instances, order, and distinct contents.");
    }

    private static bool PressRailKey(object rail, VirtualKey key) =>
        rail.GetType().GetMethod("HandleNavigationKey", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(rail, [key]) is true;

    private static void Invoke(Button button) =>
        ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();

    private static Button DiscoveryButton(ItemsRepeater cards, int index) =>
        ((Grid)BuiltCard(cards, index)!).Children.OfType<Button>().Single(button => button.Tag is RequestDetailNavigation);

    private static bool IsPlaceholder(SlicedContent slot) => BuiltCard(slot) == null && slot.Children is { Count: 1 } &&
        slot.Children[0] is Border { IsHitTestVisible: false } placeholder &&
        AutomationProperties.GetAccessibilityView(placeholder) == AccessibilityView.Raw;

    private static async Task<SlicedContent> JumpToPendingEndAsync(ScrollViewer scroll)
    {
        var cards = (ItemsRepeater)scroll.Content;
        var end = cards.ItemsSourceView.Count - 1;
        Require(cards.TryGetElement(end) == null, "The remote end must be virtualized before scrolling there.");
        // Observe normal scroll realization. GetOrCreateElement sets a layout
        // anchor that can survive recycling and leave a hole on return.
        var prepared = new TaskCompletionSource<SlicedContent>(TaskCreationOptions.RunContinuationsAsynchronously);
        void CapturePending(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
        {
            if (args.Index == end && args.Element is SlicedContent slot && IsPlaceholder(slot))
                prepared.TrySetResult(slot);
        }

        cards.ElementPrepared += CapturePending;
        try
        {
            Require(scroll.ChangeView(scroll.ScrollableWidth, null, null, true), "Requests must jump to its last title.");
            var pending = await prepared.Task.WaitAsync(RailWindowTimeout);
            Require(IsPlaceholder(pending), "The newly realized slot must still be pending.");
            return pending;
        }
        finally { cards.ElementPrepared -= CapturePending; }
    }

    private static FrameworkElement? BuiltCard(ItemsRepeater cards, int index) =>
        cards.TryGetElement(index) is SlicedContent slot ? BuiltCard(slot) : null;

    private static FrameworkElement? BuiltCard(SlicedContent slot) => slot.Children.FirstOrDefault() is Grid or PosterCard
        ? (FrameworkElement)slot.Children[0] : null;

    private static ScrollViewer? DiscoveryScroller(UIElement shell) =>
        ((StackPanel)shell).Children.OfType<SlicedContent>().FirstOrDefault()?.Children.OfType<CarouselRail>()
            .FirstOrDefault()?.Children.OfType<ScrollViewer>().FirstOrDefault();

    private static bool DiscoveryReady(StackPanel list) => list.Children.Count == DiscoveryRows &&
        list.Children.All(shell => DiscoveryScroller(shell) != null) &&
        list.Children.Take(2).All(shell => DiscoveryScroller(shell)?.Content is ItemsRepeater cards && CardsReady(cards));

    private static bool CardsReady(ItemsRepeater cards) => Enumerable.Range(0, 6)
        .All(index => BuiltCard(cards, index) != null);

    private static IEnumerable<int> RailWindow(ScrollViewer scroll, double cardWidth)
    {
        var cards = (ItemsRepeater)scroll.Content;
        var pitch = cardWidth + ((StackLayout)cards.Layout).Spacing;
        return Enumerable.Range(0, cards.ItemsSourceView.Count).Where(index =>
        {
            var left = index * pitch - scroll.HorizontalOffset;
            return left < scroll.ViewportWidth - 1 && left + cardWidth > 1;
        });
    }

    private static bool RailWindowReady(ScrollViewer scroll, double cardWidth, int expectedIndex)
    {
        if (scroll.ViewportWidth <= 1) return false;
        var cards = (ItemsRepeater)scroll.Content;
        var titles = (IReadOnlyList<RequestMediaResult>)cards.ItemsSource;
        var indices = RailWindow(scroll, cardWidth).ToArray();
        var pitch = cardWidth + ((StackLayout)cards.Layout).Spacing;
        return indices.Contains(expectedIndex) && indices.All(index =>
            cards.TryGetElement(index) is SlicedContent { IsLoaded: true } slot &&
            BuiltCard(slot) is Grid card && card.Children.OfType<Button>().Any(button =>
                button.Tag is RequestDetailNavigation target && target.TmdbId == titles[index].TmdbId &&
                target.MediaType == titles[index].MediaType) &&
            Math.Abs(slot.TransformToVisual(scroll).TransformPoint(default).X -
                (index * pitch - scroll.HorizontalOffset)) < 2);
    }

    private static async Task<double> MeasureAsync(DispatcherQueue dispatcher, string phase, Func<Task> exercise)
    {
        using var stop = new CancellationTokenSource();
        var firstTick = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lastTick = 0L;
        var longestGap = TimeSpan.Zero;
        DateTime longestGapEndUtc = default;
        var samples = 0;
        var settleAt = int.MaxValue;
        void Tick()
        {
            if (stop.IsCancellationRequested) return;
            var now = Stopwatch.GetTimestamp();
            if (samples++ > 0)
            {
                var elapsed = Stopwatch.GetElapsedTime(lastTick, now);
                if (LibraryPerformanceTrace.Enabled && elapsed > longestGap) longestGapEndUtc = DateTime.UtcNow;
                if (elapsed > longestGap) longestGap = elapsed;
            }
            lastTick = now;
            firstTick.TrySetResult();
            if (samples >= settleAt) settled.TrySetResult();
        }

        // Schedule the next sample from a worker even if WinUI is busy.
        // Only the low-priority callback records time, on the UI thread.
        var sampler = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(8));
            while (await timer.WaitForNextTickAsync())
            {
                if (stop.IsCancellationRequested || !dispatcher.TryEnqueue(DispatcherQueuePriority.Low, Tick)) return;
            }
        });
        try
        {
            await firstTick.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await exercise();
            await Task.Delay(80); // Include the first ticks after the work and its queued UI callbacks.
            // A normal-priority continuation can finish while low-priority
            // callbacks are still starved. Measure through their recovery.
            settleAt = samples + 3;
            await settled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            stop.Cancel();
            await sampler;
            Program.Log($"Dispatcher gap [{phase}]: {longestGap.TotalMilliseconds:F1} ms ({samples} samples).");
            if (longestGapEndUtc != default)
                Program.Log($"Dispatcher window [{phase}]: {(longestGapEndUtc - longestGap):O} to {longestGapEndUtc:O}.");
        }
        return longestGap.TotalMilliseconds;
    }

    private static async Task UntilAsync(Func<bool> ready, string state, TimeSpan? timeout = null)
    {
        var started = Stopwatch.GetTimestamp();
        var limit = timeout ?? TimeSpan.FromSeconds(10);
        while (Stopwatch.GetElapsedTime(started) <= limit)
        {
            if (ready()) return;
            await Task.Delay(10);
        }
        throw new TimeoutException($"Timed out waiting for {state}.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Wire : HttpMessageHandler
    {
        private const string Empty = """{"items":[],"sections":[]}""";
        internal TaskCompletionSource MineStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource DiscoveryStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseRequests = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void ResetRequests()
        {
            MineStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            DiscoveryStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ReleaseRequests = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private readonly string _mine = JsonSerializer.Serialize(new
        {
            items = Enumerable.Range(1, 50).Select(id => new { id = $"request-{id}", title = $"Request {id}", status = "approved" })
        });

        private string _discovery = MakeDiscovery();
        internal void UseReplacementDiscovery() => _discovery = MakeDiscovery("Replacement", trimmed: true);
        internal int DiscoverReads;
        internal string? DiscoverScope;
        internal HttpStatusCode DiscoverStatus = HttpStatusCode.OK;
        internal TaskCompletionSource? HoldDiscover;
        internal TaskCompletionSource RetryStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly string _recommendations = JsonSerializer.Serialize(new
        {
            items = Enumerable.Range(1, ForYouRows).Select(row => new
            {
                type = "cluster", title = $"Recommendations {row}", kind = "cluster", key = $"cluster-{row}",
                items = Enumerable.Range(1, 12).Select(id => new { content_id = $"pick-{row}-{id}", type = "movie", title = $"Pick {id}" })
            })
        });

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = Empty;
            switch (path)
            {
                case "/api/v2/requests/status":
                    body = """{"requests_enabled":true,"discover_rows_supported":true,"watchlist_titles_supported":true}""";
                    break;
                case "/api/v2/requests/mine":
                    MineStarted.TrySetResult();
                    await ReleaseRequests.Task.WaitAsync(ct);
                    body = _mine;
                    break;
                case "/api/v2/requests/discover":
                    DiscoveryStarted.TrySetResult();
                    await ReleaseRequests.Task.WaitAsync(ct);
                    body = _discovery;
                    break;
                case "/api/v2/recommendations/taste-profile":
                    body = """{"top_genres":["Drama","Science Fiction","Documentary","Mystery"],"favorite_directors":["Ada Example","Sam Fixture"],"signal_counts":{}}""";
                    break;
                case "/api/v2/recommendations/discover":
                    Interlocked.Increment(ref DiscoverReads);
                    if (HoldDiscover != null)
                    {
                        RetryStarted.TrySetResult();
                        await HoldDiscover.Task.WaitAsync(ct);
                    }
                    body = DiscoverStatus == HttpStatusCode.OK ? _recommendations : """{"title":"Try again later"}""";
                    break;
            }
            using var timing = LibraryPerformanceTrace.Measure(path == "/api/v2/recommendations/discover" ? "fixture-for-you-response" : null);
            var discover = path == "/api/v2/recommendations/discover";
            var result = new HttpResponseMessage(discover ? DiscoverStatus : HttpStatusCode.OK)
                { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            if (discover && DiscoverScope != null) result.Headers.TryAddWithoutValidation("X-Silo-Discover-Scope", DiscoverScope);
            return result;
        }

        private static string MakeDiscovery(string title = "Discovery", bool trimmed = false)
        {
            var rows = Enumerable.Range(1, DiscoveryRows).Select(row => new
            {
                key = $"chart-{row}", title = $"{title} {row}", type = "tmdb_chart", total_results = TitlesPerDiscoveryRow + (trimmed ? 1 : 0),
                results = Enumerable.Range(1, TitlesPerDiscoveryRow).Select(id => new
                {
                    media_type = "movie", tmdb_id = row * 100 + id, title = $"{title} title {id}",
                    year = 2020, vote_average = 7.1, request = new { requestable = true }
                })
            }).ToArray();
            return JsonSerializer.Serialize(new { items = rows, row_order = rows.Select(row => new { row.key, row.title, row.type }) });
        }
    }
}

