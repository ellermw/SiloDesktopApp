using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Tv;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Tv;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using Windows.Foundation;

namespace SiloPlayer.Controls.Live;

/// <summary>
/// The Full Guide's grid (WebUI <c>GuideGrid.tsx</c>): channels down, time across, over the whole schedule the server keeps. The
/// content is laid out once, at its full size, and one scroller moves it both ways; the channel column and the ruler are held in
/// place by the compositor. Only the rows and programs near the screen are made, and are taken again for others inside a
/// frame's budget. Live data touches only the cells it changes: it never moves the view, the selection or the keyboard.
/// <para>It is one stop of the keyboard, with its own place inside (<see cref="GuideWalk"/>), and finds what is under the pointer
/// by arithmetic: no cell takes input or focus by itself, so none loses it when it is taken for another program.</para>
/// </summary>
internal sealed partial class GuideGridView : UserControl
{
    private const double BudgetMs = 6;

    private readonly FullGuideViewModel _model;
    private readonly LiveContext _context;
    private readonly GuideDrawing _drawing;
    private readonly GuideWalk _walk;
    private readonly SettingsService _settings;
    private readonly Grid _root = new() { Background = LiveUi.Clear, FlowDirection = FlowDirection.LeftToRight };
    private readonly ScrollViewer _scroller;
    private readonly GuideSurface _surface = new();
    private readonly GuideStack _lanes = new() { IsHitTestVisible = false }, _column = new() { IsHitTestVisible = false };
    private readonly Canvas _behind = Layer(false), _loading = Layer(false), _marks = Layer(true), _failed = Layer(true), _headMarks = Layer(false), _ruler = Layer(false);
    private readonly Grid _corner = new() { IsHitTestVisible = false };
    private readonly GuideColumnHandle _handle;
    private readonly DispatcherTimer _rest = new() { Interval = TimeSpan.FromMilliseconds(120) };

    private readonly List<GuideRowShape> _rows = [];
    private readonly Dictionary<int, GuideRowShape> _byRow = [];
    private readonly Stack<GuideRowShape> _free = new();

    private GuideLayout _layout;
    private double _viewWidth, _viewHeight;
    private bool _wide = true, _tight, _compact;
    private int? _columnDrag;
    // Raised by one whenever everything is drawn another way: the scale, the size of the rows, the words, the colors.
    private int _version;

    private GuideSheet? _sheet;
    private int _total;
    private string? _listKey;
    private int _go = -1, _revealed, _moved;
    private bool _placed, _listOpens = true, _listShown;

    // Where the view is on its way to: what is drawn is drawn for there, and the scroller follows with the next layout.
    private double _toLeft, _toTop;
    private bool _pending, _awaitsLayout;
    private long _pendingSince, _movedAt;
    private bool _working, _workQueued;
    // Rows go by, and time does not: rows that come are drawn for what is on screen, and the rest of them as the view rests.
    private bool _rolling;
    private double _seenLeft;
    private long _acrossAt;

    internal Action<string> OpenTitle { get; }

    internal GuideGridView(FullGuideViewModel model, LiveContext context, Action<string> openTitle)
    {
        _model = model;
        _context = context;
        OpenTitle = openTitle;
        _settings = App.Services.GetRequiredService<SettingsService>();
        _walk = new(model.Frame);
        _drawing = new() { Context = context, Grid = this, Paint = new(GuideColorBy.Type, null), Readability = App.Services.GetService<AccessibilityService>() };
        foreach (var layer in new UIElement[] { _behind, _loading, _lanes, _marks, _failed, _column, _headMarks, _ruler, _corner }) _surface.Children.Add(layer);
        _scroller = new ScrollViewer
        {
            Content = _surface, HorizontalScrollMode = ScrollMode.Enabled, VerticalScrollMode = ScrollMode.Enabled, ZoomMode = ZoomMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, IsTabStop = false,
            HorizontalContentAlignment = HorizontalAlignment.Left, VerticalContentAlignment = VerticalAlignment.Top, BringIntoViewOnFocusChange = false,
            IsScrollInertiaEnabled = true, IsDeferredScrollingEnabled = false,
        };
        SmoothWheelScrolling.Attach(_scroller);
        ArtworkViewport.For(_scroller, ArtworkMotionPolicy.GridDeferSpeed);
        _handle = new(this);
        _root.Children.Add(_scroller);
        Content = new Grid
        {
            FlowDirection = FlowDirection.LeftToRight,
            Children =
            {
                new Border { Background = LiveUi.Resource("CardBackgroundBrush"), BorderBrush = LiveUi.Resource("BorderBrush"), BorderThickness = new(1), CornerRadius = new(16), Child = _root },
                _handle,
            },
        };
        IsTabStop = true;
        UseSystemFocusVisuals = false;
        TabFocusNavigation = Microsoft.UI.Xaml.Input.KeyboardNavigationMode.Local;
        BuildRuler();
        BuildMarks();
        BuildInput();

        _root.SizeChanged += (_, args) => Resize(args.NewSize);
        _scroller.ViewChanged += (_, _) => OnViewChanged();
        _rest.Tick += (_, _) => OnRest();
        Loaded += (_, _) => OnLoaded();
        Unloaded += (_, _) => { if (!IsLoaded) OnUnloaded(); };
    }

