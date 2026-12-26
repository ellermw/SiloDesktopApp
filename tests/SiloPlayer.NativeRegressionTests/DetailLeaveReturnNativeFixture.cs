using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;

/// <summary>
/// Leaving a title's detail page while it loads, coming back, and closing or replaying its trailer, executed on the real
/// <see cref="ItemDetailPage"/> inside a real <see cref="Frame"/> with its real view model and the real
/// <see cref="ItemDetailPrefetchCache"/>, against a synthetic server that records every request and can hold chosen
/// responses open. The server is in-process (an HttpMessageHandler under the app's own HttpClient), so "aborted" means the
/// request's cancellation token fired before the answer was produced, which is exactly what the app's HttpClient hands a server.
/// Selector: detail-leave-return. Each case logs its own PASS line; a broken case logs FAIL with the request table and the
/// other cases still run.
/// </summary>
internal static class DetailLeaveReturnNativeFixture
{
    private const string TrailerKey = "aqz-KE-bpKQ";
    private static readonly FieldInfo ServicesField = typeof(SiloPlayer.App).GetField("_services", BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly List<string> Unhandled = [];
    private static Wire? _lastWire;

    internal static async Task RunAsync(StackPanel parent)
    {
        var original = (IServiceProvider)ServicesField.GetValue(null)!;
        var previousFolder = Environment.GetEnvironmentVariable(TrailerEmbedPolicy.DataDirectoryVariable);
        Environment.SetEnvironmentVariable(TrailerEmbedPolicy.DataDirectoryVariable, Path.Combine(Program.ResultDirectory, "detail-leave-webview"));
        Microsoft.UI.Xaml.UnhandledExceptionEventHandler hook = (_, e) => { lock (Unhandled) Unhandled.Add(e.Exception.ToString()); };
        Application.Current.UnhandledException += hook;
        var failures = new List<string>();
        try
        {
            await CaseAsync("1 leave during the detail read", failures, () => LeaveDuringDetailAsync(parent, original));
            await CaseAsync("2a leave during companion reads", failures, () => LeaveDuringCompanionsAsync(parent, original));
            await CaseAsync("2b leave during the first season's episodes", failures, () => LeaveDuringEpisodesAsync(parent, original));
            await CaseAsync("3a shared read joined by a still-wanted prefetch is kept", failures, () => SharedReadKeptAsync(parent, original));
            await CaseAsync("3b adopted speculative read whose only consumer left is aborted", failures, () => AdoptedReadAbortedAsync(parent, original));
            await CaseAsync("4 trailer closes on leaving and plays again after Back", failures, () => TrailerClosedOnLeaveAsync(parent, original));
            await CaseAsync("5 close while the trailer is starting", failures, () => CloseWhileStartingAsync(parent, original));
            await CaseAsync("6 Close twice and with no trailer ever played", failures, () => CloseTwiceAsync(parent, original));
            // Last, and on a page of its own, so it cannot change the timing the trailer cases above depend on.
            await CaseAsync("7 trailer card shows the whole picture of a letterboxed thumbnail", failures, () => TrailerArtworkCentredAsync(parent, original));
        }
        finally
        {
            Application.Current.UnhandledException -= hook;
            Environment.SetEnvironmentVariable(TrailerEmbedPolicy.DataDirectoryVariable, previousFolder);
            ServicesField.SetValue(null, original);
        }
        if (failures.Count > 0) throw new InvalidOperationException($"{failures.Count} detail leave/return case(s) failed:\n" + string.Join("\n", failures));
        Program.Log("PASS: DETAIL_LEAVE_RETURN_COMPLETED all detail leave/return cases passed.");
    }

    private static async Task CaseAsync(string name, List<string> failures, Func<Task<string>> run)
    {
        int unhandledBefore; lock (Unhandled) unhandledBefore = Unhandled.Count;
        _lastWire = null;
        try
        {
            var seen = await run();
            lock (Unhandled)
                Check(Unhandled.Count == unhandledBefore, "An exception reached the dispatcher during this case: " + string.Join("\n", Unhandled.Skip(unhandledBefore)));
            Program.Log($"PASS: case {name}: {seen}");
        }
        catch (Exception ex)
        {
            var message = $"case {name}: {ex.GetType().Name}: {ex.Message}";
            failures.Add(message);
            Program.Log("FAIL: " + message);
            if (_lastWire != null) Program.Log("FAIL: request table for case " + name + ":\n" + _lastWire.Table());
        }
    }

    // ----- Case 1 -----------------------------------------------------------------------------------------------------

    private static async Task<string> LeaveDuringDetailAsync(StackPanel parent, IServiceProvider original)
    {
        await using var scope = new Scope(original, parent);
        const string id = "movie-leave-a";
        scope.Wire.Hold("detail", path => path == DetailPath(id));
        var page = Open(scope.Frame, id);
        var request = await scope.Wire.WaitFor(r => r.Path == DetailPath(id), "The page never asked for the item detail.");
        Check(request.Held && !request.Aborted, "The detail request was not held open as arranged.");
        var leftAt = scope.Wire.Elapsed;
        Leave(scope.Frame);
        await Until(() => request.Aborted, 5, "Leaving the page did not abort the held item-detail request. " + request);
        var abortedAfter = scope.Wire.Elapsed - leftAt;
        await Task.Delay(700);
        var errors = AssertNoError(page, scope, "after leaving during the detail read");

        scope.Wire.Release("detail");
        var reopened = Open(scope.Frame, id);
        await Until(() => TitleShown(reopened, TitleOf(id)), 10, "Opening the same title again after leaving did not show it.");
        var detailReads = scope.Wire.Count(r => r.Path == DetailPath(id));
        Check(detailReads == 2, $"Expected two detail requests (aborted, then answered); saw {detailReads}.");
        Check(request.Aborted && !request.Answered, "The first detail request was reused instead of being aborted: " + request);
        return $"the held detail request #{request.Number} was aborted by the client {abortedAfter} ms after leaving; {errors}; opening the title again made request #{scope.Wire.First(r => r.Path == DetailPath(id) && r != request).Number} and showed '{TitleOf(id)}'.";
    }

    // ----- Case 2 -----------------------------------------------------------------------------------------------------

    private static async Task<string> LeaveDuringCompanionsAsync(StackPanel parent, IServiceProvider original)
    {
        await using var scope = new Scope(original, parent);
        const string id = "series-leave-a";
        scope.Wire.Hold("rating", IsRating);
        scope.Wire.Hold("similar", IsSimilar);
        scope.Wire.Hold("seasons", IsSeasons);
        var page = Open(scope.Frame, id);
        await Until(() => TitleShown(page, TitleOf(id)), 10, "The series detail did not paint.");
        var rating = await scope.Wire.WaitFor(r => IsRating(r.Path), "The rating read never started.");
        var similar = await scope.Wire.WaitFor(r => IsSimilar(r.Path), "The similar read never started.");
        var seasons = await scope.Wire.WaitFor(r => IsSeasons(r.Path), "The seasons read never started.");
        Check(rating.Held && similar.Held && seasons.Held, "The companion reads were not held open as arranged.");
        var startedBefore = scope.Wire.Count(_ => true);
        Leave(scope.Frame);
        var afterLeave = scope.Wire.Count(_ => true);
        await Until(() => rating.Aborted && similar.Aborted && seasons.Aborted, 5,
            "Leaving did not abort every held companion read: rating aborted=" + rating.Aborted + ", similar aborted=" + similar.Aborted + ", seasons aborted=" + seasons.Aborted);
        await Task.Delay(1500);
        var late = scope.Wire.Where(r => r.Number > afterLeave && r.Path.Contains(id, StringComparison.Ordinal)).ToArray();
        Check(late.Length == 0, "A new request for the title started after leaving: " + string.Join("; ", late.Select(r => r.ToString())));
        var vm = page.ViewModel;
        Check(!vm.SimilarLoadFailed && !vm.SeasonsLoadFailed && !vm.EpisodesLoadFailed,
            $"Leaving marked a read as failed: SimilarLoadFailed={vm.SimilarLoadFailed}, SeasonsLoadFailed={vm.SeasonsLoadFailed}, EpisodesLoadFailed={vm.EpisodesLoadFailed}.");
        foreach (var name in new[] { "SimilarLoadError", "SeasonsLoadError", "EpisodesLoadError", "SeasonEpisodesFatalError" })
            Check(((UIElement)page.FindName(name)).Visibility == Visibility.Collapsed, $"{name} is visible on the page that was left.");
        var errors = AssertNoError(page, scope, "after leaving during companion reads");

        foreach (var hold in new[] { "rating", "similar", "seasons" }) scope.Wire.Release(hold);
        var back = await BackAsync(scope.Frame);
        Check(!ReferenceEquals(back, page), "Back returned the same page instance; this case expects a fresh page that loads again.");
        await Until(() => TitleShown(back, TitleOf(id)), 10, "Back did not show the title.");
        await Until(() => back.ViewModel.UserRating == 7 && ((HalfStarRating)back.FindName("StarRatingContainer")).Value == 7, 10,
            $"Back did not show the rating (view model {back.ViewModel.UserRating}).");
        await Until(() => back.ViewModel.SimilarItems.Count == 1 && ((Panel)back.FindName("SimilarPanel")).Children.Count >= 1
            && ((UIElement)back.FindName("SimilarSection")).Visibility == Visibility.Visible, 10,
            $"Back did not show the similar row (items {back.ViewModel.SimilarItems.Count}).");
        await Until(() => back.ViewModel.Seasons.Count == 1 && !back.ViewModel.SeasonsLoadFailed, 10, $"Back did not load the seasons (count {back.ViewModel.Seasons.Count}).");
        await Until(() => SingleSeriesEpisodeShown(back), 10, "Back did not realize the episode in the shared series rail.");
        return $"after leaving, rating #{rating.Number}, similar #{similar.Number} and seasons #{seasons.Number} were all aborted by the client, nothing was marked failed, {errors}, and no request for the title started in the next 1500 ms ({startedBefore} requests before leaving, {afterLeave} after); Back showed rating 3.5 stars, {back.ViewModel.SimilarItems.Count} similar, {back.ViewModel.Seasons.Count} season and one episode.";
    }

    private static async Task<string> LeaveDuringEpisodesAsync(StackPanel parent, IServiceProvider original)
    {
        await using var scope = new Scope(original, parent);
        const string id = "series-leave-a";
        scope.Wire.Hold("episodes", IsEpisodes);
        var page = Open(scope.Frame, id);
        await Until(() => TitleShown(page, TitleOf(id)), 10, "The series detail did not paint.");
        var seasons = await scope.Wire.WaitFor(r => IsSeasons(r.Path), "The seasons read never started.");
        await Until(() => seasons.Answered, 10, "The seasons read was not answered.");
        var episodes = await scope.Wire.WaitFor(r => IsEpisodes(r.Path), "The first season's episodes read never started after the seasons answer.");
        Check(episodes.Held, "The episodes read was not held open as arranged.");
        await Until(() => page.IsLoaded && ((UIElement)page.FindName("DetailErrorPanel")).Visibility == Visibility.Collapsed,
            10, "The held episode read did not leave the attached series page in a clean loading state.");
        Leave(scope.Frame);
        var afterLeave = scope.Wire.Count(_ => true);
        await Until(() => episodes.Aborted, 5, "Leaving did not abort the held episodes read. " + episodes);
        await Task.Delay(1500);
        var late = scope.Wire.Where(r => r.Number > afterLeave && (IsEpisodes(r.Path) || r.Path.Contains(id, StringComparison.Ordinal))).ToArray();
        Check(late.Length == 0, "A new request for the title started after leaving: " + string.Join("; ", late.Select(r => r.ToString())));
        Check(!page.ViewModel.EpisodesLoadFailed && !page.ViewModel.SeasonsLoadFailed, $"Leaving marked a read as failed: EpisodesLoadFailed={page.ViewModel.EpisodesLoadFailed}, SeasonsLoadFailed={page.ViewModel.SeasonsLoadFailed}.");
        Check(((UIElement)page.FindName("EpisodesLoadError")).Visibility == Visibility.Collapsed, "EpisodesLoadError is visible on the page that was left.");
        var errors = AssertNoError(page, scope, "after leaving during the episodes read");

        scope.Wire.Release("episodes");
        var back = await BackAsync(scope.Frame);
        await Until(() => back.ViewModel.Seasons.Count == 1 && SingleSeriesEpisodeShown(back), 10,
            $"Back did not load the shared episode rail (seasons {back.ViewModel.Seasons.Count}).");
        return $"with the seasons answered, the first season's episodes read #{episodes.Number} was aborted by the client on leaving, nothing was marked failed, {errors}, no new request for the title or its episodes in 1500 ms; Back loaded one episode.";
    }

    private static bool SingleSeriesEpisodeShown(ItemDetailPage page)
        => typeof(ItemDetailPage).GetField("_seriesRepeater", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(page) is ItemsRepeater
            { ItemsSource: Array { Length: 1 }, Visibility: Visibility.Visible } rail
            && rail.TryGetElement(0) is SlicedContent cell
            && cell.Children.OfType<Grid>().Any(card => card.IsLoaded);

    // ----- Case 3 -----------------------------------------------------------------------------------------------------

    private static async Task<string> SharedReadKeptAsync(StackPanel parent, IServiceProvider original)
    {
        await using var scope = new Scope(original, parent);
        const string id = "movie-leave-b";
        scope.Wire.Hold("detail", path => path == DetailPath(id));
        // The page's foreground read starts first; a card's hover prefetch then joins it.
        var page = Open(scope.Frame, id);
        var request = await scope.Wire.WaitFor(r => r.Path == DetailPath(id), "The page never asked for the item detail.");
        scope.Cache.Prefetch(id);
        Leave(scope.Frame);
        await Task.Delay(1000);
        Check(!request.Aborted && !request.Answered, "The foreground read a prefetch had joined was aborted when the page left. " + request);
        Check(scope.Wire.Count(r => r.Path == DetailPath(id)) == 1, "Leaving started another detail request.");
        scope.Wire.Release("detail");
        await Until(() => request.Answered, 5, "The kept read was never answered. " + request);
        Check(!request.Aborted, "The kept read was aborted after all. " + request);

        var reopened = Open(scope.Frame, id);
        await Until(() => TitleShown(reopened, TitleOf(id)), 10, "Opening the title again did not show it.");
        var reads = scope.Wire.Count(r => r.Path == DetailPath(id));
        Check(reads == 1, $"Opening the title again asked the server again ({reads} detail requests); the kept read should have been reused.");
        var counters = scope.Cache.Counters;
        return $"a page read joined by a hover prefetch stayed alive while the page was left for 1000 ms (request #{request.Number} not aborted), answered when released, and opening the title again showed it from that one read ({reads} detail request; cache: foregroundStarted={counters.ForegroundStarted}, foregroundReused={counters.ForegroundReused}).";
    }

    private static async Task<string> AdoptedReadAbortedAsync(StackPanel parent, IServiceProvider original)
    {
        await using var scope = new Scope(original, parent);
        const string id = "movie-leave-c";
        scope.Wire.Hold("detail", path => path == DetailPath(id));
        // Card intent first: a speculative read nobody has adopted yet.
        scope.Cache.Prefetch(id);
        var request = await scope.Wire.WaitFor(r => r.Path == DetailPath(id), "The speculative prefetch never reached the server.");
        var page = Open(scope.Frame, id);
        await Until(() => scope.Cache.Counters.SpeculativeAdopted == 1, 5, "The page did not adopt the speculative read; counters " + scope.Cache.Counters);
        Check(scope.Wire.Count(r => r.Path == DetailPath(id)) == 1, "Adopting started a second detail request.");
        Leave(scope.Frame);
        await Until(() => request.Aborted, 5, "The adopted read was not aborted after its only consumer left. " + request);

        scope.Wire.Release("detail");
        var reopened = Open(scope.Frame, id);
        await Until(() => TitleShown(reopened, TitleOf(id)), 10, "Opening the title again did not show it.");
        var reads = scope.Wire.Count(r => r.Path == DetailPath(id));
        Check(reads == 2, $"Expected the aborted read and one new read; saw {reads} detail requests.");
        return $"the prefetch's request #{request.Number} was adopted by the page (SpeculativeAdopted=1), aborted by the client when the page left, and opening the title again made a new request that showed '{TitleOf(id)}' ({reads} detail requests in all).";
    }

    // ----- Cases 4 to 6: the trailer ----------------------------------------------------------------------------------

    private static async Task<string> TrailerClosedOnLeaveAsync(StackPanel parent, IServiceProvider original)
    {
        await using var scope = new Scope(original, parent);
        const string id = "movie-leave-d";
        var page = Open(scope.Frame, id);
        var first = await PlayTrailerAsync(page, id);
        var firstCore = first.CoreWebView2;
        Leave(scope.Frame);
        var overlay = (UIElement)page.FindName("TrailerOverlay");
        var host = (Border)page.FindName("TrailerWebViewHost");
        Check(overlay.Visibility == Visibility.Collapsed, "The trailer overlay is still visible on the page that was left.");
        Check(host.Child == null, "The trailer host still holds " + host.Child?.GetType().Name + " after leaving.");
        var closedCore = first.CoreWebView2 == null;

        var back = await BackAsync(scope.Frame);
        var second = await PlayTrailerAsync(back, id);
        Check(!ReferenceEquals(first, second), "Pressing the trailer again reused the closed WebView2.");
        Check(!ReferenceEquals(firstCore, second.CoreWebView2), "The new WebView2 shares the closed one's CoreWebView2.");
        return $"after leaving a playing trailer the overlay was collapsed, the host Border had no child (the old WebView2's CoreWebView2 is null: {closedCore}); after Back, pressing the trailer created a new WebView2 that asked the app's trailer page for the YouTube player with the expected referrer.";
    }

    private static async Task<string> CloseWhileStartingAsync(StackPanel parent, IServiceProvider original)
    {
        await using var scope = new Scope(original, parent);
        const string id = "movie-leave-e";
        var seen = new List<string>();
        var page = Open(scope.Frame, id);
        foreach (var waitForChild in new[] { false, true })
        {
            await Until(() => TitleShown(page, TitleOf(id)) && ((Panel)page.FindName("TrailersPanel")).Children.Count > 0, 10, "The trailer card never appeared.");
            int unhandledBefore; lock (Unhandled) unhandledBefore = Unhandled.Count;
            var host = (Border)page.FindName("TrailerWebViewHost");
            var elapsed = Stopwatch.StartNew();
            PressTrailer(page);
            if (waitForChild && host.Child == null)
            {
                // Resume after the child setter returns, without polling past a warm browser's startup.
                var attached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var token = host.RegisterPropertyChangedCallback(Border.ChildProperty, (_, _) => attached.TrySetResult());
                try { await Task.WhenAny(attached.Task, Task.Delay(TimeSpan.FromSeconds(10))); }
                finally { host.UnregisterPropertyChangedCallback(Border.ChildProperty, token); }
            }
            var child = host.Child;
            var state = child switch
            {
                null => "no child yet",
                WebView2 { CoreWebView2: null } => "a WebView2 whose core was not ready",
                WebView2 => "a ready WebView2",
                _ => child.GetType().Name
            };
            var observed = $"{elapsed.ElapsedMilliseconds} ms after pressing ({state})";
            if (waitForChild)
                Check(child is WebView2 { CoreWebView2: null }, $"Expected an attached WebView2 still awaiting its core; observed {observed}.");
            else
                Check(child is null or WebView2 { CoreWebView2: null }, $"Expected immediate leave during startup; observed {observed}.");
            Leave(scope.Frame);
            // The start settles on its own: give its pending steps time, then look.
            await Task.Delay(2500);
            Check(((UIElement)page.FindName("TrailerOverlay")).Visibility == Visibility.Collapsed, $"Leaving {observed} left the trailer overlay visible.");
            Check(host.Child == null, $"Leaving {observed} left {host.Child?.GetType().Name} in the trailer host after the start settled.");
            lock (Unhandled) Check(Unhandled.Count == unhandledBefore, $"Leaving {observed} raised an exception on the dispatcher: " + string.Join("\n", Unhandled.Skip(unhandledBefore)));
            seen.Add($"leaving {observed} left the overlay collapsed and the host empty after the start settled");

            page = await BackAsync(scope.Frame);
            if (waitForChild)
            {
                await Until(() => TitleShown(page, TitleOf(id)) && ((Panel)page.FindName("TrailersPanel")).Children.Count > 0, 10, "The trailer card never appeared after Back.");
                await PlayTrailerAsync(page, id);
                seen.Add("playing again afterwards worked");
            }
        }
        return string.Join("; ", seen) + "; no exception reached the dispatcher.";
    }

    private static async Task<string> CloseTwiceAsync(StackPanel parent, IServiceProvider original)
    {
        var seen = new List<string>();
        // A player that never played.
        var bareHost = new Border();
        var bare = new TrailerWebPlayer(bareHost);
        bare.Close(); bare.Close();
        Check(bareHost.Child == null, "Close on a player that never played created a child.");
        Check(Field(bare, "_ready") == null && Field(bare, "_viewEnvironment") == null, "Close on a player that never played created a start or an environment.");
        seen.Add("Close twice on a player that never played did nothing");

        await using var scope = new Scope(original, parent);
        const string id = "movie-leave-f";
        // A page where no trailer was ever played.
        var quiet = Open(scope.Frame, id);
        await Until(() => TitleShown(quiet, TitleOf(id)), 10, "The title did not paint.");
        Leave(scope.Frame);
        Check(Field(quiet, "_trailerPlayer") == null, "Leaving a page that never played a trailer created a trailer player.");
        Check(((Border)quiet.FindName("TrailerWebViewHost")).Child == null, "Leaving a page that never played a trailer left a child in the trailer host.");
        seen.Add("leaving a page that never played a trailer created no player and no web view");

        // A page that played, left, and then has its player closed again.
        var played = await BackAsync(scope.Frame);
        await Until(() => TitleShown(played, TitleOf(id)) && ((Panel)played.FindName("TrailersPanel")).Children.Count > 0, 10, "The trailer card never appeared.");
        await PlayTrailerAsync(played, id);
        Leave(scope.Frame);
        var player = (TrailerWebPlayer)Field(played, "_trailerPlayer")!;
        var host = (Border)played.FindName("TrailerWebViewHost");
        Check(host.Child == null, "Leaving did not empty the trailer host.");
        player.Close(); player.Close();
        Check(host.Child == null, "Closing again created a child.");
        Check(Field(player, "_ready") == null && Field(player, "_viewEnvironment") == null, "Closing again left a start or an environment behind.");
        seen.Add("two more Close calls after leaving a played trailer did nothing");
        return string.Join("; ", seen) + "; no exception.";
    }

    // ----- Trailer helpers --------------------------------------------------------------------------------------------

    /// <summary>
    /// The card artwork is YouTube's 4:3 hqdefault with the 16:9 picture letterboxed inside it. It has to fill the 16:9 card
    /// from its centre, so both black bars are cropped evenly; pinned to the top, the upper bar shows and the bottom of the
    /// picture is cut off. The fixture's services load no remote artwork, so the card is given a stand-in of the same shape:
    /// 480x360, black bars of 45 rows above and below, and a green rim on the four edges of the 16:9 picture between them.
    /// A card that shows the whole picture has that green on all four of its edges.
    /// </summary>
    private static async Task<string> TrailerArtworkCentredAsync(StackPanel parent, IServiceProvider original)
    {
        await using var scope = new Scope(original, parent);
        const string id = "movie-leave-g";
        var page = Open(scope.Frame, id);
        await Until(() => TitleShown(page, TitleOf(id)) && ((Panel)page.FindName("TrailersPanel")).Children.Count > 0, 10, "The trailer card never appeared.");
        var card = ((Panel)page.FindName("TrailersPanel")).Children.OfType<Button>().First();
        var frame = (Border)((StackPanel)card.Content).Children[0];
        var image = ((Grid)frame.Child).Children.OfType<Image>().Single();
        Check(image.Stretch == Microsoft.UI.Xaml.Media.Stretch.UniformToFill
              && image.HorizontalAlignment == HorizontalAlignment.Center && image.VerticalAlignment == VerticalAlignment.Center,
            $"The trailer artwork does not fill its card from the centre: {image.Stretch}, {image.HorizontalAlignment}/{image.VerticalAlignment}.");

        const int width = 480, height = 360, bar = 45, rim = 8;
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var at = (y * width + x) * 4;
                pixels[at + 3] = 255;
                if (y < bar || y >= height - bar) continue;
                var onRim = y < bar + rim || y >= height - bar - rim || x < rim || x >= width - rim;
                pixels[at] = onRim ? (byte)0 : (byte)150;        // blue
                pixels[at + 1] = onRim ? (byte)220 : (byte)60;   // green
                pixels[at + 2] = onRim ? (byte)0 : (byte)40;     // red
            }
        var standIn = new Microsoft.UI.Xaml.Media.Imaging.WriteableBitmap(width, height);
        using (var target = System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsStream(standIn.PixelBuffer))
            target.Write(pixels, 0, pixels.Length);
        standIn.Invalidate();
        image.Source = standIn;
        await Until(() => { card.UpdateLayout(); return image.ActualHeight >= 1; }, 5, "The stand-in trailer artwork never took a size.");
        await Task.Delay(150);

        card.UpdateLayout();
        var origin = image.TransformToVisual(frame).TransformPoint(new Windows.Foundation.Point(0, 0));
        double above = -origin.Y, below = image.ActualHeight - frame.ActualHeight - above;
        double before = -origin.X, after = image.ActualWidth - frame.ActualWidth - before;
        var placed = FormattableString.Invariant($"{image.ActualWidth:0.#}x{image.ActualHeight:0.#} artwork in a {frame.ActualWidth:0.#}x{frame.ActualHeight:0.#} card, cropped {above:0.#} above, {below:0.#} below, {before:0.#}/{after:0.#} at the sides");
        Check(above >= -0.5 && below >= -0.5 && before >= -0.5 && after >= -0.5, "The trailer artwork does not cover its card: " + placed);
        Check(Math.Abs(above - below) <= 1 && Math.Abs(before - after) <= 1, "The trailer artwork is not cropped evenly: " + placed);

        var bitmap = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
        await bitmap.RenderAsync(frame);
        var shown = System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.ToArray(await bitmap.GetPixelsAsync());
        int w = bitmap.PixelWidth, h = bitmap.PixelHeight, inset = Math.Max(2, (int)Math.Round(2.0 * w / frame.ActualWidth));
        string Edge(string name, int x, int y)
        {
            var at = (y * w + x) * 4;
            return shown[at + 1] >= 150 && shown[at + 2] <= 90 && shown[at] <= 90 ? "" : $" {name} edge shows B{shown[at]} G{shown[at + 1]} R{shown[at + 2]} instead of the picture's green rim;";
        }
        var edges = Edge("top", w / 2, inset) + Edge("bottom", w / 2, h - 1 - inset) + Edge("leading", inset, h / 2) + Edge("trailing", w - 1 - inset, h / 2);
        var folder = await Windows.Storage.StorageFolder.GetFolderFromPathAsync(Path.GetFullPath(Program.ResultDirectory));
        var file = await folder.CreateFileAsync("trailer-card-artwork.png", Windows.Storage.CreationCollisionOption.ReplaceExisting);
        using var stream = await file.OpenAsync(Windows.Storage.FileAccessMode.ReadWrite);
        var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied,
            (uint)w, (uint)h, 96, 96, shown);
        await encoder.FlushAsync();
        Check(edges.Length == 0, "The trailer card does not show the whole 16:9 picture of a letterboxed thumbnail:" + edges + " " + placed);
        return "the trailer artwork fills its card from the centre and all four edges of the letterboxed picture are shown (" + placed + ")";
    }

