using System.Buffers.Binary;
using System.Text;

/// <summary>
/// A channel's own HEVC and its sound as the server gives them, made here: there is no FFmpeg on the test
/// machines. Fragmented MP4 with one track to a file, behind an init file for each run. The picture is
/// lossless: flat blocks are predicted, the others are raw samples (PCM), and every later picture repeats
/// an earlier one but for a white block that has gone one place to the right. Pictures are sent in fours,
/// the last one first, so their decoding and their showing differ as they do in a broadcast.
/// </summary>
internal sealed class LiveTvHevcStream
{
    internal const int PicturesPerSecond = 25;
    internal const uint PictureScale = 90_000, SoundScale = 48_000;
    private const int PictureTicks = (int)PictureScale / PicturesPerSecond;
    private const int SoundTicks = 1_024;
    /// <summary>Where each run begins on its own clocks.</summary>
    internal const int RunBegins = 10;
    internal const int Block = 16;
    // Intra slices, and predicted ones.
    private const int Intra = 2, Predicted = 1;

    private readonly int _columns, _rows, _depth;
    private readonly bool _hdr;
    private readonly ushort[][] _planes;
    private readonly ushort[] _white;
    private readonly byte[] _keyframe;
    private readonly Dictionary<(int, int), byte[]> _changes = [];
    private readonly byte[][] _parameters;
    private readonly int _quality;
    private long _pictures;
    private long _soundFrames;

    internal int Columns => _columns;
    /// <summary>Set, a decoder finds no picture in the stream, and no error either.</summary>
    internal bool WithoutPictures { get; init; }

    /// <param name="hue">What tells one channel's picture from another's, 0 to 360.</param>
    /// <param name="hdr">Ten bits in HDR10; else eight in SDR.</param>
    /// <param name="setup">Another number is another encoder: its parameter sets do not decode the pictures of this one.</param>
    internal LiveTvHevcStream(int width, int height, double hue, bool hdr, int setup = 0)
    {
        (_columns, _rows, _depth, _hdr, _quality) = (width / Block, height / Block, hdr ? 10 : 8, hdr, 26 + setup);
        _planes = Paint(hue);
        _white = hdr ? [(ushort)Nits(203), 512, 512] : [235, 128, 128];
        _parameters = [Unit(32, VideoParameters()), Unit(33, SequenceParameters()), Unit(34, PictureParameters())];
        _keyframe = Unit(19, Picture(0, null, []));
    }

    /// <summary>The picture of this many more, and the sound that goes with it.</summary>
    internal (byte[] Picture, byte[] Sound) Segment(int pictures)
    {
        var begins = _pictures * PictureTicks;
        var order = DecodingOrder(pictures);
        var samples = new List<(byte[] Data, int Shown, bool Key)>();
        foreach (var (shown, before, kept) in order)
        {
            var unit = shown == 0 ? _keyframe : Changed(shown, before, kept);
            if (WithoutPictures) unit[0] = 48 << 1;     // a kind of unit no decoder looks at
            var data = new byte[unit.Length + 4];
            BinaryPrimitives.WriteInt32BigEndian(data, unit.Length);
            unit.CopyTo(data, 4);
            samples.Add((data, shown, shown == 0));
        }
        // As the server writes it: decoded at the times the pictures are shown at, in order.
        var fields = new List<byte>();
        for (var i = 0; i < samples.Count; i++)
        {
            Add(fields, PictureTicks);
            Add(fields, samples[i].Data.Length);
            Add(fields, samples[i].Key ? 0x02_00_00_00 : 0x01_01_00_00);
            Add(fields, (samples[i].Shown - i) * PictureTicks);
        }
        var picture = Fragment(1, begins + RunBegins * (long)PictureScale, 0, [], 0x0F_00, samples.Count, [.. fields], [.. samples.Select(sample => sample.Data)]);
        _pictures += pictures;

        var first = _soundFrames;
        var until = _pictures * SoundScale / PicturesPerSecond;
        fields.Clear();
        for (; _soundFrames * SoundTicks < until; _soundFrames++)
        {
            Add(fields, SoundTicks);
            Add(fields, Silence.Length);
        }
        var count = (int)(_soundFrames - first);
        var all = new List<byte>();
        Add(all, 0x02_00_00_00);
        var sound = Fragment(2, first * SoundTicks + RunBegins * (long)SoundScale, 0x20, [.. all], 0x03_00, count, [.. fields], [.. Enumerable.Repeat(Silence, count)]);
        return (picture, sound);
    }

