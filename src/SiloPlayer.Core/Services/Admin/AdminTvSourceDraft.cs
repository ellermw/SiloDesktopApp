using System.Globalization;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourcesText;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>The details of a channel source as its form holds them (WebUI <c>SourceDetails</c>). Numbers are as typed.</summary>
public sealed record AdminTvSourceDraft
{
    /// <summary>How often a source is read again; 0 is only when asked.</summary>
    public static IReadOnlyList<long> RefreshChoices { get; } = [0, 900, 3600, 21600, 43200, 86400, 604800];
    /// <summary>How many groups a source may follow.</summary>
    public const int MaxFollowedGroups = 500;

    public string Name { get; init; } = "";
    public string StreamLimit { get; init; } = "";
    public long RefreshSeconds { get; init; }
    public string NumberMode { get; init; } = "source";
    /// <summary>The first number list order gives.</summary>
    public string NumberStart { get; init; } = "";
    /// <summary>What a refresh does with a channel listed for the first time.</summary>
    public string NewChannels { get; init; } = "off";
    /// <summary>The groups whose new channels arrive enabled, each once, in the server's order.</summary>
    public IReadOnlyList<string> FollowedGroups { get; init; } = [];
    /// <summary>The days a channel that is no longer listed is kept.</summary>
    public string RemoveDays { get; init; } = "";
    /// <summary>Whether refreshes that shrink the source are applied and not held.</summary>
    public bool ChangesHeavily { get; init; }
    /// <summary>Whether the server works out the kind of a program its guide does not state.</summary>
    public bool InferKinds { get; init; }

    public static AdminTvSourceDraft Of(AdminTvSourceRecord source) => new()
    {
        Name = source.Name,
        StreamLimit = Text.Digits(source.StreamLimit),
        RefreshSeconds = source.RefreshIntervalSeconds,
        NumberMode = source.NumberMode,
        NumberStart = Text.Digits(source.NumberStart),
        NewChannels = source.NewChannels,
        FollowedGroups = Followed(source.FollowedGroups ?? []),
        RemoveDays = Text.Digits(source.RemoveUnlistedAfterDays),
        ChangesHeavily = source.ChangesHeavily,
        InferKinds = source.InferProgramKinds,
    };

