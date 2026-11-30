using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;

internal static class RequestsForYouStallNativeFixture
{
    private const int DiscoveryRows = 10;
    private const int TitlesPerDiscoveryRow = 24;
    private const int ForYouRows = 4;
    private const double ForegroundGapLimitMs = 65;
    private const double GapLimitMs = 180;

    internal static async Task RunAsync(StackPanel parent)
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

            var cachedRequests = await MeasureAsync(frame.DispatcherQueue, "cached Requests return", async () =>
            {
                navigation.Navigate<RequestsPage>();
                Require(ReferenceEquals(frame.Content, requestsPage), "The Frame must reuse the cached Requests page.");
                await UntilAsync(() => requestsPage.IsLoaded && discovery.Children.Count == DiscoveryRows, "retained Requests discovery");
                await UntilAsync(() => DiscoveryReady(discovery), "retained Requests viewport cards");
            });
            await MediaParityNativeFixture.CaptureAsync(requestsPage, "requests-at-rest.png");
            var firstRail = DiscoveryScroller(discovery.Children[0])!;
            var firstCards = (ItemsRepeater)firstRail.Content;
            Require(firstCards.ItemsSourceView.Count == TitlesPerDiscoveryRow && firstCards.TryGetElement(TitlesPerDiscoveryRow - 1) == null,
                "Requests must retain every title and keep its distant cards virtualized.");
            Require(firstRail.ChangeView(firstRail.ScrollableWidth, null, null, true), "Requests discovery rail must be horizontally scrollable.");
            await UntilAsync(() => firstCards.TryGetElement(TitlesPerDiscoveryRow - 1) is SlicedContent { Children.Count: 1 },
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
            var phases = new[] { ("Home to Requests", homeToRequests), ("cold For You", coldForYou),
                ("cached Requests", cachedRequests), ("mounted Requests", mountedRequests) };
            var slowPhases = phases.Where(phase => phase.Item2 >= ForegroundGapLimitMs).Select(phase => $"{phase.Item1} {phase.Item2:F1} ms").ToArray();
            Require(slowPhases.Length == 0, $"Dispatcher gaps exceeded {ForegroundGapLimitMs:F0} ms: {string.Join(", ", slowPhases)}.");
            Require(gap < GapLimitMs, $"Late Requests responses interrupted the For You dispatcher for {gap:F1} ms (limit {GapLimitMs:F0} ms).");
            Program.Log("PASS: late Requests responses leave For You responsive and the cached pages retain their content.");
        }
        finally
        {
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

    private static ScrollViewer? DiscoveryScroller(UIElement shell) =>
        ((StackPanel)shell).Children.OfType<SlicedContent>().FirstOrDefault()?.Children.OfType<CarouselRail>()
            .FirstOrDefault()?.Children.OfType<ScrollViewer>().FirstOrDefault();

    private static bool DiscoveryReady(StackPanel list) => list.Children.Count == DiscoveryRows &&
        list.Children.All(shell => DiscoveryScroller(shell) != null) &&
        list.Children.Take(2).All(shell => DiscoveryScroller(shell)?.Content is ItemsRepeater cards && CardsReady(cards));

    private static bool CardsReady(ItemsRepeater cards) => Enumerable.Range(0, 6)
        .All(index => cards.TryGetElement(index) is SlicedContent { Children.Count: 1 });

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

    private static async Task UntilAsync(Func<bool> ready, string state)
    {
        var started = Stopwatch.GetTimestamp();
        while (!ready())
        {
            if (Stopwatch.GetElapsedTime(started) > TimeSpan.FromSeconds(10))
                throw new TimeoutException($"Timed out waiting for {state}.");
            await Task.Delay(10);
        }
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

        private readonly string _discovery = MakeDiscovery();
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
                case "/api/v2/recommendations/discover":
                    body = _recommendations;
                    break;
            }
            using var timing = LibraryPerformanceTrace.Measure(path == "/api/v2/recommendations/discover" ? "fixture-for-you-response" : null);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }

        private static string MakeDiscovery()
        {
            var rows = Enumerable.Range(1, DiscoveryRows).Select(row => new
            {
                key = $"chart-{row}", title = $"Discovery {row}", type = "tmdb_chart",
                results = Enumerable.Range(1, TitlesPerDiscoveryRow).Select(id => new
                {
                    media_type = "movie", tmdb_id = row * 100 + id, title = $"Discovery title {id}",
                    year = 2020, vote_average = 7.1, request = new { requestable = true }
                })
            }).ToArray();
            return JsonSerializer.Serialize(new { items = rows, row_order = rows.Select(row => new { row.key, row.title, row.type }) });
        }
    }
}
