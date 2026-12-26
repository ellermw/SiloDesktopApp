using SiloPlayer.Core.Localization;

namespace SiloPlayer.Core.Services.HomeOnNow;

/// <summary>
/// Interface text of the On Now rows. The keys are new in the official catalog (#7062), so the exact English stands in
/// while a build's catalog lacks one; a fallback is used as written, so its arguments are already filled in.
/// </summary>
public static class HomeOnNowText
{
    public static string T(string key, string english, params (string Name, object? Value)[] arguments)
        => AppStrings.Get(key, arguments.Length == 0 ? null : arguments.ToDictionary(a => a.Name, a => a.Value, StringComparer.Ordinal), english);
}

/// <summary>Where a row reads its channels from: the profile's favorites, one TV collection or one group.</summary>
public sealed record HomeOnNowSource(string Kind, string? CollectionId = null, string? Group = null)
{
    public const string Favorites = "favorites";
    public const string Collection = "collection";
    public const string GroupKind = "group";
    /// <summary>The most channels a row shows: one page of the On Now read.</summary>
    public const int MostShown = 50;

    /// <summary>Keeps only what the kind needs: the server takes each id with its own kind alone.</summary>
    public static HomeOnNowSource From(string? kind, string? collectionId, string? group) => kind switch
    {
        Collection => new(Collection, CollectionId: Text(collectionId)),
        GroupKind => new(GroupKind, Group: Text(group)),
        _ => new(Favorites),
    };

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    public bool Complete => Kind switch { Collection => CollectionId != null, GroupKind => Group != null, _ => true };

    /// <summary>The On Now read's filter.</summary>
    public string Query() => Kind switch
    {
        Collection => "collection_id=" + Uri.EscapeDataString(CollectionId ?? ""),
        GroupKind => "group=" + Uri.EscapeDataString(Group ?? ""),
        _ => "favorites_only=true",
    };

    /// <summary>The Live page's On Now on the same channels: where "See all" goes.</summary>
    public string Browse() => Kind switch
    {
        Collection when CollectionId != null => "view=on-now&collection=" + Uri.EscapeDataString(CollectionId),
        GroupKind when Group != null => "view=on-now&group=" + Uri.EscapeDataString(Group),
        Favorites => "view=on-now&show=favorites",
        _ => "view=on-now",
    };
}

/// <summary>One place on Home: one of its sections, or an On Now row.</summary>
public readonly record struct HomeOnNowPlaceSlot<TSection, TRow>(TSection? Section, TRow? Row)
    where TSection : class where TRow : class;

public static class HomeOnNowLayout
{
    /// <summary>
    /// Lays rows among a page's sections: each right after the section its <c>after</c> names, in the order given. A row
    /// with none, or whose section is not on the page, stands at the top.
    /// </summary>
    public static List<HomeOnNowPlaceSlot<TSection, TRow>> Merge<TSection, TRow>(IEnumerable<TSection> sections,
        Func<TSection, string> idOf, IEnumerable<TRow> rows, Func<TRow, string?> afterOf)
        where TSection : class where TRow : class
    {
        var list = sections.ToList();
        var ids = list.Select(idOf).ToHashSet(StringComparer.Ordinal);
        var top = new List<HomeOnNowPlaceSlot<TSection, TRow>>();
        var after = new Dictionary<string, List<TRow>>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (afterOf(row) is { } id && ids.Contains(id))
            {
                if (!after.TryGetValue(id, out var following)) after[id] = following = [];
                following.Add(row);
            }
            else top.Add(new(null, row));
        }
        foreach (var section in list)
        {
            top.Add(new(section, null));
            if (after.TryGetValue(idOf(section), out var following))
                top.AddRange(following.Select(row => new HomeOnNowPlaceSlot<TSection, TRow>(null, row)));
        }
        return top;
    }
}

public static class HomeOnNowRefresh
{
    /// <summary>A moment past the instant, so the server has moved on when it is asked.</summary>
    private static readonly TimeSpan Slack = TimeSpan.FromSeconds(1);
    /// <summary>A row is read again at most this often for having run out, however short its programs are.</summary>
    public static readonly TimeSpan MinimumGap = TimeSpan.FromSeconds(20);
    /// <summary>A row whose cards name no instant to wait for is still read this often.</summary>
    public static readonly TimeSpan Idle = TimeSpan.FromMinutes(5);

    /// <summary>When what the cards show is next out of date: the earliest end of a program on air, or the next start on an idle channel.</summary>
    public static DateTimeOffset? NextChange(IEnumerable<HomeOnNowItem> items)
    {
        DateTimeOffset? earliest = null;
        foreach (var item in items)
        {
            var at = item.Now != null ? item.Now.Program.EndAt : item.Next?.Program.StartAt;
            if (at is { } value && value != default && (earliest == null || value < earliest)) earliest = value;
        }
        return earliest;
    }

    /// <summary>The device time at which to read again. <paramref name="serverOffset"/> is server time minus device time.</summary>
    public static DateTimeOffset NextRead(IEnumerable<HomeOnNowItem> items, TimeSpan serverOffset, DateTimeOffset lastRead)
    {
        var due = NextChange(items);
        var at = due is { } change ? change - serverOffset + Slack : lastRead + Idle;
        var allowed = lastRead + MinimumGap;
        return at > allowed ? at : allowed;
    }
}
