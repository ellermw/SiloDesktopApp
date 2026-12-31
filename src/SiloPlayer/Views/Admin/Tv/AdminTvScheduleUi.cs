using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>The pieces the schedule section of a channel is drawn from, over those of the Channels page (<see cref="AdminTvChannelsUi"/>).</summary>
internal static class AdminTvScheduleUi
{
    /// <summary>The WebUI's breakpoints <c>sm</c>, <c>md</c> and <c>lg</c>, of the window's width.</summary>
    internal const double Small = 640, Medium = 768, Wide = 1024;
    /// <summary>A window lower than this keeps its room: the preview scrolls away.</summary>
    internal const double Tall = 640;

    internal static TextBlock Heading(string text, double size, AutomationHeadingLevel level)
    {
        var heading = Kit.Text(text, size);
        heading.LineHeight = size > 14 ? 24 : 20;
        heading.FontWeight = FontWeights.SemiBold;
        AutomationProperties.SetHeadingLevel(heading, level);
        return heading;
    }

    /// <summary>A label over a control: one line, as high as its letters.</summary>
    internal static TextBlock Label(string text)
    {
        var label = Kit.Text(text, medium: true);
        label.LineHeight = 16;
        label.VerticalAlignment = VerticalAlignment.Top;
        return label;
    }

    /// <summary>Text the library or an administrator wrote: its own script decides its direction.</summary>
    internal static TextBlock Foreign(this TextBlock text)
    {
        text.TextReadingOrder = TextReadingOrder.DetectFromContent;
        return text;
    }

    /// <summary>What was refused, or why something cannot be saved, said at once.</summary>
    internal static TextBlock Problem(string id)
    {
        var problem = Kit.Named(Kit.Text("", 12), id);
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

    /// <summary>A control that fills its column up to a width.</summary>
    internal static Grid UpTo(double width, FrameworkElement control)
    {
        var column = new Grid();
        column.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star), MaxWidth = width });
        control.HorizontalAlignment = HorizontalAlignment.Stretch;
        column.Children.Add(control);
        return column;
    }

    /// <summary>Puts the views in a panel in this order. One that is there already, and may have the keyboard's focus, is not taken out.</summary>
    internal static void Arrange(UIElementCollection children, IReadOnlyList<UIElement> views)
    {
        for (var at = 0; at < views.Count; at++)
        {
            if (at < children.Count && ReferenceEquals(children[at], views[at])) continue;
            children.Remove(views[at]);
            children.Insert(at, views[at]);
        }
        while (children.Count > views.Count) children.RemoveAt(children.Count - 1);
    }
}

/// <summary>Controls that are 44 high below 1024, where the WebUI gives them room for a finger.</summary>
internal sealed class AdminTvScheduleTouch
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
        var narrow = window < AdminTvScheduleUi.Wide;
        if (_narrow == narrow) return;
        _narrow = narrow;
        foreach (var (control, height) in _controls) Size(control, narrow ? 44 : height);
    }

    private static void Size(Control control, double height)
    {
        control.Height = height;
        // The text of a box stands at its top.
        if (control is TextBox) control.Padding = AdminTvScheduleInput.Room(height);
    }
}

/// <summary>A box the administrator types in. What the section itself puts there is not taken for typing.</summary>
internal sealed class AdminTvScheduleInput
{
    private readonly int _length;
    private bool _writing;

    internal TextBox Box { get; }

    internal AdminTvScheduleInput(string id, string name, string hint, int length, Action<string> typed)
    {
        _length = length;
        Box = AdminSettingsUi.UseInputEdge(AdminSettingsUi.Input(name, id, hint));
        Box.Width = double.NaN;
        Box.MinHeight = 0;
        Box.Padding = Room(36);
        Box.MaxLength = length;
        Box.TextReadingOrder = TextReadingOrder.DetectFromContent;
        // It is raised inside the assignment, so the section's own writes are told apart.
        Box.TextChanging += (_, args) => { if (!_writing && args.IsContentChanging) typed(Box.Text); };
    }

    /// <summary>The text of a box stands at its top: this puts its letters in the middle.</summary>
    internal static Thickness Room(double height) => new(12, (height - 22) / 2, 12, (height - 28) / 2);

