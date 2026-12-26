using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Services.Tv;
using Windows.UI;
using FontWeight = Windows.UI.Text.FontWeight;

namespace SiloPlayer.Controls.Live;

/// <summary>Shared pieces of the Live page: its colors, icons, texts, pills and marks, each brush made once.</summary>
internal static class LiveUi
{
    private static readonly Dictionary<(uint Color, byte Alpha), SolidColorBrush> Solids = new();
    private static readonly Dictionary<uint, RadialGradientBrush> Glows = new();
    private static string? s_hatch;

    internal static Brush Resource(string key) => (Brush)Application.Current.Resources[key];
    internal static Style StyleOf(string key) => (Style)Application.Current.Resources[key];

    /// <summary>A color of the channel palette (0xRRGGBB); one brush for each color and strength, however many cards use it.</summary>
    internal static SolidColorBrush Solid(uint color, byte alpha = 255)
    {
        if (Solids.TryGetValue((color, alpha), out var brush)) return brush;
        return Solids[(color, alpha)] = new SolidColorBrush(Shade(color, alpha));
    }

    internal static SolidColorBrush Clear => Solid(0, 0);
    internal static SolidColorBrush White => Solid(0xFFFFFF);
    /// <summary>The backing of text and controls drawn over a picture, dark whatever is under it.</summary>
    internal static SolidColorBrush OverPicture => Solid(0, 178);

    private static Color Shade(uint color, byte alpha) => Color.FromArgb(alpha, (byte)(color >> 16), (byte)(color >> 8), (byte)color);

    /// <summary>The light at the head of a wash: the channel's color at 55%, gone at 70% of an ellipse from the top's middle.</summary>
    internal static RadialGradientBrush Glow(uint color)
    {
        if (Glows.TryGetValue(color, out var brush)) return brush;
        return Glows[color] = new RadialGradientBrush
        {
            Center = new(.5, 0), GradientOrigin = new(.5, 0), RadiusX = 1.2, RadiusY = .9,
            GradientStops = { new() { Color = Shade(color, 140), Offset = 0 }, new() { Color = Shade(color, 0), Offset = .7 } },
        };
    }

    /// <summary>
    /// The plate of a channel with nothing on: thin slanted lines, ten pixels apart, for a picture of up to 640 by 360. They are
    /// drawn as lines: a gradient brush that repeats makes WinUI draw other things on the page faint.
    /// </summary>
    internal static Canvas Hatch()
    {
        const double wide = 640, tall = 360, apart = 14.1421;
        if (s_hatch == null)
        {
            var lines = new System.Text.StringBuilder();
            for (var x = apart; x < wide + tall; x += apart) lines.Append(FormattableString.Invariant($"M{x - .7:0.##} 0L{x - .7 - tall:0.##} {tall}"));
            s_hatch = lines.ToString();
        }
        var path = WebUiIcon.CreatePath(s_hatch);
        (path.Stroke, path.StrokeThickness) = (Resource("BorderBrush"), 1);
        return new Canvas { Children = { path } };
    }

    internal static TextBlock Text(double size, FontWeight? weight = null, string brush = "PrimaryTextBrush", double lineHeight = 0, int lines = 1)
    {
        var text = new TextBlock
        {
            FontSize = size, FontWeight = weight ?? FontWeights.Normal, Foreground = Resource(brush), MaxLines = lines,
            TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = lines == 1 ? TextWrapping.NoWrap : TextWrapping.Wrap,
        };
        if (lineHeight > 0) (text.LineHeight, text.LineStackingStrategy) = (lineHeight, LineStackingStrategy.BlockLineHeight);
        return text;
    }

    /// <summary>Text the guide or an administrator wrote: its own script decides its direction.</summary>
    internal static TextBlock Foreign(this TextBlock text)
    {
        text.TextReadingOrder = TextReadingOrder.DetectFromContent;
        return text;
    }

    /// <summary>Digits of one width: a count or a time that changes moves nothing beside it.</summary>
    internal static TextBlock Tabular(this TextBlock text)
    {
        Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(text, FontNumeralAlignment.Tabular);
        return text;
    }

    internal static void Set(this TextBlock text, string value) { if (text.Text != value) text.Text = value; }
    internal static void Show(this UIElement element, bool shown)
    {
        var visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        if (element.Visibility != visibility) element.Visibility = visibility;
    }

