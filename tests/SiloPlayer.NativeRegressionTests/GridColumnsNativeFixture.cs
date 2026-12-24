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
    private static TaskCompletionSource? _holdCatalog;

    internal static Task<HttpResponseMessage>? RespondAsync(HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath;
        object? body = path switch
        {
            "/api/v2/user/libraries" => new { items = new[] { new { id = 22, name = "Movies", type = "movie", enabled = true, box_sets_enabled = true } } },
            "/api/v2/catalog" => Catalog(request.RequestUri),
            "/api/v2/requests/status" => new { requests_enabled = true, watchlist_titles_supported = true },
            "/api/v2/watchlist/titles" => new
            {
                items = Enumerable.Range(0, 12).Select(i => new
                {
                    media_type = "movie", tmdb_id = 100 + i, title = "Wanted title " + i, year = 2000 + i,
                    status = i % 3 == 0 ? "needs_review" : "", request = new { requestable = i % 3 != 0 },
                }),
            },
            "/api/v2/catalog/search/capabilities" => new { box_sets = true },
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
            items = Enumerable.Range(offset, count).Select(i => Movie("grid-" + i, "Grid title " + i, i)),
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
