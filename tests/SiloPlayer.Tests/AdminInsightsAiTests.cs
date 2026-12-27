using System.Globalization;
using System.Text.Json;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;
using P = SiloPlayer.Core.Services.Admin.AdminInsightsAiPresentation;

namespace SiloPlayer.Tests;

/// <summary>
/// The AI usage tab (official <c>AiUsageTab.tsx</c> at cdf344f9, PR #5823): the tracking notice, KPI cards, the chart's series for each toggle,
/// the overflow band and the by-model and by-feature rows. The data is the official contract fixture <c>get_admin_insights_ai_ok.json</c>
/// (through <see cref="AdminInsightsWire.Ai"/>) and small variations of it.
/// </summary>
public sealed class AdminInsightsAiTests
{
    public AdminInsightsAiTests() => CultureInfo.CurrentCulture = new CultureInfo("en-US");

    private static AdminInsightsAI Data() => JsonSerializer.Deserialize<AdminInsightsAI>(AdminInsightsWire.Ai)!;

    private static string Day(DashboardChartPoint point) => point.T.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static AdminInsightsAIModel Model(string key, string name, long input, long output, string providerType = "openai", string providerName = "Provider")
        => new()
        {
            Key = key, Model = name, ProviderId = key.Split('/')[0], ProviderName = providerName, ProviderType = providerType, Requests = 1,
            InputTokens = input, OutputTokens = output, TotalTokens = input + output,
        };

    // ── Compact numbers ───────────────────────────────────────

    [Theory]
    [InlineData(0, "0")]
    [InlineData(812, "812")]
    [InlineData(1_000, "1K")]
    [InlineData(1_500, "1.5K")]
    [InlineData(12_345, "12.3K")]
    [InlineData(610_000, "610K")]
    [InlineData(999_999, "1M")]
    [InlineData(1_280_000, "1.3M")]
    [InlineData(2_920_000, "2.9M")]
    [InlineData(1_000_000_000, "1B")]
    [InlineData(3.4e12, "3.4T")]
    public void TokensAreCompactWithOneDecimalAtMost(double value, string expected) => Assert.Equal(expected, P.FormatTokens(value));

    [Fact]
    public void TheDecimalSeparatorFollowsTheInterfaceCulture()
    {
        CultureInfo.CurrentCulture = new CultureInfo("de-DE");
        Assert.Equal("2,9M", P.FormatTokens(2_920_000));
        Assert.Equal("1.234", P.FormatCount(1_234));
    }

    [Fact]
    public void TheReportLastDayIsTheUtcDayOfTheLastMillisecondInsideTheWindow()
    {
        Assert.Equal("2026-01-02", P.LastReportDay("2026-01-02T03:04:05.678Z"));
        // A custom window ends at the exclusive start of the next day.
        Assert.Equal("2026-01-31", P.LastReportDay("2026-02-01T00:00:00.000Z"));
        Assert.Equal("", P.LastReportDay("nonsense"));
    }

    // ── Notice and empty state ────────────────────────────────

    [Fact]
    public void TheNoticeSaysWhenTheWindowStartsBeforeUsageWasCounted()
    {
        var data = Data();
        // The fixture window starts after the tracking day.
        Assert.Null(P.Notice(data));
        data.TrackingSince = "2025-12-20";
        Assert.Equal("AI usage is counted from Dec 20, 2025. Earlier requests were not recorded.", P.Notice(data));
        // The same UTC midnight is not "before".
        data.TrackingSince = "2025-12-04";
        Assert.Null(P.Notice(data));
        data.TrackingSince = null;
        Assert.Null(P.Notice(data));
    }

    [Fact]
    public void AWindowWithoutRequestsIsEmpty()
    {
        var data = Data();
        Assert.False(P.IsEmpty(data));
        data.Summary.Requests = 0;
        Assert.True(P.IsEmpty(data));
    }

    // ── KPI cards ─────────────────────────────────────────────

    [Fact]
    public void FourKpiCardsCarryTheOfficialValuesAndSubtexts()
    {
        var kpis = P.Kpis(Data());
        Assert.Equal(["Total tokens", "Requests", "Audio transcribed", "Most used model"], kpis.Select(kpi => kpi.Label));
        Assert.Equal("2.9M", kpis[0].Value);
        Assert.Equal("1.6M in · 1.3M out", kpis[0].Subtext);
        Assert.Equal("848", kpis[1].Value);
        // The chart spans Dec 4 to Jan 2, 30 days: 848 / 30 rounds to 28.
        Assert.Equal("28 per day on average", kpis[1].Subtext);
        Assert.Equal(ActivityTone.Info, kpis[1].Accent);
        Assert.Equal(DashboardFormat.WatchTime(14_400), kpis[2].Value);
        Assert.Equal("Speech models count audio, not tokens", kpis[2].Subtext);
        Assert.Equal("gpt-5-mini", kpis[3].Value);
        Assert.Equal("100% of tokens · OpenAI", kpis[3].Subtext);
    }

