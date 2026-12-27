using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

public sealed class AdminTvCollectionGrantsTests
{
    private static AdminTvCollectionProfile Profile(string user, string id, string? name = null, string userName = "sam") => new() { UserId = user, ProfileId = id, ProfileName = name ?? id, UserName = userName };
    private static readonly AdminTvCollectionProfile A = Profile("1", "a"), B = Profile("1", "b"), C = Profile("2", "c"), D = Profile("2", "d");
    private static IEnumerable<string> Ids(IEnumerable<AdminTvCollectionProfile> profiles) => profiles.Select(profile => profile.ProfileId).Order();

    [Fact]
    public void OnlyThisAdministratorsChangesAreApplied()
    {
        // Read with a and b; b unticked, c ticked. Meanwhile d was granted and a was taken away elsewhere.
        var edit = new AdminTvCollectionGrants([A, B], [A, C]);
        Assert.True(edit.IsDirty);
        Assert.Equal(["c", "d"], Ids(edit.Merge([B, D])));
        // One granted elsewhere too is granted once.
        Assert.Equal(["a", "c"], Ids(edit.Merge([A, B, C])));
    }

    [Fact]
    public void TheSameProfilesInAnotherOrderAreNoEdit()
    {
        Assert.False(new AdminTvCollectionGrants([A, B], [B, A with { ProfileName = "Renamed" }]).IsDirty);
        // The same profile id under another account is another profile.
        Assert.True(new AdminTvCollectionGrants([A], [A with { UserId = "2" }]).IsDirty);
    }

    [Fact]
    public void ProfilesAreAddedOnceAndTakenAwayTogether()
    {
        Assert.Equal(["a", "b", "c"], Ids(AdminTvCollectionGrants.With([A, B], [B, C], true)));
        Assert.Equal(["c"], Ids(AdminTvCollectionGrants.With([A, B, C], [A, B], false)));
    }

    [Fact]
    public void GrantsAreGroupedByAccountInNameOrder()
    {
        var groups = AdminTvCollectionGrants.ByAccount([Profile("2", "x", "Kid 10", "zoe"), Profile("1", "y", "Sam", "Ana"), Profile("2", "z", "kid 9", "zoe"), Profile("3", "w", "Solo", "")]);
        Assert.Equal(["Account 3", "Ana", "zoe"], groups.Select(group => group.Title));
        Assert.Equal(["kid 9", "Kid 10"], groups[2].Profiles.Select(profile => profile.ProfileName));
    }
}
