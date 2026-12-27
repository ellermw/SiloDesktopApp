using System.Text;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>
/// The source groups the list can be narrowed to, a page at a time (WebUI <c>SourceGroupPicker</c>, <c>useAdminTvGroupPage</c>,
/// <c>useAdminTvGroupNames</c>): of one live source, or of every source by name, walked in the sources' order. A source can have thousands of
/// groups, so the server searches and pages them. Used from one thread, the page's.
/// </summary>
public sealed class AdminTvGroupBrowser : IDisposable
{
    private static readonly TimeSpan SearchWait = TimeSpan.FromMilliseconds(250);
    private const int SearchBytes = 200;

    private readonly AdminTvChannelsApi _api;
    private readonly MonitorAuthorityLease _owner;
    private readonly IReadOnlyList<string> _sources;
    private readonly bool _one;
    private readonly TimeProvider _time;
    private readonly Action _changed;
    private readonly Func<string?> _selected;
    internal string? MissingGroup { get; private set; }
    private readonly List<Position> _pages = [];
    private CancellationTokenSource? _running;
    private string _search = "";
    private Position? _next;
    private bool _disposed;

    /// <summary>Where a page of groups starts: in a source, after a cursor.</summary>
    private sealed record Position(string Source, string? Cursor);

    /// <param name="sources">The sources whose groups are offered, in order.</param>
    /// <param name="one">They are one chosen source's: its groups keep the server's order.</param>
    internal AdminTvGroupBrowser(AdminTvChannelsApi api, MonitorAuthorityLease owner, IReadOnlyList<string> sources, bool one, TimeProvider time, Action changed, Func<string?> selected)
    {
        _api = api; _owner = owner; _sources = sources; _one = one; _time = time; _changed = changed; _selected = selected;
    }

    /// <summary>The page of groups read; the one before stays while the next is read.</summary>
    public IReadOnlyList<string> Names { get; private set; } = [];
    public string Typed { get; private set; } = "";
    public bool Loading { get; private set; } = true;
    public bool Failed { get; private set; }
    public int Page => _pages.Count + 1;
    public bool HasPrevious => _pages.Count > 0;
    public bool CanGoNext => _next != null && !Loading;
    /// <summary>A second page is there, or was gone to.</summary>
    public bool HasPages => HasPrevious || _next != null;
    /// <summary>There are more groups than one page, so they can be searched.</summary>
    public bool Searchable => Typed.Length > 0 || Loading && _search.Length > 0 || HasPages;

    internal bool Covers(IReadOnlyList<string> sources, bool one, MonitorAuthorityLease owner) =>
        _one == one && ReferenceEquals(_owner, owner) && _sources.SequenceEqual(sources, StringComparer.Ordinal);

    internal Task StartAsync() => ReadAsync(TimeSpan.Zero);

    /// <summary>Types into the search: it is sent once typing rests, from the first page.</summary>
    public Task SearchAsync(string text)
    {
        text = Limit(text);
        if (text == Typed) return Task.CompletedTask;
        Typed = text;
        _pages.Clear();
        return ReadAsync(SearchWait);
    }

    public Task NextAsync()
    {
        if (!CanGoNext) return Task.CompletedTask;
        _pages.Add(_next!);
        return ReadAsync(TimeSpan.Zero);
    }

    public Task PreviousAsync()
    {
        if (!HasPrevious) return Task.CompletedTask;
        _pages.RemoveAt(_pages.Count - 1);
        return ReadAsync(TimeSpan.Zero);
    }

    public Task RetryAsync() => ReadAsync(TimeSpan.Zero);

    private async Task ReadAsync(TimeSpan wait)
    {
        if (_disposed) return;
        _running?.Cancel();
        var running = CancellationTokenSource.CreateLinkedTokenSource(_owner.Token);
        _running = running;
        Loading = true;
        Failed = false;
        MissingGroup = null;
        _changed();
        try
        {
            if (wait > TimeSpan.Zero) await Task.Delay(wait, _time, running.Token);
            _search = Typed.Trim();
            var (names, next) = await PageAsync(_search, _pages.Count > 0 ? _pages[^1] : null, running.Token);
            if (!ReferenceEquals(_running, running)) return;
            // Absence from the first page alone proves nothing. Check the exact group across
            // the same sources, without the channel list's state, collection or search filters.
            if (_search.Length == 0 && !HasPrevious && _selected() is { } selected && !names.Contains(selected))
            {
                var filter = new AdminTvChannelFilter { SourceId = _one ? _sources[0] : null, SourceGroup = selected };
                var missing = next == null || (await _api.ChannelsAsync(_owner, filter, null, 1, ct: running.Token)).Counts.Matching == 0;
                if (!ReferenceEquals(_running, running)) return;
                if (missing) MissingGroup = selected;
            }
            Names = names;
            _next = next;
        }
        catch (OperationCanceledException) when (running.IsCancellationRequested) { return; }
        catch (Exception)
        {
            if (!ReferenceEquals(_running, running)) return;
            Failed = true;
            Names = [];
            _next = null;
        }
        finally
        {
            if (ReferenceEquals(_running, running)) { _running = null; Loading = false; }
            running.Dispose();
        }
        if (!_disposed) _changed();
    }

    private async Task<(IReadOnlyList<string> Names, Position? Next)> PageAsync(string search, Position? from, CancellationToken ct)
    {
        if (_one)
        {
            var page = await _api.GroupsAsync(_owner, _sources[0], search, from?.Cursor, ct: ct);
            return (page.Names, page.NextCursor is { } cursor ? new(_sources[0], cursor) : null);
        }
        // One page of names over the sources: the next source starts once its predecessor runs out.
        var names = new HashSet<string>(StringComparer.Ordinal);
        Position? next = null;
        var start = from == null ? 0 : Math.Max(0, Array.IndexOf(_sources.ToArray(), from.Source));
        for (var index = start; index < _sources.Count; index++)
        {
            var source = _sources[index];
            var page = await _api.GroupsAsync(_owner, source, search, from?.Source == source ? from.Cursor : null,
                AdminTvChannelsApi.GroupPageSize - names.Count, ct);
            names.UnionWith(page.Names);
            if (page.NextCursor is { } cursor) { next = new(source, cursor); break; }
            if (names.Count < AdminTvChannelsApi.GroupPageSize) continue;
            if (index + 1 < _sources.Count) next = new(_sources[index + 1], null);
            break;
        }
        return ([.. names.Order(StringComparer.CurrentCultureIgnoreCase)], next);
    }

    /// <summary>The search within the byte limit of the server, without splitting a character.</summary>
    internal static string Limit(string text)
    {
        var bytes = 0;
        var length = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if ((bytes += rune.Utf8SequenceLength) > SearchBytes) break;
            length += rune.Utf16SequenceLength;
        }
        return length >= text.Length ? text : text[..length];
    }

    public void Dispose()
    {
        _disposed = true;
        _running?.Cancel();
        _running = null;
    }
}
