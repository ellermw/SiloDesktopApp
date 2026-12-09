using System.Globalization;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Auth;

namespace SiloPlayer.Core.Services;

/// <summary>Whether an allowed collection is one of the profile's personal collections or a server collection (official #5951).</summary>
public enum AllowedCollectionScope { Personal, Server }

/// <summary>One row of a profile's allowed collections.</summary>
public sealed record AllowedCollectionEntry(AllowedCollectionScope Scope, AllowedCollection Collection)
{
    /// <summary>The key a row is told apart by: a personal and a server collection never share one.</summary>
    public string Key => (Scope == AllowedCollectionScope.Server ? "server:" : "personal:") + Collection.CollectionId;
}

/// <summary>
/// The profile editor's allowed collections as the WebUI lists them (<c>AllowedTitlesSection</c>): personal and server
/// collections together, newest allowance first, each with its title count or its paused count.
/// </summary>
public static class AllowedCollectionList
{
    /// <summary>
    /// Both lists in one: newest <c>allowed_at</c> first (an unreadable time counts as the oldest), then the larger
    /// collection ID by code unit, so equal times keep a stable order.
    /// </summary>
    public static IReadOnlyList<AllowedCollectionEntry> Merge(IEnumerable<AllowedCollection>? personal, IEnumerable<AllowedCollection>? server)
        => (personal ?? []).Select(collection => new AllowedCollectionEntry(AllowedCollectionScope.Personal, collection))
            .Concat((server ?? []).Select(collection => new AllowedCollectionEntry(AllowedCollectionScope.Server, collection)))
            .OrderByDescending(entry => AllowedAtMilliseconds(entry.Collection.AllowedAt))
            .ThenByDescending(entry => entry.Collection.CollectionId, StringComparer.Ordinal)
            .ToArray();

    /// <summary>Milliseconds since the Unix epoch of an <c>allowed_at</c> time; 0 when it cannot be read (JavaScript's NaN-as-0).</summary>
    public static long AllowedAtMilliseconds(string? value)
        => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) ? time.ToUnixTimeMilliseconds() : 0;

    /// <summary>
    /// The line under a collection's name: "Server collection · 12 titles", or the paused form while a hidden or out-of-reach
    /// server collection allows nothing. A personal collection says "12 titles" and its own paused reason.
    /// </summary>
    public static string Subtitle(AllowedCollectionEntry entry)
    {
        var count = entry.Collection.ItemCount;
        var arguments = new Dictionary<string, object?>(StringComparer.Ordinal) { ["count"] = (long)count, ["count_text"] = count.ToString("N0", AppStrings.FormatCulture) };
        var text = count.ToString("N0", AppStrings.FormatCulture);
        var noun = count == 1 ? "title" : "titles";
        if (entry.Scope == AllowedCollectionScope.Server)
            return entry.Collection.Live
                ? AppStrings.Get("web.profiles.allowedTitles.serverTitleCount", arguments, $"Server collection · {text} {noun}")
                : AppStrings.Get("web.profiles.allowedTitles.serverTitleCountPaused", arguments, $"Server collection · {text} {noun} · Paused: this server collection is hidden");
        return entry.Collection.Live
            ? AppStrings.Get("web.profiles.allowedTitles.titleCount", arguments, $"{text} {noun}")
            : AppStrings.Get("web.profiles.allowedTitles.titleCountPaused", arguments, $"{text} {noun} · Paused: only a manual collection the primary profile made can allow titles");
    }
}
