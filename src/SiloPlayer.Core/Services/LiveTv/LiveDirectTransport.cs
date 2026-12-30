using static SiloPlayer.Core.Services.LiveTv.LiveTsRetimer;

namespace SiloPlayer.Core.Services.LiveTv;

/// <summary>What a decoder has to handle, independent of the program number and track PIDs.</summary>
public readonly record struct LiveDirectFormat(byte Video, byte Audio);

/// <summary>A place a fresh decoder can start, with the program tables it needs before the picture.</summary>
public readonly record struct LiveDirectCut(int Offset, double Seconds, byte[] Tables);

/// <summary>
/// Reads the first program of one response, after retiming and before any bytes go to the player.
/// There is no playlist. The video clock gives the moving edge, and random access pictures give the
/// boundaries of the pieces kept for rewind. Never wait for the next boundary to deliver a picture.
/// </summary>
public sealed class LiveDirectTransport(long firstTicks)
{
    private const int PacketSize = 188;
    private readonly Table _programs = new(), _map = new();
    private int _mapPid = -1, _videoPid = -1;
    private byte[] _tables = [];
    private readonly List<LiveDirectCut> _cuts = [];
    private long? _last, _cut;
    private (int Offset, long Ticks, byte[] Tables)? _candidate;
    private ulong _prefix;
    private bool _sps, _pps, _sliceHeader;
    private long _frame = TicksPerSecond / 25;
    private readonly byte[] _cc = new byte[PacketSize + 104];
    private int _held;

    public LiveDirectFormat? Format { get; private set; }
    public bool HasCaptions { get; private set; }
    public long EndTicks => _last + _frame ?? firstTicks;
    public double End => EndTicks / (double)TicksPerSecond;
    public bool HasPicture => _last != null;

    /// <summary>Offsets are relative to this batch, negative for a PES confirmed in a later batch. The list is reused.</summary>
    public IReadOnlyList<LiveDirectCut> Scan(ReadOnlySpan<byte> bytes)
    {
        _cuts.Clear();
        for (var offset = 0; offset + PacketSize <= bytes.Length; offset += PacketSize)
        {
            var packet = bytes.Slice(offset, PacketSize);
            if (packet[0] != 0x47 || (packet[1] & 0x80) != 0 || (packet[3] & 0xD0) != 0x10) continue;
            var pid = (packet[1] & 31) << 8 | packet[2];
            if (pid != _videoPid && pid != _mapPid && pid != 0) continue;
            var start = (packet[1] & 0x40) != 0;
            var at = (packet[3] & 0x20) == 0 ? 4 : 5 + packet[4];
            if (at >= PacketSize) continue;
            var payload = packet[at..];
            if (pid == 0)
            {
                if (_programs.Push(packet, start, payload) is { Length: >= 12 } pat && pat[0] == 0)
                    for (var p = 8; p + 4 <= pat.Length - 4; p += 4)
                    {
                        if (pat[p] == 0 && pat[p + 1] == 0) continue;
                        _mapPid = (pat[p + 2] & 31) << 8 | pat[p + 3];
                        break;
                    }
                continue;
            }
            if (pid == _mapPid)
            {
                if (_map.Push(packet, start, payload) is { Length: >= 16 } pmt && pmt[0] == 2) ProgramMap(pmt);
                continue;
            }
            if (start)
            {
                _candidate = null;
                if (payload.Length < 9 || 9 + payload[8] > payload.Length) continue;
                payload = payload[(9 + payload[8])..];
                if (FirstPicture(packet) is { } pts)
                {
                    // The PTS wraps after about 26 hours. B pictures can be earlier than the last one.
                    const long period = 1L << 33;
                    var previous = _last ?? firstTicks;
                    pts += (previous - pts + period / 2) & -period;
                    if (pts - previous is > 0 and <= TicksPerSecond / 10) _frame = pts - previous;
                    _last = Math.Max(previous, pts);
                    if (_cut == null || pts - _cut >= TicksPerSecond * 0.95)
                    {
                        _candidate = (offset, pts, _tables);
                        _prefix = ulong.MaxValue;
                        _sps = _pps = _sliceHeader = false;
                    }
                }
            }
            // The server chooses the first picture. Later starts need a random access flag or
            // an independent coded picture, which may follow many packets of SEI and headers.
            if (_candidate is { } cut)
            {
                var indicated = _cut == null || at >= 6 && (packet[5] & 0x40) != 0;
                var independent = indicated ? true : RandomAccess(payload);
                if (independent == true)
                {
                    _cut = cut.Ticks;
                    _cuts.Add(new(cut.Offset, cut.Ticks / (double)TicksPerSecond, cut.Tables));
                }
                if (independent != null) _candidate = null;
            }
            if (!HasCaptions) Captions(payload);
        }
        if (_candidate is { } pending)
            _candidate = pending.Offset < int.MinValue + bytes.Length ? null : (pending.Offset - bytes.Length, pending.Ticks, pending.Tables);
        return _cuts;
    }

