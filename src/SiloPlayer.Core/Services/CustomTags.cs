using System.Text.RegularExpressions;

namespace SiloPlayer.Core.Services;

/// <summary>Custom tags (official #5820): the form the server stores them in, what a tag field suggests and what a profile write sends.</summary>
public static partial class CustomTags
{
    public const int MaxProfileExclusions = 50;

    public static string? ProfileError(int count) => count switch
    {
        0 => Localization.AppStrings.Get("web.profiles.excludedTags.required", fallback: "Choose at least one tag."),
        > MaxProfileExclusions => $"{Localization.AppStrings.Get("error.field.out_of_range")} (1–{MaxProfileExclusions})",
        _ => null,
    };

    [GeneratedRegex(@"[\s\uFEFF]+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();

    /// <summary>Official <c>normalizeCustomTag</c>: trimmed, inner whitespace collapsed, lowercase.</summary>
    public static string Normalize(string? tag) => Whitespace().Replace(tag ?? "", " ").Trim(' ').ToLowerInvariant();

    /// <summary>The tags listed under the field: those not added yet that contain the normalized text, in the server's order.</summary>
    public static IReadOnlyList<string> Offered(IReadOnlyList<string> inUse, IReadOnlyCollection<string> chosen, string input)
    {
        var query = Normalize(input);
        var added = chosen.ToHashSet(StringComparer.Ordinal);
        return inUse.Where(tag => !added.Contains(tag) && tag.Contains(query, StringComparison.Ordinal)).ToArray();
    }

    /// <summary>
    /// The <c>excluded_tags</c> member of a profile write, or null to leave it out. A new profile sends the tags only when
    /// the switch is on and there are some; an edit sends them only when they changed (an empty list when turned off), so a
    /// rename never overwrites tags saved elsewhere.
    /// </summary>
    public static IReadOnlyList<string>? ProfileWrite(bool updating, bool enabled, IReadOnlyList<string> tags, IReadOnlyList<string>? saved)
    {
        IReadOnlyList<string> next = enabled ? tags.ToArray() : [];
        if (!updating) return next.Count > 0 ? next : null;
        return next.SequenceEqual(saved ?? [], StringComparer.Ordinal) ? null : next;
    }
}
