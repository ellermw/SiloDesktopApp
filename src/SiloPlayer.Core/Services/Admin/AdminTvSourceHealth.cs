using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourcesText;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>Why a source needs its administrator.</summary>
public enum AdminTvAttention { None, Failing, Held, Lost }

/// <summary>How a line of a source's state is coloured.</summary>
public enum AdminTvSourceTone { Muted, Plain, Success, Warning, Failure }

/// <summary>A line of text with its colour.</summary>
public sealed record AdminTvSourceLine(string Text, AdminTvSourceTone Tone = AdminTvSourceTone.Plain);

/// <summary>What a held refresh read, beside what the source has (WebUI <c>HeldRead</c>): a source's own state, or a job's.</summary>
public sealed record AdminTvHeldRefresh(string? Code, long From, long To)
{
    public long Absent { get; init; }
    public long New { get; init; }
    public long FromPrograms { get; init; }
    public long ToPrograms { get; init; }
    public bool IsGuide { get; init; }
    /// <summary>Since when it is held; not known of a job's.</summary>
    public DateTimeOffset? Since { get; init; }
}

/// <summary>A question before a write.</summary>
public sealed record AdminTvSourceQuestion(string Title, string Description, string Confirm, bool Destructive);

/// <summary>A label with its value in the status card. A wide one takes the card's width.</summary>
public sealed record AdminTvSourceFact(string Label, IReadOnlyList<AdminTvSourceLine> Lines, bool Wide = false)
{
    /// <summary>What follows the text, muted: the part of an address that is hidden.</summary>
    public string? Hidden { get; init; }
}

/// <summary>What a test of a source says: whether it worked, the sentences on one line, and what was left out.</summary>
public sealed record AdminTvSourceTestText(bool Ok, IReadOnlyList<string> Sentences, IReadOnlyList<string> Rejected);

/// <summary>What is said about the health of a source or a guide source (WebUI <c>sourceHealth.ts</c>, <c>liveText.ts</c>, <c>RefreshPanel</c>).</summary>
public static class AdminTvSourceHealth
{
    /// <summary>Lost listings worth a notice: a guide drops a few channels in any week.</summary>
    private const double LostShare = 0.05;
    private const long LostLeast = 5;

    /// <summary>How many channels a guide's last refresh left without the listings they had; 0 for a channel source.</summary>
    public static long LostListings(AdminTvAnySource source) => (source as AdminTvGuideSourceRecord)?.ChannelsLost ?? 0;

    /// <summary>
    /// One failure does not count while the server tries again by itself. A source that is off is not read, so nothing of it does.
    /// </summary>
    public static AdminTvAttention Attention(AdminTvAnySource source)
    {
        if (!source.Enabled) return AdminTvAttention.None;
        if (source.IsHeld) return AdminTvAttention.Held;
        if (source.IsFailed) return (source.ConsecutiveFailures ?? 2) >= 2 || source.NextRetryAt == null ? AdminTvAttention.Failing : AdminTvAttention.None;
        var lost = LostListings(source);
        return lost >= LostLeast && lost >= source.ChannelCount * LostShare ? AdminTvAttention.Lost : AdminTvAttention.None;
    }

    /// <summary>
    /// A source as its status is told: the row of the list, which is read again all the time, once a refresh has finished since the page read its own.
    /// A row from before an edit made here is not newer, whatever it says.
    /// </summary>
    public static T Latest<T>(T source, IEnumerable<T>? rows) where T : AdminTvAnySource =>
        rows?.FirstOrDefault(row => row.Id == source.Id) is { } listed && listed.UpdatedAt >= source.UpdatedAt
            && (listed.LastRefreshAt ?? DateTimeOffset.MinValue) > (source.LastRefreshAt ?? DateTimeOffset.MinValue) ? listed : source;

    // --- Failures ------------------------------------------------------------------

