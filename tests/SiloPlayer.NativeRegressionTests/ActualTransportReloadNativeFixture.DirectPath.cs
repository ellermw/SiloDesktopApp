using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.DirectConnections;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.DirectConnections;
using SiloPlayer.Player;
using SiloPlayer.Services;
using SiloPlayer.Tests;
using Windows.Graphics;

/// <summary>
/// Direct connections through the real player: libmpv decodes media that arrives over a real gateway pipe, the path is then lost
/// or left, and the player has to carry on by itself. The helper, the server and the credentials are scripted; nothing leaves the
/// machine.
/// </summary>
internal static partial class ActualTransportReloadNativeFixture
{
    private const string DirectPathServer = "https://direct-path.fixture.invalid";
    private const string DirectPathOriginal = DirectPathServer + "/stream/direct/clip";
    // Far enough in that a restart from the beginning cannot pass for a resume (a recovery steps back 2 s, a retry after a stop 4 s).
    private const double LossAfterSeconds = 8;

    internal static async Task DirectPathAsync(Window owner)
    {
        if (owner.AppWindow.Presenter is OverlappedPresenter presenter) presenter.SetBorderAndTitleBar(false, false);
        owner.AppWindow.MoveAndResize(new RectInt32(-20000, -20000, 1280, 720));
        var failures = new List<string>();
        foreach (var scenario in new[] { "helper-exit-remux", "helper-exit-original", "path-refused-original", "direct-only-original", "plan-leaves-path" })
        {
            try { Program.Log($"PASS: direct path {scenario}: {await CheckDirectPathAsync(owner, scenario)}"); }
            catch (Exception error)
            {
                Program.Log($"FAIL: direct path {scenario}: {error}");
                failures.Add(scenario + ": " + error.Message);
            }
        }
        Require(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    private static async Task<string> CheckDirectPathAsync(Window owner, string scenario)
    {
        var remux = scenario == "helper-exit-remux";
        var directOnly = scenario == "direct-only-original";
        var clip = DirectPathClip();
        await using var rig = new DirectPathRig(clip, directOnly ? DirectConnectionValues.PathDirectOnly : null);
        await rig.StartAsync();
        using var media = new HeldMedia(); media.ReleaseAll();
        using var wire = new DirectPathWire(media.Origin, remux); using var http = new HttpClient(wire);
        var api = new SiloApiClient(http); api.SetBaseUrl(DirectPathServer); api.SetProfile("synthetic");
        using var auth = new AuthService(api, new AuthApi(api)); var playback = new PlaybackApi(api); var catalog = new CatalogApi(api);
        using var service = new PlayerService(playback, catalog, auth, api,
            new SettingsService(Path.Combine(Program.ResultDirectory, scenario, "settings")), new SettingsApi(api), rig.Routing);
        using var manager = new PlaybackManager(playback, catalog, auth, api) { DirectMedia = rig.Routing };
        var version = new FileVersion { FileId = 42, Duration = 30 };
        manager.UseWatchDetail(new() { ContentId = "synthetic-direct", Type = "movie", Versions = [version] });
        await manager.StartSessionAsync(42, 0, audioTrackIndex: 0);
        Require(wire.Starts.Count == 1 && Text(wire.Starts.First(), "media_transport") == "direct" && manager.CurrentSession!.DirectTransport != null,
            "The start did not ask for the direct path or did not bind it.");

        using var lifetime = new CancellationTokenSource(); using var video = new MpvVideoWindow(); using var mpv = new MpvPlayer();
        var regularReads = new ConcurrentQueue<long>();
        typeof(MpvPlayer).GetProperty("DirectHttpHandlerFactory", Private)!.SetValue(mpv,
            (Func<HttpMessageHandler>)(() => new RegularOriginal(clip, regularReads)));
        video.Create(WinRT.Interop.WindowNative.GetWindowHandle(owner)); video.Show();
        mpv.InitializeWithWindow(video.Hwnd); video.SetMpv(mpv); mpv.SetProperty("ao", "null");
        Set(service, "_mpv", mpv); Set(service, "_videoWindow", video); Set(service, "_playbackManager", manager); Set(service, "_playbackCts", lifetime);
        typeof(PlayerService).GetProperty("State")!.SetValue(service, PlayerState.Expanded);
        typeof(PlayerService).GetProperty("ContentId")!.SetValue(service, "synthetic-direct");
        typeof(PlayerService).GetProperty("Versions")!.SetValue(service, manager.WatchDetail!.Versions);
        Call(service, "WireMpvEvents");
        Command(mpv, "load-script", Path.Combine(Program.AppDirectory, "libs", "mpv", "scripts", "silo-osc.lua"));
        bool RegularMediaOpened() => remux ? media.WasStarted(1) : !regularReads.IsEmpty;
        bool Playing() => (bool)Get(service, "_transportHasFirstOutput")! && !service.IsLoading && !service.IsSwitchingContent &&
            Get(service, "_loadedMediaInitCts") == null && !mpv.IsPaused && !service.IsPaused;
        object? Terminal() => Get(service, "_playbackTerminalState");
        try
        {
            var prepare = (Task)Call(service, "PreparePlaybackTransportAsync", manager.CurrentSession, version, manager.StreamUrl, 0d, CancellationToken.None)!;
            await prepare; var prepared = prepare.GetType().GetProperty("Result")!.GetValue(prepare);
            Call(service, "ApplyPreparedTransport", prepared); Call(service, "BeginOwnedMpvLoad", prepared, false, null, null);
            await Reached(Playing, 10, "The direct media did not start playing.");
            Require(service.ConnectionPathLabel == DirectConnectionPathLabel.Direct, "Playback info does not name the direct path: " + service.ConnectionPathLabel);
            await Reached(() => service.Position >= LossAfterSeconds, 15, "The direct media did not keep playing.");
            Require(!rig.Gateway.Requests.IsEmpty && !RegularMediaOpened(), "Direct media was read outside the gateway.");
            Require(wire.Replans.IsEmpty && Terminal() == null, "Undisturbed direct playback was replanned.");

            if (scenario == "plan-leaves-path")
            {
                // The server answers an inventory refresh with the same original on the regular path: mpv must not stay on the pipe.
                using var announcement = JsonDocument.Parse("""{"file_id":42,"subtitle_id":7}""");
                await (Task)Call(service, "ApplySubtitleReadyAsync", announcement.RootElement, manager.CurrentSession.SessionId)!;
                Require(Text(wire.Replans.Single(), "media_transport") == "direct", "An inventory refresh did not keep asking for the session's path.");
                await Reached(() => RegularMediaOpened() && Playing(), 10, "The plan left the direct path but mpv did not follow it.");
                Require(service.ConnectionPathLabel == DirectConnectionPathLabel.Regular, "Playback info still names the path the plan left.");
                rig.ExitHelper();
                await StaysPlaying(1, "The loss of a path nothing uses disturbed playback.");
                return "the media was reloaded on the regular path, and losing the old path afterwards changed nothing";
            }

            var lostAt = service.Position;
            if (scenario == "path-refused-original") rig.RefusePath();
            else rig.ExitHelper();

            if (directOnly)
            {
                await Reached(() => Terminal() != null, 10, "A lost path did not stop a Direct only device.");
                Require((bool)Terminal()!.GetType().GetProperty("SwitchToAutomatic")!.GetValue(Terminal())!, "The stop does not offer Switch to Automatic.");
                Require(wire.Replans.IsEmpty && wire.Starts.Count == 1 && !RegularMediaOpened(), "A Direct only device reached for the regular path.");
                Require(service.ConnectionPathLabel == DirectConnectionPathLabel.Regular, "Playback info still names the lost path.");
                await (Task)Call(service, "SwitchToAutomaticFromTerminalAsync")!;
                await Reached(() => Terminal() == null && RegularMediaOpened() && Playing(), 10, "Switch to Automatic did not resume playback.");
                Require(rig.Persisted.SequenceEqual([DirectConnectionValues.PathAutomatic]), "Switch to Automatic did not save the setting.");
                Require(wire.Replans.IsEmpty && wire.Starts.Count == 2 && Text(wire.Starts.Last(), "media_transport") == "regular",
                    "The retry was not one fresh regular start.");
                var retriedAt = service.Position;
                Require(retriedAt >= lostAt - 4.5 && retriedAt <= lostAt + 1, $"The retry resumed at {retriedAt:F1} after a stop at {lostAt:F1}.");
                await StaysPlaying(0, "The resumed playback did not continue.");
                return $"stopped at {lostAt:F1} s with no regular request, then resumed at {retriedAt:F1} s on the regular path";
            }

            await Reached(() => !wire.Replans.IsEmpty, 10, "The lost path was not replanned.");
            var replan = wire.Replans.First();
            Require(Text(replan, "media_transport") == "regular" && Text(replan, "operation") == "failure_recovery" &&
                replan.GetProperty("failure").GetProperty("classification").GetString() == PlaybackManager.DirectPathUnavailableClassification &&
                replan.GetProperty("attempted_plan_keys").GetArrayLength() == 0, "The lost path was reported as a failed plan: " + replan);
            Require(!replan.TryGetProperty("bandwidth_estimate_kbps", out _) && !replan.TryGetProperty("observed_throughput_kbps", out _),
                "A lost path taught the server a limit.");
            var position = replan.GetProperty("position_seconds").GetDouble();
            Require(position >= lostAt - 2.5 && position <= lostAt + 1, $"The replan asked for {position:F1} s after a loss at {lostAt:F1} s.");
            await Reached(() => RegularMediaOpened() && Playing(), 10, "Playback did not continue on the regular path.");
            var resumedAt = service.Position;
            Require(resumedAt >= position - .5 && resumedAt <= position + 2, $"The regular media opened at {resumedAt:F1} s instead of {position:F1} s.");
            Require(service.ConnectionPathLabel == DirectConnectionPathLabel.Regular, "Playback info still names the lost path.");
            await StaysPlaying(1, "The recovery was repeated.");
            Require(wire.Starts.Count == 1, "The lost path started a new session.");
            return $"lost at {lostAt:F1} s, one regular replan at {position:F1} s, playing again from {resumedAt:F1} s by itself";
        }
        finally
        {
            Call(service, "CancelPendingTransportRestarts"); Call(service, "CancelPendingFileLoadTimeout");
            Call(service, "CancelPendingLoadedMediaInitialization"); Call(service, "StopPlaybackStallWatchdog");
            Call(service, "RetireNativeMenus"); Call(service, "UnwireMpvEvents"); Call(service, "WatchDirectTransport", new object?[] { null });
            mpv.Stop(); Call(service, "StopDirectStreamProxy");
            Set(service, "_mpv", null); Set(service, "_videoWindow", null); Set(service, "_playbackManager", null);
        }

        // Moves on for more than a second with no further request to the server and no stop.
        async Task StaysPlaying(int replans, string message)
        {
            var from = service.Position;
            await Reached(() => service.Position >= from + 1.2, 10, message);
            Require(wire.Replans.Count == replans && Terminal() == null && Playing(), message);
        }
    }

    private static string? Text(JsonElement body, string name) => body.TryGetProperty(name, out var value) ? value.GetString() : null;

    private static async Task Reached(Func<bool> condition, double seconds, string message)
    {
        var deadline = Environment.TickCount64 + (long)(seconds * 1000);
        while (!condition())
        {
            Require(Environment.TickCount64 < deadline, message);
            await Task.Delay(25);
        }
    }

    /// <summary>Thirty seconds of 160x90 video, about 650 kB for each second.</summary>
    private static byte[] DirectPathClip()
    {
        using var clip = new MemoryStream(); clip.Write(Encoding.ASCII.GetBytes("YUV4MPEG2 W160 H90 F30:1 Ip A1:1 C420jpeg\n"));
        var pixels = new byte[160 * 90 * 3 / 2]; Array.Fill(pixels, (byte)128);
        for (var frame = 0; frame < 900; frame++) { Array.Fill(pixels, (byte)(32 + frame % 100), 0, 160 * 90); clip.Write(Encoding.ASCII.GetBytes("FRAME\n")); clip.Write(pixels); }
        return clip.ToArray();
    }

    private static (int From, int To) DirectPathRange(RangeHeaderValue? range, int length)
    {
        var asked = range?.Ranges.Single();
        return ((int)(asked?.From ?? 0), (int)Math.Min(asked?.To ?? length - 1, length - 1));
    }

    /// <summary>An enrolled device whose helper is scripted and whose gateway is a real pipe that serves the clip at about 1 MB/s.</summary>
    private sealed class DirectPathRig : IAsyncDisposable
    {
        private readonly FakeDirectEngineHost _engine = new();
        private readonly DirectConnectionService _service;
        private volatile bool _refused;
        internal DirectConnectionPipeHttpServer Gateway { get; } = new();
        internal DirectMediaRouting Routing { get; }
        internal ConcurrentQueue<string> Persisted { get; } = new();

        internal DirectPathRig(byte[] clip, string? connectionPath)
        {
            var clock = new DirectConnectionTestClock();
            _service = new(new FakeDirectConnectionsApi(clock), _engine, new DirectConnectionNodeKeyStore(new DirectConnectionMemoryCredentials()),
                connectionPath, clock, new DirectConnectionCaptureLog(), new FakeDirectConnectionInstanceLock());
            Routing = new DirectMediaRouting(connectionPath, Persisted.Enqueue);
            Routing.Attach(_service);
            Gateway.Respond = request =>
            {
                if (_refused)
                    return DirectConnectionPipeResponse.Answer(502, "Bad Gateway", (DirectConnectionGateway.ErrorHeader, DirectMediaPathClassifier.PathNotReady));
                var ranged = request.Headers.TryGetValue("Range", out var header);
                var (from, to) = DirectPathRange(ranged ? RangeHeaderValue.Parse(header!) : null, clip.Length);
                var headers = new List<(string, string)> { ("Content-Type", "application/octet-stream") };
                if (ranged) headers.Add(("Content-Range", $"bytes {from}-{to}/{clip.Length}"));
                return new(ranged ? 206 : 200, ranged ? "Partial Content" : "OK", headers, clip[from..(to + 1)], Pace: TimeSpan.FromMilliseconds(40));
            };
        }

        internal async Task StartAsync()
        {
            _service.SetAccount(new DirectConnectionSession(DirectPathServer, "direct-path-fixture", 1));
            await Reached(() => Volatile.Read(ref _engine.Current) != 0, 5, "The helper was not started.");
            _engine.RaiseStarted(pipe: Gateway.PipeName, processId: Environment.ProcessId);
            await Reached(() => _service.CanStartDirectSession, 5, "The device was not enrolled.");
            _engine.Raise(new DirectEnginePath("direct", false));
            await Reached(() => Routing.PathClass == DirectConnectionPathClass.Direct, 5, "The direct path was not published.");
        }

        /// <summary>The helper ends unexpectedly: the service reports its gateway as gone.</summary>
        internal void ExitHelper() => _engine.Raise(new DirectEngineExited(1, true));

        /// <summary>The path breaks under the media: the body ends early, and every later request is answered <c>path_not_ready</c>.</summary>
        internal void RefusePath() { _refused = true; Gateway.DropConnections(); }

        public async ValueTask DisposeAsync()
        {
            Routing.Dispose();
            await _service.DisposeAsync();
            await Gateway.DisposeAsync();
        }
    }

    /// <summary>The same original on the regular path, for the in-process reader. Records where each read began.</summary>
    private sealed class RegularOriginal(byte[] clip, ConcurrentQueue<long> reads) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Require(request.RequestUri!.AbsoluteUri == DirectPathOriginal, "An unexpected address was read on the regular path.");
            var (from, to) = DirectPathRange(request.Headers.Range, clip.Length);
            reads.Enqueue(from);
            var content = new ByteArrayContent(clip, from, to - from + 1);
            content.Headers.ContentRange = new(from, to, clip.Length);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content, RequestMessage = request });
        }
    }

    /// <summary>Answers a start with the path it asked for and every replan with the regular path.</summary>
    private sealed class DirectPathWire(string origin, bool remux) : HttpMessageHandler
    {
        internal ConcurrentQueue<JsonElement> Starts { get; } = new();
        internal ConcurrentQueue<JsonElement> Replans { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Require(request.RequestUri?.Host == new Uri(DirectPathServer).Host, "Synthetic API attempted external networking."); var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/capabilities")) return Json("""{"allowed":true,"state":"available","protocol_versions":[3],"features":["fixed_media_file_v1"],"installation_id":"11111111-1111-4111-8111-111111111111"}""");
            if (path.Contains("/settings/")) return new(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
            var start = path.EndsWith("/start");
            if (!start && !path.EndsWith("/replan")) return Json("""{"outcome":"applied"}""");
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var asked = body.RootElement.Clone();
            (start ? Starts : Replans).Enqueue(asked);
            var transport = start ? Text(asked, "media_transport") ?? "regular" : "regular";
            var session = start ? "direct-session-" + Starts.Count : "direct-session-1";
            var key = start ? "start-" + Starts.Count : "replan-" + Replans.Count;
            var position = !start && remux ? asked.GetProperty("position_seconds").GetDouble() : 0;
            return Json(JsonSerializer.Serialize(new { protocol_version = 3, outcome = "playable", session_id = session, playback_plan = new {
                plan_id = "plan-" + key, plan_attempt_key = "key-" + key, session_id = session, effective_media_file_id = 42,
                delivery = remux ? "server_remux_progressive" : "original_http", media_transport = transport,
                stream = new { url = !remux ? DirectPathOriginal : transport == "direct" ? DirectPathServer + "/api/v2/stream/remux.y4m" : origin + "/1.y4m", protocol = "http_progressive" },
                timeline = new { can_seek_anywhere = !remux, timeline_offset_seconds = position }, source = new { duration_seconds = 30 },
                selected_tracks = new { audio = new { id = "file:42:audio:0", index = 0 }, subtitle = (object?)null }, subtitle = new { mode = "off", inventory = Array.Empty<object>() } } }));
        }

        private static HttpResponseMessage Json(string value) => new(HttpStatusCode.OK) { Content = new StringContent(value, Encoding.UTF8, "application/json") };
    }
}
