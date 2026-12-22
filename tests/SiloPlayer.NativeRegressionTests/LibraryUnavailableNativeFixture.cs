using System.Net;
using System.Reflection;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;

/// <summary>A hidden or missing library shows the shared unavailable page (official #5986).</summary>
internal static class LibraryUnavailableNativeFixture
{
    internal static async Task RunAsync(StackPanel parent, Window window)
    {
        var field = typeof(SiloPlayer.App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previous = (IServiceProvider)field.GetValue(null)!;
        using var wire = new Wire(); using var http = new HttpClient(wire);
        var client = new SiloApiClient(http); client.SetBaseUrl("https://library-unavailable.invalid");
        using var auth = new AuthService(client, new AuthApi(client));
        auth.SetCurrentUser(new() { Id = "fixture", Role = "user" }); auth.SelectProfile("fixture");
        var catalog = new CatalogApi(client); var settings = new SettingsApi(client);
        using var events = new EventChannelClient(client, auth);
        using var images = new ImageService(Path.Combine(Program.ResultDirectory, "images"));
        var navigation = new NavigationService();
        var local = new SettingsService(Path.Combine(Program.ResultDirectory, "settings"));
        field.SetValue(null, new Services(previous, new()
        {
            [typeof(SiloApiClient)] = client, [typeof(AuthService)] = auth, [typeof(CatalogApi)] = catalog,
            [typeof(SettingsApi)] = settings, [typeof(NavigationService)] = navigation,
            [typeof(SettingsService)] = local, [typeof(AccessibilityService)] = new AccessibilityService(local, new ThemeService(local, settings)),
            [typeof(UICustomizationService)] = new UICustomizationService(settings),
            [typeof(CardOverlayService)] = new CardOverlayService(settings), [typeof(EventChannelClient)] = events,
            [typeof(ImageService)] = images, [typeof(HttpClient)] = http,
            [typeof(ToastService)] = new ToastService(),
        }, () => new LibraryViewModel(catalog)));
        var failures = new List<string>();
        try
        {
            foreach (var (width, height, hasHistory, name) in new[]
            {
                (1440, 900, true, "library-unavailable-1440.png"),
                (480, 800, true, "library-unavailable-narrow.png"),
                (1440, 900, false, "library-unavailable-no-history-1440.png"),
            })
            {
                window.AppWindow.ResizeClient(new(width, height));
                var frame = new Frame { Width = width, Height = height }; navigation.Frame = frame;
                // Captured as a whole window on the app background, so placement on the page shows.
                var surface = new Grid { Width = width, Height = height, Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AppBackgroundBrush"] };
                surface.Children.Add(frame); parent.Children.Add(surface);
                if (hasHistory) frame.Navigate(typeof(Page));
                // No library to show: the same state a hidden or removed one ends in.
                frame.Navigate(typeof(LibraryPage));
                var page = (LibraryPage)frame.Content;
                await Until(() => page.IsLoaded);
                await Task.Delay(150);
                page.UpdateLayout();
                var state = (FrameworkElement)page.FindName("LibraryUnavailableState");
                var title = (TextBlock)page.FindName("LibraryUnavailableTitle");
                var back = (Button)page.FindName("LibraryUnavailableBackButton");
                var manage = (Button)page.FindName("LibraryUnavailableManageButton");
                var home = (Button)page.FindName("LibraryUnavailableHomeButton");
                await MediaParityNativeFixture.CaptureAsync(surface, name);
                Windows.Foundation.Rect In(FrameworkElement element) => element.TransformToVisual(page)
                    .TransformBounds(new(0, 0, element.ActualWidth, element.ActualHeight));
                Program.Log($"OBSERVATION {name}: title {title.FontSize}, back {back.Visibility} {back.ActualHeight}, manage {manage.ActualWidth}x{manage.ActualHeight}, home {home.ActualHeight}; "
                    + $"page {page.ActualWidth}x{page.ActualHeight}, state {In(state)}, title {In(title)}, manage {In(manage)}, home {In(home)}");
                void Check(bool ok, string what) { if (!ok) failures.Add($"{name}: {what}"); }
                Check(In(home).Bottom <= In(state).Bottom + .5 && In(home).Bottom <= page.ActualHeight + .5, "the last button is cut off");
                Check(state.Visibility == Visibility.Visible, "the unavailable state is not shown");
                Check(title.FontSize == (width >= 640 ? 24 : 20), "heading size");
                Check(new[] { back, manage, home }.All(button => !string.IsNullOrWhiteSpace(new ButtonAutomationPeer(button).GetName())), "a button has no accessible name");
                Check((back.Visibility == Visibility.Visible) == hasHistory, "Back shows only with a page behind");
                Check(ReferenceEquals(home.Style, Application.Current.Resources[hasHistory ? "OutlineButtonStyle" : "AccentButtonStyle"]), "Go home style");
                Check(Math.Abs(manage.ActualHeight - home.ActualHeight) < .5, "one-line Manage button is as tall as its neighbours");
                var right = manage.TransformToVisual(page).TransformPoint(new(manage.ActualWidth, 0)).X;
                Check(right <= width + .5, "Manage button runs off the page");
                if (width == 480)
                {
                    frame.Height = 200;
                    ((TextBlock)manage.Content).Text = "Sichtbarkeit der Bibliotheken für dieses Profil in den Einstellungen verwalten";
                    page.UpdateLayout();
                    var scroll = (ScrollViewer)state;
                    await Until(() => scroll.ViewportHeight <= 200 && scroll.ScrollableHeight > 0);
                    Check(manage.ActualHeight > home.ActualHeight, "long translated label did not wrap");
                    foreach (var button in new[] { back, manage, home })
                    {
                        var offset = Math.Clamp(In(button).Top + scroll.VerticalOffset - 8, 0, scroll.ScrollableHeight);
                        scroll.ChangeView(null, offset, null, true);
                        await Until(() => Math.Abs(scroll.VerticalOffset - offset) < 1);
                        var bounds = In(button);
                        Check(bounds.Top >= -.5 && bounds.Bottom <= page.ActualHeight + .5 &&
                            bounds.Left >= -.5 && bounds.Right <= width + .5, $"{button.Name} is unreachable in a short window");
                    }
                }
                if (hasHistory)
                {
                    ((IInvokeProvider)new ButtonAutomationPeer(back).GetPattern(PatternInterface.Invoke)).Invoke();
                    await Until(() => frame.Content is not LibraryPage);
                }
                frame.Navigate(typeof(Page)); parent.Children.Remove(surface);
            }
            var routes = new Frame { Width = 1000, Height = 700 };
            navigation.Frame = routes;
            parent.Children.Add(routes);
            var link = new LibraryPage.NavigationArgs(new Library { Id = 7, Name = "Old name", Type = "movie" }, "Library", "Crime");
            bool Unavailable() => routes.Content is LibraryPage { IsLoaded: true, IsEnabled: true } page &&
                page.ViewModel.Library == null && ((FrameworkElement)page.FindName("LibraryUnavailableState")).Visibility == Visibility.Visible &&
                ((Grid)page.FindName("HeaderGrid")).Visibility == Visibility.Collapsed;
            bool Available() => routes.Content is LibraryPage { IsLoaded: true, IsEnabled: true } page &&
                page.ViewModel.Library is { Id: 7, Name: "Movies" } && page.ViewModel.SelectedGenres.Contains("Crime") &&
                ((Grid)page.FindName("LibraryContentArea")).Visibility == Visibility.Visible &&
                ((FrameworkElement)page.FindName("LibraryUnavailableState")).Visibility == Visibility.Collapsed;
            try
            {
                wire.Hidden = true;
                wire.ListGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
                wire.VisibilityStarted = false;
                routes.Navigate(typeof(LibraryPage), link);
                try
                {
                    await Until(() => wire.VisibilityStarted);
                    if (((LibraryPage)routes.Content).IsEnabled)
                        failures.Add("A visibility response enabled the page before the library list was confirmed");
                }
                finally { wire.ListGate.TrySetResult(); }
                await Until(Unavailable);
                wire.Hidden = false;
                catalog.InvalidateLibraryCache();
                await Until(Available); // The explicit genre wins over the saved Collections tab.
                var retained = (LibraryPage)routes.Content;
                routes.Navigate(typeof(Page));
                await Until(() => !retained.IsLoaded);
                wire.Hidden = true;
                routes.GoBack();
                await Until(Unavailable);
                if (!ReferenceEquals(routes.Content, retained)) failures.Add("Back did not exercise the cached library page");
                wire.Hidden = false;
                catalog.InvalidateLibraryCache();
                await Until(Available);

                var sheet = (SlideSheet)retained.FindName("FiltersSheet");
                ((IInvokeProvider)new ButtonAutomationPeer((Button)retained.FindName("OpenFiltersButton")).GetPattern(PatternInterface.Invoke)).Invoke();
                await Until(() => sheet.IsOpen);
                var attempted = typeof(LibraryPage).GetField("_libraryFlagsAttemptedVisit", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var dirty = typeof(LibraryPage).GetField("_libraryFlagsDirty", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var previousAttempt = (long)attempted.GetValue(retained)!;
                var active = retained.ViewModel.Library;
                wire.FailList = true;
                catalog.InvalidateLibraryCache();
                await Until(() => (long)attempted.GetValue(retained)! != previousAttempt);
                if (!Available() || !sheet.IsOpen || !ReferenceEquals(active, retained.ViewModel.Library) || !(bool)dirty.GetValue(retained)!)
                    failures.Add("A transient visibility refresh retired the active library or its filter editor");
                wire.FailList = false;
                catalog.InvalidateLibraryCache();
                await Until(() => !(bool)dirty.GetValue(retained)!);
                if (!Available() || !sheet.IsOpen) failures.Add("Visibility retry lost the active library or its filter editor");
                ((TextBox)retained.FindName("YearMinBox")).Text = "2001";
                wire.StateGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
                settings.LibraryPageState.Invalidate();
                await Until(() => wire.StateHeld);
                wire.Hidden = true;
                catalog.InvalidateLibraryCache();
                await Until(Unavailable);
                wire.StateGate.TrySetResult();
                await Task.Delay(600);
                typeof(LibraryPage).GetMethod("RefreshLibraryLocalization", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(retained, null);
                if (!Unavailable() || sheet.IsOpen || ((FrameworkElement)retained.FindName("ActiveFiltersBar")).Visibility != Visibility.Collapsed)
                    failures.Add("Late state, filter or localization work exposed controls after the library was hidden");

                wire.Hidden = false;
                catalog.InvalidateLibraryCache();
                await Until(Available);
                routes.Navigate(typeof(Page));
                wire.FailPreferences = true;
                routes.GoBack();
                await Until(Unavailable);
                wire.FailPreferences = false;
                catalog.InvalidateLibraryCache();
                await Until(Available);
                routes.Navigate(typeof(Page));
                wire.FailList = true;
                routes.GoBack(); // A new visit still requires a successful visibility read.
                await Until(Unavailable);
                wire.FailList = false;
                catalog.InvalidateLibraryCache();
                await Until(Available);
                routes.Navigate(typeof(Page));
                wire.Removed = true;
                routes.GoBack();
                await Until(Unavailable);
                routes.Navigate(typeof(Page));
                routes.GoBack();
                await Until(Unavailable);
                if (!navigation.RefreshCurrentEntry()) failures.Add("Could not refresh the removed library route");
                await Until(Unavailable);
                // Hold A's transport even after cancellation. B must load on the same page before A returns.
                wire.Removed = false;
                wire.CollectionsGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
                var collectionsLink = new LibraryPage.NavigationArgs(new Library { Id = 7, Name = "Movies", Type = "movie" }, "Collections");
                var otherLink = new LibraryPage.NavigationArgs(new Library { Id = 8, Name = "Other", Type = "movie" }, "Collections");
                routes.Navigate(typeof(LibraryPage), collectionsLink);
                var collectionsPage = (LibraryPage)routes.Content;
                var model = collectionsPage.ViewModel;
                await Until(() => wire.CollectionsHeld && model.IsCollectionsLoading);
                var retiredLoad = model.LoadCollectionsCommand.ExecutionTask!;
                wire.Hidden = true;
                catalog.InvalidateLibraryCache();
                await Until(Unavailable);
                if (model.IsCollectionsLoading || model.CollectionsLoaded) failures.Add("Hiding the library left its collection load active");
                routes.Navigate(typeof(LibraryPage), otherLink);
                var host = (Panel)collectionsPage.FindName("CollectionSectionsHost");
                await Until(() => ReferenceEquals(routes.Content, collectionsPage) && model.Library?.Id == 8 && model.CollectionsLoaded && host.Children.Count == 1);
                wire.CollectionsGate.TrySetResult();
                await Until(() => wire.CollectionsReturned && retiredLoad.IsCompleted);
                if (!wire.CollectionsCanceled || model.IsCollectionsLoading || !model.CollectionsLoaded ||
                    model.Collections.Single().Id != "other" || model.CollectionSections.Single().Collections.Single().Id != "other" ||
                    host.Children.Single() is not StackPanel section || section.Children.Last() is not Panel cards ||
                    cards.Children.Single() is not Grid { Tag: LibraryTabCollectionDisplay { Id: "other" } })
                    failures.Add("A retired collection request changed the successor library's cards or loading state");

                Task StartSidebarRead()
                {
                    wire.CollectionsGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    wire.CollectionsHeld = false;
                    wire.CollectionTitle = null;
                    return catalog.EnsureLibraryPinTitlesAsync(7, collections: true);
                }

                // A sidebar waiter keeps the shared transport alive across hide/unhide of the same ID.
                wire.Hidden = false;
                var sidebar = StartSidebarRead();
                await Until(() => wire.CollectionsHeld);
                var sharedReads = wire.CollectionReads;
                routes.Navigate(typeof(LibraryPage), collectionsLink);
                await Until(() => model.Library?.Id == 7 && model.IsCollectionsLoading);
                if (wire.CollectionReads != sharedReads) failures.Add("Sidebar and tab did not share the current collection read");
                wire.Hidden = true;
                catalog.InvalidateLibraryCache();
                await Until(Unavailable);
                wire.StateGate = null;
                wire.StateHeld = false;
                settings.LibraryPageState.Invalidate();
                wire.CollectionTitle = "Fresh";
                wire.Hidden = false;
                catalog.InvalidateLibraryCache();
                bool ShowsCollection(string title) => host.Visibility == Visibility.Visible && host.Children.Count == 1 &&
                    host.Children[0] is StackPanel group && group.Children.Last() is Panel posters &&
                    posters.Children.Single() is Grid { Tag: LibraryTabCollectionDisplay card } && card.Title == title &&
                    model.Collections.Single().Title == title && model.CollectionSections.Single().Collections.Single().Title == title;
                await Until(() => model.CollectionsLoaded && ShowsCollection("Fresh"));
                if (sidebar.IsCompleted) failures.Add("Retirement canceled the competing sidebar waiter");
                wire.CollectionsGate.TrySetResult();
                await sidebar;
                if (wire.CollectionsCanceled || !ShowsCollection("Fresh") || catalog.ResolvePinLabel(7, "collection", "fresh", "") != "Fresh")
                    failures.Add("The old sidebar response replaced recovered cards or pin titles");

                var empty = (FrameworkElement)collectionsPage.FindName("CollectionsEmptyCard");
                var error = (FrameworkElement)collectionsPage.FindName("CollectionsErrorPanel");
                double CardWidth() => ((StackPanel)host.Children.Single()).Children.Last() is Panel posters
                    ? ((Grid)posters.Children.Single()).Width : 0;
                await Until(() => CardWidth() > 1);
                var originalWidth = CardWidth();
                wire.FailCollections = true;
                client.LocalizedReads.NotifySettingChanged("catalog.metadata_language");
                await collectionsPage.RefreshLocalizedContentAsync();
                if (model.CollectionsLoaded || model.IsCollectionsLoading || !ShowsCollection("Fresh") ||
                    empty.Visibility != Visibility.Collapsed || error.Visibility != Visibility.Visible)
                    failures.Add("Failed localized refresh lost the previous cards or displayed an empty result");
                routes.Width = 920;
                await Until(() => ShowsCollection("Fresh") && CardWidth() > 1 && Math.Abs(CardWidth() - originalWidth) >= 1);
                if (model.CollectionsLoaded || model.IsCollectionsLoading || error.Visibility != Visibility.Visible || empty.Visibility != Visibility.Collapsed)
                    failures.Add("Resizing retained cards cleared the failed refresh state");
                // Leave before the resize tick, then return with the retry still failing.
                void SelectTab(string name) =>
                    ((IInvokeProvider)new ButtonAutomationPeer((Button)collectionsPage.FindName(name + "Tab")).GetPattern(PatternInterface.Invoke)).Invoke();
                var resize = (DispatcherTimer)typeof(LibraryPage).GetField("_collectionsResizeTimer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(collectionsPage)!;
                var panel = (ScrollViewer)collectionsPage.FindName("CollectionsPanel");
                var narrowWidth = CardWidth();
                routes.Width = 1000;
                routes.UpdateLayout();
                await Until(() => resize.IsEnabled);
                SelectTab("Library");
                await Until(() => panel.Visibility == Visibility.Collapsed && !resize.IsEnabled);
                if (CardWidth() != narrowWidth) failures.Add("The resize completed before the tab switch");
                SelectTab("Collections");
                await Until(() => panel.Visibility == Visibility.Visible && error.Visibility == Visibility.Visible &&
                    ShowsCollection("Fresh") && Math.Abs(CardWidth() - originalWidth) < 1);
                if (model.CollectionsLoaded || model.IsCollectionsLoading || empty.Visibility != Visibility.Collapsed)
                    failures.Add("Returning during a failed refresh lost the retained collection state");
                wire.FailCollections = false;
                wire.CollectionTitle = "Translated";
                SelectTab("Collections");
                await Until(() => model.CollectionsLoaded && ShowsCollection("Translated"));
                if (error.Visibility != Visibility.Collapsed || empty.Visibility != Visibility.Collapsed)
                    failures.Add("Retrying Collections left the error or empty state visible");

                // A new language needs fresh pin titles, even if the tab never requests them.
                routes.Navigate(typeof(Page));
                client.LocalizedReads.NotifySettingChanged("catalog.metadata_language");
                routes.Navigate(typeof(LibraryPage), link);
                await Until(Available);
                sidebar = StartSidebarRead();
                await Until(() => wire.CollectionsHeld);
                routes.Navigate(typeof(LibraryPage), otherLink);
                await Until(() => model.Library?.Id == 8 && model.CollectionsLoaded);
                wire.CollectionsGate.TrySetResult();
                await sidebar;
                if (catalog.ResolvePinLabel(7, "collection", "movies", "") != "Movies")
                    failures.Add("Ordinary navigation discarded the sidebar-only collection refresh");

                // An inconclusive first check must not discard the only title read for the new language.
                client.LocalizedReads.NotifySettingChanged("catalog.metadata_language");
                sidebar = StartSidebarRead();
                await Until(() => wire.CollectionsHeld);
                wire.FailList = true;
                routes.Navigate(typeof(LibraryPage), link);
                await Until(Unavailable);
                wire.FailList = false;
                catalog.InvalidateLibraryCache();
                await Until(Available);
                wire.CollectionsGate.TrySetResult();
                await sidebar;
                if (catalog.ResolvePinLabel(7, "collection", "movies", "") != "Movies")
                    failures.Add("A transient visibility failure discarded the sidebar refresh after recovery into Library");

                // Library 8 is still mounted when the first visibility check for 7 confirms it is hidden.
                routes.Navigate(typeof(LibraryPage), otherLink);
                await Until(() => model.Library?.Id == 8 && model.CollectionsLoaded);
                client.LocalizedReads.NotifySettingChanged("catalog.metadata_language");
                sidebar = StartSidebarRead();
                await Until(() => wire.CollectionsHeld);
                wire.Hidden = true;
                routes.Navigate(typeof(LibraryPage), collectionsLink);
                await Until(Unavailable);
                wire.CollectionTitle = "Recovered";
                wire.Hidden = false;
                catalog.InvalidateLibraryCache();
                await Until(() => model.CollectionsLoaded && ShowsCollection("Recovered"));
                if (sidebar.IsCompleted) failures.Add("The initially hidden route canceled the sidebar waiter");
                wire.CollectionsGate.TrySetResult();
                await sidebar;
                if (!ShowsCollection("Recovered") || catalog.ResolvePinLabel(7, "collection", "fresh", "") != "Recovered")
                    failures.Add("A pre-navigation sidebar read replaced the initially hidden library's recovered content");
                if (wire.IncludedHidden) failures.Add("Library navigation used the visibility-management list");

                // A library with 1,200 collections builds cards only near the viewport. Building them all froze the app for seconds.
                // Keep all download slots occupied until three disjoint bands have been realized.
                var blockers = Enumerable.Range(0, 16).Select(index => images.GetImageAsync($"busy-{index}", "collection_poster",
                    $"https://library-unavailable.invalid/busy/{index}", http)).ToArray();
                await Until(() => Volatile.Read(ref wire.HeldPosters) == blockers.Length);
                var opening = System.Diagnostics.Stopwatch.StartNew();
                routes.Navigate(typeof(LibraryPage), new LibraryPage.NavigationArgs(new Library { Id = 9, Name = "Large", Type = "movie" }, "Collections"));
                // The slots are rebuilt once the tab has its width, so they are looked up each time.
                UIElementCollection Slots() => host.Children.Count == 1 && host.Children[0] is StackPanel group && group.Children.Last() is Panel { Children.Count: 1200 } posters
                    ? posters.Children : throw new InvalidOperationException("The large library's collections are not shown.");
                Grid Slot(int index) => (Grid)Slots()[index];
                bool Built(int index) => Slot(index).Children.Count == 1;
                int BuiltCount() { var slots = Slots(); return Enumerable.Range(0, slots.Count).Count(index => ((Grid)slots[index]).Children.Count == 1); }
                bool InView(int index)
                {
                    var slot = Slot(index);
                    var top = slot.TransformToVisual(panel).TransformPoint(new()).Y;
                    return top + slot.ActualHeight > 0 && top < panel.ViewportHeight;
                }
                var mostBuilt = 0;
                await Until(() =>
                {
                    if (model.Library?.Id != 9 || !model.CollectionsLoaded || host.Children.Count != 1 ||
                        host.Children[0] is not StackPanel group || group.Children.Last() is not Panel { Children.Count: 1200 }) return false;
                    mostBuilt = Math.Max(mostBuilt, BuiltCount());
                    return Slot(0).Width > 50 && Built(0) && panel.ScrollableHeight > 10000;
                });
                var opened = opening.ElapsedMilliseconds;
                await Task.Delay(300);
                collectionsPage.UpdateLayout();
                var builtAtTop = BuiltCount();
                mostBuilt = Math.Max(mostBuilt, builtAtTop);
                var extent = panel.ExtentHeight;
                var emptySlotHeight = Slot(600).ActualHeight;
                Program.Log($"OBSERVATION large library: 1200 collections opened in {opened} ms with {builtAtTop} cards built (most at once {mostBuilt}); extent {extent:F0}, viewport {panel.ViewportHeight:F0}, "
                    + $"card {Slot(0).Width:F1} wide, built slot {Slot(0).ActualHeight:F1} high, empty slot {emptySlotHeight:F1} high");
                if (builtAtTop == 0 || mostBuilt > 300 || Built(1199)) failures.Add($"A large library built {mostBuilt} of 1200 collection cards on opening");
                if (Enumerable.Range(0, 100).Any(index => InView(index) && !Built(index))) failures.Add("A collection in view at the top has no card");
                if (Math.Abs(Slot(0).ActualHeight - emptySlotHeight) > .6) failures.Add("A slot without its card is not as tall as one with it");
                await MediaParityNativeFixture.CaptureAsync(routes, "library-collections-large-top.png");
                panel.ChangeView(null, panel.ScrollableHeight / 2, null, true);
                await Until(() => Built(600) && !Built(0));
                panel.ChangeView(null, panel.ScrollableHeight, null, true);
                await Until(() => panel.VerticalOffset >= panel.ScrollableHeight - 1 && Built(1199) && !Built(0));
                await Task.Delay(300);
                wire.PosterGate.TrySetResult();
                await Task.WhenAll(blockers);
                await Until(() => wire.PosterReads.Contains(1199));
                if (wire.PosterReads.Any(index => !Built(index))) failures.Add("An abandoned poster stayed queued ahead of the final viewport");
                collectionsPage.UpdateLayout();
                var builtAtEnd = BuiltCount();
                Program.Log($"OBSERVATION large library: {builtAtEnd} cards built at the end; extent {panel.ExtentHeight:F0}");
                if (builtAtEnd > 300) failures.Add($"Scrolling a large library kept {builtAtEnd} collection cards");
                if (Enumerable.Range(1100, 100).Any(index => InView(index) && !Built(index))) failures.Add("A collection in view at the end has no card");
                if (Math.Abs(panel.ExtentHeight - extent) > 1) failures.Add("Building cards while scrolling changed the length of the page");
                await MediaParityNativeFixture.CaptureAsync(routes, "library-collections-large-end.png");

                async Task CheckDeepRebuild(string reason, Action rebuild)
                {
                    var previousSlot = Slot(0);
                    bool? seeded = null;
                    bool DeepBandReady() => !Built(0) && Enumerable.Range(1100, 100).Any(InView) &&
                        Enumerable.Range(1100, 100).Where(InView).All(Built);
                    void FirstLayout(object? sender, object args)
                    {
                        if (host.Children.Count != 1 || ReferenceEquals(previousSlot, Slot(0))) return;
                        host.LayoutUpdated -= FirstLayout;
                        // Inspect after synchronous construction but before the normal-priority viewport pass.
                        host.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.High, () => seeded = DeepBandReady());
                    }
                    host.LayoutUpdated += FirstLayout;
                    try
                    {
                        rebuild();
                        await Until(() => seeded.HasValue);
                        if (seeded != true) failures.Add($"{reason} did not initially build the retained band");
                        await Until(DeepBandReady);
                    }
                    finally
                    {
                        host.LayoutUpdated -= FirstLayout;
                        Program.Log($"OBSERVATION {reason}: offset {panel.VerticalOffset:F0}/{panel.ScrollableHeight:F0}, visible {panel.Visibility}, first band ready {seeded}, cards {BuiltCount()}, top {Built(0)}, end {Built(1199)}");
                    }
                }
                await CheckDeepRebuild("Deep resize", () => routes.Width = 1012);
                routes.Navigate(typeof(Page));
                await Until(() => !collectionsPage.IsLoaded);
                await CheckDeepRebuild("Cached return", () => routes.GoBack());
                panel.ChangeView(null, panel.ScrollableHeight, null, true);
                await Until(() => Built(1199) && panel.VerticalOffset >= panel.ScrollableHeight - 1);

                Button CardButton(int index, int child) => (Button)((Grid)Slot(index).Children.Single()).Children[child];
                var originalPin = CardButton(1199, 1);
                var pinGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var toggle = typeof(LibraryPage).GetMethod("ToggleCollectionPinAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .CreateDelegate<Func<int, string, Func<Task<bool>>, Task>>(collectionsPage);
                var write = toggle(9, "many-1199", () => pinGate.Task);
                if (originalPin.IsEnabled) failures.Add("The original pin stayed enabled during a write");

                // Like wheel scrolling, ChangeView moves the viewport without transferring keyboard focus.
                async Task CheckTraversal(int from, int child, double offset, int destination, FocusNavigationDirection direction)
                {
                    var focused = CardButton(from, child);
                    await Until(() => focused.IsLoaded);
                    if (!focused.Focus(FocusState.Keyboard)) throw new InvalidOperationException("Could not focus a collection button");
                    // Focus can schedule bring-into-view at layout, after a dispatcher yield.
                    // Finish that layout before simulating a wheel scroll away from focus.
                    panel.UpdateLayout();
                    await Task.Delay(100);
                    panel.ChangeView(null, offset, null, true);
                    try { await Until(() => Math.Abs(panel.VerticalOffset - offset) < 1 && Built(destination)); }
                    finally { Program.Log($"OBSERVATION {direction}: offset {panel.VerticalOffset:F0}/{offset:F0}, destination built {Built(destination)}"); }
                    var neighbor = direction == FocusNavigationDirection.Previous ? from - 1 : from + 1;
                    if (!Built(neighbor) || !ReferenceEquals(FocusManager.GetFocusedElement(panel.XamlRoot), focused) ||
                        !ReferenceEquals(FocusManager.FindNextElement(direction, new FindNextElementOptions { SearchRoot = panel.XamlRoot.Content }), CardButton(neighbor, 1 - child)))
                        failures.Add($"{direction} skipped the adjacent collection after scrolling away");
                }
                await CheckTraversal(1195, 0, 0, 0, FocusNavigationDirection.Previous);
                await Until(() => !Built(1199));
                await CheckTraversal(1, 1, panel.ScrollableHeight, 1199, FocusNavigationDirection.Next);
                var replacement = CardButton(1199, 1);
                if (ReferenceEquals(originalPin, replacement) || replacement.IsEnabled) failures.Add("A replacement pin did not inherit the pending write");
                await toggle(9, "many-1199", () => { failures.Add("The replacement started a second pin write"); return Task.FromResult(false); });
                pinGate.SetResult(true);
                await write;
                if (!replacement.IsEnabled || replacement.Opacity != 1 || ((FontIcon)replacement.Content).Glyph != "\uE841" ||
                    !Equals(ToolTipService.GetToolTip(replacement), SiloPlayer.Core.Localization.AppStrings.Get("web.collections.posterCard.unpinFromSidebar")))
                    failures.Add("The replacement pin did not receive the completed write");
                routes.Navigate(typeof(LibraryPage), otherLink);
                await Until(() => model.Library?.Id == 8 && model.CollectionsLoaded && host.Children.Count == 1 &&
                    host.Children[0] is StackPanel next && next.Children.Last() is Panel { Children.Count: 1 } posters &&
                    posters.Children[0] is Grid { Tag: LibraryTabCollectionDisplay { Id: "other" }, Children.Count: 1 });
                wire.ListGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
                wire.VisibilityGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
                wire.ListToken = wire.VisibilityToken = default;
                routes.Navigate(typeof(LibraryPage), link);
                await Until(() => wire.ListToken.CanBeCanceled && wire.VisibilityToken.CanBeCanceled);
                routes.Navigate(typeof(Page));
                await Until(() => wire.ListToken.IsCancellationRequested && wire.VisibilityToken.IsCancellationRequested);
                if (!wire.ListToken.IsCancellationRequested || !wire.VisibilityToken.IsCancellationRequested)
                    failures.Add("Leaving during visibility checks did not cancel both reads");
            }
            finally
            {
                wire.ListGate?.TrySetResult();
                wire.VisibilityGate?.TrySetResult();
                wire.StateGate?.TrySetResult();
                wire.CollectionsGate?.TrySetResult();
                wire.PosterGate.TrySetResult();
                routes.Navigate(typeof(Page)); parent.Children.Remove(routes);
            }
            if (failures.Count > 0) throw new InvalidOperationException(string.Join("; ", failures));
            Program.Log("PASS: hidden or missing library shows the unavailable page with Back and Go home.");
        }
        finally { field.SetValue(null, previous); }
    }

    private static async Task Until(Func<bool> ready)
    { for (var i = 0; i < 300; i++) { if (ready()) return; await Task.Delay(20); } throw new TimeoutException("Library unavailable state did not settle."); }

    private sealed class Services(IServiceProvider fallback, Dictionary<Type, object> values, Func<LibraryViewModel> model) : IServiceProvider
    { public object? GetService(Type type) => type == typeof(LibraryViewModel) ? model() : values.TryGetValue(type, out var value) ? value : fallback.GetService(type); }

    private sealed class Wire : HttpMessageHandler
    {
        internal bool Hidden, Removed, IncludedHidden, FailPreferences, FailList, StateHeld;
        internal TaskCompletionSource? StateGate, CollectionsGate;
        internal TaskCompletionSource? ListGate;
        internal TaskCompletionSource? VisibilityGate;
        internal CancellationToken ListToken, VisibilityToken;
        internal volatile bool VisibilityStarted;
        internal volatile bool CollectionsHeld, CollectionsReturned, CollectionsCanceled;
        internal int CollectionReads;
        internal string? CollectionTitle;
        internal bool FailCollections;
        internal readonly TaskCompletionSource PosterGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly System.Collections.Concurrent.ConcurrentQueue<int> PosterReads = new();
        internal int HeldPosters;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath.StartsWith("/busy/", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref HeldPosters);
                await PosterGate.Task.WaitAsync(cancellationToken);
                return new(HttpStatusCode.ServiceUnavailable);
            }
            if (uri.AbsolutePath.StartsWith("/posters/", StringComparison.Ordinal))
            {
                PosterReads.Enqueue(int.Parse(uri.Segments.Last()));
                return new(HttpStatusCode.ServiceUnavailable);
            }
            var json = "{\"items\":[]}";
            if (uri.AbsolutePath == "/api/v2/user/libraries")
            {
                if (ListGate is { } list)
                {
                    ListToken = cancellationToken;
                    await list.Task.WaitAsync(cancellationToken);
                }
                IncludedHidden |= uri.Query.Contains("include_hidden");
                if (FailList) return new(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") };
                // An unrestricted profile still gets its hidden libraries, without an enabled field.
                if (!Removed) json = """{"items":[{"id":"7","name":"Movies","type":"movie"},{"id":"8","name":"Other","type":"movie"},{"id":"9","name":"Large","type":"movie"}]}""";
            }
            else if (uri.AbsolutePath == "/api/v2/library/9/collections")
            {
                var many = Enumerable.Range(0, 1200).Select(index => new { id = "many-" + index, title = "Collection " + index,
                    poster_url = $"https://library-unavailable.invalid/posters/{index}" }).ToArray();
                json = System.Text.Json.JsonSerializer.Serialize(new
                {
                    library_id = "9", collections = many.Select(entry => new { entry.id, library_id = "9", entry.title, entry.poster_url, group_id = "c" }),
                    groups = new[] { new { id = "c", name = "Large", kind = "admin", collections = many } }
                });
            }
            else if (uri.AbsolutePath == "/api/v2/library/7/collections" && CollectionTitle is { } title)
            {
                if (FailCollections) return new(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") };
                json = System.Text.Json.JsonSerializer.Serialize(new
                {
                    library_id = "7", collections = new[] { new { id = "fresh", library_id = "7", title, group_id = "a" } },
                    groups = new[] { new { id = "a", name = "Movies", kind = "admin", collections = new[] { new { id = "fresh", title } } } }
                });
            }
            else if (uri.AbsolutePath == "/api/v2/library/7/collections" && CollectionsGate is { } collectionsGate)
            {
                Interlocked.Increment(ref CollectionReads);
                CollectionsHeld = true;
                await collectionsGate.Task;
                CollectionsCanceled = cancellationToken.IsCancellationRequested;
                json = """{"library_id":"7","collections":[{"id":"movies","library_id":"7","title":"Movies","group_id":"a"}],"groups":[{"id":"a","name":"Movies","kind":"admin","collections":[{"id":"movies","title":"Movies"}]}]}""";
                CollectionsReturned = true;
            }
            else if (uri.AbsolutePath == "/api/v2/library/8/collections")
            {
                json = """{"library_id":"8","collections":[{"id":"other","library_id":"8","title":"Other","group_id":"b"}],"groups":[{"id":"b","name":"Other","kind":"admin","collections":[{"id":"other","title":"Other"}]}]}""";
            }
            else if (uri.AbsolutePath == "/api/v2/settings/values/effective" && uri.Query.Contains("ui.disabled_library_ids"))
            {
                VisibilityStarted = true;
                if (VisibilityGate is { } gate)
                {
                    VisibilityToken = cancellationToken;
                    await gate.Task.WaitAsync(cancellationToken);
                }
                if (FailPreferences) return new(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") };
                json = Hidden ? """{"items":[{"key":"ui.disabled_library_ids","value":[7]}]}"""
                    : """{"items":[{"key":"ui.disabled_library_ids","value":[]}]}""";
            }
            else if (uri.AbsolutePath == "/api/v2/settings/values/effective" && uri.Query.Contains("ui.library_page_state"))
            {
                if (StateGate is { } gate) { StateHeld = true; await gate.Task; }
                json = StateHeld
                    ? """{"items":[{"key":"ui.remember_library_page_state","value":true},{"key":"ui.library_page_state","value":{"version":1,"libraries":{"7":{"search":"?tab=library&genre=Drama"}}}}]}"""
                    : """{"items":[{"key":"ui.remember_library_page_state","value":true},{"key":"ui.library_page_state","value":{"version":1,"libraries":{"7":{"search":"?tab=collections"}}}}]}""";
            }
            return new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }
}
