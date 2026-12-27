using System.Globalization;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>
/// The English of the administrator's Sources pages: official <c>web.admin.tv.*</c> messages of silo-server
/// cd3a4e46d89a192bf62cc5f32da2b9dc5d6ee565, without that prefix. A key that is not in the table is looked up as it is written.
/// </summary>
public static class AdminTvSourcesText
{
    /// <summary>Shown where there is nothing to say.</summary>
    public const string None = "\u2014";
    /// <summary>Between two facts on one line.</summary>
    public const string Separator = " \u00B7 ";
    /// <summary>Stands for everything after a stored address's host, which can hold account details.</summary>
    public const string HiddenPath = "/\u2022\u2022\u2022";
    /// <summary>What the feature is called.</summary>
    public static string Label => AppStrings.Get("web.tv.title", fallback: "Live");

    private static readonly IReadOnlyDictionary<string, string> English = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        // Messages of other admin areas that these pages say too.
        ["web.admin.common.editorConflict.reload"] = "Reload latest version",
        ["web.admin.tasks.row.noSchedule"] = "No schedule",

        ["access.everyone.reach"] = "{label} is open to everyone. <settings>Change access mode</settings>.",

        ["access.reach.channels"] = "{count, plural, one {{count_text} enabled channel} other {{count_text} enabled channels}}",
        ["access.reach.empty"] = "No enabled channels.",
        ["access.reach.limits"] = "Ratings, child profile rules, and library restrictions still apply.",
        ["access.reach.loadFailed"] = "Could not load access list.",
        ["access.reach.more"] = "Show more",
        ["access.reach.moreFailed"] = "Could not load more.",
        ["access.reach.none"] = "No explicit permissions set. When {label} is restricted, only administrators can watch these channels.",
        ["access.reach.part"] = "Partial",
        ["access.reach.summary.admins"] = "Administrators only",
        ["access.reach.summary.everyone"] = "Open to everyone",
        ["access.reach.summary.selected"] = "Selected groups, accounts, and profiles",
        ["access.reach.title"] = "Who has access",
        ["access.reach.whole"] = "Full",

        ["access.subject.childProfile"] = "{name} ({user}, child)",
        ["access.subject.group"] = "Group: {name}",
        ["access.subject.profile"] = "{name} ({user})",
        ["access.subject.user"] = "Account: {name}",

        ["access.target.all"] = "All channels",
        ["access.target.collection"] = "Collection: {collection}",
        ["access.target.group"] = "{group} in {source}",
        ["access.target.source"] = "All channels in {source}",

        ["builder.save.afterReload"] = "Reload the latest version to save.",
        ["builder.save.unsaved"] = "Unsaved: {parts}",

        ["channels.column.channel"] = "Channel",

        ["channels.shared.show"] = "Show them",
        ["channels.shared.warning"] = "{count, plural, one {{count_text} channel now shares its number with another enabled channel. They appear next to each other in the guide.} other {{count_text} channels now share a number with another enabled channel. They appear next to each other in the guide.}}",

        ["channels.state.off"] = "Disabled",
        ["channels.state.on"] = "Enabled",

        ["common.actionFailed"] = "Something went wrong. Try again.",

        ["conflict.reloaded.kept"] = "Unsaved edits kept: {fields}.",
        ["conflict.reloaded.nothingUpdated"] = "Reloaded. No other fields changed.",
        ["conflict.reloaded.overwrites"] = "Another admin also edited {fields}. Saving will overwrite their changes.",
        ["conflict.reloaded.updated"] = "Reloaded latest values for: {fields}.",

