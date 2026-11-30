using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Runtime.InteropServices.WindowsRuntime;
using SiloPlayer;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Messaging;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;

internal static class Oct24HomeNativeFixture
{
    internal static async Task RunAsync(StackPanel parent, bool continueWatching = false)
    {
        var field = typeof(App).GetField("_services", BindingFlags.Static | BindingFlags.NonPublic)!;
        var previous = (IServiceProvider)field.GetValue(null)!;
        using var wire = new Wire { ContinueWatching = continueWatching }; using var http = new HttpClient(wire);
        using var images = new ImageService(Path.Combine(Program.ResultDirectory, "home-images"));
        var client = new SiloApiClient(http); client.SetBaseUrl("https://home-warm.fixture.invalid");
        using var auth = new AuthService(client, new AuthApi(client)); auth.SelectProfile("alpha");
        using var spoilers = new EpisodeSpoilerPreferences(new SettingsApi(client));
        var firstOwner = client.CaptureContext();
        var vm = new HomeViewModel(new HomeApi(client), auth);
        var navigation = new NavigationService();
        var events = new EventChannelClient(client, auth);
        var local = new SettingsService(Path.Combine(Program.ResultDirectory, "home-local"));
        field.SetValue(null, new Services(previous, vm, auth, navigation, events, local, new CatalogApi(client), client, http, images, spoilers));
        var frame = new Frame { Width = 1200, Height = 750, CacheSize = 8 };
        navigation.Frame = frame; parent.Children.Add(frame);
        try
        {
            navigation.Navigate<HomePage>();
            if (continueWatching)
            {
                await VerifyContinueWatchingReturnAsync(frame, navigation, vm, wire);
                return;
            }
            await WaitUntil(() => frame.Content is HomePage p && vm.Sections.Count == 8 && vm.Sections.All(s => s.LoadCompleted)
                && ((StackPanel)p.FindName("SectionsPanel")).Children.Count == 8);
            await Task.Delay(120);
            var page = (HomePage)frame.Content;
            var panel = (StackPanel)page.FindName("SectionsPanel");
            var rows = panel.Children.ToArray();
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_HOME_GUARDS_ONLY") == "1")
            {
                var row = (SectionRow)rows[0]; var section = row.Section!;
                section.Items.Add(new() { ContentId = "temporary", Type = "movie", Title = "Temporary" });
                row.Section = null;
                await Task.Delay(80);
                row.Section = section; section.Items.RemoveAt(section.Items.Count - 1);
                await Task.Delay(80);
                Program.Log("PASS: queued section collection callback ignores a retired/null section.");
                return;
            }
            var repeater = (ItemsRepeater)((SectionRow)rows[0]).FindName("CardsRepeater");
            await WaitUntil(() => repeater.TryGetElement(0) is FrameworkElement { IsLoaded: true });
            var card = repeater.TryGetElement(0);
            var itemsSource = repeater.ItemsSource;
            await WaitUntil(() => ((Image)((PosterCard)card!).FindName("PosterImage")).Source is Microsoft.UI.Xaml.Media.Imaging.BitmapImage { PixelWidth: > 0 });
            // Pixel metadata can arrive before ImageOpened/native composition.
            // Capture a rendered card before testing retention of seen artwork.
            await MediaParityNativeFixture.CaptureAsync((FrameworkElement)card!, "home-warm-before.png");
            var artwork = ((Image)((PosterCard)card!).FindName("PosterImage")).Source;
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_HOME_CATCHUP_ONLY") == "1")
            {
                var retained = vm.Sections.ToArray();
                var refreshedContext = client.InvalidateAccessContext();
                await page.CatchUpAfterReconnectAsync(refreshedContext);
                await WaitUntil(() => vm.Sections.All(section => section.LoadCompleted));
                Require(retained.SequenceEqual(vm.Sections), "Transport catch-up discarded retained view-model rows.");
                navigation.Navigate(typeof(Page)); await Task.Delay(60); navigation.GoBack(); await Task.Delay(120);
                Require(rows.SequenceEqual(panel.Children), "Transport catch-up rebuilt unchanged native Home rows on return.");
                Require(ReferenceEquals(card, repeater.TryGetElement(0)), "Transport catch-up rebuilt unchanged native Home cards.");
                Program.Log("PASS: intentional reconnect read-generation catch-up retains the same native rows/cards across Home return.");
                // A reconnect catch-up while another page is open must not blank Home on return: the
                // owner is the same, so the rows stay mounted and are read again in place.
                var blanked = false; var skeleton = false;
                void OnRows(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) { if (vm.Sections.Count == 0) blanked = true; }
                void OnLoading(object? sender, System.ComponentModel.PropertyChangedEventArgs e) { if (e.PropertyName == nameof(HomeViewModel.IsLoading) && vm.IsLoading) skeleton = true; }
                vm.Sections.CollectionChanged += OnRows; vm.PropertyChanged += OnLoading;
                navigation.Navigate(typeof(Page)); await Task.Delay(60);
                var awayReads = wire.SectionReads;
                Require(client.TryInvalidateAccessContext(client.CaptureContext(), out var caughtUp, transportCatchUp: true), "Fixture transport catch-up was refused.");
                navigation.GoBack();
                await WaitUntil(() => vm.SurfaceContext == caughtUp && wire.SectionReads >= awayReads + 8 && vm.Sections.All(section => section.LoadCompleted));
                await Task.Delay(120);
                vm.Sections.CollectionChanged -= OnRows; vm.PropertyChanged -= OnLoading;
                Require(!blanked && !skeleton, "A catch-up while Home was away blanked its rows on return.");
                Require(retained.SequenceEqual(vm.Sections), "A catch-up while Home was away discarded view-model rows.");
                Require(rows.SequenceEqual(panel.Children), "A catch-up while Home was away rebuilt native Home rows.");
                Require(ReferenceEquals(card, repeater.TryGetElement(0)), "A catch-up while Home was away rebuilt native Home cards.");
                Program.Log("PASS: a reconnect catch-up while Home was away keeps its rows and cards on return and reads them again in place.");
                client.InvalidateAccessContext(); vm.InvalidateCache(); await vm.LoadCommand.ExecuteAsync(null);
                await WaitUntil(() => vm.Sections.Count == 8 && vm.Sections.All(section => section.LoadCompleted));
                navigation.Navigate(typeof(Page)); await Task.Delay(60); navigation.GoBack(); await Task.Delay(120);
                Require(panel.Children.Count == 8 && !rows.SequenceEqual(panel.Children),
                    "An ordinary access retirement incorrectly retained permission-scoped Home controls.");
                Program.Log("PASS: an ordinary access-context retirement still replaces permission-scoped native Home controls.");
                return;
            }
            var decodedArtwork = rows.OfType<SectionRow>().Select(row => ((ItemsRepeater)row.FindName("CardsRepeater")).TryGetElement(0))
                .OfType<PosterCard>().Where(candidate => candidate.MediaItem?.ContentId == "movie0")
                .Select(candidate => ((Image)candidate.FindName("PosterImage")).Source).Where(source => source != null).ToArray();
            navigation.Navigate(typeof(Page)); await Task.Delay(80);
            navigation.GoBack(); await Task.Delay(220);
            Require(ReferenceEquals(page, frame.Content) && rows.SequenceEqual(panel.Children), "No-change control round trip rebuilt Home rows.");
            Require(ReferenceEquals(itemsSource, repeater.ItemsSource), "No-change control round trip replaced ItemsSource.");
            await WaitUntil(() => repeater.TryGetElement(0) is FrameworkElement { IsLoaded: true });
            Program.Log($"TRACE no-change Frame round trip: sameContainer={ReferenceEquals(card, repeater.TryGetElement(0))}, oldLoaded={(card as FrameworkElement)?.IsLoaded}, sameRows={rows.SequenceEqual(panel.Children)}, sameItemsSource={ReferenceEquals(itemsSource, repeater.ItemsSource)}.");
            Program.Log($"TRACE no-change artwork: sameDecoded={ReferenceEquals(artwork, ((Image)((PosterCard)repeater.TryGetElement(0)!).FindName("PosterImage")).Source)}.");
            Program.Log($"TRACE same-artwork decoded set: count={decodedArtwork.Length}, reusedPredecoded={decodedArtwork.Any(source => ReferenceEquals(source, ((Image)((PosterCard)repeater.TryGetElement(0)!).FindName("PosterImage")).Source))}, sourceNull={((Image)((PosterCard)repeater.TryGetElement(0)!).FindName("PosterImage")).Source == null}.");
            Require(decodedArtwork.Any(source => ReferenceEquals(source, ((Image)((PosterCard)repeater.TryGetElement(0)!).FindName("PosterImage")).Source)),
                "Unchanged Frame return decoded the same artwork again.");
            card = repeater.TryGetElement(0);
            var scroll = (ScrollViewer)page.FindName("ContentScrollViewer");
            scroll.ChangeView(null, 180, null, true); await Task.Delay(80);
            var offset = scroll.VerticalOffset;
            Program.Log($"TRACE scroll-only: sameContainer={ReferenceEquals(card, repeater.TryGetElement(0))}, offset={offset}, sameItemsSource={ReferenceEquals(itemsSource, repeater.ItemsSource)}.");
            card = repeater.TryGetElement(0);
            var media = vm.Sections[0].Items[0];
            navigation.Navigate(typeof(Page)); await Task.Delay(80);
            // Real stop/progress notifications change Home's revision while it
            // is cached offscreen, even when all row identities are unchanged.
            vm.Receive(new PlaybackProgressUpdated("movie0", 20, 120, false));
            navigation.GoBack(); await Task.Delay(220);
            Program.Log($"TRACE progress Frame round trip: sameContainer={ReferenceEquals(card, repeater.TryGetElement(0))}, oldLoaded={(card as FrameworkElement)?.IsLoaded}, newType={repeater.TryGetElement(0)?.GetType().Name}, sameItemsSource={ReferenceEquals(itemsSource, repeater.ItemsSource)}, sameMedia={ReferenceEquals(media, vm.Sections[0].Items[0])}, offset={scroll.VerticalOffset}.");
            Require(ReferenceEquals(page, frame.Content), "Cached Home page was discarded.");
            Require(rows.SequenceEqual(panel.Children), "Playback-return rebuilt Home's mounted row controls.");
            Require(ReferenceEquals(card, repeater.TryGetElement(0)), "Playback-return discarded unchanged artwork/card control.");
            Require(Math.Abs(scroll.VerticalOffset - offset) < 1, "Home return lost vertical scroll.");
            // Stale background data should patch the same native rows too.
            vm.InvalidateCache(); wire.ChangeOneTitle = true;
            await vm.LoadCommand.ExecuteAsync(null);
            await WaitUntil(() => vm.Sections[0].Items[0].Title == "Updated title");
            Require(rows.SequenceEqual(panel.Children), "Stale refresh rebuilt unchanged Home rows.");
            itemsSource = repeater.ItemsSource;
            wire.ChangeMetadata = true; vm.InvalidateCache(); await vm.LoadCommand.ExecuteAsync(null);
            await WaitUntil(() => vm.Sections[0].Title == "alpha renamed row0");
            Require(ReferenceEquals(itemsSource, repeater.ItemsSource), "Metadata refresh discarded the mounted item collection.");
            // Repeated back/forward, queued refresh then departure, and new
            // profile retirement must not let old callbacks mutate a new tree.
            for (var i = 0; i < 5; i++)
            {
                navigation.Navigate(typeof(Page)); vm.Receive(new PlaybackProgressUpdated("movie0", i + 21, 120, false));
                navigation.GoBack(); await Task.Delay(60);
                Require(rows.SequenceEqual(panel.Children), "Repeated warm navigation recreated Home rows.");
            }
            wire.ChangeMetadata = false;
            vm.ShowUndoBanner = true;
            navigation.Navigate(typeof(Page)); await Task.Delay(80);
            Require(((Border)page.FindName("UndoBanner")).Visibility == Visibility.Collapsed, "Departed Home applied its queued banner callback.");
            navigation.GoBack(); await Task.Delay(100);
            Require(((Border)page.FindName("UndoBanner")).Visibility == Visibility.Visible, "Returning Home did not reconcile current banner state.");
            navigation.Navigate(typeof(Page)); auth.SelectProfile("beta"); navigation.GoBack();
            await WaitUntil(() => vm.Sections.Count == 8 && vm.Sections[0].Title == "beta row0" && vm.Sections.All(s => s.LoadCompleted));
            Require(!ReferenceEquals(rows[0], panel.Children[0]), "Retired profile's Home visual leaked into new owner.");

            // Initial layout failures expose a working Retry; a valid empty
            // layout is a distinct state, and section failures retry in place.
            wire.FailLayout = true; navigation.Navigate(typeof(Page)); auth.SelectProfile("initial-error"); navigation.GoBack();
            await WaitUntil(() => vm.ErrorMessage != null && !vm.IsLoading);
            Require(vm.Sections.Count == 0, "A failed new owner retained a prior profile's Home rows.");
            wire.FailLayout = false;
            Invoke(Descendants<Button>(page).First(button => button.Content as string == "Retry"));
            await WaitUntil(() => vm.Sections.Count == 8 && vm.Sections.All(s => s.LoadCompleted));
            Require(vm.ErrorMessage == null, "Home Retry retained its initial error.");

            wire.EmptyLayout = true; navigation.Navigate(typeof(Page)); auth.SelectProfile("empty"); navigation.GoBack();
            await WaitUntil(() => !vm.IsLoading && vm.SurfaceContext?.ProfileId == "empty" && vm.Sections.Count == 0);
            await Task.Delay(80);
            Require(((FrameworkElement)page.FindName("EmptyHomeState")).Visibility == Visibility.Visible, "Valid empty Home did not show its empty state.");
            wire.EmptyLayout = false; vm.InvalidateCache(); await vm.LoadCommand.ExecuteAsync(null);
            await WaitUntil(() => vm.Sections.Count == 8 && vm.Sections.All(s => s.LoadCompleted));

            wire.FailSection = true; navigation.Navigate(typeof(Page)); auth.SelectProfile("section-error"); navigation.GoBack();
            await WaitUntil(() => vm.Sections.Count == 8 && vm.Sections[0].LoadFailed && vm.Sections.All(s => s.LoadCompleted)
                && panel.Children.FirstOrDefault() is SectionRow failed && ReferenceEquals(failed.Section, vm.Sections[0]));
            var failedRow = (SectionRow)panel.Children[0]; wire.FailSection = false;
            Invoke(Descendants<Button>(failedRow).First(button => button.Content as string == "Retry"));
            await WaitUntil(() => !vm.Sections[0].LoadFailed && vm.Sections[0].Items.Count == 10);
            Require(ReferenceEquals(failedRow, panel.Children[0]), "Retry rebuilt the existing section control.");

            wire.HoldProfile = "delayed"; navigation.Navigate(typeof(Page)); auth.SelectProfile("delayed"); navigation.GoBack();
            await wire.LayoutEntered.Task.WaitAsync(TimeSpan.FromSeconds(4));
            navigation.Navigate(typeof(Page)); auth.SelectProfile("fresh"); navigation.GoBack(); wire.ReleaseLayout.TrySetResult();
            await WaitUntil(() => vm.Sections.Count == 8 && vm.Sections.All(s => s.Title.StartsWith("fresh ", StringComparison.Ordinal) && s.LoadCompleted));
            var reads = wire.SectionReads;
            vm.Receive(new MediaSurfaceChanged(MediaSurfaceChangeKind.WatchedMarked, "movie0", context: firstOwner));
            await Task.Delay(650);
            Require(wire.SectionReads == reads, "A retired captured media event refreshed a new profile's Home.");
            var freshRepeater = (ItemsRepeater)((SectionRow)panel.Children[0]).FindName("CardsRepeater");
            await WaitUntil(() => freshRepeater.TryGetElement(0) is PosterCard fresh && ((Image)fresh.FindName("PosterImage")).Source is Microsoft.UI.Xaml.Media.Imaging.BitmapImage { PixelWidth: > 0 });
            Require(!ReferenceEquals(artwork, ((Image)((PosterCard)freshRepeater.TryGetElement(0)!).FindName("PosterImage")).Source), "Decoded artwork crossed profile ownership.");
            await VerifyRowShrinksAsync(frame, (SectionRow)panel.Children[0], freshRepeater);
            await VerifyCatalogRefreshDeadlineAsync(vm, wire);
            await VerifyItemRefreshPreemptsBurstAsync(vm, wire);
            await VerifyUserStateRefreshRowsAsync(vm, wire);
            await VerifyArtworkWorkingSetAsync(parent, wire, client, spoilers);
            Program.Log("PASS: Home unchanged/play-return row, source/card/art identity and scroll; metadata/title patches; repeated navigation; queued inactive callbacks; initial failure/Retry, empty layout, section failure/Retry; delayed retired layout, event and artwork ownership.");
        }
        finally
        {
            navigation.Navigate(typeof(Page)); vm.SetActive(false);
            CommunityToolkit.Mvvm.Messaging.WeakReferenceMessenger.Default.UnregisterAll(vm);
            parent.Children.Remove(frame); await Task.Delay(100); field.SetValue(null, previous); events.Dispose();
        }
    }
    private static void Require(bool value, string error) { if (!value) throw new InvalidOperationException(error); }

