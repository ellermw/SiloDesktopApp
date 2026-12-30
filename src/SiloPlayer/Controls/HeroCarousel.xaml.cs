using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.Views;

namespace SiloPlayer.Controls;

public sealed partial class HeroCarousel : UserControl
{
    private IList<MediaItem>? _items;
    private int _currentIndex;
    private CancellationTokenSource? _heroTranslationCts;
    private MediaItem? _translationItem;
    private ApiRequestContext? _translationContext;
    private EpisodeSpoilerPreferences? _spoilerPreferences;
    private DispatcherTimer? _autoAdvanceTimer;
    private CancellationTokenSource? _imageCts;
    private FrameworkElement? _sizeRoot;
    private readonly AsyncLoadVersionGate _imageLoadGate = new();
    // Match the WebUI's single carousel pause state. Hover/focus pauses it,
    // leaving the hero resumes it, and the explicit control can resume while
    // the pointer is still over the hero.
    private bool _isPaused;
    private bool _isPointerOver;
    private bool _isKeyboardFocusWithin;
    // WebUI HeroBanner: a hero scrolled entirely out of view neither advances nor runs its rail; shown
    // again, it starts a fresh 8 s cycle.
    private bool _isOffScreen;
    private bool _animationsEnabled = true;
    private double _restingArrowOpacity;
    private double _titleAvailableWidth = 768;
    private string? _lastDisplayedContentId;
    private PlayerService? _player;
    private bool _playerSubscribed;
    private bool _previousMetadataWasText;
    public int? LibraryId { get; set; }

    // F-series hero polish:
    // - Crossfade between BackdropImageA / BackdropImageB. `_activeIsA`
    //   tracks which one is fading in or fully visible.
    // - Hover-reveal nav arrows (fade 0 → 1 on PointerEntered).
    private bool _activeIsA = true;
    private Storyboard? _backdropStoryboard;
    private TaskCompletionSource? _backdropFade;
    // _isPaused is the viewer's own Pause choice. Pointing at the hero or focusing inside it only holds the
    // slideshow: it must not flip the button to "Play slideshow", and leaving must not clear a pause the viewer
    // chose (official #4923).
    private bool _hostActive = true;
    private bool IsAutoAdvancePaused => _isPaused || _isPointerOver || _isKeyboardFocusWithin || _isOffScreen || !_hostActive;

    internal void SetHostActive(bool active)
    {
        if (_hostActive == active) return;
        _hostActive = active;
        if (active) ResumeCarouselCycleIfAllowed();
        else
        {
            StopAutoAdvance();
            PauseProgressRail();
        }
    }

    public static readonly DependencyProperty ItemsSourceProperty =
        DependencyProperty.Register(
            nameof(ItemsSource),
            typeof(IList<MediaItem>),
            typeof(HeroCarousel),
            new PropertyMetadata(null, OnItemsSourceChanged));

    public IList<MediaItem>? ItemsSource
    {
        get => (IList<MediaItem>?)GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    public static readonly DependencyProperty IsTallProperty =
        DependencyProperty.Register(
            nameof(IsTall),
            typeof(bool),
            typeof(HeroCarousel),
            new PropertyMetadata(false, OnIsTallChanged));

    public bool IsTall
    {
        get => (bool)GetValue(IsTallProperty);
        set => SetValue(IsTallProperty, value);
    }

    public HeroCarousel()
    {
        this.InitializeComponent();
        SiloPlayer.Services.AppLocalization.Register(this, () => { RefreshPrimaryAction(); SetCarouselPaused(_isPaused); if (_items != null && _currentIndex < _items.Count) { ApplyHeroHeading(_items[_currentIndex]); UpdateLocalizedMetadata(_items[_currentIndex]); } });
        SetPrimaryIcon("play");
        MoreInfoIcon.Children.Add(WebUiIcon.Create("info", 16, new SolidColorBrush(Microsoft.UI.Colors.White)));
        CreateProgressRail();
        EffectiveViewportChanged += OnEffectiveViewportChanged;
        RegisterPropertyChangedCallback(FlowDirectionProperty, (_, _) => UpdateHeroLogoAlignment());
    }

    private void OnEffectiveViewportChanged(FrameworkElement sender, EffectiveViewportChangedEventArgs args)
    {
        var viewport = args.EffectiveViewport;
        var onScreen = viewport.Width > 0 && viewport.Height > 0
            && viewport.X < ActualWidth && viewport.X + viewport.Width > 0
            && viewport.Y < ActualHeight && viewport.Y + viewport.Height > 0;
        if (onScreen != _isOffScreen) return;
        _isOffScreen = !onScreen;
        if (_isOffScreen)
        {
            StopAutoAdvance();
            PauseProgressRail();
        }
        else if (IsLoaded)
        {
            ResumeCarouselCycleIfAllowed();
        }
    }

    private static void OnItemsSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is HeroCarousel carousel)
        {
            var previousCount = carousel._items?.Count ?? 0;
            var previousContentId = carousel._items != null
                && carousel._currentIndex >= 0
                && carousel._currentIndex < carousel._items.Count
                    ? carousel._items[carousel._currentIndex].ContentId
                    : null;
            var nextItems = e.NewValue as IList<MediaItem>;
            carousel._items = nextItems;
            carousel._currentIndex = 0;
            if (!string.IsNullOrWhiteSpace(previousContentId) && nextItems is { Count: > 0 })
            {
                var preservedIndex = -1;
                for (var i = 0; i < nextItems.Count; i++)
                {
                    if (string.Equals(nextItems[i].ContentId, previousContentId, StringComparison.Ordinal))
                    {
                        preservedIndex = i;
                        break;
                    }
                }
                if (preservedIndex >= 0)
                    carousel._currentIndex = preservedIndex;
            }
            carousel.BuildDots();
            carousel.ShowCurrentItem();
            var currentContentId = nextItems is { Count: > 0 } ? nextItems[carousel._currentIndex].ContentId : null;
            var countChanged = previousCount != (nextItems?.Count ?? 0);
            if (carousel.IsLoaded && (countChanged
                || !string.Equals(previousContentId, currentContentId, StringComparison.Ordinal)))
            {
                carousel.StartAutoAdvance();
                // The same visible slide keeps its rail in ShowCurrentItem, but a new
                // slide count starts a fresh 8 s timer, so the rail restarts with it
                // (official #5452) instead of filling early and sitting full.
                if (countChanged) carousel.AnimateProgressRail();
            }
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _spoilerPreferences = App.Services.GetService<EpisodeSpoilerPreferences>();
        if (_spoilerPreferences != null) { _spoilerPreferences.Changed -= HeroSpoilersChanged; _spoilerPreferences.Changed += HeroSpoilersChanged; _ = LoadHeroSpoilersAsync(); }
        _animationsEnabled = AreSystemAnimationsEnabled();
        SubscribePlayer();
        RefreshPrimaryAction();
        _ = ConfigureHeroTranslationAsync();
        // Returning to a cached hero starts a fresh 8 s cycle, with the rail restarting empty alongside the timer (official #5121).
        ResumeCarouselCycleIfAllowed();
        UpdateThemeGradientColors();
        UpdateHeightFromWindow();
        AttachHeroTitleLogo();
        AttachScaleRoot();
        // A cached page may have missed a resize, a preference change or the end of a slide load.
        if (_imageCts == null && _items != null && _currentIndex < _items.Count) ShowSlideBackdrop(_items[_currentIndex]);
        else OnSlideArtworkChanged(_observedSlide, EventArgs.Empty); // a refresh while Home was away

        DetachSizeRoot();
        if (XamlRoot?.Content is FrameworkElement root)
        {
            _sizeRoot = root;
            _sizeRoot.SizeChanged += SizeRoot_SizeChanged;
        }
    }

