using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public sealed class PlaybackDeliveryUrlTests
{
    [Theory]
    [InlineData("/stream/session?st=a%2Fb%2Bc", "https://server.test/api/v2/stream/session?st=a%2Fb%2Bc")]
    [InlineData("/api/v1/stream/session/subtitles/0?st=a%2Fb", "https://server.test/api/v2/stream/session/subtitles/0?st=a%2Fb")]
    [InlineData("/api/v2/stream/session", "https://server.test/api/v2/stream/session")]
    [InlineData("/api/v2/plugin-content/plugins/example/proxy/stream?st=raw%2Fquery", "https://server.test/api/v2/plugin-content/plugins/example/proxy/stream?st=raw%2Fquery")]
    [InlineData("https://node.test/stream/v3/session?st=a%2fb%2Bc", "https://node.test/stream/v3/session?st=a%2fb%2Bc")]
    public void MapsOnlyLocalDeliveryAndPreservesSignedQueries(string path, string expected)
        => Assert.Equal(expected, PlaybackDeliveryUrl.Resolve("https://server.test", path));

    [Theory]
    [InlineData("/stream/session?st=playback-reference", true)]
    [InlineData("/stream/session", true)]
    [InlineData("/playback/transcode/session/master.m3u8?st=playback-reference", true)]
    [InlineData("/playback/transcode/session/segment/init.mp4", true)]
    [InlineData("/playback/transcode/session/segment/sub_00001.vtt", true)]
    [InlineData("https://SERVER.test:443/api/v2/stream/session", true)]
    [InlineData("https://server.test:8443/api/v2/stream/session", false)]
    [InlineData("http://server.test:443/api/v2/stream/session", false)]
    [InlineData("https://node.test/stream/direct/signature", false)]
    [InlineData("https://server.test/node/stream/remux/audio-v2/signature", false)]
    [InlineData("https://node.test/stream/remux/signature", false)]
    [InlineData("https://server.test/stream/transcode/signature/master.m3u8", false)]
    [InlineData("https://node.test/stream/v3/session/master.m3u8", false)]
    [InlineData("https://node.test/stream/v3/session", false)]
    [InlineData("https://media.test/api/v2/stream/session?st=playback-reference", false)]
    [InlineData("https://cdn.test/media/segment.m4s?signature=signature", false)]
    public void AccountTokenIsScopedToTheSignedInOrigin(string path, bool allowsAccountToken)
    {
        const string baseUrl = "https://server.test";
        var destination = new Uri(PlaybackDeliveryUrl.Resolve(baseUrl, path));
        Assert.Equal(allowsAccountToken, PlaybackDeliveryUrl.AllowsAccountToken(new Uri(baseUrl), destination));
    }
}
