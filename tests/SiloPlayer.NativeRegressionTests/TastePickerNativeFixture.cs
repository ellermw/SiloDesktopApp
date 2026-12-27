using System.Net;
using System.Reflection;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer;
using SiloPlayer.Controls;
using SiloPlayer.Converters;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;
using Windows.Foundation;
using Windows.Graphics.Imaging;

/// <summary>"Pick what you love" as the WebUI draws it (official #6451), through the real page at 1440 and 560.</summary>
internal static class TastePickerNativeFixture
{
    private const string Server = "https://taste-picker-fixture.invalid";

    internal static async Task RunAsync(StackPanel parent)
    {
        var field = typeof(App).GetField("_services", BindingFlags.Static | BindingFlags.NonPublic)!;
        var previous = field.GetValue(null);
        using var wire = new Wire(); using var http = new HttpClient(wire);
        var client = new SiloApiClient(http); client.SetBaseUrl(Server);
        var authApi = new AuthApi(client); using var auth = new AuthService(client, authApi);
        auth.SetTokens("fixture-access", "fixture-refresh", 86400);
        auth.SetCurrentUser(new() { Id = "fixture", Username = "Fixture", Role = "user" });
        auth.SelectProfile("viewer", profile: new() { Id = "viewer", Name = "Viewer", IsPrimary = true });
        using var images = new ImageService(Path.Combine(Program.ResultDirectory, "taste-picker-cache"));
        var api = new RecommendationsApi(client);
        // The navigation service is left without a frame, so a finished save stays on the picker.
        using var services = new ServiceCollection().AddSingleton(client).AddSingleton(http).AddSingleton(images).AddSingleton(auth)
            .AddSingleton(api).AddSingleton(new NavigationService()).AddSingleton(new ToastService()).AddTransient<TasteSeedViewModel>()
            .BuildServiceProvider();
        field.SetValue(null, services);
        var frame = new Frame { Width = 1440, Height = 900, Background = (Brush)Application.Current.Resources["AppBackgroundBrush"] };
        parent.Children.Add(frame);
        try
        {
            await FirstLoadAsync(frame, wire);
            await PicksAndPagingAsync(frame, wire);
            await RoundsAsync(frame, wire, 1440);
            await SaveAsync(frame, wire);
            await RecoveryAsync(frame, wire, api);
            await AdditionRecoveryAsync(frame, wire, api);
            await NarrowAsync(frame, wire, api);
        }
        finally
        {
            wire.Release();
            frame.Content = null;
            parent.Children.Remove(frame);
            await Task.Delay(100);
            field.SetValue(null, previous);
        }
    }

    private static async Task FirstLoadAsync(Frame frame, Wire wire)
    {
        wire.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Open(frame);
        var page = (TasteSeedPage)frame.Content;
        var skeletons = Find<ItemsRepeater>(page, "TasteSkeletonGrid");
        await Until(() => Shown(skeletons) && skeletons.TryGetElement(0) is FrameworkElement { ActualWidth: > 0 }, "the placeholders were not drawn");
        await Settle(frame);
        var header = Find<Border>(page, "TasteHeaderBorder");
        var headerBox = Box(header, page);
        var placeholder = Box((FrameworkElement)skeletons.TryGetElement(0), page);
        var seventh = Box((FrameworkElement)skeletons.TryGetElement(7), page);
        await Capture(frame, "taste-picker-loading-1440.png");

        wire.Release();
        await Until(() => Card(page, 0) is { ActualWidth: > 0 } && Card(page, 7) is { ActualWidth: > 0 }, "the cards were not drawn");
        await Settle(frame);
        Check(Same(headerBox, Box(header, page)), $"the header moved when the cards arrived: {headerBox} and {Box(header, page)}");
        Check(Same(placeholder, Box(Card(page, 0)!, page)) && Same(seventh, Box(Card(page, 7)!, page)),
            $"a card is not where its placeholder was: {placeholder} / {Box(Card(page, 0)!, page)}, {seventh} / {Box(Card(page, 7)!, page)}");
        Check(!Shown(skeletons) && Columns(page, "TasteItemsGrid") == 7 && page.ViewModel.Items.Count == 30, "the wide grid is not seven columns of the first thirty");
        Check(wire.Count("GET /api/v2/recommendations/taste-seed/items?limit=30") == 1, "the first read is not thirty");
        Check(Text(page, "TasteStatusText") == "1 selected — 2 more to continue", "status: " + Text(page, "TasteStatusText"));
        var done = Find<Button>(page, "DoneButton");
        Check(!done.IsEnabled && !Shown(Find<Border>(page, "TasteFooter")) && Equals(Find<Button>(page, "SkipButton").Content, "Skip"),
            "one favorite already allows Done or shows Refine");
        Check(Card(page, 0)!.Card is { IsSelected: true } && AutomationProperties.GetName(Card(page, 0)!) == "Deselect Title 0",
            "an existing favorite is not marked");
        Check(AutomationProperties.GetName(Card(page, 1)!) == "Select Title 1" && Card(page, 1)!.Card!.Meta == "Series · 2001",
            "a card's name or caption is wrong: " + Card(page, 1)!.Card!.Meta);
        await ArtworkAsync(page, 1);
        await Task.Delay(400);
        await Capture(frame, "taste-picker-1440.png");
        Program.Log("PASS: placeholders take the cards' places; seven columns, captions, the existing favorite and the waiting Done.");
    }

