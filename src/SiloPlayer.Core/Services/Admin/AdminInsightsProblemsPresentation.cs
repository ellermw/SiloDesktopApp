using System.Globalization;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>
/// What the location asks of the Problems tab beyond the page's shared window (official <c>parseProblemsView</c>): the grouping of
/// the breakdown table and the five filters. It lives in the location query, so it survives leaving the page and coming back.
/// </summary>
public sealed record AdminInsightsProblemsView(
    string GroupBy = AdminInsightsProblemsView.DefaultGroupBy,
    string? ClientName = null,
    string? DevicePlatform = null,
    string? DeviceModel = null,
    string? PlayMethod = null,
    string? AdaptationReason = null,
    string? ProblemKind = null,
    string? RefusalKind = null)
{
    public const string GroupByParameter = "group_by";
    public const string ClientParameter = "client_name";
    public const string PlatformParameter = "device_platform";
    public const string DeviceParameter = "device_model";
    public const string PlayMethodParameter = "play_method";
    public const string ReasonParameter = "adaptation_reason";
    public const string ProblemKindParameter = "problem_kind";
    public const string RefusalKindParameter = "refusal_kind";
    public const string DefaultGroupBy = "client";
    /// <summary>Failed starts and heavy buffering together, the Problems card's filter.</summary>
    public const string BothProblemKinds = "problems";
    /// <summary>The session problem kinds in the order the chart stacks and lists them.</summary>
    public static IReadOnlyList<string> ProblemKinds { get; } = ["failed_start", "heavy_buffering", "ended_before_picture"];
    public static IReadOnlyList<string> RefusalKinds { get; } = ["fault", "not_supported", "policy"];
    private const int MaxNameLength = 1024;

    /// <summary>The five groupings, in the order the selector lists them.</summary>
    public static IReadOnlyList<string> GroupByValues { get; } = [DefaultGroupBy, "platform", "device", "play_method", "adaptation_reason"];

    /// <summary>The play methods the filter accepts.</summary>
    public static IReadOnlyList<string> PlayMethods { get; } = ["direct", "remux", "transcode"];

    /// <summary>The conversion reasons the filter accepts, in the server's order (official <c>ADAPTATION_REASON_CODES</c>).</summary>
    public static IReadOnlyList<string> ReasonCodes { get; } =
    [
        "video_codec_unsupported", "video_capability_unconfirmed", "dynamic_range_unsupported", "resolution_limit", "bandwidth_limit",
        "buffering", "bandwidth_cap", "server_bitrate_limit", "quality_selected", "subtitle_burn_in", "direct_play_failed",
        "audio_codec_unsupported", "audio_channels_unsupported", "device_workaround", "audio_track_selection",
        "container_unsupported", "subtitle_unsupported",
    ];

    /// <summary>Anything the location holds that names no grouping or filter is ignored.</summary>
    public static AdminInsightsProblemsView Parse(IReadOnlyDictionary<string, string>? query)
    {
        string? Get(string key) => query != null && query.TryGetValue(key, out var value) ? value : null;
        string? Name(string key) => AdminInsightsFilterState.BoundedValue(Get(key), MaxNameLength);
        string? OneOf(string key, IReadOnlyList<string> values) => values.FirstOrDefault(value => string.Equals(value, Get(key), StringComparison.Ordinal));
        return new AdminInsightsProblemsView(OneOf(GroupByParameter, GroupByValues) ?? DefaultGroupBy,
            Name(ClientParameter), Name(PlatformParameter), Name(DeviceParameter),
            OneOf(PlayMethodParameter, PlayMethods), OneOf(ReasonParameter, ReasonCodes),
            OneOf(ProblemKindParameter, ProblemKinds.Append(BothProblemKinds).ToArray()), OneOf(RefusalKindParameter, RefusalKinds));
    }

    /// <summary>What both reads send after the window: the grouping always, each filter only when set. The kind filters belong to the paged read alone.</summary>
    public IEnumerable<(string Name, string Value)> Query()
    {
        yield return (GroupByParameter, GroupBy);
        if (!string.IsNullOrEmpty(ClientName)) yield return (ClientParameter, ClientName);
        if (!string.IsNullOrEmpty(DevicePlatform)) yield return (PlatformParameter, DevicePlatform);
        if (!string.IsNullOrEmpty(DeviceModel)) yield return (DeviceParameter, DeviceModel);
        if (!string.IsNullOrEmpty(PlayMethod)) yield return (PlayMethodParameter, PlayMethod);
        if (!string.IsNullOrEmpty(AdaptationReason)) yield return (ReasonParameter, AdaptationReason);
    }

    /// <summary>
    /// The location with one of this tab's parameters set, or removed (null, or the default grouping), keeping everything else
    /// (official <c>setParam</c>).
    /// </summary>
    public static AdminRouteRequest With(AdminRouteRequest request, string parameter, string? value) =>
        request.WithQuery(parameter, parameter == GroupByParameter && value == DefaultGroupBy ? null : value);
}

