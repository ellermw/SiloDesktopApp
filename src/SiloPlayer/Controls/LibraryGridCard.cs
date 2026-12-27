using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.Views;

namespace SiloPlayer.Controls;

public sealed partial class LibraryGridCard : Canvas, IMediaItemOwner
{
    private readonly Border _posterBackground;
    private readonly Image _posterImage;
    // Fades the poster in. The image itself carries the hover RenderTransform, and WinUI refuses an
    // OpacityTransition on an element whose RenderTransform is in use.
    private readonly Grid _posterReveal = new() { Opacity = 0 };
    private readonly Border _hoverBrighten;
    private readonly CompositeTransform _cardHoverTransform;
    private readonly CompositeTransform _posterHoverTransform;
    private readonly DefaultArtwork _artworkFallback;
    private readonly TextBlock _titleText;
    private readonly TextBlock _episodeTitleText;
    private readonly TextBlock _subtitleText;
    private readonly Button _moreButton;
    private readonly Button _quickWatchedButton;
    private readonly Button _quickFavoriteButton;
    private readonly FontIcon _quickWatchedIcon;
    private readonly FontIcon _quickFavoriteIcon;
    private readonly StackPanel _overlayTopLeft;
    private readonly StackPanel _overlayTopRight;
    private readonly StackPanel _overlayBottomLeft;
    private readonly StackPanel _overlayBottomRight;
    private readonly StackPanel _overlayLeftEdge;
    private readonly StackPanel _overlayRightEdge;
    private readonly CardWatchStatusIndicator _watchStatus = new();
    internal ArtworkMotionPolicy? ArtworkMotion { get; set; }
    private bool _artworkSuspended;
    private ArtworkBindingOwner? _artworkOwner;
    private CancellationTokenSource? _posterLoadCts;
    private CancellationTokenSource? _playbackPrefetchCts;
    private int _posterLoadVersion;
    private (BitmapImage Bitmap, int Version, string Url, ImageService Images, ImageService.ArtworkSource Source, bool CanRetry)? _openingPoster;
    private double _posterHeight;
    private bool _quickActionPending;
    private bool _offerWatched, _offerFavorite;
    private bool _isPointerOver;
    private CardOverlayGeometry _overlayGeometry;

    // Artwork that arrives this soon after the card asked for it was never waited on and shows at once;
    // later artwork fades in over its blurred placeholder instead of popping in.
    internal static readonly TimeSpan InstantReveal = TimeSpan.FromMilliseconds(100);
    internal static readonly TimeSpan RevealDuration = TimeSpan.FromMilliseconds(250);
    private static readonly Windows.UI.ViewManagement.UISettings? s_uiSettings = CreateUISettings();
    private static Windows.UI.ViewManagement.UISettings? CreateUISettings()
    {
        try { return new Windows.UI.ViewManagement.UISettings(); } catch { return null; }
    }
    // Reduced motion (Windows "Animation effects" off) reveals at once, as HeroCarousel does.
    private static bool AnimationsEnabled
    {
        get { try { return s_uiSettings?.AnimationsEnabled ?? true; } catch { return true; } }
    }
    private long _posterLoadStarted;
    private DecodedArtworkCache.Key? _decodedPoster;
    private ScalarTransition? _revealTransition;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _placeholderHideTimer;

    private static readonly AsyncWorkThrottle s_imageLoadThrottle = new(maxConcurrency: 8);
    // Avoid starting downloads for the briefest binds during a fast scroll.
    internal const int FastScrollDownloadDwellMs = 100;
    private static readonly SemaphoreSlim s_bitmapCreateLock = new(1);
    internal static AsyncWorkThrottle ImageLoadThrottle => s_imageLoadThrottle;
    internal static SemaphoreSlim BitmapCreateLock => s_bitmapCreateLock;

    private MediaItem? _mediaItem;
    public MediaItem? MediaItem
    {
        get => _mediaItem;
        private set
        {
            if (ReferenceEquals(_mediaItem, value)) return;
            if (_mediaItem != null) _mediaItem.ArtworkUrlsChanged -= OnArtworkUrlsChanged;
            _mediaItem = value;
            if (value != null) value.ArtworkUrlsChanged += OnArtworkUrlsChanged;
            MediaItemChanged?.Invoke();
        }
    }
    public event Action? MediaItemChanged;
    // A refresh that keeps this item brings freshly signed addresses: a picture that could not be had is asked for again.
    private void OnArtworkUrlsChanged(object? sender, EventArgs e)
    {
        if (IsLoaded && ReferenceEquals(sender, MediaItem) && _posterImage.Source == null) RestartArtwork();
    }
    private static string? PosterAddress(MediaItem item) => !string.IsNullOrWhiteSpace(item.PosterUrl) ? item.PosterUrl : item.BackdropUrl;
    public string? SortKey { get; private set; }

    public LibraryGridCard()
    {
        var cardWidth = (double)Application.Current.Resources["PosterCardWidth"];
        var posterHeight = (double)Application.Current.Resources["PosterCardHeight"];
        var cardHeight = (double)Application.Current.Resources["PosterCardTotalHeight"];
        _posterHeight = posterHeight;
        _overlayGeometry = CardOverlayGeometry.ForPoster(cardWidth - 2, App.Services.GetRequiredService<CardOverlayService>().Preset);

        Width = cardWidth;
        Height = cardHeight;
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
        _cardHoverTransform = new CompositeTransform();
        RenderTransform = _cardHoverTransform;

        _artworkFallback = new DefaultArtwork();

        _posterImage = new Image { FlowDirection = FlowDirection.LeftToRight,
            Width = cardWidth,
            Height = posterHeight,
            Stretch = Stretch.UniformToFill,
            Opacity = 0,
            RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5),
        };
        _posterHoverTransform = new CompositeTransform();
        _posterImage.RenderTransform = _posterHoverTransform;

