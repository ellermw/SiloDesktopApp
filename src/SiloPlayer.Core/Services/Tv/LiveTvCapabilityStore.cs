using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Tv;

namespace SiloPlayer.Core.Services.Tv;

/// <summary>
/// The one shared answer to "does this profile have live TV" (WebUI <c>useLiveTVAvailable</c>), kept the way
/// <see cref="IssueStatusStore"/> keeps its own: one read per account, profile, server and access grant, reused for
/// five minutes, shared by concurrent callers and revalidated with the server's ETag. <see cref="IsAvailable"/> is
/// false until the server says so, so nothing that depends on it shows early and then goes. A failed read keeps the
/// last answer for the same viewer. A server without live TV answers as unsupported, not as an error.
/// <para><see cref="Changed"/> is raised on the raising thread whenever <see cref="Current"/> changes; handlers marshal.</para>
/// </summary>
public sealed class LiveTvCapabilityStore : IDisposable
{
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(30);
    private const int MaxAttempts = 3;

    private readonly TvApi _api;
    private readonly SiloApiClient _client;
    private readonly AuthService? _auth;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private Snapshot? _snapshot;
    private Flight? _flight;
    private bool _disposed;

    private sealed record Owner(ApiIdentityContext Identity, long AccessGeneration);
    private sealed record Snapshot(Owner Owner, TvCapabilities Value, string? ETag, long ReadAt);
    private sealed class Flight(Owner owner, TimeProvider time)
    {
        public Owner Owner { get; } = owner;
        /// <summary>The server said something changed while this read was out: another one follows it.</summary>
        public bool Again { get; set; }
        public CancellationTokenSource Cancellation { get; } = new(ReadTimeout, time);
        public TaskCompletionSource<TvCapabilities> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public LiveTvCapabilityStore(TvApi api, SiloApiClient client, AuthService? auth = null, TimeProvider? time = null)
    {
        _api = api;
        _client = client;
        _auth = auth;
        _time = time ?? TimeProvider.System;
        _client.ContextInvalidated += Reevaluate;
        if (_auth == null) return;
        _auth.UserChanged += Reevaluate;
        _auth.ProfileChanged += Reevaluate;
        _auth.LoggedOut += Reevaluate;
    }

    public event Action? Changed;

    /// <summary>The current viewer's last known answer, or null while it is unknown.</summary>
    public TvCapabilities? Current
    {
        get { lock (_gate) return _snapshot is { } snapshot && IsCurrent(snapshot.Owner) ? snapshot.Value : null; }
    }

    public bool IsAvailable => Current?.IsAvailable == true;

    /// <summary>The answer, read again only when the stored one is older than <see cref="StaleAfter"/>.</summary>
    public Task<TvCapabilities> GetAsync(CancellationToken ct = default) => GetAsync(fresh: false, ct);

    /// <summary>The answer as the server gives it now (a retry). Joins a read already under way.</summary>
    public Task<TvCapabilities> GetFreshAsync(CancellationToken ct = default) => GetAsync(fresh: true, ct);

    /// <summary>
    /// Asks again in the background: an event, or a read that said TV is off. A read already out may have been answered
    /// before that, so one more follows it. A failure leaves the last answer; the next caller asks again.
    /// </summary>
    public void Refresh()
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (_flight is { } pending && IsCurrent(pending.Owner))
            {
                pending.Again = true;
                return;
            }
        }
        _ = GetFreshAsync().ContinueWith(static task => _ = task.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private async Task<TvCapabilities> GetAsync(bool fresh, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Flight flight;
        Flight? superseded = null;
        var start = false;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var owner = CaptureOwner();
            if (!fresh && _snapshot is { } snapshot && snapshot.Owner == owner && _time.GetElapsedTime(snapshot.ReadAt) < StaleAfter)
                return snapshot.Value;
            if (_flight is { } pending && pending.Owner == owner) flight = pending;
            else
            {
                superseded = _flight;
                _flight = flight = new(owner, _time);
                start = true;
            }
        }
        if (superseded != null) Cancel(superseded);
        if (start) _ = ReadAsync(flight);
        var answer = await flight.Result.Task.WaitAsync(ct).ConfigureAwait(false);
        if (!IsCurrent(flight.Owner)) throw new OperationCanceledException("Live viewer changed.", ct);
        return answer;
    }

