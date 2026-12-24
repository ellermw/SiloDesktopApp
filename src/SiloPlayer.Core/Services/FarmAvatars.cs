using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SiloPlayer.Core.Services;

/// <summary>One bundled farm icon (official <c>profile-avatars.ts</c>). <see cref="Id"/> is the server's preset id, e.g. <c>farm-cow</c>.
/// <see cref="SignedPath"/> is the catalog's signed link to the picture (#6775), null on a server without one.</summary>
public sealed record FarmAvatar(string Id, string LabelKey, string EnglishLabel, string? SignedPath = null)
{
    public string Label => LabelKey.Length == 0 ? EnglishLabel : AppStrings.Get(LabelKey, fallback: EnglishLabel);
    /// <summary>What a profile write stores.</summary>
    public string Reference => "preset:" + Id;
    /// <summary>The public server-relative picture (a 256x256 PNG), which servers before signed links serve alone.</summary>
    public string Path => "/profile-avatars/" + Id + ".png";
    /// <summary>The picture's address on a server, resolved the way the profile's own <c>avatar_url</c> is.</summary>
    public string? Url(string serverBaseUrl) => SiloApiClient.ResolveServerUrl(SignedPath ?? Path, serverBaseUrl);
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

    // The server's signed preset route serves one file: the preset id and a 32-digit hexadecimal revision
    // (official apiv2/preset_avatars.go). Anything longer or different is another route.
    private static readonly Regex SignedPresetRoute = new(
        @"\A/api/v2/profile-avatars/(farm-[a-z0-9-]+)\.[0-9a-f]{32}\.png\z", RegexOptions.NonBacktracking);

    /// <summary>The preset whose signed picture this server path (without its query) is; null for any other path.</summary>
    internal static string? SignedPresetId(string path)
        => SignedPresetRoute.Match(path) is { Success: true } match ? match.Groups[1].Value : null;

    private static readonly Regex PublicPresetRoute = new(
        @"\A/profile-avatars/farm-[a-z0-9-]+\.png\z", RegexOptions.NonBacktracking);

    internal static bool IsPresetPath(string path) => SignedPresetId(path) != null || PublicPresetRoute.IsMatch(path);

    // Match only the configured deployment, not an arbitrary path ending in the same route.
    public static string? SignedPresetId(Uri picture, string? serverBaseUrl)
    {
        if (string.IsNullOrEmpty(serverBaseUrl)) return SignedPresetId(picture.AbsolutePath);
        if (!Uri.TryCreate(serverBaseUrl, UriKind.Absolute, out var server) ||
            picture.Scheme != server.Scheme || picture.IdnHost != server.IdnHost || picture.Port != server.Port) return null;
        var prefix = server.AbsolutePath.TrimEnd('/');
        return picture.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal)
            ? SignedPresetId(picture.AbsolutePath[prefix.Length..]) : null;
    }

    /// <summary>Accept the whole localized inventory or none. The only address followed from a catalog is this server's
    /// own signed link for the preset it names.</summary>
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
                // A signed link must be exactly this preset's file on this server's route; anything else is ignored,
                // so a response cannot name another origin or walk to another route.
                var signed = Text(preset, "image_url") is { } link && SignedPresetId(link.Split('?', 2)[0]) == id ? link : null;
                icons.Add(new(id, "", label, signed));
            }
            result.Add(new(key, "", title, icons));
        }
        return result;
    }

    private static FarmAvatarCategory Category(string id, string label, params (string Icon, string Label)[] icons) =>
        new(id, "profiles.farm." + id, label, icons.Select(icon => new FarmAvatar("farm-" + icon.Icon, "profiles.farm." + icon.Icon, icon.Label)).ToArray());
}
