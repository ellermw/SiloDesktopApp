using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Core.Services.Admin.Users;
using SiloPlayer.Views.Admin;
using static SiloPlayer.Core.Services.Admin.Users.AdminUserSubtitlePreferences;

internal static partial class AdminUsersNativeFixture
{
    internal sealed partial class Server
    {
        internal bool SubtitlePreferences;
        internal readonly ConcurrentQueue<JsonObject> SubtitleWrites = new();
        private readonly JsonObject _subtitleValues = new()
        {
            [Fallback] = "es", [Forced] = true, [Language] = null, [Mode] = "auto",
        };

        private async Task<HttpResponseMessage?> SubtitlePreferencesReplyAsync(HttpRequestMessage request, string path, CancellationToken token)
        {
            const string settingsPath = "/api/v2/admin/users/2/settings/values";
            if (path == "/api/v2/admin/users/capabilities")
            {
                var caps = JsonNode.Parse(Capabilities)!.AsObject();
                caps["settings_batch"] = true;
                return Json(caps.ToJsonString());
            }
            if (path == "/api/v2/settings/contract/capabilities")
            {
                var caps = JsonNode.Parse(Capabilities)!.AsObject();
                caps["manifest_revision"] = 40;
                return Json(caps.ToJsonString());
            }
            if (path == "/api/v2/settings/contract")
                return Json("""
                    {"definitions":[
                      {"key":"playback.show_forced_subtitles","persistence":"remote","introduced_in":1,"allowed_scopes":["profile"],"value_schema":{"type":"boolean"},"resolution_order":["profile","default"],"default_value":true},
                      {"key":"playback.subtitle_fallback_language","persistence":"remote","introduced_in":40,"allowed_scopes":["profile"],"value_schema":{"type":"language_tag","nullable":true},"resolution_order":["profile","default"],"default_value":null},
                      {"key":"playback.subtitle_language","persistence":"remote","introduced_in":1,"allowed_scopes":["profile"],"value_schema":{"type":"language_tag","nullable":true},"resolution_order":["profile","default"],"default_value":null},
                      {"key":"playback.subtitle_mode","persistence":"remote","introduced_in":1,"allowed_scopes":["profile"],"value_schema":{"type":"enum","values":[{"value":"auto"},{"value":"always"},{"value":"off"}]},"resolution_order":["profile","default"],"default_value":"auto"}
                    ]}
                    """);
            if (path == settingsPath)
                return Items(string.Join(",", _subtitleValues.Select(entry => new JsonObject
                {
                    ["key"] = entry.Key, ["scope"] = "profile", ["profile_id"] = "p2", ["value"] = entry.Value?.DeepClone(),
                }.ToJsonString())));
            if (path == settingsPath + "/batch" && request.Method == HttpMethod.Put)
            {
                var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(token))!.AsObject();
                var entries = body["entries"]!.AsArray().OfType<JsonObject>().ToArray();
                foreach (var row in entries)
                    _subtitleValues[row.Text("key")] = row["value"]?.DeepClone();
                SubtitleWrites.Enqueue(body);
                return Items(string.Join(",", entries.Select(row => row.ToJsonString())));
            }
            if (path == settingsPath + "/" + Fallback && request.Method == HttpMethod.Put)
            {
                var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(token))!.AsObject();
                _subtitleValues[Fallback] = body["value"]?.DeepClone();
                SubtitleWrites.Enqueue(body);
                return Json(body.ToJsonString());
            }
            if (path == settingsPath + "/" + Fallback && request.Method == HttpMethod.Delete)
            {
                _subtitleValues.Remove(Fallback);
                return new(HttpStatusCode.NoContent);
            }
            return null;
        }
    }

    private static async Task CheckSubtitlePreferencesAsync(Window window, AdminUsersPage users, AdminShellPage shell, Server server)
    {
        Check(shell.CurrentRequest.Get("tab") == "preferences", "Admin Preferences opens through the real Users route");
        Button? Edit(string key) => FindButton(users, "Edit · " + key);
        await SettledAsync(() => Ready(users));
        await Task.Delay(300);
        await CaptureAsync(shell, "admin-user-subtitle-preferences.png");
        await SettledAsync(() => Edit(Mode) != null);
        var labels = Descendants(users).OfType<TextBlock>().Select(block => block.Text).ToHashSet();
        Check(labels.Contains("Replaces app default: On") && labels.Contains("Replaces app default: None"),
            "the reset preview uses the same named values as the controls");
        var rowIds = Descendants(users).OfType<Border>().Select(AutomationProperties.GetAutomationId)
            .Where(id => id.StartsWith("UserPreference_", StringComparison.Ordinal)).ToArray();
        Check(rowIds.SequenceEqual(new[] { Mode, Language, Fallback, Forced }.Select(key => "UserPreference_" + key)),
            "Preferences puts behavior, preferred language, fallback and forced subtitles in WebUI order");
        var note = AppStrings.Get("settings.subtitles.chooseLanguageNote");
        var removeFallback = AdminUsersText.T("web.admin.users.detail.preferences.row.removeAria",
            ("setting", AppStrings.Get("settingsManifest." + Fallback + ".label")));
        bool HasNote() => Descendants(users).OfType<TextBlock>().Any(text => text.Text == note);
        Check(HasNote() && Edit(Fallback)?.IsEnabled == false &&
            FindButton(users, removeFallback)?.IsEnabled == true,
            "An explicit None shows the language note and disables fallback editing while keeping Remove available");

        async Task<ContentDialog> OpenEdit(string key)
        {
            await InvokeAsync(Edit(key));
            await SettledAsync(() => Field(users, "_dialog") is ContentDialog);
            return (ContentDialog)Field(users, "_dialog")!;
        }
        static TControl ControlWithId<TControl>(ContentDialog dialog, string id) where TControl : Control
            => Descendants((DependencyObject)dialog.Content).OfType<TControl>().Single(control => AutomationProperties.GetAutomationId(control) == id);
        void SelectMode(ContentDialog dialog, string mode)
        {
            var modes = ControlWithId<ComboBox>(dialog, "SettingValue");
            modes.SelectedItem = modes.Items.OfType<ComboBoxItem>().Single(item => (item.Tag as JsonNode)?.GetValue<string>() == mode);
        }
        var editor = await OpenEdit(Mode);
        SelectMode(editor, "always");
        await SettledAsync(() => editor.IsLoaded && Texts(editor).Contains(AppStrings.Get("settings.subtitles.chooseLanguageTitle")));
        await CaptureAsync(editor, "admin-user-subtitle-prompt.png");
        Check(Texts(editor).Contains(AppStrings.Get("settings.subtitles.chooseLanguageTitle")) && !editor.IsPrimaryButtonEnabled,
            "Always on prompts for a language and cannot save an empty choice");
        await InvokeAsync(DialogButton(window, "CloseButton"));
        await SettledAsync(() => Field(users, "_dialog") == null && !(bool)Field(users, "_actionBusy")!);
        Check(server.SubtitleWrites.IsEmpty && HasNote(), "Cancel leaves the stored mode and language unchanged");

        editor = await OpenEdit(Mode);
        SelectMode(editor, "always");
        var language = ControlWithId<ComboBox>(editor, "ChooseSubtitleLanguage");
        language.SelectedItem = language.Items.OfType<ComboBoxItem>().Single(item => (string)item.Tag == "pt-BR");
        await InvokeAsync(DialogButton(window, "PrimaryButton"));
        await SettledAsync(() => Ready(users) && Field(users, "_dialog") == null && !(bool)Field(users, "_actionBusy")! && Edit(Fallback)?.IsEnabled == true);
        var entries = server.SubtitleWrites.TryDequeue(out var batch) ? batch["entries"]!.AsArray().OfType<JsonObject>().ToArray() : [];
        Check(!HasNote() && entries.Select(entry => (entry.Text("key"), entry.Text("value"))).SequenceEqual([(Language, "pt-BR"), (Mode, "always")]) &&
            entries.All(entry => entry.Text("scope") == "profile" && entry.Text("profile_id") == "p2") &&
            server.SubtitleWrites.IsEmpty, "One batch saves the language and Always on at the reviewed profile and enables fallback");

        editor = await OpenEdit(Fallback);
        var fallback = ControlWithId<ComboBox>(editor, "SettingValue");
        fallback.SelectedItem = fallback.Items.OfType<ComboBoxItem>().Single(item => (string)item.Content == AppStrings.Get("web.settings.languageSelect.otherChoice"));
        var code = ControlWithId<TextBox>(editor, "SubtitleLanguageCode");
        await SettledAsync(() => code.IsLoaded && code.FocusState != FocusState.Unfocused);
        code.Text = "invalid code";
        await SettledAsync(() => !editor.IsPrimaryButtonEnabled);
        Check(!editor.IsPrimaryButtonEnabled, "The fallback editor rejects an invalid custom language");
        code.Text = "yue-Hant";
        await SettledAsync(() => editor.IsPrimaryButtonEnabled);
        await InvokeAsync(DialogButton(window, "PrimaryButton"));
        await SettledAsync(() => Ready(users) && Field(users, "_dialog") == null && !(bool)Field(users, "_actionBusy")!);
        Check(server.SubtitleWrites.TryDequeue(out var custom) && custom.Text("value") == "yue-Hant",
            "The fallback editor saves a valid custom language tag");

        editor = await OpenEdit(Fallback);
        fallback = ControlWithId<ComboBox>(editor, "SettingValue");
        Check(fallback.SelectedItem is ComboBoxItem { Tag: "yue-Hant" }, "The stored custom tag is selected when the editor reopens");
        fallback.SelectedItem = fallback.Items.OfType<ComboBoxItem>().Single(item => (string)item.Tag == "");
        await InvokeAsync(DialogButton(window, "PrimaryButton"));
        await SettledAsync(() => Ready(users) && Field(users, "_dialog") == null && !(bool)Field(users, "_actionBusy")!);
        Check(server.SubtitleWrites.TryDequeue(out var none) && none.ContainsKey("value") && none["value"] == null && Edit(Fallback) != null,
            "None stores an explicit JSON null at the same level and keeps the row");
        await InvokeAsync(FindButton(users, removeFallback));
        await SettledAsync(() => Field(users, "_dialog") is ContentDialog);
        await InvokeAsync(DialogButton(window, "PrimaryButton"));
        await SettledAsync(() => Ready(users) && Field(users, "_dialog") == null && Edit(Fallback) == null);
        Check(server.Requests.Count(call => call == "DELETE /api/v2/admin/users/2/settings/values/" + Fallback + "?scope=profile&profile_id=p2") == 1,
            "Remove returns to inheritance by deleting the exact fallback row");
    }
}
