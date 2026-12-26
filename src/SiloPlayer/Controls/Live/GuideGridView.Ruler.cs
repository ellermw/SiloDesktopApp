using Microsoft.UI.Text;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services.Tv;

namespace SiloPlayer.Controls.Live;

// The guide's ruler, and what stands behind its programs: a label each half hour, each new day, where the schedule starts and
// ends, and now.
internal sealed partial class GuideGridView
{
    // A label has its place only where all of it fits: a clipped hour can look like another time.
    private const double LabelRoom = 68, DayRoom = 96, PillGap = 4;
    private const long HourMs = 60 * 60_000;

    private readonly Border _rulerGround = new() { Background = LiveUi.Resource("CardBackgroundBrush"), BorderBrush = LiveUi.Resource("BorderBrush"), BorderThickness = new(0, 0, 0, 1), Height = GuideLayout.RulerHeight };
    private readonly List<HalfHour> _ticks = [];
    private readonly List<DayMark> _days = [];
    private readonly TextBlock _nowText = LiveUi.Text(11, FontWeights.SemiBold, "DestructiveForegroundBrush", 14).Tabular();
    private readonly TextBlock _startText = LiveUi.Text(12, FontWeights.SemiBold, "SecondaryTextBrush", 16), _endText = LiveUi.Text(12, FontWeights.SemiBold, "SecondaryTextBrush", 16);
    private readonly TextBlock _channelText = LiveUi.Text(11, FontWeights.SemiBold, "SecondaryTextBrush", 14), _countText = LiveUi.Text(11, FontWeights.SemiBold, "SecondaryTextBrush", 14).Tabular();
    private readonly Border _nowLine = new() { Width = 2, Background = LiveUi.Resource("DestructiveFillBrush") };
    private readonly Border _startLine = new() { Width = 2, Background = LiveUi.Solid(GuidePaint.Rgb("SecondaryTextBrush"), 179) };
    private readonly GuideHatch _tail = new() { Width = GuideLayout.TailWidth };
    private readonly Border _tailLine = new() { Width = 2, Background = LiveUi.Solid(GuidePaint.Rgb("SecondaryTextBrush"), 179) };
    private Border _nowPill = null!, _startLabel = null!, _endLabel = null!;
    private (double Center, double Width, double Lanes) _pillAt;
    private double _pillWidth;
    private (long From, long To) _near;
    private string _nowSaid = "";

    /// <summary>A half hour: a line, and its time.</summary>
    private sealed class HalfHour
    {
        internal readonly Border Line = new() { Width = 1, Height = GuideLayout.RulerHeight - 1, Background = LiveUi.Resource("BorderBrush") };
        internal readonly TextBlock Label = LiveUi.Text(12, FontWeights.Medium, "SecondaryTextBrush", 16).Tabular();
        internal long At = long.MinValue;
        internal double X;
        internal bool Shown = true, Used = true;
    }

    /// <summary>A midnight: a line over the ruler and down the lanes, and the day that starts.</summary>
    private sealed class DayMark
    {
        internal readonly Border Line = new() { Width = 2, Height = GuideLayout.RulerHeight - 1, Background = LiveUi.Resource("AccentBrush") };
        internal readonly TextBlock Text = LiveUi.Text(12, FontWeights.SemiBold, lineHeight: 16);
        internal readonly Border Label;
        internal readonly Microsoft.UI.Xaml.Shapes.Line Down = new() { Stroke = LiveUi.Solid(GuidePaint.Rgb("AccentBrush"), 102), StrokeThickness = 1, StrokeDashArray = [4, 4] };
        internal long At = long.MinValue;
        internal double X;
        internal bool Shown = true, Used = true;

        internal DayMark() => Label = new Border { Background = LiveUi.Resource("CardBackgroundBrush"), Padding = new(6, 9, 4, 9), Child = Text };
    }

