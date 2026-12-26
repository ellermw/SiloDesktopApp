using System.Text.Json;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Core.Api;

public partial class SettingsApi
{
    // Both settings surfaces share this API. A reopened picker must not race
    // the second half of a previous choice, even across page lifetimes.
    private TaskCompletionSource? _savingNextUp;
    public Task PendingNextUpSave => Volatile.Read(ref _savingNextUp)?.Task ?? Task.CompletedTask;

    public async Task SaveNextUpChoiceAsync(SettingsRequestContext owner, bool supportsOff, string? choice,
        IReadOnlySet<string> deviceOverrides, UserDevice? device = null, CancellationToken ct = default)
    {
        var reset = choice is null;
        var off = choice == NextUpPromptTiming.Off;
        int seconds = 0;
        if ((reset && device is null) || (off && !supportsOff) ||
            (!reset && !off && (!int.TryParse(choice, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out seconds) || !NextUpPromptTiming.Choices.Contains(seconds))))
            throw new ArgumentOutOfRangeException(nameof(choice));
        var identity = CaptureSettingsIdentityContext();
        var identityContext = client.CaptureIdentityContext();
        if (!IsCurrentSettingsContext(owner)) throw new OperationCanceledException("The active profile or device changed.", ct);
        ApiRequestContext CurrentRequest()
        {
            ct.ThrowIfCancellationRequested();
            // Reconnect catch-up advances request generations between writes.
            // Only the original account, profile and device may continue.
            var current = CaptureSettingsContext(identity);
            if (current == null || current.Value.Request.AccessGeneration != owner.Request.AccessGeneration)
                throw new OperationCanceledException("The active profile, device or permissions changed.", ct);
            return current.Value.Request;
        }
        ct.ThrowIfCancellationRequested();
        var saving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Interlocked.CompareExchange(ref _savingNextUp, saving, null) != null)
            throw new InvalidOperationException("A Show Next Up choice is already saving.");
        var changed = false;
        try
        {
            // Store or reset the time before lifting Off. Turning it off alone
            // preserves the previous time, including a time set on this device.
            var writes = new List<(string Key, bool Clear, object? Value)>();
            foreach (var key in NextUpPromptTiming.Keys(supportsOff))
            {
                if (off && key == NextUpPromptTiming.SettingKey) continue;
                if (!reset) writes.Add((key, false, key == NextUpPromptTiming.EnabledKey ? (object)!off : seconds));
                if ((reset || device is null) && deviceOverrides.Contains(key)) writes.Add((key, true, null));
            }
            var saved = false;
            if (writes.Count > 1 && _batchedWrites == identityContext)
            {
                // One transaction: a failure leaves Off and the time as they were.
                var request = CurrentRequest();
                var entries = writes.Select(write =>
                {
                    var entry = new Dictionary<string, object?>
                    {
                        ["key"] = write.Key,
                        ["scope"] = write.Clear || device is not null ? "profile_device" : "profile",
                        ["profile_id"] = device is null || string.IsNullOrWhiteSpace(device.ProfileId) ? request.ProfileId : device.ProfileId,
                    };
                    var deviceId = device?.DeviceId ?? (write.Clear ? owner.DeviceId : null);
                    if (!string.IsNullOrWhiteSpace(deviceId)) entry["device_id"] = deviceId;
                    if (write.Clear) entry["delete"] = true; else entry["value"] = write.Value;
                    return entry;
                }).ToArray();
                try
                {
                    await client.SendRequestAsync<JsonElement>(request, HttpMethod.Put, "/api/v2/settings/values/batch",
                        new Dictionary<string, object?> { ["entries"] = entries }, ct);
                    changed = saved = true;
                }
                catch (ApiException ex) when (ex.StatusCode is 404 or 405 or 501) { }
            }
            foreach (var (key, clear, value) in saved ? [] : writes)
            {
                if (!clear)
                {
                    await SetContractSettingValueAsync(CurrentRequest(), key, device is null ? "profile" : "profile_device",
                        value, device?.DeviceId, device?.ProfileId, ct);
                    changed = true;
                }
                else
                {
                    try
                    {
                        await DeleteContractSettingValueAsync(CurrentRequest(), key, "profile_device",
                            device?.DeviceId ?? owner.DeviceId, device?.ProfileId, ct);
                        changed = true;
                    }
                    catch (ApiException ex) when (ex.StatusCode == 404) { }
                }
            }
        }
        finally
        {
            Volatile.Write(ref _savingNextUp, null);
            saving.TrySetResult();
            if (changed && IsCurrentSettingsIdentityContext(identity) && (device is null || device.IsCurrentDevice &&
                (string.IsNullOrEmpty(device.ProfileId) || device.ProfileId == owner.Request.ProfileId)))
                NotifyLocalizedSettingChanged(NextUpPromptTiming.SettingKey);
        }
    }
}
