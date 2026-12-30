using System.Runtime.InteropServices;
using System.Text;
using static SiloPlayer.Player.MpvInterop;

namespace SiloPlayer.Player;

/// <summary>A picture of the video, opaque BGRA without padding between its rows.</summary>
public sealed record MpvVideoFrame(byte[] Pixels, int Width, int Height);

public sealed partial class MpvPlayer
{
    /// <summary>
    /// The options of a live channel's file. mpv puts them back when the file ends, so none of them
    /// reaches a library title. The relay gives the stream one continuous timeline, which is the
    /// playlist's own: it must not be moved to zero. Where to start is the playlist's to say. An end is
    /// a failure the player acts on, not a frame to hold.
    /// </summary>
    internal static readonly IReadOnlyList<(string Name, string Value)> LiveFileOptions =
    [
        ("rebase-start-time", "no"),
        ("demuxer-lavf-o", "prefer_x_start=1"),
        ("demuxer-max-bytes", "128MiB"),
        // The rewind window lives on the server. What is kept here makes a short way back instant.
        ("demuxer-max-back-bytes", "256MiB"),
        ("demuxer-readahead-secs", "30"),
        ("cache-secs", "30"),
        ("cache-pause-initial", "no"),
        ("cache-pause-wait", "0.5"),
        ("keep-open", "no"),
        // The relay is on this machine and does the retrying: an address that is gone stays gone.
        ("stream-lavf-o", "reconnect=0"),
        // The captions inside the picture are its only subtitles. They are decoded from the start, for finding
        // them later would read the stream anew; the controls draw them, when the viewer wants them.
        ("sub-create-cc-track", "yes"),
        ("sid", "1"),
        ("sub-visibility", "no"),
        ("sub-delay", "0"),
    ];

    // The first video and sound are the ones the server checked. Rewind belongs to the relay
    // and can be forbidden altogether. Never let mpv create an ever-growing copy of the stream.
    internal static readonly IReadOnlyList<(string Name, string Value)> DirectLiveFileOptions =
    [
        .. LiveFileOptions.Where(option => option.Name is not ("demuxer-lavf-o" or "demuxer-max-back-bytes" or "sid")),
        ("demuxer-lavf-analyzeduration", "0.25"),
        ("demuxer-lavf-o", "merge_pmt_versions=1"),
        ("demuxer-max-back-bytes", "0"),
        ("cache-on-disk", "no"),
        ("vid", "1"),
        ("aid", "1"),
        ("sid", "no"),
    ];

    /// <summary>Each value by its length in bytes, so no character of it can be taken for a separator.</summary>
    internal static string FileOptions(IEnumerable<(string Name, string Value)> options)
        => string.Join(',', options.Select(option =>
            FormattableString.Invariant($"{option.Name}=%{Encoding.UTF8.GetByteCount(option.Value)}%{option.Value}")));

    /// <summary>Replaces what plays with a live channel's relay.</summary>
    /// <param name="load">Names this load in <see cref="OwnedInputFailed"/>.</param>
    public void LoadLive(string url, long load, bool direct = false)
    {
        ThrowIfNotInitialized();
        SubmitSubtitleFileTransition(() =>
        {
            RotateLiveLogIfNeeded();
            ResetUpscalingForLoad();
            StartDiagnostics(direct: false, 0);
            SetProperty("network-timeout", "30");
            // The account's token is none of the channel's.
            SetNativeString("http-header-fields", "");
            Volatile.Write(ref _directRequest, null);
            var options = direct ? DirectLiveFileOptions : LiveFileOptions;
            if (!CommandCore(["loadfile", url, "replace", "-1", FileOptions(options)], load))
                InvokeSafely(OwnedInputFailed, (load, SiloPlayer.Core.Models.Playback.PlaybackRouteFailure.MediaLoad), nameof(OwnedInputFailed));
        });
    }

