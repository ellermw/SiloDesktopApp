using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using SiloPlayer.Controls;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Helpers;
using static SiloPlayer.Views.Admin.LogsNativeUi;

namespace SiloPlayer.Views.Admin;

public sealed partial class AdminIssuesPage
{
    private LogsDetailSheet? _sheet;
    private AdminIssueSheet? _issue;

    public AdminIssueSheet? Issue => _issue;

    partial void InitializeIssueSheet(Grid root)
    {
        _sheet = WithId(new LogsDetailSheet(_scroll, 576), "AdminIssueSheet");
        _sheet.Closed += RetireIssue;
        root.Children.Add(_sheet);
    }

    partial void OpenIssueSheet(AdminIssue row, Button opener)
    {
        if (_sheet == null || _issue != null || _lifetime?.Owner is not { IsCurrent: true } owner) return;
        var issue = _issue = new(_api, owner, row.Id);
        issue.Changed += RenderIssue;
        _sheet.Show(T("sheet.loadingTitle"), "", SheetPlaceholder(null), opener: opener);
        _accessibility?.ApplySaved(_sheet);
        _ = issue.RefreshAsync();
    }

    partial void CloseIssueSheet()
    {
        _sheet?.Close(restoreFocus: false);
        RetireIssue();
    }

    private void RetireIssue()
    {
        if (_issue == null) return;
        _issue.Changed -= RenderIssue;
        _issue.Dispose();
        _issue = null;
    }

    private void RenderIssue()
    {
        if (_sheet == null || _issue is not { IsCurrent: true } issue) return;
        if (issue.Detail is { } detail)
        {
            var target = AdminIssueQueue.ViewerTarget(detail.Target);
            var badges = new LogsWrapPanel { Spacing = 8, RowSpacing = 4 };
            badges.Children.Add(IssueUi.StatusBadge(detail.Status));
            badges.Children.Add(IssueUi.SecondaryBadge(IssueText.CategoryLabel(detail.Category)));
            var body = IssueBody(detail);
            Action? openTitle = target.ContentId.Length == 0 ? null : () =>
                App.Services.GetService<NavigationService>()?.Navigate<ItemDetailPage>(target.ContentId);
            _sheet.Update(IssueText.TargetTitle(target), IssueText.TargetDetail(target) ?? "", body,
                headingSupplement: badges, titleAction: openTitle);
            if (IssueText.TargetDetail(target) == null) AutomationProperties.SetHelpText(_sheet, IssueText.CategoryLabel(detail.Category));
            else AutomationProperties.SetHelpText(_sheet, "");
        }
        else _sheet.Update(T("sheet.loadingTitle"), "", SheetPlaceholder(issue.Error));
        _accessibility?.ApplySaved(_sheet);
    }

    private static FrameworkElement SheetPlaceholder(string? error)
    {
        if (error != null) return WithId(ErrorText(error), "AdminIssueSheetError");
        var skeleton = Stack(12);
        foreach (var height in new[] { 24d, 96d, 160d }) skeleton.Children.Add(AdminSettingsUi.Skeleton(height));
        return WithId(skeleton, "AdminIssueSheetLoading");
    }

    private StackPanel IssueBody(AdminIssueDetail issue)
    {
        var body = WithId(Stack(18), "AdminIssueSheetBody");
        var facts = new List<FrameworkElement>();
        if (AdminIssueQueue.HasVersion(issue)) facts.Add(Fact(T("sheet.version"), AdminIssueQueue.VersionLabel(issue.Version)));
        facts.Add(Fact(T("sheet.reports"), AdminText.FormatNumber(issue.ReportCount)));
        facts.Add(Fact(T("sheet.created"), IssueDate(issue.CreatedAt)));
        facts.Add(Fact(T("sheet.updated"), IssueDate(issue.UpdatedAt)));
        body.Children.Add(Facts(facts));
        if (!string.IsNullOrEmpty(issue.ResolutionNote))
            body.Children.Add(Panel(Fact(T("sheet.note"), issue.ResolutionNote), 8, 12));
        if (issue.Tracker.State is not ("" or "none")) body.Children.Add(TrackerSection(issue));
        var reports = Section("sheet.reportsHeading");
        foreach (var report in issue.Reports) reports.Children.Add(ReportCard(report));
        body.Children.Add(reports);
        var timeline = Section("sheet.timeline");
        if (issue.Activity.Count == 0) timeline.Children.Add(Text(T("sheet.noActivity"), 14, true));
        foreach (var entry in issue.Activity) timeline.Children.Add(ActivityItem(issue, entry));
        body.Children.Add(timeline);
        return body;
    }