    internal void Show(string text)
    {
        if (Box.Text == text) return;
        _writing = true;
        try
        {
            // What is stored can be longer than what may be typed. Cut short it would read as an edit.
            if (text.Length > _length && _length > 0) Box.MaxLength = 0;
            Box.Text = text;
            Box.MaxLength = _length;
        }
        finally { _writing = false; }
    }

    /// <summary>The edge of a box whose value was refused, and the reason read out with it.</summary>
    internal void Refuse(string? reason)
    {
        if (AutomationProperties.GetHelpText(Box) == (reason ?? "")) return;
        AutomationProperties.SetHelpText(Box, reason ?? "");
        Box.BorderBrush = string.IsNullOrEmpty(reason) ? Ui.Brush("InputBorderBrush") : Ui.Solid(Ui.Destructive);
    }
}

/// <summary>A label, a select, and a line on what the choice does.</summary>
internal sealed class AdminTvScheduleField : StackPanel
{
    private readonly TextBlock _help = Kit.Text("", 12, muted: true);

    internal AdminTvSelect Select { get; }

    internal AdminTvScheduleField(string id, string label, AdminTvScheduleTouch touch, Action<string> chosen)
    {
        Spacing = 6;
        VerticalAlignment = VerticalAlignment.Top;
        Select = new(id, label, double.NaN);
        touch.Add(AdminSettingsUi.UseInputEdge(Select.Box));
        Select.Chosen += chosen;
        _help.MaxWidth = 288;
        _help.HorizontalAlignment = HorizontalAlignment.Left;
        Children.Add(AdminTvScheduleUi.Label(label));
        Children.Add(AdminTvScheduleUi.UpTo(288, Select.Box));
        Children.Add(_help);
        Kit.Show(_help, false);
    }

    internal void Show(IReadOnlyList<(string Value, string Label)> options, string value, string help = "")
    {
        Select.Set(options, value);
        Kit.SetText(_help, help);
        Kit.Show(_help, help.Length > 0);
        if (AutomationProperties.GetHelpText(Select.Box) != help) AutomationProperties.SetHelpText(Select.Box, help);
    }
}

/// <summary>A switch with its label beside it, one height with a line of text. A press on the label turns it too.</summary>
internal sealed class AdminTvScheduleSwitch : StackPanel
{
    private readonly Action<bool> _turned;
    private bool _on;

    internal ToggleSwitch Box { get; }

    internal AdminTvScheduleSwitch(string id, string label, Action<bool> turned)
    {
        _turned = turned;
        Orientation = Orientation.Horizontal;
        Spacing = 8;
        HorizontalAlignment = HorizontalAlignment.Left;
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

    internal void Show(bool on)
    {
        _on = on;
        if (Box.IsOn != on) Box.IsOn = on;
    }
}

/// <summary>
/// A panel of the section (<c>surface-panel rounded-2xl p-4 sm:p-5</c>). Its ground lies under what it holds and not around it: a border with round
/// corners would cut off the search's list, which hangs over the next panel.
/// </summary>
internal sealed class AdminTvSchedulePanel : Grid
{
    private readonly FrameworkElement _content;

    internal AdminTvSchedulePanel(string id, FrameworkElement content)
    {
        _content = content;
        Children.Add(Kit.Named(Kit.Panel(null!, Kit.Radius2Xl, 0), id));
        Children.Add(content);
        Fit(AdminTvScheduleUi.Wide);
    }

