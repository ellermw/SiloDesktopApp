using System.Globalization;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Playback;

namespace SiloPlayer.Core.Services.WatchCompanion;

/// <summary>A label with a dimmer part in it: "Previously on" and "· S1 · E1–E3".</summary>
public readonly record struct CompanionLabel(string Before, string Sub = "", string After = "")
{
    public string Text => Before + Sub + After;
}

/// <summary>Where the viewer was: an episode, or a part of a film split across files.</summary>
public readonly record struct CompanionPlace(int? Season, int? Episode, int Part);

/// <summary>
/// The words for every state of the companion (official <c>web.player.companion.*</c>). Season, episode and part numbers are plain
/// digits in every language, as in the rest of the player.
/// </summary>
public static class WatchCompanionText
{
    private const string Root = "web.player.companion.";

    // -- The panel --

    public static string Title => T("title", "Watch Companion");
    public static string CloseButton => AppStrings.Get("web.ui.close", fallback: "Close");
    public static string TabsLabel => T("tabs.label", "Watch Companion sections");
    public static string Tab(CompanionTab tab) => tab switch
    {
        CompanionTab.Previously => T("tabs.previously", "Previously on"),
        CompanionTab.SoFar => T("tabs.soFar", "So far"),
        CompanionTab.Ask => T("tabs.ask", "Ask"),
        _ => T("tabs.justSaid", "Just said"),
    };

    /// <summary>A playback position as m:ss, or h:mm:ss from one hour on.</summary>
    public static string Time(double seconds)
    {
        var whole = double.IsFinite(seconds) ? (long)Math.Floor(Math.Clamp(seconds, 0, int.MaxValue)) : 0;
        return whole >= 3600
            ? string.Create(CultureInfo.InvariantCulture, $"{whole / 3600}:{whole % 3600 / 60:00}:{whole % 60:00}")
            : string.Create(CultureInfo.InvariantCulture, $"{whole / 60}:{whole % 60:00}");
    }

    // -- Just said --

    /// <param name="language">The name of the language the lines are in, when it is not the viewer's first choice.</param>
    public static string JustSaidScope(int at, string? language) => language == null
        ? T("justSaid.scope", "Before {time}", ("time", Time(at)))
        : T("justSaid.scopeFallback", "Before {time} · From {language} subtitles", ("time", Time(at)), ("language", language));

    public static string JustSaidNotice(JustSaidBody body) => body switch
    {
        JustSaidBody.Failed => T("justSaid.failed", "Couldn’t read subtitles for this video. Try again later."),
        JustSaidBody.NoSubtitles => NoSubtitles,
        JustSaidBody.Empty => T("justSaid.empty", "Nothing said in the last 30 seconds."),
        _ => ReadingSubtitles,
    };

    public static string JustSaidFooter(bool canSeek) => canSeek ? T("justSaid.hint", "Select a line to replay.") : GuestNote;
    public static string GuestNote => T("justSaid.guestNote", "Only the host can seek in a Watch Party.");
    public static string Replay(double seconds, string line) =>
        T("justSaid.replayAria", "Replay from {time}: “{line}”", ("time", Time(seconds)), ("line", line));
    private static string ReadingSubtitles => T("justSaid.preparing", "Reading subtitles…");
    private static string NoSubtitles => T("justSaid.noSubtitles", "No text subtitles for this video.");

    // -- Previously on, Last season and the earlier episodes --

    public static string PreviouslyScope(RecapSpan? span) => span is not { } shown ? ""
        : shown.First == shown.Last ? T("previously.scopeEpisode", "Season {season} · Episode {episode}", ("season", Code(shown.Season)), ("episode", Code(shown.First)))
        : T("previously.scopeRange", "Season {season} · Episodes {first}–{last}", ("season", Code(shown.Season)), ("first", Code(shown.First)), ("last", Code(shown.Last)));

    /// <summary>What to say about a recap with no bullets, or null when it has some.</summary>
    public static string? Notice(RecapNotice notice, bool lastSeason) => notice switch
    {
        RecapNotice.None => null,
        RecapNotice.Preparing => lastSeason ? T("state.preparingLastSeason", "Writing last season’s recap…") : T("state.preparingPreviously", "Getting earlier episodes ready…"),
        RecapNotice.Off => RecapsOff,
        RecapNotice.NothingEarlier => T("state.nothingEarlier", "Nothing earlier in this season."),
        RecapNotice.NoEarlierSeason => T("state.noEarlierSeason", "No earlier season to recap."),
        RecapNotice.NotAPremiere => T("state.notAPremiere", "Available on the first episode of a season."),
        _ => RecapFailed,
    };