    private static async Task VerifyRowShrinksAsync(Frame frame, SectionRow row, ItemsRepeater repeater)
    {
        var frameWidth = frame.Width;
        var rowHeight = row.ActualHeight;
        var cardWidth = ((PosterCard)repeater.TryGetElement(0)!).ActualWidth;
        try
        {
            frame.Width = 580;
            await WaitUntil(() => row.ActualHeight < rowHeight - 1 &&
                repeater.TryGetElement(0) is PosterCard card && card.ActualWidth < cardWidth - 1,
                "Home row did not shrink with its poster cards at the narrower viewport.");
        }
        finally { frame.Width = frameWidth; }
        Program.Log("PASS: Home row height follows narrower poster cards.");
    }

    private static async Task VerifyItemRefreshPreemptsBurstAsync(HomeViewModel vm, Wire wire)
    {
        const string burst = "catalog:library.changed";
        var gate = (HomeRealtimeRefreshGate)typeof(HomeViewModel)
            .GetField("_realtimeRefreshGate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(vm)!;
        foreach (var item in new[] { "catalog:library.item_added", "catalog:library.changed:content_changed" })
        {
            // Seed both cooldowns: the burst is due in 25 s and the item in about 1 s.
            var now = DateTimeOffset.UtcNow;
            gate.MarkRefreshed(burst, now.AddSeconds(-5));
            gate.MarkRefreshed(item, now.AddSeconds(-1));
            wire.ChangeOneTitle = !wire.ChangeOneTitle;
            var expectedTitle = wire.ChangeOneTitle ? "Updated title" : "Movie 0";
            vm.QueueRealtimeRefresh(burst);
            vm.QueueRealtimeRefresh(item);
            vm.QueueRealtimeRefresh(burst);
            await WaitUntil(() => vm.Sections[0].Items.FirstOrDefault()?.Title == expectedTitle,
                $"Home did not apply {item} ahead of the pending scan cooldown.");
        }
        Program.Log("PASS: deferred Home item changes refresh ahead of a pending scan burst.");
    }

    private static async Task VerifyContinueWatchingReturnAsync(Frame frame, NavigationService navigation, HomeViewModel vm, Wire wire)
    {
        await WaitUntil(() => frame.Content is HomePage home &&
            ((StackPanel)home.FindName("SectionsPanel")).Children.FirstOrDefault() is SectionRow { Section.Items.Count: 20 },
            "Continue Watching did not load its initial row.");
        var page = (HomePage)frame.Content;
        var row = (SectionRow)((StackPanel)page.FindName("SectionsPanel")).Children[0];
        var repeater = (ItemsRepeater)row.FindName("CardsRepeater");
        var scroll = (ScrollViewer)row.FindName("CardsScrollViewer");
        await VerifyVisibleCardsAsync("initial Home");
        var persisted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var beforeSave = Volatile.Read(ref wire.SectionReads);
        vm.SetRealtimeVisibility(false);
        vm.QueueUserStateRefresh("user_state.changed", "progress");
        vm.Receive(new PlaybackProgressUpdated("title4", 150, 1800, false) { Persisted = persisted.Task });
        vm.SetRealtimeVisibility(true);
        try
        {
            await Task.Delay(650);
            Require(Volatile.Read(ref wire.SectionReads) == beforeSave, "Home read progress rows before the final save settled.");
        }
        finally { persisted.TrySetResult(); }
        await WaitUntil(() => Volatile.Read(ref wire.SectionReads) > beforeSave, "Home did not refresh after the final save settled.");
        await Task.Delay(450);
        Require(Volatile.Read(ref wire.SectionReads) == beforeSave + 1, "Home sent more than one progress refresh after the final save.");
        Program.Log("PASS: Home waits for the final progress save and refreshes its progress row once.");
        navigation.Navigate<SearchPage>("Space Force");
        var search = (SearchPage)frame.Content;
        var best = (ItemsRepeater)search.FindName("BestRepeater");
        await WaitUntil(() => best.TryGetElement(0) is PosterCard { MediaItem.ContentId: "space-force" }, "Series search result did not appear.");
        typeof(PosterCard).GetMethod("ActivateCard", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(best.TryGetElement(0), null);
        await WaitUntil(() => frame.Content is ItemDetailPage { ViewModel.Item.ContentId: "space-force" } && !page.IsLoaded,
            "The search result did not open the series detail page.");
        wire.PromoteMovie = true;
        vm.Receive(new PlaybackProgressUpdated("title4", 150, 1800, false));
        wire.ProgressRefresh = new(TaskCreationOptions.RunContinuationsAsynchronously);
        navigation.Navigate<HomePage>();
        try
        {
            await WaitUntil(() => ReferenceEquals(frame.Content, page) && page.IsLoaded, "Home did not reopen.");
            // The old titles should already be visible on return, including
            // before the playback refresh can supply new data and artwork.
            await VerifyVisibleCardsAsync("before refresh", waitForArtwork: false);
        }
        finally { wire.ProgressRefresh.TrySetResult(); }
        await WaitUntil(() => ReferenceEquals(frame.Content, page) && page.IsLoaded && row.Section!.Items.FirstOrDefault()?.ContentId == "title4",
            "Returning to Home did not promote the playing movie.");
        await VerifyVisibleCardsAsync("returned Home");
        Program.Log("PASS: cached Home paints the promoted movie and neighboring episodes after a playback progress refresh.");

        async Task VerifyVisibleCardsAsync(string stage, bool waitForArtwork = true)
        {
            var indices = Enumerable.Range(0, 3).ToArray(); // three full cards in the 1200-wide fixture
            if (waitForArtwork)
            {
                await WaitUntil(() => indices.All(i => repeater.TryGetElement(i) is LandscapeCard card &&
                    ReferenceEquals(card.MediaItem, row.Section!.Items[i]) &&
                    card.FindName("BackdropImage") is Image { Source: BitmapImage { PixelWidth: > 0 }, Opacity: 1 }),
                    $"{stage}: the visible cards did not bind and decode their artwork.");
                await Task.Delay(300); // allow the 250ms artwork reveal to finish
            }
            var bitmap = new RenderTargetBitmap();
            await bitmap.RenderAsync(scroll);
            var pixels = (await bitmap.GetPixelsAsync()).ToArray();
            var scale = bitmap.PixelWidth / scroll.ActualWidth;
            foreach (var i in indices)
            {
                var card = repeater.TryGetElement(i) as LandscapeCard ?? throw new InvalidOperationException($"{stage}: missing card {i}.");
                var item = row.Section!.Items[i];
                var title = (TextBlock)card.FindName("TitleText");
                Require(title.Text == (item.SeriesTitle ?? item.Title), $"{stage}: wrong title in slot {i}.");
                var origin = card.TransformToVisual(scroll).TransformPoint(new());
                // The row's card spacing: SectionRowLayout keeps it on the row's repeater; a horizontal StackLayout had it before.
                var spacing = repeater.Layout.GetType().GetProperty("Spacing") is { } layoutSpacing
                    ? (double)layoutSpacing.GetValue(repeater.Layout)!
                    : (double)repeater.Layout.GetType().GetMethod("GetSpacing")!.Invoke(null, [repeater])!;
                var slotLeft = repeater.Margin.Left + i * (card.ActualWidth + spacing);
                Require(Math.Abs(origin.X - slotLeft) <= 1, $"{stage}: slot {i} starts at {origin.X} instead of {slotLeft}.");
                var pos = title.TransformToVisual(scroll).TransformPoint(new());
                var left = Math.Max(0, (int)(pos.X * scale));
                var right = Math.Min(bitmap.PixelWidth, (int)((pos.X + title.ActualWidth) * scale));
                var top = Math.Max(0, (int)(pos.Y * scale));
                var bottom = Math.Min(bitmap.PixelHeight, (int)((pos.Y + title.ActualHeight) * scale));
                var painted = false;
                for (var line = top; line < bottom && !painted; line++)
                {
                    for (var column = left; column < right; column++)
                    {
                        if (pixels[(line * bitmap.PixelWidth + column) * 4 + 1] <= 150) continue;
                        painted = true;
                        break;
                    }
                }
                Require(painted, $"{stage}: slot {i} has no painted title.");
                if (!waitForArtwork) continue;
                var x = (int)((origin.X + card.ActualWidth / 2) * scale);
                var y = (int)((origin.Y + 40) * scale);
                Require(x >= 0 && x < bitmap.PixelWidth && y >= 0 && y < bitmap.PixelHeight, $"{stage}: card {i} is outside the viewport.");
                var p = (y * bitmap.PixelWidth + x) * 4;
                Require(pixels[p] >= 230 && pixels[p + 1] >= 230 && pixels[p + 2] >= 230 && pixels[p + 3] >= 230,
                    $"{stage}: card {i} did not paint its white fixture artwork.");
            }
        }
    }
    private static async Task VerifyCatalogRefreshDeadlineAsync(HomeViewModel vm, Wire wire)
    {
        const string burst = "catalog:metadata.updated";
        const string item = "catalog:library.changed:content_changed";
        var reads = Volatile.Read(ref wire.SectionReads);
        vm.SetRealtimeFocus(false);
        for (var i = 0; i < 1000; i++) vm.QueueRealtimeRefresh(item);
        await Task.Delay(450);
        Require(Volatile.Read(ref wire.SectionReads) == reads, "An unfocused Home issued catalog section reads.");
        vm.SetRealtimeFocus(true);
        await WaitUntil(() => Volatile.Read(ref wire.SectionReads) >= reads + 8, "Focus did not refresh dirty Home rows.");
        Program.Log("PASS: 1,000 unfocused catalog events cause one Home refresh on focus.");
        reads = Volatile.Read(ref wire.SectionReads);
        vm.QueueRealtimeRefresh(burst);
        await WaitUntil(() => Volatile.Read(ref wire.SectionReads) >= reads + 8, "The first catalog burst did not refresh Home.");
        reads = Volatile.Read(ref wire.SectionReads);
        vm.QueueRealtimeRefresh(item);
        await WaitUntil(() => Volatile.Read(ref wire.SectionReads) >= reads + 8, "The first catalog item change did not refresh Home.");

        // The burst is now deferred by 30 s, but the item window ends after 2 s.
        // A fresh server title must arrive within the item window's deadline, not the burst's.
        Require(vm.Sections[0].Items[0].Title == "Updated title", "The catalog fixture must start with the old title.");
        wire.ChangeOneTitle = false;
        vm.QueueRealtimeRefresh(burst);
        vm.QueueRealtimeRefresh(item);
        await WaitUntil(() => vm.Sections[0].Items[0].Title == "Movie 0",
            "The pending scan burst delayed an in-window catalog item change.");
        Program.Log("PASS: a pending scan burst does not delay Home catalog item changes past their window.");
    }

    private static async Task VerifyUserStateRefreshRowsAsync(HomeViewModel vm, Wire wire)
    {
        wire.UseUserStateRows = true;
        var baseline = ChangeTitle();
        vm.InvalidateCache();
        await vm.LoadCommand.ExecuteAsync(null);
        await WaitUntil(() => vm.Sections.All(section => section.LoadCompleted)
            && vm.Sections[^1] is { SectionType: "favorites", CanComplete: true }
            && FavoriteTitle() == baseline && vm.Sections[0].Items.FirstOrDefault()?.Title == baseline);

        var title = ChangeTitle();
        wire.ProgressPositionSeconds = 45;
        vm.QueueUserStateRefresh("user_state.changed", "progress");
        await WaitUntil(() => vm.Sections[0].Items.FirstOrDefault()?.Title == title,
            "A progress event did not update the Recently Added recipe.");
        await WaitUntil(() => vm.Sections.Skip(5).All(section => section.Items.FirstOrDefault() is
            { PositionSeconds: 45, UserState: { IsInProgress: true } }),
            "A progress event left stale playback state in Favorites, Watchlist or Ratings.");

        var favoriteReads = Volatile.Read(ref wire.FavoriteReads);
        title = ChangeTitle();
        vm.QueueUserStateRefresh("user_state.changed", "rating");
        await WaitUntil(() => vm.Sections[6].Items.FirstOrDefault()?.Title == title, "A rating event did not refresh Ratings.");
        Require(Volatile.Read(ref wire.FavoriteReads) == favoriteReads, "A rating event reread Favorites.");

        // Favorites should catch up to the server title the rating pass skipped.
        vm.QueueUserStateRefresh("user_state.changed", "watched");
        await WaitUntil(() => FavoriteTitle() == title, "A watched event did not refresh Favorites.");

        var persisted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var beforeSave = Volatile.Read(ref wire.SectionReads);
        vm.QueueUserStateRefresh("user_state.changed", "progress");
        vm.Receive(new PlaybackProgressUpdated("movie0", 120, 120, true) { Persisted = persisted.Task });
        try
        {
            await Task.Delay(650);
            Require(Volatile.Read(ref wire.SectionReads) == beforeSave, "Home read rows before the completion save settled.");
            title = ChangeTitle();
        }
        finally { persisted.TrySetResult(); }
        await WaitUntil(() => FavoriteTitle() == title, "A queued progress refresh did not reconcile Favorites after the completion save.");

        var heldRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        wire.HoldFavoriteRead = heldRead;
        favoriteReads = Volatile.Read(ref wire.FavoriteReads);
        try
        {
            vm.InvalidateCache();
            await vm.LoadCommand.ExecuteAsync(null);
            await WaitUntil(() => Volatile.Read(ref wire.FavoriteReads) > favoriteReads, "The layout batch did not request Favorites.");
            Require(vm.Sections.All(section => section.LoadCompleted), "The layout reload did not retain its cached slots.");
            title = ChangeTitle();
            vm.QueueUserStateRefresh("user_state.changed", "rating");
            await WaitUntil(() => FavoriteTitle() == title, "A narrow rating refresh canceled the layout's Favorites read without replacing it.");
            await WaitUntil(() => vm.Sections[6].Items.FirstOrDefault()?.Title == title, "Ratings did not catch up with the layout refresh.");
        }
        finally { heldRead.TrySetResult(); }

        var heldCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        wire.HoldFavoriteRead = heldCompletion;
        favoriteReads = Volatile.Read(ref wire.FavoriteReads);
        var completion = vm.CompleteSectionAsync(vm.Sections[^1].Id);
        try
        {
            await WaitUntil(() => Volatile.Read(ref wire.FavoriteReads) > favoriteReads, "Favorites did not request whole-row completion.");
            title = ChangeTitle();
            vm.QueueUserStateRefresh("user_state.changed", "rating");
            await WaitUntil(() => vm.Sections[6].Items.FirstOrDefault()?.Title == title, "The rating refresh did not run during Favorites completion.");
        }
        finally { heldCompletion.TrySetResult(); }
        await completion.WaitAsync(TimeSpan.FromSeconds(3));
        await WaitUntil(() => vm.Sections[^1] is { HasReadWhole: true, Items: { Count: 30 } },
            "A narrow refresh left Favorites truncated after interrupting whole-row completion.");
        Program.Log("PASS: Home updates progress on user-state cards, scopes rating reads, and recovers interrupted layout and completion reads.");

        string? FavoriteTitle() => vm.Sections[^1].Items.FirstOrDefault()?.Title;
        string ChangeTitle() => (wire.ChangeOneTitle = !wire.ChangeOneTitle) ? "Updated title" : "Movie 0";
    }

    private static async Task VerifyArtworkWorkingSetAsync(StackPanel parent, Wire wire, SiloApiClient client, EpisodeSpoilerPreferences spoilers)
    {
        var poster = new PosterCard(); poster.SetCatalogGridLayout(120); parent.Children.Insert(0, poster); await Task.Delay(50);
        var posterImage = (Image)poster.FindName("PosterImage");
        var small = new List<(SiloPlayer.Core.Models.Home.MediaItem Item, ImageSource Source)>();
        try
        {
            for (var i = 0; i < 34; i++)
            {
                var item = new SiloPlayer.Core.Models.Home.MediaItem { ContentId = "cache" + i, Type = "movie", Title = "Cache " + i, PosterUrl = $"https://home-warm.fixture.invalid/cache-{i}.png" };
                poster.MediaItem = item; await WaitUntil(() => posterImage.Source is Microsoft.UI.Xaml.Media.Imaging.BitmapImage { PixelWidth: > 0 });
                await Task.Delay(20);
                small.Add((item, posterImage.Source));
            }
            poster.MediaItem = small[0].Item; await WaitUntil(() => posterImage.Source is Microsoft.UI.Xaml.Media.Imaging.BitmapImage { PixelWidth: > 0 });
            Require(!ReferenceEquals(small[0].Source, posterImage.Source), "Decoded artwork retained more than32 entries.");
            poster.MediaItem = small[33].Item; await WaitUntil(() => posterImage.Source != null);
            Require(ReferenceEquals(small[33].Source, posterImage.Source), "Most recently visible poster missed its decoded cache entry.");
            Program.Log("PASS: actual decoded poster working set evicts beyond32 entries and retains the most recent.");

            var episode = new SiloPlayer.Core.Models.Home.MediaItem { ContentId = "spoiler-cache", Type = "episode", Title = "Spoiler", PosterUrl = "https://home-warm.fixture.invalid/spoiler.png", PosterIsEpisodeStill = true,
                UserState = new() { Played = false, IsInProgress = false } };
            wire.SpoilersEnabled = true; spoilers.Invalidate(); poster.MediaItem = episode;
            await WaitUntil(() => posterImage.Source is Microsoft.UI.Xaml.Media.Imaging.BitmapImage { PixelWidth: > 0 });
            await MediaParityNativeFixture.CaptureAsync(poster, "home-hidden-state.png");
            var hidden = posterImage.Source;
            Program.Log($"TRACE hidden bitmap retained={IsRetainedSource(hidden)} sourceHidden={typeof(PosterCard).GetField("_spoilerArtworkHidden", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(poster)}.");
            episode.UserState.Played = true; poster.RefreshState();
            await WaitUntil(() => posterImage.Source is Microsoft.UI.Xaml.Media.Imaging.BitmapImage { PixelWidth: > 0 } && !ReferenceEquals(hidden, posterImage.Source));
            await MediaParityNativeFixture.CaptureAsync(poster, "home-revealed-state.png");
            var revealed = posterImage.Source;
            Program.Log($"TRACE revealed bitmap retained={IsRetainedSource(revealed)}.");
            episode.UserState.Played = false; poster.RefreshState();
            await WaitUntil(() => ReferenceEquals(hidden, posterImage.Source));
            Require(!ReferenceEquals(hidden, revealed), "A spoiler policy change reused an artwork source from the wrong state.");
            Program.Log("PASS: actual episode artwork changes decoded source when revealed and reuses only the matching hidden state.");

            wire.HoldImage = true;
            poster.MediaItem = new() { ContentId = "late-art", Type = "movie", Title = "Old owner", PosterUrl = "https://home-warm.fixture.invalid/held.png" };
            await wire.ImageEntered.Task.WaitAsync(TimeSpan.FromSeconds(4));
            client.SetProfile("artwork-retired-owner"); wire.ReleaseImage.TrySetResult(); await Task.Delay(200);
            Require(posterImage.Source == null, "Late old-profile artwork was assigned after its owner retired.");
            poster.MediaItem = new() { ContentId = "fresh-art", Type = "movie", Title = "New owner", PosterUrl = "https://home-warm.fixture.invalid/fresh-art.png" };
            await WaitUntil(() => posterImage.Source is Microsoft.UI.Xaml.Media.Imaging.BitmapImage { PixelWidth: > 0 });
            Program.Log("PASS: held artwork from a retired profile cannot publish into an unchanged native card; current artwork loads normally.");
        }
        finally { parent.Children.Remove(poster); await Task.Delay(60); }

        // Eight decoded1024² images exceed24MiB while staying below32 entries.
        using (var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream())
        {
            var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, stream);
            var pixels = new byte[1024 * 1024 * 4]; for (var i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
            encoder.SetPixelData(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied, 1024, 1024, 96, 96, pixels);
            await encoder.FlushAsync(); stream.Seek(0);
            using var reader = new Windows.Storage.Streams.DataReader(stream.GetInputStreamAt(0)); await reader.LoadAsync((uint)stream.Size);
            wire.LargePng = new byte[checked((int)stream.Size)]; reader.ReadBytes(wire.LargePng);
        }
        var landscape = new LandscapeCard(); landscape.SetCardWidth(512); parent.Children.Insert(0, landscape); await Task.Delay(50);
        var landscapeImage = (Image)landscape.FindName("BackdropImage");
        var large = new List<(SiloPlayer.Core.Models.Home.MediaItem Item, ImageSource Source)>();
        try
        {
            for (var i = 0; i < 8; i++)
            {
                var item = new SiloPlayer.Core.Models.Home.MediaItem { ContentId = "large-cache" + i, Type = "movie", Title = "Large " + i, BackdropUrl = $"https://home-warm.fixture.invalid/large-{i}.png" };
                landscape.MediaItem = item; await WaitUntil(() => landscapeImage.Source is Microsoft.UI.Xaml.Media.Imaging.BitmapImage { PixelWidth: > 0 });
                await Task.Delay(20);
                large.Add((item, landscapeImage.Source));
            }
            var decoded = (Microsoft.UI.Xaml.Media.Imaging.BitmapImage)large[0].Source;
            Require((long)decoded.PixelWidth * decoded.PixelHeight * 4 * 8 > 24L * 1024 * 1024, "Byte-budget native scenario did not exceed24MiB.");
            landscape.MediaItem = large[0].Item; await WaitUntil(() => landscapeImage.Source is Microsoft.UI.Xaml.Media.Imaging.BitmapImage { PixelWidth: > 0 });
            Require(!ReferenceEquals(large[0].Source, landscapeImage.Source), "Decoded working set retained more than24MiB below its entry limit.");
            landscape.MediaItem = large[7].Item; await WaitUntil(() => landscapeImage.Source != null);
            Require(ReferenceEquals(large[7].Source, landscapeImage.Source), "Recent landscape artwork missed its decoded working set.");
            Program.Log("PASS: actual landscape decodes honor24MiB eviction independently of the32-entry bound.");
        }
        finally { parent.Children.Remove(landscape); await Task.Delay(60); }
    }
    private static void Invoke(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
    private static bool IsRetainedSource(ImageSource source)
    {
        var cache = typeof(PosterCard).Assembly.GetType("SiloPlayer.Helpers.DecodedArtworkCache")!;
        if (cache.GetField("_entries", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null) is not System.Collections.IDictionary entries) return false;
        foreach (var node in entries.Values)
        {
            var entry = node!.GetType().GetProperty("Value")!.GetValue(node)!;
            if (ReferenceEquals(source, entry.GetType().GetProperty("Bitmap")!.GetValue(entry))) return true;
        }
        return false;
    }
    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i); if (child is T item) yield return item;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }
    private static async Task WaitUntil(Func<bool> condition, string failure = "Home fixture timed out.")
    { for (var i = 0; i < 120 && !condition(); i++) await Task.Delay(25); Require(condition(), failure); }
    private sealed class Services(IServiceProvider fallback, HomeViewModel vm, AuthService auth, NavigationService navigation,
        EventChannelClient events, SettingsService local, CatalogApi catalog, SiloApiClient client, HttpClient http, ImageService images, EpisodeSpoilerPreferences spoilers) : IServiceProvider
    {
        private readonly RequestsApi _requests = new(client);
        private readonly SettingsApi _settings = new(client);
        private readonly ItemDetailPrefetchCache _details = new(catalog, auth);
        public object? GetService(Type type) => type == typeof(SearchViewModel) ? new SearchViewModel(catalog, new PeopleApi(client), _requests, _settings, _details)
            : type == typeof(ItemDetailViewModel) ? new ItemDetailViewModel(catalog, _details)
            : type == typeof(ItemDetailPrefetchCache) ? _details : type == typeof(RequestsApi) ? _requests : type == typeof(SettingsApi) ? _settings
            : type == typeof(HomeViewModel) ? vm : type == typeof(AuthService) ? auth
            : type == typeof(NavigationService) ? navigation : type == typeof(EventChannelClient) ? events
            : type == typeof(SettingsService) ? local : type == typeof(CatalogApi) ? catalog
            : type == typeof(SiloApiClient) ? client : type == typeof(HttpClient) ? http : type == typeof(ImageService) ? images
            : type == typeof(EpisodeSpoilerPreferences) ? spoilers : fallback.GetService(type);
    }
    private sealed class Wire : HttpMessageHandler
    {
        internal bool ContinueWatching, PromoteMovie;
        internal TaskCompletionSource? ProgressRefresh;
        internal bool ChangeOneTitle, ChangeMetadata, UseUserStateRows;
        internal int? ProgressPositionSeconds;
        internal int FavoriteReads;
        internal TaskCompletionSource? HoldFavoriteRead;
        internal bool FailLayout, EmptyLayout, FailSection;
        internal string? HoldProfile;
        internal TaskCompletionSource LayoutEntered = new(TaskCreationOptions.RunContinuationsAsynchronously), ReleaseLayout = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int SectionReads;
        internal bool HoldImage, SpoilersEnabled;
        internal byte[]? LargePng;
        internal TaskCompletionSource ImageEntered = new(TaskCreationOptions.RunContinuationsAsynchronously), ReleaseImage = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.Host != "home-warm.fixture.invalid") throw new InvalidOperationException("Unexpected Home network.");
            var profile = request.Headers.TryGetValues("X-Profile-Id", out var ids) ? ids.Single() : "none";
            var path = request.RequestUri.AbsolutePath;
            if (path.EndsWith("held.png") && HoldImage) { HoldImage = false; ImageEntered.TrySetResult(); await ReleaseImage.Task; }
            if (path.EndsWith(".png")) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(path.Contains("large-") && LargePng != null ? LargePng : Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jT1sAAAAASUVORK5CYII=")) };
            if (path == "/api/v2/settings/contract/capabilities") return new(HttpStatusCode.OK) { Content = new StringContent("{\"api_version\":1,\"manifest_revision\":17,\"supports_batched_effective\":true}") };
            if (path == "/api/v2/settings/values/effective") return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { items = new[] { new { key = "catalog.hide_unwatched_episode_images", value = SpoilersEnabled }, new { key = "catalog.hide_unwatched_episode_overviews", value = SpoilersEnabled } } })) };
            if (path.EndsWith("/home/layout") && HoldProfile == profile)
            { HoldProfile = null; LayoutEntered.TrySetResult(); await ReleaseLayout.Task; }
            if (path.EndsWith("/home/layout") && FailLayout || path.Contains("/home/sections/row0/") && FailSection)
                return new(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{\"error\":{\"code\":\"fixture_failure\",\"message\":\"Fixture unavailable\"}}") };
            object value;
            string Title(string id) => profile + (ChangeMetadata && id == "row0" ? " renamed " : " ") + id;
            string SectionType(string id) => (UseUserStateRows ? id : "") switch
            {
                "row5" => "watchlist",
                "row6" => "ratings",
                "row7" => "favorites",
                _ => "recently_added",
            };
            int ItemLimit(string id) => SectionType(id) == "favorites" ? 30 : 20;
            if (UseUserStateRows && path == "/api/v2/home/capabilities")
                value = new { row_item_limit_max = 20 };
            else if (ContinueWatching && path == "/api/v2/catalog")
                value = new { items = new[] { new { content_id = "space-force", type = "series", title = "Space Force" } }, total = 1 };
            else if (ContinueWatching && path == "/api/v2/catalog/items/space-force")
                value = new { content_id = "space-force", type = "series", title = "Space Force" };
            else if (ContinueWatching && path.EndsWith("/home/layout"))
                value = new { sections = new[] { new { id = "progress", title = "Continue Watching", section_type = "continue_watching", item_limit = 20 } } };
            else if (ContinueWatching && path.Contains("/home/sections/progress/"))
            {
                Interlocked.Increment(ref SectionReads);
                if (ProgressRefresh != null) await ProgressRefresh.Task.WaitAsync(ct);
                var order = Enumerable.Range(0, 20);
                if (PromoteMovie) order = order.Prepend(4).Distinct();
                value = new { id = "progress", section_type = "continue_watching", title = "Continue Watching", item_limit = 20,
                    items = order.Select(i => new { content_id = $"title{i}", title = $"Title {i}", type = i == 4 ? "movie" : "episode",
                        series_title = i == 4 ? null : $"Series {i}", season_number = i == 4 ? (int?)null : 1, episode_number = i == 4 ? (int?)null : 5,
                        duration_seconds = 1800, position_seconds = PromoteMovie && i == 4 ? 150 : 60,
                        backdrop_url = $"https://home-warm.fixture.invalid/{i}.png" }) };
            }
            else if (path.EndsWith("/home/layout")) value = new { sections = Enumerable.Range(0, EmptyLayout ? 0 : 8).Select(i => new { id = "row" + i, title = Title("row" + i), section_type = SectionType("row" + i), item_limit = ItemLimit("row" + i) }) };
            else if (path.Contains("/home/sections/"))
            {
                Interlocked.Increment(ref SectionReads);
                var id = path.Split('/')[5];
                var sectionType = SectionType(id);
                if (sectionType == "favorites")
                {
                    var hold = Interlocked.Exchange(ref HoldFavoriteRead, null);
                    Interlocked.Increment(ref FavoriteReads);
                    if (hold != null) await hold.Task.WaitAsync(ct);
                }
                var bounded = sectionType == "favorites" && request.RequestUri.Query == "?item_limit=20";
                var count = sectionType == "favorites" ? (bounded ? 20 : 30) : 10;
                value = new { id, title = Title(id), section_type = sectionType, item_limit = ItemLimit(id), has_more = bounded,
                    items = Enumerable.Range(0, count).Select(i => new { content_id = "movie" + i, type = "movie",
                        title = ChangeOneTitle && i == 0 ? "Updated title" : "Movie " + i, poster_url = $"https://home-warm.fixture.invalid/{profile}/{i}.png",
                        position_seconds = i == 0 ? ProgressPositionSeconds : null,
                        user_state = i == 0 && ProgressPositionSeconds.HasValue ? new { is_in_progress = ProgressPositionSeconds > 0 } : null }) };
            }
            else value = new { items = Array.Empty<object>() };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value)) };
        }
    }
}