    /// <summary>Null until the first coded picture, false if that picture needs a reference.</summary>
    private bool? RandomAccess(ReadOnlySpan<byte> bytes)
    {
        // Keep the low six elementary-stream bytes across packet boundaries, excluding TS headers.
        var codec = Format?.Video;
        foreach (var value in bytes)
        {
            // A non-IDR entry point needs the parameter sets and an I slice starting at
            // macroblock zero. Their unsigned Exp-Golomb codes are 1 then 011 (2) or 0001000 (7).
            if (_sliceHeader) return (value & 0xf0) == 0xb0 || value == 0x88;
            _prefix = (_prefix << 8) | value;
            if (codec == 0x02 && ((_prefix >> 16) & 0xffffffff) == 0x00000100)
                return (value & 0x38) == 8; // MPEG-2 I picture
            if ((_prefix & 0xffffff00) != 0x00000100) continue;
            if (codec == 0x1b)
            {
                switch (value & 31)
                {
                    case 7: _sps = true; break;
                    case 8: _pps = true; break;
                    case 1 when _sps && _pps: _sliceHeader = true; break;
                    case >= 1 and <= 5: return (value & 31) == 5;
                }
            }
            if (codec == 0x24 && ((value >> 1) & 63) <= 31) return ((value >> 1) & 63) is >= 16 and <= 21;
        }
        return null;
    }

    private void ProgramMap(ReadOnlySpan<byte> pmt)
    {
        var at = 12 + Length(pmt[10..]);
        byte video = 0, audio = 0;
        while (at + 5 <= pmt.Length - 4)
        {
            var entry = pmt[at..];
            var length = Length(entry[3..]);
            at += 5 + length;
            if (at > pmt.Length - 4) return;
            var type = entry[0] == 6 ? PrivateStream(entry.Slice(5, length)) : entry[0];
            if (video == 0 && type is 0x02 or 0x1b or 0x24)
            {
                video = type;
                _videoPid = (entry[1] & 31) << 8 | entry[2];
            }
            if (audio == 0) audio = type switch
            {
                3 or 4 => 4, // MPEG-1 and MPEG-2 layer II
                0x0f or 0x11 or 0x81 or 0x87 => type,
                _ => 0,
            };
        }
        if (video == 0) return;
        Format = new(video, audio);
        _tables = [.. _programs.Packets, .. _map.Packets];
    }

    private static byte PrivateStream(ReadOnlySpan<byte> descriptors)
    {
        while (descriptors.Length >= 2 && descriptors[1] + 2 <= descriptors.Length)
        {
            var data = descriptors.Slice(2, descriptors[1]);
            if (descriptors[0] == 5 && data.StartsWith("HEVC"u8)) return 0x24;
            if (descriptors[0] == 0x7c) return 0x0f;
            if (descriptors[0] == 0x6a || descriptors[0] == 5 && data.StartsWith("AC-3"u8)) return 0x81;
            if (descriptors[0] == 0x7a || descriptors[0] == 5 && data.StartsWith("EAC3"u8)) return 0x87;
            descriptors = descriptors[(data.Length + 2)..];
        }
        return 0;
    }

    private static int Length(ReadOnlySpan<byte> header) => (header[0] & 15) << 8 | header[1];

    /// <summary>PSI can span packets. Keep one section and the original packets for a later tune-in.</summary>
    private sealed class Table
    {
        private readonly byte[] _section = new byte[1024], _packets = new byte[16 * PacketSize];
        private int _have, _bytes;
        private byte[] _last = [];
        public ReadOnlySpan<byte> Packets => _packets.AsSpan(0, _bytes);

        public byte[]? Push(ReadOnlySpan<byte> packet, bool start, ReadOnlySpan<byte> payload)
        {
            if (start)
            {
                _have = _bytes = 0;
                var skip = 1 + payload[0];
                if (skip >= payload.Length) return null;
                payload = payload[skip..];
            }
            else if (_have == 0 || _bytes == _packets.Length) return null;
            packet.CopyTo(_packets.AsSpan(_bytes));
            _bytes += PacketSize;
            var take = Math.Min(_section.Length - _have, payload.Length);
            payload[..take].CopyTo(_section.AsSpan(_have));
            _have += take;
            if (_have < 3) return null;
            var total = 3 + Length(_section.AsSpan(1));
            if (total > _have) return null;
            _have = 0;
            var section = _section.AsSpan(0, total);
            if (total < 8 || (section[5] & 1) == 0 || section.SequenceEqual(_last)) return null;
            return _last = section.ToArray();
        }
    }

    /// <summary>A/53 cc_data can cross a packet boundary. A synthetic mpv track alone proves nothing.</summary>
    private void Captions(ReadOnlySpan<byte> payload)
    {
        payload.CopyTo(_cc.AsSpan(_held));
        var bytes = _cc.AsSpan(0, _held + payload.Length);
        while (true)
        {
            var at = bytes.IndexOf("GA94\x03"u8);
            if (at < 0)
            {
                bytes = bytes[Math.Max(0, bytes.Length - 4)..];
                break;
            }
            bytes = bytes[at..];
            if (bytes.Length < 7) break;
            var end = 7 + 3 * (bytes[5] & 31);
            if (bytes.Length <= end) break;
            if ((bytes[5] & 0x40) != 0 && bytes[end] == 0xff)
                for (var i = 7; i < end; i += 3)
                {
                    // A valid 608 pair on either field, excluding padding and digital (708) data.
                    if (bytes[i] is 0xfc or 0xfd && ((bytes[i + 1] | bytes[i + 2]) & 0x7f) != 0)
                    {
                        HasCaptions = true;
                        return;
                    }
                }
            bytes = bytes[(end + 1)..];
        }
        bytes.CopyTo(_cc);
        _held = bytes.Length;
    }
}
