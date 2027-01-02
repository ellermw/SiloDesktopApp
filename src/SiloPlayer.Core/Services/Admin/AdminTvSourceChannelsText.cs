using System.Globalization;
using System.Text.RegularExpressions;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>
/// The English of the channels of a source, their guides and their dialogs: official <c>web.admin.tv.*</c> messages of silo-server
/// cd3a4e46d89a192bf62cc5f32da2b9dc5d6ee565, without that prefix. Guide filter messages are shared with <see cref="AdminTvCollectionsText"/>,
/// and other shared messages with <see cref="AdminTvChannelsText"/>.
/// </summary>
public static class AdminTvSourceChannelsText
{
    private static readonly IReadOnlyDictionary<string, string> English = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["channels.field.numberInvalid"] = "Enter a valid channel number, such as 5 or 5.1.",
        ["channels.field.programKind"] = "Program type",
        ["channels.field.programKindAuto"] = "Automatic",
        ["channels.field.programKindHelp"] = "Applies to every program.",
        ["channels.field.programKindNone"] = "No type",
        ["live.channel.changed"] = "This channel was modified while you were editing. Your changes are kept; review and save again.",
        ["live.channel.changedFields"] = "Updated elsewhere: {fields}.",
        ["live.channel.description"] = "Source name: {source}. Custom names and numbers persist across refreshes.",
        ["live.channel.gone"] = "This channel no longer exists and can’t be saved.",
        ["live.channel.listOrderHint"] = "Numbered in list order. Leave blank to auto-assign the next available number on the next refresh.",
        ["live.channel.number"] = "Number",
        ["live.channel.onOff"] = "Enabled",
        ["live.channel.saved"] = "Channel saved",
        ["live.channel.sourceNumber"] = "Source number: {number}",
        ["live.channel.title"] = "Edit {name}",
        ["live.channel.useSourceNumber"] = "Use source number",
        ["live.channels.bulkLabel"] = "Selected channels",
        ["live.channels.chooseOne"] = "Select {name}",
        ["live.channels.codecs"] = "Video {video}, audio {audio}",
        ["live.channels.column.channel"] = "Channel",
        ["live.channels.column.edit"] = "Edit",
        ["live.channels.column.guide"] = "Guide",
        ["live.channels.column.on"] = "Enabled",
        ["live.channels.edit"] = "Edit {name}",
        ["live.channels.editShort"] = "Edit",
        ["live.channels.enable"] = "Enable {name}",
        ["live.channels.gone"] = "Unlisted",
        ["live.channels.guideBehind"] = "{count, plural, one {{count_text} channel has no guide data yet. Newly added, enabled, or matched channels populate in about 5 minutes, or immediately on guide refresh.} other {{count_text} channels have no guide data yet. Newly added, enabled, or matched channels populate in about 5 minutes, or immediately on guide refresh.}}",
        ["live.channels.guideRead"] = "{count, plural, one {{count_text} channel isn’t in your guide. Map it manually or disable it.} other {{count_text} channels aren’t in your guide. Map the ones you need or disable the rest.}}",
        ["live.channels.guideRefreshFailed"] = "Guide refresh didn’t finish. Check the guide source for details.",
        ["live.channels.guideRefreshed"] = "Guide refreshed",
        ["live.channels.guideTrouble"] = "{count, plural, one {{count_text} channel has no listings, and guide source {guide} needs attention. Fix the guide source first.} other {{count_text} channels have no listings, and guide source {guide} needs attention. Fix the guide source first.}}",
        ["live.channels.keptWhileOff"] = "Unlisted (kept while source is disabled)",
        ["live.channels.loadFailed"] = "Could not load channels.",
        ["live.channels.noMatch"] = "No matching channels.",
        ["live.channels.partialRefusal"] = "{result}. Processed {confirmed} of {total} selected channels. The next batch was refused. {reason}",
        ["live.channels.partialUnknown"] = "{result}. Processed {confirmed} of {total} selected channels. The next batch may have been applied. Check the refreshed list before retrying. {reason}",
        ["live.sources.empty"] = "No live sources configured.",
        ["live.channels.none"] = "No channels yet. Select Review channels or refresh the source to load its channel list.",
        ["live.channels.refreshGuide"] = "Refresh guide now",
        ["live.channels.refreshingGuide"] = "Refreshing guide",
        ["live.channels.removedIn"] = "{count, plural, one {Unlisted (removes in {count_text} day)} other {Unlisted (removes in {count_text} days)}}",
        ["live.channels.removedNext"] = "Unlisted (due for removal)",
        ["live.channels.search"] = "Search channels",
        ["live.channels.searchPlaceholder"] = "Name, number, or group",
        ["live.channels.show"] = "Show",
        ["live.channels.showNoGuide"] = "Show unmatched",
        ["live.channels.state.all"] = "All channels",
        ["live.channels.state.byName"] = "Matched by name",
        ["live.channels.state.gone"] = "Unlisted",
        ["live.channels.state.noGuide"] = "Without guide",
        ["live.channels.state.off"] = "Disabled",
        ["live.channels.state.on"] = "Enabled",
        ["live.channels.state.sharedGuide"] = "Shared guide ID",
        ["live.channels.state.unplayable"] = "Unplayable",
        ["live.channels.state.withGuide"] = "With guide",
        ["live.channels.summary"] = "{count, plural, one {{count_text} channel · {on} enabled · {guide} with guide} other {{count_text} channels · {on} enabled · {guide} with guide}}",
        ["live.channels.title"] = "Channels",
        ["live.channels.turnedOff"] = "{count, plural, one {Disabled {count_text} channel} other {Disabled {count_text} channels}}",
        ["live.channels.turnedOn"] = "{count, plural, one {Enabled {count_text} channel} other {Enabled {count_text} channels}}",
        ["live.channels.unplayable"] = "Unplayable",
        ["live.channels.unplayableBySource"] = "Marked unplayable by source.",
        ["live.channels.unplayableSince"] = "Marked unplayable {when}. Retries after 24 hours or when the source updates it.",
        ["live.field.followedGroupsLoadFailed"] = "Could not load groups.",
        ["live.field.name"] = "Name",
        ["live.field.nameRequired"] = "Enter a name.",
        ["live.groupCollection.copy"] = "Add once",
        ["live.groupCollection.copyHelp"] = "Starts with the channels that are on now, and nothing after that.",
        ["live.groupCollection.how"] = "Collection type",
        ["live.groupCollection.link"] = "Keep in sync",
        ["live.groupCollection.linkHelp"] = "Channels the source adds to this group later join by themselves.",
        ["live.groupCollection.made"] = "Created {name}",
        ["live.groupCollection.newChannels"] = "Only channels that are on are included. You can add more channels and groups on the collection’s page.",
        ["live.groupCollection.open"] = "Create collection from group",
        ["live.groupCollection.submit"] = "Create collection",
        ["live.groupCollection.title"] = "Create collection from {group}",
        ["live.held.guide"] = "Last refresh returned far fewer entries than the current guide ({channels} of {from_channels} channels and {programs} of {from_programs} programs). Held to preserve existing listings.",
        ["live.held.guideExpired"] = "Latest guide contains no current or upcoming programs. Previous guide kept.",
        ["live.mapping.auto"] = "Match automatically",
        ["live.mapping.autoHelp"] = "Matches by guide ID, then by name, on every refresh.",
        ["live.mapping.chosen"] = "Selected:",
        ["live.mapping.legend"] = "Guide",
        ["live.mapping.more"] = "Show more",
        ["live.mapping.noGuideSources"] = "Add a guide source first.",
        ["live.mapping.noneFound"] = "No matching guide channels.",
        ["live.mapping.now"] = "Current: {how}",
        ["live.mapping.off"] = "No guide",
        ["live.mapping.offHelp"] = "Shows no program listings in the guide.",
        ["live.mapping.pick"] = "Select guide channel",
        ["live.mapping.pickHelp"] = "Keeps this mapping across source refreshes.",
        ["live.mapping.pickOne"] = "Select a guide channel.",
        ["live.mapping.placeholder.1h"] = "1-hour slots",
        ["live.mapping.placeholder.2h"] = "2-hour slots",
        ["live.mapping.placeholder.30m"] = "30-minute slots",
        ["live.mapping.placeholder.4h"] = "4-hour slots",
        ["live.mapping.placeholder.help"] = "Shows a single “No listings” entry when no guide data is available. Choose Show nothing to leave gaps empty.",
        ["live.mapping.placeholder.label"] = "Empty guide placeholders",
        ["live.mapping.placeholder.minutes"] = "{count, plural, one {{count_text}-minute slots} other {{count_text}-minute slots}}",
        ["live.mapping.placeholder.none"] = "Show nothing",
        ["live.mapping.search"] = "Search guide channels",
        ["live.mapping.searchFailed"] = "Could not load guide channels.",
        ["live.mapping.source"] = "Guide source",
        ["live.mapping.timing"] = "Changes appear in the guide in about 5 minutes.",
        ["live.match.guideId"] = "Matched by guide ID",
        ["live.match.name"] = "Matched by name",
        ["live.match.none"] = "No match",
        ["live.match.off"] = "No guide",
        ["live.match.override"] = "Manual",
        ["live.match.sharedGuideId"] = "Shared guide ID",
        ["live.match.sharedGuideIdReason"] = "This guide ID is shared by unrelated channels, so automatic matching was skipped. Select a guide channel manually.",
        ["live.steps.choose.open"] = "Open {name}",
        ["live.suggest.allGuides"] = "All guides",
        ["live.suggest.changed"] = "This channel was modified elsewhere. Review and select again.",
        ["live.suggest.choose"] = "Select match",
        ["live.suggest.current"] = "Current",
        ["live.suggest.heading"] = "Suggested guide channels",
        ["live.suggest.loadFailed"] = "Could not load suggestions.",
        ["live.suggest.none"] = "No close matches found. Try searching above.",
        ["live.suggest.open"] = "Select guide for {name}",
        ["live.suggest.partial"] = "A guide is too large for name matching; only exact guide ID matches are shown from it.",
        ["live.suggest.picked"] = "{name} mapped to {guide}. Listings appear in about 5 minutes.",
        ["live.suggest.reason.guideId"] = "Guide ID match",
        ["live.suggest.reason.sameName"] = "Exact name",
        ["live.suggest.reason.similar"] = "Similar name",
        ["live.suggest.sharedGuideId"] = "Guide ID is shared with other channels, so it isn’t suggested automatically.",
        ["live.suggest.title"] = "Guide for {name}",
    };

    internal static IEnumerable<string> Keys => English.Keys;

    public static string T(string key, params (string Name, object? Value)[] values) => English.TryGetValue(key, out var pattern)
        ? AdminText.Format(pattern, values.ToDictionary(value => value.Name, value => value.Value, StringComparer.Ordinal))
        : key.StartsWith("collections.filter.", StringComparison.Ordinal) || key == "collections.create.visibility.grantedOnly" ? AdminTvCollectionsText.T(key, values)
        : AdminTvChannelsText.T(key, values);

    /// <summary>A message with a count, printed in the interface's digits.</summary>
    public static string Counted(string key, long count, params (string Name, object? Value)[] more) =>
        T(key, [("count", count), ("count_text", Number(count)), .. more]);

    public static string Number(long value) => AdminText.FormatNumber(value);

    /// <summary>How the app shows a day with its time. The app sets it, so that the account's date and time formats are followed.</summary>
    public static Func<DateTimeOffset, string> DateAndTime { get; set; } = value =>
        value.ToLocalTime().ToString("MMM d, yyyy", AppStrings.FormatCulture) + ", " + value.ToLocalTime().ToString("t", AppStrings.FormatCulture);
}