        var posterHost = new Grid();
        posterHost.Children.Add(_artworkFallback);
        _posterReveal.Children.Add(_posterImage);
        posterHost.Children.Add(_posterReveal);
        // Hover brightens the artwork only (official #5854): under the badges and the watch status.
        _hoverBrighten = new Border
        {
            Background = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(24, 255, 255, 255)),
            CornerRadius = (CornerRadius)Application.Current.Resources["PosterCornerRadius"],
            Opacity = 0,
            IsHitTestVisible = false,
        };
        posterHost.Children.Add(_hoverBrighten);

        _overlayTopLeft = CreateOverlayHost(HorizontalAlignment.Left, VerticalAlignment.Top, _overlayGeometry);
        _overlayTopRight = CreateOverlayHost(HorizontalAlignment.Right, VerticalAlignment.Top, _overlayGeometry);
        _overlayBottomLeft = CreateOverlayHost(HorizontalAlignment.Left, VerticalAlignment.Bottom, _overlayGeometry);
        _overlayBottomRight = CreateOverlayHost(HorizontalAlignment.Right, VerticalAlignment.Bottom, _overlayGeometry);
        _overlayLeftEdge = CreateOverlayHost(HorizontalAlignment.Left, VerticalAlignment.Center, _overlayGeometry);
        _overlayRightEdge = CreateOverlayHost(HorizontalAlignment.Right, VerticalAlignment.Center, _overlayGeometry);
        ApplyOverlayHostGeometry();
        posterHost.Children.Add(_overlayTopLeft);
        posterHost.Children.Add(_overlayTopRight);
        posterHost.Children.Add(_overlayBottomLeft);
        posterHost.Children.Add(_overlayBottomRight);
        posterHost.Children.Add(_overlayLeftEdge);
        posterHost.Children.Add(_overlayRightEdge);
        posterHost.Children.Add(_watchStatus);
        _watchStatus.Resized += () => ApplyOverlayHostGeometry();

        _posterBackground = new Border
        {
            Width = cardWidth,
            Height = posterHeight,
            Background = Brush("CardBackgroundBrush"),
            BorderBrush = Brush("BorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = (CornerRadius)Application.Current.Resources["PosterCornerRadius"],
            Child = posterHost,
        };
        SetLeft(_posterBackground, 0);
        SetTop(_posterBackground, 0);
        Children.Add(_posterBackground);

        _quickWatchedIcon = new FontIcon
        {
            Glyph = "\uED1A",
            FontSize = 15,
            Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
        };
        _quickWatchedButton = CreateQuickActionButton(_quickWatchedIcon);
        SetLeft(_quickWatchedButton, 10);
        SetTop(_quickWatchedButton, posterHeight - 42);
        _quickWatchedButton.Tapped += (_, args) => args.Handled = true;
        _quickWatchedButton.Click += QuickWatchedButton_Click;
        Children.Add(_quickWatchedButton);

        _quickFavoriteIcon = new FontIcon
        {
            Glyph = "\uEB51",
            FontSize = 15,
            Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
        };
        _quickFavoriteButton = CreateQuickActionButton(_quickFavoriteIcon);
        SetLeft(_quickFavoriteButton, 48);
        SetTop(_quickFavoriteButton, posterHeight - 42);
        _quickFavoriteButton.Tapped += (_, args) => args.Handled = true;
        _quickFavoriteButton.Click += QuickFavoriteButton_Click;
        Children.Add(_quickFavoriteButton);

        _moreButton = new Button
        {
            Width = 32,
            Height = 32,
            Padding = new Thickness(0),
            MinWidth = 0,
            MinHeight = 0,
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(170, 0, 0, 0)),
            BorderBrush = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(48, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            Opacity = 0,
            IsHitTestVisible = false,
            Content = new FontIcon
            {
                Glyph = "\uE712",
                FontSize = 15,
                Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
            },
        };
        SetLeft(_moreButton, cardWidth - 42);
        SetTop(_moreButton, posterHeight - 42);
        _moreButton.Tapped += (_, args) => args.Handled = true;
        _moreButton.Click += MoreButton_Click;
        Children.Add(_moreButton);

        _titleText = new TextBlock
        {
            Width = Math.Max(0, cardWidth - 8),
            FontSize = 14,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = Brush("PrimaryTextBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
        };
        _subtitleText = new TextBlock
        {
            Width = Math.Max(0, cardWidth - 8),
            FontSize = 11,
            FontWeight = Microsoft.UI.Text.FontWeights.Medium,
            Foreground = Brush("SecondaryTextBrush"),
            CharacterSpacing = 140,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
        };
        _episodeTitleText = new TextBlock
        {
            Width = Math.Max(0, cardWidth - 8),
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.Medium,
            Foreground = Brush("SecondaryTextBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            Visibility = Visibility.Collapsed,
        };
        SetLeft(_titleText, 4);
        SetTop(_titleText, posterHeight + 12);
        Children.Add(_titleText);

        SetLeft(_episodeTitleText, 4);
        SetTop(_episodeTitleText, posterHeight + 34);
        Children.Add(_episodeTitleText);

        SetLeft(_subtitleText, 4);
        SetTop(_subtitleText, posterHeight + 34);
        Children.Add(_subtitleText);
        InitializeBookPresentation(posterHost);

        Tapped += OnTapped;
        PointerEntered += OnPointerEntered;
        PointerExited += OnPointerExited;
        GotFocus += OnGotFocus;
        LostFocus += OnLostFocus;
        ContextRequested += OnContextRequested;
        AppLocalization.Register(this, () =>
        {
            if (MediaItem is { } item) UpdateQuickActionState(item);
        });
        Loaded += (_, _) =>
        {
            RestartArtwork();
            var overlays = App.Services.GetRequiredService<CardOverlayService>();
            overlays.Changed -= OverlayPreferences_Changed;
            overlays.Changed += OverlayPreferences_Changed;
            // A cached library can reuse its bound cards after a trip to Settings.
            RefreshOverlayPreferences();
            RefreshAddedAgo();
            FollowAddedAgo();
        };
        Unloaded += (_, _) =>
        {
            if (IsLoaded) return;
            CancelPosterLoad(clearImage: false);
            CancelPlaybackPrefetch();
            App.Services.GetRequiredService<CardOverlayService>().Changed -= OverlayPreferences_Changed;
            FollowAddedAgo();
        };
    }

    private void OverlayPreferences_Changed() => DispatcherQueue.TryEnqueue(RefreshOverlayPreferences);

    private void RefreshOverlayPreferences()
    {
        if (!IsLoaded || MediaItem is not { } item) return;
        UpdateQuickActionState(item);
        UpdateOverlays(item);
    }

    // The canvas keeps its children mounted. Equal indices preserve the action order within a card.
    internal void SetActionTabOrder(int index) =>
        TabIndex = _quickWatchedButton.TabIndex = _quickFavoriteButton.TabIndex = _moreButton.TabIndex = index;

    // Mixed libraries keep their row height, but each audiobook still has a square cover.
    internal static double PosterHeightFor(MediaItem item, double width) =>
        string.Equals(item.Type, "audiobook", StringComparison.OrdinalIgnoreCase) ? width : width * 1.5;

    public void Bind(MediaItem item, string? sortKey)
    {
        _artworkOwner = ArtworkBindingOwner.Capture();
        var preservePoster = !LibraryPosterBinding.RequiresReload(MediaItem, item) &&
            (_posterImage.Source != null || (_posterLoadCts != null &&
                MediaItem?.PosterUrl == item.PosterUrl && MediaItem?.BackdropUrl == item.BackdropUrl));
        if (!preservePoster) CancelPosterLoad(clearImage: true);
        CancelPlaybackPrefetch();

        var itemPosterHeight = PosterHeightFor(item, Width);
        SetLayout(Width, itemPosterHeight, Height);

        MediaItem = item;
        SortKey = sortKey;
        IsHitTestVisible = true;
        Opacity = 1;
        _moreButton.Visibility = Visibility.Visible;

        _artworkFallback.Reset(item.Type, !string.IsNullOrWhiteSpace(item.PosterUrl) ? item.PosterThumbhash : item.BackdropThumbhash);
        if (string.IsNullOrWhiteSpace(item.PosterUrl) && string.IsNullOrWhiteSpace(item.BackdropUrl))
            _artworkFallback.Visibility = Visibility.Visible;
        else if (_posterImage.Source != null && _posterImage.Opacity >= 1 && _placeholderHideTimer?.IsRunning != true)
            _artworkFallback.Visibility = Visibility.Collapsed; // A preserved poster is already showing.
        else if (!_artworkFallback.ShowLoadingThumbhash())
            _artworkFallback.Visibility = Visibility.Collapsed;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(this, MediaItemDisplayText.BuildTitle(item));
        _titleText.Text = MediaItemDisplayText.BuildTitle(item);
        var episodeTitle = MediaItemDisplayText.BuildEpisodeTitle(item);
        _episodeTitleText.Text = episodeTitle ?? "";
        _episodeTitleText.Visibility = episodeTitle is null ? Visibility.Collapsed : Visibility.Visible;
        BindLibrarySubtitle(item);
        FollowAddedAgo();
        SetTop(_subtitleText, _posterHeight + (episodeTitle is null ? 34 : 56));
        ApplyCardPresentation();
        UpdateOverlays(item);
        UpdateQuickActionState(item);

        var imageUrl = PosterAddress(item);
        if (!_artworkSuspended && !preservePoster && !string.IsNullOrWhiteSpace(imageUrl))
        {
            _posterLoadCts = new CancellationTokenSource();
            var version = ++_posterLoadVersion;
            _ = LoadPosterAsync(item, imageUrl, version, _posterLoadCts.Token);
        }
        else if (string.IsNullOrWhiteSpace(imageUrl)) _ = _artworkFallback.ShowThumbhashAsync();
    }

    /// <summary>Refreshes mutable profile state without restarting artwork loading.</summary>
    public void RefreshState()
    {
        if (MediaItem is not { } item) return;
        BindLibrarySubtitle(item);
        ApplyCardPresentation();
        UpdateOverlays(item);
        UpdateQuickActionState(item);
    }

    public void ApplyCardPresentation()
    {
        UpdateBookPresentation();
        _titleText.Visibility = Visibility.Visible;
        _episodeTitleText.Visibility = !string.IsNullOrWhiteSpace(_episodeTitleText.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
        _subtitleText.Visibility = !string.IsNullOrWhiteSpace(_subtitleText.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    public void SetLayout(double cardWidth, double posterHeight, double cardHeight)
    {
        if (Math.Abs(Width - cardWidth) < 0.5 &&
            Math.Abs(_posterHeight - posterHeight) < 0.5 &&
            Math.Abs(Height - cardHeight) < 0.5)
            return;

        Width = cardWidth;
        Height = cardHeight;
        _posterHeight = posterHeight;
        _posterBackground.Width = cardWidth;
        _posterBackground.Height = posterHeight;
        _posterImage.Width = cardWidth;
        _posterImage.Height = posterHeight;
        _titleText.Width = Math.Max(0, cardWidth - 8);
        _episodeTitleText.Width = Math.Max(0, cardWidth - 8);
        _subtitleText.Width = Math.Max(0, cardWidth - 8);
        SetTop(_titleText, posterHeight + 12);
        SetTop(_episodeTitleText, posterHeight + 34);
        SetTop(_subtitleText, posterHeight +
            (_episodeTitleText.Visibility == Visibility.Visible || _authorText.Visibility == Visibility.Visible ? 56 : 34));
        UpdateBookLayout();
        ApplyActionLayout();
        GrowArtwork();

        var geometry = CardOverlayGeometry.ForPoster(cardWidth - 2, App.Services.GetRequiredService<CardOverlayService>().Preset);
        if (geometry != _overlayGeometry)
        {
            _overlayGeometry = geometry;
            ApplyOverlayHostGeometry(refit: MediaItem is null);
            if (MediaItem is { } item)
                UpdateOverlays(item);
        }
    }

    public void BindPlaceholder()
    {
        CancelPosterLoad(clearImage: true);
        CancelPlaybackPrefetch();
        MediaItem = null;
        SortKey = null;
        FollowAddedAgo();
        IsHitTestVisible = false;
        Opacity = 0.55;
        _moreButton.Visibility = Visibility.Collapsed;
        _artworkFallback.Reset(null);
        _artworkFallback.Visibility = Visibility.Collapsed;
        _titleText.Text = "";
        _episodeTitleText.Text = "";
        _episodeTitleText.Visibility = Visibility.Collapsed;
        _subtitleText.Text = "";
        _posterBackground.Background = Brush("CardBackgroundBrush");
        _moreButton.Opacity = 0;
        _moreButton.IsHitTestVisible = false;
        HideQuickActions();
        ResetHoverVisuals();
        ClearOverlays();
    }

    public void Reset()
    {
        CancelPosterLoad(clearImage: true);
        CancelPlaybackPrefetch();
        MediaItem = null;
        SortKey = null;
        FollowAddedAgo();
        IsHitTestVisible = false;
        Opacity = 1;
        _moreButton.Visibility = Visibility.Collapsed;
        _artworkFallback.Reset(null);
        _artworkFallback.Visibility = Visibility.Collapsed;
        _titleText.Text = "";
        _episodeTitleText.Text = "";
        _episodeTitleText.Visibility = Visibility.Collapsed;
        _subtitleText.Text = "";
        _posterBackground.Background = Brush("CardBackgroundBrush");
        _moreButton.Opacity = 0;
        _moreButton.IsHitTestVisible = false;
        HideQuickActions();
        ResetHoverVisuals();
        ClearOverlays();
    }

    internal void SuspendArtwork()
    {
        _artworkSuspended = true;
        CancelPosterLoad(clearImage: false);
        CancelPlaybackPrefetch();
    }

    internal void ResumeArtwork()
    {
        _artworkSuspended = false;
        RestartArtwork();
    }

    private bool ArtworkOutgrown() => _decodedPoster is { } decoded
        && LibraryPosterBinding.NeedsRedecode((decoded.DecodeWidth, decoded.DecodeHeight), Width, _posterHeight);

    // The larger decode on its way, if one is: its size and the load that owns it.
    private ((int Width, int Height) Size, int Version)? _growing;

    // The card outgrew its artwork: decode again at the next size up. The picture and its key stay until the
    // replacement is on screen, so a suspended or cancelled decode is simply asked for again.
    private void GrowArtwork(bool canRetry = true)
    {
        if (_artworkSuspended || _posterImage.Source == null || !ArtworkOutgrown() || MediaItem is not { } item) return;
        if (_growing is { } coming && _posterLoadCts != null && coming.Version == _posterLoadVersion
            && !LibraryPosterBinding.NeedsRedecode(coming.Size, Width, _posterHeight)) return;
        var url = PosterAddress(item);
        if (string.IsNullOrWhiteSpace(url)) return;
        CancelPosterLoad(clearImage: false);
        _posterLoadCts = new CancellationTokenSource();
        var version = ++_posterLoadVersion;
        _growing = (LibraryPosterBinding.DecodeSize(Width, _posterHeight, string.IsNullOrWhiteSpace(item.PosterUrl)), version);
        _ = LoadPosterAsync(item, url, version, _posterLoadCts.Token, replacing: true, canRetry: canRetry);
    }

    private void RestartArtwork(bool canRetry = true)
    {
        if (_artworkOwner?.IsCurrent == false) { CancelPosterLoad(clearImage: true); return; }
        if (_posterImage.Source != null) { GrowArtwork(canRetry); return; }
        if (_artworkSuspended || MediaItem is not { } item || _posterLoadCts != null) return;
        var url = PosterAddress(item);
        if (string.IsNullOrWhiteSpace(url)) { _ = _artworkFallback.ShowThumbhashAsync(); return; }
        // Unloading invalidates an unfinished blur; request it again for the current generation.
        _artworkFallback.ShowLoadingThumbhash();
        _posterLoadCts = new CancellationTokenSource();
        _ = LoadPosterAsync(item, url, ++_posterLoadVersion, _posterLoadCts.Token, canRetry: canRetry);
    }

    private async Task LoadPosterAsync(MediaItem item, string imageUrl, int version, CancellationToken ct, bool replacing = false, bool canRetry = true)
    {
        if (_artworkOwner?.IsCurrent == false) return;
        bool? retryCacheHit = null;
        _posterLoadStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            var imageService = App.Services.GetRequiredService<ImageService>();
            var imageType = !string.IsNullOrWhiteSpace(item.PosterUrl) ? "poster" : "backdrop";
            var size = LibraryPosterBinding.DecodeSize(Width, _posterHeight, imageType == "backdrop");
            var identity = DecodedArtworkCache.Capture(imageService, App.Services.GetService<SiloPlayer.Core.Api.SiloApiClient>(),
                imageUrl, size.Width, false, height: size.Height, target: DecodedArtworkCache.Surface.Library,
                scale: XamlRoot?.RasterizationScale ?? 0);
            if (IsCurrentPosterLoad(item, version, ct) && DecodedArtworkCache.TryGet(identity, out var cached))
            {
                // The grid recycles whole rows during a fling. Even a decoded
                // surface would trigger layout and ImageOpened on every rebind.
                await ArtworkViewport.WaitAsync(this, ct, ArtworkMotion);
                if (!IsCurrentPosterLoad(item, version, ct) || !DecodedArtworkCache.IsCurrent(identity)) return;
                if (identity!.Scale == (XamlRoot?.RasterizationScale ?? 0) &&
                    size == LibraryPosterBinding.DecodeSize(Width, _posterHeight, imageType == "backdrop"))
                {
                    _decodedPoster = identity;
                    _posterImage.Source = cached;
                    RevealPoster();
                    return;
                }
            }
            await Task.Delay(25, ct);
            // Only the decode waits for a fast scroll to slow. The dwell skips brief binds;
            // longer binds can download during motion, but keep their throttle slot until the
            // shared download finishes even if rebound, so passed cards cannot build a backlog.
            if (ArtworkViewport.IsDeferred(this, ArtworkMotion)) await Task.Delay(FastScrollDownloadDwellMs, ct);
            if (!IsCurrentPosterLoad(item, version, ct) || !DecodedArtworkCache.IsCurrent(identity))
                return;

            var httpClient = App.Services.GetRequiredService<HttpClient>();
            // The throttle invokes queued work off the UI thread: no XAML control here.
            var artwork = await s_imageLoadThrottle.RunAsync(token => DecodedArtworkCache.IsCurrent(identity)
                ? imageService.GetImageForDecodeAsync(item.ContentId, imageType, imageUrl, httpClient, token, waitForSharedDownload: true)
                : Task.FromResult(default(ImageService.ArtworkSource)), ct);

            if (!IsCurrentPosterLoad(item, version, ct))
                return;
            await ArtworkViewport.WaitAsync(this, ct, ArtworkMotion);
            if (!DecodedArtworkCache.IsCurrent(identity)) return;
            if (artwork is { Path: null, Bytes: null }) { if (!replacing) await _artworkFallback.ShowThumbhashAsync(); return; }

            await ArtworkViewport.EnterDecodeAsync(this, s_bitmapCreateLock, ct, ArtworkMotion);
            try
            {
                // Bound the lifetime and number of encoded snapshots by the decode slots.
                artwork = await imageService.ReadForDecodeAsync(artwork, ct);
                if (!IsCurrentPosterLoad(item, version, ct) || !DecodedArtworkCache.IsCurrent(identity))
                    return;
                if (artwork.Bytes is not { } bytes) { retryCacheHit = canRetry; return; }
                var openInPlace = !replacing && artwork.Path != null;
                var decode = LibraryPosterBinding.DecodeSize(Width, _posterHeight, imageType == "backdrop");
                var bitmapImage = new BitmapImage
                {
                    DecodePixelWidth = decode.Width,
                    DecodePixelHeight = decode.Height,
                    DecodePixelType = DecodePixelType.Logical,
                };
                if (!openInPlace)
                {
                    try { await EpisodeSpoilerArtwork.SetSourceAsync(bitmapImage, bytes, ct); }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        if (IsCurrentPosterLoad(item, version, ct) && DecodedArtworkCache.IsCurrent(identity))
                        {
                            imageService.RejectImageDecode(artwork);
                            retryCacheHit = canRetry && artwork.FromCache;
                        }
                        throw;
                    }
                }

                if (!IsCurrentPosterLoad(item, version, ct) || !DecodedArtworkCache.IsCurrent(identity))
                    return;

                // Replacements are decoded before assignment so the old picture never blanks.
                if (!replacing) HidePoster();
                _decodedPoster = identity is null ? null : identity with
                {
                    DecodeWidth = decode.Width, DecodeHeight = decode.Height, Scale = XamlRoot?.RasterizationScale ?? 0
                };
                if (openInPlace)
                {
                    // Observe this bitmap, not the Image control that may have been recycled.
                    _openingPoster = (bitmapImage, version, imageUrl, imageService, artwork, canRetry && artwork.FromCache);
                    bitmapImage.ImageOpened += PosterOpened;
                    bitmapImage.ImageFailed += PosterFailed;
                }
                _posterImage.Source = bitmapImage;
                if (openInPlace)
                {
                    try { await EpisodeSpoilerArtwork.SetSourceAsync(bitmapImage, bytes, ct); }
                    catch (OperationCanceledException) { throw; }
                    catch { PosterFailed(bitmapImage, null!); }
                }
                else if (replacing && _posterImage.Opacity >= 1) DecodedArtworkCache.Remember(_decodedPoster, bitmapImage, this);
                else RevealPoster();
            }
            finally
            {
                s_bitmapCreateLock.Release();
            }
        }
        catch (OperationCanceledException) { }
        catch { if (!replacing && IsCurrentPosterLoad(item, version, ct)) await _artworkFallback.ShowThumbhashAsync(); }
        finally
        {
            if (version == _posterLoadVersion)
            {
                _posterLoadCts?.Dispose();
                _posterLoadCts = null;
                if (_posterImage.Source == null || retryCacheHit.HasValue) RetryFailedPoster(imageUrl, retryCacheHit == true);
            }
        }
    }

    // Read-ahead (or a previous session) can supply bad bytes without ever requesting
    // this address. Retry it once after rejection. A renewed address gets its own attempt.
    private void RetryFailedPoster(string url, bool retryCacheHit)
    {
        if (!IsLoaded || MediaItem is not { } item) return;
        var renewed = PosterAddress(item) != url;
        if (renewed || retryCacheHit) RestartArtwork(canRetry: renewed);
    }

    private bool IsCurrentPosterLoad(MediaItem item, int version, CancellationToken ct)
    {
        return !_artworkSuspended && !ct.IsCancellationRequested &&
            version == _posterLoadVersion &&
            MediaItem?.ContentId == item.ContentId;
    }

    private void DetachOpeningPoster()
    {
        if (_openingPoster is not { } opening) return;
        _openingPoster = null;
        opening.Bitmap.ImageOpened -= PosterOpened;
        opening.Bitmap.ImageFailed -= PosterFailed;
    }

    private void PosterOpened(object sender, RoutedEventArgs args)
    {
        if (_openingPoster is not { } opening || !ReferenceEquals(sender, opening.Bitmap)) return;
        DetachOpeningPoster();
        if (opening.Version == _posterLoadVersion && ReferenceEquals(sender, _posterImage.Source)) RevealPoster();
    }

    private void PosterFailed(object sender, ExceptionRoutedEventArgs args)
    {
        if (_openingPoster is not { } opening || !ReferenceEquals(sender, opening.Bitmap)) return;
        DetachOpeningPoster();
        if (opening.Version != _posterLoadVersion || !ReferenceEquals(sender, _posterImage.Source) || MediaItem == null) return;
        opening.Images.RejectImageDecode(opening.Source);
        // A decode can fail before LoadPosterAsync releases its slot.
        CancelPosterLoad(clearImage: true);
        _artworkFallback.Visibility = Visibility.Visible;
        _ = _artworkFallback.ShowThumbhashAsync();
        RetryFailedPoster(opening.Url, opening.CanRetry);
    }

    private void CancelPosterLoad(bool clearImage)
    {
        try { _posterLoadCts?.Cancel(); } catch { }
        _posterLoadCts?.Dispose();
        _posterLoadCts = null;
        _posterLoadVersion++;

        if (!clearImage && _openingPoster == null)
            return;

        DetachOpeningPoster();
        _decodedPoster = null;
        _posterImage.Source = null;
        HidePoster();
    }

    // A recycled card clears at once: never fade the previous title's poster out.
    private void HidePoster()
    {
        _posterReveal.OpacityTransition = null;
        _posterReveal.Opacity = 0;
        _posterImage.Opacity = 0;
    }

    private void RevealPoster()
    {
        if (_posterImage.Source is null || _posterImage.Opacity >= 1) return;
        if (_posterImage.Source is BitmapImage bitmap)
            DecodedArtworkCache.Remember(_decodedPoster, bitmap, this);
        var waited = System.Diagnostics.Stopwatch.GetElapsedTime(_posterLoadStarted) > InstantReveal;
        var fade = waited && AnimationsEnabled;
        _posterImage.Opacity = 1;
        _posterReveal.OpacityTransition = fade ? _revealTransition ??= new ScalarTransition { Duration = RevealDuration } : null;
        _posterReveal.Opacity = 1;
        if (_artworkFallback.Visibility != Visibility.Visible) return;
        if (!fade) { _artworkFallback.Visibility = Visibility.Collapsed; return; }
        // Keep the blur under the poster until the fade ends, then drop it from the tree.
        if (_placeholderHideTimer is null)
        {
            _placeholderHideTimer = DispatcherQueue.CreateTimer();
            _placeholderHideTimer.Interval = RevealDuration + TimeSpan.FromMilliseconds(50);
            _placeholderHideTimer.IsRepeating = false;
            _placeholderHideTimer.Tick += (_, _) =>
            {
                // Only while a revealed poster still covers it: a rebind meanwhile owns the fallback.
                if (_posterImage.Source != null && _posterImage.Opacity >= 1)
                    _artworkFallback.Visibility = Visibility.Collapsed;
            };
        }
        _placeholderHideTimer.Stop();
        _placeholderHideTimer.Start();
    }

    private void OnTapped(object sender, TappedRoutedEventArgs e)
    {
        if (MediaItem == null)
            return;

        var libraryId = MediaNavigationContext.LibraryId(this);
        App.Services.GetRequiredService<ItemDetailPrefetchCache>().Prefetch(MediaItem.ContentId, libraryId);
        App.Services.GetRequiredService<NavigationService>()
            .Navigate<ItemDetailPage>(MediaNavigationContext.Detail(MediaItem.ContentId, libraryId));
    }

    private void OnPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        QueuePlaybackPrefetch();
        if (!CardPointerInteractionPolicy.ShouldRevealHoverActions(
                e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Touch))
            return;

        _isPointerOver = true;
        _posterHoverTransform.ScaleX = 1.06;
        _posterHoverTransform.ScaleY = 1.06;
        _cardHoverTransform.TranslateY = -4;
        _hoverBrighten.Opacity = 1;
        _moreButton.Opacity = 1;
        _moreButton.IsHitTestVisible = true;
        RevealQuickActions();
    }

    private void OnPointerExited(object sender, PointerRoutedEventArgs e)
    {
        _isPointerOver = false;
        CancelPlaybackPrefetch();
        ResetHoverVisuals();
        _moreButton.Opacity = 0;
        _moreButton.IsHitTestVisible = false;
        HideQuickActions(preserveVisibility: true);
    }

    private void OnGotFocus(object sender, RoutedEventArgs e)
    {
        QueuePlaybackPrefetch();
        _moreButton.Opacity = 1;
        _moreButton.IsHitTestVisible = true;
        RevealQuickActions();
    }

    private void OnLostFocus(object sender, RoutedEventArgs e)
    {
        CancelPlaybackPrefetch();
        if (!_isPointerOver)
        {
            _moreButton.Opacity = 0;
            _moreButton.IsHitTestVisible = false;
            HideQuickActions(preserveVisibility: true);
        }
    }

    private async void QueuePlaybackPrefetch()
    {
        var item = MediaItem;
        if (item == null)
            return;

        CancelPlaybackPrefetch();
        _playbackPrefetchCts = new CancellationTokenSource();
        var ct = _playbackPrefetchCts.Token;
        try
        {
            // Keep fast library scrolling free of speculative network work.
            // Only a pointer that settles on a playable card primes playback.
            await Task.Delay(140, ct);
            if (!ct.IsCancellationRequested && ReferenceEquals(MediaItem, item))
            {
                var libraryId = MediaNavigationContext.LibraryId(this);
                App.Services.GetRequiredService<ItemDetailPrefetchCache>().Prefetch(item.ContentId, libraryId);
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

    private void ResetHoverVisuals()
    {
        _posterHoverTransform.ScaleX = 1;
        _posterHoverTransform.ScaleY = 1;
        _cardHoverTransform.TranslateY = 0;
        _hoverBrighten.Opacity = 0;
    }

    private void MoreButton_Click(object sender, RoutedEventArgs e)
    {
        if (MediaItem == null)
            return;

        var item = MediaItem;
        var flyout = MediaItemMenu.Build(
            item,
            MediaItemMenu.Surface.Default,
            stateChanged: RefreshState, owner: this);
        flyout.ShowAt(_moreButton, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions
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
                RefreshState();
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
                RefreshState();
        }
        finally
        {
            _quickActionPending = false;
            SetQuickActionsEnabled(true);
        }
    }

    private void UpdateQuickActionState(MediaItem item)
    {
        ApplyOverlayHostGeometry();
        var preferences = App.Services.GetRequiredService<CardOverlayService>();
        var hasState = item.UserState != null && preferences.QuickActionsEnabled && preferences.QuickActionMode != "none";
        var showWatched = hasState && (preferences.QuickActionMode is "both" or "watched") && (item.Type is "movie" or "series");
        var showFavorite = hasState && (preferences.QuickActionMode is "both" or "favorites");
        var isWatched = item.UserState?.Played == true;
        var isFavorite = item.UserState?.IsFavorite == true;

        (_offerWatched, _offerFavorite) = (showWatched, showFavorite);
        _quickWatchedIcon.Glyph = isWatched ? "\uE7B3" : "\uED1A";
        _quickWatchedIcon.Foreground = isWatched
            ? new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x4A, 0xDE, 0x80))
            : new SolidColorBrush(Microsoft.UI.Colors.White);
        _quickFavoriteIcon.Glyph = isFavorite ? "\uEB52" : "\uEB51";
        _quickFavoriteIcon.Foreground = isFavorite
            ? new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0xF8, 0x71, 0x71))
            : new SolidColorBrush(Microsoft.UI.Colors.White);

        var watchedLabel = MediaItemCardActions.GetWatchedActionLabel(item.Type, isWatched);
        var favoriteLabel = SiloPlayer.Core.Localization.AppStrings.Get(isFavorite
            ? "web.detail.actions.removeFromFavorites" : "web.detail.actions.addToFavorites");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_quickWatchedButton, watchedLabel);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_quickFavoriteButton, favoriteLabel);
        ToolTipService.SetToolTip(_quickWatchedButton, watchedLabel);
        ToolTipService.SetToolTip(_quickFavoriteButton, favoriteLabel);
        ApplyActionLayout();
    }

    // Sizes and places the artwork actions for the card's own width, so none lies over another.
    private void ApplyActionLayout()
    {
        var quick = new List<Button>(2);
        if (_offerWatched) quick.Add(_quickWatchedButton);
        if (_offerFavorite) quick.Add(_quickFavoriteButton);
        var (geometry, arrangement) = PosterActionGeometryFactory.Arrange(PosterActionGeometryFactory.Create(
            MediaItem?.ItemSource, App.Services.GetRequiredService<UICustomizationService>().CardPresentation.PosterSize,
            XamlRoot?.Size.Width ?? 1280), Width, quick.Count);
        var size = geometry.TriggerSize;
        foreach (var button in new[] { _quickWatchedButton, _quickFavoriteButton, _moreButton })
        {
            button.Width = button.Height = size;
            if (button.Content is FontIcon icon) icon.FontSize = geometry.IconSize;
        }
        var bottom = _posterHeight - geometry.EdgeInset - size;
        SetLeft(_moreButton, Width - geometry.EdgeInset - size);
        SetTop(_moreButton, bottom);
        // A card with no room beside More keeps both actions in its menu.
        var offered = arrangement != PosterActionArrangement.MenuOnly;
        _quickWatchedButton.Visibility = offered && _offerWatched ? Visibility.Visible : Visibility.Collapsed;
        _quickFavoriteButton.Visibility = offered && _offerFavorite ? Visibility.Visible : Visibility.Collapsed;
        for (var index = 0; index < quick.Count; index++)
        {
            var stacked = arrangement == PosterActionArrangement.Stacked;
            SetLeft(quick[index], geometry.EdgeInset + (stacked ? 0 : index * (size + geometry.Gap)));
            SetTop(quick[index], stacked ? bottom - (quick.Count - 1 - index) * (size + geometry.Gap) : bottom);
        }
        // Actions that just appeared on a card already hovered or focused are shown with its More button.
        if (_isPointerOver || _moreButton.Opacity > 0) RevealQuickActions();
    }

    private void RevealQuickActions()
    {
        if (_quickWatchedButton.Visibility == Visibility.Visible)
        {
            _quickWatchedButton.Opacity = 1;
            _quickWatchedButton.IsHitTestVisible = true;
        }
        if (_quickFavoriteButton.Visibility == Visibility.Visible)
        {
            _quickFavoriteButton.Opacity = 1;
            _quickFavoriteButton.IsHitTestVisible = true;
        }
    }

    private void HideQuickActions(bool preserveVisibility = false)
    {
        _quickWatchedButton.Opacity = 0;
        _quickWatchedButton.IsHitTestVisible = false;
        _quickFavoriteButton.Opacity = 0;
        _quickFavoriteButton.IsHitTestVisible = false;
        if (!preserveVisibility)
        {
            _offerWatched = _offerFavorite = false;
            _quickWatchedButton.Visibility = Visibility.Collapsed;
            _quickFavoriteButton.Visibility = Visibility.Collapsed;
        }
    }

    private void SetQuickActionsEnabled(bool enabled)
    {
        _quickWatchedButton.IsEnabled = enabled;
        _quickFavoriteButton.IsEnabled = enabled;
    }

    private static StackPanel CreateOverlayHost(
        HorizontalAlignment horizontal,
        VerticalAlignment vertical,
        CardOverlayGeometry geometry) => new()
    {
        Orientation = Orientation.Vertical,
        Spacing = geometry.StackGap,
        HorizontalAlignment = horizontal,
        VerticalAlignment = vertical,
        Margin = new Thickness(geometry.EdgeInset),
        IsHitTestVisible = false,
    };

    // refit: false where the badges are about to be replaced, so the outgoing ones are not fitted first.
    private void ApplyOverlayHostGeometry(bool refit = true)
    {
        foreach (var host in new[] { _overlayTopLeft, _overlayTopRight, _overlayBottomLeft, _overlayBottomRight, _overlayLeftEdge, _overlayRightEdge })
        {
            host.Spacing = _overlayGeometry.StackGap;
            host.MaxWidth = Math.Max(0, Width - 2 - 2 * _overlayGeometry.EdgeInset);
        }

        var edge = _overlayGeometry.EdgeInset;
        _overlayTopLeft.Margin = new Thickness(edge);
        _overlayTopRight.Margin = new Thickness(edge);
        var bottom = _overlayGeometry.BadgeBottomInset(ListeningRatio(MediaItem) != null,
            App.Services.GetService<AccessibilityService>()?.TextScaleFactor ?? 1);
        _overlayBottomLeft.Margin = new Thickness(edge, edge, edge, bottom);
        _overlayBottomRight.Margin = new Thickness(edge, edge, edge, bottom);
        _overlayLeftEdge.Margin = _overlayRightEdge.Margin = new Thickness(edge);
        var overlays = App.Services.GetRequiredService<CardOverlayService>();
        _watchStatus.Update(MediaItem?.Type == "manga" ? null : MediaItem?.UserState, _overlayGeometry, borderInset: 0,
            showUnstarted: overlays.ShowUnstartedCountsFor(MediaItem));
        if (_watchStatus.Visibility == Visibility.Visible)
            _overlayTopLeft.MaxWidth = Math.Max(0, Width - 2 - 2 * edge - _watchStatus.ReservedWidth - _overlayGeometry.WatchGap);
        if (overlays.ManifestRevision < 25 && _watchStatus.Visibility == Visibility.Visible)
            _overlayTopRight.Margin = new Thickness(edge, Math.Max(edge, _watchStatus.BottomEdge + _overlayGeometry.StackGap), edge, edge);
        // Shown badges refit beside the mark; quick actions reset geometry after the bind.
        if (refit) _badges?.UpdateGeometry();
    }

    private CardBadgeHosts? _badges;
    private CardBadgeHosts Badges => _badges ??= new(_overlayTopLeft, _overlayTopRight, _overlayBottomLeft, _overlayBottomRight, _overlayLeftEdge, _overlayRightEdge);

    private void ClearOverlays()
    {
        ClearBookPresentation();
        Badges.Clear();
        _watchStatus.Update(null, _overlayGeometry, borderInset: 0);
    }

    /// <summary>Shows the item's corner badges; unchanged badges are kept, so rebinding creates no XAML.</summary>
    private void UpdateOverlays(MediaItem item)
    {
        var service = App.Services.GetRequiredService<CardOverlayService>();
        _overlayGeometry = CardOverlayGeometry.ForPoster(Width - 2, service.Preset);
        ApplyOverlayHostGeometry(refit: false);
        if (!service.IsLoaded)
            _ = EnsureOverlaysLoadedAsync(item, service);
        Badges.Show(CardBadgeHosts.For(item, service, _overlayGeometry.Scale, statusAndManga: true, upcoming: false));
    }

    private async Task EnsureOverlaysLoadedAsync(MediaItem item, CardOverlayService service)
    {
        try
        {
            await service.EnsureLoadedAsync();
            if (ReferenceEquals(MediaItem, item))
                UpdateOverlays(item);
        }
        catch { }
    }

    private void OnContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (MediaItem == null)
            return;

        var flyout = MediaItemMenu.Build(
            MediaItem,
            MediaItemMenu.Surface.Default,
            stateChanged: RefreshState, owner: this);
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

    private static Brush Brush(string key) =>
        (Brush)Application.Current.Resources[key];

    private static Button CreateQuickActionButton(FontIcon icon) => new()
    {
        Width = 32,
        Height = 32,
        MinWidth = 0,
        MinHeight = 0,
        Padding = new Thickness(0),
        CornerRadius = new CornerRadius(6),
        Background = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(170, 0, 0, 0)),
        BorderBrush = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(48, 255, 255, 255)),
        BorderThickness = new Thickness(1),
        Opacity = 0,
        IsHitTestVisible = false,
        Visibility = Visibility.Collapsed,
        Content = icon,
    };
}
