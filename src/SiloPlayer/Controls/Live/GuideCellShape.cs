using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using SiloPlayer.Core.Models.Tv;
using SiloPlayer.Core.Services.Tv;
using SiloPlayer.Services;
using Windows.Foundation;
using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace SiloPlayer.Controls.Live;

/// <summary>What the guide's rows are drawn with, one for the grid: where things stand, what they look like, and where the view is.</summary>
internal sealed class GuideDrawing
{
    internal required LiveContext Context { get; init; }
    internal required GuideGridView Grid { get; init; }
    internal GuideLayout Layout { get; set; }
    internal required GuidePaint Paint { get; set; }
    internal GuideSticky? Sticky { get; set; }
    internal AccessibilityService? Readability { get; init; }
    internal double ColumnWidth { get; set; }
    /// <summary>The window has the width of more than a phone.</summary>
    internal bool Wide { get; set; } = true;
    internal bool Compact { get; set; }
    /// <summary>Some channel read has a number: every row keeps the number's place.</summary>
    internal bool Numbered { get; set; }
    internal long NowMs { get; set; }
    /// <summary>Where the lanes are scrolled to, in their own pixels.</summary>
    internal double Left { get; set; }
    /// <summary>The view moves in time, or did a moment ago.</summary>
    internal bool Across { get; set; }
    /// <summary>The time cells are made for.</summary>
    internal GuideSpan Window { get; set; }
    internal string? SelectedKey { get; set; }
    /// <summary>What each cell says, worked out once. Emptied when times are said another way.</summary>
    internal System.Runtime.CompilerServices.ConditionalWeakTable<GuideCell, GuideCellText> Texts { get; set; } = new();

    internal double TextScale => Context.TextScale;
    internal double Inset => GuideLayout.InsetOf(Layout.RowHeight);
    /// <summary>The height of a cell: the row less its line and the air over and under.</summary>
    internal double CellHeight => Layout.RowHeight - 1 - 2 * Inset;

    internal GuideCellText TextOf(GuideCell cell)
    {
        if (!Texts.TryGetValue(cell, out var text)) Texts.Add(cell, text = new(cell, Context.Time));
        return text;
    }

    /// <summary>Text just made takes the viewer's size and weight.</summary>
    internal T Read<T>(T element) where T : UIElement
    {
        if (Readability is { ChangesText: true }) Readability.ApplySavedToNew(element);
        return element;
    }
}

/// <summary>
/// A cell of the guide: a ground with an edge and at most a few texts, reused for others as the guide scrolls. It takes no input
/// and has no handlers: the grid finds what is under the pointer by arithmetic. Its text stays at the start of the view while the
/// cell runs under the channel column, and is chosen by how much of the cell is in view.
/// </summary>
internal sealed class GuideCellShape : Panel
{
    internal const double Pad = 10;
    private const double SmallPad = 4, Gap = 6, StackSize = 28, StackGap = 10;
    /// <summary>What the selected cell's picture and the gap after it take.</summary>
    internal const double PictureWidth = 78, PictureTakes = 88;
    /// <summary>The kind's color goes as far under the cell's own ground as its corners are round, and no further.</summary>
    private const double StripeWidth = 14;
    private const double Hidden = -10_000;

    private readonly GuideDrawing _drawing;
    private readonly Border _edge = new() { BorderThickness = new(1), CornerRadius = new(8) };
    private readonly TextBlock _title = LiveUi.Text(14, FontWeights.SemiBold, lineHeight: 17.5).Foreign();
    private readonly TextBlock _second = LiveUi.Text(12, brush: "SecondaryTextBrush", lineHeight: 16).Tabular().Foreign();
    // Made for the few cells that need them.
    private TextBlock? _small, _plain, _tail;
    private Border? _stripe, _stack;
    private Canvas? _stackIcon;
    private Rectangle? _dash;
    private GuideHatch? _hatch;
    private LiveMarkBadge? _badge;
    private RectangleGeometry? _clip;
    private Rect _titleAt, _secondAt, _tailAt, _badgeAt, _stackAt;
    private GuideCellBody _body = new(GuideCellLines.None);
    private LiveMark _mark;
    private GuideCellPaint _paint;
    private double _shift, _needs, _stuckLeft = double.NaN, _stuckMost;
    private bool _trimmed, _info, _drawn, _parked, _written;
    // The parts of the cell the compositor moves, and those it moves for the place the cell has now: a bit for each.
    private int _moving, _stuck;

