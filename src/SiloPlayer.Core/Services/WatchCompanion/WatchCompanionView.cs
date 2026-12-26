using SiloPlayer.Core.Models.Playback;

namespace SiloPlayer.Core.Services.WatchCompanion;

// What the player shows of the companion at one moment. Values only: a surface compares and applies them, and decides nothing.
// The records that carry subtitle or AI text print their type name alone, so no log line can hold it.

public enum CompanionTab { Previously, SoFar, JustSaid, Ask }

[Flags]
public enum CompanionTabs { None = 0, Previously = 1, SoFar = 2, JustSaid = 4, Ask = 8 }

public static class CompanionTabOrder
{
    private static readonly CompanionTab[] All = [CompanionTab.Previously, CompanionTab.SoFar, CompanionTab.JustSaid, CompanionTab.Ask];

    public static CompanionTabs Flag(this CompanionTab tab) => (CompanionTabs)(1 << (int)tab);
    public static bool Has(this CompanionTabs tabs, CompanionTab tab) => (tabs & tab.Flag()) != 0;
    /// <summary>The tabs in the order the rail shows them. One tab alone shows no rail.</summary>
    public static IReadOnlyList<CompanionTab> InOrder(this CompanionTabs tabs) => [.. All.Where(tab => tabs.Has(tab))];
}

/// <summary>The episodes a "Previously on" recap cites: one season, from its first to its last cited episode.</summary>
public readonly record struct RecapSpan(int Season, int First, int Last)
{
    /// <summary>The server sends no range for "Previously on", so this is what the viewer sees cited. Null when no bullet names an episode.</summary>
    public static RecapSpan? Of(IReadOnlyList<WatchRecapBullet>? bullets)
    {
        RecapSpan? span = null;
        foreach (var bullet in bullets ?? [])
            if (bullet.Episode is { } episode)
                span = span is { } held ? held with { First = Math.Min(held.First, episode.Number), Last = Math.Max(held.Last, episode.Number) }
                    : new(episode.Season, episode.Number, episode.Number);
        return span;
    }
}

/// <summary>What to say about a recap that has no bullets to show.</summary>
public enum RecapNotice { None, Preparing, Failed, Off, NothingEarlier, NoEarlierSeason, NotAPremiere }

/// <summary>What the foot of a recap says about its translation.</summary>
public enum RecapTranslationState
{
    None,
    /// <summary>The translation is being written; the original shows.</summary>
    Translating,
    /// <summary>The translation failed; the original shows.</summary>
    Failed,
    /// <summary>The translation shows, with a switch to the original.</summary>
    Translated,
    /// <summary>The original shows because the viewer asked for it, with a switch back.</summary>
    Original,
}

/// <param name="Language">The language the recap was written in.</param>
/// <param name="OriginalFailed">The viewer asked for the original and it could not be loaded; the translation still shows.</param>
public readonly record struct RecapTranslation(RecapTranslationState State, string? Language = null, bool OriginalFailed = false);

public enum JustSaidBody { Preparing, Failed, NoSubtitles, Empty, Lines }

/// <param name="At">The playhead the lines end before, in whole seconds.</param>
public sealed record CompanionJustSaid(int At, WatchDialogueLines? Answer, bool Failed)
{
    public JustSaidBody Body => Failed || Answer?.State == WatchCompanionStates.Failed ? JustSaidBody.Failed
        : Answer == null || Answer.State == WatchCompanionStates.Preparing ? JustSaidBody.Preparing
        : Answer.State == WatchCompanionStates.NoSubtitles ? JustSaidBody.NoSubtitles
        : Answer.Lines.Count == 0 ? JustSaidBody.Empty : JustSaidBody.Lines;
    /// <summary>The language to name when the lines are not in the viewer's first choice.</summary>
    public string? FallbackLanguage => Answer is { Fallback: true, Language.Length: > 0 } ? Answer.Language : null;
    public override string ToString() => nameof(CompanionJustSaid);
}

/// <summary>The closed or opened group on a season's first episode. Closed, it holds no text of last season.</summary>
/// <param name="Section">The opened group's recap, once it is there.</param>
public sealed record CompanionLastSeason(WatchRecapRange? Range, bool Open, WatchRecapSection? Section, RecapNotice Notice, RecapTranslation Translation)
{
    public override string ToString() => nameof(CompanionLastSeason);
}

/// <summary>The pages of episodes before the recap, in place of the recap while the viewer pages.</summary>
/// <param name="Failed">The last page asked for could not be loaded; the pages before it stay.</param>
public sealed record CompanionEarlier(IReadOnlyList<WatchEarlierEpisode> Items, bool Loading, bool Failed, bool HasMore)
{
    public override string ToString() => nameof(CompanionEarlier);
}

