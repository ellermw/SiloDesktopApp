using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>
/// The English of the Live access cards, the profile's Live access dialog and the Live fact of an access group card: official
/// <c>web.admin.tv.*</c> messages of silo-server cd3a4e46d89a192bf62cc5f32da2b9dc5d6ee565 without that prefix, and the three
/// <c>web.admin.access.groups.card.tv*</c> messages in full.
/// </summary>
public static class AdminTvAccessText
{
    /// <summary>What the feature is called.</summary>
    public static string Label => AppStrings.Get("web.tv.title", fallback: "Live");

    private static readonly IReadOnlyDictionary<string, string> English = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["web.admin.access.groups.card.tvAll"] = "{label}: all channels",
        ["web.admin.access.groups.card.tvNone"] = "No {label}",
        ["web.admin.access.groups.card.tvSome"] = "{count, plural, one {{label}: {count_text} permission} other {{label}: {count_text} permissions}}",

        ["access.card.add"] = "Add",
        ["access.card.administrator"] = "Administrators can access all channels. Ratings, child profile rules, and library restrictions still apply.",
        ["access.card.already"] = "Already allowed",
        ["access.card.channels"] = "{count, plural, one {{count_text} channel} other {{count_text} channels}}",
        ["access.card.childOnly"] = "Child profiles can only watch channels in collections granted here.",
        ["access.card.collection"] = "Collection",
        ["access.card.description.group"] = "Channels available to accounts in this group when {label} is restricted. Ratings, child profile rules, and library restrictions still apply.",
        ["access.card.description.profile"] = "Choose what this profile can watch when {label} is restricted. Ratings and library restrictions always apply.",
        ["access.card.description.user"] = "Channels available to profiles on this account when {label} is restricted. Ratings, child profile rules, and library restrictions still apply.",
        ["access.card.discard"] = "Discard",
        ["access.card.editGroup"] = "Edit group",
        ["access.card.fromGroup"] = "From {group}",
        ["access.card.full"] = "{count, plural, one {Limit of {count_text} permission reached.} other {Limit of {count_text} permissions reached.}}",
        ["access.card.group"] = "Group",
        ["access.card.kind"] = "Allow",
        ["access.card.loadFailed"] = "Could not load permissions.",
        ["access.card.noChannels"] = "No enabled channels",
        ["access.card.noLiveStreams"] = "No live streams are allowed, so channels from tuners and playlists stay hidden.",
        ["access.card.noLiveStreamsGroup"] = "No standard live streams are allowed, so channels from tuners and playlists stay hidden from members without reserved live streams.",
        ["access.card.none"] = "No permissions added.",
        ["access.card.overCap"] = "{count, plural, one {Remove {count_text} permission to save (maximum {max_text}).} other {Remove {count_text} permissions to save (maximum {max_text}).}}",
        ["access.card.own"] = "Also allowed for this user",
        ["access.card.pickCollection"] = "Select a collection",
        ["access.card.pickGroup"] = "Select a group",
        ["access.card.pickSource"] = "Select a source",
        ["access.card.redundant"] = "All channels are already included.",
        ["access.card.refused"] = "{target}: {reason}",
        ["access.card.reloadFailed"] = "Could not load the latest permissions.",
        ["access.card.validator"] = "Permissions are read-only. Reload to get a valid version before editing.",
        ["access.card.unknown"] = "The server may have applied this change. The draft is shown, not confirmed permissions. Reload to check.",
        ["access.card.pending"] = "The version has not changed yet. The save may still finish. Check again later.",
        ["access.card.review"] = "The latest permissions differ from your draft. Review the remaining changes, then choose Save permissions or Discard.",
        ["access.card.leaveTitle"] = "Leave without verifying permissions?",
        ["access.card.leaveWarning"] = "Live permissions could not be verified. The server may have applied changes. Leaving discards local edits but does not undo server changes. Check permissions again later.",
        ["access.card.leave"] = "Leave anyway",
        ["access.card.move"] = "Inherited Live permissions may change. They were not compared.",
        ["access.card.remove"] = "Remove {target}",
        ["access.card.save"] = "Save permissions",
        ["access.card.saveFailed"] = "Could not save permissions.",
        ["access.card.saved"] = "Permissions saved",
        ["access.card.source"] = "Source",
        ["access.card.title"] = "{label}",

