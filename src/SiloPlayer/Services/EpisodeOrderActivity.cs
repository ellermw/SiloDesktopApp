using SiloPlayer.Core.Api;

namespace SiloPlayer.Services;

/// <summary>Coordinates the series menu and summary across detail visits while a save is pending.</summary>
internal sealed class EpisodeOrderActivity
{
    private readonly HashSet<(ApiIdentityContext Owner, string Series)> _pending = [];
    internal event Action<ApiIdentityContext, string, bool>? Changed;

    internal bool IsPending(ApiIdentityContext owner, string series) => _pending.Contains((owner, series));

    internal bool TryStart(ApiIdentityContext owner, string series)
    {
        if (!_pending.Add((owner, series))) return false;
        Changed?.Invoke(owner, series, false);
        return true;
    }

    internal void Finish(ApiIdentityContext owner, string series, bool orderChanged)
    {
        if (_pending.Remove((owner, series))) Changed?.Invoke(owner, series, orderChanged);
    }
}
