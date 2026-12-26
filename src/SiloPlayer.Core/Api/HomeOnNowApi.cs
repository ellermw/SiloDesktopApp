using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Tv;
using SiloPlayer.Core.Services.Tv;

namespace SiloPlayer.Core.Services.HomeOnNow;

// The part of the Live TV viewer contract (official docs/tv-api.md) that Home's On Now rows read and write. Kept apart
// from the Live page's own models so that either can ship without the other. Ids are strings.

public sealed class HomeOnNowCapabilities
{
    public string State { get; set; } = "";
    public bool Allowed { get; set; }
    public bool HomeRows { get; set; }

    /// <summary>Live TV is on for this profile.</summary>
    public bool Available => State == "available" && Allowed;
}

/// <summary>One On Now row as <c>GET /api/v2/tv/home-rows</c> describes it.</summary>
public sealed class HomeOnNowRowInfo
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Source { get; set; } = "favorites";
    public string? CollectionId { get; set; }
    public string? Group { get; set; }
    public int ItemLimit { get; set; }
    public string? After { get; set; }
    public bool Own { get; set; }
    public bool Hidden { get; set; }
    public bool Available { get; set; } = true;
}

public sealed class HomeOnNowRowList
{
    [System.Text.Json.Serialization.JsonRequired]
    public List<HomeOnNowRowInfo> Items { get; set; } = [];
}

public sealed class HomeOnNowChannel
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Number { get; set; }
    public string? Color { get; set; }
    public string? LogoUrl { get; set; }
    public string? LogoTone { get; set; }
    public bool Favorite { get; set; }
    public string Mode { get; set; } = "";
    public string? Unplayable { get; set; }
}

public sealed class HomeOnNowProgram
{
    public string Id { get; set; } = "";
    public DateTimeOffset StartAt { get; set; }
    public DateTimeOffset EndAt { get; set; }
    public string Title { get; set; } = "";
    public string? Subtitle { get; set; }
    public int? SeasonNumber { get; set; }
    public int? EpisodeNumber { get; set; }
    public string? Rating { get; set; }
    public int? Year { get; set; }
    public bool IsLive { get; set; }
    public bool IsNew { get; set; }
    public bool IsPremiere { get; set; }
    public string? Listing { get; set; }
    public string? ImageUrl { get; set; }
}

public sealed class HomeOnNowSummary
{
    public string Type { get; set; } = "";
    public string Title { get; set; } = "";
    public string? SeriesTitle { get; set; }
    public int? SeasonNumber { get; set; }
    public int? EpisodeNumber { get; set; }
    public int? Year { get; set; }
    public string? ContentRating { get; set; }
    public List<string>? Genres { get; set; }
    public string? BackdropUrl { get; set; }
    public string? PosterUrl { get; set; }
    public string? BackdropThumbhash { get; set; }
    public string? PosterThumbhash { get; set; }
}

public sealed class HomeOnNowSlot
{
    public HomeOnNowProgram Program { get; set; } = new();
    public HomeOnNowSummary? Summary { get; set; }
}

public sealed class HomeOnNowItem
{
    public HomeOnNowChannel Channel { get; set; } = new();
    public HomeOnNowSlot? Now { get; set; }
    public string? Reason { get; set; }
    public HomeOnNowSlot? Next { get; set; }
}

public sealed class HomeOnNowPosition
{
    public long Total { get; set; }
}

public sealed class HomeOnNowPage
{
    [System.Text.Json.Serialization.JsonRequired]
    public List<HomeOnNowItem> Items { get; set; } = [];
    public HomeOnNowPosition? Position { get; set; }
    public DateTimeOffset? ServerTime { get; set; }
    public string? LineupRevision { get; set; }
}

public sealed class HomeOnNowCollection
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
}

public sealed class HomeOnNowCollectionList
{
    public List<HomeOnNowCollection> Items { get; set; } = [];
}

/// <summary>The rows and the validator a replace is sent with.</summary>
public sealed record HomeOnNowRowsRead(IReadOnlyList<HomeOnNowRowInfo> Items, string? ETag);

public sealed class HomeOnNowApi(SiloApiClient client)
{
    private const string Root = "/api/v2/tv";

    public SiloApiClient Client => client;

    public static bool IsReadFailure(Exception error) => error is ApiException or HttpRequestException or IOException
        or InvalidDataException or JsonException or OperationCanceledException or TimeoutException;

    private static bool StrongValidator(string? value) => System.Net.Http.Headers.EntityTagHeaderValue.TryParse(value, out var tag)
        && !tag.IsWeak && tag.Tag.Length > 2 && tag.Tag[0] == '"';

    /// <summary>The answer of a server that has no Live TV.</summary>
    public static bool IsMissing(ApiException error) => error.StatusCode is 404 or 405 or 501;

