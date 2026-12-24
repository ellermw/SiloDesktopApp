using System.Text.Json;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;
using Xunit;

namespace SiloPlayer.Tests;

public sealed class SeriesEpisodeNavigationTests
{
    [Fact]
    public void SeasonSelectionUsesExplicitAndAuthoritativeTargetsBeforeOlderServerFallbacks()
    {
        var specials = new Season { SeasonNumber = 0, IsSpecials = true };
        var first = new Season { SeasonNumber = 1 };
        var watched = new Season { SeasonNumber = 2, UserData = new() { WatchedCount = 1 } };
        var started = new Season { SeasonNumber = 3, UserData = new() { InProgressCount = 1 } };
        var target = new Season { SeasonNumber = 4, PlayContentId = "target" };
        Season[] seasons = [specials, first, watched, started, target];
        var series = new MediaItemDetail { PlaySeasonNumber = 1, PlayContentId = "target" };
        Assert.Same(specials, SeriesEpisodeNavigation.SelectSeason(seasons, series, 0));
        Assert.Null(SeriesEpisodeNavigation.SelectSeason(seasons, series, 9));
        Assert.Same(first, SeriesEpisodeNavigation.SelectSeason(seasons, series, null));
        series.PlaySeasonNumber = null;
        Assert.Same(target, SeriesEpisodeNavigation.SelectSeason(seasons, series, null));
        series.PlayContentId = null;
        Assert.Same(started, SeriesEpisodeNavigation.SelectSeason(seasons, series, null));
        started.UserData = null;
        Assert.Same(watched, SeriesEpisodeNavigation.SelectSeason(seasons, series, null));
        watched.UserData!.Played = true;
        Assert.Same(first, SeriesEpisodeNavigation.SelectSeason(seasons, series, null));
        Assert.Same(specials, SeriesEpisodeNavigation.SelectSeason([specials], series, null));
    }

    [Fact]
    public void SearchAndPagingFindSpannedPartsAndPreferExactNumbers()
    {
        var episodes = Enumerable.Range(700, 51).Select(number => Row(number)).ToArray();
        episodes[0].Title = "751 stories";
        episodes[0].PendingTranslationLanguage = "es";
        foreach (var episode in episodes.Take(50)) episode.UserData = new() { Played = true };
        episodes[^1].AirDate = "2026-12-23";
        episodes[^1].SpannedEpisodes = [new() { ContentId = "part", EpisodeNumber = 751, Title = "Finale" }];
        var cards = SeriesEpisodeNavigation.Merge(episodes, [], new(2026, 12, 23));
        var rail = new SeriesEpisodeRail(episodes, [], cards);
        Assert.Equal(2, SeriesEpisodeNavigation.PageCount(cards.Count));
        Assert.Equal(1, rail.PageFor("part"));
        Assert.Same(episodes[^1], rail.EpisodeById("part"));
        Assert.Equal("part", rail.PlayTarget("part", "700"));
        Assert.Equal("700", rail.PlayTarget("other-season", "700"));
        Assert.Null(rail.PlayTarget("other-season", "another-season"));
        Assert.Equal(50, rail.Slice(0).Length);
        Assert.Same(cards[^1], Assert.Single(rail.Slice(1)));
        Assert.True(rail.IsRangeWatched(0));
        Assert.False(rail.IsRangeWatched(1));
        Assert.Equal("es", rail.PendingTranslationLanguage);
        Assert.Equal(["part", "700"], SeriesEpisodeNavigation.Search(episodes, "751").Select(match => match.ContentId));
        Assert.Equal("part", Assert.Single(SeriesEpisodeNavigation.Search(episodes, "S01E751")).ContentId);
        Assert.Empty(SeriesEpisodeNavigation.Search(episodes, "S02E751"));
        Assert.Equal(2, SeriesEpisodeNavigation.Search(episodes, "2026-12-23").Count);
    }

