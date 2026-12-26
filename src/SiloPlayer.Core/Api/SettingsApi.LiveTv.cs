using SiloPlayer.Core.Services.LiveTv;

namespace SiloPlayer.Core.Api;

public sealed class LiveTvOverrideClearException(Exception cause)
    : Exception("The profile changed, but this device's override could not be cleared.", cause) { }

public partial class SettingsApi
{
    // Authority is comparison-only: it excludes reconnects but includes changes to the
    // account, profile (including its proof), device and permissions. Send only Request.
    public (ApiRequestContext Request, ApiRequestContext Authority) CaptureLiveTvContext()
        => client.CaptureTransportStableContext();

    // Both settings pages share this API, even across page lifetimes. Queue the entire
    // profile operation, not just its PUT, and let readers wait even if a write failed.
    private Task _liveTvWrites = Task.CompletedTask;

    private async Task RunLiveTvWriteAsync(Func<Task> write)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var previous = Interlocked.Exchange(ref _liveTvWrites, done.Task);
        try
        {
            await previous;
            await write();
        }
        finally { done.SetResult(); }
    }

    public async Task<ContractEffectiveSettingsResponse> ReadPlaybackSettingsAsync(ApiRequestContext context,
        IEnumerable<string> keys, UserDevice? device = null, CancellationToken ct = default)
    {
        var requested = keys.ToArray();
        Task<ContractEffectiveSettingsResponse> ReadAsync() => GetContractEffectiveSettingsAsync(
            context, requested, device?.DeviceId, device?.ProfileId, ct);
        if (!requested.Any(key => key is LiveTvSettings.BufferKey or LiveTvSettings.LogosKey)) return await ReadAsync();
        while (true)
        {
            var pending = Volatile.Read(ref _liveTvWrites);
            await pending.WaitAsync(ct);
            var response = await ReadAsync();
            // A write started during the GET. Its source may now be different.
            if (ReferenceEquals(pending, Volatile.Read(ref _liveTvWrites))) return response;
        }
    }

    public Task RunDeviceSettingWriteAsync(ApiRequestContext context, string? key, Func<Task> write)
    {
        // A null key clears all overrides for the device.
        if (key is not (null or LiveTvSettings.BufferKey or LiveTvSettings.LogosKey)) return write();
        return RunLiveTvWriteAsync(() =>
        {
            if (!IsCurrentContext(context)) throw new OperationCanceledException("The settings context changed.");
            return write();
        });
    }

    internal Task SaveLiveTvProfileAsync(ApiRequestContext context, string key, object? value,
        bool hasDeviceOverride, CancellationToken ct)
    {
        var (request, authority) = CaptureLiveTvContext();
        if (request != context) throw new OperationCanceledException("The settings context changed.", ct);
        ApiRequestContext CurrentRequest()
        {
            ct.ThrowIfCancellationRequested();
            var current = CaptureLiveTvContext();
            if (current.Authority != authority)
                throw new OperationCanceledException("The profile, device or permissions changed.", ct);
            return current.Request;
        }

        return RunLiveTvWriteAsync(async () =>
        {
            if (value == null) await ClearMissingSettingAsync(CurrentRequest(), key, "profile", ct);
            else await SetContractSettingValueAsync(CurrentRequest(), key, "profile", value, ct: ct);
            if (value != null && !hasDeviceOverride) return;
            try { await ClearMissingSettingAsync(CurrentRequest(), key, "profile_device", ct); }
            catch (Exception ex) { throw new LiveTvOverrideClearException(ex); }
        });
    }
}
