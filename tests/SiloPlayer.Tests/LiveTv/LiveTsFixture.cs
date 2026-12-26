namespace SiloPlayer.Tests.LiveTv;

/// <summary>A small transport stream made here, and read back without the code under test.</summary>
internal static class LiveTsFixture
{
    public const int VideoPid = 256, AudioPid = 257;
    public const byte Video = 0xE0, Audio = 0xC0;

    /// <summary>One packet: an adaptation field with the clocks asked for and stuffing, then the payload.</summary>
    public static byte[] Packet(int pid, bool start, byte[] payload, long? clock = null, int clockRest = 0, long? originalClock = null)
    {
        var packet = new byte[188];
        packet[0] = 0x47;
        packet[1] = (byte)((start ? 0x40 : 0) | pid >> 8);
        packet[2] = (byte)pid;
        var room = 184 - payload.Length;
        packet[3] = (byte)(room > 0 ? 0x30 : 0x10);
        if (room > 0)
        {
            packet[4] = (byte)(room - 1);
            if (room > 1)
            {
                packet.AsSpan(6, room - 2).Fill(0xFF);
                packet[5] = (byte)((clock != null ? 0x10 : 0) | (originalClock != null ? 0x08 : 0));
                var at = 6;
                foreach (var value in new[] { clock, originalClock })
                    if (value is { } ticks)
                    {
                        // 33 bits of 90 kHz, six reserved ones, nine of 27 MHz.
                        var all = ticks << 15 | 0x7E00 | (long)clockRest;
                        for (var i = 0; i < 6; i++) packet[at + i] = (byte)(all >> (40 - 8 * i));
                        at += 6;
                    }
            }
        }
        payload.CopyTo(packet, 188 - payload.Length);
        return packet;
    }

    /// <summary>The start of a picture or a piece of sound with its times.</summary>
    public static byte[] Pes(byte stream, long presented, long? decoded = null, int size = 40)
    {
        var pes = new byte[9 + (decoded == null ? 5 : 10) + size];
        Array.Fill(pes, (byte)0xAB);
        (pes[0], pes[1], pes[2], pes[3], pes[4], pes[5], pes[6]) = (0, 0, 1, stream, 0, 0, 0x84);
        pes[7] = (byte)(decoded == null ? 0x80 : 0xC0);
        pes[8] = (byte)(decoded == null ? 5 : 10);
        Time(pes, 9, decoded == null ? 2 : 3, presented);
        if (decoded is { } time) Time(pes, 14, 1, time);
        return pes;
    }

    private static void Time(byte[] pes, int at, int prefix, long ticks)
    {
        // Four bits of prefix, then 3, 15 and 15 bits, each followed by a marker.
        var all = (long)prefix << 36 | (ticks >> 30 & 7) << 33 | 1L << 32 | (ticks >> 15 & 0x7FFF) << 17 | 1L << 16 | (ticks & 0x7FFF) << 1 | 1;
        for (var i = 0; i < 5; i++) pes[at + i] = (byte)(all >> (32 - 8 * i));
    }

    /// <summary>Tables, then sound before the first picture, then pictures 40 ms apart with a frame of reordering.</summary>
    public static byte[] Segment(long firstPicture, int pictures = 3)
    {
        var packets = new List<byte[]>
        {
            Packet(0, true, [0, 0, 0xB0, 0x0D, 0, 1]),
            Packet(4096, true, [0, 2, 0xB0, 0x17, 0, 1]),
            Packet(AudioPid, true, Pes(Audio, firstPicture - 900)),
        };
        for (var i = 0; i < pictures; i++)
        {
            var time = firstPicture + 3_600 * i;
            packets.Add(Packet(VideoPid, true, Pes(Video, time, time - 3_600), clock: time - 9_000, clockRest: 123));
            packets.Add(Packet(VideoPid, false, Enumerable.Repeat((byte)0xCD, 184).ToArray()));
            packets.Add(Packet(AudioPid, true, Pes(Audio, time + 900)));
        }
        packets.Add(Packet(0x1FFF, false, Enumerable.Repeat((byte)0xFF, 184).ToArray()));
        return [.. packets.SelectMany(packet => packet)];
    }

    public sealed record Times(List<(byte Stream, long Presented, long? Decoded)> Pieces, List<(long Ticks, int Fine)> Clocks)
    {
        public long[] Of(byte stream) => [.. Pieces.Where(piece => piece.Stream == stream).Select(piece => piece.Presented)];
    }

    public static Times Read(byte[] segment)
    {
        var times = new Times([], []);
        for (var at = 0; at + 188 <= segment.Length; at += 188)
        {
            var packet = segment.AsSpan(at, 188);
            Assert.Equal(0x47, packet[0]);
            var payload = 4;
            if ((packet[3] & 0x20) != 0)
            {
                payload = 5 + packet[4];
                if (packet[4] >= 7 && (packet[5] & 0x10) != 0)
                {
                    long all = 0;
                    for (var i = 0; i < 6; i++) all = all << 8 | packet[6 + i];
                    Assert.Equal(0x3F, all >> 9 & 0x3F);
                    times.Clocks.Add((all >> 15, (int)(all & 0x1FF)));
                }
            }
            if ((packet[1] & 0x40) == 0 || payload + 9 > 188 || packet[payload] != 0 || packet[payload + 1] != 0 || packet[payload + 2] != 1) continue;
            var pes = packet[payload..];
            times.Pieces.Add((pes[3], Time(pes[9..14]), (pes[7] & 0xC0) == 0xC0 ? Time(pes[14..19]) : null));
        }
        return times;
    }

    private static long Time(ReadOnlySpan<byte> bytes)
    {
        long all = 0;
        foreach (var value in bytes) all = all << 8 | value;
        // The markers are still there.
        Assert.Equal((1, 1, 1), ((int)(all >> 32 & 1), (int)(all >> 16 & 1), (int)(all & 1)));
        return (all >> 33 & 7) << 30 | (all >> 17 & 0x7FFF) << 15 | all >> 1 & 0x7FFF;
    }
}
