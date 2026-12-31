using System.Text.RegularExpressions;
using SiloPlayer.Core.Localization;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>What stands at one place of the sentence over the rules: words, or one of its three controls.</summary>
public enum AdminTvSentencePlace { Words, Scope, Libraries, Match, LineBreak }

public readonly record struct AdminTvSentencePart(AdminTvSentencePlace Place, string Text);

/// <summary>
/// The English of what a virtual channel plays and how: official <c>web.admin.tv.*</c> messages of silo-server
/// cd3a4e46d89a192bf62cc5f32da2b9dc5d6ee565, without that prefix. A key that is not in the table is looked up as it is written.
/// </summary>
public static partial class AdminTvScheduleText
{
    /// <summary>Between two facts on one line.</summary>
    public const string Separator = " \u00B7 ";

    private static readonly IReadOnlyDictionary<string, string> English = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["builder.episodes.all"] = "All episodes",
        ["builder.episodes.mentioning"] = "Only mentioning {words}",
        ["builder.episodes.noSpecials"] = "No specials",
        ["builder.episodes.only"] = "Episode title or description contains",
        ["builder.episodes.onlyExample"] = "Christmas, holiday",
        ["builder.episodes.onlyHelp"] = "Separate words with commas; any match plays, and movies aren’t affected.",
        ["builder.episodes.specials"] = "Include specials",
        ["builder.episodes.title"] = "Episodes",
        ["builder.how.addedHelp"] = "By the date a title joined your library, not its release date.",
        ["builder.how.balance"] = "How often shows play",
        ["builder.how.balanceEqual"] = "Equal turns",
        ["builder.how.balanceEqualHelp"] = "Movies share one turn, and longer episodes still get more airtime.",
        ["builder.how.balanceEqualShows"] = "Longer episodes still get more airtime.",
        ["builder.how.balanceLength"] = "More episodes, more often",
        ["builder.how.balanceLengthHelp"] = "A show with 200 episodes plays more often than one with 10.",
        ["builder.how.collectionGone"] = "Collection order needs one manual or synced collection as the only pick.",
        ["builder.how.collectionHelp"] = "Follows the collection’s list, playing each show in full.",
        ["builder.how.date"] = "By release date",
        ["builder.how.dateHelp"] = "Follows release and air dates across all titles.",
        ["builder.how.direction"] = "Start with",
        ["builder.how.episodes"] = "{count, plural, one {{count_text} episode} other {{count_text} episodes}}",
        ["builder.how.episodesOnlyHelp"] = "Any episode can come next.",
        ["builder.how.everythingHelp"] = "Any movie or episode can come next.",
        ["builder.how.fixedOrder"] = "This channel repeats one order until your next schedule change.",
        ["builder.how.freshOrder"] = "The order changes each time through.",
        ["builder.how.help"] = "What’s on now plays to its end unless you replace it when you save.",
        ["builder.how.moviesOnlyHelp"] = "Any movie can come next.",
        ["builder.how.oneShowHelp"] = "After the last episode, the show starts over.",
        ["builder.how.perTurn"] = "Episodes per turn",
        ["builder.how.perTurnHelp"] = "Two-part episodes always play together.",
        ["builder.how.perTurnLater"] = "Two-part episodes play together after your next schedule change.",
        ["builder.how.redrawStart"] = "Pick another starting episode",
        ["builder.how.reshuffled"] = "The preview shows the new order; save to use it.",
        ["builder.how.shows"] = "Shuffle shows, episodes in order",
        ["builder.how.showsHelp"] = "Shows take turns, with movies mixed in.",
        ["builder.how.showsOnlyHelp"] = "Shows take turns.",
        ["builder.how.start"] = "Shows start at",
        ["builder.how.startFirst"] = "First episode",
        ["builder.how.startHelp"] = "Applies only to shows that haven’t aired here yet.",
        ["builder.how.startRandom"] = "Random episode",
        ["builder.how.title"] = "How it plays",
        ["builder.order.added"] = "Recently added first",
        ["builder.order.collectionOrder"] = "Collection order",
        ["builder.order.newestFirst"] = "Newest first",
        ["builder.order.oldestFirst"] = "Oldest first",
        ["builder.order.reshuffle"] = "Reshuffle",
        ["builder.order.shuffle"] = "Shuffle everything",
        ["builder.plays.allLibraries"] = "all video libraries",
        ["builder.plays.needsResave"] = "This channel uses a legacy Smart collection rule and has no active schedule. Save to update it.",
        ["builder.plays.rules"] = "Rules",
        ["builder.plays.unfinished"] = "{count, plural, one {{count_text} incomplete rule is ignored until filled in.} other {{count_text} incomplete rules are ignored until filled in.}}",
        ["builder.preview.airtime"] = "Most airtime: {list}",
        ["builder.preview.days"] = "{days} days",
        ["builder.preview.emptyHelp"] = "Choose what plays below to see the schedule.",
        ["builder.preview.emptyTitle"] = "Nothing to play yet",
        ["builder.preview.firstRepeat"] = "First repeat after {length}: {title}",
        ["builder.preview.heading"] = "Preview",
        ["builder.preview.hide"] = "Hide preview",
        ["builder.preview.itemCount"] = "{count, plural, one {{count_text} movie or episode} other {{count_text} movies and episodes}}",
        ["builder.preview.laneLabel"] = "Next 24 hours preview",
        ["builder.preview.length"] = "{length} of programs",
        ["builder.preview.movies"] = "Movies",
        ["builder.preview.next"] = "Next program",
        ["builder.preview.noRepeat"] = "No repeats for 14 days",
        ["builder.preview.nothingFix"] = "Loosen the rules, seasons or episode words, or pick something else.",
        ["builder.preview.nothingNoFiles"] = "Matching titles have no playable files in the selected libraries.",
        ["builder.preview.nothingTitle"] = "Nothing matches",
        ["builder.preview.overLimitNote"] = "Only the titles in your library longest are scheduled; add a rule or pick fewer libraries to fit them all.",
        ["builder.preview.overLimitTitle"] = "More than {limit} files match",
        ["builder.preview.overLimitTitles"] = "{count, plural, one {{count_text} total title matches.} other {{count_text} total titles match.}}",
        ["builder.preview.previous"] = "Previous program",
        ["builder.preview.share"] = "{title} {share}",
        ["builder.preview.show"] = "Show preview",
        ["builder.preview.titleCount"] = "{count, plural, one {{count_text} title} other {{count_text} titles}}",
        ["builder.preview.titles"] = "{count, plural, one {{count_text} title matches} other {{count_text} titles match}}",
        ["builder.preview.updating"] = "Updating…",
        ["builder.save.needsPick"] = "Pick a show or library collection, or add a rule.",
        ["builder.plays.librariesGone"] = "The libraries this channel plays from were deleted. Choose which libraries it should play from now.",
        ["builder.plays.someLibrariesGone"] = "A library this channel played from was deleted. It keeps playing from the others.",
        ["builder.sources.add"] = "Add shows or library collections",
        ["builder.sources.addPlaceholder"] = "Search by name",
        ["builder.sources.added"] = "Added",
        ["builder.sources.allSeasons"] = "All seasons",
        ["builder.sources.allSeasonsNew"] = "All seasons, including new ones",
        ["builder.sources.collections"] = "Library collections",
        ["builder.sources.matchAll"] = "all of these",
        ["builder.sources.matchAny"] = "any of these",
        ["builder.sources.matchLabel"] = "Include titles in",
        ["builder.sources.newSynced"] = "Create synced collection",
        ["builder.sources.noneFound"] = "Nothing found; try the full name.",
        ["builder.sources.picked"] = "Picked shows and collections",
        ["builder.sources.remove"] = "Remove {name}",
        ["builder.sources.season"] = "Season {number}",
        ["builder.sources.seasons"] = "Seasons {list}",
        ["builder.sources.seasonsOf"] = "Seasons of {name}:",
        ["builder.sources.series"] = "Series",
        ["builder.sources.seriesFull"] = "Maximum {limit} series per channel",
        ["builder.sources.show"] = "Show",
        ["builder.sources.specials"] = "Specials",
        ["builder.sources.title"] = "Sources",
        ["builder.sources.typeToFind"] = "Keep typing the full name.",
        ["builder.sources.unusable"] = "Differs by viewer or holds single episodes",
        ["builder.versions.any"] = "Any version",
        ["builder.versions.anyHelp"] = "Schedules every movie and episode that matches, including those only in 4K.",
        ["builder.versions.has4k"] = "Has 4K",
        ["builder.versions.has4kHelp"] = "Schedules only movies and episodes with a 4K version. Viewers can still get a smaller version when there is one.",
        ["builder.versions.skip4k"] = "Skip 4K-only",
        ["builder.versions.skip4kHelp"] = "Leaves out movies and episodes that exist only in 4K. Viewers can still watch in 4K when there’s a 4K version.",
        ["builder.versions.title"] = "Available versions",
        ["builder.what.filters"] = "Rules",
        ["builder.what.filtersAll"] = "Every title in your libraries that matches plays.",
        ["builder.what.filtersNone"] = "Add a rule to play every title that matches it.",
        ["builder.what.filtersOptional"] = "Optional: add a rule to play only some of what you picked.",
        ["builder.what.filtersPicked"] = "Only what you picked above that also matches plays.",
        ["builder.what.noFilters"] = "No rules yet.",
        ["builder.what.title"] = "What plays",
        ["collections.loadFailed"] = "Could not load collections.",
        ["libraries.loadFailed"] = "Could not load libraries.",
        ["rule.collection.label"] = "Library collection",
        ["rule.collection.unknown"] = "Collection {id}",
        ["rule.ordering.label"] = "Playback order",
        ["rule.ordering.seedLabel"] = "Shuffle order",
        ["rule.preview.busy"] = "Server is busy. Retrying in {seconds} seconds.",
        ["rule.preview.failed"] = "Could not preview this rule.",
        ["rule.preview.loading"] = "Building preview…",
        ["rule.preview.stillBusy"] = "Server is still busy; preview unavailable.",
        ["rule.preview.tryAgain"] = "Try again",
        ["rule.sentenceAll"] = "<w>Play</w> <scope></scope> <w>from</w> <libraries></libraries>{rules, select, yes {<break></break><w>that match</w> <match></match> <w>of these:</w>} other {}}",
        ["rule.sentenceNamed"] = "<w>Play</w> <scope></scope> <w>from the</w> <libraries></libraries> <w>{count, plural, one {library} other {libraries}}</w>{rules, select, yes {<break></break><w>that match</w> <match></match> <w>of these:</w>} other {}}",
        ["rule.sentencePicked"] = "<w>Play</w> <scope></scope> <w>from the</w> <libraries></libraries>{rules, select, yes {<break></break><w>that match</w> <match></match> <w>of these:</w>} other {}}",
        ["rule.series.searchFailed"] = "Search failed. Try again.",
        ["rule.series.unknown"] = "Series {id}",
        ["rule.whatChannelPlays"] = "Channel schedule",
        ["warning.scheduleCapped"] = "Short runtimes caused the schedule to cap before the usual 14 days. It extends automatically over time.",
    };

    internal static IReadOnlyDictionary<string, string> Messages => English;

    public static string T(string key, params (string Name, object? Value)[] values)
    {
        var args = values.ToDictionary(value => value.Name, value => value.Value, StringComparer.Ordinal);
        return English.TryGetValue(key, out var pattern) ? AdminText.Format(pattern, args) : AppStrings.Get(key, args, fallback: key);
    }

    /// <summary>A message with a count, printed in the interface's digits.</summary>
    public static string Counted(string key, long count) => T(key, ("count", count), ("count_text", AdminText.FormatNumber(count)));

    /// <summary>A number that names something, such as a season: without separators.</summary>
    public static string Plain(int number) => number.ToString(AppStrings.FormatCulture);

    /// <summary>
    /// The sentence over the rules, in the order it reads: "Play [movies and shows] from the [Films, TV] libraries", and with a rule, on a line of its
    /// own, "that match [all] of these:".
    /// </summary>
    /// <param name="libraries">How many libraries are picked.</param>
    /// <param name="named">One of them at least is known by its name, so the names stand where the control is.</param>
    public static IReadOnlyList<AdminTvSentencePart> Sentence(int libraries, bool named, bool rules)
    {
        var text = T(named ? "rule.sentenceNamed" : libraries > 0 ? "rule.sentencePicked" : "rule.sentenceAll", ("count", libraries), ("rules", rules ? "yes" : "no"));
        return [.. SentenceTag().Matches(text).Select(match => match.Groups["words"] is { Success: true } words
            ? new AdminTvSentencePart(AdminTvSentencePlace.Words, words.Value)
            : new AdminTvSentencePart(match.Groups["control"].Value switch
            {
                "scope" => AdminTvSentencePlace.Scope,
                "libraries" => AdminTvSentencePlace.Libraries,
                "match" => AdminTvSentencePlace.Match,
                _ => AdminTvSentencePlace.LineBreak,
            }, ""))];
    }

    [GeneratedRegex("<w>(?<words>.*?)</w>|<(?<control>scope|libraries|match|break)></\\k<control>>", RegexOptions.CultureInvariant)]
    private static partial Regex SentenceTag();
}
