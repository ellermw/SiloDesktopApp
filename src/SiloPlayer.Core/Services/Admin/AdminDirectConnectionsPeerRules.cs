using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>
/// The pages of one connected-devices list, in the order they were read (official <c>useInfiniteQuery</c> data of
/// <c>directConnections.ts</c>). Immutable: a read produces a new value.
/// </summary>
public sealed class AdminPeerPages
{
    public static AdminPeerPages Empty { get; } = new([]);
    public IReadOnlyList<AdminDirectConnectionPeerPage> Pages { get; }
    private IReadOnlyList<AdminDirectConnectionPeer>? _rows;

    public AdminPeerPages(IReadOnlyList<AdminDirectConnectionPeerPage> pages) => Pages = pages;

    public bool IsEmpty => Pages.Count == 0;
    public AdminDirectConnectionPeerPage? First => Pages.Count > 0 ? Pages[0] : null;
    public AdminDirectConnectionPeerPage? Last => Pages.Count > 0 ? Pages[^1] : null;

    /// <summary>The next page's cursor: the last loaded page's, if it has one.</summary>
    public string? NextCursor => Last?.NextCursor;
    public bool HasMore => !string.IsNullOrEmpty(NextCursor);

    /// <summary>The count of devices in the list: the first page's total (all devices, or those the search matches).</summary>
    public long? Total => First?.Total;

    /// <summary>The rows of every loaded page, in order. A device the pages show twice shows once, at its first place.</summary>
    public IReadOnlyList<AdminDirectConnectionPeer> Rows => _rows ??= Flatten();

    private IReadOnlyList<AdminDirectConnectionPeer> Flatten()
    {
        var seen = new HashSet<(string, string)>();
        var rows = new List<AdminDirectConnectionPeer>();
        foreach (var page in Pages)
            foreach (var peer in page.Items)
                if (seen.Add((peer.UserId, peer.DeviceId))) rows.Add(peer);
        return rows.AsReadOnly();
    }
}

/// <summary>
/// The pure rules of the connected-devices list (official <c>directConnections.ts</c>: <c>peerPaging</c>, <c>useAdminDirectConnectionPeers</c>,
/// <c>useSearchedDirectConnectionPeers</c>, <c>useDirectConnectionPeerList</c>). A replica that does not run the engine answers every read with no
/// rows and <c>engine_running: false</c>, which says nothing about the devices: such an answer never replaces or ends what the list shows.
/// </summary>
public static class AdminDirectConnectionsPeerRules
{
    /// <summary>The rows of a page (official <c>PEERS_PAGE_SIZE</c>).</summary>
    public const int PageSize = AdminDirectConnectionsApi.PeersPageSize;
    /// <summary>Search text is applied this long after the last keystroke (official <c>SEARCH_DEBOUNCE_MS</c>).</summary>
    public static readonly TimeSpan SearchDebounce = TimeSpan.FromMilliseconds(250);
    /// <summary>A search whose first page came from a replica without the engine is asked again this many times (official retry rule: <c>failures &lt; 2</c>).</summary>
    public const int SearchWithoutEngineRetries = 2;

    /// <summary>The wait before the retry after <paramref name="failures"/> failures: the query default, one second doubling (1 s, 2 s).</summary>
    public static TimeSpan SearchRetryDelay(int failures) => TimeSpan.FromMilliseconds(Math.Min(1000 * Math.Pow(2, failures), 30000));

    /// <summary>The search text the list reads for: trimmed. Empty means the live list.</summary>
    public static string NormalizeSearch(string? text) => (text ?? "").Trim();

    /// <summary>The longest search text the server accepts; the field stops there.</summary>
    public static string BoundSearch(string? text) => text is { Length: > AdminDirectConnectionsApi.MaxSearchLength } ? text[..AdminDirectConnectionsApi.MaxSearchLength] : text ?? "";

    /// <summary>
    /// The search field shows once the live list needs more than one page, and stays once shown (official <c>ConnectedDevices</c>), so it is not
    /// taken away while the administrator uses it. A search being applied keeps it too.
    /// </summary>
    public static bool SearchVisible(bool shownBefore, long? liveTotal, string? search) => shownBefore || (liveTotal ?? 0) > PageSize || NormalizeSearch(search).Length > 0;

    /// <summary>
    /// A value read over the cached one (official <c>peerPaging.structuralSharing</c>): a read that ends on a page with no rows and no engine keeps
    /// the cached pages, cursor included, so a poll keeps the rows and their depth and Load more stays to ask again.
    /// </summary>
    public static AdminPeerPages Merge(AdminPeerPages? cached, AdminPeerPages incoming) =>
        cached is { IsEmpty: false } && incoming.Last is { SaysNothing: true } ? cached : incoming;

    /// <summary>Load more: the next page appended to the list, unless it is a page that says nothing (then the list stays as it was, Load more included).</summary>
    public static AdminPeerPages Append(AdminPeerPages cached, AdminDirectConnectionPeerPage next) =>
        Merge(cached, new AdminPeerPages([.. cached.Pages, next]));

    /// <summary>
    /// Reads the loaded pages again, in order, each from the cursor the page before it just returned, up to <paramref name="depth"/> pages (official
    /// infinite-query refetch): a device that connected or left anywhere in the list shows at once, and a list that shrank stops where it now ends.
    /// <paramref name="read"/> receives the cursor (null for the first page).
    /// </summary>
    public static async Task<AdminPeerPages> ReadLoadedAsync(int depth, Func<string?, Task<AdminDirectConnectionPeerPage>> read)
    {
        var pages = new List<AdminDirectConnectionPeerPage>();
        string? cursor = null;
        for (var index = 0; index < Math.Max(1, depth); index++)
        {
            var page = await read(cursor).ConfigureAwait(false);
            pages.Add(page);
            cursor = page.NextCursor;
            if (string.IsNullOrEmpty(cursor)) break;
        }
        return new(pages.AsReadOnly());
    }

    /// <summary>
    /// The count line of the summary (official <c>DeviceCount</c>): the live first page's total, only from a paged answer of a replica that runs the
    /// engine. A replica without the engine counts nothing, which says nothing about the devices, so there is no count to show.
    /// </summary>
    public static long? SummaryCount(AdminPeerPages live) => live.First is { Paged: true, EngineRunning: true } first ? first.Total : null;

    /// <summary>
    /// Load more shows while the list has a next cursor. The count line under it ("Showing x of y") shows with it, the total being the list's own
    /// (all devices, or the search's matches).
    /// </summary>
    public static long ShownOfTotal(AdminPeerPages list) => list.Total ?? list.Rows.Count;
}
