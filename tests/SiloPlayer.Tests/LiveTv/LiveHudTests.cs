using SiloPlayer.Core.Models.LiveTv;
using SiloPlayer.Core.Services.LiveTv;
using SiloPlayer.Player;

namespace SiloPlayer.Tests.LiveTv;

public sealed class ChannelTileTests
{
    // The cases of the WebUI's channelName.test.ts.
    [Theory]
    [InlineData("Series Marathon", "SM")]
    [InlineData("News", "NE")]
    [InlineData("ABC News HD", "AN")]
    [InlineData("5 USA", "5U")]
    [InlineData("(ZZTV 815) | Nature Hour", "NH")]
    [InlineData("(ZZTV 815) | sport", "SP")]
    [InlineData("[UK] Morning Show", "MS")]
    [InlineData("UK | Kids", "KI")]
    [InlineData("  « Cinéma »  ", "CI")]
    [InlineData("Rock & Roll", "RR")]
    [InlineData("Channel-4", "C4")]
    [InlineData("éclair tv", "ÉT")]
    [InlineData("(ZZTV 815)", "Z8")]
    [InlineData("(815) |", "81")]
    [InlineData("#1", "1")]
    [InlineData("Daily News | HD", "DN")]
    [InlineData("ZZ | Daily News | 4K", "DN")]
    [InlineData("ZZ | Harbour One | +1", "HO")]
    [InlineData("Harbour One | (Backup)", "HO")]
    [InlineData("Harbour One | 1080p | HEVC", "HO")]
    [InlineData("HD", "HD")]
    [InlineData("ZZ | HD", "ZZ")]
    [InlineData("ZZ: Garden Channel", "GC")]
    [InlineData("zz : garden channel", "GC")]
    [InlineData("Coast: Rescue", "CR")]
    [InlineData("QRS: Harbour", "QH")]
    [InlineData("ZZ:", "ZZ")]
    [InlineData("(Source [1] extra) Nature", "NA")]
    [InlineData("【例】Harbour One", "HO")]
    [InlineData("（例）「二」Garden", "GA")]
    [InlineData("(Open Harbour", "OH")]
    [InlineData("Ünïcode Ñame", "ÜÑ")]
    [InlineData("सागर दर्शन", "साद")]
    [InlineData("📺 Harbour 🎬 One", "HO")]
    [InlineData("| - |", "?")]
    [InlineData("", "?")]
    [InlineData(null, "?")]
    public void InitialsComeFromThePartThatTellsAChannelFromItsNeighbours(string? name, string initials)
        => Assert.Equal(initials, ChannelTile.Monogram(name));

    [Fact]
    public void AColorThisBuildDoesNotKnowReadsAsNone()
    {
        Assert.Equal(0x2563EB, ChannelTile.ColorOf("blue")!.Value.Tile);
        Assert.True(ChannelTile.ColorOf("slate")!.Value.Edged);
        Assert.Null(ChannelTile.ColorOf("chartreuse"));
        Assert.Null(ChannelTile.ColorOf(null));
    }

    private static byte[] Art(int count, byte grey, byte alpha, int clear)
        => [.. Enumerable.Range(0, count).SelectMany(i => i < clear ? new byte[4] : [grey, grey, grey, alpha])];

    [Fact]
    public void ALogoIsJudgedByItsOpaquePixels()
    {
        Assert.True(ChannelTileBitmap.IsLightArt(Art(100, 240, 255, 40)));
        Assert.False(ChannelTileBitmap.IsLightArt(Art(100, 20, 255, 40)));
        // Mid-grey art, and one that brings its own ground.
        Assert.Null(ChannelTileBitmap.IsLightArt(Art(100, 130, 255, 40)));
        Assert.Null(ChannelTileBitmap.IsLightArt(Art(100, 240, 255, 0)));
        Assert.Null(ChannelTileBitmap.IsLightArt(Art(100, 240, 255, 100)));
    }

