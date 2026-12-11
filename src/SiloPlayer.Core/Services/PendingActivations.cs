namespace SiloPlayer.Core.Services;

/// <summary>Queues launch arguments on the window's dispatcher until they can be handled.</summary>
public sealed class PendingActivations
{
    private readonly Queue<string> _arguments = new();

    public bool HasPending => _arguments.Count != 0;

    public void Enqueue(string argument) => _arguments.Enqueue(argument);

    /// <summary>Drains in arrival order, stopping at the first argument that is not ready.</summary>
    /// <returns>True if at least one argument was handled.</returns>
    public bool DrainReady(Func<string, bool> isReady, Func<string, bool> handle)
    {
        var handled = false;
        while (_arguments.TryPeek(out var argument) && isReady(argument))
            handled |= handle(_arguments.Dequeue());
        return handled;
    }
}