    /// <summary>Each picture by when it is shown, the one it repeats, and the ones after it that are still needed.</summary>
    private static List<(int Shown, int Before, int[] Kept)> DecodingOrder(int pictures)
    {
        var order = new List<(int, int, int[])> { (0, 0, []) };
        var at = 0;
        for (; at + 4 < pictures; at += 4)
        {
            order.Add((at + 4, at, []));
            order.Add((at + 2, at, [at + 4]));
            order.Add((at + 1, at, [at + 2, at + 4]));
            order.Add((at + 3, at + 2, [at + 4]));
        }
        for (at++; at < pictures; at++) order.Add((at, at - 1, []));
        return order;
    }

    private byte[] Changed(int shown, int before, int[] kept)
        => _changes.TryGetValue((shown, before), out var known) ? known : _changes[(shown, before)] = Unit(1, Picture(shown, before, kept));

    // --- the picture

    /// <summary>A sky in bands with a sun over hills, in flat colors.</summary>
    private ushort[][] Paint(double hue)
    {
        var (width, height) = (_columns * Block, _rows * Block);
        ushort[][] planes = [new ushort[width * height], new ushort[width * height / 4], new ushort[width * height / 4]];
        var colors = new Dictionary<int, (ushort Y, ushort Cb, ushort Cr)>();
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                double u = (double)x / width, v = (double)y / height;
                var band = (int)(v * 8);
                var sun = Math.Sqrt(Math.Pow((u - 0.7) * width / height, 2) + Math.Pow(v - 0.3, 2)) < 0.11;
                var region = v > 0.78 + 0.05 * Math.Sin(u * 6 + 2) ? 101 : v > 0.62 + 0.07 * Math.Sin(u * 9) ? 100 : sun ? 102 : band;
                if (!colors.TryGetValue(region, out var color))
                    colors[region] = color = region switch
                    {
                        // The sun is brighter than the paper white of an SDR picture.
                        102 => Encode((1, 0.96, 0.82), 800),
                        101 => Encode(Hue(hue + 170, 0.45, 0.28), 203),
                        100 => Encode(Hue(hue + 150, 0.35, 0.46), 203),
                        _ => Encode(Hue(hue + 5 * band, 0.55, 0.86 - 0.05 * band), 203),
                    };
                planes[0][y * width + x] = color.Y;
                if (((x | y) & 1) != 0) continue;
                planes[1][y / 2 * (width / 2) + x / 2] = color.Cb;
                planes[2][y / 2 * (width / 2) + x / 2] = color.Cr;
            }
        return planes;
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

    private (ushort Y, ushort Cb, ushort Cr) Encode((double R, double G, double B) color, double white)
    {
        var (r, g, b) = color;
        if (!_hdr)
            return ((ushort)(16 + 46.6 * r + 156.7 * g + 15.8 * b), (ushort)(128 - 25.7 * r - 86.3 * g + 112 * b), (ushort)(128 + 112 * r - 101.7 * g - 10.2 * b));
        double Signal(double value) => Perceived(Math.Pow(value, 2.2) * white);
        (r, g, b) = (Signal(r), Signal(g), Signal(b));
        var light = 0.2627 * r + 0.678 * g + 0.0593 * b;
        return ((ushort)(64 + 876 * light), (ushort)(512 + 896 * (b - light) / 1.8814), (ushort)(512 + 896 * (r - light) / 1.4746));
    }

    private static double Nits(double nits) => 64 + 876 * Perceived(nits);

    /// <summary>The PQ curve: a brightness in nits as a signal from 0 to 1.</summary>
    private static double Perceived(double nits)
    {
        var y = Math.Pow(nits / 10_000, 0.1593017578125);
        return Math.Pow((0.8359375 + 18.8515625 * y) / (1 + 18.6875 * y), 78.84375);
    }

    // --- HEVC