    /// <summary>Gives text that is drawn after its page was shown the viewer's size of text.</summary>
    internal static void Read(UIElement element)
    {
        if (App.Services.GetService(typeof(Services.AccessibilityService)) is Services.AccessibilityService { ChangesText: true } readability) readability.ApplySavedToNew(element);
    }

    internal static T At<T>(this T element, int row = 0, int column = 0) where T : FrameworkElement
    {
        Grid.SetRow(element, row);
        Grid.SetColumn(element, column);
        return element;
    }

    internal static T Named<T>(this T element, string name, bool tip = false) where T : FrameworkElement
    {
        if (AutomationProperties.GetName(element) != name) AutomationProperties.SetName(element, name);
        if (tip && ToolTipService.GetToolTip(element) as string != name) ToolTipService.SetToolTip(element, name);
        return element;
    }

    /// <summary>Decoration: what it shows is said in text beside it.</summary>
    internal static T Decorative<T>(this T element) where T : FrameworkElement
    {
        AutomationProperties.SetAccessibilityView(element, AccessibilityView.Raw);
        element.IsHitTestVisible = false;
        return element;
    }

    internal static Grid Columns(double spacing, params GridLength[] columns)
    {
        var grid = new Grid { ColumnSpacing = spacing };
        foreach (var column in columns) grid.ColumnDefinitions.Add(new() { Width = column });
        return grid;
    }

    internal static GridLength Star => new(1, GridUnitType.Star);
    internal static GridLength Auto => GridLength.Auto;

    /// <summary>A round or pill-shaped button; its corners follow its size.</summary>
    internal static Button Pill(string style, double height, Thickness padding, object? content = null)
    {
        var button = new Button
        {
            Style = StyleOf(style), MinWidth = 0, MinHeight = 0, Height = height, Padding = padding, CornerRadius = new CornerRadius(height / 2), Content = content,
        };
        return button;
    }

    /// <summary>An icon beside a label, as every pill and chip of the page holds them.</summary>
    internal static StackPanel IconLabel(FrameworkElement icon, TextBlock label, double spacing = 6)
    {
        icon.VerticalAlignment = label.VerticalAlignment = VerticalAlignment.Center;
        return new() { Orientation = Orientation.Horizontal, Spacing = spacing, Children = { icon, label } };
    }

    /// <summary>
    /// Gives the focus once what is happening now is done. A control that has just come, in place of the one that had the focus,
    /// can take it only after it has been laid out.
    /// </summary>
    internal static void FocusSoon(Func<Control?> target) => Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread().TryEnqueue(() =>
    {
        if (target() is not { IsLoaded: true } control || control.Focus(FocusState.Programmatic)) return;
        void Settled(object? sender, object args)
        {
            control.LayoutUpdated -= Settled;
            control.DispatcherQueue.TryEnqueue(() => control.Focus(FocusState.Programmatic));
        }
        control.LayoutUpdated += Settled;
    });

    /// <summary>The label on a chip over a picture: "37m left", "Off air".</summary>
    internal static (Border Chip, TextBlock Label) PictureChip()
    {
        var label = Text(12, FontWeights.Bold, lineHeight: 14).Tabular();
        label.Foreground = White;
        return (new Border { Background = OverPicture, CornerRadius = new(11), Padding = new(10, 4, 10, 4), Child = label, IsHitTestVisible = false }, label);
    }
}

/// <summary>The Lucide icons of the Live page, as strokes or filled. Drawn at their own size: no scaling box for each.</summary>
internal static class LiveIcon
{
    internal static Canvas Create(string name, double size = 16, Brush? brush = null, bool filled = false)
    {
        var path = WebUiIcon.CreatePath(Data(name));
        path.RenderTransform = new ScaleTransform { ScaleX = size / 24, ScaleY = size / 24 };
        var canvas = new Canvas { Width = size, Height = size, IsHitTestVisible = false, Children = { path } };
        Paint(canvas, brush ?? LiveUi.Resource("PrimaryTextBrush"), filled);
        AutomationProperties.SetAccessibilityView(canvas, AccessibilityView.Raw);
        return canvas;
    }

    internal static void Paint(Canvas icon, Brush brush, bool filled)
    {
        var path = (Microsoft.UI.Xaml.Shapes.Path)icon.Children[0];
        if (!ReferenceEquals(path.Stroke, brush)) path.Stroke = brush;
        var fill = filled ? brush : null;
        if (!ReferenceEquals(path.Fill, fill)) path.Fill = fill;
    }

