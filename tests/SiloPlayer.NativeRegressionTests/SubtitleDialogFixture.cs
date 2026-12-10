using System.Net;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services;
using SiloPlayer.Services;

internal static class SubtitleDialogFixture
{
    internal static async Task RunAsync(FrameworkElement owner)
    {
        var originalWidth = owner.Width;
        var originalHeight = owner.Height;
        owner.Width = 1280;
        owner.Height = 900;
        owner.Measure(new Windows.Foundation.Size(1280, 900));
        owner.Arrange(new Windows.Foundation.Rect(0, 0, 1280, 900));
        owner.UpdateLayout();
        var servicesField = typeof(SiloPlayer.App).GetField("_services", BindingFlags.Static | BindingFlags.NonPublic)!;
        var originalServices = servicesField.GetValue(null);
        try
        {
            foreach (var (code, name) in new[] { ("sr", "Serbian"), ("srp", "Serbian"), ("bs", "Bosnian"), ("bos", "Bosnian"),
                ("mk", "Macedonian"), ("mkd", "Macedonian"), ("mac", "Macedonian") })
            {
                Require(PlayerService.LanguageCodeToName(code) == AppStrings.Get("language." + code, fallback: name),
                    $"subtitle language {code} displays a language name, not a raw code");
            }

            foreach (var playerMode in new[] { true, false })
            foreach (var status in new[] { "enabled", "disabled", "failed", "delayed-enabled" })
            {
                var handler = new StatusHandler(status);
                using var http = new HttpClient(handler);
                var client = new SiloApiClient(http);
                client.SetBaseUrl("https://subtitle-fixture.invalid");
                using var services = new ServiceCollection()
                    .AddSingleton(client).AddSingleton(new PlaybackApi(client)).BuildServiceProvider();
                servicesField.SetValue(null, services);
                var dialog = new SubtitleSearchDialog(1, playerMode: playerMode) { XamlRoot = owner.XamlRoot };
                var showing = dialog.ShowAsync();
                try
                {
                    var loaded = typeof(SubtitleSearchDialog).GetField("_providerStatusLoaded", BindingFlags.NonPublic | BindingFlags.Instance)!;
                    if (status == "delayed-enabled")
                    {
                        await WaitUntilAsync(() => ReferenceEquals(FocusManager.GetFocusedElement(dialog.XamlRoot), dialog.FindName("UploadLanguageComboBox")));
                        Require(((Button)dialog.FindName("BrowseUploadButton")).Focus(FocusState.Keyboard), "user moves focus during provider read");
                        handler.CompleteStatus();
                    }
                    await WaitUntilAsync(() => (bool)loaded.GetValue(dialog)!);
                    if (status == "enabled")
                    {
                        // The frame holds the whole body: the detail entry point is 720px wide, wider than WinUI's default dialog limit.
                        await Task.Delay(400); dialog.UpdateLayout();
                        var frame = Frame(dialog); var body = (FrameworkElement)dialog.FindName("DialogRoot");
                        var held = body.TransformToVisual(frame).TransformBounds(new Windows.Foundation.Rect(0, 0, body.ActualWidth, body.ActualHeight));
                        Require(held.X >= -.5 && held.Right <= frame.ActualWidth - held.X + .5,
                            $"{(playerMode ? "player" : "detail")} dialog holds its whole body inside its padding (frame {frame.ActualWidth:0.#}px, body {held.X:0.#} to {held.Right:0.#})");
                        await MediaParityNativeFixture.CaptureAsync(frame, $"subtitle-dialog-{(playerMode ? "player" : "detail")}.png");
                    }
                    var expected = status == "disabled" ? Visibility.Collapsed : Visibility.Visible;
                    foreach (var name in new[] { "OnlineSearchHeading", "OnlineSearchControls", "OnlineSearchResults" })
                        Require(((FrameworkElement)dialog.FindName(name)).Visibility == expected, $"{name} visibility");
                    var upload = (Button)dialog.FindName("BrowseUploadButton");
                    var uploadLanguage = (ComboBox)dialog.FindName("UploadLanguageComboBox");
                    Require(upload.IsEnabled && upload.Visibility == Visibility.Visible && uploadLanguage.IsEnabled,
                        "upload remains available");
                    Control expectedFocus = status == "delayed-enabled" ? upload : uploadLanguage;
                    await Task.Delay(100);
                    var focused = FocusManager.GetFocusedElement(dialog.XamlRoot);
                    Program.Log($"subtitle focus {status}: actual={focused?.GetType().Name}/{(focused as FrameworkElement)?.Name}, expected={expectedFocus.Name}, upload={uploadLanguage.FocusState}, search={((ComboBox)dialog.FindName("LanguageComboBox")).FocusState}, targetLoaded={expectedFocus.IsLoaded}, targetSize={expectedFocus.ActualWidth}x{expectedFocus.ActualHeight}, targetVisibility={expectedFocus.Visibility}, rootSize={dialog.XamlRoot.Size}, ownerSize={owner.ActualWidth}x{owner.ActualHeight}");
                    Require(ReferenceEquals(focused, expectedFocus), "focus lands on the visible language input");

                    // Invoke the real event path, including its disabled-provider guard.
                    typeof(SubtitleSearchDialog).GetMethod("SearchButton_Click", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .Invoke(dialog, [dialog.FindName("SearchButton"), new RoutedEventArgs()]);
                    if (status != "disabled") await WaitUntilAsync(() => handler.SearchRequests == 1);
                    Require(handler.SearchRequests == (status == "disabled" ? 0 : 1), "online search dispatch");
                    Program.Log($"PASS: subtitle dialog {(playerMode ? "player" : "detail")} / {status}: visibility, upload, focus and search dispatch.");
                }
                finally
                {
                    dialog.Hide();
                    await showing;
                }
            }
            // Official #6024: both pickers list the subtitle languages, Serbian, Bosnian and Macedonian among them, and the dialog opens
            // on the preference's listed language: the exact tag, else its base language, else English.
            {
                using var http = new HttpClient(new StatusHandler("enabled"));
                var client = new SiloApiClient(http);
                client.SetBaseUrl("https://subtitle-fixture.invalid");
                using var services = new ServiceCollection()
                    .AddSingleton(client).AddSingleton(new PlaybackApi(client)).BuildServiceProvider();
                servicesField.SetValue(null, services);
                foreach (var (preference, expected) in new[] { ((string?)null, "en"), ("sr", "sr"), ("bs", "bs"), ("mk", "mk"), ("pt-BR", "pt-BR"), ("pt_br", "pt-BR"),
                    ("sr-Latn", "sr"), ("nb", "no"), ("nn-NO", "no"), ("fr-CA", "fr"), ("xx", "en") })
                {
                    var dialog = new SubtitleSearchDialog(1, preference, playerMode: false);
                    foreach (var name in new[] { "LanguageComboBox", "UploadLanguageComboBox" })
                    {
                        var picker = (ComboBox)dialog.FindName(name);
                        var codes = picker.Items.OfType<ComboBoxItem>().Select(item => (string)item.Tag).ToArray();
                        Require(codes.Length == SubtitleLanguageChoices.Codes.Count && codes.Distinct().Count() == codes.Length && codes.All(code => SubtitleLanguageChoices.Codes.Contains(code)),
                            $"{name} lists the official subtitle languages");
                        Require((picker.SelectedItem as ComboBoxItem)?.Tag as string == expected, $"{name} opens on {expected} for the preference {preference ?? "(none)"}");
                    }
                }
                Program.Log("PASS: subtitle dialog language pickers list the official subtitle languages and open on the preference's listed language.");
            }
        }
        finally
        {
            servicesField.SetValue(null, originalServices);
            owner.Width = originalWidth;
            owner.Height = originalHeight;
        }
    }

    private static FrameworkElement Frame(DependencyObject node)
    {
        for (var index = 0; index < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(node); index++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(node, index);
            if (child is Border { Name: "BackgroundElement" } frame) return frame;
            if (Frame(child) is { } found) return found;
        }
        return null!;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Subtitle fixture: " + message);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("Subtitle fixture did not finish loading.");
            await Task.Delay(20);
        }
    }

    private sealed class StatusHandler(string status) : HttpMessageHandler
    {
        private readonly TaskCompletionSource<HttpResponseMessage> _status = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int SearchRequests { get; private set; }
        public void CompleteStatus() => _status.SetResult(Json("{\"enabled\":true}"));

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v2/subtitles/search")
            {
                SearchRequests++;
                return Task.FromResult(Json("{\"results\":[]}"));
            }
            if (path != "/api/v2/subtitles/providers/status")
                throw new InvalidOperationException("Unexpected subtitle fixture request.");
            if (status == "delayed-enabled") return _status.Task;
            return Task.FromResult(status == "failed"
                ? new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") }
                : Json(status == "disabled" ? "{\"enabled\":false}" : "{\"enabled\":true}"));
        }

        private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
        { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
    }
}