    /// <summary>Null when the server has no Live TV.</summary>
    public async Task<HomeOnNowCapabilities?> GetCapabilitiesAsync(ApiRequestContext context, CancellationToken ct = default)
    {
        try
        {
            return await client.SendRequestAsync<HomeOnNowCapabilities>(context, HttpMethod.Get, Root + "/capabilities", null, ct).ConfigureAwait(false)
                ?? throw new InvalidDataException("Missing TV capabilities.");
        }
        catch (ApiException ex) when (IsMissing(ex)) { return null; }
    }

    /// <summary>Home's rows, or the editor's list (<paramref name="editing"/>: hidden and unavailable rows too).</summary>
    public async Task<HomeOnNowRowsRead> GetRowsAsync(ApiRequestContext context, bool editing, CancellationToken ct = default)
    {
        var response = await client.GetWithETagAsync<HomeOnNowRowList>(context, Root + "/home-rows" + (editing ? "?editing=true" : ""), ct).ConfigureAwait(false);
        if (editing && !StrongValidator(response.ETag)) throw new InvalidDataException("Missing or weak Home rows validator.");
        if (response.Body.Items == null || response.Body.Items.Any(row => row == null || row.Id == null || row.Title == null))
            throw new InvalidDataException("Invalid Home rows.");
        return new(response.Body.Items, response.ETag);
    }

    /// <summary>Replaces the profile's rows over the ones read under <paramref name="etag"/>. Answers 204; 412 when they changed.</summary>
    public async Task ReplaceRowsAsync(ApiRequestContext context, IReadOnlyList<Dictionary<string, object?>> items, string etag, CancellationToken ct = default)
    {
        if (!StrongValidator(etag)) throw new ArgumentException("A strong validator is required.", nameof(etag));
        await client.SendRequestWithoutRefreshAsync<JsonElement?>(context, HttpMethod.Put, Root + "/home-rows",
            new Dictionary<string, object?> { ["items"] = items }, ct, allowNoContent: true,
            headers: new Dictionary<string, string> { ["If-Match"] = etag }).ConfigureAwait(false);
    }

    public Task ResetRowsAsync(ApiRequestContext context, CancellationToken ct = default)
        => client.SendNoContentRequestAsync(context, HttpMethod.Delete, Root + "/home-rows", null, ct);

    /// <summary>What the row's channels show now, at most <paramref name="limit"/> of them.</summary>
    public Task<HomeOnNowPage> GetOnNowAsync(ApiRequestContext context, HomeOnNowSource source, int limit, int backdropWidth, CancellationToken ct = default)
    {
        var path = $"{Root}/on-now?limit={Math.Clamp(limit, 1, HomeOnNowSource.MostShown)}&{source.Query()}";
        if (backdropWidth > 0) path += $"&backdrop_width={backdropWidth}";
        return client.SendRequestAsync<HomeOnNowPage>(context, HttpMethod.Get, path, null, ct);
    }

    public async Task<IReadOnlyList<HomeOnNowCollection>> GetCollectionsAsync(ApiRequestContext context, CancellationToken ct = default)
        => (await client.SendRequestAsync<HomeOnNowCollectionList>(context, HttpMethod.Get, Root + "/collections", null, ct).ConfigureAwait(false)).Items;

    public async Task<IReadOnlyList<string>> GetGroupNamesAsync(ApiRequestContext context, CancellationToken ct = default)
    {
        var list = await TvGroups.LoadAsync((cursor, token) =>
        {
            var path = Root + $"/groups?limit={TvGroups.PageLimit}" + (cursor == null ? "" : "&cursor=" + Uri.EscapeDataString(cursor));
            return client.SendRequestAsync<TvGroupList>(context, HttpMethod.Get, path, null, token);
        }, ct).ConfigureAwait(false);
        return list.Items.Select(group => group.Name).ToList();
    }

    /// <summary>The profile's Live TV time zone; null when it is the default, which means the device's own.</summary>
    public async Task<string?> GetTimeZoneAsync(ApiRequestContext context, CancellationToken ct = default)
    {
        var read = await client.SendRequestAsync<ContractEffectiveSettingsResponse>(context, HttpMethod.Get,
            "/api/v2/settings/values/effective?keys=tv.timezone", null, ct).ConfigureAwait(false);
        var entry = read?.Settings?.FirstOrDefault(setting => setting?.Key == "tv.timezone");
        return entry is { Source: not "default", Value.ValueKind: JsonValueKind.String } ? entry.Value.GetString() : null;
    }

    public Task SetFavoriteAsync(ApiRequestContext context, string channelId, bool favorite, CancellationToken ct = default)
        => client.SendNoContentRequestAsync(context, favorite ? HttpMethod.Put : HttpMethod.Delete,
            $"{Root}/favorites/{Uri.EscapeDataString(channelId)}", null, ct);
}
