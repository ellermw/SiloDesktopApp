using System.Collections.ObjectModel;
using System.Reflection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;

internal static partial class ArtworkMotionNativeFixture
{
    /// <summary>
    /// A refresh brings the picture a card shows in another of its cached sizes (the server's images capability became
    /// known, the window moved to a sharper display). The card keeps its picture until the wider one is decoded, then
    /// takes it in the same place, and the decoded-artwork cache lets the smaller one go. A narrower one changes nothing.
    /// </summary>
    private static async Task WiderRefreshAsync(StackPanel parent, Wire wire)
    {
        var small = await ScrollOffscreenImages.EncodeAsync(7, 100, 150);
        var wide = await ScrollOffscreenImages.EncodeAsync(7, 500, 750);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 24, Padding = new Thickness(24) };
        parent.Children.Insert(0, row);
        MediaItem Item(string kind, string size) => new()
        {
            ContentId = "wider-" + kind, Title = "Wider " + kind, Type = "movie",
            PosterUrl = Address(kind, size), BackdropUrl = Address(kind, size),
        };
        try
        {
            foreach (var kind in new[] { "library", "poster", "landscape" })
            {
                var card = NewCard(kind); var image = CardImage(card);
                if (card is LibraryGridCard grid) grid.SetLayout(185, 277.5, 350);
                else if (card is PosterCard poster) poster.SetCatalogGridLayout(185);
                row.Children.Add(card); await Until(() => card.IsLoaded);
                var items = new ObservableCollection<MediaItem>([Item(kind, "w100")]);
                void Show(string size)
                {
                    // Rows and pages reconcile their items; the library grid binds its slot to the refreshed one.
                    if (card is LibraryGridCard shelf) { shelf.Bind(Item(kind, size), "title"); return; }
                    MediaItemCollectionReconciler.Apply(items, [Item(kind, size)]);
                }
                wire.LargePoster = small;
                if (card is LibraryGridCard first) first.Bind(items[0], "title");
                else if (card is PosterCard upright) upright.MediaItem = items[0];
                else ((LandscapeCard)card).MediaItem = items[0];
                await Until(() => image.Source is Microsoft.UI.Xaml.Media.Imaging.BitmapImage { PixelWidth: > 0 } && Revealed(image));
                await Task.Delay(400);
                var before = image.Source; var bounds = Bounds(image, row); var blanked = false;
                if (kind == "landscape") await MediaParityNativeFixture.CaptureAsync(row, "artwork-wider-before.png");
                image.RegisterPropertyChangedCallback(Image.SourceProperty, (_, _) => blanked |= image.Source == null);

                wire.LargePoster = wide;
                var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                wire.Gates[new Uri(Address(kind, "w500")).AbsolutePath] = gate;
                Show("w500");
                await Until(() => wire.Requests.ContainsKey(new Uri(Address(kind, "w500")).AbsolutePath));
                await Task.Delay(200);
                Check(ReferenceEquals(image.Source, before) && Revealed(image) && Same(bounds, Bounds(image, row)),
                    kind + " keeps its picture while the wider size of it loads");
                gate.TrySetResult();
                await Until(() => !ReferenceEquals(image.Source, before));
                Check(!blanked && Revealed(image) && Same(bounds, Bounds(image, row)), kind + " takes the wider size in the same place without a blank");
                await Task.Delay(200);
                Check(!CachedAddresses().Contains(Address(kind, "w100")), kind + " lets go of the smaller decoded picture");

                var shown = image.Source;
                Show("w300");
                await Task.Delay(700);
                Check(ReferenceEquals(image.Source, shown) && !blanked && !wire.Requests.ContainsKey(new Uri(Address(kind, "w300")).AbsolutePath),
                    kind + " keeps the wider size when a refresh brings a narrower one");
            }
            await MediaParityNativeFixture.CaptureAsync(row, "artwork-wider-after.png");
            await HeroAsync();
        }
        finally
        {
            wire.LargePoster = null;
            var cards = row.Children.OfType<FrameworkElement>().ToArray(); var detached = 0;
            foreach (var card in cards) card.Unloaded += (_, _) => detached++;
            parent.Children.Remove(row);
            await Until(() => detached == cards.Length);
        }

