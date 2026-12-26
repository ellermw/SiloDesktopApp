using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Models.Tv;
using SiloPlayer.Core.Services.Tv;
using Windows.Foundation;

namespace SiloPlayer.Controls.Live;

/// <summary>
/// One row of the guide: its programs in the lanes, and its channel in the column. Both are reused for another row as this one
/// leaves the screen. A row whose channel is not read yet, or not drawn yet, holds its place at its exact size.
/// </summary>
internal sealed class GuideRowShape
{
    internal GuideRowShape(GuideDrawing drawing)
    {
        Lane = new(drawing);
        Header = new(drawing);
    }

    internal GuideLane Lane { get; }
    internal GuideHeader Header { get; }
    /// <summary>Its place in the list; -1 while it is not in use.</summary>
    internal int Index { get; private set; } = -1;
    internal GuideRow? Row { get; private set; }
    internal bool IsFree => Index < 0;

    /// <summary>What was drawn last: the row, the window of time, and the version of how everything is drawn.</summary>
    private GuideSpan _window;
    private int _version = -1;
    private double _fitLeft;

    internal bool IsDrawn(int index, GuideRow? row, GuideSpan window, int version)
        => Index == index && ReferenceEquals(Row, row) && _version == version && (row == null || _window.FromMs <= window.FromMs && _window.ToMs >= window.ToMs);

    /// <summary>Draws a row; without one, its place.</summary>
    internal void Show(int index, GuideRow? row, GuideDrawing drawing, int version)
    {
        var redraw = _version != version;
        Index = index;
        Row = row;
        (_window, _version, _fitLeft) = (drawing.Window, version, drawing.Left);
        Header.Index = index;
        if (row == null)
        {
            Header.ShowPlace();
            Lane.Clear();
            return;
        }
        Header.Show(row.Channel, redraw);
        Lane.Show(row, redraw);
    }

    /// <summary>A row that is drawn for where the view is now has its programs say what fits there.</summary>
    /// <param name="exact">To the pixel, and not only for each step: the view jumped, or stands.</param>
    internal void Fit(GuideDrawing drawing, bool exact)
    {
        if (Row == null || _fitLeft == drawing.Left || !exact && Math.Floor(_fitLeft / GuideLayout.Step) == Math.Floor(drawing.Left / GuideLayout.Step)) return;
        _fitLeft = drawing.Left;
        Lane.Fit();
    }

    /// <summary>Holds a row's place until there is time to draw it.</summary>
    internal void Hold(int index)
    {
        (Index, Row, _version) = (index, null, -1);
        Header.Index = index;
        Header.ShowPlace();
        Lane.Clear();
    }

    internal void Free()
    {
        // Its channel stays drawn: it may be scrolled back to.
        Index = Header.Index = -1;
    }
}

/// <summary>Rows, or headers, at their places, far more of them than are made. Only the ones in use are there.</summary>
internal sealed class GuideStack : Panel
{
    private const double Parked = -40_000;
    private readonly List<(FrameworkElement Element, Func<int> Index)> _rows = [];
    private double _rowHeight = 76;

    internal double RowHeight
    {
        get => _rowHeight;
        set
        {
            if (_rowHeight == value) return;
            _rowHeight = value;
            InvalidateMeasure();
        }
    }

    internal void Add(FrameworkElement row, Func<int> index)
    {
        _rows.Add((row, index));
        Children.Add(row);
    }

    protected override Size MeasureOverride(Size available)
    {
        var row = new Size(double.IsInfinity(available.Width) ? 0 : available.Width, _rowHeight);
        foreach (var (element, _) in _rows) element.Measure(row);
        return new(row.Width, double.IsInfinity(available.Height) ? 0 : available.Height);
    }

    protected override Size ArrangeOverride(Size size)
    {
        foreach (var (element, index) in _rows)
        {
            var at = index();
            element.Arrange(new(0, at < 0 ? Parked : at * _rowHeight, size.Width, _rowHeight));
        }
        return size;
    }
}

/// <summary>A row's programs near the screen, and how far the one on now has played.</summary>
internal sealed class GuideLane : Panel
{
    private readonly GuideDrawing _drawing;
    private readonly Border _line = new() { Background = LiveUi.Solid(GuidePaint.Rgb("BorderBrush"), 179) };
    private readonly ScaleTransform _playedScale = new() { ScaleX = 0 };
    private Border? _played;
    private Rect _playedAt;
    private List<GuideCellShape> _cells = [], _next = [];
    private readonly Stack<GuideCellShape> _spare = new();

    internal GuideLane(GuideDrawing drawing)
    {
        _drawing = drawing;
        Children.Add(_line);
    }

