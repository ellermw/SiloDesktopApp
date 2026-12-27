using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using SiloPlayer.Core.Services.LiveTv;

namespace SiloPlayer.Tests.LiveTv;

/// <summary>Fragmented MP4 read back here, without the code under test.</summary>
internal static class LiveMp4Reader
{
    /// <param name="Shown">When it is shown, in ticks of its track.</param>
    public sealed record Sample(long Decoded, long Shown, byte[] Data);

    public sealed record Fragment(long Begins, bool HasTimes, List<Sample> Samples)
    {
        public double First(uint scale) => Samples.Min(sample => sample.Shown) / (double)scale;
    }

    public static IEnumerable<(string Kind, byte[] Body, int At)> Boxes(byte[] bytes)
    {
        for (var at = 0; at < bytes.Length;)
        {
            var size = (int)BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(at));
            Assert.InRange(size, 8, bytes.Length - at);
            yield return (Encoding.ASCII.GetString(bytes, at + 4, 4), bytes[(at + 8)..(at + size)], at);
            at += size;
        }
    }

    public static byte[] Box(string kind, params byte[][] parts)
    {
        byte[] body = [.. parts.SelectMany(part => part)];
        var size = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(size, body.Length + 8);
        return [.. size, .. Encoding.ASCII.GetBytes(kind), .. body];
    }

    public static byte[] Words(params long[] words)
    {
        var bytes = new byte[words.Length * 4];
        for (var i = 0; i < words.Length; i++) BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(i * 4), (uint)words[i]);
        return bytes;
    }

    public static byte[] InheritedPicture(int? size, int payload)
    {
        byte[] Moof(int offset) => Box("moof", Box("traf",
            Box("tfhd", size is { } bytes ? Words(0x020018, 1, 3_600, bytes) : Words(0x020008, 1, 3_600)),
            Box("tfdt", Words(1 << 24, 0, 900_000)), Box("trun", Words(0x801, 2, offset, 0, 0))));
        return [.. Moof(Moof(0).Length + 8), .. Box("mdat", new byte[payload])];
    }

    /// <summary>A segment as the server gives it: one fragment, whose samples say everything of themselves.</summary>
    public static Fragment Read(byte[] segment)
    {
        var boxes = Boxes(segment).ToArray();
        Assert.Equal(["moof", "mdat"], boxes.Select(box => box.Kind));
        var run = Boxes(boxes[0].Body).Single(box => box.Kind == "traf").Body;
        byte[] Part(string kind) => Boxes(run).Single(box => box.Kind == kind).Body;
        var time = Part("tfdt");
        Assert.Equal(1, time[0]);
        var decoded = BinaryPrimitives.ReadInt64BigEndian(time.AsSpan(4));
        var trun = Part("trun");
        int Word(int at) => BinaryPrimitives.ReadInt32BigEndian(trun.AsSpan(at));
        var hasTimes = (Word(0) & 0x800) != 0;
        var fragment = new Fragment(decoded, hasTimes, []);
        var from = Word(8);
        var each = hasTimes ? 16 : 8;
        for (var i = 0; i < Word(4); i++)
        {
            var (length, size) = (Word(12 + i * each), Word(16 + i * each));
            fragment.Samples.Add(new(decoded, decoded + (hasTimes ? Word(24 + i * each) : 0), segment[from..(from + size)]));
            decoded += length;
            from += size;
        }
        // Every byte of the media is a sample's.
        Assert.Equal(segment.Length, from);
        return fragment;
    }

    /// <summary>The kinds of the units a picture is made of.</summary>
    public static int[] Units(byte[] picture)
    {
        var kinds = new List<int>();
        for (var at = 0; at < picture.Length; at += 4 + BinaryPrimitives.ReadInt32BigEndian(picture.AsSpan(at))) kinds.Add(picture[at + 4] >> 1 & 0x3F);
        return [.. kinds];
    }
}

public sealed class LiveMp4RetimerTests
{
    private const uint Picture = LiveTvHevcStream.PictureScale, Sound = LiveTvHevcStream.SoundScale;
    private static readonly long Quarter = LiveTsRetimer.TicksPerSecond / 4;

