using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Services.Admin;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourcesText;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>The pieces the pages of Live › Sources are drawn from, over those of the Channels page (<see cref="AdminTvChannelsUi"/>).</summary>
internal static class AdminTvSourcesUi
{
    /// <summary>A sentence of help is not wider than this (<c>max-w-xl</c>).</summary>
    internal const double HelpWidth = 576;

    private static string? PathData(string name) => name switch
    {
        // Lucide 0.576.0.
        "calendar-clock" => "M16 14v2.2l1.6 1 M16 2v4 M21 7.5V6a2 2 0 0 0-2-2H5a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h3.5 M3 10h5 M8 2v4 M22 16A6 6 0 1 1 10 16A6 6 0 1 1 22 16Z",
        "circle-check" => "M22 12A10 10 0 1 1 2 12A10 10 0 1 1 22 12Z M9 12l2 2 4-4",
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

    internal static Brush Red => Ui.Solid(Ui.Destructive);
    internal static Brush Amber => Ui.Brush("WarningLabelBrush");
    internal static Brush Rule => Ui.Solid(Ui.Border, .7);

    internal static Brush Ink(AdminTvSourceTone tone) => tone switch
    {
        AdminTvSourceTone.Failure => Red,
        AdminTvSourceTone.Warning => Amber,
        AdminTvSourceTone.Success => Ui.Brush("SuccessBrush"),
        AdminTvSourceTone.Muted => Kit.Muted,
        _ => Kit.Ink,
    };

    /// <summary>A name somebody typed, in its own direction.</summary>
    internal static TextBlock Name(double size = 14, bool wrap = false)
    {
        var name = Kit.Text("", size, wrap: wrap);
        name.FontWeight = FontWeights.SemiBold;
        name.TextReadingOrder = TextReadingOrder.DetectFromContent;
        return name;
    }

    /// <summary>A line of help under a field, never wider than it is read well.</summary>
    internal static TextBlock Help(string text, double width = HelpWidth)
    {
        var help = Kit.Text(text, 12, muted: true);
        help.MaxWidth = width;
        help.HorizontalAlignment = HorizontalAlignment.Left;
        return help;
    }

    /// <summary>What went wrong, said at once.</summary>
    internal static TextBlock Problem(string id, double size = 14)
    {
        var problem = Kit.Named(Kit.Text("", size), id);
        problem.Foreground = Red;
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

    /// <summary>A control that fills its column up to a width, from the start.</summary>
    internal static Grid UpTo(double width, FrameworkElement control)
    {
        var column = new Grid();
        column.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star), MaxWidth = width });
        control.HorizontalAlignment = HorizontalAlignment.Stretch;
        column.Children.Add(control);
        return column;
    }

    /// <summary>The sentence of a failed read, with what reads it again beside it.</summary>
    internal static LogsWrapPanel Failure(string text, string id, Func<Task> retry, string? label = null)
    {
        var again = Kit.Action(label ?? Text.T("common.retry"), id);
        again.Click += (_, _) => _ = retry();
        var said = Kit.Text(text);
        AutomationProperties.SetLiveSetting(said, AutomationLiveSetting.Assertive);
        var row = new LogsWrapPanel { Spacing = 8, CenterItemsVertically = true, Visibility = Visibility.Collapsed };
        row.Children.Add(said);
        row.Children.Add(again);
        return row;
    }

    /// <summary>A sentence one part of which opens something; without <paramref name="open"/> it is only text.</summary>
    internal static void SetRich(TextBlock block, IReadOnlyList<(string Text, string? Tag)> parts, Action? open)
    {
        var said = string.Concat(parts.Select(part => part.Text));
        if (block.Tag as string == said) return;
        block.Tag = said;
        block.Inlines.Clear();
        foreach (var (text, tag) in parts)
        {
            if (tag == null || open == null) block.Inlines.Add(new Run { Text = text });
            else block.Inlines.Add(Link(text, open));
        }
        AutomationProperties.SetName(block, said);
    }

    internal static Hyperlink Link(string text, Action open, Brush? ink = null)
    {
        var link = new Hyperlink { Foreground = ink ?? Kit.Ink, UnderlineStyle = UnderlineStyle.Single };
        link.Inlines.Add(new Run { Text = text });
        link.Click += (_, _) => open();
        return link;
    }

    /// <summary>The switch, as wide as its track and as high as a line: the template keeps room for words that it does not have, and 9 above and below.</summary>
    internal static ToggleSwitch Switch(string id, string name)
    {
        var toggle = new ToggleSwitch { OnContent = "", OffContent = "", MinWidth = 0, Width = 32, Margin = new(0, -9, 0, -9), VerticalAlignment = VerticalAlignment.Center };
        return Kit.Named(toggle, id, name);
    }

    /// <summary>Undoes a turn that only asked for something: the knob is back before it was seen to move, where the template would slide it both ways.</summary>
    internal static void TurnBack(ToggleSwitch toggle, bool on)
    {
        if (toggle.IsOn != on) toggle.IsOn = on;
        VisualStateManager.GoToState(toggle, on ? "Off" : "On", false);
        VisualStateManager.GoToState(toggle, on ? "On" : "Off", false);
    }

    internal static Border Skeleton(double height, double width = double.NaN, double radius = 10) => new()
    {
        Height = height, Width = width, CornerRadius = new(radius), Background = Ui.Solid(Ui.Muted, .12),
        HorizontalAlignment = double.IsNaN(width) ? HorizontalAlignment.Stretch : HorizontalAlignment.Left,
    };

    /// <summary>An icon on a rounded square, not read out.</summary>
    internal static Border Square(string icon, double size, double iconSize, double radius)
    {
        var mark = Icon(icon, iconSize);
        mark.HorizontalAlignment = HorizontalAlignment.Center;
        return Kit.Decorative(new Border
        {
            Child = mark, Width = size, Height = size, CornerRadius = new(radius), Background = Ui.Brush("MutedBrush"), VerticalAlignment = VerticalAlignment.Center,
        });
    }

    private static readonly Lazy<ControlTemplate> ChoiceTemplate = new(() => (ControlTemplate)XamlReader.Load(
        """
        <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="RadioButton">
            <Grid x:Name="Root">
                <VisualStateManager.VisualStateGroups>
                    <VisualStateGroup x:Name="CommonStates">
                        <VisualState x:Name="Normal" />
                        <VisualState x:Name="PointerOver"><VisualState.Setters><Setter Target="Hover.Opacity" Value="1" /></VisualState.Setters></VisualState>
                        <VisualState x:Name="Pressed"><VisualState.Setters><Setter Target="Hover.Opacity" Value="1" /></VisualState.Setters></VisualState>
                        <VisualState x:Name="Disabled"><VisualState.Setters><Setter Target="Root.Opacity" Value="0.5" /></VisualState.Setters></VisualState>
                    </VisualStateGroup>
                    <VisualStateGroup x:Name="CheckStates">
                        <VisualState x:Name="Checked"><VisualState.Setters><Setter Target="Chosen.Opacity" Value="1" /></VisualState.Setters></VisualState>
                        <VisualState x:Name="Unchecked" />
                        <VisualState x:Name="Indeterminate" />
                    </VisualStateGroup>
                </VisualStateManager.VisualStateGroups>
                <Border x:Name="Hover" Opacity="0" Background="{ThemeResource SurfaceHoverBrush}" CornerRadius="{TemplateBinding CornerRadius}" />
                <Border Background="Transparent" BorderBrush="{ThemeResource BorderBrush}" BorderThickness="1" CornerRadius="{TemplateBinding CornerRadius}" />
                <Border x:Name="Chosen" Opacity="0" Background="{ThemeResource AccentBackgroundBrush}" BorderBrush="{ThemeResource PrimaryTextBrush}" BorderThickness="1" CornerRadius="{TemplateBinding CornerRadius}" />
                <ContentPresenter Content="{TemplateBinding Content}" Margin="{TemplateBinding Padding}" HorizontalAlignment="Stretch" VerticalAlignment="Top" />
            </Grid>
        </ControlTemplate>
        """));

    /// <summary>A card that is one choice of a group.</summary>
    internal static RadioButton Choice(FrameworkElement content, string group, string id, string name, Thickness padding, double radius)
    {
        var choice = new RadioButton
        {
            Template = ChoiceTemplate.Value, Content = content, GroupName = group, MinWidth = 0, MinHeight = 0, Padding = padding, CornerRadius = new(radius),
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch, UseSystemFocusVisuals = true,
        };
        return Kit.Named(choice, id, name);
    }
}

