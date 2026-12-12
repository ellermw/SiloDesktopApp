using System.Net;
using System.Reflection;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;

/// <summary>
/// Official #5983: a search field shows exactly one clear button, for any text including spaces, and clearing keeps focus in the field.
/// Runs the Settings search here; the admin Plugins search is checked by its own fixture through <see cref="CheckAsync"/>.
/// Selector: settings-search-clear.
/// </summary>
internal static class SearchClearNativeFixture
{
    internal static async Task RunAsync()
    {
        var slot = typeof(SiloPlayer.App).GetField("_services", BindingFlags.Static | BindingFlags.NonPublic)!;
        var previous = slot.GetValue(null);
        using var wire = new Wire(); using var http = new HttpClient(wire);
        var client = new SiloApiClient(http); client.SetBaseUrl("https://search-clear.fixture.invalid");
        using var auth = new AuthService(client, new AuthApi(client));
        auth.SetTokens("fixture-access", "fixture-refresh", 3600);
        auth.SetCurrentUser(new() { Id = "fixture", Username = "Fixture", Role = "user" });
        auth.SelectProfile("primary", profile: new() { Id = "primary", Name = "Primary", IsPrimary = true });
        var local = new SettingsService(Path.Combine(Program.ResultDirectory, "search-clear-settings"));
        var preferences = local.Load(); preferences.SiloCastEnabled = false; local.Save(preferences);
        // Not disposed: the unloaded page still resolves services as the run exits.
        var services = new ServiceCollection()
            .AddSingleton(client).AddSingleton(http).AddSingleton(auth).AddSingleton(local)
            .AddSingleton<CredentialStore>().AddSingleton<AuthApi>().AddSingleton<SettingsApi>().AddSingleton<CatalogApi>()
            .AddSingleton<RequestsApi>().AddSingleton<NotificationsApi>().AddSingleton<PlaybackApi>()
            .AddSingleton<HistoryImportApi>().AddSingleton<WatchProvidersApi>().AddSingleton<RecommendationsApi>().AddSingleton<CollectionsApi>()
            .AddSingleton<EventChannelClient>().AddSingleton<ThemeService>().AddSingleton<AccessibilityService>()
            .AddSingleton<NavigationService>().AddSingleton<MainViewModel>().AddSingleton<SettingsViewModel>()
            .AddSingleton<CardOverlayService>().AddSingleton<UICustomizationService>().AddSingleton<ToastService>()
            .AddSingleton<EpisodeSpoilerPreferences>().AddSingleton<PlayerService>()
            .AddSingleton<SiloPlayer.Services.SiloCast.SiloCastReceiverService>()
            .AddSingleton(new ImageService(Path.Combine(Program.ResultDirectory, "search-clear-images")))
            .BuildServiceProvider();
        slot.SetValue(null, services);
        var differences = new List<string>();
        var host = new Grid { RequestedTheme = ElementTheme.Dark };
        var window = new Window { Content = host };
        try
        {
            window.AppWindow.Move(new(-20000, -20000)); window.AppWindow.ResizeClient(new(1200, 800)); window.AppWindow.Show(false);
            // Desktop Settings opens on Playback, before the overview search is measured.
            var page = new SettingsPage();
            page.SelectSettingsSection("Playback");
            host.Children.Add(page);
            await Task.Delay(300);
            if (!page.IsLoaded || ((FrameworkElement)page.FindName("SettingsOverviewPanel")).Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Settings must load with the search overview collapsed.");
            typeof(SettingsPage).GetMethod("ShowSettingsOverview", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, null);
            await Task.Delay(300);
            var panel = (FrameworkElement)page.FindName("SettingsSearchPanel");
            var box = (TextBox)page.FindName("SettingsSearchBox");
            // The localized name replaces the XAML one; accept either so the unchanged page can be captured too.
            var own = Descendants(panel).OfType<Button>().Single(button => AutomationProperties.GetName(button) is "Clear search" or "Clear settings search");
            await CheckAsync(panel, box, own, "search-clear-settings", differences);
        }
        // Unload the page while its own services are still in place.
        finally { host.Children.Clear(); await Task.Delay(300); window.Close(); slot.SetValue(null, previous); }
        if (differences.Count > 0) throw new InvalidOperationException(string.Join("\n", differences));
        Program.Log("PASS: the Settings search shows one clear button for any text and keeps focus after clearing.");
    }

    /// <summary>Captures the field focused with text, with spaces only and empty, and unfocused with text, then clears it with its button.</summary>
    internal static async Task CheckAsync(FrameworkElement capture, TextBox box, Button own, string prefix, List<string> differences)
    {
        object? Focused() => FocusManager.GetFocusedElement(box.XamlRoot);
        int BuiltIn() => Descendants(box).OfType<Button>().Count(button => button.Name == "DeleteButton" && button.Visibility == Visibility.Visible
            && button.ActualWidth > 0 && button.Opacity > 0);
        int Own()
        {
            for (DependencyObject? node = own; node != null && node != capture; node = VisualTreeHelper.GetParent(node))
                if (node is UIElement { Visibility: Visibility.Collapsed }) return 0;
            return own.ActualWidth > 0 ? 1 : 0;
        }
        async Task State(string name, string text, int expected)
        {
            box.Focus(FocusState.Programmatic); box.Text = text; box.SelectionStart = text.Length; await Task.Delay(250); capture.UpdateLayout();
            if (!ReferenceEquals(Focused(), box)) differences.Add($"{prefix} {name}: the field did not take focus.");
            var (builtIn, app) = (BuiltIn(), Own());
            Program.Log($"OBSERVATION {prefix} {name}: built-in clear buttons {builtIn}, app clear buttons {app}.");
            if (builtIn != 0 || app != expected) differences.Add($"{prefix} {name}: expected {expected} app button and no built-in one; drawn app {app}, built-in {builtIn}.");
            // A button with room but no visible glyph is not a clear button.
            if (expected == 1 && !await DrawsAsync(own)) differences.Add($"{prefix} {name}: the app's clear button draws nothing.");
            await MediaParityNativeFixture.CaptureAsync(capture, $"{prefix}-{name}.png");
        }
        await State("text", "playback", 1);
        await State("spaces", "   ", 1);
        await State("empty", "", 0);
        box.Text = "playback"; await Task.Delay(250); capture.UpdateLayout();
        // A real click moves focus to the button first.
        own.Focus(FocusState.Programmatic); await Task.Delay(200);
        if (!ReferenceEquals(Focused(), own)) differences.Add($"{prefix}: focus did not move to the clear button.");
        if (Own() != 1) differences.Add($"{prefix}: an unfocused field with text must keep its clear button.");
        await MediaParityNativeFixture.CaptureAsync(capture, $"{prefix}-unfocused-text.png");
        ((IInvokeProvider)new ButtonAutomationPeer(own).GetPattern(PatternInterface.Invoke)!).Invoke(); await Task.Delay(300);
        if (box.Text != "" || !ReferenceEquals(Focused(), box))
            differences.Add($"{prefix}: clearing must empty the field and put focus back in it (text '{box.Text}', focused {Focused()?.GetType().Name}).");
    }

    private static async Task<bool> DrawsAsync(UIElement element)
    {
        var bitmap = new RenderTargetBitmap(); await bitmap.RenderAsync(element);
        if (bitmap.PixelWidth == 0 || bitmap.PixelHeight == 0) return false;
        var pixels = (await bitmap.GetPixelsAsync()).ToArray();
        for (var alpha = 3; alpha < pixels.Length; alpha += 4) if (pixels[alpha] > 128) return true;
        return false;
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var next in Descendants(child)) yield return next;
        }
    }

    private sealed class Wire : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host != "search-clear.fixture.invalid") throw new InvalidOperationException("External request blocked.");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent("{\"items\":[],\"page\":{\"has_more\":false},\"settings\":{},\"values\":{}}") });
        }
    }
}
