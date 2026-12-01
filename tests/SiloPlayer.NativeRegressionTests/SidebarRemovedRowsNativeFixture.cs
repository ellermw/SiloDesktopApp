using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using SiloPlayer;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Views;

// Switch Profile after sidebar rows were removed. WinUI 1.8 leaves a removed NavigationView
// row subscribed to the pane (microsoft/microsoft-ui-xaml#10757). Once .NET reference
// tracking collected such a row, the sidebar toggle's close failed with 0x80004005 and the
// Switch Profile hide read null (0xC0000005), closing the app. A person opens a pinned
// collection, unpins it from its sidebar row, collapses the sidebar and switches profile,
// with real pointer input on the shell. The collections that happen at some later moment in
// normal use are forced before the collapse and before the switch.
internal static class SidebarRemovedRowsNativeFixture
{
    private const int Repetitions = 30;
    private static object Pins = ServerPins();
    private static string? LastWrite;

    private static object ServerPins() => new Dictionary<string, object>
    {
        ["1"] = new[]
        {
            new { type = "collection", id = "pin-a", label = "First pin" },
            new { type = "section", id = "pin-b", label = "Second pin" },
        },
    };

    internal static async Task RunAsync(MainWindow window, IServiceProvider provider)
    {
        var root = (FrameworkElement)window.Content;
        var nav = (NavigationView)root.FindName("NavView");
        var navigation = provider.GetRequiredService<NavigationService>();
        var auth = provider.GetRequiredService<AuthService>();
        var catalog = provider.GetRequiredService<CatalogApi>();
        var footer = (Button)root.FindName("ProfileFooterButton");
        var switchProfile = (Button)root.FindName("ProfileSwitchButton");
        // Keep this shell-only fixture from creating a player host.
        typeof(MainWindow).GetField("_playerPrewarmed", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, true);
        // A desktop-width window that fits on screen, because the input below is real pointer input.
        var scale = root.XamlRoot!.RasterizationScale;
        window.AppWindow.ResizeClient(new((int)Math.Round(1100 * scale), (int)Math.Round(700 * scale)));
        await Until(() => Math.Abs(root.ActualWidth - 1100) < 2, "desktop-width window");
        navigation.Navigate<HomePage>();
        await Until(() => navigation.Frame?.Content is HomePage { IsLoaded: true } && nav.IsPaneVisible && Library(nav)?.MenuItems.Count == 2,
            "Home with the pinned library");
        for (var repetition = 1; repetition <= Repetitions; repetition++)
        {
            await UnpinOpenCollectionAsync(window, nav, navigation);
            // No reference to the removed row survives here, so the collection can reach it.
            Collect();
            await ToggleAsync(window, nav, open: false);
            Collect();
            await ClickAsync(window, footer, "profile button");
            await Until(() => Shown(switchProfile), "profile menu");
            await Task.Delay(250);
            await ClickAsync(window, switchProfile, "Switch Profile");
            await Until(() => navigation.Frame?.Content is ProfileSelectPage && LibraryNodes(nav).Length == 0, "profile selection");
            // The other profile opens the way the profile page opens it after a selection.
            Pins = ServerPins();
            var next = auth.SelectedProfileId == "first" ? "second" : "first";
            auth.SelectProfile(next, profile: new() { Id = next, Name = next });
            catalog.InvalidateLibraryCache();
            if (!window.TryEnterAuthenticatedPage(typeof(HomePage), null, out var failure))
                throw failure ?? new InvalidOperationException("Home did not open after the profile switch.");
            await Until(() => navigation.Frame?.Content is HomePage { IsLoaded: true } && nav.IsPaneVisible && Library(nav)?.MenuItems.Count == 2,
                "Home for the next profile");
            Program.Log($"PASS: repetition {repetition}: unpinning the open pinned collection, collapsing the sidebar and Switch Profile keep the shell running.");
        }
    }

    // Separate method so its locals, including the removed row, are gone when it returns.
    private static async Task UnpinOpenCollectionAsync(MainWindow window, NavigationView nav, NavigationService navigation)
    {
        if (!nav.IsPaneOpen) await ToggleAsync(window, nav, open: true);
        var library = Library(nav)!;
        if (!library.IsExpanded)
        {
            await ClickAsync(window, Descendants<NavigationViewItemPresenter>(library).First(), "library row");
            await Until(() => library.IsExpanded, "expanded library");
        }
        await Until(() => Pin(library, "pin-a") is { } row && Shown(row), "pinned collection row");
        await Task.Delay(300); // The expand animation moves the rows.
        var pin = Pin(library, "pin-a")!;
        await ClickAsync(window, ((Grid)pin.Content).Children.OfType<TextBlock>().Single(), "pinned collection row");
        await Until(() => ReferenceEquals(nav.SelectedItem, pin) && navigation.Frame?.Content is CollectionBrowsePage, "open pinned collection");
        LastWrite = null;
        await ClickAsync(window, ((Grid)pin.Content).Children.OfType<Button>().Single(), "unpin button");
        await Until(() => LastWrite != null && !library.MenuItems.Contains(pin) && !LastWrite.Contains("pin-a"), "unpinned row removed");
    }

