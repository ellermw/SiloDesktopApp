using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using SiloPlayer.Core.Services.Tv;
using SiloPlayer.Helpers;
using SiloPlayer.ViewModels;

namespace SiloPlayer.Controls.Live;

/// <summary>A shelf's name and how many channels it holds.</summary>
internal sealed class LiveShelfTitle : Grid
{
    private readonly TextBlock _name = LiveUi.Text(18, FontWeights.Bold, lineHeight: 28).Foreign();
    private readonly TextBlock _count = LiveUi.Text(14, FontWeights.Medium, "SecondaryTextBrush", 28).Tabular();

    internal LiveShelfTitle()
    {
        ColumnDefinitions.Add(new() { Width = LiveUi.Auto });
        ColumnDefinitions.Add(new() { Width = LiveUi.Auto });
        ColumnSpacing = 8;
        MinHeight = 36;
        _name.VerticalAlignment = _count.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetHeadingLevel(_name, AutomationHeadingLevel.Level2);
        Children.Add(_name);
        Children.Add(_count.At(column: 1));
    }

    internal void Show(OnNowShelf shelf)
    {
        _name.Set(shelf.Name);
        _count.Set(LiveStrings.Count(shelf.Count));
    }

    /// <summary>Leaves the count, and what stands beside the title, their room.</summary>
    internal void Fit(double width) => _name.MaxWidth = Math.Max(60, width - 60);
}

/// <summary>
/// One row of cards on On Now (WebUI <c>ShelfCards</c>): its name, "See all" and arrows, then a rail. It has its height from the
/// start and makes its cards as it comes near the screen, a few at a time; far from it again they let their pictures go.
/// </summary>
internal sealed class LiveShelf : Grid
{
    private const double CardWidth = 296, Gap = 20;

    private readonly LiveContext _context;
    private readonly LiveShelfTitle _title = new();
    private readonly Button _all, _back, _on;
    private readonly StackPanel _arrows, _cards = new() { Orientation = Orientation.Horizontal, Spacing = Gap, Padding = new(0, 2, 0, 4) };
    private readonly ScrollViewer _scroll;
    private readonly CarouselRail _rail;
    private readonly LiveMessage _failure = new();
    private readonly double _cardHeight;
    private bool _workQueued;

    internal LiveShelf(LiveContext context, OnNowShelfViewModel model, Action<OnNowShelf> showAll)
    {
        _context = context;
        Model = model;
        _cardHeight = LiveChannelCard.HeightFor(CardWidth, context.TextScale, searching: false);
        RowDefinitions.Add(new() { Height = LiveUi.Auto });
        RowDefinitions.Add(new() { Height = LiveUi.Auto });
        RowSpacing = 12;

        _all = new Button { Style = LiveUi.StyleOf("GhostButtonStyle"), MinHeight = 0, Height = 28, Padding = new(6, 2, 6, 2), FontWeight = FontWeights.SemiBold, Foreground = LiveUi.Resource("SecondaryTextBrush") };
        _all.Click += (_, _) => showAll(Model.Shelf);
        _back = Arrow("chevron-left");
        _on = Arrow("chevron-right");
        _arrows = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { _back, _on }, Visibility = Visibility.Collapsed };
        var header = LiveUi.Columns(4, LiveUi.Star, LiveUi.Auto, LiveUi.Auto);
        header.Children.Add(_title);
        header.Children.Add(_all.At(column: 1));
        header.Children.Add(_arrows.At(column: 2));
        // The arrows come once the shelf has more than fits: a long name gives them their room.
        foreach (var part in new FrameworkElement[] { header, _all, _arrows }) part.SizeChanged += (_, _) => _title.Fit(header.ActualWidth - _all.ActualWidth - _arrows.ActualWidth - 8);
        _all.VerticalAlignment = _arrows.VerticalAlignment = VerticalAlignment.Center;
        Children.Add(header);

        _scroll = new ScrollViewer
        {
            Content = _cards, HorizontalScrollMode = ScrollMode.Enabled, VerticalScrollMode = ScrollMode.Disabled, ZoomMode = ZoomMode.Disabled, IsTabStop = true, UseSystemFocusVisuals = true,
            Height = _cardHeight + 6,
        };
        _rail = new CarouselRail(_scroll, ownArrows: false);
        _rail.EdgesChanged += DrawArrows;
        _back.Click += (_, _) => _rail.Page(-1);
        _on.Click += (_, _) => _rail.Page(1);
        _scroll.ViewChanged += (_, _) => { if (_scroll.HorizontalOffset > 1) Model.Extend(); };
        // A wide page can show the next cards without any browsing.
        _scroll.SizeChanged += (_, args) => { if (args.NewSize.Width > OnNowShelf.PageSize * (CardWidth + Gap)) Model.Extend(); };
        Children.Add(_rail.At(1));
        _failure.Show(false);
        _failure.VerticalAlignment = VerticalAlignment.Center;
        Children.Add(_failure.At(1));

