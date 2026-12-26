using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>The small pieces the Channels page is drawn from: Lucide 0.576.0 icons, texts, buttons, links and notices, at the WebUI's sizes.</summary>
internal static class AdminTvChannelsUi
{
    // The WebUI's corners: --radius is 12 px, md and lg at and under it, xl and 2xl over it.
    internal const double RadiusMd = 10, RadiusLg = 12, RadiusXl = 16, Radius2Xl = 20;

    internal static Brush Ink => Ui.Brush("PrimaryTextBrush");
    internal static Brush Muted => Ui.Brush("SecondaryTextBrush");
    internal static Brush Line => Ui.Brush("BorderBrush");
    internal static Brush Clear { get; } = new SolidColorBrush(Colors.Transparent);

    private static string? PathData(string name) => name switch
    {
        "arrow-up-down" => "M21 16l-4 4-4-4 M17 20V4 M3 8l4-4 4 4 M7 4v16",
        "building-2" => "M10 12h4 M10 8h4 M14 21v-3a2 2 0 0 0-4 0v3 M6 10H4a2 2 0 0 0-2 2v7a2 2 0 0 0 2 2h16a2 2 0 0 0 2-2V9a2 2 0 0 0-2-2h-2 M6 21V5a2 2 0 0 1 2-2h8a2 2 0 0 1 2 2v16",
        "calendar-days" => "M8 2v4 M16 2v4 M5 4h14a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V6a2 2 0 0 1 2-2z M3 10h18 M8 14h.01 M12 14h.01 M16 14h.01 M8 18h.01 M12 18h.01 M16 18h.01",
        "calendar-range" => "M5 4h14a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V6a2 2 0 0 1 2-2z M16 2v4 M3 10h18 M8 2v4 M17 14h-6 M13 18H7 M7 14h.01 M17 18h.01",
        "chevron-left" => "M15 18l-6-6 6-6",
        "ellipsis" => "M13 12a1 1 0 1 1-2 0 1 1 0 0 1 2 0 M20 12a1 1 0 1 1-2 0 1 1 0 0 1 2 0 M6 12a1 1 0 1 1-2 0 1 1 0 0 1 2 0",
        "grip-vertical" => "M10 12a1 1 0 1 1-2 0 1 1 0 0 1 2 0 M10 5a1 1 0 1 1-2 0 1 1 0 0 1 2 0 M10 19a1 1 0 1 1-2 0 1 1 0 0 1 2 0 M16 12a1 1 0 1 1-2 0 1 1 0 0 1 2 0 M16 5a1 1 0 1 1-2 0 1 1 0 0 1 2 0 M16 19a1 1 0 1 1-2 0 1 1 0 0 1 2 0",
        "layers" => "M12.83 2.18a2 2 0 0 0-1.66 0L2.6 6.08a1 1 0 0 0 0 1.83l8.58 3.91a2 2 0 0 0 1.66 0l8.58-3.9a1 1 0 0 0 0-1.83z M2 12a1 1 0 0 0 .58.91l8.6 3.91a2 2 0 0 0 1.65 0l8.58-3.9A1 1 0 0 0 22 12 M2 17a1 1 0 0 0 .58.91l8.6 3.91a2 2 0 0 0 1.65 0l8.58-3.9A1 1 0 0 0 22 17",
        "library-big" => "M4 3h6a1 1 0 0 1 1 1v16a1 1 0 0 1-1 1H4a1 1 0 0 1-1-1V4a1 1 0 0 1 1-1z M7 3v18 M20.4 18.9c.2.5-.1 1.1-.6 1.3l-1.9.7c-.5.2-1.1-.1-1.3-.6L11.1 5.1c-.2-.5.1-1.1.6-1.3l1.9-.7c.5-.2 1.1.1 1.3.6Z",
        "plus" => "M5 12h14 M12 5v14",
        "rotate-ccw" => "M3 12a9 9 0 1 0 9-9 9.75 9.75 0 0 0-6.74 2.74L3 8 M3 3v5h5",
        "settings" => "M9.671 4.136a2.34 2.34 0 0 1 4.659 0 2.34 2.34 0 0 0 3.319 1.915 2.34 2.34 0 0 1 2.33 4.033 2.34 2.34 0 0 0 0 3.831 2.34 2.34 0 0 1-2.33 4.033 2.34 2.34 0 0 0-3.319 1.915 2.34 2.34 0 0 1-4.659 0 2.34 2.34 0 0 0-3.32-1.915 2.34 2.34 0 0 1-2.33-4.033 2.34 2.34 0 0 0 0-3.831A2.34 2.34 0 0 1 6.35 6.051a2.34 2.34 0 0 0 3.319-1.915 M15 12a3 3 0 1 1-6 0 3 3 0 0 1 6 0",
        "shuffle" => "M18 14l4 4-4 4 M18 2l4 4-4 4 M2 18h1.973a4 4 0 0 0 3.3-1.7l5.454-8.6a4 4 0 0 1 3.3-1.7H22 M2 6h1.972a4 4 0 0 1 3.6 2.2 M22 18h-6.041a4 4 0 0 1-3.3-1.8l-.359-.45",
        "tag" => "M12.586 2.586A2 2 0 0 0 11.172 2H4a2 2 0 0 0-2 2v7.172a2 2 0 0 0 .586 1.414l8.704 8.704a2.426 2.426 0 0 0 3.42 0l6.58-6.58a2.426 2.426 0 0 0 0-3.42z M8 7.5a.5.5 0 1 1-1 0 .5.5 0 0 1 1 0",
        "triangle-alert" => "M21.73 18l-8-14a2 2 0 0 0-3.48 0l-8 14A2 2 0 0 0 4 21h16a2 2 0 0 0 1.73-3 M12 9v4 M12 17h.01",
        "user" => "M19 21v-2a4 4 0 0 0-4-4H9a4 4 0 0 0-4 4v2 M16 7a4 4 0 1 1-8 0 4 4 0 0 1 8 0",
        _ => null,
    };

