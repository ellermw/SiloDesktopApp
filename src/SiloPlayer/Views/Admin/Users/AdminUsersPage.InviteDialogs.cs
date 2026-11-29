using SiloPlayer.Controls;
using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Core.Services.Admin.Users;
using static SiloPlayer.Views.Admin.AdminUsersFormKit;
using static SiloPlayer.Views.Admin.AdminUsersUi;

namespace SiloPlayer.Views.Admin;

public sealed partial class AdminUsersPage
{
    /// <summary>
    /// Invite someone (official <c>CreateInvitationForm</c>). After it is sent the same window shows what happened and the link, which is readable only now; Done closes it.
    /// An invitation whose outcome cannot be confirmed is not sent a second time from this window.
    /// </summary>
    private async Task CreateInvitationAsync()
    {
        var generation = _generation;
        RequireGeneration(generation);
        if (FormBlocked(AdminUsersOperation.CreateInvitation)) return;
        var capability = Document("invitations-capabilities");
        var review = await FreshReviewAsync(generation);
        await LoadChoicesAsync(generation, true, true);
        RequireGeneration(generation);
        if (!_workspace.IsCurrent(generation) || XamlRoot == null) return;
        var form = new AdminUsersInvitationForm(new(review.Viewer.Flag("is_owner"), capability.Flag("default_profile"), capability.Flag("email_delivery"),
            Feature("access_groups") ? Rows("groups") : [], Rows("library-choices")));
        var body = new StackPanel { Spacing = 16 };
        body.Children.Add(Text(T("web.admin.settings.invitations.invite.description"), 14, true)); body.Children.Add(form.Content);
        var spec = new FormDialogSpec
        {
            Title = T("web.admin.settings.invitations.invite.title"), Body = body, Review = review, MaxWidth = 672, AutomationId = "InvitationForm", Created = true,
            Primary = form.PrimaryText, PrimaryLabel = () => form.PrimaryText, SavingLabel = () => form.SavingText,
            UnconfirmedText = T("web.admin.settings.invitations.create.reloadBeforeRetry"), FailureText = T("web.admin.settings.invitations.create.failed"),
            CanSave = () => !form.Blocked, OnChanged = callback => form.Changed += callback,
            Build = _ => form.Validate() ? new AdminUsersWrite(AdminUsersOperation.CreateInvitation, form.Body()) : null,
            Reload = () => FreshReviewAsync(generation),
            ShowResult = result => InvitationResult(result.Body),
        };
        var created = await FormDialogAsync(spec, generation);
        if (created != null) { RequireGeneration(generation); await LoadAsync(_location); }
    }

    /// <summary>What the invitation did and its link (official <c>deliveryMessage</c> and <c>ClaimLinkBox</c>), with the copy button the link needs.</summary>
    private FrameworkElement InvitationResult(JsonObject? result)
    {
        var stack = new StackPanel { Spacing = 16 };
        if (result == null) return stack;
        var (key, email) = AdminUserFormBodies.InvitationDelivery(result);
        stack.Children.Add(Text(email == null ? T(key) : T(key, ("email", email)), 14));
        var url = result.Text("claim_url");
        if (url.Length > 0)
        {
            var link = new TextBlock { Text = url, FontFamily = AdminMonitorUi.Mono, FontSize = 12, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
            AutomationProperties.SetAutomationId(link, "InvitationLink");
            stack.Children.Add(new Border { Child = link, Padding = new(10), CornerRadius = new(6), Background = Tint("MutedBrush", 0.5) });
            stack.Children.Add(Text(T(result.Text("delivery_status") == "not_requested" ? "web.admin.settings.invitations.create.finePrintLink" : "web.admin.settings.invitations.create.finePrintEmail"), 12, true));
            var copy = ActionButton(T("web.admin.settings.invitations.claimLink.copy"), "copy");
            copy.HorizontalAlignment = HorizontalAlignment.Right;
            copy.Click += async (_, _) => await CopySensitiveAsync(url);
            stack.Children.Add(copy);
        }
        return stack;
    }

    private async Task<IReadOnlyList<AdminUsersReadback>> ReadFormPagesAsync(string path, long generation, int maxPages, string? itemId = null)
    {
        const int limit = 100;
        var pages = new List<AdminUsersReadback>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            var page = await _workspace.ReadAsync(generation, (lease, token) => _api.PageAsync(lease, path, limit, cursor, ct: token));
            RequireGeneration(generation);
            var baseline = new AdminUsersReadback(AdminPaging.WithPage(path, limit, cursor), page.Envelope);
            if (itemId != null && page.Items.Any(row => row.Text("id") == itemId)) return [baseline];
            pages.Add(baseline);
            cursor = page.NextCursor;
            if (cursor != null && !seen.Add(cursor)) throw new InvalidDataException("Repeated collection continuation; reload.");
        } while (cursor != null && pages.Count < maxPages);
        if (itemId != null) throw new AdminUsersReviewRequiredException();
        return pages;
    }

