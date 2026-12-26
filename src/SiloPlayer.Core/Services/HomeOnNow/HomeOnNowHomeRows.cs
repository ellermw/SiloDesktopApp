using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models;

namespace SiloPlayer.Core.Services.HomeOnNow;

/// <summary>One On Now row of Home, or only its place while the server has not described it.</summary>
public sealed class HomeOnNowFeed(string id, string? after)
{
    public string Id { get; } = id;
    public string? After { get; internal set; } = after;
    /// <summary>Null while only the row's place is known.</summary>
    public HomeOnNowRowInfo? Info { get; internal set; }
    /// <summary>The row had cards last time: its place is held before it has any.</summary>
    public bool Held { get; internal set; }
    /// <summary>Null until the row's channels are read.</summary>
    public IReadOnlyList<HomeOnNowItem>? Items { get; internal set; }
    /// <summary>How many channels "See all" leads to.</summary>
    public long Total { get; internal set; }
    /// <summary>The read failed and there is nothing to show.</summary>
    public bool Failed { get; internal set; }
    /// <summary>No channels, or not the profile's to see: the row is not drawn.</summary>
    public bool Gone { get; internal set; }
    /// <summary>Server time minus device time.</summary>
    public TimeSpan ServerOffset { get; internal set; }
    public DateTimeOffset ReadAt { get; internal set; }
    internal long Generation { get; set; } = -1;
    internal long QueryRevision { get; set; }
    internal Task? Reading { get; set; }

    public event Action? Changed;
    internal void RaiseChanged() => Changed?.Invoke();
}

/// <summary>
/// The On Now rows of the profile's Home (official <c>useHomeOnNowRows</c> and <c>HomeOnNowRow</c>): which rows there
/// are, and what each one's channels show. Rows are read only when this build can play a channel and the server says the
/// profile has some. UI thread only; every await resumes on the caller's context.
/// </summary>
public sealed class HomeOnNowHomeRows(HomeOnNowStore store, Func<AppSettings> settings, Action<AppSettings> save, Func<bool> canPlay)
{
    /// <summary>The rows are read again when Home is shown and they are older than this (official staleTime).</summary>
    public static readonly TimeSpan RowsStaleAfter = TimeSpan.FromSeconds(60);

    private readonly HomeOnNowApi _api = store.Api;
    private List<HomeOnNowFeed> _rows = [];
    private ApiIdentityContext? _owner;
    private readonly Dictionary<string, object> _favoriteIntents = new(StringComparer.Ordinal);
    private long _access;
    private long _generation;
    private long _rowsRevision;
    private DateTimeOffset _rowsReadAt;
    private Task? _refresh;
    private bool _refreshAgain;
    private bool _tvSeen;
    private string? _lineup;
    private CancellationTokenSource _cancellation = new();

    public IReadOnlyList<HomeOnNowFeed> Rows => _rows;
    /// <summary>The zone the cards' clock times are in: the profile's Live TV zone, else the device's.</summary>
    public TimeZoneInfo Zone { get; private set; } = TimeZoneInfo.Local;
    /// <summary>The profile may watch Live TV: the <c>tv</c> channel says when to read again.</summary>
    public bool Live { get; private set; }
    public DateTimeOffset Now => store.Clock.GetUtcNow();
    public HomeOnNowApi Api => _api;
    /// <summary>Which rows there are, or where they stand, changed.</summary>
    public event Action? RowsChanged;
    /// <summary>The rows' channels may be out of date: a row that is near reads them again.</summary>
    public event Action? ItemsInvalidated;

    public HomeOnNowStore Store => store;
    public bool OwnerCurrent => _owner is { } owner && IsOwner(owner);
    private bool IsOwner(ApiIdentityContext owner) => _owner == owner && _api.Client.CaptureIdentityContext() == owner
        && _api.Client.CaptureContext().AccessGeneration == _access;

