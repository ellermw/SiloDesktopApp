using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using Windows.Foundation;
using Text = SiloPlayer.Core.Services.Admin.AdminTvChannelsText;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>The columns every row of the list shares, from 768 px of width (WebUI <c>ChannelListRow.tsx</c> <c>TABLE</c>).</summary>
/// <param name="Number">The width of the number's column, which fits its longest number.</param>
/// <param name="Actions">The width of the row's end.</param>
internal readonly record struct AdminTvTracks(bool Wide, double Width, double Number, double Actions)
{
    internal const double Gap = 12;
    /// <summary>The table's own padding: a column of 4 px and a gap at each side.</summary>
    internal const double Side = 16;
    internal const double Select = 20;
    private static readonly double[] Shares = [1.4, 1, .9, .9, .7];

    internal void Fill(Span<double> starts, Span<double> widths)
    {
        var free = Math.Max(0, Width - 2 * Side - Select - Number - Actions - 7 * Gap);
        widths[0] = Select;
        widths[1] = Number;
        for (var at = 0; at < Shares.Length; at++) widths[at + 2] = free * Shares[at] / 4.9;
        widths[7] = Actions;
        starts[0] = Side;
        for (var at = 1; at < 8; at++) starts[at] = starts[at - 1] + widths[at - 1] + Gap;
    }
}

/// <summary>
/// One row of the list: eight cells on the table's columns, or, on a narrow page, under each other beside the tick and the status. It never changes
/// its height for something that is read later: that has its room from the start.
/// </summary>
internal abstract class AdminTvTableRow : Panel
{
    internal const int SelectCell = 0, NumberCell = 1, ChannelCell = 2, TypeCell = 3, CollectionsCell = 4, NowCell = 5, StatusCell = 6, ActionsCell = 7;
    private const double NarrowSide = 12, NarrowGap = 8, NarrowRowGap = 4, NarrowFirst = 32, NarrowStatus = 96;

    protected readonly FrameworkElement[] Cells = new FrameworkElement[8];
    private readonly Border _line = new() { Height = 1, IsHitTestVisible = false };
    private AdminTvTracks _tracks;
    private readonly double[] _rows = new double[4];

    protected AdminTvTableRow() => _line.Background = Ui.Solid(Ui.Border, .6);

    protected virtual double Pad => 12;
    /// <summary>The least height of what is in the row, so that it is as high before its logo and what is on now are there.</summary>
    protected virtual double Least => 36;

    internal void SetTracks(AdminTvTracks tracks)
    {
        if (_tracks == tracks) return;
        _tracks = tracks;
        Follow(tracks);
        InvalidateMeasure();
    }

    /// <summary>What is in the row and depends on the arrangement of the list, before the row is measured in it.</summary>
    protected virtual void Follow(AdminTvTracks tracks) { }

    /// <summary>A line under the row, to the next one.</summary>
    internal bool HasLine { set => AdminTvChannelsUi.Show(_line, value); }

    protected void AddCells()
    {
        foreach (var cell in Cells) Children.Add(cell);
        Children.Add(_line);
    }

    /// <summary>The room the row's end asks for.</summary>
    internal double MeasureActions()
    {
        Cells[ActionsCell].Measure(new(double.PositiveInfinity, double.PositiveInfinity));
        return Cells[ActionsCell].DesiredSize.Width;
    }

    private double LineHeight => _line.Visibility == Visibility.Visible ? 1 : 0;