    private void UpdateHeightFromWindow()
    {
        // WebUI's clamp is a minimum, not a content cap. The content's top
        // and bottom margins participate in native measure so wrapped titles,
        // translated actions and text scaling can grow beyond even 760px.
        if (XamlRoot?.Content is FrameworkElement root && root.ActualHeight > 0)
        {
            var heightRatio = IsTall
                ? root.ActualWidth >= 1024 ? 0.72 : 0.60
                : root.ActualWidth >= 1024 ? 0.66 : 0.54;
            MinHeight = IsTall
                ? Math.Clamp(root.ActualHeight * heightRatio, 420, 760)
                : Math.Clamp(root.ActualHeight * heightRatio, 380, 760);
            var width = root.ActualWidth;
            var titleSize = width >= 1280 ? 72d
                : width >= 1024 ? 60d
                : width >= 640 ? 48d
                : 36d;
            // text-4xl has40px leading; the larger display sizes use1em.
            SizeHeroText(HeroTitle, titleSize, width < 640 ? 40 : titleSize);
            SizeHeroText(HeroTitleShadow, titleSize, width < 640 ? 40 : titleSize);
            HeroTitle.LineStackingStrategy = HeroTitleShadow.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
            var (episodeSize, episodeLine) = HomeHeroTitle.EpisodeTitleType(width);
            SizeHeroText(HeroEpisodeTitle, episodeSize, episodeLine);
            SizeHeroText(HeroEpisodeTitleShadow, episodeSize, episodeLine);

            var gutter = width >= 1280 ? 48d
                : width >= 1024 ? 40d
                : width >= 640 ? 24d
                : 16d;
            var bottom = width >= 1024 ? 64d : width >= 640 ? 48d : 40d;
            var top = IsTall ? width >= 1024 ? 128d : width >= 640 ? 112d : 136d : 64d;
            // At narrow widths the Library counter starts below its marquee;
            // reserve its 28px target plus a gap before the title. On wider
            // layouts leave the bottom controls their own band above the fade.
            if (width >= 640 && SlideControlsPanel.Visibility == Visibility.Visible)
                bottom = Math.Max(bottom, (width >= 1024 ? 32 : 24) + 28 + 12);
            HeroContent.Margin = new Thickness(gutter, top, gutter, bottom);
            var contentWidth = ActualWidth > 0 ? ActualWidth : width;
            HeroContent.MaxWidth = Math.Min(768, Math.Max(0, contentWidth - (gutter * 2)));
            _titleAvailableWidth = HeroContent.MaxWidth;
            SizeHeroLogoBox(width);
            BalanceTitle();
            SizeHeroText(HeroOverview, width >= 640 ? 16 : 14, 28);
            HeroOverview.MaxLines = width >= 640 ? 3 : 2;

            var arrowSize = width >= 640 ? 36d : 28d;
            PrevButton.Width = PrevButton.Height = arrowSize;
            NextButton.Width = NextButton.Height = arrowSize;
            PrevButton.Margin = new Thickness(width >= 640 ? 20 : 12, 0, 0, 0);
            NextButton.Margin = new Thickness(0, 0, width >= 640 ? 20 : 12, 0);
            _restingArrowOpacity = width >= 1024 ? 0 : width >= 640 ? 0.8 : 0.6;
            if (!_isPointerOver)
            {
                PrevButton.Opacity = _restingArrowOpacity;
                NextButton.Opacity = _restingArrowOpacity;
            }

            if (width < 640)
            {
                SlideControlsPanel.VerticalAlignment = VerticalAlignment.Top;
                SlideControlsPanel.Margin = new Thickness(0, IsTall ? 96 : 16, 16, 0);
                ProgressRailContainer.Visibility = Visibility.Collapsed;
            }
            else
            {
                SlideControlsPanel.VerticalAlignment = VerticalAlignment.Bottom;
                SlideControlsPanel.Margin = new Thickness(0, 0,
                    width >= 1280 ? 48 : width >= 1024 ? 40 : 24,
                    width >= 1024 ? 32 : 24);
                ProgressRailContainer.Visibility = Visibility.Visible;
            }
            SlideControlsPanel.Spacing = width < 640 ? 8 : 12;
            SlideCounterSeparator.Visibility = width < 640 ? Visibility.Collapsed : Visibility.Visible;
            SlideCounterSlash.Visibility = width < 640 ? Visibility.Visible : Visibility.Collapsed;
            PauseCarouselIcon.FontSize = width < 640 ? 12 : 14;
            HeroBottomBorder.Visibility = HeroVignetteBorder.Visibility = IsTall ? Visibility.Collapsed : Visibility.Visible;
            HeroTopScrim.Visibility = IsTall ? Visibility.Visible : Visibility.Collapsed;
            UpdateThemeGradientColors();
        }
    }

    private void UpdateThemeGradientColors()
    {
        if (Application.Current.Resources["AppBackgroundColor"] is not Windows.UI.Color background)
            return;

        Windows.UI.Color WithAlpha(byte alpha) => Microsoft.UI.ColorHelper.FromArgb(
            alpha, background.R, background.G, background.B);

        HeroBottomTransparent.Color = WithAlpha(0);
        HeroBottomTransparent.Offset = IsTall ? .12 : .34;
        HeroBottomSoft.Offset = IsTall ? .30 : .50;
        HeroBottomMid.Offset = IsTall ? .52 : .70;
        HeroBottomStrong.Offset = IsTall ? .74 : .88;
        HeroBottomFull.Offset = IsTall ? .90 : 1;
        HeroBottomSoft.Color = WithAlpha(31);
        HeroBottomMid.Color = WithAlpha((byte)Math.Round(255 * (IsTall ? .45 : .48)));
        HeroBottomStrong.Color = WithAlpha((byte)Math.Round(255 * (IsTall ? .86 : .88)));
        HeroBottomFull.Color = WithAlpha(0xFF);
        HeroBottomSolid.Color = WithAlpha(0xFF);
        HeroTopStrong.Color = WithAlpha(179);
        HeroTopSoft.Color = WithAlpha(77);
        HeroLeftSolid.Color = WithAlpha(224);
        HeroLeftStrong.Color = WithAlpha(148);
        HeroLeftSoft.Color = WithAlpha(56);
        HeroLeftTransparent.Color = WithAlpha(0);
    }

