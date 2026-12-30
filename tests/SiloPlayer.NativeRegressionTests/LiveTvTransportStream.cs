using System.Buffers.Binary;

/// <summary>
/// A channel's transport stream, made here: there is no FFmpeg on the test machines. H.264 whose
/// pictures are raw macroblocks (I_PCM) and otherwise repeat the one before (P_Skip), with silent
/// AAC-LC stereo, in the shape a server's HLS segments have: every segment opens with the tables and a
/// keyframe, and one clock runs through all of them.
/// </summary>
internal sealed partial class LiveTvTransportStream
{
    /// <summary>25 pictures a second, on the 90 kHz clock.</summary>
    internal const int PictureTicks = 3_600;
    // 1024 samples at 48 kHz.
    private const int SoundTicks = 1_920;
    private const int TablePid = 4096, VideoPid = 256, AudioPid = 257;
    // A picture is sent this long before it is shown.
    private const int Lead = 45_000;

    private readonly int _columns;
    private readonly int _rows;
    private readonly byte[] _luma;
    private readonly byte[] _blue;
    private readonly byte[] _red;
    private readonly byte[] _parameters;
    private readonly byte[] _dot = Block(235, 128, 128);
    private readonly Dictionary<int, int> _counters = [];
    private long _soundAt = -1;
    private int _keyframe;

    /// <param name="hue">What tells one channel's picture from another's, 0 to 360.</param>
    internal LiveTvTransportStream(int width, int height, double hue)
    {
        (_columns, _rows) = (width / 16, height / 16);
        (width, height) = (_columns * 16, _rows * 16);
        _luma = new byte[width * height];
        _blue = new byte[width * height / 4];
        _red = new byte[width * height / 4];
        Paint(width, height, hue);
        _parameters = [.. Unit(0x67, SequenceParameters()), .. Unit(0x68, PictureParameters())];
    }

    /// <summary>The captions inside its pictures; none unless there are some.</summary>
    internal LiveTvCaptions? Captions { get; init; }

    /// <summary>One segment of this many pictures, the first shown at <paramref name="first"/>.</summary>
    /// <param name="restart">The source came back: a new encoder, whose clocks and counters begin anew.</param>
    internal byte[] Segment(long first, int pictures, bool restart = false)
    {
        if (restart || _soundAt < 0)
        {
            _counters.Clear();
            _soundAt = first;
        }
        using var packets = new MemoryStream();
        Tables(packets);
        _keyframe++;
        Captions?.Begin();
        for (var picture = 0; picture < pictures; picture++)
        {
            var shown = first + picture * (long)PictureTicks;
            byte[] captions = Captions == null ? [] : Unit(0x06, Captions.Next());
            byte[] unit = picture == 0
                ? [.. Unit(0x09, [0xF0]), .. _parameters, .. captions, .. Unit(0x65, Keyframe())]
                : [.. Unit(0x09, [0xF0]), .. captions, .. Unit(0x41, Change(picture))];
            Packets(packets, VideoPid, Piece(0xE0, shown, unit, bounded: false), clock: shown - Lead, random: picture == 0);
            for (; _soundAt < shown + PictureTicks; _soundAt += SoundTicks)
                Packets(packets, AudioPid, Piece(0xC0, _soundAt, Silence, bounded: true));
        }
        return packets.ToArray();
    }

    // --- the picture

