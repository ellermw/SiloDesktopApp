namespace SiloPlayer.Core.Services.Admin;

/// <summary>
/// The Live topic of the admin sidebar (official 8050e7785, <c>TV_ADMIN_TOPIC</c>): its pages, the record pages below
/// them that are never sidebar entries of their own, and the English they are named with.
/// </summary>
public static class AdminTvNavigation
{
    public const string TopicId = "tv";
    private const string TopicLabel = "web.tv.title";

    private static AdminNavLeaf Leaf(AdminRoute route, string href, string icon, string label, string description, string tab,
        string[] keywords, AdminRouteDescendants descendants = AdminRouteDescendants.None) =>
        new(route, href, false, icon, label, description, TopicLabel, tab, keywords, [], [], descendants);

    public static AdminNavTopic Topic { get; } = new(TopicId, TopicLabel, "tv",
    [
        Leaf(AdminRoute.TvChannels, "/admin/live/channels", "tv", "web.admin.tv.nav.channels", "web.admin.tv.setup.emptyHelp",
            "web.admin.tv.channels.title", ["tv", "scheduled channels", "schedule rule", "lineup", "guide"]),
        Leaf(AdminRoute.TvSources, "/admin/live/sources", "antenna", "web.admin.tv.setup.sources", "web.admin.tv.live.sources.subtitle",
            "web.admin.tv.setup.sources", ["tv", "live", "tuner", "antenna", "playlist", "guide", "streams", "watching"], AdminRouteDescendants.Entity),
        Leaf(AdminRoute.TvCollections, "/admin/live/collections", "list-video", "web.admin.tv.nav.collections", "web.admin.tv.collections.subtitle",
            "web.admin.tv.nav.collections", ["tv", "channel collections", "channel groups", "kids channels", "grants"], AdminRouteDescendants.Entity),
        new(AdminRoute.LiveTvSettings, "/admin/settings/live-tv", false, "tv", "web.admin.shell.nav.item.settings", "web.admin.tv.settings.description",
            "web.admin.common.title.header.settings", "web.admin.common.title.tab.settings",
            ["settings", "configuration", "tv", "channels", "scheduled channels", "guide", "lineup", "iptv", "tuners", "playlists", "timeshift", "access", "permissions", "who can watch",
            "show source groups in the guide", "default live tv buffer", "when a source is full"],
            [TopicLabel],
            ["web.admin.tv.streamLimits.general", "web.admin.tv.settings.live", "web.admin.tv.access.settings.group", "web.admin.tv.streamLimits.timeshift", "web.admin.tv.streamLimits.window"]),
    ]);

    /// <summary>Pages of one record. They open by address and highlight their list in the sidebar; they are not listed or searched.</summary>
    public static IReadOnlyList<AdminNavLeaf> RecordPages { get; } =
    [
        Leaf(AdminRoute.TvChannelEditor, "/admin/live/channels", "tv", "web.admin.tv.nav.channels", "web.admin.tv.setup.emptyHelp",
            "web.admin.tv.channels.title", [], AdminRouteDescendants.Record),
        Leaf(AdminRoute.TvGuideSource, "/admin/live/guide-sources", "antenna", "web.admin.tv.setup.sources", "web.admin.tv.live.sources.subtitle",
            "web.admin.tv.setup.sources", [], AdminRouteDescendants.Record),
    ];

    /// <summary>The record page an address below <c>/admin</c> names, or null.</summary>
    internal static (AdminRoute Route, string Id)? ResolveRecord(string[] rest) => rest switch
    {
        ["live", "channels", var id] => (AdminRoute.TvChannelEditor, id),
        ["live", "guide-sources", var id] => (AdminRoute.TvGuideSource, id),
        _ => null,
    };

    /// <summary>The sidebar entry that is current while <paramref name="route"/> is shown.</summary>
    public static AdminRoute SidebarRoute(AdminRoute route) => route switch
    {
        AdminRoute.TvChannelEditor => AdminRoute.TvChannels,
        AdminRoute.TvGuideSource => AdminRoute.TvSources,
        _ => route,
    };

    public static bool Owns(AdminRoute route) => route is AdminRoute.TvChannels or AdminRoute.TvChannelEditor or AdminRoute.TvSources
        or AdminRoute.TvGuideSource or AdminRoute.TvCollections or AdminRoute.LiveTvSettings;

    internal static IReadOnlyDictionary<string, string> English { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [TopicLabel] = "Live",
        ["web.admin.tv.nav.channels"] = "Channels",
        ["web.admin.tv.nav.collections"] = "Channel collections",
        ["web.admin.tv.setup.sources"] = "Sources",
        ["web.admin.tv.setup.emptyHelp"] = "Virtual channels and imported live channels appear together in the guide.",
        ["web.admin.tv.channels.title"] = "Channels",
        ["web.admin.tv.collections.subtitle"] = "Organize channels into filterable guide groups. Child profiles only see collections granted to them.",
        ["web.admin.tv.live.sources.subtitle"] = "Connect network tuners, M3U playlists, and XMLTV program guides.",
        ["web.admin.tv.settings.description"] = "Manage virtual channels, live sources, and viewer access.",
        ["web.admin.tv.streamLimits.general"] = "General",
        ["web.admin.tv.settings.live"] = "Enable live sources",
        ["web.admin.tv.access.settings.group"] = "Access",
        ["web.admin.tv.streamLimits.timeshift"] = "Enable timeshifting",
        ["web.admin.tv.streamLimits.window"] = "Rewind duration (minutes)",
    };
}