    [Fact]
    public void UnavailableCardsSplitAtLocalDayIgnoreListedPartsAndFoldDisplayedRuns()
    {
        var playable = Row(1);
        playable.SpannedEpisodes = [new() { ContentId = "2", EpisodeNumber = 2 }];
        Episode[] unavailable =
        [
            Row(2), Row(3), Row(4), Row(8), Row(9), Row(10, "2026-12-23"), Row(11), Row(12, null),
        ];
        var today = new DateOnly(2026, 12, 23);
        var cards = SeriesEpisodeNavigation.Merge([playable], unavailable, today);
        var rail = new SeriesEpisodeRail([playable], unavailable, cards);
        Assert.True(rail.HasMissingEpisodes);
        Assert.True(rail.ContainsEpisode("4"));
        Assert.Equal(1, rail.CardIndex("stack:3"));
        Assert.Equal(["1", "stack:3", "10", "11"], cards.Select(card => card.Key));
        Assert.Equal("9", cards[1].Last.ContentId);
        Assert.Equal(SeriesEpisodeKind.Upcoming, cards[2].Kind);
        Assert.Equal(SeriesEpisodeKind.Missing, cards[3].Kind);
        Assert.Equal(7, SeriesEpisodeNavigation.Merge([playable], unavailable, today, new HashSet<string> { "stack:3" }).Count);
    }

    [Fact]
    public void FoldedAirDateStacksKnowChronologicalEndpointsEvenWhenEpisodeNumbersDisagree()
    {
        Episode[] unavailable = [Row(1, "2026-12-22"), Row(2, "2026-12-19"), Row(3, "2026-12-24"), Row(4, "2026-12-20")];
        var stack = Assert.Single(SeriesEpisodeNavigation.Merge([], unavailable, new(2026, 12, 25)));
        Assert.Equal(SeriesEpisodeKind.MissingStack, stack.Kind);
        Assert.Same(unavailable[0], stack.Episode);
        Assert.Same(unavailable[3], stack.Last);
        Assert.Same(unavailable[1], stack.EarliestAiring);
        Assert.Same(unavailable[2], stack.LatestAiring);
    }

    [Fact]
    public void ArtworkFallbackSkipsSpoilerStillsAndDuplicatedPosters()
    {
        var row = Row(1);
        row.StillUrl = "still";
        Assert.Equal([("still", false), ("season", true), ("series", true)],
            SeriesEpisodeNavigation.Artwork(row, "season", "series", false));
        Assert.Equal([("poster", true)], SeriesEpisodeNavigation.Artwork(row, "poster", "poster", true));
        row.StillIsEpisodeStill = false;
        Assert.Empty(SeriesEpisodeNavigation.Artwork(row, null, null, false));
    }

    [Fact]
    public void RequestOfferRequiresCurrentSeasonAndSuppressesOnlyTheRefusedBody()
    {
        var state = new CatalogSeasonRequestState
        {
            State = "requestable", SeasonNumber = 1,
            Request = JsonSerializer.SerializeToElement(new { catalog_season_id = "season", seasons = new[] { 1 } }),
        };
        var refused = new HashSet<string>();
        Assert.Equal(SeasonRequestOffer.None, SeriesEpisodeNavigation.RequestOffer(state, "other", 1, refused));
        Assert.Equal(SeasonRequestOffer.None, SeriesEpisodeNavigation.RequestOffer(state, "season", 2, refused));
        Assert.Equal(SeasonRequestOffer.Request, SeriesEpisodeNavigation.RequestOffer(state, "season", 1, refused));
        Assert.True(SeriesEpisodeNavigation.IsRequestRefusal(422));
        Assert.False(SeriesEpisodeNavigation.IsRequestRefusal(409));
        refused.Add(SeriesEpisodeNavigation.RequestKey("season", state.Request));
        Assert.Equal(SeasonRequestOffer.None, SeriesEpisodeNavigation.RequestOffer(state, "season", 1, refused));
        state.State = "requested";
        Assert.Equal(SeasonRequestOffer.Requested, SeriesEpisodeNavigation.RequestOffer(state, "season", 1, refused));
        state.TmdbId = 42;
        state.RequestedByViewer = false;
        Assert.Equal(SeasonRequestOffer.Follow, SeriesEpisodeNavigation.RequestOffer(state, "season", 1, refused));
        state.Following = true;
        Assert.Equal(SeasonRequestOffer.Unfollow, SeriesEpisodeNavigation.RequestOffer(state, "season", 1, refused));
    }

    private static Episode Row(int number, string? date = "2026-12-22")
        => new() { ContentId = number.ToString(), SeasonNumber = 1, EpisodeNumber = number, AirDate = date };
}
