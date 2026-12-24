using System.Globalization;
using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>The three lists of the Problems tab that page on their own.</summary>
public enum AdminInsightsProblemsList { Groups, Problems, Refusals }

/// <summary>One list's page: its size, and the cursor that reaches it (null on the first page).</summary>
public sealed record AdminInsightsProblemsListPage(int Size, string? Cursor = null);

public sealed record AdminInsightsProblemsPageRequest(
    AdminInsightsProblemsListPage Groups, AdminInsightsProblemsListPage Problems, AdminInsightsProblemsListPage Refusals);

/// <summary>
/// One opaque cursor per page after the first, for each list (official <c>useProblemPage</c>, #6431), so Previous returns to the page it
/// came from. A list starts again at page 1 when what it was read with changes: the window or a shared filter, its own kind filter or
/// its page size. The other lists keep their pages.
/// </summary>
public sealed class AdminInsightsProblemsCursors
{
    private sealed class State
    {
        public string Scope = "";
        public readonly List<string> Cursors = [];
    }

    private readonly State[] _lists = [new(), new(), new()];

    /// <summary>What to ask for now. <paramref name="shared"/> names the window and the filters every list is read with.</summary>
    public AdminInsightsProblemsPageRequest Request(string shared, AdminInsightsProblemsView view, int groupsSize, int problemsSize, int refusalsSize)
    {
        AdminInsightsProblemsListPage List(AdminInsightsProblemsList list, string? kind, int size)
        {
            var state = _lists[(int)list];
            var scope = shared + "\n" + kind + "\n" + size;
            if (state.Scope != scope) { state.Scope = scope; state.Cursors.Clear(); }
            return new(size, state.Cursors.Count > 0 ? state.Cursors[^1] : null);
        }
        return new(List(AdminInsightsProblemsList.Groups, null, groupsSize), List(AdminInsightsProblemsList.Problems, view.ProblemKind, problemsSize),
            List(AdminInsightsProblemsList.Refusals, view.RefusalKind, refusalsSize));
    }

    /// <summary>The zero-based page the list is on.</summary>
    public int Page(AdminInsightsProblemsList list) => _lists[(int)list].Cursors.Count;

    /// <summary>To a page already visited, or to the next one with its cursor. False when neither.</summary>
    public bool Go(AdminInsightsProblemsList list, int page, string? nextCursor = null)
    {
        var cursors = _lists[(int)list].Cursors;
        if (page >= 0 && page < cursors.Count) { cursors.RemoveRange(page, cursors.Count - page); return true; }
        if (page == cursors.Count + 1 && !string.IsNullOrEmpty(nextCursor)) { cursors.Add(nextCursor); return true; }
        return false;
    }

    /// <summary>Back to the first page of every list (Refresh reads a new report).</summary>
    public void Clear()
    {
        foreach (var list in _lists) list.Cursors.Clear();
    }
}

/// <summary>One column of the distribution: the local days it covers and a count per kind, in the kinds' order.</summary>
public sealed record AdminInsightsProblemsBucket(DateOnly First, DateOnly Last, IReadOnlyList<long> Counts)
{
    public long Total => Counts.Sum();
}

/// <summary>Where a summary card or a refused-start count jumps: a list and the kind filter it sets.</summary>
public sealed record AdminInsightsProblemsJump(bool Refused, string Kind);

/// <summary>The distribution and the card jumps of the paged Problems tab (official <c>problemTimeline.ts</c> and <c>ProblemsTab.tsx</c>, #6431).</summary>
public static class AdminInsightsProblemsTimeline
{
    /// <summary>A column holds as many days as keep the window within this many columns.</summary>
    public const int MaxColumns = 30;

