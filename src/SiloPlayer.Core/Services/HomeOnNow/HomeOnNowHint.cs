using SiloPlayer.Core.Models;

namespace SiloPlayer.Core.Services.HomeOnNow;

/// <summary>Where an On Now row that had cards stood on Home.</summary>
public sealed class HomeOnNowPlace
{
    public string Id { get; set; } = "";
    public string? After { get; set; }
}

/// <summary>
/// The On Now rows that had cards the last time a profile's Home loaded on this PC, so Home holds their places from the
/// first frame and nothing below moves when they arrive (official <c>homeOnNowHint</c>). Per server and profile.
/// </summary>
public static class HomeOnNowHint
{
    private const int MaximumRemembered = 100;

    public static IReadOnlyList<HomeOnNowPlace> Get(AppSettings settings, string? serverUrl, string? profileId)
        => Key(serverUrl, profileId) is { } key && settings.HomeOnNowPlaces.TryGetValue(key, out var places)
            ? places.Where(place => place is { Id.Length: > 0 }).ToList() : [];

    /// <summary>Records the rows to hold, in page order. True when the settings changed and need saving.</summary>
    public static bool Set(AppSettings settings, string? serverUrl, string? profileId, IReadOnlyList<HomeOnNowPlace> places)
    {
        if (Key(serverUrl, profileId) is not { } key) return false;
        var held = Get(settings, serverUrl, profileId);
        if (held.Count == places.Count && held.Zip(places).All(pair => pair.First.Id == pair.Second.Id && pair.First.After == pair.Second.After))
            return false;
        if (places.Count == 0) return settings.HomeOnNowPlaces.Remove(key);
        if (!settings.HomeOnNowPlaces.ContainsKey(key) && settings.HomeOnNowPlaces.Count >= MaximumRemembered)
            settings.HomeOnNowPlaces.Remove(settings.HomeOnNowPlaces.Keys.First());
        settings.HomeOnNowPlaces[key] = places.ToList();
        return true;
    }

    /// <summary>Drops the records of a server's profiles, when the server is removed from this PC.</summary>
    public static void Forget(AppSettings settings, string? serverUrl)
    {
        var prefix = ServerUrlIdentity.Normalize(serverUrl) + "|";
        foreach (var key in settings.HomeOnNowPlaces.Keys.Where(key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
            settings.HomeOnNowPlaces.Remove(key);
    }

    private static string? Key(string? serverUrl, string? profileId)
        => string.IsNullOrWhiteSpace(profileId) ? null : ServerUrlIdentity.Normalize(serverUrl) + "|" + profileId;
}