    private static async Task PicksAndPagingAsync(Frame frame, Wire wire)
    {
        var page = (TasteSeedPage)frame.Content;
        var first = Box(Card(page, 1)!, page);
        Click(Card(page, 1)!);
        await Until(() => Text(page, "TasteStatusText") == "2 selected — 1 more to continue", "the first pick did not count");
        Click(Card(page, 2)!);
        await Until(() => Shown(Find<Border>(page, "TasteFooter")), "three picks did not offer Refine");
        await Settle(frame);
        Check(Text(page, "TasteStatusText") == "3 selected" && Find<Button>(page, "DoneButton").IsEnabled, "Done is not ready with three picks");
        Check(Same(first, Box(Card(page, 1)!, page)), "a pick moved its card");
        var slots = Find<StackPanel>(page, "TastePickSlots");
        Check(slots.Children.OfType<Button>().Select(AutomationProperties.GetName).SequenceEqual(["Deselect Title 0", "Deselect Title 1", "Deselect Title 2"]),
            "the header does not show the three picks in the order they were made");
        Check(AutomationProperties.GetName(Find<Button>(page, "TasteNextButton")) == "Refine your taste profile", "Refine is not named");
        await Task.Delay(300);
        await Capture(frame, "taste-picker-picked-1440.png");

        // Removing a pick from the header gives its slot back.
        Click(slots.Children.OfType<Button>().Last());
        await Until(() => Text(page, "TasteStatusText") == "2 selected — 1 more to continue" && slots.Children.OfType<Button>().Count() == 2,
            "the header slot did not remove its pick");
        Check(!Shown(Find<Border>(page, "TasteFooter")), "Refine stayed with two picks");
        Click(Card(page, 2)!);
        await Until(() => page.ViewModel.CanSubmit, "the pick could not be made again");

        var shown = page.ViewModel.Items.Select(item => item.ContentId).ToList();
        var scroller = Find<ScrollViewer>(page, "ItemsScrollViewer");
        await Until(() =>
        {
            scroller.ChangeView(null, scroller.ScrollableHeight, null, disableAnimation: true);
            return page.ViewModel.Items.Count == 90 && Shown(Find<TextBlock>(page, "TasteEndText"));
        }, "scrolling did not read the rest of the lineup");
        Check(wire.Count("GET /api/v2/recommendations/taste-seed/items?limit=60&cursor=c1") == 1, "the next read is not sixty by cursor");
        Check(page.ViewModel.Items.Take(30).Select(item => item.ContentId).SequenceEqual(shown), "cards already shown were reordered");
        await Settle(frame);
        await Task.Delay(500);
        await Capture(frame, "taste-picker-end-1440.png");
        scroller.ChangeView(null, 0, null, disableAnimation: true);
        await Settle(frame);
        Program.Log("PASS: picks in click order, header removal, Refine from three, and appended paging with the end note.");
    }

