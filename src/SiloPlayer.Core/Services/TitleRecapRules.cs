using System.Globalization;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Catalog;

namespace SiloPlayer.Core.Services;

/// <summary>One stop of the timeline: an earlier episode, what the recap says of it and what was noted in it.</summary>
public sealed record TitleRecapStop(TitleRecapEpisode Episode, IReadOnlyList<string> Summary, TitleRecapEarlierItem? Detail)
{
    /// <summary>Everything noted in the episode, else its description; empty when the stop does not open.</summary>
    public IReadOnlyList<TitleRecapSentence> Sentences
    {
        get
        {
            if (Detail?.Events is { } events) return events;
            if (Detail?.Synopsis is { Length: > 0 } synopsis) return [new TitleRecapSentence { Text = synopsis }];
            return [];
        }
    }
}

/// <summary>
/// What "Catch Me Up" shows and says, as the WebUI decides it (<c>useCatchMeUp</c>, <c>CatchMeUpDialog</c>,
/// <c>RecapTimeline</c>, <c>RecapNotice</c> at cd3a4e46d).
/// </summary>
public static class TitleRecapRules
{
    public static bool IsOn(TitleRecapCapability? capability) => capability is { State: "available", Recaps: true };

    /// <summary>A section there is something to say about: one that is neither empty nor off.</summary>
    public static bool HasRecap(TitleRecapSection? section) => section is { State.Length: > 0 } && section.State is not ("empty" or "off");

    public static bool HasAnyRecap(TitleRecapRead? read)
        => read != null && (HasRecap(read.SoFar) || HasRecap(read.Previously) || HasRecap(read.LastSeason));

    /// <summary>Whether a section, or its translation, is still being written.</summary>
    public static bool IsPreparing(TitleRecapSection? section)
        => section is { State: "preparing" } || section?.Translation is { State: "preparing" };

    public static bool IsResuming(TitleRecapTarget? target) => target is { ResumeSeconds: > 0 };

    /// <summary><c>m:ss</c>, or <c>h:mm:ss</c> from one hour.</summary>
    public static string Clock(double seconds)
    {
        var total = double.IsFinite(seconds) ? (long)Math.Floor(Math.Max(0, seconds)) : 0;
        var hours = total / 3600;
        var minutes = total / 60 % 60;
        var rest = total % 60;
        return hours > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{hours}:{minutes:D2}:{rest:D2}")
            : string.Create(CultureInfo.InvariantCulture, $"{minutes}:{rest:D2}");
    }

    private static string Text(string key, string english, params (string Name, object? Value)[] arguments)
        => AppStrings.Get(key, arguments.Length == 0 ? null : arguments.ToDictionary(pair => pair.Name, pair => pair.Value), english);

    /// <summary>The quiet line under the page's buttons; null when the server suggests no recap or there is nothing to name.</summary>
    public static string? OfferLine(TitleRecapRead? read, bool isMovie, TitleRecapPlayEpisode? episode)
    {
        if (!HasAnyRecap(read) || read!.Target is not { CatchUpSuggested: true } target) return null;
        if (isMovie)
        {
            if (!IsResuming(target)) return null;
            var time = Clock(target.ResumeSeconds);
            return Text("web.detail.catchMeUp.offerMovie", $"Recap up to {time}", ("time", time));
        }
        return episode?.Code is { Length: > 0 } code
            ? Text("web.detail.catchMeUp.offerEpisode", $"Catch up before {code}", ("code", code))
            : null;
    }

    public static string? Subtitle(TitleRecapTarget? target, bool isMovie, TitleRecapPlayEpisode? episode)
    {
        if (target == null) return null;
        var time = Clock(target.ResumeSeconds);
        if (isMovie)
            return IsResuming(target) ? Text("web.detail.catchMeUp.subtitleResumeMovie", $"Before you resume at {time}", ("time", time)) : null;
        if (episode?.Code is not { Length: > 0 } code) return null;
        if (IsResuming(target))
            return Text("web.detail.catchMeUp.subtitleResumeEpisode", $"Before you resume {code} at {time}", ("code", code), ("time", time));
        return EpisodeLabels.OwnTitle(episode.Episode, episode.Title) is { } title
            ? Text("web.detail.catchMeUp.subtitleEpisodeWithTitle", $"Before {code} · {title}", ("code", code), ("title", title))
            : Text("web.detail.catchMeUp.subtitleEpisode", $"Before {code}", ("code", code));
    }

