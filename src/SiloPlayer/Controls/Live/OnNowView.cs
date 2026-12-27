using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Input;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Tv;
using SiloPlayer.Core.Services.Tv;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;

namespace SiloPlayer.Controls.Live;

/// <summary>One way of showing the channels under the Live page's controls: On Now, or the Full Guide.</summary>
internal interface ILiveView : IDisposable
{
    FrameworkElement Element { get; }
    /// <summary>Said over the view, at the foot of the window, without moving it: a part of it could not be read.</summary>
    FrameworkElement Notice { get; }
    /// <summary>The view scrolls by itself inside the room the page has left. On Now scrolls with the page.</summary>
    bool FillsPage { get; }
    /// <summary>The least height such a view needs; in a lower window the page scrolls.</summary>
    double LeastHeight => 0;
    /// <summary>The page's own width, and the width and height the layout is chosen by.</summary>
    void Fit(double width, double viewport, double tall) { }
    /// <summary>Scrolls a view that fills the page by a page, for a key pressed beside it. False when the key is the view's own.</summary>
    bool Page(int direction) => false;
    /// <summary>The page is somewhere else, or knows more: draws what differs.</summary>
    void Show(LiveViewModel page);
    /// <summary>The page's clock moved on.</summary>
    void Tick();
    /// <summary>The words, times or sizes everything is drawn with changed.</summary>
    void Redraw();
    void Activate();
    void Deactivate();
    void OpenDetails(TvOnNowItem item);
}

