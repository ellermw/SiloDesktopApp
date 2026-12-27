using System.Globalization;

namespace SiloPlayer.Core.Services.Tv;

/// <summary>
/// Where the Live page is: what it is narrowed to and the view an address asks for. As text it is the WebUI's own query
/// string, which <see cref="LiveChannelRequest.Browse"/> carries to the player and back. The rules of the filters are here
/// (WebUI <c>pages/tv/LiveTV.tsx</c>): a collection and a group are one pick; favorites combine with a group but not with a
/// collection; the type of program and the search narrow anything.
/// </summary>
public sealed record LiveBrowse
{
    public static readonly LiveBrowse Everything = new();

    public string Search { get; init; } = "";
    public string? CollectionId { get; init; }
    public bool Favorites { get; init; }
    // A playback address can explicitly name the whole lineup. A plain visit instead restores the saved list.
    private bool WholeLineup { get; init; }
    public string? Group { get; init; }
    public string? Kind { get; init; }
    /// <summary>The view the address asks for; null leaves the one the profile showed last.</summary>
    public LiveView? View { get; init; }
    /// <summary>The channel and time the guide is opened at.</summary>
    public string? TargetChannelId { get; init; }
    public DateTimeOffset? TargetAt { get; init; }

    /// <summary>"All" is the one in use: no collection, favorites, group or type.</summary>
    public bool ShowsAll => CollectionId == null && !Favorites && Group == null && Kind == null;

    /// <summary>The address names a filter, so what the profile left the page on is not added to it.</summary>
    public bool NamesFilter => CollectionId != null || Favorites || Group != null;

    public TvListFilter Filter => new()
    {
        CollectionId = CollectionId,
        FavoritesOnly = Favorites,
        Group = Group,
        Kind = Kind,
        Search = string.IsNullOrWhiteSpace(Search) ? null : Search.Trim(),
    };

    /// <summary>Every channel, whatever is on. The search stays.</summary>
    public LiveBrowse All() => Untargeted() with { CollectionId = null, Favorites = false, Group = null, Kind = null };

    public LiveBrowse PickFavorites() => Untargeted() with { CollectionId = null, Favorites = true, WholeLineup = false };

    public LiveBrowse PickCollection(string id) => Untargeted() with { CollectionId = id, Favorites = false, Group = null, WholeLineup = false };

    /// <summary>Lets the collection or the favorites go and keeps the group.</summary>
    public LiveBrowse DropList() => Untargeted() with { CollectionId = null, Favorites = false };

    public LiveBrowse PickGroup(string name) => Untargeted() with { Group = name, CollectionId = null, WholeLineup = false };

    /// <summary>"All channels" in the picker: whichever of a group and a collection was picked goes.</summary>
    public LiveBrowse DropPick() => CollectionId != null ? All() : Untargeted() with { Group = null };

    public LiveBrowse PickKind(string? kind) => Untargeted() with { Kind = LiveProgramText.KnownKind(kind) };

    /// <summary>The guide at a channel and a time, in the whole list the page is narrowed to and not in the search.</summary>
    public LiveBrowse ShowInGuide(string channelId, DateTimeOffset at)
        => this with { Search = "", View = LiveView.Guide, TargetChannelId = channelId, TargetAt = at };

    private LiveBrowse Untargeted() => this with { TargetChannelId = null, TargetAt = null };

    /// <summary>Return to the list the channel was picked from, without repeating a one-shot program jump.</summary>
    public LiveBrowse ReopenGuide() => Untargeted() with { View = LiveView.Guide, WholeLineup = !NamesFilter };

    /// <summary>What the profile left the page on, on a plain visit; an address that names a filter stands as it is.</summary>
    public LiveBrowse Restore(LiveGuideChoices left)
        => NamesFilter || WholeLineup || TargetChannelId != null ? this : this with { CollectionId = left.CollectionId, Favorites = left.Favorites, Group = left.Group };

    /// <summary>What to keep of this place for the next visit.</summary>
    public LiveGuideChoices Keep(LiveGuideChoices choices) => choices with { CollectionId = CollectionId, Favorites = Favorites, Group = Group };

    public static LiveBrowse Parse(string? address)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in (address ?? "").TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var at = pair.IndexOf('=');
            var name = Unescape(at < 0 ? pair : pair[..at]);
            // The first of two wins, as in a browser.
            values.TryAdd(name, at < 0 ? "" : Unescape(pair[(at + 1)..]));
        }
        string? Value(string name) => values.TryGetValue(name, out var value) && value.Trim() is { Length: > 0 } text ? text : null;

        var group = Value("group");
        var favorites = Value("show") == "favorites";
        var target = Value("channel");
        DateTimeOffset? targetAt = DateTimeOffset.TryParse(Value("at"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) ? time : null;
        return new()
        {
            Search = TvListFilter.CapSearch(Value("q") ?? ""),
            // An address that names a collection with a group or favorites is read as the narrower.
            CollectionId = favorites || group != null ? null : Value("collection"),
            Favorites = favorites,
            WholeLineup = Value("show") == "all" && group == null && Value("collection") == null,
            Group = group,
            Kind = LiveProgramText.KnownKind(Value("type")),
            View = Value("view") switch { "grid" => LiveView.Guide, "on-now" => LiveView.OnNow, _ => null },
            TargetChannelId = targetAt == null ? null : target,
            TargetAt = target == null ? null : targetAt,
        };
    }

    public override string ToString()
    {
        var parts = new List<string>();
        void Add(string name, string? value) { if (!string.IsNullOrEmpty(value)) parts.Add(name + "=" + Uri.EscapeDataString(value)); }
        Add("q", Search.Trim());
        Add("collection", CollectionId);
        Add("show", Favorites ? "favorites" : WholeLineup && !NamesFilter ? "all" : null);
        Add("group", Group);
        Add("type", Kind);
        Add("view", View switch { LiveView.Guide => "grid", LiveView.OnNow => "on-now", _ => null });
        Add("channel", TargetChannelId);
        Add("at", TargetAt?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
        return string.Join('&', parts);
    }

    private static string Unescape(string text) => Uri.UnescapeDataString(text.Replace('+', ' '));
}
