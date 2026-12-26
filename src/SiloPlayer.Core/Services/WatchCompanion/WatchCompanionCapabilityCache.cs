using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Playback;

namespace SiloPlayer.Core.Services.WatchCompanion;

/// <summary>
/// The server's Watch Companion capability, kept for a minute like the WebUI's and never polled. Everyone who asks at once shares
/// one request. A server without the document is remembered for the same minute, so a play costs it at most one request.
/// </summary>
public sealed class WatchCompanionCapabilityCache(IWatchCompanionApi api, TimeProvider? clock = null)
{
    public static readonly TimeSpan FreshFor = TimeSpan.FromMinutes(1);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly object _gate = new();
    private (ApiIdentityContext Owner, WatchCompanionCapability Value, DateTimeOffset ReadAt)? _held;
    private (ApiIdentityContext Owner, Task<WatchCompanionCapability> Request)? _pending;

    public async Task<WatchCompanionCapability> GetAsync(ApiIdentityContext owner, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        TaskCompletionSource<WatchCompanionCapability>? mine = null;
        Task<WatchCompanionCapability> request;
        lock (_gate)
        {
            if (_held is { } held && held.Owner == owner && _clock.GetUtcNow() - held.ReadAt < FreshFor) return held.Value;
            if (_pending is { } pending && pending.Owner == owner) request = pending.Request;
            else
            {
                mine = new();
                request = mine.Task;
                _pending = (owner, request);
            }
        }
        if (mine != null) _ = ReadAsync(owner, mine);
        return await request.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Drops the answer, for a change that can alter it (a saved AI setting). A read under way is not kept either.</summary>
    public void Invalidate()
    {
        lock (_gate)
        {
            _held = null;
            _pending = null;
        }
    }

    private async Task ReadAsync(ApiIdentityContext owner, TaskCompletionSource<WatchCompanionCapability> result)
    {
        WatchCompanionCapability? value = null;
        Exception? error = null;
        for (var failures = 0; ; failures++)
        {
            try
            {
                value = await api.GetCapabilityAsync(owner, CancellationToken.None).ConfigureAwait(false);
                break;
            }
            catch (Exception ex) { error = ex; }
            if (failures >= 1 || !WatchCompanionErrors.IsTransient(error)) break;
            await Task.Delay(WatchCompanionErrors.RetryDelay(error, failures), _clock).ConfigureAwait(false);
        }
        lock (_gate)
        {
            if (_pending is { } pending && ReferenceEquals(pending.Request, result.Task))
            {
                _pending = null;
                if (value != null) _held = (owner, value, _clock.GetUtcNow());
            }
        }
        if (value != null) result.TrySetResult(value);
        else
        {
            result.TrySetException(error ?? new InvalidDataException("Empty Watch Companion capability."));
            _ = result.Task.Exception; // Every caller may have left; the failure is still observed.
        }
    }
}
