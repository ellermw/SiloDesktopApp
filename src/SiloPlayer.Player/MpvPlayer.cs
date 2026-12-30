using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using SiloPlayer.Core.Models.Playback;
using static SiloPlayer.Player.MpvInterop;

namespace SiloPlayer.Player;

/// <summary>
/// High-level wrapper around libmpv. The app uses <see cref="InitializeWithWindow"/>:
/// mpv renders with vo=gpu-next/D3D11 into an owned window and draws the Silo OSC.
/// <see cref="Initialize"/> uses the software render API into a memory buffer
/// (<see cref="FrameReady"/>); it is kept as the headless native test harness.
/// </summary>
public sealed partial class MpvPlayer : IDisposable
{
    private IntPtr _mpvHandle;
    private IntPtr _renderCtx;
    private Thread? _eventThread;
    private Thread? _renderThread;
    private readonly object _nativeInitializationGate = new();
    private volatile bool _nativeReady;
    private volatile bool _disposed;

    // Render context creation artifacts (must be kept alive while render context exists)
    private GCHandle _apiTypePin;
    private IntPtr _createParamsPtr;

    // Update callback delegate (prevent GC collection)
    private MpvRenderUpdateFn? _updateCallbackDelegate;

    // Frame buffer
    private byte[]? _frameBuffer;
    private GCHandle _frameBufferPin;
    private int _renderWidth;
    private int _renderHeight;
    private int _stride;
    private readonly object _renderSizeLock = new();

    // Pre-allocated render params (reused every frame to avoid GC pressure)
    private int[] _renderSizeArr = new int[2];
    private GCHandle _renderSizePin;
    private long _renderStrideValue;
    private GCHandle _renderStridePin;

    // Signals from the update callback that a new frame is available
    private readonly ManualResetEventSlim _frameUpdateEvent = new(false);

    // ── Public properties ────────────────────────────────────────────────

    /// <summary>Current playback position in seconds.</summary>
    public double Position { get; private set; }

    /// <summary>Total duration of the current media in seconds.</summary>
    public double Duration { get; private set; }

    /// <summary>Whether playback is currently paused.</summary>
    public bool IsPaused { get; private set; } = true;

    /// <summary>True when mpv is paused waiting for the network cache to fill
    /// (the <c>paused-for-cache</c> property). Indicates rebuffering during
    /// streaming playback — distinct from user-initiated pause.</summary>
    public bool IsBufferingForCache { get; private set; }

    /// <summary>Fires when <c>paused-for-cache</c> state changes.</summary>
    public event Action<bool>? BufferingChanged;

    /// <summary>Whether a file is loaded and playing (not paused, not ended).</summary>
    public bool IsPlaying => !IsPaused && Duration > 0;

    // Invalidate menu snapshots without fetching the track-list node in the event pump.
    private long _trackListRevision;
    internal long TrackListRevision => Volatile.Read(ref _trackListRevision);

    // ── Events ───────────────────────────────────────────────────────────

    /// <summary>Fired when the playback position changes.</summary>
    public event Action<double>? PositionChanged;

    /// <summary>Fired when the media duration is known or changes.</summary>
    public event Action<double>? DurationChanged;

    /// <summary>Fired when the pause state changes.</summary>
    public event Action<bool>? PauseChanged;
    /// <summary>Fired when a Lua script sends a script-message (Lua -> Host).</summary>
    public event Action<string[]>? ScriptMessageReceived;

    /// <summary>Fired when mpv reports the file has ended.</summary>
    public event Action? PlaybackEnded;

    /// <summary>Fired when mpv's eof-reached property flips true.</summary>
    public event Action? EofReached;

    /// <summary>Fired when a file has been loaded and decoding starts.</summary>
    public event Action? FileLoaded;

    /// <summary>
    /// Fired when mpv has produced output after an initial load, seek, or
    /// buffering pause. For initial loads this is the native first-frame-ready
    /// boundary, which occurs after <see cref="FileLoaded"/>.
    /// </summary>
    public event Action? PlaybackRestarted;
    public event Action? Shutdown;

    /// <summary>Fired when a file fails to load or a playback error occurs (END_FILE with reason=error).</summary>
    public event Action<string>? PlaybackError;
    public event Action<string>? DirectStreamError;
    public event Action<(long FileGeneration, PlaybackRouteFailure Failure)>? OwnedInputFailed;
    private readonly object _ownedInputGate = new();
    private (long EntryId, long FileGeneration)? _ownedInput;

    /// <summary>Fired when an error occurs.</summary>
    public event Action<string>? Error;

    /// <summary>
    /// Fired from the render thread when a new frame has been rendered into the buffer.
    /// Args: (byte[] buffer, int width, int height, int stride).
    /// The buffer is valid only until the next frame render -- the subscriber must copy
    /// the data synchronously or dispatch a copy immediately.
    /// </summary>
    public event Action<byte[], int, int, int>? FrameReady;

    // ── Reply userdata IDs for observed properties ───────────────────────

    private const ulong UD_TIME_POS         = 1;
    private const ulong UD_DURATION         = 2;
    private const ulong UD_PAUSE            = 3;
    private const ulong UD_EOF_REACHED      = 4;
    private const ulong UD_PAUSED_FOR_CACHE = 5;
    private const ulong UD_TRACK_LIST       = 6;
    private const ulong UD_VOLUME = 7;
    private const ulong UD_SPEED = 8;
    private const ulong UD_MUTE = 11; // 9 and 10 observe video dynamic range.
    private double _observedVolume = double.NaN;
    private int _observedMute = -1; // No flag received yet.
    private double _observedSpeed = 1;

    internal double? LastObservedVolume
    {
        get
        {
            var value = Volatile.Read(ref _observedVolume);
            return double.IsFinite(value) ? value : null;
        }
    }
    internal bool? LastObservedMute => Volatile.Read(ref _observedMute) switch
    {
        -1 => null,
        0 => false,
        _ => true,
    };
    public double ObservedVolume => LastObservedVolume ?? 100;
    public double ObservedSpeed => Volatile.Read(ref _observedSpeed);

    private void ObserveTrackAndPlaybackControls()
    {
        mpv_observe_property(_mpvHandle, UD_TRACK_LIST, "track-list", MPV_FORMAT_NONE);
        mpv_observe_property(_mpvHandle, UD_VOLUME, "volume", MPV_FORMAT_DOUBLE);
        mpv_observe_property(_mpvHandle, UD_MUTE, "mute", MPV_FORMAT_FLAG);
        mpv_observe_property(_mpvHandle, UD_SPEED, "speed", MPV_FORMAT_DOUBLE);
        ObserveVideoDynamicRange();
    }

    // ── Initialization ───────────────────────────────────────────────────

    /// <summary>
    /// Creates the mpv instance with a software render context.
    /// No child window or video output driver is used -- frames are rendered to a memory buffer.
    /// </summary>
    /// <param name="renderWidth">Initial render width in physical pixels.</param>
    /// <param name="renderHeight">Initial render height in physical pixels.</param>
    public void Initialize(int renderWidth, int renderHeight)
        => InitializeNative(() => InitializeSoftware(renderWidth, renderHeight));

