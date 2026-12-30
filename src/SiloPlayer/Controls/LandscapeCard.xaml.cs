using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Views;

namespace SiloPlayer.Controls;

public sealed partial class LandscapeCard : UserControl, IMediaItemOwner
{
    private double _cardWidth = 315;
    private ArtworkBindingOwner? _artworkOwner;
    private IDisposable? _artworkActivity;
    private bool _artworkSuspended;
    private EpisodeSpoilerPreferences? _spoilerPreferences;
    private bool? _spoilerArtworkHidden;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _overlayLoadCts;
    private Services.CardOverlayService? _observedOverlays;
    private CancellationTokenSource? _playbackPrefetchCts;
    private bool _isPointerOver;
    private bool _isKeyboardFocusWithin;
    private bool _quickActionPending;
    private MediaItem? _artworkItem;
    private DecodedArtworkCache.Key? _decodedArtworkKey;
    public static readonly DependencyProperty MediaItemProperty =
        DependencyProperty.Register(
            nameof(MediaItem),
            typeof(MediaItem),
            typeof(LandscapeCard),
            new PropertyMetadata(null, OnMediaItemChanged));

    public MediaItem? MediaItem
    {
        get => (MediaItem?)GetValue(MediaItemProperty);
        set => SetValue(MediaItemProperty, value);
    }

    public event Action? MediaItemChanged;

    public static readonly DependencyProperty UsePosterAspectProperty =
        DependencyProperty.Register(
            nameof(UsePosterAspect),
            typeof(bool),
            typeof(LandscapeCard),
            new PropertyMetadata(false, OnUsePosterAspectChanged));

    public bool UsePosterAspect
    {
        get => (bool)GetValue(UsePosterAspectProperty);
        set => SetValue(UsePosterAspectProperty, value);
    }

    private readonly ArtworkReveal _reveal;

    public LandscapeCard()
    {
        this.InitializeComponent();
        SiloPlayer.Services.AppLocalization.Register(this, () =>
        {
            if (MediaItem is { } item) UpdateQuickWatchedState(item);
        });
        _reveal = new ArtworkReveal(BackdropReveal, BackdropImage, ArtworkFallback);
        BackdropImage.ImageOpened += (_, _) =>
        {
            _reveal.Opened();
            if (BackdropImage.Source is BitmapImage bitmap) DecodedArtworkCache.Remember(_decodedArtworkKey, bitmap, this);
        };
        BackdropImage.ImageFailed += (_, _) => { BackdropImage.Source = null; _reveal.Hide(); ArtworkFallback.Visibility = Visibility.Visible; _ = ArtworkFallback.ShowThumbhashAsync(); };
        this.Loaded += (_, _) =>
        {
            if (_decodedArtworkKey is { } key && (key.Scale != DecodedArtworkCache.CardScale(this) || !DecodedArtworkCache.IsCurrent(key)))
            {
                _decodedArtworkKey = null;
                BackdropImage.Source = null;
                _reveal.Hide();
            }
            // A bind can precede first attachment long enough to reach a stage gate.
            // Loaded owns retrying that missing source with the original binding owner.
            if (BackdropImage.Source == null)
            {
                _loadCts?.Cancel(); _loadCts?.Dispose(); _loadCts = null;
                // Unloading invalidates an unfinished blur; restore it before activity can restart loading.
                if (MediaItem is { } loadingItem &&
                    (!string.IsNullOrEmpty(loadingItem.PosterUrl) || !string.IsNullOrEmpty(loadingItem.BackdropUrl)))
                    ArtworkFallback.ShowLoadingThumbhash();
            }
            ArtworkViewport.ObserveAncestors(this);
            _artworkActivity?.Dispose();
            _artworkActivity = ArtworkViewport.ObserveActivity(this, SetArtworkActive);
            _spoilerPreferences = App.Services.GetService<EpisodeSpoilerPreferences>();
            if (_spoilerPreferences != null) { _spoilerPreferences.Changed -= SpoilersChanged; _spoilerPreferences.Changed += SpoilersChanged; }

            ObserveArtwork(MediaItem);
            if (_observedOverlays is null)
            {
                _observedOverlays = App.Services.GetRequiredService<Services.CardOverlayService>();
                _observedOverlays.Changed += OverlayPreferencesChanged;
            }
            if (MediaItem is { } overlayItem)
                RefreshOverlayPreferences(overlayItem);
            // HomePage is navigation-cached. Unloaded releases decoded artwork,
            // but the existing card and its MediaItem are reused when Home is
            // revisited, so the dependency property does not change again.
            if (!_artworkSuspended && _loadCts == null && BackdropImage.Source == null && MediaItem is { } item)
            {
                _loadCts = new CancellationTokenSource();
                _ = LoadImageAsync(item, _loadCts.Token);
            }
        };
        this.Unloaded += (_, _) =>
        {
            // WinUI can deliver a queued Unloaded after this card has already
            // been reattached and received Loaded (detail-section reordering).
            // That stale event must not cancel the current artwork load.
            if (IsLoaded) return;
            if (_observedOverlays is not null)
            {
                _observedOverlays.Changed -= OverlayPreferencesChanged;
                _observedOverlays = null;
            }
            CancelOverlayLoad();
            _artworkActivity?.Dispose(); _artworkActivity = null;
            SetArtworkActive(false);
            if (_spoilerPreferences != null) _spoilerPreferences.Changed -= SpoilersChanged;
            _spoilerArtworkHidden = null;
            ObserveArtwork(null);

            try { _loadCts?.Cancel(); } catch { }
            _loadCts?.Dispose();
            _loadCts = null;
            try { _playbackPrefetchCts?.Cancel(); } catch { }
            _playbackPrefetchCts?.Dispose();
            _playbackPrefetchCts = null;
            BackdropImage.Source = null;
            _reveal.Hide();
            ArtworkFallback.Visibility = MediaItem == null ? Visibility.Collapsed : Visibility.Visible;
        };
    }

