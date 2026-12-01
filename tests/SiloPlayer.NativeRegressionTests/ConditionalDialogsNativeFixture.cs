using System.Net;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Services;
using SiloPlayer.Helpers;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;
using SiloPlayer.Core.Services;

internal static class ConditionalDialogsNativeFixture
{
    internal static async Task RunAsync(StackPanel parent)
    {
        using var wire = new PendingWire(); using var http = new HttpClient(wire);
        var client = new SiloApiClient(http); client.SetBaseUrl("https://conditional-dialog-fixture.invalid");
        using var auth = new AuthService(client, new AuthApi(client));
        auth.SetCurrentUser(new() { Id = "fixture-admin", Role = "admin" });
        var catalog = new CatalogApi(client); var cache = new ItemDetailPrefetchCache(catalog, auth);
        var navigation = new NavigationService { Frame = new Frame() }; string? routed = null;
        navigation.NavigationRequestHandler = (type, id) => { if (type != typeof(ItemDetailPage)) throw new InvalidOperationException("Unexpected match destination."); routed = id?.ToString(); return true; };
        var outer = SiloPlayer.App.Services;
        using var services = new ServiceCollection().AddSingleton(client).AddSingleton(auth)
            .AddSingleton(new MediaMaintenanceApi(client)).AddSingleton(new ToastService())
            .AddSingleton(catalog).AddSingleton(cache).AddSingleton(navigation).AddSingleton(new UICustomizationService(new SettingsApi(client)))
            .AddTransient<ItemDetailViewModel>().BuildServiceProvider();
        var field = typeof(SiloPlayer.App).GetField("_services", BindingFlags.Static | BindingFlags.NonPublic)!;
        field.SetValue(null, services);
        try
        {
            var dialog = new MatchItemDialog("movie:1", "Fixture", 2020, "movie", 7, null, null) { XamlRoot = parent.XamlRoot };
            var shown = dialog.ShowAsync().AsTask();
            var search = (Button)dialog.FindName("SearchButton");
            await Until(() => search.IsLoaded && search.IsEnabled, "library inventory and match hints are ready");
            Click(search);
            var panel = (StackPanel)dialog.FindName("ResultsPanel");
            await Until(() => panel.Children.OfType<Button>().Count(button => button.IsLoaded) == 2, "both match results are ready");
            var rows = panel.Children.OfType<Button>().ToArray();
            Click(rows[0]);
            var apply = (Button)dialog.FindName("ApplyMatchButton");
            await Until(() => apply.IsEnabled && dialog.SelectedCandidate?.Title == "First", "first match is selected");
            Click(apply);
            await wire.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Click(rows[1]);
            await Task.Yield();
            var enabledWhilePending = apply.IsEnabled;
            // A second activation must be refused independently of the visible button state.
            typeof(MatchItemDialog).GetMethod("ApplyMatch_Click", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(dialog, [apply, new RoutedEventArgs()]);
            wire.Release.TrySetResult();
            await shown.WaitAsync(TimeSpan.FromSeconds(5));
            if (enabledWhilePending || wire.Writes != 1 || dialog.SelectedCandidate?.Title != "First")
                throw new InvalidOperationException("Pending match allowed changing the candidate or submitting another write.");
            if (!dialog.HasAppliedMatch || dialog.AppliedContentId != "movie:new") throw new InvalidOperationException("A successful native match must preserve its replacement content ID for the caller's next route.");
            var page = new ItemDetailPage(); var item = new SiloPlayer.Core.Models.Catalog.MediaItemDetail { ContentId = "movie:1", Type = "movie", Title = "Fixture" };
            page.ViewModel.Item = item;
            typeof(ItemDetailPage).GetField("_currentContentId", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(page, item.ContentId);
            var complete = typeof(ItemDetailPage).GetMethod("CompleteAppliedMatchAsync", BindingFlags.Instance | BindingFlags.NonPublic) ?? throw new InvalidOperationException("Native detail match completion route is missing.");
            await (Task)complete.Invoke(page, [item, "movie:new", null])!;
            if (routed != "movie:new" || wire.Writes != 1) throw new InvalidOperationException("Native detail must follow the moved ID without fetching the retired ID or writing again.");
            routed = null; typeof(ItemDetailPage).GetField("_currentContentId", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(page, "other-page");
            await (Task)complete.Invoke(page, [item, "movie:new", null])!;
            if (routed != null) throw new InvalidOperationException("A retired match dialog redirected a different current page.");
            Program.Log("PASS: actual detail match completion follows replacement identity and rejects stale-page navigation without another HTTP request.");
            Program.Log("PASS: real MatchItemDialog keeps Apply disabled after changing selection and refuses a second pending write.");
        }
        finally { wire.Release.TrySetResult(); field.SetValue(null, outer); }
    }

    private static void Click(Button button) =>
        ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();

    private static async Task Until(Func<bool> ready, string description)
    {
        for (var attempt = 0; attempt < 240 && !ready(); attempt++) await Task.Delay(25);
        if (!ready()) throw new InvalidOperationException("Conditional dialog never reached: " + description);
    }

    private sealed class PendingWire : HttpMessageHandler
    {
        public int Writes;
        public TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/files")) return Json("""{"items":[{"id":"file-1","library_id":7}]}""");
            if (path.EndsWith("/match/hints")) return Json("{}");
            if (path.EndsWith("/match/search")) return Json("""
                {"candidates":[{"title":"First","provider_ids":{"tmdb":"1"}},{"title":"Second","provider_ids":{"tmdb":"2"}}]}
                """);
            if (!path.EndsWith("/match/apply")) return new(HttpStatusCode.NotFound);
            using var payload = System.Text.Json.JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            if (!payload.RootElement.TryGetProperty("library_id", out var library) ||
                library.ValueKind != System.Text.Json.JsonValueKind.String || library.GetString() != "7")
            {
                Started.TrySetException(new InvalidOperationException("Match did not send the reviewed library ID as a v2 string."));
                return new(HttpStatusCode.BadRequest);
            }
            Writes++;
            Started.TrySetResult();
            await Release.Task.WaitAsync(ct);
            return Json("""{"content_id":"movie:new","updated":true}""");
        }

        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
        };
    }
}
