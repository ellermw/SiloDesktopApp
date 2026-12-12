namespace SiloPlayer.Core.Api;

public sealed record QueryEditorCapabilities(bool ExtendedRules, IReadOnlySet<string> ShownRatingSources, bool ShowTitleRules = false, bool KeywordRules = false);

public partial class CatalogApi
{
    private sealed class SearchRuleCapabilities { public bool ExtendedQueryRules { get; set; } public bool FacetValueSearch { get; set; } public bool ShowTitleRules { get; set; } public bool KeywordRules { get; set; } public bool LetterIndex { get; set; } }
    private sealed record SearchRuleCache(ApiRequestContext Context, DateTime LoadedAt, SearchRuleCapabilities Value);
    private SearchRuleCache? _searchRuleCache;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ApiRequestContext, SemaphoreSlim> _searchRuleGates = new();

    private async Task<SearchRuleCapabilities> GetSearchRuleCapabilitiesAsync(ApiRequestContext context, CancellationToken ct)
    {
        var gate = _searchRuleGates.GetOrAdd(context, _ => new(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (!client.IsCurrentContext(context)) throw new OperationCanceledException("Query capability context changed.", ct);
            if (_searchRuleCache is {} cached && cached.Context == context && DateTime.UtcNow - cached.LoadedAt < TimeSpan.FromMinutes(5)) return cached.Value;
            var response = await client.SendRequestAsync<SearchRuleCapabilities>(context, HttpMethod.Get, "/api/v2/catalog/search/capabilities", null, ct);
            ct.ThrowIfCancellationRequested();
            if (!client.IsCurrentContext(context)) throw new OperationCanceledException("Query capability context changed.", ct);
            _searchRuleCache = new(context, DateTime.UtcNow, response);
            return response;
        }
        finally
        {
            gate.Release();
            foreach (var entry in _searchRuleGates)
                if (entry.Key != client.CaptureContext()) _searchRuleGates.TryRemove(entry.Key, out _);
        }
    }

    public async Task<QueryEditorCapabilities> GetQueryEditorCapabilitiesAsync(CancellationToken ct = default)
    {
        var context = client.CaptureContext();
        async Task<SearchRuleCapabilities> RulesAsync()
        {
            try
            {
                return await GetSearchRuleCapabilitiesAsync(context, ct);
            }
            catch (OperationCanceledException) { throw; }
            catch { return new(); }
        }
        async Task<IReadOnlySet<string>> RatingsAsync()
        {
            var generation = Volatile.Read(ref _ratingCapabilityGeneration);
            try { return await GetShownRatingSourcesAsync(ct); }
            catch (Exception) when (!ct.IsCancellationRequested && client.IsCurrentContext(context) && generation == Volatile.Read(ref _ratingCapabilityGeneration))
            { return NoRatingSources; }
        }
        var rules = RulesAsync(); var ratings = RatingsAsync();
        await Task.WhenAll(rules, ratings);
        ct.ThrowIfCancellationRequested();
        if (!client.IsCurrentContext(context)) throw new OperationCanceledException("Query capability context changed.", ct);
        return new((await rules).ExtendedQueryRules, await ratings, (await rules).ShowTitleRules, (await rules).KeywordRules);
    }
}
