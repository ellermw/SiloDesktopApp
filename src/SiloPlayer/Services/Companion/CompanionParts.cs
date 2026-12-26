using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using SiloPlayer.Controls;
using SiloPlayer.Core.Services.WatchCompanion;
using SiloPlayer.Services.PlaybackMenus;

namespace SiloPlayer.Services.Companion;

/// <summary>
/// The rows, notices and links the companion's panel and card are built from: the player's own menu parts
/// (<see cref="PlaybackMenuStyle"/>), at the sizes of player-hud.css. Every text that comes from the server is set as text.
/// </summary>
internal static class CompanionParts
{
    internal static double TextScale => App.Services?.GetService<AccessibilityService>()?.TextScaleFactor ?? 1;

    /// <summary>A subtitle or recap language by its name in the interface language.</summary>
    internal static string Language(string tag) => tag.Contains('-') ? SiloPlayer.Core.Services.MediaLanguageCatalog.Label(tag) : PlayerService.LanguageCodeToName(tag);

    /// <summary>Gives a part the viewer's text size and weight once it is in the window, where its own font is known.</summary>
    internal static T Sized<T>(T part) where T : FrameworkElement
    {
        part.Loaded += (_, _) => App.Services?.GetService<AccessibilityService>()?.ApplySavedToNew(part);
        return part;
    }

    /// <summary>Text the server sent: whole, wrapped, and read in the direction it is written in.</summary>
    internal static TextBlock Content(string text, double size = 15, double lineHeight = 19.5) => new()
    {
        Text = text, FontSize = size, LineHeight = lineHeight, LineStackingStrategy = LineStackingStrategy.BlockLineHeight, Foreground = PlaybackMenuStyle.Paper,
        TextWrapping = TextWrapping.Wrap, TextReadingOrder = TextReadingOrder.DetectFromContent, TextAlignment = TextAlignment.DetectFromContent,
        VerticalAlignment = VerticalAlignment.Center,
    };

    /// <summary>.hud-item-secondary as a paragraph: a scope, a footer or a note.</summary>
    internal static TextBlock Small(string text = "") => new()
    {
        Text = text, FontSize = 12, LineHeight = 18, LineStackingStrategy = LineStackingStrategy.BlockLineHeight, Foreground = PlaybackMenuStyle.Ash,
        TextWrapping = TextWrapping.Wrap,
    };

    /// <summary>The label at the end of a row: an episode and a time.</summary>
    internal static TextBlock When(string text) => new()
    {
        Text = text, FontSize = 12, Foreground = PlaybackMenuStyle.Ash, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.NoWrap,
    };

    /// <summary>The line under a tab's title. It keeps its height while it is empty, so nothing below it moves when it is known.</summary>
    internal static TextBlock Scope()
    {
        var scope = Small();
        scope.TextWrapping = TextWrapping.NoWrap;
        scope.TextTrimming = TextTrimming.CharacterEllipsis;
        scope.MinHeight = 18;
        scope.Margin = new Thickness(16, 0, 16, 8);
        return scope;
    }

    internal static void SetText(TextBlock block, string text)
    {
        if (block.Text != text) block.Text = text;
    }

    internal static void Show(UIElement element, bool visible)
    {
        var visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (element.Visibility != visibility) element.Visibility = visibility;
    }

    /// <summary>A Lucide icon. A picture of a thing (play, replay) keeps its direction in a right-to-left panel; an arrow follows the reading direction.</summary>
    internal static Viewbox Icon(string name, double size, Brush brush, double stroke = 2, bool mirrored = false)
    {
        var path = WebUiIcon.CreatePath(name switch
        {
            "x" => "M18 6 6 18 M6 6l12 12",
            "chevron-down" => "m6 9 6 6 6-6",
            "chevron-right" => "m9 18 6-6-6-6",
            "arrow-up" => "m5 12 7-7 7 7 M12 19V5",
            "rotate-ccw" => "M3 12a9 9 0 1 0 9-9 9.75 9.75 0 0 0-6.74 2.74L3 8 M3 3v5h5",
            _ => "M5 5a2 2 0 0 1 3.008-1.728l11.997 6.998a2 2 0 0 1 .003 3.458l-12 7A2 2 0 0 1 5 19z", // play
        });
        path.Stroke = brush;
        path.StrokeThickness = stroke;
        var canvas = new Canvas { Width = 24, Height = 24 };
        canvas.Children.Add(path);
        var icon = new Viewbox { Width = size, Height = size, Child = canvas, IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Center };
        if (!mirrored) icon.FlowDirection = FlowDirection.LeftToRight;
        return icon;
    }

