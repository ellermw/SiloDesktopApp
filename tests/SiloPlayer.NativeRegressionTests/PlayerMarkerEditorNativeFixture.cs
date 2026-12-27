using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.Player;
using SiloPlayer.Services;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Graphics.Imaging;

/// <summary>
/// Edit markers in the player, over a real libmpv window with the shipped OSC: the More menu's switch, the panel, the handles on the
/// seek bar, and a save to a scripted server. Everything stays off screen and nothing takes the real mouse; the pictures put the
/// panel over the video at its real place.
/// </summary>
internal static class PlayerMarkerEditorNativeFixture
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly;
    private const int PlayingFile = 48213;

    internal static async Task RunAsync(Window owner)
    {
        var services = typeof(SiloPlayer.App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previousServices = services.GetValue(null);
        var locale = LocaleService.Shared.Current;
        using var wire = new Wire();
        using var http = new HttpClient(wire);
        var api = new SiloApiClient(http); api.SetBaseUrl("https://markers.fixture.invalid"); api.SetProfile("synthetic");
        var settings = new SettingsService(Path.Combine(Program.ResultDirectory, "marker-settings"));
        using var provider = new ServiceCollection().AddSingleton(settings).AddSingleton(api).AddSingleton(http)
            .AddSingleton(new AccessibilityService(settings, new ThemeService(settings, new SettingsApi(api)))).BuildServiceProvider();
        services.SetValue(null, provider);
        using var auth = new AuthService(api, new AuthApi(api));
        var playback = new PlaybackApi(api); var catalog = new CatalogApi(api);
        var service = new PlayerService(playback, catalog, auth, api, settings, new SettingsApi(api));
        var manager = new PlaybackManager(playback, catalog, auth, api);
        var version = new FileVersion
        {
            FileId = PlayingFile, Duration = 1500, AudioTracks = [new AudioTrackInfo { Title = "English" }],
            Chapters = [new() { Index = 0, Title = "Harbour", StartSeconds = 0, EndSeconds = 700 }, new() { Index = 1, Title = "The vote", StartSeconds = 700, EndSeconds = 1500 }],
            Intro = new() { Start = 95, End = 185, Source = "detected", Confidence = .9 }, Credits = new() { Start = 1410, End = 1500, Source = "online" },
            MarkerSegments = [new() { Kind = "intro", StartSeconds = 95, EndSeconds = 185 }, new() { Kind = "credits", StartSeconds = 1410, EndSeconds = 1500 }],
        };
        manager.UseWatchDetail(new()
        {
            ContentId = "episode:s02e06", Type = "episode", Title = "Low Tide", SeriesTitle = "The Lantern Coast", SeasonNumber = 2, EpisodeNumber = 6, Versions = [version],
        });
        await manager.StartSessionAsync(PlayingFile);
        if (owner.AppWindow.Presenter is OverlappedPresenter presenter) presenter.SetBorderAndTitleBar(false, false);
        owner.AppWindow.MoveAndResize(new RectInt32(-20000, -20000, 1440, 810));
        var video = new MpvVideoWindow();
        var mpv = new MpvPlayer();
        var stage = new Stage(owner, service, video, mpv, wire);
        try
        {
            video.Create(WinRT.Interop.WindowNative.GetWindowHandle(owner)); video.Show();
            mpv.InitializeWithWindow(video.Hwnd); video.SetMpv(mpv);
            mpv.SetProperty("ao", "null"); mpv.SetProperty("loop-file", "inf"); mpv.SetProperty("hr-seek", "yes");
            Set(service, "_mpv", mpv); Set(service, "_playbackManager", manager); Set(service, "_videoWindow", video);
            Set(service, "_activeTransportPlan", new PlaybackTransportPlan(PlaybackSemanticMethod.Direct, PlaybackTransportKind.DirectProgressive, false));
            Property(service, "State", PlayerState.Expanded); Property(service, "ContentId", "episode:s02e06");
            Property(service, "Versions", manager.WatchDetail!.Versions);
            Call(service, "WireMpvEvents");
            await stage.LoadAsync(manager);

            // One part that fails leaves the others their own say.
            var failures = new List<string>();
            foreach (var (name, run) in new (string, Func<Task>)[]
            {
                ("offer", () => OfferAsync(stage, auth)), ("edit", () => EditAsync(stage, version)), ("drag", () => DragAsync(stage)),
                ("save", () => SaveAsync(stage, version)), ("refuse", () => RefuseAsync(stage)), ("sizes", () => SizesAsync(stage)),
                ("ownership", () => OwnershipAsync(stage, manager)), ("language", () => LanguageAndTextSizeAsync(stage, settings, locale)),
                ("save ownership", () => SaveOwnershipAsync(stage, api, auth)),
                ("save reload", () => SaveReloadAsync(stage, manager, version)),
                ("save ordering", () => SaveOrderingAsync(stage, version)),
                ("keyboard", () => KeyboardAsync(stage)),
                ("save after close", () => SaveAfterCloseAsync(stage)),
            })
            {
                try { await run(); }
                catch (Exception ex)
                {
                    var error = ex is TargetInvocationException { InnerException: { } inner } ? inner : ex;
                    Program.Log($"FAIL: player-marker-editor {name}: {error}");
                    failures.Add($"{name}: {error.Message}");
                    try { await stage.Picture("failure-" + name); } catch (Exception picture) { Program.Log("No failure picture: " + picture.Message); }
                    LocaleService.Shared.Apply(LocaleService.Shared.Create(locale.Resolution));
                    await stage.ResetAsync();
                }
            }
            Require(failures.Count == 0, string.Join(" | ", failures));
        }
        finally
        {
            LocaleService.Shared.Apply(LocaleService.Shared.Create(locale.Resolution));
            Call(service, "CloseMarkerEditor");
            Call(service, "RetireMarkerEditor");
            Call(service, "RetireNativeMenus");
            Call(service, "StopPlaybackStallWatchdog");
            stage.Dispose();
            Set(service, "_videoWindow", null); Set(service, "_mpv", null); Set(service, "_playbackManager", null);
            manager.Dispose(); service.Dispose();
            services.SetValue(null, previousServices);
            video.Dispose(); mpv.Dispose();
            await Task.Delay(40);
        }
    }

    // -- The switch in the More menu, for a viewer who may edit markers --

    private static async Task OfferAsync(Stage stage, AuthService auth)
    {
        await stage.SizeAsync(1440, 810);
        await stage.PauseAtAsync(300);
        var menu = await stage.MoreAsync();
        Require(string.Join(",", Rows(menu)) == "fill,stats,pip", "More offered marker editing without the permission: " + string.Join(",", Rows(menu)));
        await stage.CloseMenuAsync(menu);
        auth.SetCurrentUser(new UserInfo { Id = "fixture", Role = "user", Permissions = [AuthorizationPolicy.MarkerEdit] });
        menu = await stage.MoreAsync();
        Require(string.Join(",", Rows(menu)) == "fill,stats,markers,pip", "More has the marker switch in the wrong place: " + string.Join(",", Rows(menu)));
        await stage.MenuPicture(menu, "00-more-markers");
        Call(menu, "Select", "markers", true);
        await Until(() => stage.Shown && stage.Frame().Height > 0, "The switch did not open the marker editor.");
        await stage.Settle();
        Require(stage.Editor.ActiveKind == "intro" && !stage.Editor.Dirty && stage.Mpv.IsPaused, "The editor opened with changes, on another kind, or played the video.");
        Require(GetForegroundWindow() != stage.Hwnd, "The panel took the foreground from a pointer.");
        stage.CheckPlace("open");
        Require(stage.Range("Intro") == "1:35 – 3:05" && stage.Range("Recap") == "Not set" && stage.Range("Credits / Outro") == "23:30 – 25:00", "The rows do not show the saved markers.");
        Require(!stage.Button("Save").IsEnabled && stage.Find("Reset all") == null && stage.Find("Set end") != null, "An unchanged draft offered Save or Reset all, or the selected row has no tools.");
        await Until(async () => (await stage.QueryAsync()).Kind == "intro", "The seek bar did not get the draft.");
        await stage.Picture("01-open-1440");
        menu = await stage.MoreAsync();
        Require(AutomationProperties.GetName(RowOf(menu, "markers")).Contains(", On", StringComparison.Ordinal), "The switch is not on while the editor is open.");
        Require(stage.Shown, "Opening More closed the editor.");
        await stage.CloseMenuAsync(menu);
        Program.Log("PASS: More offers Edit markers after Playback info only with the permission, and opens the panel in its place without playing or taking the keyboard.");
    }

    // -- Points set to the playhead --

    private static async Task EditAsync(Stage stage, FileVersion version)
    {
        await stage.EnsureOpenAsync();
        await stage.SeekAsync(300);
        var before = stage.Frame();
        Invoke(stage.Button("Recap, Not set"));
        await stage.Settle();
        Require(stage.Editor.ActiveKind == "recap", "A press on a row did not select it.");
        Require(Near(before, stage.Frame()), $"Selecting another kind moved the panel: {before} -> {stage.Frame()}.");
        Invoke(stage.Button("Set start"));
        await Until(() => stage.Range("Recap") == "5:00 – 6:00", "Set start did not put a minute at the playhead: " + stage.Range("Recap"));
        await stage.SeekAsync(330);
        await Until(() => stage.Text("5:30") != null, "The panel's clock does not follow the playhead.");
        Invoke(stage.Button("Set end"));
        await Until(() => stage.Range("Recap") == "5:00 – 5:30", "Set end did not move the end alone: " + stage.Range("Recap"));
        await stage.Settle();
        Require(stage.Button("Save").IsEnabled && stage.Find("Reset all") != null && stage.Button("Reset Recap marker").IsEnabled, "A changed draft offers no Save or reset.");
        Require(Near(before, stage.Frame()), "Reset all moved the panel.");
        await Until(async () => (await stage.QueryAsync()) is { Kind: "recap", Start: 300, Finish: 330 }, "The seek bar does not show the new recap.");
        await stage.Picture("02-recap-1440");
        Invoke(stage.Button("Clear Recap marker"));
        await Until(() => stage.Range("Recap") == "Not set" && stage.Find("Reset all") == null, "Clear did not take the new marker away.");
        Require(version.Recap == null && version.Intro!.Start == 95, "The draft changed the markers that play.");
        Program.Log("PASS: Set start and Set end use the playhead, a new marker spans a minute, and the panel stays where it is.");
    }

    // -- The handles on the seek bar, and the panel dragged by its head --

    private static async Task DragAsync(Stage stage)
    {
        await stage.EnsureOpenAsync();
        await stage.SeekAsync(330);
        Invoke(stage.Button("Intro, "));
        await Until(async () => (await stage.QueryAsync()).Kind == "intro", "The seek bar did not select the intro.");
        var bar = await stage.QueryAsync();
        await stage.PointAsync("osc-mouse-move", bar.At(185), bar.Y, "true");
        await stage.PointAsync("osc-mouse-down", bar.At(185), bar.Y, "single");
        foreach (var second in new[] { 200, 260, 320, 400 }) await stage.PointAsync("osc-mouse-move", bar.At(second), bar.Y, "true");
        await Until(() => stage.Range("Intro") == "1:35 – 6:40", "The panel does not follow the dragged handle: " + stage.Range("Intro"));
        await stage.Picture("03-drag-1440", pointer: false);
        // Far past the other end: half a second stays between them.
        await stage.PointAsync("osc-mouse-move", bar.At(20), bar.Y, "true");
        await stage.PointAsync("osc-mouse-up", bar.At(20), bar.Y);
        await stage.PointAsync("osc-video-click", bar.At(20), bar.Y);
        await Until(() => stage.Editor["intro"] is { Start: 95, End: 95.5 }, $"The handle went past the other end: {stage.Editor["intro"]}.");
        Require(stage.Mpv.IsPaused && Math.Abs(stage.Mpv.Position - 330) < 2, "Dragging a handle played or sought the video.");
        Invoke(stage.Button("Reset Intro marker"));
        await Until(() => !stage.Editor.Dirty && stage.Range("Intro") == "1:35 – 3:05", "Reset did not give the intro back.");

        var home = stage.Frame();
        Call(stage.Panel, "BeginDrag", 0, 0);
        Call(stage.Panel, "DragTo", (int)(400 * stage.Scale), (int)(-120 * stage.Scale));
        Require(Near(stage.Frame(), new(home.X + 400, home.Y - 120, home.Width, home.Height)), $"The panel did not follow its head: {home} -> {stage.Frame()}.");
        Call(stage.Panel, "DragTo", (int)(9000 * stage.Scale), (int)(9000 * stage.Scale));
        var corner = stage.Frame();
        Require(Math.Abs(corner.X + corner.Width - (1440 - 8)) <= 1 && Math.Abs(corner.Y + corner.Height - (810 - 8)) <= 1, $"The panel left the player: {corner}.");
        Call(stage.Panel, "DragTo", 0, 0);
        Set(stage.Panel, "_dragging", false);
        Require(Near(home, stage.Frame()), "The panel did not come back to where the drag began.");
        Program.Log("PASS: a handle moves the draft and its row without a seek, stops before the other end, and the panel is dragged inside the player.");
    }

    // -- Save: the changed kinds, and the markers that play --

    private static async Task SaveAsync(Stage stage, FileVersion version)
    {
        await stage.EnsureOpenAsync();
        await stage.SeekAsync(110);
        Invoke(stage.Button("Intro, "));
        Invoke(stage.Button("Set start"));
        Invoke(stage.Button("Credits / Outro, "));
        await stage.Settle();
        Invoke(stage.Button("Clear Credits / Outro marker"));
        var held = stage.Wire.Held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Invoke(stage.Button("Save"));
        await Until(() => stage.Wire.Saves.Count == 1, "Save sent nothing.");
        await stage.Settle();
        Require(stage.Shown && !stage.Button("Save").IsEnabled, "The panel closed, or Save stayed on, before the server answered.");
        await stage.Picture("04-saving-1440");
        held.SetResult(); stage.Wire.Held = null;
        await Until(() => !stage.Shown, "The panel did not close after the save.");
        Require(stage.Wire.Saves.Single() == """PUT /api/v2/markers/files/48213 {"intro":{"start_seconds":110,"end_seconds":185},"credits":null}""", "Save sent more or less than the changed kinds: " + stage.Wire.Saves.Single());
        Require(version is { Intro: { Start: 110, End: 185, Source: null }, Credits: null } && version.MarkerSegments!.Single() is { Kind: "intro", StartSeconds: 110 }, "The markers that play did not follow the save.");
        await Until(async () => (await stage.QueryAsync()) is { Kind: "", SavedIntro: 110 }, "The controls kept the draft or the old marker.");
        await stage.Picture("05-saved-1440", panel: false);
        Program.Log("PASS: Save sends the changed kinds alone to the playing file, waits with the panel open, and the skip range follows at once.");
    }

    private static async Task RefuseAsync(Stage stage)
    {
        await stage.OpenAsync();
        var before = stage.Frame();
        Invoke(stage.Button("Clear Intro marker"));
        stage.Wire.Refuse = true;
        Invoke(stage.Button("Save"));
        await Until(() => stage.Editor.Error != null && stage.Text("The file is locked") != null, "A refused save said nothing: " + stage.Editor.Error);
        await stage.Settle();
        var after = stage.Frame();
        Require(Math.Abs(before.Y + before.Height - after.Y - after.Height) <= 1 && after.Height > before.Height, $"The message moved the panel's lower edge: {before} -> {after}.");
        Require(stage.Editor.Dirty && stage.Button("Save").IsEnabled, "A refused save lost the draft.");
        await stage.Picture("06-refused-1440");
        stage.Wire.Refuse = false;
        Invoke(stage.Button("Cancel"));
        await Until(() => !stage.Shown && !stage.Editor.Editing, "Cancel did not close the editor.");
        Require(stage.Wire.Saves.Count == 2, "A refused save was sent again.");
        Program.Log("PASS: a refused save keeps the draft and says why, and Cancel closes without a save.");
    }

    private static async Task SizesAsync(Stage stage)
    {
        await stage.OpenAsync();
        await stage.SizeAsync(1920, 1080);
        await stage.Settle();
        stage.CheckPlace("1920");
        await stage.Picture("07-open-1920");
        await stage.SizeAsync(860, 560);
        await stage.Settle();
        stage.CheckPlace("860");
        await stage.Picture("08-open-860");
        await stage.SizeAsync(460, 700);
        await stage.Settle();
        stage.CheckPlace("460");
        await stage.Picture("09-open-460");
        await stage.SizeAsync(1440, 810);
        await stage.Settle();
        stage.CheckPlace("back at 1440");
        Program.Log("PASS: the panel keeps its place above the controls at every size of the player.");
    }

    // -- What ends a draft, and what only hides it --

    private static async Task OwnershipAsync(Stage stage, PlaybackManager manager)
    {
        await stage.EnsureOpenAsync();
        Invoke(stage.Button("Set end"));
        Require(stage.Editor.Dirty, "Set end changed nothing.");
        var service = stage.Service;
        Property(service, "State", PlayerState.Minimized);
        Call(service, "SyncCompanion");
        await Until(() => !stage.Shown, "The panel stayed over a minimized player.");
        Require(stage.Editor is { Editing: true, Dirty: true }, "Minimizing threw the draft away.");
        await Until(async () => (await stage.QueryAsync()).Kind == "", "The minimized player kept the draft on its bar.");
        Property(service, "State", PlayerState.Expanded);
        Call(service, "SyncCompanion");
        await Until(() => stage.Shown, "The panel did not come back with the player.");
        Require(stage.Editor.Dirty, "The draft was lost on the way back.");

        // Back leaves the player in the browser build too, but never with markers being edited.
        var session = manager.CurrentSession!;
        var file = session.MediaFileId;
        try
        {
            session.MediaFileId = 7;
            Call(service, "SyncCompanion");
            await Until(() => !stage.Shown && !stage.Editor.Editing, "A draft outlived the file it was made on.");
            Call(service, "ToggleMarkerEditor", false);
            Require(!stage.Editor.Editing, "An unknown playing file inherited another version's markers.");
        }
        finally { session.MediaFileId = file; }
        Require(stage.Wire.Saves.Count == 2, "Something saved by itself.");
        Program.Log("PASS: a minimized player hides the panel and keeps the draft, and another file closes it.");
    }

    private static async Task SaveOwnershipAsync(Stage stage, SiloApiClient api, AuthService auth)
    {
        var count = stage.Wire.Saves.Count;
        await stage.OpenAsync();
        stage.Editor.SetEdge("intro", true, 20);
        var user = auth.CurrentUser!;
        auth.SetCurrentUser(new UserInfo { Id = "fixture", Role = "user", Permissions = [] });
        try
        {
            await (Task)Call(stage.Service, "SaveMarkersAsync")!;
            Require(!stage.Editor.Editing && !stage.Editor.Saving && stage.Wire.Saves.Count == count, "Revoked access still allowed a save.");
        }
        finally { auth.SetCurrentUser(user); }

        await stage.OpenAsync();
        stage.Editor.SetEdge("intro", true, 20);
        api.SetProfile("replacement");
        await (Task)Call(stage.Service, "SaveMarkersAsync")!;
        Require(!stage.Editor.Editing && !stage.Editor.Saving && stage.Wire.Saves.Count == count, "A replacement profile submitted the old draft.");

        await stage.OpenAsync();
        var saving = await stage.HoldSaveAsync(20);
        Call(stage.Service, "CloseMarkerEditor");
        api.SetProfile("synthetic");
        await stage.OpenAsync();
        stage.Editor.SetEdge("intro", true, 30);
        await saving();
        Require(stage.Editor is { Editing: true, Saving: false, Error: null, Dirty: true } && stage.Editor["intro"] is { Start: 30 },
            "The retired save affected the next profile's draft.");
        Call(stage.Service, "CloseMarkerEditor");
    }

    private static async Task SaveReloadAsync(Stage stage, PlaybackManager manager, FileVersion version)
    {
        await stage.OpenAsync();
        var session = manager.CurrentSession!;
        var finish = await stage.HoldSaveAsync(25);
        try
        {
            Property(manager, "CurrentSession", null!);
            stage.Editor.SetEdge("intro", true, 35);
            await finish();
            Require(version.Intro?.Start == 25 && stage.Editor is { Editing: true, Dirty: true, Saving: false }, "A session gap lost a successful save or subsequent edit.");
            stage.Editor.Reset("intro");
            Require(stage.Editor["intro"]?.Start == 25, "Reset kept the pre-save baseline across a reload.");
        }
        finally { Property(manager, "CurrentSession", session); }

        finish = await stage.HoldSaveAsync(28);
        try
        {
            session.MediaFileId = 7;
            await finish();
            Require(!stage.Editor.Editing && !stage.Editor.Saving && version.Intro?.Start == 28, "A version switch discarded the accepted edit.");
        }
        finally { session.MediaFileId = PlayingFile; }
    }

    private static async Task SaveOrderingAsync(Stage stage, FileVersion version)
    {
        await stage.OpenAsync();
        var finish = await stage.HoldSaveAsync(20);
        Call(stage.Service, "ApplyRealtimeMarkersUpdated", JsonSerializer.SerializeToElement(new { file_id = PlayingFile, intro = new { start_seconds = 20, end_seconds = 185 } }));
        using var newer = JsonDocument.Parse(Wire.CurrentMarkers);
        Call(stage.Service, "ApplyRealtimeMarkersUpdated", newer.RootElement);
        await finish();
        Require(stage.Wire.MarkerReads == 1 && version.Intro is { Start: 30, Source: "manual" } && version.MarkerSegments?.Count == 2,
            "A late save replayed old timing over a newer announcement or dropped its occurrences.");
    }

    private static async Task SaveAfterCloseAsync(Stage stage)
    {
        await stage.OpenAsync();
        var finish = await stage.HoldSaveAsync(45);
        var service = stage.Service;
        var content = service.ContentId!;
        var freshness = (WatchDetailFreshness<WatchDetailResponse>)Get(service, "_watchDetailFreshness")!;
        Property(service, "State", PlayerState.Idle);
        Property(service, "ContentId", null!);
        try
        {
            var cached = await freshness.ReadAsync(content, _ => Task.FromResult(new WatchDetailResponse { ContentId = content }), CancellationToken.None);
            Require(freshness.IsCurrent(cached), "The pre-save watch snapshot was not current.");
            await finish();
            Require(!freshness.IsCurrent(cached), "A save after close left the cached watch snapshot current.");
        }
        finally { Property(service, "ContentId", content); Property(service, "State", PlayerState.Expanded); }
    }

    private static async Task LanguageAndTextSizeAsync(Stage stage, SettingsService settings, AppLocale locale)
    {
        await stage.SeekAsync(130);
        await stage.OpenAsync();
        Invoke(stage.Find("Set start")!);
        stage.Language("de");
        await Until(() => stage.Find("Speichern") != null, "The open panel kept its English words.");
        await stage.Settle();
        Require(!Descendants<TextBlock>(stage.Root).Any(block => Shows(block) && block.IsTextTrimmed), "Words of the German panel are cut.");
        await stage.Picture("10-german-1440");
        stage.Language("ar");
        await stage.Settle();
        await Until(() => stage.Root.FlowDirection == FlowDirection.RightToLeft, "The panel was not mirrored.");
        Require(Math.Abs(stage.Frame().X - 24) <= 1, $"The mirrored panel left its side of the player: {stage.Frame()}.");
        await stage.Picture("11-arabic-1440");
        LocaleService.Shared.Apply(LocaleService.Shared.Create(locale.Resolution));
        Call(stage.Service, "RefreshPlaybackText");
        Call(stage.Service, "CloseMarkerEditor");

        var saved = settings.Load(); saved.UiTextScale = "x-large"; settings.Save(saved);
        try
        {
            Call(stage.Service, "RetireMarkerEditor");
            await stage.OpenAsync();
            Invoke(stage.Find("Set start")!);
            await stage.Settle();
            await stage.Picture("12-large-text-1440");
            Call(stage.Service, "CloseMarkerEditor");
            Call(stage.Service, "RetireMarkerEditor");
        }
        finally { saved.UiTextScale = "default"; settings.Save(saved); }
        Program.Log("PASS: the open panel follows the interface language, mirrors in its place, cuts no word, and grows with the text size.");
    }

    // -- Escape and the player's keys. Last, because it moves the keyboard to the panel --

    private static async Task KeyboardAsync(Stage stage)
    {
        await stage.OpenAsync();
        Invoke(stage.Find("Set start")!);
        Call(stage.Service, "HandleUnhandledPlaybackEscape");
        await Task.Delay(200);
        Require(stage.Service.State == PlayerState.Expanded && stage.Shown && stage.Editor.Dirty, "Escape threw the marker edits away or left the player.");
        await Until(() => FocusManager.GetFocusedElement(stage.Root.XamlRoot) is Button focused && AutomationProperties.GetName(focused).StartsWith("Intro, ", StringComparison.Ordinal),
            "Escape did not take the keyboard to the selected kind.");
        var keys = stage.Panel.GetType().GetMethod("PlayerKey", Any)!;
        Require(keys.Invoke(null, [Windows.System.VirtualKey.Space]) is "SPACE" && keys.Invoke(null, [Windows.System.VirtualKey.Left]) is "LEFT" && keys.Invoke(null, [Windows.System.VirtualKey.Enter]) == null,
            "The panel sends the player the wrong keys.");
        Call(stage.Service, "ToggleMarkerEditor", false);
        await Until(() => !stage.Shown && !stage.Editor.Editing, "The switch did not close the editor.");
        Program.Log("PASS: Escape moves the keyboard to the panel and keeps the edits, and the switch closes it.");
    }

    // -- The player under test --

    private sealed record Bar(double X1, double X2, double Y, double Duration, int Width, int Height, double Alpha)
    {
        public string Kind { get; init; } = "";
        public double Start { get; init; }
        public double Finish { get; init; }
        public double SavedIntro { get; init; }
        public double MoreX { get; init; }
        public double MoreY { get; init; }
        public bool Scope { get; init; }
        internal double At(double seconds) => X1 + (X2 - X1) * seconds / Duration;
    }

    private sealed class Stage : IDisposable
    {
        private readonly Window _owner;
        private readonly ConcurrentDictionary<string, TaskCompletionSource<Bar>> _queries = new();
        private readonly TaskCompletionSource _scriptReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private (double Width, double Height) _size;

        internal Stage(Window owner, PlayerService service, MpvVideoWindow video, MpvPlayer mpv, Wire wire)
        {
            _owner = owner; Service = service; Video = video; Mpv = mpv; Wire = wire;
            mpv.ScriptMessageReceived += OnMessage;
        }

        internal PlayerService Service { get; }
        internal MpvVideoWindow Video { get; }
        internal MpvPlayer Mpv { get; }
        internal Wire Wire { get; }
        internal PlayerMarkerEditor Editor => (PlayerMarkerEditor)Get(Service, "_markerEditor")!;
        internal object Panel => Get(Service, "_markerPanel") ?? throw new InvalidOperationException("There is no marker panel.");
        internal bool Shown => Get(Service, "_markerPanel") is { } panel && Get(panel, "Shown") is true;
        internal FrameworkElement Root => (FrameworkElement)Get(Panel, "Root")!;
        internal IntPtr Hwnd => (IntPtr)Get(Panel, "_hwnd")!;
        internal double Scale => Math.Max(96, GetDpiForWindow(Video.Hwnd)) / 96d;

        private void OnMessage(string[] args)
        {
            if (args.Length == 0) return;
            if (args[0] == "silo-marker-fixture-ready") _scriptReady.TrySetResult();
            else if (args[0] == "silo-marker-fixture" && args.Length > 2 && _queries.TryRemove(args[1], out var waiting))
                waiting.TrySetResult(JsonSerializer.Deserialize<Bar>(args[2], new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!);
        }

        internal async Task LoadAsync(PlaybackManager manager)
        {
            var script = Path.Combine(Program.ResultDirectory, "marker-observer.lua");
            await File.WriteAllTextAsync(script, await File.ReadAllTextAsync(Path.Combine(Program.AppDirectory, "libs", "mpv", "scripts", "silo-osc.lua")) + """

                -- Fixture-only observation in the same Lua scope as the real OSC.
                mp.register_script_message('osc-marker-fixture-query', function(id)
                    compute_layout()
                    local sb, more = state.layout.seek_bar or {}, state.layout.btn_more or {}
                    local edit = state.marker_edit
                    local range = edit and edit.ranges[edit.kind] or {}
                    mp.commandv('script-message', 'silo-marker-fixture', id, require('mp.utils').format_json({
                        x1 = sb.x1 or 0, x2 = sb.x2 or 0, y = sb.draw_y or 0, duration = state.duration, width = state.osd_width, height = state.osd_height,
                        alpha = state.current_alpha, kind = edit and edit.kind or '', start = range.start or 0, finish = range.finish or 0,
                        savedIntro = state.marker_segments and state.marker_segments[1] and state.marker_segments[1].start_seconds or 0,
                        moreX = more.cx or 0, moreY = more.cy or 0, scope = state.native_more_scope ~= nil}))
                end)
                mp.commandv('script-message', 'silo-marker-fixture-ready')
                """);
            Command(Mpv, "load-script", script);
            await _scriptReady.Task.WaitAsync(TimeSpan.FromSeconds(8));
            var clip = Path.Combine(Program.ResultDirectory, "marker-video.y4m");
            await File.WriteAllBytesAsync(clip, Clip());
            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Loaded() => loaded.TrySetResult();
            Mpv.FileLoaded += Loaded;
            try { Mpv.LoadFile(clip); await loaded.Task.WaitAsync(TimeSpan.FromSeconds(8)); }
            finally { Mpv.FileLoaded -= Loaded; }
            Call(Service, "StopPlaybackStallWatchdog");
            await Until(() => Mpv.GetPropertyFlag("vo-configured") && Service.Duration > 1400, "The synthetic video did not settle.");
            // What a real load leaves behind: the file that is on screen belongs to the session.
            var outputType = typeof(PlayerService).GetNestedType("NativeOutputOwner", BindingFlags.NonPublic)!;
            var output = Activator.CreateInstance(outputType, (Func<bool>)(() => true), Get(Service, "_playbackFileGeneration"), clip)!;
            Set(output, "Session", manager.CurrentSession); Set(output, "FileLoaded", true);
            Set(Service, "_nativeOutputOwner", output);
            Set(Service, "_transportHasFirstOutput", true);
            Call(Service, "SendChapterListToOsc");
            Call(Service, "SendMarkersToOsc");
            Mpv.SendScriptMessage("osc-set-title", "The Lantern Coast", "Season 2, Episode 6 · Low Tide");
            Call(Service, "PublishNativeMenuScopes");
        }

        internal async Task SizeAsync(double width, double height)
        {
            _size = (width, height);
            var (w, h) = ((int)Math.Round(width * Scale), (int)Math.Round(height * Scale));
            _owner.AppWindow.MoveAndResize(new RectInt32(-20000, -20000, w, h));
            _owner.AppWindow.ResizeClient(new SizeInt32(w, h));
            Video.SynchronizePosition();
            await Until(async () => await QueryAsync() is var bar && bar.Width == w && bar.Height == h, $"The video did not take the size {w}x{h}.");
            await Task.Delay(250);
            Mpv.SendScriptMessage("osc-show");
        }

        internal async Task PauseAtAsync(double seconds)
        {
            Service.SetPaused(true);
            await Until(() => Mpv.IsPaused, "The clip did not pause.");
            await SeekAsync(seconds);
        }

        internal async Task SeekAsync(double seconds)
        {
            // Exact: a seek to the nearest key frame ends a second early in this clip.
            Call(Service, "SeekCore", seconds, false, false);
            await Until(() => Math.Abs(Mpv.Position - seconds) < .01 && Math.Abs(Service.Position - seconds) < .01, $"The clip did not reach {seconds}.");
        }

        internal Task EnsureOpenAsync() => Shown && Editor.Editing ? Settle() : OpenAsync();

        internal async Task ResetAsync()
        {
            if (Get(Service, "_nativeMenu") is { } menu) Call(menu, "Input", "cancel");
            Wire.Held?.TrySetResult(); Wire.Held = null; Wire.Refuse = false;
            Mpv.SendScriptMessage("osc-mouse-cancel");
            Property(Service, "State", PlayerState.Expanded);
            Call(Service, "RefreshPlaybackText");
            await Task.Delay(300);
            Call(Service, "CloseMarkerEditor");
            await SizeAsync(1440, 810);
            await PauseAtAsync(300);
        }

        internal async Task OpenAsync()
        {
            Call(Service, "ToggleMarkerEditor", false);
            await Until(() => Shown && Frame().Height > 0, "The marker editor did not open.");
            await Settle();
        }

        internal async Task<Func<Task>> HoldSaveAsync(double start)
        {
            Editor.SetEdge("intro", true, start);
            var count = Wire.Saves.Count;
            var held = Wire.Held = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var saving = (Task)Call(Service, "SaveMarkersAsync")!;
            await Until(() => Wire.Saves.Count == count + 1, "The marker PUT did not start.");
            return () => { Wire.Held = null; held.SetResult(); return saving; };
        }

        internal async Task<object> MoreAsync()
        {
            Mpv.SendScriptMessage("osc-show");
            Bar bar = null!;
            await Until(async () => (bar = await QueryAsync()) is { MoreX: > 0, Scope: true, Alpha: > .9 }, "The controls have no More button.");
            await PointAsync("osc-mouse-move", bar.MoreX, bar.MoreY, "true");
            await PointAsync("osc-mouse-down", bar.MoreX, bar.MoreY, "single");
            await PointAsync("osc-mouse-up", bar.MoreX, bar.MoreY);
            await Until(() => Get(Service, "_nativeMenu") is { } menu && ((ListView)Get(menu, "_list")!).ActualHeight > 0, "More did not open.");
            await Task.Delay(120);
            return Get(Service, "_nativeMenu")!;
        }

        internal async Task CloseMenuAsync(object menu)
        {
            Call(menu, "Input", "cancel");
            await Until(() => Get(Service, "_nativeMenu") == null, "More did not close.");
            await Task.Delay(120);
        }

        internal Task PointAsync(string message, double x, double y, params string[] more)
        {
            Mpv.SendScriptMessage([message, x.ToString("R", CultureInfo.InvariantCulture), y.ToString("R", CultureInfo.InvariantCulture), .. more]);
            return Task.Delay(40);
        }

        internal async Task<Bar> QueryAsync()
        {
            var id = Guid.NewGuid().ToString("N");
            var waiting = _queries[id] = new(TaskCreationOptions.RunContinuationsAsynchronously);
            try { Mpv.SendScriptMessage("osc-marker-fixture-query", id); return await waiting.Task.WaitAsync(TimeSpan.FromSeconds(4)); }
            finally { _queries.TryRemove(id, out _); }
        }

        internal void Language(string tag)
        {
            LocaleService.Shared.Apply(LocaleService.Shared.Create(AppLocaleResolution.Resolve(tag, [], tag == "ar" ? "ar-SA" : tag)));
            Call(Service, "RefreshPlaybackText");
        }

        // -- The panel as a viewer sees it --

        internal Button? Find(string name) => Descendants<Button>(Root).FirstOrDefault(button => Shows(button) && AutomationProperties.GetName(button).StartsWith(name, StringComparison.Ordinal));
        internal Button Button(string name) => Find(name) ?? throw new InvalidOperationException($"The panel has no {name}: {string.Join(" | ", Descendants<Button>(Root).Where(Shows).Select(AutomationProperties.GetName))}.");
        internal TextBlock? Text(string part) => Descendants<TextBlock>(Root).FirstOrDefault(block => Shows(block) && block.Text.Contains(part, StringComparison.Ordinal));
        internal string Range(string kind) => AutomationProperties.GetName(Button(kind + ", "))[(kind.Length + 2)..];

        /// <summary>Two looks at the same layout, so nothing on the way is measured.</summary>
        internal async Task Settle()
        {
            string Layout() => Frame() + string.Join("|", Descendants<FrameworkElement>(Root).Where(element => element is TextBlock or Microsoft.UI.Xaml.Controls.Button && Shows(element))
                .Select(element => element.TransformToVisual(Root).TransformBounds(new(0, 0, element.ActualWidth, element.ActualHeight)).ToString()));
            for (var pass = 0; pass < 40; pass++)
            {
                var before = Layout();
                await Task.Delay(60);
                if (pass > 1 && before == Layout()) return;
            }
        }

        /// <summary>The panel over the video, in the video's own units: what its window lets through of it.</summary>
        internal Rect Frame()
        {
            Require(GetWindowRect(Video.Hwnd, out var video), "The video window is gone.");
            Require(GetWindowRect(Hwnd, out var own), "The panel's window is gone.");
            Require(GetWindowRgnBox(Hwnd, out var outline) != 0, "The panel's window has no outline.");
            return new((own.Left + outline.Left - video.Left) / Scale, (own.Top + outline.Top - video.Top) / Scale, (outline.Right - outline.Left) / Scale, (outline.Bottom - outline.Top) / Scale);
        }

        internal void CheckPlace(string when)
        {
            var frame = Frame();
            var wide = _size.Width >= 640;
            double side = wide ? 24 : 16, width = Math.Min(352, _size.Width - 16), top = Math.Max(8, _size.Height - (wide ? 176 : 160) - frame.Height);
            Require(Math.Abs(frame.X - side) <= 1 && Math.Abs(frame.Width - width) <= 1.5 && Math.Abs(frame.Y - top) <= 1.5, $"The panel is in the wrong place ({when}): {frame} over {_size}.");
            var content = (FrameworkElement)Get(Panel, "Frame")!;
            Require(Math.Abs(content.ActualHeight - frame.Height) <= 1.5 && Math.Abs(content.ActualWidth - frame.Width) <= 1.5, $"The window's outline does not fit the panel ({when}).");
        }

        internal async Task MenuPicture(object menu, string name)
        {
            var target = new RenderTargetBitmap();
            await target.RenderAsync((Grid)Get(menu, "_root")!);
            var pixels = (await target.GetPixelsAsync()).ToArray();
            for (var at = 0; at < pixels.Length; at += 4)
            {
                var keep = 255 - pixels[at + 3];
                for (var channel = 0; channel < 3; channel++) pixels[at + channel] = (byte)Math.Min(255, pixels[at + channel] + 19 * keep / 255);
                pixels[at + 3] = 255;
            }
            await Encode(name, target.PixelWidth, target.PixelHeight, pixels);
        }

        /// <summary>The video with its controls, and the panel over it at its own place.</summary>
        internal async Task Picture(string name, bool panel = true, bool pointer = true)
        {
            // The pointer rests on the picture, so no control is lit by it.
            if (pointer) await PointAsync("osc-mouse-move", _size.Width * Scale * .7, _size.Height * Scale * .3, "true");
            Mpv.SendScriptMessage("osc-show");
            await Until(async () => (await QueryAsync()).Alpha > .99, "The controls did not show.");
            await Task.Delay(120);
            var path = Path.Combine(Program.ResultDirectory, name + ".png");
            Command(Mpv, "screenshot-to-file", path, "window");
            int width, height; byte[] pixels;
            using (var read = new MemoryStream(await File.ReadAllBytesAsync(path)).AsRandomAccessStream())
            {
                var decoder = await BitmapDecoder.CreateAsync(read);
                (width, height) = ((int)decoder.PixelWidth, (int)decoder.PixelHeight);
                pixels = (await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, new BitmapTransform(),
                    ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage)).DetachPixelData();
            }
            if (panel && Shown)
            {
                Require(GetWindowRect(Video.Hwnd, out var frame), "The video window is gone.");
                Require(GetWindowRect(Hwnd, out var place), "The panel's window is gone.");
                var target = new RenderTargetBitmap();
                await target.RenderAsync(Root);
                var over = (await target.GetPixelsAsync()).ToArray();
                int left = place.Left - frame.Left, top = place.Top - frame.Top;
                for (var y = Math.Max(0, -top); y < target.PixelHeight && y + top < height; y++)
                for (var x = Math.Max(0, -left); x < target.PixelWidth && x + left < width; x++)
                {
                    int from = 4 * (y * target.PixelWidth + x), to = 4 * ((y + top) * width + x + left);
                    var keep = 255 - over[from + 3];
                    for (var channel = 0; channel < 3; channel++) pixels[to + channel] = (byte)Math.Min(255, over[from + channel] + pixels[to + channel] * keep / 255);
                }
            }
            for (var alpha = 3; alpha < pixels.Length; alpha += 4) pixels[alpha] = 255;
            await Encode(name, width, height, pixels);
        }

        private static async Task Encode(string name, int width, int height, byte[] pixels)
        {
            using var picture = new MemoryStream();
            using var stream = picture.AsRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)width, (uint)height, 96, 96, pixels);
            await encoder.FlushAsync();
            await File.WriteAllBytesAsync(Path.Combine(Program.ResultDirectory, name + ".png"), picture.ToArray());
        }

        public void Dispose() => Mpv.ScriptMessageReceived -= OnMessage;
    }

    // -- The scripted server --

    private sealed class Wire : HttpMessageHandler
    {
        internal const string CurrentMarkers = """{"file_id":48213,"intro":{"start_seconds":30,"end_seconds":185,"source":"manual"},"marker_segments":[{"kind":"intro","start_seconds":30,"end_seconds":185},{"kind":"intro","start_seconds":700,"end_seconds":720}]}""";
        internal int MarkerReads;
        internal readonly List<string> Saves = [];
        internal volatile TaskCompletionSource? Held;
        internal volatile bool Refuse;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Require(request.RequestUri!.Host == "markers.fixture.invalid", "The fixture attempted external networking.");
            var path = request.RequestUri.AbsolutePath;
            if (path.Contains("/markers/", StringComparison.Ordinal))
            {
                if (request.Method == HttpMethod.Get) { MarkerReads++; return Json(CurrentMarkers); }
                Saves.Add($"{request.Method} {path} {await request.Content!.ReadAsStringAsync(ct)}");
                if (Held is { } held) await held.Task.WaitAsync(ct);
                return Refuse ? Json("""{"type":"about:blank","title":"Conflict","status":409,"detail":"The file is locked by a scan.","code":"conflict"}""", HttpStatusCode.Conflict)
                    : Json("""{"file_id":"48213","intro":{},"credits":{},"recap":{},"preview":{},"marker_segments":[]}""");
            }
            if (path.Contains("/settings/", StringComparison.Ordinal)) return Json("{}", HttpStatusCode.NotFound);
            return Json(path.EndsWith("/capabilities", StringComparison.Ordinal) ? """{"allowed":true,"state":"available","protocol_versions":[3],"features":["fixed_media_file_v1"],"installation_id":"11111111-1111-4111-8111-111111111111"}"""
                : path.EndsWith("/start", StringComparison.Ordinal) ? """
                    {"protocol_version":3,"outcome":"playable","session_id":"marker-fixture","playback_plan":{
                    "plan_id":"marker-plan","plan_attempt_key":"synthetic","session_id":"marker-fixture","effective_media_file_id":48213,
                    "delivery":"original_http","stream":{"url":"https://markers.fixture.invalid/unused.y4m"},
                    "timeline":{"can_seek_anywhere":true},"source":{"duration_seconds":1500},
                    "selected_tracks":{"audio":null,"subtitle":null},"subtitle":{"mode":"off","inventory":[]}}}
                    """
                : request.Method == HttpMethod.Delete ? """{"outcome":"stopped"}""" : """{"outcome":"applied"}""");
        }

        private static HttpResponseMessage Json(string body, HttpStatusCode code = HttpStatusCode.OK) => new(code)
        {
            Content = new StringContent(body, Encoding.UTF8, code == HttpStatusCode.Conflict ? "application/problem+json" : "application/json"),
        };
    }

    // -- Helpers --

    /// <summary>25 minutes at one frame a second: a dusk sky over a darker coast, so the controls have a picture behind them.</summary>
    private static byte[] Clip()
    {
        const int width = 64, height = 36;
        using var clip = new MemoryStream();
        clip.Write(Encoding.ASCII.GetBytes($"YUV4MPEG2 W{width} H{height} F1:1 Ip A1:1 C420jpeg\n"));
        var frame = new byte[width * height * 3 / 2];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++) frame[y * width + x] = (byte)(y < 24 ? 120 - 2 * y + x / 4 : 46 - x / 8);
        Array.Fill(frame, (byte)140, width * height, width * height / 4);
        Array.Fill(frame, (byte)118, width * height * 5 / 4, width * height / 4);
        for (var index = 0; index < 1500; index++) { clip.Write(Encoding.ASCII.GetBytes("FRAME\n")); clip.Write(frame); }
        return clip.ToArray();
    }

    private static IEnumerable<string> Rows(object menu) => ((ListView)Get(menu, "_list")!).Items.OfType<ListViewItem>().Select(row => (string)row.Tag);
    private static ListViewItem RowOf(object menu, string id) => ((ListView)Get(menu, "_list")!).Items.OfType<ListViewItem>().Single(row => (string)row.Tag == id);

    private static MemberInfo Member(object target, string name)
    {
        for (var type = target.GetType(); type != null; type = type.BaseType)
        {
            if (type.GetField(name, Any) is { } field) return field;
            if (type.GetProperty(name, Any) is { } property) return property;
        }
        throw new MissingMemberException(target.GetType().Name, name);
    }
    private static object? Get(object target, string name) => Member(target, name) is FieldInfo field ? field.GetValue(target) : ((PropertyInfo)Member(target, name)).GetValue(target);
    private static void Set(object target, string name, object? value) => ((FieldInfo)Member(target, name)).SetValue(target, value);
    private static void Property(object target, string name, object value) => target.GetType().GetProperty(name)!.SetValue(target, value);
    private static object? Call(object target, string method, params object?[] arguments)
    {
        for (var type = target.GetType(); type != null; type = type.BaseType)
            if (type.GetMethod(method, Any) is { } found) return found.Invoke(target, arguments);
        throw new MissingMethodException(target.GetType().Name, method);
    }
    private static void Command(MpvPlayer player, params string[] arguments) =>
        Require(typeof(MpvPlayer).GetMethod("Command", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(player, [arguments]) is true, "A fixture command failed: " + arguments[0]);

    private static void Invoke(Button button) =>
        ((IInvokeProvider)FrameworkElementAutomationPeer.CreatePeerForElement(button).GetPattern(PatternInterface.Invoke)).Invoke();

    private static bool Shows(UIElement element)
    {
        for (DependencyObject? at = element; at != null; at = VisualTreeHelper.GetParent(at))
            if (at is UIElement { Visibility: Visibility.Collapsed } or UIElement { Opacity: 0 }) return false;
        return element is not FrameworkElement sized || sized.ActualWidth > 0 && sized.ActualHeight > 0;
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match) yield return match;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }

    private static bool Near(Rect one, Rect other) =>
        Math.Abs(one.X - other.X) <= 1.5 && Math.Abs(one.Y - other.Y) <= 1.5 && Math.Abs(one.Width - other.Width) <= 1.5 && Math.Abs(one.Height - other.Height) <= 1.5;

    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static Task Until(Func<bool> ready, string message) => Until(() => Task.FromResult(ready()), message);
    private static async Task Until(Func<Task<bool>> ready, string message)
    {
        var watch = Stopwatch.StartNew();
        while (!await ready())
        {
            if (watch.Elapsed > TimeSpan.FromSeconds(12)) throw new InvalidOperationException(message);
            await Task.Delay(25);
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { internal int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int GetWindowRgnBox(IntPtr hwnd, out NativeRect box);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
}