    private static void Profile(Bits bits, bool tenBits)
    {
        bits.Write(3, 0);
        bits.Write(5, tenBits ? 2 : 1);             // Main 10 or Main
        bits.Write(32, tenBits ? 0x20000000 : 0x60000000);
        bits.Write(4, 0b1001);                      // progressive, frames only
        bits.Write(44, 0);
        bits.Write(8, 153);                         // level 5.1
    }

    private byte[] VideoParameters()
    {
        var bits = new Bits();
        bits.Write(4, 0);
        bits.Write(2, 3);
        bits.Write(6, 0);
        bits.Write(3, 0);
        bits.Write(1, 1);
        bits.Write(16, 0xFFFF);
        Profile(bits, _depth == 10);
        Buffered(bits);
        bits.Write(6, 0);
        bits.Unsigned(0);
        bits.Write(2, 0);
        return bits.Finish();
    }

    /// <summary>How many pictures are held, and how many are sent before one that is shown first.</summary>
    private static void Buffered(Bits bits)
    {
        bits.Write(1, 1);
        bits.Unsigned(4);
        bits.Unsigned(2);
        bits.Unsigned(0);
    }

    private byte[] SequenceParameters()
    {
        var bits = new Bits();
        bits.Write(4, 0);
        bits.Write(3, 0);
        bits.Write(1, 1);
        Profile(bits, _depth == 10);
        bits.Unsigned(0);
        bits.Unsigned(1);                           // 4:2:0
        bits.Unsigned(_columns * Block);
        bits.Unsigned(_rows * Block);
        bits.Write(1, 0);
        bits.Unsigned(_depth - 8);
        bits.Unsigned(_depth - 8);
        bits.Unsigned(4);                           // picture numbers in 8 bits
        Buffered(bits);
        bits.Unsigned(1);                           // blocks of 16, not divided
        bits.Unsigned(0);
        bits.Unsigned(0);
        bits.Unsigned(2);
        bits.Unsigned(0);
        bits.Unsigned(0);
        bits.Write(3, 0);                           // no scaling lists, no uneven parts, no offsets
        bits.Write(1, 1);                           // raw samples
        bits.Write(4, _depth - 1);
        bits.Write(4, _depth - 1);
        bits.Unsigned(1);
        bits.Unsigned(0);
        bits.Write(1, 1);
        bits.Unsigned(0);                           // each slice names its own references
        bits.Write(3, 0);
        bits.Write(1, 1);                           // with display information:
        bits.Write(2, 0);
        bits.Write(1, 1);
        bits.Write(3, 5);
        bits.Write(1, 0);
        bits.Write(1, 1);
        foreach (var value in _hdr ? new[] { 9, 16, 9 } : [1, 1, 1]) bits.Write(8, value);
        bits.Write(5, 0);
        bits.Write(1, 1);
        bits.Write(32, 1);
        bits.Write(32, PicturesPerSecond);
        bits.Write(3, 0);
        bits.Write(1, 0);
        return bits.Finish();
    }

    private byte[] PictureParameters()
    {
        var bits = new Bits();
        bits.Unsigned(0);
        bits.Unsigned(0);
        bits.Write(7, 0);
        bits.Unsigned(0);
        bits.Unsigned(0);
        bits.Signed(_quality - 26);
        bits.Write(3, 0);
        bits.Signed(0);
        bits.Signed(0);
        bits.Write(7, 0);
        bits.Write(1, 1);                           // no deblocking
        bits.Write(1, 0);
        bits.Write(1, 1);
        bits.Write(2, 0);
        bits.Unsigned(0);
        bits.Write(2, 0);
        return bits.Finish();
    }

