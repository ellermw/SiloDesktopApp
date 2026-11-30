using Microsoft.Extensions.DependencyInjection;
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

    /// <summary>Whether the More menu offers "Report an issue" for <paramref name="item"/> now.</summary>
    private bool ReportIssueOffered(MediaItemDetail item)
    {
        if (item.Type is not ("movie" or "series" or "season" or "episode") || string.IsNullOrEmpty(item.ContentId)) return false;
        var status = HookReportIssueStatus();
        if (status == null) return false;
        // As the WebUI's useIssueStatus: a stale answer is read again; a changed answer rebuilds the menu.
        _ = status.GetAsync().ContinueWith(_ => { }, TaskScheduler.Default);
        return status.CanReport;
    }

    private IssueStatusStore? HookReportIssueStatus()
    {
        if (_reportIssueHooked) return _reportIssueStatus;
        _reportIssueHooked = true;
        _reportIssueStatus = App.Services.GetService<IssueStatusStore>();
        if (_reportIssueStatus is { } status)
        {
            status.Changed += ReportIssueStatusChanged;
            Loaded += (_, _) => { status.Changed -= ReportIssueStatusChanged; status.Changed += ReportIssueStatusChanged; };
            Unloaded += (_, _) => status.Changed -= ReportIssueStatusChanged;
        }
        return _reportIssueStatus;
    }

    private void ReportIssueStatusChanged() => DispatcherQueue.TryEnqueue(() =>
    {
        if (IsLoaded && ViewModel.Item != null) BuildMoreFlyout();
    });

    /// <summary>Opens the report dialog for <paramref name="item"/>; "View issue" opens the report once it has closed.</summary>
    private async Task ShowReportIssueAsync(MediaItemDetail item)
    {
        if (XamlRoot == null || !IsCurrentDetail(item.ContentId) || HookReportIssueStatus() is not { } status) return;
        var kind = item.Type;
        var versions = kind is "movie" or "episode"
            ? item.Versions.Select(version => new ReportIssueVersion(version.FileId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                IssueText.VersionChoiceLabel(version.EditionRaw, BuildQualitySummary(version), version.FileId, version.PresentationPartIndex, version.PresentationPartTotal))).ToList()
            : [];
        // The picker starts on the version the page has explicitly picked, else All versions.
        var defaultFileId = _selectedVersionWasExplicit && _selectedVersion is { } picked
            ? picked.FileId.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
        var model = new ReportIssueViewModel(App.Services.GetRequiredService<IssuesApi>(), status, kind, item.ContentId,
            IssueText.TargetOfItem(item, kind), versions, defaultFileId);
        var dialog = new ReportIssueDialog(model, App.Services.GetService<AccessibilityService>()) { XamlRoot = XamlRoot };
        await dialog.ShowAsync();
        if (dialog.ViewReportId is { } reportId && IsCurrentDetail(item.ContentId))
            App.Services.GetRequiredService<NavigationService>().Navigate<IssueDetailPage>(reportId);
    }
}