    private static Canvas Layer(bool hit) => new() { IsHitTestVisible = hit };

    /// <summary>How the programs are tinted, and the kind the list is narrowed to.</summary>
    internal void SetPaint(GuideColorBy by, string? only)
    {
        if (_drawing.Paint.IsFor(by, only)) return;
        _drawing.Paint = new(by, only);
        _version++;
        if (_placed) Work(all: true);
    }

    /// <param name="wide">The window is wider than a phone.</param>
    /// <param name="tight">The window is low: rows give up some of their air.</param>
    internal void SetForm(bool wide, bool compact, bool tight)
    {
        if (_wide == wide && _compact == compact && _tight == tight) return;
        (_wide, _compact, _tight) = (wide, compact, tight);
        Refit();
    }

    /// <summary>The words, the times or the size of the text changed.</summary>
    internal void Redraw()
    {
        _drawing.Texts = new();
        _drawing.Paint = _drawing.Paint.Again();
        _version++;
        if (!_placed) return;
        DrawWords();
        Work(all: true);
        DrawRuler(force: true);
    }

    // ---- the size of things ----------------------------------------------------------------------------------------

    private double Left => _pending ? _toLeft : _scroller.HorizontalOffset;
    private double Top => _pending ? _toTop : _scroller.VerticalOffset;
    /// <summary>Rows laid out: those of the list, or a screenful of places while it is not known.</summary>
    private int RowCount => _sheet != null ? _total : (int)Math.Ceiling(_layout.RowsHeight / _layout.RowHeight);
    private bool IsStill => Stopwatch.GetElapsedTime(_movedAt).TotalMilliseconds > 200;
    internal int ColumnWidth => (int)_drawing.ColumnWidth;
    internal int ColumnMax => GuideColumn.MaxIn(_viewWidth);

    private void Resize(Size size)
    {
        if (size.Width <= 0 || size.Height <= 0 || size.Width == _viewWidth && size.Height == _viewHeight) return;
        (_viewWidth, _viewHeight) = (size.Width, size.Height);
        Refit();
    }

    /// <summary>Lays everything out for the view's size, and keeps what the viewer was looking at.</summary>
    private void Refit()
    {
        if (_viewWidth <= 0) return;
        var before = _layout;
        var (left, top) = (Left, Top);
        var scale = GuideScale.Of(_wide, _compact);
        var column = !_wide ? scale.ColumnWidth : _columnDrag ?? GuideColumn.In(_viewWidth, _settings.Load().LiveGuideColumnWidth);
        _layout = new(_model.Frame, scale.PixelsPerMs, GuideLayout.RowHeightOf(_compact, _tight && _wide), Math.Max(0, _viewWidth - column), Math.Max(0, _viewHeight - GuideLayout.RulerHeight));
        var redraw = before.RowHeight != _layout.RowHeight || before.PixelsPerMs != _layout.PixelsPerMs || _drawing.Wide != _wide || _drawing.Compact != _compact;
        (_drawing.Layout, _drawing.ColumnWidth, _drawing.Wide, _drawing.Compact) = (_layout, column, _wide, _compact);
        if (redraw) _version++;
        _lanes.RowHeight = _column.RowHeight = _layout.RowHeight;
        PlaceLayers();
        _model.NowLeadMs = scale.NowLeadMs;
        if (_placed)
        {
            // Another scale is another place for the same time.
            if (before.PixelsPerMs != _layout.PixelsPerMs) left = _model.Mode == GuideMode.Now ? _layout.X(NowMs - scale.NowLeadMs) : _layout.X(before.At(left));
            MoveView(left, KeepRows(before, top));
        }
        // It can bring a list that is held already.
        _model.SetSpan(_layout.TimeAt(0) is var span ? span.ToMs - span.FromMs : 0);
        if (!_placed) Draw();
        DrawRuler(force: true);
    }

