using System.Text.Json;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;
using Windows.Foundation;
using Windows.System;

namespace SiloPlayer.Views.Admin;

internal static class LogsNativeUi
{
    internal static readonly Brush Violet = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 167, 139, 250));
    internal static readonly Brush VioletLine = new SolidColorBrush(Windows.UI.Color.FromArgb(82, 167, 139, 250));
    internal static Brush Brush(string key) => (Brush)Application.Current.Resources[key];
    internal static string T(string key, params (string Name, object? Value)[] values) => LogsText.T(key, values);
    private static readonly JsonSerializerOptions AttributesJsonOptions = new() { WriteIndented = true };
    internal static string FormatAttributes(Dictionary<string, JsonElement>? attrs) => JsonSerializer.Serialize(attrs ?? [], AttributesJsonOptions);
    internal static TextBlock Text(string text, double size = 14, bool muted = false, bool mono = false)
    {
        var block = new TextBlock { Text = text, FontSize = size, FontWeight = FontWeights.Normal, Foreground = Brush(muted ? "SecondaryTextBrush" : "PrimaryTextBrush"), TextWrapping = TextWrapping.Wrap, LineHeight = size <= 12 ? 16 : size <= 14 ? 20 : size * 1.5, VerticalAlignment = VerticalAlignment.Center };
        if (mono) block.FontFamily = new FontFamily("Consolas");
        return block;
    }
    internal static StackPanel Stack(double spacing = 0) => new() { Spacing = spacing };
    internal static StackPanel Inline(double spacing = 8) => new() { Orientation = Orientation.Horizontal, Spacing = spacing, VerticalAlignment = VerticalAlignment.Center };
    internal static Brush Tint(string key, double alpha)
    {
        if (Brush(key) is not SolidColorBrush source) return Brush(key);
        var color = source.Color; color.A = (byte)Math.Round(color.A * alpha); return new SolidColorBrush(color);
    }
    internal static Border Panel(UIElement child, double radius = 24, double padding = 12, bool border = false) => new()
    {
        Child = child, CornerRadius = new(radius), Padding = new(padding), Background = Tint("SurfaceBrush", border ? 0.72 : 0.90), BorderBrush = Tint("BorderBrush", border ? 0.62 : 0.72), BorderThickness = new(1)
    };
    internal static Button Button(string label, string key, string style = "OutlineButtonStyle", string? icon = null)
    {
        var button = new Button { Content = label, MinHeight = 36, Padding = icon == null ? new(16, 6, 16, 6) : new(12, 6, 12, 6), CornerRadius = new(10), FontSize = 14, FontWeight = FontWeights.Medium };
        button.Style = (Style)Application.Current.Resources[string.IsNullOrEmpty(style) ? "AccentButtonStyle" : style];
        if (icon != null) { var glyph = Icon(icon, 16, string.IsNullOrEmpty(style) ? Brush("AccentForegroundBrush") : null); if (label.Length == 0) button.Content = glyph; else { var content = Inline(8); content.Children.Add(glyph); content.Children.Add(new TextBlock { Text = label, FontSize = 14, VerticalAlignment = VerticalAlignment.Center }); button.Content = content; } }
        AutomationProperties.SetName(button, label); AutomationProperties.SetAutomationId(button, key);
        return button;
    }
    internal static TextBox Input(string placeholder, string key, double width = 320, bool mono = false)
    {
        var input = new TextBox { PlaceholderText = placeholder, Width = width, MinWidth = 80, Height = 36, FontSize = 14, Padding = new(12, 6, 12, 6), CornerRadius = new(10), Background = Brush("AppBackgroundBrush"), BorderBrush = Brush("BorderBrush") };
        if (mono) input.FontFamily = new("Consolas");
        AutomationProperties.SetName(input, placeholder); AutomationProperties.SetAutomationId(input, key);
        return input;
    }
    internal static ComboBox Select(string key, IEnumerable<(string Value, string Label)> options, double width = 170)
    {
        var select = new ComboBox { Width = width, Height = 36, FontSize = 14, CornerRadius = new(10), Background = Brush("AppBackgroundBrush"), BorderBrush = Brush("BorderBrush"), Padding = new(12, 5, 12, 5), HorizontalContentAlignment = HorizontalAlignment.Stretch };
        foreach (var (value, label) in options) select.Items.Add(new ComboBoxItem { Content = label, Tag = value });
        select.SelectedIndex = 0;
        AutomationProperties.SetAutomationId(select, key); AutomationProperties.SetName(select, T(key));
        return select;
    }
    internal static void SetSelected(ComboBox select, string? value)
    {
        var match = select.Items.Cast<ComboBoxItem>().FirstOrDefault(item => (string)item.Tag == value);
        if (match == null && !string.IsNullOrEmpty(value)) { match = new() { Content = value, Tag = value }; select.Items.Add(match); }
        select.SelectedItem = match ?? select.Items[0];
    }
    internal static string Selected(ComboBox select) => (select.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
    internal static FrameworkElement Header(string title, string subtitle, FrameworkElement? actions = null)
        => new LogsPageHeader(title, subtitle, actions);
    /// <summary>
    /// A network address reads left to right in any language (official <c>dir="ltr"</c> on the address), so an IPv6 address keeps its group order in a
    /// right-to-left page. WinUI draws no bidi isolate, so the element's own direction carries it.
    /// </summary>
    internal static T LeftToRight<T>(T element) where T : FrameworkElement { element.FlowDirection = FlowDirection.LeftToRight; return element; }
    /// <summary>An address in a column of text: left to right, and on the page's start side (Left is the start in a right-to-left page; the block hugs its text).</summary>
    internal static TextBlock Address(TextBlock text) { LeftToRight(text).HorizontalAlignment = HorizontalAlignment.Left; return text; }
    internal static StackPanel Metric(string label, string value, bool mono = false, bool ltr = false)
    {
        var metric = Stack(4); metric.Children.Add(Text(label, 12, true));
        var text = Text(string.IsNullOrEmpty(value) ? "—" : value, mono ? 12 : 14, mono: mono);
        metric.Children.Add(ltr ? Address(text) : text); return metric;
    }
    internal static TextBlock Cell(string text, bool muted = false, bool mono = false, double max = double.PositiveInfinity)
    {
        var cell = Text(text, mono ? 12 : 14, muted, mono); cell.TextWrapping = TextWrapping.NoWrap; cell.TextTrimming = TextTrimming.CharacterEllipsis; cell.MaxWidth = max; cell.HorizontalAlignment = HorizontalAlignment.Left;
        ToolTipService.SetToolTip(cell, text); return cell;
    }
    internal static UIElement Icon(string name, double size = 16, Brush? foreground = null)
    {
        var data = name switch
        {
            "x" => "M18 6 6 18 M6 6l12 12",
            "download" => "M21 15v4a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-4 M7 10l5 5 5-5 M12 15V3",
            "external-link" => "M15 3h6v6 M10 14 21 3 M21 14v5a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h5",
            "triangle-alert" => "m10.3 3.86-8.48 14.14A2 2 0 0 0 3.53 21h16.94a2 2 0 0 0 1.71-3L13.7 3.86a2 2 0 0 0-3.4 0 M12 9v4 M12 17h.01",
            "bug" => "m8 2 1.88 1.88 m4.24 0L16 2 M9 7.13V6a3 3 0 0 1 6 0v1.13 M12 20v-9 M4 5l3 3 M17 8l3-3 M2 12h6 M16 12h6 M3 19l4-4 M17 15l4 4 M8 7h8v9a4 4 0 0 1-8 0z",
            "filter-x" => "M22 3H2l8 9.46V19l4 2v-8.54 M16 16l5 5 M21 16l-5 5",
            "calendar" => "M8 2v4 M16 2v4 M3 10h18 M5 4h14a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V6a2 2 0 0 1 2-2",
            "trash-2" => "M3 6h18 M19 6l-1 14H6L5 6 M9 6V3h6v3 M10 10v6 M14 10v6",
            "circle-alert" => "M22 12a10 10 0 1 1-20 0 10 10 0 0 1 20 0 M12 8v4 M12 16h.01",
            "circle-check" => "M22 12a10 10 0 1 1-20 0 10 10 0 0 1 20 0 M8 12l3 3 5-6",
            _ => null
        };
        if (data == null) return name is "download" or "send" ? WebUiIcon.Navigation(name, size, foreground) : WebUiIcon.Create(name, size);
        var path = SiloPlayer.Controls.WebUiIcon.CreatePath(data);
        path.Stroke = foreground ?? Brush("PrimaryTextBrush"); var canvas = new Canvas { Width = 24, Height = 24 }; canvas.Children.Add(path); return new Viewbox { Width = size, Height = size, Child = canvas, IsHitTestVisible = false };
    }
    internal static Border Banner(string message, bool error = false)
    {
        var row = new Grid { ColumnSpacing = 12 }; row.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        var icon = Icon("triangle-alert"); if (icon is FrameworkElement glyph) { glyph.VerticalAlignment = VerticalAlignment.Top; glyph.Margin = new(0, 2, 0, 0); } row.Children.Add(icon);
        var label = Text(message, 14, !error); label.VerticalAlignment = VerticalAlignment.Top; if (error) label.Foreground = Brush("ErrorBrush"); Grid.SetColumn(label, 1); row.Children.Add(label);
        var panel = Panel(row, 12, 0, true); panel.Padding = new(16, 12, 16, 12); panel.Background = Tint("MutedBrush", 0.30); return panel;
    }
}

