using System.Runtime.CompilerServices;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Wrapped;

namespace SiloPlayer.Core.Api;

/// <summary>
/// The account, server and profile a recap or an invitation was started for, with the PIN proof it held then. Another profile,
/// another proof or another server retires it.
/// </summary>
public sealed class WrappedAccess
{
    private readonly SiloApiClient _client;
    private readonly string? _proof;
    private readonly MonitorAuthorityLease? _authority;

    internal WrappedAccess(SiloApiClient client, MonitorAuthorityLease? authority = null)
    {
        _client = client;
        _authority = authority;
        // The proof is read between two looks at the identity, so the pair belongs together.
        do { Identity = client.CaptureIdentityContext(); _proof = client.ProfileToken; }
        while (!client.IsCurrentIdentityContext(Identity));
    }

    public ApiIdentityContext Identity { get; }
    public bool HasProfile => !string.IsNullOrEmpty(Identity.ProfileId);
    internal bool IsIdentityAndProofCurrent => _client.IsCurrentIdentityContext(Identity) && string.Equals(_client.ProfileToken, _proof, StringComparison.Ordinal);
    public bool IsCurrent => _authority?.IsCurrent != false && IsIdentityAndProofCurrent;
    public override string ToString() => nameof(WrappedAccess);
}

/// <summary>Silo Wrapped: the profile's year and the seasonal invitation (official #7124).</summary>
public sealed class WrappedApi(SiloApiClient client, Func<DateTimeOffset>? now = null)
{
    internal const string CapabilitiesPath = "/api/v2/history/wrapped/capabilities";
    internal const string InvitationPath = "/api/v2/history/wrapped/invitation";
    private static readonly TimeSpan CapabilitiesLifetime = TimeSpan.FromSeconds(60);
    private static readonly ConditionalWeakTable<SiloApiClient, WrappedApi> Instances = new();

    private readonly Func<DateTimeOffset> _now = now ?? (() => DateTimeOffset.UtcNow);
    private readonly object _gate = new();
    private (ApiIdentityContext Owner, WrappedCapabilities Value, DateTimeOffset At)? _capabilities;
    private (ApiIdentityContext Owner, Task<WrappedCapabilities> Read)? _pending;

    /// <summary>One instance for each client, so Home and History share what was read.</summary>
    public static WrappedApi For(SiloApiClient client) => Instances.GetValue(client, static value => new WrappedApi(value));

    public WrappedAccess Capture() => new(client);
    public WrappedAccess Capture(MonitorAuthorityLease authority) => new(client, authority);

    /// <summary>
    /// What this profile may open. A server without Wrapped, or one that does not answer, offers nothing, which is not an error;
    /// only an answer is kept.
    /// </summary>
    public Task<WrappedCapabilities> GetCapabilitiesAsync(WrappedAccess access, CancellationToken ct = default)
    {
        Task<WrappedCapabilities> read;
        lock (_gate)
        {
            if (_capabilities is { } held && held.Owner == access.Identity && _now() - held.At < CapabilitiesLifetime)
                return Task.FromResult(held.Value);
            if (_pending is { } pending && pending.Owner == access.Identity && !pending.Read.IsCompleted) read = pending.Read;
            else _pending = (access.Identity, read = ReadCapabilitiesAsync(access));
        }
        return read.WaitAsync(ct);
    }

    private async Task<WrappedCapabilities> ReadCapabilitiesAsync(WrappedAccess access)
    {
        WrappedCapabilities value;
        try { value = await client.SendIdentityBoundRequestAsync<WrappedCapabilities>(access.Identity, HttpMethod.Get, CapabilitiesPath, null).ConfigureAwait(false) ?? new(); }
        catch (ApiException error) when (error.StatusCode is 404 or 405 or 501) { value = new(); }
        catch (Exception error) when (error is ApiException or HttpRequestException or OperationCanceledException or System.Text.Json.JsonException or IOException) { return new(); }
        if (!access.IsCurrent) return new();
        lock (_gate) _capabilities = (access.Identity, value, _now());
        return value;
    }

    /// <summary>The year's report. An answer that arrives after the profile changed is refused.</summary>
    public async Task<WrappedReport> GetReportAsync(WrappedAccess access, int year, string tz, CancellationToken ct = default)
    {
        Require(access);
        var path = $"/api/v2/history/wrapped?year={year.ToString(System.Globalization.CultureInfo.InvariantCulture)}&tz={Uri.EscapeDataString(tz)}";
        var report = await client.SendIdentityBoundRequestAsync<WrappedReport>(access.Identity, HttpMethod.Get, path, null, ct).ConfigureAwait(false);
        Require(access);
        if (report == null) throw new InvalidDataException("Empty Wrapped report");
        // An omitted year deserializes as zero. Neither it nor a different year can label a ticket.
        if (report.Year == 0 || report.Year != year) throw new InvalidDataException("Unexpected Wrapped report year");
        return report;
    }

    /// <summary>Whether the profile has finished the web's introduction, which the invitation waits for.</summary>
    public async Task<bool> IsIntroducedAsync(WrappedAccess access, CancellationToken ct = default)
    {
        Require(access);
        var state = await client.SendIdentityBoundRequestAsync<OnboardingDone>(access.Identity, HttpMethod.Get, "/api/v2/onboarding/state", null, ct).ConfigureAwait(false);
        return access.IsCurrent && state?.Done == true;
    }

    /// <summary>
    /// Sends an invitation command exactly once: a claim uses up the profile's only prompt even when its answer is lost, so it is
    /// never repeated, not even after a token refresh.
    /// </summary>
    internal async Task<string?> SendInvitationAsync(WrappedAccess access, string path, int year, string tz, string action)
    {
        Require(access);
        var body = new Dictionary<string, object?> { ["year"] = year, ["tz"] = tz, ["action"] = action };
        var answer = await client.SendIdentityBoundRequestWithoutRefreshAsync<InvitationAnswer>(access.Identity, HttpMethod.Post, path, body).ConfigureAwait(false);
        // The one-time prompt belongs to the profile, not the visit. Showing it still requires a current lease.
        if (!access.IsIdentityAndProofCurrent) throw new OperationCanceledException("The profile changed.");
        return answer?.State;
    }

    private static void Require(WrappedAccess access)
    {
        if (!access.HasProfile || !access.IsCurrent) throw new OperationCanceledException("The profile changed.");
    }

    private sealed class OnboardingDone { public bool Done { get; set; } }
    private sealed class InvitationAnswer { public string? State { get; set; } }
}
