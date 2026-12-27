using System.Reflection;
using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Core.Services.Admin.Users;
using SiloPlayer.Views.Admin;

internal static partial class AdminUsersNativeFixture
{
    internal sealed partial class Server
    {
        /// <summary>A server with live stream limits: its accounts and groups carry the three members. Off is an older server.</summary>
        internal bool LiveLimits;
        internal int LiveVideoLimit = 5;
        internal bool TimeoutLiveProbe;

        private void AddLiveLimits(JsonObject target)
        {
            target["conditional_live_streams"] = 3; target["reserved_live_streams"] = 2; target["live_stream_priority"] = 80;
            var effective = target["effective_policy"]!.AsObject();
            effective["conditional_live_streams"] = 3; effective["max_transcodes"] = LiveVideoLimit;
        }

        private string RichGroups() => LiveLimits
            ? """{"id":"g1","name":"Family","max_streams":3,"conditional_live_streams":2},{"id":"g2","name":"Guests","max_streams":1,"conditional_live_streams":0}"""
            : """{"id":"g1","name":"Family"},{"id":"g2","name":"Guests"}""";
    }

    /// <summary>
    /// Live stream limits on the account's Playback card, its edit form and the Create user form: left out against an older server, grouped under Streams with
    /// the total they count toward, and a save that sends only the limits that changed.
    /// </summary>
    private static async Task LiveStreamLimitsAsync(Window window, AdminUsersPage users, Server server, FrameworkElement body,
        Func<string?, string, Task> show, Func<string, int, int, Task> shot)
    {
        async Task Width(int width)
        {
            Resize(window, width, 900);
            await SettledAsync(() => Math.Abs((window.Content.XamlRoot?.Size.Width ?? 0) - width) < 2);
            await Task.Delay(400);
        }
        // The page keeps what it read for half a minute: a changed server is read again from the start.
        async Task Reopen(string? id, string tab)
        {
            typeof(AdminUsersPage).GetMethod("Clear", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(users, null);
            await show(id, tab);
        }
        string[] CardTexts() => Descendants(Descendants(body).OfType<Border>().First(card => AutomationProperties.GetAutomationId(card) == "UsersAccessPlayback"))
            .OfType<TextBlock>().Select(text => text.Text).ToArray();
        async Task<ContentDialog> OpenAsync(string button)
        {
            await InvokeAsync(FindButton(users, button));
            await SettledAsync(() => Field(users, "_dialog") is ContentDialog);
            var shown = (ContentDialog)Field(users, "_dialog")!;
            await Task.Delay(400);
            return shown;
        }
        T? Maybe<T>(ContentDialog dialog, string id) where T : FrameworkElement => Descendants((DependencyObject)dialog.Content).OfType<T>().FirstOrDefault(element => AutomationProperties.GetAutomationId(element) == id);
        T Control<T>(ContentDialog dialog, string id) where T : FrameworkElement => Maybe<T>(dialog, id) ?? throw new InvalidOperationException("Missing control " + id);

        var writesBeforeLive = server.Writes;
        await Width(1440);
        await Reopen("2", "access");
        var older = CardTexts();
        Check(older.Contains("Streams") && older.Contains("Total streams") && older.Contains("Quality and bitrate"), "Playback groups its rows under Streams and Quality and bitrate on every server");
        Check(!older.Contains("Live stream sources") && !older.Contains("Standard live streams") && !older.Contains("Reserved live streams") && !older.Contains("Live stream priority"),
            "an account without live stream limits shows none of them");
        var olderDialog = await OpenAsync("Edit Playback & streaming");
        Check(Maybe<ComboBox>(olderDialog, "AccessStandardLiveValue") == null && Maybe<TextBox>(olderDialog, "AccessReservedLiveValue") == null && Maybe<TextBox>(olderDialog, "AccessLivePriorityValue") == null,
            "the edit form offers no live stream limit for an older server");
        olderDialog.Hide();
        await SettledAsync(() => Field(users, "_dialog") == null && !(bool)Field(users, "_actionBusy")!);

        server.LiveLimits = true;
        foreach (var limit in new[] { 0, 5 })
        {
            server.LiveVideoLimit = limit; server.Version++;
            await Reopen("2", "overview");
            var label = AdminUsersText.T("web.admin.users.detail.overview.stats.transcodesNow") + ": ";
            var total = AdminUsersText.T("web.admin.users.detail.common.statTotal", ("total", "3"));
            Check(Descendants(body).OfType<Border>().Select(tile => AutomationProperties.GetName(tile))
                .Any(name => name.StartsWith(label, StringComparison.Ordinal) && name.EndsWith(" " + total, StringComparison.Ordinal)),
                "Overview caps a video limit of " + limit + " at the total of 3");
        }
        await Reopen("2", "access");
        var texts = CardTexts();
        string[] order = ["Streams", "Total streams", "Live stream sources", "Standard live streams", "Reserved live streams", "Live stream priority", "Video transcoding",
            "Audio-only transcoding", "Quality and bitrate", "Max quality", "Bitrate cap, remote", "Bitrate cap, local"];
        var places = order.Select(label => Array.IndexOf(texts, label)).ToArray();
        Check(places.All(place => place >= 0) && places.SequenceEqual(places.Order()), "Playback orders its rows as the official card does (found: " + string.Join(" / ", texts) + ")");
        Check(texts.Contains("Up to 3 at a time") && !texts.Contains("Up to 5 at a time"), "video transcoding never shows more than the total of streams");
        await shot("admin-users-stream-limits", 1440, 900);
        await shot("admin-users-stream-limits", 560, 900);
        await Width(1440);

        while (server.AccountBodies.TryDequeue(out _)) { }
        var dialog = await OpenAsync("Edit Playback & streaming");
        var mode = Control<ComboBox>(dialog, "AccessStandardLiveValue");
        var count = Control<TextBox>(dialog, "AccessStandardLiveValueCount");
        var reserved = Control<TextBox>(dialog, "AccessReservedLiveValue");
        var priority = Control<TextBox>(dialog, "AccessLivePriorityValue");
        var priorityRow = Control<Border>(dialog, "AccessLivePriorityRow");
        Check((mode.SelectedItem as ComboBoxItem)?.Content as string == "Up to" && count.Text == "3" && reserved.Text == "2" && priority.Text == "80", "the edit form starts from the account's own live limits");
        reserved.Text = "0"; mode.SelectedIndex = 0;
        await SettledAsync(() => priorityRow.Visibility == Visibility.Collapsed);
        Check(count.Visibility == Visibility.Collapsed, "Not allowed needs no number, and with no live stream of either kind there is no priority to set");
        reserved.Text = "";
        await Task.Delay(200);
        Check(reserved.Text == "" && priorityRow.Visibility == Visibility.Collapsed, "a box can be emptied while typing; the last number stays");
        reserved.Text = "4";
        await SettledAsync(() => priorityRow.Visibility == Visibility.Visible);
        priority.Text = "101";
        await SettledAsync(() => priority.Text == "100");
        priority.Text = "90";
        await InvokeAsync(FindDialogButton(dialog, "AccessVideoCustom"));
        var note = Control<TextBlock>(dialog, "AccessVideoNote");
        await SettledAsync(() => note.Visibility == Visibility.Visible);
        Check(note.Text == "Total streams is 3, so no more than that can play." && ((TextBlock)Control<Button>(dialog, "AccessVideoDefault").Content).Text.EndsWith("Up to 3 at a time", StringComparison.Ordinal),
            "a video limit above the total says so, and Default says what it comes to");
        // Picking Custom has to bring its controls on screen: a visibility flag alone does not show that the row made room for them.
        await InvokeAsync(FindDialogButton(dialog, "AccessAudioCustom"));
        await Task.Delay(400);
        var picker = Control<ComboBox>(dialog, "AccessVideoValue");
        var maximum = Control<TextBox>(dialog, "AccessVideoMax");
        var audio = Control<ComboBox>(dialog, "AccessAudioValue");
        Check(picker.ActualWidth > 0 && picker.ActualHeight > 0 && maximum.ActualWidth > 0 && note.ActualHeight > 0 && audio.ActualWidth > 0 && audio.ActualHeight > 0,
            $"a row picked Custom shows its controls (video {picker.ActualWidth:0}x{picker.ActualHeight:0}, number {maximum.ActualWidth:0}, note {note.ActualHeight:0}, audio {audio.ActualWidth:0}x{audio.ActualHeight:0})");
        await InvokeAsync(FindDialogButton(dialog, "AccessAudioDefault"));
        mode.SelectedIndex = 2;
        await SettledAsync(() => count.Visibility == Visibility.Visible);
        count.Text = "2";
        await Task.Delay(200);
        await CheckDialogFieldsInsideAsync(window, dialog, "Playback with live stream limits");
        await CapturePasswordDialogAsync(window, dialog, "admin-users-stream-limits-edit");
        await InvokeAsync(FindDialogButton(dialog, "AccessVideoDefault"));
        mode.SelectedIndex = 1;
        await Task.Delay(200);
        await SettledAsync(() => dialog.IsPrimaryButtonEnabled);
        await InvokeAsync(DialogButton(window, "PrimaryButton"));
        await SettledAsync(() => Ready(users) && Field(users, "_dialog") == null);
        Check(server.AccountBodies.TryDequeue(out var saved) && saved.Count == 3 && saved["conditional_live_streams"]!.GetValue<long>() == -1
            && saved["reserved_live_streams"]!.GetValue<long>() == 4 && saved["live_stream_priority"]!.GetValue<long>() == 90,
            "Playback sends only the three live limits that changed (sent " + saved?.ToJsonString() + ")");

        server.LiveLimits = false; server.Version++;
        server.Target["conditional_live_streams"] = "invalid";
        server.Target["reserved_live_streams"] = null;
        server.Target["live_stream_priority"] = 101;
        await Reopen("2", "access");
        var malformed = await OpenAsync("Edit Playback & streaming");
        Check(Maybe<Border>(malformed, "AccessLiveStreams") == null, "malformed limits do not seed editable defaults");
        Control<TextBox>(malformed, "AccessStreamsValue").Text = "2";
        await SettledAsync(() => malformed.IsPrimaryButtonEnabled);
        await InvokeAsync(DialogButton(window, "PrimaryButton"));
        await SettledAsync(() => Ready(users) && Field(users, "_dialog") == null);
        Check(server.AccountBodies.TryDequeue(out var unrelated) && unrelated.Count == 1 && unrelated.Count("max_streams") == 2,
            "an unrelated Playback edit cannot replace malformed live limits");
        server.Target.Remove("max_streams");
        server.LiveLimits = true; server.Version++;

        await Reopen(null, "users");
        var create = await OpenAsync("Add User");
        await SettledAsync(() => Texts(create).Any(text => text.StartsWith("At least 12 characters.", StringComparison.Ordinal)));
        await InvokeAsync(FindDialogButton(create, "CreateUserTab_limits"));
        Control<Border>(create, "CreateUserLiveStreams");
        Control<ToggleSwitch>(create, "CreateUser_standardLiveOverride").IsOn = true;
        Control<ToggleSwitch>(create, "CreateUser_maxStreamsOverride").IsOn = true;
        Control<TextBox>(create, "CreateUser_maxStreams").Text = "2";
        Control<ToggleSwitch>(create, "CreateUser_maxTranscodesOverride").IsOn = true;
        Control<TextBox>(create, "CreateUser_maxTranscodes").Text = "5";
        await SettledAsync(() => Texts(create).Contains("Total streams is 2, so no more than that can play."));
        var standard = Control<ComboBox>(create, "CreateUser_standardLiveValue");
        standard.SelectedIndex = 2;
        await Task.Delay(200);
        var limits = Texts(create);
        Check(limits.Contains("Total streams") && limits.Contains("Live stream sources") && limits.Contains("Standard live streams") && limits.Contains("Video transcoding streams")
            && !limits.Contains("Reserved live streams") && !limits.Contains("Live stream priority"), "Create user offers the total and the standard live streams, without a reserved count or priority");
        await CheckDialogFieldsInsideAsync(window, create, "Create user with live stream limits");
        await CapturePasswordDialogAsync(window, create, "admin-create-user-limits");
        await InvokeAsync(FindDialogButton(create, "CreateUserTab_account"));
        Control<TextBox>(create, "CreateUserUsername").Text = "fixture-live-user";
        Control<TextBox>(create, "CreateUserEmail").Text = "fixture-live-user@example.test";
        Control<PasswordBox>(create, "CreateUserPassword").Password = "Synthetic-Fixture-Password-1!";
        while (server.CreatedBodies.TryDequeue(out _)) { }
        await SettledAsync(() => create.IsPrimaryButtonEnabled);
        await InvokeAsync(DialogButton(window, "PrimaryButton"));
        await SettledAsync(() => Field(users, "_dialog") == null && Ready(users));
        Check(server.CreatedBodies.TryDequeue(out var createdText), "Save sends one create request");
        var created = JsonNode.Parse(createdText!)!.AsObject();
        Check(created["conditional_live_streams"]!.GetValue<long>() == 1 && created["max_streams"]!.GetValue<long>() == 2 && !created.ContainsKey("reserved_live_streams") && !created.ContainsKey("live_stream_priority"),
            "Create user sends the standard live streams it overrode (sent " + createdText + ")");

        // The rest of the fixture runs against the older server again.
        server.LiveLimits = false; server.Version++;
        foreach (var key in new[] { "conditional_live_streams", "reserved_live_streams", "live_stream_priority" }) server.Target.Remove(key);
        Check(server.Writes == writesBeforeLive + 2, "each Playback save writes exactly once");
        server.Writes = writesBeforeLive;
        server.TimeoutLiveProbe = true;
        await Reopen(null, "users");
        var fallback = await OpenAsync("Add User");
        await InvokeAsync(FindDialogButton(fallback, "CreateUserTab_limits"));
        Check(Maybe<Border>(fallback, "CreateUserLiveStreams") == null && !server.TimeoutLiveProbe,
            "a request-local policy defaults timeout opens Create user without live controls");
        fallback.Hide();
        await SettledAsync(() => Field(users, "_dialog") == null && !(bool)Field(users, "_actionBusy")!);
        await Reopen(null, "users");
    }
}
