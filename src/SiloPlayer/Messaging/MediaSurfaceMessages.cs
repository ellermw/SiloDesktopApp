namespace SiloPlayer.Messaging;

/// <summary>
/// Captured server state invalidation. The first delivery retires stale reads;
/// the bounded, coalesced delivery also refreshes mounted detail surfaces.
/// These IDs describe refresh scope, never watched/progress scalar values.
/// ViewerStateContentIds permits viewer-only leaf refreshes without advancing
/// their navigation-owned playback state, unless PlaybackStateContentIds also
/// names that leaf in a mixed event batch. ReloadStructure additionally reconciles
/// container row membership after server metadata changes. ProfileHistoryChanged
/// is a catch-up within the current context, not a targeted leaf correction.
/// </summary>
public sealed record MediaStateInvalidated(
    SiloPlayer.Core.Api.ApiRequestContext Context,
    IReadOnlySet<string> ContentIds,
    IReadOnlySet<string> SeriesIds,
    bool CatchUp = false,
    bool RefreshDetails = true,
    IReadOnlySet<string>? ViewerStateContentIds = null,
    IReadOnlySet<string>? PlaybackStateContentIds = null,
    bool ReloadStructure = false,
    bool ProfileHistoryChanged = false)
{
    internal bool RefreshesSeriesRail(SiloPlayer.Core.Api.ApiRequestContext railContext, string seriesId,
        string? seasonId, SiloPlayer.Core.Services.SeriesEpisodeRail rail)
    {
        if (!RefreshDetails) return false;
        // Reconnect only retires older rows. An import also retires rows being read in this context.
        if (ProfileHistoryChanged || CatchUp && railContext != Context) return true;
        var played = PlaybackStateContentIds ?? ContentIds;
        return played.Count > 0 && (SeriesIds.Contains(seriesId) || played.Contains(seriesId)
            || seasonId != null && played.Contains(seasonId) || played.Any(rail.ContainsEpisode));
    }
}

/// <summary>A captured profile's server-ordered Home preference was accepted.</summary>
public sealed record HomePreferenceChanged(SiloPlayer.Core.Api.ApiRequestContext Context, bool ReloadLayout = false);

/// <summary>The profile's discover rows and taste summary may have changed after a picker save.</summary>
public sealed record RecommendationsInvalidated(SiloPlayer.Core.Api.ApiIdentityContext Owner);

/// <summary>
/// Reason a media surface changed. Used by subscribers to decide what to
/// refresh. Matches the webui <c>mediaSurfaceRefresh</c> event taxonomy.
/// </summary>
public enum MediaSurfaceChangeKind
{
    FavoriteAdded,
    FavoriteRemoved,
    WatchlistAdded,
    WatchlistRemoved,
    WatchedMarked,
    WatchedCleared,
    RatingChanged,
    PlaybackProgress,
    HomeDismissed,
    ItemMetadataRefreshed,
    CollectionChanged,
    HomeLayoutChanged,
}

/// <summary>
/// Published when a media item's state changes anywhere in the app
/// (ItemDetailPage, FavoritesPage, WatchlistPage, player, context menus, etc.).
/// Subscribers (HomeViewModel, FavoritesViewModel, WatchlistViewModel,
/// HistoryViewModel, RecommendationsViewModel) should react by invalidating
/// caches, adjusting optimistic collections, or scheduling a refresh.
///
/// This is the F4 foundational piece referenced throughout the parity doc.
/// </summary>
public sealed class MediaSurfaceChanged
{
    public MediaSurfaceChangeKind Kind { get; }

    /// <summary>
    /// Content ID of the affected item (or series root if a season/episode
    /// changed). Subscribers that track item-level state match on this.
    /// </summary>
    public string ContentId { get; }

    /// <summary>
    /// Optional series ID when the change came from an episode/season. Lets
    /// subscribers cascade refreshes across sibling items (e.g. marking an
    /// episode watched should invalidate the season card).
    /// </summary>
    public string? SeriesId { get; }

