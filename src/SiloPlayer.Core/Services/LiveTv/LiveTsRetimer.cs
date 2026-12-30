using System.Buffers;

namespace SiloPlayer.Core.Services.LiveTv;

/// <summary>
/// Moves the timestamps of one transport stream segment onto the continuous timeline while it is
/// copied: the presentation and decode times of every track, and the clock reference, all by the same
/// offset, so sound and picture stay together. Nothing else changes, the length included. Packets may
/// arrive split in any way.
/// </summary>
/// <param name="offset">What the segment's run is moved by, when that is known.</param>
/// <param name="learn">Told the first picture's time when it is not; answers the offset, or null to leave the segment as it is.</param>
public sealed class LiveTsRetimer(long? offset, Func<long, long?> learn) : ILiveRetimer
{
    public const long TicksPerSecond = 90_000;
    private const int PacketSize = 188;
    private const long TickMask = (1L << 33) - 1;
    // The first picture is in the segment's first packets. Without one in this much there is none to find.
    private const int MaxHeldBytes = 4 * 1024 * 1024;

    private readonly byte[] _split = new byte[PacketSize];
    private int _splitLength;
    // Packets that wait for the first picture's time: sound can come before it.
    private ArrayBufferWriter<byte>? _held;
    private long? _offset = offset;
    private bool _asItIs;

    /// <summary>Some of the segment could not be put on the timeline and went out with the times it had.</summary>
    public bool Failed { get; private set; }

    public void Write(ReadOnlySpan<byte> input, IBufferWriter<byte> output)
    {
        if (_splitLength > 0 && !_asItIs)
        {
            var take = Math.Min(PacketSize - _splitLength, input.Length);
            input[..take].CopyTo(_split.AsSpan(_splitLength));
            _splitLength += take;
            input = input[take..];
            if (_splitLength < PacketSize) return;
            _splitLength = 0;
            Packets(_split, output);
        }
        if (_asItIs)
        {
            output.Write(input);
            return;
        }
        var whole = input.Length - input.Length % PacketSize;
        if (whole > 0) Packets(input[..whole], output);
        var rest = input[whole..];
        if (rest.Length == 0) return;
        if (_asItIs) output.Write(rest);
        else
        {
            rest.CopyTo(_split);
            _splitLength = rest.Length;
        }
    }

    /// <summary>The segment is over: what was held goes out.</summary>
    public void Complete(IBufferWriter<byte> output)
    {
        if (_held != null) GiveUp(output);
        if (_splitLength > 0)
        {
            // The segment ends inside a packet.
            output.Write(_split.AsSpan(0, _splitLength));
            _splitLength = 0;
        }
    }

    private void Packets(ReadOnlySpan<byte> packets, IBufferWriter<byte> output)
    {
        for (var at = 0; at < packets.Length; at += PacketSize)
        {
            if (_asItIs)
            {
                output.Write(packets[at..]);
                return;
            }
            var packet = packets.Slice(at, PacketSize);
            if (packet[0] != 0x47)
            {
                GiveUp(output);
                output.Write(packets[at..]);
                return;
            }
            if (_offset == null && FirstPicture(packet) is { } picture)
            {
                _offset = learn(picture);
                if (_offset == null)
                {
                    GiveUp(output);
                    output.Write(packets[at..]);
                    return;
                }
                if (_held != null)
                {
                    for (var held = 0; held < _held.WrittenCount; held += PacketSize) Move(_held.WrittenSpan.Slice(held, PacketSize), output);
                    _held = null;
                }
            }
            if (_offset != null)
            {
                Move(packet, output);
                continue;
            }
            _held ??= new(64 * 1024);
            _held.Write(packet);
            if (_held.WrittenCount >= MaxHeldBytes) GiveUp(output);
        }
    }

    private void GiveUp(IBufferWriter<byte> output)
    {
        Failed = true;
        _asItIs = true;
        if (_held == null) return;
        output.Write(_held.WrittenSpan);
        _held = null;
    }

    private void Move(ReadOnlySpan<byte> packet, IBufferWriter<byte> output)
    {
        var target = output.GetSpan(PacketSize)[..PacketSize];
        packet.CopyTo(target);
        Move(target);
        output.Advance(PacketSize);
    }

