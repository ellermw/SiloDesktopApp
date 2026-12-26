using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Tv;

namespace SiloPlayer.Core.Services.Tv;

/// <summary>One row of cards on On Now: the favorites, a collection's channels, or those in no collection.</summary>
/// <param name="Filter">What the shelf's cards are read by, and what "See all" narrows the page to.</param>
public sealed record OnNowShelf(string Id, string Name, int Count, TvListFilter Filter)
{
    /// <summary>Cards a shelf reads at a time; browsing it reads one more page, and "See all" opens the rest.</summary>
    public const int PageSize = 8;
    /// <summary>Cards it shows while its first ones are read: the shelf keeps its height.</summary>
    public const int Placeholders = 4;

    /// <summary>"Other channels" is not a rail: it is the card grid at the foot, and has nothing to narrow the page to.</summary>
    public bool IsOther => Filter.Uncollected;
}

/// <summary>The shelves, from what the page knows without reading channels (WebUI <c>useOnNowShelves</c>).</summary>
public static class OnNowShelves
{
    /// <summary>Whether there is a shelf besides the channels in none. Without one, the page is cards.</summary>
    public static bool Any(int favorites, IEnumerable<TvCollection> collections) => favorites > 0 || collections.Any(collection => collection.ChannelCount > 0);

    /// <summary>Favorites, each collection in the administrator's order, then the rest. A shelf with nothing in it is not there.</summary>
    public static IReadOnlyList<OnNowShelf> Of(int favorites, IEnumerable<TvCollection> collections, int uncollected)
    {
        var shelves = new List<OnNowShelf>();
        if (favorites > 0)
            shelves.Add(new("favorites", AppStrings.Get("web.tv.guide.favorites", null, "Favorites"), favorites, new() { FavoritesOnly = true }));
        foreach (var collection in collections)
            if (collection.ChannelCount > 0) shelves.Add(new(collection.Id, collection.Name, collection.ChannelCount, new() { CollectionId = collection.Id }));
        if (uncollected > 0)
            shelves.Add(new("other", AppStrings.Get("web.tv.onNow.otherChannels", null, "Other channels"), uncollected, new() { Uncollected = true }));
        return shelves;
    }
}
