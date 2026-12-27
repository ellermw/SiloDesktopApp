using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using Windows.Foundation;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>The pieces the channels of a source are drawn from, over those of the Channels page (<see cref="AdminTvChannelsUi"/>).</summary>
internal static class AdminTvSourceChannelsUi
{
    /// <summary>Lucide 0.576.0 <c>circle-off</c>; every other icon is one the Channels page has.</summary>
    private const string CircleOff = "M2 2l20 20 M8.35 2.69A10 10 0 0 1 21.3 15.65 M19.08 19.08A10 10 0 1 1 4.92 4.92";

    internal static Viewbox Icon(string name, double size, Brush? ink = null)
    {
        if (name != "circle-off") return Kit.Icon(name, size, ink);
        var path = WebUiIcon.CreatePath(CircleOff);
        path.Stroke = ink ?? Kit.Ink;
        var canvas = new Canvas { Width = 24, Height = 24 };
        canvas.Children.Add(path);
        return new Viewbox { Width = size, Height = size, Child = canvas, IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Center };
    }

    /// <summary>A text somebody typed, in its own direction, on one line.</summary>
    internal static TextBlock Name(double size = 14, bool muted = false, bool medium = false)
    {
        var name = Kit.Text("", size, muted, wrap: false, medium);
        name.TextReadingOrder = TextReadingOrder.DetectFromContent;
        return name;
    }

    /// <summary>A key of a guide: always read from left to right.</summary>
    internal static TextBlock Key(double size = 12, bool muted = true)
    {
        var key = Kit.Text("", size, muted, wrap: false);
        key.FlowDirection = FlowDirection.LeftToRight;
        return key;
    }

    /// <summary>
    /// Shows a part or takes it away. A panel that lays out only what is shown has never measured a part that was not: it has to be asked to, or the
    /// part comes without a size.
    /// </summary>
    internal static void Show(FrameworkElement element, bool shown)
    {
        if (element.Visibility == Visibility.Visible == shown) return;
        Kit.Show(element, shown);
        (element.Parent as UIElement)?.InvalidateMeasure();
    }

    /// <summary>What went wrong, said at once.</summary>
    internal static TextBlock Problem(string id)
    {
        var problem = Kit.Named(Kit.Text(""), id);
        problem.Foreground = Ui.Solid(Ui.Destructive);
        problem.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(problem, AutomationLiveSetting.Assertive);
        return problem;
    }

    /// <summary>Shows a text, or nothing when there is none.</summary>
    internal static void Say(TextBlock block, string? text)
    {
        Show(block, !string.IsNullOrEmpty(text));
        AdminSettingsUi.UpdateLiveText(block, text ?? "");
    }

    /// <summary>A control under its label.</summary>
    internal static StackPanel Field(string label, params FrameworkElement[] parts)
    {
        var name = Kit.Decorative(Kit.Text(label, medium: true));
        name.LineHeight = 14;
        var field = new StackPanel { Spacing = 6, Children = { name } };
        foreach (var part in parts) field.Children.Add(part);
        return field;
    }

    /// <summary>A search box with its glass before the text.</summary>
    internal static Grid Search(AdminTvSourceChannelInput search)
    {
        var input = search.Box;
        input.Padding = new(36, 6, 12, 6);
        var glass = Kit.Icon("search", 16, Kit.Muted);
        glass.HorizontalAlignment = HorizontalAlignment.Left;
        glass.Margin = new(12, 0, 0, 0);
        return new Grid { Children = { input, glass } };
    }

