using System.Net;
using System.Text;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

/// <summary>The fonts a server offers for a converted stream's styled subtitles (<c>font_bundle_url</c>).</summary>
public sealed class SubtitleFontBundleTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("silo-font-tests-").FullName;

    [Theory]
    [InlineData("ass", "/fonts", true)]
    [InlineData("SSA", "/fonts", true)]
    [InlineData("srt", "/fonts", false)]
    [InlineData(null, "/fonts", false)]
    [InlineData("ass", null, false)]
    [InlineData("ass", " ", false)]
    public void OnlyAStyledTrackWithABundleAddressHasAttachedFonts(string? codec, string? url, bool offered)
        => Assert.Equal(offered, SubtitleFontBundle.IsOffered(new() { Codec = codec, FontBundleUrl = url }));

    [Fact]
    public void AuthoredNamesGiveOnlyAKnownFontSuffix()
    {
        var fonts = SubtitleFontBundle.Parse(Body(("..\\..\\Startup\\run.ttf", [1]), ("C:\\Windows\\Fonts\\arial.OTF", [2]), ("font.exe", [3]),
            ("noextension", [4]), ("a.woff2/../../b", [5]), ("", [6])));
        Assert.Equal([".ttf", ".otf", ".font", ".font", ".font", ".font"], fonts.Select(font => font.Extension));
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6 }, fonts.SelectMany(font => font.Data));
    }

    [Fact]
    public void ABundleBeyondTheServersLimitsKeepsTheFontsThatFit()
    {
        var many = SubtitleFontBundle.Parse(Body([.. Enumerable.Range(0, 40).Select(i => ($"{i}.ttf", new[] { (byte)i }))]));
        Assert.Equal(Enumerable.Range(0, SubtitleFontBundle.MaxFonts).Select(i => (byte)i), many.Select(font => font.Data[0]));
        var large = SubtitleFontBundle.Parse(Body(("a.ttf", new byte[SubtitleFontBundle.MaxFontBytes - 4]), ("b.ttf", new byte[8]), ("empty.ttf", []), ("c.ttf", new byte[4])));
        Assert.Equal([SubtitleFontBundle.MaxFontBytes - 4, 4], large.Select(font => font.Data.Length));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"items\":null}")]
    [InlineData("{\"items\":[1]}")]
    [InlineData("{\"items\":[{\"name\":\"a.ttf\"}]}")]
    [InlineData("{\"items\":[{\"name\":\"a.ttf\",\"data\":\"not base64!\"}]}")]
    public void AnotherShapeIsRefused(string body) => Assert.Throws<InvalidDataException>(() => SubtitleFontBundle.Parse(Encoding.UTF8.GetBytes(body)));

    [Fact]
    public void AFileWithoutFontsHasAnEmptyBundle() => Assert.Empty(SubtitleFontBundle.Parse("{\"items\":[]}"u8.ToArray()));

    [Fact]
    public async Task TheAddressIsReadAsGivenWithoutAccountHeaders()
    {
        HttpRequestMessage? sent = null;
        using var http = new HttpClient(new Wire(request => { sent = request; return new(HttpStatusCode.OK) { Content = new ByteArrayContent(Body(("a.ttf", [7]))) }; }));
        var url = new Uri("https://silo.invalid/api/v2/stream/s/subtitles/1/fonts?file_id=42&st=a%2fb");
        Assert.Equal(new byte[] { 7 }, Assert.Single(await SubtitleFontBundle.ReadAsync(http, url, default)).Data);
        Assert.Equal(url, sent!.RequestUri);
        Assert.Null(sent.Headers.Authorization);
        Assert.False(sent.Headers.Contains("X-Profile-Id"));
    }

    [Fact]
    public async Task AMissingOrOversizedBundleIsNotRead()
    {
        using var missing = new HttpClient(new Wire(_ => new(HttpStatusCode.NotFound)));
        await Assert.ThrowsAsync<HttpRequestException>(() => SubtitleFontBundle.ReadAsync(missing, new("https://silo.invalid/fonts"), default));
        using var declared = new HttpClient(new Wire(_ =>
        {
            var content = new StreamContent(new UnreadStream()); content.Headers.ContentLength = SubtitleFontBundle.MaxResponseBytes + 1L;
            return new(HttpStatusCode.OK) { Content = content };
        }));
        await Assert.ThrowsAsync<InvalidDataException>(() => SubtitleFontBundle.ReadAsync(declared, new("https://silo.invalid/fonts"), default));
        using var endless = new HttpClient(new Wire(_ => new(HttpStatusCode.OK) { Content = new StreamContent(new EndlessStream()) }));
        await Assert.ThrowsAsync<InvalidDataException>(() => SubtitleFontBundle.ReadAsync(endless, new("https://silo.invalid/fonts"), default));
    }

    [Theory]
    [InlineData("/stream/s/subtitles/1/fonts?file_id=42&embedded_stream_index=3&st=one", "/stream/s/subtitles/1/fonts?file_id=42&embedded_stream_index=3")]
    [InlineData("/stream/s/subtitles/1/fonts?st=one&file_id=42&token=t", "/stream/s/subtitles/1/fonts?file_id=42")]
    [InlineData("/stream/s/subtitles/1/fonts", "/stream/s/subtitles/1/fonts")]
    public void ANewStreamReferenceIsTheSameBundle(string url, string identity) => Assert.Equal(identity, SubtitleFontBundle.Identity(url));

    [Fact]
    public void TheFolderHoldsEachFontOnceUnderAGeneratedNameAndNothingElse()
    {
        var folder = new SubtitleFontFolder(_temp);
        Assert.False(folder.Add([], default));
        Assert.False(Directory.Exists(folder.FolderPath));
        Assert.True(folder.Add([new(".ttf", [1, 2]), new(".otf", [3])], default));
        Assert.False(folder.Add([new(".ttf", [1, 2])], default));
        Assert.True(folder.Add([new(".ttf", [1, 2]), new(".woff2", [4])], default));
        var files = Directory.GetFiles(folder.FolderPath);
        Assert.Equal(3, files.Length);
        Assert.All(files, file => Assert.Matches("^[0-9a-f]{64}\\.(ttf|otf|woff2)$", Path.GetFileName(file)));
        Assert.Equal(folder.FolderPath, Assert.Single(Directory.GetFileSystemEntries(_temp)));
        Assert.Matches("^silo-subtitle-fonts-[0-9a-f]{32}$", Path.GetFileName(folder.FolderPath));
    }

    [Fact]
    public void AnEndedSessionLeavesNoFolderEvenWhenItsFontsArriveLater()
    {
        var folder = new SubtitleFontFolder(_temp);
        Assert.True(folder.Add([new(".ttf", [1])], default));
        folder.Delete();
        Assert.Empty(Directory.GetFileSystemEntries(_temp));
        Assert.False(folder.Add([new(".ttf", [2])], default));
        // Ended while the second font is written.
        var writing = new SubtitleFontFolder(_temp);
        IEnumerable<SubtitleFont> Fonts() { yield return new(".ttf", [1]); writing.Delete(); yield return new(".ttf", [2]); }
        Assert.False(writing.Add(Fonts(), default));
        Assert.Empty(Directory.GetFileSystemEntries(_temp));
    }

    [Fact]
    public void TheBundleAddressCarriesTheAuthorityOfItsSidecar()
    {
        using var http = new HttpClient();
        var api = new SiloApiClient(http); api.SetBaseUrl("https://example.test"); api.SetAccessToken("fixture-account");
        using var auth = new AuthService(api, new AuthApi(api));
        using var manager = new PlaybackManager(new(api), new(api), auth, api);
        SubtitleTrackInfo Track(int index, string? fonts, string codec = "ass") => new() { Index = index, Codec = codec, Url = $"/stream/s/subtitles/{index}.ass", FontBundleUrl = fonts };
        var integrated = Track(0, "/api/v2/stream/s/subtitles/0/fonts?file_id=42&st=a%2fb");
        var worker = Track(1, "https://node.fixture/stream/s/subtitles/1/fonts?st=a%2fb");
        var local = Track(2, "file:///C:/fonts.json");
        var plain = Track(3, "/api/v2/stream/s/subtitles/3/fonts", "srt");
        typeof(PlaybackManager).GetProperty("CurrentSession")!.SetValue(manager, new PlaybackStartResponse { SubtitleUrls = [integrated, worker, local, plain] });
        Assert.Equal("https://example.test/api/v2/stream/s/subtitles/0/fonts?file_id=42&st=a%2fb&token=fixture-account", manager.GetSubtitleFontBundleUrl(integrated));
        Assert.Equal("https://node.fixture/stream/s/subtitles/1/fonts?st=a%2fb", manager.GetSubtitleFontBundleUrl(worker));
        Assert.Null(manager.GetSubtitleFontBundleUrl(local));
        Assert.Null(manager.GetSubtitleFontBundleUrl(plain));
        Assert.Null(manager.GetSubtitleFontBundleUrl(Track(0, integrated.FontBundleUrl)));
    }

    [Fact]
    public void EveryDeliveryDeclaresAttachedFonts()
    {
        var (_, context) = MpvNativePlaybackCapabilities.CreateProtocolV3Profile("test");
        Assert.NotEmpty(context.Deliveries);
        Assert.All(context.Deliveries.Values, delivery => Assert.True(delivery.Subtitles!.FontAttachments && delivery.Subtitles.AssStyling));
    }

    [Fact]
    public void LateFontsChangeTheSubtitleOnlyUnderTheAddGateAndPlaybackRemovesThemAtItsEnd()
    {
        string Read(string name) => File.ReadAllText(Path.Combine(TestRepository.Root, "src", "SiloPlayer", "Services", name));
        var fonts = Read("PlayerService.SubtitleFonts.cs");
        var apply = fonts[fonts.IndexOf("private void ApplyAttachedSubtitleFonts(", StringComparison.Ordinal)..];
        var gate = apply.IndexOf("lock (_subtitleAddGate)", StringComparison.Ordinal);
        var state = apply.IndexOf("lock (_subtitleTrackStateLock)", StringComparison.Ordinal);
        Assert.True(gate >= 0 && gate < state && state < apply.IndexOf(".AddSubtitle(", StringComparison.Ordinal));
        Assert.Equal(1, fonts.Split(".AddSubtitle(").Length - 1);
        Assert.DoesNotContain("LogToFile(\"state_trace.txt\", $\"Attached subtitle fonts skipped: {ex}", fonts, StringComparison.Ordinal);
        var sync = Read("PlayerService.SubtitleSync.cs");
        var stop = sync[sync.IndexOf("private void StopSubtitleSync()", StringComparison.Ordinal)..sync.IndexOf("private void EnsureSubtitleSync()", StringComparison.Ordinal)];
        Assert.Contains("retiredFonts?.Retire();", stop, StringComparison.Ordinal);
    }

    public void Dispose() => Directory.Delete(_temp, recursive: true);

    private static byte[] Body(params (string Name, byte[] Data)[] fonts)
        => JsonSerializer.SerializeToUtf8Bytes(new { items = fonts.Select(font => new { name = font.Name, data = Convert.ToBase64String(font.Data) }) });

    private sealed class Wire(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(respond(request));
    }

    private class EndlessStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => count;
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class UnreadStream : EndlessStream
    {
        public override int Read(byte[] buffer, int offset, int count) => throw new InvalidOperationException("A declared oversize body must not be read.");
    }
}
