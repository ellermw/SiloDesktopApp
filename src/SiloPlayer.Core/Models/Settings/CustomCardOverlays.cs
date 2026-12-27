using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;

namespace SiloPlayer.Core.Models.Settings;

/// <summary>
/// One poster badge the server defines, as <c>GET /api/v2/settings/overlay-config</c> lists it
/// (official Silo Server #6447). Servers that predate them list none.
/// </summary>
public sealed class CustomOverlayDefinition
{
    /// <summary><c>custom:&lt;slug&gt;</c>.</summary>
    public string Id { get; set; } = "";
    public string Slug { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    /// <summary>The badge text when the title brings neither its own value nor a rank.</summary>
    public string? Label { get; set; }
    /// <summary>How titles receive it: <c>items</c> or <c>collection</c>.</summary>
    public string Source { get; set; } = "items";
    /// <summary><c>static</c> or <c>rank</c>.</summary>
    public string LabelMode { get; set; } = "static";
    public bool DefaultEnabled { get; set; }
    public string DefaultPosition { get; set; } = "top-left";
    public string? DefaultAccent { get; set; }
    public string? Image { get; set; }
    public Dictionary<string, string>? ValueImages { get; set; }
    public int SortOrder { get; set; }
}

/// <summary>A server-defined badge one title carries. Its look comes from the definition with the same id.</summary>
public sealed class CustomOverlayCardEntry
{
    public string Id { get; set; } = "";
    public string? Value { get; set; }
    public int? Rank { get; set; }
}

/// <summary>A member that is present but may be null: an override that clears what the server defines.</summary>
public readonly record struct ClearableText(string? Value);

/// <summary>What one profile changed on one server-defined badge. A null member follows the server.</summary>
public sealed record CustomOverlayOverride
{
    public bool? Enabled { get; init; }
    public string? Position { get; init; }
    /// <summary>Null follows the server; a null value inside it clears the server's colour.</summary>
    public ClearableText? AccentColor { get; init; }
    /// <summary>Null follows the server; a null value inside it hides the server's image.</summary>
    public ClearableText? Image { get; init; }
    /// <summary>Null follows the server; an empty map clears the server's value images.</summary>
    public IReadOnlyDictionary<string, string>? ValueImages { get; init; }

    public bool IsEmpty => Enabled is null && Position is null && AccentColor is null && Image is null && ValueImages is null;
}

/// <summary>How a server-defined badge is set for this profile: the server's definition under the profile's changes.</summary>
public sealed record CustomOverlayConfig(bool Enabled, string Position, string? AccentColor, string? Image,
    IReadOnlyDictionary<string, string>? ValueImages);

/// <summary>The text and picture key a badge shows on one title, and whether its default image is the whole badge.</summary>
public readonly record struct CustomOverlayMatch(string Text, string Key, bool ImageOnly);

/// <summary>The profile setting <c>ui.custom_card_overlays</c>: sparse changes to server-defined badges.</summary>
public sealed class CustomOverlayPreferences
{
    public const int MaximumItems = 64;
    public static CustomOverlayPreferences Empty { get; } = new([], new Dictionary<string, CustomOverlayOverride>());

    private CustomOverlayPreferences(IReadOnlyList<string> order, IReadOnlyDictionary<string, CustomOverlayOverride> items)
        => (Order, Items) = (order, items);

    public IReadOnlyList<string> Order { get; }
    public IReadOnlyDictionary<string, CustomOverlayOverride> Items { get; }

    /// <summary>Reads the stored value; whatever the contract does not accept is left out (official <c>parseCustomOverlayPrefs</c>).</summary>
    public static CustomOverlayPreferences Parse(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) return Empty;
        var items = new Dictionary<string, CustomOverlayOverride>(StringComparer.Ordinal);
        if (value.TryGetProperty("items", out var stored) && stored.ValueKind == JsonValueKind.Object)
            foreach (var entry in stored.EnumerateObject())
            {
                if (!CustomCardOverlays.IsId(entry.Name)) continue;
                if (items.Count >= MaximumItems) break;
                if (ParseOverride(entry.Value) is { IsEmpty: false } change) items[entry.Name] = change;
            }
        string[] order = [];
        if (value.TryGetProperty("order", out var listed) && listed.ValueKind == JsonValueKind.Array)
            order = listed.EnumerateArray().Where(id => id.ValueKind == JsonValueKind.String).Select(id => id.GetString()!)
                .Where(CustomCardOverlays.IsId).Distinct(StringComparer.Ordinal).Take(MaximumItems).ToArray();
        return new(order, items);
    }

    /// <summary>The same preferences with one badge's changes replaced; an empty change removes the badge.</summary>
    public CustomOverlayPreferences With(string id, CustomOverlayOverride change)
    {
        var items = Items.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        if (change.IsEmpty) items.Remove(id);
        else items[id] = change;
        return new(Order, items);
    }

