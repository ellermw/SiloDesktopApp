using SiloPlayer.Core.Models.Images;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

/// <summary>The WebUI's width rules (lib/artworkWidths.ts) on the server's own size ladder.</summary>
public sealed class ArtworkWidthSelectorTests
{
    internal static ImageCapabilities Capabilities(string state = "available", bool allowed = true, bool widths = true) => new()
    {
        State = state, Allowed = allowed,
        SlotWidthParams = widths ? new[] { "poster", "backdrop", "logo", "still", "photo" }.ToDictionary(slot => slot, slot => slot + "_width") : null,
        Widths = new()
        {
            ["poster"] = new() { Small = 300, Medium = 500, Large = 1000 }, ["still"] = new() { Small = 300, Medium = 500, Large = 1280 },
            ["backdrop"] = new() { Small = 300, Medium = 1920, Large = 2560 }, ["logo"] = new() { Small = 500, Medium = 500, Large = 1280 },
            ["profile"] = new() { Small = 300, Medium = 500, Large = 500 },
        },
    };

    private static ArtworkLadders Ladders => new() { SlotWidthParams = Capabilities().SlotWidthParams!, Widths = Capabilities().Widths! };

    [Theory]
    [InlineData(ArtworkSurface.Row, 1440, 900, 1, null, "poster_width=176&backdrop_width=300")]
    [InlineData(ArtworkSurface.Row, 1440, 900, 1.5, "standard", "poster_width=264&backdrop_width=449")]
    [InlineData(ArtworkSurface.Row, 700, 900, 1, "compact", "poster_width=133&backdrop_width=300")]
    [InlineData(ArtworkSurface.Row, 1440, 900, 1, "large", "poster_width=209&backdrop_width=300")]
    [InlineData(ArtworkSurface.Hero, 1440, 900, 1, null, "backdrop_width=1368&logo_width=456")]
    [InlineData(ArtworkSurface.Grid, 1440, 900, 1, null, "poster_width=115")]
    [InlineData(ArtworkSurface.Detail, 1440, 900, 1, null, "poster_width=209&backdrop_width=1368&logo_width=456&photo_width=105")]
    [InlineData(ArtworkSurface.Seasons, 1440, 900, 1, null, "poster_width=162")]
    [InlineData(ArtworkSurface.Episodes, 1440, 900, 1, null, "still_width=232")]
    [InlineData(ArtworkSurface.UpNext, 1440, 900, 1, null, "still_width=517")]
    [InlineData(ArtworkSurface.OnDeck, 1440, 900, 1, null, "poster_width=181&backdrop_width=181")]
    [InlineData(ArtworkSurface.SearchThumb, 1440, 900, 1, null, "poster_width=38")]
    [InlineData(ArtworkSurface.History, 1440, 900, 1, null, "poster_width=76")]
    [InlineData(ArtworkSurface.TasteSeed, 1440, 900, 1, null, "poster_width=140")]
    [InlineData(ArtworkSurface.AudiobookPlayer, 1440, 900, 1.25, null, "poster_width=428")]
    [InlineData(ArtworkSurface.AudiobookPlayer, 1440, 900, 2, null, "poster_width=684")]
    public void EachSurfaceAsksForTheWidthItDraws(ArtworkSurface surface, double width, double height, double scale, string? size, string expected)
        => Assert.Equal(expected, ArtworkWidthSelector.Query(ArtworkWidthSelector.Drawn(surface, new(width, height, scale, size)), Ladders, scale));

    [Theory]
    [InlineData(1, "poster_width=285")]
    [InlineData(1.5, "poster_width=428")]
    [InlineData(2, "poster_width=570")]
    public void LibrarySliderOnlySizesTheLibraryGrid(double scale, string expected)
    {
        var window = new ArtworkWindow(1440, 900, scale);
        var library = ArtworkWidthSelector.Drawn(ArtworkSurface.Grid, window, gridPosterWidth: 300);
        Assert.Equal(expected, ArtworkWidthSelector.Query(library, Ladders, scale));
        Assert.Equal("poster_width=115", ArtworkWidthSelector.Query(ArtworkWidthSelector.Drawn(ArtworkSurface.Grid, window), Ladders, 1));
    }

