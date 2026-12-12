using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Views.Admin;

/// <summary>Updates the mounted live position labels and bars on one page.</summary>
internal sealed class AdminLivePositionClock
{
    private readonly TimeProvider _time;
    private readonly Func<bool> _isActive;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Dictionary<FrameworkElement, Action<DateTimeOffset>> _updates = [];

    public AdminLivePositionClock(TimeProvider time, Func<bool> isActive)
    {
        _time = time;
        _isActive = isActive;
        _timer.Tick += (_, _) => Tick();
    }

    public void Bind(FrameworkElement view, double position, double? duration, bool paused, string? observedAt, Action<double> update)
    {
        if (AdminActivityPresentation.GetLivePositionObservation(paused, observedAt) is not { } at)
        {
            update(position);
            return;
        }

        double? last = null;
        void Update(DateTimeOffset now)
        {
            var next = AdminActivityPresentation.EstimateLivePosition(position, duration, at, now);
            if (last == next) return;
            last = next;
            update(next);
        }
        view.Loaded += (_, _) =>
        {
            _updates[view] = Update;
            Update(_time.GetUtcNow());
            Resume();
        };
        view.Unloaded += (_, _) =>
        {
            _updates.Remove(view);
            if (_updates.Count == 0) Stop();
        };
        Update(_time.GetUtcNow());
    }

    public void Resume()
    {
        if (_updates.Count > 0 && _isActive() && !_timer.IsEnabled) _timer.Start();
    }

    public void Stop() => _timer.Stop();

    private void Tick()
    {
        if (!_isActive() || _updates.Count == 0)
        {
            Stop();
            return;
        }
        var now = _time.GetUtcNow();
        foreach (var update in _updates.Values) update(now);
    }
}
