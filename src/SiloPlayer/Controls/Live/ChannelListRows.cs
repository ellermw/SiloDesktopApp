using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.Extensions.DependencyInjection;
using SiloPlayer.Core.Models.Tv;
using SiloPlayer.Core.Services.LiveTv;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using Windows.Foundation;
using Windows.System;

namespace SiloPlayer.Controls.Live;

/// <summary>
/// The rows of the player's channel list: a stretch of the lineup, of which only the rows near the view are made. Pages come and
/// go at both ends while the list is scrolled, so it keeps its own place (<see cref="ListScroller"/>): other rows and the place
/// to stand at among them are drawn in the same frame, and what is on screen does not move.
/// </summary>
internal sealed class ChannelListRows : UserControl
{
    // Rows made past the view, each way.
    private const int Past = 4;
    private const double Parked = -20_000;

    private readonly ChannelListLook _look;
    private readonly double _rowHeight;
    private readonly ListScroller _scroll = new();
    private readonly Strip _strip;
    private readonly Grid _view;
    private readonly RectangleGeometry _clip = new();
    private readonly TranslateTransform _move = new();
    private readonly ScrollBar _bar = new()
    {
        Orientation = Orientation.Vertical, IndicatorMode = ScrollingIndicatorMode.MouseIndicator, HorizontalAlignment = HorizontalAlignment.Right,
        IsTabStop = false, AllowFocusOnInteraction = false, Visibility = Visibility.Collapsed,
    };
    private Dictionary<int, ChannelListRowView> _drawn = [];
    private readonly Stack<ChannelListRowView> _free = [];
    private IReadOnlyList<TvOnNowItem> _rows = [];
    private int _active;
    private TimeSpan _lastFrame;
    private bool _running, _syncing, _dragged, _touching, _focusing;
    private int _press;
    // A row asked to take the focus that is not in the window yet.
    private (string Id, FocusState By)? _awaited;

    internal ChannelListRows(ChannelListLook look, double rowHeight)
    {
        _look = look;
        _rowHeight = rowHeight;
        _strip = new(this) { RenderTransform = _move };
        _view = new Grid { Background = LiveUi.Clear, Clip = _clip, Children = { _strip } };
        Content = new Grid { Children = { _view, _bar } };
        // It takes the focus itself only while the row that had it is replaced.
        (IsTabStop, UseSystemFocusVisuals) = (false, false);
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        _view.SizeChanged += (_, args) =>
        {
            _clip.Rect = new(0, 0, args.NewSize.Width, args.NewSize.Height);
            _scroll.Resize(args.NewSize.Height);
            Moved();
        };
        _view.PointerWheelChanged += OnWheel;
        AddHandler(PointerPressedEvent, new PointerEventHandler(OnPressed), true);
        AddHandler(PointerReleasedEvent, new PointerEventHandler(OnPointerEnded), true);
        AddHandler(PointerCanceledEvent, new PointerEventHandler((_, _) => { _touching = false; FinishPress(); }), true);
        AddHandler(PointerCaptureLostEvent, new PointerEventHandler(OnPointerEnded), true);
        AddHandler(ManipulationStartedEvent, new ManipulationStartedEventHandler(OnTouchStarted), true);
        AddHandler(ManipulationDeltaEvent, new ManipulationDeltaEventHandler(OnTouchMoved), true);
        AddHandler(ManipulationCompletedEvent, new ManipulationCompletedEventHandler(OnTouchEnded), true);
        _bar.ValueChanged += (_, args) =>
        {
            if (_syncing) return;
            _scroll.StandAt(args.NewValue);
            Moved();
        };
        LostFocus += (_, _) => { if (FocusState == FocusState.Unfocused) IsTabStop = false; };
        Unloaded += (_, _) =>
        {
            if (!IsLoaded) Rest();
        };
    }

    /// <summary>The list stands somewhere else, or has another height.</summary>
    internal event Action<double, double>? ViewMoved;
    /// <summary>A row took the focus, by a press or a tab.</summary>
    internal event Action<TvOnNowItem>? RowFocused;
    internal event Action<TvOnNowItem>? RowPressed;

