using System.Globalization;
using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

public enum ActivitySortField { Username, Media, Method, Bitrate, Node, Started }

public sealed record ActivityMethodCount(ActivityMethodMeta Meta, int Count);

public sealed record ActivityRouteNodeCount(ActivityRouteNode Node, int Count);

/// <summary>
/// The Activity page's local search, filters and sort (WebUI AdminActivity.tsx).
/// Everything is client-side over the drained session list; no server filter or
/// sort argument is invented. Sort keys and search use English text plus the
/// shown text, so a language change neither reorders rows nor loses a query.
/// </summary>
public sealed class AdminActivityListState
{
    public string Search { get; set; } = "";
    public string? MethodFilter { get; set; }
    public string? NodeFilter { get; set; }
    /// <summary>"movie", "episode" (e130f262d: the Series chip selects episodes, keeping show-level "series" rows) or <see cref="LiveType"/>.</summary>
    public string? TypeFilter { get; set; }
    /// <summary>People watching a live channel, and no library session.</summary>
    public const string LiveType = "live";
    public ActivitySortField SortField { get; private set; } = ActivitySortField.Started;
    public bool SortAscending { get; private set; }

    public bool SiloDirectOnly { get; private set; }
    public void ToggleSiloDirect() => SiloDirectOnly = !SiloDirectOnly;
    public static int SiloDirectCount(IEnumerable<AdminActivitySession> sessions) => sessions.Count(s => AdminActivityPresentation.IsSiloDirect(s.MediaTransport));

    public int ActiveFilterCount => new[] { MethodFilter, NodeFilter, TypeFilter }.Count(value => value != null) + (SiloDirectOnly ? 1 : 0);
    public bool ShowsFilterStatus => Search.Length > 0 || ActiveFilterCount > 0;

    /// <summary>Same field flips direction; new fields start ascending except Time and Bitrate.</summary>
    public void ToggleSort(ActivitySortField field)
    {
        if (SortField == field) { SortAscending = !SortAscending; return; }
        SortField = field;
        SortAscending = field is not (ActivitySortField.Started or ActivitySortField.Bitrate);
    }

    public void ToggleMethod(string method) => MethodFilter = MethodFilter == method ? null : method;
    public void ToggleNode(string key) => NodeFilter = NodeFilter == key ? null : key;
    public void ToggleType(string type) => TypeFilter = TypeFilter == type ? null : type;

    /// <summary>"Clear filters" resets method, node and type, not the search text.</summary>
    public void ClearFilters()
    {
        MethodFilter = null;
        NodeFilter = null;
        TypeFilter = null;
        SiloDirectOnly = false;
    }

    /// <param name="live">People watching live channels, counted with the library's sessions.</param>
    public static IReadOnlyList<ActivityMethodCount> MethodCounts(IEnumerable<AdminActivitySession> sessions, IEnumerable<AdminLiveEntry>? live = null) =>
        sessions.Select(AdminActivityPresentation.ClassifyActivityMethod).Concat((live ?? []).Select(entry => entry.Method)).GroupBy(method => method)
            .OrderBy(group => group.Key, Comparer<string>.Create(AdminActivityPresentation.CompareActivityMethods))
            .Select(group => new ActivityMethodCount(AdminActivityPresentation.MethodMeta(group.Key), group.Count()))
            .ToArray();

    /// <summary>Route nodes across sessions, first-seen order (the summary chips sort by count).</summary>
    public static IReadOnlyList<ActivityRouteNodeCount> RouteNodeCounts(IEnumerable<AdminActivitySession> sessions)
    {
        var order = new List<string>();
        var counts = new Dictionary<string, (ActivityRouteNode Node, int Count)>(StringComparer.Ordinal);
        foreach (var session in sessions)
        foreach (var node in AdminActivityPresentation.GetSessionRouteNodes(session))
        {
            if (!counts.TryGetValue(node.Key, out var current)) { order.Add(node.Key); current = (node, 0); }
            counts[node.Key] = (node, current.Count + 1);
        }
        return order.Select(key => new ActivityRouteNodeCount(counts[key].Node, counts[key].Count)).ToArray();
    }

    public IReadOnlyList<AdminActivitySession> Apply(IReadOnlyList<AdminActivitySession> sessions)
    {
        IEnumerable<AdminActivitySession> result = sessions;
        var q = Search;
        if (q.Length > 0) result = result.Where(s => Matches(s, q));
        if (MethodFilter != null) result = result.Where(s => AdminActivityPresentation.ClassifyActivityMethod(s) == MethodFilter);
        if (NodeFilter != null) result = result.Where(s => AdminActivityPresentation.GetSessionRouteNodes(s).Any(n => n.Key == NodeFilter));
        if (SiloDirectOnly) result = result.Where(s => AdminActivityPresentation.IsSiloDirect(s.MediaTransport));
        // A file linked to a show with no matching episode row is reported as the show itself, so the episode choice keeps both.
        if (TypeFilter != null) result = result.Where(s => TypeFilter == "episode" ? s.MediaType is "episode" or "series" : s.MediaType == TypeFilter);
        var list = result.ToList();
        // Stable, as Array.prototype.sort is.
        var indexed = list.Select((session, index) => (session, index)).ToList();
        indexed.Sort((a, b) =>
        {
            var cmp = Compare(a.session, b.session);
            if (!SortAscending) cmp = -cmp;
            return cmp != 0 ? cmp : a.index.CompareTo(b.index);
        });
        return indexed.Select(item => item.session).ToArray();
    }