    /// <summary>
    /// Makes the rows the current viewer's. On a new viewer the places held for them are there at once, before any
    /// request.
    /// </summary>
    public void Open()
    {
        var owner = _api.Client.CaptureIdentityContext();
        var access = _api.Client.CaptureContext().AccessGeneration;
        if (_owner == owner && _access == access) return;
        _owner = owner;
        _access = access;
        _favoriteIntents.Clear();
        _cancellation.Cancel();
        _cancellation = new CancellationTokenSource();
        // Clear mounted controls even when the section layout is still loading.
        foreach (var feed in _rows)
        {
            feed.Info = null;
            feed.Items = null;
            feed.Total = 0;
            feed.RaiseChanged();
        }
        _refresh = null;
        _rowsReadAt = default;
        _tvSeen = false;
        _lineup = null;
        Live = false;
        _rows = canPlay()
            ? HomeOnNowHint.Get(settings(), owner.BaseUrl, owner.ProfileId)
                .Select(place => new HomeOnNowFeed(place.Id, place.After) { Held = true }).ToList()
            : [];
        RowsChanged?.Invoke();
    }

    /// <summary>Home is shown again: the rows are read when they are old or were written from this PC.</summary>
    public Task ActivateAsync()
    {
        Open();
        if (_rowsRevision != store.RowsRevision) return ReloadAsync();
        if (Now - _rowsReadAt < RowsStaleAfter) return Task.CompletedTask;
        if (_rowsReadAt != default) _generation++;
        return RefreshAsync();
    }

    /// <summary>Reads the capability and the rows. Asks made while a read is under way become one more pass.</summary>
    public Task RefreshAsync()
    {
        if (_owner is not { } owner || !IsOwner(owner) || !canPlay()) return Task.CompletedTask;
        if (_refresh is { IsCompleted: false })
        {
            _refreshAgain = true;
            return _refresh;
        }
        return _refresh = PassesAsync(owner, _cancellation.Token);
    }