    private static async Task ToggleAsync(MainWindow window, NavigationView nav, bool open)
    {
        Button? Toggle() => Descendants<Button>(nav).FirstOrDefault(button => button.Name == "TogglePaneButton" && Shown(button));
        await Until(() => Toggle() != null, "sidebar toggle");
        await ClickAsync(window, Toggle()!, "sidebar toggle");
        await Until(() => nav.IsPaneOpen == open &&
            nav.PaneDisplayMode == (open ? NavigationViewPaneDisplayMode.Left : NavigationViewPaneDisplayMode.LeftCompact),
            open ? "open sidebar" : "collapsed sidebar");
    }

    private static async Task ClickAsync(MainWindow window, FrameworkElement target, string what)
    {
        if (!await SendClickAsync(window, target))
            throw new InvalidOperationException($"Real pointer input could not reach the {what}.");
    }

    // A real left click at the target's centre, sent only when this fixture's window is under that point.
    private static async Task<bool> SendClickAsync(Window window, FrameworkElement target)
    {
        // The native runner starts its process hidden. Show and position only this fixture window.
        window.AppWindow.Show(true);
        window.AppWindow.Move(new(8, 8));
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        SetForegroundWindow(hwnd);
        await Task.Delay(150);
        var root = (FrameworkElement)window.Content;
        var offset = target.TransformToVisual(root).TransformPoint(new(target.ActualWidth / 2, target.ActualHeight / 2));
        var scale = root.XamlRoot.RasterizationScale;
        var point = new ScreenPoint { X = (int)Math.Round(offset.X * scale), Y = (int)Math.Round(offset.Y * scale) };
        if (!ClientToScreen(hwnd, ref point) || GetAncestor(WindowFromPoint(point), 2) != hwnd || !GetCursorPos(out var previous))
            return false;
        try
        {
            if (!SetCursorPos(point.X, point.Y) || !GetCursorPos(out var placed) ||
                GetAncestor(WindowFromPoint(placed), 2) != hwnd) return false;
            mouse_event(2, 0, 0, 0, 0);
            mouse_event(4, 0, 0, 0, 0);
            await Task.Delay(75);
            return true;
        }
        finally { SetCursorPos(previous.X, previous.Y); }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct ScreenPoint { public int X, Y; }

    [System.Runtime.InteropServices.DllImport("user32.dll")] [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)] private static extern bool ClientToScreen(nint hwnd, ref ScreenPoint point);
    [System.Runtime.InteropServices.DllImport("user32.dll")] [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)] private static extern bool GetCursorPos(out ScreenPoint point);
    [System.Runtime.InteropServices.DllImport("user32.dll")] [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)] private static extern bool SetCursorPos(int x, int y);
    [System.Runtime.InteropServices.DllImport("user32.dll")] [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)] private static extern bool SetForegroundWindow(nint hwnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern void mouse_event(uint flags, uint dx, uint dy, uint data, nuint extra);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern nint WindowFromPoint(ScreenPoint point);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint flag);

    private static void Collect()
    {
        for (var round = 0; round < 2; round++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
    }

    private static NavigationViewItem[] LibraryNodes(NavigationView nav) =>
        nav.MenuItems.OfType<NavigationViewItem>().Where(item => item.Tag is Library).ToArray();
    private static NavigationViewItem? Library(NavigationView nav) =>
        LibraryNodes(nav).FirstOrDefault(item => ((Library)item.Tag).Id == 1);
    private static NavigationViewItem? Pin(NavigationViewItem library, string id) =>
        library.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(item => item.Tag?.GetType().GetProperty("PinId")?.GetValue(item.Tag) as string == id);
    private static bool Shown(FrameworkElement element) => element.IsLoaded && element.ActualWidth > 0 && element.ActualHeight > 0;

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match) yield return match;
            foreach (var next in Descendants<T>(child)) yield return next;
        }
    }

    private static async Task Until(Func<bool> ready, string state)
    {
        for (var attempt = 0; attempt < 200 && !ready(); attempt++) await Task.Delay(25);
        if (!ready()) throw new InvalidOperationException($"Removed sidebar rows fixture did not reach: {state}.");
    }

    private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(body, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower }),
            System.Text.Encoding.UTF8, "application/json"),
    };

    internal static async Task<HttpResponseMessage> RespondAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path == "/api/v2/auth/me") return Json(new { id = "fixture", username = "Fixture", role = "user" });
        if (path == "/api/v2/user/libraries")
            return Json(new { items = new[] { new Library { Id = 1, Name = "Movies", Type = "movies" }, new Library { Id = 2, Name = "Series", Type = "series" } } });
        if (path.Contains("sidebar_pins"))
        {
            if (request.Method == HttpMethod.Get) return Json(new { value = Pins });
            var write = await request.Content!.ReadAsStringAsync(ct);
            using var document = JsonDocument.Parse(write);
            Pins = document.RootElement.GetProperty("value").Clone();
            LastWrite = write;
            return Json(new { });
        }
        if (path == "/api/v2/settings/contract/capabilities")
            return Json(new { api_version = 1, manifest_revision = 22, client_families = new[] { "desktop", "web" }, supports_batched_effective = true, supports_idempotent_writes = true });
        return Json(new { items = Array.Empty<object>(), settings = Array.Empty<object>(), sections = Array.Empty<object>(), devices = Array.Empty<object>(), providers = Array.Empty<object>() });
    }
}