    [Theory]
    [InlineData(1100, "poster_width=1000")] // the widest size covers 91 %: it stands in for the original
    [InlineData(1250, "poster_width=1000")] // exactly 80 %
    [InlineData(1300, "poster_width=1235")] // 77 %: the original
    [InlineData(1000, "poster_width=950")]
    [InlineData(20000, "poster_width=7680")]
    [InlineData(0.2, "poster_width=1")]
    public void TheWidestSizeStandsInWhileItCoversMostOfTheSlot(double drawn, string expected)
        => Assert.Equal(expected, ArtworkWidthSelector.Query(new(Poster: drawn), Ladders, 1));

    [Theory]
    [InlineData(4, "poster_width=528")]
    [InlineData(3, "poster_width=528")]
    [InlineData(0.5, "poster_width=176")]
    [InlineData(double.NaN, "poster_width=176")]
    public void TheScaleCountsFromOneToThree(double scale, string expected)
        => Assert.Equal(expected, ArtworkWidthSelector.Query(new(Poster: 185), Ladders, scale));

    [Fact]
    public void OnlyTheSlotsTheServerListsAreSent()
    {
        var ladders = Ladders;
        ladders.SlotWidthParams.Remove("backdrop");
        Assert.Equal("poster_width=176", ArtworkWidthSelector.Query(new(Poster: 185, Backdrop: 315), ladders, 1));
        Assert.Equal("", ArtworkWidthSelector.Query(new(Poster: 185), null, 1));
        Assert.Equal("", ArtworkWidthSelector.Query(default, ladders, 1));
        // A ladder the document leaves out only loses the stand-in rule.
        ladders.Widths.Clear();
        Assert.Equal("poster_width=1045", ArtworkWidthSelector.Query(new(Poster: 1100), ladders, 1));
    }

    [Theory]
    [InlineData("https://s/a/poster/w300.r1.webp?exp=1&sig=a", "https://s/a/poster/w500.r1.webp?exp=1&sig=b", true, true)]
    [InlineData("https://s/a/poster/w500.r1.webp", "https://s/a/poster/w300.r1.webp", true, false)]
    [InlineData("https://s/a/poster/w1000.r1.webp", "https://s/a/poster/original.r1.webp", true, true)]
    [InlineData("https://s/a/poster/w300.webp", "https://s/a/poster/w500.webp", true, true)]
    [InlineData("https://s/a/poster/w300.r1.webp", "https://s/a/poster/w500.r2.webp", false, false)] // a new picture
    [InlineData("https://s/a/poster/w300.r1.webp", "https://s/b/poster/w500.r1.webp", false, false)]
    [InlineData("https://s/a/poster/w300.r1.webp", "https://s/a/backdrop/w500.r1.webp", false, false)]
    [InlineData("https://s/poster?width=300", "https://s/poster?width=600", false, false)]
    [InlineData("https://s/a/poster.jpg", "https://s/a/poster.jpg", false, false)]
    [InlineData(null, "https://s/a/poster/w500.r1.webp", false, false)]
    public void SizesOfOneArtworkAreToldFromOtherPictures(string? shown, string? next, bool same, bool wider)
    {
        Assert.Equal(same, ArtworkRungs.AreSizesOfOneArtwork(shown, next));
        Assert.Equal(wider, ArtworkRungs.IsWider(shown, next));
    }

    [Fact]
    public void AWiderSizeIsWorthLoadingOnlyWhenTheShownOneIsStretched()
    {
        const string small = "https://s/a/poster/w300.r1.webp", medium = "https://s/a/poster/w500.r1.webp";
        Assert.False(ArtworkRungs.IsSharper(small, medium, 300));
        Assert.True(ArtworkRungs.IsSharper(small, medium, 301));
        Assert.False(ArtworkRungs.IsSharper(medium, small, 900));
    }

    [Theory]
    [InlineData(96, 128)]
    [InlineData(185, 200)]
    [InlineData(200, 200)]
    [InlineData(220, 256)]
    [InlineData(263, 320)]
    [InlineData(900, 640)]
    public void APosterCardDecodesAtLeastWhatItDraws(double card, int decode)
        => Assert.Equal(decode, LibraryPosterBinding.CardDecodeWidth(card));

    [Fact]
    public void EverySizeKeepsItsOwnImageFile()
        => Assert.NotEqual(ImageService.NormalizeImageUrlForCache("https://s/a/poster/w300.r1.webp?exp=1&sig=a"),
            ImageService.NormalizeImageUrlForCache("https://s/a/poster/w500.r1.webp?exp=1&sig=a"));
}
