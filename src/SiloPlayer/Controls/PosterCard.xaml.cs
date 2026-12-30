using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.Views;

namespace SiloPlayer.Controls;

public sealed partial class PosterCard : UserControl, IMediaItemOwner
{
    private readonly UICustomizationService _uiCustomizationService;
    private bool _observingUICustomization;
    private ArtworkBindingOwner? _artworkOwner;
    private IDisposable? _artworkActivity;
    private bool _artworkSuspended;
    private EpisodeSpoilerPreferences? _spoilerPreferences;
    private bool? _spoilerArtworkHidden;
    private CardOverlayGeometry _overlayGeometry = CardOverlayGeometry.ForPoster(176);

    /// <summary>Square artwork, as the WebUI draws audiobook covers, instead of the upright 2:3 poster.</summary>
    public bool SquareArtwork
    {
        get => _squareArtwork;
        set
        {
            if (_squareArtwork == value) return;
            _squareArtwork = value;
            if (Width > 0) SetCatalogGridLayout(Width);
        }
    }
    private bool _squareArtwork;

    public void SetCatalogGridLayout(double width)
    {
        var safeWidth = Math.Max(SiloPlayer.Services.UICustomizationService.MinimumGridCardWidth, width);
        var posterHeight = SquareArtwork ? safeWidth : safeWidth * 1.5;
        // Repeater rows and cards must reserve the same caption space;
        // a shorter row clips the year/type line even when the card is taller.
        var captionHeight = _uiCustomizationService.CardCaptionHeight;
        var totalHeight = posterHeight + captionHeight;
        Width = safeWidth;
        Height = totalHeight;
        RootGrid.Width = safeWidth;
        RootGrid.Height = totalHeight;
        // An audiobook among posters draws its square cover at the top of the poster's frame, its caption directly
        // under it (official). The card keeps the frame's height, so a row or grid never changes height with it.
        PosterRow.Height = new GridLength(SectionRowShape.HasSquareCover(MediaItem?.Type) ? safeWidth : posterHeight);

        GrowArtwork();

        var geometry = CardOverlayGeometry.ForPoster(safeWidth - 2, App.Services.GetRequiredService<CardOverlayService>().Preset);
        if (geometry != _overlayGeometry)
        {
            _overlayGeometry = geometry;
            ApplyOverlayGeometry(refit: MediaItem is null);
            if (MediaItem is { } item)
                UpdateBadges(item);
        }
    }

    // refit: false where the badges are about to be replaced, so the outgoing ones are not fitted first.
    private void ApplyOverlayGeometry(bool refit = true)
    {
        SizeSelectionBadge();
        var overlays = App.Services.GetRequiredService<CardOverlayService>();
        WatchStatus.Update(MediaItem?.UserState, _overlayGeometry, showUnstarted: overlays.ShowUnstartedCountsFor(MediaItem));
        if (_badges == null) return;
        foreach (var host in new[] { OverlayTopLeft, OverlayTopRight, OverlayBottomLeft, OverlayBottomRight, OverlayLeftEdge, OverlayRightEdge })
        {
            host.Spacing = _overlayGeometry.StackGap;
            host.MaxWidth = Math.Max(0, Width - 2 * (1 + _overlayGeometry.EdgeInset));
            host.IsHitTestVisible = false;
        }

        // The XAML poster border is a sibling, so include its 1px inner edge.
        var edge = 1 + _overlayGeometry.EdgeInset;
        OverlayTopLeft.Margin = new Thickness(edge);
        OverlayTopRight.Margin = new Thickness(edge);
        OverlayBottomLeft.Margin = new Thickness(edge);
        OverlayBottomRight.Margin = new Thickness(edge);
        OverlayLeftEdge.Margin = OverlayRightEdge.Margin = new Thickness(edge);
        if (WatchStatus.Visibility == Visibility.Visible)
            OverlayTopLeft.MaxWidth = Math.Max(0, Width - 2 * edge - WatchStatus.ReservedWidth - _overlayGeometry.WatchGap);
        if (overlays.ManifestRevision < 25 && WatchStatus.Visibility == Visibility.Visible)
            OverlayTopRight.Margin = new Thickness(edge, Math.Max(edge, WatchStatus.BottomEdge + _overlayGeometry.StackGap), edge, edge);
        // Shown badges refit beside the mark; rail badges keep the inset their hosts chose.
        if (refit) _badges.UpdateGeometry();
    }

    private void ApplyActionGeometry(MediaItem? item = null)
    {
        var viewportWidth = XamlRoot?.Size.Width ?? 1280;
        // The controls follow the card's own width once it is known: grid cards can be far narrower than the window suggests.
        var quickActions = (QuickWatchedButton.Visibility == Visibility.Visible ? 1 : 0) + (QuickFavoriteButton.Visibility == Visibility.Visible ? 1 : 0);
        var (geometry, arrangement) = PosterActionGeometryFactory.Arrange(PosterActionGeometryFactory.Create(
            (item ?? MediaItem)?.ItemSource,
            _uiCustomizationService.CardPresentation.PosterSize,
            viewportWidth), double.IsFinite(Width) ? Width : ActualWidth, quickActions);

        QuickActions.Orientation = arrangement == PosterActionArrangement.Stacked ? Orientation.Vertical : Orientation.Horizontal;
        QuickActions.Visibility = arrangement == PosterActionArrangement.MenuOnly ? Visibility.Collapsed : Visibility.Visible;
        QuickActions.Spacing = geometry.Gap;
        QuickActions.Margin = new Thickness(geometry.EdgeInset);
        MoreButton.Margin = new Thickness(0, 0, geometry.EdgeInset, geometry.EdgeInset);
        foreach (var button in new[] { QuickWatchedButton, QuickFavoriteButton, MoreButton })
        {
            button.Width = geometry.TriggerSize;
            button.Height = geometry.TriggerSize;
        }
        QuickWatchedIcon.FontSize = geometry.IconSize;
        QuickFavoriteIcon.FontSize = geometry.IconSize;
        MoreIcon.FontSize = geometry.IconSize;
    }

    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _overlayLoadCts;
    private CancellationTokenSource? _playbackPrefetchCts;
    private bool _isKeyboardFocusWithin;
    private bool _quickActionPending;
    private bool _observingOverlayPreferences;

