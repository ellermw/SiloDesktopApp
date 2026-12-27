using System.Diagnostics;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Services.Tv;
using SiloPlayer.Helpers;
using Windows.Foundation;
using Windows.System;

namespace SiloPlayer.Controls.Live;

// The mouse, touch and the keyboard. What is under the pointer is found by arithmetic from where the view is.
internal sealed partial class GuideGridView
{
    /// <summary>Room for the hand to move while it presses a program.</summary>
    private const double DragThreshold = 5;
    private const double SampleMs = 80, FlickSpeed = 1, MostGlideSpeed = 6, MostGlideMs = 480;

    private enum Part { None, Ruler, Channel, Star, Cell, Info }

    private readonly record struct Hit(Part Part, GuideRowShape? Row = null, GuideCellShape? Cell = null);

    private sealed class Pan(uint pointer, Point from, double left, double top)
    {
        internal readonly uint Pointer = pointer;
        internal readonly Point From = from;
        internal readonly double Left = left, Top = top;
        internal readonly List<(Point At, double Ms)> Samples = [];
        internal bool Dragged;
    }

    // Two, taken in turn: a tip belongs to the element the pointer came onto.
    private readonly Border[] _tips = [Tip(), Tip()];
    private readonly Border _info = new()
    {
        Width = 22, Height = 22, CornerRadius = new(11), Background = LiveUi.Resource("SurfaceRaisedBrush"), BorderBrush = LiveUi.Resource("BorderBrush"), BorderThickness = new(1), Visibility = Visibility.Collapsed,
    };
    private readonly Canvas _infoIcon = LiveIcon.Create("info", 14, LiveUi.Resource("SecondaryTextBrush"));
    private GuideHoverCard _card = null!;
    private int _tip;
    private Hit _over;
    private Point? _pointer;
    private Pan? _pan;
    private bool _swallowTap, _infoInMiddle;
    private Func<double, bool>? _drift;
    private long _driftSince;
    private double _wheelTarget, _wheelSpeed, _wheelAt, _wheelMs;
    private bool _wheeling;

    /// <summary>A click asks for the program: its details are shown.</summary>
    internal event Action? Clicked;
    /// <summary>The viewer asked for more about the selected program with the keyboard.</summary>
    internal event Action? DetailsAsked;

    internal bool IsOnMark => _over.Part == Part.Info;
    private bool HasFocus => FocusState != FocusState.Unfocused;

    private static Border Tip() => new() { Background = LiveUi.Clear, Visibility = Visibility.Collapsed };

    private void BuildInput()
    {
        _card = new(this, _context, _model);
        foreach (var tip in _tips) _marks.Children.Add(tip);
        (_infoIcon.HorizontalAlignment, _infoIcon.VerticalAlignment) = (HorizontalAlignment.Center, VerticalAlignment.Center);
        _info.Child = _infoIcon;
        _marks.Children.Add(_info);

        _root.PointerPressed += OnPressed;
        _root.PointerMoved += OnMoved;
        // The scroller takes the release of a press it saw.
        _root.AddHandler(PointerReleasedEvent, new PointerEventHandler(OnReleased), true);
        _root.PointerCanceled += (_, _) => EndPan();
        _root.PointerCaptureLost += (_, args) => { if (_pan?.Pointer == args.Pointer.PointerId) EndPan(); };
        _root.PointerExited += (_, _) =>
        {
            _pointer = null;
            if (_pan == null) HideHover();
        };
        _root.Tapped += OnTapped;
        _root.DoubleTapped += OnDoubleTapped;
        _surface.PointerWheelChanged += OnWheelAcross;
        // Before the scroller: a wheel stops a glide, whoever takes it.
        _root.AddHandler(PointerWheelChangedEvent, new PointerEventHandler((_, _) =>
        {
            _model.NoteNavigation();
            if (!_wheeling) StopDrift();
        }), true);
        _scroller.DirectManipulationStarted += (_, _) => _model.NoteNavigation();
        GotFocus += (_, args) =>
        {
            if (!ReferenceEquals(args.OriginalSource, this)) return;
            _keyboard = FocusState != FocusState.Pointer;
            if (_keyboard) EnterByKey();
            PlaceMarks();
        };
        LostFocus += (_, _) =>
        {
            // Focus went elsewhere: a step still waiting is not taken.
            _walk.Drop();
            _keyboard = false;
            PlaceMarks();
        };
    }