    private async Task PassesAsync(ApiIdentityContext owner, CancellationToken ct)
    {
        var retries = 2;
        do
        {
            _refreshAgain = false;
            var context = _api.Client.CaptureContext();
            try { await ReadRowsAsync(owner, context, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) when (HomeOnNowApi.IsReadFailure(ex))
            {
                if (ct.IsCancellationRequested || !IsOwner(owner)) return;
                // A reconnect retires the request, not the viewer.
                var retired = !_api.Client.IsCurrentContext(context);
                if (retries > 0 && (retired || ex is OperationCanceledException || TvProblems.IsTransient(ex)))
                {
                    retries--;
                    if (!retired) await Task.Delay(500);
                    if (ct.IsCancellationRequested || !IsOwner(owner)) return;
                    _refreshAgain = true;
                    continue;
                }
                _rowsReadAt = default;
                // A row already described stays; a place that was never confirmed is let go, keeping its record.
                if (_rows.RemoveAll(row => row.Info == null) > 0) RowsChanged?.Invoke();
            }
        }
        while (_refreshAgain && !ct.IsCancellationRequested && IsOwner(owner));
    }

    private async Task ReadRowsAsync(ApiIdentityContext owner, ApiRequestContext context, CancellationToken ct)
    {
        var revision = store.RowsRevision;
        var capabilities = await store.GetCapabilitiesAsync(context, ct);
        if (ct.IsCancellationRequested || !IsOwner(owner)) return;
        Live = capabilities is { Available: true };
        IReadOnlyList<HomeOnNowRowInfo> rows = [];
        if (capabilities is { Available: true, HomeRows: true })
        {
            try { rows = (await _api.GetRowsAsync(context, editing: false, ct)).Items; }
            catch (ApiException ex) when (HomeOnNowApi.IsMissing(ex) || ex.StatusCode == 409)
            {
                if (ex.StatusCode == 409) store.Invalidate();
            }
            if (ct.IsCancellationRequested || !IsOwner(owner)) return;
        }
        if (rows.Count > 0)
        {
            var zone = await ReadZoneAsync(context, ct);
            if (ct.IsCancellationRequested || !IsOwner(owner)) return;
            Zone = zone;
        }
        if (!_api.Client.IsCurrentContext(context)) throw new OperationCanceledException(ct);
        _rowsReadAt = Now;
        _rowsRevision = revision;
        Apply(rows.Where(row => !row.Hidden && row.Id.Length > 0).ToList());
    }

    private async Task<TimeZoneInfo> ReadZoneAsync(ApiRequestContext context, CancellationToken ct)
    {
        try
        {
            return await _api.GetTimeZoneAsync(context, ct) is { Length: > 0 } id ? TimeZoneInfo.FindSystemTimeZoneById(id) : TimeZoneInfo.Local;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && (HomeOnNowApi.IsReadFailure(ex)
            || ex is TimeZoneNotFoundException or InvalidTimeZoneException))
        {
            return TimeZoneInfo.Local;
        }
    }

    private void Apply(IReadOnlyList<HomeOnNowRowInfo> rows)
    {
        var known = _rows.ToDictionary(row => row.Id, StringComparer.Ordinal);
        var next = new List<HomeOnNowFeed>();
        var changed = rows.Count != _rows.Count;
        var itemsStale = false;
        foreach (var info in rows)
        {
            if (!known.TryGetValue(info.Id, out var feed)) { feed = new HomeOnNowFeed(info.Id, info.After); changed = true; }
            var before = feed.Info;
            if (before == null || before.Title != info.Title || feed.After != info.After || before.ItemLimit != info.ItemLimit
                || before.Source != info.Source || before.CollectionId != info.CollectionId || before.Group != info.Group)
                changed = true;
            if (before != null && (before.ItemLimit != info.ItemLimit || before.Source != info.Source
                || before.CollectionId != info.CollectionId || before.Group != info.Group))
            {
                feed.QueryRevision++;
                feed.Reading = null;
                feed.Generation = -1;
                if (feed.Items is { Count: > 0 }) feed.Held = true;
                feed.Items = null;
                feed.Total = 0;
                feed.Failed = false;
                feed.Gone = false;
                itemsStale = true;
            }
            feed.Info = info;
            feed.After = info.After;
            next.Add(feed);
        }
        if (!changed) changed = !next.SequenceEqual(_rows);
        _rows = next;
        Remember();
        if (changed) RowsChanged?.Invoke();
        if (itemsStale) ItemsInvalidated?.Invoke();
    }

    // The places of the rows that have cards, or had them and have not been read since.
    private void Remember()
    {
        if (_owner is not { } owner) return;
        var held = _rows.Where(row => row.Gone ? false : row.Items != null ? row.Items.Count > 0 : row.Held)
            .Select(row => new HomeOnNowPlace { Id = row.Id, After = row.After }).ToList();
        var current = settings();
        if (HomeOnNowHint.Set(current, owner.BaseUrl, owner.ProfileId, held)) save(current);
    }

    /// <summary>Whether the row's channels must be read now: never read, invalidated, or run out.</summary>
    public bool NeedsRead(HomeOnNowFeed feed)
        => feed.Info != null && feed.Reading is not { IsCompleted: false }
            && (feed.Generation != _generation || (!feed.Failed && !feed.Gone && Now >= NextRead(feed)));

    /// <summary>When the row is next out of date.</summary>
    public DateTimeOffset NextRead(HomeOnNowFeed feed)
        => feed.Items is { Count: > 0 } items ? HomeOnNowRefresh.NextRead(items, feed.ServerOffset, feed.ReadAt)
            : feed.ReadAt + HomeOnNowRefresh.Idle;

    /// <summary>Reads the row's channels once, however many ask while it is under way.</summary>
    public Task ReadItemsAsync(HomeOnNowFeed feed, int backdropWidth)
    {
        if (feed.Reading is { IsCompleted: false }) return feed.Reading;
        if (feed.Info == null || _owner is not { } owner || !IsOwner(owner) || !_rows.Contains(feed) || !canPlay()) return Task.CompletedTask;
        return feed.Reading = ReadAsync(feed, feed.Info, owner, backdropWidth, _cancellation.Token);
    }

    private async Task ReadAsync(HomeOnNowFeed feed, HomeOnNowRowInfo info, ApiIdentityContext owner, int backdropWidth, CancellationToken ct)
    {
        var generation = _generation;
        var revision = feed.QueryRevision;
        bool Current()
        {
            if (ct.IsCancellationRequested || !IsOwner(owner) || feed.QueryRevision != revision || !_rows.Contains(feed)) return false;
            if (generation == _generation) return true;
            // Empty and failed rows have no timer. Release this flight before asking nearby rows to try again.
            feed.Reading = null;
            ItemsInvalidated?.Invoke();
            return false;
        }
        // Always later than the assignment of Reading, so a failure cannot leave a finished task looking new.
        await Task.Yield();
        if (!Current()) return;
        try
        {
            var limit = Math.Clamp(info.ItemLimit, 1, HomeOnNowSource.MostShown);
            var page = await _api.GetOnNowAsync(_api.Client.CaptureContext(),
                HomeOnNowSource.From(info.Source, info.CollectionId, info.Group), limit, backdropWidth, ct);
            if (!Current()) return;
            if (page?.Items == null || page.Items.Any(item => item?.Channel == null))
                throw new InvalidDataException("Missing On Now channels.");
            feed.ServerOffset = page.ServerTime is { } server ? server - Now : TimeSpan.Zero;
            feed.Items = page.Items.Take(limit).ToList();
            foreach (var item in feed.Items)
                if (store.Tv.PendingFavorite(item.Channel.Id) is { } desired) item.Channel.Favorite = desired;
            feed.Total = page.Position?.Total ?? feed.Items.Count;
            feed.Failed = false;
            feed.Gone = feed.Items.Count == 0;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (ApiException ex) when (ex.StatusCode is 404 or 409)
        {
            if (!Current()) return;
            if (ex.StatusCode == 409) store.Invalidate();
            feed.Items = [];
            feed.Total = 0;
            feed.Failed = false;
            feed.Gone = true;
        }
        catch (Exception ex) when (HomeOnNowApi.IsReadFailure(ex))
        {
            if (!Current()) return;
            // Cards already drawn stay; the next due read tries again.
            feed.Failed = feed.Items == null;
        }
        feed.ReadAt = Now;
        feed.Generation = generation;
        feed.Reading = null;
        Remember();
        feed.RaiseChanged();
    }

    /// <summary>The viewer's Retry: the row is read again as if it never was.</summary>
    public Task RetryAsync(HomeOnNowFeed feed, int backdropWidth)
    {
        feed.Failed = false;
        feed.RaiseChanged();
        return ReadItemsAsync(feed, backdropWidth);
    }

    /// <summary>Reads everything again: the lineup changed.</summary>
    public async Task ReloadAsync()
    {
        store.Invalidate();
        _generation++;
        await RefreshAsync();
        ItemsInvalidated?.Invoke();
    }

    /// <summary>
    /// A frame of the <c>tv</c> channel: a snapshot (<paramref name="eventName"/> null) or an event. The first snapshot
    /// retries a failed initial read; a later one is a reconnect that may have missed something.
    /// </summary>
    public Task HandleTvAsync(string? eventName, JsonElement data)
    {
        var lineup = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("lineup_revision", out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        var reload = eventName switch
        {
            null => _tvSeen || _rowsReadAt == default,
            "tv.guide_changed" => true,
            "tv.collections_changed" => lineup == null || lineup != _lineup,
            _ => false,
        };
        _tvSeen = true;
        if (lineup != null) _lineup = lineup;
        return reload ? ReloadAsync() : Task.CompletedTask;
    }

    /// <summary>The star turns at once, and turns back if the server refuses.</summary>
    public async Task<bool> SetFavoriteAsync(string channelId, bool favorite)
    {
        if (_owner is not { } owner || !IsOwner(owner)) return false;
        var intent = _favoriteIntents[channelId] = new object();
        var ct = _cancellation.Token;
        var confirmed = !favorite;
        var saved = true;
        Patch(channelId, favorite);
        try
        {
            await store.Tv.SetFavoriteAsync(owner, channelId, favorite, value => confirmed = value);
        }
        catch (Exception ex) when (HomeOnNowApi.IsReadFailure(ex)) { saved = false; }
        if (ct.IsCancellationRequested || !IsOwner(owner) || _favoriteIntents.GetValueOrDefault(channelId) != intent) return true;
        _favoriteIntents.Remove(channelId);
        if (!saved) Patch(channelId, store.Tv.PendingFavorite(channelId) ?? confirmed);
        // A lost reply may still have committed. Reconcile even when this isn't a favorites row.
        _generation++;
        ItemsInvalidated?.Invoke();
        return saved;
    }

    private void Patch(string channelId, bool favorite)
    {
        foreach (var row in _rows)
        {
            var changed = false;
            foreach (var item in row.Items ?? [])
                if (item.Channel.Id == channelId && item.Channel.Favorite != favorite)
                {
                    item.Channel.Favorite = favorite;
                    changed = true;
                }
            if (changed) row.RaiseChanged();
        }
    }
}