/// <summary>Flex-style header: actions wrap when the intrinsic title and action widths no longer fit.</summary>
internal sealed class LogsPageHeader : Panel
{
    private readonly StackPanel _titles = LogsNativeUi.Stack(8);
    private readonly TextBlock _heading;
    private readonly FrameworkElement? _actions;
    private bool _wrapped;
    /// <summary>
    /// The official Dashboard header's actions are <c>w-full</c> below sm: once the actions wrap under the title they span the full width instead of sitting at the end.
    /// Off by default, so every other page keeps its end-aligned actions.
    /// </summary>
    internal bool StretchActionsWhenWrapped { get; set; }
    /// <summary>
    /// Official <c>PageHeader</c> subtitle <c>max-w-[72ch]</c>: the width of 72 zeros in the subtitle's own type, which also
    /// decides when the actions wrap. Pages that have not asked for it keep the 800px limit.
    /// </summary>
    internal LogsPageHeader LimitSubtitleToMeasure()
    {
        if (_titles.Children.Count > 1 && _titles.Children[1] is TextBlock subtitle)
            subtitle.Loaded += (_, _) =>
            {
                var zeros = new TextBlock { Text = new string('0', 72), FontSize = subtitle.FontSize, FontFamily = subtitle.FontFamily };
                zeros.Measure(new(double.PositiveInfinity, double.PositiveInfinity));
                if (zeros.DesiredSize.Width <= 0) return;
                subtitle.MaxWidth = zeros.DesiredSize.Width;
                InvalidateMeasure();
            };
        return this;
    }
    internal LogsPageHeader(string title, string subtitle, FrameworkElement? actions)
    {
        Margin = new(0, 0, 0, 8);
        _heading = LogsNativeUi.Text(title, 32); _heading.FontWeight = FontWeights.Bold; _heading.LineStackingStrategy = LineStackingStrategy.BlockLineHeight; _heading.CharacterSpacing = -35;
        AutomationProperties.SetHeadingLevel(_heading, AutomationHeadingLevel.Level1);
        _titles.Children.Add(_heading);
        if (subtitle.Length > 0) { var description = LogsNativeUi.Text(subtitle, 14, true); description.MaxWidth = 800; description.LineHeight = 22.75; _titles.Children.Add(description); }
        Children.Add(_titles); _actions = actions;
        if (actions != null) Children.Add(actions);
        SiloPlayer.Controls.AdminSettingsUi.ClearActivityButton(this);
    }
    protected override Size MeasureOverride(Size available)
    {
        var width = double.IsFinite(available.Width) ? available.Width : 1560;
        var phone = (XamlRoot?.Size.Width ?? width) < 640;
        SiloPlayer.Controls.AdminSettingsUi.SizeHeading(_heading, phone ? 28 : 32);
        _titles.Measure(new(double.PositiveInfinity, double.PositiveInfinity));
        _actions?.Measure(new(double.PositiveInfinity, double.PositiveInfinity));
        _wrapped = _actions != null && _titles.DesiredSize.Width + 24 + _actions.DesiredSize.Width > width + SiloPlayer.Controls.LayoutTolerance.Fit;
        _titles.Measure(new(width, double.PositiveInfinity));
        _actions?.Measure(new(width, double.PositiveInfinity));
        var titleHeight = _titles.DesiredSize.Height; var actionHeight = _actions?.DesiredSize.Height ?? 0;
        return new(width, _wrapped ? titleHeight + 12 + actionHeight : Math.Max(titleHeight, actionHeight));
    }
    protected override Size ArrangeOverride(Size final)
    {
        var titleHeight = _titles.DesiredSize.Height;
        _titles.Arrange(new(0, 0, Math.Min(final.Width, _titles.DesiredSize.Width), titleHeight));
        if (_actions != null) { var width = StretchActionsWhenWrapped && _wrapped ? final.Width : Math.Min(final.Width, _actions.DesiredSize.Width); _actions.Arrange(new(final.Width - width, _wrapped ? titleHeight + 12 : 0, width, _actions.DesiredSize.Height)); }
        return final;
    }
}

