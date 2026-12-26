using System.Text.Json;
using SiloPlayer.Core.Api;

namespace SiloPlayer.Core.Services.Tv;

/// <summary>The profile's own settings the Live page reads.</summary>
/// <param name="ChosenZone">The zone the profile picked, or null while it follows this PC.</param>
/// <param name="LastChannelId">The channel this device watched last. The player writes it.</param>
public sealed record LivePageSettingsValues(string? ChosenZone, string? LastChannelId)
{
    public static readonly LivePageSettingsValues None = new(null, null);

    /// <summary>The zone the page shows its times in.</summary>
    public string Zone => ChosenZone ?? TvTimeZones.DeviceZone;
}

/// <summary>
/// <c>tv.timezone</c> (the profile's) and <c>tv.last_channel</c> (the profile's on this device), through the typed settings calls.
/// <c>tv.timezone</c> defaults to <c>UTC</c>, which no viewer chose: until the profile picks a zone this PC's reads better, and
/// the value's source tells the two apart.
/// </summary>
public sealed class LivePageSettings(SettingsApi settings, SiloApiClient client)
{
    public const string TimeZoneKey = "tv.timezone";
    public const string LastChannelKey = "tv.last_channel";

    public async Task<LivePageSettingsValues> GetAsync(CancellationToken ct = default)
    {
        var answer = await settings.GetContractEffectiveSettingsAsync(client.CaptureSettingsIdentityContext(), [TimeZoneKey, LastChannelKey], ct).ConfigureAwait(false);
        string? Value(string key) => answer.Settings.Find(entry => entry.Key == key) is { Source: not "default", Value: { ValueKind: JsonValueKind.String } value }
            && value.GetString() is { Length: > 0 } text ? text : null;
        var zone = Value(TimeZoneKey);
        return new(TvTimeZones.Find(zone) == null ? null : zone, Value(LastChannelKey));
    }

    /// <summary>Saves the zone for the profile, on all its devices; null goes back to following each device's own.</summary>
    public Task SaveZoneAsync(string? zone, CancellationToken ct = default)
    {
        var context = client.CaptureContext();
        return zone == null
            ? settings.DeleteContractSettingValueAsync(context, TimeZoneKey, "profile", ct: ct)
            : settings.SetContractSettingValueAsync(context, TimeZoneKey, "profile", zone, ct: ct);
    }

    /// <summary>The server keeps its own list of zones and refused this one. Nothing was saved.</summary>
    public static bool IsZoneRefused(Exception error) => error is ApiException { StatusCode: 400 or 422 };
}