    public static string PlayLabel(TitleRecapTarget? target, TitleRecapPlayEpisode? episode)
    {
        var resuming = IsResuming(target);
        if (episode?.Code is { Length: > 0 } code)
            return resuming ? Text("web.detail.catchMeUp.resumeEpisode", $"Resume {code}", ("code", code))
                : Text("web.detail.catchMeUp.playEpisode", $"Play {code}", ("code", code));
        return resuming ? Text("web.detail.actions.resume", "Resume") : Text("web.detail.actions.play", "Play");
    }

    /// <summary>The heading over the part Play resumes.</summary>
    public static string SoFarHeading(TitleRecapSection? soFar, TitleRecapTarget? target, bool isMovie, bool splitFilm,
        TitleRecapPlayEpisode? episode)
    {
        if (soFar?.Events is not { Count: > 0 }) return Text("web.player.companion.tabs.soFar", "So far");
        var time = Clock(soFar.UpToSeconds ?? target?.ResumeSeconds ?? 0);
        if (isMovie)
            return splitFilm
                ? Text("web.detail.catchMeUp.soFarPart", $"So far in this part · Up to {time}", ("time", time))
                : Text("web.detail.catchMeUp.soFarMovie", $"So far · Up to {time}", ("time", time));
        if (episode?.Episode is { } number)
        {
            var named = number.ToString(CultureInfo.InvariantCulture);
            return Text("web.detail.catchMeUp.currentEpisode", $"Episode {named}, up to {time}", ("episode", named), ("time", time));
        }
        return Text("web.detail.catchMeUp.soFarEpisode", $"So far in this episode · Up to {time}", ("time", time));
    }

    /// <summary>
    /// What a section without text says: it is being written, it failed or there is nothing to write. Null for a
    /// ready section. A section nobody has started reads as being written until the server refuses it.
    /// </summary>
    public static string? Notice(TitleRecapSection section, string kind, bool refused)
    {
        if (IsWriting(section, refused)) return WritingLabel(kind);
        return section.State switch
        {
            "ready" => null,
            "off" => Text("web.player.companion.state.off", "Recaps aren’t available for this library."),
            "empty" when section.Reason == "not_a_premiere" => Text("web.player.companion.state.notAPremiere", "Available on the first episode of a season."),
            "empty" => kind == TitleRecapSession.LastSeasonKind
                ? Text("web.player.companion.state.noEarlierSeason", "No earlier season to recap.")
                : Text("web.player.companion.state.nothingEarlier", "Nothing earlier in this season."),
            _ => FailedText,
        };
    }

    /// <summary>Whether a recap is being written, or about to be: one nobody has started counts until the server says no.</summary>
    public static bool IsWriting(TitleRecapSection? section, bool refused) => !refused && section?.State is "preparing" or "not_started";

    /// <summary>What the wait for a recap of this kind is called.</summary>
    public static string WritingLabel(string kind) => kind switch
    {
        TitleRecapSession.SoFarKind => Text("web.player.companion.state.preparingSoFar", "Writing recap…"),
        TitleRecapSession.LastSeasonKind => Text("web.player.companion.state.preparingLastSeason", "Writing last season’s recap…"),
        _ => Text("web.player.companion.state.preparingPreviously", "Getting earlier episodes ready…"),
    };

    public static string FailedText => Text("web.player.companion.state.failed", "Couldn’t write a recap. Try again later.");

    public static string NoSubtitlesText => Text("web.player.companion.justSaid.noSubtitles", "No text subtitles for this video.");

    /// <summary>
    /// The file lost its last text track (or never had one) and nothing earlier is left to tell: the dialog says so
    /// in one line. <paramref name="shown"/> is the read on screen, the original where the viewer asked for it.
    /// </summary>
    public static bool LostSubtitles(TitleRecapRead read, TitleRecapRead shown)
        => (read.SoFar?.Reason == NoSubtitlesReason || shown.SoFar?.Reason == NoSubtitlesReason)
            && (shown.Previously is null or { State: "empty" }) && !HasRecap(read.LastSeason);

    internal const string NoSubtitlesReason = "no_subtitles";
    private const int PointStepSeconds = 30;

    /// <summary>
    /// The line under the events of an earlier point: where those of the resume point stand. Null once the events
    /// shown are its own.
    /// </summary>
    public static (string Text, bool Writing)? StandIn(TitleRecapSection? soFar, bool refused, double resumeSeconds)
    {
        if (soFar == null || soFar.State == "ready") return null;
        if (!IsWriting(soFar, refused)) return (FailedText, false);
        // The server writes a point for each half minute.
        var time = Clock(resumeSeconds - resumeSeconds % PointStepSeconds);
        return (Text("web.player.companion.soFar.writingUpTo", $"Writing up to {time}…", ("time", time)), true);
    }

