using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Helpers;
using SiloPlayer.ViewModels;
using Windows.Foundation;

namespace SiloPlayer.Views;

/// <summary>
/// The Collections tab builds a card only while its place is near the viewport. A library can hold a
/// thousand collections or more; a card is about fifteen elements, two buttons, a menu and a poster read,
/// and building them all in one pass held the UI thread for several seconds when the tab opened, again
/// when the cached page came back, and once more when the next library cleared them.
/// Every collection keeps its place in the section's WrapPanel as an empty slot of the card's size, so the
/// rows, the scroll extent and the resize rebuild are what they were.
/// </summary>
public sealed partial class LibraryPage
{
    /// <summary>One section's poster grid: a slot per collection, in order, and the slots that hold a card.</summary>
    private sealed class CollectionCardGrid(WrapPanel panel, double cardWidth, int start)
    {
        internal WrapPanel Panel { get; } = panel;
        internal double CardWidth { get; } = cardWidth;
        internal int Start { get; } = start;
        internal Dictionary<int, CollectionCardRealization> Built { get; } = [];
        /// <summary>The page viewport in the panel's own coordinates, as the last layout pass reported it.</summary>
        internal Rect? Viewport { get; set; }
    }

    private sealed class CollectionCardRealization : IDisposable
    {
        internal CancellationTokenSource Lifetime { get; } = new();
        internal (int LibraryId, string Id)? PinKey;
        internal Button? PinButton;

        public void Dispose()
        {
            Lifetime.Cancel();
            Lifetime.Dispose();
        }
    }

    private readonly List<CollectionCardGrid> _collectionCardGrids = [];
    private bool _collectionCardsQueued;

    private void RetireCollectionCardGrids()
    {
        foreach (var grid in _collectionCardGrids)
            foreach (var card in grid.Built.Values) card.Dispose();
        _collectionCardGrids.Clear();
    }

    // The tab was built before its first layout gave it a width, so its slots are one pixel wide. No card is
    // built for them: the resize pass that follows that layout builds the slots again at the real width.
    private bool CollectionSlotsAwaitWidth => CollectionsPanel.ActualWidth <= 0 || _collectionCardWidth <= 1;

    /// <summary>
    /// The height a card takes, so an empty slot holds the same room as its card and building one moves nothing.
    /// A card is its 2:3 poster, a one-line title and, for a user collection, a one-line caption.
    /// </summary>
    private static (double Server, double User) MeasureCollectionCardHeights(double cardWidth)
    {
        var room = new Size(cardWidth, double.PositiveInfinity);
        var title = CollectionCardTitle("Ag"); title.Measure(room);
        var caption = CollectionCardUserCaption(); caption.Measure(room);
        var server = cardWidth * 1.5 + title.DesiredSize.Height;
        return (Math.Ceiling(server), Math.Ceiling(server + caption.DesiredSize.Height));
    }

    private WrapPanel BuildCollectionCardGrid(LibraryTabSection section, double cardWidth)
    {
        var gap = _uiCustomizationService.CardPresentation.PosterSize == "large" ? 16 : 12;
        var panel = new WrapPanel { HorizontalSpacing = gap, VerticalSpacing = gap };
        var heights = MeasureCollectionCardHeights(cardWidth);
        foreach (var collection in section.Collections)
            panel.Children.Add(new Grid { Width = cardWidth, MinHeight = collection.IsUserCollection ? heights.User : heights.Server, Tag = collection });
        var start = _collectionCardGrids.LastOrDefault() is { } previous ? previous.Start + previous.Panel.Children.Count : 0;
        var grid = new CollectionCardGrid(panel, cardWidth, start);
        _collectionCardGrids.Add(grid);
        panel.GotFocus += (_, _) => QueueCollectionCardsInView();
        panel.LostFocus += (_, _) => QueueCollectionCardsInView();
        // Raised after layout whenever the visible part of the panel changes: first layout, scrolling,
        // a resize, the tab coming back. Cards are built on the next dispatcher turn, never inside layout.
        panel.EffectiveViewportChanged += (_, args) =>
        {
            grid.Viewport = args.EffectiveViewport;
            QueueCollectionCardsInView();
        };
        return panel;
    }

