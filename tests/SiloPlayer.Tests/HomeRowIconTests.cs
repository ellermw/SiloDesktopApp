using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

/// <summary>Icons the WebUI draws: the Home row groups, the audiobooks tour step and the PIN key on Connect Apps.</summary>
public sealed class HomeRowIconTests
{
    // Official catalog.ts rowKindGroup: the profile's Home rows list draws the group's icon behind the poster peek.
    [Theory]
    [InlineData("continue_watching", "keep")]
    [InlineData("requested_by_you", "keep")]
    [InlineData("recently_added", "new")]
    [InlineData("trending_on_server", "popular")]
    [InlineData("recommended_for_you", "picked")]
    [InlineData("hidden_gems", "moods")]
    [InlineData("collection_posters", "collections")]
    [InlineData("a_kind_from_a_newer_server", "collections")]
    [InlineData(null, "collections")]
    public void Every_row_kind_has_the_group_whose_icon_it_draws(string? sectionType, string group)
        => Assert.Equal(group, AdminHomeSectionsKinds.Group(sectionType));

    [Fact]
    public void The_viewer_surfaces_draw_those_icons()
    {
        string Source(params string[] path) => File.ReadAllText(Path.Combine([TestRepository.Root, "src", "SiloPlayer", .. path]));

        var rows = Source("Views", "SettingsPage.xaml.cs");
        Assert.Contains("AdminHomeSectionsKinds.Group(section.SectionType)", rows, StringComparison.Ordinal);
        Assert.DoesNotContain("\\uE8B9", rows, StringComparison.Ordinal);
        Assert.Contains("\"audiobooks\" => \"\\uE7F6\"", Source("Views", "Dialogs", "FeatureTourDialog.cs"), StringComparison.Ordinal);
        Assert.Contains("WebUiIcon.Create(\"key-round\", 14", Source("Views", "SettingsPage.Account.cs"), StringComparison.Ordinal);
    }
}
