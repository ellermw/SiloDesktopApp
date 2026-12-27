using System.Globalization;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>A guide channel that can be picked for a channel: a suggestion, or one a search found.</summary>
/// <param name="Reason"><c>guide_id</c>, <c>same_name</c> or <c>similar</c>; null for one a search found.</param>
public sealed record AdminTvGuideOffer(string GuideSourceId, string Key, string Label, string? Reason = null)
{
    /// <summary>Whether this is the guide channel the channel already uses.</summary>
    public bool IsOf(AdminTvGuideMapping guide) => guide.IsMapped && guide.GuideSourceId == GuideSourceId && guide.ChannelKey == Key;
}

/// <summary>
/// What was read of guides for the channels of one page, shared by its guide pickers and its editor for as long as the WebUI keeps it:
/// suggestions half a minute, a search a minute. After a write what is held is still shown at once, and read again.
/// </summary>
public sealed class AdminTvGuideOffers(AdminTvSourceChannelsApi api, MonitorAuthorityLease owner, TimeProvider? time = null)
{
    private static readonly TimeSpan KeepFor = TimeSpan.FromMinutes(5);
    private const int KeepAtMost = 100;

    internal sealed class Held(object value, DateTimeOffset readAt)
    {
        public object Value { get; } = value;
        public DateTimeOffset ReadAt { get; } = readAt;
        public bool Stale;
    }

    private readonly Dictionary<string, Held> _held = new(StringComparer.Ordinal);

    internal AdminTvSourceChannelsApi Api { get; } = api;
    internal MonitorAuthorityLease Owner { get; } = owner;
    internal TimeProvider Time { get; } = time ?? TimeProvider.System;

    /// <summary>A write may have changed what the server would suggest or find.</summary>
    public void MarkStale()
    {
        ++Revision;
        foreach (var held in _held.Values) held.Stale = true;
    }

    /// <summary>What is held under a key, and whether it is still good without another read.</summary>
    internal (T? Value, bool Fresh) Get<T>(string key, TimeSpan fresh) where T : class
    {
        if (!_held.TryGetValue(key, out var held)) return (null, false);
        var age = Time.GetUtcNow() - held.ReadAt;
        return age >= KeepFor ? (null, false) : (held.Value as T, !held.Stale && age < fresh);
    }

    internal long Revision { get; private set; }

    internal void Keep(string key, object value, long revision)
    {
        if (revision != Revision) return;
        var now = Time.GetUtcNow();
        if (_held.Count >= KeepAtMost)
        {
            foreach (var old in _held.Where(pair => now - pair.Value.ReadAt >= KeepFor).Select(pair => pair.Key).ToArray()) _held.Remove(old);
            if (_held.Count >= KeepAtMost) _held.Remove(_held.MinBy(pair => pair.Value.ReadAt).Key);
        }
        _held[key] = new(value, now);
    }
}

/// <summary>
/// The guide channels the server suggests for one channel, best first (WebUI <c>useGuideSuggestions</c>). One whose guide id unrelated channels
/// use too is in <see cref="Shared"/>: shown, and not offered.
/// </summary>
public sealed class AdminTvGuideSuggested(AdminTvGuideOffers offers, Action changed, Func<string, bool>? usable = null) : IDisposable
{
    private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(30);

    private CancellationTokenSource? _reading;
    private long _revision;
    private string? _channelId;
    private bool _disposed;

    /// <summary>Asked for, and not answered yet.</summary>
    public bool IsPending { get; private set; }
    public bool Failed { get; private set; }
    public IReadOnlyList<AdminTvGuideOffer> Offers { get; private set; } = [];
    public IReadOnlyList<AdminTvGuideSuggestion> Shared { get; private set; } = [];
    public bool Partial { get; private set; }

    /// <summary>Reads the suggestions of a channel, unless what is held is still good.</summary>
    public async Task FollowAsync(string channelId)
    {
        if (_disposed || (channelId == _channelId && _reading != null && _revision == offers.Revision)) return;
        Stop();
        _revision = offers.Revision;
        _channelId = channelId;
        var key = "suggestions\0" + channelId;
        var (held, fresh) = offers.Get<AdminTvGuideSuggestions>(key, Fresh);
        Failed = false;
        IsPending = held == null;
        Take(held ?? new());
        changed();
        if (fresh) return;
        var reading = _reading = new();
        try
        {
            var read = await offers.Api.SuggestionsAsync(offers.Owner, channelId, reading.Token);
            if (!ReferenceEquals(_reading, reading)) return;
            offers.Keep(key, read, _revision);
            Take(read);
        }
        catch (Exception)
        {
            if (!ReferenceEquals(_reading, reading) || !offers.Owner.IsCurrent) return;
            // What is shown already stays: it can still be picked, under the channel's own validator.
            Failed = IsPending;
        }
        finally
        {
            reading.Dispose();
            if (ReferenceEquals(_reading, reading)) { _reading = null; IsPending = false; }
        }
        changed();
    }

    private void Take(AdminTvGuideSuggestions read)
    {
        var available = read.Items.Where(item => usable?.Invoke(item.GuideSourceId) != false);
        Offers = [.. available.Where(item => item.Reason != "shared_guide_id").Select(item => new AdminTvGuideOffer(item.GuideSourceId, item.ChannelKey, item.Label, item.Reason))];
        Shared = [.. available.Where(item => item.Reason == "shared_guide_id")];
        Partial = read.Partial;
    }

