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
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services;
using SiloPlayer.Views.Dialogs;

internal static class TourSubtitleNativeFixture
{
    private static FeatureTourDialog CreateTour(StackPanel parent) => new(new() { TourId = "intro", Steps = [new()
    {
        Id = "subtitles", Kind = "setting_choice", Title = "Subtitles",
        Setting = new() { Target = "profile_field", Key = "subtitle_mode", Default = "auto",
            Options = [new() { Value = "auto", Label = "Auto" }, new() { Value = "always", Label = "Always on" }] }
    }] }) { XamlRoot = parent.XamlRoot };

    private static T? Find<T>(FeatureTourDialog tour, string id) where T : FrameworkElement =>
        Children(tour).OfType<T>().FirstOrDefault(c => AutomationProperties.GetAutomationId(c) == id || c.Name == id);

    private static void ChooseAlways(FeatureTourDialog tour) => ((ISelectionItemProvider)new RadioButtonAutomationPeer(
        Find<RadioButton>(tour, "TourSubtitle_always")!).GetPattern(PatternInterface.SelectionItem)).Select();

    private static void InvokeButton(FeatureTourDialog tour, string id) => ((IInvokeProvider)new ButtonAutomationPeer(
        Find<Button>(tour, id)!).GetPattern(PatternInterface.Invoke)).Invoke();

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
        var settings = new SettingsApi(client);
        var changes = new List<string>();
        settings.LocalProfileSettingChanged += changes.Add;
        using var services = new ServiceCollection().AddSingleton(client).AddSingleton(auth).AddSingleton(settings).BuildServiceProvider();
        var field = typeof(SiloPlayer.App).GetField("_services", BindingFlags.Static | BindingFlags.NonPublic)!;
        var previous = field.GetValue(null);
        field.SetValue(null, services);
        FeatureTourDialog? tour = null;
        try
        {
            tour = CreateTour(parent);
            var open = tour.ShowAsync();
            T? Find<T>(string id) where T : FrameworkElement => TourSubtitleNativeFixture.Find<T>(tour, id);
            void Choose() => ChooseAlways(tour);
            void Invoke(string id) => InvokeButton(tour, id);
            async Task Reload(string mode, string? language, string? failedKey = null)
            {
                var old = Find<RadioButton>("TourSubtitle_auto");
                wire.Mode = mode;
                wire.Language = language;
                wire.FailedKey = failedKey;
                client.InvalidateAccessContext();
                await Until(() => Find<RadioButton>("TourSubtitle_auto") is { IsEnabled: true } current && current != old &&
                    Find<RadioButton>("TourSubtitle_" + mode)?.IsChecked == true && Find<Button>("TourLanguage_en") == null,
                    $"access refresh reloads {mode} with language '{language}' and failed key '{failedKey}'");
            }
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
            if (!changes.SequenceEqual(new[] { "playback.subtitle_mode", "playback.subtitle_language" }))
                throw new InvalidOperationException("Normal save did not publish both preferences");

            // The stale profile says Always; a failed language read must not discard the stored Auto.
            await Reload("auto", null, "playback.subtitle_language");
            Choose();
            await Until(() => Children(tour).OfType<TextBlock>().Any(text => text.Visibility == Visibility.Visible &&
                text.Text == AppStrings.Get("error.dependency_unavailable")), "unavailable language is not treated as an empty preference");
            if (wire.Writes != 1 || Find<Button>("TourLanguage_en") != null) throw new InvalidOperationException("Unknown language replaced");
            auth.RefreshSelectedProfile(auth.SelectedProfile!.WithSubtitlePreferences("auto", "en"));
            await Reload("auto", "und");
            Choose();
            await Until(() => Find<Button>("TourLanguage_en") != null, "und requires a language");
            await Reload("always", "   ");
            await Until(() => Children(tour).OfType<TextBlock>().Any(text => text.Visibility == Visibility.Visible &&
                text.Text == AppStrings.Get("settings.subtitles.chooseLanguageNote")), "whitespace is not a subtitle preference");
            await Reload("auto", "   ");
            Choose();
            await Until(() => Find<Button>("TourLanguageOther") != null, "chooser works again after access changes");
            Invoke("TourLanguageOther");
            await Until(() => Find<TextBox>("TourLanguageCode")?.Visibility == Visibility.Visible, "custom language input opens");
            var code = Find<TextBox>("TourLanguageCode")!;
            code.Text = " UnD ";
            Invoke("TourLanguageUse");
            await Until(() => Children(tour).OfType<TextBlock>().Any(text => text.Visibility == Visibility.Visible &&
                text.Text == AppStrings.Get("web.settings.languageSelect.invalid")), "custom und is rejected");
            if (wire.Writes != 1) throw new InvalidOperationException("Invalid language was saved");

            changes.Clear();
            var original = auth.SelectedProfile!;
            wire.LoseReply = true;
            code.Text = "cy_GB";
            Invoke("TourLanguageUse");
            await Until(() => wire.Writes == 2 && tour.IsPrimaryButtonEnabled && Find<Button>("TourLanguage_en") == null &&
                Find<RadioButton>("TourSubtitle_always")?.IsChecked == true, "504 reconciled from the stored off-list tag");
            if (auth.SelectedProfile is not { Name: "Viewer", SubtitleMode: "always", SubtitleLanguage: "cy-GB" } ||
                original.SubtitleMode != "auto" || original.SubtitleLanguage != "en" ||
                !changes.SequenceEqual(new[] { "playback.subtitle_mode", "playback.subtitle_language" }))
                throw new InvalidOperationException("Reconciled save did not refresh the profile and publish both preferences");

            changes.Clear();
            wire.LoseReply = false;
            auth.RefreshSelectedProfile(original);
            await Reload("auto", "fr-CA", "playback.subtitle_mode");
            Choose();
            await Until(() => wire.Writes == 3 && tour.IsPrimaryButtonEnabled, "mode read failure preserves a regional language without a prompt");
            using var modeOnly = JsonDocument.Parse(wire.Body!);
            if (modeOnly.RootElement.TryGetProperty("subtitle_language", out _) || wire.Language != "fr-CA" ||
                !changes.SequenceEqual(new[] { "playback.subtitle_mode" })) throw new InvalidOperationException("Existing language overwritten");

            await Reload("auto", null);
            Choose();
            await Until(() => Find<Button>("TourLanguage_en") != null, "chooser open before profile switch");
            auth.SelectProfile("other", profile: new() { Id = "other", Name = "Other" });
            await Until(() => open.Status != Windows.Foundation.AsyncStatus.Started, "profile switch dismisses the obsolete tour");
            await open;
            if (wire.Writes != 3 || wire.ProgressReads != 0) throw new InvalidOperationException("Profile switch reported progress or saved a preference");
        }
        finally { tour?.Hide(); field.SetValue(null, previous); }
    }

    internal static async Task VerifyLocalizationAsync(StackPanel parent, Action<string> apply)
    {
        apply("en");
        var tour = CreateTour(parent);
        var shown = tour.ShowAsync();
        bool Shows(string key) => Children(tour).OfType<TextBlock>().Any(text =>
            text.Visibility == Visibility.Visible && text.Text == AppStrings.Get(key));
        try
        {
            await Until(() => Find<RadioButton>(tour, "TourSubtitle_always")?.IsEnabled == true, "localized subtitle step opens");
            ChooseAlways(tour);
            await Until(() => Find<Button>(tour, "TourLanguageOther") != null, "localized chooser opens");
            InvokeButton(tour, "TourLanguageOther");
            await Until(() => Find<TextBox>(tour, "TourLanguageCode")?.Visibility == Visibility.Visible, "custom input visible");
            var draft = Find<TextBox>(tour, "TourLanguageCode")!;
            draft.Text = "invalid!";
            InvokeButton(tour, "TourLanguageUse");
            await Until(() => Shows("web.settings.languageSelect.invalid"), "validation message visible before locale change");
            draft.Focus(FocusState.Programmatic);
            draft.Select(1, 3);
            apply("ar");
            await Until(() => tour.FlowDirection == FlowDirection.RightToLeft && tour.CloseButtonText == AppStrings.Get("common.cancel") &&
                Shows("settings.subtitles.chooseLanguageTitle") && Shows("web.settings.languageSelect.invalid") &&
                Equals(Find<Button>(tour, "TourLanguageOther")?.Content, AppStrings.Get("web.settings.languageSelect.otherChoice")) &&
                Equals(Find<Button>(tour, "TourLanguageUse")?.Content, AppStrings.Get("web.settings.languageSelect.use")) &&
                draft.PlaceholderText == AppStrings.Get("web.settings.languageSelect.codePlaceholder") &&
                AutomationProperties.GetName(draft) == AppStrings.Get("web.settings.languageSelect.codeLabel"), "open chooser refreshes in Arabic");
            if (Find<TextBox>(tour, "TourLanguageCode") != draft || draft.Visibility != Visibility.Visible || draft.Text != "invalid!" ||
                draft.FocusState == FocusState.Unfocused || draft.SelectionStart != 1 || draft.SelectionLength != 3)
                throw new InvalidOperationException("Locale switch disturbed the focused language draft");
        }
        finally
        {
            if (Find<Button>(tour, "TourLanguageOther") != null)
            {
                InvokeButton(tour, "CloseButton");
                await Until(() => Find<Button>(tour, "TourLanguageOther") == null, "localized chooser cancelled");
            }
            tour.Hide();
            await shown;
        }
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
        internal int ProgressReads;
        internal string Mode = "auto";
        internal string? Language;
        internal string? FailedKey;
        internal bool LoseReply;
        internal string? Body;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get)
            {
                if (path.EndsWith("/onboarding/state")) ProgressReads++;
                var key = path.Split('/')[^1];
                if (key == FailedKey) return new(HttpStatusCode.InternalServerError);
                var value = key switch { "playback.subtitle_mode" => Mode, "playback.subtitle_language" => Language, _ => null };
                if (value == null) return new(HttpStatusCode.NotFound);
                return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { key, value })) };
            }
            Writes++;
            if (path != "/api/v2/profiles/profile" || request.Method != HttpMethod.Patch) return new(HttpStatusCode.BadRequest);
            Body = await request.Content!.ReadAsStringAsync(ct);
            using var patch = JsonDocument.Parse(Body);
            Mode = patch.RootElement.GetProperty("subtitle_mode").GetString()!;
            if (patch.RootElement.TryGetProperty("subtitle_language", out var language)) Language = language.GetString();
            if (LoseReply) return new(HttpStatusCode.GatewayTimeout);
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new
                { id = "profile", name = "Viewer", subtitle_mode = Mode, subtitle_language = Language })) };
        }
    }
}
