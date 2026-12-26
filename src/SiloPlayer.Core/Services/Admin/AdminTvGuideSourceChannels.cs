using SiloPlayer.Core.Models.Admin;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourcesText;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>A channel a guide names: its names, and the key it is matched by.</summary>
public sealed record AdminTvGuideChannelRow(string Key, string Names);

/// <summary>
/// The channels a guide source names, searched by the server and read a page at a time (WebUI <c>GuideChannelsPanel</c>): a guide can name thousands.
/// They are read again when the source says that it was refreshed, whoever started that.
/// </summary>
public sealed class AdminTvGuideSourceChannels : IDisposable
{
    private static readonly TimeSpan SearchWait = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(60);
    private const int Kept = 20;

    private sealed record Found(IReadOnlyList<AdminTvGuideChannelRow> Rows, int Pages, string? NextCursor, DateTimeOffset ReadAt);

    private readonly AdminTvGuideSourceEditor _page;
    private readonly MonitorAuthorityLease _owner;
    private readonly AdminTvSourcesTurn _typing = new();
    private readonly AdminTvSourcesTurn _turn = new();
    private readonly Dictionary<string, Found> _searches = new(StringComparer.Ordinal);
    private Found? _shown;
    private string? _shownFor;
    private string? _asked;
    private DateTimeOffset? _refreshedAt;
    private bool _disposed;

    internal AdminTvGuideSourceChannels(AdminTvGuideSourceEditor page, MonitorAuthorityLease owner)
    {
        _page = page;
        _owner = owner;
    }

    /// <summary>The guide names no channel, so there is nothing to search.</summary>
    public bool IsEmpty => _page.Status is { ChannelCount: 0 };
    public string Typed { get; private set; } = "";
    /// <summary>The channels found, of the search before until the next is answered.</summary>
    public IReadOnlyList<AdminTvGuideChannelRow> Rows => Failed ? [] : _shown?.Rows ?? [];
    /// <summary>Nothing was answered yet.</summary>
    public bool IsLoading => !IsEmpty && _shown == null && !Failed;
    /// <summary>The rows shown are of the search before.</summary>
    public bool IsSearching => !IsEmpty && _shownFor != Typed.Trim();
    public bool Failed { get; private set; }
    public bool HasMore => !IsEmpty && !Failed && _shown?.NextCursor != null;
    public bool IsLoadingMore { get; private set; }
    public bool HasNoMatches => !IsEmpty && !Failed && _shown is { Rows.Count: 0 };

    public void SetTyped(string text)
    {
        if (_disposed || IsEmpty || text == Typed) return;
        Typed = text;
        _ = SearchWhenRestedAsync();
    }

    private async Task SearchWhenRestedAsync()
    {
        var turn = _typing.Begin(_owner);
        try { await Task.Delay(SearchWait, _page.Time, turn.Token); }
        catch (OperationCanceledException) { }
        if (_typing.End(turn) && !_disposed) Ask(Typed.Trim());
    }

    /// <summary>Reads what the source brings: at first, and again once it was refreshed since.</summary>
    internal void Follow()
    {
        if (_disposed || _page.Status is not { } status) return;
        if (status.ChannelCount == 0)
        {
            _typing.Dispose();
            _turn.Dispose();
            _searches.Clear();
            _shown = null;
            _shownFor = _asked = null;
            _refreshedAt = null;
            Typed = "";
            IsLoadingMore = Failed = false;
            return;
        }
        if (_asked == null)
        {
            _refreshedAt = status.LastRefreshAt;
            Ask("");
        }
        else if (_refreshedAt != status.LastRefreshAt)
        {
            _refreshedAt = status.LastRefreshAt;
            _searches.Clear();
            _ = ReadAsync(_asked, Math.Max(1, _shownFor == _asked ? _shown?.Pages ?? 1 : 1));
        }
    }

    private void Ask(string search)
    {
        if (IsEmpty || search == _asked) return;
        _asked = search;
        if (_searches.TryGetValue(search, out var known) && _page.Time.GetUtcNow() - known.ReadAt < Fresh)
        {
            _turn.Dispose();
            IsLoadingMore = Failed = false;
            Show(search, known);
            return;
        }
        _ = ReadAsync(search, 1);
    }

    public Task RetryAsync() => _asked is { } search ? ReadAsync(search, 1) : Task.CompletedTask;

    /// <summary>Reads the first pages of a search. The rows shown stay until all of them are in.</summary>
    private async Task ReadAsync(string search, int pages)
    {
        if (_disposed || IsEmpty || !_owner.IsCurrent) return;
        var turn = _turn.Begin(_owner);
        IsLoadingMore = false;
        var rows = new List<AdminTvGuideChannelRow>();
        string? cursor = null;
        var read = 0;
        var failed = false;
        try
        {
            do
            {
                var (items, next) = await _page.Api.GuideChannelsAsync(_owner, _page.Id, search, cursor, turn.Token);
                rows.AddRange(items.Select(Row));
                cursor = next == cursor ? null : next;
                read++;
            }
            while (cursor != null && read < pages);
        }
        catch (Exception) { failed = true; }
        if (!_turn.End(turn) || _disposed) return;
        Failed = failed;
        if (failed) _page.Raise();
        else Show(search, new(rows, read, cursor, _page.Time.GetUtcNow()));
    }

    /// <summary>Reads the next page and adds it to the end of the rows.</summary>
    public async Task ReadMoreAsync()
    {
        if (_disposed || _turn.IsRunning || !HasMore || _asked is not { } search || _shownFor != search || _shown is not { NextCursor: { } cursor } shown || !_owner.IsCurrent) return;
        var turn = _turn.Begin(_owner);
        IsLoadingMore = true;
        _page.Raise();
        IReadOnlyList<AdminTvSourcesGuideChannel>? items = null;
        string? next = null;
        try { (items, next) = await _page.Api.GuideChannelsAsync(_owner, _page.Id, search, cursor, turn.Token); }
        catch (Exception) { }
        if (!_turn.End(turn) || _disposed) return;
        IsLoadingMore = false;
        Failed = items == null;
        if (items == null) _page.Raise();
        else Show(search, new([.. shown.Rows, .. items.Select(Row)], shown.Pages + 1, next == cursor ? null : next, shown.ReadAt));
    }

    private static AdminTvGuideChannelRow Row(AdminTvSourcesGuideChannel channel) =>
        new(channel.Key, channel.DisplayNames is { Count: > 0 } names ? string.Join(Text.Separator, names) : channel.Key);

    private void Show(string search, Found found)
    {
        if (_searches.Count >= Kept) _searches.Clear();
        _searches[search] = found;
        (_shown, _shownFor) = (found, search);
        _page.Raise();
    }

    public void Dispose()
    {
        _disposed = true;
        _typing.Dispose();
        _turn.Dispose();
    }
}
