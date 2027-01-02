using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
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
        internal bool SubtitleBatch = true, PagedSubtitles, LibraryLanguage;
        internal TaskCompletionSource? HoldSubtitleReview;
        internal readonly ConcurrentQueue<JsonObject> SubtitleWrites = new();
        private readonly JsonObject _subtitleValues = new()
        {
            [Fallback] = "es", [Forced] = true, [Language] = null, [Mode] = "auto",
        };

        internal void RestoreSubtitleFallback() => _subtitleValues[Fallback] = "es";

        private async Task<HttpResponseMessage?> SubtitlePreferencesReplyAsync(HttpRequestMessage request, string path, CancellationToken token)
        {
            const string settingsPath = "/api/v2/admin/users/2/settings/values";
            if (path == "/api/v2/admin/users/capabilities")
            {
                if (HoldSubtitleReview is { } hold) await hold.Task.WaitAsync(token);
                var caps = JsonNode.Parse(Capabilities)!.AsObject();
                caps["settings_batch"] = SubtitleBatch;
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
                      {"key":"playback.subtitle_language","persistence":"remote","introduced_in":1,"allowed_scopes":["profile","profile_library"],"value_schema":{"type":"language_tag","nullable":true},"resolution_order":["profile_library","profile","default"],"default_value":null},
                      {"key":"playback.subtitle_mode","persistence":"remote","introduced_in":1,"allowed_scopes":["profile"],"value_schema":{"type":"enum","values":[{"value":"auto"},{"value":"always"},{"value":"off"}]},"resolution_order":["profile","default"],"default_value":"auto"}
                    ]}
                    """);
            if (path == settingsPath)
            {
                var second = request.RequestUri!.Query.Contains("cursor=c2", StringComparison.Ordinal);
                var rows = _subtitleValues.Where(entry => !PagedSubtitles || (entry.Key == Language) == second).Select(entry => new JsonObject
                {
                    ["key"] = entry.Key, ["scope"] = "profile", ["profile_id"] = "p2", ["value"] = entry.Value?.DeepClone(),
                }.ToJsonString()).ToList();
                if (LibraryLanguage) rows.Add("""{"key":"playback.subtitle_language","scope":"profile_library","profile_id":"p2","library_id":"17","value":"en"}""");
                var items = string.Join(",", rows);
                return PagedSubtitles && !second
                    ? Json("{\"items\":[" + items + "],\"page\":{\"has_more\":true,\"next_cursor\":\"c2\"}}") : Items(items);
            }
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
            if (request.Method == HttpMethod.Delete && path.StartsWith(settingsPath + "/", StringComparison.Ordinal))
            {
                var key = path[(settingsPath.Length + 1)..];
                if (key == Language && request.RequestUri!.Query.Contains("scope=profile_library", StringComparison.Ordinal))
                    LibraryLanguage = false;
                else if (!_subtitleValues.Remove(key)) return new(HttpStatusCode.NotFound);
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
        string RemoveLabel(string key) => AdminUsersText.T("web.admin.users.detail.preferences.row.removeAria",
            ("setting", AppStrings.Get("settingsManifest." + key + ".label")));
        var removeFallback = RemoveLabel(Fallback);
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
        server.SubtitleBatch = false;
        var editor = await OpenEdit(Mode);
        SelectMode(editor, "always");
        await SettledAsync(() => Texts(editor).Contains(AdminUsersText.T("admin.native.users.prefs.languageFirst")));
        Check(!editor.IsPrimaryButtonEnabled, "Without batching, explicit None blocks saving Always on and explains how to set a language first");
        SelectMode(editor, "auto");
        await SettledAsync(() => editor.IsPrimaryButtonEnabled);
        Check(editor.IsPrimaryButtonEnabled, "Switching away from Always on remains available without batching");
        await CloseDialogAsync(users, "Mode without batching");
        server.SubtitleBatch = true;

        editor = await OpenEdit(Mode);
        SelectMode(editor, "always");
        await SettledAsync(() => editor.IsLoaded && Texts(editor).Contains(AppStrings.Get("settings.subtitles.chooseLanguageTitle")));
        await CaptureAsync(editor, "admin-user-subtitle-prompt.png");
        Check(Texts(editor).Contains(AppStrings.Get("settings.subtitles.chooseLanguageTitle")) && !editor.IsPrimaryButtonEnabled,
            "Always on prompts for a language and cannot save an empty choice");
        var required = ControlWithId<ComboBox>(editor, "ChooseSubtitleLanguage");
        required.SelectedItem = required.Items.OfType<ComboBoxItem>().Single(item => (string)item.Content == AppStrings.Get("web.settings.languageSelect.otherChoice"));
        var customCode = ControlWithId<TextBox>(editor, "SubtitleLanguageCode");
        customCode.Text = "yue-Hant";
        await SettledAsync(() => editor.IsPrimaryButtonEnabled);
        customCode.Text = "UnD";
        await SettledAsync(() => !editor.IsPrimaryButtonEnabled);
        Check(!editor.IsPrimaryButtonEnabled, "An undetermined language cannot satisfy the required picker");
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

        server.PagedSubtitles = true;
        await CallAsync(users, "LoadAsync", shell.CurrentRequest);
        await InvokeAsync(FindButton(users, AdminUsersText.T("admin.native.users.prefs.loadMore")));
        await SettledAsync(() => Ready(users) && Edit(Language) != null && !(bool)Field(users, "_actionBusy")!);
        var reviewCount = server.Requests.Count(call => call == "GET /api/v2/admin/users/capabilities");
        var hold = server.HoldSubtitleReview = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await InvokeAsync(Edit(Mode));
            await SettledAsync(() => server.Requests.Count(call => call == "GET /api/v2/admin/users/capabilities") > reviewCount);
            var refresh = typeof(AdminUsersPage).GetMethod("RefreshDeviceCountsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await (Task)refresh.Invoke(users, [CancellationToken.None])!;
            Check(Edit(Language) == null, "Device refresh replaced the live collection with page one during review");
        }
        finally { server.HoldSubtitleReview = null; hold.TrySetResult(); }
        await SettledAsync(() => Field(users, "_dialog") is ContentDialog { IsLoaded: true });
        editor = (ContentDialog)Field(users, "_dialog")!;
        SelectMode(editor, "always");
        Check(editor.IsPrimaryButtonEnabled && !Texts(editor).Contains(AppStrings.Get("settings.subtitles.chooseLanguageTitle")),
            "The verified second page still supplies the language despite a concurrent device refresh");
        await CloseDialogAsync(users, "Mode with a reviewed second page");
        server.PagedSubtitles = false;

        server.LibraryLanguage = true;
        await CallAsync(users, "LoadAsync", new AdminRouteRequest(AdminRoute.Users, new Dictionary<string, string>
            { ["tab"] = "preferences", ["level"] = "library.p2.17" }) { Segments = ["2"] });
        await InvokeAsync(FindButton(users, RemoveLabel(Language)));
        await SettledAsync(() => Field(users, "_dialog") is ContentDialog { IsLoaded: true });
        var reset = (ContentDialog)Field(users, "_dialog")!;
        Check(reset.PrimaryButtonText == "Use Primary's" && Texts(reset).Any(text => text.Contains(AdminLibrarySettingsRules.SavedLanguageName("pt-BR"))),
            "Removing the library override confirms the named profile language rather than the app default");
        await InvokeAsync(DialogButton(window, "PrimaryButton"));
        await SettledAsync(() => Ready(users) && Field(users, "_dialog") == null && Edit(Language) == null);
        await InvokeAsync(FindButton(users, AdminUsersText.T("admin.native.users.prefs.addSelected")));
        await SettledAsync(() => Field(users, "_dialog") is ContentDialog { IsLoaded: true });
        editor = (ContentDialog)Field(users, "_dialog")!;
        Check(ControlWithId<ComboBox>(editor, "SettingValue").SelectedItem is ComboBoxItem { Tag: "pt-BR" },
            "Adding the removed library preference starts at its inherited profile value");
        await CloseDialogAsync(users, "Inherited library preference");
        await CallAsync(users, "LoadAsync", shell.CurrentRequest);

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

        server.RestoreSubtitleFallback();
        await CallAsync(users, "LoadAsync", shell.CurrentRequest);
        foreach (var key in new[] { Forced, Language, Mode })
        {
            await InvokeAsync(FindButton(users, RemoveLabel(key)));
            await SettledAsync(() => Field(users, "_dialog") is ContentDialog { IsLoaded: true });
            await InvokeAsync(DialogButton(window, "PrimaryButton"));
            await SettledAsync(() => Ready(users) && Field(users, "_dialog") == null && Edit(key) == null);
        }
        Check(HasNote() && Edit(Fallback)?.IsEnabled == false && FindButton(users, removeFallback)?.IsEnabled == true,
            "After removing the other overrides, the fallback-only row still explains why it is disabled");
    }
}
