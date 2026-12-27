using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Controls;

/// <summary>A sized repeater slot or rail that builds its content on a later UI turn.</summary>
public sealed class SlicedContent : Grid
{
    [ThreadStatic] private static BuildQueue? s_queue;
    private Func<UIElement>? _build;
    private Action<UIElement>? _bind;
    private Func<bool>? _isCurrent;
    private Action<UIElement>? _whenBuilt;
    private bool _inViewport;
    private Border? _placeholder;
    internal UIElement? BuiltContent { get; private set; }

    public SlicedContent()
    {
        Loaded += (_, _) => Enqueue();
        Unloaded += (_, _) => { _inViewport = false; s_queue?.Remove(this); };
        EffectiveViewportChanged += (_, args) =>
        {
            var viewport = args.EffectiveViewport;
            _inViewport = viewport.Width > 0 && viewport.Height > 0 &&
                viewport.X < ActualWidth && viewport.X + viewport.Width > 0 &&
                viewport.Y < ActualHeight && viewport.Y + viewport.Height > 0;
            Enqueue();
        };
    }

    internal void Prepare(Func<UIElement> build, Func<bool> isCurrent, Action<UIElement>? bind = null)
    {
        Clear();
        _build = build;
        _bind = bind;
        _isCurrent = isCurrent;
        Enqueue();
    }

    internal void SetPosterPlaceholder(double artworkHeight, CornerRadius cornerRadius)
    {
        if (BuiltContent != null) return;
        if (_placeholder == null)
        {
            _placeholder = new Border
            {
                Background = (Brush)Application.Current.Resources["CardBackgroundBrush"],
                VerticalAlignment = VerticalAlignment.Top,
                IsHitTestVisible = false,
            };
            AutomationProperties.SetAccessibilityView(_placeholder, AccessibilityView.Raw);
            Children.Add(_placeholder);
        }
        _placeholder.Height = artworkHeight;
        _placeholder.CornerRadius = cornerRadius;
    }

    internal void WhenBuilt(Action<UIElement> action)
    {
        if (BuiltContent is { } content)
        {
            action(content);
            return;
        }
        _whenBuilt = action;
        Enqueue(next: true);
    }

    internal void Clear()
    {
        CancelBuild();
        _placeholder = null;
        BuiltContent = null;
        Children.Clear();
    }

    private void CancelBuild()
    {
        s_queue?.Remove(this);
        _build = null;
        _bind = null;
        _isCurrent = null;
        _whenBuilt = null;
    }

    private bool CanBuild => _build != null && IsLoaded && _isCurrent?.Invoke() == true;

    private void Enqueue(bool next = false)
    {
        if (_build != null && IsLoaded) (s_queue ??= new BuildQueue(DispatcherQueue)).Add(this, next);
    }

    // Page owners call this when previously paused slots can become current again.
    internal static void ResumePendingBuilds() => s_queue?.Schedule();

    private void Build()
    {
        if (!CanBuild || _build is not { } build) return;
        using var timing = LibraryPerformanceTrace.Measure("sliced-content", 4);
        var content = build();
        if (_bind is { } bind)
        {
            _bind = null;
            _build = () => { bind(content); return content; };
            s_queue!.Add(this, next: true);
            return;
        }
        _build = null;
        _isCurrent = null;
        if (_placeholder is { } placeholder) Children.Remove(placeholder);
        _placeholder = null;
        Children.Add(content);
        BuiltContent = content;
        // Replacing the placeholder need not change the slot's reserved size.
        Services.TextSizeWatch.Rebuilt(this, content);
        if (_whenBuilt is { } action)
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!ReferenceEquals(_whenBuilt, action)) return;
                _whenBuilt = null;
                if (IsLoaded && ReferenceEquals(BuiltContent, content)) action(content);
            });
    }

    private sealed class BuildQueue
    {
        private readonly DispatcherQueue _dispatcher;
        private readonly DispatcherQueueTimer _timer;
        private readonly List<SlicedContent> _pending = [];
        private bool _queued;

        internal BuildQueue(DispatcherQueue dispatcher)
        {
            _dispatcher = dispatcher;
            // Give native layout and input a turn between controls, even when the
            // preceding creation fit comfortably in its budget.
            _timer = dispatcher.CreateTimer();
            _timer.IsRepeating = false;
            _timer.Interval = TimeSpan.FromMilliseconds(8);
            _timer.Tick += (_, _) =>
            {
                if (_dispatcher.TryEnqueue(DispatcherQueuePriority.Low, BuildNext)) return;
                // Dispatcher shutdown: no further slices can be posted.
                _queued = false;
                _pending.Clear();
            };
        }

        internal void Add(SlicedContent content, bool next = false)
        {
            if (next)
            {
                _pending.Remove(content);
                _pending.Insert(0, content);
            }
            else if (!_pending.Contains(content)) _pending.Add(content);
            Schedule();
        }

        internal void Remove(SlicedContent content) => _pending.Remove(content);

        internal void Schedule()
        {
            if (_queued || _pending.Count == 0) return;
            _queued = true;
            _timer.Start();
        }

        private SlicedContent? FindNext()
        {
            SlicedContent? next = null;
            foreach (var content in _pending)
            {
                if (!content.CanBuild) continue;
                if (content._whenBuilt != null) return content;
                if (next == null || (content._inViewport && !next._inViewport)) next = content;
            }
            return next;
        }

        private void BuildNext()
        {
            SlicedContent? next = null;
            try
            {
                next = FindNext();
                if (next == null) return;
                _pending.Remove(next);
                next.Build();
            }
            catch (Exception ex) when (next != null)
            {
                next.CancelBuild();
                LocalLog.AppendException("ui_errors.txt", ex, "sliced-content-build");
            }
            finally
            {
                _queued = false;
                // If everything is paused, wait for a resume signal instead of polling.
                if (next != null) Schedule();
            }
        }
    }
}
