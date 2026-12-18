using SiloPlayer.Core.Api;

namespace SiloPlayer.Core.Services;

/// <summary>Coalesces invalidations of the settings for one playing file.</summary>
public sealed class PlaybackSettingsRefresh
{
    private readonly object _gate = new();
    private CancellationTokenSource? _pending;
    // Readers may hold a dependent settings lock; do not invert the registration lock order.
    public bool HasPendingRequest => Volatile.Read(ref _pending) is { IsCancellationRequested: false };

    public Task RequestAsync(string? changedProfile, SettingsIdentityContext owner, CancellationToken lifetime,
        Func<bool> isCurrent, Func<CancellationToken, Task<ContractEffectiveSettingsResponse>> read,
        Func<Action, CancellationToken, Task> dispatch, Action<ContractEffectiveSettingsResponse> apply,
        Action? onFailure = null, Action? onAccepted = null)
    {
        if ((changedProfile is not null && changedProfile != owner.Identity.ProfileId) ||
            lifetime.IsCancellationRequested || !isCurrent()) return Task.CompletedTask;

        CancellationTokenSource pending;
        lock (_gate)
        {
            if (!isCurrent()) return Task.CompletedTask;
            _pending?.Cancel();
            pending = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            _pending = pending;
            // Reserve dependent revisions in the same order as request ownership.
            onAccepted?.Invoke();
        }
        return RefreshAsync(pending, isCurrent, read, dispatch, apply, onFailure, lifetime);
    }

    public void Cancel()
    {
        lock (_gate)
        {
            var pending = _pending;
            _pending = null;
            pending?.Cancel();
        }
    }

    public static async Task<ContractEffectiveSettingsResponse> ReadAvailableAsync(string[] keys,
        Func<string[], Task<ContractEffectiveSettingsResponse>> read, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try { return await read(keys).ConfigureAwait(false); }
        catch (ApiException ex) when (ex.StatusCode == 422)
        {
            // A server can reject the whole batch when just one key is unknown.
            if (keys.Length <= 1) return new();
            var middle = keys.Length / 2;
            var results = await Task.WhenAll(ReadAvailableAsync(keys[..middle], read, ct),
                ReadAvailableAsync(keys[middle..], read, ct)).ConfigureAwait(false);
            return new()
            {
                Settings = [.. results[0].Settings, .. results[1].Settings],
                Revision = Math.Max(results[0].Revision, results[1].Revision)
            };
        }
    }

    private async Task RefreshAsync(CancellationTokenSource pending, Func<bool> isCurrent,
        Func<CancellationToken, Task<ContractEffectiveSettingsResponse>> read,
        Func<Action, CancellationToken, Task> dispatch, Action<ContractEffectiveSettingsResponse> apply,
        Action? onFailure, CancellationToken lifetime)
    {
        var token = pending.Token;
        var applied = false;
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(175), token).ConfigureAwait(false);
            if (!isCurrent()) return;
            pending.CancelAfter(TimeSpan.FromSeconds(5));
            var settings = await read(token).ConfigureAwait(false);
            await dispatch(() =>
            {
                lock (_gate)
                    if (ReferenceEquals(pending, _pending) && !token.IsCancellationRequested && isCurrent())
                    {
                        apply(settings);
                        applied = true;
                    }
            }, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (HttpRequestException) { }
        catch (ApiException) { }
        catch (System.Text.Json.JsonException) { }
        finally
        {
            bool failed;
            lock (_gate)
            {
                failed = !applied && ReferenceEquals(pending, _pending);
                if (ReferenceEquals(pending, _pending)) _pending = null;
                pending.Dispose();
            }
            if (failed && onFailure != null && !lifetime.IsCancellationRequested && isCurrent()) onFailure();
        }
    }
}
