using Microsoft.UI.Xaml;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Views.Admin;

/// <summary>
/// What the server says it serves, read once per page visit. The page asks only one thing of it: whether to offer Problems
/// (official <c>hasProblems</c>, e0fef3293). A server without the flag or the capabilities route keeps the page as it was.
/// </summary>
public sealed partial class AdminInsightsPage
{
    private enum ProblemsSupport { NotRead, Reading, Present, Absent, Failed }
    private ProblemsSupport _problemsSupport;
    private MonitorAuthorityLease? _capabilitiesLease;

    internal bool HasProblems => _problemsSupport == ProblemsSupport.Present;

    /// <summary>The server pages the Problems lists (official <c>problems_page</c>, #6431); without it the tab reads and draws as before.</summary>
    internal bool HasProblemPages => HasProblems && _problemPages;
    private bool _problemPages;

    /// <summary>The tab the location names, whether or not the server offers it.</summary>
    private AdminInsightsTab UrlTab => AdminInsightsFilterState.Parse(Location, LocalTimezone, Today).Tab;

    private bool ChecksProblems => _insights != null && _authority != null && UrlTab == AdminInsightsTab.Problems &&
        _problemsSupport is ProblemsSupport.NotRead or ProblemsSupport.Reading;

    private async Task ReadCapabilitiesAsync(bool retryFailed = false)
    {
        if (!_active || _insights == null || _authority?.IsAvailable != true) return;
        if (_problemsSupport != ProblemsSupport.NotRead && !(retryFailed && _problemsSupport == ProblemsSupport.Failed)) return;
        if (CaptureLease() is not { } lease) return;
        _capabilitiesLease?.Dispose();
        _capabilitiesLease = lease;
        _problemsSupport = ProblemsSupport.Reading;
        bool Owns() => _active && lease.IsCurrent && ReferenceEquals(_capabilitiesLease, lease);
        ProblemsSupport answer;
        var pages = false;
        try
        {
            var capabilities = await _insights.GetCapabilitiesAsync(lease, lease.Token);
            pages = capabilities?.ProblemsPage == true;
            answer = capabilities?.Problems == true ? ProblemsSupport.Present : ProblemsSupport.Absent;
        }
        catch (Exception e) when (e is ApiException or InvalidDataException or IOException or OperationCanceledException or
            HttpRequestException or System.Text.Json.JsonException)
        {
            // Not an answer: Refresh asks again.
            answer = ProblemsSupport.Failed;
        }
        if (!Owns()) return;
        _problemsSupport = answer;
        _problemPages = pages;
        // A location waiting on the answer is drawn now; on any other tab only the strip can change.
        if (UrlTab == AdminInsightsTab.Problems) RenderLocation();
        else RenderTabStrip(Filters.Tab);
    }

    private void ClearCapabilities()
    {
        _capabilitiesLease?.Dispose();
        _capabilitiesLease = null;
        _problemsSupport = ProblemsSupport.NotRead;
        _problemPages = false;
    }
}