/// <summary>A few lines of text one under another, each with its colour. They change in place.</summary>
internal sealed class AdminTvSourcesLines : StackPanel
{
    private readonly double _size;
    private readonly List<AdminTvSourceTone> _tones = [];

    internal AdminTvSourcesLines(double size)
    {
        _size = size;
        Spacing = 2;
    }

    internal void Set(IReadOnlyList<AdminTvSourceLine> lines)
    {
        for (; _tones.Count > lines.Count; _tones.RemoveAt(_tones.Count - 1)) Children.RemoveAt(_tones.Count - 1);
        for (var at = 0; at < lines.Count; at++)
        {
            var made = at == _tones.Count;
            if (made)
            {
                Children.Add(Kit.Text("", _size));
                _tones.Add(lines[at].Tone);
            }
            var block = (TextBlock)Children[at];
            Kit.SetText(block, lines[at].Text);
            if (!made && _tones[at] == lines[at].Tone) continue;
            _tones[at] = lines[at].Tone;
            block.Foreground = AdminTvSourcesUi.Ink(lines[at].Tone);
        }
    }
}

/// <summary>A sentence with an icon before its first line.</summary>
internal sealed class AdminTvSourcesNote : Grid
{
    internal TextBlock Block { get; }

    internal AdminTvSourcesNote(string icon, TextBlock block, Brush? ink = null, double gap = 8)
    {
        Block = block;
        ColumnSpacing = gap;
        ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        var mark = Kit.Decorative(AdminTvSourcesUi.Icon(icon, 16, ink));
        mark.VerticalAlignment = VerticalAlignment.Top;
        mark.Margin = new(0, 2, 0, 0);
        Children.Add(mark);
        SetColumn(block, 1);
        Children.Add(block);
    }

