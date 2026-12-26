using SiloPlayer.Core.Models.Tv;
using SiloPlayer.Core.Services.Tv;

namespace SiloPlayer.ViewModels;

/// <summary>What On Now is asked to show. The counts and collections are null while they are not known.</summary>
public sealed record OnNowRequest
{
    /// <summary>The collection, favorites and group the page is narrowed to; never the search or the type.</summary>
    public TvListFilter List { get; init; } = TvListFilter.Everything;
    public string Search { get; init; } = "";
    public string? Kind { get; init; }
    /// <summary>Null until a first visit's lineup is counted: nothing is read until then.</summary>
    public OnNowLayout? Layout { get; init; }
    public int? Favorites { get; init; }
    public IReadOnlyList<TvCollection>? Collections { get; init; }
    public int? Uncollected { get; init; }
    /// <summary>The channels in no collection could not be counted: that is said where their shelf goes.</summary>
    public Exception? UncollectedError { get; init; }
    /// <summary>The channel "Continue watching" offers.</summary>
    public string? FollowedChannelId { get; init; }
    /// <summary>
    /// The page knows whether there is a channel to go back to. Until then places are drawn, though the channels are read:
    /// its panel stands over them, and would push them down.
    /// </summary>
    public bool Ready { get; init; } = true;

    public bool Searching => Search.Trim().Length > 0 || Kind != null;
}

public enum OnNowStatus
{
    /// <summary>Places are drawn for what is on its way.</summary>
    Loading,
    Rows,
    Empty,
    /// <summary>Nothing to show and the read failed.</summary>
    Failed,
}

/// <summary>
/// Live TV's landing view (WebUI <c>pages/tv/OnNowView.tsx</c>): what every channel shows now, as cards, as shelves of cards by
/// collection, or as a dense list. On Now is read in blocks of 50 channels by their place in the list, only those the rows on
/// screen need: the first screen is one read at any lineup size, and the lineup is never read through. A search asks the server
/// for channels by name and number and by what they have on now or later.
/// <para>
/// What is on screen is read again when a program on it ends, block by block, and stays in place while the answer comes. A block
/// that failed is said, and asked for again when the viewer says so, never by itself in a loop.
/// </para>
/// <para>Used from the view's thread; <c>post</c> queues news to it and never runs it in place.</para>
/// </summary>
public sealed class OnNowViewModel : IDisposable
{
    /// <summary>A search is sent to the server after this pause in typing.</summary>
    private static readonly TimeSpan SearchPause = TimeSpan.FromMilliseconds(250);
    // A search's order changes as programs start and end; one the server had not looked through fully is asked again sooner.
    private static readonly TimeSpan SearchAgain = TimeSpan.FromSeconds(60), PartialAgain = TimeSpan.FromSeconds(5);

    private readonly TvReadCoordinator _reads;
    private readonly Action<Action> _post;
    private readonly OnNowRefreshTimer _refresh;
    private readonly ITimer _pause;
    private readonly List<OnNowShelfViewModel> _rails = [];
    private OnNowBlocks? _blocks;
    private TvListFilter? _filter;
    // The last list of the same question, shown while the first answer after a return is on its way.
    private OnNowList? _before;
    private int? _total;
    private string _sentSearch = "";
    private bool _reopened;
    private (int First, int Last)? _rows, _visible;
    private ChannelPlayingFollower? _follower;
    private ChannelPlaying? _continueFrom;
    private bool _active;
    private bool _disposed;

