using System.Text;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public sealed class LtrAuthoredSubtitlesTests
{
    private const string Hebrew = "\u05e9\u05dc\u05d5\u05dd";
    private const string Arabic = "\u0645\u0631\u062d\u0628\u0627";
    private const string Mark = "\u200e";

    [Fact]
    public void MarksOnlyRtlCueLinesAndPreservesLineEndingsAndOverrides()
    {
        var input = "\uFEFF1\r\n00:00:00,000 --> 00:00:02,000\r\n"
            + "{\\an8}<i>..." + Hebrew + "</i>\r\nEnglish follows.\r\n"
            + Arabic + " -\r\n!" + Hebrew + "\r\n\r\n";
        var expected = input.Replace("{\\an8}", "{\\an8}" + Mark)
            .Replace(Arabic, Mark + Arabic)
            .Replace("!" + Hebrew, Mark + "!" + Hebrew);
        var marked = LtrAuthoredSubtitles.Mark(Encoding.UTF8.GetBytes(input), ".srt");
        Assert.Equal(expected, Encoding.UTF8.GetString(marked));
        Assert.Same(marked, LtrAuthoredSubtitles.Mark(marked, ".srt"));
    }

    [Fact]
    public void WebVttPreservesTimingSettingsAndAlreadyMarkedLines()
    {
        var input = "WEBVTT\r\n\r\n00:01.000 --> 00:02.000 line:90%\r\r\n"
            + Mark + "..." + Hebrew + "\r\r\n..." + Hebrew + "\r\r\n!" + Arabic + "\r\r\n" + Hebrew + " -";
        var bytes = LtrAuthoredSubtitles.Mark(Encoding.UTF8.GetBytes(input), ".vtt");
        var expected = "WEBVTT\r\n\r\n00:01.000 --> 00:02.000 line:90%\r\r\n"
            + Mark + "..." + Hebrew + "\r\r\n" + Mark + "..." + Hebrew + "\r\r\n" + Mark + "!" + Arabic + "\r\r\n" + Mark + Hebrew + " -";
        Assert.Equal(expected, Encoding.UTF8.GetString(bytes));
    }

    [Fact]
    public void ExplicitDirectionSurvivesTrackWideMarking()
    {
        var moved = string.Concat(Enumerable.Repeat("!" + Hebrew + "\n", 7));
        var directed = "\u200f" + Hebrew + ".\n\u061c" + Arabic + ".\n<i>&rlm;" + Hebrew + "</i>\n&#x61c;" + Arabic;
        var timing = "WEBVTT\n\n00:01.000 --> 00:02.000\n";
        var marked = LtrAuthoredSubtitles.Mark(Encoding.UTF8.GetBytes(timing + moved + directed), ".vtt");
        Assert.Equal(timing + moved.Replace("!", Mark + "!") + directed, Encoding.UTF8.GetString(marked));
    }

    [Theory]
    [InlineData("\u200f" + Hebrew + ".")]
    [InlineData(Hebrew + ".\u200f")]
    [InlineData("\u061c- " + Arabic)]
    [InlineData("\u2067" + Hebrew + ".\u2069")]
    public void ExplicitRtlCountsAgainstMarkingContinuationLines(string logical)
    {
        var input = Encoding.UTF8.GetBytes("1\n00:00:00,000 --> 00:00:02,000\n"
            + string.Concat(Enumerable.Repeat(logical + "\n", 50))
            + string.Concat(Enumerable.Repeat("..." + Hebrew + "\n", 3)));
        Assert.Same(input, LtrAuthoredSubtitles.Mark(input, ".srt"));
    }

    [Fact]
    public async Task UnmatchedBracesDoNotStallCueDetection()
    {
        var timing = "1\n00:00:00,000 --> 00:00:02,000\n";
        var malformed = string.Concat(Enumerable.Repeat("{<>", 800_000));
        var moved = string.Concat(Enumerable.Repeat("\n!" + Hebrew, 3));
        var bytes = Encoding.UTF8.GetBytes(timing + malformed + moved);
        var marked = await Task.Run(() => LtrAuthoredSubtitles.Mark(bytes, ".srt")).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(timing + malformed + moved.Replace("!", Mark + "!"), Encoding.UTF8.GetString(marked));
    }

    [Fact]
    public void ExactlyThreeTimesAsMuchEvidenceDoesNotMarkTheTrack()
    {
        var input = Encoding.UTF8.GetBytes("1\n00:00:00,000 --> 00:00:02,000\n"
            + "..." + Hebrew + "\n!" + Arabic + "\n" + Hebrew + " -\n" + Arabic + ".");
        Assert.Same(input, LtrAuthoredSubtitles.Mark(input, ".srt"));
    }

    [Fact]
    public void WebVttIgnoresCommentsAndLeavesTheNormalArabicQuestionMarkAlone()
    {
        var input = "WEBVTT\n\nNOTE The cue beneath these comments is logically authored\n"
            + "00:01.000 --> 00:02.000\n" + string.Concat(Enumerable.Repeat("..." + Arabic + "\n", 3)) + "\n"
            + "00:02.000 --> 00:03.000\n" + Arabic + "\u061f\n";
        var bytes = Encoding.UTF8.GetBytes(input);
        Assert.Same(bytes, LtrAuthoredSubtitles.Mark(bytes, ".vtt"));
    }

    [Fact]
    public void InvalidUtf8AndAssRemainByteForByte()
    {
        byte[] invalid = [0x3f, 0xf5, 0xff];
        Assert.Same(invalid, LtrAuthoredSubtitles.Mark(invalid, ".srt"));
        var script = Encoding.UTF8.GetBytes("Dialogue: ..." + Hebrew);
        Assert.Same(script, LtrAuthoredSubtitles.Mark(script, ".ass"));
    }
}
