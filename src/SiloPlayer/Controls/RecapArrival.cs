using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using SiloPlayer.Helpers;
using Windows.Foundation;

namespace SiloPlayer.Controls;

/// <summary>
/// The timings of a recap's wait and arrival (official #7246; player-hud.css <c>hud-wait*</c>, <c>hud-arrive*</c>,
/// <c>hud-rise-in</c> and <c>hud-appear</c>), in milliseconds.
/// </summary>
internal static class RecapMotion
{
    internal const double WaitDelay = 120, WaitFade = 240, Leaving = 200, LineLeaving = 90, Grow = 320, Row = 420, Rise = 8;
    internal const double Cycle = 1800, PulseStagger = 180, Appear = 300, Ink = .12, InkPeak = .3, SweepDip = .35;
    private static readonly double[] RowDelays = [110, 160, 210, 260, 310];

    internal static double RowDelay(int index) => RowDelays[Math.Min(index, RowDelays.Length - 1)];
    /// <summary>By when the last row is in place and the height has settled.</summary>
    internal static double End => Math.Max(Grow, RowDelays[^1] + Row);
    /// <summary>cubic-bezier(0.22, 1, 0.36, 1), the player's ease.</summary>
    internal static double Ease(double progress) => 1 - Math.Pow(1 - Math.Clamp(progress, 0, 1), 5);
    internal static double Now => Stopwatch.GetTimestamp() * 1000d / Stopwatch.Frequency;

    /// <summary>A line that arrives where there was none fades in (<c>hud-appear</c>); with animations off it is just there.</summary>
    internal static void FadeIn(FrameworkElement element)
    {
        if (!SystemMotion.AnimationsEnabled) return;
        element.Opacity = 0;
        var fade = new DoubleAnimation
        {
            From = 0, To = 1, Duration = TimeSpan.FromMilliseconds(Appear), EasingFunction = new QuinticEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(fade, element);
        Storyboard.SetTargetProperty(fade, "Opacity");
        var story = new Storyboard();
        story.Children.Add(fade);
        story.Completed += (_, _) => { element.Opacity = 1; story.Stop(); };
        if (element.IsLoaded) { story.Begin(); return; }
        void Begin(object sender, RoutedEventArgs args)
        {
            element.Loaded -= Begin;
            story.Begin();
        }
        element.Loaded += Begin;
    }
}

/// <summary>
/// Calls back once per rendered frame while its element is in a window and something on it moves, and not otherwise:
/// the companion is its own window, whose hidden rows must not go on moving.
/// </summary>
internal sealed class RecapFrames
{
    private readonly FrameworkElement _owner;
    private readonly Func<bool> _wanted;
    private readonly Action _frame;

    internal RecapFrames(FrameworkElement owner, Func<bool> wanted, Action frame)
    {
        _owner = owner;
        _wanted = wanted;
        _frame = frame;
        owner.Loaded += (_, _) => Sync();
        // Content that is moved in its panel is unloaded after it is loaded again.
        owner.Unloaded += (_, _) => { if (!owner.IsLoaded) Stop(); };
    }

    internal bool Running { get; private set; }

    internal void Sync()
    {
        if (!_owner.IsLoaded || !_wanted()) { Stop(); return; }
        if (Running) return;
        Running = true;
        CompositionTarget.Rendering += OnFrame;
    }

    private void Stop()
    {
        if (!Running) return;
        Running = false;
        CompositionTarget.Rendering -= OnFrame;
    }

