using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using SiloPlayer.Controls.Live;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Core.Services.Tv;
using Windows.Foundation;
using Windows.System;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Text = SiloPlayer.Core.Services.Admin.AdminTvScheduleText;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// The next 24 hours of a channel as one guide row (WebUI <c>GuideLane</c> of <c>ChannelPreviewPane.tsx</c>): the channel, a ruler of hours with a mark at
/// now, and a cell per program, drawn as the viewer's guide draws it. One cell is picked at a time, with a press or the arrow keys, and what it says is
/// under the row.
/// <para>
/// A row can hold 1,500 programs. Only the cells in view and a screen on each side are made, and made again for others as the row scrolls. They take no
/// input of their own: what is under the pointer is found by where it stands.
/// </para>
/// </summary>
internal sealed class AdminTvPreviewLaneView : StackPanel
{
    private const int Many = 300;
    // What is made ahead of the scroll takes no more of a turn than this.
    private const double BudgetMs = 4;
    private const double Inset = 5, ColumnWidth = 224, PhoneColumnWidth = 96;
    /// <summary>The row, the gap and the line under it: the preview keeps this room whatever it shows.</summary>
    internal const double RowHeight = AdminTvPreviewLane.RulerHeight + AdminTvPreviewLane.Height + 2;
    internal static double HeightAt(double window) => RowHeight + 8 + LineHeightAt(window);
    // On a narrow window what is picked can stand on two lines.
    private static double LineHeightAt(double window) => window >= AdminTvScheduleUi.Wide ? 20 : 34;

    private readonly ColumnDefinition _column = new() { Width = new(ColumnWidth) };
    private readonly TextBlock _number = Kit.Text("", wrap: false).Tabular();
    private readonly AdminTvChannelTile _tile;
    private readonly TextBlock _name = Kit.Text("").Foreign();
    private readonly Grid _place = new() { ColumnSpacing = 8 };
    private readonly ScrollViewer _scroll;
    private readonly Canvas _ruler = new() { Height = AdminTvPreviewLane.RulerHeight - 1 };
    private readonly Canvas _cells = new() { Height = AdminTvPreviewLane.Height, Background = Kit.Clear };
    private readonly UserControl _row;
    private readonly Border _ring = Kit.Decorative(new Border
    {
        BorderThickness = new(2), CornerRadius = new(10), BorderBrush = Kit.Ink, Height = AdminTvPreviewLane.Height - 2 * Inset + 4, IsHitTestVisible = false, Visibility = Visibility.Collapsed,
    });
    private readonly TextBlock _heading = Kit.Text("", 12).Foreign(), _facts = Kit.Text("", 12, muted: true).Tabular(), _airtime = Kit.Text("", 12, muted: true).Foreign();
    private readonly LogsWrapPanel _picked = new() { Spacing = 12, RowSpacing = 2 };
    private readonly TextBlock _spoken = Kit.Polite(new TextBlock { Width = 1, Height = 1, Opacity = 0, IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top });
    private readonly Button _previous, _next;
    private readonly Grid _line;

    private readonly Dictionary<int, AdminTvPreviewCellView> _shown = [];
    private readonly Stack<AdminTvPreviewCellView> _free = [];
    private AdminTvPreviewLane? _lane;
    private AdminTvPreviewPaint _paint = new(null, "");
    private string? _key;
    private int _hovered = -1;
    private (int First, int End) _range;
    private bool _filling;

    /// <summary>The cells made now, for the fixture.</summary>
    internal int CellsMade => _shown.Count;
    internal ScrollViewer Scroller => _scroll;
    /// <summary>A phone's cells show no mark.</summary>
    internal bool IsPhone { get; private set; }
    internal Control Row => _row;

