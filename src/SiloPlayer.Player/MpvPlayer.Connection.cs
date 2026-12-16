using System.Runtime.InteropServices;
using static SiloPlayer.Player.MpvInterop;

namespace SiloPlayer.Player;

public sealed partial class MpvPlayer
{
    // Read one consistent node under the caller's native lease. Indexed paths through
    // seekable-ranges are not scalar properties on all bundled mpv builds.
    private static IEnumerable<(double Start, double End)> ReadSeekableRanges(IntPtr handle)
    {
        if (mpv_get_property_node(handle, "demuxer-cache-state", MPV_FORMAT_NODE, out var state) < 0)
            yield break;
        try
        {
            var ranges = CacheField(state, "seekable-ranges");
            if (ranges.Format != MPV_FORMAT_NODE_ARRAY || ranges.Value == 0) yield break;
            var list = Marshal.PtrToStructure<MpvNodeList>(new IntPtr(ranges.Value));
            if (list.Values == IntPtr.Zero) yield break;
            for (var i = 0; i < list.Count; i++)
            {
                var range = Marshal.PtrToStructure<MpvNode>(IntPtr.Add(list.Values, i * Marshal.SizeOf<MpvNode>()));
                var first = CacheField(range, "start");
                var last = CacheField(range, "end");
                if (first.Format != MPV_FORMAT_DOUBLE || last.Format != MPV_FORMAT_DOUBLE) continue;
                var start = BitConverter.Int64BitsToDouble(first.Value);
                var end = BitConverter.Int64BitsToDouble(last.Value);
                if (double.IsFinite(start) && double.IsFinite(end) && end >= start)
                    yield return (start, end);
            }
        }
        finally { mpv_free_node_contents(ref state); }
    }

    private static MpvNode CacheField(MpvNode map, string key)
    {
        if (map.Format != MPV_FORMAT_NODE_MAP || map.Value == 0) return default;
        var fields = Marshal.PtrToStructure<MpvNodeList>(new IntPtr(map.Value));
        if (fields.Keys == IntPtr.Zero || fields.Values == IntPtr.Zero) return default;
        for (var i = 0; i < fields.Count; i++)
        {
            if (Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(fields.Keys, i * IntPtr.Size)) == key)
                return Marshal.PtrToStructure<MpvNode>(IntPtr.Add(fields.Values, i * Marshal.SizeOf<MpvNode>()));
        }
        return default;
    }

    /// <summary>Network bytes for this media reader, independent of API/subtitle requests.</summary>
    public (long? Bytes, double? InputBytesPerSecond, double BufferedSeconds, double? SinceLastByteMs, bool TransportFailing, bool Seeking) ReadMediaNetworkObservation()
    {
        var reader = Volatile.Read(ref _directRequest)?.Reader;
        double? rate = null;
        using var lease = EnterNative();
        // mpv documents this as a network-layer estimate over the last second. Missing is unknown, never zero.
        if (lease.Active && mpv_get_property_int(_mpvHandle, "demuxer-cache-state/raw-input-rate", MPV_FORMAT_INT64, out var bytesPerSecond) == 0)
            rate = Math.Max(0, bytesPerSecond);
        var buffered = lease.Active && mpv_get_property_double(_mpvHandle, "demuxer-cache-duration", MPV_FORMAT_DOUBLE, out var cached) == 0 && double.IsFinite(cached)
            ? Math.Max(0, cached) : double.NaN;
        return (reader?.MediaBytesReceived, rate, buffered,
            reader?.SinceLastMediaByteMs, Volatile.Read(ref _directRequest)?.Failed == true, GetPropertyFlag("seeking"));
    }
}
