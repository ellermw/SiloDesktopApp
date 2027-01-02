using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Services.Admin;
using Windows.System;
using Windows.UI.Core;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Text = SiloPlayer.Core.Services.Admin.AdminTvChannelPageText;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>The pieces the page of a channel is drawn from, over those of the Channels page (<see cref="AdminTvChannelsUi"/>).</summary>
internal static class AdminTvChannelPageUi
{
    /// <summary>The WebUI's breakpoints <c>sm</c> and <c>lg</c>, of the window's width.</summary>
    internal const double Small = 640, Wide = 1024;

    private static string? PathData(string name) => name switch
    {
        // Lucide 0.576.0.
        "ban" => "M22 12A10 10 0 1 1 2 12A10 10 0 1 1 22 12Z M4.929 4.929L19.07 19.071",
        "image-up" => "M10.3 21H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h14a2 2 0 0 1 2 2v10l-3.1-3.1a2 2 0 0 0-2.814.014L6 21 M14 19.5l3-3 3 3 M17 22v-5.5 M11 9A2 2 0 1 1 7 9A2 2 0 1 1 11 9Z",
        "search-x" => "M13.5 8.5l-5 5 M8.5 8.5l5 5 M19 11A8 8 0 1 1 3 11A8 8 0 1 1 19 11Z M21 21l-4.3-4.3",
        _ => null,
    };

    internal static Viewbox Icon(string name, double size, Brush? ink = null)
    {
        if (PathData(name) is not { } data) return Kit.Icon(name, size, ink);
        var path = WebUiIcon.CreatePath(data);
        path.Stroke = ink ?? Kit.Ink;
        var canvas = new Canvas { Width = 24, Height = 24 };
        canvas.Children.Add(path);
        return new Viewbox { Width = size, Height = size, Child = canvas, IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Center };
    }

    /// <summary>A small button with an icon before its label.</summary>
    internal static Button Action(string label, string id, string icon, string style = "OutlineButtonStyle", double height = 32)
    {
        var button = Kit.Action(label, id, style: style, height: height);
        button.Padding = new(height <= 32 ? 10 : 12, 0, height <= 32 ? 10 : 12, 0);
        Relabel(button, label, icon);
        return button;
    }

    internal static void Relabel(Button button, string label, string icon)
    {
        if (button.Tag as string == label) return;
        button.Tag = label;
        button.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = button.Height <= 32 ? 6 : 8,
            Children = { Icon(icon, 16), new TextBlock { Text = label, FontSize = 14, Foreground = Kit.Ink, VerticalAlignment = VerticalAlignment.Center } },
        };
        AutomationProperties.SetName(button, label);
    }

    /// <summary>
    /// Shows a part of a row that wraps, or takes it away. A row that is as high with it as without is given the same place as before, and then does
    /// not place what is new in it by itself.
    /// </summary>
    internal static void ShowPart(FrameworkElement part, bool shown)
    {
        if (shown == (part.Visibility == Visibility.Visible)) return;
        Kit.Show(part, shown);
        if (part.Parent is not UIElement row) return;
        row.InvalidateMeasure();
        row.InvalidateArrange();
    }

    /// <summary>What went wrong with a field, said at once.</summary>
    internal static TextBlock Problem(string id, double size = 12)
    {
        var problem = Kit.Named(Kit.Text("", size), id);
        problem.Foreground = Ui.Solid(Ui.Destructive);
        problem.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(problem, AutomationLiveSetting.Assertive);
        return problem;
    }

    /// <summary>Shows a text, or nothing when there is none.</summary>
    internal static void Say(TextBlock block, string? text)
    {
        Kit.Show(block, !string.IsNullOrEmpty(text));
        AdminSettingsUi.UpdateLiveText(block, text ?? "");
    }

    /// <summary>A label over a control: one line, as high as its letters.</summary>
    internal static TextBlock Label(string text)
    {
        var label = Kit.Text(text, medium: true);
        label.LineHeight = 14;
        label.VerticalAlignment = VerticalAlignment.Top;
        return label;
    }

    /// <summary>A control that fills its column up to a width.</summary>
    internal static Grid UpTo(double width, FrameworkElement control)
    {
        var column = new Grid();
        column.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star), MaxWidth = width });
        control.HorizontalAlignment = HorizontalAlignment.Stretch;
        column.Children.Add(control);
        return column;
    }

    internal static void Tabular(TextBlock text) => Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(text, FontNumeralAlignment.Tabular);

    internal static T Typed<T>(T control) where T : Control
    {
        AdminSettingsUi.UseInputEdge(control);
        control.CornerRadius = new(Kit.RadiusMd);
        return control;
    }

    private static readonly DependencyProperty IsRefusedProperty =
        DependencyProperty.RegisterAttached("IsRefused", typeof(bool), typeof(AdminTvChannelPageUi), new PropertyMetadata(false));

    /// <summary>The edge of a control whose value was refused, and the reason read out with it.</summary>
    internal static void SetRefused(Control control, string? reason, string? help = null)
    {
        AutomationProperties.SetHelpText(control, string.Join(" ", new[] { help, reason }.Where(text => !string.IsNullOrEmpty(text))));
        var refused = !string.IsNullOrEmpty(reason);
        if (control.GetValue(IsRefusedProperty) is bool was && was == refused) return;
        control.SetValue(IsRefusedProperty, refused);
        control.BorderBrush = refused ? Ui.Solid(Ui.Destructive) : Ui.Brush("InputBorderBrush");
    }
}