    private void Stop()
    {
        var reading = _reading;
        _reading = null;
        try { reading?.Cancel(); } catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        _disposed = true;
        Stop();
    }
}

/// <summary>
/// A search of one guide or of several at once, as one list by name (WebUI <c>GuidePicker</c>, <c>useAdminTvGuideChannels</c>). What was found
/// before stays until the next answer is in. One guide that cannot be read does not hide what the others found.
/// </summary>
public sealed class AdminTvGuideSearch(AdminTvGuideOffers offers, Action changed) : IDisposable
{
    private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(60);

    /// <param name="Next">Where the next page of each guide that has one starts.</param>
    private sealed record Found(IReadOnlyList<AdminTvGuideOffer> Offers, IReadOnlyList<(string GuideId, string? Cursor)> Next, bool Partial);

    private CancellationTokenSource? _reading;
    private long _revision;
    private string? _key;
    private string _query = "";
    private string _place = "";
    private Found? _found;
    private bool _disposed;

    /// <summary>The first answer of this search is not in yet.</summary>
    public bool IsPending { get; private set; }
    public bool IsReadingMore { get; private set; }
    /// <summary>No guide could be searched.</summary>
    public bool Failed { get; private set; }
    /// <summary>A guide could not be searched, or the next page could not be read: more may be there than is shown.</summary>
    public bool Partial { get; private set; }
    public IReadOnlyList<AdminTvGuideOffer> Offers => _found?.Offers ?? [];
    public bool HasMore => !IsPending && !Failed && _found is { Next.Count: > 0 };

    /// <summary>Searches the guides, unless this very search is shown already. Without a query, or a guide, nothing is shown.</summary>
    public async Task AskAsync(IReadOnlyList<string> guideIds, string query)
    {
        if (_disposed) return;
        var place = string.Join('\0', guideIds);
        var key = guideIds.Count == 0 || query.Length == 0 ? null : "search\0" + place + "\0\0" + query;
        if (key == _key && !Failed && _revision == offers.Revision) return;
        Stop();
        _revision = offers.Revision;
        // What was found in other guides is not an answer about these, not even until it is in.
        if (place != _place) _found = null;
        _place = place;
        _key = key;
        _query = query;
        Failed = Partial = IsPending = IsReadingMore = false;
        if (key == null)
        {
            _found = null;
            changed();
            return;
        }
        var (held, fresh) = offers.Get<Found>(key, Fresh);
        if (held != null)
        {
            _found = held;
            Partial = held.Partial;
            if (fresh)
            {
                changed();
                return;
            }
        }
        else IsPending = true;
        await ReadAsync([.. guideIds.Select(id => (id, (string?)null))], more: false);
    }

    public Task MoreAsync() => HasMore && _reading == null ? ReadAsync(_found!.Next, more: true) : Task.CompletedTask;

    private async Task ReadAsync(IReadOnlyList<(string GuideId, string? Cursor)> from, bool more)
    {
        var reading = _reading = new();
        var key = _key!;
        var query = _query;
        IsReadingMore = more;
        changed();
        try
        {
            var pages = await Task.WhenAll(from.Select(place => PageAsync(place.GuideId, query, place.Cursor, reading.Token)));
            if (!ReferenceEquals(_reading, reading) || !offers.Owner.IsCurrent) return;
            var read = pages.OfType<GuidePage>().ToArray();
            if (read.Length == 0)
            {
                if (more) Partial = true;
                else if (IsPending) { Failed = true; _found = null; }
                return;
            }
            var names = StringComparer.Create(AppStrings.FormatCulture, CompareOptions.NumericOrdering);
            var found = read.SelectMany(page => page.Items.Select(item => new AdminTvGuideOffer(page.GuideId, item.Key, item.Label)))
                .OrderBy(offer => offer.Label, names);
            Partial = read.Length < pages.Length;
            // A failed guide has not advanced, even if another guide exhausted its pages.
            var retry = from.Where((_, index) => pages[index] == null);
            // A list that grows appends: the page is by name, and what is shown already stays where it is.
            _found = new(more ? [.. _found!.Offers.Concat(found).DistinctBy(offer => (offer.GuideSourceId, offer.Key))] : [.. found],
                [.. retry, .. read.Where(page => page.Next != null).Select(page => (page.GuideId, page.Next))], Partial);
            offers.Keep(key, _found, _revision);
        }
        finally
        {
            reading.Dispose();
            if (ReferenceEquals(_reading, reading)) { _reading = null; IsPending = IsReadingMore = false; changed(); }
        }
    }

    private sealed record GuidePage(string GuideId, IReadOnlyList<AdminTvGuideChannel> Items, string? Next);

    /// <summary>One page of one guide, or null when it cannot be read.</summary>
    private async Task<GuidePage?> PageAsync(string guideId, string query, string? cursor, CancellationToken ct)
    {
        try
        {
            var (items, next) = await offers.Api.GuideChannelsAsync(offers.Owner, guideId, query, cursor, ct);
            return new(guideId, items, next);
        }
        catch (Exception) { return null; }
    }

    private void Stop()
    {
        var reading = _reading;
        _reading = null;
        try { reading?.Cancel(); } catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        _disposed = true;
        Stop();
    }
}
