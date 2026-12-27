using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>Whether the connected server has the Live TV administration routes (official 8050e7785). They answer while Live is turned off.</summary>
public sealed class AdminTvAvailability(SiloApiClient client, AdminMonitorAuthority authority)
{
    public const string SettingsPath = "/api/v2/admin/tv/settings";
    private readonly object _gate = new();
    private long _epoch;
    private long _revision;
    private bool? _supported;
    private long _pendingEpoch;
    private Task<AdminTvAccessSettings?>? _pending;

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

    public Task ProbeAsync(MonitorAuthorityLease owner) => SettingsAsync(owner, probeOnly: true);

    internal Task<AdminTvAccessSettings?> SettingsAsync(MonitorAuthorityLease owner, bool probeOnly = false)
    {
        lock (_gate)
        {
            if (!owner.IsCurrent || !ReferenceEquals(owner.Owner, authority) || Current == false || probeOnly && Current != null)
                return Task.FromResult<AdminTvAccessSettings?>(null);
            if (_pendingEpoch == owner.Epoch && _pending is { IsCompleted: false }) return _pending;
            _pendingEpoch = owner.Epoch;
            return _pending = ReadAsync(owner.Epoch, ++_revision);
        }
    }

    private async Task<AdminTvAccessSettings?> ReadAsync(long epoch, long revision)
    {
        // Publish the shared task first. No single caller owns another page's request.
        await Task.Yield();
        AdminTvAccessSettings? settings = null;
        bool supported;
        try
        {
            using var lease = authority.Capture();
            if (lease.Epoch != epoch) return null;
            settings = await new AdminTvAccessApi(client).SettingsAsync(lease).ConfigureAwait(false);
            supported = true;
        }
        catch (Exception error)
        {
            supported = error is not ApiException { StatusCode: 404 or 405 or 501 };
        }
        lock (_gate)
        {
            if (epoch != authority.Epoch || !authority.IsAvailable || revision != _revision) return null;
            if (_epoch == epoch && _supported == supported) return settings;
            _epoch = epoch;
            _supported = supported;
        }
        Changed?.Invoke();
        return settings;
    }
}