    // Lucide 0.576.0, ISC. See Assets/Icons/LICENSE.txt.
    private static string Data(string name) => name switch
    {
        "star" => "M11.525 2.295a.53.53 0 0 1 .95 0l2.31 4.679a2.123 2.123 0 0 0 1.595 1.16l5.166.756a.53.53 0 0 1 .294.904l-3.736 3.638a2.123 2.123 0 0 0-.611 1.878l.882 5.14a.53.53 0 0 1-.771.56l-4.618-2.428a2.122 2.122 0 0 0-1.973 0L6.396 21.01a.53.53 0 0 1-.77-.56l.881-5.139a2.122 2.122 0 0 0-.611-1.879L2.16 9.795a.53.53 0 0 1 .294-.906l5.165-.755a2.122 2.122 0 0 0 1.597-1.16z",
        "funnel" => "M10 20a1 1 0 0 0 .553.895l2 1A1 1 0 0 0 14 21v-7a2 2 0 0 1 .517-1.341L21.74 4.67A1 1 0 0 0 21 3H3a1 1 0 0 0-.742 1.67l7.225 7.989A2 2 0 0 1 10 14z",
        "layout-grid" => "M4 3h5a1 1 0 0 1 1 1v5a1 1 0 0 1-1 1H4a1 1 0 0 1-1-1V4a1 1 0 0 1 1-1z M15 3h5a1 1 0 0 1 1 1v5a1 1 0 0 1-1 1h-5a1 1 0 0 1-1-1V4a1 1 0 0 1 1-1z M15 14h5a1 1 0 0 1 1 1v5a1 1 0 0 1-1 1h-5a1 1 0 0 1-1-1v-5a1 1 0 0 1 1-1z M4 14h5a1 1 0 0 1 1 1v5a1 1 0 0 1-1 1H4a1 1 0 0 1-1-1v-5a1 1 0 0 1 1-1z",
        "gallery-horizontal-end" => "M2 7v10 M6 5v14 M12 3h8a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2h-8a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2z",
        "rows-3" => "M5 3h14a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2z M21 9H3 M21 15H3",
        "rows-4" => "M5 3h14a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2z M21 7.5H3 M21 12H3 M21 16.5H3",
        "panel-right" => "M5 3h14a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2z M15 3v18",
        "palette" => "M12 22a1 1 0 0 1 0-20 10 9 0 0 1 10 9 5 5 0 0 1-5 5h-2.25a1.75 1.75 0 0 0-1.4 2.8l.3.4a1.75 1.75 0 0 1-1.4 2.8z M13.5 6.5h.01 M17.5 10.5h.01 M6.5 12.5h.01 M8.5 7.5h.01",
        "layers" => "M12.83 2.18a2 2 0 0 0-1.66 0L2.6 6.08a1 1 0 0 0 0 1.83l8.58 3.91a2 2 0 0 0 1.66 0l8.58-3.9a1 1 0 0 0 0-1.83z M2 12a1 1 0 0 0 .58.91l8.6 3.91a2 2 0 0 0 1.65 0l8.58-3.9A1 1 0 0 0 22 12 M2 17a1 1 0 0 0 .58.91l8.6 3.91a2 2 0 0 0 1.65 0l8.58-3.9A1 1 0 0 0 22 17",
        "list" => "M3 5h.01 M3 12h.01 M3 19h.01 M8 5h13 M8 12h13 M8 19h13",
        "shapes" => "M8.3 10a.7.7 0 0 1-.626-1.079L11.4 3a.7.7 0 0 1 1.198-.043L16.3 8.9a.7.7 0 0 1-.572 1.1Z M4 14h5a1 1 0 0 1 1 1v5a1 1 0 0 1-1 1H4a1 1 0 0 1-1-1v-5a1 1 0 0 1 1-1z M21 17.5a3.5 3.5 0 1 1-7 0 3.5 3.5 0 0 1 7 0",
        "folder-cog" => "M10.3 20H4a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h3.98a2 2 0 0 1 1.69.9l.66 1.2A2 2 0 0 0 12 6h8a2 2 0 0 1 2 2v3.3 M14.305 19.53l.923-.382 M15.228 16.852l-.923-.383 M16.852 15.228l-.383-.923 M16.852 20.772l-.383.924 M19.148 15.228l.383-.923 M19.53 21.696l-.382-.924 M20.772 16.852l.924-.383 M20.772 19.148l.924.383 M21 18a3 3 0 1 1-6 0 3 3 0 0 1 6 0",
        "eye-off" => "M10.733 5.076a10.744 10.744 0 0 1 11.205 6.575 1 1 0 0 1 0 .696 10.747 10.747 0 0 1-1.444 2.49 M14.084 14.158a3 3 0 0 1-4.242-4.242 M17.479 17.499a10.75 10.75 0 0 1-15.417-5.151 1 1 0 0 1 0-.696 10.75 10.75 0 0 1 4.446-5.143 M2 2l20 20",
        "circle-off" => "M2 2l20 20 M8.35 2.69A10 10 0 0 1 21.3 15.65 M19.08 19.08A10 10 0 1 1 4.92 4.92",
        "calendar-clock" => "M16 14v2.2l1.6 1 M16 2v4 M21 7.5V6a2 2 0 0 0-2-2H5a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h3.5 M3 10h5 M8 2v4 M22 16a6 6 0 1 1-12 0 6 6 0 0 1 12 0",
        "play" => "M5 5a2 2 0 0 1 3.008-1.728l11.997 6.998a2 2 0 0 1 .003 3.458l-12 7A2 2 0 0 1 5 19z",
        "clock" => "M22 12a10 10 0 1 1-20 0 10 10 0 0 1 20 0 M12 6v6l4 2",
        "info" => "M22 12a10 10 0 1 1-20 0 10 10 0 0 1 20 0 M12 16v-4 M12 8h.01",
        "circle-alert" => "M22 12a10 10 0 1 1-20 0 10 10 0 0 1 20 0 M12 8v4 M12 16h.01",
        "external-link" => "M15 3h6v6 M10 14L21 3 M18 13v6a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V8a2 2 0 0 1 2-2h6",
        "tv" => "M17 2l-5 5-5-5 M4 7h16a2 2 0 0 1 2 2v11a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2V9a2 2 0 0 1 2-2z",
        "search" => "M21 21l-4.34-4.34 M19 11a8 8 0 1 1-16 0 8 8 0 0 1 16 0",
        "search-x" => "M13.5 8.5l-5 5 M8.5 8.5l5 5 M19 11a8 8 0 1 1-16 0 8 8 0 0 1 16 0 M21 21l-4.3-4.3",
        "x" => "M18 6L6 18 M6 6l12 12",
        "check" => "M20 6L9 17l-5-5",
        "audio-lines" => "M2 10v3 M6 6v11 M10 3v18 M14 8v7 M18 5v13 M22 10v3",
        "list-filter" => "M2 5h20 M6 12h12 M9 19h6",
        "chevron-left" => "M15 18l-6-6 6-6",
        "chevron-right" => "M9 18l6-6-6-6",
        "chevron-down" => "M6 9l6 6 6-6",
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, null),
    };
}