    // ---- what is under the pointer -----------------------------------------------------------------------------------

    private Hit HitAt(Point at)
    {
        if (!_placed || at.X < 0 || at.Y < 0 || at.X >= _viewWidth || at.Y >= _viewHeight) return default;
        if (at.Y < GuideLayout.RulerHeight) return new(Part.Ruler);
        var y = at.Y - GuideLayout.RulerHeight + Top;
        var index = (int)Math.Floor(y / _layout.RowHeight);
        if (!_byRow.TryGetValue(index, out var row) || row.Row == null || !ReferenceEquals(row.Row, _sheet?.RowAt(index))) return default;
        var inRow = y - index * _layout.RowHeight;
        if (at.X < _drawing.ColumnWidth)
        {
            var spot = new Point(at.X, inRow);
            return row.Header.StarAt.Contains(spot) ? new(Part.Star, row) : row.Header.ChannelAt.Contains(spot) ? new(Part.Channel, row) : default;
        }
        var x = at.X - _drawing.ColumnWidth + Left;
        if (inRow < _drawing.Inset || inRow > _drawing.Inset + _drawing.CellHeight || row.Lane.CellAt(x) is not { } cell) return default;
        var info = _info.Visibility == Visibility.Visible && ReferenceEquals(cell, _over.Cell)
            && new Rect(Canvas.GetLeft(_info), Canvas.GetTop(_info), 22, 22).Contains(new(x, y));
        return new(info ? Part.Info : Part.Cell, row, cell);
    }

    private void Over(Hit hit)
    {
        var (before, same) = (_over, _over.Cell == hit.Cell && ReferenceEquals(_over.Row, hit.Row) && Head(_over) == Head(hit));
        _over = hit;
        if (!same)
        {
            if (before.Cell != null && !ReferenceEquals(before.Cell, hit.Cell)) before.Cell.Paint(hovered: false);
            if (before.Row != null && !ReferenceEquals(before.Row, hit.Row)) before.Row.Header.Hover(GuideHeaderPart.None);
            hit.Row?.Header.Hover(Head(hit));
            if (hit.Cell is { } cell)
            {
                cell.Paint(hovered: true);
                PlaceInfo(cell);
            }
            _info.Show(hit.Cell is { Cell.Kind: GuideCellKind.Program or GuideCellKind.Block });
            ShowTip(hit);
        }
        LiveIcon.Paint(_infoIcon, LiveUi.Resource(hit.Part == Part.Info ? "PrimaryTextBrush" : "SecondaryTextBrush"), false);
        if (hit is { Part: Part.Info, Row.Row: { } row, Cell.Cell: { } program } && _pointer is { } at) _card.Over(row, program, at.X);
        else _card.Over(null, null, 0);

        static GuideHeaderPart Head(Hit hit) => hit.Part switch { Part.Channel => GuideHeaderPart.Channel, Part.Star => GuideHeaderPart.Star, _ => GuideHeaderPart.None };
    }

    /// <summary>The way to a card of the program's details: at the end of what is in view of the cell, or in the middle of a small one.</summary>
    private void PlaceInfo(GuideCellShape cell)
    {
        var top = _over.Row!.Index * _layout.RowHeight + _drawing.Inset;
        var start = Math.Max(cell.Start + 1, Left);
        var end = Math.Min(cell.End - 1, Left + _layout.LanesWidth);
        _infoInMiddle = cell.Span - cell.Shift < 108;
        Canvas.SetLeft(_info, _infoInMiddle ? (start + end) / 2 - 11 : end - 22 - 5);
        Canvas.SetTop(_info, top + (_infoInMiddle || _compact ? (_drawing.CellHeight - 22) / 2 : _drawing.CellHeight - 22 - 5));
    }

