using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;
using Text = SiloPlayer.Core.Services.Admin.AdminTvChannelsText;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>What the Type cell says: a mark and a word, a fact, a live channel's group under it, and every fact in the tooltip.</summary>
/// <param name="IsLive">A filled dot before the text; a virtual channel has a hollow square.</param>
/// <param name="Kind">The emphasized text: the kind, or how far a built schedule reaches, which says so itself.</param>
/// <param name="Fact">What follows it after a separator, or null.</param>
public sealed record AdminTvChannelType(bool IsLive, string Kind, string? Fact, string? Group, string Tooltip);

/// <summary>What a warning of the Status cell leads to.</summary>
public enum AdminTvStatusTarget { Move, Settings, Source, Channel }

public sealed record AdminTvStatusWarning(string Text, AdminTvStatusTarget Target);

/// <summary>What the Status cell says.</summary>
/// <param name="Available">Nothing keeps the channel out: it is on, and so is what it plays from.</param>
/// <param name="State">"Enabled" or "Disabled"; null for one that is on and kept out, where only the reasons show.</param>
public sealed record AdminTvChannelStatus(bool Available, string? State, IReadOnlyList<AdminTvStatusWarning> Warnings);

/// <summary>Who is watching what would be turned off.</summary>
public enum AdminTvWatchingState { Checking, Unknown, Known }

/// <summary>The texts and facts of the Channels page that depend on what the server said, without any drawing.</summary>
public static partial class AdminTvChannelsPresentation
{
    /// <summary>At most this many collections are named on a row; the rest are behind "+N".</summary>
    public const int ShownCollections = 3;

    /// <summary>
    /// A failed request in words (WebUI <c>readableErrorText</c>): the server's own sentence for an answer that explains itself, else that
    /// something went wrong. A connection that broke or a deadline has no text worth showing.
    /// </summary>
    public static string ErrorText(Exception error) => error is ApiException { ProblemType: not null } api && ApiProblemText.Display(api) is { Length: > 0 } text
        ? text : Text.T("common.actionFailed");

    /// <summary>Whether this server has no live channels at all.</summary>
    public static bool IsNotInBuild(Exception? error) => error is ApiException { StatusCode: 501 };

    /// <summary>The line under the title: the size of the lineup and its next number once both are known.</summary>
    public static string Subtitle(AdminTvListCounts? counts, string? nextNumber) => counts != null && !string.IsNullOrEmpty(nextNumber)
        ? Text.Counted("builder.list.nextNumber", counts.Total, ("on", Text.Number(counts.Available)), ("number", nextNumber))
        : Text.T("channels.subtitle");

    /// <summary>How much of the list is on screen: which rows of how many, or their number alone when the page holds them all.</summary>
    public static string ShownText(long before, int shown, long total) => shown == 0 || shown >= total
        ? Text.Counted("live.channels.matching", total)
        : Text.T("web.admin.history.pagination.range", ("from", Text.Number(before + 1)), ("to", Text.Number(before + shown)), ("total", Text.Number(total)));

    public static string LastSwitchText(AdminTvLastSwitch last) => Text.T(last.Enabled ? "channels.switch.lastOn" : "channels.switch.lastOff",
        ("when", AdminLibraryPresentation.DateTimeText(last.At)), ("changed_text", Text.Number(last.Changed)), ("failed_text", Text.Number(last.Failed)));

    /// <summary>The channel's schedule as short facts: when it was built, how many files it holds, how far ahead it reaches.</summary>
    private static IReadOnlyList<string> ScheduleFacts(AdminTvListChannel channel)
    {
        if (!channel.HasRule) return [Text.T("channels.status.noRule")];
        if (channel.Schedule is not { BuiltAt: { } built } schedule) return [Text.T("channels.status.notBuilt")];
        var facts = new List<string> { Text.T("channels.status.built", ("when", DateAndTime(built))) };
        if (schedule.CandidateCount is { } files) facts.Add(Text.Counted("channels.status.matched", files));
        facts.Add(schedule.HorizonAt is { } horizon
            ? Text.T("channels.status.horizon", ("when", DateAndTime(horizon)))
            : Text.T("channels.status.nothingScheduled"));
        return facts;
    }