        ["live.address.allowPrivate"] = "Allow private network addresses",
        ["live.address.allowPrivateHelp"] = "Allows this source (and any redirects it follows) to reach any private address on this server\u2019s network. Leave off unless the source is hosted locally.",
        ["live.address.byFile"] = "File on server",
        ["live.address.byWeb"] = "URL",
        ["live.address.fileHelpGuide"] = "Place the XMLTV file in the server\u2019s TV import folder, then enter its relative path. Direct uploads aren\u2019t supported.",
        ["live.address.fileHelpInGuide"] = "Place the XMLTV file in {folder} on the server, then enter its path relative to that folder.",
        ["live.address.fileHelpInPlaylist"] = "Place the M3U playlist in {folder} on the server, then enter its path relative to that folder.",
        ["live.address.fileHelpPlaylist"] = "Place the M3U playlist in the server\u2019s TV import folder, then enter its relative path. Direct uploads aren\u2019t supported.",
        ["live.address.fileName"] = "File path",
        ["live.address.filePath"] = "Enter a path inside the import folder, such as channels.m3u or guide.xml.",
        ["live.address.fileRequired"] = "Enter a file path.",
        ["live.address.headerLine"] = "Line {line} must use the format Name: value.",
        ["live.address.headers"] = "Request headers (optional)",
        ["live.address.headersHelp"] = "One per line as Name: value. Hidden after saving.",
        ["live.address.headersHelpPlaylist"] = "One per line as Name: value. Sent to the playlist and stream hosts (dropped on cross-host redirects; sent unencrypted over plain HTTP). Hidden after saving.",
        ["live.address.isFile"] = "Using file {file}.",
        ["live.address.isSet"] = "Address saved.",
        ["live.address.isSetEither"] = "URL or file saved.",
        ["live.address.keep"] = "Keep current address",
        ["live.address.label"] = "Address",
        ["live.address.malformed"] = "Invalid address. Check for typos or spaces.",
        ["live.address.newLabel"] = "New address",
        ["live.address.noFolder"] = "No TV import folder is configured. Use a URL, or set SILO_TV_IMPORT_DIR on the server.",
        ["live.address.notATuner"] = "Enter the tuner\u2019s network address, such as http://192.168.1.50.",
        ["live.address.notSet"] = "Not configured.",
        ["live.address.notWeb"] = "Address must start with http:// or https://.",
        ["live.address.replace"] = "Replace",
        ["live.address.required"] = "Enter an address.",
        ["live.address.set"] = "Set address",
        ["live.address.tunerAddress"] = "Tuner address",
        ["live.address.tunerHelp"] = "Network address of the tuner, such as http://192.168.1.50.",
        ["live.address.userInfo"] = "Embedded username/password credentials aren\u2019t allowed before the host. Include credentials in the path or query string instead.",
        ["live.address.webAddress"] = "Source URL",
        ["live.address.webHelpGuide"] = "XMLTV guide URL fetched by the server. Treat URLs with embedded credentials like a password.",
        ["live.address.webHelpPlaylist"] = "M3U playlist URL fetched by the server. Treat URLs with embedded credentials like a password.",
        ["live.address.writeOnly"] = "Hidden after saving for security. Replacing it also resets request headers and private network access.",

        ["live.attention.held"] = "Refresh held",
        ["live.attention.lost"] = "Missing from guide",
        ["live.attention.menu"] = "{count, plural, one {{count_text} source needs attention} other {{count_text} sources need attention}}",

        ["live.channels.allGroups"] = "All source groups",
        ["live.channels.summary"] = "{count, plural, one {{count_text} channel \u00B7 {on} enabled \u00B7 {guide} with guide} other {{count_text} channels \u00B7 {on} enabled \u00B7 {guide} with guide}}",
        ["live.channels.title"] = "Channels",

        ["live.detail.all"] = "All sources",
        ["live.detail.conflict"] = "This source was modified elsewhere. Reload to view the latest version; any new address you entered is kept.",
        ["live.detail.delete"] = "Delete",
        ["live.detail.deleteGuideDescription"] = "Removes its guide data. Mapped channels will continue playing without program listings.",
        ["live.detail.deleteSourceDescription"] = "{count, plural, one {Deletes its {count_text} channel along with favorites and collection memberships.} other {Deletes its {count_text} channels along with favorites and collection memberships.}}",
        ["live.detail.deleteTitle"] = "Delete {name}?",
        ["live.detail.deleted"] = "{name} deleted",
        ["live.detail.details"] = "Details",
        ["live.detail.enabled"] = "Enabled",
        ["live.detail.goneCount"] = "{count, plural, one {{count_text} unlisted} other {{count_text} unlisted}}",
        ["live.detail.loadFailedTitle"] = "Could not load source",
        ["live.detail.newFailedHelp"] = "Source is disabled and the initial refresh failed. Fix the error below, then refresh again.",
        ["live.detail.newHelp"] = "Source is disabled and hasn\u2019t been refreshed yet. Select Review channels to load it, enable the channels you want, then enable the source.",
        ["live.detail.notFoundDescription"] = "It may have been deleted.",
        ["live.detail.notFoundTitle"] = "Source not found",
        ["live.detail.offHelp"] = "Source is disabled. Its channels are hidden and can\u2019t be streamed.",
        ["live.detail.onHelp"] = "Source is enabled. Its enabled channels appear in the guide.",
        ["live.detail.saveChanged"] = "The source changed before your edits were saved. Review your changes and save again.",
        ["live.detail.saveLabel"] = "Unsaved source changes",
        ["live.detail.saved"] = "Source saved",
        ["live.detail.savedTurnedOn"] = "{count, plural, one {Source saved. Enabled {count_text} channel.} other {Source saved. Enabled {count_text} channels.}}",
        ["live.detail.turnedOff"] = "Disabled {name}",
        ["live.detail.turnedOn"] = "Enabled {name}",

        ["live.failing.lastTried"] = "Last attempt",
        ["live.failing.lastWorked"] = "Last succeeded",
        ["live.failing.lastWorkedAt"] = "Last succeeded {when}.",
        ["live.failing.nextTry"] = "Next retry",
        ["live.failing.nextTryNone"] = "Manual refresh only",
        ["live.failing.nextTryNow"] = "Now",
        ["live.failing.since"] = "Failing since {when}",

