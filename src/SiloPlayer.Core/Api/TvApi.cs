using System.Globalization;
using SiloPlayer.Core.Models.Tv;
using SiloPlayer.Core.Services.Tv;

namespace SiloPlayer.Core.Api;

/// <summary>
/// What a viewer reads and writes of live TV (official #7062; WebUI <c>web/src/api/v2/tv.ts</c>): the capability,
/// the profile's own lineup in lists, On Now and the guide, and its favorites and hidden collections. Playing a
/// channel is not here. Every answer is one profile's: a read fails with <see cref="OperationCanceledException"/>
/// when the account or profile changed while it was out, and a write is bound to the profile that started it.
/// </summary>
public class TvApi(SiloApiClient client)
{
    public ApiIdentityContext CaptureIdentityContext() => client.CaptureIdentityContext();

    /// <summary>
    /// Whether live TV is on and the profile may use it, conditional on <paramref name="ifNoneMatch"/>. A server
    /// without the route (404, 405 or 501) answers as unsupported, not as an error.
    /// </summary>
    public async Task<ConditionalRead<TvCapabilities>> GetCapabilitiesAsync(ApiRequestContext context, string? ifNoneMatch = null,
        CancellationToken ct = default)
    {
        try
        {
            return await client.GetConditionalAsync<TvCapabilities>(context, "/api/v2/tv/capabilities", ifNoneMatch, ct).ConfigureAwait(false);
        }
        catch (ApiException error) when (error.StatusCode is 404 or 405 or 501)
        {
            if (!client.IsCurrentContext(context)) throw new OperationCanceledException("API context changed.", ct);
            return new(false, new TvCapabilities(), null);
        }
    }

    public Task<TvCollectionList> GetCollectionsAsync(bool includeHidden = false, CancellationToken ct = default)
        => ReadAsync<TvCollectionList>("/api/v2/tv/collections" + (includeHidden ? "?include_hidden=true" : ""), ct);

    /// <summary>One page of the groups of the profile's live channels, by name.</summary>
    public Task<TvGroupList> GetGroupsAsync(string? cursor = null, int limit = TvGroups.PageLimit, CancellationToken ct = default)
    {
        var query = new List<string> { $"limit={limit}" };
        if (!string.IsNullOrEmpty(cursor)) TvPageAt.Cursor(cursor).AddTo(query);
        return ReadAsync<TvGroupList>("/api/v2/tv/groups?" + string.Join('&', query), ct);
    }

    /// <summary>One page of the profile's channels. Its <c>position.total</c> is the list's length.</summary>
    public Task<TvChannelPage> GetChannelsAsync(TvListFilter filter, int limit, TvPageAt at = default, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        if (filter.Uncollected) throw new ArgumentException("Only On Now lists the channels in no collection.", nameof(filter));
        return ReadAsync<TvChannelPage>("/api/v2/tv/channels?" + ListQuery(filter, limit, at), ct);
    }

    /// <summary>One channel by id, also one the profile hid from its lists.</summary>
    public Task<TvChannel> GetChannelAsync(string channelId, CancellationToken ct = default)
        => ReadAsync<TvChannel>("/api/v2/tv/channels/" + Uri.EscapeDataString(channelId), ct);

    /// <summary>What is on air and what follows, a page of the profile's listed channels at a time.</summary>
    public Task<TvOnNowPage> GetOnNowAsync(TvListFilter filter, int limit, TvPageAt at = default, TvArtworkWidths artwork = default,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        return ReadAsync<TvOnNowPage>("/api/v2/tv/on-now?" + ListQuery(filter, limit, at, artwork), ct);
    }

    /// <summary>One channel's item with the programs after the one on air (at most five), also for a channel the profile unlisted.</summary>
    public Task<TvOnNowPage> GetChannelOnNowAsync(string channelId, int upcoming = 5, TvArtworkWidths artwork = default, CancellationToken ct = default)
    {
        var query = new List<string> { "limit=1", "channel_id=" + Uri.EscapeDataString(channelId), $"upcoming={upcoming}" };
        artwork.AddTo(query);
        return ReadAsync<TvOnNowPage>("/api/v2/tv/on-now?" + string.Join('&', query), ct);
    }

