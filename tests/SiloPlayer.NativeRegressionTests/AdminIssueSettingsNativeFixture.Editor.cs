using System.Net;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Services;
using SiloPlayer.Views.Admin;

internal static partial class AdminIssueSettingsNativeFixture
{
    private const string DummyApiKey = "DUMMY-NATIVE-KEY";
    private const string DummySchemaSecret = "DUMMY-NATIVE-PLUGIN-SECRET";
    private const string EditorId = "IssuesEditorDialog";
    private const string SchemaPrefix = "PluginConfigField_tracker_";
    private const string TrackerKinds = """
        {"items":[{"plugin_id":"tracker-plugin","capability_id":"issue-tracker","display_name":"Ticket Server",
        "description":"Tracks issues","api_key_optional":false,"base_url_optional":false,"matches_reporters_by_email":true,
        "connection_schema":{"key":"tracker","title":"Tracker settings","description":"","required":true,
        "json_schema":"{\"type\":\"object\",\"required\":[\"project\",\"required_secret\"],\"properties\":{\"project\":{\"type\":\"string\",\"title\":\"Project name\"},\"port\":{\"type\":\"integer\",\"title\":\"Port\"},\"required_secret\":{\"type\":\"string\",\"writeOnly\":true,\"title\":\"Required credential\"},\"optional_secret\":{\"type\":\"string\",\"writeOnly\":true,\"title\":\"Optional credential\"}}}"}},
        {"plugin_id":"other-plugin","capability_id":"issue-tracker","display_name":"Secondary kind","description":"",
        "api_key_optional":true,"base_url_optional":true,"matches_reporters_by_email":false,"connection_schema":null},
        {"plugin_id":"relay-plugin","capability_id":"issue-tracker","display_name":"Relaying tracker","description":"Exchanges messages",
        "api_key_optional":true,"base_url_optional":true,"matches_reporters_by_email":false,"relays_messages":true,"categories":["video","subtitles"],"connection_schema":null}]}
        """;

    private sealed partial class Server
    {
        public string? EditTag;
        public bool PrimaryOptionalSecret = true, Created, WriteKeptSecrets, WriteClearedSecret, WriteBorrowed;
        public bool WriteReplacedSecrets, HiddenEditErrors;
        public TaskCompletionSource? CreationGate;
        public int EditStatus = 200;