    private void OnFrame(object? sender, object args)
    {
        _frame();
        Sync();
    }
}

/// <summary>
/// A line of status of a recap (official <c>Notice</c>): a state it is in, or a failure. While it waits, light sweeps
/// across the words. One element holds the wait and then what follows it, so a screen reader hears it change.
/// </summary>
internal sealed class RecapStatusLine : Grid
{
    private readonly TextBlock _text = new()
    {
        FontSize = 14, LineHeight = 20, LineStackingStrategy = LineStackingStrategy.BlockLineHeight, TextWrapping = TextWrapping.Wrap,
        TextReadingOrder = TextReadingOrder.DetectFromContent,
    };
    private readonly SolidColorBrush _ink;
    private readonly TranslateTransform _light = new();
    private readonly RecapFrames _frames;
    private LinearGradientBrush? _sweep;

    internal RecapStatusLine(SolidColorBrush ink, Thickness padding)
    {
        _ink = ink;
        Padding = padding;
        Visibility = Visibility.Collapsed;
        _text.Foreground = ink;
        AutomationProperties.SetLiveSetting(_text, AutomationLiveSetting.Polite);
        Children.Add(_text);
        _frames = new(this, () => Busy && SystemMotion.AnimationsEnabled, Paint);
    }

    internal string Text => _text.Text;
    internal bool Busy { get; private set; }
    internal FontFamily Font { set => _text.FontFamily = value; }

    internal void Set(string? text, bool busy)
    {
        var next = text ?? "";
        var changed = _text.Text != next;
        Busy = busy && next.Length > 0;
        if (changed) _text.Text = next;
        var visibility = next.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (Visibility != visibility) Visibility = visibility;
        Paint();
        _frames.Sync();
        if (changed && next.Length > 0) FrameworkElementAutomationPeer.FromElement(_text)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void Paint()
    {
        if (!Busy || !SystemMotion.AnimationsEnabled)
        {
            if (!ReferenceEquals(_text.Foreground, _ink)) _text.Foreground = _ink;
            return;
        }
        _sweep ??= Sweep();
        // The dim part crosses from half a line before the words to half a line past them.
        _light.X = -1 + 2 * (RecapMotion.Now % RecapMotion.Cycle) / RecapMotion.Cycle;
        if (!ReferenceEquals(_text.Foreground, _sweep)) _text.Foreground = _sweep;
    }

    private LinearGradientBrush Sweep()
    {
        var color = _ink.Color;
        var dim = Windows.UI.Color.FromArgb((byte)Math.Round(color.A * RecapMotion.SweepDip), color.R, color.G, color.B);
        var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0), RelativeTransform = _light };
        brush.GradientStops.Add(new GradientStop { Color = color, Offset = .08 });
        brush.GradientStops.Add(new GradientStop { Color = dim, Offset = .5 });
        brush.GradientStops.Add(new GradientStop { Color = color, Offset = .92 });
        return brush;
    }
}

/// <summary>
/// The wait for a recap and its arrival (official <c>RecapArrival</c>), used by the Watch Companion and by the title
/// page's "Catch me up". Placeholder rows hold the recap's place while it is read or written. They fade out where its
/// rows rise in one after another, and the height eases from the one to the other, so what stands below glides. A recap
/// that was ready when it was first shown just shows, and so does everything when Windows animations are off.
/// </summary>
internal sealed class RecapArrival : Panel
{
    internal enum Stage { Still, Leaving, Arriving }

    // Widths of each placeholder row's two bars, uneven as sentences are.
    private static readonly (double First, double Second)[] Widths = [(1, .6), (.92, .8), (1, .4)];

    private readonly StackPanel _wait = new();
    private readonly RecapStatusLine _line;
    private readonly StackPanel _placeholders = new();
    private readonly List<List<Border>> _bars = [];
    private readonly FrameworkElement _content;
    private readonly Func<IEnumerable<FrameworkElement>> _rows;
    private readonly Func<FrameworkElement?>? _standing;
    private readonly HashSet<FrameworkElement> _painted = [];
    private readonly RecapFrames _frames;

    private bool _shown, _busy, _moving;
    private object? _version;
    private double _waitedSince, _changedAt, _leftFrom;
    private double? _growFrom, _standingFrom;
    private FrameworkElement? _stood;