/// <summary>How far through a program a channel is. The fill is scaled, so the clock's tick costs no layout.</summary>
internal sealed class LiveProgressBar : Grid
{
    private readonly Border _fill;
    private readonly ScaleTransform _scale = new() { ScaleX = 0 };
    private readonly Brush? _plain;

    /// <param name="plain">The fill for a channel without a color; the app's accent when not given.</param>
    internal LiveProgressBar(Brush track, double radius = 2, Brush? plain = null)
    {
        _plain = plain;
        Height = 4;
        _fill = new Border { RenderTransform = _scale };
        Children.Add(new Border { Background = track, CornerRadius = new(radius), Child = _fill });
        IsHitTestVisible = false;
    }

    internal void Show(double value, ChannelColors.Shade? color)
    {
        value = Math.Clamp(value, 0, 1);
        if (_scale.ScaleX != value) _scale.ScaleX = value;
        var brush = color is { } shade ? LiveUi.Solid(shade.Accent) : _plain ?? LiveUi.Resource("AccentBrush");
        if (!ReferenceEquals(_fill.Background, brush)) _fill.Background = brush;
    }
}

/// <summary>LIVE, PREMIERE or NEW beside a program's title.</summary>
internal sealed class LiveMarkBadge : Grid
{
    private readonly Border _edge;
    private readonly TextBlock _text = LiveUi.Text(10, FontWeights.Bold, lineHeight: 16);
    private readonly bool _overPicture;
    private LiveMark? _mark;