    private void Move(Span<byte> packet)
    {
        var shift = _offset!.Value;
        if ((packet[3] & 0x20) != 0 && packet[4] >= 7)
        {
            var clocks = packet[5];
            if ((clocks & 0x10) != 0) MoveClock(packet.Slice(6, 6), shift);
            // The original clock reference comes after the clock reference when both are there.
            var original = (clocks & 0x10) != 0 ? 12 : 6;
            if ((clocks & 0x08) != 0 && packet[4] >= original + 1) MoveClock(packet.Slice(original, 6), shift);
        }
        if (Header(packet) is not { } header) return;
        // Times that would lie in the next packet: no muxer splits them, and half a time cannot be moved.
        if (packet.Length < header.Times + 5 * header.Count)
        {
            Failed = true;
            return;
        }
        for (var i = 0; i < header.Count; i++)
        {
            var time = packet.Slice(header.Times + 5 * i, 5);
            WriteTime(time, ReadTime(time) + shift);
        }
    }

    /// <summary>The presentation time of a picture that begins in this packet.</summary>
    internal static long? FirstPicture(ReadOnlySpan<byte> packet)
        => Header(packet) is { IsPicture: true } header && packet.Length >= header.Times + 5 ? ReadTime(packet.Slice(header.Times, 5)) : null;

    private readonly record struct PesHeader(bool IsPicture, int Times, int Count);

    /// <summary>The start of a picture or a piece of sound in this packet, when it carries times.</summary>
    private static PesHeader? Header(ReadOnlySpan<byte> packet)
    {
        // Damaged, no start of anything here, scrambled, or no payload.
        if ((packet[1] & 0xC0) != 0x40 || (packet[3] & 0xD0) != 0x10) return null;
        var at = (packet[3] & 0x20) != 0 ? 5 + packet[4] : 4;
        if (at + 9 > packet.Length || packet[at] != 0 || packet[at + 1] != 0 || packet[at + 2] != 1) return null;
        var stream = packet[at + 3];
        // Kinds of stream without the header that holds times.
        if (stream is 0xBC or 0xBE or 0xBF or 0xF0 or 0xF1 or 0xF2 or 0xF8 or 0xFF || (packet[at + 6] & 0xC0) != 0x80) return null;
        var count = (packet[at + 7] >> 6) switch { 2 => 1, 3 => 2, _ => 0 };
        return count == 0 ? null : new(stream is >= 0xE0 and <= 0xEF, at + 9, count);
    }

    internal static long ReadTime(ReadOnlySpan<byte> time)
        => ((long)(time[0] >> 1 & 7) << 30) | ((long)time[1] << 22) | ((long)(time[2] >> 1) << 15) | ((long)time[3] << 7) | (long)(time[4] >> 1);

    /// <summary>Writes the 33 bits and keeps the marker bits around them.</summary>
    internal static void WriteTime(Span<byte> time, long ticks)
    {
        ticks &= TickMask;
        time[0] = (byte)(time[0] & 0xF1 | (int)(ticks >> 29) & 0x0E);
        time[1] = (byte)(ticks >> 22);
        time[2] = (byte)(time[2] & 1 | (int)(ticks >> 14) & 0xFE);
        time[3] = (byte)(ticks >> 7);
        time[4] = (byte)(time[4] & 1 | (int)(ticks << 1) & 0xFE);
    }

    internal static long ReadClock(ReadOnlySpan<byte> clock)
        => ((long)clock[0] << 25) | ((long)clock[1] << 17) | ((long)clock[2] << 9) | ((long)clock[3] << 1) | (long)(clock[4] >> 7);

    /// <summary>Moves the 90 kHz part of a clock reference; its 27 MHz rest stays.</summary>
    private static void MoveClock(Span<byte> clock, long shift)
    {
        var ticks = (ReadClock(clock) + shift) & TickMask;
        clock[0] = (byte)(ticks >> 25);
        clock[1] = (byte)(ticks >> 17);
        clock[2] = (byte)(ticks >> 9);
        clock[3] = (byte)(ticks >> 1);
        clock[4] = (byte)(clock[4] & 0x7F | (int)(ticks & 1) << 7);
    }
}
