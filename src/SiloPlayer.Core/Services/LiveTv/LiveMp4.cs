using System.Buffers.Binary;

namespace SiloPlayer.Core.Services.LiveTv;

/// <summary>What the init file of a channel's HEVC, or of its sound, says of its one track.</summary>
/// <param name="TimeScale">Its clock, in ticks a second.</param>
/// <param name="ParameterSets">The picture's parameter sets, each behind its length as the pictures' own units are; empty for sound.</param>
/// <param name="Setup">What the decoder of the sound is set up with; empty for a picture.</param>
public sealed record LiveMp4Track(uint TimeScale, byte[] ParameterSets, byte[] Setup)
{
    private const int VisualEntryBytes = 78, SoundEntryBytes = 28;
    public bool IsPicture { get; init; } = ParameterSets.Length > 0;
    internal uint TrackId { get; init; }
    internal uint DefaultSampleSize { get; init; }

    /// <summary>Null for a file that describes no picture and no sound this player is given.</summary>
    public static LiveMp4Track? Read(ReadOnlySpan<byte> init)
    {
        var media = LiveMp4Box.Find(init, "moov", "trak", "mdia");
        var clock = LiveMp4Box.Find(media, "mdhd");
        // Behind two times, which are longer in version 1.
        var at = clock.Length > 0 && clock[0] == 1 ? 20 : 12;
        var entries = LiveMp4Box.Find(media, "minf", "stbl", "stsd");
        if (clock.Length < at + 4 || entries.Length < 16) return null;
        var scale = BinaryPrimitives.ReadUInt32BigEndian(clock[at..]);
        if (scale == 0) return null;
        entries = entries[8..];
        var picture = LiveMp4Box.Find(entries, "hvc1");
        if (picture.IsEmpty) picture = LiveMp4Box.Find(entries, "hev1");
        if (picture.Length > VisualEntryBytes)
        {
            var header = LiveMp4Box.Find(init, "moov", "trak", "tkhd");
            var idAt = header.Length > 0 && header[0] == 1 ? 20 : 12;
            var id = header.Length >= idAt + 4 ? BinaryPrimitives.ReadUInt32BigEndian(header[idAt..]) : 0;
            var defaults = LiveMp4Box.Find(init, "moov", "mvex", "trex");
            return new(scale, SetsOf(LiveMp4Box.Find(picture[VisualEntryBytes..], "hvcC")), [])
            {
                IsPicture = true, TrackId = id,
                DefaultSampleSize = id != 0 && defaults.Length >= 24 && BinaryPrimitives.ReadUInt32BigEndian(defaults[4..]) == id
                    ? BinaryPrimitives.ReadUInt32BigEndian(defaults[16..]) : 0,
            };
        }
        var sound = LiveMp4Box.Find(entries, "mp4a");
        return sound.Length > SoundEntryBytes ? new(scale, [], SetupOf(LiveMp4Box.Find(sound[SoundEntryBytes..], "esds"))) : null;
    }

    // The decoder's own part of the stream's description: the rest holds bitrates, which differ between runs.
    private static byte[] SetupOf(ReadOnlySpan<byte> description)
    {
        const int beforeDecoder = 3, beforeSetup = 13;
        var stream = description.Length > 4 ? Described(description[4..], 3) : default;
        var decoder = stream.Length > beforeDecoder ? Described(stream[beforeDecoder..], 4) : default;
        return decoder.Length > beforeSetup ? Described(decoder[beforeSetup..], 5).ToArray() : [];
    }

    private static ReadOnlySpan<byte> Described(ReadOnlySpan<byte> bytes, byte kind)
    {
        if (bytes.Length < 2 || bytes[0] != kind) return default;
        int length = 0, at = 1;
        do length = length << 7 | bytes[at] & 0x7F;
        while ((bytes[at++] & 0x80) != 0 && at < Math.Min(bytes.Length, 5));
        return length <= bytes.Length - at ? bytes.Slice(at, length) : default;
    }

    // HEVCDecoderConfigurationRecord (ISO/IEC 14496-15, 8.3.3.1): the video, sequence and picture parameter sets.
    private static byte[] SetsOf(ReadOnlySpan<byte> record)
    {
        const int kinds = 22;
        if (record.Length <= kinds) return [];
        var lengthBytes = (record[21] & 3) + 1;
        var sets = new List<byte>();
        var rest = record[(kinds + 1)..];
        for (var kind = 0; kind < record[kinds] && rest.Length >= 3; kind++)
        {
            var isSet = (rest[0] & 0x3F) is 32 or 33 or 34;
            var units = BinaryPrimitives.ReadUInt16BigEndian(rest[1..]);
            rest = rest[3..];
            for (; units > 0; units--)
            {
                if (rest.Length < 2 || rest.Length - 2 < BinaryPrimitives.ReadUInt16BigEndian(rest)) return [];
                int length = BinaryPrimitives.ReadUInt16BigEndian(rest);
                if (isSet && (lengthBytes > 1 || length <= byte.MaxValue))
                {
                    for (var i = lengthBytes - 1; i >= 0; i--) sets.Add((byte)(i > 3 ? 0 : length >> (8 * i)));
                    sets.AddRange(rest.Slice(2, length));
                }
                rest = rest[(2 + length)..];
            }
        }
        return [.. sets];
    }
}

/// <summary>Boxes of an MP4 file held in memory.</summary>
internal static class LiveMp4Box
{
    public const int HeaderBytes = 8;

    /// <summary>What the first box at this path holds; empty for none.</summary>
    public static ReadOnlySpan<byte> Find(ReadOnlySpan<byte> boxes, params ReadOnlySpan<string> path)
    {
        foreach (var kind in path)
        {
            var (at, length) = Place(boxes, kind);
            if (length == 0) return default;
            boxes = boxes.Slice(at + HeaderBytes, length - HeaderBytes);
        }
        return boxes;
    }

    /// <summary>Where the first box of this kind stands, with its header; no length for none.</summary>
    public static (int At, int Length) Place(ReadOnlySpan<byte> boxes, string kind, int from = 0)
    {
        for (var at = from; boxes.Length - at >= HeaderBytes;)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(boxes[at..]);
            if (length < HeaderBytes || length > boxes.Length - at) return default;
            if (Is(boxes[at..], kind)) return (at, (int)length);
            at += (int)length;
        }
        return default;
    }

    public static bool Is(ReadOnlySpan<byte> box, string kind)
        => box[4] == kind[0] && box[5] == kind[1] && box[6] == kind[2] && box[7] == kind[3];
}
