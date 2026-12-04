using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Core.Services.Admin.Users;
using static SiloPlayer.Views.Admin.AdminUsersUi;

namespace SiloPlayer.Views.Admin;

/// <summary>
/// Under an account's access group (official <c>AccessGroupManagement</c>, Silo Server #5824): who sets the group, a sign-in provider's group rules or an
/// administrator, with the link that switches between the two. A server without the feature (no plugin capability <c>group_mapping</c>) shows nothing and is
/// never asked for the account's state.
/// </summary>
public sealed partial class AdminUsersPage
{
    private const string GroupText = "web.admin.users.detail.access.groupManagement.";
    private sealed record GroupManagementView(AdminUserReview Review, JsonObject? State, string Provider = "", string ExpectedGroup = "");
    private sealed record GroupManagementError(long Epoch, string Account, string Message);
    private GroupManagementView? _groupView;
    private GroupManagementError? _groupError;
    private readonly AdminUsersGroupManagementReader _groupReader = new();

    private bool NeedsGroupReadback(string account) =>
        _workspace.Reconciliation is { Operation: AdminUsersOperation.SetGroupManagement } pending && pending.AccountId == account;

    private async Task ReadGroupManagementAsync(long generation, Task groups, bool reprobeUnsupported)
    {
        if (!CanPublish(generation) || _review is not { } review) return;
        var account = review.User.Text("id");
        if (review.User.Text("role") == "admin" && !NeedsGroupReadback(account)) return;
        var read = await _workspace.ReadAsync(generation, (lease, token) => _groupReader.ReadAsync(_api, lease, account, token, reprobeUnsupported));
        if (!CanPublish(generation)) return;
        if (read.Kind == GroupManagementReadKind.Ready && NeedsGroupReadback(account))
            _workspace.AcceptReloadReadback(generation, account, AdminUsersGroupManagement.Path(account));
        _groupView = read.Kind == GroupManagementReadKind.Unavailable ? null : new(review, read.State);
        if (read.State?["provider"] is not JsonObject provider) return;

        // Publish the validated state with the plugin ID while the optional names are being resolved.
        if (_loading) QueueReadRender(generation);
        else RenderAt();
        var providerLabel = _workspace.ReadAsync(generation, (lease, token) =>
            _api.ReadProviderLabelAsync(lease, provider.Text("installation_id"), provider.Text("plugin_id"), token));
        var expectedGroup = ResolveExpectedGroupAsync();
        await Task.WhenAll(providerLabel, expectedGroup);
        if (CanPublish(generation)) _groupView = new(review, read.State, providerLabel.Result, expectedGroup.Result);

        async Task<string> ResolveExpectedGroupAsync()
        {
            var id = provider.Text("expected_access_group_id");
            if (id.Length == 0 || read.State.Flag("pinned") || !provider.Flag("managed") || provider.Text("reason") == "source_changed") return "";
            await groups;
            if (!CanPublish(generation)) return "";
            var name = Rows("groups").FirstOrDefault(group => group.Text("id") == id).Text("name");
            return !string.IsNullOrWhiteSpace(name) ? name : await _workspace.ReadAsync(generation,
                (lease, token) => _api.ReadExpectedGroupNameAsync(lease, id, token));
        }
    }

    private async Task RetryGroupManagementAsync()
    {
        var generation = _generation;
        RequireGeneration(generation);
        await ReadGroupManagementAsync(generation, Task.CompletedTask, reprobeUnsupported: true);
        RequireGeneration(generation);
        RenderAt();
    }