    internal double Top => _scroll.Position;
    internal double ViewHeight => _scroll.Viewport;
    internal IEnumerable<ChannelListRowView> Drawn => _drawn.Values;
    /// <summary>The space at the end of the rows that the bar stands in.</summary>
    internal double EndRoom { set => _view.Padding = new(0, 0, value, 0); }

    internal bool HasFocus => _awaited != null || XamlRoot is { } root && IsWithin(FocusManager.GetFocusedElement(root) as DependencyObject, this);

    internal static bool IsWithin(DependencyObject? element, DependencyObject container)
    {
        for (; element != null; element = VisualTreeHelper.GetParent(element))
            if (ReferenceEquals(element, container)) return true;
        return false;
    }

    /// <summary>Puts these rows in and stands at <paramref name="top"/>, in one step.</summary>
    internal void Show(IReadOnlyList<TvOnNowItem> rows, double top)
    {
        var before = _rows;
        var places = new Dictionary<string, int>(rows.Count, StringComparer.Ordinal);
        for (var at = 0; at < rows.Count; at++) places[rows[at].Channel.Id] = at;
        // The same rows at another place: a page was put in before them, or let go.
        var first = (int)(_scroll.Position / _rowHeight);
        var same = first < before.Count && places.TryGetValue(before[first].Channel.Id, out var now)
            && Math.Abs((now - first) * _rowHeight - (top - _scroll.Position)) < 1;
        _rows = rows;
        var kept = new Dictionary<int, ChannelListRowView>();
        foreach (var row in _drawn.Values)
            if (row.Item is not { } item || !places.TryGetValue(item.Channel.Id, out var place) || !kept.TryAdd(place, row)) Free(row);
        _drawn = kept;
        _scroll.Replace(rows.Count * _rowHeight, top, same);
        Realize(all: true);
        Place();
    }

    internal void ScrollTo(double top)
    {
        _scroll.StandAt(top);
        Moved();
    }

    /// <summary>The list begins this much lower in the panel than it did: its rows stay where they are on the screen.</summary>
    internal void StartLower(double by)
    {
        if (_scroll.Position <= 0) return;
        _scroll.Resize(_view.ActualHeight);
        _scroll.StandAt(_scroll.Position + by);
        Moved();
    }

    /// <summary>The row that Tab stops at. It is made wherever the list stands, so the focus always has somewhere to be.</summary>
    internal void SetActive(int index)
    {
        if (_active != index)
        {
            _active = index;
            Realize(all: false);
        }
        foreach (var (place, row) in _drawn) row.TabStop = place == _active;
    }

    /// <summary>Everything drawn is said again: the time moved on, the width or the words changed.</summary>
    internal void Refresh()
    {
        foreach (var (place, row) in _drawn) row.Show(_rows[place], place);
    }

    internal void Tick()
    {
        foreach (var row in _drawn.Values) row.Tick();
    }

    /// <summary>Nobody sees the list any more: nothing moves and nothing is counted down.</summary>
    internal void Rest()
    {
        Run(false);
        foreach (var row in _drawn.Values) row.Rest();
    }

    /// <summary>The list takes the focus while the row that has it is replaced.</summary>
    internal void Hold()
    {
        IsTabStop = true;
        Focus(FocusState.Programmatic);
    }

    /// <summary>Focuses a row, as soon as it is in the window. The list does not move for it.</summary>
    internal void FocusRow(int index, FocusState by)
    {
        if (index < 0 || index >= _rows.Count) return;
        SetActive(index);
        _awaited = (_rows[index].Channel.Id, by);
        if (TryFocus()) return;
        LayoutUpdated -= OnLaidOut;
        LayoutUpdated += OnLaidOut;
    }

    private void OnLaidOut(object? sender, object args)
    {
        if (_awaited == null || TryFocus()) LayoutUpdated -= OnLaidOut;
    }

