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
        void RequireOwner()
        {
            ct.ThrowIfCancellationRequested();
            if (!IsCurrentSettingsContext(owner)) throw new OperationCanceledException("The active profile or device changed.", ct);
        }
        RequireOwner();
        var saving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Interlocked.CompareExchange(ref _savingNextUp, saving, null) != null)
            throw new InvalidOperationException("A Show Next Up choice is already saving.");
        var changed = false;
        try
        {
            // Store or reset the time before lifting Off. Turning it off alone
            // preserves the previous time, including a time set on this device.
            foreach (var key in NextUpPromptTiming.Keys(supportsOff))
            {
                if (off && key == NextUpPromptTiming.SettingKey) continue;
                if (!reset)
                {
                    RequireOwner();
                    object value = key == NextUpPromptTiming.EnabledKey ? !off : seconds;
                    await SetContractSettingValueAsync(owner.Request, key, device is null ? "profile" : "profile_device",
                        value, device?.DeviceId, device?.ProfileId, ct);
                    changed = true;
                }
                if ((reset || device is null) && deviceOverrides.Contains(key))
                {
                    RequireOwner();
                    try
                    {
                        await DeleteContractSettingValueAsync(owner.Request, key, "profile_device",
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
            if (changed && IsCurrentSettingsContext(owner) && (device is null || device.IsCurrentDevice &&
                (string.IsNullOrEmpty(device.ProfileId) || device.ProfileId == owner.Request.ProfileId)))
                NotifyLocalizedSettingChanged(NextUpPromptTiming.SettingKey);
        }
    }
}