    /// <summary>The cells drawn, in time order.</summary>
    internal IReadOnlyList<GuideCellShape> Cells => _cells;

    internal GuideCellShape? CellAt(double x)
    {
        foreach (var cell in _cells) if (x >= cell.Start && x < cell.End) return cell;
        return null;
    }

    internal GuideCellShape? CellOf(string? key)
    {
        if (key != null) foreach (var cell in _cells) if (cell.Cell!.Key == key) return cell;
        return null;
    }

    /// <summary>Draws the cells of the window. One that stays keeps its element; one that brings no news is not touched.</summary>
    internal void Show(GuideRow row, bool redraw)
    {
        var (from, end) = row.Within(_drawing.Window);
        var old = 0;
        _next.Clear();
        for (var at = from; at < end; at++)
        {
            var cell = row.Cells[at];
            while (old < _cells.Count && _cells[old].Cell!.EndMs <= cell.StartMs) _spare.Push(_cells[old++]);
            _next.Add(old < _cells.Count && _cells[old].Cell!.Key == cell.Key ? _cells[old++] : null!);
        }
        while (old < _cells.Count) _spare.Push(_cells[old++]);
        for (var at = 0; at < _next.Count; at++)
        {
            var shape = _next[at];
            var kept = shape != null;
            if (shape == null)
            {
                if (!_spare.TryPop(out shape))
                {
                    shape = new GuideCellShape(_drawing);
                    Children.Add(shape);
                }
                _next[at] = shape;
            }
            shape.Show(row, row.Cells[from + at], redraw);
            if (kept) shape.MoveHatch();
        }
        (_cells, _next) = (_next, _cells);
        foreach (var spare in _spare) spare.Park(true);
        ShowPlayed(row.Channel);
        InvalidateMeasure();
        InvalidateArrange();
    }

    internal void Clear()
    {
        foreach (var cell in _cells)
        {
            _spare.Push(cell);
            cell.Park(true);
        }
        _cells.Clear();
        _played?.Show(false);
    }

    /// <summary>The view moved on: the cells the column cuts say what fits of them.</summary>
    internal void Fit() { foreach (var cell in _cells) cell.Fit(); }
    internal void Unstick() { foreach (var cell in _cells.Concat(_spare)) cell.Unstick(); }

    internal void Tick(TvChannel channel)
    {
        foreach (var cell in _cells) cell.Tick();
        ShowPlayed(channel);
    }

    /// <summary>A line along the foot of the program on now. It is scaled, so the clock costs no layout.</summary>
    private void ShowPlayed(TvChannel channel)
    {
        GuideCellShape? onNow = null;
        foreach (var cell in _cells)
            if (cell is { OnNow: true, Cell.Kind: GuideCellKind.Program or GuideCellKind.Block }) { onNow = cell; break; }
        if (onNow == null)
        {
            _played?.Show(false);
            return;
        }
        if (_played == null)
        {
            Children.Add(_played = new Border { RenderTransform = _playedScale });
            // Over cells that are made after it, too.
            Canvas.SetZIndex(_played, 1);
        }
        _played.Show(true);
        var brush = _drawing.Paint.Played(channel);
        if (!ReferenceEquals(_played.Background, brush)) _played.Background = brush;
        var part = Math.Clamp((_drawing.NowMs - onNow.Cell!.StartMs) / (double)(onNow.Cell.EndMs - onNow.Cell.StartMs), 0, 1);
        if (_playedScale.ScaleX != part) _playedScale.ScaleX = part;
        // Clear of the cell's round corners.
        var at = new Rect(onNow.Start + 4, _drawing.Inset + _drawing.CellHeight - 3, Math.Max(1, onNow.DrawnWidth - 6), 2);
        if (at == _playedAt) return;
        _playedAt = at;
        InvalidateArrange();
    }

    protected override Size MeasureOverride(Size available)
    {
        _line.Measure(new(available.Width, 1));
        var height = _drawing.CellHeight;
        foreach (var cell in _cells) cell.Measure(new(cell.DrawnWidth, height));
        _played?.Measure(new(_playedAt.Width, 2));
        return available;
    }

