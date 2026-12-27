using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace SiloPlayer.Controls.Live;

/// <summary>The player's own colors (WebUI <c>player-hud.css</c>), which sit on a picture and follow no theme. One brush each.</summary>
internal static class HudColors
{
    internal static SolidColorBrush Paper => LiveUi.Solid(0xF5F3EF);
    internal static SolidColorBrush Ash => LiveUi.Solid(0xBDBAB3);
    internal static SolidColorBrush Ink => LiveUi.Solid(0x0E0E11);
    internal static SolidColorBrush Hairline => LiveUi.Solid(0xFFFFFF, 31);
    internal static SolidColorBrush Hover => LiveUi.Solid(0xFFFFFF, 26);
    /// <summary>The panels' near-black glass, over the black beside a picture that was moved aside.</summary>
    internal static SolidColorBrush Panel => LiveUi.Solid(0x0F0F12);

    internal static TextBlock Text(double size, Windows.UI.Text.FontWeight? weight = null, double lineHeight = 0, bool ash = false, int lines = 1)
    {
        var text = LiveUi.Text(size, weight, lineHeight: lineHeight, lines: lines);
        text.Foreground = ash ? Ash : Paper;
        return text;
    }
}

/// <summary>
/// A button of the player's panels: a ground, a ground under the pointer, and a ring while the keyboard is on it. It has no
/// states, no storyboards and no resources of its own, so a list of them costs little.
/// </summary>
internal class HudButton : Button
{
    private static ControlTemplate? s_template;
    private Brush _rest = LiveUi.Clear, _hover = HudColors.Hover, _ring = HudColors.Paper;
    private bool _tabStop = true;

    internal HudButton()
    {
        Template = s_template ??= (ControlTemplate)XamlReader.Load("""
            <ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' TargetType='Button'>
              <ContentPresenter Content='{TemplateBinding Content}' Background='{TemplateBinding Background}' BackgroundSizing='OuterBorderEdge'
                BorderBrush='{TemplateBinding BorderBrush}' BorderThickness='{TemplateBinding BorderThickness}' CornerRadius='{TemplateBinding CornerRadius}'
                Padding='{TemplateBinding Padding}' Foreground='{TemplateBinding Foreground}' FontSize='{TemplateBinding FontSize}' FontWeight='{TemplateBinding FontWeight}'
                HorizontalContentAlignment='{TemplateBinding HorizontalContentAlignment}' VerticalContentAlignment='{TemplateBinding VerticalContentAlignment}'/>
            </ControlTemplate>
            """);
        UseSystemFocusVisuals = false;
        // The ring has its room all the time: nothing moves as it comes.
        BorderThickness = new(2);
        (MinWidth, MinHeight, Padding) = (0, 0, new(0));
        Foreground = HudColors.Paper;
        RegisterPropertyChangedCallback(ButtonBase.IsPointerOverProperty, (_, _) => Paint());
        Paint();
    }

    /// <summary>The pointer came or went.</summary>
    internal event Action? Painted;

    internal void Colors(Brush rest, Brush hover, Brush ring)
    {
        (_rest, _hover, _ring) = (rest, hover, ring);
        Paint();
    }

    /// <summary>
    /// Whether Tab stops here. The one that has the focus stays reachable until it is left: a control that can take no focus
    /// any more would send it elsewhere.
    /// </summary>
    internal bool TabStop
    {
        get => _tabStop;
        set
        {
            _tabStop = value;
            if (value || FocusState == FocusState.Unfocused) IsTabStop = value;
        }
    }

    private void Paint()
    {
        var ground = IsPointerOver ? _hover : _rest;
        if (!ReferenceEquals(Background, ground)) Background = ground;
        var ring = FocusState == FocusState.Keyboard ? _ring : LiveUi.Clear;
        if (!ReferenceEquals(BorderBrush, ring)) BorderBrush = ring;
        Painted?.Invoke();
    }

    protected override void OnGotFocus(RoutedEventArgs args)
    {
        base.OnGotFocus(args);
        Paint();
    }

    protected override void OnLostFocus(RoutedEventArgs args)
    {
        base.OnLostFocus(args);
        IsTabStop = _tabStop;
        Paint();
    }

    /// <summary>A small action in a line of text: "Try again", "Clear search".</summary>
    internal static HudButton Small(string text, Action press)
    {
        var button = new HudButton { Content = text, FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Padding = new(10, 6, 10, 6), CornerRadius = new(12) };
        button.Colors(HudColors.Hover, HudColors.Hover, HudColors.Paper);
        button.Click += (_, _) => press();
        return button;
    }
}