    public OnNowViewModel(TvReadCoordinator reads, Action<Action> post)
    {
        _reads = reads;
        _post = post;
        _refresh = new(reads, RefreshShown, post);
        _pause = reads.Time.CreateTimer(_ => _post(SendSearch), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Something the view draws changed.</summary>
    public event Action? Changed;

    public OnNowRequest Request { get; private set; } = new();
    public OnNowStatus Status { get; private set; } = OnNowStatus.Loading;

    /// <summary>The page is shelves: <see cref="Rails"/>, then the channels in no collection as the grid at the foot.</summary>
    public bool Shelved { get; private set; }
    public IReadOnlyList<OnNowShelfViewModel> Rails => _rails;
    /// <summary>The shelf of the channels in no collection; null when there are none, or they are not counted yet.</summary>
    public OnNowShelf? Other { get; private set; }

    /// <summary>How many places the grid or list draws: the list's length once known, a screenful before.</summary>
    public int Count { get; private set; }
    /// <summary>A numbered channel has been seen: the rows keep a column for numbers.</summary>
    public bool Numbered { get; private set; }

    /// <summary>What failed: with <see cref="OnNowStatus.Failed"/> in the list's place, else said over the rows on screen.</summary>
    public Exception? Error { get; private set; }
    /// <summary>The search's order kept changing: it is opened again when the viewer says so.</summary>
    public bool Reordered { get; private set; }
    public bool HasFailure => Error != null || Reordered;
    /// <summary>The server refused the words: they are cleared, not asked again.</summary>
    public bool SearchRefused => Request.Search.Trim().Length > 0 && Error != null && Core.Api.TvProblems.IsSearchRefused(Error);
    /// <summary>The server is still looking through program titles.</summary>
    public bool SearchPartial { get; private set; }

    /// <summary>"Continue watching" has a place on the page, also while its channel is still being asked about.</summary>
    public bool OffersContinue { get; private set; }
    /// <summary>The last channel with what it shows now; null until that is known.</summary>
    public TvOnNowItem? ContinueItem { get; private set; }

    /// <summary>The channel at a place in the list; null while it is not read.</summary>
    public TvOnNowItem? ItemAt(int position)
        => _blocks?.Current.ByPosition.GetValueOrDefault(position) ?? _before?.ByPosition.GetValueOrDefault(position);

    /// <summary>A channel as any list on the page holds it now.</summary>
    public TvOnNowItem? Find(string channelId)
    {
        foreach (var list in new[] { _blocks?.Current, _before })
            if (list?.ReadItems?.FirstOrDefault(item => item.Channel.Id == channelId) is { } held) return held;
        return ContinueItem?.Channel.Id == channelId ? ContinueItem : null;
    }

    public void Show(OnNowRequest request)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var typed = request.Search.Trim();
        if (typed != Request.Search.Trim())
        {
            // A cleared search needs no pause: the whole list is what was there before it.
            if (typed.Length == 0) _sentSearch = "";
            _pause.Change(typed.Length == 0 ? Timeout.InfiniteTimeSpan : SearchPause, Timeout.InfiniteTimeSpan);
        }
        Request = request;
        Apply();
    }

    public void Activate()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_active) return;
        _active = true;
        foreach (var rail in _rails) rail.Activate();
        Apply();
    }

    /// <summary>Nobody sees the view: nothing more is read. What it holds stays drawn for the way back.</summary>
    public void Deactivate()
    {
        if (!_active) return;
        _active = false;
        _refresh.Disarm();
        foreach (var rail in _rails) rail.Deactivate();
        Hold();
        _blocks?.Leave();
        _blocks = null;
        _follower?.Dispose();
        _follower = null;
    }

    /// <summary>
    /// The rows the view has made, with a margin, and those truly on screen. The blocks of the first are read, and those of the
    /// second are the ones read again as programs end.
    /// </summary>
    public void ShowRows(int first, int last, int firstVisible, int lastVisible)
    {
        if (_rows == (first, last) && _visible == (firstVisible, lastVisible)) return;
        (_rows, _visible) = ((first, last), (firstVisible, lastVisible));
        Read();
        ArmRefresh();
    }

    /// <summary>Asks again for what failed; a search whose order changed is opened again from its first block.</summary>
    public void Retry()
    {
        if (Reordered) _blocks?.Reopen();
        else _blocks?.RetryFailed();
    }

    private void SendSearch()
    {
        if (_disposed || _sentSearch == Request.Search.Trim()) return;
        _sentSearch = Request.Search.Trim();
        Apply();
    }

    private bool Deciding => Request.Layout == null || Shelving && (Request.Favorites == null || Request.Collections == null);
    // Shelves are for the whole lineup: a filter or a search already narrows it.
    private bool Shelving => Request.Layout == OnNowLayout.Shelves && !Request.Searching && Request.List == TvListFilter.Everything;

    private void Apply()
    {
        var collections = Request.Collections ?? [];
        Shelved = Shelving && !Deciding && OnNowShelves.Any(Request.Favorites ?? 0, collections);
        var shelves = Shelved ? OnNowShelves.Of(Request.Favorites ?? 0, collections, Request.Uncollected ?? 0) : [];
        Other = shelves.FirstOrDefault(shelf => shelf.IsOther);
        MatchRails(shelves.Where(shelf => !shelf.IsOther).ToList());

        // With shelves the list read is the open shelf's: the channels in no collection, which the server keeps.
        var narrowed = Request.List with { Kind = Request.Kind };
        var filter = Deciding || Shelved && Other == null ? null
            : Shelved ? Other!.Filter
            : _sentSearch == Request.Search.Trim() ? narrowed with { Search = _sentSearch.Length > 0 ? _sentSearch : null }
            // Not sent until the typing rests. The rows stay until then.
            : _filter != null && _filter with { Search = null } == narrowed ? _filter : null;
        if (filter?.Key != _filter?.Key)
        {
            _blocks?.Dispose();
            _blocks = null;
            (_filter, _before, _total, _reopened) = (filter, null, null, false);
            (_rows, _visible) = (null, null);
        }
        Read();
        Follow();
        Update();
    }

    private void MatchRails(List<OnNowShelf> shelves)
    {
        for (var at = _rails.Count - 1; at >= 0; at--)
            if (!shelves.Exists(shelf => shelf.Id == _rails[at].Shelf.Id))
            {
                _rails[at].Dispose();
                _rails.RemoveAt(at);
            }
        for (var at = 0; at < shelves.Count; at++)
        {
            var held = _rails.FindIndex(rail => rail.Shelf.Id == shelves[at].Id);
            if (held < 0)
            {
                var rail = new OnNowShelfViewModel(_reads, shelves[at], _post);
                _rails.Insert(at, rail);
                if (_active) rail.Activate();
                continue;
            }
            var kept = _rails[held];
            if (held != at)
            {
                _rails.RemoveAt(held);
                _rails.Insert(at, kept);
            }
            kept.Update(shelves[at]);
        }
    }

    /// <summary>Reads the blocks the rows need. The channels in no collection wait until their grid comes near the screen.</summary>
    private void Read()
    {
        if (!_active || _filter == null || Shelved && _rows == null) return;
        if (_blocks == null)
        {
            _blocks = new(_reads, _filter, _post);
            _blocks.Changed += Update;
        }
        var (first, last) = _rows ?? (0, 0);
        if (_total is > 0 and { } total) (first, last) = (Math.Min(first, total - 1), Math.Min(last, total - 1));
        var from = _blocks.BlockAt(first);
        var wanted = Enumerable.Range(from, _blocks.BlockAt(Math.Max(first, last)) - from + 1);
        // The first page of a search says the order of any later one.
        _blocks.Show([.. _filter.FollowsPrograms ? wanted.Prepend(0).Distinct() : wanted]);
    }

    private void Update()
    {
        if (_disposed) return;
        var list = _blocks?.Current ?? OnNowList.Nothing;
        if (list.Items != null) _before = null;
        if (list.Total is { } counted && counted != _total)
        {
            _total = counted;
            // Fewer rows than before: the blocks asked for may lie past the end.
            Read();
            list = _blocks?.Current ?? list;
        }
        Numbered |= list.ReadItems?.Any(item => !string.IsNullOrEmpty(item.Channel.Number)) == true;

        // A cursor cannot protect reads by place from a change between blocks. The search is opened again once by itself; if it
        // keeps changing it waits for the viewer.
        Reordered = false;
        if (_filter?.FollowsPrograms == true && list is { Drifted: true, IsFetching: false, Stale: false, Error: null, FailedBlock: null })
        {
            if (_reopened) Reordered = true;
            else
            {
                _reopened = true;
                _blocks!.Reopen();
            }
        }
        // TV turned off is the page's to say: the capability is being asked again.
        var error = list.Error ?? list.FailedError ?? (Shelved && Other == null ? Request.UncollectedError : null);
        Error = Core.Api.TvProblems.IsDisabled(error) ? null : error;
        SearchPartial = _filter?.FollowsPrograms == true && list.SearchPartial && error == null;

        var rows = _total ?? _before?.Total;
        Status = !Request.Ready || Deciding || _filter == null && !Shelved ? OnNowStatus.Loading
            : rows > 0 ? OnNowStatus.Rows
            : Error != null ? OnNowStatus.Failed
            : Shelved ? OnNowStatus.Rows
            // A partial index can still find matches after an empty first page.
            : rows == 0 && !SearchPartial ? OnNowStatus.Empty : OnNowStatus.Loading;
        Count = Status switch
        {
            OnNowStatus.Rows when Shelved => Other == null ? 0 : rows ?? Other.Count,
            OnNowStatus.Rows => rows!.Value,
            OnNowStatus.Loading => Request.Layout == OnNowLayout.List ? 10 : 8,
            _ => 0,
        };
        ShowContinue();
        ArmRefresh();
        Changed?.Invoke();
    }

    /// <summary>
    /// The channel this PC watched last need not be among the cards, or in the lists at all: its own read answers. Also when the
    /// cards hold it, as theirs is for the instant it was read and would go on naming a short clip that has ended.
    /// </summary>
    private void Follow()
    {
        var channelId = Request.Searching || !_active ? null : Request.FollowedChannelId;
        if (_follower?.ChannelId == channelId) return;
        _follower?.Dispose();
        _follower = null;
        if (Request.FollowedChannelId == null || ContinueItem?.Channel.Id != Request.FollowedChannelId) (ContinueItem, _continueFrom) = (null, null);
        if (channelId == null) return;
        _follower = new(_reads, channelId, _post);
        _follower.Changed += Update;
    }

    private void ShowContinue()
    {
        if (_follower != null)
        {
            var playing = _follower.Current;
            if (playing.Known)
            {
                // Kept while its news is the same, so the panel is drawn again only for news.
                if (!ReferenceEquals(playing, _continueFrom)) (ContinueItem, _continueFrom) = (playing.AsItem(), playing);
            }
            // The lineup's own item stands in until the channel's read answers, and when it says the channel is gone.
            else if (_blocks?.Current.ReadItems?.FirstOrDefault(item => item.Channel.Id == _follower.ChannelId) is { } listed) (ContinueItem, _continueFrom) = (listed, null);
            else if (_follower.IsGone) (ContinueItem, _continueFrom) = (null, null);
        }
        OffersContinue = Request.FollowedChannelId != null && !Request.Searching && (ContinueItem != null || _follower?.IsGone != true);
    }

    private void ArmRefresh()
    {
        if (_blocks?.Current is not { ReadItems: not null, Error: null, IsFetching: false, Stale: false, FailedBlock: null } list || _filter!.FollowsPrograms && list.Drifted)
        {
            _refresh.Disarm();
            return;
        }
        var due = OnNowSchedule.NextChange(OnScreen(list));
        if (!_filter!.FollowsPrograms)
        {
            _refresh.Arm(due);
            return;
        }
        // Channels outside the rows can start matching before any program on screen ends.
        var again = list.AnsweredAt + _reads.Clock.Offset + (list.SearchPartial ? PartialAgain : SearchAgain);
        _refresh.Arm(due < again ? due : again, list.SearchPartial ? PartialAgain : null);
    }

    private IEnumerable<TvOnNowItem> OnScreen(OnNowList list)
    {
        if (_visible is not { } visible) return list.ReadItems!;
        return Enumerable.Range(visible.First, Math.Max(0, visible.Last - visible.First + 1))
            .Select(position => list.ByPosition.GetValueOrDefault(position)).OfType<TvOnNowItem>();
    }

    private void RefreshShown()
    {
        if (_blocks == null) return;
        // A search's order changes as programs start and end: it is read again whole.
        if (_filter!.FollowsPrograms || _visible is not { } visible)
        {
            _blocks.Refresh();
            return;
        }
        var from = _blocks.BlockAt(visible.First);
        _blocks.RefreshBlocks(Enumerable.Range(from, _blocks.BlockAt(Math.Max(visible.First, visible.Last)) - from + 1));
    }

    private void Hold()
    {
        if (_blocks?.Current is { Items: not null } current) _before = current;
    }

    public void Dispose()
    {
        if (_disposed) return;
        Deactivate();
        _disposed = true;
        _refresh.Dispose();
        _pause.Dispose();
        foreach (var rail in _rails) rail.Dispose();
        _rails.Clear();
    }
}

