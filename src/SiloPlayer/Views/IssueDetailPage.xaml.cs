using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Issues;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;

namespace SiloPlayer.Views;

/// <summary>
/// One of the viewer's issues (WebUI <c>pages/IssueDetail.tsx</c> behind <c>RequireIssuesEnabled</c>, official #5579 at bc17dc056):
/// the status and category, the title linked to its page, the facts, what the viewer said, the admin's note, the timeline,
/// Reopen, a comment, "It's fixed for me" and Withdraw. The navigation parameter is the report id.
/// </summary>
public sealed partial class IssueDetailPage : Page
{
    private const char AuthorMark = '';
    private readonly IssueStatusStore _status;
    private readonly IssuesPageGate _gate;
    private readonly AccessibilityService? _accessibility;
    private CancellationTokenSource? _visit;
    private bool _redirected;
    private bool _confirming;
    private string? _reportId;

    public IssueDetailViewModel ViewModel { get; }

    public IssueDetailPage()
    {
        _status = App.Services.GetRequiredService<IssueStatusStore>();
        _accessibility = App.Services.GetService<AccessibilityService>();
        ViewModel = new IssueDetailViewModel(App.Services.GetRequiredService<IssuesApi>(), _status);
        _gate = new IssuesPageGate(_status);
        InitializeComponent();
        BackIcon.Content = WebUiIcon.Create("arrow-left", 16, IssueUi.Resource("SecondaryTextBrush"));
        AutomationProperties.SetLabeledBy(CommentBox, CommentLabel);
        AdminNoteCard.Background = MutedHalf();
        AppLocalization.Register(this, () => { AppLocalization.ApplyDirection(this); Render(); });
        TitleLink.PointerEntered += (_, _) => TitleLinkText.TextDecorations = Windows.UI.Text.TextDecorations.Underline;
        TitleLink.PointerExited += (_, _) => TitleLinkText.TextDecorations = Windows.UI.Text.TextDecorations.None;
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _visit?.Cancel();
        _visit = new CancellationTokenSource();
        var visit = _visit.Token;
        _redirected = false;
        _reportId = e.Parameter as string;
        ViewModel.PropertyChanged += ViewModel_PropertyChanged;
        _gate.Changed += Gate_Changed;
        _status.Changed += Status_Changed;
        Render();
        // The gate opening starts the read (Gate_Changed); a page is new for each issue, so it opens once.
        await _gate.EvaluateAsync(visit);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _visit?.Cancel();
        ViewModel.Close();
        ViewModel.PropertyChanged -= ViewModel_PropertyChanged;
        _gate.Changed -= Gate_Changed;
        _status.Changed -= Status_Changed;
        base.OnNavigatedFrom(e);
    }

    private void Status_Changed() => DispatcherQueue.TryEnqueue(() =>
    {
        if (_visit is not { IsCancellationRequested: false }) return;
        _gate.Follow();
        Render(); // the comment form follows the status
    });

    private void Gate_Changed()
    {
        Render();
        if (_gate.State == IssuesGateState.Closed && !_redirected && _visit is { IsCancellationRequested: false })
        {
            _redirected = true;
            App.Services.GetRequiredService<NavigationService>().NavigateReplacingCurrentEntry<HomePage>();
        }
        else if (_gate.State == IssuesGateState.Open && _reportId != null && ViewModel.ReportId != _reportId && _visit is { IsCancellationRequested: false })
            _ = ViewModel.LoadAsync(_reportId);
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e) => Render();

    internal async Task CatchUpAfterReconnectAsync()
    {
        if (_visit is not { IsCancellationRequested: false } visit) return;
        var hadStartedReading = ViewModel.ReportId != null;
        await _gate.EvaluateAsync(visit.Token, refresh: true);
        // Opening the gate starts the first read; a pending action owns its own reread.
        if (!visit.IsCancellationRequested && _gate.State == IssuesGateState.Open && hadStartedReading && !ViewModel.IsActionPending)
            await ViewModel.RefreshAsync();
    }

    private async void GateRetry_Click(object sender, RoutedEventArgs e)
    {
        if (_visit is not { IsCancellationRequested: false } visit) return;
        await _gate.EvaluateAsync(visit.Token);
    }

    private void Retry_Click(object sender, RoutedEventArgs e) => _ = ViewModel.RetryAsync();

    // <Link to="/issues">: a new history entry, as the WebUI link.
    private void Back_Click(object sender, RoutedEventArgs e) => App.Services.GetRequiredService<NavigationService>().Navigate<IssuesPage>();