    /// <summary>One of a few ways, with a sentence under its label.</summary>
    internal static (RadioButton Button, TextBlock Help) Choice(string label, string help, string group, string id, Action pick)
    {
        var name = Kit.Text(label, medium: true);
        var under = Kit.Text(help, 12, muted: true);
        var choice = new RadioButton
        {
            Content = new StackPanel { Children = { name, under } }, GroupName = group, MinWidth = 0, MinHeight = 0, Padding = new(8, 6, 0, 0),
            VerticalContentAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        AutomationProperties.SetHelpText(choice, help);
        choice.Click += (_, _) => pick();
        return (Kit.Named(choice, id, label), under);
    }

    /// <summary>The switch, as wide as its track and as high as a line: the template keeps room for words that it does not have, and 9 above and below.</summary>
    internal static ToggleSwitch Switch() =>
        new() { OnContent = "", OffContent = "", MinWidth = 0, Width = 32, Margin = new(0, -9, 0, -9), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left };

    /// <summary>Puts a switch where it belongs without a slide: another channel is drawn into its row, or a turn only asked for something.</summary>
    internal static void SetOn(ToggleSwitch toggle, bool on)
    {
        if (toggle.IsOn == on) return;
        toggle.IsOn = on;
        VisualStateManager.GoToState(toggle, on ? "Off" : "On", false);
        VisualStateManager.GoToState(toggle, on ? "On" : "Off", false);
    }

    private static readonly Lazy<ControlTemplate> OfferTemplate = new(() => (ControlTemplate)XamlReader.Load(
        """
        <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="Button">
            <Grid x:Name="Root">
                <VisualStateManager.VisualStateGroups>
                    <VisualStateGroup x:Name="CommonStates">
                        <VisualState x:Name="Normal" />
                        <VisualState x:Name="PointerOver"><VisualState.Setters><Setter Target="Fill.Opacity" Value="0.12" /></VisualState.Setters></VisualState>
                        <VisualState x:Name="Pressed"><VisualState.Setters><Setter Target="Fill.Opacity" Value="0.12" /></VisualState.Setters></VisualState>
                        <VisualState x:Name="Disabled"><VisualState.Setters><Setter Target="Root.Opacity" Value="0.6" /></VisualState.Setters></VisualState>
                    </VisualStateGroup>
                </VisualStateManager.VisualStateGroups>
                <Border x:Name="Fill" Opacity="0.06" Background="{ThemeResource PrimaryTextBrush}" CornerRadius="{TemplateBinding CornerRadius}" />
                <ContentPresenter Content="{TemplateBinding Content}" Margin="{TemplateBinding Padding}" HorizontalAlignment="Stretch" VerticalAlignment="Center" />
            </Grid>
        </ControlTemplate>
        """));

    /// <summary>A row that is one press: told apart from the next by its fill, not by an outline.</summary>
    internal static Button Offer(FrameworkElement content) => new()
    {
        Template = OfferTemplate.Value, Content = content, MinWidth = 0, MinHeight = 48, Padding = new(12, 8, 12, 8), CornerRadius = new(Kit.RadiusXl),
        HorizontalAlignment = HorizontalAlignment.Stretch, UseSystemFocusVisuals = true,
    };

    /// <summary>Two buttons of a pager: the one pressed goes off when there is no further page, and the keyboard goes to the other then.</summary>
    /// <param name="settled">The page shown is the one asked for. Until then both stay as they were, and a press does nothing.</param>
    internal static void HoldPager(Button previous, Button next, bool canGoBack, bool canGoNext, bool settled)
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

/// <summary>
/// A text box that shows a text of a model and tells it what is typed. The model's text is written into it only when that is another than the box said
/// last: the event of a keystroke comes after it, and a draw between the two must not take it back.
/// </summary>
internal sealed class AdminTvSourceChannelInput
{
    private string _said = "";

    internal TextBox Box { get; }

    internal AdminTvSourceChannelInput(string name, string id, int maxLength, Action<string> typed, string placeholder = "")
    {
        Box = LogsNativeUi.Input(placeholder, id, double.NaN);
        Box.MaxLength = maxLength;
        Box.BorderBrush = Ui.Brush("InputBorderBrush");
        AutomationProperties.SetName(Box, name);
        Box.TextChanged += (_, _) =>
        {
            if (Box.Text == _said) return;
            _said = Box.Text;
            typed(_said);
        };
    }

    internal void Show(string text)
    {
        if (text == _said) return;
        _said = text;
        Box.Text = text;
    }
}

/// <summary>
/// A line of controls that wraps, of which one takes the room the others leave (<c>flex flex-wrap</c> with one <c>flex-1</c>). What is in it keeps
/// its height in the middle of its line.
/// </summary>
internal sealed class AdminTvSourceChannelsFlow : Panel
{
    private readonly List<(UIElement Child, Rect Place)> _places = [];

    internal double Gap { get; init; } = 8;
    internal double RowGap { get; init; } = 8;
    /// <summary>The child that grows, and the least it is given before the line wraps.</summary>
    internal required FrameworkElement Grows { get; init; }
    internal required double Basis { get; init; }

    protected override Size MeasureOverride(Size available)
    {
        _places.Clear();
        var width = double.IsFinite(available.Width) ? available.Width : 1200;
        var line = new List<(UIElement Child, double Width)>();
        double used = 0, top = 0;
        foreach (var child in Children)
        {
            if (child.Visibility == Visibility.Collapsed) continue;
            double own;
            if (child == Grows) own = Math.Min(width, Basis);
            else
            {
                child.Measure(new(width, double.PositiveInfinity));
                own = child.DesiredSize.Width;
            }
            if (line.Count > 0 && used + Gap + own > width + LayoutTolerance.Fit) End();
            used += own + (line.Count > 0 ? Gap : 0);
            line.Add((child, own));
        }
        End();
        return new(width, Math.Max(0, top - RowGap));

        void End()
        {
            if (line.Count == 0) return;
            var height = 0d;
            for (var at = 0; at < line.Count; at++)
            {
                if (line[at].Child == Grows)
                {
                    line[at] = (Grows, line[at].Width + Math.Max(0, width - used));
                    Grows.Measure(new(line[at].Width, double.PositiveInfinity));
                }
                height = Math.Max(height, line[at].Child.DesiredSize.Height);
            }
            var left = 0d;
            foreach (var (child, own) in line)
            {
                var high = child.DesiredSize.Height;
                _places.Add((child, new(left, top + Math.Round((height - high) / 2), own, high)));
                left += own + Gap;
            }
            top += height + RowGap;
            used = 0;
            line.Clear();
        }
    }

    protected override Size ArrangeOverride(Size final)
    {
        foreach (var (child, place) in _places) child.Arrange(place);
        return final;
    }
}