    private bool TryFocus()
    {
        if (_awaited is not { } wanted) return true;
        var row = _drawn.Values.FirstOrDefault(row => row.Item?.Channel.Id == wanted.Id);
        if (row == null)
        {
            // It went before it could take the focus: its list was replaced, which asks again.
            _awaited = null;
            return true;
        }
        if (!row.IsLoaded) return false;
        _focusing = true;
        try
        {
            row.TabStop = true;
            if (!row.Focus(wanted.By)) return false;
        }
        finally { _focusing = false; }
        _awaited = null;
        return true;
    }

    // ---- moving ----------------------------------------------------------------------------------------------------

    private void OnWheel(object sender, PointerRoutedEventArgs args)
    {
        var properties = args.GetCurrentPoint(this).Properties;
        if (properties.IsHorizontalMouseWheel || properties.MouseWheelDelta == 0 || (args.KeyModifiers & (VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift)) != 0) return;
        args.Handled = true;
        var by = -properties.MouseWheelDelta / 120d * ListScroller.NotchShare * _scroll.Viewport;
        // A touchpad has a movement of its own.
        if (args.Pointer.PointerDeviceType == PointerDeviceType.Mouse && SystemMotion.AnimationsEnabled)
        {
            if (_scroll.Follow(by)) Run(true);
            return;
        }
        _scroll.Drag(by);
        Moved();
    }

    private void OnPressed(object sender, PointerRoutedEventArgs args)
    {
        _press++;
        // A press on a list that glides stops it, and picks nothing.
        _dragged = args.Pointer.PointerDeviceType == PointerDeviceType.Touch && _scroll.IsMoving;
        if (_dragged) _scroll.Stop();
    }

    private void OnPointerEnded(object sender, PointerRoutedEventArgs args) => FinishPress();

    private void FinishPress()
    {
        // Let the release's own Click pass first. A later key or automation Invoke has no pointer press.
        if (!_dragged) return;
        var press = _press;
        DispatcherQueue.TryEnqueue(() => { if (_press == press && !_touching) _dragged = false; });
    }

    private void OnTouchStarted(object sender, ManipulationStartedRoutedEventArgs args)
    {
        if (args.PointerDeviceType != PointerDeviceType.Mouse) BeginTouch();
    }

    private void BeginTouch()
    {
        _touching = _dragged = true;
        _scroll.Stop();
    }

    private void OnTouchMoved(object sender, ManipulationDeltaRoutedEventArgs args)
    {
        if (!_touching) return;
        _scroll.Drag(-args.Delta.Translation.Y);
        Moved();
    }

    private void OnTouchEnded(object sender, ManipulationCompletedRoutedEventArgs args)
        => EndTouch(args.Velocities.Linear.Y);

    private void EndTouch(double velocity)
    {
        if (!_touching) return;
        _touching = false;
        FinishPress();
        if (!SystemMotion.AnimationsEnabled) return;
        // Pixels a millisecond.
        _scroll.Glide(-velocity * 1000);
        Run(_scroll.IsMoving);
    }

    private void Run(bool run)
    {
        if (_running == run) return;
        _running = run;
        _lastFrame = TimeSpan.Zero;
        if (run) CompositionTarget.Rendering += OnFrame;
        else CompositionTarget.Rendering -= OnFrame;
    }

    private void OnFrame(object? sender, object args)
    {
        var now = args is RenderingEventArgs frame ? frame.RenderingTime : TimeSpan.Zero;
        var passed = _lastFrame == TimeSpan.Zero ? 1 / 120d : (now - _lastFrame).TotalSeconds;
        _lastFrame = now;
        if (passed > 0 && _scroll.IsMoving)
        {
            _scroll.Advance(passed);
            Moved();
        }
        if (!_scroll.IsMoving) Run(false);
    }

    private void Moved()
    {
        Realize(all: false);
        Place();
        ViewMoved?.Invoke(_scroll.Position, _scroll.Viewport);
    }