/// <summary>A removable client, platform or device filter.</summary>
public sealed record AdminInsightsProblemsChip(string Parameter, string Label, string RemoveLabel);

/// <summary>The filter a click on a group row sets.</summary>
public sealed record AdminInsightsProblemsFilter(string Parameter, string Value);

/// <summary>
/// Wording and rules of the Insights Problems tab (official <c>ProblemsTab.tsx</c>, <c>ProblemsLists.tsx</c> and
/// <c>problemsFormat.ts</c>, e0fef3293).
/// </summary>
public static class AdminInsightsProblemsPresentation
{
    private const string Prefix = "web.admin.insights.problems.";
    private const string EmDash = "—";

    private static readonly string[] RefusalReasons =
    [
        "stream_limit_reached", "transcode_limit_reached", "transcoding_disabled", "local_transcode_disabled",
        "audio_transcoding_disabled", "bitrate_policy_unavailable", "policy_denied", "routing_policy_unsatisfied",
        "client_hls_unsupported", "hdr_transcode_unsupported", "audio_conversion_unsupported", "video_conversion_unsupported",
        "dv_conversion_unsupported", "subtitle_conversion_unsupported", "subtitle_burn_in_source_unsupported",
        "subtitle_codec_unsupported", "subtitle_track_invalid", "subtitle_track_unavailable", "subtitle_unavailable_in_version",
        "no_alternate_version", "adaptation_unavailable", "adaptation_exhausted", "source_unreadable", "source_unavailable",
        "source_metadata_incomplete", "conversion_tool_unavailable", "transcode_start_failed", "transcode_node_unavailable",
        "capacity_unavailable", "route_capacity_unavailable", "internal_error",
    ];

    private static string T(string key, params (string, object?)[] values) => AdminInsightsText.T(Prefix + key, values);

    private static string History(string key, params (string, object?)[] values) => AdminPlaybackAuditText.T("web.admin.history." + key, values);

    public static string Number(long count, CultureInfo? culture = null) => count.ToString("N0", culture ?? CultureInfo.CurrentCulture);

    /// <summary>A client, platform or device name; an empty value or the server's "Unknown" stands for a session that reported none.</summary>
    public static string DisplayName(string? value) => string.IsNullOrEmpty(value) || value == "Unknown" ? T("group.unknown") : value;

    public static string PlayMethodLabel(string method) =>
        AdminText.T($"web.common.activity.method.{method switch
        {
            "direct" => "direct",
            "remux" => "remux",
            "direct_stream" => "directStream",
            "transcode" => "transcode",
            _ => "unknown",
        }}.label");

    /// <summary>The reason's label, or the code itself for one this build does not know.</summary>
    public static string ReasonLabel(string code) => AdminActivityReasons.FromCodes([code]).FirstOrDefault()?.Label ?? code;

    public static string GroupByLabel(string groupBy) => groupBy switch
    {
        "platform" => AdminUserResourceText.T("web.admin.devices.groupBy.platform"),
        "device" => T("groupBy.device"),
        "play_method" => T("groupBy.playMethod"),
        "adaptation_reason" => T("groupBy.adaptationReason"),
        _ => T("groupBy.client"),
    };

    public static string GroupLabel(string groupBy, string key) => groupBy switch
    {
        "play_method" => key == "unknown" ? T("group.unknown") : PlayMethodLabel(key),
        "adaptation_reason" => key == "none" ? T("group.noConversion") : key == "unknown" ? T("group.unknown") : ReasonLabel(key),
        _ => DisplayName(key),
    };

    /// <summary>
    /// The filter a group row sets, or null when its key names nothing the filter accepts: the "unknown" and "none" rows of a
    /// method or reason grouping, or an empty name.
    /// </summary>
    public static AdminInsightsProblemsFilter? GroupFilter(string groupBy, string key)
    {
        if (key.Length == 0) return null;
        return groupBy switch
        {
            "client" => new(AdminInsightsProblemsView.ClientParameter, key),
            "platform" => new(AdminInsightsProblemsView.PlatformParameter, key),
            "device" => new(AdminInsightsProblemsView.DeviceParameter, key),
            "play_method" when AdminInsightsProblemsView.PlayMethods.Contains(key) => new(AdminInsightsProblemsView.PlayMethodParameter, key),
            "adaptation_reason" when AdminInsightsProblemsView.ReasonCodes.Contains(key) => new(AdminInsightsProblemsView.ReasonParameter, key),
            _ => null,
        };
    }

