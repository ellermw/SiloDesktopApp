using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public class LibraryPosterBindingTests
{
    [Theory]
    [InlineData("https://example.test/poster?width=300&X-Amz-Signature=old", "https://example.test/poster?X-Amz-Signature=new&width=300", false)]
    [InlineData("https://example.test/backdrop?X-Goog-Signature=old", "https://example.test/backdrop?X-Goog-Signature=new", false)]
    [InlineData("https://fixture.s3.amazonaws.com/poster?width=300&X-Amz-Signature=old", "https://fixture.s3.amazonaws.com/poster?X-Amz-Signature=new&width=300", true)]
    [InlineData("https://storage.googleapis.com/fixture/backdrop?X-Goog-Signature=old", "https://storage.googleapis.com/fixture/backdrop?X-Goog-Signature=new", true)]
    [InlineData("https://fixture.s3.us-west-2.amazonaws.com/p?X-Amz-Signature=a", "https://fixture.s3.us-west-2.amazonaws.com/p?X-Amz-Signature=b", true)]
    [InlineData("https://s3.amazonaws.com.example.test/p?X-Amz-Signature=a", "https://s3.amazonaws.com.example.test/p?X-Amz-Signature=b", false)]
    [InlineData("https://example.test/poster?width=300", "https://example.test/poster?width=600", false)]
    [InlineData("https://example.test/poster", "https://example.test/other-poster", false)]
    [InlineData("https://example.test/poster", null, false)]
    [InlineData(null, null, true)]
    public void ArtworkIdentityIgnoresOnlyVolatileUrlParts(string? previous, string? next, bool same)
        => Assert.Equal(same, LibraryPosterBinding.HasSameArtworkUrl(previous, next));

    [Fact]
    public void RenewedSignatureDoesNotClearTheSamePoster()
    {
        var old = new MediaItem { ContentId = "movie", PosterUrl = "https://fixture.s3.amazonaws.com/poster?width=300&X-Amz-Signature=old" };
        var updated = new MediaItem { ContentId = "movie", PosterUrl = "https://fixture.s3.amazonaws.com/poster?X-Amz-Signature=new&width=300" };
        Assert.False(LibraryPosterBinding.RequiresReload(old, updated));
        updated.PosterUrl = "https://fixture.s3.amazonaws.com/poster?width=600&X-Amz-Signature=new";
        Assert.True(LibraryPosterBinding.RequiresReload(old, updated));
    }

    [Fact]
    public void MetadataRebindDoesNotRestartUnchangedArtwork()
    {
        var old = new MediaItem { ContentId = "movie", Title = "Old", PosterUrl = "https://example.test/poster" };
        var updated = new MediaItem { ContentId = "movie", Title = "New", PosterUrl = old.PosterUrl };
        Assert.False(LibraryPosterBinding.RequiresReload(old, updated));
    }

    [Theory]
    [InlineData("other", "https://example.test/poster", null)]
    [InlineData("movie", "https://example.test/new-poster", null)]
    [InlineData("movie", null, "https://example.test/poster")]
    public void RecycledOrChangedArtworkMustReload(string id, string? poster, string? backdrop)
    {
        var old = new MediaItem { ContentId = "movie", PosterUrl = "https://example.test/poster" };
        var updated = new MediaItem { ContentId = id, PosterUrl = poster, BackdropUrl = backdrop };
        Assert.True(LibraryPosterBinding.RequiresReload(old, updated));
    }

    [Theory]
    [InlineData(180, 270, false, 256, 0)]   // a poster fills the frame across its width
    [InlineData(180, 270, true, 0, 400)]    // a backdrop fills it top to bottom: decoded by height
    [InlineData(180, 180, true, 0, 256)]    // square audiobook frame
    [InlineData(196, 294, false, 256, 0)]   // cards a few pixels apart share a bucket
    [InlineData(210, 315, false, 320, 0)]
    [InlineData(100, 150, false, 128, 0)]   // small grid cards decode for their size, not a 200 floor
    [InlineData(85, 127.5, false, 128, 0)]
    [InlineData(73, 109.5, false, 96, 0)]
    [InlineData(48, 72, false, 96, 0)]
    [InlineData(128, 192, false, 160, 0)]
    [InlineData(85, 127.5, true, 0, 160)]
    [InlineData(600, 900, false, 640, 0)]
    [InlineData(600, 900, true, 0, 960)]
    public void ArtworkDecodesToFillItsFrame(double width, double height, bool backdrop, int decodeWidth, int decodeHeight)
    {
        Assert.Equal((decodeWidth, decodeHeight), LibraryPosterBinding.DecodeSize(width, height, backdrop));
    }

    [Theory]
    [InlineData(128, 0, 100, 150, false)]  // still within what was decoded
    [InlineData(128, 0, 128, 192, false)]
    [InlineData(128, 0, 129, 194, true)]
    [InlineData(200, 0, 85, 128, false)]   // a smaller card keeps the bitmap it has
    [InlineData(0, 160, 128, 160, false)]
    [InlineData(0, 160, 128, 161, true)]
    public void ArtworkIsDecodedAgainOnlyWhenItsFrameOutgrowsIt(int decodedWidth, int decodedHeight, double width, double height, bool redecode)
        => Assert.Equal(redecode, LibraryPosterBinding.NeedsRedecode((decodedWidth, decodedHeight), width, height));
}