    internal GuideCellShape(GuideDrawing drawing)
    {
        _drawing = drawing;
        Children.Add(_edge);
        Children.Add(_title);
        Children.Add(_second);
        drawing.Read(this);
    }

    internal GuideCell? Cell { get; private set; }
    internal GuideRow? Row { get; private set; }
    internal GuideCellText? Text { get; private set; }
    /// <summary>Where the cell starts in the lanes, and how much of them it takes. It is drawn a pixel in on both sides.</summary>
    internal double Start { get; private set; }
    internal double Span { get; private set; }
    internal double DrawnWidth => Math.Max(1, Span - 2);
    internal double End => Start + Span;
    /// <summary>How much of the cell the channel column covers.</summary>
    internal double Shift => _shift;
    internal bool HasPicture => _body.Picture;
    internal bool OnNow { get; private set; }
    internal bool Past { get; private set; }
    internal string Label => Text?.Label(OnNow) ?? "";
    internal GuideCellBody Body => _body;

    /// <summary>Draws a cell. One that brought no news only takes the new object, whose addresses are fresh.</summary>
    internal void Show(GuideRow row, GuideCell cell, bool redraw)
    {
        var layout = _drawing.Layout;
        Park(false);
        var same = !redraw && _drawn && Cell is { } held && (ReferenceEquals(held, cell) || held.DrawsAs(cell)) && Row!.Channel.Color == row.Channel.Color;
        (Row, Cell, _drawn) = (row, cell, true);
        var (start, span) = (layout.X(cell.StartMs), Math.Max(2, layout.X(cell.EndMs) - layout.X(cell.StartMs)));
        var moved = Start != start || Span != span;
        if (moved)
        {
            (Start, Span) = (start, span);
            InvalidateMeasure();
        }
        if (!same) Text = _drawing.TextOf(cell);
        (OnNow, Past) = (cell.Contains(_drawing.NowMs), cell.EndMs <= _drawing.NowMs);
        Fit(force: !same);
        Paint();
    }

    /// <summary>Puts the cell away until it is taken for another.</summary>
    internal void Park(bool parked)
    {
        if (_parked == parked) return;
        _parked = parked;
        this.Show(!parked);
    }

    /// <summary>The clock moved on: true when the program began or ended.</summary>
    internal bool Tick()
    {
        if (Cell is not { } cell) return false;
        var (onNow, past) = (cell.Contains(_drawing.NowMs), cell.EndMs <= _drawing.NowMs);
        if (onNow == OnNow && past == Past) return false;
        (OnNow, Past) = (onNow, past);
        Fit();
        Paint();
        return true;
    }

    /// <summary>What the cell says where the view is. Asked again for each cell as the view moves: it does nothing for most.</summary>
    internal void Fit(bool force = false)
    {
        if (Cell is not { } cell || Text is not { } text) return;
        var left = _drawing.Left;
        var shift = left > Start && left < End ? left - Start : 0;
        // The picture is another element's, over the lanes: none for a cell that is out of view, whose text stays drawn.
        var body = text.At(Span - shift, _drawing.Compact, _drawing.Wide && _drawing.SelectedKey == cell.Key && End > left);
        if (!_drawing.Wide && body.Stack) body = body with { Stack = false };
        var mark = body.Marked ? LiveMarks.Of(cell.Program, OnNow) : LiveMark.None;
        if (!force && body == _body && mark == _mark)
        {
            Stick(left);
            if (shift == _shift) return;
            var room = Span - shift;
            _shift = shift;
            // Whole before and whole now: nothing is laid out for a scroll past it.
            if (_trimmed || room < _needs) InvalidateMeasure();
            return;
        }
        (_body, _mark, _shift) = (body, mark, shift);
        Write(text);
        Stick(left);
        InvalidateMeasure();
    }

