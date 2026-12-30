using System.Text.Json.Nodes;
using SiloPlayer.Core.Services.Admin.Users;
using Kind = SiloPlayer.Core.Services.Admin.Users.AdminUserInvitationGroupKind;

namespace SiloPlayer.Tests;

// Official #6851, with the cases of InvitationsTab.test.tsx.
public sealed class AdminUserInvitationGroupTests
{
    private static readonly JsonObject[] Groups =
    [
        new() { ["id"] = "1", ["name"] = "Everyone", ["is_default"] = true },
        new() { ["id"] = "2", ["name"] = "Guests", ["is_default"] = false },
    ];

    private static JsonObject Invitation(string role = "user", string status = "pending", string? group = null) => new() { ["role"] = role, ["status"] = status, ["access_group_id"] = group };

    [Fact]
    public void AnInvitationNamesItsGroupAndCallsItDefaultOnlyWhenThatIsKnown()
    {
        Assert.Equal((Kind.Named, "Guests"), AdminUserInvitationGroup.Name(Invitation(group: "2"), Groups, true));
        Assert.Equal((Kind.Default, "Everyone"), AdminUserInvitationGroup.Name(Invitation(), Groups, true));
        Assert.Equal((Kind.Default, "Everyone"), AdminUserInvitationGroup.Name(Invitation(status: "expired"), Groups, true));
        Assert.Equal((Kind.Unknown, ""), AdminUserInvitationGroup.Name(Invitation(group: "9"), Groups, true));
        Assert.Equal((Kind.None, ""), AdminUserInvitationGroup.Name(Invitation(role: "admin", group: "2"), Groups, true));
        // Deleting the group of a used or revoked invitation clears it: that is not the default group.
        Assert.Equal((Kind.None, ""), AdminUserInvitationGroup.Name(Invitation(status: "accepted"), Groups, true));
        Assert.Equal((Kind.None, ""), AdminUserInvitationGroup.Name(Invitation(status: "revoked"), Groups, true));
    }

    [Theory]
    [InlineData("2")]
    [InlineData("{}")]
    [InlineData("true")]
    [InlineData("\"\"")]
    [InlineData("\" \"")]
    public void MalformedExplicitIdsNeverImplyDefaultMembership(string json)
    {
        var invitation = Invitation();
        invitation["access_group_id"] = JsonNode.Parse(json);
        Assert.Equal((Kind.None, ""), AdminUserInvitationGroup.Name(invitation, Groups, true));
    }

    [Fact]
    public void WithoutTheWholeListNothingIsCalledUnknown()
    {
        Assert.Equal((Kind.None, ""), AdminUserInvitationGroup.Name(Invitation(group: "9"), Groups, false));
        Assert.Equal((Kind.None, ""), AdminUserInvitationGroup.Name(Invitation(group: "2"), null, false));
        Assert.Equal((Kind.None, ""), AdminUserInvitationGroup.Name(Invitation(), [Groups[1]], true));
    }
}