/// <summary>Controls that are 44 high below 1024, where the WebUI gives them room for a finger.</summary>
internal sealed class AdminTvChannelPageTouch
{
    private readonly List<(Control Control, double Height)> _controls = [];
    private bool _narrow;

    internal T Add<T>(T control) where T : Control
    {
        _controls.Add((control, control.Height));
        if (_narrow) Size(control, 44);
        return control;
    }

    internal void Fit(double window)
    {
        var narrow = window < AdminTvChannelPageUi.Wide;
        if (_narrow == narrow) return;
        _narrow = narrow;
        foreach (var (control, height) in _controls) Size(control, narrow ? 44 : height);
    }

    private static void Size(Control control, double height)
    {
        control.Height = height;
        // The text of a box stands at its top.
        if (control is TextBox) control.Padding = AdminTvChannelPageInput.Room(height);
    }
}

/// <summary>
/// Placeholders over controls that are there already: what is drawn before the channel is read has the exact place and size of what comes.
/// </summary>
internal sealed class AdminTvChannelPageCover
{
    private readonly List<(ContentControl Real, Border Skeleton)> _parts = [];
    private readonly List<Control> _disclosures = [];

    internal bool Covers { get; private set; } = true;

    internal Grid Over(FrameworkElement real, double height, double width = double.NaN, double radius = 10)
    {
        var skeleton = AdminSettingsUi.Skeleton(height, width);
        skeleton.CornerRadius = new(radius);
        skeleton.VerticalAlignment = VerticalAlignment.Center;
        var holder = new ContentControl
        {
            Content = real, IsTabStop = false, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
        };
        AutomationProperties.SetAccessibilityView(holder, AccessibilityView.Raw);
        _parts.Add((holder, skeleton));
        Set(holder, skeleton, Covers);
        return new Grid { Children = { holder, skeleton }, VerticalAlignment = VerticalAlignment.Top };
    }

    internal void Hold(Control disclosure)
    {
        if (!Covers) return;
        disclosure.IsEnabled = false;
        _disclosures.Add(disclosure);
    }

    internal void Lift()
    {
        if (!Covers) return;
        Covers = false;
        foreach (var (real, skeleton) in _parts) Set(real, skeleton, false);
        foreach (var disclosure in _disclosures) disclosure.IsEnabled = true;
    }

    private static void Set(ContentControl real, Border skeleton, bool covered)
    {
        real.IsEnabled = !covered;
        real.Opacity = covered ? 0 : 1;
        real.IsHitTestVisible = !covered;
        Kit.Show(skeleton, covered);
    }
}

/// <summary>A box the administrator types in. What the page itself puts there is not taken for typing.</summary>
internal sealed class AdminTvChannelPageInput
{
    private bool _writing;

    internal TextBox Box { get; }