    internal AdminTvPreviewLaneView(Func<AdminTvLogos?> logos)
    {
        Spacing = 8;
        _number.FontWeight = FontWeights.Bold;
        _number.MinWidth = 40;
        _number.TextAlignment = TextAlignment.Right;
        _number.FlowDirection = FlowDirection.LeftToRight;
        _tile = new(36, 36, 8, 12, logos) { VerticalAlignment = VerticalAlignment.Center };
        _name.FontWeight = FontWeights.SemiBold;
        _name.LineHeight = 17.5;
        _name.MaxLines = 2;
        _name.TextTrimming = TextTrimming.CharacterEllipsis;
        foreach (var width in new[] { GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star) }) _place.ColumnDefinitions.Add(new() { Width = width });
        _place.Children.Add(_number);
        Grid.SetColumn(_tile, 1);
        _place.Children.Add(_tile);
        Grid.SetColumn(_name, 2);
        _place.Children.Add(_name);
        // The channel as the guide's first column has it.
        var column = new Border
        {
            BorderBrush = Kit.Line, BorderThickness = new(0, 0, 1, 0),
            Child = new StackPanel
            {
                Children =
                {
                    new Border { Height = AdminTvPreviewLane.RulerHeight, BorderBrush = Kit.Line, BorderThickness = new(0, 0, 0, 1) },
                    new Border { Height = AdminTvPreviewLane.Height, Child = _place },
                },
            },
        };

        _cells.Children.Add(_ring);
        Canvas.SetTop(_ring, Inset - 2);
        Canvas.SetZIndex(_ring, 1);
        _row = Kit.Named(new UserControl { Content = _cells, IsTabStop = true, UseSystemFocusVisuals = false }, "TvPreviewLane", Text.T("builder.preview.laneLabel"));
        AutomationProperties.SetAutomationControlType(_row, AutomationControlType.List);
        _row.KeyDown += OnKeyDown;
        // The arrow keys start at what is on.
        _row.GotFocus += (_, _) => { if (_key == null && _row.FocusState == FocusState.Keyboard) Pick(At); };
        _cells.Tapped += (_, args) =>
        {
            var at = Find(args.GetPosition(_cells));
            _row.Focus(FocusState.Pointer);
            Pick(at);
        };
        _cells.PointerMoved += (_, args) => Hover(args.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Touch ? -1 : Find(args.GetCurrentPoint(_cells).Position));
        _cells.PointerExited += (_, _) => Hover(-1);
        _scroll = new ScrollViewer
        {
            Content = new StackPanel { Children = { new Border { Child = _ruler, BorderBrush = Kit.Line, BorderThickness = new(0, 0, 0, 1) }, _row } },
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollMode = ScrollMode.Enabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollMode = ScrollMode.Disabled,
            // Hours run from left to right in every language, as in the guide.
            FlowDirection = FlowDirection.LeftToRight, IsTabStop = false, HorizontalContentAlignment = HorizontalAlignment.Left,
        };
        Grid.SetColumn(_scroll, 1);
        _scroll.ViewChanged += (_, _) => Realize();
        _scroll.SizeChanged += (_, _) => Realize();

        var row = new Grid { Height = RowHeight - 2, Children = { column, _scroll } };
        row.ColumnDefinitions.Add(_column);
        row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        Children.Add(new Border { Child = row, Background = Ui.Brush("CardBackgroundBrush"), BorderBrush = Kit.Line, BorderThickness = new(1), CornerRadius = new(Kit.RadiusXl) });