    /// <summary>One page of the guide over a window of at most six hours, with the summaries of what its programs play.</summary>
    public Task<TvGuidePage> GetGuideAsync(DateTimeOffset start, DateTimeOffset end, TvListFilter filter, int limit, TvPageAt at = default,
        TvArtworkWidths artwork = default, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        if (filter.Uncollected) throw new ArgumentException("Only On Now lists the channels in no collection.", nameof(filter));
        return ReadAsync<TvGuidePage>($"/api/v2/tv/guide?start={Instant(start)}&end={Instant(end)}&include=summary&{ListQuery(filter, limit, at, artwork)}", ct);
    }

    /// <summary>A program whole: its description and credits, which the lists leave out.</summary>
    public Task<TvProgram> GetProgramAsync(string programId, CancellationToken ct = default)
        => ReadAsync<TvProgram>("/api/v2/tv/programs/" + Uri.EscapeDataString(programId), ct);

    public Task SetFavoriteAsync(ApiIdentityContext owner, string channelId, bool favorite, CancellationToken ct = default)
        => client.SendIdentityBoundNoContentAsync(owner, favorite ? HttpMethod.Put : HttpMethod.Delete,
            "/api/v2/tv/favorites/" + Uri.EscapeDataString(channelId), null, ct);

    public Task SetCollectionHiddenAsync(ApiIdentityContext owner, string collectionId, bool hidden, CancellationToken ct = default)
        => client.SendIdentityBoundNoContentAsync(owner, hidden ? HttpMethod.Put : HttpMethod.Delete,
            "/api/v2/tv/hidden-collections/" + Uri.EscapeDataString(collectionId), null, ct);

    private static string ListQuery(TvListFilter filter, int limit, TvPageAt at, TvArtworkWidths artwork = default)
    {
        var query = new List<string> { $"limit={limit}" };
        at.AddTo(query);
        filter.AddTo(query);
        artwork.AddTo(query);
        return string.Join('&', query);
    }

    private static string Instant(DateTimeOffset at)
        => Uri.EscapeDataString(at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));

    private async Task<T> ReadAsync<T>(string path, CancellationToken ct)
    {
        var owner = CaptureIdentityContext();
        var value = await client.GetAsync<T>(path, ct).ConfigureAwait(false);
        if (!client.IsCurrentIdentityContext(owner)) throw new OperationCanceledException("Live viewer changed.", ct);
        return value;
    }
}

/// <summary>What a TV read's failure means (docs/tv-api.md; WebUI <c>api/v2/tv.ts</c>, <c>lib/tv/search.ts</c>).</summary>
public static class TvProblems
{
    /// <summary>Every viewer route but the capability answers this while TV channels are off.</summary>
    public static bool IsDisabled(Exception? error) => error is ApiException { ProblemType: "capability_disabled" };

    /// <summary>A cursor of an earlier lineup or search: the read starts again from its first page.</summary>
    public static bool IsInvalidCursor(Exception? error) => error is ApiException { ProblemType: "invalid_cursor" };

    /// <summary>Not in this profile's lineup. Final until the lineup changes.</summary>
    public static bool IsNotFound(Exception? error) => error is ApiException { StatusCode: 404 };

    /// <summary>The server refused the words themselves: asking the same again answers the same.</summary>
    public static bool IsSearchRefused(Exception? error) => error is ApiException { ProblemType: "validation_failed" };

    /// <summary>
    /// The lineup kept moving, or a cursor kept expiring, while the list was read. The server's sentence about its cursor
    /// says nothing to a viewer: show the local "couldn't be loaded" text.
    /// </summary>
    public static bool IsRestartExhausted(Exception? error) => error is TvLineupStaleException or TvLineupMovedException || IsInvalidCursor(error);

    /// <summary>A failure that may pass by itself: the transport, a busy server, or a server error.</summary>
    public static bool IsTransient(Exception error) => error switch
    {
        ApiException api => api.StatusCode == 429 || api.StatusCode >= 500 && api.StatusCode != 501,
        HttpRequestException or IOException or TimeoutException => true,
        TaskCanceledException { InnerException: TimeoutException } => true,
        _ => false,
    };
}