    // The host viewport owns the minimum/breakpoints; our own width can be
    // smaller (for example, beside an open navigation pane).
    private void Hero_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width != e.PreviousSize.Width)
            UpdateHeightFromWindow();
        GrowBackdrop();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        StopAutoAdvance();
        PauseProgressRail();
        // Detaching the hero can leave hover or focus holds set without a matching exit event.
        _isPointerOver = false;
        _isKeyboardFocusWithin = false;
        if (_spoilerPreferences != null) _spoilerPreferences.Changed -= HeroSpoilersChanged;
        CancelHeroTranslation();
        UnsubscribePlayer();
        CancelBackdropLoad(clearImages: false);
        FinishBackdropFade();
        DetachHeroTitleLogo();
        DetachScaleRoot();
        DetachSizeRoot();
    }

    private void SizeRoot_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateHeightFromWindow();

    private void DetachSizeRoot()
    {
        if (_sizeRoot == null) return;
        _sizeRoot.SizeChanged -= SizeRoot_SizeChanged;
        _sizeRoot = null;
    }

    private void StartAutoAdvance()
    {
        StopAutoAdvance();
        if (!_animationsEnabled || _items == null || _items.Count <= 1 || IsAutoAdvancePaused)
            return;
        _autoAdvanceTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        _autoAdvanceTimer.Tick += (_, _) => NavigateNext();
        _autoAdvanceTimer.Start();
    }

    private void StopAutoAdvance()
    {
        _autoAdvanceTimer?.Stop();
        _autoAdvanceTimer = null;
    }

    private void ResetAutoAdvance()
    {
        // Restart the timer when user interacts
        if (!IsAutoAdvancePaused && _autoAdvanceTimer != null)
        {
            _autoAdvanceTimer.Stop();
            _autoAdvanceTimer.Start();
        }
    }

    private void PrevButton_Click(object sender, RoutedEventArgs e)
    {
        NavigatePrev();
        ResetAutoAdvance();
    }

    private void NextButton_Click(object sender, RoutedEventArgs e)
    {
        NavigateNext();
        ResetAutoAdvance();
    }

    private void NavigateNext()
    {
        if (_items == null || _items.Count == 0) return;
        _currentIndex = (_currentIndex + 1) % _items.Count;
        ShowCurrentItem();
    }

    private void NavigatePrev()
    {
        if (_items == null || _items.Count == 0) return;
        _currentIndex = (_currentIndex - 1 + _items.Count) % _items.Count;
        ShowCurrentItem();
    }

    private void BuildDots()
    {
        DotsPanel.Children.Clear();
        if (_items == null) return;

        for (int i = 0; i < _items.Count; i++)
        {
            var dot = new Ellipse
            {
                Width = 8,
                Height = 8,
                Fill = i == _currentIndex
                    ? (Brush)Application.Current.Resources["AccentBrush"]
                    : (Brush)Application.Current.Resources["SecondaryTextBrush"],
                Opacity = i == _currentIndex ? 1.0 : 0.5
            };

            var index = i;
            dot.Tapped += (_, _) =>
            {
                _currentIndex = index;
                ShowCurrentItem();
                ResetAutoAdvance();
            };

            DotsPanel.Children.Add(dot);
        }
    }

    private void UpdateDots()
    {
        for (int i = 0; i < DotsPanel.Children.Count; i++)
        {
            if (DotsPanel.Children[i] is Ellipse dot)
            {
                dot.Fill = i == _currentIndex
                    ? (Brush)Application.Current.Resources["AccentBrush"]
                    : (Brush)Application.Current.Resources["SecondaryTextBrush"];
                dot.Opacity = i == _currentIndex ? 1.0 : 0.5;
            }
        }
    }

    private void ShowCurrentItem()
    {
        if (_items == null || _items.Count == 0 || _currentIndex >= _items.Count)
        {
            ObserveSlide(null);
            CancelBackdropLoad(clearImages: true);
            CancelHeroTranslation();
            ReleaseHeroLogoLoads();
            _logoBitmaps.Clear();
            ShowTitleText();
            Visibility = Visibility.Collapsed;
            return;
        }

        Visibility = Visibility.Visible;
        var item = _items[_currentIndex];
        var isSameVisibleSlide = string.Equals(_lastDisplayedContentId, item.ContentId, StringComparison.Ordinal);
        _lastDisplayedContentId = item.ContentId;
        ObserveSlide(item);

        var ambient = ThumbhashDecoder.GetAmbientColor(item.BackdropThumbhash);
        if (ambient.HasValue)
        {
            AmbientGlowColor.Color = Microsoft.UI.ColorHelper.FromArgb(
                0xFF, ambient.Value.R, ambient.Value.G, ambient.Value.B);
        }

        ApplyHeroHeading(item);
        BalanceTitle();
        ApplyHeroTitle(item);
        HeroOverview.Text = item.Overview ?? "";
        HeroTranslationLabel.Visibility = !HideHeroOverview(item) && !string.IsNullOrWhiteSpace(item.Overview) && MachineTranslationPresentation.HasField(item.MachineTranslatedFields)
            ? Visibility.Visible : Visibility.Collapsed;
        _ = ConfigureHeroTranslationAsync();
        HeroOverview.Visibility = string.IsNullOrEmpty(item.Overview) || HideHeroOverview(item) ? Visibility.Collapsed : Visibility.Visible;
        UpdatePrimaryAction(item);

        // Slide counter: "01 / 04"
        SlideCounterText.Text = $"{(_currentIndex + 1):D2} / {_items.Count:D2}";
        SlideCounterCurrent.Text = $"{(_currentIndex + 1):D2}";
        SlideCounterTotal.Text = $"{_items.Count:D2}";

        // The current WebUI keeps the active hero slide mounted when home
        // sections refresh with updated item data. Keep the rail/backdrop
        // stable for the same content id so background refreshes don't make
        // the hero look like it jumped or restarted.
        if (!isSameVisibleSlide)
            AnimateProgressRail();

        UpdateLocalizedMetadata(item);
        SlideControlsPanel.Visibility = _items.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        PrevButton.Visibility = _items.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        NextButton.Visibility = _items.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        UpdateHeightFromWindow();

        UpdateDots();

        ShowSlideBackdrop(item);
    }

    private void ShowSlideBackdrop(MediaItem item)
    {
        if (_shownBackdrop is not { } shown || shown.Item.ContentId != item.ContentId || shown.Hidden != HideBackdrop(item)
            || !ArtworkRungs.AreSizesOfOneArtwork(_lastDisplayedBackdropUrl, item.BackdropUrl))
        {
            ShowBackdrop(item);
            return;
        }

        CancelBackdropLoad(clearImages: false);
        if (ArtworkRungs.IsWider(_lastDisplayedBackdropUrl, item.BackdropUrl))
            _ = LoadBackdropAsync(item, _imageLoadGate.BeginNextLoad());
        else
        {
            _shownBackdrop = shown with { Item = item };
            GrowBackdrop();
        }
    }

    private MediaItem? _observedSlide;
    private string? _requestedBackdropUrl;
    private string? _lastDisplayedBackdropUrl;

    private void ObserveSlide(MediaItem? item)
    {
        if (ReferenceEquals(_observedSlide, item)) return;
        if (_observedSlide != null) _observedSlide.ArtworkUrlsChanged -= OnSlideArtworkChanged;
        _observedSlide = item;
        if (_observedSlide != null) _observedSlide.ArtworkUrlsChanged += OnSlideArtworkChanged;
    }

    // A refresh keeps the slide's item and renews its links. A section that has just become the hero was read at card
    // size before: its backdrop then arrives in a wider size, which fades in over the one on screen.
    private void OnSlideArtworkChanged(object? sender, EventArgs e)
    {
        if (!IsLoaded || !ReferenceEquals(sender, _observedSlide) || _observedSlide is not { } item) return;
        // After a failed first load the visible layer may still belong to the previous slide.
        if (_requestedBackdropUrl is { } pending ? ArtworkRungs.IsWider(pending, item.BackdropUrl) : !IsBackdropShown(item.BackdropUrl))
            ShowSlideBackdrop(item);
    }

    // The same picture in a size no wider than the one on screen is not loaded again.
    private bool IsBackdropShown(string? url) => string.Equals(_lastDisplayedBackdropUrl, url, StringComparison.Ordinal)
        || ArtworkRungs.AreSizesOfOneArtwork(_lastDisplayedBackdropUrl, url) && !ArtworkRungs.IsWider(_lastDisplayedBackdropUrl, url);

    private bool HasEpisodeTitle => HeroEpisodeTitleHost.Visibility == Visibility.Visible;

    // A size the window's width chooses, run again on every slide and resize: the profile's text size stays on top.
    private static void SizeHeroText(TextBlock text, double fontSize, double lineHeight)
    {
        if (App.Services.GetService<SiloPlayer.Services.AccessibilityService>() is { } accessibility)
        {
            accessibility.SetLayoutTextSize(text, fontSize, lineHeight);
            return;
        }
        text.FontSize = fontSize;
        text.LineHeight = lineHeight;
    }

    // Official #6545: an episode slide is headed by its series, with the episode's own title beneath. A server
    // that sends no series title keeps the episode title as the heading.
    private void ApplyHeroHeading(MediaItem item)
    {
        var heading = HomeHeroTitle.Heading(item.Type, item.Title, item.SeriesTitle, item.EpisodeNumber);
        var episodeTitle = HomeHeroTitle.EpisodeTitle(item.Type, item.Title, item.SeriesTitle, item.EpisodeNumber);
        HeroTitle.Text = heading;
        HeroTitleShadow.Text = heading;
        HeroEpisodeTitle.Text = episodeTitle ?? "";
        HeroEpisodeTitleShadow.Text = episodeTitle ?? "";
        HeroEpisodeTitleHost.Visibility = episodeTitle is null ? Visibility.Collapsed : Visibility.Visible;
        // A screen reader hears both, also when the next slide is another episode of the same series.
        // An untitled episode has no second line, but is still told apart from the next one by its "Episode N".
        var spokenEpisode = episodeTitle ?? (HomeHeroTitle.SeriesHeading(item.Type, item.SeriesTitle) is not null
            && SiloPlayer.Core.Services.EpisodeLabels.Name(item.EpisodeNumber, item.Title) is { Length: > 0 } name ? name : null);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(HeroTitle, HomeHeroTitle.SpokenHeading(heading, spokenEpisode));
    }

    private void UpdateLocalizedMetadata(MediaItem item)
    {
        HeroMetaPillsRow.Children.Clear();
        _previousMetadataWasText = false;
        var runtimeSeconds = item.Runtime > 0 && double.IsFinite(item.Runtime * 60d)
            ? item.Runtime * 60d : item.DurationSeconds;
        var runtime = FormatRuntime(runtimeSeconds);
        var contentRating = item.ContentRating?.Trim().ToUpperInvariant();
        if (item.Type == "episode")
        {
            if (SiloPlayer.Helpers.DateTimeDisplay.EpisodeAirDate(item.EpisodeLabels, item.AirDate) is { } dateLabel)
                AddHeroMeta(dateLabel);
            else if (item.SeasonNumber is >= 0 && item.EpisodeNumber is >= 0)
                AddHeroMeta(SiloPlayer.Core.Localization.AppStrings.Get("web.home.hero.episodeIdentity", new Dictionary<string, object?> { ["season"] = item.SeasonNumber, ["episode"] = item.EpisodeNumber }));
            if (runtime != null) AddHeroMeta(runtime);
            if (!string.IsNullOrEmpty(contentRating)) AddHeroMeta(contentRating);
        }
        else
        {
            if (item.Year > 0)
                AddHeroMeta(item.Year.ToString(SiloPlayer.Core.Localization.AppStrings.FormatCulture));
            if (runtime != null)
                AddHeroMeta(runtime);
            var primaryRating = RatingPresentation.PrimaryCardRating(item.RatingImdb, item.RatingTmdb);
            if (primaryRating != null)
            {
                var entry = DisplayRatingEntry.Create(primaryRating, small: true, foreground: new SolidColorBrush(Microsoft.UI.Colors.White));
                entry.Opacity = .85;
                HeroMetaPillsRow.Children.Add(entry);
                _previousMetadataWasText = false;
            }
            foreach (var genre in item.Genres.Select(genre => genre.Trim()).Where(genre => genre.Length > 0).Distinct().Take(2))
                AddHeroMeta(genre);
            if (!string.IsNullOrEmpty(contentRating)) AddHeroMeta(contentRating);
        }

        HeroMetaPillsRow.Visibility = HeroMetaPillsRow.Children.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        // The next slide's line can be as wide as the last one, so it is reported as rebuilt for the app's text size.
        SiloPlayer.Services.TextSizeWatch.Rebuilt(HeroMetaPillsRow);
    }

    private void CancelBackdropLoad(bool clearImages)
    {
        _imageLoadGate.Cancel();
        _requestedBackdropUrl = null;
        try { _imageCts?.Cancel(); } catch { }
        _imageCts = null;
        CancelBackdropGrowth();

        if (!clearImages)
            return;

        FinishBackdropFade();
        _shownBackdrop = null;
        _lastDisplayedBackdropUrl = null;
        BackdropImageA.ClearValue(BackdropImage.SourceProperty);
        BackdropImageB.ClearValue(BackdropImage.SourceProperty);
        _lastDisplayedContentId = null;
    }

    private bool HideHeroOverview(MediaItem item) => item.Type == "episode" && _spoilerPreferences?.HideOverviews == true
        && EpisodeSpoilerPolicy.IsUnwatched(item.UserState?.Played, item.UserState?.IsInProgress, item.PositionSeconds);
    private async Task LoadHeroSpoilersAsync()
    {
        if (_spoilerPreferences == null) return;
        try { await _spoilerPreferences.EnsureLoadedAsync(); if (IsLoaded) HeroSpoilersChanged(this, EventArgs.Empty); } catch (OperationCanceledException) { }
    }
    private void HeroSpoilersChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(() =>
    {
        if (!IsLoaded) return;
        CancelHeroTranslation();
        ShowCurrentItem();
    });

    private void CancelHeroTranslation()
    {
        _heroTranslationCts?.Cancel();
        _heroTranslationCts?.Dispose();
        _heroTranslationCts = null;
        _translationItem = null;
        _translationContext = null;
        HeroOverview.Opacity = 1;
    }

    private async Task ConfigureHeroTranslationAsync()
    {
        if (!IsLoaded || _items == null || _currentIndex >= _items.Count) return;
        var item = _items[_currentIndex];
        var api = App.Services.GetRequiredService<CatalogApi>();
        var context = api.CaptureContext();
        if (ReferenceEquals(_translationItem, item) && _translationContext == context) return;
        CancelHeroTranslation();
        _translationItem = item;
        _translationContext = context;
        HeroTranslateButton.Visibility = Visibility.Collapsed;
        if (string.IsNullOrWhiteSpace(item.PendingTranslationLanguage) || HideHeroOverview(item)) return;
        var cts = new CancellationTokenSource();
        _heroTranslationCts = cts;
        try
        {
            var status = await api.GetMetadataAiStatusAsync(cts.Token);
            if (!IsCurrentHeroTranslation(item, context, cts.Token) || !status.Enabled) return;
            if (status.OnView == "auto") await TranslateHeroAsync(item, context, cts);
            else if (status.OnView == "button")
            {
                SiloPlayer.Controls.MediaItemCardActions.BindText(HeroTranslateButton, "Content", element => element.Content = SiloPlayer.Core.Localization.AppStrings.Get("web.detail.translation.translate", fallback: "Translate description"));
                HeroTranslateButton.IsEnabled = true;
                HeroTranslateButton.Visibility = Visibility.Visible;
            }
        }
        catch { }
    }

    private bool IsCurrentHeroTranslation(MediaItem item, ApiRequestContext context, CancellationToken ct)
        => !ct.IsCancellationRequested && IsLoaded && App.Services.GetRequiredService<CatalogApi>().IsCurrentContext(context)
            && _items != null && _currentIndex < _items.Count && ReferenceEquals(_items[_currentIndex], item);

    private async void HeroTranslateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_translationItem != null && _translationContext is { } context && _heroTranslationCts != null && HeroTranslateButton.IsEnabled)
        {
            if (_heroTranslationCts.IsCancellationRequested) { _heroTranslationCts.Dispose(); _heroTranslationCts = new(); }
            await TranslateHeroAsync(_translationItem, context, _heroTranslationCts);
        }
    }

    private async Task TranslateHeroAsync(MediaItem item, ApiRequestContext context, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        if (string.IsNullOrWhiteSpace(item.PendingTranslationLanguage) || !IsCurrentHeroTranslation(item, context, ct)) return;
        cts.CancelAfter(TimeSpan.FromSeconds(45));
        HeroTranslateButton.Visibility = Visibility.Visible;
        HeroTranslateButton.IsEnabled = false;
        MediaItemCardActions.BindText(HeroTranslateButton, "Content", element => element.Content = SiloPlayer.Core.Localization.AppStrings.Get("web.detail.translation.translating"));
        HeroOverview.Opacity = 0.55;
        var api = App.Services.GetRequiredService<CatalogApi>();
        try
        {
            await api.TranslateItemDescriptionAsync(item.ContentId, item.PendingTranslationLanguage, ct);
            while (IsCurrentHeroTranslation(item, context, ct))
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
                if (!IsCurrentHeroTranslation(item, context, ct)) return;
                var detail = await api.GetItemDetailAsync(item.ContentId, ct);
                if (!IsCurrentHeroTranslation(item, context, ct)) return;
                item.Overview = detail.Overview;
                item.MachineTranslatedFields = detail.MachineTranslatedFields;
                item.PendingTranslationLanguage = detail.PendingTranslationLanguage;
                HeroOverview.Text = item.Overview;
                HeroOverview.Visibility = string.IsNullOrWhiteSpace(item.Overview) ? Visibility.Collapsed : Visibility.Visible;
                HeroTranslationLabel.Visibility = MachineTranslationPresentation.HasField(item.MachineTranslatedFields) && !string.IsNullOrWhiteSpace(item.Overview) ? Visibility.Visible : Visibility.Collapsed;
                if (string.IsNullOrWhiteSpace(item.PendingTranslationLanguage)) { HeroTranslateButton.Visibility = Visibility.Collapsed; break; }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (IsCurrentHeroTranslation(item, context, ct)) App.Services.GetRequiredService<ToastService>().Error(ex, SiloPlayer.Controls.MediaItemCardActions.Problem(ex)); }
        finally
        {
            if (ReferenceEquals(_translationItem, item) && IsLoaded && api.IsCurrentContext(context))
            { HeroOverview.Opacity = 1; HeroTranslateButton.IsEnabled = true; SiloPlayer.Controls.MediaItemCardActions.BindText(HeroTranslateButton, "Content", element => element.Content = SiloPlayer.Core.Localization.AppStrings.Get("web.detail.translation.translate", fallback: "Translate description")); }
        }
    }

    private bool IsCurrentBackdropLoad(int version, CancellationToken ct) =>
        !ct.IsCancellationRequested && _imageLoadGate.IsCurrent(version);

    private async void PlayButton_Click(object sender, RoutedEventArgs e)
    {
        if (_items == null || _items.Count == 0 || _currentIndex >= _items.Count) return;
        var item = _items[_currentIndex];
        var nav = App.Services.GetRequiredService<NavigationService>();
        if (item.Type.Equals("ebook", StringComparison.OrdinalIgnoreCase))
        {
            nav.Navigate<EbookReaderPage>(new EbookReaderNavigation(item.ContentId, LibraryId: LibraryId));
            return;
        }

        if (item.Type is not ("movie" or "episode" or "audiobook"))
        {
            nav.Navigate<ItemDetailPage>(MediaNavigationContext.Detail(item.ContentId, LibraryId));
            return;
        }

        try
        {
            var player = App.Services.GetRequiredService<PlayerService>();
            if (item.Type.Equals("audiobook", StringComparison.OrdinalIgnoreCase) &&
                player.IsAudiobook &&
                string.Equals(player.ContentId, item.ContentId, StringComparison.Ordinal))
            {
                player.ToggleAudiobookPlayback();
                UpdatePrimaryAction(item);
                return;
            }

            await player.PlayAsync(item.ContentId, libraryId: LibraryId);
            UpdatePrimaryAction(item);
        }
        catch (Exception ex)
        {
            App.MainWindowInstance?.ShowPlaybackError($"Failed to start playback: {ex.Message}");
        }
    }

    private static void OnIsTallChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is HeroCarousel carousel)
            carousel.UpdateHeightFromWindow();
    }

    private void MoreInfoButton_Click(object sender, RoutedEventArgs e)
    {
        if (_items == null || _items.Count == 0 || _currentIndex >= _items.Count) return;
        App.Services.GetRequiredService<NavigationService>()
            .Navigate<ItemDetailPage>(MediaNavigationContext.Detail(_items[_currentIndex].ContentId, LibraryId));
    }

    private void UpdatePrimaryAction(MediaItem item)
    {
        if (item.Type.Equals("ebook", StringComparison.OrdinalIgnoreCase))
        {
            SiloPlayer.Controls.MediaItemCardActions.BindText(PlayButtonText, "Text", element => element.Text = SiloPlayer.Core.Localization.AppStrings.Get("web.detail.books.read", fallback: "Read"));
            SetPrimaryIcon("read");
            return;
        }

        SetPrimaryIcon("play");
        if (!item.Type.Equals("audiobook", StringComparison.OrdinalIgnoreCase))
        {
            SiloPlayer.Controls.MediaItemCardActions.BindText(PlayButtonText, "Text", element => element.Text = SiloPlayer.Core.Localization.AppStrings.Get("web.detail.actions.play", fallback: "Play"));
            return;
        }

        var player = App.Services.GetRequiredService<PlayerService>();
        if (player.IsAudiobook && string.Equals(player.ContentId, item.ContentId, StringComparison.Ordinal))
        {
            var paused = player.IsAudiobookPaused;
            SiloPlayer.Controls.MediaItemCardActions.BindText(PlayButtonText, "Text", element => element.Text = paused ? SiloPlayer.Core.Localization.AppStrings.Get("web.detail.actions.resume", fallback: "Resume") : SiloPlayer.Core.Localization.AppStrings.Get("web.detail.audiobook.pause", fallback: "Pause"));
            SetPrimaryIcon(paused ? "play" : "pause");
        }
        else if ((item.PositionSeconds ?? 0) > 0 &&
                 ((item.DurationSeconds ?? 0) <= 0 || item.PositionSeconds < item.DurationSeconds))
        {
            SiloPlayer.Controls.MediaItemCardActions.BindText(PlayButtonText, "Text", element => element.Text = SiloPlayer.Core.Localization.AppStrings.Get("web.detail.actions.resume", fallback: "Resume"));
        }
        else if (item.UserState?.Played == true)
        {
            SiloPlayer.Controls.MediaItemCardActions.BindText(PlayButtonText, "Text", element => element.Text = SiloPlayer.Core.Localization.AppStrings.Get("web.home.hero.listenAgain", fallback: "Listen Again"));
        }
        else
        {
            SiloPlayer.Controls.MediaItemCardActions.BindText(PlayButtonText, "Text", element => element.Text = SiloPlayer.Core.Localization.AppStrings.Get("web.detail.audiobook.listen", fallback: "Listen"));
        }
    }

    private void SubscribePlayer()
    {
        _player ??= App.Services.GetRequiredService<PlayerService>();
        if (_playerSubscribed) return;
        _playerSubscribed = true;
        _player.PauseChanged += OnPlayerPauseChanged;
        _player.ContentLoaded += OnPlayerContentChanged;
    }

    private void UnsubscribePlayer()
    {
        if (!_playerSubscribed || _player == null) return;
        _playerSubscribed = false;
        _player.PauseChanged -= OnPlayerPauseChanged;
        _player.ContentLoaded -= OnPlayerContentChanged;
    }

    private void OnPlayerPauseChanged(bool _) => DispatcherQueue.TryEnqueue(RefreshPrimaryAction);
    private void OnPlayerContentChanged() => DispatcherQueue.TryEnqueue(RefreshPrimaryAction);
    private void RefreshPrimaryAction()
    {
        if (!IsLoaded || _items == null || _currentIndex >= _items.Count) return;
        UpdatePrimaryAction(_items[_currentIndex]);
    }

    private static string? FormatRuntime(double? seconds)
    {
        if (seconds is null or <= 0 || !double.IsFinite(seconds.Value)) return null;
        var minutes = (int)Math.Round(seconds.Value / 60d, MidpointRounding.AwayFromZero);
        if (minutes <= 0) return null;
        if (minutes < 60) return SiloPlayer.Core.Localization.AppStrings.Get("web.home.hero.runtimeMinutes", new Dictionary<string, object?> { ["minutes"] = minutes });
        var hours = minutes / 60;
        var remainder = minutes % 60;
        return remainder == 0 ? SiloPlayer.Core.Localization.AppStrings.Get("web.home.hero.runtimeHours", new Dictionary<string, object?> { ["hours"] = hours }) : SiloPlayer.Core.Localization.AppStrings.Get("web.home.hero.runtimeHoursMinutes", new Dictionary<string, object?> { ["hours"] = hours, ["minutes"] = remainder });
    }

    private void SetPrimaryIcon(string action)
    {
        PlayButtonIcon.Children.Clear();
        PlayButtonIcon.Children.Add(HeroActionIcon.Create(action, (Brush)Application.Current.Resources["AccentForegroundBrush"]));
    }

    private async Task LoadBackdropAsync(MediaItem item, int version)
    {
        using var load = _imageCts = new CancellationTokenSource();
        var ct = load.Token;
        var hidden = HideBackdrop(item);
        byte[]? bytes = null;
        try
        {
            _spoilerPreferences ??= App.Services.GetService<EpisodeSpoilerPreferences>();
            if (item.Type == "episode" && _spoilerPreferences != null) await _spoilerPreferences.EnsureLoadedAsync(ct);
            if (!IsCurrentBackdropLoad(version, ct)) return;
            hidden = HideBackdrop(item);
            _requestedBackdropUrl = item.BackdropUrl;
            if (!string.IsNullOrEmpty(_requestedBackdropUrl)) bytes = await ReadBackdropAsync(item, hidden, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (Exception) { /* A failed read or blur uses the same safe fallback as missing artwork. */ }

        // The download can overlap the preceding transition, but its outgoing layer is not reusable yet.
        if (!IsCurrentBackdropLoad(version, ct)) return;
        if (_backdropFade != null)
        {
            try { await _backdropFade.Task.WaitAsync(ct); }
            catch (OperationCanceledException) { return; }
        }
        if (!IsCurrentBackdropLoad(version, ct)) return;
        BackdropPicture? picture = null;
        if (bytes != null)
        {
            try
            {
                App.SetPerfBreadcrumb("Hero backdrop decode start");
                do
                {
                    picture = await DecodeBackdropAsync(bytes, ct);
                    if (!IsCurrentBackdropLoad(version, ct)) return;
                } while (!FitsBackdropFrame(picture));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception) { picture = null; /* Undecodable image: fall through to the placeholder. */ }
            if (!IsCurrentBackdropLoad(version, ct)) return;
        }
        if (hidden != HideBackdrop(item))
        {
            ShowBackdrop(item);
            return;
        }

        var url = _requestedBackdropUrl;
        _requestedBackdropUrl = null;
        // Reconciliation can renew the same size while its old signature is still in flight.
        // Keep a successful decode, but try the latest link before showing a fallback.
        if (picture == null && url != null && url != item.BackdropUrl && !string.IsNullOrEmpty(item.BackdropUrl))
        {
            ShowSlideBackdrop(item);
            return;
        }
        // A failed size upgrade must not replace a usable picture with a placeholder.
        if (picture == null && _shownBackdrop is { } shown && shown.Item.ContentId == item.ContentId
            && shown.Hidden == hidden && ArtworkRungs.IsWider(_lastDisplayedBackdropUrl, url))
        {
            _imageCts = null;
            return;
        }

        var incoming = _activeIsA ? BackdropImageB : BackdropImageA;
        var placeholder = picture == null && !hidden ? BackdropPlaceholder(item.BackdropThumbhash) : null;
        DependencyObject? owner = this;
        while (owner is not null and not Page) owner = VisualTreeHelper.GetParent(owner);
        using (UiStallLog.Shared.Measure("hero-backdrop", UiStallMonitor.LocationOf(owner)))
        {
            CancelBackdropGrowth();
            _imageCts = null;
            _outgoingBackdrop = _shownBackdrop;
            _lastDisplayedBackdropUrl = picture == null ? null : url;
            // A fallback owns no decoded picture: never grow it, and retry its URL on the next refresh.
            _shownBackdrop = new(item, incoming, picture, hidden, picture == null ? null : ArtworkKey(item),
                placeholder == null ? null : item.BackdropThumbhash);
            if (picture != null) incoming.Source = picture.Bitmap;
            else if (placeholder != null) incoming.Source = placeholder;
            else incoming.ClearValue(BackdropImage.SourceProperty);
            Crossfade();
        }
        App.SetPerfBreadcrumb("Hero backdrop source end");
        GrowBackdrop();
    }

    private static WriteableBitmap? BackdropPlaceholder(string? thumbhash)
    {
        if (string.IsNullOrEmpty(thumbhash)) return null;
        try
        {
            var decoded = ThumbhashDecoder.Decode(thumbhash);
            var bitmap = new WriteableBitmap(decoded.Width, decoded.Height);
            var bgra = decoded.Rgba;
            for (int i = 0; i < bgra.Length; i += 4)
                (bgra[i], bgra[i + 2]) = (bgra[i + 2], bgra[i]);
            System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.CopyTo(bgra, bitmap.PixelBuffer);
            bitmap.Invalidate();
            return bitmap;
        }
        catch { return null; }
    }

    /// <summary>
    /// Animate opacity between the two backdrop layers: the new one fades
    /// from 0 → 1 and the previous from 1 → 0 over 1000 ms. Mirrors the
    /// webui <c>transition-opacity duration-1000</c> hero crossfade.
    /// </summary>
    private void Crossfade()
    {
        var incoming = _activeIsA ? BackdropImageB : BackdropImageA;
        var outgoing = _activeIsA ? BackdropImageA : BackdropImageB;

        _activeIsA = !_activeIsA;
        if (!_animationsEnabled || !IsLoaded)
        {
            FinishBackdropFade();
            return;
        }

        _backdropFade = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var sb = _backdropStoryboard = new Storyboard();
        sb.Children.Add(BuildOpacity(incoming, 1, 1000));
        sb.Children.Add(BuildOpacity(outgoing, 0, 1000));
        sb.Completed += (_, _) => { if (ReferenceEquals(_backdropStoryboard, sb)) FinishBackdropFade(); };
        sb.Begin();
    }

    private void FinishBackdropFade()
    {
        var storyboard = _backdropStoryboard;
        _backdropStoryboard = null;
        storyboard?.Stop();
        BackdropImageA.Opacity = _activeIsA ? 1 : 0;
        BackdropImageB.Opacity = _activeIsA ? 0 : 1;
        _outgoingBackdrop?.Layer.ClearValue(BackdropImage.SourceProperty);
        _outgoingBackdrop = null;
        _backdropFade?.TrySetResult();
        _backdropFade = null;
    }

    private static DoubleAnimation BuildOpacity(DependencyObject target, double to, int durationMs)
    {
        var anim = new DoubleAnimation
        {
            To = to,
            Duration = new Duration(TimeSpan.FromMilliseconds(durationMs)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut },
        };
        Storyboard.SetTarget(anim, target);
        Storyboard.SetTargetProperty(anim, "Opacity");
        return anim;
    }

    // ── Hero metadata pill builder ──────────────────────────────────────

    private void AddHeroMeta(string text)
    {
        var entry = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (_previousMetadataWasText)
            entry.Children.Add(new TextBlock
            {
                Text = "\u00B7", FontSize = 13.12, CharacterSpacing = 20,
                Opacity = .55, Margin = new Thickness(9.6, 0, 9.6, 0),
                Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
                VerticalAlignment = VerticalAlignment.Center,
            });
        entry.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 13.12,
            CharacterSpacing = 20,
            FontWeight = Microsoft.UI.Text.FontWeights.Medium,
            Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
            Opacity = 0.85,
            VerticalAlignment = VerticalAlignment.Center,
        });
        HeroMetaPillsRow.Children.Add(entry);
        _previousMetadataWasText = true;
    }

    private void BalanceTitle()
    {
        if (HeroTitle.LineHeight <= 0)
        {
            HeroTitle.MaxWidth = HeroTitleShadow.MaxWidth = _titleAvailableWidth;
            return;
        }
        // CSS text-wrap:balance reduces the wrapping width while preserving
        // the line count. Keep the string/accessibility text intact and bound
        // measurement work to12 iterations when the title or viewport changes.
        var probe = new TextBlock
        {
            Text = HeroTitle.Text, FontFamily = HeroTitle.FontFamily,
            FontSize = HeroTitle.FontSize, FontWeight = HeroTitle.FontWeight,
            CharacterSpacing = HeroTitle.CharacterSpacing, TextWrapping = TextWrapping.Wrap,
            LineHeight = HeroTitle.LineHeight, LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
        };
        probe.Measure(new(_titleAvailableWidth, double.PositiveInfinity));
        var fullHeight = probe.DesiredSize.Height;
        var lines = (int)Math.Round(fullHeight / HeroTitle.LineHeight);
        var balanced = _titleAvailableWidth;
        if (lines is > 1 and <= 6)
        {
            var low = _titleAvailableWidth / lines; var high = _titleAvailableWidth;
            for (var iteration = 0; iteration < 12; iteration++)
            {
                var width = (low + high) / 2;
                probe.Measure(new(width, double.PositiveInfinity));
                if (probe.DesiredSize.Height <= fullHeight + .5) high = width;
                else low = width;
            }
            balanced = Math.Ceiling(high);
        }
        HeroTitle.MaxWidth = HeroTitleShadow.MaxWidth = balanced;
    }

    // ── Progress rail animation ────────────────────────────────────────

    // The fill grows over the slide's 8 s and looks exactly as the Width animation it replaces drew it
    // (a fill w wide, laid out in whole pixels), but the compositor runs it: a Width animation is a
    // dependent animation that made the UI thread lay out the page every frame while Home was open.
    // ProgressRailFill is the whole bar, slid left by 144 - w so its own rounded end sits at w, and
    // ProgressRailBody hides it before the end of the bar's rounded start (CornerRadius 2), which
    // ProgressRailStart, the same bar held still, draws up to w. A fill shorter than its two rounded
    // ends together was a smaller pill; those first few widths are drawn by bars of exactly those widths
    // (ProgressRailTips). All follow one compositor value, the fill's width, which steps in whole
    // physical pixels as layout rounding drew it.
    private const double ProgressRailWidth = 144;
    private Microsoft.UI.Composition.CompositionPropertySet? _progressRail;
    private double _progressRailTipsScale;

    private void CreateProgressRail()
    {
        Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.SetIsTranslationEnabled(ProgressRailFill, true);
        var fill = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(ProgressRailFill);
        var compositor = fill.Compositor;
        _progressRail = compositor.CreatePropertySet();
        _progressRail.InsertScalar("Width", 0);
        _progressRail.InsertScalar("Full", (float)ProgressRailWidth);
        _progressRail.InsertScalar("Scale", 1);
        _progressRail.InsertScalar("Start", 2);
        _progressRail.InsertScalar("Short", 4);

        var slide = compositor.CreateExpressionAnimation("Vector3(rail.Width - rail.Full, 0, 0)");
        slide.SetReferenceParameter("rail", _progressRail);
        fill.StartAnimation("Translation", slide);

        // Below Short physical pixels a tip draws the whole fill; the start and the slid bar stay hidden.
        const string isShort = "rail.Width * rail.Scale < rail.Short - 0.5";
        var startClip = compositor.CreateInsetClip();
        Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(ProgressRailStart).Clip = startClip;
        var reveal = compositor.CreateExpressionAnimation($"{isShort} ? rail.Full : rail.Full - Min(rail.Width, rail.Start)");
        reveal.SetReferenceParameter("rail", _progressRail);
        startClip.StartAnimation("RightInset", reveal);

        var bodyClip = compositor.CreateInsetClip();
        Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(ProgressRailBody).Clip = bodyClip;
        var afterStart = compositor.CreateExpressionAnimation($"{isShort} ? rail.Full : rail.Start");
        afterStart.SetReferenceParameter("rail", _progressRail);
        bodyClip.StartAnimation("LeftInset", afterStart);
    }

    /// <summary>One bar per width, in whole physical pixels, shorter than the fill's two rounded ends together.</summary>
    private void EnsureProgressRailTips(double scale)
    {
        if (_progressRail is not { } rail || _progressRailTipsScale == scale) return;
        _progressRailTipsScale = scale;
        var startPixels = (int)Math.Ceiling(2 * scale);
        rail.InsertScalar("Scale", (float)scale);
        // The rounded start, in whole physical pixels, so the start and the slid bar meet on a pixel edge.
        rail.InsertScalar("Start", (float)(startPixels / scale));
        rail.InsertScalar("Short", 2 * startPixels);
        ProgressRailTips.Children.Clear();
        for (var pixels = 1; pixels < 2 * startPixels; pixels++)
        {
            var tip = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Left,
                Width = pixels / scale,
                Height = ProgressRailFill.Height,
                CornerRadius = ProgressRailFill.CornerRadius,
                Background = ProgressRailFill.Background,
            };
            ProgressRailTips.Children.Add(tip);
            var shown = rail.Compositor.CreateExpressionAnimation("Abs(rail.Width * rail.Scale - pixels) < 0.5 ? 1 : 0");
            shown.SetReferenceParameter("rail", rail);
            shown.SetScalarParameter("pixels", pixels);
            Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(tip).StartAnimation("Opacity", shown);
        }
    }

    /// <summary>Shows the fill <paramref name="width"/> DIPs wide (a whole number of physical pixels) and holds it there.</summary>
    private void SetProgressRail(double width)
    {
        if (_progressRail is not { } rail) return;
        rail.StopAnimation("Width");
        EnsureProgressRailTips(XamlRoot?.RasterizationScale ?? 1);
        rail.InsertScalar("Width", (float)width);
    }

    private void AnimateProgressRail()
    {
        SetProgressRail(0);
        if (_progressRail is not { } rail) return;

        if (!IsLoaded || !_animationsEnabled || _items == null || _items.Count <= 1 || IsAutoAdvancePaused)
            return;

        var compositor = rail.Compositor;
        var pixels = Math.Max(1, (int)Math.Round(ProgressRailWidth * (XamlRoot?.RasterizationScale ?? 1)));
        var grow = compositor.CreateScalarKeyFrameAnimation();
        grow.InsertKeyFrame(0f, 0f);
        grow.InsertKeyFrame(1f, (float)ProgressRailWidth, compositor.CreateStepEasingFunction(pixels));
        grow.Duration = TimeSpan.FromSeconds(8);
        rail.StartAnimation("Width", grow);
    }

    /// <summary>Holds the rail where it is (pointer, focus, Pause, scrolled away); a resumed cycle restarts it.</summary>
    private void PauseProgressRail() => _progressRail?.StopAnimation("Width");

    // ── Keyboard navigation ─────────────────────────────────────────────

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_items == null || _items.Count == 0) return;
        if (e.Key == Windows.System.VirtualKey.Left)
        {
            NavigatePrev();
            ResetAutoAdvance();
            e.Handled = true;
        }
        else if (e.Key == Windows.System.VirtualKey.Right)
        {
            NavigateNext();
            ResetAutoAdvance();
            e.Handled = true;
        }
    }

    // ── Hover-reveal arrows ─────────────────────────────────────────────

    private void RootGrid_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _isPointerOver = true;
        AnimateArrows(1.0);
        StopAutoAdvance();
        PauseProgressRail();

        // The user has stopped the carousel on this title. Warm its watch data
        // now so the primary Play action does not begin with an avoidable
        // serial network request.
        if (_items != null && _currentIndex >= 0 && _currentIndex < _items.Count)
        {
            var item = _items[_currentIndex];
            if (item.Type is "movie" or "episode" or "audiobook")
                App.Services.GetRequiredService<PlayerService>()
                    .PrefetchWatchDetail(item.ContentId, LibraryId);
        }
    }

    private void RootGrid_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        _isPointerOver = false;
        AnimateArrows(_restingArrowOpacity);
        if (!_isKeyboardFocusWithin)
            ResumeCarouselCycleIfAllowed();
    }

    private void OnHeroGotFocus(object sender, RoutedEventArgs e)
    {
        _isKeyboardFocusWithin = true;
        AnimateArrows(1.0);
        StopAutoAdvance();
        PauseProgressRail();
    }

    private void OnHeroLostFocus(object sender, RoutedEventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            var focused = XamlRoot == null ? null : FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
            _isKeyboardFocusWithin = IsDescendantOf(focused, this);
            if (_isKeyboardFocusWithin)
                return;

            AnimateArrows(_isPointerOver ? 1.0 : _restingArrowOpacity);
            if (!_isPointerOver)
                ResumeCarouselCycleIfAllowed();
        });
    }

    private static bool IsDescendantOf(DependencyObject? element, DependencyObject ancestor)
    {
        for (var current = element; current != null; current = VisualTreeHelper.GetParent(current))
        {
            if (ReferenceEquals(current, ancestor))
                return true;
        }
        return false;
    }

    private static bool AreSystemAnimationsEnabled()
    {
        try
        {
            return new Windows.UI.ViewManagement.UISettings().AnimationsEnabled;
        }
        catch
        {
            return true;
        }
    }

    private void PauseCarouselButton_Click(object sender, RoutedEventArgs e)
    {
        SetCarouselPaused(!_isPaused);

        // The pointer or focus is usually on the hero when this is pressed, so a resumed slideshow starts once it leaves.
        if (IsAutoAdvancePaused)
        {
            StopAutoAdvance();
            PauseProgressRail();
        }
        else
        {
            ResumeCarouselCycleIfAllowed();
        }
    }

    private void SetCarouselPaused(bool paused)
    {
        _isPaused = paused;
        PauseCarouselIcon.Glyph = paused ? "\uE768" : "\uE769";
        var label = paused ? SiloPlayer.Core.Localization.AppStrings.Get("web.home.hero.playSlideshow", fallback: "Play slideshow") : SiloPlayer.Core.Localization.AppStrings.Get("web.home.hero.pauseSlideshow", fallback: "Pause slideshow");
        ToolTipService.SetToolTip(PauseCarouselButton, label);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(PauseCarouselButton, label);
    }

    private void ResumeCarouselCycleIfAllowed()
    {
        if (!IsLoaded || IsAutoAdvancePaused)
            return;

        StartAutoAdvance();
        AnimateProgressRail();
    }

    private void AnimateArrows(double to)
    {
        var sb = new Storyboard();
        sb.Children.Add(BuildOpacity(PrevButton, to, 180));
        sb.Children.Add(BuildOpacity(NextButton, to, 180));
        sb.Begin();
    }
}