    internal AdminTvChannelPageInput(string id, string name, int length, Action<string> typed, bool number = false)
    {
        Box = AdminTvChannelPageUi.Typed(LogsNativeUi.Input("", id, double.NaN));
        Box.MinWidth = 0;
        Box.MinHeight = 0;
        Box.Padding = Room(36);
        Box.MaxLength = length;
        AutomationProperties.SetName(Box, name);
        if (number) Box.InputScope = new() { Names = { new(Microsoft.UI.Xaml.Input.InputScopeNameValue.Number) } };
        else Box.TextReadingOrder = TextReadingOrder.DetectFromContent;
        // It is raised inside the assignment, so the page's own writes are told apart.
        Box.TextChanging += (_, args) => { if (!_writing && args.IsContentChanging) typed(Box.Text); };
    }

    /// <summary>The text of a box stands at its top: this puts its letters in the middle.</summary>
    internal static Thickness Room(double height) => new(12, (height - 22) / 2, 12, (height - 28) / 2);

    internal void Show(string text, bool enabled)
    {
        if (Box.Text != text)
        {
            _writing = true;
            try { Box.Text = text; }
            finally { _writing = false; }
        }
        if (Box.IsEnabled != enabled) Box.IsEnabled = enabled;
    }
}

/// <summary>A choice of a menu; one without a value is the heading of those after it.</summary>
internal readonly record struct AdminTvChannelPageOption(string? Value, string Label);

/// <summary>A select. Its box keeps its width whatever is chosen, and a menu that is open is not built again under the pointer.</summary>
internal sealed class AdminTvChannelPageSelect
{
    private readonly AdminTvChannelPageTouch _touch;
    private IReadOnlyList<AdminTvChannelPageOption> _options = [];
    private bool _writing;

    internal ComboBox Box { get; }

    internal AdminTvChannelPageSelect(string id, string name, Action<string> chosen, Action redraw, AdminTvChannelPageTouch touch)
    {
        _touch = touch;
        Box = touch.Add(AdminTvChannelPageUi.Typed(AdminSettingsUi.Select(name, id, [])));
        Box.Width = double.NaN;
        Box.HorizontalAlignment = HorizontalAlignment.Stretch;
        Box.SelectionChanged += (_, _) => { if (!_writing && Box.SelectedItem is ComboBoxItem { Tag: string value }) chosen(value); };
        Box.DropDownClosed += (_, _) => redraw();
    }

    internal void Show(IReadOnlyList<AdminTvChannelPageOption> options, string? value, bool enabled)
    {
        _writing = true;
        try
        {
            if (!Box.IsDropDownOpen && !_options.SequenceEqual(options))
            {
                _options = [.. options];
                Box.Items.Clear();
                foreach (var option in options) Box.Items.Add(Item(option));
            }
            if (!Box.IsDropDownOpen)
            {
                var item = Box.Items.Cast<ComboBoxItem>().FirstOrDefault(item => item.Tag as string is { } tag && tag == value);
                if (!ReferenceEquals(Box.SelectedItem, item)) Box.SelectedItem = item;
            }
        }
        finally { _writing = false; }
        if (Box.IsEnabled != enabled) Box.IsEnabled = enabled;
    }

    private ComboBoxItem Item(AdminTvChannelPageOption option)
    {
        var item = new ComboBoxItem { Content = option.Label, Tag = option.Value, CornerRadius = new(6), MinHeight = 32 };
        if (option.Value == null)
        {
            item.IsEnabled = false;
            item.FontSize = 12;
        }
        AutomationProperties.SetName(item, option.Label);
        return item;
    }
}

/// <summary>A switch with its label beside it, one height with a line of text. A press on the label turns it too.</summary>
internal sealed class AdminTvChannelPageSwitch : StackPanel
{
    private readonly Action<bool> _turned;
    private bool _on;

    internal ToggleSwitch Box { get; }

    internal AdminTvChannelPageSwitch(string id, string label, Action<bool> turned)
    {
        _turned = turned;
        Orientation = Orientation.Horizontal;
        Spacing = 8;
        VerticalAlignment = VerticalAlignment.Top;
        // As wide as its track and as high as a line: the template keeps room for words that it does not have, and 9 above and below.
        Box = Kit.Named(new ToggleSwitch { OnContent = "", OffContent = "", MinWidth = 0, Width = 32, Margin = new(0, -9, 0, -9), VerticalAlignment = VerticalAlignment.Center }, id, label);
        Box.Toggled += (_, _) => Turn(Box.IsOn);
        var text = Kit.Decorative(Kit.Text(label, wrap: false, medium: true));
        text.Tapped += (_, _) => { if (Box.IsEnabled) Box.IsOn = !Box.IsOn; };
        Children.Add(Box);
        Children.Add(text);
    }

