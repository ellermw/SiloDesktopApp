using System.Diagnostics;
using Microsoft.UI.Dispatching;
using SiloPlayer.Core.Services;
using Windows.Foundation;

namespace SiloPlayer.Controls.Live;

/// <summary>
/// A grid or list of places of one size, however many, inside a page that scrolls. It has the height of all of them from the
/// start; only those near the screen are made, and made again for others as they leave it. A scroll moves what is there;
/// crossing a row binds a few places inside a frame's budget. A place that has the keyboard's focus is kept until it is left.
/// </summary>
internal sealed class LiveVirtualPanel : Panel
{
    // Binding is text and brushes: a time budget fills a row in the frame it enters, or the next.
    private const double BudgetMs = 6;
    private const double Parked = -20_000;

    private readonly Func<FrameworkElement> _create;
    private readonly Action<FrameworkElement, int> _bind;
    private readonly Dictionary<int, FrameworkElement> _places = [];
    private readonly Stack<FrameworkElement> _free = [];
    private readonly List<int> _wanted = [];
    private int _count;
    private Rect? _viewport;
    private (int First, int Last) _range = (0, -1), _visible = (0, -1);
    private FrameworkElement? _focused;
    private bool _workQueued;
    private double _width;

    /// <param name="bind">Draws a place. It is called for one just made or reused, and for all of them by <see cref="Refresh"/>.</param>
    internal LiveVirtualPanel(Func<FrameworkElement> create, Action<FrameworkElement, int> bind)
    {
        _create = create;
        _bind = bind;
        // The places' own order is theirs alone: the page's controls keep their place before and after them.
        TabFocusNavigation = Microsoft.UI.Xaml.Input.KeyboardNavigationMode.Local;
        EffectiveViewportChanged += (_, args) =>
        {
            if (!double.IsFinite(args.EffectiveViewport.Height) || !double.IsFinite(args.EffectiveViewport.Y)) return;
            _viewport = args.EffectiveViewport;
            Realize();
        };
        SizeChanged += (_, _) => Realize();
        // Back in the window: what was left to make when it went.
        Loaded += (_, _) => Realize();
        GotFocus += (_, args) => _focused = PlaceOf(args.OriginalSource as DependencyObject);
        LostFocus += (_, _) => _focused = null;
    }

    /// <summary>The least a place is wide; as many stand beside each other as fit. Zero for one a row.</summary>
    internal double MinPlaceWidth { get; set; }
    internal double ColumnGap { get; set; }
    internal double RowGap { get; set; }
    /// <summary>A place's height for its width.</summary>
    internal required Func<double, double> PlaceHeight { get; set; }
    /// <summary>How far past the screen places are made, in pixels.</summary>
    internal double Reach { get; set; } = 600;

    /// <summary>Raised when the places made, or those on screen, are others: first and last made, first and last on screen.</summary>
    internal event Action<int, int, int, int>? RangeChanged;

    internal int Columns { get; private set; } = 1;
    internal double PlaceWidth { get; private set; }
    private double RowHeight { get; set; }
    internal IEnumerable<FrameworkElement> Places => _places.Values;
    internal FrameworkElement? PlaceAt(int index) => _places.GetValueOrDefault(index);

    internal int Count
    {
        get => _count;
        set
        {
            if (_count == value) return;
            _count = Math.Max(0, value);
            InvalidateMeasure();
            Realize();
        }
    }

    /// <summary>The size of a place changed for another reason than the width: text size, or another kind of row.</summary>
    internal void InvalidatePlaces()
    {
        _width = 0;
        InvalidateMeasure();
    }

    /// <summary>Draws every place again. What has not changed costs a comparison.</summary>
    internal void Refresh()
    {
        foreach (var (index, place) in _places) _bind(place, index);
        Report(force: true);
    }

