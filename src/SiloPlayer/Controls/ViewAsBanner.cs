using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using SiloPlayer.Core.Localization;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using Windows.Foundation;
using Windows.UI;

namespace SiloPlayer.Controls;

/// <summary>
/// The strip above every page while an administrator views as an account (official <c>ImpersonationBanner</c>): a pulsing
/// amber dot, "Viewing as", the account, who authorized it, and "End session". The window owns when it shows.
/// </summary>
public sealed class ViewAsBanner : UserControl
{
    // oklch(0.82 0.14 78)
    private static readonly Color Accent = Color.FromArgb(255, 246, 184, 77);

    private readonly Border _surface = new() { BorderThickness = new(0, 0, 0, 1) };
    private readonly Grid _row = new();
    private readonly NamesRow _names;
    private readonly Ellipse _pulse = new() { Width = 8, Height = 8, Opacity = 0 };
    private readonly TextBlock _label = new() { FontSize = 10, FontWeight = FontWeights.SemiBold, CharacterSpacing = 220, Text = "Viewing as", VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.NoWrap };
    private readonly Border _chip = new() { Width = 24, Height = 24, CornerRadius = new(6), BorderThickness = new(1), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _initial = new() { FontSize = 11, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _user = Line(14, "PrimaryTextBrush");
    private readonly TextBlock _authorized = Line(12, "SecondaryTextBrush");
    private readonly Grid _authorizedRow = new() { ColumnSpacing = 8, VerticalAlignment = VerticalAlignment.Center };
    private readonly Border _ring = new() { Margin = new(-3), CornerRadius = new(9), BorderThickness = new(3), Opacity = 0, IsHitTestVisible = false };
    private readonly Button _end;
    private readonly Viewbox _cross;
    private Storyboard? _pulsing;
    private ThemeService? _theme;
    private string _userName = "", _adminName = "";
    private bool _ending;

    public ViewAsBanner()
    {
        Visibility = Visibility.Collapsed;
        IsTabStop = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        AutomationProperties.SetAutomationId(this, "ViewAsBanner");
        AutomationProperties.SetLiveSetting(this, AutomationLiveSetting.Polite);

        var dot = new Grid { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center };
        // box-shadow 0 0 10px 1px, drawn as a soft disc around the dot.
        dot.Children.Add(new Ellipse
        {
            Width = 28, Height = 28, Margin = new(-10), IsHitTestVisible = false,
            Fill = new RadialGradientBrush { GradientStops = { new() { Color = Tint(.45), Offset = .25 }, new() { Color = Tint(0), Offset = 1 } } },
        });
        _pulse.Fill = Solid(Accent); _pulse.RenderTransformOrigin = new(.5, .5); _pulse.RenderTransform = new ScaleTransform();
        dot.Children.Add(_pulse);
        dot.Children.Add(new Ellipse { Width = 8, Height = 8, Fill = Solid(Accent) });
        Localized.SetText(_label, "web.shell.impersonation.viewingAs"); Localized.SetUppercase(_label, true);
        var status = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center, Children = { dot, _label } };

        _chip.Child = _initial;
        _user.FontWeight = FontWeights.SemiBold; _user.CharacterSpacing = -25; _user.TextReadingOrder = TextReadingOrder.DetectFromContent;
        AutomationProperties.SetAutomationId(_user, "ViewAsBannerUser");
        var user = new Grid { ColumnSpacing = 8, VerticalAlignment = VerticalAlignment.Center };
        user.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); user.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        user.Children.Add(_chip); Grid.SetColumn(_user, 1); user.Children.Add(_user);

        var separator = Line(12, "SecondaryTextBrush"); separator.Text = "·"; separator.Opacity = .6;
        _authorizedRow.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); _authorizedRow.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        _authorizedRow.Children.Add(separator); Grid.SetColumn(_authorized, 1); _authorizedRow.Children.Add(_authorized);
        AutomationProperties.SetAutomationId(_authorized, "ViewAsBannerAuthorized");
        _names = new(user, _authorizedRow) { VerticalAlignment = VerticalAlignment.Center };

