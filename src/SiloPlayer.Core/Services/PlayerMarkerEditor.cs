namespace SiloPlayer.Core.Services;

/// <summary>One marker's range in seconds of the file.</summary>
public readonly record struct MarkerSpan(double Start, double End);

/// <summary>What one press of Save sends: the changed kinds alone, for the file the draft was opened on. Null removes a kind.</summary>
public sealed class MarkerSave
{
    internal MarkerSave(long fileId, long opening, IReadOnlyDictionary<string, MarkerSpan?> ranges)
    {
        FileId = fileId; Opening = opening; Ranges = ranges;
    }

    public long FileId { get; }
    internal long Opening { get; }
    public IReadOnlyDictionary<string, MarkerSpan?> Ranges { get; }

    /// <summary>The body of <c>PUT /api/v2/markers/files/{file_id}</c>. A kind that is left out stays as the server has it.</summary>
    public Dictionary<string, object?> Body() => Ranges.ToDictionary(pair => pair.Key, pair => pair.Value is { } range
        ? (object?)new Dictionary<string, double> { ["start_seconds"] = range.Start, ["end_seconds"] = range.End } : null);
}

/// <summary>
/// The draft of the player's marker editor (official <c>useMarkerEditor</c>). It holds the four ranges of the file it was opened
/// on, applies the panel's and the seek bar's changes, and decides what a save sends. It belongs to one thread and does no I/O.
/// </summary>
public sealed class PlayerMarkerEditor
{
    /// <summary>The length of a marker that is set for the first time, until its other end is set too.</summary>
    public const double NewMarkerSpan = 60;
    /// <summary>The two ends stay this far apart, so a range never turns round.</summary>
    public const double MinimumGap = 0.5;

    private readonly Dictionary<string, MarkerSpan?> _draft = Empty();
    private Dictionary<string, MarkerSpan?> _original = Empty();
    private double _duration;

    public bool Editing { get; private set; }
    public long FileId { get; private set; }
    /// <summary>Counts the times the editor was opened or closed, so an answer finds out that its draft is gone.</summary>
    public long Opening { get; private set; }
    public string ActiveKind { get; private set; } = MarkerEditPlan.Kinds[0];
    public bool Saving { get; private set; }
    public string? Error { get; private set; }
    public bool Dirty => MarkerEditPlan.Kinds.Any(IsKindDirty);
    public MarkerSpan? this[string kind] => _draft[kind];

    /// <summary>The length of the file. A length that is not known yet leaves the last one.</summary>
    public double Duration
    {
        get => _duration;
        set { if (double.IsFinite(value) && value > 0) _duration = value; }
    }

    public void Begin(long fileId, double duration, Func<string, MarkerSpan?> saved)
    {
        ArgumentNullException.ThrowIfNull(saved);
        Opening++;
        FileId = fileId;
        _duration = 0;
        Duration = duration;
        foreach (var kind in MarkerEditPlan.Kinds) _draft[kind] = saved(kind);
        _original = new(_draft);
        ActiveKind = MarkerEditPlan.Kinds.FirstOrDefault(kind => _draft[kind] != null) ?? MarkerEditPlan.Kinds[0];
        Error = null;
        Editing = true;
    }

    public void Cancel()
    {
        Opening++;
        Editing = false;
        Error = null;
    }

    public void Select(string kind)
    {
        if (_draft.ContainsKey(kind)) ActiveKind = kind;
    }

    public void SetEdge(string kind, bool start, double seconds)
    {
        if (!Editing || !_draft.TryGetValue(kind, out var existing) || !double.IsFinite(seconds)) return;
        if (_duration <= 0) return;
        var gap = Math.Min(MinimumGap, _duration);
        var at = Math.Clamp(seconds, 0, _duration);
        MarkerSpan next;
        if (existing is not { } range)
        {
            next = start ? new(at, at + NewMarkerSpan) : new(at - NewMarkerSpan, at);
        }
        else next = start ? range with { Start = Math.Min(at, range.End - gap) } : range with { End = Math.Max(at, range.Start + gap) };
        var first = Math.Clamp(next.Start, 0, _duration - gap);
        var last = Math.Min(_duration, Math.Max(next.End, first + gap));
        if (!(last > first)) return;
        _draft[kind] = new(first, last);
        ActiveKind = kind;
        Error = null;
    }

    public void Clear(string kind) => Put(kind, null);

    /// <summary>Gives a kind its last saved range.</summary>
    public void Reset(string kind) => Put(kind, _original.GetValueOrDefault(kind));

    public void ResetAll()
    {
        foreach (var kind in MarkerEditPlan.Kinds) Put(kind, _original[kind]);
    }

    private void Put(string kind, MarkerSpan? range)
    {
        if (!Editing || !_draft.ContainsKey(kind)) return;
        _draft[kind] = range;
        Error = null;
    }

    public bool IsKindDirty(string kind) => _draft[kind] != _original[kind];

    /// <summary>Starts a save if the draft has valid changes and no save is under way.</summary>
    public MarkerSave? BeginSave()
    {
        if (!Editing || Saving) return null;
        var changed = MarkerEditPlan.Kinds.Where(IsKindDirty).ToDictionary(kind => kind, kind => _draft[kind]);
        if (changed.Count == 0) { Cancel(); return null; }
        // The duration may have changed since the last edit. Never submit an invalid range.
        if (changed.Values.Any(value => value is { } span && !(span.Start >= 0 && span.End > span.Start && span.End <= Duration)))
        {
            Error = Localization.AppStrings.Get("web.markers.saveFailed", fallback: "Failed to save markers");
            return null;
        }
        Saving = true;
        Error = null;
        return new(FileId, Opening, changed);
    }

    /// <summary>Release a pending save without applying a result from a retired owner.</summary>
    public void AbandonSave() => Saving = false;

    /// <summary>Advance the saved baseline, closing only if the submitted draft has no further changes.</summary>
    public void CompleteSave(MarkerSave save)
    {
        Saving = false;
        if (!Editing || save.FileId != FileId) return;
        var sameOpening = save.Opening == Opening;
        foreach (var (kind, range) in save.Ranges)
        {
            // Only a reopened draft inherits untouched ranges. In the original draft even a reset is a new edit.
            if (!sameOpening && _draft[kind] == _original[kind]) _draft[kind] = range;
            _original[kind] = range;
        }
        if (sameOpening && !Dirty) Cancel();
    }

    /// <summary>The save failed. An editor on the same file says so, also one opened since; on another file it would be about the wrong one.</summary>
    public void FailSave(MarkerSave save, string message)
    {
        Saving = false;
        if (Editing && save.FileId == FileId) Error = message;
    }

    private static Dictionary<string, MarkerSpan?> Empty() => MarkerEditPlan.Kinds.ToDictionary(kind => kind, _ => (MarkerSpan?)null);
}