    /// <summary>
    /// The whole window in the report's time zone, empty days included. The arithmetic is on local dates, so a day keeps its width across
    /// a daylight-saving change.
    /// </summary>
    public static IReadOnlyList<AdminInsightsProblemsBucket> Build(AdminInsightsProblemsPage data, bool refused)
    {
        if (!AdminInsightsRules.TryParseInstant(data.From, out var from) || !AdminInsightsRules.TryParseInstant(data.To, out var to)) return [];
        var zone = TimeZoneInfo.TryFindSystemTimeZoneById(data.Tz, out var found) ? found : TimeZoneInfo.Utc;
        DateOnly Local(DateTimeOffset instant) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, zone).DateTime);
        var first = Local(from);
        var last = Local(to.AddMilliseconds(-1));
        var days = last.DayNumber - first.DayNumber + 1;
        if (days <= 0) return [];
        var stride = Math.Max(1, (days + MaxColumns - 1) / MaxColumns);
        var counts = new long[(days + stride - 1) / stride][];
        for (var index = 0; index < counts.Length; index++) counts[index] = new long[3];
        foreach (var day in data.Timeline)
        {
            // A wire date, whatever calendar the user's culture counts in.
            if (!DateOnly.TryParseExact(day.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) continue;
            var offset = date.DayNumber - first.DayNumber;
            if (offset < 0 || offset / stride >= counts.Length) continue;
            var bucket = counts[offset / stride];
            bucket[0] += refused ? day.Fault : day.FailedStarts;
            bucket[1] += refused ? day.NotSupported : day.HeavyBuffering;
            bucket[2] += refused ? day.Policy : day.EndedBeforePicture;
        }
        return counts.Select((bucket, index) => new AdminInsightsProblemsBucket(first.AddDays(index * stride),
            first.AddDays(Math.Min(days - 1, (index + 1) * stride - 1)), bucket)).ToArray();
    }

    /// <summary>The top of the count axis: the next multiple of four, at least four.</summary>
    public static long ScaleMax(IReadOnlyList<AdminInsightsProblemsBucket> buckets)
    {
        var peak = buckets.Count == 0 ? 0 : buckets.Max(bucket => bucket.Total);
        return Math.Max(4, (peak + 3) / 4 * 4);
    }

    /// <summary>Which columns carry a date under them: up to seven, spread evenly from the first to the last.</summary>
    public static IReadOnlyList<int> Ticks(int columns)
    {
        var count = Math.Min(7, columns);
        return Enumerable.Range(0, count)
            .Select(index => (int)Math.Round(index * (columns - 1) / (double)Math.Max(1, count - 1), MidpointRounding.AwayFromZero)).ToArray();
    }

    /// <summary>The series drawn at full strength for a kind filter; null when none is set.</summary>
    public static IReadOnlyList<int>? Highlighted(string? selected, IReadOnlyList<string> kinds)
    {
        if (selected == null) return null;
        if (selected == AdminInsightsProblemsView.BothProblemKinds) return [0, 1];
        for (var index = 0; index < kinds.Count; index++)
            if (kinds[index] == selected) return [index];
        return null;
    }

    /// <summary>
    /// What a press on a summary card filters and jumps to, or null when it has nothing to show. Failed starts and Problems include
    /// refusals the server failed to serve, so with no such session they lead to those.
    /// </summary>
    public static AdminInsightsProblemsJump? Card(AdminInsightsProblemsReport data, string card)
    {
        var totals = data.Totals;
        var (count, kind) = card switch
        {
            "problems" => (totals.FailedStarts + totals.HeavyBuffering, AdminInsightsProblemsView.BothProblemKinds),
            "failed" => (totals.FailedStarts, "failed_start"),
            "buffering" => (totals.HeavyBuffering, "heavy_buffering"),
            "ended" => (totals.EndedBeforePicture, "ended_before_picture"),
            _ => (0L, ""),
        };
        if (card == "unsupported") return totals.RefusedStarts.NotSupported > 0 ? new(true, "not_supported") : null;
        if (count > 0) return new(false, kind);
        return card is "problems" or "failed" && totals.RefusedStarts.Fault > 0 ? new(true, "fault") : null;
    }
}