    private void Turn(bool on)
    {
        if (on == _on) return;
        _on = on;
        _turned(on);
    }

    internal void Show(bool on, bool enabled)
    {
        _on = on;
        if (Box.IsOn != on) Box.IsOn = on;
        if (Box.IsEnabled != enabled) Box.IsEnabled = enabled;
    }
}

/// <summary>An amount in percent on a slider, with the value at the end of its label. Every step is an edit of the draft.</summary>
internal sealed class AdminTvChannelPageAmount : StackPanel
{
    private readonly TextBlock _label;
    private readonly TextBlock _read = AdminTvChannelPageUi.Label("");
    private int _value = int.MinValue;
    private bool _writing;

    internal Slider Slider { get; }

    internal AdminTvChannelPageAmount(string id, string label, int minimum, int maximum, int step, Action<int> changed)
    {
        Spacing = 12;
        VerticalAlignment = VerticalAlignment.Top;
        _label = AdminTvChannelPageUi.Label(label);
        _read.Foreground = Kit.Muted;
        AdminTvChannelPageUi.Tabular(_read);
        Kit.Decorative(_label);
        Kit.Decorative(_read);
        var head = new Grid { ColumnSpacing = 12 };
        head.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        head.Children.Add(_label);
        Grid.SetColumn(_read, 1);
        head.Children.Add(_read);
        Slider = Kit.Named(new Slider
        {
            Minimum = minimum, Maximum = maximum, StepFrequency = step, SmallChange = step, LargeChange = step * 10, IsThumbToolTipEnabled = false, MinWidth = 0,
        }, id, label);
        Slider.ValueChanged += (_, args) =>
        {
            var next = (int)Math.Round(args.NewValue);
            // A stored value the slider cannot show is not an edit.
            if (_writing || next == _value) return;
            Read(next);
            changed(next);
        };
        // The template covers the arrows, the pages, Home and End; an arrow with Shift moves ten steps in the WebUI.
        Slider.PreviewKeyDown += (_, args) =>
        {
            if (args.Key is not (VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down)
                || !InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down)) return;
            args.Handled = true;
            var up = args.Key == VirtualKey.Up || args.Key == (FlowDirection == FlowDirection.RightToLeft ? VirtualKey.Left : VirtualKey.Right);
            Slider.Value = Math.Clamp(Slider.Value + (up ? 10 : -10) * step, minimum, maximum);
        };
        Children.Add(head);
        Children.Add(Slider);
    }

    private void Read(int value)
    {
        _value = value;
        Kit.SetText(_read, Text.T("channels.screenLogo.percent", ("value", value)));
    }

    internal void Show(string label, int value, bool enabled)
    {
        if (_label.Text != label)
        {
            _label.Text = label;
            AutomationProperties.SetName(Slider, label);
        }
        Read(value);
        if (Math.Abs(Slider.Value - value) > .001)
        {
            _writing = true;
            try { Slider.Value = value; }
            finally { _writing = false; }
        }
        if (Slider.IsEnabled != enabled) Slider.IsEnabled = enabled;
    }
}

/// <summary>A label, a control, what stands under it, and at the end why its value was refused.</summary>
internal sealed class AdminTvChannelPageField : StackPanel
{
    private readonly Control? _control;
    private readonly string? _help;
    private readonly TextBlock _problem;

    internal TextBlock Label { get; }

    /// <param name="control">What carries the refusal; <paramref name="view"/> holds it.</param>
    internal AdminTvChannelPageField(string label, FrameworkElement view, Control? control, string? help = null, params FrameworkElement[] below)
    {
        _control = control;
        _help = help;
        Spacing = 6;
        VerticalAlignment = VerticalAlignment.Top;
        Label = AdminTvChannelPageUi.Label(label);
        Children.Add(Label);
        Children.Add(view);
        if (help != null) Children.Add(Kit.Text(help, 12, muted: true));
        foreach (var part in below) Children.Add(part);
        _problem = AdminTvChannelPageUi.Problem((control == null ? "" : AutomationProperties.GetAutomationId(control)) + "Error");
        Children.Add(_problem);
        if (control != null && help != null) AutomationProperties.SetHelpText(control, help);
    }

    internal void Say(string? problem, bool marked = true)
    {
        AdminTvChannelPageUi.Say(_problem, problem);
        if (_control != null) AdminTvChannelPageUi.SetRefused(_control, marked ? problem : null, _help);
    }
}