/// <param name="Section">The recap on screen: the translation, or the original once it was asked for and arrived.</param>
/// <param name="SummaryShown">A recap is on screen, so the footer stands under it.</param>
public sealed record CompanionPreviously(WatchRecapSection? Section, RecapNotice Notice, RecapSpan? Span, RecapTranslation Translation,
    bool EarlierAvailable, CompanionLastSeason? LastSeason, bool SummaryShown, CompanionEarlier? Earlier)
{
    public override string ToString() => nameof(CompanionPreviously);
}

public enum SoFarBody
{
    /// <summary>Before two minutes there is no "So far".</summary>
    TooEarly,
    /// <summary>The viewer has not paused for a moment yet.</summary>
    NotStarted,
    Events,
    Writing,
    Loading,
    Failed,
    Off,
    Empty,
}

/// <param name="Point">The paused point in whole seconds, or null before the first sustained pause.</param>
/// <param name="UpToSeconds">The point the events stand for.</param>
/// <param name="WritingUpTo">Under events of an earlier point: the point being written, else null.</param>
/// <param name="Refused">Under events of an earlier point: the point itself will not be written.</param>
public sealed record CompanionSoFar(int? Point, SoFarBody Body, WatchRecapSection? Section, double UpToSeconds, int? WritingUpTo,
    bool Refused, RecapTranslation Translation)
{
    public override string ToString() => nameof(CompanionSoFar);
}

/// <param name="Position">The playhead the disclosure names, in whole seconds.</param>
/// <param name="Exchange">The question asked last, or null before the first and after it was forgotten.</param>
public sealed record CompanionAsk(string Draft, bool CanSend, int Position, AskExchange? Exchange)
{
    public override string ToString() => nameof(CompanionAsk);
}

/// <summary>The start chip. <paramref name="LastSeason"/> says it opens last season's group.</summary>
/// <param name="Season">Last season's number, when the server gave it.</param>
public sealed record CompanionChip(bool LastSeason, RecapSpan? Span, int? Season);

/// <param name="Preview">The last event, or null while the recap is being written.</param>
public sealed record CompanionSoFarRow(double UpToSeconds, string? Preview)
{
    public override string ToString() => nameof(CompanionSoFarRow);
}

/// <param name="Preview">The first bullet. Never set for last season, whose text is not shown unasked.</param>
public sealed record CompanionRecapRow(bool LastSeason, RecapSpan? Span, int Season, int EpisodeCount, string? Preview)
{
    public override string ToString() => nameof(CompanionRecapRow);
}

public sealed record CompanionLinesRow(int Count, string Preview)
{
    public override string ToString() => nameof(CompanionLinesRow);
}

/// <summary>The "Catch me up" card of a sustained pause: So far, then a recap, then Just said. A row with nothing is absent.</summary>
public sealed record CompanionPauseCard(CompanionSoFarRow? SoFar, CompanionRecapRow? Recap, CompanionLinesRow? JustSaid)
{
    public override string ToString() => nameof(CompanionPauseCard);
}

/// <summary>Everything the player shows of the companion. Each tab's part is set only while that tab is on screen.</summary>
public sealed record WatchCompanionView
{
    public static WatchCompanionView Hidden { get; } = new();

    /// <summary>False: no button, panel, chip or card.</summary>
    public bool Available { get; init; }
    public bool Open { get; init; }
    public CompanionTabs Tabs { get; init; } = CompanionTabs.JustSaid;
    public CompanionTab ActiveTab { get; init; } = CompanionTab.JustSaid;
    /// <summary>False for a Watch Party guest: lines are text only.</summary>
    public bool CanSeek { get; init; } = true;
    /// <summary>True in a Watch Party, hosting or not: a line of another file is text only.</summary>
    public bool InRoom { get; init; }
    /// <summary>The server says the file playing is a movie, which has no earlier episodes.</summary>
    public bool Movie { get; init; }
    /// <summary>The file playing is one part of a film split across files.</summary>
    public bool SplitFilm { get; init; }
    /// <summary>That part is not the first.</summary>
    public bool LaterPart { get; init; }

    public CompanionPreviously? Previously { get; init; }
    public CompanionSoFar? SoFar { get; init; }
    public CompanionJustSaid? JustSaid { get; init; }
    public CompanionAsk? Ask { get; init; }
    public CompanionChip? Chip { get; init; }
    public CompanionPauseCard? Card { get; init; }

    public override string ToString() => nameof(WatchCompanionView);
}
