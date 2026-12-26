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
    [InlineData(4096, 7680, 4320, 4480)]
    [InlineData(4481, 7680, 4320, 5120)]
    [InlineData(4096, 4200, 2363, 0)]
    [InlineData(8192, 8192, 8192, 4096)]
    [InlineData(0, 8192, 8192, 4096)]
    [InlineData(20000, 20000, 1000, 8192)]
    [InlineData(1000, 1000, 16000, 512)]
    public void Large_backdrops_step_past_4K_within_both_edge_and_pixel_limits(int frame, int width, int height, int expected)
        => Assert.Equal(expected, HeroBackdropDecode.Width(frame, 380, 1, width, height));

    [Theory]
    [InlineData(4096, 4096, true)]
    [InlineData(4096, 4097, false)]
    [InlineData(7680, 4320, false)]
    [InlineData(8192, 1, true)]
    [InlineData(1, 8193, false)]
    [InlineData(0, 640, false)]
    public void Spoiler_blur_requires_the_whole_source_to_fit(int width, int height, bool fits)
        => Assert.Equal(fits, HeroBackdropDecode.FitsSource(width, height));

    [Fact]
    public void Unrepresentable_height_does_not_fall_back_to_a_full_decode()
        => Assert.Throws<InvalidDataException>(() => HeroBackdropDecode.Width(960, 380, 1, 1, 10000));

    [Theory]
    [InlineData(2, 1600)]
    [InlineData(2.5, 1920)]
    public void High_dpi_height_can_keep_both_client_widths_in_one_step(double scale, int expected)
    {
        var small = HeroBackdropDecode.Width(700 / scale, 380, scale, 3840, 2160);
        var larger = HeroBackdropDecode.Width(1600 / scale, 380, scale, 3840, 2160);
        Assert.Equal(expected, small);
        Assert.Equal(expected, larger);
        Assert.False(HeroBackdropDecode.Outgrown(small, larger));
    }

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

    [Theory]
    [InlineData(960, 3200, 1280)] // Partial reversal during SetSourceAsync.
    [InlineData(960, 3840, 1280)] // The obsolete candidate decoded the whole source.
    [InlineData(960, 960, 1600)]  // Shrunk during the header read, grew back during SetSourceAsync.
    [InlineData(1600, 1280, 2560)]
    public void A_resize_after_width_selection_retries_without_publishing_the_stale_bitmap(int displayed, int atHeader, int atCompletion)
    {
        static int Target(int frame) => HeroBackdropDecode.Width(frame, 380, 1, 3840, 2160);
        var candidate = Target(atHeader);
        var wanted = Target(atCompletion);
        Assert.Equal(HeroBackdropDecode.GrowthResult.Retry, HeroBackdropDecode.AfterGrowth(displayed, candidate, wanted, 3840));
        Assert.Equal(HeroBackdropDecode.GrowthResult.Replace, HeroBackdropDecode.AfterGrowth(displayed, wanted, wanted, 3840));
    }

    [Fact]
    public void A_useful_intermediate_decode_can_sharpen_while_the_frame_keeps_growing()
    {
        Assert.Equal(HeroBackdropDecode.GrowthResult.Replace, HeroBackdropDecode.AfterGrowth(960, 1280, 1600, 3840));
        Assert.True(HeroBackdropDecode.Outgrown(1280, 1600));
    }

    [Fact]
    public void Growth_stops_when_the_frame_or_the_entire_new_source_fits_the_displayed_picture()
    {
        Assert.Equal(HeroBackdropDecode.GrowthResult.Keep, HeroBackdropDecode.AfterGrowth(960, 3200, 960, 3840));
        Assert.Equal(HeroBackdropDecode.GrowthResult.Keep, HeroBackdropDecode.AfterGrowth(960, 0, 0, 640));
        Assert.Equal(HeroBackdropDecode.GrowthResult.Replace, HeroBackdropDecode.AfterGrowth(960, 0, 0, 3840));
    }
}