    internal LiveMarkBadge(bool overPicture = false)
    {
        _overPicture = overPicture;
        _edge = new Border { CornerRadius = new(4), BorderThickness = new(1), Padding = new(4, 0, 4, 0), Child = _text };
        Children.Add(_edge);
        IsHitTestVisible = false;
        VerticalAlignment = VerticalAlignment.Center;
        this.Show(false);
    }

    internal void Show(LiveMark mark, bool force = false)
    {
        var text = mark == LiveMark.None ? "" : Core.Localization.AppStrings.Uppercase(LiveMarks.Text(mark));
        if (_mark == mark && !force && (mark == LiveMark.None || _text.Text == text)) return;
        _mark = mark;
        this.Show(mark != LiveMark.None);
        if (mark == LiveMark.None) return;
        _text.Text = text;
        var live = mark == LiveMark.Live;
        if (_overPicture)
        {
            // Over a picture of any brightness: a ground of its own, not a wash.
            _edge.Background = live ? LiveUi.Resource("DestructiveFillBrush") : LiveUi.OverPicture;
            _edge.BorderBrush = live ? LiveUi.Clear : LiveUi.Solid(0xFFFFFF, 77);
            _text.Foreground = live ? LiveUi.Resource("DestructiveForegroundBrush") : LiveUi.White;
            return;
        }
        _edge.Background = live ? LiveUi.Resource("ErrorTintBrush") : LiveUi.Solid(0x4BA3F7, 26);
        _edge.BorderBrush = live ? LiveUi.Solid(0xEF4444, 77) : LiveUi.Solid(0x4BA3F7, 77);
        _text.Foreground = LiveUi.Resource(live ? "ErrorLabelBrush" : "InfoLabelBrush");
    }
}

/// <summary>
/// A title over at most two lines with its mark after the last word, as text flows. XAML text holds no controls: room for the
/// mark is kept in the text itself, joined to the last word, and the mark is laid over it.
/// </summary>
internal sealed class MarkedTitle : Panel
{
    private readonly Microsoft.UI.Xaml.Documents.Run _words = new(), _room = new();
    private readonly LiveMarkBadge _badge;

    internal MarkedTitle(double size, FontWeight weight, double lineHeight, bool overPicture = false)
    {
        Title = LiveUi.Text(size, weight, lineHeight: lineHeight, lines: 2).Foreign();
        Title.Inlines.Add(_words);
        Title.Inlines.Add(_room);
        _badge = new LiveMarkBadge(overPicture);
        Children.Add(Title);
        Children.Add(_badge);
    }

    internal TextBlock Title { get; }

    internal void Show(string title, LiveMark mark)
    {
        if (_words.Text != title) _words.Text = title;
        _badge.Show(mark);
        // A no-break space is about a quarter of the size wide. The mark's own text is a few letters: ten sizes of room at most.
        var room = mark == LiveMark.None ? "" : new string('\u00a0', (int)Math.Ceiling((LiveMarks.Text(mark).Length * 7.5 + 16) / (Title.FontSize * .25)));
        if (_room.Text != room) _room.Text = room;
        InvalidateArrange();
    }

    protected override Windows.Foundation.Size MeasureOverride(Windows.Foundation.Size availableSize)
    {
        Title.Measure(availableSize);
        _badge.Measure(availableSize);
        return new(Math.Min(Title.DesiredSize.Width, availableSize.Width), Title.DesiredSize.Height);
    }

    protected override Windows.Foundation.Size ArrangeOverride(Windows.Foundation.Size finalSize)
    {
        Title.Arrange(new(0, 0, finalSize.Width, finalSize.Height));
        if (_room.Text.Length == 0)
        {
            _badge.Arrange(new(0, 0, 0, 0));
            return finalSize;
        }
        var at = _room.ContentStart.GetCharacterRect(Microsoft.UI.Xaml.Documents.LogicalDirection.Forward);
        var size = _badge.DesiredSize;
        // A title cut short by its two lines has no room for the mark either.
        var fits = !Title.IsTextTrimmed && at.Height > 0 && at.Bottom <= finalSize.Height + 1;
        _badge.Arrange(fits ? new(Math.Max(0, Math.Min(at.X + 6, finalSize.Width - size.Width)), at.Y + Math.Max(0, (at.Height - size.Height) / 2), size.Width, size.Height)
            : new(0, -10_000, size.Width, size.Height));
        return finalSize;
    }
}

