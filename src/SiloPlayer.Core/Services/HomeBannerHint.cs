using SiloPlayer.Core.Models;

namespace SiloPlayer.Core.Services;

/// <summary>
/// Whether a profile's Home showed a banner the last time it loaded on this PC, so Home's first loading screen
/// reserves one only for the profiles that have it (official <c>homeBannerHint</c>, #6555). A profile with no
/// record gets none, as the default Home layout has no banner. The record is per server and profile.
/// </summary>
public static class HomeBannerHint
{
    // Old records fall off; a profile that lost its record only gets no banner placeholder on its next cold load.
    private const int MaximumRemembered = 100;

    public static bool Get(AppSettings settings, string? serverUrl, string? profileId)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return Key(serverUrl, profileId) is { } key && settings.HomeBannerProfiles.Contains(key);
    }

    /// <summary>Records the profile's state. True when the settings changed and need saving.</summary>
    public static bool Set(AppSettings settings, string? serverUrl, string? profileId, bool shown)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (Key(serverUrl, profileId) is not { } key) return false;
        var list = settings.HomeBannerProfiles;
        if (!shown) return list.Remove(key);
        if (list.Contains(key)) return false;
        list.Add(key);
        if (list.Count > MaximumRemembered) list.RemoveRange(0, list.Count - MaximumRemembered);
        return true;
    }

    /// <summary>Drops the records of a server's profiles, when the server is removed from this PC.</summary>
    public static void Forget(AppSettings settings, string? serverUrl)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var prefix = Server(serverUrl) + "|";
        settings.HomeBannerProfiles.RemoveAll(key => key is null || key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    // The same normalization as the saved server list, so a record and its server are always the same server.
    private static string Server(string? serverUrl) => ServerUrlIdentity.Normalize(serverUrl);

    private static string? Key(string? serverUrl, string? profileId)
        => string.IsNullOrWhiteSpace(profileId) ? null : Server(serverUrl) + "|" + profileId;
}
