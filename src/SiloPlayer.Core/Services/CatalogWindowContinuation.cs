using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.Home;

namespace SiloPlayer.Core.Services;

/// <summary>
/// Where the next page of one catalog result set starts, and which cards it already shows. The server pages
/// by position: its own next position is the rows it has returned, so the next seek is the rows read so far,
/// not the cards on screen. A page that repeats a card still moves the position by every row it carried.
/// </summary>
public sealed class CatalogWindowContinuation
{
    private readonly HashSet<string> _shown = new(StringComparer.Ordinal);

    /// <summary>Rows the server has returned for this result set: the next request's position.</summary>
    public int RowsRead { get; private set; }

    /// <summary>The query, filters or snapshot changed (or the read was dropped): nothing is shown or read.</summary>
    public void Reset()
    {
        _shown.Clear();
        RowsRead = 0;
    }

    /// <summary>A first page, or a whole reread window, now makes up the result set.</summary>
    public void Begin(IReadOnlyList<MediaItem> rows)
    {
        Reset();
        RowsRead = rows.Count;
        foreach (var row in rows) _shown.Add(row.ContentId);
    }

    /// <summary>
    /// Records a later page and returns the cards of it not shown yet, in the server's order. The position
    /// moves by every row returned, repeated cards included.
    /// </summary>
    public List<MediaItem> Accept(IReadOnlyList<MediaItem> rows)
    {
        RowsRead += rows.Count;
        var fresh = new List<MediaItem>(rows.Count);
        foreach (var row in rows)
            if (_shown.Add(row.ContentId)) fresh.Add(row);
        return fresh;
    }

    /// <summary>
    /// Whether more follows a page. The server always says so in <c>page.has_more</c>, and it wins when sent;
    /// a response without a page object falls back to the older inference from the total.
    /// </summary>
    public static bool HasMore(CatalogResponse response, int rowsRead)
        => response.Page is { } page
            ? page.HasMore
            : response.HasMore || (response.Items.Count > 0 && (response.Total <= 0 || rowsRead < response.Total));
}
