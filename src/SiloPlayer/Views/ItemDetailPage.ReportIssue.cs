using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Automation;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views.Dialogs;

namespace SiloPlayer.Views;

/// <summary>
/// "Report an issue" in a title's More menu (WebUI ActionBar.tsx at bc17dc056, official #5579): a movie, series, season or
/// episode in the library, offered only while the reporting status says this viewer can report. The menu is rebuilt
/// when that status changes, so the entry appears or goes without leaving the page.
/// </summary>
public sealed partial class ItemDetailPage
{
    private IssueStatusStore? _reportIssueStatus;
    private bool _reportIssueHooked;

    private static bool CanOfferReportIssue(MediaItemDetail item) =>
        (item.Type is "movie" or "series" or "season" or "episode") && !string.IsNullOrEmpty(item.ContentId);

    /// <summary>Whether the More menu offers "Report an issue" for <paramref name="item"/> now.</summary>
    private bool ReportIssueOffered(MediaItemDetail item)
    {
        if (!CanOfferReportIssue(item)) return false;
        var status = HookReportIssueStatus();
        if (status == null) return false;
        // As the WebUI's useIssueStatus: a stale answer is read again; a changed answer rebuilds the menu.
        _ = ProbeReportIssueStatusAsync(status);
        return status.CanReport;
    }

    private static async Task ProbeReportIssueStatusAsync(IssueStatusStore status, CancellationToken ct = default)
    {
        try { await status.GetAsync(ct).ConfigureAwait(false); }
        catch { /* Optional menu action: retain the last known answer and retry on the next opening. */ }
    }

    private IssueStatusStore? HookReportIssueStatus()
    {
        if (_reportIssueHooked) return _reportIssueStatus;
        _reportIssueHooked = true;
        _reportIssueStatus = App.Services.GetService<IssueStatusStore>();
        if (_reportIssueStatus is { } status)
        {
            MoreFlyout.Opening += async (_, _) =>
            {
                if (ViewModel.Item is not { } item || !CanOfferReportIssue(item) || !IsCurrentDetail(item.ContentId) ||
                    _navigationCts is not { } visit) return;
                await ProbeReportIssueStatusAsync(status, visit.Token);
                if (ReferenceEquals(_navigationCts, visit) && IsCurrentDetail(item.ContentId)) ReconcileReportIssueEntry();
            };
            status.Changed += ReportIssueStatusChanged;
            Loaded += (_, _) => { status.Changed -= ReportIssueStatusChanged; status.Changed += ReportIssueStatusChanged; };
            Unloaded += (_, _) => status.Changed -= ReportIssueStatusChanged;
        }
        return _reportIssueStatus;
    }

    private void ReportIssueStatusChanged() => DispatcherQueue.TryEnqueue(ReconcileReportIssueEntry);

    private void ReconcileReportIssueEntry()
    {
        if (!IsLoaded || ViewModel.Item is not { } item || !IsCurrentDetail(item.ContentId) || !CanOfferReportIssue(item)) return;
        var hasEntry = MoreFlyout.Items.Any(entry => AutomationProperties.GetAutomationId(entry) == "report-problem");
        if (hasEntry != (_reportIssueStatus?.CanReport == true)) BuildMoreFlyout();
    }

    /// <summary>Opens the report dialog for <paramref name="item"/>; "View issue" opens the report once it has closed.</summary>
    private async Task ShowReportIssueAsync(MediaItemDetail item)
    {
        if (XamlRoot is not { } root || !IsCurrentDetail(item.ContentId) || _navigationCts is not { } visit ||
            HookReportIssueStatus() is not { } status) return;
        var client = App.Services.GetRequiredService<SiloApiClient>();
        var auth = App.Services.GetRequiredService<AuthService>();
        var owner = client.CaptureIdentityContext();
        var library = ViewModel.LibraryId;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(visit.Token);
        bool Current() => !lifetime.IsCancellationRequested && ReferenceEquals(_navigationCts, visit) && IsCurrentDetail(item.ContentId)
            && ViewModel.LibraryId == library && client.IsCurrentIdentityContext(owner);

        var kind = item.Type;
        var currentWatch = _watchDetail is { Versions.Count: > 0 } watch && watch.ContentId == item.ContentId && _watchDetailOwner == owner
            ? watch : null;
        var versions = kind is "movie" or "episode"
            ? (currentWatch?.Versions ?? item.Versions ?? []).DistinctBy(file => file.FileId).ToArray()
            : [];
        // The picker starts on the version the page has explicitly picked, else All versions.
        var defaultFileId = IsSelectedVersionPinned && _selectedVersion is { } picked ? ReportIssueViewModel.VersionId(picked) : null;
        var model = new ReportIssueViewModel(App.Services.GetRequiredService<IssuesApi>(), status, kind, item.ContentId,
            IssueText.TargetOfItem(item, kind), versions, defaultFileId);
        var dialog = new ReportIssueDialog(model, App.Services.GetService<AccessibilityService>(), lifetime.Token) { XamlRoot = root };
        var finished = false;
        void IdentityChanged()
        {
            if (client.IsCurrentIdentityContext(owner)) return;
            DispatcherQueue.TryEnqueue(() => { if (!finished) lifetime.Cancel(); });
        }
        client.ContextInvalidated += IdentityChanged;
        auth.ProfileChanged += IdentityChanged;
        auth.UserChanged += IdentityChanged;
        auth.LoggedOut += IdentityChanged;
        try { if (Current()) await dialog.ShowAsync(); }
        finally
        {
            finished = true;
            client.ContextInvalidated -= IdentityChanged;
            auth.ProfileChanged -= IdentityChanged;
            auth.UserChanged -= IdentityChanged;
            auth.LoggedOut -= IdentityChanged;
        }
        if (dialog.ViewReportId is { } reportId && Current())
            App.Services.GetRequiredService<NavigationService>().Navigate<IssueDetailPage>(reportId);
    }
}