/// <summary>The texts and rules of a source's channels that depend on what the server said, without any drawing.</summary>
public static partial class AdminTvSourceChannelsPresentation
{
    private const long SecondsADay = 86_400;

    public static string Summary(AdminTvSourceChannelsSource source) => AdminTvSourceChannelsText.Counted("live.channels.summary", source.ChannelCount,
        ("on", AdminTvSourceChannelsText.Number(source.EnabledCount)), ("guide", AdminTvSourceChannelsText.Number(source.MappedCount)));

    public static string StateText(AdminTvSourceChannelState state) => AdminTvSourceChannelsText.T("live.channels.state." + state switch
    {
        AdminTvSourceChannelState.On => "on",
        AdminTvSourceChannelState.Off => "off",
        AdminTvSourceChannelState.WithGuide => "withGuide",
        AdminTvSourceChannelState.NoGuide => "noGuide",
        AdminTvSourceChannelState.ByName => "byName",
        AdminTvSourceChannelState.SharedGuide => "sharedGuide",
        AdminTvSourceChannelState.Gone => "gone",
        AdminTvSourceChannelState.Unplayable => "unplayable",
        _ => "all",
    });

    /// <summary>
    /// What a channel the source no longer lists is marked with, and when it is removed; null for one it lists. Nothing is counted down while the
    /// source is off: its time off does not count.
    /// </summary>
    public static string? GoneText(AdminTvSourceChannel channel, bool sourceEnabled)
    {
        if (channel.Present) return null;
        if (channel.RemovalInSeconds is not { } left) return AdminTvSourceChannelsText.T("live.channels.gone");
        if (!sourceEnabled) return AdminTvSourceChannelsText.T("live.channels.keptWhileOff");
        return left <= 0 ? AdminTvSourceChannelsText.T("live.channels.removedNext")
            : AdminTvSourceChannelsText.Counted("live.channels.removedIn", (left + SecondsADay - 1) / SecondsADay);
    }

