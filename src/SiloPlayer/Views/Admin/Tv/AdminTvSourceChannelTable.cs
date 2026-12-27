using Microsoft.UI.Xaml.Automation;
using SiloPlayer.Controls;
using Windows.Foundation;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Parts = SiloPlayer.Views.Admin.Tv.AdminTvSourceChannelsUi;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourceChannelsText;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>The columns every row of a source's channels shares, from 768 px of the list's width (WebUI <c>SourceChannelTable.tsx</c> <c>TABLE</c>).</summary>
/// <param name="Number">The width of the number's column, which fits its longest number.</param>
/// <param name="Switch">The width of the switch's column, which fits its name.</param>
internal readonly record struct AdminTvSourceChannelTracks(bool Wide, double Width, double Number, double Switch)
{
    private const double Gap = 12;
    /// <summary>The table's own padding: a column of 4 px and a gap at each side.</summary>
    private const double Side = 16;
    private const double Select = 20, Edit = 32;

    internal void Fill(Span<double> starts, Span<double> widths)
    {
        var free = Math.Max(0, Width - 2 * Side - Select - Number - Switch - Edit - 5 * Gap);
        widths[0] = Select;
        widths[1] = Number;
        widths[2] = free * 1.6 / 2.6;
        widths[3] = free / 2.6;
        widths[4] = Switch;
        widths[5] = Edit;
        starts[0] = Side;
        for (var at = 1; at < 6; at++) starts[at] = starts[at - 1] + widths[at - 1] + Gap;
    }
}

/// <summary>
/// One line of the list: six cells on the table's columns, or, in a narrow list, the number under the tick, the guide under the channel, and Edit
/// under the switch.
/// </summary>
internal abstract class AdminTvSourceChannelLine : Panel
{
    protected const int SelectCell = 0, NumberCell = 1, ChannelCell = 2, GuideCell = 3, SwitchCell = 4, EditCell = 5;
    private const int Count = 6;
    private const double NarrowSide = 12, NarrowGap = 8, NarrowRowGap = 4, NarrowFirst = 32;

    protected readonly FrameworkElement[] Cells = new FrameworkElement[Count];
    private readonly Border _line = new() { Height = 1, IsHitTestVisible = false };
    private AdminTvSourceChannelTracks _tracks;
    private double _first, _second, _end;

    protected AdminTvSourceChannelLine() => _line.Background = Ui.Solid(Ui.Border, .6);

    protected virtual double Pad => 12;
    /// <summary>The least height of what is in it: a name with its group, a match with its key.</summary>
    protected virtual double Least => 36;

    internal void SetTracks(AdminTvSourceChannelTracks tracks)
    {
        if (_tracks == tracks) return;
        _tracks = tracks;
        Follow(tracks.Wide);
        InvalidateMeasure();
    }

    /// <summary>What is in it and depends on the arrangement of the list, before it is measured.</summary>
    protected virtual void Follow(bool wide) { }

    /// <summary>A line under it, to the next one.</summary>
    internal bool HasLine { set => Parts.Show(_line, value); }

    protected void AddCells()
    {
        foreach (var cell in Cells) Children.Add(cell);
        Children.Add(_line);
    }

    /// <summary>The room the switch's column asks for.</summary>
    internal double MeasureSwitch()
    {
        Cells[SwitchCell].Measure(new(double.PositiveInfinity, double.PositiveInfinity));
        return Cells[SwitchCell].DesiredSize.Width;
    }

    private double LineHeight => _line.Visibility == Visibility.Visible ? 1 : 0;
    private double High(int cell) => Cells[cell].DesiredSize.Height;

