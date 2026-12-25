using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer;
using SiloPlayer.Controls;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Models.Requests;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.Views;
using Windows.Foundation;

/// <summary>
/// Poster grid columns follow the window's width, as the web's <c>cardGridClasses</c> breakpoints do, with the
/// real shell's sidebar open: the standard size shows 7 columns from 1024 and 8 from 1280. On the small cards
/// that gives, the artwork actions stay off one another, the library keeps its top item through a resize, and the
/// other poster grids (external watchlist, box set, collection loading) follow the same rule.
/// Window sizes are logical: the requested client is scaled, so the checks hold at any display scaling.
/// </summary>
internal static class GridColumnsNativeFixture
{
    private const int Total = 600;
    private const int LetterTarget = 311; // Last in an eight-column row, one row past its start in seven columns.
    private static TaskCompletionSource? _holdCatalog;
    private static byte[] _picture = [];

    internal static Task<HttpResponseMessage>? RespondAsync(HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path == "/grow/missing.jpg") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        if (path.StartsWith("/grow/", StringComparison.Ordinal))
        {
            var picture = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(_picture) };
            picture.Content.Headers.ContentType = new("image/jpeg");
            return Task.FromResult(picture);
        }
        object? body = path switch
        {
            "/api/v2/user/libraries" => new { items = new[] { new { id = 22, name = "Movies", type = "movie", enabled = true, box_sets_enabled = true } } },
            "/api/v2/catalog" => Catalog(request.RequestUri),
            "/api/v2/catalog/letters" => new
            {
                total = Total,
                letters = new[] { new { letter = "A", count = 7, position = 0 }, new { letter = "G", count = LetterTarget - 7, position = 7 }, new { letter = "M", count = Total - LetterTarget, position = LetterTarget } },
                runs = new[] { new { letter = "A", position = 0 }, new { letter = "G", position = 7 }, new { letter = "M", position = LetterTarget } },
            },
            "/api/v2/requests/status" => new { requests_enabled = true, watchlist_titles_supported = true },
            "/api/v2/watchlist/titles" => new
            {
                items = Enumerable.Range(0, 12).Select(i => new
                {
                    media_type = "movie", tmdb_id = 100 + i, title = "Wanted title " + i, year = 2000 + i,
                    status = i % 3 == 0 ? "needs_review" : "", request = new { requestable = i % 3 != 0 },
                }),
            },
            "/api/v2/catalog/search/capabilities" => new { box_sets = true, letter_index = true },
            "/api/v2/requests/discover/browse/studio/fixture" => new
            {
                kind = "studio", slug = "fixture", display_name = "Fixture studio", media_type = "movie", sort = "popularity", page = 1, total_pages = 1,
                results = Enumerable.Range(0, 24).Select(i => new { media_type = "movie", tmdb_id = 500 + i, title = "Studio title " + i, year = 2000 + i % 25, request = new { requestable = true } }),
            },
            "/api/v2/catalog/box-sets/7" => new
            {
                id = "7", library_id = "22", title = "Fixture set", movie_count = 12,
                items = Enumerable.Range(0, 12).Select(i => Movie("boxed-" + i, "Boxed title " + i, i)),
            },
            _ => null,
        };
        if (body is null) return null;
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
        return path == "/api/v2/catalog" && _holdCatalog is { } hold ? Held(hold.Task, response) : Task.FromResult(response);

        static async Task<HttpResponseMessage> Held(Task release, HttpResponseMessage response) { await release; return response; }
    }

    private static object Movie(string id, string title, int index) => new
    {
        content_id = id, title, type = "movie", year = 2000 + index % 25,
        user_state = new { played = index % 2 == 0, is_favorite = index % 3 == 0, in_watchlist = true },
    };

    private static object Catalog(Uri uri)
    {
        var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Select(pair => pair.Split('=', 2))
            .ToDictionary(pair => Uri.UnescapeDataString(pair[0]), pair => pair.Length > 1 ? Uri.UnescapeDataString(pair[1]) : "");
        var limit = query.TryGetValue("limit", out var asked) ? int.Parse(asked) : 50;
        var offset = query.TryGetValue("seek", out var seek) ? int.Parse(seek)
            : query.TryGetValue("cursor", out var cursor) && cursor.StartsWith('c') ? int.Parse(cursor[1..]) : 0;
        var count = Math.Clamp(Total - offset, 0, limit);
        return new
        {
            items = Enumerable.Range(offset, count).Select(i => Movie("grid-" + i, (i < 7 ? "Archive title " : i < LetterTarget ? "Grid title " : "Movie title ") + i, i)),
            total = Total, total_exact = true, window_cursor = "grid",
            page = new { has_more = offset + count < Total, next_cursor = offset + count < Total ? "c" + (offset + count) : null },
        };
    }

    internal static async Task RunAsync(MainWindow window)
    {
        var root = (FrameworkElement)window.Content;
        var shell = (NavigationView)root.FindName("NavView");
        var frame = (Frame)root.FindName("ContentFrame");
        var customization = App.Services.GetRequiredService<UICustomizationService>();
        var failures = new List<string>();

        async Task ResizeAsync(int width)
        {
            var scale = root.XamlRoot.RasterizationScale;
            window.AppWindow.ResizeClient(new((int)Math.Round(width * scale), (int)Math.Round(900 * scale)));
            await Until(() => Math.Abs(root.XamlRoot.Size.Width - width) < 1.5, $"a {width}px logical window (scale {scale})");
            await Task.Delay(350);
            root.UpdateLayout();
        }
        void SetPosterSize(string size) => typeof(UICustomizationService).GetProperty(nameof(UICustomizationService.CardPresentation))!
            .SetValue(customization, new SiloPlayer.Core.Models.Settings.CardPresentation { PosterSize = size, Caption = customization.CardPresentation.Caption });
        void Enter(Type type, object? parameter)
        {
            if (!window.TryEnterAuthenticatedPage(type, parameter, out var failure))
                throw new InvalidOperationException($"Grid columns: {type.Name} did not open. {failure?.Message}");
        }
        T[] Visible<T>() where T : FrameworkElement => Descendants<T>((DependencyObject)frame.Content)
            .Where(card => card.Visibility == Visibility.Visible && card.ActualWidth > 0 && card.ActualHeight > 0).ToArray();
        T[] TopRow<T>() where T : FrameworkElement
        {
            var page = (UIElement)frame.Content;
            // A repeater parks its recycled cards far off the page; they are not in any row.
            var cards = Visible<T>().Select(card => (Card: card, Point: card.TransformToVisual(page).TransformPoint(new())))
                .Where(value => value.Point.X > -1 && value.Point.Y > -1)
                .OrderBy(value => value.Point.Y).ThenBy(value => value.Point.X).ToArray();
            return cards.Where(value => Math.Abs(value.Point.Y - cards[0].Point.Y) < 1).Select(value => value.Card).ToArray();
        }
        async Task ColumnsAsync<T>(string kind, int upstream) where T : FrameworkElement
        {
            await Until(() => TopRow<T>().Length == upstream, null);
            await Task.Delay(250);
            var row = TopRow<T>();
            var page = (FrameworkElement)frame.Content;
            var line = $"{kind} at a {root.XamlRoot.Size.Width:0}px window: {row.Length} columns (web {upstream}), card {(row.Length > 0 ? row[0].ActualWidth : 0):0.#}px, "
                + $"page {page.ActualWidth:0}px beside a {(shell.IsPaneOpen ? shell.OpenPaneLength : shell.CompactPaneLength):0}px sidebar";
            if (row.Length != upstream) Fail(failures, line);
            else Program.Log("PASS: " + line + ".");
        }
        Task Capture(string name) => MediaParityNativeFixture.CaptureAsync(root, name);

        _picture = await ScrollOffscreenImages.EncodeAsync(7, 1000, 1500);
        await ResizeAsync(1280);

        // Columns, and the actions of real cards with user state, hovered and focused.
        Enter(typeof(CatalogPage), new CatalogNavigation("favorites", "Favorites"));
        foreach (var (width, upstream) in new[] { (1024, 7), (1280, 8), (1600, 8) })
        {
            await ResizeAsync(width);
            await ColumnsAsync<PosterCard>("catalog", upstream);
            await Capture($"grid-catalog-{width}.png");
        }
        Enter(typeof(LibraryPage), new Library { Id = 22, Name = "Movies", Type = "movie" });
        await Task.Delay(300);
        var library = (LibraryPage)frame.Content;
        ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(
            (Button)library.FindName("LibraryTab")).GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)!).Invoke();
        foreach (var (width, upstream) in new[] { (1024, 7), (1280, 8), (1600, 8) })
        {
            await ResizeAsync(width);
            await ColumnsAsync<LibraryGridCard>("library", upstream);
            await Capture($"grid-library-{width}.png");
        }
        await ResizeAsync(1024);
        await ActionsAsync(root, TopRow<LibraryGridCard>(), "library 1024", failures);
        await Capture("actions-library-1024.png");

        // The top item stays through both breakpoints, in both directions.
        await ResizeAsync(1280);
        var layoutOf = typeof(LibraryPage).GetMethod("GetGridLayout", BindingFlags.Instance | BindingFlags.NonPublic)!;
        (int Columns, double RowHeight) Layout()
        {
            var layout = layoutOf.Invoke(library, null)!;
            return ((int)layout.GetType().GetProperty("Columns")!.GetValue(layout)!, (double)layout.GetType().GetProperty("RowHeight")!.GetValue(layout)!);
        }
        var scroller = (ScrollViewer)library.FindName("LibraryScroller");
        typeof(LibraryPage).GetMethod("SetLibraryVerticalOffset", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(library, [38 * Layout().RowHeight + 4, true, null]);
        await Until(() => scroller.VerticalOffset > 1000, "the deep scroll");
        await Task.Delay(400);
        string Position()
        {
            const BindingFlags field = BindingFlags.Instance | BindingFlags.NonPublic;
            var (columns, rowHeight) = Layout();
            return $"offset {scroller.VerticalOffset:0.##} of {scroller.ScrollableHeight:0}, {columns} columns, row {rowHeight:0.##}, "
                + $"page offset {typeof(LibraryPage).GetField("_libraryVerticalOffset", field)!.GetValue(library):0.##}, "
                + $"pending {typeof(LibraryPage).GetField("_pendingLibraryOffset", field)!.GetValue(library) ?? "none"}, "
                + $"held {typeof(LibraryPage).GetField("_heldTopItem", field)!.GetValue(library) ?? "none"}";
        }
        Program.Log("INFO: before resizing: " + Position());
        // Whatever is first on screen now; in seven columns it is not the first of its row, so drifting would show.
        var anchor = (int)Math.Floor(scroller.VerticalOffset / Layout().RowHeight) * Layout().Columns;
        if (anchor < 200 || anchor % 7 == 0) Fail(failures, $"the deep scroll left title {anchor} on top, which cannot show a drift.");
        foreach (var width in new[] { 1024, 1280, 1600, 1024, 1600, 1280 })
        {
            await ResizeAsync(width);
            await Task.Delay(300);
            Program.Log($"INFO: at {width}px: " + Position());
            var (columns, rowHeight) = Layout();
            var first = (int)Math.Floor(scroller.VerticalOffset / rowHeight) * columns;
            var line = $"library at {width}px with title {anchor} on top before resizing: top row {first}..{first + columns - 1}";
            if (anchor < first || anchor >= first + columns || width == 1280 && first != anchor) Fail(failures, line);
            else Program.Log("PASS: " + line + ".");
        }

        await ResizeEdgesAsync(library, scroller, ResizeAsync, window, root, Layout, failures);

        // Compact posters, and a window narrow enough for two-figure card widths.
        SetPosterSize("compact");
        Enter(typeof(CatalogPage), new CatalogNavigation("favorites", "Favorites"));
        await ResizeAsync(1024);
        await ColumnsAsync<PosterCard>("compact catalog", 8);
        await ActionsAsync(root, TopRow<PosterCard>(), "compact catalog 1024", failures);
        await Capture("actions-catalog-compact-1024.png");
        SetPosterSize("standard");
        Enter(typeof(HomePage), null);
        Enter(typeof(CatalogPage), new CatalogNavigation("watchlist", "Watchlist"));
        await ResizeAsync(1024);
        await ColumnsAsync<PosterCard>("watchlist", 7);
        await ActionsAsync(root, TopRow<PosterCard>(), "watchlist 1024", failures);
        await Capture("actions-watchlist-1024.png");

        // External watchlist titles: the web's large grid, by window width.
        var watchlist = (CatalogPage)frame.Content;
        await Until(() => ((FrameworkElement)watchlist.FindName("WatchlistTabs")).Visibility == Visibility.Visible, "the watchlist tabs");
        ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(
            (Button)watchlist.FindName("ExternalWatchlistTab")).GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)!).Invoke();
        foreach (var (width, upstream) in new[] { (1024, 5), (1280, 6) })
        {
            await ResizeAsync(width);
            var repeater = (ItemsRepeater)watchlist.FindName("ExternalTitlesRepeater");
            int Row() => Enumerable.Range(0, 12).Select(i => repeater.TryGetElement(i) as FrameworkElement).Where(card => card is { ActualWidth: > 0 })
                .GroupBy(card => Math.Round(card!.TransformToVisual(repeater).TransformPoint(new()).Y)).OrderBy(group => group.Key).FirstOrDefault()?.Count() ?? 0;
            await Until(() => Row() == upstream, null);
            await Task.Delay(300);
            if (Row() != upstream) Fail(failures, $"external watchlist at {width}px: {Row()} columns (web {upstream})");
            else Program.Log($"PASS: external watchlist at {width}px: {upstream} columns.");
            await Capture($"grid-external-watchlist-{width}.png");
        }

        foreach (var (width, upstream) in new[] { (1024, 7), (1280, 8) })
        {
            await ResizeAsync(width);
            Enter(typeof(HomePage), null);
            Enter(typeof(BoxSetPage), new BoxSetNavigationArgs("7", "22"));
            await Until(() => Visible<PosterCard>().Length >= upstream, "the box set's movies");
            await ColumnsAsync<PosterCard>("box set", upstream);
            await Capture($"grid-boxset-{width}.png");
        }

        // The poster size changes while the box set is open.
        SetPosterSize("compact");
        (typeof(UICustomizationService).GetField("Changed", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(customization) as EventHandler)?.Invoke(customization, EventArgs.Empty);
        await ColumnsAsync<PosterCard>("box set after compact", 10);
        await Capture("grid-boxset-compact-1280.png");
        SetPosterSize("standard");

        // Request browsing takes the same window-width grid.
        foreach (var (width, upstream) in new[] { (1024, 7), (1280, 8) })
        {
            await ResizeAsync(width);
            Enter(typeof(HomePage), null);
            Enter(typeof(RequestBrowsePage), new RequestBrowseNavigation("studio", "fixture"));
            var browse = (RequestBrowsePage)frame.Content;
            var grid = (GridView)browse.FindName("ResultsGrid");
            int Columns() => Enumerable.Range(0, 24).Select(i => grid.ContainerFromIndex(i) as FrameworkElement).Where(item => item is { ActualWidth: > 0 })
                .GroupBy(item => Math.Round(item!.TransformToVisual(grid).TransformPoint(new()).Y)).OrderBy(group => group.Key).FirstOrDefault()?.Count() ?? 0;
            await Until(() => Columns() == upstream, null);
            await Task.Delay(300);
            var container = (FrameworkElement)grid.ContainerFromIndex(0);
            var card = Descendants<ContentControl>(container).First(host => host.Content is Grid);
            var tile = (FrameworkElement)card.Content;
            var right = tile.TransformToVisual(container).TransformBounds(new(0, 0, tile.ActualWidth, tile.ActualHeight)).Right;
            if (Columns() != upstream) Fail(failures, $"request browse at {width}px: {Columns()} columns (web {upstream})");
            else if (right > container.ActualWidth + .5) Fail(failures, $"request browse at {width}px: the card ends at {right:0.#} in a {container.ActualWidth:0.#}px slot.");
            else Program.Log($"PASS: request browse at {width}px: {upstream} columns, cards whole.");
            await Capture($"grid-request-browse-{width}.png");
        }
        await ResizeAsync(1024);

        // Collection browse: the loading grid has the loaded grid's shape.
        await ResizeAsync(1024);
        Enter(typeof(HomePage), null);
        _holdCatalog = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Rect[] loading;
        try
        {
            Enter(typeof(CollectionBrowsePage), new CollectionBrowsePage.NavArgs { CollectionId = "fixture", Title = "Fixture collection" });
            var page = (CollectionBrowsePage)frame.Content;
            var skeletons = (ItemsRepeater)page.FindName("LoadingPosterRepeater");
            await Until(() => skeletons.TryGetElement(7) is FrameworkElement { ActualWidth: > 0 }, "the loading grid");
            await Task.Delay(300);
            loading = Enumerable.Range(0, 8).Select(i => (FrameworkElement)skeletons.TryGetElement(i)!)
                .Select(card => card.TransformToVisual(page).TransformBounds(new(0, 0, card.ActualWidth, card.ActualHeight))).ToArray();
            await Capture("grid-collection-loading-1024.png");
        }
        finally
        {
            var hold = _holdCatalog; _holdCatalog = null; hold?.TrySetResult();
        }
        await Until(() => Visible<PosterCard>().Length >= 8, "the collection's titles");
        await ColumnsAsync<PosterCard>("collection", 7);
        var loaded = TopRow<PosterCard>();
        var same = loading.Count(bounds => Math.Abs(bounds.Y - loading[0].Y) < 1) == loaded.Length
            && loading.Take(loaded.Length).Zip(loaded).All(pair =>
                Math.Abs(pair.First.Width - pair.Second.ActualWidth) < 1.5
                && Math.Abs(pair.First.X - pair.Second.TransformToVisual((UIElement)frame.Content).TransformPoint(new()).X) < 1.5);
        if (!same) Fail(failures, $"collection loading row {string.Join(",", loading.Select(b => $"{b.X:0}:{b.Width:0}"))} differs from the loaded {loaded.Length} columns of {(loaded.Length > 0 ? loaded[0].ActualWidth : 0):0}px");
        else Program.Log($"PASS: collection loading and loaded grids share {loaded.Length} columns of {loaded[0].ActualWidth:0.#}px.");
        await Capture("grid-collection-loaded-1024.png");

        await LinkedRequestBadgeAsync(window, frame, failures);
        await NarrowCardsAsync(root, frame, library, failures);
        await GrowAsync(frame, failures);

        if (failures.Count > 0) throw new InvalidOperationException("Grid columns: " + string.Join("; ", failures));
    }

    // Each card's visible actions: inside the card, apart from one another, and each the thing a pointer at its
    // middle reaches. The first card is shown hovered, the second holds keyboard focus.
    private static async Task ActionsAsync<T>(FrameworkElement root, T[] row, string scene, List<string> failures) where T : FrameworkElement
    {
        if (row.Length < 2) { Fail(failures, scene + ": fewer than two cards to check."); return; }
        const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        Button[] Buttons(FrameworkElement card) => (card is PosterCard poster
                ? new[] { "QuickWatchedButton", "QuickFavoriteButton", "MoreButton" }.Select(name => (Button)poster.FindName(name))
                : new[] { "_quickWatchedButton", "_quickFavoriteButton", "_moreButton" }.Select(name => (Button)typeof(LibraryGridCard).GetField(name, Hidden)!.GetValue(card)!))
            .Where(button => button.Visibility == Visibility.Visible && button.ActualWidth > 0).ToArray();
        void Hover(FrameworkElement card)
        {
            if (card is PosterCard) typeof(PosterCard).GetMethod("RevealCardActions", Hidden)!.Invoke(card, [true]);
            else
            {
                var more = (Button)typeof(LibraryGridCard).GetField("_moreButton", Hidden)!.GetValue(card)!;
                more.Opacity = 1; more.IsHitTestVisible = true;
                typeof(LibraryGridCard).GetMethod("RevealQuickActions", Hidden)!.Invoke(card, null);
            }
        }
        var focusTarget = Buttons(row[1]).FirstOrDefault();
        if (focusTarget == null || !focusTarget.Focus(FocusState.Keyboard)) Fail(failures, scene + ": no action took keyboard focus.");
        Hover(row[0]);
        await Task.Delay(250); root.UpdateLayout();
        foreach (var (card, state) in new[] { (row[0], "hovered"), (row[1], "focused") })
        {
            var buttons = Buttons(card);
            Rect Bounds(FrameworkElement element, UIElement relative) => element.TransformToVisual(relative).TransformBounds(new(0, 0, element.ActualWidth, element.ActualHeight));
            var width = card.ActualWidth;
            Program.Log($"INFO: {scene} {state} card {width:0.#}px: " + string.Join(", ", buttons.Select(b => { var r = Bounds(b, card); return $"{r.X:0.#},{r.Y:0.#} {r.Width:0}px"; })));
            // Below about 62px only More fits; otherwise a movie with user state offers Watched and Favorite beside it.
            if (buttons.Length != (width >= 62 ? 3 : 1)) Fail(failures, $"{scene} {state} {width:0.#}px: {buttons.Length} actions.");
            for (var i = 0; i < buttons.Length; i++)
            {
                var a = Bounds(buttons[i], card);
                var name = AutomationProperties.GetName(buttons[i]);
                if (buttons[i].Opacity < 1 && ((FrameworkElement)buttons[i].Parent).Opacity < 1) Fail(failures, $"{scene} {state}: {name} is not revealed.");
                if (a.Left < -.5 || a.Right > width + .5) Fail(failures, $"{scene} {state}: {name} leaves the card ({a.Left:0.#}..{a.Right:0.#} of {width:0.#}).");
                for (var j = i + 1; j < buttons.Length; j++)
                {
                    var b = Bounds(buttons[j], card);
                    if (a.Left < b.Right - .5 && b.Left < a.Right - .5 && a.Top < b.Bottom - .5 && b.Top < a.Bottom - .5)
                        Fail(failures, $"{scene} {state}: {name} lies under {AutomationProperties.GetName(buttons[j])}.");
                }
                var onPage = Bounds(buttons[i], root);
                var hit = VisualTreeHelper.FindElementsInHostCoordinates(new Point(onPage.X + onPage.Width / 2, onPage.Y + onPage.Height / 2), root).FirstOrDefault() as DependencyObject;
                while (hit != null && hit is not Button) hit = VisualTreeHelper.GetParent(hit);
                if (!ReferenceEquals(hit, buttons[i])) Fail(failures, $"{scene} {state}: a pointer on {name} reaches {(hit is Button other ? AutomationProperties.GetName(other) : "no button")}.");
            }
        }
    }

    // A narrow linked request: the status badge goes under the library chip and never gets a negative width.
    private static async Task LinkedRequestBadgeAsync(MainWindow window, Frame frame, List<string> failures)
    {
        window.TryEnterAuthenticatedPage(typeof(HomePage), null, out _);
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 24, Padding = new Thickness(24), Background = (Brush)Application.Current.Resources["AppBackgroundBrush"] };
        var cards = new List<(double Width, FrameworkElement Card)>();
        foreach (var width in new[] { 79d, 120, 185 })
        {
            var title = new WatchlistTitle { MediaType = "movie", TmdbId = 900, Title = "Linked request", Year = 2026, LibraryContentId = "linked", Availability = "partial", Request = new() { Status = "pending", Requestable = false } };
            var card = ExternalTitleCard.Build(title, width, statusBadge: "Requested");
            card.Width = width;
            panel.Children.Add(card);
            cards.Add((width, card));
        }
        var host = new Page { Content = panel };
        var previous = frame.Content;
        frame.Content = host;
        await Task.Delay(400); host.UpdateLayout();
        foreach (var (width, card) in cards)
        {
            var chip = Descendants<Button>(card).First(button => AutomationProperties.GetName(button).Contains("Linked request") && button.ActualWidth > 0 && button.ActualWidth < width);
            // The status badge is the card's only top-right border.
            var badge = ((Grid)card).Children.OfType<Border>().Single(border => border.VerticalAlignment == VerticalAlignment.Top && border.HorizontalAlignment == HorizontalAlignment.Right);
            Rect Bounds(FrameworkElement element) => element.TransformToVisual(card).TransformBounds(new(0, 0, element.ActualWidth, element.ActualHeight));
            var a = Bounds(chip); var b = Bounds(badge);
            if (a.Right > width + .5 || b.Right > width + .5 || b.Left < -.5 || a.Left < b.Right && b.Left < a.Right && a.Top < b.Bottom && b.Top < a.Bottom)
                Fail(failures, $"linked request at {width}px: chip {a.Left:0}..{a.Right:0} top {a.Top:0}, badge {b.Left:0}..{b.Right:0} top {b.Top:0}.");
            else Program.Log($"PASS: linked request at {width}px keeps its chip and badge apart and inside the card.");
        }
        await MediaParityNativeFixture.CaptureAsync(panel, "request-linked-narrow.png");
    }

    // Said at once as well, so a later crash does not hide what had already failed.
    private static void Fail(List<string> failures, string what)
    {
        failures.Add(what);
        Program.Log("NOT MET: " + what);
    }

    // A row boundary (where every letter jump lands), a quarter pixel short of one, the end of the list, and a
    // jump still on its way when the window changes.
    private static async Task ResizeEdgesAsync(LibraryPage library, ScrollViewer scroller, Func<int, Task> resize, MainWindow window, FrameworkElement root,
        Func<(int Columns, double RowHeight)> layout, List<string> failures)
    {
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var set = typeof(LibraryPage).GetMethod("SetLibraryVerticalOffset", hidden)!;
        async Task ScrollAsync(double offset) { set.Invoke(library, [offset, true, null]); await Task.Delay(500); }
        (int First, int Last) Top()
        {
            var (columns, rowHeight) = layout();
            var first = (int)Math.Floor((scroller.VerticalOffset + 1) / rowHeight) * columns;
            return (first, first + columns - 1);
        }

        foreach (var shortfall in new[] { 0d, .25 })
        {
            await resize(1280);
            typeof(LibraryPage).GetField("_heldTopItem", hidden)!.SetValue(library, null);
            await ScrollAsync(38 * layout().RowHeight - shortfall);
            var item = Top().First;
            foreach (var width in new[] { 1024, 1280, 1600, 1280 })
            {
                await resize(width);
                await Task.Delay(300);
                var (first, last) = Top();
                if (item < first || item > last || width == 1280 && first != item)
                    Fail(failures, $"boundary -{shortfall}: title {item} is not on the top row at {width}px ({first}..{last}).");
            }
            Program.Log($"INFO: boundary -{shortfall}: title {item} followed through four resizes.");
        }

        await resize(1280);
        await ScrollAsync(1e9);
        var end = scroller.VerticalOffset;
        foreach (var width in new[] { 1024, 1600, 1280 }) { await resize(width); await Task.Delay(300); }
        if (Math.Abs(scroller.VerticalOffset - end) > 2) Fail(failures, $"end of the list: {end:0.#} became {scroller.VerticalOffset:0.#} after resizing and back.");
        else Program.Log($"INFO: end of the list kept at {end:0}.");

        await ScrollAsync(0);
        // Hold the real letter command at the end-of-motion barrier, then resize in the same
        // dispatcher turn as its commit, before the queued ChangeView can run.
        var moving = typeof(LibraryPage).GetField("_libraryScrollIsIntermediate", hidden)!;
        var pending = typeof(LibraryPage).GetField("_pendingLibraryLetterCommit", hidden)!;
        moving.SetValue(library, true);
        await library.ViewModel.JumpToLetterCommand.ExecuteAsync("M");
        await Until(() => pending.GetValue(library) is Action, "the M jump to be ready to commit");
        moving.SetValue(library, false);
        if (layout().Columns != 8) Fail(failures, "the letter jump did not start in eight columns.");
        ((Action)pending.GetValue(library)!)();
        var scale = root.XamlRoot.RasterizationScale;
        window.AppWindow.ResizeClient(new((int)Math.Round(1024 * scale), (int)Math.Round(900 * scale)));
        await Until(() => layout().Columns == 7 && scroller.VerticalOffset > 1000, "the jump to land in seven columns");
        await Task.Delay(300);
        var (top, bottom) = Top();
        if (LetterTarget < top || LetterTarget > bottom) Fail(failures, $"a jump during a resize landed on {top}..{bottom}, not title {LetterTarget}.");
        else Program.Log($"INFO: a jump during a resize landed on {top}..{bottom} for title {LetterTarget}.");
        await resize(1280);

        // G starts at index 7: still in row zero here, but in row one after narrowing.
        var vm = library.ViewModel;
        await vm.JumpToLetterCommand.ExecuteAsync("G");
        var scroll = typeof(LibraryPage).GetField("_pendingLibraryScroll", hidden)!;
        await Until(() => layout().Columns == 8 && scroller.VerticalOffset == 0 && scroll.GetValue(library) is null, "the first-row G jump to settle");
        var order = (ComboBox)library.FindName("OrderComboBox");
        var previousOrder = vm.SelectedOrder;
        order.SelectedIndex = order.SelectedIndex == 0 ? 1 : 0;
        await Until(() => vm.SelectedOrder != previousOrder && vm.GetWindowItem(0) != null && !vm.IsLoading, "the reordered titles");
        await resize(1024);
        if (scroller.VerticalOffset != 0) Fail(failures, $"the first-row jump moved the reordered grid to {scroller.VerticalOffset:0.#}.");

        // Leave the grid empty during a sort change so the old deep offset has to clamp before results arrive.
        await resize(1280);
        await ScrollAsync(38 * layout().RowHeight);
        await Until(() => scroller.VerticalOffset > 1000, "the deep scroll before changing sort");
        _holdCatalog = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var sort = (ComboBox)library.FindName("SortComboBox");
            sort.SelectedIndex = sort.SelectedIndex == 0 ? 1 : 0;
            await Until(() => vm.SelectedSort != "title" && vm.TotalCount == 0 && scroller.VerticalOffset == 0, "the empty grid after changing sort");
        }
        finally
        {
            var hold = _holdCatalog; _holdCatalog = null; hold?.TrySetResult();
        }
        await Until(() => vm.GetWindowItem(0) != null && scroller.ScrollableHeight > 1000, "the new sort's first page");
        await resize(1024);
        if (scroller.VerticalOffset != 0) Fail(failures, $"the deep scroll moved the newly sorted grid to {scroller.VerticalOffset:0.#}.");
    }

    // Every control on the narrowest cards: on the card, apart from each other and reachable by a pointer.
    private static async Task NarrowCardsAsync(FrameworkElement root, Frame frame, LibraryPage library, List<string> failures)
    {
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var panel = new StackPanel { Spacing = 24, Padding = new Thickness(24), Background = (Brush)Application.Current.Resources["AppBackgroundBrush"] };
        StackPanel Row() { var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 24 }; panel.Children.Add(row); return row; }
        var cards = new List<(string Name, double Width, double Poster, FrameworkElement Card, Func<FrameworkElement[]> Controls)>();
        var posters = Row();
        foreach (var width in new[] { 62d, 48 })
        {
            foreach (var selecting in new[] { false, true })
            {
                var card = new PosterCard { MediaItem = new() { ContentId = "narrow", Type = "movie", Title = "Narrow", UserState = new() { Played = true } }, SelectionMode = selecting, IsSelected = selecting };
                card.SetCatalogGridLayout(width);
                posters.Children.Add(card);
                cards.Add(($"poster {(selecting ? "selected " : "")}{width}", width, width * 1.5, card, () =>
                    new[] { "QuickWatchedButton", "QuickFavoriteButton", "MoreButton", "SelectionBadge" }.Select(name => card.FindName(name) as FrameworkElement)
                        .Where(element => element is { Visibility: Visibility.Visible, ActualWidth: > 0 }
                            && (element.Parent as FrameworkElement)?.Visibility == Visibility.Visible).ToArray()!));
            }
            var shelf = new LibraryGridCard();
            shelf.SetLayout(width, width * 1.5, width * 1.5 + 64);
            shelf.Bind(new() { ContentId = "narrow-shelf", Type = "movie", Title = "Narrow", UserState = new() }, null);
            posters.Children.Add(shelf);
            cards.Add(($"library {width}", width, width * 1.5, shelf, () => new[] { "_quickWatchedButton", "_quickFavoriteButton", "_moreButton" }
                .Select(name => (FrameworkElement)typeof(LibraryGridCard).GetField(name, hidden)!.GetValue(shelf)!)
                .Where(element => element.Visibility == Visibility.Visible && element.ActualWidth > 0).ToArray()));
        }

        var requests = Row();
        var api = App.Services.GetRequiredService<SiloPlayer.Core.Api.RequestsApi>();
        foreach (var width in new[] { 62d, 48, 100, 120 })
        {
            var title = new WatchlistTitle { MediaType = "series", TmdbId = 901, Title = "Linked", Year = 2026, LibraryContentId = "linked", Availability = "partial", Request = new() { Status = "pending", Requestable = true } };
            var card = ExternalTitleCard.Build(title, width, request: () => Task.CompletedTask, watchlist: () => Task.CompletedTask, statusBadge: "Requested", discoveryOwner: api.CaptureDiscoveryOwner());
            card.Width = width;
            requests.Children.Add(card);
            cards.Add(($"request {width}", width, width * 1.5, card, () => card.Children.OfType<FrameworkElement>()
                .Where(child => child is Button { Style: null } or Button { Content: not null } || child is Border { VerticalAlignment: VerticalAlignment.Top, HorizontalAlignment: HorizontalAlignment.Right })
                .Where(child => child.ActualWidth > 0 && !(child is Button button && button.ActualWidth >= width - 1)).ToArray()));
        }

        var shelves = Row();
        var factory = typeof(LibraryPage).GetMethod("CreateCollectionCard", hidden)!;
        var collections = new CollectionsPage();
        var fit = typeof(CollectionsPage).GetMethod("FitCornerChips", hidden)!;
        foreach (var width in new[] { 62d, 48 })
        {
            var shelf = (FrameworkElement)factory.Invoke(library, [new SiloPlayer.ViewModels.LibraryTabCollectionDisplay { Id = "narrow", Title = "A long collection title", ItemCount = 3 },
                width, Activator.CreateInstance(factory.GetParameters()[2].ParameterType, nonPublic: true)])!;
            shelf.VerticalAlignment = VerticalAlignment.Top; // its own height, not the taller neighbour's
            shelves.Children.Add(shelf);
            // The pin, the placeholder title and the item count share the small poster.
            cards.Add(($"library collection {width}", width, width * 1.5, shelf, () => ((Grid)shelf).Children.OfType<Button>()
                .Where(button => button.ActualWidth > 0 && button.ActualWidth < width - 1).Cast<FrameworkElement>()
                .Concat(Descendants<TextBlock>(shelf).Where(text => text.Text == "A long collection title" && text.TextWrapping == TextWrapping.Wrap))
                .Concat(Descendants<Border>(shelf).Where(border => border.Child is TextBlock { Text: "3" })).ToArray()));

            var layer = new Grid();
            var owned = new Border { Width = width, Height = width * 1.5, Background = (Brush)Application.Current.Resources["CardBackgroundBrush"], Child = layer };
            var handle = new Button { Content = "=", MinWidth = 0, MinHeight = 0, Padding = new(0), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
            var more = new Button { Content = "…", MinWidth = 0, MinHeight = 0, Padding = new(0), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top };
            AutomationProperties.SetName(handle, "Move"); AutomationProperties.SetName(more, "More");
            layer.Children.Add(more); layer.Children.Add(handle);
            fit.Invoke(collections, [owned, handle, more, null, null, null]);
            shelves.Children.Add(owned);
            cards.Add(($"own collection {width}", width, width * 1.5, owned, () => [handle, more]));
        }

        frame.Content = new Page { Content = panel };
        await Task.Delay(700);
        panel.UpdateLayout();
        foreach (var (name, width, poster, card, controls) in cards)
        {
            var found = controls();
            foreach (var element in found)
            {
                if (element is Button button) { button.Opacity = 1; button.IsHitTestVisible = true; }
                if (element.Parent is FrameworkElement host) host.Opacity = 1;
                if (element.Parent is UIElement parent && card is PosterCard) parent.IsHitTestVisible = true;
            }
            await Task.Delay(50);
            Rect Bounds(FrameworkElement element, UIElement relative) => element.TransformToVisual(relative).TransformBounds(new(0, 0, element.ActualWidth, element.ActualHeight));
            Program.Log($"INFO: {name}: " + string.Join(", ", found.Select(element => { var r = Bounds(element, card); return $"{r.X:0},{r.Y:0} {r.Width:0}x{r.Height:0}"; })));
            if (found.Length == 0) Fail(failures, name + ": no controls found.");
            for (var i = 0; i < found.Length; i++)
            {
                var a = Bounds(found[i], card);
                var what = AutomationProperties.GetName(found[i]) is { Length: > 0 } named ? named : found[i].GetType().Name;
                if (a.Left < -.5 || a.Top < -.5 || a.Right > width + .5 || a.Bottom > poster + .5)
                    Fail(failures, $"{name}: {what} leaves the poster ({a.Left:0},{a.Top:0}..{a.Right:0},{a.Bottom:0} of {width}x{poster}).");
                for (var j = i + 1; j < found.Length; j++)
                {
                    var b = Bounds(found[j], card);
                    if (a.Left < b.Right - .5 && b.Left < a.Right - .5 && a.Top < b.Bottom - .5 && b.Top < a.Bottom - .5)
                        Fail(failures, $"{name}: {what} overlaps {(AutomationProperties.GetName(found[j]) is { Length: > 0 } other ? other : found[j].GetType().Name)}.");
                }
                if (found[i] is not Button target) continue;
                var onPage = Bounds(target, root);
                var hit = VisualTreeHelper.FindElementsInHostCoordinates(new Point(onPage.X + onPage.Width / 2, onPage.Y + onPage.Height / 2), root).FirstOrDefault() as DependencyObject;
                while (hit != null && hit is not Button) hit = VisualTreeHelper.GetParent(hit);
                if (!ReferenceEquals(hit, target)) Fail(failures, $"{name}: a pointer on {what} reaches {(hit is Button reached ? AutomationProperties.GetName(reached) : "no button")}.");
            }
        }
        await MediaParityNativeFixture.CaptureAsync(panel, "narrow-cards.png");
    }

    // A larger decode that is suspended or unloaded part way is asked for again, and the picture stays meanwhile.
    private static async Task GrowAsync(Frame frame, List<string> failures)
    {
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 24, Padding = new Thickness(24) };
        frame.Content = new Page { Content = panel };
        MediaItem Item(string id) => new() { ContentId = "grow-" + id, Type = "movie", Title = id, PosterUrl = "https://profile-menu.fixture.invalid/grow/" + id + ".jpg" };
        var poster = new PosterCard { MediaItem = Item("poster") };
        poster.SetCatalogGridLayout(96);
        var shelf = new LibraryGridCard();
        shelf.SetLayout(60, 90, 160);
        shelf.Bind(Item("shelf"), null);
        panel.Children.Add(poster); panel.Children.Add(shelf);
        var posterImage = (Image)poster.FindName("PosterImage");
        var shelfImage = (Image)typeof(LibraryGridCard).GetField("_posterImage", hidden)!.GetValue(shelf)!;
        // The size asked of the decoder: PixelWidth may report the 1000 px source whatever was requested.
        int Pixels(Image image) => (image.Source as Microsoft.UI.Xaml.Media.Imaging.BitmapImage)?.DecodePixelWidth ?? 0;
        await Until(() => Pixels(posterImage) > 0 && Pixels(shelfImage) > 0, "the small artwork");
        var active = typeof(PosterCard).GetMethod("SetArtworkActive", hidden)!;
        var small = (Poster: Pixels(posterImage), Shelf: Pixels(shelfImage));
        if (small.Poster >= 200 || small.Shelf >= 312) Fail(failures, $"the narrow cards began at {small.Poster}px and {small.Shelf}px, so nothing can grow.");
        var suspend = typeof(LibraryGridCard).GetMethod("SuspendArtwork", hidden)!;
        var resume = typeof(LibraryGridCard).GetMethod("ResumeArtwork", hidden)!;

        poster.SetCatalogGridLayout(240); active.Invoke(poster, [false]);
        shelf.SetLayout(250, 375, 445); suspend.Invoke(shelf, null);
        await Task.Delay(500);
        if (posterImage.Source == null || shelfImage.Source == null) Fail(failures, "suspending a larger decode blanked a card.");
        active.Invoke(poster, [true]); resume.Invoke(shelf, null);
        await Until(() => Pixels(posterImage) >= 200 && Pixels(shelfImage) >= 312, null);
        if (Pixels(posterImage) < 200 || Pixels(shelfImage) < 312) Fail(failures, $"after suspend: poster {small.Poster} to {Pixels(posterImage)}px, library {small.Shelf} to {Pixels(shelfImage)}px.");
        else Program.Log($"PASS: a suspended larger decode resumes: poster {small.Poster} to {Pixels(posterImage)}px, library {small.Shelf} to {Pixels(shelfImage)}px.");

        // Reuse one loaded card, as when a repeater rebinds before ElementPrepared sizes it.
        MediaItem Backdrop(string id) => new() { ContentId = "grow-" + id, Type = "movie", Title = id, BackdropUrl = "https://profile-menu.fixture.invalid/grow/" + id + ".jpg" };
        poster.SetCatalogGridLayout(96);
        poster.MediaItem = Backdrop("cached");
        await Until(() => Pixels(posterImage) == 200 && posterImage.Opacity == 1, "the backdrop to populate the decoded cache");
        var cached = posterImage.Source;
        poster.MediaItem = Item("small");
        await Until(() => Pixels(posterImage) == 128 && posterImage.Opacity == 1, "a small poster before the cached rebind");
        poster.MediaItem = Backdrop("cached");
        if (!ReferenceEquals(cached, posterImage.Source) || posterImage.Opacity != 1)
            Fail(failures, "rebinding a small poster did not immediately reveal the cached backdrop.");

        poster.MediaItem = Item("small");
        await Until(() => Pixels(posterImage) == 128, "a small poster before the failed rebind");
        poster.MediaItem = Backdrop("missing");
        var fallback = (DefaultArtwork)poster.FindName("ArtworkFallback");
        await Until(() => posterImage.Source == null && fallback.Visibility == Visibility.Visible, "fallback artwork after a missing backdrop");

        poster.MediaItem = Item("recycled");
        poster.SetCatalogGridLayout(187);
        await Until(() => Pixels(posterImage) == 200, "a recycled poster decoded for the wider grid");

        var before = Pixels(shelfImage);
        if (before >= 500) Fail(failures, $"the library card was already decoding {before}px before the unload case.");
        shelf.SetLayout(400, 600, 670); panel.Children.Remove(shelf);
        await Task.Delay(500);
        panel.Children.Add(shelf);
        await Until(() => Pixels(shelfImage) >= 500, null);
        if (Pixels(shelfImage) < 500) Fail(failures, $"after unload: library stayed at {Pixels(shelfImage)}px (was {before}).");
        else Program.Log($"PASS: a larger decode cancelled by unload is asked for again: {before} to {Pixels(shelfImage)}px.");
    }

    // Waits for the state; with no description it only gives the state time and leaves the judging to the caller.
    private static async Task Until(Func<bool> done, string? what)
    {
        for (var attempt = 0; attempt < 160 && !done(); attempt++) await Task.Delay(50);
        if (!done() && what != null) throw new TimeoutException("Grid columns: waited for " + what + ".");
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T typed) yield return typed;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }
}
