namespace SiloPlayer.Core.Models;
public class ServerEntry
{
    public string Url { get; set; } = "";
    public string Name { get; set; } = "";
    public DateTime LastUsed { get; set; }
}

public class AudiobookRatePreference
{
    public double Rate { get; set; } = 1;
    public DateTime LastUsedUtc { get; set; }
}

/// <summary>How one profile left the Live page. Each member is absent until the viewer chooses it.</summary>
public class LiveGuideProfile
{
    public string Key { get; set; } = "";
    public string? View { get; set; }
    public string? Layout { get; set; }
    public bool? Compact { get; set; }
    public bool? Panel { get; set; }
    public string? Collection { get; set; }
    public bool? Favorites { get; set; }
    public string? Group { get; set; }
    public string? ColorBy { get; set; }
    /// <summary>What the page read last. Display only: it opens with these in their places.</summary>
    public string? CollectionName { get; set; }
    public int? Channels { get; set; }
    public int? FavoriteChannels { get; set; }
    public int? Groups { get; set; }
    /// <summary>The player's channel list was last browsed by group: it opens on the playing channel's.</summary>
    public bool? ListByGroup { get; set; }
}

public sealed class SidebarPinImport
{
    public string Claim { get; set; } = Guid.NewGuid().ToString("N");
    // Null until the first legacy read; after that, only unfinished destinations and their failure counts.
    public Dictionary<string, int>? Pending { get; set; }
    public HashSet<string> Excluded { get; set; } = [];
}

public class AppSettings
{
    public string? AdminActivityLayout { get; set; }
    public Updates.AppUpdateMode UpdateMode { get; set; } = Updates.AppUpdateMode.NotifyOnly;
    private Updates.AppUpdateChannel _updateChannel;
    [System.Text.Json.Serialization.JsonConverter(typeof(Updates.AppUpdateChannelJsonConverter))]
    public Updates.AppUpdateChannel UpdateChannel
    {
        get => _updateChannel;
        set => _updateChannel = Enum.IsDefined(value) ? value : Updates.AppUpdateChannel.Stable;
    }
    public List<ServerEntry> Servers { get; set; } = [];
    public string? DeviceId { get; set; }
    public string? LastProfileId { get; set; }
    /// <summary>The profiles (server and profile) whose Home showed a banner the last time it loaded
    /// (<see cref="Services.HomeBannerHint"/>). Display only.</summary>
    public List<string> HomeBannerProfiles { get; set; } = [];
    /// <summary>How each profile (server and profile) left the Live page on this PC, the one that chose last at the end
    /// (<see cref="Services.Tv.LiveGuidePreferences"/>).</summary>
    public List<LiveGuideProfile> LiveGuideProfiles { get; set; } = [];
    /// <summary>Per server and profile, where the On Now rows that had cards last time stood on Home
    /// (<see cref="Services.HomeOnNow.HomeOnNowHint"/>). Display only.</summary>
    public Dictionary<string, List<Services.HomeOnNow.HomeOnNowPlace>> HomeOnNowPlaces { get; set; } = [];
    /// <summary>Per server, the artwork width parameters it takes (<see cref="Services.ArtworkWidths"/>), so the first screen of the next
    /// start is read at the widths it is drawn at.</summary>
    public Dictionary<string, Images.ArtworkLadders> ArtworkLadders { get; set; } = [];
    /// <summary>How wide the guide's channel column was made on this PC, for every profile; null for the usual width
    /// (<see cref="Services.Tv.GuideColumn"/>).</summary>
    public int? LiveGuideColumnWidth { get; set; }
    /// <summary>The last explicit interface language a profile applied, used before a profile's settings load
    /// (launch, sign-in, profile picker). Cleared when a profile follows the device. Display only.</summary>
    public string? LastAppLanguageOverride { get; set; }
    /// <summary>Local launch choice: remember the last profile, or ask on every launch.</summary>
    public string ProfileLaunchMode { get; set; } = "remember";
    public bool DesktopSidebarOpen { get; set; } = true;
    public double? LibraryPosterWidth { get; set; }
    public List<int> HiddenLibraryIds { get; set; } = [];

    /// <summary>
    /// Player volume on a 0-100 scale. Persisted so the player doesn't
    /// reset to full loudness on every launch.
    /// </summary>
    public double PlayerVolume { get; set; } = 100;

    /// <summary>Whether the player was last in a muted state.</summary>
    public bool PlayerMuted { get; set; } = false;

    /// <summary>Local, opt-in RTX video enhancement. Never changes server quality preferences.</summary>
    public bool NvidiaVideoUpscaling { get; set; }

    /// <summary>Local experimental processor selection. Null preserves the legacy RTX preference.</summary>
    public string? VideoUpscalingMode { get; set; }

    public int AudiobookSkipBackSeconds { get; set; } = 10;
    public int AudiobookSkipForwardSeconds { get; set; } = 30;
    public bool AudiobookSmartRewind { get; set; } = true;
    public Dictionary<string, AudiobookRatePreference> AudiobookPlaybackRates { get; set; } = [];

    /// <summary>Opt-in HDMI/S/PDIF compressed-audio passthrough. Disabled by
    /// default because unsupported speakers and Bluetooth endpoints can be silent.</summary>
    public bool AudioBitstreamPassthrough { get; set; }
    /// <summary>Phone control on the private local network; a saved opt-out is preserved.</summary>
    public bool SiloCastEnabled { get; set; } = true;
    public string CalendarPreset { get; set; } = "following";
    // Written by releases that prompted for favorites on their own (before official #6219).
    // Nothing reads or adds to them now; kept so an existing settings file loads and saves as before.
    public List<string> TasteSeedDismissedProfileIds { get; set; } = [];
    public List<string> TasteSeedBannerDismissedProfileIds { get; set; } = [];
    /// <summary>Profiles ("server|profile") whose ui.sidebar_pins were looked at for the one move to nav.shortcuts:
    /// false while an import is unfinished, true when there is nothing left to do.</summary>
    public Dictionary<string, bool> SidebarPinImports { get; set; } = [];
    public Dictionary<string, SidebarPinImport> SidebarPinImportProgress { get; set; } = [];
    public string UiDateFormat { get; set; } = "auto";
    public string UiTimeFormat { get; set; } = "auto";
    public string UiTextScale { get; set; } = "default";
    public string UiTextWeight { get; set; } = "default";
    public bool UiHighContrast { get; set; }
    /// <summary>Client-local `player.passout_threshold`: automatic episode advances
    /// before Silo waits for the viewer. Null uses the default; 0 never asks.</summary>
    public int? StillWatchingThreshold { get; set; }
    /// <summary>Client-local `playback.connection_path`: `automatic` (null, the default) or `direct_only`.
    /// Read through <see cref="DirectConnections.DirectConnectionValues.NormalizeConnectionPath"/>.</summary>
    public string? PlaybackConnectionPath { get; set; }
    /// <summary>Admin sidebar topics the admin opened or closed (WebUI `silo.admin-nav.open-topics`).</summary>
    public Dictionary<string, bool> AdminNavOpenTopics { get; set; } = [];
}
