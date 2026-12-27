using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer;
using SiloPlayer.Core.Models.Tv;
using SiloPlayer.Core.Services.LiveTv;
using SiloPlayer.Core.Services.Tv;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.Services.LiveTv;
using Windows.System;

/// <summary>
/// The channel list beside the picture (official #7062), in the same shell and player as the rest of the live player's test, over a
/// lineup of two hundred thousand channels. Keys are posted to the list's own window, never to the system; a captured picture
/// is the video window with the list's window laid where it stands on it.
/// </summary>
internal static partial class LiveTvPlaybackNativeFixture
{
    private const int TrayLineup = 200_000, Named = 90;
    // The 47th channel: with others before and after it, and one of each kind around it.
    private const string Playing = "n46";
    private const string LaterTitle = "Harbor Nights: The Long Way Home";

    // Name, color, program ("" for nothing scheduled, "~" for no listings), mark, group.
    private static readonly (string Name, string Color, string Program, string? Mark, string Group)[] Stations =
    [
        ("Harbour One", "blue", "The Lighthouse", null, "Coast"), ("Garden", "green", "The Kitchen Garden", null, "Home"), ("News Now", "red", "Evening Report", "live", "News"),
        ("Cinema West", "purple", "Night Train", null, "Movies"), ("Open Studio", "orange", "~", null, "Music"), ("Arena Sports", "teal", "The Final", "live", "Sports"),
        ("Classic Reel", "red", "A Long Winter's Journey Through the Mountains of the Forgotten Northern Kingdom and Home Again", "new", "Movies"), ("Quiet Channel", "", "", null, "Music"),
        ("Planet Docs", "teal", "Rivers of the North", null, "Documentary"), ("Court Side", "orange", "Championship Tennis", "live", "Sports"), ("Northern Drama", "blue", "Tidewater", "premiere", "Drama"),
        ("Pop Loop", "pink", "~", null, "Music"), ("Kids Lagoon", "", "Pip and the Lighthouse", null, "Kids"), ("Cinema Nova", "purple", "The Glass Horizon", null, "Movies"),
        ("Vinyl & Co", "", "Late Night Sessions", null, "Music"), ("Scrambled Vision", "slate", "Closed Circuit", null, "Movies"), ("Harbor News 24 International", "amber", "Harbor City at Lakeside", "live", "News"),
        ("Weather Desk", "cyan", "Tomorrow's Sky", null, "News"),
    ];

    private static readonly string[] FirstNumbers = ["2", "4-1", "4-2", "5.1", "5.2", "7", "8", "9", "10", "11", "12-1", "12-2"];

    private sealed class Guide : ILivePage
    {
        internal bool Enabled { get; set; }
        internal bool UseHost { get; set; } = true;
        public bool CanShowInGuide => Enabled;
        internal List<(string? Browse, string? ProfileId)> Opened { get; } = [];
        public void Open(string? browse, string? profileId) => Opened.Add((browse, profileId));
        /// <summary>What was asked to stand beside the picture.</summary>
        internal List<(string ChannelId, string? Browse)> Docked { get; } = [];
        public ILiveDock CreateDock(string channelId, string? browse)
        {
            Docked.Add((channelId, browse));
            return new Beside(browse ?? "");
        }

        private sealed class Beside(string browse) : ILiveDock
        {
            public object View { get; } = new Grid();
            public string Browse => browse;
            public void SetChannel(string channelId) { }
            public bool TryHandleKey(int virtualKey) => false;
            public void Dispose() { }
        }
    }

    internal static async Task RunTrayAsync()
    {
        var onAir = new Dictionary<string, LiveTvPlaybackServer.Airing>(StringComparer.Ordinal);
        var channels = new List<LiveTvPlaybackServer.Channel>(TrayLineup);
        for (var at = 0; at < TrayLineup; at++)
        {
            var station = Stations[at % Stations.Length];
            var named = at < Named;
            var region = (at - Named) % 340 + 1;
            var id = named ? "n" + at : "g" + (at - Named);
            var name = !named ? "Channel " + (at - Named + 1001).ToString(CultureInfo.InvariantCulture) : at < Stations.Length ? station.Name : station.Name + " " + (at / Stations.Length + 1);
            var number = !named ? (at - Named + 1001).ToString(CultureInfo.InvariantCulture) : at < FirstNumbers.Length ? FirstNumbers[at] : (at + 1).ToString(CultureInfo.InvariantCulture);
            onAir[id] = new(station.Program switch { "" => null, "~" => name, var title => title }, station.Mark, station.Program == "~");
            channels.Add(new(id, name, number, station.Color, 190 + at % 50)
            {
                Program = station.Program is "" or "~" ? null : station.Program, HasLogo = named && at % 5 == 1, Favorite = named && at % 9 == 3,
                Unplayable = named && at % Stations.Length == 15 ? "unsupported" : null,
                Group = named ? station.Group : "Region " + region.ToString("000", CultureInfo.InvariantCulture) + " | " + Stations[region % Stations.Length].Group,
            });
        }
        using var server = new LiveTvPlaybackServer(channels, await LogoAsync())
        {
            Lists = new()
            {
                OnAir = channel => onAir[channel.Id],
                Collections = [("c-movies", "Movies tonight", ["n3", "n6", "n13", "n21"]), ("c-news", "News and weather", ["n2", "n16", "n17", "n20", "n35"]), ("c-kids", "Kids", ["n12", "n30"])],
                Later = ("harbor", "n4", LaterTitle),
            },
        };
        var guide = new Guide();
        await WatchAsync(server, viewer => viewer.RunTrayAsync(guide), services =>
        {
            AddTray(services);
            // Exercise a page without targets, a shell dock and the registered guide.
            var host = services.Last(entry => entry.ServiceType == typeof(ILivePage)).ImplementationFactory!;
            services.AddTransient<ILivePage>(sp => guide.UseHost ? (ILivePage)host(sp) : guide);
        });
    }

