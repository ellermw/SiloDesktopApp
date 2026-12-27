using System.Net;
using System.Text;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.LiveTv;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services.LiveTv;

namespace SiloPlayer.Tests.LiveTv;

/// <summary>When a channel's logo is up and what it looks like: the WebUI's <c>onScreenLogo.test.ts</c> and styles.</summary>
public sealed class OnScreenLogoRulesTests
{
    private static readonly TvPlayOnScreenLogo Every10For20 = new()
    {
        Enabled = true, Corner = "bottom_right", Anchor = "picture", Style = "color", WidthPercent = 9, MarginXPercent = 4, MarginYPercent = 4,
        OpacityPercent = 60, EverySeconds = 600, ShowSeconds = 20, AvoidCredits = true, ShowOnTune = true,
    };

    /// <summary>The seconds at which the logo comes up and goes, over the first <paramref name="length"/> seconds.</summary>
    private static List<int> Showings(TvPlayOnScreenLogo logo, int length, params LogoQuietSpan[] quiet)
    {
        var edges = new List<int>();
        var up = false;
        for (var second = 0; second < length; second++)
        {
            var now = OnScreenLogoRules.IsUp(logo, second, quiet);
            if (now != up) edges.Add(second);
            up = now;
        }
        return edges;
    }

    [Fact]
    public void ItComesUpOnceAPeriodByThePositionInTheProgram()
        => Assert.Equal([0, 20, 600, 620, 1200, 1220], Showings(Every10For20, 1300));

    [Fact]
    public void ItWaitsForAnIntroToEndThroughOneSpanIntoTheNext()
        => Assert.Equal([90, 110, 600, 620], Showings(Every10For20, 700, new(0, 45), new(45, 90)));

    [Fact]
    public void ItGoesWhenTheCreditsBeginAndSkipsAPeriodTheyFill()
    {
        Assert.Equal([0, 20, 600, 610, 1900, 1920], Showings(Every10For20, 2000, new LogoQuietSpan(610, 1900)));
        // 1900 is in the period due at 1800; the one due at 1200 had no room.
        Assert.False(OnScreenLogoRules.IsUp(Every10For20, 1250, [new(610, 1900)]));
    }

    [Fact]
    public void AShortMarkerEndsEvenAShowingDelayedByAnotherMarker()
        => Assert.Equal([0, 5, 604, 610], Showings(Every10For20, 650, new(5, 8), new(599, 604), new(610, 612)));

    [Fact]
    public void WithNoPeriodItStaysUpButForQuietSpans()
        => Assert.Equal([0, 50, 60], Showings(Every10For20 with { EverySeconds = 0 }, 200, new LogoQuietSpan(50, 60)));

    [Fact]
    public void ItIsNeverUpWhenOffOrBeforeThePictureHasAPosition()
    {
        Assert.False(OnScreenLogoRules.IsUp(Every10For20 with { Enabled = false }, 5, []));
        Assert.False(OnScreenLogoRules.IsUp(Every10For20, double.NaN, []));
    }

    [Theory]
    [InlineData("middle", "picture", "color")]
    [InlineData("top_left", "window", "color")]
    [InlineData("top_left", "screen", "outline")]
    [InlineData(null, "screen", "white")]
    public void WhatIsNotKnownDrawsNothing(string? corner, string anchor, string style)
    {
        Assert.False(OnScreenLogoRules.CanDraw(Every10For20 with { Corner = corner, Anchor = anchor, Style = style }));
        Assert.True(OnScreenLogoRules.CanDraw(Every10For20));
        Assert.True(OnScreenLogoRules.CanDraw(Every10For20 with { Corner = "top_left", Anchor = "screen", Style = "white" }));
    }

