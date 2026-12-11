namespace SiloPlayer.Core.Services;

/// <summary>
/// Launch arguments that a second copy of the app forwards before the first copy's window exists.
/// They are held until the window can take them and are then handed over in arrival order; after
/// that nothing is held.
/// </summary>
public sealed class EarlyActivations
{
    private readonly object _gate = new();
    private List<string>? _held = [];

    /// <summary>True when the argument was kept for later; false once the window takes arguments itself.</summary>
    public bool TryHold(string argument)
    {
        lock (_gate)
        {
            if (_held == null) return false;
            _held.Add(argument);
            return true;
        }
    }

    /// <summary>Returns what arrived early, oldest first, and stops holding.</summary>
    public IReadOnlyList<string> Release()
    {
        lock (_gate)
        {
            IReadOnlyList<string> held = _held ?? [];
            _held = null;
            return held;
        }
    }
}
