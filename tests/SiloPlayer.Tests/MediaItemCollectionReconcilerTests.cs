using System.Collections.ObjectModel;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public sealed class MediaItemCollectionReconcilerTests
{
    [Fact]
    public void ReprojectingTheSameCardsSkipsRenderComparisonsAndReorderStorage()
    {
        var cards = Enumerable.Range(0, 1200).Select(i => Item(i.ToString(), "Title")).ToArray();
        var mounted = new ObservableCollection<MediaItem>(cards);
        var comparisons = 0;
        Action count = () => comparisons++;
        MediaItemCollectionReconciler.Apply(mounted, cards, count);
        var start = GC.GetAllocatedBytesForCurrentThread();
        var changed = MediaItemCollectionReconciler.Apply(mounted, cards, count);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.False(changed);
        Assert.Equal(0, comparisons);
        Assert.True(allocated < 1024, $"Unchanged row allocated {allocated} bytes");
    }

    [Fact]
    public void ChangedResultReplacesOnlyThatItemWithoutResettingTheCollection()
    {
        var unchanged = Item("movie-1", "Movie 1");
        var changed = Item("movie-2", "Movie 2");
        var current = new ObservableCollection<MediaItem>([unchanged, changed]);
        var incomingChanged = Item("movie-2", "Movie 2");
        incomingChanged.PositionSeconds = 120;

        var didChange = MediaItemCollectionReconciler.Apply(
            current,
            [Item("movie-1", "Movie 1"), incomingChanged]);

        Assert.True(didChange);
        Assert.Same(unchanged, current[0]);
        Assert.Same(incomingChanged, current[1]);
    }

    [Fact]
    public void IdenticalResultsKeepMountedItemInstances()
    {
        var first = Item("movie-1", "Movie 1");
        var second = Item("movie-2", "Movie 2");
        var current = new ObservableCollection<MediaItem>([first, second]);

        var didChange = MediaItemCollectionReconciler.Apply(
            current,
            [Item("movie-1", "Movie 1"), Item("movie-2", "Movie 2")]);

        Assert.False(didChange);
        Assert.Same(first, current[0]);
        Assert.Same(second, current[1]);
    }

    [Fact]
    public void KeepUnchangedPutsHeldItemsBackByIdAndLeavesChangedAndNewRows()
    {
        var first = Item("movie-1", "Movie 1"); first.PosterUrl = "/api/v2/artwork/one.jpg?exp=1&sig=old";
        var second = Item("movie-2", "Movie 2");
        var held = new Dictionary<string, MediaItem> { ["movie-1"] = first, ["movie-2"] = second };
        var resigned = 0;
        first.ArtworkUrlsChanged += (_, _) => resigned++;
        var moved = Item("movie-1", "Movie 1"); moved.PosterUrl = "/api/v2/artwork/one.jpg?exp=2&sig=new";
        var renamed = Item("movie-2", "Movie 2, renamed"); var added = Item("movie-3", "Movie 3");
        List<MediaItem> fetched = [added, renamed, moved];
        MediaItemCollectionReconciler.KeepUnchanged(held, fetched);
        Assert.Same(added, fetched[0]);
        Assert.Same(renamed, fetched[1]);
        Assert.Same(first, fetched[2]);
        Assert.Equal("/api/v2/artwork/one.jpg?exp=2&sig=new", first.PosterUrl);
        Assert.Equal(1, resigned);
    }

    [Theory]
    [InlineData("sig")]
    [InlineData("token")]
    [InlineData("se")]
    [InlineData("sp")]
    [InlineData("spr")]
    [InlineData("sr")]
    [InlineData("sv")]
    [InlineData("Signature")]
    [InlineData("Expires")]
    [InlineData("X-Amz-Signature")]
    [InlineData("X-Goog-Signature")]
    public void UnknownArtworkQueryFieldsCanSelectDifferentPictures(string field)
    {
        var url = "https://cdn.example.test/poster.jpg?" + field + "=";
        LibraryArtworkUsesTheSameIdentityAsTheBitmap(url + "small", url + "large", false);
    }

    [Theory]
    [InlineData("https://fixture.invalid/one.jpg?st=old", "https://fixture.invalid/one.jpg?st=new", false)]
    [InlineData("https://cdn.example.test/api/v2/artwork/a?exp=1&sig=a", "https://cdn.example.test/api/v2/artwork/a?exp=2&sig=b", false)]
    [InlineData("/api/v2/artwork/a?st=1&exp=1&sig=a", "/api/v2/artwork/a?st=2&exp=2&sig=b", false)]
    [InlineData("/api/v2/artwork/a?exp=1", "/api/v2/artwork/a?exp=2", false)]
    [InlineData("https://cdn.example.test/movie.jpg?v=1", "https://cdn.example.test/movie.jpg?v=2", false)]
    [InlineData("https://cdn.example.test/movie.jpg?sig=a&width=300", "https://cdn.example.test/movie.jpg?width=600&sig=b", false)]
    [InlineData("https://cdn.example.test/movie.jpg?v=1&X-Amz-Signature=a", "https://cdn.example.test/movie.jpg?X-Amz-Signature=b&v=1", false)]
    [InlineData("https://fixture.s3.amazonaws.com/movie.jpg?v=1&X-Amz-Signature=a", "https://fixture.s3.amazonaws.com/movie.jpg?X-Amz-Signature=b&v=1", true)]
    [InlineData("/api/v2/artwork/movie.jpg?exp=1&sig=a", "/api/v2/artwork/movie.jpg?exp=2&sig=b", true)]
    public void LibraryArtworkUsesTheSameIdentityAsTheBitmap(string previous, string next, bool retained)
    {
        var mounted = Item("movie", "Movie"); mounted.PosterUrl = previous;
        var incoming = Item("movie", "Movie"); incoming.PosterUrl = next;
        List<MediaItem> fetched = [incoming];
        MediaItemCollectionReconciler.KeepUnchanged(new Dictionary<string, MediaItem> { ["movie"] = mounted }, fetched);
        Assert.Same(retained ? mounted : incoming, fetched[0]);
        Assert.Equal(next, fetched[0].PosterUrl);
        Assert.Equal(!retained, LibraryPosterBinding.RequiresReload(mounted, fetched[0]));
    }

    [Theory]
    [InlineData("authors")]
    [InlineData("episode-labels")]
    [InlineData("air-date")]
    [InlineData("advisory-age")]
    public void AFieldTheCardDrawsIsAChange(string field)
    {
        var mounted = Item("item", "Title"); mounted.Authors = ["Author"];
        var same = Item("item", "Title"); same.Authors = ["Author"];
        var changed = Item("item", "Title"); changed.Authors = field == "authors" ? ["Author", "Second author"] : ["Author"];
        if (field == "episode-labels") changed.EpisodeLabels = "air_date";
        if (field == "air-date") changed.AirDate = "2026-12-25";
        if (field == "advisory-age") changed.AdvisoryAge = 13;
        var current = new ObservableCollection<MediaItem>([mounted]);
        Assert.False(MediaItemCollectionReconciler.Apply(current, [same]));
        Assert.Same(mounted, current[0]);
        Assert.True(MediaItemCollectionReconciler.Apply(current, [changed]));
        Assert.Same(changed, current[0]);
    }

    [Theory]
    [InlineData("pending-language")]
    [InlineData("translation-fields")]
    [InlineData("poster-provenance")]
    [InlineData("backdrop-provenance")]
    [InlineData("in-progress")]
    public void PresentationStateChangePublishesEvenWhenTextAndArtworkAreIdentical(string field)
    {
        var mounted = Item("episode", "Unchanged title"); mounted.Type = "episode";
        mounted.PosterUrl = "https://fixture.invalid/poster.jpg";
        mounted.BackdropUrl = "https://fixture.invalid/backdrop.jpg";
        mounted.UserState = new() { Played = false, IsInProgress = false };
        var incoming = Item("episode", "Unchanged title"); incoming.Type = "episode";
        incoming.PosterUrl = mounted.PosterUrl; incoming.BackdropUrl = mounted.BackdropUrl;
        incoming.UserState = new() { Played = false, IsInProgress = false };
        switch (field)
        {
            case "pending-language": incoming.PendingTranslationLanguage = "fr"; break;
            case "translation-fields": incoming.MachineTranslatedFields = ["overview"]; break;
            case "poster-provenance": incoming.PosterIsEpisodeStill = true; break;
            case "backdrop-provenance": incoming.BackdropIsEpisodeStill = false; break;
            case "in-progress": incoming.UserState.IsInProgress = true; break;
        }
        var current = new ObservableCollection<MediaItem>([mounted]);
        var notifications = new List<System.Collections.Specialized.NotifyCollectionChangedAction>();
        current.CollectionChanged += (_, args) => notifications.Add(args.Action);
        Assert.True(MediaItemCollectionReconciler.Apply(current, [incoming]));
        Assert.Same(incoming, current[0]);
        Assert.Equal([System.Collections.Specialized.NotifyCollectionChangedAction.Replace], notifications);
        Assert.False(MediaItemCollectionReconciler.Apply(current, [incoming]));
        Assert.Single(notifications);
    }

    [Fact]
    public void EquivalentNewPresentationFieldsKeepMountedReferenceForFreshResponses()
    {
        MediaItem Create() => new()
        {
            ContentId = "episode", Type = "episode", Title = "Unchanged title",
            PendingTranslationLanguage = "fr", MachineTranslatedFields = ["overview"],
            PosterIsEpisodeStill = true, BackdropIsEpisodeStill = false,
            UserState = new() { IsInProgress = true },
        };
        var mounted = Create(); var current = new ObservableCollection<MediaItem>([mounted]);
        Assert.False(MediaItemCollectionReconciler.Apply(current, [Create()]));
        Assert.Same(mounted, current[0]);
    }

    [Theory]
    [InlineData("Id")]
    [InlineData("LibraryId")]
    [InlineData("Title")]
    [InlineData("Overview")]
    [InlineData("MovieCount")]
    [InlineData("PlayedCount")]
    [InlineData("FirstYear")]
    [InlineData("LastYear")]
    [InlineData("PosterUrl")]
    [InlineData("PosterThumbhash")]
    [InlineData("BackdropUrl")]
    [InlineData("BackdropThumbhash")]
    [InlineData("removed")]
    public void BoxSetSummaryChangesReplaceTheAggregateCard(string field)
    {
        var mounted = Aggregate(); var incoming = Aggregate();
        var current = new ObservableCollection<MediaItem>([mounted]);
        if (field == "removed") incoming.BoxSet = null;
        else
        {
            var property = typeof(SiloPlayer.Core.Models.Catalog.BoxSetSummary).GetProperty(field)!;
            property.SetValue(incoming.BoxSet, property.PropertyType == typeof(int) ? (object)9 : "changed");
        }
        var notifications = new List<System.Collections.Specialized.NotifyCollectionChangedAction>();
        current.CollectionChanged += (_, args) => notifications.Add(args.Action);

        Assert.True(MediaItemCollectionReconciler.Apply(current, [incoming]));
        Assert.Same(incoming, current[0]);
        Assert.Equal([System.Collections.Specialized.NotifyCollectionChangedAction.Replace], notifications);
    }

    [Fact]
    public void EquivalentBoxSetSummariesKeepTheMountedAggregate()
    {
        var mounted = Aggregate(); var current = new ObservableCollection<MediaItem>([mounted]);
        Assert.False(MediaItemCollectionReconciler.Apply(current, [Aggregate()]));
        Assert.Same(mounted, current[0]);
        var incoming = Aggregate(); incoming.BoxSet = null;
        var withoutSummary = Aggregate(); withoutSummary.BoxSet = null;
        Assert.True(MediaItemCollectionReconciler.Apply(current, [withoutSummary]));
        Assert.False(MediaItemCollectionReconciler.Apply(current, [incoming]));
        Assert.True(MediaItemCollectionReconciler.Apply(current, [Aggregate()]));
    }

    // ---- Equivalence with the earlier reconciler -------------------------------------------------------------
    // The reconciler used to look every card up with a forward scan of the collection. It now looks cards up in an
    // index built once. These tests keep the earlier algorithm as an oracle and require the same final order, the
    // same kept instances and the same sequence of collection notifications.

    [Fact]
    public void ReorderInsertRemoveAndReplaceKeepTheOrderAndUnchangedInstances()
    {
        var a = Item("a", "A"); var b = Item("b", "B"); var c = Item("c", "C"); var d = Item("d", "D");
        var current = new ObservableCollection<MediaItem>([a, b, c, d]);

        // Reorder: the mounted instances move, nothing is replaced.
        Assert.True(MediaItemCollectionReconciler.Apply(current, [Item("d", "D"), Item("a", "A"), Item("c", "C"), Item("b", "B")]));
        Assert.Equal(["d", "a", "c", "b"], current.Select(item => item.ContentId));
        Assert.Same(d, current[0]); Assert.Same(a, current[1]); Assert.Same(c, current[2]); Assert.Same(b, current[3]);

        // Insert in the middle and at the end, remove from the front.
        var inserted = Item("x", "X"); var appended = Item("y", "Y");
        Assert.True(MediaItemCollectionReconciler.Apply(current, [Item("a", "A"), inserted, Item("c", "C"), Item("b", "B"), appended]));
        Assert.Equal(["a", "x", "c", "b", "y"], current.Select(item => item.ContentId));
        Assert.Same(a, current[0]); Assert.Same(inserted, current[1]); Assert.Same(c, current[2]);
        Assert.Same(b, current[3]); Assert.Same(appended, current[4]);

        // Replace: a changed title replaces only that card.
        var retitled = Item("c", "C renamed");
        Assert.True(MediaItemCollectionReconciler.Apply(current, [Item("a", "A"), Item("x", "X"), retitled, Item("b", "B"), Item("y", "Y")]));
        Assert.Same(a, current[0]); Assert.Same(inserted, current[1]); Assert.Same(retitled, current[2]);
        Assert.Same(b, current[3]); Assert.Same(appended, current[4]);

        // Remove from the end and the middle; then empty.
        Assert.True(MediaItemCollectionReconciler.Apply(current, [Item("a", "A"), Item("b", "B")]));
        Assert.Equal(["a", "b"], current.Select(item => item.ContentId));
        Assert.Same(a, current[0]); Assert.Same(b, current[1]);
        Assert.True(MediaItemCollectionReconciler.Apply(current, []));
        Assert.Empty(current);
        Assert.False(MediaItemCollectionReconciler.Apply(current, []));
    }

    [Fact]
    public void RepeatedIdsAreMatchedInOrderAndEverySourceCardIsUsedOnce()
    {
        var first = Item("dup", "Same"); var second = Item("dup", "Same"); var other = Item("other", "Other");
        var current = new ObservableCollection<MediaItem>([first, other, second]);
        var freshOne = Item("dup", "Same"); var freshTwo = Item("dup", "Same");
        Assert.True(MediaItemCollectionReconciler.Apply(current, [freshOne, freshTwo, Item("other", "Other")]));
        Assert.Equal(["dup", "dup", "other"], current.Select(item => item.ContentId));
        Assert.Same(first, current[0]); Assert.Same(second, current[1]); Assert.Same(other, current[2]);
    }

    [Fact]
    public void ReconcilingIntoAnEmptyOrFromAnEmptyCollectionBuildsExactlyTheIncomingList()
    {
        var current = new ObservableCollection<MediaItem>();
        Assert.False(MediaItemCollectionReconciler.Apply(current, []));
        var incoming = new[] { Item("a", "A"), Item("b", "B") };
        Assert.True(MediaItemCollectionReconciler.Apply(current, incoming));
        Assert.Same(incoming[0], current[0]); Assert.Same(incoming[1], current[1]);
    }

    [Fact]
    public void RandomResultSetsReconcileExactlyAsTheEarlierAlgorithmDid()
    {
        var seeds = new Random(20261211);
        for (var round = 0; round < 600; round++)
        {
            var idPool = seeds.Next(1, 9);
            var beforeSeed = seeds.Next(); var afterSeed = seeds.Next();
            var beforeCount = seeds.Next(0, 13); var afterCount = seeds.Next(0, 13);
            // Both runs start from copies of the same cards, so a card can be named by its tag.
            var legacy = new ObservableCollection<MediaItem>(RandomCards(beforeSeed, "old", beforeCount, idPool));
            var current = new ObservableCollection<MediaItem>(RandomCards(beforeSeed, "old", beforeCount, idPool));
            var legacyIncoming = RandomCards(afterSeed, "new", afterCount, idPool);
            var incoming = RandomCards(afterSeed, "new", afterCount, idPool);
            var legacyEvents = Record(legacy); var events = Record(current);

            var legacyChanged = LegacyApply(legacy, legacyIncoming);
            var changed = MediaItemCollectionReconciler.Apply(current, incoming);

            var label = $"round {round}";
            Assert.True(legacyChanged == changed, label);
            Assert.True(legacy.Select(Describe).SequenceEqual(current.Select(Describe)), label);
            Assert.True(legacyEvents.SequenceEqual(events), label);
        }
    }

    private static List<MediaItem> RandomCards(int seed, string tag, int count, int idPool)
    {
        var random = new Random(seed);
        return Enumerable.Range(0, count).Select(i => new MediaItem
        {
            ContentId = "id" + random.Next(idPool), Type = "movie", Title = random.Next(2) == 0 ? "A" : "B",
            PosterUrl = new[] { null, "p1", "p1?v=2", "p2" }[random.Next(4)], PlayContentId = tag + i,
        }).ToList();
    }
    [Fact]
    public void ReversingALargeLoadedWindowCostsLinearComparisonsNotQuadratic()
    {
        const int count = 2000;
        var cards = Enumerable.Range(0, count).Select(i => Item("id" + i, "Title " + i)).ToList();
        var current = new ObservableCollection<MediaItem>(cards);
        var incoming = Enumerable.Range(0, count).Select(i => Item("id" + (count - 1 - i), "Title " + (count - 1 - i))).ToList();
        var operations = 0;
        current.CollectionChanged += (_, _) => operations++;
        var comparisons = 0;

        Assert.True(MediaItemCollectionReconciler.Apply(current, incoming, () => comparisons++));

        // The result is the reversed list and every mounted card kept its instance.
        for (var i = 0; i < count; i++) Assert.Same(cards[count - 1 - i], current[i]);
        // A reversal is one move per card except the last; nothing is replaced, inserted or removed.
        Assert.Equal(count - 1, operations);
        // One comparison to test the card in place and one to confirm the card found: about 2 per card.
        Assert.True(comparisons <= 3 * count, $"{comparisons} comparisons for {count} cards");

        // The earlier forward scan needed on the order of count^2 / 2 comparisons for the same input.
        var legacyComparisons = 0;
        var legacy = new ObservableCollection<MediaItem>(cards.Select(card => Item(card.ContentId, card.Title)));
        LegacyApply(legacy, incoming.Select(card => Item(card.ContentId, card.Title)).ToList(), () => legacyComparisons++);
        Assert.True(legacyComparisons > 100 * comparisons, $"{legacyComparisons} earlier vs {comparisons} now");
    }

    [Fact]
    public void ReplacingEveryCardCostsLinearComparisons()
    {
        const int count = 2000;
        var current = new ObservableCollection<MediaItem>(Enumerable.Range(0, count).Select(i => Item("old" + i, "Old " + i)));
        var incoming = Enumerable.Range(0, count).Select(i => Item("new" + i, "New " + i)).ToList();
        var comparisons = 0;
        Assert.True(MediaItemCollectionReconciler.Apply(current, incoming, () => comparisons++));
        Assert.Equal(incoming.Select(card => card.ContentId), current.Select(card => card.ContentId));
        Assert.True(comparisons <= 2 * count, $"{comparisons} comparisons for {count} cards");
    }

    private static List<(System.Collections.Specialized.NotifyCollectionChangedAction Action, int Old, int New)> Record(ObservableCollection<MediaItem> collection)
    {
        var events = new List<(System.Collections.Specialized.NotifyCollectionChangedAction, int, int)>();
        collection.CollectionChanged += (_, args) => events.Add((args.Action, args.OldStartingIndex, args.NewStartingIndex));
        return events;
    }

    private static string Describe(MediaItem item) => $"{item.ContentId}|{item.Title}|{item.PlayContentId}|{item.PosterUrl}";

    // The reconciler as it was before the lookup index: a forward scan of the collection for every changed position.
    // Only the fields these tests vary are compared; the production comparison is a superset of them.
    private static bool LegacyApply(ObservableCollection<MediaItem> current, IReadOnlyList<MediaItem> incoming, Action? compared = null)
    {
        bool Same(MediaItem left, MediaItem right)
        {
            compared?.Invoke();
            return left.ContentId == right.ContentId && left.Type == right.Type && left.Title == right.Title
                && StripQuery(left.PosterUrl) == StripQuery(right.PosterUrl);
        }
        var changed = false;
        for (var targetIndex = 0; targetIndex < incoming.Count; targetIndex++)
        {
            var next = incoming[targetIndex];
            if (targetIndex < current.Count && Same(current[targetIndex], next))
            {
                if (LegacyRefresh(current[targetIndex], next)) changed = true;
                continue;
            }
            var equivalentIndex = LegacyFind(current, targetIndex + 1, item => Same(item, next));
            if (equivalentIndex >= 0)
            {
                current.Move(equivalentIndex, targetIndex);
                LegacyRefresh(current[targetIndex], next);
                changed = true;
                continue;
            }
            var sameContentIndex = LegacyFind(current, targetIndex, item => item.ContentId == next.ContentId);
            if (sameContentIndex >= 0)
            {
                if (sameContentIndex != targetIndex) current.Move(sameContentIndex, targetIndex);
                current[targetIndex] = next;
            }
            else current.Insert(targetIndex, next);
            changed = true;
        }
        while (current.Count > incoming.Count) { current.RemoveAt(current.Count - 1); changed = true; }
        return changed;
    }

    private static int LegacyFind(IReadOnlyList<MediaItem> items, int start, Func<MediaItem, bool> predicate)
    {
        for (var i = Math.Max(0, start); i < items.Count; i++) if (predicate(items[i])) return i;
        return -1;
    }

    private static bool LegacyRefresh(MediaItem current, MediaItem incoming)
    {
        var changed = !string.Equals(current.PosterUrl, incoming.PosterUrl, StringComparison.Ordinal);
        current.PosterUrl = incoming.PosterUrl;
        return changed;
    }

    private static string StripQuery(string? url) => (url ?? "").Split('?', '#')[0];

    private static MediaItem Aggregate() => new()
    {
        ContentId = "box_set:7", Type = "box_set", Title = "Collection",
        BoxSet = new()
        {
            Id = "7", LibraryId = "12", Title = "Collection", Overview = "Overview",
            MovieCount = 3, PlayedCount = 1, FirstYear = 2001, LastYear = 2011,
            PosterUrl = "https://fixture.invalid/poster.jpg", PosterThumbhash = "poster",
            BackdropUrl = "https://fixture.invalid/backdrop.jpg", BackdropThumbhash = "backdrop",
        },
    };

    private static MediaItem Item(string id, string title) => new()
    {
        ContentId = id,
        Type = "movie",
        Title = title,
    };
}
