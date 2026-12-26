using SiloPlayer.Core.Localization;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>
/// English text of Live › Settings, copied from the official web/src/locales/en.json at Silo-Server/silo-server cd3a4e46d
/// (web.admin.tv.settings.*, access.settings.*, streamLimits.*, tieBreak.*, liveBuffer.*). The key is what follows
/// <c>web.admin.tv.</c>; a key that names another prefix is written in full.
/// </summary>
public static class AdminLiveTvSettingsText
{
    private static readonly IReadOnlyDictionary<string, string> English = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["web.tv.title"] = "Live",
        ["web.admin.settings.playback.title"] = "Playback",
        ["web.admin.settings.fields.loadingSettings"] = "Loading settings",
        ["web.admin.shell.nav.page.users.label"] = "Users",
        ["web.admin.shell.nav.page.accessGroups.label"] = "Access Groups",
        ["web.home.preferences.adminSaved"] = "Saved the default for profiles",
        ["web.admin.settings.hooks.settings.updateOneFailed"] = "Failed to update setting",

        ["settings.enable"] = "Enable {label}",
        ["settings.enableDescription"] = "Shows {label} to profiles with channel access and builds channel schedules. Disabling keeps your channels, collections, and permissions.",
        ["settings.manage"] = "Manage <channels>channels</channels> and <collections>collections</collections>.",
        ["settings.live"] = "Enable live sources",
        ["settings.liveDescription"] = "Allows streaming from tuners and playlists while Live is enabled. Disabling stops active live streams.",
        ["settings.sources"] = "Manage <sources>tuners and playlists</sources>.",
        ["settings.showGroups"] = "Show source groups in the guide",
        ["settings.showGroupsDescription"] = "Lets viewers filter by the groups from your live sources. Disable to offer only your channel collections.",
        ["settings.loadFailed"] = "Could not load settings. Reload the page to try again.",
        ["settings.saveFailed"] = "Could not save settings.",
        ["settings.saved"] = "{label} settings saved.",
        ["settings.turnedOn"] = "{label} enabled. Building channel schedules.",
        ["settings.turnedOff"] = "{label} disabled.",
        ["settings.wholeRange"] = "Enter a whole number from {min} to {max}.",

        ["access.settings.group"] = "Access",
        ["access.settings.mode"] = "{label} access",
        ["access.settings.modeDescription"] = "Restricted mode limits viewing to channels shared with a group, account, or profile. Administrators can access all channels; ratings, child profile rules, and library restrictions still apply.",
        ["access.settings.everyoneOption"] = "Everyone",
        ["access.settings.restrictedOption"] = "Restricted",
        ["access.settings.unrated"] = "{count, plural, one {{count_text} enabled live channel has no rating and is hidden from rating-limited profiles unless its guide lists an eligible program. Set a channel rating to make it visible.} other {{count_text} enabled live channels have no rating and are hidden from rating-limited profiles unless their guide lists an eligible program. Set a channel rating to make them visible.}} <link>Open Channels</link>",
        ["access.settings.guideUnrated"] = "Your guide data has no ratings, so for live channels, these profiles will only see ones with a manual rating.",
        ["access.settings.confirmTitle"] = "Restrict {label}?",
        ["access.settings.confirm"] = "Restrict access",
        ["access.settings.counting"] = "Counting accounts with {label} access…",
        ["access.settings.countFailed"] = "Could not count accounts with {label} access. Try again before restricting access.",
        ["access.settings.lose"] = "{count, plural, one {{count_text} of {total_text} accounts will lose access to {label}.} other {{count_text} of {total_text} accounts will lose access to {label}.}}",
        ["access.settings.loseNone"] = "No accounts will lose access to {label}. Every account is an administrator or already has a permission.",
        ["access.settings.loseSee"] = "<link>View accounts</link>",
        ["access.settings.keepLabel"] = "Who keeps access",
        ["access.settings.keepPermission"] = "{count, plural, one {{count_text} account keeps access via a group, account, or profile permission. Verify that it includes channels.} other {{count_text} accounts keep access via group, account, or profile permissions. Verify that each includes channels.}}",
        ["access.settings.keepAdmins"] = "{count, plural, one {{count_text} administrator keeps access automatically.} other {{count_text} administrators keep access automatically.}}",
        ["access.settings.cutOff"] = "Viewers watching a live channel they lose access to will be disconnected. Scheduled programs already playing will continue.",
        ["access.settings.restricted"] = "{label} is restricted to permitted profiles.",
        ["access.settings.everyone"] = "{label} is open to everyone.",
        ["access.settings.reloaded"] = "Settings were updated elsewhere. Your changes were reapplied to the latest version; review and save again.",
        ["access.settings.reloadFailed"] = "Could not load the latest settings.",

