using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Core.Api;

/// <summary>
/// The two reads behind the people watching live channels (official Silo Server cd3a4e46d, <c>web/src/api/v2/adminTv.ts</c> and
/// <c>adminTvLive.ts</c>), and the accounts' names.
/// </summary>
public sealed class AdminLiveViewersApi(SiloApiClient client, AdminMonitorApi monitor)
{
    public const string StreamsPath = "/api/v2/admin/tv/streams";

    public Task<AdminLiveViewersSettings> SettingsAsync(MonitorAuthorityLease lease) =>
        client.AdminTvChannelsSendAsync<AdminLiveViewersSettings>(lease, HttpMethod.Get, AdminTvAvailability.SettingsPath);

    public Task<AdminLiveViewersStreams> StreamsAsync(MonitorAuthorityLease lease) =>
        client.AdminTvChannelsSendAsync<AdminLiveViewersStreams>(lease, HttpMethod.Get, StreamsPath);

    /// <summary>Every account's name by its id. A live viewer carries the id alone.</summary>
    public async Task<IReadOnlyDictionary<string, string>> NamesAsync(MonitorAuthorityLease lease)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var user in await monitor.ListDashboardUsersAsync(lease).ConfigureAwait(false)) names[user.Id] = user.Username;
        return names;
    }
}