    [Fact]
    public void EveryOccurrenceOfEveryKindIsQuietAndOnlyWhenTheLogoAvoidsThem()
    {
        var version = new FileVersion
        {
            // The list is the whole truth where there is one.
            Intro = new() { Start = 1, End = 2 },
            MarkerSegments =
            [
                new() { Kind = "credits", StartSeconds = 900, EndSeconds = 1000 }, new() { Kind = "intro", StartSeconds = 10, EndSeconds = 40 },
                new() { Kind = "recap", StartSeconds = 50, EndSeconds = 50 }, new() { Kind = "preview", StartSeconds = -1, EndSeconds = 5 },
                new() { Kind = "preview", StartSeconds = 1000, EndSeconds = 1030 },
            ],
        };
        var marked = OnScreenLogoRules.MarkedSpans(version);
        Assert.Equal(new LogoQuietSpan[] { new(10, 40), new(900, 1000), new(1000, 1030) }, marked);
        Assert.Equal(marked, OnScreenLogoRules.QuietSpans(Every10For20, marked));
        Assert.Empty(OnScreenLogoRules.QuietSpans(Every10For20 with { AvoidCredits = false }, marked));
        // An older server names one range of each kind.
        Assert.Equal(new LogoQuietSpan[] { new(0, 30), new(60, 90), new(500, 600), new(600, 620) }, OnScreenLogoRules.MarkedSpans(new FileVersion
        {
            Credits = new() { Start = 500, End = 600 }, Intro = new() { Start = 0, End = 30 },
            Preview = new() { Start = 600, End = 620 }, Recap = new() { Start = 60, End = 90 },
        }));
        Assert.Empty(OnScreenLogoRules.MarkedSpans(null));
    }

    [Fact]
    public void ItMovesEveryThreeMinutesOfTheDevicesClockAndComesBack()
    {
        Assert.Equal((0, 0), OnScreenLogoRules.Shift(0));
        Assert.Equal((0, 0), OnScreenLogoRules.Shift(179));
        Assert.Equal((1, 0), OnScreenLogoRules.Shift(180));
        Assert.Equal((1, -1), OnScreenLogoRules.Shift(180 * 8));
        Assert.Equal((0, 0), OnScreenLogoRules.Shift(180 * 9));
    }

    [Theory]
    [InlineData(100, 500, 250, 100, 50)]
    [InlineData(100, 250, 500, 50, 100)]
    [InlineData(200, 100, 50, 200, 100)]
    public void TheLogoIsKeptWholeInASquare(int box, int width, int height, int wide, int tall)
        => Assert.Equal((wide, tall), OnScreenLogoBitmap.FitSize(box, width, height));

    [Fact]
    public void TheWhiteStyleKeepsHowSolidEachPixelIsAndOpacityIsOfTheWholePicture()
    {
        // A half-solid red pixel beside an empty one.
        byte[] logo = [0, 0, 200, 128, 0, 0, 0, 0];
        var color = OnScreenLogoBitmap.Compose(logo, 2, 1, white: false, sigma: 0, opacity: 0.5);
        Assert.Equal((2, 1, 0), (color.Width, color.Height, color.Pad));
        // The shadow is of the logo's own shape, under it too: a half-solid pixel comes out a little solider.
        Assert.Equal(new byte[] { 0, 0, 50, 78 }, color.Pixels[..4]);
        Assert.Equal(new byte[] { 0, 0, 0, 0 }, color.Pixels[4..]);
        var white = OnScreenLogoBitmap.Compose(logo, 2, 1, white: true, sigma: 0, opacity: 1);
        Assert.Equal(new byte[] { 128, 128, 128, 157 }, white.Pixels[..4]);
    }

