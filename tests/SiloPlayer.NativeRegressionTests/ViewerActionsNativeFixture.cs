using System.Collections.ObjectModel;
using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.Collections;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Messaging;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;
using SiloPlayer.Views.Dialogs;

/// <summary>
/// Actual-control checks for the Nov 10 viewer-surface parity items: Continue Watching / Next Up removal on the
/// dedicated page (G1), complete smart-collection rules in the editor and wizard (G4), the Trending worldwide
/// Show selector (G5), Calendar digital/physical badges (G9), the failed Sync now refresh (G11) and the episode
/// link library scope (G12). The sidebar library icons (G10) are checked in the sidebar-publication route.
/// The fixture only touches members that exist in the earlier Beta, so it can also run against that app to
/// reproduce each failure.
/// </summary>
internal static class ViewerActionsNativeFixture
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    internal static async Task RunAsync(StackPanel parent)
    {
        var only = Environment.GetEnvironmentVariable("SILO_NATIVE_VIEWER_ACTIONS") ?? "";
        bool Wants(string name) => only.Length == 0 || only.Split(',').Contains(name);
        var field = typeof(SiloPlayer.App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previous = (IServiceProvider)field.GetValue(null)!;
        using var wire = new Wire(); using var http = new HttpClient(wire);
        var client = new SiloApiClient(http); client.SetBaseUrl("https://viewer-actions.invalid");
        using var auth = new AuthService(client, new AuthApi(client)); auth.SetTokens("fixture", "fixture", 86400);
        auth.SetCurrentUser(new() { Id = "fixture", Role = "user" });
        auth.SelectProfile("fixture", profile: new() { Id = "fixture", Name = "Primary", IsPrimary = true });
        using var events = new EventChannelClient(client, auth);
        var catalog = new CatalogApi(client); var collections = new CollectionsApi(client); var settings = new SettingsApi(client);
        var home = new HomeApi(client); var overlays = new CardOverlayService(settings);
        var localSettings = new SettingsService(Path.Combine(Program.ResultDirectory, "viewer-actions-settings"));
        var toast = new ToastService(); var customization = new UICustomizationService(settings);
        var prefetch = new ItemDetailPrefetchCache((_, _) => new TaskCompletionSource<MediaItemDetail>().Task);
        var frame = new Frame { Width = 1100, Height = 800 };
        var navigation = new NavigationService { Frame = frame };
        var calendarModel = new CalendarViewModel(catalog, localSettings) { HasLoaded = true };
        var window = new Window { Content = frame };
        field.SetValue(null, new Services(previous, new()
        {
            [typeof(SiloApiClient)] = () => client, [typeof(AuthService)] = () => auth, [typeof(EventChannelClient)] = () => events,
            [typeof(CatalogApi)] = () => catalog, [typeof(CollectionsApi)] = () => collections, [typeof(SettingsApi)] = () => settings,
            [typeof(HomeApi)] = () => home, [typeof(ToastService)] = () => toast, [typeof(SettingsService)] = () => localSettings,
            [typeof(CardOverlayService)] = () => overlays, [typeof(UICustomizationService)] = () => customization,
            [typeof(NavigationService)] = () => navigation, [typeof(ItemDetailPrefetchCache)] = () => prefetch,
            [typeof(LibraryViewModel)] = () => new LibraryViewModel(catalog),
            [typeof(CalendarViewModel)] = () => calendarModel,
            [typeof(CollectionEditorViewModel)] = () => new CollectionEditorViewModel(collections, catalog, settings, auth),
            [typeof(SmartCollectionWizardViewModel)] = () => new SmartCollectionWizardViewModel(catalog, collections, new AuthApi(client), auth),
        }));
        try
        {
            window.AppWindow.Move(new Windows.Graphics.PointInt32(-20000, -20000));
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(1100, 800)); window.AppWindow.Show(false);
            await Task.Delay(200);
            if (Wants("dismissal")) await DedicatedPageRemovalAsync(frame, wire);
            if (Wants("undo")) await DedicatedPageUndoAsync(frame, wire);
            if (Wants("undo-races")) await UndoRacesAsync(frame, wire, home, catalog, client);
            if (Wants("paging")) await DismissalPagingAsync(frame, wire, home);
            if (Wants("smart-editor")) await SmartEditorAsync(frame, wire);
            if (Wants("smart-wizard")) await SmartWizardAsync(frame, wire);
            if (Wants("smart-metadata")) await RulelessSmartMetadataAsync(frame, wire);
            if (Wants("smart-metadata")) await WizardStoredSortAsync(frame, wire);
            if (Wants("trending")) await TrendingShowAsync(parent);
            if (Wants("calendar")) await CalendarBadgesAsync(frame, calendarModel);
            if (Wants("sync")) await FailedSyncRefreshAsync(client, collections, catalog, settings, auth, wire);
            if (Wants("sync-skipped")) await SyncSkippedCountAsync(client, collections, catalog, settings, auth, wire);
            if (Wants("episode-scope")) await EpisodeLinkScopeAsync(navigation, frame);
        }
        finally
        {
            foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(frame.XamlRoot)) popup.IsOpen = false;
            frame.Content = null; frame.BackStack.Clear(); frame.ForwardStack.Clear();
            window.Content = null;
            window.Close();
            // Closing the owned Window raises deferred Unloaded callbacks. Drain them
            // while fixture services are still installed, before the host disposes DI.
            await Task.Delay(1500);
            field.SetValue(null, previous);
        }
    }

    // ----- G1 -----

    private static async Task DedicatedPageRemovalAsync(Frame frame, Wire wire)
    {
        async Task<CatalogPage> OpenAsync(string section, string title)
        {
            frame.Navigate(typeof(CatalogPage), new CatalogNavigation("section", title, null, null, section));
            var opened = (CatalogPage)frame.Content;
            await Until(() => !Field<bool>(opened, "_loading") && Items(opened).Count > 0, "dedicated page cards");
            await Task.Delay(300); opened.UpdateLayout();
            return opened;
        }
        static ObservableCollection<MediaItem> Items(CatalogPage page) => Field<ObservableCollection<MediaItem>>(page, "_items");
        async Task<PosterCard> CardAsync(CatalogPage page, string id)
        {
            PosterCard? found = null;
            await Until(() => (found = Descendants<PosterCard>(page).FirstOrDefault(card => card.MediaItem?.ContentId == id)) != null, "realized card " + id);
            return found!;
        }
        async Task<List<string>> MenuAsync(PosterCard card)
        {
            Invoke((Button)card.FindName("MoreButton"));
            List<string> entries = [];
            await Until(() => (entries = OpenMenuItems(card).Select(item => item.Text).ToList()).Count > 0, "card menu");
            return entries;
        }
        void CloseMenus(UIElement root) { foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot)) popup.IsOpen = false; }
        // A stored row's page has no count line (official #6752); the page still keeps the server's total.
        string Count(CatalogPage page) => Field<int>(page, "_totalItems").ToString();

        // Continue Watching page
        var page = await OpenAsync("cw", "Continue Watching");
        Check(Items(page).Select(item => item.ContentId).SequenceEqual(["film", "show-a", "show-b", "no-stamp"]), "Continue Watching page lists its four cards");
        Check(Count(page) == "4", "Continue Watching count starts at 4");
        var filmMenu = await MenuAsync(await CardAsync(page, "film"));
        Check(filmMenu.Contains("Remove from Continue Watching"), "a Continue Watching card with progress offers Remove from Continue Watching: " + string.Join("|", filmMenu));
        var remove = OpenMenuItems(await CardAsync(page, "film")).Single(item => item.Text == "Remove from Continue Watching");
        Invoke(remove);
        await Until(() => wire.Dismissals.Count == 1 && !Field<bool>(page, "_loading") && Items(page).All(item => item.ContentId != "film"), "movie dismissal");
        Check(wire.Dismissals[0].Path == "/api/v2/home/dismissals/continue_watching/film"
            && wire.Dismissals[0].Body == """{"progress_updated_at":"2026-11-09T10:00:00Z"}""", "movie removal sends the progress timestamp: " + wire.Dismissals[0]);
        Check(Count(page) == "3", "the removed movie leaves the count: " + Count(page));
        CloseMenus(page);

        var stampless = await MenuAsync(await CardAsync(page, "no-stamp"));
        Check(!stampless.Any(text => text.StartsWith("Remove from")), "a card without progress_updated_at offers no removal: " + string.Join("|", stampless));
        CloseMenus(page);

        await MenuAsync(await CardAsync(page, "show-a"));
        Invoke(OpenMenuItems(await CardAsync(page, "show-a")).Single(item => item.Text == "Remove from Continue Watching"));
        await Until(() => wire.Dismissals.Count == 2 && !Field<bool>(page, "_loading") && Items(page).All(item => item.SeriesId != "show"), "episode dismissal drops the whole show");
        Check(wire.Dismissals[1].Path == "/api/v2/home/dismissals/continue_watching/show-a"
            && wire.Dismissals[1].Body == """{"progress_updated_at":"2026-11-09T11:00:00Z"}""", "episode removal sends its progress timestamp: " + wire.Dismissals[1]);
        Check(Items(page).Select(item => item.ContentId).SequenceEqual(["no-stamp"]) && Count(page) == "1",
            "both cards of the dismissed show leave the page and the count: " + string.Join(",", Items(page).Select(item => item.ContentId)) + "/" + Count(page));
        CloseMenus(page);
        Program.Log("PASS: dedicated Continue Watching page removes movies/episodes with the progress timestamp, drops the whole show and its count, and offers nothing without a timestamp.");

        // Next Up page
        page = await OpenAsync("nu", "Next Up");
        var nextMenu = await MenuAsync(await CardAsync(page, "nu-ep"));
        Check(nextMenu.Contains("Remove from Next Up") && !nextMenu.Contains("Remove from Continue Watching"), "a Next Up card with a series offers Remove from Next Up: " + string.Join("|", nextMenu));
        Invoke(OpenMenuItems(await CardAsync(page, "nu-ep")).Single(item => item.Text == "Remove from Next Up"));
        await Until(() => wire.Dismissals.Count == 3 && Items(page).All(item => item.ContentId != "nu-ep"), "next up dismissal");
        Check(wire.Dismissals[2].Path == "/api/v2/home/dismissals/next_up/nu-ep" && wire.Dismissals[2].Body == """{"series_id":"nu-show"}""",
            "Next Up removal sends the series identity: " + wire.Dismissals[2]);
        CloseMenus(page);
        var orphanMenu = await MenuAsync(await CardAsync(page, "nu-orphan"));
        Check(!orphanMenu.Any(text => text.StartsWith("Remove from")), "a Next Up card without a series offers no removal: " + string.Join("|", orphanMenu));
        CloseMenus(page);
        Program.Log("PASS: dedicated Next Up page removes by series identity and offers nothing for a card without one.");

        // Rows without a removable source keep their menu.
        page = await OpenAsync("plain", "Recently added");
        var plain = await MenuAsync(await CardAsync(page, "plain-film"));
        Check(!plain.Any(text => text.StartsWith("Remove from")), "an ordinary section card offers no Continue Watching removal: " + string.Join("|", plain));
        CloseMenus(page);
        Program.Log("PASS: ordinary section pages keep their existing menu.");

        foreach (var type in new[] { "audiobook", "ebook", "manga" })
        {
            page = await OpenAsync("books-" + type, "Continue Reading");
            var firstId = type + "-one";
            await MenuAsync(await CardAsync(page, firstId));
            var removals = wire.Dismissals.Count;
            Invoke(OpenMenuItems(await CardAsync(page, firstId)).Single(item => item.Text.StartsWith("Remove from Continue")));
            await Until(() => wire.Dismissals.Count == removals + 1 && !Field<bool>(page, "_loading")
                && Items(page).All(item => item.ContentId != firstId), type + " dismissal");
            Check(Items(page).Select(item => item.ContentId).SequenceEqual([type + "-two"]) && Count(page) == "1",
                type + " dismissal keeps the sibling with the same SeriesId");
            CloseMenus(page);
        }
    }

    private static async Task DedicatedPageUndoAsync(Frame frame, Wire wire)
    {
        static ObservableCollection<MediaItem> Items(CatalogPage page) => Field<ObservableCollection<MediaItem>>(page, "_items");
        async Task<PosterCard> CardAsync(CatalogPage page, string id)
        {
            PosterCard? found = null;
            await Until(() => (found = Descendants<PosterCard>(page).FirstOrDefault(card => card.MediaItem?.ContentId == id)) != null, "realized card " + id);
            return found!;
        }
        void CloseMenus(UIElement root) { foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot)) popup.IsOpen = false; }
        // A stored row's page has no count line (official #6752); the page still keeps the server's total.
        string Count(CatalogPage page) => Field<int>(page, "_totalItems").ToString();

        // Open Continue Watching, dismiss a movie, verify banner appears
        wire.Undos.Clear(); wire.Dismissals.Clear(); wire.ClearDismissed();
        frame.Navigate(typeof(CatalogPage), new CatalogNavigation("section", "Continue Watching", null, null, "cw"));
        var page = (CatalogPage)frame.Content;
        await Until(() => !Field<bool>(page, "_loading") && Items(page).Count > 0, "undo page cards");
        await Task.Delay(300); page.UpdateLayout();
        Check(Items(page).Select(item => item.ContentId).SequenceEqual(["film", "show-a", "show-b", "no-stamp"]), "undo page lists its cards");

        var card = await CardAsync(page, "film");
        Invoke((Button)card.FindName("MoreButton"));
        await Until(() => OpenMenuItems(card).Any(item => item.Text == "Remove from Continue Watching"), "undo removal menu");
        Invoke(OpenMenuItems(card).Single(item => item.Text == "Remove from Continue Watching"));
        await Until(() => wire.Dismissals.Count == 1 && Items(page).All(item => item.ContentId != "film"), "undo movie dismissed");
        CloseMenus(page);

        var banner = (Microsoft.UI.Xaml.Controls.Border)page.FindName("UndoBanner");
        var bannerText = (TextBlock)page.FindName("UndoBannerText");
        Check(banner.Visibility == Visibility.Visible, "undo banner is visible after dismissal");
        Check(bannerText.Text == "Removed from Continue Watching", "undo banner text: " + bannerText.Text);
        Check(Count(page) == "3", "count after dismissal: " + Count(page));

        // Click Undo
        var undoButton = (Button)page.FindName("UndoButton");
        Invoke(undoButton);
        await Until(() => wire.Undos.Count == 1, "undo API call");
        Check(wire.Undos[0] == "/api/v2/home/dismissals/continue_watching/film", "undo DELETE path: " + wire.Undos[0]);
        await Task.Delay(300);
        Check(Items(page).Any(item => item.ContentId == "film"), "the dismissed movie is restored after undo");
        Check(Count(page) == "4", "count after undo: " + Count(page));
        Check(banner.Visibility == Visibility.Collapsed, "undo banner hides after successful undo");

        // Second dismissal replaces the first undo
        card = await CardAsync(page, "show-a");
        Invoke((Button)card.FindName("MoreButton"));
        await Until(() => OpenMenuItems(card).Any(item => item.Text == "Remove from Continue Watching"), "undo second removal menu");
        Invoke(OpenMenuItems(card).Single(item => item.Text == "Remove from Continue Watching"));
        await Until(() => wire.Dismissals.Count == 2 && Items(page).All(item => item.SeriesId != "show"), "undo second dismissal");
        CloseMenus(page);
        Check(banner.Visibility == Visibility.Visible, "banner shows for the second dismissal");
        Check(bannerText.Text == "Removed from Continue Watching and Next Up", "second banner text for episode: " + bannerText.Text);
        Check(Count(page) == "2", "count after second dismissal removes show: " + Count(page));

        // Auto-hide: wait for the 5-second timeout
        await Task.Delay(5500);
        Check(banner.Visibility == Visibility.Collapsed, "undo banner auto-hides after timeout");

        Program.Log("PASS: dedicated page undo restores the dismissed card, second dismissal replaces the first, and the banner auto-hides.");
    }

    private static async Task DismissalPagingAsync(Frame frame, Wire wire, HomeApi home)
    {
        // Dismissal must not replace a multi-window collection with only its first page.
        foreach (var surface in new[] { "cw", "nu" })
        {
            var section = "off-prefix-retained-" + surface;
            frame.Navigate(typeof(CatalogPage), new CatalogNavigation("section", "Progress", null, null, section));
            var page = (CatalogPage)frame.Content;
            var items = Field<ObservableCollection<MediaItem>>(page, "_items");
            await Until(() => !Field<bool>(page, "_loading") && items.Count == 60, "retained first sixty");
            await (Task)Call(page, "LoadAsync", false)!;
            await Until(() => !Field<bool>(page, "_loading") && items.Count == 120, "retained loaded suffix");
            var retained = items.Where(item => !item.ContentId.EndsWith("-001") && !item.ContentId.EndsWith("-090")).ToArray();
            var selectedId = section + "-100";
            Field<HashSet<string>>(page, "_selectedIds").Add(selectedId);
            var scroll = (ScrollViewer)page.FindName("CatalogScrollViewer");
            page.UpdateLayout();
            scroll.ChangeView(null, 1200, null, disableAnimation: true);
            await Until(() => scroll.VerticalOffset > 720, "retained scrolled position");
            var reset = false;
            var minimumCount = items.Count;
            System.Collections.Specialized.NotifyCollectionChangedEventHandler changed = (_, args) =>
            {
                reset |= args.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset;
                minimumCount = Math.Min(minimumCount, items.Count);
            };
            items.CollectionChanged += changed;
            try
            {
                var surfaceKey = surface == "cw" ? "continue_watching" : "next_up";
                await home.DismissItemAsync(surfaceKey, section + "-001", surface == "cw"
                    ? (object)new { progress_updated_at = "2026-11-09T10:00:00Z" }
                    : new { series_id = section + "-show" });
                page.Receive(new MediaSurfaceChanged(MediaSurfaceChangeKind.HomeDismissed, section + "-001",
                    section + "-show", context: home.CaptureContext()));
                await Until(() => !Field<bool>(page, "_loading") && items.All(item => item.ContentId != section + "-001"), "retained dismissal settled");
                await Task.Delay(200); page.UpdateLayout();
                Check(!reset && minimumCount >= 118, "dismissal never resets or discards the loaded window");
                Check(retained.All(item => items.Contains(item)), "every remaining loaded card retains its identity, including the suffix");
                Check(Field<HashSet<string>>(page, "_selectedIds").Contains(selectedId), "dismissal retains unrelated selection");
                Check(scroll.VerticalOffset > 720, "dismissal does not return the scroller to the top");
                Check(Field<int>(page, "_offset") == items.Count && Field<int>(page, "_totalItems").ToString() == "128",
                    "retained window has the corrected paging offset and server count");
            }
            finally { items.CollectionChanged -= changed; }
        }

        foreach (var before in new[] { true, false })
        {
            var section = before ? "race-before" : "race-after";
            wire.ContinuationHeld = false; wire.ReadBeforeDismissal = before;
            wire.ReleaseContinuation = new(TaskCreationOptions.RunContinuationsAsynchronously);
            frame.Navigate(typeof(CatalogPage), new CatalogNavigation("section", "Continue Watching", null, null, section));
            var page = (CatalogPage)frame.Content;
            ObservableCollection<MediaItem> Items() => Field<ObservableCollection<MediaItem>>(page, "_items");
            await Until(() => !Field<bool>(page, "_loading") && Items().Count == 60, "paging first sixty");
            var continuation = (Task)Call(page, "LoadAsync", false)!;
            try
            {
                await Until(() => wire.ContinuationHeld, "held seek sixty");
                PosterCard? first = null;
                await Until(() => (first = Descendants<PosterCard>(page).FirstOrDefault(card => card.MediaItem?.ContentId == section + "-001")) != null, "paging first card");
                Invoke((Button)first!.FindName("MoreButton"));
                await Until(() => OpenMenuItems(first).Any(item => item.Text == "Remove from Continue Watching"), "paging removal menu");
                Invoke(OpenMenuItems(first).Single(item => item.Text == "Remove from Continue Watching"));
                await Until(() => Items().All(item => item.ContentId != section + "-001"), "paging dismissal");
            }
            finally { wire.ReleaseContinuation.TrySetResult(); }
            await continuation;
            await Until(() => !Field<bool>(page, "_loading"), "paging replacement settled");
            for (var i = 0; i < 5 && Field<bool>(page, "_hasMore"); i++)
            {
                await (Task)Call(page, "LoadAsync", false)!;
                await Until(() => !Field<bool>(page, "_loading"), "paging settled");
            }
            var actual = Items().Select(item => item.ContentId).ToArray();
            var expected = Enumerable.Range(2, 129).Select(index => $"{section}-{index:000}").ToArray();
            Check(actual.Length == 129 && actual.Distinct().Count() == 129 && !expected.Except(actual).Any(),
                $"{section} complete unique window: rows={actual.Length}, unique={actual.Distinct().Count()}, missing={string.Join(',', expected.Except(actual))}");
            Check(Field<int>(page, "_totalItems").ToString() == "129", "paging total after dismissal");
            Program.Log($"PASS: {section} all 129 remaining titles appear exactly once.");
        }

        // The server applies the dismissal, then a continuation reads the shortened
        // row and completes before the page receives the dismissal notification.
        {
            const string section = "race-completed";
            wire.ContinuationHeld = false; wire.ReadBeforeDismissal = false;
            wire.ReleaseContinuation = new(TaskCreationOptions.RunContinuationsAsynchronously);
            frame.Navigate(typeof(CatalogPage), new CatalogNavigation("section", "Continue Watching", null, null, section));
            var page = (CatalogPage)frame.Content;
            ObservableCollection<MediaItem> Items() => Field<ObservableCollection<MediaItem>>(page, "_items");
            await Until(() => !Field<bool>(page, "_loading") && Items().Count == 60, "completed-race first sixty");
            var continuation = (Task)Call(page, "LoadAsync", false)!;
            try
            {
                await Until(() => wire.ContinuationHeld, "completed-race held continuation");
                // HomeApi does not publish a surface message; deliver it explicitly below.
                await home.DismissItemAsync("continue_watching", section + "-001", new { progress_updated_at = "2026-11-09T10:00:00Z" });
            }
            finally { wire.ReleaseContinuation.TrySetResult(); }
            await continuation;
            Check(!Field<bool>(page, "_loading") && Items().Count == 120
                && Items().All(item => item.ContentId != section + "-061"), "shortened continuation completed before notification, leaving the expected gap");
            page.Receive(new MediaSurfaceChanged(MediaSurfaceChangeKind.HomeDismissed, section + "-001", context: home.CaptureContext()));
            await Until(() => !Field<bool>(page, "_loading") && Items().All(item => item.ContentId != section + "-001"), "completed-race dismissal refresh");
            for (var i = 0; i < 5 && Field<bool>(page, "_hasMore"); i++)
                await (Task)Call(page, "LoadAsync", false)!;
            var expected = Enumerable.Range(2, 129).Select(index => $"{section}-{index:000}");
            Check(Items().Select(item => item.ContentId).SequenceEqual(expected), "completed-before-message dismissal keeps all 129 titles exactly once and in order");
            Check(Field<int>(page, "_totalItems").ToString() == "129", "completed-before-message total after dismissal");
        }

        foreach (var surface in new[] { "cw", "nu" })
        {
            var section = "off-prefix-" + surface;
            frame.Navigate(typeof(CatalogPage), new CatalogNavigation("section", "Progress", null, null, section));
            var page = (CatalogPage)frame.Content;
            ObservableCollection<MediaItem> Items() => Field<ObservableCollection<MediaItem>>(page, "_items");
            await Until(() => !Field<bool>(page, "_loading") && Items().Count == 60, "show first sixty");
            Check(Field<int>(page, "_totalItems").ToString() == "130", "show total before dismissal");
            PosterCard? first = null;
            await Until(() => (first = Descendants<PosterCard>(page).FirstOrDefault(card => card.MediaItem?.ContentId == section + "-001")) != null, "show first card");
            Invoke((Button)first!.FindName("MoreButton"));
            await Until(() => OpenMenuItems(first).Any(item => item.Text.StartsWith("Remove from")), "show removal menu");
            Invoke(OpenMenuItems(first).Single(item => item.Text.StartsWith("Remove from")));
            // No scroll or explicit continuation: the second episode was at position 90.
            await Until(() => Items().All(item => item.ContentId != section + "-001") && !Field<bool>(page, "_loading"), "show total refresh");
            Check(Field<int>(page, "_totalItems").ToString() == "128", "server total includes the unloaded dismissed episode");
            Check(Field<int>(page, "_offset") == Items().Count, "the live row decides the prefix offset");
            for (var i = 0; i < 5 && Field<bool>(page, "_hasMore"); i++)
                await (Task)Call(page, "LoadAsync", false)!;
            var expected = Enumerable.Range(1, 130).Where(index => index is not (1 or 90)).Select(index => $"{section}-{index:000}");
            Check(Items().Select(item => item.ContentId).SequenceEqual(expected), "show dismissal keeps every remaining title exactly once");
        }

        {
            // This server drops only the dismissed episode's row while the page removes both loaded
            // cards of the show: the live row, not the number of removed cards, sets the window.
            const string section = "one-row-cw";
            frame.Navigate(typeof(CatalogPage), new CatalogNavigation("section", "Progress", null, null, section));
            var page = (CatalogPage)frame.Content;
            ObservableCollection<MediaItem> Items() => Field<ObservableCollection<MediaItem>>(page, "_items");
            await Until(() => !Field<bool>(page, "_loading") && Items().Count == 60, "one-row first sixty");
            PosterCard? first = null;
            await Until(() => (first = Descendants<PosterCard>(page).FirstOrDefault(card => card.MediaItem?.ContentId == section + "-001")) != null, "one-row first card");
            Invoke((Button)first!.FindName("MoreButton"));
            await Until(() => OpenMenuItems(first).Any(item => item.Text.StartsWith("Remove from")), "one-row removal menu");
            Invoke(OpenMenuItems(first).Single(item => item.Text.StartsWith("Remove from")));
            await Until(() => Items().All(item => item.ContentId != section + "-001") && !Field<bool>(page, "_loading"), "one-row live row read");
            Check(Field<int>(page, "_totalItems").ToString() == "129", "the server total counts the one dropped row");
            Check(Field<int>(page, "_offset") == Items().Count, "the live row decides the offset when the server drops fewer rows");
            for (var i = 0; i < 5 && Field<bool>(page, "_hasMore"); i++)
                await (Task)Call(page, "LoadAsync", false)!;
            var expected = Enumerable.Range(2, 129).Select(index => $"{section}-{index:000}");
            Check(Items().Select(item => item.ContentId).SequenceEqual(expected), "a one-row dismissal keeps every server title exactly once");
            Program.Log("PASS: a dismissal that drops fewer server rows than removed cards still pages every title once.");
        }
    }


    private static async Task UndoRacesAsync(Frame frame, Wire wire, HomeApi home, CatalogApi catalog, SiloApiClient client)
    {
        ObservableCollection<MediaItem> Items(CatalogPage page) => Field<ObservableCollection<MediaItem>>(page, "_items");
        async Task<CatalogPage> OpenAsync(string section)
        {
            wire.ClearDismissed(); wire.Undos.Clear(); wire.Dismissals.Clear(); wire.HoldUndo = null; wire.FailUndo = false;
            wire.ContinuationHeld = true;
            frame.Navigate(typeof(CatalogPage), new CatalogNavigation("section", "Continue Watching", null, null, section));
            var page = (CatalogPage)frame.Content;
            await Until(() => !Field<bool>(page, "_loading") && Items(page).Count > 0, "race page loaded");
            return page;
        }
        async Task DismissAsync(CatalogPage page, string id, string surface = "continue_watching")
        {
            var item = Items(page).Single(item => item.ContentId == id);
            var context = catalog.CaptureContext();
            await home.DismissItemAsync(surface, id, new { progress_updated_at = item.ProgressUpdatedAt });
            page.Receive(new HomeDismissalApplied(surface, item, context));
            page.Receive(new MediaSurfaceChanged(MediaSurfaceChangeKind.HomeDismissed, id, item.SeriesId, context: context));
            await Until(() => !Field<bool>(page, "_loading") && Items(page).All(item => item.ContentId != id), "race dismissal and live count applied");
        }
        void StartUndo(CatalogPage page) => Call(page, "UndoButton_Click", page.FindName("UndoButton"), new RoutedEventArgs());
        async Task SettledAsync(CatalogPage page) => await Until(() => Field<string?>(page, "_undoSurface") == null && !Field<bool>(page, "_loading"), "race Undo settled");
        var paging = await OpenAsync("race-undo");
        await DismissAsync(paging, "race-undo-001");
        var frozenCount = Items(paging).Count;
        wire.HoldUndo = new(TaskCreationOptions.RunContinuationsAsynchronously);
        StartUndo(paging);
        await Until(() => wire.Undos.Count == 1, "server undrop before DELETE response");
        StartUndo(paging); // duplicate activation, including direct event invocation, must be inert
        await (Task)Call(paging, "LoadAsync", false)!;
        Check(Items(paging).Count == frozenCount, "paging stays frozen before Undo response");
        wire.HoldUndo.TrySetResult();
        await SettledAsync(paging);
        for (var i = 0; i < 5 && Field<bool>(paging, "_hasMore"); i++) await (Task)Call(paging, "LoadAsync", false)!;
        var expected = Enumerable.Range(1, 130).Select(index => $"race-undo-{index:000}").ToArray();
        Check(Items(paging).Select(item => item.ContentId).SequenceEqual(expected), "Undo preserves complete server order without duplicates or missing rows");
        Check(Field<int>(paging, "_totalItems") == 130 && wire.Undos.Count == 1, "Undo exact count and single DELETE");
        Program.Log("PASS: Undo freezes paging before server restoration; exact ordered 130-title window and duplicate-click guard.");

        var replacement = await OpenAsync("cw");
        await DismissAsync(replacement, "film");
        wire.HoldUndo = new(TaskCreationOptions.RunContinuationsAsynchronously);
        StartUndo(replacement); await Until(() => wire.Undos.Count == 1, "first Undo accepted");
        await DismissAsync(replacement, "show-a");
        var gate = wire.HoldUndo; wire.HoldUndo = null; gate.TrySetResult();
        await Until(() => Items(replacement).Any(item => item.ContentId == "film") && Field<int>(replacement, "_totalItems") == 2, "previous Undo reconciles despite replacement");
        Check(Items(replacement).Select(item => item.ContentId).SequenceEqual(["film", "no-stamp"]), "new dismissal and previous Undo both reflected");
        Check(Field<string?>(replacement, "_undoItemId") == "show-a" && ((Border)replacement.FindName("UndoBanner")).Visibility == Visibility.Visible, "latest banner retained");
        await Until(() => ((Button)replacement.FindName("UndoButton")).IsEnabled, "next Undo enabled");
        StartUndo(replacement); await SettledAsync(replacement);
        Check(Items(replacement).Select(item => item.ContentId).SequenceEqual(["film", "show-a", "show-b", "no-stamp"]), "whole-show Undo restores exact noncontiguous server positions");
        Program.Log("PASS: newer dismissal retains its banner while prior Undo restores; whole-show Undo exact order.");

        var foreign = await OpenAsync("cw"); await DismissAsync(foreign, "film");
        var foreignItem = new MediaItem { ContentId = "foreign-next-episode", Type = "episode", SeriesId = "foreign-series" };
        var context = catalog.CaptureContext();
        foreign.Receive(new HomeDismissalApplied("next_up", foreignItem, context));
        foreign.Receive(new MediaSurfaceChanged(MediaSurfaceChangeKind.HomeDismissed, foreignItem.ContentId, foreignItem.SeriesId, context: context));
        await Task.Delay(100); StartUndo(foreign); await SettledAsync(foreign);
        Check(wire.Undos.Single().EndsWith("/continue_watching/film") && Items(foreign).Any(item => item.ContentId == "film"), "unmatched event cannot mix endpoint and prior banner");
        Program.Log("PASS: unmatched other-surface dismissal cannot replace the pending Undo target.");

        var retry = await OpenAsync("cw"); await DismissAsync(retry, "film"); wire.FailUndo = true;
        StartUndo(retry);
        await Until(() => ((TextBlock)retry.FindName("UndoBannerText")).Text == "Could not undo. Try again.", "retry feedback");
        Check(Items(retry).All(item => item.ContentId != "film") && Field<int>(retry, "_totalItems") == 3, "failed Undo leaves row authoritative");
        wire.FailUndo = false; StartUndo(retry); await SettledAsync(retry);
        Check(Items(retry).Select(item => item.ContentId).SequenceEqual(["film", "show-a", "show-b", "no-stamp"]), "retry restores once");
        Program.Log("PASS: DELETE failure remains retryable with coherent server count.");

        var slow = await OpenAsync("cw"); await DismissAsync(slow, "film"); wire.FailUndo = true;
        wire.HoldUndo = new(TaskCreationOptions.RunContinuationsAsynchronously); StartUndo(slow);
        await Until(() => wire.Undos.Count == 1, "slow failing Undo dispatched");
        await Task.Delay(5500); // the dismissal banner's own five seconds end while the DELETE is pending
        wire.HoldUndo.TrySetResult();
        await Until(() => ((Border)slow.FindName("UndoBanner")).Visibility == Visibility.Visible
            && ((TextBlock)slow.FindName("UndoBannerText")).Text == "Could not undo. Try again.", "late failure feedback");
        Check(Field<string?>(slow, "_undoItemId") == "film" && Items(slow).All(item => item.ContentId != "film"), "expired banner timer cannot discard a pending Undo");
        await Until(() => ((Button)slow.FindName("UndoButton")).IsEnabled, "late retry enabled");
        wire.HoldUndo = null; wire.FailUndo = false; StartUndo(slow); await SettledAsync(slow);
        Check(Items(slow).Select(item => item.ContentId).SequenceEqual(["film", "show-a", "show-b", "no-stamp"]), "late failure retry restores once");
        Program.Log("PASS: DELETE failure after the banner's five seconds still reports and remains retryable.");

        var departed = await OpenAsync("cw"); await DismissAsync(departed, "film");
        wire.HoldUndo = new(TaskCreationOptions.RunContinuationsAsynchronously); StartUndo(departed);
        await Until(() => wire.Undos.Count == 1, "departing Undo dispatched");
        var answered = wire.UndosAnswered;
        frame.Navigate(typeof(CatalogPage), new CatalogNavigation("section", "Other page", null, null, "plain"));
        wire.HoldUndo.TrySetResult();
        // The held DELETE honors cancellation: it is answered only if leaving the page did not abort it.
        await Until(() => wire.UndosAnswered == answered + 1, "departing Undo is not cancelled with its page");
        await Task.Delay(150);
        Check(Items(departed).All(item => item.ContentId != "film") && ((Border)departed.FindName("UndoBanner")).Visibility == Visibility.Collapsed, "departed page rejects late success");
        Program.Log("PASS: navigation retires the pending Undo's queued UI completion without cancelling its DELETE.");

        var reset = await OpenAsync("race-reset"); await DismissAsync(reset, "race-reset-001");
        var resetCount = Items(reset).Count;
        wire.HoldUndo = new(TaskCreationOptions.RunContinuationsAsynchronously); StartUndo(reset);
        await Until(() => wire.Undos.Count == 1, "reset Undo dispatched");
        await (Task)Call(reset, "LoadAsync", true)!;
        Check(Items(reset).Count == resetCount, "reset deferred until mutation settles");
        wire.HoldUndo.TrySetResult();
        await Until(() => Field<int>(reset, "_totalItems") == 130 && Items(reset).Count == 60, "reset authoritative window");
        Check(Items(reset).Select(item => item.ContentId).SequenceEqual(Enumerable.Range(1, 60).Select(i => $"race-reset-{i:000}")), "reset cannot mix old prefix with restored rows");
        Program.Log("PASS: same-page reset during Undo reconciles one exact prefix.");

        foreach (var readBefore in new[] { true, false })
        {
            var section = readBefore ? "race-undo-before" : "race-undo-after";
            var held = await OpenAsync(section);
            await DismissAsync(held, section + "-001");
            wire.ContinuationHeld = false; wire.ReadBeforeDismissal = readBefore;
            // The dismissal's live read re-read the first sixty. Hold the next
            // continuation, then begin Undo while it is still in flight.
            wire.HoldAnyContinuation = true; wire.ContinuationHeld = false;
            wire.ReleaseContinuation = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var continuation = (Task)Call(held, "LoadAsync", false)!;
            await Until(() => wire.ContinuationHeld, "continuation before Undo");
            wire.HoldUndo = new(TaskCreationOptions.RunContinuationsAsynchronously); StartUndo(held);
            await Until(() => wire.Undos.Count == 1, "Undo with old continuation");
            wire.ReleaseContinuation.TrySetResult(); await continuation;
            wire.HoldAnyContinuation = false; wire.HoldUndo.TrySetResult(); await SettledAsync(held);
            while (Field<bool>(held, "_hasMore")) await (Task)Call(held, "LoadAsync", false)!;
            Check(Items(held).Select(item => item.ContentId).SequenceEqual(Enumerable.Range(1, 130).Select(i => $"{section}-{i:000}")), "cancellation-ignoring old continuation retired");
        }
        Program.Log("PASS: old continuations read before/after restoration cannot append after Undo starts.");

        var next = await OpenAsync("nu"); await DismissAsync(next, "nu-ep", "next_up"); StartUndo(next); await SettledAsync(next);
        Check(wire.Undos.Single().EndsWith("/next_up/nu-ep") && Items(next).Select(item => item.ContentId).SequenceEqual(["nu-ep", "nu-orphan"]), "Next Up endpoint, order and total restored");
        Program.Log("PASS: Next Up episode Undo restores its original row.");

        var stale = await OpenAsync("race-stale"); await DismissAsync(stale, "race-stale-002");
        wire.FailSectionReads = true; StartUndo(stale);
        var errorPanel = (FrameworkElement)stale.FindName("CatalogErrorPanel");
        await Until(() => errorPanel.Visibility == Visibility.Visible && Field<string?>(stale, "_undoSurface") == null, "failed post-Undo read reported");
        Check(wire.Undos.Count == 1 && !Field<bool>(stale, "_hasMore"), "an accepted Undo whose re-read failed stops paging the stale cards");
        wire.FailSectionReads = false;
        Call(stale, "CatalogRetry_Click", stale.FindName("CatalogRetryButton"), new RoutedEventArgs());
        await Until(() => !Field<bool>(stale, "_loading") && Items(stale).Count == 60 && Items(stale)[1].ContentId == "race-stale-002", "Retry reloads the row from its start");
        while (Field<bool>(stale, "_hasMore")) await (Task)Call(stale, "LoadAsync", false)!;
        Check(Items(stale).Select(item => item.ContentId).SequenceEqual(Enumerable.Range(1, 130).Select(i => $"race-stale-{i:000}")), "Retry after a failed post-Undo read shows every title once");
        Program.Log("PASS: Retry after an accepted Undo with a failed re-read reloads the row instead of appending to stale cards.");

        var access = await OpenAsync("cw"); await DismissAsync(access, "film");
        wire.HoldUndo = new(TaskCreationOptions.RunContinuationsAsynchronously); StartUndo(access);
        await Until(() => wire.Undos.Count == 1, "authority Undo dispatched");
        client.InvalidateAccessContext(); wire.HoldUndo.TrySetResult(); await Task.Delay(150);
        Check(Items(access).All(item => item.ContentId != "film") && ((Border)access.FindName("UndoBanner")).Visibility == Visibility.Collapsed, "authority change rejects late successful response");
        var beforeClick = await OpenAsync("cw"); await DismissAsync(beforeClick, "film"); client.InvalidateAccessContext(); StartUndo(beforeClick);
        await Task.Delay(100); Check(wire.Undos.Count == 0, "retired authority sends no DELETE");
        Program.Log("PASS: authority changes before click and during request cannot mutate replacement UI or send a replacement-owner DELETE.");

        // A reconnect catch-up retires the request context, not the dismissal's owner.
        var reconnect = await OpenAsync("cw"); await DismissAsync(reconnect, "film");
        wire.HoldUndo = new(TaskCreationOptions.RunContinuationsAsynchronously); StartUndo(reconnect);
        await Until(() => wire.Undos.Count == 1, "reconnect Undo dispatched");
        Check(client.TryInvalidateAccessContext(client.CaptureContext(), out _, transportCatchUp: true), "reconnect catch-up during the DELETE");
        wire.HoldUndo.TrySetResult(); await SettledAsync(reconnect);
        Check(Items(reconnect).Select(item => item.ContentId).SequenceEqual(["film", "show-a", "show-b", "no-stamp"]), "a reconnect during the DELETE still re-reads the restored row");
        var reconnected = await OpenAsync("cw"); await DismissAsync(reconnected, "film");
        Check(client.TryInvalidateAccessContext(client.CaptureContext(), out _, transportCatchUp: true), "reconnect catch-up before the click");
        StartUndo(reconnected); await SettledAsync(reconnected);
        Check(wire.Undos.Count == 1 && Items(reconnected).Select(item => item.ContentId).SequenceEqual(["film", "show-a", "show-b", "no-stamp"]), "a reconnect before the click keeps the Undo and sends its DELETE");
        Program.Log("PASS: a reconnect before or during Undo keeps the same owner's Undo and re-reads the row.");

        var menuPage = await OpenAsync("cw");
        PosterCard? menuCard = null;
        await Until(() => (menuCard = Descendants<PosterCard>(menuPage).FirstOrDefault(card => card.MediaItem?.ContentId == "film")) != null, "reconnect menu card");
        Invoke((Button)menuCard!.FindName("MoreButton"));
        await Until(() => OpenMenuItems(menuCard).Any(entry => entry.Text == "Remove from Continue Watching"), "reconnect removal menu");
        wire.HoldDismissal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            Invoke(OpenMenuItems(menuCard).Single(entry => entry.Text == "Remove from Continue Watching"));
            await Until(() => wire.Dismissals.Count == 1, "reconnect dismissal dispatched");
            Check(client.TryInvalidateAccessContext(client.CaptureContext(), out _, transportCatchUp: true), "reconnect catch-up during the PUT");
        }
        finally { var release = wire.HoldDismissal; wire.HoldDismissal = null; release.TrySetResult(); }
        await Until(() => !Field<bool>(menuPage, "_loading") && Items(menuPage).All(entry => entry.ContentId != "film"), "a dismissal accepted across a reconnect removes its card");
        Check(((Border)menuPage.FindName("UndoBanner")).Visibility == Visibility.Visible && Field<string?>(menuPage, "_undoItemId") == "film",
            "a dismissal accepted across a reconnect still offers its Undo");
        foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(menuPage.XamlRoot)) popup.IsOpen = false;
        Program.Log("PASS: a dismissal accepted while a reconnect retires its request context still leaves the page and offers Undo.");

    }

    // ----- G4 -----

    private static async Task SmartEditorAsync(Frame frame, Wire wire)
    {
        frame.BackStack.Clear(); // Saving leaves the editor through GoBack, which must not reopen an earlier scenario page.
        var page = new CollectionEditorPage(); frame.Content = page; Set(page, "_editorActive", true);
        await (Task)Call(page, "InitializeNewEditorAsync", "smart")!;
        await Task.Delay(900);
        var vm = page.ViewModel; var save = (Button)page.FindName("SaveButton");
        var footer = Field<TextBlock>(page, "_editorFooterStatus"); var status = Field<TextBlock>(page, "_smartPreviewStatus");
        vm.Name = "Smart fixture"; await Task.Delay(300);

        Check(wire.Previews.Count == 0, "a new smart collection sends no preview before a rule is complete: " + wire.Previews.Count);
        Check(!save.IsEnabled, "Create collection stays off without a complete rule");
        Check(footer.Text.Contains("Add a rule"), "the footer says a rule is needed: " + footer.Text);
        Check(status.Text.Contains("Add a rule to see what it matches"), "the preview pane asks for a rule: " + status.Text);

        vm.AddRuleCommand.Execute(null); await Task.Delay(400);
        Check(wire.Previews.Count == 0 && !save.IsEnabled, "a blank rule is not a rule: previews " + wire.Previews.Count);
        var rule = vm.RuleDefinition.Groups[0].Rules[0];

        async Task Fill(string field, string op, object? value, string label)
        {
            rule.Field = field; rule.Op = op; rule.Value = value;
            var editor = Field<QueryRulesEditor>(page, "_rulesEditor");
            ((Action?)typeof(QueryRulesEditor).GetField("Changed", Private)!.GetValue(editor))?.Invoke();
            await Task.Delay(900);
            Program.Log("TRACE smart editor " + label + " previews=" + wire.Previews.Count + " save=" + save.IsEnabled);
        }

        await Fill("genre", "is", "Drama", "text");
        Check(wire.Previews.Count == 1 && wire.Previews[0].Contains("Drama"), "a complete text rule sends one preview with the rule: " + string.Join("|", wire.Previews));
        Check(save.IsEnabled && !footer.Text.Contains("Add a rule") && !status.Text.Contains("Add a rule"), "Create is available and the hint clears");
        await Fill("year", "is", 0, "zero");
        Check(wire.Previews.Count == 2 && save.IsEnabled, "zero is a value: previews " + wire.Previews.Count);
        await Fill("watched", "is", false, "false");
        Check(wire.Previews.Count == 3 && save.IsEnabled, "false is a value: previews " + wire.Previews.Count);
        await Fill("year", "between", new object[] { 1990, "" }, "open range");
        Check(wire.Previews.Count == 3 && !save.IsEnabled && status.Text.Contains("Add a rule"), "an open range is incomplete and sends nothing: previews " + wire.Previews.Count);
        await Fill("year", "between", new object[] { 1990, 1999 }, "range");
        Check(wire.Previews.Count == 4 && save.IsEnabled, "a closed range is complete: previews " + wire.Previews.Count);

        // Incomplete saves never leave the editor.
        await Fill("genre", "is", "  ", "blank");
        var posts = wire.Creates.Count;
        await vm.SaveCommand.ExecuteAsync(null);
        Check(wire.Creates.Count == posts && vm.ErrorMessage == "Add at least one rule.", "an incomplete smart collection is not posted: " + vm.ErrorMessage);
        await Fill("genre", "is", "Drama", "restored");
        vm.RuleDefinition.Groups[0].Rules.Add(new() { Field = "year", Op = "gte", Value = "" });
        vm.RuleDefinition.Groups[0].Rules.Add(new() { Field = "year", Op = "between", Value = new object[] { 1990, "" } });
        await vm.RefreshPreviewAsync();
        using (var preview = JsonDocument.Parse(wire.Previews[^1]))
            CheckOnlyRule(preview.RootElement.GetProperty("query_definition").GetProperty("groups"), "genre", "is", "Drama");
        Check(vm.RuleDefinition.Groups[0].Rules.Count == 3, "preview sanitization keeps the editor draft intact");
        await vm.SaveCommand.ExecuteAsync(null);
        Check(wire.Creates.Count == posts + 1 && wire.Creates[^1].Contains("\"collection_type\":\"smart\"") && wire.Creates[^1].Contains("Drama"),
            "a complete smart collection is created with its rule: " + (wire.Creates.Count > posts ? wire.Creates[^1] : "(none)"));
        using (var created = JsonDocument.Parse(wire.Creates[^1]))
            CheckOnlyRule(created.RootElement.GetProperty("query_definition").GetProperty("groups"), "genre", "is", "Drama");
        Program.Log("PASS: smart editor sends no preview or save until a rule is complete; zero, false and closed ranges count, blank and open ranges do not.");
    }

    private static async Task SmartWizardAsync(Frame frame, Wire wire)
    {
        await Task.Delay(600); // the editor save above leaves through a queued GoBack
        frame.BackStack.Clear();
        Check(frame.Navigate(typeof(SmartCollectionWizardPage), new SmartCollectionWizardNavigationArgs()), "the wizard route was rejected");
        await Until(() => frame.Content is SmartCollectionWizardPage, "wizard page");
        var page = (SmartCollectionWizardPage)frame.Content;
        await Until(() => Field<bool>(page, "_loaded") && !page.ViewModel.IsLoading && page.ViewModel.Rules.Count > 0, "wizard load");
        await Task.Delay(900);
        var vm = page.ViewModel; var queries = () => wire.CatalogQueries.Count;
        var save = (Button)page.FindName("SaveButton");
        var next = (Button)page.FindName("ContinueButton");
        var ruleNeeded = (TextBlock)page.FindName("RuleNeededText");
        vm.Title = "Wizard fixture"; await Task.Delay(100);
        Check(queries() == 0, "an untouched wizard sends no catalog preview: " + queries());
        Check(!page.CanSave, "Create Collection is not available without a rule");
        Check(!next.IsEnabled, "Next: Details is unavailable without a rule");
        Check(!save.IsEnabled && ruleNeeded.Visibility == Visibility.Visible
            && ruleNeeded.Text == SmartCollectionWizardViewModel.RuleNeededMessage,
            "the disabled Save control explains the missing rule");
        var empty = (TextBlock)page.FindName("PreviewEmptyTitle");
        Check(empty.Text == "Add a rule to see what it matches", "the wizard asks for a rule: " + empty.Text);

        async Task Preview(string field, string op, object? value)
        {
            var rule = vm.Rules[0]; rule.Field = field; rule.Op = op; rule.Value = value;
            var editor = Field<QueryFilterEditor>(page, "_rulesEditor");
            ((Action?)typeof(QueryFilterEditor).GetField("Changed", Private)!.GetValue(editor))?.Invoke();
            Field<DispatcherTimer?>(page, "_previewDebounceTimer")?.Stop();
            await (Task)Call(page, "RunPreviewAsync", false)!; await Task.Delay(200);
            Check(save.IsEnabled == page.CanSave, "the actual Save control follows rule validity");
        }
        async Task ReachDetails(string scenario)
        {
            Check(next.Visibility == Visibility.Visible && next.IsEnabled, scenario + " permits Next: Details");
            Invoke(next);
            await Until(() => save.Visibility == Visibility.Visible && ((FrameworkElement)page.FindName("DetailsStepPanel")).Visibility == Visibility.Visible,
                scenario + " reaches Details");
            Check(save.IsEnabled, scenario + " exposes an enabled Save control");
        }
        await Preview("genre", "contains", "Drama");
        Check(queries() == 1 && page.CanSave, "a complete rule previews once and enables Create: queries " + queries());
        Check(save.IsEnabled && ruleNeeded.Visibility == Visibility.Collapsed, "a complete rule enables the Save control and clears its guidance");
        Check(vm.PreviewTotal == 0 && !vm.IsPreviewing && vm.ErrorMessage == null, "the successful preview has zero matches");
        await ReachDetails("a zero-match preview");
        Invoke((Button)page.FindName("BackToFiltersButton"));
        await Until(() => next.Visibility == Visibility.Visible, "back to Filters");
        vm.Title = "";
        Check(!save.IsEnabled, "clearing the title disables the Save control");
        vm.Title = "Wizard fixture";
        Check(save.IsEnabled, "restoring the title enables the Save control");
        vm.IsSaving = true;
        Check(!save.IsEnabled, "saving disables the Save control");
        vm.IsSaving = false;
        await Preview("year", "gte", 0);
        Check(queries() == 2 && page.CanSave, "zero is a value in the wizard: queries " + queries());
        await Preview("watched", "is", false);
        Check(queries() == 3 && page.CanSave, "false is a value in the wizard: queries " + queries());
        await Preview("year", "between", new object[] { 1990, "" });
        Check(queries() == 3 && !page.CanSave, "an open range sends nothing and blocks Create: queries " + queries());
        Check(!next.IsEnabled, "an incomplete range blocks Next: Details");
        await Preview("genre", "contains", "");
        Check(queries() == 3 && !page.CanSave, "a blank rule sends nothing: queries " + queries());
        Check(!next.IsEnabled, "a blank rule blocks Next: Details");

        var posts = wire.Creates.Count;
        await vm.SaveAsync();
        Check(wire.Creates.Count == posts && !string.IsNullOrEmpty(vm.ErrorMessage), "saving without a rule posts nothing: " + vm.ErrorMessage);
        // Guided filters for a different field leave the wizard's initial empty genre row behind.
        vm.RuleDefinition.Groups[0].Rules.Add(new() { Field = "genre", Op = "contains", Value = "" });
        await Preview("year", "gte", 2000);
        var groupsJson = Uri.UnescapeDataString(wire.CatalogQueries[^1].Split("&groups=", 2)[1].Split('&')[0]);
        using (var preview = JsonDocument.Parse(groupsJson))
            CheckOnlyRule(preview.RootElement, "year", "gte", "2000");
        Check(vm.RuleDefinition.Groups[0].Rules.Count == 2, "preview sanitization keeps the wizard draft intact");

        wire.FailCatalogPreview = true;
        try { await Preview("genre", "contains", "Drama"); }
        finally { wire.FailCatalogPreview = false; }
        Check(vm.PreviewTotal == 0 && !vm.IsPreviewing && vm.ErrorMessage?.StartsWith("Preview failed:") == true,
            "the preview failure leaves zero matches and an error");
        await ReachDetails("a failed preview");
        Invoke(save);
        await Until(() => wire.Creates.Count == posts + 1 && !vm.IsSaving, "wizard collection created from Details");
        Check(wire.Creates.Count == posts + 1 && wire.Creates[^1].Contains("Drama"), "a complete wizard rule is posted: " + (wire.Creates.Count > posts ? wire.Creates[^1] : "(none)"));
        using (var created = JsonDocument.Parse(wire.Creates[^1]))
            CheckOnlyRule(created.RootElement.GetProperty("query_definition").GetProperty("groups"), "genre", "contains", "Drama");
        Program.Log("PASS: smart wizard previews and saves only with a complete rule (zero/false valid, blank and open ranges invalid).");
    }

    private static async Task RulelessSmartMetadataAsync(Frame frame, Wire wire)
    {
        foreach (var wizard in new[] { false, true })
        {
            await Task.Delay(600); // Let any prior save finish its queued navigation.
            frame.BackStack.Clear();
            var previews = wire.Previews.Count + wire.CatalogQueries.Count;
            var updates = wire.Updates.Count;
            Button save;
            Func<bool> isSaving;
            if (wizard)
            {
                frame.Navigate(typeof(SmartCollectionWizardPage), new SmartCollectionWizardNavigationArgs(CollectionId: "ruleless"));
                var page = (SmartCollectionWizardPage)frame.Content;
                isSaving = () => page.ViewModel.IsSaving;
                await Until(() => Field<bool>(page, "_loaded") && !page.ViewModel.IsLoading
                    && page.ViewModel.Title == "Legacy smart" && Field<QueryFilterEditor?>(page, "_rulesEditor") != null, "ruleless wizard load");
                page.ViewModel.Title = "Renamed legacy"; page.ViewModel.IsShared = true;
                var next = (Button)page.FindName("ContinueButton");
                Check(next.IsEnabled, "an existing ruleless collection can reach Details");
                Invoke(next);
                save = (Button)page.FindName("SaveButton");
                await Until(() => save.Visibility == Visibility.Visible
                    && ((FrameworkElement)page.FindName("DetailsStepPanel")).Visibility == Visibility.Visible, "ruleless wizard reaches Details");
                Check(save.Visibility == Visibility.Visible && save.IsEnabled, "ruleless Details permits a metadata save");
                Check(((TextBlock)page.FindName("RuleNeededText")).Visibility == Visibility.Collapsed, "ruleless metadata edits have no create-time rule warning");
                wire.RejectRulelessUpdate = true;
                try
                {
                    Invoke(save);
                    await Until(() => wire.Updates.Count == updates + 1 && !page.ViewModel.IsSaving, "ruleless update rejection");
                    Check(page.ViewModel.ErrorMessage?.StartsWith("Failed to save smart collection:") == true
                        && save.IsEnabled, "server validation is reported and metadata save remains retryable");
                }
                finally { wire.RejectRulelessUpdate = false; }
                updates++;
            }
            else
            {
                frame.Navigate(typeof(CollectionEditorPage), "ruleless");
                var page = (CollectionEditorPage)frame.Content;
                isSaving = () => page.ViewModel.IsSaving;
                await Until(() => page.ViewModel.CollectionId == "ruleless" && !page.ViewModel.IsLoading
                    && Field<QueryRulesEditor?>(page, "_rulesEditor") != null, "ruleless editor load");
                page.ViewModel.Name = "Renamed legacy"; page.ViewModel.IsShared = true;
                save = (Button)page.FindName("SaveButton");
                await Until(() => save.IsEnabled, "ruleless editor metadata save enabled");
                Check(!Field<TextBlock>(page, "_editorFooterStatus").Text.Contains("Add a rule"), "existing metadata edits do not show the create-time footer warning");
            }
            await Task.Delay(900);
            Check(wire.Previews.Count + wire.CatalogQueries.Count == previews, "ruleless existing collections still send no preview");
            Invoke(save);
            await Until(() => wire.Updates.Count == updates + 1 && !isSaving(), "ruleless metadata update");
            using var patch = JsonDocument.Parse(wire.Updates[^1]);
            Check(patch.RootElement.GetProperty("name").GetString() == "Renamed legacy"
                && patch.RootElement.GetProperty("is_shared").GetBoolean(), "ruleless metadata changes are sent");
            var query = patch.RootElement.GetProperty("query_definition");
            Check(query.GetProperty("groups").GetArrayLength() == 0 && query.GetProperty("match").GetString() == "any"
                && query.GetProperty("future_option").GetBoolean() && !query.TryGetProperty("sort", out _)
                && !query.TryGetProperty("limit", out _), "metadata update resends the stored ruleless query without editor defaults");
        }
    }

    // A stored sort field the wizard does not list stays selected, so a rename resends it unchanged.
    private static async Task WizardStoredSortAsync(Frame frame, Wire wire)
    {
        await Task.Delay(600); // Let any prior save finish its queued navigation.
        frame.BackStack.Clear();
        var updates = wire.Updates.Count;
        frame.Navigate(typeof(SmartCollectionWizardPage), new SmartCollectionWizardNavigationArgs(CollectionId: "future-sort"));
        var page = (SmartCollectionWizardPage)frame.Content;
        var sort = (ComboBox)page.FindName("SortFieldCombo");
        await Until(() => Field<bool>(page, "_loaded") && !page.ViewModel.IsLoading
            && page.ViewModel.Title == "Future sort" && sort.Items.Count > 0, "future-sort wizard load");
        await Task.Delay(900);
        Check(page.ViewModel.SortField == "future_score" && (sort.SelectedItem as ComboBoxItem)?.Tag as string == "future_score",
            "the wizard keeps a stored sort field it does not list: " + page.ViewModel.SortField);
        page.ViewModel.Title = "Renamed future sort";
        await page.ViewModel.SaveAsync();
        Check(wire.Updates.Count == updates + 1, "the renamed collection is saved: " + page.ViewModel.ErrorMessage);
        using var patch = JsonDocument.Parse(wire.Updates[^1]);
        var stored = patch.RootElement.GetProperty("query_definition").GetProperty("sort");
        Check(patch.RootElement.GetProperty("name").GetString() == "Renamed future sort"
            && stored.GetProperty("field").GetString() == "future_score" && stored.GetProperty("order").GetString() == "asc",
            "a rename resends the stored sort: " + stored);
        Program.Log("PASS: the wizard keeps a stored sort field it does not list and a rename resends it unchanged.");
    }

    // ----- G5 -----

    private static async Task TrendingShowAsync(StackPanel parent)
    {
        var config = new Dictionary<string, object> { ["source"] = "tmdb", ["window"] = "week" };
        var host = new StackPanel { Width = 600 }; var validation = new TextBlock();
        var build = typeof(RecipeGalleryDialog).GetMethod("BuildParameterFieldsAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        await (Task)build.Invoke(null, [new RecipeDefinition { Type = "trending_discover" }, config, host, validation])!;
        parent.Children.Add(host); await Task.Delay(100);
        try
        {
            var show = Descendants<ComboBox>(host).Single(combo => combo.Header?.ToString() == "Show");
            Check(show.Items.Select(item => item.ToString()).SequenceEqual(["Both", "Movies", "TV shows"]), "Show offers Both, Movies and TV shows");
            Check(show.SelectedIndex == 0 && !config.ContainsKey("filter_type"), "Both is selected and leaves filter_type unset");
            show.SelectedIndex = 1;
            Check(config["filter_type"].ToString() == "movie", "Movies saves filter_type=movie");
            show.SelectedIndex = 2;
            Check(config["filter_type"].ToString() == "series", "TV shows saves filter_type=series");
            show.SelectedIndex = 0;
            Check(!config.ContainsKey("filter_type") && config["window"].ToString() == "week" && config["source"].ToString() == "tmdb", "Both removes filter_type and keeps the period");

            var stored = new Dictionary<string, object> { ["window"] = "day", ["filter_type"] = JsonSerializer.Deserialize<JsonElement>("\"series\"") };
            var storedHost = new StackPanel { Width = 600 };
            await (Task)build.Invoke(null, [new RecipeDefinition { Type = "trending_discover" }, stored, storedHost, validation])!;
            parent.Children.Add(storedHost); await Task.Delay(100);
            var storedShow = Descendants<ComboBox>(storedHost).Single(combo => combo.Header?.ToString() == "Show");
            Check(storedShow.SelectedIndex == 2 && stored.ContainsKey("filter_type"), "a saved TV shows row opens on TV shows without rewriting it");
            parent.Children.Remove(storedHost);
        }
        finally { parent.Children.Remove(host); }
        Program.Log("PASS: Trending worldwide shows the Show selector, writes/clears filter_type and opens a saved value untouched.");
    }

    // ----- G9 -----

    private static async Task CalendarBadgesAsync(Frame frame, CalendarViewModel model)
    {
        model.Days.Clear();
        var today = DateTime.Today.ToString("yyyy-MM-dd");
        model.Days.Add(new() { Date = today, Items = [
            new() { ContentId = "digital-film", Type = "movie", Title = "Digital Feature", Badges = ["digital"] },
            new() { ContentId = "physical-film", Type = "movie", Title = "Physical Feature", Badges = ["physical"] },
            new() { ContentId = "finale-ep", Type = "episode", Title = "Finale Show", Badges = ["finale"] },
            new() { ContentId = "premiere-ep", Type = "episode", Title = "Premiere Show", Badges = ["series_premiere"] }] });
        frame.Navigate(typeof(CalendarPage)); var page = (CalendarPage)frame.Content;
        await Until(() => Descendants<TextBlock>(page).Any(text => text.Text == "PHYSICAL"), "calendar badges"); await Task.Delay(200);

        (Border Pill, TextBlock Label) Pill(string label)
        {
            var text = Descendants<TextBlock>(page).First(candidate => candidate.Text == label);
            return ((Border)VisualTreeHelper.GetParent(text), text);
        }
        static string Rgba(Brush brush) => brush is SolidColorBrush { Color: var c } ? $"{c.A:X2}{c.R:X2}{c.G:X2}{c.B:X2}" : "?";
        void Expect(string label, string background, string outline, string foreground)
        {
            var (pill, text) = Pill(label);
            Check(Rgba(pill.Background) == background && Rgba(pill.BorderBrush) == outline && Rgba(text.Foreground) == foreground,
                $"{label} pill uses the WebUI palette: bg={Rgba(pill.Background)} border={Rgba(pill.BorderBrush)} text={Rgba(text.Foreground)}");
        }
        Expect("DIGITAL", "E6082F49", "8C075985", "FFF0F9FF");
        Expect("PHYSICAL", "E6022C22", "8C065F46", "FFECFDF5");
        Expect("FINALE", "E6431407", "8C9A3412", "FFFFF7ED");
        var premiere = Pill("PREMIERE");
        Check(Rgba(premiere.Pill.Background) != "E6082F49", "premiere keeps its accent style");
        Program.Log("PASS: Calendar draws labelled Digital and Physical release badges in the WebUI sky and emerald palettes, keeping Finale and Premiere.");
    }

    // ----- G11 -----

    private static async Task FailedSyncRefreshAsync(SiloApiClient client, CollectionsApi collections, CatalogApi catalog, SettingsApi settings, AuthService auth, Wire wire)
    {
        CollectionEditorViewModel NewViewModel() => new(collections, catalog, settings, auth);
        async Task<CollectionEditorViewModel> LoadedAsync()
        {
            wire.SyncState = "ok"; wire.FailSync = true; wire.HoldCollectionRead = null;
            var loaded = NewViewModel(); await loaded.LoadExistingCommand.ExecuteAsync("synced");
            Check(loaded.LastSyncSummary == "ok · Matched 12 titles", "the saved status loads: " + loaded.LastSyncSummary);
            return loaded;
        }

        // The recorded failure appears after a failed Sync now, and unsaved edits remain.
        var vm = await LoadedAsync();
        vm.Name = "Edited while syncing";
        wire.SyncState = "failed";
        await vm.SyncNowCommand.ExecuteAsync(null);
        Check(vm.ErrorMessage?.StartsWith("Sync failed") == true, "the failed sync is reported: " + vm.ErrorMessage);
        Check(vm.LastSyncSummary == "failed · The MDBList list is private", "the saved status shows the recorded failure: " + vm.LastSyncSummary);
        Check(vm.SourceLastNote == "The MDBList list is private" && vm.Name == "Edited while syncing", "the note refreshes and the unsaved name is kept");

        // A read that returns after the editor left the collection is dropped.
        vm = await LoadedAsync(); wire.SyncState = "failed"; wire.HoldCollectionRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var departed = vm.SyncNowCommand.ExecuteAsync(null);
        await Until(() => wire.CollectionReadsHeld > 0, "held re-read");
        vm.InvalidateEditorLoads();
        wire.HoldCollectionRead.SetResult(); await departed;
        Check(vm.LastSyncSummary == "ok · Matched 12 titles", "a re-read that returns after the editor moved on is ignored: " + vm.LastSyncSummary);

        // So is one that returns after the account or profile authority changed.
        vm = await LoadedAsync(); wire.SyncState = "failed"; wire.HoldCollectionRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var retired = vm.SyncNowCommand.ExecuteAsync(null);
        await Until(() => wire.CollectionReadsHeld > 1, "second held re-read");
        client.InvalidateAccessContext();
        wire.HoldCollectionRead.SetResult(); await retired;
        Check(vm.LastSyncSummary == "ok · Matched 12 titles", "a re-read that returns after the access context changed is ignored: " + vm.LastSyncSummary);
        wire.HoldCollectionRead = null;
        Program.Log("PASS: a failed Sync now re-reads the recorded status without discarding unsaved edits, and stale re-reads are dropped.");
    }

    private static async Task SyncSkippedCountAsync(SiloApiClient client, CollectionsApi collections, CatalogApi catalog, SettingsApi settings, AuthService auth, Wire wire)
    {
        wire.SyncState = "ok"; wire.FailSync = false; wire.SyncUnmatched = 5; wire.HoldCollectionRead = null;
        var vm = new CollectionEditorViewModel(collections, catalog, settings, auth);
        await vm.LoadExistingCommand.ExecuteAsync("synced");
        Check(vm.LastSyncSummary == "ok · Matched 12 titles", "skipped: initial load: " + vm.LastSyncSummary);

        // Successful sync with skipped titles
        await vm.SyncNowCommand.ExecuteAsync(null);
        Check(vm.SyncSkippedTitles == 5, "skipped: success sets the count: " + vm.SyncSkippedTitles);

        // Failed sync clears the count
        wire.FailSync = true; wire.SyncState = "failed";
        await vm.SyncNowCommand.ExecuteAsync(null);
        Check(vm.SyncSkippedTitles == null, "skipped: failure clears the count: " + vm.SyncSkippedTitles);
        Check(vm.ErrorMessage?.StartsWith("Sync failed") == true, "skipped: failure shows error: " + vm.ErrorMessage);
        Check(vm.LastSyncSummary == "failed · The MDBList list is private", "skipped: failure shows recorded status: " + vm.LastSyncSummary);

        Program.Log("PASS: a successful sync with skipped titles followed by a failed sync clears the skipped count.");
    }

    // ----- G12 -----

    private static async Task EpisodeLinkScopeAsync(NavigationService navigation, Frame frame)
    {
        var page = new ItemDetailPage { Width = 900, Height = 700 };
        var root = new Grid(); var cards = new Grid { Width = 400, Height = 400, HorizontalAlignment = HorizontalAlignment.Right };
        root.Children.Add(page); root.Children.Add(cards); frame.Content = root; await Task.Delay(150);
        page.ViewModel.Item = new() { ContentId = "show", Type = "series", Title = "Show" };
        typeof(ItemDetailViewModel).GetProperty("LibraryId")!.SetValue(page.ViewModel, 7);
        Type? destination = null; object? arguments = null;
        navigation.NavigationRequestHandler = (type, args) => { destination = type; arguments = args; return true; };
        try
        {
            async Task<object?> ClickAsync(Episode episode)
            {
                destination = null; arguments = null;
                var card = (FrameworkElement)typeof(ItemDetailPage).GetMethod("CreateEpisodeCard", Private)!.Invoke(page, [episode, false])!;
                cards.Children.Clear(); cards.Children.Add(card);
                await Task.Delay(150);
                Invoke(Descendants<Button>(card).First(button => button.Tag?.ToString() == episode.ContentId));
                await Until(() => destination != null, "episode navigation");
                return arguments;
            }
            var withFile = await ClickAsync(new Episode { ContentId = "ep-file", SeasonNumber = 1, EpisodeNumber = 1, Title = "Has a file", Files = [new EpisodeFile { FileId = 4 }] });
            Check(withFile is ItemDetailNavigationArgs { ContentId: "ep-file", LibraryId: 7 }, "an episode with a file opens inside the library: " + Describe(withFile));
            var withoutFile = await ClickAsync(new Episode { ContentId = "ep-bare", SeasonNumber = 1, EpisodeNumber = 2, Title = "No file here", Files = [] });
            Check(withoutFile is string { Length: > 0 } id && id == "ep-bare", "an episode with no file opens without the library: " + Describe(withoutFile));
        }
        finally { navigation.NavigationRequestHandler = null; }
        Program.Log("PASS: episode cards keep the library only when the list entry has a file.");
    }

    // ----- helpers -----

    private static void CheckOnlyRule(JsonElement groups, string field, string op, string value)
    {
        Check(groups.GetArrayLength() == 1, "only the populated group is sent");
        var rules = groups[0].GetProperty("rules");
        Check(rules.GetArrayLength() == 1, "blank and incomplete rows are not sent alongside a complete rule");
        Check(rules[0].GetProperty("field").GetString() == field && rules[0].GetProperty("op").GetString() == op
            && rules[0].GetProperty("value").ToString() == value, "the filled rule survives sanitization");
    }

    private static string Describe(object? value) => value switch { null => "null", string text => "'" + text + "'", _ => value.ToString() ?? "?" };
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException("Viewer actions: " + message); }
    private static async Task Until(Func<bool> ready, string what)
    {
        for (var attempt = 0; attempt < 240 && !ready(); attempt++) await Task.Delay(25);
        if (!ready()) throw new InvalidOperationException("Viewer actions did not reach: " + what);
    }
    private static void Invoke(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
    private static void Invoke(MenuFlyoutItem item) => ((IInvokeProvider)new MenuFlyoutItemAutomationPeer(item).GetPattern(PatternInterface.Invoke)).Invoke();
    private static IEnumerable<MenuFlyoutItem> OpenMenuItems(UIElement owner)
        => VisualTreeHelper.GetOpenPopupsForXamlRoot(owner.XamlRoot).SelectMany(popup => Descendants<MenuFlyoutItem>(popup.Child));
    private static T Field<T>(object target, string name) => (T)target.GetType().GetField(name, Private)!.GetValue(target)!;
    private static void Set(object target, string name, object value) => target.GetType().GetField(name, Private)!.SetValue(target, value);
    private static object? Call(object target, string name, params object?[] args) => target.GetType().GetMethod(name, Private)!.Invoke(target, args);
    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private sealed class Services(IServiceProvider fallback, Dictionary<Type, Func<object>> factories) : IServiceProvider
    {
        public object? GetService(Type type) => factories.TryGetValue(type, out var factory) ? factory() : fallback.GetService(type);
    }

    private sealed class Wire : HttpMessageHandler
    {
        internal bool ContinuationHeld, ReadBeforeDismissal; internal bool HoldAnyContinuation;
        internal bool FailCatalogPreview;
        internal bool RejectRulelessUpdate;
        internal TaskCompletionSource ReleaseContinuation = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly List<(string Path, string Body)> Dismissals = [];
        internal readonly List<string> Undos = [];
        internal readonly List<string> Previews = [], Creates = [], CatalogQueries = [], Updates = [];
        internal string SyncState = "ok"; internal bool FailSync = true;
        internal int SyncUnmatched;
        internal TaskCompletionSource? HoldUndo; internal bool FailUndo, FailSectionReads; internal int UndosAnswered;
        internal TaskCompletionSource? HoldDismissal;
        internal TaskCompletionSource? HoldCollectionRead; internal int CollectionReadsHeld;
        private readonly HashSet<string> _dismissed = [];
        internal void ClearDismissed() => _dismissed.Clear();
        private static readonly JsonSerializerOptions Snake = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

        private static object Card(string id, string type, string title, string? series = null, string? source = null, string? stamp = null)
            => new { content_id = id, type, title, series_id = series, series_title = series == null ? null : "Show", item_source = source, progress_updated_at = stamp, user_state = new { played = false } };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.Host != "viewer-actions.invalid") throw new InvalidOperationException("Unexpected external network.");
            var path = request.RequestUri.AbsolutePath; var query = request.RequestUri.Query;
            var status = HttpStatusCode.OK; object body = new { items = Array.Empty<object>(), page = new { has_more = false } };
            string? text = request.Content == null ? null : await request.Content.ReadAsStringAsync(ct);

            if (path.StartsWith("/api/v2/home/dismissals/"))
            {
                if (request.Method == HttpMethod.Delete)
                {
                    Undos.Add(path);
                    if (FailUndo)
                    {
                        if (HoldUndo != null) await HoldUndo.Task;
                        return new(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{\"message\":\"Try again\"}") };
                    }
                    var undoId = path[(path.LastIndexOf('/') + 1)..]; _dismissed.Remove(undoId);
                    if (undoId.StartsWith("show-")) { _dismissed.Remove("show-a"); _dismissed.Remove("show-b"); }
                    if (HoldUndo != null) await HoldUndo.Task.WaitAsync(ct);
                    UndosAnswered++;
                    return new(HttpStatusCode.NoContent);
                }
                Dismissals.Add((path, text ?? ""));
                var itemId = path[(path.LastIndexOf('/') + 1)..]; _dismissed.Add(itemId);
                if (itemId.StartsWith("show-")) { _dismissed.Add("show-a"); _dismissed.Add("show-b"); }
                if (itemId.StartsWith("off-prefix-") && itemId.EndsWith("-001"))
                    _dismissed.Add(itemId[..^3] + "090");
                if (HoldDismissal is { } held) await held.Task;
                return new(HttpStatusCode.NoContent);
            }
            if (path == "/api/v2/catalog")
            {
                if (query.Contains("source=query"))
                {
                    CatalogQueries.Add(query);
                    if (FailCatalogPreview) return new(HttpStatusCode.ServiceUnavailable)
                    {
                        Content = new StringContent("{\"code\":\"dependency_unavailable\",\"message\":\"Preview unavailable\"}")
                    };
                }
                if (FailSectionReads) return new(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{\"message\":\"Try again\"}") };
                var section = Query(query, "section_id");
                if (section.StartsWith("race-") || section.StartsWith("off-prefix-") || section.StartsWith("one-row-"))
                {
                    var seek = int.Parse(Query(query, "seek")); var limit = int.Parse(Query(query, "limit"));
                    string[] Row() => Enumerable.Range(1, 130).Select(index => $"{section}-{index:000}").Where(id => !_dismissed.Contains(id)).ToArray();
                    var row = Row();
                    if (section.StartsWith("race-") && (seek == 60 || (HoldAnyContinuation && seek > 0)) && !ContinuationHeld)
                    {
                        ContinuationHeld = true;
                        // Intentionally ignore cancellation so acceptance must retire the generation too.
                        await ReleaseContinuation.Task;
                        if (!ReadBeforeDismissal) row = Row();
                    }
                    var show = section.StartsWith("off-prefix-"); var pair = section.StartsWith("one-row-");
                    var window = row.Skip(seek).Take(limit).Select(id => Card(id, show || pair ? "episode" : "movie", id,
                        show ? (id.EndsWith("-001") || id.EndsWith("-090") ? section + "-show" : id + "-show")
                            : pair ? (id.EndsWith("-001") || id.EndsWith("-002") ? section + "-show" : id + "-show") : null,
                        section.EndsWith("-nu") ? "next_up" : "in_progress", "2026-11-09T10:00:00Z")).ToArray();
                    return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { items = window, total = row.Length, has_more = seek + window.Length < row.Length, total_exact = true, snapshot = "fixture" }, Snake)) };
                }
                object[] items = section switch
                {
                    "cw" => [Card("film", "movie", "Resume film", null, "in_progress", "2026-11-09T10:00:00Z"),
                        Card("show-a", "episode", "Show A", "show", "in_progress", "2026-11-09T11:00:00Z"),
                        Card("show-b", "episode", "Show B", "show", "in_progress", "2026-11-09T12:00:00Z"),
                        Card("no-stamp", "movie", "No stamp", null, "in_progress", null)],
                    "nu" => [Card("nu-ep", "episode", "Next episode", "nu-show", "next_up"), Card("nu-orphan", "episode", "Orphan episode", null, "next_up")],
                    "plain" => [Card("plain-film", "movie", "Plain film")],
                    _ when section.StartsWith("books-") => [
                        Card(section[6..] + "-one", section[6..], "First book", "books", "in_progress", "2026-11-09T10:00:00Z"),
                        Card(section[6..] + "-two", section[6..], "Second book", "books", "in_progress", "2026-11-09T10:00:00Z")],
                    _ => [],
                };
                items = items.Where(item => !_dismissed.Contains(JsonSerializer.SerializeToElement(item, Snake).GetProperty("content_id").GetString()!)).ToArray();
                var total = items.Length;
                var offset = int.TryParse(Query(query, "seek"), out var parsedOffset) ? parsedOffset : 0;
                var pageSize = int.TryParse(Query(query, "limit"), out var parsedLimit) ? parsedLimit : 60;
                items = items.Skip(offset).Take(pageSize).ToArray();
                body = new { items, total, has_more = offset + items.Length < total, total_exact = true, snapshot = "fixture" };
            }
            else if (path == "/api/v2/collections/preview") { Previews.Add(text ?? ""); body = new { items = Array.Empty<object>(), total = 0 }; }
            else if (path == "/api/v2/collections" && request.Method == HttpMethod.Post)
            {
                Creates.Add(text ?? "");
                body = new { id = "created", name = "Created", collection_type = "smart", creator_profile_id = "fixture" };
            }
            else if (path == "/api/v2/collections/ruleless")
            {
                if (request.Method == HttpMethod.Patch)
                {
                    Updates.Add(text ?? "");
                    if (RejectRulelessUpdate) return new(HttpStatusCode.UnprocessableEntity)
                    {
                        Content = new StringContent("{\"code\":\"validation_error\",\"message\":\"Add at least one rule.\"}")
                    };
                }
                body = new { id = "ruleless", name = "Legacy smart", collection_type = "smart", creator_profile_id = "fixture",
                    query_definition = new { match = "any", groups = Array.Empty<object>(), future_option = true } };
            }
            else if (path == "/api/v2/collections/future-sort")
            {
                if (request.Method == HttpMethod.Patch) Updates.Add(text ?? "");
                body = new { id = "future-sort", name = "Future sort", collection_type = "smart", creator_profile_id = "fixture",
                    query_definition = new { match = "all", groups = new[] { new { match = "all", rules = new[] { new { field = "genre", op = "contains", value = "Drama" } } } },
                        sort = new { field = "future_score", order = "asc" } } };
            }
            else if (path == "/api/v2/collections/capabilities") body = new { imports = true, import_sources = new[] { "mdblist" }, item_reorder = true };
            else if (path == "/api/v2/collections/synced/sync")
            {
                if (FailSync) { status = HttpStatusCode.ServiceUnavailable; body = new { code = "dependency_unavailable", message = "The MDBList list is private" }; }
                else body = new { status = "ok", message = "Matched", items_matched = 12, items_unmatched = SyncUnmatched };
            }
            else if (path == "/api/v2/collections/synced")
            {
                if (HoldCollectionRead != null) { CollectionReadsHeld++; await HoldCollectionRead.Task; }
                var failed = SyncState == "failed";
                body = new
                {
                    id = "synced", name = "Synced fixture", collection_type = "mdblist", creator_profile_id = "fixture",
                    source_url = "https://mdblist.com/lists/fixture/list/", source_config = new { max_items = 100 }, sync_schedule = "daily",
                    last_sync_at = failed ? "2026-11-10T09:00:00Z" : "2026-11-09T09:00:00Z",
                    last_sync_status = failed ? "failed" : "ok", last_sync_message = failed ? "The MDBList list is private" : "Matched 12 titles",
                    item_count = 12, updated_at = "2026-11-10T00:00:00Z",
                };
            }
            else if (path == "/api/v2/profiles") body = new { items = new[] { new { id = "fixture", name = "Primary", is_primary = true } } };

            var reply = new HttpResponseMessage(status) { Content = new StringContent(JsonSerializer.Serialize(body, Snake)) };
            reply.Headers.ETag = new("\"viewer-actions\"");
            return reply;
        }

        private static string Query(string query, string key)
            => query.TrimStart('?').Split('&').Select(pair => pair.Split('=', 2)).Where(pair => pair[0] == key).Select(pair => Uri.UnescapeDataString(pair.Length > 1 ? pair[1] : "")).FirstOrDefault() ?? "";
    }
}
