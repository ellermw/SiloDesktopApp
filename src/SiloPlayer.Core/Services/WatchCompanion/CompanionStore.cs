namespace SiloPlayer.Core.Services.WatchCompanion;

/// <summary>
/// One lock for the whole companion. A change and everything that follows from it happen together under the lock; requests,
/// cancellations and notifications run after it is released, so none of them can run half way through a change.
/// </summary>
internal sealed class CompanionStore
{
    private readonly object _gate = new();
    private List<Action> _effects = [];
    private bool _changing;

    /// <summary>Runs under the lock after each change. Returns whether what the viewer sees changed.</summary>
    public Func<bool>? Settle { get; set; }
    public event Action? Changed;

    public void Mutate(Action change)
    {
        List<Action> effects;
        bool changed;
        lock (_gate)
        {
            // Part of the change being made: that one settles.
            if (_changing) { change(); return; }
            _changing = true;
            try
            {
                change();
                changed = Settle?.Invoke() ?? true;
            }
            finally
            {
                _changing = false;
                effects = _effects;
                _effects = [];
            }
        }
        foreach (var effect in effects) effect();
        if (!changed) return;
        try { Changed?.Invoke(); }
        catch (Exception ex) { LocalLog.AppendLine("state_trace.txt", $"Watch Companion view update failed: {ex.GetType().Name}"); }
    }

    public T Read<T>(Func<T> read) { lock (_gate) return read(); }

    /// <summary>Runs <paramref name="effect"/> once the current change is complete and the lock is free.</summary>
    public void Defer(Action effect) => _effects.Add(effect);

    public void Cancel(CancellationTokenSource? source)
    {
        if (source != null) Defer(source.Cancel);
    }
}
