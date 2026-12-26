using System.Text.Json.Serialization;

namespace SiloPlayer.Core.Models.Admin;

// GET /api/v2/admin/media-transfers (official 8007b626d, #6964), with the conventions of AdminInsightsModels.cs: a member
// the schema requires is [JsonRequired], an optional one is nullable.

/// <summary>One page of the files sent outside a playback session, newest first.</summary>
public sealed class AdminMediaTransferPage
{
    [JsonRequired, JsonPropertyName("items")] public List<AdminMediaTransfer> Items { get; set; } = [];
    [JsonPropertyName("page")] public AdminMediaTransferCursor? Page { get; set; }
}

public sealed class AdminMediaTransferCursor
{
    [JsonRequired, JsonPropertyName("has_more")] public bool HasMore { get; set; }
    /// <summary>Absent on the last page.</summary>
    [JsonPropertyName("next_cursor")] public string? NextCursor { get; set; }
}

/// <summary>One account and profile getting one file over one kind of request from one server, however many requests that took.</summary>
public sealed class AdminMediaTransfer
{
    [JsonRequired, JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonRequired, JsonPropertyName("user_id")] public string UserId { get; set; } = "";
    [JsonRequired, JsonPropertyName("username")] public string Username { get; set; } = "";
    [JsonRequired, JsonPropertyName("media_file_id")] public string MediaFileId { get; set; } = "";
    /// <summary>Episode or item title; empty when the item is no longer in the catalog.</summary>
    [JsonRequired, JsonPropertyName("media_title")] public string MediaTitle { get; set; } = "";
    /// <summary><c>direct_download</c>, <c>managed_download</c>, <c>jellyfin_download</c>, <c>proxy_download</c>, <c>other</c> or a later value.</summary>
    [JsonRequired, JsonPropertyName("kind")] public string Kind { get; set; } = "";
    /// <summary>Null when unknown, or when what was sent may have been a converted copy.</summary>
    [JsonRequired, JsonPropertyName("file_size")] public long? FileSize { get; set; }
    [JsonRequired, JsonPropertyName("bytes_sent")] public long BytesSent { get; set; }
    [JsonRequired, JsonPropertyName("request_count")] public long RequestCount { get; set; }
    [JsonRequired, JsonPropertyName("active")] public bool Active { get; set; }
    [JsonRequired, JsonPropertyName("open_requests")] public long OpenRequests { get; set; }
    [JsonRequired, JsonPropertyName("started_at")] public string StartedAt { get; set; } = "";
    [JsonRequired, JsonPropertyName("last_byte_at")] public string? LastByteAt { get; set; }
    [JsonRequired, JsonPropertyName("ended_at")] public string? EndedAt { get; set; }
    /// <summary>How fast the file was sent compared with how fast it plays; about 1 is the speed of watching it.</summary>
    [JsonRequired, JsonPropertyName("playback_pace")] public double? PlaybackPace { get; set; }
    [JsonRequired, JsonPropertyName("at_playback_speed")] public bool AtPlaybackSpeed { get; set; }
    [JsonPropertyName("profile_id")] public string? ProfileId { get; set; }
    [JsonPropertyName("media_item_id")] public string? MediaItemId { get; set; }
    [JsonPropertyName("series_title")] public string? SeriesTitle { get; set; }
    [JsonPropertyName("node_id")] public string? NodeId { get; set; }
    [JsonPropertyName("client_ip")] public string? ClientIp { get; set; }
    [JsonPropertyName("client_name")] public string? ClientName { get; set; }
    [JsonPropertyName("client_version")] public string? ClientVersion { get; set; }
    [JsonPropertyName("user_agent")] public string? UserAgent { get; set; }
    [JsonPropertyName("device_id")] public string? DeviceId { get; set; }
}
