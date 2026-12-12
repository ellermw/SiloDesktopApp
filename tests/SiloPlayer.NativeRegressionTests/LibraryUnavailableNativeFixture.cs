using System.Net;
using System.Reflection;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Core.Api;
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
                if (hasHistory)
                {
                    ((IInvokeProvider)new ButtonAutomationPeer(back).GetPattern(PatternInterface.Invoke)).Invoke();
                    await Until(() => frame.Content is not LibraryPage);
                }
                frame.Navigate(typeof(Page)); parent.Children.Remove(surface);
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
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent("{\"items\":[]}", Encoding.UTF8, "application/json") });
    }
}
