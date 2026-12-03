using SiloPlayer.Core.Models.Home;

namespace SiloPlayer.Core.Services;

[Flags]
public enum HomeSectionChange
{
    None = 0,
    Metadata = 1,
    Items = 2,
}

/// <summary>
/// Applies a refreshed Home response without replacing unchanged card objects
/// or the ObservableCollection mounted by the ItemsRepeater.
/// </summary>
public static class HomeSectionReconciler
{
    /// <summary>
    /// Returns whether the hero's materialized item snapshot still matches the
    /// visible prefix of the reconciled featured section.
    /// </summary>
    public static bool IsHeroSnapshotCurrent(
        IList<MediaItem>? snapshot,
        IList<MediaItem>? source,
        int itemLimit)
    {
        var sourceCount = source?.Count ?? 0;
        var visibleCount = itemLimit > 0
            ? Math.Min(itemLimit, sourceCount)
            : sourceCount;
        if ((snapshot?.Count ?? 0) != visibleCount)
            return false;

        for (var index = 0; index < visibleCount; index++)
        {
            if (!ReferenceEquals(snapshot![index], source![index]))
                return false;
        }

        return true;
    }

    public static HomeSectionChange Apply(HomeSectionWithItems current, HomeSectionWithItems incoming)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(incoming);

        var change = ApplyMetadata(current, incoming)
            ? HomeSectionChange.Metadata
            : HomeSectionChange.None;

        incoming.Items ??= [];
        // SectionRow applies this same surface to mounted cards. Normalize the
        // response before comparison too, or an omitted item_source makes every
        // unchanged Continue Watching/Next Up card appear different each time.
        if (incoming.SectionType is "continue_watching" or "next_up")
            foreach (var item in incoming.Items)
                item.ItemSource = incoming.SectionType;
        if (MediaItemCollectionReconciler.Apply(current.Items, incoming.Items))
            change |= HomeSectionChange.Items;
        // A row of collections has no items to reconcile: its cards are replaced as a list, and the mounted row is told as for a metadata change.
        if (!SameCollections(current.Collections, incoming.Collections))
        {
            current.Collections = [.. incoming.Collections];
            change |= HomeSectionChange.Metadata;
        }
        else RefreshPosterUrls(current.Collections, incoming.Collections);

        return change;
    }

    /// <summary>
    /// Unchanged cards stay mounted, but their presigned poster URLs expire: each takes the newer read's address and tells its card, so a
    /// poster that never arrived can be read again without rebuilding the row. This is not a change to the row.
    /// </summary>
    private static void RefreshPosterUrls(IReadOnlyList<SectionCollectionCard> current, IReadOnlyList<SectionCollectionCard> incoming)
    {
        for (var index = 0; index < current.Count; index++)
        {
            var mounted = current[index]; var next = incoming[index];
            if (ReferenceEquals(mounted, next) || string.Equals(mounted.PosterUrl, next.PosterUrl, StringComparison.Ordinal)) continue;
            mounted.PosterUrl = next.PosterUrl;
            mounted.NotifyPosterUrlChanged();
        }
    }

    /// <summary>The poster URL is presigned and changes on every read, so it does not make a card different.</summary>
    public static bool SameCollections(IReadOnlyList<SectionCollectionCard> current, IReadOnlyList<SectionCollectionCard> incoming)
    {
        if (current.Count != incoming.Count) return false;
        for (var index = 0; index < current.Count; index++)
        {
            var a = current[index]; var b = incoming[index];
            if (a.Id != b.Id || a.Source != b.Source || a.Title != b.Title || a.PosterThumbhash != b.PosterThumbhash
                || a.PosterIsCollage != b.PosterIsCollage || a.ItemCount != b.ItemCount || a.LibraryId != b.LibraryId || a.CreatorProfileId != b.CreatorProfileId) return false;
        }
        return true;
    }

    private static bool ApplyMetadata(HomeSectionWithItems current, HomeSectionWithItems incoming)
    {
        var changed = current.Id != incoming.Id
            || current.SectionType != incoming.SectionType
            || current.LibraryId != incoming.LibraryId
            || current.Title != incoming.Title
            || current.TitleKey != incoming.TitleKey
            || current.KeyedTitle != incoming.KeyedTitle
            || !Localization.SectionTitles.SameArguments(current.TitleArgs, incoming.TitleArgs)
            || current.Featured != incoming.Featured
            || current.ItemLimit != incoming.ItemLimit
            || current.TotalCount != incoming.TotalCount
            || current.IsCustom != incoming.IsCustom
            || current.Customized != incoming.Customized
            || current.LoadFailed != incoming.LoadFailed
            || current.HasMore != incoming.HasMore
            || current.HasReadWhole != incoming.HasReadWhole
            || current.ShownCount != incoming.ShownCount
            || current.CompletedOrder != incoming.CompletedOrder
            || current.ReadLanguageGeneration != incoming.ReadLanguageGeneration
            || current.LoadCompleted != incoming.LoadCompleted;

        current.Id = incoming.Id;
        current.SectionType = incoming.SectionType;
        current.LibraryId = incoming.LibraryId;
        current.Title = incoming.Title;
        current.TitleKey = incoming.TitleKey;
        current.TitleArgs = Localization.SectionTitles.CopyArguments(incoming.TitleArgs);
        current.KeyedTitle = incoming.KeyedTitle;
        current.Featured = incoming.Featured;
        current.ItemLimit = incoming.ItemLimit;
        current.TotalCount = incoming.TotalCount;
        current.IsCustom = incoming.IsCustom;
        current.Customized = incoming.Customized;
        current.LoadFailed = incoming.LoadFailed;
        current.LoadCompleted = incoming.LoadCompleted;
        current.HasMore = incoming.HasMore;
        current.HasReadWhole = incoming.HasReadWhole;
        current.ShownCount = incoming.ShownCount;
        current.CompletedOrder = incoming.CompletedOrder;
        current.ReadLanguageGeneration = incoming.ReadLanguageGeneration;
        return changed;
    }

}