    private static void PressTrailer(ItemDetailPage page)
    {
        var card = ((Panel)page.FindName("TrailersPanel")).Children.OfType<Button>().First();
        // What a click on the trailer card runs, called directly so the press and what follows happen in one dispatcher turn.
        typeof(ItemDetailPage).GetMethod("TrailerCard_Click", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(page, [card, new RoutedEventArgs()]);
    }

    /// <summary>Presses the trailer card and waits until the web view asks the app's trailer page for the YouTube player, as the trailer-playback fixture does.</summary>
    private static async Task<WebView2> PlayTrailerAsync(ItemDetailPage page, string id)
    {
        await Until(() => TitleShown(page, TitleOf(id)) && ((Panel)page.FindName("TrailersPanel")).Children.Count > 0, 10, "The trailer card never appeared.");
        string? embedRequest = null, referrer = null;
        var attached = new HashSet<Microsoft.Web.WebView2.Core.CoreWebView2>();
        void Observe(Microsoft.Web.WebView2.Core.CoreWebView2 core)
        {
            if (!attached.Add(core)) return;
            core.AddWebResourceRequestedFilter("https://www.youtube-nocookie.com/*", Microsoft.Web.WebView2.Core.CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (_, e) =>
            {
                if (!e.Request.Uri.StartsWith("https://www.youtube-nocookie.com/embed/", StringComparison.Ordinal)) return;
                embedRequest ??= e.Request.Uri;
                referrer ??= e.Request.Headers.Contains("Referer") ? e.Request.Headers.GetHeader("Referer") : "";
                e.Response = core.Environment.CreateWebResourceResponse(new Windows.Storage.Streams.InMemoryRandomAccessStream(), 200, "OK", "Content-Type: text/html");
            };
        }
        var host = (Border)page.FindName("TrailerWebViewHost");
        PressTrailer(page);
        Check(((UIElement)page.FindName("TrailerOverlay")).Visibility == Visibility.Visible, "Pressing the trailer card did not show the trailer overlay.");
        WebView2? web = null;
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            if (((UIElement)page.FindName("TrailerOverlay")).Visibility != Visibility.Visible && host.Child == null)
                throw new InvalidOperationException("The trailer overlay closed and no web view started: WebView2 failed to start in this environment and the page fell back to the external browser.");
            if (host.Child is WebView2 view)
            {
                web = view;
                if (view.CoreWebView2 != null) { Observe(view.CoreWebView2); break; }
            }
            await Task.Delay(5);
        }
        Check(web?.CoreWebView2 != null, "The trailer web view did not start within 30 s.");
        var core = web!.CoreWebView2;
        await Until(() => embedRequest != null, 20, "The trailer page never asked for the YouTube player.");
        Check(core.Source == TrailerEmbedPolicy.PageUrl(TrailerKey), "The trailer page is not the document in the web view: " + core.Source);
        Check(embedRequest == TrailerEmbedPolicy.EmbedUrl(TrailerKey), "The trailer page asked for another player address: " + embedRequest);
        Check(referrer == $"https://{TrailerEmbedPolicy.PageHost}/", $"The YouTube player request named '{referrer}' as its embedding page.");
        return web;
    }

    private static object? Field(object target, string name)
        => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target);