        ["live.failure.blockedAddress"] = "Address is blocked by server network policy. Enable Allow private network addresses if it\u2019s on your local network.",
        ["live.failure.blockedChannels"] = "Channel list loaded, but one or more channels use addresses this server isn\u2019t allowed to reach. Enable Allow private network addresses if they\u2019re on your local network.",
        ["live.failure.denied"] = "Source refused the request. Check the address and credentials.",
        ["live.failure.downloadTimedOut"] = "Download did not finish within 60 seconds. The list may be too large for this connection, or the source is slow.",
        ["live.failure.fileMissing"] = "Could not find {file} in the TV import folder ({folder}).",
        ["live.failure.fileMissingFix"] = "Restore the file or select another path in source settings.",
        ["live.failure.fileNotFound"] = "File not found in the server\u2019s TV import folder.",
        ["live.failure.fileNotFoundTest"] = "Could not find {file} in the TV import folder.",
        ["live.failure.noChannels"] = "Source returned no channels.",
        ["live.failure.storeFailed"] = "Source loaded, but saving failed. Try again.",
        ["live.failure.timedOut"] = "Source did not respond in time. Check the address, or try again later.",
        ["live.failure.tooLarge"] = "Source response exceeds the size limit.",
        ["live.failure.unreachable"] = "Could not reach the source.",
        ["live.failure.unsupportedFormat"] = "Unsupported format. Verify that it\u2019s an M3U playlist, XMLTV guide, or supported tuner.",

        ["live.field.changesHeavily"] = "Apply large changes automatically",
        ["live.field.changesHeavilyHelp"] = "Applies refreshes automatically even when over half the channels (50 or more) drop. Lists with none of the current channels are still held; empty or unreadable lists fail without changing anything. At 0 days, a partial refresh removes missing channels immediately along with their favorites, collections, guide mappings, and custom settings.",
        ["live.field.followedGroupCount"] = "{count, plural, one {{count_text} channel, {on_text} enabled} other {{count_text} channels, {on_text} enabled}}",
        ["live.field.followedGroupGone"] = "Unlisted",
        ["live.field.followedGroups"] = "Followed groups",
        ["live.field.followedGroupsFind"] = "Search groups",
        ["live.field.followedGroupsHelp"] = "Enables current and newly added channels in selected groups. Channels you disable manually stay disabled. Unfollowing a group leaves its channels enabled.",
        ["live.field.followedGroupsLimit"] = "{count, plural, one {You can follow up to {count_text} group. Unfollow one to add another.} other {You can follow up to {count_text} groups. Unfollow one to add another.}}",
        ["live.field.followedGroupsLoadFailed"] = "Could not load groups.",
        ["live.field.followedGroupsNoMatch"] = "No matching groups.",
        ["live.field.followedGroupsNone"] = "No groups yet. Refresh the source first.",
        ["live.field.followedGroupsTurnsOn"] = "{count, plural, one {Saving will enable {count_text} channel.} other {Saving will enable {count_text} channels.}}",
        ["live.field.inferKinds"] = "Detect program types automatically",
        ["live.field.inferKindsHelp"] = "When the guide doesn't say, works out whether a program is a movie, a series, sports, news, music or shopping from its title, description, times, and channel. Turning this off removes every type found this way. Types from the guide's categories or set on a channel stay. Kids is never detected.",
        ["live.field.name"] = "Name",
        ["live.field.nameRequired"] = "Enter a name.",
        ["live.field.newChannels"] = "New channels",
        ["live.field.newChannelsGroups"] = "Enable in followed groups",
        ["live.field.newChannelsHelp"] = "Whether newly discovered channels start enabled. Channels that drop out and return before removal keep their previous settings.",
        ["live.field.newChannelsOff"] = "Add disabled",
        ["live.field.newChannelsOn"] = "Add enabled",
        ["live.field.noGroup"] = "Ungrouped channels",
        ["live.field.numberStart"] = "Starting number",
        ["live.field.numberStartHelp"] = "Numbers channels in list order starting here; existing channels keep their numbers if reordered. Changing this renumbers channels without manual numbers. Use non-overlapping starting numbers if multiple sources use list order.",
        ["live.field.numberStartInvalid"] = "Enter a whole number from 1 to 1,000,000.",
        ["live.field.numbers"] = "Channel numbers",
        ["live.field.numbersHelp"] = "Manual channel numbers are always kept.",
        ["live.field.numbersIgnore"] = "Don\u2019t assign numbers",
        ["live.field.numbersListOrder"] = "Number in list order",
        ["live.field.numbersSource"] = "Use source numbers",
        ["live.field.refreshEvery"] = "Refresh interval",
        ["live.field.refreshEveryHelp"] = "How often to reload the channel list. Unlisted channels are removed after the days set below.",
        ["live.field.removeUnlisted"] = "Remove unlisted channels after (days)",
        ["live.field.removeUnlistedHelp"] = "Counts only enabled days with successful refreshes (at least two missed refreshes, or one at 0 days). Removing a channel deletes its favorites, collections, guide mapping, and custom settings.",
        ["live.field.removeUnlistedInvalid"] = "Enter a whole number of days from 0 to 365.",
        ["live.field.streamLimit"] = "Concurrent streams",
        ["live.field.streamLimitHelp"] = "Maximum channels that can play at once (viewers on the same channel share a stream). If multiple sources share one provider account, keep their combined limits within that account\u2019s limit.",
        ["live.field.streamLimitInvalid"] = "Enter a whole number from 1 to 16.",
        ["live.field.streamLimitTunerHelp"] = "Read from the tuner\u2019s hardware limit on each refresh.",
        ["live.field.summary.newGroups"] = "New channels start enabled in followed groups",
        ["live.field.summary.newOff"] = "New channels start disabled",
        ["live.field.summary.newOn"] = "New channels start enabled",
        ["live.field.summary.remove"] = "{count, plural, one {Unlisted channels removed after {count_text} day} other {Unlisted channels removed after {count_text} days}}",