    /// <summary>The client, platform and device filters in force, in the official order.</summary>
    public static IReadOnlyList<AdminInsightsProblemsChip> Chips(AdminInsightsProblemsView view)
    {
        var chips = new List<AdminInsightsProblemsChip>(3);
        void Add(string parameter, string label) =>
            chips.Add(new(parameter, label, History("filter.removeChip", ("label", label))));
        if (view.ClientName is { Length: > 0 } client)
            Add(AdminInsightsProblemsView.ClientParameter, History("filter.activeChip.client", ("value", DisplayName(client))));
        if (view.DevicePlatform is { Length: > 0 } platform)
            Add(AdminInsightsProblemsView.PlatformParameter, History("filter.activeChip.platform", ("value", DisplayName(platform))));
        if (view.DeviceModel is { Length: > 0 } device)
            Add(AdminInsightsProblemsView.DeviceParameter, T("chip.device", ("value", DisplayName(device))));
        return chips;
    }

    // ── Cards ────────────────────────────────────────────────

    public static IReadOnlyList<string> ProblemsCardLines(AdminInsightsProblemsReport data) =>
    [
        T("card.inSessions", ("amount", AdminBackupText.ExactAmount(data.Coverage.Sessions)),
            ("count", Number(data.Totals.FailedStarts + data.Totals.HeavyBuffering)), ("sessions", Number(data.Coverage.Sessions))),
        T("card.refusedStarts", ("amount", AdminBackupText.ExactAmount(data.Totals.RefusedStarts.Fault)),
            ("count", Number(data.Totals.RefusedStarts.Fault))),
    ];

    /// <summary>Failed starts counts sessions that failed and starts the server itself failed to serve.</summary>
    public static long FailedStartsValue(AdminInsightsProblemsReport data) => data.Totals.FailedStarts + data.Totals.RefusedStarts.Fault;

    public static IReadOnlyList<string> FailedStartsCardLines(AdminInsightsProblemsReport data) =>
    [
        T("card.inSessionsOnly", ("count", Number(data.Totals.FailedStarts))),
        T("card.refusedByServer", ("count", Number(data.Totals.RefusedStarts.Fault))),
    ];

    /// <summary>The Heavy buffering card's note, or null when no web session was left out.</summary>
    public static string? WebUnverified(AdminInsightsProblemsCoverage coverage) => coverage.UnverifiedWebSessions > 0
        ? T("card.webUnverified", ("amount", AdminBackupText.ExactAmount(coverage.UnverifiedWebSessions)),
            ("count", Number(coverage.UnverifiedWebSessions)))
        : null;

    /// <summary>The muted lines under the cards: report coverage, refusals by policy and how long refusals are kept.</summary>
    public static IReadOnlyList<string> Notes(AdminInsightsProblemsReport data, CultureInfo? culture = null)
    {
        var coverage = data.Coverage;
        var notes = new List<string>(3);
        if (coverage.Sessions > 0 && !string.IsNullOrEmpty(coverage.ReportsSince))
            notes.Add(T("coverage",
                ("sessions_amount", AdminBackupText.ExactAmount(coverage.Sessions)),
                ("pictured", Number(coverage.PicturedSessions)), ("sessions", Number(coverage.Sessions)),
                ("unreported_amount", AdminBackupText.ExactAmount(coverage.UnreportedSessions)),
                ("unreported", Number(coverage.UnreportedSessions)),
                ("date", AdminInsightsRules.FormatShortCalendarDate(coverage.ReportsSince, culture))));
        if (data.Totals.RefusedStarts.Policy > 0)
            notes.Add(T("policyRefusals", ("policy", Number(data.Totals.RefusedStarts.Policy))));
        if (AdminInsightsRules.TryParseInstant(data.From, out var from) &&
            AdminInsightsRules.TryParseInstant(coverage.RefusalsSince, out var since) && from < since)
            notes.Add(T("refusalRetention"));
        return notes;
    }

    /// <summary>Why the group table or the recent list is empty.</summary>
    public static string EmptyText(AdminInsightsProblemsCoverage coverage) =>
        coverage.Sessions == 0 ? T("empty.noSessions")
        : coverage.ReportingSessions == 0 ? T("empty.noReports")
        : T("empty.noProblems");

