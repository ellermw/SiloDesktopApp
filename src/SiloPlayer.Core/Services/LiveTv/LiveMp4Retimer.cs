using System.Buffers;
using System.Buffers.Binary;

namespace SiloPlayer.Core.Services.LiveTv;

/// <summary>Moves a segment's own times onto the continuous timeline while it is copied.</summary>
public interface ILiveRetimer
{
    /// <summary>Some of the segment could not be put on the timeline and went out with the times it had.</summary>
    bool Failed { get; }
    void Write(ReadOnlySpan<byte> input, IBufferWriter<byte> output);
    /// <summary>The segment is over: what was held goes out.</summary>
    void Complete(IBufferWriter<byte> output);
}

/// <summary>
/// <see cref="LiveTsRetimer"/> for the fragmented MP4 of a channel's own HEVC and its sound: a segment
/// holds one of the two, and both are moved by their run's one offset, each on its own clock.
/// <list type="bullet">
/// <item>A picture is decoded before it is shown, by as long as pictures are reordered. The server says
/// so with times before the decoding, which FFmpeg makes up for by showing every picture that much
/// later, behind its sound. So the decoding is said to begin earlier instead, always by the same: when
/// each picture is shown stays as it is.</item>
/// <item>FFmpeg takes the parameter sets of the first init file for all that follow. A source that
/// comes back with others is decoded with the wrong ones, so each segment is given its own.</item>
/// </list>
/// Boxes may arrive split in any way. A sound keeps its length; a picture can grow by its parameter sets and composition fields.
/// </summary>
/// <param name="track">What the segment's init file says of it.</param>
/// <param name="offset">What the segment's run is moved by, in 90 kHz ticks, when that is known.</param>
/// <param name="learn">Told when the segment begins, in 90 kHz ticks, when it is not; answers the offset, or null to leave the segment as it is.</param>
/// <param name="delay">Told how long before they are shown this segment's pictures have to be decoded; answers how long all of this load's are.</param>
public sealed class LiveMp4Retimer(LiveMp4Track track, long? offset, Func<long, long?> learn, Func<long, long> delay) : ILiveRetimer
{
    private const int MaxBoxBytes = 4 * 1024 * 1024;
    private const uint HasDataOffset = 1, HasFirstFlags = 4, HasLength = 0x100, HasSize = 0x200, HasFlags = 0x400, HasShown = 0x800;

    // The box that is being gathered: all of it, or the header of one with media.
    private byte[] _box = new byte[4096];
    private int _boxLength;
    // What is left of the media that passes as it is.
    private long _passing;
    // Input positions only: neither expanded composition fields nor injected sets are sample data.
    private long _position, _mediaStart, _pictureEnd;
    private readonly Queue<(long Start, long End)> _runs = new();
    private bool _hasMedia;
    // The parameter sets are due with the next media, or have been given.
    private bool _setsDue, _setsGiven;
    private bool _moved;

    public bool Failed { get; private set; }

    public void Write(ReadOnlySpan<byte> input, IBufferWriter<byte> output)
    {
        while (input.Length > 0)
        {
            if (Failed)
            {
                _runs.Clear();
                output.Write(input);
                return;
            }
            if (_passing > 0)
            {
                var pass = (int)Math.Min(_passing, input.Length);
                output.Write(input[..pass]);
                if (_passing != long.MaxValue) _passing -= pass;
                _hasMedia = true;
                _position += pass;
                while (_runs.TryPeek(out var run) && run.End <= _position)
                {
                    // A run must fit wholly inside one mdat, not across boxes or in a header.
                    if (run.Start < _mediaStart) Failed = true;
                    _runs.Dequeue();
                }
                input = input[pass..];
                continue;
            }
            if (Wanted() is not { } wanted)
            {
                GiveUp(output);
                continue;
            }
            if (wanted > _box.Length) Array.Resize(ref _box, Math.Max(wanted, Math.Min(_box.Length * 2, MaxBoxBytes)));
            var take = Math.Min(wanted - _boxLength, input.Length);
            input[..take].CopyTo(_box.AsSpan(_boxLength));
            _boxLength += take;
            input = input[take..];
            // The header may ask for more than itself.
            if (_boxLength == wanted && Wanted() == wanted) Whole(output);
        }
    }

    public void Complete(IBufferWriter<byte> output)
    {
        // A complete moof alone is not a segment. A zero-sized mdat runs to EOF.
        if (_boxLength > 0 || _passing is > 0 and < long.MaxValue || !_moved || !_hasMedia ||
            (track.IsPicture && (_pictureEnd == 0 || _runs.Count != 0))) Failed = true;
        output.Write(_box.AsSpan(0, _boxLength));
        _boxLength = 0;
    }