    protected override Size MeasureOverride(Size available)
    {
        var width = _tracks.Width;
        _line.Measure(new(width, 1));
        if (_tracks.Wide)
        {
            Span<double> starts = stackalloc double[8], widths = stackalloc double[8];
            _tracks.Fill(starts, widths);
            var height = Least;
            for (var at = 0; at < 8; at++)
            {
                Cells[at].Measure(new(widths[at], double.PositiveInfinity));
                height = Math.Max(height, Cells[at].DesiredSize.Height);
            }
            return new(width, height + 2 * Pad + LineHeight);
        }
        Cells[StatusCell].Measure(new(NarrowStatus, double.PositiveInfinity));
        Cells[ActionsCell].Measure(new(double.PositiveInfinity, double.PositiveInfinity));
        var end = Math.Max(Cells[StatusCell].DesiredSize.Width, Cells[ActionsCell].DesiredSize.Width);
        var middle = Math.Max(0, width - 2 * NarrowSide - NarrowFirst - 2 * NarrowGap - end);
        Cells[SelectCell].Measure(new(NarrowFirst, double.PositiveInfinity));
        Cells[NumberCell].Measure(new(NarrowFirst, double.PositiveInfinity));
        foreach (var at in (ReadOnlySpan<int>)[ChannelCell, TypeCell, NowCell, CollectionsCell]) Cells[at].Measure(new(middle, double.PositiveInfinity));
        double High(int cell) => Cells[cell].DesiredSize.Height;
        _rows[0] = Math.Max(Least, Math.Max(High(SelectCell), Math.Max(High(ChannelCell), High(StatusCell))));
        _rows[1] = Math.Max(High(NumberCell), High(TypeCell));
        _rows[2] = High(NowCell);
        _rows[3] = High(CollectionsCell);
        // The row's end stands beside all that is under the first line.
        var under = Under();
        if (High(ActionsCell) > under) _rows[1] += High(ActionsCell) - under;
        return new(width, _rows[0] + NarrowRowGap + Under() + 2 * Pad + LineHeight);
    }

    private double Under() => _rows[1] + _rows.Skip(2).Where(row => row > 0).Sum(row => row + NarrowRowGap);

    protected override Size ArrangeOverride(Size final)
    {
        var line = LineHeight;
        _line.Arrange(new(0, Math.Max(0, final.Height - 1), final.Width, 1));
        if (_tracks.Wide)
        {
            Span<double> starts = stackalloc double[8], widths = stackalloc double[8];
            _tracks.Fill(starts, widths);
            for (var at = 0; at < 8; at++) Place(at, starts[at], Pad, widths[at], final.Height - 2 * Pad - line);
            return final;
        }
        var end = Math.Max(Cells[StatusCell].DesiredSize.Width, Cells[ActionsCell].DesiredSize.Width);
        var middle = Math.Max(0, final.Width - 2 * NarrowSide - NarrowFirst - 2 * NarrowGap - end);
        double second = NarrowSide + NarrowFirst + NarrowGap, third = second + middle + NarrowGap, top = Pad;
        Place(SelectCell, NarrowSide, top, NarrowFirst, _rows[0]);
        Place(ChannelCell, second, top, middle, _rows[0]);
        Place(StatusCell, third, top, end, _rows[0]);
        top += _rows[0] + NarrowRowGap;
        Place(ActionsCell, third, top, end, Under());
        Place(NumberCell, NarrowSide, top, NarrowFirst, _rows[1]);
        Place(TypeCell, second, top, middle, _rows[1]);
        top += _rows[1] + NarrowRowGap;
        Place(NowCell, second, top, middle, _rows[2]);
        if (_rows[2] > 0) top += _rows[2] + NarrowRowGap;
        Place(CollectionsCell, second, top, middle, _rows[3]);
        return final;
    }

    /// <summary>A cell across its column, in the middle of the row.</summary>
    private void Place(int cell, double x, double y, double width, double height)
    {
        var own = Math.Min(Cells[cell].DesiredSize.Height, Math.Max(0, height));
        Cells[cell].Arrange(new(x, y + Math.Round((height - own) / 2), Math.Max(0, width), own));
    }
}

