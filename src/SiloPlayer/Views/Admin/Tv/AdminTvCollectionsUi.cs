using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Services.Admin;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Text = SiloPlayer.Core.Services.Admin.AdminTvCollectionsText;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>The pieces the pages of the channel collections are drawn from, over those of the Channels page (<see cref="AdminTvChannelsUi"/>).</summary>
internal static class AdminTvCollectionsUi
{
    /// <summary>The WebUI's breakpoints <c>sm</c> and <c>lg</c>, of the window's width.</summary>
    internal const double Small = 640, Wide = 1024;

    private static string? PathData(string name) => name switch
    {
        // Lucide 0.576.0.
        "folder" => "M20 20a2 2 0 0 0 2-2V8a2 2 0 0 0-2-2h-7.9a2 2 0 0 1-1.69-.9L9.6 3.9A2 2 0 0 0 7.93 3H4a2 2 0 0 0-2 2v13a2 2 0 0 0 2 2Z",
        "list-checks" => "M13 5h8 M13 12h8 M13 19h8 M3 17l2 2 4-4 M3 7l2 2 4-4",
        "search-x" => "M13.5 8.5l-5 5 M8.5 8.5l5 5 M19 11A8 8 0 1 1 3 11A8 8 0 1 1 19 11Z M21 21l-4.3-4.3",
        "sliders-horizontal" => "M10 5H3 M12 19H3 M14 3v4 M16 17v4 M21 12h-9 M21 19h-5 M21 5h-7 M8 10v4 M8 12H3",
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

    /// <summary>What went wrong, said at once.</summary>
    internal static TextBlock Problem(string id, double size = 14)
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

    internal static TextBlock Heading(string text, double size, AutomationHeadingLevel level)
    {
        var heading = Kit.Text(text, size);
        heading.LineHeight = size >= 16 ? 24 : 20;
        heading.FontWeight = FontWeights.SemiBold;
        AutomationProperties.SetHeadingLevel(heading, level);
        return heading;
    }

    internal static void Tabular(TextBlock text) => Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(text, FontNumeralAlignment.Tabular);

    internal static TextBlock FromContent(TextBlock text)
    {
        text.TextReadingOrder = TextReadingOrder.DetectFromContent;
        return text;
    }

    /// <summary>A label over a control: one line, as high as its letters.</summary>
    internal static StackPanel Field(string label, FrameworkElement control, double size = 14)
    {
        var name = Kit.Decorative(Kit.Text(label, size, medium: true));
        name.LineHeight = size <= 12 ? 16 : 14;
        return new StackPanel { Spacing = size <= 12 ? 4 : 6, VerticalAlignment = VerticalAlignment.Top, Children = { name, control } };
    }

    /// <summary>A line across the top of a row that is not the first.</summary>
    internal static Border Divided(FrameworkElement row) => new() { Child = row, BorderBrush = Ui.Solid(Ui.Border, .6) };

    /// <summary>A list with rounded corners and an edge.</summary>
    internal static Border ListFrame(UIElement content) => new() { Child = content, CornerRadius = new(Kit.RadiusXl), BorderThickness = new(1), BorderBrush = Kit.Line };

    internal static ScrollViewer ListScroll(UIElement content, double most) => new()
    {
        Content = content, MaxHeight = most, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
    };

    internal static TextBox SearchBox(string id, string name, int length, Action<string> typed)
    {
        var box = LogsNativeUi.Input(name, id, double.NaN);
        box.MaxLength = length;
        box.MinWidth = 0;
        box.Padding = new(36, 6, 12, 6);
        box.BorderBrush = Ui.Brush("InputBorderBrush");
        box.TextChanging += (_, args) => { if (args.IsContentChanging) typed(box.Text); };
        return box;
    }

    /// <summary>The magnifier at the start of a search box.</summary>
    internal static Grid Searched(TextBox box)
    {
        var glass = Kit.Icon("search", 16, Kit.Muted);
        glass.HorizontalAlignment = HorizontalAlignment.Left;
        glass.Margin = new(12, 0, 0, 0);
        return new Grid { Children = { box, glass } };
    }

    private static readonly Lazy<Style> RowButtonStyle = new(() => (Style)XamlReader.Load(
        """
        <Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="Button">
          <Setter Property="Template"><Setter.Value>
            <ControlTemplate TargetType="Button">
              <Border x:Name="Ground" Background="Transparent" CornerRadius="{TemplateBinding CornerRadius}" Padding="{TemplateBinding Padding}">
                <VisualStateManager.VisualStateGroups><VisualStateGroup x:Name="CommonStates">
                  <VisualState x:Name="Normal"/>
                  <VisualState x:Name="PointerOver"><VisualState.Setters><Setter Target="Ground.Background" Value="{ThemeResource SurfaceHoverBrush}"/></VisualState.Setters></VisualState>
                  <VisualState x:Name="Pressed"><VisualState.Setters><Setter Target="Ground.Background" Value="{ThemeResource SurfaceHoverBrush}"/></VisualState.Setters></VisualState>
                  <VisualState x:Name="Disabled"/>
                </VisualStateGroup></VisualStateManager.VisualStateGroups>
                <ContentPresenter Content="{TemplateBinding Content}" HorizontalAlignment="Stretch" VerticalAlignment="Center"/>
              </Border>
            </ControlTemplate>
          </Setter.Value></Setter>
        </Style>
        """));

    /// <summary>A whole row that is one button.</summary>
    internal static T AsRow<T>(T button, Thickness padding, double radius = 0) where T : Button
    {
        button.Style = RowButtonStyle.Value;
        button.MinHeight = 0;
        button.MinWidth = 0;
        button.Padding = padding;
        button.CornerRadius = new(radius);
        button.UseSystemFocusVisuals = true;
        button.FocusVisualMargin = new(1);
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        return button;
    }

    /// <summary>A shorter label does not make the button narrower: what is beside it stays where it is.</summary>
    internal static void Relabel(Button button, string label)
    {
        if (button.Content as string == label) return;
        if (button.ActualWidth > button.MinWidth) button.MinWidth = button.ActualWidth;
        Kit.Relabel(button, label);
    }

    /// <summary>
    /// Turns the buttons of a pager on and off. The one pressed goes off when there is no further page: the keyboard goes to the other then. While a
    /// page is on its way both stay as they were.
    /// </summary>
    internal static void HoldFocus(Button previous, Button next, bool canGoBack, bool canGoNext, bool settled)
    {
        if (!settled) return;
        foreach (var (mine, other, on, otherOn) in new[] { (previous, next, canGoBack, canGoNext), (next, previous, canGoNext, canGoBack) })
        {
            if (on || !mine.IsEnabled || !otherOn || mine.FocusState == FocusState.Unfocused) continue;
            var how = mine.FocusState;
            other.IsEnabled = true;
            other.Focus(how);
        }
        previous.IsEnabled = canGoBack;
        next.IsEnabled = canGoNext;
    }
}

/// <summary>Controls that are 44 high below 1024, where the WebUI gives them room for a finger. A control that is let go is forgotten.</summary>
internal sealed class AdminTvCollectionTouch
{
    private readonly List<(WeakReference<Control> Control, double Height, bool Square)> _controls = [];

