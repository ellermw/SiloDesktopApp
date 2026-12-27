using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Tv;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>What the page of a channel lets an administrator type and choose (WebUI <c>ChannelDetails</c>). Empty text is "not set".</summary>
public sealed record AdminTvChannelDetails
{
    public string Name { get; init; } = "";
    public string Number { get; init; } = "";
    // Following the source is an edit even when an override already has the same text.
    internal bool ResetName { get; init; }
    internal bool ResetNumber { get; init; }
    public string Callsign { get; init; } = "";
    public string Rating { get; init; } = "";
    /// <summary>One of <see cref="AdminTvChannelDraft.Colors"/>, or empty for none.</summary>
    public string Color { get; init; } = "";
    public bool Enabled { get; init; } = true;
    /// <summary>The minimum guide duration in seconds, as typed. "0" shows every program.</summary>
    public string GuideMin { get; init; } = "300";
    /// <summary>One of <see cref="AdminTvChannelDraft.Kinds"/>, "none", or empty to have each program's kind worked out.</summary>
    public string ProgramKind { get; init; } = "";
    /// <summary>How the logo shows over the picture; null while it was never set.</summary>
    public AdminTvOnScreenLogo? ScreenLogo { get; init; }
}

/// <summary>The ratings the menu offers, as it groups them.</summary>
public sealed record AdminTvRatingGroups(IReadOnlyList<string> Movie, IReadOnlyList<string> Tv, IReadOnlyList<string> Other);

/// <summary>The form of a channel and the writes it turns into (WebUI <c>tvDrafts.ts</c>).</summary>
public static partial class AdminTvChannelDraft
{
    public const int NameLength = 200, NumberLength = 16, CallsignLength = 32;
    /// <summary>The server's limit for a channel's minimum guide duration, in seconds.</summary>
    public const int GuideMinMax = 3600;
    public const string NoKind = "none";

    public static IReadOnlyList<string> Kinds { get; } = ["movie", "series", "sports", "news", "kids", "music", "documentary", "shopping"];
    /// <summary>The colors in the order the picker shows them.</summary>
    public static IReadOnlyList<string> Colors { get; } = ["red", "orange", "amber", "green", "teal", "cyan", "blue", "indigo", "purple", "pink", "slate"];
    /// <summary>The guide durations offered by name, in seconds. Any other is typed.</summary>
    public static IReadOnlyList<int> GuideMinChoices { get; } = [0, 60, 120, 300, 600, 900, 1800, 3600];

    private static readonly string[] MovieRatings = ["G", "PG", "PG-13", "R", "NC-17"];
    private static readonly string[] TvRatings = ["TV-Y", "TV-Y7", "TV-Y7-FV", "TV-G", "TV-PG", "TV-14", "TV-MA"];

    /// <summary>A new channel as the page first shows it. Its number is filled in from the server's next free one.</summary>
    public static AdminTvChannelDetails New(string number = "") => new() { Number = number };

    public static AdminTvChannelDetails Of(AdminTvChannelRecord channel) => new()
    {
        Name = channel.Name,
        Number = channel.Number ?? "",
        Callsign = channel.Callsign ?? "",
        Rating = channel.ContentRating ?? "",
        // A color or a kind this build does not know reads as none, and is left as it is until another is chosen.
        Color = channel.Color is { } color && Colors.Contains(color) ? color : "",
        Enabled = channel.Enabled,
        GuideMin = channel.GuideMinDurationSeconds.ToString(CultureInfo.InvariantCulture),
        ProgramKind = channel.ProgramKind is { } kind && (kind == NoKind || Kinds.Contains(kind)) ? kind : "",
        ScreenLogo = channel.OnScreenLogo,
    };

    /// <summary>Only what changed. An emptied optional field is cleared with an explicit null.</summary>
    public static JsonObject Patch(AdminTvChannelDetails draft, AdminTvChannelRecord stored)
    {
        var saved = Of(stored);
        var patch = new JsonObject();
        void Text(string member, string typed, string before, bool reset = false)
        {
            if (reset || typed != before) patch[member] = typed.Length > 0 ? typed : null;
        }
        if (draft.Name.Trim() is var name && (draft.ResetName || name != saved.Name)) patch["name"] = name;
        Text("number", draft.Number.Trim(), saved.Number, draft.ResetNumber);
        Text("callsign", draft.Callsign.Trim(), saved.Callsign);
        Text("content_rating", draft.Rating.Trim(), saved.Rating);
        Text("color", draft.Color, saved.Color);
        Text("program_kind", draft.ProgramKind, saved.ProgramKind);
        if (draft.Enabled != saved.Enabled) patch["enabled"] = draft.Enabled;
        // One set up and left off is sent too: the server keeps it for when it is turned on.
        if (draft.ScreenLogo is { } logo && logo != (saved.ScreenLogo ?? AdminTvScreenLogo.Unset)) patch["on_screen_logo"] = AdminTvScreenLogo.ToJson(logo);
        // A value the server would refuse is not sent: the form says so before it saves.
        if (ParseGuideMin(draft.GuideMin) is { } seconds && seconds != stored.GuideMinDurationSeconds) patch["guide_min_duration_seconds"] = seconds;
        return patch;
    }

