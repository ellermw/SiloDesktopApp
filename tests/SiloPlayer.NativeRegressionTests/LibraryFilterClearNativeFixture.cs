using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;

internal static class LibraryFilterClearNativeFixture
{
    internal static async Task RunAsync(StackPanel parent, bool studioLinkOnly = false)
    {
        var servicesField = typeof(SiloPlayer.App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previous = (IServiceProvider)servicesField.GetValue(null)!;
        using var wire = new Wire();
        using var http = new HttpClient(wire);
        var client = new SiloApiClient(http); client.SetBaseUrl("https://filter-clear.invalid");
        using var auth = new AuthService(client, new AuthApi(client));
        auth.SetCurrentUser(new() { Id = "fixture", Role = "user" });
        auth.SelectProfile("fixture", profile: new() { Id = "fixture", Name = "Fixture" });
        var catalog = new CatalogApi(client); var settings = new SettingsApi(client);
        var navigation = new NavigationService();
        using var events = new EventChannelClient(client, auth);
        using var images = new ImageService(Path.Combine(Program.ResultDirectory, "images"));
        servicesField.SetValue(null, new Services(previous, new()
        {
            [typeof(SiloApiClient)] = client, [typeof(AuthService)] = auth, [typeof(CatalogApi)] = catalog,
            [typeof(SettingsApi)] = settings, [typeof(NavigationService)] = navigation,
            [typeof(SettingsService)] = new SettingsService(Path.Combine(Program.ResultDirectory, "settings")),
            [typeof(UICustomizationService)] = new UICustomizationService(settings),
            [typeof(CardOverlayService)] = new CardOverlayService(settings),
            [typeof(EventChannelClient)] = events, [typeof(ImageService)] = images, [typeof(HttpClient)] = http,
        }, () => new LibraryViewModel(catalog)));
        var root = new Grid(); var window = new Window { Content = root }; Frame? frame = null;
        try
        {
            window.AppWindow.Move(new Windows.Graphics.PointInt32(-20000, -20000));
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(1280, 900)); window.AppWindow.Show(false);
            async Task<LibraryPage> Mount(LibraryPage.FieldFilter? filter = null)
            {
                if (frame != null) { frame.Navigate(typeof(Page)); await Task.Delay(80); root.Children.Remove(frame); }
                frame = new Frame(); root.Children.Add(frame); navigation.Frame = frame;
                frame.Navigate(typeof(LibraryPage), new LibraryPage.NavigationArgs(new Library { Id = 11, Name = "Adult Scenes", Type = wire.LibraryType }, "Library", InitialFilter: filter));
                var page = (LibraryPage)frame.Content;
                await Until(() => page.IsLoaded && page.ViewModel.Library?.Id == 11 && page.ViewModel.Items.Count > 0 && !page.ViewModel.IsLoading);
                page.UpdateLayout(); return page;
            }
            var failures = new List<string>();
            // A detail page's studio link (official #5234) opens the library on that studio alone: the remembered filters do not narrow it.
            wire.SavedSearch = "?tab=library&genre=Drama&year_min=2000"; wire.LastCatalogQuery = null;
            var linked = await Mount(new LibraryPage.FieldFilter("studio", "Marvel Studios", "movie"));
            await Task.Delay(700);
            var asked = Uri.UnescapeDataString(wire.LastCatalogQuery ?? "");
            if (!asked.Contains("studio") || !asked.Contains("Marvel Studios") || asked.Contains("Drama") || asked.Contains("year"))
                failures.Add("studio link: the library read must ask for studio 'Marvel Studios' only; it asked '" + asked + "'.");
            var linkedBadges = (SiloPlayer.Controls.WrapPanel)linked.FindName("FilterBadgesPanel");
            if (linkedBadges.Children.Count == 0) failures.Add("studio link: the studio filter must show as an active filter.");
            await MediaParityNativeFixture.CaptureAsync(root, "library-studio-link-1280.png");
            Program.Log("Studio link: library read '" + asked + "', active filters=" + linkedBadges.Children.Count + ".");
            frame!.Navigate(typeof(Page)); await Task.Delay(700); root.Children.Remove(frame); frame = null;
            if (studioLinkOnly)
            {
                if (failures.Count > 0) throw new InvalidOperationException(string.Join("\n", failures));
                Program.Log("PASS: a detail studio link opens the library on that studio and media type alone, replacing the remembered filters.");
                return;
            }
            foreach (var scenario in new[] { "grouped", "guided", "promoted", "audiobook" })
            foreach (var clearAll in new[] { true, false })
            {
                if (scenario == "promoted" && clearAll || scenario == "audiobook" && !clearAll) continue;
                var advanced = scenario is "grouped" or "audiobook";
                wire.LibraryType = scenario == "audiobook" ? "audiobook" : "movie";
                catalog.InvalidateLibraryCache();
                wire.SavedSearch = advanced
                    ? "?tab=library&sort=title&order=asc&groups[0][match]=all&groups[0][rules][0][field]=year&groups[0][rules][0][op]=gte&groups[0][rules][0][value]=2000&groups[0][rules][1][field]=resolution&groups[0][rules][1][op]=is&groups[0][rules][1][value]=2160p"
                    : "?tab=library&genre=Drama&year_min=2000&year_max=2009";
                // Simulate the server change between scenarios, invalidating the prior confirmed snapshot.
                settings.NotifyLocalizedSettingChanged("ui.library_page_state");
                var page = await Mount();
                await Task.Delay(700); // Let the initial ShowTab state save finish before testing removal.
                var badges = (SiloPlayer.Controls.WrapPanel)page.FindName("FilterBadgesPanel");
                if (badges.Children.Count != 2) throw new InvalidOperationException($"Expected two filters (grouped={advanced}), saw {badges.Children.Count}. Query: {Uri.UnescapeDataString(wire.LastCatalogQuery ?? "")}");
                if (!advanced)
                {
                    var expected = SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.filters.badgeYearRange",
                        new Dictionary<string, object?> { ["from"] = "2000", ["to"] = "2009" });
                    var range = Descendants<TextBlock>(badges).Single(text => text.Text == expected);
                    var remove = SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.filters.removeBadge",
                        new Dictionary<string, object?> { ["filter"] = expected });
                    if (range.FontSize != 12 || range.FontWeight.Weight != 500 || !range.FontFamily.Source.Contains("Plus Jakarta Sans") ||
                        !Descendants<Button>(badges).Any(b => Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(b) == remove))
                        failures.Add("Guided year bounds need one themed badge with an accessible remove button.");
                    if (scenario == "promoted")
                    {
                        var sheet = (SiloPlayer.Controls.SlideSheet)page.FindName("FiltersSheet");
                        Invoke((Button)page.FindName("OpenFiltersButton"));
                        await Until(() => sheet.IsOpen && page.ViewModel.UseAdvancedRules);
                        sheet.IsOpen = false;
                        page.UpdateLayout();
                        Invoke(Descendants<Button>(badges).Single(b => Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(b) == remove));
                        await Until(() => badges.Children.Count == 1 && !page.ViewModel.IsLoading);
                        if (page.ViewModel.AdvancedGroups.SelectMany(g => g.Rules).Any(r => r.Field == "year") ||
                            Uri.UnescapeDataString(wire.LastCatalogQuery ?? "").Contains("year"))
                            failures.Add("Removing a promoted range retained its grouped year predicates.");
                        // Edit the remaining genre draft and remove that genre before the 400ms apply.
                        SetRule(page, "hdr", true);
                        page.UpdateLayout();
                        if (badges.Children.Count != 2) throw new InvalidOperationException("Library badges still own the pre-HDR draft.");
                    }
                }
                var writesBefore = wire.Writes;
                if (clearAll)
                {
                    Invoke((Button)page.FindName("ClearAllFiltersButton"));
                    await Until(() => badges.Children.Count == 0 && !page.ViewModel.IsLoading);
                    if (scenario == "audiobook")
                    {
                        var books = (FrameworkElement)page.FindName("LibraryContentArea");
                        Invoke((Button)page.FindName("AudiobookSeriesButton"));
                        await Until(() => books.Visibility == Visibility.Collapsed);
                        Invoke((Button)page.FindName("AudiobookBooksButton"));
                        await Until(() => books.Visibility == Visibility.Visible);
                        if (badges.Children.Count != 0 || ((FrameworkElement)page.FindName("ActiveFiltersBar")).Visibility != Visibility.Collapsed ||
                            page.ViewModel.AdvancedGroups.Any(group => group.Rules.Count > 0))
                            failures.Add("Switching audiobook axes revived cleared badges or rules.");
                    }
                }
                else
                {
                    for (int remaining = 1; remaining >= 0; remaining--)
                    {
                        Invoke(Descendants<Button>(badges.Children[0]).Single());
                        await Until(() => badges.Children.Count == remaining && !page.ViewModel.IsLoading);
                        if (scenario == "promoted" && remaining == 1 && page.ViewModel.AdvancedGroups.SelectMany(g => g.Rules).Single().Field != "hdr")
                            failures.Add("Removing a genre during the debounce discarded the newer HDR edit.");
                        page.UpdateLayout();
                    }
                }
                await Task.Delay(750);
                var label = $"{scenario}/{(clearAll ? "Clear All" : "chip removal")}";
                if (wire.Writes <= writesBefore) failures.Add(label + ": removing filters did not persist the new library state.");
                // Navigate away and create a fresh native page, like reopening a library.
                var reopened = await Mount();
                var restoredBadges = (SiloPlayer.Controls.WrapPanel)reopened.FindName("FilterBadgesPanel");
                if (restoredBadges.Children.Count != 0) failures.Add(label + $": reopening restored {restoredBadges.Children.Count} cleared filters.");
                if (wire.OtherSearch != "?tab=collections") failures.Add(label + ": another library's remembered state changed.");
                Program.Log($"Filter clear {label}: saved writes={wire.Writes - writesBefore}, reopened filters={restoredBadges.Children.Count}.");
                if (scenario == "grouped" && clearAll)
                {
                    async Task CheckGenreLinkAsync(string genre)
                    {
                        var cachedFrame = frame!;
                        cachedFrame.Navigate(typeof(Page));
                        await Until(() => !reopened.IsLoaded);
                        wire.LastCatalogQuery = null;
                        cachedFrame.Navigate(typeof(LibraryPage), new LibraryPage.NavigationArgs(reopened.ViewModel.Library!, InitialGenre: genre));
                        if (!ReferenceEquals(cachedFrame.Content, reopened)) throw new InvalidOperationException("Genre navigation did not reuse the cached library.");
                        await Until(() => reopened.IsLoaded && wire.LastCatalogQuery != null && !reopened.ViewModel.IsLoading);
                        await Until(() => wire.SavedSearch.Contains(genre));
                        reopened.UpdateLayout();
                        var caption = SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.filters.badgeGenre", new Dictionary<string, object?> { ["genre"] = genre });
                        if (!Uri.UnescapeDataString(wire.LastCatalogQuery!).Contains(genre) || restoredBadges.Children.Count != 1 ||
                            !Descendants<TextBlock>(restoredBadges).Any(text => text.Text == caption))
                            failures.Add($"Cached library did not apply the {genre} link to the request and badge.");
                    }

                    var sheet = (SiloPlayer.Controls.SlideSheet)reopened.FindName("FiltersSheet");
                    Invoke((Button)reopened.FindName("OpenFiltersButton"));
                    await Until(() => sheet.IsOpen && reopened.ViewModel.UseAdvancedRules);
                    sheet.IsOpen = false;
                    await CheckGenreLinkAsync("Drama");
                    await CheckGenreLinkAsync("Comedy"); // Replace the only grouped rule.
                    SetRule(reopened, "hdr", true);
                    reopened.UpdateLayout();
                    Invoke((Button)reopened.FindName("ClearAllFiltersButton"));
                    await Until(() => restoredBadges.Children.Count == 0 && !reopened.ViewModel.IsLoading);
                    await CheckGenreLinkAsync("Drama");
                }
                frame!.Navigate(typeof(Page)); await Task.Delay(700); root.Children.Remove(frame); frame = null;
            }
            wire.LibraryType = "mixed";
            wire.SavedSearch = "?tab=library&genre=Drama&sort=year&order=asc";
            catalog.InvalidateLibraryCache();
            settings.NotifyLocalizedSettingChanged("ui.library_page_state");
            var sorted = await Mount();
            var sortedBadges = (Panel)sorted.FindName("FilterBadgesPanel");
            var order = (ComboBox)sorted.FindName("OrderComboBox");
            foreach (var clear in new[] { false, true })
            {
                ((ComboBox)sorted.FindName("BrowseTypeComboBox")).SelectedValue = "movie";
                await Until(() => sortedBadges.Children.Count == 2 && !sorted.ViewModel.IsLoading);
                order.SelectedIndex = 1;
                await Until(() => sorted.ViewModel.SelectedOrder == "asc" && !sorted.ViewModel.IsLoading);
                sorted.UpdateLayout();
                if (clear) Invoke((Button)sorted.FindName("ClearAllFiltersButton"));
                else Invoke(Descendants<Button>(sortedBadges.Children[0]).Single());
                await Until(() => sorted.ViewModel.SelectedType == null && !sorted.ViewModel.IsLoading);
                if (sorted.ViewModel.SelectedSort != "year" || sorted.ViewModel.SelectedOrder != "asc" || order.SelectedIndex != 1)
                    failures.Add($"Clearing Type (Clear All={clear}) changed Year ascending.");
            }
            frame!.Navigate(typeof(Page)); await Task.Delay(700); root.Children.Remove(frame); frame = null;
            wire.SavedSearch = "?tab=library&genre=Drama";
            catalog.InvalidateLibraryCache();
            settings.NotifyLocalizedSettingChanged("ui.library_page_state");
            var mixed = await Mount();
            var type = (ComboBox)mixed.FindName("BrowseTypeComboBox");
            var sort = (ComboBox)mixed.FindName("SortComboBox");
            var mixedBadges = (Panel)mixed.FindName("FilterBadgesPanel");
            foreach (var clear in new[] { false, true })
            {
                type.SelectedValue = "audiobook";
                await Until(() => mixedBadges.Children.Count == 2 && !mixed.ViewModel.IsLoading);
                sort.SelectedValue = "narrator";
                await Until(() => mixed.ViewModel.SelectedSort == "narrator" && !mixed.ViewModel.IsLoading);
                mixed.UpdateLayout();
                if (clear)
                {
                    Invoke((Button)mixed.FindName("OpenFiltersButton"));
                    var sheet = (SiloPlayer.Controls.SlideSheet)mixed.FindName("FiltersSheet");
                    await Until(() => sheet.IsOpen);
                    SetRule(mixed, "watched", true);
                    sheet.IsOpen = false;
                    mixed.UpdateLayout();
                    var listening = SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.filters.badgeListening", new Dictionary<string, object?> { ["status"] = "watched" });
                    if (!Descendants<TextBlock>(mixedBadges).Any(text => text.Text == listening)) failures.Add("Mixed-library progress ignored the selected audiobook scope.");
                    Invoke((Button)mixed.FindName("ClearAllFiltersButton"));
                }
                else Invoke(Descendants<Button>(mixedBadges.Children[0]).Single());
                await Until(() => mixed.ViewModel.SelectedType == null && !mixed.ViewModel.IsLoading);
                if (type.SelectedIndex != 0 || ((ComboBox)mixed.FindName("MediaTypeComboBox")).SelectedIndex != 0 ||
                    mixed.ViewModel.SelectedSort == "narrator" || sort.SelectedValue as string != mixed.ViewModel.SelectedSort)
                    failures.Add("Clearing the Library type left selectors or audiobook sort out of sync.");
            }
            if (failures.Count > 0) throw new InvalidOperationException(string.Join("\n", failures));
            Program.Log("PASS: Clear All and individual badge removal persist cleared guided/grouped filters across native page recreation; unrelated library state is preserved.");
        }
        finally
        {
            frame?.Navigate(typeof(Page)); navigation.Frame = null; root.Children.Clear();
            await Task.Delay(300); window.Close(); servicesField.SetValue(null, previous);
        }
    }
    private static void SetRule(LibraryPage page, string field, object value)
    {
        var editor = ((Panel)page.FindName("AdvancedRulesHost")).Children.Single();
        editor.GetType().GetMethod("SetRule", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(editor, [field, "is", value]);
    }
    private static void Invoke(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
    private static async Task Until(Func<bool> ready) { for (var n = 0; n < 200 && !ready(); n++) await Task.Delay(25); if (!ready()) throw new InvalidOperationException("Library failed to settle."); }
    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i); if (child is T match) yield return match;
            foreach (var next in Descendants<T>(child)) yield return next;
        }
    }
    private sealed class Services(IServiceProvider fallback, Dictionary<Type, object> values, Func<LibraryViewModel> factory) : IServiceProvider
    { public object? GetService(Type type) => type == typeof(LibraryViewModel) ? factory() : values.GetValueOrDefault(type) ?? fallback.GetService(type); }
    private sealed class Wire : HttpMessageHandler
    {
        internal string LibraryType = "movie";
        internal string SavedSearch = "?tab=library";
        internal string OtherSearch = "?tab=collections";
        internal int Writes;
        internal string? LastCatalogQuery;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri?.Host != "filter-clear.invalid") throw new InvalidOperationException("External fixture request blocked.");
            var path = request.RequestUri.AbsolutePath;
            object body = new { items = Array.Empty<object>() };
            if (request.Method == HttpMethod.Put && path.EndsWith("ui.library_page_state"))
            {
                var doc = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(ct));
                var libraries = doc.GetProperty("value").GetProperty("libraries");
                SavedSearch = libraries.GetProperty("11").GetProperty("search").GetString()!;
                OtherSearch = libraries.GetProperty("12").GetProperty("search").GetString()!; Writes++;
            }
            else if (path.EndsWith("/settings/values/effective")) body = new { items = new object[]
            {
                new { key = "ui.disabled_library_ids", value = Array.Empty<int>() },
                new { key = "ui.remember_library_page_state", value = (object)true },
                new { key = "ui.library_page_state", value = (object)new { version = 1, libraries = new Dictionary<string, object> { ["11"] = new { search = SavedSearch }, ["12"] = new { search = OtherSearch } } } },
                new { key = "ui.card_presentation", value = (object)new { poster_size = "standard", caption = "title_metadata" } },
            } };
            else if (path == "/api/v2/events/ws-ticket") return new(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{\"error\":\"fixture_no_socket\"}") };
            else if (path == "/api/v2/catalog") { LastCatalogQuery = request.RequestUri.Query; body = new { items = new[] { new { content_id = "fixture-item", type = "movie", title = "Fixture item" } }, total = 1, window_cursor = "fixture-cursor", page = new { has_more = false } }; }
            else if (path == "/api/v2/catalog/filters") body = new { genres = new[] { "Drama" }, resolutions = new[] { "2160p" } };
            else if (path == "/api/v2/catalog/search/capabilities") body = new { people_media_scope = true };
            else if (path == "/api/v2/catalog/audiobook-groups") body = new { items = Array.Empty<object>(), page = new { has_more = false } };
            else if (path == "/api/v2/user/libraries") body = new { items = new[] { new { id = 11, name = "Adult Scenes", type = LibraryType } } };
            else if (path.StartsWith("/api/v2/settings/") || path == "/api/v2/library/11/layout") { }
            else throw new InvalidOperationException("Unexpected fixture route: " + path);
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body)) };
        }
    }
}