    [Fact]
    public void WithoutAudioOrATokenModelTheAudioAndTopModelCardsReadAsDashes()
    {
        var data = Data();
        data.Summary.AudioSeconds = 0;
        data.Models.RemoveAt(0);
        var kpis = P.Kpis(data);
        Assert.Equal("—", kpis[2].Value);
        Assert.Equal("—", kpis[3].Value);
        Assert.Equal("—", kpis[3].Subtext);
    }

    [Fact]
    public void ARemovedProviderReadsAsSuch()
    {
        var data = Data();
        data.Models[0].ProviderName = "";
        data.Models[0].ProviderType = "";
        Assert.Equal("100% of tokens · Removed provider", P.Kpis(data)[3].Subtext);
        var row = P.ModelRows(data)[0];
        Assert.Equal("Removed provider", row.Provider);
        Assert.False(row.Local);
    }

    [Fact]
    public void RequestsPerDayDividesByTheDaysTheChartSpans()
    {
        var data = Data();
        Assert.Equal(30, P.Days(data));
        data.TrackingSince = "2025-12-20";
        Assert.Equal(14, P.Days(data));
        Assert.Equal("61 per day on average", P.Kpis(data)[1].Subtext);
        data.Points.Clear();
        Assert.Equal(0, P.Days(data));
        // No chart: every request is on one day.
        Assert.Equal("848 per day on average", P.Kpis(data)[1].Subtext);
    }

    // ── The chart ─────────────────────────────────────────────

    [Fact]
    public void AWindowWithoutPointsHasNoChart() => Assert.Null(P.Chart(new AdminInsightsAI(), P.Direction.Total, P.Split.Model));

    [Fact]
    public void TheTotalViewDrawsEveryUtcDayWithMissingDaysAsZeroAndOneBandPerTokenModel()
    {
        var series = P.Chart(Data(), P.Direction.Total, P.Split.Model)!;
        Assert.Equal("Total", series.SeriesLabel);
        Assert.Equal(30, series.Points.Count);
        Assert.Equal("2025-12-04", Day(series.Points[0]));
        Assert.Equal("2026-01-02", Day(series.Points[^1]));
        Assert.All(series.Points, point => Assert.Equal(12, point.T.Hour));
        Assert.Equal(2_920_000d, series.Points[^1].Value);
        Assert.All(series.Points.Take(29), point => Assert.Equal(0d, point.Value));
        Assert.Equal(("Dec 4, 2025", "Jan 2, 2026"), series.EdgeLabels);
        // The speech model has no tokens, so it has no band.
        var band = Assert.Single(series.Bands);
        Assert.Equal<(string, string, int?, bool)>(("openai-1/gpt-5-mini", "gpt-5-mini", 0, false), (band.Key, band.Label, band.SeriesSlot, band.Neutral));
        Assert.Equal(2_920_000d, band.Points[^1].Value);
        Assert.Equal(30, band.Points.Count);
    }

    [Fact]
    public void TheChartStartsAtTheTrackingDayWhenThatIsAfterTheWindowStart()
    {
        var data = Data();
        data.TrackingSince = "2025-12-20";
        var series = P.Chart(data, P.Direction.Total, P.Split.Model)!;
        Assert.Equal(14, series.Points.Count);
        Assert.Equal("2025-12-20", Day(series.Points[0]));
        Assert.Equal("Dec 20, 2025", series.EdgeLabels.Start);
        // A tracking day before the window does not widen it.
        data.TrackingSince = "2025-01-01";
        Assert.Equal("2025-12-04", Day(P.Chart(data, P.Direction.Total, P.Split.Model)!.Points[0]));
        data.TrackingSince = null;
        Assert.Equal("2025-12-04", Day(P.Chart(data, P.Direction.Total, P.Split.Model)!.Points[0]));
    }

    [Fact]
    public void TheFeatureViewBandsEachFeatureWithTokensAndLabelsItAsTheOfficialTabDoes()
    {
        var series = P.Chart(Data(), P.Direction.Total, P.Split.Feature)!;
        var band = Assert.Single(series.Bands);
        Assert.Equal<(string, string, int?)>(("subtitle_translation", "Subtitle Translation", 0), (band.Key, band.Label, band.SeriesSlot));
        Assert.Equal(2_920_000d, band.Points[^1].Value);
    }

