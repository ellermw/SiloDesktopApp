/// <summary>
/// The closed captions a broadcaster puts into its pictures (CEA-608, the first service), two characters
/// with each picture. Made here, as the pictures are: <see cref="LiveTvTransportStream"/> sends them.
/// </summary>
internal sealed class LiveTvCaptions
{
    private readonly Queue<(byte, byte)> _pairs = [];
    private readonly Func<int, IEnumerable<(byte, byte)>> _segment;
    private int _segments;

    private LiveTvCaptions(Func<int, IEnumerable<(byte, byte)>> segment) => _segment = segment;

    /// <summary>A line comes in at the foot with every segment, and the one before it moves up.</summary>
    internal static LiveTvCaptions Rolling(params string[] lines) => new(segment =>
    [
        .. Twice(0x14, 0x25), .. Twice(0x14, 0x2D), .. At(15), .. Text(lines[segment % lines.Length]),
    ]);

    /// <summary>Whole screens take turns, each made out of sight and shown at once.</summary>
    internal static LiveTvCaptions Standing(params (int Row, int Column, string Text)[][] screens) => new(segment =>
    [
        .. Twice(0x14, 0x20), .. Twice(0x14, 0x2E), .. screens[segment % screens.Length].SelectMany(row => (IEnumerable<(byte, byte)>)[.. At(row.Row, row.Column), .. Text(row.Text)]), .. Twice(0x14, 0x2F),
    ]);

    /// <summary>What goes with the segment that begins now.</summary>
    internal void Begin()
    {
        _pairs.Clear();
        foreach (var pair in _segment(_segments++)) _pairs.Enqueue(pair);
    }

    /// <summary>The user data of the next picture: ATSC A/53 captions, registered with ITU-T T.35.</summary>
    internal byte[] Next()
    {
        var (first, second) = _pairs.TryDequeue(out var pair) ? pair : ((byte)0, (byte)0);
        byte[] data = [0xB5, 0x00, 0x31, .. "GA94"u8, 0x03, 0xC1, 0xFF, 0xFC, Odd(first), Odd(second), 0xFF];
        return [4, (byte)data.Length, .. data, 0x80];
    }

    // A command is sent twice, for one that is lost.
    private static (byte, byte)[] Twice(byte first, byte second) => [(first, second), (first, second)];

    /// <summary>A row of the caption screen, 1 to 15, and how many columns in, in steps of four.</summary>
    private static (byte, byte)[] At(int row, int column = 0)
    {
        ReadOnlySpan<byte> rows = [0x11, 0x11, 0x12, 0x12, 0x15, 0x15, 0x16, 0x16, 0x17, 0x17, 0x10, 0x13, 0x13, 0x14, 0x14];
        var second = row is 11 or 12 || row is < 11 && row % 2 == 1 || row == 14 ? 0x40 : 0x60;
        return Twice(rows[row - 1], (byte)(second | 0x10 | column / 4 << 1));
    }

    private static IEnumerable<(byte, byte)> Text(string text)
        => text.Chunk(2).Select(pair => ((byte)pair[0], pair.Length > 1 ? (byte)pair[1] : (byte)0));

    private static byte Odd(byte value) => (byte)(value | (int.PopCount(value) % 2 == 0 ? 0x80 : 0));
}