    private void InitializeNative(Action configure)
    {
        lock (_nativeInitializationGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_mpvHandle != IntPtr.Zero)
                throw new InvalidOperationException("MpvPlayer is already initialized.");

            _mpvHandle = mpv_create();
            if (_mpvHandle == IntPtr.Zero)
                throw new InvalidOperationException("mpv_create() returned null.");
            try
            {
                configure();
                _nativeReady = true;
            }
            catch
            {
                // Only the cleanup worker may destroy even a partially initialized handle.
                Dispose();
                throw;
            }
        }
    }

    private void InitializeSoftware(int renderWidth, int renderHeight)
    {
        // Hardware decode back to auto-copy
        SetOption("hwdec", "auto-copy");

        // Disable mpv's on-screen controller and input — we handle everything in XAML
        SetOption("osc", "no");
        SetOption("osd-level", "0");
        SetOption("input-default-bindings", "no");
        SetOption("input-vo-keyboard", "no");

        // Player behavior
        SetOption("keep-open", "yes");
        SetOption("idle", "yes");

        // === High-bitrate / 4K remux buffering ===
        SetOption("cache", "yes");
        SetOption("ytdl", "no");
        // At 100 Mbps, 256 MiB is roughly 21 seconds of compressed media.
        // Do not hold first frame behind the rebuffer threshold.
        SetOption("demuxer-max-bytes", "256MiB");
        SetOption("demuxer-max-back-bytes", "64MiB");
        SetOption("demuxer-readahead-secs", "30");
        SetOption("cache-secs", "30");
        SetOption("cache-pause-initial", "no");
        SetOption("cache-pause-wait", "2");
        SetOption("stream-buffer-size", "1MiB");

        // === Network resilience ===
        SetOption("network-timeout", "30");
        SetOption("stream-lavf-o", "reconnect=1,reconnect_streamed=1,reconnect_delay_max=5");

        // === Seeking performance ===
        SetOption("hr-seek-framedrop", "yes");           // Drop frames during seek for speed
        SetOption("hr-seek", "default");                 // Commands choose exact vs keyframe seeking explicitly

        // === Audio — preserve full quality, no resampling ===
        SetOption("audio-channels", "auto-safe");        // Avoid unsafe HDMI layout assumptions
        SetOption("audio-samplerate", "0");              // No resampling — native sample rate
        SetOption("audio-pitch-correction", "no");       // No pitch correction artifacts
        SetOption("ad-lavc-downmix", "no");              // Never downmix — preserve all channels
        SetOption("replaygain", "no");                   // No volume normalization

        // === Video — preserve full quality ===
        SetOption("video-sync", "audio");
        SetOption("framedrop", "vo");
        SetOption("correct-downscaling", "yes");
        SetOption("deband", "no");



        // vo=libmpv is required when using the render API
        SetOption("vo", "libmpv");

        // Logging (production: status only, not verbose)
        var logPath = GetPlayerLogPath();
        Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
        RotateLogIfNeeded(logPath);
        SetOption("log-file", logPath);
        SetOption("msg-level", "all=warn");

        // Initialize mpv
        int err = mpv_initialize(_mpvHandle);
        if (err < 0)
            throw new InvalidOperationException($"mpv_initialize failed: {GetErrorString(err)}");

        // Create software render context
        CreateRenderContext();

        // Set update callback (fires from mpv's internal thread when a new frame is ready)
        _updateCallbackDelegate = OnRenderUpdate;
        var callbackPtr = Marshal.GetFunctionPointerForDelegate(_updateCallbackDelegate);
        mpv_render_context_set_update_callback(_renderCtx, callbackPtr, IntPtr.Zero);

        // Allocate frame buffer
        lock (_renderSizeLock)
        {
            _renderWidth = Math.Max(renderWidth, 1);
            _renderHeight = Math.Max(renderHeight, 1);
            _stride = _renderWidth * 4; // bgr0 = 4 bytes per pixel
            _frameBuffer = new byte[_stride * _renderHeight];
            _frameBufferPin = GCHandle.Alloc(_frameBuffer, GCHandleType.Pinned);
        }

        // Observe properties (after initialize)
        mpv_observe_property(_mpvHandle, UD_TIME_POS, "time-pos", MPV_FORMAT_DOUBLE);
        mpv_observe_property(_mpvHandle, UD_DURATION, "duration", MPV_FORMAT_DOUBLE);
        mpv_observe_property(_mpvHandle, UD_PAUSE, "pause", MPV_FORMAT_FLAG);
        mpv_observe_property(_mpvHandle, UD_EOF_REACHED, "eof-reached", MPV_FORMAT_FLAG);
        mpv_observe_property(_mpvHandle, UD_PAUSED_FOR_CACHE, "paused-for-cache", MPV_FORMAT_FLAG);
        ObserveTrackAndPlaybackControls();
        ObserveDiagnostics();

        // Start background event loop thread
        _eventThread = new Thread(EventLoop)
        {
            IsBackground = true,
            Name = "MpvEventLoop"
        };
        _eventThread.Start();

        // Start render thread
        _renderThread = new Thread(RenderLoop)
        {
            IsBackground = true,
            Name = "MpvRenderLoop"
        };
        _renderThread.Start();
    }

    private void CreateRenderContext()
    {
        // Pin the API type string "sw\0"
        byte[] apiType = "sw\0"u8.ToArray();
        _apiTypePin = GCHandle.Alloc(apiType, GCHandleType.Pinned);

        // Build param array: [API_TYPE, terminator]
        int paramSize = Marshal.SizeOf<MpvRenderParam>();
        _createParamsPtr = Marshal.AllocHGlobal(paramSize * 2);

        var param0 = new MpvRenderParam
        {
            Type = (IntPtr)MPV_RENDER_PARAM_API_TYPE,
            Data = _apiTypePin.AddrOfPinnedObject()
        };
        var paramEnd = new MpvRenderParam
        {
            Type = IntPtr.Zero,
            Data = IntPtr.Zero
        };

        Marshal.StructureToPtr(param0, _createParamsPtr, false);
        Marshal.StructureToPtr(paramEnd, _createParamsPtr + paramSize, false);

        int err = mpv_render_context_create(out var context, _mpvHandle, _createParamsPtr);
        if (err < 0)
            throw new InvalidOperationException($"mpv_render_context_create failed: {GetErrorString(err)}");
        _renderCtx = context;
    }

    // ── GPU window-based initialization ─────────────────────────────────

    /// <summary>
    /// Creates the mpv instance using GPU rendering into a provided window handle.
    /// mpv renders directly via D3D11 -- zero frame copies, hardware accelerated.
    /// After Dispose, await NativeCleanupCompletion before reusing or destroying the window.
    /// </summary>
    public void InitializeWithWindow(IntPtr windowHandle, bool nvidiaVideoUpscaling = false,
        VideoUpscalingMode? upscalingMode = null)
        => InitializeNative(() => InitializeWindow(windowHandle, nvidiaVideoUpscaling, upscalingMode));

    private void InitializeWindow(IntPtr windowHandle, bool nvidiaVideoUpscaling, VideoUpscalingMode? upscalingMode)
    {
        // Prefer native Windows hardware decode. The trailing auto entry and
        // mpv's software fallback cover unsupported codecs and display drivers.
        SetOption("hwdec", "d3d11va,auto");

        // gpu-next is libplacebo-backed and is required for current mpv HDR
        // colorspace signaling and Dolby Vision reshaping. Keep gpu as a
        // renderer fallback for unusual/older D3D11 drivers.
        SetOption("vo", "gpu-next,gpu");
        SetOption("gpu-api", "d3d11");
        SetOption("gpu-context", "d3d11");
        ConfigureUpscaling(upscalingMode ?? (nvidiaVideoUpscaling ? VideoUpscalingMode.Nvidia : VideoUpscalingMode.Off));

        // Set the target window handle
        SetOption("wid", windowHandle.ToString());

        // Disable built-in OSC — our custom silo-osc.lua handles everything
        SetOption("osc", "no");
        SetOption("osd-level", "1");

        // Load Silo's custom OSC. mpv scripts can run programs, so only the copy
        // shipped beside the executable is trusted; the source-tree fallback is a
        // development convenience that must never resolve outside a dev build.
        var exeDir = Path.GetDirectoryName(System.Environment.ProcessPath) ?? "";
        var hudFonts = Path.Combine(exeDir, "Assets", "Fonts");
        if (File.Exists(Path.Combine(hudFonts, "PlusJakartaSans-VariableFont_wght.ttf")))
        {
            SetOption("osd-fonts-dir", hudFonts);
            SetOption("osd-font", "Plus Jakarta Sans");
        }
        var oscPath = Path.Combine(exeDir, "libs", "mpv", "scripts", "silo-osc.lua");
#if DEBUG
        if (!File.Exists(oscPath))
            oscPath = Path.Combine(exeDir, "..", "..", "..", "..", "libs", "mpv", "scripts", "silo-osc.lua");
#endif
        if (File.Exists(oscPath))
            SetOption("scripts", oscPath);

        // Enable mpv's input handling (keyboard + mouse forwarded from WndProc)
        // Retain script bindings, including the OSC's non-forced bindings.
        SetOption("input-builtin-bindings", "no");
        SetOption("input-default-bindings", "yes");
        SetOption("input-vo-keyboard", "yes");
        SetOption("input-cursor", "yes");
        // mpv moves its window when the left button is held and the pointer moves, and begins by releasing the
        // pointer capture. The picture is embedded and cannot be moved, and the release took the capture the host
        // holds for a press: a drag of the Live rewind bar was given up at its first move.
        SetOption("window-dragging", "no");

        // Player behavior
        SetOption("keep-open", "yes");
        SetOption("idle", "yes");

        // Buffering for ultra high-bitrate content (100+ Mbps 4K remux)
        SetOption("cache", "yes");
        SetOption("ytdl", "no");
        // At 100 Mbps this forward cache holds roughly 21 seconds. It absorbs
        // ordinary CDN jitter without the old 800+200 MiB cache ceiling.
        SetOption("demuxer-max-bytes", "256MiB");
        SetOption("demuxer-max-back-bytes", "64MiB");
        SetOption("demuxer-readahead-secs", "30");
        SetOption("cache-secs", "30");
        SetOption("cache-pause-initial", "no");
        SetOption("cache-pause-wait", "2");
        SetOption("stream-buffer-size", "1MiB");

        // Network resilience (reconnect on stream errors, HLS segment retries)
        SetOption("stream-lavf-o", "reconnect=1,reconnect_streamed=1,reconnect_delay_max=5");
        SetOption("network-timeout", "30");

        // Performance tuning
        // The mpv target is an owned popup window. Windows/DWM may throttle or
        // change presentation timing when that popup loses foreground focus.
        // display-resample follows the presentation clock and can then queue a
        // burst of catch-up video while audio continues normally. Keep audio as
        // the stable master clock so late video frames are dropped instead of
        // being presented at an accelerated rate after focus changes.
        SetOption("video-sync", "audio");
        SetOption("interpolation", "no");
        SetOption("framedrop", "vo");
        SetOption("hr-seek-framedrop", "yes");
        SetOption("deinterlace", "auto");

        // Adapt HDR10, HDR10+, HLG, and supported Dolby Vision sources to the
        // actual Windows display colorspace. Auto avoids forcing HDR metadata
        // when the OS/driver cannot report target display parameters.
        SetOption("target-colorspace-hint", "auto");
        SetOption("target-colorspace-hint-mode", "target");

        // Stable shared-mode output with the endpoint's safe native PCM layout.
        // Compressed Atmos/DTS:X bitstream passthrough must only be enabled
        // after explicit sink capability verification; enabling it blindly can
        // produce silence on speakers, Bluetooth, USB, and unsupported HDMI.
        SetOption("audio-channels", "auto-safe");
        SetOption("audio-samplerate", "0");
        SetOption("audio-exclusive", "no");
        SetOption("ad-lavc-downmix", "no");
        SetOption("replaygain", "no");

        // Logging
        var logPath = GetPlayerLogPath();
        Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
        RotateLogIfNeeded(logPath);
        SetOption("log-file", logPath);
        SetOption("msg-level", "all=warn");

        // Initialize
        int err = mpv_initialize(_mpvHandle);
        if (err < 0)
            throw new InvalidOperationException($"mpv_initialize failed: {GetErrorString(err)}");

        // Observe properties
        mpv_observe_property(_mpvHandle, UD_TIME_POS, "time-pos", MPV_FORMAT_DOUBLE);
        mpv_observe_property(_mpvHandle, UD_DURATION, "duration", MPV_FORMAT_DOUBLE);
        mpv_observe_property(_mpvHandle, UD_PAUSE, "pause", MPV_FORMAT_FLAG);
        mpv_observe_property(_mpvHandle, UD_EOF_REACHED, "eof-reached", MPV_FORMAT_FLAG);
        mpv_observe_property(_mpvHandle, UD_PAUSED_FOR_CACHE, "paused-for-cache", MPV_FORMAT_FLAG);
        ObserveTrackAndPlaybackControls();
        ObserveDiagnostics();

        // Start event loop thread
        _eventThread = new Thread(EventLoop)
        {
            IsBackground = true,
            Name = "MpvEventLoop"
        };
        _eventThread.Start();

        mpv_set_property_string(_mpvHandle, "user-data/silo-upscaling-status", _upscalingStatus);
        if (_upscalingEnabled)
            mpv_request_log_messages(_mpvHandle, "warn");

        // No render thread needed -- mpv handles rendering internally via vo=gpu
    }

    // ── Render size management ───────────────────────────────────────────

    // ── Render loop ─────────────────────────────────────────────────────

    private void OnRenderUpdate(IntPtr ctx)
    {
        // Called from mpv's internal thread -- just signal our render thread
        _frameUpdateEvent.Set();
    }

    private void RenderLoop()
    {
        byte[] formatBytes = "bgr0\0"u8.ToArray();
        var formatPin = GCHandle.Alloc(formatBytes, GCHandleType.Pinned);

        int paramSize = Marshal.SizeOf<MpvRenderParam>();
        IntPtr paramsPtr = Marshal.AllocHGlobal(paramSize * 5);

        // Pre-pin the reusable size buffer (updated in-place each frame)
        _renderSizePin = GCHandle.Alloc(_renderSizeArr, GCHandleType.Pinned);
        // Pin initial stride value
        _renderStridePin = GCHandle.Alloc(_renderStrideValue, GCHandleType.Pinned);

        try
        {
            while (!_disposed)
            {
                _frameUpdateEvent.Wait(100); // timeout so we can check _disposed
                _frameUpdateEvent.Reset();

                if (_disposed || _renderCtx == IntPtr.Zero) return;

                var flags = mpv_render_context_update(_renderCtx);
                if ((flags & MPV_RENDER_UPDATE_FRAME) == 0) continue;

                byte[] buffer;
                int w, h;
                long stride;

                lock (_renderSizeLock)
                {
                    if (_frameBuffer == null || !_frameBufferPin.IsAllocated)
                        continue;

                    w = _renderWidth;
                    h = _renderHeight;
                    stride = _stride;
                    buffer = _frameBuffer;

                    // Update pre-allocated arrays in place
                    _renderSizeArr[0] = w;
                    _renderSizeArr[1] = h;

                    // Stride is a boxed long -- must re-pin when value changes
                    if (_renderStrideValue != stride)
                    {
                        _renderStrideValue = stride;
                        if (_renderStridePin.IsAllocated) _renderStridePin.Free();
                        _renderStridePin = GCHandle.Alloc(_renderStrideValue, GCHandleType.Pinned);
                    }

                    var bufferPtr = _frameBufferPin.AddrOfPinnedObject();

                    var p0 = new MpvRenderParam { Type = (IntPtr)MPV_RENDER_PARAM_SW_SIZE, Data = _renderSizePin.AddrOfPinnedObject() };
                    var p1 = new MpvRenderParam { Type = (IntPtr)MPV_RENDER_PARAM_SW_FORMAT, Data = formatPin.AddrOfPinnedObject() };
                    var p2 = new MpvRenderParam { Type = (IntPtr)MPV_RENDER_PARAM_SW_STRIDE, Data = _renderStridePin.AddrOfPinnedObject() };
                    var p3 = new MpvRenderParam { Type = (IntPtr)MPV_RENDER_PARAM_SW_POINTER, Data = bufferPtr };
                    var pEnd = new MpvRenderParam { Type = IntPtr.Zero, Data = IntPtr.Zero };

                    Marshal.StructureToPtr(p0, paramsPtr, false);
                    Marshal.StructureToPtr(p1, paramsPtr + paramSize, false);
                    Marshal.StructureToPtr(p2, paramsPtr + paramSize * 2, false);
                    Marshal.StructureToPtr(p3, paramsPtr + paramSize * 3, false);
                    Marshal.StructureToPtr(pEnd, paramsPtr + paramSize * 4, false);

                    int err = mpv_render_context_render(_renderCtx, paramsPtr);
                    if (err < 0)
                        continue;
                }

                // Signal frame ready OUTSIDE the lock (subscribers copy the buffer).
                // Isolate each subscriber so one failed renderer cannot suppress a
                // diagnostic/secondary sink or terminate the render pump.
                InvokeFrameReadySafely(buffer, w, h, (int)stride);
            }
        }
        finally
        {
            if (formatPin.IsAllocated) formatPin.Free();
            if (_renderSizePin.IsAllocated) _renderSizePin.Free();
            if (_renderStridePin.IsAllocated) _renderStridePin.Free();
            Marshal.FreeHGlobal(paramsPtr);
        }
    }

    // ── Playback controls ────────────────────────────────────────────────

    /// <summary>
    /// Loads a media file from the given URL.
    /// </summary>
    /// <param name="url">The URL or file path to load.</param>
    /// <param name="authHeader">Optional Authorization header value (e.g. "Bearer token").</param>
    public void LoadFile(string url, string? authHeader = null, double startSeconds = 0, long? fileGeneration = null)
    {
        ThrowIfNotInitialized();
        SubmitSubtitleFileTransition(() => LoadFileAfterSubtitleRetirement(url, authHeader, startSeconds, fileGeneration));
    }

    /// <summary>
    /// Loads a signed stream with the connected server's origin and an optional direct-connection gateway handler.
    /// A separate name, not an overload: fixtures find
    /// <see cref="LoadFile"/> by name.
    /// </summary>
    public void LoadFileWithMediaHandler(string url, double startSeconds, long? fileGeneration,
        Func<HttpMessageHandler>? directHandlerFactory, Uri? serverOrigin = null)
    {
        ThrowIfNotInitialized();
        SubmitSubtitleFileTransition(() => LoadFileAfterSubtitleRetirement(url, null, startSeconds, fileGeneration, directHandlerFactory, serverOrigin));
    }

    private void LoadFileAfterSubtitleRetirement(string url, string? authHeader, double startSeconds, long? fileGeneration,
        Func<HttpMessageHandler>? directHandlerFactory = null, Uri? serverOrigin = null)
    {
        RotateLiveLogIfNeeded();
        ResetUpscalingForLoad();

        // Original files use a seekable HTTP reader directly through mpv's
        // stream API, retaining connection reuse and byte-level recovery.
        var nativeDirect = CanOpenSignedDirectStream(url);
        StartDiagnostics(nativeDirect, startSeconds);
        SetProperty("stream-lavf-o", "reconnect=1,reconnect_streamed=1,reconnect_delay_max=5");
        SetProperty("network-timeout", nativeDirect ? "10" : "30");
        SetNativeString("http-header-fields",
            !nativeDirect && !string.IsNullOrEmpty(authHeader) ? $"Authorization: {authHeader}" : "");

        if (nativeDirect) url = PrepareNativeDirectInput(url, directHandlerFactory, serverOrigin);
        else Volatile.Write(ref _directRequest, null);

        string[] args = startSeconds > 0.001
            ? ["loadfile", url, "replace", "-1", $"start={FormatSeconds(startSeconds)}"]
            : ["loadfile", url];
        if (!CommandCore(args, fileGeneration) && fileGeneration is { } generation)
            InvokeSafely(OwnedInputFailed, (generation, PlaybackRouteFailure.MediaLoad), nameof(OwnedInputFailed));
    }

    /// <summary>Signed direct-node URLs need no rotating account-token relay.</summary>
    public static bool CanOpenSignedDirectStream(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) &&
        uri.AbsolutePath.StartsWith("/stream/direct/", StringComparison.OrdinalIgnoreCase) &&
        uri.AbsolutePath.Length > "/stream/direct/".Length;

    /// <summary>Applies a bounded cache profile before the next network load.</summary>
    public void ConfigureNetworkBuffer(int maxMiB, int backMiB, int readAheadSeconds, int streamMiB)
    {
        ThrowIfNotInitialized();
        SetProperty("demuxer-max-bytes", $"{Math.Clamp(maxMiB, 64, 1024)}MiB");
        SetProperty("demuxer-max-back-bytes", $"{Math.Clamp(backMiB, 16, 256)}MiB");
        SetProperty("demuxer-readahead-secs", Math.Clamp(readAheadSeconds, 10, 120).ToString());
        SetProperty("cache-secs", Math.Clamp(readAheadSeconds, 10, 120).ToString());
        SetProperty("stream-buffer-size", $"{Math.Clamp(streamMiB, 1, 16)}MiB");
    }

    /// <summary>Stops the current file without triggering end-of-file events.</summary>
    public void Stop()
    {
        ThrowIfNotInitialized();
        lock (_ownedInputGate) _ownedInput = null;
        _diagnostics?.Record("stop_requested", new { position = Position });
        SubmitSubtitleFileTransition(() => Command("stop"));
        // Keep the flight recorder through stop/reload recovery and episode changes.
        // Its bounded history and incident windows finish independently of playback.
    }

    /// <summary>Resumes playback.</summary>
    public void Play()
    {
        ThrowIfNotInitialized();
        _diagnostics?.Record("play_requested", new { position = Position });
        SetNativeString("pause", "no");
    }

    /// <summary>Pauses playback.</summary>
    public void Pause()
    {
        ThrowIfNotInitialized();
        _diagnostics?.Record("pause_requested", new { position = Position });
        SetNativeString("pause", "yes");
    }

    /// <summary>
    /// Seeks to an absolute position in seconds.
    /// </summary>
    public void Seek(double seconds)
    {
        ThrowIfNotInitialized();
        _diagnostics?.Record("seek_requested", new { from = Position, to = seconds });
        Command("seek", FormatSeconds(seconds), "absolute+exact");
    }

    /// <summary>
    /// Seeks to an absolute position using keyframe boundaries. This is much
    /// faster for interactive scrubbing than mpv's default exact absolute seek.
    /// </summary>
    public void SeekFast(double seconds)
    {
        ThrowIfNotInitialized();
        Command("seek", FormatSeconds(seconds), "absolute+keyframes");
    }

    // Command replies share the event queue with SEEK and PLAYBACK_RESTART. The high bit
    // separates these replies from input (zero) and the ascending subtitle request IDs.
    private const ulong SeekCommand = 1UL << 63;
    private long _seekNumber;
    private sealed record TrackedSeek(ulong Id, Action<double?> Finish)
    {
        // Advanced only on the event thread.
        internal bool Accepted, Started, Restarted;
    }
    private TrackedSeek? _trackedSeek;

    /// <summary>Reports the decoded position of the latest seek on this input, or null if refused.</summary>
    public void SeekTracked(double seconds, bool fast, Action<double?> finish)
    {
        var seek = new TrackedSeek(SeekCommand | (ulong)Interlocked.Increment(ref _seekNumber), finish);
        Volatile.Write(ref _trackedSeek, seek);
        if (!CommandCore(["seek", FormatSeconds(seconds), fast ? "absolute+keyframes" : "absolute+exact"], null, seek.Id))
            FinishSeek(seek, null);
    }

    /// <summary>Called from FILE_LOADED when the load itself, rather than a subsequent seek, chose the start.</summary>
    public void TrackLoadLanding(Action<double?> finish) =>
        Volatile.Write(ref _trackedSeek, new TrackedSeek(0, finish) { Accepted = true, Started = true });

    private void FinishSeek(TrackedSeek seek, double? position)
    {
        if (ReferenceEquals(Interlocked.CompareExchange(ref _trackedSeek, null, seek), seek))
            InvokeSafely(seek.Finish, position, nameof(SeekTracked));
    }

    // Read directly: the time-pos notification can still be queued behind PLAYBACK_RESTART.
    // An unavailable property during a reload is not a landing at zero.
    private double? ReadLandedPosition()
    {
        if (!TryGetPropertyFlag("seeking", out var seeking) || seeking) return null;
        using var lease = EnterNative();
        return lease.Active && mpv_get_property_double(_mpvHandle, "time-pos", MPV_FORMAT_DOUBLE, out var value) == 0 && double.IsFinite(value)
            ? value : null;
    }

    /// <summary>
    /// Sets the volume (0-100).
    /// </summary>
    public void SetVolume(double volume)
    {
        ThrowIfNotInitialized();
        SetNativeString("volume",
            volume.ToString("F1", System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// Sets the mute state.
    /// </summary>
    public void SetMute(bool mute)
    {
        ThrowIfNotInitialized();
        SetNativeString("mute", mute ? "yes" : "no");
    }

    /// <summary>
    /// Gets the current mute state.
    /// </summary>
    public bool GetMute()
    {
        using var lease = EnterNative();
        if (!lease.Active) return false;
        if (mpv_get_property_int(_mpvHandle, "mute", MPV_FORMAT_FLAG, out long val) == 0)
            return val != 0;
        return false;
    }

    /// <summary>Sets a string property on mpv.</summary>
    public void SetProperty(string name, string value)
    {
        SetNativeString(name, value);
    }

    /// <summary>Gets a double property from mpv.</summary>
    public double GetPropertyDouble(string name)
    {
        using var lease = EnterNative();
        if (!lease.Active) return 0;
        if (mpv_get_property_double(_mpvHandle, name, MPV_FORMAT_DOUBLE, out double val) == 0)
            return val;
        return 0;
    }

    /// <summary>Read a native string while holding the player lifetime lease.</summary>
    public string? GetPropertyText(string name)
    {
        using var lease = EnterNative();
        if (!lease.Active) return null;
        var pointer = mpv_get_property_string(_mpvHandle, name);
        if (pointer == IntPtr.Zero) return null;
        try { return Marshal.PtrToStringUTF8(pointer); }
        finally { mpv_free(pointer); }
    }

    public bool GetPropertyFlag(string name) => TryGetPropertyFlag(name, out var value) && value;

    /// <summary>Distinguishes a false flag from an unavailable/retired native player.</summary>
    public bool TryGetPropertyFlag(string name, out bool value)
    {
        value = false;
        using var lease = EnterNative();
        if (!lease.Active || mpv_get_property_int(_mpvHandle, name, MPV_FORMAT_FLAG, out var nativeValue) != 0) return false;
        value = nativeValue != 0;
        return true;
    }

    /// <summary>Read mpv's actual cached seek ranges rather than guessing from cache duration.</summary>
    public bool IsPositionCached(double seconds) => IsRangeCached(seconds, seconds, allowInitialGap: false);

    public bool IsRangeCached(double from, double to, bool allowInitialGap = true)
    {
        if (!double.IsFinite(from) || !double.IsFinite(to) || from > to) return false;
        using var lease = EnterNative();
        if (!lease.Active) return false;
        using var cache = new SeekableRangeSnapshot(_mpvHandle);
        for (var i = 0; i < 32; i++)
        {
            if (!cache.TryRead(i, out var start, out var end))
                break;
            if ((from >= start || allowInitialGap && from == 0 && start <= .05) && to <= end) return true;
        }
        return false;
    }

    /// <summary>Returns mpv audio IDs in source order, excluding video/subtitle tracks.</summary>
    public IReadOnlyList<int> GetAudioTrackIds()
    {
        ThrowIfNotInitialized();
        using var lease = EnterNative();
        if (!lease.Active) throw new ObjectDisposedException(nameof(MpvPlayer));
        if (mpv_get_property_int(_mpvHandle, "track-list/count", MPV_FORMAT_INT64, out var count) < 0)
            throw new InvalidOperationException("The player audio inventory is unavailable.");
        var ids = new List<int>();
        for (var i = 0; i < count; i++)
        {
            var typePtr = mpv_get_property_string(_mpvHandle, $"track-list/{i}/type");
            try
            {
                if (Marshal.PtrToStringUTF8(typePtr) != "audio")
                    continue;
                if (mpv_get_property_int(_mpvHandle, $"track-list/{i}/id", MPV_FORMAT_INT64, out var id) < 0)
                    throw new InvalidOperationException("The player audio track ID is unavailable.");
                ids.Add(checked((int)id));
            }
            finally
            {
                if (typePtr != IntPtr.Zero) mpv_free(typePtr);
            }
        }
        return ids;
    }

    /// <summary>
    /// Adds an external subtitle track.
    /// </summary>
    /// <param name="url">URL or file path of the subtitle file.</param>
    /// <param name="title">Optional display title.</param>
    /// <param name="lang">Optional language code.</param>
    /// <summary>Sends a mouse position + button state to mpv's input system.</summary>
    public void SendMousePos(int x, int y)
    {
        SendInputAsync("mouse", FormatCoordinate(x), FormatCoordinate(y));
    }

    /// <summary>
    /// Formats a window coordinate for mpv commands and OSC script messages.
    /// Captured drags report negative coordinates, and cultures such as
    /// sv-SE, nb-NO and fi-FI format the minus sign as U+2212, which neither
    /// mpv nor Lua's tonumber parses.
    /// </summary>
    public static string FormatCoordinate(int value)
        => value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Sends a key press to mpv's input system.</summary>
    public void SendKeypress(string keyName)
    {
        SendInputAsync("keypress", keyName);
    }

    /// <summary>Sends a key down to mpv's input system.</summary>
    public void SendKeydown(string keyName)
    {
        SendInputAsync("keydown", keyName);
    }

    /// <summary>Sends a key up to mpv's input system.</summary>
    public void SendKeyup(string keyName)
    {
        SendInputAsync("keyup", keyName);
    }

    /// <summary>Sends a script message to loaded Lua scripts.</summary>
    public void SendScriptMessage(params string[] args) => TrySendScriptMessage(args);

    /// <summary>True if mpv accepted the command, not necessarily if Lua received it.</summary>
    public bool TrySendScriptMessage(params string[] args)
    {
        if (_mpvHandle == IntPtr.Zero) return false;
        var fullArgs = new string[args.Length + 1];
        fullArgs[0] = "script-message";
        Array.Copy(args, 0, fullArgs, 1, args.Length);
        return SendInputAsync(fullArgs);
    }

    private bool SendInputAsync(params string[] args)
    {
        int error;
        using (var lease = EnterNative())
        {
            if (!lease.Active) return false;
            // mpv copies the UTF-8 arguments on submission. ID zero is
            // reserved for input and never owns an async subtitle request.
            var pointers = new IntPtr[args.Length + 1];
            try
            {
                for (var i = 0; i < args.Length; i++)
                    pointers[i] = Marshal.StringToCoTaskMemUTF8(args[i]);
                error = mpv_command_async(_mpvHandle, 0, pointers);
            }
            finally
            {
                for (var i = 0; i < args.Length; i++)
                    Marshal.FreeCoTaskMem(pointers[i]);
            }
        }
        if (error < 0)
            ReportErrorSafely($"mpv_command_async({args[0]}) failed: {GetErrorString(error)}");
        return error >= 0;
    }

    /// <summary>Shows text on mpv's OSD.</summary>
    public void ShowOsdText(string text, int durationMs = 5000)
    {
        ThrowIfNotInitialized();
        Command("show-text", text, durationMs.ToString());
    }

    public bool AddSubtitle(string url, string? title = null, string? lang = null, bool select = false)
    {
        ThrowIfNotInitialized();

        // Always supply flags, even without a title: mpv defaults to selecting
        // the new track. "auto" adds it without changing the selected SID.
        var args = new List<string> { "sub-add", url, select ? "select" : "auto" };
        if (!string.IsNullOrEmpty(title) || !string.IsNullOrEmpty(lang))
        {
            args.Add(title ?? "");
            if (!string.IsNullOrEmpty(lang))
                args.Add(lang);
        }

        return Command(args.ToArray());
    }

    /// <summary>Reloads an already-added subtitle track after its local file
    /// changes. Used by live AI translation as cue batches arrive.</summary>
    public void ReloadSubtitle(int sid)
    {
        ThrowIfNotInitialized();
        if (sid > 0) Command("sub-reload", sid.ToString());
        else Command("sub-reload");
    }

    /// <summary>
    /// Removes a subtitle track by mpv's sid (1-based). Used by the sliding-
    /// window embedded-subtitle fetch to drop a stale window before loading
    /// the next one.
    /// </summary>
    public void RemoveSubtitle(int sid)
    {
        ThrowIfNotInitialized();
        Command("sub-remove", sid.ToString());
    }

    /// <summary>
    /// Selects a subtitle track by index (1-based, 0 to disable).
    /// </summary>
    public void SetSubtitleTrack(int index)
    {
        ThrowIfNotInitialized();
        SetNativeString("sid", index <= 0 ? "no" : index.ToString());
    }

    /// <summary>
    /// Selects an audio track by index (1-based).
    /// </summary>
    public void SetAudioTrack(int index)
    {
        ThrowIfNotInitialized();
        SetNativeString("aid", index.ToString());
    }

    // ── Command helper ───────────────────────────────────────────────────

    /// <summary>
    /// Sends a command to mpv. Each arg is converted to a UTF-8 null-terminated byte array,
    /// pinned, and passed as a null-terminated IntPtr array to mpv_command.
    /// </summary>
    private bool Command(params string[] args)
        => CommandCore(args, null);

    private bool CommandCore(string[] args, long? fileGeneration, ulong seekId = 0)
    {
        ThrowIfNotInitialized();

        // Allocate byte arrays for each argument (UTF-8 + null terminator)
        var byteArrays = new byte[args.Length][];
        for (int i = 0; i < args.Length; i++)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(args[i]);
            byteArrays[i] = new byte[utf8.Length + 1]; // +1 for null terminator
            Array.Copy(utf8, byteArrays[i], utf8.Length);
            // last byte is already 0 from array initialization
        }

        // Pin each byte array and build the pointer array
        var handles = new GCHandle[args.Length];
        var ptrs = new IntPtr[args.Length + 1]; // +1 for null terminator

        try
        {
            for (int i = 0; i < byteArrays.Length; i++)
            {
                handles[i] = GCHandle.Alloc(byteArrays[i], GCHandleType.Pinned);
                ptrs[i] = handles[i].AddrOfPinnedObject();
            }
            ptrs[args.Length] = IntPtr.Zero; // null terminator

            int err;
            using (var lease = EnterNative())
            {
                if (!lease.Active) throw new ObjectDisposedException(nameof(MpvPlayer));
                if (seekId != 0)
                    err = mpv_command_async(_mpvHandle, seekId, ptrs);
                else if (fileGeneration is { } generation)
                {
                    // An asynchronous end-file event may arrive before the
                    // command returns. Publish the entry before handing it off.
                    lock (_ownedInputGate)
                    {
                        err = mpv_command_ret(_mpvHandle, ptrs, out var result);
                        _ownedInput = null;
                        if (err >= 0)
                        {
                            try
                            {
                                if (ReadPlaylistEntryId(result) is { } entryId)
                                    _ownedInput = (entryId, generation);
                            }
                            finally { mpv_free_node_contents(ref result); }
                        }
                    }
                }
                else
                {
                    if (args is ["loadfile", ..]) { lock (_ownedInputGate) _ownedInput = null; }
                    err = mpv_command(_mpvHandle, ptrs);
                }
            }
            if (err < 0)
            {
                string errMsg = GetErrorString(err);
                ReportErrorSafely($"mpv_command [{string.Join(" ", args.Select(RedactCommandArgument))}] failed: {errMsg}");
            }
            return err >= 0;
        }
        finally
        {
            for (int i = 0; i < handles.Length; i++)
            {
                if (handles[i].IsAllocated)
                    handles[i].Free();
            }
        }
    }

    private static long? ReadPlaylistEntryId(MpvNode result)
    {
        if (result.Format != MPV_FORMAT_NODE_MAP || result.Value == 0) return null;
        var list = Marshal.PtrToStructure<MpvNodeList>(new IntPtr(result.Value));
        for (var index = 0; index < list.Count; index++)
        {
            if (Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(list.Keys, index * IntPtr.Size)) != "playlist_entry_id")
                continue;
            var value = Marshal.PtrToStructure<MpvNode>(IntPtr.Add(list.Values, index * Marshal.SizeOf<MpvNode>()));
            return value.Format == MPV_FORMAT_INT64 && value.Value > 0 ? value.Value : null;
        }
        return null;
    }

    private long? OwnedInputGeneration(long entryId)
    {
        lock (_ownedInputGate)
            return _ownedInput is { } input && input.EntryId == entryId ? input.FileGeneration : null;
    }

    private static string FormatSeconds(double seconds) =>
        seconds.ToString("F3", System.Globalization.CultureInfo.InvariantCulture);

    // One player serves the whole app session and mpv keeps mpv_log.txt open, so the rotation at
    // initialization alone let one long session grow it without limit. Before each new item, close
    // the log, rotate it to its single archive and reopen it (mpv starts a new file on reopen).
    private void RotateLiveLogIfNeeded()
    {
        try
        {
            var path = GetPlayerLogPath();
            if (!File.Exists(path) || new FileInfo(path).Length < PlayerLogMaxBytes) return;
            SetProperty("log-file", "");
            RotateLogIfNeeded(path);
            SetProperty("log-file", path);
        }
        catch
        {
            // Logging must never block a load.
        }
    }

    private const long PlayerLogMaxBytes = 2 * 1024 * 1024;

    private static void RotateLogIfNeeded(string path, long maxBytes = PlayerLogMaxBytes)
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length < maxBytes)
                return;

            var archivePath = $"{path}.1";
            try { File.Delete(archivePath); } catch { }
            File.Move(path, archivePath, overwrite: true);
        }
        catch
        {
        }
    }

    // ── Event loop ───────────────────────────────────────────────────────

    private static string RedactCommandArgument(string arg)
    {
        if (arg.StartsWith("Authorization: Bearer ", StringComparison.OrdinalIgnoreCase))
            return "Authorization: Bearer <redacted>";

        return Regex.Replace(
            arg,
            @"(?<key>[?&](?:access_token|refresh_token|profile_token|room_token|token|jwt|password|secret|api_key|apikey|key|AWSAccessKeyId|X-Amz-[A-Za-z0-9-]+)=)[^&\s]+",
            "${key}<redacted>",
            RegexOptions.IgnoreCase);
    }

    private void EventLoop()
    {
        var pipelineSnapshotPending = false;
        while (!_disposed)
        {
            IntPtr evPtr = mpv_wait_event(_mpvHandle, 0.5);
            Volatile.Write(ref _lastEventTick, System.Diagnostics.Stopwatch.GetTimestamp());
            if (evPtr == IntPtr.Zero)
                continue;

            var ev = Marshal.PtrToStructure<MpvEvent>(evPtr);

            try
            {
                switch (ev.EventId)
                {
                    case MPV_EVENT_NONE:
                        // Timeout or wakeup, nothing to do
                        break;

                    case MPV_EVENT_PROPERTY_CHANGE:
                        HandlePropertyChange(ev);
                        break;

                    case MPV_EVENT_COMMAND_REPLY:
                        if ((ev.ReplyUserdata & SeekCommand) != 0)
                        {
                            if (Volatile.Read(ref _trackedSeek) is { } submitted && submitted.Id == ev.ReplyUserdata)
                            {
                                if (ev.Error < 0) FinishSeek(submitted, null);
                                else submitted.Accepted = true;
                            }
                        }
                        else if (ev.ReplyUserdata != 0) CompleteAsyncSubtitleCommand(ev);
                        break;

                    case MPV_EVENT_START_FILE:
                    case MPV_EVENT_SEEK:
                        if (Volatile.Read(ref _trackedSeek) is { Accepted: true } accepted)
                        {
                            if (ev.EventId == MPV_EVENT_START_FILE) Interlocked.CompareExchange(ref _trackedSeek, null, accepted);
                            else accepted.Started = true;
                        }
                        ObserveDirectPlayback(ev.EventId);
                        break;

                    case MPV_EVENT_FILE_LOADED:
                        // The demuxer's track ID namespace may only be known once loaded.
                        Interlocked.Increment(ref _trackListRevision);
                        _diagnostics?.Record("file_loaded", new { position = Position, duration = Duration });
                        pipelineSnapshotPending = true;
                        lock (_upscalingLock) _upscalingFileLoaded = true;
                        InvokeSafely(FileLoaded, nameof(FileLoaded));
                        break;

                    case MPV_EVENT_LOG_MESSAGE:
                        HandleUpscalingLog(ev);
                        break;

                    case MPV_EVENT_PLAYBACK_RESTART:
                        ObserveDirectPlayback(ev.EventId);
                        _diagnostics?.Record("playback_restart", new { position = Position });
                        if (pipelineSnapshotPending)
                        {
                            pipelineSnapshotPending = false;
                            _diagnostics?.Record("video_pipeline", GetVideoPipelineSnapshot());
                        }
                        if (Volatile.Read(ref _trackedSeek) is { Started: true } started)
                        {
                            started.Restarted = true;
                            if (ReadLandedPosition() is { } landed) FinishSeek(started, landed);
                        }
                        InvokeSafely(PlaybackRestarted, nameof(PlaybackRestarted));
                        break;

                    case MPV_EVENT_END_FILE:
                        ObserveDirectPlayback(ev.EventId);
                        pipelineSnapshotPending = false;
                        lock (_upscalingLock) _upscalingFileLoaded = false;
                        if (ev.Data != IntPtr.Zero)
                        {
                            var endFile = Marshal.PtrToStructure<MpvEventEndFile>(ev.Data);
                            _diagnostics?.Record("end_file", new { reason = endFile.Reason, error = endFile.Error, position = Position });
                            if (endFile.Reason == MPV_END_FILE_REASON_ERROR) _diagnostics?.Incident("native_playback_error");
                            if (endFile.Reason is MPV_END_FILE_REASON_ERROR or MPV_END_FILE_REASON_EOF &&
                                ReportDirectStreamFailure(endFile.PlaylistEntryId))
                            {
                                break;
                            }
                            if (endFile.Reason == MPV_END_FILE_REASON_ERROR)
                            {
                                var errMsg = GetErrorString(endFile.Error);
                                if (OwnedInputGeneration(endFile.PlaylistEntryId) is { } generation)
                                    InvokeSafely(OwnedInputFailed, (generation, PlaybackRouteFailureClassifier.FromMpvError(endFile.Error)), nameof(OwnedInputFailed));
                                InvokeSafely(
                                    PlaybackError,
                                    $"Playback failed: {errMsg}",
                                    nameof(PlaybackError));
                            }
                            else if (endFile.Reason == MPV_END_FILE_REASON_EOF)
                            {
                                // Only a natural EOF may drive post-roll or
                                // auto-next. STOP/QUIT events are generated by
                                // deliberate reloads, quality switches, seeks,
                                // and teardown and must not masquerade as an
                                // ended title.
                                InvokeSafely(PlaybackEnded, nameof(PlaybackEnded));
                            }
                        }
                        break;

                    case MPV_EVENT_CLIENT_MESSAGE:
                        HandleClientMessage(ev);
                        break;

                    case MPV_EVENT_SHUTDOWN:
                        if (!_disposed) InvokeSafely(Shutdown, nameof(Shutdown));
                        return;
                }
                UpdateUpscaling();
            }
            catch (Exception ex)
            {
                // Never let malformed native event data or an unexpected
                // application callback terminate mpv's only event pump.
                ReportErrorSafely($"mpv event {ev.EventId} failed: {ex.Message}");
            }
        }
    }

    private void HandlePropertyChange(MpvEvent ev)
    {
        if (ev.Data == IntPtr.Zero)
            return;

        var prop = Marshal.PtrToStructure<MpvEventProperty>(ev.Data);

        switch (ev.ReplyUserdata)
        {
            case UD_TRACK_LIST:
                Interlocked.Increment(ref _trackListRevision);
                break;
            case UdVideoTransfer:
            case UdTargetTransfer:
                HandleVideoDynamicRangeChange();
                break;
            case UD_MUTE:
                if (prop.Format == MPV_FORMAT_FLAG && prop.Data != IntPtr.Zero)
                    Volatile.Write(ref _observedMute, Marshal.ReadInt32(prop.Data));
                break;
            case UD_VOLUME:
            case UD_SPEED:
                if (prop.Format == MPV_FORMAT_DOUBLE && prop.Data != IntPtr.Zero)
                {
                    var value = Marshal.PtrToStructure<double>(prop.Data);
                    if (ev.ReplyUserdata == UD_VOLUME) Volatile.Write(ref _observedVolume, value);
                    else Volatile.Write(ref _observedSpeed, value);
                }
                break;
            case UdDiagnosticIdle:
                if (prop.Format == MPV_FORMAT_FLAG && prop.Data != IntPtr.Zero)
                    _diagnostics?.SetSampling(Marshal.ReadInt32(prop.Data) == 0);
                break;
            case UdDiagnosticCache:
            case UdDiagnosticSpeed:
            case UdDiagnosticDropped:
                if (prop.Format == MPV_FORMAT_DOUBLE && prop.Data != IntPtr.Zero)
                {
                    var value = Marshal.PtrToStructure<double>(prop.Data);
                    if (ev.ReplyUserdata == UdDiagnosticCache) _diagnosticCache = value;
                    if (ev.ReplyUserdata == UdDiagnosticSpeed) _diagnosticSpeed = value;
                    if (ev.ReplyUserdata == UdDiagnosticDropped) _diagnosticDropped = value;
                }
                break;
            case UD_TIME_POS:
                if (prop.Format == MPV_FORMAT_DOUBLE && prop.Data != IntPtr.Zero)
                {
                    double pos = Marshal.PtrToStructure<double>(prop.Data);
                    Position = pos;
                    if (Volatile.Read(ref _trackedSeek) is { Restarted: true } restarted && ReadLandedPosition() is { } at)
                        FinishSeek(restarted, at);
                    InvokeSafely(PositionChanged, pos, nameof(PositionChanged));
                }
                break;

            case UD_DURATION:
                if (prop.Format == MPV_FORMAT_DOUBLE && prop.Data != IntPtr.Zero)
                {
                    double dur = Marshal.PtrToStructure<double>(prop.Data);
                    Duration = dur;
                    Volatile.Write(ref _directDuration, dur);
                    InvokeSafely(DurationChanged, dur, nameof(DurationChanged));
                }
                break;

            case UD_PAUSE:
                if (prop.Format == MPV_FORMAT_FLAG && prop.Data != IntPtr.Zero)
                {
                    int flag = Marshal.PtrToStructure<int>(prop.Data);
                    bool paused = flag != 0;
                    IsPaused = paused;
                    InvokeSafely(PauseChanged, paused, nameof(PauseChanged));
                }
                break;

            case UD_EOF_REACHED:
                if (prop.Format == MPV_FORMAT_FLAG && prop.Data != IntPtr.Zero)
                {
                    int flag = Marshal.PtrToStructure<int>(prop.Data);
                    if (flag != 0 && !ReportDirectStreamFailure())
                        InvokeSafely(EofReached, nameof(EofReached));
                }
                break;

            case UD_PAUSED_FOR_CACHE:
                if (prop.Format == MPV_FORMAT_FLAG && prop.Data != IntPtr.Zero)
                {
                    int flag = Marshal.PtrToStructure<int>(prop.Data);
                    bool buffering = flag != 0;
                    if (buffering != IsBufferingForCache)
                    {
                        IsBufferingForCache = buffering;
                        RecordBuffering(buffering);
                        InvokeSafely(BufferingChanged, buffering, nameof(BufferingChanged));
                    }
                }
                break;

        }
    }

    private static ReadOnlySpan<byte> SiloPrefix => "silo-"u8;

    private void HandleClientMessage(MpvEvent ev)
    {
        if (ev.Data == IntPtr.Zero) return;

        try
        {
            var msg = Marshal.PtrToStructure<MpvEventClientMessage>(ev.Data);
            if (msg.NumArgs <= 0 || msg.Args == IntPtr.Zero) return;

            // Fast check: only process "silo-*" messages (Lua→Host intents).
            // Skip echo-backs of host→Lua messages (osc-mouse-move, osc-cursor-visible, etc.)
            // to avoid unnecessary allocations on the event thread.
            IntPtr firstArgPtr = Marshal.ReadIntPtr(msg.Args, 0);
            if (firstArgPtr == IntPtr.Zero) return;
            bool isSilo = true;
            for (int i = 0; i < SiloPrefix.Length; i++)
            {
                if (Marshal.ReadByte(firstArgPtr, i) != SiloPrefix[i])
                { isSilo = false; break; }
            }
            if (!isSilo) return;

            var args = new string[msg.NumArgs];
            for (int i = 0; i < msg.NumArgs; i++)
            {
                IntPtr strPtr = Marshal.ReadIntPtr(msg.Args, i * IntPtr.Size);
                args[i] = Marshal.PtrToStringUTF8(strPtr) ?? "";
            }

            InvokeSafely(ScriptMessageReceived, args, nameof(ScriptMessageReceived));
        }
        catch (Exception ex)
        {
            ReportErrorSafely($"HandleClientMessage failed: {ex.Message}");
        }
    }

    private void InvokeSafely(Action? handler, string eventName)
    {
        if (handler == null)
            return;

        foreach (var subscriber in handler.GetInvocationList())
        {
            try
            {
                ((Action)subscriber)();
            }
            catch (Exception ex)
            {
                ReportErrorSafely($"{eventName} callback failed: {ex.Message}");
            }
        }
    }

    private void InvokeSafely<T>(Action<T>? handler, T value, string eventName)
    {
        if (handler == null)
            return;

        foreach (var subscriber in handler.GetInvocationList())
        {
            try
            {
                ((Action<T>)subscriber)(value);
            }
            catch (Exception ex)
            {
                ReportErrorSafely($"{eventName} callback failed: {ex.Message}");
            }
        }
    }

    private void InvokeFrameReadySafely(byte[] buffer, int width, int height, int stride)
    {
        var handler = FrameReady;
        if (handler == null)
            return;

        foreach (var subscriber in handler.GetInvocationList())
        {
            try
            {
                ((Action<byte[], int, int, int>)subscriber)(buffer, width, height, stride);
            }
            catch (Exception ex)
            {
                ReportErrorSafely($"FrameReady callback failed: {ex.Message}");
            }
        }
    }

    private void ReportErrorSafely(string message)
    {
        var handler = Error;
        if (handler == null)
            return;

        foreach (var subscriber in handler.GetInvocationList())
        {
            try
            {
                ((Action<string>)subscriber)(message);
            }
            catch
            {
                // Error reporting must never tear down libmpv's event/render loop.
            }
        }
    }

    // ── Helpers ──────────────────────────────────────────────────────────

    private static string GetPlayerLogPath() => Path.Combine(
        Environment.GetEnvironmentVariable("SILOPLAYER_LOG_DIRECTORY") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SiloPlayer"),
        "mpv_log.txt");

    private void SetOption(string name, string value)
    {
        int err = mpv_set_option_string(_mpvHandle, name, value);
        if (err < 0)
        {
            string errMsg = GetErrorString(err);
            ReportErrorSafely($"mpv_set_option_string({name}, {value}) failed: {errMsg}");
        }
    }

    private static string GetErrorString(int error)
    {
        IntPtr ptr = mpv_error_string(error);
        if (ptr == IntPtr.Zero)
            return $"Unknown error ({error})";
        return Marshal.PtrToStringUTF8(ptr) ?? $"Unknown error ({error})";
    }

    private void ThrowIfNotInitialized()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_nativeReady)
            throw new InvalidOperationException("MpvPlayer is not initialized. Call Initialize() first.");
    }

    // ── Native call leases ───────────────────────────────────────────────

    // Calls from UI and background threads hold a lease while inside libmpv.
    // Teardown sets the flag first, so no new call starts, and destroys the
    // handle only after in-flight calls have returned.
    private const int NativeTeardownFlag = 1 << 30;
    private int _nativeLeases;
    private readonly TaskCompletionSource _nativeCleanupCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>Completes after native workers, the player handle, and its rendering resources are released.</summary>
    public Task NativeCleanupCompletion => _nativeCleanupCompletion.Task;

    private readonly struct NativeLease(MpvPlayer? owner) : IDisposable
    {
        public bool Active => owner != null;
        public void Dispose() => owner?.ExitNative();
    }

    private NativeLease EnterNative()
    {
        if (!_nativeReady || (Volatile.Read(ref _nativeLeases) & NativeTeardownFlag) != 0) return default;
        if ((Interlocked.Increment(ref _nativeLeases) & NativeTeardownFlag) == 0 && _mpvHandle != IntPtr.Zero)
            return new NativeLease(this);
        ExitNative();
        return default;
    }

    private void ExitNative() => Interlocked.Decrement(ref _nativeLeases);

    private void WaitForNativeCallers()
    {
        var spinner = new SpinWait();
        while ((Volatile.Read(ref _nativeLeases) & ~NativeTeardownFlag) != 0)
            spinner.SpinOnce(sleep1Threshold: 20);
    }

    /// <summary>Sets a string property; silently skipped once teardown has begun.</summary>
    private void SetNativeString(string name, string value)
    {
        if (name is "aid" or "sid")
        {
            lock (_asyncSubtitleGate)
            {
                if (name == "sid")
                {
                    _explicitSubtitleRevision++;
                    _explicitSubtitleSid = value;
                }
                using var subtitleLease = EnterNative();
                if (subtitleLease.Active) SetNativeTrack(name, value);
            }
            return;
        }
        using var lease = EnterNative();
        if (lease.Active) mpv_set_property_string(_mpvHandle, name, value);
    }

    // ── Dispose ──────────────────────────────────────────────────────────

    public void Dispose()
    {
        if ((Interlocked.Or(ref _nativeLeases, NativeTeardownFlag) & NativeTeardownFlag) != 0) return;
        _disposed = true;

        // Clear event subscribers to prevent external memory leaks
        PositionChanged = null;
        DurationChanged = null;
        PauseChanged = null;
        PlaybackEnded = null;
        PlaybackRestarted = null;
        Shutdown = null;
        PlaybackError = null;
        DirectStreamError = null;
        OwnedInputFailed = null;
        EofReached = null;
        FileLoaded = null;
        UpscalingStatusChanged = null;
        BufferingChanged = null;
        FrameReady = null;
        ScriptMessageReceived = null;
        Error = null;

        // Even after callers have drained, libmpv can block in its own shutdown.
        // A dedicated background thread keeps that wait off the caller and out of the thread pool.
        new Thread(CleanupAfterNativeCallers)
        {
            IsBackground = true,
            Name = "Silo mpv cleanup",
        }.Start();
    }

    private void CleanupAfterNativeCallers()
    {
        try
        {
            // An in-flight initialization may still be creating and starting native workers.
            lock (_nativeInitializationGate)
            {
                _frameUpdateEvent.Set();
                if (_eventThread?.IsAlive == true) mpv_wakeup(_mpvHandle);
            }
            CancelAsyncSubtitleCommands(_mpvHandle);
            _diagnostics?.Dispose();
            if (_renderThread?.IsAlive == true) _renderThread.Join();
            if (_eventThread?.IsAlive == true) _eventThread.Join();
            WaitForNativeCallers();
            CompleteNativeCleanup();
        }
        catch (Exception error)
        {
            // A native context that was not released can still hold its managed callbacks.
            if (_renderCtx != IntPtr.Zero || _mpvHandle != IntPtr.Zero) GCHandle.Alloc(this);
            _nativeCleanupCompletion.TrySetException(error);
        }
    }

    private void CompleteNativeCleanup()
    {
        // Free the render context only after the render thread is gone.
        if (_renderCtx != IntPtr.Zero)
        {
            mpv_render_context_free(_renderCtx);
            _renderCtx = IntPtr.Zero;
        }

        // Terminate and destroy the mpv instance
        if (_mpvHandle != IntPtr.Zero)
        {
            mpv_terminate_destroy(_mpvHandle);
            _mpvHandle = IntPtr.Zero;
        }

        // Free pinned buffers
        if (_frameBufferPin.IsAllocated)
            _frameBufferPin.Free();
        if (_renderSizePin.IsAllocated)
            _renderSizePin.Free();
        if (_renderStridePin.IsAllocated)
            _renderStridePin.Free();

        // Free render context creation artifacts
        if (_createParamsPtr != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_createParamsPtr);
            _createParamsPtr = IntPtr.Zero;
        }
        if (_apiTypePin.IsAllocated)
            _apiTypePin.Free();

        _frameUpdateEvent.Dispose();
        _nativeCleanupCompletion.TrySetResult();
    }
}