/// <summary>On Now (WebUI <c>pages/tv/OnNowView.tsx</c>): Continue watching, then the channels as cards, as shelves, or as a list.</summary>
internal sealed class OnNowView : StackPanel, ILiveView
{
    private readonly LiveContext _context;
    private readonly LiveViewModel _page;
    private readonly OnNowViewModel _model;
    private readonly LiveDetailsViewModel _details;
    private readonly Action<string> _openTitle;
    private readonly ContinueLivePanel _continue;
    private readonly StackPanel _shelves = new() { Spacing = 24 };
    private readonly LiveShelfTitle _other = new();
    private readonly StackPanel _foot;
    private readonly Border _listHost = new();
    private readonly LiveMessage _message = new();
    private readonly LiveMessage _notice = new(compact: true) { MaxWidth = 512, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly TextBlock _checking = LiveUi.Text(14, brush: "SecondaryTextBrush");
    private StackPanel? _shelfPlaces;
    private LiveVirtualPanel? _list;
    private bool _listed, _numbered;
    private ProgramSheet? _sheet;

    internal OnNowView(LiveContext context, LiveViewModel page, TvReadCoordinator reads, Action<Action> post, Action<string> openTitle)
    {
        _context = context;
        _page = page;
        _openTitle = openTitle;
        _model = new(reads, post);
        _details = new(reads, post, _model.Find);
        _continue = new(context);
        Spacing = 24;
        _checking.HorizontalAlignment = HorizontalAlignment.Center;
        LiveMessage.LiveSetting(_checking);
        _foot = new StackPanel { Spacing = 12, Children = { _other, _listHost } };
        Children.Add(_continue);
        Children.Add(_shelves);
        Children.Add(_foot);
        Children.Add(_message);
        Children.Add(_checking);
        _notice.Show(false);
        _model.Changed += Draw;
        _details.Changed += DrawDetails;
        Draw();
    }

    FrameworkElement ILiveView.Element => this;
    FrameworkElement ILiveView.Notice => _notice;
    bool ILiveView.FillsPage => false;

    void ILiveView.Show(LiveViewModel page) => _model.Show(new()
    {
        List = new() { CollectionId = page.Browse.CollectionId, FavoritesOnly = page.Browse.Favorites, Group = page.Browse.Group },
        Search = page.Browse.Search,
        Kind = page.Browse.Kind,
        Layout = page.Layout,
        // A list that could not be counted or read is no shelf, not one never known.
        Favorites = page.FavoriteCount ?? (page.FavoritesFailed ? 0 : null),
        Collections = page.Collections?.Items ?? (page.CollectionsError != null ? [] : null),
        Uncollected = page.Collections?.UncollectedCount,
        UncollectedError = page.CollectionsError,
        FollowedChannelId = page.FollowedChannelId,
        Ready = page.Settings != null,
    });

    void ILiveView.Activate()
    {
        _model.Activate();
        LiveChannelFindings.Changed += OnFinding;
    }

    void ILiveView.Deactivate()
    {
        LiveChannelFindings.Changed -= OnFinding;
        CloseDetails();
        _model.Deactivate();
    }

    void ILiveView.Tick()
    {
        _continue.Tick();
        foreach (var shelf in _shelves.Children) ((LiveShelf)shelf).Tick();
        if (_list != null) foreach (var place in _list.Places) ((LiveChannelCell)place).Tick();
        _sheet?.View.Tick();
    }

    void ILiveView.Redraw()
    {
        _list?.InvalidatePlaces();
        foreach (var shelf in _shelves.Children) ((LiveShelf)shelf).Draw();
        Draw();
        DrawDetails();
    }

    // What this session learned by trying a channel overrides the server's word.
    private void OnFinding(string channelId) => DispatcherQueue.TryEnqueue(() =>
    {
        _context.Version++;
        ((ILiveView)this).Redraw();
    });

    private void Draw()
    {
        var model = _model;
        _continue.Show(model.OffersContinue);
        if (model.OffersContinue) _continue.Show(model.ContinueItem);

        var loading = model.Status == OnNowStatus.Loading;
        var shelfPlaces = loading && model.Request is { Layout: OnNowLayout.Shelves, Searching: false } && model.Request.List == TvListFilter.Everything;
        DrawShelves(!loading && model.Shelved);
        DrawShelfPlaces(shelfPlaces);

        var other = !loading && model.Shelved ? model.Other : null;
        _other.Show(other != null);
        if (other != null) _other.Show(other);
        var listed = model.Request.Layout == OnNowLayout.List;
        var rows = model.Count > 0 && !shelfPlaces && !(model.Shelved && loading);
        _listHost.Show(rows);
        _foot.Show(rows || other != null);
        if (rows) DrawList(listed);
        else if (_list != null) _list.Count = 0;

        _checking.Show(model.SearchPartial);
        if (model.SearchPartial) _checking.Set(LiveStrings.Get("web.tv.search.checkingPrograms", "Checking program titles\u2026"));
        _message.Show(model.Status is OnNowStatus.Empty or OnNowStatus.Failed);
        if (model.Status == OnNowStatus.Empty) ShowEmpty(_message, _page);
        else if (model.Status == OnNowStatus.Failed) DrawFailure(_message);
        _notice.Show(model.Status == OnNowStatus.Rows && model.HasFailure);
        if (_notice.Visibility == Visibility.Visible) DrawFailure(_notice);
        _details.Refresh();
    }

    private void DrawShelves(bool shelved)
    {
        _shelves.Show(shelved && _model.Rails.Count > 0);
        var rails = shelved ? _model.Rails : [];
        for (var at = _shelves.Children.Count - 1; at >= 0; at--)
        {
            var shelf = (LiveShelf)_shelves.Children[at];
            if (rails.Contains(shelf.Model)) continue;
            shelf.Retire();
            _shelves.Children.RemoveAt(at);
        }
        for (var at = 0; at < rails.Count; at++)
        {
            if (at < _shelves.Children.Count && ReferenceEquals(((LiveShelf)_shelves.Children[at]).Model, rails[at])) continue;
            var held = _shelves.Children.FirstOrDefault(shelf => ReferenceEquals(((LiveShelf)shelf).Model, rails[at]));
            if (held != null) _shelves.Children.Remove(held);
            _shelves.Children.Insert(at, held ?? new LiveShelf(_context, rails[at], shelf =>
            {
                if (shelf.Filter.FavoritesOnly) _page.PickFavorites();
                else _page.PickCollection(shelf.Filter.CollectionId!);
            }));
        }
    }

    /// <summary>Two shelves of places, where the shelves will stand, while the counts that make them are on their way.</summary>
    private void DrawShelfPlaces(bool shown)
    {
        if (!shown)
        {
            if (_shelfPlaces != null) Children.Remove(_shelfPlaces);
            _shelfPlaces = null;
            return;
        }
        if (_shelfPlaces != null) return;
        _shelfPlaces = new StackPanel { Spacing = 24 };
        var height = LiveChannelCard.HeightFor(296, _context.TextScale, false);
        for (var shelf = 0; shelf < 2; shelf++)
        {
            var title = LiveSkeleton.Block(20);
            (title.Width, title.HorizontalAlignment, title.VerticalAlignment) = (160, HorizontalAlignment.Left, VerticalAlignment.Center);
            var name = new LiveSkeleton { Height = 36 };
            name.Children.Add(title);
            var cards = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 20, Padding = new(0, 2, 0, 4) };
            for (var card = 0; card < OnNowShelf.Placeholders; card++)
            {
                var place = new LiveChannelCard(_context) { Width = 296, Height = height };
                place.Show(null);
                cards.Children.Add(place);
            }
            // As wide as the page whatever it holds: a place past the edge is cut there.
            _shelfPlaces.Children.Add(new StackPanel
            {
                Spacing = 12,
                Children = { name, new ScrollViewer { Content = cards, HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, IsHitTestVisible = false, IsTabStop = false } },
            });
        }
        Children.Insert(1, _shelfPlaces);
    }

    private void DrawList(bool listed)
    {
        var searching = _model.Request.Search.Trim().Length > 0;
        if (_numbered != _model.Numbered || _context.Searching != searching)
        {
            (_numbered, _context.Numbered) = (_model.Numbered, _model.Numbered);
            if (_context.Searching != searching)
            {
                _context.Searching = searching;
                _list?.InvalidatePlaces();
            }
            _context.Version++;
        }
        if (_list == null || _listed != listed)
        {
            _listed = listed;
            _list = new LiveVirtualPanel(() => listed ? new LiveChannelRow(_context) : new LiveChannelCard(_context), (place, index) => ((LiveChannelCell)place).Show(_model.ItemAt(index)))
            {
                MinPlaceWidth = listed ? 0 : 232, ColumnGap = 20, RowGap = listed ? 0 : 28,
                PlaceHeight = width => listed ? LiveChannelRow.HeightFor(width, _context.TextScale, _context.Searching) : LiveChannelCard.HeightFor(width, _context.TextScale, _context.Searching),
            };
            _list.RangeChanged += _model.ShowRows;
            _listHost.Child = _list;
        }
        _list.Named(LiveStrings.Get("web.tv.view.onNow", "On Now"));
        _list.Count = _model.Count;
        _list.Refresh();
    }