    private void TitleLink_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Report?.Target?.ContentId is { Length: > 0 } contentId)
            App.Services.GetRequiredService<NavigationService>().Navigate<ItemDetailPage>(contentId);
    }

    private void CommentBox_TextChanged(object sender, TextChangedEventArgs e) => RenderComment();

    private async void SendComment_Click(object sender, RoutedEventArgs e)
    {
        var text = CommentBox.Text;
        if (!IssueDetailViewModel.CanSendComment(text)) return;
        var outcome = await ViewModel.CommentAsync(text);
        if (outcome.Succeeded) CommentBox.Text = "";
        else Toast(outcome);
    }

    private async void Reopen_Click(object sender, RoutedEventArgs e) => Toast(await ViewModel.ReopenAsync());

    private async void Fixed_Click(object sender, RoutedEventArgs e) => Toast(await ViewModel.ResolveAsync());

    private async void Withdraw_Click(object sender, RoutedEventArgs e)
    {
        if (_confirming || ViewModel.IsActionPending || XamlRoot == null || _visit is not { IsCancellationRequested: false } visit) return;
        // ConfirmDialog variant="destructive": "Withdraw this issue?" / "Your issue and comments will be deleted." / Withdraw issue / Cancel.
        var dialog = MediaItemCardActions.Localize(new ContentDialog
        {
            XamlRoot = XamlRoot, Title = "Withdraw this issue?", Content = "Your issue and comments will be deleted.",
            PrimaryButtonText = "Withdraw issue", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close,
            PrimaryButtonStyle = (Style)Application.Current.Resources["DestructiveButtonStyle"],
        }, title: "web.issues.detail.withdrawConfirm.title", primaryButton: "web.issues.detail.withdraw", closeButton: "common.cancel");
        MediaItemCardActions.BindText(dialog, "Content", element => element.Content = AppStrings.Get("web.issues.detail.withdrawConfirm.description"));
        ContentDialogResult choice;
        _confirming = true;
        try { choice = await dialog.ShowAsync(); }
        finally { _confirming = false; }
        if (choice != ContentDialogResult.Primary || visit.IsCancellationRequested) return;
        var outcome = await ViewModel.WithdrawAsync();
        Toast(outcome);
        // On success replace this issue entry, not the page the viewer may have moved to.
        if (outcome.Withdrawn && !visit.IsCancellationRequested)
            App.Services.GetRequiredService<NavigationService>().NavigateReplacingCurrentEntry<IssuesPage>();
    }

    private static void Toast(IssueActionOutcome outcome)
    {
        if (outcome.Message.Length == 0) return;
        var toast = App.Services.GetService<ToastService>();
        if (outcome.Succeeded) toast?.Success(outcome.Message);
        else toast?.Error(outcome.Message);
    }

    private void Render()
    {
        if (Column == null) return;
        var open = _gate.State == IssuesGateState.Open;
        GateLoadingText.Visibility = _gate.State is IssuesGateState.Loading or IssuesGateState.Closed ? Visibility.Visible : Visibility.Collapsed;
        GateErrorPanel.Visibility = _gate.State == IssuesGateState.Failed ? Visibility.Visible : Visibility.Collapsed;
        if (_gate.State == IssuesGateState.Failed) GateErrorText.Text = IssuesPageGate.ErrorText(_gate.Error);
        BackButton.Visibility = open ? Visibility.Visible : Visibility.Collapsed;

        LoadingPanel.Visibility = open && ViewModel.IsLoading && ViewModel.Report == null ? Visibility.Visible : Visibility.Collapsed;
        ErrorCard.Visibility = open && ViewModel.LoadError != IssueDetailLoadError.None && ViewModel.Report == null ? Visibility.Visible : Visibility.Collapsed;
        ErrorText.Text = AppStrings.Get(ViewModel.LoadError == IssueDetailLoadError.NotFound ? "web.issues.detail.notFound" : "web.issues.detail.loadFailed");
        RetryButton.Visibility = ViewModel.LoadError == IssueDetailLoadError.NotFound ? Visibility.Collapsed : Visibility.Visible;

        var report = open ? ViewModel.Report : null;
        ReportPanel.Visibility = report != null ? Visibility.Visible : Visibility.Collapsed;
        if (report != null)
        {
            RenderReport(report);
            // Only the text this page builds itself: the shell scales the page once after navigation, and scaling a button
            // again after its template appeared would scale its text twice.
            _accessibility?.ApplySaved(BadgeHost);
            _accessibility?.ApplySaved(FactsGrid);
            _accessibility?.ApplySaved(TimelineHost);
        }
    }

    private void RenderReport(IssueReport report)
    {
        var target = report.Target ?? new IssueTarget();
        var closed = report.Status != IssueReport.Open;
        var pending = ViewModel.IsActionPending;

        BadgeHost.Content = IssueUi.StatusBadge(report.Status);
        CategoryText.Text = IssueText.CategoryLabel(report.Category);
        ReceiptTitle.Visibility = ReceiptDetail.Visibility = report.Receipt ? Visibility.Visible : Visibility.Collapsed;
        var linked = !report.Receipt && target.ContentId.Length > 0;
        TitleLink.Visibility = linked ? Visibility.Visible : Visibility.Collapsed;
        TitlePlain.Visibility = !report.Receipt && !linked ? Visibility.Visible : Visibility.Collapsed;
        TitleLinkText.Text = TitlePlain.Text = IssueText.TargetTitle(target);
        AutomationProperties.SetName(TitleLink, TitleLinkText.Text);
        var detail = report.Receipt ? null : IssueText.TargetDetail(target);
        DetailText.Text = detail ?? "";
        DetailText.Visibility = detail != null ? Visibility.Visible : Visibility.Collapsed;

        RenderFacts(report, target);

        var said = !report.Receipt && !string.IsNullOrEmpty(report.Description);
        DescriptionSection.Visibility = said ? Visibility.Visible : Visibility.Collapsed;
        DescriptionText.Text = report.Description ?? "";
        PlaybackText.Visibility = report.PlaybackAttached ? Visibility.Visible : Visibility.Collapsed;
        PlaybackOnlyText.Visibility = !said && !report.Receipt && report.PlaybackAttached ? Visibility.Visible : Visibility.Collapsed;

        var note = !report.Receipt && closed && !string.IsNullOrEmpty(report.ResolutionNote);
        AdminNoteCard.Visibility = note ? Visibility.Visible : Visibility.Collapsed;
        AdminNoteText.Text = report.ResolutionNote ?? "";

        RenderTimeline(report);

        ReopenCard.Visibility = !report.Receipt && closed ? Visibility.Visible : Visibility.Collapsed;
        ReopenButton.IsEnabled = !pending;
        CommentForm.Visibility = ViewModel.CommentsAllowed ? Visibility.Visible : Visibility.Collapsed;
        RenderComment();
        FixedAction.Visibility = !closed && !report.Receipt ? Visibility.Visible : Visibility.Collapsed;
        FixedButton.IsEnabled = WithdrawButton.IsEnabled = !pending;
        LayoutExits();
    }

    private void RenderComment()
    {
        var text = CommentBox.Text;
        var tooLong = IssueDetailViewModel.CommentTooLong(text);
        CommentTooLongText.Visibility = tooLong ? Visibility.Visible : Visibility.Collapsed;
        CommentTooLongText.Text = AppStrings.Get("web.issues.report.noteTooLong", new Dictionary<string, object?> { ["max"] = IssuesApi.DescriptionMax });
        CommentBox.IsEnabled = !ViewModel.IsActionPending;
        CommentBox.BorderBrush = IssueUi.Resource(tooLong ? "ErrorBrush" : "InputBorderBrush");
        SendCommentButton.IsEnabled = !ViewModel.IsActionPending && IssueDetailViewModel.CanSendComment(text);
    }

    private void RenderFacts(IssueReport report, IssueTarget target)
    {
        var facts = new List<(string Label, string Value)>();
        if (!report.Receipt && target.Kind is "movie" or "episode")
            facts.Add((AppStrings.Get("web.issues.detail.version"), IssueText.VersionLabel(report.Version)));
        if (!report.Receipt && report.PositionMs is { } position)
            facts.Add((AppStrings.Get("web.issues.detail.position"), IssueText.Position(position)));
        facts.Add((AppStrings.Get("web.issues.detail.reported"), DateTimeDisplay.FormatDate(report.CreatedAt, medium: true)));
        facts.Add((AppStrings.Get("web.issues.detail.updated"), DateTimeDisplay.FormatDate(report.UpdatedAt, medium: true)));
        if (report.ResolvedAt is { } resolved)
            facts.Add((AppStrings.Get(report.Status == IssueReport.Dismissed ? "web.issues.detail.dismissedAt" : "web.issues.detail.resolvedAt"),
                DateTimeDisplay.FormatDate(resolved, medium: true)));
        FactsGrid.Children.Clear();
        foreach (var (label, value) in facts)
        {
            // IssueFact: muted text-xs label over a text-sm value (mt-0.5, break-words).
            var labelText = IssueUi.Text(label, 12, muted: true);
            var valueText = IssueUi.Text(value, 14);
            valueText.Margin = new Thickness(0, 2, 0, 0);
            valueText.TextReadingOrder = TextReadingOrder.DetectFromContent;
            var fact = new StackPanel { Children = { labelText, valueText } };
            AutomationProperties.SetName(fact, $"{label}: {value}");
            FactsGrid.Children.Add(fact);
        }
        LayoutFacts();
    }

    private void RenderTimeline(IssueReport report)
    {
        var entries = report.Receipt || report.Activity == null ? new List<IssueActivityEntry>() : report.Activity;
        TimelineSection.Visibility = entries.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        TimelineHost.Children.Clear();
        foreach (var entry in entries)
        {
            var item = new StackPanel { Spacing = 4 };
            // "{author} · {date}": the author in the foreground's medium weight, the rest muted (text-xs).
            var date = $"{DateTimeDisplay.FormatDate(entry.CreatedAt, medium: true)}, {DateTimeDisplay.FormatTime(entry.CreatedAt)}";
            var author = IssueText.AuthorLabel(entry);
            var line = AppStrings.Get("web.issues.activity.byline", new Dictionary<string, object?> { ["author"] = AuthorMark.ToString(), ["date"] = date });
            var byline = IssueUi.Text("", 12, muted: true);
            var at = line.IndexOf(AuthorMark);
            if (at < 0) byline.Text = line;
            else
            {
                byline.Inlines.Add(new Run { Text = line[..at] });
                byline.Inlines.Add(new Run { Text = author, FontWeight = FontWeights.Medium, Foreground = IssueUi.Resource("PrimaryTextBrush") });
                byline.Inlines.Add(new Run { Text = line[(at + 1)..] });
            }
            item.Children.Add(byline);
            if (entry.Kind == "status")
                item.Children.Add(IssueUi.Text(IssueText.StatusChangeText(entry.StatusTo), 14, weight: FontWeights.Medium));
            if (!string.IsNullOrEmpty(entry.Body))
            {
                var body = IssueUi.Text(entry.Body, 14);
                body.TextReadingOrder = TextReadingOrder.DetectFromContent;
                body.IsTextSelectionEnabled = true;
                item.Children.Add(body);
            }
            TimelineHost.Children.Add(item);
        }
    }

    private bool Small => WebUiViewport.Width(this, ActualWidth > 0 ? ActualWidth : 1024) < 640;

    /// <summary>grid-cols-2 sm:grid-cols-3.</summary>
    private void LayoutFacts()
    {
        var columns = Small ? 2 : 3;
        FactsGrid.ColumnDefinitions.Clear(); FactsGrid.RowDefinitions.Clear();
        for (var i = 0; i < columns; i++) FactsGrid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        for (var index = 0; index < FactsGrid.Children.Count; index++)
        {
            if (index % columns == 0) FactsGrid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            Grid.SetRow((FrameworkElement)FactsGrid.Children[index], index / columns);
            Grid.SetColumn((FrameworkElement)FactsGrid.Children[index], index % columns);
        }
    }

    /// <summary>grid gap-4 sm:grid-cols-2; Withdraw takes the first cell when "It's fixed for me" is not offered.</summary>
    private void LayoutExits()
    {
        var two = !Small;
        ExitGrid.ColumnDefinitions[1].Width = two ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        ExitGrid.ColumnSpacing = two ? 16 : 0;
        ExitGrid.RowDefinitions.Clear();
        ExitGrid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        ExitGrid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var fixedShown = FixedAction.Visibility == Visibility.Visible;
        var withdrawCell = fixedShown ? 1 : 0;
        Grid.SetColumn(WithdrawAction, two ? withdrawCell : 0);
        Grid.SetRow(WithdrawAction, two ? 0 : withdrawCell);
        ExitGrid.RowSpacing = !two && fixedShown ? 16 : 0;
    }

    private void Page_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var width = e.NewSize.Width;
        if (width <= 0) return;
        // mx-auto w-full max-w-3xl px-4 py-8 sm:px-6 inside the shell's 16/32px vertical gutter.
        var viewport = WebUiViewport.Width(this, width);
        var gutter = viewport >= 640 ? 24 : 16;
        Column.Width = Math.Max(0, Math.Min(width, 768) - 2 * gutter);
        var vertical = viewport >= 1024 ? 64 : 48;
        Column.Margin = new Thickness(0, vertical, 0, vertical);
        LoadingTitle.Width = Column.Width * 2 / 3;
        // The ghost Back button sits -ms-2 into the gutter; Withdraw -ms-3.
        LayoutFacts();
        LayoutExits();
    }

    /// <summary><c>bg-muted/50</c>.</summary>
    private static Brush MutedHalf()
    {
        var color = (Windows.UI.Color)Application.Current.Resources["MutedColor"];
        return new SolidColorBrush(Windows.UI.Color.FromArgb((byte)(color.A / 2), color.R, color.G, color.B));
    }
}