    [Fact]
    public void AThinShadowStandsAroundTheLogoInItsOwnRoom()
    {
        var logo = new byte[10 * 10 * 4];
        Array.Fill(logo, (byte)255);
        var drawn = OnScreenLogoBitmap.Compose(logo, 10, 10, white: false, sigma: 1, opacity: 1);
        Assert.Equal((16, 16, 3), (drawn.Width, drawn.Height, drawn.Pad));
        int At(int x, int y, int channel) => drawn.Pixels[(y * drawn.Width + x) * 4 + channel];
        // Black just outside the logo, never stronger than 45 %; the logo itself is untouched.
        Assert.InRange(At(2, 8, 3), 20, 115);
        Assert.Equal(0, At(2, 8, 2));
        Assert.Equal((255, 255), (At(8, 8, 2), At(8, 8, 3)));
        for (var i = 0; i < drawn.Pixels.Length; i += 4) Assert.True(drawn.Pixels[i + 2] <= drawn.Pixels[i + 3], "not premultiplied");
        // As wide as the WebUI's 0.15 % of the width the logo's box is 9 % of.
        Assert.Equal(1920 * 0.0015, OnScreenLogoBitmap.ShadowSigma((int)(1920 * 0.09), 9), 1);
    }

    [Fact]
    public void LogoGeometryAndWorkAreBoundedIndependently()
    {
        Assert.False(OnScreenLogoRules.CanDraw(Every10For20 with { MarginYPercent = double.NaN }));
        Assert.False(OnScreenLogoRules.CanDraw(Every10For20 with { WidthPercent = double.PositiveInfinity }));
        Assert.False(OnScreenLogoRules.CanDraw(Every10For20 with { OpacityPercent = 101 }));
        Assert.InRange(OnScreenLogoBitmap.ShadowSigma(200, 0.01), 0, 12);
        Assert.Throws<ArgumentOutOfRangeException>(() => OnScreenLogoBitmap.Compose(new byte[4], 1, 1, false, 3000, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => OnScreenLogoBitmap.Compose(new byte[1200 * 1200 * 4], 1200, 1200, false, 0, 1));
        Assert.True(OnScreenLogoSource.Fits(400, 160));
        Assert.False(OnScreenLogoSource.Fits(4097, 1));
        Assert.False(OnScreenLogoSource.Fits(4096, 4096));
    }

    [Fact]
    public async Task ATransientWriteFailureRetriesTheSameBitmapWithoutAnotherSizeRequest()
    {
        var attempts = 0;
        var sizes = new List<(int, int)>();
        await OnScreenLogoBitmap.PublishWithRetryAsync(() =>
        {
            sizes.Add(OnScreenLogoBitmap.FitSize(130, 400, 160));
            return ++attempts == 1 ? Task.FromException(new IOException("busy")) : Task.CompletedTask;
        }, CancellationToken.None);
        Assert.Equal([(130, 52), (130, 52)], sizes);
    }

    [Fact]
    public async Task ARejectedReplacementRetriesTheInactiveFileWithoutResizing()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var files = new LiveBitmapFiles(directory.FullName);
            Assert.True(files.TryPublish([1], (_, _) => true));
            var attempts = new List<(string Path, int Revision)>();
            await OnScreenLogoBitmap.PublishWithRetryAsync(() =>
            {
                if (!files.TryPublish([2], (path, revision) =>
                {
                    attempts.Add((path, revision));
                    return attempts.Count > 1;
                })) throw new IOException("Command rejected");
                return Task.CompletedTask;
            }, CancellationToken.None);
            Assert.Equal([(files.Files[1], 1), (files.Files[1], 1)], attempts);
            Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(files.Files[0]));
            Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(files.Files[1]));
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void AFailedReplacementWriteDoesNotConsumeTheInactiveFile()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var files = new LiveBitmapFiles(directory.FullName);
            Assert.True(files.TryPublish([1], (_, _) => true));
            using (File.Open(files.Files[1], FileMode.Create, FileAccess.Write, FileShare.None))
                Assert.Throws<IOException>(() => files.TryPublish([2], (_, _) => true));
            Assert.True(files.TryPublish([3], (_, _) => true));
            Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(files.Files[0]));
            Assert.Equal(new byte[] { 3 }, File.ReadAllBytes(files.Files[1]));
        }
        finally { directory.Delete(true); }
    }

    private sealed class Server(string body) : HttpMessageHandler
    {
        public Uri? Requested { get; private set; }
        public bool OmitLength { get; init; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requested = request.RequestUri;
            var content = new StringContent(body, Encoding.UTF8, "application/json");
            if (OmitLength) content.Headers.ContentLength = null;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    [Fact]
    public async Task SignedArtworkStaysOnThePlaybackOrigin()
    {
        const string origin = "https://fixture.invalid";
        var server = new Server("art");
        using var http = new HttpClient(server);
        foreach (var address in new[] { "//other.invalid/art", "https://other.invalid/art", "http://fixture.invalid/art", "https://fixture.invalid:444/art", "file:///art" })
            await Assert.ThrowsAsync<InvalidDataException>(() => OnScreenLogoSource.ReadAsync(http, origin, address, CancellationToken.None));
        Assert.Null(server.Requested);
        await OnScreenLogoSource.ReadAsync(http, origin, "/art?sig=1", CancellationToken.None);
        Assert.Equal(new Uri(origin + "/art?sig=1"), server.Requested);
    }

    [Fact]
    public async Task RetiredArtworkIsRejectedBeforeSendingButCurrentSignaturesArePreserved()
    {
        const string origin = "https://fixture.invalid/deployment/";
        var server = new Server("art");
        using var http = new HttpClient(server);
        foreach (var address in new[] { "/api/v1/artwork/logo.png", "api%2Fv1/artwork/logo.png", origin + "API/V1/artwork/logo.png?sig=1" })
            await Assert.ThrowsAsync<InvalidDataException>(() => OnScreenLogoSource.ReadAsync(http, origin, address, CancellationToken.None));
        Assert.Null(server.Requested);
        const string signed = "api/v2/artwork/logo.png?sig=a%2Fb%3D";
        await OnScreenLogoSource.ReadAsync(http, origin, signed, CancellationToken.None);
        Assert.Equal(origin + signed, server.Requested!.AbsoluteUri);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALogoCannotExceedItsByteBudgetEvenWithoutALength(bool omitLength)
    {
        using var http = new HttpClient(new Server(new string('x', 4 * 1024 * 1024 + 1)) { OmitLength = omitLength });
        await Assert.ThrowsAsync<InvalidDataException>(() => OnScreenLogoSource.ReadAsync(http, "https://fixture.invalid", "/art", CancellationToken.None));
    }

    [Fact]
    public async Task AChannelSaysHowItsLogoStandsAndAnOlderServerNothing()
    {
        const string body = """
            {"items":[{"id":"m","name":"Movie Night","mode":"scheduled","on_screen_logo_url":"/api/v2/artwork/logo.webp?sig=1","on_screen_logo":
            {"enabled":true,"corner":"top_left","anchor":"screen","style":"white","width_percent":12,"margin_x_percent":3,"margin_y_percent":5,
            "opacity_percent":40,"every_seconds":900,"show_seconds":30,"avoid_credits":false,"show_on_tune":true}},{"id":"a","name":"Older","mode":"live"}]}
            """;
        var client = new SiloApiClient(new HttpClient(new Server(body)));
        client.SetBaseUrl("https://fixture.invalid");
        client.SetProfile("profile-1");
        var list = await new TvPlaybackApi(client).ChannelsAsync(client.CaptureIdentityContext(), new(2));
        var channel = list.Items![0];
        Assert.Equal("/api/v2/artwork/logo.webp?sig=1", channel.OnScreenLogoUrl);
        Assert.Equal(new TvPlayOnScreenLogo
        {
            Enabled = true, Corner = "top_left", Anchor = "screen", Style = "white", WidthPercent = 12, MarginXPercent = 3, MarginYPercent = 5,
            OpacityPercent = 40, EverySeconds = 900, ShowSeconds = 30, ShowOnTune = true,
        }, channel.OnScreenLogo);
        Assert.Null(list.Items[1].OnScreenLogo);
        Assert.Null(list.Items[1].OnScreenLogoUrl);
    }
}
