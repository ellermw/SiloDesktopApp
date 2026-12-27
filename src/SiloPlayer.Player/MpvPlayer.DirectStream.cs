using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SiloPlayer.Core.Models.Playback;
using static SiloPlayer.Player.MpvInterop;

[assembly: InternalsVisibleTo("SiloPlayer.Tests")]

namespace SiloPlayer.Player;

public sealed partial class MpvPlayer
{
    private DirectOpen? _directOpen;
    private DirectRequest? _directRequest;
    private double _directDuration;
    internal Func<HttpMessageHandler>? DirectHttpHandlerFactory { get; set; }
    private sealed class DirectRequest(string url)
    {
        public readonly string Key = "silo-direct://" + Guid.NewGuid().ToString("N");
        public readonly string Url = url;
        /// <summary>This load's handler (a direct session's gateway handler); null uses <see cref="DirectHttpHandlerFactory"/>.</summary>
        // Not a constructor parameter: tests build this class by reflection with the URL alone.
        public Func<HttpMessageHandler>? HandlerFactory { get; init; }
        public Uri? ServerOrigin { get; init; }
        public volatile bool Failed;
        public volatile bool Settled;
        public readonly DirectTrackRefresh Refresh = new();
        public int FailureReported;
        public DirectHttpReader? Reader;
    }

    // Owned by the event thread: the direct load mpv most recently started.
    private DirectRequest? _directStarted;

    /// <summary>
    /// A paused reader may wait out a failing source only for a file that has
    /// shown its picture at the current position. Until then a load or a seek
    /// is waiting on its bytes and must still fail in bounded time. mpv
    /// reports END_FILE for the outgoing file before START_FILE for the next,
    /// so a late event from the outgoing file cannot settle its replacement.
    /// </summary>
    private void ObserveDirectPlayback(int eventId)
    {
        var request = Volatile.Read(ref _directRequest);
        switch (eventId)
        {
            case MPV_EVENT_START_FILE: _directStarted = request; break;
            case MPV_EVENT_END_FILE: _directStarted = null; break;
        }
        if (request != null)
            request.Settled = eventId == MPV_EVENT_PLAYBACK_RESTART && ReferenceEquals(_directStarted, request);
    }

    /// <summary>
    /// An embedded track change can queue a refresh behind a read without a
    /// SEEK event. Bound retries during submission and for any read already
    /// in progress when it completes. The reader never takes the writer's lock.
    /// </summary>
    internal sealed class DirectTrackRefresh
    {
        private int _submitting, _generation;
        public int Generation => Volatile.Read(ref _generation);
        public bool BlocksRead(int startedAt) => Volatile.Read(ref _submitting) != 0 || startedAt != Generation;

        public void Submit(Func<int> write)
        {
            Interlocked.Increment(ref _submitting);
            try
            {
                if (write() >= 0) Interlocked.Increment(ref _generation);
            }
            finally { Interlocked.Decrement(ref _submitting); }
        }
    }

    private void SetNativeTrack(string name, string value)
    {
        int Write() => mpv_set_property_string(_mpvHandle, name, value);
        if (IsPaused && Volatile.Read(ref _directRequest) is { Settled: true } request &&
            int.TryParse(value, out var id) && id > 0 && GetPropertyDouble(name) != id &&
            IsEmbeddedTrack(name == "aid" ? "audio" : "sub", id))
            request.Refresh.Submit(Write);
        else
            Write();
    }

    private bool IsEmbeddedTrack(string type, int id)
    {
        var count = GetPropertyDouble("track-list/count");
        for (var i = 0; i < count; i++)
        {
            var prefix = $"track-list/{i}/";
            if (GetPropertyDouble(prefix + "id") == id && GetPropertyText(prefix + "type") == type)
                return GetPropertyText(prefix + "external") == "no";
        }
        return false;
    }

    private bool ReportDirectStreamFailure(long? playlistEntryId = null)
    {
        long? generation;
        lock (_ownedInputGate)
        {
            var request = Volatile.Read(ref _directRequest);
            if (request?.Failed != true) return false;
            if (playlistEntryId is { } entry && _ownedInput is { } input && input.EntryId != entry) return false;
            if (Interlocked.Exchange(ref request.FailureReported, 1) != 0) return true;
            generation = _ownedInput?.FileGeneration;
        }
        if (generation is { } fileGeneration)
            InvokeSafely(OwnedInputFailed, (fileGeneration, PlaybackRouteFailure.DirectTransport), nameof(OwnedInputFailed));
        InvokeSafely(DirectStreamError, "Direct stream could not recover its byte reads.", nameof(DirectStreamError));
        return true;
    }

    private string PrepareNativeDirectInput(string url, Func<HttpMessageHandler>? handlerFactory, Uri? serverOrigin)
    {
        if (_directOpen == null)
        {
            _directOpen = OpenDirect;
            using var lease = EnterNative();
            if (!lease.Active) throw new ObjectDisposedException(nameof(MpvPlayer));
            if (mpv_stream_cb_add_ro(_mpvHandle, "silo-direct", IntPtr.Zero, _directOpen) < 0)
                throw new InvalidOperationException("Cannot register direct file reader.");
        }
        var request = new DirectRequest(url) { HandlerFactory = handlerFactory, ServerOrigin = serverOrigin };
        Volatile.Write(ref _directRequest, request);
        Volatile.Write(ref _directDuration, 0);
        return request.Key;
    }