    /// <summary>One picture, all of it raw or predicted from its own, or the picture <paramref name="before"/> with its white block moved on.</summary>
    private byte[] Picture(int shown, int? before, int[] kept)
    {
        var bits = new Bits();
        bits.Write(1, 1);
        if (before == null) bits.Write(1, 0);
        bits.Unsigned(0);
        bits.Unsigned(before == null ? Intra : Predicted);
        if (before is { } repeated)
        {
            bits.Write(8, shown);
            bits.Write(1, 0);
            bits.Unsigned(1);
            bits.Unsigned(kept.Length);
            bits.Unsigned(shown - repeated - 1);
            bits.Write(1, 1);
            for (var i = 0; i < kept.Length; i++)
            {
                bits.Unsigned(kept[i] - (i == 0 ? shown : kept[i - 1]) - 1);
                bits.Write(1, 0);
            }
            bits.Write(1, 1);
            bits.Unsigned(0);                       // one reference
            bits.Unsigned(4);                       // one place to take a movement from
        }
        bits.Signed(0);
        bits.Write(1, 1);
        bits.Align();

        var coder = new Coder(bits, _quality, before != null);
        var middle = _rows / 2;
        var (from, to) = ((before ?? 0) % _columns, shown % _columns);
        for (var row = 0; row < _rows; row++)
            for (var column = 0; column < _columns; column++)
            {
                if (before == null)
                {
                    coder.Bin(Context.Part, 1);
                    // The first picture has its white block in the first place.
                    var isDot = row == middle && column == 0;
                    var isFlat = !isDot && IsFlat(column, row, middle);
                    coder.End(!isFlat);
                    if (isFlat)
                    {
                        coder.Bin(Context.LumaMode, 1);
                        coder.Bypass(2, 0b10);      // the second of the likely ways: the mean of what is beside it
                        coder.Bin(Context.ChromaMode, 0);
                        coder.Bin(Context.ChromaRest, 0);
                        coder.Bin(Context.ChromaRest, 0);
                        coder.Bin(Context.LumaRest, 0);
                    }
                    else Raw(bits, coder, column, row, isDot);
                }
                else
                {
                    bool Changes(int at, int line) => at >= 0 && line == middle && from != to && (at == from || at == to);
                    var changes = Changes(column, row);
                    var beside = (column > 0 && !Changes(column - 1, row) ? 1 : 0) + (row > 0 && !Changes(column, row - 1) ? 1 : 0);
                    coder.Bin(Context.Skip + beside, changes ? 0 : 1);
                    if (changes)
                    {
                        coder.Bin(Context.Mode, 1);
                        coder.Bin(Context.Part, 1);
                        coder.End(true);
                        Raw(bits, coder, column, row, column == to);
                    }
                }
                coder.End(row == _rows - 1 && column == _columns - 1);
            }
        bits.Align();
        return bits.ToArray();
    }

    /// <summary>The block has one color, and so has everything beside it that it is predicted from.</summary>
    private bool IsFlat(int column, int row, int middle)
    {
        if ((column == 0 && row == 0) || (row == middle && column == 1) || (row == middle + 1 && column == 0)) return false;
        for (var plane = 0; plane < 3; plane++)
        {
            var size = plane == 0 ? Block : Block / 2;
            var width = _columns * size;
            var samples = _planes[plane];
            var color = samples[row * size * width + column * size];
            for (var y = row > 0 ? -1 : 0; y < size; y++)
                for (var x = column > 0 ? -1 : 0; x < size; x++)
                    if ((x >= 0 || y >= 0) && samples[(row * size + y) * width + column * size + x] != color) return false;
        }
        return true;
    }

    private void Raw(Bits bits, Coder coder, int column, int row, bool isDot)
    {
        bits.Align();
        for (var plane = 0; plane < 3; plane++)
        {
            var size = plane == 0 ? Block : Block / 2;
            for (var y = 0; y < size; y++)
                for (var x = 0; x < size; x++)
                    bits.Write(_depth, isDot ? _white[plane] : _planes[plane][(row * size + y) * _columns * size + column * size + x]);
        }
        coder.Start();
    }