    /// <summary>The block under the Access group value. A write refusal is independent of the optional provider state.</summary>
    private FrameworkElement? GroupManagementBlock(bool manageable)
    {
        if (_review is not { } review || _workspace.EpochOf(_generation) != review.Epoch) return null;
        var account = review.User.Text("id");
        var view = _groupView is { } candidate && candidate.Review.Epoch == review.Epoch && candidate.Review.User.Text("id") == account &&
            candidate.Review.User.Text("access_group_id") == review.User.Text("access_group_id") ? candidate : null;
        var error = _groupError is { } failure && failure.Epoch == review.Epoch && failure.Account == account ? failure.Message : null;
        var stack = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Right };
        AutomationProperties.SetAutomationId(stack, "UsersAccessGroupManagement");
        TextBlock Line(string text, bool isError = false)
        {
            var line = Text(text, 12, !isError);
            line.TextAlignment = TextAlignment.Right; line.HorizontalAlignment = HorizontalAlignment.Right; line.TextWrapping = TextWrapping.Wrap;
            line.TextReadingOrder = TextReadingOrder.UseFlowDirection; line.MaxWidth = _phone ? 240 : 420;
            if (isError) line.Foreground = AdminMonitorUi.Solid(AdminMonitorUi.Destructive);
            return line;
        }
        Button Link(string text, Func<Task> run, bool enabled = true)
        {
            var label = Text(text, 12); label.TextWrapping = TextWrapping.Wrap; label.TextAlignment = TextAlignment.Right;
            var button = AdminMonitorUi.LinkButton(label, text, AdminMonitorUi.Primary);
            button.HorizontalAlignment = HorizontalAlignment.Right; button.MinHeight = 0; button.MaxWidth = _phone ? 240 : 420;
            return Wire(button, run, enabled);
        }
        if (view?.State is { } state && state["provider"] is JsonObject provider)
        {
            var name = AdminNameText.SingleLine(view.Provider.Length > 0 ? view.Provider : provider.Text("plugin_id"));
            var expected = view.ExpectedGroup.Length > 0 ? view.ExpectedGroup : provider.Text("expected_access_group_id");
            expected = string.IsNullOrWhiteSpace(expected) ? T(GroupText + "groupUnavailable") : AdminNameText.SingleLine(expected);
            var pinned = state.Flag("pinned");
            stack.Children.Add(Line(T(AdminUsersGroupManagement.StatusKey(pinned, provider.Flag("managed"), provider.Text("reason")), ("provider", name), ("group", expected))));
            if (state.Flag("pending")) stack.Children.Add(Line(T(GroupText + "pending")));
            if (manageable)
                stack.Children.Add(Link(pinned ? T(GroupText + "unpin", ("provider", name)) : T(GroupText + "pin"),
                    () => SetGroupPinnedAsync(review, state), enabled: !_workspace.NeedsReloadReview));
        }
        else if (view is { State: null } || !_loadingLocation && NeedsGroupReadback(account))
        {
            stack.Children.Add(Line(T(GroupText + "loadFailed"), isError: true));
            stack.Children.Add(Link(T(GroupText + "retry"), RetryGroupManagementAsync));
        }
        if (error != null) stack.Children.Add(Line(error, isError: true));
        return stack.Children.Count == 0 ? null : stack;
    }

    /// <summary>Bind the guarded write to the account and provider state behind the visible link. Never rebase the choice after a click.</summary>
    private async Task SetGroupPinnedAsync(AdminUserReview review, JsonObject state)
    {
        var generation = _generation;
        RequireGeneration(generation);
        const AdminUsersOperation operation = AdminUsersOperation.SetGroupManagement;
        if (!ReferenceEquals(state, _groupView?.State) || FormBlocked(operation)) return;
        var account = review.User.Text("id");
        _groupError = null;
        string? error = null;
        try
        {
            var result = await _workspace.WriteAsync(generation, _api, review, new(operation, AdminUsersGroupManagement.Body(!state.Flag("pinned")),
                Readbacks: [new(AdminUsersGroupManagement.Path(account), state)]));
            await result.DiscardViewAsAsync();
        }
        catch (OperationCanceledException) when (_workspace.IsCurrent(generation))
        {
            error = _workspace.OutcomeUnknownFor(account, operation) ? UnconfirmedPageText : T("admin.native.users.requestUnfinished");
        }
        catch (Exception exception) when (_workspace.IsCurrent(generation))
        {
            if (AdminUsersApi.RefusedReadPath(exception) == AdminUsersGroupManagement.CapabilitiesPath)
            {
                _groupReader.MarkUnsupported(review.Epoch);
                error = exception.Message;
            }
            else
            {
                if (HandlePreflightRefusal(generation, exception)) return;
                error = _workspace.OutcomeUnknownFor(account, operation) ? UnconfirmedPageText : exception switch
                {
                    AdminUsersReviewRequiredException => T(GroupText + "changed"),
                    _ => RefusalText(exception, T(GroupText + "failed")),
                };
            }
        }
        RequireGeneration(generation);
        if (error != null) _groupError = new(review.Epoch, account, error);
        await LoadUsersLocationAsync(_location, force: true, reprobeGroupSupport: false);
    }
}
