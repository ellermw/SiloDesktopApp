using SiloPlayer.Core.Api;

namespace SiloPlayer.Core.Services.Tv;

/// <summary>Rows whose read failed over a stretch of time, for the grid to say so where they are. <paramref name="EndRow"/> is the row after the last.</summary>
public readonly record struct GuideFailedPart(int FromRow, int EndRow, GuideSpan Span);

/// <summary>
/// The lineup changed and the channel the viewer looked at has another row: the grid moves by <paramref name="Shift"/> rows
/// (down the list when positive) as it draws the sheet that came with this, so the viewer stays on the channel. From then on
/// rows are told by their new places; <paramref name="FirstRow"/> is where the first one on screen is now.
/// </summary>
public readonly record struct GuideMove(int Number, int Shift, int FirstRow);

/// <summary>One moment of the guide.</summary>
public sealed record GuideSheetState
{
    public static readonly GuideSheetState Nothing = new();

    /// <summary>The list shown (<see cref="TvListFilter.Key"/>); null while none is.</summary>
    public string? ListKey { get; init; }
    /// <summary>What the grid draws; null until the list's length is known.</summary>
    public GuideSheet? Sheet { get; init; }
    /// <summary>Nothing to show yet.</summary>
    public bool IsPending { get; init; }
    public bool IsFetching { get; init; }
    /// <summary>What the first read failed with, when there is nothing to show at all: the failure is the page's.</summary>
    public Exception? Error { get; init; }
    /// <summary>Parts on screen whose read failed. The rest stays.</summary>
    public IReadOnlyList<GuideFailedPart> Failed { get; init; } = [];
    /// <summary>The server has not looked through every program title yet.</summary>
    public bool SearchPartial { get; init; }
    /// <summary>A read answered that TV channels are off.</summary>
    public bool Disabled { get; init; }
    /// <summary>The last move of the viewer's channel in this list. Each has its own number.</summary>
    public GuideMove? Moved { get; init; }
}

/// <summary>
/// The Full Guide's schedule, read in blocks (WebUI <c>hooks/useGuideSheet.ts</c>): a page of rows over one stretch of time,
/// each its own kept read. What is on screen is read first, one or two blocks at any lineup size; the blocks beside it and the
/// stretches before and after it are read ahead while nothing moves. Nothing reads the whole lineup: the grid is laid out from
/// the list's length, and a row is a placeholder until its block is read.
/// <list type="bullet">
/// <item>A view that moves fast is read where it stops, and a block that left the screen before its read is not read, or is
/// cut short. A block that is held is drawn at once, while the view moves too.</item>
/// <item>Each block is read once. It is read again when the schedule or the lineup changes (those on screen at once, the
/// others when next shown); by the clock only in a list that follows what is on, and while no event can say what changed.</item>
/// <item>A lineup change leaves the rows before drawn, whole, until those of the new one are in, and keeps the viewer on the
/// channel at the top of the screen (<see cref="GuideSheetState.Moved"/>). Two lineups never stand side by side.</item>
/// <item>Every filter and search is its own list with its own blocks. One that was shown before is drawn at once.</item>
/// </list>
/// Used from one thread, the view's: <c>post</c> queues news to it (it never runs it in place). <see cref="Changed"/> is raised
/// there, also from inside <see cref="Show"/>, <see cref="See"/> and <see cref="SeeRows"/> when what is held is drawn at once.
/// Requests, answers and the making of rows are on other threads. After another account, profile or server it does nothing:
/// make another one.
/// </summary>
public sealed class GuideSheetEngine : IDisposable
{
    /// <summary>How long a view stays put before what it shows is read.</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(120);
    /// <summary>A view that comes after this long without moving is read at once: a click, a jump, the first look.</summary>
    public static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(250);
    // One that has kept moving this long stays put longer when its steps come slowly (a held key), and less when they come
    // every frame or two (a wheel, a fling).
    private static readonly TimeSpan Held = TimeSpan.FromMilliseconds(300);
    public static readonly TimeSpan HeldSettle = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan RapidStep = TimeSpan.FromMilliseconds(80);
    private static readonly TimeSpan RapidSettle = TimeSpan.FromMilliseconds(60);
    /// <summary>How long everything on screen is in and nothing moves before reading ahead.</summary>
    public static readonly TimeSpan AheadIdle = TimeSpan.FromMilliseconds(300);
    // Blocks read ahead in the direction the view moves; one the other way.
    private const int AheadBlocks = 2;
    // Blocks drawn above and below those on screen, of those held: a fast scroll finds them drawn.
    private const int DrawnBlocks = 4;
    // The rows a view is taken to show before the grid says.
    private const int FirstRows = 20;
    // A list that follows what is on is asked again so often; an index still being built can finish well before that.
    private static readonly TimeSpan FollowEvery = TimeSpan.FromSeconds(60), PartialEvery = TimeSpan.FromSeconds(5);
    // What is on now is read again when the window comes back and the answer is this old...
    private static readonly TimeSpan NowStale = TimeSpan.FromMinutes(1);
    // ...and this often while the events socket is down.
    private static readonly TimeSpan NowFallback = TimeSpan.FromMinutes(5);

