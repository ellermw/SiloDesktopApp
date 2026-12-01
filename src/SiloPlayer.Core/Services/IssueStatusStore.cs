using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Issues;

namespace SiloPlayer.Core.Services;

/// <summary>
/// The one shared answer to "can this viewer report issues" (WebUI <c>useIssueStatus</c>): one status read per
/// account, profile, server and access grant, reused for five minutes, shared by concurrent callers and
/// revalidated with the server's ETag. The report dialog asks with <see cref="GetFreshAsync"/>.
/// <para>
/// A sign-out, account, profile, server or access change retires the stored answer (WebUI removes the
/// <c>issues</c> queries on a profile change): <see cref="Current"/> is null until the new viewer's status is
/// read, so reporting is off until then. A failed read keeps the last answer for the same viewer, as the
/// WebUI keeps a query's data, and throws to the caller. A server without the issues API answers
/// <see cref="IssueFeatureStatus.Unsupported"/> (reporting off), not an error.
/// </para>
/// <para><see cref="Changed"/> is raised on the raising thread whenever <see cref="Current"/> changes; handlers marshal.</para>
/// </summary>
public sealed class IssueStatusStore : IDisposable
{
    /// <summary>How long one read answers for (WebUI <c>staleTime: 5 * 60_000</c>).</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(30);
    private const int MaxAttempts = 3;

    private readonly IssuesApi _api;
    private readonly SiloApiClient _client;
    private readonly AuthService? _auth;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    private Snapshot? _snapshot;
    private Flight? _flight;
    private bool _disposed;

    private sealed record Owner(ApiIdentityContext Identity, long AccessGeneration);
    private sealed record Snapshot(Owner Owner, IssueFeatureStatus Value, string? ETag, long ReadAt);
    private sealed class Flight(Owner owner)
    {
        public Owner Owner { get; } = owner;
        public CancellationTokenSource Cancellation { get; } = new(ReadTimeout);
        public TaskCompletionSource<IssueFeatureStatus> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public IssueStatusStore(IssuesApi api, SiloApiClient client, AuthService? auth = null, TimeProvider? clock = null)
    {
        _api = api;
        _client = client;
        _auth = auth;
        _clock = clock ?? TimeProvider.System;
        _client.ContextInvalidated += Reevaluate;
        if (_auth != null)
        {
            _auth.UserChanged += Reevaluate;
            _auth.ProfileChanged += Reevaluate;
            _auth.LoggedOut += Reevaluate;
        }
    }

    /// <summary>Raised when <see cref="Current"/> changes: a new answer, or the viewer changed.</summary>
    public event Action? Changed;

    /// <summary>The current viewer's last known status, or null while it is unknown.</summary>
    public IssueFeatureStatus? Current
    {
        get
        {
            lock (_gate) return _snapshot is { } snapshot && IsCurrent(snapshot.Owner) ? snapshot.Value.Copy() : null;
        }
    }

    /// <summary>WebUI <c>canReportIssues</c> on the last known status; false while it is unknown.</summary>
    public bool CanReport => Current?.CanReport == true;

    /// <summary>The status, read again only when the stored answer is older than <see cref="StaleAfter"/>.</summary>
    public Task<IssueFeatureStatus> GetAsync(CancellationToken ct = default) => GetAsync(fresh: false, ct);

    /// <summary>The status as the server answers now (the report dialog). Joins a read already under way.</summary>
    public Task<IssueFeatureStatus> GetFreshAsync(CancellationToken ct = default) => GetAsync(fresh: true, ct);

    /// <summary>Forgets the stored answer so the next read asks the server, and raises <see cref="Changed"/> if one was known.</summary>
    public void Reset()
    {
        bool had;
        Flight? flight;
        lock (_gate)
        {
            had = _snapshot != null;
            _snapshot = null;
            flight = _flight;
            _flight = null;
        }
        if (flight != null) Cancel(flight);
        if (had) Changed?.Invoke();
    }

    private async Task<IssueFeatureStatus> GetAsync(bool fresh, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Flight flight;
        Flight? superseded = null;
        var start = false;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var owner = CaptureOwner();
            if (!fresh && _snapshot is { } snapshot && snapshot.Owner == owner && _clock.GetElapsedTime(snapshot.ReadAt) < StaleAfter)
                return snapshot.Value.Copy();
            if (_flight is { } pending && pending.Owner == owner && !pending.Result.Task.IsCompleted) flight = pending;
            else
            {
                superseded = _flight;
                _flight = flight = new(owner);
                start = true;
            }
        }
        if (superseded != null) Cancel(superseded);
        if (start) _ = ReadAsync(flight);
        var status = await flight.Result.Task.WaitAsync(ct).ConfigureAwait(false);
        if (!IsCurrent(flight.Owner)) throw new OperationCanceledException("Issue viewer changed.", ct);
        return status.Copy();
    }

    private async Task ReadAsync(Flight flight)
    {
        var token = flight.Cancellation.Token;
        var raise = false;
        try
        {
            IssueFeatureStatus? result = null;
            for (var attempt = 1; result == null; attempt++)
            {
                token.ThrowIfCancellationRequested();
                var context = _client.CaptureContext();
                if (!IsCurrent(flight.Owner)) throw new OperationCanceledException("Issue viewer changed.", token);
                Snapshot? held;
                lock (_gate) held = _snapshot is { } snapshot && snapshot.Owner == flight.Owner ? snapshot : null;
                try
                {
                    var read = await _api.GetStatusAsync(context, held?.ETag, token).ConfigureAwait(false);
                    // A 304 confirms the copy this read named; one without a validator sent is a broken answer.
                    if (read.NotModified) result = held?.Value ?? throw new InvalidDataException("Not modified without a held status.");
                    else result = read.Value!;
                    lock (_gate)
                    {
                        if (!ReferenceEquals(_flight, flight) || !IsCurrent(flight.Owner))
                            throw new OperationCanceledException("Issue viewer changed.", token);
                        var previous = _snapshot is { } old && old.Owner == flight.Owner ? old.Value : null;
                        raise = previous == null || !previous.SameAs(result);
                        _snapshot = new(flight.Owner, result, read.NotModified ? held!.ETag : read.ETag, _clock.GetTimestamp());
                    }
                }
                catch (OperationCanceledException) when (attempt < MaxAttempts && !token.IsCancellationRequested && IsCurrent(flight.Owner))
                {
                    // Transport catch-up retired the request, not the viewer: ask again under the new request context.
                    result = null;
                }
            }
            if (raise) Changed?.Invoke();
            flight.Result.TrySetResult(result!);
        }
        catch (OperationCanceledException error) { flight.Result.TrySetCanceled(error.CancellationToken); }
        catch (Exception error)
        {
            flight.Result.TrySetException(error);
            _ = flight.Result.Task.Exception;
        }
        finally
        {
            lock (_gate) { if (ReferenceEquals(_flight, flight)) _flight = null; }
            flight.Cancellation.Dispose();
        }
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
            if (_flight is { } flight && !IsCurrent(flight.Owner))
            {
                stale = flight;
                _flight = null;
            }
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
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _client.ContextInvalidated -= Reevaluate;
        if (_auth != null)
        {
            _auth.UserChanged -= Reevaluate;
            _auth.ProfileChanged -= Reevaluate;
            _auth.LoggedOut -= Reevaluate;
        }
        Reset();
    }
}