    internal void Say(string? text)
    {
        Kit.Show(this, !string.IsNullOrEmpty(text));
        AdminSettingsUi.UpdateLiveText(Block, text ?? "");
    }
}

/// <summary>Views of rows that have an id, in a panel: kept while their row is listed, changed in place, and moved only when the order changed.</summary>
internal sealed class AdminTvSourcesViews<TRow, TView>(Panel panel, Func<TRow, string> key, Func<TRow, TView> create, Action<TView, TRow, bool> update)
    where TView : FrameworkElement
{
    private readonly Dictionary<string, TView> _views = new(StringComparer.Ordinal);

    internal void Set(IReadOnlyList<TRow> rows)
    {
        var listed = rows.Select(key).ToHashSet(StringComparer.Ordinal);
        foreach (var gone in _views.Keys.Where(id => !listed.Contains(id)).ToArray())
        {
            panel.Children.Remove(_views[gone]);
            _views.Remove(gone);
        }
        for (var at = 0; at < rows.Count; at++)
        {
            var id = key(rows[at]);
            if (!_views.TryGetValue(id, out var view)) panel.Children.Insert(at, _views[id] = view = create(rows[at]));
            else if (panel.Children.IndexOf(view) != at)
            {
                panel.Children.Remove(view);
                panel.Children.Insert(at, view);
            }
            update(view, rows[at], at == 0);
        }
    }

    internal TView? Of(string id) => _views.GetValueOrDefault(id);
}

/// <summary>Views of rows by their place, in a panel: another page of rows is drawn into the views there are.</summary>
internal sealed class AdminTvSourcesPlaces<TRow, TView>(Panel panel, Func<int, TView> create, Action<TView, TRow> update) where TView : FrameworkElement
{
    private readonly List<TView> _views = [];