    [Fact]
    public void TheTileHasRoundCornersAndTheLogoInItsMiddle()
    {
        Assert.Equal((36, 18), ChannelTileBitmap.LogoSize(48, 200, 100));
        Assert.Equal((36, 36), ChannelTileBitmap.LogoSize(48, 10, 10));
        var (width, height) = ChannelTileBitmap.LogoSize(48, 200, 100);
        byte[] logo = [.. Enumerable.Range(0, width * height).SelectMany(_ => new byte[] { 255, 255, 255, 128 })];
        var tile = ChannelTileBitmap.Compose(48, 12, 0x102030, logo, width, height);
        byte[] At(int x, int y) => tile[((y * 48 + x) * 4)..((y * 48 + x) * 4 + 4)];
        Assert.Equal(new byte[] { 0, 0, 0, 0 }, At(0, 0));
        Assert.Equal(new byte[] { 0x30, 0x20, 0x10, 255 }, At(24, 2));
        // Half of the logo's white over the ground.
        Assert.InRange(At(24, 24)[2], 0x80, 0x90);
        Assert.Equal(255, At(24, 24)[3]);

        var steps = ChannelTileBitmap.InSteps(tile, 5);
        Assert.Equal(tile.Length * 5, steps.Length);
        Assert.Equal(tile, steps[(tile.Length * 4)..]);
        Assert.Equal(51, steps[(24 * 48 + 24) * 4 + 3]);
    }
}

public sealed class LiveCoverBitmapTests
{
    private static byte[] Flat(int width, int height, byte blue, byte green, byte red)
        => [.. Enumerable.Range(0, width * height).SelectMany(_ => new byte[] { blue, green, red, 255 })];

    [Fact]
    public void ThePictureIsDimmedAndNoMoreOpaqueThanItsStrongestColor()
    {
        var cover = LiveCoverBitmap.FromPicture(Flat(48, 27, 100, 100, 100), 48, 27, 1280, 720, 1, []);
        Assert.Equal((640, 360), LiveCoverBitmap.TargetSize(1280, 720));
        Assert.Equal(640 * 360 * 4, cover.Length);
        // Over black: the picture at 32 %. Over near-white text: still near white.
        for (var i = 0; i < cover.Length; i += 4 * 997)
        {
            Assert.InRange(cover[i], 31, 33);
            Assert.Equal(cover[i], cover[i + 3]);
            Assert.InRange(cover[i] + 245 * (255 - cover[i + 3]) / 255, 240, 255);
        }
        var red = LiveCoverBitmap.FromPicture(Flat(48, 27, 0, 0, 200), 48, 27, 1280, 720, 1, []);
        Assert.Equal(red[2], red[3]);
        Assert.InRange(red[2], 60, 80);
        Assert.Equal(0, red[0]);
    }

    [Fact]
    public void ThePictureIsBlurredAcrossTheFrame()
    {
        var half = new byte[64 * 36 * 4];
        for (var i = 0; i < half.Length; i += 4) half[i] = half[i + 1] = half[i + 2] = i / 4 % 64 < 32 ? (byte)0 : (byte)255;
        var cover = LiveCoverBitmap.FromPicture(half, 64, 36, 1280, 720, 1, []);
        int At(int x) => cover[(180 * 640 + x) * 4];
        Assert.Equal(0, At(10));
        Assert.InRange(At(320), 30, 52);
        Assert.InRange(At(630), 80, 82);
        Assert.True(At(310) < At(320) && At(320) < At(330));
    }

    [Fact]
    public void TheButtonsKeepTheirOwnGround()
    {
        var cover = LiveCoverBitmap.FromPicture(Flat(48, 27, 255, 255, 255), 48, 27, 1280, 720, 1, [new(32, 24, 200, 44, 22)]);
        int At(int x, int y) => cover[(y / 2 * 640 + x / 2) * 4 + 3];
        Assert.Equal(0, At(130, 46));
        Assert.Equal(0, At(40, 46));
        Assert.InRange(At(130, 90), 80, 82);
        // Right at its edge the picture is whole: no dark ring stands around the button.
        Assert.InRange(At(130, 74), 80, 82);
        // Outside its round end, inside its box.
        Assert.True(At(24, 20) > 60);
    }