    private FrameworkElement TrackerSection(AdminIssueDetail issue)
    {
        var tracker = issue.Tracker;
        var section = Section("sheet.tracker");
        var facts = new List<FrameworkElement> { Fact(T("sheet.trackerState"), TrackerLabel(tracker.State)) };
        if (tracker.SyncedAt is { } synced) facts.Add(Fact(T("sheet.trackerSynced"), IssueDate(synced)));
        if (!string.IsNullOrEmpty(tracker.ExternalId))
        {
            var trackerId = Fact(T("sheet.trackerId"), tracker.ExternalId);
            if (AdminIssueSheet.TrackerLink(tracker.ExternalUrl) is { } link)
            {
                var text = (TextBlock)trackerId.Children[1];
                text.Text = "";
                text.Inlines.Add(new Hyperlink { NavigateUri = link, Inlines = { new Run { Text = tracker.ExternalId } } });
            }
            facts.Add(trackerId);
        }
        section.Children.Add(Facts(facts));
        if (!string.IsNullOrEmpty(tracker.LastError))
            section.Children.Add(ErrorText(T("sheet.trackerError", new { error = tracker.LastError })));
        return section;
    }

    private Border ReportCard(AdminIssueReport report)
    {
        var card = Stack(8);
        var name = Text(report.ReporterName);
        name.FontWeight = FontWeights.Medium;
        card.Children.Add(name);
        var date = IssueDate(report.CreatedAt);
        card.Children.Add(Text(report.PositionMs is { } ms
            ? T("sheet.reportedAtPosition", new { date, position = IssueText.Position(ms) }) : date, 12, true));
        var empty = string.IsNullOrEmpty(report.Description);
        var description = Text(empty ? T("sheet.noDescription") : report.Description);
        if (empty) description.FontStyle = Windows.UI.Text.FontStyle.Italic;
        card.Children.Add(description);
        if (report.PlaybackContext is { } playback)
            AddFacts(playback.Ended ? "sheet.playbackEnded" : "sheet.playback", "AdminIssuePlayback_", AdminIssueSheet.PlaybackFacts(playback));
        if (report.ClientObservations is { } client)
            AddFacts("sheet.observations", "AdminIssueClient_", AdminIssueSheet.ClientFacts(client));
        return Panel(card, 8, 12, border: true);

        void AddFacts(string label, string id, IReadOnlyList<(string Label, string Value)> values)
        {
            if (values.Count == 0) return;
            card.Children.Add(WithId(new Expander
            {
                Header = Text(T(label), 12, true), Content = Facts(values.Select(pair => Fact(pair.Label, pair.Value))),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            }, id + report.Id));
        }
    }

    private static FrameworkElement ActivityItem(AdminIssueDetail issue, AdminIssueActivity entry)
    {
        var row = Stack(4);
        var byline = AppStrings.Get("web.issues.activity.byline", new Dictionary<string, object?>
        {
            ["author"] = AdminIssueSheet.Author(issue, entry), ["date"] = IssueDate(entry.CreatedAt),
        });
        var heading = new LogsWrapPanel { Spacing = 8, RowSpacing = 4 };
        heading.Children.Add(Text(byline, 12, true));
        heading.Children.Add(Pill(AdminIssueSheet.Audience(issue, entry)));
        row.Children.Add(heading);
        if (entry.Kind == "status")
        {
            var status = Text(IssueText.StatusChangeText(entry.StatusTo));
            status.FontWeight = FontWeights.Medium;
            row.Children.Add(status);
        }
        if (entry.Body.Length > 0) row.Children.Add(Text(entry.Body));
        return new Border { Child = row, BorderBrush = Brush("BorderBrush"), BorderThickness = new(1, 0, 0, 0), Padding = new(10, 0, 0, 0) };
    }

    private Grid Facts(IEnumerable<FrameworkElement> facts)
    {
        var grid = new Grid { ColumnSpacing = 12, RowSpacing = 8 };
        foreach (var fact in facts) grid.Children.Add(fact);
        void Layout(double width)
        {
            var columns = width >= 365 * (_accessibility?.TextScaleFactor ?? 1) ? 2 : 1;
            if (grid.ColumnDefinitions.Count == columns) return;
            grid.ColumnDefinitions.Clear();
            grid.RowDefinitions.Clear();
            for (var column = 0; column < columns; column++) grid.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            for (var index = 0; index < grid.Children.Count; index++)
            {
                if (index % columns == 0) grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
                var fact = (FrameworkElement)grid.Children[index];
                Grid.SetColumn(fact, index % columns);
                Grid.SetRow(fact, index / columns);
            }
        }
        Layout(0);
        grid.SizeChanged += (_, args) => Layout(args.NewSize.Width);
        return grid;
    }

    private static StackPanel Fact(string label, string value)
    {
        var field = Stack(2);
        field.Children.Add(Text(label, 12, true));
        field.Children.Add(Text(value, 13));
        return field;
    }

    private static StackPanel Section(string key)
    {
        var section = Stack(8);
        var title = Text(T(key), 12, true);
        title.FontWeight = FontWeights.SemiBold;
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level2);
        section.Children.Add(title);
        return section;
    }

    private static TextBlock ErrorText(string message)
    {
        var text = Text(message, 13);
        text.Foreground = AdminMonitorUi.Solid(AdminMonitorUi.Destructive);
        return text;
    }

    private static string IssueDate(DateTimeOffset date) => DateTimeDisplay.FormatDate(date, medium: true) + " " + DateTimeDisplay.FormatTime(date);
}
