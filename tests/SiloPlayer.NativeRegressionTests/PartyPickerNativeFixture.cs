using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;

internal static class PartyPickerNativeFixture
{
    internal static async Task RunAsync(StackPanel parent)
    {
        var servicesField = typeof(SiloPlayer.App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
        var original = (IServiceProvider)servicesField.GetValue(null)!;
        using var handler = new Handler(); using var http = new HttpClient(handler);
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://party-picker-fixture.invalid"); client.SetProfile("fixture-host");
        servicesField.SetValue(null, new FixtureServices(original, client));
        WatchTogetherRoomPage? page = null;
        try
        {
            page = new WatchTogetherRoomPage { Width = 1280, Height = 720 };
            page.ViewModel.RoomId = "fixture-room"; page.ViewModel.RoomToken = "fixture-proof";
            page.ViewModel.GetType().GetProperty("Capabilities")!.SetValue(page.ViewModel,
                new WatchTogetherCapabilities { Allowed = true, State = "available", Picker = true, MemberState = true });
            page.ViewModel.Room = new WatchTogetherRoomSnapshot
                { Phase = "lobby", SelectionMode = "host_pick", SelfCanManageRoom = true, Members = Handler.Members.ToList() };
            Invoke(page, "UpdateRoomUi"); parent.Children.Add(page); page.UpdateLayout(); await Task.Delay(100);

            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "episode-air-date-party")
            {
                await CheckEpisodeRange(page);
                await CheckEpisodeDates(page, handler);
                await CheckGutters(page);
                return;
            }

            // A next-up value for this same series must only apply to its shared
            // shelf selection, never to an ordinary search/recent selection.
            var cache = (System.Collections.IDictionary)Field(page, "_nextUp")!;
            cache["resume-series"] = new WatchTogetherPickerNextUp { SeasonNumber = 1 };
            handler.HoldDetail("resume-series");
            var selection = Select(page, "resume-series");
            await handler.DetailStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var loading = Named<StackPanel>(page, "DrillDownLoading");
            if (loading.Visibility != Visibility.Visible || loading.Children.OfType<Border>().Count(border => border.Height == 80) != 5
                || Named<TextBlock>(page, "DrillDownEmptyText").Visibility != Visibility.Collapsed || handler.EpisodeRoutes.Count != 0)
                throw new InvalidOperationException("Fresh detail did not retain five 80px pending rows before choosing a season.");
            await MediaParityNativeFixture.CaptureAsync(page, "media-party-picker-pending-1280.png");
            handler.ReleaseDetail.TrySetResult(); await selection;
            var items = Items(page);
            if (handler.EpisodeRoutes.Last() != ("resume-series", 6) || !items.Select(item => item.ContentId).SequenceEqual(new[] { "resume-series-first", "resume-series-pick" })
                || items[1].Title != "Second episode" || items[1].SeasonNumber != 6 || items[1].EpisodeNumber != 2
                || items[1].SeriesTitle != "resume-series" || items[1].Runtime != 27
                || Named<ItemsRepeater>(page, "DrillDownItems").Layout is not StackLayout { Orientation: Orientation.Vertical, Spacing: 4 })
                throw new InvalidOperationException("Resume season, file eligibility, original title/episode context or vertical row geometry differs from the picker contract.");
            if (!Named<TextBlock>(page, "DrillDownSubtitle").Text.Contains("Next up for 1 of you"))
                throw new InvalidOperationException("Room next-up does not claim each member at their earliest unfinished episode.");
            page.UpdateLayout(); await Task.Delay(100);
            if (Named<TextBlock>(page, "PickerSeriesTitle").Text != "resume-series"
                || Named<TextBlock>(page, "PickerSeriesMeta").Text != "2024 · TV-14 · Comedy, Drama · 2 seasons"
                || Named<TextBlock>(page, "PickerSeriesOverview").Text != "Fresh series overview"
                || Named<StackPanel>(page, "PickerSeasons").Children.Count != 3
                || Named<StackPanel>(page, "PickerSeasons").Orientation != Orientation.Vertical
                || Named<ScrollViewer>(page, "PickerEpisodeScroll").MaxHeight >= Named<Grid>(page, "DrillDownPanel").MaxHeight)
                throw new InvalidOperationException("Series metadata, persistent season rail or bounded episode scroll is missing.");
            var nextCaptions = (Dictionary<string, TextBlock>)Field(page, "_pickerNextCaptions")!;
            if (!nextCaptions.TryGetValue("resume-series-first", out var caption) || caption.Visibility != Visibility.Visible || caption.Text != "NEXT UP FOR 1 OF YOU")
                throw new InvalidOperationException("Next up was not presented on its actual episode row.");
            Invoke(page, "ShowSeriesEpisodePick", items[1]);
            await (Task)Invoke(page, "LoadCandidateMemberStateAsync", items[1])!;
            // The warning now uses the keyed WebUI spoiler sentence (web.watchTogether.series.spoilerRisk).
            if (!Named<TextBlock>(page, "CandidateMemberState").Text.Contains("Guest hasn't seen E1. Heads up.")
                || Named<TextBlock>(page, "CandidateMeta").Text != "resume-series · S6 E2")
                throw new InvalidOperationException("An earlier partially watched episode did not produce the correct identity-aware warning and candidate breadcrumb.");
            if (Named<Grid>(page, "DrillDownPanel").Visibility != Visibility.Visible || Named<Border>(page, "CandidateSpotlight").Visibility != Visibility.Collapsed
                || Named<Grid>(page, "PickerConfirmation").Visibility != Visibility.Visible
                || Named<TextBlock>(page, "PickerPickTitle").Text != "S6 E2 “Second episode”"
                || Named<TextBlock>(page, "PickerPickRisk").Text != "Guest hasn't seen E1. Heads up."
                || !Named<Button>(page, "PickerConfirmButton").IsEnabled)
                throw new InvalidOperationException("Series pick left the panel or omitted its inline confirmation and earlier-episode warning.");
            await MediaParityNativeFixture.CaptureAsync(page, "media-party-picker-confirm-1280.png");
            page.Width = 500; page.UpdateLayout(); await Task.Delay(100);
            if (Named<StackPanel>(page, "PickerSeasons").Orientation != Orientation.Horizontal
                || Named<Border>(page, "PickerSeriesPosterBorder").Width != 64
                || Named<TextBlock>(page, "PickerDotsLegend").Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Narrow series picker did not use season chips, its small poster and compact legend.");
            await MediaParityNativeFixture.CaptureAsync(page, "media-party-picker-confirm-500.png");
            page.Width = 1280; page.UpdateLayout();

            handler.AllWatched = true;
            await (Task)Invoke(page, "RefreshPickerMembersAsync")!;
            if (!ReferenceEquals(Named<Button>(page, "CandidatePlayBtn").Tag, items[1])
                || Named<Grid>(page, "PickerConfirmation").Visibility != Visibility.Visible
                || (bool)Field(page, "_candidateSpoilerRisk")!)
                throw new InvalidOperationException("Membership refresh cleared the selected candidate or retained obsolete earlier-episode risk.");
            handler.AllWatched = false;

            await Select(page, "resume-series", 1);
            if (handler.EpisodeRoutes.Last() != ("resume-series", 1) || Items(page).Any(item => item.SeasonNumber != 1))
                throw new InvalidOperationException("An explicit shared-shelf season did not win the fresh resume target.");
            await Select(page, "failed-detail");
            if (handler.EpisodeRoutes.Last() != ("failed-detail", 1))
                throw new InvalidOperationException("Optional detail failure did not fall back to the first regular season.");
            await CheckSeasonRowLocalization(page);

            // Episode rows can be clicked before their earlier-episode batch
            // returns. The action stays disabled until that evidence arrives.
            handler.HoldMembers();
            selection = Select(page, "member-pending");
            await handler.MembersStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            items = Items(page); Invoke(page, "ShowSeriesEpisodePick", items[1]);
            if (Named<Button>(page, "CandidatePlayBtn").IsEnabled || Named<Button>(page, "PickerConfirmButton").IsEnabled)
                throw new InvalidOperationException("Candidate confirmation became enabled while earlier-episode member state was pending.");
            handler.ReleaseMembers.TrySetResult(); await selection;
            await (Task)Invoke(page, "LoadCandidateMemberStateAsync", items[1])!;
            if (!Named<Button>(page, "CandidatePlayBtn").IsEnabled || !(bool)Field(page, "_candidateSpoilerRisk")!)
                throw new InvalidOperationException("Resolved member evidence did not restore confirmation and the earlier-episode warning.");

            await Select(page, "long-series");
            page.UpdateLayout(); await Task.Delay(250);
            Invoke(page, "UpdatePickerNextUp"); page.UpdateLayout(); await Task.Delay(100);
            if (Named<ScrollViewer>(page, "PickerEpisodeScroll").VerticalOffset <= 0
                || (string?)Field(page, "_pickerScrolledNextId") != "long-series-30")
                throw new InvalidOperationException("A long season did not center the room's next-up episode in the bounded inner scroll.");
            await CheckLocalizedSuggestions(page, handler);

            handler.HoldDetail("superseded");
            var stale = Select(page, "superseded"); await handler.DetailStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Select(page, "latest"); handler.ReleaseDetail.TrySetResult(); await stale;
            if (Items(page).Any(item => item.SeriesId != "latest"))
                throw new InvalidOperationException("A superseded series detail repainted the latest picker.");
            handler.HoldDetail("old-authority");
            stale = Select(page, "old-authority"); await handler.DetailStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            client.SetProfile("fixture-other-profile"); page.ViewModel.RoomId = "fixture-other-room"; page.ViewModel.RoomToken = "fixture-other-proof";
            await Select(page, "new-authority"); handler.ReleaseDetail.TrySetResult(); await stale;
            if (Items(page).Any(item => item.SeriesId != "new-authority"))
                throw new InvalidOperationException("Old profile/room evidence repainted the new picker authority.");
            await MediaParityNativeFixture.CaptureAsync(page, "media-party-picker-resolved-1280.png");
            Program.Log("PASS: WATCH_PARTY_PICKER_COMPLETED fresh pending/resume, explicit shelf season, optional detail fallback, playable vertical rows, identity-aware earlier risk/next-up, pending action, selected-member refresh and stale series/profile/room authority.");
        }
        finally
        {
            handler.ReleaseDetail.TrySetResult(); handler.ReleaseMembers.TrySetResult();
            if (page != null) { page.ViewModel.Dispose(); parent.Children.Remove(page); await Task.Delay(100); }
            servicesField.SetValue(null, original);
        }
    }

    private static async Task CheckSeasonRowLocalization(WatchTogetherRoomPage page)
    {
        page.UpdateLayout(); await Task.Delay(100);
        // Model a pooled title that gets a new binding but no second Loaded, even if WinUI allocates fresh rows.
        var reused = new TextBlock { Tag = Items(page)[0] };
        Invoke(page, "EpisodeTitle_Loaded", reused, new RoutedEventArgs());
        await (Task)Invoke(page, "ShowEpisodesAsync", new MediaItem { Type = "season", Year = 6 })!;
        page.UpdateLayout(); await Task.Delay(100);
        var episode = Items(page)[1];
        var rows = Named<ItemsRepeater>(page, "DrillDownItems");
        var title = (TextBlock)((FrameworkElement)rows.TryGetElement(1)).FindName("EpisodeRowTitle");
        reused.Tag = episode;
        reused.Text = EpisodeLabels.Name(episode.EpisodeNumber, episode.Title);
        if (episode.SeasonNumber != 6 || title.Text != "Episode 2" || reused.Text != title.Text)
            throw new InvalidOperationException("The new season did not show its untitled episode in English.");

        var locales = LocaleService.Shared;
        var before = locales.Current;
        try
        {
            locales.Apply(locales.Create(AppLocaleResolution.Resolve("ja", ["en-US"], "en-US")));
            await Task.Delay(150); page.UpdateLayout();
            var translated = EpisodeLabels.Name(2, null);
            if (translated == "Episode 2" || title.Text != translated || reused.Text != translated)
                throw new InvalidOperationException("Picker titles reused across seasons did not follow the interface language.");
        }
        finally { locales.Apply(locales.Create(before.Resolution)); }
    }

    private static async Task CheckLocalizedSuggestions(WatchTogetherRoomPage page, Handler handler)
    {
        var locales = LocaleService.Shared;
        var before = locales.Current;
        var room = page.ViewModel.Room!;
        var mode = room.SelectionMode;
        var items = Items(page);
        var rows = Named<ItemsRepeater>(page, "DrillDownItems");
        var scroll = Named<ScrollViewer>(page, "PickerEpisodeScroll");
        var button = Named<Button>(page, "CandidatePlayBtn");
        var heading = Named<TextBlock>(page, "CandidateTitle");
        TextBlock RowTitle(int index) => (TextBlock)((FrameworkElement)rows.TryGetElement(index)).FindName("EpisodeRowTitle");
        async Task Suggest(MediaItem item)
        {
            handler.SuggestionTitle = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Invoke(page, "CandidatePlay_Click", button, new RoutedEventArgs());
            var sent = await handler.SuggestionTitle.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (sent != item.Title || sent == EpisodeLabels.Name(item.EpisodeNumber, item.Title))
                throw new InvalidOperationException("A translated heading was sent as the shared suggestion title.");
            for (var i = 0; i < 200 && page.ViewModel.IsBusy; i++) await Task.Delay(20);
        }
        try
        {
            room.SelectionMode = "vote";
            var picked = items[^1];
            Invoke(page, "ShowSeriesEpisodePick", picked);
            await (Task)Invoke(page, "LoadCandidateMemberStateAsync", picked)!;
            page.UpdateLayout(); await Task.Delay(150);
            var row = RowTitle(items.Count - 1);
            var offset = scroll.VerticalOffset;
            locales.Apply(locales.Create(AppLocaleResolution.Resolve("ja", ["en-US"], "en-US")));
            await Task.Delay(150); page.UpdateLayout();
            var translated = EpisodeLabels.Name(picked.EpisodeNumber, picked.Title);
            if (translated == picked.Title || row.Text != translated || heading.Text != translated
                || !ReferenceEquals(button.Tag, picked) || Math.Abs(scroll.VerticalOffset - offset) > 1)
                throw new InvalidOperationException("Retained picker labels, selection or scroll position did not survive translation.");
            scroll.ChangeView(null, 0, null, true); await Task.Delay(150); page.UpdateLayout();
            if (RowTitle(1).Text != EpisodeLabels.Name(2, null))
                throw new InvalidOperationException("Recycled picker row did not use the current episode and language.");
            await Suggest(picked);
            var direct = items[1];
            Invoke(page, "ShowCandidateSpotlight", direct);
            await (Task)Invoke(page, "LoadCandidateMemberStateAsync", direct)!;
            if (heading.Text != EpisodeLabels.Name(2, null)) throw new InvalidOperationException("Spotlight title did not translate.");
            await Suggest(direct);
        }
        finally
        {
            room.SelectionMode = mode;
            locales.Apply(locales.Create(before.Resolution));
        }
    }

    private static async Task CheckEpisodeDates(WatchTogetherRoomPage page, Handler handler)
    {
        SiloPlayer.App.Services.GetRequiredService<SettingsService>().Load().UiDateFormat = "YYYY-MM-DD";
        await Select(page, "resume-series");
        var numbered = Items(page)[1];
        Invoke(page, "ShowSeriesEpisodePick", numbered);
        if (Named<TextBlock>(page, "PickerPickTitle").Text != "S6 E2 “Second episode”")
            throw new InvalidOperationException("The numbered picker confirmation changed.");

        await Select(page, "sports");
        var dated = Items(page)[1];
        if (dated.EpisodeLabels != "air_date" || dated.AirDate != "2026-11-20")
            throw new InvalidOperationException("Picker lost the label mode read from series detail or episode air date.");
        // Use the production Loaded binder on a realized row label's input.
        var rowLabel = new TextBlock { Tag = dated };
        Invoke(page, "EpisodeNumber_Loaded", rowLabel, new RoutedEventArgs());
        if (rowLabel.Text != "2026-11-20")
            throw new InvalidOperationException("Picker row still shows a synthetic episode number.");
        Invoke(page, "ShowSeriesEpisodePick", dated);
        await (Task)Invoke(page, "LoadCandidateMemberStateAsync", dated)!;
        if (Named<TextBlock>(page, "PickerPickTitle").Text != "2026-11-20 •\u00a0Second episode"
            || Named<TextBlock>(page, "CandidateMeta").Text != "sports · 2026-11-20")
            throw new InvalidOperationException("The picker confirmation did not use the viewer's date format.");
        await MediaParityNativeFixture.CaptureAsync(page, "episode-air-date-party-picker.png");

        page.ViewModel.Room!.SelectionMode = "vote";
        Invoke(page, "CandidatePlay_Click", Named<Button>(page, "CandidatePlayBtn"), new RoutedEventArgs());
        var payload = await handler.SuggestionSubtitle.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (payload != "sports · Nov 20, 2026")
            throw new InvalidOperationException("The party suggestion did not send an English date.");
        Program.Log("PASS: numbered and dated Watch Together picker rows, confirmation, and English suggestion subtitle.");
    }

    private static async Task CheckEpisodeRange(WatchTogetherRoomPage page)
    {
        await Select(page, "multi-episode");
        var row = Items(page).Single();
        Invoke(page, "ShowSeriesEpisodePick", row);
        await (Task)Invoke(page, "LoadCandidateMemberStateAsync", row)!;
        var number = new TextBlock { Tag = row };
        Invoke(page, "EpisodeNumber_Loaded", number, new RoutedEventArgs());
        if (number.Text != "E4–5" || Named<TextBlock>(page, "PickerPickTitle").Text != "S6 E4–E5 “The Observatory”" ||
            Named<TextBlock>(page, "CandidateMeta").Text != "multi-episode · S6 E4–E5")
            throw new InvalidOperationException("The Watch Together picker lost the episode range on the row or confirmation.");

        var originalWidth = page.Width;
        try
        {
            foreach (var width in new[] { 1440, 480 })
            {
                page.Width = width;
                page.UpdateLayout();
                await Task.Delay(150);
                Named<Button>(page, "PickerConfirmButton").StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
                await MediaParityNativeFixture.CaptureAsync(page, $"multi-episode-party-picker-{width}.png");
            }
        }
        finally
        {
            page.Width = originalWidth;
            page.UpdateLayout();
        }
        Program.Log("PASS: Watch Together picker range and confirmation at 1440px and 480px.");
    }

    // Scrollbar gutter: the episode list, the rail's activity list and the narrow People/Activity sheet each fit short content with no
    // gutter and scroll long content with their rows clear of the bar, at default and Extra Large text.
    private static async Task CheckGutters(WatchTogetherRoomPage page)
    {
        await Select(page, "resume-series"); page.UpdateLayout(); await Task.Delay(250);
        ScrollbarGutterSurfaces.Fits(Named<ScrollViewer>(page, "PickerEpisodeScroll"), 8, "Watch Together episode list, two episodes");
        await Select(page, "long-series"); page.UpdateLayout(); await Task.Delay(250);
        await ScrollbarGutterSurfaces.OverflowAsync(() => Named<ScrollViewer>(page, "PickerEpisodeScroll"), Named<ScrollViewer>(page, "PickerEpisodeScroll"),
            "Watch Together episode list, thirty episodes", page, "gutter-party-episodes");

        async Task<ContentDialog> OpenSheet()
        {
            Invoke(page, "RailSheetButton_Click", null, null);
            ContentDialog? found = null;
            for (var n = 0; n < 200 && found == null; n++)
            {
                found = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(page.XamlRoot).Select(popup => popup.Child).OfType<ContentDialog>().FirstOrDefault();
                if (found == null) await Task.Delay(25);
            }
            if (found == null) throw new InvalidOperationException("The People and activity sheet did not open.");
            await Task.Delay(350); found.UpdateLayout();
            return found;
        }
        static void Tab(ContentDialog dialog, int index)
        {
            var tabs = (Grid)((Grid)dialog.Content).Children[0];
            var button = tabs.Children.OfType<Button>().ElementAt(index);
            ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(button)
                .GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)!).Invoke();
        }
        static ScrollViewer Pane(ContentDialog dialog, int index) => ((Grid)dialog.Content).Children.OfType<ScrollViewer>().ElementAt(index);
        var add = page.GetType().GetMethod("AddActivity", BindingFlags.NonPublic | BindingFlags.Instance)!;
        void Activity(string text) => add.Invoke(page, [(Func<string>)(() => text)]);
        Invoke(page, "ActivityTab_Click", null, null);
        Activity("Host joined the room"); Activity("Guest joined the room");
        page.UpdateLayout(); await Task.Delay(200);
        var activity = Named<ScrollViewer>(page, "ActivityScroller");
        ScrollbarGutterSurfaces.Fits(activity, 0, "Watch Together activity, two entries");
        // The sheet with the two fixture people and two entries: both panes fit.
        var members = page.ViewModel.Room!.Members;
        var sheet = await OpenSheet();
        ScrollbarGutterSurfaces.Fits(Pane(sheet, 0), 0, $"Watch Together people sheet, {members.Count} people");
        Tab(sheet, 1); await Task.Delay(250); sheet.UpdateLayout();
        ScrollbarGutterSurfaces.Fits(Pane(sheet, 1), 0, "Watch Together activity sheet, two entries");
        sheet.Hide(); await Task.Delay(300);
        for (var n = 1; n <= 40; n++) Activity($"Guest {n} picked an episode for the room and asked everyone to get ready");
        page.UpdateLayout(); await Task.Delay(200);
        await ScrollbarGutterSurfaces.OverflowAsync(() => activity, activity, "Watch Together activity, forty-two entries", page, "gutter-party-activity");
        Invoke(page, "PeopleTab_Click", null, null);
        sheet = await OpenSheet();
        Tab(sheet, 1); await Task.Delay(250); sheet.UpdateLayout();
        var open = sheet;
        await ScrollbarGutterSurfaces.OverflowAsync(() => Pane(open, 1), (Grid)open.Content, "Watch Together activity sheet, forty-two entries", open,
            "gutter-party-sheet-activity", (viewer, at) => ScrollbarGutterSurfaces.Reachable(ScrollbarGutterSurfaces.Commands(open), viewer, at));
        sheet.Hide(); await Task.Delay(300);
        for (var n = 3; n <= 18; n++)
            members.Add(new WatchTogetherRoomMember { UserId = n, ProfileId = $"guest-{n}", DisplayName = $"Guest {n} with a longer display name", Connected = true });
        sheet = await OpenSheet(); open = sheet;
        await ScrollbarGutterSurfaces.OverflowAsync(() => Pane(open, 0), (Grid)open.Content, $"Watch Together people sheet, {members.Count} people", open,
            "gutter-party-sheet-people", (viewer, at) => ScrollbarGutterSurfaces.Reachable(ScrollbarGutterSurfaces.Commands(open), viewer, at));
        sheet.Hide(); await Task.Delay(300);
        members.RemoveRange(2, members.Count - 2);
        Program.Log("PASS: Watch Together episode list, activity and People/Activity sheet keep clear of their scrollbars.");
    }

    private static Task Select(WatchTogetherRoomPage page, string series, int? season = null)
        => (Task)Invoke(page, "SelectBrowseItemAsync", new MediaItem { ContentId = series, Type = "series", Title = series }, season)!;
    private static List<MediaItem> Items(WatchTogetherRoomPage page)
        => ((IEnumerable<MediaItem>)Named<ItemsRepeater>(page, "DrillDownItems").ItemsSource).ToList();
    private static T Named<T>(WatchTogetherRoomPage page, string name) => (T)page.FindName(name);
    private static object? Field(object page, string name) => page.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(page);
    private static object? Invoke(object page, string name, params object?[] args)
        => page.GetType().GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(page, args);

    private sealed class FixtureServices(IServiceProvider original, SiloApiClient client) : IServiceProvider
    {
        private readonly PlaybackApi _api = new(client);
        public object? GetService(Type type) => type == typeof(PlaybackApi) ? _api
            : type == typeof(CatalogApi) ? new CatalogApi(client)
            : type == typeof(HomeApi) ? new HomeApi(client)
            : type == typeof(SiloApiClient) ? client
            : type == typeof(WatchTogetherRoomViewModel) ? new WatchTogetherRoomViewModel(_api, client)
            : original.GetService(type);
    }

    private sealed class Handler : HttpMessageHandler
    {
        internal static readonly WatchTogetherRoomMember[] Members =
            [new() { UserId = 1, ProfileId = "same-profile", DisplayName = "Host" }, new() { UserId = 2, ProfileId = "same-profile", DisplayName = "Guest" }];
        internal readonly List<(string Series, int Season)> EpisodeRoutes = [];
        internal TaskCompletionSource DetailStarted = NewSignal(), ReleaseDetail = NewSignal(), MembersStarted = NewSignal(), ReleaseMembers = NewSignal();
        internal bool AllWatched;
        internal TaskCompletionSource<string?> SuggestionSubtitle { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<string?> SuggestionTitle { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private string? _heldDetail;
        private bool _heldMembers;
        internal void HoldDetail(string id) { _heldDetail = id; DetailStarted = NewSignal(); ReleaseDetail = NewSignal(); }
        internal void HoldMembers() { _heldMembers = true; MembersStarted = NewSignal(); ReleaseMembers = NewSignal(); }
        private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("/catalog/items/"))
            {
                var id = path.Split('/').Last();
                if (id == _heldDetail)
                {
                    _heldDetail = null; var release = ReleaseDetail;
                    DetailStarted.TrySetResult(); await release.Task; // Deliberately allow late, cancellation-ignoring evidence.
                }
                if (id == "failed-detail") return new(HttpStatusCode.BadGateway)
                    { Content = new StringContent("{\"title\":\"Optional fixture detail unavailable\"}", Encoding.UTF8, "application/problem+json") };
                return Reply(new { content_id = id, type = "series", title = id, play_season_number = 6,
                    episode_labels = id == "sports" ? "air_date" : null, year = 2024, content_rating = "TV-14", genres = new[] { "Comedy", "Drama", "Other" }, overview = "Fresh series overview" });
            }
            if (path.EndsWith("/seasons")) return Reply(new { items = new[]
                { new { content_id = "specials", season_number = 0 }, new { content_id = "season-one", season_number = 1 }, new { content_id = "season-six", season_number = 6 } } });
            if (path.EndsWith("/episodes"))
            {
                var parts = path.Split('/'); var series = parts[5]; var season = int.Parse(parts[7]); EpisodeRoutes.Add((series, season));
                if (series == "multi-episode") return Reply(new { items = new[]
                {
                    new { content_id = "range", season_number = season, episode_number = 4, episode_number_end = 5,
                        title = "The Observatory", runtime = 86, files = new[] { new { file_id = 4 } },
                        spanned_episodes = new[] { new { content_id = "folded", episode_number = 5, title = "A Signal in the Dark" } } },
                } });
                if (series == "long-series") return Reply(new { items = Enumerable.Range(1, 30).Select(number => new
                    { content_id = $"long-series-{number}", season_number = season, episode_number = number, title = $"Episode {number}", runtime = 25,
                        overview = "Two lines of episode description for the bounded scrolling fixture.", files = new[] { new { file_id = number } } }).ToArray() });
                return Reply(new { items = new[]
                {
                    new { content_id = series + "-unavailable", season_number = season, episode_number = 0, title = "Unavailable", runtime = 42, air_date = (string?)null, files = Array.Empty<object>() },
                    new { content_id = series + "-first", season_number = season, episode_number = 1, title = "First episode", runtime = 25, air_date = (string?)null, files = new object[] { new { file_id = 1 } } },
                    new { content_id = series + "-pick", season_number = season, episode_number = 2, title = series == "failed-detail" && season == 6 ? "Episode 2" : "Second episode", runtime = 27, air_date = series == "sports" ? "2026-11-20" : null, files = new object[] { new { file_id = 2 } } }
                } });
            }
            if (path.EndsWith("/suggestions") && request.Method == HttpMethod.Get) return Reply(new { items = Array.Empty<object>() });
            if (path.EndsWith("/suggestions") && request.Method == HttpMethod.Post)
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                SuggestionTitle.TrySetResult(body.RootElement.GetProperty("title").GetString());
                SuggestionSubtitle.TrySetResult(body.RootElement.GetProperty("subtitle").GetString());
                return Reply(new { items = Array.Empty<object>() });
            }
            if (path.EndsWith("/member-state"))
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var ids = body.RootElement.GetProperty("content_ids").EnumerateArray().Select(id => id.GetString()!).ToArray();
                if (_heldMembers) { _heldMembers = false; var release = ReleaseMembers; MembersStarted.TrySetResult(); await release.Task; }
                return Reply(new WatchTogetherMemberStateResponse
                {
                    Members = Members.ToList(), Items = ids.Select(id => new WatchTogetherItemMemberState
                    {
                        ContentId = id, Members = Members.Select(member => new WatchTogetherMemberWatchState
                        {
                            UserId = member.UserId, ProfileId = member.ProfileId,
                            State = AllWatched || (id.StartsWith("long-series-") && id != "long-series-30") || (id.EndsWith("-first") && member.UserId == 1) ? "watched" : "unseen"
                        }).ToList()
                    }).ToList()
                });
            }
            throw new InvalidOperationException("Unexpected isolated party picker route " + path);
        }
        private static HttpResponseMessage Reply(object body) => new(HttpStatusCode.OK)
            { Content = new StringContent(JsonSerializer.Serialize(body, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower }), Encoding.UTF8, "application/json") };
    }
}