    // ----- Page helpers -----------------------------------------------------------------------------------------------

    private static ItemDetailPage Open(Frame frame, string id)
    {
        Check(frame.Navigate(typeof(ItemDetailPage), id), "Opening the detail page was rejected.");
        return (ItemDetailPage)frame.Content;
    }

    private static void Leave(Frame frame) => Check(frame.Navigate(typeof(Page)), "Leaving the detail page was rejected.");

    private static async Task<ItemDetailPage> BackAsync(Frame frame)
    {
        Check(frame.CanGoBack, "There is no page to go back to.");
        frame.GoBack();
        await Until(() => frame.Content is ItemDetailPage, 5, "Back did not return to the detail page.");
        return (ItemDetailPage)frame.Content;
    }

    private static bool TitleShown(ItemDetailPage page, string title) => ((TextBlock)page.FindName("TitleText")).Text == title;

    /// <summary>Checks that nothing on the page, its view model or the toast area reports a failure; returns what was seen.</summary>
    private static string AssertNoError(ItemDetailPage page, Scope scope, string when)
    {
        var vm = page.ViewModel;
        Check(string.IsNullOrEmpty(vm.ErrorMessage), $"The view model shows error text {when}: '{vm.ErrorMessage}'.");
        Check(vm.FailureKind == DetailFailureKind.None, $"The view model has failure kind {vm.FailureKind} {when}.");
        Check(string.IsNullOrEmpty(vm.RemoteStateErrorMessage), $"The view model shows a refresh error {when}: '{vm.RemoteStateErrorMessage}'.");
        Check(((UIElement)page.FindName("DetailErrorPanel")).Visibility == Visibility.Collapsed, $"The page's error panel is visible {when}.");
        var toasts = scope.ToastCount;
        Check(toasts <= 0, $"{toasts} toast(s) were shown {when}.");
        return $"no error text, failure kind or toast {when} (IsLoading={vm.IsLoading})";
    }

