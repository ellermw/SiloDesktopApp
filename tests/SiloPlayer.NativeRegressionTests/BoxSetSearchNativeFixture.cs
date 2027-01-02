using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Messaging;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;

internal static class BoxSetSearchNativeFixture
{
    internal static async Task RunAsync(StackPanel parent)
    {
        var field = typeof(SiloPlayer.App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previous = (IServiceProvider)field.GetValue(null)!;
        using var wire = new Wire(); using var http = new HttpClient(wire);
        var client = new SiloApiClient(http); client.SetBaseUrl("https://boxset-search-native.invalid");
        var catalog = new CatalogApi(client); var people = new PeopleApi(client);
        var requests = new RequestsApi(client); var settings = new SettingsApi(client);
        using var auth = new AuthService(client, new AuthApi(client));
        auth.SetCurrentUser(new() { Id = "fixture", Role = "user" });
        auth.SelectProfile("boxset-search", profile: new() { Id = "boxset-search", Name = "Fixture" });
        var model = new SearchViewModel(catalog, people, requests, settings);
        var routes = new List<(Type Type, object? Args)>();
        var navigation = new NavigationService { NavigationRequestHandler = (type, args) => { routes.Add((type, args)); return true; } };
        field.SetValue(null, new Services(previous, new()
        {
            [typeof(SiloApiClient)] = client, [typeof(AuthService)] = auth,
            [typeof(CatalogApi)] = catalog, [typeof(PeopleApi)] = people,
            [typeof(RequestsApi)] = requests, [typeof(SettingsApi)] = settings,
            [typeof(SearchViewModel)] = model, [typeof(NavigationService)] = navigation,
            [typeof(UICustomizationService)] = new UICustomizationService(settings),
        }));
        var frame = new Frame { Width = 960, Height = 900 }; parent.Children.Add(frame); navigation.Frame = frame;
        try
        {
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") is "boxset-search-quick" or "boxset-search-selection")
                await QuickAsync(wire, client, catalog, routes);
            else await FullAsync(frame, model, wire, client, catalog, routes);
            Check(wire.WatchReads == 0, "aggregate search never enters normal playback preparation");
        }
        finally
        {
            model.CancelPendingSearch();
            if (frame.Content is Page current) current.NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Disabled;
            frame.CacheSize = 0; frame.BackStack.Clear(); frame.ForwardStack.Clear(); frame.Content = null; navigation.Frame = null;
            await Task.Delay(150); parent.Children.Remove(frame); field.SetValue(null, previous);
        }
    }

    private static async Task FullAsync(Frame frame, SearchViewModel model, Wire wire, SiloApiClient client, CatalogApi catalog, List<(Type Type, object? Args)> routes)
    {
        frame.Navigate(typeof(SearchPage)); await Task.Delay(120);
        var page = (SearchPage)frame.Content;
        var dispatcher = page.DispatcherQueue; var publicationsOnUi = true;
        model.BoxSets.Items.CollectionChanged += (_, _) => publicationsOnUi &= dispatcher.HasThreadAccess;
        model.BoxSets.PropertyChanged += (_, _) => publicationsOnUi &= dispatcher.HasThreadAccess;
        var initialization = typeof(SearchPage).GetField("_initializationTask", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(page) as Task;
        if (initialization != null) await initialization;
        wire.HoldNext(); model.Query = "Film"; await model.SearchCommand.ExecuteAsync(null);
        await wire.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Check(model.Results.Count == 1 && !model.IsLoading && model.BoxSets.IsLoading, "full ordinary results publish during delayed optional search");
        wire.Unhold(); await Until(() => model.BoxSets.Items.Count == 1); await Task.Delay(120); page.UpdateLayout();
        var section = (FrameworkElement)page.FindName("BoxSetSearchSection");
        Check(section.Visibility == Visibility.Visible, "full search renders optional box-set section");
        var aggregate = Descendants<BoxSetCard>(section).Single();
        Check(aggregate.Focus(FocusState.Keyboard), "full search aggregate accepts keyboard focus");
        Invoke(aggregate); await Task.Delay(40);
        Check(routes[^1] is { Type: var type, Args: BoxSetNavigationArgs { Id: "7", LibraryId: "12" } } && type == typeof(BoxSetPage), "full search uses dedicated returned-library destination");
        Check(model.Results.Count == 1 && model.TotalCount == 60, "aggregate does not alter ordinary search totals");
        Check(Descendants<DefaultArtwork>(aggregate).Any() && !Descendants<Button>(aggregate).Any(), "full missing art has native fallback and no title menu or play button");
        var titleLayout = (UniformGridLayout)page.FindName("ResultsGridLayout");
        Check(Math.Abs(aggregate.ActualWidth - titleLayout.MinItemWidth) < 1, "full aggregate shares ordinary title column width");
        // The full-search overview now renders its titles in BestRepeater.
        // ResultsRepeater is the separate, initially collapsed Library view.
        var titles = (ItemsRepeater)page.FindName("BestRepeater");
        Check(titles.ActualHeight > 0 && section.TransformToVisual(page).TransformPoint(new()).Y <
            titles.TransformToVisual(page).TransformPoint(new()).Y, "full section precedes the visible title grid");
        await MediaParityNativeFixture.CaptureAsync(section, "boxset-search-full-wide.png");
        frame.Width = 460; page.UpdateLayout(); await Task.Delay(120);
        aggregate = Descendants<BoxSetCard>(section).Single();
        Check(section.ActualWidth <= 460 && aggregate.ActualWidth <= section.ActualWidth && Math.Abs(aggregate.ActualWidth - titleLayout.MinItemWidth) < 1, "compact full section retains matching bounded columns");
        await MediaParityNativeFixture.CaptureAsync(section, "boxset-search-full-compact.png");
        var before = wire.SearchReads; var ordinaryReads = wire.CatalogReads;
        wire.Played = 2;
        WeakReferenceMessenger.Default.Send(new MediaSurfaceChanged(MediaSurfaceChangeKind.WatchedMarked, "film", context: client.CaptureContext()));
        await Until(() => wire.SearchReads > before && model.BoxSets.Items.FirstOrDefault()?.PlayedCount == 2);
        Check(wire.CatalogReads == ordinaryReads, "watched refresh updates optional counts independently of ordinary window");
        before = wire.SearchReads; wire.Played = 1; wire.HoldNext();
        await Task.Run(catalog.InvalidateLibraryCache);
        await wire.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Check(model.BoxSets.IsLoading, "off-thread full library invalidation starts an optional refresh");
        wire.Unhold(); await Until(() => wire.SearchReads > before && !model.BoxSets.IsLoading && model.BoxSets.Items.FirstOrDefault()?.PlayedCount == 1);
        Check(publicationsOnUi && wire.CatalogReads == ordinaryReads, "full invalidation publishes loading and rows only on the UI dispatcher");
        var persisted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        before = wire.SearchReads;
        await Task.Run(() => WeakReferenceMessenger.Default.Send(new PlaybackProgressUpdated("film", 100, 100, true) { Persisted = persisted.Task }));
        await Task.Delay(60); Check(wire.SearchReads == before, "playback summary refresh waits for final write");
        await Task.Run(() => persisted.TrySetResult()); await Until(() => wire.SearchReads > before && !model.BoxSets.IsLoading);
        Check(publicationsOnUi, "background full playback notification publishes only on the UI dispatcher");
        await Task.Delay(80); aggregate = Descendants<BoxSetCard>(section).Single();
        var refreshRouteCount = routes.Count; wire.HoldPolicyNext(); catalog.InvalidateLibraryCache();
        await wire.PolicyStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Invoke(aggregate); await Task.Delay(40);
        Check(routes.Count == refreshRouteCount + 1 && routes[^1].Type == typeof(BoxSetPage),
            "already-rendered full-search card remains clickable during held background policy refresh");
        wire.UnholdPolicy(); await Until(() => !model.BoxSets.IsLoading);
        await BackAsync(frame, page, model, wire);
        await Task.Delay(80); aggregate = Descendants<BoxSetCard>(section).Single();
        var returnRouteCount = routes.Count; Invoke(aggregate); await Task.Delay(40);
        Check(routes.Count == returnRouteCount + 1 && routes[^1].Args is BoxSetNavigationArgs { Id: "7", LibraryId: "12" },
            "cached-page return rebinds actual aggregate cards to the current visit");
        var routeCount = routes.Count; model.Query = "New query"; Invoke(aggregate); await Task.Delay(40);
        Check(routes.Count == routeCount && model.BoxSets.Items.Count == 0, "full stale aggregate callback retires immediately on query edit");
        wire.HoldNext(); await model.SearchCommand.ExecuteAsync(null); await wire.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        frame.Navigate(typeof(Page)); wire.Unhold(); await Task.Delay(100);
        Check(model.BoxSets.Items.Count == 0 && !model.BoxSets.IsLoading, "actual page navigation retires delayed optional completion");
        frame.Navigate(typeof(SearchPage)); await Task.Delay(80); page = (SearchPage)frame.Content;
        wire.Enabled = false; model.Query = "Disabled"; before = wire.SearchReads; await model.SearchCommand.ExecuteAsync(null); await Until(() => !model.BoxSets.IsLoading);
        Check(wire.SearchReads == before && model.Results.Count == 1 && model.BoxSets.Items.Count == 0, "full disabled viewer library skips optional endpoint and keeps titles");
        wire.Enabled = true; wire.HoldNext(); model.Query = "NoTitles"; await model.SearchCommand.ExecuteAsync(null);
        await wire.Started.Task.WaitAsync(TimeSpan.FromSeconds(2)); await Task.Delay(80);
        Check(!model.IsLoading && model.Results.Count == 0 && model.PeopleResults.Count == 0 && model.BoxSets.IsLoading
            && ((FrameworkElement)page.FindName("SearchLoadingRepeater")).Visibility == Visibility.Visible
            && ((FrameworkElement)page.FindName("NoResultsText")).Visibility == Visibility.Collapsed,
            "empty ordinary results retain a loading skeleton while only box sets are pending");
        wire.Unhold(); await Until(() => !model.BoxSets.IsLoading); await Task.Delay(80);
        Check(((FrameworkElement)page.FindName("SearchLoadingRepeater")).Visibility == Visibility.Collapsed && model.BoxSets.Items.Count == 1,
            "optional completion replaces the loading skeleton with box-set results");
        model.Query = "NoTitles failure";
        wire.Fail = true; await model.SearchCommand.ExecuteAsync(null); await Until(() => !model.BoxSets.IsLoading); await Task.Delay(80);
        Check(model.ErrorMessage == null && ((FrameworkElement)page.FindName("NoResultsText")).Visibility == Visibility.Visible, "full optional failure settles empty state without primary error");
        wire.Fail = false; wire.HoldNext(); model.Query = "Profile pending"; await model.SearchCommand.ExecuteAsync(null); await wire.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        client.SetProfile("other"); wire.Unhold(); await Until(() => !model.BoxSets.IsLoading);
        Check(model.BoxSets.Items.Count == 0, "full delayed read cannot publish under another profile");
        page.NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Disabled;
        frame.Navigate(typeof(Page)); frame.CacheSize = 0; frame.BackStack.Clear();
    }

    private static async Task BackAsync(Frame frame, SearchPage page, SearchViewModel model, Wire wire)
    {
        // Use the real input/debounce so Back does not create a new text edit.
        ((TextBox)page.FindName("SearchBox")).Text = "Scroll";
        await Until(() => model.Results.Count == 60 && !model.IsLoading && !model.BoxSets.IsLoading && model.BoxSets.Items.Count == 1);
        await Task.Delay(150); page.UpdateLayout();
        var section = (FrameworkElement)page.FindName("BoxSetSearchSection");
        var scroll = (ScrollViewer)page.FindName("ResultsScroll");
        Check(scroll.ScrollableHeight > 600, "Back regression has a scrollable title grid");
        scroll.ChangeView(null, scroll.ScrollableHeight - 40, null, disableAnimation: true);
        await Task.Delay(150); var offset = scroll.VerticalOffset;
        Check(offset > 600, "Back regression starts near the bottom of the title grid");
        var retained = model.BoxSets.Items.Single(); var generation = model.BoxSets.Generation;
        var emptied = false;
        model.BoxSets.Items.CollectionChanged += (_, _) => emptied |= model.BoxSets.Items.Count == 0;
        wire.HoldPolicyNext();
        frame.Navigate(typeof(Page));
        Check(model.BoxSets.Items.Contains(retained) && !model.BoxSets.CanOpen(retained, generation), "departure retains mounted rows but suspends aggregate actions");
        frame.GoBack();
        await wire.PolicyStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Task.Delay(150); page.UpdateLayout();
        Check(ReferenceEquals(frame.Content, page) && section.Visibility == Visibility.Visible && !emptied,
            "actual Frame.GoBack retains the cached box-set section during held policy revalidation");
        Check(Math.Abs(scroll.VerticalOffset - offset) < 1, $"Back preserves the title-grid reading position while policy is pending (before={offset}, after={scroll.VerticalOffset}, max={scroll.ScrollableHeight})");
        Check(model.BoxSets.CanOpen(retained, model.BoxSets.Generation), "returning visit rebinds retained aggregate actions before policy completes");
        wire.FailPolicy = true; wire.UnholdPolicy();
        await Until(() => !model.BoxSets.IsLoading); await Task.Delay(100); page.UpdateLayout();
        Check(section.Visibility == Visibility.Visible && !emptied && ReferenceEquals(model.BoxSets.Items.Single(), retained),
            "failed return policy keeps the last validated same-scope rows mounted");
        Check(Math.Abs(scroll.VerticalOffset - offset) < 1, "failed return policy does not shift or clamp the reading position");
        wire.FailPolicy = false;
        scroll.ChangeView(null, 0, null, disableAnimation: true);
        await Until(() => scroll.VerticalOffset < 1 && Descendants<BoxSetCard>(section).Any());
    }

    private static async Task QuickAsync(Wire wire, SiloApiClient client, CatalogApi catalog, List<(Type Type, object? Args)> routes)
    {
        wire.RequestsEnabled = true;
        var owner = new Grid(); var window = new Window { Content = owner }; GlobalSearchDialog? active = null;
        window.AppWindow.Move(new Windows.Graphics.PointInt32(-20000, -20000));
        window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(960, 900)); window.AppWindow.Show(false); await Task.Delay(100);
        async Task<(GlobalSearchDialog Dialog, Task Closed)> Open(string query, bool waitBoxes = true)
        {
            await Task.Delay(60);
            var dialog = active = new GlobalSearchDialog { XamlRoot = owner.XamlRoot };
            var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            dialog.Opened += (_, _) => opened.TrySetResult();
            var closed = dialog.ShowAsync().AsTask();
            await opened.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await Until(() => ((TextBox)dialog.FindName("SearchBox")).IsLoaded);
            ((TextBox)dialog.FindName("SearchBox")).Text = query;
            await Until(() => Rows(dialog).Any(x => AutomationProperties.GetName(x).StartsWith("Open Film,")) || query == "NoTitles" && ((TextBlock)dialog.FindName("EmptyText")).Visibility == Visibility.Visible);
            if (waitBoxes) await Until(() => !State(dialog).IsLoading);
            await Until(() => !Field<bool>(dialog, "_requestsPending"));
            await Task.Delay(60); return (dialog, closed);
        }
        try
        {
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "boxset-search-selection")
            {
                var (dialog, closed) = await Open("Film");
                var aggregateSearch = (TextBox)dialog.FindName("SearchBox"); aggregateSearch.Focus(FocusState.Programmatic);
                var aggregateSelection = Field<SearchSelectionState>(dialog, "_selection");
                SendKey(0x28); await Task.Delay(60); Check(aggregateSelection.Index == 0, "actual keyboard selects aggregate before refresh");
                wire.HoldNext(); WeakReferenceMessenger.Default.Send(new MediaSurfaceChanged(MediaSurfaceChangeKind.WatchedMarked, "film", context: client.CaptureContext()));
                await wire.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
                var retainedDuring = aggregateSelection.Index == 0;
                wire.Unhold(); await Until(() => !State(dialog).IsLoading); await Task.Delay(60);
                var retainedAfter = aggregateSelection.Index == 0;
                for (var i = 0; i < 6; i++) { SendKey(0x26); await Task.Delay(20); }
                SendKey(0x28); await Task.Delay(40); Check(aggregateSelection.Index == 0, "actual keyboard reselects aggregate for newer-input control");
                wire.HoldNext(); WeakReferenceMessenger.Default.Send(new PlaybackProgressUpdated("film", 100, 100, true));
                await wire.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
                for (var i = 0; i < 6; i++) { SendKey(0x26); await Task.Delay(20); }
                SendKey(0x28); await Task.Delay(40); SendKey(0x28); await Task.Delay(40);
                wire.Unhold(); await Until(() => !State(dialog).IsLoading); await Task.Delay(60);
                Check(aggregateSelection.Index == 1, "newer keyboard title selection wins over aggregate selected before final-write refresh");
                dialog.Hide(); await closed;
                Program.Log($"TRACE aggregate refresh retainedDuring={retainedDuring}, retainedAfter={retainedAfter}.");
                Check(retainedDuring && retainedAfter, "same-query watched refresh preserves selected aggregate through atomic publication");
                return;
            }
            wire.HoldNext(); var (delayed, delayedClosed) = await Open("Film", false); await wire.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var originalTitle = Rows(delayed).Single(x => AutomationProperties.GetName(x).StartsWith("Open Film,"));
            var search = (TextBox)delayed.FindName("SearchBox"); search.Focus(FocusState.Programmatic);
            SendKey(0x28); await Task.Delay(60); var selection = Field<SearchSelectionState>(delayed, "_selection");
            Check(selection.Index == 0 && ((FrameworkElement)delayed.FindName("LoadingPanel")).Visibility == Visibility.Collapsed, "quick titles stay keyboard usable during delayed box-set read");
            wire.Unhold(); await Until(() => State(delayed).Items.Count == 1); await Task.Delay(80);
            Check(selection.Index == 1 && AutomationProperties.GetName(Rows(delayed)[0]).Contains("Box set"), "late quick box-set group leads while title selection follows identity");
            Check(Descendants<DefaultArtwork>(Rows(delayed)[0]).Any(), "quick missing art uses native fallback");
            CheckBoxSetLabel(Rows(delayed)[0], "wide");
            var dispatcher = delayed.DispatcherQueue; var publicationsOnUi = true;
            State(delayed).Items.CollectionChanged += (_, _) => publicationsOnUi &= dispatcher.HasThreadAccess;
            State(delayed).PropertyChanged += (_, _) => publicationsOnUi &= dispatcher.HasThreadAccess;
            var beforeRefresh = wire.SearchReads; var ordinaryReads = wire.CatalogReads;
            wire.Played = 2; wire.HoldNext(); await Task.Run(catalog.InvalidateLibraryCache);
            await wire.Started.Task.WaitAsync(TimeSpan.FromSeconds(2)); wire.Unhold();
            await Until(() => wire.SearchReads > beforeRefresh && !State(delayed).IsLoading && State(delayed).Items.FirstOrDefault()?.PlayedCount == 2);
            Check(publicationsOnUi && wire.CatalogReads == ordinaryReads, "background quick invalidation publishes loading and rows only on the UI dispatcher");
            var persisted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            beforeRefresh = wire.SearchReads;
            await Task.Run(() => WeakReferenceMessenger.Default.Send(new PlaybackProgressUpdated("film", 100, 100, true) { Persisted = persisted.Task }));
            await Task.Delay(60); Check(wire.SearchReads == beforeRefresh, "background quick playback refresh waits for persistence");
            wire.Played = 3; await Task.Run(() => persisted.TrySetResult());
            await Until(() => wire.SearchReads > beforeRefresh && !State(delayed).IsLoading && State(delayed).Items.FirstOrDefault()?.PlayedCount == 3);
            Check(publicationsOnUi, "background quick playback notification reads controls and publishes on the UI dispatcher");
            await MediaParityNativeFixture.CaptureAsync(delayed, "boxset-search-quick-wide.png");
            Invoke(originalTitle); await delayedClosed;
            Check(routes[^1].Type == typeof(ItemDetailPage) && routes[^1].Args as string == "film", "retained ordinary quick callback resolves shifted index by identity");
            var (aggregateDialog, aggregateClosed) = await Open("Film");
            search = (TextBox)aggregateDialog.FindName("SearchBox"); search.Focus(FocusState.Programmatic); SendKey(0x28); await Task.Delay(60); SendKey(0x0D); await aggregateClosed;
            Check(routes[^1].Type == typeof(BoxSetPage) && routes[^1].Args is BoxSetNavigationArgs { Id: "7", LibraryId: "12" }, "actual quick Down Enter uses aggregate returned-library destination");
            var (titleDialog, titleClosed) = await Open("Film");
            search = (TextBox)titleDialog.FindName("SearchBox"); search.Focus(FocusState.Programmatic); SendKey(0x28); await Task.Delay(40); SendKey(0x28); await Task.Delay(40); SendKey(0x0D); await titleClosed;
            Check(routes[^1].Type == typeof(ItemDetailPage) && routes[^1].Args as string == "film", "actual quick title keyboard route remains ordinary item detail");
            var (personDialog, personClosed) = await Open("Film");
            search = (TextBox)personDialog.FindName("SearchBox"); search.Focus(FocusState.Programmatic); for (var i = 0; i < 3; i++) { SendKey(0x28); await Task.Delay(40); } SendKey(0x0D); await personClosed;
            Check(routes[^1].Type == typeof(PersonDetailPage) && routes[^1].Args as string == "person", "quick person global index includes leading box-set count");
            var (requestDialog, requestClosed) = await Open("Film");
            search = (TextBox)requestDialog.FindName("SearchBox"); search.Focus(FocusState.Programmatic); for (var i = 0; i < 4; i++) { SendKey(0x28); await Task.Delay(40); } SendKey(0x0D); await requestClosed;
            Check(routes[^1].Type == typeof(RequestDetailPage) && routes[^1].Args is RequestDetailNavigation { MediaType: "movie", TmdbId: 42 }, "quick request global index includes box sets titles and people");
            var (exactDialog, exactClosed) = await Open("A Person");
            search = (TextBox)exactDialog.FindName("SearchBox"); search.Focus(FocusState.Programmatic); SendKey(0x28); await Task.Delay(40); SendKey(0x28); await Task.Delay(40); SendKey(0x0D); await exactClosed;
            Check(routes[^1].Type == typeof(PersonDetailPage) && routes[^1].Args as string == "person", "exact people match remains ahead of titles behind box sets");
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(460, 800)); await Task.Delay(100);
            var (compact, compactClosed) = await Open("Film");
            var boxRow = Rows(compact)[0];
            Check(((FrameworkElement)compact.FindName("SearchSurface")).ActualWidth <= 428 && Descendants<Border>(boxRow).Any(x => x.Tag as string == "QuickSelectedEnter" && x.Visibility == Visibility.Collapsed), "compact quick row fits and hides keyboard hint");
            CheckBoxSetLabel(boxRow, "compact");
            await MediaParityNativeFixture.CaptureAsync(compact, "boxset-search-quick-compact.png");
            var count = routes.Count; wire.HoldNext(); ((TextBox)compact.FindName("SearchBox")).Text = "Pending"; Invoke(boxRow); await Task.Delay(40);
            Check(routes.Count == count && !Rows(compact).Any(), "quick query edit removes retired rows and rejects old aggregate callback during debounce");
            await wire.Started.Task.WaitAsync(TimeSpan.FromSeconds(2)); compact.Hide(); await compactClosed; wire.Unhold(); await Task.Delay(80);
            Check(State(compact).Items.Count == 0 && routes.Count == count, "quick close retires delayed box-set completion");
            var (disabled, disabledClosed) = await Open("Film"); var reads = wire.SearchReads; wire.Enabled = false; catalog.InvalidateLibraryCache(); await Until(() => !State(disabled).IsLoading);
            Check(wire.SearchReads == reads && State(disabled).Items.Count == 0 && Rows(disabled).Any(x => AutomationProperties.GetName(x).StartsWith("Open Film,")), "quick library disable hides cached aggregates without unsupported read or lost titles");
            disabled.Hide(); await disabledClosed; wire.Enabled = true; wire.Fail = true;
            var (failed, failedClosed) = await Open("Film"); Check(State(failed).Items.Count == 0 && Rows(failed).Any(), "quick optional failure keeps ordinary results"); failed.Hide(); await failedClosed;
            var (empty, emptyClosed) = await Open("NoTitles"); Check(((TextBlock)empty.FindName("EmptyText")).Text == "No matches", "quick optional failure settles no matches"); empty.Hide(); await emptyClosed;
            wire.Fail = false; wire.HoldNext(); var (profile, profileClosed) = await Open("Profile pending", false); await wire.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            client.SetProfile("other"); wire.Unhold(); await Until(() => !State(profile).IsLoading);
            Check(State(profile).Items.Count == 0, "quick delayed response cannot publish for another profile"); profile.Hide(); await profileClosed;
        }
        finally { active?.Hide(); wire.Unhold(); await Task.Delay(100); window.Close(); }
    }

    // A long title gives way to the Box set label, which stays whole inside the row; the line under it holds films and years.
    private static void CheckBoxSetLabel(Button row, string width)
    {
        var label = Descendants<TextBlock>(row).Single(text => text.Text == "BOX SET");
        var end = label.TransformToVisual(row).TransformPoint(new(label.ActualWidth, 0)).X;
        Check(label.ActualWidth > 0 && end <= row.ActualWidth, $"{width} quick box-set row keeps its Box set label inside the row");
        Check(Descendants<TextBlock>(row).Any(text => text.Text.Contains("2001") && !text.Text.StartsWith("Box set")), $"{width} quick box-set row describes its films and years");
    }
    private static Button[] Rows(GlobalSearchDialog dialog) => Descendants<Button>(dialog).Where(x => x.Tag is int).ToArray();
    private static BoxSetSearchState State(GlobalSearchDialog dialog) => Field<BoxSetSearchState>(dialog, "_boxSets");
    private static T Field<T>(object value, string field) => (T)value.GetType().GetField(field, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(value)!;
    private static void Invoke(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
    private static async Task Until(Func<bool> ready) { for (var i = 0; i < 160 && !ready(); i++) await Task.Delay(25); if (!ready()) throw new InvalidOperationException("Box-set search native controls did not settle."); }
    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); Program.Log("PASS: " + message); }
    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    { for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++) { var child = VisualTreeHelper.GetChild(parent, i); if (child is T typed) yield return typed; foreach (var nested in Descendants<T>(child)) yield return nested; } }
    private static void SendKey(nuint key) { var target = GetFocus(); GetWindowThreadProcessId(target, out var process); if (target == 0 || process != (uint)Environment.ProcessId) throw new InvalidOperationException("Key target is not an owned fixture HWND."); if (!PostMessage(target, 0x0100, key, 1) || !PostMessage(target, 0x0101, key, unchecked((nint)0xC0000001u))) throw new InvalidOperationException("Could not deliver key to owned HWND."); }
    [DllImport("user32.dll")] private static extern nint GetFocus();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint target, out uint process);
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool PostMessage(nint target, uint message, nuint wParam, nint lParam);
    private sealed class Services(IServiceProvider fallback, Dictionary<Type, object> values) : IServiceProvider
    { public object? GetService(Type type) => values.TryGetValue(type, out var value) ? value : fallback.GetService(type); }
    private sealed class Wire : HttpMessageHandler
    {
        internal bool Enabled = true, Fail, Hold, RequestsEnabled, HoldPolicy, FailPolicy; internal int SearchReads, CatalogReads, WatchReads, Played;
        internal TaskCompletionSource PolicyStarted = new(TaskCreationOptions.RunContinuationsAsynchronously), PolicyRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void HoldPolicyNext() { HoldPolicy = true; PolicyStarted = new(TaskCreationOptions.RunContinuationsAsynchronously); PolicyRelease = new(TaskCreationOptions.RunContinuationsAsynchronously); }
        internal void UnholdPolicy() { HoldPolicy = false; PolicyRelease.TrySetResult(); }
        internal TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously), Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void HoldNext() { Hold = true; Started = new(TaskCreationOptions.RunContinuationsAsynchronously); Release = new(TaskCreationOptions.RunContinuationsAsynchronously); }
        internal void Unhold() { Hold = false; Release.TrySetResult(); }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri?.Host != "boxset-search-native.invalid") throw new InvalidOperationException("Fixture attempted external network.");
            var path = request.RequestUri.AbsolutePath; var body = "{\"items\":[],\"page\":{\"has_more\":false}}"; var status = HttpStatusCode.OK;
            var empty = request.RequestUri.Query.Contains("NoTitles");
            if (path == "/api/v2/catalog/search/capabilities") body = "{\"box_sets\":true,\"people_media_scope\":true}";
            if (path == "/api/v2/user/libraries")
            {
                if (HoldPolicy) { PolicyStarted.TrySetResult(); await PolicyRelease.Task.WaitAsync(ct); }
                status = FailPolicy ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK;
                body = "{\"items\":[{\"id\":12,\"enabled\":true,\"box_sets_enabled\":" + Enabled.ToString().ToLowerInvariant() + "}]}";
            }
            if (path == "/api/v2/catalog")
            {
                CatalogReads++;
                if (request.RequestUri.Query.Contains("q=Scroll"))
                    body = System.Text.Json.JsonSerializer.Serialize(new
                    {
                        items = Enumerable.Range(0, 60).Select(i => new { content_id = "scroll-" + i, title = "Film " + i, type = "movie" }),
                        total = 60, page = new { has_more = false }
                    });
                else if (!empty) body = "{\"items\":[{\"content_id\":\"film\",\"title\":\"Film\",\"type\":\"movie\"}],\"total\":60,\"page\":{\"has_more\":false}}";
            }
            if (path == "/api/v2/catalog/people" && !empty) body = "{\"items\":[{\"id\":\"person\",\"name\":\"A Person\"}]}";
            if (path == "/api/v2/catalog/box-sets")
            {
                SearchReads++; status = Fail ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK;
                body = "{\"items\":[{\"id\":\"7\",\"library_id\":\"12\",\"title\":\"Films Box Set With A Long Synthetic Title\",\"movie_count\":3,\"played_count\":" + Played + ",\"first_year\":2001,\"last_year\":2005}]}";
                Started.TrySetResult(); if (Hold) await Release.Task;
            }
            if (path.StartsWith("/api/v2/watch/")) { WatchReads++; throw new InvalidOperationException("Unexpected playback request."); }
            if (path == "/api/v2/requests/status") body = "{\"requests_enabled\":" + RequestsEnabled.ToString().ToLowerInvariant() + "}";
            if (path == "/api/v2/requests/search") body = empty ? "{\"results\":[]}" : "{\"results\":[{\"media_type\":\"movie\",\"tmdb_id\":42,\"title\":\"Requested Film\",\"availability\":\"unavailable\",\"request\":{\"requestable\":true}}]}";
            return new HttpResponseMessage(status) { Content = new StringContent(body) };
        }
    }
}
