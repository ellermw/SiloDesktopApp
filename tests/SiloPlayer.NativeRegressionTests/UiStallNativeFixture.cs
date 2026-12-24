using System.Collections.Specialized;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Helpers;
using SiloPlayer.Messaging;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;
using SiloPlayer.Views.Admin;

/// <summary>
/// Checks ui_lag.txt for startup, post-read rendering and slow Frame transitions against a synthetic server.
/// Dispatch: SILO_NATIVE_TEST_ONLY=ui-stall-log.
/// </summary>
internal static class UiStallNativeFixture
{
    internal static async Task RunAsync(StackPanel parent)
    {
        var field = typeof(SiloPlayer.App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previous = (IServiceProvider)field.GetValue(null)!;
        using var wire = new Wire(); using var http = new HttpClient(wire);
        var client = new SiloApiClient(http); client.SetBaseUrl("https://ui-stall.invalid");
        using var auth = new AuthService(client, new AuthApi(client));
        using var events = new EventChannelClient(client, auth);
        var catalog = new CatalogApi(client);
        var homeApi = new HomeApi(client);
        var settingsApi = new SettingsApi(client);
        var settings = new SettingsService(Path.Combine(Program.ResultDirectory, "ui-stall-settings"));
        using var authority = new AdminMonitorAuthority(client, auth);
        var adminApi = new AdminMonitorApi(client);
        using var store = new ServerActivityStore(adminApi, authority, new EventChannelAdminRealtime(events));
        var frame = new Frame { Width = 1000, Height = 700 }; parent.Children.Add(frame);
        var navigation = new NavigationService { Frame = frame };
        field.SetValue(null, new Services(previous, new()
        {
            [typeof(SiloApiClient)] = () => client, [typeof(CatalogApi)] = () => catalog, [typeof(HttpClient)] = () => http,
            [typeof(FavoritesViewModel)] = () => new FavoritesViewModel(catalog),
            [typeof(HomeApi)] = () => homeApi,
            [typeof(HomeViewModel)] = () => new HomeViewModel(homeApi, auth),
            [typeof(CollectionsApi)] = () => new CollectionsApi(client),
            [typeof(UICustomizationService)] = () => new UICustomizationService(settingsApi),
            [typeof(TasteSeedViewModel)] = () => new TasteSeedViewModel(new RecommendationsApi(client)),
            [typeof(RecommendationsViewModel)] = () => new RecommendationsViewModel(catalog, new RecommendationsApi(client)),
            [typeof(AuthService)] = () => auth, [typeof(EventChannelClient)] = () => events,
            [typeof(NavigationService)] = () => navigation,
            [typeof(SettingsService)] = () => settings, [typeof(SettingsApi)] = () => settingsApi,
            [typeof(AdminMonitorAuthority)] = () => authority, [typeof(AdminMonitorApi)] = () => adminApi,
            [typeof(ServerActivityStore)] = () => store,
        }));
        var monitor = new UiStallMonitor(UiStallLog.Shared, () => frame, () => "idle");
        var path = Path.Combine(Program.ResultDirectory, "ui_lag.txt");
        try
        {
            var before = Lines(path).Count;
            navigation.Navigate(typeof(FavoritesPage));
            await Until(() => frame.Content is FavoritesPage { IsLoaded: true }, "the Favorites page did not load");
            await wire.FavoritesStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await Task.Delay(300);
            var favorites = new UiStallLog.Location(nameof(FavoritesPage));
            UiStallLog.Shared.RecordOperation("before-start", 20_000, favorites);
            monitor.Start();
            // The first tick must not report the much longer operation from before monitoring.
            using (UiStallLog.Shared.Measure("synthetic-block", favorites)) Thread.Sleep(950);
            await Task.Delay(700);
            string? line = null;
            await Until(() => (line = Lines(path).Skip(before).LastOrDefault(text => text.Contains("longest_op=synthetic-block"))) != null,
                "no ui_lag.txt line named the synthetic block");
            var stall = line![line.IndexOf("delay_ms=", StringComparison.Ordinal)..];
            Check(stall.Contains("| page=FavoritesPage |") && stall.Contains("| admin=- |") && stall.Contains("| last=navigate:FavoritesPage ")
                && stall.Contains("| playback=idle |") && stall.Contains("| op_owner=FavoritesPage |") && stall.Contains("breadcrumb="),
                "the stall line must name the sampled page, the operation owner, the navigation and playback: " + stall);
            var delay = long.Parse(stall["delay_ms=".Length..stall.IndexOf(' ')]);
            Check(delay >= 900, $"the stall line must carry the raw tick gap: {delay}ms");
            Program.Log("PASS: a synthetic interface block on the Favorites page wrote: " + stall);

            // The HTTP response is still held, well after Frame.Navigate returned and idle ticks ran.
            // The first reset applies the server result; the second is from ApplySort in the Loaded continuation.
            var favoritesPage = (FavoritesPage)frame.Content;
            var items = favoritesPage.ViewModel.Items;
            Check(items.Count == 0, "Favorites rendered before the read was released");
            var resets = 0;
            void SlowSort(object? sender, NotifyCollectionChangedEventArgs e)
            {
                if (e.Action == NotifyCollectionChangedAction.Reset && ++resets == 2) Thread.Sleep(950);
            }
            items.CollectionChanged += SlowSort;
            var beforeRender = Lines(path).Count;
            try
            {
                wire.ReleaseFavorites.TrySetResult();
                await Until(() => Lines(path).Skip(beforeRender).Any(text =>
                    text.Contains("| page=FavoritesPage |") && text.Contains("| op_owner=FavoritesPage |") &&
                    DurationAtLeast(text, @"longest_op=page-load-render (\d+)ms", 900)),
                    "no ui_lag.txt line timed the post-read Favorites Loaded continuation");
            }
            finally { items.CollectionChanged -= SlowSort; }

            var favoritesReload = wire.FavoritesReload = new HeldResponse();
            var reload = favoritesPage.ViewModel.LoadCommand.ExecuteAsync(null);
            await VerifyCollectionStallAsync(favoritesReload, items, NotifyCollectionChangedAction.Reset, nameof(FavoritesPage), nameof(FavoritesPage));
            await reload;

            var favoritesScroll = (ScrollViewer)favoritesPage.FindName("ContentScrollViewer");
            var nextPage = wire.FavoritesNextPage;
            var favoritesSort = (ComboBox)favoritesPage.FindName("SortComboBox");
            favoritesSort.SelectedIndex = 2; // Date Added uses server order.
            await StartFavoritesPaginationAsync(favoritesScroll, nextPage);
            // The next response only appends; this Reset is the subsequent page-side sort.
            await VerifyCollectionStallAsync(nextPage, items, NotifyCollectionChangedAction.Reset,
                nameof(FavoritesPage), nameof(FavoritesPage), "favorites-pagination-render");
            Check(items.Count == 51 && items.Last().ContentId == "fixture-next-item", "Favorites did not keep the appended page in server order");
            await VerifyFavoritesPaginationWithRemovalAsync(favoritesPage, favoritesScroll, favoritesSort);
            await VerifyFavoritesPaginationWithRemovalAsync(favoritesPage, favoritesScroll, favoritesSort, throwOnAdd: true);
            wire.FavoritesReload = null;

            await VerifyNavigationAsync(() => Check(navigation.Navigate<Page>("fixture-route-argument"), "slow navigation was refused"),
                NavigationMode.New, "navigation", "navigate", nameof(FavoritesPage), nameof(Page));
            navigation.GoBackImmediately();
            await VerifyNavigationAsync(navigation.GoForwardImmediately,
                NavigationMode.Forward, "navigation-forward", "forward", nameof(FavoritesPage), nameof(Page));
            var pageBeforeRefresh = frame.Content;
            await VerifyNavigationAsync(() => Check(navigation.RefreshCurrentEntry(), "refresh was refused"),
                NavigationMode.New, "navigation-refresh", "refresh", nameof(Page), nameof(Page));
            Check(!ReferenceEquals(pageBeforeRefresh, frame.Content), "refresh did not remount the route");

            Check(navigation.Navigate<CatalogPage>(new CatalogNavigation("favorites")), "the sidebar Favorites route was refused");
            await Until(() => frame.Content is CatalogPage { IsLoaded: true }, "the sidebar Favorites route did not mount");
            var catalogPage = (CatalogPage)frame.Content;
            var catalogRepeater = (ItemsRepeater)catalogPage.FindName("ItemsRepeater");
            await VerifyCollectionStallAsync(wire.CatalogFavorites, (INotifyCollectionChanged)catalogRepeater.ItemsSource,
                NotifyCollectionChangedAction.Add, nameof(CatalogPage), "CatalogPage/Favorites");
            await VerifyCatalogFiltersAsync(catalogPage, catalogRepeater);

            navigation.Navigate<HomePage>();
            await Until(() => frame.Content is HomePage { IsLoaded: true }, "Home did not mount");
            var home = (HomePage)frame.Content;
            await VerifyCollectionStallAsync(wire.HomeLayout, home.ViewModel.Sections, NotifyCollectionChangedAction.Add, nameof(HomePage), nameof(HomePage));
            await VerifyCollectionStallAsync(wire.HomeSection, home.ViewModel.Sections, NotifyCollectionChangedAction.Replace, nameof(HomePage), nameof(HomePage));
            await VerifyHomeRowRefreshAsync(home);
            await VerifyHomeUndoAsync(home);
            await VerifyHomeUndoAsync(home, rejectAdd: true);
            await VerifyHomeUndoWithPendingResetAsync(home);
            await VerifySectionUndoAfterReturnAsync(home);

            var profileId = "stall-picker-" + Guid.NewGuid();
            auth.SelectProfile(profileId);
            await VerifyNavigationAsync(() => Check(navigation.Navigate<TasteSeedPage>(true), "the Settings-origin picker was refused"),
                NavigationMode.New, "navigation", "navigate", nameof(HomePage), nameof(TasteSeedPage));
            var picker = (TasteSeedPage)frame.Content;
            await Until(() => picker.ViewModel.Items.Count == 3, "the picker did not receive its three choices");
            foreach (var item in picker.ViewModel.Items) picker.ViewModel.Toggle(item);
            var submit = typeof(TasteSeedPage).GetMethod("SubmitAndReturnAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var pending = (Task)submit.Invoke(picker, null)!;
            await wire.TasteSubmit.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Check(navigation.Navigate<Page>(), "could not leave the picker with a save in flight");
            var successor = frame.Content;
            wire.TasteSubmit.Release.TrySetResult();
            await pending.WaitAsync(TimeSpan.FromSeconds(3));
            Check(!string.IsNullOrEmpty(picker.ViewModel.StatusMessage), "the held save did not succeed");
            Check(ReferenceEquals(successor, frame.Content) && !settings.Load().TasteSeedDismissedProfileIds.Contains(profileId),
                "the retired picker redirected the frame or dismissed onboarding");

            await VerifyTourPickerAsync(submit);
            await VerifyLostPickerResponseAsync();

            auth.SetTokens("synthetic-access", "synthetic-refresh", 86400);
            auth.SetCurrentUser(new UserInfo { Id = "1", Username = "synthetic-admin", Role = "admin" });
            auth.SelectProfile("admin-profile", null, new Profile { Id = "admin-profile", Name = "Primary", IsPrimary = true });
            const string admin = "AdminShellPage/Activity";
            Check(navigation.Navigate<AdminShellPage>(new AdminRouteRequest(AdminRoute.Activity)), "the Admin shell was refused");
            await Until(AdminMounted, "the initial Admin Activity route did not mount");
            await VerifyAdminNavigationAsync(() => Check(navigation.RefreshCurrentEntry(), "Admin refresh was refused"),
                NavigationMode.New, "navigation-refresh", "refresh", admin);
            Check(navigation.Navigate<Page>("after-admin"), "could not leave Admin");
            await VerifyAdminNavigationAsync(navigation.GoBackImmediately, NavigationMode.Back, "navigation-back", "back", nameof(Page));
            navigation.GoBackImmediately();
            await VerifyAdminNavigationAsync(navigation.GoForwardImmediately, NavigationMode.Forward, "navigation-forward", "forward", nameof(Page));
        }
        finally
        {
            wire.ReleaseFavorites.TrySetResult();
            wire.FavoritesReload?.Release.TrySetResult();
            wire.FavoritesNextPage.Release.TrySetResult();
            wire.CatalogFavorites.Release.TrySetResult();
            wire.CatalogFavoriteFilters.Release.TrySetResult();
            wire.HomeLayout.Release.TrySetResult();
            wire.HomeSection.Release.TrySetResult();
            wire.HomeRowRefresh?.Release.TrySetResult();
            wire.HomeRowReorder?.Release.TrySetResult();
            wire.HomeUndo.Release.TrySetResult();
            wire.TasteSubmit.Release.TrySetResult();
            monitor.Stop();
            frame.Navigate(typeof(Page));
            parent.Children.Remove(frame); await Task.Delay(100);
            field.SetValue(null, previous);
        }

        async Task VerifyTourPickerAsync(MethodInfo submit)
        {
            var previousOwner = client.CaptureIdentityContext();
            auth.SelectProfile("tour-picker");
            wire.RecommendationGenre = "Drama";
            Check(navigation.Navigate<RecommendationsPage>(), "could not warm Recommendations");
            var recommendations = (RecommendationsPage)frame.Content;
            bool Showing(string genre) => recommendations.IsLoaded &&
                recommendations.ViewModel.Rows.FirstOrDefault()?.Label == genre &&
                recommendations.ViewModel.TasteProfile?.TopGenres.FirstOrDefault() == genre;
            await Until(() => Showing("Drama"), "Recommendations did not warm both reads");

            Check(navigation.Navigate<TasteSeedPage>(), "the tour picker was refused");
            await Until(() => frame.Content is TasteSeedPage { IsLoaded: true }, "the tour picker did not mount");
            typeof(TasteSeedPage).GetMethod("Cancel_Click", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(frame.Content, [frame.Content, new RoutedEventArgs()]);
            await Until(() => frame.Content is HomePage { IsLoaded: true }, "Skip did not open Home");
            navigation.GoBack();
            await Until(() => ReferenceEquals(frame.Content, recommendations) && Showing("Drama"),
                "Back after Skip did not return to the page before the picker");

            Check(navigation.Navigate<Page>("tour-origin") && navigation.Navigate<TasteSeedPage>(), "could not replay the tour picker");
            var tour = (TasteSeedPage)frame.Content;
            await Until(() => tour.IsLoaded && tour.ViewModel.Items.Count == 3, "the tour choices did not load");
            foreach (var item in tour.ViewModel.Items) tour.ViewModel.Toggle(item);
            await (Task)submit.Invoke(tour, null)!;
            await Until(() => ReferenceEquals(frame.Content, recommendations) && Showing("Comedy"),
                "the tour save reused pre-save discover rows or taste profile");
            wire.RecommendationGenre = "Mystery";
            await Until(() => Showing("Mystery"), "the delayed server refresh did not reach both recommendation reads");

            wire.RecommendationGenre = "Other";
            WeakReferenceMessenger.Default.Send(new RecommendationsInvalidated(previousOwner));
            await recommendations.ViewModel.LoadCommand.ExecuteAsync(null);
            Check(Showing("Mystery"), "a retired profile invalidated the current recommendations");
            navigation.GoBack();
            Check(frame.Content.GetType() == typeof(Page), "Back after saving reopened the picker or lost its origin");
        }

        async Task VerifyLostPickerResponseAsync()
        {
            auth.SelectProfile("lost-picker-response");
            var api = new RecommendationsApi(client);
            var warm = new RecommendationsViewModel(catalog, api);
            wire.RecommendationGenre = "Drama";
            await warm.LoadCommand.ExecuteAsync(null);
            Check(warm.Rows.Single().Label == "Drama", "the pre-save cache did not warm");
            warm.Suspend();

            var picker = new TasteSeedViewModel(api);
            await picker.LoadAsync();
            foreach (var item in picker.Items) picker.Toggle(item);
            wire.LoseTasteResponse = true;
            Check(!await picker.SubmitAsync() && !string.IsNullOrEmpty(picker.ErrorMessage),
                "a lost response did not leave the picker in its error state");
            warm.BeginVisit();
            await warm.LoadCommand.ExecuteAsync(null);
            Check(warm.Rows.Single().Label == "Comedy" && warm.TasteProfile?.TopGenres.FirstOrDefault() == "Comedy",
                "a committed save with a lost response left the pre-save cache valid");
            warm.Suspend();

            var firstVisit = new RecommendationsViewModel(catalog, api);
            wire.FailRecommendationRows = true;
            await firstVisit.LoadCommand.ExecuteAsync(null);
            Check(!string.IsNullOrEmpty(firstVisit.ErrorMessage), "the initial recommendation reads did not fail");
            wire.FailRecommendationRows = false;
            wire.RecommendationGenre = "Mystery";
            await Until(() => firstVisit.ErrorMessage == null && firstVisit.Rows.FirstOrDefault()?.Label == "Mystery" &&
                firstVisit.TasteProfile?.TopGenres.FirstOrDefault() == "Mystery",
                "the first scheduled refresh did not recover the failed initial load");
            firstVisit.Suspend();
            Check(wire.LostTasteResponses == 1, "the picker resubmitted after losing the response");
        }

        bool AdminMounted() => frame.Content is AdminShellPage { CurrentRoute: AdminRoute.Activity } shell &&
            ((Frame)typeof(AdminShellPage).GetField("_frame", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(shell)!).Content
                is AdminActivityPage { IsLoaded: true };

        async Task VerifyAdminNavigationAsync(Action navigate, NavigationMode frameMode, string operation, string action, string owner)
        {
            const string target = "AdminShellPage/Activity";
            await VerifyNavigationAsync(navigate, frameMode, operation, action, owner, target);
            await Until(AdminMounted, "the returning Admin Activity route did not mount");
            var final = UiStallLog.Shared.Stall(950, 700, 0, new(nameof(AdminShellPage), nameof(AdminRoute.Activity)), "idle");
            Check(DurationAtLeast(final, $@"\| last={action}:{target} (\d+)ms ago \|", 900),
                "the mounted inner route replaced the outer action: " + final);
        }

        async Task VerifyCollectionStallAsync(HeldResponse held, INotifyCollectionChanged items, NotifyCollectionChangedAction action,
            string page, string owner, string operation = "page-load-apply")
        {
            await held.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await Task.Delay(300); // Quiet ticks while the read is held must not count toward the application.
            var beforeApply = Lines(path).Count;
            var blocked = false;
            void SlowApply(object? sender, NotifyCollectionChangedEventArgs e)
            {
                if (blocked || e.Action != action) return;
                blocked = true;
                Thread.Sleep(950);
            }
            items.CollectionChanged += SlowApply;
            try
            {
                held.Release.TrySetResult();
                await Until(() => blocked && Lines(path).Skip(beforeApply).Any(text =>
                    text.Contains($"| page={page} |") && text.Contains($"| op_owner={owner} |") &&
                    DurationAtLeast(text, $@"longest_op={operation} (\d+)ms", 900)),
                    $"no ui_lag.txt line timed {operation} on {owner} ({action})");
            }
            finally { items.CollectionChanged -= SlowApply; }
        }

        async Task StartFavoritesPaginationAsync(ScrollViewer scroll, HeldResponse held)
        {
            await Until(() => scroll.ScrollableHeight > 640 || held.Started.Task.IsCompleted,
                "Favorites did not lay out a scrollable first page");
            if (!held.Started.Task.IsCompleted)
                scroll.ChangeView(null, scroll.ScrollableHeight, null, disableAnimation: true);
            await held.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }

        async Task VerifyFavoritesPaginationWithRemovalAsync(FavoritesPage page, ScrollViewer scroll, ComboBox sort, bool throwOnAdd = false)
        {
            var held = wire.FavoritesNextPage = new HeldResponse();
            scroll.ChangeView(null, 0, null, disableAnimation: true);
            await Until(() => scroll.VerticalOffset < 1, "Favorites did not return to the top before reloading");
            var vm = page.ViewModel;
            await vm.LoadCommand.ExecuteAsync(null);
            sort.SelectedIndex = 0; // Title sorting puts the appended item first.
            await StartFavoritesPaginationAsync(scroll, held);

            var countText = (TextBlock)page.FindName("ItemCountText");
            string CountLabel(int count) => AppStrings.Get("web.catalog.page.titleCount",
                new Dictionary<string, object?> { ["count"] = count, ["shown"] = count.ToString("N0", AppStrings.FormatCulture) });
            Check(vm.Items.Count == 50, "Favorites should be holding the next page with 50 items displayed");
            vm.Receive(new MediaSurfaceChanged(MediaSurfaceChangeKind.FavoriteRemoved, "favorite-1"));
            var atFortyNine = CountLabel(49);
            await Until(() => countText.Text == atFortyNine, "Favorites did not redraw its count during the held read");

            var beforeCount = Lines(path).Count;
            var blocked = false;
            var atFifty = CountLabel(50);
            var token = countText.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) =>
            {
                if (blocked || countText.Text != atFifty) return;
                blocked = true;
                Thread.Sleep(950);
            });
            var threw = false;
            void ThrowOnFirstAdd(object? sender, NotifyCollectionChangedEventArgs e)
            {
                if (threw || e.Action != NotifyCollectionChangedAction.Add) return;
                threw = true;
                throw new InvalidOperationException("Fixture first Add notification failure");
            }
            if (throwOnAdd) vm.Items.CollectionChanged += ThrowOnFirstAdd;
            try
            {
                held.Release.TrySetResult();
                await Until(() => blocked && Lines(path).Skip(beforeCount).Any(text =>
                    text.Contains("| page=FavoritesPage |") && text.Contains("| op_owner=FavoritesPage |") &&
                    DurationAtLeast(text, @"longest_op=favorites-count-render (\d+)ms", 900)),
                    "no ui_lag.txt line timed the Favorites count redraw after pagination");
                if (throwOnAdd) Check(threw, "the first Favorites Add did not exercise its listener failure");
                Check(vm.Items.Count == 50 && vm.Items[0].ContentId == "fixture-next-item" &&
                    vm.Items.All(item => item.ContentId != "favorite-1"),
                    "Favorites did not sort the appended item when a removal kept the count unchanged (throwOnAdd=" + throwOnAdd + ")");
            }
            finally
            {
                vm.Items.CollectionChanged -= ThrowOnFirstAdd;
                countText.UnregisterPropertyChangedCallback(TextBlock.TextProperty, token);
            }
        }

        async Task VerifyCatalogFiltersAsync(CatalogPage page, ItemsRepeater repeater)
        {
            var held = wire.CatalogFavoriteFilters;
            await held.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var library = (ComboBox)page.FindName("LibraryCombo");
            Check(repeater.Visibility == Visibility.Visible && library.Items.Count == 0,
                "Sidebar Favorites did not render items first while metadata was held");
            await Task.Delay(300); // Measure the filter continuation in a later timer interval.
            var beforeFilters = Lines(path).Count;
            var token = library.RegisterPropertyChangedCallback(ComboBox.SelectedIndexProperty, (_, _) =>
            {
                if (library.SelectedIndex == 0) Thread.Sleep(950);
            });
            try
            {
                held.Release.TrySetResult();
                await Until(() => Lines(path).Skip(beforeFilters).Any(text =>
                    text.Contains("| page=CatalogPage |") && text.Contains("| op_owner=CatalogPage/Favorites |") &&
                    DurationAtLeast(text, @"longest_op=favorites-filter-render (\d+)ms", 900)),
                    "no ui_lag.txt line timed the late sidebar Favorites filter setup");
                Check(library.Items.Count == 2, "Sidebar Favorites did not apply the library metadata");
            }
            finally { library.UnregisterPropertyChangedCallback(ComboBox.SelectedIndexProperty, token); }
        }

        async Task VerifyHomeRowRefreshAsync(HomePage page)
        {
            var panel = (Panel)page.FindName("SectionsPanel");
            await Until(() => panel.Children.OfType<SectionRow>().SingleOrDefault() is { IsLoaded: true, Section: { LoadCompleted: true } },
                "the populated Continue Watching row did not mount");
            var row = panel.Children.OfType<SectionRow>().Single();
            var repeater = (ItemsRepeater)row.FindName("CardsRepeater");
            var mountedItems = row.Section!.Items;
            Check(mountedItems.Count == 2 && mountedItems.All(item => item.Type == "ebook") &&
                ReferenceEquals(repeater.ItemTemplate, row.Resources["ContinuePosterCardTemplate"]),
                "Continue Watching did not start with the all-book cover template");

            var held = wire.HomeRowRefresh = new HeldResponse();
            page.ViewModel.InvalidateCache();
            await page.ViewModel.LoadCommand.ExecuteAsync(null);
            await held.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await Task.Delay(300);
            var beforeRowRefresh = Lines(path).Count;
            var sectionsChanged = false;
            void SectionReplaced(object? sender, NotifyCollectionChangedEventArgs e) => sectionsChanged = true;
            var landscape = row.Resources["LandscapeCardTemplate"];
            var token = repeater.RegisterPropertyChangedCallback(ItemsRepeater.ItemTemplateProperty, (_, _) =>
            {
                if (ReferenceEquals(repeater.ItemTemplate, landscape)) Thread.Sleep(950);
            });
            page.ViewModel.Sections.CollectionChanged += SectionReplaced;
            try
            {
                held.Release.TrySetResult();
                await Until(() => Lines(path).Skip(beforeRowRefresh).Any(text =>
                    text.Contains("| page=HomePage |") && text.Contains("| op_owner=HomePage |") &&
                    DurationAtLeast(text, @"longest_op=home-row-render (\d+)ms", 900)),
                    "no ui_lag.txt line timed the deferred Continue Watching template change");
                Check(!sectionsChanged && ReferenceEquals(row.Section?.Items, mountedItems) && mountedItems.Count == 2 &&
                    mountedItems.Any(item => item.Type == "episode"), "the Home refresh was not an in-place items-only change");
            }
            finally
            {
                page.ViewModel.Sections.CollectionChanged -= SectionReplaced;
                repeater.UnregisterPropertyChangedCallback(ItemsRepeater.ItemTemplateProperty, token);
            }

            var section = row.Section;
            var cardsSource = (INotifyCollectionChanged)repeater.ItemsSource;
            var original = mountedItems.ToArray();
            var reorder = wire.HomeRowReorder = new HeldResponse();
            wire.HomeRowReversed = true;
            page.ViewModel.InvalidateCache();
            await page.ViewModel.LoadCommand.ExecuteAsync(null);
            await VerifyCollectionStallAsync(reorder, cardsSource, NotifyCollectionChangedAction.Reset,
                nameof(HomePage), nameof(HomePage), "home-row-render");
            Check(ReferenceEquals(row.Section, section) && ReferenceEquals(repeater.ItemsSource, cardsSource) &&
                ReferenceEquals(repeater.ItemTemplate, landscape) && mountedItems.SequenceEqual(original.Reverse()),
                "the reorder did not retain the mounted row, template and cards");

            // Reorder back with no focused card. Delay the app's Width update on
            // the recycled cards, not the Reset notification or WinUI layout itself.
            await Until(() => Enumerable.Range(0, mountedItems.Count).All(i =>
                repeater.TryGetElement(i) is LandscapeCard card && ReferenceEquals(card.MediaItem, mountedItems[i])),
                "the reordered Home cards were not realized");
            var prepare = wire.HomeRowReorder = new HeldResponse();
            page.ViewModel.InvalidateCache();
            await page.ViewModel.LoadCommand.ExecuteAsync(null);
            await prepare.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await Task.Delay(300);
            for (var node = FocusManager.GetFocusedElement(row.XamlRoot) as DependencyObject; node != null; node = VisualTreeHelper.GetParent(node))
                Check(!ReferenceEquals(node, repeater), "the deferred preparation case must not restore card focus");
            var guard = (RepeaterItemsSource<MediaItem>)cardsSource;
            var resetDelivered = false;
            var blocked = false;
            void ResetCompleted() => resetDelivered = true;
            var width = typeof(SectionRow).GetField("_landscapeWidth", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var oldWidth = (double)width.GetValue(row)!;
            var targetWidth = oldWidth - 10;
            var tokens = Enumerable.Range(0, mountedItems.Count).Select(i =>
            {
                var card = (LandscapeCard)repeater.TryGetElement(i)!;
                var callback = card.RegisterPropertyChangedCallback(FrameworkElement.WidthProperty, (_, _) =>
                {
                    if (!resetDelivered || blocked || card.Width != targetWidth) return;
                    blocked = true;
                    Thread.Sleep(950);
                });
                return (card, callback);
            }).ToArray();
            guard.Resynced += ResetCompleted;
            var beforePreparation = Lines(path).Count;
            try
            {
                width.SetValue(row, targetWidth);
                wire.HomeRowReversed = false;
                prepare.Release.TrySetResult();
                await Until(() => blocked && HasHomeStall(beforePreparation, "home-row-render"),
                    "no Home stall timed card preparation after Reset delivery");
                Check(mountedItems.SequenceEqual(original), "the deferred preparation case did not reorder the Home row back");
            }
            finally
            {
                guard.Resynced -= ResetCompleted;
                foreach (var (card, callback) in tokens) card.UnregisterPropertyChangedCallback(FrameworkElement.WidthProperty, callback);
                width.SetValue(row, oldWidth);
            }
        }

        bool HasHomeStall(int before, string operation) => Lines(path).Skip(before).Any(text =>
            text.Contains("| page=HomePage |") && text.Contains("| op_owner=HomePage |") &&
            DurationAtLeast(text, $@"longest_op={operation} (\d+)ms", 900));

        static (ItemsRepeater Repeater, RepeaterItemsSource<MediaItem> Source) GetHomeCards(HomePage page)
        {
            var row = ((Panel)page.FindName("SectionsPanel")).Children.OfType<SectionRow>().Single();
            var repeater = (ItemsRepeater)row.FindName("CardsRepeater");
            return (repeater, (RepeaterItemsSource<MediaItem>)repeater.ItemsSource);
        }

        HomeDismissalApplied DismissSeries()
        {
            var owner = homeApi.CaptureContext();
            var series = new MediaItem { ContentId = "fixture-series", Type = "series" };
            var dismissal = new HomeDismissalApplied("continue_watching", series, owner);
            wire.HomeSeriesDismissed = true;
            WeakReferenceMessenger.Default.Send(dismissal);
            WeakReferenceMessenger.Default.Send(new MediaSurfaceChanged(MediaSurfaceChangeKind.HomeDismissed, series.ContentId,
                seriesId: series.ContentId, context: owner));
            return dismissal;
        }

        static void ClickUndo(Page page) => page.GetType().GetMethod("UndoButton_Click", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(page, [page, new RoutedEventArgs()]);

        async Task VerifyHomeUndoAsync(HomePage page, bool rejectAdd = false)
        {
            var (repeater, cardsSource) = GetHomeCards(page);
            var items = cardsSource.Source;
            var original = items.ToArray();
            var priorRejections = cardsSource.RejectedChanges;
            var response = wire.HomeUndo = new HeldResponse();
            DismissSeries();
            Check(items.Count == 1 && page.ViewModel.ShowUndoBanner, "the mounted Home row did not reflect the series dismissal");

            // Inject E_FAIL at the same delivery seam as WinUI for deterministic recovery coverage.
            void RejectAdd(object? sender, NotifyCollectionChangedEventArgs e)
            {
                if (e.Action == NotifyCollectionChangedAction.Add)
                    throw new COMException("Fixture rejected Undo Add", unchecked((int)0x80004005));
            }
            if (rejectAdd) cardsSource.CollectionChanged += RejectAdd;
            try
            {
                ClickUndo(page);
                await VerifyCollectionStallAsync(response, cardsSource,
                    rejectAdd ? NotifyCollectionChangedAction.Reset : NotifyCollectionChangedAction.Add,
                    nameof(HomePage), nameof(HomePage), "home-undo-restore");
                Check(cardsSource.RejectedChanges == priorRejections + (rejectAdd ? 1 : 0), "Undo did not exercise the expected Add path");
                Check(ReferenceEquals(repeater.ItemsSource, cardsSource) && items.SequenceEqual(original) && cardsSource.Cast<MediaItem>().SequenceEqual(original),
                    "Undo did not restore the series card in the mounted Home row");
            }
            finally { cardsSource.CollectionChanged -= RejectAdd; }
        }

        async Task VerifyHomeUndoWithPendingResetAsync(HomePage page)
        {
            var (_, cardsSource) = GetHomeCards(page);
            var original = cardsSource.Source.ToArray();
            var before = Lines(path).Count;
            var rejected = cardsSource.RejectedChanges;
            var added = false;
            var blocked = false;
            void RejectRemovalAndBlockReset(object? sender, NotifyCollectionChangedEventArgs e)
            {
                if (e.Action == NotifyCollectionChangedAction.Remove)
                    throw new COMException("Fixture rejected the pre-Undo removal", unchecked((int)0x80004005));
                if (e.Action == NotifyCollectionChangedAction.Add) added = true;
                if (e.Action != NotifyCollectionChangedAction.Reset || blocked || !cardsSource.Cast<MediaItem>().SequenceEqual(original)) return;
                blocked = true;
                Thread.Sleep(950);
            }
            cardsSource.CollectionChanged += RejectRemovalAndBlockReset;
            try
            {
                var dismissal = DismissSeries();
                Check(cardsSource.RejectedChanges == rejected + 1 && cardsSource.Count == 1, "the row did not queue recovery before Undo");
                // Deliver the section DELETE's success message in this same turn,
                // before the pre-existing recovery can consume its queued Reset.
                wire.HomeSeriesDismissed = false;
                WeakReferenceMessenger.Default.Send(new HomeDismissalUndone(dismissal.Surface, dismissal.Item.ContentId, dismissal.Context));
                Check(!added && !blocked && cardsSource.Count == 1 && cardsSource.Source.SequenceEqual(original),
                    "Undo did not coalesce into the already-queued Reset");
                await Until(() => blocked && HasHomeStall(before, "home-undo-restore"), "the already-queued Reset lost Undo attribution");
                Check(!added && cardsSource.Cast<MediaItem>().SequenceEqual(original), "the Reset did not publish the restored snapshot");
            }
            finally { cardsSource.CollectionChanged -= RejectRemovalAndBlockReset; }
        }

        async Task VerifySectionUndoAfterReturnAsync(HomePage page)
        {
            var (repeater, cardsSource) = GetHomeCards(page);
            var original = cardsSource.Source.ToArray();
            var response = wire.HomeUndo = new HeldResponse();
            Check(navigation.Navigate<CatalogPage>(new CatalogNavigation("section", SectionId: "fixture-row")), "the Home section route was refused");
            var section = (CatalogPage)frame.Content;
            var sectionCards = (ItemsRepeater)section.FindName("ItemsRepeater");
            await Until(() => section.IsLoaded && sectionCards.Visibility == Visibility.Visible &&
                ((IEnumerable<MediaItem>)sectionCards.ItemsSource).Count() == original.Length, "the Home section catalog did not load");
            DismissSeries();
            var undoBanner = (FrameworkElement)section.FindName("UndoBanner");
            await Until(() => undoBanner.Visibility == Visibility.Visible, "the section dismissal did not offer Undo");
            ClickUndo(section);
            await response.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            navigation.GoBackImmediately();
            await Until(() => ReferenceEquals(frame.Content, page) && page.IsLoaded && repeater.IsLoaded && cardsSource.Count == 1,
                "the dismissed Home row did not remount during the section DELETE");
            Check(page.ViewModel.ShowUndoBanner && cardsSource.Source.Count == 1, "Home lost the matching dismissal before the section DELETE resolved");
            await VerifyCollectionStallAsync(response, cardsSource, NotifyCollectionChangedAction.Add,
                nameof(HomePage), nameof(HomePage), "home-undo-restore");
            Check(!page.ViewModel.ShowUndoBanner && ReferenceEquals(repeater.ItemsSource, cardsSource) && cardsSource.Source.SequenceEqual(original),
                "the departed section's Undo did not restore the original Home cards");
        }

        async Task VerifyNavigationAsync(Action navigate, NavigationMode frameMode, string operation, string action, string owner, string target)
        {
            var beforeNavigation = Lines(path).Count;
            var blocked = false;
            NavigatingCancelEventHandler blockNavigation = (_, e) =>
            {
                Check(e.NavigationMode == frameMode, $"{operation} unexpectedly used Frame mode {e.NavigationMode}");
                blocked = true;
                Thread.Sleep(950);
            };
            frame.Navigating += blockNavigation;
            try { navigate(); }
            finally { frame.Navigating -= blockNavigation; }
            Check(blocked, operation + " did not enter the Frame");
            string? transition = null;
            await Until(() => (transition = Lines(path).Skip(beforeNavigation).LastOrDefault(text =>
                text.Contains($"| op_owner={owner} | op_target={target} |"))) != null,
                "no ui_lag.txt line named the slow " + operation);
            var displayed = target.Split('/');
            Check(transition!.Contains($"| page={displayed[0]} | admin={(displayed.Length == 2 ? displayed[1] : "-")} |") &&
                DurationAtLeast(transition, $@"\| last={action}:{target} (\d+)ms ago \|", 900) &&
                DurationAtLeast(transition, $@"longest_op={operation} (\d+)ms", 900) &&
                !transition.Contains("fixture-route-argument"),
                "the transition must name both pages, the duration and the start age without route arguments: " + transition);
            Program.Log("PASS: a slow Frame navigation wrote: " + transition);
        }
    }

    /// <summary>Opt-in physical XButton1 check; does not inject global input.</summary>
    internal static async Task VerifyPhysicalPointerBackAsync()
    {
        await using var scope = EpisodeQuickPlayNativeFixture.CreateOwnedDispatcherShell();
        var window = SiloPlayer.App.MainWindowInstance!;
        var navigation = (NavigationService)SiloPlayer.App.Services.GetService(typeof(NavigationService))!;
        var frame = navigation.Frame!;
        var nav = (NavigationView)((FrameworkElement)window.Content).FindName("NavView");
        navigation.BackNavigationRequestHandler = null;
        window.AppWindow.ResizeClient(new(1100, 800));
        window.Activate();
        Check(navigation.NavigateImmediately(typeof(Page), "first") && navigation.NavigateImmediately(typeof(Page), "second"),
            "could not create pointer Back history");
        window.Title = "Silo stall fixture — use XButton1 in this window";
        ((Page)frame.Content).Content = new TextBlock
        {
            Text = "Press the mouse Back (XButton1) button here once.",
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        await Until(() => frame.Content is Page { IsLoaded: true }, "pointer fixture did not mount");
        nav.IsPaneOpen = false;

        var monitor = new UiStallMonitor(UiStallLog.Shared, () => frame, () => "idle");
        var path = Path.Combine(Program.ResultDirectory, "ui_lag.txt");
        var before = Lines(path).Count;
        var back = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void BlockBack(object sender, NavigatingCancelEventArgs e) { if (e.NavigationMode == NavigationMode.Back) Thread.Sleep(950); }
        void CommitBack(object sender, NavigationEventArgs e) { if (e.NavigationMode == NavigationMode.Back) back.TrySetResult(); }
        frame.Navigating += BlockBack;
        frame.Navigated += CommitBack;
        monitor.Start();
        try
        {
            Program.Log("PHYSICAL_STALL_BACK_READY: press XButton1 in the isolated Silo stall fixture window.");
            await back.Task.WaitAsync(TimeSpan.FromMinutes(2));
            await Until(() => Lines(path).Skip(before).Any(text =>
                DurationAtLeast(text, @"\| last=back:Page (\d+)ms ago \|", 900) &&
                DurationAtLeast(text, @"longest_op=navigation-back (\d+)ms", 900)),
                "the slow pointer Back was missing or overwritten by a click");
            Program.Log("PASS: a physical XButton1 press retained the slow Back action and its start age.");
        }
        finally
        {
            monitor.Stop();
            frame.Navigating -= BlockBack;
            frame.Navigated -= CommitBack;
        }
    }

    private static bool DurationAtLeast(string line, string pattern, long minimum)
    {
        var match = System.Text.RegularExpressions.Regex.Match(line, pattern);
        return match.Success && long.Parse(match.Groups[1].Value) >= minimum;
    }

    internal static List<string> Lines(string path)
    {
        if (!File.Exists(path)) return [];
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        var lines = new List<string>();
        while (reader.ReadLine() is { } text) lines.Add(text);
        return lines;
    }

    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException("UI stall log: " + message); }
    private static async Task Until(Func<bool> ready, string message)
    {
        for (var attempt = 0; attempt < 200; attempt++) { if (ready()) return; await Task.Delay(25); }
        if (!ready()) throw new TimeoutException("UI stall log: " + message);
    }

    private sealed class Services(IServiceProvider fallback, Dictionary<Type, Func<object>> factories) : IServiceProvider
    { public object? GetService(Type type) => factories.TryGetValue(type, out var factory) ? factory() : fallback.GetService(type); }

    private sealed class HeldResponse
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal async Task WaitAsync(CancellationToken ct)
        {
            Started.TrySetResult();
            await Release.Task.WaitAsync(ct);
        }
    }

    private sealed class Wire : HttpMessageHandler
    {
        private const string Movie = """{"content_id":"fixture-item","title":"Fixture movie","type":"movie"}""";
        private const string HomeRowMetadata = """
            "id":"fixture-row","section_type":"continue_watching","title":"Fixture row","item_limit":10
            """;
        internal readonly TaskCompletionSource FavoritesStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource ReleaseFavorites = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal HeldResponse? FavoritesReload;
        internal HeldResponse FavoritesNextPage = new();
        internal readonly HeldResponse CatalogFavorites = new();
        internal readonly HeldResponse CatalogFavoriteFilters = new();
        internal readonly HeldResponse HomeLayout = new();
        internal readonly HeldResponse HomeSection = new();
        internal HeldResponse? HomeRowRefresh;
        internal HeldResponse? HomeRowReorder;
        internal volatile bool HomeRowReversed;
        internal HeldResponse HomeUndo = new();
        internal volatile bool HomeSeriesDismissed;
        internal readonly HeldResponse TasteSubmit = new();
        internal volatile string RecommendationGenre = "Drama";
        internal volatile bool FailRecommendationRows;
        internal volatile bool LoseTasteResponse;
        internal int LostTasteResponses;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri?.Host != "ui-stall.invalid") throw new InvalidOperationException("UI stall fixture attempted external network.");
            switch (request.RequestUri.AbsolutePath)
            {
                case "/api/v2/favorites" when request.RequestUri.Query.Contains("cursor=fixture-next", StringComparison.Ordinal):
                    await FavoritesNextPage.WaitAsync(ct);
                    return Json("""{"items":[{"content_id":"fixture-next-item","title":"A new favorite","type":"movie"}],"page":{"has_more":false}}""");
                case "/api/v2/favorites":
                    FavoritesStarted.TrySetResult();
                    await ReleaseFavorites.Task.WaitAsync(ct);
                    if (FavoritesReload is { } reload)
                    {
                        await reload.WaitAsync(ct);
                        var page = string.Join(",", Enumerable.Range(1, 49).Select(index =>
                            $"{{\"content_id\":\"favorite-{index}\",\"title\":\"Favorite {index}\",\"type\":\"movie\"}}"));
                        return Json("{\"items\":[" + Movie + "," + page + "],\"page\":{\"has_more\":true,\"next_cursor\":\"fixture-next\"}}");
                    }
                    return Json("{\"items\":[" + Movie + "],\"page\":{\"has_more\":false}}");
                case "/api/v2/catalog" when request.RequestUri.Query.Contains("source=favorites", StringComparison.Ordinal):
                    await CatalogFavorites.WaitAsync(ct);
                    return Json("{\"items\":[" + Movie + "],\"total\":1,\"total_exact\":true,\"page\":{\"has_more\":false}}");
                case "/api/v2/catalog" when request.RequestUri.Query.Contains("source=section", StringComparison.Ordinal):
                    const string episode = """{"content_id":"fixture-episode","title":"Fixture episode","type":"episode","series_id":"fixture-series","item_source":"continue_watching"}""";
                    var sectionItems = HomeSeriesDismissed ? Movie : Movie + "," + episode;
                    return Json("{\"items\":[" + sectionItems + "],\"total\":" + (HomeSeriesDismissed ? 1 : 2) + ",\"total_exact\":true,\"page\":{\"has_more\":false}}");
                case "/api/v2/user/libraries":
                    return Json("""{"items":[{"id":1,"name":"Fixture library"}]}""");
                case "/api/v2/catalog/filters" when request.RequestUri.Query.Contains("source=favorites", StringComparison.Ordinal):
                    await CatalogFavoriteFilters.WaitAsync(ct);
                    return Json("""{"genres":["Drama"]}""");
                case "/api/v2/home/layout":
                    await HomeLayout.WaitAsync(ct);
                    return Json("{\"sections\":[{" + HomeRowMetadata + "}]}");
                case "/api/v2/home/sections/fixture-row/items":
                    await HomeSection.WaitAsync(ct);
                    // A row of books alone draws covers (official #2362); the episode that follows turns it wide.
                    const string first = """{"content_id":"fixture-item","title":"Fixture book","type":"ebook","item_source":"continue_watching"}""";
                    var second = """{"content_id":"fixture-second","title":"Second book","type":"ebook","item_source":"continue_watching"}""";
                    if (HomeRowRefresh is { } refresh)
                    {
                        await refresh.WaitAsync(ct);
                        second = """{"content_id":"fixture-episode","title":"Fixture episode","type":"episode","series_id":"fixture-series","item_source":"continue_watching"}""";
                    }
                    var homeItems = first + "," + second;
                    if (HomeRowReorder is { } reorder)
                    {
                        await reorder.WaitAsync(ct);
                        if (HomeRowReversed) homeItems = second + "," + first;
                    }
                    if (HomeSeriesDismissed) homeItems = first;
                    return Json("{" + HomeRowMetadata + ",\"items\":[" + homeItems + "]}");
                case "/api/v2/home/dismissals/continue_watching/fixture-series" when request.Method == HttpMethod.Delete:
                    await HomeUndo.WaitAsync(ct);
                    HomeSeriesDismissed = false;
                    return new(HttpStatusCode.NoContent);
                case "/api/v2/recommendations/discover" when FailRecommendationRows:
                case "/api/v2/recommendations/for-you/rows" when FailRecommendationRows:
                    return new(HttpStatusCode.ServiceUnavailable);
                case "/api/v2/recommendations/discover":
                    return Json($$"""{"items":[{"type":"cluster","title":"{{RecommendationGenre}}","items":[{{Movie}}]}]}""");
                case "/api/v2/recommendations/taste-profile":
                    return Json($$"""{"top_genres":["{{RecommendationGenre}}"],"favorite_directors":[],"signal_counts":{} }""");
                case "/api/v2/recommendations/taste-seed/items":
                    return Json("""{"items":[{"content_id":"a","title":"A","type":"movie"},{"content_id":"b","title":"B","type":"movie"},{"content_id":"c","title":"C","type":"movie"}],"page":{"has_more":false}}""");
                case "/api/v2/recommendations/taste-seed" when request.Method == HttpMethod.Post:
                    await TasteSubmit.WaitAsync(ct);
                    RecommendationGenre = "Comedy";
                    if (LoseTasteResponse)
                    {
                        Interlocked.Increment(ref LostTasteResponses);
                        throw new HttpRequestException("Lost response after committing favorites");
                    }
                    return Json("""{"added":3}""");
                case "/api/v2/events/ticket":
                    return new(HttpStatusCode.ServiceUnavailable); // Never upgrade a synthetic connection.
                default:
                    return Json("""{"items":[],"total":0,"total_exact":true,"page":{"has_more":false}}""");
            }
        }

        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
        { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
    }
}