    protected override Size MeasureOverride(Size available)
    {
        var width = _tracks.Width;
        _line.Measure(new(width, 1));
        if (_tracks.Wide)
        {
            Span<double> starts = stackalloc double[Count], widths = stackalloc double[Count];
            _tracks.Fill(starts, widths);
            var height = Least;
            for (var at = 0; at < Count; at++)
            {
                Cells[at].Measure(new(widths[at], double.PositiveInfinity));
                height = Math.Max(height, High(at));
            }
            return new(width, height + 2 * Pad + LineHeight);
        }
        foreach (var at in (ReadOnlySpan<int>)[SwitchCell, EditCell]) Cells[at].Measure(new(double.PositiveInfinity, double.PositiveInfinity));
        _end = Math.Max(Cells[SwitchCell].DesiredSize.Width, Cells[EditCell].DesiredSize.Width);
        var middle = Math.Max(0, width - 2 * NarrowSide - NarrowFirst - 2 * NarrowGap - _end);
        foreach (var at in (ReadOnlySpan<int>)[SelectCell, NumberCell]) Cells[at].Measure(new(NarrowFirst, double.PositiveInfinity));
        foreach (var at in (ReadOnlySpan<int>)[ChannelCell, GuideCell]) Cells[at].Measure(new(middle, double.PositiveInfinity));
        _first = Math.Max(Least, Math.Max(High(SelectCell), Math.Max(High(ChannelCell), High(SwitchCell))));
        _second = Math.Max(Least, Math.Max(High(NumberCell), Math.Max(High(GuideCell), High(EditCell))));
        return new(width, _first + NarrowRowGap + _second + 2 * Pad + LineHeight);
    }

    protected override Size ArrangeOverride(Size final)
    {
        _line.Arrange(new(0, Math.Max(0, final.Height - 1), final.Width, 1));
        if (_tracks.Wide)
        {
            Span<double> starts = stackalloc double[Count], widths = stackalloc double[Count];
            _tracks.Fill(starts, widths);
            for (var at = 0; at < Count; at++) Place(at, starts[at], Pad, widths[at], final.Height - 2 * Pad - LineHeight);
            return final;
        }
        var middle = Math.Max(0, final.Width - 2 * NarrowSide - NarrowFirst - 2 * NarrowGap - _end);
        double second = NarrowSide + NarrowFirst + NarrowGap, third = second + middle + NarrowGap, under = Pad + _first + NarrowRowGap;
        Place(SelectCell, NarrowSide, Pad, NarrowFirst, _first);
        Place(ChannelCell, second, Pad, middle, _first);
        Place(SwitchCell, third, Pad, _end, _first);
        Place(NumberCell, NarrowSide, under, NarrowFirst, _second);
        Place(GuideCell, second, under, middle, _second);
        Place(EditCell, third, under, _end, _second);
        return final;
    }

    /// <summary>A cell across its column, in the middle of its line.</summary>
    private void Place(int cell, double x, double y, double width, double height)
    {
        var own = Math.Min(High(cell), Math.Max(0, height));
        Cells[cell].Arrange(new(x, y + Math.Round((height - own) / 2), Math.Max(0, width), own));
    }
}

/// <summary>The line that names the columns. A narrow list has none: its rows are read by themselves.</summary>
internal sealed class AdminTvSourceChannelHead : AdminTvSourceChannelLine
{
    internal AdminTvSourceChannelHead()
    {
        static TextBlock Named(string key) => Kit.Text(Text.T(key), 12, muted: true, wrap: false, medium: true);
        Cells[SelectCell] = new Border();
        var number = Named("channels.column.number");
        AutomationProperties.SetName(number, Text.T("channels.column.numberName"));
        Cells[NumberCell] = number;
        Cells[ChannelCell] = Named("live.channels.column.channel");
        Cells[GuideCell] = Named("live.channels.column.guide");
        Cells[SwitchCell] = Named("live.channels.column.on");
        Cells[EditCell] = new Border();
        Background = Ui.Solid(Ui.ColorOf("MutedBrush", Ui.Surface), .4);
        AddCells();
        HasLine = true;
    }

    protected override double Pad => 8;
    protected override double Least => 16;
}

/// <summary>A row before the list is read: as high as a channel's, with a bar where each cell will be.</summary>
internal sealed class AdminTvSourceChannelPlaceholder : AdminTvSourceChannelLine
{
    private readonly Border _tile = new() { Width = AdminTvSourceChannelRow.WideTile, Height = 36, CornerRadius = new(Kit.RadiusLg), Background = Ui.Solid(Ui.Muted, .12) };

