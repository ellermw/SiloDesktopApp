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
    /// <summary>What was read for one account. <c>State</c> is null when the read failed; <c>Error</c> is the line under the link after a refused change.</summary>
    private sealed record GroupManagementView(string Account, JsonObject? State, string Provider, string? Error = null);
    private GroupManagementView? _groupView;
    private readonly AdminUsersGroupManagementReader _groupReader = new();

    private async Task ReadGroupManagementAsync(long generation)
    {
        if (_review is not { } review || review.User.Text("role") == "admin") { _groupView = null; return; }
        await LoadGroupViewAsync(generation, review.User.Text("id"));
    }

    private async Task LoadGroupViewAsync(long generation, string account)
    {
        try
        {
            var read = await _workspace.ReadAsync(generation, (lease, token) => _groupReader.ReadAsync(_api, lease, account, token));
            if (CanPublish(generation)) _groupView = read.Kind == GroupManagementReadKind.Unavailable ? null : new(account, read.State, read.Provider);
        }
        catch (Exception) when (CanPublish(generation)) { _groupView = null; }
    }

    private async Task RetryGroupManagementAsync()
    {
        var generation = _generation;
        RequireGeneration(generation);
        await LoadGroupViewAsync(generation, _review!.User.Text("id"));
        RequireGeneration(generation);
        RenderAt();
    }

    /// <summary>The block under the Access group value, or null when nothing shows (no feature, no linked provider with a mapping).</summary>
    private FrameworkElement? GroupManagementBlock(bool manageable)
    {
        if (_groupView is not { } view || _review == null || view.Account != _review.User.Text("id")) return null;
        var stack = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Right };
        AutomationProperties.SetAutomationId(stack, "UsersAccessGroupManagement");
        TextBlock Line(string text, bool failure = false)
        {
            var line = Text(text, 12, !failure);
            line.TextAlignment = TextAlignment.Right; line.HorizontalAlignment = HorizontalAlignment.Right; line.TextWrapping = TextWrapping.Wrap;
            line.TextReadingOrder = TextReadingOrder.UseFlowDirection; line.MaxWidth = _phone ? 240 : 420;
            if (failure) line.Foreground = AdminMonitorUi.Solid(AdminMonitorUi.Destructive);
            return line;
        }
        Button Link(string text, Func<Task> run, bool enabled = true)
        {
            var label = Text(text, 12); label.TextWrapping = TextWrapping.Wrap; label.TextAlignment = TextAlignment.Right;
            var button = AdminMonitorUi.LinkButton(label, text, AdminMonitorUi.PrimaryText);
            button.HorizontalAlignment = HorizontalAlignment.Right; button.MinHeight = 0; button.MaxWidth = _phone ? 240 : 420;
            return Wire(button, run, enabled);
        }
        if (view.State is not { } state)
        {
            stack.Children.Add(Line(T(GroupText + "loadFailed"), failure: true));
            stack.Children.Add(Link(T(GroupText + "retry"), RetryGroupManagementAsync));
            return stack;
        }
        if (state["provider"] is not JsonObject provider) return null;
        var name = AdminNameText.SingleLine(view.Provider.Length > 0 ? view.Provider : provider.Text("plugin_id"));
        var expected = AdminNameText.SingleLine(Rows("groups").FirstOrDefault(group => group.Text("id") == provider.Text("expected_access_group_id"))?.Text("name") ?? "");
        var pinned = state.Flag("pinned");
        stack.Children.Add(Line(T(AdminUsersGroupManagement.StatusKey(pinned, provider.Flag("managed"), provider.Text("reason")), ("provider", name), ("group", expected))));
        if (state.Flag("pending")) stack.Children.Add(Line(T(GroupText + "pending")));
        if (manageable)
        {
            var change = Link(pinned ? T(GroupText + "unpin", ("provider", name)) : T(GroupText + "pin"), () => SetGroupPinnedAsync(!pinned));
            _liveLocked.Add(change);
            stack.Children.Add(change);
        }
        if (view.Error is { Length: > 0 } error) stack.Children.Add(Line(error, failure: true));
        return stack;
    }

    /// <summary>One guarded write with no window: the change is sent once, and the page reads again after it. A refusal is said under the link.</summary>
    private async Task SetGroupPinnedAsync(bool pinned)
    {
        var generation = _generation;
        RequireGeneration(generation);
        const AdminUsersOperation operation = AdminUsersOperation.SetGroupManagement;
        if (LiveDirty || FormBlocked(operation)) return;
        var review = await FreshReviewAsync(generation);
        RequireGeneration(generation);
        if (LiveDirty || FormBlocked(operation)) return;
        var account = review.User.Text("id");
        string? error = null;
        try
        {
            var result = await _workspace.WriteAsync(generation, _api, review, new(operation, AdminUsersGroupManagement.Body(pinned)));
            await result.DiscardViewAsAsync();
        }
        catch (OperationCanceledException) when (_workspace.IsCurrent(generation))
        {
            error = _workspace.OutcomeUnknownFor(account, operation) || _workspace.NeedsReviewFor(account, operation) ? UnconfirmedPageText : T("admin.native.users.requestUnfinished");
        }
        catch (Exception exception) when (_workspace.IsCurrent(generation))
        {
            if (HandlePreflightRefusal(generation, exception)) return;
            error = _workspace.OutcomeUnknownFor(account, operation) || _workspace.NeedsReviewFor(account, operation) ? UnconfirmedPageText : RefusalText(exception, T(GroupText + "failed"));
        }
        RequireGeneration(generation);
        var reload = _loadRevision + 1;
        await LoadAsync(_location);
        if (error == null || !_activePage || _loadRevision != reload) return;
        if (_groupView is { } view && view.Account == account) { _groupView = view with { Error = error }; RenderAt(); }
    }
}