    /// <param name="content">The recap, under the placeholder rows while they show.</param>
    /// <param name="rows">The recap's rows, which arrive one by one.</param>
    /// <param name="timed">False where the recap's rows name no time.</param>
    /// <param name="standing">A row that was there before the recap arrived: it glides to its new place.</param>
    internal RecapArrival(SolidColorBrush ink, FrameworkElement content, Func<IEnumerable<FrameworkElement>> rows, int placeholderRows = 3,
        bool timed = true, Func<FrameworkElement?>? standing = null)
    {
        _content = content;
        _rows = rows;
        _standing = standing;
        _line = new RecapStatusLine(ink, new Thickness(16, 12, 16, 12));
        for (var row = 0; row < Math.Min(placeholderRows, Widths.Length); row++) _placeholders.Children.Add(Placeholder(ink, row, timed));
        AutomationProperties.SetAccessibilityView(_placeholders, AccessibilityView.Raw);
        _wait.Children.Add(_line);
        _wait.Children.Add(_placeholders);
        _wait.Visibility = Visibility.Collapsed;
        Children.Add(_wait);
        Children.Add(_content);
        _frames = new(this, () => _moving || _busy && SystemMotion.AnimationsEnabled, Frame);
    }

    internal Stage Phase { get; private set; }
    internal RecapStatusLine Status => _line;
    internal bool Waiting => _placeholders.Visibility == Visibility.Visible && _wait.Visibility == Visibility.Visible;
    internal double WaitOpacity => _wait.Opacity;
    /// <summary>Whether rows, height or the placeholders are on their way.</summary>
    internal bool Moving => _moving;

    /// <param name="busy">The recap is being read or written.</param>
    /// <param name="label">What the wait is for.</param>
    /// <param name="notice">Why there is no recap, once that is known.</param>
    /// <param name="version">Names what the rows show. A new one, such as "So far" for a later point, arrives like the first.</param>
    /// <param name="render">Brings the rows up to date. It runs between measuring what is there and moving to what follows.</param>
    internal void Show(bool busy, string label, string? notice, object? version = null, Action? render = null)
    {
        var first = !_shown;
        var changed = !first && (busy != _busy || !Equals(version, _version));
        var motion = changed && IsLoaded && SystemMotion.AnimationsEnabled;
        var height = motion ? ActualHeight : 0;
        var standing = motion && _standing?.Invoke() is { } row ? Top(row) : (double?)null;
        var faded = _wait.Visibility == Visibility.Visible ? _wait.Opacity : 0;
        render?.Invoke();

        var wasBusy = _busy;
        _shown = true;
        _busy = busy;
        _version = version;
        if (changed)
        {
            Settle();
            if (motion)
            {
                Phase = busy || notice != null ? Stage.Still : wasBusy ? Stage.Leaving : Stage.Arriving;
                _moving = true;
                _changedAt = RecapMotion.Now;
                _leftFrom = faded;
                // Nothing there before means nothing to ease from.
                _growFrom = height > 0 ? height : null;
                _standingFrom = height > 0 ? standing : null;
            }
        }
        // A read that answers at once never shows its wait.
        if (busy && (first || !wasBusy)) _waitedSince = RecapMotion.Now;
        // A terminal notice can replace arriving rows without changing their version. No later frame
        // of that arrival may hide the notice or clear its line.
        if (!SystemMotion.AnimationsEnabled || notice != null && Phase != Stage.Still) Settle();

        var waiting = busy || Phase == Stage.Leaving;
        _line.Set(waiting ? label : notice, waiting);
        LayOutWait(waiting, notice);
        Paint();
        _frames.Sync();
    }

    /// <summary>Forgets what was shown: the next time shows as the first did.</summary>
    internal void Reset()
    {
        Settle();
        _shown = _busy = false;
        _version = null;
        _line.Set(null, false);
        LayOutWait(false, null);
        _frames.Sync();
    }

