using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Core.Api;

/// <summary>
/// The operations of the Live settings page (official Silo Server cd3a4e46d, <c>web/src/api/v2/adminTv.ts</c>,
/// <c>adminTvAccess.ts</c>, <c>adminTvLive.ts</c>, <c>adminUsers.ts</c>). Every call runs under a captured lease. Reads have a
/// deadline; the one write has none, as the official client's, and is sent once.
/// </summary>
public sealed class AdminLiveTvSettingsApi(SiloApiClient client)
{
    private const string Root = "/api/v2/admin/tv";
    private const int AccountPage = 200;
    private const int MaxAccountPages = 500;
    private static readonly TimeSpan ReadDeadline = TimeSpan.FromSeconds(30);

    public async Task<AdminLiveTvSettingsRead> ReadAsync(MonitorAuthorityLease lease, CancellationToken ct = default)
    {
        var response = await GetAsync<AdminLiveTvSettings>(lease, AdminTvAvailability.SettingsPath, ct).ConfigureAwait(false);
        return Guarded(response);
    }

    /// <summary>Changes only the members in <paramref name="body"/>, while the settings are at <paramref name="etag"/> (412 otherwise).</summary>
    public async Task<AdminLiveTvSettingsRead> PatchAsync(MonitorAuthorityLease lease, string etag, Dictionary<string, object?> body,
        CancellationToken ct = default)
    {
        if (body.Count == 0) throw new ArgumentException("Nothing to save.", nameof(body));
        var response = await client.MonitorLogsSendAsync<AdminLiveTvSettings>(lease, HttpMethod.Patch, AdminTvAvailability.SettingsPath,
            body, etag, ct).ConfigureAwait(false);
        return Guarded(response);
    }

    /// <summary>How many accounts can sign in: the enabled ones, over every page.</summary>
    public async Task<int> EnabledAccountsAsync(MonitorAuthorityLease lease, CancellationToken ct = default)
    {
        var enabled = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        for (var page = 0; page < MaxAccountPages; page++)
        {
            var path = "/api/v2/admin/users?limit=" + AccountPage + (cursor == null ? "" : "&cursor=" + Uri.EscapeDataString(cursor));
            var body = (await GetAsync<AdminLiveTvAccountList>(lease, path, ct).ConfigureAwait(false)).Body;
            if (body.Items == null || body.Page?.HasMore is not { } more) throw new InvalidDataException("Invalid account list.");
            enabled += body.Items.Count(account => account.Enabled);
            var next = body.Page.NextCursor;
            if (!more) return string.IsNullOrEmpty(next) ? enabled : throw new InvalidDataException("Invalid account list.");
            if (string.IsNullOrEmpty(next) || !seen.Add(next)) throw new InvalidDataException("Invalid account list.");
            cursor = next;
        }
        throw new InvalidDataException("Invalid account list.");
    }

    public async Task<IReadOnlyList<AdminLiveTvSource>> SourcesAsync(MonitorAuthorityLease lease, CancellationToken ct = default) =>
        (await GetAsync<AdminLiveTvSourceList>(lease, Root + "/sources", ct).ConfigureAwait(false)).Body.Items ?? [];

    public async Task<AdminLiveTvStreams> StreamsAsync(MonitorAuthorityLease lease, CancellationToken ct = default) =>
        (await GetAsync<AdminLiveTvStreams>(lease, Root + "/streams", ct).ConfigureAwait(false)).Body;

    private async Task<ApiResponse<T>> GetAsync<T>(MonitorAuthorityLease lease, string path, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lease.Token, ct);
        timeout.CancelAfter(ReadDeadline);
        return await client.MonitorLogsSendAsync<T>(lease, HttpMethod.Get, path, ct: timeout.Token).ConfigureAwait(false);
    }

    private static AdminLiveTvSettingsRead Guarded(ApiResponse<AdminLiveTvSettings> response)
    {
        AdminSettingsForm.RequireStrongETag(response.ETag);
        return new(response.Body, response.ETag!);
    }
}