    /// <summary>
    /// Hands the cell's texts to the compositor when the column can come over it before it is looked at again: soon while the view
    /// moves in time. Each costs a little, and few cells are ever cut: the others are left alone.
    /// </summary>
    private void Stick(double left)
    {
        var most = Math.Max(0, Span - 44);
        var room = _drawing.Across ? GuideLayout.Overscan : GuideLayout.Step + 80;
        if (_drawing.Sticky is not { } sticky || most <= 0 || Start > left + room || End < left - room)
        {
            // Taken for another program, it does not keep the last one's place in the view.
            if (_stuckLeft != Start) Unstick();
            return;
        }
        var again = _stuckLeft != Start || _stuckMost != most;
        // Written anew, other parts of it can be shown.
        if (!again && !_written) return;
        _written = false;
        if (again) (_stuckLeft, _stuckMost, _stuck) = (Start, most, 0);
        for (var at = 0; at < PartCount; at++)
        {
            if ((_stuck & 1 << at) != 0 || PartAt(at) is not { Visibility: Visibility.Visible } part) continue;
            sticky.ToStart(part, Start, most);
            _stuck |= 1 << at;
            _moving |= 1 << at;
        }
        // Its text can run past its end until it is cut to what is in view: it is not seen over the next cell.
        if (_clip == null) Clip = _clip = new();
        if (again) InvalidateMeasure();
    }

    /// <summary>The elements that stay in view while the cell runs under the column.</summary>
    private const int PartCount = 7;
    private UIElement? PartAt(int at) => at switch { 0 => _title, 1 => _second, 2 => _small, 3 => _plain, 4 => _tail, 5 => _badge, _ => _stack };

    /// <summary>The compositor's animations start anew: the scroller they follow is another one.</summary>
    internal void Unstick()
    {
        if (double.IsNaN(_stuckLeft)) return;
        for (var at = 0; at < PartCount; at++) if ((_moving & 1 << at) != 0) GuideSticky.Release(PartAt(at)!);
        (_stuckLeft, _stuck, _moving) = (double.NaN, 0, 0);
        Clip = _clip = null;
    }

    private T Add<T>(T element) where T : UIElement
    {
        Children.Add(_drawing.Read(element));
        return element;
    }

    private void Write(GuideCellText text)
    {
        _written = true;
        var plain = _body.Lines == GuideCellLines.One && text.Kind == GuideCellKind.Unlisted;
        var small = _body.Lines == GuideCellLines.Small;
        var titled = _body.Lines is GuideCellLines.One or GuideCellLines.Two && !plain;
        _title.Show(titled);
        if (titled) _title.Set(_body.Title);
        if (small)
        {
            if (_small == null)
            {
                _small = Add(LiveUi.Text(12, FontWeights.SemiBold, lineHeight: 15, lines: 2).Foreign());
                if (_paint.Ink != null) _small.Foreground = _paint.Ink;
            }
            var lines = _drawing.Compact ? 1 : 2;
            if (_small.MaxLines != lines) (_small.MaxLines, _small.TextWrapping) = (lines, lines == 1 ? TextWrapping.NoWrap : TextWrapping.Wrap);
            _small.Set(_body.Title);
        }
        _small?.Show(small);
        if (plain) (_plain ??= Add(LiveUi.Text(14, brush: "SecondaryTextBrush", lineHeight: 17.5))).Set(_body.Title);
        _plain?.Show(plain);

        _second.Show(titled && _body.Second.Length > 0);
        if (_body.Second.Length > 0) _second.Set(_body.Second);
        // In one line an episode's name follows its number, with the dot between them. It is read from left to right like the row,
        // in every language: times in Arabic would take the dot to their other end.
        var tail = !titled ? "" : _body.Lines == GuideCellLines.One && _body.Second.Length > 0 && _body.Tail.Length > 0 ? LiveProgramText.Separator + _body.Tail : _body.Tail;
        if (tail.Length > 0) (_tail ??= Add(LiveUi.Text(12, brush: "SecondaryTextBrush", lineHeight: 16).Tabular())).Set(tail);
        _tail?.Show(tail.Length > 0);
        if (_mark != LiveMark.None) _badge ??= Add(new LiveMarkBadge());
        _badge?.Show(_mark);
        if (_body.Stack && _stack == null)
        {
            _stackIcon = LiveIcon.Create("layers", 16);
            (_stackIcon.HorizontalAlignment, _stackIcon.VerticalAlignment) = (HorizontalAlignment.Center, VerticalAlignment.Center);
            _stack = Add(new Border { Width = StackSize, Height = StackSize, CornerRadius = new(6), Child = _stackIcon });
        }
        _stack?.Show(_body.Stack);
        PaintStack();
    }

