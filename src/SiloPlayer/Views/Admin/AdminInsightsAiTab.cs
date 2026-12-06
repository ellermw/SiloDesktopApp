using Microsoft.UI.Text;
using SiloPlayer.Controls.Admin;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using A = SiloPlayer.Controls.AdminMonitorUi;
using P = SiloPlayer.Core.Services.Admin.AdminInsightsAiPresentation;

namespace SiloPlayer.Views.Admin;

/// <summary>
/// Insights › AI usage (official <c>AiUsageTab.tsx</c>, cdf344f9 / PR #5823): the tokens and audio the AI providers handled over the window, per
/// day, model and feature. It is kept per UTC day for the whole server, so only the range applies. A server without the route answers 404, 405 or
/// 501 and the tab shows the same "not provided" state the other tabs show.
/// </summary>
internal sealed class AdminInsightsAiTab(AdminInsightsPage page) : AdminInsightsTabBase<AdminInsightsAI>(page)
{
    private P.Direction _direction = P.Direction.Total;
    private P.Split _split = P.Split.Model;

    protected override string KeyFor(AdminInsightsFilterState filters) => AdminInsightsApi.AiPath(Window(filters));

    protected override Task<AdminInsightsAI> LoadAsync(MonitorAuthorityLease lease, AdminInsightsFilterState filters, bool refresh, CancellationToken ct)
        => Page.Insights.GetAiAsync(lease, Window(filters), refresh, ct);

    private static AdminInsightsWindow Window(AdminInsightsFilterState filters) => filters.ToWindow(omitLibrary: true, omitUser: true);

    protected override FrameworkElement BuildSkeleton() => AdminInsightsLayout.Stack(AdminInsightsLayout.KpiSkeleton(), AdminInsightsLayout.CardSkeleton(288));

    private static string I(string key, params (string, object?)[] values) => AdminInsightsText.T(key, values);

    protected override FrameworkElement BuildBody(AdminInsightsAI data, AdminInsightsFilterState filters)
    {
        var notice = P.Notice(data);
        var banner = notice == null ? null : AdminInsightsUi.Notice(notice);
        if (P.IsEmpty(data))
            return AdminInsightsLayout.Stack(banner, new Border
            {
                CornerRadius = new CornerRadius(16), Padding = new Thickness(24, 40, 24, 40), Background = A.Solid(A.Surface),
                Child = AdminInsightsLayout.Empty(I("web.admin.insights.ai.empty")),
            });
        return AdminInsightsLayout.Stack(banner, AdminInsightsLayout.KpiGrid(P.Kpis(data)), ChartCard(data), ModelsCard(data), FeaturesCard(data));
    }

    // ── Tokens per day ───────────────────────────────────────

    private FrameworkElement ChartCard(AdminInsightsAI data)
    {
        AdminInsightsCard? card = null;
        FrameworkElement DirectionToggle() => AdminInsightsLayout.Toggle(
            new[] { P.Direction.Total, P.Direction.Input, P.Direction.Output }.Select(value => (value, P.DirectionLabel(value), P.DirectionLabel(value))).ToArray(),
            _direction, direction => { _direction = direction; card!.Rebuild(); });
        FrameworkElement SplitToggle() => AdminInsightsLayout.Toggle(
            new[] { P.Split.Model, P.Split.Feature }.Select(value => (value, P.SplitLabel(value), P.SplitLabel(value))).ToArray(),
            _split, split => { _split = split; card!.Rebuild(); });
        card = new AdminInsightsCard(I("web.admin.insights.ai.chart.title"), I("web.admin.insights.ai.chart.subtitle"),
            () => [DirectionToggle(), _direction == P.Direction.Total ? SplitToggle() : null], () => Chart(data));
        return card;
    }

    private FrameworkElement Chart(AdminInsightsAI data)
    {
        if (data.Summary.TotalTokens == 0 || P.Chart(data, _direction, _split) is not { } series)
            return AdminInsightsLayout.Empty(I("web.admin.insights.ai.chart.empty"));
        var chart = new DashboardLineChart
        {
            Points = series.Points,
            Bands = series.Bands,
            SeriesLabel = series.SeriesLabel,
            EdgeLabels = series.EdgeLabels,
            FormatValue = P.FormatValue,
            FormatTick = P.FormatTick,
            FormatTimestamp = P.DayLabel,
            MinTickStep = 1,
            AccessibleLabel = P.ChartLabel(),
            PlotHeight = 220,
        };
        chart.Build();
        return chart;
    }