        ["streamLimits.general"] = "General",
        ["streamLimits.timeshift"] = "Enable timeshifting",
        ["streamLimits.timeshiftHelp"] = "Let viewers pause and rewind live channels.",
        ["streamLimits.window"] = "Rewind duration (minutes)",
        ["streamLimits.windowHelp"] = "Buffer up to 60 minutes per live channel. Available disk space may shorten the window.",

        ["liveBuffer.label"] = "Default live TV buffer",
        ["liveBuffer.help"] = "Add extra buffer so playback stalls less on unstable channels, at the cost of slower starts and more delay behind live. Viewers can choose their own setting.",

        ["tieBreak.heading"] = "When a source is full",
        ["tieBreak.label"] = "Channel to stop in a tie",
        ["tieBreak.help"] = "Used when channels have the same priority and are both reserved or both standard.",
        ["tieBreak.fewestViewers"] = "Fewest viewers",
        ["tieBreak.oldest"] = "Started first",
        ["tieBreak.preview"] = "If a higher-ranked stream needs a connection on {source}:",
        ["tieBreak.example"] = "Nothing is tied right now. For example:",
        ["tieBreak.exampleFirst"] = "Channel A",
        ["tieBreak.exampleSecond"] = "Channel B",
        ["tieBreak.facts"] = "{count, plural, one {# viewer} other {# viewers}} · Started at {time}",
        ["tieBreak.wouldStop"] = "Would stop first",
        ["tieBreak.keepsPlaying"] = "Keeps playing",
        ["tieBreak.whyFewest"] = "{channel} stops because it has the fewest viewers.",
        ["tieBreak.whyOldest"] = "{count, plural, one {{channel} stops because it started first. This interrupts # viewer.} other {{channel} stops because it started first. This interrupts # viewers.}}",
        ["tieBreak.whySame"] = "{channel} stops because it started first. The number of viewers is the same.",
    };

    internal static IEnumerable<string> Keys => English.Keys;

    /// <summary>The page's name, as the sidebar topic is called.</summary>
    public static string Label => English["web.tv.title"];

    public static string T(string key, params (string Name, object? Value)[] values) => Format(key, values);

    /// <summary>A message with a count, printed in the interface's digits.</summary>
    public static string Counted(string key, long count, params (string Name, object? Value)[] more) =>
        Format(key, [("count", count), ("count_text", AdminText.FormatNumber(count)), .. more]);

    /// <summary>The message split on its tags, for inline links; the tag is null for plain text.</summary>
    public static IReadOnlyList<(string Text, string? Tag)> Rich(string key, params (string Name, object? Value)[] values) =>
        AdminLibrariesText.Segments(Format(key, values));

    /// <summary>The official <c>liveBufferLabel</c>: "Automatic", or "5 seconds extra".</summary>
    public static string BufferLabel(int seconds) => seconds > 0
        ? AppStrings.Get("settings.liveBuffer.extra", new { seconds }, seconds == 1 ? "1 second extra" : $"{AdminText.FormatNumber(seconds)} seconds extra")
        : AppStrings.Get("settings.liveBuffer.automatic", null, "Automatic");

    private static string Format(string key, (string Name, object? Value)[] values)
    {
        if (!English.TryGetValue(key, out var pattern)) throw new ArgumentException("Unknown Live settings text.", nameof(key));
        return AdminText.Format(pattern, values.ToDictionary(value => value.Name, value => value.Value, StringComparer.Ordinal));
    }
}