    private static async Task RoundsAsync(Frame frame, Wire wire, int width)
    {
        var page = (TasteSeedPage)frame.Content;
        var next = Find<Button>(page, "TasteNextButton");
        var heading = Find<ContentControl>(page, "TasteRoundHeading");
        var grid = Find<ItemsRepeater>(page, "TasteRoundGrid");
        var back = Find<Button>(page, "TasteBackButton");
        var seen = new HashSet<string>();
        Click(next);
        for (var step = 1; step <= 3; step++)
        {
            var expected = $"Step {step} of 3";
            await Until(() => Shown(grid) && Steps(page) == expected && grid.TryGetElement(0) is FrameworkElement { ActualWidth: > 0 }, "round " + step + " did not open");
            await Settle(frame);
            await Until(() => ReferenceEquals(Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(page.XamlRoot), heading), "the round heading did not take focus");
            Check(page.ViewModel.RoundItems.Count == 12 && page.ViewModel.RoundItems.All(item => seen.Add(item.ContentId)), "a round is not twelve new titles");
            if (step == 1)
            {
                var round = page.ViewModel.Session!.CurrentRound;
                Reconnect(page);
                Check(ReferenceEquals(round, page.ViewModel.Session.CurrentRound) && page.ViewModel.SelectedCount == 3,
                    "transport catch-up lost the open round or picks");
            }
            Check(Columns(page, "TasteRoundGrid") == (width < 640 ? 3 : 6), "round columns");
            Check(Shown(back) && !Shown(Find<ItemsRepeater>(page, "TasteItemsGrid")) && Find<WrapPanel>(page, "TasteRoundGenres").Children.Count > 0,
                "the round lacks Back or its genres");
            var footer = Box(Find<Border>(page, "TasteFooter"), page);
            var last = Box((FrameworkElement)grid.TryGetElement(11), page);
            var scroller = Find<ScrollViewer>(page, "ItemsScrollViewer");
            if (scroller.ScrollableHeight < 1)
                Check(footer.Top >= last.Bottom && footer.Top - last.Bottom < 30, $"the footer does not follow the cards: {last} {footer}");
            else
                Check(Math.Abs(footer.Bottom - page.ActualHeight) < 1, "a tall round does not leave the footer at the bottom");
            var headerDone = Find<Button>(page, "DoneButton");
            var footerDone = Find<Button>(page, "FooterDoneButton");
            Check(step < 3 ? Shown(headerDone) && !Shown(footerDone) && Shown(next) && AutomationProperties.GetName(next) == "Next"
                : !Shown(headerDone) && Shown(footerDone) && !Shown(next), "Done is in the wrong place on step " + step);
            await Task.Delay(500);
            if (step != 2) await Capture(frame, $"taste-picker-round{step}-{width}.png");
            if (step < 3) Click(next);
        }
        Click(back);
        await Until(() => Steps(page) == "Step 2 of 3", "Back did not return to the second round");
        Click(back);
        await Until(() => Steps(page) == "Step 1 of 3", "Back did not return to the first round");
        Click(back);
        await Until(() => !Shown(grid) && Shown(Find<ItemsRepeater>(page, "TasteItemsGrid")), "Back did not return to the grid");
        await Settle(frame);
        Check(page.ViewModel.SelectedCount == 3, "the rounds lost a pick");
        Program.Log($"PASS: three frozen rounds of twelve at {width}, focus on the heading, Done on the last, and Back to the grid.");
    }

    private static async Task SaveAsync(Frame frame, Wire wire)
    {
        var page = (TasteSeedPage)frame.Content;
        await Until(() => Card(page, 0) is { ActualWidth: > 0 }, "the grid did not return");
        // The favorite that was there before is unpicked, and a new title takes its place.
        Click(Card(page, 0)!);
        await Until(() => Text(page, "TasteStatusText") == "2 selected — 1 more to continue", "the favorite was not unpicked");
        Click(Card(page, 3)!);
        await Until(() => Find<Button>(page, "DoneButton").IsEnabled, "Done did not return");
        Click(Find<Button>(page, "DoneButton"));
        await Until(() => wire.Count("DELETE /api/v2/favorites/t0") == 1, "removing a favorite sent nothing");
        Check(wire.Posted.Count == 1 && wire.Posted[0].SequenceEqual(["t1", "t2", "t3"]), "the additions are not the new picks alone");
        Program.Log("PASS: unpicking a favorite sends its DELETE, after one POST of the new picks.");
    }

