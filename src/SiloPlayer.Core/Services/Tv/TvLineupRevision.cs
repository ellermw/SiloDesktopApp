namespace SiloPlayer.Core.Services.Tv;

/// <summary>Taken as a read starts: what its answer's revision is judged by.</summary>
public readonly record struct TvLineupTicket(long Generation);

public enum TvRevisionVerdict
{
    /// <summary>The revision held, or the first one ever heard (a baseline, not a change).</summary>
    Current,
    /// <summary>Another one, from a read that started after the last change: the server moved, and it is held now.</summary>
    Newer,
    /// <summary>Another one, from a read that started before the last change: older news. The read is made again.</summary>
    Older,
}

/// <summary>
/// The lineup revision one profile's answers follow, and the one rule every TV read is judged by (WebUI
/// <c>hooks/queries/tvRevision.ts</c>). A revision is opaque: two can be told apart, not ordered, so "newer" comes
/// from the order things happen in. A generation counts the changes; a read takes a ticket (the generation) when it
/// starts. Two servers that briefly disagree are followed in the order their answers arrive: an answer can move the
/// revision once, and only a read started after that move can move it again, so it settles when they agree.
/// Safe from any thread. <see cref="Changed"/> is raised on the raising thread, outside the lock.
/// </summary>
public sealed class TvLineupRevision
{
    /// <summary>What answers are kept under until the revision first changes.</summary>
    public const string FirstKey = "?";

    private readonly object _gate = new();
    private string? _revision;
    private long _generation;

    /// <summary>The revision held; null before one was heard.</summary>
    public string? Current { get { lock (_gate) return _revision; } }

    /// <summary>
    /// What an answer is kept under: <see cref="FirstKey"/> until the revision first changes (what was read before that
    /// is of the first one heard, whenever it was heard), then the revision. Hearing the first moves no key, so a read
    /// on its way is not left behind for a second one.
    /// </summary>
    public string Key { get { lock (_gate) return KeyLocked; } }

    private string KeyLocked => _generation == 0 || _revision == null ? FirstKey : _revision;

    /// <summary>The <see cref="Key"/> changed.</summary>
    public event Action? Changed;

    public TvLineupTicket TakeTicket() { lock (_gate) return new(_generation); }

    /// <summary>Judges the revision a read answered with. A newer one becomes the current one.</summary>
    public TvRevisionVerdict Judge(TvLineupTicket ticket, string revision)
    {
        lock (_gate)
        {
            if (_revision == revision) return TvRevisionVerdict.Current;
            if (_revision == null)
            {
                _revision = revision;
                return TvRevisionVerdict.Current;
            }
            if (ticket.Generation != _generation) return TvRevisionVerdict.Older;
            _revision = revision;
            _generation++;
        }
        Changed?.Invoke();
        return TvRevisionVerdict.Newer;
    }

    /// <summary>A revision the server said outright (an event): taken as it comes.</summary>
    public void Push(string revision)
    {
        lock (_gate)
        {
            if (_revision == revision) return;
            var first = _revision == null;
            _revision = revision;
            if (first) return;
            _generation++;
        }
        Changed?.Invoke();
    }

    /// <summary>
    /// The key an answer of <paramref name="revision"/> read on <paramref name="ticket"/> is kept under once judged, without
    /// judging it; null for older news, which is kept under none. An answer can so be put where a view will look for it
    /// before the view hears of a new lineup.
    /// </summary>
    public string? KeyAfter(TvLineupTicket ticket, string revision)
    {
        lock (_gate)
        {
            if (_revision == revision || _revision == null) return _generation == 0 ? FirstKey : revision;
            return ticket.Generation == _generation ? revision : null;
        }
    }
}

/// <summary>Every answer of a read was older news: the lineup kept moving while it was out. The viewer retries.</summary>
public sealed class TvLineupStaleException() : Exception("The lineup kept changing while it was read.");

/// <summary>The lineup changed between the pages of one read.</summary>
public sealed class TvLineupMovedException() : Exception("The lineup changed while a list was read.");