    public static string RecapFailed => T("state.failed", "Couldn’t write a recap. Try again later.");
    private static string RecapsOff => T("state.off", "Recaps aren’t available for this library.");

    public static string EarlierButton => T("previously.earlierButton", "Earlier episodes");
    public static string EarlierLoading => T("previously.earlierLoading", "Loading earlier episodes…");
    public static string EarlierFailed => T("previously.earlierFailed", "Couldn’t load earlier episodes.");
    public static string EarlierEmpty => T("previously.earlierEmpty", "No earlier episodes available.");
    public static string BackToRecap => T("previously.backToRecap", "Back to recap");
    public static string EarlierScope(IReadOnlyList<WatchEarlierEpisode> items)
    {
        if (items.Count == 0) return "";
        int first = items.Min(item => item.Episode.Number), last = items.Max(item => item.Episode.Number);
        return first == last ? T("previously.earlierScopeEpisode", "Earlier episodes · E{episode}", ("episode", Code(first)))
            : T("previously.earlierScopeRange", "Earlier episodes · E{first}–E{last}", ("first", Code(first)), ("last", Code(last)));
    }

    public static string LastSeasonTitle(WatchRecapRange? range) => range == null ? T("lastSeason.title", "Last season")
        : AppStrings.Get("web.detail.seasons.numbered", new Dictionary<string, object?> { ["season"] = Code(range.Season) }, $"Season {Code(range.Season)}");
    public static string LastSeasonMeta(WatchRecapRange? range, bool open) => range == null ? ""
        : open ? Plural("lastSeason.expandedMeta", range.EpisodeCount, "Last episode · Hide", "Last # episodes · Hide")
        : Plural("lastSeason.collapsedMeta", range.EpisodeCount, "Last episode · Show", "Last # episodes · Show");

    /// <summary>The label at the end of a bullet: its episode, with the time of the subtitle line when it rests on one.</summary>
    public static string BulletLabel(WatchRecapBullet bullet, bool withSeason)
    {
        if (bullet.Episode is not { } episode) return "";
        string season = Code(episode.Season), number = Code(episode.Number);
        if (bullet.Line is { } line)
            return withSeason ? SeasonEpisodeTime(episode.Season, episode.Number, line.StartSeconds)
                : T("bullet.episodeTime", "E{episode} · {time}", ("episode", number), ("time", Time(line.StartSeconds)));
        return withSeason
            ? AppStrings.Get("web.player.hud.episode", new Dictionary<string, object?> { ["season"] = season, ["episode"] = number }, $"S{season} · E{number}")
            : AppStrings.Get("web.detail.episodes.partCode", new Dictionary<string, object?> { ["episode"] = number }, $"E{number}");
    }

    public static string EpisodeDescription => T("bullet.episodeDescription", "Episode description");
    public static string CitedLine(WatchRecapBullet bullet, bool withSeason)
    {
        var time = Time(bullet.Line?.StartSeconds ?? 0);
        var number = bullet.Episode is { } episode ? Code(episode.Number) : "";
        return withSeason && bullet.Episode is { } named
            ? T("bullet.citedLineSeason", "Subtitle line · S{season} · E{episode} · {time}", ("season", Code(named.Season)), ("episode", number), ("time", time))
            : T("bullet.citedLine", "Subtitle line · E{episode} · {time}", ("episode", number), ("time", time));
    }

    public static string SummaryFooter => T("footer.previously", "AI summary of subtitles. Select a line to check it.");
    public static string SoFarFooter(bool canSeek) => canSeek ? T("footer.soFar", "AI summary of subtitles. Select a moment to jump there.")
        : T("footer.plain", "AI summary of subtitles.");

    // -- Translation --

    /// <param name="language">The name of the language the recap was written in.</param>
    public static string TranslationNote(RecapTranslationState state, string language) => state switch
    {
        RecapTranslationState.Translating => T("translation.translating", "Translating recap…"),
        RecapTranslationState.Failed => T("translation.failed", "Couldn’t translate recap. Showing original."),
        RecapTranslationState.Translated => T("translation.from", "Translated from {language}", ("language", language)),
        _ => "",
    };

    /// <summary>The switch beside the note, or null where there is none.</summary>
    public static string? TranslationSwitch(RecapTranslationState state) => state switch
    {
        RecapTranslationState.Translated => T("translation.showOriginal", "Show original"),
        RecapTranslationState.Original => T("translation.showTranslation", "Show translation"),
        _ => null,
    };

