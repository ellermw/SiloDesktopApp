using System.Text.Json;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Core.Api;

public sealed partial class AdminUserResourcesApi
{
    /// <summary>
    /// Official <c>useChooseAlwaysOnForAdminUser</c>: a subtitle language and Always on for one profile on one device, both or
    /// neither. Only a server that definitely has no batch route gets two writes, the language first, so Always on is never
    /// stored without one. An unknown outcome is never followed by another write. <paramref name="stored"/> gets each row the
    /// server confirmed, so a page still shows the language when only the second of the two writes was refused.
    /// </summary>
    public async Task SetDeviceAlwaysOnSubtitlesAsync(MonitorAuthorityLease owner, string userId, string profileId, string deviceId,
        string language, bool supportsBatch, Action<JsonElement> stored, CancellationToken ct = default)
    {
        var requestedLanguage = SubtitleAutoSelect.ConcreteLanguageTag(language)
            ?? throw new ArgumentException("Choose a subtitle language.", nameof(language));
        _ = Segment(profileId); _ = Segment(deviceId, 128);
        (string Key, string Value)[] writes =
            [(DeviceSubtitleSettings.LanguageKey, language), (DeviceSubtitleSettings.ModeKey, DeviceSubtitleSettings.AlwaysOn)];
        var entries = writes.Select(write => new Dictionary<string, object?>
        {
            ["key"] = write.Key, ["scope"] = "profile_device", ["profile_id"] = profileId, ["device_id"] = deviceId, ["value"] = write.Value,
        }).ToArray();

        bool ConfirmsValue(JsonElement row, string key)
        {
            if (row.Member("value") is not { ValueKind: JsonValueKind.String } value) return false;
            var text = value.GetString();
            return key == DeviceSubtitleSettings.ModeKey ? text == DeviceSubtitleSettings.AlwaysOn
                : SubtitleAutoSelect.ConcreteLanguageTag(text) == requestedLanguage;
        }

        // The callback renders the page, so both paths resume on the caller's context.
        if (!supportsBatch)
        {
            foreach (var (key, value) in writes)
            {
                var row = await SetDeviceSettingAsync(owner, userId, profileId, deviceId, key, JsonSerializer.SerializeToElement(value), ct);
                if (!ConfirmsValue(row, key)) throw new AdminResourceOutcomeUnknownException();
                stored(row);
            }
            return;
        }

        var response = await SendAsync(owner, HttpMethod.Put, Users + "/" + NumericId(userId) + "/settings/values/batch",
            new Dictionary<string, object?> { ["entries"] = entries }, ct: ct);
        var items = response.Body.Member("items") is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray().ToArray() : [];
        var confirmed = writes.Select(write => items.FirstOrDefault(row => row.ValueKind == JsonValueKind.Object &&
            row.Text("key") == write.Key && AdminDevicePresentation.MatchesOverride(row, profileId, deviceId) && ConfirmsValue(row, write.Key))).ToArray();
        if (items.Length != writes.Length || confirmed.Any(row => row.ValueKind != JsonValueKind.Object))
            throw new AdminResourceOutcomeUnknownException();
        foreach (var row in confirmed) stored(row);
    }

}
