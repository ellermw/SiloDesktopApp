using System.Collections.ObjectModel;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public class HomeSectionReconcilerTests
{
    [Fact]
    public void LibraryScopeSurvivesTheSnapshotAndRefreshesWithoutReplacingCards()
    {
        var incoming = System.Text.Json.JsonSerializer.Deserialize<HomeSectionWithItems>(
            """{"library_id":"42"}""")!;
        var current = HomeSectionDedupe.Snapshot(incoming);
        Assert.Equal(42, current.LibraryId);
        var items = current.Items;

        incoming.LibraryId = 43;
        Assert.Equal(HomeSectionChange.Metadata, HomeSectionReconciler.Apply(current, incoming));
        Assert.Equal(43, current.LibraryId);

        incoming.LibraryId = null;
        Assert.Equal(HomeSectionChange.Metadata, HomeSectionReconciler.Apply(current, incoming));
        Assert.Null(current.LibraryId);
        Assert.Same(items, current.Items);
    }

    [Fact]
    public void IdenticalPayloadKeepsTheMountedCollectionAndItemInstances()
    {
        var currentItem = Item("movie-1", "Movie", "https://images.test/poster.jpg?old-signature");
        var current = Section(currentItem);
        var incoming = Section(Item("movie-1", "Movie", "https://images.test/poster.jpg?old-signature"));
        var mountedItems = current.Items;

        var result = HomeSectionReconciler.Apply(current, incoming);

        Assert.Equal(HomeSectionChange.None, result);
        Assert.Same(mountedItems, current.Items);
        Assert.Same(currentItem, current.Items[0]);
    }

    [Fact]
    public void RefreshedSignedArtworkUrlUpdatesMountedCardWithoutReplacingIt()
    {
        var currentItem = Item(
            "movie-1",
            "Movie",
            "https://images.test/poster.jpg?X-Amz-Signature=expired");
        currentItem.BackdropUrl = "https://images.test/backdrop.jpg?X-Amz-Signature=expired";
        currentItem.LogoUrl = "https://images.test/logo.png?X-Amz-Signature=expired";
        var current = Section(currentItem);
        var incomingItem = Item(
            "movie-1",
            "Movie",
            "https://images.test/poster.jpg?X-Amz-Signature=fresh");
        incomingItem.BackdropUrl = "https://images.test/backdrop.jpg?X-Amz-Signature=fresh";
        incomingItem.LogoUrl = "https://images.test/logo.png?X-Amz-Signature=fresh";

        var result = HomeSectionReconciler.Apply(current, Section(incomingItem));

        Assert.Equal(HomeSectionChange.Items, result);
        Assert.Same(currentItem, current.Items[0]);
        Assert.Equal(incomingItem.PosterUrl, currentItem.PosterUrl);
        Assert.Equal(incomingItem.BackdropUrl, currentItem.BackdropUrl);
        Assert.Equal(incomingItem.LogoUrl, currentItem.LogoUrl);
    }

    [Fact]
    public void RefreshedSignedArtworkUrlDoesNotReplaceTheMountedCard()
    {
        var mountedItem = Item(
            "movie-1",
            "Movie",
            "https://images.test/poster.jpg?X-Amz-Signature=expired");
        var current = Section(mountedItem);
        var incoming = Section(Item(
            "movie-1",
            "Movie",
            "https://images.test/poster.jpg?X-Amz-Signature=fresh"));
        System.Collections.Specialized.NotifyCollectionChangedEventArgs? notification = null;
        current.Items.CollectionChanged += (_, args) => notification = args;

        var result = HomeSectionReconciler.Apply(current, incoming);

        Assert.Equal(HomeSectionChange.Items, result);
        Assert.Null(notification);
        Assert.Same(mountedItem, current.Items[0]);
    }

    [Theory]
    [InlineData("continue_watching")]
    [InlineData("next_up")]
    public void OmittedItemSourceDoesNotReplaceCardsNormalizedByTheRow(string surface)
    {
        var item = Item("episode-1", "Episode");
        item.ItemSource = surface;
        var current = Section(item);
        current.SectionType = surface;
        var incoming = Section(Item("episode-1", "Episode"));
        incoming.SectionType = surface;
        var notifications = 0;
        current.Items.CollectionChanged += (_, _) => notifications++;

        Assert.Equal(HomeSectionChange.None, HomeSectionReconciler.Apply(current, incoming));
        Assert.Equal(0, notifications);
        Assert.Same(item, current.Items[0]);
        Assert.Equal(surface, current.Items[0].ItemSource);
    }

    [Fact]
    public void ChangedProgressReplacesOnlyTheChangedCard()
    {
        var first = Item("episode-1", "Episode 1");
        var second = Item("episode-2", "Episode 2");
        var current = Section(first, second);
        var incomingFirst = Item("episode-1", "Episode 1");
        incomingFirst.PositionSeconds = 420;
        incomingFirst.DurationSeconds = 1800;
        var incomingSecond = Item("episode-2", "Episode 2");

        var result = HomeSectionReconciler.Apply(current, Section(incomingFirst, incomingSecond));

        Assert.Equal(HomeSectionChange.Items, result);
        Assert.Same(incomingFirst, current.Items[0]);
        Assert.Same(second, current.Items[1]);
    }

    [Fact]
    public void NewlyScannedItemIsInsertedWithoutReplacingExistingCards()
    {
        var first = Item("movie-1", "Movie 1");
        var second = Item("movie-2", "Movie 2");
        var current = Section(first, second);
        var added = Item("movie-3", "Movie 3");

        var result = HomeSectionReconciler.Apply(
            current,
            Section(Item("movie-1", "Movie 1"), added, Item("movie-2", "Movie 2")));

        Assert.Equal(HomeSectionChange.Metadata | HomeSectionChange.Items, result);
        Assert.Same(first, current.Items[0]);
        Assert.Same(added, current.Items[1]);
        Assert.Same(second, current.Items[2]);
    }

    [Fact]
    public void SectionMetadataChangesAreReportedSeparately()
    {
        var current = Section(Item("movie-1", "Movie"));
        var incoming = Section(Item("movie-1", "Movie"));
        incoming.TotalCount = 42;

        var result = HomeSectionReconciler.Apply(current, incoming);

        Assert.Equal(HomeSectionChange.Metadata, result);
        Assert.Equal(42, current.TotalCount);
    }

    [Fact]
    public void HeroSnapshotBecomesStaleWhenAVisibleReconciledItemIsReplaced()
    {
        var first = Item("movie-1", "Movie 1");
        var changed = Item("movie-1", "Movie 1");
        changed.PositionSeconds = 120;
        var source = new[] { changed, Item("movie-2", "Movie 2") };
        var mountedSnapshot = new[] { first, source[1] };

        var isCurrent = HomeSectionReconciler.IsHeroSnapshotCurrent(
            mountedSnapshot,
            source,
            itemLimit: 2);

        Assert.False(isCurrent);
    }

    [Fact]
    public void HeroSnapshotIgnoresReconciledItemsBeyondItsVisibleLimit()
    {
        var first = Item("movie-1", "Movie 1");
        var second = Item("movie-2", "Movie 2");
        var mountedSnapshot = new[] { first, second };
        var source = new[] { first, second, Item("movie-3", "Movie 3") };

        var isCurrent = HomeSectionReconciler.IsHeroSnapshotCurrent(
            mountedSnapshot,
            source,
            itemLimit: 2);

        Assert.True(isCurrent);
    }

    private static HomeSectionWithItems Section(params MediaItem[] items) => new()
    {
        Id = "recently-added",
        SectionType = "recently_added",
        Title = "Recently Added",
        ItemLimit = 20,
        TotalCount = items.Length,
        LoadCompleted = true,
        Items = new ObservableCollection<MediaItem>(items),
    };

    private static MediaItem Item(string id, string title, string? posterUrl = null) => new()
    {
        ContentId = id,
        Type = id.StartsWith("episode", StringComparison.Ordinal) ? "episode" : "movie",
        Title = title,
        PosterUrl = posterUrl,
    };
}
