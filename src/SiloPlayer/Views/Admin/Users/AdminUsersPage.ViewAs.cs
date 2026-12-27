using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin.Users;
using static SiloPlayer.Views.Admin.AdminUsersUi;

namespace SiloPlayer.Views.Admin;

public sealed partial class AdminUsersPage
{
    // The window makes the app the account: the session, where to come back to, and the sign-in that asked for it.
    private Func<LoginResponse, string, long, Task<bool>> _enterViewAs = (session, returnRoute, generation) =>
        App.MainWindowInstance is { } window ? window.EnterViewAsAsync(session, returnRoute, generation) : Task.FromResult(false);

    private bool CanViewAs(JsonObject user) => AdminUsersRules.CanViewAs(user, _review!.Viewer.Text("id"), _review.Viewer.Flag("is_owner"));

    /// <summary>
    /// "View as user" (official <c>AdminUserImpersonationDialog</c>): after the confirmation the whole app becomes the account, from its
    /// profile picker on. A session that could not be used is signed out again.
    /// </summary>
    private async Task BeginViewAsAsync(string accountId)
    {
        var generation = _generation;
        var signIn = App.Services.GetRequiredService<AuthService>().SessionGeneration;
        var returnRoute = _location.Href;
        var result = await ConfirmFreshAsync(user => new(T("web.admin.users.impersonateDialog.title"),
            T(user.Text("role") == "admin" ? "web.admin.users.impersonateDialog.descriptionAdmin" : "web.admin.users.impersonateDialog.descriptionUser", ("username", user.Text("username"))),
            T("web.admin.users.impersonateDialog.confirm")), new(AdminUsersOperation.ViewAs), accountId: accountId);
        if (result == null) return;
        var entered = false;
        try
        {
            if (_workspace.IsCurrent(generation) && result.ViewAsSession() is { } session)
                entered = await _enterViewAs(session, returnRoute, signIn);
            // The app belongs to the account now: this page has been left.
            if (entered) return;
        }
        finally { if (!entered) await result.DiscardViewAsAsync(); }
        RequireGeneration(generation);
        throw new InvalidOperationException(T("web.admin.users.impersonateDialog.failed"));
    }
}
