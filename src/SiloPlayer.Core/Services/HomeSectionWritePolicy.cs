using System.Text.Json;
using SiloPlayer.Core.Models.Home;

namespace SiloPlayer.Core.Services;

public static class HomeSectionWritePolicy
{
    public static SectionOverride FromRaw(RawSectionOverride row) => new()
    {
        Id = Empty(row.Id), SectionId = Empty(row.SectionId), Position = row.Position, Hidden = row.Hidden, Removed = row.Removed,
        SectionType = Empty(row.SectionType), Title = Empty(row.Title), Featured = row.Featured, ItemLimit = row.ItemLimit,
        Config = Config(row.Config), IsUserAdded = row.IsUserAdded, UserSectionType = Empty(row.UserSectionType), UserTitle = Empty(row.UserTitle), UserConfig = Config(row.UserConfig)
    };
    private static string? Empty(string value) => string.IsNullOrEmpty(value) ? null : value;
    private static Dictionary<string, object>? Config(string json) => string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<Dictionary<string, object>>(json);
    public static List<SectionOverride> Build(IEnumerable<SettingsSectionEntry> source, IEnumerable<RawSectionOverride> stored,
        IEnumerable<string> removedIds, Dictionary<string, string> stableIds,
        IEnumerable<SettingsSectionEntry>? baseline = null, IReadOnlySet<string>? listed = null, IReadOnlySet<string>? hiddenAtRead = null)
    {
        var sections = source.ToList(); var raw = stored.ToList();
        var savedRows = raw.Where(row => !string.IsNullOrEmpty(row.SectionId))
            .GroupBy(row => row.SectionId).ToDictionary(group => group.Key, group => group.Last());
        var saved = raw.Where(row => !string.IsNullOrEmpty(row.SectionId) && !string.IsNullOrEmpty(row.Id))
            .GroupBy(row => row.SectionId).ToDictionary(group => group.Key, group => group.Last().Id);
        var bases = baseline?.ToList();
        var baseById = bases?.ToDictionary(row => row.Id);
        var known = bases?.Select(row => row.Id).ToHashSet() ?? [];
        var firstNew = sections.FindIndex(row => !known.Contains(row.Id));
        var newTail = firstNew < 0 ? new List<SettingsSectionEntry>() : sections.Skip(firstNew).ToList();
        var movedNew = newTail.Where((row, index) => known.Contains(row.Id) || index > 0 && row.Position < newTail[index - 1].Position).Any();
        var currentIds = sections.Select(row => row.Id).ToHashSet();
        var ordered = bases == null || raw.Any(row => !string.IsNullOrEmpty(row.SectionId) && row.Position.HasValue)
            || !sections.Where(row => known.Contains(row.Id)).Select(row => row.Id)
                .SequenceEqual(bases.Where(row => currentIds.Contains(row.Id)).Select(row => row.Id)) || movedNew;
        string Id(string sectionId)
        {
            if (saved.TryGetValue(sectionId, out var existing)) return existing;
            if (!stableIds.TryGetValue(sectionId, out var created)) stableIds[sectionId] = created = Guid.NewGuid().ToString();
            return created;
        }
        var result = new List<SectionOverride>(); var position = 0;
        foreach (var section in sections)
        {
            var original = raw.LastOrDefault(row => row.SectionId == section.Id || (string.IsNullOrEmpty(row.SectionId) && row.Id == section.Id));
            var row = original == null ? new SectionOverride() : FromRaw(original);
            row.Id = section.IsCustom ? section.Id : Id(section.Id); row.SectionId = section.IsCustom ? null : section.Id;
            // A scoped save refuses a profile-built row with no id (the server would mint one and a replay would add a second row).
            if (listed != null && section.IsCustom && string.IsNullOrEmpty(row.Id)) row.Id = Guid.NewGuid().ToString();
            var listPosition = position++;
            row.Position = ordered ? listPosition : section.IsCustom ? section.Position : null;
            row.Hidden = section.Hidden; row.Title = section.Title; row.Featured = section.Featured;
            row.ItemLimit = section.ItemLimit; row.Config = section.Config; row.Removed = false;
            var baseRow = baseById?.GetValueOrDefault(section.Id);
            var wasHidden = hiddenAtRead?.Contains(section.Id) ?? (baseRow?.Hidden == true);
            if (section.IsCustom)
            {
                if (bases != null)
                {
                    var own = raw.LastOrDefault(saved => string.IsNullOrEmpty(saved.SectionId) && saved.Id == section.Id);
                    row.Featured = StoredHero(section, baseRow, own?.Featured, wasHidden) ?? section.Featured;
                }
            }
            if (section.IsCustom)
            { row.IsUserAdded = true; row.SectionType = section.SectionType; row.UserSectionType = section.SectionType; row.UserConfig = section.Config; row.UserTitle = section.Title; }
            else if (bases != null)
            {
                var before = baseById!.GetValueOrDefault(section.Id);
                savedRows.TryGetValue(section.Id, out var previous);
                row.Title = before == null || section.Title != before.Title
                    ? section.Title == section.DefaultTitle ? null : section.Title
                    : string.IsNullOrEmpty(previous?.Title) ? null : previous.Title;
                row.Featured = StoredHero(section, before, previous?.Featured, wasHidden);
                row.ItemLimit = before == null || section.ItemLimit != before.ItemLimit ? section.ItemLimit : previous?.ItemLimit;
                row.Config = before == null || !EqualConfig(section.Config, before.Config) ? section.Config : Config(previous?.Config ?? "");
                if (!ordered && previous == null && !section.Hidden && row.Title == null && row.Featured == null && row.ItemLimit == null && row.Config == null) continue;
            }
            result.Add(row);
        }
        // A scoped save sends a removal marker only for a row it lists: a saved marker for a row the editor never read stays as stored.
        foreach (var id in removedIds.Distinct())
            if (listed == null || listed.Contains(id)) result.Add(new() { Id = Id(id), SectionId = id, Removed = true });
        return result;
    }