    /// <summary>A sky with a sun over hills: something with light, shade and color, as a program has.</summary>
    private void Paint(int width, int height, double hue)
    {
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                double u = (double)x / width, v = (double)y / height;
                var light = 0.86 - 0.42 * v;
                var (r, g, b) = Hue(hue + 40 * v, 0.55, light);
                var sun = Math.Sqrt(Math.Pow((u - 0.7) * width / height, 2) + Math.Pow(v - 0.3, 2));
                if (sun < 0.11) (r, g, b) = (1, 0.96, 0.82);
                var far = 0.62 + 0.07 * Math.Sin(u * 9) + 0.03 * Math.Sin(u * 23);
                var near = 0.78 + 0.05 * Math.Sin(u * 6 + 2) + 0.02 * Math.Sin(u * 31);
                if (v > far) (r, g, b) = Hue(hue + 150, 0.35, 0.46);
                if (v > near) (r, g, b) = Hue(hue + 170, 0.45, 0.28);
                _luma[y * width + x] = (byte)(16 + 65.5 * r + 128.6 * g + 25 * b);
                if (((x | y) & 1) != 0) continue;
                _blue[y / 2 * (width / 2) + x / 2] = (byte)(128 - 37.8 * r - 74.2 * g + 112 * b);
                _red[y / 2 * (width / 2) + x / 2] = (byte)(128 + 112 * r - 93.8 * g - 18.2 * b);
            }
    }

    private static (double R, double G, double B) Hue(double hue, double saturation, double light)
    {
        double Channel(double shift)
        {
            var k = (shift + hue / 30) % 12;
            return light - saturation * Math.Min(light, 1 - light) * Math.Max(-1, Math.Min(Math.Min(k - 3, 9 - k), 1));
        }
        return (Channel(0), Channel(8), Channel(4));
    }

    private static byte[] Block(byte luma, byte blue, byte red)
    {
        var block = new byte[384];
        block.AsSpan(0, 256).Fill(luma);
        block.AsSpan(256, 64).Fill(blue);
        block.AsSpan(320, 64).Fill(red);
        return block;
    }

    private void Copy(int column, int row, Span<byte> block)
    {
        var width = _columns * 16;
        for (var y = 0; y < 16; y++) _luma.AsSpan((row * 16 + y) * width + column * 16, 16).CopyTo(block[(y * 16)..]);
        for (var y = 0; y < 8; y++)
        {
            _blue.AsSpan((row * 8 + y) * (width / 2) + column * 8, 8).CopyTo(block[(256 + y * 8)..]);
            _red.AsSpan((row * 8 + y) * (width / 2) + column * 8, 8).CopyTo(block[(320 + y * 8)..]);
        }
    }

    // --- H.264

    private byte[] SequenceParameters()
    {
        var bits = new Bits();
        bits.Write(8, 66);              // baseline
        bits.Write(8, 0xC0);            // constrained
        bits.Write(8, 51);
        bits.Unsigned(0);
        bits.Unsigned(0);               // frame_num in 4 bits
        bits.Unsigned(2);               // shown in the order they are sent
        bits.Unsigned(1);               // one reference
        bits.Write(1, 0);
        bits.Unsigned(_columns - 1);
        bits.Unsigned(_rows - 1);
        bits.Write(1, 1);               // frames only
        bits.Write(1, 1);
        bits.Write(1, 0);               // not cropped
        bits.Write(1, 1);               // with display information:
        bits.Write(4, 0);               // no aspect, overscan or signal type
        bits.Write(1, 1);               // the clock: 25 pictures a second
        bits.Write(32, 1);
        bits.Write(32, 50);
        bits.Write(1, 1);
        bits.Write(3, 0);               // no decoder model, no picture structure
        bits.Write(1, 0);
        return bits.Finish();
    }

    private static byte[] PictureParameters()
    {
        var bits = new Bits();
        bits.Unsigned(0);
        bits.Unsigned(0);
        bits.Write(2, 0);               // CAVLC, no field order
        bits.Unsigned(0);
        bits.Unsigned(0);
        bits.Unsigned(0);
        bits.Write(3, 0);               // no weights
        bits.Signed(0);
        bits.Signed(0);
        bits.Signed(0);
        bits.Write(3, 0b100);           // the loop filter is each slice's to say
        return bits.Finish();
    }

    private byte[] Keyframe()
    {
        var bits = new Bits(_columns * _rows * 386 + 64);
        bits.Unsigned(0);
        bits.Unsigned(7);               // intra only
        bits.Unsigned(0);
        bits.Write(4, 0);
        bits.Unsigned(_keyframe & 1);
        bits.Write(2, 0);
        bits.Signed(0);
        bits.Unsigned(1);               // no loop filter
        Span<byte> block = stackalloc byte[384];
        for (var row = 0; row < _rows; row++)
            for (var column = 0; column < _columns; column++)
            {
                Copy(column, row, block);
                bits.Unsigned(25);      // I_PCM
                bits.Raw(block);
            }
        return bits.Finish();
    }

    /// <summary>The picture before again, with a white block that has gone one place to the right.</summary>
    private byte[] Change(int picture)
    {
        var bits = new Bits();
        bits.Unsigned(0);
        bits.Unsigned(5);               // predicted
        bits.Unsigned(0);
        bits.Write(4, picture & 15);
        bits.Write(2, 0);
        bits.Write(1, 0);
        bits.Signed(0);
        bits.Unsigned(1);
        var row = _rows / 2 * _columns;
        var last = -1;
        Span<byte> block = stackalloc byte[384];
        foreach (var column in new[] { (picture - 1) % _columns, picture % _columns }.Order())
        {
            bits.Unsigned(row + column - last - 1);     // skipped up to here
            if (column == picture % _columns) _dot.CopyTo(block);
            else Copy(column, _rows / 2, block);
            bits.Unsigned(30);          // I_PCM among predicted ones
            bits.Raw(block);
            last = row + column;
        }
        if (_columns * _rows - last - 1 is > 0 and var rest) bits.Unsigned(rest);
        return bits.Finish();
    }

    /// <summary>A unit behind its start code, with no start code inside.</summary>
    private static byte[] Unit(byte header, byte[] payload)
    {
        var unit = new List<byte>(payload.Length + 16) { 0, 0, 0, 1, header };
        var zeros = 0;
        foreach (var value in payload)
        {
            if (zeros == 2 && value <= 3)
            {
                unit.Add(3);
                zeros = 0;
            }
            unit.Add(value);
            zeros = value == 0 ? zeros + 1 : 0;
        }
        return [.. unit];
    }

    private sealed class Bits(int capacity = 1024)
    {
        private readonly List<byte> _bytes = new(capacity);
        private int _byte;
        private int _filled;

        internal void Write(int count, long value)
        {
            for (var bit = count - 1; bit >= 0; bit--)
            {
                _byte = _byte << 1 | (int)(value >> bit & 1);
                if (++_filled < 8) continue;
                _bytes.Add((byte)_byte);
                _byte = _filled = 0;
            }
        }

        internal void Unsigned(int value)
        {
            var length = 32 - int.LeadingZeroCount(value + 1);
            Write(2 * length - 1, value + 1);
        }

        internal void Signed(int value) => Unsigned(value > 0 ? 2 * value - 1 : -2 * value);

        internal void Raw(ReadOnlySpan<byte> bytes)
        {
            while (_filled != 0) Write(1, 0);
            _bytes.AddRange(bytes);
        }

        internal byte[] Finish()
        {
            Write(1, 1);
            while (_filled != 0) Write(1, 0);
            return [.. _bytes];
        }
    }

    // --- sound

    private static readonly byte[] Silence = MakeSilence();

    /// <summary>One AAC-LC frame of two channels with nothing in them.</summary>
    private static byte[] MakeSilence()
    {
        var bits = new Bits();
        bits.Write(3, 1);               // a pair of channels
        bits.Write(4, 0);
        bits.Write(1, 1);               // that share a window
        bits.Write(4, 0);
        bits.Write(6, 0);               // with no bands
        bits.Write(1, 0);
        bits.Write(2, 0);
        for (var channel = 0; channel < 2; channel++) bits.Write(11, 100 << 3);
        bits.Write(3, 7);
        bits.Raw([]);
        var frame = bits.Finish()[..^1];
        var length = frame.Length + 7;
        return [0xFF, 0xF1, 0x4C, (byte)(0x80 | length >> 11), (byte)(length >> 3), (byte)((length & 7) << 5 | 0x1F), 0xFC, .. frame];
    }

    // --- the transport stream

    private void Tables(Stream packets)
    {
        Section(packets, 0, [0x00, 0xB0, 0x0D, 0, 1, 0xC1, 0, 0, 0, 1, 0xE0 | TablePid >> 8, TablePid & 0xFF]);
        Section(packets, TablePid, [0x02, 0xB0, 0x17, 0, 1, 0xC1, 0, 0, 0xE0 | VideoPid >> 8, VideoPid & 0xFF, 0xF0, 0,
            0x1B, 0xE0 | VideoPid >> 8, VideoPid & 0xFF, 0xF0, 0, 0x0F, 0xE0 | AudioPid >> 8, AudioPid & 0xFF, 0xF0, 0]);
    }

    private void Section(Stream packets, int pid, byte[] table)
    {
        var sum = uint.MaxValue;
        foreach (var value in table)
        {
            sum ^= (uint)value << 24;
            for (var bit = 0; bit < 8; bit++) sum = (sum & 0x80000000) != 0 ? sum << 1 ^ 0x04C11DB7 : sum << 1;
        }
        var payload = new byte[184];
        Array.Fill(payload, (byte)0xFF);
        payload[0] = 0;
        table.CopyTo(payload, 1);
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(1 + table.Length), sum);
        Packets(packets, pid, payload);
    }

    private static byte[] Piece(byte stream, long shown, byte[] data, bool bounded)
    {
        var length = bounded ? data.Length + 8 : 0;
        var time = 2L << 36 | (shown >> 30 & 7) << 33 | 1L << 32 | (shown >> 15 & 0x7FFF) << 17 | 1L << 16 | (shown & 0x7FFF) << 1 | 1;
        return [0, 0, 1, stream, (byte)(length >> 8), (byte)length, 0x84, 0x80, 5,
            (byte)(time >> 32), (byte)(time >> 24), (byte)(time >> 16), (byte)(time >> 8), (byte)time, .. data];
    }

    private void Packets(Stream packets, int pid, byte[] payload, long? clock = null, bool random = false)
    {
        Span<byte> packet = stackalloc byte[188];
        for (var at = 0; at < payload.Length;)
        {
            var first = at == 0;
            var field = first && clock != null ? 8 : 0;
            var room = 184 - field;
            var rest = payload.Length - at;
            if (rest < room)
            {
                // What is over is stuffing, in a field of its own when there is none yet.
                field += room - rest;
                room = rest;
            }
            var counter = _counters.GetValueOrDefault(pid);
            _counters[pid] = counter + 1 & 15;
            packet.Fill(0xFF);
            packet[0] = 0x47;
            packet[1] = (byte)((first ? 0x40 : 0) | pid >> 8);
            packet[2] = (byte)pid;
            packet[3] = (byte)((field > 0 ? 0x30 : 0x10) | counter);
            if (field > 0) packet[4] = (byte)(field - 1);
            if (field > 1) packet[5] = (byte)((first && random ? 0x40 : 0) | (first && clock != null ? 0x10 : 0));
            if (first && clock is { } ticks)
            {
                var all = ticks << 15 | 0x7E00;
                for (var i = 0; i < 6; i++) packet[6 + i] = (byte)(all >> (40 - 8 * i));
            }
            payload.AsSpan(at, room).CopyTo(packet[(4 + field)..]);
            packets.Write(packet);
            at += room;
        }
    }
}