    private void PaintStack()
    {
        if (!_body.Stack || _stack == null || Row == null) return;
        var (ground, mark) = _drawing.Paint.Stack(Row.Channel);
        if (!ReferenceEquals(_stack.Background, ground)) _stack.Background = ground;
        LiveIcon.Paint(_stackIcon!, mark, false);
    }

    /// <summary>The ground, the edge and the color of the text.</summary>
    internal void Paint(bool hovered = false)
    {
        if (Cell is not { } cell || Row is not { } row) return;
        var paint = _drawing.Paint.Of(cell, row.Channel, OnNow, Past, _drawing.SelectedKey == cell.Key, hovered);
        if (_info != (hovered && cell.Kind is GuideCellKind.Program or GuideCellKind.Block))
        {
            // The mark that opens the card stands over the end of the second line.
            _info = !_info;
            InvalidateMeasure();
        }
        PaintStack();
        if (paint == _paint) return;
        var before = _paint;
        _paint = paint;
        if (!ReferenceEquals(_edge.Background, paint.Fill)) _edge.Background = paint.Fill;
        if (!ReferenceEquals(_title.Foreground, paint.Ink)) _title.Foreground = paint.Ink;
        if (_small != null && !ReferenceEquals(_small.Foreground, paint.Ink)) _small.Foreground = paint.Ink;
        var edge = paint.Dashed ? null : paint.Edge;
        if (!ReferenceEquals(_edge.BorderBrush, edge)) _edge.BorderBrush = edge;
        if (paint.Stripe != null)
        {
            // The kind's color is a ground under the cell's own, which starts three pixels in: the stripe so follows the corners.
            if (_stripe == null) Children.Insert(0, _stripe = new Border { CornerRadius = new(8, 0, 0, 8) });
            if (!ReferenceEquals(_stripe.Background, paint.Stripe)) _stripe.Background = paint.Stripe;
        }
        if (before.Stripe == null != (paint.Stripe == null) || !_striped.HasValue)
        {
            _striped = paint.Stripe != null;
            _stripe?.Show(_striped.Value);
            _edge.CornerRadius = _striped.Value ? new(5, 8, 8, 5) : new(8);
            InvalidateMeasure();
        }
        if (paint.Dashed)
        {
            if (_dash == null) Children.Add(_dash = new Rectangle { RadiusX = 8, RadiusY = 8, StrokeThickness = 1, StrokeDashArray = [3, 3] });
            _dash.Stroke = paint.Edge;
        }
        _dash?.Show(paint.Dashed);
        if (paint.Hatched && _hatch == null) Children.Insert(Children.IndexOf(_edge) + 1, _hatch = new GuideHatch());
        _hatch?.Show(paint.Hatched);
        if (before.Hatched != paint.Hatched || before.Dashed != paint.Dashed) InvalidateMeasure();
    }

    private bool? _striped;

    protected override Size MeasureOverride(Size available)
    {
        var (width, height) = (available.Width, available.Height);
        var ground = _striped == true ? Math.Max(0, width - 3) : width;
        if (_clip != null) _clip.Rect = new(0, 0, width, height);
        _edge.Measure(new(ground, height));
        _stripe?.Measure(new(Math.Min(width, StripeWidth), height));
        _dash?.Measure(available);
        if (_hatch is { Visibility: Visibility.Visible } hatch)
        {
            hatch.Cover(width, height, _drawing.Layout.X(_drawing.Window.FromMs) - Start, _drawing.Layout.X(_drawing.Window.ToMs) - Start);
            hatch.Measure(available);
        }
        (_trimmed, _needs) = (false, 0);
        switch (_body.Lines)
        {
            case GuideCellLines.Small:
                _needs = Limit(_small!, Math.Max(0, width - _shift - 2 * SmallPad), height) + 2 * SmallPad + 2;
                break;
            case GuideCellLines.One when _plain is { Visibility: Visibility.Visible }:
                _needs = Limit(_plain, Math.Max(0, width - _shift - 2 * Pad), height) + 2 * Pad + 2;
                break;
            case GuideCellLines.One or GuideCellLines.Two:
                MeasureLines(width, height);
                break;
        }
        return available;
    }