    /// <summary>
    /// The hero choice a save stores for a row, or null to store none (official #6379, web <c>storedHero</c>): the row's
    /// value when the profile changed it since the page was read, else the saved choice stored again as the row shows it.
    /// A page has one hero banner, so a row that lost it to another stores false. A row hidden now or when the page was
    /// read is never shown as the hero, so it keeps its saved choice, also when this save shows it again.
    /// </summary>
    private static bool? StoredHero(SettingsSectionEntry section, SettingsSectionEntry? before, bool? saved, bool wasHidden)
    {
        if (before == null || section.Featured != before.Featured) return section.Featured;
        if (saved == null) return null;
        return section.Hidden || wasHidden ? saved : section.Featured;
    }

    /// <summary>
    /// A page has one hero banner (official #6379): saving a row as the hero makes every other row of the page a regular
    /// row in the same save. Returns the ids of the rows that lost it, which the save must list too. A row of
    /// collections has no title to show as the hero (Home never draws one as the banner), so it takes it from nobody.
    /// </summary>
    public static List<string> TakeHero(IEnumerable<SettingsSectionEntry> rows, SettingsSectionEntry hero)
    {
        var lost = new List<string>();
        if (!hero.Featured || HomeRowCollections.Holds(hero.SectionType)) return lost;
        foreach (var row in rows.Where(row => row.Id != hero.Id && row.Featured))
        {
            row.Featured = false;
            lost.Add(row.Id);
        }
        return lost;
    }