    private static void Reconnect(TasteSeedPage page)
    {
        var client = App.Services.GetRequiredService<SiloApiClient>();
        Check(client.TryInvalidateAccessContext(client.CaptureContext(), out var context, transportCatchUp: true), "catch-up failed");
        using var refresh = new RealtimeMediaStateRefresh(client, action => action());
        refresh.CatchUp(context);
        Check(page.ViewModel.Session?.CanPreserveOnReconnect == true, "transport catch-up required a picker remount");
    }

    private static ItemDetailPrefetchCache DetailCache()
    {
        var cache = new ItemDetailPrefetchCache((id, _) => Task.FromResult(new MediaItemDetail { ContentId = id }));
        DetailCacheInvalidation.Attach(cache);
        return cache;
    }

    private static async Task RecoveryAsync(Frame frame, Wire wire, RecommendationsApi api)
    {
        // Additions land, the removal's answer is lost.
        var page = await OpenAsync(frame, api);
        wire.FailDelete = true;
        Click(Card(page, 0)!);
        Click(Card(page, 1)!);
        Click(Card(page, 2)!);
        Click(Card(page, 3)!);
        await Until(() => page.ViewModel.CanSubmit && page.ViewModel.SelectedCount == 3, "the picks were not made");
        wire.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Click(Find<Button>(page, "DoneButton"));
        await Until(() => page.ViewModel.IsSaving && wire.Count("DELETE /api/v2/favorites/t0") == 2, "the removal did not start");
        Reconnect(page);
        Check(page.ViewModel.IsSaving, "catch-up dropped the pending save");
        wire.Release();
        var panel = Find<Border>(page, "TasteSavePanel");
        await Until(() => Shown(panel) && Buttons(panel).Contains("Remove from Favorites"), "the lost removal offered no recovery");
        Reconnect(page);
        Check(Shown(panel) && page.ViewModel.Session!.IsLocked("t0"), "catch-up lost recovery state");
        await Settle(frame);
        Check(Buttons(panel).Contains("Refresh") && !Buttons(panel).Contains("Skip"), "the recovery choices are wrong");
        var texts = Texts(panel);
        Check(texts.Contains("Favorites · Status unavailable · 1") && texts.Contains("Title 0") && texts.Contains("Added to favorites · 3"),
            "the panel does not say what happened: " + string.Join(" | ", texts));
        Check(!Find<Button>(page, "DoneButton").IsEnabled && Equals(Find<Button>(page, "SkipButton").Content, "Cancel") && !Card(page, 5)!.IsEnabled,
            "an unsettled save still accepts edits");
        Check(panel.ActualHeight <= page.ActualHeight * .25 + 1, "the panel takes more than a quarter of the page");
        var content = Box(Find<StackPanel>(page, "TasteSaveContent"), page);
        var refresh = Box(Buttons(panel, "Refresh"), page);
        Check(Math.Abs(content.Left - 144) < 1 && Math.Abs(content.Width - 1152) < 1 && refresh.Left > 900,
            $"the panel does not use the page column with its choices at the far side: {content} {refresh}");
        await Task.Delay(400);
        await Capture(frame, "taste-picker-recovery-1440.png");
        frame.Width = 560;
        await Settle(frame);
        await Task.Delay(400);
        await Capture(frame, "taste-picker-recovery-560.png");

        wire.FailDelete = false;
        var cache = DetailCache();
        var stale = await cache.GetAsync("t0", CancellationToken.None);
        Click(Buttons(panel, "Refresh"));
        await Until(() => !Shown(panel), "the membership check did not settle the save");
        Check(wire.Count("GET /api/v2/favorites/t0/membership") == 1 && page.ViewModel.CanSubmit, "membership was not read by ID");
        Check(!ReferenceEquals(stale, await cache.GetAsync("t0", CancellationToken.None)), "confirmed removal left the cached favorite intact");
        frame.Width = 1440;
        await Settle(frame);
        Program.Log("PASS: a lost removal shows the recovery panel, locks the cards, and Refresh settles it by membership.");
    }