        // A section read at card size that becomes the hero: its backdrop comes again at the hero's width.
        async Task HeroAsync()
        {
            const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
            wire.LargePoster = small;
            var items = new ObservableCollection<MediaItem>([Item("hero", "w100")]);
            var hero = new HeroCarousel { Width = 900 };
            var a = (BackdropImage)hero.FindName("BackdropImageA"); var b = (BackdropImage)hero.FindName("BackdropImageB");
            BackdropImage Active() => (bool)typeof(HeroCarousel).GetField("_activeIsA", hidden)!.GetValue(hero)! ? a : b;
            bool Settled() => Active() is { Source: Microsoft.UI.Xaml.Media.Imaging.BitmapImage { PixelWidth: > 0 }, Opacity: >= 1 };
            row.Children.Clear(); row.Children.Add(hero);
            await Until(() => hero.IsLoaded);
            hero.ItemsSource = items;
            await Until(Settled);
            var layer = Active(); var before = layer.Source; var bounds = Bounds(hero, row);
            wire.LargePoster = wide;
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            wire.Gates[new Uri(Address("hero", "w500")).AbsolutePath] = gate;
            MediaItemCollectionReconciler.Apply(items, [Item("hero", "w500")]);
            await Until(() => wire.Requests.ContainsKey(new Uri(Address("hero", "w500")).AbsolutePath));
            await Task.Delay(200);
            Check(ReferenceEquals(Active(), layer) && ReferenceEquals(layer.Source, before) && layer.Opacity >= 1, "hero keeps its backdrop while the wider size of it loads");
            gate.TrySetResult();
            await Until(() => !ReferenceEquals(Active(), layer) && Settled());
            Check(Same(bounds, Bounds(hero, row)), "hero fades to the wider backdrop in the same place");
            var shown = Active().Source;
            MediaItemCollectionReconciler.Apply(items, [Item("hero", "w300")]);
            await Task.Delay(400);
            Check(ReferenceEquals(Active().Source, shown) && !wire.Requests.ContainsKey(new Uri(Address("hero", "w300")).AbsolutePath),
                "hero keeps the wider backdrop when a refresh brings a narrower one");

            var upgrade = Address("hero", "w1280");
            var path = new Uri(upgrade).AbsolutePath;
            void Renew(string signature)
            {
                var next = Item("hero", "w1280");
                next.BackdropUrl = upgrade + "?sig=" + signature;
                MediaItemCollectionReconciler.Apply(items, [next]);
            }
            Renew("expired");
            await Until(() => wire.Requests.ContainsKey(path) &&
                typeof(HeroCarousel).GetField("_requestedBackdropUrl", hidden)!.GetValue(hero) == null);
            Check(ReferenceEquals(Active().Source, shown), "failed hero upgrade leaves the previous backdrop visible");
            Renew("fresh");
            await Until(() => wire.Requests[path] >= 2 && !ReferenceEquals(Active().Source, shown) && Settled());
            Check(Same(bounds, Bounds(hero, row)), "hero retries the same width with a renewed link");

            var previous = Active().Source;
            var first = Item("hero-first", "w100");
            first.BackdropUrl += "?sig=expired";
            var single = new ObservableCollection<MediaItem>([first]);
            hero.ItemsSource = single;
            await Until(() => wire.Requests.ContainsKey(new Uri(Address("hero-first", "w100")).AbsolutePath) &&
                typeof(HeroCarousel).GetField("_requestedBackdropUrl", hidden)!.GetValue(hero) == null);
            MediaItemCollectionReconciler.Apply(single, [Item("hero-first", "w500")]);
            await Until(() => wire.Requests.ContainsKey(new Uri(Address("hero-first", "w500")).AbsolutePath) &&
                !ReferenceEquals(Active().Source, previous) && Settled());
            Check(ReferenceEquals(first, single[0]), "a wider link recovers the same slide after its first backdrop failed");

            const string relative = "/api/v2/artwork/backdrops/hero-renewal.jpg";
            MediaItem Slide(string query) => new() { ContentId = "hero-renewal", Title = "Renewal", Type = "movie", BackdropUrl = relative + query };
            var slide = Slide("?exp=1&sig=expired");
            var pending = new ObservableCollection<MediaItem>([slide]);
            var expired = wire.Gates[relative] = new(TaskCreationOptions.RunContinuationsAsynchronously);
            previous = Active().Source;
            try
            {
                hero.ItemsSource = pending;
                await Until(() => wire.Requests.ContainsKey(relative));
                MediaItemCollectionReconciler.Apply(pending, [Slide("?exp=2&sig=fresh")]);
            }
            finally { expired.TrySetResult(); }
            await Until(() => wire.Requests[relative] >= 2 && !ReferenceEquals(Active().Source, previous) && Settled());
            var decoded = Active().Source;
            MediaItemCollectionReconciler.Apply(pending, [Slide("?exp=3&sig=renewed")]);
            Check(ReferenceEquals(slide, pending[0]) && ReferenceEquals(decoded, Active().Source) && wire.Requests[relative] == 2,
                "a pending hero retries the renewed relative link after a 404 and keeps the decoded backdrop on later renewal");
        }

        static string Address(string kind, string size) => $"https://artwork-motion.invalid/art/large-poster-wider-{kind}/{size}.r1.webp";
        static Windows.Foundation.Rect Bounds(FrameworkElement element, UIElement host)
            => element.TransformToVisual(host).TransformBounds(new(0, 0, element.ActualWidth, element.ActualHeight));
        static bool Same(Windows.Foundation.Rect a, Windows.Foundation.Rect b)
            => Math.Abs(a.X - b.X) < .5 && Math.Abs(a.Y - b.Y) < .5 && Math.Abs(a.Width - b.Width) < .5 && Math.Abs(a.Height - b.Height) < .5;
        static bool Revealed(UIElement element)
        {
            for (DependencyObject? node = element; node is UIElement current; node = VisualTreeHelper.GetParent(node))
                if (current.Opacity < 1) return false;
            return true;
        }
        static string[] CachedAddresses()
        {
            var cache = typeof(PosterCard).Assembly.GetType("SiloPlayer.Helpers.DecodedArtworkCache")!;
            var entries = (System.Collections.IDictionary?)cache.GetField("_entries", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null);
            return entries is null ? [] : [.. entries.Keys.Cast<object>().Select(key => (string)key.GetType().GetProperty("Url", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(key)!)];
        }
    }
}
