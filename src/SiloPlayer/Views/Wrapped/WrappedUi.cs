using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using SiloPlayer.Controls;
using SiloPlayer.Core.Localization;
using SiloPlayer.Helpers;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.Text;

using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace SiloPlayer.Views.WrappedStory;

/// <summary>The story's colours, text and controls (official <c>wrappedBrand.css</c>): the mark's three colours, over the app's own theme.</summary>
internal static class WrappedUi
{
    internal static readonly Color Blue = Rgb(0x0034FB), Red = Rgb(0xF50B4F), Orange = Rgb(0xFA7604), Night = Rgb(0x05070D), Navy = Rgb(0x101820), BlueText = Rgb(0x7BA4FF);
    /// <summary>The width of a 0 in the interface font, for the web's <c>ch</c> lengths.</summary>
    internal const double Ch = .62;

    private const string XIcon = "M18 6 6 18 M6 6l12 12";
    private const string LeftIcon = "m12 19-7-7 7-7 M19 12H5";
    private const string RightIcon = "M5 12h14 m-7-7 7 7-7 7";
    private const string ReplayIcon = "M3 12a9 9 0 1 0 9-9 9.75 9.75 0 0 0-6.74 2.74L3 8 M3 3v5h5";
    private const string DownloadIcon = "M12 15V3 M21 15v4a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-4 M7 10l5 5 5-5";
    private const string PlayIcon = "M5 5a2 2 0 0 1 3.008-1.728l11.997 6.998a2 2 0 0 1 .003 3.458l-12 7A2 2 0 0 1 5 19z";
    private const string OutIcon = "M7 7h10v10 M7 17 17 7";
    internal const string ClapperIcon = "m12.296 3.464 3.02 3.956 M20.2 6 3 11l-.9-2.4c-.3-1.1.3-2.2 1.3-2.5l13.5-4c1.1-.3 2.2.3 2.5 1.3z M3 11h18v8a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2z M6.18 5.276l3.1 3.899";

    internal static Color Rgb(uint value, byte alpha = 255) => Color.FromArgb(alpha, (byte)(value >> 16), (byte)(value >> 8), (byte)value);
    internal static Color Fade(Color color, double alpha) => Color.FromArgb((byte)Math.Round(255 * Math.Clamp(alpha, 0, 1)), color.R, color.G, color.B);
    internal static SolidColorBrush Solid(Color color) => new(color);
    internal static Brush Theme(string key) => (Brush)Application.Current.Resources[key];
    internal static Brush Ink => Theme("PrimaryTextBrush");
    internal static Brush Soft => Theme("SecondaryForegroundBrush");
    internal static Brush Quiet => Theme("SecondaryTextBrush");
    internal static Color ForegroundColor => (Ink as SolidColorBrush)?.Color ?? Rgb(0xE8E8EC);
    /// <summary>The hairline: the text colour at 16%.</summary>
    internal static Color Hairline => Fade(ForegroundColor, .16);

    internal static Color Mix(Color first, double share, Color second) => Color.FromArgb(255,
        (byte)Math.Round(first.R * share + second.R * (1 - share)), (byte)Math.Round(first.G * share + second.G * (1 - share)), (byte)Math.Round(first.B * share + second.B * (1 - share)));

    internal static LinearGradientBrush Gradient(Point from, Point to, params (double At, Color Color)[] stops)
    {
        var brush = new LinearGradientBrush { StartPoint = from, EndPoint = to };
        foreach (var (at, color) in stops) brush.GradientStops.Add(new() { Offset = at, Color = color });
        return brush;
    }

    /// <summary>A CSS <c>linear-gradient(angle)</c> over a box of this size.</summary>
    internal static LinearGradientBrush CssGradient(double degrees, double width, double height, params (double At, Color Color)[] stops)
    {
        var (sin, cos) = Math.SinCos(degrees * Math.PI / 180);
        var half = (Math.Abs(width * sin) + Math.Abs(height * cos)) / 2;
        var brush = Gradient(new(width / 2 - sin * half, height / 2 + cos * half), new(width / 2 + sin * half, height / 2 - cos * half), stops);
        brush.MappingMode = BrushMappingMode.Absolute;
        return brush;
    }