    internal void Set(IReadOnlyList<TRow> rows)
    {
        for (; _views.Count > rows.Count; _views.RemoveAt(_views.Count - 1)) panel.Children.RemoveAt(_views.Count - 1);
        for (var at = 0; at < rows.Count; at++)
        {
            if (at == _views.Count)
            {
                _views.Add(create(at));
                panel.Children.Add(_views[at]);
            }
            update(_views[at], rows[at]);
        }
    }
}

/// <summary>
/// A card with a head and a body (WebUI <c>DetailCard</c>): radius 20, a line under the head, what it does at the head's end. Its side padding follows
/// the window.
/// </summary>
internal sealed class AdminTvSourcesCard
{
    private readonly TextBlock _title = Kit.Text("");
    private readonly TextBlock _description = Kit.Text("", 13, muted: true);
    private readonly Border _head;
    private readonly bool _padded;

    internal Border Root { get; }
    internal StackPanel Body { get; } = new();

    /// <param name="padded">Whether the body has the card's padding; a list has rows with their own.</param>
    internal AdminTvSourcesCard(string title, string id, string? description = null, FrameworkElement? actions = null, bool padded = true)
    {
        _padded = padded;
        _title.Text = title;
        _title.FontWeight = FontWeights.SemiBold;
        AutomationProperties.SetHeadingLevel(_title, AutomationHeadingLevel.Level2);
        _description.LineHeight = 21;
        var titles = new StackPanel { Spacing = 2, Children = { _title, _description } };
        Describe(description);
        _head = new Border
        {
            Child = new AdminUsersUi.SplitRow(titles, actions) { MinStart = 192, Gap = 12, RowGap = 8 },
            BorderThickness = new(0, 0, 0, 1), BorderBrush = AdminTvSourcesUi.Rule,
        };
        var stack = new StackPanel { Children = { _head, Body } };
        Root = Kit.Named(Kit.Panel(stack, Kit.Radius2Xl, 0), id, title);
        Root.BorderThickness = new(0);
        Fit(1440);
    }

    internal void Describe(string? text)
    {
        Kit.Show(_description, !string.IsNullOrEmpty(text));
        Kit.SetText(_description, text ?? "");
    }

    internal static double Gutter(double window) => window >= 640 ? 20 : 16;

    internal void Fit(double window)
    {
        var side = Gutter(window);
        _head.Padding = new(side, 14, side, 14);
        if (_padded) Body.Padding = new(side);
    }

    /// <summary>A head with nothing under it has no line of its own.</summary>
    internal void HeadOnly() => _head.BorderThickness = new(0);
}

/// <summary>A button that opens and closes what is under it, and says so.</summary>
internal sealed partial class AdminTvSourcesDisclosure : Button
{
    private bool _isOpen;

    internal bool IsOpen
    {
        get => _isOpen;
        set
        {
            if (value == _isOpen) return;
            _isOpen = value;
            FrameworkElementAutomationPeer.FromElement(this)?.RaisePropertyChangedEvent(ExpandCollapsePatternIdentifiers.ExpandCollapseStateProperty,
                State(!value), State(value));
        }
    }

    internal Action? Flip { get; init; }
    internal static ExpandCollapseState State(bool open) => open ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed;
    protected override AutomationPeer OnCreateAutomationPeer() => new AdminTvSourcesDisclosurePeer(this);
}

internal sealed partial class AdminTvSourcesDisclosurePeer(AdminTvSourcesDisclosure owner) : ButtonAutomationPeer(owner), IExpandCollapseProvider
{
    protected override object GetPatternCore(PatternInterface patternInterface) => patternInterface == PatternInterface.ExpandCollapse ? this : base.GetPatternCore(patternInterface);
    public ExpandCollapseState ExpandCollapseState => AdminTvSourcesDisclosure.State(owner.IsOpen);
    public void Expand() { if (!owner.IsOpen) owner.Flip?.Invoke(); }
    public void Collapse() { if (owner.IsOpen) owner.Flip?.Invoke(); }
}