    public static AdminTvChannelType Type(AdminTvListChannel channel)
    {
        if (channel.Live is { } live)
        {
            var kind = Text.T("channels.type.live");
            var group = string.IsNullOrEmpty(live.SourceGroup) ? null : live.SourceGroup;
            var tooltip = kind + Text.Separator + live.Source.Name + (group == null ? "" : Text.Separator + group);
            return new(true, kind, live.Source.Name, group, tooltip);
        }
        var word = Text.T("channels.type.scheduled");
        var facts = ScheduleFacts(channel);
        // A channel with nothing to play, or not built yet, has one fact: why.
        if (!channel.HasRule || channel.Schedule?.BuiltAt == null) return new(false, word, facts[0], null, word + Text.Separator + facts[0]);
        // The tooltip leads with what it plays, and ends with when it was built. The day is enough to scan the list by.
        var until = channel.Schedule.HorizonAt is { } horizon ? Text.T("channels.status.horizon", ("when", Day(horizon))) : facts[^1];
        return new(false, until, null, null, string.Join(Text.Separator, facts.Skip(1).Prepend(word).Append(facts[0])));
    }

    public static AdminTvChannelStatus Status(AdminTvListChannel channel, AdminTvListSettings? settings)
    {
        var warnings = new List<AdminTvStatusWarning>();
        if (channel.SharesNumber) warnings.Add(new(Text.T("channels.sharesNumber"), AdminTvStatusTarget.Move));
        var off = settings switch
        {
            { Enabled: false } => Text.T("settings.turnedOff", ("label", Text.Label)),
            { LiveEnabled: false } when channel.Live != null => Text.T("settings.turnedOff", ("label", Text.T("nav.sources"))),
            _ => null,
        };
        if (off != null) warnings.Add(new(off, AdminTvStatusTarget.Settings));
        var keptOut = off != null;
        void KeepsOut(string text, AdminTvStatusTarget target) { warnings.Add(new(text, target)); keptOut = true; }
        if (channel.Live is { } live)
        {
            if (!live.Present) KeepsOut(Text.T("channels.live.gone"), AdminTvStatusTarget.Source);
            if (!live.Source.Enabled) KeepsOut(Text.T("channels.live.sourceOff"), AdminTvStatusTarget.Source);
        }
        else if (!channel.HasRule) KeepsOut(Text.T("builder.list.stateNoRule"), AdminTvStatusTarget.Channel);
        var available = channel.Enabled && !keptOut;
        return new(available, available ? Text.T("channels.state.on") : channel.Enabled ? null : Text.T("channels.state.off"), warnings);
    }

    /// <summary>A collection's name, or its id for one this page does not know.</summary>
    public static string CollectionName(string id, IReadOnlyDictionary<string, string>? names) =>
        names != null && names.TryGetValue(id, out var name) ? name : Text.T("channels.collectionFallback", ("id", id));

    /// <summary>What a switch of everything left undone for one reason, of one source when it is one's.</summary>
    public static string SwitchFailure(AdminTvListSwitchFailure failure, IReadOnlyList<AdminTvListSource>? sources)
    {
        var source = failure.SourceId == null ? null : sources?.FirstOrDefault(row => row.Id == failure.SourceId)?.Name;
        var what = source != null
            ? Text.Counted("channels.switch.notChangedOf", failure.Count, ("source", source))
            : Text.Counted("channels.switch.notChanged", failure.Count);
        return what + " " + Text.T("channels.switch.reason." + failure.Reason switch
        {
            "changed_meanwhile" => "changedMeanwhile",
            "source_gone" => "sourceGone",
            "live_unavailable" => "liveUnavailable",
            "out_of_time" => "outOfTime",
            _ => "error",
        });
    }

    /// <summary>What a write found about a channel's schedule, in words. A warning this app does not know is left out.</summary>
    public static IReadOnlyList<string> Warnings(IEnumerable<string>? codes) => [.. (codes ?? []).Distinct(StringComparer.Ordinal).Select(code => code switch
    {
        "selector_matches_nothing" => "selectorMatchesNothing",
        "selector_truncated" => "selectorTruncated",
        "schedule_capped" => "scheduleCapped",
        "schedule_not_built" => "scheduleNotBuilt",
        "on_air_kept" => "onAirKept",
        _ => null,
    }).OfType<string>().Select(key => Text.T("warning." + key))];

    /// <summary>What the question before channels are turned off says of who is watching (WebUI <c>ChannelsOffConfirm</c>).</summary>
    public static string OffDescription(long count, AdminTvWatchingState state, int watching)
    {
        var set = count == 1 ? "live.switch.channelOff" : "live.switch.channelsOff";
        var answer = state switch
        {
            AdminTvWatchingState.Checking => Text.T(set + "Pending"),
            AdminTvWatchingState.Unknown => Text.T(set + "Unknown"),
            _ => watching > 0 ? Text.Counted(set + "Body", watching) : Text.T(set + "None"),
        };
        return count == 1 ? answer : answer + " " + Text.T("live.switch.channelsOffUndo");
    }

    private static string Day(DateTimeOffset value) => value.ToLocalTime().ToString("d", AppStrings.FormatCulture);

    private static string DateAndTime(DateTimeOffset value)
    {
        var local = value.ToLocalTime();
        return local.ToString("MMM d, yyyy", AppStrings.FormatCulture) + ", " + local.ToString("t", AppStrings.FormatCulture);
    }

