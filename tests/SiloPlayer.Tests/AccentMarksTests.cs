using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

/// <summary>
/// Official #5729: accent marks (borders, rings, selected-state outlines) keep 3:1 on Cinema Dark. The inputs and the
/// assertions follow the official <c>accentColor.test.ts</c> "as a mark at 3:1 or more on Cinema Dark" cases.
/// </summary>
public sealed class AccentMarksTests
{
    /// <summary>Cinema Dark's lightest surface (--surface-raised), and the same under high contrast.</summary>
    private const string LightestSurface = "#28282e";
    private const string LightestSurfaceHighContrast = "#535358";

    /// <summary><c>bg-primary/20</c> over <paramref name="surface"/>: the strongest accent tint a mark sits on.</summary>
    private static string Tint(string accent, string surface)
    {
        var a = Convert.ToInt32(accent[1..], 16);
        var b = Convert.ToInt32(surface[1..], 16);
        string Channel(int shift) => ((int)Math.Floor((((a >> shift) & 0xff) * 0.2) + (((b >> shift) & 0xff) * 0.8) + 0.5)).ToString("x2");
        return "#" + Channel(16) + Channel(8) + Channel(0);
    }

    // The indigo preset and a far darker custom accent reach 3:1; an accent already there is kept.
    [Theory]
    [InlineData("#4f46e5", null)]
    [InlineData("#2a1a5e", null)]
    [InlineData("#f59e0b", "#f59e0b")]
    [InlineData("#ffffff", "#ffffff")]
    public void An_accent_is_drawn_as_a_mark_at_3_to_1_or_more_on_Cinema_Dark(string accent, string? unchanged)
    {
        var marks = AccentMarks.Derive(accent)!;

        foreach (var (mark, surface) in new[] { (marks.Mark, LightestSurface), (marks.MarkHighContrast, LightestSurfaceHighContrast) })
        {
            Assert.True(AccentMarks.ContrastRatio(mark, surface) >= 3, $"{mark} on {surface}");
            Assert.True(AccentMarks.ContrastRatio(mark, Tint(accent, surface)) >= 3, $"{mark} on its tint over {surface}");
        }
        if (unchanged is not null) Assert.Equal(unchanged, marks.Mark);
    }

    // Official "draws %s as text at 4.5:1 or more on Cinema Dark": dark presets that fail as text, one that already reads, and the extremes.
    [Theory]
    [InlineData("#4f46e5", null)]
    [InlineData("#8b5cf6", null)]
    [InlineData("#f59e0b", "#f59e0b")]
    [InlineData("#000000", null)]
    [InlineData("#ffffff", "#ffffff")]
    public void An_accent_is_drawn_as_text_at_4_5_to_1_or_more_on_Cinema_Dark(string accent, string? unchanged)
    {
        var marks = AccentMarks.Derive(accent)!;

        foreach (var (text, surface) in new[] { (marks.Text, LightestSurface), (marks.TextHighContrast, LightestSurfaceHighContrast) })
        {
            Assert.True(AccentMarks.ContrastRatio(text, surface) >= 4.5, $"{text} on {surface}");
            Assert.True(AccentMarks.ContrastRatio(text, Tint(accent, surface)) >= 4.5, $"{text} on its tint over {surface}");
        }
        if (unchanged is not null) Assert.Equal(unchanged, marks.Text);
        Assert.True(AccentMarks.ContrastRatio(marks.Text, LightestSurface) >= AccentMarks.ContrastRatio(marks.Mark, LightestSurface));
    }

    [Fact]
    public void The_surfaces_are_the_official_ones()
    {
        Assert.Equal(LightestSurface, AccentMarks.LightestSurface);
        Assert.Equal(LightestSurfaceHighContrast, AccentMarks.LightestSurfaceHighContrast);
    }

    [Fact]
    public void A_dark_accent_is_lightened_only_as_far_as_it_needs()
    {
        // The indigo preset read 2.92:1 against the dialog before; the mark reaches 3:1 and is not white.
        var indigo = AccentMarks.Derive("#4f46e5")!;
        Assert.NotEqual("#4f46e5", indigo.Mark);
        Assert.NotEqual("#ffffff", indigo.Mark);
        Assert.Equal("#4f46e5", AccentMarks.MixToward("#4f46e5", "#ffffff", 0));
        // One step less lightening would fall below 3:1 on the surface or its tint.
        var steps = Enumerable.Range(0, 21).Select(step => AccentMarks.MixToward("#4f46e5", "#ffffff", step / 20d)).ToList();
        var index = steps.IndexOf(indigo.Mark);
        Assert.True(index > 0);
        var previous = steps[index - 1];
        Assert.True(AccentMarks.ContrastRatio(previous, LightestSurface) < 3
            || AccentMarks.ContrastRatio(previous, Tint("#4f46e5", LightestSurface)) < 3);

        var black = AccentMarks.Derive("#000000")!;
        Assert.True(AccentMarks.ContrastRatio(black.Mark, LightestSurface) >= 3);
        Assert.NotEqual("#000000", black.Mark);
    }

    [Theory]
    [InlineData("#ABC", "#aabbcc")]
    [InlineData(" #4F46E5 ", "#4f46e5")]
    [InlineData("#aabbcc", "#aabbcc")]
    public void The_stored_accent_is_normalized_like_the_web(string stored, string expected)
        => Assert.Equal(expected, AccentMarks.Normalize(stored));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("red")]
    [InlineData("#abcd")]
    [InlineData("#gggggg")]
    [InlineData("rgb(1,2,3)")]
    [InlineData("#ffffff; color:red")]
    public void A_stored_accent_that_is_not_hex_has_no_marks(string? stored)
    {
        Assert.Null(AccentMarks.Normalize(stored));
        Assert.Null(AccentMarks.Derive(stored));
    }

    [Fact]
    public void Mixing_rounds_halves_up_like_JavaScript()
        => Assert.Equal("#808080", AccentMarks.MixToward("#000000", "#ffffff", 0.5));
}
