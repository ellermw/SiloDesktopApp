using System.Net;
using System.Reflection;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer;
using SiloPlayer.Controls;
using SiloPlayer.Services;
using SiloPlayer.Views;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.Settings;
using SiloPlayer.Core.Services;
using Windows.Graphics.Imaging;
using Windows.Storage;

// Pins shared with the web (nav.shortcuts) in the real shell, on a server that changes shortcuts one at a time: the
// one import of desktop-only pins, unpinning from the sidebar, a refused write, a change made elsewhere, the section
// row's pin button and a second profile. No real pointer is used.
internal static class SidebarShortcutPinsNativeFixture
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;
    private const string LegacyPins =
        """{"1":[{"type":"section","id":"recent","label":"Recently added"},{"type":"collection","id":"films","label":"Criterion films"}]}""";
    private static readonly object Gate = new();
    private static readonly Dictionary<string, JsonElement> LegacyMaps = [];
    private static bool FailValues;
    private static TaskCompletionSource? HeldCollection;
    private static int CollectionReads;
    private static readonly List<string> Failures = [], Writes = [];
    private static readonly Dictionary<string, List<PrimaryMenuItem>> Shortcuts = new()
    {
        ["first"] = [new() { Type = "library", LibraryId = 1, Label = "Movies" }],
        ["second"] = [SidebarShortcutPins.Shortcut(2, "section", "next", "Next up")],
    };
    private static TaskCompletionSource<HttpStatusCode>? HeldWrite;
    private static int LegacyReads, ShortcutReads;

    internal static async Task RunAsync(MainWindow window, IServiceProvider provider)
    {
        var root = (FrameworkElement)window.Content;
        var nav = (NavigationView)root.FindName("NavView");
        var auth = provider.GetRequiredService<AuthService>();
        var local = provider.GetRequiredService<SettingsService>();
        typeof(MainWindow).GetField("_playerPrewarmed", Instance)!.SetValue(window, true);
        var scale = root.XamlRoot!.RasterizationScale;
        window.AppWindow.ResizeClient(new((int)Math.Round(1440 * scale), (int)Math.Round(900 * scale)));
        window.ShowMainNavigation();
        await Until(() => Libraries(nav).Length == 2 && Libraries(nav)[0].MenuItems.Count == 2, "imported pins under Movies");
        var movies = Libraries(nav)[0];
        var series = Libraries(nav)[1];
        await Until(() => local.Load().SidebarPinImports.Values.SingleOrDefault(), "finished import mark");
        Check(Labels(movies).SequenceEqual(["Recently added", "Criterion films"]) && series.MenuItems.Count == 0,
            "desktop-only pins are imported once into the shared list and listed under their library in order");
        Check(WriteCount() == 2 && Writes.All(body => body.Contains("\"present\":true")) && LegacyReads == 3 &&
            LegacyMaps.ContainsKey("first") &&
            local.Load().SidebarPinImports.Keys.Single() == "https://profile-menu.fixture.invalid|first",
            "each imported pin is one item write, and the profile is marked so it is not imported again");

        movies.IsExpanded = true;
        series.IsExpanded = true;
        await Settle();
        var top = Top(movies, root);
        var films = Row(movies, "Criterion films");
        var recent = Row(movies, "Recently added");
        Unpin(recent).Focus(FocusState.Keyboard);
        await Settle();
        await CaptureAsync(Pane(nav), "sidebar-pins.png");

        // Unpin: gone at once, while the server has not answered.
        HeldWrite = NewHeld();
        Invoke(Unpin(films));
        await Until(() => movies.MenuItems.Count == 1 && WriteCount() == 3, "unpinned row removed before the answer");
        Check(LastWrite().Contains("\"collection_id\":\"films\"") && LastWrite().Contains("\"present\":false") &&
            ReferenceEquals(movies.MenuItems[0], recent),
            "unpinning removes that row at once, keeps the other row and writes the one item");
        Release(HttpStatusCode.OK);
        await Settle();
        Check(Labels(movies).SequenceEqual(["Recently added"]), "the accepted unpin stays");

        // A refused write is taken back.
        HeldWrite = NewHeld();
        Invoke(Unpin(recent));
        await Until(() => movies.MenuItems.Count == 0 && WriteCount() == 4, "second unpin shown before the answer");
        Release(HttpStatusCode.Conflict);
        await Until(() => movies.MenuItems.Count == 1, "refused unpin restored");
        Check(Labels(movies).SequenceEqual(["Recently added"]), "a refused unpin puts the row back");
        recent = Row(movies, "Recently added");

        // A change made on the web arrives over the event channel.
        movies.IsExpanded = true;
        await Settle();
        var reads = ShortcutReads;
        Change("first", items => items.AddRange([SidebarShortcutPins.Shortcut(1, "collection", "web", "From the web"),
            SidebarShortcutPins.Shortcut(2, "section", "new", "New episodes")]));
        Announce(window, "second");
        await Settle();
        Check(ShortcutReads == reads && movies.MenuItems.Count == 1, "another profile's change reads nothing");
        Announce(window, "first");
        await Until(() => movies.MenuItems.Count == 2 && series.MenuItems.Count == 1, "pins made on the web");
        await Settle();
        Check(ShortcutReads == reads + 1 && ReferenceEquals(movies.MenuItems[0], recent) && movies.IsExpanded &&
            ReferenceEquals(Libraries(nav)[0], movies) && ReferenceEquals(Libraries(nav)[1], series) &&
            Labels(movies).SequenceEqual(["Recently added", "From the web"]) && Labels(series).SequenceEqual(["New episodes"]),
            "one read adds the web's pins in place without replacing a row or closing a library");
        Check(Math.Abs(Top(movies, root) - top) < .5, "the library rows above the new pins do not move");

        await CheckSectionRowAsync(window, movies, recent);
        await CheckCollectionsAsync(window, movies, (Frame)root.FindName("ContentFrame"));

        // Desktop-only pins are not brought back after the web removed every pin.
        Change("first", items => items.RemoveAll(item => item.Type != "library"));
        Announce(window, "first");
        await Until(() => movies.MenuItems.Count == 0 && series.MenuItems.Count == 0, "every pin removed on the web");
        var writes = WriteCount();
        await window.RefreshSidebarPinsAsync();
        await Settle();
        Check(LegacyReads == 3 && WriteCount() == writes && movies.MenuItems.Count == 0,
            "removed pins are not imported again");

        // Narrow window: the same rows in the open pane.
        Change("first", items => items.AddRange([SidebarShortcutPins.Shortcut(1, "section", "recent", "Recently added"),
            SidebarShortcutPins.Shortcut(1, "collection", "long", "A collection with a name far too long for the sidebar"),
            SidebarShortcutPins.Shortcut(2, "section", "new", "New episodes")]));
        Announce(window, "first");
        await Until(() => movies.MenuItems.Count == 2 && series.MenuItems.Count == 1, "pins restored for the narrow capture");
        window.AppWindow.ResizeClient(new((int)Math.Round(800 * scale), (int)Math.Round(900 * scale)));
        await Until(() => Math.Abs(root.ActualWidth - 800) < 2, "narrow window");
        await Settle();
        nav.IsPaneOpen = true;
        await Settle();
        movies.IsExpanded = true;
        series.IsExpanded = true;
        await Settle();
        Unpin(Row(movies, "A collection with a name far too long for the sidebar")).Focus(FocusState.Keyboard);
        await Settle();
        await CaptureAsync(Pane(nav), "sidebar-pins-narrow.png");

        var customization = provider.GetRequiredService<UICustomizationService>();
        customization.Invalidate();
        FailValues = true;
        var refused = false;
        try { await window.ToggleSidebarPinAsync(1, "section", "recent", "Recently added"); }
        catch (InvalidOperationException) { refused = true; }
        finally { FailValues = false; }
        Check(refused && WriteCount() == writes, "a failed settings load does not let a toggle guess which action to send");
        await customization.EnsureLoadedAsync();

        // Another profile has its own pins.
        auth.SelectProfile("second", profile: new() { Id = "second", Name = "Second" });
        window.ShowMainNavigation();
        await Until(() => Libraries(nav).Length == 2 && Libraries(nav)[1].MenuItems.Count == 1, "second profile's pins");
        await Settle();
        await Until(() => local.Load().SidebarPinImports.GetValueOrDefault("https://profile-menu.fixture.invalid|second"), "second profile marked");
        Check(Libraries(nav)[0].MenuItems.Count == 0 && Labels(Libraries(nav)[1]).SequenceEqual(["Next up"]) &&
            LegacyReads == 6 && LegacyMaps.ContainsKey("second") && WriteCount() == writes,
            "a second profile shows only its own shared pins and imports nothing over them");

        if (Failures.Count > 0) throw new InvalidOperationException("Sidebar shortcut pin failures: " + string.Join("; ", Failures));
    }

    private static async Task CheckCollectionsAsync(MainWindow window, NavigationViewItem movies, Frame frame)
    {
        frame.Navigate(typeof(LibraryPage), new Library { Id = 1, Name = "Movies", Type = "movies" });
        var page = (LibraryPage)frame.Content;
        var recommended = (Panel)page.FindName("RecommendedSectionsPanel");
        bool HasWebRow() => recommended.Children.OfType<SectionRow>().Any(row => row.Section?.Id == "pinned-collection-web");
        await Until(HasWebRow, "pinned collection on Recommended");
        var collections = (Button)page.FindName("CollectionsTab");
        var cards = (Panel)page.FindName("CollectionSectionsHost");
        Button? Pin() => Descendants(cards).OfType<Button>().FirstOrDefault(b => b.Content is FontIcon { Glyph: "\uE840" or "\uE841" });
        Invoke(collections);
        await Until(() => Pin()?.Content is FontIcon { Glyph: "\uE841" }, "collection card shows the shared pin");
        Invoke((Button)page.FindName("RecommendedTab"));
        await Settle();
        frame.Navigate(typeof(Page));
        Change("first", items => items.RemoveAll(item => item.CollectionId == "web"));
        Announce(window, "first");
        await Until(() => !window.IsSidebarPin(1, "collection", "web"), "unpin while library is cached");
        frame.GoBack();
        await Until(() => ReferenceEquals(frame.Content, page) && page.IsEnabled && !HasWebRow(), "retained Recommended row removed");
        Invoke(collections);
        await Until(() => Pin()?.Content is FontIcon { Glyph: "\uE840" }, "retained card follows off-page unpin");

        var writes = WriteCount();
        HeldWrite = NewHeld();
        Invoke(Pin()!);
        await Until(() => WriteCount() == writes + 1 && Labels(movies).Contains("From the web"), "card pin pending");
        Invoke(Unpin(Row(movies, "From the web")));
        await Until(() => !Labels(movies).Contains("From the web"), "sidebar unpin queued");
        Release(HttpStatusCode.OK);
        await Until(() => WriteCount() == writes + 2 && Pin()?.IsEnabled == true, "both collection writes answered");
        Check(Pin()?.Content is FontIcon { Glyph: "\uE840" } && LastWrite().Contains("\"present\":false"),
            "the earlier card completion cannot restore the queued unpin");
        Invoke((Button)page.FindName("RecommendedTab"));
        await Settle();
        Change("first", items => items.Add(SidebarShortcutPins.Shortcut(1, "collection", "web", "From the web")));
        Announce(window, "first");
        await Until(HasWebRow, "live Recommended collection added");
        Change("first", items => items.RemoveAll(item => item.CollectionId == "web"));
        Announce(window, "first");
        await Until(() => !HasWebRow(), "live Recommended collection removed");
        var reads = CollectionReads;
        HeldCollection = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Change("first", items => items.Add(SidebarShortcutPins.Shortcut(1, "collection", "web", "From the web")));
        Announce(window, "first");
        await Until(() => CollectionReads > reads, "held collection items read");
        Change("first", items => items.RemoveAll(item => item.CollectionId == "web"));
        Announce(window, "first");
        await Until(() => !window.IsSidebarPin(1, "collection", "web"), "web unpin before collection items arrive");
        HeldCollection.SetResult();
        HeldCollection = null;
        await Settle();
        Check(!HasWebRow(), "late collection items cannot restore a removed Recommended row");
        frame.GoBack();
    }

    private static async Task CheckSectionRowAsync(MainWindow window, NavigationViewItem movies, NavigationViewItem recent)
    {
        var row = new SectionRow
        {
            Width = 900, LibraryId = 1,
            Section = new() { Id = "recent", Title = "Recently added", SectionType = "recently_added", LoadCompleted = true },
        };
        var fixture = new Window { Content = row };
        fixture.AppWindow.Move(new(-20000, -20000));
        fixture.AppWindow.Show(false);
        try
        {
            var button = (Button)row.FindName("PinSectionBtn");
            var icon = (FontIcon)row.FindName("PinSectionIcon");
            await Until(() => row.IsLoaded && icon.Glyph == "\uE841", "section row shows its pin");
            Change("first", items => items.RemoveAll(item => item.SectionId == "recent"));
            Announce(window, "first");
            await Until(() => icon.Glyph == "\uE840", "section row follows an unpin made on the web");
            Check(!movies.MenuItems.Contains(recent), "the sidebar row left with it");
            HeldWrite = NewHeld();
            var writes = WriteCount();
            Invoke(button);
            await Until(() => icon.Glyph == "\uE841" && movies.MenuItems.Count == 2 && WriteCount() == writes + 1,
                "section pin shown before the answer");
            Check(LastWrite() == """{"item":{"type":"section","library_id":1,"section_id":"recent","label":"Recently added"},"present":true}""",
                "pinning a row writes that one section and shows it in the row and the sidebar at once");
            Release(HttpStatusCode.OK);
            await Until(() => button.IsEnabled, "section pin button enabled again");
            Check(icon.Glyph == "\uE841" && movies.MenuItems.Count == 2, "the accepted section pin stays");
        }
        finally { fixture.Close(); }
    }

    private static void Announce(MainWindow window, string profile) =>
        typeof(MainWindow).GetMethod("NotifyShortcutPinsFromRealtime", Instance)!.Invoke(window,
            ["user_settings", "user_settings.changed", JsonSerializer.SerializeToElement(new { key = "nav.shortcuts", profile_id = profile })]);

    private static void Change(string profile, Action<List<PrimaryMenuItem>> change)
    {
        lock (Gate) change(Shortcuts[profile]);
    }

    private static TaskCompletionSource<HttpStatusCode> NewHeld() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static void Release(HttpStatusCode status)
    {
        var held = HeldWrite!;
        HeldWrite = null;
        held.SetResult(status);
    }

    private static int WriteCount() { lock (Gate) return Writes.Count; }
    private static string LastWrite() { lock (Gate) return Writes[^1]; }
    private static NavigationViewItem[] Libraries(NavigationView nav) =>
        nav.MenuItems.OfType<NavigationViewItem>().Where(item => item.Tag is Library).ToArray();
    private static string Label(NavigationViewItem row) => ((Grid)row.Content).Children.OfType<TextBlock>().Single().Text;
    private static IEnumerable<string> Labels(NavigationViewItem library) => library.MenuItems.OfType<NavigationViewItem>().Select(Label);
    private static NavigationViewItem Row(NavigationViewItem library, string label) =>
        library.MenuItems.OfType<NavigationViewItem>().Single(row => Label(row) == label);
    private static Button Unpin(NavigationViewItem row) => ((Grid)row.Content).Children.OfType<Button>().Single();
    private static void Invoke(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
    private static double Top(FrameworkElement element, UIElement root) => element.TransformToVisual(root).TransformPoint(default).Y;

    private static FrameworkElement Pane(NavigationView nav) =>
        Descendants(nav).OfType<Grid>().FirstOrDefault(grid => grid.Name == "PaneContentGrid") ?? (FrameworkElement)nav;

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            yield return child;
            foreach (var next in Descendants(child)) yield return next;
        }
    }

    private static async Task CaptureAsync(FrameworkElement element, string name)
    {
        element.UpdateLayout();
        await Task.Delay(60);
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(element);
        Check(bitmap.PixelWidth > 0 && bitmap.PixelHeight > 0, name + " rendered");
        var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetFullPath(Program.ResultDirectory));
        var file = await folder.CreateFileAsync(name, CreationCollisionOption.ReplaceExisting);
        using var stream = await file.OpenAsync(FileAccessMode.ReadWrite);
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight,
            96, 96, (await bitmap.GetPixelsAsync()).ToArray());
        await encoder.FlushAsync();
    }

    private static void Check(bool value, string description)
    {
        Program.Log((value ? "PASS: " : "FAIL: ") + description);
        if (!value) Failures.Add(description);
    }

    private static Task Settle() => Task.Delay(300);

    private static async Task Until(Func<bool> ready, string state)
    {
        for (var attempt = 0; attempt < 240 && !ready(); attempt++) await Task.Delay(25);
        if (!ready()) throw new InvalidOperationException($"Sidebar shortcut pin fixture did not reach: {state}.");
    }

    private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json"),
    };

    private static object Document(string profile)
    {
        lock (Gate)
            return new
            {
                items = Shortcuts[profile].Select(item => new Dictionary<string, object?>
                {
                    ["type"] = item.Type, ["library_id"] = item.LibraryId, ["section_id"] = item.SectionId,
                    ["collection_id"] = item.CollectionId, ["label"] = item.Label,
                }.Where(member => member.Value != null).ToDictionary(member => member.Key, member => member.Value)).ToArray(),
            };
    }

    internal static async Task<HttpResponseMessage> RespondAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.AbsolutePath;
        var profile = request.Headers.TryGetValues("X-Profile-Id", out var values) ? values.First() : "first";
        if (path == "/api/v2/auth/me") return Json(new { id = "fixture", username = "Fixture", role = "user" });
        if (path == "/api/v2/user/libraries")
            return Json(new { items = new[] { new { id = "1", name = "Movies", type = "movies", enabled = true }, new { id = "2", name = "Series", type = "series", enabled = true } } });
        if (path == "/api/v2/library/1/collections")
            return Json(new { collections = new[] { new { id = "web", title = "From the web", item_count = 1 } } });
        if (path == "/api/v2/library/1/collections/web/items")
        {
            var held = HeldCollection;
            Interlocked.Increment(ref CollectionReads);
            if (held != null) await held.Task.WaitAsync(ct);
            return Json(new { items = new[] { new { content_id = "film", title = "Film", type = "movie" } }, page = new { has_more = false } });
        }
        if (path == "/api/v2/settings/values/effective" && request.RequestUri.Query.Contains("ui.disabled_library_ids"))
            return Json(new { items = new[] { new { key = "ui.disabled_library_ids", value = Array.Empty<int>() } } });
        if (path == "/api/v2/settings/contract/capabilities")
            return Json(new { api_version = 1, manifest_revision = 22, client_families = new[] { "desktop", "web" },
                supports_batched_effective = true, supports_idempotent_writes = true, supports_atomic_shortcuts = true });
        if (path == "/api/v2/settings/values/effective" && request.RequestUri.Query.Contains("nav.shortcuts"))
        {
            if (FailValues) return new(HttpStatusCode.InternalServerError);
            // The pin read after a change asks for this key alone.
            if (!request.RequestUri.Query.Contains("nav.primary_menu")) Interlocked.Increment(ref ShortcutReads);
            return Json(new { items = new[] { new { key = "nav.shortcuts", value = Document(profile), source = "profile" } } });
        }
        if (path == "/api/v2/settings/values/ui.sidebar_pins")
        {
            if (request.Method == HttpMethod.Put)
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                lock (Gate) LegacyMaps[profile] = body.RootElement.GetProperty("value").Clone();
            }
            else Interlocked.Increment(ref LegacyReads);
            lock (Gate) return Json(new { key = "ui.sidebar_pins", value = LegacyMaps.TryGetValue(profile, out var map)
                ? map : JsonSerializer.Deserialize<JsonElement>(LegacyPins) });
        }
        if (path == "/api/v2/settings/values/nav.shortcuts/item")
        {
            var body = await request.Content!.ReadAsStringAsync(ct);
            var held = HeldWrite;
            lock (Gate) Writes.Add(body);
            var status = held != null ? await held.Task : HttpStatusCode.OK;
            if (status != HttpStatusCode.OK) return new(status);
            using var document = JsonDocument.Parse(body);
            var item = JsonSerializer.Deserialize<PrimaryMenuItem>(document.RootElement.GetProperty("item").GetRawText())!;
            lock (Gate)
                Shortcuts[profile] = SidebarShortcutPins.With(Shortcuts[profile], item, document.RootElement.GetProperty("present").GetBoolean());
            return Json(new { key = "nav.shortcuts", value = Document(profile), scope = "profile", revision = 1 });
        }
        return Json(new { items = Array.Empty<object>(), settings = Array.Empty<object>(), sections = Array.Empty<object>(), devices = Array.Empty<object>(), providers = Array.Empty<object>() });
    }
}
