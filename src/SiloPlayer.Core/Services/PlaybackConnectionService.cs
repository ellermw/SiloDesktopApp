using System.Runtime.CompilerServices;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Playback;

namespace SiloPlayer.Core.Services;

/// <summary>One connection observer per authenticated client, shared by settings and playback.</summary>
public sealed class PlaybackConnectionService
{
    private static readonly ConditionalWeakTable<PlaybackApi, PlaybackConnectionService> Instances = new();
    public static PlaybackConnectionService For(PlaybackApi api) => Instances.GetValue(api, a => new(a));
    private readonly PlaybackApi _api;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _gate = new(1,1);
    private CancellationTokenSource? _pending;
    private CancellationTokenSource? _manualPending;
    private CancellationTokenSource? _retestPending;
    private ApiIdentityContext? _owner;
    private string _network = "";
    private string? _automaticTransport;
    private DateTimeOffset? _attemptedRetest;
    private bool _mediaActive, _metered;
    private DateTimeOffset _notBefore;
    internal PlaybackConnectionService(PlaybackApi api, TimeProvider? clock = null)
    {
        _api = api;
        _clock = clock ?? TimeProvider.System;
        _api.ConnectionServerChanged += RetireChangedServer;
    }
    public PlaybackConnectionState? State { get; private set; }
    public PlaybackCapabilityV3? Capability { get; private set; }
    public bool IsMediaActive { get { lock (this) return _mediaActive; } }
    public void SetMediaActive(bool active)
    {
        lock (this)
        {
            _mediaActive = active;
            if (active)
            {
                _pending?.Cancel();
                _manualPending?.Cancel();
                _retestPending?.Cancel();
            }
        }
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
            _attemptedRetest = null;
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
        CancellationToken ct, CancellationTokenSource? scheduledRetest = null)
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
        try
        {
            var cap = await _api.GetConnectionCapabilityAsync(owner, pending.Token).ConfigureAwait(false);
            if (!cap.Features.Contains("connection_speed_v1") && !cap.Features.Contains("buffering_quality_v1")) { Install(owner, network, cap, null, pending.Token); return; }
            var state = await _api.GetConnectionAsync(owner, pending.Token).ConfigureAwait(false);
            var now = _clock.GetUtcNow();
            if (!Install(owner, network, cap, state, pending.Token, now: now)) return;
            if (!CanProbeAutomatically(cap) || !allowAutomatic || !AutomaticAllowed() || ProvesConnection(state, cap, now)) return;
            var retestAfter = ScheduledRetest(state);
            lock (this) { if (retestAfter != null && _attemptedRetest == retestAfter) return; }
            if (retestAfter == null)
                await Task.Delay(TimeSpan.FromSeconds(5), _clock, pending.Token).ConfigureAwait(false);
            if (!AutomaticAllowed() || !Current(owner, network)) return;
            await RunProbeAsync(owner, network, cap, false, transport, pending.Token, retestAfter).ConfigureAwait(false);
        }
        finally { lock(this) { if (ReferenceEquals(_pending, pending)) _pending = null; } pending.Dispose(); }
    }
    public async Task<PlaybackProbeResult> TestAsync(string network, bool metered, string transport, CancellationToken ct = default)
    {
        var owner = _api.CaptureConnectionOwner();
        CancellationTokenSource pending;
        lock(this)
        {
            if (_mediaActive) throw new InvalidOperationException("Stop playback before testing connection speed.");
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
        finally { lock(this) { if (ReferenceEquals(_manualPending, pending)) _manualPending = null; } pending.Dispose(); }
    }
    public async Task ResetAsync(CancellationToken ct = default)
    {
        var owner = _api.CaptureConnectionOwner();
        string network;
        lock (this)
        {
            network = _network;
            _retestPending?.Cancel();
        }
        var cap = await _api.GetConnectionCapabilityAsync(owner, ct).ConfigureAwait(false);
        if (!cap.Features.Contains("buffering_quality_v1")) throw new NotSupportedException("This server does not support learned connection limits.");
        await _api.ResetLearnedConnectionLimitAsync(owner, ct).ConfigureAwait(false);
        var state = await _api.GetConnectionAsync(owner, ct).ConfigureAwait(false);
        Install(owner, network, cap, state, ct);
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
    private static DateTimeOffset? ScheduledRetest(PlaybackConnectionState? state) =>
        state?.LearnedLimit != null ? state.RetestAfter : null;
    private static bool CanProbeAutomatically(PlaybackCapabilityV3 cap) =>
        cap.Features.Contains("connection_speed_v1") && cap.BandwidthProbeAutomatic != false;
    private void SetConnection(ApiIdentityContext owner, string network, bool metered)
    {
        if (_owner != owner || _network != network)
        {
            State = null;
            Capability = null;
            _automaticTransport = null;
            _attemptedRetest = null;
        }
        _owner = owner;
        _network = network;
        _metered = metered;
    }
    private bool Current(ApiIdentityContext owner, string network) { lock(this) return _owner == owner && _network == network && _api.IsCurrentConnectionOwner(owner); }
    private bool Install(ApiIdentityContext owner, string network, PlaybackCapabilityV3 cap, PlaybackConnectionState? state,
        CancellationToken ct, bool scheduleRetest = true, DateTimeOffset? now = null)
    {
        lock (this)
        {
            if (ct.IsCancellationRequested || !Current(owner, network)) return false;
            Capability = cap;
            State = state;
            if (scheduleRetest) ScheduleRetest(owner, network, cap, state, now ?? _clock.GetUtcNow());
            return true;
        }
    }
    private void ScheduleRetest(ApiIdentityContext owner, string network, PlaybackCapabilityV3 cap, PlaybackConnectionState? state,
        DateTimeOffset now)
    {
        _retestPending?.Cancel();
        if (_mediaActive || _metered || _automaticTransport is not { } transport || !CanProbeAutomatically(cap) ||
            ScheduledRetest(state) is not { } at || at == _attemptedRetest) return;
        var delay = at - now;
        if (delay <= TimeSpan.Zero) return;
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
    private bool AutomaticAllowed() { lock(this) return !_mediaActive && !_metered && _clock.GetUtcNow() >= _notBefore; }
    private async Task<PlaybackProbeResult> RunProbeAsync(ApiIdentityContext owner, string network, PlaybackCapabilityV3 cap,
        bool manual, string transport, CancellationToken ct, DateTimeOffset? retestAfter = null)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (this)
            {
                ct.ThrowIfCancellationRequested();
                if (_mediaActive || _metered || !Current(owner, network)) throw new OperationCanceledException("Connection changed or playback began.");
                if (!manual && (!AutomaticAllowed() || retestAfter != null && _attemptedRetest == retestAfter))
                    throw new OperationCanceledException("An automatic connection test is no longer due.");
                if (retestAfter != null) _attemptedRetest = retestAfter;
            }
            var result = await _api.MeasureConnectionAsync(owner, cap, manual, transport, ct).ConfigureAwait(false)
                ?? throw new IOException("The connection speed could not be measured.");
            if (!Current(owner, network)) throw new OperationCanceledException();
            try { await _api.ReportConnectionProbeAsync(owner, result, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { throw new ConnectionProbeNotSavedException(ex); }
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
        { lock(this) _notBefore = _clock.GetUtcNow().AddSeconds(ex.RetryAfterSeconds ?? 30); throw; }
        finally { _gate.Release(); }
    }
}

public sealed class ConnectionProbeNotSavedException(Exception inner) : IOException("The speed test result could not be saved.", inner);
