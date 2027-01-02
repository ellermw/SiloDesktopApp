using System.ComponentModel;
using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;
using SiloPlayer.Services;
using SiloPlayer.Helpers;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;

/// <summary>
/// The server closes the event channel every five minutes and each reconnect bumps
/// the read generation. A scrolled Library tab must keep its page, offset and cards
/// while the catch-up merges server changes in place.
/// </summary>
internal static class LibraryReconnectNativeFixture
{
    internal static async Task RunAsync(StackPanel parent, Window window)
    {
        var field = typeof(SiloPlayer.App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previous = (IServiceProvider)field.GetValue(null)!;
        using var wire = new Wire(); using var http = new HttpClient(wire);
        var client = new SiloApiClient(http); client.SetBaseUrl("https://library-reconnect.invalid");
        using var auth = new AuthService(client, new AuthApi(client));
        auth.SetCurrentUser(new() { Id = "fixture", Role = "user" }); auth.SelectProfile("fixture");
        var catalog = new CatalogApi(client); var settings = new SettingsApi(client);
        using var events = new EventChannelClient(client, auth);
        using var images = new ImageService(Path.Combine(Program.ResultDirectory, "images"));
        var navigation = new NavigationService();
        field.SetValue(null, new Services(previous, new()
        {
            [typeof(SiloApiClient)] = client, [typeof(AuthService)] = auth, [typeof(CatalogApi)] = catalog,
            [typeof(SettingsApi)] = settings, [typeof(NavigationService)] = navigation,
            [typeof(SettingsService)] = new SettingsService(Path.Combine(Program.ResultDirectory, "settings")),
            [typeof(UICustomizationService)] = new UICustomizationService(settings),
            [typeof(CardOverlayService)] = new CardOverlayService(settings), [typeof(EventChannelClient)] = events,
            [typeof(ImageService)] = images, [typeof(HttpClient)] = http,
        }, () => new LibraryViewModel(catalog)));
        Frame? frame = null;
        try
        {
            window.AppWindow.ResizeClient(new(1920, 1080));
            frame = new Frame { Width = 1920, Height = 1080 }; parent.Children.Add(frame); navigation.Frame = frame;
            frame.Navigate(typeof(LibraryPage), new Library { Id = 41, Name = "Fixture movies", Type = "movie" });
            var page = (LibraryPage)frame.Content;
            await Until(() => page.IsLoaded && page.ViewModel.Library is not null);
            ((IInvokeProvider)new ButtonAutomationPeer((Button)page.FindName("LibraryTab")).GetPattern(PatternInterface.Invoke)).Invoke();
            await Until(() => page.ViewModel.GetWindowItem(0) is not null);
            var scroll = (ScrollViewer)page.FindName("LibraryScroller");
            const double offset = 30000;
            await Until(() => scroll.ScrollableHeight > offset);
            // Scroll the way a user does, in steps; retry until the restored-offset pass has run.
            foreach (var step in new[] { 600d, 4000d, 12000d, offset })
                for (var attempt = 0; attempt < 20 && Math.Abs(scroll.VerticalOffset - step) > 2; attempt++)
                {
                    scroll.ChangeView(null, step, null, true);
                    await Task.Delay(150);
                }
            await Task.Delay(300);
            await Until(() => !page.ViewModel.IsLoading && page.ViewModel.WindowStartIndex > 100,
                () => $"window={page.ViewModel.WindowStartIndex} loading={page.ViewModel.IsLoading} offset={scroll.VerticalOffset:0} extent={scroll.ScrollableHeight:0}");
            var first = page.ViewModel.WindowStartIndex;
            var total = page.ViewModel.TotalCount;
            var totals = new List<int>();
            void Watch(object? sender, PropertyChangedEventArgs e) { if (e.PropertyName == nameof(LibraryViewModel.TotalCount)) totals.Add(page.ViewModel.TotalCount); }
            page.ViewModel.PropertyChanged += Watch;
            try
            {
                // 1. A reconnect, then the user keeps scrolling before any catch-up runs.
                Check(client.TryInvalidateAccessContext(client.CaptureContext(), out _, transportCatchUp: true), "fixture bumps the read generation like a reconnect");
                scroll.ChangeView(null, offset + 300, null, true);
                await Task.Delay(300); await Until(() => !page.ViewModel.IsLoading);
                Check(!totals.Contains(0) && page.ViewModel.TotalCount == total && Math.Abs(scroll.VerticalOffset - (offset + 300)) < 2 &&
                    page.ViewModel.GetWindowItem(first) is not null,
                    "scrolling after a reconnect keeps the extent, offset and loaded cards (no restart from the top)");
                scroll.ChangeView(null, offset, null, true);
                await Task.Delay(300); await Until(() => !page.ViewModel.IsLoading);

                // 2. Titles changed while disconnected; the shell's catch-up runs in place.
                var index = first + 5;
                var held = Enumerable.Range(0, total).Where(row => page.ViewModel.GetWindowItem(row) is not null).ToArray();
                wire.Inserted = index;
                Check(client.TryInvalidateAccessContext(client.CaptureContext(), out _, transportCatchUp: true), "second reconnect");
                Check(page.CanPreserveOnReconnect, "a scrolled, loaded Library tab can be kept across a reconnect");
                await page.CatchUpAfterReconnectAsync();
                await Task.Delay(300); await Until(() => !page.ViewModel.IsLoading);
                Check(ReferenceEquals(frame.Content, page), "catch-up keeps the same page instance");
                Check(!totals.Contains(0) && Math.Abs(scroll.VerticalOffset - offset) < 2,
                    $"catch-up keeps the scroll offset (offset {scroll.VerticalOffset:0}, totals {string.Join(",", totals)})");
                Check(page.ViewModel.GetWindowItem(index)?.ContentId == "inserted" &&
                    page.ViewModel.GetWindowItem(index + 1)?.ContentId == "item-" + index,
                    "an added title is merged into its position and later titles shift by one");
                await Until(() => page.ViewModel.TotalCount == total + 1); // the count is read after the merge
                Check(held.Length > 0 && held.All(row => page.ViewModel.GetWindowItem(row) is not null),
                    $"all {held.Length} rows loaded before the reconnect are still held (lost: {string.Join(",", held.Where(row => page.ViewModel.GetWindowItem(row) is null).Take(12))})");

                // Returning from another tab asks for the letter rail before the viewport.
                // A large active window must not make that optional read prioritize its start.
                await page.ViewModel.LoadWindowAsync(0, 1200, force: true);
                await Task.Delay(300);
                var heldStart = page.ViewModel.WindowStartIndex;
                var cards = (Dictionary<int, LibraryGridCard>)typeof(LibraryPage)
                    .GetField("_visibleLibraryCards", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;
                Check(cards.Keys.Min() > heldStart + 100, "the viewport is far below the retained active-window start");
                ((IInvokeProvider)new ButtonAutomationPeer((Button)page.FindName("RecommendedTab")).GetPattern(PatternInterface.Invoke)).Invoke();
                Check(client.TryInvalidateAccessContext(client.CaptureContext(), out _, transportCatchUp: true), "reconnect while another tab is active");
                var reads = wire.WindowSeeks.Count;
                ((IInvokeProvider)new ButtonAutomationPeer((Button)page.FindName("LibraryTab")).GetPattern(PatternInterface.Invoke)).Invoke();
                await Until(() => wire.WindowSeeks.Count > reads && !page.ViewModel.RequiresCatalogRefresh);
                Check(wire.WindowSeeks[reads] > heldStart + 100 && Math.Abs(scroll.VerticalOffset - offset) < 2,
                    "Library tab activation confirms the visible range first, not the distant held-window start");
                Program.Log("PASS: Library tab keeps its page, offset and loaded windows across event-channel reconnects and merges changes in place.");
            }
            finally { page.ViewModel.PropertyChanged -= Watch; }

            // A reconnect can miss an access/rating change on Recommended too.
            wire.RecommendedEnabled = true;
            ((IInvokeProvider)new ButtonAutomationPeer((Button)page.FindName("RecommendedTab")).GetPattern(PatternInterface.Invoke)).Invoke();
            var recommended = (ScrollViewer)page.FindName("RecommendedPanel");
            var hero = (HeroCarousel)page.FindName("RecommendedHeroCarousel");
            var sections = (StackPanel)page.FindName("RecommendedSectionsPanel");
            var awaiting = typeof(LibraryPage).GetField("_recommendedCardsAwaitingConfirmation", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var rawField = typeof(LibraryPage).GetField("_rawRecommendedSections", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var refreshField = typeof(LibraryPage).GetField("_recommendationsRefreshCts", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var refreshGate = (DeferredSurfaceRefreshGate)typeof(LibraryPage)
                .GetField("_recommendedRefreshGate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;
            foreach (var activation in new[] { "hidden", "debounce", "read" })
            {
                wire.RecommendedRevoked = false;
                await page.RefreshLocalizedContentAsync();
                await Until(() => hero.Visibility == Visibility.Visible && sections.Children.OfType<SectionRow>().Any(row => row.Section?.Items.Count > 0));
                if (activation == "hidden")
                    ((IInvokeProvider)new ButtonAutomationPeer((Button)page.FindName("LibraryTab")).GetPattern(PatternInterface.Invoke)).Invoke();
                if (activation == "read")
                {
                    wire.RecommendedLayoutGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    wire.RecommendedLayoutStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
                }
                wire.RecommendedRevoked = true;
                Check(client.TryInvalidateAccessContext(client.CaptureContext(), out _, transportCatchUp: true), "Recommended activation reconnect");
                page.HideUnconfirmedCatalogRows();
                await page.CatchUpAfterReconnectAsync();
                if (activation != "hidden")
                {
                    try
                    {
                        if (activation == "read")
                            await wire.RecommendedLayoutStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
                        ((IInvokeProvider)new ButtonAutomationPeer((Button)page.FindName("LibraryTab")).GetPattern(PatternInterface.Invoke)).Invoke();
                    }
                    finally
                    {
                        wire.RecommendedLayoutGate?.TrySetResult();
                        wire.RecommendedLayoutGate = null;
                    }
                    await Until(() => refreshField.GetValue(page) is null);
                    Check(refreshGate.HasPendingRefresh, $"leaving during the confirming {activation} keeps a pending refresh");
                }
                Check((bool)awaiting.GetValue(page)! && recommended.Visibility == Visibility.Collapsed,
                    $"Recommended stays quarantined after the {activation} reconnect");
                var layoutReads = wire.RecommendedLayoutReads;
                ((IInvokeProvider)new ButtonAutomationPeer((Button)page.FindName("RecommendedTab")).GetPattern(PatternInterface.Invoke)).Invoke();
                await Until(() => !(bool)awaiting.GetValue(page)! && recommended.Visibility == Visibility.Visible);
                Check(wire.RecommendedLayoutReads > layoutReads && recommended.IsHitTestVisible,
                    $"Recommended activation rereads and reveals the {activation} surface without another event");
                Check(hero.ItemsSource is null && !sections.Children.OfType<SectionRow>().Any(row => row.Section?.Items.Count > 0),
                    $"Recommended activation after {activation} cannot restore revoked cards");
            }
            foreach (var failure in new[] { "none", "section", "null", "layout" })
            {
                wire.RecommendedFailure = "none";
                wire.RecommendedRevoked = false;
                await page.RefreshLocalizedContentAsync();
                await Until(() => hero.Visibility == Visibility.Visible && sections.Children.OfType<SectionRow>().Any(row => row.Section?.Items.Count > 0));
                Check(page.CanPreserveOnReconnect, "a populated Recommended tab can catch up in place");
                wire.RecommendedRevoked = true; // missed access_changed while disconnected
                wire.RecommendedFailure = failure;
                Check(client.TryInvalidateAccessContext(client.CaptureContext(), out _, transportCatchUp: true), "Recommended reconnect");
                page.HideUnconfirmedCatalogRows(); // shell hides before playback can defer the reads
                Check(recommended.Visibility == Visibility.Collapsed && !recommended.IsHitTestVisible,
                    "Recommended hero and sections are hidden and disabled before catch-up reads");
                await page.CatchUpAfterReconnectAsync();
                await Until(() => !(bool)awaiting.GetValue(page)!);
                Check(ReferenceEquals(frame.Content, page), "Recommended catch-up keeps its page instance");
                Check(hero.ItemsSource is null && !sections.Children.OfType<SectionRow>().Any(row => row.Section?.Items.Count > 0),
                    $"Recommended {failure} reread cannot expose previously authorized titles");
                var raw = (Dictionary<string, HomeSectionWithItems>)rawField.GetValue(page)!;
                Check(raw.Values.All(section => section.Items.Count == 0), $"Recommended {failure} reread does not retain old raw sections");
            }
            Program.Log("PASS: Recommended reconnect quarantines hero/rows and never restores revoked titles after empty, failed or null section/layout reads.");

            // One failed section of N keeps the rest of the confirmed surface, as the initial load does.
            var errorPanel = (FrameworkElement)page.FindName("RecommendedErrorPanel");
            wire.RecommendedFailure = "none";
            wire.RecommendedRevoked = false;
            await page.RefreshLocalizedContentAsync();
            await Until(() => hero.Visibility == Visibility.Visible && sections.Children.OfType<SectionRow>().Any(row => row.Section?.Items.Count > 0));
            wire.RecommendedFailure = "row";
            Check(client.TryInvalidateAccessContext(client.CaptureContext(), out _, transportCatchUp: true), "partial-failure reconnect");
            page.HideUnconfirmedCatalogRows();
            await page.CatchUpAfterReconnectAsync();
            await Until(() => !(bool)awaiting.GetValue(page)!);
            Check(recommended.Visibility == Visibility.Visible && recommended.IsHitTestVisible && errorPanel.Visibility == Visibility.Collapsed,
                "one failed section does not replace the confirmed Recommended surface with the error panel");
            Check(hero.Visibility == Visibility.Visible && hero.ItemsSource is not null,
                "the freshly confirmed hero stays visible when another section fails");
            Check(sections.Children.OfType<SectionRow>().Any(row => row.Section is { } section && section.Id == "row" && section.LoadFailed && section.Items.Count == 0),
                "only the failed section shows its failed state, without its old cards");
            Program.Log("PASS: a single failed section during Recommended reconnect confirmation keeps the other confirmed rows and hero.");

            var retryRow = sections.Children.OfType<SectionRow>().Single(row => row.Section?.Id == "row");
            bool Shows(string name) => ((FrameworkElement)retryRow.FindName(name)).Visibility == Visibility.Visible;
            foreach (var failure in new[] { "row", "none" })
            {
                wire.RecommendedFailure = failure;
                var gate = wire.RecommendedRowGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                try
                {
                    retryRow.OnRetry!(retryRow.Section!);
                    // Another section publishing during the request must not bring the old failure back.
                    typeof(LibraryPage).GetMethod("ApplyRecommendedProjection", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, [41]);
                    page.UpdateLayout();
                    Check(retryRow.Section is { LoadFailed: false, LoadCompleted: false } && retryRow.Visibility == Visibility.Visible &&
                        Shows("SkeletonPanel") && Shows("HeadingPlaceholder") && !Shows("ErrorPanel") && !Shows("TitleLinkBtn"),
                        "a pending library retry keeps the row, skeleton cards and loading heading visible");
                }
                finally { wire.RecommendedRowGate = null; gate.TrySetResult(); }
                await Until(() => retryRow.Section is { LoadCompleted: true });
                if (failure == "row")
                    Check(retryRow.Section!.LoadFailed && Shows("ErrorPanel") && !Shows("HeadingPlaceholder"), "a failed retry offers Retry again");
                else
                    Check(retryRow.Section is { LoadFailed: false, Items.Count: 1 } && Shows("CardsScrollViewer") &&
                        !Shows("SkeletonPanel") && !Shows("HeadingPlaceholder") && Shows("TitleLinkBtn") &&
                        ((TextBlock)retryRow.FindName("TitleLinkTitle")).Text == "Popular on This Server",
                        "a successful retry replaces the skeleton and heading with the returned cards and title");
            }

            // A later successful refresh of a hero-less layout clears an earlier layout failure.
            wire.RecommendedFailure = "layout";
            await (Task)typeof(LibraryPage).GetMethod("LoadRecommendationsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, null)!;
            Check(errorPanel.Visibility == Visibility.Visible, "the initial layout failure shows the error panel");
            wire.RecommendedFailure = "none";
            wire.RecommendedNoHero = true;
            try
            {
                Check(!(bool)awaiting.GetValue(page)!, "the follow-up refresh is an ordinary, non-confirming refresh");
                await page.RefreshLocalizedContentAsync();
                await Until(() => sections.Children.OfType<SectionRow>().Any(row => row.Section?.Items.Count > 0));
                Check(errorPanel.Visibility == Visibility.Collapsed,
                    "a successful hero-less refresh clears the stale 'Failed to load recommendations' panel");
            }
            finally { wire.RecommendedNoHero = false; }
            Program.Log("PASS: a successful non-confirming Recommended refresh clears an earlier load failure.");

            frame.Navigate(typeof(Page)); parent.Children.Remove(frame); frame = null;
            await RetryAsync(parent, navigation, wire, client);
        }
        finally
        {
            frame?.Navigate(typeof(Page)); if (frame is not null) parent.Children.Remove(frame);
            await Task.Delay(150); navigation.Frame = null; field.SetValue(null, previous);
        }
    }

    /// <summary>A failed read offers Try again (official LibraryBrowse): the whole tab when nothing loaded, and a
    /// notice over the kept grid when a later window fails.</summary>
    private static async Task RetryAsync(StackPanel parent, NavigationService navigation, Wire wire, SiloApiClient client)
    {
        var frame = new Frame { Width = 1920, Height = 1080 }; parent.Children.Add(frame); navigation.Frame = frame;
        try
        {
            frame.Navigate(typeof(LibraryPage), new Library { Id = 42, Name = "Retry movies", Type = "movie" });
            var page = (LibraryPage)frame.Content;
            await Until(() => page.IsLoaded && page.ViewModel.Library is not null);
            var failed = (FrameworkElement)page.FindName("LibraryLoadFailed");
            var partial = (FrameworkElement)page.FindName("LibraryPartialFailure");
            var empty = (FrameworkElement)page.FindName("LibraryEmptyText");
            var rail = (FrameworkElement)page.FindName("LibraryLetterRail");
            var letterF = ((Grid)page.FindName("LibraryLetterButtons")).Children.OfType<Button>().Single(button => button.Tag as string == "F");
            bool RailReady() => rail.Visibility == Visibility.Visible && letterF.IsEnabled;
            void Press(string name) =>
                ((IInvokeProvider)new ButtonAutomationPeer((Button)page.FindName(name)).GetPattern(PatternInterface.Invoke)).Invoke();
            string State() => $"failed={failed.Visibility} partial={partial.Visibility} error={page.ViewModel.ErrorMessage} window={page.ViewModel.WindowStartIndex}";

            wire.CatalogFails = true;
            Press("LibraryTab");
            await Until(() => failed.Visibility == Visibility.Visible && !page.ViewModel.IsLoading, State);
            Check(partial.Visibility == Visibility.Collapsed && empty.Visibility == Visibility.Collapsed,
                "a failed first load shows its own failed state, not the empty library or the partial notice");
            await Task.Delay(150);
            await MediaParityNativeFixture.CaptureAsync(page, "library-load-failed.png");
            var failedReads = wire.WindowSeeks.Count;
            Press("LibraryLoadRetry");
            await Until(() => wire.WindowSeeks.Count > failedReads && failed.Visibility == Visibility.Visible && !page.ViewModel.IsLoading, State);
            await Task.Delay(150);
            Check(wire.WindowSeeks.Count == failedReads + 1, "a failed first-window retry must not bootstrap a second read");
            wire.CatalogFails = false;
            wire.LettersEnabled = true;
            Press("LibraryLoadRetry");
            await Until(() => page.ViewModel.GetWindowItem(0) is not null && failed.Visibility == Visibility.Collapsed && RailReady(), State);

            var scroll = (ScrollViewer)page.FindName("LibraryScroller");
            const double far = 40000;
            await Until(() => scroll.ScrollableHeight > far && !page.ViewModel.IsLoading, State);
            var total = page.ViewModel.TotalCount;
            wire.CatalogFails = true;
            for (var attempt = 0; attempt < 20 && partial.Visibility != Visibility.Visible; attempt++)
            {
                scroll.ChangeView(null, far + attempt, null, true);
                await Task.Delay(200);
            }
            await Until(() => partial.Visibility == Visibility.Visible && !page.ViewModel.IsLoading, State);
            var text = ((TextBlock)page.FindName("LibraryPartialFailureText")).Text;
            Check(failed.Visibility == Visibility.Collapsed && text == "Some items couldn't be loaded." && page.ViewModel.TotalCount == total,
                $"a failed later window keeps the grid under its notice, not '{text}' with {page.ViewModel.TotalCount} of {total}");
            await MediaParityNativeFixture.CaptureAsync(page, "library-partial-failure.png");
            var offset = scroll.VerticalOffset;
            wire.CatalogFails = false;
            var reads = wire.WindowSeeks.Count;
            Press("LibraryPartialRetry");
            await Until(() => wire.WindowSeeks.Count > reads && !page.ViewModel.IsLoading && page.ViewModel.WindowStartIndex > 100, State);
            await Task.Delay(300);
            Check(partial.Visibility == Visibility.Collapsed && Math.Abs(scroll.VerticalOffset - offset) < 2,
                $"Try again reads the failed window where the viewer is; {State()}, offset {offset:0} -> {scroll.VerticalOffset:0}");
            Program.Log("PASS: Library tab offers Try again after a failed first load and a failed later window.");

            // A background refresh that confirms the viewport and then fails keeps the grid. The window read far down
            // above is still held, so the refresh rereads it after the viewport; the server stays down after that first
            // read, so the viewport read that follows the failed refresh cannot clear the notice either.
            const double near = 8000;
            for (var attempt = 0; attempt < 20 && Math.Abs(scroll.VerticalOffset - near) > 2; attempt++)
            {
                scroll.ChangeView(null, near, null, true);
                await Task.Delay(150);
            }
            await Task.Delay(300); await Until(() => !page.ViewModel.IsLoading, State);
            Check(client.TryInvalidateAccessContext(client.CaptureContext(), out _, transportCatchUp: true), "reconnect before the failing refresh");
            var beforeRefresh = wire.WindowSeeks.Count;
            wire.FailAfterWindowReads = beforeRefresh + 1;
            await page.CatchUpAfterReconnectAsync();
            string Refresh() => State() + " refresh reads " + string.Join(",", wire.WindowSeeks.Skip(beforeRefresh));
            await Task.Delay(800); // the debounced viewport read after the failed refresh has run and failed too
            await Until(() => partial.Visibility == Visibility.Visible && !page.ViewModel.IsLoading, Refresh);
            await Task.Delay(200);
            text = ((TextBlock)page.FindName("LibraryPartialFailureText")).Text;
            Check(wire.WindowSeeks.Count > beforeRefresh + 1 && partial.Visibility == Visibility.Visible &&
                failed.Visibility == Visibility.Collapsed && page.ViewModel.HasRenderableContent &&
                Math.Abs(scroll.VerticalOffset - near) < 2,
                $"a failed refresh keeps the confirmed viewport under a notice; {Refresh()} text '{text}' offset {scroll.VerticalOffset:0}");
            await MediaParityNativeFixture.CaptureAsync(page, "library-refresh-failure.png");
            wire.FailAfterWindowReads = null;
            reads = wire.WindowSeeks.Count;
            Press("LibraryPartialRetry");
            Press("LibraryPartialRetry");
            await Until(() => wire.WindowSeeks.Count > reads && partial.Visibility == Visibility.Collapsed && !page.ViewModel.IsLoading, State);
            await Until(RailReady, () => "Partial refresh retry did not restore letter navigation. " + State());
            await Task.Delay(300);
            var retried = wire.WindowSeeks.Skip(reads).ToList();
            Check(retried.All(seek => seek > 0) && retried.Count(seek => seek == retried[0]) == 1 && Math.Abs(scroll.VerticalOffset - near) < 2,
                $"Try again reads the current viewport once, not the top; reads {string.Join(",", retried)}, offset {scroll.VerticalOffset:0}");
            Program.Log("PASS: a failed background refresh keeps the grid and position, and Try again reads the viewport once.");

            // This time not even the first chunk is confirmed. Only the extent survives.
            var canvas = (Canvas)page.FindName("VirtualGridCanvas");
            async Task FailFirstChunkAsync()
            {
                wire.CatalogFails = true;
                var before = wire.WindowSeeks.Count;
                Check(client.TryInvalidateAccessContext(client.CaptureContext(), out _, transportCatchUp: true), "reconnect before first-chunk failure");
                await page.CatchUpAfterReconnectAsync();
                await Until(() => wire.WindowSeeks.Count >= before + 2 && failed.Visibility == Visibility.Visible && !page.ViewModel.IsLoading, State);
                Check(canvas.Opacity == 0 && page.ViewModel.TotalCount == total && !page.ViewModel.HasRenderableContent,
                    "unconfirmed placeholders must not show through the failure panel");
                wire.CatalogFails = false;
            }
            await FailFirstChunkAsync();
            reads = wire.WindowSeeks.Count;
            Press("LibraryLoadRetry");
            await Until(() => wire.WindowSeeks.Count > reads && page.ViewModel.WindowStartIndex > 0 && failed.Visibility == Visibility.Collapsed, State);
            await Until(RailReady, () => "First-chunk retry did not restore letter navigation. " + State());
            await Task.Delay(300);
            Check(wire.WindowSeeks[reads] > 0 && canvas.Opacity == 1 && Math.Abs(scroll.VerticalOffset - near) < 2,
                "a failed first chunk must retry at the retained offset, not at the top");

            // Hold both windows until scrolling has replaced the retry and its click handler has returned.
            await FailFirstChunkAsync();
            reads = wire.WindowSeeks.Count;
            var retrying = typeof(LibraryPage).GetField("_libraryRetrying", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var gate = wire.WindowGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                Press("LibraryLoadRetry");
                await Until(() => wire.WindowSeeks.Count > reads && retrying.GetValue(page) is true, State);
                scroll.ChangeView(null, 18000, null, true);
                await Until(() => wire.WindowSeeks[^1] > wire.WindowSeeks[reads] && retrying.GetValue(page) is false, State);
                Check(page.ViewModel.WindowStartIndex < 0 && !RailReady(), "the replacement window is still pending");
            }
            finally { wire.WindowGate = null; gate.TrySetResult(); }
            await Until(() => page.ViewModel.WindowStartIndex > wire.WindowSeeks[reads] && !page.ViewModel.IsLoading && RailReady(),
                () => "Scrolling during Try again did not restore cards and letter navigation. " + State());

            // Repopulate the failed range through read-ahead, which doesn't publish WindowLoaded.
            var cards = (Dictionary<int, LibraryGridCard>)typeof(LibraryPage)
                .GetField("_visibleLibraryCards", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;
            wire.CatalogFails = true;
            scroll.ChangeView(null, far, null, true);
            await Until(() => partial.Visibility == Visibility.Visible && !page.ViewModel.IsLoading &&
                Math.Abs(scroll.VerticalOffset - far) < 2 && cards.Count > 0 && cards.Values.All(card => card.MediaItem is null), State);
            wire.CatalogFails = false;
            await page.ViewModel.PrefetchAroundAsync(cards.Keys.Min(), cards.Keys.Max(), forward: true);
            Check(cards.Keys.All(index => page.ViewModel.GetRenderableWindowItem(index) != null), "read-ahead filled the failed viewport");
            Press("LibraryPartialRetry");
            await Until(() => partial.Visibility == Visibility.Collapsed && cards.Count > 0 &&
                cards.All(pair => pair.Value.MediaItem != null && ReferenceEquals(pair.Value.MediaItem, page.ViewModel.GetRenderableWindowItem(pair.Key))), State);
            Check(Math.Abs(scroll.VerticalOffset - far) < 2, "retry binds cached cards without another scroll");

            wire.CatalogFails = true;
            await page.ViewModel.ApplyFilterCommand.ExecuteAsync(null);
            await Until(() => failed.Visibility == Visibility.Visible && !page.ViewModel.IsLoading, State);
            wire.CatalogFails = false;
            wire.EmptyCatalog = true;
            Press("LibraryLoadRetry");
            await Until(() => empty.Visibility == Visibility.Visible && failed.Visibility == Visibility.Collapsed && !page.ViewModel.IsLoading, State);
            Check(page.ViewModel.TotalCount == 0, "a successful empty retry is a loaded library");
        }
        finally { frame.Navigate(typeof(Page)); parent.Children.Remove(frame); }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Library reconnect: " + message);
    }

    private static async Task Until(Func<bool> ready, Func<string>? state = null)
    {
        for (var i = 0; i < 250; i++) { if (ready()) return; await Task.Delay(20); }
        throw new TimeoutException("Library reconnect native state did not settle. " + state?.Invoke());
    }

    private sealed class Services(IServiceProvider fallback, Dictionary<Type, object> values, Func<LibraryViewModel> model) : IServiceProvider
    { public object? GetService(Type type) => type == typeof(LibraryViewModel) ? model() : values.TryGetValue(type, out var value) ? value : fallback.GetService(type); }

    private sealed class Wire : HttpMessageHandler
    {
        private const int BaseTotal = 3000;
        internal int Inserted = -1;
        internal bool RecommendedEnabled, RecommendedRevoked, RecommendedNoHero, CatalogFails, EmptyCatalog, LettersEnabled;
        internal int? FailAfterWindowReads;
        internal string RecommendedFailure = "none";
        internal readonly List<int> WindowSeeks = [];
        internal TaskCompletionSource? WindowGate;
        internal int RecommendedLayoutReads;
        internal TaskCompletionSource? RecommendedLayoutGate;
        internal TaskCompletionSource? RecommendedRowGate;
        internal TaskCompletionSource RecommendedLayoutStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private string Id(int index) => Inserted < 0 || index < Inserted ? "item-" + index : index == Inserted ? "inserted" : "item-" + (index - 1);
        private int Total => BaseTotal + (Inserted < 0 ? 0 : 1);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v2/user/libraries") return Reply(new { items = new[] { new { id = 41, name = "Fixture movies", type = "movie" }, new { id = 42, name = "Retry movies", type = "movie" } } });
            if (path == "/api/v2/settings/values/effective" && request.RequestUri.Query.Contains("ui.disabled_library_ids"))
                return Reply(new { items = new[] { new { key = "ui.disabled_library_ids", value = Array.Empty<int>() } } });
            if (path == "/api/v2/catalog/search/capabilities") return Reply(new { letter_index = true });
            if (path == "/api/v2/catalog/letters" && LettersEnabled)
            {
                if (CatalogFails) return Reply(new { detail = "Synthetic catalog failure" }, HttpStatusCode.ServiceUnavailable);
                if (EmptyCatalog) return Reply(new { total = 0, letters = Array.Empty<object>(), runs = Array.Empty<object>() });
                return Reply(new { total = Total, letters = new[] { new { letter = "F", count = Total, position = 0 } },
                    runs = new[] { new { letter = "F", position = 0 } } });
            }
            if (path == "/api/v2/catalog")
            {
                var query = request.RequestUri.Query.TrimStart('?').Split('&').Select(pair => pair.Split('=', 2))
                    .ToDictionary(pair => Uri.UnescapeDataString(pair[0]), pair => Uri.UnescapeDataString(pair[1]));
                var limit = int.Parse(query["limit"]); var offset = query.TryGetValue("seek", out var seek) ? int.Parse(seek) : 0;
                if (query.TryGetValue("cursor", out var cursor) && !query.ContainsKey("seek") && cursor.StartsWith("next:", StringComparison.Ordinal))
                    offset = int.Parse(cursor[5..]);
                var window = query.ContainsKey("skip_total");
                if (window) WindowSeeks.Add(offset);
                if (CatalogFails) return Reply(new { detail = "Synthetic catalog failure" }, HttpStatusCode.ServiceUnavailable);
                if (FailAfterWindowReads is { } allowed && WindowSeeks.Count > allowed) return Reply(new { detail = "Synthetic chunk failure" }, HttpStatusCode.ServiceUnavailable);
                var total = EmptyCatalog ? 0 : Total;
                var count = Math.Max(0, Math.Min(limit, total - offset));
                return Reply(new { items = Enumerable.Range(offset, count).Select(index => new { content_id = Id(index), title = "Fixture " + Id(index), type = "movie" }),
                    total, total_exact = !query.ContainsKey("skip_total"), window_cursor = "window",
                    page = new { has_more = offset + count < total, next_cursor = "next:" + (offset + count) } },
                    gate: window ? WindowGate : null, ct: ct);
            }
            if (path.EndsWith("/layout") && RecommendedEnabled)
            {
                RecommendedLayoutReads++;
                if (RecommendedFailure == "layout") return Reply(new { detail = "Synthetic layout failure" }, HttpStatusCode.ServiceUnavailable);
                var layoutSections = new[] {
                    new { id = "hero", section_type = "recently_added", title = "Featured", featured = true, item_limit = 1 },
                    new { id = "row", section_type = "recommended_for_you", title = "Recommended for You", featured = false, item_limit = 1 },
                };
                return ReplyRecommendedLayoutAsync(new { sections = RecommendedNoHero ? layoutSections[1..] : layoutSections }, ct);
            }
            if (path.Contains("/sections/", StringComparison.Ordinal) && path.EndsWith("/items") && RecommendedEnabled)
            {
                var id = path.Contains("/hero/", StringComparison.Ordinal) ? "hero" : "row";
                var gate = id == "row" ? RecommendedRowGate : null;
                if (RecommendedFailure == "section" || (RecommendedFailure == "row" && id == "row"))
                    return Reply(new { detail = "Synthetic section failure" }, HttpStatusCode.ServiceUnavailable, gate, ct);
                if (RecommendedFailure == "null")
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("null", System.Text.Encoding.UTF8, "application/json") });
                return Reply(new { id, section_type = id == "row" ? "recommended_for_you" : "recently_added",
                    title = id == "row" ? "Popular on This Server" : "Fixture hero", item_limit = 1,
                    items = RecommendedRevoked ? Array.Empty<object>() : new object[] { new { content_id = id + "-title", title = "Previously authorized", type = "movie" } } },
                    gate: gate, ct: ct);
            }
            if (path.EndsWith("/layout") || path.EndsWith("/sections")) return Reply(new { sections = Array.Empty<object>() });
            if (path.EndsWith("/filters")) return Reply(new { genres = Array.Empty<string>() });
            return Reply(new { status = 404, detail = "No isolated fixture value" }, HttpStatusCode.NotFound);
        }

        private async Task<HttpResponseMessage> ReplyRecommendedLayoutAsync(object body, CancellationToken ct)
        {
            if (RecommendedLayoutGate is { } gate)
            {
                RecommendedLayoutStarted.TrySetResult();
                await gate.Task.WaitAsync(ct);
            }
            return await Reply(body);
        }

        private static async Task<HttpResponseMessage> Reply(object body, HttpStatusCode status = HttpStatusCode.OK,
            TaskCompletionSource? gate = null, CancellationToken ct = default)
        {
            if (gate is not null) await gate.Task.WaitAsync(ct);
            return new HttpResponseMessage(status) { Content = new StringContent(JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json") };
        }
    }
}