    /// <summary>A CSS <c>radial-gradient(ellipse at x y, color, transparent 60%)</c>, which reaches the farthest corner.</summary>
    internal static RadialGradientBrush Glow(double x, double y, Color color) => new()
    {
        Center = new(x, y), GradientOrigin = new(x, y), RadiusX = Math.Max(x, 1 - x) * Math.Sqrt(2), RadiusY = Math.Max(y, 1 - y) * Math.Sqrt(2),
        GradientStops = { new() { Offset = 0, Color = color }, new() { Offset = .6, Color = Fade(color, 0) } },
    };

    internal static Brush Stripe() => Gradient(new(0, 0), new(1, 0), (0, Fade(Blue, 0)), (.25, Blue), (.55, Red), (.8, Orange), (1, Fade(Orange, 0)));

    /// <param name="spacing">In em; a right-to-left interface writes its letters at their own distance.</param>
    internal static TextBlock Text(string text, double size, int weight, Brush? brush = null, double line = 1.35, double spacing = 0, int lines = 0)
    {
        var block = new TextBlock
        {
            Text = text, FontSize = size, FontWeight = Weight(weight), Foreground = brush ?? Ink, TextWrapping = TextWrapping.Wrap,
            LineHeight = size * line, LineStackingStrategy = LineStackingStrategy.BlockLineHeight, FontFamily = (FontFamily)Application.Current.Resources["ThemeDisplayFontFamily"],
            CharacterSpacing = AppStrings.IsRightToLeft ? 0 : (int)Math.Round(spacing * 1000), TextReadingOrder = TextReadingOrder.DetectFromContent,
        };
        if (lines > 0) { block.MaxLines = lines; block.TextTrimming = TextTrimming.CharacterEllipsis; }
        return block;
    }

    internal static FontWeight Weight(int weight) => new() { Weight = (ushort)weight };

    /// <summary>A title, and its year behind it, smaller and quieter.</summary>
    internal static TextBlock Name(string title, int? year, double size, double yearSize, double line, double spacing, int lines = 0)
    {
        var block = Text(title, size, 800, line: line, spacing: spacing, lines: lines);
        if (year is not > 0) return block;
        block.Text = "";
        block.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = title });
        block.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run
        {
            Text = "  " + Core.Services.Wrapped.WrappedFormat.Number(year.Value), FontSize = yearSize, FontWeight = Weight(600), Foreground = Quiet,
            CharacterSpacing = AppStrings.IsRightToLeft ? 0 : -20,
        });
        return block;
    }

    internal static FrameworkElement Icon(string name, double size, Brush brush, bool filled = false, double stroke = 2)
    {
        var path = WebUiIcon.CreatePath(name switch
        {
            "x" => XIcon, "left" => LeftIcon, "right" => RightIcon, "replay" => ReplayIcon, "download" => DownloadIcon, "play" => PlayIcon, "out" => OutIcon, _ => ClapperIcon,
        });
        path.Stroke = brush;
        path.StrokeThickness = stroke;
        if (filled) path.Fill = brush;
        // Only what points along the reading turns with it.
        var direction = name is "left" or "right" or "replay" or "out" && AppStrings.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        return new Viewbox { Width = size, Height = size, IsHitTestVisible = false, FlowDirection = direction, Child = new Canvas { Width = 24, Height = 24, Children = { path } } };
    }

    /// <summary>A button in the story's own dress; <paramref name="primary"/> takes the theme's colour, as the web's does.</summary>
    internal static Button MakeButton(object content, bool primary, double radius, double size)
    {
        var button = new Button
        {
            Content = content, CornerRadius = new(radius), FontSize = size, FontWeight = Weight(primary ? 750 : 700), MinWidth = 0, MinHeight = 0,
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, BorderThickness = new(1),
            FontFamily = (FontFamily)Application.Current.Resources["ThemeFontFamily"], UseSystemFocusVisuals = true,
        };
        FocusRing(button);
        var (rest, over) = primary ? (Theme("AccentBrush"), Theme("WebUiPrimaryHoverBrush")) : (new SolidColorBrush(Microsoft.UI.Colors.Transparent), Theme("SurfaceHoverBrush"));
        Dress(button, "Button", rest, over, primary ? Theme("AccentForegroundBrush") : Ink, primary ? new SolidColorBrush(Microsoft.UI.Colors.Transparent) : Solid(Hairline));
        return button;
    }

    internal static void Dress(FrameworkElement control, string family, Brush rest, Brush over, Brush text, Brush edge)
    {
        foreach (var (state, fill) in new[] { ("", rest), ("PointerOver", over), ("Pressed", over), ("Disabled", rest) })
        {
            control.Resources[family + "Background" + state] = fill;
            control.Resources[family + "Foreground" + state] = text;
            control.Resources[family + "BorderBrush" + state] = edge;
        }
    }

    internal static void FocusRing(Control control)
    {
        control.FocusVisualPrimaryBrush = Theme("RingBrush");
        control.FocusVisualPrimaryThickness = new(3);
        control.FocusVisualSecondaryThickness = new(0);
        control.FocusVisualMargin = new(-6);
    }

    internal static T Hidden<T>(T element) where T : UIElement
    {
        AutomationProperties.SetAccessibilityView(element, AccessibilityView.Raw);
        element.IsHitTestVisible = false;
        return element;
    }

    internal static Rectangle Box(double width, double height, Brush fill) => new() { Width = width, Height = height, Fill = fill };

    internal static T Place<T>(T element, double left, double top) where T : UIElement
    {
        Canvas.SetLeft(element, left);
        Canvas.SetTop(element, top);
        return element;
    }
}

