using SiloPlayer.Core.Services;

namespace SiloPlayer.Core.Api;

/// <summary>
/// What the rule lines of a channel pick their values from (WebUI <c>facetValues.ts</c>, <c>personSearch.ts</c>): the values the titles in the rule's own
/// libraries and of its kind have. A server that cannot look in several libraries is asked for the whole kind.
/// </summary>
public sealed partial class AdminTvScheduleApi
{
    private static readonly TimeSpan CapabilitiesFresh = TimeSpan.FromMinutes(5);

    /// <summary>Which rule fields and conditions the server takes. One that does not say so is offered none of the newer ones.</summary>
    public async Task<QueryEditorCapabilities> RuleCapabilitiesAsync(MonitorAuthorityLease lease, CancellationToken ct = default)
    {
        var (rules, ratings) = (SearchAsync(lease, ct), RatingsAsync(lease, ct));
        var (search, shown) = (await rules.ConfigureAwait(false), await ratings.ConfigureAwait(false));
        return new(search.ExtendedQueryRules, shown, search.ShowTitleRules, search.KeywordRules);
    }

    /// <summary>The values of a field that match what is typed. Without words, the most common ones, where the server knows them.</summary>
    public async Task<IReadOnlyList<string>> FacetValuesAsync(MonitorAuthorityLease lease, string facet, string typed, IReadOnlyCollection<int> libraries, string scope, CancellationToken ct = default)
    {
        var words = typed.Trim();
        var ranked = (await SearchAsync(lease, ct).ConfigureAwait(false)).FacetValueSearch;
        if (!ranked && words.Length == 0) return [];
        var path = $"/api/v2/catalog/filters/search?source=query&facet={Uri.EscapeDataString(facet)}&q={Uri.EscapeDataString(words)}&limit=50&type={Uri.EscapeDataString(scope)}{(ranked ? Within(libraries) : "")}";
        return await KeptAsync<IReadOnlyList<string>>(lease, "facet:" + path, SearchFresh, false, async () =>
        {
            var answer = await client.AdminTvChannelsSendAsync<FacetAnswer>(lease, HttpMethod.Get, path, ct: ct).ConfigureAwait(false);
            // An older server answers names alone.
            return ranked ? [.. (answer.Values ?? []).Select(row => row.Value).OfType<string>()] : answer.Matches ?? [];
        }).ConfigureAwait(false);
    }

    /// <summary>People by name. The rule stores the name.</summary>
    public async Task<IReadOnlyList<(string Id, string Name)>> PeopleAsync(MonitorAuthorityLease lease, string typed, CancellationToken ct = default)
    {
        var words = typed.Trim();
        // This capability also says that only people the viewer may see are listed.
        if (words.Length == 0 || !(await SearchAsync(lease, ct).ConfigureAwait(false)).PeopleMediaScope) return [];
        return await KeptAsync<IReadOnlyList<(string, string)>>(lease, "people:" + words, CapabilitiesFresh, false, async () =>
            [.. (await client.AdminTvChannelsSendAsync<ApiCollectionPage<PersonRow>>(lease, HttpMethod.Get, "/api/v2/catalog/people?limit=20&q=" + Uri.EscapeDataString(words), ct: ct).ConfigureAwait(false))
                .Items.Where(row => !string.IsNullOrEmpty(row.Name)).Select(row => (row.Id ?? "", row.Name!))]).ConfigureAwait(false);
    }

    /// <summary>The languages the titles have. Those of sound and subtitles are read from the files, so they are asked for only where they are shown.</summary>
    /// <param name="field"><c>original_language</c>, <c>audio_language</c> or <c>subtitle_language</c>.</param>
    public async Task<IReadOnlyList<string>> LanguagesAsync(MonitorAuthorityLease lease, string field, IReadOnlyCollection<int> libraries, string scope, CancellationToken ct = default)
    {
        // A server that does not say how it searches is not guessed about: the list is asked for again when the picker opens.
        var ranked = (await SearchAsync(lease, ct, mayFail: true).ConfigureAwait(false)).FacetValueSearch;
        var path = $"/api/v2/catalog/filters?source=query&type={Uri.EscapeDataString(scope)}{(ranked ? Within(libraries) : "")}{(field == "original_language" ? "&skip_technical=true" : "")}";
        var answer = await KeptAsync(lease, "languages:" + path, CapabilitiesFresh, false, () => client.AdminTvChannelsSendAsync<FilterLists>(lease, HttpMethod.Get, path, ct: ct)).ConfigureAwait(false);
        return field switch
        {
            "original_language" => answer.OriginalLanguages,
            "audio_language" => answer.Technical?.AudioLanguages ?? answer.AudioLanguages,
            _ => answer.Technical?.SubtitleLanguages ?? answer.SubtitleLanguages,
        } ?? [];
    }

    // The order the libraries were picked in is no other question.
    private static string Within(IEnumerable<int> libraries) =>
        string.Concat(libraries.Order().Select(id => "&library_ids=" + id.ToString(System.Globalization.CultureInfo.InvariantCulture)));

    private async Task<SearchCapabilities> SearchAsync(MonitorAuthorityLease lease, CancellationToken ct, bool mayFail = false)
    {
        try
        {
            return await KeptAsync(lease, "search", CapabilitiesFresh, false,
                () => client.AdminTvChannelsSendAsync<SearchCapabilities>(lease, HttpMethod.Get, "/api/v2/catalog/search/capabilities", ct: ct)).ConfigureAwait(false);
        }
        catch (Exception) when (!mayFail && lease.IsCurrent && !ct.IsCancellationRequested) { return new(); }
    }

    private async Task<IReadOnlySet<string>> RatingsAsync(MonitorAuthorityLease lease, CancellationToken ct)
    {
        try
        {
            var ratings = await KeptAsync(lease, "ratings", CapabilitiesFresh, false,
                () => client.AdminTvChannelsSendAsync<RatingsAnswer>(lease, HttpMethod.Get, "/api/v2/capabilities/ratings", ct: ct)).ConfigureAwait(false);
            return ratings.State != "available" ? new HashSet<string>() : (ratings.Sources ?? []).Select(row => row.Source).OfType<string>().ToHashSet(StringComparer.Ordinal);
        }
        catch (Exception) when (lease.IsCurrent && !ct.IsCancellationRequested) { return new HashSet<string>(); }
    }

    private sealed record SearchCapabilities
    {
        public bool ExtendedQueryRules { get; init; }
        public bool ShowTitleRules { get; init; }
        public bool KeywordRules { get; init; }
        public bool FacetValueSearch { get; init; }
        public bool PeopleMediaScope { get; init; }
    }

    private sealed record RatingsAnswer { public string? State { get; init; } public List<RatingRow>? Sources { get; init; } }
    private sealed record RatingRow { public string? Source { get; init; } }
    private sealed record FacetAnswer { public List<string>? Matches { get; init; } public List<FacetRow>? Values { get; init; } }
    private sealed record FacetRow { public string? Value { get; init; } }
    private sealed record PersonRow { public string? Id { get; init; } public string? Name { get; init; } }

    private sealed record FilterLists
    {
        public LanguageLists? Technical { get; init; }
        public List<string>? OriginalLanguages { get; init; }
        public List<string>? AudioLanguages { get; init; }
        public List<string>? SubtitleLanguages { get; init; }
    }

    private sealed record LanguageLists { public List<string>? AudioLanguages { get; init; } public List<string>? SubtitleLanguages { get; init; } }
}