    public static string? Unverified(AdminInsightsProblemsGroup group) =>
        group.UnverifiedWebSessions > 0 ? T("group.unverified", ("count", Number(group.UnverifiedWebSessions))) : null;

    /// <summary>Under a list the server cut at its limit: the group table (by session count) or a list ordered by time.</summary>
    public static string Truncated(bool groups, long limit) => T(groups ? "truncated.groups" : "truncated.newest",
        ("amount", AdminBackupText.ExactAmount(limit)), ("limit", Number(limit)));

    // ── Rows ─────────────────────────────────────────────────

    public static string KindLabel(string kind) => kind switch
    {
        "failed_start" => T("kind.failedStart"),
        "heavy_buffering" => T("kind.heavyBuffering"),
        "ended_before_picture" => T("kind.endedBeforePicture"),
        _ => kind,
    };

    public static ActivityTone KindTone(string kind) => kind switch
    {
        "failed_start" => ActivityTone.Destructive,
        "heavy_buffering" => ActivityTone.Warning,
        _ => ActivityTone.Muted,
    };

    public static string RefusalKindLabel(string kind) => kind switch
    {
        "fault" => T("kind.fault"),
        "not_supported" => T("kind.notSupported"),
        "policy" => T("kind.policy"),
        _ => kind,
    };

    /// <summary>A code without its own label keeps the code visible beside a general one.</summary>
    public static string RefusalReasonLabel(string code)
    {
        if (RefusalReasons.Contains(code)) return T("reason." + code);
        var label = code == "subtitle_artifact_unavailable"
            ? AppStrings.Get("web.player.watch.subtitleTrackUnusable", fallback: "That subtitle track can't be used")
            : AppStrings.Get("web.player.watch.playbackUnavailable", fallback: "Playback unavailable");
        return $"{label} ({code})";
    }

    private static string Duration(double milliseconds)
    {
        var seconds = double.IsFinite(milliseconds) ? Math.Round(milliseconds / 1000, MidpointRounding.AwayFromZero) : 0;
        return seconds <= 0
            ? History("duration.seconds", ("seconds", "0"))
            : AdminPlaybackHistoryPresentation.FormatDuration(seconds);
    }

    /// <summary>What the session recorded that made it a problem; empty for a kind this build does not know.</summary>
    public static string Evidence(AdminInsightsProblemSession problem, CultureInfo? culture = null)
    {
        switch (problem.Kind)
        {
            case "heavy_buffering":
                var total = (double)problem.PlayedMs + problem.StallTotalMs;
                return T("evidence.stalled", ("stall", Duration(problem.StallTotalMs)), ("played", Duration(problem.PlayedMs)),
                    ("share", AdminInsightsRules.FormatRatePercentNumber(total > 0 ? problem.StallTotalMs / total : 0, culture)));
            case "failed_start":
                if (string.IsNullOrEmpty(problem.FailureClassification) && problem.EndReason == "aborted") return T("evidence.serverEnded");
                return T("evidence.playerError", ("classification", problem.FailureClassification ?? T("group.unknown")));
            case "ended_before_picture":
                var length = AdminInsightsRules.TryParseInstant(problem.StartedAt, out var started) &&
                             AdminInsightsRules.TryParseInstant(problem.EndedAt, out var ended)
                    ? (ended - started).TotalMilliseconds : 0;
                return T("evidence.noPicture", ("duration", Duration(length)));
            default:
                return "";
        }
    }

    /// <summary>An episode leads with its series, with "S02E04 · Episode title" as the detail line.</summary>
    public static (string Title, string Detail) RowTitle(string title, string? seriesTitle, long? season, long? episode, string mediaItemId)
    {
        if (!string.IsNullOrEmpty(seriesTitle))
        {
            var code = AdminPlaybackHistoryPresentation.EpisodeCode((int?)season, (int?)episode);
            var own = EpisodeLabels.DetailTitle(code, episode, title == seriesTitle ? null : title) ?? "";
            var detail = string.Join(" · ", new[] { code, own }.Where(part => part.Length > 0));
            return (seriesTitle, detail);
        }
        return (title.Length > 0 ? title : mediaItemId.Length > 0 ? mediaItemId : EmDash, "");
    }

    /// <summary>The profile line under a person, or empty when it adds nothing.</summary>
    public static string ProfileLine(string user, string profile) => profile.Length > 0 && profile != user ? profile : "";

    /// <summary>The device line under a client, or empty when none was reported.</summary>
    public static string DeviceLine(string device) => device.Length > 0 && device != "Unknown" ? device : "";

    public static string Method(string method) => method.Length > 0 ? PlayMethodLabel(method) : EmDash;
}
