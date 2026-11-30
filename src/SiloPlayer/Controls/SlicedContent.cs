using Microsoft.UI.Dispatching;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Controls;

/// <summary>A sized repeater slot or rail that builds its content on a later UI turn.</summary>
public sealed class SlicedContent : Grid
{
    [ThreadStatic] private static BuildQueue? s_queue;
    private Func<UIElement>? _build;
    private Action<UIElement>? _bind;
    private Func<bool>? _isCurrent;
    private bool _inViewport;

    public SlicedContent()
    {
        Loaded += (_, _) => Enqueue();
        Unloaded += (_, _) => s_queue?.Remove(this);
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

    internal void Clear()
    {
        s_queue?.Remove(this);
        _build = null;
        _bind = null;
        _isCurrent = null;
        Children.Clear();
    }

    private bool CanBuild => _build != null && IsLoaded && _isCurrent?.Invoke() == true;

    private void Enqueue()
    {
        if (CanBuild) (s_queue ??= new BuildQueue(DispatcherQueue)).Add(this);
    }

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
        Children.Add(content);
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
                if (!_dispatcher.TryEnqueue(DispatcherQueuePriority.Low, BuildNext)) _queued = false;
            };
        }

        internal void Add(SlicedContent content, bool next = false)
        {
            if (next) _pending.Insert(0, content);
            else if (!_pending.Contains(content)) _pending.Add(content);
            Schedule();
        }

        internal void Remove(SlicedContent content) => _pending.Remove(content);

        private void Schedule()
        {
            if (_queued || _pending.Count == 0) return;
            _queued = true;
            _timer.Start();
        }

        private void BuildNext()
        {
            _pending.RemoveAll(content => !content.CanBuild);
            if (_pending.Count != 0)
            {
                var next = _pending.Find(content => content._inViewport) ?? _pending[0];
                _pending.Remove(next);
                next.Build();
            }
            _queued = false;
            Schedule();
        }
    }
}