    /// <summary>What an unplayable channel is made of, and since when it is known; null for one that can be played.</summary>
    public static (string Codecs, string When)? UnplayableText(AdminTvSourceChannel channel) => string.IsNullOrEmpty(channel.UnsupportedReason) ? null :
    (
        AdminTvSourceChannelsText.T("live.channels.codecs", ("video", CodecName(channel.VideoCodec)), ("audio", CodecName(channel.AudioCodec))),
        channel.UnsupportedSince is { } since
            ? AdminTvSourceChannelsText.T("live.channels.unplayableSince", ("when", AdminTvSourceChannelsText.DateAndTime(since)))
            : AdminTvSourceChannelsText.T("live.channels.unplayableBySource")
    );

    /// <summary>A codec as people write it (WebUI <c>codecName</c>); a dash for one that is not known.</summary>
    public static string CodecName(string? codec) => codec switch
    {
        null or "" => AdminTvChannelsText.None,
        "h264" => "H.264",
        "mpeg2video" => "MPEG-2",
        "mpeg1video" => "MPEG-1",
        "aac_latm" => "AAC (LATM)",
        "ac3" => "AC-3",
        "eac3" => "E-AC-3",
        "opus" => "Opus",
        _ => codec.ToUpperInvariant(),
    };

    /// <summary>What a channel's match is called; a value this app does not know is no match.</summary>
    public static string MatchText(string match) => AdminTvSourceChannelsText.T("live.match." + match switch
    {
        "override" => "override",
        "guide_id" => "guideId",
        "name" => "name",
        "shared_guide_id" => "sharedGuideId",
        "off" => "off",
        _ => "none",
    });

