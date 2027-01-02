using SiloPlayer.Core.Services;

namespace SiloPlayer.Core.Api;

public partial class SettingsApi
{
    /// <summary>
    /// Saves a subtitle language and Always on as one device's own choices. A server with batched writes stores both or
    /// neither. An older one takes the language first, so Always on is never stored without a language.
    /// </summary>
    public async Task SaveDeviceAlwaysOnSubtitlesAsync(ApiRequestContext context, UserDevice device, string language,
        CancellationToken ct = default)
    {
        if (!MediaLanguageCatalog.IsLanguageTag(language)) throw new ArgumentException("Choose a subtitle language.", nameof(language));
        if (string.IsNullOrWhiteSpace(device.DeviceId)) throw new ArgumentException("A device is required.", nameof(device));
        ThrowIfChanged();
        var profileId = string.IsNullOrWhiteSpace(device.ProfileId) ? context.ProfileId : device.ProfileId;
        (string Key, string Value)[] writes =
            [(DeviceSubtitleSettings.LanguageKey, language), (DeviceSubtitleSettings.ModeKey, DeviceSubtitleSettings.AlwaysOn)];

        if (SupportsBatchedWrites(client.CaptureIdentityContext()))
        {
            var entries = writes.Select(write => new Dictionary<string, object?>
            {
                ["key"] = write.Key,
                ["scope"] = "profile_device",
                ["profile_id"] = profileId,
                ["device_id"] = device.DeviceId,
                ["value"] = write.Value,
            }).ToArray();
            try
            {
                await client.SendNoContentRequestAsync(context, HttpMethod.Put, "/api/v2/settings/values/batch",
                    new Dictionary<string, object?> { ["entries"] = entries }, ct);
                return;
            }
            // The route is missing or cannot be atomic, so nothing was stored.
            catch (ApiException ex) when (ex.StatusCode is 404 or 405 or 501) { }
        }

        foreach (var (key, value) in writes)
        {
            ThrowIfChanged();
            await SetContractSettingValueAsync(context, key, "profile_device", value, device.DeviceId, profileId, ct);
        }

        void ThrowIfChanged()
        {
            ct.ThrowIfCancellationRequested();
            if (!IsCurrentContext(context)) throw new OperationCanceledException("The settings context changed.", ct);
        }
    }
}
