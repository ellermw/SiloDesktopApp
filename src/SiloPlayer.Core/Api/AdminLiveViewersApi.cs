using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Core.Services.Tv;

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

    public async Task<AdminLiveViewersStreams> StreamsAsync(MonitorAuthorityLease lease)
    {
        var origin = new Uri(lease.Context.BaseUrl);
        var streams = await client.AdminTvChannelsSendAsync<AdminLiveViewersStreams>(lease, HttpMethod.Get, StreamsPath).ConfigureAwait(false);
        return streams with
        {
            Viewers = streams.Viewers?.Select(viewer => viewer with { ChannelLogoUrl = Logo(origin, viewer.ChannelLogoUrl) }).ToArray(),
        };
    }

    // Bind source logos and uploaded artwork to this lease's server before publishing them.
    private static string? Logo(Uri origin, string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(origin, url, out var logo) || logo.Scheme is not ("http" or "https") ||
            logo.Scheme != origin.Scheme || logo.IdnHost != origin.IdnHost || logo.Port != origin.Port || logo.UserInfo.Length != 0 ||
            logo.Fragment.Length != 0) return null;
        var path = logo.AbsolutePath;
        if (!path.StartsWith(TvImages.LogoPath, StringComparison.Ordinal) && !path.StartsWith("/api/v2/artwork/", StringComparison.Ordinal)) return null;

        // Uri normalizes dot segments and backslashes. Check the original spelling, not the signed query.
        var raw = url.Split('?', 2)[0];
        if (raw.Contains('\\') || raw.Contains('%') || raw.Split('/').Any(segment => segment is "." or "..")) return null;
        return path[1..].Split('/').All(segment => segment.Length > 0 &&
            segment.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')) ? logo.AbsoluteUri : null;
    }

    /// <summary>Every account's name by its id. A live viewer carries the id alone.</summary>
    public async Task<IReadOnlyDictionary<string, string>> NamesAsync(MonitorAuthorityLease lease)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var user in await monitor.ListDashboardUsersAsync(lease).ConfigureAwait(false)) names[user.Id] = user.Username;
        return names;
    }
}
