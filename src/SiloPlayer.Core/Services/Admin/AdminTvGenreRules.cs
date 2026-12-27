using System.Globalization;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>A genre of the review table: what its channel would play, and the virtual channel that already has its name.</summary>
public sealed record AdminTvGenreRow(string Genre, AdminTvGenreChannel? Existing, long? Titles, long Movies, long Series);

/// <summary>
/// The rules of "One channel per genre" (official <c>web/src/pages/admin-tv/channelBulk.ts</c>): the drafts a bulk creation sends, its batches,
/// and what the review table shows of the server's dry run.
/// </summary>
public static class AdminTvGenreRules
{
    public const string DefaultOrdering = "shuffle_shows";
    private const long NumberStartLimit = 1_000_000;
    internal sealed class NumberContinuationException : Exception { }

    /// <summary>The orders a channel of one genre can have, as the server spells them.</summary>
    public static IReadOnlyList<(string Value, string Label)> Orders =>
    [
        ("shuffle_shows", AdminTvGenreText.T("builder.order.shuffleShows")), ("shuffle", AdminTvGenreText.T("builder.order.shuffle")),
        ("oldest_first", AdminTvGenreText.T("builder.order.oldestFirst")), ("newest_first", AdminTvGenreText.T("builder.order.newestFirst")),
        ("added", AdminTvGenreText.T("builder.order.added")),
    ];

    /// <summary>A first channel number as typed: a whole number from 1 to 1,000,000, or null.</summary>
    public static long? NumberStartOf(string? text)
    {
        var trimmed = (text ?? "").Trim();
        if (trimmed.Length is 0 or > 7 || !trimmed.All(char.IsAsciiDigit)) return null;
        var start = long.Parse(trimmed, CultureInfo.InvariantCulture);
        return start is >= 1 and <= NumberStartLimit ? start : null;
    }

    /// <summary>A seed of a channel's own shuffle order, 0 to 2^53 − 1.</summary>
    public static long RandomSeed() => Random.Shared.NextInt64(0, 1L << 53);

    /// <summary>A channel that plays one genre: named for it, on, and numbered by the server.</summary>
    public static JsonObject Draft(string genre, string ordering, long seed)
    {
        var rule = new JsonObject { ["field"] = "genre", ["op"] = "is", ["value"] = genre };
        var group = new JsonObject { ["match"] = "all", ["rules"] = new JsonArray(rule) };
        var schedule = new JsonObject
        {
            ["filter"] = new JsonObject { ["media_scope"] = "video", ["match"] = "all", ["groups"] = new JsonArray(group) },
            ["ordering"] = ordering, ["seed"] = seed,
        };
        if (ordering == "shuffle_shows") schedule["rotation"] = new JsonObject { ["balance"] = "equal", ["episodes_per_turn"] = 1, ["start"] = "first" };
        else if (ordering == "shuffle") schedule["rotation"] = new JsonObject();
        return new JsonObject { ["name"] = genre, ["auto_number"] = true, ["enabled"] = true, ["schedule_rule"] = schedule };
    }

    /// <summary>A draft without a rule, to be told its number: nothing is counted for it.</summary>
    public static JsonObject NumberDraft(string name) => new() { ["name"] = name, ["auto_number"] = true };

    /// <summary>
    /// Each genre with what the dry run counted for it (one item a genre, in the same order), and its channel if it has one. Names are compared
    /// trimmed and without case.
    /// </summary>
    public static IReadOnlyList<AdminTvGenreRow> Rows(IReadOnlyList<string> genres, IReadOnlyList<AdminTvGenreBulkItem>? dryRun,
        IReadOnlyList<AdminTvGenreChannel> channels)
    {
        var named = new Dictionary<string, AdminTvGenreChannel>(StringComparer.Ordinal);
        foreach (var channel in channels) named[Name(channel.Name)] = channel;
        return
        [
            .. genres.Distinct(StringComparer.Ordinal).Select((genre, index) =>
            {
                var item = dryRun != null && index < dryRun.Count ? dryRun[index] : null;
                return new AdminTvGenreRow(genre, named.GetValueOrDefault(Name(genre)), item?.TitleCount, item?.MovieCount ?? 0, item?.SeriesCount ?? 0);
            }),
        ];

        static string Name(string value) => value.Trim().ToLowerInvariant();
    }