    /// <summary>The synthetic CC track can come after any number of DVB subtitle streams.</summary>
    public void SelectLiveCaptions()
    {
        if (CaptionTrack(GetEmbeddedSubtitleTracks()) is { } id)
            SetNativeString("file-local-options/sid", id.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    internal static int? CaptionTrack(IEnumerable<NativeSubtitleTrack> tracks) =>
        tracks.FirstOrDefault(track => track.Codec is "eia_608" or "eia_708" or "cc_dec")?.Id;

    /// <summary>How long a rebuffering live picture waits for: file-local, as the rest of the live options.</summary>
    public void SetLiveRefill(double seconds)
        => SetNativeString("file-local-options/cache-pause-wait", seconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>
    /// Copies the picture on screen, without the controls, at most <paramref name="maximumWidth"/> wide.
    /// Null when there is none. It waits for mpv: not for the UI thread.
    /// </summary>
    public MpvVideoFrame? CaptureVideoFrame(int maximumWidth)
    {
        using var lease = EnterNative();
        if (!lease.Active) return null;
        var arguments = new[] { "screenshot-raw", "video" };
        var pointers = new IntPtr[arguments.Length + 1];
        try
        {
            for (var i = 0; i < arguments.Length; i++) pointers[i] = Marshal.StringToCoTaskMemUTF8(arguments[i]);
            if (mpv_command_ret(_mpvHandle, pointers, out var result) < 0) return null;
            try { return ReadFrame(result, maximumWidth); }
            finally { mpv_free_node_contents(ref result); }
        }
        finally
        {
            foreach (var pointer in pointers)
                if (pointer != IntPtr.Zero) Marshal.FreeCoTaskMem(pointer);
        }
    }

    private static MpvVideoFrame? ReadFrame(MpvNode result, int maximumWidth)
    {
        const int byteArray = 9;
        if (result.Format != MPV_FORMAT_NODE_MAP || result.Value == 0) return null;
        var list = Marshal.PtrToStructure<MpvNodeList>(new IntPtr(result.Value));
        long width = 0, height = 0, stride = 0;
        IntPtr data = 0;
        long size = 0;
        string? format = null;
        for (var index = 0; index < list.Count; index++)
        {
            var value = Marshal.PtrToStructure<MpvNode>(IntPtr.Add(list.Values, index * Marshal.SizeOf<MpvNode>()));
            switch (Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(list.Keys, index * IntPtr.Size)))
            {
                case "w" when value.Format == MPV_FORMAT_INT64: width = value.Value; break;
                case "h" when value.Format == MPV_FORMAT_INT64: height = value.Value; break;
                case "stride" when value.Format == MPV_FORMAT_INT64: stride = value.Value; break;
                case "format" when value.Format == MPV_FORMAT_STRING: format = Marshal.PtrToStringUTF8(new IntPtr(value.Value)); break;
                case "data" when value.Format == byteArray && value.Value != 0:
                    // struct mpv_byte_array { void *data; size_t size; }
                    data = Marshal.ReadIntPtr(new IntPtr(value.Value));
                    size = Marshal.ReadInt64(new IntPtr(value.Value), IntPtr.Size);
                    break;
            }
        }
        if (data == IntPtr.Zero || format is not ("bgr0" or "bgra") || width is <= 0 or > 16384 || height is <= 0 or > 16384
            || stride < width * 4 || size < stride * (height - 1) + width * 4) return null;
        unsafe { return Shrink(new ReadOnlySpan<byte>((void*)data, checked((int)size)), (int)width, (int)height, (int)stride, maximumWidth); }
    }

    /// <summary>Each pixel is the mean of a few of those it stands for: the picture is blurred afterwards.</summary>
    internal static MpvVideoFrame Shrink(ReadOnlySpan<byte> source, int width, int height, int stride, int maximumWidth)
    {
        const int samples = 3;
        var targetWidth = Math.Min(width, Math.Max(1, maximumWidth));
        var targetHeight = Math.Max(1, (int)Math.Round((double)height * targetWidth / width));
        var pixels = new byte[targetWidth * targetHeight * 4];
        for (var y = 0; y < targetHeight; y++)
            for (var x = 0; x < targetWidth; x++)
            {
                int blue = 0, green = 0, red = 0;
                for (var row = 0; row < samples; row++)
                {
                    var sy = (int)((y + (row + 0.5) / samples) * height / targetHeight);
                    for (var column = 0; column < samples; column++)
                    {
                        var from = Math.Min(sy, height - 1) * stride + Math.Min((int)((x + (column + 0.5) / samples) * width / targetWidth), width - 1) * 4;
                        blue += source[from];
                        green += source[from + 1];
                        red += source[from + 2];
                    }
                }
                var at = (y * targetWidth + x) * 4;
                pixels[at] = (byte)(blue / (samples * samples));
                pixels[at + 1] = (byte)(green / (samples * samples));
                pixels[at + 2] = (byte)(red / (samples * samples));
                pixels[at + 3] = 255;
            }
        return new(pixels, targetWidth, targetHeight);
    }
}