    private static async Task AdditionRecoveryAsync(Frame frame, Wire wire, RecommendationsApi api)
    {
        wire.DuplicateFavorite = true;
        var page = await OpenAsync(frame, api);
        wire.DuplicateFavorite = false;
        Check(page.ViewModel.SelectedCount == 1 && Find<StackPanel>(page, "TastePickSlots").Children.OfType<Button>().Count() == 1,
            "a duplicate favorite occupied two header slots");
        Click(Card(page, 1)!);
        Click(Card(page, 2)!);
        await Until(() => page.ViewModel.CanSubmit, "the two additions were not selected");
        wire.FailPost = true;
        Check(!await page.ViewModel.SubmitAsync() && page.ViewModel.Session!.NeedsRefresh, "lost additions offered no recovery");
        wire.FailPost = false;
        var cache = DetailCache();
        var stale = await cache.GetAsync("t1", CancellationToken.None);
        await page.ViewModel.RefreshPendingAsync();
        Check(!ReferenceEquals(stale, await cache.GetAsync("t1", CancellationToken.None)), "confirmed addition left the cached non-favorite intact");
    }

    private static async Task NarrowAsync(Frame frame, Wire wire, RecommendationsApi api)
    {
        frame.Width = 560;
        api.TasteSeedPages.Clear();
        wire.FailItems = true;
        Open(frame);
        var page = (TasteSeedPage)frame.Content;
        var notice = Find<Border>(page, "TasteLoadNotice");
        await Until(() => Shown(notice) && notice.ActualHeight > 0, "a failed read showed no notice");
        await Settle(frame);
        Check(Texts(notice).Contains("Failed to load recommendations.") && !Shown(Find<ItemsRepeater>(page, "TasteSkeletonGrid")), "the notice is wrong");
        await Capture(frame, "taste-picker-failed-560.png");
        wire.FailItems = false;
        Click(Buttons(notice, "Try again"));
        await Until(() => Card(page, 0) is { ActualWidth: > 0 } && !Shown(notice), "Try again did not read the lineup");
        await Settle(frame);
        Check(Columns(page, "TasteItemsGrid") == 3, "the narrow grid is not three columns");
        var heading = Box(Find<StackPanel>(page, "TasteHeading"), page);
        var picks = Box(Find<StackPanel>(page, "TastePickRow"), page);
        var actions = Box(Find<StackPanel>(page, "TasteHeaderActions"), page);
        Check(picks.Top >= heading.Bottom && actions.Top >= heading.Bottom && actions.Left >= picks.Right && actions.Right <= page.ActualWidth - 15,
            $"the narrow header does not put the picks and buttons under the title: {heading} {picks} {actions}");
        Click(Card(page, 1)!);
        Click(Card(page, 2)!);
        await Until(() => Shown(Find<Border>(page, "TasteFooter")), "Refine is missing at 560");
        await Task.Delay(600);
        await Capture(frame, "taste-picker-560.png");
        await RoundsAsync(frame, wire, 560);

        frame.Width = 1440;
        api.TasteSeedPages.Clear();
        wire.Empty = true;
        Open(frame);
        page = (TasteSeedPage)frame.Content;
        var empty = Find<StackPanel>(page, "TasteEmpty");
        await Until(() => Shown(empty), "an empty lineup did not say so");
        await Settle(frame);
        Check(Texts(empty).Contains("No items to show yet") && !Shown(Find<ItemsRepeater>(page, "TasteSkeletonGrid")), "the empty state is wrong");
        var middle = Box(Find<Button>(page, "TasteContinueButton"), page);
        Check(Math.Abs(middle.Left + middle.Width / 2 - page.ActualWidth / 2) < 2, $"the empty state is not centered: {middle}");
        await Capture(frame, "taste-picker-empty-1440.png");
        wire.Empty = false;
        Program.Log("PASS: the failed read retries, the 560 header and three columns, and the empty state.");
    }

