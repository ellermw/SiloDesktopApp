using System.Collections.ObjectModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Markup;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.HomeOnNow;
using SiloPlayer.Core.Services.Tv;
using SiloPlayer.Helpers;
using SiloPlayer.Services;

namespace SiloPlayer.Controls;

/// <summary>
/// A Home row of what Live TV has on now (official <c>HomeOnNowRow</c>): its channels are read when the row comes within
/// 600 of the screen and again when a program on it ends while it is there. A row that had cards last time holds its
/// place with four empty cards; one that never had any takes no room until it does; one with no channels is not drawn.
/// </summary>
internal sealed class HomeOnNowRow : Grid, IHomeOnNowCardOwner
{
    private const double NearDistance = 600;
    private const double MostCardWidth = 296;
    private const int Placeholders = 4;
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(20);
    private static DataTemplate? s_slot;

    private readonly HomeOnNowHomeRows _rows;
    private readonly StackPanel _content = new() { Spacing = 12 };
    private readonly Grid _header = new() { ColumnSpacing = 12, MinHeight = 28 };
    private readonly TextBlock _title = new() { FontSize = 20, LineHeight = 28, LineStackingStrategy = LineStackingStrategy.BlockLineHeight, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1, TextReadingOrder = TextReadingOrder.DetectFromContent };
    private readonly SkeletonBox _titleSkeleton = new() { Width = 192, Height = 28, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Button _seeAll = new() { Background = null, BorderThickness = new Thickness(0), Padding = new Thickness(0), MinWidth = 0, MinHeight = 0, FontSize = 14, FontWeight = FontWeights.Medium, VerticalAlignment = VerticalAlignment.Bottom };
    private readonly Grid _body = new();
    private readonly ScrollViewer _scroller = new() { HorizontalScrollMode = ScrollMode.Disabled, VerticalScrollMode = ScrollMode.Disabled, TabFocusNavigation = Microsoft.UI.Xaml.Input.KeyboardNavigationMode.Local };
    private readonly ItemsRepeater _repeater = new();
    private readonly StackLayout _layout = new() { Orientation = Orientation.Horizontal, Spacing = 20 };
    private readonly CarouselRail _rail;
    private readonly StackPanel _placeholders = new() { Orientation = Orientation.Horizontal };
    private readonly StackPanel _error = new() { Orientation = Orientation.Horizontal, Spacing = 12, VerticalAlignment = VerticalAlignment.Top };
    private readonly TextBlock _errorText = new() { FontSize = 14, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
    private readonly Button _retry = new() { FontSize = 13 };
    private readonly ObservableCollection<string> _channels = [];
    private readonly Dictionary<string, HomeOnNowItem> _items = new(StringComparer.Ordinal);
    private DispatcherQueueTimer? _timer;
    private double _pageWidth = 1280;
    private double _cardWidth = MostCardWidth;
    private double _textHeight = HomeOnNowCard.TextHeight;
    private bool _near;
    private bool _active = true;

    internal HomeOnNowRow(HomeOnNowHomeRows rows, HomeOnNowFeed feed)
    {
        _rows = rows;
        Feed = feed;
        HorizontalAlignment = HorizontalAlignment.Left;
        AutomationProperties.SetAutomationId(this, "HomeOnNowRow");

        _title.Foreground = HomeOnNowCard.Theme("PrimaryTextBrush");
        AutomationProperties.SetHeadingLevel(_title, AutomationHeadingLevel.Level2);
        _header.ColumnDefinitions.Add(new ColumnDefinition());
        _header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _header.Children.Add(_titleSkeleton);
        _header.Children.Add(_title);
        Grid.SetColumn(_seeAll, 1);
        _seeAll.Foreground = HomeOnNowCard.Theme("SecondaryTextBrush");
        _seeAll.Resources["ButtonBackground"] = _seeAll.Resources["ButtonBackgroundPointerOver"] = _seeAll.Resources["ButtonBackgroundPressed"] = HomeOnNowCard.Fill(0, 0);
        _seeAll.Resources["ButtonForegroundPointerOver"] = _seeAll.Resources["ButtonForegroundPressed"] = HomeOnNowCard.Theme("PrimaryTextBrush");
        _seeAll.Click += (_, _) => SeeAll();
        _header.Children.Add(_seeAll);
        _content.Children.Add(_header);

        _repeater.Layout = _layout;
        _repeater.ItemTemplate = s_slot ??= (DataTemplate)XamlReader.Load(
            "<DataTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'><ContentControl IsTabStop='False'/></DataTemplate>");
        _repeater.ItemsSource = _channels;
        _repeater.ElementPrepared += (_, args) => Prepare((ContentControl)args.Element, args.Index);
        _scroller.Content = _repeater;
        _rail = new CarouselRail(_scroller, webUiEdges: true);
        _body.Children.Add(_rail);
        _body.Children.Add(_placeholders);
        _errorText.Text = HomeOnNowText.T("web.tv.onNow.loadFailed", "Couldn\u2019t load what\u2019s on.");
        _retry.Content = HomeOnNowText.T("common.retry", "Retry");
        _retry.Click += (_, _) => _ = _rows.RetryAsync(Feed, BackdropWidth);
        AutomationProperties.SetLiveSetting(_errorText, AutomationLiveSetting.Assertive);
        _error.Children.Add(_errorText);
        _error.Children.Add(_retry);
        _body.Children.Add(_error);
        _content.Children.Add(_body);
        Children.Add(_content);

        Feed.Changed += Render;
        EffectiveViewportChanged += OnViewport;
        Resize(_pageWidth);
    }

    internal HomeOnNowFeed Feed { get; }

    DateTimeOffset IHomeOnNowCardOwner.Now => _rows.Now + Feed.ServerOffset;
    TimeZoneInfo IHomeOnNowCardOwner.Zone => _rows.Zone;
    private string? ProfileId => _rows.Api.Client.CaptureIdentityContext().ProfileId;

    bool IHomeOnNowCardOwner.IsUnplayable(HomeOnNowChannel channel)
        => LiveChannelFindings.IsUnplayable(ProfileId, channel.Id, !string.IsNullOrEmpty(channel.Unplayable));

    private int BackdropWidth => (int)Math.Ceiling(_cardWidth * (XamlRoot?.RasterizationScale ?? 1));

    /// <summary>The cards follow the window: 296 wide, or 78% of a narrow one, with the gutters of the other rows.</summary>
    internal void Resize(double pageWidth)
    {
        if (double.IsNaN(pageWidth) || pageWidth <= 0) return;
        _pageWidth = pageWidth;
        Width = pageWidth;
        var viewport = WebUiViewport.Width(this, pageWidth);
        var gutter = viewport < 640 ? 16d : viewport < 1024 ? 24d : viewport < 1280 ? 40d : 48d;
        _cardWidth = Math.Min(MostCardWidth, Math.Floor(viewport * .78));
        _textHeight = Math.Ceiling(HomeOnNowCard.TextHeight * (App.Services.GetService<AccessibilityService>()?.TextScaleFactor ?? 1));
        _layout.Spacing = viewport < 1024 ? 16 : 20;
        _header.Margin = _error.Margin = new Thickness(gutter, 0, gutter, 0);
        _repeater.Margin = _placeholders.Margin = new Thickness(gutter, 0, gutter, 0);
        _placeholders.Spacing = _layout.Spacing;
        _rail.PageStep = _cardWidth + _layout.Spacing;
        Render();
    }

    private double CardHeight => Math.Round(_cardWidth * 9 / 16) + _textHeight;

    internal void Render()
    {
        var info = Feed.Info;
        // A place held for an undescribed row, a held or read row, or a failure to say.
        var drawn = info == null || !Feed.Gone && (Feed.Held || Feed.Failed || Feed.Items != null);
        _content.Visibility = drawn ? Visibility.Visible : Visibility.Collapsed;
        Margin = drawn ? new Thickness(0, 0, 0, 40) : new Thickness(0);
        if (!drawn)
        {
            _channels.Clear();
            _items.Clear();
            Schedule();
            return;
        }
        var title = info == null ? null : string.IsNullOrEmpty(info.Title) ? HomeOnNowText.T("web.home.rows.kinds.tvOnNow", "On Now") : info.Title;
        _titleSkeleton.Visibility = title == null ? Visibility.Visible : Visibility.Collapsed;
        _title.Visibility = title == null ? Visibility.Collapsed : Visibility.Visible;
        _title.Text = title ?? "";

        var seeAll = info != null && Feed.Items != null && Feed.Total > 0 && App.Services.GetService<ILivePage>() != null;
        _seeAll.Visibility = seeAll ? Visibility.Visible : Visibility.Collapsed;
        if (seeAll)
        {
            var count = Feed.Total.ToString("N0", AppStrings.FormatCulture);
            _seeAll.Content = HomeOnNowText.T("web.tv.onNow.seeAll", "See all " + count, ("count", count));
        }

        var failed = Feed.Failed;
        var waiting = !failed && Feed.Items == null;
        _error.Visibility = failed ? Visibility.Visible : Visibility.Collapsed;
        _placeholders.Visibility = waiting ? Visibility.Visible : Visibility.Collapsed;
        _rail.Visibility = !failed && !waiting ? Visibility.Visible : Visibility.Collapsed;
        // A held place keeps its height through a failure too, so nothing below moves.
        _body.Height = failed && !Feed.Held ? double.NaN : CardHeight;
        if (waiting) BuildPlaceholders();
        else _placeholders.Children.Clear();
        SyncCards(failed ? [] : Feed.Items ?? []);
        // A row described while it is already near reads at once: the viewport does not change again.
        if (_near) Evaluate();
    }

    private void BuildPlaceholders()
    {
        var picture = Math.Round(_cardWidth * 9 / 16);
        if (_placeholders.Children.Count == Placeholders && ((FrameworkElement)_placeholders.Children[0]).Width == _cardWidth) return;
        _placeholders.Children.Clear();
        for (var index = 0; index < Placeholders; index++)
        {
            var card = new StackPanel { Width = _cardWidth, Height = CardHeight, Spacing = 8 };
            card.Children.Add(new SkeletonBox { Width = _cardWidth, Height = picture, CornerRadius = new CornerRadius(12) });
            card.Children.Add(new SkeletonBox { Width = Math.Round(_cardWidth * .4), Height = 16, HorizontalAlignment = HorizontalAlignment.Left });
            card.Children.Add(new SkeletonBox { Width = Math.Round(_cardWidth * .8), Height = 20, HorizontalAlignment = HorizontalAlignment.Left });
            _placeholders.Children.Add(card);
        }
    }

    // The same channels stay in their cards: only what changed moves, and every realized card is refreshed in place.
    private void SyncCards(IReadOnlyList<HomeOnNowItem> items)
    {
        _items.Clear();
        var next = new List<string>();
        foreach (var item in items)
            if (_items.TryAdd(item.Channel.Id, item)) next.Add(item.Channel.Id);
        for (var index = _channels.Count - 1; index >= 0; index--)
            if (!_items.ContainsKey(_channels[index])) _channels.RemoveAt(index);
        for (var index = 0; index < next.Count; index++)
        {
            var current = _channels.IndexOf(next[index]);
            if (current < 0) _channels.Insert(index, next[index]);
            else if (current != index) _channels.Move(current, index);
        }
        Rebind();
    }

    /// <summary>Refreshes the cards on screen: their times, stars and marks.</summary>
    internal void Rebind()
    {
        for (var index = 0; index < _channels.Count; index++)
            if (_repeater.TryGetElement(index) is ContentControl slot) Prepare(slot, index);
    }

    private void Prepare(ContentControl slot, int index)
    {
        if (index < 0 || index >= _channels.Count || !_items.TryGetValue(_channels[index], out var item)) return;
        if (slot.Content is not HomeOnNowCard card) slot.Content = card = new HomeOnNowCard(this);
        card.SetWidth(_cardWidth, _textHeight);
        card.Bind(item);
    }

    private void OnViewport(FrameworkElement sender, EffectiveViewportChangedEventArgs args)
    {
        var view = args.EffectiveViewport;
        var near = !view.IsEmpty && view.Height > 0 && view.Y - NearDistance <= ActualHeight && view.Y + view.Height + NearDistance >= 0;
        if (near == _near) return;
        _near = near;
        if (near) Evaluate();
        else Schedule();
    }

    /// <summary>Stops the row while Home is not shown, and looks again when it is.</summary>
    internal void SetActive(bool active)
    {
        _active = active;
        if (active) Evaluate();
        else _timer?.Stop();
    }

    /// <summary>Reads the row when it is near the screen and out of date.</summary>
    internal void Evaluate()
    {
        if (!_active || !_near) return;
        if (_rows.NeedsRead(Feed) && !Minimized) _ = _rows.ReadItemsAsync(Feed, BackdropWidth);
        Schedule();
    }

    private static bool Minimized => App.MainWindowInstance?.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter
        { State: Microsoft.UI.Windowing.OverlappedPresenterState.Minimized };

    // One timer while cards are near the screen: every 20 s for their times, sooner when a program ends first.
    private void Schedule()
    {
        if (!_active || !_near || Feed.Items is not { Count: > 0 })
        {
            _timer?.Stop();
            return;
        }
        if (_timer == null)
        {
            _timer = DispatcherQueue.CreateTimer();
            _timer.IsRepeating = false;
            _timer.Tick += (_, _) => { Rebind(); Evaluate(); };
        }
        var wait = _rows.NextRead(Feed) - _rows.Now;
        _timer.Stop();
        _timer.Interval = wait <= TimeSpan.Zero || wait > Tick ? Tick : wait < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : wait;
        _timer.Start();
    }

    /// <summary>The row left the page for good.</summary>
    internal void Retire()
    {
        _active = false;
        _timer?.Stop();
        Feed.Changed -= Render;
        EffectiveViewportChanged -= OnViewport;
    }

    void IHomeOnNowCardOwner.Watch(HomeOnNowItem item) => _ = WatchAsync(item.Channel.Id);

    private async Task WatchAsync(string channelId)
    {
        if (App.Services.GetService<ILiveChannelPlayer>() is not { } player) return;
        try { await player.OpenAsync(new LiveChannelRequest(channelId, ProfileId)); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { App.Services.GetService<ToastService>()?.Error(ex, ex.DisplayMessage()); }
    }

    void IHomeOnNowCardOwner.ToggleFavorite(HomeOnNowItem item) => _ = ToggleFavoriteAsync(item.Channel.Id, !item.Channel.Favorite);

    private async Task ToggleFavoriteAsync(string channelId, bool favorite)
    {
        if (!await _rows.SetFavoriteAsync(channelId, favorite))
            App.Services.GetService<ToastService>()?.Error(HomeOnNowText.T("web.tv.favorite.saveFailed", "Couldn\u2019t update favorites."));
    }

    private void SeeAll()
    {
        if (Feed.Info is not { } info || App.Services.GetService<ILivePage>() is not { } page) return;
        page.Open(HomeOnNowSource.From(info.Source, info.CollectionId, info.Group).Browse(), ProfileId);
    }
}