    /// <summary>Where the view is, in the terms things are read by.</summary>
    /// <param name="Near">The stretches the view comes close to.</param>
    /// <param name="Kept">The stretches drawn around it.</param>
    /// <param name="Down">-1 when the view last moved up the list, 1 down, 0 not yet.</param>
    /// <param name="Later">-1 when it last moved back in time, 1 forward, 0 not yet.</param>
    private sealed record Reach(GuideRange Stretches, GuideRange Blocks, GuideRange Near, GuideRange Kept, int Down, int Later, long FromMs)
    {
        public bool ShowsAs(Reach other) => Stretches == other.Stretches && Blocks == other.Blocks && Near == other.Near && Kept == other.Kept && Later == other.Later;
    }

    private readonly record struct Part(int Block, int Stretch);

    private readonly TvReadCoordinator _reads;
    private readonly Action<Action> _post;
    private readonly Delay _settle, _idle, _clock;
    private readonly Dictionary<Part, TvRead<GuideBlock>.TvWatch> _visible = [];
    private readonly Dictionary<Part, TvRead<GuideBlock>.TvWatch> _ahead = [];
    private readonly HashSet<Part> _reordered = [];
    private Dictionary<int, (GuideBlock[] Parts, SheetBlock Block)> _joined = [];

    private TvListFilter? _filter;
    private string _listKey = "";
    private string _lineupKey = TvLineupRevision.FirstKey;
    private GuideSpan? _view;
    private GuideRange _rows;
    // Where reads are made: the view as it last settled.
    private Reach? _reach;
    // Where the view is while it moves, when something held can be drawn there.
    private Reach? _seen, _shown;

    private List<HeldGuideBlock> _held = [];
    // The newest block of the lineup drawn: it says the list's length and a search's order.
    private GuideBlock? _latest;
    // The order of a search's matches that is drawn: the newest one on screen.
    private string? _order;
    private GuideSheet? _sheet;
    private bool _reordering;

    // The lineup changed: the sheet stays as it is until the new one's rows are in.
    private bool _holding, _letGo;
    private (string ChannelId, int Row)? _relocating;
    private TvRead<TvRowPlace>.TvWatch? _place;
    private int? _placedTotal;
    // How far the viewer's channel moved, while the sheet drawn is still the one before: rows on screen are told by its places.
    private int _shift;
    private int _moves;
    private GuideMove? _moved;

    private (Reach Reach, int? Total, string LineupKey)? _aheadOf;
    private bool _dragging;
    private DateTimeOffset _lastMove, _movingSince;
    private TimeSpan _step;
    private int _posted;
    private bool _resting;
    private bool _disposed;
    private volatile bool _viewerGone;

    /// <param name="frame">The time the lanes are laid out over: one for the page, so a search stands at the time the list is at.</param>
    public GuideSheetEngine(TvReadCoordinator reads, GuideFrame frame, Action<Action> post)
    {
        _reads = reads;
        Frame = frame;
        _post = post;
        _settle = new(reads.Time, post, ApplySettled);
        _idle = new(reads.Time, post, ReadAhead);
        _clock = new(reads.Time, post, ReadByTheClock);
        _reads.GuideBlocksChanged += Post;
        _reads.LineupChanged += Post;
        _reads.EventsLiveChanged += Post;
        _reads.WindowShownChanged += OnWindowShown;
        _reads.ViewerChanged += OnViewerGone;
    }

    public GuideFrame Frame { get; }
    public GuideSheetState Current { get; private set; } = GuideSheetState.Nothing;
    public event Action? Changed;