/// <summary>A sentence under a field, with a button that puts another value in it when there is one.</summary>
internal sealed class AdminTvChannelPageNote : Grid
{
    private readonly TextBlock _text;
    private readonly Button _action;

    internal AdminTvChannelPageNote(string id, Action press, AdminTvChannelPageTouch touch)
    {
        Visibility = Visibility.Collapsed;
        _text = Kit.Polite(Kit.Named(Kit.Text("", 12, muted: true), id));
        _text.TextReadingOrder = TextReadingOrder.DetectFromContent;
        _action = touch.Add(Kit.Action("", id + "Use", height: 28));
        _action.Click += (_, _) => press();
        Children.Add(new LogsWrapPanel { Spacing = 8, RowSpacing = 4, CenterItemsVertically = true, Children = { _text, _action } });
    }

    /// <summary>Takes the room of a note that is expected, before it is known.</summary>
    internal void Hold(AdminTvSourceNote note)
    {
        Show(note.Note, note.Action, enabled: false);
        Opacity = 0;
    }

    internal void Show(string? text, string? action, bool enabled, bool warns = false)
    {
        Opacity = 1;
        Kit.Show(this, !string.IsNullOrEmpty(text));
        AdminSettingsUi.UpdateLiveText(_text, text ?? "");
        _text.Foreground = warns ? Ui.Brush("WarningLabelBrush") : Kit.Muted;
        AdminTvChannelPageUi.ShowPart(_action, action != null);
        if (action != null) Kit.Relabel(_action, action);
        _action.IsEnabled = enabled;
    }
}

/// <summary>Fields in columns, in their order. A field that is not shown leaves no gap, and one that is wide has a row of its own.</summary>
internal sealed class AdminTvChannelPageColumns : Grid
{
    private readonly HashSet<UIElement> _wide = [];

    internal void Add(FrameworkElement field, bool wide = false)
    {
        if (wide) _wide.Add(field);
        Children.Add(field);
    }

    internal void SetColumns(params (GridLength Width, double Most)[] columns)
    {
        if (ColumnDefinitions.Count == columns.Length && columns.Select((column, at) => ColumnDefinitions[at].Width == column.Width && ColumnDefinitions[at].MaxWidth == column.Most).All(same => same)) return;
        ColumnDefinitions.Clear();
        foreach (var (width, most) in columns) ColumnDefinitions.Add(new() { Width = width, MaxWidth = most });
        Place();
    }

    /// <summary>Equal columns.</summary>
    internal void SetColumns(int count) => SetColumns([.. Enumerable.Repeat((new GridLength(1, GridUnitType.Star), double.PositiveInfinity), count)]);

    /// <summary>Puts the fields that are shown in their cells.</summary>
    internal void Place()
    {
        var columns = Math.Max(1, ColumnDefinitions.Count);
        var (row, column) = (0, 0);
        foreach (var child in Children)
        {
            if (child.Visibility == Visibility.Collapsed) continue;
            var field = (FrameworkElement)child;
            var span = _wide.Contains(child) ? columns : 1;
            if (column + span > columns) (row, column) = (row + 1, 0);
            if (GetRow(field) != row) SetRow(field, row);
            if (GetColumn(field) != column) SetColumn(field, column);
            if (GetColumnSpan(field) != span) SetColumnSpan(field, span);
            column += span;
        }
        var rows = column > 0 ? row + 1 : row;
        while (RowDefinitions.Count < rows) RowDefinitions.Add(new() { Height = GridLength.Auto });
        while (RowDefinitions.Count > rows) RowDefinitions.RemoveAt(RowDefinitions.Count - 1);
    }
}

/// <summary>The panels of the page: <c>surface-panel rounded-2xl p-4 sm:p-5</c>.</summary>
internal sealed class AdminTvChannelPagePanels
{
    private readonly List<Border> _panels = [];
    private double _padding = 20;

    internal Border Add(UIElement content, string id, string name)
    {
        var panel = Kit.Named(Kit.Panel(content, Kit.Radius2Xl, _padding), id, name);
        _panels.Add(panel);
        return panel;
    }

    internal void Fit(double window)
    {
        var padding = window >= AdminTvChannelPageUi.Small ? 20d : 16d;
        if (_padding == padding) return;
        _padding = padding;
        foreach (var panel in _panels) panel.Padding = new(padding);
    }
}

