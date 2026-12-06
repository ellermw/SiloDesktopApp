using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

/// <summary>
/// A Home layout save and the saved overrides its editor never showed (official silo-server #5826): a row an administrator
/// turned off, and a row of a library the profile cannot see, are missing from the settings read, so the editor never holds them.
/// </summary>
public sealed class HomeScopedSaveTests
{
    private static SettingsSectionEntry Server(string id, string title, int position = 0) => new()
    { Id = id, Title = title, DefaultTitle = title, Position = position, SectionType = "recently_added", ItemLimit = 20 };

    // The profile's saved overrides: one for a shown admin row, one for an admin row that is turned off (not shown),
    // one for a profile-built row of a library the profile cannot see right now (not shown), and a removal marker.
    private static readonly RawSectionOverride[] Saved =
    [
        new() { Id = "ov-a", SectionId = "a", Hidden = false },
        new() { Id = "ov-off", SectionId = "off", Hidden = true, Title = "Kept rename" },
        new() { Id = "ov-private", IsUserAdded = true, UserSectionType = "collection", UserTitle = "Private library row", Position = 5 },
        new() { Id = "ov-gone", SectionId = "gone", Removed = true },
    ];

    /// <summary>Reproduces the defect at the write-policy level: the body holds only what the editor showed.</summary>
    [Fact]
    public void ASavedOverrideForAnUnshownRowIsNotInTheBodyAndTheBodyLeavesNothingToKeepIt()
    {
        var shown = Server("a", "A");
        var draft = new List<SettingsSectionEntry> { HomeSectionWritePolicy.Snapshot(shown) };
        draft[0].Hidden = true;

        var body = HomeSectionWritePolicy.Build(draft, Saved, [], [], baseline: [shown]);

        Assert.Equal(["a"], body.Select(row => row.SectionId));
        Assert.DoesNotContain(body, row => row.SectionId == "off");
        Assert.DoesNotContain(body, row => row.Id == "ov-private");
        // On a whole-page save the body is the page, so the server deletes every saved override the body does not carry:
        // "off" and "ov-private" are gone after this save unless the request lists the rows it covers.
    }
}