internal sealed class LogsMetricGrid : Grid
{
    private readonly int _wideColumns, _phoneColumns;
    internal LogsMetricGrid(int wideColumns, int phoneColumns)
    {
        _wideColumns = wideColumns; _phoneColumns = phoneColumns; ColumnSpacing = 16; RowSpacing = 16;
        SizeChanged += (_, _) => Reflow(); Loaded += (_, _) => Reflow();
    }
    internal void Add(UIElement item) { Children.Add(item); Reflow(); }
    private void Reflow()
    {
        var columns = (XamlRoot?.Size.Width ?? ActualWidth) >= 640 ? _wideColumns : _phoneColumns;
        var rows = (Children.Count + columns - 1) / columns;
        if (ColumnDefinitions.Count != columns || RowDefinitions.Count != rows)
        {
            ColumnDefinitions.Clear(); RowDefinitions.Clear();
            for (var index = 0; index < columns; index++) ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            for (var index = 0; index < rows; index++) RowDefinitions.Add(new() { Height = GridLength.Auto });
        }
        for (var index = 0; index < Children.Count; index++) { SetColumn((FrameworkElement)Children[index], index % columns); SetRow((FrameworkElement)Children[index], index / columns); }
    }
}

internal sealed class LogsWrapPanel : Panel
{
    internal double Spacing { get; set; } = 8;
    internal double RowSpacing { get; set; } = double.NaN;
    internal bool GrowFields { get; set; }
    internal bool CenterItemsVertically { get; set; }
    /// <summary>One child to a row at the full width, for a panel that stacks on a phone-sized window.</summary>
    internal bool Stacked { get; set; }
    internal UIElement? TrailingActions { get; set; }
    /// <summary>How far a row may exceed the offered width before the next child wraps (layout rounding on scaled displays).</summary>
    internal const double WrapTolerance = 1;
    /// <summary>A growing child is measured again at its allocated width only when that is more than its desired width by this much.</summary>
    internal const double GrowRemeasureTolerance = 0.01;
    private readonly List<(UIElement Child, Rect Bounds)> _placements = [];
    protected override Size MeasureOverride(Size available)
    {
        _placements.Clear();
        var width = double.IsFinite(available.Width) ? Math.Max(0, available.Width) : 1560;
        var row = new List<(UIElement Child, double Basis, bool Grow)>();
        double used = 0, top = 0, occupied = 0;
        void FinishRow()
        {
            if (row.Count == 0) return;
            var remainder = Math.Max(0, width - used); var growing = row.Count(item => item.Grow);
            // flex: 1 uses a zero basis, then freezes fields at their minimum width.
            var flexible = row.Where(item => item.Grow).Select(item => item.Basis).OrderByDescending(value => value).ToArray();
            var budget = row.Where(item => item.Grow).Sum(item => item.Basis) + remainder;
            var remaining = growing; var growthWidth = remaining > 0 ? budget / remaining : 0;
            foreach (var minimum in flexible)
            {
                if (minimum <= growthWidth || remaining <= 1) break;
                budget -= minimum; remaining--; growthWidth = budget / remaining;
            }
            var sizes = new List<(UIElement Child, double Width, double Height)>();
            foreach (var item in row)
            {
                var allocated = item.Grow ? Math.Max(item.Basis, growthWidth) : item.Basis;
                // Only a growing child is measured again. A child kept at its own desired width was already measured at this
                // panel's width; measuring it again at exactly that desired width can offer it a fraction less than it needs when the
                // display is scaled (desired sizes are rounded to the pixel grid), which made a nested panel wrap and text cut off.
                // A growing child with no MinWidth gets the same treatment when its row is full (it is allocated exactly its own desired
                // width): it is measured again when it is given more room than it asked for, or clearly less (a child with a MinWidth was
                // first measured at the panel's width and must wrap or shrink to its share), but not at its own rounded desired width.
                var desired = item.Child.DesiredSize.Width;
                if (item.Grow && (allocated > desired + GrowRemeasureTolerance || allocated < desired - WrapTolerance)) item.Child.Measure(new(allocated, double.PositiveInfinity));
                sizes.Add((item.Child, allocated, item.Child.DesiredSize.Height));
            }
            var height = sizes.Max(item => item.Height); double left = 0;
            foreach (var item in sizes)
            {
                if (item.Child == TrailingActions && growing == 0) left += remainder;
                var offset = height - item.Height;
                _placements.Add((item.Child, new(left, top + (CenterItemsVertically ? offset / 2 : offset), item.Width, item.Height)));
                left += item.Width + Spacing;
            }
            occupied = Math.Max(occupied, left - Spacing); top += height + (double.IsNaN(RowSpacing) ? Spacing : RowSpacing); row.Clear(); used = 0;
        }
        foreach (var child in Children)
        {
            if (child.Visibility == Visibility.Collapsed) continue;
            child.Measure(new(width, double.PositiveInfinity));
            var element = child as FrameworkElement;
            var grow = GrowFields && child != TrailingActions && element != null && double.IsNaN(element.Width);
            var basis = Stacked ? width : Math.Min(width, grow && element!.MinWidth > 0 ? element.MinWidth : child.DesiredSize.Width);
            // One pixel of tolerance: rounded desired sizes can sum to a fraction more than the rounded width they were sized from.
            if (row.Count > 0 && used + Spacing + basis > width + WrapTolerance) FinishRow();
            if (row.Count > 0) used += Spacing;
            row.Add((child, basis, grow)); used += basis;
        }
        FinishRow();
        var gap = double.IsNaN(RowSpacing) ? Spacing : RowSpacing;
        return new(Math.Min(width, occupied), Math.Max(0, top - gap));
    }
    protected override Size ArrangeOverride(Size final)
    {
        foreach (var (child, bounds) in _placements) child.Arrange(bounds);
        return final;
    }
}