    /// <summary>A stroke icon of the 24-unit grid. A name this page has no path for is one of the shared Admin icons.</summary>
    internal static Viewbox Icon(string name, double size, Brush? ink = null)
    {
        if (PathData(name) is not { } data) return Ui.Icon(name, size, ink ?? Ink);
        var path = WebUiIcon.CreatePath(data);
        path.Stroke = ink ?? Ink;
        var canvas = new Canvas { Width = 24, Height = 24 };
        canvas.Children.Add(path);
        return new Viewbox { Width = size, Height = size, Child = canvas, IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Center };
    }

    internal static TextBlock Text(string text, double size = 14, bool muted = false, bool wrap = true, bool medium = false) => new()
    {
        Text = text, FontSize = size, Foreground = muted ? Muted : Ink, FontWeight = medium ? FontWeights.Medium : FontWeights.Normal,
        LineHeight = size <= 12 ? 16 : 20, LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
        TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap, TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis,
        VerticalAlignment = VerticalAlignment.Center,
    };

    internal static void Show(UIElement element, bool shown)
    {
        var visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        if (element.Visibility != visibility) element.Visibility = visibility;
    }

    internal static void SetText(TextBlock block, string text)
    {
        if (block.Text != text) block.Text = text;
    }

    internal static void SetTip(FrameworkElement element, string? text)
    {
        if (ToolTipService.GetToolTip(element) as string != text) ToolTipService.SetToolTip(element, text);
    }

    internal static T Named<T>(T element, string id, string? name = null) where T : FrameworkElement
    {
        AutomationProperties.SetAutomationId(element, id);
        if (name != null) AutomationProperties.SetName(element, name);
        return element;
    }

    /// <summary>Drawn, and not read out: what it shows is said in words beside it.</summary>
    internal static T Decorative<T>(T element) where T : FrameworkElement
    {
        AutomationProperties.SetAccessibilityView(element, AccessibilityView.Raw);
        return element;
    }

    internal static T Polite<T>(T element) where T : FrameworkElement
    {
        AutomationProperties.SetLiveSetting(element, AutomationLiveSetting.Polite);
        return element;
    }

    /// <summary>A labelled button, 36 high or 32 (<c>size="sm"</c>), with an icon before its label.</summary>
    internal static Button Action(string label, string id, string? icon = null, string style = "OutlineButtonStyle", double height = 32)
    {
        var small = height <= 32;
        var button = new Button { Style = (Style)Application.Current.Resources[style] };
        button.Height = height;
        button.MinHeight = 0;
        button.MinWidth = 0;
        button.Padding = small ? new(icon == null ? 12 : 10, 0, icon == null ? 12 : 10, 0) : new(icon == null ? 16 : 12, 0, icon == null ? 16 : 12, 0);
        button.CornerRadius = new(RadiusMd);
        button.FontSize = 14;
        SetLabel(button, label, icon, style);
        return Named(button, id, label);
    }

