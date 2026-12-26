using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public sealed class PlaybackUrlRedactorTests
{
    [Theory]
    [InlineData(
        "/api/v2/stream/session-uuid/subtitles/2?%73%74=fixture-stream&%64%74=fixture-download",
        "/api/v2/stream/<redacted>/subtitles/2")]
    [InlineData(
        "https://node.example/stream/transcode/signed.jwt.value/master.m3u8?token=user-token",
        "https://node.example/stream/transcode/<redacted>/master.m3u8")]
    [InlineData(
        "https://node.example/stream/direct/opaque-signature?st=secret",
        "https://node.example/stream/direct/<redacted>")]
    [InlineData(
        "https://silo.example/api/v1/stream/session-uuid/subtitles/2?token=secret",
        "https://silo.example/api/v1/stream/<redacted>/subtitles/2")]
    [InlineData(
        "/api/v1/playback/transcode/session-uuid/master.m3u8?access_token=secret",
        "/api/v1/playback/transcode/<redacted>/master.m3u8")]
    [InlineData(
        "https://silo.example/api/v2/tv/live/s/the-grant/e/3/seg_000001.ts?behind=6",
        "https://silo.example/api/v2/tv/live/s/<redacted>/e/3/seg_000001.ts")]
    [InlineData(
        "/api/v2/tv/live/s/the-grant/master.m3u8",
        "/api/v2/tv/live/s/<redacted>/master.m3u8")]
    [InlineData(
        "http://127.0.0.1:4567/master.m3u8?k=loopback-secret#fragment",
        "http://127.0.0.1:4567/master.m3u8")]
    [InlineData(
        "https://access-key:secret-key@node.example/stream/direct/signed-value?X-Amz-Signature=secret",
        "https://node.example/stream/direct/<redacted>")]
    public void Redact_RemovesPlaybackCredentialsAndQueryValues(string input, string expected)
    {
        Assert.Equal(expected, PlaybackUrlRedactor.Redact(input));
    }

    [Fact]
    public void ALiveGrantNeverStaysInOrdinaryDiagnosticText()
    {
        var text = LocalLog.RedactDiagnosticText("GET \"/api/v2/tv/live/s/the-grant/master.m3u8\" failed (https://silo.example/api/v2/tv/live/s/the-grant/e/3/index.m3u8?behind=6)");
        Assert.DoesNotContain("the-grant", text);
        Assert.Contains("/tv/live/s/<redacted>/master.m3u8", text);
    }

    [Fact]
    public void Redact_DoesNotExposeMalformedUrlQuery()
    {
        Assert.Equal("not a url", PlaybackUrlRedactor.Redact("not a url?token=secret"));
    }
}