    private static byte[] Pass(LiveMp4Retimer retimer, byte[] segment, int chunk = int.MaxValue)
    {
        var output = new ArrayBufferWriter<byte>();
        for (var at = 0; at < segment.Length; at += Math.Min(chunk, segment.Length - at)) retimer.Write(segment.AsSpan(at, Math.Min(chunk, segment.Length - at)), output);
        retimer.Complete(output);
        return output.WrittenSpan.ToArray();
    }

    private static LiveMp4Retimer Retimer(byte[] init, long? offset, Func<long, long?>? learn = null, Func<long, long>? delay = null)
        => new(LiveMp4Track.Read(init)!, offset, learn ?? (_ => null), delay ?? (needed => Math.Max(Quarter, needed)));

    private static LiveTvHevcStream Stream(int setup = 0) => new(64, 64, 210, hdr: false, setup);

    [Fact]
    public void AnInitFileSaysItsClockItsParameterSetsAndHowTheSoundIsSetUp()
    {
        var picture = LiveMp4Track.Read(Stream().PictureInit())!;
        Assert.Equal((Picture, 0), (picture.TimeScale, picture.Setup.Length));
        Assert.Equal([32, 33, 34], LiveMp4Reader.Units(picture.ParameterSets));
        Assert.NotEqual(picture.ParameterSets, LiveMp4Track.Read(Stream(setup: 3).PictureInit())!.ParameterSets);
        var sound = LiveMp4Track.Read(LiveTvHevcStream.SoundInit())!;
        Assert.Equal((Sound, 0), (sound.TimeScale, sound.ParameterSets.Length));
        Assert.Equal([0x11, 0x90], sound.Setup);
        foreach (var other in new byte[][] { [], [1, 2, 3], LiveMp4Reader.Box("moov"), LiveMp4Reader.Box("ftyp", new byte[8]), Stream().PictureInit()[..200] })
            Assert.Null(LiveMp4Track.Read(other));
    }

    [Fact]
    public void PictureAndSoundMoveByOneOffsetEachOnItsOwnClock()
    {
        var stream = Stream();
        stream.Segment(50);
        // The second segment, which begins twelve seconds into the run's own time, belongs at a hundred.
        var (picture, sound) = stream.Segment(50);
        long? asked = null;
        var offset = 0L;
        var moved = LiveMp4Reader.Read(Pass(Retimer(stream.PictureInit(), null, begins =>
        {
            asked = begins;
            return offset = 100 * LiveTsRetimer.TicksPerSecond - begins;
        }), picture));
        Assert.Equal(12 * LiveTsRetimer.TicksPerSecond, asked);
        Assert.Equal(100, moved.First(Picture));
        var heard = Pass(Retimer(LiveTvHevcStream.SoundInit(), offset), sound);
        Assert.Equal(sound.Length, heard.Length);
        Assert.Equal(LiveMp4Reader.Read(sound).First(Sound) + 88, LiveMp4Reader.Read(heard).First(Sound), 9);
    }

    [Fact]
    public void APictureIsDecodedEarlierSoThatNoneIsShownLate()
    {
        var stream = Stream();
        var (picture, _) = stream.Segment(50);
        var before = LiveMp4Reader.Read(picture);
        // As the server writes it: two pictures are shown before they are decoded, and FFmpeg would show all of them that much late.
        Assert.Equal(-2 * 3_600, before.Samples.Min(sample => sample.Shown - sample.Decoded));
        var after = LiveMp4Reader.Read(Pass(Retimer(stream.PictureInit(), 0), picture));
        Assert.Equal(before.Samples.Select(sample => sample.Shown), after.Samples.Select(sample => sample.Shown));
        Assert.Equal(before.Begins - Quarter, after.Begins);
        Assert.All(after.Samples, sample => Assert.True(sample.Shown >= sample.Decoded));
        // Sound is shown as it is decoded, and needs none of that.
        var (_, sound) = Stream().Segment(50);
        Assert.Equal(LiveMp4Reader.Read(sound).Begins, LiveMp4Reader.Read(Pass(Retimer(LiveTvHevcStream.SoundInit(), 0), sound)).Begins);
    }

