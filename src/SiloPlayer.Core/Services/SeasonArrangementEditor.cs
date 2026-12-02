using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;

namespace SiloPlayer.Core.Services;

/// <summary>A draft owns ordering and authored metadata; provider metadata belongs to a season number.</summary>
public sealed class SeasonArrangementEditor
{
    private readonly List<ArrangedSeason> _seasons;
    private readonly Dictionary<string, CustomSeasonEpisode> _episodes;
    private readonly Dictionary<long, CustomSeason> _providerSeasons;
    private readonly HashSet<string> _selected = new(StringComparer.Ordinal);
    private readonly bool _fresh;
    private IReadOnlyList<string> _specials;

    public SeasonArrangementEditor(ApiResponse<AdminCustomSeasons> source, bool fresh)
    {
        var data = source.Body;
        var (seasons, specials) = ArrangeSeasons.ArrangedOf(data);
        _seasons = seasons.ToList();
        _specials = specials;
        _episodes = data.Seasons.SelectMany(season => season.Episodes).ToDictionary(episode => episode.Key, StringComparer.Ordinal);
        _providerSeasons = data.Seasons
            .Where(season => season.ProviderTitle.Length > 0 || season.ProviderOverview.Length > 0 ||
                season.ProviderPosterUrl is { Length: > 0 })
            .ToDictionary(season => season.Number);
        _fresh = fresh || !data.Saved;
        Basis = data.Choice with { Layout = "custom" };
        Provider = data.StructureProvider;
        ETag = source.ETag;
        Active = _seasons.FirstOrDefault()?.Id ?? ArrangeSeasons.Specials;
    }

    public const string NewSeason = "new";
    public EpisodeOrderChoice Basis { get; }
    public string Provider { get; }
    public string? ETag { get; private set; }
    public EpisodeOrderSaveOutcome? Notice { get; private set; }
    public bool Edited { get; private set; }
    public bool CanSave => (_fresh || Edited) && ETag is { Length: > 0 };
    public string Active { get; private set; }
    public IReadOnlyList<ArrangedSeason> Seasons => _seasons;
    public IReadOnlyList<string> Specials => _specials;
    public IReadOnlySet<string> Selected => _selected;
    public IReadOnlyList<string> ActiveEpisodes => Active == ArrangeSeasons.Specials ? _specials : _seasons[Index(Active)].EpisodeKeys;
    public int EpisodeCount => _seasons.Sum(season => season.EpisodeKeys.Count);
    public int Number(string id) => id == ArrangeSeasons.Specials ? 0 : Index(id) + 1;
    public CustomSeasonEpisode Episode(string key) => _episodes[key];
    public CustomSeason? ProviderSeason(long number) => _providerSeasons.GetValueOrDefault(number);
    public ArrangedSeason? Season(string id) => _seasons.Find(season => season.Id == id);

    public string Label(string id) => id == ArrangeSeasons.Specials ? ArrangeSeasons.SeasonLabel(0)
        : ArrangeSeasons.SeasonLabel(Number(id), DisplayTitle(id));

    public string DisplayTitle(string id)
    {
        var index = Index(id);
        if (index < 0) return "";
        var title = _seasons[index].Title;
        return title.Length > 0 ? title : ProviderSeason(index + 1)?.ProviderTitle ?? "";
    }

    public bool Activate(string id)
    {
        if (id != ArrangeSeasons.Specials && Index(id) < 0) return false;
        Active = id;
        _selected.Clear();
        return true;
    }

    public string Add() => Insert(_seasons.Count, []);

    public void Rename(string id, string name)
        => EditDetails(id, season => season with { Title = name.Trim() });

    public bool SetOverview(string id, string description)
    {
        var text = description.Trim();
        var inherited = ProviderSeason(Number(id))?.ProviderOverview.Trim().ReplaceLineEndings("\n");
        return EditDetails(id, season => season with { Overview = text.ReplaceLineEndings("\n") == inherited ? "" : text });
    }

    public bool SetPoster(string id, CustomSeasonPosterUploaded? poster)
        => EditDetails(id, season => season with { Poster = poster });

    private bool EditDetails(string id, Func<ArrangedSeason, ArrangedSeason> edit)
    {
        var index = Index(id);
        if (index < 0) return false;
        var current = _seasons[index];
        var next = edit(current);
        if (next == current) return false;
        _seasons[index] = next;
        Edited = true;
        return true;
    }

    public string? Heir(string id)
    {
        var index = Index(id);
        if (index < 0 || _seasons.Count <= 1) return null;
        return _seasons[index > 0 ? index - 1 : index + 1].Id;
    }

