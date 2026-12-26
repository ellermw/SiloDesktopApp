using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.LiveTv;

namespace SiloPlayer.Core.Services.LiveTv;

/// <summary>
/// What Settings offers a profile that has Live TV, as the WebUI's <c>LiveBufferSetting.tsx</c>, <c>OnScreenLogosSetting.tsx</c>
/// and <c>DeviceSettings.tsx</c> decide it. A server without the TV routes or the settings offers nothing.
/// </summary>
public static class LiveTvSettings
{
    /// <summary>Extra seconds a live channel starts behind live. The server applies it; no client computes anything from it.</summary>
    public const string BufferKey = "tv.live_buffer_seconds";

    /// <summary>Whether the player draws a channel's logo over the picture.</summary>
    public const string LogosKey = "tv.on_screen_logos";

    /// <summary>The settings manifest revision that has the TV keys.</summary>
    private const int Revision = 39;

    /// <summary>Live TV is on and this profile may use it.</summary>
    public static bool Available(TvPlayCapabilities? tv) => tv is { State: "available", Allowed: true };

    /// <summary>The extra buffer the server gives a profile that chose none; null where there is no buffer to choose.</summary>
    public static int? ServerBuffer(TvPlayCapabilities? tv)
        => tv is { Allowed: true, LiveBufferDefaultSeconds: { } seconds } && tv.SupportedModes?.Contains("live") == true
            ? (int)Math.Round(seconds) : null;

    public static bool LogosSupported(SettingsContractCapabilities? contract)
        => contract is { ApiVersion: 1, Revision: >= Revision, SupportsBatchedEffective: true };

    /// <summary>The amounts to choose from, with a stored one this build does not offer kept among them.</summary>
    public static IReadOnlyList<int> BufferChoices(int? stored)
    {
        int[] offered = [0, 5, 10];
        return stored is { } own && !offered.Contains(own) ? offered.Append(own).Order().ToArray() : offered;
    }

    /// <summary>The amount the profile (or this device) chose; null while it takes the server's.</summary>
    public static int? OwnBuffer(ContractEffectiveSettingEntry? entry)
        => entry is { Source: not "default", Value.ValueKind: JsonValueKind.Number } && entry.Value.TryGetInt32(out var seconds)
            ? seconds : null;

    /// <summary>Logos are on unless the setting says otherwise.</summary>
    public static bool LogosShown(ContractEffectiveSettingEntry? entry) => entry is not { Value.ValueKind: JsonValueKind.False };

    public static string BufferLabel(int seconds) => seconds > 0
        ? AppStrings.Get("settings.liveBuffer.extra", new Dictionary<string, object?> { ["seconds"] = seconds },
            seconds == 1 ? "1 second extra" : $"{seconds} seconds extra")
        : AppStrings.Get("settings.liveBuffer.automatic", fallback: "Automatic");

    public static string ServerDefaultLabel(int serverSeconds)
    {
        var value = BufferLabel(serverSeconds);
        return AppStrings.Get("settings.liveBuffer.serverDefault", new Dictionary<string, object?> { ["value"] = value },
            $"Server default ({value})");
    }

    /// <summary>A device's page leaves out the TV settings this profile has no use for.</summary>
    public static IReadOnlyList<DeviceSettingDefinition> DeviceSettings(IReadOnlyList<DeviceSettingDefinition> definitions, TvPlayCapabilities? tv)
        => definitions.Where(definition => definition.Key switch
        {
            BufferKey => ServerBuffer(tv) != null,
            LogosKey => Available(tv),
            _ => true,
        }).ToArray();

    /// <summary>Saves the profile's amount; null takes the server's default again. Either way no override of this device stays in front of it.</summary>
    public static Task SaveBufferAsync(SettingsApi api, ApiRequestContext context, int? seconds, bool hasDeviceOverride, CancellationToken ct = default)
        => seconds is { } chosen
            ? api.SaveProfileDefaultAsync(context, BufferKey, chosen, hasDeviceOverride, ct)
            : api.ResetProfileDefaultAsync(context, BufferKey, ct);

    public static Task SaveLogosAsync(SettingsApi api, ApiRequestContext context, bool shown, bool hasDeviceOverride, CancellationToken ct = default)
        => api.SaveProfileDefaultAsync(context, LogosKey, shown, hasDeviceOverride, ct);
}