    private static bool IsMedia(ReadOnlySpan<byte> box) => LiveMp4Box.Is(box, "mdat");

    /// <summary>How much of the box is gathered before anything is done with it; null for one that cannot be read.</summary>
    private int? Wanted()
    {
        if (_boxLength < LiveMp4Box.HeaderBytes) return LiveMp4Box.HeaderBytes;
        var size = BinaryPrimitives.ReadUInt32BigEndian(_box);
        if (IsMedia(_box)) return size == 1 ? 16 : size is 0 or >= LiveMp4Box.HeaderBytes ? LiveMp4Box.HeaderBytes : null;
        return size is >= LiveMp4Box.HeaderBytes and <= MaxBoxBytes ? (int)size : null;
    }

    private void Whole(IBufferWriter<byte> output)
    {
        var box = _box.AsSpan(0, _boxLength);
        _position += _boxLength;
        _boxLength = 0;
        if (!IsMedia(box))
        {
            if (LiveMp4Box.Is(box, "moof"))
            {
                // Each fragment's media must precede the next moof. Bound pending runs to one size-limited box.
                if (_runs.Count != 0)
                {
                    Failed = true;
                    output.Write(box);
                    return;
                }
                if (track.IsPicture && WithCompositionFields(box) is { } expanded) box = expanded;
                Move(box);
            }
            output.Write(box);
            return;
        }
        _mediaStart = _position;
        var size = BinaryPrimitives.ReadUInt32BigEndian(box);
        // To the end of the segment when it names no size.
        _passing = size == 0 ? long.MaxValue : size == 1 ? BinaryPrimitives.ReadInt64BigEndian(box[8..]) - box.Length : size - box.Length;
        if (_passing < 0)
        {
            output.Write(box);
            GiveUp(output);
            return;
        }
        if (_setsDue)
        {
            if (size == 1) BinaryPrimitives.WriteInt64BigEndian(box[8..], BinaryPrimitives.ReadInt64BigEndian(box[8..]) + track.ParameterSets.Length);
            else if (size != 0) BinaryPrimitives.WriteUInt32BigEndian(box, size + (uint)track.ParameterSets.Length);
        }
        output.Write(box);
        if (_setsDue) output.Write(track.ParameterSets);
        // Once a segment: at the picture it begins with.
        _setsDue = false;
        _setsGiven = true;
    }

    private void GiveUp(IBufferWriter<byte> output)
    {
        Failed = true;
        output.Write(_box.AsSpan(0, _boxLength));
        _boxLength = 0;
        _passing = long.MaxValue;
    }

