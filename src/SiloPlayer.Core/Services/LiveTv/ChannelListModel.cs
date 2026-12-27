using System.Text.RegularExpressions;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Tv;
using SiloPlayer.Core.Services.Tv;

namespace SiloPlayer.Core.Services.LiveTv;

/// <summary>A key that moves in the channel list, its groups or the picker.</summary>
public enum ChannelListKey { Up, Down, Left, Right, PageUp, PageDown, Home, End }

/// <summary>What the channel list needs of the panel that draws it. Called on the panel's thread; nothing here may answer in place.</summary>
public interface IChannelListView
{
    /// <summary>Keyboard focus is on a row, or on the list itself.</summary>
    bool RowsHaveFocus { get; }
    bool SearchHasFocus { get; }

    /// <summary>
    /// Puts these rows in and stands at <paramref name="top"/> px, in one step: the viewer never sees the rows at another
    /// place. Rows that stay are the same objects. Until the list stands there, no other place is reported.
    /// </summary>
    void ShowRows(IReadOnlyList<TvOnNowItem> rows, double top);
    /// <summary>Goes there at once, without a slide.</summary>
    void ScrollTo(double top);
    /// <summary>The list itself takes the focus while the row that has it is replaced.</summary>
    void HoldFocus();
    /// <summary>Focuses the row at this place once it is drawn. The list does not scroll for it: it stands where it was put.</summary>
    void FocusRow(int index);
    /// <summary>Focuses the search box, behind what it holds.</summary>
    void FocusSearch();
    /// <summary>Focuses the entry of this key, <see cref="ChannelListModel.PickerKey"/> for the way to the sources' groups.</summary>
    void FocusGroup(string key);
}

/// <summary>How the channel list opens.</summary>
/// <param name="CurrentId">The channel that plays: marked, in view and focused when the list opens.</param>
public sealed record ChannelListOptions(string CurrentId)
{
    /// <summary>Digits typed while watching: the list opens in number entry, on that number.</summary>
    public string? InitialNumber { get; init; }
    /// <summary>The viewer last browsed by group (<see cref="LiveGuidePreferences.ListByGroup"/>).</summary>
    public bool ByGroup { get; init; }
    /// <summary>The playing channel's group where the player knows the channel, empty for none. Null asks the server, when it matters.</summary>
    public string? CurrentGroup { get; init; }
    public Action<bool>? RememberByGroup { get; init; }
    /// <summary>There is a Live page to show a later program in. Without one such a row plays its channel.</summary>
    public bool CanShowInGuide { get; init; }
    /// <summary>A row's height in px: two lines of text beside a logo, and a finger's reach.</summary>
    public double RowHeight { get; init; } = 64;
}

/// <summary>What stands in the list's place while it has no row to show.</summary>
public sealed record ChannelListEmpty(string Text, bool CanClearSearch, bool CanRetry);

/// <summary>
/// The player's channel list (WebUI <c>components/tv/ChannelTray.tsx</c>): every channel with what it shows now, narrowed by a
/// group or a search, to pick one from beside the picture.
/// <para>
/// It holds a lineup of any length, because it never holds the lineup. It opens with one page of channels around the playing
/// one and reads a page more either way as the viewer scrolls; the pages furthest behind are let go. The server finds the
/// place, makes the search, goes to a typed number and counts, so opening the list, a keystroke and a scroll each cost a
/// request or none.
/// </para>
/// <para>
/// A search, and a number typed, look in the whole lineup whichever group is chosen. A search finds channels by name, call
/// sign and number, then by what they have on air, then by a program of the next 24 hours: such a row says when that is and
/// opens the guide there. A typed number puts the list on All, at that number or the next one after it.
/// </para>
/// <para>Used from the panel's thread only; <c>post</c> queues news to it and never runs it in place.</para>
/// </summary>
public sealed partial class ChannelListModel : IDisposable
{
    /// <summary>The key of the groups' last entry, which opens the picker.</summary>
    public const string PickerKey = "groups";
    /// <summary>Typed digits stay one number for this long after the last.</summary>
    private static readonly TimeSpan NumberEntry = TimeSpan.FromMilliseconds(1_500);
    /// <summary>The list goes to a typed number, and a search is made, after this pause in typing.</summary>
    private static readonly TimeSpan TypingPause = TimeSpan.FromMilliseconds(250);
    /// <summary>More rows are read when the view comes this close to an end of the rows held.</summary>
    private const int NearEndRows = 12;
    // Rows drawn past the view: what they show is kept right as well.
    private const int DrawnPast = 6;
    private const int LongestNumber = 8;
    // A search's order changes as programs start and end; one the server had not looked through fully is asked again sooner.
    private static readonly TimeSpan SearchAgain = TimeSpan.FromSeconds(60), PartialAgain = TimeSpan.FromSeconds(5);

