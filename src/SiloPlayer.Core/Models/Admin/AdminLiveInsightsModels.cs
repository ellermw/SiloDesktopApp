using System.Text.Json.Serialization;

namespace SiloPlayer.Core.Models.Admin;

// GET /api/v2/admin/tv/live/insights and /history (official 8050e7785, #7062), with the conventions of AdminInsightsModels.cs: a member the
// schema requires and the tab shows is [JsonRequired], an optional one is nullable. Members the tab does not show are not read.

/// <summary>Live TV sessions that started in a period: totals, the channels watched most, methods, reasons and failures.</summary>
public sealed class AdminLiveInsights
{
    [JsonRequired, JsonPropertyName("sessions")] public long Sessions { get; set; }
    [JsonRequired, JsonPropertyName("failed")] public long Failed { get; set; }
    [JsonRequired, JsonPropertyName("watched_seconds")] public double WatchedSeconds { get; set; }
    /// <summary>Accounts with a session in the period.</summary>
    [JsonRequired, JsonPropertyName("viewers")] public long Viewers { get; set; }
    /// <summary>By watch time, at most ten.</summary>
    [JsonRequired, JsonPropertyName("top_channels")] public List<AdminLiveChannelTotal> TopChannels { get; set; } = [];
    [JsonRequired, JsonPropertyName("play_methods")] public List<AdminLiveCount> PlayMethods { get; set; } = [];
    [JsonRequired, JsonPropertyName("transcode_reasons")] public List<AdminLiveCount> TranscodeReasons { get; set; } = [];
    [JsonRequired, JsonPropertyName("failures")] public List<AdminLiveCount> Failures { get; set; } = [];
}

public sealed class AdminLiveChannelTotal
{
    [JsonRequired, JsonPropertyName("channel_id")] public string ChannelId { get; set; } = "";
    [JsonRequired, JsonPropertyName("channel_name")] public string ChannelName { get; set; } = "";
    [JsonRequired, JsonPropertyName("channel_number")] public string ChannelNumber { get; set; } = "";
    [JsonRequired, JsonPropertyName("sessions")] public long Sessions { get; set; }
    [JsonRequired, JsonPropertyName("watched_seconds")] public double WatchedSeconds { get; set; }
}

public sealed class AdminLiveCount
{
    [JsonRequired, JsonPropertyName("code")] public string Code { get; set; } = "";
    /// <summary>For a reason the server counts apart: <c>unknown</c>, <c>may_be_he</c>, <c>not_hdr</c>.</summary>
    [JsonPropertyName("value")] public string? Value { get; set; }
    [JsonRequired, JsonPropertyName("count")] public long Count { get; set; }
}

/// <summary>One page of ended live sessions, newest first.</summary>
public sealed class AdminLiveHistoryPage
{
    [JsonRequired, JsonPropertyName("items")] public List<AdminLiveHistoryEntry> Items { get; set; } = [];
    [JsonPropertyName("page")] public AdminLiveHistoryCursor? Page { get; set; }
}

public sealed class AdminLiveHistoryCursor
{
    [JsonPropertyName("has_more")] public bool HasMore { get; set; }
    [JsonPropertyName("next_cursor")] public string? NextCursor { get; set; }
}

public sealed class AdminLiveHistoryEntry
{
    [JsonRequired, JsonPropertyName("session_id")] public string SessionId { get; set; } = "";
    [JsonRequired, JsonPropertyName("profile_name")] public string ProfileName { get; set; } = "";
    [JsonPropertyName("client_name")] public string? ClientName { get; set; }
    [JsonRequired, JsonPropertyName("channel_name")] public string ChannelName { get; set; } = "";
    [JsonRequired, JsonPropertyName("channel_number")] public string ChannelNumber { get; set; } = "";
    [JsonRequired, JsonPropertyName("programs")] public List<AdminLiveHistoryProgram> Programs { get; set; } = [];
    [JsonRequired, JsonPropertyName("started_at")] public string StartedAt { get; set; } = "";
    [JsonRequired, JsonPropertyName("watched_seconds")] public double WatchedSeconds { get; set; }
    /// <summary><c>watched</c> or <c>failed</c>.</summary>
    [JsonRequired, JsonPropertyName("outcome")] public string Outcome { get; set; } = "";
    [JsonRequired, JsonPropertyName("end_reason")] public string EndReason { get; set; } = "";
    /// <summary>Why a start was refused.</summary>
    [JsonPropertyName("refusal")] public string? Refusal { get; set; }
    /// <summary>Absent when the session never played.</summary>
    [JsonPropertyName("play_method")] public string? PlayMethod { get; set; }
    [JsonRequired, JsonPropertyName("reasons")] public List<AdminLivePlanReason> Reasons { get; set; } = [];
}

public sealed class AdminLiveHistoryProgram
{
    [JsonRequired, JsonPropertyName("title")] public string Title { get; set; } = "";
}

/// <summary>Why the server changed a live channel's stream. A code this build does not know is shown as itself.</summary>
public sealed class AdminLivePlanReason
{
    [JsonRequired, JsonPropertyName("code")] public string Code { get; set; } = "";
    [JsonPropertyName("value")] public string? Value { get; set; }
}
