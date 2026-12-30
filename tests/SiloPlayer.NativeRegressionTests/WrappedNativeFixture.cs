using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Wrapped;
using SiloPlayer.Views.WrappedStory;
using Windows.System;
using Wire = WrappedFixtureData.Wire;

/// <summary>
/// Silo Wrapped (official #7124) with an invented year. Selector wrapped: every scene in a wide and a narrow window, with long
/// titles, without artwork and with artwork that fails, an empty year, the saved ticket, keys, the year, a failed read, a profile
/// switch, right to left, the History button and the seasonal card. Selector wrapped-shell: the button and the card in the real
/// shell (<see cref="RunShellAsync"/>).
/// </summary>
internal static class WrappedNativeFixture
{
    internal static bool ShellSelected => Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "wrapped-shell";
    internal static readonly DateTime Season = new(2026, 12, 20, 12, 0, 0);

    internal static void Check(bool condition, string label) => Program.Log((condition ? "PASS: " : "FAIL: ") + label);

    internal static async Task Until(Func<bool> ready, string what, int milliseconds = 8000)
    {
        for (var wait = 0; wait < milliseconds; wait += 25) { if (ready()) return; await Task.Delay(25); }
        throw new TimeoutException("Wrapped: " + what);
    }

    internal static IEnumerable<T> All<T>(DependencyObject node) where T : DependencyObject
    {
        if (node is T value) yield return value;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            foreach (var child in All<T>(VisualTreeHelper.GetChild(node, i))) yield return child;
    }

    internal static void Invoke(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
    internal static bool Says(DependencyObject root, string text) => All<TextBlock>(root).Any(block => block.Text.Contains(text, StringComparison.Ordinal));

    private sealed class Services(IServiceProvider fallback, Dictionary<Type, object> overrides) : IServiceProvider
    { public object? GetService(Type type) => overrides.TryGetValue(type, out var value) ? value : fallback.GetService(type); }

    private sealed class Teller(SiloApiClient client, WrappedAccess access) : WrappedStorySource
    {
        internal WrappedReport? Report;
        public override string Title => WrappedScenes.Title;
        public override async Task<Func<IReadOnlyList<WrappedScene>>> ReadAsync(int year, string tz, CancellationToken ct)
        {
            var report = Report ?? await WrappedApi.For(client).GetReportAsync(access, year, tz, ct);
            return () => WrappedScenes.For(report, year, Dates());
        }
    }

    private static WrappedReport Tell(WrappedFixtureData.Kind kind)
        => JsonSerializer.Deserialize<WrappedReport>(WrappedFixtureData.Report(kind), new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower })!;