    /// <summary>The cards the tab opens on, built with the slots so the first frame is not empty.</summary>
    private void BuildFirstCollectionCards()
    {
        if (CollectionSlotsAwaitWidth) return;
        var viewportHeight = CollectionsPanel.ViewportHeight > 0 ? CollectionsPanel.ViewportHeight : ActualHeight > 0 ? ActualHeight : 900;
        if (CollectionsPanel.VerticalOffset > 0)
        {
            // A resize or same-library reload retains the offset, not necessarily the row breaks.
            // Lay out just the slots so section headings, wrapping and extent clamping are exact.
            CollectionsPanel.UpdateLayout();
            // The scroll transform can still show the old offset until the next ViewChanged.
            var overscroll = Math.Max(0, CollectionsPanel.VerticalOffset - CollectionsPanel.ScrollableHeight);
            foreach (var grid in _collectionCardGrids)
            {
                if (grid.Panel.ActualHeight <= 0) continue;
                var top = CollectionsPanel.TransformToVisual(grid.Panel).TransformPoint(new()).Y - overscroll;
                var (first, end) = CollectionSlotsBetween(grid.Panel.Children, top, top + viewportHeight);
                for (var index = first; index < end; index++) BuildCollectionCardAt(grid, index);
            }
            return;
        }
        var columns = Math.Max(1, _uiCustomizationService.GetPosterColumnCount(WebUiViewport.Width(this, ActualWidth)));
        var budget = columns * ((int)Math.Ceiling(viewportHeight / Math.Max(60, _collectionCardWidth * 1.5)) + 1);
        foreach (var grid in _collectionCardGrids)
            for (var index = 0; index < grid.Panel.Children.Count && budget > 0; index++, budget--)
                BuildCollectionCardAt(grid, index);
    }

    private void BuildCollectionCardAt(CollectionCardGrid grid, int index)
    {
        if (grid.Built.ContainsKey(index)) return;
        var realization = new CollectionCardRealization();
        grid.Built.Add(index, realization);
        var slot = (Grid)grid.Panel.Children[index];
        var card = CreateCollectionCard((LibraryTabCollectionDisplay)slot.Tag, grid.CardWidth, realization);
        card.VerticalAlignment = VerticalAlignment.Top;
        slot.Children.Add(card);
    }

    private void QueueCollectionCardsInView()
    {
        if (_collectionCardsQueued) return;
        _collectionCardsQueued = DispatcherQueue.TryEnqueue(() =>
        {
            _collectionCardsQueued = false;
            BuildCollectionCardsInView();
        });
    }

    private void BuildCollectionCardsInView()
    {
        if (_collectionCardWidth <= 1)
        {
            // Now laid out: make sure the rebuild at the real width is on its way.
            QueueCollectionResize();
            return;
        }
        // Use tab order across sections, including when the wheel leaves focus far outside the viewport.
        var focusedIndex = -2;
        if (XamlRoot != null)
            for (var node = Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(XamlRoot) as DependencyObject; node != null; node = VisualTreeHelper.GetParent(node))
                if (node is Grid { Tag: LibraryTabCollectionDisplay, Parent: WrapPanel panel } slot &&
                    _collectionCardGrids.FirstOrDefault(grid => grid.Panel == panel) is { } owner)
                {
                    focusedIndex = owner.Start + panel.Children.IndexOf(slot);
                    break;
                }

        foreach (var grid in _collectionCardGrids)
        {
            var slots = grid.Panel.Children;
            var focus = focusedIndex - grid.Start;
            for (var index = Math.Max(0, focus - 1); index <= focus + 1 && index < slots.Count; index++)
                BuildCollectionCardAt(grid, index);
            if (grid.Viewport is not { IsEmpty: false, Height: > 0 } viewport || grid.Panel.ActualHeight <= 0) continue;
            // One viewport of cards is ready on each side before it scrolls in; a card is given up two away.
            var (first, end) = CollectionSlotsBetween(slots, viewport.Top - viewport.Height, viewport.Bottom + viewport.Height);
            var (keepFirst, keepEnd) = CollectionSlotsBetween(slots, viewport.Top - viewport.Height * 2, viewport.Bottom + viewport.Height * 2);
            foreach (var index in grid.Built.Keys.Where(index => index < keepFirst || index >= keepEnd).ToArray())
            {
                if (Math.Abs(index - focus) <= 1) continue;
                grid.Built[index].Dispose();
                grid.Built.Remove(index);
                if (index >= slots.Count) continue;
                var slot = (Grid)slots[index];
                // A row never gets shorter than it was drawn, whatever its cards measured.
                if (slot.ActualHeight > slot.MinHeight) slot.MinHeight = slot.ActualHeight;
                slot.Children.Clear();
            }
            for (var index = first; index < end; index++) BuildCollectionCardAt(grid, index);
        }
    }

    /// <summary>The slots whose rows touch the band, as [first, end). Rows run top to bottom in slot order.</summary>
    private static (int First, int End) CollectionSlotsBetween(UIElementCollection slots, double top, double bottom)
    {
        // The first slot that ends at or below the band's top.
        int low = 0, high = slots.Count;
        while (low < high)
        {
            var middle = (low + high) / 2;
            var slot = (FrameworkElement)slots[middle];
            if (slot.ActualOffset.Y + slot.ActualHeight < top) low = middle + 1; else high = middle;
        }
        var end = low;
        while (end < slots.Count && slots[end].ActualOffset.Y <= bottom) end++;
        return (low, end);
    }
}