        ["access.everyone.card"] = "{label} is open to everyone. These permissions apply when access is <settings>restricted</settings>.",
        ["access.everyone.profile"] = "{label} is open to everyone. Selected collections are visible now, and ratings and library restrictions still apply. Channel permissions take effect when access is <settings>restricted</settings>.",

        ["access.explain.administrator"] = "Administrator profile.",
        ["access.explain.allowances"] = "Matching permissions",
        ["access.explain.allowed"] = "Can access {label} ({count, plural, one {{count_text} channel} other {{count_text} channels}}).",
        ["access.explain.anyChannel"] = "Any channel",
        ["access.explain.doesNotSee"] = "Cannot see {channel}.",
        ["access.explain.failed"] = "Could not check access for this profile.",
        ["access.explain.help"] = "Select a channel to inspect its access rules, or check the full lineup.",
        ["access.explain.noChannel"] = "Clear channel",
        ["access.explain.notAllowed"] = "Cannot access {label}: no channels are allowed.",
        ["access.explain.pick"] = "Channel",
        ["access.explain.run"] = "Check",
        ["access.explain.sees"] = "Can see {channel}.",
        ["access.explain.slots"] = "Individual programs are still filtered by the profile\u2019s rating and age limits.",
        ["access.explain.title"] = "Check access",
        ["access.explain.via.group"] = "{target} (via access group)",
        ["access.explain.via.profile"] = "{target} (profile permission)",
        ["access.explain.via.user"] = "{target} (via account)",

        ["access.kind.all"] = "All channels",
        ["access.kind.collection"] = "Collection",
        ["access.kind.source"] = "Live source",
        ["access.kind.source_group"] = "Source group",

        ["access.picker.loadFailed"] = "Could not load list.",
        ["access.picker.loading"] = "Loading\u2026",
        ["access.picker.more"] = "Show more",
        ["access.picker.moreFailed"] = "Could not load more.",
        ["access.picker.none"] = "No matches.",
        ["access.picker.search"] = "Search",
        ["access.picker.searchLabel"] = "Search {label}",

        ["access.profileTitle"] = "{label} access for {name}",

        ["access.reason.above_ceiling"] = "Exceeds profile rating limit",
        ["access.reason.administrator"] = "Administrator access",
        ["access.reason.allowance"] = "Allowed by permission",
        ["access.reason.disabled"] = "Channel is disabled",
        ["access.reason.enabled"] = "Channel is enabled",
        ["access.reason.everyone"] = "Open to everyone",
        ["access.reason.granted"] = "In a granted collection",
        ["access.reason.live_not_allowed"] = "The account isn\u2019t allowed any live streams",
        ["access.reason.live_off"] = "Live sources are disabled",
        ["access.reason.no_allowance"] = "No matching permission",
        ["access.reason.not_child"] = "Not a child profile",
        ["access.reason.not_granted"] = "Not in a granted collection",
        ["access.reason.not_listed"] = "Channel is no longer listed by its source",
        ["access.reason.nothing_rated"] = "Channel and guide have no rating within the profile\u2019s limit",
        ["access.reason.source_disabled"] = "Source is disabled",
        ["access.reason.unrated"] = "Channel has no rating",
        ["access.reason.within_ceiling"] = "Within profile rating limit",