    private static string? FailureKey(string? code) => code switch
    {
        "unreachable" => "unreachable",
        "timed_out" => "timedOut",
        "download_timed_out" => "downloadTimedOut",
        "denied" => "denied",
        "blocked_address" => "blockedAddress",
        "unsupported_format" => "unsupportedFormat",
        "too_large" => "tooLarge",
        "no_channels" => "noChannels",
        "file_not_found" => "fileNotFound",
        "store_failed" => "storeFailed",
        _ => null,
    };

    /// <summary>Why a test or a refresh failed. A failure is a code; one this app does not know reads as a source that was not reached.</summary>
    public static string FailureText(string? code) => Text.T("live.failure." + (FailureKey(code) ?? "unreachable"));

    /// <summary>
    /// Why a source's last refresh failed, and what to do where it is known; null unless its status is failed. A missing file is named, with the
    /// folder it is looked for in; an address never is.
    /// </summary>
    public static string? FailureReason(AdminTvAnySource source, string? importDir)
    {
        if (!source.IsFailed || string.IsNullOrEmpty(source.StatusCode) || source.StatusCode is "shrank" or "rekeyed" or "expired") return null;
        if (string.IsNullOrEmpty(source.MissingFile)) return FailureText(source.StatusCode);
        var file = Text.Path(source.MissingFile);
        // The settings that name the folder may not be read yet: the file is named all the same.
        var missing = !string.IsNullOrEmpty(importDir)
            ? Text.T("live.failure.fileMissing", ("file", file), ("folder", Text.Path(importDir)))
            : Text.T("live.failure.fileNotFoundTest", ("file", file));
        return missing + " " + Text.T("live.failure.fileMissingFix");
    }

    /// <summary>A source's state, by how long it has failed when it does.</summary>
    public static string StateText(AdminTvAnySource source) => source is { IsFailed: true, FailingSince: { } since } && source.ConsecutiveFailures > 1
        ? Text.T("live.failing.since", ("when", Text.DateAndTime(since)))
        : Text.T("live.status." + source.Status switch { "ok" => "ok", "failed" => "failed", "held" => "held", _ => "neverRefreshed" });

    private static AdminTvSourceTone StateTone(AdminTvAnySource source, AdminTvSourceTone otherwise) =>
        source.IsFailed ? AdminTvSourceTone.Failure : source.IsHeld ? AdminTvSourceTone.Warning : otherwise;

    /// <summary>How a source is doing, in its row: why it fails, when it last worked, and what its guide lost.</summary>
    public static IReadOnlyList<AdminTvSourceLine> RowState(AdminTvAnySource source, string? importDir)
    {
        var tone = StateTone(source, AdminTvSourceTone.Muted);
        var lines = new List<AdminTvSourceLine> { new(StateText(source), tone) };
        if (FailureReason(source, importDir) is { } reason) lines.Add(new(reason, tone));
        if (source is { IsFailed: true, LastSuccessAt: { } worked }) lines.Add(new(Text.T("live.failing.lastWorkedAt", ("when", Text.DateAndTime(worked))), AdminTvSourceTone.Muted));
        if (LostListings(source) is > 0 and var lost) lines.Add(new(Text.Counted("live.guide.lost", lost), AdminTvSourceTone.Warning));
        return lines;
    }

    // --- Words of a source ----------------------------------------------------------

    public static string KindText(AdminTvAnySource source) => Text.T(source is AdminTvSourceRecord channels ? channels.IsTuner ? "live.kind.tuner" : "live.kind.playlist" : "live.kind.guide");

    /// <summary>How often something is read again; a value the list does not offer is said in minutes.</summary>
    public static string RefreshEveryText(long seconds) => seconds switch
    {
        0 => Text.T("web.admin.tasks.row.noSchedule"),
        900 => Text.T("live.refreshEvery.15m"),
        3600 => Text.T("live.refreshEvery.1h"),
        21600 => Text.T("live.refreshEvery.6h"),
        43200 => Text.T("live.refreshEvery.12h"),
        86400 => Text.T("live.refreshEvery.1d"),
        604800 => Text.T("live.refreshEvery.7d"),
        _ => Minutes((long)Math.Round(seconds / 60d, MidpointRounding.AwayFromZero)),
    };

