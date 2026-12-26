using SiloPlayer.Core.Api;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>Whether the connected server has the Live TV administration routes (official 8050e7785). They answer while Live is turned off.</summary>
public sealed class AdminTvAvailability(SiloApiClient client, AdminMonitorAuthority authority)
{
    public const string SettingsPath = "/api/v2/admin/tv/settings";
    private readonly object _gate = new();
    private long _epoch;
    private long _revision;
    private bool? _supported;

    public event Action? Changed;

    /// <summary>True or false once the current authority has asked; null before.</summary>
    public bool? Current
    {
        get { lock (_gate) return _epoch == authority.Epoch && authority.IsAvailable ? _supported : null; }
    }

    /// <summary>A definitive page read supersedes a tentative or still outstanding shell probe.</summary>
    internal void ReportUnsupported(MonitorAuthorityLease owner)
    {
        lock (_gate)
        {
            if (!owner.IsCurrent || !ReferenceEquals(owner.Owner, authority) || Current == false) return;
            ++_revision;
            _epoch = owner.Epoch;
            _supported = false;
        }
        Changed?.Invoke();
    }

    public async Task ProbeAsync(MonitorAuthorityLease owner)
    {
        long revision;
        lock (_gate)
        {
            if (!owner.IsCurrent || Current != null) return;
            revision = ++_revision;
        }
        bool supported;
        try
        {
            await client.AdminCollectionSendAsync(owner, HttpMethod.Get, SettingsPath).ConfigureAwait(false);
            supported = true;
        }
        catch (Exception error)
        {
            if (!owner.IsCurrent) return;
            supported = error is not ApiException { StatusCode: 404 or 405 or 501 };
        }
        lock (_gate)
        {
            if (!owner.IsCurrent || revision != _revision || (_epoch == owner.Epoch && _supported == supported)) return;
            _epoch = owner.Epoch;
            _supported = supported;
        }
        Changed?.Invoke();
    }
}