    internal void Fit(double window) => _content.Margin = new((window >= AdminTvScheduleUi.Small ? 20 : 16) + 1);
}

/// <summary>A whole card that is one radio: a ring, a name, and a line under it (WebUI <c>RadioCardItem</c>).</summary>
internal sealed class AdminTvScheduleCard : RadioButton
{
    private static readonly Lazy<ControlTemplate> Shape = new(() => (ControlTemplate)XamlReader.Load(
        """
        <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="RadioButton">
            <Grid x:Name="Root" Background="Transparent">
                <VisualStateManager.VisualStateGroups>
                    <VisualStateGroup x:Name="CommonStates">
                        <VisualState x:Name="Normal"/>
                        <VisualState x:Name="PointerOver"><VisualState.Setters><Setter Target="Hover.Opacity" Value="0.6"/></VisualState.Setters></VisualState>
                        <VisualState x:Name="Pressed"><VisualState.Setters><Setter Target="Hover.Opacity" Value="0.6"/></VisualState.Setters></VisualState>
                        <VisualState x:Name="Disabled"><VisualState.Setters><Setter Target="Root.Opacity" Value="0.5"/></VisualState.Setters></VisualState>
                    </VisualStateGroup>
                    <VisualStateGroup x:Name="CheckStates">
                        <VisualState x:Name="Unchecked"/>
                        <VisualState x:Name="Indeterminate"/>
                        <VisualState x:Name="Checked"><VisualState.Setters>
                            <Setter Target="Chosen.Opacity" Value="1"/>
                            <Setter Target="ChosenEdge.Opacity" Value="0.7"/>
                            <Setter Target="Ring.BorderBrush" Value="{StaticResource PrimaryTextBrush}"/>
                            <Setter Target="Ring.Opacity" Value="1"/>
                            <Setter Target="Dot.Opacity" Value="1"/>
                        </VisualState.Setters></VisualState>
                    </VisualStateGroup>
                </VisualStateManager.VisualStateGroups>
                <Border x:Name="Hover" Background="{StaticResource AccentBackgroundBrush}" CornerRadius="{TemplateBinding CornerRadius}" Opacity="0"/>
                <Border x:Name="Chosen" Background="{StaticResource AccentBackgroundBrush}" CornerRadius="{TemplateBinding CornerRadius}" Opacity="0"/>
                <Border BorderBrush="{StaticResource BorderBrush}" BorderThickness="1" CornerRadius="{TemplateBinding CornerRadius}"/>
                <Border x:Name="ChosenEdge" BorderBrush="{StaticResource PrimaryTextBrush}" BorderThickness="1" CornerRadius="{TemplateBinding CornerRadius}" Opacity="0"/>
                <Grid Padding="{TemplateBinding Padding}" ColumnSpacing="10">
                    <Grid.ColumnDefinitions><ColumnDefinition Width="18"/><ColumnDefinition Width="*"/></Grid.ColumnDefinitions>
                    <Border x:Name="Ring" Width="18" Height="18" Margin="0,1,0,0" VerticalAlignment="Top" CornerRadius="9" BorderThickness="1.5" BorderBrush="{StaticResource SecondaryTextBrush}" Opacity="0.7">
                        <Border x:Name="Dot" Width="8" Height="8" CornerRadius="4" Background="{StaticResource PrimaryTextBrush}" HorizontalAlignment="Center" VerticalAlignment="Center" Opacity="0"/>
                    </Border>
                    <ContentPresenter Grid.Column="1" Content="{TemplateBinding Content}" HorizontalAlignment="Stretch" VerticalAlignment="Center"/>
                </Grid>
            </Grid>
        </ControlTemplate>
        """));

    private readonly TextBlock _hint = Kit.Text("", 12.5, muted: true);

    internal AdminTvScheduleCard(string id, string name, string group)
    {
        Template = Shape.Value;
        (MinHeight, MinWidth) = (0, 0);
        Padding = new(14, 12, 14, 12);
        CornerRadius = new(Kit.RadiusXl);
        UseSystemFocusVisuals = true;
        HorizontalAlignment = HorizontalContentAlignment = HorizontalAlignment.Stretch;
        GroupName = group;
        _hint.LineHeight = 18;
        var label = Kit.Text(name);
        label.FontWeight = FontWeights.SemiBold;
        Content = new StackPanel { Spacing = 2, Children = { label, _hint } };
        Kit.Named(this, id, name);
    }

    internal void Show(string hint, bool chosen)
    {
        Kit.SetText(_hint, hint);
        if (AutomationProperties.GetHelpText(this) != hint) AutomationProperties.SetHelpText(this, hint);
        if (IsChecked != chosen) IsChecked = chosen;
        // Tab reaches the one that is chosen; the arrow keys go on from there.
        IsTabStop = chosen;
    }

