using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;
using Xunit;

namespace SiloPlayer.Tests;

public class EpisodePlaybackInventoryTests
{
    private static Episode Row(string id, bool played = false, params (int Id, bool Unreadable)[] files) => new()
    {
        ContentId = id, UserData = new() { Played = played },
        Files = files.Select(file => new EpisodeFile { FileId = file.Id, Unreadable = file.Unreadable }).ToList(),
    };
    private static Dictionary<string, Episode> Inventory(params Episode[] rows) => rows.ToDictionary(row => row.ContentId);
    private static (int, bool)[] Files(Episode row) => row.Files.Select(file => (file.FileId, file.Unreadable == true)).ToArray();

    [Fact]
    public void AFileThatBecameUnreadableIsNoLongerPlayable()
    {
        var kept = EpisodePlaybackInventory.Reconcile(Inventory(Row("e1", false, (1, false)), Row("e2", false, (9, false))),
            [Row("e1", false, (1, false)), Row("e2")], [Row("e1", false, (1, true)), Row("e2")])!;
        Assert.Equal([(1, true)], Files(kept["e1"]));
        Assert.False(EpisodePlaybackInventory.IsPlayable(kept["e1"]));
        Assert.True(EpisodePlaybackInventory.IsPlayable(kept["e2"]));
    }

    [Fact]
    public void AFileThatBecameReadableOrArrivedIsPlayable()
    {
        var kept = EpisodePlaybackInventory.Reconcile(Inventory(Row("e1", false, (1, true)), Row("e2"), Row("e3", false, (9, false))),
            [Row("e1", false, (1, true)), Row("e2"), Row("e3")],
            [Row("e1", false, (1, false)), Row("e2", false, (2, false)), Row("e3")])!;
        Assert.All(new[] { "e1", "e2", "e3" }, id => Assert.True(EpisodePlaybackInventory.IsPlayable(kept[id])));
    }

    [Fact]
    public void AnotherLibrarysFileOutlivesTheLossOfThisLibrarys()
    {
        var kept = EpisodePlaybackInventory.Reconcile(Inventory(Row("both", false, (1, false), (9, false)), Row("own", false, (2, false))),
            [Row("both", false, (1, false)), Row("own", false, (2, false))], [Row("both"), Row("own")])!;
        Assert.Equal([(9, false)], Files(kept["both"]));
        Assert.Empty(kept["own"].Files);
    }

    [Fact]
    public void WithoutAnInventoryThereIsNothingToReconcile()
        => Assert.Null(EpisodePlaybackInventory.Reconcile(null, [Row("e1")], [Row("e1", false, (1, false))]));

    [Fact]
    public void TheFirstPlayableAndTheFirstUnwatchedPlayableEpisodeAreDifferentTargets()
    {
        Episode[] rows = [Row("missing"), Row("damaged", false, (1, true)), Row("seen", true, (2, false)), Row("next", false, (3, false))];
        Assert.Equal(new("seen", "next", true), EpisodePlaybackInventory.Targets(rows, null, pending: false));
        Assert.Equal(new("missing", "missing", true),
            EpisodePlaybackInventory.Targets(rows, Inventory(Row("missing", false, (9, false))), pending: false));
    }

    [Fact]
    public void AFullyWatchedSeasonStartsAPartyFromItsFirstPlayableEpisode()
        => Assert.Equal(new("e2", "e2", true), EpisodePlaybackInventory.Targets(
            [Row("e1"), Row("e2", true, (2, false)), Row("e3", true, (3, false))], null, pending: false));

    [Fact]
    public void APendingInventoryNamesNoEpisode()
    {
        Assert.Equal(new(null, null, true), EpisodePlaybackInventory.Targets([Row("e1"), Row("e2", false, (2, false))], null, pending: true));
        Assert.Equal(new(null, null, false), EpisodePlaybackInventory.Targets([Row("e1", false, (1, false))], null, pending: true));
    }

    [Fact]
    public void AnUnplayableSeasonHasNoTarget()
        => Assert.Equal(new(null, null, false), EpisodePlaybackInventory.Targets([Row("e1", false, (1, true)), Row("e2", false, (2, true))], null, pending: false));

    [Fact]
    public void ASeasonEntirelyOutsideTheLibraryWaitsForInventory()
    {
        Episode[] rows = [Row("e1", true), Row("e2")];
        Assert.Equal(new(null, null, true), EpisodePlaybackInventory.Targets(rows, null, pending: true));
        Assert.Equal(new(null, null, false), EpisodePlaybackInventory.Targets([Row("e1")], null, pending: true));
        Assert.Equal(new("e1", "e2", true), EpisodePlaybackInventory.Targets(rows,
            Inventory(Row("e1", true, (1, false)), Row("e2", false, (2, false))), pending: false));
    }

    [Fact]
    public void AnOlderServerWithoutFileInformationDecidesItself()
    {
        Episode[] rows = [Row("e1"), Row("e2")];
        Assert.Null(EpisodePlaybackInventory.Targets(rows, null, pending: false));
        Assert.Null(EpisodePlaybackInventory.Targets(rows, Inventory(Row("e1")), pending: false));
    }
}
