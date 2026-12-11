using System.Collections.ObjectModel;
using System.Collections.Specialized;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

/// <summary>
/// The catalog page reconciles a reread window by ID. It used to scan forward from the current position for every
/// card; it now looks the card up in an index built once. The earlier loop is kept here as an oracle.
/// </summary>
public sealed class CatalogWindowReconcilerTests
{
    [Fact]
    public void ReorderInsertRemoveAndEmptyKeepOrderAndInstances()
    {
        var a = Card("a", "A"); var b = Card("b", "B"); var c = Card("c", "C");
        var items = new ObservableCollection<MediaItem>([a, b, c]);

        CatalogWindowReconciler.Apply(items, [Card("c", "C"), Card("a", "A"), Card("x", "X")], replaceMatched: false);
        Assert.Equal(["c", "a", "x"], items.Select(item => item.ContentId));
        Assert.Same(c, items[0]); Assert.Same(a, items[1]); // not a metadata reread: the mounted cards stay
        Assert.DoesNotContain(b, items);

        var fresh = Card("c", "C renamed");
        CatalogWindowReconciler.Apply(items, [fresh, Card("a", "A")], replaceMatched: true);
        Assert.Equal(2, items.Count);
        Assert.Same(fresh, items[0]); // a metadata reread takes the fresh snapshot of a matched card
        Assert.NotSame(a, items[1]);

        CatalogWindowReconciler.Apply(items, [], replaceMatched: true);
        Assert.Empty(items);
    }

    [Fact]
    public void IdsMatchWithoutRegardToCase()
    {
        var mounted = Card("Movie:ABC", "A");
        var items = new ObservableCollection<MediaItem>([mounted]);
        CatalogWindowReconciler.Apply(items, [Card("movie:abc", "A")], replaceMatched: false);
        Assert.Single(items);
        Assert.Same(mounted, items[0]);
    }

    [Fact]
    public void RandomWindowsReconcileExactlyAsTheEarlierLoopDid()
    {
        var seeds = new Random(20261212);
        for (var round = 0; round < 600; round++)
        {
            var idPool = seeds.Next(1, 9); var replace = seeds.Next(2) == 0;
            var beforeSeed = seeds.Next(); var afterSeed = seeds.Next();
            var beforeCount = seeds.Next(0, 13); var afterCount = seeds.Next(0, 13);
            var legacy = new ObservableCollection<MediaItem>(Cards(beforeSeed, "old", beforeCount, idPool));
            var current = new ObservableCollection<MediaItem>(Cards(beforeSeed, "old", beforeCount, idPool));
            var legacyEvents = Record(legacy); var events = Record(current);

            LegacyApply(legacy, Cards(afterSeed, "new", afterCount, idPool), replace);
            CatalogWindowReconciler.Apply(current, Cards(afterSeed, "new", afterCount, idPool), replace);

            var label = $"round {round}";
            Assert.True(legacy.Select(Describe).SequenceEqual(current.Select(Describe)), label);
            Assert.True(legacyEvents.SequenceEqual(events), label);
        }
    }

    [Fact]
    public void AReversedLargeWindowIsOneMovePerCard()
    {
        const int count = 3000;
        var cards = Enumerable.Range(0, count).Select(i => Card("id" + i, "T" + i)).ToList();
        var items = new ObservableCollection<MediaItem>(cards);
        var operations = new List<NotifyCollectionChangedAction>();
        items.CollectionChanged += (_, args) => operations.Add(args.Action);
        CatalogWindowReconciler.Apply(items, Enumerable.Range(0, count).Select(i => Card("id" + (count - 1 - i), "T")).ToList(), replaceMatched: false);
        for (var i = 0; i < count; i++) Assert.Same(cards[count - 1 - i], items[i]);
        Assert.Equal(count - 1, operations.Count);
        Assert.All(operations, action => Assert.Equal(NotifyCollectionChangedAction.Move, action));
    }

    private static MediaItem Card(string id, string title) => new() { ContentId = id, Type = "movie", Title = title };

    private static List<MediaItem> Cards(int seed, string tag, int count, int idPool)
    {
        var random = new Random(seed);
        return Enumerable.Range(0, count).Select(i =>
        {
            var id = "id" + random.Next(idPool);
            return new MediaItem { ContentId = random.Next(3) == 0 ? id.ToUpperInvariant() : id, Type = "movie", Title = "T", PlayContentId = tag + i };
        }).ToList();
    }

    private static string Describe(MediaItem item) => item.ContentId + "|" + item.PlayContentId;

    private static List<(NotifyCollectionChangedAction Action, int Old, int New)> Record(ObservableCollection<MediaItem> collection)
    {
        var events = new List<(NotifyCollectionChangedAction, int, int)>();
        collection.CollectionChanged += (_, args) => events.Add((args.Action, args.OldStartingIndex, args.NewStartingIndex));
        return events;
    }

    // The loop as it stood in CatalogPage before the index: a forward scan from the current position for every card.
    private static void LegacyApply(ObservableCollection<MediaItem> items, IReadOnlyList<MediaItem> incoming, bool replaceMatched)
    {
        for (var index = 0; index < incoming.Count; index++)
        {
            var item = incoming[index];
            var existingIndex = index;
            while (existingIndex < items.Count && !string.Equals(
                items[existingIndex].ContentId, item.ContentId, StringComparison.OrdinalIgnoreCase))
                existingIndex++;
            if (existingIndex == items.Count) items.Insert(index, item);
            else
            {
                if (existingIndex != index) items.Move(existingIndex, index);
                if (replaceMatched) items[index] = item;
            }
        }
        while (items.Count > incoming.Count) items.RemoveAt(items.Count - 1);
    }
}