    /// <summary>Create invite code, Edit invite code and Add uses: one small form each, with edits checked against the selected code.</summary>
    private async Task CodeFormAsync(JsonObject? item, bool topUp)
    {
        var generation = _generation;
        RequireGeneration(generation);
        var operation = topUp ? AdminUsersOperation.TopUpCode : item == null ? AdminUsersOperation.CreateCode : AdminUsersOperation.UpdateCode;
        if (FormBlocked(operation)) return;
        var review = await FreshReviewAsync(generation);
        await CheckListCapabilityAsync(operation, generation);
        var codeId = item?.Text("id");
        IReadOnlyList<AdminUsersReadback>? readbacks = null;
        async Task<JsonObject?> ReadCodeAsync()
        {
            if (codeId == null) return null;
            readbacks = await ReadFormPagesAsync("/api/v2/admin/invite-codes", generation, 10, codeId);
            return readbacks.Single().Body.Items().OfType<JsonObject>().Single(row => row.Text("id") == codeId);
        }
        item = await ReadCodeAsync();
        if (!_workspace.IsCurrent(generation) || XamlRoot == null) return;
        var form = new AdminUsersCodeForm(item, topUp);
        var body = new StackPanel { Spacing = 16 };
        string TopUpDescription(JsonObject code) => T("web.admin.settings.inviteCodes.topUp.description", ("code", code.Text("code")), ("used", code.Count("use_count")), ("max", code.Count("max_uses")));
        var description = topUp ? Text(TopUpDescription(item!), 14, true) : null;
        if (description != null) body.Children.Add(description);
        body.Children.Add(form.Content);
        var spec = new FormDialogSpec
        {
            Title = T(topUp ? "web.admin.settings.inviteCodes.topUp.title" : item == null ? "web.admin.settings.inviteCodes.create.title" : "admin.native.users.codes.editTitle"),
            Body = body, Review = review, MaxWidth = 448, AutomationId = "InviteCodeForm", Created = item == null && !topUp,
            Primary = topUp ? T("web.admin.settings.inviteCodes.topUpForm.submit") : item == null ? T("web.admin.settings.inviteCodes.form.create") : AppStrings.Get("common.save", fallback: "Save"),
            Saving = T(topUp ? "web.admin.settings.inviteCodes.topUpForm.adding" : item == null ? "web.admin.settings.inviteCodes.form.creating" : "web.admin.users.detail.access.card.saving"),
            UnconfirmedText = T("admin.native.users.codes.unconfirmed"), FailureText = T("admin.native.users.codes.saveFailed"),
            CanSave = () => form.HasChange, OnChanged = callback => form.Changed += callback,
            Build = _ => form.Validate() ? new AdminUsersWrite(operation, form.Body(), codeId, Readbacks: readbacks) : null,
            Reload = async () =>
            {
                var fresh = await FreshReviewAsync(generation);
                item = await ReadCodeAsync();
                return fresh;
            },
            Rebase = _ =>
            {
                if (item == null) return;
                form.Rebase(item);
                if (description != null) description.Text = TopUpDescription(item);
            },
        };
        var result = await FormDialogAsync(spec, generation);
        if (result != null) { RequireGeneration(generation); await LoadAsync(_location); }
    }