        ["live.guide.channelsHelp"] = "Live channels match automatically by guide ID, then by name. Override individual channels on their source page.",
        ["live.guide.channelsTitle"] = "Guide channels",
        ["live.guide.gained"] = "{count, plural, one {{count_text} channel received listings.} other {{count_text} channels received listings.}}",
        ["live.guide.lost"] = "{count, plural, one {{count_text} channel was missing from the latest guide. Existing listings stay for at least a day after it first went missing; check the guide source or refresh later.} other {{count_text} channels were missing from the latest guide. Existing listings stay for at least a day after they first went missing; check the guide source or refresh later.}}",
        ["live.guide.noChannels"] = "Not refreshed yet. Refresh this guide source to load its channels.",
        ["live.guide.offHelp"] = "Guide source is disabled and won\u2019t refresh.",
        ["live.guide.onHelp"] = "Guide source is enabled and provides program listings for mapped channels.",
        ["live.guide.refreshEveryHelp"] = "How often to reload this XMLTV guide.",

        ["live.held.again"] = "Held since {since}. Stays held until a refresh returns within bounds, the address changes, or you apply it manually.",
        ["live.held.apply"] = "Apply anyway",
        ["live.held.confirm"] = "Apply",
        ["live.held.confirmRemovedAfter"] = "{count, plural, one {No channels are removed immediately. Channels still unlisted after {count_text} day of successful refreshes will be removed along with their favorites, collections, custom settings, and guide mappings.} other {No channels are removed immediately. Channels still unlisted after {count_text} days of successful refreshes will be removed along with their favorites, collections, custom settings, and guide mappings.}}",
        ["live.held.confirmRemovedNext"] = "No channels are removed immediately. At 0 days, the next refresh that omits them removes them along with their favorites, collections, custom settings, and guide mappings.",
        ["live.held.forcedFailed"] = "Refresh failed, so nothing was applied and later refreshes won\u2019t apply it automatically. Try again once the source issue is fixed.",
        ["live.held.guide"] = "Last refresh returned far fewer entries than the current guide ({channels} of {from_channels} channels and {programs} of {from_programs} programs). Held to preserve existing listings.",
        ["live.held.guideConfirmBody"] = "Silo will reload and publish the guide. If it still contains {channels} channels and {programs} programs, dropped channels keep existing listings for at least a day before clearing. This action is logged.",
        ["live.held.guideConfirmTitle"] = "Publish smaller guide?",
        ["live.held.guideExpired"] = "Latest guide contains no current or upcoming programs. Previous guide kept.",
        ["live.held.guideExpiredConfirmBody"] = "Silo will reload and publish the guide. If all programs have ended, channels keep existing listings for at least a day before clearing. This action is logged.",
        ["live.held.guideExpiredConfirmTitle"] = "Publish expired guide?",
        ["live.held.noticeTitle"] = "{count, plural, one {A refresh is held because it would remove most channels or guide data.} other {{count_text} refreshes are held because they would remove most channels or guide data.}} Held refreshes aren\u2019t applied automatically; open a source to review.",
        ["live.held.rekeyedConfirmBody"] = "Silo will reload and apply the source. If unchanged, {absent} existing channels will be marked unlisted and hidden, and {added} new channels will be added using your New channels setting. Favorites, collections, numbers, and manual guide mappings stay on the old channels; new channels start without them. This action is logged.",
        ["live.held.rekeyedConfirmTitle"] = "Apply replaced channel list?",
        ["live.held.source"] = "Last refresh would mark {absent} of {from} channels as unlisted ({to} found). Held to protect the current lineup.",
        ["live.held.sourceConfirmBody"] = "Silo will reload and apply the source. If unchanged, {absent} of {from} channels will be marked unlisted and hidden until the source lists them again. This action is logged.",
        ["live.held.sourceConfirmNew"] = "{count, plural, one {{count_text} new channel will be added using your New channels setting.} other {{count_text} new channels will be added using your New channels setting.}}",
        ["live.held.sourceConfirmTitle"] = "Mark missing channels as unlisted?",
        ["live.held.sourceRekeyed"] = "All channels were replaced ({absent} unlisted, {added} new). Held to protect the current lineup.",