    [Fact]
    public void AStreamThatReordersMoreThanThatSaysHowMuchItNeeds()
    {
        var map = new LiveTimelineMap();
        Assert.Equal(Quarter, map.DelayOf(0));
        Assert.Equal(Quarter, map.DelayOf(7_200));
        Assert.Equal(40_000, map.DelayOf(40_000));
        // The same for all that follow.
        Assert.Equal(40_000, map.DelayOf(7_200));

        var stream = Stream();
        var needed = 0L;
        var moved = LiveMp4Reader.Read(Pass(Retimer(stream.PictureInit(), 0, delay: need => (needed = need) * 2), stream.Segment(50).Picture));
        Assert.Equal(7_200, needed);
        Assert.Equal(10 * Picture - 14_400, moved.Begins);
    }

    [Fact]
    public void AnOmittedCompositionOffsetDoesNotChangeTheDecodeLead()
    {
        var stream = Stream();
        var map = new LiveTimelineMap();
        byte[] Moof(int offset) => LiveMp4Reader.Box("moof", LiveMp4Reader.Box("traf",
            LiveMp4Reader.Box("tfhd", LiveMp4Reader.Words(0x020000, 1)),
            LiveMp4Reader.Box("tfdt", LiveMp4Reader.Words(1 << 24, 0, 10 * Picture)),
            LiveMp4Reader.Box("trun", LiveMp4Reader.Words(0x701, 2, offset, 176_400, 1, 0, 3_600, 1, 0))));
        byte[] plain = [.. Moof(Moof(0).Length + 8), .. LiveMp4Reader.Box("mdat", new byte[] { 10, 20 })];
        var first = LiveMp4Reader.Read(Pass(Retimer(stream.PictureInit(), 0, delay: map.DelayOf), plain, 1));
        stream.Segment(50);
        var next = LiveMp4Reader.Read(Pass(Retimer(stream.PictureInit(), 0, delay: map.DelayOf), stream.Segment(50).Picture));
        Assert.Equal(10 * (long)Picture, first.Samples[0].Shown);
        Assert.Equal(12 * (long)Picture, next.Samples[0].Shown);
        Assert.Equal(first.Samples[^1].Decoded + 3_600, next.Begins);
    }

    [Fact]
    public void ParameterSetsMoveTheSecondRunsExplicitOffsetWithItsPayload()
    {
        var init = Stream().PictureInit();
        var sets = LiveMp4Track.Read(init)!.ParameterSets;
        byte[] Moof(int offset) => LiveMp4Reader.Box("moof", LiveMp4Reader.Box("traf",
            LiveMp4Reader.Box("tfhd", LiveMp4Reader.Words(0x020000, 1)),
            LiveMp4Reader.Box("tfdt", LiveMp4Reader.Words(1 << 24, 0, 10 * Picture)),
            LiveMp4Reader.Box("trun", LiveMp4Reader.Words(0xF01, 1, offset, 3_600, 3, 0, 0)),
            LiveMp4Reader.Box("trun", LiveMp4Reader.Words(0xF01, 1, offset + 3, 3_600, 2, 0, 0))));
        byte[] original = [.. Moof(Moof(0).Length + 8), .. LiveMp4Reader.Box("mdat", new byte[] { 1, 2, 3, 4, 5 })];
        var moved = Pass(Retimer(init, 0), original, 7);
        var traf = LiveMp4Reader.Boxes(LiveMp4Reader.Boxes(moved).First().Body).Single().Body;
        var runs = LiveMp4Reader.Boxes(traf).Where(box => box.Kind == "trun").ToArray();
        byte[] Data(byte[] run)
        {
            var start = BinaryPrimitives.ReadInt32BigEndian(run.AsSpan(8));
            var size = BinaryPrimitives.ReadInt32BigEndian(run.AsSpan(16));
            return moved[start..(start + size)];
        }
        Assert.Equal([.. sets, 1, 2, 3], Data(runs[0].Body));
        Assert.Equal([4, 5], Data(runs[1].Body));
    }