    /// <summary>.hud-icon-btn: a 44px round button.</summary>
    internal static Button IconButton(string icon, string name, Action click)
    {
        var button = new Button
        {
            Width = 44, Height = 44, Padding = new Thickness(0), CornerRadius = new CornerRadius(22), Content = Icon(icon, 22, PlaybackMenuStyle.Paper, 1.75),
        };
        PlaybackMenuStyle.Paint(button, PlaybackMenuStyle.Clear, PlaybackMenuStyle.Hover, PlaybackMenuStyle.Paper);
        AutomationProperties.SetName(button, name);
        button.Click += (_, _) => click();
        return button;
    }

    /// <summary>.hud-item as a button. <paramref name="name"/> is what is read out when the words on it do not say what it does.</summary>
    internal static T Row<T>(T button, UIElement content, Action click, string? name = null) where T : Button
    {
        button.MinHeight = 44; button.Margin = new Thickness(6, 0, 6, 0); button.Padding = new Thickness(10, 8, 10, 8); button.CornerRadius = new CornerRadius(10);
        button.HorizontalAlignment = HorizontalAlignment.Stretch; button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.FontSize = 15; button.FontWeight = FontWeights.Normal; button.Content = content;
        PlaybackMenuStyle.Paint(button, PlaybackMenuStyle.Clear, PlaybackMenuStyle.Hover, PlaybackMenuStyle.Paper);
        if (name != null) AutomationProperties.SetName(button, name);
        button.Click += (_, _) => click();
        return button;
    }

    /// <summary>.hud-item that does nothing: a line that cannot be opened or sought to.</summary>
    internal static Border TextRow(UIElement content) => new() { MinHeight = 44, Margin = new Thickness(6, 0, 6, 0), Padding = new Thickness(10, 8, 10, 8), Child = content };

    /// <summary>A row's columns: the text takes what the parts after it leave.</summary>
    internal static Grid Columns(FrameworkElement text, params FrameworkElement?[] after)
    {
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.Children.Add(text);
        foreach (var part in after)
        {
            if (part == null) continue;
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(part, row.ColumnDefinitions.Count - 1);
            row.Children.Add(part);
        }
        return row;
    }

    /// <summary>A semibold label with its dimmer part.</summary>
    internal static TextBlock Label(CompanionLabel label)
    {
        var block = new TextBlock { FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = PlaybackMenuStyle.Paper, TextTrimming = TextTrimming.CharacterEllipsis };
        if (label.Before.Length > 0) block.Inlines.Add(new Run { Text = label.Before });
        if (label.Sub.Length > 0)
            block.Inlines.Add(new Run { Text = label.Sub, FontSize = 12 * TextScale, FontWeight = FontWeights.Normal, Foreground = PlaybackMenuStyle.Ash });
        if (label.After.Length > 0) block.Inlines.Add(new Run { Text = label.After });
        return block;
    }

    /// <summary>A small underlined link in a footer.</summary>
    internal static Button Link(Action click, out TextBlock text)
    {
        text = Small();
        text.TextDecorations = Windows.UI.Text.TextDecorations.Underline;
        var button = new Button { MinHeight = 24, MinWidth = 0, Padding = new Thickness(2, 0, 2, 0), CornerRadius = new CornerRadius(4), Content = text };
        PlaybackMenuStyle.Paint(button, PlaybackMenuStyle.Clear, PlaybackMenuStyle.Clear, PlaybackMenuStyle.Ash);
        button.Click += (_, _) => click();
        return button;
    }

    /// <summary>The line above a footer.</summary>
    internal static Border Footer(UIElement content) => new()
    {
        BorderBrush = PlaybackMenuStyle.Hover, BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(16, 8, 16, 4), Child = content,
    };