    private double _minimumCardWidth = 180;
    public void SetCardWidth(double width, double minimumWidth = 180)
    {
        _minimumCardWidth = minimumWidth;
        _cardWidth = Math.Max(UsePosterAspect ? 96 : minimumWidth, width);
        Width = _cardWidth;
        RootGrid.Width = _cardWidth;
        var imageHeight = UsePosterAspect
            ? MediaItem?.Type.Equals("audiobook", StringComparison.OrdinalIgnoreCase) == true
                ? _cardWidth
                : _cardWidth * 1.5d
            : _cardWidth * 9d / 16d;
        RootGrid.RowDefinitions[0].Height = new GridLength(imageHeight);
        GrowArtwork();
        DismissButton.Width = DismissButton.Height = UsePosterAspect ? 32 : 36;
        DismissButton.Margin = UsePosterAspect
            ? new Thickness(0, 0, 10, 10)
            : new Thickness(0, 0, 12, 12);

        if (MediaItem is { } item)
        {
            UpdateProgressState(item);
            UpdateWatchStatus(item);
        }
    }

    private CardWatchStatusIndicator? _watchStatus;
    private CardOverlayGeometry _statusGeometry = CardOverlayGeometry.ForWideCard();

    // refit: false where the badges are about to be shown anyway, so the outgoing ones are not fitted first.
    private void UpdateWatchStatus(MediaItem item, bool refit = true)
    {
        if (_watchStatus is null && item.UserState?.Played != true) return;
        if (_watchStatus is null)
        {
            _watchStatus = (CardWatchStatusIndicator)FindName("WatchStatus");
            _watchStatus.Resized += () => PlaceBadgesBesideStatus();
        }
        var height = RootGrid.RowDefinitions[0].Height.Value;
        var service = App.Services.GetRequiredService<Services.CardOverlayService>();
        var geometry = UsePosterAspect
            ? CardOverlayGeometry.ForPoster(_cardWidth, service.Preset)
            : CardOverlayGeometry.ForWideCard(_cardWidth, height > 0 ? height : _cardWidth * 9d / 16d, service.Preset);
        _statusGeometry = geometry;
        _watchStatus.Update(item.UserState, geometry, borderInset: 0);
        PlaceBadgesBesideStatus(refit);
    }

    // The top badges share the artwork's top edge with the check: the left ones get the room it leaves, and
    // older overlay manifests' right-hand badges go under it.
    private void PlaceBadgesBesideStatus(bool refit = true)
    {
        if (_badges is null || _watchStatus is null) return;
        var shown = _watchStatus.Visibility == Visibility.Visible;
        var service = App.Services.GetRequiredService<Services.CardOverlayService>();
        var left = (FrameworkElement)FindName("OverlayTopLeft");
        left.MaxWidth = shown
            ? Math.Max(0, _cardWidth - 2 * 8 - _watchStatus.ReservedWidth - _statusGeometry.WatchGap)
            : double.PositiveInfinity;
        var below = shown && service.ManifestRevision < 25 ? Math.Max(8, _watchStatus.BottomEdge + 4) : 8;
        ((FrameworkElement)FindName("OverlayTopRight")).Margin = new Thickness(8, below, 8, 8);
        if (refit) _badges.UpdateGeometry();
    }