    [Fact]
    public void AFirstTuneGlowsInTheChannelsColor()
    {
        var glow = LiveCoverBitmap.Glow(0x2563EB, 1280, 720, 1, []);
        byte[] At(int x, int y) => glow[((y * 640 + x) * 4)..((y * 640 + x) * 4 + 4)];
        var middle = At(320, 151);
        Assert.InRange(middle[0], 60, 66);
        Assert.InRange(middle[2], 8, 11);
        Assert.Equal(middle[0], middle[3]);
        Assert.Equal(new byte[] { 0, 0, 0, 0 }, At(2, 355));
        Assert.True(LiveCoverBitmap.Glow(null, 1280, 720, 1, [])[(151 * 640 + 320) * 4 + 3] > 30);
    }
}

public sealed class LiveHudTextTests
{
    private static readonly LiveTimes Times = new(TimeZoneInfo.Utc, "12h");
    private static DateTimeOffset At(string time) => DateTimeOffset.Parse("2026-01-02T" + time + "Z", System.Globalization.CultureInfo.InvariantCulture);
    private static TvPlayProgram Program(string start, string end) => new() { Id = "p", Title = "The Lighthouse", StartAt = At(start), EndAt = At(end) };

    [Theory]
    [InlineData("21:00:00", "21:30:00", "9:00 PM – 9:30 PM")]
    // Minutes would misread a short clip, but a minute that starts and ends on the minute says all it has.
    [InlineData("10:06:43", "10:07:03", "10:06:43 AM – 10:07:03 AM")]
    [InlineData("10:06:03", "10:06:43", "10:06:03 AM – 10:06:43 AM")]
    [InlineData("10:06:00", "10:07:00", "10:06 AM – 10:07 AM")]
    public void ASpanIsToldInMinutesUnlessTheyWouldMisread(string start, string end, string range)
        => Assert.Equal(range, LiveHudText.Range(Program(start, end), Times));

    [Theory]
    [InlineData("20:23:00", "1h 7m left")]
    [InlineData("20:53:30", "37m left")]
    [InlineData("21:29:00", "1m left")]
    [InlineData("21:29:48", "12s left")]
    [InlineData("21:30:00", "")]
    public void WhatIsLeftIsRoundedUpAndCountedAtTheEnd(string now, string left)
        => Assert.Equal(left, LiveHudText.TimeLeft(Program("20:00:00", "21:30:00"), At(now).ToUnixTimeMilliseconds()));

    [Theory]
    [InlineData("20:53:30", 30_000)]
    [InlineData("20:53:00", 60_000)]
    [InlineData("21:28:40", 1_000)]
    [InlineData("21:28:30", 1_000)]
    public void ItsClockTicksOnlyWhenItSaysSomethingElse(string now, double wait)
        => Assert.Equal(wait, LiveHudText.NextTickMs(Program("20:00:00", "21:30:00"), At(now).ToUnixTimeMilliseconds()));

    [Fact]
    public void AnOverProgramHasNoClock() => Assert.Null(LiveHudText.NextTickMs(Program("20:00:00", "21:30:00"), At("21:30:00").ToUnixTimeMilliseconds()));

    [Fact]
    public void ATitleHasOneMark()
    {
        var program = Program("20:00:00", "21:30:00") with { IsLive = true, IsPremiere = true, IsNew = true };
        Assert.Equal(ProgramBadge.Live, LiveHudText.BadgeOf(program, At("21:00:00").ToUnixTimeMilliseconds()));
        Assert.Equal(ProgramBadge.Premiere, LiveHudText.BadgeOf(program, At("22:00:00").ToUnixTimeMilliseconds()));
        Assert.Equal(ProgramBadge.New, LiveHudText.BadgeOf(program with { IsLive = false, IsPremiere = null }, 0));
        Assert.Equal(ProgramBadge.None, LiveHudText.BadgeOf(Program("20:00:00", "21:30:00"), 0));
    }

    [Fact]
    public void AnEpisodeIsItsNumberAndItsName()
    {
        var program = Program("20:00:00", "21:30:00");
        Assert.Equal("", LiveHudText.EpisodeLine(program));
        Assert.Equal("S2:E6", LiveHudText.EpisodeLine(program with { SeasonNumber = 2, EpisodeNumber = 6 }));
        Assert.Equal("S2:E6 · Storm", LiveHudText.EpisodeLine(program with { SeasonNumber = 2, EpisodeNumber = 6, Subtitle = "Storm" }));
        Assert.Equal("Storm", LiveHudText.EpisodeLine(program with { SeasonNumber = 2, Subtitle = "Storm" }));
    }

