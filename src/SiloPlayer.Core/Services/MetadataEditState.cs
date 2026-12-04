using SiloPlayer.Core.Models.Catalog;
using System.Text.Json;

namespace SiloPlayer.Core.Services;

public sealed class MetadataEditState
{
    public Dictionary<string, object?> Fields { get; } = [];
    private readonly Dictionary<string, object?> _original;
    private readonly Dictionary<int, bool> _overrides = [];
    private readonly HashSet<int> _suppressAutoLock = [];
    public IReadOnlyDictionary<string, int> FieldLockMap { get; }
    private static readonly IReadOnlyDictionary<string, int> SeasonLockMap = new Dictionary<string, int> { ["title"] = 0, ["overview"] = 1, ["air_date"] = 13 };
    private static readonly IReadOnlyDictionary<string, int> EpisodeLockMap = new Dictionary<string, int> { ["title"] = 0, ["overview"] = 1, ["air_date"] = 13, ["runtime"] = 7 };
    public static readonly IReadOnlyDictionary<string, int> LockMap = new Dictionary<string, int>
    {
        ["title"]=0,["sort_title"]=0,["original_title"]=0,["tagline"]=1,["overview"]=1,
        ["genres"]=2,["studios"]=3,["networks"]=3,["countries"]=8,["runtime"]=7,["content_rating"]=9,
        ["rating_imdb"]=6,["rating_tmdb"]=6,["rating_rt_critic"]=6,["rating_rt_audience"]=6,
        ["air_time"]=11,["air_timezone"]=11,["year"]=13,["release_date"]=13,["first_air_date"]=13,["last_air_date"]=13,
    };
    public MetadataEditState(MediaItemDetail item)
    {
        FieldLockMap = item.Type switch { "movie" or "series" or "audiobook" => LockMap, "season" => SeasonLockMap, "episode" => EpisodeLockMap, _ => new Dictionary<string, int>() };
        var serialized = JsonSerializer.SerializeToElement(item, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower });
        foreach (var key in new[] { "title","sort_title","original_title","overview","tagline","content_rating","year","runtime","genres","studios","networks","countries","release_date","first_air_date","last_air_date","air_time","air_timezone","air_date","rating_imdb","rating_tmdb","rating_rt_critic","rating_rt_audience","imdb_id","tmdb_id","tvdb_id","season_number","episode_number" })
        {
            var value = serialized.GetProperty(key);
            Fields[key] = value.ValueKind switch
            {
                JsonValueKind.String => value.GetString() ?? "",
                JsonValueKind.Number => value.GetDouble(),
                JsonValueKind.Array => value.EnumerateArray().Select(v => v.GetString()!).ToArray(),
                _ => key.StartsWith("rating_") || key.EndsWith("_number") ? null : "",
            };
        }
        _original = new Dictionary<string, object?>(Fields);
    }
    public void Set(string key, object? value)
    {
        if (!ValuesEqual(Fields.GetValueOrDefault(key), value) && FieldLockMap.TryGetValue(key, out var field))
        {
            // A new field edit re-enables auto-locking, even after a manual unlock.
            _suppressAutoLock.Remove(field);
            if (_overrides.TryGetValue(field, out var locked) && !locked) _overrides.Remove(field);
        }
        Fields[key] = value;
    }
    /// <summary>Let a write's refetch show through without discarding this opening's edits.</summary>
    public void Rebase(MediaItemDetail item)
    {
        var fresh = new MetadataEditState(item);
        foreach (var (key, value) in fresh.Fields)
        {
            if (ValuesEqual(Fields[key], _original[key])) Fields[key] = value;
            _original[key] = value;
        }
        // A confirmed snapshot that already matches a manual toggle settles it.
        // Dirty fields still derive their automatic locks independently.
        foreach (var (field, locked) in _overrides.ToArray())
            if (item.LockedFields.Contains(field) == locked) _overrides.Remove(field);
    }
    public void SetLock(int field, bool locked, IReadOnlyCollection<int>? baseline = null)
    {
        if (!FieldLockMap.Values.Contains(field) && !(field == 10 && FieldLockMap.Count > 0)) return;
        // Restoring the displayed baseline isn't a change to replay on a fresh lock set.
        if (baseline != null && baseline.Contains(field) == locked) _overrides.Remove(field);
        else _overrides[field] = locked;
        // Turning off an automatic lock may leave the baseline itself unchanged.
        if (locked) _suppressAutoLock.Remove(field); else _suppressAutoLock.Add(field);
    }

    public void AcceptChanges()
    {
        foreach (var (key, value) in Fields) _original[key] = value;
        _overrides.Clear();
        _suppressAutoLock.Clear();
    }

    public void DiscardChanges()
    {
        foreach (var (key, value) in _original) Fields[key] = value;
        _overrides.Clear();
        _suppressAutoLock.Clear();
    }

    public bool HasChanges(IReadOnlyCollection<int> currentLocks)
        => Fields.Any(field => !ValuesEqual(field.Value, _original[field.Key]))
            || _overrides.Any(field => currentLocks.Contains(field.Key) != field.Value);

    private static bool ValuesEqual(object? first, object? second)
        => first is string[] left && second is string[] right ? left.SequenceEqual(right) : Equals(first, second);
    public Dictionary<int, bool> CaptureLockEdits()
    {
        var edits = new Dictionary<int, bool>(_overrides);
        foreach (var (key, value) in Fields)
            if (FieldLockMap.TryGetValue(key, out var field) && !_suppressAutoLock.Contains(field) && !ValuesEqual(value, _original[key]))
                edits.TryAdd(field, true);
        return edits;
    }
    public HashSet<int> EffectiveLocks(IReadOnlyCollection<int> currentLocks) => ApplyLockEdits(currentLocks, CaptureLockEdits());

    public static HashSet<int> ApplyLockEdits(IReadOnlyCollection<int> currentLocks, IReadOnlyDictionary<int, bool> edits)
    {
        // locked_fields replaces the full server set, including locks this editor cannot change.
        var locks = currentLocks.ToHashSet();
        foreach (var (field, locked) in edits) { if (locked) locks.Add(field); else locks.Remove(field); }
        return locks;
    }
    public Dictionary<string, object?> Changes(IReadOnlyCollection<int> currentLocks)
    {
        var result = new Dictionary<string, object?>();
        foreach (var (key, value) in Fields)
        {
            if (ValuesEqual(value, _original[key])) continue;
            result[key] = key is "release_date" or "first_air_date" or "last_air_date" or "air_time" or "air_date" && value is "" ? null : value;
        }
        var locks = EffectiveLocks(currentLocks).Order().ToArray();
        if (FieldLockMap.Count > 0 && !locks.SequenceEqual(currentLocks.Order())) result["locked_fields"] = locks;
        return result;
    }
}
