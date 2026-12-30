using System.Text.Json;

namespace SiloPlayer.Core.Models.LiveTv;

// What the live channel player reads of the server's TV routes. The guide has its own
// models on purpose: these carry only what playing a channel needs, and every member but
// an id may be absent.

/// <summary><c>GET /api/v2/tv/capabilities</c>: whether the acting profile has Live TV, and what a player may send.</summary>
public sealed record TvPlayCapabilities
{
    public string? State { get; init; }
    public bool Allowed { get; init; }
    public List<string>? SupportedModes { get; init; }
    public double? TimeshiftWindowSeconds { get; init; }
    public bool? LiveHevc { get; init; }
    public bool? LiveDirect { get; init; }
    public bool? LiveQuickStart { get; init; }
    public bool? LiveStallReports { get; init; }
    public double? LiveBufferDefaultSeconds { get; init; }
    public string? Revision { get; init; }

    /// <summary>Tuner and playlist channels can be played here by this profile.</summary>
    public bool PlaysLive => Has("live");

    /// <summary>Channels made from the library can.</summary>
    public bool PlaysScheduled => Has("scheduled");

    /// <summary>There is a channel of some kind to open.</summary>
    public bool Plays => PlaysLive || PlaysScheduled;

    private bool Has(string mode) => State == "available" && Allowed && SupportedModes?.Contains(mode) == true;
}

/// <summary>A channel, as a list or its own read gives it.</summary>
public sealed record TvPlayChannel
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string? Number { get; init; }
    public string? Callsign { get; init; }
    public string? Mode { get; init; }
    public string? Group { get; init; }
    public string? Color { get; init; }
    public string? LogoUrl { get; init; }
    public string? LogoTone { get; init; }
    public string? Unplayable { get; init; }
    public bool Favorite { get; init; }
    public bool Listed { get; init; } = true;
    /// <summary>How the logo at <see cref="OnScreenLogoUrl"/> is drawn over a scheduled channel's picture; absent when none is.</summary>
    public TvPlayOnScreenLogo? OnScreenLogo { get; init; }
    public string? OnScreenLogoUrl { get; init; }
}

/// <summary>How the administrator has a channel's logo stand over its picture. The player draws it; it is never in a stream.</summary>
public sealed record TvPlayOnScreenLogo
{
    public bool Enabled { get; init; }
    /// <summary><c>top_left</c>, <c>top_right</c>, <c>bottom_left</c> or <c>bottom_right</c>.</summary>
    public string? Corner { get; init; }
    /// <summary><c>picture</c>: the corners of the fitted video. <c>screen</c>: of the whole player.</summary>
    public string? Anchor { get; init; }
    /// <summary><c>color</c>: as it is. <c>white</c>: every pixel white.</summary>
    public string? Style { get; init; }
    public double WidthPercent { get; init; }
    public double MarginXPercent { get; init; }
    public double MarginYPercent { get; init; }
    public double OpacityPercent { get; init; }
    /// <summary>How often it comes up, in seconds of the program's file; 0 keeps it up.</summary>
    public double EverySeconds { get; init; }
    public double ShowSeconds { get; init; }
    public bool AvoidCredits { get; init; }
    public bool ShowOnTune { get; init; }
}

public sealed record TvPlayPosition
{
    public int Offset { get; init; }
    public int Total { get; init; }
    public string? PreviousCursor { get; init; }
}

public sealed record TvPlayChannelList
{
    public List<TvPlayChannel>? Items { get; init; }
    public TvPlayPosition? Position { get; init; }
    public string? LineupRevision { get; init; }
}

/// <summary>One page of the channel list, by the place it opens at.</summary>
public sealed record TvPlayChannelQuery(int Limit)
{
    public string? Around { get; init; }
    public int? Offset { get; init; }
    public string? Cursor { get; init; }
    public string? Mode { get; init; }
}

/// <summary>A slot of a channel's schedule.</summary>
public sealed record TvPlayProgram
{
    public string Id { get; init; } = "";
    public string? ChannelId { get; init; }
    public DateTimeOffset StartAt { get; init; }
    public DateTimeOffset EndAt { get; init; }
    public string Title { get; init; } = "";
    public string? Subtitle { get; init; }
    public int? SeasonNumber { get; init; }
    public int? EpisodeNumber { get; init; }
    public int? Year { get; init; }
    public string? Rating { get; init; }
    public string? Kind { get; init; }
    public bool IsLive { get; init; }
    public bool IsNew { get; init; }
    public bool? IsPremiere { get; init; }
    public string? Listing { get; init; }
    public string? MediaItemId { get; init; }

    /// <summary>Time no guide listing covers: the channel plays as always, and there is no program to name.</summary>
    public bool IsUnlisted => Listing == "none";
}

