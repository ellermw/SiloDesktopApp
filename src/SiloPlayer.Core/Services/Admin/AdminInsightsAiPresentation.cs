using System.Globalization;
using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>
/// The AI usage tab (official <c>AiUsageTab.tsx</c>, cdf344f9 / PR #5823) shaped from one AI usage read: the tracking notice, KPI cards, the
/// tokens-per-day chart (total, input or output; in total split by model or by feature) and the by-model and by-feature tables.
/// Usage is kept per UTC day for the whole server, so only the range applies. Speech models report audio and no tokens; they stay out of the
/// token charts and shares.
/// </summary>
public static class AdminInsightsAiPresentation
{
    private const string Dash = "—";

    /// <summary>Provider types that run on the administrator's own hardware.</summary>
    private static readonly HashSet<string> LocalProviderTypes = new(StringComparer.Ordinal) { "ollama", "whisper" };

    public enum Direction { Total, Input, Output }

    public enum Split { Model, Feature }

    // ── Formatting ───────────────────────────────────────────

    private static readonly string[] CompactSuffixes = ["", "K", "M", "B", "T"];

    /// <summary>"2.9M", "640K", "812": the official <c>Intl.NumberFormat</c> compact notation with one fraction digit at most.</summary>
    public static string FormatTokens(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value)) return Dash;
        var sign = value < 0 ? "-" : "";
        var magnitude = Math.Abs(value);
        var unit = 0;
        while (true)
        {
            var scaled = Math.Round(magnitude / Math.Pow(1000, unit), 1, MidpointRounding.AwayFromZero);
            if (scaled >= 1000 && unit < CompactSuffixes.Length - 1) { unit++; continue; }
            return sign + scaled.ToString("0.#", CultureInfo.CurrentCulture) + CompactSuffixes[unit];
        }
    }

    /// <summary>A whole number in the interface locale's digits and grouping.</summary>
    public static string FormatCount(long value) => AdminInsightsNumbers.Count(value);

    /// <summary>"4h" or "12.5h": the audio duration the way the official <c>formatWatchTime</c> reads a number of seconds.</summary>
    public static string FormatAudio(double seconds)
        => DashboardFormat.WatchTime(seconds > 0 ? Math.Max(1, (long)Math.Round(seconds, MidpointRounding.AwayFromZero)) : 0);

    /// <summary>The last UTC day a report covers: <c>to</c> is now, or a custom window's exclusive end.</summary>
    public static string LastReportDay(string to)
        => AdminInsightsRules.TryParseInstant(to, out var end)
            ? end.UtcDateTime.AddMilliseconds(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : "";

    /// <summary>The first UTC day the chart draws: the later of the tracking day and the window's first day.</summary>
    public static string FirstChartDay(AdminInsightsAI data)
    {
        var windowStart = data.From.Length >= 10 ? data.From[..10] : data.From;
        var since = data.TrackingSince ?? "";
        return string.CompareOrdinal(since, windowStart) > 0 ? since : windowStart;
    }

    /// <summary>Days the chart spans (the divisor of "per day on average"); zero when the window has no point.</summary>
    public static int Days(AdminInsightsAI data)
        => data.Points.Count == 0 ? 0 : AdminInsightsRules.BuildDailyUtcGrid(FirstChartDay(data), LastReportDay(data.To)).Count;

    /// <summary>Speech models report audio and no tokens.</summary>
    public static bool IsAudioOnly(AdminInsightsAIUsage usage) => usage.TotalTokens == 0 && usage.AudioSeconds > 0;

    public static bool IsLocalProvider(AdminInsightsAIModel model) => LocalProviderTypes.Contains(model.ProviderType);

    public static string ProviderName(AdminInsightsAIModel model)
        => string.IsNullOrEmpty(model.ProviderName) ? AdminInsightsText.T("web.admin.insights.ai.models.removedProvider") : model.ProviderName;

    private static string FeatureLabelKey(string feature) => feature switch
    {
        "subtitle_translation" => "web.admin.insights.ai.feature.subtitleTranslation",
        "metadata_translation" => "web.admin.insights.ai.feature.metadataTranslation",
        "transcription" => "web.admin.insights.ai.feature.transcription",
        "embeddings" => "web.admin.insights.ai.feature.embeddings",
        "dialogue_recap" => "web.admin.insights.ai.feature.dialogueRecap",
        "dialogue_ask" => "web.admin.insights.ai.feature.dialogueAsk",
        _ => "web.admin.insights.ai.feature.unattributed",
    };

    /// <summary>A feature this build does not know yet (added by a newer server) reads as unattributed.</summary>
    public static string FeatureLabel(string feature) => AdminInsightsText.T(FeatureLabelKey(feature));

    public static string DirectionLabel(Direction direction) => AdminInsightsText.T(direction switch
    {
        Direction.Input => "web.admin.insights.ai.chart.input",
        Direction.Output => "web.admin.insights.ai.chart.output",
        _ => "web.admin.insights.ai.chart.total",
    });

    public static string SplitLabel(Split split)
        => AdminInsightsText.T(split == Split.Feature ? "web.admin.insights.ai.chart.byFeature" : "web.admin.insights.ai.chart.byModel");

    /// <summary>"{value} tokens", the chart tooltip and a feature row's usage.</summary>
    public static string Tokens(double value) => AdminInsightsText.T("web.admin.insights.ai.tokens", ("value", FormatTokens(value)));

    public static Func<double, string> FormatValue => Tokens;

    public static Func<double, string> FormatTick => FormatTokens;

    public static string ChartLabel() => AdminInsightsText.T("web.admin.insights.ai.chart.label");

    /// <summary>The label of a day on the axis and in the tooltip: the UTC calendar date.</summary>
    public static string DayLabel(DateTimeOffset time) => AdminInsightsPlaybackPresentation.PeakLabel(time);

    private static double TokenShare(AdminInsightsAI data, long tokens) => data.Summary.TotalTokens > 0 ? (double)tokens / data.Summary.TotalTokens : 0;

    // ── Notice, empty state and KPI cards ────────────────────

    /// <summary>"AI usage is counted from …": the window starts before the first day usage was counted.</summary>
    public static string? Notice(AdminInsightsAI data)
    {
        if (string.IsNullOrEmpty(data.TrackingSince)) return null;
        if (!AdminInsightsRules.TryParseInstant(data.From, out var from)) return null;
        var since = ParseTrackingDay(data.TrackingSince);
        if (since is not { } trackingStart || from >= trackingStart) return null;
        return AdminInsightsText.T("web.admin.insights.ai.trackingSince", ("since", AdminInsightsRules.FormatShortCalendarDate(data.TrackingSince)));
    }

    /// <summary><c>tracking_since</c> is a UTC day (<c>YYYY-MM-DD</c>): midnight UTC of it, as <c>Date.parse</c> reads a date-only string.</summary>
    private static DateTimeOffset? ParseTrackingDay(string value)
    {
        if (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            return new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        return AdminInsightsRules.TryParseInstant(value, out var instant) ? instant : null;
    }

    /// <summary>No request in the window: the tab says so instead of drawing empty cards.</summary>
    public static bool IsEmpty(AdminInsightsAI data) => data.Summary.Requests == 0;

    public static IReadOnlyList<AdminInsightsKpi> Kpis(AdminInsightsAI data)
    {
        var summary = data.Summary;
        var top = data.Models.FirstOrDefault(model => model.TotalTokens > 0);
        var perDay = (long)Math.Round((double)summary.Requests / Math.Max(Days(data), 1), MidpointRounding.AwayFromZero);
        return
        [
            new(AdminInsightsText.T("web.admin.insights.ai.kpi.totalTokens"), FormatTokens(summary.TotalTokens),
                AdminInsightsText.T("web.admin.insights.ai.kpi.tokenSplit", ("input", FormatTokens(summary.InputTokens)), ("output", FormatTokens(summary.OutputTokens)))),
            new(AdminInsightsText.T("web.admin.insights.ai.kpi.requests"), FormatCount(summary.Requests),
                AdminInsightsText.T("web.admin.insights.ai.kpi.requestsPerDay", ("count", FormatCount(perDay))), ActivityTone.Info),
            new(AdminInsightsText.T("web.admin.insights.ai.kpi.audio"), summary.AudioSeconds > 0 ? FormatAudio(summary.AudioSeconds) : Dash,
                AdminInsightsText.T("web.admin.insights.ai.kpi.audioDetail")),
            new(AdminInsightsText.T("web.admin.insights.ai.kpi.topModel"), top?.Model ?? Dash,
                top == null ? Dash
                    : AdminInsightsText.T("web.admin.insights.ai.kpi.topModelDetail",
                        ("share", AdminInsightsNumbers.Percent(TokenShare(data, top.TotalTokens))), ("provider", ProviderName(top)))),
        ];
    }

    // ── Tokens per day ───────────────────────────────────────

    /// <summary>The chart to draw: the total line and, in total, stacked bands by model or by feature.</summary>
    public sealed record Series(
        IReadOnlyList<DashboardChartPoint> Points,
        IReadOnlyList<DashboardChartBand> Bands,
        string SeriesLabel,
        (string Start, string End) EdgeLabels);

    /// <summary>Null when the read has no point; the card then says "No tokens in this period" (it does too when the window has no tokens).</summary>
    public static Series? Chart(AdminInsightsAI data, Direction direction, Split split)
    {
        if (data.Points.Count == 0) return null;
        var first = FirstChartDay(data);
        var last = LastReportDay(data.To);
        var grid = AdminInsightsRules.BuildDailyUtcGrid(first, last);
        var byDate = new Dictionary<string, AdminInsightsAIPoint>(StringComparer.Ordinal);
        foreach (var point in data.Points) byDate[point.Date] = point;
        // A day without usage is a zero, not a gap: the official chart draws every UTC day from the first to the last.
        IReadOnlyList<DashboardChartPoint> Points(Func<AdminInsightsAIPoint, double> pick) => grid
            .Select(day => new DashboardChartPoint(AdminInsightsPlaybackPresentation.DayNoon(day), byDate.TryGetValue(day, out var point) ? pick(point) : 0)).ToArray();
        var edges = (AdminInsightsRules.FormatShortCalendarDate(first), AdminInsightsRules.FormatShortCalendarDate(last));

        if (direction != Direction.Total)
            return new(Points(point => direction == Direction.Input ? point.InputTokens : point.OutputTokens), [], DirectionLabel(direction), edges);

        var series = split == Split.Model
            ? data.Models.Where(model => model.TotalTokens > 0)
                .Select(model => (Key: model.Key, Label: model.Model, Pick: (Func<AdminInsightsAIPoint, double>)(point => point.TokensByModel.GetValueOrDefault(model.Key)))).ToList()
            : data.Features.Where(feature => feature.TotalTokens > 0)
                .Select(feature => (Key: feature.Feature, Label: FeatureLabel(feature.Feature), Pick: (Func<AdminInsightsAIPoint, double>)(point => point.TokensByFeature.GetValueOrDefault(feature.Feature)))).ToList();
        var named = series.Take(AdminEgressBands.MaxNamedBands).ToList();
        var bands = named.Select((item, index) => new DashboardChartBand(item.Key, item.Label, index, false, Points(item.Pick))).ToList();
        if (series.Count > named.Count)
        {
            var other = Points(point => Math.Max(point.InputTokens + point.OutputTokens - named.Sum(item => item.Pick(point)), 0));
            // Not "other": that is a feature's own key in the By feature view.
            bands.Insert(0, new DashboardChartBand("overflow", DashboardText.T("web.admin.dashboard.widgets.egress.otherBand"), null, true, other));
        }
        return new(Points(point => point.InputTokens + point.OutputTokens), bands, DirectionLabel(Direction.Total), edges);
    }

    // ── By model and by feature ──────────────────────────────

    /// <summary>One row of the By model table. An audio-only row has <see cref="Audio"/> across the token columns and no share.</summary>
    public sealed record ModelRow(string Key, string Model, string Provider, bool Local, string Requests, string? Audio,
        string Input, string Cached, string Output, string Total, string? SharePercent, double ShareFill);

    public static IReadOnlyList<ModelRow> ModelRows(AdminInsightsAI data)
        => data.Models.Select(model =>
        {
            var audioOnly = IsAudioOnly(model);
            var share = TokenShare(data, model.TotalTokens);
            return new ModelRow(model.Key, model.Model, ProviderName(model), IsLocalProvider(model), FormatCount(model.Requests),
                audioOnly ? AdminInsightsText.T("web.admin.insights.ai.models.audio", ("duration", FormatAudio(model.AudioSeconds))) : null,
                FormatTokens(model.InputTokens), model.CachedInputTokens > 0 ? FormatTokens(model.CachedInputTokens) : Dash,
                model.OutputTokens > 0 ? FormatTokens(model.OutputTokens) : Dash, FormatTokens(model.TotalTokens),
                audioOnly ? null : AdminInsightsNumbers.Percent(share), ShareFill(share));
        }).ToArray();

    /// <summary>One row of the By feature table.</summary>
    public sealed record FeatureRow(string Key, string Feature, string Models, string Requests, string Usage, string? SharePercent, double ShareFill);

    public static IReadOnlyList<FeatureRow> FeatureRows(AdminInsightsAI data)
        => data.Features.Select(feature =>
        {
            var audioOnly = IsAudioOnly(feature);
            var share = TokenShare(data, feature.TotalTokens);
            return new FeatureRow(feature.Feature, FeatureLabel(feature.Feature), string.Join(", ", feature.Models), FormatCount(feature.Requests),
                audioOnly ? AdminInsightsText.T("web.admin.insights.ai.features.audio", ("duration", FormatAudio(feature.AudioSeconds))) : Tokens(feature.TotalTokens),
                audioOnly ? null : AdminInsightsNumbers.Percent(share), ShareFill(share));
        }).ToArray();

    private static double ShareFill(double share) => Math.Clamp(share * 100, 0, 100) / 100;
}
