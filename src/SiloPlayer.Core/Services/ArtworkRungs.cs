using System.Text.RegularExpressions;

namespace SiloPlayer.Core.Services;

/// <summary>
/// Tells the cached sizes of one artwork apart. The server names them "w300.{revision}.webp", "w500.{revision}.webp"
/// and "original.{revision}.webp" in one directory, so two links that differ only in the size are the same picture,
/// and a new picture has a new revision.
/// </summary>
public static partial class ArtworkRungs
{
    [GeneratedRegex(@"^(?:w(?<width>[1-9]\d{1,4})|original)(?<rest>\.[^/]+)$", RegexOptions.CultureInvariant)]
    private static partial Regex SizeName();

    public static bool AreSizesOfOneArtwork(string? left, string? right)
        => Parse(left) is { } a && Parse(right) is { } b && a.Artwork == b.Artwork;

    /// <summary><paramref name="next"/> is the artwork of <paramref name="shown"/> in a wider size.</summary>
    public static bool IsWider(string? shown, string? next)
        => Parse(shown) is { } a && Parse(next) is { } b && a.Artwork == b.Artwork && b.Width > a.Width;

    /// <summary>As <see cref="IsWider"/>, and the shown size has fewer pixels than it is drawn at, so the wider one looks better.</summary>
    public static bool IsSharper(string? shown, string? next, double drawnPixels)
        => IsWider(shown, next) && Parse(shown)!.Value.Width < drawnPixels;

    private static (string Artwork, int Width)? Parse(string? url)
    {
        if (string.IsNullOrEmpty(url)) return null;
        var end = url.AsSpan().IndexOfAny('?', '#');
        var path = end < 0 ? url : url[..end];
        var slash = path.LastIndexOf('/');
        if (slash < 0 || SizeName().Match(path[(slash + 1)..]) is not { Success: true } name) return null;
        var width = name.Groups["width"] is { Success: true } digits ? int.Parse(digits.ValueSpan, System.Globalization.CultureInfo.InvariantCulture) : int.MaxValue;
        return (path[..(slash + 1)] + name.Groups["rest"].Value, width);
    }
}