        _heading.FontWeight = FontWeights.SemiBold;
        // A long title is cut and not wrapped: the panels under the row stay where they are from one program to the next.
        (_heading.TextWrapping, _heading.TextTrimming) = (TextWrapping.NoWrap, TextTrimming.CharacterEllipsis);
        _picked.Children.Add(_heading);
        _picked.Children.Add(_facts);
        _picked.VerticalAlignment = _airtime.VerticalAlignment = VerticalAlignment.Center;
        _previous = Kit.IconAction("chevron-left", Text.T("builder.preview.previous"), "TvPreviewPrevious");
        _previous.Click += (_, _) => Pick(At - 1);
        _next = Kit.IconAction("chevron-right", Text.T("builder.preview.next"), "TvPreviewNext");
        _next.Click += (_, _) => Pick(IndexOfPicked < 0 ? At : At + 1);
        _line = new Grid { ColumnSpacing = 4, Children = { new Grid { Margin = new(4, 0, 4, 0), Children = { Kit.Decorative(_picked), Kit.Decorative(_airtime), _spoken } }, _previous, _next } };
        _line.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        _line.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        _line.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        Grid.SetColumn(_previous, 1);
        Grid.SetColumn(_next, 2);
        Children.Add(Kit.Named(_line, "TvPreviewDetail"));
        Fit(AdminTvScheduleUi.Wide);
    }

    internal void Fit(double window)
    {
        var phone = window < AdminTvScheduleUi.Small;
        _column.Width = new(phone ? PhoneColumnWidth : ColumnWidth);
        _place.Margin = new(phone ? 8 : 12, 0, phone ? 8 : 12, 0);
        _number.MinWidth = phone ? 0 : 40;
        _tile.Resize(phone ? 40 : 36, 36);
        Kit.Show(_name, !phone);
        var wide = window >= AdminTvScheduleUi.Wide;
        _line.MinHeight = LineHeightAt(window);
        // To touch, a short program is too narrow a target: these reach each in turn.
        Kit.Show(_previous, !wide);
        Kit.Show(_next, !wide);
        (_airtime.TextWrapping, _airtime.TextTrimming, _airtime.MaxLines) = (wide ? TextWrapping.NoWrap : TextWrapping.Wrap, TextTrimming.CharacterEllipsis, wide ? 1 : 2);
        if (IsPhone == phone) return;
        IsPhone = phone;
        Redraw();
    }

    internal void ShowChannel(AdminTvScheduleChannel channel)
    {
        Kit.SetText(_number, channel.Number);
        Kit.Show(_number, channel.Number.Length > 0);
        Kit.SetText(_name, channel.Name);
        _tile.Show(new AdminTvListChannel { Name = channel.Name, Color = channel.Color, LogoUrl = channel.LogoUrl });
        if (_paint.IsFor(channel.Color, channel.ProgramKind)) return;
        _paint = new(channel.Color, channel.ProgramKind);
        Redraw();
    }

    /// <param name="airtime">Who takes the most airtime, said while no program is picked.</param>
    internal void Show(AdminTvPreviewLane lane, string airtime)
    {
        Kit.SetText(_airtime, airtime);
        if (!ReferenceEquals(lane, _lane))
        {
            _lane = lane;
            _cells.Width = _ruler.Width = lane.Width;
            DrawRuler(lane);
            // The row stays where it was scrolled to: what is in view is drawn again in its place.
            Redraw();
        }
        DrawPicked();
    }

    private void DrawRuler(AdminTvPreviewLane lane)
    {
        _ruler.Children.Clear();
        foreach (var hour in lane.Hours)
        {
            var text = Kit.Text(hour.Text, 12, muted: !hour.IsDay, wrap: false, medium: true).Tabular();
            var mark = new Border { Height = _ruler.Height, BorderBrush = Kit.Line, BorderThickness = new(1, 0, 0, 0), Padding = new(8, 0, 0, 0), Child = hour.IsCovered ? null : text };
            Canvas.SetLeft(mark, hour.Left);
            _ruler.Children.Add(mark);
        }
        var now = Kit.Text(lane.Now, 11, wrap: false).Tabular();
        now.FontWeight = FontWeights.SemiBold;
        now.Foreground = Ui.Brush("DestructiveForegroundBrush");
        now.LineHeight = 16;
        var pill = new Border { Child = now, Background = Ui.Brush("DestructiveFillBrush"), CornerRadius = new(10), Height = 20, Padding = new(8, 1, 8, 1) };
        Canvas.SetLeft(pill, 4);
        Canvas.SetTop(pill, (_ruler.Height - 20) / 2);
        _ruler.Children.Add(pill);
        Kit.Decorative(_ruler);
    }

    // --- The cells ----------------------------------------------------------------------------------------------------

    private void Redraw()
    {
        // Those on screen are drawn over, and only what is left is taken away.
        foreach (var cell in _shown.Values) _free.Push(cell);
        _shown.Clear();
        _hovered = -1;
        Realize();
        foreach (var cell in _free) Kit.Show(cell, false);
    }

    /// <summary>Makes the cells in view, lets go of those that are far from it, and leaves a screen on each side for when there is time.</summary>
    private void Realize()
    {
        var view = _scroll.ViewportWidth;
        if (_lane is not { } lane || view <= 0) return;
        var from = _scroll.HorizontalOffset;
        var range = lane.Within(from - view, from + 2 * view);
        // A day of clips has hundreds in a screen: less is made ahead of it.
        if (range.End - range.First > Many) range = lane.Within(from - view / 4, from + 1.25 * view);
        foreach (var gone in _shown.Keys.Where(at => at < range.First || at >= range.End).ToArray())
        {
            Kit.Show(_shown[gone], false);
            _free.Push(_shown[gone]);
            _shown.Remove(gone);
        }
        _range = range;
        var (first, end) = lane.Within(from, from + view);
        for (var at = first; at < end; at++) Make(lane, at);
        if (!_filling && _shown.Count < range.End - range.First) _filling = DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, Fill);
    }

    private void Fill()
    {
        _filling = false;
        if (_lane is not { } lane) return;
        var began = System.Diagnostics.Stopwatch.GetTimestamp();
        for (var at = _range.First; at < Math.Min(_range.End, lane.Cells.Count); at++)
        {
            Make(lane, at);
            if (System.Diagnostics.Stopwatch.GetElapsedTime(began).TotalMilliseconds < BudgetMs) continue;
            _filling = DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, Fill);
            return;
        }
    }

    private void Make(AdminTvPreviewLane lane, int at)
    {
        if (_shown.ContainsKey(at)) return;
        if (!_free.TryPop(out var cell))
        {
            cell = new(this);
            Canvas.SetTop(cell, Inset);
            _cells.Children.Add(cell);
        }
        var place = lane.Cells[at];
        Canvas.SetLeft(cell, place.Left + 1);
        cell.Show(lane, at, Math.Max(2, place.Width - 2), AdminTvPreviewLane.Height - 2 * Inset);
        cell.Paint(_paint.Of(lane, at, hovered: false));
        Kit.Show(cell, true);
        _shown[at] = cell;
    }

    private int Find(Point point)
    {
        if (_lane is not { } lane || point.Y < Inset || point.Y > AdminTvPreviewLane.Height - Inset) return -1;
        var (first, end) = lane.Within(point.X, point.X + .5);
        return first < end ? first : -1;
    }

    private void Hover(int at)
    {
        if (at == _hovered || _lane is not { } lane) return;
        foreach (var index in new[] { _hovered, at })
            if (_shown.TryGetValue(index, out var cell)) cell.Paint(_paint.Of(lane, index, hovered: index == at));
        _hovered = at;
        ProtectedCursor = at < 0 ? null : Hand;
    }

    private static readonly Microsoft.UI.Input.InputCursor Hand = Microsoft.UI.Input.InputSystemCursor.Create(Microsoft.UI.Input.InputSystemCursorShape.Hand);

    // --- The one that is picked -----------------------------------------------------------------------------------------

    private int IndexOfPicked => _lane?.IndexOf(_key) ?? -1;
    /// <summary>Where the arrow keys go on from: the picked cell, or what is on.</summary>
    private int At => Math.Max(0, IndexOfPicked);

    internal bool IsPicked(int at) => at >= 0 && at == IndexOfPicked;

    internal void Pick(int at)
    {
        if (_lane is not { } lane || at < 0 || at >= lane.Cells.Count) return;
        var before = IndexOfPicked;
        _key = lane.Cells[at].Key;
        Reveal(lane.Cells[at]);
        DrawPicked();
        if (before != at && _shown.TryGetValue(at, out var cell)) cell.Report();
    }

    /// <summary>Scrolls no further than the cell needs (CSS <c>inline: nearest</c>).</summary>
    private void Reveal(AdminTvPreviewCell cell)
    {
        var (from, view) = (_scroll.HorizontalOffset, _scroll.ViewportWidth);
        if (view <= 0) return;
        var (left, right) = (cell.Left, cell.Left + cell.Width);
        var to = left < from && right > from + view ? from
            : cell.Width > view ? left < from ? right - view : left > from ? left : from
            : left < from ? left : right > from + view ? right - view : from;
        if (Math.Abs(to - from) > .5) _scroll.ChangeView(to, null, null, disableAnimation: true);
    }

    private void DrawPicked()
    {
        if (_lane is not { } lane) return;
        var at = IndexOfPicked;
        Kit.Show(_ring, at >= 0);
        Kit.Show(_picked, at >= 0);
        Kit.Show(_airtime, at < 0);
        _previous.IsEnabled = At > 0;
        _next.IsEnabled = At < lane.Cells.Count - 1;
        if (at < 0)
        {
            Controls.AdminSettingsUi.UpdateLiveText(_spoken, _airtime.Text);
            AutomationProperties.SetItemStatus(_row, "");
            return;
        }
        var (cell, text) = (lane.Cells[at], lane.TextOf(at));
        Canvas.SetLeft(_ring, cell.Left - 1);
        _ring.Width = Math.Max(2, cell.Width - 2) + 4;
        Kit.SetText(_heading, text.Heading);
        Kit.SetTip(_heading, text.Heading);
        Kit.SetText(_facts, text.Facts);
        Controls.AdminSettingsUi.UpdateLiveText(_spoken, text.Heading + ", " + text.Facts);
        AutomationProperties.SetItemStatus(_row, text.Label);
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (_lane is not { } lane) return;
        var next = args.Key switch { VirtualKey.Right => At + 1, VirtualKey.Left => At - 1, VirtualKey.Home => 0, VirtualKey.End => lane.Cells.Count - 1, _ => -1 };
        if (args.Key is not (VirtualKey.Right or VirtualKey.Left or VirtualKey.Home or VirtualKey.End)) return;
        args.Handled = true;
        Pick(next);
    }
}

