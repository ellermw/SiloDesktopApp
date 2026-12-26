using SiloPlayer.Core.Models.Playback;

namespace SiloPlayer.Core.Api;

public partial class PlaybackApi
{
    internal event Action? ConnectionServerChanged
    {
        add => client.ServerChanged += value;
        remove => client.ServerChanged -= value;
    }
    public ApiIdentityContext CaptureConnectionOwner() => client.CaptureIdentityContext();
    public bool IsCurrentConnectionOwner(ApiIdentityContext owner) => client.IsCurrentIdentityContext(owner);
    public async Task<PlaybackCapabilityV3> GetConnectionCapabilityAsync(ApiIdentityContext owner, CancellationToken ct = default)
    {
        var value = await client.SendIdentityBoundRequestAsync<PlaybackCapabilityV3>(owner, HttpMethod.Get, "/api/v2/playback/capabilities", null, ct).ConfigureAwait(false);
        EnsureAuthority(owner); return value;
    }
    public async Task<PlaybackConnectionState> GetConnectionAsync(ApiIdentityContext owner, CancellationToken ct = default)
    {
        EnsureAuthority(owner);
        await WaitForPlanSummariesAsync(owner, ct).ConfigureAwait(false);
        var result = await client.SendIdentityBoundRequestAsync<PlaybackConnectionState>(owner, HttpMethod.Get, "/api/v2/playback/connection", null, ct).ConfigureAwait(false);
        EnsureAuthority(owner); return result;
    }
    public async Task ResetLearnedConnectionLimitAsync(ApiIdentityContext owner, CancellationToken ct = default)
    {
        await client.SendIdentityBoundNoContentAsync(owner, HttpMethod.Delete, "/api/v2/playback/connection/learned-limit", null, ct).ConfigureAwait(false);
        EnsureAuthority(owner);
    }
    public async Task ReportConnectionProbeAsync(ApiIdentityContext owner, PlaybackProbeResult result, CancellationToken ct = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["kbps"] = result.Kbps, ["bytes"] = result.Bytes, ["duration_ms"] = result.DurationMs,
            ["transport"] = result.Transport, ["lower_bound"] = result.LowerBound, ["manual"] = result.Manual,
        };
        // Only a server with direct connections sends a receipt, so only that server sees the member (closed schemas).
        if (result.ConnectionReceipt is { Length: > 0 } receipt) body["connection_receipt"] = receipt;
        await client.SendIdentityBoundNoContentAsync(owner, HttpMethod.Post, "/api/v2/playback/bandwidth-probe/results", body, ct)
            .ConfigureAwait(false);
        EnsureAuthority(owner);
    }
    public Task<PlaybackProbeResult?> MeasureConnectionAsync(ApiIdentityContext owner, PlaybackCapabilityV3 capability,
        bool manual, string transport, CancellationToken ct = default)
        => client.MeasurePlaybackConnectionAsync(owner, capability, manual, transport, ct);
    /// <summary>
    /// One leg of the paired test: <paramref name="mediaTransport"/> is sent as the probe's query parameter, and a
    /// <c>direct</c> leg reads the probe bytes through <paramref name="direct"/>'s gateway handler.
    /// </summary>
    public Task<PlaybackProbeResult?> MeasureConnectionAsync(ApiIdentityContext owner, PlaybackCapabilityV3 capability,
        bool manual, string transport, string mediaTransport,
        Services.DirectConnections.DirectMediaSessionTransport? direct, CancellationToken ct = default)
        => client.MeasurePlaybackConnectionAsync(owner, capability, manual, transport, ct, mediaTransport, direct);
}