    /// <summary>More or fewer rows fit: one that is selected and in view stays in view, and the rows stay where they are otherwise.</summary>
    private double KeepRows(GuideLayout before, double top)
    {
        if (before.RowHeight == _layout.RowHeight && before.RowsHeight == _layout.RowsHeight || before.RowHeight <= 0) return top;
        var (row, at) = ((int)(top / before.RowHeight), top % before.RowHeight / before.RowHeight);
        var next = (row + at) * _layout.RowHeight;
        if (_model.Selected is not { } selected || _sheet?.IndexOf(selected.Row.Channel.Id) is not { } chosen) return next;
        var wasInView = chosen * before.RowHeight >= top - 1 && (chosen + 1) * before.RowHeight <= top + before.RowsHeight + 1;
        return wasInView ? _layout.TopFor(chosen, next) : next;
    }

    private void PlaceLayers()
    {
        var rows = RowCount * _layout.RowHeight;
        _surface.Place(_drawing.ColumnWidth, _layout.LaneWidth, rows, _layout.RowsHeight);
        _handle.Place(_drawing.ColumnWidth, _wide);
        FitBehind();
    }

    /// <summary>The column's width while it is dragged; null when the drag ends, at the width that is kept.</summary>
    internal void DragColumn(int? width)
    {
        _columnDrag = width;
        Refit();
    }

