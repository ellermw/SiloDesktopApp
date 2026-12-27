using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using SiloPlayer.Core.Models.Images;

namespace SiloPlayer.Core.Services;

/// <summary>
/// Adds the drawn widths to the reads that return artwork. The app says how large its window is, the server's images
/// capability says whether it takes widths; until both are known the reads are sent as they are, because the server
/// refuses a parameter it does not know. Widths are read when a request is built: a resize or a new scale keeps the
/// artwork already read until its next refresh. Safe to use from any thread.
/// </summary>
public sealed class ArtworkWidths(Func<string> currentServer)
{
    private const int RememberedCursors = 512;
    private readonly ConcurrentDictionary<string, ArtworkLadders?> _servers = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _cursorGate = new();
    // Views retain the actual snapshot/next-cursor strings returned by the API. Their bindings live as
    // long as those strings, even after the bounded value lookup (for copies) has evicted them.
    private readonly ConditionalWeakTable<string, string> _liveCursors = new();
    private readonly Dictionary<string, LinkedListNode<(string Cursor, string Query)>> _cursors = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Cursor, string Query)> _cursorOrder = new();
    private volatile ArtworkWindow? _window;

    public ArtworkWindow? Window { get => _window; set => _window = value; }
    public event Action<string, ArtworkLadders?>? CapabilitiesChanged;

    /// <summary>The server has answered that it takes no slot widths. False while nothing is known yet.</summary>
    public bool IsRefused => _servers.TryGetValue(Server, out var ladders) && ladders is null;

    private string Server => Normalize(currentServer());
    private static string Normalize(string? server) => (server ?? "").TrimEnd('/');

    /// <summary>Takes over what earlier runs learned, without replacing an answer of this run.</summary>
    public void Restore(IReadOnlyDictionary<string, ArtworkLadders>? saved)
    {
        if (saved is null) return;
        foreach (var (server, ladders) in saved)
            if (ladders is { SlotWidthParams.Count: > 0, Widths: not null }) _servers.TryAdd(Normalize(server), ladders);
    }

    /// <summary>Records a server's answer; null is a server without the document. Returns what is to be kept for it.</summary>
    public ArtworkLadders? SetCapabilities(string server, ImageCapabilities? capabilities)
    {
        var ladders = capabilities is { State: "available", Allowed: true, SlotWidthParams: { Count: > 0 } parameters }
            ? new ArtworkLadders { SlotWidthParams = parameters, Widths = capabilities.Widths ?? [] }
            : null;
        _servers[Normalize(server)] = ladders;
        CapabilitiesChanged?.Invoke(server, ladders);
        return ladders;
    }

    // Concurrent first-screen reads may all hit the same rolled-back server. Only the first starts a probe.
    internal bool Reject(string server)
    {
        var key = Normalize(server);
        if (!_servers.TryAdd(key, null))
        {
            if (!_servers.TryGetValue(key, out var known) || known is null || !_servers.TryUpdate(key, null, known)) return false;
        }
        CapabilitiesChanged?.Invoke(server, null);
        return true;
    }

    /// <summary>The widths <paramref name="surface"/> draws at now, or null before the app has a window.</summary>
    public DrawnArtwork? Drawn(ArtworkSurface surface) => _window is { } window ? ArtworkWidthSelector.Drawn(surface, window) : null;

    public string Query(ArtworkSurface surface, double? gridPosterWidth = null)
        => _window is { Width: > 0, Height: > 0 } window && _servers.TryGetValue(Server, out var ladders) && ladders is not null
            ? ArtworkWidthSelector.Query(ArtworkWidthSelector.Drawn(surface, window, gridPosterWidth), ladders, window.Scale)
            : "";

    // Grid queries carry just poster_width. Compare with the snapshot, not the previous slider
    // position: shrinking a card does not discard the larger artwork already held.
    internal bool NeedsWiderGridPosters(string? snapshot, double? gridPosterWidth)
    {
        static int Width(string query) => query.StartsWith("poster_width=", StringComparison.Ordinal) &&
            int.TryParse(query.AsSpan("poster_width=".Length), out var width) ? width : 0;

        var wanted = Width(Query(ArtworkSurface.Grid, gridPosterWidth));
        if (wanted == 0) return false;
        var previous = string.IsNullOrWhiteSpace(snapshot) ? 0 : Width(QueryFor(snapshot, ArtworkSurface.Grid));
        if (wanted <= previous) return false;
        if (previous == 0 || !_servers.TryGetValue(Server, out var ladders) || ladders is null ||
            !ladders.Widths.TryGetValue("poster", out var sizes) || sizes is not { Small: > 0, Medium: > 0, Large: > 0 }) return true;

        // The server returns the first size at least as wide as requested, then the original.
        bool Crossed(int size) => previous <= size && size < wanted;
        return Crossed(sizes.Small) || Crossed(sizes.Medium) || Crossed(sizes.Large);
    }

    public string Append(string path, ArtworkSurface surface) => Append(path, Query(surface));

    public static string Append(string path, string query)
        => query.Length == 0 ? path : path + (path.Contains('?') ? '&' : '?') + query;

    private static bool IsSlotWidth(string pair) => pair.StartsWith("poster_width=", StringComparison.Ordinal)
        || pair.StartsWith("backdrop_width=", StringComparison.Ordinal) || pair.StartsWith("logo_width=", StringComparison.Ordinal)
        || pair.StartsWith("still_width=", StringComparison.Ordinal) || pair.StartsWith("photo_width=", StringComparison.Ordinal);

    internal static string WithoutWidths(string path)
    {
        var start = path.IndexOf('?');
        if (start < 0 || !path.Contains("_width=", StringComparison.Ordinal)) return path;
        var remaining = string.Join('&', path[(start + 1)..].Split('&').Where(pair => !IsSlotWidth(pair)));
        return remaining.Length == 0 ? path[..start] : path[..(start + 1)] + remaining;
    }

    // Bind the successful request, not the proposed widths: a plain retry issues plain cursors.
    internal void RememberPage(Models.Catalog.CatalogResponse page, Uri uri)
    {
        if (page.Snapshot is null && page.Page?.NextCursor is null) return;
        var widths = uri.Query.Contains("_width=", StringComparison.Ordinal)
            ? string.Join('&', uri.Query.TrimStart('?').Split('&').Where(IsSlotWidth)) : "";
        Remember(page.Snapshot, widths);
        Remember(page.Page?.NextCursor, widths);
    }

    /// <summary>
    /// The widths of a page. A cursor is bound to the widths of the page that issued it, so a later page repeats
    /// those, whatever the window has become; a cursor nobody recorded was issued without any.
    /// </summary>
    public string QueryFor(string? cursor, ArtworkSurface surface, double? gridPosterWidth = null)
    {
        if (string.IsNullOrWhiteSpace(cursor)) return Query(surface, gridPosterWidth);
        lock (_cursorGate)
        {
            if (_cursors.TryGetValue(cursor, out var node))
            {
                _cursorOrder.Remove(node);
                _cursorOrder.AddLast(node);
            }
            return _liveCursors.TryGetValue(cursor, out var query) ? query : node?.Value.Query ?? "";
        }
    }

    public void Remember(string? cursor, string query)
    {
        if (string.IsNullOrWhiteSpace(cursor)) return;
        lock (_cursorGate)
        {
            _liveCursors.AddOrUpdate(cursor, query);
            if (_cursors.Remove(cursor, out var known)) _cursorOrder.Remove(known);
            // A page without widths needs no entry: that is what an unknown cursor means.
            if (query.Length == 0) return;
            _cursors[cursor] = _cursorOrder.AddLast((cursor, query));
            if (_cursorOrder.Count <= RememberedCursors) return;
            _cursors.Remove(_cursorOrder.First!.Value.Cursor);
            _cursorOrder.RemoveFirst();
        }
    }
}
