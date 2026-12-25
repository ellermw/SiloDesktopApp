using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Navigation;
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

    /// <summary>
    /// Where the Problems lists stood when a visit was left: the pages and the scroll position, with the authority that read them.
    /// Held in memory against that history entry only, so Back returns to it and a new navigation starts at the top.
    /// </summary>
    private sealed record ProblemsReturn(string AccountId, long Epoch, AdminInsightsProblemsSaved Saved, AdminInsightsProblemsCursors Cursors, double Offset);
    private static readonly ConditionalWeakTable<AdminRouteRequest, ProblemsReturn> ProblemsReturns = new();
    private ProblemsReturn? _returning;
    private double? _returnOffset;
    private int _scrollGeneration;

    /// <summary>Read before the frame swaps pages: afterwards the departing page is out of the tree and its scroller reads zero.</summary>
    protected override void OnNavigatingFrom(NavigatingCancelEventArgs e)
    {
        base.OnNavigatingFrom(e);
        KeepProblemsReturn();
    }

    private void KeepProblemsReturn()
    {
        if (HasProblemPages && _tab is AdminInsightsProblemsTab tab && _capabilitiesLease is { IsCurrent: true } lease)
            ProblemsReturns.AddOrUpdate(Location, new(lease.AccountId, lease.Epoch, ProblemsSaved, tab.Cursors, _scroll.VerticalOffset));
    }

    private void TakeProblemsEntry(NavigationEventArgs e)
    {
        if (e.NavigationMode == NavigationMode.New || e.Parameter is not AdminRouteRequest entry) return;
        if (!ProblemsReturns.TryGetValue(entry, out _returning)) return;
        ProblemsReturns.Remove(entry);
    }

    /// <summary>Called once when mounting the tab, after RestoreProblems has checked the visit's authority.</summary>
    internal AdminInsightsProblemsCursors? TakeProblemsReturn()
    {
        if (_returning is not { } kept) return null;
        _returnOffset = kept.Offset;
        _scroll.ViewChanged += OnProblemsScroll;
        return kept.Cursors;
    }

    private void OnProblemsScroll(object? sender, ScrollViewerViewChangedEventArgs args)
    {
        if (_scroll.VerticalOffset != 0) CancelProblemsScroll();
    }

    internal void CancelProblemsScroll()
    {
        if (_returning == null) return;
        _returnOffset = null;
        _scrollGeneration++;
        _scroll.ViewChanged -= OnProblemsScroll;
    }

    internal void ClearProblemsReturn()
    {
        CancelProblemsScroll();
        _returning = null;
    }

    /// <summary>Scrolls back once the returned-to lists are drawn; their height settles over a few layout passes.</summary>
    internal async void RestoreProblemsScroll(AdminInsightsProblemsTab tab)
    {
        if (_returnOffset is not { } offset || !ReferenceEquals(_tab, tab)) return;
        _returnOffset = null;
        var generation = _scrollGeneration;
        var location = Location;
        bool Owns() => _active && RemembersProblems && generation == _scrollGeneration && ReferenceEquals(_tab, tab) &&
            ReferenceEquals(Location, location) && _scroll.VerticalOffset == 0;
        const int attempts = 10;
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            await Task.Delay(50);
            if (!Owns()) return;
            _scroll.UpdateLayout();
            if (!Owns()) return;
            if (attempt < attempts && _scroll.ScrollableHeight + 0.5 < offset) continue;
            _scroll.ChangeView(null, Math.Min(offset, _scroll.ScrollableHeight), null, true);
            break;
        }
        CancelProblemsScroll();
    }

    private bool RemembersProblems => HasProblemPages && _capabilitiesLease is { IsCurrent: true };

    internal AdminInsightsProblemsSaved ProblemsSaved => RemembersProblems
        ? _returning?.Saved ?? _problemPreferences.Read(_serverAddress, _capabilitiesLease!.AccountId) : new AdminInsightsProblemsSaved();

    private void SaveProblems(Func<AdminInsightsProblemsSaved, AdminInsightsProblemsSaved> change)
    {
        CancelProblemsScroll();
        if (!RemembersProblems) return;
        // Apply only this choice to each view: Back can show different sizes from the latest defaults.
        var account = _capabilitiesLease!.AccountId;
        var current = _problemPreferences.Read(_serverAddress, account);
        _problemPreferences.Write(_serverAddress, account, change(current));
        if (_returning is { } kept) _returning = kept with { Saved = change(kept.Saved) };
    }

    internal void SetProblemsPageSize(AdminInsightsProblemsList list, int size)
    {
        if (!_active) return;
        SaveProblems(saved => list switch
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
        var filters = AdminInsightsProblemsPreferences.FiltersOnly(next.Query);
        SaveProblems(saved => saved with { Filters = filters });
    }

    /// <summary>The tab opened with nothing but its name takes the remembered filters, before anything is read.</summary>
    private void RestoreProblems()
    {
        if (ChecksProblems) return;
        // A history location is complete, even when it explicitly had no filters. Keep its sizes local to this visit.
        if (_returning is { } kept)
        {
            if (HasProblemPages && NamesProblems(Location) && _capabilitiesLease is { IsCurrent: true } lease &&
                lease.AccountId == kept.AccountId && lease.Epoch == kept.Epoch) return;
            ClearProblemsReturn();
        }
        if (!RemembersProblems || !NamesProblems(Location) || _tab is AdminInsightsProblemsTab || Location.Query is not { Count: 1 }) return;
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
        if (NamesProblems(Location)) SaveProblems(_ => new AdminInsightsProblemsSaved());
        var next = AdminInsightsFilters.Reset(Location, UrlTab);
        // Only remembered page sizes differed: the location stays, the tab is read again with the defaults.
        if (next.Equals(Location)) RenderLocation();
        else ReplaceLocation(next);
    }
}