    /// <summary>Where a place stands in the panel.</summary>
    internal Rect BoundsOf(int index) => new((index % Columns) * (PlaceWidth + ColumnGap), (index / Columns) * (RowHeight + RowGap), PlaceWidth, RowHeight);

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsInfinity(availableSize.Width) ? 800 : availableSize.Width;
        if (width != _width)
        {
            _width = width;
            Columns = MinPlaceWidth <= 0 ? 1 : Math.Max(1, (int)Math.Floor((width + ColumnGap + .01) / (MinPlaceWidth + ColumnGap)));
            PlaceWidth = Math.Max(0, (width - ColumnGap * (Columns - 1)) / Columns);
            RowHeight = PlaceHeight(PlaceWidth);
        }
        var place = new Size(PlaceWidth, RowHeight);
        foreach (var child in Children) child.Measure(place);
        var rows = (_count + Columns - 1) / Columns;
        return new(width, rows == 0 ? 0 : rows * (RowHeight + RowGap) - RowGap);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (var (index, place) in _places) place.Arrange(BoundsOf(index));
        foreach (var place in _free) place.Arrange(new(0, Parked, PlaceWidth, RowHeight));
        return finalSize;
    }

    private void Realize()
    {
        if (_viewport is not { } viewport || RowHeight <= 0 || !IsLoaded) return;
        var made = Range(viewport.Y - Reach, viewport.Y + viewport.Height + Reach);
        var visible = viewport.Height <= 0 ? (0, -1) : Range(viewport.Y, viewport.Y + viewport.Height);
        foreach (var (index, place) in _places.ToArray())
        {
            if (index < _count) continue;
            _places.Remove(index);
            _free.Push(place);
            place.Show(false);
        }
        // A panel out of sight and out of reach keeps what it has: it is likely to be scrolled back to.
        if (made.Last < made.First && _count > 0)
        {
            if (_visible == visible) return;
            _visible = visible;
            Report(force: false);
            return;
        }
        if (made == _range && _wanted.Count == 0 && _places.Count >= made.Last - made.First + 1)
        {
            if (_visible == visible) return;
            _visible = visible;
            Report(force: false);
            return;
        }
        (_range, _visible) = (made, visible);
        foreach (var (index, place) in _places.ToArray())
        {
            if (index >= made.First && index <= made.Last || index < _count && ReferenceEquals(place, _focused)) continue;
            _places.Remove(index);
            _free.Push(place);
        }
        _wanted.Clear();
        for (var index = made.First; index <= made.Last; index++)
            if (!_places.ContainsKey(index)) _wanted.Add(index);
        // What is on screen first, then what is nearest to it. Taken from the end.
        _wanted.Sort((a, b) => Distance(b).CompareTo(Distance(a)));
        Work(first: _places.Count == 0);
        Report(force: false);

        int Distance(int index) => index < visible.Item1 ? (visible.Item1 - index) * 2 + 1 : index > visible.Item2 ? (index - visible.Item2) * 2 : 0;
    }

    private (int First, int Last) Range(double top, double bottom)
    {
        if (_count == 0 || bottom <= 0) return (0, -1);
        var pitch = RowHeight + RowGap;
        var first = Math.Max(0, (int)Math.Floor(top / pitch)) * Columns;
        var last = Math.Min(_count - 1, ((int)Math.Floor(bottom / pitch) + 1) * Columns - 1);
        return first >= _count ? (0, -1) : (first, last);
    }

    /// <summary>Makes and binds places. The first screenful is made at once, with the page; anything after keeps to a frame's budget.</summary>
    private void Work(bool first)
    {
        var started = Stopwatch.GetTimestamp();
        var changed = _wanted.Count > 0;
        while (_wanted.Count > 0)
        {
            var index = _wanted[^1];
            var onScreen = index >= _visible.First && index <= _visible.Last;
            if (!(first && onScreen) && Stopwatch.GetElapsedTime(started).TotalMilliseconds > BudgetMs) break;
            _wanted.RemoveAt(_wanted.Count - 1);
            if (_places.ContainsKey(index)) continue;
            if (_free.TryPop(out var place)) place.Show(true);
            else
            {
                place = _create();
                Children.Add(place);
            }
            _places[index] = place;
            if (place is Control control) control.TabIndex = index;
            _bind(place, index);
        }
        if (_wanted.Count > 0) QueueWork();
        // Left over for now: out of the way of the keyboard and of a screen reader.
        else foreach (var place in _free) place.Show(false);
        if (changed || _free.Count > 0) InvalidateArrange();
    }

    private void QueueWork()
    {
        if (_workQueued) return;
        _workQueued = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            _workQueued = false;
            if (IsLoaded) Work(first: false);
        });
    }

    private (int, int, int, int) _reported = (-1, -1, -1, -1);

    private void Report(bool force)
    {
        var range = (_range.First, _range.Last, _visible.First, _visible.Last);
        if (!force && range == _reported || _range.Last < _range.First) return;
        _reported = range;
        RangeChanged?.Invoke(range.Item1, range.Item2, range.Item3, range.Item4);
    }

    private FrameworkElement? PlaceOf(DependencyObject? source)
    {
        for (; source != null && !ReferenceEquals(source, this); source = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(source))
            if (source is FrameworkElement place && ReferenceEquals(Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(place), this)) return place;
        return null;
    }
}
