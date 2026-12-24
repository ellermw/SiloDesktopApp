using SiloPlayer.Core.Localization;

namespace SiloPlayer.Core.Services;

/// <summary>
/// The line under a catalog page's title: the exact count (official <c>pages/Catalog.tsx</c>, #6752). A library browse
/// counts titles in the person's libraries ("in library"); every other list counts results. A stored Home or library
/// row has no count.
/// </summary>
public static class CatalogCountLine
{
    /// <summary>Whether the page has the line at all, held open while the count is read.</summary>
    public static bool Reserved(string source, bool externalWatchlist) => source != "section" && !externalWatchlist;

    /// <summary>The line's text, or empty while the count is not known exactly.</summary>
    public static string Text(string source, int total, bool exact, bool externalWatchlist = false)
    {
        if (!exact || !Reserved(source, externalWatchlist)) return "";
        // The WebUI's "query" source is the desktop's "library" browse.
        return source == "library"
            ? AppStrings.Get("web.catalog.page.inLibraryCount", new Dictionary<string, object?> { ["count"] = total })
            : AppStrings.Get("web.catalog.page.resultCount", new Dictionary<string, object?> { ["count"] = total, ["shown"] = total });
    }
}
