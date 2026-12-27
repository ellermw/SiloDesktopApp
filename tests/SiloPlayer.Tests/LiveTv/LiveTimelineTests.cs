using System.Buffers;
using SiloPlayer.Core.Services.LiveTv;
using static SiloPlayer.Tests.LiveTv.LiveTsFixture;

namespace SiloPlayer.Tests.LiveTv;

public sealed class LivePlaylistParserTests
{
    [Fact]
    public void ReadsTheServersPlaylistsWithWhatTheySayOfRunsAndWhereToStart()
    {
        var playlist = LivePlaylistParser.ParseMedia("""
            #EXTM3U
            #EXT-X-VERSION:3
            #EXT-X-TARGETDURATION:4
            #EXT-X-START:TIME-OFFSET=-18.0
            #EXT-X-MEDIA-SEQUENCE:41
            #EXT-X-DISCONTINUITY-SEQUENCE:2
            #EXTINF:4.000,
            seg_000041.ts
            #EXT-X-DISCONTINUITY
            #EXTINF:3.520,
            seg_000042.ts?behind=18
            #A-TAG-OF-A-NEWER-SERVER:1

            """);
        Assert.Equal((4.0, 41L, 18.0, false), (playlist.TargetDuration, playlist.MediaSequence, playlist.HoldBack ?? 0, playlist.HasEnded));
        Assert.Equal([new LivePlaylistSegment(41, "seg_000041.ts", 4, 2), new LivePlaylistSegment(42, "seg_000042.ts?behind=18", 3.52, 3)], playlist.Segments);
        Assert.Null(LivePlaylistParser.ParseMedia("#EXTM3U\r\n#EXT-X-TARGETDURATION:2\r\n#EXT-X-START:TIME-OFFSET=5\r\n#EXTINF:2,\r\na.ts\r\n").HoldBack);
        // A segment longer than the target the playlist names.
        Assert.Equal(6, LivePlaylistParser.ParseMedia("#EXTM3U\n#EXT-X-TARGETDURATION:2\n#EXTINF:6.2,\na.ts\n").TargetDuration);
    }

    [Fact]
    public void ReadsTheMastersOneStreamPastItsCaptions()
        => Assert.Equal("e/3/index.m3u8?behind=12", LivePlaylistParser.ParseMaster("""
            #EXTM3U
            #EXT-X-VERSION:3
            #EXT-X-MEDIA:TYPE=CLOSED-CAPTIONS,GROUP-ID="cc",NAME="CC1",INSTREAM-ID="CC1",AUTOSELECT=YES,DEFAULT=YES
            #EXT-X-STREAM-INF:BANDWIDTH=8000000,CODECS="avc1.640028,mp4a.40.2",CLOSED-CAPTIONS="cc"
            e/3/index.m3u8?behind=12
            """));

    [Theory]
    [InlineData("")]
    [InlineData("<html>a gateway's page</html>")]
    [InlineData("#EXTM3U\nseg.ts\n")]
    [InlineData("#EXTM3U\n#EXTINF:abc,\nseg.ts\n")]
    [InlineData("#EXTM3U\n#EXTINF:-2,\nseg.ts\n")]
    [InlineData("#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:x\n")]
    public void WhatIsNotAPlaylistIsNotTakenForOne(string text) => Assert.Throws<FormatException>(() => LivePlaylistParser.ParseMedia(text));

    [Fact]
    public void AMasterWithoutAStreamIsNotTakenForOne() => Assert.Throws<FormatException>(() => LivePlaylistParser.ParseMaster("#EXTM3U\n#EXT-X-VERSION:3\n"));
}

public sealed class LiveTimelineMapTests
{
    /// <summary>A playlist of two-second segments; <paramref name="breaks"/> are the ones that begin a new run.</summary>
    internal static LivePlaylistDocument List(long first, int count, long gone = 0, params long[] breaks)
        => new(2, first, null, false, [.. Enumerable.Range(0, count).Select(i => new LivePlaylistSegment(first + i, $"seg_{first + i:000000}.ts", 2,
            gone + breaks.Count(at => at > first && at <= first + i)))]);

    [Fact]
    public void PlacesEverySegmentWhereTheOneBeforeEndedFromTenSecondsOn()
    {
        var map = new LiveTimelineMap();
        Assert.Null(map.Window);
        Assert.Equal(LiveTimelineChange.Grown, map.Apply(List(100, 4)));
        Assert.Equal(new LiveWindow(10, 18, 2, null, true), map.Window);
        Assert.Equal(LiveTimelineChange.Same, map.Apply(List(100, 4)));
        Assert.Equal(LiveTimelineChange.Grown, map.Apply(List(102, 4)));
        Assert.Equal(new LiveWindow(14, 22, 2, null, true), map.Window);
        Assert.Equal(10, map.RetainedStart);
        Assert.Equal((10.0, 20.0, (double?)null), (map.StartOf(100) ?? 0, map.StartOf(105) ?? 0, map.StartOf(106)));
        // An older copy from another place changes nothing.
        Assert.Equal(LiveTimelineChange.Behind, map.Apply(List(100, 4)));
        Assert.Equal(22, map.Window!.End);
        Assert.Equal(LiveTimelineChange.Same, map.Apply(new(2, 0, null, false, [])));
    }