    /// <summary>Delete invite code (official <c>ConfirmDialog</c> of the codes tab).</summary>
    private Task<AdminUsersDocument?> DeleteCodeAsync(JsonObject item) => ConfirmAsync(new(T("web.admin.settings.inviteCodes.delete.title"), T("web.admin.settings.inviteCodes.delete.description", ("code", item.Text("code"))),
        T("web.admin.settings.inviteCodes.delete.confirm"), Destructive: true), new(AdminUsersOperation.DeleteCode, ResourceId: item.Text("id")));

    private Task CreateCodeAsync() => CodeFormAsync(null, false);
    private Task EditCodeAsync(JsonObject item) => CodeFormAsync(item, false);
    private Task TopUpCodeAsync(JsonObject item) => CodeFormAsync(item, true);

    /// <summary>Connect a sign-in identity (official <c>LinkIdentityDialog</c>) for the account being viewed.</summary>
    private async Task LinkIdentityAsync()
    {
        var generation = _generation;
        RequireGeneration(generation);
        if (FormBlocked(AdminUsersOperation.LinkIdentity)) return;
        var review = await FreshReviewAsync(generation);
        var baselines = Baselines("providers");
        var providerPages = Math.Max(1, baselines.Count);
        static AdminUsersIdentityForm.Provider[] Providers(IReadOnlyList<AdminUsersReadback> snapshots) => snapshots
            .SelectMany(snapshot => snapshot.Body.Items()).OfType<JsonObject>().Select(installation =>
        {
            var capability = (installation["capabilities"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(entry => entry.Text("type") == "auth_provider.v1");
            var bindings = (installation["auth_bindings"] as JsonArray)?.OfType<JsonObject>().Where(binding => binding.Text("capability_id") == capability?.Text("id")).ToArray() ?? [];
            return (installation, capability, bindings);
        }).Where(entry => entry.capability != null && entry.bindings.Length > 0)
            .Select(entry => new AdminUsersIdentityForm.Provider(entry.installation.Text("id"), entry.installation["metadata"].Text("name", entry.installation.Text("plugin_id")),
                entry.bindings.Any(binding => binding.Flag("enabled")), entry.capability!.Text("sign_in_mode") == "network"))
            .OrderByDescending(provider => provider.Enabled).ToArray();
        if (!_workspace.IsCurrent(generation) || XamlRoot == null) return;
        var form = new AdminUsersIdentityForm(review.User, Providers(baselines));
        var spec = new FormDialogSpec
        {
            Title = T("web.admin.common.adminUserSignIn.link.title"), Body = form.Content, Review = review, MaxWidth = 512, AutomationId = "IdentityForm",
            Primary = T("web.admin.common.adminUserSignIn.link.connect"), Saving = T("web.admin.common.adminUserSignIn.link.connect"),
            FailureText = T("web.admin.common.adminUserSignIn.link.failed"), CanSave = () => form.HasProviders, OnChanged = callback => form.Changed += callback,
            Build = _ => form.Validate() ? new AdminUsersWrite(AdminUsersOperation.LinkIdentity, form.Body(), Readbacks: baselines) : null,
            Reload = async () =>
            {
                var fresh = await FreshReviewAsync(generation);
                baselines = await ReadFormPagesAsync("/api/v2/admin/plugins/installations", generation, providerPages);
                return fresh;
            },
            Rebase = fresh => { form.Rebase(fresh.User, Providers(baselines)); review = fresh; },
            PlaceFieldError = refused =>
            {
                if (refused.StatusCode != 409) return Task.FromResult(false);
                form.Show(T("web.admin.common.adminUserSignIn.link.alreadyConnected", ("username", review.User.Text("username"))));
                return Task.FromResult(true);
            },
        };
        var result = await FormDialogAsync(spec, generation);
        if (result != null) { RequireGeneration(generation); await LoadAsync(_location); }
    }
}