    /// <summary>Measures a text for some room, and notes whether it had enough.</summary>
    private double Limit(TextBlock text, double room, double height)
    {
        text.Measure(new(room, height));
        var width = Math.Min(room, text.DesiredSize.Width);
        // Text that fills its room may have been cut there.
        if (width >= room - 1) _trimmed = true;
        return width;
    }

    private static readonly Size Whole = new(double.PositiveInfinity, double.PositiveInfinity);

    private void MeasureLines(double width, double height)
    {
        var x = Pad;
        var room = Math.Max(0, width - _shift - 2 * Pad);
        if (_body.Picture) (x, room) = (x + PictureTakes, Math.Max(0, room - PictureTakes));
        if (_body.Stack)
        {
            _stack!.Measure(Whole);
            _stackAt = new(x, (height - StackSize) / 2, StackSize, StackSize);
            (x, room) = (x + StackSize + StackGap, Math.Max(0, room - StackSize - StackGap));
        }
        var badge = 0d;
        if (_mark != LiveMark.None)
        {
            _badge!.Measure(Whole);
            badge = _badge.DesiredSize.Width;
        }
        var title = Limit(_title, Math.Max(0, room - (badge > 0 ? badge + Gap : 0)), height);
        var line = _title.DesiredSize.Height;
        var used = title + (badge > 0 ? badge + Gap : 0);
        var hasSecond = _second.Visibility == Visibility.Visible;
        var hasTail = _tail is { Visibility: Visibility.Visible };
        var info = _info && Span - _shift >= 108;
        (_secondAt, _tailAt) = (new(0, Hidden, 0, 0), new(0, Hidden, 0, 0));
        double top;
        if (_body.Lines == GuideCellLines.Two && hasSecond)
        {
            var second = info ? Math.Max(0, room - 16) : room;
            var tail = 0d;
            if (hasTail)
            {
                _tail!.Measure(Whole);
                tail = _tail.DesiredSize.Width;
            }
            double said;
            // An episode gives way to the times after it. Times are kept whole, and the rating after them goes where it does not fit.
            if (Text!.Episode.Length > 0) said = Limit(_second, Math.Max(0, second - tail), height);
            else
            {
                said = Limit(_second, second, height);
                if (tail > 0 && said + tail > second) (tail, _trimmed) = (0, true);
            }
            var under = _second.DesiredSize.Height;
            top = (height - line - 2 - under) / 2;
            _secondAt = new(x, top + line + 2, said, under);
            if (tail > 0) _tailAt = new(x + said, top + line + 2, tail, under);
            used = Math.Max(used, said + tail + (info ? 16 : 0));
        }
        else
        {
            top = (height - line) / 2;
            // One line: the episode has only what the title leaves. Its number is whole or not there, and its name is there when
            // a useful part of it is.
            if (hasSecond || hasTail)
            {
                var left = room - used - 8 - (info ? 22 : 0);
                var at = x + used + 8;
                var code = 0d;
                if (hasSecond)
                {
                    _second.Measure(Whole);
                    code = _second.DesiredSize.Width;
                    if (code <= left) _secondAt = new(at, (height - _second.DesiredSize.Height) / 2, code, _second.DesiredSize.Height);
                    else (left, _trimmed) = (0, true);
                }
                if (hasTail)
                {
                    var floor = (GuideCellText.NameFloor(_body.Tail) + (hasSecond ? 3 : 0)) * 7 * _drawing.TextScale;
                    var name = Limit(_tail!, Math.Max(0, left - code), height);
                    if (left - code >= Math.Min(floor, _tail!.DesiredSize.Width) && name > 0) _tailAt = new(at + code, (height - _tail.DesiredSize.Height) / 2, name, _tail.DesiredSize.Height);
                    else _trimmed = true;
                    code += name;
                }
                used += 8 + code;
            }
        }
        _titleAt = new(x, top, title, line);
        if (badge > 0) _badgeAt = new(x + title + Gap, top + (line - _badge!.DesiredSize.Height) / 2, badge, _badge.DesiredSize.Height);
        _needs = x + used + Pad + 2;
    }