    internal bool IsNarrow { get; private set; }

    internal T Add<T>(T control) where T : Control
    {
        var square = control.Width == control.Height;
        _controls.Add((new(control), control.Height, square));
        if (IsNarrow || control is TextBox) Size(control, IsNarrow ? 44 : control.Height, square);
        return control;
    }

    internal void Fit(double window)
    {
        var narrow = window < AdminTvCollectionsUi.Wide;
        if (IsNarrow == narrow) return;
        IsNarrow = narrow;
        _controls.RemoveAll(entry => !entry.Control.TryGetTarget(out _));
        foreach (var (reference, height, square) in _controls)
            if (reference.TryGetTarget(out var control)) Size(control, narrow ? 44 : height, square);
    }

    private static void Size(Control control, double height, bool square)
    {
        control.Height = height;
        if (square) control.Width = height;
        // The text of a box stands at its top.
        if (control is TextBox) control.Padding = new(control.Padding.Left, (height - 22) / 2, control.Padding.Right, (height - 28) / 2);
    }
}

/// <summary>
/// A title that takes the keyboard when what had it is gone, so that a screen reader goes on from there. It is no stop of the Tab key.
/// </summary>
internal sealed class AdminTvCollectionHeading : ContentControl
{
    internal TextBlock Label { get; }

    internal AdminTvCollectionHeading(TextBlock text, string id)
    {
        Label = text;
        Content = text;
        IsTabStop = false;
        // Nothing can be done with it: no frame is drawn around it.
        UseSystemFocusVisuals = false;
        VerticalAlignment = VerticalAlignment.Center;
        Kit.Named(this, id);
        LostFocus += (_, _) => IsTabStop = false;
    }