    /// <summary>Focus goes to the card just chosen. It is not a stop of Tab until it is drawn as chosen, and what is no stop takes no focus.</summary>
    internal void Take(FocusState how)
    {
        IsTabStop = true;
        Focus(how);
    }
}

/// <summary>A line of a menu that stays open while its lines are ticked.</summary>
/// <param name="IsChecked">Null for one that only does something.</param>
/// <param name="Label">Empty for the line between two parts.</param>
internal readonly record struct AdminTvScheduleMenuRow(string Key, string Label, bool? IsChecked = null, bool IsEnabled = true, string? Help = null);

/// <summary>A button that says what is chosen, over a menu of lines to tick (WebUI <c>DropdownMenu</c> with checkbox items).</summary>
internal sealed class AdminTvScheduleMenu
{
    private static ControlTemplate LineTemplate(string type, string states) => (ControlTemplate)XamlReader.Load($$"""
        <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="{{type}}">
            <Grid x:Name="Root" Background="Transparent" CornerRadius="6" Padding="{TemplateBinding Padding}">
                <VisualStateManager.VisualStateGroups><VisualStateGroup x:Name="CommonStates">{{states}}</VisualStateGroup></VisualStateManager.VisualStateGroups>
                <Viewbox x:Name="Mark" Width="14" Height="14" Margin="-22,0,0,0" HorizontalAlignment="Left" VerticalAlignment="Center" Opacity="0">
                    <Canvas Width="24" Height="24"><Path Data="M20 6L9 17l-5-5" Stroke="{StaticResource PrimaryTextBrush}" StrokeThickness="2" StrokeStartLineCap="Round" StrokeEndLineCap="Round" StrokeLineJoin="Round"/></Canvas>
                </Viewbox>
                <ContentPresenter Content="{TemplateBinding Content}" HorizontalAlignment="Stretch" VerticalAlignment="Center"/>
            </Grid>
        </ControlTemplate>
        """);

    private static string State(string name, bool hot, bool marked, bool off = false) => $"<VisualState x:Name=\"{name}\"><VisualState.Setters>"
        + (hot ? "<Setter Target=\"Root.Background\" Value=\"{StaticResource AccentBackgroundBrush}\"/>" : "") + (marked ? "<Setter Target=\"Mark.Opacity\" Value=\"1\"/>" : "")
        + (off ? "<Setter Target=\"Root.Opacity\" Value=\"0.5\"/>" : "") + "</VisualState.Setters></VisualState>";

    private static readonly Lazy<ControlTemplate> Tick = new(() => LineTemplate("ToggleButton", string.Concat(new[] { false, true }.Select(on =>
        State(on ? "Checked" : "Normal", false, on) + State(on ? "CheckedPointerOver" : "PointerOver", true, on) + State(on ? "CheckedPressed" : "Pressed", true, on)
        + State(on ? "CheckedDisabled" : "Disabled", false, on, off: true)))));
    private static readonly Lazy<ControlTemplate> Press = new(() => LineTemplate("Button",
        State("Normal", false, false) + State("PointerOver", true, false) + State("Pressed", true, false) + State("Disabled", false, false, off: true)));

    private readonly Dictionary<string, FrameworkElement> _views = new(StringComparer.Ordinal);
    private readonly StackPanel _lines = new();
    private readonly TextBlock _label = Kit.Text("", wrap: false).Foreign();
    private readonly Action<string, bool> _pressed;
    private readonly Flyout _flyout;
    private IReadOnlyList<AdminTvScheduleMenuRow> _rows = [];

    internal Button Button { get; }
    internal bool IsOpen { get; private set; }
    /// <summary>Raised before the lines are shown, to bring them up to date.</summary>
    internal event Action? Opening;