/// <summary>What a cell of the preview's row is painted with.</summary>
/// <param name="Stripe">The color of its kind along its start; null for none.</param>
internal readonly record struct AdminTvPreviewCellPaint(Brush Fill, Brush Edge, Brush? Stripe, Brush MarkGround, Brush Mark, bool IsDashed);

/// <summary>How the cells look (WebUI <c>guideCellClass.ts</c>, colored by type): by what is in them, what kind of program it is, and whether it is on now.</summary>
internal sealed class AdminTvPreviewPaint(string? color, string kind)
{
    private readonly Dictionary<(bool Block, string? Kind, bool Now, bool Hovered), AdminTvPreviewCellPaint> _made = [];
    private readonly ChannelColors.Shade? _channel = ChannelColors.Of(color);
    private readonly uint _card = Rgb("CardBackgroundBrush"), _surface = Rgb("SurfaceBrush"), _border = Rgb("BorderBrush"), _muted = Rgb("SecondaryTextBrush");

    internal bool IsFor(string? otherColor, string otherKind) => color == otherColor && kind == otherKind;

    internal AdminTvPreviewCellPaint Of(AdminTvPreviewLane lane, int at, bool hovered)
    {
        // The row starts at now: its first cell is what is on.
        var look = (lane.Cells[at].IsBlock, lane.KindOf(at, kind), at == 0, hovered);
        return _made.TryGetValue(look, out var paint) ? paint : _made[look] = Make(look.IsBlock, ChannelColors.OfKind(look.Item2), look.Item3, hovered);
    }

