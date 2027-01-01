using System.Text.Json.Nodes;
using Microsoft.UI.Xaml.Automation;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services.Admin.Users;
using static SiloPlayer.Views.Admin.AdminUsersUi;

namespace SiloPlayer.Views.Admin;

public sealed partial class AdminUsersPage
{
    private static string SyncText(string key, string fallback) => AppStrings.Get(key, fallback: fallback);

    private async Task ReadAdminAppDevicesAsync(long generation, string root)
    {
        if (!Feature("app_keys")) return;
        _ = ReadAppKeyHintAsync(generation);
        await Task.WhenAll(
            DocumentAsync("app-keys", root + "/keys", generation),
            DocumentAsync("device-preapprovals", root + "/device-preapprovals", generation));
    }

    private long _pendingKeyHint;
    private async Task ReadAppKeyHintAsync(long generation)
    {
        const string key = "app-key-capability";
        if (IsFresh(key)) return;
        _pendingKeyHint = generation;
        EvictRead(_data, key);
        JsonObject? capability = null;
        try { capability = (await _workspace.AppKeyCapabilityAsync(generation, _api)).Body; }
        catch (Exception) { /* The devices card offers a retry. */ }
        if (!CanPublish(generation)) return;
        _pendingKeyHint = 0;
        if (capability != null)
        {
            _documents[key] = capability;
            _data.Fresh[key] = Environment.TickCount64;
        }
        if (!_loading) RenderAt();
    }

    private FrameworkElement AdminAppDevicesCard()
    {
        var user = _review!.User;
        var root = AdminUsersApi.UserPath(user.Text("id"));
        var keys = Document("app-keys");
        var approvals = Document("device-preapprovals");
        var panel = new StackPanel { Spacing = 12 };
        var capability = Document("app-key-capability");
        if (capability == null && _pendingKeyHint != _generation)
            panel.Children.Add(Failure("app-key-capability", "Couldn't check whether Silo app sign-in is available.", Action("Retry", () => LoadAsync(_location))));
        else if (capability.Text("state") == "disabled")
            panel.Children.Add(Text(SyncText("web.settings.appKeys.off", "Silo app sign-in is off. You can still remove devices.")));
        else if (capability.Text("state") == "not_configured")
            panel.Children.Add(Text(SyncText("web.settings.appKeys.unavailable", "Silo app sign-in is unavailable. You can still remove devices.")));
        var notices = panel.Children.Count;
        if (keys == null || approvals == null)
            panel.Children.Add(Failure(keys == null ? "app-keys" : "device-preapprovals", "Couldn't load all Silo app devices.", Action("Retry", () => LoadAsync(_location))));
        if (keys?["person_key"] is JsonObject person)
            panel.Children.Add(ListRow(null, "Account key", AdminKeyDetails(person), Manage ? DeviceAction("Revoke account key",
                "Revoke the account key and the devices waiting for its approval? Active devices keep their own keys.",
                AdminUsersOperation.RemovePersonKey, null, root + "/keys", keys) : null));
        var devices = (keys?["devices"] as JsonArray ?? []).OfType<JsonObject>();
        foreach (var key in devices)
        {
            var name = key.Text("name");
            var pending = key.Text("status") == "pending";
            var details = new[] { key.Text("kind") == "app" ? SyncText("web.settings.appKeys.row.kindApp", "App") : "Device",
                key.Text("platform"), pending ? "Waiting for approval" : "", key.Text("allowed_by") is { Length: > 0 } by ? $"Allowed by {by}" : "",
                AdminKeyDetails(key), key.Text("last_used_at") is { Length: > 0 } used ? $"Last signed in {DateTimeShort(used)}" : "" };
            panel.Children.Add(ListRow(null, name, string.Join(" · ", details.Where(value => value.Length > 0)), Manage ? DeviceAction(
                pending ? "Deny" : "Remove", pending ? $"Deny {name}'s sign-in request?" : $"Remove {name}'s key and end its signed-in sessions?",
                pending ? AdminUsersOperation.DenyAppDevice : AdminUsersOperation.RemoveAppDevice, key.Text("id"), root + "/keys", keys!) : null));
        }
        foreach (var approval in approvals.Items().OfType<JsonObject>())
        {
            var name = approval.Text("device_name");
            panel.Children.Add(ListRow(null, name, $"Approved in advance · Expires {DateTimeShort(approval.Text("expires_at"))}", Manage ?
                DeviceAction("Withdraw", $"Withdraw {name}'s advance sign-in approval?", AdminUsersOperation.WithdrawDeviceApproval,
                    approval.Text("id"), root + "/device-preapprovals", approvals!) : null));
        }
        if (panel.Children.Count == notices) panel.Children.Add(Empty("No Silo app devices or connected apps."));
        return DetailCard(SyncText("web.settings.appKeys.title", "Silo app devices"), null, null, Body(panel), null, "AdminSiloAppDevices");
    }

    private static string AdminKeyDetails(JsonObject key)
    {
        var enrollment = key.Text("enrolled_at");
        return string.Join(" · ", new[] { enrollment.Length == 0 ? "" : $"Added {DateTimeShort(enrollment)}", key.Text("enrolled_ip_address"),
            key.Flag("identity_gone") ? "Sign-in provider disconnected" : key.Flag("provider_bound") ? "Tied to a sign-in provider" : "" }
            .Where(value => value.Length > 0));
    }