    /// <summary>
    /// True while mpv's current file is the input submitted for <paramref name="url"/>.
    /// A signed direct load reaches mpv as its per-load silo-direct key, never the URL.
    /// </summary>
    public bool IsCurrentInput(string url)
    {
        var request = Volatile.Read(ref _directRequest);
        var input = request != null && request.Url == url ? request.Key : url;
        return GetPropertyText("path") == input;
    }

    private int OpenDirect(IntPtr userData, IntPtr uri, IntPtr info)
    {
        try
        {
            var request = Volatile.Read(ref _directRequest);
            if (request == null || Marshal.PtrToStringUTF8(uri) != request.Key) return -13;
            var reader = new DirectHttpReader(request.Url, () => Volatile.Read(ref _directDuration),
                request.HandlerFactory ?? DirectHttpHandlerFactory, _diagnostics, request.ServerOrigin);
            var context = new DirectContext(reader, request);
            reader.ViewerPaused = () => IsPaused && request.Settled && !request.Refresh.BlocksRead(context.ReadGeneration) &&
                ReferenceEquals(Volatile.Read(ref _directRequest), request);
            Volatile.Write(ref request.Reader, reader);
            var handle = GCHandle.Alloc(context);
            Marshal.StructureToPtr(new DirectInfo
            {
                Cookie = GCHandle.ToIntPtr(handle),
                Read = Marshal.GetFunctionPointerForDelegate(DirectReadCallback),
                Seek = Marshal.GetFunctionPointerForDelegate(DirectSeekCallback),
                Size = Marshal.GetFunctionPointerForDelegate(DirectSizeCallback),
                Close = Marshal.GetFunctionPointerForDelegate(DirectCloseCallback),
                Cancel = Marshal.GetFunctionPointerForDelegate(DirectCancelCallback),
            }, info, false);
            return 0;
        }
        catch { return -13; }
    }

    private sealed class DirectContext(DirectHttpReader reader, DirectRequest request)
    {
        public readonly DirectHttpReader Reader = reader;
        public readonly byte[] Buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        public int ReadGeneration;
        public int Read(int count)
        {
            ReadGeneration = request.Refresh.Generation;
            return Reader.Read(Buffer, count);
        }
        public long Fail() { if (!Reader.IsCanceled) request.Failed = true; return -1; }
    }
    private static DirectContext Context(IntPtr cookie) => (DirectContext)GCHandle.FromIntPtr(cookie).Target!;
    // Root every callback for the full native stream lifetime. Callbacks never
    // call mpv: only its own worker thread consumes these reads and seeks.
    // An exception crossing back into libmpv terminates the process, so every
    // callback contains its own failures.
    private static readonly DirectRead DirectReadCallback = (cookie, buffer, size) =>
    {
        DirectContext? context = null;
        try
        {
            context = Context(cookie);
            var count = context.Read((int)Math.Min(size, (ulong)context.Buffer.Length));
            Marshal.Copy(context.Buffer, 0, buffer, count);
            return count;
        }
        catch { return context?.Fail() ?? -1; }
    };
    private static readonly DirectSeek DirectSeekCallback = (cookie, position) =>
    {
        DirectContext? context = null;
        try { context = Context(cookie); return context.Reader.Seek(position); }
        catch { return context?.Fail() ?? -1; }
    };
    private static readonly DirectSize DirectSizeCallback = cookie =>
    {
        DirectContext? context = null;
        try { context = Context(cookie); return context.Reader.Length; }
        catch { return context?.Fail() ?? -1; }
    };
    private static readonly DirectClose DirectCloseCallback = cookie =>
    {
        try
        {
            var handle = GCHandle.FromIntPtr(cookie);
            var context = (DirectContext)handle.Target!;
            try { context.Reader.Dispose(); }
            catch { /* Closing a failed transport is best effort. */ }
            finally
            {
                try { ArrayPool<byte>.Shared.Return(context.Buffer); }
                finally { handle.Free(); }
            }
        }
        catch { }
    };
    private static readonly DirectClose DirectCancelCallback = cookie =>
    {
        try { Context(cookie).Reader.Cancel(); } catch { }
    };

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int DirectOpen(IntPtr data, IntPtr uri, IntPtr info);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate long DirectRead(IntPtr cookie, IntPtr buffer, ulong size);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate long DirectSeek(IntPtr cookie, long offset);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate long DirectSize(IntPtr cookie);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void DirectClose(IntPtr cookie);
    [StructLayout(LayoutKind.Sequential)] private struct DirectInfo
    {
        public IntPtr Cookie, Read, Seek, Size, Close, Cancel;
    }
    [DllImport("libmpv-2.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int mpv_stream_cb_add_ro(IntPtr handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string protocol, IntPtr data, DirectOpen open);
}