        _cross = AdminMonitorUi.Icon("x", 14, Theme("PrimaryTextBrush"));
        _cross.CenterPoint = new(7, 7, 0);
        var endText = new TextBlock { FontSize = 12, FontWeight = FontWeights.SemiBold, Text = "End session", TextWrapping = TextWrapping.NoWrap, VerticalAlignment = VerticalAlignment.Center };
        Localized.SetText(endText, "web.shell.impersonation.endSession");
        _end = new Button
        {
            Height = 32, MinHeight = 32, MinWidth = 0, Padding = new(12, 0, 12, 0), CornerRadius = new(6), BorderThickness = new(1), VerticalAlignment = VerticalAlignment.Center,
            Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { _cross, endText } },
        };
        AutomationProperties.SetAutomationId(_end, "ViewAsBannerEnd");
        AutomationProperties.SetName(_end, "End impersonation session");
        Localized.SetName(_end, "web.shell.impersonation.endSessionLabel");
        _end.Click += (_, _) => { if (!_ending) EndRequested?.Invoke(); };
        _end.PointerEntered += (_, _) => Hover(true);
        _end.PointerExited += (_, _) => Hover(false);
        _end.PointerCanceled += (_, _) => Hover(false);
        _end.PointerCaptureLost += (_, _) => Hover(false);
        var end = new Grid { VerticalAlignment = VerticalAlignment.Center, Children = { _ring, _end } };

        _row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        _row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        _row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        _row.Children.Add(status);
        Grid.SetColumn(_names, 1); _row.Children.Add(_names);
        Grid.SetColumn(end, 2); _row.Children.Add(end);

        // A warm wash on the start edge, and a bright hairline along the top that fades towards both ends.
        var wash = new Rectangle { IsHitTestVisible = false, Fill = Gradient((.10, 0), (0, .38)) };
        var line = new Rectangle { Height = 1, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false, Fill = Gradient((0, 0), (.32, .18), (.32, .82), (0, 1)) };
        _surface.Child = new Grid { Children = { wash, line, _row } };
        Content = _surface;

        ApplyWidth(1024);
        AppLocalization.Register(this, () => { AppLocalization.ApplyDirection(this); Render(); });
        SizeChanged += (_, _) => ApplyWidth(XamlRoot?.Size.Width ?? ActualWidth);
        Loaded += (_, _) =>
        {
            // A host without the app's services keeps the colors of the resources it has.
            try { _theme ??= App.Services.GetService<ThemeService>(); } catch (InvalidOperationException) { }
            if (_theme != null) { _theme.PaletteChanged -= ApplyColors; _theme.PaletteChanged += ApplyColors; }
            ApplyColors();
            Pulse(Visibility == Visibility.Visible);
        };
        Unloaded += (_, _) =>
        {
            if (IsLoaded) return;
            if (_theme != null) _theme.PaletteChanged -= ApplyColors;
            Pulse(false);
        };
    }

    /// <summary>The administrator asked to end the session.</summary>
    public event Action? EndRequested;

    /// <summary>The end is on its way to the server: the button waits for the answer.</summary>
    internal bool IsEnding
    {
        get => _ending;
        set { _ending = value; _end.IsEnabled = !value; _end.Opacity = value ? .5 : 1; if (value) Hover(false); }
    }

    /// <summary>Shows the strip for an account, or hides it when <paramref name="userName"/> is null.</summary>
    internal void Show(string? userName, string? adminName)
    {
        if (userName == null)
        {
            Visibility = Visibility.Collapsed;
            Pulse(false);
            IsEnding = false;
            return;
        }
        var appearing = Visibility != Visibility.Visible;
        if (!appearing && _userName == userName && _adminName == (adminName ?? "")) return;
        _userName = userName; _adminName = adminName ?? "";
        ApplyColors();
        Render();
        Visibility = Visibility.Visible;
        if (appearing) Pulse(true);
        FrameworkElementAutomationPeer.FromElement(this)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void Render()
    {
        _user.Text = _userName;
        _initial.Text = AvatarInitials.One(_userName);
        var arguments = new Dictionary<string, object?> { ["name"] = _adminName };
        if (!AppStrings.TryGetTagged("web.shell.impersonation.authorizedBy", arguments, out var message, out var spans) || message == null)
        {
            const string lead = "authorized by ";
            message = lead + _adminName;
            spans = [new("strong", lead.Length, _adminName.Length)];
        }
        _authorized.Inlines.Clear();
        var name = spans.FirstOrDefault(span => span.Name == "strong") ?? new("strong", message.Length, 0);
        if (name.Start > 0) _authorized.Inlines.Add(new Run { Text = message[..name.Start] });
        _authorized.Inlines.Add(new Run { Text = message.Substring(name.Start, name.Length), FontWeight = FontWeights.Medium, Foreground = Solid(Fade(ColorOf("PrimaryTextBrush"), .8)) });
        if (name.Start + name.Length < message.Length) _authorized.Inlines.Add(new Run { Text = message[(name.Start + name.Length)..] });
        AutomationProperties.SetName(this, AppStrings.Get("web.shell.impersonation.viewingAs", fallback: "Viewing as") + " " + _userName + " · " + message);
        _names.InvalidateMeasure();
    }

    // Tailwind's sm and lg breakpoints read the window, not the strip beside the sidebar.
    private void ApplyWidth(double window)
    {
        var side = window >= 1024 ? 32 : window >= 640 ? 24 : 16;
        var gap = window >= 640 ? 16 : 12;
        var padding = new Thickness(side, 8, side, 8);
        if (_row.Padding != padding) _row.Padding = padding;
        if (_row.ColumnSpacing != gap) _row.ColumnSpacing = gap;
        _names.Gap = gap;
        var authorized = window >= 640 ? Visibility.Visible : Visibility.Collapsed;
        if (_authorizedRow.Visibility != authorized) _authorizedRow.Visibility = authorized;
    }

    private void ApplyColors()
    {
        var foreground = ColorOf("PrimaryTextBrush");
        var border = ColorOf("BorderBrush");
        _surface.Background = Theme("AppBackgroundBrush");
        _surface.BorderBrush = Solid(Mix(Accent, .16, border));
        var warm = Solid(Mix(Accent, .85, foreground));
        _label.Foreground = warm; _initial.Foreground = warm;
        _chip.Background = Solid(Tint(.12)); _chip.BorderBrush = Solid(Tint(.32));
        _ring.BorderBrush = Solid(Tint(.08));
        _end.FocusVisualPrimaryBrush = Solid(Accent);
        void State(string suffix, Brush background, Brush edge)
        {
            _end.Resources["ButtonBackground" + suffix] = background;
            _end.Resources["ButtonBorderBrush" + suffix] = edge;
            _end.Resources["ButtonForeground" + suffix] = Theme("PrimaryTextBrush");
        }
        var rest = Solid(Fade(foreground, .05)); var restEdge = Solid(Mix(Accent, .24, border));
        var hover = Solid(Tint(.14)); var hoverEdge = Solid(Mix(Accent, .55, border));
        State("PointerOver", hover, hoverEdge); State("Pressed", hover, hoverEdge); State("Disabled", rest, restEdge);
        _end.Background = rest; _end.BorderBrush = restEdge; _end.Foreground = Theme("PrimaryTextBrush");
    }

    private void Hover(bool over)
    {
        over &= !_ending;
        _ring.Opacity = over ? 1 : 0;
        _cross.RotationTransition = SystemMotion.AnimationsEnabled ? _cross.RotationTransition ?? new ScalarTransition { Duration = TimeSpan.FromMilliseconds(200) } : null;
        _cross.Rotation = over && SystemMotion.AnimationsEnabled ? 90 : 0;
    }

    // Tailwind's animate-ping: scale to 2 and fade out over three quarters of a second, then rest.
    private void Pulse(bool run)
    {
        if (!run || !IsLoaded || !SystemMotion.AnimationsEnabled)
        {
            _pulsing?.Stop(); _pulsing = null;
            return;
        }
        if (_pulsing != null) return;
        DoubleAnimationUsingKeyFrames Track(DependencyObject target, string property, double from, double to)
        {
            var track = new DoubleAnimationUsingKeyFrames
            {
                Duration = TimeSpan.FromSeconds(1), RepeatBehavior = RepeatBehavior.Forever,
                KeyFrames =
                {
                    new DiscreteDoubleKeyFrame { KeyTime = TimeSpan.Zero, Value = from },
                    // A key spline belongs to one key frame: sharing it across the tracks is refused.
                    new SplineDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(750), Value = to, KeySpline = new() { ControlPoint1 = new(0, 0), ControlPoint2 = new(.2, 1) } },
                },
            };
            Storyboard.SetTarget(track, target); Storyboard.SetTargetProperty(track, property);
            return track;
        }
        _pulsing = new Storyboard
        {
            Children = { Track(_pulse.RenderTransform, "ScaleX", 1, 2), Track(_pulse.RenderTransform, "ScaleY", 1, 2), Track(_pulse, "Opacity", .55, 0) },
        };
        _pulsing.Begin();
    }

    private static TextBlock Line(double size, string brush) => new()
    {
        FontSize = size, Foreground = Theme(brush), TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
    };
    private static Brush Theme(string key) => (Brush)Application.Current.Resources[key];
    private static Color ColorOf(string key) => Application.Current.Resources[key] is SolidColorBrush brush ? brush.Color : Microsoft.UI.Colors.Gray;
    private static SolidColorBrush Solid(Color color) => new(color);
    private static Color Fade(Color color, double alpha) => Color.FromArgb((byte)Math.Round(color.A * alpha), color.R, color.G, color.B);
    private static Color Tint(double alpha) => Fade(Accent, alpha);
    private static Color Mix(Color first, double share, Color second)
    {
        byte Channel(byte a, byte b) => (byte)Math.Round(a * share + b * (1 - share));
        return Color.FromArgb(Channel(first.A, second.A), Channel(first.R, second.R), Channel(first.G, second.G), Channel(first.B, second.B));
    }
    private static LinearGradientBrush Gradient(params (double Alpha, double Offset)[] stops)
    {
        var brush = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(1, 0) };
        foreach (var (alpha, offset) in stops) brush.GradientStops.Add(new() { Color = Tint(alpha), Offset = offset });
        return brush;
    }

    /// <summary>The account and who authorized it on one line. Out of room, both give way in proportion to their length and are cut with "…".</summary>
    private sealed class NamesRow : Panel
    {
        private readonly UIElement _user, _authorized;
        private double _userWidth;
        private double _gap;

        internal NamesRow(UIElement user, UIElement authorized)
        {
            _user = user; _authorized = authorized;
            Children.Add(user); Children.Add(authorized);
        }

        internal double Gap { get => _gap; set { if (_gap == value) return; _gap = value; InvalidateMeasure(); } }

        protected override Size MeasureOverride(Size available)
        {
            var open = new Size(double.PositiveInfinity, double.PositiveInfinity);
            _user.Measure(open); _authorized.Measure(open);
            var user = _user.DesiredSize.Width; var authorized = _authorized.DesiredSize.Width;
            var gap = authorized > 0 ? Gap : 0;
            var height = Math.Max(_user.DesiredSize.Height, _authorized.DesiredSize.Height);
            _userWidth = user;
            if (!double.IsFinite(available.Width) || user + gap + authorized <= available.Width) return new(user + gap + authorized, height);
            var room = Math.Max(0, available.Width - gap);
            _userWidth = authorized > 0 ? Math.Min(user, Math.Max(Math.Min(user, 64), room * user / (user + authorized))) : room;
            _user.Measure(new(_userWidth, double.PositiveInfinity));
            if (authorized > 0) _authorized.Measure(new(Math.Max(0, room - _userWidth), double.PositiveInfinity));
            return new(available.Width, height);
        }

        protected override Size ArrangeOverride(Size final)
        {
            _user.Arrange(new(0, 0, _userWidth, final.Height));
            var gap = _authorized.DesiredSize.Width > 0 ? Gap : 0;
            _authorized.Arrange(new(_userWidth + gap, 0, Math.Max(0, final.Width - _userWidth - gap), final.Height));
            return final;
        }
    }
}