/// <summary>
/// The story's motion (official <c>wrapped.css</c>): a scene comes in once, and nothing moves with Windows' animation effects off.
/// Everything stands where it belongs before and after; a track only says where it comes from.
/// </summary>
internal static class WrappedMotion
{
    internal const double Slow = 400, Glacial = 700, Cinematic = 1200;

    internal sealed record Track(DependencyObject Target, string Path, double From, double To, Action<double> Set);

    internal static bool Enabled => SystemMotion.AnimationsEnabled;
    internal static KeySpline Out => new() { ControlPoint1 = new(0, 0), ControlPoint2 = new(.2, 1) };
    internal static KeySpline Even => new() { ControlPoint1 = new(.4, 0), ControlPoint2 = new(.2, 1) };

    internal static Track Opacity(UIElement target) => new(target, "Opacity", 0, 1, value => target.Opacity = value);

    /// <summary>Runs once, from the moment <paramref name="owner"/> is on screen.</summary>
    internal static void Run(FrameworkElement owner, double milliseconds, KeySpline spline, double delay, params Track[] tracks)
    {
        if (!Enabled) return;
        foreach (var track in tracks) track.Set(track.From);
        void Settle() { foreach (var track in tracks) track.Set(track.To); }
        void Begin(object sender, RoutedEventArgs args)
        {
            owner.Loaded -= Begin;
            try
            {
                var board = new Storyboard();
                foreach (var track in tracks)
                {
                    var frames = new DoubleAnimationUsingKeyFrames();
                    frames.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = TimeSpan.Zero, Value = track.From });
                    if (delay > 0) frames.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(delay), Value = track.From });
                    frames.KeyFrames.Add(new SplineDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(delay + milliseconds), Value = track.To, KeySpline = new() { ControlPoint1 = spline.ControlPoint1, ControlPoint2 = spline.ControlPoint2 } });
                    Storyboard.SetTarget(frames, track.Target);
                    Storyboard.SetTargetProperty(frames, track.Path);
                    board.Children.Add(frames);
                }
                board.Completed += (_, _) => { Settle(); board.Stop(); };
                board.Begin();
            }
            catch (System.Runtime.InteropServices.COMException) { Settle(); }
        }
        if (owner.IsLoaded) Begin(owner, null!);
        else owner.Loaded += Begin;
    }
}

