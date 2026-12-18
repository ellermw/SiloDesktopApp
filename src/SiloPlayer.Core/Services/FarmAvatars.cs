using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SiloPlayer.Core.Services;

/// <summary>One bundled farm icon (official <c>profile-avatars.ts</c>). <see cref="Id"/> is the server's preset id, e.g. <c>farm-cow</c>.</summary>
public sealed record FarmAvatar(string Id, string LabelKey, string EnglishLabel)
{
    public string Label => LabelKey.Length == 0 ? EnglishLabel : AppStrings.Get(LabelKey, fallback: EnglishLabel);
    /// <summary>What a profile write stores.</summary>
    public string Reference => "preset:" + Id;
    /// <summary>The server-relative picture: a 256x256 PNG the server serves.</summary>
    public string Path => "/profile-avatars/" + Id + ".png";
    /// <summary>The picture's address on a server, resolved the way the profile's own <c>avatar_url</c> is.</summary>
    public string? Url(string serverBaseUrl) => SiloApiClient.ResolveServerUrl(Path, serverBaseUrl);
}

public sealed record FarmAvatarCategory(string Id, string LabelKey, string EnglishLabel, IReadOnlyList<FarmAvatar> Avatars)
{
    public string Label => LabelKey.Length == 0 ? EnglishLabel : AppStrings.Get(LabelKey, fallback: EnglishLabel);
}

/// <summary>
/// Shared by both profile editors. The original 40 are the fallback for servers before catalog discovery.
/// </summary>
public static class FarmAvatars
{
    public static IReadOnlyList<FarmAvatarCategory> Categories { get; } =
    [
        Category("animals", "Animals",
            ("cow", "Cow"), ("hen", "Hen"), ("pig", "Pig"), ("sheep", "Sheep"), ("horse", "Horse"), ("sheepdog", "Sheepdog"),
            ("cat", "Barn cat"), ("duck", "Duck"), ("goat", "Goat"), ("donkey", "Donkey"), ("rabbit", "Rabbit"), ("alpaca", "Alpaca")),
        Category("farmers", "Farmers",
            ("bea", "Bea with a red headband"), ("otis", "Otis with a white mustache"), ("june", "June in a straw hat"),
            ("kit", "Kit in a teal beanie"), ("dev", "Dev in a purple turban"), ("rosa", "Rosa with red glasses"),
            ("max", "Max with red curls"), ("malik", "Malik with locs"), ("hana", "Hana in a yellow visor"),
            ("samir", "Samir with a gray beard"), ("lou", "Lou with green glasses"), ("amina", "Amina in an orange hijab"),
            ("tala", "Tala with a braid"), ("luis", "Luis in a cowboy hat"), ("mei", "Mei with silver hair"), ("arun", "Arun in a blue cap")),
        Category("harvest", "Harvest", ("corn", "Corn"), ("pumpkin", "Pumpkin"), ("apple", "Apple"), ("carrot", "Carrot")),
        Category("buildings", "Buildings", ("barn", "Barn"), ("silo", "Grain silo"), ("windmill", "Windmill"), ("farmhouse", "Farmhouse")),
        Category("machines", "Machines",
            ("tractor", "Tractor"), ("harvester", "Combine harvester"), ("pickup", "Pickup truck"), ("loader", "Skid-steer loader")),
    ];

    /// <summary>The icon with this id; null for anything else.</summary>
    public static FarmAvatar? Find(string? id) => Categories.SelectMany(category => category.Avatars).FirstOrDefault(avatar => avatar.Id == id);

    /// <summary>The category holding this icon; null for anything else.</summary>
    public static FarmAvatarCategory? CategoryOf(string? id) => Categories.FirstOrDefault(category => category.Avatars.Any(avatar => avatar.Id == id));

    // A stored reference may predate or outlive the catalog available in this editor.
    private static readonly Regex PresetId = new(@"\Afarm-[a-z0-9]+(?:-[a-z0-9]+)*\z", RegexOptions.NonBacktracking);

    public static string ParseId(string? reference)
    {
        var id = reference?.StartsWith("preset:", StringComparison.Ordinal) == true ? reference[7..] : reference;
        return id != null && PresetId.IsMatch(id) ? id : "";
    }

    /// <summary>Accept the whole localized inventory or none. Never follow a URL supplied by a catalog.</summary>
    public static IReadOnlyList<FarmAvatarCategory> FromCatalog(JsonElement catalog)
    {
        static string? Text(JsonElement row, string name) =>
            row.ValueKind == JsonValueKind.Object && row.TryGetProperty(name, out var field) &&
            field.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(field.GetString())
                ? field.GetString() : null;

        if (catalog.ValueKind != JsonValueKind.Object || !catalog.TryGetProperty("categories", out var groups) ||
            groups.ValueKind != JsonValueKind.Array || groups.GetArrayLength() is 0 or > 32) return Categories;
        var categoryIds = new HashSet<string>(StringComparer.Ordinal);
        var presetIds = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<FarmAvatarCategory>();
        foreach (var group in groups.EnumerateArray())
        {
            if (Text(group, "id") is not { } key || !categoryIds.Add(key) || Text(group, "label") is not { } title ||
                !group.TryGetProperty("presets", out var presets) || presets.ValueKind != JsonValueKind.Array ||
                presets.GetArrayLength() is 0 or > 256) return Categories;
            var icons = new List<FarmAvatar>();
            foreach (var preset in presets.EnumerateArray())
            {
                if (Text(preset, "id") is not { } id || !PresetId.IsMatch(id) || !presetIds.Add(id) ||
                    Text(preset, "label") is not { } label || Text(preset, "url") != $"/profile-avatars/{id}.png")
                    return Categories;
                icons.Add(new(id, "", label));
            }
            result.Add(new(key, "", title, icons));
        }
        return result;
    }

    private static FarmAvatarCategory Category(string id, string label, params (string Icon, string Label)[] icons) =>
        new(id, "profiles.farm." + id, label, icons.Select(icon => new FarmAvatar("farm-" + icon.Icon, "profiles.farm." + icon.Icon, icon.Label)).ToArray());
}