    /// <summary>Why a channel has its match, where the label alone does not say.</summary>
    public static string? MatchReason(string match) => match == "shared_guide_id" ? AdminTvSourceChannelsText.T("live.match.sharedGuideIdReason") : null;

    /// <summary>Why a guide channel is suggested; null for one a search found.</summary>
    public static string? ReasonText(string? reason) => reason switch
    {
        null => null,
        "guide_id" => AdminTvSourceChannelsText.T("live.suggest.reason.guideId"),
        "same_name" => AdminTvSourceChannelsText.T("live.suggest.reason.sameName"),
        _ => AdminTvSourceChannelsText.T("live.suggest.reason.similar"),
    };

    /// <summary>What a held guide refresh read, beside what the guide has.</summary>
    public static string HeldText(AdminTvGuideRefreshHeld held) => held.Code == "expired" ? AdminTvSourceChannelsText.T("live.held.guideExpired")
        : AdminTvSourceChannelsText.T("live.held.guide",
            ("channels", AdminTvSourceChannelsText.Number(held.To)), ("from_channels", AdminTvSourceChannelsText.Number(held.From)),
            ("programs", AdminTvSourceChannelsText.Number(held.ToPrograms)), ("from_programs", AdminTvSourceChannelsText.Number(held.FromPrograms)));