    /// <summary>Groups as the server keeps them: each once, in code point order.</summary>
    public static IReadOnlyList<string> Followed(IEnumerable<string> groups) => [.. groups.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    /// <summary>A choice of a list, with a stored one that is none of them.</summary>
    public static IReadOnlyList<long> RefreshChoicesWith(long current) => [.. RefreshChoices.Append(current).Distinct().Order()];

    /// <summary>
    /// What new channels do. Leaving the groups discards picks that were not saved; coming back starts from the saved list.
    /// </summary>
    public AdminTvSourceDraft WithNewChannels(string value, AdminTvSourceRecord stored) =>
        value == "groups" ? this with { NewChannels = value } : this with { NewChannels = value, FollowedGroups = Followed(stored.FollowedGroups ?? []) };

    // --- Numbers as typed --------------------------------------------------------

    public static long? ParseStreamLimit(string text) => Whole(text, 4, 1, 16);
    public static long? ParseNumberStart(string text) => Whole(text, 7, 1, 1_000_000);
    public static long? ParseRemoveDays(string text) => Whole(text, 3, 0, 365);

    private static long? Whole(string text, int digits, long least, long most)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0 || trimmed.Length > digits || !trimmed.All(char.IsAsciiDigit)) return null;
        var value = long.Parse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture);
        return value >= least && value <= most ? value : null;
    }

    // --- Against the stored source ------------------------------------------------

    /// <summary>
    /// The groups a save enables the channels of: those followed after it that were not before, while new channels follow groups. Every followed group
    /// is new when the save turns following groups on.
    /// </summary>
    public IReadOnlyList<string> NewlyFollowed(AdminTvSourceRecord stored)
    {
        if (NewChannels != "groups") return [];
        var had = stored.NewChannels == "groups" ? stored.FollowedGroups ?? [] : [];
        return [.. FollowedGroups.Where(group => !had.Contains(group, StringComparer.Ordinal))];
    }

    /// <summary>What changed, with a new address when one was typed. A number that cannot be sent is left out: it is said at its field.</summary>
    public JsonObject Patch(AdminTvSourceRecord stored, AdminTvAddressDraft address)
    {
        var patch = new JsonObject();
        if (Name.Trim() is var name && name != stored.Name) patch["name"] = name;
        if (RefreshSeconds != stored.RefreshIntervalSeconds) patch["refresh_interval_seconds"] = RefreshSeconds;
        if (NumberMode != stored.NumberMode) patch["number_mode"] = NumberMode;
        if (NewChannels != stored.NewChannels) patch["new_channels"] = NewChannels;
        // Followed groups are shown, and sent, only while new channels follow groups.
        var followed = Followed(FollowedGroups);
        if (NewChannels == "groups" && !followed.SequenceEqual(Followed(stored.FollowedGroups ?? []))) patch["followed_groups"] = AdminTvSourcesApi.Strings(followed);
        if (ParseRemoveDays(RemoveDays) is { } days && days != stored.RemoveUnlistedAfterDays) patch["remove_unlisted_after_days"] = days;
        if (ChangesHeavily != stored.ChangesHeavily) patch["changes_heavily"] = ChangesHeavily;
        if (InferKinds != stored.InferProgramKinds) patch["infer_program_kinds"] = InferKinds;
        // The first number matters in list order alone; a new one numbers again.
        if (NumberMode == "list_order" && ParseNumberStart(NumberStart) is { } start && start != stored.NumberStart) patch["number_start"] = start;
        // A tuner's limit is its tuner count, read from the device.
        if (!stored.IsTuner && ParseStreamLimit(StreamLimit) is { } limit && limit != stored.StreamLimit) patch["stream_limit"] = limit;
        if (address.Body() is not { } config) return patch;
        if (!stored.IsTuner) patch["playlist"] = config;
        else if (config["url"]?.GetValue<string>() is { Length: > 0 } url) patch["tuner"] = new JsonObject { ["base_url"] = url };
        return patch;
    }

    /// <summary>
    /// Whether a detail is edited. A number that cannot be sent is still an edit: the save says what is wrong with it.
    /// </summary>
    public bool Edits(AdminTvSourceRecord stored) =>
        Patch(stored, AdminTvAddressDraft.Keep).Count > 0
        || !stored.IsTuner && StreamLimit.Trim() != Text.Digits(stored.StreamLimit)
        || NumberMode == "list_order" && NumberStart.Trim() != Text.Digits(stored.NumberStart)
        || RemoveDays.Trim() != Text.Digits(stored.RemoveUnlistedAfterDays);

    /// <summary>The fields, for carrying the form over to a newer record.</summary>
    internal static IReadOnlyList<AdminTvDraftField<AdminTvSourceDraft>> Fields { get; } =
    [
        new("live.field.name", draft => draft.Name, (draft, from) => draft with { Name = from.Name }),
        new("live.field.streamLimit", draft => draft.StreamLimit, (draft, from) => draft with { StreamLimit = from.StreamLimit }),
        new("live.field.refreshEvery", draft => draft.RefreshSeconds, (draft, from) => draft with { RefreshSeconds = from.RefreshSeconds }),
        new("live.field.numbers", draft => draft.NumberMode, (draft, from) => draft with { NumberMode = from.NumberMode }),
        new("live.field.numberStart", draft => draft.NumberStart, (draft, from) => draft with { NumberStart = from.NumberStart }),
        new("live.field.newChannels", draft => draft.NewChannels, (draft, from) => draft with { NewChannels = from.NewChannels }),
        // A group name holds no control character, so this tells two lists apart.
        new("live.field.followedGroups", draft => string.Join('\u0001', draft.FollowedGroups.Select(group => group + "\u0002")), (draft, from) => draft with { FollowedGroups = from.FollowedGroups }),
        new("live.field.removeUnlisted", draft => draft.RemoveDays, (draft, from) => draft with { RemoveDays = from.RemoveDays }),
        new("live.field.changesHeavily", draft => draft.ChangesHeavily, (draft, from) => draft with { ChangesHeavily = from.ChangesHeavily }),
        new("live.field.inferKinds", draft => draft.InferKinds, (draft, from) => draft with { InferKinds = from.InferKinds }),
    ];
}