    [Fact]
    public void InputAndOutputAreSingleLinesWithoutBands()
    {
        var input = P.Chart(Data(), P.Direction.Input, P.Split.Model)!;
        Assert.Equal("Input", input.SeriesLabel);
        Assert.Empty(input.Bands);
        Assert.Equal(1_640_000d, input.Points[^1].Value);
        var output = P.Chart(Data(), P.Direction.Output, P.Split.Feature)!;
        Assert.Equal("Output", output.SeriesLabel);
        Assert.Empty(output.Bands);
        Assert.Equal(1_280_000d, output.Points[^1].Value);
        Assert.Equal(0d, output.Points[0].Value);
    }

    [Fact]
    public void MoreThanFourModelsKeepTheBusiestFourAndTheRestShareAnOverflowBandBelowThem()
    {
        var data = Data();
        data.Models =
        [
            Model("p/a", "a", 100, 50), Model("p/b", "b", 90, 40), Model("p/c", "c", 80, 30), Model("p/d", "d", 70, 20), Model("p/e", "e", 60, 10), Model("p/f", "f", 5, 5),
        ];
        data.Points =
        [
            new() { Date = "2026-01-01", InputTokens = 405, OutputTokens = 155,
                TokensByModel = new(StringComparer.Ordinal) { ["p/a"] = 150, ["p/b"] = 130, ["p/c"] = 110, ["p/d"] = 90, ["p/e"] = 70, ["p/f"] = 10 } },
            new() { Date = "2026-01-02", InputTokens = 10, OutputTokens = 0, TokensByModel = new(StringComparer.Ordinal) { ["p/a"] = 10 } },
        ];
        var series = P.Chart(data, P.Direction.Total, P.Split.Model)!;
        Assert.Equal(["overflow", "p/a", "p/b", "p/c", "p/d"], series.Bands.Select(band => band.Key));
        var overflow = series.Bands[0];
        Assert.Equal("Other", overflow.Label);
        Assert.Null(overflow.SeriesSlot);
        Assert.True(overflow.Neutral);
        // Day one: 560 in total, 480 in the four named bands. Day two: everything is named.
        var firstDay = series.Points.ToList().FindIndex(point => Day(point) == "2026-01-01");
        Assert.Equal(560d, series.Points[firstDay].Value);
        Assert.Equal(80d, overflow.Points[firstDay].Value);
        Assert.Equal(0d, overflow.Points[firstDay + 1].Value);
        Assert.Equal([0, 1, 2, 3], series.Bands.Skip(1).Select(band => band.SeriesSlot!.Value));
        // The overflow band never goes negative.
        data.Points[0].TokensByModel["p/a"] = 9_999;
        Assert.Equal(0d, P.Chart(data, P.Direction.Total, P.Split.Model)!.Bands[0].Points[firstDay].Value);
    }

    [Fact]
    public void AnUnknownFeatureReadsAsOtherAndKeepsItsOwnKey()
    {
        var data = Data();
        data.Features[0].Feature = "vision";
        data.Points[0].TokensByFeature = new(StringComparer.Ordinal) { ["vision"] = 2_920_000 };
        var band = Assert.Single(P.Chart(data, P.Direction.Total, P.Split.Feature)!.Bands);
        Assert.Equal(("vision", "Other"), (band.Key, band.Label));
        Assert.Equal("Other", P.FeatureRows(data)[0].Feature);
        Assert.Equal(["Subtitle Translation", "Metadata Translation", "Subtitle Transcription", "Recommendations & Search", "Watch Companion Recaps", "Watch Companion Ask", "Other"],
            new[] { "subtitle_translation", "metadata_translation", "transcription", "embeddings", "dialogue_recap", "dialogue_ask", "other" }.Select(P.FeatureLabel));
    }

    [Fact]
    public void ChartTextFollowsTheOfficialFormats()
    {
        Assert.Equal("2.9M tokens", P.FormatValue(2_920_000));
        Assert.Equal("640K", P.FormatTick(640_000));
        Assert.Equal("Jan 2, 2026", P.DayLabel(AdminInsightsPlaybackPresentation.DayNoon("2026-01-02")));
        Assert.Equal("AI tokens per day", P.ChartLabel());
        Assert.Equal(["Total", "Input", "Output"], new[] { P.Direction.Total, P.Direction.Input, P.Direction.Output }.Select(P.DirectionLabel));
        Assert.Equal(["By model", "By feature"], new[] { P.Split.Model, P.Split.Feature }.Select(P.SplitLabel));
    }

    // ── Tables ────────────────────────────────────────────────

    [Fact]
    public void TheModelTableShowsTokensCachedOutputTotalAndShare()
    {
        var rows = P.ModelRows(Data());
        var model = rows[0];
        Assert.Equal(("openai-1/gpt-5-mini", "gpt-5-mini", "OpenAI", false, "812"), (model.Key, model.Model, model.Provider, model.Local, model.Requests));
        Assert.Null(model.Audio);
        Assert.Equal(("1.6M", "610K", "1.3M", "2.9M", "100%", 1d), (model.Input, model.Cached, model.Output, model.Total, model.SharePercent, model.ShareFill));
    }

