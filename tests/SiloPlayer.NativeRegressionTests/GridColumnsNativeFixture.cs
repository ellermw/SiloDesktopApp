using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer;
using SiloPlayer.Controls;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Views;

/// <summary>
/// Poster grid columns follow the window's width, as the web's <c>cardGridClasses</c> breakpoints do, with the
/// real shell's sidebar open: the standard size shows 7 columns from 1024 and 8 from 1280.
/// </summary>
internal static class GridColumnsNativeFixture
{
    internal static HttpResponseMessage? Respond(HttpRequestMessage request)
    {
        object? body = request.RequestUri!.AbsolutePath switch
        {
            "/api/v2/user/libraries" => new { items = new[] { new { id = 22, name = "Movies", type = "movie" } } },
            "/api/v2/catalog" => new
            {
                items = Enumerable.Range(0, 30).Select(i => new { content_id = "grid-" + i, title = "Grid title " + i, type = "movie", year = 2000 + i }),
                total = 30, total_exact = true, window_cursor = "grid", page = new { has_more = false },
            },
            _ => null,
        };
        return body is null ? null
            : new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
    }

    internal static async Task RunAsync(MainWindow window)
    {
        var root = (FrameworkElement)window.Content;
        var shell = (NavigationView)root.FindName("NavView");
        var frame = (Frame)root.FindName("ContentFrame");
        var failures = new List<string>();
        window.AppWindow.ResizeClient(new(1280, 900));
        await Task.Delay(300);

        async Task MeasureAsync<TCard>(string kind) where TCard : FrameworkElement
        {
            foreach (var (width, upstream) in new[] { (1024, 7), (1280, 8), (1600, 8) })
            {
                window.AppWindow.ResizeClient(new(width, 900));
                var page = (Page)frame.Content;
                FrameworkElement[] Row()
                {
                    var cards = Descendants<TCard>(page).Where(card => card.Visibility == Visibility.Visible && card.ActualWidth > 0 && card.ActualHeight > 0)
                        .Select(card => (Card: (FrameworkElement)card, Point: card.TransformToVisual(page).TransformPoint(new())))
                        .OrderBy(value => value.Point.Y).ThenBy(value => value.Point.X).ToArray();
                    return cards.Where(value => Math.Abs(value.Point.Y - cards[0].Point.Y) < 1).Select(value => value.Card).ToArray();
                }
                for (var attempt = 0; attempt < 80 && Row().Length != upstream; attempt++) await Task.Delay(50);
                await Task.Delay(300);
                root.UpdateLayout();
                var row = Row();
                var line = $"{kind} at a {width}px window: {row.Length} columns (web {upstream}), card {(row.Length > 0 ? row[0].ActualWidth : 0):0.#}px, "
                    + $"page {page.ActualWidth:0}px beside a {(shell.IsPaneOpen ? shell.OpenPaneLength : shell.CompactPaneLength):0}px sidebar";
                if (row.Length != upstream || !shell.IsPaneOpen || page.ActualWidth >= width - 100) failures.Add(line);
                else Program.Log("PASS: " + line + ".");
                await MediaParityNativeFixture.CaptureAsync(root, $"grid-{kind}-{width}.png");
            }
        }

        if (!window.TryEnterAuthenticatedPage(typeof(CatalogPage), new CatalogNavigation("favorites", "Favorites"), out var failure))
            throw new InvalidOperationException("Grid columns: the catalog did not open. " + failure?.Message);
        await MeasureAsync<PosterCard>("catalog");

        window.AppWindow.ResizeClient(new(1280, 900));
        if (!window.TryEnterAuthenticatedPage(typeof(LibraryPage), new Library { Id = 22, Name = "Movies", Type = "movie" }, out failure))
            throw new InvalidOperationException("Grid columns: the library did not open. " + failure?.Message);
        await Task.Delay(300);
        var library = (LibraryPage)frame.Content;
        ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(
            (Button)library.FindName("LibraryTab")).GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)!).Invoke();
        await MeasureAsync<LibraryGridCard>("library");

        if (failures.Count > 0) throw new InvalidOperationException("Grid columns: " + string.Join("; ", failures));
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
