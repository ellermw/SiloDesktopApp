using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;
using Windows.Foundation;
using Windows.System;
using static SiloPlayer.Controls.Admin.DashboardUi;

namespace SiloPlayer.Controls.Admin;

/// <summary>
/// The weekday × hour grid of play starts (official <c>ViewingHeatmap</c>, c59798116): the compact form of a dashboard card has 16px cells,
/// the Playback tab's full form 20px cells with wider gaps. Five intensity levels
/// by share of the busiest cell's plays, one tab stop that the arrow keys, Home and End move (Ctrl for the corners), a zero-delay floating readout and an
/// accessible name per cell (official #5753: an inset ring on hover and focus, not a scale-up that outgrows the scrolling grid), and a Less/More legend. The grid keeps at least 440px and scrolls sideways below that.
/// </summary>
internal static class DashboardViewingHeatmap
{
    private const double RowHeaderWidth = 44;
    private const double MinGridWidth = 440;
    private const double CompactCellHeight = 16;
    private const double CellHeight = 20;

    /// <summary>The muted empty cell and the WebUI's chart-1 intensity ramp.</summary>
    public static SolidColorBrush LevelBrush(int level) => level switch
    {
        // The theme's muted tone can equal the card, which would hide an empty cell; a faint foreground wash keeps the grid readable.
        <= 0 => B(Mix(Muted, 0.5, Foreground), 0.35),
        1 => B(Chart(0), 0.40),
        2 => B(Chart(0), 0.70),
        3 => B(Chart(0)),
        // Both official contrast-boost tokens currently resolve to white.
        _ => B(Mix(Chart(0), 0.45, Microsoft.UI.Colors.White)),
    };

