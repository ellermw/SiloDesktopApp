using System.Text.RegularExpressions;

namespace SiloPlayer.Helpers;

/// <summary>
/// A person's biography as the official WebUI shows it (#5505, #5548): the bio
/// is trimmed and rendered with CSS white-space: pre-line, so line and paragraph
/// breaks stay while runs of spaces and tabs collapse to one space, and a bio of
/// only whitespace renders nothing. Each returned line is laid out in its own
/// reading direction; an empty entry is a blank line between paragraphs.
/// </summary>
public static partial class PersonBiographyText
{
    public static IReadOnlyList<string> Lines(string? bio)
    {
        var trimmed = bio?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return [];
        var normalized = trimmed.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        // pre-line drops the collapsible spaces and tabs around each break, and
        // collapses every other run of them to a single space. Nonbreaking
        // spaces are not collapsible and are kept.
        return normalized.Split('\n')
            .Select(line => CollapsibleSpaces().Replace(line, " ").Trim(' '))
            .ToArray();
    }

    [GeneratedRegex("[ \\t\\f]+")]
    private static partial Regex CollapsibleSpaces();
}