    internal static bool HasFocus(UIElement? element)
    {
        if (element?.XamlRoot is not { } root) return false;
        for (var focused = FocusManager.GetFocusedElement(root) as DependencyObject; focused != null; focused = VisualTreeHelper.GetParent(focused))
            if (ReferenceEquals(focused, element)) return true;
        return false;
    }
}

/// <summary>A line that says what a tab is doing or why it has nothing; a second, smaller line can follow. A change is read out.</summary>
internal sealed class CompanionNotice : StackPanel
{
    private readonly TextBlock _text = new()
    {
        FontSize = 14, LineHeight = 20, LineStackingStrategy = LineStackingStrategy.BlockLineHeight, TextWrapping = TextWrapping.Wrap, Foreground = PlaybackMenuStyle.Paper,
    };
    private readonly TextBlock _detail = CompanionParts.Small();

    internal CompanionNotice()
    {
        Padding = new Thickness(16, 12, 16, 12);
        Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(_text, AutomationLiveSetting.Polite);
        Children.Add(_text);
        Children.Add(_detail);
    }

    internal string Text => _text.Text;

    internal void Set(string? text, string detail = "")
    {
        var changed = _text.Text != (text ?? "") || _detail.Text != detail;
        CompanionParts.SetText(_text, text ?? "");
        CompanionParts.SetText(_detail, detail);
        CompanionParts.Show(_detail, detail.Length > 0);
        CompanionParts.Show(this, !string.IsNullOrEmpty(text));
        if (changed && !string.IsNullOrEmpty(text)) FrameworkElementAutomationPeer.FromElement(_text)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}

/// <summary>
/// The scrolling part of a tab. Its top and bottom edges fade while more lies past them (official ScrollFade), and a row that the
/// keyboard reaches stops clear of both fades.
/// </summary>
internal sealed class CompanionScroll : Grid
{
    private const double Fade = 24;
    private readonly Border _above = Edge(top: true), _below = Edge(top: false);

    internal CompanionScroll(FrameworkElement content)
    {
        Viewer = new ScrollViewer
        {
            Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollMode = ScrollMode.Disabled, ZoomMode = ZoomMode.Disabled, IsTabStop = false,
        };
        content.VerticalAlignment = VerticalAlignment.Top;
        // A tab that is not on screen when the window opens gets its text size once it is.
        CompanionParts.Sized(content);
        Children.Add(Viewer);
        Children.Add(_above);
        Children.Add(_below);
        Viewer.ViewChanged += (_, _) => Measure();
        Viewer.SizeChanged += (_, _) => Measure();
        content.SizeChanged += (_, _) => Measure();
        content.BringIntoViewRequested += (_, args) =>
        {
            args.AnimationDesired = false;
            args.TargetRect = new Windows.Foundation.Rect(args.TargetRect.X, args.TargetRect.Y - Fade, args.TargetRect.Width, args.TargetRect.Height + 2 * Fade);
        };
    }

    internal ScrollViewer Viewer { get; }

    internal void ToTop() => Viewer.ChangeView(null, 0, null, disableAnimation: true);

    private void Measure()
    {
        _above.Opacity = Viewer.VerticalOffset > 1 ? 1 : 0;
        _below.Opacity = Viewer.ScrollableHeight - Viewer.VerticalOffset > 1 ? 1 : 0;
        // Text alone has nothing to focus, so the area itself takes the keys that scroll it.
        Viewer.IsTabStop = Viewer.ScrollableHeight > 1;
    }

    private static Border Edge(bool top)
    {
        var fade = new LinearGradientBrush { StartPoint = new Windows.Foundation.Point(0, top ? 0 : 1), EndPoint = new Windows.Foundation.Point(0, top ? 1 : 0) };
        fade.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(255, 16, 16, 19), Offset = 0 });
        fade.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(0, 16, 16, 19), Offset = 1 });
        return new Border { Height = Fade, Background = fade, IsHitTestVisible = false, Opacity = 0, VerticalAlignment = top ? VerticalAlignment.Top : VerticalAlignment.Bottom };
    }
}

/// <summary>Rows that follow a list in place: a row that did not change is not touched, so scroll and focus stay where they are.</summary>
internal sealed class CompanionRows
{
    private readonly List<object> _keys = [];

    internal StackPanel Host { get; } = new();
    internal int Count => _keys.Count;

