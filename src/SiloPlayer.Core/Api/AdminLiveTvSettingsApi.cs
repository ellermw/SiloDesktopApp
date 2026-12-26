using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Core.Api;

/// <summary>
/// The operations of the Live settings page (official Silo Server cd3a4e46d, <c>web/src/api/v2/adminTv.ts</c>,
/// <c>adminTvAccess.ts</c>, <c>adminTvLive.ts</c>, <c>adminUsers.ts</c>). Every call runs under a captured lease with a
/// deadline through the response body. The write is sent once.
/// </summary>
public sealed class AdminLiveTvSettingsApi(SiloApiClient client)
{
    private const string Root = "/api/v2/admin/tv";
    private const int AccountPage = 200;
    private const int MaxAccountPages = 500;
    private static readonly TimeSpan ReadDeadline = TimeSpan.FromSeconds(30);
    internal TimeSpan WriteDeadline { get; init; } = TimeSpan.FromSeconds(30);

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
        AdminSettingsForm.RequireStrongETag(etag);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lease.Token, ct);
        timeout.CancelAfter(WriteDeadline);
        try
        {
            var response = await client.MonitorLogsSendAsync<AdminLiveTvSettings>(lease, HttpMethod.Patch, AdminTvAvailability.SettingsPath,
                body, etag, timeout.Token).ConfigureAwait(false);
            return Guarded(response);
        }
        // A missing or unreadable acknowledgement does not mean the write was refused.
        catch (Exception error) when (lease.IsCurrent && !ct.IsCancellationRequested
            && (error is not ApiException api || api.StatusCode is 408 or >= 500))
        {
            throw new AdminSettingsOutcomeUnknownException();
        }
    }

    /// <summary>The enabled accounts over every page, for both the count and its in-dialog review.</summary>
    public async Task<IReadOnlyList<string>> EnabledAccountsAsync(MonitorAuthorityLease lease, CancellationToken ct = default) =>
        (await EnabledAccountSnapshotAsync(lease, ct).ConfigureAwait(false)).Names;

    internal async Task<(IReadOnlyList<string> Names, int Administrators, int UnknownRoles)> EnabledAccountSnapshotAsync(
        MonitorAuthorityLease lease, CancellationToken ct = default)
    {
        var enabled = new List<string>();
        var administrators = 0;
        var unknownRoles = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        for (var page = 0; page < MaxAccountPages; page++)
        {
            var path = "/api/v2/admin/users?limit=" + AccountPage + (cursor == null ? "" : "&cursor=" + Uri.EscapeDataString(cursor));
            var body = (await GetAsync<AdminLiveTvAccountList>(lease, path, ct).ConfigureAwait(false)).Body;
            if (body.Items == null || body.Page?.HasMore is not { } more) throw new InvalidDataException("Invalid account list.");
            foreach (var account in body.Items.Where(account => account.Enabled))
            {
                if (account.Role == "admin") administrators++;
                else if (string.IsNullOrEmpty(account.Role)) unknownRoles++;
                var name = account.Username ?? account.Id;
                enabled.Add(string.IsNullOrEmpty(account.Role) ? name : $"{name} · {account.Role}");
            }
            var next = body.Page.NextCursor;
            if (!more) return string.IsNullOrEmpty(next) ? (enabled, administrators, unknownRoles) : throw new InvalidDataException("Invalid account list.");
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
