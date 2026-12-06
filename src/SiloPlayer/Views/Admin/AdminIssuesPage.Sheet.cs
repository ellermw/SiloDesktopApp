using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using SiloPlayer.Controls;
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
        _sheet = WithId(new LogsDetailSheet(_scroll, 672), "AdminIssueSheet");
        _sheet.Closed += RetireIssue;
        root.Children.Add(_sheet);
    }

    partial void OpenIssueSheet(AdminIssue row, Button opener)
    {
        if (_sheet == null || _issue != null || _lifetime?.Owner is not { IsCurrent: true } owner) return;
        var issue = _issue = new(_api, owner, row.Id);
        _openIssueId = row.Id;
        issue.Changed += RenderIssue;
        _sheet.Show(T("sheet.loadingTitle"), "", SheetPlaceholder(null), opener: opener);
        _accessibility?.ApplySaved(_sheet);
        _ = issue.RefreshAsync();
    }

    partial void CloseIssueSheet()
    {
        _openIssueId = null;
        RetireIssue();
        _issueActionDialog?.Hide();
        _sheet?.Close(restoreFocus: false);
    }

    private void RetireIssue()
    {
        if (_issue == null) return;
        _issue.Changed -= RenderIssue;
        _issue.Dispose();
        _issue = null;
        if (_openIssueId is { } id)
        {
            var focus = _queueButtons.GetValueOrDefault(id) ?? (Control)_search;
            focus.Focus(FocusState.Programmatic);
        }
        _openIssueId = null;
        _replyDraft = "";
        _replyTo = null;
        _replyPicker = null;
        _replyInput = null;
        _replySend = null;
    }

    private void RenderIssue()
    {
        if (_sheet == null || _issue is not { IsCurrent: true } issue) return;
        if (issue.Detail is { } detail)
        {
            var target = AdminIssueQueue.ViewerTarget(detail.Target);
            var badges = IssueBadges(detail);
            var lead = IssuePoster(detail.PosterUrl, detail.Target.Kind, _sheet.ActualWidth is > 0 and < 560 ? 48 : 56);
            var bar = IssueActionBar(issue, detail);
            var body = IssueBody(issue, detail);
            Action? openTitle = target.ContentId.Length == 0 ? null : () =>
                App.Services.GetService<NavigationService>()?.Navigate<ItemDetailPage>(target.ContentId);
            _sheet.Update(AdminIssueSummary.TitleWithYear(detail.Target), IssueText.TargetDetail(target) ?? "", body, IssueFooter(issue, detail),
                headingLead: lead, headingSupplement: badges, titleAction: openTitle, bar: bar, titleLinkIcon: openTitle != null);
            AutomationProperties.SetHelpText(_sheet, IssueText.TargetDetail(target) == null ? IssueText.CategoryLabel(detail.Category) : "");
            _accessibility?.ApplySaved(badges);
            _accessibility?.ApplySaved(bar);
            _accessibility?.ApplySaved(body);
        }
        else
        {
            var placeholder = SheetPlaceholder(issue.Error);
            _sheet.Update(T("sheet.loadingTitle"), "", placeholder);
            _accessibility?.ApplySaved(placeholder);
        }
    }

    private static FrameworkElement SheetPlaceholder(string? error)
    {
        if (error != null) return WithId(ErrorText(error), "AdminIssueSheetError");
        var skeleton = Stack(12);
        foreach (var height in new[] { 24d, 96d, 160d }) skeleton.Children.Add(AdminSettingsUi.Skeleton(height));
        return WithId(skeleton, "AdminIssueSheetLoading");
    }

    private StackPanel IssueBody(AdminIssueSheet model, AdminIssueDetail issue)
    {
        var body = WithId(Stack(24), "AdminIssueSheetBody");
        body.Padding = new(0, 0, 0, 8);
        if (FilesSection(issue) is { } files) body.Children.Add(files);
        var reports = Section("sheet.reportsHeading");
        var cards = Stack(12);
        foreach (var report in issue.Reports) cards.Children.Add(ReportCard(report));
        reports.Children.Add(cards);
        body.Children.Add(reports);

        var facts = new List<FrameworkElement>();
        if (AdminIssueQueue.HasVersion(issue)) facts.Add(IssueUi.Fact(T("sheet.version"), AdminIssueQueue.VersionLabel(issue.Version)));
        facts.Add(IssueUi.Fact(T("sheet.reports"), AdminText.FormatNumber(issue.ReportCount)));
        facts.Add(IssueUi.Fact(T("sheet.created"), IssueUi.MediumDateTime(issue.CreatedAt)));
        facts.Add(IssueUi.Fact(T("sheet.updated"), IssueUi.MediumDateTime(issue.UpdatedAt)));
        body.Children.Add(Tile(Facts(facts), .25));
        if (!string.IsNullOrEmpty(issue.ResolutionNote))
        {
            var note = Stack(4);
            note.Children.Add(IssueUi.Text(T("sheet.note"), 12, muted: true, weight: FontWeights.Medium));
            var text = IssueUi.Text(issue.ResolutionNote);
            text.TextReadingOrder = TextReadingOrder.DetectFromContent;
            text.IsTextSelectionEnabled = true;
            note.Children.Add(text);
            body.Children.Add(Tile(note, .4));
        }
        if (issue.Tracker.State is not ("" or "none")) body.Children.Add(TrackerSection(model, issue));
        var timeline = Section("sheet.timeline");
        if (issue.Activity.Count == 0) timeline.Children.Add(Text(T("sheet.noActivity"), 12, true));
        else
        {
            var entries = Stack(16);
            foreach (var entry in issue.Activity)
            {
                var heading = new LogsWrapPanel { Spacing = 8, RowSpacing = 4, CenterItemsVertically = true };
                heading.Children.Add(Pill(AdminIssueSheet.Audience(issue, entry)));
                if (AdminIssueSheet.RelayStateLabel(entry) is { } relay)
                    heading.Children.Add(WithId(IssueUi.SmallSecondaryBadge(relay), "AdminIssueRelay_" + entry.Id));
                var item = IssueUi.ActivityItem(AdminIssueSheet.Author(issue, entry), entry.CreatedAt,
                    entry.Kind, entry.StatusTo, entry.Body, heading);
                // The marker sits on the rule: size-2 circle, bg-border, with a 2px ring in the page colour.
                var ring = new Microsoft.UI.Xaml.Shapes.Ellipse
                {
                    Width = 12, Height = 12, Margin = new(-23, 4, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                    Fill = Brush("AppBackgroundBrush"), IsHitTestVisible = false,
                };
                var dot = new Microsoft.UI.Xaml.Shapes.Ellipse
                {
                    Width = 8, Height = 8, Margin = new(-21, 6, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                    Fill = Brush("BorderBrush"), IsHitTestVisible = false,
                };
                AutomationProperties.SetAccessibilityView(ring, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
                AutomationProperties.SetAccessibilityView(dot, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
                entries.Children.Add(new Grid { Children = { item, ring, dot } });
            }
            timeline.Children.Add(new Border
            {
                Child = entries,
                BorderBrush = Tint("BorderBrush", .8),
                BorderThickness = new(1, 0, 0, 0),
                Padding = new(16, 0, 0, 0),
            });
        }
        body.Children.Add(timeline);
        return body;
    }

    /// <summary><c>border border-border/60 bg-muted/25 rounded-lg p-3.5</c>.</summary>
    private static Border Tile(UIElement child, double muted) => new()
    {
        Child = child, Padding = new(14), CornerRadius = new(12), BorderThickness = new(1),
        BorderBrush = Tint("BorderBrush", .6), Background = Tint("MutedBrush", muted),
    };

    private FrameworkElement TrackerSection(AdminIssueSheet model, AdminIssueDetail issue)
    {
        var tracker = issue.Tracker;
        var section = Section("sheet.tracker");
        var facts = new List<FrameworkElement> { IssueUi.Fact(T("sheet.trackerState"), TrackerLabel(tracker.State)) };
        if (tracker.SyncedAt is { } synced) facts.Add(IssueUi.Fact(T("sheet.trackerSynced"), IssueUi.MediumDateTime(synced)));
        if (!string.IsNullOrEmpty(tracker.ExternalId))
        {
            var trackerId = IssueUi.Fact(T("sheet.trackerId"), tracker.ExternalId);
            if (AdminIssueSheet.TrackerLink(tracker.ExternalUrl) is { } link)
            {
                var text = (TextBlock)trackerId.Children[1];
                text.Text = "";
                text.Inlines.Add(new Hyperlink { NavigateUri = link, Inlines = { new Run { Text = tracker.ExternalId } } });
                // The id link ends in an external-link icon (size-3, inline-flex gap-1).
                var icon = IssueUi.Icon("external-link", 12, Brush("PrimaryTextBrush"));
                icon.VerticalAlignment = VerticalAlignment.Center;
                var margin = text.Margin;
                text.Margin = new(0);
                trackerId.Children.Remove(text);
                trackerId.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = margin, Children = { text, icon } });
            }
            facts.Add(trackerId);
        }
        section.Children.Add(Facts(facts));
        if (!string.IsNullOrEmpty(tracker.LastError))
            section.Children.Add(ErrorText(T("sheet.trackerError", new { error = tracker.LastError })));
        if (AdminIssueSheet.CanForward(issue))
        {
            var forward = Small(Command("sheet.forward", "AdminIssueForward", () => RunIssueActionAsync(model, issue, AdminIssueCommand.Forward), icon: "send"));
            forward.HorizontalAlignment = HorizontalAlignment.Left;
            section.Children.Add(forward);
        }
        return section;
    }

    /// <summary>One report: an initial avatar, the reporter, when and where in the title, Reply, the words and the collapsible details.</summary>
    private Border ReportCard(AdminIssueReport report)
    {
        var card = Stack(10);
        var initial = report.ReporterName.Trim() is { Length: > 0 } trimmed
            ? System.Globalization.StringInfo.GetNextTextElement(trimmed).ToUpperInvariant() : "?";
        var avatarText = Text(initial, 12);
        avatarText.FontWeight = FontWeights.SemiBold;
        avatarText.HorizontalAlignment = HorizontalAlignment.Center;
        avatarText.VerticalAlignment = VerticalAlignment.Center;
        avatarText.Foreground = Brush("SecondaryTextBrush");
        var avatar = new Border
        {
            Width = 28, Height = 28, CornerRadius = new(14), Background = Brush("SecondaryBackgroundBrush"), Child = avatarText,
            VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false,
        };
        AutomationProperties.SetAccessibilityView(avatar, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        var name = WithId(Text(report.ReporterName), "AdminIssueReporter_" + report.Id);
        name.LineHeight = 0;
        name.FontWeight = FontWeights.Medium;
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        name.TextWrapping = TextWrapping.NoWrap;
        name.TextReadingOrder = TextReadingOrder.DetectFromContent;
        name.VerticalAlignment = VerticalAlignment.Center;
        var reply = Command("sheet.replyToReport", "AdminIssueReplyTo_" + report.Id, () =>
        {
            if (_replyPicker != null) SetSelected(_replyPicker, report.Id);
            _replyInput?.Focus(FocusState.Keyboard);
            return Task.CompletedTask;
        }, style: "GhostButtonStyle");
        reply.MinHeight = 28;
        reply.Height = 28;
        reply.Padding = new(8, 0, 8, 0);
        reply.FontSize = 12;
        reply.VerticalAlignment = VerticalAlignment.Center;
        var meta = new LogsWrapPanel { Spacing = 6, RowSpacing = 2, CenterItemsVertically = true };
        meta.Children.Add(Text(IssueUi.MediumDateTime(report.CreatedAt), 12, true));
        if (report.PositionMs is { } position) meta.Children.Add(PositionChip(IssueText.Position(position)));
        var head = new Grid { ColumnSpacing = 10, RowSpacing = 0 };
        head.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        head.RowDefinitions.Add(new() { Height = GridLength.Auto });
        head.RowDefinitions.Add(new() { Height = GridLength.Auto });
        Grid.SetRowSpan(avatar, 2);
        Grid.SetColumn(name, 1);
        Grid.SetColumn(reply, 2);
        Grid.SetColumn(meta, 1);
        Grid.SetRow(meta, 1);
        Grid.SetColumnSpan(meta, 2);
        head.Children.Add(avatar);
        head.Children.Add(name);
        head.Children.Add(reply);
        head.Children.Add(meta);
        card.Children.Add(head);
        // The reporter and Reply sit on one baseline: both are centred in the row, but their font sizes differ, so nudge the button.
        var nudge = new Microsoft.UI.Xaml.Media.TranslateTransform();
        reply.RenderTransform = nudge;
        void AlignBaseline()
        {
            if (!name.IsLoaded || FindLabel(reply) is not { } label) return;
            var delta = name.TransformToVisual(head).TransformPoint(new(0, (float)name.BaselineOffset)).Y -
                label.TransformToVisual(head).TransformPoint(new(0, (float)label.BaselineOffset)).Y;
            if (Math.Abs(delta) > .25) nudge.Y += delta;
        }
        head.SizeChanged += (_, _) => AlignBaseline();
        reply.Loaded += (_, _) => AlignBaseline();
        var empty = string.IsNullOrEmpty(report.Description);
        var description = IssueUi.Text(empty ? T("sheet.noDescription") : report.Description, muted: empty);
        description.TextReadingOrder = TextReadingOrder.DetectFromContent;
        description.LineHeight = 22;
        description.IsTextSelectionEnabled = !empty;
        if (empty) description.FontStyle = Windows.UI.Text.FontStyle.Italic;
        card.Children.Add(description);
        if (report.PlaybackContext is { } playback)
            AddFacts(playback.Ended ? "sheet.playbackEnded" : "sheet.playback", "AdminIssuePlayback_", AdminIssueSheet.PlaybackFacts(playback));
        if (report.ClientObservations is { } client)
            AddFacts("sheet.observations", "AdminIssueClient_", AdminIssueSheet.ClientFacts(client));
        return IssueUi.Card(card, new(14));

        void AddFacts(string label, string id, IReadOnlyList<(string Label, string Value)> values)
        {
            if (values.Count == 0) return;
            var title = Text(T(label), 12, true);
            title.FontWeight = FontWeights.Medium;
            card.Children.Add(WithId(new Expander
            {
                Header = title, Content = Facts(values.Select(pair => IssueUi.Fact(pair.Label, pair.Value))),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Background = Tint("MutedBrush", .25), BorderBrush = Tint("BorderBrush", .6), BorderThickness = new(1), CornerRadius = new(6),
            }, id + report.Id));
        }
    }

    private static TextBlock? FindLabel(DependencyObject root)
    {
        if (root is TextBlock text && text.Text.Length > 0) return text;
        for (var index = 0; index < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root); index++)
            if (FindLabel(Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, index)) is { } found) return found;
        return null;
    }

    /// <summary>The position in the title as a mono chip with a clock (<c>bg-muted rounded px-1.5 py-0.5 font-mono text-[0.6875rem]</c>).</summary>
    private static Border PositionChip(string position)
    {
        var text = Text(position, 11, mono: true);
        text.LineHeight = 16;
        text.FlowDirection = FlowDirection.LeftToRight;
        text.Foreground = Brush("PrimaryTextBrush");
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { IssueUi.Icon("clock", 10, Brush("PrimaryTextBrush")), text } };
        content.Children[0].Opacity = .7;
        var chip = new Border { Child = content, CornerRadius = new(4), Padding = new(6, 1, 6, 1), Background = Brush("SecondaryBackgroundBrush"), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(chip, position);
        return chip;
    }

    private Grid Facts(IEnumerable<FrameworkElement> facts)
    {
        var grid = new Grid { ColumnSpacing = 12, RowSpacing = 8 };
        foreach (var fact in facts) grid.Children.Add(fact);
        void Layout(double width)
        {
            var columns = width >= 365 * (_accessibility?.TextScaleFactor ?? 1) ? 2 : 1;
            if (grid.ColumnDefinitions.Count != columns) IssueUi.LayoutFacts(grid, columns);
        }
        Layout(0);
        grid.SizeChanged += (_, args) => Layout(args.NewSize.Width);
        return grid;
    }

    private static StackPanel Section(string key, object? values = null)
    {
        var section = Stack(8);
        var title = Text(T(key, values), 12, true);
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

}
