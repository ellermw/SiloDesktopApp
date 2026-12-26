using System.Text.Json;
using SiloPlayer.Core.Api;

namespace SiloPlayer.Core.Services.Tv;

/// <summary>The profile's own settings the Live page reads.</summary>
/// <param name="ChosenZone">The zone the profile picked, or null while it follows this PC.</param>
/// <param name="LastChannelId">The channel this device watched last. The player writes it.</param>
public sealed record LivePageSettingsValues(string? ChosenZone, string? LastChannelId)
{
    public static readonly LivePageSettingsValues None = new(null, null);

    // A stored zone this PC cannot display is not the same as following the device.
    public string? UnsupportedZone { get; init; }
    public bool ZoneKnown { get; init; } = true;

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

    // The host's prefetch and every page share one cache. Reads are ordered by start,
    // writes by successful completion. A zone write says nothing about the last channel.
    private readonly object _gate = new();
    private (ApiIdentityContext Owner, LivePageSettingsValues Values)? _known;
    private long _version, _lastRead, _lastSave;

    public LivePageSettingsValues? Known
    {
        get { lock (_gate) return _known is { } held && client.IsCurrentIdentityContext(held.Owner) ? held.Values : null; }
    }

    public async Task<LivePageSettingsValues> GetAsync(CancellationToken ct = default)
    {
        var context = client.CaptureSettingsIdentityContext();
        var owner = context.Identity;
        long version;
        lock (_gate) version = ++_version;
        var answer = await settings.GetContractEffectiveSettingsAsync(context, [TimeZoneKey, LastChannelKey], ct).ConfigureAwait(false);
        string? Value(string key) => answer.Settings.Find(entry => entry.Key == key) is { Source: not "default", Value: { ValueKind: JsonValueKind.String } value }
            && value.GetString() is { Length: > 0 } text ? text : null;
        var zone = Value(TimeZoneKey);
        var supported = TvTimeZones.Find(zone) != null;
        var values = new LivePageSettingsValues(supported ? zone : null, Value(LastChannelKey))
        {
            UnsupportedZone = supported ? null : zone,
            ZoneKnown = zone != null || answer.Settings.Exists(entry => entry.Key == TimeZoneKey && entry.Source == "default"),
        };
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            if (client.CaptureSettingsIdentityContext() != context) throw new OperationCanceledException("Live viewer changed.", ct);
            if (_known is { } held && held.Owner == owner)
            {
                if (version < _lastRead) return held.Values;
                if (version < _lastSave) values = held.Values with { LastChannelId = values.LastChannelId };
            }
            _lastRead = version;
            _known = (owner, values);
            return values;
        }
    }

    /// <summary>Saves the zone for the profile, on all its devices; null goes back to following each device's own.</summary>
    public async Task SaveZoneAsync(string? zone, CancellationToken ct = default)
    {
        var owner = client.CaptureIdentityContext();
        var context = client.CaptureContext();
        if (!client.IsCurrentIdentityContext(owner)) throw new OperationCanceledException("Live viewer changed.", ct);
        if (zone == null)
        {
            try { await settings.DeleteContractSettingValueAsync(context, TimeZoneKey, "profile", ct: ct).ConfigureAwait(false); }
            catch (ApiException error) when (error.StatusCode == 404) { /* The profile already follows the device. */ }
        }
        else await settings.SetContractSettingValueAsync(context, TimeZoneKey, "profile", zone, ct: ct).ConfigureAwait(false);
        lock (_gate)
        {
            if (!client.IsCurrentIdentityContext(owner)) throw new OperationCanceledException("Live viewer changed.", ct);
            _lastSave = ++_version;
            var last = _known is { } held && held.Owner == owner ? held.Values.LastChannelId : null;
            _known = (owner, new LivePageSettingsValues(zone, last));
        }
    }

    /// <summary>The server keeps its own list of zones and refused this one. Nothing was saved.</summary>
    public static bool IsZoneRefused(Exception error) => error is ApiException { StatusCode: 400 or 422 };
}