    private async Task ReadAsync(Flight flight)
    {
        var token = flight.Cancellation.Token;
        TvCapabilities? answer = null, last = null;
        Exception? failure = null;
        var changed = false;
        try
        {
            for (var attempt = 1; answer == null; attempt++)
            {
                token.ThrowIfCancellationRequested();
                var context = _client.CaptureContext();
                if (!IsCurrent(flight.Owner)) throw new OperationCanceledException("Live viewer changed.", token);
                Snapshot? held;
                lock (_gate) held = _snapshot is { } snapshot && snapshot.Owner == flight.Owner ? snapshot : null;
                try
                {
                    var read = await _api.GetCapabilitiesAsync(context, held?.ETag, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    // A 304 confirms the copy this read named; one without a validator sent is a broken answer.
                    var value = read.NotModified ? held?.Value ?? throw new InvalidDataException("Not modified without a held answer.") : read.Value!;
                    lock (_gate)
                    {
                        if (!ReferenceEquals(_flight, flight) || !IsCurrent(flight.Owner))
                            throw new OperationCanceledException("Live viewer changed.", token);
                        changed |= _snapshot is not { } old || old.Owner != flight.Owner || old.Value != value;
                        _snapshot = new(flight.Owner, value, read.NotModified ? held!.ETag : read.ETag, _time.GetTimestamp());
                        last = value;
                        if (flight.Again) { flight.Again = false; attempt = 0; continue; }
                        answer = value;
                        _flight = null;
                    }
                }
                catch (OperationCanceledException) when (attempt < MaxAttempts && !token.IsCancellationRequested && IsCurrent(flight.Owner))
                {
                    // Transport catch-up retired the request, not the viewer: ask again under the new request context.
                }
            }
        }
        catch (Exception error) { failure = error; }
        lock (_gate)
        {
            if (ReferenceEquals(_flight, flight))
            {
                _flight = null;
                if (failure is OperationCanceledException && IsCurrent(flight.Owner) &&
                    (token.IsCancellationRequested || TvProblems.IsTransient(failure)))
                    failure = new TimeoutException("Live TV capability read timed out.", failure);
            }
        }
        if (changed) Changed?.Invoke();
        if (failure is OperationCanceledException) flight.Result.TrySetCanceled();
        else if (failure != null && (last == null || failure is TimeoutException))
        {
            flight.Result.TrySetException(failure);
            _ = flight.Result.Task.Exception;
        }
        else flight.Result.TrySetResult(last!);
        flight.Cancellation.Dispose();
    }

    /// <summary>Drops the answer and any read of a viewer that is no longer current.</summary>
    private void Reevaluate()
    {
        bool dropped;
        Flight? stale = null;
        lock (_gate)
        {
            dropped = _snapshot is { } snapshot && !IsCurrent(snapshot.Owner);
            if (dropped) _snapshot = null;
            if (_flight is { } flight && !IsCurrent(flight.Owner)) { stale = flight; _flight = null; }
        }
        if (stale != null) Cancel(stale);
        if (dropped) Changed?.Invoke();
    }

    private Owner CaptureOwner() => new(_client.CaptureIdentityContext(), _client.CaptureContext().AccessGeneration);

    private bool IsCurrent(Owner owner) => CaptureOwner() == owner;

    private static void Cancel(Flight flight)
    {
        try { flight.Cancellation.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        Flight? flight;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _snapshot = null;
            flight = _flight;
            _flight = null;
        }
        _client.ContextInvalidated -= Reevaluate;
        if (_auth != null)
        {
            _auth.UserChanged -= Reevaluate;
            _auth.ProfileChanged -= Reevaluate;
            _auth.LoggedOut -= Reevaluate;
        }
        if (flight != null) Cancel(flight);
    }
}