        ["access.result.deny"] = "Denied",
        ["access.result.pass"] = "Allowed",
        ["access.result.skipped"] = "Skipped",
        ["access.rule.access_mode"] = "Access",
        ["access.rule.channel_state"] = "Channel",
        ["access.rule.child"] = "Child profile",
        ["access.rule.profile"] = "Profile",
        ["access.rule.rating"] = "Rating",
        ["access.settings.mode"] = "{label} access",

        ["access.subject.childProfile"] = "{name} ({user}, child)",
        ["access.subject.group"] = "Group: {name}",
        ["access.subject.profile"] = "{name} ({user})",
        ["access.subject.user"] = "Account: {name}",

        ["access.target.all"] = "All channels",
        ["access.target.collection"] = "Collection: {collection}",
        ["access.target.group"] = "{group} in {source}",
        ["access.target.source"] = "All channels in {source}",

        ["conflict.reloaded.kept"] = "Unsaved edits kept: {fields}.",
        ["conflict.reloaded.nothingUpdated"] = "Reloaded. No other fields changed.",
        ["conflict.reloaded.overwrites"] = "Another admin also edited {fields}. Saving will overwrite their changes.",
        ["conflict.reloaded.updated"] = "Reloaded latest values for: {fields}.",

        ["live.off.live"] = "Live sources are disabled. <link>Enable them in settings</link> so viewers can watch.",
        ["live.off.tv"] = "{label} is disabled. <link>Enable it in settings</link> so viewers can watch.",
    };

    internal static IEnumerable<string> Keys => English.Keys;

    public static string T(string key, params (string Name, object? Value)[] values)
    {
        var args = values.ToDictionary(value => value.Name, value => value.Value, StringComparer.Ordinal);
        return English.TryGetValue(key, out var pattern) ? AdminText.Format(pattern, args) : AppStrings.Get(key, args, fallback: key);
    }

    /// <summary>A message with a count, printed in the interface's digits.</summary>
    public static string Counted(string key, long count, params (string Name, object? Value)[] more) =>
        T(key, [("count", count), ("count_text", AdminText.FormatNumber(count)), .. more]);

    /// <summary>The message split on its one inline tag, for a link; the tag is null for plain text.</summary>
    public static IReadOnlyList<(string Text, string? Tag)> Rich(string key, params (string Name, object? Value)[] values) =>
        AdminLibrariesText.Segments(T(key, values));

    /// <summary>What an allowance reaches, in words.</summary>
    public static string Target(AdminTvAccessTarget target, string? sourceName = null, string? collectionName = null)
    {
        var source = string.IsNullOrEmpty(sourceName) ? target.SourceId ?? "" : sourceName;
        return target.Kind switch
        {
            "all" => T("access.target.all"),
            "source" => T("access.target.source", ("source", source)),
            "source_group" => T("access.target.group", ("group", target.Group ?? ""), ("source", source)),
            "collection" => T("access.target.collection",
                ("collection", string.IsNullOrEmpty(collectionName) ? target.CollectionId ?? "" : collectionName)),
            _ => target.Kind,
        };
    }

    /// <summary>A reason code of the access check in words; one this build does not know is shown as it was sent.</summary>
    public static string Reason(string code) => English.TryGetValue("access.reason." + code, out var text) ? text : code;

    /// <summary>A rule's name, or the code as sent.</summary>
    public static string Rule(string code) => English.TryGetValue("access.rule." + code, out var text) ? text : code;

    /// <summary>A rule's result, or the code as sent.</summary>
    public static string Result(string code) => English.TryGetValue("access.result." + code, out var text) ? text : code;

    /// <summary>The Live fact of an access group card; <paramref name="permissions"/> is null for every channel.</summary>
    public static string GroupFact(long? permissions) => permissions switch
    {
        null => T("web.admin.access.groups.card.tvAll", ("label", Label)),
        0 => T("web.admin.access.groups.card.tvNone", ("label", Label)),
        { } count => Counted("web.admin.access.groups.card.tvSome", count, ("label", Label)),
    };
}