    private void BuildRuler()
    {
        _ruler.Children.Add(_rulerGround);
        _startLabel = new Border { Background = LiveUi.Resource("CardBackgroundBrush"), BorderBrush = _startLine.Background, BorderThickness = new(2, 0, 0, 0), Height = GuideLayout.RulerHeight - 1, Padding = new(8, 9, 4, 9), Child = _startText };
        _endLabel = new Border { BorderBrush = _startLine.Background, BorderThickness = new(2, 0, 0, 0), Height = GuideLayout.RulerHeight - 1, Padding = new(8, 9, 4, 9), Child = _endText };
        _nowPill = new Border { Background = LiveUi.Resource("DestructiveFillBrush"), CornerRadius = new(9), Padding = new(8, 2, 8, 2), Child = _nowText };
        _nowPill.SizeChanged += (_, args) =>
        {
            _pillWidth = args.NewSize.Width;
            Canvas.SetTop(_nowPill, Math.Round((GuideLayout.RulerHeight - args.NewSize.Height) / 2));
            DrawRuler(force: true);
        };
        foreach (var (part, z) in new (UIElement, int)[] { (_startLabel, 5), (_endLabel, 1), (_nowPill, 10) })
        {
            Canvas.SetZIndex(part, z);
            _ruler.Children.Add(part);
        }
        foreach (var part in new UIElement[] { _nowLine, _startLine, _tail, _tailLine }) _behind.Children.Add(part);

        _corner.Background = LiveUi.Resource("CardBackgroundBrush");
        _corner.BorderBrush = LiveUi.Resource("BorderBrush");
        _corner.BorderThickness = new(0, 0, 1, 1);
        _corner.ColumnDefinitions.Add(new() { Width = LiveUi.Star });
        _corner.ColumnDefinitions.Add(new() { Width = LiveUi.Auto });
        _corner.ColumnSpacing = 8;
        _channelText.VerticalAlignment = _countText.VerticalAlignment = VerticalAlignment.Center;
        _channelText.CharacterSpacing = _countText.CharacterSpacing = 50;
        _corner.Children.Add(_channelText);
        _corner.Children.Add(_countText.At(column: 1));
        DrawWords();
        if (_drawing.Readability is { ChangesText: true } readability) foreach (var layer in new UIElement[] { _ruler, _corner }) readability.ApplySavedToNew(layer);
    }

    private void DrawWords()
    {
        _channelText.Set(AppStrings.Uppercase(LiveStrings.Get("web.tv.guide.channelColumn", "Channel")));
        _startText.Set(LiveStrings.Get("web.tv.guide.scheduleStart", "Start of the schedule"));
        _endText.Set(LiveStrings.Get("web.tv.guide.scheduleEnd", "End of the schedule"));
        // The labels are said again as they are placed.
        foreach (var tick in _ticks) tick.At = long.MinValue;
        foreach (var day in _days) day.At = long.MinValue;
        _near = default;
        _nowSaid = "";
    }

    /// <summary>What stands behind the programs is as tall as the view, never as the list: it does not scroll down.</summary>
    private void FitBehind()
    {
        var height = Math.Max(0, Math.Min(_layout.RowsHeight, RowCount * _layout.RowHeight));
        foreach (var part in new FrameworkElement[] { _nowLine, _startLine, _tailLine, _tail }) if (part.Height != height) part.Height = height;
        foreach (var day in _days) if (day.Down.Y2 != height) day.Down.Y2 = height;
        _tail.Cover(GuideLayout.TailWidth, height, 0, GuideLayout.TailWidth);
        var end = _layout.LaneWidth;
        if (Canvas.GetLeft(_tail) != end)
        {
            Canvas.SetLeft(_tail, end);
            Canvas.SetLeft(_tailLine, end);
            Canvas.SetLeft(_endLabel, end);
            _rulerGround.Width = end + GuideLayout.TailWidth;
        }
        PlaceNow();
        // At a phone's width the column has room for its name alone.
        var padding = _wide ? 12 : 4;
        if (_corner.Padding.Left != padding) _corner.Padding = new(padding, 0, padding, 0);
        _countText.Show(_wide && _sheet != null);
        if (_sheet != null) _countText.Set(LiveStrings.Count(_total));
    }

    private void PlaceNow()
    {
        var x = _layout.X(NowMs);
        if (Canvas.GetLeft(_nowLine) != x) Canvas.SetLeft(_nowLine, x);
        _nowLine.Show(NowMs >= _model.Frame.MinMs && NowMs < _model.Frame.MaxMs);
    }

    /// <summary>
    /// Places the ruler's labels. The marks near the screen are laid out by the hour; which of their labels show is looked at as the
    /// view moves, as each gives way to the now mark and to the edges.
    /// </summary>
    private void DrawRuler(bool force = false)
    {
        if (!_placed || _layout.LanesWidth <= 0) return;
        var (left, right) = (Left, Left + _layout.LanesWidth);
        var window = _layout.WindowAt(left);
        var near = (Floor(window.FromMs), Floor(window.ToMs) + HourMs);
        if (force || near != _near) LayMarks(near);

        var nowX = _layout.X(NowMs);
        var nowShown = nowX >= left && nowX < Math.Min(_layout.LaneWidth, right);
        SayNow();
        if ((_nowPill.Opacity > 0) != nowShown) _nowPill.Opacity = nowShown ? 1 : 0;
        var pill = Math.Max(left + PillGap, Math.Min(nowX - _pillWidth / 2, right - _pillWidth - PillGap));
        if (_drawing.Sticky != null && _pillWidth > 0 && _pillAt != (nowX, _pillWidth, _layout.LanesWidth))
        {
            _pillAt = (nowX, _pillWidth, _layout.LanesWidth);
            Canvas.SetLeft(_nowPill, nowX);
            _drawing.Sticky.Pill(_nowPill, nowX, _pillWidth, _layout.LanesWidth);
        }

        bool Fits(double x, double room)
        {
            if (nowShown && x < pill + _pillWidth + PillGap && x + LabelRoom * _drawing.TextScale > pill - PillGap || x + 8 < left) return false;
            // The schedule's start has the room before the first half hour, and more where the text is large.
            if (x > 0 && x + 8 < _startLabel.ActualWidth && _startLabel.Visibility == Visibility.Visible) return false;
            var end = nowShown && x < pill ? pill - PillGap : right;
            return Math.Min(_layout.PixelsPerMs * GuideFrame.StepMs, end - x) >= Math.Min(room * _drawing.TextScale, _layout.PixelsPerMs * GuideFrame.StepMs - 1);
        }
        foreach (var tick in _ticks)
        {
            var shown = tick.Used && Fits(tick.X, LabelRoom);
            if (tick.Shown == shown) continue;
            tick.Shown = shown;
            tick.Label.Opacity = shown ? 1 : 0;
        }
        foreach (var day in _days)
        {
            var shown = day.Used && Fits(day.X, DayRoom);
            if (day.Shown == shown) continue;
            day.Shown = shown;
            day.Label.Opacity = shown ? 1 : 0;
        }

        static long Floor(long ms) => (long)Math.Floor(ms / (double)HourMs) * HourMs;
    }