    // --- The editor's menus and rules -------------------------------------------------

    /// <summary>What every program of a channel can be said to be, in the order offered: worked out (empty), a kind, or no kind.</summary>
    public static IReadOnlyList<string> ProgramKinds { get; } = ["", "movie", "series", "sports", "news", "kids", "music", "documentary", "shopping", "none"];

    /// <summary>A stored kind as the menu shows it; one this app does not know shows as worked out.</summary>
    public static string KnownKind(string? kind) => kind != null && ProgramKinds.Contains(kind) ? kind : "";

    public static string KindText(string kind) => kind switch
    {
        "" => AdminTvSourceChannelsText.T("channels.field.programKindAuto"),
        "none" => AdminTvSourceChannelsText.T("channels.field.programKindNone"),
        _ => AppStrings.Get("web.tv.kind." + kind, fallback: char.ToUpperInvariant(kind[0]) + kind[1..]),
    };

    /// <summary>How long the slots are that a channel shows where it has no guide data; the length it has is offered too.</summary>
    public static IReadOnlyList<long> PlaceholderChoices(long current) => [.. new long[] { 0, 1800, 3600, 7200, 14400, current }.Distinct().Order()];

    public static string PlaceholderText(long seconds) => seconds switch
    {
        0 => AdminTvSourceChannelsText.T("live.mapping.placeholder.none"),
        1800 => AdminTvSourceChannelsText.T("live.mapping.placeholder.30m"),
        3600 => AdminTvSourceChannelsText.T("live.mapping.placeholder.1h"),
        7200 => AdminTvSourceChannelsText.T("live.mapping.placeholder.2h"),
        14400 => AdminTvSourceChannelsText.T("live.mapping.placeholder.4h"),
        _ => AdminTvSourceChannelsText.Counted("live.mapping.placeholder.minutes", (long)Math.Round(seconds / 60d, MidpointRounding.AwayFromZero)),
    };

    /// <summary>
    /// Whether what is typed cannot be a channel's number (WebUI <c>isBadChannelNumber</c>): it is digits, with one more part after a point or a
    /// dash. Empty is no number. A number the channel has or its source gives may stay as it is, whatever it looks like.
    /// </summary>
    public static bool IsBadNumber(string text, params string?[] known)
    {
        var number = text.Trim();
        return number.Length > 0 && !known.Contains(number) && !ChannelNumber().IsMatch(number);
    }

    [GeneratedRegex(@"^[0-9]+([.-][0-9]+)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex ChannelNumber();

    /// <summary>What a refused write says of its fields, by the member it names (WebUI <c>tvFieldErrors</c>), without the item of a bulk edit.</summary>
    public static IReadOnlyDictionary<string, string> Refusals(Exception error)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var field in (error as ApiException)?.FieldErrors ?? [])
        {
            if (field.Location?.StartsWith("body.", StringComparison.Ordinal) != true) continue;
            var name = field.Location["body.".Length..];
            if (name.StartsWith("items[0].", StringComparison.Ordinal)) name = name["items[0].".Length..];
            if (name.Length > 0) fields.TryAdd(name, ApiProblemText.FieldDetail(field));
        }
        return fields;
    }

    /// <summary>Whether a write was refused because the record changed since it was read.</summary>
    internal static bool IsConflict(Exception error) => error is ApiException { StatusCode: 412 };

    /// <summary>Why a collection could not be made: its name, that there are as many as the server holds, or the server's own words.</summary>
    internal static string CollectionRefusal(Exception error) => Refusals(error).TryGetValue("name", out var detail) && detail.Length > 0 ? detail
        : error is ApiException { StatusCode: 409 } ? AdminTvSourceChannelsText.T("collections.limitReached") : AdminTvChannelsPresentation.ErrorText(error);
}
