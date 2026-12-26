using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services.Tv;

namespace SiloPlayer.Tests.LiveGuide;

public sealed class ChannelMonogramTests
{
    [Theory]
    [InlineData("Series Marathon", "SM")]
    [InlineData("News", "NE")]
    [InlineData("ABC News HD", "AN")]
    [InlineData("5 USA", "5U")]
    // A prefix every channel of a source shares says nothing about this one.
    [InlineData("(ZZTV 815) | Nature Hour", "NH")]
    [InlineData("(ZZTV 815) | sport", "SP")]
    [InlineData("[UK] Morning Show", "MS")]
    [InlineData("UK | Kids", "KI")]
    [InlineData("  \u00ab Cin\u00e9ma \u00bb  ", "CI")]
    [InlineData("Rock & Roll", "RR")]
    [InlineData("Channel-4", "C4")]
    [InlineData("\u00e9clair tv", "\u00c9T")]
    // Nothing but a bracketed part: its own letters and digits.
    [InlineData("(ZZTV 815)", "Z8")]
    [InlineData("(815) |", "81")]
    [InlineData("#1", "1")]
    // A quality or variant tag after the name says nothing of the channel.
    [InlineData("Daily News | HD", "DN")]
    [InlineData("ZZ | Daily News | 4K", "DN")]
    [InlineData("ZZ | Harbour One | +1", "HO")]
    [InlineData("Harbour One | (Backup)", "HO")]
    [InlineData("Harbour One | 1080p | HEVC", "HO")]
    [InlineData("HD", "HD")]
    [InlineData("ZZ | HD", "ZZ")]
    // A two-letter region before a colon is a prefix; a title with a colon is a title.
    [InlineData("ZZ: Garden Channel", "GC")]
    [InlineData("zz : garden channel", "GC")]
    [InlineData("Coast: Rescue", "CR")]
    [InlineData("QRS: Harbour", "QH")]
    [InlineData("ZZ:", "ZZ")]
    // Brackets close with their own kind, inside one another, in any script.
    [InlineData("(Source [1] extra) Nature", "NA")]
    [InlineData("\u3010\u4f8b\u3011Harbour One", "HO")]
    [InlineData("\uff08\u4f8b\uff09\u300c\u4e8c\u300dGarden", "GA")]
    [InlineData("(Open Harbour", "OH")]
    [InlineData("\u00dcn\u00efcode \u00d1ame", "\u00dc\u00d1")]
    // An initial is a whole character as it is read: the consonant with its vowel sign.
    [InlineData("\u0938\u093e\u0917\u0930 \u0926\u0930\u094d\u0936\u0928", "\u0938\u093e\u0926")]
    [InlineData("\ud83d\udcfa Harbour \ud83c\udfac One", "HO")]
    [InlineData("| - |", "?")]
    [InlineData("", "?")]
    public void AChannelsInitialsAreThoseOfThePartThatTellsItFromItsNeighbours(string name, string initials)
    {
        using var english = AppStrings.UseForCurrentFlow(TvJson.English);
        Assert.Equal(initials, ChannelMonogram.Of(name));
    }
}