    protected override Size ArrangeOverride(Size size)
    {
        var stripe = _striped == true ? 3 : 0;
        _edge.Arrange(new(stripe, 0, Math.Max(0, size.Width - stripe), size.Height));
        _stripe?.Arrange(new(0, 0, Math.Min(size.Width, StripeWidth), size.Height));
        _dash?.Arrange(new(0, 0, size.Width, size.Height));
        _hatch?.Arrange(new(0, 0, size.Width, size.Height));
        if (_small is { Visibility: Visibility.Visible }) _small.Arrange(new(SmallPad, (size.Height - _small.DesiredSize.Height) / 2, _small.DesiredSize.Width, _small.DesiredSize.Height));
        if (_plain is { Visibility: Visibility.Visible }) _plain.Arrange(new(Pad, (size.Height - _plain.DesiredSize.Height) / 2, _plain.DesiredSize.Width, _plain.DesiredSize.Height));
        if (_title.Visibility == Visibility.Visible) _title.Arrange(_titleAt);
        if (_second.Visibility == Visibility.Visible) _second.Arrange(_secondAt);
        if (_tail is { Visibility: Visibility.Visible }) _tail.Arrange(_tailAt);
        if (_badge is { Visibility: Visibility.Visible }) _badge.Arrange(_badgeAt);
        if (_stack is { Visibility: Visibility.Visible }) _stack.Arrange(_stackAt);
        return size;
    }

    /// <summary>The view's window moved: the hatch covers only what is near the screen.</summary>
    internal void MoveHatch() { if (_hatch is { Visibility: Visibility.Visible }) InvalidateMeasure(); }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(GuideCellShape owner) : FrameworkElementAutomationPeer(owner), IInvokeProvider, ISelectionItemProvider
    {
        private GuideCellShape Shape => (GuideCellShape)Owner;
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.DataItem;
        protected override string GetClassNameCore() => nameof(GuideCellShape);
        protected override string GetNameCore() => Shape.Label;
        protected override IList<AutomationPeer> GetChildrenCore() => [];
        protected override object GetPatternCore(PatternInterface pattern) => pattern is PatternInterface.Invoke or PatternInterface.SelectionItem ? this : base.GetPatternCore(pattern);
        public void Invoke() => Select();
        public void Select() { if (Shape is { Row: { } row, Cell: { } cell }) Shape._drawing.Grid.Pick(row, cell); }
        public void AddToSelection() => Select();
        public void RemoveFromSelection() { }
        public bool IsSelected => Shape.Cell != null && Shape._drawing.SelectedKey == Shape.Cell.Key;
        public IRawElementProviderSimple? SelectionContainer => FrameworkElementAutomationPeer.FromElement(Shape._drawing.Grid) is { } grid ? ProviderFromPeer(grid) : null;
    }
}

/// <summary>
/// The slanted lines over time with nothing scheduled: a line every eight pixels along the slant. Such time can be days wide, so the
/// lines cover what is near the screen and are laid on again, in step with themselves, as the view moves on.
/// </summary>
internal sealed class GuideHatch : Canvas
{
    private const double Apart = 11.3137, Room = 240;
    private readonly Path _lines;
    private readonly RectangleGeometry _clip = new();
    private double _drawnWidth, _drawnHeight;

    internal GuideHatch()
    {
        _lines = WebUiIcon.CreatePath("M0 0");
        (_lines.Stroke, _lines.StrokeThickness) = (LiveUi.Resource("BorderBrush"), 1);
        Children.Add(_lines);
        Clip = _clip;
    }

    /// <param name="from">Where the lines must start and end, in the cell's own pixels.</param>
    internal void Cover(double width, double height, double from, double to)
    {
        var start = Math.Max(0, Math.Floor(from / Apart) * Apart);
        var end = Math.Min(width, to);
        var needed = Math.Max(0, end - start);
        if (needed > _drawnWidth || height != _drawnHeight)
        {
            // Some more than asked for: the next cells it is laid over need no other.
            (_drawnWidth, _drawnHeight) = (needed + Room, height);
            var data = new System.Text.StringBuilder();
            for (var x = Apart; x < _drawnWidth + height; x += Apart) data.Append(FormattableString.Invariant($"M{x:0.##} 0L{x - height:0.##} {height:0.##}"));
            _lines.Data = (Geometry)Microsoft.UI.Xaml.Markup.XamlBindingHelper.ConvertValue(typeof(Geometry), data.ToString());
        }
        if (GetLeft(_lines) != start) SetLeft(_lines, start);
        // Just inside the edge, whose corners are round.
        _clip.Rect = new(1.5, 1.5, Math.Max(0, width - 3), Math.Max(0, height - 3));
    }
}