    public static string OriginalFailed => T("translation.originalFailed", "Couldn’t load the original. Try again.");

    // -- So far --

    public static string SoFarScope(CompanionSoFar soFar, bool movie, bool splitFilm) => soFar.Body switch
    {
        SoFarBody.Events => !movie ? T("soFar.scopeEpisode", "This episode · Up to {time}", ("time", Time(soFar.UpToSeconds)))
            : splitFilm ? T("soFar.scopePart", "This part · Up to {time}", ("time", Time(soFar.UpToSeconds)))
            : T("soFar.scopeMovie", "This movie · Up to {time}", ("time", Time(soFar.UpToSeconds))),
        SoFarBody.Writing => !movie ? T("soFar.writingEpisode", "This episode · Writing…")
            : splitFilm ? T("soFar.writingPart", "This part · Writing…") : T("soFar.writingMovie", "This movie · Writing…"),
        _ => "",
    };

    /// <summary>The tab's words when it has no events, or under events of an earlier point; null when the events say it all.</summary>
    public static string? SoFarNotice(CompanionSoFar soFar) => soFar.Body switch
    {
        SoFarBody.Events => soFar.WritingUpTo is { } point ? T("soFar.writingUpTo", "Writing up to {time}…", ("time", Time(point)))
            : soFar.Refused ? RecapFailed : null,
        SoFarBody.TooEarly => T("soFar.tooEarly", "Available after 2:00."),
        SoFarBody.Writing or SoFarBody.Loading => T("state.preparingSoFar", "Writing recap…"),
        SoFarBody.Failed => RecapFailed,
        SoFarBody.Off => RecapsOff,
        SoFarBody.Empty when soFar.Section?.Reason == WatchCompanionStates.NoSubtitles => NoSubtitles,
        SoFarBody.Empty => T("state.nothingSoFar", "Nothing to recap yet."),
        _ => T("soFar.notStarted", "Pause for a moment to summarize what’s happened so far."),
    };

    public static string JumpTo(double seconds, string text) => T("soFar.seekAria", "Jump to {time}: {text}", ("time", Time(seconds)), ("text", text));

    // -- Ask --

    public static string AskPlaceholder => T("ask.placeholder", "Ask about what happened");
    public static string AskSend => T("ask.send", "Send question");
    public static string AskDisclosure(int position) => T("ask.disclosure",
        "Sends your question and subtitles up to {time} to your server’s AI provider. Silo does not save your questions.", ("time", Time(position)));
    public static string AskEmpty(int position, bool movie, bool laterPart) =>
        !movie ? T("ask.emptyEpisode", "Uses earlier episodes and this episode through {time}.", ("time", Time(position)))
        : laterPart ? T("ask.emptyPart", "Uses earlier parts and this part through {time}.", ("time", Time(position)))
        : T("ask.emptyMovie", "Uses this movie through {time}.", ("time", Time(position)));
    public static string AskSkippedEpisodes => T("ask.skippedEpisodes", "Answers can use any earlier episode, including ones you haven’t watched.");

    /// <summary>What to say about a question with no answer on screen: a line, and a smaller one under it.</summary>
    public static (string Text, string Detail) AskState(AskExchange exchange) => exchange.Phase switch
    {
        AskPhase.Sending => (T("ask.answering", "Finding an answer…"), ""),
        AskPhase.Preparing => (ReadingSubtitles, T("ask.preparingNote", "Nothing has been sent to the AI provider yet.")),
        AskPhase.Stopped => (T("ask.pollStoppedTitle", "Subtitles are still being prepared"), T("ask.pollStoppedBody", "Send again to ask from where you are now.")),
        AskPhase.Failed => exchange.Failure switch
        {
            AskFailure.RateLimited => (T("ask.rateLimitedTitle", "Too many questions"),
                Plural("ask.rateLimitedBody", "seconds", Math.Max(0, (int)Math.Ceiling(Math.Min(exchange.RetryAfterSeconds, int.MaxValue))),
                    "Try again in # second.", "Try again in # seconds.")),
            AskFailure.PositionMismatch => (T("ask.positionMismatch", "Silo couldn’t match where you are in the video. Try asking again."), ""),
            AskFailure.Off => (T("ask.off", "Ask isn’t available right now. An administrator can check AI and library settings."), ""),
            _ => (T("ask.failed", "Couldn’t get an answer. Try again in a moment."), ""),
        },
        _ => ("", ""),
    };

