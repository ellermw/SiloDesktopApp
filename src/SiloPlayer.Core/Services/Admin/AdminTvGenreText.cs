using SiloPlayer.Core.Localization;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>
/// The English of "One channel per genre": official <c>web.admin.tv.*</c> messages of silo-server cd3a4e46d89a192bf62cc5f32da2b9dc5d6ee565,
/// without that prefix. A key that is not in the table is looked up as it is written.
/// </summary>
public static class AdminTvGenreText
{
    /// <summary>Shown where a genre has no number or no count.</summary>
    public const string None = "\u2014";

    private static readonly IReadOnlyDictionary<string, string> English = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["builder.bulk.colChannel"] = "Channel",
        ["builder.bulk.colCreate"] = "Create",
        ["builder.bulk.colMatches"] = "Matching titles",
        ["builder.bulk.colNumber"] = "Number",
        ["builder.bulk.counting"] = "Counting matching titles per genre\u2026",
        ["builder.bulk.create"] = "{count, plural, one {Create {count_text} channel} other {Create {count_text} channels}}",
        ["builder.bulk.created"] = "{count, plural, one {Created {count_text} channel} other {Created {count_text} channels}}",
        ["builder.bulk.description"] = "Each selected genre becomes a channel numbered from the starting number below.",
        ["builder.bulk.existing"] = "Existing channel: {channel}",
        ["builder.bulk.failed"] = "Could not preview genre channels.",
        ["builder.bulk.firstNumber"] = "Starting number",
        ["builder.bulk.firstNumberHelp"] = "Existing virtual channel numbers are skipped.",
        ["builder.bulk.movies"] = "{count, plural, one {{count_text} movie} other {{count_text} movies}}",
        ["builder.bulk.noGenres"] = "No genres found in your library.",
        ["builder.bulk.noRoom"] = "Your library has more genres than remaining channel slots, so title counts are skipped. Select the genres you want to create.",
        ["builder.bulk.nothing"] = "No matching titles",
        ["builder.bulk.order"] = "Playback order",
        ["builder.bulk.selectAll"] = "Select all",
        ["builder.bulk.selectNone"] = "Select none",
        ["builder.bulk.shows"] = "{count, plural, one {{count_text} show} other {{count_text} shows}}",
        ["builder.bulk.tableCaption"] = "Channels to create",
        ["builder.bulk.tick"] = "Create {name}",
        ["builder.bulk.title"] = "One channel per genre",
        ["builder.bulk.willCreate"] = "{count, plural, =0 {Select at least one genre} one {{count_text} channel will be created} other {{count_text} channels will be created}}",
        ["builder.order.added"] = "Recently added first",
        ["builder.order.newestFirst"] = "Newest first",
        ["builder.order.oldestFirst"] = "Oldest first",
        ["builder.order.shuffle"] = "Shuffle everything",
        ["builder.order.shuffleShows"] = "Shuffle shows, keep episodes in order",
        ["channels.limitReached"] = "Virtual channel limit reached (500). Delete a virtual channel to add another.",
        ["common.actionFailed"] = "Something went wrong. Try again.",
        ["live.field.numberStartInvalid"] = "Enter a whole number from 1 to 1,000,000.",
    };

    internal static IEnumerable<string> Keys => English.Keys;

    public static string T(string key, params (string Name, object? Value)[] values)
    {
        var args = values.ToDictionary(value => value.Name, value => value.Value, StringComparer.Ordinal);
        return English.TryGetValue(key, out var pattern) ? AdminText.Format(pattern, args) : AppStrings.Get(key, args, fallback: key);
    }

    /// <summary>A message with a count, printed in the interface's digits.</summary>
    public static string Counted(string key, long count) => T(key, ("count", count), ("count_text", AdminText.FormatNumber(count)));
}