    protected override Size ArrangeOverride(Size size)
    {
        _line.Arrange(new(0, size.Height - 1, size.Width, 1));
        var (top, height) = (_drawing.Inset, _drawing.CellHeight);
        foreach (var cell in _cells) cell.Arrange(new(cell.Start + 1, top, cell.DrawnWidth, height));
        _played?.Arrange(_playedAt);
        return size;
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(GuideLane owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Group;
        protected override string GetClassNameCore() => nameof(GuideLane);
        protected override IList<AutomationPeer> GetChildrenCore() => [.. ((GuideLane)Owner)._cells.Select(CreatePeerForElement)];
    }
}

/// <summary>
/// A channel in the guide's column: its number, its tile, its name and its star. Every number has the same place, so the tiles and
/// names start on one line down the grid. Like the cells it takes no input: the grid finds the channel or the star under the pointer.
/// </summary>
internal sealed class GuideHeader : Panel
{
    private readonly GuideDrawing _drawing;
    private readonly Border _ground = new() { Background = LiveUi.Resource("CardBackgroundBrush"), BorderBrush = LiveUi.Resource("BorderBrush"), BorderThickness = new(0, 0, 1, 0) };
    private readonly Border _line = new() { Background = LiveUi.Solid(GuidePaint.Rgb("BorderBrush"), 179) };
    private readonly Border _hover = new() { Background = LiveUi.Resource("AccentBackgroundBrush"), CornerRadius = new(8), Visibility = Visibility.Collapsed };
    private readonly TextBlock _number = LiveUi.Text(14, FontWeights.Bold, lineHeight: 17.5).Tabular();
    private readonly TextBlock _name = LiveUi.Text(14, FontWeights.SemiBold, lineHeight: 17.5, lines: 2).Foreign();
    private readonly Canvas _star = LiveIcon.Create("star");
    private ChannelTile? _tile;
    private TextBlock? _note;
    private Canvas? _off;
    private Border? _placeTile, _placeName;
    private TvChannel? _channel;
    private (bool Wide, bool Compact, double Height)? _form;
    private bool _unplayable, _place, _starHover;
    private GuideHeaderPart _hovered;
    private Rect _numberAt, _tileAt, _nameAt, _noteAt;

    internal GuideHeader(GuideDrawing drawing)
    {
        _drawing = drawing;
        // Left to right in every language: "12-1" and "12A" read as they are written.
        _number.FlowDirection = FlowDirection.LeftToRight;
        foreach (var part in new UIElement[] { _ground, _line, _hover, _number, _name, _star }) Children.Add(part);
        drawing.Read(this);
    }

    internal int Index { get; set; } = -1;
    internal TvChannel? Channel => _place ? null : _channel;
    internal bool IsNameCut => _name.IsTextTrimmed;
    internal bool Unplayable => _unplayable;
    private const double LeastName = 40;
    private bool Stacked => !_drawing.Wide && !_drawing.Compact;
    private double StarSize => Stacked ? 30 : _drawing.Wide ? 36 : 28;

    /// <summary>The star's place in the header.</summary>
    internal Rect StarAt
    {
        get
        {
            var (width, height, size) = (_drawing.ColumnWidth, _drawing.Layout.RowHeight, StarSize);
            return Stacked ? new(width - 1 - 2 - size, 4, size, size) : new(width - 1 - 4 - size, (height - 1 - size) / 2, size, size);
        }
    }

    /// <summary>The channel's own place: what is pressed to watch it.</summary>
    internal Rect ChannelAt
    {
        get
        {
            var (width, height) = (_drawing.ColumnWidth, _drawing.Layout.RowHeight - 1);
            if (Stacked) return new(4, 2, Math.Max(0, width - 9), height - 4);
            return new(6, _drawing.Inset, Math.Max(0, width - 1 - 4 - StarSize - 4 - 6), height - 2 * _drawing.Inset);
        }
    }