        ["live.kind.guide"] = "Guide source",
        ["live.kind.playlist"] = "Playlist source",
        ["live.kind.tuner"] = "Tuner",

        ["live.lower.confirm"] = "Save and remove sooner",
        ["live.lower.confirmBody"] = "{count, plural, one {{count_text} unlisted channel is already past the new removal window. Saving resets its counter: the next refresh while enabled keeps it, and the following one removes it along with its favorites, collections, custom settings, and guide mapping.} other {{count_text} unlisted channels are already past the new removal window. Saving resets their counter: the next refresh while enabled keeps them, and the following one removes them along with their favorites, collections, custom settings, and guide mapping.}}",
        ["live.lower.confirmBodyZero"] = "{count, plural, one {At 0 days, unlisted channels are removed on the first missed refresh. Saving resets the counter for {count_text} currently unlisted channel: the next refresh keeps it, and the one after removes it along with its favorites, collections, custom settings, and guide mapping.} other {At 0 days, unlisted channels are removed on the first missed refresh. Saving resets the counter for {count_text} currently unlisted channels: the next refresh keeps them, and the one after removes them along with their favorites, collections, custom settings, and guide mapping.}}",
        ["live.lower.confirmTitle"] = "Remove unlisted channels sooner?",

        ["live.mapping.more"] = "Show more",
        ["live.mapping.noneFound"] = "No matching guide channels.",
        ["live.mapping.search"] = "Search guide channels",
        ["live.mapping.searchFailed"] = "Could not load guide channels.",

        ["live.new.duplicate.same"] = "Already added as {name}.",
        ["live.new.guideStep.body"] = "{name} was added and its channels are loading. Add a program guide to see which channels have listings before you enable them.",
        ["live.new.kind.legend"] = "Source type",
        ["live.new.kind.playlist"] = "M3U playlist",
        ["live.new.kind.playlistHelp"] = "Channel list in M3U format from a URL or server file.",
        ["live.new.kind.tuner"] = "Tuner",
        ["live.new.kind.tunerHelp"] = "Network tuner on the server\u2019s local network for antenna or cable TV.",
        ["live.new.pickTuner"] = "Select a discovered tuner, or enter its address manually.",
        ["live.new.submit"] = "Add",
        ["live.new.title"] = "Add source",
        ["live.new.tuners.added"] = "already added",
        ["live.new.tuners.again"] = "Scan again",
        ["live.new.tuners.facts"] = "{count, plural, one {{count_text} tuner \u00B7 {id}} other {{count_text} tuners \u00B7 {id}}}",
        ["live.new.tuners.legend"] = "Discovered tuners",
        ["live.new.tuners.looking"] = "Scanning for tuners\u2026",
        ["live.new.tuners.manual"] = "Enter tuner address manually",
        ["live.new.tuners.none"] = "No tuners found. You can add one by its address.",
        ["live.new.tuners.unnamed"] = "Tuner",

        ["live.numbers.confirm"] = "Renumber channels",
        ["live.numbers.confirmBody"] = "{count, plural, one {Renumbers {count_text} channel starting from {start}. Manual channel numbers are kept.} other {Renumbers {count_text} channels starting from {start} in the order they were added. Manual channel numbers are kept.}}",
        ["live.numbers.confirmTitle"] = "Renumber channels?",

        ["live.off.live"] = "Live sources are disabled. <link>Enable them in settings</link> so viewers can watch.",
        ["live.off.tv"] = "{label} is disabled. <link>Enable it in settings</link> so viewers can watch.",
        ["live.off.unavailable"] = "Live channels aren\u2019t included in this server build.",

        ["live.performance.automatic"] = "Automatic (about {seconds} s)",
        ["live.performance.channel"] = "Channel",
        ["live.performance.delay"] = "Delay behind live",
        ["live.performance.delayOf"] = "Delay behind live for {channel}",
        ["live.performance.empty"] = "No live TV channels have been watched in the last 7 days.",
        ["live.performance.fixed"] = "{seconds, plural, one {# second} other {# seconds}}",
        ["live.performance.gap"] = "Longest delivery gap",
        ["live.performance.help"] = "A longer delay reduces stalls, but viewers are further behind the live broadcast. Changes apply the next time a viewer opens the channel.",
        ["live.performance.hint"] = "Stalls without a delivery gap often come from the viewer\u2019s own connection rather than the source.",
        ["live.performance.intro"] = "Channels watched in the last 7 days, with the worst playback first.",
        ["live.performance.loadFailed"] = "Could not load channel playback data.",
        ["live.performance.noGap"] = "None",
        ["live.performance.noStalls"] = "0 stalls",
        ["live.performance.notReported"] = "Not reported",
        ["live.performance.saved"] = "Delay saved for {channel}.",
        ["live.performance.stalls"] = "Stalls",
        ["live.performance.stallsValue"] = "{count, plural, one {# stall ({seconds} s) over {hours} h watched} other {# stalls ({seconds} s total) over {hours} h watched}}",
        ["live.performance.title"] = "Playback",