    /// <summary>
    /// The rows a scoped save covers (official #5826, web useProfileHomeRows): the page the editor started from, the rows it now holds
    /// (a row it added is covered too) and every row it touched, so a profile-built row it created and deleted is dropped as well.
    /// The server keeps the saved override of every other row, such as an admin row that is off or a row of a library this profile
    /// cannot see. Ids are distinct and keep first-seen order.
    /// </summary>
    public static List<string> ListedIds(IEnumerable<SettingsSectionEntry> baseline, IEnumerable<SettingsSectionEntry> current, IEnumerable<string> touched)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var ids = new List<string>();
        foreach (var id in baseline.Select(row => row.Id).Concat(current.Select(row => row.Id)).Concat(touched))
            if (!string.IsNullOrEmpty(id) && seen.Add(id)) ids.Add(id);
        return ids;
    }

    /// <summary>
    /// What the server holds for the page after a scoped save: the stored overrides that were neither listed nor named by a write, in
    /// stored order, then the writes (userstore.MergeSectionOverrides). An admin entry (one with a section id) matches by its section id
    /// when listed holds it or an admin write names it; a profile-built entry matches by its id when listed holds it or a
    /// profile-built write names it.
    /// </summary>
    public static List<RawSectionOverride> KeepUnlisted(IEnumerable<RawSectionOverride> stored, IReadOnlyCollection<string> listed, IEnumerable<SectionOverride> writes)
    {
        var listedKeys = listed.ToHashSet(StringComparer.Ordinal);
        var written = writes.ToList();
        var namedSections = written.Where(write => !string.IsNullOrEmpty(write.SectionId)).Select(write => write.SectionId!).ToHashSet(StringComparer.Ordinal);
        var namedIds = written.Where(write => string.IsNullOrEmpty(write.SectionId) && !string.IsNullOrEmpty(write.Id)).Select(write => write.Id!).ToHashSet(StringComparer.Ordinal);
        return stored.Where(row =>
        {
            var admin = !string.IsNullOrEmpty(row.SectionId);
            var key = admin ? row.SectionId : row.Id;
            return !(listedKeys.Contains(key) || (admin ? namedSections : namedIds).Contains(key));
        }).ToList();
    }

    /// <summary>
    /// The server answered a save with a problem that sending the same rows again cannot fix (official #6150, web: a
    /// <c>V2ProblemError</c> that is not transient). Nothing was saved, so the row dialog keeps what the viewer built.
    /// A 429, a server failure, a lost answer or a reply that is not a problem document is not a refusal: the save may
    /// have landed, and offering the row again could save it twice.
    /// </summary>
    public static bool IsSaveRefusal(Exception error)
        => error is SiloPlayer.Core.Api.ApiException { ProblemType: not null, StatusCode: >= 400 and < 500 and not 429 };

    /// <summary>
    /// Why the server refused a save, or null when the refusal gives no reason (web <c>saveRefusalReason</c>): a permission
    /// denial carries it in the detail, a row the server cannot run, such as one with a blank rule, in the first field error.
    /// </summary>
    public static string? SaveRefusalReason(Exception error)
    {
        if (error is not SiloPlayer.Core.Api.ApiException api) return null;
        if (api.ProblemType == "permission_denied") return Empty(api.ProblemDetail?.Trim() ?? "");
        if (api.ProblemType != "validation_failed") return null;
        var reason = api.FieldErrors.Count > 0 ? api.FieldErrors[0].Detail?.Trim() : null;
        // The save-failed wrapper is localized; a generic field translation would hide what to fix.
        return string.IsNullOrEmpty(reason) ? null : reason;
    }

    public static SettingsSectionEntry Snapshot(SettingsSectionEntry row) => new()
    {
        Id = row.Id, SectionType = row.SectionType, Title = row.Title, DefaultTitle = row.DefaultTitle,
        TitleKey = row.TitleKey, TitleArgs = Localization.SectionTitles.CopyArguments(row.TitleArgs), KeyedTitle = row.KeyedTitle,
        DefaultTitleKey = row.DefaultTitleKey, DefaultTitleArgs = Localization.SectionTitles.CopyArguments(row.DefaultTitleArgs),
        KeyedDefaultTitle = row.KeyedDefaultTitle,
        Featured = row.Featured, ItemLimit = row.ItemLimit, Hidden = row.Hidden, IsCustom = row.IsCustom,
        Customized = row.Customized, Position = row.Position,
        Config = row.Config == null ? null : JsonSerializer.Deserialize<Dictionary<string, object>>(JsonSerializer.Serialize(row.Config))
    };

    public static bool EqualConfig(Dictionary<string, object>? a, Dictionary<string, object>? b)
        => Canonical(JsonSerializer.SerializeToElement(a)) == Canonical(JsonSerializer.SerializeToElement(b));
    private static string Canonical(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => "{" + string.Join(",", element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal).Select(p => JsonSerializer.Serialize(p.Name) + ":" + Canonical(p.Value))) + "}",
        JsonValueKind.Array => "[" + string.Join(",", element.EnumerateArray().Select(Canonical)) + "]",
        _ => element.GetRawText()
    };
}