    [Fact]
    public void TheSegmentsFirstPictureBringsItsOwnParameterSets()
    {
        var stream = Stream(setup: 6);
        var (picture, _) = stream.Segment(50);
        var sets = LiveMp4Track.Read(stream.PictureInit())!.ParameterSets;
        var passed = Pass(Retimer(stream.PictureInit(), 0), picture);
        Assert.Equal(picture.Length + sets.Length, passed.Length);
        var (before, after) = (LiveMp4Reader.Read(picture).Samples, LiveMp4Reader.Read(passed).Samples);
        Assert.Equal([32, 33, 34, 19], LiveMp4Reader.Units(after[0].Data));
        Assert.Equal([.. sets, .. before[0].Data], after[0].Data);
        for (var i = 1; i < before.Count; i++) Assert.Equal(before[i].Data, after[i].Data);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(4_096)]
    public void BoxesMayArriveSplitInAnyWay(int chunk)
    {
        var stream = Stream();
        var (picture, sound) = stream.Segment(50);
        // What a server may add around the fragment goes along.
        byte[] segment = [.. LiveMp4Reader.Box("styp", new byte[12]), .. picture];
        Assert.Equal(Pass(Retimer(stream.PictureInit(), 90_000), segment), Pass(Retimer(stream.PictureInit(), 90_000), segment, chunk));
        Assert.Equal(Pass(Retimer(LiveTvHevcStream.SoundInit(), 90_000), sound), Pass(Retimer(LiveTvHevcStream.SoundInit(), 90_000), sound, chunk));
    }

    [Fact]
    public void EachFragmentsPictureRangesMustBeSatisfiedBeforeTheNextMoof()
    {
        var init = Stream().PictureInit();
        var fragment = LiveMp4Reader.InheritedPicture(4, 8);
        var valid = Retimer(init, 0);
        Pass(valid, [.. fragment, .. fragment], 7);
        Assert.False(valid.Failed);

        var retimer = Retimer(init, 0);
        var output = new ArrayBufferWriter<byte>();
        var moof = fragment.AsSpan(0, BinaryPrimitives.ReadInt32BigEndian(fragment));
        retimer.Write(moof, output);
        Assert.False(retimer.Failed);
        retimer.Write(moof, output);
        Assert.True(retimer.Failed);
        output.ResetWrittenCount();
        retimer.Write(fragment, output);
        Assert.Equal(fragment, output.WrittenSpan.ToArray());
    }

    [Fact]
    public void InheritedPictureSizesMustBeKnownAndFitTheOriginalMedia()
    {
        var init = Stream().PictureInit();
        void Check(int? size, int payload, bool failed)
        {
            var retimer = Retimer(init, 0);
            Pass(retimer, LiveMp4Reader.InheritedPicture(size, payload), 1);
            Assert.Equal(failed, retimer.Failed);
        }
        Check(null, 10, true); // no default in either box
        var trex = init.AsSpan().IndexOf("trex"u8);
        BinaryPrimitives.WriteInt32BigEndian(init.AsSpan(trex + 20), 5);
        Check(null, 9, true);
        Check(null, 10, false);
        Check(4, 8, false); // tfhd overrides trex
        Check(6, 10, true);
    }

    [Fact]
    public void AFragmentWithShortTimesAndSizesSaidOnceMovesToo()
    {
        static byte[] Segment(long begins) => [.. LiveMp4Reader.Box("moof", LiveMp4Reader.Box("mfhd", new byte[8]), LiveMp4Reader.Box("traf",
            LiveMp4Reader.Box("tfhd", LiveMp4Reader.Words(0x020018, 2, 1024, 5)), LiveMp4Reader.Box("tfdt", LiveMp4Reader.Words(0, begins)),
            LiveMp4Reader.Box("trun", LiveMp4Reader.Words(1, 2, 96)))), .. LiveMp4Reader.Box("mdat", new byte[10])];
        var retimer = Retimer(LiveTvHevcStream.SoundInit(), 2 * LiveTsRetimer.TicksPerSecond);
        Assert.Equal(Segment(5_000 + 96_000), Pass(retimer, Segment(5_000)));
        Assert.False(retimer.Failed);
        // Past what its short time can hold.
        retimer = Retimer(LiveTvHevcStream.SoundInit(), 100_000 * LiveTsRetimer.TicksPerSecond);
        Assert.Equal(Segment(5_000), Pass(retimer, Segment(5_000)));
        Assert.True(retimer.Failed);
    }