    /// <summary>
    /// Optional numeric rating value for <see cref="MediaSurfaceChangeKind.RatingChanged"/>.
    /// Null for "rating cleared".
    /// </summary>
    public int? Rating { get; }

    /// <summary>Optional captured account/profile authority for asynchronous mutations.</summary>
    public SiloPlayer.Core.Api.ApiRequestContext? Context { get; }

    public MediaSurfaceChanged(MediaSurfaceChangeKind kind, string contentId, string? seriesId = null, int? rating = null,
        SiloPlayer.Core.Api.ApiRequestContext? context = null)
    {
        Kind = kind;
        ContentId = contentId;
        SeriesId = seriesId;
        Rating = rating;
        Context = context;
    }
}

/// <summary>
/// Published by PlayerService when a playback session stops (final position
/// committed to the server). Subscribers use this to update Continue Watching
/// rows in-place so returning from the player shows the latest progress without
/// waiting for a full refetch.
/// </summary>
public sealed class PlaybackProgressUpdated
{
    /// <summary>The playback's original account/profile owner; null preserves legacy local messages.</summary>
    public SiloPlayer.Core.Api.ApiIdentityContext? Identity { get; init; }
    public string ContentId { get; }
    /// <summary>The episode's series, even when its season is not loaded by a mounted detail.</summary>
    public string? SeriesId { get; init; }
    /// <summary>The server owns item progress because the final sample was on a part's timeline.</summary>
    public bool RefreshServerProgress { get; init; }
    /// <summary>The final part may have changed watched status in the server row.</summary>
    public bool CanCompleteMultipartItem { get; init; }
    public double PositionSeconds { get; }
    public double DurationSeconds { get; }
    public bool Completed { get; }
    public DateTime UpdatedAt { get; }

    /// <summary>
    /// Completes when the server has the final position. The message is sent
    /// before that write finishes, so readers that refetch server state should
    /// do so again after this task.
    /// </summary>
    public Task Persisted { get; init; } = Task.CompletedTask;

    internal async Task<SiloPlayer.Core.Models.Catalog.ItemDetailUserData?> ReadServerProgressAsync(
        SiloPlayer.Core.Api.CatalogApi catalog, SiloPlayer.Core.Api.ApiIdentityContext owner, int? libraryId,
        Func<bool> isCurrent, CancellationToken ct = default)
    {
        try
        {
            try { await Persisted.WaitAsync(ct); }
            catch (Exception) when (!ct.IsCancellationRequested) { /* Read the server's current row after an unsuccessful save too. */ }
            if (!isCurrent()) return null;
            var item = await catalog.GetItemDetailAsync(owner, ContentId, libraryId, ct);
            return isCurrent() ? item?.UserData : null;
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or System.IO.IOException
            or SiloPlayer.Core.Api.ApiException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    public PlaybackProgressUpdated(string contentId, double position, double duration, bool completed)
    {
        ContentId = contentId;
        PositionSeconds = position;
        DurationSeconds = duration;
        Completed = completed;
        UpdatedAt = DateTime.UtcNow;
    }
}

/// <summary>Dispatcher-owned generations, retained only while a card update is in flight.</summary>
internal sealed class CardProgressReads
{
    private readonly Dictionary<string, object> _pending = new(StringComparer.OrdinalIgnoreCase);

    public void Invalidate(string contentId) => _pending.Remove(contentId);

    public async Task RunAsync(string contentId, Func<Func<bool>, Task> update)
    {
        var generation = _pending[contentId] = new object();
        bool Current() => _pending.GetValueOrDefault(contentId) == generation;
        try { await update(Current); }
        catch (Exception ex)
        {
            // A best-effort card refresh must not escape the dispatcher callback.
            System.Diagnostics.Debug.WriteLine($"Playback card refresh failed: {ex.Message}");
        }
        finally { if (Current()) _pending.Remove(contentId); }
    }
}