/// <summary>
/// A shelf's first cards, read by a request of their own when the shelf comes near the screen (WebUI <c>ShelfCards</c>): a page of
/// many shelves reads the ones the viewer scrolls to. Browsing it reads one more page, and "See all" opens the rest. The cards
/// are read again when a program on them ends while the shelf is near.
/// </summary>
public sealed class OnNowShelfViewModel : IDisposable
{
    private readonly TvReadCoordinator _reads;
    private readonly Action<Action> _post;
    private readonly OnNowRefreshTimer _refresh;
    private OnNowBlocks? _blocks;
    private IReadOnlyList<TvOnNowItem>? _items;
    private int? _total;
    private bool _active, _near, _extended, _disposed;

    public OnNowShelfViewModel(TvReadCoordinator reads, OnNowShelf shelf, Action<Action> post)
    {
        _reads = reads;
        _post = post;
        Shelf = shelf;
        _refresh = new(reads, RefreshShown, post);
    }

    public event Action? Changed;

    public OnNowShelf Shelf { get; private set; }
    /// <summary>The shelf is on screen or about to be.</summary>
    public bool IsNear => _near;
    public Exception? Error { get; private set; }

    /// <summary>
    /// Places on the shelf: a few until it has answered, then up to two pages of them, so browsing it adds nothing under the
    /// viewer's hand. None when it could not be read.
    /// </summary>
    public int Slots => _items != null ? Math.Min(_total ?? Shelf.Count, 2 * OnNowShelf.PageSize)
        : Error != null ? 0 : Math.Min(Shelf.Count, OnNowShelf.Placeholders);

