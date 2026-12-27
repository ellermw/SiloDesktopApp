using System.Text.Json;
using SiloPlayer.Core.Models.Settings;

namespace SiloPlayer.Core.Services;

/// <summary>
/// The sidebar's pins as entries of nav.shortcuts (official web/src/hooks/queries/sidebarPins.ts): the section and
/// collection shortcuts that name a library. Library shortcuts and global collections are not listed under a library.
/// </summary>
public static class SidebarShortcutPins
{
    public static IEnumerable<PrimaryMenuItem> Rows(IEnumerable<PrimaryMenuItem> shortcuts) =>
        shortcuts.Where(item => item.Type is "section" or "collection" && item.LibraryId is > 0);

    public static string TargetId(PrimaryMenuItem item) =>
        (item.Type == "section" ? item.SectionId : item.CollectionId) ?? "";

    public static PrimaryMenuItem Shortcut(int libraryId, string type, string id, string label)
    {
        var section = string.Equals(type, "section", StringComparison.OrdinalIgnoreCase);
        // The server refuses a blank label and one over 256 characters.
        var name = string.IsNullOrWhiteSpace(label) ? id : label;
        if (name.Length > 256) name = name[..(char.IsHighSurrogate(name[255]) ? 255 : 256)];
        return new PrimaryMenuItem
        {
            Type = section ? "section" : "collection",
            LibraryId = libraryId,
            SectionId = section ? id : null,
            CollectionId = section ? null : id,
            Label = name,
        };
    }

    /// <summary>One desired state applied to a list, as the server merges it: the destination, not the label, names the entry.</summary>
    public static List<PrimaryMenuItem> With(IEnumerable<PrimaryMenuItem> items, PrimaryMenuItem item, bool present)
    {
        var list = items.ToList();
        var index = list.FindIndex(existing => existing.SemanticKey == item.SemanticKey);
        if (!present)
        {
            if (index >= 0) list.RemoveAt(index);
        }
        else if (index >= 0) list[index] = item;
        else list.Add(item);
        return list;
    }

    public static bool HasPinEntry(IEnumerable<PrimaryMenuItem> shortcuts) =>
        shortcuts.Any(item => item.Type is "section" or "collection");

    /// <summary>
    /// The retired ui.sidebar_pins map, { "libraryId": [ { "type", "id", "label" } ] }, as shortcuts in its own
    /// order. A row that cannot be a shortcut is skipped and the others are kept.
    /// </summary>
    public static List<PrimaryMenuItem> FromLegacy(string? json)
    {
        var shortcuts = new List<PrimaryMenuItem>();
        if (string.IsNullOrWhiteSpace(json)) return shortcuts;
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return shortcuts;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var library in document.RootElement.EnumerateObject())
            {
                if (!int.TryParse(library.Name, out var libraryId) || libraryId <= 0 ||
                    library.Value.ValueKind != JsonValueKind.Array) continue;
                foreach (var row in library.Value.EnumerateArray())
                {
                    if (row.ValueKind != JsonValueKind.Object) continue;
                    var type = Text(row, "type");
                    var id = Text(row, "id");
                    if (type is not ("section" or "collection") || string.IsNullOrWhiteSpace(id) || id.Length > 128) continue;
                    var shortcut = Shortcut(libraryId, type, id, Text(row, "label") ?? "");
                    if (seen.Add(shortcut.SemanticKey)) shortcuts.Add(shortcut);
                }
            }
        }
        catch (JsonException) { }
        return shortcuts;

        static string? Text(JsonElement row, string name) =>
            row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }
}