/// <summary>The row that names the columns. A narrow page has none: its rows are read by themselves.</summary>
internal sealed class AdminTvHeaderRow : AdminTvTableRow
{
    internal AdminTvHeaderRow()
    {
        FrameworkElement Named(string key)
        {
            var text = AdminTvChannelsUi.Text(Text.T(key), 12, muted: true, wrap: false, medium: true);
            return text;
        }
        Cells[SelectCell] = new Border();
        var number = Named("channels.column.number");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(number, Text.T("channels.column.numberName"));
        Cells[NumberCell] = number;
        Cells[ChannelCell] = Named("channels.column.channel");
        Cells[TypeCell] = Named("channels.column.type");
        Cells[CollectionsCell] = Named("channels.column.collections");
        Cells[NowCell] = Named("setup.now");
        Cells[StatusCell] = Named("setup.status");
        Cells[ActionsCell] = new Border();
        Background = Ui.Solid(Ui.ColorOf("MutedBrush", Ui.Surface), .4);
        AddCells();
        HasLine = true;
    }

    protected override double Pad => 8;
    protected override double Least => 16;
}

/// <summary>A row before the list is read: as high as a channel's, with a bar where each cell will be.</summary>
internal sealed class AdminTvSkeletonRow : AdminTvTableRow
{
    private readonly Border _tile = new() { Width = AdminTvChannelRow.WideTile, Height = 36, CornerRadius = new(AdminTvChannelsUi.RadiusLg), Background = Ui.Solid(Ui.Muted, .12) };
    private readonly Border _end = new() { Width = 32, Height = 32 };

    internal AdminTvSkeletonRow()
    {
        static Border Bar(double height, double width, double radius = 6)
        {
            var bar = AdminSettingsUi.Skeleton(height);
            bar.MaxWidth = width;
            bar.Width = double.NaN;
            bar.CornerRadius = new(radius);
            bar.HorizontalAlignment = HorizontalAlignment.Stretch;
            return bar;
        }
        static Grid Start(FrameworkElement bar, double width)
        {
            // A bar that is shorter than its column starts where the text will.
            var cell = new Grid();
            cell.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star), MaxWidth = width });
            cell.ColumnDefinitions.Add(new() { Width = new(.0001, GridUnitType.Star) });
            cell.Children.Add(bar);
            return cell;
        }
        var tick = AdminSettingsUi.Skeleton(20, 20);
        tick.CornerRadius = new(4);
        Cells[SelectCell] = tick;
        Cells[NumberCell] = Start(Bar(12, 24), 24);
        var channel = new Grid { ColumnSpacing = 8 };
        channel.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        channel.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star), MaxWidth = 160 });
        channel.ColumnDefinitions.Add(new() { Width = new(.0001, GridUnitType.Star) });
        channel.Children.Add(_tile);
        var name = Bar(14, 160);
        Grid.SetColumn(name, 1);
        channel.Children.Add(name);
        Cells[ChannelCell] = channel;
        Cells[TypeCell] = Start(Bar(12, 150), 150);
        Cells[CollectionsCell] = Start(Bar(20, 72), 72);
        Cells[NowCell] = Start(Bar(12, 140), 140);
        Cells[StatusCell] = Start(Bar(12, 64), 64);
        Cells[ActionsCell] = _end;
        AddCells();
        AdminTvChannelsUi.Decorative(this);
    }

    protected override void Follow(AdminTvTracks tracks) => _tile.Width = tracks.Wide ? AdminTvChannelRow.WideTile : AdminTvChannelRow.NarrowTile;

    /// <summary>How many buttons end a row: the columns are where they will be only with the same end.</summary>
    internal int Buttons { set => _end.Width = 32 * value; }
}

/// <summary>
/// The admin channel list: a header naming its columns and the rows under it (WebUI <c>ChannelTable</c>). The rows are reused: another page of the
/// list changes what is in them, not which they are.
/// </summary>
internal sealed class AdminTvChannelTable : Panel
{
    internal const double WideFrom = 768;
    /// <summary>The number's column never gets narrower than this, so that it is the same before the numbers are read.</summary>
    private const double LeastNumber = 36, MostNumber = 112, Grip = 24;

