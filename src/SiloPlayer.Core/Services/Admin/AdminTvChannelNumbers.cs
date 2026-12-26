using System.Globalization;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>Channels to be numbered, in the order they are to have, with the channel's name when it is one.</summary>
public sealed record AdminTvNumberingRequest(IReadOnlyList<string> Ids, string? Name = null);

/// <summary>A channel others are put before or after.</summary>
public sealed record AdminTvNumberAnchor(string Id, string Name, string? Number)
{
    public static AdminTvNumberAnchor Of(AdminTvListChannel channel) => new(channel.Id, channel.Name, channel.Number);
}

/// <summary>Where channels go: at a number, beside a channel, or back where their source has them.</summary>
public abstract record AdminTvNumberPlace
{
    private AdminTvNumberPlace() { }

    public sealed record At(long Number) : AdminTvNumberPlace;
    public sealed record Beside(AdminTvNumberAnchor Anchor, bool After) : AdminTvNumberPlace;
    public sealed record AtSource : AdminTvNumberPlace;

    /// <summary>Exactly one member, as the server takes it.</summary>
    internal JsonObject ToJson() => this switch
    {
        At at => new() { ["number"] = at.Number },
        Beside { After: true } beside => new() { ["after"] = beside.Anchor.Id },
        Beside beside => new() { ["before"] = beside.Anchor.Id },
        _ => new() { ["source"] = true },
    };
}

/// <summary>
/// A line of the preview: a change, or the channel others are put beside, which stays (<see cref="Change"/> is then null).
/// </summary>
public sealed record AdminTvNumberLine(AdminTvNumberChange? Change, AdminTvNumberAnchor? Stays)
{
    public bool Placed => Change is { Placed: true };
}

/// <summary>Lines of the preview that are alike, one after another. A long run shows its start and its end until it is opened.</summary>
public sealed record AdminTvNumberRun(IReadOnlyList<AdminTvNumberLine> Lines)
{
    private const int Start = 4;
    private const int End = 2;
    private const int Whole = 8;
    /// <summary>How many more lines each press shows.</summary>
    public const int More = 200;

    /// <summary>What is shown at the start, how many lines are left out after it, and what is shown at the end.</summary>
    /// <param name="opened">How many lines were asked for beyond the start.</param>
    public (IReadOnlyList<AdminTvNumberLine> First, int Hidden, IReadOnlyList<AdminTvNumberLine> Last) Shown(int opened)
    {
        var start = Start + opened;
        var hidden = Lines.Count <= Whole ? 0 : Math.Max(0, Lines.Count - start - End);
        if (hidden == 0) return (Lines, 0, []);
        return (Lines.Take(start).ToArray(), hidden, Lines.TakeLast(End).ToArray());
    }
}

/// <summary>
/// The rules of moving and numbering channels (WebUI <c>channelList.ts</c>, <c>ChannelNumbersDialog.tsx</c>, <c>PlacingBar.tsx</c>), without any drawing.
/// </summary>
public static class AdminTvChannelNumbers
{
    /// <summary>The largest number the "At number" box takes.</summary>
    public const int MaxNumber = 99_999_999;

    /// <summary>The number typed into "At number", or null while it is none.</summary>
    public static long? ParseTyped(string? text)
    {
        var typed = text?.Trim() ?? "";
        return typed.Length is > 0 and <= 8 && typed.All(char.IsAsciiDigit) && int.Parse(typed, CultureInfo.InvariantCulture) is > 0 and var number ? number : null;
    }

    /// <summary>The order of the lineup: by number, 5.2 before 5.10, and those without one last.</summary>
    public static int Compare(AdminTvListChannel left, AdminTvListChannel right)
    {
        if (string.IsNullOrEmpty(left.Number) || string.IsNullOrEmpty(right.Number))
            return (string.IsNullOrEmpty(left.Number) ? 1 : 0) - (string.IsNullOrEmpty(right.Number) ? 1 : 0);
        return CompareNumbers(left.Number, right.Number);
    }