    /// <summary>A unit without its start code or length, with nothing inside that looks like a start code.</summary>
    private static byte[] Unit(int kind, byte[] payload)
    {
        var unit = new List<byte>(payload.Length + 64) { (byte)(kind << 1), 1 };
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

    private sealed class Bits
    {
        private readonly List<byte> _bytes = new(1024);
        private int _byte, _filled;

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

        internal void Unsigned(int value) => Write(2 * (32 - int.LeadingZeroCount(value + 1)) - 1, value + 1);
        internal void Signed(int value) => Unsigned(value > 0 ? 2 * value - 1 : -2 * value);

        /// <summary>To the end of the byte. What the coder ends with has its last 1 already.</summary>
        internal void Align()
        {
            while (_filled != 0) Write(1, 0);
        }

        internal byte[] Finish()
        {
            Write(1, 1);
            Align();
            return ToArray();
        }

        internal byte[] ToArray() => [.. _bytes];
    }

    private static class Context
    {
        internal const int Part = 0, LumaMode = 1, ChromaMode = 2, ChromaRest = 3, LumaRest = 4, Mode = 5, Skip = 6;
        internal static readonly byte[] InIntra = [184, 184, 63, 94, 141, 154, 154, 154, 154];
        internal static readonly byte[] InPredicted = [154, 154, 152, 149, 111, 149, 197, 185, 201];
    }

    /// <summary>The arithmetic coder (H.265, 9.3.4).</summary>
    private sealed class Coder
    {
        // The width of the less likely half, by state and by a quarter of the range.
        private static readonly byte[] Narrow =
        [
            128, 176, 208, 240, 128, 167, 197, 227, 128, 158, 187, 216, 123, 150, 178, 205, 116, 142, 169, 195, 111, 135, 160, 185, 105, 128, 152, 175, 100, 122, 144, 166,
            95, 116, 137, 158, 90, 110, 130, 150, 85, 104, 123, 142, 81, 99, 117, 135, 77, 94, 111, 128, 73, 89, 105, 122, 69, 85, 100, 116, 66, 80, 95, 110,
            62, 76, 90, 104, 59, 72, 86, 99, 56, 69, 81, 94, 53, 65, 77, 89, 51, 62, 73, 85, 48, 59, 69, 80, 46, 56, 66, 76, 43, 53, 63, 72,
            41, 50, 59, 69, 39, 48, 56, 65, 37, 45, 54, 62, 35, 43, 51, 59, 33, 41, 48, 56, 32, 39, 46, 53, 30, 37, 43, 50, 29, 35, 41, 48,
            27, 33, 39, 45, 26, 31, 37, 43, 24, 30, 35, 41, 23, 28, 33, 39, 22, 27, 32, 37, 21, 26, 30, 35, 20, 24, 29, 33, 19, 23, 27, 31,
            18, 22, 26, 30, 17, 21, 25, 28, 16, 20, 23, 27, 15, 19, 22, 25, 14, 18, 21, 24, 14, 17, 20, 23, 13, 16, 19, 22, 12, 15, 18, 21,
            12, 14, 17, 20, 11, 14, 16, 19, 11, 13, 15, 18, 10, 12, 15, 17, 10, 12, 14, 16, 9, 11, 13, 15, 9, 11, 12, 14, 8, 10, 12, 14,
            8, 9, 11, 13, 7, 9, 11, 12, 7, 9, 10, 12, 7, 8, 10, 11, 6, 8, 9, 11, 6, 7, 9, 10, 6, 7, 8, 9, 2, 2, 2, 2,
        ];
        private static readonly byte[] Worse =
        [
            0, 0, 1, 2, 2, 4, 4, 5, 6, 7, 8, 9, 9, 11, 11, 12, 13, 13, 15, 15, 16, 16, 18, 18, 19, 19, 21, 21, 22, 22, 23, 24,
            24, 25, 26, 26, 27, 27, 28, 29, 29, 30, 30, 30, 31, 32, 32, 33, 33, 33, 34, 34, 35, 35, 35, 36, 36, 36, 37, 37, 37, 38, 38, 63,
        ];

        private readonly Bits _bits;
        private readonly int[] _states;
        private readonly int[] _likely;
        private int _low, _range, _waiting;
        private bool _first;

        internal Coder(Bits bits, int quality, bool predicted)
        {
            _bits = bits;
            var values = predicted ? Context.InPredicted : Context.InIntra;
            _states = new int[values.Length];
            _likely = new int[values.Length];
            for (var i = 0; i < values.Length; i++)
            {
                var state = Math.Clamp((((values[i] >> 4) * 5 - 45) * quality >> 4) + ((values[i] & 15) << 3) - 16, 1, 126);
                _likely[i] = state <= 63 ? 0 : 1;
                _states[i] = _likely[i] == 1 ? state - 64 : 63 - state;
            }
            Start();
        }

        internal void Start() => (_low, _range, _waiting, _first) = (0, 510, 0, true);

        internal void Bin(int context, int value)
        {
            var narrow = Narrow[_states[context] * 4 + (_range >> 6 & 3)];
            _range -= narrow;
            if (value != _likely[context])
            {
                _low += _range;
                _range = narrow;
                if (_states[context] == 0) _likely[context] ^= 1;
                _states[context] = Worse[_states[context]];
            }
            else if (_states[context] < 62) _states[context]++;
            Renew();
        }

        internal void Bypass(int count, int value)
        {
            for (var bit = count - 1; bit >= 0; bit--)
            {
                _low <<= 1;
                if ((value >> bit & 1) != 0) _low += _range;
                if (_low >= 1024)
                {
                    Put(1);
                    _low -= 1024;
                }
                else if (_low < 512) Put(0);
                else
                {
                    _low -= 512;
                    _waiting++;
                }
            }
        }

        /// <summary>Whether something ends here: raw samples follow, or nothing does.</summary>
        internal void End(bool ends)
        {
            _range -= 2;
            if (!ends)
            {
                Renew();
                return;
            }
            _low += _range;
            _range = 2;
            Renew();
            Put(_low >> 9 & 1);
            _bits.Write(2, _low >> 7 & 3 | 1);
        }

        private void Renew()
        {
            for (; _range < 256; _range <<= 1, _low <<= 1)
            {
                if (_low < 256) Put(0);
                else if (_low >= 512)
                {
                    _low -= 512;
                    Put(1);
                }
                else
                {
                    _low -= 256;
                    _waiting++;
                }
            }
        }

        private void Put(int bit)
        {
            if (_first) _first = false;
            else _bits.Write(1, bit);
            for (; _waiting > 0; _waiting--) _bits.Write(1, 1 - bit);
        }
    }

    // --- MP4

    /// <summary>One frame of AAC-LC with two channels and nothing in them.</summary>
    private static readonly byte[] Silence = [0x21, 0x00, 0x03, 0x20, 0x64, 0x1C];

    internal byte[] PictureInit()
    {
        var record = new List<byte> { 1, (byte)(_depth == 10 ? 2 : 1) };
        Add(record, _depth == 10 ? 0x20000000 : 0x60000000);
        record.AddRange([0x90, 0, 0, 0, 0, 0, 153, 0xF0, 0, 0xFC, 0xFD, (byte)(0xF8 | _depth - 8), (byte)(0xF8 | _depth - 8), 0, 0, 0x0F, 3]);
        for (var i = 0; i < 3; i++)
        {
            record.AddRange([(byte)(0x80 | 32 + i), 0, 1, (byte)(_parameters[i].Length >> 8), (byte)_parameters[i].Length]);
            record.AddRange(_parameters[i]);
        }
        var entry = new byte[78];
        entry[7] = 1;
        BinaryPrimitives.WriteInt16BigEndian(entry.AsSpan(24), (short)(_columns * Block));
        BinaryPrimitives.WriteInt16BigEndian(entry.AsSpan(26), (short)(_rows * Block));
        (entry[29], entry[33], entry[41]) = (0x48, 0x48, 1);
        (entry[75], entry[76], entry[77]) = (0x18, 0xFF, 0xFF);
        return Init(1, PictureScale, "vide", Box("vmhd", [0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0]), Box("hvc1", [.. entry, .. Box("hvcC", [.. record])]), _columns * Block, _rows * Block);
    }

    internal static byte[] SoundInit()
    {
        var entry = new byte[28];
        (entry[7], entry[17], entry[19]) = (1, 2, 16);
        BinaryPrimitives.WriteUInt32BigEndian(entry.AsSpan(24), SoundScale << 16);
        // LC, 48 kHz, two channels.
        byte[] setup = [5, 2, 0x11, 0x90];
        byte[] decoder = [4, (byte)(13 + setup.Length), 0x40, 0x15, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, .. setup];
        byte[] stream = [3, (byte)(3 + decoder.Length + 3), 0, 2, 0, .. decoder, 6, 1, 2];
        return Init(2, SoundScale, "soun", Box("smhd", new byte[8]), Box("mp4a", [.. entry, .. Box("esds", [0, 0, 0, 0, .. stream])]), 0, 0);
    }

    private static byte[] Init(int track, uint scale, string handler, byte[] media, byte[] entry, int width, int height)
    {
        byte[] matrix = [0, 1, 0, 0, .. new byte[12], 0, 1, 0, 0, .. new byte[12], 0x40, 0, 0, 0];
        var movie = new List<byte>(new byte[12]);
        Add(movie, 1000);
        movie.AddRange([0, 0, 0, 0, 0, 1, 0, 0, 1, 0, .. new byte[10], .. matrix, .. new byte[24], 0, 0, 0, 3]);
        var head = new List<byte> { 0, 0, 0, 3 };
        head.AddRange(new byte[8]);
        Add(head, track);
        head.AddRange(new byte[8 + 8 + 4]);
        head.AddRange([(byte)(handler == "soun" ? 1 : 0), 0, 0, 0, .. matrix]);
        Add(head, width << 16);
        Add(head, height << 16);
        var clock = new List<byte>(new byte[12]);
        Add(clock, (int)scale);
        clock.AddRange([0, 0, 0, 0, 0x55, 0xC4, 0, 0]);
        byte[] table = Box("stbl", [.. Box("stsd", [0, 0, 0, 0, 0, 0, 0, 1, .. entry]), .. Box("stts", new byte[8]), .. Box("stsc", new byte[8]), .. Box("stsz", new byte[12]), .. Box("stco", new byte[8])]);
        byte[] data = Box("dinf", Box("dref", [0, 0, 0, 0, 0, 0, 0, 1, .. Box("url ", [0, 0, 0, 1])]));
        byte[] mdia = Box("mdia", [.. Box("mdhd", [.. clock]), .. Box("hdlr", [.. new byte[8], .. Encoding.ASCII.GetBytes(handler), .. new byte[13]]), .. Box("minf", [.. media, .. data, .. table])]);
        byte[] defaults = Box("trex", [0, 0, 0, 0, 0, 0, 0, (byte)track, 0, 0, 0, 1, .. new byte[12]]);
        return [.. Box("ftyp", [.. "iso5"u8, 0, 0, 2, 0, .. "iso5iso6mp41"u8]),
            .. Box("moov", [.. Box("mvhd", [.. movie]), .. Box("trak", [.. Box("tkhd", [.. head]), .. mdia]), .. Box("mvex", defaults)])];
    }

    private static byte[] Fragment(int track, long begins, int allFlags, byte[] all, int eachFlags, int count, byte[] each, byte[][] media)
    {
        byte[] Moof(int offset)
        {
            var header = new List<byte>();
            Add(header, 0x02_00_00 | allFlags);
            Add(header, track);
            header.AddRange(all);
            var time = new List<byte>();
            Add(time, 1 << 24);
            Add(time, (int)(begins >> 32));
            Add(time, (int)begins);
            var run = new List<byte>();
            Add(run, 1 << 24 | 1 | eachFlags);
            Add(run, count);
            Add(run, offset);
            run.AddRange(each);
            return Box("moof", [.. Box("mfhd", new byte[8]), .. Box("traf", [.. Box("tfhd", [.. header]), .. Box("tfdt", [.. time]), .. Box("trun", [.. run])])]);
        }
        var moof = Moof(Moof(0).Length + 8);
        var file = new byte[moof.Length + 8 + media.Sum(sample => sample.Length)];
        moof.CopyTo(file, 0);
        BinaryPrimitives.WriteInt32BigEndian(file.AsSpan(moof.Length), file.Length - moof.Length);
        "mdat"u8.CopyTo(file.AsSpan(moof.Length + 4));
        var at = moof.Length + 8;
        foreach (var sample in media)
        {
            sample.CopyTo(file, at);
            at += sample.Length;
        }
        return file;
    }

    private static byte[] Box(string kind, byte[] body)
    {
        var box = new byte[8 + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(box, box.Length);
        Encoding.ASCII.GetBytes(kind, box.AsSpan(4));
        body.CopyTo(box, 8);
        return box;
    }

    private static void Add(List<byte> bytes, int value)
        => bytes.AddRange([(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value]);
}