        EffectiveViewportChanged += (_, args) =>
        {
            var viewport = args.EffectiveViewport;
            if (!double.IsFinite(viewport.Height) || viewport.Height <= 0) return;
            var near = viewport.Y < ActualHeight + 600 && viewport.Y + viewport.Height > -600;
            if (near == Model.IsNear) return;
            Model.SetNear(near);
            foreach (var card in _cards.Children) ((LiveChannelCard)card).SetActive(near);
        };
        Model.Changed += Draw;
        Draw();
    }

    internal OnNowShelfViewModel Model { get; }

    internal void Retire() => Model.Changed -= Draw;

    private Button Arrow(string icon) => new()
    {
        Style = LiveUi.StyleOf("GhostButtonStyle"), Width = 36, Height = 36, MinWidth = 0, MinHeight = 0, Padding = new(0), CornerRadius = new(18), Content = LiveIcon.Create(icon, 20),
    };

    /// <summary>Draws the shelf again: its words, and every card that differs.</summary>
    internal void Draw()
    {
        var shelf = Model.Shelf;
        _title.Show(shelf);
        this.Named(shelf.Name);
        AutomationProperties.SetName(_scroll, LiveStrings.Get("web.common.ui.carousel.label", shelf.Name, ("title", shelf.Name)));
        _all.Show(shelf.Count > OnNowShelf.PageSize);
        _all.Content = LiveStrings.Get("web.tv.onNow.seeAll", "See all " + LiveStrings.Count(shelf.Count), ("count", LiveStrings.Count(shelf.Count)));
        _all.Named(LiveStrings.Get("web.tv.onNow.seeAllIn", $"See all {LiveStrings.Count(shelf.Count)} channels in {shelf.Name}", ("count", shelf.Count), ("name", shelf.Name)));
        var rtl = Core.Localization.AppStrings.IsRightToLeft;
        _back.Named(LiveStrings.Get(rtl ? "web.common.ui.carousel.scrollRight" : "web.common.ui.carousel.scrollLeft", rtl ? "Scroll right" : "Scroll left"));
        _on.Named(LiveStrings.Get(rtl ? "web.common.ui.carousel.scrollLeft" : "web.common.ui.carousel.scrollRight", rtl ? "Scroll left" : "Scroll right"));

        for (var at = 0; at < Math.Min(_cards.Children.Count, Model.Slots); at++) ((LiveChannelCard)_cards.Children[at]).Show(Model.ItemAt(at));
        while (_cards.Children.Count > Model.Slots) _cards.Children.RemoveAt(_cards.Children.Count - 1);
        if (Model.IsNear) MakeCards();
        _failure.Show(Model.Error != null);
        // The shelf keeps its height: what failed is said in its place, or over the cards it has.
        if (Model.Error != null)
            _failure.Show(null, LiveStrings.Failure(Model.Error, LiveStrings.Get("web.tv.onNow.loadFailed", "Couldn\u2019t load what\u2019s on.")), null,
                LiveStrings.Get("common.tryAgain", "Try again"), Model.Retry);
    }

    internal void Tick() { foreach (var card in _cards.Children) ((LiveChannelCard)card).Tick(); }

    /// <summary>Makes the cards that are missing, a few milliseconds' worth in a turn, from the reading side on.</summary>
    private void MakeCards()
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        while (_cards.Children.Count < Model.Slots)
        {
            if (System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds > 6)
            {
                if (_workQueued) return;
                _workQueued = DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    _workQueued = false;
                    if (IsLoaded && Model.IsNear) MakeCards();
                });
                return;
            }
            var card = new LiveChannelCard(_context) { Width = CardWidth, Height = _cardHeight };
            _cards.Children.Add(card);
            card.Show(Model.ItemAt(_cards.Children.Count - 1));
        }
    }

    private void DrawArrows()
    {
        var scrolls = _rail.CanGoBack || _rail.CanGoOn;
        // Their room is there while the shelf scrolls, whichever way it can go on.
        _arrows.Show(scrolls);
        (_back.IsEnabled, _on.IsEnabled) = (_rail.CanGoBack, _rail.CanGoOn);
    }
}
