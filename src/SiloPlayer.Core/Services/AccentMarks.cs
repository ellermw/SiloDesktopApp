using System.Globalization;

namespace SiloPlayer.Core.Services;

/// <summary>The accent as borders, rings, outlines and other non-text marks, and as text, draw it on Cinema Dark.</summary>
/// <param name="Mark">Reaches 3:1 on Cinema Dark's lightest surface and on the accent's own strongest tint over it.</param>
/// <param name="MarkHighContrast">The same on high contrast's lighter surface.</param>
/// <param name="Text">The text and icon variant (official <c>--primary-text</c>): the same two surfaces at 4.5:1.</param>
/// <param name="TextHighContrast">The same on high contrast's lighter surface.</param>
public sealed record AccentMark(string Mark, string MarkHighContrast, string Text, string TextHighContrast);

/// <summary>
/// The official WebUI's <c>--primary-mark</c> and <c>--primary-text</c> (web <c>lib/accentColor.ts</c>, official #5729). A dark server
/// accent drawn raw as a border, focus ring or selected-state outline falls below 3:1 (WCAG 1.4.11) on Cinema Dark's surfaces, and as
/// text below 4.5:1, so marks use the accent lightened just enough to reach 3:1 and text the one that reaches 4.5:1; filled
/// surfaces keep the stored accent.
/// </summary>
public static class AccentMarks
{
    /// <summary>Cinema Dark's lightest surface under accent marks, <c>--surface-raised</c>.</summary>
    public const string LightestSurface = "#28282e";
    /// <summary>High contrast mixes 20% of its white boost into <c>--surface-raised</c>.</summary>
    public static readonly string LightestSurfaceHighContrast = MixToward(LightestSurface, White, 0.2);

    private const string White = "#ffffff";
    /// <summary>The strongest accent tint a mark sits on: <c>bg-primary/20</c>.</summary>
    private const double StrongestTint = 0.2;
    /// <summary>WCAG 1.4.11 for borders, rings and other marks that show a control's state.</summary>
    private const double MinMarkContrast = 3;
    /// <summary>WCAG AA for normal text.</summary>
    private const double MinTextContrast = 4.5;

    /// <summary>The mark and text variants for a stored accent, or null when it is not a "#rgb" or "#rrggbb" hex colour (the setting is free text).</summary>
    public static AccentMark? Derive(string? accent)
    {
        var hex = Normalize(accent);
        if (hex is null) return null;
        return new AccentMark(
            Reading(hex, LightestSurface, MinMarkContrast),
            Reading(hex, LightestSurfaceHighContrast, MinMarkContrast),
            Reading(hex, LightestSurface, MinTextContrast),
            Reading(hex, LightestSurfaceHighContrast, MinTextContrast));
    }

    /// <summary>The stored accent as lowercase "#rrggbb", or null when it is not a hex colour.</summary>
    public static string? Normalize(string? color)
    {
        var value = color?.Trim();
        if (value is null || value.Length is not (4 or 7) || value[0] != '#') return null;
        var digits = value[1..].ToLowerInvariant();
        if (!digits.All(Uri.IsHexDigit)) return null;
        return digits.Length == 3 ? "#" + string.Concat(digits.Select(digit => new string(digit, 2))) : "#" + digits;
    }

    /// <summary>WCAG contrast ratio of two "#rrggbb" colours.</summary>
    public static double ContrastRatio(string a, string b)
    {
        var (first, second) = (RelativeLuminance(a), RelativeLuminance(b));
        var (light, dark) = first >= second ? (first, second) : (second, first);
        return (light + 0.05) / (dark + 0.05);
    }

    /// <summary>Moves <paramref name="hex"/> toward <paramref name="target"/> by <paramref name="amount"/> (0 keeps it, 1 gives the target).</summary>
    public static string MixToward(string hex, string target, double amount)
    {
        var from = int.Parse(hex[1..], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        var to = int.Parse(target[1..], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        string Channel(int shift)
        {
            var a = (from >> shift) & 0xff;
            var b = (to >> shift) & 0xff;
            // JavaScript's Math.round: halves round up.
            return ((int)Math.Floor(a + ((b - a) * amount) + 0.5)).ToString("x2", CultureInfo.InvariantCulture);
        }
        return "#" + Channel(16) + Channel(8) + Channel(0);
    }

    private static double RelativeLuminance(string hex)
    {
        var value = int.Parse(hex[1..], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        static double Channel(int shift, int value)
        {
            var c = ((value >> shift) & 0xff) / 255d;
            return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(16, value) + 0.7152 * Channel(8, value) + 0.0722 * Channel(0, value);
    }

    /// <summary>
    /// The accent unchanged when it already reaches <paramref name="minimum"/> on <paramref name="surface"/>, the lightest surface it sits on,
    /// and on the accent's own strongest tint over it; otherwise mixed toward white in twentieths until it does, or white.
    /// Darker surfaces then read at least as well.
    /// </summary>
    private static string Reading(string hex, string surface, double minimum)
    {
        var tint = MixToward(surface, hex, StrongestTint);
        for (var step = 0; step <= 20; step++)
        {
            var candidate = MixToward(hex, White, step / 20d);
            if (ContrastRatio(candidate, surface) >= minimum && ContrastRatio(candidate, tint) >= minimum) return candidate;
        }
        return White;
    }
}