    [Fact]
    public void EveryRunHasOneOffsetWhichItsFirstReadSegmentGives()
    {
        var map = new LiveTimelineMap();
        map.Apply(List(0, 6, breaks: 3));
        Assert.Null(map.OffsetOf(1));
        // The second segment is read first: it stands at 12 s.
        Assert.Equal(12 * 90_000 - 500_000, map.Learn(1, 500_000));
        Assert.Equal(12 * 90_000 - 500_000, map.Learn(2, 999_999));
        Assert.Equal(12 * 90_000 - 500_000, map.OffsetOf(0));
        // The run after the dropout begins at 16 s, whatever its own clock says.
        Assert.Null(map.OffsetOf(3));
        Assert.Equal(16 * 90_000 - 126_000, map.Learn(3, 126_000));
        Assert.Equal(16 * 90_000 - 126_000, map.OffsetOf(5));
        Assert.Null(map.Learn(77, 1));
    }

    [Fact]
    public void ARunThatBeginsAsThePlaylistsOlderSegmentsLeaveIsStillANewOne()
    {
        var map = new LiveTimelineMap();
        map.Apply(List(0, 4));
        map.Learn(0, 0);
        // The tag has left the playlist with the segments before it: only the count tells.
        map.Apply(List(4, 4, gone: 1));
        Assert.Equal(18, map.StartOf(4));
        Assert.Null(map.OffsetOf(4));
        map.Learn(4, 0);
        // Counted from another start than before, the same segments stay in the same runs.
        map.Apply(List(6, 4, gone: 0));
        Assert.Equal(map.OffsetOf(4), map.OffsetOf(9));
    }

    [Fact]
    public void SegmentsNeverSeenLeaveNoHole()
    {
        var map = new LiveTimelineMap();
        map.Apply(List(0, 3));
        map.Learn(0, 0);
        map.Apply(List(20, 3));
        Assert.Equal(16, map.StartOf(20));
        // They are of the same run, and yet stand elsewhere: they are moved by an offset of their own.
        Assert.Null(map.OffsetOf(20));
    }

    [Fact]
    public void ForgetsWhatLeftLongAgoAndKeepsCounting()
    {
        var map = new LiveTimelineMap();
        for (var i = 0; i < 2_000; i++) map.Apply(List(i, 12));
        Assert.Equal(10 + 2 * 2_011, map.Window!.End);
        Assert.Null(map.StartOf(0));
        Assert.Equal(map.StartOf(1_999 - 64), map.RetainedStart);
        Assert.NotNull(map.StartOf(1_999 - 60));
        map.MarkUnreliable();
        Assert.False(map.Window.ReliableSeeks);
        map.Apply(List(2_000, 12));
        Assert.False(map.Window!.ReliableSeeks);
    }
}

public sealed class LiveTsRetimerTests
{
    private const long Wrap = 1L << 33;

    private static byte[] Run(LiveTsRetimer retimer, byte[] segment, Func<int, int>? piece = null)
    {
        var output = new ArrayBufferWriter<byte>();
        for (int at = 0, turn = 0; at < segment.Length; turn++)
        {
            var take = Math.Min(piece?.Invoke(turn) ?? segment.Length, segment.Length - at);
            retimer.Write(segment.AsSpan(at, take), output);
            at += take;
        }
        retimer.Complete(output);
        return output.WrittenSpan.ToArray();
    }

    [Theory]
    [InlineData(126_000, 900_000)]
    [InlineData(5_000_000, 900_000)]
    // The source's clock turns over within the segment.
    [InlineData((1L << 33) - 4_000, 900_000)]
    // And the timeline's own does.
    [InlineData(126_000, (1L << 33) - 4_000)]
    public void MovesSoundPictureAndClockByTheSameOffset(long from, long to)
    {
        var segment = Segment(from & Wrap - 1);
        var retimer = new LiveTsRetimer(null, picture =>
        {
            Assert.Equal(from, picture);
            return to - picture;
        });
        var moved = Run(retimer, segment);
        Assert.False(retimer.Failed);
        Assert.Equal(segment.Length, moved.Length);
        var (before, after) = (Read(segment), Read(moved));
        long Expected(long ticks) => ticks + to - from & Wrap - 1;
        Assert.Equal(before.Pieces.Select(piece => (piece.Stream, Expected(piece.Presented), piece.Decoded is { } decoded ? Expected(decoded) : (long?)null)), after.Pieces);
        Assert.Equal(before.Clocks.Select(clock => (Expected(clock.Ticks), 123)), after.Clocks);
        Assert.Equal(to, after.Of(Video)[0]);
        // Nothing but times is touched.
        for (var i = 0; i < segment.Length; i++)
            Assert.True(moved[i] == segment[i] || i % 188 is >= 6 and < 12 or >= 138 and < 148, $"byte {i}");
    }