/// <summary>The head of a panel: its title, and what belongs at its end.</summary>
internal static class AdminTvChannelPageHeading
{
    internal static TextBlock Title(string text)
    {
        var title = Kit.Text(text, 16);
        title.LineHeight = 24;
        title.FontWeight = FontWeights.SemiBold;
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level2);
        return title;
    }

    internal static AdminTvChannelPageEnds Row(string text, FrameworkElement end) => new(Title(text), end, 16, 8);
}

/// <summary>
/// One thing at the start of a line and another at its end; where they do not fit beside each other, the second is under the first (CSS
/// <c>flex flex-wrap justify-between</c>).
/// </summary>
internal sealed class AdminTvChannelPageEnds : Panel
{
    private readonly FrameworkElement _start, _end;
    private readonly double _gap, _rowGap;
    private readonly bool _middle;
    private bool _under;

    internal AdminTvChannelPageEnds(FrameworkElement start, FrameworkElement end, double gap, double rowGap, bool middle = true)
    {
        (_start, _end, _gap, _rowGap, _middle) = (start, end, gap, rowGap, middle);
        Children.Add(start);
        Children.Add(end);
    }

    protected override Windows.Foundation.Size MeasureOverride(Windows.Foundation.Size available)
    {
        var endless = new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity);
        _start.Measure(endless);
        _end.Measure(endless);
        var gap = _end.DesiredSize.Width > 0 ? _gap : 0;
        var width = double.IsFinite(available.Width) ? available.Width : _start.DesiredSize.Width + gap + _end.DesiredSize.Width;
        _under = gap > 0 && _start.DesiredSize.Width + gap + _end.DesiredSize.Width > width + LayoutTolerance.Fit;
        if (_under && _end.DesiredSize.Width > width) _end.Measure(new(width, double.PositiveInfinity));
        var room = _under ? width : width - gap - _end.DesiredSize.Width;
        // A start that stays beside keeps all it needs: a text given a fraction less than its width is cut short.
        if (!_under && gap > 0) room = Math.Max(room, _start.DesiredSize.Width);
        _start.Measure(new(Math.Max(0, room), double.PositiveInfinity));
        return new(width, _under ? _start.DesiredSize.Height + _rowGap + _end.DesiredSize.Height : Math.Max(_start.DesiredSize.Height, _end.DesiredSize.Height));
    }

    protected override Windows.Foundation.Size ArrangeOverride(Windows.Foundation.Size final)
    {
        var (start, end) = (_start.DesiredSize, _end.DesiredSize);
        var room = _under ? final.Width : Math.Max(end.Width > 0 ? start.Width : 0, final.Width - end.Width - (end.Width > 0 ? _gap : 0));
        double Top(double height) => _middle && !_under ? Math.Max(0, (final.Height - height) / 2) : 0;
        _start.Arrange(new(0, Top(start.Height), room, start.Height));
        _end.Arrange(new(_under ? 0 : Math.Max(0, final.Width - end.Width), _under ? start.Height + _rowGap : Top(end.Height), Math.Min(final.Width, end.Width), end.Height));
        return final;
    }
}

/// <summary>
/// A panel that opens (WebUI <c>RefusableSection</c> with <c>PanelSummary</c>): its title, and while it is closed the facts most often looked for in it.
/// A refusal inside opens it, and nothing but the administrator closes it. It opens and closes at once.
/// </summary>
internal sealed class AdminTvChannelPageSection
{
    private readonly AdminTvChannelPageDisclosure _head;
    private readonly TextBlock _facts;
    private readonly Grid _factsPlace;
    private readonly Microsoft.UI.Xaml.Shapes.Path _closed = Mark("M1 0L8 5L1 10Z"), _opened = Mark("M0 1L10 1L5 8Z");
    private readonly FrameworkElement _content;
    private readonly string _title;
    private bool _refused;

    internal StackPanel Root { get; } = new();
    internal bool IsOpen { get; private set; }
    /// <summary>What it holds is looked at now.</summary>
    internal Action? Opened { get; set; }