    /// <summary>A view with no channel to show, and why, with its way out.</summary>
    internal static void ShowEmpty(LiveMessage message, LiveViewModel page)
    {
        var browse = page.Browse;
        void Say(string titleKey, string title, string bodyKey, string body, string? action = null, Action? press = null)
            => message.Show("tv", LiveStrings.Get(titleKey, title), LiveStrings.Get(bodyKey, body), action, press);

        if (browse.Search.Trim().Length > 0)
            Say("web.tv.search.empty.title", "No channels match your search", "web.tv.search.empty.body", "Try a channel name, a channel number, or a show on now or in the next 24 hours.",
                LiveStrings.Get("web.tv.search.clear", "Clear search"), () => page.SetSearch(""));
        else if (browse.Kind != null)
            Say("web.tv.typeFilter.empty.title", "Nothing of this type is on now", "web.tv.typeFilter.empty.body",
                "Channels appear here while they show a program of this type. Choose another type or show them all.", LiveStrings.Get("web.tv.typeFilter.all", "All types"), () => page.PickKind(null));
        else if (browse.Group != null && browse.Favorites)
            // The group may be full of channels: none of them is in the other choice.
            Say("web.tv.groups.emptyWith.title", "No channels match", "web.tv.groups.emptyWith.body", "No channel in this group is also in your favorites or the collection you chose.",
                LiveStrings.Get("web.tv.groups.all", "All groups"), page.ShowEveryGroup);
        else if (browse.Group != null)
            Say("web.tv.groups.empty.title", "No channels in this group", "web.tv.groups.empty.body", "Its channels may have moved to another group. Pick another group, or show all groups.",
                LiveStrings.Get("web.tv.groups.all", "All groups"), page.ShowEveryGroup);
        else if (browse.Favorites)
            Say("web.tv.guide.emptyFavorites.title", "No favorite channels", "web.tv.guide.emptyFavorites.body", "Mark a channel with the star and it shows here.");
        else if (browse.CollectionId != null)
            Say("web.tv.guide.emptyCollection.title", "No channels in this collection", "web.tv.guide.emptyCollection.body", "Pick another collection, or All.");
        else Say("web.tv.guide.empty.title", "No channels yet", "web.tv.guide.empty.body", "Channels an administrator sets up show here.");
    }

    /// <summary>A search the server refused cannot be asked again: it offers to clear it.</summary>
    internal static void ShowRefused(LiveMessage message, LiveViewModel page)
        => message.Show(null, LiveStrings.Get("web.tv.search.refused.title", "Silo can\u2019t search for that"), LiveStrings.Get("web.tv.search.refused.body", "Try a shorter name, or fewer words."),
            LiveStrings.Get("web.tv.search.clear", "Clear search"), () => page.SetSearch(""));

    private void DrawFailure(LiveMessage message)
    {
        if (_model.SearchRefused)
        {
            ShowRefused(message, _page);
            return;
        }
        message.Show(null, LiveStrings.Failure(_model.Error, LiveStrings.Get("web.tv.onNow.loadFailed", "Couldn\u2019t load what\u2019s on.")), null, LiveStrings.Get("common.tryAgain", "Try again"),
            () =>
            {
                if (_page.CollectionsError != null) _page.RetryCollections();
                _model.Retry();
            });
    }

    // ---- details -----------------------------------------------------------------------------------------------

    public void OpenDetails(TvOnNowItem item) => _details.Open(item);

    private void DrawDetails()
    {
        if (_details.Panel is not { } panel || XamlRoot == null)
        {
            _sheet?.Close();
            return;
        }
        if (_sheet == null)
        {
            // The card that opened the details can be gone when they close: a favorite turned off leaves its shelf.
            _sheet = new ProgramSheet(XamlRoot, _context, id => { CloseDetails(); _openTitle(id); }, () => FocusManager.FindFirstFocusableElement(this) as Control);
            _sheet.Closed += () =>
            {
                _sheet = null;
                _details.Close();
            };
            _sheet.View.Show(panel, _details.About, _details.Own);
            _sheet.Open();
            return;
        }
        _sheet.View.Show(panel, _details.About, _details.Own);
    }

    private void CloseDetails() => _sheet?.Close();

    public void Dispose()
    {
        ((ILiveView)this).Deactivate();
        _model.Changed -= Draw;
        _details.Changed -= DrawDetails;
        foreach (var shelf in _shelves.Children) ((LiveShelf)shelf).Retire();
        _details.Dispose();
        _model.Dispose();
    }
}
