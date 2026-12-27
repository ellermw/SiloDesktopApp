using SiloPlayer.Core.Services.Tv;

namespace SiloPlayer.ViewModels;

/// <summary>What the page asks the Full Guide to show.</summary>
public sealed record FullGuideRequest
{
    /// <summary>The channels listed: a collection, the favorites, a group. Without the type and the search.</summary>
    public TvListFilter List { get; init; } = TvListFilter.Everything;
    /// <summary>What stands in the search box.</summary>
    public string Search { get; init; } = "";
    public string? Kind { get; init; }
    /// <summary>The channel the guide opens at: the one on the picture beside it, else the one watched last.</summary>
    public string? ChannelId { get; init; }
    /// <summary>Whether that channel is known. Until then nothing is read: the guide opens once, at its place.</summary>
    public bool Ready { get; init; }
    /// <summary>A program the page was asked to open at.</summary>
    public string? TargetChannelId { get; init; }
    public DateTimeOffset? TargetAt { get; init; }
    /// <summary>The zone the guide's times and days are in.</summary>
    public TimeZoneInfo Zone { get; init; } = TimeZoneInfo.Utc;
}

/// <summary>Where the view is, for the chips and for staying with the clock.</summary>
public enum GuideMode
{
    /// <summary>It follows now.</summary>
    Now,
    /// <summary>It is at a time the viewer jumped to.</summary>
    Jump,
    /// <summary>It is wherever the viewer scrolled.</summary>
    Free,
}

/// <summary>Where the grid is sent: now when <paramref name="ToMs"/> is null. Each has its own number.</summary>
public readonly record struct GuideGo(long? ToMs, int Number);

/// <summary>A channel to bring on screen. Each has its own number.</summary>
public readonly record struct GuideShowChannel(string ChannelId, int Number, int? Row = null);

/// <summary>A cell and the row it is in.</summary>
public sealed record GuidePlace(GuideRow Row, GuideCell Cell);

/// <summary>
/// The Full Guide's rules (WebUI <c>pages/tv/FullGuideView.tsx</c>): which list is shown and where it opens, what is selected
/// and told of in the details, and how the view stays with the clock. The grid draws <see cref="State"/> and says where the
/// viewer is.
/// <para>Two lists are read: the page's own, which follows the view through a search too, so the viewer is back at the same
/// channels when it ends; and the one a search or a type of program makes of it.</para>
/// <para>Used from the view's thread; <c>post</c> queues news to it and never runs it in place. <see cref="Changed"/> is raised
/// there, also from inside the calls. After another profile, make another one.</para>
/// </summary>
public sealed class FullGuideViewModel : IDisposable
{
    /// <summary>A search is sent once typing pauses this long.</summary>
    public static readonly TimeSpan SearchSettle = TimeSpan.FromMilliseconds(250);
    /// <summary>How long a program named by an address, a search or a jump may take to be read.</summary>
    public static readonly TimeSpan PickWait = TimeSpan.FromSeconds(10);
    // A scroll this small does not stop the guide following now, and one that ends this close to where Now would put it takes it
    // up again.
    private const long FollowToleranceMs = 15 * 60_000;
    // The grid arrives at a jump's instant to within a pixel or two.
    private const long ArrivedMs = 60_000;

    /// <summary>
    /// What the viewer picked: that program or block, not a place in the grid. It is kept as it was last seen, so the details
    /// go on showing it while the time that holds it is not held, and nothing else is picked in its stead.
    /// </summary>
    private sealed record Pick(string CellKey, long AtMs, bool OnAir, GuidePlace Place);

    /// <summary>A program to pick once its time is read. One made by a jump belongs to the list it was made in.</summary>
    private sealed record Waiting(string ChannelId, long AtMs, string? ListKey);

    private readonly TvReadCoordinator _reads;
    private readonly Action<Action> _post;
    private readonly GuideSheetEngine _listed, _found;
    private readonly ITimer _typing, _waitingTimer;
    private TvRead<TvRowPlace>.TvWatch? _opening;
    private bool _openingKnown, _active, _disposed;
    private int _busy;
    private bool _dirty;
    private string _search = "", _typed = "";
    private long _spanMs;
    private GuideSpan? _view;
    private bool _nowInView = true;
    private long? _followFromMs;
    private long _jumpMs;
    private Pick? _picked;
    private Waiting? _waiting;
    private GuidePlace? _lastDefault;
    private string? _defaultList;
    private (string ChannelId, DateTimeOffset At, string List)? _destination;
    private bool _targetPending;
    private (GuideSheet Sheet, long Minute, IReadOnlyList<GuideMatch> Matches)? _matches;
    private (long Minute, TimeZoneInfo Zone, IReadOnlyList<GuideJump> Jumps)? _jumps;

