using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Models.Issues;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

/// <summary>Official <c>lib/seasonLabels</c> (#6350): viewers identify a season by its number.</summary>
public class SeasonLabelsTests
{
    [Theory]
    [InlineData(0, "Specials")]
    [InlineData(2, "Season 2")]
    public void ASeasonIsNamedByItsNumber(int number, string expected)
        => Assert.Equal(expected, SeasonLabels.DisplayName(number));

    [Theory]
    // A premiere without an episode repeats the season's name in its title field: it shows once.
    [InlineData("season_premiere", 2, null, "Season 2", "Season 2")]
    [InlineData("season_premiere", 0, null, "Specials", "Specials")]
    [InlineData("season_premiere", 2, 1, "Pilot", "S2 · E1 - Pilot")]
    [InlineData("episode", 2, 3, null, "S2 · E3")]
    [InlineData("episode", 2, null, "Extra", "Season 2 · Extra")]
    [InlineData("movie", null, null, null, "Movie")]
    [InlineData("series_premiere", 1, null, "x", "")]
    public void TheUpcomingSubtitleFollowsTheWebUi(string type, int? season, int? episode, string? title, string expected)
        => Assert.Equal(expected, MediaItemDisplayText.FormatUpcomingSubtitle(type, season, episode, title));

    [Theory]
    [InlineData("season", 2, "Breaking Bad · Season 2")]
    [InlineData("season", 0, "Breaking Bad · Specials")]
    [InlineData("season", null, "Breaking Bad · Season")]
    [InlineData("series", 2, "Breaking Bad · The Madness Begins")]
    public void AShuffledSeasonIsNamedByTheNumberItsPicksCarry(string kind, int? number, string expected)
    {
        var shuffle = new Shuffle
        {
            Scope = new() { Kind = kind, Title = "The Madness Begins", ParentTitle = "Breaking Bad" },
            Current = new MediaItem { SeasonNumber = number },
            Next = new MediaItem { SeasonNumber = number },
        };
        Assert.Equal(expected, shuffle.ScopeLabel);
    }

    [Fact]
    public void AnIssueOnSeasonZeroNamesTheSpecials()
    {
        Assert.Equal("Specials", IssueText.TargetDetail(new IssueTarget { Kind = "season", SeasonNumber = 0 }));
        Assert.Equal("Severance · Specials", IssueText.NoticeSubject("Severance", 0, null));
    }
}