    /// <summary>Drops badges the server no longer defines, so stale ids never fill the setting's 64 places.</summary>
    public CustomOverlayPreferences Prune(IReadOnlySet<string> live) => new(Order.Where(live.Contains).ToArray(),
        Items.Where(pair => live.Contains(pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal));

    public JsonObject ToJson()
    {
        var items = new JsonObject();
        foreach (var (id, change) in Items)
        {
            var item = new JsonObject();
            if (change.Enabled is { } enabled) item["enabled"] = enabled;
            if (change.Position is { } position) item["position"] = position;
            if (change.AccentColor is { } accent) item["accentColor"] = accent.Value;
            if (change.Image is { } image) item["image"] = image.Value;
            if (change.ValueImages is { } values)
                item["valueImages"] = new JsonObject(values.Select(pair => KeyValuePair.Create<string, JsonNode?>(pair.Key, pair.Value)));
            items[id] = item;
        }
        var root = new JsonObject { ["version"] = 1, ["items"] = items };
        if (Order.Count > 0) root["order"] = new JsonArray(Order.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray());
        return root;
    }

    private static CustomOverlayOverride? ParseOverride(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) return null;
        ClearableText? Clearable(string name, Func<string?, bool> valid)
        {
            if (!value.TryGetProperty(name, out var member)) return null;
            if (member.ValueKind == JsonValueKind.Null) return new(null);
            return member.ValueKind == JsonValueKind.String && valid(member.GetString()) ? new(member.GetString()) : null;
        }
        return new()
        {
            Enabled = value.TryGetProperty("enabled", out var enabled) && enabled.ValueKind is JsonValueKind.True or JsonValueKind.False ? enabled.GetBoolean() : null,
            Position = value.TryGetProperty("position", out var position) && position.ValueKind == JsonValueKind.String
                && CustomCardOverlays.IsPosition(position.GetString()) ? position.GetString() : null,
            AccentColor = Clearable("accentColor", CustomCardOverlays.IsColor),
            Image = Clearable("image", SiloApiClient.IsOverlayImageRef),
            ValueImages = value.TryGetProperty("valueImages", out var images) ? ParseValueImages(images) : null,
        };
    }

    private static Dictionary<string, string>? ParseValueImages(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) return null;
        var images = new Dictionary<string, string>(StringComparer.Ordinal);
        var stored = false;
        foreach (var pair in value.EnumerateObject())
        {
            stored = true;
            // The contract's maxLength counts code points, not UTF-16 units.
            if (pair.Name.Length == 0 || pair.Name.EnumerateRunes().Count() > 64 || pair.Value.ValueKind != JsonValueKind.String
                || pair.Value.GetString() is not { } reference || !SiloApiClient.IsOverlayImageRef(reference)) continue;
            if (images.Count < CustomCardOverlays.MaximumValueImages || images.ContainsKey(pair.Name)) images[pair.Name] = reference;
        }
        // An empty map clears the server's; one whose entries were all invalid says nothing.
        return images.Count > 0 || !stored ? images : null;
    }
}

/// <summary>The rules for server-defined badges (official <c>web/src/lib/overlays/custom.ts</c>).</summary>
public static class CustomCardOverlays
{
    public const string SettingKey = "ui.custom_card_overlays";
    public const int MaximumValueImages = 32;
    private const string IdPrefix = "custom:";

    /// <summary><c>^custom:[a-z0-9][a-z0-9-]{0,47}$</c></summary>
    public static bool IsId(string? id)
    {
        if (id is null || !id.StartsWith(IdPrefix, StringComparison.Ordinal) || id.Length - IdPrefix.Length is < 1 or > 48) return false;
        for (var i = IdPrefix.Length; i < id.Length; i++)
            if (id[i] is not ((>= 'a' and <= 'z') or (>= '0' and <= '9')) && (id[i] != '-' || i == IdPrefix.Length)) return false;
        return true;
    }

    internal static bool IsPosition(string? value) => value is "top-left" or "bottom-left" or "bottom-right" or "left-edge" or "right-edge";
    internal static bool IsColor(string? value) => value is { Length: 7 } && value[0] == '#' && value.Skip(1).All(Uri.IsHexDigit);

    /// <summary>The definitions this app can show and store: valid ids, each once, in the server's order.</summary>
    public static CustomOverlayDefinition[] Usable(IEnumerable<CustomOverlayDefinition>? definitions) =>
        (definitions ?? []).Where(definition => definition is not null && IsId(definition.Id)).DistinctBy(definition => definition.Id).ToArray();

    /// <summary>The profile's changes on top of the server's definition.</summary>
    public static CustomOverlayConfig Resolve(CustomOverlayDefinition definition, CustomOverlayOverride? change)
    {
        var values = change?.ValueImages ?? definition.ValueImages;
        return new(change?.Enabled ?? definition.DefaultEnabled, change?.Position ?? definition.DefaultPosition,
            change?.AccentColor is { } accent ? accent.Value : NullIfEmpty(definition.DefaultAccent),
            change?.Image is { } image ? image.Value : NullIfEmpty(definition.Image),
            values is { Count: > 0 } ? values : null);
    }