    /// <summary>The first row on screen, by its place in <see cref="Current"/>'s sheet: where the grid opens when it is drawn again.</summary>
    public int FirstRow => _rows.From;

    private bool Off => _disposed || _resting || _viewerGone || _filter == null;
    private DateTimeOffset Now => _reads.Time.GetUtcNow();
    private long ServerNowMs => _reads.Clock.Now.ToUnixTimeMilliseconds();

    // ---- what the view says --------------------------------------------------------------------------------------

    /// <summary>
    /// Shows a list. The first opens at <paramref name="openRow"/> (where the channel watched last is); another list opens at
    /// its start, at the time the view is at. The same list again changes nothing.
    /// </summary>
    /// <param name="spanMs">How much time the lanes show across. Nothing can be read before it is known.</param>
    public void Show(TvListFilter filter, long spanMs, int? openRow = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_viewerGone || _filter != null && filter.Key == _listKey) return;
        var opening = _filter == null;
        Clear();
        _resting = false;
        (_filter, _listKey, _lineupKey) = (filter, filter.Key, _reads.LineupKey);
        if (_view == null)
        {
            // A little before now, and what the screen shows from there.
            var from = Frame.AnchorMs + GuideFrame.StepMs;
            _view = new(from, Math.Max(from, ServerNowMs) + spanMs);
        }
        _rows = opening && openRow is { } row ? new(Math.Max(0, row - FirstRows / 2), row + FirstRows / 2) : new(0, FirstRows);
        _reach = ReachOf(null);
        Update();
    }

    /// <summary>Shows no list: nothing is read any more. The time the view is at is kept for the next.</summary>
    public void PutAway()
    {
        if (_filter == null) return;
        Clear();
        _filter = null;
        Publish();
    }

    /// <summary>The time the lanes show.</summary>
    public void See(GuideSpan view)
    {
        if (_view == view) return;
        _view = view;
        if (Off) return;
        Glimpse();
        Move();
    }

    /// <summary>The rows on screen, the first and the last, by their place in the sheet that is drawn.</summary>
    public void SeeRows(int from, int to)
    {
        if (Off) return;
        var rows = new GuideRange(Math.Max(0, from), Math.Max(Math.Max(0, from), to));
        if (_rows == rows) return;
        _rows = rows;
        Glimpse();
        Move();
    }

    /// <summary>The viewer drags the guide or a scroll bar: nothing is read until it is let go or rests.</summary>
    public void SetDragging(bool dragging)
    {
        if (_dragging == dragging) return;
        _dragging = dragging;
        if (!dragging && !Off && _settle.IsPending) ApplySettled();
    }

    /// <summary>Reads again every part on screen that failed.</summary>
    public void Retry()
    {
        if (Off) return;
        foreach (var watch in _visible.Values.Where(watch => watch.Read.State.Error != null).ToList()) _ = watch.Read.RefreshAsync();
    }

    /// <summary>The page is not shown: nothing is read until <see cref="Resume"/>, what is on its way ends in the cache, and the sheet stays.</summary>
    public void Rest()
    {
        if (_disposed || _resting) return;
        _resting = true;
        StopTimers();
        StopAhead();
        ReleaseVisible(finish: true);
    }

    /// <summary>The page is shown again, as it was left. What went stale meanwhile is read again.</summary>
    public void Resume()
    {
        if (_disposed || !_resting) return;
        _resting = false;
        if (Off) return;
        // The blocks may be gone by now: what was drawn stays until they are in again.
        _holding = _sheet != null;
        _reach = ReachOf(_reach);
        Update();
    }

    // ---- where the view is ---------------------------------------------------------------------------------------

    private GuideRange Shifted(GuideRange rows) => new(Math.Max(0, rows.From + _shift), Math.Max(0, rows.To + _shift));

    private Reach ReachOf(Reach? before)
    {
        var view = _view!.Value;
        var blocks = GuideBlockReader.OfRows(Shifted(_rows));
        return new(Frame.Shown(view), blocks, Frame.Needed(view), Frame.Kept(view),
            before == null ? 0 : Math.Sign(blocks.From - before.Blocks.From) is not 0 and var down ? down : before.Down,
            before == null ? 0 : Math.Sign(view.FromMs - before.FromMs) is not 0 and var later ? later : before.Later,
            view.FromMs);
    }

    /// <summary>The view moved: reads wait until it is still, unless it was still until now.</summary>
    private void Move()
    {
        var now = Now;
        var gap = now - _lastMove;
        var quiet = !_dragging && gap >= Quiet && !_settle.IsPending;
        if (gap >= Quiet) (_movingSince, _step) = (now, TimeSpan.Zero);
        else _step = _step == TimeSpan.Zero ? gap : _step * .6 + gap * .4;
        _lastMove = now;
        if (!_settle.IsPending && ReachOf(_reach).ShowsAs(_reach!)) return;
        if (quiet)
        {
            ApplySettled();
            return;
        }
        _settle.Start(_dragging ? HeldSettle : now - _movingSince <= Held ? Settle : _step >= RapidStep ? HeldSettle : RapidSettle);
    }

    private void ApplySettled()
    {
        _settle.Stop();
        _lastMove = Now;
        if (Off) return;
        var next = ReachOf(_reach);
        if (!next.ShowsAs(_reach!))
        {
            _reach = next;
            Update();
        }
        // The view came back to where it was: reading ahead, put off while it moved, is taken up again.
        else if (_aheadOf != null) _idle.Start(AheadIdle);
    }

    /// <summary>Draws what is held where the view is now, without waiting for it to settle.</summary>
    private void Glimpse()
    {
        var seen = ReachOf(_reach);
        if (_seen is { } last && last.Blocks == seen.Blocks && last.Stretches == seen.Stretches && last.Kept == seen.Kept) return;
        _seen = seen;
        var shown = IsHeldAt(seen) ? seen : null;
        if (shown == null && _shown == null) return;
        _shown = shown;
        Draw();
    }

    private bool IsHeldAt(Reach seen) => _held.Exists(held => seen.Blocks.Contains(held.Data.Number) && IsDrawn(held.Data));

    // ---- one pass ------------------------------------------------------------------------------------------------

    private void Post()
    {
        if (Interlocked.Exchange(ref _posted, 1) != 0) return;
        _post(() =>
        {
            Interlocked.Exchange(ref _posted, 0);
            if (!Off) Update();
        });
    }

    private void Update()
    {
        var total = (int?)null;
        // What is asked for can be there at once, and say that the lineup moved or that the list ends before these rows.
        for (var turn = 0; turn < 6; turn++)
        {
            // This question may be what shows that the profile changed: then there is nothing here to go on with.
            var lineup = _reads.LineupKey;
            if (_viewerGone) return;
            FollowLineup(lineup);
            Relocate();
            Scan();
            total = ReadTotal();
            if (!SyncVisible(PartsOnScreen(total))) break;
        }
        FollowOrder();
        LetGo();
        _seen = ReachOf(_reach);
        _shown = IsHeldAt(_seen) ? _seen : null;
        SyncAhead(total);
        ArmClock();
        Draw();
    }

    /// <summary>
    /// The lineup changed: its blocks are read under its own key. The channel the viewer looks at may be at another row now;
    /// until it is found (one small read, by its id) nothing else is read. While nobody can see the window this is owed.
    /// </summary>
    private void FollowLineup(string key)
    {
        if (key == _lineupKey || !_reads.WindowShown) return;
        _lineupKey = key;
        ReleaseVisible(finish: false);
        StopAhead();
        StopRelocating();
        _reordered.Clear();
        _placedTotal = null;
        if (_sheet is not { } sheet) return;
        _holding = true;
        for (var row = _rows.From; row <= _rows.To && row < sheet.Total; row++)
        {
            if (sheet.RowAt(row) is not { } found) continue;
            // The first of the list stays the first: whoever is at the top is shown the top.
            if (row == 0) break;
            _relocating = (found.Channel.Id, row);
            _place = _reads.PlaceOf(_filter!, found.Channel.Id, key).Watch(Post);
            return;
        }
        if (_shift == 0) return;
        _shift = 0;
        _reach = ReachOf(_reach);
    }

    private void Relocate()
    {
        if (_relocating is not { } from || _place!.Read.State is not { } state || state.Data == null && state.Error == null) return;
        StopRelocating();
        // The list's length under the new lineup: no block of it may be read yet.
        _placedTotal = state.Data?.Total;
        // A channel that is gone, or was not found for another reason, leaves the viewer at the row they were at.
        _shift = state.Data?.Row is { } row ? row - from.Row : 0;
        _reach = ReachOf(_reach);
    }

    private void StopRelocating()
    {
        _relocating = null;
        _place?.Dispose();
        _place = null;
    }

    /// <summary>What is held of the list, and which lineup and search order of it is drawn.</summary>
    private void Scan()
    {
        _held = _reads.HeldGuideBlocks(_listKey);
        // The present lineup when a block of it is in, else the one read last. Its newest answer speaks for the list.
        var current = _reads.LineupRevision;
        var newest = _held.Where(held => held.Data.LineupRevision == current).MaxBy(held => held.AnsweredAt) ?? _held.MaxBy(held => held.AnsweredAt);
        _latest = newest?.Data;
    }

    private bool IsDrawn(GuideBlock block) => _latest is { } latest && block.LineupRevision == latest.LineupRevision && block.SearchRevision == _order;

    /// <summary>
    /// The list's length under the present lineup, as a block of it said or the read that found the viewer's channel. What is
    /// drawn can be of the lineup before, whose length says nothing of this one: with neither, the rows on screen are read
    /// wherever they are.
    /// </summary>
    private int? ReadTotal() => _latest is { } latest && latest.LineupRevision == _reads.LineupRevision ? latest.Total : _placedTotal;

    private List<Part> PartsOnScreen(int? total)
    {
        var parts = new List<Part>();
        if (_relocating != null) return parts;
        var reach = _reach!;
        var last = total is { } rows ? Math.Min(reach.Blocks.To, GuideBlockReader.Last(rows)) : reach.Blocks.To;
        for (var block = Math.Min(reach.Blocks.From, last); block <= last; block++)
            for (var stretch = reach.Stretches.From; stretch <= reach.Stretches.To; stretch++) parts.Add(new(block, stretch));
        return parts;
    }

    /// <summary>Reads what is on screen, and stops what is not any more. True when anything new is watched.</summary>
    private bool SyncVisible(List<Part> parts)
    {
        foreach (var gone in _visible.Keys.Except(parts).ToList())
        {
            _visible.Remove(gone, out var watch);
            watch!.Dispose();
        }
        var added = false;
        foreach (var part in parts)
        {
            if (_visible.ContainsKey(part)) continue;
            var read = ReadOf(part);
            // One read ahead that comes on screen before its turn goes first now.
            read.Ahead = false;
            _visible.Add(part, read.Watch());
            added = true;
        }
        return added;
    }

    private TvRead<GuideBlock> ReadOf(Part part) => _reads.GuideBlockOf(_filter!, part.Block, Frame.SpanOf(part.Stretch), _lineupKey);

    /// <summary>
    /// A search's matches change as programs start and end, and its blocks are read again each on its own. The ones on screen
    /// of another order than the newest answer are read again at once, each once: an order that keeps changing waits for
    /// their own next reads. Until they are in the sheet stays as it was, whole.
    /// </summary>
    private void FollowOrder()
    {
        _reordering = false;
        var any = false;
        foreach (var (part, watch) in _visible)
        {
            if (_latest is not { SearchRevision: not null } latest || watch.Read.State is not { Data: { } data } state
                || data.LineupRevision != latest.LineupRevision || data.SearchRevision == latest.SearchRevision) continue;
            any = true;
            var asked = !_reordered.Add(part);
            if (!asked || state.IsFetching) _reordering = true;
            if (!asked) _ = watch.Read.RefreshAsync();
        }
        if (!any) _reordered.Clear();
        _order = (_visible.Values.Select(watch => watch.Read.State).Where(state => state.Data != null && state.Data.LineupRevision == _latest?.LineupRevision)
            .MaxBy(state => state.AnsweredAt)?.Data ?? _latest)?.SearchRevision;
    }

    /// <summary>Every row on screen has answered under the new lineup: it is drawn, at the viewer's channel.</summary>
    private void LetGo()
    {
        if (!_holding || _relocating != null || _visible.Count == 0) return;
        var states = _visible.Values.Select(watch => watch.Read.State).ToList();
        if (!states.Exists(state => state.Data != null)
            || states.Exists(state => state.Data is { } data ? data.LineupRevision != _latest?.LineupRevision : state.Error == null)) return;
        (_holding, _letGo) = (false, true);
        if (_shift == 0) return;
        _rows = Shifted(_rows);
        _moved = new(++_moves, _shift, _rows.From);
        _shift = 0;
    }

    // ---- reading ahead -------------------------------------------------------------------------------------------

    private List<Part> PartsAhead(int? total)
    {
        var parts = new List<Part>();
        // A list with no channel has nothing to read ahead.
        if (total is not > 0) return parts;
        var reach = _reach!;
        var last = GuideBlockReader.Last(total.Value);
        void Add(int block, int stretch)
        {
            var span = Frame.SpanOf(stretch);
            if (block >= 0 && block <= last && span.ToMs > span.FromMs) parts.Add(new(block, stretch));
        }
        var below = reach.Down >= 0 ? AheadBlocks : 1;
        var above = reach.Down <= 0 ? AheadBlocks : 1;
        for (var step = 1; step <= Math.Max(below, above); step++)
            for (var stretch = reach.Stretches.From; stretch <= reach.Stretches.To; stretch++)
            {
                if (step <= below) Add(reach.Blocks.To + step, stretch);
                if (step <= above) Add(reach.Blocks.From - step, stretch);
            }
        // The stretch after those on screen, and the one before when the view goes back in time or comes near its start.
        var back = reach.Later < 0 || reach.Near.From < reach.Stretches.From;
        for (var block = reach.Blocks.From; block <= Math.Min(reach.Blocks.To, last); block++)
        {
            Add(block, reach.Stretches.To + 1);
            if (back) Add(block, reach.Stretches.From - 1);
        }
        return parts;
    }

    private void SyncAhead(int? total)
    {
        // While the viewer's channel is being found the rows to read around are not known.
        var wanted = _relocating != null ? [] : PartsAhead(total);
        foreach (var part in _ahead.Keys.ToList())
        {
            var watch = _ahead[part];
            if (!wanted.Contains(part)) watch.Dispose();
            else if (watch.Read.State.IsFetching) continue;
            else watch.Leave();
            _ahead.Remove(part);
        }
        if (wanted.Count == 0 || !_visible.Values.All(watch => watch.Read.State is { Data: not null, Error: null, IsFetching: false }))
        {
            _aheadOf = null;
            _idle.Stop();
            return;
        }
        var of = (_reach!, total, _lineupKey);
        if (_aheadOf == of) return;
        _aheadOf = of;
        _idle.Start(AheadIdle);
    }

    private void ReadAhead()
    {
        // A window nobody sees reads nothing ahead, nor does a view that moves; either asks again.
        if (Off || _aheadOf is not { } of || !_reads.WindowShown || _settle.IsPending) return;
        foreach (var part in PartsAhead(of.Total))
        {
            if (_ahead.ContainsKey(part)) continue;
            var read = ReadOf(part);
            if (!read.NeedsRead) continue;
            // Another guide on the page may be waiting for it.
            if (!read.State.IsFetching) read.Ahead = true;
            var watch = read.Watch();
            if (read.State.IsFetching) _ahead.Add(part, watch);
            else watch.Leave();
        }
    }

    private void StopAhead()
    {
        foreach (var watch in _ahead.Values) watch.Dispose();
        _ahead.Clear();
        _aheadOf = null;
        _idle.Stop();
    }

    // ---- the clock -----------------------------------------------------------------------------------------------

    private void OnWindowShown() => _post(() =>
    {
        if (Off) return;
        Update();
        if (!_reads.WindowShown) return;
        if (_aheadOf != null) _idle.Start(AheadIdle);
        if (_filter!.FollowsPrograms) return;
        // No clock ran meanwhile. What the schedule owes is on its way already; this is for what is on now.
        foreach (var (part, watch) in _visible)
            if (IsAnswered(watch.Read.State) && Frame.SpanOf(part.Stretch).Contains(ServerNowMs) && Now - watch.Read.State.AnsweredAt >= NowStale)
                _ = watch.Read.RefreshAsync();
    });

    // After a failure the viewer asks, not the clock.
    private static bool IsAnswered(TvReadState<GuideBlock> state) => state is { Data: not null, Error: null, IsFetching: false, IsInvalidated: false };

    /// <summary>When a block on screen is to be read again though no event said so; null when it is not.</summary>
    private DateTimeOffset? DueAt(Part part, TvReadState<GuideBlock> state)
    {
        if (!IsAnswered(state)) return null;
        if (_filter!.FollowsPrograms) return state.AnsweredAt + (state.Data!.SearchPartial ? PartialEvery : FollowEvery);
        if (_reads.EventsLive) return null;
        var span = Frame.SpanOf(part.Stretch);
        if (span.ToMs <= ServerNowMs) return null;
        var due = state.AnsweredAt + NowFallback;
        var holdsNow = DateTimeOffset.FromUnixTimeMilliseconds(span.FromMs) - _reads.Clock.Offset;
        return due > holdsNow ? due : holdsNow;
    }

    private void ArmClock()
    {
        var due = _reads.WindowShown ? _visible.Min(each => DueAt(each.Key, each.Value.Read.State)) : null;
        if (due is not { } at)
        {
            _clock.Stop();
            return;
        }
        var wait = at - Now;
        _clock.Start(wait > TimeSpan.Zero ? wait : TimeSpan.Zero);
    }

    private void ReadByTheClock()
    {
        if (Off || !_reads.WindowShown) return;
        foreach (var (part, watch) in _visible)
            if (DueAt(part, watch.Read.State) <= Now) _ = watch.Read.RefreshAsync();
        ArmClock();
    }

    // ---- the sheet -----------------------------------------------------------------------------------------------

    private void Draw()
    {
        // Another lineup's rows are drawn only once those on screen are in: the news of it can come a moment before its key.
        if (_sheet is { } drawn && !_letGo && _latest?.LineupRevision != drawn.LineupRevision) _holding = true;
        _letGo = false;
        if (!_holding && !(_reordering && _sheet != null))
        {
            _sheet = Assemble();
            // A list shown before, of the lineup before: it too stays whole until the present one's rows are in.
            _holding = _sheet != null && _reads.WindowShown && _latest!.LineupRevision != _reads.LineupRevision;
        }
        Publish();
    }

    private GuideSheet? Assemble()
    {
        if (_latest is not { } latest) return null;
        var reach = _reach!;
        var at = _shown ?? reach;
        bool Near(GuideRange blocks, int number) => number >= blocks.From - DrawnBlocks && number <= blocks.To + DrawnBlocks;

        // Blocks far from the rows on screen are kept, not drawn.
        var byNumber = new SortedDictionary<int, Dictionary<int, HeldGuideBlock>>();
        foreach (var held in _held)
        {
            if (!IsDrawn(held.Data) || !Near(reach.Blocks, held.Data.Number) && !Near(at.Blocks, held.Data.Number)) continue;
            if (!byNumber.TryGetValue(held.Data.Number, out var stretches)) byNumber.Add(held.Data.Number, stretches = []);
            var stretch = Frame.StretchAt(held.Data.StartMs);
            // One answer can be held under two lineup keys. The present one is kept up to date.
            if (!stretches.TryGetValue(stretch, out var other) || held.LineupKey == _lineupKey || other.LineupKey != _lineupKey && held.AnsweredAt > other.AnsweredAt)
                stretches[stretch] = held;
        }

        var before = _sheet;
        var blocks = new List<SheetBlock>(byNumber.Count);
        var joined = new Dictionary<int, (GuideBlock[] Parts, SheetBlock Block)>();
        var used = new List<TvRead<GuideBlock>>();
        foreach (var (number, stretches) in byNumber)
        {
            // Drawn around the stretch the view is at, or the held one nearest it. With none near the view (a jump) it still names
            // the block's channels: the rows stay, and their lanes say that the time is on its way.
            var lead = stretches.Keys.MinBy(stretch => (Math.Abs(stretch - at.Stretches.From), stretch));
            var (from, to) = (lead, lead);
            if (at.Kept.Contains(lead))
            {
                while (from > at.Kept.From && stretches.ContainsKey(from - 1)) from--;
                while (to < at.Kept.To && stretches.ContainsKey(to + 1)) to++;
            }
            var parts = new GuideBlock[to - from + 1];
            for (var stretch = from; stretch <= to; stretch++)
            {
                parts[stretch - from] = stretches[stretch].Data;
                used.Add(stretches[stretch].Read);
            }
            var block = _joined.TryGetValue(number, out var held) && held.Parts.AsSpan().SequenceEqual(parts, ReferenceEqualityComparer.Instance) ? held.Block
                : GuideJoin.Stretches(parts, stretches[lead].Data, id => before?.RowOf(id));
            joined.Add(number, (parts, block));
            blocks.Add(block);
        }
        _joined = joined;
        _reads.NoteUse(used);

        var shown = blocks.Find(block => block.Offset >= at.Blocks.From * GuideBlock.RowCount) ?? blocks.FirstOrDefault();
        var span = shown?.Held ?? Frame.SpanOf(at.Stretches.From);
        return before != null && before.Total == latest.Total && before.LineupRevision == latest.LineupRevision && before.Held == span
            && before.Blocks.SequenceEqual(blocks, ReferenceEqualityComparer.Instance) ? before : new(latest.Total, blocks, latest.LineupRevision, span);
    }

    private void Publish()
    {
        var next = _filter == null ? GuideSheetState.Nothing : State();
        if (next == Current) return;
        Current = next;
        Changed?.Invoke();
    }

    private GuideSheetState State()
    {
        var failed = new List<GuideFailedPart>();
        Exception? first = null;
        var (fetching, waiting, disabled) = (_relocating != null, false, false);
        foreach (var (part, watch) in _visible.OrderBy(each => (each.Key.Block, each.Key.Stretch)))
        {
            var state = watch.Read.State;
            fetching |= state.IsFetching;
            waiting |= state is { Data: null, Error: null };
            if (state.Error is not { } error) continue;
            first ??= error;
            if (TvProblems.IsDisabled(error)) disabled = true;
            else
            {
                // Told by the places of the sheet that is drawn.
                var row = part.Block * GuideBlock.RowCount - _shift;
                failed.Add(new(Math.Max(0, row), Math.Max(0, row + GuideBlock.RowCount), Frame.SpanOf(part.Stretch)));
            }
        }
        var nothing = _sheet is not { Total: > 0 } && first != null && !waiting;
        return new()
        {
            ListKey = _listKey,
            Sheet = _sheet,
            IsPending = _sheet == null && !nothing,
            IsFetching = fetching,
            Error = nothing ? first : null,
            Failed = failed.SequenceEqual(Current.Failed) ? Current.Failed : failed,
            SearchPartial = _latest?.SearchPartial == true,
            Disabled = disabled,
            Moved = _moved,
        };
    }

    // ---- the end -------------------------------------------------------------------------------------------------

    private void ReleaseVisible(bool finish)
    {
        foreach (var watch in _visible.Values)
        {
            if (finish) watch.Leave();
            else watch.Dispose();
        }
        _visible.Clear();
    }

    private void StopTimers()
    {
        _settle.Stop();
        _idle.Stop();
        _clock.Stop();
    }

    /// <summary>Forgets the list shown, but not the time the view is at.</summary>
    private void Clear()
    {
        StopTimers();
        StopAhead();
        ReleaseVisible(finish: false);
        StopRelocating();
        _reordered.Clear();
        _joined = [];
        _held = [];
        (_reach, _seen, _shown, _latest, _order, _sheet, _moved, _placedTotal) = (null, null, null, null, null, null, null, null);
        (_holding, _letGo, _reordering, _shift, _rows) = (false, false, false, 0, default);
    }

    private void OnViewerGone() => _viewerGone = true;

    /// <summary>Stops, and lets what is on screen finish for the way back (the page was left).</summary>
    public void Leave() => End(finish: true);

    /// <summary>Stops, and stops what nobody else is waiting for.</summary>
    public void Dispose() => End(finish: false);

    private void End(bool finish)
    {
        if (_disposed) return;
        _disposed = true;
        _reads.GuideBlocksChanged -= Post;
        _reads.LineupChanged -= Post;
        _reads.EventsLiveChanged -= Post;
        _reads.WindowShownChanged -= OnWindowShown;
        _reads.ViewerChanged -= OnViewerGone;
        StopAhead();
        ReleaseVisible(finish);
        StopRelocating();
        _settle.Dispose();
        _idle.Dispose();
        _clock.Dispose();
    }

    /// <summary>One call after a wait, on the view's thread. Started again it waits anew.</summary>
    private sealed class Delay : IDisposable
    {
        private readonly ITimer _timer;

        public Delay(TimeProvider time, Action<Action> post, Action run)
            => _timer = time.CreateTimer(_ => post(() =>
            {
                if (!IsPending) return;
                IsPending = false;
                run();
            }), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

        public bool IsPending { get; private set; }

        public void Start(TimeSpan wait)
        {
            IsPending = true;
            _timer.Change(wait, Timeout.InfiniteTimeSpan);
        }

        public void Stop()
        {
            if (!IsPending) return;
            IsPending = false;
            _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        public void Dispose()
        {
            IsPending = false;
            _timer.Dispose();
        }
    }
}