    /// <summary>Remembers the column's width on this PC, for every profile; null goes back to the usual one.</summary>
    internal void KeepColumn(int? width)
    {
        _columnDrag = null;
        var settings = _settings.Load();
        if (settings.LiveGuideColumnWidth != width)
        {
            settings.LiveGuideColumnWidth = width;
            _ = _settings.SaveInBackground(settings).ContinueWith(static write => LocalLog.AppendException("errors.txt", write.Exception!, "live_guide_column"),
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
        Refit();
    }

    // ---- what the guide says ----------------------------------------------------------------------------------------

    private long NowMs => _model.Now.ToUnixTimeMilliseconds();

    /// <summary>The guide knows more, or is sent somewhere: draws what differs.</summary>
    internal void Draw()
    {
        if (_viewWidth <= 0) return;
        var state = _model.State;
        var first = !_placed;
        if (state.ListKey != _listKey)
        {
            // Another list in the same grid opens at its own row, not where the last one was scrolled.
            (_listKey, _listOpens, _moved) = (state.ListKey, true, state.Moved?.Number ?? 0);
            _walk.Forget();
        }
        var changed = !ReferenceEquals(_sheet, state.Sheet);
        _sheet = state.Sheet;
        _total = _sheet?.Total ?? 0;
        _drawing.NowMs = NowMs;
        if (changed && _sheet != null && !_drawing.Numbered && _sheet.Rows.Any(row => !string.IsNullOrEmpty(row.Channel.Number)))
        {
            _drawing.Numbered = true;
            _version++;
        }

        double? left = null, top = null;
        if (first || _model.Go.Number != _go)
        {
            (_placed, _go) = (true, _model.Go.Number);
            left = _layout.X(_model.Go.ToMs ?? NowMs - _model.NowLeadMs);
            // A jump moves the selection, and the keyboard goes on from there.
            if (!first && (!HasFocus || _model.Reveal is { } sent && sent.Number != _revealed)) _walk.Forget();
        }
        if (_sheet == null) { if (_listOpens) top = 0; }
        else if (_total > 0)
        {
            if (_listOpens)
            {
                _listOpens = false;
                if (_model.IsNarrowed) top = _model.FirstRow * _layout.RowHeight;
                else
                {
                    var opening = _model.OpeningChannelId is { } id ? _sheet.IndexOf(id) ?? _model.OpeningRow : _model.OpeningRow;
                    top = _listShown ? _model.FirstRow * _layout.RowHeight : opening is { } row ? _layout.OpeningTop(row, _total) : 0;
                    _listShown = true;
                }
            }
            if (state.Moved is { } moved && moved.Number != _moved)
            {
                // The channel the viewer looked at has another row: the view goes with it, in the turn the rows change.
                _moved = moved.Number;
                top = (top ?? Top) + moved.Shift * _layout.RowHeight;
            }
            if (_model.Reveal is { } reveal && reveal.Number != _revealed && (_sheet.IndexOf(reveal.ChannelId) ?? reveal.Row) is { } shown)
            {
                _revealed = reveal.Number;
                top = _layout.TopFor(shown, top ?? Top);
            }
        }
        PlaceLayers();
        if ((top ?? Top) is var at && at > _layout.MaxTop(RowCount)) top = _layout.MaxTop(RowCount);
        if (left != null || top != null) MoveView(left ?? Left, top ?? Top);
        else Work(all: IsStill);
        if (_sheet != null) Take(_walk.Settle(_sheet, NowMs));
        DrawMarks();
        DrawRuler(force: first);
        _card.Refresh();
    }

    internal void CloseCard() => _card.Close();

    /// <summary>The page's clock moved on: the now line, and how far the programs on now have played.</summary>
    internal void Tick()
    {
        _drawing.NowMs = NowMs;
        if (!_placed) return;
        foreach (var row in _byRow.Values) if (row.Row is { } shown) row.Lane.Tick(shown.Channel);
        DrawRuler(force: true);
        PlaceNow();
        _card.Tick();
    }

    // ---- moving the view -------------------------------------------------------------------------------------------

    /// <summary>
    /// Goes to a place at once. The rows there are drawn first, and the scroller follows in the same frame, or with the layout that
    /// gives it a new height.
    /// </summary>
    private void MoveView(double left, double top)
    {
        (left, top) = (Math.Clamp(left, 0, _layout.MaxLeft), Math.Clamp(top, 0, _layout.MaxTop(RowCount)));
        var there = !_pending && Math.Abs(left - _scroller.HorizontalOffset) < .5 && Math.Abs(top - _scroller.VerticalOffset) < .5;
        // A jump draws what it shows; what is beside that comes as the view rests.
        if (!there) (_seenLeft, _rolling) = (left, true);
        if (!there) (_toLeft, _toTop, _pending, _pendingSince) = (left, top, true, Stopwatch.GetTimestamp());
        Work(all: true);
        if (!there) Follow();
        Report();
    }

    private void Follow()
    {
        if (!_pending || !_scroller.IsLoaded) return;
        if (Math.Abs(_scroller.HorizontalOffset - _toLeft) < .5 && Math.Abs(_scroller.VerticalOffset - _toTop) < .5)
        {
            _pending = false;
            if (_rolling && !_rest.IsEnabled) _rest.Start();
            return;
        }
        // A list that has just come, or grown, is as tall as it is only after the next layout.
        var reachable = _scroller.ScrollableWidth + 1 >= _toLeft && _scroller.ScrollableHeight + 1 >= _toTop;
        if (reachable) _scroller.ChangeView(_toLeft, _toTop, null, true);
        if (!_rest.IsEnabled) _rest.Start();
        if (reachable || _awaitsLayout) return;
        _awaitsLayout = true;
        LayoutUpdated += OnLaidOut;
    }

    private void OnLaidOut(object? sender, object args)
    {
        LayoutUpdated -= OnLaidOut;
        _awaitsLayout = false;
        Follow();
    }

    private void OnViewChanged()
    {
        if (!_placed) return;
        if (_pending)
        {
            // On its way: the places it passes are not the viewer's.
            if (Math.Abs(_scroller.HorizontalOffset - _toLeft) >= 1 || Math.Abs(_scroller.VerticalOffset - _toTop) >= 1) return;
            _pending = false;
        }
        _movedAt = Stopwatch.GetTimestamp();
        SeeMotion(_scroller.HorizontalOffset);
        if (!_rest.IsEnabled) _rest.Start();
        _card.Away();
        HideHover();
        Report();
        PlaceFailed();
        DrawRuler();
        if (NeedsWork()) QueueWork();
    }

    /// <summary>Which way the view goes: across, programs are made well ahead of it; down, only those that will be on screen.</summary>
    private void SeeMotion(double left)
    {
        if (Math.Abs(left - _seenLeft) >= .5) _acrossAt = Stopwatch.GetTimestamp();
        _seenLeft = left;
        _rolling = Stopwatch.GetElapsedTime(_acrossAt).TotalMilliseconds >= 250;
    }

    /// <summary>Tells the guide where the viewer is: that decides what is read.</summary>
    private void Report()
    {
        if (!_placed || _layout.LanesWidth <= 0) return;
        _model.See(_layout.TimeAt(Left));
        if (_sheet != null && _total > 0 && !_listOpens && _layout.RowsAt(Top, _total) is { To: >= 0 } rows) _model.SeeRows(rows.From, rows.To);
    }

    private void OnRest()
    {
        if (_pending)
        {
            if (Stopwatch.GetElapsedTime(_pendingSince).TotalMilliseconds < 400)
            {
                Follow();
                return;
            }
            // The scroller would not go there: the view is where it is.
            _pending = false;
            Report();
            Work(all: true);
        }
        if (Stopwatch.GetElapsedTime(_movedAt).TotalMilliseconds < 100) return;
        _rest.Stop();
        _drawing.Left = Left;
        if (_rolling)
        {
            _rolling = false;
            QueueWork();
        }
        // What a cell under the column says is cut to what is in view now, to the pixel.
        foreach (var row in _byRow.Values) row.Fit(_drawing, exact: true);
        PlaceFailed();
        DrawMarks();
        Rehover();
    }

    // ---- rows ------------------------------------------------------------------------------------------------------

    private bool NeedsWork()
    {
        if (_workQueued) return false;
        var rows = _layout.RowsAt(Top, RowCount);
        return Window != _drawing.Window || rows != _drawn;
    }

    /// <summary>The time rows are drawn for now. One that is drawn for more stays as it is.</summary>
    private GuideSpan Window => _layout.WindowAt(Left, _rolling ? GuideLayout.Step : GuideLayout.Overscan);

    private GuideRange _drawn = new(0, -1);

    private void QueueWork()
    {
        if (_workQueued || !IsLoaded) return;
        _workQueued = true;
        CompositionTarget.Rendering += OnRendering;
    }

    private void OnRendering(object? sender, object args)
    {
        CompositionTarget.Rendering -= OnRendering;
        _workQueued = false;
        Work(all: false);
    }

    /// <summary>
    /// Draws the rows near the screen that are not drawn as they should be: those on screen first, then below and above. What a
    /// frame has no time for is done in the next; its rows hold their places until then.
    /// </summary>
    /// <param name="all">Everything on screen now, whatever it takes: nothing moves, or the view jumps.</param>
    private void Work(bool all)
    {
        if (!_placed || _working) return;
        _working = true;
        var started = Stopwatch.GetTimestamp();
        var count = RowCount;
        var shown = _layout.RowsAt(Top, count);
        _drawn = shown;
        (_drawing.Left, _drawing.Window) = (Left, Window);
        var (first, last) = (Math.Max(0, shown.From - GuideLayout.OverscanRows), Math.Min(count - 1, shown.To + GuideLayout.OverscanRows));
        var (placed, unfinished) = (false, false);
        foreach (var row in _rows)
        {
            if (row.IsFree || row.Index >= first && row.Index <= last) continue;
            _byRow.Remove(row.Index);
            row.Free();
            _free.Push(row);
            placed = true;
        }
        try
        {
            for (var index = shown.From; index <= shown.To; index++) Show(index, onScreen: true);
            for (var index = shown.To + 1; index <= last; index++) Show(index, onScreen: false);
            for (var index = shown.From - 1; index >= first; index--) Show(index, onScreen: false);
        }
        finally { _working = false; }
        if (placed)
        {
            _lanes.InvalidateArrange();
            _column.InvalidateArrange();
        }
        DrawBands(new(first, last));
        PlaceMarks();
        if (unfinished) QueueWork();

        void Show(int index, bool onScreen)
        {
            var row = _sheet?.RowAt(index);
            var held = _byRow.GetValueOrDefault(index);
            if (held?.IsDrawn(index, row, _drawing.Window, _version) == true)
            {
                held.Fit(_drawing, exact: all);
                return;
            }
            if (!(all && onScreen) && Stopwatch.GetElapsedTime(started).TotalMilliseconds > BudgetMs)
            {
                unfinished = true;
                if (onScreen && held == null) Take(index).Hold(index);
                return;
            }
            (held ?? Take(index)).Show(index, row, _drawing, _version);
        }

        GuideRowShape Take(int index)
        {
            if (!_free.TryPop(out var row))
            {
                _rows.Add(row = new(_drawing));
                _lanes.Add(row.Lane, () => row.Index);
                _column.Add(row.Header, () => row.Index);
            }
            _byRow[index] = row;
            placed = true;
            return row;
        }
    }

    // ---- coming and going ------------------------------------------------------------------------------------------

    private void OnLoaded()
    {
        // The compositor follows this scroller from here. It may have been out of the window: everything is hung on it again.
        var sticky = _drawing.Sticky = new(_scroller);
        sticky.Layer(_behind, across: false, down: true);
        sticky.Layer(_ruler, across: false, down: true);
        sticky.Layer(_column, across: true, down: false);
        sticky.Layer(_headMarks, across: true, down: false);
        sticky.Layer(_corner, across: true, down: true);
        _pillAt = default;
        if (!_placed) return;
        // Back in the window: the scroller can have lost its place.
        if (!_pending) (_toLeft, _toTop, _pending, _pendingSince) = (_lastLeft, _lastTop, true, Stopwatch.GetTimestamp());
        _drawing.Left = Left;
        foreach (var row in _byRow.Values) row.Lane.Fit();
        DrawRuler(force: true);
        Work(all: true);
        Follow();
    }

    private double _lastLeft, _lastTop;

    private void OnUnloaded()
    {
        (_lastLeft, _lastTop) = (Left, Top);
        StopDrift();
        EndPan();
        _card.Away();
        HideHover();
        _rest.Stop();
        if (!_workQueued) return;
        _workQueued = false;
        CompositionTarget.Rendering -= OnRendering;
    }

    /// <summary>Scrolls by a page of rows: the keys pressed beside the guide while it is docked.</summary>
    internal void Page(int direction)
    {
        _model.NoteNavigation();
        MoveView(Left, Top + direction * _layout.RowsHeight);
    }

    /// <summary>Puts the keyboard in the grid.</summary>
    internal bool TakeFocus() => Focus(FocusState.Programmatic);

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(GuideGridView owner) : FrameworkElementAutomationPeer(owner)
    {
        private GuideGridView Grid => (GuideGridView)Owner;
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.DataGrid;
        protected override string GetClassNameCore() => nameof(GuideGridView);
        protected override string GetNameCore()
        {
            var day = Grid._context.Time.Day(Grid._model.Day);
            return LiveStrings.Get("web.tv.guide.gridLabel", $"Program guide for {day}", ("day", day));
        }
        protected override string GetHelpTextCore() => LiveStrings.Get("web.tv.guide.keyboardHint", "Arrow keys move through the guide. Enter watches the channel. Space shows details.");
        protected override bool IsKeyboardFocusableCore() => true;
    }
}

/// <summary>The guide's content at its full size: the lanes beside the channel column, under the ruler. Its layers are laid over each other.</summary>
internal sealed class GuideSurface : Panel
{
    private double _column, _lanes, _rows, _view;

    internal GuideSurface() => Background = LiveUi.Clear;

    internal double WholeWidth => _column + _lanes + GuideLayout.TailWidth;
    internal double WholeHeight => GuideLayout.RulerHeight + _rows;

    internal void Place(double column, double lanes, double rows, double view)
    {
        if (_column == column && _lanes == lanes && _rows == rows && _view == view) return;
        (_column, _lanes, _rows, _view) = (column, lanes, rows, view);
        InvalidateMeasure();
        InvalidateArrange();
    }

    // In the order they are added: what stands behind the programs, bands of time on its way, programs, marks on them, bands of time
    // that failed, the channels, marks on them, the ruler and the corner.
    private Rect Of(int layer) => layer switch
    {
        0 => new(_column, GuideLayout.RulerHeight, _lanes, _view),
        5 => new(0, GuideLayout.RulerHeight, _column, _rows),
        6 => new(0, GuideLayout.RulerHeight, _column, _rows),
        7 => new(_column, 0, _lanes + GuideLayout.TailWidth, GuideLayout.RulerHeight),
        8 => new(0, 0, _column, GuideLayout.RulerHeight),
        _ => new(_column, GuideLayout.RulerHeight, _lanes, _rows),
    };

    protected override Size MeasureOverride(Size available)
    {
        for (var layer = 0; layer < Children.Count; layer++)
        {
            var at = Of(layer);
            Children[layer].Measure(new(at.Width, at.Height));
        }
        return new(WholeWidth, WholeHeight);
    }

    protected override Size ArrangeOverride(Size size)
    {
        for (var layer = 0; layer < Children.Count; layer++) Children[layer].Arrange(Of(layer));
        return size;
    }
}
