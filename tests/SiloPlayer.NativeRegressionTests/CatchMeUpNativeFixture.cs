using System.Net;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;
using SiloPlayer.Views.Dialogs;

/// <summary>
/// "Catch Me Up" (official #6930, #6941) on the real <see cref="ItemDetailPage"/> and its dialog, against an
/// in-process server: the offer line keeps its place, the More entry, a series recap from writing to ready, an
/// opened episode, a premiere's last season, a translated movie recap, a refused recap, Play, a narrow window
/// and a server without the feature. The wait and the arrival (official #7246) run with Windows animations on and
/// off, with the lines that say where a recap stands (official #7091, #7214). Selector: catch-me-up.
/// </summary>
internal static class CatchMeUpNativeFixture
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    internal static async Task RunAsync(StackPanel parent)
    {
        var slot = typeof(SiloPlayer.App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
        var original = (IServiceProvider)slot.GetValue(null)!;
        var window = new Window { Content = new Grid { Background = (Brush)Application.Current.Resources["AppBackgroundBrush"] } };
        var root = (Grid)window.Content;
        try
        {
            window.AppWindow.Move(new Windows.Graphics.PointInt32(-20000, -20000));
            window.AppWindow.Show(false);
            await Task.Delay(150);
            await SizeAsync(window, root, 1440, 900);
            await using (var scope = new Scope(original, slot, root))
            {
                await SeriesAsync(scope, root);
                await MovieAsync(scope, window, root);
                await PremiereAsync(scope, root);
                await EpisodePartsAsync(scope);
                await RevisitAndPlayAsync(scope);
                await ClosingRefreshAsync(scope);
                await CatalogAndViewerAsync(scope);
            }
            foreach (var animations in new[] { true, false })
                await using (var fresh = new Scope(original, slot, root))
                    await ArrivalAsync(fresh, animations);
            await using (var states = new Scope(original, slot, root))
                await StatesAsync(states, window, root);
            await using (var older = new Scope(original, slot, root))
                await OlderServerAsync(older);
            Program.Log("PASS: CATCH_ME_UP_COMPLETED");
        }
        finally { slot.SetValue(null, original); window.Close(); }
    }

    private static async Task SizeAsync(Window window, FrameworkElement root, int width, int height)
    {
        var scale = root.XamlRoot?.RasterizationScale ?? 1;
        window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32((int)Math.Round(width * scale), (int)Math.Round(height * scale)));
        await Until(() => Math.Abs(root.ActualWidth - width) < 2, "The fixture window did not reach " + width);
        await Task.Delay(200);
    }

    private static async Task SeriesAsync(Scope scope, Grid root)
    {
        var wire = scope.Wire;
        // The capability a title page already read is what keeps the line's place on the next one.
        await TitleRecapApi.For(scope.Api).GetCapabilityAsync(scope.Api.CaptureContext());
        wire.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var page = scope.Open("series-cu");
        var line = (Button)page.FindName("CatchUpLine");
        var title = (TextBlock)page.FindName("TitleText");
        var actions = (FrameworkElement)page.FindName("HeroActionsRow");
        await Until(() => title.Text == "The Long Night" && line.Visibility == Visibility.Visible, "The series page did not keep the line's place.");
        await Until(() => wire.Count("/api/v2/watch/series-cu/companion?") == 1, "The series page did not read its recap.");
        await Task.Delay(900);
        Check(line.Opacity == 0 && !line.IsTabStop, "The held line is already visible or focusable.");
        Check(!MenuItems(page).Any(item => AutomationProperties.GetAutomationId(item) == "catch-up"), "The More entry showed before the read answered.");
        var before = new[] { Bounds(title, page), Bounds(actions, page), Bounds(line, page) };
        wire.Hold.SetResult();
        wire.Hold = null;
        await Until(() => line.Opacity == 1 && Words(line).Contains("Catch up before S02E03"), "The offer line never appeared: " + string.Join('|', Words(line)));
        await Task.Delay(600);
        var after = new[] { Bounds(title, page), Bounds(actions, page), Bounds(line, page) };
        Check(before[0] == after[0] && before[1] == after[1] && before[2].Y == after[2].Y && before[2].Height == after[2].Height,
            $"The late answer moved the hero: {string.Join(" / ", before)} -> {string.Join(" / ", after)}");
        await MediaParityNativeFixture.CaptureAsync(root, "catch-up-offer.png");
        var menu = MenuItems(page);
        var entry = menu.Single(item => AutomationProperties.GetAutomationId(item) == "catch-up");
        Check(entry.Text == "Catch Me Up", "The More entry is worded " + entry.Text);
        Program.Log("PASS: series page reads its recap once, fills the reserved offer line without moving the hero and offers the More entry.");

        Invoke(line);
        var dialog = await DialogAsync(page);
        await Until(() => wire.Posts.Count == 2, "Opening did not ask for the two recaps.");
        Check(wire.Posts[0].Contains("\"so_far\"") && wire.Posts[1].Contains("\"previously\""), "Recaps were asked out of order: " + string.Join(' ', wire.Posts));
        await Until(() => Shows(dialog, "Writing recap…") && Shows(dialog, "Getting earlier episodes ready…"), "The writing state is not shown.");
        Check(Shows(dialog, "Before you resume S02E03 at 12:34"), "The subtitle is missing.");
        await Until(() => ReferenceEquals(Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(dialog.XamlRoot), ById(dialog, "catch-up-play")), "Focus did not start on Play.");
        await Task.Delay(500);
        var surface = Surface(dialog);
        var size = (surface.ActualWidth, surface.ActualHeight);
        Program.Log($"TRACE catch-up dialog surface {surface.ActualWidth:0.#}x{surface.ActualHeight:0.#}");
        Check(surface.ActualWidth is > 560 and < 578 && surface.ActualHeight is > 600 and < 642, $"The dialog is {size}.");
        await MediaParityNativeFixture.CaptureAsync(surface, "catch-up-preparing.png");

        wire.SeriesReady = true;
        try { await Until(() => Shows(dialog, "Episode 1: Arrival") && Shows(dialog, "Episode 3, up to 12:00"), "The ready recap was not followed."); }
        catch (InvalidOperationException) { throw new InvalidOperationException("The ready recap was not followed. " + Diagnose(scope, page, dialog)); }
        await Until(() => Shows(dialog, "Episode 2"), "The earlier episodes were not read.");
        await Task.Delay(300);
        Check((surface.ActualWidth, surface.ActualHeight) == size, "The dialog changed size as the recap arrived.");
        Check(Shows(dialog, "AI summary of subtitles.") && Shows(dialog, "Resume S02E03"), "The footer is incomplete.");
        await MediaParityNativeFixture.CaptureAsync(surface, "catch-up-series.png");

        var firstStop = ById(dialog, "catch-up-stop-ep-1");
        Invoke((Button)firstStop);
        await Until(() => Shows(dialog, "The crew reach the station and find it empty."), "The episode did not open.");
        Toggle(dialog, "stop:ep-1", 0);
        Toggle(dialog, "current", 1);
        await Until(() => Shows(dialog, "Nobody has been here for weeks.") && Shows(dialog, "4:10"), "The cited line is not shown.");
        await Task.Delay(300);
        await MediaParityNativeFixture.CaptureAsync(surface, "catch-up-episode-open.png");
        Check(ReferenceEquals(ById(dialog, "catch-up-stop-ep-1"), firstStop), "An unchanged stop was rebuilt.");
        Program.Log("PASS: series dialog keeps its size from writing to ready, lists episodes oldest first and opens an episode with its subtitle line.");
        await CloseAsync(page, dialog);
        await scope.LeaveAsync();
    }

    // The wait holds the recap's place, then the recap arrives: the same dialog with animations on and off.
    private static async Task ArrivalAsync(Scope scope, bool animations)
    {
        var motion = typeof(SiloPlayer.App).Assembly.GetType("SiloPlayer.Helpers.SystemMotion", true)!;
        const BindingFlags hidden = BindingFlags.Static | BindingFlags.NonPublic;
        Check((bool)motion.GetField("s_followsChanges", hidden)!.GetValue(null)!, "The animation setting cannot be set for the check.");
        var setting = motion.GetField("s_animationsEnabled", hidden)!;
        var saved = setting.GetValue(null);
        setting.SetValue(null, animations);
        var tag = animations ? "motion" : "still";
        try
        {
            // The capability a title page already read is what keeps the line's place on the next one.
            await TitleRecapApi.For(scope.Api).GetCapabilityAsync(scope.Api.CaptureContext());
            var page = scope.Open("series-cu");
            var line = (Button)page.FindName("CatchUpLine");
            await Until(() => line.Visibility == Visibility.Visible && line.Opacity == 1, "The series page has no offer line.");
            await NoDialogAsync(page);
            var trail = new List<string>();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            void Follow(object? sender, Microsoft.UI.Xaml.Input.FocusManagerGotFocusEventArgs args)
            {
                var held = args.NewFocusedElement as FrameworkElement;
                trail.Add($"+{clock.ElapsedMilliseconds} {held?.GetType().Name} {(held == null ? "" : AutomationProperties.GetAutomationId(held))} {(held as Control)?.FocusState}");
            }
            Microsoft.UI.Xaml.Input.FocusManager.GotFocus += Follow;
            Invoke(line);
            var dialog = await DialogAsync(page);
            trail.Add($"+{clock.ElapsedMilliseconds} dialog loaded");
            var previously = () => Descendants<FrameworkElement>(dialog).Single(element => element.Name == "CatchUpPreviously");
            var current = () => Arrivals(Descendants<FrameworkElement>(dialog).Single(element => element.Name == "CatchUpCurrent")).Single();
            await Until(() => Flag(previously(), "Waiting") && Flag(current(), "Waiting") && Number(previously(), "WaitOpacity") > .99
                && Number(current(), "WaitOpacity") > .99, "The wait did not show.");
            var bars = Bars(previously());
            Check(bars.Count == 6 && Bars(current()).Count == 2 && bars.All(bar => bar.ActualHeight is > 9.5 and < 10.5),
                $"The placeholder rows are wrong: {bars.Count} and {Bars(current()).Count} bars.");
            Check(bars[0].ActualWidth > bars[1].ActualWidth * 1.5, $"The bars are not uneven: {bars[0].ActualWidth} and {bars[1].ActualWidth}.");
            var first = bars[0].Opacity;
            var moved = false;
            for (var sample = 0; sample < 20 && !moved; sample++) { await Task.Delay(45); moved = Math.Abs(bars[0].Opacity - first) > .02; }
            Check(moved == animations, animations ? "The bars do not pulse." : "The bars pulse with animations off.");
            var status = Descendants<FrameworkElement>(previously()).First(element => element.GetType().Name == "RecapStatusLine");
            Check(Descendants<TextBlock>(status).Single().Foreground is LinearGradientBrush == animations,
                animations ? "No light sweeps the waiting line." : "The waiting line sweeps with animations off.");
            var surface = Surface(dialog);
            var play = (FrameworkElement)ById(dialog, "catch-up-play");
            string Focused()
            {
                var held = Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(dialog.XamlRoot) as FrameworkElement;
                return held == null ? "nothing" : $"{held.GetType().Name} {AutomationProperties.GetAutomationId(held)} {held.Name}";
            }
            try { await Until(() => ReferenceEquals(Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(dialog.XamlRoot), play), "Focus did not start on Play: " + Focused()); }
            catch (InvalidOperationException error)
            {
                var took = ((Control)play).Focus(FocusState.Programmatic);
                await Task.Delay(100);
                throw new InvalidOperationException($"{error.Message}; Play takes focus={took}, then {Focused()}; trail: {string.Join(" | ", trail)}");
            }
            finally { Microsoft.UI.Xaml.Input.FocusManager.GotFocus -= Follow; }
            var frame = (surface.ActualWidth, surface.ActualHeight, Bounds(play, surface));
            var standing = () => Descendants<FrameworkElement>(dialog).Single(element => element.Name == "CatchUpCurrent");
            var from = Bounds(standing(), surface).Y;
            var glided = false;
            await MediaParityNativeFixture.CaptureAsync(surface, $"catch-up-waiting-{tag}.png");

            scope.Wire.SeriesReady = true;
            var stages = new HashSet<string>();
            var partial = false;
            var pictured = false;
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                var arrival = previously();
                stages.Add(Stage(arrival));
                glided |= ((FrameworkElement)standing().Parent).RenderTransform is TranslateTransform { Y: not 0 };
                var stops = Stops(dialog);
                partial |= stops.Any(stop => stop.Opacity is > 0 and < .999);
                if (animations && !pictured && stops.Count > 0 && stops[0].Opacity is > .2 and < .9)
                {
                    pictured = true;
                    await MediaParityNativeFixture.CaptureAsync(surface, "catch-up-arriving.png");
                }
                if (stops.Count >= 2 && Stage(arrival) == "Still" && !Flag(arrival, "Moving") && !Flag(current(), "Moving")) break;
                await Task.Delay(8);
            }
            Check(Stops(dialog).Count >= 2, "The recap did not arrive.");
            if (animations)
                Check(stages.Contains("Leaving") && stages.Contains("Arriving") && partial, "The recap cut in: " + string.Join(',', stages) + " partial=" + partial);
            else
                Check(stages.SetEquals(["Still"]) && !partial, "The recap moved with animations off: " + string.Join(',', stages));
            await Until(() => Shows(dialog, "Episode 2"), "The earlier episodes were not read.");
            await Task.Delay(900);
            Check(Stops(dialog).All(stop => stop.Opacity == 1 && stop.RenderTransform is null or MatrixTransform && stop.IsHitTestVisible)
                && previously().Clip == null && standing().Parent is Grid { RenderTransform: null or MatrixTransform },
                "A row or the standing episode was left out of place.");
            Check((surface.ActualWidth, surface.ActualHeight, Bounds(play, surface)) == frame, "The dialog or Play moved as the recap arrived.");
            var resumed = Bounds((FrameworkElement)standing().Parent, surface).Y;
            Check(Math.Abs(resumed - Bounds(Stops(dialog)[^1], surface).Bottom) < 1 && Math.Abs(Bounds(standing(), surface).Y - from) > 20,
                $"The episode Play resumes does not stand under the arrived recap: {from} then {Bounds(standing(), surface).Y}.");
            Check(glided == animations, animations ? "The episode Play resumes jumped to its place." : "The episode Play resumes glided with animations off.");
            Check(ReferenceEquals(Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(dialog.XamlRoot), play), "Play lost the focus to " + Focused());
            await MediaParityNativeFixture.CaptureAsync(surface, $"catch-up-arrived-{tag}.png");

            // The same text again plays nothing again, and keeps its rows.
            var session = (TitleRecapSession)Field(page, "_titleRecap")!;
            var kept = Stops(dialog);
            var reads = scope.Wire.Count("/api/v2/watch/series-cu/companion?");
            await session.RefreshAsync();
            for (var sample = 0; sample < 10; sample++)
            {
                Check(Stage(previously()) == "Still" && !Flag(previously(), "Moving") && !Flag(current(), "Moving")
                    && Stops(dialog).All(stop => stop.Opacity == 1), "The same text arrived again.");
                await Task.Delay(30);
            }
            Check(scope.Wire.Count("/api/v2/watch/series-cu/companion?") > reads && Stops(dialog).SequenceEqual(kept), "The rows were rebuilt for the same text.");

            // What is ready when the dialog opens just shows.
            await CloseAsync(page, dialog);
            Invoke(line);
            dialog = await DialogAsync(page);
            for (var sample = 0; sample < 10; sample++)
            {
                Check(Stage(previously()) == "Still" && !Flag(previously(), "Moving") && !Flag(previously(), "Waiting")
                    && Stops(dialog).All(stop => stop.Opacity == 1), "A recap that was ready moved as the dialog opened.");
                await Task.Delay(30);
            }
            if (!animations)
            {
                scope.Wire.Translating = true;
                await ((TitleRecapSession)Field(page, "_titleRecap")!).RefreshAsync();
                await Until(() => Shows(dialog, "Translating recap…") && Shows(dialog, "Translated from Spanish") && Shows(dialog, "Show original"),
                    "The two translations are not told apart: " + string.Join('|', Words(dialog)));
                await Task.Delay(300);
                await MediaParityNativeFixture.CaptureAsync(Surface(dialog), "catch-up-two-translations.png");
                scope.Wire.Translating = false;
            }
            await CloseAsync(page, dialog);
            await scope.LeaveAsync();
            Program.Log($"PASS: with animations {(animations ? "on" : "off")}, placeholder rows hold the recap's place, it "
                + (animations ? "arrives row by row" : "swaps in") + " without moving the dialog or Play, and is not replayed.");
        }
        finally { setting.SetValue(null, saved); }
    }

    // Lost subtitles, and events of an earlier point under which the new one is written or has failed.
    private static async Task StatesAsync(Scope scope, Window window, Grid root)
    {
        await TitleRecapApi.For(scope.Api).GetCapabilityAsync(scope.Api.CaptureContext());
        var lost = scope.Open("movie-lost");
        var line = (Button)lost.FindName("CatchUpLine");
        await Until(() => line.Visibility == Visibility.Visible && line.Opacity == 1, "The movie has no offer line.");
        await NoDialogAsync(lost);
        Invoke(line);
        var dialog = await DialogAsync(lost);
        await Until(() => Shows(dialog, "No text subtitles for this video."), "Lost subtitles are not said: " + string.Join('|', Words(dialog)));
        await Task.Delay(500);
        Check(!Shows(dialog, "So far") && !Shows(dialog, "Nothing earlier in this season.") && !Descendants<FrameworkElement>(dialog).Any(element => element.Name == "CatchUpCurrent")
            && Descendants<TextBlock>(dialog).First(text => text.Text == "AI summary of subtitles.").Opacity == 0,
            "Lost subtitles left more than their line: " + string.Join('|', Words(dialog)));
        await MediaParityNativeFixture.CaptureAsync(Surface(dialog), "catch-up-no-subtitles.png");
        scope.Wire.OmitEmptySections = true;
        var lostSession = (TitleRecapSession)Field(lost, "_titleRecap")!;
        await lostSession.RefreshAsync();
        Check(lostSession.Read is { Previously: null, LastSeason: null } && Shows(dialog, "No text subtitles for this video."),
            "Omitting the movie's empty sections removed the lost-subtitles notice.");
        await CloseAsync(lost, dialog);
        await scope.LeaveAsync();
        Program.Log("PASS: a movie that lost its subtitles says so in one line.");

        var standing = scope.Open("movie-standin");
        var offer = (Button)standing.FindName("CatchUpLine");
        await Until(() => offer.Visibility == Visibility.Visible && offer.Opacity == 1, "The movie has no offer line.");
        await NoDialogAsync(standing);
        Invoke(offer);
        dialog = await DialogAsync(standing);
        await Until(() => Shows(dialog, "Writing up to 30:30…"), "Events of an earlier point do not say where the new one stands: " + string.Join('|', Words(dialog)));
        Check(SentenceText(dialog).Contains("The crew sail into the harbour"), "The stored events are not shown.");
        // The light over the words is drawn frame by frame: nothing of it goes on once the dialog is closed.
        var sweeping = Descendants<FrameworkElement>(dialog).Single(element => element.Name == "CatchUpStandIn");
        var motion = (bool)typeof(SiloPlayer.App).Assembly.GetType("SiloPlayer.Helpers.SystemMotion", true)!
            .GetProperty("AnimationsEnabled", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        await Task.Delay(200);
        Check(Running(sweeping) == motion, "The waiting line does not follow the animation setting.");
        await CloseAsync(standing, dialog);
        Check(!Running(sweeping), "A closed dialog still draws its waiting line.");
        Invoke(offer);
        dialog = await DialogAsync(standing);
        await Until(() => Shows(dialog, "Writing up to 30:30…"), "The dialog did not show the point again.");
        await Task.Delay(600);
        await MediaParityNativeFixture.CaptureAsync(Surface(dialog), "catch-up-writing-up-to.png");
        await SizeAsync(window, root, 460, 800);
        await Task.Delay(400);
        await MediaParityNativeFixture.CaptureAsync(Surface(dialog), "catch-up-writing-up-to-narrow.png");
        await SizeAsync(window, root, 1440, 900);
        scope.Wire.StandInFailed = true;
        await ((TitleRecapSession)Field(standing, "_titleRecap")!).RefreshAsync();
        await Until(() => Shows(dialog, "Couldn’t write a recap. Try again later.") && !Shows(dialog, "Writing up to 30:30…"), "A failed point is not said under the earlier events.");
        await CloseAsync(standing, dialog);
        await scope.LeaveAsync();
        Program.Log("PASS: events of an earlier point say where those of the resume point stand, while written and after a failure.");
    }

    private static bool Running(object part)
    {
        var frames = part.GetType().GetField("_frames", Private)!.GetValue(part)!;
        return (bool)frames.GetType().GetProperty("Running", Private)!.GetValue(frames)!;
    }

    private static List<FrameworkElement> Arrivals(DependencyObject root)
        => Descendants<FrameworkElement>(root).Where(element => element.GetType().Name == "RecapArrival").ToList();

    // An arrival's own placeholders are in its first part; a recap inside it has its own.
    private static List<Border> Bars(DependencyObject arrival)
        => Descendants<Border>(VisualTreeHelper.GetChild(arrival, 0)).Where(bar => bar.ActualHeight is > 9.5 and < 10.5 && bar.Child == null && Visible(bar)).ToList();

    private static string Stage(FrameworkElement arrival) => Property(arrival, "Phase").ToString()!;
    private static bool Flag(FrameworkElement arrival, string name) => (bool)Property(arrival, name);
    private static double Number(FrameworkElement arrival, string name) => (double)Property(arrival, name);
    private static object Property(object target, string name) => target.GetType().GetProperty(name, Private)!.GetValue(target)!;

    // The earlier episodes of the timeline, without the one Play resumes.
    private static List<FrameworkElement> Stops(CatchMeUpDialog dialog)
        => Descendants<StackPanel>(dialog).Single(panel => panel.Name == "CatchUpTimeline").Children.OfType<Grid>()
            .Where(stop => !stop.Children.OfType<StackPanel>().Any(panel => panel.Name == "CatchUpCurrent")).Cast<FrameworkElement>().ToList();

    private static async Task RevisitAndPlayAsync(Scope scope)
    {
        var page = scope.Open("series-cu");
        var line = (Button)page.FindName("CatchUpLine");
        await Until(() => line.Visibility == Visibility.Visible && line.Opacity == 1 && Words(line).Contains("Catch up before S02E03"), "A revisit lost the offer line.");
        await NoDialogAsync(page);
        Invoke(line);
        var dialog = await DialogAsync(page);
        var played = scope.Wire.Count("/api/v2/watch/ep-3");
        Invoke((Button)ById(dialog, "catch-up-play"));
        await Until(() => scope.Wire.Count("/api/v2/watch/ep-3") > played && Field(page, "_catchUpDialog") == null, "Play did not start the episode: " + scope.Wire.Table());
        Program.Log("PASS: a revisit shows the line from the last answer, and Play closes the dialog and starts the episode Play resumes.");
        await scope.LeaveAsync();
    }

    private static async Task ClosingRefreshAsync(Scope scope)
    {
        var page = scope.Open("series-cu");
        var line = (Button)page.FindName("CatchUpLine");
        await NoDialogAsync(page);
        await Until(() => line.Visibility == Visibility.Visible && line.Opacity == 1 && line.IsTabStop, "The recap is not actionable.");
        Invoke(line);
        var dialog = await DialogAsync(page);
        var session = (TitleRecapSession)Field(page, "_titleRecap")!;
        var nextBefore = scope.Wire.WatchCount("ep-4");
        dialog.Closing += async (_, args) =>
        {
            var closing = args.GetDeferral();
            try
            {
                scope.Wire.Advanced = true;
                await session.RefreshAsync();
            }
            finally { closing.Complete(); }
        };
        Invoke((Button)ById(dialog, "catch-up-play"));
        await Until(() => Field(page, "_catchUpDialog") == null && session.Read?.Target?.ContentId == "ep-4", "The closing refresh did not advance.");
        await Task.Delay(400);
        Check(scope.Wire.WatchCount("ep-4") == nextBefore, "Dismissal substituted the next episode for the pressed target.");
        scope.Wire.Advanced = false;
        await session.RefreshAsync();
        Invoke(line);
        dialog = await DialogAsync(page);
        var played = scope.Wire.Count("/api/v2/watch/ep-3");
        scope.Wire.Empty = true;
        await session.RefreshAsync();
        Check(!session.Available && Shows(dialog, "Resume S02E03"), "An empty recap lost the valid Play target.");
        Invoke((Button)ById(dialog, "catch-up-play"));
        await Until(() => scope.Wire.Count("/api/v2/watch/ep-3") > played && Field(page, "_catchUpDialog") == null, "Play did not start the episode: " + scope.Wire.Table());
        scope.Wire.Empty = false;
        Program.Log("PASS: dismissal cannot substitute another episode, and empty sections do not disable a valid Play target.");
        await scope.LeaveAsync();
    }

    private static async Task OpeningFocusAsync(ItemDetailPage page)
    {
        var session = (TitleRecapSession)Field(page, "_titleRecap")!;
        var dialog = new CatchMeUpDialog(session, false);
        Button? selected = null;
        // Navigate after Opened but before its low-priority initial focus request.
        dialog.Opened += (_, _) => dialog.DispatcherQueue.TryEnqueue(() =>
        {
            var button = (Button)ById(dialog, "catch-up-original");
            if (button.Focus(FocusState.Keyboard)) selected = button;
        });
        var showing = dialog.OpenAsync(page.XamlRoot);
        try
        {
            await Until(() => selected != null, "The original switch did not take keyboard focus during opening.");
            await Task.Delay(400);
            Check(ReferenceEquals(Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(dialog.XamlRoot), selected),
                "Initial Play focus overrode navigation to the original switch.");
        }
        finally
        {
            dialog.Hide();
            await showing;
            session.Close();
        }
    }

    private static async Task MovieAsync(Scope scope, Window window, Grid root)
    {
        var wire = scope.Wire;
        var page = scope.Open("movie-cu");
        var line = (Button)page.FindName("CatchUpLine");
        await Until(() => line.Opacity == 1 && Words(line).Contains("Recap up to 30:30"), "The movie offer line is missing.");
        await Task.Delay(700);
        await MediaParityNativeFixture.CaptureAsync(root, "catch-up-movie-page.png");
        Check(wire.Count("/api/v2/watch/movie-cu/companion?") == 1, "The selected version was read twice: " + wire.Table());
        await NoDialogAsync(page);
        await OpeningFocusAsync(page);

        var entry = MenuItems(page).Single(item => AutomationProperties.GetAutomationId(item) == "catch-up");
        await NoDialogAsync(page);
        ((IInvokeProvider)new MenuFlyoutItemAutomationPeer(entry)).Invoke();
        var dialog = await DialogAsync(page);
        await Until(() => Shows(dialog, "So far · Up to 30:00") && Shows(dialog, "Translated from Spanish"), "The translated movie recap is not shown.");
        await Task.Delay(500);
        var surface = Surface(dialog);
        Check(surface.ActualHeight < 500, "A movie with a finished recap is not sized to its content: " + surface.ActualHeight);
        Check(wire.Posts.All(body => !body.Contains("at_seconds") && !body.Contains("playback_attempt_id")), "A title page named a position.");
        Toggle(dialog, "current", 0);
        await Task.Delay(300);
        await MediaParityNativeFixture.CaptureAsync(surface, "catch-up-movie.png");

        Invoke((Button)ById(dialog, "catch-up-original"));
        await Until(() => Shows(dialog, "Show translation") && SentenceText(dialog).Contains("La tripulación"), "The original was not shown.");
        await Task.Delay(300);
        await MediaParityNativeFixture.CaptureAsync(surface, "catch-up-movie-original.png");

        await SizeAsync(window, root, 460, 800);
        await Until(() => surface.ActualWidth <= 429, "The dialog did not fit the narrow window: " + surface.ActualWidth);
        await Task.Delay(400);
        await MediaParityNativeFixture.CaptureAsync(surface, "catch-up-narrow.png");
        Invoke((Button)ById(dialog, "catch-up-close"));
        await Until(() => Field(page, "_catchUpDialog") == null, "Close did not close the dialog.");
        await Task.Delay(500);
        await MediaParityNativeFixture.CaptureAsync(root, "catch-up-narrow-page.png");
        await SizeAsync(window, root, 1440, 900);

        // A catalog reload can lose the file still selected by the retained watch detail.
        await Until(() => Field(page, "_watchDetail") != null, "The movie watch detail did not load.");
        var session = (TitleRecapSession)Field(page, "_titleRecap")!;
        var reads = wire.Count("/api/v2/watch/movie-cu/companion?");
        page.ViewModel.Item!.Versions = [new() { FileId = 8, Resolution = "720p" }];
        typeof(ItemDetailPage).GetMethod("UpdateUI", Private)!.Invoke(page, null);
        Check(Field(page, "_selectedVersion") is SiloPlayer.Core.Models.Playback.FileVersion { FileId: 7 }
            && session.Read?.Target?.FileId == "7" && line.IsTabStop, "The repaint lost the watch-selected recap.");
        Check(wire.Count("/api/v2/watch/movie-cu/companion?") == reads, "The repaint requested an intermediate file: " + wire.Table());
        await NoDialogAsync(page);
        Invoke(line);
        dialog = await DialogAsync(page);
        var played = wire.Count("/api/v2/watch/movie-cu?file_id=7");
        Invoke((Button)ById(dialog, "catch-up-play"));
        await Until(() => Field(page, "_catchUpDialog") == null && wire.Count("/api/v2/watch/movie-cu?file_id=7") > played,
            "Play did not start the watch-selected movie file.");
        await scope.LeaveAsync();
        Program.Log("PASS: movie recap is sized to its content, shows its translation and original, and fits a narrow window.");

        var failed = scope.Open("movie-fail");
        var failedLine = (Button)failed.FindName("CatchUpLine");
        await Until(() => failedLine.Opacity == 1, "The second movie has no offer line.");
        await NoDialogAsync(failed);
        Invoke(failedLine);
        var refused = await DialogAsync(failed);
        await Until(() => Shows(refused, "Couldn’t write a recap. Try again later."), "A refused recap does not read as failed.");
        await Task.Delay(500);
        await MediaParityNativeFixture.CaptureAsync(Surface(refused), "catch-up-failed.png");
        await CloseAsync(failed, refused);
        await scope.LeaveAsync();
        Program.Log("PASS: a refused recap says it could not be written.");
    }

    private static async Task PremiereAsync(Scope scope, Grid root)
    {
        var page = scope.Open("ep-premiere");
        await Until(() => MenuItems(page).Any(item => AutomationProperties.GetAutomationId(item) == "catch-up"), "The premiere has no More entry.");
        Check(((Button)page.FindName("CatchUpLine")).Visibility == Visibility.Collapsed, "An unsuggested recap has an offer line.");
        var entry = MenuItems(page).Single(item => AutomationProperties.GetAutomationId(item) == "catch-up");
        await NoDialogAsync(page);
        ((IInvokeProvider)new MenuFlyoutItemAutomationPeer(entry)).Invoke();
        var dialog = await DialogAsync(page);
        await Until(() => Shows(dialog, "This is the first episode of Season 3.") && Shows(dialog, "Season 2") && Shows(dialog, "Last 8 episodes · Show"),
            "The premiere view is incomplete: " + string.Join('|', Words(dialog)));
        Check(Shows(dialog, "Before S03E01 · Homecoming") && Shows(dialog, "Play S03E01"), "The premiere wording is wrong.");
        Check(scope.Wire.Count("open=last_season") == 0, "A closed group read last season.");
        await Task.Delay(500);
        var surface = Surface(dialog);
        await MediaParityNativeFixture.CaptureAsync(surface, "catch-up-premiere.png");
        Invoke((Button)ById(dialog, "catch-up-last-season"));
        await Until(() => Shows(dialog, "The station falls silent after the storm.") && Shows(dialog, "Last 8 episodes · Hide"), "The group did not open.");
        Invoke((Button)ById(dialog, "catch-up-bullet-0"));
        await Until(() => Shows(dialog, "Subtitle line · S02E07 · 1:02:05"), "The row did not open to its line.");
        Check(Shows(dialog, "Episode description"), "A row without a line has no chip.");
        await Task.Delay(400);
        await MediaParityNativeFixture.CaptureAsync(surface, "catch-up-last-season.png");
        await CloseAsync(page, dialog);
        await scope.LeaveAsync();
        Program.Log("PASS: a season premiere offers last season as a closed group and reads it only once opened.");
    }

    private static async Task EpisodePartsAsync(Scope scope)
    {
        var page = scope.Open("ep-premiere");
        await NoDialogAsync(page);
        await Until(() => Field(page, "_titleRecap") is TitleRecapSession { Available: true }, "Missing first part recap.");
        var siblings = (List<Episode>)Field(page, "_siblingEpisodes")!;
        siblings.Add(new Episode
        {
            ContentId = "ep-premiere", SeasonNumber = 3, EpisodeNumber = 1, EpisodeNumberEnd = 2, Title = "Homecoming",
            SpannedEpisodes = [new() { ContentId = "ep-second", EpisodeNumber = 2, Title = "Departure", Overview = "They leave." }],
        });
        typeof(ItemDetailPage).GetMethod("UpdateEpisodeRangePresentation", Private)!.Invoke(page, null);

        async Task<CatchMeUpDialog> OpenPart(int index, string label)
        {
            typeof(ItemDetailPage).GetMethod("SelectEpisodePart", Private)!.Invoke(page, [index]);
            await Until(() => MenuItems(page).Any(item => AutomationProperties.GetAutomationId(item) == "catch-up"), "Missing recap for " + label);
            var entry = MenuItems(page).Single(item => AutomationProperties.GetAutomationId(item) == "catch-up");
            ((IInvokeProvider)new MenuFlyoutItemAutomationPeer(entry)).Invoke();
            var dialog = await DialogAsync(page);
            await Until(() => Shows(dialog, label), "Wrong recap action for the selected tab: " + label);
            return dialog;
        }

        await CloseAsync(page, await OpenPart(1, "Resume S03E02"));
        await CloseAsync(page, await OpenPart(0, "Play S03E01"));
        var second = await OpenPart(1, "Resume S03E02");
        Check(Shows(second, "They leave."), "The second tab did not show its own recap.");
        var before = scope.Wire.WatchCount("ep-second");
        Invoke((Button)ById(second, "catch-up-play"));
        await Until(() => Field(page, "_catchUpDialog") == null && scope.Wire.WatchCount("ep-second") > before,
            "The second part's recap did not start the second episode.");
        await scope.LeaveAsync();
        Program.Log("PASS: the recap follows both tabs of a combined episode and plays the selected part.");
    }

    private static async Task CatalogAndViewerAsync(Scope scope)
    {
        var page = scope.Open("catalog-cu");
        await NoDialogAsync(page);
        await Until(() => scope.Wire.WatchCount("catalog-cu") > 0 && Field(page, "_titleRecap") is TitleRecapSession { Available: true },
            "Missing catalog-only recap.");
        var session = (TitleRecapSession)Field(page, "_titleRecap")!;
        var other = session.Read?.Target?.FileId == "8" ? 9 : 8;
        var versions = (MenuFlyout)page.FindName("VersionFlyout");
        var choice = versions.Items.OfType<MenuFlyoutItem>().Single(item => Equals(item.Tag, other));
        ((IInvokeProvider)new MenuFlyoutItemAutomationPeer(choice)).Invoke();
        await Until(() => session.Read?.Target?.FileId == other.ToString(), "Catalog selection did not change the recap.");
        var entry = MenuItems(page).Single(item => AutomationProperties.GetAutomationId(item) == "catch-up");
        ((IInvokeProvider)new MenuFlyoutItemAutomationPeer(entry)).Invoke();
        var dialog = await DialogAsync(page);
        var locales = LocaleService.Shared;
        var saved = locales.Current.Resolution;
        try
        {
            locales.Apply(locales.Create(AppLocaleResolution.Resolve("de", [], "en-US")));
            await Until(() => Field(page, "_catchUpDialog") is CatchMeUpDialog { IsLoaded: true } current && current != dialog
                && scope.Wire.Count("/catalog-cu/companion?title_page=true&app_language=de&file_id=" + other) > 0,
                "The new language did not reopen the selected file's recap.");
            scope.SwitchProfile();
            await Until(() => Field(page, "_catchUpDialog") == null && Field(page, "_titleRecap") == null
                && !MenuItems(page).Any(item => AutomationProperties.GetAutomationId(item) == "catch-up"),
                "The previous profile's recap was not retired.");
        }
        finally
        {
            await scope.LeaveAsync();
            locales.Apply(locales.Create(saved));
        }
        Program.Log("PASS: catalog-only versions, live language changes and identity loss update the recap.");
    }

    private static async Task OlderServerAsync(Scope scope)
    {
        scope.Wire.Older = true;
        var page = scope.Open("movie-cu");
        var line = (Button)page.FindName("CatchUpLine");
        await Until(() => scope.Wire.Count("/api/v2/capabilities/watch-companion") == 1 && scope.Wire.Count("/api/v2/watch/movie-cu") >= 1,
            "The older server was not asked for the capability.");
        await Task.Delay(1500);
        Check(line.Visibility == Visibility.Collapsed, "A server without recaps shows the offer line.");
        Check(!MenuItems(page).Any(item => AutomationProperties.GetAutomationId(item) == "catch-up"), "A server without recaps offers the More entry.");
        Check(scope.Wire.Count("/companion") == 0, "A server without recaps was asked for one.");
        await scope.LeaveAsync();
        Program.Log("PASS: a server without the capability route shows nothing and is asked for no recap.");
    }

    // ----- Helpers --------------------------------------------------------------------------------------------------

    private static object? Field(object target, string name) => target.GetType().GetField(name, Private)!.GetValue(target);

    // What the page, its session and the server each hold, so a missed update names where it stopped.
    private static string Diagnose(Scope scope, ItemDetailPage page, CatchMeUpDialog dialog)
    {
        var session = Field(page, "_titleRecap") as TitleRecapSession;
        var drawn = "ok";
        try { typeof(CatchMeUpDialog).GetMethod("Render", Private)!.Invoke(dialog, null); }
        catch (TargetInvocationException error) { drawn = error.InnerException?.ToString() ?? "failed"; }
        var held = session == null ? "no session"
            : $"open={session.DialogOpen} so_far={session.Read?.SoFar?.State} previously={session.Read?.Previously?.State} polling={Field(session, "_polling") != null} reading={Field(session, "_reading")} issued={Field(session, "_issued")} applied={Field(session, "_applied")} context={Field(session, "_context")} now={scope.Api.CaptureContext()}";
        return $"dialogHeld={Field(page, "_catchUpDialog") != null} loaded={dialog.IsLoaded}; {held}; render={drawn}\ntexts={string.Join('|', Words(dialog))}\nsentences={SentenceText(dialog)}\nrequests:\n{scope.Wire.Table()}";
    }

    // A page paints its menu and offer line before it is attached; a person can press them only afterwards.
    private static Task NoDialogAsync(ItemDetailPage page) => Until(() => page.IsLoaded && page.XamlRoot != null
        && !VisualTreeHelper.GetOpenPopupsForXamlRoot(page.XamlRoot).Any(popup => popup.Child is ContentDialog), "The page is not ready to open a dialog.");

    private static async Task<CatchMeUpDialog> DialogAsync(ItemDetailPage page)
    {
        try { await Until(() => Field(page, "_catchUpDialog") is CatchMeUpDialog { IsLoaded: true }, "The dialog did not open."); }
        catch (InvalidOperationException)
        {
            var session = Field(page, "_titleRecap") as TitleRecapSession;
            var direct = "not tried";
            if (session != null)
            {
                try
                {
                    var probe = new CatchMeUpDialog(session, false);
                    var showing = probe.OpenAsync(page.XamlRoot);
                    await Task.Delay(500);
                    direct = "opened loaded=" + probe.IsLoaded;
                    probe.Hide();
                }
                catch (Exception error) { direct = error.ToString(); }
            }
            var popups = VisualTreeHelper.GetOpenPopupsForXamlRoot(page.XamlRoot).Select(popup => popup.Child?.GetType().Name);
            var log = Path.Combine(Program.ResultDirectory, "media_detail_errors.txt");
            throw new InvalidOperationException($"The dialog did not open. session={session != null} available={session?.Available} open={session?.DialogOpen} held={Field(page, "_catchUpDialog") != null} popups={string.Join(',', popups)}; direct={direct}; log={(File.Exists(log) ? File.ReadAllText(log) : "none")}");
        }
        return (CatchMeUpDialog)Field(page, "_catchUpDialog")!;
    }

    private static async Task CloseAsync(ItemDetailPage page, CatchMeUpDialog dialog)
    {
        dialog.Hide();
        await Until(() => Field(page, "_catchUpDialog") == null, "The dialog did not close.");
        // WinUI keeps the one dialog slot until its closing transition ends.
        await Task.Delay(400);
    }

    private static Border Surface(CatchMeUpDialog dialog) => Descendants<Border>(dialog).First(border => border.Name == "BackgroundElement");

    private static FrameworkElement ById(DependencyObject root, string id)
        => Descendants<FrameworkElement>(root).First(element => AutomationProperties.GetAutomationId(element) == id);

    private static List<MenuFlyoutItem> MenuItems(ItemDetailPage page)
        => ((MenuFlyout)page.FindName("MoreFlyout")).Items.OfType<MenuFlyoutItem>().ToList();

    private static void Invoke(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button)).Invoke();

    private static void Toggle(CatchMeUpDialog dialog, string key, int sentence)
        => ((Dictionary<string, Action<int>>)Field(dialog, "_sentenceToggles")!)[key](sentence);

    private static List<string> Words(DependencyObject root)
        => Descendants<TextBlock>(root).Where(Visible).Select(text => text.Text).ToList();

    private static string SentenceText(DependencyObject root) => string.Join(' ', Descendants<RichTextBlock>(root)
        .SelectMany(block => block.Blocks.OfType<Paragraph>()).SelectMany(paragraph => paragraph.Inlines)
        .Select(inline => inline switch
        {
            Run run => run.Text,
            Hyperlink link => string.Concat(link.Inlines.OfType<Run>().Select(run => run.Text)),
            _ => "",
        }));

    private static bool Shows(DependencyObject root, string text) => Words(root).Contains(text) || SentenceText(root).Contains(text);

    private static bool Visible(FrameworkElement element)
    {
        for (DependencyObject? node = element; node != null; node = VisualTreeHelper.GetParent(node))
            if (node is UIElement { Visibility: Visibility.Collapsed }) return false;
        return true;
    }

    private static Windows.Foundation.Rect Bounds(FrameworkElement element, UIElement within)
        => element.TransformToVisual(within).TransformBounds(new(0, 0, element.ActualWidth, element.ActualHeight));

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match) yield return match;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            foreach (var child in Descendants<T>(VisualTreeHelper.GetChild(root, index))) yield return child;
    }

    private static async Task Until(Func<bool> ready, string message)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!ready() && DateTime.UtcNow < deadline) await Task.Delay(25);
        Check(ready(), message);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    // ----- The app's services on an in-process server ---------------------------------------------------------------

    private sealed class Scope : IServiceProvider, IAsyncDisposable
    {
        private readonly IServiceProvider _original;
        private readonly Grid _root;
        private readonly HttpClient _http;
        private readonly AuthService _auth;
        private readonly CatalogApi _catalog;
        private readonly SettingsApi _settings;
        private readonly ItemDetailPrefetchCache _cache;
        private readonly PlayerService _player;
        private readonly ToastService _toast = new();
        private readonly Border _toasts;
        private readonly Frame _frame = new();

        internal Wire Wire { get; } = new();
        internal SiloApiClient Api { get; }
        internal void SwitchProfile() => _auth.SelectProfile("other");

        internal Scope(IServiceProvider original, FieldInfo slot, Grid root)
        {
            _original = original; _root = root;
            _http = new HttpClient(Wire);
            Api = new SiloApiClient(_http); Api.SetBaseUrl("https://catch-up.invalid"); Api.SetProfile("me");
            _auth = new AuthService(Api, new AuthApi(Api)); _auth.SelectProfile("me");
            _catalog = new CatalogApi(Api); _settings = new SettingsApi(Api);
            _cache = new ItemDetailPrefetchCache(_catalog, _auth);
            _player = new PlayerService(new PlaybackApi(Api), _catalog, _auth, Api,
                new SettingsService(Path.Combine(Program.ResultDirectory, "catch-up-settings")), _settings);
            var container = new ToastContainer();
            _toasts = new Border { Child = container, IsHitTestVisible = false };
            root.Children.Add(_frame);
            root.Children.Add(_toasts);
            _toast.Register(container, root.DispatcherQueue);
            slot.SetValue(null, this);
        }

        internal ItemDetailPage Open(string id)
        {
            Check(_frame.Navigate(typeof(ItemDetailPage), id), "Opening " + id + " was rejected.");
            return (ItemDetailPage)_frame.Content;
        }

        internal async Task LeaveAsync()
        {
            _frame.Navigate(typeof(Page));
            _frame.BackStack.Clear();
            await Task.Delay(300);
            _toasts.Visibility = Visibility.Collapsed;
        }

        public object? GetService(Type type)
        {
            if (type == typeof(SiloApiClient)) return Api;
            if (type == typeof(AuthService)) return _auth;
            if (type == typeof(ItemDetailViewModel)) return new ItemDetailViewModel(_catalog, _cache);
            if (type == typeof(CatalogApi)) return _catalog;
            if (type == typeof(SettingsApi)) return _settings;
            if (type == typeof(ItemDetailPrefetchCache)) return _cache;
            if (type == typeof(PlayerService)) return _player;
            if (type == typeof(ToastService)) return _toast;
            return _original.GetService(type);
        }

        public async ValueTask DisposeAsync()
        {
            Wire.Hold?.TrySetResult();
            await LeaveAsync();
            _toast.Unregister();
            _root.Children.Remove(_frame);
            _root.Children.Remove(_toasts);
            _player.Dispose();
            _auth.Dispose();
            _http.Dispose();
        }
    }

    private sealed class Wire : HttpMessageHandler
    {
        private readonly object _gate = new();
        private readonly List<string> _requests = [];
        private readonly List<string> _times = [];
        private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
        private readonly List<string> _posts = [];
        internal TaskCompletionSource? Hold;
        internal volatile bool SeriesReady, Older, Advanced, Empty, Translating, StandInFailed, OmitEmptySections;
        private readonly HashSet<string> _asked = [];

        internal List<string> Posts { get { lock (_gate) return [.. _posts]; } }
        internal int Count(string part) { lock (_gate) return _requests.Count(request => request.Contains(part, StringComparison.Ordinal)); }
        internal int WatchCount(string id) { lock (_gate) return _requests.Count(request => request.Split('?')[0] == "/api/v2/watch/" + id); }
        internal string Table() { lock (_gate) return string.Join("\n", _requests.Select((request, index) => _times[index] + " " + request)); }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (uri.Host != "catch-up.invalid") throw new InvalidOperationException("The catch-me-up fixture attempted external network: " + uri);
            var path = uri.AbsolutePath;
            var all = uri.PathAndQuery;
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
            lock (_gate)
            {
                _requests.Add(all);
                _times.Add("+" + _clock.ElapsedMilliseconds + "ms " + request.Method.Method);
                if (path.EndsWith("/companion/recaps", StringComparison.Ordinal))
                {
                    _posts.Add(body);
                    _asked.Add(path.Split('/')[4]);
                }
            }
            if (path.EndsWith("/companion", StringComparison.Ordinal) && Hold is { } hold) await hold.Task.WaitAsync(ct);
            return Answer(path, all);
        }

        private HttpResponseMessage Answer(string path, string all)
        {
            if (path == "/api/v2/capabilities/watch-companion")
                return Older ? Missing() : Json("""{"state":"available","recaps":true,"just_said":true,"text_provider":"set","revision":"1"}""");
            var companion = Regex.Match(path, "^/api/v2/watch/([^/]+)/companion(/earlier|/recaps)?$");
            if (companion.Success)
            {
                var id = companion.Groups[1].Value;
                if (companion.Groups[2].Value == "/recaps")
                    return id == "movie-fail" ? Json("""{"status":409,"title":"Conflict","detail":"off"}""", HttpStatusCode.Conflict)
                        : Json("""{"state":"preparing"}""", HttpStatusCode.Accepted);
                if (companion.Groups[2].Value == "/earlier") return Json(Earlier);
                return Json(id switch
                {
                    "series-cu" => SeriesRecap(),
                    "movie-cu" => MovieRecap(all.Contains("original=true", StringComparison.Ordinal)),
                    "movie-fail" => FailedRecap,
                    "movie-lost" when OmitEmptySections => """{"target":{"content_id":"movie-lost","file_id":"7","resume_seconds":1830},"so_far":{"state":"empty","reason":"no_subtitles"}}""",
                    "movie-lost" => LostRecap(Asked(id)),
                    "movie-standin" => StandInRecap(Asked(id)),
                    "ep-second" => """{"target":{"content_id":"ep-second","file_id":"31","resume_seconds":120},"so_far":{"state":"ready","events":[{"text":"They leave."}]}}""",
                    "catalog-cu" => "{\"target\":{\"content_id\":\"catalog-cu\",\"file_id\":\"" + (all.Contains("file_id=9") ? "9" : "8")
                        + "\"},\"so_far\":{\"state\":\"ready\",\"events\":[{\"text\":\"Ready.\"}]}}",
                    _ => PremiereRecap(all.Contains("open=last_season", StringComparison.Ordinal)),
                });
            }
            // Stop at the file-specific playback request, as for the episode Play checks.
            if (path == "/api/v2/watch/movie-cu" && all.Contains("file_id=7")) return Missing();
            if (path.StartsWith("/api/v2/watch/movie-", StringComparison.Ordinal))
            {
                var id = path["/api/v2/watch/".Length..];
                return Json("{\"content_id\":\"" + id + "\",\"type\":\"movie\",\"title\":\"Fixture\",\"versions\":[{\"file_id\":7,\"resolution\":\"1080p\",\"codec_video\":\"h264\",\"codec_audio\":\"aac\"}]}");
            }
            if (path.StartsWith("/api/v2/watch/", StringComparison.Ordinal)) return Missing();
            if (path.StartsWith("/api/v2/catalog/items/", StringComparison.Ordinal) && path.IndexOf('/', "/api/v2/catalog/items/".Length) < 0)
                return Json(Item(path["/api/v2/catalog/items/".Length..]));
            if (path.StartsWith("/api/v2/catalog/series/", StringComparison.Ordinal) && path.EndsWith("/seasons", StringComparison.Ordinal))
                return Json("""{"items":[{"content_id":"season-cu-2","title":"Season 2","season_number":2,"episode_count":3}]}""");
            if (path.EndsWith("/episodes", StringComparison.Ordinal))
                return Json("""{"items":[{"content_id":"ep-1","title":"Arrival","episode_number":1,"season_number":2},{"content_id":"ep-2","title":"Episode 2","episode_number":2,"season_number":2},{"content_id":"ep-3","title":"The Vault","episode_number":3,"season_number":2}]}""");
            return Json(path.Contains("/settings/", StringComparison.Ordinal) ? """{"settings":[]}""" : """{"items":[]}""");
        }

        private static string Item(string id) => id switch
        {
            "series-cu" => """{"content_id":"series-cu","type":"series","title":"The Long Night","year":2024,"overview":"A station goes quiet and a crew goes to find out why.","user_data":{"watched_count":2},"user_state":{},"play_content_id":"ep-3","play_season_number":2}""",
            "ep-3" => """{"content_id":"ep-3","type":"episode","title":"The Vault","series_title":"The Long Night","season_number":2,"episode_number":3,"overview":"The vault."}""",
            "ep-4" => """{"content_id":"ep-4","type":"episode","title":"The Key","season_number":2,"episode_number":4}""",
            "ep-premiere" => """{"content_id":"ep-premiere","type":"episode","title":"Homecoming","series_title":"The Long Night","season_number":3,"episode_number":1,"overview":"A new season.","user_state":{}}""",
            "ep-second" => """{"content_id":"ep-second","type":"episode","title":"Departure","season_number":3,"episode_number":2}""",
            "catalog-cu" => """{"content_id":"catalog-cu","type":"movie","title":"Versions","versions":[{"file_id":8,"resolution":"1080p"},{"file_id":9,"resolution":"720p"}],"user_state":{}}""",
            _ => "{\"content_id\":\"" + id + "\",\"type\":\"movie\",\"title\":\"Quiet Harbour\",\"year\":2024,\"runtime\":100,\"overview\":\"A crew waits out a storm in a harbour that should not be there.\",\"user_data\":{\"position_seconds\":1830,\"duration_seconds\":6000,\"is_in_progress\":true},\"user_state\":{}}",
        };

        private bool Asked(string id) { lock (_gate) return _asked.Contains(id); }

        private static string Movie(string id, string soFar)
            => "{\"target\":{\"content_id\":\"" + id + "\",\"file_id\":\"7\",\"resume_seconds\":1830,\"catch_up_suggested\":true},"
                + "\"previously\":{\"state\":\"empty\",\"reason\":\"not_an_episode\"},\"last_season\":{\"state\":\"empty\"},\"so_far\":" + soFar + "}";

        private static string LostRecap(bool asked) => Movie("movie-lost", asked ? """{"state":"empty","reason":"no_subtitles"}""" : """{"state":"not_started"}""");

        private string StandInRecap(bool asked) => Movie("movie-standin",
            "{\"state\":\"" + (!asked ? "not_started" : StandInFailed ? "failed" : "preparing")
            + """
            ","up_to_seconds":1500,"events":[{"text":"The crew sail into the harbour as the storm breaks.","line":{"text":"It should not be here.","start_seconds":312}},{"text":"Nobody answers the radio."}]}
            """);

        private string SeriesRecap()
        {
            if (Advanced) return """{"target":{"content_id":"ep-4","file_id":"12"},"so_far":{"state":"ready"}}""";
            const string target = "\"target\":{\"content_id\":\"ep-3\",\"file_id\":\"11\",\"resume_seconds\":754,\"catch_up_suggested\":true},\"last_season\":{\"state\":\"empty\",\"reason\":\"not_a_premiere\"}";
            if (Empty) return "{" + target + "}";
            if (SeriesReady && Translating)
                return "{" + target + """
                    ,"previously":{"state":"ready","language":"es","translation":{"state":"preparing","language":"en"},"bullets":[
                      {"text":"La tripulación llega a la estación.","episode":{"id":"ep-1","season":2,"number":1,"title":"Arrival"}}]},
                     "so_far":{"state":"ready","language":"es","translation":{"state":"ready","language":"en"},"up_to_seconds":720,"events":[{"text":"Mara finds the vault already open."}]}}
                    """;
            if (SeriesReady)
                return "{" + target + """
                    ,"previously":{"state":"ready","bullets":[
                      {"text":"The crew reach the station.","episode":{"id":"ep-1","season":2,"number":1,"title":"Arrival"}},
                      {"text":"A recording warns them not to open the vault, and the captain hides it from everyone else aboard.","episode":{"id":"ep-2","season":2,"number":2,"title":"Episode 2"}}]},
                     "so_far":{"state":"ready","up_to_seconds":720,"events":[
                      {"text":"Mara finds the vault already open."},
                      {"text":"She follows the wet footprints down to the lower deck.","line":{"text":"These are not ours.","start_seconds":600}}]}}
                    """;
            // Before a recap is asked for it is not started; afterwards it is being written.
            var state = Posts.Count == 0 ? "not_started" : "preparing";
            return "{" + target + ",\"previously\":{\"state\":\"" + state + "\"},\"so_far\":{\"state\":\"" + state + "\"}}";
        }

        private static string MovieRecap(bool original)
        {
            const string head = "{\"target\":{\"content_id\":\"movie-cu\",\"file_id\":\"7\",\"resume_seconds\":1830,\"catch_up_suggested\":true},\"previously\":{\"state\":\"empty\",\"reason\":\"not_an_episode\"},\"last_season\":{\"state\":\"empty\"},\"so_far\":{\"state\":\"ready\",\"up_to_seconds\":1800,\"language\":\"es\",";
            return original
                ? head + """
                    "events":[{"text":"La tripulación entra en el puerto durante la tormenta.","line":{"text":"No debería estar aquí.","start_seconds":312}},{"text":"Nadie responde a la radio."}]}}
                    """
                : head + """
                    "translation":{"state":"ready","language":"en"},"events":[{"text":"The crew sail into the harbour as the storm breaks.","line":{"text":"It should not be here.","start_seconds":312}},{"text":"Nobody answers the radio, and the lights on the quay go out one by one."}]}}
                    """;
        }

        private const string FailedRecap = """{"target":{"content_id":"movie-fail","file_id":"7","resume_seconds":1830,"catch_up_suggested":true},"previously":{"state":"empty"},"last_season":{"state":"empty"},"so_far":{"state":"not_started"}}""";

        private static string PremiereRecap(bool opened)
        {
            const string head = "{\"target\":{\"content_id\":\"ep-premiere\",\"file_id\":\"31\",\"resume_seconds\":0,\"catch_up_suggested\":false},\"previously\":{\"state\":\"empty\",\"reason\":\"nothing_earlier\"},\"last_season\":{\"state\":\"ready\",\"range\":{\"season\":2,\"first_episode\":1,\"last_episode\":8}";
            return opened
                ? head + """
                    ,"bullets":[
                     {"text":"The station falls silent after the storm.","episode":{"id":"p7","season":2,"number":7},"line":{"text":"Is anyone still out there?","start_seconds":3725}},
                     {"text":"Mara takes command and turns the ship back towards home.","episode":{"id":"p8","season":2,"number":8}}]}}
                    """
                : head + "}}";
        }

        private const string Earlier = """
            {"items":[
             {"episode":{"id":"ep-2","season":2,"number":2,"title":"Episode 2"},"synopsis":"A warning is found."},
             {"episode":{"id":"ep-1","season":2,"number":1,"title":"Arrival"},"events":[
               {"text":"The crew reach the station and find it empty.","line":{"text":"Nobody has been here for weeks.","start_seconds":250}},
               {"text":"Mara restarts the generator."}]}]}
            """;

        private static HttpResponseMessage Missing() => Json("""{"status":404,"title":"Not Found","detail":"not found"}""", HttpStatusCode.NotFound);

        private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK)
            => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