    public static string AskAnswerLabel => T("ask.answerLabel", "AI answer");
    public static string AskSources => T("ask.sourcesHeading", "Sources");
    public static string AskShowSource(int n) => T("ask.pinAria", "Show source {n}", ("n", Code(n)));

    /// <summary>With no earlier episode to read and no readable subtitles here there is no answer to show, only this.</summary>
    public static string? AskUnreadable(WatchAnswerCoverage coverage) => coverage.EpisodesTotal == 0 ? Unreadable(coverage) : null;

    /// <summary>How much of the story the answer rests on, when that is not all of it.</summary>
    public static string AskCoverage(WatchAnswerCoverage coverage, bool movie)
    {
        if (coverage.EpisodesTotal <= 0 || (!coverage.Partial && coverage.PlayingSubtitles == "ready")) return "";
        var arguments = new Dictionary<string, object?>
        {
            ["read"] = Number(coverage.EpisodesRead), ["total"] = coverage.EpisodesTotal, ["total_text"] = Number(coverage.EpisodesTotal),
        };
        var what = movie ? "part" : "episode";
        var count = AppStrings.Get(Root + (movie ? "ask.coverageParts" : "ask.coverageEpisodes"), arguments,
            $"Based on {Number(coverage.EpisodesRead)} of {Number(coverage.EpisodesTotal)} earlier {what}{(coverage.EpisodesTotal == 1 ? "" : "s")}.");
        return Unreadable(coverage) is { } unreadable ? $"{unreadable} {count}" : count;
    }

    private static string? Unreadable(WatchAnswerCoverage coverage) => coverage.PlayingSubtitles switch
    {
        "none" => NoSubtitles,
        "failed" => T("ask.subtitlesFailed", "Couldn’t read subtitles for this video."),
        _ => null,
    };

    public static string AskNoAnswer(double at, bool movie, bool laterPart) =>
        !movie ? T("ask.noAnswerEpisode", "The episodes so far don’t say. Ask about something that has already happened through {time}.", ("time", Time(at)))
        : laterPart ? T("ask.noAnswerPart", "The parts so far don’t say. Ask about something that has already happened through {time}.", ("time", Time(at)))
        : T("ask.noAnswerMovie", "The movie so far doesn’t say. Ask about something that has already happened through {time}.", ("time", Time(at)));

    public static string AskReplaying(double at, double line) =>
        T("ask.replayingBanner", "Answered at {time} · replaying {line_time}", ("time", Time(at)), ("line_time", Time(line)));
    public static string AskBackTo(double at) => T("ask.backToTime", "Back to {time}", ("time", Time(at)));

    /// <summary>Where a cited line is said.</summary>
    public static string AskPlace(WatchAnswerSource source, bool sameFile, bool movie, bool replaying)
    {
        var time = Time(source.StartSeconds);
        if (source.Part is { } part)
            return replaying ? T("ask.sourcePartReplaying", "Part {part} · {time} · Replaying", ("part", Code(part)), ("time", time))
                : T("ask.sourcePart", "Part {part} · {time}", ("part", Code(part)), ("time", time));
        if (!sameFile) return SeasonEpisodeTime(source.Season ?? 0, source.Episode ?? 0, source.StartSeconds);
        if (movie)
            return replaying ? T("ask.sourceMovieReplaying", "This movie · {time} · Replaying", ("time", time)) : T("ask.sourceMovie", "This movie · {time}", ("time", time));
        return replaying ? T("ask.sourceEpisodeReplaying", "This episode · {time} · Replaying", ("time", time)) : T("ask.sourceEpisode", "This episode · {time}", ("time", time));
    }

    /// <summary>The spoken name of a cited line that plays another file, from just before it.</summary>
    public static string AskPlay(WatchAnswerSource source)
    {
        var time = Time(CitedLinePlay.StartFor(source.StartSeconds));
        return source.Part is { } part
            ? T("ask.playPartAria", "Play Part {part} from {time}: “{line}”", ("part", Code(part)), ("time", time), ("line", source.Text))
            : T("ask.playEpisodeAria", "Play S{season} · E{episode} from {time}: “{line}”", ("season", Code(source.Season ?? 0)), ("episode", Code(source.Episode ?? 0)),
                ("time", time), ("line", source.Text));
    }

    // -- The start chip, the pause card and the way back --

