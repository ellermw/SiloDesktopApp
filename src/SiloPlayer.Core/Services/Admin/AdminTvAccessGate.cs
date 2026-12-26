using SiloPlayer.Core.Services;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>
/// Whether the Live access parts of the access group, account and profile pages are drawn: the server has the Live administration routes.
/// A page asks before it first draws, so nothing appears or leaves afterwards. Older servers answer 404, 405 or 501 and keep today's pages.
/// </summary>
public sealed class AdminTvAccessGate(AdminTvAvailability availability, AdminMonitorAuthority authority)
{
    public bool Supported => availability.Current == true;

    public async Task ProbeAsync()
    {
        // The shell asks the same question while it opens; only the newest of two asks is kept, so ask again if this one lost.
        for (var attempt = 0; attempt < 3 && availability.Current == null && authority.IsAvailable; attempt++)
        {
            try
            {
                using var lease = authority.Capture();
                await availability.ProbeAsync(lease);
            }
            catch (InvalidOperationException) { return; }
            catch (OperationCanceledException) { return; }
        }
    }
}