    /// <summary>
    /// The profile's changes after an edit that turned <paramref name="before"/> into <paramref name="after"/>. Only what
    /// was edited is stored. The colour in both is the profile's own, null while it follows the server. Removing an image
    /// the server defines stores that it is hidden; removing any other image goes back to the server's.
    /// </summary>
    public static CustomOverlayOverride Edit(CustomOverlayDefinition definition, CustomOverlayOverride? change, CustomOverlayConfig before, CustomOverlayConfig after)
    {
        var next = change ?? new();
        if (after.Enabled != before.Enabled) next = next with { Enabled = after.Enabled };
        if (after.Position != before.Position) next = next with { Position = after.Position };
        if (after.AccentColor != before.AccentColor) next = next with { AccentColor = after.AccentColor is { } accent ? new(accent) : null };
        if (after.Image != before.Image)
            next = next with { Image = after.Image is { } image ? new(image) : NullIfEmpty(definition.Image) is null ? null : new(null) };
        if (!SameImages(before.ValueImages, after.ValueImages))
            next = next with
            {
                ValueImages = after.ValueImages is { Count: > 0 } images ? images
                    : definition.ValueImages is { Count: > 0 } ? new Dictionary<string, string>() : null,
            };
        return next;
    }

    /// <summary>
    /// The badges this profile shows, in drawing order: the profile's order, then the server's. Images the
    /// library no longer lists are left out, so a deleted image costs no request per card.
    /// </summary>
    public static List<(CustomOverlayDefinition Definition, CustomOverlayConfig Config)> Shown(
        IReadOnlyList<CustomOverlayDefinition> definitions, CustomOverlayPreferences preferences, IReadOnlySet<string> images)
    {
        var order = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < preferences.Order.Count; i++) order[preferences.Order[i]] = i;
        var shown = new List<(CustomOverlayDefinition, CustomOverlayConfig)>();
        foreach (var definition in definitions.OrderBy(definition => order.GetValueOrDefault(definition.Id, int.MaxValue)).ThenBy(definition => definition.SortOrder))
        {
            var change = preferences.Items.GetValueOrDefault(definition.Id);
            // A deleted image of the profile's own gives way to the server's.
            if (change?.Image is { Value: { } own } && !images.Contains(own)) change = change with { Image = null };
            var config = Resolve(definition, change);
            if (!config.Enabled) continue;
            var values = config.ValueImages?.Where(pair => images.Contains(pair.Value)).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            shown.Add((definition, config with
            {
                Image = config.Image is { } image && images.Contains(image) ? image : null,
                ValueImages = values is { Count: > 0 } ? values : null,
            }));
        }
        return shown;
    }

    /// <summary>What the badge says on a title that carries <paramref name="entries"/>, or null when it does not show there.</summary>
    public static CustomOverlayMatch? Match(CustomOverlayDefinition definition, CustomOverlayConfig config, IReadOnlyList<CustomOverlayCardEntry>? entries)
    {
        CustomOverlayCardEntry? entry = null;
        for (var i = 0; entries is not null && i < entries.Count && entry is null; i++)
            if (string.Equals(entries[i]?.Id, definition.Id, StringComparison.Ordinal)) entry = entries[i];
        if (entry is null) return null;

        var label = NullIfEmpty(definition.Label);
        var value = NullIfEmpty(entry.Value);
        var rank = definition.LabelMode == "rank" && entry.Rank is > 0 ? entry.Rank.Value.ToString(CultureInfo.InvariantCulture) : null;
        var key = value ?? rank ?? label ?? "match";
        var valueImage = config.ValueImages?.ContainsKey(key) == true;
        var text = value ?? (rank is null ? label ?? (config.Image is not null || valueImage ? NullIfEmpty(definition.Name) : null)
            : label is null ? "#" + rank : label + " #" + rank);
        if (text is null) return null;
        return new(text, key, definition.LabelMode == "static" && config.Image is not null && label is null && value is null && !valueImage);
    }

    /// <summary>Whether two titles carry the same badges, so a refresh keeps a card whose badges did not change.</summary>
    public static bool SameEntries(IReadOnlyList<CustomOverlayCardEntry>? left, IReadOnlyList<CustomOverlayCardEntry>? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if ((left?.Count ?? 0) != (right?.Count ?? 0)) return false;
        for (var i = 0; left is not null && right is not null && i < left.Count; i++)
        {
            var a = left[i];
            var b = right[i];
            if (ReferenceEquals(a, b)) continue;
            if (a is null || b is null || a.Id != b.Id || a.Value != b.Value || a.Rank != b.Rank) return false;
        }
        return true;
    }

    private static bool SameImages(IReadOnlyDictionary<string, string>? left, IReadOnlyDictionary<string, string>? right) =>
        (left?.Count ?? 0) == (right?.Count ?? 0) && (left is null || right is null || left.All(pair => right.GetValueOrDefault(pair.Key) == pair.Value));

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
}
