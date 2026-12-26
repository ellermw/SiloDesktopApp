using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Services;
using Windows.System;
using H = SiloPlayer.Views.Admin.AdminPlaybackHistoryPage;
using P = SiloPlayer.Core.Services.Admin.AdminPlaybackHistoryPresentation;
using U = SiloPlayer.Views.Admin.AdminPlaybackAuditUi;

namespace SiloPlayer.Views.Admin;

/// <summary>
/// The session a Problems row opens over the tab (official <c>ProblemsTab.tsx</c> with <c>SessionDetailSheet</c>): Playback History's
/// sheet, read by session id, with Previous and Next walking the list as it was when the row was pressed.
/// </summary>
internal sealed class AdminInsightsProblemSessionSheet(AdminInsightsPage page) : IDisposable
{
    private const string DetailKey = "web.admin.history.detail.";
    private readonly AdminPlaybackHistoryApi _api = App.Services.GetService<AdminPlaybackHistoryApi>()
        ?? new(App.Services.GetRequiredService<SiloApiClient>());
    private readonly StackPanel _navigation = LogsNativeUi.Inline(4);
    private LogsDetailSheet? _sheet;
    private Button? _previous, _next;
    private IReadOnlyList<string> _order = [];
    private MonitorAuthorityLease? _lease;
    private CancellationTokenSource? _read;
    private Control? _opener;
    private string? _id;

    internal void Open(MonitorAuthorityLease lease, IEnumerable<string> order, string id, Control opener)
    {
        _lease = lease;
        _order = order.Distinct(StringComparer.Ordinal).ToArray();
        _opener = opener;
        Show(id);
    }

    private void Show(string id)
    {
        _id = id;
        Cancel();
        Render(loading: true, error: null, row: null);
        _ = ReadAsync(id);
    }

    private async Task ReadAsync(string id)
    {
        if (_lease is not { IsCurrent: true } lease) return;
        var read = _read = CancellationTokenSource.CreateLinkedTokenSource(lease.Token);
        AdminPlaybackHistoryRow? row = null;
        string? error = null;
        try { row = await _api.GetEntryAsync(lease, id, read.Token); }
        catch (OperationCanceledException) when (read.IsCancellationRequested) { return; }
        catch (Exception failure)
        {
            var kind = AdminFailures.Classify(failure, lease);
            error = kind == AdminFailureKind.InvalidResponse || failure is ApiException && kind is not AdminFailureKind.Transport and not AdminFailureKind.Unknown
                ? failure.Message : U.T(DetailKey + "loadFailed");
        }
        if (!ReferenceEquals(read, _read) || _id != id || !lease.IsCurrent) return;
        Render(loading: false, error, row);
    }

    private void Render(bool loading, string? error, AdminPlaybackHistoryRow? row)
    {
        if (_id is not { } id) return;
        var sheet = _sheet ??= Create();
        var index = _order.ToList().IndexOf(id);
        var hasPrevious = index > 0;
        var hasNext = index >= 0 && index < _order.Count - 1;
        _previous!.IsEnabled = hasPrevious;
        _next!.IsEnabled = hasNext;
        _navigation.Visibility = hasPrevious || hasNext ? Visibility.Visible : Visibility.Collapsed;
        var (title, description) = row == null ? (U.T(DetailKey + "title"), "") : P.RowTitle(row);
        if (row != null && description.Length == 0) description = row.SessionId;
        var session = row == null ? null : P.AsActivitySession(row);
        var heading = session == null || row == null ? null : H.DetailHeading(row, session, hasPrevious, hasNext);
        var body = H.SessionDetailBody(loading, error, unavailable: false, row, session, () => Show(id));
        var footer = row == null ? null : H.DetailFooter(row);
        if (sheet.Visibility == Visibility.Visible) sheet.Update(title, description, body, footer: footer, headingSupplement: heading);
        else sheet.Show(title, description, body, footer: footer, opener: _opener, headingSupplement: heading);
    }

    private LogsDetailSheet Create()
    {
        var sheet = page.AddTabSheet(576);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(sheet, "AdminInsightsProblemSession");
        _previous = H.DetailStepButton("previousSession", "chevron-up", -1);
        _next = H.DetailStepButton("nextSession", "chevron-down", 1);
        _previous.Click += (_, _) => Step(-1);
        _next.Click += (_, _) => Step(1);
        _navigation.Children.Add(_previous);
        _navigation.Children.Add(_next);
        var host = new Grid();
        host.Children.Add(_navigation);
        sheet.AddHeadingActions(host);
        // This sheet is created after the page's typography walk and moves to the shell overlay on Show.
        App.Services.GetService<AccessibilityService>()?.ApplySavedToNew(sheet);
        sheet.Closed += OnClosed;
        sheet.PreviewKeyDown += OnKeyDown;
        return sheet;
    }

    private bool Step(int offset)
    {
        var index = _id == null ? -1 : _order.ToList().IndexOf(_id);
        var target = index + offset;
        if (index < 0 || target < 0 || target >= _order.Count) return false;
        Show(_order[target]);
        return true;
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key is not (VirtualKey.Up or VirtualKey.Down) || _sheet is not { Visibility: Visibility.Visible } sheet) return;
        var target = args.OriginalSource as DependencyObject;
        if (sheet.ContainsScrollTarget(target)) return;
        for (var element = target; element != null && element != sheet; element = VisualTreeHelper.GetParent(element))
            if (element is TextBox or RichEditBox or PasswordBox or ComboBox) return;
        args.Handled = Step(args.Key == VirtualKey.Up ? -1 : 1);
    }

    /// <summary>The viewer closed it: the row that opened it takes the focus back, found again if the list was redrawn meanwhile.</summary>
    private void OnClosed()
    {
        _id = null;
        Cancel();
        var opener = _opener;
        _opener = null;
        if (opener is null or { IsLoaded: true }) return;
        var id = Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(opener);
        page.DispatcherQueue.TryEnqueue(() => Find(page, id)?.Focus(FocusState.Programmatic));
    }

    private static Control? Find(DependencyObject parent, string automationId)
    {
        if (parent is Control control && Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(control) == automationId) return control;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
            if (Find(VisualTreeHelper.GetChild(parent, index), automationId) is { } match) return match;
        return null;
    }

    private void Cancel()
    {
        _read?.Cancel();
        _read?.Dispose();
        _read = null;
    }

    /// <summary>The tab is going: the sheet closes without moving the focus and leaves the page.</summary>
    public void Dispose()
    {
        _opener = null;
        _id = null;
        Cancel();
        if (_sheet is not { } sheet) return;
        _sheet = null;
        sheet.Closed -= OnClosed;
        sheet.Close(restoreFocus: false);
        page.RemoveTabSheet(sheet);
    }
}