    [Fact]
    public void ASpeechModelShowsItsAudioAcrossTheTokenColumnsAndNoShare()
    {
        var speech = P.ModelRows(Data())[1];
        Assert.Equal("Groq", speech.Provider);
        Assert.Equal(DashboardFormat.WatchTime(14_400) + " of audio", speech.Audio);
        Assert.Null(speech.SharePercent);
        Assert.Equal("36", speech.Requests);
    }

    [Fact]
    public void ACachedOrOutputlessModelShowsDashesAndLocalHardwareIsBadged()
    {
        var data = Data();
        data.Models = [Model("ollama-1/llama", "llama", 1_000, 0, "ollama", "Home"), Model("whisper-1/small", "small", 5, 5, "whisper", "Whisper"), Model("openai-1/x", "x", 5, 5)];
        var rows = P.ModelRows(data);
        Assert.Equal(("1K", "—", "—", "1K"), (rows[0].Input, rows[0].Cached, rows[0].Output, rows[0].Total));
        Assert.Equal([true, true, false], rows.Select(row => row.Local));
    }

    [Fact]
    public void TheFeatureTableListsModelsRequestsUsageAndShare()
    {
        var rows = P.FeatureRows(Data());
        var translation = rows[0];
        Assert.Equal(("subtitle_translation", "Subtitle Translation", "gpt-5-mini", "812", "2.9M tokens", "100%", 1d),
            (translation.Key, translation.Feature, translation.Models, translation.Requests, translation.Usage, translation.SharePercent, translation.ShareFill));
        var transcription = rows[1];
        Assert.Equal(("Subtitle Transcription", "whisper-large-v3-turbo", DashboardFormat.WatchTime(14_400) + " of audio"),
            (transcription.Feature, transcription.Models, transcription.Usage));
        Assert.Null(transcription.SharePercent);
        var data = Data();
        data.Features[0].Models = ["a", "b"];
        Assert.Equal("a, b", P.FeatureRows(data)[0].Models);
    }

    [Fact]
    public void ASmallShareKeepsOneDecimalAndAZeroTotalIsNoShare()
    {
        var data = Data();
        data.Summary.TotalTokens = 20_000_000;
        var row = P.ModelRows(data)[0];
        Assert.Equal("15%", row.SharePercent);
        data.Summary.TotalTokens = 58_400_000;
        Assert.Equal("5.0%", P.ModelRows(data)[0].SharePercent);
        data.Summary.TotalTokens = 0;
        Assert.Equal(("0%", 0d), (P.ModelRows(data)[0].SharePercent, P.ModelRows(data)[0].ShareFill));
    }

    // ── Text ──────────────────────────────────────────────────

    [Fact]
    public void EveryAiTextKeyRendersItsOfficialEnglish()
    {
        string T(string key, params (string, object?)[] values) => AdminInsightsText.T(key, values);
        Assert.Equal("AI usage", T("web.admin.insights.tabs.ai"));
        Assert.Equal("Tokens per day", T("web.admin.insights.ai.chart.title"));
        Assert.Equal("Input and output tokens across every AI provider", T("web.admin.insights.ai.chart.subtitle"));
        Assert.Equal("No tokens in this period", T("web.admin.insights.ai.chart.empty"));
        Assert.Equal("No AI usage in this period.", T("web.admin.insights.ai.empty"));
        Assert.Equal("Cached input is part of input. Reasoning tokens are part of output.", T("web.admin.insights.ai.models.note"));
        Assert.Equal("Local", T("web.admin.insights.ai.models.local"));
        Assert.Equal("4h of audio", T("web.admin.insights.ai.models.audio", ("duration", "4h")));
        Assert.Equal("4h of audio", T("web.admin.insights.ai.features.audio", ("duration", "4h")));
        Assert.Equal("2.9M tokens", T("web.admin.insights.ai.tokens", ("value", "2.9M")));
        Assert.Equal("Recommendations & Search", T("web.admin.insights.ai.feature.embeddings"));
        Assert.Equal("Subtitle Transcription", T("web.admin.insights.ai.feature.transcription"));
        Assert.Equal(["Feature", "Models", "Requests", "Usage", "Share"],
            new[] { "feature", "models", "requests", "usage", "share" }.Select(name => T("web.admin.insights.ai.column." + name)));
        Assert.Equal(["Model", "Requests", "Input", "Cached", "Output", "Total", "Share"],
            new[] { "model", "requests", "input", "cached", "output", "total", "share" }.Select(name => T("web.admin.insights.ai.column." + name)));
    }
}