    internal void Take()
    {
        AutomationProperties.SetName(this, Label.Text);
        IsTabStop = true;
        StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        Focus(FocusState.Programmatic);
    }
}

/// <summary>A sentence that something could not be read, with Retry after it.</summary>
internal sealed class AdminTvCollectionRetry
{
    private readonly TextBlock _text;

    internal LogsWrapPanel Root { get; } = new() { Spacing = 8, CenterItemsVertically = true, Visibility = Visibility.Collapsed };

    internal AdminTvCollectionRetry(string id, AdminTvCollectionTouch touch, Action retry, string text = "", string label = "common.retry")
    {
        _text = Kit.Named(Kit.Text(text), id);
        AutomationProperties.SetLiveSetting(_text, AutomationLiveSetting.Assertive);
        var button = touch.Add(Kit.Action(Text.T(label), id + "Retry"));
        button.Click += (_, _) => retry();
        Root.Children.Add(_text);
        Root.Children.Add(button);
    }

    internal void Show(bool shown, string? text = null)
    {
        Kit.Show(Root, shown);
        if (shown && text != null) AdminSettingsUi.UpdateLiveText(_text, text);
    }
}

/// <summary>A panel with a head of its own and a line under it (WebUI <c>DetailCard</c>).</summary>
internal sealed class AdminTvCollectionCard
{
    private readonly Border _head;
    private readonly StackPanel _body = new() { Spacing = 20 };

    internal Border Root { get; }
    internal AdminTvCollectionHeading Heading { get; }
    internal UIElementCollection Parts => _body.Children;

    internal AdminTvCollectionCard(string title, string id, FrameworkElement? action = null)
    {
        Heading = new(AdminTvCollectionsUi.Heading(title, 16, AutomationHeadingLevel.Level2), id + "Heading");
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.Children.Add(Heading);
        // The head keeps its height without its action.
        if (action != null)
        {
            row.MinHeight = 32;
            Grid.SetColumn(action, 1);
            row.Children.Add(action);
        }
        _head = new Border { Child = row, BorderThickness = new(0, 0, 0, 1), BorderBrush = Ui.Solid(Ui.Border, .7) };
        Root = Kit.Named(Kit.Panel(new StackPanel { Children = { _head, _body } }, Kit.Radius2Xl, 0), id, title);
        Fit(AdminTvCollectionsUi.Wide);
    }

    internal void Fit(double window)
    {
        var side = window >= AdminTvCollectionsUi.Small ? 20 : 16;
        _head.Padding = new(side, 14, side, 14);
        _body.Margin = new(side);
    }
}

/// <summary>
/// A panel that opens (WebUI <c>details</c> with <c>PanelSummary</c>): its title, and while it is closed the facts most often looked for in it. It
/// opens and closes at once.
/// </summary>
internal sealed class AdminTvCollectionSection
{
    private readonly AdminTvCollectionDisclosure _head;
    private readonly TextBlock _facts;
    private readonly Microsoft.UI.Xaml.Shapes.Path _closed = Mark("M1 0L8 5L1 10Z"), _opened = Mark("M0 1L10 1L5 8Z");
    private readonly FrameworkElement _content;

    internal StackPanel Root { get; } = new() { Spacing = 16 };
    internal bool IsOpen { get; private set; }
    internal Action? Opened { get; set; }