        ["live.refresh.done"] = "Refresh complete.",
        ["live.refresh.failed"] = "Refresh failed. {reason}",
        ["live.refresh.guideCapped"] = "{count, plural, one {{count_text} program was skipped because a channel exceeded 500 programs per day.} other {{count_text} programs were skipped because a channel exceeded 500 programs per day.}}",
        ["live.refresh.guideDone"] = "Refresh complete: {programs} programs across {channels} channels.",
        ["live.refresh.holds"] = "Holds",
        ["live.refresh.jobQueued"] = "Waiting to start",
        ["live.refresh.jobRunning"] = "Loading source",
        ["live.refresh.last"] = "Last refresh",
        ["live.refresh.never"] = "Never",
        ["live.refresh.noAddress"] = "Set an address below before refreshing.",
        ["live.refresh.now"] = "Refresh now",
        ["live.refresh.pendingAddress"] = "Waiting to refresh the new address. Channels may be unavailable until refresh finishes.",
        ["live.refresh.readFailed"] = "Could not load latest status. Details above may be out of date.",
        ["live.refresh.removalStalled"] = "Unlisted channel cleanup is paused because recent refreshes failed or were held.",
        ["live.refresh.removed"] = "{count, plural, one {Removed {count_text} unlisted channel.} other {Removed {count_text} unlisted channels.}}",
        ["live.refresh.running"] = "Refreshing",
        ["live.refresh.schedule"] = "Refresh interval",
        ["live.refresh.sourceDone"] = "Refresh complete: {added} added, {updated} updated, {unchanged} unchanged, {absent} unlisted.",
        ["live.refresh.status"] = "Status",
        ["live.refresh.stillRunning"] = "Refresh is still running after {minutes} minutes. Stopped waiting; status above was just updated.",
        ["live.refresh.title"] = "Status",
        ["live.refresh.unknown"] = "Refresh status is no longer on record. Current state was reloaded above.",

        ["live.refreshEvery.12h"] = "Every 12 hours",
        ["live.refreshEvery.15m"] = "Every 15 minutes",
        ["live.refreshEvery.1d"] = "Every day",
        ["live.refreshEvery.1h"] = "Every hour",
        ["live.refreshEvery.6h"] = "Every 6 hours",
        ["live.refreshEvery.7d"] = "Every week",
        ["live.refreshEvery.minutes"] = "{count, plural, one {Every {count_text} minute} other {Every {count_text} minutes}}",

        ["live.rejected.duplicate"] = "{count, plural, one {{count_text} duplicate entry} other {{count_text} duplicate entries}}",
        ["live.rejected.noAddress"] = "{count, plural, one {{count_text} entry missing stream URL} other {{count_text} entries missing stream URL}}",
        ["live.rejected.noName"] = "{count, plural, one {{count_text} entry missing channel name} other {{count_text} entries missing channel name}}",
        ["live.rejected.notTransportStream"] = "{count, plural, one {{count_text} unsupported stream format} other {{count_text} unsupported stream formats}}",
        ["live.rejected.storedFile"] = "{count, plural, one {{count_text} movie or episode skipped} other {{count_text} movies and episodes skipped}}",
        ["live.rejected.unsupportedScheme"] = "{count, plural, one {{count_text} unsupported URL scheme} other {{count_text} unsupported URL schemes}}",

        ["live.source.repeatingClip"] = "This source is returning a repeating placeholder clip instead of live video. Your provider account may be expired or at its connection limit.",

        ["live.sources.add"] = "Add source",
        ["live.sources.addGuide"] = "Add guide source",
        ["live.sources.changedElsewhere"] = "This source was modified elsewhere. The list has been reloaded.",
        ["live.sources.channelSources"] = "Channel sources",
        ["live.sources.channelSourcesHelp"] = "Tuners and M3U playlists. New channels start disabled.",
        ["live.sources.channels"] = "{count, plural, one {{count_text} channel} other {{count_text} channels}}",
        ["live.sources.empty.body"] = "Add a network tuner or M3U playlist to import live channels.",
        ["live.sources.empty.title"] = "No channel sources yet",
        ["live.sources.emptyGuide.body"] = "Add an XMLTV guide URL or file to populate program listings.",
        ["live.sources.emptyGuide.title"] = "No guide sources yet",
        ["live.sources.enable"] = "Enable {name}",
        ["live.sources.guideChannels"] = "{count, plural, one {{count_text} guide channel} other {{count_text} guide channels}}",
        ["live.sources.guideSources"] = "Guide sources",
        ["live.sources.guideSourcesHelp"] = "XMLTV feeds that provide program listings. Channels without a guide still play without program info.",
        ["live.sources.loadFailed"] = "Could not load sources.",
        ["live.sources.programs"] = "{count, plural, one {{count_text} program} other {{count_text} programs}}",
        ["live.sources.streamLimit"] = "{count, plural, one {{count_text} concurrent stream} other {{count_text} concurrent streams}}",
        ["live.sources.subtitle"] = "Connect network tuners, M3U playlists, and XMLTV program guides.",