    // As the app navigates: a page change swaps in place.
    private static void Open(Frame frame) => frame.Navigate(typeof(TasteSeedPage), false, PageTransitionHelper.ForPageChange());

    // A card shows its poster, the first time and when it is drawn again.
    private static async Task ArtworkAsync(TasteSeedPage page, int index)
    {
        var card = Card(page, index)!;
        var picture = All<Image>(card).First();
        var fallback = All<DefaultArtwork>(card).First();
        for (var attempt = 0; attempt < 150 && Shown(fallback); attempt++) await Task.Delay(20);
        if (!Shown(fallback) && picture.Opacity >= 1) return;
        var again = new UrlToImageSourceConverter().Convert(card.Card!.Item.PosterUrl!, typeof(ImageSource), Math.Ceiling(card.ActualWidth), "") as ImageSource;
        var outcome = UrlToImageSourceConverter.GetLoadOutcome(again);
        throw new InvalidOperationException($"Taste picker: card {index} has no artwork: source={picture.Source != null}, " +
            $"same={ReferenceEquals(again, picture.Source)}, opacity={picture.Opacity}, fallback={fallback.Visibility}, " +
            $"done={outcome?.IsCompleted}, loaded={(outcome?.IsCompletedSuccessfully == true ? outcome.Result.ToString() : "?")}, width={card.ActualWidth}.");
    }

    private static async Task<TasteSeedPage> OpenAsync(Frame frame, RecommendationsApi api)
    {
        api.TasteSeedPages.Clear();
        Open(frame);
        var page = (TasteSeedPage)frame.Content;
        await Until(() => Card(page, 5) is { ActualWidth: > 0 }, "the picker did not load again");
        await Settle(frame);
        await ArtworkAsync(page, 1);
        return page;
    }

    private static TasteSeedCard? Card(TasteSeedPage page, int index)
        => Find<ItemsRepeater>(page, "TasteItemsGrid").TryGetElement(index) as TasteSeedCard;
    private static T Find<T>(FrameworkElement root, string name) where T : class => (T)root.FindName(name);
    private static string Text(TasteSeedPage page, string name) => Find<TextBlock>(page, name).Text;
    private static string Steps(TasteSeedPage page)
        => Find<StackPanel>(page, "TasteRoundSteps").Children.OfType<TextBlock>().FirstOrDefault()?.Text ?? "";
    private static int Columns(TasteSeedPage page, string name)
        => ((UniformGridLayout)Find<ItemsRepeater>(page, name).Layout).MaximumRowsOrColumns;
    private static bool Shown(FrameworkElement element) => element.Visibility == Visibility.Visible;
    private static Rect Box(FrameworkElement element, UIElement root)
        => element.TransformToVisual(root).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
    private static bool Same(Rect a, Rect b)
        => Math.Abs(a.X - b.X) < 1 && Math.Abs(a.Y - b.Y) < 1 && Math.Abs(a.Width - b.Width) < 1 && Math.Abs(a.Height - b.Height) < 1;