/// <summary>
/// A panel that opens (WebUI <c>PanelSummary</c>): its title, and while it is closed the facts most often looked for in it. What it holds is there from
/// the start, so that opening it reads nothing and it opens at its full size.
/// </summary>
internal sealed class AdminTvSourcesSection
{
    private readonly TextBlock _facts = Kit.Text("", muted: true);
    private readonly Viewbox _closed = Kit.Icon("chevron-right", 14, Kit.Muted);
    private readonly Viewbox _opened = Kit.Icon("chevron-down", 14, Kit.Muted);
    private readonly AdminTvSourcesDisclosure _head;
    private readonly FrameworkElement _content;

    internal Border Root { get; }

    internal AdminTvSourcesSection(string title, string id, FrameworkElement content)
    {
        _content = content;
        var name = Kit.Text(title);
        name.FontWeight = FontWeights.SemiBold;
        var words = new LogsWrapPanel { Spacing = 12, RowSpacing = 2, CenterItemsVertically = true, VerticalAlignment = VerticalAlignment.Center };
        words.Children.Add(name);
        words.Children.Add(_facts);
        var row = new Grid { ColumnSpacing = 6 };
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        row.Children.Add(Kit.Decorative(new Grid { Children = { _closed, _opened }, VerticalAlignment = VerticalAlignment.Center }));
        Grid.SetColumn(words, 1);
        row.Children.Add(words);
        _head = new AdminTvSourcesDisclosure
        {
            Content = row, Style = (Style)Application.Current.Resources["GhostButtonStyle"], Flip = () => Open(!IsOpen),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        _head.MinHeight = 28;
        _head.Padding = new(4);
        _head.Margin = new(-4);
        _head.CornerRadius = new(Kit.RadiusMd);
        _head.Click += (_, _) => Open(!IsOpen);
        Kit.Named(_head, id + "Toggle", title);
        AutomationProperties.SetHeadingLevel(_head, AutomationHeadingLevel.Level2);
        Root = Kit.Named(Kit.Panel(new StackPanel { Children = { _head, content } }, Kit.Radius2Xl, 16), id);
        Show();
    }

    internal bool IsOpen => _head.IsOpen;

    internal void Open(bool open)
    {
        if (open == IsOpen) return;
        _head.IsOpen = open;
        Show();
    }

    /// <param name="room">What the facts are likely to be, while they are not known: the title has their room beside it, and nothing is said.</param>
    internal void SetFacts(string? facts, string room = "")
    {
        Kit.SetText(_facts, facts ?? room);
        _facts.Opacity = facts == null ? 0 : 1;
        AutomationProperties.SetHelpText(_head, facts ?? "");
    }

    /// <summary>What stands in the place of a closed section: as high as one with these facts, on a window they do not fit beside the title in as well.</summary>
    internal static Border Cover(string title, string facts)
    {
        var name = Kit.Text(title);
        name.FontWeight = FontWeights.SemiBold;
        var words = new LogsWrapPanel { Spacing = 12, RowSpacing = 2, CenterItemsVertically = true, Margin = new(20, 0, 0, 0), Opacity = 0 };
        words.Children.Add(name);
        words.Children.Add(Kit.Text(facts, muted: true));
        var cover = AdminTvSourcesUi.Skeleton(double.NaN, radius: Kit.Radius2Xl);
        cover.Padding = new(17);
        cover.Child = words;
        return cover;
    }

    private void Show()
    {
        Kit.Show(_content, IsOpen);
        Kit.Show(_facts, !IsOpen);
        Kit.Show(_opened, IsOpen);
        Kit.Show(_closed, !IsOpen);
    }
}

/// <summary>
/// A text field whose value the model holds. What was typed and not taken over yet is never written over: the field is set only when the model has a
/// value that did not come from it.
/// </summary>
internal sealed class AdminTvSourcesInput
{
    private readonly Brush _edge = Ui.Brush("InputBorderBrush");
    private string _known = "";

