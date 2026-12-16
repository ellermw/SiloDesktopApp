using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;

internal static class WatchPartyShelvesNativeFixture
{
    internal static async Task RunAsync(StackPanel parent, bool upgrades = false)
    {
        var field = typeof(SiloPlayer.App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
        var original = (IServiceProvider)field.GetValue(null)!;
        using var handler = new Handler { Upgrades = upgrades }; using var http = new HttpClient(handler);
        var client = new SiloApiClient(http); client.SetBaseUrl("https://party-shelves-fixture.invalid"); client.SetProfile("fixture-host");
        using var services = new FixtureServices(original, client);
        field.SetValue(null, services);
        WatchTogetherRoomPage? room = null;
        try
        {
            room = new WatchTogetherRoomPage { Width = 1280, Height = 720 };
            room.ViewModel.RoomId = "fixture-room"; room.ViewModel.RoomToken = "fixture-proof";
            room.ViewModel.GetType().GetProperty("Capabilities")!.SetValue(room.ViewModel, new WatchTogetherCapabilities
            {
                Allowed = true, State = "available", Picker = true, MemberState = true, PartyUpgrades = upgrades, StagedSelection = true,
            });
            room.ViewModel.Room = new WatchTogetherRoomSnapshot { RoomId = "fixture-room", Phase = "lobby", SelectionMode = "host_pick", SelfCanManageRoom = true };
            Invoke(room, "UpdateRoomUi"); parent.Children.Add(room); room.UpdateLayout(); await Task.Delay(100);
            await (Task)Invoke(room, "RunHostSearchAsync")!;
            if (upgrades)
            {
                await AssertUpgradesAsync(room, handler);
                return;
            }
            var shelves = ((StackPanel)room.FindName("BrowseShelfRows")).Children.OfType<StackPanel>().Select(shelf => ((TextBlock)shelf.Children[0]).Text).ToArray();
            // Shelf titles use the WebUI catalog keys (English: "Continue watching together", "On your watchlists").
            if (!shelves.Contains(SiloPlayer.Core.Localization.AppStrings.Get("web.watchTogether.browse.togetherTitle")) || !shelves.Contains(SiloPlayer.Core.Localization.AppStrings.Get("web.watchTogether.browse.watchlistsTitle")) || !shelves.Contains("Recently added series") || shelves.Contains("Recently added movies"))
                throw new InvalidOperationException("Shared picker or independently successful recent series shelf is lost after movie failure.");
            if (!shelves.Contains("Discovery 1") || shelves.Contains("Discovery 2") || !shelves.Contains("Discovery 3") || !shelves.Contains("Discovery 4") || shelves.Contains("Discovery 5") || handler.PersonalRequests != 0)
                throw new InvalidOperationException("Discovery shelves do not exclude personal rows, cap four, and preserve successful rows after one failure.");
            if (!((TextBlock)room.FindName("SearchEmptyText")).Text.Contains("Some shelves are unavailable"))
                throw new InvalidOperationException("Partial shelf failure has no retry feedback.");
            var nextUp = (System.Collections.IDictionary)typeof(WatchTogetherRoomPage).GetField("_nextUp", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(room)!;
            if (nextUp["continue-series"] is not WatchTogetherPickerNextUp { SeasonNumber: 3 }) throw new InvalidOperationException("Shared next-up season context isn't retained for drilldown.");
            await MediaParityNativeFixture.CaptureAsync(room, "media-party-shelves-partial-failure.png");
            var initialBatches = handler.MemberBatchSizes.Count;
            var revision = (long)typeof(WatchTogetherRoomPage).GetField("_browseRevision", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(room)!;
            await (Task)Invoke(room, "LoadMemberStatesAsync", Enumerable.Range(0, 451).Select(index => "batch-" + index), revision, CancellationToken.None)!;
            if (!handler.MemberBatchSizes.Skip(initialBatches).SequenceEqual(new[] { 200, 200, 51 }))
                throw new InvalidOperationException("Visible member-state classification isn't bounded to batches of 200.");

            var box = (TextBox)room.FindName("HostSearchBox");
            typeof(WatchTogetherRoomPage).GetField("_suppressSearchTextChanged", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(room, true);
            box.Text = "first";
            var first = (Task)Invoke(room, "RunHostSearchAsync")!; await handler.FirstSearchStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            box.Text = "latest"; await (Task)Invoke(room, "RunHostSearchAsync")!; await first;
            var results = ((ItemsRepeater)room.FindName("HostSearchResults")).ItemsSource as IEnumerable<MediaItem>;
            if (results?.Single().ContentId != "latest-result" || !handler.FirstSearchCancelled || handler.SearchLimits.Any(limit => limit != "30"))
                throw new InvalidOperationException("Superseded search isn't cancelled, results are stale, or search exceeds its result bound.");
            Program.Log("PASS: WATCH_PARTY_SHELVES_COMPLETED actual shared progress/watchlists, next-up context, capped nonpersonal discovery, partial failure retention/retry, 200-item member batching and cancelled newest-only search.");
        }
        finally
        {
            if (room != null)
            {
                room.ViewModel.Dispose(); parent.Children.Remove(room);
                // WinUI queues recycled card Unloaded callbacks. Keep the
                // service authority they subscribed through until it drains.
                await Task.Delay(100);
            }
            field.SetValue(null, original);
        }
    }

    private static async Task AssertUpgradesAsync(WatchTogetherRoomPage page, Handler handler)
    {
        T Find<T>(string name) where T : FrameworkElement => (T)page.FindName(name);
        page.UpdateLayout();
        await Task.Delay(100);
        var shelves = Find<StackPanel>("BrowseShelfRows");
        var cardIds = Tree(shelves).OfType<Button>().Where(button => button.Tag is MediaItem)
            .Select(button => ((MediaItem)button.Tag).ContentId).ToHashSet();
        if (handler.PersonalRequests != 2)
            throw new InvalidOperationException($"Expected two private feeds, received {handler.PersonalRequests}.");
        foreach (var expected in new[] { "shared-episode", "personal-ahead", "personal-in-progress" })
            if (!cardIds.Contains(expected))
                throw new InvalidOperationException($"Missing picker card {expected} in {shelves.Children.Count} shelves with {cardIds.Count} cards.");
        if (Tree(shelves).OfType<Button>().Count(button => button.Tag is MediaItem { ContentId: "shared-episode" }) != 1)
            throw new InvalidOperationException("The shared bookmark was repeated in the private row.");
        if (cardIds.Contains("personal-hidden") || cardIds.Contains("continue-series"))
            throw new InvalidOperationException("The picker showed dismissed progress or legacy history.");
        if (!Tree(shelves).OfType<Button>().Any(button => Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(button)
            .EndsWith(" · shared-episode", StringComparison.Ordinal)))
            throw new InvalidOperationException("The shared row has no reachable dismissal action.");
        await MediaParityNativeFixture.CaptureAsync(page, "watch-party-upgrades-picker.png");
        if (handler.Classified.Any(id => id.StartsWith("personal-", StringComparison.Ordinal))) throw new InvalidOperationException("Private Home progress was sent for room member classification.");
        var filter = Find<ComboBox>("ShelfPicker");
        foreach (var (index, expected) in new[] { (1, "discovery-movie-1"), (2, "recent-series"), (3, "shared-episode"), (4, "watchlist-movie"), (5, "recent-series") })
        {
            filter.SelectedIndex = index;
            await (Task)Invoke(page, "RunHostSearchAsync")!;
            page.UpdateLayout();
            var ids = Tree(shelves).OfType<Button>().Select(button => button.Tag).OfType<MediaItem>().Select(item => item.ContentId).ToList();
            if (!ids.Contains(expected) || ids.Any(id => id.StartsWith("personal-")) || handler.PersonalRequests != 2)
                throw new InvalidOperationException($"Filter {index} lost its row or loaded private history.");
        }
        handler.EmptyTogether = true;
        filter.SelectedIndex = 3;
        await (Task)Invoke(page, "RunHostSearchAsync")!;
        if (shelves.Children.Count != 0 || Find<FrameworkElement>("SearchEmptyState").Visibility != Visibility.Visible)
            throw new InvalidOperationException("Private history replaced the empty Together state.");
        handler.EmptyTogether = false;
        filter.SelectedIndex = 0;
        await (Task)Invoke(page, "RunHostSearchAsync")!;

        var room = page.ViewModel.Room!;
        room.Members = [new() { UserId = 1, ProfileId = "a", DisplayName = "Host", Connected = true },
            new() { UserId = 2, ProfileId = "b", DisplayName = "Guest", Connected = true }];
        var episode = new MediaItem
        {
            ContentId = "shared-episode", Type = "episode", Title = "Episode", SeriesId = "show", SeasonNumber = 1, EpisodeNumber = 4,
            Overview = "Spoiler", PosterIsEpisodeStill = true, BackdropIsEpisodeStill = true,
            PosterUrl = "https://party-shelves-fixture.invalid/poster.jpg", BackdropUrl = "https://party-shelves-fixture.invalid/backdrop.jpg",
        };
        await SiloPlayer.App.Services.GetRequiredService<EpisodeSpoilerPreferences>().EnsureLoadedAsync();
        await (Task)Invoke(page, "SelectBrowseItemAsync", episode, null)!;
        if (Find<Border>("CandidateSpotlight").Visibility != Visibility.Visible)
            throw new InvalidOperationException("A shared episode card did not open the reachable candidate stage.");
        if (Find<TextBlock>("CandidateOverview").Text.Length != 0 || Find<Image>("CandidatePoster").Source != null || Find<Image>("CandidateBackdrop").Source != null)
            throw new InvalidOperationException("An unseen episode exposed a protected description or still.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!Find<Button>("CandidatePlayBtn").IsEnabled) await Task.Delay(10, deadline.Token);
        var direct = Find<TextBlock>("CandidateMemberState").Text;
        if (!handler.Classified.Contains("prior")) throw new InvalidOperationException("The direct episode skipped earlier member state.");
        episode.UserState = new() { Played = true };
        await (Task)Invoke(page, "SelectBrowseItemAsync", episode, null)!;
        if (Find<TextBlock>("CandidateOverview").Text != episode.Overview || Find<Image>("CandidatePoster").Source == null || Find<Image>("CandidateBackdrop").Source == null)
            throw new InvalidOperationException("A watched episode was still protected.");
        await (Task)Invoke(page, "SelectBrowseItemAsync", new MediaItem { ContentId = "show", Type = "series", Title = "Show" }, 1)!;
        var rows = (IEnumerable<MediaItem>)Find<ItemsRepeater>("DrillDownItems").ItemsSource;
        Invoke(page, "ShowSeriesEpisodePick", rows.Single(row => row.ContentId == episode.ContentId));
        while (!Find<Button>("PickerConfirmButton").IsEnabled) await Task.Delay(10, deadline.Token);
        var warning = Find<TextBlock>("PickerPickRisk").Text;
        if (!warning.Contains("Guest") || !direct.Contains(warning))
            throw new InvalidOperationException("The direct episode did not show the season picker's mixed-member warning.");
        await (Task)Invoke(page, "RunHostSearchAsync")!;

        room.RoomId = page.ViewModel.RoomId!;
        room.SelectedContentId = "shared-episode";
        room.ResumePositionSeconds = 90;
        room.GuestControlPolicy = "guest_play_pause";
        page.ViewModel.ConnectionState = "connected";
        Invoke(page, "UpdateRoomUi");
        if (Find<Button>("ResumeStagedButton").Visibility != Visibility.Visible ||
            Find<Button>("PartyHostOnlyButton").Visibility != Visibility.Visible || Find<ToggleSwitch>("PartyShareControls").IsOn)
            throw new InvalidOperationException("Mounted lobby did not expose shared resume and the migrated pause-only policy.");
        room.Phase = "playing";
        room.UpNext = new("transition", DateTimeOffset.UtcNow.AddSeconds(8), 1, 2);
        Invoke(page, "UpdateRoomUi");
        if (Find<StackPanel>("PartyCountdownPanel").Visibility != Visibility.Visible || !Find<Button>("PartyPlayNow").IsEnabled ||
            Find<ProgressBar>("PartyCountdownReadiness").Value != .5)
            throw new InvalidOperationException("Mounted host countdown did not show readiness and Play now.");
        room.UpNext = room.UpNext with { StartsAt = DateTimeOffset.UtcNow.AddSeconds(-1) };
        Invoke(page, "UpdateRoomUi");
        if (Find<Button>("PartyPlayNow").IsEnabled || !Find<Button>("PartyCancelNext").IsEnabled)
            throw new InvalidOperationException("At zero the mounted countdown still allowed Play now or lost Cancel.");
        await MediaParityNativeFixture.CaptureAsync(page, "watch-party-upgrades-countdown.png");
        room.SelfCanManageRoom = false;
        Invoke(page, "UpdateRoomUi");
        if (Find<Button>("PartyCancelNext").Visibility != Visibility.Collapsed || Find<ToggleSwitch>("PartyAutoAdvance").Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("The mounted guest view exposes host transition or options controls.");
        var detail = new ItemDetailPage();
        detail.ViewModel.Episodes.Add(new()
        {
            ContentId = "first", SeasonNumber = 1, EpisodeNumber = 2, EpisodeNumberEnd = 3,
            SpannedEpisodes = [new() { ContentId = "folded", EpisodeNumber = 3 }],
        });
        foreach (var id in new[] { "first", "folded" })
        {
            var selected = new SiloPlayer.Core.Models.Catalog.MediaItemDetail
            {
                Type = "episode", ContentId = id, SeriesTitle = "Show", SeasonNumber = 1, EpisodeNumber = id == "first" ? 2 : 3,
            };
            var subtitle = await (Task<string?>)Invoke(detail, "PartySuggestionSubtitleAsync", selected, id)!;
            await SiloPlayer.App.Services.GetRequiredService<PlaybackApi>().CreateWatchTogetherSuggestionAsync(
                room.RoomId, page.ViewModel.RoomToken!, id, "episode", "Double episode", subtitle);
            if (handler.Suggestion.GetProperty("content_id").GetString() != id || handler.Suggestion.GetProperty("subtitle").GetString() != "Show · S1 E2–E3")
                throw new InvalidOperationException("A party suggestion lost the canonical episode range.");
        }
        Program.Log("PASS: mounted Watch Party upgraded picker, private progress, bookmark resume, migrated policy and host/guest countdown.");
    }

    private static IEnumerable<DependencyObject> Tree(DependencyObject root)
    {
        yield return root;
        for (var i = 0; i < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var item in Tree(Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i))) yield return item;
    }
    private static object? Invoke(object target, string name, params object?[] args) => target.GetType().GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(target, args);
    private sealed class FixtureServices(IServiceProvider original, SiloApiClient client) : IServiceProvider, IDisposable
    {
        private readonly PlaybackApi _api = new(client);
        private readonly EpisodeSpoilerPreferences _spoilers = new(new SettingsApi(client));
        public object? GetService(Type type) => type == typeof(EpisodeSpoilerPreferences) ? _spoilers : type == typeof(PlaybackApi) ? _api : type == typeof(CatalogApi) ? new CatalogApi(client) : type == typeof(HomeApi) ? new HomeApi(client) : type == typeof(SiloApiClient) ? client : type == typeof(WatchTogetherRoomViewModel) ? new WatchTogetherRoomViewModel(_api, client) : original.GetService(type);
        public void Dispose() => _spoilers.Dispose();
    }
    private sealed class Handler : HttpMessageHandler
    {
        internal readonly List<int> MemberBatchSizes = [];
        internal readonly List<string> SearchLimits = [];
        internal readonly TaskCompletionSource FirstSearchStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool FirstSearchCancelled; internal int PersonalRequests;
        internal bool Upgrades;
        internal bool EmptyTogether;
        internal JsonElement Suggestion;
        internal readonly List<string> Classified = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!; var path = uri.AbsolutePath;
            if (path.EndsWith("/suggestions"))
            {
                if (request.Method == HttpMethod.Get) return Reply(new { items = Array.Empty<object>() });
                Suggestion = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(ct));
                return Reply(new { suggestion_id = Suggestion.GetProperty("suggestion_id").GetString() });
            }
            if (path == "/api/v2/settings/contract/capabilities") return Reply(new { api_version = 1, manifest_revision = 17, supports_batched_effective = true });
            if (path == "/api/v2/settings/values/effective") return Reply(new { items = new[] {
                new { key = "catalog.hide_unwatched_episode_images", value = true },
                new { key = "catalog.hide_unwatched_episode_overviews", value = true } } });
            if (path == "/api/v2/catalog/series/show/seasons") return Reply(new { items = new[] { new { season_number = 1 } } });
            if (path == "/api/v2/catalog/series/show/seasons/1/episodes") return Reply(new { items = new[] { 3, 4 }.Select(number => new
            {
                content_id = number == 3 ? "prior" : "shared-episode", season_number = 1, episode_number = number,
                title = "Episode " + number, files = new[] { new { file_id = number } },
            }) });
            if (path.EndsWith("/picker")) return Reply(new WatchTogetherPickerResponse
            {
                ContinueTogether = [new() { Item = Item("continue-series", "series"), NextUp = new() { ContentId = "continue-episode", SeasonNumber = 3, EpisodeNumber = 4 } }],
                SharedHistory = EmptyTogether ? [] : Upgrades ? [new() { Item = Item("shared-episode", "episode"), ResumePositionSeconds = 90 }] : null,
                HiddenPersonal = Upgrades ? ["personal-hidden"] : [],
                WatchlistUnion = [new() { Item = Item("watchlist-movie", "movie") }]
            });
            if (path.EndsWith("/member-state"))
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var ids = body.RootElement.GetProperty("content_ids").EnumerateArray().Select(id => id.GetString()!).ToArray(); MemberBatchSizes.Add(ids.Length);
                Classified.AddRange(ids);
                return Reply(new WatchTogetherMemberStateResponse { Items = ids.Select(id => new WatchTogetherItemMemberState
                {
                    ContentId = id, Members = id == "prior" ? [new() { UserId = 1, ProfileId = "a", State = "watched" },
                        new() { UserId = 2, ProfileId = "b", State = "unseen" }] : [],
                }).ToList() });
            }
            if (path.EndsWith("/home/layout")) return Reply(new HomeLayoutResponse
            {
                Sections = new[]
                {
                    new HomeSection { Id = "personal", SectionType = Upgrades ? "continue_watching" : "recommended_for_you" },
                    new HomeSection { Id = "personal-progress", SectionType = "in_progress" },
                    new HomeSection { Id = "personal-skipped", SectionType = "next_up" },
                }.Concat(Enumerable.Range(1, 5).Select(index => new HomeSection
                    { Id = "discovery-" + index, SectionType = "popular", Title = "Discovery " + index })).ToList(),
            });
            if (path.Contains("/home/sections/"))
            {
                if (path.Contains("personal"))
                {
                    Interlocked.Increment(ref PersonalRequests);
                    if (path.Contains("personal-progress"))
                        return Reply(new { title = "In progress", items = new[] { Item("personal-in-progress", "movie") } });
                    var matching = Item("shared-episode", "episode"); matching.PositionSeconds = 90;
                    return Reply(new { title = "Continue watching", items = new[] { matching, Item("personal-ahead", "episode"), Item("personal-hidden", "movie") } });
                }
                var index = path.Split('/')[5].Split('-').Last();
                if (index == "2") return Failure();
                return Reply(new { title = "Discovery " + index, items = new[] { Item("discovery-movie-" + index, "movie") } });
            }
            if (path.StartsWith("/api/v2/catalog/items/")) return Reply(Item("shared-episode", "episode"));
            if (path == "/api/v2/catalog")
            {
                var query = new Windows.Foundation.WwwFormUrlDecoder(uri.Query);
                string? Value(string name) => query.FirstOrDefault(pair => pair.Name == name)?.Value;
                if (Value("q") is { } search)
                {
                    SearchLimits.Add(Value("limit")!);
                    if (search == "first")
                    {
                        FirstSearchStarted.TrySetResult();
                        try { await Task.Delay(Timeout.Infinite, ct); }
                        catch (OperationCanceledException) { FirstSearchCancelled = true; throw; }
                    }
                    return Reply(new { items = new[] { Item("latest-result", "movie") } });
                }
                if (Value("type") == "movie") return Failure();
                return Reply(new { items = new[] { Item("recent-series", "series") } });
            }
            throw new InvalidOperationException("Unexpected isolated shelves route " + path);
        }
        private static MediaItem Item(string id, string type) => new() { ContentId = id, Type = type, Title = id };
        private static HttpResponseMessage Reply(object body) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower }), Encoding.UTF8, "application/json") };
        private static HttpResponseMessage Failure() => new(HttpStatusCode.BadGateway) { Content = new StringContent("{\"title\":\"Fixture shelf unavailable\"}", Encoding.UTF8, "application/problem+json") };
    }
}
