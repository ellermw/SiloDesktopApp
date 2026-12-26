namespace SiloPlayer.Core.Models.Playback;

// Watch Companion documents (official API v2: getWatchCompanionCapability, getWatchDialogueLines, getWatchCompanion,
// requestWatchCompanionRecap, listWatchCompanionEarlier, askWatchCompanion). Text in them comes from subtitles or from the
// server's AI provider: show it as text only, and never log it. They are classes, so printing one names only its type.

/// <summary>Whether this server offers the Watch Companion to the viewer, and which of its parts answer.</summary>
public sealed class WatchCompanionCapability
{
    public const string AvailableState = "available";
    /// <summary>The desktop's own answer for a server that has no such document.</summary>
    public const string UnsupportedState = "unsupported";

    public string State { get; set; } = "";
    public bool Allowed { get; set; }
    public bool JustSaid { get; set; }
    public bool Recaps { get; set; }
    /// <summary>Absent on a server without Ask, which then offers none.</summary>
    public bool? Ask { get; set; }
    public string? TextProvider { get; set; }
    public string? Revision { get; set; }

    public bool IsAvailable => State == AvailableState && Allowed;
}

/// <summary>The states of a recap section, its translation and the "Just said" lines, as the server sends them.</summary>
public static class WatchCompanionStates
{
    public const string NotStarted = "not_started", Preparing = "preparing", Ready = "ready", Empty = "empty",
        Failed = "failed", Off = "off", NoSubtitles = "no_subtitles";
    public const string NothingEarlier = "nothing_earlier", NotAnEpisode = "not_an_episode", NotAPremiere = "not_a_premiere";
}

/// <summary>The last lines said before a playhead.</summary>
public sealed class WatchDialogueLines
{
    public string State { get; set; } = "";
    public List<WatchDialogueLine> Lines { get; set; } = [];
    public string? Language { get; set; }
    /// <summary>True when <see cref="Language"/> is not the viewer's first choice.</summary>
    public bool Fallback { get; set; }
}

public sealed class WatchDialogueLine
{
    public string Text { get; set; } = "";
    public double StartSeconds { get; set; }
    public double EndSeconds { get; set; }
}

/// <summary>Where the recaps of the playing file stand.</summary>
public sealed class WatchCompanionSections
{
    /// <summary>True when the viewer finished the previous episode in the last 12 hours: no start chip.</summary>
    public bool ChipHidden { get; set; }
    public bool EarlierAvailable { get; set; }
    public WatchRecapSection Previously { get; set; } = new();
    public WatchRecapSection LastSeason { get; set; } = new();
    /// <summary>Present only when the read named a paused point.</summary>
    public WatchRecapSection? SoFar { get; set; }
}

public sealed class WatchRecapSection
{
    public string State { get; set; } = "";
    public string? Reason { get; set; }
    public double? RetryAfterSeconds { get; set; }
    public string? Language { get; set; }
    public List<WatchRecapBullet>? Bullets { get; set; }
    public List<WatchSoFarEvent>? Events { get; set; }
    public WatchRecapRange? Range { get; set; }
    public WatchTranslation? Translation { get; set; }
    /// <summary>On "So far": the point the events stand for, which can be earlier than the one asked for.</summary>
    public double? UpToSeconds { get; set; }
    public bool? Exact { get; set; }
}

public sealed class WatchRecapBullet
{
    public string Text { get; set; } = "";
    public WatchRecapEpisode? Episode { get; set; }
    /// <summary>The subtitle line it rests on; absent when it rests on an episode description.</summary>
    public WatchRecapLine? Line { get; set; }
}

public sealed class WatchSoFarEvent
{
    public string Text { get; set; } = "";
    public WatchRecapLine? Line { get; set; }
}

public sealed class WatchRecapEpisode
{
    public string Id { get; set; } = "";
    public int Season { get; set; }
    public int Number { get; set; }
    public string? Title { get; set; }
}

public sealed class WatchRecapLine
{
    public string Text { get; set; } = "";
    public double StartSeconds { get; set; }
}

public sealed class WatchRecapRange
{
    public int Season { get; set; }
    public int FirstEpisode { get; set; }
    public int LastEpisode { get; set; }
    public int EpisodeCount => LastEpisode - FirstEpisode + 1;
}

public sealed class WatchTranslation
{
    public string State { get; set; } = "";
    public string? Language { get; set; }
}

/// <summary>A page of the episodes before the ones "Previously on" covers, newest first.</summary>
public sealed class WatchEarlierEpisodes
{
    public List<WatchEarlierEpisode> Items { get; set; } = [];
    public WatchEarlierPage? Page { get; set; }
}

public sealed class WatchEarlierPage
{
    public bool HasMore { get; set; }
    public string? NextCursor { get; set; }
}

public sealed class WatchEarlierEpisode
{
    public WatchRecapEpisode Episode { get; set; } = new();
    public List<WatchSoFarEvent>? Events { get; set; }
    public string? Synopsis { get; set; }

    /// <summary>The episode's stored events, else its description, as the rows a recap shows.</summary>
    public IReadOnlyList<WatchRecapBullet> ToBullets() =>
        Events is { } events ? [.. events.Select(item => new WatchRecapBullet { Text = item.Text, Episode = Episode, Line = item.Line })]
        : string.IsNullOrEmpty(Synopsis) ? []
        : [new WatchRecapBullet { Text = Synopsis, Episode = Episode }];
}

/// <summary>The answer to one question. It is never stored, logged or cached.</summary>
public sealed class WatchAnswer
{
    public string State { get; set; } = "";
    public double? RetryAfterSeconds { get; set; }
    public string? Answer { get; set; }
    public List<WatchAnswerSource> Sources { get; set; } = [];
    public WatchAnswerCoverage Coverage { get; set; } = new();
}

public sealed class WatchAnswerSource
{
    public int N { get; set; }
    public string FileId { get; set; } = "";
    public string ContentId { get; set; } = "";
    public int? Season { get; set; }
    public int? Episode { get; set; }
    public int? Part { get; set; }
    public double StartSeconds { get; set; }
    public string Text { get; set; } = "";
}

public sealed class WatchAnswerCoverage
{
    public int EpisodesTotal { get; set; }
    public int EpisodesRead { get; set; }
    public bool Partial { get; set; }
    /// <summary><c>ready</c>, <c>preparing</c>, <c>none</c> or <c>failed</c>.</summary>
    public string PlayingSubtitles { get; set; } = "";
}