    [Fact]
    public void WhatFollowsStartsWhenTheProgramShownIsOver()
    {
        TvPlaySlot[] listed = [new() { Program = Program("20:00:00", "20:30:00") }, new() { Program = Program("20:30:00", "21:00:00") with { Id = "next" } }];
        Assert.Equal("next", LiveHudText.NextAfter(listed[0].Program, listed)!.Program.Id);
        Assert.Null(LiveHudText.NextAfter(listed[1].Program, listed));
        Assert.Null(LiveHudText.NextAfter(null, listed));
    }

    [Fact]
    public void AZoneIsNamedInAFewLettersOrByItsOffset()
    {
        var newYork = LiveZone.Find("America/New_York")!;
        Assert.Contains(LiveZone.Abbreviation(newYork, At("12:00:00"), "en-US"), new[] { "EST", "GMT−5", "GMT-5" });
        Assert.NotEmpty(LiveZone.Abbreviation(LiveZone.Find("Asia/Kathmandu")!, At("12:00:00"), "en-US"));
        Assert.Null(LiveZone.Find("Nowhere/Atlantis"));
        Assert.Null(LiveZone.Find(null));
    }
}

public sealed class MpvPlayerLiveTvTests
{
    [Fact]
    public void DirectTakesOnlyTheCheckedTracksAndSelectsClosedCaptionsByCodec()
    {
        var options = MpvPlayer.DirectLiveFileOptions.ToDictionary(pair => pair.Name, pair => pair.Value);
        Assert.Equal("1", options["vid"]);
        Assert.Equal("1", options["aid"]);
        Assert.Equal("no", options["sid"]);
        Assert.Equal("no", options["cache-on-disk"]);
        Assert.Equal("0", options["demuxer-max-back-bytes"]);
        Assert.Equal("0.25", options["demuxer-lavf-analyzeduration"]);
        var dvb = new NativeSubtitleTrack(1, 2, null, "dvb_subtitle", null, null);
        Assert.Null(MpvPlayer.CaptionTrack([dvb]));
        Assert.Equal(2, MpvPlayer.CaptionTrack([dvb, new(2, null, null, "eia_608", null, null)]));
    }

    [Fact]
    public void EachFileOptionIsGivenByItsLength()
    {
        Assert.Equal("a=%2%no,b=%3%x=1,c=%2%é", MpvPlayer.FileOptions([("a", "no"), ("b", "x=1"), ("c", "é")]));
        var options = MpvPlayer.FileOptions(MpvPlayer.LiveFileOptions);
        Assert.Contains("rebase-start-time=%2%no", options);
        Assert.Contains("demuxer-lavf-o=%16%prefer_x_start=1", options);
        Assert.Contains("keep-open=%2%no", options);
        // A short way back is in what has played already.
        Assert.Contains("demuxer-max-back-bytes=%6%256MiB", options);
        // The captions inside the picture are decoded, and not drawn by mpv.
        Assert.Contains("sub-create-cc-track=%3%yes,sid=%1%1,sub-visibility=%2%no", options);
    }

    [Fact]
    public void ThePictureIsCopiedSmallWithoutItsPadding()
    {
        // Four pixels wide, two high, with a row's padding; left half blue, right half red.
        const int stride = 4 * 4 + 8;
        var source = new byte[stride * 2];
        for (var y = 0; y < 2; y++)
            for (var x = 0; x < 4; x++) source[y * stride + x * 4 + (x < 2 ? 0 : 2)] = 200;
        var small = MpvPlayer.Shrink(source, 4, 2, stride, 2);
        Assert.Equal((2, 1), (small.Width, small.Height));
        Assert.Equal(new byte[] { 200, 0, 0, 255, 0, 0, 200, 255 }, small.Pixels);
        Assert.Equal((4, 2), (MpvPlayer.Shrink(source, 4, 2, stride, 480) is var same ? (same.Width, same.Height) : default));
    }
}