    /// <summary>The whole of what is cut short, or what a button does.</summary>
    private void ShowTip(Hit hit)
    {
        _tips[_tip].Show(false);
        string? text = null;
        Rect at = default;
        if (hit.Row is not { Header.Channel: { } channel } row) return;
        var top = row.Index * _layout.RowHeight;
        if (hit.Cell is { Text: { } said } cell)
        {
            if (said.IsCutAt(cell.Span - cell.Shift, _compact)) text = cell.Label;
            at = new(cell.Start, top + _drawing.Inset, cell.Span, _drawing.CellHeight);
        }
        else
        {
            var part = hit.Part == Part.Star ? row.Header.StarAt : row.Header.ChannelAt;
            text = hit.Part == Part.Star ? row.Header.StarLabel(channel) : row.Header.IsNameCut ? channel.Name : null;
            at = new(Left - _drawing.ColumnWidth + part.X, top + part.Y, part.Width, part.Height);
        }
        if (text == null) return;
        var tip = _tips[_tip ^= 1];
        Put(tip, at);
        ToolTipService.SetToolTip(tip, text);
        tip.Show(true);
    }

    /// <summary>The view moves, or the pointer left: nothing is under it.</summary>
    private void HideHover()
    {
        if (_over == default) return;
        Over(default);
        _tips[_tip].Show(false);
    }

    /// <summary>The view rests: what came under the pointer meanwhile.</summary>
    private void Rehover() { if (_pointer is { } at && _pan == null) Over(HitAt(at)); }

    // ---- the mouse and touch -----------------------------------------------------------------------------------------

    private Point PointOf(PointerRoutedEventArgs args) => args.GetCurrentPoint(_root).Position;

    private void OnPressed(object sender, PointerRoutedEventArgs args)
    {
        StopDrift();
        _swallowTap = false;
        _card.Pressed(_over.Part == Part.Info);
        var point = args.GetCurrentPoint(_root);
        if (args.Pointer.PointerDeviceType != PointerDeviceType.Mouse || !point.Properties.IsLeftButtonPressed) return;
        _pan = new(args.Pointer.PointerId, point.Position, Left, Top);
        _pan.Samples.Add((point.Position, point.Timestamp / 1000d));
    }