    internal void Show(TvChannel channel, bool redraw)
    {
        var unplayable = _drawing.Context.IsUnplayable(channel);
        var same = !redraw && !_place && _channel is { } held && unplayable == _unplayable && GuideRow.DrawsAs(held, channel);
        _channel = channel;
        if (same) return;
        _unplayable = unplayable;
        ShowPlace(false);
        var form = (_drawing.Wide, _drawing.Compact, _drawing.Layout.RowHeight);
        if (_form != form)
        {
            _form = form;
            SetSize(_number, _drawing.Wide ? 14 : 12, _drawing.Wide ? 17.5 : Stacked ? 24 : 15);
            SetSize(_name, Stacked ? 12 : 14, Stacked ? 13.8 : 17.5);
        }
        _number.Set(channel.Number ?? "");
        _name.Set(channel.Name);
        var lines = _drawing.Compact || unplayable ? 1 : 2;
        if (_name.MaxLines != lines) (_name.MaxLines, _name.TextWrapping) = (lines, lines == 1 ? TextWrapping.NoWrap : TextWrapping.Wrap);
        _name.Foreground = LiveUi.Resource(unplayable ? "SecondaryTextBrush" : "PrimaryTextBrush");
        // A compact row at a phone's width has no room for the tile beside the name.
        var tiled = _drawing.Wide || Stacked;
        if (tiled)
        {
            var size = Stacked ? 24 : _drawing.Compact ? 28d : 36;
            if (_tile == null) Children.Add(_tile = new ChannelTile(size, size >= 36 ? 8 : 6, size >= 36 ? 12 : size >= 28 ? 10 : 9));
            else if (_tile.Width != size) _tile.Resize(size, size >= 36 ? 8 : 6, size >= 36 ? 12 : size >= 28 ? 10 : 9);
            _drawing.Read(_tile);
            _tile.Show(channel);
            _tile.Opacity = unplayable ? .5 : 1;
        }
        _tile?.Show(tiled);
        if (unplayable && !_drawing.Compact)
        {
            if (_note == null)
            {
                Children.Add(_note = LiveUi.Text(11, FontWeights.Medium, "SecondaryTextBrush", 13.75));
                _drawing.Read(_note);
            }
            _note.Set(LiveStrings.Get("web.tv.live.unplayable", "Can\u2019t be played"));
        }
        _note?.Show(unplayable && !_drawing.Compact);
        if (unplayable && _drawing.Compact && _off == null) Children.Add(_off = LiveIcon.Create("circle-off", 14, LiveUi.Resource("SecondaryTextBrush")));
        _off?.Show(unplayable && _drawing.Compact);
        LiveIcon.Paint(_star, channel.Favorite ? LiveUi.Resource("WarningLabelBrush") : LiveUi.Resource("SecondaryTextBrush"), channel.Favorite);
        InvalidateMeasure();
    }

    private void SetSize(TextBlock text, double size, double lineHeight)
    {
        if (_drawing.Readability is { } readability) readability.SetLayoutTextSize(text, size, lineHeight);
        else (text.FontSize, text.LineHeight) = (size, lineHeight);
    }

    /// <summary>The place of a row that is not read yet: a tile and a bar, where the channel will be.</summary>
    internal void ShowPlace() => ShowPlace(true);

    private void ShowPlace(bool place)
    {
        if (_place == place) return;
        _place = place;
        if (place && _placeTile == null)
        {
            Children.Add(_placeTile = new Border { CornerRadius = new(6), Background = LiveUi.Resource("SurfaceRaisedBrush") });
            Children.Add(_placeName = new Border { CornerRadius = new(4), Background = LiveUi.Resource("SurfaceRaisedBrush") });
        }
        _placeTile?.Show(place);
        _placeName?.Show(place);
        foreach (var part in new UIElement?[] { _number, _name, _star, _tile, _note, _off }) part?.Show(!place);
        Hover(GuideHeaderPart.None);
        InvalidateMeasure();
    }

    internal void Hover(GuideHeaderPart part)
    {
        if (_place) part = GuideHeaderPart.None;
        if (_hovered == part) return;
        _hovered = part;
        _hover.Show(part != GuideHeaderPart.None);
        _starHover = part == GuideHeaderPart.Star;
        InvalidateArrange();
    }

    protected override Size MeasureOverride(Size available)
    {
        _ground.Measure(available);
        _line.Measure(new(available.Width, 1));
        _hover.Measure(available);
        var (channel, height) = (ChannelAt, available.Height - 1);
        if (_place)
        {
            _placeTile!.Measure(new(32, 32));
            _placeName!.Measure(new(available.Width, 12));
            return available;
        }
        _star.Measure(new(16, 16));
        _number.Measure(new(double.PositiveInfinity, height));
        // Five figures wide. A longer number takes the room it needs.
        var numbered = _number.Text.Length > 0;
        var number = !numbered && !(_drawing.Numbered && _drawing.Wide) ? 0 : _drawing.Wide ? Math.Max(44 * _drawing.TextScale, _number.DesiredSize.Width) : _number.DesiredSize.Width;
        var tile = _tile is { Visibility: Visibility.Visible } ? _tile.Width : 0;
        if (tile > 0) _tile!.Measure(new(tile, tile));
        if (Stacked)
        {
            var room = Math.Max(0, channel.Width);
            _name.Measure(new(room, height));
            var name = _name.DesiredSize.Height;
            _note?.Measure(new(room, height));
            var note = _note is { Visibility: Visibility.Visible } ? _note.DesiredSize.Height : 0;
            var top = Math.Max(2, (height - 24 - 2 - name - note) / 2);
            // Beside a number too long for both, the tile is left out.
            var beside = Math.Max(0, room - 28);
            _numberAt = new(channel.X, top, Math.Min(number, beside), 24);
            _tileAt = number + (number > 0 ? 4 : 0) + tile <= beside + .5 ? new(channel.X + number + (number > 0 ? 4 : 0), top, tile, tile) : new(0, -10_000, tile, tile);
            _nameAt = new(channel.X, top + 26, room, name);
            _noteAt = new(channel.X, top + 26 + name, room, note);
            return available;
        }
        var x = channel.X + 6;
        _numberAt = new(x + Math.Max(0, number - _number.DesiredSize.Width), (height - _number.DesiredSize.Height) / 2, _number.DesiredSize.Width, _number.DesiredSize.Height);
        if (number > 0) x += number + 8;
        _tileAt = new(x, (height - tile) / 2, tile, tile);
        var ends = channel.Right - 6 - (_off is { Visibility: Visibility.Visible } ? 20 : 0);
        // In the narrowest column the name would be cut to a letter or two: it has the tile's room.
        if (tile > 0 && ends - x - tile - 8 < LeastName) _tileAt = new(0, -10_000, tile, tile);
        else if (tile > 0) x += tile + 8;
        var width = Math.Max(0, ends - x);
        _name.Measure(new(width, height));
        var lines = _name.DesiredSize.Height;
        var said = 0d;
        if (_note is { Visibility: Visibility.Visible })
        {
            _note.Measure(new(width, height));
            said = _note.DesiredSize.Height;
        }
        _off?.Measure(new(14, 14));
        _nameAt = new(x, (height - lines - said) / 2, width, lines);
        _noteAt = new(x, (height + lines - said) / 2, width, said);
        return available;
    }

