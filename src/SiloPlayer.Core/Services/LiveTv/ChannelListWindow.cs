using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Tv;
using SiloPlayer.Core.Services.Tv;

namespace SiloPlayer.Core.Services.LiveTv;

/// <summary>
/// Where a list is opened: around a channel, at a number, at a place from 0, or with none of them at its start. The same
/// place asked for with another <see cref="Turn"/> is read again.
/// </summary>
public sealed record ChannelListOpening(int Turn)
{
    /// <summary>With this channel near the middle. A list that does not hold it opens at its start.</summary>
    public string? Around { get; init; }
    /// <summary>At the first channel numbered this or after. The whole lineup only.</summary>
    public string? FromNumber { get; init; }
    /// <summary>At this place whatever the list is. One past the end of a list that got shorter opens its last page.</summary>
    public int? Offset { get; init; }

    internal TvPageAt At => Around != null ? TvPageAt.Around(Around) : FromNumber != null ? TvPageAt.FromNumber(FromNumber)
        : Offset is { } offset ? TvPageAt.Offset(offset) : TvPageAt.Start;
}

/// <summary>
/// A stretch of one of the profile's channel lists, with what each channel shows now (WebUI <c>tvListWindow.ts</c>): opened
/// anywhere in the list and lengthened a page at a time either way. The server finds the place, searches and counts, so the
/// list costs the same for a hundred channels and for two hundred thousand: nothing here reads a lineup through.
/// <para>
/// Used from one thread, the view's: <c>post</c> queues the answers to it and never runs them in place. A row whose news is
/// the same is the same object as before.
/// </para>
/// </summary>
public sealed class ChannelListWindow(TvReadCoordinator reads, Action<Action> post) : IDisposable
{
    /// <summary>Channels a page holds: a few screens of rows, well under a page's size limit.</summary>
    public const int PageSize = 60;
    /// <summary>Pages held at once. Going on drops the pages furthest behind, so a long scroll holds no more.</summary>
    public const int PagesHeld = 8;

    private readonly List<TvOnNowPage> _pages = [];
    private TvListFilter? _filter;
    private ChannelListOpening? _opening;
    private CancellationTokenSource? _flight;
    // Failed edges, by the channel at the boundary: a refresh can issue a new cursor for the same edge.
    private string? _failedNext, _failedPrevious;
    private bool _disposed;

    /// <summary>Anything below changed.</summary>
    public event Action? Changed;

    /// <summary>The rows held, in the list's order. Another object only when they are other rows.</summary>
    public IReadOnlyList<TvOnNowItem> Rows { get; private set; } = [];
    /// <summary>The rows are the ones asked for: read, and not those of the list before.</summary>
    public bool Arrived { get; private set; }
    /// <summary>Where the first row held is in the whole list, from 0.</summary>
    public int Offset { get; private set; }
    /// <summary>How many channels the whole list holds.</summary>
    public int Total { get; private set; }
    /// <summary>The server had not looked through every program's title yet.</summary>
    public bool SearchPartial { get; private set; }
    /// <summary>When the list was read (this PC's clock).</summary>
    public DateTimeOffset AnsweredAt { get; private set; }
    public bool IsFetching => _flight != null;
    /// <summary>The list could not be opened; no rows are held then. A page more that failed is not this.</summary>
    public Exception? Error { get; private set; }

    public bool HasNext => NextCursor != null;
    public bool HasPrevious => PreviousCursor != null;
    public bool NextFailed => _failedNext != null && HasNext && _failedNext == Rows.LastOrDefault()?.Channel.Id;
    public bool PreviousFailed => _failedPrevious != null && HasPrevious && _failedPrevious == Rows.FirstOrDefault()?.Channel.Id;

    // A page that does not say how it goes on ends the list there.
    private string? NextCursor => Arrived && _pages[^1] is { Items.Count: > 0, Page: { HasMore: true, NextCursor: { Length: > 0 } cursor } } ? cursor : null;
    private string? PreviousCursor => Arrived && _pages[0].Position?.PreviousCursor is { Length: > 0 } cursor ? cursor : null;