    internal AdminTvChannelPageSection(string title, string id, FrameworkElement content, AdminTvChannelPageCover cover)
    {
        (_title, _content) = (title, content);
        var mark = new Grid { Width = 10, Height = 10, Margin = new(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center, Children = { _closed, _opened } };
        var name = AdminTvChannelPageHeading.Title(title);
        name.TextWrapping = TextWrapping.NoWrap;
        _facts = Kit.Named(Kit.Text("", muted: true), id + "Facts");
        _facts.TextReadingOrder = TextReadingOrder.DetectFromContent;
        // As wide as what is said, so that it is under the title only when that will be.
        _factsPlace = cover.Over(_facts, 14);
        var line = new LogsWrapPanel
        {
            Spacing = 12, RowSpacing = 2, CenterItemsVertically = true,
            Children = { new StackPanel { Orientation = Orientation.Horizontal, Children = { mark, name } }, _factsPlace },
        };
        _head = Kit.Named(new AdminTvChannelPageDisclosure(this) { Content = line }, id + "Head", title);
        cover.Hold(_head);
        _head.Click += (_, _) => Open(!IsOpen);
        Root.Children.Add(_head);
        Root.Children.Add(content);
        Kit.Show(content, false);
        Kit.Show(_opened, false);
    }

    private static Microsoft.UI.Xaml.Shapes.Path Mark(string data)
    {
        var mark = WebUiIcon.CreatePath(data);
        mark.StrokeThickness = 0;
        mark.Fill = Kit.Ink;
        return mark;
    }

    internal void Fit(double window) => _head.MinHeight = window < AdminTvChannelPageUi.Wide ? 44 : 0;

    internal void Open(bool open)
    {
        if (IsOpen == open) return;
        IsOpen = open;
        Kit.Show(_content, open);
        Kit.Show(_opened, open);
        Kit.Show(_closed, !open);
        AdminTvChannelPageUi.ShowPart(_factsPlace, !open && _facts.Text.Length > 0);
        Describe();
        _head.Report(open);
        if (open) Opened?.Invoke();
    }

    /// <param name="refused">A value inside is refused now.</param>
    internal void Show(string facts, bool refused)
    {
        Kit.SetText(_facts, facts);
        AdminTvChannelPageUi.ShowPart(_factsPlace, !IsOpen && facts.Length > 0);
        Describe();
        if (refused == _refused) return;
        _refused = refused;
        if (refused) Open(true);
    }

    private void Describe()
    {
        var facts = IsOpen ? "" : _facts.Text;
        if (AutomationProperties.GetHelpText(_head) != facts) AutomationProperties.SetHelpText(_head, facts);
        AutomationProperties.SetName(_head, _title);
    }
}

/// <summary>The line that opens and closes a section. To a screen reader it is something that expands.</summary>
internal sealed class AdminTvChannelPageDisclosure : Button
{
    private static readonly Lazy<ControlTemplate> Shape = new(() => (ControlTemplate)XamlReader.Load(
        """
        <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" TargetType="Button">
            <Border Background="Transparent">
                <ContentPresenter Content="{TemplateBinding Content}" HorizontalAlignment="Stretch" VerticalAlignment="Center" />
            </Border>
        </ControlTemplate>
        """));

    private readonly AdminTvChannelPageSection _section;

    internal AdminTvChannelPageDisclosure(AdminTvChannelPageSection section)
    {
        _section = section;
        Template = Shape.Value;
        MinHeight = 0;
        MinWidth = 0;
        Padding = new(0);
        CornerRadius = new(Kit.RadiusMd);
        UseSystemFocusVisuals = true;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    internal void Report(bool open)
    {
        if (FrameworkElementAutomationPeer.FromElement(this) is { } peer)
            peer.RaisePropertyChangedEvent(ExpandCollapsePatternIdentifiers.ExpandCollapseStateProperty,
                open ? ExpandCollapseState.Collapsed : ExpandCollapseState.Expanded, open ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed);
    }

    private sealed partial class Peer(AdminTvChannelPageDisclosure owner) : ButtonAutomationPeer(owner), IExpandCollapseProvider
    {
        public ExpandCollapseState ExpandCollapseState => owner._section.IsOpen ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed;
        public void Expand() { if (owner.IsEnabled) owner._section.Open(true); }
        public void Collapse() { if (owner.IsEnabled) owner._section.Open(false); }
        protected override object GetPatternCore(PatternInterface pattern) => pattern == PatternInterface.ExpandCollapse ? this : base.GetPatternCore(pattern);
    }
}