    /// <param name="key">Everything the row shows. An equal key keeps the row.</param>
    internal void Set<T>(IReadOnlyList<T> items, Func<T, int, object> key, Func<T, int, FrameworkElement> build)
    {
        for (var index = 0; index < items.Count; index++)
        {
            var next = key(items[index], index);
            if (index < _keys.Count && _keys[index].Equals(next)) continue;
            var row = CompanionParts.Sized(build(items[index], index));
            if (index == _keys.Count)
            {
                Host.Children.Add(row);
                _keys.Add(next);
                continue;
            }
            if (row is Control control && CompanionParts.HasFocus(Host.Children[index]))
                control.Loaded += (_, _) => control.Focus(FocusState.Programmatic);
            Host.Children[index] = row;
            _keys[index] = next;
        }
        while (_keys.Count > items.Count)
        {
            Host.Children.RemoveAt(_keys.Count - 1);
            _keys.RemoveAt(_keys.Count - 1);
        }
        CompanionParts.Show(Host, items.Count > 0);
    }

    internal void Clear() => Set(Array.Empty<object>(), (item, _) => item, (_, _) => new Grid());
}

/// <summary>A row that opens and closes what follows it, and says so to UI Automation.</summary>
internal sealed class CompanionDisclosure : Button
{
    private bool _open;
    internal Action? Flip { get; set; }
    internal bool Open
    {
        get => _open;
        set
        {
            if (_open == value) return;
            _open = value;
            if (FrameworkElementAutomationPeer.FromElement(this) is CompanionDisclosurePeer peer)
                peer.RaisePropertyChangedEvent(ExpandCollapsePatternIdentifiers.ExpandCollapseStateProperty, CompanionDisclosurePeer.State(!value), CompanionDisclosurePeer.State(value));
        }
    }
    protected override AutomationPeer OnCreateAutomationPeer() => new CompanionDisclosurePeer(this);
}

internal sealed class CompanionDisclosurePeer(CompanionDisclosure owner) : ButtonAutomationPeer(owner), IExpandCollapseProvider
{
    internal static ExpandCollapseState State(bool open) => open ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed;
    protected override object GetPatternCore(PatternInterface patternInterface) =>
        patternInterface == PatternInterface.ExpandCollapse ? this : base.GetPatternCore(patternInterface);
    public ExpandCollapseState ExpandCollapseState => State(owner.Open);
    public void Expand() { if (!owner.Open) owner.Flip?.Invoke(); }
    public void Collapse() { if (owner.Open) owner.Flip?.Invoke(); }
}

/// <summary>What the foot of a recap says about its translation, with the switch between it and the original.</summary>
internal sealed class CompanionTranslationRow : StackPanel
{
    private readonly TextBlock _note = CompanionParts.Small(), _switchText, _failed = CompanionParts.Small();
    private readonly Button _switch;

    internal CompanionTranslationRow(Action toggle)
    {
        _switch = CompanionParts.Link(toggle, out _switchText);
        _switch.HorizontalAlignment = HorizontalAlignment.Right;
        _note.VerticalAlignment = VerticalAlignment.Center;
        _failed.Margin = new Thickness(0, 0, 0, 4);
        AutomationProperties.SetLiveSetting(_note, AutomationLiveSetting.Polite);
        AutomationProperties.SetLiveSetting(_failed, AutomationLiveSetting.Polite);
        var line = CompanionParts.Columns(_note, _switch);
        line.Margin = new Thickness(0, 0, 0, 4);
        Children.Add(line);
        Children.Add(_failed);
    }

    internal void Set(RecapTranslation translation)
    {
        CompanionParts.Show(this, translation.State != RecapTranslationState.None);
        CompanionParts.SetText(_note, WatchCompanionText.TranslationNote(translation.State, translation.Language is { } language ? CompanionParts.Language(language) : ""));
        var label = WatchCompanionText.TranslationSwitch(translation.State);
        CompanionParts.SetText(_switchText, label ?? "");
        CompanionParts.Show(_switch, label != null);
        CompanionParts.SetText(_failed, translation.OriginalFailed ? WatchCompanionText.OriginalFailed : "");
        CompanionParts.Show(_failed, translation.OriginalFailed);
    }
}