    private static string Minutes(long minutes) => Text.T("live.refreshEvery.minutes", ("count", minutes), ("count_text", Text.Digits(minutes)));

    /// <summary>
    /// Where a source is read from, as far as it is shown: its file, or the host of its address with dots for the rest, which can hold account
    /// details. A tuner's address is its host: nothing is left out.
    /// </summary>
    public static (string Text, string? Hidden)? Address(AdminTvAnySource source) =>
        !string.IsNullOrEmpty(source.AddressFile) ? (Text.Path(source.AddressFile), null)
        : string.IsNullOrEmpty(source.AddressOrigin) ? null
        : (source.AddressOrigin, source is AdminTvSourceRecord { IsTuner: true } ? null : Text.HiddenPath);

    /// <summary>The counts under a source's name in the list.</summary>
    public static string RowFacts(AdminTvAnySource source) => source switch
    {
        AdminTvSourceRecord channels => Text.Counted("live.channels.summary", channels.ChannelCount, ("on", Text.Number(channels.EnabledCount)), ("guide", Text.Number(channels.MappedCount)))
            + Text.Separator + Text.Counted("live.sources.streamLimit", channels.StreamLimit),
        AdminTvGuideSourceRecord guide => Text.Counted("live.sources.guideChannels", guide.ChannelCount) + Text.Separator + Text.Counted("live.sources.programs", guide.ProgramCount),
        _ => "",
    };

    /// <summary>What the status card says a source holds.</summary>
    private static string Holds(AdminTvAnySource source)
    {
        var facts = new List<string>();
        if (source is AdminTvSourceRecord channels)
        {
            facts.Add(Text.Counted("live.sources.channels", channels.PresentCount));
            if (channels.ChannelCount > channels.PresentCount) facts.Add(Text.Counted("live.detail.goneCount", channels.ChannelCount - channels.PresentCount));
            facts.Add(Text.Counted("live.sources.streamLimit", channels.StreamLimit));
        }
        else if (source is AdminTvGuideSourceRecord guide)
        {
            facts.Add(Text.Counted("live.sources.guideChannels", guide.ChannelCount));
            facts.Add(Text.Counted("live.sources.programs", guide.ProgramCount));
            if (guide.ChannelsGained is > 0 and var gained) facts.Add(Text.Counted("live.guide.gained", gained));
        }
        return string.Join(Text.Separator, facts);
    }

    /// <summary>The facts of the status card, in order. A failing source says when it last worked in place of when it was last read.</summary>
    public static IReadOnlyList<AdminTvSourceFact> StatusFacts(AdminTvAnySource source, string? importDir, DateTimeOffset now)
    {
        static AdminTvSourceFact Fact(string key, string value) => new(Text.T(key), [new(value)]);
        var never = Text.T("live.refresh.never");
        var tone = StateTone(source, AdminTvSourceTone.Plain);
        var reason = FailureReason(source, importDir);
        var status = new List<AdminTvSourceLine> { new(StateText(source), tone) };
        if (reason != null) status.Add(new(reason, tone));
        // Why it fails takes the card's width: it is a sentence, not a value.
        var facts = new List<AdminTvSourceFact> { new(Text.T("live.refresh.status"), status, Wide: reason != null) };
        if (source.IsFailed)
        {
            facts.Add(Fact("live.failing.lastWorked", source.LastSuccessAt is { } worked ? Text.DateAndTime(worked) : source.ChannelCount > 0 ? Text.None : never));
            facts.Add(Fact("live.failing.lastTried", source.LastRefreshAt is { } tried ? Text.DateAndTime(tried) : never));
            facts.Add(Fact("live.failing.nextTry", NextTry(source, now)));
        }
        else facts.Add(Fact("live.refresh.last", source.LastRefreshAt is { } last ? Text.DateAndTime(last) : never));
        facts.Add(Fact("live.refresh.schedule", RefreshEveryText(source.RefreshIntervalSeconds)));
        facts.Add(Fact("live.refresh.holds", Holds(source)));
        // A line of its own: a path in the import folder can be long.
        if (Address(source) is { } address) facts.Add(new(Text.T("live.address.label"), [new(address.Text)], Wide: true) { Hidden = address.Hidden });
        return facts;
    }

