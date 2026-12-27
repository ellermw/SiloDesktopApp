using System.Collections.Concurrent;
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
    private readonly Dictionary<string, LinkedListNode<(string Cursor, string Query)>> _cursors = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Cursor, string Query)> _cursorOrder = new();
    private volatile ArtworkWindow? _window;

    public ArtworkWindow? Window { get => _window; set => _window = value; }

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
        return ladders;
    }

    /// <summary>The widths <paramref name="surface"/> draws at now, or null before the app has a window.</summary>
    public DrawnArtwork? Drawn(ArtworkSurface surface) => _window is { } window ? ArtworkWidthSelector.Drawn(surface, window) : null;

    public string Query(ArtworkSurface surface)
        => _window is { Width: > 0, Height: > 0 } window && _servers.TryGetValue(Server, out var ladders) && ladders is not null
            ? ArtworkWidthSelector.Query(ArtworkWidthSelector.Drawn(surface, window), ladders, window.Scale)
            : "";

    public string Append(string path, ArtworkSurface surface) => Append(path, Query(surface));

    public static string Append(string path, string query)
        => query.Length == 0 ? path : path + (path.Contains('?') ? '&' : '?') + query;

    /// <summary>
    /// The widths of a page. A cursor is bound to the widths of the page that issued it, so a later page repeats
    /// those, whatever the window has become; a cursor nobody recorded was issued without any.
    /// </summary>
    public string QueryFor(string? cursor, ArtworkSurface surface)
    {
        if (string.IsNullOrWhiteSpace(cursor)) return Query(surface);
        lock (_cursorGate)
        {
            if (!_cursors.TryGetValue(cursor, out var node)) return "";
            _cursorOrder.Remove(node);
            _cursorOrder.AddLast(node);
            return node.Value.Query;
        }
    }

    public void Remember(string? cursor, string query)
    {
        if (string.IsNullOrWhiteSpace(cursor)) return;
        lock (_cursorGate)
        {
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