    // ── By model ─────────────────────────────────────────────

    private static FrameworkElement ModelsCard(AdminInsightsAI data)
        => new AdminInsightsCard(I("web.admin.insights.ai.models.title"), null, null, () =>
        {
            var table = new AdminInsightsTable(7);
            for (var column = 1; column <= 6; column++) table.Align(column, HorizontalAlignment.Right);
            table.AddHeader([AdminInsightsTable.HeaderText(I("web.admin.insights.ai.column.model")), Right(I("web.admin.insights.ai.column.requests")),
                Right(I("web.admin.insights.ai.column.input")), Right(I("web.admin.insights.ai.column.cached")), Right(I("web.admin.insights.ai.column.output")),
                Right(I("web.admin.insights.ai.column.total")), Right(I("web.admin.insights.ai.column.share"))]);
            foreach (var row in P.ModelRows(data))
            {
                var name = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                var model = A.Text(row.Model, 12, A.Foreground, FontWeights.Medium, trim: false);
                model.FontFamily = A.Mono;
                name.Children.Add(model);
                name.Children.Add(AdminInsightsTable.OutlineBadge(row.Provider));
                if (row.Local) name.Children.Add(SecondaryBadge(I("web.admin.insights.ai.models.local")));
                var share = row.SharePercent == null ? Value(DashboardFormat.Dash, A.Foreground) : AdminInsightsTable.ShareBar(row.ShareFill, row.SharePercent);
                if (row.Audio != null)
                    table.AddRow([name, Value(row.Requests, A.Foreground), Value(row.Audio, A.Muted), share], spans: [1, 1, 4, 1]);
                else
                    table.AddRow([name, Value(row.Requests, A.Foreground), Value(row.Input, A.Foreground), Value(row.Cached, A.Muted), Value(row.Output, A.Foreground),
                        Value(row.Total, A.Foreground, FontWeights.SemiBold), share]);
            }
            var note = A.Text(I("web.admin.insights.ai.models.note"), 12, A.Muted, trim: false);
            note.Margin = new Thickness(0, 12, 0, 0);
            return new StackPanel { Children = { table, note } };
        });

    // ── By feature ───────────────────────────────────────────

    private static FrameworkElement FeaturesCard(AdminInsightsAI data)
        => new AdminInsightsCard(I("web.admin.insights.ai.features.title"), null, null, () =>
        {
            var table = new AdminInsightsTable(5);
            table.Align(2, HorizontalAlignment.Right).Align(3, HorizontalAlignment.Right).Align(4, HorizontalAlignment.Right);
            table.AddHeader([AdminInsightsTable.HeaderText(I("web.admin.insights.ai.column.feature")), AdminInsightsTable.HeaderText(I("web.admin.insights.ai.column.models")),
                Right(I("web.admin.insights.ai.column.requests")), Right(I("web.admin.insights.ai.column.usage")), Right(I("web.admin.insights.ai.column.share"))]);
            foreach (var row in P.FeatureRows(data))
            {
                var models = A.Text(row.Models, 12, A.Muted, trim: false);
                models.FontFamily = A.Mono;
                table.AddRow([A.Text(row.Feature, 14, A.Foreground, FontWeights.Medium, trim: false), models, Value(row.Requests, A.Foreground),
                    Value(row.Usage, A.Foreground, FontWeights.SemiBold),
                    row.SharePercent == null ? Value(DashboardFormat.Dash, A.Foreground) : AdminInsightsTable.ShareBar(row.ShareFill, row.SharePercent)]);
            }
            return table;
        });

    private static TextBlock Right(string text)
    {
        var label = AdminInsightsTable.HeaderText(text);
        label.HorizontalAlignment = HorizontalAlignment.Right;
        return label;
    }

    private static TextBlock Value(string text, Windows.UI.Color color, Windows.UI.Text.FontWeight? weight = null)
    {
        var block = A.Text(text, 14, color, weight, trim: false);
        block.HorizontalAlignment = HorizontalAlignment.Right;
        return block;
    }

    /// <summary>The shadcn <c>Badge variant="secondary"</c> at 10px: the "Local" chip of a model that runs on the administrator's own hardware.</summary>
    private static Border SecondaryBadge(string text)
    {
        var badge = A.Badge(text, A.Foreground, fontSize: 10, backgroundAlpha: 0.10, borderAlpha: 0, radius: 999);
        badge.Padding = new Thickness(6, 1, 6, 1);
        return badge;
    }
}