    private static string NextTry(AdminTvAnySource source, DateTimeOffset now) => source.NextRetryAt switch
    {
        // Without a planned time, only a source nothing reads by itself waits for the administrator.
        null => !source.Enabled || source.RefreshIntervalSeconds == 0 ? Text.T("live.failing.nextTryNone") : Text.None,
        { } next => next > now ? Text.DateAndTime(next) : Text.T("live.failing.nextTryNow"),
    };

    /// <summary>The sentence under the name of a source's page.</summary>
    public static string Subtitle(AdminTvAnySource source, AdminTvAnySource health) => Text.T(source switch
    {
        AdminTvGuideSourceRecord => source.Enabled ? "live.guide.onHelp" : "live.guide.offHelp",
        { Enabled: true } => "live.detail.onHelp",
        _ when health.ChannelCount > 0 => "live.detail.offHelp",
        _ => health.IsFailed ? "live.detail.newFailedHelp" : "live.detail.newHelp",
    });

    /// <summary>What is most often looked for in the settings of a source, said while they are closed.</summary>
    public static string SettingsSummary(AdminTvSourceRecord source) => string.Join(Text.Separator,
        NumberModeText(source.NumberMode),
        Text.T("live.field.summary." + source.NewChannels switch { "on" => "newOn", "groups" => "newGroups", _ => "newOff" }),
        Text.Counted("live.field.summary.remove", source.RemoveUnlistedAfterDays));

    public static string NumberModeText(string mode) => Text.T("live.field." + mode switch { "ignore" => "numbersIgnore", "list_order" => "numbersListOrder", _ => "numbersSource" });
    public static string NewChannelsText(string choice) => Text.T("live.field." + choice switch { "on" => "newChannelsOn", "groups" => "newChannelsGroups", _ => "newChannelsOff" });

    // --- Held refreshes --------------------------------------------------------------

    /// <summary>A source's held refresh, while its status is held.</summary>
    public static AdminTvHeldRefresh? Held(AdminTvAnySource source) => source switch
    {
        AdminTvSourceRecord { IsHeld: true, Held: { } held } channels => new(source.StatusCode == "rekeyed" ? "rekeyed" : "shrank", channels.PresentCount, held.Listed)
        {
            Absent = held.Absent, New = held.New, Since = held.Since,
        },
        AdminTvGuideSourceRecord { IsHeld: true, Held: { } held } guide => new(source.StatusCode == "expired" ? "expired" : "shrank", guide.ChannelCount, held.Channels)
        {
            FromPrograms = guide.ProgramCount, ToPrograms = held.Programs, IsGuide = true, Since = held.Since,
        },
        _ => null,
    };

    private static AdminTvHeldRefresh HeldBy(AdminTvSourcesJobHeld held, bool guide) => new(held.Code, held.From, held.To)
    {
        Absent = held.Absent ?? 0, New = held.New ?? 0, FromPrograms = held.FromPrograms ?? 0, ToPrograms = held.ToPrograms ?? 0, IsGuide = guide,
    };