/// <summary>"37m left", counted by the second in the last minute and a half: the page's own clock ticks every twenty seconds.</summary>
internal sealed class LiveTimeLeft
{
    private static readonly TimeSpan Close = TimeSpan.FromSeconds(90);
    private readonly TvServerClock _clock;
    private DispatcherTimer? _seconds;
    private DateTimeOffset _end;

    internal LiveTimeLeft(TvServerClock clock, double size)
    {
        _clock = clock;
        Text = LiveUi.Text(size, FontWeights.Medium, "SecondaryTextBrush").Tabular();
        Text.VerticalAlignment = VerticalAlignment.Center;
        Text.Loaded += (_, _) => Draw();
        Text.Unloaded += (_, _) => { if (!Text.IsLoaded) _seconds?.Stop(); };
    }

    internal TextBlock Text { get; }

    internal void Show(DateTimeOffset end)
    {
        _end = end;
        Draw();
    }

    internal void Stop() => _seconds?.Stop();

    private void Draw()
    {
        var now = _clock.Now;
        // Ended: nothing is left to say until what follows is drawn.
        Text.Set(now >= _end ? "" : LiveProgramText.Left(_end - now < Close ? LiveProgramText.TimeLeftExact(_end, now) : LiveProgramText.TimeLeft(_end, now)));
        if (now < _end && _end - now < Close && Text.IsLoaded)
        {
            if (_seconds == null)
            {
                _seconds = new() { Interval = TimeSpan.FromSeconds(1) };
                _seconds.Tick += (_, _) => Draw();
            }
            _seconds.Start();
        }
        else _seconds?.Stop();
    }
}

/// <summary>A view with nothing to show, and why, with its way out; or a read that failed, with the way to ask again.</summary>
internal sealed class LiveMessage : Grid
{
    private readonly Canvas _icon = LiveIcon.Create("tv", 36, LiveUi.Resource("SecondaryTextBrush"));
    private readonly TextBlock _title = LiveUi.Text(16, FontWeights.SemiBold, lines: 3);
    private readonly TextBlock _body = LiveUi.Text(14, brush: "SecondaryTextBrush", lineHeight: 20, lines: 4);
    private readonly Button _action = new() { Style = LiveUi.StyleOf("OutlineButtonStyle"), HorizontalAlignment = HorizontalAlignment.Center, Margin = new(0, 8, 0, 0) };
    private Action? _press;

    /// <param name="compact">Said over a list, on one line where it fits, instead of in the list's place.</param>
    internal LiveMessage(bool compact = false)
    {
        _icon.Opacity = .6;
        _icon.HorizontalAlignment = HorizontalAlignment.Center;
        _title.TextAlignment = _body.TextAlignment = TextAlignment.Center;
        _body.MaxWidth = 384;
        _title.MaxWidth = 480;
        _action.Click += (_, _) => _press?.Invoke();
        if (compact)
        {
            _action.Margin = new(0);
            _title.VerticalAlignment = VerticalAlignment.Center;
            _title.MaxWidth = 320;
            Children.Add(new Border
            {
                Background = LiveUi.Resource("CardBackgroundBrush"), BorderBrush = LiveUi.Resource("BorderBrush"), BorderThickness = new(1), CornerRadius = new(16), Padding = new(12),
                Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { _title, _action } },
            });
            return;
        }
        Children.Add(new Border
        {
            Background = LiveUi.Resource("CardBackgroundBrush"), BorderBrush = LiveUi.Resource("BorderBrush"), BorderThickness = new(1), CornerRadius = new(20),
            MinHeight = 256, Padding = new(24, 40, 24, 40),
            Child = new StackPanel { Spacing = 8, VerticalAlignment = VerticalAlignment.Center, Children = { _icon, _title, _body, _action } },
        });
    }

    internal Button Action => _action;

    internal void Show(string? icon, string title, string? body, string? action, Action? press)
    {
        _icon.Show(icon != null);
        _title.Set(title);
        _title.FontSize = icon == null && body == null ? 14 : 16;
        _body.Set(body ?? "");
        _body.Show(body != null);
        _action.Content = action;
        _action.Show(action != null);
        _press = press;
        LiveSetting(this);
    }

    /// <summary>Says a change on the page to a screen reader, without moving the focus.</summary>
    internal static void LiveSetting(FrameworkElement element) => AutomationProperties.SetLiveSetting(element, AutomationLiveSetting.Polite);
}
