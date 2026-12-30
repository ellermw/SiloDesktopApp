using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.Player;
using SiloPlayer.Services;
using Windows.Graphics;
using Windows.Graphics.Imaging;

/// <summary>
/// A converted stream's styled subtitle is drawn with the fonts of the media file (the plan's font bundle), through the
/// actual PlayerService and libmpv: fonts in time, fonts after the wait, fonts for a track no longer on screen, a server
/// without bundles and a server that refuses one. The bundle holds two of the app's own fonts under made-up names; the
/// server is on this PC and nothing else is contacted.
/// </summary>
internal static class SubtitleFontsNativeFixture
{
    private const string Script = """
        [Script Info]
        ScriptType: v4.00+
        PlayResX: 1280
        PlayResY: 720

        [V4+ Styles]
        Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding
        Style: Dialogue,Sora,64,&H00FFFFFF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,3,0,2,40,40,60,1
        Style: Sign,Material-Design-Iconic-Font,120,&H0000D7FF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,3,0,8,40,40,60,1

        [Events]
        Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text
        Dialogue: 0,0:00:00.00,9:00:00.00,Dialogue,,0,0,0,,The quick brown fox, 1234567890
        Dialogue: 0,0:00:00.00,9:00:00.00,Sign,,0,0,0,,ICONS

        """;

