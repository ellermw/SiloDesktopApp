using SiloPlayer.Core.Services.Tv;

namespace SiloPlayer.Tests.LiveGuide;

public sealed class LogoToneTests
{
    /// <summary>A 4 by 4 image in BGRA: some pixels of one color, the rest clear or of a ground.</summary>
    private static byte[] Pixels((byte R, byte G, byte B) art, int count, (byte R, byte G, byte B)? ground = null)
    {
        var data = new byte[64];
        for (var i = 0; i < 16; i++)
        {
            var (r, g, b) = i < count ? art : ground ?? default;
            (data[i * 4], data[i * 4 + 1], data[i * 4 + 2], data[i * 4 + 3]) = (b, g, r, (byte)(i < count || ground != null ? 255 : 0));
        }
        return data;
    }

    [Fact]
    public void ArtIsDarkOrLightOnlyWhenTheLogoHasClearGroundAndIsNotGrey()
    {
        Assert.Equal(LogoTone.Dark, LogoPalette.OfBgra(Pixels((20, 20, 24), 8)).Tone);
        Assert.Equal(LogoTone.Light, LogoPalette.OfBgra(Pixels((250, 250, 250), 8)).Tone);
        Assert.Null(LogoPalette.OfBgra(Pixels((128, 128, 128), 8)).Tone);
        Assert.Null(LogoPalette.OfBgra(Pixels((20, 20, 24), 8, (255, 255, 255))).Tone);
        // A logo of blue art is dark and one of yellow light: the channels are read in the right order.
        Assert.Equal(LogoTone.Dark, LogoPalette.OfBgra(Pixels((0, 0, 255), 8)).Tone);
        Assert.Equal(LogoTone.Light, LogoPalette.OfBgra(Pixels((255, 255, 0), 8)).Tone);
    }

    [Fact]
    public void TheColorIsWhatTheArtIsMostlyAndNoneInArtWithoutColor()
    {
        static string Color(byte[] pixels) => LogoPalette.OfBgra(pixels).Color is { } color ? $"{color.R} {color.G} {color.B}" : "none";
        Assert.Equal("220 30 40", Color(Pixels((220, 30, 40), 10)));
        // A little white lettering on a blue mark: blue.
        var mixed = Pixels((20, 80, 200), 12);
        mixed.AsSpan(0, 4).Fill(255);
        Assert.Equal("20 80 200", Color(mixed));
        Assert.Equal("none", Color(Pixels((200, 200, 200), 10)));
        Assert.Equal("none", Color(Pixels((0, 0, 0), 10)));
        Assert.Equal("none", Color(new byte[64]));
        Assert.Equal("30 160 90", Color(Pixels((30, 160, 90), 16)));
    }
}