    public TvOnNowItem? ItemAt(int position) => position < _items?.Count ? _items[position] : null;

    /// <summary>The same shelf with another name or count.</summary>
    public void Update(OnNowShelf shelf)
    {
        if (Shelf == shelf) return;
        Shelf = shelf;
        Changed?.Invoke();
    }

    public void SetNear(bool near)
    {
        if (_near == near || _disposed) return;
        _near = near;
        Read();
        Draw();
    }

    /// <summary>The viewer browsed the shelf, or it is wide enough to show the next page.</summary>
    public void Extend()
    {
        if (_extended || Shelf.Count <= OnNowShelf.PageSize) return;
        _extended = true;
        Read();
    }

    public void Activate()
    {
        _active = true;
        Read();
    }

    public void Deactivate()
    {
        _active = false;
        _refresh.Disarm();
        _blocks?.Leave();
        _blocks = null;
    }

    public void Retry() => _blocks?.RetryFailed();

    private void Read()
    {
        if (!_active || _disposed) return;
        if (!_near)
        {
            // Nothing is read for a shelf nobody sees; what it shows is kept.
            _blocks?.Show();
            _refresh.Disarm();
            return;
        }
        if (_blocks == null)
        {
            _blocks = new(_reads, Shelf.Filter, _post, OnNowShelf.PageSize);
            _blocks.Changed += Draw;
        }
        _blocks.Show(_extended ? [0, 1] : [0]);
    }

    private void Draw()
    {
        if (_disposed) return;
        if (_blocks?.Current is { } list)
        {
            _items = list.Items ?? _items;
            _total = list.Total ?? _total;
            var error = (list.Items == null ? list.Error : null) ?? list.FailedError;
            Error = Core.Api.TvProblems.IsDisabled(error) ? null : error;
            if (_near && list is { Items: not null, IsFetching: false }) _refresh.Arm(OnNowSchedule.NextChange(list.Items));
            else _refresh.Disarm();
        }
        Changed?.Invoke();
    }

    // The first page is kept current while a failed second one waits for the viewer.
    private void RefreshShown() => _blocks?.RefreshBlocks(_blocks.Current.FailedBlock == null && _extended ? [0, 1] : [0]);

    public void Dispose()
    {
        if (_disposed) return;
        Deactivate();
        _disposed = true;
        _refresh.Dispose();
    }
}