        private async Task<HttpResponseMessage?> TrackerEditorResponseAsync(HttpRequestMessage request, string path, CancellationToken ct)
        {
            const string integrations = "/api/v2/admin/request-integrations";
            switch (path)
            {
                case "/api/v2/admin/plugins/installations":
                    return Json("""
                        {"items":[
                          {"id":"101","plugin_id":"tracker-plugin","version":"1.0.0","source_kind":"silo","runtime":{"state":"running"},"signature":{"state":"verified"}},
                          {"id":"102","plugin_id":"other-plugin","version":"1.0.0","source_kind":"silo","runtime":{"state":"running"},"signature":{"state":"verified"}}
                        ],"page":{"has_more":false}}
                        """);
                case integrations:
                    return Json("""{"items":[{"id":"request-1"},{"id":"request-2"}],"page":{"has_more":false}}""");
                case integrations + "/request-1":
                case integrations + "/request-2":
                    var matching = path.EndsWith("1", StringComparison.Ordinal);
                    var answer = Json(matching
                        ? """{"id":"request-1","name":"Matching request server","installation_id":"101"}"""
                        : """{"id":"request-2","name":"Other request server","installation_id":"102"}""");
                    answer.Headers.ETag = new("\"request-reviewed\"");
                    return answer;
            }
            var creating = path == Trackers && request.Method == HttpMethod.Post;
            var editing = path == Trackers + "/primary" && request.Method == HttpMethod.Patch;
            if (!creating && !editing) return null;
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var root = body.RootElement;
            if (creating)
            {
                WriteBorrowed = !root.TryGetProperty("api_key", out _) && !root.TryGetProperty("base_url", out _) &&
                    root.GetProperty("request_integration_id").GetString() == "request-1" &&
                    root.GetProperty("plugin_id").GetString() == "tracker-plugin" &&
                    root.GetProperty("capability_id").GetString() == "issue-tracker" &&
                    root.GetProperty("config").GetProperty("port").GetInt32() == 8080;
                if (CreationGate is { } gate) await gate.Task.WaitAsync(ct);
                Created = true;
                return Json(JsonSerializer.Serialize(Connection("created", "New Tracker", "tracker-plugin", true, true)), HttpStatusCode.Created);
            }
            EditTag = request.Headers.IfMatch.SingleOrDefault()?.ToString();
            if (EditStatus == 412)
            {
                PrimaryTag = "\"primary-latest\"";
                return Problem(412, "Tracker changed.");
            }
            if (EditStatus == 422)
            {
                var rejected = Json(HiddenEditErrors ? """
                    {"type":"validation_failed","detail":"Tracker validation failed.","errors":[
                      {"location":"body.config","code":"invalid","detail":"Tracker config is invalid."},
                      {"location":"body.config.unknown","code":"invalid","detail":"Unknown config field."},
                      {"location":"body.match_by_email","code":"invalid","detail":"Email matching was refused."},
                      {"location":"body.base_url","code":"invalid","detail":"Borrowed URL is invalid."}]}
                    """ : """
                    {"type":"validation_failed","detail":"Tracker validation failed.","errors":[
                      {"location":"body.config.project","code":"invalid","detail":"Project does not exist."},
                      {"location":"body","code":"invalid","detail":"Check the tracker settings."}]}
                    """, HttpStatusCode.UnprocessableEntity);
                rejected.Content.Headers.ContentType = new("application/problem+json");
                return rejected;
            }
            WriteKeptSecrets = !root.TryGetProperty("api_key", out _) && !root.TryGetProperty("config", out _);
            WriteReplacedSecrets = root.TryGetProperty("api_key", out var key) && key.GetString() == DummyApiKey &&
                root.TryGetProperty("config", out var config) && config.TryGetProperty("optional_secret", out var replacement) &&
                replacement.GetString() == DummySchemaSecret;
            WriteClearedSecret = root.TryGetProperty("clear_secrets", out var secrets) && secrets.EnumerateArray()
                .Select(secret => secret.GetString()).SequenceEqual(["optional_secret"]);
            if (WriteClearedSecret) PrimaryOptionalSecret = false;
            return Json(JsonSerializer.Serialize(Connection("primary", "Home Tracker", "tracker-plugin", true, true, PrimaryTag, PrimaryOptionalSecret)));
        }
    }