internal sealed class LogsSummaryLayout : Panel
{
    private readonly Button _action;
    private readonly List<(UIElement Child, Rect Bounds)> _placements = [];
    internal LogsSummaryLayout(Button action) { _action = action; Children.Add(action); }
    protected override Size MeasureOverride(Size available)
    {
        _placements.Clear();
        var width = double.IsFinite(available.Width) ? Math.Max(0, available.Width) : 1000;
        _action.Measure(new(width, double.PositiveInfinity));
        var metrics = Children.Where(child => child != _action).ToArray();
        foreach (var metric in metrics) metric.Measure(new(double.PositiveInfinity, double.PositiveInfinity));
        var intrinsic = metrics.Sum(metric => metric.DesiredSize.Width) + Math.Max(0, metrics.Length - 1) * 12;
        var wide = (XamlRoot?.Size.Width ?? width) >= 768;
        var beside = wide || intrinsic + 12 + _action.DesiredSize.Width <= width + SiloPlayer.Controls.LayoutTolerance.Fit;
        var metricsWidth = beside ? Math.Max(0, width - _action.DesiredSize.Width - 12) : width;
        double left = 0, top = 0, rowHeight = 0;
        var columnWidth = Math.Max(0, (metricsWidth - 60) / 6);
        for (var index = 0; index < metrics.Length; index++)
        {
            var metric = metrics[index];
            var itemWidth = wide ? columnWidth : Math.Min(metricsWidth, metric.DesiredSize.Width);
            if (index > 0 && (wide ? index % 6 == 0 : left + itemWidth > metricsWidth + SiloPlayer.Controls.LayoutTolerance.Fit)) { top += rowHeight + 12; left = 0; rowHeight = 0; }
            // A metric that keeps its own desired width is not measured again at exactly that width: desired sizes are rounded to the pixel
            // grid, so on a scaled display the second measure can offer a fraction less than the text needs.
            if (wide || itemWidth < metric.DesiredSize.Width) metric.Measure(new(itemWidth, double.PositiveInfinity));
            _placements.Add((metric, new(left, top, itemWidth, metric.DesiredSize.Height)));
            left += itemWidth + 12; rowHeight = Math.Max(rowHeight, metric.DesiredSize.Height);
        }
        var metricsHeight = top + rowHeight;
        _placements.Add((_action, new(beside ? width - _action.DesiredSize.Width : 0, beside ? 0 : metricsHeight + 12, _action.DesiredSize.Width, _action.DesiredSize.Height)));
        return new(width, beside ? Math.Max(metricsHeight, _action.DesiredSize.Height) : metricsHeight + 12 + _action.DesiredSize.Height);
    }
    protected override Size ArrangeOverride(Size final)
    {
        foreach (var (child, bounds) in _placements) child.Arrange(bounds);
        return final;
    }
}

internal sealed class LogsActionFeedback : ContentControl
{
    private readonly FrameworkElement _owner;
    private readonly TextBlock _message = LogsNativeUi.Text("", 12);
    private readonly Border _symbol = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(5) };
    private Panel? _home;
    private string? _last;
    internal LogsActionFeedback(FrameworkElement owner)
    {
        _owner = owner; Width = 356; HorizontalAlignment = HorizontalAlignment.Right; VerticalAlignment = VerticalAlignment.Bottom;
        var row = new Grid { ColumnSpacing = 8 }; row.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) }); row.Children.Add(_symbol); Grid.SetColumn(_message, 1); row.Children.Add(_message); Content = row; _message.FontWeight = FontWeights.SemiBold;
        owner.SizeChanged += (_, args) => Width = Math.Min(356, Math.Max(0, args.NewSize.Width - 48));
        Padding = new(16); Margin = new(24); CornerRadius = new(12); BorderThickness = new(1); Background = LogsNativeUi.Brush("SurfaceRaisedBrush"); BorderBrush = LogsNativeUi.Brush("BorderBrush"); Visibility = Visibility.Collapsed;
        AutomationProperties.SetAutomationId(this, "LogsActionFeedback"); AutomationProperties.SetLiveSetting(this, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        _timer.Tick += (_, _) => { _timer.Stop(); Visibility = Visibility.Collapsed; };
    }
    internal void Present(string? error, string? notice)
    {
        var message = error ?? notice;
        if (message == _last) return;
        // Expiry dismisses the toast, not the controller outcome. Only cleared state rearms it.
        _last = message;
        Show(error, notice);
    }
    internal void Show(string? error, string? notice)
    {
        // Imperative outcomes (such as picker/download failures) are new events on every call.
        var message = error ?? notice;
        if (message == null) return;
        _home ??= Parent as Panel;
        for (DependencyObject? ancestor = _owner; ancestor != null; ancestor = VisualTreeHelper.GetParent(ancestor))
            if (ancestor is AdminShellPage shell && Parent is Panel host && !ReferenceEquals(host, shell.MonitorOverlayRoot)) { host.Children.Remove(this); Grid.SetRowSpan(this, Math.Max(1, shell.MonitorOverlayRoot.RowDefinitions.Count)); shell.MonitorOverlayRoot.Children.Add(this); break; }
        Canvas.SetZIndex(this, 1001); _message.Text = message; _symbol.Child = LogsNativeUi.Icon(error == null ? "circle-check" : "circle-alert", 16); Visibility = Visibility.Visible; _timer.Stop(); _timer.Start();
    }
    internal void Clear()
    {
        _timer.Stop(); _last = null; _message.Text = ""; Visibility = Visibility.Collapsed;
        if (_home != null && Parent is Panel host && !ReferenceEquals(host, _home)) { host.Children.Remove(this); Grid.SetRowSpan(this, 1); _home.Children.Add(this); }
    }
}

internal sealed class LogsNativeTable : Grid
{
    private sealed class EntryComparer : IEqualityComparer<LogsEntry>
    {
        public static readonly EntryComparer Instance = new();

        public bool Equals(LogsEntry? first, LogsEntry? second)
        {
            if (ReferenceEquals(first, second)) return true;
            return (first, second) switch
            {
                (LogsOperationalEntry left, LogsOperationalEntry right) =>
                    (left with { Attrs = right.Attrs }) == right && SameAttributes(left.Attrs, right.Attrs),
                (LogsAuditEntry left, LogsAuditEntry right) =>
                    (left with { Changes = right.Changes }) == right && left.Changes.SequenceEqual(right.Changes),
                _ => first == second,
            };
        }

        public int GetHashCode(LogsEntry entry) => entry.Id is { } id ? StringComparer.Ordinal.GetHashCode(id) : 0;

        // The detail sheet shows JSON text, and cells also preserve numeric spelling.
        private static bool SameAttributes(Dictionary<string, JsonElement>? left, Dictionary<string, JsonElement>? right) =>
            ReferenceEquals(left, right) || (left?.Count ?? 0) == (right?.Count ?? 0) &&
            LogsNativeUi.FormatAttributes(left) == LogsNativeUi.FormatAttributes(right);
    }

