using System.Globalization;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using SiloPlayer.Core.Models.LiveTv;
using SiloPlayer.Core.Services.LiveTv;
using SiloPlayer.Player;
using SiloPlayer.Services.LiveTv;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace SiloPlayer.Services;

public partial class PlayerService
{
    // The process can exit before mpv releases its mappings or Retire's delayed cleanup runs.
    // Sweep only our two-slot bitmap names, while the app owns the single-instance mutex.
    internal static void ClearLiveArtwork()
    {
        _ = Task.Run(() => LiveDirectRewind.Clear(PlaybackArtworkDirectory("LiveTvRewind")));
        try
        {
            var directory = PlaybackArtworkDirectory("LiveTv");
            if (!Directory.Exists(directory)) return;
            foreach (var file in Directory.EnumerateFiles(directory, "*.bgra"))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (name.Length == 34 && name[32] == '-' && name[33] is '0' or '1' && Guid.TryParseExact(name[..32], "N", out _))
                    TryDelete(file);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// mpv and the on-screen controls, for a live channel. What mpv is told goes through one line off the
    /// UI thread, so a pause, a copy of the picture and the next file keep their order and nobody waits
    /// for mpv. Bitmaps go to the controls as files, as the library's loading cover does.
    /// </summary>
    private sealed partial class LiveSurface(PlayerService player) : ILivePlayerSurface
    {
        // Wide enough for a picture that is blurred.
        private const int PictureWidth = 480;
        /// <summary>mpv shows a bitmap as it is: a fade goes through this many strengths in one file.</summary>
        private const int Steps = 5;
        private static readonly double[] LogoRetrySeconds = [3, 6, 12];
        private const string SourceLogoPath = "/api/v2/tv/channel-logos/";
        private const int LogoPixels = 128;

        /// <summary>Where things are on the frame, as the controls have measured them.</summary>
        private sealed record Layout(int Width, int Height, double Scale, int HeadTile, int CoverTile, CoverHole[] Holes);
        private sealed record Logo(byte[] Encoded, int Width, int Height, int Ground);

        private readonly object _gate = new();
        // Files are written under this one: the UI thread never waits for it.
        private readonly object _fileGate = new();
        private readonly CancellationTokenSource _over = new();
        private readonly Dictionary<string, LiveBitmapFiles> _files = [];
        private Task _line = Task.CompletedTask;
        private Layout? _layout;
        private MpvVideoFrame? _picture;
        // The last picture is being copied: the cover waits for it, and shows no other ground meanwhile.
        private bool _copying;
        private TvPlayChannel? _channel;
        private Logo? _logo;
        private string? _logoKey;
        private long _groundRevision;
        private long _tileRevision;

        internal LiveChannelPlayback? Channel { get; set; }

        private bool Mine => !_over.IsCancellationRequested && ReferenceEquals(player._liveSurface, this);

        /// <summary>Runs in its turn, off the UI thread, while this channel player is the one on screen.</summary>
        private Task InLine(Action<MpvPlayer> run)
        {
            lock (_gate)
                return _line = _line.ContinueWith(_ =>
                {
                    if (!Mine || player._mpv is not { } mpv) return;
                    try { run(mpv); }
                    catch (ObjectDisposedException) { }
                    catch (Exception error) { LogToFile("state_trace.txt", $"Live player command failed: {error.GetType().Name}"); }
                }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }

        public void Load(string url, long load, bool direct) => InLine(mpv =>
        {
            // A program before it was played with its own tracks: a stream has others.
            if (Interlocked.Exchange(ref player._tvTracksChosen, 0) != 0)
            {
                mpv.SetProperty("aid", "auto");
                mpv.SetSubtitleTrack(0);
            }
            mpv.LoadLive(url, load, direct);
        });
        public void SelectLiveCaptions(string url) => InLine(mpv =>
        {
            if (mpv.IsCurrentInput(url)) mpv.SelectLiveCaptions();
        });
        public void SetPaused(bool paused) => InLine(mpv =>
        {
            if (paused) mpv.Pause();
            else mpv.Play();
        });
        public void Seek(double seconds) => InLine(mpv => mpv.Seek(seconds));
        public void SetRefill(double seconds) => InLine(mpv => mpv.SetLiveRefill(seconds));

        public double Position => player._mpv?.Position ?? 0;
        // The observed Position can still be from before the restart. A seek in progress can
        // already name its destination in time-pos without having shown a picture there.
        public double? RestartPosition => player._mpv is { } mpv && mpv.TryGetPropertyFlag("seeking", out var seeking) && !seeking
            ? mpv.GetPropertyDouble("time-pos") : null;
        public double LoadedAhead => player._mpv?.GetPropertyDouble("demuxer-cache-duration") ?? 0;
        public bool HasVideo => player._mpv?.GetPropertyText("vid") != "no";

        private int _checkingVideo;
        private string? _soundAlone;

        public bool HasDirectVideo(string url)
        {
            if (Interlocked.Exchange(ref _checkingVideo, 1) == 0)
                _ = InLine(mpv =>
                {
                    if (mpv.IsCurrentInput(url))
                        Volatile.Write(ref _soundAlone, mpv.GetPropertyText("vid") == "no" ? url : null);
                }).ContinueWith(_ => Volatile.Write(ref _checkingVideo, 0), TaskScheduler.Default);
            return Volatile.Read(ref _soundAlone) != url;
        }

        public Task<LivePlayerReading> ReadPlayerAsync()
        {
            var read = new TaskCompletionSource<LivePlayerReading>(TaskCreationOptions.RunContinuationsAsynchronously);
            InLine(mpv =>
            {
                int? Size(string name) => mpv.GetPropertyDouble(name) is var value and > 0 ? (int)value : null;
                read.TrySetResult(new(Size("osd-width"), Size("osd-height"), Size("video-params/w"), Size("video-params/h"),
                    (long)(mpv.GetPropertyDouble("frame-drop-count") + mpv.GetPropertyDouble("decoder-frame-drop-count")),
                    mpv.GetPropertyDouble("demuxer-cache-duration")));
            }).ContinueWith(_ => read.TrySetResult(new()), TaskScheduler.Default);
            return read.Task;
        }

        public bool IsCurrentInput(string url) => player._mpv?.IsCurrentInput(url) == true;

        public Task HoldPictureAsync()
        {
            // Until the copy is there, the frozen picture itself shows through a dark layer.
            Send("osc-live-frame", "scrim");
            lock (_gate)
            {
                _picture = null;
                _copying = true;
            }
            var copied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            InLine(mpv =>
            {
                try
                {
                    mpv.Pause();
                    var picture = mpv.CaptureVideoFrame(PictureWidth);
                    lock (_gate) _picture = picture;
                }
                finally
                {
                    lock (_gate) _copying = false;
                    copied.TrySetResult();
                }
                ComposeGround();
            }).ContinueWith(_ => copied.TrySetResult(), TaskScheduler.Default);
            return copied.Task;
        }

        public void ShowChannel(TvPlayChannel? channel)
        {
            var before = _channel;
            _channel = channel;
            if (before?.Color != channel?.Color || before == null) ComposeGround();
            var url = channel?.LogoUrl is { Length: > 0 } logo ? player._localAuthority.ApiClient.ResolveServerUrl(logo) : null;
            // A logo is signed again with every read of the channel; the path is the picture.
            var key = url == null ? null : new Uri(url).GetLeftPart(UriPartial.Path) + "|" + channel!.Color + "|" + channel.LogoTone;
            if (key == _logoKey) return;
            _logoKey = key;
            lock (_gate)
            {
                _logo = null;
                _tileRevision++;
            }
            Send("osc-live-tile", "clear");
            if (key != null) _ = LoadLogoAsync(url!, key, channel!);
        }

        public void Send(string message, params string[] arguments)
        {
            // The HUD establishes which surface may enable captions, even across a rapid close and reopen.
            if (message == "osc-live-set") arguments = [.. arguments, _captionOwner];
            player._mpv?.SendScriptMessage([message, .. arguments]);
        }

        public void Toast(string message, bool isError, int milliseconds)
            => App.Services.GetRequiredService<ToastService>().Timed(message, isError, milliseconds);

        public void SetTitle(string title) => player.Title = title;
        public void SetRunning(bool running) => player.UpdateDisplayWakeLock(running && !player._closing);
        public void Close() => _ = player.CloseAsync();

        /// <summary>The controls were laid out: "W H scale head-tile cover-tile", then each button group on the cover as "x y w h radius".</summary>
        public void SetLayout(string[] args)
        {
            var numbers = args.Skip(1).Select(value => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : double.NaN).ToArray();
            if (numbers.Length < 5 || numbers.Any(double.IsNaN) || numbers[0] is < 1 or > 16384 || numbers[1] is < 1 or > 16384) return;
            var holes = new List<CoverHole>();
            for (var at = 5; at + 4 < numbers.Length; at += 5)
                holes.Add(new(numbers[at], numbers[at + 1], numbers[at + 2], numbers[at + 3], numbers[at + 4]));
            _layout = new((int)numbers[0], (int)numbers[1], numbers[2], Math.Clamp((int)numbers[3], 1, 1024), Math.Clamp((int)numbers[4], 1, 1024), [.. holes]);
            ComposeGround();
            ComposeTiles();
        }

        /// <summary>The last picture, blurred and dimmed, or the channel's color where there is none.</summary>
        private void ComposeGround()
        {
            if (_layout is not { } layout) return;
            lock (_gate)
                if (_copying) return;
            var revision = Interlocked.Increment(ref _groundRevision);
            bool Current() => Mine && revision == Interlocked.Read(ref _groundRevision);
            _ = Task.Run(() =>
            {
                if (!Current()) return;
                MpvVideoFrame? picture;
                lock (_gate) picture = _picture;
                var bitmap = picture != null
                    ? LiveCoverBitmap.FromPicture(picture.Pixels, picture.Width, picture.Height, layout.Width, layout.Height, layout.Scale, layout.Holes)
                    : LiveCoverBitmap.Glow(ChannelTile.ColorOf(_channel?.Color)?.Tile, layout.Width, layout.Height, layout.Scale, layout.Holes);
                var (width, height) = LiveCoverBitmap.TargetSize(layout.Width, layout.Height);
                Publish("frame", bitmap, width, height, Current, (path, serial) => ["osc-live-frame", "picture", path, Text(width), Text(height), Text(width * 4), Text(Steps), serial]);
            }).ContinueWith(Report, TaskContinuationOptions.OnlyOnFaulted);
        }

        private void ComposeTiles()
        {
            if (_layout is not { } layout) return;
            Logo? logo;
            long revision;
            lock (_gate)
            {
                logo = _logo;
                revision = ++_tileRevision;
            }
            if (logo == null) return;
            bool Current()
            {
                lock (_gate) return Mine && revision == _tileRevision;
            }
            _ = Task.Run(async () =>
            {
                foreach (var (kind, size, radius) in new[] { ("head", layout.HeadTile, layout.HeadTile / 4d), ("cover", layout.CoverTile, layout.CoverTile / 4d) })
                {
                    if (!Current()) return;
                    var (width, height) = ChannelTileBitmap.LogoSize(size, logo.Width, logo.Height);
                    var pixels = await ScaledAsync(logo.Encoded, width, height).ConfigureAwait(false);
                    var tile = ChannelTileBitmap.Compose(size, radius, logo.Ground, pixels, width, height);
                    Publish("tile-" + kind, tile, size, size, Current, (path, serial) => ["osc-live-tile", kind, path, Text(size), Text(Steps), serial]);
                }
            }).ContinueWith(Report, TaskContinuationOptions.OnlyOnFaulted);
        }

        private static void Report(Task task) => LogToFile("state_trace.txt", $"Live cover not drawn: {task.Exception?.GetBaseException().GetType().Name}");

        private static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);

        /// <summary>
        /// Writes a bitmap in its strengths and tells the controls. Two files take turns, so the one the
        /// controls may be fading through is left alone.
        /// </summary>
        private bool Publish(string kind, byte[] bitmap, int width, int height, Func<bool> current, Func<string, string, string[]> message,
            int strengths = Steps)
        {
            if (!current()) return false;
            var steps = ChannelTileBitmap.InSteps(bitmap, strengths);
            lock (_fileGate)
            {
                if (!current()) return false;
                var directory = PlaybackArtworkDirectory("LiveTv");
                Directory.CreateDirectory(directory);
                if (!_files.TryGetValue(kind, out var files)) _files[kind] = files = new(directory);
                return files.TryPublish(steps, (path, serial) =>
                {
                    lock (_gate)
                        return current() && player._mpv is { } mpv && mpv.TrySendScriptMessage(message(path, Text(serial)));
                });
            }
        }

        private async Task LoadLogoAsync(string url, string key, TvPlayChannel channel)
        {
            var token = _over.Token;
            try
            {
                // The server keeps a source's logo in a few sizes; an uploaded one has its own.
                if (url.Contains(SourceLogoPath, StringComparison.Ordinal)) url += (url.Contains('?') ? "&" : "?") + "w=" + Text(LogoPixels);
                var http = App.Services.GetRequiredService<HttpClient>();
                byte[]? bytes = null;
                for (var attempt = 0; bytes == null; attempt++)
                {
                    using (var response = await http.GetAsync(url, HttpCompletionOption.ResponseContentRead, token).ConfigureAwait(false))
                    {
                        if (response.IsSuccessStatusCode) bytes = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
                        // It is still being fetched, or too much was asked for at once: asked again a little later.
                        else if (response.StatusCode is not (HttpStatusCode.ServiceUnavailable or HttpStatusCode.TooManyRequests) || attempt >= LogoRetrySeconds.Length) return;
                    }
                    if (bytes == null) await Task.Delay(TimeSpan.FromSeconds(LogoRetrySeconds[attempt]), token).ConfigureAwait(false);
                    if (key != _logoKey) return;
                }
                using var stream = await StreamOfAsync(bytes).ConfigureAwait(false);
                var decoder = await BitmapDecoder.CreateAsync(stream);
                int ground;
                if (ChannelTile.ColorOf(channel.Color) is { } color) ground = color.Tile;
                else
                {
                    var light = channel.LogoTone switch
                    {
                        "light" => true,
                        "dark" => false,
                        _ => ChannelTileBitmap.IsLightArt(await ScaledAsync(bytes, 16, 16).ConfigureAwait(false)),
                    };
                    ground = light switch { true => ChannelTile.DarkPlate, false => ChannelTile.LightPlate, null => ChannelTile.PlainTile };
                }
                lock (_gate)
                {
                    if (key != _logoKey || token.IsCancellationRequested) return;
                    _logo = new(bytes, (int)decoder.PixelWidth, (int)decoder.PixelHeight, ground);
                }
                ComposeTiles();
            }
            catch (OperationCanceledException) { }
            // The initials stay: a logo that cannot be had or read moves nothing.
            catch (Exception error) { LogToFile("state_trace.txt", $"Channel logo not shown: {error.GetType().Name}"); }
        }

        private static async Task<InMemoryRandomAccessStream> StreamOfAsync(byte[] bytes)
        {
            var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(bytes));
            stream.Seek(0);
            return stream;
        }

        /// <summary>The logo at this size, in straight alpha: the tile's own ground goes under it.</summary>
        private static async Task<byte[]> ScaledAsync(byte[] encoded, int width, int height)
        {
            using var stream = await StreamOfAsync(encoded).ConfigureAwait(false);
            var decoder = await BitmapDecoder.CreateAsync(stream);
            return await ScaledAsync(decoder, width, height).ConfigureAwait(false);
        }

        private static async Task<byte[]> ScaledAsync(BitmapDecoder decoder, int width, int height)
        {
            var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
                new() { ScaledWidth = (uint)width, ScaledHeight = (uint)height, InterpolationMode = BitmapInterpolationMode.Fant },
                ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
            return data.DetachPixelData();
        }

        /// <summary>The viewer left. The controls may still map a file for a moment.</summary>
        public void Retire()
        {
            ClearScreenLogo();
            _over.Cancel();
            _ = Task.Delay(TimeSpan.FromSeconds(5)).ContinueWith(_ =>
            {
                lock (_fileGate)
                    foreach (var file in _files.Values.SelectMany(entry => entry.Files)) TryDelete(file);
            }, TaskScheduler.Default);
        }
    }
}
