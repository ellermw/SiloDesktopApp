using System.Runtime.CompilerServices;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Playback;

namespace SiloPlayer.Core.Services;

/// <summary>One connection observer per authenticated client, shared by settings and playback.</summary>
public sealed partial class PlaybackConnectionService
{
    private static readonly ConditionalWeakTable<PlaybackApi, PlaybackConnectionService> Instances = new();
    public static PlaybackConnectionService For(PlaybackApi api) => Instances.GetValue(api, a => new(a));
    private readonly PlaybackApi _api;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _gate = new(1,1);
    private CancellationTokenSource? _pending;
    private CancellationTokenSource? _automaticProbe;
    private CancellationTokenSource? _manualPending;
    private CancellationTokenSource? _retestPending;
    private ApiIdentityContext? _owner;
    private string _network = "";
    private string? _automaticTransport;
    private DateTimeOffset? _reportedRetest;
    private bool _playerActive, _metered;
    private int _mediaClaims;
    private ApiIdentityContext? _readAfterPlayback;
    private DateTimeOffset _notBefore;
    internal PlaybackConnectionService(PlaybackApi api, TimeProvider? clock = null)
    {
        _api = api;
        _clock = clock ?? TimeProvider.System;
        _api.ConnectionServerChanged += RetireChangedServer;
    }
    public PlaybackConnectionState? State { get; private set; }
    public PlaybackCapabilityV3? Capability { get; private set; }
    public bool IsMediaActive { get { lock (this) return _playerActive || _mediaClaims != 0; } }
    public IDisposable AcquireMediaActivity()
    {
        lock (this)
        {
            _mediaClaims++;
            // Let a lightweight post-playback read finish, but stop any test or wakeup.
            _automaticProbe?.Cancel();
            _manualPending?.Cancel();
            _retestPending?.Cancel();
            return new MediaClaim(this);
        }
    }
    private sealed class MediaClaim(PlaybackConnectionService service) : IDisposable
    {
        private PlaybackConnectionService? _service = service;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _service, null) is not { } owner) return;
            lock (owner)
            {
                if (--owner._mediaClaims == 0 && !owner._playerActive) owner.RestoreRetest(includeDue: true);
            }
        }
    }
    public void SetMediaActive(bool active)
    {
        lock (this)
        {
            var wasActive = _playerActive;
            _playerActive = active;
            if (active)
            {
                if (HasRecoveryLimit() || _retestPending is { IsCancellationRequested: false }) _readAfterPlayback = _owner;
                _pending?.Cancel();
                _manualPending?.Cancel();
                _retestPending?.Cancel();
            }
            else if (wasActive) RestoreRetest(includeDue: true);
        }
    }
    public Task PlaybackEndedAsync(string network, bool metered, string transport, bool planLimited)
        => PlaybackEndedAsync(network, metered, transport, planLimited ? _api.CaptureConnectionOwner() : null);

    public Task PlaybackEndedAsync(string network, bool metered, string transport, ApiIdentityContext? limitedOwner)
    {
        var owner = _api.CaptureConnectionOwner();
        lock (this)
        {
            if (!_api.IsCurrentConnectionOwner(owner)) return Task.CompletedTask;
            // An immediate successor can cancel this read before we have any cached limit.
            if (limitedOwner == owner) _readAfterPlayback = owner;
            if (_readAfterPlayback != owner) return Task.CompletedTask;
        }
        return RefreshAsync(owner, network, metered, transport, true, default, playbackEnded: true);
    }
    public void Retire()
    {
        lock (this)
        {
            _pending?.Cancel();
            _manualPending?.Cancel();
            _retestPending?.Cancel();
            State = null;
            Capability = null;
            _owner = null;
            _automaticTransport = null;
            _reportedRetest = null;
            _readAfterPlayback = null;
        }
    }
    private void RetireChangedServer()
    {
        lock (this)
        {
            if (_owner is { } owner && !_api.IsCurrentConnectionOwner(owner)) Retire();
        }
    }
    public Task RefreshAsync(string network, bool metered, string transport, bool allowAutomatic, CancellationToken ct = default)
        => RefreshAsync(_api.CaptureConnectionOwner(), network, metered, transport, allowAutomatic, ct);

    private async Task RefreshAsync(ApiIdentityContext owner, string network, bool metered, string transport, bool allowAutomatic,
        CancellationToken ct, CancellationTokenSource? scheduledRetest = null, bool playbackEnded = false)
    {
        CancellationTokenSource pending;
        lock (this)
        {
            if (!_api.IsCurrentConnectionOwner(owner) ||
                scheduledRetest != null && (!ReferenceEquals(_retestPending, scheduledRetest) ||
                    scheduledRetest.IsCancellationRequested || !Current(owner, network) || !AutomaticAllowed())) return;
            // A connectivity notification for the same link must not replace a
            // viewer's test with a background refresh or another transfer.
            if (_manualPending is { IsCancellationRequested: false } && _owner == owner && _network == network && _metered == metered) return;
            _manualPending?.Cancel();
            _pending?.Cancel();
            _retestPending?.Cancel();
            SetConnection(owner, network, metered);
            if (allowAutomatic) _automaticTransport = transport;
            pending = CancellationTokenSource.CreateLinkedTokenSource(ct); _pending = pending;
        }
        var receivedState = false;
        try
        {
            var cap = await _api.GetConnectionCapabilityAsync(owner, pending.Token).ConfigureAwait(false);
            if (!cap.Features.Contains("connection_speed_v1") && !cap.Features.Contains("buffering_quality_v1")) { Install(owner, network, cap, null, pending.Token); return; }
            var state = await _api.GetConnectionAsync(owner, pending.Token).ConfigureAwait(false);
            var now = _clock.GetUtcNow();
            if (!Install(owner, network, cap, state, pending.Token, now: now, playbackEnded: playbackEnded)) return;
            receivedState = true;
            if (!CanProbeAutomatically(cap) || !allowAutomatic || ProvesConnection(state, cap, now)) return;
            var retestAfter = ScheduledRetest(state);
            lock (this)
            {
                if (pending.IsCancellationRequested || !AutomaticAllowed() || retestAfter != null && _reportedRetest == retestAfter) return;
                _automaticProbe = pending;
            }
            await Task.Delay(TimeSpan.FromSeconds(5), _clock, pending.Token).ConfigureAwait(false);
            if (!AutomaticAllowed() || !Current(owner, network)) return;
            if (retestAfter != null)
            {
                state = await _api.GetConnectionAsync(owner, pending.Token).ConfigureAwait(false);
                now = _clock.GetUtcNow();
                if (!Install(owner, network, cap, state, pending.Token, now: now) || ProvesConnection(state, cap, now)) return;
                retestAfter = ScheduledRetest(state);
            }
            await RunProbeAsync(owner, network, cap, false, transport, pending.Token, retestAfter).ConfigureAwait(false);
        }
        finally
        {
            lock (this)
            {
                if (ReferenceEquals(_automaticProbe, pending)) _automaticProbe = null;
                if (ReferenceEquals(_pending, pending))
                {
                    _pending = null;
                    // A replacement read can outlast the timer it canceled. Never immediately
                    // retry a failed timer wakeup or a probe based on a fresh reading.
                    RestoreRetest(includeDue: pending.IsCancellationRequested || !allowAutomatic ||
                        (scheduledRetest == null && !receivedState));
                }
            }
            pending.Dispose();
        }
    }
    public async Task<PlaybackProbeResult> TestAsync(string network, bool metered, string transport, CancellationToken ct = default)
    {
        var owner = _api.CaptureConnectionOwner();
        CancellationTokenSource pending;
        lock(this)
        {
            if (IsMediaActive) throw new InvalidOperationException("Stop playback before testing connection speed.");
            if (metered) throw new InvalidOperationException("Connection tests are unavailable on a metered connection.");
            if (_manualPending is { IsCancellationRequested: false }) throw new InvalidOperationException("A speed test is already running. Try again in a moment.");
            _pending?.Cancel();
            _retestPending?.Cancel();
            SetConnection(owner, network, metered);
            pending = CancellationTokenSource.CreateLinkedTokenSource(ct); _manualPending = pending;
        }
        try
        {
            var cap = await _api.GetConnectionCapabilityAsync(owner, pending.Token).ConfigureAwait(false);
            if (!Install(owner, network, cap, State, pending.Token, scheduleRetest: false)) throw new OperationCanceledException();
            return await RunProbeAsync(owner, network, cap, true, transport, pending.Token).ConfigureAwait(false);
        }
        finally
        {
            lock (this)
            {
                if (ReferenceEquals(_manualPending, pending))
                {
                    _manualPending = null;
                    RestoreRetest(includeDue: true);
                }
            }
            pending.Dispose();
        }
    }
    public async Task ResetAsync(CancellationToken ct = default)
    {
        var owner = _api.CaptureConnectionOwner();
        string network;
        lock (this)
        {
            network = _network;
            CancelPreResetReads();
        }
        try
        {
            var cap = await _api.GetConnectionCapabilityAsync(owner, ct).ConfigureAwait(false);
            if (!cap.Features.Contains("buffering_quality_v1")) throw new NotSupportedException("This server does not support learned connection limits.");
            await _api.ResetLearnedConnectionLimitAsync(owner, ct).ConfigureAwait(false);
            // Also supersede reads started while DELETE was in flight. Install checks
            // their tokens under this same lock even if the transport ignores cancellation.
            lock (this) { if (Current(owner, network)) CancelPreResetReads(); }
            var state = await _api.GetConnectionAsync(owner, ct).ConfigureAwait(false);
            Install(owner, network, cap, state, ct);
        }
        finally { lock (this) RestoreRetest(includeDue: true); }
    }
    private void CancelPreResetReads()
    {
        _pending?.Cancel();
        _manualPending?.Cancel();
        _retestPending?.Cancel();
    }
    public static bool ProvesConnection(PlaybackConnectionState state, PlaybackCapabilityV3 cap, DateTimeOffset now)
    {
        if (ScheduledRetest(state) is { } retestAfter) return now < retestAfter;
        var max = TimeSpan.FromSeconds(cap.BandwidthProbeMaxAgeSeconds is > 0 ? cap.BandwidthProbeMaxAgeSeconds.Value : 604800);
        bool Current(PlaybackConnectionSample s) => s.Kbps is >=100 and <=1000000 && now - s.MeasuredAt <= max;
        bool Enough(int rate) => cap.BandwidthProbeTargetKbps is not int target || rate >= target;
        return state.Probe is { } p && Current(p) && (!p.LowerBound || Enough(p.Kbps)) ||
            state.PlaybackSample is { } s && Current(s) && Enough(s.Kbps);
    }
    public void NotePlaybackRecovery(ApiIdentityContext owner, string network, long cleanPlayedMs, int headroomKbps)
    {
        if (cleanPlayedMs < MediaRecoveryMeter.MinimumCleanPlayedMs || headroomKbps is < 100 or > 1_000_000) return;
        lock (this)
        {
            var target = Capability?.BandwidthProbeTargetKbps;
            if (!Current(owner, network) || State is not { Probe: { LowerBound: false } probe } state ||
                probe.Kbps is < 100 or > 1_000_000 || headroomKbps < (probe.Kbps * 5 + 3) / 4 ||
                (target is > 0 && probe.Kbps >= target.Value)) return;
            var now = _clock.GetUtcNow();
            if ((now - probe.MeasuredAt).TotalMilliseconds < cleanPlayedMs) return;
            state.Probe = new() { Kbps = headroomKbps, LowerBound = true, MeasuredAt = now, Transport = probe.Transport };
        }
    }
    private static DateTimeOffset? ScheduledRetest(PlaybackConnectionState? state) =>
        state?.LearnedLimit != null ? state.RetestAfter : null;
    private static bool CanProbeAutomatically(PlaybackCapabilityV3 cap) =>
        cap.Features.Contains("connection_speed_v1") && cap.BandwidthProbeAutomatic != false;
    private bool HasRecoveryLimit() => State?.LearnedLimit != null &&
        (State.RetestAfter != null || Capability?.Features.Contains("connection_recovery_v1") == true);
    private void SetConnection(ApiIdentityContext owner, string network, bool metered)
    {
        if (_owner != owner || _network != network)
        {
            State = null;
            Capability = null;
            _automaticTransport = null;
            _reportedRetest = null;
            if (_readAfterPlayback != owner) _readAfterPlayback = null;
        }
        _owner = owner;
        _network = network;
        _metered = metered;
    }
    private bool Current(ApiIdentityContext owner, string network) { lock(this) return _owner == owner && _network == network && _api.IsCurrentConnectionOwner(owner); }
    private bool Install(ApiIdentityContext owner, string network, PlaybackCapabilityV3 cap, PlaybackConnectionState? state,
        CancellationToken ct, bool scheduleRetest = true, DateTimeOffset? now = null, bool playbackEnded = false)
    {
        lock (this)
        {
            if (ct.IsCancellationRequested || !Current(owner, network)) return false;
            Capability = cap;
            State = state;
            if (scheduleRetest && state != null)
            {
                // A pause releases the link, but an ordinary read still precedes the ending summary.
                if (playbackEnded || state.LearnedLimit == null) _readAfterPlayback = null;
                if (_playerActive && HasRecoveryLimit()) _readAfterPlayback = owner;
            }
            if (scheduleRetest) ScheduleRetest(owner, network, cap, state, now ?? _clock.GetUtcNow());
            return true;
        }
    }
    private void RestoreRetest(bool includeDue = false)
    {
        if (_pending != null || _manualPending != null || _retestPending is { IsCancellationRequested: false } ||
            _owner is not { } owner || Capability is not { } cap || !Current(owner, _network)) return;
        ScheduleRetest(owner, _network, cap, State, _clock.GetUtcNow(), includeDue);
    }
    private void ScheduleRetest(ApiIdentityContext owner, string network, PlaybackCapabilityV3 cap, PlaybackConnectionState? state,
        DateTimeOffset now, bool includeDue = false)
    {
        _retestPending?.Cancel();
        if (IsMediaActive || _metered || _automaticTransport is not { } transport || !CanProbeAutomatically(cap) ||
            ScheduledRetest(state) is not { } at || at == _reportedRetest) return;
        var delay = at - now;
        if (delay <= TimeSpan.Zero)
        {
            if (!includeDue || state?.LearnedLimit?.ExpiresAt <= now) return;
            delay = TimeSpan.FromMilliseconds(1);
        }
        var pending = new CancellationTokenSource();
        _retestPending = pending;
        _ = WaitForRetestAsync(owner, network, transport, delay, pending);
    }
    private async Task WaitForRetestAsync(ApiIdentityContext owner, string network, string transport, TimeSpan delay, CancellationTokenSource pending)
    {
        try
        {
            await Task.Delay(delay, _clock, pending.Token).ConfigureAwait(false);
            await RefreshAsync(owner, network, false, transport, true, default, pending).ConfigureAwait(false);
        }
        catch (Exception) { /* Background probes are best effort. A later connection read can check again. */ }
        finally
        {
            lock (this) { if (ReferenceEquals(_retestPending, pending)) _retestPending = null; }
            pending.Dispose();
        }
    }
    private bool AutomaticAllowed() { lock(this) return !IsMediaActive && !_metered && _clock.GetUtcNow() >= _notBefore; }
    private async Task<PlaybackProbeResult> RunProbeAsync(ApiIdentityContext owner, string network, PlaybackCapabilityV3 cap,
        bool manual, string transport, CancellationToken ct, DateTimeOffset? retestAfter = null)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (this)
            {
                ct.ThrowIfCancellationRequested();
                if (IsMediaActive || _metered || !Current(owner, network)) throw new OperationCanceledException("Connection changed or playback began.");
                if (!manual && (!AutomaticAllowed() || retestAfter != null && _reportedRetest == retestAfter))
                    throw new OperationCanceledException("An automatic connection test is no longer due.");
            }
            // An enrolled device runs the paired test (dc-api.md "Probe Receipt"); any other device measures exactly as before.
            var routing = DirectMedia;
            var paired = routing != null && routing.IsEnrolledFor(owner.BaseUrl) && routing.ServerAcceptsMediaTransport(owner.BaseUrl);
            var result = (paired
                    ? await _api.MeasureConnectionAsync(owner, cap, manual, transport,
                        DirectConnections.DirectMediaTransportValues.Regular, null, ct).ConfigureAwait(false)
                    : await _api.MeasureConnectionAsync(owner, cap, manual, transport, ct).ConfigureAwait(false))
                ?? throw new IOException("The connection speed could not be measured.");
            if (!Current(owner, network)) throw new OperationCanceledException();
            // An enrolled device never posts a result without its receipt (the server would answer 422 missing).
            if (paired && result.ConnectionReceipt == null)
                throw new ConnectionProbeNotSavedException(new InvalidDataException("The speed test host returned no connection receipt."));
            try { await _api.ReportConnectionProbeAsync(owner, result, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (ex is ApiException { StatusCode: 429 } refused) HoldAutomaticTests(refused);
                throw new ConnectionProbeNotSavedException(ex);
            }
            // The gate serializes in-flight attempts. Only a saved test consumes a deadline.
            lock (this)
            {
                if (retestAfter != null && Current(owner, network)) _reportedRetest = retestAfter;
            }
            // Only a test the viewer starts measures the direct path: the server plans Auto over Direct under a stored probe,
            // never under a playback sample alone (official #6393), so an automatic test must not leave one there.
            if (paired && manual) await RunDirectProbeLegAsync(owner, network, cap, manual, transport, routing!, ct).ConfigureAwait(false);
            // Saving succeeded. A failed follow-up read must not claim the test
            // failed, or leave an older, higher playback sample in use.
            try
            {
                var state = await _api.GetConnectionAsync(owner, ct).ConfigureAwait(false);
                Install(owner, network, cap, state, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { if (manual) Install(owner, network, cap, null, ct); }
            return result;
        }
        catch (ApiException ex) when (ex.StatusCode == 429)
        { HoldAutomaticTests(ex); throw; }
        finally { _gate.Release(); }
    }
    private void HoldAutomaticTests(ApiException error)
    {
        lock (this)
        {
            var until = _clock.GetUtcNow().AddSeconds(Math.Max(1, error.RetryAfterSeconds ?? 30));
            if (until > _notBefore) _notBefore = until;
        }
    }
}