    /// <param name="level">How a screen reader ranks the title; by its size unless given.</param>
    internal AdminTvCollectionSection(string title, string id, double size, FrameworkElement content, AutomationHeadingLevel? level = null)
    {
        _content = content;
        var mark = new Grid { Width = 10, Height = 10, Margin = new(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center, Children = { _closed, _opened } };
        var name = AdminTvCollectionsUi.Heading(title, size, level ?? (size >= 16 ? AutomationHeadingLevel.Level2 : AutomationHeadingLevel.Level3));
        name.TextWrapping = TextWrapping.NoWrap;
        _facts = Kit.Named(Kit.Text("", muted: true), id + "Facts");
        var line = new LogsWrapPanel
        {
            Spacing = 12, RowSpacing = 2, CenterItemsVertically = true,
            Children = { new StackPanel { Orientation = Orientation.Horizontal, Children = { mark, name } }, _facts },
        };
        _head = Kit.Named(new AdminTvCollectionDisclosure(() => IsOpen, Open) { Content = line }, id + "Head", title);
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

    internal void Fit(double window) => _head.MinHeight = window < AdminTvCollectionsUi.Wide ? 44 : 0;

    internal void Open(bool open)
    {
        if (IsOpen == open) return;
        IsOpen = open;
        Kit.Show(_content, open);
        Kit.Show(_opened, open);
        Kit.Show(_closed, !open);
        Show(_facts.Text);
        _head.Report(open);
        if (open) Opened?.Invoke();
    }

    internal void Show(string facts)
    {
        Kit.SetText(_facts, facts);
        AdminTvCollectionsUi.ShowPart(_facts, !IsOpen && facts.Length > 0);
        var help = IsOpen ? "" : facts;
        if (AutomationProperties.GetHelpText(_head) != help) AutomationProperties.SetHelpText(_head, help);
    }
}

/// <summary>A line that opens and closes what is under it. To a screen reader it is something that expands.</summary>
internal sealed class AdminTvCollectionDisclosure : Button
{
    private readonly Func<bool> _isOpen;
    private readonly Action<bool> _open;

    internal AdminTvCollectionDisclosure(Func<bool> isOpen, Action<bool> open, Thickness padding = default, bool ground = false)
    {
        (_isOpen, _open) = (isOpen, open);
        AdminTvCollectionsUi.AsRow(this, padding, ground ? 0 : Kit.RadiusMd);
        // A title of a panel has no ground of its own under the pointer.
        if (!ground) Template = Shape.Value;
    }

    private static readonly Lazy<ControlTemplate> Shape = new(() => (ControlTemplate)XamlReader.Load(
        """
        <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" TargetType="Button">
            <Border Background="Transparent">
                <ContentPresenter Content="{TemplateBinding Content}" HorizontalAlignment="Stretch" VerticalAlignment="Center" />
            </Border>
        </ControlTemplate>
        """));

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    internal void Report(bool open)
    {
        if (FrameworkElementAutomationPeer.FromElement(this) is { } peer)
            peer.RaisePropertyChangedEvent(ExpandCollapsePatternIdentifiers.ExpandCollapseStateProperty,
                open ? ExpandCollapseState.Collapsed : ExpandCollapseState.Expanded, open ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed);
    }

    private sealed partial class Peer(AdminTvCollectionDisclosure owner) : ButtonAutomationPeer(owner), IExpandCollapseProvider
    {
        public ExpandCollapseState ExpandCollapseState => owner._isOpen() ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed;
        public void Expand() => owner._open(true);
        public void Collapse() => owner._open(false);
        protected override object GetPatternCore(PatternInterface pattern) => pattern == PatternInterface.ExpandCollapse ? this : base.GetPatternCore(pattern);
    }
}

/// <summary>Radio cards beside each other, or under each other where there is no room: a whole card is one radio (WebUI <c>RadioCardItem</c>).</summary>
internal sealed class AdminTvCollectionRadioCards : Grid
{
    private static readonly Lazy<ControlTemplate> Card = new(() => (ControlTemplate)XamlReader.Load(
        """
        <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="RadioButton">
          <Grid x:Name="Whole">
            <VisualStateManager.VisualStateGroups>
              <VisualStateGroup x:Name="CommonStates">
                <VisualState x:Name="Normal"/>
                <VisualState x:Name="PointerOver"><VisualState.Setters><Setter Target="Hover.Opacity" Value="0.6"/></VisualState.Setters></VisualState>
                <VisualState x:Name="Pressed"><VisualState.Setters><Setter Target="Hover.Opacity" Value="0.6"/></VisualState.Setters></VisualState>
                <VisualState x:Name="Disabled"><VisualState.Setters><Setter Target="Whole.Opacity" Value="0.5"/></VisualState.Setters></VisualState>
              </VisualStateGroup>
              <VisualStateGroup x:Name="CheckStates">
                <VisualState x:Name="Unchecked"/>
                <VisualState x:Name="Checked"><VisualState.Setters>
                  <Setter Target="Chosen.Opacity" Value="1"/><Setter Target="Edge.Opacity" Value="0.7"/><Setter Target="Dot.Opacity" Value="1"/>
                  <Setter Target="Ring.Stroke" Value="{ThemeResource PrimaryTextBrush}"/>
                </VisualState.Setters></VisualState>
                <VisualState x:Name="Indeterminate"/>
              </VisualStateGroup>
            </VisualStateManager.VisualStateGroups>
            <Border Background="Transparent" BorderBrush="{ThemeResource BorderBrush}" BorderThickness="1" CornerRadius="{TemplateBinding CornerRadius}"/>
            <Border x:Name="Hover" Background="{ThemeResource AccentBackgroundBrush}" CornerRadius="{TemplateBinding CornerRadius}" Opacity="0"/>
            <Border x:Name="Chosen" Background="{ThemeResource AccentBackgroundBrush}" CornerRadius="{TemplateBinding CornerRadius}" Opacity="0"/>
            <Border x:Name="Edge" BorderBrush="{ThemeResource PrimaryTextBrush}" BorderThickness="1" CornerRadius="{TemplateBinding CornerRadius}" Opacity="0"/>
            <Grid Padding="{TemplateBinding Padding}" ColumnSpacing="10">
              <Grid.ColumnDefinitions><ColumnDefinition Width="18"/><ColumnDefinition Width="*"/></Grid.ColumnDefinitions>
              <Grid Width="18" Height="18" VerticalAlignment="Top" Margin="0,1,0,0">
                <Ellipse x:Name="Ring" Stroke="{ThemeResource SecondaryTextBrush}" StrokeThickness="1.5"/>
                <Ellipse x:Name="Dot" Width="8" Height="8" Fill="{ThemeResource PrimaryTextBrush}" Opacity="0"/>
              </Grid>
              <ContentPresenter Grid.Column="1" Content="{TemplateBinding Content}"/>
            </Grid>
          </Grid>
        </ControlTemplate>
        """));

    private readonly RadioButton _yes, _no;
    private readonly TextBlock _noHint;
    private bool _beside = true;

    /// <param name="choose">Is told true for the first card and false for the second.</param>
    internal AdminTvCollectionRadioCards(string id, string name, (string Id, string Label, string Hint) yes, (string Id, string Label, string Hint) no, Action<bool> choose)
    {
        ColumnSpacing = RowSpacing = 8;
        // Groups of one name span the whole window, dialogs too.
        var group = id + Guid.NewGuid().ToString("N");
        (_yes, _) = Make(yes, true);
        (_no, _noHint) = Make(no, false);
        Children.Add(_yes);
        Children.Add(_no);
        Kit.Named(this, id, name);
        Place();

        (RadioButton, TextBlock) Make((string Id, string Label, string Hint) card, bool value)
        {
            var label = Kit.Text(card.Label);
            label.FontWeight = FontWeights.SemiBold;
            var hint = Kit.Text(card.Hint, 12.5, muted: true);
            var radio = new RadioButton
            {
                Template = Card.Value, GroupName = group, MinWidth = 0, MinHeight = 0, Padding = new(14, 12, 14, 12), CornerRadius = new(Kit.RadiusXl), UseSystemFocusVisuals = true,
                HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch, Content = new StackPanel { Spacing = 2, Children = { label, hint } },
            };
            AutomationProperties.SetHelpText(radio, card.Hint);
            radio.Checked += (_, _) => choose(value);
            return (Kit.Named(radio, id + "_" + card.Id, card.Label), hint);
        }
    }

    internal void SetBeside(bool beside)
    {
        if (_beside == beside) return;
        _beside = beside;
        Place();
    }

    private void Place()
    {
        ColumnDefinitions.Clear();
        RowDefinitions.Clear();
        for (var at = 0; at < 2; at++)
        {
            if (_beside) ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            else RowDefinitions.Add(new() { Height = GridLength.Auto });
            SetColumn((FrameworkElement)Children[at], _beside ? at : 0);
            SetRow((FrameworkElement)Children[at], _beside ? 0 : at);
        }
    }

    internal void Show(bool yes, bool enabled, string? noHint = null)
    {
        // Setting one the way it is already raises nothing.
        if ((yes ? _yes : _no) is { IsChecked: not true } chosen) chosen.IsChecked = true;
        _yes.IsEnabled = _no.IsEnabled = enabled;
        if (noHint == null || _noHint.Text == noHint) return;
        _noHint.Text = noHint;
        AutomationProperties.SetHelpText(_no, noHint);
    }
}

/// <summary>A row that is one tick box, with what it is about beside the box.</summary>
internal sealed class AdminTvCollectionTick : Grid
{
    private readonly CheckBox _box;
    private bool _shown;

    internal event Action<bool>? Turned;

    internal AdminTvCollectionTick(FrameworkElement content, double side = 12, double radius = 0)
    {
        MinHeight = 44;
        CornerRadius = new(radius);
        Background = Kit.Clear;
        _box = new CheckBox
        {
            Content = content, MinWidth = 0, MinHeight = 32, IsThreeState = false, Padding = new(12, 0, 0, 0), Margin = new(side, 0, side, 0), VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Center,
        };
        _box.Click += (_, _) => Turn(_box.IsChecked == true);
        // The row is higher than its box: a press over or under it counts too.
        Tapped += (_, args) => { if (ReferenceEquals(args.OriginalSource, this) && _box.IsEnabled) Turn(!_shown); };
        PointerEntered += (_, _) => { if (_box.IsEnabled) Background = Ui.Brush("SurfaceHoverBrush"); };
        PointerExited += (_, _) => Background = Kit.Clear;
        Children.Add(_box);
    }

    private void Turn(bool on)
    {
        Turned?.Invoke(on);
        // The page draws what it holds: a tick that is refused does not stay.
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => { if (_box.IsChecked != _shown) _box.IsChecked = _shown; });
    }

    internal void Show(string id, string name, bool on, bool enabled, bool faint = false)
    {
        _shown = on;
        if (_box.IsChecked != on) _box.IsChecked = on;
        if (_box.IsEnabled != enabled) _box.IsEnabled = enabled;
        Opacity = faint ? .6 : 1;
        if (AutomationProperties.GetAutomationId(_box) != id) AutomationProperties.SetAutomationId(_box, id);
        if (AutomationProperties.GetName(_box) != name) AutomationProperties.SetName(_box, name);
    }

    internal string Fact { set { if (AutomationProperties.GetItemStatus(_box) != value) AutomationProperties.SetItemStatus(_box, value); } }
}

/// <summary>Where a list that is read a page at a time stands, and the two buttons that turn its page (WebUI <c>ChannelListPager</c>).</summary>
internal sealed class AdminTvCollectionPager
{
    private readonly TextBlock _text;
    private readonly Button _previous, _next;

