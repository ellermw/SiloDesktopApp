using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>A group of a live source that can be added, with how many of its channels are on.</summary>
public sealed record AdminTvCollectionOffer(AdminTvCollectionGroupKey Key, long EnabledCount)
{
    public string Name => Key.Group;
}

/// <summary>
/// The groups of one live source whose name holds a search, fifty at a time (WebUI <c>useAccessSourceGroups</c>). The server searches them: a source
/// can have thousands. What was found before stays while another search is on its way; another source starts empty.
/// </summary>
public sealed class AdminTvCollectionGroupSearch : IDisposable
{
    private static readonly TimeSpan SearchWait = TimeSpan.FromMilliseconds(250);
    private readonly AdminTvCollectionsModel _page;
    private readonly Action _changed;
    private readonly AdminTvCollectionRead _read = new();
    private readonly AdminTvCollectionRead _more = new();
    private string? _next;

    internal AdminTvCollectionGroupSearch(AdminTvCollectionsModel page, Action changed)
    {
        _page = page;
        _changed = changed;
    }

    /// <summary>The source whose groups are listed, or null before one is chosen.</summary>
    public string? SourceId { get; private set; }
    public string Typed { get; private set; } = "";
    /// <summary>The groups found; null before the first answer for this source.</summary>
    public IReadOnlyList<AdminTvCollectionOffer>? Rows { get; private set; }
    /// <summary>What is shown is of the search before.</summary>
    public bool IsSearching => _read.IsRunning;
    public bool Failed { get; private set; }
    public bool HasMore => _next != null && !IsSearching;
    public bool IsReadingMore => _more.IsRunning;
    /// <summary>The next page could not be read. What was read stays, and reading more tries again.</summary>
    public bool MoreFailed { get; private set; }
    /// <summary>The search finds no group.</summary>
    public bool IsEmpty => Rows is { Count: 0 } && _next == null && !Failed;

    public void SetSource(string? sourceId)
    {
        if (sourceId == SourceId) return;
        Forget();
        SourceId = sourceId;
        Rows = null;
        _ = ReadAsync(TimeSpan.Zero);
    }

    /// <summary>Types into the search: it is sent once typing rests.</summary>
    public void SetTyped(string text)
    {
        text = AdminTvGroupBrowser.Limit(text);
        if (text == Typed) return;
        var again = text.Trim() != Typed.Trim();
        Typed = text;
        if (again) _ = ReadAsync(SearchWait);
        else _changed();
    }

    public Task RetryAsync() => ReadAsync(TimeSpan.Zero);

    private async Task ReadAsync(TimeSpan wait)
    {
        _more.Stop();
        MoreFailed = Failed = false;
        if (SourceId is not { } source)
        {
            _read.Stop();
            _changed();
            return;
        }
        var reading = _read.RunAsync(_page.Owner, async ct =>
        {
            if (wait > TimeSpan.Zero) await Task.Delay(wait, _page.Time, ct);
            return await _page.Api.GroupsAsync(_page.Owner!, source, Typed.Trim(), null, ct);
        }, page => { Rows = Offers(source, page); _next = page.NextCursor; }, _ => { Failed = true; Rows = null; _next = null; });
        _changed();
        if (await reading) _changed();
    }

    public async Task ReadMoreAsync()
    {
        if (!HasMore || IsReadingMore || SourceId is not { } source || _next is not { } cursor) return;
        MoreFailed = false;
        var reading = _more.RunAsync(_page.Owner, ct => _page.Api.GroupsAsync(_page.Owner!, source, Typed.Trim(), cursor, ct),
            page => { Rows = [.. Rows ?? [], .. Offers(source, page)]; _next = page.NextCursor; }, _ => MoreFailed = true);
        _changed();
        if (await reading) _changed();
    }

    private static IReadOnlyList<AdminTvCollectionOffer> Offers(string source, AdminTvCollectionPage<AdminTvCollectionSourceGroup> page) =>
        [.. page.Items.Select(group => new AdminTvCollectionOffer(new(source, group.Name), group.EnabledCount))];

    private void Forget()
    {
        _read.Stop();
        _more.Stop();
        _next = null;
        MoreFailed = Failed = false;
    }

    public void Dispose() => Forget();
}