public sealed class ConnectionProbeNotSavedException(Exception inner) : IOException("The speed test result could not be saved.", inner);

public sealed partial class PlaybackConnectionService
{
    /// <summary>The signed-in account's direct-media routing (set for the desktop account's service only).</summary>
    public DirectConnections.DirectMediaRouting? DirectMedia { get; set; }

    /// <summary>The last direct leg of the paired test that was measured and posted; null before one or after a failure.</summary>
    public PlaybackProbeResult? LastDirectProbe { get; private set; }

    /// <summary>
    /// The second leg of a test the viewer started: <c>media_transport=direct</c> with the bytes read through the gateway. It is posted only
    /// with its receipt. A failure here never fails the test the regular leg already saved, and is never retried.
    /// </summary>
    private async Task RunDirectProbeLegAsync(ApiIdentityContext owner, string network, PlaybackCapabilityV3 cap, bool manual,
        string transport, DirectConnections.DirectMediaRouting routing, CancellationToken ct)
    {
        LastDirectProbe = null;
        var direct = routing.CreateProbeTransport(owner.BaseUrl);
        if (direct == null) return;
        try
        {
            var result = await _api.MeasureConnectionAsync(owner, cap, manual, transport,
                DirectConnections.DirectMediaTransportValues.Direct, direct, ct).ConfigureAwait(false);
            if (result == null || !result.MeasuredDirect || result.ConnectionReceipt == null || !Current(owner, network)) return;
            await _api.ReportConnectionProbeAsync(owner, result, ct).ConfigureAwait(false);
            LastDirectProbe = result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            // The leg's own first-byte deadline is a failure of this leg too, not a cancellation of the saved test.
            // The server's rate limit covers both legs, so it also holds the next automatic test.
            if (ex is ApiException { StatusCode: 429 } refused) HoldAutomaticTests(refused);
            LocalLog.AppendLine("state_trace.txt", $"Direct speed test leg not saved: {DirectConnections.DirectMediaPathClassifier.Classify(ex) ?? ex.GetType().Name}");
        }
    }
}