    /// <param name="pressed">The line's key, and whether it is ticked now.</param>
    /// <param name="width">The menu's own width, or NaN for that of its lines.</param>
    internal AdminTvScheduleMenu(string id, double height, bool medium, double width, FlyoutPlacementMode placement, Action<string, bool> pressed)
    {
        _pressed = pressed;
        Button = Kit.Action("", id, height: height);
        Button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        var content = new Grid { ColumnSpacing = 8 };
        content.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        _label.FontWeight = medium ? FontWeights.Medium : FontWeights.Normal;
        content.Children.Add(_label);
        var mark = Kit.Icon("chevron-down", height > 32 ? 16 : 14);
        Grid.SetColumn(mark, 1);
        content.Children.Add(mark);
        Button.Content = content;
        _lines.MinWidth = double.IsNaN(width) ? 200 : width;
        var scroller = new ScrollViewer
        {
            Content = _lines, MaxHeight = 312, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        _flyout = Kit.Popover(scroller, 4, double.IsNaN(width) ? 360 : width + 10);
        _flyout.Placement = placement;
        _flyout.Opening += (_, _) => { IsOpen = true; Opening?.Invoke(); };
        _flyout.Closed += (_, _) => IsOpen = false;
        _lines.KeyDown += (_, args) =>
        {
            var way = args.Key switch
            {
                Windows.System.VirtualKey.Down => Microsoft.UI.Xaml.Input.FocusNavigationDirection.Down,
                Windows.System.VirtualKey.Up => Microsoft.UI.Xaml.Input.FocusNavigationDirection.Up,
                _ => Microsoft.UI.Xaml.Input.FocusNavigationDirection.None,
            };
            if (way == Microsoft.UI.Xaml.Input.FocusNavigationDirection.None) return;
            args.Handled = true;
            Microsoft.UI.Xaml.Input.FocusManager.TryMoveFocus(way, new() { SearchRoot = _lines });
        };
        Button.Click += (_, _) => _flyout.ShowAt(Button);
        Button.IsEnabledChanged += (_, _) => { if (!Button.IsEnabled) Close(); };
    }

    internal void Close()
    {
        if (IsOpen) _flyout.Hide();
    }

    /// <param name="name">What a screen reader says of the button: what it is for, and what is chosen.</param>
    internal void Show(string label, string name)
    {
        Kit.SetText(_label, label);
        if (AutomationProperties.GetName(Button) != name) AutomationProperties.SetName(Button, name);
    }

    internal void SetRows(IReadOnlyList<AdminTvScheduleMenuRow> rows)
    {
        if (_rows.SequenceEqual(rows)) { foreach (var row in rows) Sync(row); return; }
        _rows = [.. rows];
        foreach (var gone in _views.Keys.Except(rows.Select(row => row.Key)).ToArray()) _views.Remove(gone);
        foreach (var row in rows)
        {
            if (!_views.ContainsKey(row.Key)) _views[row.Key] = Make(row);
            Sync(row);
        }
        AdminTvScheduleUi.Arrange(_lines.Children, [.. rows.Select(row => (UIElement)_views[row.Key])]);
    }

    private FrameworkElement Make(AdminTvScheduleMenuRow row)
    {
        if (row.Label.Length == 0) return new Border { Height = 1, Margin = new(-4, 4, -4, 4), Background = Kit.Line };
        ButtonBase line = row.IsChecked == null ? new Button { Template = Press.Value } : new ToggleButton { Template = Tick.Value };
        (line.MinHeight, line.MinWidth) = (32, 0);
        line.Padding = new(row.IsChecked == null ? 8 : 32, 6, 8, 6);
        line.HorizontalAlignment = line.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        line.UseSystemFocusVisuals = true;
        var label = Kit.Text(row.Label, wrap: false).Foreign();
        line.Content = row.Help is { } help
            ? new StackPanel { Children = { label, Kit.Text(help, 12, muted: true) } }
            : label;
        if (row.Help != null) AutomationProperties.SetHelpText(line, row.Help);
        AutomationProperties.SetAutomationId(line, AutomationProperties.GetAutomationId(Button) + "_" + row.Key);
        var key = row.Key;
        line.Click += (_, _) =>
        {
            _pressed(key, line is ToggleButton { IsChecked: true });
            // A line whose press changed nothing goes back to what is chosen.
            if (_rows.FirstOrDefault(other => other.Key == key) is { Key: not null } now) Sync(now);
        };
        return line;
    }

    private void Sync(AdminTvScheduleMenuRow row)
    {
        if (_views[row.Key] is not ButtonBase line) return;
        if (line.Content is TextBlock text) Kit.SetText(text, row.Label);
        if (line.Content is StackPanel { Children: [TextBlock label, ..] }) Kit.SetText(label, row.Label);
        if (AutomationProperties.GetName(line) != row.Label) AutomationProperties.SetName(line, row.Label);
        if (line.IsEnabled != row.IsEnabled) line.IsEnabled = row.IsEnabled;
        if (line is ToggleButton tick && tick.IsChecked != row.IsChecked) tick.IsChecked = row.IsChecked;
    }
}

/// <summary>
/// The line that opens and closes a part of a panel (WebUI <c>RefusableSection</c> with <c>PanelSummary</c>): its title, and while it is closed what is
/// chosen in it. A refusal inside opens it, and nothing but the administrator closes it. To a screen reader it is something that expands.
/// </summary>
internal sealed class AdminTvScheduleDisclosure : Button
{
    private static readonly Lazy<ControlTemplate> Shape = new(() => (ControlTemplate)XamlReader.Load(
        """
        <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" TargetType="Button">
            <Border Background="Transparent">
                <ContentPresenter Content="{TemplateBinding Content}" HorizontalAlignment="Stretch" VerticalAlignment="Center" />
            </Border>
        </ControlTemplate>
        """));

