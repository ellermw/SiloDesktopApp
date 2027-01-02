using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Views.Dialogs;

internal static class TourSubtitleNativeFixture
{
    internal static async Task RunAsync(StackPanel parent)
    {
        using var wire = new Wire();
        using var http = new HttpClient(wire);
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://tour-fixture.invalid");
        using var auth = new AuthService(client, new AuthApi(client));
        auth.SetTokens("fixture-access", "fixture-refresh", 3600);
        auth.SetCurrentUser(new() { Id = "account", Username = "Viewer" });
        auth.SelectProfile("profile", profile: new() { Id = "profile", Name = "Viewer", SubtitleLanguage = "fr" });
        using var services = new ServiceCollection().AddSingleton(auth).AddSingleton(new SettingsApi(client)).BuildServiceProvider();
        var field = typeof(SiloPlayer.App).GetField("_services", BindingFlags.Static | BindingFlags.NonPublic)!;
        var previous = field.GetValue(null);
        field.SetValue(null, services);
        FeatureTourDialog? tour = null;
        try
        {
            tour = new(new() { TourId = "intro", Steps = [new()
            {
                Id = "subtitles", Kind = "setting_choice", Title = "Subtitles",
                Setting = new() { Target = "profile_field", Key = "subtitle_mode", Default = "auto",
                    Options = [new() { Value = "auto", Label = "Auto" }, new() { Value = "always", Label = "Always on" }] }
            }] }) { XamlRoot = parent.XamlRoot };
            var open = tour.ShowAsync();
            T? Find<T>(string id) where T : FrameworkElement =>
                Children(tour).OfType<T>().FirstOrDefault(c => AutomationProperties.GetAutomationId(c) == id || c.Name == id);
            void Choose() => ((ISelectionItemProvider)new RadioButtonAutomationPeer(Find<RadioButton>("TourSubtitle_always")!)
                .GetPattern(PatternInterface.SelectionItem)).Select();
            void Invoke(string id) => ((IInvokeProvider)new ButtonAutomationPeer(Find<Button>(id)!)
                .GetPattern(PatternInterface.Invoke)).Invoke();
            await Until(() => Find<RadioButton>("TourSubtitle_auto") is { IsEnabled: true, IsChecked: true }, "stored profile read");
            Choose();
            await Until(() => Find<Button>("TourLanguage_en") != null, "a missing stored language takes precedence over the stale profile");
            Invoke("CloseButton");
            await Until(() => Find<Button>("TourLanguage_en") == null && tour.IsPrimaryButtonEnabled, "Cancel returns to the open tour");
            if (wire.Writes != 0) throw new InvalidOperationException("Cancel sent a write");
            Choose();
            await Until(() => Find<Button>("TourLanguage_en") != null, "the prompt reopens");
            Invoke("TourLanguage_en");
            await Until(() => wire.Writes == 1 && tour.IsPrimaryButtonEnabled && Find<RadioButton>("TourSubtitle_always")?.IsChecked == true,
                "one profile patch saves language and mode");
            using var patch = JsonDocument.Parse(wire.Body!);
            if (patch.RootElement.GetProperty("subtitle_mode").GetString() != "always" ||
                patch.RootElement.GetProperty("subtitle_language").GetString() != "en") throw new InvalidOperationException("Invalid pair");
            tour.Hide();
            await open;
        }
        finally { tour?.Hide(); field.SetValue(null, previous); }
    }

    private static IEnumerable<DependencyObject> Children(DependencyObject node)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
        {
            var child = VisualTreeHelper.GetChild(node, i);
            yield return child;
            foreach (var descendant in Children(child)) yield return descendant;
        }
    }

    private static async Task Until(Func<bool> condition, string label)
    {
        for (var i = 0; i < 200; i++)
        {
            if (condition()) { Program.Log("PASS: " + label); return; }
            await Task.Delay(25);
        }
        throw new TimeoutException(label);
    }

    private sealed class Wire : HttpMessageHandler
    {
        internal int Writes;
        internal string? Body;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("playback.subtitle_mode"))
                return new(HttpStatusCode.OK) { Content = new StringContent("""{"key":"playback.subtitle_mode","value":"auto"}""") };
            if (request.Method == HttpMethod.Get) return new(HttpStatusCode.NotFound);
            Writes++;
            if (path != "/api/v2/profiles/profile" || request.Method != HttpMethod.Patch) return new(HttpStatusCode.BadRequest);
            Body = await request.Content!.ReadAsStringAsync(ct);
            return new(HttpStatusCode.OK) { Content = new StringContent("""{"id":"profile","name":"Viewer","subtitle_mode":"always","subtitle_language":"en"}""") };
        }
    }
}