    /// <param name="compact">Without the season, for a narrow player.</param>
    public static CompanionLabel Chip(CompanionChip chip, bool compact)
    {
        if (chip.LastSeason) return new(chip.Season is { } season ? LastSeasonRecap(season) : T("lastSeason.title", "Last season"));
        if (chip.Span is not { } span) return new(Tab(CompanionTab.Previously));
        var suffix = compact ? "Compact" : "";
        return span.First == span.Last
            ? Tagged($"startChip.previouslyEpisode{suffix}", compact ? "· E{episode}" : "· S{season} · E{episode}", "Previously on ",
                ("season", Code(span.Season)), ("episode", Code(span.First)))
            : Tagged($"startChip.previouslyRange{suffix}", compact ? "· E{first}–E{last}" : "· S{season} · E{first}–E{last}", "Previously on ",
                ("season", Code(span.Season)), ("first", Code(span.First)), ("last", Code(span.Last)));
    }

    public static string CardTitle => T("pauseCard.title", "Catch me up");
    public static CompanionLabel CardSoFar(CompanionSoFarRow row) => row.Preview == null
        ? Tagged("pauseCard.soFarWriting", "· Writing…", "So far ")
        : Tagged("pauseCard.soFarUpTo", "· Up to {time}", "So far ", ("time", Time(row.UpToSeconds)));
    public static CompanionLabel CardRecap(CompanionRecapRow row) => row.LastSeason ? new(LastSeasonRecap(row.Season))
        : row.Span is not { } span ? new(Tab(CompanionTab.Previously))
        : span.First == span.Last ? Tagged("pauseCard.previouslyEpisode", "· E{episode}", "Previously on ", ("episode", Code(span.First)))
        : Tagged("pauseCard.previouslyRange", "· E{first}–E{last}", "Previously on ", ("first", Code(span.First)), ("last", Code(span.Last)));
    /// <summary>The row's second line. Last season's own text is never shown unasked, so it says only how much there is.</summary>
    public static string CardRecapPreview(CompanionRecapRow row) => row.LastSeason
        ? Plural("pauseCard.lastSeasonMeta", row.EpisodeCount, "Last episode · Open to view", "Last # episodes · Open to view") : row.Preview ?? "";
    public static CompanionLabel CardLines(CompanionLinesRow row) =>
        Tagged("pauseCard.justSaidCount", row.Count == 1 ? "· {number} line" : "· {number} lines", "Just said ", ("count", row.Count), ("number", Number(row.Count)));

    public static string BackTo(CompanionPlace place, double seconds) => place is { Season: { } season, Episode: { } episode }
        ? T("backChip.episode", "Back to S{season} · E{episode} · {time}", ("season", Code(season)), ("episode", Code(episode)), ("time", Time(seconds)))
        : T("backChip.part", "Back to Part {part} · {time}", ("part", Code(place.Part)), ("time", Time(seconds)));

    // -- Formatting --

    private static string LastSeasonRecap(int season) => T("lastSeasonRecap", "Season {season} recap", ("season", Code(season)));
    private static string SeasonEpisodeTime(int season, int episode, double seconds) => T("bullet.seasonEpisodeTime", "S{season} · E{episode} · {time}",
        ("season", Code(season)), ("episode", Code(episode)), ("time", Time(seconds)));

    private static string Code(int number) => number.ToString(CultureInfo.InvariantCulture);
    private static string Number(int number) => number.ToString("N0", AppStrings.FormatCulture);

    private static string T(string key, string english, params (string Name, object? Value)[] values) =>
        AppStrings.Get(Root + key, Arguments(values), Fill(english, values));

    private static string Plural(string key, int count, string one, string other) => Plural(key, "count", count, one, other);
    private static string Plural(string key, string argument, int count, string one, string other) =>
        AppStrings.Get(Root + key, new Dictionary<string, object?> { [argument] = count }, (count == 1 ? one : other).Replace("#", Number(count)));

    private static CompanionLabel Tagged(string key, string sub, string before, params (string Name, object? Value)[] values)
    {
        if (!AppStrings.TryGetTagged(Root + key, Arguments(values), out var text, out var spans) || text == null)
            return new(before, Fill(sub, values));
        var tag = spans.FirstOrDefault(span => span.Name == "sub");
        return tag == null ? new(text) : new(text[..tag.Start], text.Substring(tag.Start, tag.Length), text[(tag.Start + tag.Length)..]);
    }

    private static Dictionary<string, object?>? Arguments((string Name, object? Value)[] values) =>
        values.Length == 0 ? null : values.ToDictionary(value => value.Name, value => value.Value, StringComparer.Ordinal);

    private static string Fill(string english, (string Name, object? Value)[] values)
    {
        foreach (var (name, value) in values) english = english.Replace("{" + name + "}", Convert.ToString(value, CultureInfo.InvariantCulture));
        return english;
    }
}