    /// <summary>Ticked to begin with: every genre that has something to play and no channel yet.</summary>
    public static bool TickedByDefault(AdminTvGenreRow row) => row.Titles > 0 && row.Existing == null;

    /// <summary>The Matching titles column: "12 movies, 3 shows", "No matching titles", or a dash without a count.</summary>
    public static string Matches(AdminTvGenreRow row)
    {
        if (row.Titles is not { } titles) return AdminTvGenreText.None;
        if (titles == 0) return AdminTvGenreText.T("builder.bulk.nothing");
        var parts = new List<string>(2);
        if (row.Movies > 0) parts.Add(AdminTvGenreText.Counted("builder.bulk.movies", row.Movies));
        if (row.Series > 0) parts.Add(AdminTvGenreText.Counted("builder.bulk.shows", row.Series));
        return string.Join(", ", parts);
    }

    /// <summary>The warning under a genre whose name a virtual channel already has.</summary>
    public static string Existing(AdminTvGenreChannel channel) => AdminTvGenreText.T("builder.bulk.existing",
        ("channel", string.IsNullOrEmpty(channel.Number) ? channel.Name : channel.Number + " " + channel.Name));

    /// <summary>Whether the server refused a request, so that nothing of it was done.</summary>
    public static bool WasRefused(Exception error) => error is ApiException { StatusCode: >= 400 and < 500 };

    /// <summary>A failed request in words: the server's own sentence for an answer that explains itself, else <paramref name="fallback"/>.</summary>
    public static string ErrorText(Exception error, string fallback) =>
        error is ApiException { ProblemType: not null } api && Localization.ApiProblemText.Display(api) is { Length: > 0 } text ? text : fallback;

    /// <summary>
    /// A bulk creation, or its dry run, of any length: as many requests as the server's limit makes of it, each numbered on from the one before.
    /// <paramref name="sent"/> is told of each request whose channels are there, since one refused later does not take them back. It is told
    /// without an answer of one that failed and may have made them all the same (no answer, a server error), and not at all of a refused one.
    /// </summary>
    /// <param name="sent">The index of the request's first draft, how many it carried, and what the server answered.</param>
    public static async Task<IReadOnlyList<AdminTvGenreBulkItem>> InBatchesAsync(
        Func<IReadOnlyList<JsonObject>, long?, Task<IReadOnlyList<AdminTvGenreBulkItem>>> send, IReadOnlyList<JsonObject> drafts, long? startNumber,
        Action<int, int, IReadOnlyList<AdminTvGenreBulkItem>?>? sent = null, bool countsOnly = false)
    {
        // Even without occupied numbers, the last batch must have a valid start.
        var lastOffset = (drafts.Count - 1) / AdminTvGenreApi.BatchSize * AdminTvGenreApi.BatchSize;
        if (startNumber > NumberStartLimit - lastOffset) throw new NumberContinuationException();
        var all = new List<AdminTvGenreBulkItem>(drafts.Count);
        for (var from = 0; from < drafts.Count; from += AdminTvGenreApi.BatchSize)
        {
            var batch = drafts.Skip(from).Take(AdminTvGenreApi.BatchSize).ToArray();
            IReadOnlyList<AdminTvGenreBulkItem> made;
            try { made = await send(batch, startNumber); }
            catch (Exception error)
            {
                if (!WasRefused(error)) sent?.Invoke(from, batch.Length, null);
                throw;
            }
            sent?.Invoke(from, batch.Length, made);
            all.AddRange(made);
            if (from + batch.Length == drafts.Count) break;
            // Assigned numbers can exceed the input range. Only title counts are independent of numbering.
            if (made.Count > 0 && long.TryParse(made[^1].Number, NumberStyles.None, CultureInfo.InvariantCulture, out var last)
                && last is > 0 and < NumberStartLimit)
                startNumber = last + 1;
            else if (countsOnly) startNumber = null;
            else throw new NumberContinuationException();
        }
        return all;
    }
}