    internal static async Task RunAsync()
    {
        var slot = typeof(SiloPlayer.App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
        var original = (IServiceProvider)slot.GetValue(null)!;
        var wire = new Wire();
        using var http = new HttpClient(wire);
        using var images = new ImageService(System.IO.Path.Combine(Program.ResultDirectory, "wrapped-images"));
        var client = new SiloApiClient(http);
        client.SetBaseUrl(WrappedFixtureData.Host);
        using var auth = new AuthService(client, new AuthApi(client));
        auth.SelectProfile("viewer");
        var now = Season;
        slot.SetValue(null, new Services(original, new()
        {
            [typeof(SiloApiClient)] = client, [typeof(AuthService)] = auth, [typeof(HttpClient)] = http, [typeof(ImageService)] = images,
            [typeof(SettingsService)] = new SettingsService(System.IO.Path.Combine(Program.ResultDirectory, "wrapped-settings")),
            [typeof(WrappedInvitations)] = new WrappedInvitations(new WrappedApi(client), () => now, () => "America/New_York"),
        }));
        try
        {
            // One window for each telling, side by side: the scenes' own waits overlap.
            await Task.WhenAll(
                Pass("the year at 1440", () => TellAsync(client, "1440", WrappedFixtureData.Kind.Rich, 1440, 900, null)),
                Pass("the year at 460", () => TellAsync(client, "460", WrappedFixtureData.Kind.Rich, 460, 900, null)),
                Pass("long titles at 1440", () => TellAsync(client, "long-1440", WrappedFixtureData.Kind.LongTitles, 1440, 900, null)),
                Pass("long titles at 460", () => TellAsync(client, "long-460", WrappedFixtureData.Kind.LongTitles, 460, 900, null)),
                Pass("no artwork at 1440", () => TellAsync(client, "noart-1440", WrappedFixtureData.Kind.NoArt, 1440, 900, null)),
                Pass("no artwork at 460", () => TellAsync(client, "noart-460", WrappedFixtureData.Kind.NoArt, 460, 900, "time origins firstTitle topShows topMovies actor rhythm style")),
                Pass("failing artwork", () => TellAsync(client, "broken-1440", WrappedFixtureData.Kind.BrokenArt, 1440, 900, "time firstTitle topMovies actor rhythm")),
                Pass("a laptop", () => TellAsync(client, "1280x640", WrappedFixtureData.Kind.Rich, 1280, 640, "time origins mix topMovies episodeRun rhythm habits style finale")),
                Pass("an empty year", () => TellAsync(client, "empty-1440", WrappedFixtureData.Kind.Empty, 1440, 900, null)),
                Pass("an empty year, narrow", () => TellAsync(client, "empty-460", WrappedFixtureData.Kind.Empty, 460, 900, null)));
            await Pass("null actor work and mixed monthly artwork", () => MixedArtworkAsync(client));
            await Pass("tickets", TicketsAsync);
            await Pass("the card's shapes", CardsAsync);
            await Pass("the button, the keys and the overlay", () => OverlayAsync(client, auth, wire));
            await Pass("the invitation", () => InvitationAsync(client, auth, wire, date => now = date));
            await Pass("right to left", () => ArabicAsync(client));
            await Pass("the mark", MarkAsync);
        }
        finally { slot.SetValue(null, original); }
    }

    private static async Task Pass(string name, Func<Task> part)
    {
        try { await part(); }
        catch (Exception error) { Program.Log($"FAIL: {name}: {error.GetType().Name} {error.Message} {error.StackTrace?.Split('\n').FirstOrDefault(line => line.Contains("Wrapped", StringComparison.Ordinal))?.Trim()}"); }
    }

    // ----- Every scene ---------------------------------------------------------------------------------------------------

    internal static async Task<(Window Window, Grid Root)> OpenWindowAsync(int width, int height)
    {
        var root = new Grid { Background = (Brush)Application.Current.Resources["AppBackgroundBrush"] };
        var window = new Window { Content = root };
        if (window.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter) presenter.SetBorderAndTitleBar(false, false);
        window.AppWindow.Move(new(-20000, -20000));
        window.AppWindow.Show(false);
        await Until(() => root.XamlRoot != null, "a window");
        await SizeAsync(window, root, width, height);
        return (window, root);
    }

    internal static async Task SizeAsync(Window window, FrameworkElement root, int width, int height)
    {
        var scale = root.XamlRoot.RasterizationScale;
        window.AppWindow.ResizeClient(new((int)Math.Round(width * scale), (int)Math.Round(height * scale)));
        await Until(() => Math.Abs(root.ActualWidth - width) <= 1 && Math.Abs(root.ActualHeight - height) <= 1, $"a window of {width} by {height}");
    }

    /// <summary>The scene has come in and has its pictures.</summary>
    internal static async Task SettledAsync(WrappedStoryView story)
    {
        await story.Reading;
        var id = story.Scenes.Count > 0 ? story.Scenes[story.Index].Id : "";
        await Until(() => story.Shown is { IsLoaded: true, ActualHeight: > 0 }, "the scene " + id);
        // The reel turns longest; bars, strips and stills take 700 ms.
        await Task.Delay(id == "time" ? 1750 : 1000);
        if (id == "finale") await Until(() => story.SaveButton is { Opacity: 1 }, "the ticket");
    }

    private static async Task TellAsync(SiloApiClient client, string name, WrappedFixtureData.Kind kind, int width, int height, string? only)
    {
        var (window, root) = await OpenWindowAsync(width, height);
        try
        {
            var story = new WrappedStoryView(new Teller(client, WrappedApi.For(client).Capture()) { Report = Tell(kind) }, client, 2026, 2026, "America/New_York", () => { });
            root.Children.Add(story);
            await SettledAsync(story);
            if (kind == WrappedFixtureData.Kind.Empty)
            {
                Check(story.Scenes.Count == 1 && Says(story, "No recorded viewing for this year.") && story.NextButton.Opacity == 0, name + ": an empty year says so and offers no way on.");
                await MediaParityNativeFixture.CaptureAsync(story, $"wrapped-{name}-time.png");
                return;
            }
            if (kind == WrappedFixtureData.Kind.Rich && only == null)
                Check(string.Join(' ', story.Scenes.Select(scene => scene.Id)) == "time origins firstTitle mix topShows topMovies episodeRun rewatch actor taste streak rhythm latestTitle habits style finale", name + ": the sixteen scenes come in the official order.");
            var problems = new List<string>();
            var foot = Bounds(story.NextButton, story);
            var close = Bounds(story.CloseButton, story);
            for (var index = 0; index < story.Scenes.Count; index++)
            {
                var id = story.Scenes[index].Id;
                if (only != null && !only.Split(' ').Contains(id)) continue;
                story.GoTo(index);
                await Until(() => story.Index == index && story.Shown is { IsLoaded: true, ActualHeight: > 0 }, id);
                var (first, tall) = (story.Shown!.ActualOffset, story.Shown.ActualHeight);
                await SettledAsync(story);
                var scroller = (ScrollViewer)story.Content;
                await MediaParityNativeFixture.CaptureAsync(story, $"wrapped-{name}-{index + 1:00}-{id}.png");
                if (scroller.ScrollableHeight > 1)
                {
                    Program.Log($"INFO: {name} {id} scrolls by {scroller.ScrollableHeight:0}.");
                    if (width > 700 && kind == WrappedFixtureData.Kind.Rich && height >= 900) problems.Add(id + " does not fit the window");
                    scroller.ChangeView(null, scroller.ScrollableHeight, null, true);
                    await Task.Delay(120);
                    await MediaParityNativeFixture.CaptureAsync(story, $"wrapped-{name}-{index + 1:00}-{id}-end.png");
                    scroller.ChangeView(null, 0, null, true);
                    await Task.Delay(120);
                }
                // Artwork that fails late counts as none, and the scene is drawn anew without it.
                if (kind != WrappedFixtureData.Kind.BrokenArt && (Math.Abs(story.Shown!.ActualHeight - tall) > 1 || (story.Shown.ActualOffset - first).Length() > 1))
                    problems.Add($"{id} moved after it was shown ({tall:0.#} at {first.Y:0.#} to {story.Shown.ActualHeight:0.#} at {story.Shown.ActualOffset.Y:0.#})");
                foreach (var text in All<TextBlock>(story.Shown).Where(text => text.ActualWidth > 0 && text.Opacity > 0))
                {
                    if (CutWord(text) is { } word) problems.Add($"{id}: \"{word}\" is cut");
                    var box = Bounds(text, story);
                    if (box.Left < -2 || box.Right > width + 2) problems.Add($"{id}: \"{text.Text}\" leaves the window ({box.Left:0} to {box.Right:0})");
                }
                if (scroller.ScrollableHeight <= 1 && (Moved(foot, Bounds(story.NextButton, story)) || Moved(close, Bounds(story.CloseButton, story)))) problems.Add(id + " moved the header or the foot");
            }
            Check(problems.Count == 0, $"{name}: every scene stands in its window and keeps its place{(problems.Count == 0 ? "" : ": " + string.Join("; ", problems.Distinct().Take(12)))}.");
        }
        finally { window.Close(); }
    }

    /// <summary>A word that is wider than the text it stands in, so that its letters go on two lines.</summary>
    private static string? CutWord(TextBlock text)
    {
        if (text.ActualHeight < text.LineHeight * 1.5 || text.IsTextTrimmed) return null;
        var probe = new TextBlock { FontFamily = text.FontFamily, FontSize = text.FontSize, FontWeight = text.FontWeight, CharacterSpacing = text.CharacterSpacing };
        foreach (var word in text.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            probe.Text = word;
            probe.Measure(new(double.PositiveInfinity, double.PositiveInfinity));
            // A hyphen is a place to break. The distance kept after a last letter is not part of a line.
            if (!word.Contains('-') && probe.DesiredSize.Width > text.ActualWidth + .2 * text.FontSize) return word;
        }
        return null;
    }

    private static Windows.Foundation.Rect Bounds(FrameworkElement element, UIElement root) => element.TransformToVisual(root).TransformBounds(new(0, 0, element.ActualWidth, element.ActualHeight));
    private static bool Moved(Windows.Foundation.Rect a, Windows.Foundation.Rect b) => Math.Abs(a.X - b.X) > 1 || Math.Abs(a.Y - b.Y) > 1;

    private static async Task MixedArtworkAsync(SiloApiClient client)
    {
        var (window, root) = await OpenWindowAsync(1100, 760);
        try
        {
            var report = Tell(WrappedFixtureData.Kind.Rich);
            report.ActorWorks!.Insert(0, null!);
            var winners = report.MonthlyWinners!;
            winners.Single(item => item.Month == 2).BackdropUrl = "/art/missing/february";
            winners.Single(item => item.Month == 4).BackdropUrl = "/art/missing/april";
            var story = new WrappedStoryView(new Teller(client, WrappedApi.For(client).Capture()) { Report = report }, client, 2026, 2026, "UTC", () => { });
            root.Children.Add(story);
            await Until(() => story.Scenes.Count > 1 && story.Shown?.IsLoaded == true, "the mixed report");
            var actor = story.Scenes.ToList().FindIndex(scene => scene.Id == "actor");
            story.GoTo(actor - 1);
            await SettledAsync(story); // Read-ahead builds the actor before direct navigation.
            story.GoTo(actor);
            await SettledAsync(story);
            Check(Says(story.Shown!, "Mira Vale") && Says(story.Shown!, "Glass Harbor"), "a null work does not lose the actor or the remaining works.");
            story.GoTo(story.Scenes.ToList().FindIndex(scene => scene.Id == "rhythm"));
            await SettledAsync(story);
            var still = (Canvas)((Grid)story.Shown!).Children[0];
            void Choose(string month) => Invoke(All<Button>(story.Shown!).Single(button => AutomationProperties.GetName(button).StartsWith(month, StringComparison.Ordinal)));
            bool Loaded() => still.Children.Count == 1 && ((Grid)still.Children[0]).Children[0].Opacity == 1;
            Choose("January");
            await Until(Loaded, "January's still");
            Choose("February");
            await Until(() => still.Children.Count == 0, "a failed February still clears January");
            Choose("April");
            Choose("January");
            await Task.Delay(500);
            Check(Loaded() && Visible(story, "31h 0m total in January"), "an older failed request cannot clear January's still.");
        }
        finally { window.Close(); }
    }

    private static async Task TicketsAsync()
    {
        foreach (var (name, kind, portrait) in new[] { ("wide", WrappedFixtureData.Kind.Rich, false), ("tall", WrappedFixtureData.Kind.Rich, true) })
        {
            var card = ((WrappedFinaleBody)WrappedScenes.For(Tell(kind), 2026, new WrappedDates())[^1].Body).Card;
            foreach (var (part, shown) in new[] { ("style", card), ("plain", card with { WatchingStyle = null, Record = null, Estimate = null }) })
            {
                var png = await WrappedTicketPicture.RenderAsync(shown, portrait);
                await File.WriteAllBytesAsync(System.IO.Path.Combine(Program.ResultDirectory, $"wrapped-ticket-{name}-{part}.png"), png);
                var (width, height) = (png[16] << 24 | png[17] << 16 | png[18] << 8 | png[19], png[20] << 24 | png[21] << 16 | png[22] << 8 | png[23]);
                Check((width, height) == (portrait ? (1080, 1350) : (2000, 1125)), $"the {name} {part} ticket is {width} by {height}.");
            }
        }
    }

    private static async Task MarkAsync()
    {
        await Task.Yield();
        var log = System.IO.Path.Combine(Program.ResultDirectory, "errors.txt");
        var failures = File.Exists(log) ? File.ReadAllLines(log).Where(line => line.Contains("wrapped_mark_unavailable", StringComparison.Ordinal) || line.Contains("wrapped_ticket_failed", StringComparison.Ordinal)).ToList() : [];
        Check(failures.Count == 0, "every ticket carries the Silo mark" + (failures.Count == 0 ? "." : ": " + failures[0]));
    }

    private static async Task CardsAsync()
    {
        foreach (var (width, height) in new[] { (1440, 900), (900, 420), (620, 860), (460, 560) })
        {
            var (window, root) = await OpenWindowAsync(width, height);
            try
            {
                var card = new WrappedInvitationCard(() => WrappedInvitationText.Personal(2026), server: false);
                card.Fit(width, height);
                root.Children.Add(card);
                await Task.Delay(1750);
                await MediaParityNativeFixture.CaptureAsync(root, $"wrapped-card-{width}x{height}.png");
                var frame = (FrameworkElement)card.Content;
                Check(frame.ActualWidth <= width - 23 && frame.ActualHeight <= height - 31 && All<ScrollViewer>(card).First().ScrollableHeight < 1, $"the card fits a window of {width} by {height} ({frame.ActualWidth:0} by {frame.ActualHeight:0}).");
            }
            finally { window.Close(); }
        }
    }

    // ----- The button, the keys and the overlay --------------------------------------------------------------------------

    private static async Task OverlayAsync(SiloApiClient client, AuthService auth, Wire wire)
    {
        var (window, root) = await OpenWindowAsync(1100, 760);
        try
        {
            var launcher = new WrappedLauncher();
            var header = new PageHeaderPanel { Margin = new(40, 56, 40, 24), VerticalAlignment = VerticalAlignment.Top, Children = { new TextBlock { Text = "History", Style = (Style)Application.Current.Resources["PageHeaderTitleStyle"] }, launcher } };
            root.Children.Add(header);
            await Task.Delay(100);
            foreach (var refusal in new[] { null, """{"state":"unsupported","allowed":true}""", """{"state":"available","allowed":false}""" })
            {
                wire.Capabilities = refusal;
                auth.SelectProfile("viewer");
                await launcher.OfferAsync();
                Check(launcher.Visibility == Visibility.Collapsed, "no button when the server answers " + (refusal ?? "404") + ".");
            }
            wire.Capabilities = """{"revision":"1","state":"available","allowed":true,"invitations":true}""";
            auth.SelectProfile("viewer");
            var tall = header.ActualHeight;
            await launcher.OfferAsync();
            await Task.Delay(100);
            Check(launcher.Visibility == Visibility.Visible && Math.Abs(header.ActualHeight - tall) < 1, $"the button comes without moving the header ({tall:0.#} to {header.ActualHeight:0.#}).");
            await MediaParityNativeFixture.CaptureAsync(root, "wrapped-history-button.png");

            // A held read keeps the room of the header and the foot.
            wire.HoldReport = new(TaskCreationOptions.RunContinuationsAsynchronously);
            launcher.Focus(FocusState.Programmatic);
            Invoke(launcher);
            var story = (WrappedStoryView)launcher.Overlay!.Content;
            await Until(() => story.Shown is { IsLoaded: true }, "the open story");
            await Task.Delay(200);
            Check(Says(story, "Loading") && story.NextButton.Opacity == 0, "the story says that it is loading.");
            var foot = Bounds(story.NextButton, story);
            await MediaParityNativeFixture.CaptureAsync(story, "wrapped-loading.png");
            wire.HoldReport.SetResult();
            wire.HoldReport = null;
            await SettledAsync(story);
            Check(!Moved(foot, Bounds(story.NextButton, story)) && story.NextButton.Opacity == 1, "the way through the scenes appears where its room was kept.");
            Check(wire.Count("GET /api/v2/history/wrapped?year=2026") == 1, "the year in season was read once.");
            await Until(() => wire.Claims.Length == 1, "the dismissal");
            Check(wire.Claims[0].Contains("\"dismiss\"", StringComparison.Ordinal), "opening by hand in the season answers the invitation: " + wire.Claims[0]);
            Check(ReferenceEquals(FocusManager.GetFocusedElement(story.XamlRoot), story), "the focus starts on the story.");

            await KeyAsync(window, VirtualKey.Right, () => story.Index == 1, "Right goes on");
            await KeyAsync(window, VirtualKey.Left, () => story.Index == 0, "Left goes back");
            await KeyAsync(window, VirtualKey.Left, () => story.Index == 0, "Left stays at the start");
            story.PreviousButton.Focus(FocusState.Programmatic);
            story.YearChoice.Focus(FocusState.Programmatic);
            await KeyAsync(window, VirtualKey.Right, () => story.Index == 0, "the year keeps its own arrows");
            Check(story.Index == 0, "the arrows of the year choice do not change the scene.");
            story.YearChoice.IsDropDownOpen = true;
            await Until(() => VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot).Count > 1, "the years");
            await Task.Delay(500);
            var years = VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot).Select(popup => popup.Child).OfType<FrameworkElement>().First(child => !All<WrappedStoryView>(child).Any());
            await MediaParityNativeFixture.CaptureAsync(All<Border>(years).First(border => border.Name == "PopupBorder"), "wrapped-years.png");
            Check(All<ComboBoxItem>(years).Select(item => (string)item.Content).SequenceEqual(["2026", "2025"]), "the year offers this one and the last.");
            story.YearChoice.IsDropDownOpen = false;
            await Task.Delay(200);
            Invoke(story.NextButton);
            Invoke(story.PreviousButton);
            Check(story.Index == 0 && ReferenceEquals(FocusManager.GetFocusedElement(story.XamlRoot), story), "a Previous that switches itself off leaves the focus in the story.");

            var rhythm = story.Scenes.ToList().FindIndex(scene => scene.Id == "rhythm");
            story.GoTo(rhythm);
            await SettledAsync(story);
            var bars = All<Button>(story.Shown!).ToList();
            var shown = story.Shown!.ActualHeight;
            Check(bars.Count == 11 && Says(story.Shown, "47h 30m total in October"), $"the chart starts at the busiest month and offers the months with time ({bars.Count}).");
            bars.Single(bar => AutomationProperties.GetName(bar).StartsWith("October", StringComparison.Ordinal)).Focus(FocusState.Programmatic);
            await KeyAsync(window, VirtualKey.Left, () => Visible(story, "33h 0m total in September"), "Left chooses September");
            await KeyAsync(window, VirtualKey.Home, () => Visible(story, "31h 0m total in January"), "Home chooses January");
            Check(story.Index == rhythm && Math.Abs(story.Shown.ActualHeight - shown) < .5, "choosing a month keeps the scene and moves nothing.");
            await Task.Delay(900);
            await MediaParityNativeFixture.CaptureAsync(story, "wrapped-rhythm-january.png");

            // A resize keeps the scene and the month.
            await SizeAsync(window, root, 640, 760);
            await Task.Delay(900);
            Check(story.Index == rhythm && Visible(story, "31h 0m total in January"), "a resize keeps the scene and its month.");
            await MediaParityNativeFixture.CaptureAsync(story, "wrapped-rhythm-january-640.png");
            await SizeAsync(window, root, 1100, 760);

            (string Name, byte[] Png)? saved = null;
            story.SavePicture = (name, png) => { saved = (name, png); return Task.FromResult(true); };
            story.GoTo(story.Scenes.Count - 1);
            await SettledAsync(story);
            Check(AutomationProperties.GetName(story.NextButton) == "Replay", "the last scene offers Replay.");
            Invoke(story.SaveButton!);
            await Until(() => saved != null, "the saved ticket");
            Check(saved!.Value.Name == "silo-wrapped-2026.png" && saved.Value.Png.Length > 20000, $"Save PNG gives {saved.Value.Name} with {saved.Value.Png.Length} bytes.");
            Invoke(story.NextButton);
            Check(story.Index == 0, "Replay starts over.");

            wire.FailReport = true;
            story.YearChoice.SelectedIndex = 1;
            await story.Reading;
            await Task.Delay(500);
            Check(story.Failed && Says(story, "Couldn\u2019t load Wrapped.") && wire.Count("GET /api/v2/history/wrapped?year=2025") == 1, "a failed year says so and is not read again by itself.");
            await MediaParityNativeFixture.CaptureAsync(story, "wrapped-failed.png");
            wire.FailReport = false;
            wire.ReportYear = 2026;
            Invoke(All<Button>(story.Shown!).Single());
            await story.Reading;
            await Until(() => story.Shown is { IsLoaded: true }, "the year mismatch retry");
            Check(story.Failed && story.Scenes.Count == 0 && Says(story, "Couldn\u2019t load Wrapped."), "another year's report cannot produce scenes or a ticket.");
            wire.ReportYear = null;
            Invoke(All<Button>(story.Shown!).Single());
            await SettledAsync(story);
            Check(!story.Failed && story.Year == 2025 && story.Scenes.Count > 1 && story.Scenes[^1].Body is WrappedFinaleBody { Card.Year: 2025 }, "Retry reads the year.");
            var first = launcher.Overlay!;
            await KeyAsync(window, VirtualKey.Escape, () => !first.IsOpen && launcher.Overlay == null, "Escape closes and releases the story");
            await Until(() => ReferenceEquals(FocusManager.GetFocusedElement(root.XamlRoot), launcher), "the focus back on the button");
            Program.Log("PASS: closing gives the focus back to the button.");

            Invoke(launcher);
            var open = launcher.Overlay!;
            await Until(() => ((WrappedStoryView)open.Content).Scenes.Count > 1, "the loaded story");
            Check(client.TryInvalidateAccessContext(client.CaptureContext(), out _, transportCatchUp: true) && open.IsOpen,
                "a transport reconnect keeps the story open.");
            await Task.Run(() => client.InvalidateAccessContext());
            await Until(() => !open.IsOpen, "the story closed after a permission change");
            Check(!WrappedOverlay.IsAnyOpen && ((WrappedStoryView)open.Content).Scenes.Count == 0, "permission loss retires the loaded scenes.");

            auth.SelectProfile("viewer", "fixture-proof");
            await launcher.OfferAsync();
            Invoke(launcher);
            var verified = launcher.Overlay!;
            await Until(() => ((WrappedStoryView)verified.Content).Scenes.Count > 1, "the verified profile's story");
            auth.ClearSelectedProfile();
            await Until(() => !verified.IsOpen && !WrappedOverlay.IsAnyOpen, "the story uncovered the PIN chooser");

            auth.SelectProfile("viewer");
            await launcher.OfferAsync();
            Invoke(launcher);
            var overlay = launcher.Overlay!;
            await SettledAsync((WrappedStoryView)overlay.Content);
            auth.SelectProfile("somebody-else");
            await Until(() => !overlay.IsOpen, "the closed story");
            Check(!WrappedOverlay.IsAnyOpen, "another profile closes the story.");

            auth.SelectProfile("viewer", "pin-proof");
            await launcher.OfferAsync();
            Invoke(launcher);
            var pinOverlay = launcher.Overlay!;
            await SettledAsync((WrappedStoryView)pinOverlay.Content);
            var context = client.CaptureContext();
            auth.HandleProfileVerificationRequired(new(context.AuthenticationGeneration, context.RequestContextGeneration, context.ProfileId));
            await Until(() => !WrappedOverlay.IsAnyOpen, "PIN verification closes the story");
            Check(!pinOverlay.IsOpen && auth.SelectedProfileId == null, "the PIN picker is not covered by the retired profile's story.");

            var generation = auth.SetTokens("admin", "admin-refresh", 3600);
            auth.SetCurrentUser(new() { Id = "admin", Role = "admin" });
            if (!await auth.BeginViewAsAsync(new() { AccessToken = "view", RefreshToken = "view-refresh", ExpiresIn = 3600, User = new() { Id = "target" } }, "admin", generation))
                throw new InvalidOperationException("View as did not start.");
            try
            {
                auth.SelectProfile("viewed-profile");
                wire.Requests.Clear();
                await launcher.OfferAsync();
                Invoke(launcher);
                var viewed = launcher.Overlay!;
                await Until(() => ((WrappedStoryView)viewed.Content).Scenes.Count > 1, "the viewed profile's story");
                Check(viewed.IsOpen && wire.Claims.Length == 0, "view as opens the recap without answering the invitation.");
                viewed.Close();
            }
            finally { auth.Logout(); }
        }
        finally { window.Close(); }
    }

    private static bool Visible(WrappedStoryView story, string text) => All<TextBlock>(story.Shown!).Any(block =>
    {
        if (block.Text != text) return false;
        for (DependencyObject? at = block; at != null && !ReferenceEquals(at, story); at = VisualTreeHelper.GetParent(at)) if (at is UIElement { Opacity: 0 }) return false;
        return true;
    });

    // ----- The invitation ------------------------------------------------------------------------------------------------

    private static async Task InvitationAsync(SiloApiClient client, AuthService auth, Wire wire, Action<DateTime> setNow)
    {
        var (window, root) = await OpenWindowAsync(1100, 760);
        try
        {
            var page = new Grid { Children = { new Button { Content = "Something on Home", HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top } } };
            root.Children.Add(page);
            await Until(() => page.IsLoaded, "the page");
            var (quiet, playing) = (false, false);
            WrappedInvitationHost Host(bool may = true) => new(page, new()
            {
                MayInvite = async (api, access, ct) => may && (await api.GetCapabilitiesAsync(access, ct)).CanInvite && await api.IsIntroducedAsync(access, ct),
                Quiet = () => quiet && !WrappedOverlay.IsAnyOpen, Playing = () => playing, Text = WrappedInvitationText.Personal, Story = (api, access) => new PersonalWrappedSource(api, access),
            });
            void Fresh(string profile) { auth.SelectProfile(profile); wire.Requests.Clear(); (quiet, playing) = (false, false); }

            // A profile that has not been introduced, or a server without invitations, is never asked about.
            Fresh("new"); wire.Introduced = false; quiet = true;
            var host = Host(); host.Start();
            await Task.Delay(1800);
            Check(wire.Claims.Length == 0 && host.Card == null, "a profile before its introduction is not invited.");
            host.Stop(); wire.Introduced = true;
            Fresh("old-server"); wire.Capabilities = """{"revision":"1","state":"available","allowed":true}"""; quiet = true;
            host = Host(); host.Start();
            await Task.Delay(1800);
            Check(wire.Claims.Length == 0 && host.Card == null, "a server without invitations is not asked.");
            host.Stop(); wire.Capabilities = """{"revision":"1","state":"available","allowed":true,"invitations":true}""";

            Fresh("busy");
            host = Host(); host.Start();
            await Task.Delay(1800);
            Check(wire.Claims.Length == 0, "nothing is claimed while something lies over the page.");
            // Home reloads during the claim: the answer is kept and asked for once.
            wire.HoldClaim = new(TaskCreationOptions.RunContinuationsAsynchronously);
            quiet = true;
            await Until(() => wire.Claims.Length == 1, "the claim");
            host.Stop(); host.Start(); quiet = false;
            wire.HoldClaim.SetResult(); wire.HoldClaim = null;
            await Task.Delay(1300);
            Check(host.Card == null, "a won prompt waits while something lies over the page.");
            quiet = true;
            await Until(() => host.Card is { IsOpen: true }, "the card");
            await Task.Delay(1750);
            var card = (WrappedInvitationCard)host.Card!.Content;
            await MediaParityNativeFixture.CaptureAsync((FrameworkElement)VisualTreeHelper.GetParent(card), "wrapped-card-open.png");
            Check(wire.Claims.Length == 1 && wire.Claims[0].Contains("\"claim\"", StringComparison.Ordinal) && wire.Count("GET /api/v2/history/wrapped?") == 0, "one claim, and no report before Watch.");
            Check(ReferenceEquals(FocusManager.GetFocusedElement(card.XamlRoot), card.WatchButton), "the focus is on Watch.");
            playing = true; quiet = false;
            await Until(() => host.Card == null && !WrappedOverlay.IsAnyOpen, "the card that makes way for playback");
            playing = false; quiet = true;
            await Until(() => host.Card is { IsOpen: true }, "the card after playback");
            Check(wire.Claims.Length == 1, "the card makes way for playback and comes back without a second claim.");
            client.InvalidateAccessContext();
            await Until(() => host.Card == null && !WrappedOverlay.IsAnyOpen, "permissions changed while the card was open");
            host.Start();
            await Until(() => host.Card is { IsOpen: true, Content.IsLoaded: true }, "the won prompt after fresh permission checks");
            Check(wire.Claims.Length == 1 && wire.Count("GET /api/v2/history/wrapped/capabilities") == 2, "retiring a card is not the viewer's answer.");
            auth.ClearSelectedProfile();
            await Until(() => host.Card == null && !WrappedOverlay.IsAnyOpen, "the card uncovered the PIN chooser");
            auth.SelectProfile("busy");
            setNow(new DateTime(2027, 1, 1));
            host.Start();
            await Until(() => host.Card is { IsOpen: true, Content.IsLoaded: true }, "the card after re-verification");
            Check(wire.Claims.Length == 1, "re-verification preserves the won prompt.");
            card = (WrappedInvitationCard)host.Card!.Content;
            Invoke(card.WatchButton!);
            await Until(() => host.Story is { IsOpen: true } && host.Card == null, "the story");
            var watched = (WrappedStoryView)host.Story!.Content;
            await SettledAsync(watched);
            Check(watched.Year == 2026 && wire.Count("GET /api/v2/history/wrapped?year=2026") == 1, "Watch opens the year of the season.");
            Check(watched.YearChoice.Items.Cast<ComboBoxItem>().Select(item => (int)item.Tag).SequenceEqual([2027, 2026]) && watched.YearChoice.SelectedIndex == 1,
                "January offers the new year with the previous year's recap selected.");
            host.Story.Close();
            Check(host.Story == null && watched.Shown == null && watched.Scenes.Count == 0, "cached Home releases the closed story and its scenes.");
            host.Stop(); host.Start();
            await Task.Delay(1800);
            Check(wire.Claims.Length == 1 && host.Card == null, "an answered card does not come back.");
            host.Stop();

            foreach (var (profile, answer) in new[] { ("later", "Maybe later"), ("cross", "Close"), ("escape", "Escape") })
            {
                Fresh(profile); quiet = true;
                host = Host(); host.Start();
                await Until(() => host.Card is { IsOpen: true, Content.IsLoaded: true }, "the card for " + answer);
                card = (WrappedInvitationCard)host.Card!.Content;
                await Task.Delay(100);
                if (answer == "Escape") await KeyAsync(window, VirtualKey.Escape, () => host.Card == null, "Escape closes the card");
                else Invoke(answer == "Close" ? card.CloseButton! : card.LaterButton!);
                await Until(() => host.Card == null && !WrappedOverlay.IsAnyOpen, answer);
                await Task.Delay(1300);
                Check(host.Card == null && wire.Claims.Length == 1, answer + " leaves nothing on the page and sends nothing more.");
                host.Stop();
            }
            Fresh("hidden"); wire.Invitation = "hidden"; quiet = true;
            host = Host(); host.Start();
            await Until(() => wire.Claims.Length == 1, "a refused claim");
            await Task.Delay(1300);
            Check(host.Card == null && wire.Claims.Length == 1, "a prompt that was used elsewhere shows nothing.");
            host.Stop(); wire.Invitation = "prompt";

            foreach (var watch in new[] { false, true })
            {
                setNow(new DateTime(2027, 1, 16, 23, 59, 59));
                Fresh(watch ? "expiry-watch" : "expiry-tick"); quiet = true;
                host = Host(); host.Start();
                await Until(() => host.Card is { IsOpen: true, Content.IsLoaded: true }, "the last day of the season");
                card = (WrappedInvitationCard)host.Card!.Content;
                setNow(new DateTime(2027, 1, 17));
                if (watch) Invoke(card.WatchButton!);
                await Until(() => host.Card == null && !host.IsWaiting, "the expired invitation");
                Check(host.Story == null && !WrappedOverlay.IsAnyOpen && wire.Count("GET /api/v2/history/wrapped?") == 0, "an expired card cannot open the old season.");
            }
            setNow(Season);
        }
        finally { window.Close(); }
    }

    private static async Task ArabicAsync(SiloApiClient client)
    {
        var before = LocaleService.Shared.Current;
        LocaleService.Shared.Apply(LocaleService.Shared.Create(AppLocaleResolution.Resolve("ar", ["en-US"], "en-US")));
        try
        {
            var card = OpenArabicCardAsync();
            await Task.WhenAll(card, TellRightToLeftAsync(client, "ar-1440", WrappedFixtureData.Kind.Rich, 1440), TellRightToLeftAsync(client, "ar-noart-1440", WrappedFixtureData.Kind.NoArt, 1440));
            var ticket = ((WrappedFinaleBody)WrappedScenes.For(Tell(WrappedFixtureData.Kind.Rich), 2026, new WrappedDates())[^1].Body).Card;
            await File.WriteAllBytesAsync(System.IO.Path.Combine(Program.ResultDirectory, "wrapped-ticket-ar.png"), await WrappedTicketPicture.RenderAsync(ticket, false));
            Program.Log("PASS: the story, the card and the ticket are drawn right to left.");
        }
        finally { LocaleService.Shared.Apply(LocaleService.Shared.Create(before.Resolution)); }
    }

    private static async Task OpenArabicCardAsync()
    {
        var (window, root) = await OpenWindowAsync(1100, 760);
        try
        {
            root.FlowDirection = FlowDirection.RightToLeft;
            var card = new WrappedInvitationCard(() => WrappedInvitationText.Personal(2026), server: false);
            card.Fit(1100, 760);
            root.Children.Add(card);
            await Task.Delay(1750);
            await MediaParityNativeFixture.CaptureAsync(root, "wrapped-card-ar.png");
        }
        finally { window.Close(); }
    }

    private static async Task TellRightToLeftAsync(SiloApiClient client, string name, WrappedFixtureData.Kind kind, int width)
    {
        var (window, root) = await OpenWindowAsync(width, 900);
        try
        {
            root.FlowDirection = FlowDirection.RightToLeft;
            var story = new WrappedStoryView(new Teller(client, WrappedApi.For(client).Capture()) { Report = Tell(kind) }, client, 2026, 2026, "America/New_York", () => { });
            root.Children.Add(story);
            await SettledAsync(story);
            foreach (var id in kind == WrappedFixtureData.Kind.NoArt ? "time origins actor" .Split(' ') : "time firstTitle topShows rewatch rhythm finale".Split(' '))
            {
                story.GoTo(story.Scenes.ToList().FindIndex(scene => scene.Id == id));
                await SettledAsync(story);
                await MediaParityNativeFixture.CaptureAsync(story, $"wrapped-{name}-{id}.png");
            }
        }
        finally { window.Close(); }
    }

    // ----- In the real shell ---------------------------------------------------------------------------------------------

    internal static readonly Wire ShellWire = new();

    internal static async Task RunShellAsync(SiloPlayer.MainWindow window, IServiceProvider services)
    {
        var frame = (Frame)((FrameworkElement)window.Content).FindName("ContentFrame");
        var root = (Grid)window.Content;
        var navigation = services.GetRequiredService<SiloPlayer.Helpers.NavigationService>();
        ShellWire.Requests.Clear();
        var dialog = new ContentDialog { Title = "Something else", Content = "A dialog that was there first", CloseButtonText = "Close", XamlRoot = root.XamlRoot };
        if (!window.TryEnterAuthenticatedPage(typeof(SiloPlayer.Views.HomePage), null, out var failure)) throw new InvalidOperationException("Home did not open", failure);
        var showing = dialog.ShowAsync();
        await Until(() => frame.Content is SiloPlayer.Views.HomePage home && ShellWire.Count("GET /api/v2/onboarding/state") == 1, "Home and its introduction");
        await Task.Delay(2200);
        Check(ShellWire.Claims.Length == 0 && !WrappedOverlay.IsAnyOpen, "a dialog over Home keeps the invitation from being asked for.");
        var pane = (NavigationView)root.FindName("NavView");
        var size = window.AppWindow.Size;
        window.AppWindow.Resize(new((int)(860 * root.XamlRoot.RasterizationScale), size.Height));
        await Until(() => pane.PaneDisplayMode == NavigationViewPaneDisplayMode.LeftMinimal, "the narrow shell");
        dialog.Hide();
        await showing;
        pane.IsPaneOpen = true;
        await Task.Delay(1600);
        Check(pane.IsPaneOpen && ShellWire.Claims.Length == 0 && !WrappedOverlay.IsAnyOpen, "the drawer prevents a claim.");
        ShellWire.HoldClaim = new(TaskCreationOptions.RunContinuationsAsynchronously);
        pane.IsPaneOpen = false;
        await Until(() => ShellWire.Claims.Length == 1, "the claim after closing the drawer");
        pane.IsPaneOpen = true;
        ShellWire.HoldClaim.SetResult();
        ShellWire.HoldClaim = null;
        await Task.Delay(1600);
        Check(pane.IsPaneOpen && !WrappedOverlay.IsAnyOpen, "the won prompt waits for the drawer to close.");
        pane.IsPaneOpen = false;
        window.AppWindow.Resize(size);
        await Until(() => WrappedOverlay.IsAnyOpen, "the card on Home");
        await Task.Delay(1750);
        var card = Popups<WrappedInvitationCard>(root).Single();
        await MediaParityNativeFixture.CaptureAsync(root, "wrapped-shell-home.png");
        await MediaParityNativeFixture.CaptureAsync((FrameworkElement)VisualTreeHelper.GetParent(card), "wrapped-shell-card.png");
        Check(ShellWire.Claims.Length == 1, "Home asked for the prompt once.");
        Invoke(card.LaterButton!);
        await Until(() => !WrappedOverlay.IsAnyOpen, "the closed card");

        navigation.Navigate<SiloPlayer.Views.CatalogPage>(new SiloPlayer.Views.CatalogNavigation("history"));
        await Until(() => frame.Content is SiloPlayer.Views.CatalogPage page && page.FindName("WrappedButton") is WrappedLauncher { Visibility: Visibility.Visible }, "the button on History");
        await Task.Delay(600);
        await MediaParityNativeFixture.CaptureAsync(root, "wrapped-shell-history.png");
        var history = (SiloPlayer.Views.CatalogPage)frame.Content;
        var launcher = (WrappedLauncher)history.FindName("WrappedButton");
        Check(launcher.TransformToVisual(history).TransformPoint(default).Y < ((FrameworkElement)history.FindName("FilterPanel")).TransformToVisual(history).TransformPoint(default).Y, "the button stands in the header of History.");
        Invoke(launcher);
        await SettledAsync((WrappedStoryView)launcher.Overlay!.Content);
        Check(launcher.Overlay.IsOpen && ShellWire.Claims.Length == 2 && ShellWire.Claims[1].Contains("\"dismiss\"", StringComparison.Ordinal), "History opens the story and answers the invitation.");
        await MediaParityNativeFixture.CaptureAsync(launcher.Overlay.Content, "wrapped-shell-story.png");
        launcher.Overlay.Close();

        navigation.Navigate<SiloPlayer.Views.CatalogPage>(new SiloPlayer.Views.CatalogNavigation("favorites"));
        await Task.Delay(500);
        Check(((SiloPlayer.Views.CatalogPage)frame.Content).FindName("WrappedButton") is WrappedLauncher { Visibility: Visibility.Collapsed }, "Favorites has no such button.");
        if (!window.TryEnterAuthenticatedPage(typeof(SiloPlayer.Views.HomePage), null, out _)) throw new InvalidOperationException("Home did not open again");
        await Task.Delay(2500);
        Check(!WrappedOverlay.IsAnyOpen && ShellWire.Claims.Length == 2, "coming back to Home asks for nothing and shows nothing.");
    }

    private static IEnumerable<T> Popups<T>(FrameworkElement root) where T : DependencyObject
        => VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot).Where(popup => popup.Child != null).SelectMany(popup => All<T>(popup.Child));

    // ----- Keys, posted to the fixture's own window alone ----------------------------------------------------------------

    internal static async Task KeyAsync(Window window, VirtualKey key, Func<bool> took, string label)
    {
        var host = WinRT.Interop.WindowNative.GetWindowHandle(window);
        if (GetAncestor(GetFocus(), 2) != host) SetActiveWindow(host);
        await Until(() => GetAncestor(GetFocus(), 2) == host, "the window takes the keys");
        var target = GetFocus();
        nint extended = key is VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down or VirtualKey.Home or VirtualKey.End ? 0x01000001 : 1;
        PostMessageW(target, 0x0100, (nuint)(int)key, extended);
        await Task.Delay(40);
        PostMessageW(target, 0x0101, (nuint)(int)key, extended | unchecked((nint)0xC0000000u));
        await Task.Delay(80);
        await Until(took, key + ": " + label, 4000);
        Program.Log($"PASS: {label}.");
    }

    [DllImport("user32.dll")] private static extern nint GetFocus();
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint which);
    [DllImport("user32.dll")] private static extern bool SetActiveWindow(nint window);
    [DllImport("user32.dll")] private static extern bool PostMessageW(nint window, uint message, nuint key, nint position);
}