    private static void AddTray(IServiceCollection services)
    {
        typeof(App).Assembly.GetType("SiloPlayer.Services.LiveTvServices", throwOnError: true)!.GetMethod("AddLiveTv", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!.Invoke(null, [services]);
        services.AddSingleton<ITvChannelTray, LiveChannelTray>();
    }

    private sealed partial class Viewer
    {
        private Guide _guide = null!;

        internal Task RunTrayAsync(Guide guide)
        {
            _guide = guide;
            return StepsAsync(ChipsThatComeLaterMoveNoRow, TheListOpensBesideThePicture, TheRowsSayWhatIsOn, TheKeysMoveInTheWholeLineup, ASearchLooksInAll, TheGroupsNarrowTheList,
                PagesComeInWithoutAJump, ALiveUpdateMovesNothing, AFailedReadIsSaid, ARowPicksItsChannel, DigitsAndPressesOnThePicture, TheListFollowsTheWindow,
                ALaterProgramPlaysItsChannelWithoutAGuide, ALaterProgramOpensTheGuide, TheRegisteredGuideKeepsTheSession, DockedLibraryActionsExposeTheFrame,
                NothingOfTheLibraryWasAsked, NoAddressWasLogged);
        }

        // ---- the list --------------------------------------------------------------------------------------------------

        private LiveTvPlaybackServer.ChannelLists Lists => server.Lists!;
        private object? Tray => Prop(provider.GetRequiredService<ITvChannelTray>(), "Open");
        private object OpenTray => Tray ?? throw new InvalidOperationException("The channel list is not open.");
        private IntPtr TrayHwnd => (IntPtr)Prop(OpenTray, "Hwnd")!;
        private bool Revealed => Tray is { } open && (bool)Prop(open, "IsRevealed")!;
        private FrameworkElement ListPanel => (FrameworkElement)Prop(OpenTray, "Panel")!;
        private ChannelListModel Model => (ChannelListModel)Prop(ListPanel, "Model")!;
        private FrameworkElement ListRows => (FrameworkElement)Prop(ListPanel, "Rows")!;
        private ListScroller Scroller => (ListScroller)Get(ListRows, "_scroll")!;
        private TextBox SearchBox => (TextBox)Get(ListPanel, "_search")!;
        private FrameworkElement Chips => (FrameworkElement)Get(ListPanel, "_groups")!;
        private double Scale => GetDpiForWindow(screen.Video.Hwnd) / 96d;

        private sealed record Drawn(Button Row, TvOnNowItem Item, double Top)
        {
            internal string Id => Item.Channel.Id;
        }

        private static object? Prop(object target, string name) => target.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(target);

        /// <summary>The rows on the screen from the top down, and where each stands in the list.</summary>
        private Drawn[] OnScreen()
        {
            var rows = ListRows;
            return [.. ((IEnumerable)Prop(rows, "Drawn")!).Cast<Button>().Where(row => row.Visibility == Visibility.Visible)
                .Select(row => new Drawn(row, (TvOnNowItem)Prop(row, "Item")!, row.TransformToVisual(rows).TransformPoint(default).Y))
                .Where(row => row.Top > -Model.RowHeight + 1 && row.Top < Scroller.Viewport - 1).OrderBy(row => row.Top)];
        }

        private string? FocusedRow()
        {
            for (var at = FocusManager.GetFocusedElement(ListPanel.XamlRoot) as DependencyObject; at != null; at = VisualTreeHelper.GetParent(at))
                if (at is Button { Visibility: Visibility.Visible } row && row.GetType().Name == "ChannelListRowView") return ((TvOnNowItem)Prop(row, "Item")!).Channel.Id;
            return null;
        }

        private Button Chip(string name) => Descendants(Chips).OfType<Button>().FirstOrDefault(chip => AutomationProperties.GetName(chip).StartsWith(name, StringComparison.Ordinal) && Shown(chip))
            ?? throw new InvalidOperationException("There is no chip " + name + ".");

        private bool Says(string text) => Descendants(ListPanel).Any(part => part is TextBlock block && block.Text.Contains(text, StringComparison.Ordinal) && Shown(block)
            || part is Button { Content: string label } button && label == text && Shown(button));

        private static bool Shown(FrameworkElement element)
        {
            if (element.ActualWidth <= 0 || element.ActualHeight <= 0) return false;
            for (DependencyObject? at = element; at != null; at = VisualTreeHelper.GetParent(at))
                if (at is UIElement { Visibility: Visibility.Collapsed } or UIElement { Opacity: 0 }) return false;
            return true;
        }

        private static void Invoke(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();

        private static Windows.Foundation.Rect Place(FrameworkElement element, UIElement within) => element.TransformToVisual(within).TransformBounds(new(0, 0, element.ActualWidth, element.ActualHeight));

        /// <summary>Answers to these reads wait until it is disposed.</summary>
        private Held Hold(params string[] paths)
        {
            var held = new Held(server);
            server.BeforeReply = call => paths.Any(path => (call.Path + call.Query).Contains(path, StringComparison.Ordinal)) ? held.Released : Task.CompletedTask;
            return held;
        }

        private sealed class Held(LiveTvPlaybackServer server) : IDisposable
        {
            private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal Task Released => _released.Task;
            public void Dispose()
            {
                server.BeforeReply = null;
                _released.TrySetResult();
            }
        }

        private async Task ResizeAsync(double width, double height)
        {
            window.AppWindow.ResizeClient(new((int)Math.Round(width * Scale), (int)Math.Round(height * Scale)));
            await Until(() => GetClientRect(screen.Video.Hwnd, out var client) && Math.Abs(client.Right - width * Scale) < 3 && Math.Abs(client.Bottom - height * Scale) < 3, $"The video did not become {width} x {height}.");
            await Task.Delay(300);
        }

        /// <summary>The Channels button, and the list on the screen with the keys in it, as for a viewer whose app is in front.</summary>
        private async Task<long> OpenListAsync(bool withRows = true)
        {
            // Left open by a step that failed.
            if (Tray != null)
            {
                service.LiveChannelForTests()?.CloseList();
                await Until(() => Tray == null, "The list does not close.");
            }
            await screen.ShowControls();
            var clock = Stopwatch.StartNew();
            await ClickAsync("btn_live_list");
            await Until(() => Revealed, "The list did not come.");
            var took = clock.ElapsedMilliseconds;
            Activate();
            if (withRows) await Until(() => !Model.Busy && OnScreen().Length > 0 && FocusedRow() != null, "The list did not open on a row.");
            return took;
        }

        private Task StillOpenAsync() => Tray != null ? Task.CompletedTask : OpenListAsync();

        private void Activate()
        {
            if (GetAncestor(GetFocus(), 2) != TrayHwnd) SetActiveWindow(TrayHwnd);
        }

        /// <summary>A key on the list's own window, posted to it alone.</summary>
        private async Task KeyAsync(VirtualKey key, Func<bool> took, string message)
        {
            Activate();
            var hwnd = TrayHwnd;
            await Until(() => GetAncestor(GetFocus(), 2) == hwnd, "The list's window did not take the keys.");
            var target = GetFocus();
            PostMessageW(target, 0x0100, new((int)key), new(1));
            PostMessageW(target, 0x0101, new((int)key), unchecked((nint)0xC0000001u));
            await Until(took, message);
        }

        private static double Light((byte[] Pixels, int Width, int Height) shot, double left, double top, double right, double bottom)
        {
            double sum = 0;
            var count = 0;
            for (var y = (int)(shot.Height * top); y < (int)(shot.Height * bottom); y += 4)
                for (var x = (int)(shot.Width * left); x < (int)(shot.Width * right); x += 4)
                {
                    var i = (y * shot.Width + x) * 4;
                    sum += (shot.Pixels[i] + shot.Pixels[i + 1] + shot.Pixels[i + 2]) / 3d;
                    count++;
                }
            return sum / Math.Max(1, count);
        }

        /// <summary>The list stands where it belongs in the window, and the picture is in the rest of it and nowhere else.</summary>
        private async Task StandsBesideThePicture()
        {
            GetWindowRect(screen.Video.Hwnd, out var stage);
            GetWindowRect(TrayHwnd, out var list);
            double width = stage.Right - stage.Left, height = stage.Bottom - stage.Top;
            var at = ChannelListPlacement.For(width / Scale, height / Scale);
            Require(Math.Abs(list.Left - stage.Left - at.X * Scale) < 2 && Math.Abs(list.Top - stage.Top - at.Y * Scale) < 2 && list.Right == stage.Right && list.Bottom == stage.Bottom,
                $"The list is at {list.Left - stage.Left}, {list.Top - stage.Top} of a window of {width} x {height}, not at {at}.");
            var (right, bottom) = at.Under ? (0d, at.Height * Scale / height) : (at.Width * Scale / width, 0d);
            await PictureLeaves(right, bottom);
            for (var clock = Stopwatch.StartNew(); ; await Task.Delay(50))
            {
                var shot = await Task.Run(screen.Shot);
                var (beside, under) = at.Under ? (Light(shot, .1, .05, .9, .85 * (1 - bottom)), Light(shot, 0, 1 - bottom + .01, 1, 1)) : (Light(shot, .1 * (1 - right), .4, .9 * (1 - right), .6), Light(shot, 1 - right + .01, 0, 1, 1));
                if (beside > 60 && under < 3) return;
                Require(clock.Elapsed.TotalSeconds < 5, $"The picture is not in the part the list leaves it: {beside:0} there and {under:0} under the list.");
            }
        }

        private Task PictureLeaves(double right, double bottom) => Until(
            () => Math.Abs(Mpv.GetPropertyDouble("video-margin-ratio-right") - right) < .003 && Math.Abs(Mpv.GetPropertyDouble("video-margin-ratio-bottom") - bottom) < .003,
            $"The picture does not leave {right:0.###} and {bottom:0.###} of the window.");

        /// <summary>The list has gone, and the picture has the window again.</summary>
        private async Task Gone(string message)
        {
            await Until(() => Tray == null, message);
            await PictureLeaves(0, 0);
            for (var clock = Stopwatch.StartNew(); Light(await Task.Run(screen.Shot), .6, .3, .95, .6) < 60; await Task.Delay(50))
                Require(clock.Elapsed.TotalSeconds < 5, "The picture did not take the window back.");
        }

        private async Task CaptureListAsync(string name)
        {
            await Task.Delay(250);
            var hwnd = TrayHwnd;
            var (pixels, width, height) = await Task.Run(screen.Shot);
            var list = await Task.Run(() => Screen.ShotOf(hwnd));
            if (list.Pixels.Where((_, at) => at % 4 == 0).Max() < 100)
            {
                Program.Log("INFO: Windows gave no picture of the list's window: " + name + " has it as XAML draws it.");
                DependencyObject root = ListPanel;
                while (VisualTreeHelper.GetParent(root) is { } above) root = above;
                var bitmap = new RenderTargetBitmap();
                await bitmap.RenderAsync((UIElement)root);
                list = ((await bitmap.GetPixelsAsync()).ToArray(), bitmap.PixelWidth, bitmap.PixelHeight);
            }
            GetWindowRect(screen.Video.Hwnd, out var stage);
            GetWindowRect(hwnd, out var place);
            var (left, top) = (place.Left - stage.Left, place.Top - stage.Top);
            for (var y = 0; y < Math.Min(list.Height, height - top); y++)
                Array.Copy(list.Pixels, y * list.Width * 4, pixels, ((y + top) * width + left) * 4, Math.Min(list.Width, width - left) * 4);
            await Screen.SaveAsync(name, pixels, width, height);
        }

        // ---- what is done and seen -------------------------------------------------------------------------------------

        private async Task ChipsThatComeLaterMoveNoRow()
        {
            await ResizeAsync(900, 700);
            await provider.GetRequiredService<ILiveChannelPlayer>().OpenAsync(new(Playing, auth.SelectedProfileId));
            await Watching(Playing);
            Require(provider.GetRequiredService<TvReadCoordinator>().WindowShown, "The app takes its window for hidden.");
            Require(Lists.Asked.IsEmpty, "The list was read before anybody opened it: " + string.Join(", ", Lists.Asked));
            await screen.ShowControls();
            await screen.CaptureAsync("tray-button-900.png");
            using (Hold("/tv/collections", "/tv/groups"))
            {
                await OpenListAsync();
                await Task.Delay(400);
                var (before, lines) = (OnScreen(), Chips.ActualHeight);
                var top = Place(ListRows, ListPanel).Top;
                Require(((UIElement)Get(ListPanel, "_groupScroll")!).Opacity == 0, "Chips are shown that others push along as they come.");
                Require(before.Length > 5 && Scroller.Position > 100, "The list did not open in the middle of the lineup.");
                _chipsBefore = (lines, top, before.ToDictionary(row => row.Id, row => row.Top + top));
            }
            await Until(() => Says("Movies tonight") && Says("Groups"), "The collections and the groups did not come.");
            await Task.Delay(300);
            var now = Place(ListRows, ListPanel).Top;
            Require(Chips.ActualHeight > _chipsBefore.Lines + 20, $"The chips have one line still ({_chipsBefore.Lines:0} then {Chips.ActualHeight:0}): this shows nothing.");
            var rows = OnScreen();
            Require(rows.Length > 5 && rows.All(row => !_chipsBefore.Rows.TryGetValue(row.Id, out var was) || Math.Abs(was - row.Top - now) < 1.01),
                "The rows moved as the chips took a second line: " + string.Join(", ", rows.Select(row => $"{row.Id} {(_chipsBefore.Rows.TryGetValue(row.Id, out var was) ? was : -1):0} to {row.Top + now:0}")));
            // The way to the other groups is at the end of the line, and no third line of chips looks out under the second.
            Require(Math.Abs(Place(Chip("Groups"), Chips).Right - (Chips.ActualWidth - 16)) < 1, $"Groups is at {Place(Chip("Groups"), Chips)} in a line of {Chips.ActualWidth:0}.");
            Require(Place((FrameworkElement)Get(ListPanel, "_groupScroll")!, Chips).Bottom <= Place(Chip("News and weather"), Chips).Top + .5 || Place(Chip("News and weather"), Chips).Bottom < Chips.ActualHeight, "A third line of chips is cut.");
            await StandsBesideThePicture();
            await CaptureListAsync("tray-900.png");
            await KeyAsync(VirtualKey.Escape, () => Tray == null, "Escape did not close the list.");
            await Gone("Escape did not close the list.");
            Require(service.IsLiveTv && service.LiveChannelForTests()?.ChannelId == Playing, "Escape left the channel.");
            Program.Log("PASS: nothing of the list is read before it opens; chips that come later take a second line and no row on the screen moves; Escape closes the list and leaves the channel on.");
        }

        private (double Lines, double Top, Dictionary<string, double> Rows) _chipsBefore;

        private async Task TheListOpensBesideThePicture()
        {
            await ResizeAsync(1440, 900);
            Dictionary<string, Windows.Foundation.Rect> Regions() => new[] { "_header", "_title", "_close", "_searchRow", "_groups", "_listArea" }
                .ToDictionary(name => name, name => Place((FrameworkElement)Get(ListPanel, name)!, ListPanel));
            Dictionary<string, Windows.Foundation.Rect> first;
            long took;
            var asked = Lists.Asked.Count;
            using var pulse = new Pulse(window.DispatcherQueue);
            await using var film = screen.Film();
            await Task.Delay(200);
            using (Hold("/tv/on-now?limit=60"))
            {
                took = await OpenListAsync(withRows: false);
                await Task.Delay(200);
                first = Regions();
                Require(Says("Loading"), "A list on its way does not say so.");
                await CaptureListAsync("tray-loading-1440.png");
            }
            await Until(() => !Model.Busy && OnScreen().Length > 0, "The rows did not come.");
            await Task.Delay(400);
            var frames = await film.StopAsync();
            Require(frames.Count > 10 && frames.All(frame => frame.Light > 60), $"The picture was dark as it made room, down to {frames.Min(frame => frame.Light):0}.");
            foreach (var (name, at) in Regions()) Require(at == first[name], $"{name} moved from {first[name]} to {at} as the rows came.");
            await Until(() => FocusedRow() == Playing, "The playing channel does not have the focus.");
            var playing = OnScreen().Single(row => row.Id == Playing);
            Require(Math.Abs(playing.Top + Model.RowHeight / 2 - Scroller.Viewport / 2) < 1.5, $"The playing channel is not in the middle: {playing.Top:0.#} in {Scroller.Viewport:0.#}.");
            Require(Lists.Asked.Skip(asked).SequenceEqual(["around=" + Playing]), "Opening the list read " + string.Join(", ", Lists.Asked.Skip(asked)));
            Require(Model.Total == TrayLineup && Model.Rows.Count == 60, $"The list holds {Model.Rows.Count} of {Model.Total} channels.");
            Require(pulse.LongestMs < 250, $"The window stood still for {pulse.LongestMs} ms as the list opened.");
            await StandsBesideThePicture();
            await CaptureListAsync("tray-1440.png");
            Program.Log($"PASS: the list is on the screen {took} ms after the press, with the picture moved beside it without a dark frame in {frames.Count}; no region moves as the rows come, and the playing channel is in the middle with the focus. One read of 60 channels of {TrayLineup:N0}; longest pause {pulse.LongestMs} ms.");
        }

        private async Task TheRowsSayWhatIsOn()
        {
            await StillOpenAsync();
            var rows = OnScreen();
            string[] Texts(Button row) => [.. Descendants(row).OfType<TextBlock>().Where(text => text.Text.Length > 0 && Shown(text)).Select(text => text.Text)];
            var said = rows.ToDictionary(row => row.Id, row => Texts(row.Row));
            bool Any(string text) => said.Values.Any(texts => texts.Contains(text));
            foreach (var text in new[] { "Can\u2019t be played", "Nothing scheduled", "No listings", "LIVE", "NEW", "PREMIERE", "47" }) Require(Any(text), $"No row on the screen says \"{text}\": " + string.Join(" / ", said.Values.Select(texts => string.Join(", ", texts))));
            Require(said.Values.Count(texts => texts.Any(text => text.EndsWith(" left", StringComparison.Ordinal))) >= 5, "The rows do not say how long is left.");
            NothingRunsOut(rows);
            Program.Log("PASS: the rows say number, name, program, mark and time left, that nothing is scheduled, listed or playable, and no text runs out of its row.");
        }

        private static void NothingRunsOut(IEnumerable<Drawn> rows)
        {
            foreach (var row in rows)
                foreach (var text in Descendants(row.Row).OfType<TextBlock>().Where(text => text.Text.Length > 0 && Shown(text)))
                {
                    var at = Place(text, row.Row);
                    Require(at.Left > -.75 && at.Top > -.75 && at.Right < row.Row.ActualWidth + .75 && at.Bottom < row.Row.ActualHeight + .75, $"\"{text.Text}\" at {at} runs out of its row of {row.Row.ActualWidth:0} x {row.Row.ActualHeight:0}.");
                    Require(text.Text != row.Item.Channel.Number || !text.IsTextTrimmed, $"The number {text.Text} is cut.");
                }
        }

        private async Task TypeNumberAsync(string number)
        {
            await Until(() => Model.TypedNumber.Length == 0, "The number before is still being typed.");
            for (var at = 1; at <= number.Length; at++)
            {
                var typed = number[..at];
                await KeyAsync((VirtualKey)number[at - 1], () => Model.TypedNumber == typed, $"The digits typed are \"{Model.TypedNumber}\" and not \"{typed}\".");
            }
        }

        private async Task TheKeysMoveInTheWholeLineup()
        {
            await StillOpenAsync();
            await KeyAsync(VirtualKey.Down, () => FocusedRow() == "n47", "Down did not go to the next channel.");
            await KeyAsync(VirtualKey.Up, () => FocusedRow() == Playing, "Up did not go back.");
            await KeyAsync(VirtualKey.PageDown, () => FocusedRow() is { } id && int.Parse(id[1..], CultureInfo.InvariantCulture) >= 46 + 5, "Page Down did not move a page.");
            var last = "g" + (TrayLineup - Named - 1);
            await KeyAsync(VirtualKey.End, () => FocusedRow() == last && OnScreen().LastOrDefault()?.Id == last, "End did not go to the last channel of the lineup.");
            Require(Model.Offset + Model.Rows.Count == TrayLineup, "The end of the list is not the lineup's.");
            await KeyAsync(VirtualKey.Home, () => FocusedRow() == "n0" && Model.Offset == 0 && Scroller.Position == 0, "Home did not go to the first channel of the lineup.");
            await TypeNumberAsync("150000");
            await CaptureListAsync("tray-number-1440.png");
            await Until(() => FocusedRow() == "g148999" && !Model.Busy, "The number typed did not lead to its channel.");
            NothingRunsOut(OnScreen());
            await TypeNumberAsync("7");
            await KeyAsync(VirtualKey.Back, () => Model.TypedNumber.Length == 0, "Backspace did not take the digit back.");
            Program.Log("PASS: arrows, Page Down, Home and End move through the whole lineup, and a typed number leads to its channel, each with the focus on its row.");
        }

        private async Task ASearchLooksInAll()
        {
            await StillOpenAsync();
            Model.PressInRows(ChannelListKey.Home);
            await Until(() => !Model.Busy && FocusedRow() == "n0", "The list is not at its start.");
            await KeyAsync(VirtualKey.H, () => SearchBox.Text.Equals("h", StringComparison.OrdinalIgnoreCase) && SearchBox.FocusState != FocusState.Unfocused, "A letter on the rows did not start a search.");
            Lists.Partial = true;
            SearchBox.Text = "Harbor";
            await Until(() => !Model.Busy && Model.ChecksPrograms, "A search the server has not finished does not say so.");
            await CaptureListAsync("tray-search-checking-1440.png");
            Lists.Partial = false;
            await Until(() => !Model.Busy && !Model.ChecksPrograms, "The search was not asked again.", 10);
            Require(Model.PressedGroup == null && Says(LaterTitle) && Says("Harbor News 24"), "The search did not find what it should.");
            NothingRunsOut(OnScreen());
            await CaptureListAsync("tray-search-1440.png");
            SearchBox.Text = "zzqx";
            await Until(() => Says("No channels match your search") && Says("Clear search"), "A search without a match does not say so.");
            await CaptureListAsync("tray-search-none-1440.png");
            var (none, clear) = ((FrameworkElement)Get(ListPanel, "_emptyText")!, (FrameworkElement)Get(ListPanel, "_clearSearch")!);
            var (said, way) = (Place(none, ListPanel), Place(clear, ListPanel));
            Require(Math.Abs(said.Top + said.Height / 2 - way.Top - way.Height / 2) < 1.5, $"The words at {said} and their button at {way} do not stand on one line.");
            Invoke(Descendants(ListPanel).OfType<Button>().Single(button => button.Content as string == "Clear search"));
            await Until(() => SearchBox.Text.Length == 0 && !Model.Busy && OnScreen().Length > 5, "Clear search did not bring the list back.");
            Program.Log("PASS: a letter starts a search, which says while titles are still looked through, finds a later program, says when nothing matches and is cleared.");
        }

        private async Task TheGroupsNarrowTheList()
        {
            await StillOpenAsync();
            Invoke(Chip("Favorites"));
            await Until(() => !Model.Busy && OnScreen() is { Length: > 5 } rows && rows.All(row => row.Item.Channel.Favorite), "Favorites are not alone in their list.");
            Require(OnScreen()[0].Row.Focus(FocusState.Keyboard), "The first favorite could not take the focus.");
            using (Hold("from_number="))
            {
                // Wait for each typing pause to send its request before letting either answer through.
                foreach (var number in new[] { "4", "42" })
                {
                    await KeyAsync((VirtualKey)number[^1], () => server.Calls.Any(call => call.Query.Contains("from_number=" + number, StringComparison.Ordinal)),
                        $"The list did not ask for channel {number}.");
                    Require(ReferenceEquals(FocusManager.GetFocusedElement(ListPanel.XamlRoot), ListRows), $"The list lost focus while loading channel {number}.");
                    Require(!ListRows.IsHitTestVisible, "The old favorites still take pointer presses.");
                }
            }
            await Until(() => !Model.Busy && FocusedRow() == "n41", "Channel 42 did not take focus after leaving Favorites.");
            Invoke(Chip("Movies tonight"));
            await Until(() => !Model.Busy && OnScreen() is { Length: 4 } rows && rows[0].Id == "n3", "The collection does not have its channels.");
            Invoke(Chip("Groups"));
            var picker = Get(ListPanel, "_picker")!;
            var box = (TextBox)Prop(picker, "Box")!;
            await Until(() => Model.Picker != null && Shown(box) && box.FocusState != FocusState.Unfocused, "The groups did not open with their search.");
            await CaptureListAsync("tray-groups-1440.png");
            await KeyAsync(VirtualKey.Escape, () => Model.Picker == null, "Escape did not leave the groups.");
            Require(Tray != null, "Escape in the groups closed the list.");
            Invoke(Chip("Groups"));
            await Until(() => Model.Picker != null && Shown(box) && box.FocusState != FocusState.Unfocused, "The groups did not open again.");
            box.Text = "region 212";
            await Until(() => Model.Picker?.Matches.Count == 1, "Typing did not narrow the groups.");
            await KeyAsync(VirtualKey.Enter, () => Model.Picker == null && Model.Group.Kind == ChannelGroupKind.Source, "Enter did not take the group.");
            await Until(() => !Model.Busy && OnScreen() is { Length: > 5 } rows && rows.All(row => row.Item.Channel.Group == Model.Group.Name), "The group does not have its channels.");
            await CaptureListAsync("tray-group-1440.png");
            Invoke(Chip("Groups"));
            await Until(() => Model.Picker != null, "The groups did not open on the one in use.");
            await CaptureListAsync("tray-groups-chosen-1440.png");
            Invoke(Chip("All"));
            await Until(() => Model.Picker == null && !Model.Busy && OnScreen().Any(row => row.Id == Playing), "All did not go back to the playing channel.");
            Program.Log("PASS: favorites, a collection and a source's group narrow the list; the groups open in its place, are searched, and Escape leaves them alone.");
        }

        private async Task PagesComeInWithoutAJump()
        {
            await StillOpenAsync();
            foreach (var digit in "100000") Model.TypeInRows(digit.ToString());
            await Until(() => !Model.Busy && OnScreen().Any(row => row.Item.Channel.Number == "100000"), "The list did not go to the middle of the lineup.");
            await Task.Delay(300);
            server.BeforeReply = call => call.Path == "/api/v2/tv/on-now" ? Task.Delay(120) : Task.CompletedTask;
            var asked = Lists.Asked.Count;
            using var pulse = new Pulse(window.DispatcherQueue);
            using var watch = new RowWatch(this);
            foreach (var (way, seconds) in new[] { (1, 3), (-1, 8), (1, 2) })
            {
                watch.Way = way;
                for (var clock = Stopwatch.StartNew(); clock.Elapsed.TotalSeconds < seconds; await Task.Delay(50))
                {
                    // What a turn of the wheel does.
                    if (Scroller.Follow(way * 170)) Call(ListRows, "Run", true);
                }
                await Until(() => !Scroller.IsMoving, "The list does not come to rest.");
            }
            server.BeforeReply = null;
            var pages = Lists.Asked.Skip(asked).ToArray();
            var (after, before) = (pages.Count(page => page.StartsWith("cursor=f:", StringComparison.Ordinal)), pages.Count(page => page.StartsWith("cursor=b:", StringComparison.Ordinal)));
            Require(watch.Faults.Count == 0, $"{watch.Faults.Count} of {watch.Frames} frames were wrong: " + string.Join("; ", watch.Faults.Take(4)));
            Require(watch.Frames > 100 && after >= 2 && before >= 2, $"Too little was seen: {watch.Frames} frames, {after} pages on and {before} back.");
            Require(Model.Rows.Count <= 480 && watch.MostDrawn <= Scroller.Viewport / Model.RowHeight + 11, $"{Model.Rows.Count} rows are held and {watch.MostDrawn} are made.");
            Require(pulse.LongestMs < 250, $"The window stood still for {pulse.LongestMs} ms while the list was scrolled.");
            Program.Log($"PASS: {after} pages came in after the rows and {before} before them while the list was scrolled, and in {watch.Frames} frames every row moved with the others, by at most {watch.Furthest:0} px, with none missing; at most {watch.MostDrawn} rows are made. Longest pause {pulse.LongestMs} ms.");
        }

        /// <summary>Follows each frame drawn: the rows on the screen stand close, fill the view, and move together and the way they were sent.</summary>
        private sealed class RowWatch : IDisposable
        {
            private readonly Viewer _viewer;
            private Dictionary<string, double> _before = [];

            internal RowWatch(Viewer viewer)
            {
                _viewer = viewer;
                CompositionTarget.Rendered += OnFrame;
            }

            internal int Way { get; set; }
            internal List<string> Faults { get; } = [];
            internal int Frames { get; private set; }
            internal int MostDrawn { get; private set; }
            internal double Furthest { get; private set; }

            private void OnFrame(object? sender, object args)
            {
                if (_viewer.Tray == null) return;
                Frames++;
                var rows = _viewer.OnScreen();
                MostDrawn = Math.Max(MostDrawn, ((IEnumerable)Prop(_viewer.ListRows, "Drawn")!).Cast<object>().Count());
                var (height, view) = (_viewer.Model.RowHeight, _viewer.Scroller.Viewport);
                if (rows.Length == 0 || rows[0].Top > 1 || rows[^1].Top + height < view - 1) Faults.Add($"frame {Frames} is not filled: {rows.Length} rows");
                for (var at = 1; at < rows.Length; at++)
                    if (Math.Abs(rows[at].Top - rows[at - 1].Top - height) > .1) Faults.Add($"frame {Frames} has a gap at {rows[at].Id}");
                var now = rows.ToDictionary(row => row.Id, row => row.Top);
                var moves = now.Where(row => _before.ContainsKey(row.Key)).Select(row => _before[row.Key] - row.Value).ToArray();
                // As fast as the wheel is turned here, a frame leaves most of the rows on the screen.
                if (_before.Count > 0 && moves.Length == 0) Faults.Add($"frame {Frames} has none of the rows before it");
                if (moves.Length > 0)
                {
                    Furthest = Math.Max(Furthest, moves.Max(Math.Abs));
                    if (moves.Max() - moves.Min() > .1) Faults.Add($"frame {Frames} moved its rows apart by {moves.Max() - moves.Min():0.#}");
                    if (moves.Any(move => move * Way < -1)) Faults.Add($"frame {Frames} went back by {moves.Max(Math.Abs):0.#}");
                }
                _before = now;
            }

            public void Dispose() => CompositionTarget.Rendered -= OnFrame;
        }

        private async Task ALiveUpdateMovesNothing()
        {
            await StillOpenAsync();
            var before = OnScreen();
            var changed = before[before.Length / 2].Id;
            Require(!server[changed].Favorite, "The channel is a favorite already.");
            server[changed].Favorite = true;
            server.Revision = "lineup-2";
            provider.GetRequiredService<TvReadCoordinator>().Apply(TvFrameKind.Event, "tv.guide_changed", "lineup-2");
            await Until(() => OnScreen().Any(row => row.Id == changed && row.Item.Channel.Favorite), "The change did not come.");
            await Task.Delay(300);
            var after = OnScreen();
            Require(after.Length == before.Length && after.Zip(before).All(pair => ReferenceEquals(pair.First.Row, pair.Second.Row) && pair.First.Id == pair.Second.Id && Math.Abs(pair.First.Top - pair.Second.Top) < .1),
                "The rows moved or were made anew for one changed channel.");
            Program.Log("PASS: a change of the lineup is read around the rows on the screen, and each keeps its place and its element.");
        }

        private async Task AFailedReadIsSaid()
        {
            await StillOpenAsync();
            Lists.Fails = true;
            Invoke(Chip("Favorites"));
            await Until(() => Says("Couldn\u2019t load what\u2019s on.") && Says("Try again"), "A list that cannot be read does not say so.", 15);
            await CaptureListAsync("tray-failed-1440.png");
            Lists.Fails = false;
            Invoke(Descendants(ListPanel).OfType<Button>().Single(button => button.Content as string == "Try again" && Shown(button)));
            await Until(() => !Model.Busy && OnScreen().Length > 5, "Try again did not bring the list.");
            Invoke(Chip("All"));
            await Until(() => !Model.Busy && OnScreen().Any(row => row.Id == Playing), "All did not come back.");
            Program.Log("PASS: a list that cannot be read says so, and Try again reads it.");
        }

        private async Task TouchScroll()
        {
            // Drive the manipulation without injecting input into the desktop.
            Call(ListRows, "BeginTouch");
            Scroller.Drag(Model.RowHeight);
            Call(ListRows, "Moved");
            Call(ListRows, "EndTouch", 0d);
            await Until(() => !(bool)Get(ListRows, "_dragged")!, "The touch still suppresses row clicks.");
        }

        private async Task ARowPicksItsChannel()
        {
            await StillOpenAsync();
            await TouchScroll();
            var row = OnScreen().First(row => row.Id == "n45");
            Invoke(row.Row);
            await Until(() => Tray == null, "A pick did not close the list.");
            await Watching("n45");
            await Gone("A pick did not close the list.");
            var asked = Lists.Asked.Count;
            await Task.Delay(1500);
            Require(Lists.Asked.Count == asked, "A closed list is still read.");
            Require((await screen.ShowControls()).Name == "Court Side 3", "The picked channel is not the one on.");
            Program.Log("PASS: a press on a row closes the list and plays its channel in the whole window, and nothing of the list is read any more.");
        }

        private async Task DigitsAndPressesOnThePicture()
        {
            // The digit row's 5 and the number pad's 3, one after the other.
            Press(0x35);
            Press(0x63);
            await Until(() => Revealed && !Model.Busy && OnScreen() is { Length: > 5 } rows && Model.Rows[Model.ActiveIndex].Channel.Number == "53", "Two digits typed while watching did not open the list on channel 53.");
            await Until(() => FocusedRow() == "n52", "The channel of the number does not have the focus.");
            Mouse(0x0201, 200, 300);
            Mouse(0x0202, 200, 300);
            await Gone("A press on the picture did not close the list.");
            Require(!Mpv.IsPaused && service.State == PlayerState.Expanded, "The press that closed the list did something to the picture.");
            await OpenListAsync();
            Press(0x1B);
            await Gone("Escape on the picture did not close the list.");
            Require(service.IsLiveTv && service.LiveChannelForTests()?.ChannelId == "n45", "Escape on the picture left the channel.");
            await OpenListAsync();
            Invoke((Button)Get(ListPanel, "_close")!);
            await Gone("The cross did not close the list.");
            Program.Log("PASS: digits typed while watching open the list on that number; a press on the picture, Escape and the cross close it and leave the channel as it is.");
        }

        private async Task TheListFollowsTheWindow()
        {
            await OpenListAsync();
            foreach (var (width, height, name) in new[] { (1000d, 640d, "tray-1000.png"), (620d, 480d, "tray-620.png"), (800d, 960d, "tray-tall-800.png"), (620d, 900d, "tray-tall-620.png") })
            {
                await ResizeAsync(width, height);
                await StandsBesideThePicture();
                Require(OnScreen().Length > 1, "The list has no rows in a window of " + width + ".");
                NothingRunsOut(OnScreen());
                foreach (var part in new[] { "_title", "_close", "_searchRow", "_groups", "_listArea" })
                {
                    var at = Place((FrameworkElement)Get(ListPanel, part)!, ListPanel);
                    Require(at.Left > -1 && at.Right < ListPanel.ActualWidth + 1 && at.Bottom < ListPanel.ActualHeight + 1, $"{part} at {at} runs out of the list of {ListPanel.ActualWidth:0} x {ListPanel.ActualHeight:0}.");
                }
                await CaptureListAsync(name);
            }
            await ResizeAsync(1440, 900);
            await StandsBesideThePicture();
            Program.Log("PASS: the list and the picture follow the window: beside each other, and one under the other in a tall narrow one.");
        }

        private async Task ALaterProgramPlaysItsChannelWithoutAGuide()
        {
            await service.CloseAsync();
            _guide.UseHost = false;
            await provider.GetRequiredService<ILiveChannelPlayer>().OpenAsync(new(Playing, auth.SelectedProfileId));
            await Watching(Playing);
            await OpenListAsync();
            Require(!provider.GetRequiredService<ILivePage>().CanShowInGuide, "On Now advertised a guide target.");
            await TouchScroll();
            SearchBox.Focus(FocusState.Keyboard);
            SearchBox.Text = "harbor nights";
            await Until(() => !Model.Busy && OnScreen().Any(row => row.Id == "n4"), "The later program was not found.");
            await KeyAsync(VirtualKey.Down, () => FocusedRow() == "n4", "Down did not reach the later program.");
            await KeyAsync(VirtualKey.Enter, () => Tray == null, "Enter after scrolling did not pick a row.");
            await Watching("n4");
            Require(service.IsLiveTv && _guide.Opened.Count == 0, "The player left for an unavailable guide.");
        }

        private async Task ALaterProgramOpensTheGuide()
        {
            await service.CloseAsync();
            _guide.Enabled = true;
            await provider.GetRequiredService<ILiveChannelPlayer>().OpenAsync(new(Playing, auth.SelectedProfileId));
            await Watching(Playing);
            await OpenListAsync();
            SearchBox.Text = "harbor nights";
            Drawn? later = null;
            await Until(() => !Model.Busy && (later = OnScreen().FirstOrDefault(row => row.Id == "n4")) != null, "The later program was not found.");
            Invoke(later!.Row);
            await Until(() => _guide.Docked.Count == 1, "The guide did not open.");
            var browse = LiveBrowse.Parse(_guide.Docked[0].Browse);
            Require(browse.TargetChannelId == "n4" && browse.TargetAt == Lists.LaterAt && _guide.Docked[0].ChannelId == Playing, "The guide opened somewhere else: " + _guide.Docked[0]);
            Require(Tray == null && service.State == PlayerState.Minimized && service.IsLiveTv && _guide.Opened.Count == 0, "The channel is not docked beside the guide.");
            Program.Log("PASS: a program that starts later docks the channel and opens the guide beside it at its channel and time.");
            await service.CloseAsync();
        }

        private async Task TheRegisteredGuideKeepsTheSession()
        {
            _guide.UseHost = true;
            Require(provider.GetRequiredService<ILivePage>().CanShowInGuide, "The registered guide cannot take program targets.");
            await provider.GetRequiredService<ILiveChannelPlayer>().OpenAsync(new("n3", auth.SelectedProfileId, "collection=c-movies"));
            await Watching("n3");
            var session = server.Latest;
            ILiveDock? Dock() => Tray is { } window ? Prop(window, "Dock") as ILiveDock : null;
            try
            {
                Call(service, "OnLiveScriptMessage", (object)new[] { "silo-live-guide" });
                await Until(() => Revealed && Dock() != null, "The player command did not dock the guide.");
                Require(LiveBrowse.Parse(Dock()!.Browse) is { View: LiveView.Guide, CollectionId: "c-movies" }, "The dock lost the starting collection.");
                await Until(() => Mpv.GetPropertyDouble("video-margin-ratio-right") > 0, "The picture made no room for the guide.");
                await Watching("n3");
                service.LiveChannelForTests()!.CloseList();
                await Gone("The dock did not close.");
                Require(server.Latest == session && session.EndReason == null, "Opening or closing the guide replaced playback.");

                await OpenListAsync();
                SearchBox.Text = "harbor nights";
                await Until(() => !Model.Busy && OnScreen().Any(row => row.Id == "n4"), "The upcoming match outside the collection is missing.");
                Invoke(OnScreen().First(row => row.Id == "n4").Row);
                await Until(() => Revealed && Dock() != null, "An upcoming match did not dock the guide.");
                var address = LiveBrowse.Parse(Dock()!.Browse);
                Require(address.ShowsAll && address.TargetChannelId == "n4" && address.TargetAt == Lists.LaterAt, "The whole-lineup match was filtered out or mistimed.");
                await Until(() => Descendants((FrameworkElement)Dock()!.View).Any(node => node.GetType().Name == "GuideView" &&
                    Prop(node, "Model") is SiloPlayer.ViewModels.FullGuideViewModel model && model.Selected?.Cell.Program?.Title == LaterTitle), "The guide did not select the upcoming program.");
                await Watching("n3");
                Require(server.Latest == session && session.EndReason == null, "The match tuned another channel.");
                var dock = Dock()!;
                service.LiveChannelForTests()!.Pick("n6");
                await Watching("n6");
                Require(ReferenceEquals(dock, Dock()) && Descendants((FrameworkElement)dock.View).Any(node => node.GetType().Name == "GuideView" &&
                    Get(node, "_page") is SiloPlayer.ViewModels.LiveViewModel { FollowedChannelId: "n6" }), "The dock did not follow the new picture.");

                var browser = Descendants((FrameworkElement)dock.View).Single(node => node.GetType().Name == "LiveBrowserView");
                var guide = Descendants(browser).Single(node => node.GetType().Name == "GuideView");
                var switched = (SiloPlayer.ViewModels.FullGuideViewModel)Prop(guide, "Model")!;
                ((SiloPlayer.ViewModels.LiveViewModel)Get(guide, "_page")!).PickCollection("c-news");
                await Until(() => switched.State.Sheet is { Total: 5 } sheet && sheet.RowOf("n2") != null, "The dock did not switch collections.");
                Call(browser, "Watch", switched.State.Sheet!.RowOf("n2")!.Channel);
                await Watching("n2");
                service.LiveChannelForTests()!.CloseList();
                await Gone("The switched guide did not close.");
                service.LiveChannelForTests()!.OpenGuide();
                await Until(() => Revealed && Dock() != null, "The switched guide did not reopen.");
                Require(LiveBrowse.Parse(Dock()!.Browse) is { CollectionId: "c-news", TargetChannelId: null, TargetAt: null }, "Reopening restored the original collection or program.");
                await Until(() => Descendants((FrameworkElement)Dock()!.View).Any(node => node.GetType().Name == "GuideView" &&
                    Prop(node, "Model") is SiloPlayer.ViewModels.FullGuideViewModel reopened && reopened.Selected?.Row.Channel.Id == "n2"), "The reopened guide did not show the channel playing.");
            }
            finally { await service.CloseAsync(); }
            Require(Tray == null, "The guide remained after playback ended.");
        }

        private async Task DockedLibraryActionsExposeTheFrame()
        {
            var navigation = provider.GetRequiredService<NavigationService>();
            var previous = navigation.NavigationRequestHandler;
            try
            {
                foreach (var hover in new[] { true, false })
                {
                    await provider.GetRequiredService<ILiveChannelPlayer>().OpenAsync(new("n3", auth.SelectedProfileId));
                    await Watching("n3");
                    service.LiveChannelForTests()!.ShowInGuide("n4", Lists.LaterAt);
                    await Until(() => Revealed && Prop(OpenTray, "Dock") != null, "The program guide did not open.");
                    var dock = (ILiveDock)Prop(OpenTray, "Dock")!;
                    var guide = Descendants((FrameworkElement)dock.View).Single(node => node.GetType().Name == "GuideView");
                    var model = (SiloPlayer.ViewModels.FullGuideViewModel)Prop(guide, "Model")!;
                    await Until(() => model.Selected?.Cell.Program?.MediaItemId == "later-item", "No library program selected.");
                    object panel;
                    if (hover)
                    {
                        var grid = Get(guide, "_grid")!;
                        var card = Get(grid, "_card")!;
                        var selected = model.Selected!;
                        await Until(() => Call(grid, "BoundsOf", "n4", selected.Cell.Key) != null, "The library program was not drawn.");
                        Call(card, "Over", selected.Row, selected.Cell, 400d);
                        await Until(() => Prop(card, "Surface") is FrameworkElement { Opacity: 1 }, "The hover card did not open.");
                        panel = Get(card, "_view")!;
                    }
                    else
                    {
                        Call(guide, "OpenDetails");
                        panel = Get(guide, "_sheet") is { } sheet ? Prop(sheet, "View")! : Get(guide, "_panel")!;
                    }
                    var button = (Button)Get(panel, "_open")!;
                    await Until(() => Shown(button), "Open in library was not shown.");
                    bool? exposed = null;
                    navigation.NavigationRequestHandler = (type, args) =>
                    {
                        exposed = type.Name == "ItemDetailPage" && args != null && Prop(args, "ContentId") as string == "later-item"
                            && Tray == null && service.State == PlayerState.Idle && !service.IsLiveTv;
                        return true;
                    };
                    Invoke(button);
                    await Until(() => exposed.HasValue, "Open in library did not navigate.");
                    Require(exposed == true, "The library destination was wrong or covered by the player.");
                    navigation.NavigationRequestHandler = previous;
                }
            }
            finally
            {
                navigation.NavigationRequestHandler = previous;
                await service.CloseAsync();
            }
        }
    }

    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr GetFocus();
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint which);
    [DllImport("user32.dll")] private static extern IntPtr SetActiveWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool PostMessageW(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
}