    private AdminTvPreviewCellPaint Make(bool block, ChannelColors.Shade? type, bool now, bool hovered)
    {
        var (accent, tile) = (_channel?.Accent, _channel?.Tile ?? _muted);
        // A run of short programs has the channel's color, faintly, inside a dashed edge.
        Brush edge = block ? LiveUi.Solid(Mix(accent ?? _muted, _border, .6)) : now ? LiveUi.Solid(accent ?? Rgb("AccentBrush"), 153) : LiveUi.Resource("BorderBrush");
        var fill = type is { } shade ? LiveUi.Solid(Mix(shade.Tile, _surface, (now ? .28 : .16) + (!hovered ? 0 : now ? .06 : .08)))
            : block ? LiveUi.Solid(Mix(tile, _card, hovered ? .20 : .13)) : LiveUi.Resource(now ? "SurfaceRaisedBrush" : hovered ? "SurfaceHoverBrush" : "SurfaceBrush");
        return new(fill, edge, type is { } stripe ? LiveUi.Solid(stripe.Accent) : null, LiveUi.Solid(tile, 77), LiveUi.Solid(accent ?? _muted), block);
    }

    private static uint Rgb(string resource)
    {
        var shade = ((SolidColorBrush)LiveUi.Resource(resource)).Color;
        return (uint)(shade.R << 16 | shade.G << 8 | shade.B);
    }