    private readonly StackPanel _rows = new();
    private readonly List<Grid> _grids = [];
    private readonly List<LogsEntry> _entries = [];
    private readonly HashSet<int> _endAligned = [];
    private readonly int _columns;
    private readonly double[]? _columnMinimums;
    private readonly double _cellPadding;
    private Border? _lastRule;
    internal LogsNativeTable(IReadOnlyList<string> headers, double[] widths) : this(headers, widths, 12, false) { }

    internal LogsNativeTable(IReadOnlyList<string> headers, double[] widths, double cellPadding, bool useColumnMinimums)
    {
        _columns = widths.Length;
        _cellPadding = cellPadding;
        if (useColumnMinimums) _columnMinimums = widths;
        Children.Add(new ScrollViewer { Content = _rows, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalScrollMode = ScrollMode.Enabled, VerticalScrollMode = ScrollMode.Disabled });
        var heading = Row(headers.Select(label => (UIElement)LogsNativeUi.Cell(label)).ToArray());
        foreach (var label in heading.Children.OfType<Border>().Select(border => border.Child).OfType<TextBlock>())
        {
            label.FontWeight = FontWeights.Medium;
            if (useColumnMinimums) label.FontSize = 13;
        }
        heading.Padding = new(0, 12, 0, 12); _rows.Children.Add(Rule(heading));
    }
    internal void AlignEnd(int column)
    {
        _endAligned.Add(column);
        foreach (var row in _grids) ApplyAlignment(row, column);
    }
    private static void ApplyAlignment(Grid row, int column)
    {
        if (column >= row.Children.Count || row.Children[column] is not Border { Child: FrameworkElement child }) return;
        child.HorizontalAlignment = HorizontalAlignment.Right;
        if (child is TextBlock text) text.TextAlignment = TextAlignment.Right;
    }
    internal Grid Add(IReadOnlyList<UIElement> cells, Action? select = null, string? name = null, bool highlight = false)
    {
        var grid = Insert(_rows.Children.Count, cells, select, name, highlight);
        UpdateLastRule();
        return grid;
    }

    internal void UpdateRows<T>(IReadOnlyList<T> entries, Action<int, T> add, ScrollViewer? viewport = null) where T : LogsEntry
    {
        // Renewed sockets can replay the same entries as freshly parsed objects.
        var comparer = EntryComparer.Instance;
        if (_entries.SequenceEqual(entries, comparer))
        {
            for (var index = 0; index < entries.Count; index++) _entries[index] = entries[index];
            return;
        }
        var retained = new HashSet<LogsEntry>(entries, comparer);
        var offset = viewport?.VerticalOffset ?? 0;
        var scrollContent = viewport?.Content as UIElement;
        var anchor = offset > 0 && scrollContent != null ? FindScrollAnchor(scrollContent, offset, viewport!.ViewportHeight, retained) : default;
        var focusedRow = XamlRoot is { } root && FocusManager.GetFocusedElement(root) is Button focused
            ? _rows.Children.OfType<Border>().FirstOrDefault(row => ReferenceEquals(row.Child, focused)) : null;
        for (var index = _entries.Count - 1; index >= 0; index--)
        {
            if (retained.Contains(_entries[index])) continue;
            _entries.RemoveAt(index);
            _grids.RemoveAt(index + 1);
            _rows.Children.RemoveAt(index + 1);
        }

        for (var index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];
            if (index < _entries.Count && comparer.Equals(_entries[index], entry))
            {
                _entries[index] = entry;
                continue;
            }
            var previous = index < _entries.Count
                ? _entries.FindIndex(index, candidate => comparer.Equals(candidate, entry)) : -1;
            if (previous < 0)
            {
                add(index + 1, entry);
                _entries.Insert(index, entry);
            }
            else
            {
                // Moving the focused border itself would detach its button and drop focus.
                if (ReferenceEquals(_rows.Children[previous + 1], focusedRow))
                    for (var moved = index; moved < previous; moved++) MoveRow(index, previous);
                else MoveRow(previous, index);
                _entries[index] = entry;
            }
        }
        UpdateLastRule();
        InvalidateMeasure();
        if (anchor.Row is { } anchoredRow && viewport != null && scrollContent != null)
        {
            viewport.UpdateLayout();
            var target = offset + RowTop(anchoredRow, scrollContent) - anchor.Top;
            target = Math.Clamp(target, 0, viewport.ScrollableHeight);
            if (Math.Abs(target - viewport.VerticalOffset) > 0.01) viewport.ChangeView(null, target, null, true);
        }
        // If no visible row survives, leave the offset alone and let the viewport clamp it.
    }

    private (FrameworkElement? Row, double Top) FindScrollAnchor(UIElement scrollContent, double offset, double height, HashSet<LogsEntry> retained)
    {
        for (var index = 0; index < _entries.Count; index++)
        {
            if (!retained.Contains(_entries[index]) || _rows.Children[index + 1] is not FrameworkElement row) continue;
            var top = RowTop(row, scrollContent);
            if (top >= offset + height) break;
            if (top + row.ActualHeight > offset) return (row, top);
        }
        return default;
    }

    private static double RowTop(FrameworkElement row, UIElement scrollContent) => row.TransformToVisual(scrollContent).TransformPoint(new(0, 0)).Y;

    private void MoveRow(int from, int to)
    {
        var row = _rows.Children[from + 1];
        var grid = _grids[from + 1];
        var entry = _entries[from];
        _rows.Children.RemoveAt(from + 1);
        _rows.Children.Insert(to + 1, row);
        _grids.RemoveAt(from + 1);
        _grids.Insert(to + 1, grid);
        _entries.RemoveAt(from);
        _entries.Insert(to, entry);
    }

    internal Grid Insert(int index, IReadOnlyList<UIElement> cells, Action? select = null, string? name = null, bool highlight = false)
    {
        var grid = Row(cells);
        if (highlight) grid.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(13, 167, 139, 250));
        FrameworkElement content = grid;
        if (select != null)
        {
            var button = LogsNativeUi.Button("", name ?? "LogsRow", "GhostButtonStyle"); button.Content = grid; button.Padding = new(0); button.MinHeight = 0; button.HorizontalContentAlignment = HorizontalAlignment.Stretch; button.VerticalContentAlignment = VerticalAlignment.Stretch; button.HorizontalAlignment = HorizontalAlignment.Stretch; button.BorderThickness = new(0); button.CornerRadius = new(0);
            if (name != null) AutomationProperties.SetName(button, name); button.Click += (_, _) => select(); content = button;
        }
        if (index < _grids.Count - 1)
        {
            _grids.RemoveAt(_grids.Count - 1);
            _grids.Insert(index, grid);
        }
        var row = Rule(content);
        _rows.Children.Insert(index, row);
        SiloPlayer.Services.TextSizeWatch.Rebuilt(_rows, row);
        InvalidateMeasure();
        return grid;
    }

    private void UpdateLastRule()
    {
        var last = _grids.Count > 1 ? _rows.Children[^1] as Border : null;
        if (ReferenceEquals(last, _lastRule)) return;
        if (_lastRule != null) _lastRule.BorderThickness = new(0, 0, 0, 1);
        _lastRule = last;
        if (last != null) last.BorderThickness = new(0);
    }
    internal void AddFull(UIElement content, double height = 112)
    {
        _rows.Children.Add(new Border { Child = content, MinHeight = height, Padding = new(16), HorizontalAlignment = HorizontalAlignment.Stretch });
    }
    protected override Size MeasureOverride(Size available)
    {
        // A CSS auto table shares each column's intrinsic width across every row.
        // Excess viewport width grows columns proportionally; narrow tables scroll
        // instead of assigning a fixed, clipped remainder to the message column.
        var widths = _columnMinimums?.ToArray() ?? new double[_columns];
        if (_columnMinimums == null)
        {
            foreach (var row in _grids)
                for (var i = 0; i < row.Children.Count; i++)
                {
                    var cell = (FrameworkElement)row.Children[i];
                    cell.Measure(new(double.PositiveInfinity, double.PositiveInfinity));
                    widths[i] = Math.Max(widths[i], cell.DesiredSize.Width);
                }
        }
        // A column holds its widest cell at exactly the cell's rounded desired width, and a cell trims its text with an ellipsis: on a scaled
        // display that width can be a fraction short, so every column gets a pixel more before the share-out below. At a whole-number scale
        // nothing is added, so a table that fits its viewport exactly does not start to scroll sideways.
        var room = SiloPlayer.Controls.LayoutTolerance.ColumnRoom(XamlRoot?.RasterizationScale ?? 1);
        if (room > 0) for (var i = 0; i < widths.Length; i++) widths[i] += room;
        var intrinsic = widths.Sum();
        var width = Math.Max(intrinsic, double.IsFinite(available.Width) ? available.Width : intrinsic);
        var ratio = intrinsic > 0 ? width / intrinsic : 1;
        _rows.Width = width;
        foreach (var row in _grids)
            for (var i = 0; i < _columns; i++)
            {
                var next = Math.Max(1, widths[i] * ratio);
                if (Math.Abs(row.ColumnDefinitions[i].Width.Value - next) > 0.01) row.ColumnDefinitions[i].Width = new(next);
            }
        return base.MeasureOverride(available);
    }
    private Grid Row(IReadOnlyList<UIElement> cells)
    {
        var grid = new Grid { Padding = new(0, 8, 0, 8) };
        for (var index = 0; index < _columns; index++) grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        for (var index = 0; index < cells.Count; index++) { var cell = new Border { Child = cells[index], Padding = new(_cellPadding, 0, _cellPadding, 0), VerticalAlignment = VerticalAlignment.Center }; Grid.SetColumn(cell, index); grid.Children.Add(cell); }
        _grids.Add(grid); foreach (var column in _endAligned) ApplyAlignment(grid, column);
        return grid;
    }
    private static Border Rule(UIElement child) => new() { Child = child, BorderBrush = LogsNativeUi.Brush("BorderBrush"), BorderThickness = new(0, 0, 0, 1) };
}

