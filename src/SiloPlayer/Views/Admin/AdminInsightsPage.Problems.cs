using Microsoft.Extensions.DependencyInjection;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Views.Admin;

/// <summary>
/// The Problems tab's remembered view (official <c>useProblemPreferences</c>, #6431): its filters, grouping and page sizes, kept per server
/// and account. A change made on the tab is remembered; opening the tab with no filters brings them back; a link that names filters is a
/// view of its own and changes nothing. Only for a server with the paged read: without it the tab behaves as it did.
/// </summary>
public sealed partial class AdminInsightsPage
{
    // A host that registers no store (the fixtures) remembers for the visit only; the app registers one with a directory.
    private readonly AdminInsightsProblemsPreferences _problemPreferences =
        App.Services.GetService<AdminInsightsProblemsPreferences>() ?? new AdminInsightsProblemsPreferences();
    private readonly string _serverAddress = App.Services.GetService<SiloApiClient>()?.BaseUrl ?? "";

    private bool RemembersProblems => HasProblemPages && _capabilitiesLease is { IsCurrent: true };

    internal AdminInsightsProblemsSaved ProblemsSaved => RemembersProblems
        ? _problemPreferences.Read(_serverAddress, _capabilitiesLease!.AccountId) : new AdminInsightsProblemsSaved();

    private void SaveProblems(AdminInsightsProblemsSaved saved)
    {
        if (RemembersProblems) _problemPreferences.Write(_serverAddress, _capabilitiesLease!.AccountId, saved);
    }

    internal void SetProblemsPageSize(AdminInsightsProblemsList list, int size)
    {
        if (!_active) return;
        var saved = ProblemsSaved;
        SaveProblems(list switch
        {
            AdminInsightsProblemsList.Groups => saved with { Groups = size },
            AdminInsightsProblemsList.Problems => saved with { Problems = size },
            _ => saved with { Refusals = size },
        });
        RenderLocation();
    }

    private static bool NamesProblems(AdminRouteRequest request) =>
        string.Equals(request.Get("tab"), AdminInsightsTab.Problems.Wire(), StringComparison.Ordinal);

    /// <summary>A change made on the Problems tab: the filters it leaves behind are the ones to come back to.</summary>
    private void RememberProblems(AdminRouteRequest next)
    {
        if (!NamesProblems(Location) || !NamesProblems(next)) return;
        SaveProblems(ProblemsSaved with { Filters = AdminInsightsProblemsPreferences.FiltersOnly(next.Query) });
    }

    /// <summary>The tab opened with nothing but its name takes the remembered filters, before anything is read.</summary>
    private void RestoreProblems()
    {
        if (!RemembersProblems || !NamesProblems(Location) || Location.Query is not { Count: 1 }) return;
        var request = Location;
        foreach (var (name, value) in AdminInsightsProblemsPreferences.Parse(ProblemsSaved.Filters)) request = request.WithQuery(name, value);
        if (!request.Equals(Location) && AdminShellPage.TryReplace(this, request)) Location = request;
    }

    /// <summary>Whether Reset has something of the Problems tab to clear (official <c>hasPreferences</c>).</summary>
    private bool HasProblemsView => RemembersProblems && NamesProblems(Location) &&
        (!ProblemsSaved.IsDefault || AdminInsightsProblemsPreferences.FiltersOnly(Location.Query).Length > 0);

    /// <summary>Reset keeps the location's own tab, shown or not (official <c>handleReset</c>); on Problems it also forgets the saved view.</summary>
    private void ResetFilters()
    {
        if (NamesProblems(Location)) SaveProblems(new AdminInsightsProblemsSaved());
        var next = AdminInsightsFilters.Reset(Location, UrlTab);
        // Only remembered page sizes differed: the location stays, the tab is read again with the defaults.
        if (next.Equals(Location)) RenderLocation();
        else ReplaceLocation(next);
    }
}