        ["live.status.failed"] = "Last refresh failed",
        ["live.status.held"] = "Held",
        ["live.status.neverRefreshed"] = "Not refreshed yet",
        ["live.status.ok"] = "Last refresh succeeded",

        ["live.steps.choose.body"] = "Open the source and enable the channels you want. Channels start disabled.",
        ["live.steps.choose.open"] = "Open {name}",
        ["live.steps.choose.title"] = "Choose channels",
        ["live.steps.connect.body"] = "Connect a local network tuner for antenna or cable, or add an M3U playlist URL or file from your TV provider.",
        ["live.steps.connect.title"] = "Connect a source",
        ["live.steps.done"] = "Done",
        ["live.steps.guide.body"] = "Add an XMLTV URL or file for program listings. Channels still play without a guide.",
        ["live.steps.guide.title"] = "Add a guide",
        ["live.steps.on.body"] = "Enable the source, then enable {label} and live sources in settings.",
        ["live.steps.on.settings"] = "Open settings",
        ["live.steps.on.title"] = "Enable streaming",
        ["live.steps.title"] = "Set up live channels",

        ["live.streams.conditional"] = "Standard, priority {priority}",
        ["live.streams.loadFailed"] = "Could not load active streams.",
        ["live.streams.noViewers"] = "No active viewers; closing shortly.",
        ["live.streams.none"] = "No active live streams.",
        ["live.streams.reserved"] = "Reserved, priority {priority}",
        ["live.streams.resting.failed"] = "{channel} (until {time}): playback failed.",
        ["live.streams.resting.heading"] = "Cooldown after failure",
        ["live.streams.resting.repeatingClip"] = "{channel} (until {time}): source is sending a repeating placeholder clip. The provider account may be expired or at its connection limit.",
        ["live.streams.resting.tooSlow"] = "{channel} (until {time}): server couldn\u2019t transcode fast enough. HEVC clients can still direct play.",
        ["live.streams.resting.tooSlowOnly"] = "{channel} (until {time}): server couldn\u2019t transcode fast enough.",
        ["live.streams.scratch"] = "Live buffer uses {used} of {budget} on disk.",
        ["live.streams.state.grace"] = "Closing",
        ["live.streams.state.ready"] = "Playing",
        ["live.streams.state.reconnecting"] = "Reconnecting",
        ["live.streams.state.starting"] = "Starting",
        ["live.streams.stop"] = "Stop",
        ["live.streams.stopConfirm.action"] = "Stop stream",
        ["live.streams.stopConfirm.body"] = "{count, plural, one {# viewer is watching {channel}.} other {# viewers are watching {channel}.}} They will be notified and can tune in again.",
        ["live.streams.stopConfirm.title"] = "Stop stream?",
        ["live.streams.stopFailed"] = "Could not stop the stream. Try again.",
        ["live.streams.stopLabel"] = "Stop {channel}",
        ["live.streams.summary"] = "Streams: {streams} \u00B7 Viewers: {viewers}",
        ["live.streams.title"] = "Active streams",
        ["live.streams.transcoding"] = "Transcoding",
        ["live.streams.unknownChannel"] = "Deleted channel",
        ["live.streams.unknownUser"] = "Unknown viewer",
        ["live.streams.watchedBy"] = "{count, plural, one {Watched by {names}} other {Watched by {names}}}",

        ["live.switch.offBody"] = "{count, plural, one {Hides its channels and stops active streams immediately. {count_text} viewer will be disconnected.} other {Hides its channels and stops active streams immediately. {count_text} viewers will be disconnected.}}",
        ["live.switch.offConfirm"] = "Disable",
        ["live.switch.offNone"] = "Hides its channels and stops active streams immediately. No one is currently watching.",
        ["live.switch.offPending"] = "Checking active viewers. Disabling this source stops all its streams immediately.",
        ["live.switch.offTitle"] = "Disable {name}?",
        ["live.switch.offUnknown"] = "Could not check active viewers. Disabling this source stops all its streams immediately.",
        ["live.switch.onBody"] = "{count, plural, one {{count_text} enabled channel will appear in the guide for permitted viewers.} other {{count_text} enabled channels will appear in the guide for permitted viewers.}}",
        ["live.switch.onConfirm"] = "Enable",
        ["live.switch.onDue"] = "{count, plural, one {{count_text} unlisted channel is past its removal window. The first refresh keeps it; the next removes it if still unlisted.} other {{count_text} unlisted channels are past their removal window. The first refresh keeps them; the next removes them if still unlisted.}}",
        ["live.switch.onNoListed"] = "None of this source\u2019s currently listed channels are enabled.",
        ["live.switch.onNone"] = "No channels are enabled yet, so nothing will appear in the guide until you enable some.",
        ["live.switch.onTitle"] = "Enable {name}?",
        ["live.switch.onUnknown"] = "Enabled channels will appear in the guide. Could not count channels right now.",