    /// <summary>
    /// Opens a list at a place. The same list and place again do nothing. The rows of the list before stay until this one
    /// has answered; a read on its way for it is stopped.
    /// </summary>
    public void Open(TvListFilter filter, ChannelListOpening opening)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_opening == opening && _filter?.Key == filter.Key) return;
        if (_filter?.Key != filter.Key || opening.Around == null) _failedNext = _failedPrevious = null;
        (_filter, _opening) = (filter, opening);
        Arrived = false;
        Error = null;
        Read(opening.At, page =>
        {
            _pages.Clear();
            _pages.Add(page);
            AnsweredAt = reads.Time.GetUtcNow();
            Arrived = true;
            Compose();
        }, error =>
        {
            _pages.Clear();
            Rows = [];
            Offset = Total = 0;
            SearchPartial = false;
            Error = error;
        });
    }

    /// <summary>
    /// Reads the page after the rows held, or the one before them, and answers whether the server refused its cursor: the
    /// rows held are then out of date. Nothing is read, and nothing answered, while another read is out or with no such page.
    /// </summary>
    public void More(bool next, Action<bool> answered)
    {
        if (_disposed || _flight != null || (next ? NextCursor : PreviousCursor) is not { } cursor) return;
        Read(TvPageAt.Cursor(cursor), page =>
        {
            if (next)
            {
                _pages.Add(page);
                if (_pages.Count > PagesHeld) _pages.RemoveAt(0);
            }
            else
            {
                _pages.Insert(0, page);
                if (_pages.Count > PagesHeld) _pages.RemoveAt(_pages.Count - 1);
            }
            Compose();
            // A page that leads nowhere is not asked for again by itself.
            if (next) _failedNext = NextCursor == cursor ? Rows.LastOrDefault()?.Channel.Id : null;
            else _failedPrevious = PreviousCursor == cursor ? Rows.FirstOrDefault()?.Channel.Id : null;
            return () => answered(false);
        }, error =>
        {
            if (next) _failedNext = Rows.LastOrDefault()?.Channel.Id;
            else _failedPrevious = Rows.FirstOrDefault()?.Channel.Id;
            return () => answered(TvProblems.IsInvalidCursor(error));
        });
    }

    private void Read(TvPageAt at, Action<TvOnNowPage> done, Action<Exception> failed)
        => Read(at, page => { done(page); return null; }, error => { failed(error); return null; });

    /// <param name="done">Takes the page in; what it returns is run once everybody has heard of it.</param>
    private void Read(TvPageAt at, Func<TvOnNowPage, Action?> done, Func<Exception, Action?> failed)
    {
        Stop();
        var flight = _flight = new();
        var token = flight.Token;
        var filter = _filter!;
        _ = Run();

        async Task Run()
        {
            TvOnNowPage? page = null;
            Exception? error = null;
            try { page = await reads.ReadListPageAsync(filter, at, PageSize, token).ConfigureAwait(false); }
            catch (Exception failure) { error = failure; }
            post(() =>
            {
                if (_disposed || _flight != flight) return;
                _flight = null;
                flight.Dispose();
                // The viewer changed: the answer is nobody's, and nothing of it is said.
                var after = error == null ? done(page!) : error is OperationCanceledException && !TvProblems.IsTransient(error) ? null : failed(error);
                Changed?.Invoke();
                after?.Invoke();
            });
        }
    }

    private void Compose()
    {
        var known = new Dictionary<string, TvOnNowItem>(Rows.Count, StringComparer.Ordinal);
        foreach (var row in Rows) known[row.Channel.Id] = row;
        var rows = new List<TvOnNowItem>(_pages.Count * PageSize);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var page in _pages)
            foreach (var item in page.Items)
                if (seen.Add(item.Channel.Id)) rows.Add(known.TryGetValue(item.Channel.Id, out var before) && before.Equals(item) ? before : item);
        if (rows.Count != Rows.Count || !rows.Zip(Rows).All(static pair => ReferenceEquals(pair.First, pair.Second))) Rows = rows;
        var first = _pages[0];
        Offset = first.Position?.Offset ?? 0;
        Total = first.Position?.Total ?? rows.Count;
        SearchPartial = first.SearchPartial;
    }

    private void Stop()
    {
        if (_flight is not { } flight) return;
        _flight = null;
        flight.Cancel();
        flight.Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