    private static string DetailPath(string id) => "/api/v2/catalog/items/" + id;
    private static bool IsRating(string path) => path.Contains("/api/v2/ratings/", StringComparison.Ordinal);
    private static bool IsSimilar(string path) => path.Contains("/api/v2/recommendations/similar/", StringComparison.Ordinal);
    private static bool IsSeasons(string path) => path.StartsWith("/api/v2/catalog/series/", StringComparison.Ordinal) && path.EndsWith("/seasons", StringComparison.Ordinal);
    private static bool IsEpisodes(string path) => path.EndsWith("/episodes", StringComparison.Ordinal);
    private static string TitleOf(string id) => "Leave " + id;

    private static async Task Until(Func<bool> ready, double seconds, string message)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!ready() && DateTime.UtcNow < deadline) await Task.Delay(25);
        Check(ready(), message);
    }

    private static void Check(bool condition, string message)
    { if (!condition) throw new InvalidOperationException(message); }

    // ----- The synthetic server and the app's services ----------------------------------------------------------------

    private sealed class Request(int number, string path, string query, long startedMs)
    {
        internal int Number { get; } = number;
        internal string Path { get; } = path;
        internal string Query { get; } = query;
        internal long StartedMs { get; } = startedMs;
        internal volatile bool Held, Aborted, Answered;
        public override string ToString() => $"#{Number} +{StartedMs}ms {Path}{Query} held={Held} aborted={Aborted} answered={Answered}";
    }

    private sealed class Wire : HttpMessageHandler
    {
        private sealed class HoldGate(string name, Func<string, bool> match)
        {
            internal string Name { get; } = name;
            internal Func<string, bool> Match { get; } = match;
            internal TaskCompletionSource Open { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private readonly object _gate = new();
        private readonly List<Request> _requests = [];
        private readonly List<HoldGate> _holds = [];
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        internal long Elapsed => _clock.ElapsedMilliseconds;

        internal void Hold(string name, Func<string, bool> match) { lock (_gate) _holds.Add(new(name, match)); }

        internal void Release(string name)
        {
            HoldGate[] open;
            lock (_gate) { open = _holds.Where(h => h.Name == name).ToArray(); _holds.RemoveAll(h => h.Name == name); }
            foreach (var hold in open) hold.Open.TrySetResult();
        }

        internal void ReleaseAll()
        {
            lock (_gate) { foreach (var hold in _holds) hold.Open.TrySetResult(); _holds.Clear(); }
        }

        internal Request[] Snapshot() { lock (_gate) return [.. _requests]; }
        internal int Count(Func<Request, bool> where) => Snapshot().Count(where);
        internal IEnumerable<Request> Where(Func<Request, bool> where) => Snapshot().Where(where);
        internal Request First(Func<Request, bool> where) => Snapshot().First(where);

        internal async Task<Request> WaitFor(Func<Request, bool> where, string message)
        {
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                var found = Snapshot().FirstOrDefault(where);
                if (found != null) return found;
                await Task.Delay(20);
            }
            throw new InvalidOperationException(message);
        }

        internal string Table() => string.Join("\n", Snapshot().Select(r => "  " + r));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (uri.Host != "detail-leave.invalid") throw new InvalidOperationException("The detail leave fixture attempted external network: " + uri);
            var path = uri.AbsolutePath;
            Request record; HoldGate? hold;
            lock (_gate)
            {
                record = new Request(_requests.Count + 1, path, uri.Query, _clock.ElapsedMilliseconds);
                _requests.Add(record);
                hold = _holds.FirstOrDefault(h => h.Match(path));
            }
            try
            {
                if (hold != null)
                {
                    record.Held = true;
                    await hold.Open.Task.WaitAsync(ct);
                }
                ct.ThrowIfCancellationRequested();
                var response = Answer(path);
                record.Answered = true;
                return response;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                record.Aborted = true;
                throw;
            }
        }

        private static HttpResponseMessage Answer(string path)
        {
            if (path.StartsWith("/api/v2/catalog/items/", StringComparison.Ordinal) && path.IndexOf('/', "/api/v2/catalog/items/".Length) < 0)
            {
                var id = path["/api/v2/catalog/items/".Length..];
                return Json(id.StartsWith("series-", StringComparison.Ordinal) ? SeriesJson(id) : MovieJson(id));
            }
            if (IsRating(path)) return Json("""{"rating":7}""");
            if (IsSimilar(path)) return Json("""{"items":[{"content_id":"movie-similar-1","type":"movie","title":"Similar One"}]}""");
            if (IsSeasons(path)) return Json("""{"items":[{"content_id":"season-leave-a-1","title":"Season 1","season_number":1,"episode_count":1}]}""");
            if (IsEpisodes(path)) return Json("""{"items":[{"content_id":"episode-leave-a-1-1","title":"First episode","episode_number":1,"season_number":1}]}""");
            return Json(path.Contains("/settings/", StringComparison.Ordinal) ? """{"settings":[]}""" : """{"items":[]}""");
        }

        private static string MovieJson(string id) => JsonSerializer.Serialize(new
        {
            content_id = id, type = "movie", title = TitleOf(id), year = 2024, runtime = 100,
            overview = "A synthetic movie for the leave and return fixture.",
            user_state = new { },
            videos = new[] { new { kind = "Trailer", site = "YouTube", site_key = TrailerKey, name = "Official Trailer", is_official = true } },
        });

        private static string SeriesJson(string id) => JsonSerializer.Serialize(new
        {
            content_id = id, type = "series", title = TitleOf(id), year = 2024,
            overview = "A synthetic series for the leave and return fixture.",
            user_state = new { },
        });

        private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    /// <summary>One case's app services (view model, cache and catalog on the recording server) and its own frame.</summary>
    private sealed class Scope : IServiceProvider, IAsyncDisposable
    {
        private readonly IServiceProvider _original;
        private readonly StackPanel _parent;
        private readonly HttpClient _http;
        private readonly SiloApiClient _api;
        private readonly AuthService _auth;
        private readonly CatalogApi _catalog;
        private readonly SettingsApi _settings;
        private readonly Border _toastHost;
        private readonly ToastContainer _toastContainer = new();
        internal Wire Wire { get; } = new();
        internal ToastService Toast { get; } = new();
        internal ItemDetailPrefetchCache Cache { get; }
        internal Frame Frame { get; } = new() { Width = 1280, Height = 720 };

        internal Scope(IServiceProvider original, StackPanel parent)
        {
            _original = original; _parent = parent;
            _http = new HttpClient(Wire);
            _api = new SiloApiClient(_http); _api.SetBaseUrl("https://detail-leave.invalid"); _api.SetProfile("me");
            _auth = new AuthService(_api, new AuthApi(_api)); _auth.SelectProfile("me");
            _catalog = new CatalogApi(_api); _settings = new SettingsApi(_api);
            Cache = new ItemDetailPrefetchCache(_catalog, _auth);
            // Not a child of a Panel, so the toast service does not build its playback host around it.
            _toastHost = new Border { Child = _toastContainer };
            parent.Children.Add(_toastHost);
            Toast.Register(_toastContainer, Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread());
            parent.Children.Add(Frame);
            ServicesField.SetValue(null, this);
            _lastWire = Wire;
        }

        internal int ToastCount
        {
            get
            {
                var stack = _toastContainer.FindName("ToastStack") as Panel
                    ?? typeof(ToastContainer).GetField("ToastStack", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(_toastContainer) as Panel;
                return stack?.Children.Count ?? -1;
            }
        }

        public object? GetService(Type type)
        {
            if (type == typeof(ItemDetailViewModel)) return new ItemDetailViewModel(_catalog, Cache);
            if (type == typeof(CatalogApi)) return _catalog;
            if (type == typeof(SettingsApi)) return _settings;
            if (type == typeof(ItemDetailPrefetchCache)) return Cache;
            if (type == typeof(ToastService)) return Toast;
            return _original.GetService(type);
        }

        public async ValueTask DisposeAsync()
        {
            Wire.ReleaseAll();
            try { Frame.Navigate(typeof(Page)); Frame.BackStack.Clear(); Frame.ForwardStack.Clear(); } catch (Exception) { }
            _parent.Children.Remove(Frame);
            // Drain Loaded/Unloaded and trailer teardown while this scope's services still resolve.
            await Task.Delay(300);
            Toast.Unregister();
            _parent.Children.Remove(_toastHost);
            ServicesField.SetValue(null, _original);
            _auth.Dispose();
            _http.Dispose();
        }
    }
}