    public static readonly DependencyProperty MediaItemProperty =
        DependencyProperty.Register(
            nameof(MediaItem),
            typeof(MediaItem),
            typeof(PosterCard),
            new PropertyMetadata(null, OnMediaItemChanged));

    public MediaItem? MediaItem
    {
        get => (MediaItem?)GetValue(MediaItemProperty);
        set => SetValue(MediaItemProperty, value);
    }

    public event Action? MediaItemChanged;

    public static readonly DependencyProperty SelectionModeProperty =
        DependencyProperty.Register(nameof(SelectionMode), typeof(bool), typeof(PosterCard),
            new PropertyMetadata(false, OnSelectionStateChanged));

    public static readonly DependencyProperty IsSelectedProperty =
        DependencyProperty.Register(nameof(IsSelected), typeof(bool), typeof(PosterCard),
            new PropertyMetadata(false, OnSelectionStateChanged));

    public bool SelectionMode
    {
        get => (bool)GetValue(SelectionModeProperty);
        set => SetValue(SelectionModeProperty, value);
    }

    public bool IsSelected
    {
        get => (bool)GetValue(IsSelectedProperty);
        set => SetValue(IsSelectedProperty, value);
    }

    public event EventHandler? SelectionToggled;

    private static void OnSelectionStateChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is PosterCard card)
        {
            if (card.SelectionMode && card.IsSelected)
            {
                ((Border)card.FindName(nameof(SelectionBadge))).Visibility = Visibility.Visible;
                card.SizeSelectionBadge();
            }
            else if (card.SelectionBadge != null)
                card.SelectionBadge.Visibility = Visibility.Collapsed;
            if (card.MediaItem is { } item)
                card.UpdateQuickActionState(item);
        }
    }

    /// <summary>
    /// App-wide sort context consulted by PosterCard to choose its meta line.
    /// LibraryPage sets this before reloading cards so each card can render a
    /// sort-appropriate secondary line (e.g. IMDb rating when sorted by
    /// rating_imdb instead of "Year · SERIES"). Null / empty = default.
    /// </summary>
    public static string? CurrentSortKey { get; set; }

    public bool DeferImageLoading { get; set; }
    public bool DeferOverlayLoading { get; set; }
    public bool SuppressImageLoading { get; set; }
    internal Func<bool>? IsCurrentPresentation { get; set; }
    private DecodedArtworkCache.Key? _decodedArtworkKey;
    private readonly ArtworkReveal _reveal;

    public PosterCard()
    {
        this.InitializeComponent();
        _reveal = new ArtworkReveal(PosterReveal, PosterImage, ArtworkFallback);
        PosterImage.ImageOpened += (_, _) =>
        {
            _reveal.Opened();
            if (PosterImage.Source is Microsoft.UI.Xaml.Media.Imaging.BitmapImage bitmap)
                DecodedArtworkCache.Remember(_decodedArtworkKey, bitmap, this);
        };
        PosterImage.ImageFailed += (_, _) => { PosterImage.Source = null; _reveal.Hide(); ArtworkFallback.Visibility = Visibility.Visible; _ = ArtworkFallback.ShowThumbhashAsync(); };
        _uiCustomizationService = App.Services.GetRequiredService<UICustomizationService>();
        ApplyOverlayGeometry();
        ApplyActionGeometry();
        WatchStatus.Resized += () => ApplyOverlayGeometry();
        AppLocalization.Register(this, () =>
        {
            if (MediaItem is not { } item) return;
            if (item.UpcomingEvent is not null || item.Type == "episode") UpdateTitles(item);
            UpdateQuickActionState(item, refreshArtwork: false);
        });
        SizeChanged += (_, _) => ApplyActionGeometry();
        this.Loaded += (_, _) =>
        {
            if (_decodedArtworkKey is { } key && (key.Scale != DecodedArtworkCache.CardScale(this) || !DecodedArtworkCache.IsCurrent(key)))
            {
                _decodedArtworkKey = null;
                PosterImage.Source = null;
                _reveal.Hide();
            }
            // A bind can precede first attachment long enough to reach a stage gate.
            // Loaded owns retrying that missing source with the original binding owner.
            if (PosterImage.Source == null)
            {
                _loadCts?.Cancel(); _loadCts?.Dispose(); _loadCts = null;
                // Unloading invalidates an unfinished blur; restore it before activity can restart loading.
                if (!SuppressImageLoading && !DeferImageLoading && MediaItem is { } loadingItem &&
                    (!string.IsNullOrEmpty(loadingItem.PosterUrl) || !string.IsNullOrEmpty(loadingItem.BackdropUrl)))
                    ArtworkFallback.ShowLoadingThumbhash();
            }
            ArtworkViewport.ObserveAncestors(this);
            _artworkActivity?.Dispose();
            _artworkActivity = ArtworkViewport.ObserveActivity(this, SetArtworkActive);
            _spoilerPreferences = App.Services.GetService<EpisodeSpoilerPreferences>();
            if (_spoilerPreferences != null) { _spoilerPreferences.Changed -= SpoilersChanged; _spoilerPreferences.Changed += SpoilersChanged; }

            ObserveArtwork(MediaItem);
            RefreshAddedAgo();
            FollowAddedAgo();
            if (MediaItem is { } overlayItem)
                RefreshOverlayPreferences(overlayItem);
            if (!_observingOverlayPreferences) { _observingOverlayPreferences = true; App.Services.GetRequiredService<CardOverlayService>().Changed += OverlayPreferences_Changed; }
            if (!_observingUICustomization)
            {
                _observingUICustomization = true;
                _uiCustomizationService.Changed += UICustomization_Changed;
            }
            ApplyCardPresentation();
            // Cached pages retain their card controls across navigation. Their
            // Unloaded handler deliberately drops the decoded bitmap, so reload
            // the unchanged item when the card becomes live again.
            if (!_artworkSuspended && _loadCts == null &&
                PosterImage.Source == null &&
                !SuppressImageLoading &&
                !DeferImageLoading &&
                MediaItem is { } item)
            {
                _loadCts = new CancellationTokenSource();
                _ = LoadPosterAsync(item, _loadCts.Token);
            }
        };
        // When ItemsRepeater recycles the card out of the viewport, Unloaded
        // fires. Cancel any in-flight image download and release the decoded
        // BitmapImage so its pixel data can be garbage-collected instead of
        // piling up across 100k-scale libraries.
        this.Unloaded += (_, _) =>
        {
            if (IsLoaded) return;
            CancelOverlayLoad();
            _artworkActivity?.Dispose(); _artworkActivity = null;
            SetArtworkActive(false);
            if (_spoilerPreferences != null) _spoilerPreferences.Changed -= SpoilersChanged;
            _spoilerArtworkHidden = null;
            ObserveArtwork(null);
            FollowAddedAgo();
            if (_observingOverlayPreferences) { _observingOverlayPreferences = false; App.Services.GetRequiredService<CardOverlayService>().Changed -= OverlayPreferences_Changed; }
            if (_observingUICustomization)
            {
                _observingUICustomization = false;
                _uiCustomizationService.Changed -= UICustomization_Changed;
            }
            try { _loadCts?.Cancel(); } catch { }
            _loadCts?.Dispose();
            _loadCts = null;
            CancelPlaybackPrefetch();
            PosterImage.Source = null;
            _reveal.Hide();
            ThumbhashImage.Source = null;
            ArtworkFallback.Visibility = MediaItem == null ? Visibility.Collapsed : Visibility.Visible;
        };
        // Lazy context menu build — eager MediaItemMenu.Build() on every
        // UpdateContent was the single biggest per-recycle cost. Now we only
        // build the flyout when the user actually right-clicks (or long-
        // presses), which during fast library scroll saves ~8 MenuFlyoutItem
        // constructions + closures per recycled card.
        this.ContextRequested += PosterCard_ContextRequested;
    }

    private void OverlayPreferences_Changed() => DispatcherQueue.TryEnqueue(() => { if (MediaItem is {} item) { UpdateQuickActionState(item); UpdateBadges(item); } });

    private void UICustomization_Changed(object? sender, EventArgs e)
        => DispatcherQueue.TryEnqueue(ApplyCardPresentation);

    private void ApplyCardPresentation()
    {
        TitleText.Visibility = Visibility.Visible;
        EpisodeTitleText.Visibility = !string.IsNullOrWhiteSpace(EpisodeTitleText.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
        SubtitleText.Visibility = !string.IsNullOrWhiteSpace(SubtitleText.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (Width > 0)
            SetCatalogGridLayout(Width);
        ApplyActionGeometry();
    }

    private void PosterCard_ContextRequested(UIElement sender, Microsoft.UI.Xaml.Input.ContextRequestedEventArgs args)
    {
        if (MediaItem is not { } item || item.Type == "box_set") return;
        var flyout = MediaItemMenu.Build(
            item,
            MediaItemMenu.SurfaceFor(item),
            stateChanged: () => UpdateQuickActionState(item), owner: this);
        if (args.TryGetPosition(this, out var pos))
        {
            flyout.ShowAt(this, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = pos });
        }
        else
        {
            flyout.ShowAt(this);
        }
        args.Handled = true;
    }

    private static void OnMediaItemChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not PosterCard card) return;
        card._artworkOwner = ArtworkBindingOwner.Capture();
        if (!ReferenceEquals(e.OldValue, e.NewValue)) card.MediaItemChanged?.Invoke();

        card.ObserveArtwork(card.IsLoaded ? e.NewValue as MediaItem : null);

        if (e.NewValue is MediaItem item)
        {
            card.UpdateContent(item);
        }
        else
        {
            card.ShowPlaceholder();
        }
    }

    private bool ShowsAddedAgo => MediaItem is { UpcomingEvent: null } item && MediaItemCardActions.ShowsAddedAgo(item, CurrentSortKey);

    private void FollowAddedAgo() => AddedAgoClock.Follow(this, IsLoaded && ShowsAddedAgo, RefreshAddedAgo);

    private void RefreshAddedAgo()
    {
        if (!ShowsAddedAgo) return;
        var text = MediaItemCardActions.CardSubtitle(MediaItem!, CurrentSortKey);
        if (SubtitleText.Text != text) SubtitleText.Text = text;
    }

    private MediaItem? _artworkItem;

    private void ObserveArtwork(MediaItem? item)
    {
        if (ReferenceEquals(_artworkItem, item)) return;
        if (_artworkItem != null) _artworkItem.ArtworkUrlsChanged -= OnArtworkUrlsChanged;
        _artworkItem = item;
        if (_artworkItem != null) _artworkItem.ArtworkUrlsChanged += OnArtworkUrlsChanged;
    }

    private void OnArtworkUrlsChanged(object? sender, EventArgs e)
    {
        if (!IsLoaded || !ReferenceEquals(sender, MediaItem) || SuppressImageLoading || DeferImageLoading) return;
        if (PosterImage.Source != null) { GrowArtwork(); return; }
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = new CancellationTokenSource();
        _ = LoadPosterAsync(MediaItem!, _loadCts.Token);
    }

    private void ShowPlaceholder()
    {
        CancelOverlayLoad();
        FollowAddedAgo();
        if (_aggregateUnavailable) { _aggregateUnavailable = false; Visibility = Visibility.Visible; }
        if (_ordinaryCardContent != null) Content = _ordinaryCardContent;
        IsTabStop = true;
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;

        TitleText.Text = "";
        EpisodeTitleText.Text = "";
        EpisodeTitleText.Visibility = Visibility.Collapsed;
        SubtitleText.Text = "";
        ArtworkFallback.Reset(null);
        ArtworkFallback.Visibility = Visibility.Collapsed;
        PosterImage.Source = null;
        _reveal.Hide();
        ThumbhashImage.Source = null;
        RevealCardActions(false);
        // A recycled card gives up the square cover of the audiobook it showed.
        if (Width > 0) SetCatalogGridLayout(Width);
        QuickWatchedButton.Visibility = Visibility.Collapsed;
        QuickFavoriteButton.Visibility = Visibility.Collapsed;
        _badges?.Clear();
        WatchStatus.Update(null, _overlayGeometry);
    }

    private CardBadgeHosts? _badges;

    private void ClearOverlayPanels() => _badges?.Hide();

    private UIElement? _ordinaryCardContent;
    private bool _preserveArtworkOnUpdate, _aggregateUnavailable;
    /// <summary>Rebind refreshed member data without discarding unchanged artwork or focus.</summary>
    public void RefreshItem(MediaItem item)
    {
        var old = MediaItem;
        _preserveArtworkOnUpdate = old != null && item.Type == "movie" && old.ContentId == item.ContentId && old.Type == item.Type
            && LibraryPosterBinding.IsSameArtwork(old.PosterUrl, item.PosterUrl) && old.PosterThumbhash == item.PosterThumbhash
            && LibraryPosterBinding.IsSameArtwork(old.BackdropUrl, item.BackdropUrl) && old.BackdropThumbhash == item.BackdropThumbhash;
        try { MediaItem = item; }
        finally { _preserveArtworkOnUpdate = false; }
    }

    private void UpdateTitles(MediaItem item)
    {
        TitleText.Text = MediaItemDisplayText.BuildTitle(item);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(this, TitleText.Text);
        var secondaryTitle = item.UpcomingEvent is { } upcoming
            ? MediaItemCardActions.UpcomingSubtitle(upcoming)
            : MediaItemDisplayText.BuildEpisodeTitle(item, DateTimeDisplay.EpisodeAirDate(item.EpisodeLabels, item.AirDate));
        EpisodeTitleText.Text = secondaryTitle ?? "";
        EpisodeTitleText.Visibility = string.IsNullOrWhiteSpace(secondaryTitle)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void UpdateContent(MediaItem item)
    {
        CancelOverlayLoad();
        _ordinaryCardContent ??= Content;
        if (_aggregateUnavailable) { _aggregateUnavailable = false; Visibility = Visibility.Visible; }
        if (item.Type == "box_set")
        {
            _loadCts?.Cancel(); _loadCts?.Dispose(); _loadCts = null;
            CancelPlaybackPrefetch();
            if (item.BoxSet is not {} summary || string.IsNullOrWhiteSpace(summary.Id) || string.IsNullOrWhiteSpace(summary.LibraryId))
            {
                // An aggregate without a destination is not an empty, focusable button.
                Content = null; IsTabStop = false; _aggregateUnavailable = true; Visibility = Visibility.Collapsed;
                return;
            }
            var aggregate = new BoxSetCard();
            aggregate.SetSummary(summary, item.PosterUrl, item.PosterThumbhash);
            aggregate.Invoked += set => App.Services.GetRequiredService<NavigationService>().Navigate<BoxSetPage>(new BoxSetNavigationArgs(set.Id, set.LibraryId));
            IsTabStop = false;
            Content = aggregate;
            return;
        }
        Content = _ordinaryCardContent;
        IsTabStop = true;
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;

        // Right-click flyout is built lazily by PosterCard_ContextRequested —
        // building ~8 MenuFlyoutItems per card-recycle was the biggest scroll
        // stall in large libraries.

        UpdateTitles(item);

        // Build subtitle line — sort-driven. When the hosting surface (Library,
        // Search, etc.) has sorted by a specific key, surface that key's value
        // so the meta line matches what the user is looking at.
        SiloPlayer.Controls.MediaItemCardActions.BindText(SubtitleText, "Text", element => element.Text = ReferenceEquals(MediaItem, item) ? (item.UpcomingEvent is { } upcomingSchedule
            ? MediaItemCardActions.UpcomingSchedule(upcomingSchedule)
            : MediaItemCardActions.CardSubtitle(item, CurrentSortKey)) : SubtitleText.Text);
        FollowAddedAgo();
        // Retire the old bitmap before ApplyCardPresentation can try to grow it using this bind's token.
        string? imageUrl = !string.IsNullOrEmpty(item.PosterUrl) ? item.PosterUrl : item.BackdropUrl;
        if (!_preserveArtworkOnUpdate)
        {
            _reveal.Hide();
            ThumbhashImage.Source = null;
            _decodedArtworkKey = null;
            PosterImage.Source = null;
            ArtworkFallback.Reset(item.Type, !string.IsNullOrWhiteSpace(item.PosterUrl) ? item.PosterThumbhash : item.BackdropThumbhash);
            if (SuppressImageLoading || string.IsNullOrEmpty(imageUrl)) ArtworkFallback.Visibility = Visibility.Visible;
            // While the poster loads, its blurred thumbhash shows; without one, the empty frame does.
            else if (!ArtworkFallback.ShowLoadingThumbhash()) ArtworkFallback.Visibility = Visibility.Collapsed;
            if (string.IsNullOrEmpty(imageUrl)) _ = ArtworkFallback.ShowThumbhashAsync();
        }

        ApplyCardPresentation();
        ApplyActionGeometry(item);
        // This bind owns the artwork load below; action updates must not replace its token.
        UpdateQuickActionState(item, refreshArtwork: false);

        if (DeferOverlayLoading)
        {
            ClearOverlayPanels();
        }
        else
        {
            RefreshOverlayPreferences(item, refreshArtwork: false);
        }

        if (SuppressImageLoading)
        {
            return;
        }

        if (DeferImageLoading)
        {
            return;
        }

        if (!_preserveArtworkOnUpdate || (PosterImage.Source == null && !string.IsNullOrEmpty(imageUrl)))
            _ = LoadPosterAsync(item, ct);
        else GrowArtwork(); // The kept picture may have come back in a wider size.
    }

    private void CancelOverlayLoad()
    {
        _overlayLoadCts?.Cancel();
        _overlayLoadCts?.Dispose();
        _overlayLoadCts = null;
    }

    private void RefreshOverlayPreferences(MediaItem item, bool refreshArtwork = true)
    {
        if (DeferOverlayLoading || _artworkOwner?.IsCurrent == false) return;
        UpdateQuickActionState(item, refreshArtwork);
        UpdateBadges(item);
        var service = App.Services.GetRequiredService<CardOverlayService>();
        if (service.IsLoaded || _overlayLoadCts != null) return;
        // Overlay waits belong to the bind, not artwork retries or activity changes.
        _overlayLoadCts = new CancellationTokenSource();
        _ = EnsureBadgesLoadedAsync(item, _overlayLoadCts.Token, refreshArtwork);
    }

    private async Task EnsureBadgesLoadedAsync(MediaItem item, CancellationToken ct, bool refreshArtwork)
    {
        try
        {
            var service = App.Services.GetRequiredService<CardOverlayService>();
            // Retiring one card must not cancel the shared service initialization.
            await service.EnsureLoadedAsync().WaitAsync(ct);
            if (!ct.IsCancellationRequested && ReferenceEquals(MediaItem, item) &&
                !DeferOverlayLoading && _artworkOwner?.IsCurrent != false)
            {
                UpdateQuickActionState(item, refreshArtwork);
                UpdateBadges(item);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch { }
    }

    /// <summary>Refreshes mutable profile state without reloading the poster.</summary>
    public void RefreshState()
    {
        RefreshSpoilerArtwork();
        if (MediaItem is not { } item) return;
        WatchStatus.Update(item.UserState, _overlayGeometry,
            showUnstarted: App.Services.GetRequiredService<CardOverlayService>().ShowUnstartedCountsFor(item));
        SiloPlayer.Controls.MediaItemCardActions.BindText(SubtitleText, "Text", element => element.Text = ReferenceEquals(MediaItem, item) ? (item.UpcomingEvent is { } upcoming
            ? MediaItemCardActions.UpcomingSchedule(upcoming)
            : MediaItemCardActions.CardSubtitle(item, CurrentSortKey)) : SubtitleText.Text);
        FollowAddedAgo();
        if (!DeferOverlayLoading)
            UpdateBadges(item);
    }

    /// <summary>
    /// Shows the corner overlay badges for the given item, using prefs from
    /// <see cref="Services.CardOverlayService"/> (see <see cref="CardBadgeHosts.For"/>).
    /// Unchanged badges are kept, so re-realizing or refreshing a card creates no XAML.
    /// </summary>
    private void UpdateBadges(MediaItem item)
    {
        var service = App.Services.GetRequiredService<Services.CardOverlayService>();
        _overlayGeometry = CardOverlayGeometry.ForPoster(Width - 2, service.Preset);
        var badges = CardBadgeHosts.For(item, service, _overlayGeometry.Scale, statusAndManga: true, upcoming: true);
        if (badges.Count > 0) _badges ??= CardBadgeHosts.Load(this);
        ApplyOverlayGeometry(refit: false);
        _badges?.Show(badges);
    }

    /// <summary>
    /// One pill-shaped overlay badge. All overlays share the same dark glass
    /// style (rgba(0,0,0,0.6) + white/15 border + uppercase white text) —
    /// matches webui BADGE_CLASS + BADGE_STYLE from lib/cardOverlays.ts.
    /// Uniform styling is critical for legibility over bright posters;
    /// earlier resolution-only accent style meant HDR/Audio/Release/etc.
    /// were invisible on light backdrops.
    /// </summary>
    internal static Border BuildBadge(string text, string overlayId, Services.OverlayItemConfig config, string preset, double scale = 1)
        => OverlayBadgeRenderer.Build(text, overlayId, config, preset, scale);

    internal static Border BuildAdvancedBadge(string text, string overlayId, Services.OverlayItemConfig config, string preset, double scale = 1,
        OverlayStyle? style = null, string? valueKey = null, CardOverlayService? images = null)
        => OverlayBadgeRenderer.Build(text, overlayId, config, preset, scale, style, valueKey, images);

    // Global BitmapImage instantiation lock. The NATIVE decoder invoked by
    // BitmapImage(UriSource) appears to serialize on a shared mutex inside
    // WinUI composition. When 30+ cards try to create BitmapImages at once,
    // the contention spikes UI-thread time to multi-second bursts. Serialize
    // to one at a time across all cards. Creation itself is cheap; the
    // actual decode happens async in native code regardless.
    private static readonly SemaphoreSlim s_bitmapCreateLock = ArtworkDecodeGate.BitmapCreateLock;
    private static readonly SemaphoreSlim s_imageLoadLock = new(10);

    private bool HideEpisodeArtwork(MediaItem item)
    {
        var selectedPoster = !string.IsNullOrEmpty(item.PosterUrl);
        return EpisodeSpoilerPolicy.HideImage(item.Type, selectedPoster ? item.PosterIsEpisodeStill : item.BackdropIsEpisodeStill,
            item.UserState?.Played, item.UserState?.IsInProgress, item.PositionSeconds, _spoilerPreferences?.HideImages == true);
    }

    private void SpoilersChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(RefreshSpoilerArtwork);
    private void RefreshSpoilerArtwork()
    {
        if (SuppressImageLoading || DeferImageLoading) return;
        if (!IsLoaded || MediaItem is not { Type: "episode" } item) return;
        var hidden = HideEpisodeArtwork(item);
        if (_spoilerArtworkHidden == hidden) return;
        _spoilerArtworkHidden = hidden;
        PosterImage.Source = null;
        _loadCts?.Cancel(); _loadCts?.Dispose(); _loadCts = new();
        _ = LoadPosterAsync(item, _loadCts.Token);
    }

    private void SetArtworkActive(bool active)
    {
        if (_artworkSuspended == !active) return;
        _artworkSuspended = !active;
        _loadCts?.Cancel(); _loadCts?.Dispose(); _loadCts = null;
        if (active && IsLoaded && PosterImage.Source == null && !SuppressImageLoading && !DeferImageLoading && MediaItem is { } item)
        {
            _loadCts = new();
            _ = LoadPosterAsync(item, _loadCts.Token);
        }
        else if (active) GrowArtwork(); // a larger decode may have been interrupted
    }

    // The larger decode on its way, if one is: its width, its address and the load that owns it.
    private (int Width, string Url, CancellationToken Load)? _growing;

    // The card outgrew its artwork, or a refresh brought the artwork in a wider size: decode again. The picture and
    // its key stay until the replacement is on screen, so an interrupted decode is simply asked for again.
    private void GrowArtwork()
    {
        if (_artworkSuspended || _decodedArtworkKey is not { } decoded || PosterImage.Source == null || MediaItem is not { } item) return;
        var url = !string.IsNullOrEmpty(item.PosterUrl) ? item.PosterUrl : item.BackdropUrl;
        var width = ArtworkDecodeWidth(item);
        // A narrower size never replaces the one on screen.
        if (string.IsNullOrEmpty(url) || ArtworkRungs.IsWider(url, decoded.Url)
            || width <= decoded.DecodeWidth && !IsSharperThanShown(url, width)) return;
        if (_growing is { } coming && coming.Width >= width && coming.Url == url && !coming.Load.IsCancellationRequested) return;
        _loadCts?.Cancel(); _loadCts?.Dispose(); _loadCts = new();
        _growing = (width, url, _loadCts.Token);
        _ = LoadPosterAsync(item, _loadCts.Token, replacing: true);
    }

    private bool IsSharperThanShown(string url, int width)
        => ArtworkRungs.IsSharper(_decodedArtworkKey?.Url, url, width * (XamlRoot?.RasterizationScale ?? 1));

    // Posters decode for the card drawn; ordinary cards keep their 200. A backdrop standing in for a poster is
    // wider than the frame, so it keeps 200 rather than being scaled up.
    private int ArtworkDecodeWidth(MediaItem item)
        => string.IsNullOrEmpty(item.PosterUrl) || !double.IsFinite(Width) || Width <= 0
            ? 200
            : LibraryPosterBinding.CardDecodeWidth(Width);

    private async Task LoadPosterAsync(MediaItem item, CancellationToken ct, bool replacing = false)
    {
        if (_artworkSuspended || _artworkOwner?.IsCurrent == false) return;
        var imageUrl = !string.IsNullOrEmpty(item.PosterUrl) ? item.PosterUrl : item.BackdropUrl;
        if (string.IsNullOrEmpty(imageUrl)) return;

        try
        {
            var imageService = App.Services.GetRequiredService<ImageService>();
            var imageClient = App.Services.GetService<SiloPlayer.Core.Api.SiloApiClient>();
            var identity = imageClient?.CaptureIdentityContext();
            _spoilerPreferences ??= App.Services.GetService<EpisodeSpoilerPreferences>();
            if (item.Type == "episode" && _spoilerPreferences != null) await _spoilerPreferences.EnsureLoadedAsync(ct);
            if (identity is { } capturedIdentity && !imageClient!.IsCurrentIdentityContext(capturedIdentity)) return;
            var hidden = HideEpisodeArtwork(item);
            var key = DecodedArtworkCache.Capture(imageService, imageClient, imageUrl, ArtworkDecodeWidth(item), hidden, scale: DecodedArtworkCache.CardScale(this));
            if (ct.IsCancellationRequested || !ReferenceEquals(item, MediaItem)) return;
            if (DecodedArtworkCache.TryGet(key, out var cached))
            {
                var replaced = replacing ? _decodedArtworkKey : null;
                _decodedArtworkKey = key; _spoilerArtworkHidden = hidden;
                PosterImage.Source = cached; _reveal.Reveal(decoded: true);
                DecodedArtworkCache.Forget(replaced, key);
                return;
            }
            // Short grace window: skip transient recycle churn without making
            // the visible page wait noticeably before poster fetches begin.
            await Task.Delay(60, ct);
            await ArtworkViewport.WaitAsync(this, ct);
            if (ct.IsCancellationRequested || !ReferenceEquals(item, MediaItem) || !DecodedArtworkCache.IsCurrent(key)) return;

            var httpClient = App.Services.GetRequiredService<HttpClient>();
            var imageType = !string.IsNullOrEmpty(item.PosterUrl) ? "poster" : "backdrop";

            await ArtworkViewport.EnterDecodeAsync(this, s_imageLoadLock, ct);
            (string? Path, byte[]? Bytes) artwork;
            try
            {
                if (!DecodedArtworkCache.IsCurrent(key)) return;
                // Measure artwork work, not the grace period, viewport wait or fetch queue.
                if (!replacing) _reveal.Begin();
                artwork = await imageService.GetImageDiskPathOrBytesAsync(
                    item.ContentId, imageType, imageUrl, httpClient, ct);
            }
            finally
            {
                s_imageLoadLock.Release();
            }

            if (ct.IsCancellationRequested || !ReferenceEquals(item, MediaItem)) return;
            await ArtworkViewport.WaitAsync(this, ct);
            if (!DecodedArtworkCache.IsCurrent(key)) return;
            if (artwork is (null, null)) { if (!replacing) await ArtworkFallback.ShowThumbhashAsync(); return; }
            // A replacement is decoded from its bytes: it is complete when assigned, so the old picture never blanks.
            if (replacing && artwork.Path is { } path) artwork = (null, await File.ReadAllBytesAsync(path, ct));

            _spoilerPreferences ??= App.Services.GetService<EpisodeSpoilerPreferences>();
            if (item.Type == "episode" && _spoilerPreferences != null) await _spoilerPreferences.EnsureLoadedAsync(ct);
            var currentHidden = HideEpisodeArtwork(item);
            var gate = new ArtworkDecodeGate(this,
                () => IsLoaded && !_artworkSuspended && ReferenceEquals(item, MediaItem) && DecodedArtworkCache.IsCurrent(key), s_bitmapCreateLock);
            var stages = gate.ForPipelineStages();
            while (true)
            {
                Microsoft.UI.Xaml.Media.Imaging.BitmapImage? bitmapImage = null;
                try
                {
                    // Preserve the one-pipeline bound, including progressive presentation.
                    // Stage checks unwind on motion; only the next attempt waits, after
                    // disposing native resources and releasing this outer decoder lease.
                    using var pipeline = await gate.EnterAsync(ct);
                    // Recycled cards can receive their new layout after the initial cache lookup.
                    var decodeWidth = ArtworkDecodeWidth(item);
                    if (replacing)
                    {
                        if (_decodedArtworkKey is { } shown && decodeWidth <= shown.DecodeWidth && !IsSharperThanShown(imageUrl, decodeWidth)) return;
                        _growing = (decodeWidth, imageUrl, ct);
                    }
                    bitmapImage = await EpisodeSpoilerArtwork.LoadAsync(artwork, decodeWidth, currentHidden, ct, stages);
                    using var presentation = await stages.EnterAsync(ct);
                    var replaced = replacing ? _decodedArtworkKey : null;
                    _decodedArtworkKey = DecodedArtworkCache.Capture(imageService, imageClient, imageUrl, decodeWidth, currentHidden, scale: XamlRoot?.RasterizationScale ?? 0);
                    _spoilerArtworkHidden = currentHidden;
                    PosterImage.Source = bitmapImage;
                    DecodedArtworkCache.Remember(_decodedArtworkKey, bitmapImage, this);
                    DecodedArtworkCache.Forget(replaced, _decodedArtworkKey);
                    // Stream-backed images finished SetSourceAsync before assignment; ImageOpened may not fire.
                    // Other artwork reveals at once when quick, or fades in when the card waited for it.
                    _reveal.Reveal(decoded: replacing || currentHidden || artwork.Bytes != null);
                    GrowArtwork(); // The card may have widened during the decode itself.
                    return;
                }
                catch (ArtworkDecodeGate.MotionDeferredException)
                {
                    // Restart after settling, never retain a partial decode.
                }
                finally { bitmapImage = null; }
            }
        }
        catch (OperationCanceledException) { }
        catch { if (!replacing && !ct.IsCancellationRequested && ReferenceEquals(item, MediaItem)) await ArtworkFallback.ShowThumbhashAsync(); }
        finally { if (_growing?.Load == ct) _growing = null; }
    }

    private void OnCardTapped(object sender, TappedRoutedEventArgs e)
    {
        if (ActivateCard())
            e.Handled = true;
    }

    private void OnCardKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!ReferenceEquals(FocusManager.GetFocusedElement(XamlRoot), this))
            return;
        if (e.Key is not (Windows.System.VirtualKey.Enter or Windows.System.VirtualKey.Space))
            return;
        e.Handled = ActivateCard();
    }

    private bool ActivateCard()
    {
        if (MediaItem == null || IsCurrentPresentation?.Invoke() == false) return false;

        if (MediaItem.Type == "box_set")
        {
            if (MediaItem.BoxSet is not {} set || string.IsNullOrWhiteSpace(set.Id) || string.IsNullOrWhiteSpace(set.LibraryId)) return false;
            App.Services.GetRequiredService<NavigationService>().Navigate<BoxSetPage>(new BoxSetNavigationArgs(set.Id, set.LibraryId));
            return true;
        }
        if (SelectionMode)
        {
            IsSelected = !IsSelected;
            SelectionToggled?.Invoke(this, EventArgs.Empty);
            return true;
        }

        var libraryId = MediaNavigationContext.LibraryId(this);
        App.Services.GetRequiredService<ItemDetailPrefetchCache>().Prefetch(MediaItem.ContentId, libraryId);

        App.Services.GetRequiredService<NavigationService>()
            .Navigate<ItemDetailPage>(MediaNavigationContext.Detail(MediaItem.ContentId, libraryId));
        return true;
    }

    // Hover animations are deferred: only fire if the pointer stays over the
    // card for longer than the debounce. Fast scroll-through (where the
    // pointer sweeps across many cards in <80ms each) cancels before any
    // animation is created, avoiding a storm of ~7 DoubleAnimations per card
    // that was freezing the UI thread for seconds at a time.
    private DispatcherTimer? _hoverEnterTimer;
    private bool _hoverActive;

    private void OnPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        QueuePlaybackPrefetch();
        if (!CardPointerInteractionPolicy.ShouldRevealHoverActions(
                e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Touch))
            return;

        _hoverEnterTimer?.Stop();
        _hoverEnterTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
        _hoverEnterTimer.Tick += (_, _) =>
        {
            _hoverEnterTimer?.Stop();
            _hoverEnterTimer = null;
            _hoverActive = true;
            PosterBackground.Background = (Microsoft.UI.Xaml.Media.Brush)
                Application.Current.Resources["SurfaceHoverBrush"];
            RevealCardActions(true);
            AnimateHover(scale: 1.06, translateY: -4.0, brightenOpacity: 1.0);
        };
        _hoverEnterTimer.Start();
    }

    private void OnPointerExited(object sender, PointerRoutedEventArgs e)
    {
        CancelPlaybackPrefetch();
        // If the pointer never stayed long enough to commit a hover, just
        // cancel the pending timer — nothing to animate back.
        _hoverEnterTimer?.Stop();
        _hoverEnterTimer = null;
        if (!_hoverActive) return;
        _hoverActive = false;
        PosterBackground.Background = (Microsoft.UI.Xaml.Media.Brush)
            Application.Current.Resources["CardBackgroundBrush"];
        if (!_isKeyboardFocusWithin)
            RevealCardActions(false);
        AnimateHover(scale: 1.0, translateY: 0.0, brightenOpacity: 0.0);
    }

    private async void QueuePlaybackPrefetch()
    {
        var item = MediaItem;
        if (item == null || item.Type == "box_set" || SelectionMode || IsCurrentPresentation?.Invoke() == false)
            return;

        CancelPlaybackPrefetch();
        _playbackPrefetchCts = new CancellationTokenSource();
        var ct = _playbackPrefetchCts.Token;
        try
        {
            // Avoid turning fast pointer travel across a dense catalog into
            // playback API traffic. A deliberate hover is early enough to hide
            // the watch-detail request behind the user's decision time.
            await Task.Delay(140, ct);
            if (!ct.IsCancellationRequested && ReferenceEquals(MediaItem, item) && IsCurrentPresentation?.Invoke() != false)
            {
                // Warm the same library scope the click will navigate with.
                var libraryId = MediaNavigationContext.LibraryId(this);
                App.Services.GetRequiredService<ItemDetailPrefetchCache>()
                    .Prefetch(item.ContentId, libraryId);
                if (item.Type is not ("movie" or "episode" or "audiobook"))
                    return;
                App.Services.GetRequiredService<PlayerService>()
                    .PrefetchWatchDetail(item.ContentId, libraryId);
            }
        }
        catch (OperationCanceledException) { }
    }

    private void CancelPlaybackPrefetch()
    {
        try { _playbackPrefetchCts?.Cancel(); } catch { }
        _playbackPrefetchCts?.Dispose();
        _playbackPrefetchCts = null;
    }

    private void MoreButton_Tapped(object sender, TappedRoutedEventArgs e)
    {
        e.Handled = true;
    }

    private void MoreButton_GotFocus(object sender, RoutedEventArgs e)
    {
        RevealCardActions(true);
    }

    private void MoreButton_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!_hoverActive && !_isKeyboardFocusWithin)
            RevealCardActions(false);
    }

    private void MoreButton_Click(object sender, RoutedEventArgs e)
    {
        if (MediaItem is not { } item)
            return;

        var flyout = MediaItemMenu.Build(
            item,
            MediaItemMenu.SurfaceFor(item),
            stateChanged: () => UpdateQuickActionState(item), owner: this);
        flyout.ShowAt(MoreButton, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions
        {
            Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.TopEdgeAlignedRight,
        });
    }

    private async void QuickWatchedButton_Click(object sender, RoutedEventArgs e)
    {
        var item = MediaItem;
        if (item == null || _quickActionPending) return;

        _quickActionPending = true;
        SetQuickActionsEnabled(false);
        try
        {
            var operation = MediaItemCardActions.ToggleWatchedAsync(item);
            UpdateQuickActionState(item);
            await operation;
            if (ReferenceEquals(MediaItem, item))
                UpdateQuickActionState(item);
        }
        finally
        {
            _quickActionPending = false;
            SetQuickActionsEnabled(true);
        }
    }

    private async void QuickFavoriteButton_Click(object sender, RoutedEventArgs e)
    {
        var item = MediaItem;
        if (item == null || _quickActionPending) return;

        _quickActionPending = true;
        SetQuickActionsEnabled(false);
        try
        {
            var operation = MediaItemCardActions.ToggleFavoriteAsync(item);
            UpdateQuickActionState(item);
            await operation;
            if (ReferenceEquals(MediaItem, item))
                UpdateQuickActionState(item);
        }
        finally
        {
            _quickActionPending = false;
            SetQuickActionsEnabled(true);
        }
    }

    // 34px with a 10px margin on an ordinary card; smaller on a narrow one, so it stays on the artwork.
    private void SizeSelectionBadge()
    {
        if (SelectionBadge is not { } badge) return;
        var artwork = _overlayGeometry.Scale * CardOverlayGeometry.PosterReferenceWidth;
        var size = Math.Round(Math.Clamp(artwork * .3, 20, 34));
        badge.Width = badge.Height = size;
        badge.CornerRadius = new CornerRadius(size / 2);
        badge.Margin = new Thickness(Math.Round(Math.Clamp(artwork * .08, 4, 10)));
        if (badge.Child is FontIcon check) check.FontSize = Math.Round(size * 15 / 34);
    }

    private void QuickAction_Tapped(object sender, TappedRoutedEventArgs e)
        => e.Handled = true;

    private void UpdateQuickActionState(MediaItem item, bool refreshArtwork = true)
    {
        ApplyOverlayGeometry();
        var preferences = App.Services.GetRequiredService<CardOverlayService>();
        var hasState = item.UserState != null && !SelectionMode && preferences.QuickActionsEnabled && preferences.QuickActionMode != "none";
        var showWatched = hasState && (preferences.QuickActionMode is "both" or "watched") && (item.Type is "movie" or "series");
        var showFavorite = hasState && MediaItemActionPolicy.CanAddToPersonalLists(item.Type) && (preferences.QuickActionMode is "both" or "favorites");
        if (refreshArtwork) RefreshSpoilerArtwork();
        var isWatched = item.UserState?.Played == true;
        var isFavorite = item.UserState?.IsFavorite == true;

        QuickWatchedButton.Visibility = showWatched ? Visibility.Visible : Visibility.Collapsed;
        QuickFavoriteButton.Visibility = showFavorite ? Visibility.Visible : Visibility.Collapsed;
        QuickWatchedIcon.Glyph = isWatched ? "\uE7B3" : "\uED1A";
        QuickWatchedIcon.Foreground = isWatched
            ? new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x4A, 0xDE, 0x80))
            : new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.White);
        QuickFavoriteIcon.Glyph = isFavorite ? "\uEB52" : "\uEB51";
        QuickFavoriteIcon.Foreground = isFavorite
            ? new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0xF8, 0x71, 0x71))
            : new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.White);

        var watchedLabel = MediaItemCardActions.GetWatchedActionLabel(item.Type, isWatched);
        var favoriteLabel = SiloPlayer.Core.Localization.AppStrings.Get(isFavorite
            ? "web.detail.actions.removeFromFavorites" : "web.detail.actions.addToFavorites");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(QuickWatchedButton, watchedLabel);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(QuickFavoriteButton, favoriteLabel);
        ToolTipService.SetToolTip(QuickWatchedButton, watchedLabel);
        ToolTipService.SetToolTip(QuickFavoriteButton, favoriteLabel);
        ApplyActionGeometry(item);
        QuickActions.Opacity = _hoverActive || _isKeyboardFocusWithin ? 1 : 0;
    }

    private void SetQuickActionsEnabled(bool enabled)
    {
        QuickWatchedButton.IsEnabled = enabled;
        QuickFavoriteButton.IsEnabled = enabled;
    }

    private void RevealCardActions(bool reveal)
    {
        MoreButton.Opacity = reveal ? 1 : 0;
        MoreButton.IsHitTestVisible = reveal;
        QuickActions.Opacity = reveal ? 1 : 0;
        QuickActions.IsHitTestVisible = reveal;
    }

    private void OnCardGotFocus(object sender, RoutedEventArgs e)
    {
        _isKeyboardFocusWithin = true;
        QueuePlaybackPrefetch();
        RevealCardActions(true);
    }

    private void OnCardLostFocus(object sender, RoutedEventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            var focused = XamlRoot == null ? null : FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
            _isKeyboardFocusWithin = IsDescendantOf(focused, this);
            if (!_isKeyboardFocusWithin && !_hoverActive)
                RevealCardActions(false);
        });
    }

    private static bool IsDescendantOf(DependencyObject? element, DependencyObject ancestor)
    {
        for (var current = element; current != null;
             current = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(current))
        {
            if (ReferenceEquals(current, ancestor))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Mirrors the current WebUI ItemCard hover: lift the complete card four
    /// pixels, brighten it, and scale only the poster image inside its clip.
    /// </summary>
    private void AnimateHover(double scale, double translateY, double brightenOpacity)
    {
        var storyboard = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
        var duration = new Duration(TimeSpan.FromMilliseconds(180));
        var ease = new Microsoft.UI.Xaml.Media.Animation.CubicEase { EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseOut };

        void Add(DependencyObject target, string prop, double to)
        {
            var anim = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation { To = to, Duration = duration, EasingFunction = ease };
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(anim, target);
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(anim, prop);
            storyboard.Children.Add(anim);
        }

        Add(HoverTransform, "ScaleX", scale);
        Add(HoverTransform, "ScaleY", scale);
        Add(CardHoverTransform, "TranslateY", translateY);
        Add(HoverBrighten, "Opacity", brightenOpacity);

        storyboard.Begin();
    }
}