        ["live.test.capacity"] = "{count, plural, one {Supports {count_text} concurrent stream.} other {Supports {count_text} concurrent streams.}}",
        ["live.test.help"] = "Tests the saved address and counts channels without modifying anything.",
        ["live.test.model"] = "Device: {model}.",
        ["live.test.ok"] = "{count, plural, one {Connected: {count_text} channel found.} other {Connected: {count_text} channels found.}}",
        ["live.test.run"] = "Test connection",
        ["live.test.running"] = "Testing",
        ["live.test.unverified"] = "Could not verify which saved address was tested. Try again.",

        ["nav.channels"] = "Channels",

        ["setup.guideTab"] = "Guides",

        ["setup.importHint"] = "Save the source, then review and enable the channels you want.",

        ["setup.review"] = "Review channels",

        ["setup.sourceSettings"] = "Source settings",

        ["setup.sources"] = "Sources",

        ["setup.watching"] = "Active streams",

        ["tieBreak.wouldStop"] = "Would stop first",
    };

    internal static IEnumerable<string> Keys => English.Keys;

    public static string T(string key, params (string Name, object? Value)[] values) => Message(key, values);

    /// <summary>A message with a count, printed in the interface's digits.</summary>
    public static string Counted(string key, long count, params (string Name, object? Value)[] more) =>
        T(key, [("count", count), ("count_text", Number(count)), .. more]);

    /// <summary>The message split on its tags (<c>&lt;link&gt;</c>, <c>&lt;settings&gt;</c>), for an inline link; the tag is null for plain text.</summary>
    public static IReadOnlyList<(string Text, string? Tag)> Rich(string key, params (string Name, object? Value)[] values) =>
        AdminLibrariesText.Segments(Message(key, values));

    /// <summary>A count as it is read: grouped (WebUI <c>formatCount</c>).</summary>
    public static string Number(long value) => AdminText.FormatNumber(value);

    /// <summary>A number that is named and not counted, such as the first channel number (WebUI <c>numberText</c>).</summary>
    public static string Digits(long value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>How the app shows a day with its time. The app sets it, so that the account's date and time formats are followed.</summary>
    public static Func<DateTimeOffset, string> DateAndTime { get; set; } = value =>
        value.ToLocalTime().ToString("MMM d, yyyy", AppStrings.FormatCulture) + ", " + value.ToLocalTime().ToString("t", AppStrings.FormatCulture);

    /// <summary>How the app shows a time of day. The app sets it, as <see cref="DateAndTime"/>.</summary>
    public static Func<DateTimeOffset, string> TimeOfDay { get; set; } = value => value.ToLocalTime().ToString("t", AppStrings.FormatCulture);

    /// <summary>A failed request in words: the server's own sentence, or that something went wrong. It never holds an address.</summary>
    public static string Failure(Exception error) => error is ApiException api ? ReadableErrorText.Get(api, T("common.actionFailed")) : T("common.actionFailed");

    /// <summary>
    /// A file path inside a sentence: read from left to right, folder by folder, whatever language its folders and the sentence are in. A path in
    /// ASCII is itself. (WebUI <c>pathInText</c>; its isolates do nothing in WinUI, so each folder is an embedding between two marks.)
    /// </summary>
    public static string Path(string path)
    {
        if (path.All(char.IsAscii)) return path;
        var folders = path.Split('/').Select(folder => folder.All(char.IsAscii) ? folder : (IsRightToLeft(folder) ? '\u202B' : '\u202A') + folder + '\u202C');
        return '\u202A' + string.Join("\u200E/\u200E", folders) + '\u202C';
    }

    /// <summary>By the first letter that has a direction. The right-to-left scripts of the first plane are in these two ranges.</summary>
    private static bool IsRightToLeft(string text) =>
        text.FirstOrDefault(char.IsLetter) is (>= '\u0590' and <= '\u08FF') or (>= '\uFB1D' and <= '\uFEFC');

    private static string Message(string key, (string Name, object? Value)[] values)
    {
        var args = values.ToDictionary(value => value.Name, value => value.Value, StringComparer.Ordinal);
        return English.TryGetValue(key, out var pattern) ? AdminText.Format(pattern, args) : AppStrings.Get(key, args, fallback: key);
    }
}
