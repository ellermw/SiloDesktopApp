using SiloPlayer.Core.Models.Catalog;
using System.Text.Json;

namespace SiloPlayer.Core.Services;

public sealed class MetadataEditState
{
    public Dictionary<string, object?> Fields { get; } = [];
    private readonly Dictionary<string, object?> _original;
    private readonly Dictionary<int, bool> _overrides = [];
    private HashSet<int> _storedLocks;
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
        _storedLocks = [.. item.LockedFields];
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
        // Official #5820: only a curator's movie or series detail carries custom tags; without them nothing is shown or sent.
        if (item.CustomTags is { } customTags) Fields["custom_tags"] = customTags.ToArray();
        _original = new Dictionary<string, object?>(Fields);
    }
    public void Set(string key, object? value)
    {
        if (key == "custom_tags" && !_original.ContainsKey(key)) return;
        Fields[key] = value;
        if (FieldLockMap.TryGetValue(key, out var field)) _overrides[field] = true;
    }
    /// <summary>Let a write's refetch show through without discarding this opening's edits.</summary>
    public void Rebase(MediaItemDetail item)
    {
        var fresh = new MetadataEditState(item);
        RebaseLocks(fresh._storedLocks);
        if (item.CustomTags == null)
        {
            Fields.Remove("custom_tags");
            _original.Remove("custom_tags");
        }
        foreach (var (key, value) in fresh.Fields)
        {
            // A member this opening did not carry stays out: its field was never built.
            if (!Fields.ContainsKey(key)) continue;
            if (ValuesEqual(Fields[key], _original[key])) Fields[key] = value;
            _original[key] = value;
        }
    }
    public void RebaseLocks(IReadOnlyCollection<int> locks)
    {
        // A reverted toggle belongs to the old baseline, not to the incoming detail.
        foreach (var (field, locked) in _overrides.ToArray())
            if (_storedLocks.Contains(field) == locked && !(locked && Edited(field))) _overrides.Remove(field);
        _storedLocks = [.. locks];
    }

    private bool Edited(int field) => FieldLockMap.Any(entry => entry.Value == field
        && Fields.TryGetValue(entry.Key, out var value) && !ValuesEqual(value, _original[entry.Key]));

    public void SetLock(int field, bool locked)
    {
        if (FieldLockMap.Values.Contains(field) || field == 10 && FieldLockMap.Count > 0) _overrides[field] = locked;
    }

    public void AcceptChanges()
    {
        foreach (var (key, value) in Fields) _original[key] = value;
        _storedLocks = EffectiveLocks(_storedLocks);
        _overrides.Clear();
    }

    public void DiscardChanges()
    {
        foreach (var (key, value) in _original) Fields[key] = value;
        _overrides.Clear();
    }

    public bool HasChanges(IReadOnlyCollection<int> currentLocks)
        => Fields.Any(field => !ValuesEqual(field.Value, _original[field.Key]))
            || _overrides.Any(field => currentLocks.Contains(field.Key) != field.Value);

    private static bool ValuesEqual(object? first, object? second)
        => first is string[] left && second is string[] right ? left.SequenceEqual(right) : Equals(first, second);
    public HashSet<int> EffectiveLocks(IReadOnlyCollection<int> currentLocks)
    {
        // locked_fields replaces the full server set, including locks this editor cannot change.
        var locks = currentLocks.ToHashSet();
        foreach (var (field, locked) in _overrides) { if (locked) locks.Add(field); else locks.Remove(field); }
        return locks;
    }

    /// <summary>
    /// What a save does to the locks: sets those shown locked that are not stored, or whose value it changes, and clears the stored ones shown unlocked. A
    /// lock put back to what is stored is no change, so it does not undo what someone else has done since.
    /// </summary>
    /// <param name="shownLocks">The item's locks as this editor last read them.</param>
    public MetadataLockChange LockChange(IReadOnlyCollection<int> shownLocks)
    {
        return FieldLockMap.Count == 0 ? MetadataLockChange.None : new(
            [.. _overrides.Where(entry => entry.Value && (!shownLocks.Contains(entry.Key) || Edited(entry.Key))).Select(entry => entry.Key).Order()],
            [.. _overrides.Where(entry => !entry.Value && shownLocks.Contains(entry.Key)).Select(entry => entry.Key).Order()]);
    }

    /// <summary>The edited values alone, as a save sends them beside <see cref="LockChange"/>.</summary>
    public Dictionary<string, object?> ValueChanges()
    {
        var result = new Dictionary<string, object?>();
        foreach (var (key, value) in Fields)
        {
            if (ValuesEqual(value, _original[key])) continue;
            result[key] = key is "release_date" or "first_air_date" or "last_air_date" or "air_time" or "air_date" && value is "" ? null : value;
        }
        return result;
    }

    /// <summary>The edited values and the full list of locks they lead to: what a save comes to, whatever way it is sent.</summary>
    public Dictionary<string, object?> Changes(IReadOnlyCollection<int> currentLocks)
    {
        var result = ValueChanges();
        var locks = EffectiveLocks(currentLocks).Order().ToArray();
        if (FieldLockMap.Count > 0 && !locks.SequenceEqual(currentLocks.Order())) result["locked_fields"] = locks;
        return result;
    }
}
