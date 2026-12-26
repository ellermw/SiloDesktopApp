using SiloPlayer.Core.Models.Catalog;

namespace SiloPlayer.Core.Api;

/// <summary>
/// <c>GET /api/v2/catalog/custom-tags</c> (official #5820): the tags on the titles the acting profile can see, most used
/// first. They feed the suggestions of the tag fields and are kept for the WebUI's minute per request context; callers that
/// ask at once share one read. A server without the route suggests nothing.
/// </summary>
public partial class CatalogApi
{
    private static readonly TimeSpan CustomTagLifetime = TimeSpan.FromSeconds(60);
    private readonly object _customTagsGate = new();
    private (ApiRequestContext Context, DateTime StartedAt, Task<IReadOnlyList<string>> Read)? _customTags;

    public Task<IReadOnlyList<string>> GetCustomTagsAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var context = client.CaptureContext();
        Task<IReadOnlyList<string>> read;
        lock (_customTagsGate)
        {
            if (_customTags is { } cached && cached.Context == context && !cached.Read.IsFaulted && !cached.Read.IsCanceled
                && DateTime.UtcNow - cached.StartedAt < CustomTagLifetime)
                read = cached.Read;
            else
            {
                // The shared read outlives the dialog that started it; each caller cancels only its own wait.
                read = ReadCustomTagsAsync(() => client.GetAsync<CatalogCustomTags>("/api/v2/catalog/custom-tags", CancellationToken.None));
                _customTags = (context, DateTime.UtcNow, read);
            }
        }
        return read.WaitAsync(ct);
    }

    /// <summary>The list as a profile that is not acting yet (the profile picker saves as the primary). Read once, not kept.</summary>
    public Task<IReadOnlyList<string>> GetCustomTagsAsync(CapturedProfileAuthority authority, CancellationToken ct = default)
        => ReadCustomTagsAsync(() => client.SendCapturedProfileAsync<CatalogCustomTags>(authority, HttpMethod.Get, "/api/v2/catalog/custom-tags", null, ct));

    /// <summary>A save that wrote a title's tags changes what the list holds.</summary>
    public void InvalidateCustomTags()
    {
        lock (_customTagsGate) _customTags = null;
    }

    private static async Task<IReadOnlyList<string>> ReadCustomTagsAsync(Func<Task<CatalogCustomTags>> send)
    {
        try
        {
            var list = await send().ConfigureAwait(false);
            return (list.Items ?? []).Select(item => item?.Tag ?? "").Where(tag => tag.Length > 0).ToArray();
        }
        catch (ApiException ex) when (ex.StatusCode is 404 or 405 or 501) { return []; }
    }
}