    /// <summary>
    /// The recaps whose translation the dialog speaks of: one for each different state among "Previously on" and
    /// "So far", so one that is translated cannot hide that the other is not, or could not be.
    /// </summary>
    public static IReadOnlyList<TitleRecapSection> TranslationRows(TitleRecapSection? previously, TitleRecapSection? soFar,
        Func<TitleRecapSection, string?> state)
    {
        var rows = new List<TitleRecapSection>(2);
        foreach (var wanted in (string[])["preparing", "failed", "ready"])
        {
            // A ready row needs a source language to offer the original switch.
            if (wanted == "ready" && string.IsNullOrWhiteSpace(previously?.Language)
                && soFar != null && !string.IsNullOrWhiteSpace(soFar.Language) && state(soFar) == wanted) rows.Add(soFar);
            else if (previously != null && state(previously) == wanted) rows.Add(previously);
            else if (soFar != null && state(soFar) == wanted) rows.Add(soFar);
        }
        return rows;
    }

    /// <summary>Whether a recap can be read, so the note about what wrote it stands under it. A closed group does not count.</summary>
    public static bool SummaryShown(TitleRecapRead? read, TitleRecapRead shown, bool lastSeasonOpen)
        => shown.SoFar?.Events is { Count: > 0 } || shown.Previously?.State == "ready"
            || lastSeasonOpen && read?.LastSeason is { State: "ready", Bullets.Count: > 0 };

    public static string LastSeasonTitle(TitleRecapRange? range)
        => range == null ? Text("web.player.companion.lastSeason.title", "Last season")
            : Text("web.detail.seasons.numbered", $"Season {range.Season}", ("season", range.Season));

    public static string? LastSeasonMeta(TitleRecapRange? range, bool open)
    {
        if (range == null) return null;
        var count = range.LastEpisode - range.FirstEpisode + 1;
        var verb = open ? "Hide" : "Show";
        var english = count == 1 ? $"Last episode · {verb}" : $"Last {count} episodes · {verb}";
        return Text(open ? "web.player.companion.lastSeason.expandedMeta" : "web.player.companion.lastSeason.collapsedMeta",
            english, ("count", count));
    }

    /// <summary>A row's episode and, when it rests on a line, the line's time.</summary>
    public static string BulletLabel(TitleRecapEpisode? episode, TitleRecapLine? line)
    {
        if (episode == null) return "";
        var code = EpisodeLabels.Code(episode.Season, episode.Number);
        if (line == null) return code;
        var time = Clock(line.StartSeconds);
        return Text("web.detail.catchMeUp.bulletTime", $"{code} · {time}", ("code", code), ("time", time));
    }

    public static string CitedLine(TitleRecapEpisode? episode, TitleRecapLine line)
    {
        var code = episode == null ? "" : EpisodeLabels.Code(episode.Season, episode.Number);
        var time = Clock(line.StartSeconds);
        return Text("web.detail.catchMeUp.citedLine", $"Subtitle line · {code} · {time}", ("code", code), ("time", time));
    }

    /// <summary>"Episode 3", with its title unless the title only says the same.</summary>
    public static string StopHeading(TitleRecapEpisode episode)
    {
        var number = episode.Number.ToString(CultureInfo.InvariantCulture);
        // An unmatched episode is titled "Episode 3" itself, in English whatever the interface's language.
        return episode.Title is { Length: > 0 } title && title != "Episode " + number
            ? Text("web.detail.catchMeUp.episodeTitled", $"Episode {number}: {title}", ("episode", number), ("title", title))
            : Text("web.detail.catchMeUp.episode", $"Episode {number}", ("episode", number));
    }

    /// <summary>The recap's episodes, oldest first: the ones it cites and the ones it read but left out.</summary>
    public static IReadOnlyList<TitleRecapStop> Timeline(IReadOnlyList<TitleRecapBullet>? bullets, IReadOnlyList<TitleRecapEarlierItem>? details)
    {
        var stops = new Dictionary<string, (TitleRecapEpisode Episode, List<string> Summary, TitleRecapEarlierItem? Detail)>(StringComparer.Ordinal);
        foreach (var detail in details ?? [])
            if (detail.Episode is { Id.Length: > 0 } episode) stops[episode.Id] = (episode, [], detail);
        foreach (var bullet in bullets ?? [])
        {
            if (bullet.Episode is not { Id.Length: > 0 } episode) continue;
            if (!stops.TryGetValue(episode.Id, out var stop)) stops[episode.Id] = stop = (episode, [], null);
            stop.Summary.Add(bullet.Text);
        }
        return stops.Values.OrderBy(stop => stop.Episode.Season).ThenBy(stop => stop.Episode.Number)
            .Select(stop => new TitleRecapStop(stop.Episode, stop.Summary, stop.Detail)).ToArray();
    }
}
