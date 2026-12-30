using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Views.Admin;

/// <summary>
/// What the server says it serves, read once per page visit. The page asks two things of it: whether to offer Problems
/// (official <c>hasProblems</c>, e0fef3293) and Downloads (<c>hasDownloads</c>, 8007b626d). A server without a flag or the
/// capabilities route keeps the page as it was.
/// </summary>
public sealed partial class AdminInsightsPage
{
    private enum ProblemsSupport { NotRead, Reading, Present, Absent, Failed }
    private ProblemsSupport _problemsSupport;
    private MonitorAuthorityLease? _capabilitiesLease;
    private string? _capabilitiesError;

    internal bool HasProblems => _problemsSupport == ProblemsSupport.Present;

    /// <summary>The server pages the Problems lists (official <c>problems_page</c>, #6431); without it the tab reads and draws as before.</summary>
    internal bool HasProblemPages => HasProblems && _problemPages;
    private bool _problemPages;

    internal bool HasDownloads { get; private set; }

    /// <summary>The tab the location names, whether or not the server offers it.</summary>
    private AdminInsightsTab UrlTab => AdminInsightsFilterState.Parse(Location, LocalTimezone, Today).Tab;

    private bool ChecksProblems => AwaitsCapabilities(AdminInsightsTab.Problems);
    // A failed probe cannot decide whether a detail link needs Downloads or Activity filters.
    private bool ChecksDownloads => AwaitsCapabilities(AdminInsightsTab.Downloads) ||
        _problemsSupport == ProblemsSupport.Failed && UrlTab == AdminInsightsTab.Downloads;

    /// <summary>The location names a tab only the capabilities can offer, and they have not answered yet.</summary>
    private bool AwaitsCapabilities(AdminInsightsTab tab) => _insights != null && _authority != null && UrlTab == tab &&
        _problemsSupport is ProblemsSupport.NotRead or ProblemsSupport.Reading;

    private async Task ReadCapabilitiesAsync(bool retryFailed = false)
    {
        if (!_active || _insights == null || _authority?.IsAvailable != true) return;
        if (_problemsSupport != ProblemsSupport.NotRead && !(retryFailed && _problemsSupport == ProblemsSupport.Failed)) return;
        if (CaptureLease() is not { } lease) return;
        _capabilitiesLease?.Dispose();
        _capabilitiesLease = lease;
        _problemsSupport = ProblemsSupport.Reading;
        _capabilitiesError = null;
        bool Owns() => _active && lease.IsCurrent && ReferenceEquals(_capabilitiesLease, lease);
        ProblemsSupport answer;
        string? error = null;
        var pages = false;
        var downloads = false;
        AdminInsightsCapabilities? wrapped = null;
        try
        {
            var capabilities = wrapped = await _insights.GetCapabilitiesAsync(lease, lease.Token);
            pages = capabilities?.ProblemsPage == true;
            downloads = capabilities?.Downloads == true;
            answer = capabilities?.Problems == true ? ProblemsSupport.Present : ProblemsSupport.Absent;
        }
        catch (Exception e) when (e is ApiException or InvalidDataException or IOException or OperationCanceledException or
            HttpRequestException or System.Text.Json.JsonException)
        {
            // Not an answer: Refresh asks again.
            error = e.Message;
            answer = ProblemsSupport.Failed;
        }
        if (!Owns()) return;
        _capabilitiesError = error;
        _problemsSupport = answer;
        _problemPages = pages;
        HasDownloads = downloads;
        OfferWrapped(wrapped);
        // A location waiting on the answer is drawn now; on any other tab only the strip can change.
        if (UrlTab is AdminInsightsTab.Problems or AdminInsightsTab.Downloads) RenderLocation();
        else RenderTabStrip(Filters.Tab);
    }

    // Live: whether the server has TV administration. The admin shell and the Live pages ask the same question and share the answer,
    // which is read once per account and server, so a visit usually has it already.
    private readonly AdminTvAvailability? _tvAvailability = App.Services.GetService<AdminTvAvailability>();

    internal bool HasLiveTv => _tvAvailability?.Current == true;

    /// <summary>The location names Live and the server has not yet said whether it has it.</summary>
    private bool ChecksLiveTv => _tvAvailability is { Current: null } && _insights != null && _authority != null && UrlTab == AdminInsightsTab.LiveTv;

    private async Task ProbeLiveTvAsync()
    {
        if (!_active || _tvAvailability is not { Current: null } availability || CaptureLease() is not { } lease) return;
        using (lease) await availability.ProbeAsync(lease);
    }

    private void OnLiveTvAnswered() => DispatcherQueue.TryEnqueue(() =>
    {
        if (!_active) return;
        // A location waiting on the answer is drawn now; on any other tab only the strip can change.
        if (UrlTab == AdminInsightsTab.LiveTv) RenderLocation();
        else RenderTabStrip(Filters.Tab);
    });

    private void ClearCapabilities()
    {
        _capabilitiesLease?.Dispose();
        _capabilitiesLease = null;
        _capabilitiesError = null;
        _problemsSupport = ProblemsSupport.NotRead;
        _problemPages = false;
        HasDownloads = false;
        OfferWrapped(null);
    }
}
