using SiloPlayer.Core.Api;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services.Admin.Users;
using static SiloPlayer.Views.Admin.AdminUsersFormKit;
using static SiloPlayer.Views.Admin.AdminUsersUi;

namespace SiloPlayer.Views.Admin;

public sealed partial class AdminUsersPage
{
    private static string P(string key, string fallback, params (string Name, object? Value)[] args) =>
        AppStrings.Get(key, args.Length == 0 ? null : args.ToDictionary(pair => pair.Name, pair => pair.Value), fallback);

    /// <summary>
    /// Add profile and Edit profile (official <c>ProfileEditorDialog</c>). The profile is read fresh for an edit, the account's own list for an add, and the write is sent under
    /// those reads: a profile or a list that changed meanwhile is never overwritten.
    /// </summary>
    private async Task ProfileAsync(string? id)
    {
        var generation = _generation;
        RequireGeneration(generation);
        var operation = id == null ? AdminUsersOperation.CreateProfile : AdminUsersOperation.UpdateProfile;
        if (FormBlocked(operation)) return;
        var review = await FreshReviewAsync(generation);
        var path = AdminUsersApi.UserPath(review.User.Text("id")) + "/profiles" + (id == null ? "" : "/" + AdminUsersApi.Segment(id));
        async Task<AdminUsersReadback> ReadProfileAsync()
        {
            if (id == null)
            {
                var page = await _workspace.ReadAsync(generation, (lease, token) => _api.PageAsync(lease, path, unpaged: true, ct: token));
                RequireGeneration(generation);
                return new(path, page.Envelope);
            }
            return await ReadProfileDetailAsync(path, id, generation);
        }
        var readback = await ReadProfileAsync();
        // When the page has no confirmed inherited limit, the Add action checks the fresh account and list instead.
        if (id == null && AdminUsersRules.ProfileLimit(review.User) is { } limit && readback.Body.Items().Count >= limit)
            throw new InvalidOperationException(T("web.admin.users.detail.profiles.atLimit"));
        await LoadChoicesAsync(generation, false, true);
        if (!_workspace.IsCurrent(generation) || XamlRoot == null) return;
        var flags = Document("profile-flags");
        AdminUsersProfileForm MakeForm(AdminUserReview account, AdminUsersReadback baseline, AdminUsersProfileForm? previous = null)
        {
            var saved = id == null ? null : baseline.Body;
            var primary = saved?.Flag("is_primary") ?? (baseline.Body.Items().Count == 0);
            var support = new AdminProfileSupport(flags.Flag("max_advisory_age_supported"), flags.Flag("require_advisory_age_supported"), flags.Flag("requests_allowed_supported"), AdminUsersRules.Feature(account.Capabilities, "profile_avatars"));
            // The libraries this account can see are the ones a profile can be limited to.
            var allowed = (account.User["effective_policy"]?["library_ids"] as JsonArray)?.Select(node => node?.ToString()).ToHashSet();
            var libraries = Rows("library-choices").Where(row => allowed == null || allowed.Contains(row["id"]?.ToString())).ToArray();
            return new(saved, primary, libraries, support, support.Avatars ? (reference, cancellation) => _workspace.ReadAsync(generation, async (lease, token) =>
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, cancellation);
                var bytes = await App.Services.GetRequiredService<AdminUserAvatarImages>().ReadAsync(reference, new Uri(lease.Context.BaseUrl), linked.Token);
                lease.ThrowIfRetired();
                return bytes;
            }) : null, _workspace.Token, previous);
        }
        var form = MakeForm(review, readback);
        Action? changed = null;
        var body = new StackPanel { Spacing = 16 };
        body.Children.Add(Text(P("web.profiles.editor.description", ""), 14, true)); body.Children.Add(form.Content);
        try
        {
            var spec = new FormDialogSpec
            {
                Title = id == null ? P("web.profiles.editor.titleNew", "New profile") : P("web.profiles.editor.titleEdit", "Edit profile"), Body = body, Review = review, MaxWidth = 768,
                Primary = P("web.profiles.editor.save", "Save profile"), Saving = P("web.profiles.editor.saving", "Saving..."), AutomationId = "ProfileEditorForm", Created = id == null,
                FailureText = T("admin.native.users.profileSaveFailed"),
                CanSave = () => id == null || form.Body().Count > 0,
                OnChanged = callback => { changed = callback; form.Changed += callback; },
                Build = _ => !form.Validate() ? null : new AdminUsersWrite(operation, form.Body(), id, Readbacks: [readback]),
                Reload = async () =>
                {
                    var fresh = await FreshReviewAsync(generation);
                    readback = await ReadProfileAsync();
                    flags = (await ReadResourceAsync("/api/v2/profiles", generation)).Body;
                    return fresh;
                },
                Rebase = fresh =>
                {
                    var next = MakeForm(fresh, readback, form);
                    form.Dispose(); form = next; form.Changed += changed;
                    body.Children[1] = form.Content;
                },
            };
            var result = await FormDialogAsync(spec, generation);
            if (result != null) { RequireGeneration(generation); await LoadAsync(_location); }
        }
        finally { form.Dispose(); }
    }

    private async Task<AdminUsersReadback> ReadProfileDetailAsync(string path, string id, long generation)
    {
        var profile = (await ReadResourceAsync(path, generation)).Body!;
        if (profile.Text("id") != id) throw new InvalidDataException("The profile read did not match.");
        return new(path, profile);
    }

    /// <summary>Set PIN / Change PIN (official <c>SetPinDialog</c>): one four-digit PIN, saved under the profile's own read.</summary>
    private async Task SetPinAsync(JsonObject row)
    {
        var generation = _generation;
        RequireGeneration(generation);
        if (FormBlocked(AdminUsersOperation.UpdateProfile)) return;
        var review = await FreshReviewAsync(generation);
        var id = row.Text("id");
        var path = AdminUsersApi.UserPath(review.User.Text("id")) + "/profiles/" + AdminUsersApi.Segment(id);
        var baseline = await ReadProfileDetailAsync(path, id, generation);
        if (!_workspace.IsCurrent(generation) || XamlRoot == null) return;
        var hasPin = baseline.Body.Flag("has_pin");
        string Description() => T(baseline.Body.Flag("has_pin") ? "web.admin.users.detail.profiles.changePinDescription" : "web.admin.users.detail.profiles.setPinDescription",
            ("primary", baseline.Body.Flag("is_primary") ? "yes" : "no"));
        var pin = new PasswordBox { MaxLength = 4, PlaceholderText = T("web.admin.users.detail.profiles.pinPlaceholder") };
        AutomationProperties.SetAutomationId(pin, "ProfileNewPin"); AutomationProperties.SetName(pin, T("web.admin.users.detail.profiles.newPin"));
        var problem = Problem();
        var syncing = false;
        pin.PasswordChanged += (_, _) =>
        {
            if (syncing) return;
            var digits = new string(pin.Password.Where(char.IsDigit).Take(4).ToArray());
            if (digits != pin.Password) { syncing = true; pin.Password = digits; syncing = false; }
            Say(problem, null);
        };
        var body = new StackPanel { Spacing = 16 };
        var description = Text(Description(), 14, true);
        body.Children.Add(description);
        body.Children.Add(Field(T("web.admin.users.detail.profiles.newPin"), pin, problem));
        var spec = new FormDialogSpec
        {
            Title = T(hasPin ? "web.admin.users.detail.profiles.changePinTitle" : "web.admin.users.detail.profiles.setPinTitle", ("name", baseline.Body.Text("name"))), Body = body, Review = review, MaxWidth = 384,
            Primary = T("web.admin.users.detail.profiles.savePin"), Saving = T("web.admin.users.detail.common.saving"), AutomationId = "ProfilePinForm",
            Build = _ =>
            {
                if (!AdminProfileDraft.PinOk(pin.Password)) { Say(problem, T("web.admin.users.detail.profiles.pinInvalid")); pin.Focus(FocusState.Programmatic); return null; }
                return new AdminUsersWrite(AdminUsersOperation.UpdateProfile, new JsonObject { ["pin"] = pin.Password }, id, Readbacks: [baseline]);
            },
            Reload = async () =>
            {
                var fresh = await FreshReviewAsync(generation);
                baseline = await ReadProfileDetailAsync(path, id, generation);
                return fresh;
            },
            Rebase = _ => description.Text = Description(),
        };
        var result = await FormDialogAsync(spec, generation);
        if (result != null) { RequireGeneration(generation); await LoadAsync(_location); }
    }
}