/// <summary>What the catalog says of the item a slot plays.</summary>
public sealed record TvPlaySummary
{
    public string? MediaItemId { get; init; }
    public string? Type { get; init; }
    public string? Title { get; init; }
    public string? SeriesTitle { get; init; }
    public int? SeasonNumber { get; init; }
    public int? EpisodeNumber { get; init; }
    public int? Year { get; init; }
}

public sealed record TvPlaySlot
{
    public TvPlayProgram Program { get; init; } = new();
    public TvPlaySummary? Summary { get; init; }
}

public sealed record TvPlayOnNowItem
{
    public TvPlayChannel Channel { get; init; } = new();
    public TvPlaySlot? Now { get; init; }
    public string? Reason { get; init; }
    public TvPlaySlot? Next { get; init; }
    public List<TvPlaySlot>? Upcoming { get; init; }
}

public sealed record TvPlayOnNow
{
    public List<TvPlayOnNowItem>? Items { get; init; }
    public DateTimeOffset? ServerTime { get; init; }
    public string? LineupRevision { get; init; }
}

/// <summary>What the acting profile gets on a channel now. Asking starts nothing.</summary>
public sealed record TvPlayTune
{
    public string? Status { get; init; }
    public string? Mode { get; init; }
    public DateTimeOffset ServerTime { get; init; }
    public string? LineupRevision { get; init; }
    public string? FileId { get; init; }
    public string? MediaItemId { get; init; }
    public double? StartPositionSeconds { get; init; }
    public DateTimeOffset? SlotEndAt { get; init; }
    public TvPlayProgram? Program { get; init; }
    public string? Reason { get; init; }
    public double? RetryAfterSeconds { get; init; }
}

/// <summary>What one start of a live session asks for: a repeat of the same start sends the same.</summary>
public sealed record TvPlaySessionStart(string InstallationId, string PlayerInstanceId, string AttemptId,
    IReadOnlyDictionary<string, object?> ClientCapabilities, string? ReplaceSessionId = null, int? MaxTimeshiftWindowSeconds = null);

/// <summary>How often a session's picture stopped to wait for more, and for how long in all.</summary>
public readonly record struct TvPlayStalls(int Count, long Ms);

/// <summary>A refusal that came after the start was answered <c>starting</c>: the problem the start would have had.</summary>
public sealed record TvPlaySessionRefusal
{
    public string? Type { get; init; }
    public string? Code { get; init; }
    public double? RetryAfterSeconds { get; init; }
}

public sealed record TvPlayInventory
{
    public List<string>? Captions { get; init; }
}

public static class TvPlaySessionStates
{
    public const string Starting = "starting";
    public const string Ready = "ready";
    public const string Reconnecting = "reconnecting";
    public const string Ended = "ended";
}

/// <summary>
/// A live session. Both delivery addresses carry the session's grant in the path. Never log or
/// show either of them. <see cref="ToString"/> deliberately omits them.
/// </summary>
public sealed record TvPlaySession
{
    public string Id { get; init; } = "";
    public string? ChannelId { get; init; }
    public string State { get; init; } = "";
    public string? MasterUrl { get; init; }
    public string? Delivery { get; init; }
    public string? StreamUrl { get; init; }
    public bool IsDirect => Delivery == "direct";
    public string? MediaUrl => IsDirect ? StreamUrl : MasterUrl;
    public double HeartbeatIntervalSeconds { get; init; } = 15;
    public double TimeshiftWindowSeconds { get; init; }
    public double? LiveOffsetSeconds { get; init; }
    public TvPlayInventory? Inventory { get; init; }
    public string? EndReason { get; init; }
    public TvPlaySessionRefusal? Refusal { get; init; }
    public DateTimeOffset? WindowStart { get; init; }
    /// <summary>What the server does with the stream and why. For display only; nothing is decided from it.</summary>
    public JsonElement? Playback { get; init; }

    public bool HasEnded => State == TvPlaySessionStates.Ended;

    /// <summary>The player is given the source's own HEVC.</summary>
    public bool IsHevc
    {
        get
        {
            try
            {
                return Playback is { ValueKind: JsonValueKind.Object } playback
                    && playback.TryGetProperty("video", out var video) && video.ValueKind == JsonValueKind.Object
                    && video.TryGetProperty("codec", out var codec) && codec.ValueKind == JsonValueKind.String
                    && codec.GetString() == "hevc";
            }
            catch (InvalidOperationException) { return false; } // Lookup can unescape malformed property names too.
        }
    }

    public override string ToString() => $"TvPlaySession {{ Id = {Id}, Channel = {ChannelId}, State = {State}, EndReason = {EndReason} }}";
}
