using System.Collections.ObjectModel;
using System.Text.Json;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.Home;

namespace SiloPlayer.Core.Services;

/// <summary>
/// Reconciles a refreshed media result set in place so unchanged mounted cards
/// retain their object identity while changed, moved, inserted, and removed
/// results still notify the observable collection.
/// </summary>
public static class MediaItemCollectionReconciler
{
    public static bool Apply(
        ObservableCollection<MediaItem> current,
        IReadOnlyList<MediaItem> incoming)
        => Apply(current, incoming, onCompare: null);

    /// <param name="onCompare">Called once for every full render comparison, so a test can bound the work.</param>
    internal static bool Apply(
        ObservableCollection<MediaItem> current,
        IReadOnlyList<MediaItem> incoming,
        Action? onCompare)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(incoming);

        bool Equivalent(MediaItem left, MediaItem right)
        {
            if (ReferenceEquals(left, right)) return true;
            onCompare?.Invoke();
            return RenderEquivalent(left, right);
        }

        // Home revisits earlier rows when another row arrives. The mounted
        // prefix often consists of the very same cards. Avoid building a
        // reorder index (and a lookup closure per card) for this common case.
        var changed = false;
        var first = 0;
        while (first < current.Count && first < incoming.Count)
        {
            var mounted = current[first];
            var next = incoming[first];
            if (!Equivalent(mounted, next)) break;
            if (!ReferenceEquals(mounted, next)) changed |= RefreshVolatileArtwork(mounted, next);
            first++;
        }
        if (first == current.Count || first == incoming.Count)
        {
            changed |= current.Count != incoming.Count;
            while (current.Count > incoming.Count) current.RemoveAt(current.Count - 1);
            while (current.Count < incoming.Count) current.Add(incoming[current.Count]);
            return changed;
        }

        // Positions before targetIndex are placed; what is still waiting is the original tail, in its original
        // order. Looking a card up in that tail is a dictionary probe, not a scan of the collection per position.
        var waiting = new ReconcileRemainder(current, StringComparer.Ordinal);
        for (var i = 0; i < first; i++) waiting.Take(i);
        for (var targetIndex = first; targetIndex < incoming.Count; targetIndex++)
        {
            var next = incoming[targetIndex];
            if (targetIndex != first && targetIndex < current.Count && Equivalent(current[targetIndex], next))
            {
                var mounted = current[targetIndex];
                waiting.Take(waiting.Head);
                if (RefreshVolatileArtwork(mounted, next))
                {
                    changed = true;
                }
                continue;
            }

            var equivalentSlot = waiting.FindFirst(next.ContentId, item => Equivalent(item, next), skipHead: true);
            if (equivalentSlot >= 0)
            {
                current.Move(targetIndex + waiting.RankOf(equivalentSlot), targetIndex);
                waiting.Take(equivalentSlot);
                RefreshVolatileArtwork(current[targetIndex], next);
                changed = true;
                continue;
            }

            var sameContentSlot = waiting.FindFirst(next.ContentId);
            if (sameContentSlot >= 0)
            {
                var sameContentIndex = targetIndex + waiting.RankOf(sameContentSlot);
                if (sameContentIndex != targetIndex)
                    current.Move(sameContentIndex, targetIndex);
                waiting.Take(sameContentSlot);
                current[targetIndex] = next;
            }
            else
            {
                current.Insert(targetIndex, next);
            }
            changed = true;
        }

        while (current.Count > incoming.Count)
        {
            current.RemoveAt(current.Count - 1);
            changed = true;
        }