    private void LayOutWait(bool waiting, string? notice)
    {
        var placeholders = waiting ? Visibility.Visible : Visibility.Collapsed;
        if (_placeholders.Visibility != placeholders) _placeholders.Visibility = placeholders;
        var padding = new Thickness(0, 0, 0, waiting ? 8 : 0);
        if (_wait.Padding != padding) _wait.Padding = padding;
        var visibility = waiting || notice != null ? Visibility.Visible : Visibility.Collapsed;
        if (_wait.Visibility != visibility) _wait.Visibility = visibility;
        // Leaving, it lies over the arriving rows and takes no click.
        _wait.IsHitTestVisible = Phase != Stage.Leaving;
        Canvas.SetZIndex(_wait, Phase == Stage.Leaving ? 1 : 0);
        InvalidateMeasure();
    }

    // Ends every motion where it was going.
    private void Settle()
    {
        _moving = false;
        _growFrom = _standingFrom = null;
        foreach (var row in _painted) Rest(row);
        _painted.Clear();
        if (_stood != null) _stood.RenderTransform = null;
        _stood = null;
        if (Phase == Stage.Still) { InvalidateMeasure(); return; }
        Phase = Stage.Still;
        if (!_busy) LayOutWait(false, null);
        if (!_busy) _line.Set(null, false);
    }

    private void Frame()
    {
        if (_moving)
        {
            var since = RecapMotion.Now - _changedAt;
            if (Phase == Stage.Leaving && since >= RecapMotion.Leaving)
            {
                Phase = Stage.Arriving;
                LayOutWait(false, null);
                _line.Set(null, false);
            }
            if (_growFrom != null)
            {
                InvalidateMeasure();
                if (since >= RecapMotion.Grow)
                {
                    _growFrom = _standingFrom = null;
                    if (_stood != null) _stood.RenderTransform = null;
                    _stood = null;
                }
            }
            if (since >= RecapMotion.End) Settle();
        }
        Paint();
    }

    private void Paint()
    {
        var now = RecapMotion.Now;
        var animate = SystemMotion.AnimationsEnabled;
        var since = now - _changedAt;
        if (Phase == Stage.Leaving)
        {
            _wait.Opacity = _leftFrom * (1 - Math.Clamp(since / RecapMotion.Leaving, 0, 1));
            _line.Opacity = 1 - Math.Clamp(since / RecapMotion.LineLeaving, 0, 1);
        }
        else
        {
            _wait.Opacity = _busy && animate ? RecapMotion.Ease((now - _waitedSince - RecapMotion.WaitDelay) / RecapMotion.WaitFade) : 1;
            _line.Opacity = 1;
        }
        if (_busy || Phase == Stage.Leaving)
            for (var row = 0; row < _bars.Count; row++)
            {
                var beat = now - _waitedSince - row * RecapMotion.PulseStagger;
                var ink = !animate || beat < 0 ? RecapMotion.Ink
                    : RecapMotion.Ink + (RecapMotion.InkPeak - RecapMotion.Ink) * (1 - Math.Cos(2 * Math.PI * beat / RecapMotion.Cycle)) / 2;
                foreach (var bar in _bars[row]) bar.Opacity = ink;
            }
        if (!_moving || Phase == Stage.Still) return;
        var index = 0;
        foreach (var row in _rows())
        {
            var past = since - RecapMotion.RowDelay(index++);
            // A row that has the keyboard shows at once.
            var progress = HoldsFocus(row) ? 1 : RecapMotion.Ease(past / RecapMotion.Row);
            row.Opacity = progress;
            row.IsHitTestVisible = progress >= 1 || past > 0;
            if (progress >= 1) row.RenderTransform = null;
            else if (row.RenderTransform is TranslateTransform rise) rise.Y = (1 - progress) * RecapMotion.Rise;
            else row.RenderTransform = new TranslateTransform { Y = (1 - progress) * RecapMotion.Rise };
            _painted.Add(row);
        }
    }