    internal StackPanel Root { get; } = new() { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Visibility = Visibility.Collapsed };

    internal AdminTvCollectionPager(string id, string label, AdminTvCollectionTouch touch, Action previous, Action next)
    {
        _text = Kit.Polite(Kit.Named(Kit.Text("", muted: true, wrap: false), id + "Page"));
        _previous = touch.Add(Kit.IconAction("chevron-left", Text.T("web.ui.pagination.previous"), id + "Previous", "OutlineButtonStyle"));
        _next = touch.Add(Kit.IconAction("chevron-right", Text.T("web.ui.pagination.next"), id + "Next", "OutlineButtonStyle"));
        _previous.Click += (_, _) => previous();
        _next.Click += (_, _) => next();
        foreach (var part in new FrameworkElement[] { _text, _previous, _next }) Root.Children.Add(part);
        Label = label;
    }

    internal string Label { set => AutomationProperties.SetName(Root, value); }

    /// <param name="pages">How many there are, or null where that is not known.</param>
    internal void Show(bool shown, long page, long? pages, bool canGoBack, bool canGoNext, bool settled)
    {
        Kit.Show(Root, shown);
        if (!shown) return;
        // The page is said once it is the page shown.
        if (settled || _text.Text.Length == 0)
            Kit.SetText(_text, pages == null ? Text.T("web.ui.pagination.page", ("page", Text.Number(page)))
                : Text.T("web.ui.pagination.compact", ("page", Text.Number(page)), ("pages", Text.Number(pages.Value))));
        AdminTvCollectionsUi.HoldFocus(_previous, _next, canGoBack, canGoNext, settled);
    }
}

/// <summary>
/// The rows of a list that is shown whole. The views are kept and given other things to show. More than a window holds are made a few at a time; their
/// place is there from the start.
/// </summary>
internal sealed class AdminTvCollectionPool<TRow> where TRow : FrameworkElement
{
    private const int First = 12, More = 8;
    private readonly Func<TRow> _make;
    private readonly Func<double> _height;
    private readonly List<TRow> _rows = [];
    private Action<TRow, int> _draw = (_, _) => { };
    private int _count;
    private bool _queued;