    protected override Size ArrangeOverride(Size size)
    {
        _ground.Arrange(new(0, 0, size.Width, size.Height));
        _line.Arrange(new(0, size.Height - 1, size.Width, 1));
        _hover.Arrange(_starHover ? StarAt : ChannelAt);
        if (_place)
        {
            var side = Math.Min(32, size.Height - 12);
            _placeTile!.Arrange(new(12, (size.Height - 1 - side) / 2, side, side));
            _placeName!.Arrange(new(12 + side + 8, (size.Height - 1 - 12) / 2, Math.Max(0, (size.Width - side - 28) * .66), 12));
            return size;
        }
        _number.Arrange(_numberAt);
        if (_tile is { Visibility: Visibility.Visible }) _tile.Arrange(_tileAt);
        _name.Arrange(_nameAt);
        if (_note is { Visibility: Visibility.Visible }) _note.Arrange(_noteAt);
        if (_off is { Visibility: Visibility.Visible }) _off.Arrange(new(Math.Min(_nameAt.X + _name.DesiredSize.Width, _nameAt.Right) + 6, (size.Height - 15) / 2, 14, 14));
        var star = StarAt;
        _star.Arrange(new(star.X + (star.Width - 16) / 2, star.Y + (star.Height - 16) / 2, 16, 16));
        return size;
    }

    internal string StarLabel(TvChannel channel)
    {
        var name = LiveProgramText.ChannelName(channel);
        return channel.Favorite ? LiveStrings.Get("web.tv.channel.removeFavorite", $"Remove {name} from favorites", ("channel", name))
            : LiveStrings.Get("web.tv.channel.addFavorite", $"Add {name} to favorites", ("channel", name));
    }

    internal string Label => Channel is { } channel ? LiveProgramText.WatchLabel(LiveProgramText.ChannelName(channel), _unplayable) : LiveStrings.Get("web.tv.guide.loading", "Loading the guide\u2026");

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(GuideHeader owner) : FrameworkElementAutomationPeer(owner), IInvokeProvider, IToggleProvider
    {
        private GuideHeader Header => (GuideHeader)Owner;
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.HeaderItem;
        protected override string GetClassNameCore() => nameof(GuideHeader);
        protected override string GetNameCore() => Header.Label;
        protected override string GetItemStatusCore() => Header.Channel?.Favorite == true ? LiveStrings.Get("web.tv.detail.favorite", "Favorite") : "";
        protected override IList<AutomationPeer> GetChildrenCore() => [];
        protected override object GetPatternCore(PatternInterface pattern) => pattern is PatternInterface.Invoke or PatternInterface.Toggle ? this : base.GetPatternCore(pattern);
        public void Invoke() { if (Header.Channel is { } channel) Header._drawing.Context.Watch(channel); }
        // The channel's star.
        public ToggleState ToggleState => Header.Channel?.Favorite == true ? ToggleState.On : ToggleState.Off;
        public void Toggle() { if (Header.Channel is { } channel) Header._drawing.Context.ToggleFavorite(channel); }
    }
}

internal enum GuideHeaderPart { None, Channel, Star }