    private void SayNow()
    {
        var time = _context.Time.Time(_model.Now);
        if (_nowSaid == time) return;
        _nowSaid = time;
        // Only the time where the whole label would not fit between the lanes' edges.
        _nowText.Set(_layout.LanesWidth < 120 ? time : LiveStrings.Get("web.tv.guide.nowLine", $"Now {time}", ("time", time)));
    }

    private void LayMarks((long From, long To) near)
    {
        _near = near;
        var frame = _model.Frame;
        var midnights = TvTimeZones.MidnightsWithin(DateTimeOffset.FromUnixTimeMilliseconds(Math.Max(frame.MinMs, near.From)), DateTimeOffset.FromUnixTimeMilliseconds(Math.Min(frame.MaxMs, near.To)), _context.Time.Zone);
        var first = frame.MinMs + Math.Max(0, (near.From - frame.MinMs + GuideFrame.StepMs - 1) / GuideFrame.StepMs) * GuideFrame.StepMs;
        var count = (int)((near.To - near.From) / GuideFrame.StepMs) + 1;
        while (_ticks.Count < count)
        {
            var tick = new HalfHour();
            _ticks.Add(tick);
            _drawing.Read(tick.Label);
            Canvas.SetTop(tick.Label, Math.Round((GuideLayout.RulerHeight - 1 - 16 * _drawing.TextScale) / 2));
            Canvas.SetZIndex(tick.Label, 1);
            _ruler.Children.Add(tick.Line);
            _ruler.Children.Add(tick.Label);
        }
        foreach (var tick in _ticks) tick.Used = false;
        for (var ms = first; ms < Math.Min(frame.MaxMs, near.To); ms += GuideFrame.StepMs)
        {
            // The same mark for the same half hour as long as it is near: only those that come are written.
            var tick = _ticks[(int)((ms - frame.MinMs) / GuideFrame.StepMs % _ticks.Count)];
            // A new day's label stands in for the midnight's, and the schedule's start for the first.
            if (ms == frame.MinMs || midnights.Any(midnight => midnight.ToUnixTimeMilliseconds() == ms)) continue;
            tick.Used = true;
            var x = _layout.X(ms);
            if (tick.At == ms && tick.X == x) continue;
            (tick.At, tick.X) = (ms, x);
            tick.Label.Set(_context.Time.Time(DateTimeOffset.FromUnixTimeMilliseconds(ms)));
            Canvas.SetLeft(tick.Line, x);
            Canvas.SetLeft(tick.Label, x + 9);
        }
        foreach (var tick in _ticks) tick.Line.Show(tick.Used);

        while (_days.Count < midnights.Count)
        {
            var day = new DayMark();
            _days.Add(day);
            _drawing.Read(day.Label);
            Canvas.SetZIndex(day.Label, 5);
            Canvas.SetZIndex(day.Line, 5);
            _ruler.Children.Add(day.Label);
            _ruler.Children.Add(day.Line);
            day.Down.Y2 = _nowLine.Height;
            _behind.Children.Add(day.Down);
        }
        for (var at = 0; at < _days.Count; at++)
        {
            var day = _days[at];
            day.Used = at < midnights.Count;
            day.Line.Show(day.Used);
            day.Down.Show(day.Used);
            if (!day.Used) continue;
            var ms = midnights[at].ToUnixTimeMilliseconds();
            var x = _layout.X(ms);
            if (day.At == ms && day.X == x) continue;
            (day.At, day.X) = (ms, x);
            day.Text.Set(_context.Time.Day(midnights[at], brief: true));
            Canvas.SetLeft(day.Line, x);
            Canvas.SetLeft(day.Label, x + 2);
            Canvas.SetLeft(day.Down, x + .5);
        }
        _startLabel.Show(!midnights.Any(midnight => midnight.ToUnixTimeMilliseconds() == frame.MinMs));
    }
}
