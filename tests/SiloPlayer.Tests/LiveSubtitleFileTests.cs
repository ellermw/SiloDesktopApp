using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public sealed class LiveSubtitleFileTests
{
    [Theory]
    [InlineData("0f8fad5b-d9cb-469f-a165-70867728950e", 12, "0f8fad5b-d9cb-469f-a165-70867728950e-12.vtt")]
    [InlineData("session_7", 0, "session_7-0.vtt")]
    public void AnOrdinarySessionIdKeepsTheNameItAlwaysHad(string sessionId, long jobId, string expected)
        => Assert.Equal(expected, LiveSubtitleFile.NameFor(sessionId, jobId));

    [Theory]
    [InlineData("..\\..\\Roaming\\Microsoft\\Windows\\Start Menu\\Programs\\Startup\\x")]
    [InlineData("../../outside")]
    [InlineData("C:\\Users\\Public\\x")]
    [InlineData("\\\\host\\share\\x")]
    [InlineData("/rooted")]
    [InlineData("a:b")]
    [InlineData("a.b")]
    [InlineData("")]
    [InlineData(null)]
    public void ASessionIdThatCouldLeaveTheFolderIsReplacedByADigest(string? sessionId)
    {
        var folder = Path.Combine(Path.GetTempPath(), "live-subtitles");
        var name = LiveSubtitleFile.NameFor(sessionId, 5);

        Assert.Matches("^[0-9a-f]{32}-5\\.vtt$", name);
        Assert.Equal(name, Path.GetFileName(name));
        Assert.Equal(folder, Path.GetDirectoryName(Path.GetFullPath(Path.Combine(folder, name))));
        Assert.Equal(name, LiveSubtitleFile.NameFor(sessionId, 5));
    }

    [Fact]
    public void AnOverLongSessionIdIsReplacedByADigest()
        => Assert.Matches("^[0-9a-f]{32}-1\\.vtt$", LiveSubtitleFile.NameFor(new string('a', 81), 1));

    [Fact]
    public void ThePlayerNamesTheCueFileThroughTheHelper()
    {
        var player = File.ReadAllText(Path.Combine(TestRepository.Root, "src", "SiloPlayer", "Services", "PlayerService.cs"));

        Assert.Contains("_liveSubtitlePath = Path.Combine(folder, LiveSubtitleFile.NameFor(session.SessionId, jobId));", player);
        Assert.DoesNotContain("$\"{session.SessionId}-{jobId}.vtt\"", player);
    }
}