    private Button DeviceAction(string label, string description, AdminUsersOperation operation, string? id, string path, JsonObject baseline)
        => Wire(ActionButton(label), () => ConfirmAsync(new(label, description, label, Destructive: true),
            new(operation, ResourceId: id, Readbacks: [new(path, baseline)])));

    private IEnumerable<JsonObject> ProfileSetEdits() => (Document("profile-set-edits")?["edits"] as JsonArray ?? []).OfType<JsonObject>();

    private FrameworkElement ProfileSetEditsCard()
    {
        var document = Document("profile-set-edits");
        var panel = new StackPanel { Spacing = 12 };
        var path = AdminUsersApi.UserPath(_review!.User.Text("id")) + "/profile-set/edits";
        if (document == null) panel.Children.Add(Failure("profile-set-edits", "Couldn't load changes to profiles from the Silo app.", Action("Retry", () => LoadAsync(_location))));
        foreach (var edit in ProfileSetEdits())
        {
            var kind = edit.Text("kind");
            var name = edit.Text("profile_name");
            var field = edit.Text("field");
            if (kind is not ("override" or "hidden" or "unmerged" or "settled") || field == "pin" && kind == "override") continue;
            var state = kind switch { "override" => "Changed on this server", "hidden" => "Removed on this server",
                "unmerged" => "Waiting for the account's app", _ => "App has merged the account's edit" };
            var detail = new[] { state, field, edit["actor"].Text("username"), DateTimeShort(edit.Text("at")),
                edit["value"]?.ToJsonString(), edit["set_value"] is { } setValue ? $"App value {setValue.ToJsonString()}" : null };
            Button? action = null;
            if (ProfilesManage && kind != "unmerged" && (kind != "override" || edit.Text("etag").Length > 0))
            {
                var (label, description, operation) = kind switch
                {
                    "hidden" => ("Allow profile to return", "Allow a future app sync to bring this profile back? It won't be recreated now.", AdminUsersOperation.ClearHiddenProfile),
                    "settled" => ("Dismiss", "Dismiss the record of this change? The profile stays as it is.", AdminUsersOperation.DismissSettledProfileEdit),
                    _ => ("Clear override", edit.Flag("clear_applies")
                        ? $"Restore the Silo app's value for {field} on {name}?" : $"Let the Silo app manage {field} on {name} again?",
                        AdminUsersOperation.ClearProfileSetOverride)
                };
                action = Wire(ActionButton(label), () => ConfirmAsync(new(label, description, label, Destructive: true),
                    new(operation, ResourceId: edit.Text(kind == "hidden" ? "sync_id" : "profile_id"), SettingKey: field, Readbacks: [new(path, document!)])));
            }
            panel.Children.Add(ListRow(null, name, string.Join(" · ", detail.Where(value => !string.IsNullOrWhiteSpace(value))), action));
        }
        if (panel.Children.Count == 0) panel.Children.Add(Empty("No changes to profiles from the Silo app."));
        return DetailCard("Profiles from the Silo app", null, null, Body(panel), null, "AdminProfileSetEdits");
    }

    private async Task CreateSignInLinkAsync()
    {
        var generation = _generation;
        if (FormBlocked(AdminUsersOperation.CreateSignInLink)) return;
        var review = await FreshReviewAsync(generation);
        var account = review.User;
        var canEmail = AdminUsersRules.Feature(review.Capabilities, "sign_in_link_email") && account.Text("email").Length > 0;
        var description = Text($"Create a one-time link for {account.Text("username")} to sign in again. It expires after 24 hours.", 14, true);
        var email = new CheckBox { Content = "Also email the link", Visibility = canEmail ? Visibility.Visible : Visibility.Collapsed };
        var spec = new FormDialogSpec
        {
            Title = SyncText("web.admin.users.signInLinkDialog.action", "Create sign-in link"),
            Body = new StackPanel { Spacing = 12, Children = { description, email } }, Review = review,
            AutomationId = "AdminSignInLinkDialog", Primary = "Create link", Saving = "Creating link…",
            FailureText = "Couldn't create a sign-in link.", UnconfirmedText = "Couldn't confirm the link was created. Verify the outcome before creating another link.",
            Build = _ => new(AdminUsersOperation.CreateSignInLink, new JsonObject { ["send_email"] = canEmail && email.IsChecked == true }),
            ShowResult = result =>
            {
                var url = result.Body.Text("url");
                var link = new TextBlock { Text = url, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, FlowDirection = FlowDirection.LeftToRight };
                AutomationProperties.SetAutomationId(link, "AdminSignInLinkValue");
                var copy = Action("Copy link", () => CopySensitiveAsync(url), nested: true);
                var sent = result.Body.Text("delivery_status") switch
                {
                    "sent" => "The link was emailed to the account holder.",
                    "failed_or_unknown" => "Email delivery could not be confirmed. The link is ready to share.",
                    _ => "Share this link only with the account holder."
                };
                return Body(Text(sent, 14, true), Text($"Expires {DateTimeShort(result.Body.Text("expires_at"))}", 12, true), link, copy);
            }
        };
        await FormDialogAsync(spec, generation);
    }
}
