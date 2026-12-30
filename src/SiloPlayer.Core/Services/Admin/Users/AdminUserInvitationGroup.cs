using System.Text.Json.Nodes;

namespace SiloPlayer.Core.Services.Admin.Users;

public enum AdminUserInvitationGroupKind { None, Named, Default, Unknown }

/// <summary>
/// The access group an invitation puts its account in (official <c>useInvitationGroupName</c>). Only an open invitation without a group reads as the
/// default one: an admin account is never grouped, and a used or revoked invitation loses its group when that is deleted.
/// </summary>
public static class AdminUserInvitationGroup
{
    /// <param name="groups">The server's access groups; null while they are loading or when they could not be read.</param>
    /// <param name="complete">False while more groups can be loaded: a group that is not listed yet is then not called unknown.</param>
    public static (AdminUserInvitationGroupKind Kind, string Name) Name(JsonObject invitation, IReadOnlyList<JsonObject>? groups, bool complete)
    {
        if (groups == null || invitation.Text("role") == "admin") return (AdminUserInvitationGroupKind.None, "");
        if (invitation["access_group_id"] != null)
        {
            var id = invitation.Text("access_group_id");
            if (string.IsNullOrWhiteSpace(id)) return (AdminUserInvitationGroupKind.None, "");
            return groups.FirstOrDefault(group => group.Text("id") == id) is { } named ? (AdminUserInvitationGroupKind.Named, named.Text("name"))
                : (complete ? AdminUserInvitationGroupKind.Unknown : AdminUserInvitationGroupKind.None, "");
        }
        return invitation.Text("status") is "pending" or "expired" && groups.FirstOrDefault(group => group.Flag("is_default")) is { } standard
            ? (AdminUserInvitationGroupKind.Default, standard.Text("name")) : (AdminUserInvitationGroupKind.None, "");
    }

}