    /// <summary>The channels in the lineup's order; those that compare alike keep the order they were chosen in.</summary>
    public static IReadOnlyList<AdminTvListChannel> InOrder(IEnumerable<AdminTvListChannel> channels) =>
        [.. channels.Order(Comparer<AdminTvListChannel>.Create(Compare))];

    private static int CompareNumbers(string left, string right)
    {
        int a = 0, b = 0;
        while (a < left.Length && b < right.Length)
        {
            if (char.IsAsciiDigit(left[a]) && char.IsAsciiDigit(right[b]))
            {
                var first = Digits(left, ref a);
                var second = Digits(right, ref b);
                var difference = first.Length != second.Length ? first.Length - second.Length : string.CompareOrdinal(first, second);
                if (difference != 0) return difference;
            }
            else
            {
                var difference = char.ToUpperInvariant(left[a++]) - char.ToUpperInvariant(right[b++]);
                if (difference != 0) return difference;
            }
        }
        return (left.Length - a) - (right.Length - b);

        static string Digits(string text, ref int position)
        {
            var from = position;
            while (position < text.Length && char.IsAsciiDigit(text[position])) position++;
            return text[from..position].TrimStart('0');
        }
    }

    /// <summary>
    /// Where a row dragged from one place of the list to another goes (WebUI <c>dropPlace</c>): beside the row it was let go on, past it in the
    /// direction it came. That row may move too, or have no number to go by: then beside the nearest one that stays, looked for onwards first.
    /// Null when none does.
    /// </summary>
    public static AdminTvNumberPlace.Beside? DropPlace(IReadOnlyList<AdminTvListChannel> rows, int from, int to, Func<AdminTvListChannel, bool> moves)
    {
        if (to < 0 || to >= rows.Count) return null;
        bool Stays(AdminTvListChannel row) => !string.IsNullOrEmpty(row.Number) && !moves(row);
        static AdminTvNumberPlace.Beside Place(AdminTvListChannel row, bool after) => new(AdminTvNumberAnchor.Of(row), after);
        var down = to > from;
        if (Stays(rows[to])) return Place(rows[to], down);
        var above = rows.Take(to).LastOrDefault(Stays) is { } last ? Place(last, true) : null;
        var below = rows.Skip(to + 1).FirstOrDefault(Stays) is { } first ? Place(first, false) : null;
        return down ? below ?? above : above ?? below;
    }

    /// <summary>The changes in the order of the new numbers, with the channel they go beside where it is, as runs of alike lines.</summary>
    public static IReadOnlyList<AdminTvNumberRun> Runs(IReadOnlyList<AdminTvNumberChange> changes, AdminTvNumberPlace place)
    {
        var lines = changes.Select(change => new AdminTvNumberLine(change, null)).ToList();
        if (place is AdminTvNumberPlace.Beside beside && changes.All(change => change.ChannelId != beside.Anchor.Id))
        {
            var first = Math.Max(0, lines.FindIndex(line => line.Placed));
            // Those moved follow each other.
            lines.Insert(beside.After ? first : first + lines.Count(line => line.Placed), new AdminTvNumberLine(null, beside.Anchor));
        }
        var runs = new List<List<AdminTvNumberLine>>();
        foreach (var line in lines)
            if (runs.Count > 0 && runs[^1][0].Placed == line.Placed) runs[^1].Add(line);
            else runs.Add([line]);
        return [.. runs.Select(run => new AdminTvNumberRun(run))];
    }

    /// <summary>What undoes the changes: each channel gets the number it had, only while it still has the one it was given.</summary>
    internal static JsonArray Restore(IReadOnlyList<AdminTvNumberChange> written)
    {
        var restore = new JsonArray();
        foreach (var change in written)
            restore.Add((JsonNode)new JsonObject
            {
                ["channel_id"] = change.ChannelId,
                ["number"] = change.From,
                ["from"] = change.To,
                ["follows_source"] = change.FollowedSource,
            });
        return restore;
    }
}
