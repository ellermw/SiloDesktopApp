using System.Net;
using System.Reflection;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.HomeOnNow;
using SiloPlayer.Core.Services.Tv;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;
using SiloPlayer.Views.Dialogs;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

/// <summary>
/// On Now rows (official #7062, #7071) with synthetic data. Selector home-on-now: rows among Home's sections, a held
/// place that keeps its bounds from the first frame to the loaded cards, an empty and a failed row, a server without
/// Live TV, and a narrow window. Selector home-on-now-editor: Customize Home with a server row and an own row, a move,
/// and the On Now kind of the Add row gallery with its form.
/// </summary>
internal static class HomeOnNowNativeFixture
{
    private const string Host = "https://on-now-native.invalid";

    // ----- Home ----------------------------------------------------------------------------------------------------------

    internal static async Task RunAsync(Window window)
    {
        var field = typeof(SiloPlayer.App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
        var original = (IServiceProvider)field.GetValue(null)!;
        var previous = window.Content;
        var previousSize = window.AppWindow.Size;
        if (window.AppWindow.Presenter is OverlappedPresenter presenter) presenter.SetBorderAndTitleBar(false, false);
        var art = await PngAsync(320, 180, false);
        var logo = await PngAsync(160, 160, true);
        var local = new SettingsService(Path.Combine(Program.ResultDirectory, "home-on-now-settings"));
        var player = new FakePlayer();
        var page = new FakePage();
        try
        {
            // A first visit: nothing is held, rows appear as their channels arrive.
            await VisitAsync(window, field, original, local, player, page, art, logo, 1440, 1500, new Wire(art, logo), async (root, home, sections, wire) =>
            {
                await Until(() => OnNow(sections).Count == 3 && Cards(OnNow(sections)[0]).Count >= 4 && Texts(OnNow(sections)[2]).Contains("Couldn\u2019t load what\u2019s on."), "the first visit's rows");
                await Task.Delay(1500); await Settle(root);
                var order = sections.Children.Select(child => child is SectionRow section ? section.Section!.Id : Id((FrameworkElement)child)).ToList();
                Check(order.SequenceEqual(["continue", "live-favorites", "recent", "live-empty", "live-broken"]), "rows are not among the sections as placed: " + string.Join(",", order));
                var rows = OnNow(sections);
                Check(rows[1].ActualHeight == 0 && rows[1].Margin.Bottom == 0, $"a row without channels takes room ({rows[1].ActualHeight}).");
                Check(rows[2].ActualHeight > 0 && All<Button>(rows[2]).Any(button => button.Content as string == "Retry"), "a failed row does not say so with Retry.");
                var cards = Cards(rows[0]);
                Check(cards.All(card => Math.Abs(card.ActualWidth - 296) < 1), "a card is not 296 wide: " + cards[0].ActualWidth);
                Check(cards.Select(card => card.ActualHeight).Distinct().Count() == 1, "cards differ in height.");
                var texts = Texts(rows[0]);
                foreach (var expected in new[] { "Evening channels", "Movie Channel", "Up next", "Off air", "Nothing is on right now", "No listings", "Can\u2019t be played", "NEW" })
                    Check(texts.Any(text => text.Contains(expected, StringComparison.Ordinal)), $"the row does not say '{expected}': {string.Join("|", texts)}");
                var seeAll = All<Button>(rows[0]).Single(button => button.Content as string == "See all 14");
                Invoke(seeAll);
                Check(page.Opened is { } opened && opened.Browse == "view=on-now&show=favorites" && opened.Profile == "p-native", "See all did not open Live on the row's channels.");
                Invoke(All<Button>(rows[0]).Single(button => AutomationProperties.GetName(button) == "Watch 101 Movie Channel"));
                await Until(() => player.Requests.Count == 1, "the tune");
                Check(player.Requests[0].ChannelId == "ch-1" && player.Requests[0].ProfileId == "p-native", "the picture did not tune its channel.");
                Invoke(All<Button>(rows[0]).Single(button => AutomationProperties.GetName(button) == "Add 101 Movie Channel to favorites"));
                await Until(() => wire.Favorites.Count == 1, "the favorite write");
                Check(wire.Favorites[0] == "PUT /api/v2/tv/favorites/ch-1", "the star wrote " + wire.Favorites[0]);
                await Task.Delay(800); await Settle(root);
                await MediaParityNativeFixture.CaptureAsync(root, "home-on-now-1440.png");
                await StarsAtFullStrengthAsync(root, Cards(rows[0]).Take(4).ToList());
                // The next card and the arrow: the rail scrolls, the page does not move.
                var scroller = All<ScrollViewer>(rows[0]).First();
                scroller.ChangeView(scroller.ScrollableWidth, null, null, true);
                await Task.Delay(700); await Settle(root);
                await MediaParityNativeFixture.CaptureAsync(root, "home-on-now-end-1440.png");
            });

            // The next visit: the place of the row that had cards is there before anything about it is known.
            var gated = new Wire(art, logo) { RowsGate = new(TaskCreationOptions.RunContinuationsAsynchronously), OnNowGate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
            await VisitAsync(window, field, original, local, player, page, art, logo, 1440, 1500, gated, async (root, home, sections, wire) =>
            {
                await Until(() => sections.Children.OfType<SectionRow>().Count() == 2 && sections.Children.OfType<SectionRow>().All(row => row.Section!.LoadCompleted) && OnNow(sections).Count == 1, "the held place");
                await Settle(root);
                var content = (StackPanel)home.FindName("ContentPanel");
                var held = OnNow(sections)[0];
                var after = sections.Children.OfType<SectionRow>().Last();
                var bounds = (Top(held, content), held.ActualHeight, Top(after, content));
                Check(held.ActualHeight > 270, "the held place has no room: " + held.ActualHeight);
                await MediaParityNativeFixture.CaptureAsync(root, "home-on-now-held-1440.png");
                void Same(string when)
                {
                    var now = (Top(held, content), held.ActualHeight, Top(after, content));
                    Check(Math.Abs(now.Item1 - bounds.Item1) <= 1 && Math.Abs(now.Item2 - bounds.Item2) <= 1 && Math.Abs(now.Item3 - bounds.Item3) <= 1,
                        $"{when}: the held row moved from {bounds} to {now}.");
                }
                wire.RowsGate!.SetResult();
                await Until(() => Texts(held).Contains("Evening channels"), "the row's title");
                await Settle(root);
                Same("when the row was described");
                await MediaParityNativeFixture.CaptureAsync(root, "home-on-now-loading.png");
                wire.OnNowGate!.SetResult();
                await Until(() => Cards(held).Count >= 4, "the held row's cards");
                await Task.Delay(1000); await Settle(root);
                Same("when its cards arrived");
                Program.Log($"Held row bounds: top {bounds.Item1:F1}, height {bounds.Item2:F1}, next row {bounds.Item3:F1}.");
            });

            await VisitAsync(window, field, original, local, player, page, art, logo, 560, 1200, new Wire(art, logo), async (root, home, sections, wire) =>
            {
                await Until(() => OnNow(sections).Count > 0 && Cards(OnNow(sections)[0]).Count >= 2, "the narrow rows");
                await Task.Delay(1500); await Settle(root);
                Check(Cards(OnNow(sections)[0]).All(card => Math.Abs(card.ActualWidth - 296) < 1), "a narrow card changed width.");
                await MediaParityNativeFixture.CaptureAsync(root, "home-on-now-560.png");
            });

            // Wrapped waits for the first row, including a Home with only On Now.
            var onlyLive = new Wire(art, logo) { OnlyOnNow = true, OnNowGate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
            await VisitAsync(window, field, original, local, player, page, art, logo, 1440, 900, onlyLive, async (root, home, sections, wire) =>
            {
                var ready = typeof(HomePage).GetProperty("HasFirstContent", BindingFlags.Instance | BindingFlags.NonPublic)!;
                await Until(() => sections.Children.Count == 1 && OnNow(sections).Count == 1, "Home with only On Now");
                Check(ready.GetValue(home) is false, "Wrapped treated a pending On Now row as ready.");
                wire.OnNowGate!.SetResult();
                await Until(() => Cards(OnNow(sections).Single()).Count > 0, "the only row's channels");
                Check(ready.GetValue(home) is true, "Wrapped did not recognize a populated On Now row.");
            });

            // A server without Live TV: Home as before.
            await VisitAsync(window, field, original, local, player, page, art, logo, 1440, 900, new Wire(art, logo) { Capabilities = null }, async (root, home, sections, wire) =>
            {
                await Until(() => sections.Children.OfType<SectionRow>().Count() == 2 && sections.Children.OfType<SectionRow>().All(row => row.Section!.LoadCompleted) && wire.CapabilityReads > 0, "Home without Live TV");
                await Task.Delay(500); await Settle(root);
                Check(sections.Children.Count == 2 && wire.RowReads == 0, $"a server without Live TV left {sections.Children.Count} rows and {wire.RowReads} row reads.");
            });
            Program.Log("PASS: HOME_ON_NOW rows among sections, held place, empty and failed rows, narrow and a server without Live TV.");
        }
        finally
        {
            window.Content = previous;
            window.AppWindow.Resize(previousSize);
        }
    }

    private static async Task VisitAsync(Window window, FieldInfo field, IServiceProvider original, SettingsService local, FakePlayer player, FakePage live,
        byte[] art, byte[] logo, int width, int height, Wire wire, Func<Grid, HomePage, StackPanel, Wire, Task> body)
    {
        using var http = new HttpClient(wire);
        using var images = new ImageService(Path.Combine(Program.ResultDirectory, "home-on-now-images-" + Guid.NewGuid().ToString("N")[..8]));
        var client = new SiloApiClient(http); client.SetBaseUrl(Host);
        using var auth = new AuthService(client, new AuthApi(client)); auth.SelectProfile("p-native");
        var events = new EventChannelClient(client, auth);
        var vm = new HomeViewModel(new HomeApi(client), auth);
        var settings = new SettingsApi(client);
        field.SetValue(null, new Services(original, new()
        {
            [typeof(HomeViewModel)] = vm, [typeof(AuthService)] = auth, [typeof(EventChannelClient)] = events, [typeof(SettingsService)] = local,
            [typeof(SiloApiClient)] = client, [typeof(HttpClient)] = http, [typeof(ImageService)] = images, [typeof(SettingsApi)] = settings,
            [typeof(HomeOnNowStore)] = new HomeOnNowStore(new HomeOnNowApi(client)), [typeof(ILiveChannelPlayer)] = player, [typeof(ILivePage)] = live,
        }));
        var page = new HomePage();
        var root = new Grid { Background = (Brush)Application.Current.Resources["AppBackgroundBrush"] };
        window.Content = root;
        try
        {
            await ResizeAsync(window, root, width, height);
            root.Children.Add(page);
            await body(root, page, (StackPanel)page.FindName("SectionsPanel"), wire);
        }
        finally
        {
            page.GetType().GetMethod("Deactivate", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, null);
            vm.SetActive(false);
            CommunityToolkit.Mvvm.Messaging.WeakReferenceMessenger.Default.UnregisterAll(vm);
            window.Content = new Grid();
            await Task.Delay(200);
            field.SetValue(null, original);
            events.Dispose();
        }
    }

    // ----- Customize Home ------------------------------------------------------------------------------------------------

    internal static async Task RunEditorAsync(StackPanel parent, Window window)
    {
        var field = typeof(SiloPlayer.App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
        var original = (IServiceProvider)field.GetValue(null)!;
        var previousSize = window.AppWindow.Size;
        var art = await PngAsync(320, 180, false);
        var wire = new Wire(art, art);
        using var http = new HttpClient(wire);
        var client = new SiloApiClient(http); client.SetBaseUrl(Host);
        using var auth = new AuthService(client, new AuthApi(client)); auth.SelectProfile("p-native");
        var settingsApi = new SettingsApi(client);
        var overrides = new Dictionary<Type, object>
        {
            [typeof(SiloApiClient)] = client, [typeof(AuthService)] = auth, [typeof(AuthApi)] = new AuthApi(client), [typeof(HttpClient)] = http,
            [typeof(SettingsApi)] = settingsApi, [typeof(NavigationService)] = new NavigationService { Frame = new Frame() },
            [typeof(UICustomizationService)] = new UICustomizationService(settingsApi), [typeof(HomeOnNowStore)] = new HomeOnNowStore(new HomeOnNowApi(client)),
            [typeof(HomeApi)] = new HomeApi(client),
        };
        field.SetValue(null, new Services(original, overrides));
        var local = new SettingsService(Path.Combine(Program.ResultDirectory, "home-on-now-editor-settings"));
        var theme = new ThemeService(local, settingsApi);
        var catalog = new CatalogApi(client);
        overrides[typeof(CatalogApi)] = catalog;
        overrides[typeof(SettingsViewModel)] = new SettingsViewModel(settingsApi, catalog, new AuthApi(client),
            new HistoryImportApi(client), new WatchProvidersApi(client), auth, theme, local, new AccessibilityService(local, theme));
        Border? surface = null;
        try
        {
            window.AppWindow.ResizeClient(new(1440, 1400)); await Task.Delay(300);
            var page = new SettingsPage { Width = 900, Height = 1100 };
            var content = await page.CreateCustomizeHomeContentAsync();
            page.Content = content;
            surface = new Border { Child = page, Background = (Brush)Application.Current.Resources["AppBackgroundBrush"] };
            parent.Children.Add(surface);
            var vm = page.ViewModel;
            var list = (StackPanel)page.GetType().GetField("HomeSectionItemsContainer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;
            await Until(() => vm.CanEditHomeSections && list.Children.Count == 4 && page.IsLoaded, "the editor's rows");
            await Task.Delay(500); surface.UpdateLayout();
            Check(vm.HomeRowOrder.SequenceEqual(["s1", "on-now:live-server", "s2", "on-now:live-own"]), "the rows are not among the sections: " + string.Join(",", vm.HomeRowOrder));
            var server = (FrameworkElement)list.Children[1];
            var own = (FrameworkElement)list.Children[3];
            Check(Texts(server).Contains("Server") && Texts(server).Any(text => text.Contains("On Now \u00b7 12 channels")), "the server's row: " + string.Join("|", Texts(server)));
            Check(Texts(own).Contains("Yours") && Texts(own).Any(text => text.Contains("No longer available")), "the own row: " + string.Join("|", Texts(own)));
            Check(!All<Button>(server).Any(button => AutomationProperties.GetName(button) == "Edit Live on now"), "the server's row can be edited.");
            Check(All<Button>(own).Single(button => AutomationProperties.GetName(button) == "Edit News channels").IsEnabled, "the own row cannot be edited.");
            await MediaParityNativeFixture.CaptureAsync(surface, "home-on-now-editor.png");

            // Where no poster peek stands, each row draws its group's icon (official rowIcons.ts).
            var build = typeof(SettingsPage).GetMethod("BuildHomeSectionRow", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var groups = new StackPanel { Width = 900, Spacing = 8, Padding = new Thickness(12), Background = (Brush)Application.Current.Resources["AppBackgroundBrush"] };
            foreach (var (type, title) in new[] { ("continue_watching", "Continue watching"), ("recently_added", "Recently added"), ("trending_on_server", "Trending on this server"),
                ("recommended_for_you", "Recommended for you"), ("hidden_gems", "Hidden gems"), ("collection_posters", "Collections") })
                groups.Children.Add((Border)build.Invoke(page, [new SiloPlayer.Core.Models.Home.SettingsSectionEntry { Id = "icon-" + type, SectionType = type, Title = title, ItemLimit = 20 }])!);
            parent.Children.Add(groups);
            try
            {
                groups.UpdateLayout(); await Task.Delay(300);
                foreach (var row in groups.Children.OfType<Border>())
                    Check(((Grid)row.Child).Children.OfType<Grid>().Single(child => Grid.GetColumn(child) == 1).Children is [Viewbox { ActualWidth: > 21 }],
                        "a row without a peek draws no group icon.");
                await MediaParityNativeFixture.CaptureAsync(groups, "home-row-group-icons.png");
            }
            finally { parent.Children.Remove(groups); }

            // Moving a row writes only the On Now rows, over the version read.
            await vm.MoveHomeRowAsync("on-now:live-server", int.MaxValue);
            await Until(() => vm.CanEditHomeSections && wire.Writes.Count == 1, "the move");
            Check(vm.HomeRowOrder.SequenceEqual(["s1", "s2", "on-now:live-own", "on-now:live-server"]), "after the move: " + string.Join(",", vm.HomeRowOrder));
            Check(wire.Writes[0].IfMatch == "\"v1\"" && wire.Writes[0].Body.Contains("{\"id\":\"live-server\",\"own\":false,\"after\":\"s2\",\"hidden\":false}"), "the move wrote " + wire.Writes[0].Body);
            Check(wire.SectionWrites == 0, "moving an On Now row saved the sections.");
            await vm.RemoveHomeOnNowRowAsync("on-now:live-server");
            await Until(() => vm.CanEditHomeSections && wire.Writes.Count == 2, "the server row's removal");
            Check(wire.Writes[1].IfMatch == "\"v2\"" && wire.Writes[1].Body.Contains("\"id\":\"live-server\",\"own\":false,\"after\":\"s2\",\"hidden\":true"), "removing the server's row wrote " + wire.Writes[1].Body);

            // The gallery's On Now kind and its form.
            var add = (Task)typeof(SettingsPage).GetMethod("AddHomeSectionAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, null)!;
            ContentDialog? gallery = null;
            await Until(() => NativeDialogs.IsRealized(gallery = Popups(parent.XamlRoot).SelectMany(popup => All<ContentDialog>(popup)).FirstOrDefault()), "the gallery");
            await Task.Delay(500); gallery!.UpdateLayout();
            Check(Texts(gallery).Contains("On Now"), "the gallery does not offer On Now: " + string.Join("|", Texts(gallery)));
            await MediaParityNativeFixture.CaptureAsync(gallery, "home-on-now-gallery.png");
            Invoke(All<Button>(gallery).Single(button => AutomationProperties.GetName(button) == "On Now"));
            FrameworkElement? form = null;
            await Until(() => (form = Popups(parent.XamlRoot).FirstOrDefault(popup => All<Grid>(popup).Any(grid => grid.Name == "HomeRowForm"))) != null, "the form");
            await Task.Delay(700); form!.UpdateLayout();
            var save = All<Button>(form).Single(button => button.Content as string == "Add row");
            Check(save.IsEnabled && Texts(form).Any(text => text.StartsWith("This row shows what\u2019s playing", StringComparison.Ordinal)), "the favorites form cannot be saved or has no preview.");
            Check(!All<ToggleSwitch>(form).Any(), "an On Now row was offered as the hero.");
            var choices = All<RadioButton>(form).ToList();
            Check(choices.Select(choice => choice.Content as string).SequenceEqual(["Favorite channels", "A TV collection", "A group of channels"]), "the channel choices changed.");
            choices[1].IsChecked = true;
            var combo = All<ComboBox>(form).Single();
            await Until(() => combo.Items.Count == 2, "the TV collections");
            Check(!save.IsEnabled, "a collection row could be saved without a collection.");
            combo.SelectedIndex = 1;
            await Task.Delay(300);
            Check(save.IsEnabled, "picking a collection did not enable Add row.");
            await MediaParityNativeFixture.CaptureAsync(form, "home-on-now-form.png");
            var name = All<TextBox>(form).Single(box => box.PlaceholderText == "On Now");
            Check(name.Text.Length == 0, "The default name was entered as a literal title.");
            name.Text = "On Now";
            Invoke(save);
            await add.WaitAsync(TimeSpan.FromSeconds(10));
            await Until(() => vm.CanEditHomeSections && wire.Writes.Count == 3, "the added row");
            Check(wire.Writes[2].Body.Contains("\"own\":true,\"title\":\"On Now\",\"source\":\"collection\",\"collection_id\":\"c-sports\",\"item_limit\":20,\"after\":\"s2\",\"hidden\":false"), "adding wrote " + wire.Writes[2].Body);
            var added = vm.HomeOnNowRows.Single(row => row.Id!.StartsWith("added-", StringComparison.Ordinal));
            foreach (var title in new[] { added.Title, "" })
            {
                var editing = RecipeGalleryDialog.ShowOnNowEditorAsync(parent.XamlRoot, added with { Title = title });
                FrameworkElement? editor = null;
                await Until(() => (editor = Popups(parent.XamlRoot).FirstOrDefault(popup => All<Button>(popup).Any(button => button.Content as string == "Save"))) != null, "the edit form");
                await Until(() => All<TextBox>(editor!).Any(box => box.PlaceholderText == "On Now"), "the row name");
                var fieldBox = All<TextBox>(editor!).Single(box => box.PlaceholderText == "On Now");
                Check(fieldBox.Text == title, "The edit form replaced the saved name.");
                fieldBox.Text = "";
                Invoke(All<Button>(editor!).Single(button => button.Content as string == "Save"));
                Check((await editing)?.Title == "", "An empty title did not retain the localized default.");
            }

            // A held PUT finishes after Home has already reactivated on the previous revision.
            var store = (HomeOnNowStore)overrides[typeof(HomeOnNowStore)];
            var home = new HomeOnNowHomeRows(store, () => local.Load(), _ => { }, () => true);
            wire.PutGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = vm.ChangeHomeOnNowRowAsync(added.EditorId, row => row with { Title = "" });
            await home.ActivateAsync();
            var reads = wire.RowReads;
            Task? refresh = null;
            void Written() => refresh = home.ActivateAsync();
            store.RowsWritten += Written;
            wire.PutGate.SetResult();
            Check(await pending, "The held replacement failed.");
            store.RowsWritten -= Written;
            Check(refresh != null, "The reopened Home missed the completed write.");
            await refresh!;
            Check(wire.RowReads >= reads + 2, "The save did not refresh both the editor and Home.");

            wire.RejectPut = true;
            Check(!await vm.RemoveHomeOnNowRowAsync(added.EditorId), "A rejected replacement was accepted.");
            Check(vm.CanEditHomeSections && vm.HomeOnNowRows.Any(row => row.EditorId == added.EditorId), "The refused edit was not restored.");
            await Until(() => vm.ErrorMessage is { Length: > 0 } error && Texts(content).Contains(error), "the standalone save error");
            wire.RejectPut = false;
            wire.NullEditingRead = true;
            await vm.ChangeHomeOnNowRowAsync(added.EditorId, row => row with { ItemLimit = 9 });
            Check(!vm.IsSavingHomeSections && !vm.CanEditHomeSections && vm.HomeSectionsEditStateMessage != null, "Interrupted reconciliation did not offer reload.");
            wire.NullEditingRead = false;
            await vm.LoadHomeSectionsCommand.ExecuteAsync(null);
            Check(vm.CanEditHomeSections, "A valid baseline did not re-enable editing.");

            wire.SectionGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            wire.PutGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var move = vm.MoveHomeRowAsync("s2", 0);
            var navigation = vm.WaitForHomeRowsWritesAsync();
            wire.PutGate.SetResult();
            await Until(() => wire.SectionWrites > 0, "the section half of a mixed move");
            Check(!navigation.IsCompleted && !vm.CanEditHomeSections, "The editor released a pending mixed move.");
            wire.SectionGate.SetResult();
            await Task.WhenAll(move, navigation);
            await Until(() => vm.ErrorMessage is { } error && error.Contains("moved") && Texts(content).Contains(error), "the partial move warning");
            await vm.ResetHomeSectionsCommand.ExecuteAsync(null);
            await Until(() => vm.ErrorMessage is { } error && error.Contains("reset") && Texts(content).Contains(error), "the partial reset warning");
            // A library stays editable while saving. The second move must queue behind the first PUT.
            vm.SelectedScope = "library:1";
            await vm.LoadHomeSectionsCommand.ExecuteAsync(null);
            Check(vm.HomeRowsLoadedForCurrentScope && !vm.HomeOnNowOffered, "The library editor did not load.");
            wire.SectionGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var writesBefore = wire.SectionWrites;
            var first = vm.MoveHomeRowAsync("s2", 0);
            await Until(() => wire.SectionWrites > writesBefore, "the first library move");
            var second = vm.MoveHomeRowAsync("s1", 0);
            var drained = vm.WaitForHomeRowsWritesAsync();
            Check(vm.HomeRowOrder.SequenceEqual(["s1", "s2"]) && !drained.IsCompleted, "The queued library move was dropped or released early.");
            wire.SectionGate.SetResult();
            await drained.WaitAsync(TimeSpan.FromSeconds(10));
            Check(first.IsCompletedSuccessfully && second.IsCompletedSuccessfully, "Navigation did not wait for both moves.");
            Check(wire.LibraryTopRows.SequenceEqual(["s2", "s1"]), "The library moves did not save in order.");

            wire.HiddenNullType = true;
            await vm.LoadHomeSectionsCommand.ExecuteAsync(null);
            Check(vm.CanEditHomeSections && vm.HomeRowOrder.SequenceEqual(["old", "s2"]), "A hidden null-type row interrupted the editor load.");
            await Until(() => All<ToggleSwitch>(list).Any(toggle => toggle.IsEnabled && AutomationProperties.GetName(toggle) == "Show Recently Added on this page"),
                "the editable row following a hidden null-type row");
            Program.Log("PASS: HOME_ON_NOW_EDITOR server and own rows, move, removal, gallery kind and form.");
        }
        finally
        {
            if (surface != null) parent.Children.Remove(surface);
            window.AppWindow.Resize(previousSize);
            // The page's Unloaded handlers still read its services.
            await Task.Delay(400);
            field.SetValue(null, original);
        }
    }

    // ----- Helpers -------------------------------------------------------------------------------------------------------

    // Every card's white star is drawn white, whatever its channel is showing.
    private static async Task StarsAtFullStrengthAsync(FrameworkElement root, List<FrameworkElement> cards)
    {
        var bitmap = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
        await bitmap.RenderAsync(root);
        var pixels = (await bitmap.GetPixelsAsync()).ToArray();
        var scale = bitmap.PixelWidth / root.ActualWidth;
        var strength = cards.Select(card =>
        {
            var centre = card.TransformToVisual(root).TransformPoint(new(card.ActualWidth - 26, 26));
            var brightest = 0;
            for (var y = (int)((centre.Y - 9) * scale); y < (int)((centre.Y + 9) * scale); y++)
                for (var x = (int)((centre.X - 9) * scale); x < (int)((centre.X + 9) * scale); x++)
                {
                    var at = (y * bitmap.PixelWidth + x) * 4;
                    brightest = Math.Max(brightest, Math.Min(pixels[at], Math.Min(pixels[at + 1], pixels[at + 2])));
                }
            return brightest;
        }).ToList();
        Program.Log("TRACE star strength " + string.Join(",", strength));
        Check(strength.All(value => value > 230), "a card's star is drawn faded: " + string.Join(",", strength));
    }

    private static List<FrameworkElement> OnNow(StackPanel sections)
        => sections.Children.OfType<FrameworkElement>().Where(child => child.GetType().Name == "HomeOnNowRow").ToList();
    private static string Id(FrameworkElement row)
        => ((HomeOnNowFeed)row.GetType().GetProperty("Feed", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(row)!).Id;
    private static List<FrameworkElement> Cards(FrameworkElement row)
        => All<FrameworkElement>(row).Where(element => element.GetType().Name == "HomeOnNowCard").OrderBy(card => card.TransformToVisual(row).TransformPoint(default).X).ToList();

    private static List<string> Texts(DependencyObject root)
    {
        var texts = new List<string>();
        foreach (var element in All<FrameworkElement>(root))
        {
            if (element is TextBlock { Visibility: Visibility.Visible } block)
                texts.Add(block.Inlines.Count > 1 ? string.Concat(block.Inlines.OfType<Microsoft.UI.Xaml.Documents.Run>().Select(run => run.Text)) : block.Text);
            if (element is RichTextBlock rich)
                foreach (var paragraph in rich.Blocks.OfType<Microsoft.UI.Xaml.Documents.Paragraph>())
                    foreach (var inline in paragraph.Inlines)
                        texts.Add(inline is Microsoft.UI.Xaml.Documents.Run run ? run.Text
                            : inline is Microsoft.UI.Xaml.Documents.InlineUIContainer { Child: Border { Child: TextBlock badge } } ? badge.Text : "");
        }
        return texts;
    }

    private static void Invoke(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();
    private static double Top(FrameworkElement element, UIElement relative) => element.TransformToVisual(relative).TransformPoint(default).Y;
    private static IEnumerable<FrameworkElement> Popups(XamlRoot root) => VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Select(popup => popup.Child).OfType<FrameworkElement>();
    private static IEnumerable<T> All<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match) yield return match;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            foreach (var item in All<T>(VisualTreeHelper.GetChild(root, index))) yield return item;
    }

    private static async Task ResizeAsync(Window window, FrameworkElement root, int width, int height)
    {
        await Until(() => root.XamlRoot != null, "the window's XamlRoot");
        var scale = root.XamlRoot.RasterizationScale;
        window.AppWindow.ResizeClient(new((int)Math.Round(width * scale), (int)Math.Round(height * scale)));
        await Until(() => Math.Abs(root.ActualWidth - width) <= 1, $"a {width} wide client area at scale {scale}");
        await Settle(root);
    }

    private static async Task Settle(FrameworkElement root) { root.UpdateLayout(); await Task.Delay(300); root.UpdateLayout(); }
    private static async Task Until(Func<bool> ready, string what)
    {
        for (var attempt = 0; attempt < 240; attempt++) { if (ready()) return; await Task.Delay(25); }
        throw new InvalidOperationException("Timed out waiting for " + what);
    }
    private static void Check(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); }

    private static async Task<byte[]> PngAsync(int width, int height, bool logo)
    {
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var index = (y * width + x) * 4;
                if (logo)
                {
                    // A dark red mark on transparent ground.
                    var inside = Math.Abs(x - width / 2) + Math.Abs(y - height / 2) < width / 2;
                    if (!inside) continue;
                    pixels[index] = 30; pixels[index + 1] = 20; pixels[index + 2] = 170; pixels[index + 3] = 255;
                }
                else
                {
                    pixels[index] = (byte)(160 - 100 * y / height); pixels[index + 1] = (byte)(60 + 90 * x / width); pixels[index + 2] = (byte)(40 + 120 * y / height); pixels[index + 3] = 255;
                }
            }
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, (uint)width, (uint)height, 96, 96, pixels);
        await encoder.FlushAsync();
        stream.Seek(0);
        var bytes = new byte[stream.Size];
        await stream.ReadAsync(bytes.AsBuffer(), (uint)bytes.Length, InputStreamOptions.None);
        return bytes;
    }

    private sealed class Services(IServiceProvider fallback, Dictionary<Type, object> overrides) : IServiceProvider
    { public object? GetService(Type type) => overrides.TryGetValue(type, out var value) ? value : fallback.GetService(type); }

    private sealed class FakePlayer : ILiveChannelPlayer
    {
        internal readonly List<LiveChannelRequest> Requests = [];
        public Task OpenAsync(LiveChannelRequest request, CancellationToken cancellationToken = default) { Requests.Add(request); return Task.CompletedTask; }
    }

    private sealed class FakePage : ILivePage
    {
        internal (string? Browse, string? Profile)? Opened;
        public void Open(string? browse, string? profileId) => Opened = (browse, profileId);
        public ILiveDock CreateDock(string channelId, string? browse) => throw new NotSupportedException();
    }

    private sealed class Wire(byte[] art, byte[] logo) : HttpMessageHandler
    {
        internal string? Capabilities = """{"state":"available","allowed":true,"home_rows":true,"supported_modes":["scheduled"],"revision":"1"}""";
        internal TaskCompletionSource? RowsGate, OnNowGate;
        internal TaskCompletionSource? PutGate, SectionGate;
        internal bool RejectPut, NullEditingRead, HiddenNullType, OnlyOnNow;
        internal int CapabilityReads, RowReads, SectionWrites;
        internal readonly List<string> LibraryTopRows = [];
        internal readonly List<string> Favorites = [];
        internal readonly List<(string? IfMatch, string Body)> Writes = [];
        private int _version = 1;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (uri.Host != "on-now-native.invalid") throw new InvalidOperationException("The On Now fixture attempted external network.");
            var path = uri.AbsolutePath;
            if (path.StartsWith("/art/", StringComparison.Ordinal)) return Image(art);
            if (path.StartsWith("/api/v2/tv/channel-logos/", StringComparison.Ordinal)) return Image(logo);
            if (path == "/api/v2/tv/capabilities")
            {
                CapabilityReads++;
                return Capabilities == null ? new(HttpStatusCode.NotFound) : Json(Capabilities);
            }
            if (path == "/api/v2/tv/home-rows")
            {
                if (request.Method == HttpMethod.Delete) return new(HttpStatusCode.Forbidden);
                if (request.Method == HttpMethod.Put)
                {
                    if (PutGate != null) await PutGate.Task.WaitAsync(ct);
                    if (RejectPut) return new(HttpStatusCode.PreconditionFailed);
                    Writes.Add((request.Headers.TryGetValues("If-Match", out var match) ? match.First() : null, await request.Content!.ReadAsStringAsync(ct)));
                    _version++;
                    return new(HttpStatusCode.NoContent);
                }
                RowReads++;
                if (RowsGate is { } gate) await gate.Task.WaitAsync(ct);
                var editing = uri.Query.Contains("editing=true", StringComparison.Ordinal);
                if (editing && NullEditingRead) return Json("null");
                var answer = Json(editing ? EditorRows() : OnlyOnNow
                    ? """{"items":[{"id":"live-favorites","title":"Evening channels","source":"favorites","item_limit":12,"own":false,"hidden":false,"available":true}]}""" : """
                    {"items":[
                    {"id":"live-favorites","title":"Evening channels","source":"favorites","item_limit":12,"after":"continue","own":false,"hidden":false,"available":true},
                    {"id":"live-empty","title":"Empty collection","source":"collection","collection_id":"c-empty","item_limit":12,"after":"recent","own":true,"hidden":false,"available":true},
                    {"id":"live-broken","title":"Broken group","source":"group","group":"Broken","item_limit":12,"after":"recent","own":true,"hidden":false,"available":true}]}
                    """);
                answer.Headers.TryAddWithoutValidation("ETag", $"\"v{_version}\"");
                return answer;
            }
            if (path == "/api/v2/tv/on-now")
            {
                if (OnNowGate is { } gate) await gate.Task.WaitAsync(ct);
                if (uri.Query.Contains("group=Broken", StringComparison.Ordinal)) return new(HttpStatusCode.BadRequest);
                if (uri.Query.Contains("collection_id=c-empty", StringComparison.Ordinal)) return Json("""{"items":[],"lineup_revision":"1"}""");
                return Json(OnNow());
            }
            if (path.StartsWith("/api/v2/tv/favorites/", StringComparison.Ordinal))
            {
                Favorites.Add(request.Method.Method + " " + path);
                return new(HttpStatusCode.NoContent);
            }
            if (path == "/api/v2/tv/collections")
                return Json("""{"lineup_revision":"1","uncollected_count":0,"items":[{"id":"c-news","name":"News","channel_ids":[],"channel_count":4,"hidden":false},{"id":"c-sports","name":"Sports","channel_ids":[],"channel_count":6,"hidden":false}]}""");
            if (path == "/api/v2/tv/groups") return Json("""{"lineup_revision":"1","items":[{"name":"Kids","channel_count":3}]}""");
            if (path == "/api/v2/settings/values/effective") return Json("""{"items":[],"revision":39}""");
            if (path == "/api/v2/home/layout")
                return Json(OnlyOnNow ? """{"sections":[]}""" : """
                    {"sections":[
                    {"id":"continue","title":"Continue Watching","section_type":"continue_watching","item_limit":20},
                    {"id":"recent","title":"Recently Added Movies","section_type":"recently_added","item_limit":20}]}
                    """);
            if (path.StartsWith("/api/v2/home/sections/", StringComparison.Ordinal))
            {
                var id = path.Contains("continue", StringComparison.Ordinal) ? "continue" : "recent";
                var title = id == "continue" ? "Continue Watching" : "Recently Added Movies";
                var type = id == "continue" ? "continue_watching" : "recently_added";
                var items = string.Join(",", Enumerable.Range(1, 8).Select(n => $$"""{"content_id":"{{id}}-{{n}}","type":"movie","title":"A film {{n}}","year":2026}"""));
                return Json($$"""{"id":"{{id}}","title":"{{title}}","section_type":"{{type}}","items":[{{items}}]}""");
            }
            if (path == "/api/v2/profile/sections/settings" && HiddenNullType)
                return Json("""
                    {"items":[
                    {"id":"old","section_type":null,"title":"Old row","hidden":true,"position":0},
                    {"id":"s2","section_type":"recently_added","title":"Recently Added","item_limit":20,"position":1}]}
                    """);
            if (path == "/api/v2/profile/sections/settings")
                return Json("""
                    {"items":[
                    {"id":"s1","section_type":"continue_watching","title":"Continue Watching","item_limit":20,"position":0},
                    {"id":"s2","section_type":"recently_added","title":"Recently Added","item_limit":20,"position":1}]}
                    """);
            if (path == "/api/v2/profile/sections")
            {
                if (request.Method == HttpMethod.Put && SectionGate != null)
                {
                    SectionWrites++;
                    await SectionGate.Task.WaitAsync(ct);
                    if (uri.Query.Contains("scope=library", StringComparison.Ordinal) && uri.Query.Contains("library_id=1", StringComparison.Ordinal))
                    {
                        using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                        var top = body.RootElement.GetProperty("overrides").EnumerateArray().Single(row => row.GetProperty("position").GetInt32() == 0);
                        LibraryTopRows.Add(top.GetProperty("section_id").GetString()!);
                        return new(HttpStatusCode.NoContent);
                    }
                    return new(HttpStatusCode.Forbidden);
                }
                if (request.Method != HttpMethod.Get) { SectionWrites++; return new(HttpStatusCode.NoContent); }
                return Json("""{"items":[]}""");
            }
            if (path == "/api/v2/sections/recipes")
                return Json("""{"categories":[{"category":"library_staples","recipes":[{"type":"recently_added","category":"library_staples","presets":[{"key":"recently_added","display_name":"Recently Added","description_short":"What arrived lately.","default_params":{}}]}]}]}""");
            return new(HttpStatusCode.NotFound);
        }

        // The editor's list follows what was written, as the server's does.
        private string EditorRows()
        {
            const string server = """{"id":"live-server","title":"Live on now","source":"favorites","item_limit":12,"after":"s1","own":false,"hidden":false,"available":true}""";
            const string own = """{"id":"live-own","title":"News channels","source":"group","group":"News","item_limit":20,"after":"s2","own":true,"hidden":false,"available":false}""";
            if (Writes.Count == 0) return $$"""{"items":[{{server}},{{own}}]}""";
            using var written = JsonDocument.Parse(Writes[^1].Body);
            var rows = written.RootElement.GetProperty("items").EnumerateArray().Select((row, index) =>
            {
                var id = row.TryGetProperty("id", out var known) ? known.GetString()! : "added-" + index;
                var source = id == "live-server" ? server : own;
                var node = System.Text.Json.Nodes.JsonNode.Parse(source)!.AsObject();
                foreach (var property in row.EnumerateObject()) node[property.Name] = System.Text.Json.Nodes.JsonNode.Parse(property.Value.GetRawText());
                node["id"] = id;
                if (id.StartsWith("added-", StringComparison.Ordinal)) node["available"] = true;
                return node.ToJsonString();
            });
            return $$"""{"items":[{{string.Join(",", rows)}}]}""";
        }

        private static string OnNow()
        {
            var now = DateTimeOffset.UtcNow;
            string At(int minutes) => now.AddMinutes(minutes).ToString("O");
            string Program(string id, string title, int start, int end, string more = "")
                => $$"""{"id":"{{id}}","channel_id":"x","start_at":"{{At(start)}}","end_at":"{{At(end)}}","title":"{{title}}","categories":[],"is_live":false,"is_new":false{{more}}}""";
            string Channel(string id, string number, string name, string more = "")
                => $$"""{"id":"{{id}}","number":"{{number}}","name":"{{name}}","mode":"scheduled","tags":[],"favorite":false,"listed":true{{more}}}""";
            return $$"""
                {"server_time":"{{At(0)}}","lineup_revision":"1","position":{"offset":0,"total":14},"items":[
                {"channel":{{Channel("ch-1", "101", "Movie Channel", ",\"color\":\"blue\"")}},
                 "now":{"program":{{Program("p1", "The Glass Horizon", -30, 45)}},"summary":{"media_item_id":"m1","type":"movie","title":"The Glass Horizon","year":2024,"genres":["Drama","Adventure"],"content_rating":"PG","backdrop_url":"{{Host}}/art/one.png"} },
                 "next":{"program":{{Program("p2", "The Long Voyage", 45, 105)}} } },
                {"channel":{{Channel("ch-2", "102", "ZZ | Series One | HD", $",\"logo_url\":\"/api/v2/tv/channel-logos/ch-2/abc?sig=1\"")}},
                 "now":{"program":{{Program("p3", "Landfall", -10, 20, ",\"season_number\":2,\"episode_number\":5,\"subtitle\":\"Low Tide\"").Replace("\"is_new\":false", "\"is_new\":true")}} } },
                {"channel":{{Channel("ch-3", "103", "Local Sports", ",\"color\":\"green\",\"favorite\":false")}},
                 "now":{"program":{{Program("p4", "Feed", -5, 55, ",\"listing\":\"none\"")}} } },
                {"channel":{{Channel("ch-4", "104", "Night Owl")}},"reason":"no_program"},
                {"channel":{{Channel("ch-5", "105", "Old Source", ",\"color\":\"purple\",\"unplayable\":\"unsupported\"")}},
                 "now":{"program":{{Program("p5", "A Very Long Program Title That Needs Both Of Its Lines To Be Read", -20, 10)}} } },
                {"channel":{{Channel("ch-6", "106", "Nature Hour")}},
                 "now":{"program":{{Program("p6", "Rivers", -20, 40)}} } }]}
                """;
        }

        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        private static HttpResponseMessage Image(byte[] bytes) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) { Headers = { ContentType = new("image/png") } } };
    }
}