    public bool Delete(string id)
    {
        var heir = Heir(id);
        if (heir == null) return false;
        var index = Index(id);
        var keys = _seasons[index].EpisodeKeys;
        var other = _seasons[Index(heir)].EpisodeKeys;
        SetKeys(heir, index > 0 ? [.. other, .. keys] : [.. keys, .. other]);
        _seasons.RemoveAt(index);
        if (Active == id) Activate(heir);
        Edited = true;
        return true;
    }

    public string? SplitAt(string key)
    {
        var index = Index(Active);
        if (index < 0) return null;
        var keys = _seasons[index].EpisodeKeys.ToArray();
        var offset = Array.IndexOf(keys, key);
        if (offset <= 0) return null;
        SetKeys(Active, keys[..offset]);
        return Insert(index + 1, keys[offset..]);
    }

    public void SetSelected(string key, bool selected, bool range = false)
    {
        var keys = ActiveEpisodes;
        if (!keys.Contains(key)) return;
        if (range && _selected.Count > 0)
        {
            var ordered = keys.ToArray();
            var anchor = Array.FindIndex(ordered, _selected.Contains);
            var end = Array.IndexOf(ordered, key);
            _selected.UnionWith(ordered[Math.Min(anchor, end)..(Math.Max(anchor, end) + 1)]);
        }
        else if (selected) _selected.Add(key);
        else _selected.Remove(key);
    }

    public void Clear() => _selected.Clear();

    public (int Count, string Target)? MoveSelected(string target)
    {
        if (target == Active || target != NewSeason && target != ArrangeSeasons.Specials && Index(target) < 0) return null;
        var keys = ActiveEpisodes.Where(_selected.Contains).ToArray();
        if (keys.Length == 0) return null;
        return MoveEpisodes(keys, target);
    }

    public bool ReorderSeason(string id, string target)
    {
        var from = Index(id);
        var to = Index(target);
        if (from < 0 || to < 0 || from == to) return false;
        Reorder(_seasons, from, to);
        Edited = true;
        return true;
    }

    public bool ReorderEpisode(string key, string target)
    {
        var keys = ActiveEpisodes.ToList();
        var from = keys.IndexOf(key);
        var to = keys.IndexOf(target);
        if (from < 0 || to < 0 || from == to) return false;
        Reorder(keys, from, to);
        SetKeys(Active, keys);
        Edited = true;
        return true;
    }

    public (int Count, string Target)? DropEpisodeOnSeason(string key, string target)
    {
        if (target == Active || target != ArrangeSeasons.Specials && Index(target) < 0 ||
            !ActiveEpisodes.Contains(key)) return null;
        var keys = _selected.Contains(key) ? ActiveEpisodes.Where(_selected.Contains).ToArray() : [key];
        return MoveEpisodes(keys, target);
    }

    private (int Count, string Target) MoveEpisodes(string[] keys, string target)
    {
        SetKeys(Active, ArrangeSeasons.WithoutKeys(ActiveEpisodes, keys.ToHashSet(StringComparer.Ordinal)));
        _selected.Clear();
        if (target == NewSeason)
            target = Insert(Active == ArrangeSeasons.Specials ? _seasons.Count : Index(Active) + 1, keys);
        else
        {
            var existing = target == ArrangeSeasons.Specials ? _specials : _seasons[Index(target)].EpisodeKeys;
            SetKeys(target, [.. existing, .. keys]);
        }
        Edited = true;
        return (keys.Length, target);
    }

    private static void Reorder<T>(List<T> items, int from, int to)
    {
        var item = items[from];
        items.RemoveAt(from);
        items.Insert(to, item);
    }

    public CustomSeasonsSave BuildSave() => new(Basis.Provider, Basis.OrderId, Basis.FileOrder,
        [.. _seasons.Select((season, index) => new CustomSeasonSave(index + 1, season.Title, season.Overview,
            season.EpisodeKeys.ToArray(), season.Poster?.Poster)),
            new(0, "", "", _specials.ToArray())]);

    public void BeginSave() => Notice = null;

    public void ObserveSave(EpisodeOrderSaveResult result)
    {
        if (result.Outcome is not (EpisodeOrderSaveOutcome.Conflict or EpisodeOrderSaveOutcome.SavedNotApplied)) return;
        ETag = result.CurrentETag ?? ETag;
        Notice = result.Outcome;
    }

    private int Index(string id) => _seasons.FindIndex(season => season.Id == id);

    private string Insert(int index, IReadOnlyList<string> keys)
    {
        var id = ArrangeSeasons.NewId();
        _seasons.Insert(index, new(id, "", "", null, keys));
        Activate(id);
        Edited = true;
        return id;
    }

    private void SetKeys(string id, IReadOnlyList<string> keys)
    {
        if (id == ArrangeSeasons.Specials) _specials = keys;
        else
        {
            var index = Index(id);
            _seasons[index] = _seasons[index] with { EpisodeKeys = keys };
        }
    }
}