internal sealed class LogsDetailSheet : Grid
{
    private Control? _previousFocus;
    private readonly Border _panel;
    private readonly TextBlock _title = LogsNativeUi.Text("", 16);
    private Panel? _homeParent;
    private int _homeIndex;
    internal bool MonospaceTitle { set => _title.FontFamily = value ? new FontFamily("Consolas") : (FontFamily)Application.Current.Resources["ThemeFontFamily"]; }
    private readonly TextBlock _description = LogsNativeUi.Text("", 14, true);
    private readonly ScrollViewer _scroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    private readonly Button _close;
    private readonly Control _pageBody;
    private readonly ContentPresenter _footer = new();
    private readonly ContentPresenter _headingLead = new();
    private readonly ContentPresenter _headingSupplement = new();
    private readonly Grid _layout;
    private readonly Grid _header;
    private readonly StackPanel _heading;
    private FrameworkElement? _headingActions;
    private Border? _barHost;
    private readonly Grid _titleHost = new() { HorizontalAlignment = HorizontalAlignment.Left };
    private readonly UIElement _titleIcon = LogsNativeUi.Icon("external-link", 14, LogsNativeUi.Brush("SecondaryTextBrush"));
    internal event Action? Closed;
    internal LogsDetailSheet(Control pageBody, double width)
    {
        _pageBody = pageBody; Visibility = Visibility.Collapsed; Background = new SolidColorBrush(Windows.UI.Color.FromArgb(128, 0, 0, 0));
        var dismiss = new Button { Background = new SolidColorBrush(Colors.Transparent), HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, BorderThickness = new(0) };
        AutomationProperties.SetName(dismiss, LogsNativeUi.T("logs.native.closeDetails")); dismiss.Click += (_, _) => Close(); Children.Add(dismiss);
        var layout = _layout = new Grid { RowSpacing = 16, TabFocusNavigation = KeyboardNavigationMode.Cycle }; layout.RowDefinitions.Add(new() { Height = GridLength.Auto }); layout.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        var heading = _heading = LogsNativeUi.Stack(6); _title.LineHeight = 24; _description.LineHeight = 20; _title.FontWeight = FontWeights.SemiBold;
        _titleHost.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        _titleHost.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        _titleHost.Children.Add(_title); _titleIcon.Opacity = .6; _titleIcon.Visibility = Visibility.Collapsed; Grid.SetColumn((FrameworkElement)_titleIcon, 1); ((FrameworkElement)_titleIcon).VerticalAlignment = VerticalAlignment.Top; ((FrameworkElement)_titleIcon).Margin = new(6, 5, 0, 0); _titleHost.Children.Add(_titleIcon);
        heading.Children.Add(_titleHost); heading.Children.Add(_description); heading.Margin = new(16, 16, 48, 16);
        _close = LogsNativeUi.Button("", "LogsDetailClose", "GhostButtonStyle", "x"); _close.Width = 32; _close.MinHeight = 32; _close.Padding = new(0); _close.UseSystemFocusVisuals = false; _close.GotFocus += (_, _) => _close.UseSystemFocusVisuals = _close.FocusState == FocusState.Keyboard; _close.HorizontalAlignment = HorizontalAlignment.Right; _close.VerticalAlignment = VerticalAlignment.Top; _close.Margin = new(0, 8, 8, 0); AutomationProperties.SetName(_close, LogsNativeUi.T("logs.native.closeDetails")); _close.Click += (_, _) => Close();
        var header = _header = new Grid();
        _headingSupplement.Visibility = Visibility.Collapsed;
        heading.Children.Add(_headingSupplement);
        header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        _headingLead.Margin = new(16, 16, 0, 0);
        _headingLead.Visibility = Visibility.Collapsed;
        header.Children.Add(_headingLead);
        Grid.SetColumn(heading, 1);
        header.Children.Add(heading);
        layout.Children.Add(header); layout.Children.Add(_close); _scroll.Padding = new(16, 0, 16, 24); Grid.SetRow(_scroll, 1); layout.Children.Add(_scroll);

        _panel = new() { Width = width, Background = LogsNativeUi.Brush("AppBackgroundBrush"), BorderBrush = LogsNativeUi.Brush("BorderBrush"), BorderThickness = new(1, 0, 0, 0), HorizontalAlignment = HorizontalAlignment.Right, Child = layout };
        Children.Add(_panel); SizeChanged += (_, args) => _panel.Width = Math.Min(width, args.NewSize.Width);
        KeyDown += (_, args) => { if (args.Key == VirtualKey.Escape) { Close(); args.Handled = true; } };
    }
    internal void AddHeadingActions(FrameworkElement actions)
    {
        _headingActions = actions;
        _header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        actions.Margin = new(4, 16, 48, 0);
        actions.VerticalAlignment = VerticalAlignment.Top;
        Grid.SetColumn(actions, 2);
        _header.Children.Add(actions);
        var rule = new Border { Height = 1, Background = LogsNativeUi.Tint("BorderBrush", 0.7), VerticalAlignment = VerticalAlignment.Bottom };
        Grid.SetColumnSpan(rule, 3);
        _header.Children.Add(rule);
    }
    internal void Show(string title, string description, UIElement content,
        FrameworkElement? footer = null, FrameworkElement? headingLead = null, Control? opener = null, FrameworkElement? headingSupplement = null,
        FrameworkElement? bar = null)
    {
        _previousFocus = opener ?? FocusManager.GetFocusedElement(XamlRoot) as Control;
        if (_homeParent == null && Parent is Panel home)
        {
            for (DependencyObject? ancestor = _pageBody; ancestor != null; ancestor = VisualTreeHelper.GetParent(ancestor))
                if (ancestor is AdminShellPage shell && !ReferenceEquals(home, shell.MonitorOverlayRoot))
                {
                    _homeParent = home; _homeIndex = home.Children.IndexOf(this); home.Children.Remove(this);
                    Grid.SetRowSpan(this, Math.Max(1, shell.MonitorOverlayRoot.RowDefinitions.Count)); Canvas.SetZIndex(this, 1000);
                    shell.MonitorOverlayRoot.Children.Add(this); break;
                }
        }
        SetContent(title, description, content, footer, headingLead, headingSupplement, bar: bar);
        Visibility = Visibility.Visible; _pageBody.IsEnabled = false; _close.Focus(FocusState.Programmatic);
    }
    internal void Update(string title, string description, UIElement content, FrameworkElement? footer = null,
        FrameworkElement? headingLead = null, FrameworkElement? headingSupplement = null, Action? titleAction = null,
        FrameworkElement? bar = null, bool titleLinkIcon = false)
    {
        var focus = FocusManager.GetFocusedElement(XamlRoot) as Control;
        var focusId = focus == null ? "" : AutomationProperties.GetAutomationId(focus) ?? "";
        var offset = _scroll.VerticalOffset;
        SetContent(title, description, content, footer, headingLead, headingSupplement, titleAction, bar, titleLinkIcon);
        DispatcherQueue.TryEnqueue(() =>
        {
            if (Visibility != Visibility.Visible || !ReferenceEquals(_scroll.Content, content)) return;
            _scroll.ChangeView(null, offset, null, true);
            if (focusId.Length > 0 && focusId != "LogsDetailClose" && !ReferenceEquals(FocusManager.GetFocusedElement(XamlRoot), focus))
            {
                Control? Find(DependencyObject parent)
                {
                    if (parent is Control control && control.IsEnabled && AutomationProperties.GetAutomationId(control) == focusId) return control;
                    for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++) if (Find(VisualTreeHelper.GetChild(parent, index)) is { } match) return match;
                    return null;
                }
                (Find(content) ?? _close).Focus(FocusState.Programmatic);
            }
        });
    }
    /// <summary>Whether this is the content on show, so an owner that changed it in place need not set it again.</summary>
    internal bool Shows(UIElement content) => Visibility == Visibility.Visible && ReferenceEquals(_scroll.Content, content);
    private void SetContent(string title, string description, UIElement? body, FrameworkElement? footer,
        FrameworkElement? lead, FrameworkElement? supplement, Action? titleAction = null, FrameworkElement? bar = null, bool titleLinkIcon = false)
    {
        if (titleAction == null) _title.Text = title;
        else
        {
            _title.Inlines.Clear();
            var titleLink = new Microsoft.UI.Xaml.Documents.Hyperlink { Foreground = _title.Foreground };
            titleLink.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = title });
            titleLink.Click += (_, _) => titleAction();
            _title.Inlines.Add(titleLink);
        }
        // The WebUI title link carries a muted external-link icon (size-3.5, opacity-60).
        _titleIcon.Visibility = titleAction != null && titleLinkIcon ? Visibility.Visible : Visibility.Collapsed;
        SetBar(bar);
        _description.Text = description;
        // With an action bar (the issue sheet) an empty description is screen-reader only, as in the WebUI, and leaves no gap.
        _description.Visibility = bar != null && description.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        _scroll.Content = body;
        if (!ReferenceEquals(_footer.Content, footer)) _footer.Content = footer;
        if (footer != null && _layout.RowDefinitions.Count == 2)
        {
            _layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
            Grid.SetRow(_footer, 2);
            _layout.Children.Add(_footer);
        }
        else if (footer == null && _layout.RowDefinitions.Count == 3)
        {
            _layout.Children.Remove(_footer);
            _layout.RowDefinitions.RemoveAt(2);
        }
        _header.ColumnSpacing = lead == null ? 0 : 12;
        _heading.Margin = new(lead == null ? 16 : 0, 16, _headingActions == null ? 48 : 0, 16);
        _headingLead.Content = lead;
        _headingLead.Visibility = lead == null ? Visibility.Collapsed : Visibility.Visible;
        _headingSupplement.Content = supplement;
        _headingSupplement.Visibility = supplement == null ? Visibility.Collapsed : Visibility.Visible;
        // The sheet moves into the shell overlay, but the page body still owns the visit.
        if (body != null) SiloPlayer.Services.TextSizeWatch.Rebuilt(_pageBody, body);
        if (footer != null) SiloPlayer.Services.TextSizeWatch.Rebuilt(_pageBody, footer);
        if (lead != null) SiloPlayer.Services.TextSizeWatch.Rebuilt(_pageBody, lead);
        if (supplement != null) SiloPlayer.Services.TextSizeWatch.Rebuilt(_pageBody, supplement);
        if (bar != null) SiloPlayer.Services.TextSizeWatch.Rebuilt(_pageBody, bar);
    }

    /// <summary>A full-width row of actions under the heading, with a rule above and below (WebUI <c>border-b bg-muted/20 px-5 py-2.5</c>).</summary>
    private void SetBar(FrameworkElement? bar)
    {
        if (bar == null)
        {
            if (_barHost == null) return;
            _header.Children.Remove(_barHost);
            _barHost = null;
            _header.RowDefinitions.Clear();
            return;
        }
        if (_barHost == null)
        {
            _header.RowDefinitions.Clear();
            _header.RowDefinitions.Add(new() { Height = GridLength.Auto });
            _header.RowDefinitions.Add(new() { Height = GridLength.Auto });
            _barHost = new Border
            {
                BorderBrush = LogsNativeUi.Tint("BorderBrush", 0.7), BorderThickness = new(0, 1, 0, 1),
                Background = LogsNativeUi.Tint("MutedBrush", 0.2), Padding = new(16, 10, 16, 10),
            };
            Grid.SetRow(_barHost, 1);
            Grid.SetColumnSpan(_barHost, 3);
            _header.Children.Add(_barHost);
        }
        if (!ReferenceEquals(_barHost.Child, bar)) _barHost.Child = bar;
    }

    internal void Close(bool restoreFocus = true)
    {
        if (Visibility == Visibility.Collapsed) return;
        Visibility = Visibility.Collapsed;
        SetContent("", "", null, null, null, null);
        _pageBody.IsEnabled = true;
        if (_homeParent != null && Parent is Panel host) { host.Children.Remove(this); Grid.SetRowSpan(this, 1); Canvas.SetZIndex(this, 0); _homeParent.Children.Insert(Math.Min(_homeIndex, _homeParent.Children.Count), this); _homeParent = null; }
        if (restoreFocus) _previousFocus?.Focus(FocusState.Programmatic);
        _previousFocus = null;
        Closed?.Invoke();
    }

    internal bool ContainsScrollTarget(DependencyObject? target)
    {
        for (var element = target; element != null; element = VisualTreeHelper.GetParent(element))
            if (ReferenceEquals(element, _scroll)) return true;
        return false;
    }
}