/// <summary>
/// One text whose lines come out about the same length (CSS <c>text-wrap: balance</c>): it takes the narrowest width that needs no
/// further line, and no word is ever cut for it. The milder kind (<c>pretty</c>) only keeps the last line from being a stray word.
/// </summary>
internal sealed class BalancedText : Panel
{
    private readonly TextBlock _text;
    private readonly double _max;
    private readonly bool _pretty;
    private double _asked = -1;
    private Size _answer;

    internal BalancedText(TextBlock text, double max = double.PositiveInfinity, bool pretty = false)
    {
        (_text, _max, _pretty) = (text, max, pretty);
        Children.Add(text);
    }

    protected override Size MeasureOverride(Size available)
    {
        var width = Math.Min(available.Width, _max);
        if (_asked == width) { _text.Measure(_answer); return _answer; }
        var lines = _text.MaxLines;
        _text.MaxLines = 0;
        var tall = Try(width);
        var chosen = width;
        // A text that is cut short fills its lines instead.
        if (!double.IsInfinity(width) && tall > _text.LineHeight * 1.5 && (lines == 0 || tall <= lines * _text.LineHeight + 1))
        {
            var word = LongestWord();
            bool Fits(double at) => at >= word && Try(at) <= tall + .5;
            if (Fits(width)) chosen = _pretty ? Pretty(width, tall, Fits) : Narrowest(width, Fits);
        }
        _text.MaxLines = lines;
        Try(chosen);
        _answer = new(chosen < width ? chosen : _text.DesiredSize.Width, _text.DesiredSize.Height);
        _asked = width;
        return _answer;
    }

    // A text only ever reports the width it was offered, so a word that would be cut has to be measured by itself.
    private double LongestWord()
    {
        var probe = new TextBlock { FontFamily = _text.FontFamily, FontSize = _text.FontSize, FontWeight = _text.FontWeight, CharacterSpacing = _text.CharacterSpacing };
        var longest = 0d;
        foreach (var word in _text.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            probe.Text = word;
            probe.Measure(new(double.PositiveInfinity, double.PositiveInfinity));
            longest = Math.Max(longest, probe.DesiredSize.Width);
        }
        return Math.Ceiling(longest * 1.02) + 1;
    }

    private double Narrowest(double width, Func<double, bool> fits)
    {
        var (low, high) = (width * .3, width);
        while (high - low > Math.Max(2, _text.FontSize * .1))
        {
            var middle = (low + high) / 2;
            if (fits(middle)) high = middle;
            else low = middle;
        }
        return Math.Min(width, Math.Ceiling(high) + 1);
    }

    private double Pretty(double width, double tall, Func<double, bool> fits)
    {
        Try(double.PositiveInfinity);
        var (whole, before) = (_text.DesiredSize.Width, Math.Round(tall / _text.LineHeight) - 1);
        if (whole - before * width > width / 3) return width;
        var closer = whole / (before + 1 / 3d);
        return closer < width && fits(closer) ? closer : width;
    }

    private double Try(double width)
    {
        _text.Measure(new(width, double.PositiveInfinity));
        return _text.DesiredSize.Height;
    }

    protected override Size ArrangeOverride(Size final)
    {
        _text.Arrange(new(0, 0, final.Width, final.Height));
        return final;
    }
}

/// <summary>
/// Rows beside a taller picture share the height it leaves over: the first stands at the foot of its share, the last at the head
/// and those between in the middle, as a CSS grid whose picture spans the rows places them.
/// </summary>
internal sealed class SpreadRows : Panel
{
    internal double Reach { get; init; }

    protected override Size MeasureOverride(Size available)
    {
        var (width, height) = (0d, 0d);
        foreach (var child in Children)
        {
            child.Measure(new(available.Width, double.PositiveInfinity));
            width = Math.Max(width, child.DesiredSize.Width);
            height += child.DesiredSize.Height;
        }
        return new(double.IsInfinity(available.Width) ? width : available.Width, Math.Max(height, Reach));
    }