    /// <summary>What a creation sends: what is filled in, and nothing for what is left empty.</summary>
    public static JsonObject CreateBody(AdminTvChannelDetails draft)
    {
        var body = new JsonObject { ["name"] = draft.Name.Trim() };
        void Text(string member, string typed)
        {
            if (typed.Length > 0) body[member] = typed;
        }
        Text("number", draft.Number.Trim());
        Text("callsign", draft.Callsign.Trim());
        Text("content_rating", draft.Rating.Trim());
        Text("color", draft.Color);
        Text("program_kind", draft.ProgramKind);
        if (draft.ScreenLogo is { } logo && logo != AdminTvScreenLogo.Unset) body["on_screen_logo"] = AdminTvScreenLogo.ToJson(logo);
        body["enabled"] = draft.Enabled;
        if (ParseGuideMin(draft.GuideMin) is { } seconds) body["guide_min_duration_seconds"] = seconds;
        return body;
    }

    /// <summary>
    /// Whether what is typed cannot be a channel's number: it is digits, with one more part after a point or a dash (5, 5.1, 5-2). Empty is no number.
    /// A number the channel has or its source gives (<paramref name="known"/>) may stay as it is, whatever it looks like.
    /// </summary>
    public static bool IsBadNumber(string text, params string?[] known) =>
        text.Trim() is { Length: > 0 } number && !known.Contains(number) && !ChannelNumber().IsMatch(number);

    /// <summary>The seconds a minimum guide duration was typed as, or null when the server would not take it.</summary>
    public static int? ParseGuideMin(string text) =>
        Seconds().IsMatch(text.Trim()) && int.Parse(text.Trim(), CultureInfo.InvariantCulture) is var seconds && seconds <= GuideMinMax ? seconds : null;

    /// <summary>The duration has a name in the menu, so it needs no box.</summary>
    public static bool IsNamedGuideMin(string text) =>
        GuideMinChoices.Any(seconds => seconds.ToString(CultureInfo.InvariantCulture) == text.Trim());

    /// <summary>
    /// The ratings the library uses in their groups, the known ones in order of strictness. The channel's own is kept among them when the library no
    /// longer has it, so that opening the page never loses it.
    /// </summary>
    public static AdminTvRatingGroups GroupRatings(IEnumerable<string>? known, string stored = "")
    {
        var all = (known ?? []).Append(stored).Select(rating => rating.Trim()).Where(rating => rating.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        string[] movie = [.. MovieRatings.Where(all.Contains)];
        string[] tv = [.. TvRatings.Where(all.Contains), .. all.Where(rating => rating.StartsWith("TV-", StringComparison.OrdinalIgnoreCase) && !TvRatings.Contains(rating))];
        return new(movie, tv, [.. all.Where(rating => !movie.Contains(rating) && !tv.Contains(rating))]);
    }

    /// <summary>What a kind is called in the menu and in the closed section's line.</summary>
    public static string KindText(string kind) => kind switch
    {
        "" => AdminTvChannelPageText.T("channels.field.programKindAuto"),
        NoKind => AdminTvChannelPageText.T("channels.field.programKindNone"),
        _ => LiveStrings.Kind(kind),
    };

    public static string ColorText(string color) => AdminTvChannelPageText.T("channels.color." + (color.Length > 0 ? color : "none"));

    public static string GuideMinText(int seconds) => seconds == 0 ? AdminTvChannelPageText.T("channels.guideMin.everyProgram") : AdminTvChannelPageText.Duration(seconds);

    internal static JsonArray Ids(IEnumerable<string> ids)
    {
        var array = new JsonArray();
        foreach (var id in ids) array.Add((JsonNode?)JsonValue.Create(id));
        return array;
    }

    [GeneratedRegex(@"^[0-9]+([.-][0-9]+)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex ChannelNumber();

    [GeneratedRegex(@"^[0-9]{1,4}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Seconds();
}

/// <summary>What one administrator changed of a set that is written whole: what was added to it and what was taken away.</summary>
public sealed record AdminTvSetChange(IReadOnlyList<string> Add, IReadOnlyList<string> Remove)
{
    public bool IsEmpty => Add.Count == 0 && Remove.Count == 0;

    public static AdminTvSetChange Between(IReadOnlyCollection<string> stored, IReadOnlyCollection<string> draft) =>
        new([.. draft.Where(id => !stored.Contains(id))], [.. stored.Where(id => !draft.Contains(id))]);

    /// <summary>The set as it now stands, with this change applied to it.</summary>
    public IReadOnlyList<string> ApplyTo(IEnumerable<string> now) => [.. now.Where(id => !Remove.Contains(id)).Concat(Add).Distinct(StringComparer.Ordinal)];
}