    /// <summary><c>color-mix(in srgb, a share, b)</c>.</summary>
    private static uint Mix(uint a, uint b, double share)
    {
        uint Part(int shift) => (uint)Math.Round((a >> shift & 255) * share + (b >> shift & 255) * (1 - share)) << shift;
        return Part(16) | Part(8) | Part(0);
    }
}

/// <summary>One cell of the row, made again for other programs as the row scrolls: a ground with an edge, and at most a mark and a few texts.</summary>
internal sealed class AdminTvPreviewCellView : Panel
{
    private const double Pad = 10, SmallPad = 4, MarkSize = 28, LineGap = 2, Stripe = 3;
    // The kind's color is an edge of its own, and this wide for its round corners. Nothing of it lies under the ground, where a faded row would show it.
    private const double StripeWidth = 14;

    private readonly AdminTvPreviewLaneView _owner;
    private readonly Border _ground = new() { BorderThickness = new(1), CornerRadius = new(8) };
    // Made for the cells that need them: most of a row of short clips is only a ground.
    private TextBlock? _title, _small, _second, _end;
    private Border? _stripe, _mark;
    private Rectangle? _dash;
    private AdminTvPreviewLane? _lane;
    private AdminTvPreviewLines? _lines;
    private int _at = -1;
    private AdminTvPreviewCellPaint _paint;

    internal AdminTvPreviewCellView(AdminTvPreviewLaneView owner)
    {
        _owner = owner;
        IsHitTestVisible = false;
        Children.Add(_ground);
    }

    internal void Show(AdminTvPreviewLane lane, int at, double width, double height)
    {
        (_lane, _at, _lines) = (lane, at, lane.LinesOf(at));
        (Width, Height) = (width, height);
        var (small, two) = (_lines is { IsSmall: true }, _lines is { IsSmall: false });
        if (small) Write(ref _small, _lines!.Title, 12, 15, 2, bold: true);
        if (two) Write(ref _title, _lines!.Title, 14, 17.5, 1, bold: true);
        if (two && _lines!.Second is { } second) Write(ref _second, second, 12, 16, 1, bold: false);
        if (two && _lines!.SecondEnd is { } end) Write(ref _end, end, 12, 16, 1, bold: false);
        if (HasMark && _mark == null)
            Children.Add(_mark = new Border { Width = MarkSize, Height = MarkSize, CornerRadius = new(8) });
        Visible(_small, small);
        Visible(_title, two);
        Visible(_second, two && _lines!.Second != null);
        Visible(_end, two && _lines!.SecondEnd != null);
        Visible(_mark, HasMark);
        InvalidateMeasure();
        InvalidateArrange();
    }

    private bool HasMark => _lines is { HasMark: true } && !_owner.IsPhone;

    private static void Visible(UIElement? element, bool shown) { if (element != null) Kit.Show(element, shown); }

    private void Write(ref TextBlock? block, string text, double size, double line, int lines, bool bold)
    {
        if (block == null)
            Children.Add(block = LiveUi.Text(size, bold ? FontWeights.SemiBold : null, bold ? "PrimaryTextBrush" : "SecondaryTextBrush", line, lines).Foreign().Tabular());
        Kit.SetText(block, text);
    }

    internal void Paint(AdminTvPreviewCellPaint paint)
    {
        if (HasMark && (_mark!.Child == null || !ReferenceEquals(paint.Mark, _paint.Mark) || !ReferenceEquals(paint.MarkGround, _mark.Background)))
        {
            _mark.Background = paint.MarkGround;
            _mark.Child = Kit.Icon("layers", 16, paint.Mark);
        }
        if (paint == _paint) return;
        _paint = paint;
        _ground.Background = paint.Fill;
        _ground.BorderBrush = paint.IsDashed ? null : paint.Edge;
        _ground.CornerRadius = paint.Stripe == null ? new(8) : new(5, 8, 8, 5);
        if (paint.Stripe != null)
        {
            if (_stripe == null) Children.Insert(0, _stripe = new Border { CornerRadius = new(8, 0, 0, 8), BorderThickness = new(Stripe, 0, 0, 0) });
            _stripe.BorderBrush = paint.Stripe;
        }
        Visible(_stripe, paint.Stripe != null);
        if (paint.IsDashed)
        {
            if (_dash == null) Children.Insert(Children.IndexOf(_ground) + 1, _dash = new Rectangle { RadiusX = 8, RadiusY = 8, StrokeThickness = 1, StrokeDashArray = [3, 3] });
            _dash.Stroke = paint.Edge;
        }
        Visible(_dash, paint.IsDashed);
        InvalidateMeasure();
        InvalidateArrange();
    }