    /// <summary>What a held refresh read, beside what the source has, in words.</summary>
    public static string HeldText(AdminTvHeldRefresh held) => held switch
    {
        { IsGuide: true, Code: "expired" } => Text.T("live.held.guideExpired"),
        { IsGuide: true } => Text.T("live.held.guide", ("channels", Text.Number(held.To)), ("from_channels", Text.Number(held.From)),
            ("programs", Text.Number(held.ToPrograms)), ("from_programs", Text.Number(held.FromPrograms))),
        { Code: "rekeyed" } => Text.T("live.held.sourceRekeyed", ("absent", Text.Number(held.Absent)), ("added", Text.Number(held.New))),
        _ => Text.T("live.held.source", ("absent", Text.Number(held.Absent)), ("from", Text.Number(held.From)), ("to", Text.Number(held.To))),
    };

    public static string HeldAgainText(AdminTvHeldRefresh held) => Text.T("live.held.again", ("since", held.Since is { } since ? Text.DateAndTime(since) : Text.None));

    /// <summary>
    /// The question before a held refresh is applied: what applying would do. A forced refresh removes no channel itself;
    /// <paramref name="removeAfterDays"/> says when those it marks unlisted go.
    /// </summary>
    public static AdminTvSourceQuestion HeldQuestion(AdminTvHeldRefresh held, long? removeAfterDays)
    {
        var expired = held is { IsGuide: true, Code: "expired" };
        var rekeyed = held is { IsGuide: false, Code: "rekeyed" };
        var (title, body) = expired ? (Text.T("live.held.guideExpiredConfirmTitle"), Text.T("live.held.guideExpiredConfirmBody"))
            : held.IsGuide ? (Text.T("live.held.guideConfirmTitle"), Text.T("live.held.guideConfirmBody", ("channels", Text.Number(held.To)), ("programs", Text.Number(held.ToPrograms))))
            : rekeyed ? (Text.T("live.held.rekeyedConfirmTitle"), Text.T("live.held.rekeyedConfirmBody", ("absent", Text.Number(held.Absent)), ("added", Text.Number(held.New))))
            : (Text.T("live.held.sourceConfirmTitle"), Text.T("live.held.sourceConfirmBody", ("absent", Text.Number(held.Absent)), ("from", Text.Number(held.From)))
                + (held.New > 0 ? " " + Text.Counted("live.held.sourceConfirmNew", held.New) : ""));
        if (!held.IsGuide && removeAfterDays is { } days)
            body += " " + (days == 0 ? Text.T("live.held.confirmRemovedNext") : Text.Counted("live.held.confirmRemovedAfter", days));
        return new(title, body, Text.T("live.held.confirm"), rekeyed || expired);
    }

    // --- Tests and jobs ---------------------------------------------------------------

    /// <summary>Why entries of a document are not channels. A reason without a text is not shown.</summary>
    public static IReadOnlyList<string> RejectedTexts(IEnumerable<AdminTvSourcesRejected>? rejected) => [.. (rejected ?? []).Select(entry => entry.Reason switch
    {
        "no_address" => Text.Counted("live.rejected.noAddress", entry.Count),
        "unsupported_scheme" => Text.Counted("live.rejected.unsupportedScheme", entry.Count),
        "not_a_transport_stream" => Text.Counted("live.rejected.notTransportStream", entry.Count),
        "stored_file" => Text.Counted("live.rejected.storedFile", entry.Count),
        "duplicate" => Text.Counted("live.rejected.duplicate", entry.Count),
        "no_name" => Text.Counted("live.rejected.noName", entry.Count),
        _ => null,
    }).OfType<string>()];

    /// <param name="file">The file the test was of, to name when it is not there.</param>
    public static AdminTvSourceTestText TestText(AdminTvSourcesTestResult result, string? file = null)
    {
        var rejected = RejectedTexts(result.Rejected);
        if (!result.Ok)
            return new(false, [result.Failure == "file_not_found" && !string.IsNullOrEmpty(file) ? Text.T("live.failure.fileNotFoundTest", ("file", Text.Path(file)))
                // The list itself was read, and one of the channels on it is refused.
                : result is { Failure: "blocked_address", ChannelCount: > 0 } ? Text.T("live.failure.blockedChannels")
                : FailureText(result.Failure)], rejected);
        var sentences = new List<string> { Text.Counted("live.test.ok", result.ChannelCount) };
        if (!string.IsNullOrEmpty(result.Model)) sentences.Add(Text.T("live.test.model", ("model", result.Model)));
        if (result.Capacity > 0) sentences.Add(Text.Counted("live.test.capacity", result.Capacity));
        return new(true, sentences, rejected);
    }