    public FullGuideViewModel(TvReadCoordinator reads, Action<Action> post)
    {
        _reads = reads;
        _post = post;
        Now = reads.Clock.Now;
        Frame = GuideFrame.At(Now);
        _listed = new(reads, Frame, post);
        _found = new(reads, Frame, post);
        _listed.Changed += OnSheet;
        _found.Changed += OnSheet;
        Details = new(reads, post);
        Details.Changed += Raise;
        _typing = reads.Time.CreateTimer(_ => _post(Search), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _waitingTimer = reads.Time.CreateTimer(_ => _post(GiveUpWaiting), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public event Action? Changed;
    /// <summary>The viewer went to another time: the address no longer says where the guide is.</summary>
    public event Action? TargetLeft;

    /// <summary>The time the lanes are laid out over, as long as this lives.</summary>
    public GuideFrame Frame { get; }
    /// <summary>The server's time at the last tick.</summary>
    public DateTimeOffset Now { get; private set; }
    public FullGuideRequest Request { get; private set; } = new();
    /// <summary>How long before now the grid opens.</summary>
    public long NowLeadMs { get; set; } = GuideScale.Of(true, false).NowLeadMs;

    /// <summary>A search or a type of program narrows the list: the server is asked, and its channels come and go with what is on.</summary>
    public bool IsNarrowed => _search.Length > 0 || Request.Kind != null;
    public bool IsSearching => _search.Length > 0;
    private GuideSheetEngine Engine => IsNarrowed ? _found : _listed;
    // Cancelling a destination can leave the old list in _listed until the ordinary opening lookup settles.
    // A narrowed list is initialized independently of that lookup.
    public GuideSheetState State => !_targetPending && (_openingKnown || IsNarrowed) ? Engine.Current
        : _opening?.Read.State is { IsFetching: false, Error: { } error } ? new() { Error = error }
        : new() { IsPending = true, IsFetching = true };
    /// <summary>The row the list shown is at: where the viewer was in it.</summary>
    public int FirstRow => Engine.FirstRow;
    /// <summary>The row of the channel the guide opens at; null when it has none, or that is not known yet.</summary>
    public int? OpeningRow { get; private set; }
    public string? OpeningChannelId => Request.TargetChannelId ?? Request.ChannelId;

    public GuideGo Go { get; private set; }
    public GuideShowChannel? Reveal { get; private set; }
    public GuideMode Mode { get; private set; }
    /// <summary>The time of the jump the view is at.</summary>
    public long? JumpedTo => Mode == GuideMode.Jump ? _jumpMs : null;
    public GuidePlace? Selected { get; private set; }
    /// <summary>The details of what is selected. Those before stay while the program that is to be picked is read.</summary>
    public GuideDetailsViewModel Details { get; }
    public IReadOnlyList<GuideMatch> Matches { get; private set; } = [];
    /// <summary>The schedule starts, or ends, on screen: there is nothing to move to that way.</summary>
    public bool AtEarliest => _view is { } view && GuideFrame.StepStart(view.FromMs) <= Frame.MinMs;
    public bool AtLatest => _view is { } view && GuideFrame.StepStart(view.ToMs) >= Frame.MaxMs;

    /// <summary>This guide was opened so long ago that its lanes should start at another time: another one is to be made.</summary>
    public bool IsOutdated => GuideFrame.At(_reads.Clock.Now).MinMs - Frame.MinMs >= GuideFrame.StretchMs;

    /// <summary>The next hour, two hours after it, and tomorrow.</summary>
    public IReadOnlyList<GuideJump> Jumps
    {
        get
        {
            var minute = Now.ToUnixTimeSeconds() / 60;
            if (_jumps is not { } held || held.Minute != minute || !held.Zone.Equals(Request.Zone)) _jumps = held = (minute, Request.Zone, GuideJumps.From(Now, Request.Zone));
            return held.Jumps;
        }
    }

    /// <summary>
    /// The day the view is on: today while now is on screen (the grid opens a little before now, which just after midnight is
    /// still yesterday), after a jump the day of its time, else the day most of what is on screen is on.
    /// </summary>
    public DateTimeOffset Day
    {
        get
        {
            var now = Now.ToUnixTimeMilliseconds();
            if (Mode == GuideMode.Jump) return DateTimeOffset.FromUnixTimeMilliseconds(_jumpMs);
            if (_view is not { } view || view.ToMs <= view.FromMs) return Now;
            var shown = new GuideSpan(GuideFrame.StepStart(view.FromMs), GuideFrame.StepStart(view.ToMs) + GuideFrame.StepMs);
            return shown.Contains(now) ? Now : DateTimeOffset.FromUnixTimeMilliseconds((view.FromMs + view.ToMs) / 2);
        }
    }

    private string FoundKey => FoundFilter.Key;
    private TvListFilter FoundFilter => Request.List with { Kind = Request.Kind, Search = _search.Length > 0 ? _search : null };

    // ---- what the page says ---------------------------------------------------------------------------------------

    public void Show(FullGuideRequest request)
    {
        if (_disposed) return;
        using var _ = Quietly();
        var first = _typed.Length == 0 && _search.Length == 0 && Request == new FullGuideRequest();
        Request = request;
        var typed = request.Search.Trim();
        if (typed != _typed)
        {
            _typed = typed;
            // A search that is emptied is gone at once, and one the page opens with is there at once.
            if (typed.Length == 0 || first)
            {
                Rest(_typing);
                _search = typed;
            }
            else _typing.Change(SearchSettle, Timeout.InfiniteTimeSpan);
        }
        Read();
        _dirty = true;
    }

    /// <summary>How much time the grid's lanes show. Nothing is read before it is known.</summary>
    public void SetSpan(long ms)
    {
        if (_disposed || ms <= 0 || _spanMs == ms) return;
        _spanMs = ms;
        using var _ = Quietly();
        Read();
    }

    public void Activate()
    {
        if (_active || _disposed) return;
        _active = true;
        _reads.WindowShownChanged += OnWindowShown;
        using var _ = Quietly();
        Now = _reads.Clock.Now;
        _listed.Resume();
        _found.Resume();
        Read();
        _dirty = true;
    }

    /// <summary>Nobody sees the guide: nothing is read. What it shows stays for the way back.</summary>
    public void Deactivate()
    {
        if (!_active) return;
        _active = false;
        _reads.WindowShownChanged -= OnWindowShown;
        _listed.Rest();
        _found.Rest();
        Details.IsShown = false;
        _opening?.Leave();
        _opening = null;
    }

    /// <summary>The clock moved on.</summary>
    public void Tick()
    {
        if (_disposed) return;
        using var _ = Quietly();
        Now = _reads.Clock.Now;
        // Left open while it follows now, the guide stays with the clock: when now runs off the right edge (hours later, or after
        // a sleep), it goes back to it. A viewer who scrolled away is not moved, also while now is still on screen.
        if (Mode == GuideMode.Now && _view is { } view && _nowInView && Now.ToUnixTimeMilliseconds() >= view.ToMs)
        {
            _nowInView = false;
            _followFromMs = null;
            Go = new(null, Go.Number + 1);
        }
        _dirty = true;
    }

    public void Retry()
    {
        if (_targetPending && _opening != null)
        {
            _ = _opening.Read.RefreshAsync();
            OnSheet();
        }
        else Engine.Retry();
    }

    /// <summary>Details of another cell than the selected one, for the card at the mouse.</summary>
    public GuideDetailsViewModel NewDetails() => new(_reads, _post);

    // ---- what is read ---------------------------------------------------------------------------------------------

    private void Search()
    {
        if (_disposed || _search == _typed) return;
        using var _ = Quietly();
        _search = _typed;
        Read();
        _dirty = true;
    }

    private void Read()
    {
        if (!_active || _disposed || _spanMs <= 0) return;
        // Typing and clearing a search change the rows, not the navigation request.
        (string, DateTimeOffset, string)? target = Request is { TargetChannelId: { } id, TargetAt: { } at }
            ? (id, at, (Request.List with { Kind = Request.Kind }).Key) : null;
        if (target != _destination)
        {
            _destination = target;
            _targetPending = target != null;
            _opening?.Leave();
            _opening = null;
            if (_targetPending) _openingKnown = false;
            OpeningRow = null;
            Wait(null);
        }
        // Resolve a program address in its own search, even if those words were still being debounced.
        // Once consumed, ordinary edits must not send the viewer back to the program.
        if (_targetPending && _search != _typed)
        {
            Rest(_typing);
            _search = _typed;
        }
        if (!_openingKnown)
        {
            FindOpening();
            // Resolving the position can uncover a retained sheet without either engine changing.
            if (_openingKnown) _dirty = true;
        }
        if (_targetPending && !_openingKnown) return;
        if (_openingKnown) _listed.Show(Request.List, _spanMs, IsNarrowed && _targetPending ? null : OpeningRow);
        if (IsNarrowed) _found.Show(FoundFilter, _spanMs, _targetPending ? OpeningRow : null);
        else _found.PutAway();
        if (_targetPending && _destination is { } destination)
        {
            _targetPending = false;
            if (OpeningRow is { } row) Engine.SeeRows(row, row);
            ShowProgram(destination.ChannelId, destination.At, onAir: false, row: OpeningRow);
        }
    }

    private void OnWindowShown()
    {
        if (_reads.WindowShown) OpeningChanged();
    }

    private void OpeningChanged() => _post(() =>
    {
        if (_disposed || _opening == null) return;
        using var _ = Quietly();
        Read();
    });

    /// <summary>Where the channel is that the guide opens at: it can be anywhere in a lineup of thousands.</summary>
    private void FindOpening()
    {
        if (Request.TargetChannelId == null && !Request.Ready) return;
        if (OpeningChannelId is not { Length: > 0 } id)
        {
            _openingKnown = true;
            return;
        }
        var filter = _targetPending ? FoundFilter : Request.List;
        var place = _reads.PlaceOf(filter, id);
        if (_opening != null && _opening.Read != place)
        {
            _opening.Leave();
            _opening = null;
        }
        _opening ??= place.Watch(OpeningChanged);
        var state = place.State;
        var answer = _targetPending ? place.FreshData : state.Data;
        if (_targetPending && answer == null)
        {
            // An expired answer or one invalidated in flight while the window went away needs a fresh read.
            // A failure still waits for Retry.
            if (_reads.WindowShown && state is { IsFetching: false, Error: null, Data: not null }) _ = place.RefreshIfNeededAsync();
            _dirty = true;
            return;
        }
        if (answer == null && state.Error == null) return;
        (_openingKnown, OpeningRow) = (true, answer?.Row);
        _opening.Leave();
        _opening = null;
    }

    // ---- where the viewer is --------------------------------------------------------------------------------------

    // A dock only follows the opening tune until the viewer takes over. Layout, clock ticks and
    // programmatic positioning also report their viewport, so count input rather than those reports.
    internal bool HasNavigated { get; private set; }
    internal void NoteNavigation() => HasNavigated = true;

    /// <summary>The time the lanes show, as the grid moves.</summary>
    public void See(GuideSpan view)
    {
        if (_disposed || _view == view) return;
        using var _ = Quietly();
        var before = (Mode, AtEarliest, AtLatest, Steps(_view));
        _view = view;
        var now = Now.ToUnixTimeMilliseconds();
        _nowInView = view.Contains(now);
        _listed.See(view);
        _found.See(view);
        // The first word from the grid after it was sent to now is where following began.
        if (Mode == GuideMode.Now && _followFromMs == null) _followFromMs = view.FromMs;
        else if (!(Mode == GuideMode.Now && Math.Abs(view.FromMs - _followFromMs!.Value) <= FollowToleranceMs || Mode == GuideMode.Jump && Go.ToMs is { } start && Math.Abs(view.FromMs - start) <= ArrivedMs))
        {
            // Scrolled by hand. Back where Now would put the grid, it follows the clock again.
            if (Math.Abs(view.FromMs - (now - NowLeadMs)) <= FollowToleranceMs) (Mode, _followFromMs) = (GuideMode.Now, view.FromMs);
            else Mode = GuideMode.Free;
        }
        if (before != (Mode, AtEarliest, AtLatest, Steps(_view))) _dirty = true;

        static (long, long) Steps(GuideSpan? span) => span is { } at ? (GuideFrame.StepStart(at.FromMs), GuideFrame.StepStart(at.ToMs)) : default;
    }

    /// <summary>The rows on screen, by their places in <see cref="State"/>'s sheet.</summary>
    public void SeeRows(int first, int last)
    {
        if (_disposed) return;
        using var _ = Quietly();
        Engine.SeeRows(first, last);
    }

    /// <summary>The viewer drags the guide: nothing is read until it is let go, or rests.</summary>
    public void SetDragging(bool dragging)
    {
        if (dragging) NoteNavigation();
        using var _ = Quietly();
        _listed.SetDragging(dragging);
        _found.SetDragging(dragging);
    }

    /// <summary>
    /// Goes to a time, or to now. It also moves the selection, unlike scrolling past a program to compare it with others: the
    /// same channel, at that time.
    /// </summary>
    public void JumpTo(long? ms) => JumpTo(ms, null);

    public void JumpTo(GuideJump jump) => JumpTo(jump.StartMs, jump.AtMs);

    private void JumpTo(long? ms, long? destination)
    {
        if (_disposed) return;
        NoteNavigation();
        if (Request.TargetChannelId != null) TargetLeft?.Invoke();
        using var _ = Quietly();
        var at = GoTo(ms);
        if (destination is { } instant) at = _jumpMs = instant;
        var row = RowOf(Selected?.Row.Channel.Id)?.Row ?? State.Sheet?.Rows.FirstOrDefault();
        Wait(row == null ? null : new(row.Channel.Id, at, FoundKey));
        if (row != null) Reveal = new(row.Channel.Id, (Reveal?.Number ?? 0) + 1);
        _dirty = true;
    }

    /// <summary>Earlier or Later: by three hours from where the view is.</summary>
    public void Shift(int direction) => JumpTo((_view?.FromMs ?? Now.ToUnixTimeMilliseconds()) + direction * GuideFrame.ShiftMs);

    /// <summary>
    /// Shows a program of a channel: the grid goes to its time (to now for one on air) unless that is on screen, its row is
    /// brought in view, and it is picked once its time is read.
    /// </summary>
    public void ShowProgram(string channelId, DateTimeOffset startAt, bool onAir, int? row = null)
    {
        using var _ = Quietly();
        var at = onAir ? Now.ToUnixTimeMilliseconds() : startAt.ToUnixTimeMilliseconds();
        if (_view?.Contains(at) != true) GoTo(onAir ? null : at);
        Reveal = new(channelId, (Reveal?.Number ?? 0) + 1, row);
        Wait(new(channelId, at, null));
        _dirty = true;
    }

    public void Show(GuideMatch match)
    {
        NoteNavigation();
        ShowProgram(match.Channel.Id, match.StartAt, match.StartAt <= Now);
    }

    /// <summary>Sends the grid to a time, and what is read with it: with no grid drawn yet, nothing else would say so.</summary>
    /// <returns>The time to pick a program at.</returns>
    private long GoTo(long? ms)
    {
        var now = Now.ToUnixTimeMilliseconds();
        var from = ms is { } at ? Math.Min(Math.Max(at, Frame.MinMs), Frame.MaxMs - _spanMs) : now - NowLeadMs;
        Mode = ms == null ? GuideMode.Now : GuideMode.Jump;
        _followFromMs = null;
        _jumpMs = from;
        _view = new(from, from + _spanMs);
        _nowInView = _view.Value.Contains(now);
        _listed.See(_view.Value);
        _found.See(_view.Value);
        Go = new(ms == null ? null : from, Go.Number + 1);
        return ms == null ? now : from;
    }

    // ---- what is selected ----------------------------------------------------------------------------------------

    /// <summary>The viewer chose a cell. It replaces a program that was still waited for.</summary>
    public void Select(GuideRow row, GuideCell cell)
    {
        if (_disposed) return;
        NoteNavigation();
        using var _ = Quietly();
        Wait(null);
        PickCell(new(row, cell));
        _dirty = true;
    }

    private void PickCell(GuidePlace place)
        => _picked = new(place.Cell.Key, place.Cell.StartMs, place.Cell.Contains(Now.ToUnixTimeMilliseconds()), place);

    private void Wait(Waiting? waiting)
    {
        _waiting = waiting;
        if (waiting == null) Rest(_waitingTimer);
        else _waitingTimer.Change(PickWait, Timeout.InfiniteTimeSpan);
    }

    // Its channel may be gone, or its time outside the schedule: the details then show the guide's own choice.
    private void GiveUpWaiting()
    {
        if (_disposed || _waiting == null) return;
        using var _ = Quietly();
        _waiting = null;
        _dirty = true;
    }

    private (GuideRow Row, GuideSpan Held)? RowOf(string? channelId)
        => channelId != null && State.Sheet is { } sheet && sheet.IndexOf(channelId) is { } at ? (sheet.RowAt(at)!, sheet.BlockAt(at)!.Held) : null;

    private void Settle()
    {
        var sheet = State.Sheet;
        if (_defaultList != State.ListKey || _lastDefault is { } last && sheet is { IsWhole: true } && sheet.IndexOf(last.Row.Channel.Id) == null)
        {
            _defaultList = State.ListKey;
            _lastDefault = null;
        }
        var now = Now.ToUnixTimeMilliseconds();
        // A jump never keeps another list's details waiting.
        if (_waiting is { ListKey: { } key } && key != FoundKey) Wait(null);
        if (_waiting is { } waiting && RowOf(waiting.ChannelId) is { } there && there.Held.Contains(waiting.AtMs))
        {
            Wait(null);
            if (there.Row.CellAt(waiting.AtMs) is { } cell) PickCell(new(there.Row, cell));
        }
        Selected = sheet is not { Total: > 0 } || sheet.Rows.FirstOrDefault() is not { } first ? null : Select(sheet, first, now);
        // The pick is kept as it is now drawn, so it is right when its time is dropped.
        if (_picked is { } picked && Selected is { } selected && selected.Cell.Key == picked.CellKey && selected.Row.Channel.Id == picked.Place.Row.Channel.Id) _picked = picked with { Place = selected };
        if (_waiting == null || Selected == null) Details.Show(Selected?.Row, Selected?.Cell);
        else Details.Tick();

        var minute = now / 60_000;
        if (sheet == null || !IsSearching)
        {
            Matches = [];
            _matches = null;
        }
        else if (_matches is not { } held || !ReferenceEquals(held.Sheet, sheet) || held.Minute != minute)
        {
            Matches = GuideMatch.Of(sheet.Rows, Now);
            _matches = (sheet, minute, Matches);
        }
    }

    /// <summary>The viewer's pick, else what is on now on the channel the guide opens at, else on the first one.</summary>
    private GuidePlace? Select(GuideSheet sheet, GuideRow first, long now)
    {
        GuidePlace? current = null;
        if ((RowOf(OpeningChannelId) ?? RowOf(first.Channel.Id)) is { } opening && opening.Held.Contains(now) && opening.Row.CellAt(now) is { } onNow)
            // Kept as last seen for when the time that holds now is not held: the viewer is days away.
            _lastDefault = current = _lastDefault is { } last && ReferenceEquals(last.Cell, onNow) && ReferenceEquals(last.Row, opening.Row) ? last : new GuidePlace(opening.Row, onNow);
        if (_picked is not { } picked) return current ?? _lastDefault;

        var found = RowOf(picked.Place.Row.Channel.Id);
        if (found is { } own)
            foreach (var cell in own.Row.Cells)
                if (cell.Key == picked.CellKey) return ReferenceEquals(picked.Place.Cell, cell) && ReferenceEquals(picked.Place.Row, own.Row) ? picked.Place : new(own.Row, cell);
        // A whole list proves that a filter left the channel out. A channel of it stands in, at the same time; the pick is kept for
        // when the filter goes.
        if (found == null && sheet.IsWhole) return first.CellAt(picked.OnAir ? now : picked.AtMs) is { } same ? new(first, same) : current;
        // Its row, or its time, is not held: it may still be there.
        if (found is not { } row || picked.Place.Cell.EndMs <= row.Held.FromMs || picked.Place.Cell.StartMs >= row.Held.ToMs) return picked.Place;
        // Its time is held and it is gone: the schedule changed under the pick, or the setting that folds short programs into
        // blocks did. What the channel shows at the same time takes its place.
        return row.Row.CellAt(Math.Clamp(picked.OnAir ? now : picked.AtMs, row.Held.FromMs, row.Held.ToMs - 1)) is { } instead ? new(row.Row, instead) : current ?? _lastDefault;
    }

    // ---- news ----------------------------------------------------------------------------------------------------

    private void OnSheet()
    {
        if (_disposed) return;
        using var _ = Quietly();
        _dirty = true;
    }

    private void Raise() { if (!_disposed) Changed?.Invoke(); }

    /// <summary>One <see cref="Changed"/> for all that a call brings, after it: a sheet can come from inside it.</summary>
    private Batch Quietly()
    {
        _busy++;
        return new(this);
    }

    private readonly struct Batch(FullGuideViewModel owner) : IDisposable
    {
        public void Dispose()
        {
            if (--owner._busy > 0 || !owner._dirty || owner._disposed) return;
            owner._dirty = false;
            owner.Settle();
            owner.Raise();
        }
    }

    private static void Rest(ITimer timer) => timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

    /// <summary>The guide is left. What is on screen is read to its end, for the way back.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        Deactivate();
        _disposed = true;
        _listed.Changed -= OnSheet;
        _found.Changed -= OnSheet;
        _listed.Leave();
        _found.Leave();
        Details.Dispose();
        _typing.Dispose();
        _waitingTimer.Dispose();
    }
}