/// <summary>The details of a guide source as its form holds them.</summary>
public sealed record AdminTvGuideSourceDraft
{
    public string Name { get; init; } = "";
    public long RefreshSeconds { get; init; }

    public static AdminTvGuideSourceDraft Of(AdminTvGuideSourceRecord source) => new() { Name = source.Name, RefreshSeconds = source.RefreshIntervalSeconds };

    public JsonObject Patch(AdminTvGuideSourceRecord stored, AdminTvAddressDraft address)
    {
        // A guide's address is not under a member of its own.
        var patch = address.Body() ?? new JsonObject();
        if (Name.Trim() is var name && name != stored.Name) patch["name"] = name;
        if (RefreshSeconds != stored.RefreshIntervalSeconds) patch["refresh_interval_seconds"] = RefreshSeconds;
        return patch;
    }

    internal static IReadOnlyList<AdminTvDraftField<AdminTvGuideSourceDraft>> Fields { get; } =
    [
        new("live.field.name", draft => draft.Name, (draft, from) => draft with { Name = from.Name }),
        new("live.field.refreshEvery", draft => draft.RefreshSeconds, (draft, from) => draft with { RefreshSeconds = from.RefreshSeconds }),
    ];
}

/// <summary>One field of a form: what it is called, its value, and how it is taken from another draft.</summary>
internal sealed record AdminTvDraftField<TDraft>(string Label, Func<TDraft, object> Value, Func<TDraft, TDraft, TDraft> Take);

/// <summary>What a newer record did to a form, with every field named for display (WebUI <c>ReloadOutcome</c>).</summary>
/// <param name="Updated">Fields the administrator left alone that now show another value.</param>
/// <param name="Kept">Fields that still hold an unsaved edit.</param>
/// <param name="Overwrites">The kept fields that changed elsewhere too: saving replaces their value.</param>
public sealed record AdminTvReloadOutcome(IReadOnlyList<string> Updated, IReadOnlyList<string> Kept, IReadOnlyList<string> Overwrites)
{
    public string UpdatedText => Updated.Count > 0
        ? Text.T("conflict.reloaded.updated", ("fields", Localization.AppStrings.JoinList([.. Updated]))) : Text.T("conflict.reloaded.nothingUpdated");
    public string? KeptText => Kept.Count > 0 ? Text.T("conflict.reloaded.kept", ("fields", Localization.AppStrings.JoinList([.. Kept]))) : null;
    public string? OverwritesText => Overwrites.Count > 0 ? Text.T("conflict.reloaded.overwrites", ("fields", Localization.AppStrings.JoinList([.. Overwrites]))) : null;

    /// <summary>
    /// A form after a newer record, field by field: a field that was changed keeps what was entered, and one left alone takes the newer value, so
    /// that saving does not undo the other edit. <paramref name="previous"/> is the record the form was based on.
    /// </summary>
    internal static (TDraft Next, AdminTvReloadOutcome Outcome) Rebase<TDraft>(IReadOnlyList<AdminTvDraftField<TDraft>> fields, TDraft draft, TDraft previous, TDraft latest)
    {
        var next = draft;
        List<string> updated = [], kept = [], overwrites = [];
        foreach (var field in fields)
        {
            var moved = !field.Value(previous).Equals(field.Value(latest));
            if (field.Value(draft).Equals(field.Value(previous)))
            {
                next = field.Take(next, latest);
                if (moved) updated.Add(Text.T(field.Label));
            }
            else if (!field.Value(draft).Equals(field.Value(latest)))
            {
                kept.Add(Text.T(field.Label));
                if (moved) overwrites.Add(Text.T(field.Label));
            }
        }
        return (next, new(updated, kept, overwrites));
    }
}