    protected override Size ArrangeOverride(Size final)
    {
        var spare = Children.Count == 0 ? 0 : Math.Max(0, (final.Height - Children.Sum(child => child.DesiredSize.Height)) / Children.Count);
        var top = 0d;
        for (var index = 0; index < Children.Count; index++)
        {
            var child = Children[index];
            var lead = index == 0 ? spare : index == Children.Count - 1 ? 0 : spare / 2;
            child.Arrange(new(0, top + lead, final.Width, child.DesiredSize.Height));
            top += child.DesiredSize.Height + spare;
        }
        return final;
    }
}

/// <summary>Buttons side by side, filling the row between them; one under the other when they do not fit.</summary>
internal sealed class FillRow : Panel
{
    internal double Gap { get; init; }
    internal bool Stacked { get; init; }
    private bool _column;

    protected override Size MeasureOverride(Size available)
    {
        foreach (var child in Children) child.Measure(new(available.Width, double.PositiveInfinity));
        var row = Children.Sum(child => child.DesiredSize.Width) + Gap * Math.Max(0, Children.Count - 1);
        _column = Stacked || row > available.Width;
        return new(double.IsInfinity(available.Width) ? row : available.Width, _column
            ? Children.Sum(child => child.DesiredSize.Height) + Gap * Math.Max(0, Children.Count - 1) : Children.Max(child => child.DesiredSize.Height));
    }

    protected override Size ArrangeOverride(Size final)
    {
        var spare = (final.Width - Children.Sum(child => child.DesiredSize.Width) - Gap * (Children.Count - 1)) / Children.Count;
        var at = 0d;
        foreach (var child in Children)
        {
            if (_column) { child.Arrange(new(0, at, final.Width, child.DesiredSize.Height)); at += child.DesiredSize.Height + Gap; }
            else { child.Arrange(new(at, 0, child.DesiredSize.Width + spare, final.Height)); at += child.DesiredSize.Width + spare + Gap; }
        }
        return final;
    }
}

/// <summary>A ticket with a notch in the middle of each side, drawn to fit what is written on it.</summary>
internal sealed class TicketShape : Panel
{
    private readonly Path _paper;
    private readonly FrameworkElement _label;
    private readonly double _notch, _radius;
    private Size _drawn;

    internal TicketShape(FrameworkElement label, Brush paper, double notch, double radius)
    {
        (_label, _notch, _radius) = (label, notch, radius);
        Children.Add(_paper = WrappedUi.Hidden(new Path { Fill = paper }));
        Children.Add(label);
    }

    protected override Size MeasureOverride(Size available)
    {
        _label.Measure(available);
        _paper.Measure(available);
        return _label.DesiredSize;
    }

    protected override Size ArrangeOverride(Size final)
    {
        if (_drawn != final)
        {
            _drawn = final;
            var (w, h, r, n) = (final.Width, final.Height, _radius, Math.Min(_notch, final.Height / 3));
            var figure = new PathFigure { StartPoint = new(r, 0), IsClosed = true };
            void To(double x, double y) => figure.Segments.Add(new LineSegment { Point = new(x, y) });
            void Turn(double x, double y, double size, bool out_) => figure.Segments.Add(new ArcSegment { Point = new(x, y), Size = new(size, size), SweepDirection = out_ ? SweepDirection.Clockwise : SweepDirection.Counterclockwise });
            To(w - r, 0); Turn(w, r, r, true); To(w, h / 2 - n); Turn(w, h / 2 + n, n, false); To(w, h - r); Turn(w - r, h, r, true);
            To(r, h); Turn(0, h - r, r, true); To(0, h / 2 + n); Turn(0, h / 2 - n, n, false); To(0, r); Turn(r, 0, r, true);
            _paper.Data = new PathGeometry { Figures = { figure } };
        }
        _paper.Arrange(new(0, 0, final.Width, final.Height));
        _label.Arrange(new(0, 0, final.Width, final.Height));
        return final;
    }
}