    internal static async Task ObservePlainTextDirectionAsync(Window owner)
    {
        if (owner.AppWindow.Presenter is OverlappedPresenter presenter) presenter.SetBorderAndTitleBar(false, false);
        owner.AppWindow.MoveAndResize(new RectInt32(-20000, -20000, 1280, 720));
        var clip = Path.Combine(Program.ResultDirectory, "subtitle-bidi.y4m");
        var track = Path.Combine(Program.ResultDirectory, "subtitle-bidi.srt");
        var png = Path.Combine(Program.ResultDirectory, "subtitle-bidi-mixed-direction.png");
        WriteClip(clip);
        try
        {
            // The Latin first line distinguishes cue-wide from line-by-line base direction.
            await File.WriteAllTextAsync(track, "1\n00:00:00,000 --> 09:00:00,000\nEnglish keeps the period here.\n"
                + "\u05e9\u05dc\u05d5\u05dd \u05e2\u05d5\u05dc\u05dd.\n...\u0645\u0631\u062d\u0628\u0627 \u0628\u0627\u0644\u0639\u0627\u0644\u0645\n");
            await using var rig = await Rig.StartAsync(owner, clip, "bidi-probe");
            Require(truth("sub-add", track, "select"), "The bidi sample did not load.");
            await Until(() => rig.Player.GetPropertyText("sub-text")?.Contains("English keeps the period here.", StringComparison.Ordinal) == true,
                "The mixed-direction cue was not active.");
            await rig.CaptureAsync(Path.GetFileName(png));
            Program.Log($"PASS: {rig.Player.GetPropertyText("mpv-version")} drew the unmodified mixed-direction SRT cue with its default bidi setting.");

            bool truth(params string[] args) => typeof(MpvPlayer).GetMethod("Command", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(rig.Player, [(object)args]) is true;
        }
        finally
        {
            File.Delete(track);
            File.Delete(clip);
        }
    }

    internal static async Task ObserveAuthoredSidecarAsync(Window owner)
    {
        if (owner.AppWindow.Presenter is OverlappedPresenter presenter) presenter.SetBorderAndTitleBar(false, false);
        const string cue = "1\n00:00:00,000 --> 09:00:00,000\nEnglish keeps the period here.\n"
            + "...\u0645\u0631\u062d\u0628\u0627 \u0628\u0627\u0644\u0639\u0627\u0644\u0645\n"
            + "\u05e9\u05dc\u05d5\u05dd \u05e2\u05d5\u05dc\u05dd -\n"
            + "!\u0643\u064a\u0641 \u062d\u0627\u0644\u0643\n";
        foreach (var (width, height, size) in new[] { (1440, 810, "wide"), (620, 348, "narrow") })
        {
            owner.AppWindow.MoveAndResize(new RectInt32(-20000, -20000, width, height));
            var clip = Path.Combine(Program.ResultDirectory, $"subtitle-bidi-{size}.y4m");
            WriteClip(clip, width, height);
            try
            {
                await using var rig = await Rig.StartAsync(owner, clip, $"bidi-{size}", offered: false);
                rig.Server.PlainSubtitle = cue;
                Require(await rig.SelectAsync(1), "The LTR-authored SRT was not selected through the sidecar route.");
                await Until(() => rig.Player.GetPropertyText("sub-text")?.Contains("\u200e...", StringComparison.Ordinal) == true,
                    "The active sidecar cue did not keep its authored direction.");
                await rig.CaptureAsync($"subtitle-bidi-authored-{size}.png");
                Program.Log($"PASS: the {size} player drew the marked Arabic and Hebrew SRT sidecar through the normal selector.");
            }
            finally { File.Delete(clip); }
        }
    }

    internal static async Task RunAsync(Window owner)
    {
        if (owner.AppWindow.Presenter is OverlappedPresenter presenter) presenter.SetBorderAndTitleBar(false, false);
        owner.AppWindow.MoveAndResize(new RectInt32(-20000, -20000, 1280, 720));
        var clip = Path.Combine(Program.ResultDirectory, "subtitle-fonts.y4m");
        WriteClip(clip);
        try
        {
            var attached = await FontsInTimeAsync(owner, clip);
            var plain = await NoBundleAsync(owner, clip);
            Require(Difference(attached, plain) > .002, "The attached fonts drew the same picture as this PC's fonts; the fixture proves nothing.");
            Program.Log("PASS: the file's attached fonts draw a converted stream's styled subtitle; without them it is drawn with this PC's fonts.");
            await LateFontsAsync(owner, clip, attached, plain);
            await LateFontsForAnotherTrackAsync(owner, clip, attached);
            await LateFontsUnderLiveCaptionsAsync(owner, clip, attached);
            await RefusedAsync(owner, clip, plain, attached);
            await InvalidAddressAsync(owner, clip, plain);
            await InventoryRefreshAsync(owner, clip, attached, renewUrl: false);
            await InventoryRefreshAsync(owner, clip, attached, renewUrl: true);
            await RapidChoicesAsync(owner, clip, attached);
        }
        finally { File.Delete(clip); }
    }

    private static async Task<Frame> FontsInTimeAsync(Window owner, string clip)
    {
        await using var rig = await Rig.StartAsync(owner, clip, "in-time");
        Require(await rig.SelectAsync(0) && rig.ShownSid == rig.MappedSid(0), "The styled subtitle was not shown.");
        var folder = rig.FontFolder!;
        Require(Path.GetFileName(folder).StartsWith("silo-subtitle-fonts-", StringComparison.Ordinal) &&
            Directory.GetFiles(folder).Length == 2 && Directory.GetFiles(folder).All(file => Path.GetExtension(file) == ".ttf" &&
                rig.Server.Fonts.Any(font => font.SequenceEqual(File.ReadAllBytes(file)))),
            "The session's font folder does not hold exactly the bundle's fonts.");
        Require(!Directory.EnumerateFileSystemEntries(Path.GetTempPath(), "*made-up*").Any(), "A name from the bundle reached the disk.");
        var request = rig.Server.FontRequests.Single();
        Require(request.Contains("token=", StringComparison.Ordinal) && !rig.Server.SawAccountHeader, "The bundle was not asked for as its sidecar is.");
        var attached = await rig.CaptureAsync("subtitle-fonts-attached.png");

        // A reload in the same session keeps the folder: no second read, and the fonts are there at once.
        Call(rig.Service, "LoadSubtitles");
        var clock = Stopwatch.StartNew();
        Require(await rig.SelectAsync(0) && clock.Elapsed < TimeSpan.FromSeconds(2.5) && rig.Server.FontRequests.Count == 1 && rig.FontFolder == folder,
            "A reload of the session read its fonts again or waited for them.");
        await rig.UntilFrameAsync(attached, "A reload of the session lost its attached fonts.");

        Call(rig.Service, "StopSubtitleSync");
        Require(!Directory.Exists(folder) && Get(rig.Service, "_attachedSubtitleFonts") == null, "The end of playback left the font folder.");
        Program.Log("PASS: the bundle is read once per session into its own folder, used by a reload and removed at the end.");
        return attached;
    }

    private static async Task<Frame> NoBundleAsync(Window owner, string clip)
    {
        await using var rig = await Rig.StartAsync(owner, clip, "no-bundle", offered: false);
        var clock = Stopwatch.StartNew();
        Require(await rig.SelectAsync(0) && clock.Elapsed < TimeSpan.FromSeconds(2.5), "A server without font bundles made the subtitle wait.");
        Require(rig.Server.FontRequests.IsEmpty && rig.FontFolder == null, "A bundle was asked for that the server did not offer.");
        return await rig.CaptureAsync("subtitle-fonts-none-offered.png");
    }

    private static async Task LateFontsAsync(Window owner, string clip, Frame attached, Frame plain)
    {
        await using var rig = await Rig.StartAsync(owner, clip, "late");
        rig.Server.Hold = true;
        var clock = Stopwatch.StartNew();
        Require(await rig.SelectAsync(0), "The subtitle was not shown without its fonts.");
        Require(clock.Elapsed > TimeSpan.FromSeconds(2.5) && clock.Elapsed < TimeSpan.FromSeconds(6),
            $"The subtitle waited {clock.Elapsed.TotalSeconds:F1} s for its fonts instead of about three.");
        await rig.UntilFrameAsync(plain, "The subtitle without its fonts is not drawn with this PC's.");
        await rig.CaptureAsync("subtitle-fonts-late-before.png");
        var before = rig.ShownSid;
        rig.Server.Release.TrySetResult();
        await Until(() => rig.MappedSid(0) != before, "Late fonts did not reach the subtitle on screen.");
        await rig.UntilFrameAsync(attached, "Late fonts were not drawn.");
        await rig.CaptureAsync("subtitle-fonts-late-after.png");
        Require(rig.ShownSid == rig.MappedSid(0) && !rig.Player.GetSubtitleTrackIds(externalOnly: true).Contains(before) &&
            rig.Player.GetSubtitleTrackIds(externalOnly: true).Count == 1 && rig.Player.IsPaused &&
            rig.Service.ActiveSubtitleServerIndex == 0 && rig.Server.FontRequests.Count == 1,
            "Adding late fonts changed the choice or the pause, or left a second copy of the subtitle.");
        Program.Log("PASS: fonts later than three seconds are added to the subtitle on screen.");
    }

    private static async Task LateFontsForAnotherTrackAsync(Window owner, string clip, Frame attached)
    {
        await using var rig = await Rig.StartAsync(owner, clip, "late-other");
        rig.Server.Hold = true;
        Require(await rig.SelectAsync(0) && await rig.SelectAsync(1), "The fixture could not move from the styled subtitle to the plain one.");
        var plainSid = rig.ShownSid;
        var styledSid = rig.MappedSid(0);
        rig.Server.Release.TrySetResult();
        await Until(() => rig.MappedSid(0) != styledSid, "Late fonts left the earlier subtitle as it was.");
        Require(!rig.Player.GetSubtitleTrackIds(externalOnly: true).Contains(styledSid), "The old styled SID was not retired.");
        Require(rig.ShownSid == plainSid && plainSid == rig.MappedSid(1) && rig.Service.ActiveSubtitleServerIndex == 1, "Late fonts changed the subtitle on screen.");
        Call(rig.Service, "CycleSubtitle", false);
        Require(rig.Service.ActiveSubtitleServerIndex == 0 && rig.ShownSid == rig.MappedSid(0), "Backward cycling skipped the refreshed subtitle.");
        await rig.UntilFrameAsync(attached, "Backward cycling lost the attached fonts.");
        Call(rig.Service, "CycleSubtitle", false);
        Require(rig.Service.ActiveSubtitleServerIndex == -1 && rig.ShownSid <= 0, "Backward cycling did not reach Off.");
        Call(rig.Service, "CycleSubtitle", true);
        Require(rig.Service.ActiveSubtitleServerIndex == 0 && rig.ShownSid == rig.MappedSid(0), "Cycling forward from Off skipped the refreshed subtitle.");
        await rig.UntilFrameAsync(attached, "Forward cycling lost the attached fonts.");
        Require(await rig.SelectAsync(1), "The plain subtitle did not return.");
        var clock = Stopwatch.StartNew();
        Require(await rig.SelectAsync(0) && clock.Elapsed < TimeSpan.FromSeconds(2.5) && rig.ShownSid == rig.MappedSid(0), "The styled subtitle did not return at once.");
        await rig.UntilFrameAsync(attached, "The styled subtitle came back without its fonts.");
        Program.Log("PASS: late fonts preserve the visible track and keyboard access to the refreshed track.");
    }

    private static async Task LateFontsUnderLiveCaptionsAsync(Window owner, string clip, Frame attached)
    {
        await using var rig = await Rig.StartAsync(owner, clip, "late-live");
        rig.Server.Hold = true;
        Require(await rig.SelectAsync(0), "The styled subtitle was not shown before live captions.");
        var styledSid = rig.ShownSid;
        Call(rig.Service, "BeginLiveSubtitleTranslation", 77L, rig.Session.MediaFileId, "fr", "Translation");
        try
        {
            Call(rig.Service, "ApplySubtitleTranslationCues", JsonSerializer.SerializeToElement(new
                { job_id = 77, cues = new[] { new { start = 0, end = 10, text = "Live translation" } } }));
            var liveSid = rig.ShownSid;
            Require(liveSid > 0 && liveSid != styledSid && liveSid == (int)Get(rig.Service, "_liveSubtitleSid")!,
                "Live captions did not cover the styled subtitle.");
            rig.Server.Release.TrySetResult();
            await Until(() => rig.MappedSid(0) != styledSid, "Late fonts did not refresh the covered subtitle.");
            Require(!rig.Player.GetSubtitleTrackIds(externalOnly: true).Contains(styledSid) &&
                (int)Get(rig.Service, "_preLiveSubtitleSid")! == rig.MappedSid(0), "Live captions retained the old SID.");

            // This fixture has no replan grant, so a burn-in pick must roll back.
            rig.Session.SubtitleUrls.Add(new() { Index = 2, TrackId = "dvd", Source = "embedded", Codec = "dvdsub", Delivery = "burn_in_only" });
            Require(!await rig.SelectAsync(2) && rig.ShownSid == liveSid && rig.Service.ActiveSubtitleServerIndex == 0 &&
                ReferenceEquals(Get(rig.Service, "_executedSubtitleTrack"), rig.Session.SubtitleUrls[0]),
                "A refused bitmap pick lost the live captions or the executed styled subtitle.");
        }
        finally { Call(rig.Service, "ClearLiveSubtitleTranslation", true); }
        Require(rig.ShownSid == rig.MappedSid(0), "Ending live captions did not restore the refreshed SID.");
        await rig.UntilFrameAsync(attached, "The restored subtitle lost its attached fonts.");
    }

    private static async Task RefusedAsync(Window owner, string clip, Frame plain, Frame attached)
    {
        await using var rig = await Rig.StartAsync(owner, clip, "refused");
        rig.Server.Refuse = true;
        var clock = Stopwatch.StartNew();
        Require(await rig.SelectAsync(0) && clock.Elapsed < TimeSpan.FromSeconds(2.5), "A refused bundle held the subtitle back.");
        await rig.UntilFrameAsync(plain, "The subtitle without its fonts is not drawn with this PC's.");
        Require(await rig.SelectAsync(1) && await rig.SelectAsync(0) && rig.Server.FontRequests.Count == 1, "A refused bundle was asked for again at once.");
        rig.Server.Refuse = false;
        Call(rig.Service, "LoadSubtitles");
        Require(await rig.SelectAsync(0), "A reload after a failed font read lost the subtitle.");
        await rig.UntilFrameAsync(attached, "The recovery reload did not apply the retried fonts.");
        Require(rig.Server.FontRequests.Count == 2, "The recovery reload did not retry the failed bundle exactly once.");
        Program.Log("PASS: a refused font bundle costs only the fonts.");
    }

    private static async Task InvalidAddressAsync(Window owner, string clip, Frame plain)
    {
        await using var rig = await Rig.StartAsync(owner, clip, "invalid-address");
        rig.Session.SubtitleUrls[0].FontBundleUrl = rig.Server.Origin + "/api/v1/stream/fonts-session/subtitles/0/fonts";
        Require(await rig.SelectAsync(0) && rig.Server.FontRequests.IsEmpty, "A retired font address was used or blocked the sidecar.");
        await rig.UntilFrameAsync(plain, "The valid subtitle was not shown with substitute fonts.");
    }

    private static async Task InventoryRefreshAsync(Window owner, string clip, Frame attached, bool renewUrl)
    {
        await using var rig = await Rig.StartAsync(owner, clip, renewUrl ? "refresh-url" : "refresh");
        if (renewUrl) rig.Session.SubtitleUrls[0].Url += "&st=original";
        rig.Server.Hold = true;
        var initial = rig.SelectAsync(0);
        await Until(() => rig.Cached(0) && !rig.Server.FontRequests.IsEmpty, "The initial sidecar was not ready.");
        Require(!initial.IsCompleted, "The fixture missed the initial font wait.");
        rig.RefreshInventory(renewUrl);
        rig.Server.Release.TrySetResult();
        Require(await initial && rig.Service.ActiveSubtitleServerIndex == 2 && rig.ShownSid == rig.MappedSid(2) &&
            rig.ShownSid > 0 && rig.Server.FontRequests.Count == 1, "The inventory remap retired the initial subtitle.");
        Require(rig.Server.StyledRequests.Count == (renewUrl ? 2 : 1) &&
            (!renewUrl || rig.Server.StyledRequests.Last().Contains("st=replacement", StringComparison.Ordinal)),
            "The remap did not reuse the unchanged sidecar or fetch the renewed URL.");
        await rig.UntilFrameAsync(attached, "The rebound initial subtitle lost its fonts.");
    }

    private static async Task RapidChoicesAsync(Window owner, string clip, Frame attached)
    {
        await using var rig = await Rig.StartAsync(owner, clip, "rapid");
        rig.Server.Hold = true;
        for (var index = 2; index <= 7; index++)
            rig.Session.SubtitleUrls.Add(new() { Index = index, TrackId = $"styled-{index}", Source = "embedded", Codec = "ass",
                Language = "en", Label = $"Styled {index}", Url = $"/api/v2/stream/fonts-session/subtitles/{index}.ass?file_id=42",
                FontBundleUrl = $"/api/v2/stream/fonts-session/subtitles/{index}/fonts?file_id=42&embedded_stream_index={index + 2}" });
        var choices = new List<Task<bool>>();
        for (var index = 2; index <= 7; index++)
        {
            choices.Add(rig.SelectAsync(index));
            await Until(() => rig.Cached(index), "A held bundle blocked the next sidecar.");
        }
        await Until(() => rig.Server.FontRequests.Count >= 2, "The fixture did not hold two font requests.");
        Require((await Task.WhenAll(choices))[^1] && rig.Server.FontRequests.Count == 2, "More than two font reads ran concurrently or the current pick failed.");
        rig.Server.Release.TrySetResult();
        await Until(() => rig.Server.FontRequests.Count >= 3, "The current bundle never got a slot.");
        Require(rig.Server.FontRequests.Count == 3 && rig.Server.FontRequests.Last().Contains("embedded_stream_index=9", StringComparison.Ordinal),
            "An abandoned preflight displaced the current font read.");
        await rig.UntilFrameAsync(attached, "The last selection did not receive its fonts.");
    }

    private sealed class Rig : IAsyncDisposable
    {
        private readonly HttpClient _http = new(new Wire());
        private readonly MpvVideoWindow _video = new();
        private AuthService _auth = null!;
        private PlaybackManager _manager = null!;
        internal FontServer Server { get; } = new();
        internal PlayerService Service { get; private set; } = null!;
        internal MpvPlayer Player { get; } = new();
        internal PlaybackStartResponse Session => _manager.CurrentSession!;
        internal int ShownSid => (int)Math.Round(Player.GetPropertyDouble("sid"));
        internal int MappedSid(int index)
        {
            lock (Get(Service, "_subtitleTrackStateLock")!)
                return ((Dictionary<int, int>)Get(Service, "_loadedExternalSubtitleSids")!).GetValueOrDefault(index);
        }
        internal bool Cached(int index)
        {
            lock (Get(Service, "_subtitleTrackStateLock")!)
                return ((Dictionary<int, string>)Get(Service, "_prefetchedSubtitleFiles")!).ContainsKey(index);
        }
        internal void RefreshInventory(bool renewUrl)
        {
            var previous = Session;
            var next = NewSession(true);
            next.SubtitleUrls[0].Index = 2;
            if (renewUrl) next.SubtitleUrls[0].Url += "&st=replacement";
            lock (Get(Service, "_subtitleSyncGate")!)
            lock (Get(Service, "_subtitleTrackStateLock")!)
            {
                typeof(PlaybackManager).GetProperty("CurrentSession")!.SetValue(_manager, next);
                Call(Service, "AdoptSubtitleInventoryInPlace", previous, next);
                Call(Service, "RestartSupersededSubtitleListRefreshes", next);
            }
        }
        internal string? FontFolder => Get(Service, "_attachedSubtitleFonts") is { } fonts
            ? ((SubtitleFontFolder)fonts.GetType().GetField("Folder")!.GetValue(fonts)!).FolderPath : null;

        internal static async Task<Rig> StartAsync(Window owner, string clip, string name, bool offered = true)
        {
            var rig = new Rig();
            var api = new SiloApiClient(rig._http); api.SetBaseUrl(rig.Server.Origin);
            api.BeginAuthenticationSession(Guid.NewGuid().ToString("N")); api.SetProfile("fixture");
            rig._auth = new AuthService(api, new AuthApi(api));
            var playback = new PlaybackApi(api); var catalog = new CatalogApi(api);
            rig.Service = new PlayerService(playback, catalog, rig._auth, api,
                new SettingsService(Path.Combine(Program.ResultDirectory, "subtitle-fonts-" + name)), new SettingsApi(api));
            rig._manager = new PlaybackManager(playback, catalog, rig._auth, api);
            var session = NewSession(offered);
            typeof(PlaybackManager).GetProperty("CurrentSession")!.SetValue(rig._manager, session);
            Set(rig._manager, "_sessionId", session.SessionId);
            rig._manager.UseWatchDetail(new() { ContentId = "movie", Versions = [new() { FileId = 42 }] });
            rig._video.Create(WinRT.Interop.WindowNative.GetWindowHandle(owner)); rig._video.Show();
            rig.Player.InitializeWithWindow(rig._video.Hwnd); rig._video.SetMpv(rig.Player); rig.Player.SetProperty("ao", "null");
            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            rig.Player.FileLoaded += () => loaded.TrySetResult();
            rig.Player.LoadFile(clip);
            await loaded.Task.WaitAsync(TimeSpan.FromSeconds(8));
            rig.Player.Pause();
            await Until(() => rig.Player.IsPaused && rig.Player.GetPropertyFlag("vo-configured"), "The fixture's picture did not start.");
            Set(rig.Service, "_mpv", rig.Player); Set(rig.Service, "_playbackManager", rig._manager);
            typeof(PlayerService).GetProperty("State")!.SetValue(rig.Service, PlayerState.Expanded);
            typeof(PlayerService).GetProperty("ContentId")!.SetValue(rig.Service, "movie");
            typeof(PlayerService).GetProperty("Versions")!.SetValue(rig.Service, rig._manager.WatchDetail!.Versions);
            return rig;
        }

        private static PlaybackStartResponse NewSession(bool offered) =>
            new() { SessionId = "fonts-session", ProtocolVersion = 3, MediaFileId = 42, PlayMethod = "transcode",
                SubtitleUrls = [
                    new() { Index = 0, TrackId = "styled", Source = "embedded", Codec = "ass", Language = "en", Label = "Styled",
                        Url = "/api/v2/stream/fonts-session/subtitles/0.ass?file_id=42&embedded_stream_index=2",
                        FontBundleUrl = offered ? "/api/v2/stream/fonts-session/subtitles/0/fonts?file_id=42&embedded_stream_index=2" : null },
                    new() { Index = 1, TrackId = "plain", Source = "external", Codec = "srt", Language = "en", Label = "Plain",
                        Url = "/api/v2/stream/fonts-session/subtitles/1.srt?file_id=42" }] };

        // The loaded file's own selection path: read the sidecar and its fonts, then show it.
        internal Task<bool> SelectAsync(int index) => ((Task<bool>)Call(Service, "SelectSubtitleByServerIndexAsync", index, false)!).WaitAsync(TimeSpan.FromSeconds(12));

        internal async Task<Frame> CaptureAsync(string name)
        {
            // The new subtitle is drawn with the next picture: take it once two captures agree.
            var last = await ShootAsync();
            for (var attempt = 0; attempt < 40; attempt++)
            {
                await Task.Delay(100);
                var next = await ShootAsync();
                if (next.Pixels.Any(value => value > 128) && Difference(last, next) == 0)
                {
                    await File.WriteAllBytesAsync(Path.Combine(Program.ResultDirectory, name), next.Png);
                    return next;
                }
                last = next;
            }
            throw new TimeoutException("The subtitle did not settle on the picture.");
        }

        internal async Task UntilFrameAsync(Frame expected, string failure)
        {
            var clock = Stopwatch.StartNew();
            while (Difference(await ShootAsync(), expected) > .0002)
            {
                if (clock.Elapsed > TimeSpan.FromSeconds(6)) throw new InvalidOperationException(failure);
                await Task.Delay(100);
            }
        }

        private async Task<Frame> ShootAsync()
        {
            // A new file each time: Windows refuses to write over one that was just decoded.
            var path = Path.Combine(Program.ResultDirectory, "shot-" + Guid.NewGuid().ToString("N") + ".png");
            Require(typeof(MpvPlayer).GetMethod("Command", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(Player, [(object)new[] { "screenshot-to-file", path, "subtitles" }]) is true, "libmpv took no picture.");
            var png = await File.ReadAllBytesAsync(path);
            File.Delete(path);
            using var stream = new MemoryStream(png).AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(stream);
            var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, new BitmapTransform(),
                ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
            var bytes = pixels.DetachPixelData();
            for (var i = 3; i < bytes.Length; i += 4) bytes[i] = 0;
            return new((int)decoder.PixelWidth, (int)decoder.PixelHeight, bytes, png);
        }

        public async ValueTask DisposeAsync()
        {
            Server.Release.TrySetResult();
            Call(Service, "StopSubtitleSync");
            Set(Service, "_mpv", null); Set(Service, "_playbackManager", null);
            _manager.Dispose(); Service.Dispose(); _auth.Dispose();
            Player.Dispose();
            await Player.NativeCleanupCompletion.WaitAsync(TimeSpan.FromSeconds(8));
            _video.Dispose(); _http.Dispose(); Server.Dispose();
        }
    }

    private sealed record Frame(int Width, int Height, byte[] Pixels, byte[] Png);

    /// <summary>The share of pixels that clearly differ.</summary>
    private static double Difference(Frame one, Frame other)
    {
        Require(one.Width == other.Width && one.Height == other.Height, "The fixture's pictures differ in size.");
        var changed = 0;
        for (var i = 0; i < one.Pixels.Length; i += 4)
            if (Math.Abs(one.Pixels[i] - other.Pixels[i]) > 24 || Math.Abs(one.Pixels[i + 1] - other.Pixels[i + 1]) > 24 ||
                Math.Abs(one.Pixels[i + 2] - other.Pixels[i + 2]) > 24) changed++;
        return changed / (double)(one.Width * one.Height);
    }

    private static void WriteClip(string path, int width = 1280, int height = 720)
    {
        using var stream = File.Create(path);
        stream.Write(Encoding.ASCII.GetBytes($"YUV4MPEG2 W{width} H{height} F1:1 Ip A1:1 C420jpeg\n"));
        var pixels = new byte[width * height * 3 / 2]; Array.Fill(pixels, (byte)128); Array.Fill(pixels, (byte)32, 0, width * height);
        for (var i = 0; i < 10; i++) { stream.Write(Encoding.ASCII.GetBytes("FRAME\n")); stream.Write(pixels); }
    }

    private static async Task Until(Func<bool> predicate, string failure)
    {
        var clock = Stopwatch.StartNew();
        while (!predicate()) { if (clock.Elapsed > TimeSpan.FromSeconds(8)) throw new TimeoutException(failure); await Task.Delay(25); }
    }
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static object? Call(object target, string name, params object?[] args) => target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args);
    private static object? Get(object target, string name) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target);
    private static void Set(object target, string name, object? value) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    private sealed class Wire : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
    }

    private sealed class FontServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        internal string Origin { get; }
        internal volatile bool Hold, Refuse, SawAccountHeader;
        internal string PlainSubtitle { get; set; } = "1\n00:00:00,000 --> 09:00:00,000\nA plain subtitle\n\n";
        internal byte[][] Fonts { get; } = [
            File.ReadAllBytes(Path.Combine(Program.AppDirectory, "Assets", "Fonts", "Sora-VariableFont_wght.ttf")),
            File.ReadAllBytes(Path.Combine(Program.AppDirectory, "libs", "mpv", "fonts", "material-design-iconic-font.ttf"))];
        internal ConcurrentQueue<string> FontRequests { get; } = new();
        internal ConcurrentQueue<string> StyledRequests { get; } = new();
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal FontServer()
        {
            var reserve = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); reserve.Start();
            var port = ((IPEndPoint)reserve.LocalEndpoint).Port; reserve.Stop();
            Origin = $"http://127.0.0.1:{port}"; _listener.Prefixes.Add(Origin + "/"); _listener.Start();
            _ = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    try { var context = await _listener.GetContextAsync(); _ = Task.Run(() => AnswerAsync(context)); }
                    catch (Exception) when (!_listener.IsListening) { break; }
                }
            });
        }

        private async Task AnswerAsync(HttpListenerContext context)
        {
            try
            {
                if (context.Request.Headers["Authorization"] != null || context.Request.Headers["X-Profile-Id"] != null) SawAccountHeader = true;
                var path = context.Request.Url!.AbsolutePath;
                byte[] body;
                if (path.EndsWith("/fonts", StringComparison.Ordinal))
                {
                    FontRequests.Enqueue(context.Request.Url.Query);
                    if (Hold) await Release.Task;
                    if (Refuse) { context.Response.StatusCode = 500; context.Response.Close(); return; }
                    context.Response.ContentType = "application/json";
                    body = JsonSerializer.SerializeToUtf8Bytes(new { items = Fonts.Select((font, index) =>
                        new { name = $"..\\..\\made-up {index}.ttf", data = Convert.ToBase64String(font) }) });
                }
                else if (path.EndsWith(".ass", StringComparison.Ordinal))
                {
                    StyledRequests.Enqueue(context.Request.Url.Query);
                    context.Response.ContentType = "text/x-ssa";
                    // Three icons of the second font's private-use area: no installed font has them.
                    body = Encoding.UTF8.GetBytes(Script.Replace("ICONS", "\uF3AA \uF3A7 \uF267", StringComparison.Ordinal));
                }
                else
                {
                    context.Response.ContentType = "application/x-subrip";
                    body = Encoding.UTF8.GetBytes(PlainSubtitle);
                }
                context.Response.ContentLength64 = body.Length;
                await context.Response.OutputStream.WriteAsync(body);
                context.Response.Close();
            }
            catch (Exception ex) when (ex is HttpListenerException or IOException or ObjectDisposedException) { }
        }

        public void Dispose() { Release.TrySetResult(); _listener.Close(); }
    }
}
