using Xunit;

namespace SiloPlayer.Tests;

public sealed class ChapterThumbnailRealtimeParitySourceTests
{
    [Fact]
    public void PlayerService_PatchesCurrentChapterFromRealtimeEvent()
    {
        var source = File.ReadAllText(SourcePath("src", "SiloPlayer", "Services", "PlayerService.cs"));

        Assert.Contains("case \"chapter_thumbnail_ready\"", source);
        Assert.Contains("ApplyRealtimeChapterThumbnail(ev.Payload)", source);
        Assert.Contains("session.MediaFileId != fileId", source);
        Assert.Contains("chapter.ThumbnailUrl = thumbnailUrl", source);
        Assert.Contains("chapter.ThumbnailThumbhash = thumbnailThumbhash", source);
        Assert.Contains("osc-patch-chapter-thumbnail-url", source);
        Assert.Contains("InvokeSubscribersSafely(ChaptersChanged", source);
    }

    [Fact]
    public void NativeOsc_PatchesOneChapterWithoutDiscardingLoadedPreviews()
    {
        var source = File.ReadAllText(SourcePath("libs", "mpv", "scripts", "silo-osc.lua"))
            .ReplaceLineEndings("\n");

        Assert.Contains("osc-patch-chapter-thumbnail-url", source);
        Assert.Contains("chapter.thumbnail_url = url", source);
        Assert.Contains("state.chapter_thumbnail_requested[chapter_index] = nil", source);
        Assert.DoesNotContain("osc-patch-chapter-thumbnail-url\", function(index, url)\n        state.chapter_thumbnails = {}", source);
    }

    [Fact]
    public void NativeChapters_RefreshesOpenChapterMenuWithoutRestartingPlayback()
    {
        var source = File.ReadAllText(SourcePath("src", "SiloPlayer", "Services", "PlayerService.NativeChapters.cs"));

        Assert.Contains("ChaptersChanged += Refresh", source);
        Assert.Contains("ChaptersChanged -= Refresh", source);
        var refreshStart = source.IndexOf("void Refresh()", StringComparison.Ordinal);
        var refreshEnd = source.IndexOf("void PositionUpdated(", refreshStart, StringComparison.Ordinal);
        Assert.True(refreshStart >= 0 && refreshEnd > refreshStart);
        var refresh = source[refreshStart..refreshEnd];
        Assert.Contains("if (!Current() || menu == null) return;", refresh);
        Assert.Contains("Volatile.Write(ref chapters, Snapshot());", refresh);
        Assert.Contains("Volatile.Write(ref active, ActiveChapter(chapters, Position));", refresh);
        Assert.Contains("menu.UpdateChoices(Choices());", refresh);
        Assert.Contains("if (dispatcher?.HasThreadAccess == true) Apply();", refresh);
        Assert.Contains("else dispatcher?.TryEnqueue(Apply);", refresh);
        Assert.DoesNotContain("Seek", refresh);
    }

    private static string SourcePath(params string[] parts)
    {
        var root = TestRepository.Root;
        return Path.Combine(new[] { root }.Concat(parts).ToArray());
    }
}