    /// <summary>A place the list was sent to, in the list named: a number, an end, or the rows around a channel read again.</summary>
    private sealed record Jump(string ListKey, ChannelListOpening Opening, bool LandLast = false);

    /// <summary>Something done once a while has passed without it being asked for again.</summary>
    private sealed class Pause : IDisposable
    {
        private readonly TimeSpan _wait;
        private readonly ITimer _timer;
        private long _turn;

        public Pause(TvReadCoordinator reads, Action<Action> post, TimeSpan wait, Action run)
        {
            _wait = wait;
            _timer = reads.Time.CreateTimer(_ =>
            {
                // A timer that rang just before it was set again or called off is not acted on.
                var turn = Volatile.Read(ref _turn);
                post(() => { if (turn == _turn) run(); });
            }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        public void Restart()
        {
            _timer.Change(_wait, Timeout.InfiniteTimeSpan);
            Interlocked.Increment(ref _turn);
        }

        public void Cancel()
        {
            _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            Interlocked.Increment(ref _turn);
        }

        public void Dispose()
        {
            Interlocked.Increment(ref _turn);
            _timer.Dispose();
        }
    }

    private readonly TvReadCoordinator _reads;
    private readonly IChannelListView _view;
    private readonly ChannelListOptions _options;
    private readonly Action<Action> _post;
    private readonly ChannelListWindow _window;
    private readonly ChannelListGroups _groups;
    private readonly OnNowRefreshTimer _refresh;
    private readonly Pause _searchPause, _numberPause, _numberEntry;

    /// <summary>The search the rows are of; the box may be ahead of it.</summary>
    private string _q = "";
    private Jump? _jump;
    private int _turn;
    /// <summary>The row the viewer moved to. Null: where the list was opened.</summary>
    private string? _activeId;
    private Dictionary<string, int> _indexById = [];
    private IReadOnlyList<TvOnNowItem> _shown = [];
    private string? _shownList;
    private int? _pickFirstTurn;
    /// <summary>The list and place whose rows have been put where they were opened.</summary>
    private string? _placed;
    private bool _firstPlacement = true;
    // What the rows on their way are to do once they are in: take focus, and stand where the rows they replace stood.
    private bool _focusOnArrival;
    private (string Id, double Top)? _keepOnArrival;
    private double _top, _height;
    /// <summary>The list was read again for a refused cursor, and no page has come since.</summary>
    private string? _restarted;
    private string _lineupKey;
    private bool _lineupOwed;
    private int _posted;
    private bool _started, _disposed;

    public ChannelListModel(TvReadCoordinator reads, IChannelListView view, ChannelListOptions options, Action<Action> post)
    {
        _reads = reads;
        _view = view;
        _options = options;
        _post = post;
        _lineupKey = reads.LineupKey;
        _window = new(reads, post);
        _window.Changed += Apply;
        // Digits typed while watching mean the whole lineup.
        _groups = new(reads, options.CurrentId, options.ByGroup && string.IsNullOrEmpty(options.InitialNumber), options.CurrentGroup, post);
        _groups.Changed += Apply;
        _refresh = new(reads, ReadAgain, post);
        _searchPause = new(reads, post, TypingPause, () => { _q = Search.Trim(); Apply(); });
        _numberPause = new(reads, post, TypingPause, GoToNumber);
        _numberEntry = new(reads, post, NumberEntry, () => { TypedNumber = ""; Changed?.Invoke(); });
        TypedNumber = options.InitialNumber ?? "";
        if (IsNumber(TypedNumber)) _jump = new(ChannelListGroups.AllKey, new(++_turn) { FromNumber = TypedNumber });
        reads.LineupChanged += OnMoment;
        reads.WindowShownChanged += OnMoment;
    }

    /// <summary>What stands around the rows changed. The rows themselves come through the view.</summary>
    public event Action? Changed;
    /// <summary>A channel to go to.</summary>
    public event Action<string>? Picked;
    /// <summary>A program that starts later, which a search found: the guide opens at that channel and time.</summary>
    public event Action<string, DateTimeOffset>? GuideAsked;

    public string CurrentId => _options.CurrentId;
    public double RowHeight => _options.RowHeight;
    public IReadOnlyList<TvOnNowItem> Rows => _window.Rows;
    /// <summary>The whole list's length, of which the rows are a stretch.</summary>
    public int Total => _window.Total;
    /// <summary>Where the first row is in the whole list, from 0.</summary>
    public int Offset => _window.Offset;
    /// <summary>The search box's text.</summary>
    public string Search { get; private set; } = "";
    /// <summary>The number being typed; empty for none.</summary>
    public string TypedNumber { get; private set; }
    /// <summary>The groups stand beside the list rather than above it: their keys and the list's follow.</summary>
    public bool Wide { get; set; }

    public IReadOnlyList<ChannelGroup> Groups => _groups.Entries;
    public ChannelGroup Group => _groups.Current;
    /// <inheritdoc cref="ChannelListGroups.Settled"/>
    public bool GroupsSettled => _groups.Settled;
    /// <summary>The entry shown as pressed; null while a search looks in the whole lineup.</summary>
    public string? PressedGroup => Searching ? null : Group.Key;
    /// <summary>How many groups the picker holds. The way to it is offered when there are any.</summary>
    public int SourceGroupCount => _groups.Sources?.Count ?? 0;
    /// <summary>The picker, while it stands in the list's place.</summary>
    public ChannelGroupPicker? Picker { get; private set; }

    /// <summary>The rows shown are not the ones asked for yet.</summary>
    public bool Busy => !_window.Arrived || _q != Search.Trim();
    /// <summary>A refresh may keep usable rows on screen, but a change of filter may not.</summary>
    public bool RowsCurrent => _q == Search.Trim() && _shownList == ListKey;
    public bool IsFetching => _window.IsFetching;
    /// <summary>The page before the rows, or after them, could not be read: said there, with a way to try again.</summary>
    public bool PreviousFailed => Picker == null && _window.PreviousFailed;
    public bool NextFailed => Picker == null && _window.NextFailed;
    /// <summary>The server is still looking through program titles.</summary>
    public bool ChecksPrograms => Picker == null && _window.Arrived && _q.Length > 0 && _window.SearchPartial;

    /// <summary>What to say in place of the rows; null while there are any, and where something else says it.</summary>
    public ChannelListEmpty? Empty
    {
        get
        {
            if (Rows.Count > 0 || Picker != null || ChecksPrograms) return null;
            var failed = _window.Error != null;
            var refused = _q.Length > 0 && TvProblems.IsSearchRefused(_window.Error);
            var text = !_window.Arrived
                ? refused ? LiveStrings.Get("web.tv.search.refused.title", "Silo can\u2019t search for that")
                    : failed ? LiveStrings.Get("web.tv.onNow.loadFailed", "Couldn\u2019t load what\u2019s on.")
                    : LiveStrings.Get("web.ui.loading", "Loading...")
                : Searching ? LiveStrings.Get("web.tv.search.empty.title", "No channels match your search")
                : Group.Kind switch
                {
                    ChannelGroupKind.Source => LiveStrings.Get("web.tv.groups.empty.title", "No channels in this group"),
                    ChannelGroupKind.Favorites => LiveStrings.Get("web.tv.guide.emptyFavorites.title", "No favorite channels"),
                    _ => LiveStrings.Get("web.tv.guide.emptyCollection.title", "No channels in this collection"),
                };
            return new(text, CanClearSearch: Searching && (refused || !failed), CanRetry: failed && !refused);
        }
    }

    /// <summary>The row that holds the list's one tab stop: the one moved to, else where the list was opened, else the playing one.</summary>
    public int ActiveIndex => _activeId != null && _indexById.TryGetValue(_activeId, out var moved) ? moved
        : OpenedIndex ?? _indexById.GetValueOrDefault(CurrentId);

    /// <summary>The width, in characters, that every number of the rows fits: at least two, at most eight.</summary>
    public int NumberChars => Math.Clamp(Rows.Max(static row => row.Channel.Number?.Length) ?? 0, 2, 8);

    private bool Searching => Search.Trim().Length > 0;
    // Which list the rows are of: a search of the whole lineup, or the group chosen.
    private string ListKey => _q.Length > 0 ? "q:" + _q : Group.Key;
    private string WindowKey => ListKey + "#" + Opening.Turn;
    private Jump? JumpHere => _jump?.ListKey == ListKey ? _jump : null;
    // A list not sent anywhere opens around the playing channel; a search at its best match.
    private ChannelListOpening Opening => JumpHere?.Opening ?? new(0) { Around = _q.Length > 0 ? null : CurrentId };
    private int? OpenedIndex => Opening.Around is { } around ? _indexById.TryGetValue(around, out var at) ? at : null
        : JumpHere?.LandLast == true ? Math.Max(0, Rows.Count - 1) : 0;

    /// <summary>Reads the list. The view must be ready to be called.</summary>
    public void Start()
    {
        if (_started || _disposed) return;
        _started = true;
        if (TypedNumber.Length > 0) _numberEntry.Restart();
        Apply();
    }

    // --- the rows, their place and what is read

    /// <summary>
    /// Everything follows from the group, the search and where the list was sent: the list they name is opened, its rows are
    /// put where they belong, and what is still missing is read.
    /// </summary>
    private void Apply()
    {
        if (_disposed || !_started) return;
        Picker?.Update(_groups.Sources ?? []);
        // Not before it is known on which group the list opens.
        if (_groups.Ready) _window.Open(_q.Length > 0 ? new() { Search = _q } : Group.Filter, Opening);
        var pickFirst = _pickFirstTurn == Opening.Turn && _window.Arrived;
        if (pickFirst) _pickFirstTurn = null;
        Arrange();
        ReadNear();
        ArmRefresh();
        Changed?.Invoke();
        if (pickFirst && !Busy && Searching && Picker == null && Offset == 0 && Rows.Count > 0) Pick(Rows[0]);
    }

    private void Arrange()
    {
        if (_window.Arrived) _shownList = ListKey;
        var rows = Rows;
        var before = _shown;
        var changed = !ReferenceEquals(rows, before);
        if (changed)
        {
            _shown = rows;
            _indexById = new(rows.Count, StringComparer.Ordinal);
            for (var at = 0; at < rows.Count; at++) _indexById[rows[at].Channel.Id] = at;
        }
        if (!_window.Arrived || rows.Count == 0 || _height <= 0)
        {
            // Even a list abandoned before its answer invalidates the previous placement.
            if (!_window.Arrived || rows.Count == 0) _placed = null;
            if (!changed) return;
            // Nothing is placed before the list has a height; the rows it is to be placed by are there.
            _top = 0;
            _view.ShowRows(rows, 0);
            return;
        }
        if (_placed != WindowKey)
        {
            // Another list, or this one opened somewhere else: the rows are put where they were asked for.
            var first = _firstPlacement;
            _firstPlacement = false;
            _placed = WindowKey;
            var (focus, keep) = (_focusOnArrival, _keepOnArrival);
            ForgetArrival();
            var top = keep is { } kept && _indexById.TryGetValue(kept.Id, out var held) ? held * RowHeight - kept.Top
                : Opening.FromNumber != null ? (OpenedIndex ?? ActiveIndex) * RowHeight
                : (OpenedIndex ?? ActiveIndex) * RowHeight - (_height - RowHeight) / 2;
            Stand(top, changed || keep != null);
            // The list opens focused on its row, unless a search is being typed.
            if (focus || first && !_view.SearchHasFocus) _view.FocusRow(ActiveIndex);
            return;
        }
        if (!changed) return;
        // The same list with a page more: rows added before the ones held push them down, so the view is moved by as much.
        var shift = 0;
        if (before.Count > 0)
        {
            if (_indexById.TryGetValue(before[0].Channel.Id, out var now)) shift = now;
            else for (var at = 0; at < before.Count; at++)
                if (before[at].Channel.Id == rows[0].Channel.Id) { shift = -at; break; }
        }
        Stand(_top + shift * RowHeight, true);
    }

    private void Stand(double top, bool rows)
    {
        _top = Math.Clamp(top, 0, Math.Max(0, Rows.Count * RowHeight - _height));
        if (rows) _view.ShowRows(Rows, _top);
        else _view.ScrollTo(_top);
        FollowRefresh();
    }

    /// <summary>The viewer scrolled, or the list got another height. Not told of a move the model asked for before it is there.</summary>
    public void ViewMoved(double top, double height)
    {
        if (_disposed || top == _top && height == _height) return;
        var laidOut = _height <= 0 && height > 0;
        (_top, _height) = (top, height);
        FollowRefresh();
        if (laidOut) Arrange();
        ReadNear();
        ArmRefresh();
    }

    // Not before the rows stand where they were opened: until then the view is at their top.
    private bool Standing => _window.Arrived && _placed == WindowKey;

    /// <summary>A page more as the view comes near an end of the rows held.</summary>
    private void ReadNear()
    {
        if (!Standing || _window.IsFetching || _height <= 0) return;
        var first = (int)Math.Floor(_top / RowHeight);
        var last = (int)Math.Ceiling((_top + _height) / RowHeight);
        if (_window.HasNext && !_window.NextFailed && last >= Rows.Count - NearEndRows) ReadMore(next: true, asked: false);
        else if (_window.HasPrevious && !_window.PreviousFailed && first < NearEndRows) ReadMore(next: false, asked: false);
    }

    /// <summary>
    /// Reads on. A cursor the server no longer takes (minutes old, or the lineup changed) means the rows held are out of date:
    /// the ones in view are read again. A second refusal in a row waits for the viewer, just like a network error.
    /// </summary>
    private void ReadMore(bool next, bool asked)
    {
        var at = WindowKey;
        _window.More(next, refused =>
        {
            if (_disposed || _placed != at) return;
            if (!refused) _restarted = null;
            else if (asked || _restarted != ListKey)
            {
                _restarted = ListKey;
                Reopen();
            }
        });
        ArmRefresh();
        // The way to try a failed page again waits while another read is out.
        if (PreviousFailed || NextFailed) Changed?.Invoke();
    }

    /// <summary>The viewer asks again for a page that failed.</summary>
    public void RetryPage(bool next) => ReadMore(next, asked: true);

    /// <summary>The viewer asks again for a list that could not be read.</summary>
    public void Retry() => ReadAgain();

    private int Middle => Math.Min(Rows.Count - 1, (int)Math.Floor((_top + _height / 2) / RowHeight));

    // The old rows can still be scrolled while a refresh is out. Only replace the request if
    // the viewer has moved too far for the new page to hold the view.
    private void FollowRefresh()
    {
        if (_keepOnArrival == null || !_window.IsFetching) return;
        var middle = Middle;
        if (middle < 0) return;
        if (Opening.Around is { } id && _indexById.TryGetValue(id, out var at)
            && Math.Abs((_top + _height / 2) / RowHeight - at) > Math.Max(1, (ChannelListWindow.PageSize - _height / RowHeight) / 2))
            Reopen();
        else _keepOnArrival = (Rows[middle].Channel.Id, middle * RowHeight - _top);
    }

    /// <summary>Reads the rows in view again, where they are: programs have ended, or the list changed under them.</summary>
    private void Reopen()
    {
        var middle = Middle;
        if (middle < 0) return;
        var id = Rows[middle].Channel.Id;
        _keepOnArrival = (id, middle * RowHeight - _top);
        _focusOnArrival = _view.RowsHaveFocus;
        _jump = new(ListKey, new(++_turn) { Around = id });
        Apply();
    }

    /// <summary>
    /// Rows of this list are read again where they stand. With none, or only the rows of the list before while this one is on
    /// its way, it is read again where it was opened.
    /// </summary>
    private void ReadAgain()
    {
        if (_disposed) return;
        _lineupOwed = false;
        if (Rows.Count > 0 && _window.Arrived)
        {
            Reopen();
            return;
        }
        _jump = new(ListKey, Opening with { Turn = ++_turn }, JumpHere?.LandLast == true);
        Apply();
    }

    private void OnMoment()
    {
        if (Interlocked.Exchange(ref _posted, 1) != 0) return;
        _post(() =>
        {
            Interlocked.Exchange(ref _posted, 0);
            if (_disposed) return;
            // The rows held are of the lineup before, a late page of it too. A hidden window reads them when it is back.
            var key = _reads.LineupKey;
            if (key != _lineupKey)
            {
                _lineupKey = key;
                _lineupOwed = true;
            }
            if (_lineupOwed && _reads.WindowShown) ReadAgain();
        });
    }

    /// <summary>What the rows drawn show is read again when the first program among them ends.</summary>
    private void ArmRefresh()
    {
        if (!_window.Arrived || _window.IsFetching)
        {
            _refresh.Disarm();
            return;
        }
        if (_q.Length > 0)
        {
            _refresh.Arm(_window.AnsweredAt + _reads.Clock.Offset + (_window.SearchPartial ? PartialAgain : SearchAgain),
                _window.SearchPartial ? PartialAgain : null);
            return;
        }
        var first = Math.Max(0, (int)Math.Floor(_top / RowHeight) - DrawnPast);
        var last = Math.Min(Rows.Count, (int)Math.Ceiling((_top + _height) / RowHeight) + DrawnPast);
        _refresh.Arm(OnNowSchedule.NextChange(Enumerable.Range(first, Math.Max(0, last - first)).Select(at => Rows[at])));
    }

    // --- moving along the rows

    /// <summary>What was asked of the rows of one list is not asked of another's.</summary>
    private void ForgetArrival() => (_focusOnArrival, _keepOnArrival, _pickFirstTurn) = (false, null, null);

    /// <summary>A row took the focus, by a press or a tab.</summary>
    public void RowFocused(string channelId)
    {
        if (RowsCurrent) _activeId = channelId;
    }

    private void MoveTo(int index)
    {
        if (!RowsCurrent || Rows.Count == 0) return;
        index = Math.Clamp(index, 0, Rows.Count - 1);
        _activeId = Rows[index].Channel.Id;
        var (from, to) = (index * RowHeight, (index + 1) * RowHeight);
        // Only as far as it takes to see it whole.
        if (from < _top) Stand(from, false);
        else if (to > _top + _height) Stand(to - _height, false);
        _view.FocusRow(index);
        ReadNear();
        ArmRefresh();
        Changed?.Invoke();
    }

    /// <summary>Sends the list somewhere its rows held do not reach. Focus follows when it was in the list.</summary>
    private void JumpTo(string listKey, ChannelListOpening opening, bool landLast = false)
    {
        _focusOnArrival = _view.RowsHaveFocus;
        _keepOnArrival = null;
        if (_focusOnArrival) _view.HoldFocus();
        _activeId = null;
        _jump = new(listKey, opening, landLast);
        Apply();
    }

    /// <summary>A key pressed on the rows. False leaves it to others.</summary>
    /// <param name="rightToLeft">The panel reads from right to left: its groups stand at the right.</param>
    public bool PressInRows(ChannelListKey key, bool rightToLeft = false)
    {
        if (!RowsCurrent) return false;
        var page = Math.Max(1, (int)Math.Floor((_height > 0 ? _height : 8 * RowHeight) / RowHeight) - 1);
        switch (key)
        {
            case ChannelListKey.Down: MoveTo(ActiveIndex + 1); return true;
            case ChannelListKey.Up: MoveTo(ActiveIndex - 1); return true;
            case ChannelListKey.PageDown: MoveTo(ActiveIndex + page); return true;
            case ChannelListKey.PageUp: MoveTo(ActiveIndex - page); return true;
            // The ends of the list shown, whichever it is, by their place in it: a channel's number says nothing of where a list ends.
            case ChannelListKey.Home:
                if (_window.HasPrevious) JumpTo(ListKey, new(++_turn) { Offset = 0 });
                else MoveTo(0);
                return true;
            case ChannelListKey.End:
                if (_window.HasNext) JumpTo(ListKey, new(++_turn) { Offset = Math.Max(0, Total - ChannelListWindow.PageSize) }, landLast: true);
                else MoveTo(Rows.Count - 1);
                return true;
            case ChannelListKey.Left or ChannelListKey.Right when Wide && key == (rightToLeft ? ChannelListKey.Right : ChannelListKey.Left):
                _view.FocusGroup(Group.Key);
                return true;
            default: return false;
        }
    }

    /// <summary>
    /// A character typed on the rows: a digit goes on with the number being typed, a letter starts a search with it and the
    /// digits before it ("3sat" is a name, not channel 3). False for what is neither.
    /// </summary>
    public bool TypeInRows(string text)
    {
        if (text.Length == 0 || text == " " || char.IsControl(text[0])) return false;
        if (text.Length == 1 && (char.IsAsciiDigit(text[0]) || text[0] is '.' or '-'))
        {
            var typed = TypedNumber + text;
            EnterNumber(typed.Length > LongestNumber ? typed[^LongestNumber..] : typed);
            Changed?.Invoke();
            return true;
        }
        Search = TvListFilter.CapSearch(Search + TypedNumber + text);
        EnterNumber("");
        ForgetArrival();
        _searchPause.Restart();
        Changed?.Invoke();
        _view.FocusSearch();
        return true;
    }

    /// <summary>Takes the last digit back. False when no number is being typed.</summary>
    public bool Backspace()
    {
        if (TypedNumber.Length == 0) return false;
        EnterNumber(TypedNumber[..^1]);
        Changed?.Invoke();
        return true;
    }

    /// <summary>A number typed; empty lets go of one half typed.</summary>
    private void EnterNumber(string typed)
    {
        TypedNumber = typed;
        if (typed.Length > 0) _numberEntry.Restart();
        else _numberEntry.Cancel();
        // "12." is a number half typed: the list waits for the rest.
        if (IsNumber(typed)) _numberPause.Restart();
        else _numberPause.Cancel();
    }

    /// <summary>The whole lineup, at the number typed or the next after it.</summary>
    private void GoToNumber()
    {
        Search = _q = "";
        _searchPause.Cancel();
        _groups.Pick(ChannelListGroups.AllKey);
        JumpTo(ChannelListGroups.AllKey, new(++_turn) { FromNumber = TypedNumber });
    }

    // --- the search

    /// <summary>The search box holds this now.</summary>
    public void SetSearch(string text)
    {
        text = TvListFilter.CapSearch(text);
        if (_disposed || text == Search) return;
        Search = text;
        EnterNumber("");
        ForgetArrival();
        _activeId = null;
        Picker = null;
        // A cleared search needs no pause: the list is the one that was there before it.
        if (Searching) _searchPause.Restart();
        else
        {
            _searchPause.Cancel();
            _q = "";
        }
        Apply();
    }

    /// <summary>The way out of a search that found nothing.</summary>
    public void ClearSearch()
    {
        SetSearch("");
        _view.FocusSearch();
    }

    /// <summary>Enter in the search box: the best match, once the search typed has answered.</summary>
    public bool EnterInSearch()
    {
        if (!Searching || Busy || Rows.Count == 0) return false;
        if (Offset == 0) Pick(Rows[0]);
        else
        {
            // The best match may have been dropped, or the viewer may have jumped to End.
            _pickFirstTurn = ++_turn;
            JumpTo(ListKey, new(_turn) { Offset = 0 });
        }
        return true;
    }

    /// <summary>Down in the search box: to the row the list was left on.</summary>
    public bool DownInSearch()
    {
        if (!RowsCurrent || Rows.Count == 0) return false;
        MoveTo(ActiveIndex);
        return true;
    }

    // --- the groups

    public void ChooseGroup(string key)
    {
        var fromPicker = Picker != null;
        Picker = null;
        _searchPause.Cancel();
        Search = _q = "";
        _groups.Pick(key);
        // How the viewer browses is kept, for where the list opens next time.
        _options.RememberByGroup?.Invoke(key.StartsWith(ChannelListGroups.SourcePrefix, StringComparison.Ordinal));
        // The list starts again on the playing channel, where the group holds it.
        _activeId = null;
        _jump = null;
        ForgetArrival();
        EnterNumber("");
        Apply();
        if (fromPicker) _view.FocusGroup(key);
    }

    /// <summary>A key pressed on the groups' entry <paramref name="at"/>. False leaves it to others.</summary>
    public bool PressInGroups(string? at, ChannelListKey key, bool rightToLeft = false)
    {
        // The entries the arrows move along: each group, then the way to the rest.
        var keys = Groups.Select(static group => group.Key).ToList();
        if (SourceGroupCount > 0) keys.Add(PickerKey);
        var index = keys.IndexOf(at ?? Group.Key);
        var (before, after) = rightToLeft ? (ChannelListKey.Right, ChannelListKey.Left) : (ChannelListKey.Left, ChannelListKey.Right);
        var (back, forward, toList) = Wide ? (ChannelListKey.Up, ChannelListKey.Down, after) : (before, after, ChannelListKey.Down);
        if (key == toList && Picker == null)
        {
            MoveTo(ActiveIndex);
            return true;
        }
        var next = key == forward ? index + 1 : key == back ? index - 1
            : key == ChannelListKey.Home ? 0 : key == ChannelListKey.End ? keys.Count - 1 : (int?)null;
        if (next is not { } to) return false;
        if (to < 0 || to >= keys.Count) return true;
        // The way to the rest is only moved to: a press opens it.
        if (keys[to] != PickerKey) ChooseGroup(keys[to]);
        _view.FocusGroup(keys[to]);
        return true;
    }

    public void TogglePicker()
    {
        Picker = Picker != null || SourceGroupCount == 0 ? null
            : new(_groups.Sources!, Group.Kind == ChannelGroupKind.Source ? Group.Name : null);
        Changed?.Invoke();
    }

    /// <summary>Escape, wherever in the list focus is: it leaves the picker, to the entry that opened it. False closes the list.</summary>
    public bool Escape()
    {
        if (Picker == null) return false;
        Picker = null;
        Changed?.Invoke();
        _view.FocusGroup(PickerKey);
        return true;
    }

    // --- picking

    /// <summary>The guide list for a picked row. Searches span the lineup, and number entry already chose All.</summary>
    public LiveBrowse PickBrowse
    {
        get
        {
            if (Searching || Group.Kind == ChannelGroupKind.All) return LiveBrowse.Everything;
            var filter = Group.Filter;
            return new() { CollectionId = filter.CollectionId, Favorites = filter.FavoritesOnly, Group = filter.Group };
        }
    }

    /// <summary>The channel, or the guide at the later program it was found by.</summary>
    public void Pick(TvOnNowItem row)
    {
        if (_disposed || !RowsCurrent || !_indexById.TryGetValue(row.Channel.Id, out var at) || !ReferenceEquals(Rows[at], row)) return;
        if (_options.CanShowInGuide && ChannelListRow.Later(row.Channel, _reads.Clock.Now) is { } later) GuideAsked?.Invoke(row.Channel.Id, later.StartAt);
        else Picked?.Invoke(row.Channel.Id);
    }

    /// <summary>The interface language changed: everything is said again.</summary>
    public void Refresh()
    {
        _groups.Refresh();
        Changed?.Invoke();
    }

    private static bool IsNumber(string text) => ChannelNumber().IsMatch(text);

    /// <summary>What the server takes as a channel number: 5, 5.1, 5-2.</summary>
    [GeneratedRegex(@"\A[0-9]+(?:[.-][0-9]+)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex ChannelNumber();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _reads.LineupChanged -= OnMoment;
        _reads.WindowShownChanged -= OnMoment;
        _refresh.Dispose();
        _searchPause.Dispose();
        _numberPause.Dispose();
        _numberEntry.Dispose();
        _window.Dispose();
        _groups.Dispose();
    }
}
