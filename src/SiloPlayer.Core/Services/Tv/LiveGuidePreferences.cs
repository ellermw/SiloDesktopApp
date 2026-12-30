using SiloPlayer.Core.Models;

namespace SiloPlayer.Core.Services.Tv;

public enum LiveView { OnNow, Guide }

/// <summary>How On Now lists the channels: cards, shelves of cards by collection, or a dense list.</summary>
public enum OnNowLayout { Cards, Shelves, List }

/// <summary>What the guide's cells are tinted by.</summary>
public enum GuideColorBy { Type, Channel, None }

/// <summary>What a profile chose on the Live page. The defaults are what it opens with the first time.</summary>
public sealed record LiveGuideChoices
{
    public LiveView View { get; init; } = LiveView.Guide;
    /// <summary>Null until the viewer picks one: the lineup's size decides (<see cref="LiveGuidePreferences.DefaultLayout"/>).</summary>
    public OnNowLayout? Layout { get; init; }
    public bool CompactRows { get; init; }
    public bool DetailsPanel { get; init; } = true;
    /// <summary>The collection the page was narrowed to. Never with <see cref="Favorites"/> or <see cref="Group"/>.</summary>
    public string? CollectionId { get; init; }
    public bool Favorites { get; init; }
    public string? Group { get; init; }
    public GuideColorBy ColorBy { get; init; } = GuideColorBy.Type;
    /// <summary>
    /// What the page read last, not a choice: it opens with these in their places, so its controls and its layout do not change
    /// when the server has answered again. Null before the first visit.
    /// </summary>
    public string? CollectionName { get; init; }
    public int? ChannelCount { get; init; }
    public int? FavoriteCount { get; init; }
    public int? GroupCount { get; init; }
}

/// <summary>
/// How each profile left the Live page on this PC (WebUI <c>lib/tv/guideView.ts</c>), for the twelve profiles that chose last.
/// The page can so open as it was left from its very first read. The kind of program and the search are passing choices and
/// are not kept. A value this build does not know is no choice.
/// </summary>
public static class LiveGuidePreferences
{
    private const int KeptProfiles = 12;
    // A lineup longer than this opens in shelves: a wall of cards that long is slow to find a channel in.
    private const int LongLineup = 40;

    /// <summary>The profile's choices. A visitor with no profile has none, and keeps none.</summary>
    public static LiveGuideChoices Get(AppSettings settings, string? serverUrl, string? profileId)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (Key(serverUrl, profileId) is not { } key || settings.LiveGuideProfiles.Find(profile => profile.Key == key) is not { } kept) return new();
        var group = string.IsNullOrWhiteSpace(kept.Group) ? null : kept.Group;
        return new()
        {
            // Until December 2026 On Now was where the page opened, and was not written down: a record without a view opens on the guide.
            View = kept.View == "on-now" ? LiveView.OnNow : LiveView.Guide,
            Layout = kept.Layout switch { "cards" => OnNowLayout.Cards, "shelves" => OnNowLayout.Shelves, "list" => OnNowLayout.List, _ => null },
            CompactRows = kept.Compact ?? false,
            DetailsPanel = kept.Panel ?? true,
            Favorites = kept.Favorites == true,
            CollectionId = kept.Favorites == true || group != null || string.IsNullOrEmpty(kept.Collection) ? null : kept.Collection,
            Group = group,
            ColorBy = kept.ColorBy switch { "channel" => GuideColorBy.Channel, "none" => GuideColorBy.None, _ => GuideColorBy.Type },
            CollectionName = kept.Favorites == true || group != null || string.IsNullOrEmpty(kept.Collection) ? null : kept.CollectionName,
            ChannelCount = Counted(kept.Channels),
            FavoriteCount = Counted(kept.FavoriteChannels),
            GroupCount = Counted(kept.Groups),
        };

        static int? Counted(int? count) => count >= 0 ? count : null;
    }

    /// <summary>Records the choices. True when the settings changed and need saving.</summary>
    public static bool Set(AppSettings settings, string? serverUrl, string? profileId, LiveGuideChoices choices)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (Key(serverUrl, profileId) is not { } key || Get(settings, serverUrl, profileId) == choices) return false;
        var list = settings.LiveGuideProfiles;
        // The player's choice, not the page's: the page's writes leave it as it is.
        var listByGroup = list.Find(profile => profile.Key == key)?.ListByGroup;
        list.RemoveAll(profile => profile.Key == key);
        // The profile that chose last is kept longest.
        list.Add(new()
        {
            Key = key,
            View = choices.View == LiveView.Guide ? "guide" : "on-now",
            Layout = choices.Layout?.ToString().ToLowerInvariant(),
            Compact = choices.CompactRows ? true : null,
            Panel = choices.DetailsPanel ? null : false,
            Collection = choices.CollectionId,
            Favorites = choices.Favorites ? true : null,
            Group = choices.Group,
            ColorBy = choices.ColorBy == GuideColorBy.Type ? null : choices.ColorBy.ToString().ToLowerInvariant(),
            CollectionName = choices.CollectionName,
            Channels = choices.ChannelCount,
            FavoriteChannels = choices.FavoriteCount,
            Groups = choices.GroupCount,
            ListByGroup = listByGroup,
        });
        if (list.Count > KeptProfiles) list.RemoveRange(0, list.Count - KeptProfiles);
        return true;
    }

    /// <summary>Whether the profile last narrowed the player's channel list by a group.</summary>
    public static bool ListByGroup(AppSettings settings, string? serverUrl, string? profileId)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return Key(serverUrl, profileId) is { } key && settings.LiveGuideProfiles.Find(profile => profile.Key == key)?.ListByGroup == true;
    }

    /// <summary>Records how the player's channel list was browsed. True when the settings changed and need saving.</summary>
    public static bool SetListByGroup(AppSettings settings, string? serverUrl, string? profileId, bool byGroup)
    {
        if (Key(serverUrl, profileId) is not { } key || ListByGroup(settings, serverUrl, profileId) == byGroup) return false;
        var list = settings.LiveGuideProfiles;
        var kept = list.Find(profile => profile.Key == key) ?? new() { Key = key };
        list.Remove(kept);
        kept.ListByGroup = byGroup ? true : null;
        list.Add(kept);
        if (list.Count > KeptProfiles) list.RemoveRange(0, list.Count - KeptProfiles);
        return true;
    }

    /// <summary>Drops the records of a server's profiles, when the server is removed from this PC.</summary>
    public static void Forget(AppSettings settings, string? serverUrl)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var prefix = ServerUrlIdentity.Normalize(serverUrl) + "|";
        settings.LiveGuideProfiles.RemoveAll(profile => profile.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The layout On Now opens in until the viewer picks one.</summary>
    public static OnNowLayout DefaultLayout(int channels) => channels > LongLineup ? OnNowLayout.Shelves : OnNowLayout.Cards;

    private static string? Key(string? serverUrl, string? profileId)
        => string.IsNullOrWhiteSpace(profileId) ? null : ServerUrlIdentity.Normalize(serverUrl) + "|" + profileId;
}