    private static void Rest(FrameworkElement row)
    {
        row.Opacity = 1;
        row.IsHitTestVisible = true;
        row.RenderTransform = null;
    }

    private static bool HoldsFocus(FrameworkElement row)
    {
        if (row.XamlRoot is not { } root) return false;
        for (var focused = FocusManager.GetFocusedElement(root) as DependencyObject; focused != null; focused = VisualTreeHelper.GetParent(focused))
            if (ReferenceEquals(focused, row)) return true;
        return false;
    }

    // Where an element's place in the layout starts, without the shift it is gliding with.
    private double? Top(FrameworkElement element)
    {
        if (!element.IsLoaded) return null;
        var shift = element.RenderTransform is TranslateTransform held ? held.Y : 0;
        return element.TransformToVisual(this).TransformPoint(default).Y - shift;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var unbounded = new Size(availableSize.Width, double.PositiveInfinity);
        _wait.Measure(unbounded);
        _content.Measure(unbounded);
        // Leaving, the placeholders lie over the recap and hold no place of their own.
        var natural = (Phase == Stage.Leaving ? 0 : _wait.DesiredSize.Height) + _content.DesiredSize.Height;
        var height = _growFrom is { } from ? from + (natural - from) * RecapMotion.Ease((RecapMotion.Now - _changedAt) / RecapMotion.Grow) : natural;
        var width = double.IsInfinity(availableSize.Width) ? Math.Max(_wait.DesiredSize.Width, _content.DesiredSize.Width) : availableSize.Width;
        return new Size(width, Math.Max(0, height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        _wait.Arrange(new Rect(0, 0, finalSize.Width, _wait.DesiredSize.Height));
        _content.Arrange(new Rect(0, Phase == Stage.Leaving ? 0 : _wait.DesiredSize.Height, finalSize.Width, _content.DesiredSize.Height));
        Clip = _growFrom != null ? new RectangleGeometry { Rect = new Rect(0, 0, finalSize.Width, finalSize.Height) } : null;
        if (_standingFrom is { } before && _standing?.Invoke() is { } row && Top(row) is { } now)
        {
            var shift = (before - now) * (1 - RecapMotion.Ease((RecapMotion.Now - _changedAt) / RecapMotion.Grow));
            if (row.RenderTransform is TranslateTransform held) held.Y = shift;
            else row.RenderTransform = new TranslateTransform { Y = shift };
            _stood = row;
        }
        return finalSize;
    }

    private Grid Placeholder(SolidColorBrush ink, int row, bool timed)
    {
        var bars = new List<Border>();
        Border Bar()
        {
            var bar = new Border { Height = 10, CornerRadius = new CornerRadius(5), Background = ink, Opacity = RecapMotion.Ink };
            bars.Add(bar);
            return bar;
        }
        Grid Share(double width)
        {
            var share = new Grid();
            share.ColumnDefinitions.Add(new() { Width = new GridLength(width, GridUnitType.Star) });
            share.ColumnDefinitions.Add(new() { Width = new GridLength(1 - width, GridUnitType.Star) });
            share.Children.Add(Bar());
            return share;
        }
        var lines = new StackPanel { Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        lines.Children.Add(Share(Widths[row].First));
        lines.Children.Add(Share(Widths[row].Second));
        // The place and size of a recap row (.hud-item).
        var placeholder = new Grid { MinHeight = 44, Margin = new Thickness(6, 0, 6, 0), Padding = new Thickness(10, 8, 10, 8), ColumnSpacing = 12 };
        placeholder.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        placeholder.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        placeholder.Children.Add(lines);
        if (timed)
        {
            var time = Bar();
            time.Width = 40;
            time.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(time, 1);
            placeholder.Children.Add(time);
        }
        _bars.Add(bars);
        return placeholder;
    }
}