    private double Start => _paint.Stripe == null ? 0 : Stripe;

    protected override Size MeasureOverride(Size available)
    {
        var (width, height) = (Width, Height);
        _ground.Measure(new(Math.Max(0, width - Start), height));
        _stripe?.Measure(new(Math.Min(width, StripeWidth), height));
        _dash?.Measure(new(Math.Max(0, width - Start), height));
        _mark?.Measure(new(MarkSize, MarkSize));
        _small?.Measure(new(Math.Max(0, width - Start - 2 - 2 * SmallPad), height));
        var room = Math.Max(0, width - Start - 2 - 2 * Pad - (HasMark ? MarkSize + Pad : 0));
        _title?.Measure(new(room, height));
        _end?.Measure(new(double.PositiveInfinity, height));
        // What follows is never cut: the line gives way to it.
        _second?.Measure(new(Math.Max(0, room - Wide(_end)), height));
        return new(width, height);
    }

    private static double Wide(UIElement? element) => element is { Visibility: Visibility.Visible } ? element.DesiredSize.Width : 0;

    protected override Size ArrangeOverride(Size final)
    {
        var start = Math.Min(Start, final.Width);
        var ground = new Rect(start, 0, final.Width - start, final.Height);
        _ground.Arrange(ground);
        _dash?.Arrange(ground);
        _stripe?.Arrange(new(0, 0, Math.Min(final.Width, StripeWidth), final.Height));
        if (_small != null) _small.Arrange(new(start + 1 + SmallPad, Math.Max(0, (final.Height - _small.DesiredSize.Height) / 2), _small.DesiredSize.Width, _small.DesiredSize.Height));
        var left = start + 1 + Pad;
        _mark?.Arrange(new(left, (final.Height - MarkSize) / 2, MarkSize, MarkSize));
        if (HasMark) left += MarkSize + Pad;
        if (_title == null) return final;
        var two = _second is { Visibility: Visibility.Visible };
        var tall = _title.DesiredSize.Height + (two ? LineGap + _second!.DesiredSize.Height : 0);
        var top = Math.Max(0, (final.Height - tall) / 2);
        _title.Arrange(new(left, top, _title.DesiredSize.Width, _title.DesiredSize.Height));
        top += _title.DesiredSize.Height + LineGap;
        _second?.Arrange(new(left, top, _second.DesiredSize.Width, _second.DesiredSize.Height));
        _end?.Arrange(new(left + Wide(_second), top, _end.DesiredSize.Width, _end.DesiredSize.Height));
        return final;
    }

    /// <summary>Tells a screen reader that this one is picked now.</summary>
    internal void Report() => FrameworkElementAutomationPeer.FromElement(this)?.RaiseAutomationEvent(AutomationEvents.SelectionItemPatternOnElementSelected);

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed partial class Peer(AdminTvPreviewCellView owner) : FrameworkElementAutomationPeer(owner), ISelectionItemProvider
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ListItem;
        protected override string GetNameCore() => owner._lane is { } lane && owner._at >= 0 ? lane.TextOf(owner._at).Label : "";
        protected override string GetAutomationIdCore() => "TvPreviewCell" + owner._at;
        protected override object GetPatternCore(PatternInterface pattern) => pattern == PatternInterface.SelectionItem ? this : base.GetPatternCore(pattern);
        public bool IsSelected => owner._owner.IsPicked(owner._at);
        public IRawElementProviderSimple? SelectionContainer => null;
        public void Select() => owner._owner.Pick(owner._at);
        public void AddToSelection() => Select();
        public void RemoveFromSelection() { }
    }
}
