using SiloPlayer.Core.Services;
using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>
/// Whether the Live access parts of the access group, account and profile pages are drawn: the server has the Live administration routes.
/// The optional probe runs alongside page reads. Older servers answer 404, 405 or 501 and keep today's pages.
/// </summary>
public sealed class AdminTvAccessGate(AdminTvAvailability availability, AdminMonitorAuthority authority)
{
    public bool? Availability => availability.Current;
    public bool Supported => Availability == true;
    public Task<AdminTvAccessSettings?> SettingsAsync(MonitorAuthorityLease owner) => availability.SettingsAsync(owner);

    public async Task ProbeAsync()
    {
        if (Availability != null || !authority.IsAvailable) return;
        try
        {
            using var lease = authority.Capture();
            await availability.ProbeAsync(lease);
        }
        catch (InvalidOperationException) { }
        catch (OperationCanceledException) { }
    }
}