    private readonly AdminTvHeaderRow _head = new();
    private readonly TextBlock _longest;
    private readonly Border _drop = new() { Height = 2, CornerRadius = new(1), IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    private readonly TranslateTransform _dropAt = new();
    private bool _arranging;

    internal AdminTvChannelTable()
    {
        _longest = AdminTvChannelsUi.Decorative(NumberText());
        _longest.Opacity = 0;
        _drop.Background = Ui.Brush("AccentBrush");
        _drop.RenderTransform = _dropAt;
        Canvas.SetZIndex(_drop, 1);
        Children.Add(_head);
        Children.Add(_longest);
        Children.Add(_drop);
        AdminTvChannelsUi.Named(this, "TvChannelsTable", Text.T("channels.title"));
    }

    internal bool Wide { get; private set; } = true;
    internal event Action? WideChanged;

    internal static TextBlock NumberText()
    {
        var text = AdminTvChannelsUi.Text("", 12, muted: true, wrap: false);
        Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(text, FontNumeralAlignment.Tabular);
        return text;
    }

    /// <summary>What the number's column has to hold.</summary>
    internal void SetNumbers(string longest, bool arranging)
    {
        if (_longest.Text == longest && _arranging == arranging) return;
        _longest.Text = longest;
        _arranging = arranging;
        InvalidateMeasure();
    }

    /// <summary>Marks where a dragged row would go, at this height of the table; null for nowhere.</summary>
    internal void ShowDrop(double? at)
    {
        if (at is { } y) _dropAt.Y = y - 1;
        AdminTvChannelsUi.Show(_drop, at != null);
    }

    private IEnumerable<AdminTvTableRow> Rows => Children.OfType<AdminTvTableRow>().Where(row => row.Visibility == Visibility.Visible && row != _head);

    protected override Size MeasureOverride(Size available)
    {
        var width = double.IsFinite(available.Width) ? available.Width : 1200;
        var wide = width >= WideFrom;
        if (wide != Wide)
        {
            Wide = wide;
            // The rows show another arrangement of the same things: they are told outside this pass.
            DispatcherQueue.TryEnqueue(() => WideChanged?.Invoke());
        }
        _longest.Measure(new(double.PositiveInfinity, double.PositiveInfinity));
        _drop.Measure(new(width, 2));
        var number = Math.Min(MostNumber, Math.Ceiling(Math.Max(LeastNumber, _longest.DesiredSize.Width)) + (_arranging ? Grip : 0));
        var actions = wide ? Rows.Select(row => row.MeasureActions()).DefaultIfEmpty(0).Max() : 0;
        var tracks = new AdminTvTracks(wide, width, number, actions);
        var height = 0d;
        AdminTvChannelsUi.Show(_head, wide);
        if (wide)
        {
            _head.SetTracks(tracks);
            _head.Measure(new(width, double.PositiveInfinity));
            height = _head.DesiredSize.Height;
        }
        foreach (var row in Rows)
        {
            row.SetTracks(tracks);
            row.Measure(new(width, double.PositiveInfinity));
            height += row.DesiredSize.Height;
        }
        return new(width, height);
    }

    protected override Size ArrangeOverride(Size final)
    {
        var y = 0d;
        if (_head.Visibility == Visibility.Visible)
        {
            _head.Arrange(new(0, 0, final.Width, _head.DesiredSize.Height));
            y = _head.DesiredSize.Height;
        }
        foreach (var row in Rows)
        {
            row.Arrange(new(0, y, final.Width, row.DesiredSize.Height));
            y += row.DesiredSize.Height;
        }
        _longest.Arrange(new(0, 0, _longest.DesiredSize.Width, _longest.DesiredSize.Height));
        _drop.Arrange(new(0, 0, final.Width, 2));
        return final;
    }
}
