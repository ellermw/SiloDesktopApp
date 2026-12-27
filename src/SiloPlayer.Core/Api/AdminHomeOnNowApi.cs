using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Core.Services.HomeOnNow;

namespace SiloPlayer.Core.Api;

/// <summary>The administrator's On Now rows and the validator a replace is sent over.</summary>
public sealed record AdminHomeOnNowRead(IReadOnlyList<HomeOnNowEditRow> Rows, string ETag);

/// <summary>
/// The administrator's On Now rows of Home (official #7062, <c>web/src/api/v2/tvHomeRows.ts</c>): read with their validator and replaced
/// whole over it, apart from the Home sections. Every call runs under a captured lease; a write is sent once.
/// </summary>
public sealed class AdminHomeOnNowApi(SiloApiClient client)
{
    private const string Route = "/api/v2/admin/tv/home-rows";
    private readonly HomeOnNowApi _viewer = new(client);

    /// <summary>The TV administration reads the form's lists come from.</summary>
    public AdminTvChannelsApi Channels { get; } = new(client);

    /// <summary>Null when the server does not have the rows (404, 405, 501).</summary>
    public async Task<AdminHomeOnNowRead?> ReadAsync(MonitorAuthorityLease lease, CancellationToken ct = default)
    {
        try { return Read(await client.AdminHomeSectionsSendAsync<RowList>(lease, HttpMethod.Get, Route, null, null, ct).ConfigureAwait(false)); }
        catch (ApiException ex) when (ex.StatusCode is 404 or 405 or 501) { return null; }
    }

    /// <summary>Replaces every row, in this order, over the rows read under <paramref name="etag"/>. A row left out is deleted; 412 when they changed.</summary>
    public async Task<AdminHomeOnNowRead> ReplaceAsync(MonitorAuthorityLease lease, string etag, IReadOnlyList<HomeOnNowEditRow> rows, CancellationToken ct = default)
    {
        var body = new Dictionary<string, object?> { ["items"] = rows.Select(Write).ToArray() };
        var saved = Read(await client.AdminHomeSectionsSendAsync<RowList>(lease, HttpMethod.Put, Route, body, etag, ct).ConfigureAwait(false));
        // A valid ETag alone cannot make a partial answer safe for the next whole-list replace.
        if (saved.Rows.Count != rows.Count) throw new InvalidDataException("Incomplete On Now replace response.");
        for (var i = 0; i < rows.Count; i++)
        {
            var sent = rows[i]; var row = saved.Rows[i];
            if ((sent.Id != null && row.Id != sent.Id) || row.Title != sent.Title || row.Source != sent.Source ||
                row.ItemLimit != Math.Clamp(sent.ItemLimit, 1, HomeOnNowSource.MostShown) || row.After != sent.After || row.Shown != sent.Shown)
                throw new InvalidDataException("The On Now replace was not confirmed.");
        }
        return saved;
    }

    /// <summary>Whether TV channels are turned on: only then is a new row an On Now row.</summary>
    public async Task<bool> EnabledAsync(MonitorAuthorityLease lease, CancellationToken ct = default) =>
        (await Channels.SettingsAsync(lease, ct).ConfigureAwait(false)).Enabled;

    /// <summary>Whether Live is on for the acting profile; the form says so when it is not.</summary>
    public async Task<bool> LiveAvailableAsync(MonitorAuthorityLease lease, CancellationToken ct = default) =>
        (await _viewer.GetCapabilitiesAsync(lease.Context, ct).ConfigureAwait(false))?.Available == true;

    /// <summary>One row as the write takes it: a collection or a group only with its own source, and no id for a new row.</summary>
    private static Dictionary<string, object?> Write(HomeOnNowEditRow row)
    {
        var write = new Dictionary<string, object?>();
        if (row.Id != null) write["id"] = row.Id;
        write["title"] = row.Title;
        write["source"] = row.Source.Kind;
        if (row.Source.CollectionId != null) write["collection_id"] = row.Source.CollectionId;
        if (row.Source.Group != null) write["group"] = row.Source.Group;
        write["item_limit"] = Math.Clamp(row.ItemLimit, 1, HomeOnNowSource.MostShown);
        write["after"] = row.After;
        write["enabled"] = row.Shown;
        return write;
    }

    private static AdminHomeOnNowRead Read(ApiResponse<RowList> response)
    {
        if (!AdminValidators.IsStrong(response.ETag) || response.Body.Items is not { } items ||
            items.Any(row => row is not { Title: not null, Source: not null, Enabled: not null, ItemLimit: >= 1 and <= HomeOnNowSource.MostShown }
                || string.IsNullOrWhiteSpace(row.Id) || !ValidSource(row)) ||
            items.Select(row => row.Id).Distinct(StringComparer.Ordinal).Count() != items.Count)
            throw new InvalidDataException("The On Now rows or their version were invalid.");
        return new(items.Select(row => new HomeOnNowEditRow(row.Id, row.Id!, row.Title!, HomeOnNowSource.From(row.Source, row.CollectionId, row.Group),
            row.ItemLimit!.Value, row.After, Own: false, Shown: row.Enabled!.Value, Available: true)).ToArray(), response.ETag!);
    }

    private static bool ValidSource(Row row)
    {
        var source = HomeOnNowSource.From(row.Source, row.CollectionId, row.Group);
        return source.Complete && source.Kind == row.Source && source.CollectionId == row.CollectionId && source.Group == row.Group;
    }

    private sealed class RowList
    {
        public List<Row>? Items { get; set; }
    }

    private sealed class Row
    {
        public string? Id { get; set; }
        public string? Title { get; set; }
        public string? Source { get; set; }
        public string? CollectionId { get; set; }
        public string? Group { get; set; }
        public int? ItemLimit { get; set; }
        public string? After { get; set; }
        public bool? Enabled { get; set; }
    }
}