    private static async Task RunTrackerEditorAsync(Window window, Grid host, AdminIssueSettingsPage page, ToastContainer toasts,
        Server server, AccessibilityService accessibility)
    {
        ContentDialog? Current() => Dialog(host, EditorId);
        async Task<ContentDialog> Open(string action)
        {
            await Until(() => Find<Button>(page, action) is { IsLoaded: true, IsEnabled: true }, action + " available");
            Click(page, action);
            await Until(() => Current() is { IsLoaded: true }, "tracker editor opened");
            return Current()!;
        }
        async Task Closed() => await Until(() => Current() == null && !page.RequiresLeaveConfirmation, "tracker editor released");
        async Task Capture(ContentDialog dialog, string state, bool bottom = false)
        {
            foreach (var width in Widths)
            {
                await ResizeAsync(window, host, width);
                var scroll = Find<ScrollViewer>(dialog, "IssuesEditorScroll")!;
                scroll.ChangeView(null, bottom ? scroll.ScrollableHeight : 0, null, true);
                await Task.Delay(100);
                Check(scroll.ScrollableWidth == 0 && !Visuals(scroll).Contains(DialogButton(dialog, dialog.PrimaryButtonText)) &&
                    !Visuals(scroll).Contains(DialogButton(dialog, "Cancel")), $"{state} editor at {width} keeps its footer outside vertical scroll");
                await CaptureAsync(dialog, $"issues-editor-{state}-{width}.png");
            }
        }
        static TextBox TextField(ContentDialog dialog, string id) => Find<TextBox>(dialog, id)!;
        static PasswordBox Secret(ContentDialog dialog, string id) => Find<PasswordBox>(dialog, id)!;
        static void Choose(ComboBox combo, int index) => combo.SelectedIndex = index;

        var add = await Open("IssuesAddTracker");
        var request = Find<ComboBox>(add, "IssuesEditorRequestServer")!;
        await Until(() => request.Items.Count == 2 && Shown(add, "IssuesEditorRequestServer"), "same-plugin borrowing list");
        Check(add.Title?.ToString() == "Add issue tracker" && !add.IsPrimaryButtonEnabled &&
            request.Items.OfType<ComboBoxItem>().Any(item => item.Tag as string == "request-1") &&
            !request.Items.OfType<ComboBoxItem>().Any(item => item.Tag as string == "request-2"),
            "Add starts on the first kind, requires its fields, and lists only same-plugin request servers");
        await Capture(add, "add");
        var kind = Find<ComboBox>(add, "IssuesEditorKind")!;
        TextField(add, "IssuesEditorName").Text = "New Tracker";
        TextField(add, "IssuesEditorUrl").Text = "https://staged.fixture.invalid";
        Secret(add, "IssuesEditorApiKey").Password = DummyApiKey;
        TextField(add, SchemaPrefix + "project").Text = "Discarded";
        Choose(request, 1);
        Choose(kind, 1);
        await Until(() => request.Items.OfType<ComboBoxItem>().Any(item => item.Tag as string == "request-2"), "kind switch refreshed borrowing choices");
        await Until(() => TextField(add, "IssuesEditorName").Text == "New Tracker" &&
            TextField(add, "IssuesEditorUrl").Text.Length == 0 && Secret(add, "IssuesEditorApiKey").Password.Length == 0,
            "kind switch retains the name and clears the URL and key");
        await Until(() => request.SelectedItem is ComboBoxItem { Tag: "" } &&
            !Shown(add, SchemaPrefix + "project") && !Shown(add, "IssuesEditorMatchByEmail") && add.IsPrimaryButtonEnabled,
            "kind switch renders the reset picker, hidden fields and enabled Save");
        Check(true, "changing kind clears URL, key, request choice and plugin fields and retains the name");
        await Capture(add, "kind-change");
        Check(!Shown(add, "IssuesEditorRelayComments") && !Shown(add, "IssuesEditorShowTrackerMessages") && !HasText(add, "This tracker takes"),
            "a kind that does not relay messages has no sharing switches and no categories note");
        Choose(kind, 2);
        await Until(() => Shown(add, "IssuesEditorRelayComments") && Shown(add, "IssuesEditorShowTrackerMessages"), "the relaying kind shows its two sharing switches");
        Check(HasText(add, "Share comments with the tracker") && HasText(add, "Show the tracker's messages to reporters") &&
            HasText(add, "Also send the tracker reporters' comments, the words of reports that join an issue it already has, and your replies to all reporters. Replies to one reporter stay here. Reporters are told where they write.") &&
            HasText(add, "Reporters see the messages the tracker wrote for them, as a reply from the administrators. You always see every message.") &&
            HasText(add, "This tracker takes Video, Subtitles issues. Other issues stay on this server.") &&
            !Find<ToggleSwitch>(add, "IssuesEditorRelayComments")!.IsOn,
            "a kind that relays messages shows both switches off, their descriptions and the categories it takes");
        Find<ToggleSwitch>(add, "IssuesEditorRelayComments")!.IsOn = true;
        await Capture(add, "relays-messages", bottom: true);
        Choose(kind, 0);
        await Until(() => !Shown(add, "IssuesEditorRelayComments"), "the sharing switches leave with the kind");
        Choose(kind, 0);
        Choose(request, 1);
        TextField(add, SchemaPrefix + "project").Text = "Native project";
        TextField(add, SchemaPrefix + "port").Text = "8080";
        var typed = Secret(add, SchemaPrefix + "required_secret");
        typed.Password = DummySchemaSecret;
        await Until(() => add.IsPrimaryButtonEnabled, "valid borrowed connection enables Save");
        Check(typed.PasswordRevealMode == PasswordRevealMode.Hidden && add.IsPrimaryButtonEnabled &&
            !Shown(add, "IssuesEditorUrl") && !Shown(add, "IssuesEditorApiKey"), "borrowing hides manual connection fields and plugin credentials remain masked");
        await Capture(add, "borrowing");
        await Capture(add, "masked", bottom: true);
        var settingsReads = server.Requests.Count(line => line == "GET " + Settings);
        var creation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.CreationGate = creation;
        try
        {
            Invoke(DialogButton(add, "Save"));
            await Until(() => add.PrimaryButtonText == "Saving…" && !add.IsPrimaryButtonEnabled, "editor saving disables its submit button");
            await Capture(add, "saving");
        }
        finally { creation.TrySetResult(); server.CreationGate = null; }
        await Closed();
        Check(server.WriteBorrowed && Shown(page, "IssuesTracker_created") && HasText(toasts, "Tracker saved"),
            "creation submits typed settings with the request connection and refreshes the list");
        Check(server.Requests.Count(line => line == "GET " + Settings) > settingsReads &&
            Find<ComboBox>(page, "IssuesDestination")!.Items.OfType<ComboBoxItem>().Any(item => item.Tag as string == "created"),
            "creation refreshes General settings and offers the new tracker as a destination");

        var edit = await Open("IssuesEdit_primary");
        var required = Secret(edit, SchemaPrefix + "required_secret");
        Check(edit.Title?.ToString() == "Edit issue tracker" && Find<ComboBox>(edit, "IssuesEditorKind")?.IsEnabled == false &&
            edit.IsPrimaryButtonEnabled && Secret(edit, "IssuesEditorApiKey").PlaceholderText == "Stored" &&
            required.Password.Length == 0 && required.PasswordRevealMode == PasswordRevealMode.Hidden && required.PlaceholderText.Length > 0 &&
            Find<Button>(edit, "PluginConfigClear_tracker_required_secret") == null,
            "Edit fixes the kind and leaves saved credentials blank, with no clear action for a required secret");
        await Capture(edit, "edit");
        await Capture(edit, "saved-secrets", bottom: true);
        settingsReads = server.Requests.Count(line => line == "GET " + Settings);
        var trackerReads = server.Requests.Count(line => line == "GET " + Trackers);
        Invoke(DialogButton(edit, "Save"));
        await Closed();
        Check(server.WriteKeptSecrets && !server.WriteClearedSecret && server.EditTag == "\"primary-listed\"",
            "a save that keeps credentials sends no secret settings and uses the validator from when the editor opened");
        Check(server.Requests.Count(line => line == "GET " + Settings) > settingsReads &&
            server.Requests.Count(line => line == "GET " + Trackers) > trackerReads,
            "editing refreshes both the tracker list and General settings");

        edit = await Open("IssuesEdit_primary");
        Secret(edit, "IssuesEditorApiKey").Password = DummyApiKey;
        Secret(edit, SchemaPrefix + "optional_secret").Password = DummySchemaSecret;
        await Capture(edit, "replace-secret", bottom: true);
        Invoke(DialogButton(edit, "Save"));
        await Closed();
        Check(server.WriteReplacedSecrets && !server.WriteClearedSecret, "typing replacements updates both credentials without a clear");

        edit = await Open("IssuesEdit_primary");
        Click(edit, "PluginConfigClear_tracker_optional_secret");
        await Capture(edit, "clear-secret", bottom: true);
        Invoke(DialogButton(edit, "Save"));
        await Closed();
        Check(server.WriteKeptSecrets && server.WriteClearedSecret && !server.PrimaryOptionalSecret,
            "clearing an optional credential sends only the named clear");

        edit = await Open("IssuesEdit_primary");
        server.EditStatus = 422;
        TextField(edit, SchemaPrefix + "project").Text = "Invalid project";
        Invoke(DialogButton(edit, "Save"));
        await Until(() => HasText(edit, "Check the tracker settings.") && HasText(edit, "Project does not exist."), "tracker form and field errors");
        Check(TextField(edit, SchemaPrefix + "project").Text == "Invalid project", "validation errors retain the draft");
        await Capture(edit, "form-error");
        await Capture(edit, "field-error", bottom: true);

        request = Find<ComboBox>(edit, "IssuesEditorRequestServer")!;
        await Until(() => request.Items.Count == 2, "edit borrowing options");
        Choose(request, 1);
        await Until(() => !Shown(edit, "IssuesEditorUrl"), "borrowed URL field is hidden");
        server.HiddenEditErrors = true;
        Invoke(DialogButton(edit, "Save"));
        var formError = Find<TextBlock>(edit, "IssuesEditorFormError")!;
        await Until(() => formError.Visibility == Visibility.Visible &&
            formError.Text.Contains("Tracker config is invalid.", StringComparison.Ordinal) &&
            formError.Text.Contains("Unknown config field.", StringComparison.Ordinal) &&
            formError.Text.Contains("Email matching was refused.", StringComparison.Ordinal) &&
            formError.Text.Contains("Borrowed URL is invalid.", StringComparison.Ordinal), "unmapped errors shown at the form level");
        server.HiddenEditErrors = false;
        Choose(request, 0);

        server.EditStatus = 412;
        Invoke(DialogButton(edit, "Save"));
        await Until(() => Shown(edit, "IssuesEditorReload") && !edit.IsPrimaryButtonEnabled &&
            page.Controller?.State.Trackers.Any(row => row.Id == "primary" && row.ETag == "\"primary-latest\"") == true,
            "tracker conflict and latest server version read");
        Check(server.EditTag == "\"primary-listed\"" && TextField(edit, SchemaPrefix + "project").Text == "Invalid project",
            "a stale validator shows the conflict and keeps the current editor values");
        await Capture(edit, "conflict");
        Click(edit, "IssuesEditorReload");
        await Closed();
        edit = await Open("IssuesEdit_primary");
        Check(TextField(edit, SchemaPrefix + "project").Text == "Current", "Reload closes the stale editor and a fresh editor reads the stored values");
        server.EditStatus = 200;
        foreach (var scale in new[] { "large", "x-large" })
        {
            accessibility.Apply(scale, "default", false, edit);
            await Capture(edit, scale, bottom: true);
        }
        accessibility.Apply("default", "default", false, edit);
        Invoke(DialogButton(edit, "Save"));
        await Closed();
        Check(server.EditTag == "\"primary-latest\"", "the reopened editor saves with the newly reviewed validator");

        var unavailable = await Open("IssuesEdit_secondary");
        Check(HasText(unavailable, "The plugin removed-plugin isn't enabled, so its settings can't be shown.") &&
            unavailable.IsPrimaryButtonEnabled && !Shown(unavailable, "IssuesEditorRequestServer"),
            "a missing plugin leaves edits to the connection name and enabled setting available");
        await Capture(unavailable, "missing-kind");
        Invoke(DialogButton(unavailable, "Cancel"));
        await Closed();

        server.PrimaryTag = "\"primary-listed\"";
        server.Created = false;
        var controller = page.Controller!;
        await controller.RefreshConnectionsAsync(controller.State.Owner!);
        await Until(() => !Shown(page, "IssuesTracker_created") && Find<Button>(page, "IssuesTest_primary")?.IsEnabled == true,
            "original settings fixture rows restored");
    }
}