    internal StackPanel Root { get; } = new();
    /// <summary>The views of the rows shown, in their order.</summary>
    internal IEnumerable<TRow> Rows => _rows.Take(_count);
    /// <summary>Every row shown has its view.</summary>
    internal bool IsWhole => _rows.Count >= _count;

    /// <param name="height">How high a row is, for those that are still to be made.</param>
    internal AdminTvCollectionPool(Func<TRow> make, Func<double> height, double spacing = 0)
    {
        (_make, _height) = (make, height);
        Root.Spacing = spacing;
    }

    internal void Show(int count, Action<TRow, int> draw)
    {
        (_count, _draw) = (count, draw);
        while (_rows.Count < Math.Min(count, First)) Add();
        for (var at = 0; at < _rows.Count; at++)
        {
            Kit.Show(_rows[at], at < count);
            if (at < count) draw(_rows[at], at);
        }
        Reserve();
    }

    private void Add()
    {
        var row = _make();
        _rows.Add(row);
        Root.Children.Add(row);
    }

    private void Reserve()
    {
        var least = IsWhole ? 0 : _count * _height() + (_count - 1) * Root.Spacing;
        if (Root.MinHeight != least) Root.MinHeight = least;
        if (IsWhole || _queued) return;
        _queued = Root.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _queued = false;
            for (var more = 0; more < More && _rows.Count < _count; more++)
            {
                Add();
                _draw(_rows[^1], _rows.Count - 1);
            }
            Reserve();
        });
    }