    [Fact]
    public void DoesTheSameHoweverThePacketsAreSplit()
    {
        var segment = Segment(126_000, 40);
        var whole = Run(new(774_000, _ => throw new InvalidOperationException("known")), segment);
        foreach (var size in new[] { 1, 7, 187, 188, 189, 1_000, 4_096 })
        {
            Assert.Equal(whole, Run(new(774_000, _ => null), segment, _ => size));
            Assert.Equal(whole, Run(new(null, picture => 900_000 - picture), segment, _ => size));
        }
        var random = new Random(7);
        Assert.Equal(whole, Run(new(null, picture => 900_000 - picture), segment, _ => random.Next(1, 700)));
    }

    [Fact]
    public void ASegmentWithoutAPictureIsLeftAsItIsAndSaidSo()
    {
        byte[] sound = [.. Packet(0, true, [0, 0, 0xB0]), .. Packet(AudioPid, true, Pes(Audio, 5_000)), .. Packet(AudioPid, true, Pes(Audio, 7_000))];
        var retimer = new LiveTsRetimer(null, _ => throw new InvalidOperationException("no picture"));
        Assert.Equal(sound, Run(retimer, sound));
        Assert.True(retimer.Failed);
        // With the offset of its run known, its sound is moved like any other.
        var known = new LiveTsRetimer(1_000, _ => null);
        Assert.Equal([6_000L, 8_000L], Read(Run(known, sound)).Of(Audio));
        Assert.False(known.Failed);
    }

    [Fact]
    public void WhatIsNoTransportStreamPassesUnchanged()
    {
        byte[] damaged = [.. Segment(126_000), 1, 2, 3, .. Segment(130_000)];
        var retimer = new LiveTsRetimer(null, picture => 900_000 - picture);
        var moved = Run(retimer, damaged, _ => 500);
        Assert.True(retimer.Failed);
        Assert.Equal(damaged.Length, moved.Length);
        Assert.Equal(damaged[^1_000..], moved[^1_000..]);
        byte[] page = [.. "<html>"u8];
        Assert.Equal(page, Run(new(null, _ => null), page));
        // One that breaks off inside a packet keeps its length.
        var cut = Segment(126_000)[..^50];
        Assert.Equal(cut.Length, Run(new(null, picture => 900_000 - picture), cut).Length);
    }

    [Fact]
    public void MovesTheOriginalClockAndLeavesScrambledPacketsAlone()
    {
        var clocks = Packet(VideoPid, true, Pes(Video, 90_000), clock: 80_000, clockRest: 5, originalClock: 70_000);
        var scrambled = Packet(AudioPid, true, Pes(Audio, 5_000));
        scrambled[3] |= 0x80;
        var moved = Run(new(null, _ => 1_000), [.. clocks, .. scrambled]);
        Assert.Equal((81_000L, 71_000L), (LiveTsRetimer.ReadClock(moved.AsSpan(6)), LiveTsRetimer.ReadClock(moved.AsSpan(12))));
        Assert.Equal(scrambled, moved[188..]);
    }

    [Fact]
    public void ADropoutPlaysOnWithRisingTimesAndSoundAndPictureTogether()
    {
        // Two runs of one channel whose clock starts over, as the server sends them.
        var map = new LiveTimelineMap();
        map.Apply(LiveTimelineMapTests.List(0, 4, breaks: 2));
        var pictures = new List<long>();
        foreach (var (sequence, first) in new[] { (0L, 126_000L), (1L, 306_000L), (2L, 126_000L), (3L, 306_000L) })
        {
            var times = Read(Run(new(map.OffsetOf(sequence), picture => map.Learn(sequence, picture)), Segment(first)));
            pictures.AddRange(times.Of(Video));
            Assert.Equal(times.Of(Video)[0] - 900, times.Of(Audio)[0]);
            Assert.Equal((long)(map.StartOf(sequence)! * 90_000), times.Of(Video)[0]);
        }
        Assert.Equal(pictures.Order(), pictures);
    }
}