    private static void SetLabel(Button button, string label, string? icon, string style)
    {
        if (icon == null) { button.Content = label; return; }
        var ink = style switch
        {
            "AccentButtonStyle" => Ui.Brush("AccentForegroundBrush"),
            "DestructiveButtonStyle" => Ui.Brush("DestructiveForegroundBrush"),
            _ => Ink,
        };
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = button.Height <= 32 ? 6 : 8 };
        content.Children.Add(Icon(icon, 16, ink));
        content.Children.Add(new TextBlock { Text = label, FontSize = 14, Foreground = ink, VerticalAlignment = VerticalAlignment.Center });
        button.Content = content;
    }

    /// <summary>The label of a button made without an icon.</summary>
    internal static void Relabel(Button button, string label)
    {
        if (button.Content as string == label) return;
        button.Content = label;
        AutomationProperties.SetName(button, label);
    }

    internal static Button IconAction(string icon, string name, string id, string style = "GhostButtonStyle", double size = 32)
    {
        var button = new Button { Style = (Style)Application.Current.Resources[style] };
        button.Width = button.Height = size;
        button.MinWidth = button.MinHeight = 0;
        button.Padding = new(0);
        button.CornerRadius = new(RadiusMd);
        button.Content = Icon(icon, 16);
        return Named(button, id, name);
    }

    /// <summary>A button of a group of which one is on (<c>variant</c> secondary or ghost): only its ground says so, so it never changes size.</summary>
    internal static void SetPressed(Button button, bool pressed)
    {
        button.Background = pressed ? Ui.Brush("SecondaryBackgroundBrush") : Clear;
        button.Foreground = pressed ? Ui.Brush("SecondaryForegroundBrush") : Ink;
        AutomationProperties.SetItemStatus(button, pressed ? "pressed" : "");
    }

    private static readonly Lazy<ControlTemplate> LinkTemplate = new(() => (ControlTemplate)XamlReader.Load(
        """
        <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" TargetType="Button">
            <Border Background="Transparent">
                <ContentPresenter Content="{TemplateBinding Content}" HorizontalAlignment="{TemplateBinding HorizontalContentAlignment}" VerticalAlignment="Center" />
            </Border>
        </ControlTemplate>
        """));

    /// <summary>Text or a chip that opens something: no ground of its own, and the shared focus ring.</summary>
    internal static Button Bare(FrameworkElement content, string id, string name, Action press)
    {
        var button = new Button
        {
            Template = LinkTemplate.Value, Content = content, MinHeight = 0, MinWidth = 0, Padding = new(0), CornerRadius = new(4), UseSystemFocusVisuals = true,
            HorizontalAlignment = HorizontalAlignment.Left, HorizontalContentAlignment = HorizontalAlignment.Left,
        };
        button.Click += (_, _) => press();
        return Named(button, id, name);
    }

    /// <summary>Underlined text that opens <paramref name="press"/>, or the same text without a line under it when there is nothing to open.</summary>
    internal static FrameworkElement Link(TextBlock text, string id, Action? press)
    {
        if (press == null) return Named(text, id);
        text.TextDecorations = Windows.UI.Text.TextDecorations.Underline;
        return Bare(text, id, text.Text, press);
    }

    /// <summary><c>surface-panel-subtle rounded-xl p-3 text-sm</c>.</summary>
    internal static Border Subtle(UIElement child) => new()
    {
        Child = child, Padding = new(12), CornerRadius = new(RadiusXl), BorderThickness = new(1),
        Background = Ui.Solid(Ui.Surface, .72), BorderBrush = Ui.Solid(Ui.Border, .62),
    };

    /// <summary><c>surface-panel</c>.</summary>
    internal static Border Panel(UIElement child, double radius, double padding) => new()
    {
        Child = child, Padding = new(padding), CornerRadius = new(radius), BorderThickness = new(1),
        Background = Ui.Solid(Ui.Surface, .90), BorderBrush = Ui.Solid(Ui.Border, .72),
    };

    /// <summary>The warning box: an icon at its start, what it says beside it.</summary>
    internal static Border Warning(string icon, UIElement content)
    {
        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        var mark = Icon(icon, 16, Ui.Brush("WarningLabelBrush"));
        mark.VerticalAlignment = VerticalAlignment.Top;
        mark.Margin = new(0, 2, 0, 0);
        row.Children.Add(mark);
        Grid.SetColumn((FrameworkElement)content, 1);
        row.Children.Add(content);
        return Polite(new Border
        {
            Child = row, Padding = new(12), CornerRadius = new(RadiusXl), BorderThickness = new(1),
            Background = Ui.Solid(Ui.Warning, .10), BorderBrush = Ui.Solid(Ui.Warning, .40),
        });
    }

    /// <summary>A badge: <c>outline</c>, <c>secondary</c>, or the plain one.</summary>
    internal static Border Badge(TextBlock text, string variant = "outline")
    {
        text.FontSize = 12;
        text.LineHeight = 16;
        text.FontWeight = FontWeights.Medium;
        text.TextWrapping = TextWrapping.NoWrap;
        text.TextTrimming = TextTrimming.CharacterEllipsis;
        text.Foreground = Ui.Brush(variant switch { "outline" => "PrimaryTextBrush", "secondary" => "SecondaryForegroundBrush", _ => "AccentForegroundBrush" });
        return new Border
        {
            Child = text, Padding = new(8, 2, 8, 2), CornerRadius = new(RadiusMd), BorderThickness = new(1), VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            BorderBrush = variant == "outline" ? Line : Clear,
            Background = variant switch { "outline" => Clear, "secondary" => Ui.Brush("SecondaryBackgroundBrush"), _ => Ui.Brush("AccentBrush") },
        };
    }

    /// <summary>A flyout without a ground of its own size: rounded, with <paramref name="padding"/> around its content.</summary>
    internal static Flyout Popover(FrameworkElement content, double padding, double maxWidth)
    {
        var style = new Style(typeof(FlyoutPresenter));
        style.Setters.Add(new Setter(Control.CornerRadiusProperty, new CornerRadius(RadiusMd)));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(padding)));
        style.Setters.Add(new Setter(FrameworkElement.MinWidthProperty, 0d));
        style.Setters.Add(new Setter(FrameworkElement.MaxWidthProperty, maxWidth));
        return new Flyout { Content = content, FlyoutPresenterStyle = style, AreOpenCloseAnimationsEnabled = false };
    }
}