    private readonly FrameworkElement _content;
    private readonly TextBlock _facts;
    private readonly Microsoft.UI.Xaml.Shapes.Path _closed = Mark("M1 0L8 5L1 10Z"), _opened = Mark("M0 1L10 1L5 8Z");
    private readonly LogsWrapPanel _line;
    private bool _refused;

    internal bool IsOpen { get; private set; }

    internal AdminTvScheduleDisclosure(string id, string title, FrameworkElement content)
    {
        _content = content;
        Template = Shape.Value;
        (MinHeight, MinWidth) = (0, 0);
        Padding = new(0);
        CornerRadius = new(Kit.RadiusMd);
        UseSystemFocusVisuals = true;
        HorizontalAlignment = HorizontalContentAlignment = HorizontalAlignment.Stretch;
        _facts = Kit.Named(Kit.Text("", muted: true), id + "Facts").Foreign();
        var name = AdminTvScheduleUi.Heading(title, 14, AutomationHeadingLevel.Level3);
        name.TextWrapping = TextWrapping.NoWrap;
        var mark = new Grid { Width = 10, Height = 10, Margin = new(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center, Children = { _closed, _opened } };
        _line = new()
        {
            Spacing = 12, RowSpacing = 2, CenterItemsVertically = true,
            Children = { new StackPanel { Orientation = Orientation.Horizontal, Children = { mark, name } }, _facts },
        };
        Content = _line;
        Kit.Named(this, id, title);
        Click += (_, _) => Open(!IsOpen);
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

    internal void Fit(double window) => MinHeight = window < AdminTvScheduleUi.Wide ? 44 : 0;

    internal void Open(bool open)
    {
        if (IsOpen == open) return;
        IsOpen = open;
        Kit.Show(_content, open);
        Kit.Show(_opened, open);
        Kit.Show(_closed, !open);
        ShowFacts();
        if (FrameworkElementAutomationPeer.FromElement(this) is { } peer)
            peer.RaisePropertyChangedEvent(ExpandCollapsePatternIdentifiers.ExpandCollapseStateProperty,
                open ? ExpandCollapseState.Collapsed : ExpandCollapseState.Expanded, open ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed);
    }

    /// <param name="refused">A value inside is refused now.</param>
    internal void Show(string facts, bool refused)
    {
        Kit.SetText(_facts, facts);
        ShowFacts();
        if (refused == _refused) return;
        _refused = refused;
        if (refused) Open(true);
    }

    private void ShowFacts()
    {
        var facts = IsOpen ? "" : _facts.Text;
        if (AutomationProperties.GetHelpText(this) != facts) AutomationProperties.SetHelpText(this, facts);
        if (facts.Length > 0 == (_facts.Visibility == Visibility.Visible)) return;
        Kit.Show(_facts, facts.Length > 0);
        // A row that is as high with it as without does not place what is new in it by itself.
        _line.InvalidateMeasure();
        _line.InvalidateArrange();
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed partial class Peer(AdminTvScheduleDisclosure owner) : ButtonAutomationPeer(owner), IExpandCollapseProvider
    {
        public ExpandCollapseState ExpandCollapseState => owner.IsOpen ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed;
        public void Expand() => owner.Open(true);
        public void Collapse() => owner.Open(false);
        protected override object GetPatternCore(PatternInterface pattern) => pattern == PatternInterface.ExpandCollapse ? this : base.GetPatternCore(pattern);
    }
}