    internal AdminTvSourceChannelPlaceholder()
    {
        static Border Bar(double height, double width, double radius = 6) => new()
        {
            Height = height, MaxWidth = width, CornerRadius = new(radius), Background = Ui.Solid(Ui.Muted, .12), HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        static Grid Start(double width, params FrameworkElement[] bars)
        {
            // A bar that is shorter than its column starts where the text will.
            var stack = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            foreach (var bar in bars) stack.Children.Add(bar);
            var cell = new Grid();
            cell.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star), MaxWidth = width });
            cell.ColumnDefinitions.Add(new() { Width = new(.0001, GridUnitType.Star) });
            cell.Children.Add(stack);
            return cell;
        }
        Cells[SelectCell] = new Border { Width = 20, Height = 20, CornerRadius = new(4), Background = Ui.Solid(Ui.Muted, .12), HorizontalAlignment = HorizontalAlignment.Left };
        Cells[NumberCell] = Start(24, Bar(12, 24));
        var channel = new Grid { ColumnSpacing = 8 };
        channel.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        channel.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        channel.Children.Add(_tile);
        var names = Start(160, Bar(14, 160), Bar(10, 160));
        Grid.SetColumn(names, 1);
        channel.Children.Add(names);
        Cells[ChannelCell] = channel;
        Cells[GuideCell] = Start(140, Bar(12, 140), Bar(10, 140));
        Cells[SwitchCell] = new Border { Width = 32, Height = 18, CornerRadius = new(9), Background = Ui.Solid(Ui.Muted, .12), HorizontalAlignment = HorizontalAlignment.Left };
        Cells[EditCell] = new Border { Width = 32, Height = 32 };
        AddCells();
        Kit.Decorative(this);
    }

    protected override void Follow(bool wide) => _tile.Width = wide ? AdminTvSourceChannelRow.WideTile : AdminTvSourceChannelRow.NarrowTile;
}

/// <summary>
/// A source's channels (WebUI <c>SourceChannelTable</c>): a line naming the columns and the rows under it. The rows are reused: another page of the
/// list changes what is in them, not which they are.
/// </summary>
internal sealed class AdminTvSourceChannelTable : Panel
{
    internal const double WideFrom = 768;
    /// <summary>The number's column never gets narrower than this, so that it is the same before the numbers are read.</summary>
    private const double LeastNumber = 36, MostNumber = 80;

    private readonly AdminTvSourceChannelHead _head = new();
    private readonly TextBlock _longest;

    internal AdminTvSourceChannelTable()
    {
        _longest = Kit.Decorative(AdminTvChannelTable.NumberText());
        _longest.Opacity = 0;
        Children.Add(_head);
        Children.Add(_longest);
        Kit.Named(this, "TvSourceChannelsTable", Text.T("live.channels.title"));
    }

    /// <summary>What the number's column has to hold.</summary>
    internal void SetNumbers(string longest)
    {
        if (_longest.Text == longest) return;
        _longest.Text = longest;
        InvalidateMeasure();
    }

    private IEnumerable<AdminTvSourceChannelLine> Rows => Children.OfType<AdminTvSourceChannelLine>().Where(row => row.Visibility == Visibility.Visible && row != _head);

    protected override Size MeasureOverride(Size available)
    {
        var width = double.IsFinite(available.Width) ? available.Width : 1200;
        var wide = width >= WideFrom;
        _longest.Measure(new(double.PositiveInfinity, double.PositiveInfinity));
        Kit.Show(_head, wide);
        var tracks = new AdminTvSourceChannelTracks(wide, width, Math.Clamp(Math.Ceiling(_longest.DesiredSize.Width), LeastNumber, MostNumber),
            wide ? Math.Max(32, Math.Ceiling(_head.MeasureSwitch())) : 32);
        var height = 0d;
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
            y = _head.DesiredSize.Height;
            _head.Arrange(new(0, 0, final.Width, y));
        }
        foreach (var row in Rows)
        {
            row.Arrange(new(0, y, final.Width, row.DesiredSize.Height));
            y += row.DesiredSize.Height;
        }
        _longest.Arrange(new(0, 0, _longest.DesiredSize.Width, _longest.DesiredSize.Height));
        return final;
    }
}