/// <summary>
/// A text that can say one of several things: it takes the room of the longest of them, so that what is under it stays where it is when the
/// answer comes.
/// </summary>
internal sealed class AdminTvReservedText : Grid
{
    private readonly TextBlock _shown;

    internal AdminTvReservedText(TextBlock shown)
    {
        _shown = shown;
        shown.VerticalAlignment = VerticalAlignment.Top;
        Children.Add(shown);
    }

    internal void Reserve(IEnumerable<string> texts)
    {
        while (Children.Count > 1) Children.RemoveAt(1);
        foreach (var text in texts)
        {
            var sizer = AdminTvChannelsUi.Decorative(AdminTvChannelsUi.Text(text, _shown.FontSize));
            sizer.Opacity = 0;
            sizer.IsHitTestVisible = false;
            Children.Add(sizer);
        }
    }

    internal void Say(string text) => AdminSettingsUi.UpdateLiveText(_shown, text);
}

/// <summary>A select of values with labels. Its box keeps its width whatever is chosen, and a label too long for it ends in an ellipsis.</summary>
internal sealed class AdminTvSelect
{
    private static readonly Lazy<DataTemplate> Label = new(() => (DataTemplate)XamlReader.Load(
        """
        <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
            <TextBlock Text="{Binding}" TextTrimming="CharacterEllipsis" TextWrapping="NoWrap" />
        </DataTemplate>
        """));

    private IReadOnlyList<(string Value, string Label)> _options = [];
    private string? _value;
    private bool _syncing;

    internal ComboBox Box { get; }
    internal event Action<string>? Chosen;

    internal AdminTvSelect(string id, string name, double width)
    {
        Box = new ComboBox
        {
            Width = width, Height = 36, MinHeight = 0, FontSize = 14, Padding = new(12, 5, 12, 5), CornerRadius = new(AdminTvChannelsUi.RadiusMd),
            Background = Ui.Brush("AppBackgroundBrush"), BorderBrush = Ui.Brush("InputBorderBrush"), HorizontalContentAlignment = HorizontalAlignment.Stretch,
            ItemTemplate = Label.Value,
        };
        AdminTvChannelsUi.Named(Box, id, name);
        Box.SelectionChanged += (_, _) =>
        {
            if (_syncing || Box.SelectedIndex < 0 || Box.SelectedIndex >= _options.Count) return;
            var value = _options[Box.SelectedIndex].Value;
            if (value == _value) return;
            _value = value;
            Chosen?.Invoke(value);
        };
    }

    /// <summary>Shows the choices and the one chosen; a value that is none of them leaves the box empty, with its placeholder.</summary>
    internal void Set(IReadOnlyList<(string Value, string Label)> options, string? value)
    {
        _syncing = true;
        try
        {
            if (!_options.SequenceEqual(options))
            {
                _options = [.. options];
                Box.ItemsSource = options.Select(option => option.Label).ToArray();
            }
            _value = value;
            var index = -1;
            for (var at = 0; at < options.Count && index < 0; at++) if (options[at].Value == value) index = at;
            if (Box.SelectedIndex != index) Box.SelectedIndex = index;
        }
        finally { _syncing = false; }
    }
}