    /// <summary>Stands the rows where the list is, on whole pixels of the screen, and the bar with them.</summary>
    private void Place()
    {
        var scale = XamlRoot?.RasterizationScale ?? 1;
        _move.Y = -Math.Round(_scroll.Position * scale) / scale;
        _syncing = true;
        try
        {
            (_bar.Maximum, _bar.ViewportSize, _bar.LargeChange, _bar.SmallChange) = (_scroll.End, _scroll.Viewport, Math.Max(1, _scroll.Viewport - _rowHeight), _rowHeight);
            _bar.Value = _scroll.Position;
            _bar.Show(_scroll.End > 0);
        }
        finally { _syncing = false; }
    }

    // ---- the rows made ---------------------------------------------------------------------------------------------

    private void Realize(bool all)
    {
        var height = _scroll.Viewport;
        var first = Math.Max(0, (int)Math.Floor(_scroll.Position / _rowHeight) - Past);
        var last = height <= 0 ? -1 : Math.Min(_rows.Count - 1, (int)Math.Ceiling((_scroll.Position + height) / _rowHeight) + Past - 1);
        bool Wanted(int place) => place < _rows.Count && (place >= first && place <= last || place == _active && height > 0);

        List<int>? gone = null;
        foreach (var place in _drawn.Keys)
            if (!Wanted(place)) (gone ??= []).Add(place);
        if (gone != null)
            foreach (var place in gone)
            {
                _drawn.Remove(place, out var row);
                Free(row!);
            }
        if (all) Refresh();
        var changed = all || gone != null;
        for (var place = first; place <= last; place++) changed |= Draw(place);
        if (_active >= 0 && Wanted(_active)) changed |= Draw(_active);
        // Left over: out of the way of the keyboard and of a screen reader.
        foreach (var row in _free) row.Show(false);
        if (changed) _strip.InvalidateArrange();
    }

    private bool Draw(int place)
    {
        if (_drawn.ContainsKey(place)) return false;
        if (_free.TryPop(out var row)) row.Show(true);
        else _strip.Children.Add(row = Make());
        _drawn[place] = row;
        row.TabStop = place == _active;
        row.Show(_rows[place], place);
        return true;
    }

    private ChannelListRowView Make()
    {
        var row = new ChannelListRowView(_look) { ManipulationMode = ManipulationModes.TranslateY };
        row.Click += (_, _) => { if (!_dragged && row.Item is { } item) RowPressed?.Invoke(item); };
        row.GotFocus += (_, _) =>
        {
            if (row.Item is not { } item) return;
            if (!_focusing)
            {
                _awaited = null;
                // Reached by Tab: it may be far from where the list stands.
                if (row.FocusState == FocusState.Keyboard) BringIntoView(item);
            }
            RowFocused?.Invoke(item);
        };
        row.Loaded += (_, _) => App.Services.GetService<AccessibilityService>()?.ApplySavedToNew(row);
        return row;
    }

    private void BringIntoView(TvOnNowItem item)
    {
        foreach (var (place, row) in _drawn)
        {
            if (!ReferenceEquals(row.Item, item)) continue;
            var top = place * _rowHeight;
            if (top < _scroll.Position) ScrollTo(top);
            else if (top + _rowHeight > _scroll.Position + _scroll.Viewport) ScrollTo(top + _rowHeight - _scroll.Viewport);
            return;
        }
    }

    private void Free(ChannelListRowView row)
    {
        // The keyboard stays in the list: from here it goes on to the row that Tab stops at.
        if (row.FocusState != FocusState.Unfocused) Hold();
        row.Rest();
        row.TabStop = false;
        _free.Push(row);
    }

    /// <summary>The rows at their places in the stretch held. It is moved as one; a scroll lays nothing out.</summary>
    private sealed class Strip(ChannelListRows owner) : Panel
    {
        private double _width;

        protected override Size MeasureOverride(Size availableSize)
        {
            _width = double.IsFinite(availableSize.Width) ? availableSize.Width : 640;
            var row = new Size(_width, owner._rowHeight);
            foreach (var child in Children) child.Measure(row);
            return new(_width, 0);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            foreach (var (place, row) in owner._drawn) row.Arrange(new(0, place * owner._rowHeight, _width, owner._rowHeight));
            foreach (var row in owner._free) row.Arrange(new(0, Parked, _width, owner._rowHeight));
            return finalSize;
        }
    }
}