/// <summary>
/// Parts beside each other on one line. One of them gives way when there is little room, and the last can stand at the line's
/// end. What is hidden, and a text that is empty, takes no room and leaves no gap.
/// </summary>
internal sealed class HudLine(FrameworkElement gives, double gap, FrameworkElement? end = null) : Panel
{
    /// <summary>The parts stand at the top of the line instead of in its middle.</summary>
    internal bool AtTop { get; init; }
    /// <summary>The part that gives way takes all the room there is once it has too little: what follows it then stands at the line's end.</summary>
    internal bool Fills { get; init; }

    private double _given;

    private static bool Takes(UIElement part) => part.Visibility == Visibility.Visible && part.DesiredSize.Width > 0;

    protected override Size MeasureOverride(Size availableSize)
    {
        double used = 0, tall = 0;
        foreach (var part in Children)
        {
            if (ReferenceEquals(part, gives)) continue;
            part.Measure(new(double.PositiveInfinity, availableSize.Height));
            if (!Takes(part)) continue;
            used += part.DesiredSize.Width + gap;
            tall = Math.Max(tall, part.DesiredSize.Height);
        }
        var room = Math.Max(0, availableSize.Width - used);
        if (Fills) gives.Measure(new(double.PositiveInfinity, availableSize.Height));
        var fills = Fills && double.IsFinite(room) && gives.DesiredSize.Width > room;
        gives.Measure(new(room, availableSize.Height));
        _given = fills ? room : gives.DesiredSize.Width;
        return new(Math.Min(availableSize.Width, used + _given), Math.Max(tall, gives.DesiredSize.Height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double at = 0;
        foreach (var part in Children)
        {
            var size = part.DesiredSize;
            if (ReferenceEquals(part, gives)) size.Width = _given;
            var top = AtTop ? 0 : Math.Max(0, (finalSize.Height - size.Height) / 2);
            if (ReferenceEquals(part, end)) part.Arrange(new(Math.Max(at, finalSize.Width - size.Width), top, size.Width, size.Height));
            else
            {
                part.Arrange(new(at, top, size.Width, size.Height));
                if (Takes(part)) at += size.Width + gap;
            }
        }
        return finalSize;
    }
}

/// <summary>The rounded box a panel of the player is searched with: a magnifier and the text.</summary>
internal static class HudSearchField
{
    internal static (Border Field, TextBox Box) Create(double textSize)
    {
        var box = new TextBox
        {
            BorderThickness = new(0), Background = LiveUi.Clear, Padding = new(0), MinHeight = 0, FontSize = textSize, VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center, IsSpellCheckEnabled = false, Foreground = HudColors.Paper, PlaceholderForeground = HudColors.Ash,
        };
        // The box is the field's own: it draws no ground or line in any state.
        foreach (var state in new[] { "", "PointerOver", "Focused", "Disabled" })
        {
            box.Resources["TextControlBackground" + state] = LiveUi.Clear;
            box.Resources["TextControlBorderBrush" + state] = LiveUi.Clear;
            box.Resources["TextControlForeground" + state] = HudColors.Paper;
            box.Resources["TextControlPlaceholderForeground" + state] = HudColors.Ash;
        }
        box.Resources["TextControlBorderThemeThicknessFocused"] = new Thickness(0);
        var content = LiveUi.Columns(8, LiveUi.Auto, LiveUi.Star);
        var icon = LiveIcon.Create("search", 16, HudColors.Ash);
        icon.VerticalAlignment = VerticalAlignment.Center;
        content.Children.Add(icon);
        content.Children.Add(box.At(column: 1));
        var field = new Border
        {
            Height = 40, CornerRadius = new(20), BorderThickness = new(1), BorderBrush = HudColors.Hairline, Background = HudColors.Hover, Padding = new(14, 0, 14, 0), Child = content,
        };
        box.GotFocus += (_, _) => field.BorderBrush = HudColors.Paper;
        box.LostFocus += (_, _) => field.BorderBrush = HudColors.Hairline;
        field.Tapped += (_, args) => { if (!ReferenceEquals(args.OriginalSource, box)) box.Focus(FocusState.Pointer); };
        return (field, box);
    }

    internal static void Say(TextBox box, string placeholder, string name)
    {
        box.PlaceholderText = placeholder;
        box.Named(name);
    }
}
