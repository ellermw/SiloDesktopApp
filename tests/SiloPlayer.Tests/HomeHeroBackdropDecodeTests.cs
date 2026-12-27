using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

/// <summary>The Home hero decodes its backdrop at the size it draws it, never above the source.</summary>
public sealed class HomeHeroBackdropDecodeTests
{
    [Theory]
    // A wide hero draws the picture at its own width; the width rounds up to a step.
    [InlineData(1440, 594, 1, 1600)]
    [InlineData(1280, 594, 1, 1280)]
    [InlineData(1440, 594, 1.5, 2560)]
    // A hero taller than the picture covers it by height, so the picture is wider than the hero.
    [InlineData(480, 486, 1, 960)]
    [InlineData(400, 380, 2, 1600)]
    // At or past the source there is nothing to save: the whole picture.
    [InlineData(3440, 760, 1.25, 0)]
    [InlineData(2560, 760, 1.5, 0)]
    public void The_width_follows_what_the_hero_draws(double width, double height, double scale, int expected)
        => Assert.Equal(expected, HeroBackdropDecode.Width(width, height, scale, 3840, 2160));

    [Theory]
    // A blurred episode still is 640 wide: it is decoded as it is.
    [InlineData(640, 360)]
    [InlineData(1280, 720)]
    [InlineData(0, 0)]
    public void A_small_or_unreadable_source_is_decoded_whole(int sourceWidth, int sourceHeight)
        => Assert.Equal(0, HeroBackdropDecode.Width(1440, 594, 1, sourceWidth, sourceHeight));

    [Theory]
    [InlineData(0, 594, 1)]
    [InlineData(1440, 0, 1)]
    [InlineData(1440, 594, 0)]
    [InlineData(double.NaN, 594, 1)]
    public void A_hero_of_unknown_size_decodes_whole(double width, double height, double scale)
        => Assert.Equal(0, HeroBackdropDecode.Width(width, height, scale, 3840, 2160));

    [Fact]
    public void Larger_displays_continue_in_steps_beyond_4k()
    {
        Assert.Equal(3840, HeroBackdropDecode.Width(3840, 900, 1, 15360, 8640));
        Assert.Equal(4480, HeroBackdropDecode.Width(4000, 900, 1, 15360, 8640));
        Assert.Equal(4480, HeroBackdropDecode.Width(4400, 900, 1, 15360, 8640));
    }

    [Theory]
    [InlineData(15360, 8640)]
    [InlineData(20000, 20000)]
    [InlineData(100, 100000)]
    [InlineData(1, 100000)]
    [InlineData(100000, 1)]
    public void Even_before_layout_large_sources_stay_within_the_decode_budget(int sourceWidth, int sourceHeight)
    {
        foreach (var frame in new[] { 0, 640, 32000 })
        {
            var width = HeroBackdropDecode.Width(frame, frame, 1, sourceWidth, sourceHeight);
            var height = HeroBackdropDecode.Height(width, sourceWidth, sourceHeight);
            Assert.InRange(width, 1, Math.Min(sourceWidth, 8192));
            Assert.InRange(height, 1, Math.Min(sourceHeight, 8192));
            Assert.True((long)width * height <= 16 * 1024 * 1024);
        }
    }

    [Theory]
    [InlineData(960, 1280, true)]
    [InlineData(1920, 0, true)]
    [InlineData(1920, 1920, false)]
    [InlineData(1920, 960, false)]
    // The whole source is already there.
    [InlineData(0, 3840, false)]
    [InlineData(0, 0, false)]
    public void Only_growth_past_the_decoded_pixels_decodes_again(int decoded, int wanted, bool again)
        => Assert.Equal(again, HeroBackdropDecode.Outgrown(decoded, wanted));
}
