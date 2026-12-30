using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Home;

namespace SiloPlayer.Tests;

// Official #6878: the server's own row titles wrap in the Home row editors, a name someone typed is cut.
public sealed class SectionTitleWrapTests
{
    [Fact]
    public void OnlyATitleStillCarryingItsKeyIsTheServers()
    {
        Assert.True(SectionTitles.IsServerTitle("Recently Added Movies", "home.section.recentlyAddedMovies", "Recently Added Movies"));
        // The key arrived with this very title, or the caller never kept the pair.
        Assert.True(SectionTitles.IsServerTitle("Recently Added Movies", "home.section.recentlyAddedMovies", null));
        // Renamed since: it reads as typed.
        Assert.False(SectionTitles.IsServerTitle("Friday films", "home.section.recentlyAddedMovies", "Recently Added Movies"));
        Assert.False(SectionTitles.IsServerTitle("Friday films", null, null));
        Assert.False(SectionTitles.IsServerTitle("Friday films", "", null));
    }

    [Fact]
    public void AnEntryRenamedInTheEditorStopsBeingAServerTitle()
    {
        var entry = System.Text.Json.JsonSerializer.Deserialize<SettingsSectionEntry>(
            """{"Title":"Recently Added Movies","TitleKey":"home.section.recentlyAddedMovies"}""")!;
        Assert.True(SectionTitles.IsServerTitle(entry));
        entry.Title = "Friday films";
        Assert.False(SectionTitles.IsServerTitle(entry));
        Assert.Equal("Friday films", entry.DisplayTitle);
    }
}
