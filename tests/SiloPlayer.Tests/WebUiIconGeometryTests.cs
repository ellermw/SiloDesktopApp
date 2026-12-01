using System.Text.RegularExpressions;

namespace SiloPlayer.Tests;

public sealed class WebUiIconGeometryTests
{
    // Pin the corrected glyphs so independent strokes cannot drift with the previous pen position.
    [Theory]
    [InlineData("languages", "M5 8l6 6 M4 14l6-6 2-3 M2 5h12 M7 2h1 M22 22l-5-10-5 10 M14 18h6")]
    [InlineData("list-end", "M4 5h16 M4 9h16 M4 13h5 M4 17h5 M17 13l4 4-4 4 M13 17h8")]
    [InlineData("wand-sparkles", "m21.64 3.64-1.28-1.28a1.21 1.21 0 0 0-1.72 0L2.36 18.64a1.21 1.21 0 0 0 0 1.72l1.28 1.28a1.2 1.2 0 0 0 1.72 0L21.64 5.36a1.2 1.2 0 0 0 0-1.72 M14 7l3 3 M5 6v4 M19 14v4 M10 2v2 M7 8H3 M21 16h-4 M11 3H9")]
    public void ConcatenatedGlyphPreservesIndependentStrokes(string name, string expected)
    {
        var source = File.ReadAllText(Path.Combine(TestRepository.Root,
            "src", "SiloPlayer", "Controls", "WebUiIcon.cs"));
        var match = Regex.Match(source, "\"" + Regex.Escape(name) + "\"(?: or \"[^\"]+\")* => \"([^\"]+)\"");
        Assert.True(match.Success, $"Missing icon: {name}");
        Assert.Equal(expected, match.Groups[1].Value);
    }
}