        return changed;
    }

    /// <summary>
    /// Puts the held item back for every fetched row that draws the same card, so a refresh binds only the cards that
    /// changed. Rows are matched by id: an insertion or removal moves an unchanged title without making it a new one.
    /// <paramref name="held"/> then names the items to show, so a second read of the same rows keeps those.
    /// </summary>
    public static void KeepUnchanged(IDictionary<string, MediaItem> held, List<MediaItem> fetched)
    {
        for (var index = 0; index < fetched.Count; index++)
        {
            var next = fetched[index];
            if (string.IsNullOrWhiteSpace(next?.ContentId)) continue;
            if (held.TryGetValue(next.ContentId, out var card) && card != null && !ReferenceEquals(card, next)
                && RenderEquivalent(card, next, library: true))
            {
                RefreshVolatileArtwork(card, next);
                fetched[index] = card;
            }
            else held[next.ContentId] = next;
        }
    }

    private static bool RefreshVolatileArtwork(MediaItem current, MediaItem incoming)
    {
        var changed = !string.Equals(current.PosterUrl, incoming.PosterUrl, StringComparison.Ordinal)
            || !string.Equals(current.BackdropUrl, incoming.BackdropUrl, StringComparison.Ordinal)
            || !string.Equals(current.LogoUrl, incoming.LogoUrl, StringComparison.Ordinal);
        current.PosterUrl = incoming.PosterUrl;
        current.BackdropUrl = incoming.BackdropUrl;
        current.LogoUrl = incoming.LogoUrl;
        // A same-object CollectionChanged.Replace still recycles the WinUI
        // card and restarts its image fade. Notify image consumers directly so
        // missing artwork can retry without clearing already decoded artwork.
        if (changed) current.NotifyArtworkUrlsChanged();
        return changed;
    }

    private static bool RenderEquivalent(MediaItem left, MediaItem right, bool library = false)
    {
        // Retaining a virtual-grid row bypasses the poster bind entirely.
        bool SameArtwork(string? a, string? b) => a == b || (library
            ? LibraryPosterBinding.HasSameArtworkUrl(a, b)
            : StripQueryAndFragment(a ?? "") == StripQueryAndFragment(b ?? ""));

        return left.ContentId == right.ContentId
            && left.Type == right.Type
            && left.Title == right.Title
            && left.Year == right.Year
            && left.Runtime == right.Runtime
            && (left.Authors ?? []).SequenceEqual(right.Authors ?? [])
            && left.AdvisoryAge == right.AdvisoryAge
            && (left.Genres ?? []).SequenceEqual(right.Genres ?? [])
            && (left.Studios ?? []).SequenceEqual(right.Studios ?? [])
            && (left.Networks ?? []).SequenceEqual(right.Networks ?? [])
            && left.ContentRating == right.ContentRating
            && left.Status == right.Status
            && left.ShowStatus == right.ShowStatus
            && left.Availability?.Have == right.Availability?.Have
            && left.Availability?.Total == right.Availability?.Total
            && left.Overview == right.Overview
            && left.PendingTranslationLanguage == right.PendingTranslationLanguage
            && (left.MachineTranslatedFields ?? []).SequenceEqual(right.MachineTranslatedFields ?? [])
            && left.PosterIsEpisodeStill == right.PosterIsEpisodeStill
            && left.BackdropIsEpisodeStill == right.BackdropIsEpisodeStill
            && SameArtwork(left.PosterUrl, right.PosterUrl)
            && left.PosterThumbhash == right.PosterThumbhash
            && SameArtwork(left.BackdropUrl, right.BackdropUrl)
            && left.BackdropThumbhash == right.BackdropThumbhash
            && SameArtwork(left.LogoUrl, right.LogoUrl)
            && left.AddedAt == right.AddedAt
            && left.ReleaseDate == right.ReleaseDate
            && left.LastAirDate == right.LastAirDate
            && SameOverlay(left.OverlaySummary, right.OverlaySummary)
            && SameSortMetrics(left.SortMetrics, right.SortMetrics)
            && SameUserState(left.UserState, right.UserState)
            && SameBoxSet(left.BoxSet, right.BoxSet)
            && left.SeriesId == right.SeriesId
            && left.SeriesTitle == right.SeriesTitle
            && left.SeasonNumber == right.SeasonNumber
            && left.EpisodeNumber == right.EpisodeNumber
            && left.EpisodeLabels == right.EpisodeLabels
            && left.AirDate == right.AirDate
            && left.RatingImdb == right.RatingImdb
            && left.RatingTmdb == right.RatingTmdb
            && left.RatingRtCritic == right.RatingRtCritic
            && left.RatingRtAudience == right.RatingRtAudience
            && left.OriginalLanguage == right.OriginalLanguage
            && left.PositionSeconds == right.PositionSeconds
            && left.DurationSeconds == right.DurationSeconds
            && left.ProgressUpdatedAt == right.ProgressUpdatedAt
            && left.ItemSource == right.ItemSource
            && left.MangaChapterCount == right.MangaChapterCount
            && left.MangaVolumeCount == right.MangaVolumeCount
            && (left.Badges ?? []).SequenceEqual(right.Badges ?? [])
            && SameUpcomingEvent(left.UpcomingEvent, right.UpcomingEvent)
            && (ReferenceEquals(left.Audiobook, right.Audiobook) || JsonSerializer.Serialize(left.Audiobook) == JsonSerializer.Serialize(right.Audiobook))
            && (ReferenceEquals(left.Ebook, right.Ebook) || JsonSerializer.Serialize(left.Ebook) == JsonSerializer.Serialize(right.Ebook));
    }

    private static bool SameBoxSet(BoxSetSummary? left, BoxSetSummary? right) =>
        ReferenceEquals(left, right)
        || (left is not null && right is not null
            && left.Id == right.Id
            && left.LibraryId == right.LibraryId
            && left.Title == right.Title
            && left.Overview == right.Overview
            && left.MovieCount == right.MovieCount
            && left.PlayedCount == right.PlayedCount
            && left.FirstYear == right.FirstYear
            && left.LastYear == right.LastYear
            && left.PosterUrl == right.PosterUrl
            && left.PosterThumbhash == right.PosterThumbhash
            && left.BackdropUrl == right.BackdropUrl
            && left.BackdropThumbhash == right.BackdropThumbhash);

    private static bool SameUserState(UserState? left, UserState? right) =>
        ReferenceEquals(left, right)
        || (left is not null && right is not null
            && left.Played == right.Played
            && left.WatchedCount == right.WatchedCount
            && left.UnplayedCount == right.UnplayedCount
            && left.IsInProgress == right.IsInProgress
            && left.IsFavorite == right.IsFavorite
            && left.InWatchlist == right.InWatchlist
            && left.NotInterested == right.NotInterested);

    private static bool SameOverlay(OverlaySummary? left, OverlaySummary? right) =>
        ReferenceEquals(left, right)
        || (left is not null && right is not null
            && left.Resolution == right.Resolution
            && left.Hdr == right.Hdr
            && left.Audio == right.Audio
            && left.AudioChannels == right.AudioChannels
            && left.VideoCodec == right.VideoCodec
            && left.Container == right.Container
            && left.AspectRatio == right.AspectRatio
            && left.ReleaseType == right.ReleaseType
            && left.Edition == right.Edition
            && left.MultiAudio == right.MultiAudio
            && left.MultiSub == right.MultiSub);

    private static bool SameSortMetrics(BrowseItemSortMetrics? left, BrowseItemSortMetrics? right) =>
        ReferenceEquals(left, right)
        || (left is not null && right is not null
            && left.ReleaseDate == right.ReleaseDate
            && left.RuntimeMinutes == right.RuntimeMinutes
            && left.Resolution == right.Resolution
            && left.BitrateKbps == right.BitrateKbps
            && left.ProgressRatio == right.ProgressRatio
            && left.ViewedAt == right.ViewedAt
            && left.PlayCount == right.PlayCount
            && left.Author == right.Author
            && left.Narrator == right.Narrator
            && left.SeriesName == right.SeriesName);

    private static bool SameUpcomingEvent(
        SectionItemUpcomingEvent? left,
        SectionItemUpcomingEvent? right) =>
        ReferenceEquals(left, right)
        || (left is not null && right is not null
            && left.Type == right.Type
            && left.AirDate == right.AirDate
            && left.AirTime == right.AirTime
            && left.AirAt == right.AirAt
            && left.AirTimezone == right.AirTimezone
            && left.LocalAirDate == right.LocalAirDate
            && left.EpisodeTitle == right.EpisodeTitle
            && left.SeasonNumber == right.SeasonNumber
            && left.EpisodeNumber == right.EpisodeNumber
            && (left.Badges ?? []).SequenceEqual(right.Badges ?? []));

    private static string StripQueryAndFragment(string url)
    {
        var queryIndex = url.IndexOfAny(['?', '#']);
        return queryIndex >= 0 ? url[..queryIndex] : url;
    }
}
