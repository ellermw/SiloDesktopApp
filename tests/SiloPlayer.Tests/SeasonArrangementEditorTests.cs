using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public sealed class SeasonArrangementEditorTests
{
    private static SeasonArrangementEditor Editor(bool stored = true, bool fresh = false, string? tag = "\"1\"")
    {
        static CustomSeasonEpisode Episode(string key, int season, int number) => new(key, key, season, number, null, null, false, null);
        var response = new AdminCustomSeasons(stored, new("tvdb", "dvd", "tmdb", "custom"), "tvdb",
            [new(1, "Custom title", "Overview", "Provider 1", "Provider overview", new("hero.webp"), "/uploaded.png", "/provider.png",
                [Episode("a", 1, 1), Episode("b", 1, 2), Episode("c", 1, 3)]),
             new(2, "", "", "Provider 2", "", null, null, null, [Episode("d", 2, 1)]),
             new(0, "", "", "", "", null, null, null, [Episode("s", 0, 1)])], 0, 0, [], []);
        return new(new ApiResponse<AdminCustomSeasons>(response, tag), fresh);
    }

    [Fact]
    public void SeasonDetailsOnlyMakeActualEditsDirtyAndDoNotSendInheritedValues()
    {
        var editor = Editor();
        var id = editor.Active;
        var current = editor.Season(id)!;
        editor.Rename(id, " Custom title ");
        Assert.False(editor.SetOverview(id, " Overview "));
        Assert.False(editor.SetPoster(id, current.Poster));
        Assert.False(editor.Edited);
        Assert.False(editor.SetOverview(ArrangeSeasons.Specials, "Ignored"));
        Assert.False(editor.SetPoster("removed-season", current.Poster));

        Assert.True(editor.SetOverview(id, " Provider overview "));
        Assert.True(editor.SetPoster(id, null));
        editor.Rename(id, "");
        var saved = editor.BuildSave().Seasons[0];
        Assert.Empty(saved.Title);
        Assert.Empty(saved.Overview);
        Assert.Null(saved.Poster);
        Assert.Equal("Provider 1", editor.DisplayTitle(id));
        Assert.Equal("/provider.png", editor.ProviderSeason(1)!.ProviderPosterUrl);
        Assert.True(editor.CanSave);
    }

    [Fact]
    public void PosterUploadAndDescriptionStayWithTheirSeasonAfterSelectionChanges()
    {
        var editor = Editor();
        var id = editor.Active;
        var added = editor.Add();
        Assert.Null(editor.ProviderSeason(editor.Number(added)));
        var upload = new CustomSeasonPosterUploaded(new("new.webp"), "/new-preview.webp");
        Assert.True(editor.SetPoster(id, upload));
        Assert.True(editor.SetOverview(id, " Edited overview "));
        Assert.Equal(upload, editor.Season(id)!.Poster);
        Assert.Null(editor.Season(added)!.Poster);
        var saved = editor.BuildSave().Seasons[0];
        Assert.Equal("Edited overview", saved.Overview);
        Assert.Equal(upload.Poster, saved.Poster);
    }

    [Fact]
    public void ReorderingSeasonsRetainsAuthoredDetailsAndInheritsByNewNumber()
    {
        var editor = Editor();
        var first = editor.Active;
        var second = editor.Seasons[1].Id;
        Assert.False(editor.ReorderSeason(first, ArrangeSeasons.Specials));
        Assert.False(editor.ReorderSeason(first, first));
        Assert.False(editor.Edited);
        Assert.True(editor.ReorderSeason(first, second));
        Assert.Equal(first, editor.Active);
        Assert.Equal("Provider 1", editor.DisplayTitle(second));
        Assert.Equal("Provider 2", editor.ProviderSeason(editor.Number(first))!.ProviderTitle);
        Assert.Equal([1L, 2L, 0L], editor.BuildSave().Seasons.Select(season => season.Number));
        var authored = editor.BuildSave().Seasons[1];
        Assert.Equal(("Custom title", "Overview", "hero.webp"), (authored.Title, authored.Overview, authored.Poster!.Source));
        Assert.Equal(["a", "b", "c"], authored.Episodes);
    }

    [Fact]
    public void ReorderingWithinASeasonMovesOnlyTheGrabbedEpisodeAndKeepsSelection()
    {
        var editor = Editor();
        editor.SetSelected("a", true);
        editor.SetSelected("b", true);
        Assert.False(editor.ReorderEpisode("a", "d"));
        Assert.False(editor.ReorderEpisode("a", "a"));
        Assert.False(editor.Edited);
        Assert.True(editor.ReorderEpisode("a", "c"));
        Assert.Equal(["b", "c", "a"], editor.ActiveEpisodes);
        Assert.Equal(2, editor.Selected.Count);
        Assert.True(editor.ReorderEpisode("a", "b"));
        Assert.Equal(["a", "b", "c"], editor.ActiveEpisodes);
    }

    [Fact]
    public void DroppingOnASeasonMovesTheGrabbedSelectionInSourceOrderOrJustTheGrabbedRow()
    {
        var editor = Editor();
        var source = editor.Active;
        var target = editor.Seasons[1].Id;
        editor.SetSelected("c", true);
        editor.SetSelected("a", true);
        Assert.Null(editor.DropEpisodeOnSeason("a", source));
        Assert.Null(editor.DropEpisodeOnSeason("not-here", target));
        Assert.Null(editor.DropEpisodeOnSeason("a", SeasonArrangementEditor.NewSeason));
        Assert.Equal((1, target), editor.DropEpisodeOnSeason("b", target));
        Assert.Equal(["d", "b"], editor.Season(target)!.EpisodeKeys);
        Assert.Empty(editor.Selected);
        editor.SetSelected("c", true);
        editor.SetSelected("a", true);
        Assert.Equal((2, ArrangeSeasons.Specials), editor.DropEpisodeOnSeason("c", ArrangeSeasons.Specials));
        Assert.Equal(["s", "a", "c"], editor.Specials);
        Assert.Empty(editor.ActiveEpisodes);
        Assert.Equal(source, editor.Active);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    public void AStoredArrangementMustBeEditedButAFreshArrangementCanBeSaved(bool stored, bool fresh, bool canSave)
    {
        var editor = Editor(stored, fresh);
        Assert.Equal(canSave, editor.CanSave);
        Assert.False(editor.Edited);
        Assert.False(Editor(stored, fresh, null).CanSave);
        Assert.Equal(4, editor.EpisodeCount);
        Assert.Equal("Custom title", editor.DisplayTitle(editor.Active));
        Assert.Equal("Provider 2", editor.DisplayTitle(editor.Seasons[1].Id));
    }

    [Fact]
    public void AddRenameAndSplitKeepStableSeasonsAndSendAuthoredMetadata()
    {
        var editor = Editor();
        var first = editor.Active;
        Assert.Null(editor.SplitAt("a"));
        editor.Rename(first, " Revised ");
        var split = editor.SplitAt("b")!;
        Assert.Equal(split, editor.Active);
        Assert.Equal(["b", "c"], editor.ActiveEpisodes);
        Assert.Equal(2, editor.Number(split));
        var added = editor.Add();
        Assert.Equal(added, editor.Active);
        Assert.Empty(editor.ActiveEpisodes);
        Assert.True(editor.Edited);
        var save = editor.BuildSave();
        Assert.Equal(new EpisodeOrderChoice("tvdb", "dvd", "tmdb", "custom"), editor.Basis);
        Assert.Equal(("tvdb", "dvd", "tmdb"), (save.Provider, save.OrderId, save.FileOrder));
        Assert.Equal([1L, 2L, 3L, 4L, 0L], save.Seasons.Select(season => season.Number));
        Assert.Equal(("Revised", "Overview", "hero.webp"),
            (save.Seasons[0].Title, save.Seasons[0].Overview, save.Seasons[0].Poster!.Source));
        Assert.Equal(["a"], save.Seasons[0].Episodes);
        Assert.Equal(["s"], save.Seasons[^1].Episodes);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void DeleteChoosesPreviousOrNextAndPreservesOrdering(int index)
    {
        var editor = Editor();
        var deleted = editor.Seasons[index].Id;
        var remaining = editor.Seasons[1 - index].Id;
        Assert.True(editor.Activate(deleted));
        Assert.Equal(remaining, editor.Heir(deleted));
        Assert.True(editor.Delete(deleted));
        Assert.Equal(remaining, editor.Active);
        Assert.Equal(["a", "b", "c", "d"], editor.ActiveEpisodes);
        Assert.False(editor.Delete(remaining));
        Assert.False(editor.Delete(ArrangeSeasons.Specials));
    }

    [Fact]
    public void SelectionSupportsRangeClearAndMovingToSeasonsSpecialsAndANewSeason()
    {
        var editor = Editor();
        var first = editor.Active;
        Assert.Null(editor.MoveSelected(ArrangeSeasons.Specials));
        editor.SetSelected("a", true);
        editor.SetSelected("c", true, range: true);
        Assert.Equal(3, editor.Selected.Count);
        editor.Clear();
        editor.SetSelected("c", true);
        editor.SetSelected("b", true);
        Assert.Null(editor.MoveSelected(first));
        Assert.Null(editor.MoveSelected("unknown"));
        Assert.Equal((2, ArrangeSeasons.Specials), editor.MoveSelected(ArrangeSeasons.Specials)!.Value);
        Assert.Equal(["a"], editor.ActiveEpisodes);
        Assert.Equal(["s", "b", "c"], editor.Specials);
        editor.Activate(ArrangeSeasons.Specials);
        Assert.Null(editor.SplitAt("b"));
        editor.SetSelected("b", true);
        var moved = editor.MoveSelected(SeasonArrangementEditor.NewSeason)!.Value;
        Assert.Equal(3, editor.Number(moved.Target));
        Assert.Equal(["b"], editor.ActiveEpisodes);
        editor.SetSelected("b", true);
        editor.MoveSelected(first);
        Assert.Empty(editor.ActiveEpisodes);
        Assert.Equal(["a", "b"], editor.Seasons[0].EpisodeKeys);
    }

    [Fact]
    public void ANewSeasonFromSelectionIsInsertedAfterItsSourceAndStartsWithTheSelectedEpisodes()
    {
        var editor = Editor();
        var source = editor.Active;
        var remaining = editor.Seasons[1].Id;
        editor.SetSelected("d", true);
        editor.SetSelected("b", true);
        var moved = editor.MoveSelected(SeasonArrangementEditor.NewSeason)!.Value;
        Assert.Equal([source, moved.Target, remaining], editor.Seasons.Select(season => season.Id));
        Assert.Equal(["a", "c"], editor.Seasons[0].EpisodeKeys);
        Assert.Equal(["b"], editor.ActiveEpisodes);
        Assert.Empty(editor.Selected);
    }

    [Theory]
    [InlineData(EpisodeOrderSaveOutcome.Conflict, true)]
    [InlineData(EpisodeOrderSaveOutcome.SavedNotApplied, true)]
    [InlineData(EpisodeOrderSaveOutcome.NotSupported, false)]
    [InlineData(EpisodeOrderSaveOutcome.Refused, false)]
    [InlineData(EpisodeOrderSaveOutcome.SaveFailed, false)]
    [InlineData(EpisodeOrderSaveOutcome.Applied, false)]
    [InlineData(EpisodeOrderSaveOutcome.RenumberFailed, false)]
    [InlineData(EpisodeOrderSaveOutcome.RenumberUnconfirmed, false)]
    public void SaveOutcomesAdoptOnlyTheValidatorsThatCanBeRetried(EpisodeOrderSaveOutcome outcome, bool adopt)
    {
        var editor = Editor();
        editor.Rename(editor.Active, "Apart");
        editor.ObserveSave(new(outcome, "\"2\""));
        Assert.Equal(adopt ? "\"2\"" : "\"1\"", editor.ETag);
        Assert.Equal(adopt ? outcome : (EpisodeOrderSaveOutcome?)null, editor.Notice);
        Assert.Equal("Apart", editor.BuildSave().Seasons[0].Title);
        editor.BeginSave();
        Assert.Null(editor.Notice);
        Assert.True(editor.CanSave);
    }
}
