using System.Text.Json;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Core.Api;

/// <summary>Public capability behind the sign-out warning. Enrollment can be off while existing devices still sign in.</summary>
public static class AppDeviceReturn
{
    public static async Task<bool> AvailableAsync(SiloApiClient client, string server, CancellationToken ct)
    {
        try
        {
            var response = await client.GetUnauthenticatedAsync<JsonElement>(server,
                "/api/v2/auth/keys/capability", ct).ConfigureAwait(false);
            return response.GetProperty("state").GetString() switch
            {
                "available" => true,
                "disabled" or "not_configured" or "unsupported" => false,
                _ => throw new InvalidDataException("Unrecognized app key capability."),
            };
        }
        catch (ApiException error) when (error.StatusCode is 404 or 405 or 501) { return false; }
    }

    internal static async Task<bool> AvailableAsync(SiloApiClient client, MonitorAuthorityLease lease, CancellationToken ct)
    {
        lease.ThrowIfRetired();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lease.Token);
        var result = await AvailableAsync(client, lease.Context.BaseUrl, linked.Token).ConfigureAwait(false);
        lease.ThrowIfRetired();
        return result;
    }
}

public sealed partial class AdminMonitorApi
{
    internal Task<bool> AppDevicesSignBackInAsync(MonitorAuthorityLease lease, CancellationToken ct)
        => AppDeviceReturn.AvailableAsync(client, lease, ct);
}

public sealed partial class AdminUsersApi
{
    public Task<bool> AppDevicesSignBackInAsync(MonitorAuthorityLease lease, CancellationToken ct)
        => AppDeviceReturn.AvailableAsync(client, lease, ct);
}
