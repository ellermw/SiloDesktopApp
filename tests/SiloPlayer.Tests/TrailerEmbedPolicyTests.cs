using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public sealed class TrailerEmbedPolicyTests
{
    [Fact]
    public void ThePageEmbedsThePrivacyEnhancedPlayerAndNamesItselfAsTheReferrer()
    {
        var html = TrailerEmbedPolicy.PageHtml(TrailerEmbedPolicy.PageUrl("aqz-KE_bpKQ"));

        Assert.NotNull(html);
        Assert.Contains("<iframe src=\"https://www.youtube-nocookie.com/embed/aqz-KE_bpKQ?autoplay=1\"", html);
        Assert.Contains("allow=\"autoplay; encrypted-media; fullscreen\"", html);
        // Without a referrer YouTube shows "Error 153" instead of the video.
        Assert.Contains("referrerpolicy=\"strict-origin-when-cross-origin\"", html);
        Assert.DoesNotContain("no-referrer", html);
    }

    [Theory]
    [InlineData("https://silo-trailer.local/?v=abc\"><script>")]
    [InlineData("https://silo-trailer.local/?v=")]
    [InlineData("https://silo-trailer.local/?v=abc&x=1")]
    [InlineData("https://silo-trailer.local/other?v=abc")]
    [InlineData("http://silo-trailer.local/?v=abc")]
    [InlineData("https://silo-trailer.local:8443/?v=abc")]
    [InlineData("https://user@silo-trailer.local/?v=abc")]
    [InlineData("https://www.youtube.com/?v=abc")]
    [InlineData("about:blank")]
    [InlineData(null)]
    public void NothingButAPageAddressWithASafeKeyGetsADocument(string? uri) =>
        Assert.Null(TrailerEmbedPolicy.PageHtml(uri));

    [Theory]
    [InlineData("dQw4w9WgXcQ", true)]
    [InlineData("a-b_c", true)]
    [InlineData("", false)]
    [InlineData(" ", false)]
    [InlineData("abc?autoplay=0", false)]
    [InlineData("abc/def", false)]
    [InlineData(null, false)]
    public void OnlyPlainYouTubeKeysAreSafe(string? key, bool safe) =>
        Assert.Equal(safe, TrailerEmbedPolicy.IsSafeYouTubeKey(key));

    [Fact]
    public void TheWebViewDataFolderIsUnderTheAppsOwnLocalDataNotBesideTheProgram()
    {
        var previous = Environment.GetEnvironmentVariable(TrailerEmbedPolicy.DataDirectoryVariable);
        try
        {
            Environment.SetEnvironmentVariable(TrailerEmbedPolicy.DataDirectoryVariable, null);
            Assert.Equal(
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SiloPlayer", "trailer-webview"),
                TrailerEmbedPolicy.DataDirectory);
        }
        finally { Environment.SetEnvironmentVariable(TrailerEmbedPolicy.DataDirectoryVariable, previous); }
    }
}