    [Fact]
    public void WhatCannotBeMovedGoesOutAsItIsAndSaysSo()
    {
        var stream = Stream();
        var (picture, sound) = stream.Segment(50);
        void Kept(byte[] segment, long? offset, byte[]? init = null)
        {
            var retimer = Retimer(init ?? LiveTvHevcStream.SoundInit(), offset);
            Assert.Equal(segment, Pass(retimer, segment, 100));
            Assert.True(retimer.Failed);
        }
        Kept(sound, null);
        Kept([], 0);
        Kept([1, 2, 3], 0);
        Kept(new byte[500], 0);
        Kept([0, 0, 0, 1, .. "junk"u8, .. new byte[40]], 0);
        Kept([0x7F, 0, 0, 0, .. "moof"u8, .. new byte[40]], 0);
        Kept(LiveMp4Reader.Box("moof", LiveMp4Reader.Box("traf", LiveMp4Reader.Box("tfhd", new byte[8]))), 0);
        Kept(LiveMp4Reader.Box("mdat", new byte[40]), 0);
        // Before the beginning of time.
        Kept(picture, -20 * LiveTsRetimer.TicksPerSecond, stream.PictureInit());
        // One that breaks off in its first box.
        Kept(sound[..60], 0);
    }

    [Fact]
    public void ReadsTheMastersSoundAndEachSegmentsInitFile()
    {
        Assert.Equal(new LiveMasterDocument("e/1000001/index.m3u8?behind=6", "e/1000001/sound.m3u8?behind=6"), LivePlaylistParser.ParseMasterDocument("""
            #EXTM3U
            #EXT-X-VERSION:7
            #EXT-X-MEDIA:TYPE=CLOSED-CAPTIONS,GROUP-ID="cc",NAME="CC1",INSTREAM-ID="CC1",AUTOSELECT=YES,DEFAULT=YES
            #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="other",NAME="a, b",URI="no.m3u8"
            #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="sound",NAME="sound",AUTOSELECT=YES,DEFAULT=YES,CHANNELS="2",URI="e/1000001/sound.m3u8?behind=6"
            #EXT-X-STREAM-INF:BANDWIDTH=20000000,CODECS="hvc1.2.4.L153.B0,mp4a.40.2",RESOLUTION=3840x2160,VIDEO-RANGE=PQ,AUDIO="sound"
            e/1000001/index.m3u8?behind=6
            """));
        // Sound that is part of the stream has no playlist.
        Assert.Null(LivePlaylistParser.ParseMasterDocument("#EXTM3U\n#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"sound\",NAME=\"sound\"\n#EXT-X-STREAM-INF:BANDWIDTH=1,AUDIO=\"sound\"\na.m3u8\n").Sound);
        var playlist = LivePlaylistParser.ParseMedia("#EXTM3U\n#EXT-X-MAP:URI=\"init_000001.mp4\"\n#EXTINF:2.000000,\na.m4s\n#EXT-X-DISCONTINUITY\n#EXT-X-MAP:URI=\"init_000002.mp4\"\n#EXTINF:2,\nb.m4s\n#EXTINF:2,\nc.m4s\n");
        Assert.Equal(["init_000001.mp4", "init_000002.mp4", "init_000002.mp4"], playlist.Segments.Select(segment => segment.Map));
        Assert.Throws<FormatException>(() => LivePlaylistParser.ParseMedia("#EXTM3U\n#EXT-X-MAP:BYTERANGE=\"1@2\"\n"));
    }
}