    public static FrameworkElement Create(IReadOnlyList<AdminInsightsHeatmapCell> cells, bool compact = true)
    {
        var culture = CultureInfo.CurrentCulture;
        var weekdays = AdminInsightsRules.WeekdayLabels(culture);
        var hours = AdminInsightsRules.HourLabels(culture);
        var grid = AdminInsightsRules.BuildHeatmapGrid(cells);

        var cellHeight = compact ? CompactCellHeight : CellHeight;
        var content = new Grid { ColumnSpacing = 4, RowSpacing = compact ? 2 : 4, MinWidth = MinGridWidth };
        AutomationProperties.SetName(content, AdminInsightsText.T("web.admin.insights.activity.heatmap.title"));
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(RowHeaderWidth) });
        for (var hour = 0; hour < 24; hour++) content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (var day = 0; day < 7; day++) content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(cellHeight) });

        // Hour labels every sixth column, centred over their cell; padding below as the official pb-1.
        for (var hour = 0; hour < 24; hour += 6)
        {
            var label = Text(hours[hour], 10, color: MutedForeground);
            label.HorizontalAlignment = HorizontalAlignment.Center;
            label.Margin = new Thickness(-12, 0, -12, 4);
            Grid.SetColumn(label, hour + 1);
            content.Children.Add(label);
        }
        content.RowDefinitions[0].Height = new GridLength(15 + 4);

        var readout = new HeatmapReadout();
        var cellControls = new ContentControl[7, 24];
        var active = (Day: 0, Hour: 0);
        void MoveFocus(int day, int hour)
        {
            cellControls[active.Day, active.Hour].IsTabStop = false;
            active = (day, hour);
            cellControls[day, hour].IsTabStop = true;
            cellControls[day, hour].Focus(FocusState.Keyboard);
        }

        for (var day = 0; day < 7; day++)
        {
            var rowHeader = Text(weekdays[day], 11, Medium, MutedForeground);
            rowHeader.HorizontalAlignment = HorizontalAlignment.Right;
            rowHeader.VerticalAlignment = VerticalAlignment.Center;
            rowHeader.Margin = new Thickness(0, 0, 4, 0);
            Grid.SetRow(rowHeader, day + 1);
            content.Children.Add(rowHeader);
            for (var hour = 0; hour < 24; hour++)
            {
                var (dayIndex, hourIndex) = (day, hour);
                var plays = grid.Plays(day, hour);
                var tooltip = AdminInsightsText.T("web.admin.insights.activity.heatmap.cellTooltip",
                    ("day", weekdays[day]), ("hour", hours[hour]),
                    ("plays", AdminInsightsRules.PlayCount(plays)), ("watch_time", DashboardFormat.WatchTime(grid.WatchSeconds(day, hour))));
                var swatch = new Border { CornerRadius = new CornerRadius(4), Background = LevelBrush(grid.Level(day, hour)) };
                var title = weekdays[day] + " · " + hours[hour];
                var rows = new (Windows.UI.Color? Swatch, string Label, string Value)[]
                {
                    (null, AdminInsightsText.T("web.admin.insights.activity.kpi.plays"), plays.ToString("N0", culture)),
                    (null, AdminInsightsText.T("web.admin.insights.activity.kpi.watchTime"), DashboardFormat.WatchTime(grid.WatchSeconds(day, hour))),
                };
                var hovered = false; var focused = false;
                // Inset rings, not a scale-up: a cell that grows past its box is cut by (or widens) the scrolling grid.
                void Ring()
                {
                    swatch.BorderThickness = new Thickness(hovered || focused ? 2 : 0);
                    swatch.BorderBrush = focused ? B(Res("RingColor", "#E8E8EC")) : hovered ? B(Foreground, 0.7) : null;
                }
                var cell = new ContentControl
                {
                    Content = swatch,
                    IsTabStop = day == 0 && hour == 0,
                    UseSystemFocusVisuals = false,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    VerticalContentAlignment = VerticalAlignment.Stretch,
                    Padding = new Thickness(0),
                    MinWidth = 0,
                    MinHeight = 0,
                };
                AutomationProperties.SetName(cell, tooltip);
                // The readout opens at once on hover or keyboard focus; a pointer exit does not dismiss the focused cell.
                cell.PointerEntered += (_, _) => { hovered = true; Ring(); readout.Show(cell, title, rows); };
                cell.PointerExited += (_, _) => { hovered = false; Ring(); if (!focused) readout.Hide(cell); };
                cell.LostFocus += (_, _) => { focused = false; Ring(); readout.Hide(cell); };
                cell.Unloaded += (_, _) => readout.Hide(cell);
                cell.GotFocus += (_, _) =>
                {
                    focused = cell.FocusState == FocusState.Keyboard; Ring();
                    if (focused) readout.Show(cell, title, rows);
                    if (active == (dayIndex, hourIndex)) return;
                    cellControls[active.Day, active.Hour].IsTabStop = false;
                    active = (dayIndex, hourIndex);
                    cell.IsTabStop = true;
                };
                cell.KeyDown += (_, e) =>
                {
                    var ctrl = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
                        .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
                    (int Day, int Hour)? target = e.Key switch
                    {
                        VirtualKey.Right => (dayIndex, Math.Min(23, hourIndex + 1)),
                        VirtualKey.Left => (dayIndex, Math.Max(0, hourIndex - 1)),
                        VirtualKey.Down => (Math.Min(6, dayIndex + 1), hourIndex),
                        VirtualKey.Up => (Math.Max(0, dayIndex - 1), hourIndex),
                        VirtualKey.Home => (ctrl ? 0 : dayIndex, 0),
                        VirtualKey.End => (ctrl ? 6 : dayIndex, 23),
                        _ => null,
                    };
                    if (target is not { } next) return;
                    e.Handled = true;
                    MoveFocus(next.Day, next.Hour);
                };
                cellControls[day, hour] = cell;
                Grid.SetRow(cell, day + 1);
                Grid.SetColumn(cell, hour + 1);
                content.Children.Add(cell);
            }
        }

        var scroller = new ScrollViewer
        {
            Content = content,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollMode = ScrollMode.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollMode = ScrollMode.Disabled,
        };

        var legend = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Right };
        legend.Children.Add(Text(AdminInsightsText.T("web.admin.insights.activity.heatmap.less"), 11, color: MutedForeground));
        for (var level = 0; level < 5; level++)
            legend.Children.Add(new Border { Width = 12, Height = 12, CornerRadius = new CornerRadius(3), Background = LevelBrush(level), VerticalAlignment = VerticalAlignment.Center });
        legend.Children.Add(Text(AdminInsightsText.T("web.admin.insights.activity.heatmap.more"), 11, color: MutedForeground));

        var stack = new StackPanel { Spacing = compact ? 8 : 12 };
        stack.Children.Add(scroller);
        stack.Children.Add(legend);
        return stack;
    }

    /// <summary>
    /// The floating readout of the hovered or focused cell (official <c>TooltipContent</c> holding the chart readout card): shown in a popup over the
    /// page so the scrolling grid never clips it, 4px off the cell, above it unless that leaves the window, and kept 8px in from the window edge.
    /// It takes no pointer input, so it never covers the cell under the pointer, and one readout is open at a time.
    /// </summary>
    private sealed class HeatmapReadout
    {
        private const double Gap = 4, Edge = 8;
        private readonly Popup _popup = new() { IsHitTestVisible = false, IsLightDismissEnabled = false };
        private readonly List<ScrollViewer> _scrollHosts = [];
        private ContentControl? _owner;
        private bool _placementQueued;

        public void Show(ContentControl cell, string title, IEnumerable<(Windows.UI.Color? Swatch, string Label, string Value)> rows)
        {
            if (ReferenceEquals(_owner, cell) || cell.XamlRoot is not { } root) return;
            Close();
            var card = DashboardChartChrome.Tooltip(title, rows);
            card.FlowDirection = cell.FlowDirection;
            card.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            _owner = cell;
            _popup.XamlRoot = root;
            _popup.Child = card;
            for (var parent = VisualTreeHelper.GetParent(cell); parent != null; parent = VisualTreeHelper.GetParent(parent))
            {
                if (parent is not ScrollViewer scroll) continue;
                _scrollHosts.Add(scroll);
                scroll.ViewChanged += OnViewChanged;
            }
            cell.LayoutUpdated += OnLayoutUpdated;
            // The laid-out card can be a pixel or two wider than its first measure; use its real size when available.
            card.SizeChanged += OnCardSizeChanged;
            Place();
        }

        private void OnViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
        {
            // Focus navigation itself can scroll either viewer. Keep tracking that cell instead of dismissing it.
            if (_owner?.FocusState == FocusState.Keyboard) QueuePlacement();
            else Close();
        }

        private void OnLayoutUpdated(object? sender, object e) => QueuePlacement();
        private void OnCardSizeChanged(object sender, SizeChangedEventArgs e) => QueuePlacement();

        private void QueuePlacement()
        {
            if (_placementQueued || _owner is not { } cell) return;

            // Popup changes can invalidate layout. Apply them after the current layout pass finishes.
            _placementQueued = cell.DispatcherQueue.TryEnqueue(() =>
            {
                _placementQueued = false;
                Place();
            });
        }

        private void Place()
        {
            if (_owner is not { } cell || cell.XamlRoot is not { } root || _popup.Child is not FrameworkElement card) return;
            var bounds = cell.TransformToVisual(null).TransformBounds(new Rect(0, 0, cell.ActualWidth, cell.ActualHeight));
            var visible = bounds;
            visible.Intersect(new Rect(0, 0, root.Size.Width, root.Size.Height));
            foreach (var scroll in _scrollHosts)
                visible.Intersect(scroll.TransformToVisual(null).TransformBounds(new Rect(0, 0, scroll.ActualWidth, scroll.ActualHeight)));
            if (visible.IsEmpty || visible.Width <= 0 || visible.Height <= 0)
            {
                // Focus can arrive before the cell is brought into view. Hide the card, but keep its anchor.
                if (_popup.IsOpen) _popup.IsOpen = false;
                return;
            }
            var width = card.ActualWidth > 0 ? card.ActualWidth : card.DesiredSize.Width;
            var height = card.ActualHeight > 0 ? card.ActualHeight : card.DesiredSize.Height;
            var x = Math.Clamp(bounds.Left + (bounds.Width - width) / 2, Edge, Math.Max(Edge, root.Size.Width - Edge - width));
            var above = bounds.Top - Gap - height;
            var y = above >= Edge ? above : bounds.Bottom + Gap;
            if (_popup.HorizontalOffset != x) _popup.HorizontalOffset = x;
            if (_popup.VerticalOffset != y) _popup.VerticalOffset = y;
            if (!_popup.IsOpen) _popup.IsOpen = true;
        }

        /// <summary>Closes the readout when it belongs to <paramref name="cell"/> (a later cell may already have taken it over).</summary>
        public void Hide(FrameworkElement cell) { if (ReferenceEquals(_owner, cell)) Close(); }

        private void Close()
        {
            if (_owner == null) return;
            _owner.LayoutUpdated -= OnLayoutUpdated;
            _owner = null;
            foreach (var scroll in _scrollHosts) scroll.ViewChanged -= OnViewChanged;
            _scrollHosts.Clear();
            if (_popup.Child is FrameworkElement card) card.SizeChanged -= OnCardSizeChanged;
            _popup.IsOpen = false;
            _popup.Child = null;
        }
    }
}