    private static void OnMediaItemChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not LandscapeCard card) return;
        card._artworkOwner = ArtworkBindingOwner.Capture();
        if (!ReferenceEquals(e.OldValue, e.NewValue)) card.MediaItemChanged?.Invoke();
        card.ObserveArtwork(card.IsLoaded ? e.NewValue as MediaItem : null);
        if (e.NewValue is MediaItem item) card.UpdateContent(item);
        else card.CancelOverlayLoad();
    }

    private void ObserveArtwork(MediaItem? item)
    {
        if (ReferenceEquals(_artworkItem, item)) return;
        if (_artworkItem != null) _artworkItem.ArtworkUrlsChanged -= OnArtworkUrlsChanged;
        _artworkItem = item;
        if (_artworkItem != null) _artworkItem.ArtworkUrlsChanged += OnArtworkUrlsChanged;
    }

    private void OnArtworkUrlsChanged(object? sender, EventArgs e)
    {
        if (!IsLoaded || !ReferenceEquals(sender, MediaItem)) return;
        if (BackdropImage.Source != null) { GrowArtwork(); return; }
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = new CancellationTokenSource();
        _ = LoadImageAsync(MediaItem!, _loadCts.Token);
    }

    private static void OnUsePosterAspectChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is LandscapeCard card && card.RootGrid != null)
        {
            card.SetCardWidth(card._cardWidth, card._minimumCardWidth);
            if (card.MediaItem != null)
                card.UpdateContent(card.MediaItem);
        }
    }

    private void UpdateContent(MediaItem item)
    {
        CancelOverlayLoad();
        SetCardWidth(_cardWidth, _minimumCardWidth);
        _loadCts?.Cancel();
        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;

        // F10: attach right-click media menu. LandscapeCard is used for
        // Continue Watching / Next Up sections, so surface-specific Dismiss
        // entries show up automatically based on ItemSource.
        var surface = item.ItemSource switch
        {
            "continue_watching" => MediaItemMenu.Surface.ContinueWatching,
            "next_up" => MediaItemMenu.Surface.NextUp,
            _ => MediaItemMenu.Surface.Default,
        };
        this.ContextFlyout = MediaItemMenu.Build(
            item,
            surface,
            showCollectionActions: item.ItemSource != "episode_carousel",
            stateChanged: () => RefreshMenuState(item), owner: this);
        UpdateQuickWatchedState(item);

        // Show dismiss X button for CW/NU cards — enables quick-dismiss
        // from the home screen without opening a context menu.
        UpdateDismissVisibility();
        DismissButton.Opacity = 0; // starts invisible, fades in on hover
        HoverPlayIcon.Glyph = item.Type.Equals("ebook", StringComparison.OrdinalIgnoreCase)
            ? "\uE736"
            : "\uE768";
        void RefreshText()
        {
            if (!ReferenceEquals(MediaItem, item)) return;
            var displayTitle = MediaItemDisplayText.BuildTitle(item);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(this, displayTitle);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(
                HoverPlayButton,
                item.Type.Equals("ebook", StringComparison.OrdinalIgnoreCase)
                    ? SiloPlayer.Core.Localization.AppStrings.Get("web.home.continueWatching.readTitle", new Dictionary<string, object?> { ["title"] = displayTitle })
                    : SiloPlayer.Core.Localization.AppStrings.Get("web.home.continueWatching.playTitle", new Dictionary<string, object?> { ["title"] = displayTitle }));
            var isEpisodeCarousel = item.ItemSource == "episode_carousel";
            HoverPlayButton.Visibility = isEpisodeCarousel ? Visibility.Collapsed : Visibility.Visible;
            CurrentItemBadge.Visibility = isEpisodeCarousel &&
                item.Badges?.Contains("now_viewing", StringComparer.OrdinalIgnoreCase) == true
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            CurrentItemBorder.Visibility = CurrentItemBadge.Visibility;
            UpdateWatchStatus(item, refit: false);

            // B31: Match the webui ContinueWatchingCard hierarchy. For episodes,
            // the series title is the primary heading and the episode context
            // ("Season 1 Episode 1 · Pilot") is the secondary line. Movies fall
            // through to title-as-heading with no subtitle.
            bool hasEpisodeMeta = item.SeasonNumber.HasValue && item.EpisodeNumber.HasValue;
            var dateLabel = DateTimeDisplay.EpisodeAirDate(item.EpisodeLabels, item.AirDate);
            if (item.ItemSource == "episode_carousel")
            {
                ConfigureEpisodeCarouselText(item);
            }
            else if (hasEpisodeMeta && (!string.IsNullOrEmpty(item.SeriesTitle) || dateLabel is not null))
            {
                ResetTextPresentation();
                var ownTitle = EpisodeLabels.OwnTitle(item.EpisodeNumber, item.Title);
                TitleText.Text = string.IsNullOrEmpty(item.SeriesTitle)
                    ? EpisodeLabels.DisplayTitle(item.Type, item.EpisodeNumber, item.Title) : item.SeriesTitle;
                string epLine = dateLabel is not null
                    ? EpisodeLabels.WithTitle(dateLabel, string.IsNullOrEmpty(item.SeriesTitle) ? null : ownTitle)
                    : SiloPlayer.Core.Localization.AppStrings.Get(ownTitle is null ? "web.home.continueWatching.episodeLabel" : "web.home.continueWatching.episodeLabelWithTitle", new Dictionary<string, object?> { ["season"] = item.SeasonNumber, ["episode"] = item.EpisodeNumber, ["title"] = ownTitle });
                SubtitleText.Text = epLine;
                SubtitleText.Visibility = Visibility.Visible;
            }
            else
            {
                ResetTextPresentation();
                TitleText.Text = EpisodeLabels.DisplayTitle(item.Type, item.EpisodeNumber, item.Title);
                SubtitleText.Visibility = Visibility.Collapsed;
            }

            // Badge pill (e.g. "SEASON PREMIERE") — mirrors WebUI ContinueWatchingCard.
            // Server attaches badge strings to section items; we render the first known one.
            var badgeLabel = isEpisodeCarousel ? null : GetBadgeLabel(item);
            if (badgeLabel != null)
            {
                _ = FindName(nameof(BadgePill));
                BadgeText.Text = badgeLabel;
                BadgeText.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AccentTextBrush"];
                // The pill's tint keeps the stored accent (bg-primary/20); only the label takes the text variant.
                BadgePill.Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AccentTint20Brush"];
                BadgePill.BorderBrush = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AccentTint40Brush"];
                BadgePill.Visibility = Visibility.Visible;
            }
            else if (BadgePill != null)
            {
                BadgePill.Visibility = Visibility.Collapsed;
            }

            var isNextUp = item.ItemSource == "next_up";
            if (isNextUp)
            {
                TimeLeftText.Text = badgeLabel == null ? SiloPlayer.Core.Localization.AppStrings.Get("web.home.continueWatching.nextEpisode") : "";
                TimeLeftText.Visibility = badgeLabel == null ? Visibility.Visible : Visibility.Collapsed;
            }
            else if (!isEpisodeCarousel && item.PositionSeconds.HasValue && item.DurationSeconds.HasValue && item.DurationSeconds.Value > 0)
            {
                var remainingMinutes = Math.Max(0, (int)Math.Round(
                    (item.DurationSeconds.Value - item.PositionSeconds.Value) / 60));
                TimeLeftText.Text = item.Type == "ebook"
                    ? SiloPlayer.Core.Localization.AppStrings.Get("web.home.continueWatching.percentRead", new Dictionary<string, object?> { ["percent"] = Math.Round(Math.Clamp(item.PositionSeconds.Value / item.DurationSeconds.Value, 0, 1) * 100) })
                    : SiloPlayer.Core.Localization.AppStrings.Get("web.home.continueWatching.minutesLeft", new Dictionary<string, object?> { ["minutes"] = remainingMinutes });
                TimeLeftText.Visibility = Visibility.Visible;
            }
            else if (!isEpisodeCarousel)
            {
                TimeLeftText.Visibility = Visibility.Collapsed;
            }

            UpdateProgressState(item);
            RemainingBadge.Visibility = Visibility.Collapsed;
            // Each branch above wrote the three lines' design size and weight again, so a card bound to another item keeps the app's text size.
            App.Services.GetService<Services.AccessibilityService>()?.ApplyToRewritten(TitleText, SubtitleText, TimeLeftText);

            SubtitleButton.Visibility = SubtitleText.Visibility;
            TimeLeftButton.Visibility = TimeLeftText.Visibility;
            SubtitleText.Visibility = Visibility.Visible;
            TimeLeftText.Visibility = Visibility.Visible;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(HeadingButton, $"Open {TitleText.Text}");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(SubtitleButton, $"Open {SubtitleText.Text}");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(TimeLeftButton, $"Open {TimeLeftText.Text}");

            }
        MediaItemCardActions.BindText(this, "CardText", _ => RefreshText());

        RefreshOverlayPreferences(item);

        BackdropImage.Source = null;
        _reveal.Hide();
        ArtworkFallback.Reset(item.Type, !UsePosterAspect && !string.IsNullOrEmpty(item.BackdropUrl) ? item.BackdropThumbhash : item.PosterThumbhash ?? item.BackdropThumbhash);
        if (string.IsNullOrWhiteSpace(item.PosterUrl) && string.IsNullOrWhiteSpace(item.BackdropUrl)) ArtworkFallback.Visibility = Visibility.Visible;
        // While the artwork loads, its blurred thumbhash shows; without one, the empty frame does.
        else if (!ArtworkFallback.ShowLoadingThumbhash()) ArtworkFallback.Visibility = Visibility.Collapsed;

        _ = LoadImageAsync(item, ct);
    }

    private void ConfigureEpisodeCarouselText(MediaItem item)
    {
        var isCurrent = item.Badges?.Contains("now_viewing", StringComparer.OrdinalIgnoreCase) == true;
        TitleText.Text = DateTimeDisplay.EpisodeAirDate(item.EpisodeLabels, item.AirDate)
            ?? (item.EpisodeNumber.HasValue ? SiloPlayer.Core.Localization.AppStrings.Get("web.detail.episodes.numbered", new Dictionary<string, object?> { ["episode"] = item.EpisodeNumber }) : SiloPlayer.Core.Localization.AppStrings.Get("web.search.typeEpisode"));
        TitleText.FontSize = 12;
        TitleText.FontWeight = Microsoft.UI.Text.FontWeights.Normal;
        TitleText.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SecondaryTextBrush"];
        SubtitleText.Text = EpisodeLabels.Name(item.EpisodeNumber, item.Title) is { Length: > 0 } name ? name : TitleText.Text;
        SubtitleText.FontSize = 14;
        SubtitleText.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        SubtitleText.Foreground = isCurrent
            ? (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AccentTextBrush"]
            : (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["PrimaryTextBrush"];
        SubtitleText.Visibility = Visibility.Visible;
        TimeLeftText.FontSize = 12;
        TimeLeftText.FontWeight = Microsoft.UI.Text.FontWeights.Normal;
        TimeLeftText.Text = item.Runtime > 0 ? MediaItemCardActions.Runtime(item.Runtime) : "";
        TimeLeftText.Visibility = item.Runtime > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ResetTextPresentation()
    {
        TitleText.FontSize = 13;
        TitleText.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        TitleText.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["PrimaryTextBrush"];
        SubtitleText.FontSize = 12;
        SubtitleText.FontWeight = Microsoft.UI.Text.FontWeights.Normal;
        SubtitleText.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SecondaryTextBrush"];
        TimeLeftText.FontSize = 12;
        TimeLeftText.FontWeight = Microsoft.UI.Text.FontWeights.Normal;
        TimeLeftText.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SecondaryTextBrush"];
    }

    private void RefreshMenuState(MediaItem item)
    {
        RefreshSpoilerArtwork();
        if (!ReferenceEquals(MediaItem, item)) return;
        var surface = item.ItemSource switch
        {
            "continue_watching" => MediaItemMenu.Surface.ContinueWatching,
            "next_up" => MediaItemMenu.Surface.NextUp,
            _ => MediaItemMenu.Surface.Default,
        };
        ContextFlyout = MediaItemMenu.Build(
            item,
            surface,
            showCollectionActions: item.ItemSource != "episode_carousel",
            stateChanged: () => RefreshMenuState(item), owner: this);
        UpdateQuickWatchedState(item);
        UpdateWatchStatus(item);
        UpdateProgressState(item);
    }

    private void UpdateProgressState(MediaItem item)
    {
        var hasPartialProgress = item.ItemSource != "next_up"
            && item.UserState?.Played != true
            && item.PositionSeconds is > 0
            && item.DurationSeconds is > 0;
        // Badges share the artwork's edge strip with progress. Hover actions
        // cover them; they do not reserve a permanent empty strip.
        var bottom = hasPartialProgress ? 16 : 8;
        OverlayBottomLeft.Margin = OverlayBottomRight.Margin = new Thickness(8, 8, 8, bottom);
        _badges?.UpdateGeometry();
        if (!hasPartialProgress)
        {
            ProgressContainer.Visibility = Visibility.Collapsed;
            return;
        }

        var progress = item.PositionSeconds!.Value / item.DurationSeconds!.Value;
        var layout = MediaCardProgressGeometry.Calculate(
            _cardWidth,
            progress,
            episodeCard: item.ItemSource == "episode_carousel");
        ProgressContainer.Margin = new Thickness(
            layout.HorizontalInset,
            0,
            layout.HorizontalInset,
            layout.BottomInset);
        ProgressFill.Width = layout.FillWidth;
        ProgressContainer.Visibility = Visibility.Visible;
    }

    private void CancelOverlayLoad()
    {
        _overlayLoadCts?.Cancel();
        _overlayLoadCts?.Dispose();
        _overlayLoadCts = null;
    }

    private void OverlayPreferencesChanged() => DispatcherQueue.TryEnqueue(() =>
    {
        if (!IsLoaded || _artworkOwner?.IsCurrent == false || MediaItem is not { } item) return;
        UpdateWatchStatus(item, refit: false);
        RefreshOverlayPreferences(item);
    });

    private void RefreshOverlayPreferences(MediaItem item)
    {
        if (_artworkOwner?.IsCurrent == false) return;
        UpdateBadges(item);
        var service = App.Services.GetRequiredService<Services.CardOverlayService>();
        if (service.IsLoaded || _overlayLoadCts != null) return;
        // Overlay waits belong to the bind, not artwork retries or activity changes.
        _overlayLoadCts = new CancellationTokenSource();
        _ = EnsureBadgesLoadedAsync(item, _overlayLoadCts.Token);
    }

    private async Task EnsureBadgesLoadedAsync(MediaItem item, CancellationToken ct)
    {
        try
        {
            var service = App.Services.GetRequiredService<Services.CardOverlayService>();
            // Retiring one card must not cancel the shared service initialization.
            await service.EnsureLoadedAsync().WaitAsync(ct);
            if (!ct.IsCancellationRequested && ReferenceEquals(MediaItem, item) && _artworkOwner?.IsCurrent != false)
                UpdateBadges(item);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch { }
    }

    private CardBadgeHosts? _badges;

    /// <summary>Shows the item's corner badges; unchanged badges are kept, so rebinding creates no XAML.</summary>
    private void UpdateBadges(MediaItem item)
    {
        var service = App.Services.GetRequiredService<Services.CardOverlayService>();
        var badges = CardBadgeHosts.For(item, service, scale: 1, statusAndManga: false, upcoming: false);
        if (_badges == null)
        {
            if (badges.Count == 0) return;
            _badges = CardBadgeHosts.Load(this);
        }
        _badges.Show(badges);
        PlaceBadgesBesideStatus();
    }

    private bool HideEpisodeArtwork(MediaItem item)
    {
        var usesBackdrop = !UsePosterAspect && !string.IsNullOrEmpty(item.BackdropUrl) || string.IsNullOrEmpty(item.PosterUrl);
        return EpisodeSpoilerPolicy.HideImage(item.Type, usesBackdrop ? item.BackdropIsEpisodeStill : item.PosterIsEpisodeStill,
            item.UserState?.Played, item.UserState?.IsInProgress, item.PositionSeconds, _spoilerPreferences?.HideImages == true);
    }
    private void SpoilersChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(RefreshSpoilerArtwork);
    private void RefreshSpoilerArtwork()
    {
        if (!IsLoaded || MediaItem is not { Type: "episode" } item) return;
        var hidden = HideEpisodeArtwork(item);
        if (_spoilerArtworkHidden == hidden) return;
        _spoilerArtworkHidden = hidden;
        BackdropImage.Source = null;
        _loadCts?.Cancel(); _loadCts?.Dispose(); _loadCts = new();
        _ = LoadImageAsync(item, _loadCts.Token);
    }

    private void SetArtworkActive(bool active)
    {
        if (_artworkSuspended == !active) return;
        _artworkSuspended = !active;
        _loadCts?.Cancel(); _loadCts?.Dispose(); _loadCts = null;
        if (active && IsLoaded && BackdropImage.Source == null && MediaItem is { } item)
        {
            _loadCts = new();
            _ = LoadImageAsync(item, _loadCts.Token);
        }
        else if (active) GrowArtwork(); // a larger decode may have been interrupted
    }

    // Current WebUI wide cards use backdrop_url first. Section episode
    // payloads now reserve poster_url for vertical series/season artwork
    // and backdrop_url for the episode still.
    private (string? Url, bool Backdrop) ArtworkOf(MediaItem item)
        => !UsePosterAspect && !string.IsNullOrEmpty(item.BackdropUrl) || string.IsNullOrEmpty(item.PosterUrl) && !string.IsNullOrEmpty(item.BackdropUrl)
            ? (item.BackdropUrl, true) : (item.PosterUrl, false);

    // Decode what the card draws, with headroom for the 1.04x hover scale and small resizes: the artwork is read at
    // the drawn width, so twice that only cost memory. Logical, so WinUI multiplies by the display scale. A backdrop
    // in an upright card is scaled to its height and cropped, so it is drawn far wider than the card.
    private int ArtworkDecodeWidth(bool backdrop) => UsePosterAspect && backdrop
        ? (int)Math.Ceiling(_cardWidth * 2)
        : LibraryPosterBinding.DecodeSize(_cardWidth, 0, backdrop: false).Width;

    private bool IsSharperThanShown(string url, int width)
        => ArtworkRungs.IsSharper(_decodedArtworkKey?.Url, url, width * (XamlRoot?.RasterizationScale ?? 1));

    // The larger decode on its way, if one is: its width, its address and the load that owns it.
    private (int Width, string Url, CancellationToken Load)? _growing;

    // The card outgrew its artwork, or a refresh brought the artwork in a wider size: decode again. The picture and
    // its key stay until the replacement is on screen, so an interrupted decode is simply asked for again.
    private void GrowArtwork()
    {
        if (_artworkSuspended || _decodedArtworkKey is not { } decoded || BackdropImage.Source == null || MediaItem is not { } item) return;
        var (url, backdrop) = ArtworkOf(item);
        var width = ArtworkDecodeWidth(backdrop);
        // A narrower size never replaces the one on screen.
        if (string.IsNullOrEmpty(url) || ArtworkRungs.IsWider(url, decoded.Url)
            || width <= decoded.DecodeWidth && !IsSharperThanShown(url, width)) return;
        if (_growing is { } coming && coming.Width >= width && coming.Url == url && !coming.Load.IsCancellationRequested) return;
        _loadCts?.Cancel(); _loadCts?.Dispose(); _loadCts = new();
        _growing = (width, url, _loadCts.Token);
        _ = LoadImageAsync(item, _loadCts.Token, replacing: true);
    }

    private async Task LoadImageAsync(MediaItem item, CancellationToken ct, bool replacing = false)
    {
        if (_artworkSuspended || _artworkOwner?.IsCurrent == false) return;
        var (imageUrl, usesBackdrop) = ArtworkOf(item);
        if (string.IsNullOrEmpty(imageUrl)) { await ArtworkFallback.ShowThumbhashAsync(); return; }

        try
        {
            var imageService = App.Services.GetRequiredService<ImageService>();
            var imageClient = App.Services.GetService<SiloPlayer.Core.Api.SiloApiClient>();
            var identity = imageClient?.CaptureIdentityContext();
            _spoilerPreferences ??= App.Services.GetService<EpisodeSpoilerPreferences>();
            if (item.Type == "episode" && _spoilerPreferences != null) await _spoilerPreferences.EnsureLoadedAsync(ct);
            if (identity is { } capturedIdentity && !imageClient!.IsCurrentIdentityContext(capturedIdentity)) return;
            var hidden = HideEpisodeArtwork(item);
            var decodeWidth = ArtworkDecodeWidth(usesBackdrop);
            var key = DecodedArtworkCache.Capture(imageService, App.Services.GetService<SiloPlayer.Core.Api.SiloApiClient>(), imageUrl, decodeWidth, hidden, scale: DecodedArtworkCache.CardScale(this));
            if (ct.IsCancellationRequested || !ReferenceEquals(item, MediaItem)) return;
            if (DecodedArtworkCache.TryGet(key, out var cached))
            {
                var superseded = replacing ? _decodedArtworkKey : null;
                _decodedArtworkKey = key; _spoilerArtworkHidden = hidden;
                BackdropImage.Source = cached; _reveal.Reveal(decoded: true);
                DecodedArtworkCache.Forget(superseded, key);
                return;
            }
            await Task.Delay(300, ct);
            await ArtworkViewport.WaitAsync(this, ct);
            if (ct.IsCancellationRequested || !ReferenceEquals(item, MediaItem) || !DecodedArtworkCache.IsCurrent(key)) return;
            // Measure artwork work, not the intentional grace period or initial viewport wait.
            if (!replacing) _reveal.Begin();

            var httpClient = App.Services.GetRequiredService<HttpClient>();

            // Episode-carousel backdrops are episode stills. Use the same cache
            // identity as season episode cards so the detail carousel reuses
            // artwork already fetched by the season page instead of forcing a
            // second presigned-URL download under a generic backdrop key.
            var imageType = item.ItemSource == "episode_carousel"
                ? "still"
                : usesBackdrop ? "backdrop" : "poster";

            var artwork = await imageService.GetImageDiskPathOrBytesAsync(
                item.ContentId, imageType, imageUrl, httpClient, ct);

            if (ct.IsCancellationRequested || !ReferenceEquals(item, MediaItem)) return;
            await ArtworkViewport.WaitAsync(this, ct);
            if (!DecodedArtworkCache.IsCurrent(key)) return;
            if (artwork is (null, null)) { if (!replacing) await ArtworkFallback.ShowThumbhashAsync(); return; }
            // A replacement is decoded from its bytes: it is complete when assigned, so the old picture never blanks.
            if (replacing && artwork.Path is { } path) artwork = (null, await File.ReadAllBytesAsync(path, ct));

            _spoilerPreferences ??= App.Services.GetService<EpisodeSpoilerPreferences>();
            if (item.Type == "episode" && _spoilerPreferences != null) await _spoilerPreferences.EnsureLoadedAsync(ct);
            var currentHidden = HideEpisodeArtwork(item);
            await ArtworkViewport.WaitAsync(this, ct);
            if (!DecodedArtworkCache.IsCurrent(key)) return;
            var gate = new ArtworkDecodeGate(this,
                () => IsLoaded && !_artworkSuspended && ReferenceEquals(item, MediaItem) && DecodedArtworkCache.IsCurrent(key));
            var bitmapImage = await EpisodeSpoilerArtwork.LoadAsync(artwork, decodeWidth, currentHidden, ct, gate);
            await ArtworkViewport.WaitAsync(this, ct);
            if (ct.IsCancellationRequested || !ReferenceEquals(item, MediaItem) || !DecodedArtworkCache.IsCurrent(key)) return;
            var outgoing = replacing ? _decodedArtworkKey : null;
            _decodedArtworkKey = DecodedArtworkCache.Capture(imageService, App.Services.GetService<SiloPlayer.Core.Api.SiloApiClient>(), imageUrl, decodeWidth, currentHidden, scale: XamlRoot?.RasterizationScale ?? 0);
            _spoilerArtworkHidden = currentHidden;
            BackdropImage.Source = bitmapImage;
            DecodedArtworkCache.Remember(_decodedArtworkKey, bitmapImage, this);
            DecodedArtworkCache.Forget(outgoing, _decodedArtworkKey);
            // Stream-backed images finished SetSourceAsync before assignment; ImageOpened may not fire.
            // Other artwork reveals at once when quick, or fades in when the card waited for it.
            _reveal.Reveal(decoded: currentHidden || artwork.Bytes != null);
            GrowArtwork(); // The card may have widened during the decode itself.
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!replacing && !ct.IsCancellationRequested && ReferenceEquals(item, MediaItem)) await ArtworkFallback.ShowThumbhashAsync();
            LocalLog.AppendLine(
                "item_detail_images.txt",
                $"landscape_image_failed content={item.ContentId} source={item.ItemSource} " +
                $"error={ex.GetType().Name}: {ex.Message}");
        }
        finally { if (_growing?.Load == ct) _growing = null; }
    }

    // B32: image click → play, text click → details. Mirrors the webui
    // ContinueWatchingCard dual-link pattern (image <Link to="/watch/{id}">,
    // text <Link to="/item/{id}">).

    private void OnImageTapped(object sender, TappedRoutedEventArgs e)
    {
        if (MediaItem == null) return;
        e.Handled = true;
        var libraryId = MediaNavigationContext.LibraryId(this);
        App.Services.GetRequiredService<ItemDetailPrefetchCache>()
            .Prefetch(MediaItem.ContentId, libraryId);
        var navigationService = App.Services.GetRequiredService<NavigationService>();
        // Always play the actual content_id on the card — the server resolves
        // episode → file; we don't rewrite to series_id here (that would break
        // resume for the specific episode the card represents).
        navigationService.Navigate<ItemDetailPage>(MediaNavigationContext.Detail(MediaItem.ContentId, libraryId));
    }

    private void OnCardKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!ReferenceEquals(FocusManager.GetFocusedElement(XamlRoot), this))
            return;
        if (e.Key is not (Windows.System.VirtualKey.Enter or Windows.System.VirtualKey.Space)
            || MediaItem == null)
            return;

        var libraryId = MediaNavigationContext.LibraryId(this);
        App.Services.GetRequiredService<ItemDetailPrefetchCache>()
            .Prefetch(MediaItem.ContentId, libraryId);
        App.Services.GetRequiredService<NavigationService>()
            .Navigate<ItemDetailPage>(MediaNavigationContext.Detail(MediaItem.ContentId, libraryId));
        e.Handled = true;
    }

    private void OnPlayTapped(object sender, TappedRoutedEventArgs e)
    {
        e.Handled = true;
        if (MediaItem == null) return;

        var nav = App.Services.GetRequiredService<NavigationService>();
        if (MediaItem.Type.Equals("ebook", StringComparison.OrdinalIgnoreCase))
        {
            nav.Navigate<EbookReaderPage>(new EbookReaderNavigation(MediaItem.ContentId, LibraryId: MediaNavigationContext.LibraryId(this)));
            return;
        }

        if (MediaItem.Type is "movie" or "episode" or "audiobook")
        {
            var player = App.Services.GetRequiredService<Services.PlayerService>();
            if (MediaItem.Type == "audiobook" && player.IsAudiobook &&
                string.Equals(player.ContentId, MediaItem.ContentId, StringComparison.Ordinal))
                player.ToggleAudiobookPlayback();
            else
                _ = player.PlayAsync(MediaItem.ContentId, libraryId: MediaNavigationContext.LibraryId(this));
            return;
        }

        nav.Navigate<ItemDetailPage>(MediaNavigationContext.Detail(MediaItem.ContentId, MediaNavigationContext.LibraryId(this)));
    }

    private void OnHeadingClick(object sender, RoutedEventArgs e)
    {
        if (MediaItem == null) return;
        var nav = App.Services.GetRequiredService<NavigationService>();
        var headingIsSeries = MediaItem.ItemSource != "episode_carousel"
            && !string.IsNullOrWhiteSpace(MediaItem.SeriesId)
            && !string.IsNullOrWhiteSpace(MediaItem.SeriesTitle)
            && (MediaItem.SeasonNumber.HasValue && MediaItem.EpisodeNumber.HasValue
                || MediaItem.Type.Equals("ebook", StringComparison.OrdinalIgnoreCase));
        var contentId = headingIsSeries ? MediaItem.SeriesId! : MediaItem.ContentId;
        var libraryId = MediaNavigationContext.LibraryId(this);
        App.Services.GetRequiredService<ItemDetailPrefetchCache>().Prefetch(contentId, libraryId);
        nav.Navigate<ItemDetailPage>(MediaNavigationContext.Detail(contentId, libraryId));
    }

    private void OnMetadataClick(object sender, RoutedEventArgs e)
    {
        if (MediaItem == null) return;
        var nav = App.Services.GetRequiredService<NavigationService>();
        var isMangaChapter = MediaItem.Type.Equals("ebook", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(MediaItem.SeriesId);
        if (isMangaChapter)
            nav.Navigate<EbookReaderPage>(new EbookReaderNavigation(MediaItem.ContentId, LibraryId: MediaNavigationContext.LibraryId(this)));
        else
        {
            var libraryId = MediaNavigationContext.LibraryId(this);
            App.Services.GetRequiredService<ItemDetailPrefetchCache>()
                .Prefetch(MediaItem.ContentId, libraryId);
            nav.Navigate<ItemDetailPage>(MediaNavigationContext.Detail(MediaItem.ContentId, libraryId));
        }
    }

    private void OnPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        QueuePlaybackPrefetch();
        if (!CardPointerInteractionPolicy.ShouldRevealHoverActions(
                e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Touch))
            return;

        _isPointerOver = true;
        AnimateHover(scale: 1.05, dimOpacity: 1.0, playOpacity: 1.0, playScale: 1.0, dismissOpacity: 1.0);
    }

    private void OnPointerExited(object sender, PointerRoutedEventArgs e)
    {
        _isPointerOver = false;
        try { _playbackPrefetchCts?.Cancel(); } catch { }
        _playbackPrefetchCts?.Dispose();
        _playbackPrefetchCts = null;
        if (!_isKeyboardFocusWithin)
            AnimateHover(scale: 1.0, dimOpacity: 0.0, playOpacity: 0.0, playScale: 0.7, dismissOpacity: 0.0);
    }

    private void OnCardGotFocus(object sender, RoutedEventArgs e)
    {
        _isKeyboardFocusWithin = true;
        QueuePlaybackPrefetch();
        AnimateHover(scale: 1.05, dimOpacity: 1.0, playOpacity: 1.0, playScale: 1.0, dismissOpacity: 1.0);
    }

    private void OnCardLostFocus(object sender, RoutedEventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            var focused = XamlRoot == null ? null : FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
            _isKeyboardFocusWithin = IsDescendantOf(focused, this);
            if (!_isKeyboardFocusWithin && !_isPointerOver)
                AnimateHover(scale: 1.0, dimOpacity: 0.0, playOpacity: 0.0, playScale: 0.7, dismissOpacity: 0.0);
        });
    }

    private static bool IsDescendantOf(DependencyObject? element, DependencyObject ancestor)
    {
        for (var current = element; current != null; current = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(current))
        {
            if (ReferenceEquals(current, ancestor))
                return true;
        }
        return false;
    }

    private async void QueuePlaybackPrefetch()
    {
        var item = MediaItem;
        if (item == null)
            return;

        try { _playbackPrefetchCts?.Cancel(); } catch { }
        _playbackPrefetchCts?.Dispose();
        _playbackPrefetchCts = new CancellationTokenSource();
        var ct = _playbackPrefetchCts.Token;

        try
        {
            // Avoid issuing requests while the pointer is merely crossing a
            // carousel. A deliberate hover still begins before the 180 ms play
            // affordance animation has finished.
            await Task.Delay(140, ct);
            if (!ct.IsCancellationRequested && ReferenceEquals(MediaItem, item))
            {
                // Warm the same library scope the click and Play will use.
                var libraryId = MediaNavigationContext.LibraryId(this);
                App.Services.GetRequiredService<ItemDetailPrefetchCache>()
                    .Prefetch(item.ContentId, libraryId);
                if (item.Type is not ("movie" or "episode" or "audiobook"))
                    return;
                App.Services.GetRequiredService<Services.PlayerService>()
                    .PrefetchWatchDetail(item.ContentId, libraryId);
            }
        }
        catch (OperationCanceledException) { }
    }

    private void DismissButton_Click(object sender, RoutedEventArgs e)
    {
        ContextFlyout?.ShowAt(DismissButton);
    }

    private void DismissButton_Tapped(object sender, TappedRoutedEventArgs e)
    {
        // Keep the overlay action from bubbling into the backdrop's play tap
        // or the card's detail-navigation tap. PosterCard uses the same guard.
        e.Handled = true;
    }

    private async void QuickWatchedButton_Click(object sender, RoutedEventArgs e)
    {
        var item = MediaItem;
        if (item == null || _quickActionPending) return;

        _quickActionPending = true;
        QuickWatchedButton.IsEnabled = false;
        var operation = MediaItemCardActions.ToggleWatchedAsync(item);
        UpdateQuickWatchedState(item);
        await operation;
        if (ReferenceEquals(MediaItem, item))
            RefreshMenuState(item);
        _quickActionPending = false;
        QuickWatchedButton.IsEnabled = true;
    }

    private void QuickWatchedButton_Tapped(object sender, TappedRoutedEventArgs e)
        => e.Handled = true;

    private void UpdateQuickWatchedState(MediaItem item)
    {
        var show = item.UserState != null;
        var isWatched = item.UserState?.Played == true;
        QuickWatchedButton.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        QuickWatchedIcon.Glyph = isWatched ? "\uE7B3" : "\uED1A";
        QuickWatchedIcon.Foreground = isWatched
            ? new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x4A, 0xDE, 0x80))
            : new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.White);
        var label = MediaItemCardActions.GetWatchedActionLabel(item.Type, isWatched);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(QuickWatchedButton, label);
        ToolTipService.SetToolTip(QuickWatchedButton, label);
        QuickWatchedButton.Opacity = _isPointerOver || _isKeyboardFocusWithin ? 1 : 0;
    }

    private void UpdateDismissVisibility()
    {
        if (DismissButton == null) return;
        DismissButton.Visibility = MediaItem != null ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// Mirrors the webui ContinueWatchingCard hover: subtle card scale, accent
    /// border glow, dark tint overlay, and a centered Play circle that fades
    /// and scales in. Short ease-out curve matching the webui transition timing.
    /// </summary>
    private void AnimateHover(double scale, double dimOpacity, double playOpacity, double playScale, double dismissOpacity = 0)
    {
        var storyboard = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
        var ease = new Microsoft.UI.Xaml.Media.Animation.CubicEase { EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseOut };

        void Add(DependencyObject target, string prop, double to, int durationMs)
        {
            var anim = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
            {
                To = to,
                Duration = new Duration(TimeSpan.FromMilliseconds(durationMs)),
                EasingFunction = ease,
            };
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(anim, target);
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(anim, prop);
            storyboard.Children.Add(anim);
        }

        Add(HoverTransform, "ScaleX", scale, 300);
        Add(HoverTransform, "ScaleY", scale, 300);
        Add(HoverDim, "Opacity", dimOpacity, 150);
        Add(HoverPlayButton, "Opacity", playOpacity, 200);
        Add(HoverPlayButtonTransform, "ScaleX", playScale, 200);
        Add(HoverPlayButtonTransform, "ScaleY", playScale, 200);
        if (DismissButton.Visibility == Visibility.Visible)
            Add(DismissButton, "Opacity", dismissOpacity, 200);
        if (QuickWatchedButton.Visibility == Visibility.Visible)
            Add(QuickWatchedButton, "Opacity", dismissOpacity, 200);

        storyboard.Begin();
    }

    /// <summary>
    /// Translate a server-attached badge string into the uppercase label we
    /// display on the card. Returns null if no known badge applies. Mirrors the
    /// WebUI <c>upcomingBadgeLabel()</c> helper.
    /// </summary>
    private static string? GetBadgeLabel(MediaItem item)
    {
        if (item.Badges == null || item.Badges.Count == 0) return null;

        foreach (var badge in item.Badges)
        {
            if (string.IsNullOrEmpty(badge)) continue;
            switch (badge)
            {
                case "season_premiere": return SiloPlayer.Core.Localization.AppStrings.Get("web.calendar.event.badge.seasonPremiere");
                case "series_premiere": return SiloPlayer.Core.Localization.AppStrings.Get("web.calendar.event.badge.seriesPremiere");
                case "new_season":      return SiloPlayer.Core.Localization.AppStrings.Get("web.calendar.event.badge.seasonPremiere");
                case "new_episode":     return "NEW EPISODE";
                // Unknown badge: render the server string in uppercase as a best-effort fallback.
                default: return badge.Replace('_', ' ').ToUpperInvariant();
            }
        }
        return null;
    }
}