    // --- The channel's tile ----------------------------------------------------

    private const string SourceLogoPath = "/api/v2/tv/channel-logos/";
    /// <summary>The one size every tile asks a source's logo for, in device pixels.</summary>
    private const int SourceLogoPixels = 128;
    /// <summary>How long a logo the server is still fetching is given before it is asked for again: this long, then twice and four times as long.</summary>
    public static IReadOnlyList<TimeSpan> LogoRetries { get; } = [TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(12)];

    /// <summary>Whether the server itself serves the logo, as the channel's source names it: it takes a size, and may answer 503 at first.</summary>
    public static bool IsSourceLogo(string url) => url.Contains(SourceLogoPath, StringComparison.Ordinal);

    /// <summary>The address to draw a logo from. An uploaded logo has one size and is drawn as it is.</summary>
    public static string LogoSource(string url) => IsSourceLogo(url)
        ? url + (url.Contains('?') ? "&" : "?") + "w=" + SourceLogoPixels.ToString(CultureInfo.InvariantCulture) : url;

    /// <summary>What names the image: a source logo's address without its query, whose signature is new on every read.</summary>
    public static string LogoIdentity(string url) => IsSourceLogo(url) && url.IndexOfAny(['?', '#']) is >= 0 and var end ? url[..end] : url;

    /// <summary>
    /// The initials a tile shows in place of a logo (WebUI <c>channelMonogram</c>): of the first two words of the part of the name that tells it from
    /// its neighbours, or the first two letters of its only word.
    /// </summary>
    public static string Monogram(string name)
    {
        var words = Words().Matches(DistinguishingPart(name));
        var letters = words.Count > 1 ? Leading(words[0].Value, 1) + Leading(words[1].Value, 1) : words.Count == 1 ? Leading(words[0].Value, 2) : "";
        return letters.Length > 0 ? AppStrings.Uppercase(letters) : "?";
    }

    private static string Leading(string text, int count)
    {
        var elements = StringInfo.GetTextElementEnumerator(text);
        var result = new StringBuilder();
        while (count-- > 0 && elements.MoveNext()) result.Append(elements.GetTextElement());
        return result.ToString();
    }

    private const string Opening = "([{<\u00AB\uFF08\u3010\u300C\u300E\u3014\uFF3B";
    private const string Closing = ")]}>\u00BB\uFF09\u3011\u300D\u300F\u3015\uFF3D";

    private static string WithoutLeadingBrackets(string text)
    {
        var rest = text.TrimStart();
        while (rest.Length > 0 && Opening.IndexOf(rest[0]) is >= 0 and var kind)
        {
            int depth = 0, end = -1;
            for (var at = 0; at < rest.Length; at++)
                if (rest[at] == Opening[kind]) depth++;
                else if (rest[at] == Closing[kind] && --depth == 0) { end = at; break; }
            // A bracket that never closes is not a bracketed part.
            if (end < 0) return rest;
            rest = rest[(end + 1)..].TrimStart();
        }
        return rest;
    }

    private static string DistinguishingPart(string name)
    {
        var pieces = name.Split('|').Where(piece => Words().IsMatch(piece)).ToList();
        while (pieces.Count > 1)
        {
            var last = pieces[^1].Trim();
            if (Words().IsMatch(WithoutLeadingBrackets(last)) && !VariantTag().IsMatch(last)) break;
            pieces.RemoveAt(pieces.Count - 1);
        }
        var part = pieces.Count > 0 ? pieces[^1] : "";
        var unbracketed = WithoutLeadingBrackets(part);
        var rest = Words().IsMatch(unbracketed) ? unbracketed : part;
        var named = RegionPrefix().Replace(rest, "");
        return Words().IsMatch(named) ? named : rest;
    }

    // A word: letters and digits, with the marks and joiners that belong to them.
    [GeneratedRegex(@"[\p{L}\p{N}][\p{L}\p{N}\p{M}\u200D]*", RegexOptions.CultureInvariant)]
    private static partial Regex Words();

    // A tag for quality or a variant of a channel, which says nothing of which channel it is.
    [GeneratedRegex(@"^(?:[UFS]?HD|SD|[248]K|HDR(?:10)?|HEVC|H\.?26[45]|(?:480|576|720|1080|2160)[pi]?|\d{2,3}\s?fps|RAW|VIP|BACKUP|\+\s?\d+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VariantTag();

    // Two letters and a colon at the start: a region before the name, as in "ZZ: Name".
    [GeneratedRegex(@"^\s*\p{L}{2}\s*:\s*(?=\S)", RegexOptions.CultureInvariant)]
    private static partial Regex RegionPrefix();
}
