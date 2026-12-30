namespace SiloPlayer.Core.Models.Admin;

// Read models of who is watching live channels (official Silo Server cd3a4e46d, contracts/api/v2/openapi.json). Only what
// Activity, the Dashboard and the sidebar count show is declared; a member a server leaves out stays null.

/// <summary>GET /api/v2/admin/tv/settings, as far as it says whether live channels are on.</summary>
public sealed record AdminLiveViewersSettings
{
    public bool Enabled { get; init; }
    public bool LiveEnabled { get; init; }
}

/// <summary>GET /api/v2/admin/tv/streams: what is ingested and who is watching it, now.</summary>
public sealed record AdminLiveViewersStreams
{
    public IReadOnlyList<AdminLiveIngest>? Ingests { get; init; }
    public IReadOnlyList<AdminLiveViewer>? Viewers { get; init; }
}

public sealed record AdminLiveIngest
{
    public string Id { get; init; } = "";
    /// <summary>Absent until the channel is being packaged.</summary>
    public AdminLivePlayback? Playback { get; init; }
}

/// <summary>One person watching a live channel. It is not a playback session: no library file plays.</summary>
public sealed record AdminLiveViewer
{
    public const string Ended = "ended";

    public string SessionId { get; init; } = "";
    public string UserId { get; init; } = "";
    public string State { get; init; } = "";
    public bool Paused { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    /// <summary>Time on air so far, less pauses.</summary>
    public double WatchedSeconds { get; init; }
    public string? IngestId { get; init; }
    public string? ProfileName { get; init; }
    /// <summary>Absent when the channel is gone.</summary>
    public string? ChannelName { get; init; }
    public string? ChannelNumber { get; init; }
    public string? ChannelColor { get; init; }
    public string? ChannelLogoUrl { get; init; }
    public string? ProgramTitle { get; init; }
    public string? ClientName { get; init; }
    public string? ClientVersion { get; init; }
    public string? DevicePlatform { get; init; }
    // What follows a server from before 0.24 leaves out.
    /// <summary><c>direct</c> for the channel's own stream passed on, <c>hls</c> for a playlist; absent until the stream is ready.</summary>
    public string? Delivery { get; init; }
    /// <summary>From tuning in to the first picture the server handed over.</summary>
    public long? StartupMs { get; init; }
    /// <summary>What the server held of the channel and sent at once, for a stream passed on.</summary>
    public long? StartBufferMs { get; init; }
    public long? StallCount { get; init; }
    public long? StalledMs { get; init; }
    /// <summary>What this viewer receives: two viewers of a channel can be given it in different forms.</summary>
    public AdminLivePlayback? Playback { get; init; }

    public bool PassedOn => Delivery == "direct";
}

/// <summary>What the server does with a live channel's stream and why, and how it runs.</summary>
public sealed record AdminLivePlayback
{
    /// <summary><c>copy</c>, <c>direct_stream</c> or <c>transcode</c>.</summary>
    public string Method { get; init; } = "";
    public AdminLiveSource? Source { get; init; }
    public AdminLiveVideoPlan? Video { get; init; }
    public AdminLiveAudioPlan? Audio { get; init; }
    private readonly IReadOnlyList<AdminLiveReason>? _reasons;
    public IReadOnlyList<AdminLiveReason>? Reasons
    {
        get => _reasons;
        init => _reasons = value?.Where(reason => !string.IsNullOrWhiteSpace(reason?.Code)).ToArray();
    }
    public AdminLiveHealth? Health { get; init; }
    /// <summary>Present when the channel was planned again while it ran.</summary>
    public AdminLiveReplan? Replanned { get; init; }
}

public sealed record AdminLiveSource
{
    public string? VideoCodec { get; init; }
    public string? VideoProfile { get; init; }
    public int? Width { get; init; }
    public int? Height { get; init; }
    public double? FrameRate { get; init; }
    public bool Interlaced { get; init; }
    public string? AudioCodec { get; init; }
    public int? AudioChannels { get; init; }
    public int? AudioSampleRate { get; init; }
    public long? BitrateKbps { get; init; }
    /// <summary><c>hdr10</c> or <c>hlg</c>; absent for SDR.</summary>
    public string? DynamicRange { get; init; }
    public int? BitDepth { get; init; }
    /// <summary><c>ts</c> or <c>hls</c>.</summary>
    public string? Input { get; init; }
}

public sealed record AdminLiveVideoPlan
{
    public string Action { get; init; } = "";
    public string? Codec { get; init; }
    public int? Width { get; init; }
    public int? Height { get; init; }
    public bool Deinterlaced { get; init; }
    public bool Scaled { get; init; }
}

public sealed record AdminLiveAudioPlan
{
    /// <summary><c>copy</c>, <c>transcode</c>, or <c>none</c> for a stream without audio.</summary>
    public string Action { get; init; } = "";
    public string? Codec { get; init; }
    public int? Channels { get; init; }
}

/// <summary>Why the server changes a stream: a stable code, and the fact behind it.</summary>
public sealed record AdminLiveReason
{
    public string Code { get; init; } = "";
    public string? Value { get; init; }
}

public sealed record AdminLiveHealth
{
    public long? OutputBitrateKbps { get; init; }
    public long Epochs { get; init; }
    public long Redials { get; init; }
    public double? Speed { get; init; }
}

public sealed record AdminLiveReplan
{
    public string From { get; init; } = "";
}