    // Video with no reordering may omit the zero composition offsets. Make them explicit so the
    // same decode lead can be applied without moving its presentation times. Only the single-track,
    // moof-relative layout can grow here; the media itself still streams without buffering.
    private static byte[]? WithCompositionFields(ReadOnlySpan<byte> moof)
    {
        const int header = LiveMp4Box.HeaderBytes;
        var (traf, size) = LiveMp4Box.Place(moof, "traf", header);
        if (size == 0 || LiveMp4Box.Place(moof, "traf", traf + size).Length != 0) return null;
        var fragment = moof.Slice(traf + header, size - header);
        var added = 0;
        for (var (at, length) = LiveMp4Box.Place(fragment, "trun"); length > 0; (at, length) = LiveMp4Box.Place(fragment, "trun", at + length))
        {
            if (Run.Of(fragment.Slice(at + header, length - header)) is not { } run) return null;
            if (run.Has(HasShown)) continue;
            if (run.Count > (MaxBoxBytes - moof.Length - added) / 4) return null;
            added += run.Count * 4;
        }
        if (added == 0) return null;
        var tfhd = LiveMp4Box.Find(fragment, "tfhd");
        if (tfhd.Length < 8 || (tfhd[3] & 1) != 0) return null; // explicit base-data-offset
        var result = new byte[moof.Length + added];
        var copied = 0;
        var shift = 0;
        for (var (at, length) = LiveMp4Box.Place(fragment, "trun"); length > 0; (at, length) = LiveMp4Box.Place(fragment, "trun", at + length))
        {
            var start = traf + header + at;
            var body = fragment.Slice(at + header, length - header);
            var run = Run.Of(body)!.Value;
            var samples = start + header + run.From;
            moof[copied..samples].CopyTo(result.AsSpan(copied + shift));
            copied = samples;
            var box = result.AsSpan(start + shift);
            if (run.Has(HasDataOffset))
            {
                var offset = BinaryPrimitives.ReadInt32BigEndian(body[8..]);
                if (offset < moof.Length || offset > int.MaxValue - added) return null;
                BinaryPrimitives.WriteInt32BigEndian(box[(header + 8)..], offset + added);
            }
            if (run.Has(HasShown)) continue;
            BinaryPrimitives.WriteInt32BigEndian(box, length + 4 * run.Count);
            BinaryPrimitives.WriteUInt32BigEndian(box[header..], BinaryPrimitives.ReadUInt32BigEndian(body) | HasShown);
            for (var i = 0; i < run.Count; i++)
            {
                moof.Slice(copied, run.Each).CopyTo(result.AsSpan(copied + shift));
                copied += run.Each;
                shift += 4; // newly allocated bytes are zero
            }
        }
        moof[copied..].CopyTo(result.AsSpan(copied + shift));
        BinaryPrimitives.WriteInt32BigEndian(result, result.Length);
        BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(traf), size + added);
        return result;
    }

    private void Move(Span<byte> moof)
    {
        var (at, length) = LiveMp4Box.Place(moof, "traf", LiveMp4Box.HeaderBytes);
        if (length == 0 || LiveMp4Box.Place(moof, "traf", at + length).Length != 0
            || !Move(moof, moof.Slice(at + LiveMp4Box.HeaderBytes, length - LiveMp4Box.HeaderBytes))) Failed = true;
        else _moved = true;
    }

    // The single-track live layout uses moof-relative addressing. An absolute base cannot be
    // verified here. A zero default is usable only when the run supplies its own sizes.
    private uint? PictureDefault(ReadOnlySpan<byte> header)
    {
        if (header.Length < 8 || (header[3] & 1) != 0) return null;
        var id = BinaryPrimitives.ReadUInt32BigEndian(header[4..]);
        if (id == 0 || (track.TrackId != 0 && track.TrackId != id)) return null;
        var flags = header[3];
        var at = 8 + ((flags & 2) != 0 ? 4 : 0) + ((flags & 8) != 0 ? 4 : 0); // description index, duration
        var hasSize = (flags & 0x10) != 0;
        if (header.Length < at + (hasSize ? 4 : 0) + ((flags & 0x20) != 0 ? 4 : 0)) return null;
        return hasSize ? BinaryPrimitives.ReadUInt32BigEndian(header[at..]) : track.DefaultSampleSize;
    }

    private bool Move(ReadOnlySpan<byte> moof, Span<byte> fragment)
    {
        var (timeAt, timeLength) = LiveMp4Box.Place(fragment, "tfdt");
        if (timeLength < LiveMp4Box.HeaderBytes + 8) return false;
        var time = fragment.Slice(timeAt + LiveMp4Box.HeaderBytes, timeLength - LiveMp4Box.HeaderBytes);
        var isLong = time[0] == 1;
        if (isLong && time.Length < 12) return false;
        var begins = isLong ? BinaryPrimitives.ReadInt64BigEndian(time[4..]) : BinaryPrimitives.ReadUInt32BigEndian(time[4..]);
        offset ??= learn((long)Math.Round(begins * (double)LiveTsRetimer.TicksPerSecond / track.TimeScale));
        if (offset is not { } ticks) return false;
        long Here(long at90) => (long)Math.Round(at90 * (double)track.TimeScale / LiveTsRetimer.TicksPerSecond);

        // How long before its decoding the earliest picture is shown.
        long need = 0;
        var canInject = !_setsGiven && track.ParameterSets.Length > 0;
        var defaultSize = track.IsPicture ? PictureDefault(LiveMp4Box.Find(fragment, "tfhd")) : 0u;
        if (defaultSize == null) return false;
        // Expansion increased both moof.Length and each explicit offset by the same amount.
        // Measure from the original end of the moof, before injecting any parameter sets.
        var dataBase = _position - moof.Length;
        var dataAt = dataBase;
        for (var (at, length) = LiveMp4Box.Place(fragment, "trun"); length > 0; (at, length) = LiveMp4Box.Place(fragment, "trun", at + length))
        {
            var body = fragment.Slice(at + LiveMp4Box.HeaderBytes, length - LiveMp4Box.HeaderBytes);
            if (Run.Of(body) is not { } run) return false;
            if (run.Has(HasDataOffset))
            {
                var relative = BinaryPrimitives.ReadInt32BigEndian(body[8..]);
                if (relative > int.MaxValue - track.ParameterSets.Length) canInject = false;
                dataAt = dataBase + relative;
            }
            if (!track.IsPicture || run.Count == 0) continue;
            if (!run.Has(HasShown) || dataAt < _position || dataAt < _pictureEnd) return false;
            var start = dataAt;
            for (var i = 0; i < run.Count; i++)
            {
                need = Math.Max(need, -run.Shown(body, i));
                var size = run.Has(HasSize) ? BinaryPrimitives.ReadUInt32BigEndian(body[run.SizeAt(i)..]) : defaultSize.Value;
                if (size == 0) return false;
                dataAt += size;
            }
            _pictureEnd = dataAt;
            _runs.Enqueue((start, dataAt));
        }
        var earlier = track.IsPicture ? Here(delay((long)Math.Ceiling(need * (double)LiveTsRetimer.TicksPerSecond / track.TimeScale))) : 0;
        var moved = begins + Here(ticks) - earlier;
        if (moved < 0 || (!isLong && moved > uint.MaxValue)) return false;
        if (isLong) BinaryPrimitives.WriteInt64BigEndian(time[4..], moved);
        else BinaryPrimitives.WriteUInt32BigEndian(time[4..], (uint)moved);

        var first = true;
        for (var (at, length) = LiveMp4Box.Place(fragment, "trun"); length > 0; (at, length) = LiveMp4Box.Place(fragment, "trun", at + length))
        {
            var body = fragment.Slice(at + LiveMp4Box.HeaderBytes, length - LiveMp4Box.HeaderBytes);
            var run = Run.Of(body)!.Value;
            if (earlier > 0 && run.Has(HasShown))
                for (var i = 0; i < run.Count; i++) BinaryPrimitives.WriteInt32BigEndian(body[run.ShownAt(i)..], (int)(run.Shown(body, i) + earlier));
            // Later explicit offsets still point at the original payload; implicit runs already
            // follow the enlarged first sample.
            if (!first && _setsDue && run.Has(HasDataOffset))
            {
                var data = BinaryPrimitives.ReadInt32BigEndian(body[8..]);
                if (data >= moof.Length + LiveMp4Box.HeaderBytes)
                    BinaryPrimitives.WriteInt32BigEndian(body[8..], data + track.ParameterSets.Length);
            }
            // Only where the media begins with this picture, right behind this box.
            if (first && canInject && run.Count > 0 && run.Has(HasSize) && run.Has(HasDataOffset)
                && BinaryPrimitives.ReadInt32BigEndian(body[8..]) == moof.Length + LiveMp4Box.HeaderBytes)
            {
                var size = body[run.SizeAt(0)..];
                var bytes = BinaryPrimitives.ReadUInt32BigEndian(size);
                if (bytes <= uint.MaxValue - track.ParameterSets.Length)
                {
                    BinaryPrimitives.WriteUInt32BigEndian(size, bytes + (uint)track.ParameterSets.Length);
                    _setsDue = true;
                }
            }
            first = false;
        }
        return true;
    }

    /// <summary>A run of samples: what it says of each, and where.</summary>
    private readonly record struct Run(uint Flags, bool IsSigned, int Count, int From, int Each)
    {
        public bool Has(uint flag) => (Flags & flag) != 0;
        private static int Bytes(uint flags, uint flag) => (flags & flag) != 0 ? 4 : 0;
        public int SizeAt(int sample) => From + sample * Each + Bytes(Flags, HasLength);
        public int ShownAt(int sample) => SizeAt(sample) + Bytes(Flags, HasSize) + Bytes(Flags, HasFlags);
        public long Shown(ReadOnlySpan<byte> body, int sample)
            => IsSigned ? BinaryPrimitives.ReadInt32BigEndian(body[ShownAt(sample)..]) : BinaryPrimitives.ReadUInt32BigEndian(body[ShownAt(sample)..]);

        public static Run? Of(ReadOnlySpan<byte> body)
        {
            if (body.Length < 8) return null;
            var flags = BinaryPrimitives.ReadUInt32BigEndian(body) & 0xFFFFFF;
            var count = BinaryPrimitives.ReadUInt32BigEndian(body[4..]);
            var from = 8 + Bytes(flags, HasDataOffset) + Bytes(flags, HasFirstFlags);
            var each = Bytes(flags, HasLength) + Bytes(flags, HasSize) + Bytes(flags, HasFlags) + Bytes(flags, HasShown);
            return count > int.MaxValue || from + (long)count * each > body.Length ? null : new(flags, body[0] != 0, (int)count, from, each);
        }
    }
}