internal sealed class LogsDateTimeInput : Button
{
    private readonly CalendarView _calendar = new() { SelectionMode = CalendarViewSelectionMode.Single };
    private readonly TimePicker _time = new() { ClockIdentifier = "24HourClock" };
    private readonly TextBlock _label = LogsNativeUi.Cell("", true);
    private readonly Button _clear;
    private bool _syncing;
    private DateTimeOffset? _value;
    internal string Value
    {
        get => _value?.ToString("yyyy-MM-ddTHH:mm", System.Globalization.CultureInfo.InvariantCulture) ?? "";
        set { _value = DateTimeOffset.TryParse(value, out var parsed) ? parsed.ToLocalTime() : null; Update(); }
    }
    internal LogsDateTimeInput(string name, string automationId)
    {
        Width = 176; Height = 36; Style = (Style)Application.Current.Resources["OutlineButtonStyle"]; Padding = new(12, 6, 12, 6); HorizontalContentAlignment = HorizontalAlignment.Stretch;
        AutomationProperties.SetName(this, name); AutomationProperties.SetAutomationId(this, automationId);
        var content = new Grid { ColumnSpacing = 8 }; content.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); content.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) }); content.Children.Add(LogsNativeUi.Icon("calendar")); Grid.SetColumn(_label, 1); content.Children.Add(_label); Content = content;
        var flyoutContent = LogsNativeUi.Stack(12); flyoutContent.Children.Add(_calendar); var timeRow = LogsNativeUi.Inline(8); timeRow.Children.Add(_time); _clear = LogsNativeUi.Button(LogsNativeUi.T("web.common.ui.dateTimePicker.clear"), automationId + "Clear", "GhostButtonStyle"); _clear.Click += (_, _) => { _value = null; Update(); }; timeRow.Children.Add(_clear); flyoutContent.Children.Add(timeRow);
        AutomationProperties.SetName(_time, LogsNativeUi.T("web.common.ui.dateTimePicker.timeOfDay")); Flyout = new Flyout { Content = flyoutContent };
        _calendar.SelectedDatesChanged += (_, _) => { if (_syncing) return; var selected = _calendar.SelectedDates.FirstOrDefault(); _value = selected == default ? null : new DateTimeOffset(selected.Date + (_value?.TimeOfDay ?? TimeSpan.Zero), selected.Offset); Update(); };
        _time.TimeChanged += (_, _) => { if (_syncing) return; var day = _value ?? DateTimeOffset.Now; _value = new DateTimeOffset(day.Date + _time.Time, day.Offset); Update(); };
        Update();
    }
    private void Update()
    {
        _syncing = true;
        try { _calendar.SelectedDates.Clear(); if (_value != null) { _calendar.SelectedDates.Add(_value.Value); _calendar.SetDisplayDate(_value.Value); } _time.Time = _value?.TimeOfDay ?? TimeSpan.Zero; _label.Text = _value == null ? LogsNativeUi.T("web.common.ui.dateTimePicker.anyTime") : $"{SiloPlayer.Helpers.DateTimeDisplay.FormatDate(_value.Value)}, {SiloPlayer.Helpers.DateTimeDisplay.FormatTime(_value.Value, seconds: false)}"; _clear.IsEnabled = _value != null; }
        finally { _syncing = false; }
    }
}