    /// <summary>The live entries the search and filters keep. They have no library routing nodes and never travel over Silo Direct.</summary>
    public IReadOnlyList<AdminLiveEntry> ApplyLive(IReadOnlyList<AdminLiveEntry> entries)
    {
        if (NodeFilter != null || SiloDirectOnly || TypeFilter is not (null or LiveType)) return [];
        return entries.Where(entry => (MethodFilter == null || MethodFilter == entry.Method) &&
            (Search.Length == 0 || Contains(entry.UserName, Search) || Contains(entry.Viewer.ProfileName, Search) || Contains(entry.Channel, Search) ||
                Contains(entry.Viewer.ProgramTitle, Search) || Contains(AdminLiveActivityPresentation.ClientAndPlatform(entry.Viewer), Search))).ToArray();
    }

    private static bool Contains(string? value, string q) =>
        value != null && value.Contains(q, StringComparison.OrdinalIgnoreCase);

    // AdminActivity.tsx: username, profile name, titles, full client label, user agent, IP, and each route node's "label name" in the shown
    // text and in English. The native catalog is English only, so the shown text is the English text and one pass covers both.
    private static bool Matches(AdminActivitySession s, string q) =>
        Contains(s.Username, q) ||
        Contains(s.ProfileName, q) ||
        Contains(s.MediaTitle, q) ||
        Contains(s.SeriesTitle, q) ||
        // The label the row shows ("1.3.0 (31)") and the exact one, which adds the channel and answers "build 31".
        Contains(AdminActivityPresentation.GetSessionClientLabel(s), q) ||
        Contains(AdminActivityPresentation.GetSessionClientLabelFull(s), q) ||
        Contains(s.ClientUserAgent, q) ||
        Contains(s.ClientIp, q) ||
        AdminActivityPresentation.GetSessionRouteNodes(s).Any(node => Contains($"{node.Label} {node.Name}", q));

    private int Compare(AdminActivitySession a, AdminActivitySession b) => SortField switch
    {
        ActivitySortField.Username => string.Compare(a.Username ?? "", b.Username ?? "", StringComparison.CurrentCulture),
        ActivitySortField.Media => string.Compare(AdminActivityPresentation.GetPlaybackSessionTitle(a),
            AdminActivityPresentation.GetPlaybackSessionTitle(b), StringComparison.CurrentCulture),
        ActivitySortField.Method => AdminActivityPresentation.CompareActivityMethods(
            AdminActivityPresentation.ClassifyActivityMethod(a), AdminActivityPresentation.ClassifyActivityMethod(b)),
        ActivitySortField.Bitrate => (a.StreamBitrateKbps ?? 0).CompareTo(b.StreamBitrateKbps ?? 0),
        ActivitySortField.Node => string.Compare(RouteSortValue(a), RouteSortValue(b), StringComparison.CurrentCulture),
        _ => StartedMs(a).CompareTo(StartedMs(b)),
    };

    private static string RouteSortValue(AdminActivitySession s) =>
        string.Join(" ", AdminActivityPresentation.GetSessionRouteNodes(s).Select(node => $"{node.Label} {node.Name}"));

    private static long StartedMs(AdminActivitySession s) =>
        DateTimeOffset.TryParse(s.StartedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var started)
            ? started.ToUnixTimeMilliseconds() : 0;

    /// <summary>Header subtitle: "No active streams" or "{n} active streams across {m} nodes".</summary>
    public static string Subtitle(IReadOnlyList<AdminActivitySession> sessions) => sessions.Count == 0
        ? AdminText.T("web.admin.activity.page.noStreams")
        : AdminText.T("web.admin.activity.page.subtitle", new Dictionary<string, object?>
        {
            ["count"] = sessions.Count,
            ["count_text"] = AdminText.FormatNumber(sessions.Count),
            ["nodes"] = RouteNodeCounts(sessions).Count,
            ["nodes_text"] = AdminText.FormatNumber(RouteNodeCounts(sessions).Count),
        });

    public static string LiveCount(int count) =>
        AdminText.T("web.admin.activity.page.liveCount", AdminText.Count(count));

    public static string ShowingText(int shown, int total) =>
        AdminText.T("web.admin.activity.filter.showing", new Dictionary<string, object?>
        {
            ["total"] = total,
            ["shown"] = shown,
            ["total_text"] = AdminText.FormatNumber(total),
        });
}
