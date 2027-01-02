using SiloPlayer.Core.Models.Collections;

namespace SiloPlayer.Core.Services;

/// <summary>What narrows or orders a search, kept with its history entry as the official page keeps it in the address.</summary>
public sealed record SearchFilterState(
    string MediaScope, string? MediaType, string SortField, string SortOrder, bool RelevanceChosen,
    string? Genre, string? ContentRating, string? Resolution, string? Country, QueryDefinition Query);

/// <summary>
/// One history entry of the search page. The official page replaces its address as the viewer types, filters and
/// switches views, so Back, a reload and "is this search already open" all follow the search on screen, not the one
/// the page was first opened with.
/// </summary>
public sealed class SearchVisit(object? route, string? query, string? mediaScope = null, int? libraryId = null)
{
    /// <summary>The parameter the page was opened with.</summary>
    public object? Route { get; } = route;
    public string? MediaScope { get; } = mediaScope;
    public int? LibraryId { get; } = libraryId;
    /// <summary>The text in the search box now.</summary>
    public string Query { get; set; } = query?.Trim() ?? "";
    public SearchResultsView View { get; set; }
    public int RequestPage { get; set; } = 1;
    public int RequestFirstPageCount { get; set; }
    public int RequestTotalPages { get; set; }
    public bool FromQuickSearch { get; init; }
    /// <summary>Recorded when the page is left; null for a search that has not been left yet.</summary>
    public SearchFilterState? Filters { get; set; }

    /// <summary>Whether a request for this search is already on screen. Opening Search with no query asks for the empty page.</summary>
    public bool Shows(SearchVisit requested) =>
        !requested.FromQuickSearch && string.Equals(Query.Trim(), requested.Query.Trim(), StringComparison.Ordinal)
        && MediaScope == requested.MediaScope && LibraryId == requested.LibraryId;
}