    private void OnMoved(object sender, PointerRoutedEventArgs args)
    {
        if (args.Pointer.PointerDeviceType != PointerDeviceType.Mouse) return;
        var point = args.GetCurrentPoint(_root);
        _pointer = point.Position;
        if (_pan is not { } pan || pan.Pointer != args.Pointer.PointerId)
        {
            if (!_rest.IsEnabled) Over(HitAt(point.Position));
            return;
        }
        if (!point.Properties.IsLeftButtonPressed)
        {
            EndPan();
            return;
        }
        var (dx, dy) = (pan.From.X - point.Position.X, pan.From.Y - point.Position.Y);
        if (!pan.Dragged)
        {
            if (Math.Sqrt(dx * dx + dy * dy) < DragThreshold) return;
            // Only now that it is a drag: an ordinary press still reaches the program under it.
            if (!_root.CapturePointer(args.Pointer)) return;
            pan.Dragged = _swallowTap = true;
            _walk.Drop();
            HideHover();
            ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeAll);
            _model.SetDragging(true);
        }
        Sample(pan.Samples, point.Position, point.Timestamp / 1000d);
        ScrollTo(pan.Left + dx, pan.Top + dy);
        args.Handled = true;
    }

    private void OnReleased(object sender, PointerRoutedEventArgs args)
    {
        if (_pan is not { } pan || pan.Pointer != args.Pointer.PointerId) return;
        var dragged = pan.Dragged;
        EndPan(letGo: false);
        if (!dragged) return;
        args.Handled = true;
        if (!Glide(pan.Samples, args.GetCurrentPoint(_root).Timestamp / 1000d)) _model.SetDragging(false);
    }

    private void EndPan(bool letGo = true)
    {
        if (_pan is not { } pan) return;
        _pan = null;
        if (!pan.Dragged) return;
        _root.ReleasePointerCaptures();
        ProtectedCursor = null;
        if (letGo) _model.SetDragging(false);
    }

    private void ScrollTo(double left, double top)
    {
        // The viewer has the view now: a place it was on its way to is not gone to.
        _pending = false;
        _scroller.ChangeView(Math.Clamp(left, 0, _layout.MaxLeft), Math.Clamp(top, 0, _layout.MaxTop(RowCount)), null, true);
    }

    private static void Sample(List<(Point At, double Ms)> samples, Point at, double ms)
    {
        while (samples.Count > 0 && ms - samples[0].Ms > SampleMs) samples.RemoveAt(0);
        // When the pointer doubles back it is measured from the turn.
        if (samples.Count > 1 && samples[0].At is var first && samples[^1].At is var last && (last.X - first.X) * (at.X - last.X) + (last.Y - first.Y) * (at.Y - last.Y) < 0) samples.RemoveRange(0, samples.Count - 1);
        samples.Add((at, ms));
    }

    /// <summary>Carries on the last part of a pull: a pause before the release parks the guide.</summary>
    private bool Glide(List<(Point At, double Ms)> samples, double releasedAt)
    {
        if (samples.Count < 2) return false;
        var (first, last) = (samples[0], samples[^1]);
        var (dx, dy) = (first.At.X - last.At.X, first.At.Y - last.At.Y);
        var distance = Math.Sqrt(dx * dx + dy * dy);
        // Two frames at least, so a few pixels of the hand are no high speed.
        var speed = distance / Math.Max(32, releasedAt - first.Ms);
        if (releasedAt - last.Ms >= SampleMs || speed < .15 || !SystemMotion.AnimationsEnabled) return false;
        // Gentle pulls go on at their speed; only what is over a flick's is raised.
        var launch = Math.Min(MostGlideSpeed, speed + Math.Max(0, speed - FlickSpeed) * .5);
        var duration = Math.Min(MostGlideMs, 240 + 60 * launch);
        // A cubic ease out starts at three times its average speed.
        var scale = launch * duration / (3 * distance);
        var (left, top) = (_scroller.HorizontalOffset, _scroller.VerticalOffset);
        Drift(elapsed =>
        {
            var part = Math.Min(1, elapsed / duration);
            var offset = scale * (1 - Math.Pow(1 - part, 3));
            ScrollTo(left + dx * offset, top + dy * offset);
            return part < 1;
        });
        return true;
    }

    /// <summary>Runs a motion once a frame until it says it has ended.</summary>
    private void Drift(Func<double, bool> step)
    {
        StopDrift();
        _drift = step;
        _driftSince = Stopwatch.GetTimestamp();
        CompositionTarget.Rendering += OnDrift;
    }

    private void OnDrift(object? sender, object args) { if (_drift?.Invoke(Stopwatch.GetElapsedTime(_driftSince).TotalMilliseconds) != true) StopDrift(); }

    private void StopDrift()
    {
        if (_drift == null) return;
        _drift = null;
        _wheeling = false;
        CompositionTarget.Rendering -= OnDrift;
        _model.SetDragging(false);
    }

    /// <summary>Shift with the wheel, and a wheel that turns sideways, move in time: the same smooth follow as the rows have.</summary>
    private void OnWheelAcross(object sender, PointerRoutedEventArgs args)
    {
        if (args.Handled || args.Pointer.PointerDeviceType != PointerDeviceType.Mouse) return;
        var properties = args.GetCurrentPoint(_root).Properties;
        if (properties.MouseWheelDelta == 0 || !properties.IsHorizontalMouseWheel && args.KeyModifiers != VirtualKeyModifiers.Shift) return;
        args.Handled = true;
        var notches = properties.MouseWheelDelta / 120d * (properties.IsHorizontalMouseWheel ? 1 : -1);
        Across(notches * SmoothWheelScrolling.NotchFraction * _layout.LanesWidth);
    }

    internal void Across(double distance)
    {
        var target = Math.Clamp((_wheeling ? _wheelTarget : Left) + distance, 0, _layout.MaxLeft);
        if (!SystemMotion.AnimationsEnabled)
        {
            ScrollTo(target, Top);
            return;
        }
        _wheelTarget = target;
        if (_wheeling) return;
        Drift(ms =>
        {
            // A critically damped spring, as SmoothWheelScrolling follows the wheel down the rows.
            var step = Math.Clamp((ms - _wheelMs) / 1000, 0, 1 / 30d);
            _wheelMs = ms;
            var x = _wheelAt - _wheelTarget;
            var slope = _wheelSpeed + SmoothWheelScrolling.Omega * x;
            var decay = Math.Exp(-SmoothWheelScrolling.Omega * step);
            x = (x + slope * step) * decay;
            _wheelSpeed = (_wheelSpeed - SmoothWheelScrolling.Omega * slope * step) * decay;
            var settled = Math.Abs(x) < .5 && Math.Abs(_wheelSpeed) < 20;
            _wheelAt = settled ? _wheelTarget : _wheelTarget + x;
            ScrollTo(_wheelAt, _scroller.VerticalOffset);
            return !settled;
        });
        (_wheeling, _wheelAt, _wheelSpeed, _wheelMs) = (true, Left, 0, 0);
    }

    private void OnTapped(object sender, TappedRoutedEventArgs args)
    {
        // The end of a drag is no press.
        if (_swallowTap) { _swallowTap = false; return; }
        var hit = HitAt(args.GetPosition(_root));
        if (hit.Part == Part.None || hit.Part == Part.Ruler) return;
        args.Handled = true;
        Press(hit);
    }

    private void Press(Hit hit)
    {
        _keyboard = false;
        if (hit.Row is not { Row: { } row } shape) return;
        Focus(FocusState.Pointer);
        switch (hit.Part)
        {
            case Part.Channel:
                _walk.Put(new(row.Channel.Id, GuideStop.Channel), null, NowMs);
                _context.Watch(row.Channel);
                break;
            case Part.Star:
                _walk.Put(new(row.Channel.Id, GuideStop.Favorite), null, NowMs);
                _context.ToggleFavorite(row.Channel);
                break;
            // Asking what it is picks nothing. In a cell the mark all but fills, a press is still the cell's.
            case Part.Info when !_infoInMiddle: break;
            case Part.Cell or Part.Info when hit.Cell?.Cell is { } cell:
                Pick(row, cell);
                break;
        }
        PlaceMarks();
    }

    /// <summary>The viewer chose a program.</summary>
    internal void Pick(GuideRow row, GuideCell cell)
    {
        _walk.Put(new(row.Channel.Id, GuideStop.Cell, cell.Key), cell, NowMs);
        _model.Select(row, cell);
        Clicked?.Invoke();
    }

    private void OnDoubleTapped(object sender, DoubleTappedRoutedEventArgs args)
    {
        if (HitAt(args.GetPosition(_root)) is not { Part: Part.Cell or Part.Info, Row.Row: { } row } hit || hit.Part == Part.Info && !_infoInMiddle) return;
        args.Handled = true;
        _context.Watch(row.Channel);
    }

    // ---- the keyboard ------------------------------------------------------------------------------------------------

    private GuideWalkView WalkView
    {
        get
        {
            var rows = _layout.RowsAt(Top, RowCount);
            return new(rows.From, rows.To, _layout.TimeAt(Left), _layout.PageRows);
        }
    }

    private void EnterByKey() { if (_sheet is { } sheet && _total > 0) _walk.Enter(sheet, SelectedPlace, WalkView); }

    private static bool IsDown(VirtualKey key) => InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    protected override void OnKeyDown(KeyRoutedEventArgs args)
    {
        base.OnKeyDown(args);
        if (args.Handled || !ReferenceEquals(args.OriginalSource, this)) return;
        if (args.KeyStatus.IsMenuKeyDown || IsDown(VirtualKey.Control) || IsDown(VirtualKey.LeftWindows) || IsDown(VirtualKey.RightWindows)) return;
        args.Handled = Key(args.Key);
    }

    /// <summary>One key in the grid. False when it had nowhere to go, and keeps its own meaning.</summary>
    internal bool Key(VirtualKey key)
    {
        if (_sheet is not { } sheet || _total == 0) return false;
        StopDrift();
        _card.Pressed(onMark: false);
        if (key == VirtualKey.Escape)
        {
            // It puts the whole name away, and nothing else with the same press.
            if (_fullName.Visibility != Visibility.Visible) return false;
            _nameAway = true;
            PlaceMarks();
            return true;
        }
        GuideKey? step = key switch
        {
            VirtualKey.Left => GuideKey.Left, VirtualKey.Right => GuideKey.Right, VirtualKey.Up => GuideKey.Up, VirtualKey.Down => GuideKey.Down,
            VirtualKey.PageUp => GuideKey.PageUp, VirtualKey.PageDown => GuideKey.PageDown, VirtualKey.Home => GuideKey.Home, VirtualKey.End => GuideKey.End, _ => null,
        };
        if (step is { } way)
        {
            _keyboard = true;
            _nameAway = false;
            if (Take(_walk.Press(way, sheet, WalkView, SelectedPlace, NowMs))) return true;
            PlaceMarks();
            return false;
        }
        if (key is not (VirtualKey.Enter or VirtualKey.Space) || _walk.Enter(sheet, SelectedPlace, WalkView) is not { } active || sheet.RowOf(active.ChannelId) is not { } row) return false;
        _keyboard = true;
        if (active.Stop == GuideStop.Favorite) _context.ToggleFavorite(row.Channel);
        else if (key == VirtualKey.Enter) _context.Watch(row.Channel);
        else
        {
            var time = _layout.TimeAt(Left);
            var station = time.Contains(NowMs) ? NowMs : Math.Clamp(time.FromMs, _model.Frame.MinMs, _model.Frame.MaxMs - 1);
            var cell = active.Stop == GuideStop.Cell ? row.Cells.FirstOrDefault(each => each.Key == active.CellKey) : row.CellAt(station);
            if (cell == null) return true;
            _model.Select(row, cell);
            DetailsAsked?.Invoke();
        }
        PlaceMarks();
        return true;
    }

    /// <summary>Does what a step of the keyboard asks: selects, brings its place on screen, or asks for the time it leads to.</summary>
    private bool Take(GuideStep step)
    {
        if (!step.Taken || _sheet is not { } sheet) return false;
        _model.NoteNavigation();
        var (left, top) = (Left, Top);
        if (step.To is { } to)
        {
            if (sheet.IndexOf(to.ChannelId) is { } row) top = _layout.TopFor(row, top);
            if (to.Stop == GuideStop.Cell && step.Cell is { } cell) left = _layout.LeftFor(cell, left);
            if (step is { Row: { } own, Cell: { } chosen }) _model.Select(own, chosen);
            Say(sheet, to, step.Cell);
        }
        else
        {
            left = _layout.LeftFor(step, left);
            if (step.Look == GuideLook.Row) top = _layout.TopFor(step.LookRow, top);
        }
        if (left != Left || top != Top) MoveView(left, top);
        DrawMarks();
        return true;
    }

    /// <summary>The grid is one control: where the keyboard is inside it is said, not found by focus.</summary>
    private void Say(GuideSheet sheet, GuideActive at, GuideCell? cell)
    {
        if (!_keyboard || FrameworkElementAutomationPeer.FromElement(this) is not { } peer || sheet.RowOf(at.ChannelId) is not { } row) return;
        var name = LiveProgramText.ChannelName(row.Channel);
        var said = at.Stop switch
        {
            GuideStop.Cell when cell != null => _drawing.TextOf(cell).Label(cell.Contains(NowMs)) + ", " + name,
            GuideStop.Favorite when RowOf(at.ChannelId) is { } shape => shape.Header.StarLabel(row.Channel),
            _ => LiveProgramText.WatchLabel(name, _context.IsUnplayable(row.Channel)),
        };
        peer.RaiseNotificationEvent(AutomationNotificationKind.ActionCompleted, AutomationNotificationProcessing.MostRecent, said, "live-guide");
    }

    /// <summary>Where a cell stands in the window, for the card that opens beside it; null once it is out of view.</summary>
    internal Rect? BoundsOf(string channelId, string cellKey)
    {
        if (RowOf(channelId) is not { } row || row.Lane.CellOf(cellKey) is not { } cell || !IsLoaded) return null;
        var (start, end) = (Math.Max(cell.Start, Left), Math.Min(cell.End, Left + _layout.LanesWidth));
        var top = row.Index * _layout.RowHeight + _drawing.Inset - Top + GuideLayout.RulerHeight;
        if (end <= start || top + _drawing.CellHeight < GuideLayout.RulerHeight || top > _viewHeight) return null;
        return _root.TransformToVisual(null).TransformBounds(new(start - Left + _drawing.ColumnWidth, top, end - start, _drawing.CellHeight));
    }

    internal double WindowX(double x) => _root.TransformToVisual(null).TransformPoint(new(x, 0)).X;
}