    internal void Clear() => Show(0, (_, _) => { });
}

/// <summary>
/// A list of which only the rows in sight have a view: it can hold thousands. A row is known by its key, so that a list that changes keeps the rows
/// that stay, and its place.
/// </summary>
internal sealed class AdminTvCollectionList<TRow> where TRow : FrameworkElement
{
    /// <summary>With more changes than this the list starts over: that is quicker, and nothing on screen would be kept.</summary>
    private const int MostChanges = 60;
    private static DataTemplate? s_slot;
    private readonly Func<TRow> _make;
    private readonly Dictionary<UIElement, int> _prepared = [];
    private System.Collections.ObjectModel.ObservableCollection<string> _keys = [];
    private Action<TRow, int> _draw = (_, _) => { };

    internal ItemsRepeater Root { get; } = new() { HorizontalAlignment = HorizontalAlignment.Stretch };

    internal AdminTvCollectionList(Func<TRow> make, double spacing = 0)
    {
        _make = make;
        Root.Layout = new StackLayout { Spacing = spacing };
        Root.ItemTemplate = s_slot ??= (DataTemplate)XamlReader.Load(
            "<DataTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'><ContentControl IsTabStop='False' HorizontalAlignment='Stretch' HorizontalContentAlignment='Stretch'/></DataTemplate>");
        Root.ItemsSource = _keys;
        Root.ElementPrepared += (_, args) =>
        {
            _prepared[args.Element] = args.Index;
            Draw(args.Element, args.Index);
        };
        Root.ElementIndexChanged += (_, args) => _prepared[args.Element] = args.NewIndex;
        Root.ElementClearing += (_, args) => _prepared.Remove(args.Element);
    }

    /// <summary>The view of a row in sight, or null.</summary>
    internal TRow? Find(int index) => (_prepared.FirstOrDefault(pair => pair.Value == index).Key as ContentControl)?.Content as TRow;

    internal void Show(IReadOnlyList<string> keys, Action<TRow, int> draw)
    {
        _draw = draw;
        Follow(keys);
        foreach (var (element, index) in _prepared.ToArray()) Draw(element, index);
    }

    private void Draw(UIElement element, int index)
    {
        if (index < 0 || index >= _keys.Count || element is not ContentControl slot) return;
        if (slot.Content is not TRow row) slot.Content = row = _make();
        _draw(row, index);
    }

    private void Follow(IReadOnlyList<string> keys)
    {
        if (_keys.SequenceEqual(keys, StringComparer.Ordinal)) return;
        var kept = keys.ToHashSet(StringComparer.Ordinal);
        var known = _keys.ToHashSet(StringComparer.Ordinal);
        // Rows added at the end are the usual change, and are never too many.
        var grows = keys.Count > _keys.Count && _keys.SequenceEqual(keys.Take(_keys.Count), StringComparer.Ordinal);
        if (!grows && _keys.Count(key => !kept.Contains(key)) + keys.Count(key => !known.Contains(key)) > MostChanges)
        {
            _prepared.Clear();
            Root.ItemsSource = _keys = new(keys);
            return;
        }
        for (var at = _keys.Count - 1; at >= 0; at--) if (!kept.Contains(_keys[at])) _keys.RemoveAt(at);
        for (var at = 0; at < keys.Count; at++)
        {
            if (at < _keys.Count && _keys[at] == keys[at]) continue;
            var from = -1;
            for (var later = at + 1; later < _keys.Count && from < 0; later++) if (_keys[later] == keys[at]) from = later;
            // The repeater does not know a move.
            if (from >= 0) _keys.RemoveAt(from);
            _keys.Insert(at, keys[at]);
        }
        while (_keys.Count > keys.Count) _keys.RemoveAt(_keys.Count - 1);
    }
}