    internal TextBox Box { get; }
    internal event Action<string>? Typed;

    internal AdminTvSourcesInput(string name, string id, string placeholder = "", int maxLength = 0)
    {
        Box = LogsNativeUi.Input(placeholder, id, double.NaN);
        Box.MinWidth = 0;
        Box.BorderBrush = _edge;
        Box.MaxLength = maxLength;
        AutomationProperties.SetName(Box, name);
        Box.TextChanged += (_, _) =>
        {
            if (Box.Text == _known) return;
            _known = Box.Text;
            Typed?.Invoke(_known);
        };
    }

    internal void Show(string value)
    {
        if (value == _known) return;
        _known = value;
        if (Box.Text != value) Box.Text = value;
    }

    internal void Refuse(bool refused)
    {
        var edge = refused ? AdminTvSourcesUi.Red : _edge;
        if (refused == (Box.Tag is true)) return;
        Box.Tag = refused;
        Box.BorderBrush = edge;
    }

    internal static InputScope Digits => new() { Names = { new InputScopeName(InputScopeNameValue.Number) } };
}

/// <summary>A label, its control, what is wrong with it and what it means, one under another.</summary>
internal sealed class AdminTvSourcesField
{
    private readonly TextBlock _error;
    private readonly AdminTvSourcesInput? _input;

    internal StackPanel Root { get; } = new() { Spacing = 6 };
    internal TextBlock? Help { get; }

    internal AdminTvSourcesField(string label, FrameworkElement control, string id, string? help = null, double helpWidth = AdminTvSourcesUi.HelpWidth, AdminTvSourcesInput? input = null)
    {
        _input = input;
        _error = AdminTvSourcesUi.Problem(id + "Error", 12);
        Root.Children.Add(Kit.Decorative(Kit.Text(label, medium: true)));
        Root.Children.Add(control);
        Root.Children.Add(_error);
        if (help == null) return;
        Help = AdminTvSourcesUi.Help(help, helpWidth);
        Root.Children.Add(Help);
        if (input != null) AutomationProperties.SetHelpText(input.Box, help);
    }

    internal void Refuse(string? error)
    {
        AdminTvSourcesUi.Say(_error, error);
        _input?.Refuse(!string.IsNullOrEmpty(error));
    }
}

/// <summary>What a test of a source found, or why it failed (WebUI <c>TestResult</c>).</summary>
internal sealed class AdminTvSourcesTestView
{
    private readonly AdminTvSourcesNote _good = new("circle-check", Kit.Polite(Kit.Text("")), Ui.Brush("SuccessBrush"));
    private readonly AdminTvSourcesNote _bad = new("circle-alert", AdminTvSourcesUi.Problem("TvSourcesTestError"), AdminTvSourcesUi.Red);
    private readonly StackPanel _rejected = new() { Spacing = 2, Margin = new(24, 0, 0, 0) };
    private readonly AdminTvSourcesPlaces<string, TextBlock> _entries;

    internal StackPanel Root { get; } = new() { Spacing = 4, Visibility = Visibility.Collapsed };

    internal AdminTvSourcesTestView(string id)
    {
        Kit.Named(Root, id);
        Kit.Named(_good.Block, id + "Good");
        Kit.Named(_bad.Block, id + "Failed");
        _bad.Block.Visibility = Visibility.Visible;
        _entries = new(_rejected, _ => Kit.Text("", 12, muted: true), (block, text) => Kit.SetText(block, "\u2022  " + text));
        Root.Children.Add(_good);
        Root.Children.Add(_bad);
        Root.Children.Add(_rejected);
    }

    internal void Show(AdminTvSourceTestText? tested)
    {
        Kit.Show(Root, tested != null);
        _good.Say(tested is { Ok: true } ? string.Join(' ', tested.Sentences) : null);
        _bad.Say(tested is { Ok: false } ? string.Join(' ', tested.Sentences) : null);
        _entries.Set(tested?.Rejected ?? []);
        Kit.Show(_rejected, tested is { Rejected.Count: > 0 });
    }
}
