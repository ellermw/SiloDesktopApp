namespace SiloPlayer.Core.Services;

/// <summary>What an edition of a title is called, for every list that tells editions apart (WebUI <c>lib/editionName.ts</c>).</summary>
public static class EditionNames
{
    /// <summary>
    /// The cut name as supplied, keeping its punctuation and capitalization; without one the key in words
    /// ("extended_cut" is "Extended Cut", "imax" is "IMAX"). Empty when the file names no edition.
    /// </summary>
    public static string Name(string? raw, string? key)
    {
        if (!string.IsNullOrWhiteSpace(raw)) return raw.Trim();
        return string.Join(" ", (key?.Trim() ?? "")
            .Split(['_', '-'], StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Equals("imax", StringComparison.OrdinalIgnoreCase)
                ? "IMAX"
                : char.ToUpperInvariant(part[0]) + part[1..]));
    }

    /// <summary>
    /// A name as one unit inside a longer line. WinUI ignores bidi isolates, so where the two directions meet the
    /// name is an embedding between two marks of the line's own direction: a Hebrew or Arabic name does not pull
    /// the digits after it to its side, and the line keeps the interface's direction. Otherwise the name itself.
    /// </summary>
    public static string Isolated(string name, bool rightToLeftLine)
    {
        if (!rightToLeftLine && !name.Any(IsRightToLeft)) return name;
        var mark = rightToLeftLine ? '\u200F' : '\u200E';
        var embedding = IsRightToLeft(name.FirstOrDefault(char.IsLetter)) ? '\u202B' : '\u202A';
        return $"{mark}{embedding}{name}\u202C{mark}";
    }

    // The right-to-left scripts of the first plane are in these two ranges.
    private static bool IsRightToLeft(char c) => c is (>= '\u0590' and <= '\u08FF') or (>= '\uFB1D' and <= '\uFEFC');
}