    private static IEnumerable<T> All<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match) yield return match;
            foreach (var nested in All<T>(child)) yield return nested;
        }
    }

    private static List<string> Texts(DependencyObject root)
        => All<TextBlock>(root).Where(text => text.ActualHeight > 0).Select(text => text.Text).ToList();
    private static List<string> Buttons(DependencyObject root)
        => All<Button>(root).Select(button => button.Content as string ?? "").ToList();
    private static Button Buttons(DependencyObject root, string content)
        => All<Button>(root).Single(button => Equals(button.Content, content));

    private static void Click(Button button)
        => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();

    private static async Task Settle(FrameworkElement element)
    {
        for (var pass = 0; pass < 3; pass++) { element.UpdateLayout(); await Task.Delay(60); }
    }

    private static Task Capture(FrameworkElement element, string name) => MediaParityNativeFixture.CaptureAsync(element, name);

    private static async Task Until(Func<bool> ready, string failure)
    {
        for (var attempt = 0; attempt < 300; attempt++)
        {
            if (ready()) return;
            await Task.Delay(20);
        }
        throw new InvalidOperationException("Taste picker: " + failure + ".");
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException("Taste picker: " + message);
    }

    private sealed class Wire : HttpMessageHandler
    {
        private static readonly string[] Genres = ["Drama", "Comedy", "Crime", "Science Fiction", "Thriller"];
        internal TaskCompletionSource? Gate;
        internal bool FailDelete, FailPost, FailItems, Empty, DuplicateFavorite;
        internal readonly List<string[]> Posted = [];
        private readonly List<string> _requests = [];

        internal void Release() => Gate?.TrySetResult();
        internal int Count(string request) { lock (_requests) return _requests.Count(held => held == request); }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.PathAndQuery;
            if (path.StartsWith("/art/", StringComparison.Ordinal))
            {
                var art = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(await PosterAsync(int.Parse(path[5..^4]))) };
                art.Content.Headers.ContentType = new("image/png");
                return art;
            }
            var key = request.Method.Method + " " + path;
            lock (_requests) _requests.Add(key);
            if (path.StartsWith("/api/v2/recommendations/taste-seed/items", StringComparison.Ordinal))
            {
                if (FailItems) return new(HttpStatusCode.ServiceUnavailable);
                if (Gate != null) await Gate.Task.WaitAsync(ct);
                if (Empty) return Json(new { items = Array.Empty<object>(), page = new { has_more = false } });
                var later = path.Contains("cursor=c1", StringComparison.Ordinal);
                return Json(new
                {
                    items = Enumerable.Range(later ? 30 : 0, later ? 60 : 30).Select(i => Card(DuplicateFavorite && i == 29 ? 0 : i)).ToArray(),
                    page = new { has_more = !later, next_cursor = later ? null : "c1" },
                });
            }
            if (key == "POST /api/v2/recommendations/taste-seed")
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var ids = body.RootElement.GetProperty("item_ids").EnumerateArray().Select(value => value.GetString()!).ToArray();
                Posted.Add(ids);
                if (FailPost) throw new HttpRequestException("Lost answer");
                return Json(new { added = ids.Length });
            }
            if (request.Method == HttpMethod.Delete)
            {
                if (Gate != null) await Gate.Task.WaitAsync(ct);
                return FailDelete ? throw new HttpRequestException("Lost answer") : new(HttpStatusCode.NoContent);
            }
            if (path == "/api/v2/capabilities/personal-lists") return Json(new { membership_supported = true });
            if (path.EndsWith("/membership", StringComparison.Ordinal))
            {
                var id = path.Split('/')[^2];
                return Json(new { item_id = id, is_member = id is "t1" or "t2" });
            }
            return new(HttpStatusCode.NotFound);
        }

        // Title 0 is already a favorite. Odd titles are series, and titles 6 and 7 have no poster.
        private static object Card(int index) => new
        {
            content_id = "t" + index,
            type = index % 2 == 1 ? "series" : "movie",
            title = index == 4 ? "A very long title that cannot fit under its narrow poster at all" : "Title " + index,
            year = 2001,
            status = "matched",
            genres = new[] { Genres[index % Genres.Length], Genres[(index / 3 + 1) % Genres.Length] },
            poster_url = index is 6 or 7 ? null : $"{Server}/art/{index}.png",
            user_state = new { is_favorite = index == 0 },
        };

        private static async Task<byte[]> PosterAsync(int seed)
        {
            const int width = 200, height = 300;
            var pixels = new byte[width * height * 4];
            for (var y = 0; y < height; y++)
                for (var x = 0; x < width; x++)
                {
                    var at = (y * width + x) * 4;
                    var fade = 1 - y / (double)(height * 1.6);
                    pixels[at] = (byte)((90 + seed * 53 % 140) * fade);
                    pixels[at + 1] = (byte)((60 + seed * 97 % 150) * fade);
                    pixels[at + 2] = (byte)((70 + seed * 31 % 160) * fade);
                    pixels[at + 3] = 255;
                }
            using var stream = new MemoryStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream.AsRandomAccessStream());
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, width, height, 96, 96, pixels);
            await encoder.FlushAsync();
            return stream.ToArray();
        }

        private static HttpResponseMessage Json(object body)
            => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json") };
    }
}
