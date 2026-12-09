using System.Net;
using System.Text.RegularExpressions;

namespace SiloPlayer.Core.Services;

/// <summary>
/// How an MDBList list orders its titles: MDBList's ranking (its feed's default), or the order the list's owner
/// arranged by hand, which MDBList calls Custom Order (official <c>MDBListFeedOrder</c>, silo-server #5933).
/// MDBList doesn't say whether a list has one.
/// </summary>
public enum MDBListFeedOrder { Rank, Custom }

/// <summary>
/// Pure link and order rules for MDBList synced lists (official <c>web/src/lib/collections/synced.ts</c> and
/// <c>scope.ts</c>, silo-server #5933), shared by the personal and server collection editors.
/// </summary>
public static class MDBListOrder
{
    /// <summary>
    /// The feed's <c>sort</c> value for Custom Order. The server keeps a link's query for the public feed; a private
    /// list read through the MDBList API stays in rank order.
    /// </summary>
    public const string CustomOrderSort = "usort";

    private static readonly Regex LeadingSchemeAndWww = new(@"^https?://(?:www\.)?", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TrailingPartialJson = new(@"/j(?:s(?:on?)?)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>The order a stored or pasted MDBList link asks for (official <c>mdblistOrderOf</c>).</summary>
    public static MDBListFeedOrder Of(string? link) => OrderOf(Parse(link));

    /// <summary><paramref name="link"/> asking for <paramref name="order"/>; a link that already does comes back as it is (official <c>withMDBListOrder</c>).</summary>
    public static string WithOrder(string? link, MDBListFeedOrder order)
    {
        var raw = link ?? "";
        var parsed = Parse(raw);
        if (parsed is not { } url || OrderOf(url) == order) return raw;
        if (order == MDBListFeedOrder.Custom)
        {
            var first = url.Pairs.FindIndex(pair => string.Equals(pair.Key, "sort", StringComparison.Ordinal));
            if (first >= 0)
            {
                url.Pairs[first] = ("sort", CustomOrderSort);
                for (var index = url.Pairs.Count - 1; index > first; index--)
                    if (string.Equals(url.Pairs[index].Key, "sort", StringComparison.Ordinal))
                        url.Pairs.RemoveAt(index);
            }
            else
            {
                url.Pairs.Add(("sort", CustomOrderSort));
            }
        }
        else
        {
            url.Pairs.RemoveAll(pair => string.Equals(pair.Key, "sort", StringComparison.Ordinal));
        }
        var query = string.Join("&", url.Pairs.Select(pair => $"{WebUtility.UrlEncode(pair.Key)}={WebUtility.UrlEncode(pair.Value)}"));
        return url.Path + (query.Length > 0 ? "?" + query : "") + url.Fragment;
    }

    /// <summary>
    /// The order once the link changes from <paramref name="previous"/> to <paramref name="next"/>: Custom order when
    /// <paramref name="next"/> newly asks for it, the current <paramref name="order"/> while it still names the same
    /// list, the order of a saved list's <paramref name="stored"/> link when the edit comes back to that list, and
    /// MDBList ranking for any other list (official <c>orderAfterLinkChange</c>).
    /// </summary>
    public static MDBListFeedOrder AfterLinkChange(
        string? previous,
        string? next,
        MDBListFeedOrder order,
        string? stored = null)
    {
        var sameList = string.Equals(ListOf(previous), ListOf(next), StringComparison.Ordinal);
        var asked = Of(next);
        if (asked == MDBListFeedOrder.Custom && !(sameList && Of(previous) == MDBListFeedOrder.Custom))
            return MDBListFeedOrder.Custom;
        if (sameList) return order;
        return !string.IsNullOrEmpty(stored) && string.Equals(ListOf(stored), ListOf(next), StringComparison.Ordinal)
            ? Of(stored)
            : MDBListFeedOrder.Rank;
    }

    /// <summary>
    /// The MDBList link a saved list sends (official <c>sentMDBListLink</c>): <paramref name="storedLink"/> while
    /// neither its link nor its order changed; otherwise the link, cleaned when newly typed, with the chosen order
    /// put on it and its other query parameters kept.
    /// </summary>
    public static string SentSavedLink(
        string? currentLink,
        MDBListFeedOrder currentOrder,
        string? initialLink,
        MDBListFeedOrder initialOrder,
        string? storedLink)
    {
        var current = currentLink ?? "";
        var linkChanged = !string.Equals(initialLink ?? "", current, StringComparison.Ordinal);
        if (!linkChanged && initialOrder == currentOrder) return storedLink ?? "";
        var link = linkChanged ? CollectionImportPolicy.CleanMDBListLink(current) : current.Trim();
        return WithOrder(link, currentOrder);
    }

    /// <summary>
    /// The followed link of a saved MDBList collection: sync tries <c>source_config.url</c> first and falls back to
    /// <c>source_url</c> (official <c>listDraftOf</c>).
    /// </summary>
    public static string FollowedLink(string? configUrl, string? sourceUrl)
        => !string.IsNullOrWhiteSpace(configUrl) ? configUrl : sourceUrl ?? "";

    /// <summary>"mdblist.com/lists/u/top": a list link as the source card shows it (official <c>shownLink</c>).</summary>
    public static string ShownLink(string? link)
    {
        var text = (link ?? "").Trim();
        if (text.StartsWith("https://", StringComparison.Ordinal)) text = text["https://".Length..];
        else if (text.StartsWith("http://", StringComparison.Ordinal)) text = text["http://".Length..];
        if (text.EndsWith("/json", StringComparison.Ordinal)) text = text[..^"/json".Length];
        return text;
    }

    /// <summary>
    /// The list a link names, whatever its scheme, <c>www.</c>, query, fragment, case or <c>/json</c> ending,
    /// including one still being typed (<c>/j</c> to <c>/jso</c>).
    /// </summary>
    private static string ListOf(string? link)
    {
        var cleaned = CollectionImportPolicy.CleanMDBListLink(link);
        cleaned = LeadingSchemeAndWww.Replace(cleaned, "");
        cleaned = TrailingPartialJson.Replace(cleaned, "");
        return cleaned.ToLowerInvariant();
    }

    private static MDBListFeedOrder OrderOf(ParsedUrl? url)
    {
        if (url is not { } parsed) return MDBListFeedOrder.Rank;
        foreach (var pair in parsed.Pairs)
        {
            if (string.Equals(pair.Key, "sort", StringComparison.Ordinal))
                return string.Equals(pair.Value, CustomOrderSort, StringComparison.Ordinal)
                    ? MDBListFeedOrder.Custom
                    : MDBListFeedOrder.Rank;
        }
        return MDBListFeedOrder.Rank;
    }

    /// <summary>
    /// The link as a URL, or null. Earlier builds stored <c>/json</c> after the query (<c>?sort=usort/json</c>);
    /// the server drops it on sync, and so does this.
    /// </summary>
    private static ParsedUrl? Parse(string? link)
    {
        if (string.IsNullOrWhiteSpace(link)) return null;
        if (!Uri.TryCreate(link.Trim(), UriKind.Absolute, out var uri)) return null;
        var search = uri.Query;
        while (search.EndsWith("/json", StringComparison.Ordinal))
            search = search[..^"/json".Length].Trim();
        var pairs = new List<(string Key, string Value)>();
        var rawQuery = search.Length > 0 && search[0] == '?' ? search[1..] : search;
        if (rawQuery.Length > 0)
        {
            foreach (var part in rawQuery.Split('&'))
            {
                if (part.Length == 0) continue;
                var separator = part.IndexOf('=');
                var key = separator >= 0 ? part[..separator] : part;
                var value = separator >= 0 ? part[(separator + 1)..] : "";
                pairs.Add((WebUtility.UrlDecode(key), WebUtility.UrlDecode(value)));
            }
        }
        return new ParsedUrl(uri.GetLeftPart(UriPartial.Path), pairs, uri.Fragment);
    }

    private readonly record struct ParsedUrl(string Path, List<(string Key, string Value)> Pairs, string Fragment);
}