    /// <summary>
    /// What the line under the status says of a refresh: where it is while it runs, and what it did. Empty when there is nothing to say; a failure
    /// that the status above already tells is not told again.
    /// </summary>
    public static IReadOnlyList<AdminTvSourceLine> RefreshLines(AdminTvRefreshState refresh, AdminTvAnySource source)
    {
        switch (refresh.Phase)
        {
            case AdminTvRefreshPhase.Starting: return [new(Text.T("live.refresh.jobQueued"), AdminTvSourceTone.Muted)];
            case AdminTvRefreshPhase.Running: return [new(Text.T(refresh.Job?.State == "running" ? "live.refresh.jobRunning" : "live.refresh.jobQueued"), AdminTvSourceTone.Muted)];
            case AdminTvRefreshPhase.Reading: return [new(Text.T("common.loading"), AdminTvSourceTone.Muted)];
            case AdminTvRefreshPhase.Unknown when !refresh.ReadFailed: return [new(Text.T("live.refresh.unknown"))];
            case AdminTvRefreshPhase.StillRunning when !refresh.ReadFailed:
                return [new(Text.T("live.refresh.stillRunning", ("minutes", Text.Digits((long)AdminTvRefreshJob.GiveUpAfter.TotalMinutes))))];
            case AdminTvRefreshPhase.Failed when refresh.Error is { } error: return [new(Text.Failure(error), AdminTvSourceTone.Failure)];
            case AdminTvRefreshPhase.Done when refresh.Job is { } job:
                if (!refresh.ReadFailed && job.State == "failed" && !job.Forced && job.Failure is { Length: > 0 } && source.IsFailed && source.StatusCode == job.Failure) return [];
                return Outcome(job);
            default: return [];
        }
    }

    private static IReadOnlyList<AdminTvSourceLine> Outcome(AdminTvSourcesJob job)
    {
        if (job.Held is { } held) return [new(HeldText(HeldBy(held, job.Kind == "guide_refresh")), AdminTvSourceTone.Warning)];
        var lines = new List<AdminTvSourceLine>();
        if (job.State == "failed")
        {
            lines.Add(new(Text.T("live.refresh.failed", ("reason", FailureText(job.Failure))), AdminTvSourceTone.Failure));
            if (job.Forced) lines.Add(new(Text.T("live.held.forcedFailed"), AdminTvSourceTone.Failure));
        }
        else if (job.Refresh is { } refresh)
        {
            lines.Add(new(Text.T("live.refresh.sourceDone", ("added", Text.Number(refresh.Added)), ("updated", Text.Number(refresh.Updated)),
                ("unchanged", Text.Number(refresh.Unchanged)), ("absent", Text.Number(refresh.Absent)))));
            if (refresh.Removed > 0) lines.Add(new(Text.Counted("live.refresh.removed", refresh.Removed)));
            lines.AddRange(RejectedTexts(refresh.Rejected).Select(text => new AdminTvSourceLine(text, AdminTvSourceTone.Muted)));
        }
        else if (job.Publish is { } publish)
        {
            lines.Add(new(Text.T("live.refresh.guideDone", ("channels", Text.Number(publish.Channels)), ("programs", Text.Number(publish.Programs)))));
            if (publish.Capped > 0) lines.Add(new(Text.Counted("live.refresh.guideCapped", publish.Capped), AdminTvSourceTone.Muted));
        }
        else lines.Add(new(Text.T("live.refresh.done")));
        return lines;
    }
}