/// <summary>
/// The bar docked at the foot of the page (WebUI <c>SaveBar</c>, <c>placement="page"</c>): what is unsaved, or what keeps it from being saved, and the
/// two buttons. It stands over the page, which keeps <see cref="Room"/> free at its end all the time, so that the bar moves nothing when it comes or goes.
/// </summary>
internal sealed class AdminTvCollectionSaveBar
{
    internal const double Room = 112;

    private readonly TextBlock _text = Kit.Polite(Kit.Named(Kit.Text("", medium: true), "TvCollectionUnsaved"));
    private readonly Button _discard, _save;
    private readonly Border _bar;

    internal Grid Root { get; } = new() { VerticalAlignment = VerticalAlignment.Bottom, Visibility = Visibility.Collapsed };

    internal AdminTvCollectionSaveBar(AdminTvCollectionTouch touch, Action discard, Action save)
    {
        _text.TextTrimming = TextTrimming.CharacterEllipsis;
        _text.MaxLines = 1;
        _discard = touch.Add(Kit.Action(Text.T("web.shell.unsavedChanges.discard"), "TvCollectionDiscard", style: "GhostButtonStyle"));
        _discard.Click += (_, _) => discard();
        _save = touch.Add(Kit.Action("", "TvCollectionSave", style: "AccentButtonStyle"));
        _save.MinWidth = 84;
        // The button that was pressed keeps the keyboard while its save runs.
        _save.AllowFocusWhenDisabled = true;
        _save.Click += (_, _) => save();
        var dot = Kit.Decorative(new Border { Width = 7, Height = 7, CornerRadius = new(3.5), VerticalAlignment = VerticalAlignment.Center, Background = Ui.Solid(Ui.Warning) });
        var row = new Grid { ColumnSpacing = 8 };
        var parts = new FrameworkElement[] { dot, _text, _discard, _save };
        for (var at = 0; at < parts.Length; at++)
        {
            row.ColumnDefinitions.Add(new() { Width = at == 1 ? new(1, GridUnitType.Star) : GridLength.Auto });
            Grid.SetColumn(parts[at], at);
            row.Children.Add(parts[at]);
        }
        _bar = Kit.Named(new Border
        {
            Child = row, MaxWidth = 1000, Padding = new(16, 8, 8, 8), CornerRadius = new(Kit.Radius2Xl), BorderThickness = new(1), BorderBrush = Kit.Line,
            Background = Ui.Tint("PopoverBrush", .97, Ui.Surface), VerticalAlignment = VerticalAlignment.Bottom,
        }, "TvCollectionSaveBar", Text.T("builder.collection.saveLabel"));
        var ground = Ui.ColorOf("AppBackgroundBrush", Microsoft.UI.Colors.Black);
        var fade = new LinearGradientBrush { StartPoint = new(0, 1), EndPoint = new(0, 0) };
        fade.GradientStops.Add(new() { Color = ground, Offset = 0 });
        fade.GradientStops.Add(new() { Color = Ui.WithAlpha(ground, .72), Offset = .5 });
        fade.GradientStops.Add(new() { Color = Ui.WithAlpha(ground, 0), Offset = 1 });
        Root.Children.Add(new Border { Height = 160, Background = fade, IsHitTestVisible = false });
        Root.Children.Add(_bar);
    }

    /// <summary>The bar lines up with the column of the page under it.</summary>
    internal void Fit(Thickness column, double window)
    {
        _bar.Margin = new(column.Left, 0, column.Right, 0);
        _text.MaxLines = window >= AdminTvCollectionsUi.Wide ? 1 : 2;
    }

    internal void Draw(AdminTvCollectionEditorController controller)
    {
        var shown = controller.IsDirty;
        Kit.Show(Root, shown);
        if (!shown)
        {
            _save.MinWidth = 84;
            return;
        }
        var message = controller.SaveMessage;
        AdminSettingsUi.UpdateLiveText(_text, message);
        Kit.SetTip(_text, message);
        AdminTvCollectionsUi.Relabel(_save, controller.SaveLabel);
        _save.IsEnabled = controller.CanSave;
        _discard.IsEnabled = controller.CanEdit;
    }
}
