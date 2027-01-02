using SiloPlayer.Core.Localization;
using Microsoft.Extensions.DependencyInjection;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using SiloPlayer.Controls;
using SiloPlayer.Converters;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.Downloads;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Messaging;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;

namespace SiloPlayer.Views;

public sealed partial class ItemDetailPage : Page
{
    private static readonly UrlToImageSourceConverter RemoteImageConverter = new();
    private readonly UICustomizationService _uiCustomizationService;
    public ItemDetailViewModel ViewModel { get; }
    // Only container details have a complete retained-state catch-up. Leaves
    // must remount to refresh /watch, resume choices and page-owned companions.
    public bool CanPreserveOnReconnect => ViewModel.Item != null
        && (ViewModel.Item.Type is "series" or "season")
        && ViewModel.FailureKind == DetailFailureKind.None
        && !ViewModel.IsLoading && !ViewModel.IsMetadataRefreshing && string.IsNullOrEmpty(ViewModel.MetadataRefreshErrorMessage)
        && !ViewModel.IsSeasonsLoading && !ViewModel.IsEpisodesLoading
        && _seasonEpisodesLoads == 0 && _seriesPrimaryEpisodesTask is not { IsCompleted: false }
        && !_isTranslatingEpisodes && _episodesTranslationStatusReads == 0 && !_episodesTranslationInterrupted
        && _translationCts == null && _overviewPendingOwner == null
        && _overviewTranslationStatusReads == 0 && !_overviewTranslationInterrupted
        && _detailArtworkLoads == 0 && !_detailArtworkInterrupted
        && !_interruptedCardArtwork.Any(border => border.IsLoaded)
        && _seriesScreen is not { Loading: true } && _seriesScreen is not { Failed: true }
        && _seriesSelectionRead == null && _seriesPlaybackRead == null
        && _detailCompanionLoads == 0 && !_detailCompanionInterrupted
        && !ViewModel.SeasonsLoadFailed && !ViewModel.EpisodesLoadFailed && !ViewModel.SimilarLoadFailed
        && EpisodesLoadError.Visibility != Visibility.Visible
        && SeasonEpisodesFatalError.Visibility != Visibility.Visible;
    private CancellationTokenSource? _imageCts;
    private CancellationTokenSource? _navigationCts;
    private CancellationTokenSource? _singleSeasonEpisodesCts;
    private Task<bool>? _singleSeasonEpisodesTask;
    private string? _singleSeasonEpisodesContentId;
    private long _seasonParentPlaybackRevision;
    private long _seriesPrimaryEpisodesGeneration;
    private Task? _seriesPrimaryEpisodesTask;
    private string? _seriesPrimaryEpisodesContentId;
    private Func<bool>? _seriesPrimaryEpisodesCurrent;
    private CancellationTokenSource? _translationCts;
    private CancellationTokenSource? _episodesTranslationCts;
    private string? _episodesTranslationKey;
    private bool _isTranslatingEpisodes;
    private int _episodesTranslationStatusReads;
    // Retired translation work may settle before the shell decides whether to remount.
    private bool _episodesTranslationInterrupted;
    private EpisodeSpoilerPreferences? _episodeSpoilerPreferences;
    private string? _revealedEpisodeOverviewId;
    private int _overviewTranslationStatusReads;
    private bool _overviewTranslationInterrupted;
    // Pending or failed artwork needs the remount recovery that retained cards skip.
    private int _detailArtworkLoads;
    private bool _detailArtworkInterrupted;
    // A successful retry recovers only its own card. Discarded cards no longer
    // need remount recovery, and title artwork retains its separate latch.
    private readonly HashSet<Border> _interruptedCardArtwork = [];
    private int _detailCompanionLoads;
    private bool _detailCompanionInterrupted;
    private (MediaItemDetail Item, int? Library, long WatchedRevision, bool HideImages, bool HideOverviews)? _episodeCardSpoilerOwner;
    private bool _translateButtonMode;
    private WatchDetailResponse? _watchDetail;
    private FileVersion? _selectedVersion;
    private bool _selectedVersionWasExplicit;
    private ApiIdentityContext? _selectedVersionOwner;
    private bool IsSelectedVersionPinned => _selectedVersionWasExplicit && _selectedVersionOwner is { } owner &&
        App.Services.GetRequiredService<SiloApiClient>().IsCurrentIdentityContext(owner);
    private List<SubtitleEntry> _downloadedSubtitles = [];
    private bool _loadingDownloadedSubtitles;
    private string? _readerTargetContentId;
    private string? _requestSeasonsContentId;
    private int? _readerTargetFileId;
    private MediaItemDetail? _ebookProgressOwner;
    private int? _ebookProgressFileId;
    private double _ebookProgressFraction;
    private FrameworkElement? _mangaResumeRow;
    private readonly List<(Expander Control, Func<string> Label)> _mangaVolumes = [];
    private Expander? _stickyVolume;
    private Grid? _tvViewport, _tvCopyHost;
    private ScrollViewer? _tvNavigation, _tvCopyScroll, _tvActionsScroll;
    private StackPanel? _tvNavigationItems, _tvPinnedActions;
    private readonly Dictionary<FrameworkElement, int> _tvSectionIndexes = [];

    private uint? _siblingEpisodesDragPointerId;
    private double _siblingEpisodesDragStartX;
    private double _siblingEpisodesDragStartOffset;
    private bool _siblingEpisodesDragging;
    private double? _siblingEpisodesScrollTarget;
    private int _siblingEpisodesScrollRequest = -1;
    private uint? _detailCarouselDragPointerId;
    private ScrollViewer? _detailCarouselDragScroller;
    private double _detailCarouselDragStartX;
    private double _detailCarouselDragStartOffset;
    private bool _detailCarouselDragging;
    private int _pendingSiblingEpisodeIndex = -1;
    private const double SiblingEpisodesDragThreshold = 7d;
    private const double DetailCarouselDragThreshold = 7d;
    /// <summary>
    /// Pre-play audio track selection (Phase 2a). Null = auto (server picks based
    /// on effective_audio_track_index or default flag). Otherwise an explicit track
    /// index into <see cref="FileVersion.AudioTracks"/> that will be passed to
    /// <c>PlaybackManager.StartSessionAsync</c> so the initial stream uses it.
    /// </summary>
    private int? _selectedAudioTrackIndex;
    private PrePlayAudioSelection? _prePlayAudioSelection;

    /// <summary>
    /// Pre-play subtitle selection (Phase 2b). Sentinels:
    ///   null = auto (let mpv pick default or server-resolved language)
    ///   -1   = off (no subtitles)
    ///   0+   = explicit embedded subtitle track index (0-based, into FileVersion.SubtitleTracks).
    /// Applied client-side via mpv's "sid" property before loadfile, rather than
    /// the server, since subtitles aren't transmuxed — they're picked live by mpv.
    /// </summary>
    private int? _selectedSubtitleIndex;
    private SubtitleTrackSignature? _selectedSubtitleSignature;
    private readonly SemaphoreSlim _prePlaySubtitleWrites = new(1, 1);
    private long _prePlaySubtitleGeneration;
    private long _prePlaySubtitleWriteRevision;
    // The Subs choice to go back to when a save fails: the last saved one (official #4538). Null while nothing is unsaved.
    private (int? Index, SubtitleTrackSignature? Signature)? _prePlaySubtitleRollback;
    private Services.PlayerService? _playerService;
    private FrameworkElement? _rootElement;

    public ItemDetailPage()
    {
        ViewModel = App.Services.GetRequiredService<ItemDetailViewModel>();
        _seasonParentPlaybackRevision = ViewModel.ParentPlaybackRevision;
        _uiCustomizationService = App.Services.GetRequiredService<UICustomizationService>();
        this.InitializeComponent();
        MoreFlyout.Opened += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            var accessibility = App.Services.GetService<AccessibilityService>();
            if (accessibility == null) return;
            foreach (var entry in MoreFlyout.Items.OfType<MenuFlyoutItem>())
                accessibility.ApplySaved(entry);
        });
        SiloPlayer.Services.AppLocalization.Register(this, () => { ViewModel.RefreshLocalization(); RenderEpisodeOrderSummary(); RefreshTitleRecapLanguage(); });
        SimilarCarouselHost.Children.Remove(SimilarScroller);
        SimilarCarouselHost.Children.Add(new CarouselRail(SimilarScroller, webUiEdges: true));
        ComposeHeroLayout();
        DetailActionFeedback.Attach(PrimaryPlayButton, SplitPlayButton);
        DetailActionFeedback.Attach(WatchedButton, WatchedButton);
        UpdateThemeGradientColors();

        this.Loaded += OnPageLoaded;
        Loaded += (_, _) => ObserveVersionSelection();
        Unloaded += (_, _) => StopObservingVersionSelection();
        Loaded += (_, _) => StartOverviewScopeWatch();
        Unloaded += (_, _) => _overviewScopeTimer?.Stop();
        Unloaded += (_, _) => { if (!IsLoaded) RetireSiblingEpisodeScrollRequest(); };
        Loaded += (_, _) => ViewModel.SimilarItems.CollectionChanged += OnSimilarItemsChanged;
        Unloaded += (_, _) => ViewModel.SimilarItems.CollectionChanged -= OnSimilarItemsChanged;
        Loaded += (_, _) =>
        {
            _episodeSpoilerPreferences = App.Services.GetService<EpisodeSpoilerPreferences>();
            if (_episodeSpoilerPreferences != null) { _episodeSpoilerPreferences.Changed -= EpisodeSpoilersChanged; _episodeSpoilerPreferences.Changed += EpisodeSpoilersChanged; }
            _ = EnsureEpisodeSpoilersAsync();
        };
        Unloaded += (_, _) => { if (!IsLoaded && _episodeSpoilerPreferences != null) _episodeSpoilerPreferences.Changed -= EpisodeSpoilersChanged; };
        Unloaded += (_, _) => { SettingsViewModel.TitleArtPreferenceChanged -= OnTitleArtPreferenceChanged; ++_titleArtRevision; };
        ContentScroll.ViewChanged += (_, _) =>
        {
            if (_seriesRestore != null && Math.Abs(ContentScroll.VerticalOffset - _seriesRestoreInitialOffset) > 1)
                _seriesRestoreScrolled = true;
            UpdateMangaStickyHeader();
        };
        MangaStickyHeader.SizeChanged += (_, _) => UpdateMangaStickyHeader();
        foreach (var section in new FrameworkElement[] { SeasonsSection, EpisodesSection, SiblingEpisodesSection })
            section.RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => SizeTvViewport());
    }

    private async Task ReadDetailCompanionAsync(MediaItemDetail item, CancellationToken ct,
        Func<Func<bool>, Task<bool>> read)
    {
        var client = App.Services.GetRequiredService<SiloApiClient>();
        var context = client.CaptureContext();
        var navigation = _navigationCts;
        var completed = false;
        bool Current() => !ct.IsCancellationRequested && client.IsCurrentContext(context)
            && ReferenceEquals(_navigationCts, navigation) && IsCurrentDetail(item.ContentId);
        ++_detailCompanionLoads;
        try { completed = await read(Current); }
        catch (OperationCanceledException) { }
        catch { /* Optional companions must not block detail rendering. */ }
        finally
        {
            --_detailCompanionLoads;
            // An intentional image repaint can cancel its predecessor. A
            // failed or access-retired read still needs reconnect remounting,
            // even when it settles before the shell makes that decision.
            if (!completed && ReferenceEquals(_navigationCts, navigation)
                && (!ct.IsCancellationRequested || !client.IsCurrentContext(context)))
                _detailCompanionInterrupted = true;
        }
    }

    private async Task LoadAdvisoryDisplayAsync(SiloPlayer.Core.Models.Catalog.MediaItemDetail item, CancellationToken ct)
    {
        if (item.AdvisoryAge is not > 0) return;
        await ReadDetailCompanionAsync(item, ct, async current =>
        {
            var api = App.Services.GetRequiredService<SiloPlayer.Core.Api.SettingsApi>();
            var setting = await api.GetEffectiveSettingsAsync(["catalog.show_advisory_age"], ct);
            if (!current()) return false;
            if (setting.Settings.FirstOrDefault()?.EffectiveValue == "true")
            {
                SiloPlayer.Controls.MediaItemCardActions.BindText(AdvisoryAgeText, "Text", element => element.Text = SiloPlayer.Core.Localization.AppStrings.Get("web.detail.badges.advisory", new Dictionary<string, object?> { ["age"] = item.AdvisoryAge }));
                AdvisoryAgeBadge.Visibility = Visibility.Visible;
            }
            return true;
        });
    }

    private void EnsureTvViewport()
    {
        if (_seriesScreen != null || _isEmbeddedSeason || _tvViewport != null
            || ViewModel.Item?.Type is not ("series" or "season" or "episode")) return;
        _tvViewport = new Grid();
        _tvViewport.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _tvViewport.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _tvViewport.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _tvViewport.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0) });
        DetailPageFlow.Children.Remove(BackdropContainer);
        _tvViewport.Children.Add(BackdropContainer);
        _tvNavigationItems = new StackPanel { Spacing = 12 };
        _tvNavigationItems.SizeChanged += (_, _) =>
        {
            if (ActualWidth >= 1024 && ActualHeight >= 651 && ViewModel.Item?.Type is "series" or "season")
                SizeTvViewport();
        };
        foreach (var section in new FrameworkElement[] { SeasonsSection, EpisodesSection, SiblingEpisodesSection })
            _tvSectionIndexes[section] = DetailContentPanel.Children.IndexOf(section);
        foreach (var section in new FrameworkElement[] { SeasonsSection, EpisodesSection, SiblingEpisodesSection })
        {
            DetailContentPanel.Children.Remove(section);
            _tvNavigationItems.Children.Add(section);
        }
        _tvNavigation = new ScrollViewer { Content = _tvNavigationItems, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(24, 12, 24, 12) };
        Grid.SetRow(_tvNavigation, 1); _tvViewport.Children.Add(_tvNavigation);
        DetailPageFlow.Children.Insert(0, _tvViewport);

        HeroContentGrid.Children.Remove(HeroInfoPanel);
        _tvCopyHost = new Grid { VerticalAlignment = VerticalAlignment.Stretch };
        _tvCopyHost.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _tvCopyHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _tvCopyScroll = ScrollbarGutter.Reserve(new ScrollViewer { Content = HeroInfoPanel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        HeroInfoPanel.VerticalAlignment = VerticalAlignment.Bottom;
        _tvCopyHost.Children.Add(_tvCopyScroll);
        _tvPinnedActions = new StackPanel { Spacing = 8 };
        HeroInfoPanel.Children.Remove(HeroActionsRow); HeroInfoPanel.Children.Remove(PlaybackOptionsRow); HeroInfoPanel.Children.Remove(CatchUpLine);
        _tvPinnedActions.Children.Add(HeroActionsRow); _tvPinnedActions.Children.Add(PlaybackOptionsRow); _tvPinnedActions.Children.Add(CatchUpLine);
        _tvActionsScroll = ScrollbarGutter.Reserve(new ScrollViewer { Content = _tvPinnedActions, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 180 });
        Grid.SetRow(_tvActionsScroll, 1); _tvCopyHost.Children.Add(_tvActionsScroll); HeroContentGrid.Children.Add(_tvCopyHost);
    }
    private void SizeTvViewport()
    {
        if (_tvViewport == null || _tvNavigation == null || _tvCopyHost == null || _tvCopyScroll == null || _tvActionsScroll == null) return;
        // A completed card prefetch can paint from OnNavigatedTo before Frame
        // attaches this page to a window. Keep that metadata paint synchronous;
        // Loaded and root SizeChanged will apply the window-dependent layout.
        if (XamlRoot is not { } root) return;
        var height = Math.Max(260, ActualHeight > 0 ? ActualHeight : root.Size.Height - 80);
        var narrow = ActualWidth < 1024;
        var hasNavigation = _tvNavigationItems!.Children.OfType<FrameworkElement>().Any(section => section.Visibility == Visibility.Visible);
        var landscape = !narrow && height <= 650 && ActualWidth > height;
        // Current series-detail-viewport CSS applies to both the season rail
        // and the episode grid, including a series with only one season.
        var naturalRail = !narrow && height >= 651 && ViewModel.Item?.Type is "series" or "season";
        var naturalCopy = narrow || naturalRail;
        // The final mobile WebUI rules override the landscape viewport: copy
        // and actions determine the hero's height, then navigation follows it.
        _tvViewport.Height = naturalCopy ? double.NaN : height;
        _tvViewport.MinHeight = naturalRail ? height : 0;
        _tvViewport.RowDefinitions[0].Height = naturalCopy ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        _tvViewport.ColumnDefinitions[1].Width = landscape ? new GridLength(35, GridUnitType.Star) : new GridLength(0);
        _tvViewport.ColumnDefinitions[0].Width = new GridLength(landscape ? 65 : 1, GridUnitType.Star);
        _tvViewport.RowDefinitions[1].Height = !hasNavigation || landscape ? new GridLength(0) : GridLength.Auto;
        Grid.SetRow(_tvNavigation, landscape ? 0 : 1); Grid.SetColumn(_tvNavigation, landscape ? 1 : 0);
        _tvNavigation.Visibility = hasNavigation ? Visibility.Visible : Visibility.Collapsed;
        _tvNavigation.Height = landscape ? Math.Min(256, height) : double.NaN;
        _tvNavigation.MaxHeight = naturalCopy || !hasNavigation ? double.PositiveInfinity : landscape ? height : Math.Max(0, height - (height <= 650 ? 208 : 256));
        _tvNavigation.VerticalAlignment = landscape ? VerticalAlignment.Bottom : VerticalAlignment.Stretch;
        _tvNavigation.VerticalScrollBarVisibility = naturalCopy ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        _tvNavigation.VerticalScrollMode = naturalCopy ? ScrollMode.Disabled : ScrollMode.Enabled;
        _tvNavigation.MaxWidth = landscape ? double.PositiveInfinity : 1400;
        _tvNavigation.HorizontalAlignment = HorizontalAlignment.Stretch;
        _tvNavigation.Padding = narrow ? new Thickness(ActualWidth < 640 ? 16 : 24, 12, ActualWidth < 640 ? 16 : 24, 0) : new Thickness(landscape ? 12 : 40, 12, landscape ? 12 : 40, 12);
        SiblingEpisodesSection.Spacing = 4;
        SiblingEpisodesPanel.Margin = new Thickness(0);
        SiblingEpisodesScrollViewer.Padding = new Thickness(narrow ? 2 : 16, narrow ? 4 : 16, 0, narrow ? 4 : 16);
        UpdateSiblingEpisodeCardSizes();
        _tvCopyHost.RowDefinitions[0].Height = naturalCopy ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        _tvCopyHost.Padding = new Thickness(4);
        // The original information scroller reserves its scrollbar gutter
        // on desktop, including when the current copy does not overflow; narrow
        // copy takes the gutter only while it scrolls (ScrollbarGutter).
        _tvCopyScroll.Padding = new Thickness(0, 0, narrow ? 0 : 16, 0);
        _tvCopyScroll.VerticalScrollBarVisibility = naturalCopy ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        _tvCopyScroll.VerticalScrollMode = naturalCopy ? ScrollMode.Disabled : ScrollMode.Enabled;
        _tvActionsScroll.VerticalScrollBarVisibility = naturalCopy ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        _tvActionsScroll.VerticalScrollMode = naturalCopy ? ScrollMode.Disabled : ScrollMode.Enabled;
        _tvActionsScroll.MaxHeight = naturalCopy ? double.PositiveInfinity : 180;
        BackdropContainer.Height = double.NaN; BackdropContainer.MinHeight = naturalRail ? Math.Max(0, height - _tvNavigationItems!.ActualHeight - _tvNavigation.Padding.Top - _tvNavigation.Padding.Bottom) : 0;
        BackdropContainer.MaxHeight = landscape && hasNavigation ? Math.Max(0, height - 208) : double.PositiveInfinity;
        BackdropContainer.VerticalAlignment = landscape ? VerticalAlignment.Top : VerticalAlignment.Stretch;
        HeroContentGrid.VerticalAlignment = narrow ? VerticalAlignment.Top : naturalRail ? VerticalAlignment.Bottom : VerticalAlignment.Stretch;
        HeroContentGrid.RowDefinitions[0].Height = naturalCopy ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        HeroContentGrid.RowDefinitions[1].Height = new GridLength(0);
        HeroContentGrid.ColumnSpacing = narrow || ViewModel.Item?.Type == "episode" ? 0 : 16;
        HeroContentGrid.Margin = narrow ? new Thickness(16, 52, 16, 8) : new Thickness(landscape ? 16 : 40, height <= 800 ? 52 : 64, landscape ? 16 : 40, height <= 800 ? 8 : 16);
        Grid.SetColumn(_tvCopyHost, narrow || ViewModel.Item?.Type == "episode" ? 0 : 1);
        Grid.SetColumnSpan(_tvCopyHost, narrow || ViewModel.Item?.Type == "episode" ? 2 : 1);
        Grid.SetRow(_tvCopyHost, 0);
        HeroPosterContainer.Visibility = !narrow && ViewModel.Item?.Type != "episode" ? Visibility.Visible : Visibility.Collapsed;
        var posterHeight = 330d;
        HeroPosterContainer.Height = posterHeight; HeroPosterContainer.Width = posterHeight * 2 / 3;
        HeroPosterContainer.VerticalAlignment = VerticalAlignment.Bottom;
        FavoriteButton.Visibility = narrow || ViewModel.Item?.Type is "season" or "episode" ? Visibility.Collapsed : Visibility.Visible;
        StarRatingContainer.Visibility = narrow || ViewModel.Item?.Type is "season" or "episode" ? Visibility.Collapsed : Visibility.Visible;
        HeroActionsRow.HorizontalSpacing = narrow ? 8 : 12;
        UpdateWatchedButton();
        BuildMoreFlyout();
        EnsureEpisodeGridLayout();
        TitleText.MaxLines = narrow ? 3 : 2;
        TitleText.CharacterSpacing = -25;
        var heroTitleSize = narrow ? Math.Clamp(ActualWidth * .06, 20, 30) : height > 800 ? 72d : 48d;
        SizeHeroTitle(heroTitleSize, heroTitleSize * 1.15);
        if (narrow)
        {
            DetailContentPanel.Padding = new Thickness(ActualWidth < 640 ? 16 : 24, 28, ActualWidth < 640 ? 16 : 24, 48);
            DetailContentPanel.Spacing = 32;
        }
    }
    private void UpdateMangaStickyHeader()
    {
        _stickyVolume = null;
        MangaStickyHeader.Visibility = Visibility.Collapsed;
        if (ViewModel.Item?.Type != "manga") return;
        foreach (var volume in _mangaVolumes.Where(v => v.Control.IsExpanded))
        {
            var top = volume.Control.TransformToVisual(ContentScroll).TransformPoint(new Windows.Foundation.Point()).Y;
            var bottom = top + volume.Control.ActualHeight;
            if (top >= 0 || bottom <= 0) continue;
            _stickyVolume = volume.Control;
            MediaItemCardActions.BindText(MangaStickyHeaderButton, "Content", element => element.Content = volume.Label());
            MangaStickyHeader.Visibility = Visibility.Visible;
            var headerHeight = MangaStickyHeader.ActualHeight > 0
                ? MangaStickyHeader.ActualHeight
                : MangaStickyHeader.DesiredSize.Height;
            MangaStickyHeader.RenderTransform = new TranslateTransform { Y = Math.Min(0, bottom - headerHeight) };
            break;
        }
    }
    private void MangaStickyHeader_Click(object sender, RoutedEventArgs e)
    {
        if (_stickyVolume != null) _stickyVolume.IsExpanded = false;
        UpdateMangaStickyHeader();
    }

    private void UpdateBackdropHeight()
    {
        if (_seriesScreen != null || _isEmbeddedSeason)
        {
            ResetTvViewport();
            SizeSeriesHero(ActualWidth);
            return;
        }
        if (ViewModel.Item?.Type is not ("series" or "season" or "episode")) ResetTvViewport();
        EnsureTvViewport();
        if (_tvViewport != null) { SizeTvViewport(); return; }
        // The audiobook book page has no backdrop hero; its content sets its height.
        // The ebook page shares that layout (#4645).
        if (ViewModel.Item?.Type == "audiobook" || string.Equals(ViewModel.Item?.Type, "ebook", StringComparison.OrdinalIgnoreCase))
        {
            BackdropContainer.Height = double.NaN;
            BackdropContainer.MinHeight = 0;
            return;
        }
        // Current WebUI uses a compact 35vh hero for season pages and the
        // standard 60dvh hero for full item detail pages. MinHeight (rather
        // than a fixed Height) lets wrapped actions and long metadata expand
        // naturally on smaller windows.
        if (XamlRoot?.Content is FrameworkElement root && root.ActualHeight > 0)
        {
            var wide = root.ActualWidth >= 1024;
            var factor = ViewModel.Item?.Type == "season"
                ? wide ? 0.42 : 0.35
                : wide ? 0.72 : 0.60;
            BackdropContainer.Height = double.NaN;
            BackdropContainer.MinHeight = Math.Max(300, root.ActualHeight * factor);
            DetailSkeletonHero.MinHeight = Math.Max(300, root.ActualHeight * factor);
        }
    }

    private void ResetTvViewport()
    {
        if (_tvViewport == null || _tvNavigationItems == null || _tvPinnedActions == null || _tvCopyScroll == null || _tvCopyHost == null) return;
        DetailPageFlow.Children.Remove(_tvViewport);
        _tvViewport.Children.Remove(BackdropContainer);
        DetailPageFlow.Children.Insert(0, BackdropContainer);
        foreach (var (section, index) in _tvSectionIndexes.OrderBy(pair => pair.Value))
        {
            _tvNavigationItems.Children.Remove(section);
            DetailContentPanel.Children.Insert(Math.Clamp(index, 0, DetailContentPanel.Children.Count), section);
        }
        _tvSectionIndexes.Clear();
        _tvCopyScroll.Content = null;
        _tvPinnedActions.Children.Clear();
        HeroInfoPanel.Children.Add(HeroActionsRow); HeroInfoPanel.Children.Add(PlaybackOptionsRow); HeroInfoPanel.Children.Add(CatchUpLine);
        HeroContentGrid.Children.Remove(_tvCopyHost);
        Grid.SetRow(HeroInfoPanel, 0); Grid.SetColumn(HeroInfoPanel, 1); Grid.SetColumnSpan(HeroInfoPanel, 1);
        HeroContentGrid.Children.Add(HeroInfoPanel);
        TitleText.MaxLines = 0;
        BackdropContainer.MaxHeight = double.PositiveInfinity;
        BackdropContainer.VerticalAlignment = VerticalAlignment.Stretch;
        HeroContentGrid.VerticalAlignment = VerticalAlignment.Bottom;
        HeroContentGrid.RowDefinitions[0].Height = HeroContentGrid.RowDefinitions[1].Height = GridLength.Auto;
        _tvViewport = _tvCopyHost = null;
        _tvNavigation = _tvCopyScroll = _tvActionsScroll = null;
        _tvNavigationItems = _tvPinnedActions = null;
    }

    private void ItemDetailPage_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateResponsiveLayout(e.NewSize.Width);
        if (TrailerOverlay.Visibility == Visibility.Visible)
            SizeTrailerModal(e.NewSize.Width, e.NewSize.Height);
    }

    private void HorizontalCarousel_KeyDown(
        object sender,
        Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (sender is not ScrollViewer scroller) return;
        var delta = e.Key switch
        {
            Windows.System.VirtualKey.Left => -Math.Max(240, scroller.ViewportWidth * 0.82),
            Windows.System.VirtualKey.Right => Math.Max(240, scroller.ViewportWidth * 0.82),
            _ => 0,
        };
        if (delta == 0) return;
        scroller.ChangeView(Math.Max(0, scroller.HorizontalOffset + delta), null, null, !SystemMotion.AnimationsEnabled);
        e.Handled = true;
    }

    private void TrailersScrollViewer_ViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
        => UpdateDetailCarouselButtons(TrailersScrollViewer, TrailersPrevButton, TrailersNextButton);

    private void TrailersScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e)
        => UpdateDetailCarouselButtons(TrailersScrollViewer, TrailersPrevButton, TrailersNextButton);

    private void CastScrollViewer_ViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
        => UpdateDetailCarouselButtons(CastScrollViewer, CastPrevButton, CastNextButton);

    private void CastScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e)
        => UpdateDetailCarouselButtons(CastScrollViewer, CastPrevButton, CastNextButton);

    private void TrailersPrev_Click(object sender, RoutedEventArgs e)
        => ScrollDetailCarousel(TrailersScrollViewer, TrailersPrevButton, TrailersNextButton, -1, 292);

    private void TrailersNext_Click(object sender, RoutedEventArgs e)
        => ScrollDetailCarousel(TrailersScrollViewer, TrailersPrevButton, TrailersNextButton, 1, 292);

    private void CastPrev_Click(object sender, RoutedEventArgs e)
        => ScrollDetailCarousel(CastScrollViewer, CastPrevButton, CastNextButton, -1, 122);

    private void CastNext_Click(object sender, RoutedEventArgs e)
        => ScrollDetailCarousel(CastScrollViewer, CastPrevButton, CastNextButton, 1, 122);

    private static void ScrollDetailCarousel(
        ScrollViewer scroller,
        Button previousButton,
        Button nextButton,
        int direction,
        double minimumStep)
    {
        var delta = Math.Max(minimumStep, scroller.ViewportWidth * 0.82d) * direction;
        var target = Math.Clamp(scroller.HorizontalOffset + delta, 0, Math.Max(0, scroller.ScrollableWidth));
        scroller.ChangeView(target, null, null, !SystemMotion.AnimationsEnabled);
        UpdateDetailCarouselButtons(scroller, previousButton, nextButton);
    }

    private static void UpdateDetailCarouselButtons(
        ScrollViewer scroller,
        Button previousButton,
        Button nextButton)
    {
        var canScroll = scroller.ExtentWidth > scroller.ViewportWidth + 1;
        var canScrollPrevious = canScroll && scroller.HorizontalOffset > 1;
        var canScrollNext = canScroll && scroller.HorizontalOffset < scroller.ScrollableWidth - 1;
        previousButton.Visibility = canScrollPrevious ? Visibility.Visible : Visibility.Collapsed;
        nextButton.Visibility = canScrollNext ? Visibility.Visible : Visibility.Collapsed;
        previousButton.IsEnabled = canScrollPrevious;
        nextButton.IsEnabled = canScrollNext;
    }

    private void DetailCarousel_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not ScrollViewer scroller)
            return;

        var point = e.GetCurrentPoint(scroller);
        if (!point.Properties.IsLeftButtonPressed && !point.IsInContact)
            return;

        _detailCarouselDragPointerId = e.Pointer.PointerId;
        _detailCarouselDragScroller = scroller;
        _detailCarouselDragStartX = point.Position.X;
        _detailCarouselDragStartOffset = scroller.HorizontalOffset;
        _detailCarouselDragging = false;
    }

    private void DetailCarousel_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not ScrollViewer scroller ||
            _detailCarouselDragScroller != scroller ||
            _detailCarouselDragPointerId != e.Pointer.PointerId)
            return;

        var point = e.GetCurrentPoint(scroller);
        var delta = point.Position.X - _detailCarouselDragStartX;
        if (!_detailCarouselDragging)
        {
            if (Math.Abs(delta) < DetailCarouselDragThreshold)
                return;

            _detailCarouselDragging = scroller.CapturePointer(e.Pointer);
            if (!_detailCarouselDragging)
            {
                ResetDetailCarouselDragState();
                return;
            }
        }

        var target = Math.Clamp(
            _detailCarouselDragStartOffset - delta,
            0,
            Math.Max(0, scroller.ScrollableWidth));
        scroller.ChangeView(target, null, null, disableAnimation: true);
        UpdateButtonsForDetailCarousel(scroller);
        e.Handled = true;
    }

    private void DetailCarousel_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not ScrollViewer scroller ||
            _detailCarouselDragScroller != scroller ||
            _detailCarouselDragPointerId != e.Pointer.PointerId)
            return;

        var handled = _detailCarouselDragging;
        if (_detailCarouselDragging)
            scroller.ReleasePointerCapture(e.Pointer);
        ResetDetailCarouselDragState();
        e.Handled = handled;
    }

    private void DetailCarousel_PointerCanceled(object sender, PointerRoutedEventArgs e)
        => ResetDetailCarouselDragState();

    private void DetailCarousel_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
        => ResetDetailCarouselDragState();

    private void ResetDetailCarouselDragState()
    {
        _detailCarouselDragPointerId = null;
        _detailCarouselDragScroller = null;
        _detailCarouselDragging = false;
    }

    private void UpdateButtonsForDetailCarousel(ScrollViewer scroller)
    {
        if (scroller == TrailersScrollViewer)
            UpdateDetailCarouselButtons(scroller, TrailersPrevButton, TrailersNextButton);
        else if (scroller == CastScrollViewer)
            UpdateDetailCarouselButtons(scroller, CastPrevButton, CastNextButton);
    }

    private void SiblingEpisodesScrollViewer_ViewChanged(ScrollView sender, object args)
        => UpdateSiblingEpisodeScrollButtons();

    private void SiblingEpisodesScrollViewer_ScrollCompleted(ScrollView sender, ScrollingScrollCompletedEventArgs args)
    {
        if (_siblingEpisodesScrollRequest < 0 || args.CorrelationId != _siblingEpisodesScrollRequest) return;
        RetireSiblingEpisodeScrollRequest();
        UpdateSiblingEpisodeScrollButtons();
    }

    private void SiblingEpisodesScrollViewer_StateChanged(ScrollView sender, object args)
    {
        if (sender.State is ScrollingInteractionState.Interaction or ScrollingInteractionState.Inertia)
            RetireSiblingEpisodeScrollRequest();
    }

    private double SiblingEpisodeNavigationOffset => Math.Clamp(
        _siblingEpisodesScrollTarget ?? SiblingEpisodesScrollViewer.HorizontalOffset,
        0, Math.Max(0, SiblingEpisodesScrollViewer.ScrollableWidth));

    private void RetireSiblingEpisodeScrollRequest()
    {
        _siblingEpisodesScrollTarget = null;
        _siblingEpisodesScrollRequest = -1;
    }

    private void SiblingEpisodesScrollViewer_ExtentChanged(ScrollView sender, object args)
    {
        TryAlignSiblingEpisodeToStart();
        UpdateSiblingEpisodeScrollButtons();
    }

    private void SiblingEpisodesScrollViewer_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var properties = e.GetCurrentPoint(SiblingEpisodesScrollViewer).Properties;
        var delta = EpisodeRailNavigation.HorizontalWheelDelta(properties.MouseWheelDelta,
            properties.IsHorizontalMouseWheel, e.KeyModifiers.HasFlag(Windows.System.VirtualKeyModifiers.Shift),
            SiblingEpisodeCardWidth() + SiblingEpisodesPanel.Spacing);
        // The presenter excludes native wheel redirection. Upright wheel is
        // left unhandled for ContentScroll, including bursts during inertia.
        if (delta == 0) return;
        ApplySiblingHorizontalDelta(delta);
        e.Handled = true;
    }

    private void ApplySiblingHorizontalDelta(double delta)
        => ScrollSiblingEpisodesTo(SiblingEpisodeNavigationOffset + delta, animate: false);

    private void SiblingEpisodesScrollViewer_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        var direction = e.Key switch
        {
            Windows.System.VirtualKey.Left => -1,
            Windows.System.VirtualKey.Right => 1,
            _ => 0,
        };
        if (direction == 0) return;
        // Card actions bubble arrow keys too. Only page when the rail owns
        // focus, so a focused Play/Resume or menu action stays in view.
        if (!ReferenceEquals(FocusManager.GetFocusedElement(SiblingEpisodesScrollViewer.XamlRoot), SiblingEpisodesScrollViewer))
            return;
        ScrollSiblingEpisodes(direction);
        e.Handled = true;
    }

    private void SiblingEpisodesScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        RetireSiblingEpisodeScrollRequest();
        UpdateSiblingEpisodeCardSizes();
        TryAlignSiblingEpisodeToStart();
        UpdateSiblingEpisodeScrollButtons();
    }

    private void SeasonsScrollViewer_ViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
        => UpdateSeasonScrollButtons();

    private void SeasonsScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e)
        => UpdateSeasonScrollButtons();

    private void SeasonsPrev_Click(object sender, RoutedEventArgs e)
        => ScrollSeasons(-1);

    private void SeasonsNext_Click(object sender, RoutedEventArgs e)
        => ScrollSeasons(1);

    private void ScrollSeasons(int direction)
    {
        var delta = Math.Max(186d, SeasonsScrollViewer.ViewportWidth * 0.82d) * direction;
        var target = Math.Clamp(
            SeasonsScrollViewer.HorizontalOffset + delta,
            0,
            Math.Max(0, SeasonsScrollViewer.ScrollableWidth));
        SeasonsScrollViewer.ChangeView(target, null, null, !SystemMotion.AnimationsEnabled);
        UpdateSeasonScrollButtons();
    }

    private void UpdateSeasonScrollButtons()
    {
        if (SeasonsPrevButton == null || SeasonsNextButton == null)
            return;

        var canScroll = SeasonsScrollViewer.ExtentWidth > SeasonsScrollViewer.ViewportWidth + 1;
        SeasonsPrevButton.Visibility = canScroll && SeasonsScrollViewer.HorizontalOffset > 1
            ? Visibility.Visible
            : Visibility.Collapsed;
        SeasonsNextButton.Visibility = canScroll &&
            SeasonsScrollViewer.HorizontalOffset < SeasonsScrollViewer.ScrollableWidth - 1
                ? Visibility.Visible
                : Visibility.Collapsed;
    }

    private void SiblingEpisodesPrev_Click(object sender, RoutedEventArgs e)
        => ScrollSiblingEpisodes(-1);

    private void SiblingEpisodesNext_Click(object sender, RoutedEventArgs e)
        => ScrollSiblingEpisodes(1);

    private void ScrollSiblingEpisodes(int direction)
    {
        var stride = SiblingEpisodeCardWidth() + SiblingEpisodesPanel.Spacing;
        // The .01 keeps a page of N whole cards at N when the viewport is a fraction of a pixel short of them (scaled displays).
        var cardsPerPage = Math.Max(1, Math.Floor(SiblingEpisodesScrollViewer.ViewportWidth / stride + .01));
        var position = SiblingEpisodeNavigationOffset / stride;
        // A drag or horizontal wheel can leave a partial card at the leading
        // edge. Start the next page from a whole-card index in either direction.
        var index = direction > 0 ? Math.Floor(position + .001) + cardsPerPage
            : Math.Ceiling(position - .001) - cardsPerPage;
        ScrollSiblingEpisodesTo(index * stride);
    }

    private void ScrollSiblingEpisodesTo(double offset, bool animate = true)
    {
        var target = Math.Clamp(offset, 0, Math.Max(0, SiblingEpisodesScrollViewer.ScrollableWidth));
        var request = SiblingEpisodesScrollViewer.ScrollTo(target, 0, new ScrollingScrollOptions(
            animate ? ScrollingAnimationMode.Auto : ScrollingAnimationMode.Disabled,
            ScrollingSnapPointsMode.Ignore));
        // Offset notifications lag queued requests. Retain the clamped target
        // until this operation ends, and ignore older interrupted completions.
        if (request >= 0)
        {
            _siblingEpisodesScrollTarget = target;
            _siblingEpisodesScrollRequest = request;
        }
        else if (_siblingEpisodesScrollTarget is not { } pending || Math.Abs(pending - target) > .001)
            RetireSiblingEpisodeScrollRequest();
        UpdateSiblingEpisodeScrollButtons();
    }

    private void UpdateSiblingEpisodeScrollButtons()
    {
        if (SiblingEpisodesArrowPanel == null || SiblingEpisodesPrevButton == null || SiblingEpisodesNextButton == null)
            return;

        var canScroll = SiblingEpisodesScrollViewer.ExtentWidth > SiblingEpisodesScrollViewer.ViewportWidth + 1;
        SiblingEpisodesArrowPanel.Visibility = canScroll ? Visibility.Visible : Visibility.Collapsed;
        var canScrollPrev = canScroll && SiblingEpisodesScrollViewer.HorizontalOffset > 1;
        var canScrollNext = canScroll &&
            SiblingEpisodesScrollViewer.HorizontalOffset < SiblingEpisodesScrollViewer.ScrollableWidth - 1;
        SiblingEpisodesPrevButton.Visibility = canScrollPrev ? Visibility.Visible : Visibility.Collapsed;
        SiblingEpisodesNextButton.Visibility = canScrollNext ? Visibility.Visible : Visibility.Collapsed;
        SiblingEpisodesPrevButton.IsEnabled = canScrollPrev;
        SiblingEpisodesNextButton.IsEnabled = canScrollNext;
    }

    private void SiblingEpisodesScrollViewer_PointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(SiblingEpisodesScrollViewer);
        if (!point.Properties.IsLeftButtonPressed && !point.IsInContact)
            return;

        RetireSiblingEpisodeScrollRequest();
        _siblingEpisodesDragPointerId = e.Pointer.PointerId;
        _siblingEpisodesDragStartX = point.Position.X;
        _siblingEpisodesDragStartOffset = SiblingEpisodesScrollViewer.HorizontalOffset;
        _siblingEpisodesDragging = false;
    }

    private void SiblingEpisodesScrollViewer_PointerMoved(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (_siblingEpisodesDragPointerId != e.Pointer.PointerId)
            return;

        var point = e.GetCurrentPoint(SiblingEpisodesScrollViewer);
        var delta = point.Position.X - _siblingEpisodesDragStartX;
        if (!_siblingEpisodesDragging)
        {
            if (Math.Abs(delta) < SiblingEpisodesDragThreshold)
                return;

            _siblingEpisodesDragging = SiblingEpisodesScrollViewer.CapturePointer(e.Pointer);
            if (!_siblingEpisodesDragging)
            {
                ResetSiblingEpisodesDragState();
                return;
            }
        }

        var target = Math.Clamp(
            _siblingEpisodesDragStartOffset - delta,
            0,
            Math.Max(0, SiblingEpisodesScrollViewer.ScrollableWidth));
        ScrollSiblingEpisodesTo(target, animate: false);
        UpdateSiblingEpisodeScrollButtons();
        e.Handled = true;
    }

    private void SiblingEpisodesScrollViewer_PointerReleased(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (_siblingEpisodesDragPointerId != e.Pointer.PointerId)
            return;

        var handled = _siblingEpisodesDragging;
        if (_siblingEpisodesDragging)
            SiblingEpisodesScrollViewer.ReleasePointerCapture(e.Pointer);
        ResetSiblingEpisodesDragState();
        e.Handled = handled;
    }

    private void SiblingEpisodesScrollViewer_PointerCanceled(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        => ResetSiblingEpisodesDragState();

    private void SiblingEpisodesScrollViewer_PointerCaptureLost(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        => ResetSiblingEpisodesDragState();

    private void ResetSiblingEpisodesDragState()
    {
        _siblingEpisodesDragPointerId = null;
        _siblingEpisodesDragging = false;
    }

    private double SeasonWidth(double width) => width < 1024 ? 112 : ActualHeight > 0 && ActualHeight <= 650 && width > ActualHeight ? 80 : 140;

    private void UpdateResponsiveLayout(double width)
    {
        if (width <= 0) return;
        if (_compactEpisodeParts != (width < 640))
        {
            _compactEpisodeParts = width < 640;
            UpdateEpisodePartTitles();
        }

        var heroGutter = width >= 1280 ? 48d : width >= 1024 ? 40d : width >= 640 ? 24d : 16d;
        var contentGutter = width >= 1024 ? 40d : width >= 640 ? 24d : 16d;
        HeroContentGrid.Margin = new Thickness(heroGutter, 0, heroGutter, 32);
        // CSS page-shell-wide uses border-box sizing: its 1520px maximum
        // includes the responsive inline padding. XAML margins are external,
        // so subtract them to keep the same outer shell width and centering.
        HeroContentGrid.MaxWidth = Math.Max(0, 1520 - (heroGutter * 2));
        DetailSkeletonHeroContent.Margin = new Thickness(heroGutter, 112, heroGutter, 32);
        DetailSkeletonHeroContent.MaxWidth = Math.Max(0, 1520 - (heroGutter * 2));
        DetailContentPanel.Padding = new Thickness(contentGutter, 40, contentGutter, 48);
        DetailSkeletonSections.Padding = new Thickness(contentGutter, 40, contentGutter, 48);
        DetailErrorContent.Margin = new Thickness(contentGutter, 32, contentGutter, 0);
        DetailErrorContent.MaxWidth = Math.Max(0, 1400 - (contentGutter * 2));
        SeasonEpisodesFatalErrorContent.Margin = new Thickness(
            contentGutter,
            width >= 640 ? 40 : 24,
            contentGutter,
            0);
        DetailContentPanel.Spacing = width >= 640 ? 56 : 48;
        // PageBack is positioned independently of the page-shell gutters in
        // the WebUI (left-2; top-4 on compact and top-6 from sm upward).
        BackButton.Margin = new Thickness(8, width >= 640 ? 24 : 16, 0, 0);

        var stackedHero = width < 1024 && _tvViewport == null;
        var hidesPoster = ViewModel.Item?.Type == "episode";
        Grid.SetRow(HeroPosterContainer, 0);
        Grid.SetColumn(HeroPosterContainer, 0);
        Grid.SetRow(HeroInfoPanel, stackedHero && !hidesPoster ? 1 : 0);
        Grid.SetColumn(HeroInfoPanel, stackedHero || hidesPoster ? 0 : 1);
        Grid.SetColumnSpan(HeroInfoPanel, stackedHero || hidesPoster ? 2 : 1);
        HeroContentGrid.ColumnSpacing = hidesPoster ? 0 : 24;
        HeroContentGrid.RowSpacing = stackedHero && !hidesPoster ? 24 : 0;

        Grid.SetRow(DetailSkeletonPoster, 0);
        Grid.SetColumn(DetailSkeletonPoster, 0);
        if (DetailSkeletonPoster.Parent is Grid skeletonGrid &&
            skeletonGrid.Children.Count > 1 &&
            skeletonGrid.Children[1] is FrameworkElement skeletonInfo)
        {
            Grid.SetRow(skeletonInfo, stackedHero ? 1 : 0);
            Grid.SetColumn(skeletonInfo, stackedHero ? 0 : 1);
            Grid.SetColumnSpan(skeletonInfo, stackedHero ? 2 : 1);
            skeletonGrid.RowSpacing = stackedHero ? 24 : 0;
        }

        var isSeason = ViewModel.Item?.Type == "season";
        var isSquare = ViewModel.Item?.Type == "audiobook";
        var posterWidth = isSeason
            ? width >= 640 ? 160d : 140d
            : isSquare
                ? width >= 640 ? 260d : 200d
                : width >= 640 ? 220d : 170d;
        HeroPosterContainer.Width = posterWidth;
        HeroPosterContainer.Height = isSquare ? posterWidth : posterWidth * 1.5;
        DetailSkeletonPoster.Width = width >= 640 ? 220 : 170;
        DetailSkeletonPoster.Height = DetailSkeletonPoster.Width * 1.5;

        var titleSize = isSeason
            ? width >= 640 ? 36d : 30d
            : width >= 1024 ? 72d : width >= 640 ? 48d : 36d;
        TitleText.CharacterSpacing = isSeason ? -25 : -50;
        TitleText.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        SizeHeroTitle(titleSize, titleSize * (isSeason ? 1.1d : 0.98d));
        HeroLogoImage.MaxWidth = TitleArtPending.MaxWidth = width >= 1024 ? 480 : 420;
        HeroLogoImage.Height = TitleArtPending.Height = width >= 1024 ? 112 : 80;
        HeroLogoImage.MaxHeight = HeroLogoImage.Height;

        var seasonCardWidth = SeasonWidth(width);
        foreach (var child in SeasonsLoadingSkeleton.Children.OfType<SkeletonPoster>())
            child.SetResponsiveWidth(seasonCardWidth);
        if (SeasonsPanel.Children.Count > 0 && Math.Abs(_seasonCardWidth - seasonCardWidth) > 0.5)
            BuildSeasonCards();

        if (_tvViewport != null) SizeTvViewport();
        UpdateSimilarGridLayout(width);
        foreach (var panel in ExtrasGroupsPanel.Children.OfType<StackPanel>())
            if (panel.Children.LastOrDefault() is Grid extrasGrid) ReflowExtras(extrasGrid, width);
        LayoutAudiobook(width);
        if (_seriesScreen != null || _isEmbeddedSeason) SizeSeriesHero(width);
    }

    private void UpdateSimilarGridLayout(double width)
    {
        var viewport = WebUiViewport.Width(this, width);
        var cardWidth = _uiCustomizationService.CardPresentation.PosterSize switch
        {
            "compact" => viewport >= 1024 ? 160d : viewport >= 640 ? 140d : 120d,
            "large" => viewport >= 1024 ? 220d : viewport >= 640 ? 195d : 170d,
            _ => viewport >= 1024 ? 185d : viewport >= 640 ? 160d : 140d,
        };
        SimilarLoadingSkeleton.Spacing = viewport >= 1024 ? 20 : 16;
        foreach (var placeholder in SimilarLoadingSkeleton.Children.OfType<StackPanel>())
        {
            placeholder.Width = cardWidth;
            placeholder.Children.OfType<SkeletonPoster>().Single().SetResponsiveWidth(cardWidth);
            var caption = placeholder.Children.OfType<SkeletonText>().Single();
            caption.Width = cardWidth * .75; caption.HorizontalAlignment = HorizontalAlignment.Left;
            caption.Visibility = Visibility.Visible;
        }
        foreach (var child in SimilarPanel.Children)
        {
            if (child is RecommendationPosterCard card)
                card.SetLayout(cardWidth);
        }
        ApplyAlsoInLayout(cardWidth, viewport);
    }

    private void ComposeHeroLayout()
    {
        // DetailHero keeps metadata, scores, overview, credits, genres, and
        // actions inside the artwork hero. Earlier desktop builds rendered
        // everything except the title below the backdrop, which made the page
        // visibly unlike the WebUI even though all controls were functional.
        if (ScoresPanel.Children.Count > 0)
            ScoresPanel.Children[0].Visibility = Visibility.Collapsed;
        HeroMetadataRow.Children.Remove(ScoresPanel);

        // ActionBar.tsx renders two distinct rows. Detach the stream selectors
        // from the old split Play button / primary row before moving both rows
        // into the hero information column.
        SplitPlayButton.Children.Remove(VersionDropdownButton);
        SplitPlayButton.Children.Remove(VersionSeparator);
        VersionSeparator.Visibility = Visibility.Collapsed;
        HeroActionsRow.Children.Remove(EditionButton);
        HeroActionsRow.Children.Remove(AudioTracksButton);
        HeroActionsRow.Children.Remove(SubtitlesPopoverButton);
        PlaybackOptionsRow.Children.Add(VersionDropdownButton);
        PlaybackOptionsRow.Children.Add(EditionButton);
        PlaybackOptionsRow.Children.Add(AudioTracksButton);
        PlaybackOptionsRow.Children.Add(SubtitlesPopoverButton);

        MoveIntoHero(HeroMetadataRow);
        MoveIntoHero(ScoresPanel);
        MoveIntoHero(EpisodePartsHeader);
        MoveIntoHero(EpisodePartTitle);
        MoveIntoHero(OverviewText);
        MoveIntoHero(RevealEpisodeOverviewButton);
        MoveIntoHero(OverviewTranslationLabel);
        MoveIntoHero(TranslateOverviewButton);
        MoveIntoHero(HeroCrewLine);
        MoveIntoHero(GenresBadgesPanel);
        MoveIntoHero(BookProgressSummaryText);
        MoveIntoHero(HeroActionsRow);
        MoveIntoHero(PlaybackOptionsRow);
        MoveIntoHero(CatchUpLine);

        HeroMetadataRow.Margin = new Thickness(0, 6, 0, 0);
        ScoresPanel.Margin = new Thickness(0, 2, 0, 0);
        OverviewText.Margin = new Thickness(0, 4, 0, 0);
        RevealEpisodeOverviewButton.Margin = new Thickness(0, 2, 0, 0);
        OverviewTranslationLabel.Margin = new Thickness(0, 2, 0, 0);
        TranslateOverviewButton.Margin = new Thickness(0, 2, 0, 0);
        HeroCrewLine.Margin = new Thickness(0, 2, 0, 0);
        GenresBadgesPanel.Margin = new Thickness(0, 4, 0, 0);
        BookProgressSummaryText.Margin = new Thickness(0, 4, 0, 0);
        HeroActionsRow.Margin = new Thickness(0, 8, 0, 0);
        PlaybackOptionsRow.Margin = new Thickness(0, 0, 0, 0);
    }

    private void UpdateThemeGradientColors()
    {
        if (Application.Current.Resources["AppBackgroundColor"] is not Windows.UI.Color background)
            return;

        Windows.UI.Color WithAlpha(byte alpha) => Microsoft.UI.ColorHelper.FromArgb(
            alpha, background.R, background.G, background.B);

        DetailBottomTransparent.Color = WithAlpha(0);
        DetailBottomSoft.Color = WithAlpha(0x1F);
        DetailBottomMid.Color = WithAlpha(0x75);
        DetailBottomStrong.Color = WithAlpha(0xDB);
        DetailBottomSolid.Color = WithAlpha(0xFF);
        DetailLeftSolid.Color = WithAlpha(0xEB);
        DetailLeftStrong.Color = WithAlpha(0x9E);
        DetailLeftSoft.Color = WithAlpha(0x3D);
        DetailLeftTransparent.Color = WithAlpha(0);
        DetailVignetteStrong.Color = Microsoft.UI.ColorHelper.FromArgb(0x2E, 0, 0, 0);
        DetailVignetteSoft.Color = Microsoft.UI.ColorHelper.FromArgb(0, 0, 0, 0);
        DetailVignetteTransparent.Color = Microsoft.UI.ColorHelper.FromArgb(0, 0, 0, 0);

        SkeletonLeftSolid.Color = WithAlpha(0xFF);
        SkeletonLeftMid.Color = WithAlpha(0xB3);
        SkeletonLeftSoft.Color = WithAlpha(0x33);
        SkeletonBottomTransparent.Color = WithAlpha(0);
        SkeletonBottomSolid.Color = WithAlpha(0xFF);
        if (_audiobookLayout && ViewModel.Item is { } item) ApplyAudiobookTint(item.PosterThumbhash);
    }

    private void MoveIntoHero(UIElement element)
    {
        var index = DetailContentPanel.Children.IndexOf(element);
        if (index >= 0)
            DetailContentPanel.Children.RemoveAt(index);
        HeroInfoPanel.Children.Add(element);
    }

    private Action? _pendingDetailUpdate;
    private int _pendingDetailChanges;

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        var client = App.Services.GetRequiredService<SiloApiClient>();
        // Committed VM state survives access/read invalidation, but not an owner change.
        var identity = client.CaptureIdentityContext();
        var item = ViewModel.Item;
        var navigation = _navigationCts;
        bool Current() => client.IsCurrentIdentityContext(identity) && ReferenceEquals(ViewModel.Item, item)
            && ReferenceEquals(_navigationCts, navigation) && navigation?.IsCancellationRequested != true;
        if (args.PropertyName == nameof(ViewModel.BoxSet))
            DispatcherQueue.TryEnqueue(BuildBoxSetRow);
        else if (args.PropertyName == nameof(ViewModel.AlsoIn))
            DispatcherQueue.TryEnqueue(BuildAlsoInRow);
        else if (args.PropertyName == nameof(ViewModel.UserRating))
            DispatcherQueue.TryEnqueue(() => { if (Current()) UpdateStarRating(); });
        else if (args.PropertyName == nameof(ViewModel.IsWatched))
            DispatcherQueue.TryEnqueue(() => { if (Current()) UpdateWatchedButton(); });
        else if (args.PropertyName == nameof(ViewModel.IsFavorite))
            DispatcherQueue.TryEnqueue(() => { if (Current()) { UpdateFavoriteButton(); BuildMoreFlyout(); } });
        else if (args.PropertyName is nameof(ViewModel.Item) or nameof(ViewModel.Episodes) or nameof(ViewModel.Seasons))
        {
            var change = args.PropertyName == nameof(ViewModel.Item) ? 1
                : args.PropertyName == nameof(ViewModel.Episodes) ? 2 : 4;
            // The initial Item notification can be dispatched after the rail starts loading.
            // Only invalidate a rail that was already loaded when the notification arrived.
            _pendingDetailChanges |= change | (!_seriesSwitchCommitting && _seriesScreen is { Loaded: true } ? 8 : 0);
            var queued = _pendingDetailUpdate != null;
            // All notifications from a committed sweep share one dispatcher update.
            // The latest owner also retires updates queued by an older navigation.
            _pendingDetailUpdate = () =>
            {
                var changes = _pendingDetailChanges;
                _pendingDetailChanges = 0;
                if (!Current()) return;
                // Empty series rows may still own a loading/error presentation.
                // Let the series layout preserve or retry it, rather than hiding it.
                if (_seriesScreen != null && (changes & 8) != 0 && item != null)
                    QueueSeriesRefresh();
                if (_seriesScreen == null && ((changes & 4) != 0 || (changes & 2) != 0 && ViewModel.Episodes.Count == 0)
                    && item is { Type: "series" } && navigation != null)
                    _ = UpdateSeriesLayoutAsync(item.ContentId, navigation.Token);
                if ((changes & 2) != 0 && ViewModel.Episodes.Count == 0 && item is { Type: "season" })
                {
                    if (!_isEmbeddedSeason) BuildEpisodeRows();
                    // A parent remap retires the season's canonical rows. An
                    // explicit play target does not remove the need to reload
                    // its grid, and a legacy fallback cannot wait for a click.
                    if (item is { Type: "season" } && navigation != null
                        && ViewModel.ParentPlaybackRevision != _seasonParentPlaybackRevision
                        && ViewModel.EpisodesSeasonContentId == null && !ViewModel.IsEpisodesLoading)
                    {
                        _seasonParentPlaybackRevision = ViewModel.ParentPlaybackRevision;
                        _ = ReloadRemappedSeasonEpisodesAsync(item, navigation);
                    }
                }
                ApplyEpisodeSpoilers();
                ApplySeasonAction();
                RefreshContainerCountBadges();
                _ = ApplySeriesActionAsync();
                if ((changes & 1) != 0)
                {
                    BuildMoreFlyout();
                    if (item is { Type: "season" })
                    {
                        var seasonLabel = _isEmbeddedSeason ? SeriesSeasonTitle(item.SeasonNumber, item.IsSpecials == true) : SeasonLabel(item);
                        if (!_isEmbeddedSeason) BuildSeasonBreadcrumb(item, seasonLabel);
                        TitleText.Text = _isEmbeddedSeason || string.IsNullOrWhiteSpace(item.SeriesTitle) ? seasonLabel : item.SeriesTitle;
                    }
                }
            };
            if (!queued && !DispatcherQueue.TryEnqueue(() =>
            {
                var update = _pendingDetailUpdate;
                _pendingDetailUpdate = null;
                update?.Invoke();
            }))
            {
                _pendingDetailUpdate = null;
                _pendingDetailChanges = 0;
            }
        }
    }

    private void RefreshContainerCountBadges()
    {
        if (ViewModel.Item is not { } item) return;
        if (item.Type == "series")
        {
            var episodeCount = item.EpisodeCount ?? ViewModel.Seasons.Sum(season => Math.Max(0, season.EpisodeCount));
            ShowSeasonCount(item);
            SiloPlayer.Controls.MediaItemCardActions.BindText(EpisodeCountText, "Text", element => element.Text = SiloPlayer.Core.Localization.AppStrings.Uppercase(SiloPlayer.Core.Localization.AppStrings.Get("web.detail.badges.episodes", new Dictionary<string, object?> { ["count_text"] = (episodeCount).ToString("N0", SiloPlayer.Core.Localization.AppStrings.FormatCulture),  ["count"] = episodeCount })));
            EpisodeCountBadge.Visibility = episodeCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        else if (item.Type == "season")
        {
            var count = item.EpisodeCount ?? ViewModel.Episodes.Count;
            SiloPlayer.Controls.MediaItemCardActions.BindText(RuntimeText, "Text", element => element.Text = SiloPlayer.Core.Localization.AppStrings.Uppercase(SiloPlayer.Core.Localization.AppStrings.Get("web.detail.badges.episodes", new Dictionary<string, object?> { ["count_text"] = (count).ToString("N0", SiloPlayer.Core.Localization.AppStrings.FormatCulture),  ["count"] = count })));
            RuntimeBadge.Visibility = Visibility.Visible;
        }
        if (ViewModel.Episodes.Count > 0 && (item.Type == "season" || item.Type == "series" && ViewModel.Seasons.Count == 1))
            SiloPlayer.Controls.MediaItemCardActions.BindText(EpisodesTotalText, "Text", element => element.Text = SiloPlayer.Core.Localization.AppStrings.Get("web.detail.seasons.totalCount", new Dictionary<string, object?> { ["count"] = item.EpisodeCount ?? ViewModel.Episodes.Count }));
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        if (!_isEmbeddedSeason)
        {
            App.Services.GetRequiredService<CatalogApi>().LibraryCacheInvalidated -= RefreshBoxSetRow;
            App.Services.GetRequiredService<CatalogApi>().LibraryCacheInvalidated += RefreshBoxSetRow;
            App.Services.GetRequiredService<SiloApiClient>().LocalizedReads.Invalidated -= BoxSetLanguageChanged;
            App.Services.GetRequiredService<SiloApiClient>().LocalizedReads.Invalidated += BoxSetLanguageChanged;
            SettingsViewModel.TitleArtPreferenceChanged -= OnTitleArtPreferenceChanged;
            SettingsViewModel.TitleArtPreferenceChanged += OnTitleArtPreferenceChanged;
        }
        UpdateBackdropHeight();
        UpdateResponsiveLayout(ActualWidth);
        if (XamlRoot?.Content is FrameworkElement root)
        {
            _rootElement = root;
            _rootElement.SizeChanged += OnRootSizeChanged;
        }
    }

    private void OnRootSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateBackdropHeight();
        UpdateResponsiveLayout(_isEmbeddedSeason ? ActualWidth : e.NewSize.Width);
    }

    private bool IsActiveAudiobook() => ViewModel.Item?.Type == "audiobook" && _playerService?.IsAudiobook == true
        && _playerService.State != Services.PlayerState.Idle && _playerService.ContentId == ViewModel.Item.ContentId;
    private void OnDetailPauseChanged(bool paused) => DispatcherQueue.TryEnqueue(UpdateActiveAudiobook);
    // Position arrives per decoded frame for any playing title; the summary shows whole seconds.
    private readonly PositionSecondGate _detailPositionGate = new();
    private void OnDetailPositionChanged(double position)
    {
        if (_detailPositionGate.ShouldUpdate(position)) DispatcherQueue.TryEnqueue(UpdateActiveAudiobook);
    }
    // The book page follows this book's live player: Pause/Resume, the
    // listened bar and the current chapter (AudiobookContent.tsx).
    private void UpdateActiveAudiobook() => UpdateAudiobookListening();

    private void OnPlayerStateChanged(Services.PlayerState state)
    {
        // A player no longer covering the page releases a held server metadata reload.
        if (state is not (Services.PlayerState.Expanded or Services.PlayerState.Fullscreen))
            _serverMetadataWatch?.Resume();
        if (state == Services.PlayerState.Idle)
        {
            DispatcherQueue?.TryEnqueue(() =>
            {
                if (_navigationCts is not { IsCancellationRequested: false }) return;
                RefreshTitleRecapAfterPlayback(_playerService?.PendingProgressSave ?? Task.CompletedTask);
                // A container's playable ID names an episode, not this page's
                // owner. Its /watch controls must never be painted on the container.
                if (ViewModel.Item?.Type is "series")
                    _ = ApplySeriesActionAsync();
                else if (ViewModel.Item?.Type is "season")
                    ApplySeasonAction();
                else if (_playableContentId != null)
                {
                    RetirePrePlayTrackChoices();
                    _ = LoadWatchDetailAsync(_playableContentId);
                }
                _ = ViewModel.RefreshWatchedStateAsync(
                    _playerService?.PendingProgressSave ?? Task.CompletedTask,
                    _navigationCts.Token);
            });
        }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        RetireSiblingEpisodeScrollRequest();
        SaveSeriesVisit();
        var music = App.Services.GetService<SiloPlayer.Services.ThemeMusicService>();
        if (e.SourcePageType == typeof(ItemDetailPage)) music?.Suspend(); else music?.Stop();
        base.OnNavigatedFrom(e);
        RetireSeriesNavigation(clear: false);
        DetachDetailVisit();
    }

    private void DetachDetailVisit()
    {
        _revealedEpisodeOverviewId = null;

        SettingsViewModel.TitleArtPreferenceChanged -= OnTitleArtPreferenceChanged;
        ++_titleArtRevision;
        ViewModel.CancelPendingLoads();
        EndServerMetadataWatch();
        RetireTitleRecap();
        _uiCustomizationService.Changed -= UICustomization_Changed;
        App.Services.GetRequiredService<global::SiloPlayer.Services.CardOverlayService>().Changed -= OnSeasonOverlaySettingsChanged;
        _navigationCts?.Cancel();
        _navigationCts?.Dispose();
        _navigationCts = null;
        _singleSeasonEpisodesCts?.Cancel();
        _singleSeasonEpisodesCts?.Dispose();
        _singleSeasonEpisodesCts = null;
        _singleSeasonEpisodesTask = null;
        _singleSeasonEpisodesContentId = null;
        App.Services.GetRequiredService<CatalogApi>().LibraryCacheInvalidated -= RefreshBoxSetRow;
        App.Services.GetRequiredService<SiloApiClient>().LocalizedReads.Invalidated -= BoxSetLanguageChanged;
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        if (_rootElement != null)
        {
            _rootElement.SizeChanged -= OnRootSizeChanged;
            _rootElement = null;
        }
        if (_playerService != null)
        {
            _playerService.StateChanged -= OnPlayerStateChanged;
            _playerService.PauseChanged -= OnDetailPauseChanged;
            _playerService.PositionChanged -= OnDetailPositionChanged;
            _subscribedToStateChanged = false;
        }
        _translationCts?.Cancel();
        _translationCts?.Dispose();
        _translationCts = null;
        _overviewTranslationInterrupted = false;
        _translateButtonMode = false;
        _episodesTranslationCts?.Cancel();
        _episodesTranslationCts?.Dispose();
        _episodesTranslationCts = null;
        _episodesTranslationKey = null;
        _isTranslatingEpisodes = false;
        _episodesTranslationInterrupted = false;
        _detailArtworkInterrupted = false;
        _interruptedCardArtwork.Clear();
        _detailCompanionInterrupted = false;
        _imageCts?.Cancel();
        _imageCts?.Dispose();
        _imageCts = null;
        CloseTrailerModal();
        _trailerPlayer?.Close();
    }

    private string? _currentContentId;
    private string? _playableContentId; // The actual episode/movie ID used for watch detail
    private bool _subscribedToStateChanged;
    private double _seasonCardWidth;
    private Func<string> _seasonEpisodesErrorMessage = () => SiloPlayer.Core.Localization.AppStrings.Get("web.detail.seasons.notFound");
    private int _seasonEpisodesLoads;

    private bool IsCurrentDetail(string contentId) =>
        _navigationCts is { IsCancellationRequested: false }
        && string.Equals(_currentContentId, contentId, StringComparison.Ordinal)
        && string.Equals(ViewModel.Item?.ContentId, contentId, StringComparison.Ordinal);

    private bool IsActiveDetail(string contentId, CancellationToken cancellationToken) =>
        !cancellationToken.IsCancellationRequested && IsCurrentDetail(contentId);

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        RetireSiblingEpisodeScrollRequest();
        base.OnNavigatedTo(e);
        var route = e.Parameter as ItemDetailNavigationArgs;
        var contentId = e.Parameter as string ?? route?.ContentId;
        _seriesRoute = route;
        _seriesRestore = route?.SeriesVisit is { } prior &&
            App.Services.GetRequiredService<SiloApiClient>().IsCurrentIdentityContext(prior.Identity) ? prior : null;
        _seriesRestoreInitialOffset = ContentScroll.VerticalOffset;
        _seriesRestoreScrolled = false;
        if (_seriesRestore != null) contentId = _seriesRestore.ContentId;
        else if (e.NavigationMode == NavigationMode.Back && _retainedSeriesRoute != null)
            contentId = _retainedSeriesRoute;
        var libraryId = _seriesRestore != null ? _seriesRestore.DetailLibraryId : route?.LibraryId;
        await LoadDetailRouteAsync(contentId, libraryId);
        if (_seriesRestore == null && _seriesScreen != null) SaveSeriesVisit();
    }

    private async Task LoadDetailRouteAsync(string? contentId, int? libraryId, MediaItemDetail? preparedItem = null,
        IReadOnlyList<Episode>? preparedSeasonEpisodes = null, IReadOnlyDictionary<string, long>? preparedProgress = null,
        ItemDetailPrefetchCache.MetadataRead? preparedMetadata = null)
    {
        var seriesSwitch = _seriesSwitchCommitting ? _seriesSelectionRead : null;
        var ownsCollectionsAtLoad = ViewModel.OwnsSeriesEpisodeSelection;
        ViewModel.HasSeriesCollectionsLibrary = seriesSwitch != null && _seriesScreen != null || _seriesRestore != null;
        ViewModel.SeriesCollectionsLibraryId = _seriesRestore is { } restore ? restore.SeriesLibraryId : _seriesScreen?.Library;
        if (seriesSwitch != null) _pendingDetailChanges = 0;
        // Navigation away removes this subscription; cached revisits need it too.
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        _uiCustomizationService.Changed -= UICustomization_Changed;
        _uiCustomizationService.Changed += UICustomization_Changed;
        var overlays = App.Services.GetRequiredService<global::SiloPlayer.Services.CardOverlayService>();
        overlays.Changed -= OnSeasonOverlaySettingsChanged;
        overlays.Changed += OnSeasonOverlaySettingsChanged;
        _navigationCts?.Cancel();
        _navigationCts?.Dispose();
        _navigationCts = new CancellationTokenSource();
        _revealedEpisodeOverviewId = null;
        _episodeCardSpoilerOwner = null;
        ++_overviewConfigurationRevision;
        _translationCts?.Cancel();
        _translationCts?.Dispose();
        _translationCts = null;
        OverviewText.Opacity = 1;
        TranslateOverviewButton.Visibility = Visibility.Collapsed;
        var navigationToken = _navigationCts.Token;

        // This page instance can be reused while navigating directly between
        // detail routes. Never let the previous item's watch response or
        // pre-play selections influence the next item's actions while its
        // companion watch request is still loading.
        _watchDetail = null;
        // A series screen swaps its hero in place; its line is composed again when the new item paints.
        RetireTitleRecap();
        if (seriesSwitch == null) ShowCatchUpLine(null, slot: false);
        _detailVersions = new(); _detailVersionOwner = null;
        _trackSelectionFileId = null; _trackSelectionOwner = null;
        ++_versionQualityRevision;
        _siblingEpisodes.Clear();
        _selectedVersion = null;
        _selectedVersionWasExplicit = false;
        _selectedVersionOwner = null;
        _ebookProgressOwner = null;
        _ebookProgressFileId = null;
        _ebookProgressFraction = 0;
        _mediaActionCapabilitiesId = null;
        _offerSeekPreviews = _offerMarkerDetection = _honorMarkerSettings = false;
        _playableContentId = null;
        _selectedAudioTrackIndex = null;
        _selectedSubtitleIndex = null;
        _selectedSubtitleSignature = null; _prePlaySubtitleRollback = null;
        _downloadedSubtitles = [];
        _seasonEpisodesErrorMessage = () => SiloPlayer.Core.Localization.AppStrings.Get("web.detail.seasons.notFound");
        SeasonEpisodesFatalError.Visibility = Visibility.Collapsed;
        ContentScroll.Visibility = Visibility.Visible;

        // Subscribe to player state changes to refresh play button after playback ends
        if (!_isEmbeddedSeason && !_subscribedToStateChanged)
        {
            _subscribedToStateChanged = true;
            _playerService = App.Services.GetRequiredService<Services.PlayerService>();
            _playerService.StateChanged += OnPlayerStateChanged;
            _playerService.PauseChanged += OnDetailPauseChanged;
            _playerService.PositionChanged += OnDetailPositionChanged;
        }

        if (!string.IsNullOrEmpty(contentId))
        {
            _currentContentId = contentId;
            // Watch before the first read, so a change that lands during it is not lost.
            BeginServerMetadataWatch(contentId, libraryId, preparedMetadata);
            if (preparedItem == null) ShowBookSkeleton(libraryId);
            await ViewModel.LoadRouteInLibraryAsync(contentId, libraryId,
                _playerService?.PendingProgressSave ?? Task.CompletedTask, preparedItem, navigationToken, preparedProgress);
            if (_currentContentId == contentId) HideBookSkeleton();
            if (_currentContentId != contentId || navigationToken.IsCancellationRequested)
                return;
            if (ViewModel.Item == null)
            {
                App.Services.GetRequiredService<Services.ToastService>().Error(
                    ViewModel.ErrorMessage ?? "Failed to load item");
                return;
            }
            if (ViewModel.Item.ContentId != contentId)
                return;

            if (!_isEmbeddedSeason)
            {
                var parentCache = ViewModel.Item.Type == "season"
                    ? App.Services.GetRequiredService<ItemDetailPrefetchCache>() : null;
                var parentProgress = parentCache?.CaptureSettledProgressSaves();
                using var parentMetadata = !string.IsNullOrEmpty(ViewModel.Item.SeriesId)
                    ? parentCache?.TrackMetadataRead(ViewModel.Item.SeriesId, libraryId) : null;
                var resolved = await ResolveSeriesRouteAsync(ViewModel.Item, libraryId, navigationToken);
                if (!IsActiveDetail(contentId, navigationToken)) return;
                if (resolved != null && resolved.ContentId != contentId)
                {
                    await LoadDetailRouteAsync(resolved.ContentId, libraryId, resolved, preparedProgress: parentProgress,
                        preparedMetadata: parentMetadata);
                    return;
                }
                PrepareSeriesNavigation(ViewModel.Item);
            }

            // Paint the item response immediately. Series enrichment and season
            // episode queries are companion requests in the WebUI and must not
            // hold the entire page behind another network round trip.
            ClearEpisodeRangePresentation();
            UpdateUI();
            if (seriesSwitch != null) FinishSeriesSwitch(seriesSwitch);
            _serverMetadataWatch?.Resume();
            AdvisoryAgeBadge.Visibility = Visibility.Collapsed;
            _ = RefreshVersionQualityAsync();
            _ = LoadAdvisoryDisplayAsync(ViewModel.Item, navigationToken);
            _ = LoadMediaActionCapabilitiesAsync(ViewModel.Item, navigationToken);
            StartEpisodeOrderSummary(ViewModel.Item, navigationToken);
            var music = App.Services.GetService<SiloPlayer.Services.ThemeMusicService>();
            if (!_isEmbeddedSeason && music != null) _ = music.SelectAsync(ViewModel.Item, navigationToken);
            _requestSeasonsContentId = null;
            if (ViewModel.Item.Type == "series") _ = LoadSeriesRequestActionAsync(ViewModel.Item, navigationToken);

            if (ViewModel.Item.Type == "episode")
            {
                _playableContentId = contentId;
                _ = LoadWatchDetailAsync(contentId);
            }

            // If this is an episode, enrich with series metadata
            if (_seriesScreen == null && ViewModel.Item?.Type == "episode" && !string.IsNullOrEmpty(ViewModel.Item.SeriesId))
            {
                _ = EnrichEpisodeAndRefreshAsync(
                    contentId,
                    ViewModel.Item.SeriesId,
                    navigationToken);
            }

            // If this is a season, load its episodes for display
            if (ViewModel.Item?.Type == "season")
            {
                EpisodesSection.Visibility = _isEmbeddedSeason ? Visibility.Collapsed : Visibility.Visible;
                EpisodesLoadingSkeleton.Visibility = Visibility.Visible;
                EpisodesLoadError.Visibility = Visibility.Collapsed;
                EpisodesPanel.Visibility = Visibility.Collapsed;
                var episodesParentId = ViewModel.Item.SeriesId;
                var episodesParentRevision = ViewModel.ParentPlaybackRevision;
                var episodesLoaded = await LoadSeasonEpisodesCoreAsync(
                    ViewModel.Item.ContentId,
                    ViewModel.Item.SeasonNumber ?? 0,
                    navigationToken, preparedSeasonEpisodes);
                if (_currentContentId != contentId || ViewModel.Item?.ContentId != contentId)
                    return;
                if (navigationToken.IsCancellationRequested)
                    return;
                // A parent remap retires this read, but not navigation. The
                // remap reload owns the skeleton/rows; still finish page setup.
                if (ViewModel.Item.SeriesId == episodesParentId
                    && ViewModel.ParentPlaybackRevision == episodesParentRevision)
                {
                    EpisodesLoadingSkeleton.Visibility = Visibility.Collapsed;
                    if (!episodesLoaded)
                    {
                        if (!_isEmbeddedSeason)
                        {
                            ShowSeasonEpisodesFatalError(ViewModel.Item);
                            return;
                        }
                    }
                    EpisodesLoadError.Visibility = Visibility.Collapsed;
                    EpisodesPanel.Visibility = Visibility.Visible;
                }
            }

            if (ViewModel.Item?.Type.Equals("ebook", StringComparison.OrdinalIgnoreCase) == true)
                _ = LoadEbookProgressAsync(ViewModel.Item);

            // Rating is inlined on the item detail response via `user_rating`
            // (server commit 4172a16). Only fire the dedicated /ratings/{id}
            // endpoint if the server didn't populate it — keeps older servers
            // working while avoiding an extra round trip on current ones.
            if (ViewModel.Item?.UserRating == null && ViewModel.UserRating == null)
            {
                _ = ViewModel.LoadRatingCommand.ExecuteAsync(null);
            }

            // Current WebUI shows "More Like This" only on movie and series pages.
            if (ViewModel.Item?.Type is "movie" or "series" || _seriesScreen != null && ViewModel.Item?.Type == "episode")
            {
                if (!ViewModel.HasLoadedSeriesRecommendations)
                {
                    SimilarSection.Visibility = Visibility.Visible;
                    SimilarLoadingSkeleton.Visibility = Visibility.Visible;
                    SimilarLoadError.Visibility = Visibility.Collapsed;
                    SimilarPanel.Visibility = Visibility.Collapsed;
                    _ = LoadSimilarItemsAsync();
                }
                if (ViewModel.Item?.Type == "episode" && !ownsCollectionsAtLoad) _ = ViewModel.RefreshItemCollectionsAsync();
            }

            // Load sibling episodes if this is an episode (non-blocking)
            if (_seriesScreen == null && ViewModel.Item?.Type == "episode")
            {
                SiblingEpisodesSection.Visibility = Visibility.Visible;
                SiblingEpisodesLoadingSkeleton.Visibility = Visibility.Visible;
                SiblingEpisodesLoadError.Visibility = Visibility.Collapsed;
                SiblingEpisodesScrollViewer.Visibility = Visibility.Collapsed;
                _ = LoadSiblingEpisodesAsync();
            }

            if (ViewModel.IsSeries)
            {
                SeasonsSection.Visibility = _seriesScreen == null ? Visibility.Visible : Visibility.Collapsed;
                SeasonsLoadingSkeleton.Visibility = SeasonsSection.Visibility;
                SeasonsLoadError.Visibility = Visibility.Collapsed;
                SeasonsScrollViewer.Visibility = Visibility.Collapsed;
                var seriesVisit = _seriesScreen;
                if (seriesVisit is { Loaded: false })
                {
                    seriesVisit.Loading = true;
                    RenderSeriesNavigation();
                }

                if (seriesSwitch != null && seriesVisit is { Seasons.Count: > 0 })
                    ViewModel.AdoptSeriesSeasons(seriesVisit.Seasons);
                else await ViewModel.LoadSeasonsCommand.ExecuteAsync(null);

                if (_currentContentId != contentId || ViewModel.Item?.ContentId != contentId)
                    return;
                if (navigationToken.IsCancellationRequested)
                    return;
                if (seriesVisit != null) seriesVisit.Loading = false;

                SeasonsLoadError.Visibility = Visibility.Collapsed;
                UpdateSeriesCountsFromLoadedSeasons();
                if (_seriesScreen != null) RenderEpisodeOrderSummary();
                SizeTvViewport();

                // Paint the season result as soon as that request completes.
                // Continue-watching lookup is independent and can take several
                // seconds; awaiting it first left a visibly blank section.
                if (_seriesScreen != null) await LoadSeriesNavigationAsync(reload: false);
                else await UpdateSeriesLayoutAsync(contentId, navigationToken, reloadEpisodes: true);
                if (!IsActiveDetail(contentId, navigationToken)) return;

                await ApplySeriesActionAsync();
                VersionDropdownButton.Visibility = Visibility.Collapsed;
                VersionSeparator.Visibility = Visibility.Collapsed;
                AudioTracksButton.Visibility = Visibility.Collapsed;
                SubtitlesPopoverButton.Visibility = Visibility.Collapsed;
            }
            else if (ViewModel.Item?.Type == "season")
            {
                // A season is a collection, not a playable catalog leaf. The
                // current WebUI targets its first episode and labels the action
                // "Play First Episode". Never request /watch/{season-id}.
                // A remap reload may still own an empty grid and its skeleton.
                if (!_isEmbeddedSeason && !ViewModel.IsEpisodesLoading) BuildEpisodeRows();
                ApplySeasonAction();
                VersionDropdownButton.Visibility = Visibility.Collapsed;
                VersionSeparator.Visibility = Visibility.Collapsed;
                AudioTracksButton.Visibility = Visibility.Collapsed;
                SubtitlesPopoverButton.Visibility = Visibility.Collapsed;
            }
            else if (!IsReaderItem(ViewModel.Item))
            {
                // For movies/episodes, load watch detail directly
                if (!string.Equals(_playableContentId, contentId, StringComparison.Ordinal))
                {
                    _playableContentId = contentId;
                    _ = LoadWatchDetailAsync(contentId);
                }
            }
            if (_seriesScreen != null && ViewModel.Item?.Type == "episode")
                await LoadSeriesNavigationAsync(reload: false);
        }
    }

    /// <summary>
    /// Builds the Series › Season › Episode breadcrumb for an episode page.
    /// Mirrors webui DetailBreadcrumb in ItemDetail/EpisodeContent.tsx.
    /// Series link is available immediately (from item.series_id); the season link
    /// is resolved async by fetching the series' seasons and matching season_number.
    /// </summary>
    private void BuildEpisodeBreadcrumb(MediaItemDetail item)
    {
        if (string.IsNullOrEmpty(item.SeriesId) || string.IsNullOrEmpty(item.SeriesTitle))
            return;

        var seriesTitle = item.SeriesTitle;
        var seriesId = item.SeriesId;
        var seasonNum = item.SeasonNumber;
        var episodeNum = item.EpisodeNumber;

        // 1. Series link (always clickable)
        BreadcrumbPanel.Children.Add(MakeBreadcrumbLink(seriesTitle, seriesId!));

        // 2. Season separator + link (season content_id resolved async)
        if (seasonNum.HasValue)
        {
            BreadcrumbPanel.Children.Add(MakeBreadcrumbSeparator());

            string SeasonLabel() => seasonNum.Value == 0 ? SiloPlayer.Core.Localization.AppStrings.Get("web.detail.seasons.specials") : SiloPlayer.Core.Localization.AppStrings.Get("web.detail.seasons.numbered", new Dictionary<string, object?> { ["season"] = seasonNum.Value });
            var seasonLabel = SeasonLabel();
            var seasonLink = MakeBreadcrumbLink(seasonLabel, contentId: null);
            SiloPlayer.Controls.MediaItemCardActions.BindText((TextBlock)seasonLink.Content, "Text", element => element.Text = SeasonLabel());
            seasonLink.IsEnabled = false; // enabled once we resolve content_id
            BreadcrumbPanel.Children.Add(seasonLink);

            _ = ResolveSeasonLinkAsync(seasonLink, seriesId!, seasonNum.Value);
        }

        // 3. Episode (terminal, not clickable)
        if (episodeNum.HasValue)
        {
            BreadcrumbPanel.Children.Add(MakeBreadcrumbSeparator());
            _episodeBreadcrumb = new TextBlock
            {
                FontSize = 13,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = (SolidColorBrush)Application.Current.Resources["PrimaryTextBrush"],
            };
            BreadcrumbPanel.Children.Add(SiloPlayer.Controls.MediaItemCardActions.BindText(
                _episodeBreadcrumb, "Text", element => element.Text = EpisodeBreadcrumbLabel(item, episodeNum.Value)));
        }

        BreadcrumbPanel.Visibility = Visibility.Visible;
    }

    private LibraryPage.FieldFilter? _studioKickerFilter;

    // The official link is text-foreground/85 and hover:text-foreground.
    private void StudioKickerLink_PointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e) => StudioKickerLink.Opacity = 1;

    private void StudioKickerLink_PointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e) => StudioKickerLink.Opacity = 0.85;

    /// <summary>The library's own filtered browse when the page came from a library, else a catalog query across the libraries headed by the value.</summary>
    private void StudioKickerLink_Click(object sender, RoutedEventArgs e)
    {
        if (_studioKickerFilter is not { } filter) return;
        var navigation = App.Services.GetRequiredService<NavigationService>();
        var library = ViewModel.LibraryId is { } libraryId ? (App.MainWindowInstance as MainWindow)?.FindLibrary(libraryId) : null;
        if (library != null)
            navigation.Navigate<LibraryPage>(new LibraryPage.NavigationArgs(library, InitialTab: "Library", InitialFilter: filter));
        else
            navigation.Navigate<CatalogPage>(new CatalogNavigation(Title: filter.Value, Scope: filter.MediaType, FilterField: filter.Field, FilterValue: filter.Value));
    }

    private HyperlinkButton MakeBreadcrumbLink(string label, string? contentId)
    {
        var btn = new HyperlinkButton
        {
            Content = new TextBlock
            {
                Text = label,
                FontSize = 13,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1,
            },
            Padding = new Thickness(0, 2, 0, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Tag = contentId,
        };
        if (!string.IsNullOrEmpty(contentId))
        {
            btn.Click += (_, _) =>
            {
                var nav = App.Services.GetRequiredService<NavigationService>();
                nav.Navigate<ItemDetailPage>(MediaNavigationContext.Detail(contentId, ViewModel.LibraryId));
            };
        }
        return btn;
    }

    private TextBlock MakeBreadcrumbSeparator()
    {
        return new TextBlock
        {
            Text = " \u203A ",
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (SolidColorBrush)Application.Current.Resources["TertiaryTextBrush"],
        };
    }

    /// <summary>
    /// Fetches the season list for the series and flips the season breadcrumb
    /// link to navigate to the matching season's content_id.
    /// </summary>
    private async Task ResolveSeasonLinkAsync(HyperlinkButton seasonLink, string seriesId, int seasonNumber)
    {
        try
        {
            var catalogApi = App.Services.GetRequiredService<CatalogApi>();
            var resp = await catalogApi.GetSeasonsAsync(seriesId, ViewModel.LibraryId);
            var season = resp?.Seasons?.FirstOrDefault(s => s.SeasonNumber == seasonNumber);
            if (season == null || string.IsNullOrEmpty(season.ContentId)) return;

            var seasonContentId = season.ContentId;
            seasonLink.Click += (_, _) =>
            {
                var nav = App.Services.GetRequiredService<NavigationService>();
                nav.Navigate<ItemDetailPage>(MediaNavigationContext.Detail(seasonContentId, ViewModel.LibraryId));
            };
            seasonLink.IsEnabled = true;
        }
        catch
        {
            // Season link will just stay disabled — non-critical
        }
    }

    private void BuildSeasonBreadcrumb(MediaItemDetail item, string seasonLabel)
    {
        var state = (item.SeriesId, item.SeriesTitle, seasonLabel);
        if (BreadcrumbPanel.Children.Count > 0 && Equals(BreadcrumbPanel.Tag, state)) return;
        BreadcrumbPanel.Tag = state;
        BreadcrumbPanel.Children.Clear();
        if (!string.IsNullOrWhiteSpace(item.SeriesId) && !string.IsNullOrWhiteSpace(item.SeriesTitle))
        {
            BreadcrumbPanel.Children.Add(MakeBreadcrumbLink(item.SeriesTitle!, item.SeriesId));
            BreadcrumbPanel.Children.Add(MakeBreadcrumbSeparator());
        }
        BreadcrumbPanel.Children.Add(new TextBlock
        {
            Text = seasonLabel,
            FontSize = 13,
            Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
            VerticalAlignment = VerticalAlignment.Center,
        });
        SiloPlayer.Controls.MediaItemCardActions.BindText((TextBlock)BreadcrumbPanel.Children[^1], "Text", element => element.Text = SeasonLabel(item));
        BreadcrumbPanel.Visibility = Visibility.Visible;
    }

    private static string SeasonLabel(MediaItemDetail item) => item.IsSpecials == true || item.SeasonNumber == 0
        ? SiloPlayer.Core.Localization.AppStrings.Get("web.detail.seasons.specials") : string.IsNullOrWhiteSpace(item.Title)
            ? SiloPlayer.Core.Localization.AppStrings.Get("web.detail.seasons.numbered", new Dictionary<string, object?> { ["season"] = item.SeasonNumber ?? 0 }) : item.Title;

    private void UICustomization_Changed(object? sender, EventArgs e)
        => DispatcherQueue.TryEnqueue(() => UpdateResponsiveLayout(ActualWidth));

    private async Task<bool> EnrichEpisodeWithSeriesDataAsync(string seriesId, CancellationToken ct)
    {
        try
        {
            var catalogApi = App.Services.GetRequiredService<CatalogApi>();
            var series = await catalogApi.GetItemDetailAsync(seriesId, ViewModel.LibraryId, ct);
            if (series == null) return false;

            var episode = ViewModel.Item!;
            var changed = false;

            // Fill in missing episode data from series
            if (string.IsNullOrEmpty(episode.BackdropUrl) && !string.IsNullOrEmpty(series.BackdropUrl))
            {
                episode.BackdropUrl = series.BackdropUrl;
                changed = true;
            }
            if (string.IsNullOrEmpty(episode.PosterUrl) && !string.IsNullOrEmpty(series.PosterUrl))
            {
                episode.PosterUrl = series.PosterUrl;
                changed = true;
            }
            if ((episode.Cast == null || episode.Cast.Count == 0) && series.Cast?.Count > 0)
            {
                episode.Cast = series.Cast;
                changed = true;
            }
            if ((episode.Crew == null || episode.Crew.Count == 0) && series.Crew?.Count > 0)
            {
                episode.Crew = series.Crew;
                changed = true;
            }
            if ((episode.Studios?.Count ?? 0) == 0 && (series.Studios?.Count ?? 0) > 0)
            {
                episode.Studios = series.Studios!;
                changed = true;
            }
            if ((episode.Networks?.Count ?? 0) == 0 && (series.Networks?.Count ?? 0) > 0)
            {
                episode.Networks = series.Networks!;
                changed = true;
            }
            if ((episode.Countries?.Count ?? 0) == 0 && (series.Countries?.Count ?? 0) > 0)
            {
                episode.Countries = series.Countries!;
                changed = true;
            }
            if ((episode.Genres?.Count ?? 0) == 0 && (series.Genres?.Count ?? 0) > 0)
            {
                episode.Genres = series.Genres!;
                changed = true;
            }
            if (string.IsNullOrEmpty(episode.ContentRating) && !string.IsNullOrEmpty(series.ContentRating))
            {
                episode.ContentRating = series.ContentRating;
                changed = true;
            }
            return changed;
        }
        catch
        {
            // Non-critical — episode still shows with its own data
            return false;
        }
    }

    private async Task EnrichEpisodeAndRefreshAsync(
        string contentId,
        string seriesId,
        CancellationToken ct)
    {
        var enriched = await EnrichEpisodeWithSeriesDataAsync(seriesId, ct);
        if (!enriched || ct.IsCancellationRequested ||
            !string.Equals(_currentContentId, contentId, StringComparison.Ordinal) ||
            !string.Equals(ViewModel.Item?.ContentId, contentId, StringComparison.Ordinal))
            return;

        // Older servers can omit inherited artwork/cast/crew from the episode
        // response. Current servers normally need no visible second paint.
        UpdateUI();
    }

    private void UpdateUI()
    {
        var item = ViewModel.Item;
        if (item == null) return;

        UpdateMetadataBadgeTheme();

        UpdateBackdropHeight();

        PrimaryPlayButton.IsEnabled = true;
        SplitPlayButton.Opacity = 1;
        WatchedButton.Visibility = Visibility.Visible;
        FavoriteButton.Visibility = Visibility.Visible;
        StarRatingContainer.Visibility = Visibility.Visible;
        MoreButton.Visibility = Visibility.Visible;
        AddCollectionButton.Visibility = Visibility.Collapsed;
        ListenFromStartButton.Visibility = Visibility.Collapsed;
        BookDownloadButton.Visibility = Visibility.Collapsed;
        BookAuthorLine.Visibility = Visibility.Collapsed;
        BookNarratorLine.Visibility = Visibility.Collapsed;
        BookProgressSummaryText.Visibility = Visibility.Collapsed;
        VersionDropdownButton.Visibility = Visibility.Collapsed;
        EditionButton.Visibility = Visibility.Collapsed;
        AudioTracksButton.Visibility = Visibility.Collapsed;
        SubtitlesPopoverButton.Visibility = Visibility.Collapsed;
        _playProgressFraction = 0;
        PlayProgressBar.Width = 0;
        HeroPosterContainer.Width = 170;
        HeroPosterContainer.Height = 255;
        SiloPlayer.Controls.MediaItemCardActions.BindText(MediaLocationsTitle, "Text", element => element.Text = item.Type.Equals("ebook", StringComparison.OrdinalIgnoreCase) ? SiloPlayer.Core.Localization.AppStrings.Get("web.detail.sections.files", fallback: "Files") : SiloPlayer.Core.Localization.AppStrings.Get("web.detail.sections.mediaLocations", fallback: "Media locations"));

        // Reset breadcrumb visibility by default; episode case repopulates it
        BreadcrumbPanel.Children.Clear();
        _episodeBreadcrumb = null;
        BreadcrumbPanel.Visibility = Visibility.Collapsed;
        EpisodeContextText.Visibility = Visibility.Collapsed;
        HeroContextText.Visibility = Visibility.Collapsed;
        SeasonCountBadge.Visibility = Visibility.Collapsed;
        EpisodeCountBadge.Visibility = Visibility.Collapsed;

        // Star rating widget is hidden on season pages (webui parity — the
        // test suite explicitly asserts this; users rate individual movies
        // and series, not seasons).
        StarRatingContainer.Visibility = item.Type is "season" or "episode"
            ? Visibility.Collapsed
            : Visibility.Visible;
        if (item.Type is "season" or "episode")
        {
            // SeasonContent exposes watched + curator actions, but not the
            // series/movie favorite action in the current WebUI.
            FavoriteButton.Visibility = Visibility.Collapsed;
        }

        if (item.Type is "movie" or "series" or "audiobook" or "ebook" or "manga")
        {
            SiloPlayer.Controls.MediaItemCardActions.BindText(HeroContextText, "Text", element => element.Text = SiloPlayer.Core.Localization.AppStrings.Uppercase(item.Type switch
            {
                "movie" => SiloPlayer.Core.Localization.AppStrings.Get("web.detail.hero.typeMovie", fallback: "Movie"),
                "series" => SiloPlayer.Core.Localization.AppStrings.Get("web.detail.hero.typeSeries", fallback: "Series"),
                "audiobook" => SiloPlayer.Core.Localization.AppStrings.Get("web.detail.hero.typeAudiobook", fallback: "Audiobook"),
                "ebook" => SiloPlayer.Core.Localization.AppStrings.Get("web.detail.hero.typeEbook", fallback: "Ebook"),
                "manga" => SiloPlayer.Core.Localization.AppStrings.Get("web.detail.hero.typeManga", fallback: "Manga"),
                _ => "",
            }));
            HeroContextText.Visibility = Visibility.Visible;
        }

        // ─── Hero poster / logo / kicker (webui DetailHero parity) ───

        _imageCts?.Cancel();
        _imageCts?.Dispose();
        _imageCts = new CancellationTokenSource();
        var imageToken = _imageCts.Token;

        // Portrait poster column. Only show for non-episode items — episodes
        // inherit the series backdrop and don't have a dedicated portrait.
        HeroPosterImage.Source = null;
        HeroPosterFallback.Text = _isEmbeddedSeason ? SeriesSeasonTitle(item.SeasonNumber, item.IsSpecials == true) : DisplayTitle(item);
        HeroPosterFallback.Visibility = item.Type is "series" or "season" ? Visibility.Visible : Visibility.Collapsed;
        if (_seriesScreen == null && item.Type != "episode" && !string.IsNullOrEmpty(item.PosterUrl))
        {
            _ = LoadHeroPosterAsync(item.PosterUrl, imageToken);
            HeroPosterContainer.Visibility = Visibility.Visible;
        }
        else
        {
            HeroPosterContainer.Visibility = _isEmbeddedSeason ? Visibility.Visible : Visibility.Collapsed;
            HeroPosterImage.Source = null;
        }

        HeroLogoImage.Source = null;
        HeroLogoImage.Visibility = Visibility.Collapsed;
        var useTitleArt = !_isEmbeddedSeason && !(_seriesScreen != null && item.Type == "episode");
        TitleArtPending.Visibility = !useTitleArt || string.IsNullOrWhiteSpace(item.LogoUrl) ? Visibility.Collapsed : Visibility.Visible;
        TitleText.Visibility = !useTitleArt || string.IsNullOrWhiteSpace(item.LogoUrl) ? Visibility.Visible : Visibility.Collapsed;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(TitleArtPending, DisplayTitle(item));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(HeroLogoImage, DisplayTitle(item));
        if (useTitleArt) _ = LoadTitleArtPreferenceAsync(item, imageToken);

        // Studio/network kicker — uppercase line above the title. Networks
        // win for series, studios for movies. First one only.
        // MovieContent passes its first studio to DetailHero while
        // SeriesContent passes its first network. Do not cross-fallback here:
        // doing so can expose a different label from the current WebUI when a
        // server response happens to contain both collections.
        string? kicker = item.Type switch
        {
            "movie" when item.Studios is { Count: > 0 } => item.Studios[0],
            "series" when item.Networks is { Count: > 0 } => item.Networks[0],
            "ebook" when !string.IsNullOrWhiteSpace(item.Ebook?.Publisher) => item.Ebook.Publisher,
            "ebook" when item.Studios is { Count: > 0 } => item.Studios[0],
            _ => null,
        };
        // The studio of a movie and the network of a series lead to their titles; an ebook's publisher is plain text.
        var kickerField = item.Type switch { "movie" => "studio", "series" => "network", _ => null };
        var kickerLinked = !string.IsNullOrEmpty(kicker) && kickerField != null;
        _studioKickerFilter = kickerLinked ? new LibraryPage.FieldFilter(kickerField!, kicker!, item.Type) : null;
        StudioKickerLink.Visibility = kickerLinked ? Visibility.Visible : Visibility.Collapsed;
        StudioKickerLink.Opacity = 0.85;
        if (!string.IsNullOrEmpty(kicker))
        {
            StudioKickerText.Text = kicker.ToUpperInvariant();
            StudioKickerLinkText.Text = kicker.ToUpperInvariant();
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(StudioKickerLink, kicker);
            StudioKickerText.Visibility = kickerLinked ? Visibility.Collapsed : Visibility.Visible;
        }
        else
        {
            StudioKickerText.Visibility = Visibility.Collapsed;
        }

        HeroContextText.Text = HeroContextText.Text.ToUpperInvariant();
        var hasType = HeroContextText.Visibility == Visibility.Visible;
        var hasStudio = StudioKickerText.Visibility == Visibility.Visible || kickerLinked;
        HeroEyebrow.Visibility = hasType || hasStudio ? Visibility.Visible : Visibility.Collapsed;
        HeroEyebrowDot.Visibility = hasType && hasStudio ? Visibility.Visible : Visibility.Collapsed;

        // Episode context: show series title and S##E## above/below episode title
        if (item.Type == "episode")
        {
            // Clickable breadcrumb: Series › Season N › Episode M
            // The season link navigates by season content_id (resolved async below).
            if (_seriesScreen != null) RenderSeriesEpisodeHero(item);
            else BuildEpisodeBreadcrumb(item);

            // Hide the plain tagline — breadcrumb replaces it
            TaglineText.Visibility = Visibility.Collapsed;

            if (item.SeasonNumber.HasValue && item.EpisodeNumber.HasValue)
            {
                EpisodeContextText.Text = DateTimeDisplay.EpisodeAirDate(item.EpisodeLabels, item.AirDate)
                    ?? $"S{item.SeasonNumber} \u00B7 E{item.EpisodeNumber}";
                EpisodeContextText.Visibility = Visibility.Collapsed;
            }
            YearText.Text = FormatDetailDate(item.AirDate);

            if (_seriesScreen == null) TitleText.Text = DisplayTitle(item);
        }
        else if (item.Type == "season")
        {
            var seasonLabel = _isEmbeddedSeason ? SeriesSeasonTitle(item.SeasonNumber, item.IsSpecials == true) : SeasonLabel(item);
            TitleText.Text = _isEmbeddedSeason || string.IsNullOrWhiteSpace(item.SeriesTitle)
                ? seasonLabel
                : item.SeriesTitle;
            var seasonIndicator = item.IsSpecials == true || item.SeasonNumber == 0 ? "Specials" : $"Season {item.SeasonNumber ?? 0}";
            TaglineText.Text = seasonLabel != seasonIndicator ? seasonLabel : "";
            TaglineText.Visibility = _isEmbeddedSeason || string.IsNullOrEmpty(TaglineText.Text) ? Visibility.Collapsed : Visibility.Visible;
            SeasonCountText.Text = seasonIndicator.ToUpperInvariant();
            SeasonCountBadge.Opacity = 1;
            SeasonCountBadge.Visibility = _isEmbeddedSeason ? Visibility.Collapsed : Visibility.Visible;
            YearText.Text = !string.IsNullOrWhiteSpace(item.AirDate) && item.AirDate.Length >= 4
                ? item.AirDate[..4]
                : item.Year > 0 ? item.Year.ToString() : "";
            if (!_isEmbeddedSeason) BuildSeasonBreadcrumb(item, seasonLabel);
        }
        else if (item.Type == "series")
        {
            TitleText.Text = item.Title;
            TaglineText.Text = item.Tagline ?? "";
            TaglineText.Visibility = string.IsNullOrEmpty(item.Tagline)
                ? Visibility.Collapsed : Visibility.Visible;

            var firstYear = AirDateYear(item.FirstAirDate);
            var lastYear = AirDateYear(item.LastAirDate);
            YearText.Text = firstYear != null
                ? lastYear != null && !string.Equals(firstYear, lastYear, StringComparison.Ordinal)
                    ? $"{firstYear}–{lastYear}"
                    : firstYear
                : item.Year > 0 ? item.Year.ToString() : "";
        }
        else
        {
            TitleText.Text = item.Title;
            TaglineText.Text = item.Tagline ?? "";
            TaglineText.Visibility = string.IsNullOrEmpty(item.Tagline)
                ? Visibility.Collapsed : Visibility.Visible;

            YearText.Text = item.Year > 0 ? item.Year.ToString() : "";
        }
        // The shared WebUI metadata-badge class applies text-transform:
        // uppercase to every media type, including an episode's formatted
        // air date.
        YearText.Text = YearText.Text.ToUpperInvariant();
        YearBadge.Visibility = string.IsNullOrWhiteSpace(YearText.Text)
            ? Visibility.Collapsed
            : Visibility.Visible;

        // F7: set dynamic window title to the item's name
        if (!_isEmbeddedSeason && App.MainWindowInstance is MainWindow mw)
            mw.SetDynamicTitle(DisplayTitle(item));

        // Content rating in pill badge
        if (!string.IsNullOrEmpty(item.ContentRating) && item.Type is not ("episode" or "season"))
        {
            ContentRatingText.Text = item.ContentRating.ToUpperInvariant();
            ContentRatingBadge.Visibility = Visibility.Visible;
            MetaDot1.Visibility = Visibility.Collapsed;
        }
        else
        {
            ContentRatingBadge.Visibility = Visibility.Collapsed;
            MetaDot1.Visibility = Visibility.Collapsed;
        }

        RuntimeText.Text = ViewModel.RuntimeDisplay.ToUpperInvariant();
        if (item.Type == "series")
        {
            // SeriesContent renders season and episode counts as two separate
            // MetadataBadges; it does not add a third combined runtime pill.
            RuntimeText.Text = "";
        }
        if (item.Type == "season")
        {
            var count = item.EpisodeCount ?? ViewModel.Episodes.Count;
            SiloPlayer.Controls.MediaItemCardActions.BindText(RuntimeText, "Text", element => element.Text = SiloPlayer.Core.Localization.AppStrings.Uppercase(SiloPlayer.Core.Localization.AppStrings.Get("web.detail.badges.episodes", new Dictionary<string, object?> { ["count_text"] = (count).ToString("N0", SiloPlayer.Core.Localization.AppStrings.FormatCulture),  ["count"] = count })));
        }
        MetaDot2.Visibility = Visibility.Collapsed;

        RuntimeBadge.Visibility = string.IsNullOrWhiteSpace(RuntimeText.Text)
            ? Visibility.Collapsed
            : Visibility.Visible;
        if (item.Type == "series")
        {
            ShowSeasonCount(item);
            if (item.EpisodeCount is > 0)
            {
                SiloPlayer.Controls.MediaItemCardActions.BindText(EpisodeCountText, "Text", element => element.Text = SiloPlayer.Core.Localization.AppStrings.Uppercase(SiloPlayer.Core.Localization.AppStrings.Get("web.detail.badges.episodes", new Dictionary<string, object?> { ["count_text"] = (item.EpisodeCount.Value).ToString("N0", SiloPlayer.Core.Localization.AppStrings.FormatCulture),  ["count"] = item.EpisodeCount })));
                EpisodeCountBadge.Visibility = Visibility.Visible;
            }
            RuntimeBadge.Visibility = Visibility.Collapsed;
        }
        if (item.Type == "season")
            RuntimeBadge.Visibility = Visibility.Visible;
        ArrangeMetadataBadges(item.Type);
        MetaDot1.Visibility = Visibility.Collapsed;
        MetaDot2.Visibility = Visibility.Collapsed;

        RenderOverview();
        ConfigureOverviewIfNeeded();
        TaglineTranslationLabel.Visibility = (item.Type is "movie" or "series") && TaglineText.Visibility == Visibility.Visible && !string.IsNullOrWhiteSpace(item.Tagline) && MachineTranslationPresentation.HasField(item.MachineTranslatedFields, "tagline")
            ? Visibility.Visible : Visibility.Collapsed;
        ApplyEpisodeSpoilers();
        _ = EnsureEpisodeSpoilersAsync();
        if (string.IsNullOrWhiteSpace(ViewModel.OverviewSource?.PendingTranslationLanguage))
            TranslateOverviewButton.Visibility = Visibility.Collapsed;

        // Current WebUI renders movie/series genres inline in HeroCrewLine,
        // not as a second row of pills beneath it.
        GenresBadgesPanel.Children.Clear();
        GenresBadgesPanel.Visibility = Visibility.Collapsed;

        UpdateScoresRow(item);
        UpdateWatchedButton();
        UpdateFavoriteButton();
        UpdateStarRating();
        // Set initial play button text from catalog item user data (before watch detail loads)
        UpdatePlayButtonFromItemData(item);

        // Set initial quality badges from catalog item user data (before watch detail loads)
        UpdateQualityBadgesFromItemData(item);

        // Show Match + Refresh metadata buttons for admin users
        var authService = App.Services.GetRequiredService<AuthService>();
        var canCurateMetadata = AuthorizationPolicy.CanCurateMetadata(authService);
        // Current WebUI keeps metadata tools inside the More menu.
        BuildMediaLocationsSection(canCurateMetadata, item.Versions);

        // Load backdrop
        if (_seriesScreen != null)
        {
            if (item.Type != "episode") LoadSeriesHeroBackdrop(item, imageToken);
        }
        else if (!_isEmbeddedSeason) _ = LoadBackdropAsync(item, imageToken);

        BuildTrailers(item.Videos ?? []);
        BuildExtras(item.Extras ?? []);

        // Build cast
        BuildCast(item.Cast ?? new());

        // Build crew (directors + writers)
        BuildCrew(item.Crew ?? new());
        if (_seriesScreen?.Series is { } series && item.Type == "episode") RenderSeriesSections(series);
        else RestoreSeriesSections();

        // Hero crew line: "Directed by X · Written by Y"
        BuildHeroCrewLine(item);

        // Studios
        if (item.Studios?.Count > 0)
        {
            SiloPlayer.Controls.MediaItemCardActions.BindText(StudiosText, "Text", element => element.Text = SiloPlayer.Core.Localization.AppStrings.Get("web.item.editMetadata.studios") + ":  " + string.Join(", ", item.Studios));
            StudiosText.Visibility = Visibility.Visible;
        }
        else
        {
            StudiosText.Visibility = Visibility.Collapsed;
        }

        // Networks (series only)
        if (item.Networks?.Count > 0)
        {
            SiloPlayer.Controls.MediaItemCardActions.BindText(NetworksText, "Text", element => element.Text = SiloPlayer.Core.Localization.AppStrings.Get("web.item.editMetadata.networks") + ":  " + string.Join(", ", item.Networks));
            NetworksText.Visibility = Visibility.Visible;
        }
        else
        {
            NetworksText.Visibility = Visibility.Collapsed;
        }

        // Countries
        if (item.Countries?.Count > 0)
        {
            SiloPlayer.Controls.MediaItemCardActions.BindText(CountriesText, "Text", element => element.Text = SiloPlayer.Core.Localization.AppStrings.Get("web.item.editMetadata.countries") + ":  " + string.Join(", ", item.Countries));
            CountriesText.Visibility = Visibility.Visible;
        }
        else
        {
            CountriesText.Visibility = Visibility.Collapsed;
        }

        ArrangeCurrentWebUiContentOrder(item.Type);

        // Episode series enrichment can complete after /watch and repaint this
        // page. Reapply the watch-derived controls and complete version data so
        // that repaint cannot hide Audio, Subtitles, Version, or media paths.
        if (_watchDetail != null &&
            string.Equals(_watchDetail.ContentId, _playableContentId, StringComparison.Ordinal))
        {
            UpdatePlayButton();
            UpdateQualityBadges();
            BuildMediaLocationsSection(canCurateMetadata, _watchDetail.Versions);
        }
        // Only publish the file Play settled on, never the temporary catalog pick.
        SyncTitleRecap();
        BuildMoreFlyout();

        // Book surfaces deliberately diverge from the generic movie/episode
        // watch controls. Apply them last so a companion /watch response cannot
        // reintroduce video-quality badges or hide the listening actions.
        ConfigureBookDetail(item);
        ApplySeasonAction();
        _ = ApplySeriesActionAsync();
        UpdateResponsiveLayout(ActualWidth);
    }

    private void ArrangeMetadataBadges(string itemType)
    {
        // EpisodeContent renders duration before air date. Other detail types
        // use the WebUI MetadataBadges order already represented by the XAML.
        MetaPanel.Children.Remove(YearBadge);
        MetaPanel.Children.Remove(RuntimeBadge);
        if (itemType.Equals("episode", StringComparison.OrdinalIgnoreCase))
        {
            MetaPanel.Children.Insert(0, RuntimeBadge);
            MetaPanel.Children.Insert(1, YearBadge);
        }
        else
        {
            MetaPanel.Children.Insert(0, YearBadge);
            MetaPanel.Children.Insert(4, RuntimeBadge);
        }
    }

    private void ArrangeCurrentWebUiContentOrder(string itemType)
    {
        // Data can finish before Loaded, when FrameworkElement.Parent is still
        // null. The named content stack is stable and lets us establish the
        // WebUI section order deterministically on both cold and cached loads.
        var parent = DetailContentPanel;

        FrameworkElement[] movable =
        [
            MediaLocationsSection,
            SeasonsSection,
            EpisodesSection,
            TrailersSection,
            ExtrasSection,
            SiblingEpisodesSection,
            CastSection,
            CrewSection,
            BoxSetSection,
            AlsoInSection,
            SimilarSection,
            SubtitlesSection,
            StudiosText,
            NetworksText,
            CountriesText,
            BookRelatedSection,
            AudiobookChaptersSection,
            MangaChaptersSection,
        ];
        foreach (var element in movable)
        {
            parent.Children.Remove(element);
            // The audiobook book page hosts chapters and rails in its body.
            AudiobookBodyPanel.Children.Remove(element);
            element.Margin = new Thickness(0);
        }

        // These legacy detail rows are not standalone sections in the current
        // WebUI. Studio/network context and subtitle actions live in the hero.
        StudiosText.Visibility = Visibility.Collapsed;
        NetworksText.Visibility = Visibility.Collapsed;
        CountriesText.Visibility = Visibility.Collapsed;
        SubtitlesSection.Visibility = Visibility.Collapsed;

        IEnumerable<FrameworkElement> ordered = itemType switch
        {
            "movie" =>
            [
                MediaLocationsSection, ExtrasSection, TrailersSection,
                CastSection, CrewSection, BoxSetSection, AlsoInSection, SimilarSection,
            ],
            "series" =>
            [
                SeasonsSection, EpisodesSection, ExtrasSection, TrailersSection,
                CastSection, CrewSection, AlsoInSection, SimilarSection,
            ],
            "episode" =>
            [
                MediaLocationsSection, SiblingEpisodesSection,
                CastSection, CrewSection,
            ],
            // ApplyAudiobookLayout moves Chapters, then the rails, into the
            // book page body (AudiobookContent.tsx order).
            "audiobook" =>
            [
                AudiobookChaptersSection, BookRelatedSection,
            ],
            "ebook" =>
            [
                BookRelatedSection, MediaLocationsSection,
            ],
            "manga" =>
            [
                MangaChaptersSection,
            ],
            _ =>
            [
                EpisodesSection, CastSection, CrewSection,
            ],
        };

        if (itemType is not ("movie" or "episode" or "ebook"))
            MediaLocationsSection.Visibility = Visibility.Collapsed;
        if (itemType is not ("movie" or "series") && !(_seriesScreen != null && itemType == "episode"))
        {
            TrailersSection.Visibility = Visibility.Collapsed;
            ExtrasSection.Visibility = Visibility.Collapsed;
            SimilarSection.Visibility = Visibility.Collapsed;
        }

        var orderedElements = ordered.ToList();
        foreach (var element in orderedElements)
        {
            // DetailContentPanel.Spacing already mirrors the WebUI's
            // space-y-12 / sm:space-y-14 rhythm. Do not add a second margin.
            if (_tvNavigationItems?.Children.Contains(element) != true)
                parent.Children.Add(element);
        }
        foreach (var element in movable.Except(orderedElements))
            if (_tvNavigationItems?.Children.Contains(element) != true)
                parent.Children.Add(element);
    }

    private void ConfigureBookDetail(MediaItemDetail item)
    {
        _readerTargetContentId = null;
        _readerTargetFileId = null;
        BookRelatedSection.Visibility = Visibility.Collapsed;
        AudiobookChaptersSection.Visibility = Visibility.Collapsed;
        MangaChaptersSection.Visibility = Visibility.Collapsed;

        // AudiobookContent.tsx and EbookContent.tsx are their own page layout, not DetailHero.
        var audiobook = item.Type.Equals("audiobook", StringComparison.OrdinalIgnoreCase);
        var ebook = item.Type.Equals("ebook", StringComparison.OrdinalIgnoreCase);
        ApplyAudiobookLayout(audiobook || ebook, ebook);
        if (audiobook)
        {
            ConfigureAudiobookDetail(item);
            return;
        }

        if (ebook)
        {
            ConfigureEbookDetail(item);
            return;
        }

        if (item.Type.Equals("manga", StringComparison.OrdinalIgnoreCase))
        {
            WatchedButton.Visibility = Visibility.Collapsed;
            FavoriteButton.Visibility = Visibility.Collapsed;
            StarRatingContainer.Visibility = Visibility.Collapsed;
            MoreButton.Visibility = Visibility.Visible;
            VersionDropdownButton.Visibility = Visibility.Collapsed;
            VersionSeparator.Visibility = Visibility.Collapsed;
            EditionButton.Visibility = Visibility.Collapsed;
            AudioTracksButton.Visibility = Visibility.Collapsed;
            SubtitlesPopoverButton.Visibility = Visibility.Collapsed;
            BuildMangaChapters(item);
            BuildMoreFlyout();
        }
    }

    private void RestoreEbookResumeState(MediaItemDetail item)
    {
        var retained = ReferenceEquals(_ebookProgressOwner, item);
        _selectedVersion = ChooseReadableBookVersion(item.Versions,
            retained ? _ebookProgressFileId : item.UserData?.LastFileId);
        _readerTargetFileId = _selectedVersion?.FileId;
        // Progress belongs to its saved file, never to a replacement fallback.
        _playProgressFraction = retained && _readerTargetFileId == _ebookProgressFileId
            ? _ebookProgressFraction : 0;
        var fraction = _playProgressFraction;
        SiloPlayer.Controls.MediaItemCardActions.BindText(PlayButtonText, "Text", element => element.Text = fraction > 0
            ? AppStrings.Get("web.detail.books.continueReading") + "  " + fraction.ToString("P0", AppStrings.FormatCulture)
            : AppStrings.Get("web.detail.books.read", fallback: "Read"));
        UpdatePlayProgressWidth();
        UpdateEbookActions();
    }

    private async Task LoadEbookProgressAsync(MediaItemDetail item)
    {
        var navigation = _navigationCts;
        var api = App.Services.GetRequiredService<EbooksApi>();
        var identity = api.CaptureIdentityContext();
        try
        {
            var progress = await api.GetProgressAsync(item.ContentId);
            if (!ReferenceEquals(ViewModel.Item, item) || !ReferenceEquals(navigation, _navigationCts)
                || navigation is not { IsCancellationRequested: false } || !api.IsCurrentIdentityContext(identity)) return;
            _ebookProgressOwner = item;
            _ebookProgressFileId = progress.FileId;
            _ebookProgressFraction = Math.Clamp(progress.Progress, 0, 1);
            RestoreEbookResumeState(item);
        }
        catch { }
    }

    private static FileVersion? ChooseReadableBookVersion(IEnumerable<FileVersion> versions, int? preferredFileId)
    {
        var list = versions.ToList();
        var supported = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "epub", "pdf", "mobi", "azw", "azw3", "cbz", "cbr", "fb2", "fbz" };
        static string Format(FileVersion version)
        {
            var extension = Path.GetExtension(version.FileName ?? version.FilePath ?? "").TrimStart('.');
            return string.IsNullOrWhiteSpace(extension) ? version.Container.TrimStart('.') : extension;
        }
        if (preferredFileId.HasValue)
        {
            var preferred = list.FirstOrDefault(v => v.FileId == preferredFileId.Value && supported.Contains(Format(v)));
            if (preferred != null) return preferred;
        }
        return list.FirstOrDefault(v => Format(v).Equals("epub", StringComparison.OrdinalIgnoreCase))
            ?? list.FirstOrDefault(v => supported.Contains(Format(v)));
    }

    private static List<string> PeopleNames(IEnumerable<AudiobookPerson>? people, IEnumerable<CrewMember> crew, string job)
    {
        var names = people?.Select(person => person.Name).Where(name => !string.IsNullOrWhiteSpace(name)).Distinct().ToList() ?? [];
        if (names.Count == 0)
            names = crew.Where(member => member.Job.Equals(job, StringComparison.OrdinalIgnoreCase))
                .Select(member => member.Name).Where(name => !string.IsNullOrWhiteSpace(name)).Distinct().ToList();
        return names;
    }

    // NarratorPicker.tsx: with other narrations the narrator name becomes a
    // picker listing every narration of the book, the current one selected.
    private void BuildNarrationPicker(MediaItemDetail item)
    {
        NarrationPickerButton.Visibility = Visibility.Collapsed;
        _narrationPickerLine = null;
        if (item.Audiobook?.OtherNarrations.Count > 0 && BookNarratorLine.Visibility == Visibility.Visible)
        {
            var narrators = PeopleNames(item.Audiobook.Narrators, item.Crew, "Narrator");
            // LayoutAudiobook sizes both lines from the same design value, including after a resize.
            var line = new TextBlock { Foreground = BookNarratorLine.Foreground, TextWrapping = TextWrapping.Wrap };
            _narrationPickerLine = line;
            SetBookCreditLine(line, "web.detail.books.narratedBy", "narrator", "Narrated by", narrators);
            NarrationPickerButton.Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                Children = { line, new FontIcon { Glyph = "", FontSize = 11, VerticalAlignment = VerticalAlignment.Center } },
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(NarrationPickerButton, string.Join(", ", narrators));
            NarrationPickerButton.Visibility = Visibility.Visible;
            BookNarratorLine.Visibility = Visibility.Collapsed;
        }
    }
    private void NarrationPicker_Click(object sender, RoutedEventArgs e)
    {
        var item = ViewModel.Item;
        if (item?.Audiobook == null) return;
        var menu = new MenuFlyout();
        var count = item.Audiobook.OtherNarrations.Count + 1;
        menu.Items.Add(MediaItemCardActions.BindText(new MenuFlyoutItem { IsEnabled = false, FontSize = 11 }, "Text", element => element.Text = SiloPlayer.Core.Localization.AppStrings.Uppercase(SiloPlayer.Core.Localization.AppStrings.Get("web.audiobooks.narrator.narrationCount", new Dictionary<string, object?> { ["count"] = count }, fallback: $"{count} narrations"))));
        menu.Items.Add(new ToggleMenuFlyoutItem { Text = string.Join(", ", PeopleNames(item.Audiobook.Narrators, item.Crew, "Narrator")), IsChecked = true, IsEnabled = false });
        foreach (var narration in item.Audiobook.OtherNarrations)
        {
            var choice = MediaItemCardActions.BindText(new MenuFlyoutItem(), "Text", element => element.Text = (narration.Narrators.Count > 0 ? string.Join(", ", narration.Narrators) : SiloPlayer.Core.Localization.AppStrings.Get("web.audiobooks.narrator.unknown")) + (narration.Year > 0 ? " · " + narration.Year.Value.ToString(SiloPlayer.Core.Localization.AppStrings.FormatCulture) : ""));
            choice.Click += (_, _) => App.Services.GetRequiredService<NavigationService>().Navigate<ItemDetailPage>(MediaNavigationContext.Detail(narration.ContentId, ViewModel.LibraryId));
            menu.Items.Add(choice);
        }
        menu.ShowAt(NarrationPickerButton);
    }

    private void BuildBookGenreLinks(MediaItemDetail item)
    {
        GenresBadgesPanel.Children.Clear();
        foreach (var genre in item.Genres ?? [])
        {
            if (string.IsNullOrWhiteSpace(genre)) continue;
            var button = new Button
            {
                Content = genre,
                Style = (Style)Application.Current.Resources["GhostButtonStyle"],
                Padding = new Thickness(10, 4, 10, 4),
                FontSize = 12,
                Tag = genre,
            };
            if (item.Type.Equals("audiobook", StringComparison.OrdinalIgnoreCase) || item.Type.Equals("ebook", StringComparison.OrdinalIgnoreCase))
            {
                // AudiobookContent and EbookContent genre links use the shared .metadata-badge pill.
                button.Content = SiloPlayer.Core.Localization.AppStrings.Uppercase(genre);
                button.FontSize = 11;
                button.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
                button.CharacterSpacing = 40;
                button.Padding = new Thickness(10, 4, 10, 4);
                button.Background = (Brush)Application.Current.Resources["SurfaceBrush"];
                button.BorderBrush = (Brush)Application.Current.Resources["BorderBrush"];
                button.BorderThickness = new Thickness(1);
                button.Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"];
            }
            RoundedBadge.SetRadius(button, 999);
            button.Click += (_, _) =>
            {
                var navigation = App.Services.GetRequiredService<NavigationService>();
                var library = (App.MainWindowInstance as MainWindow)?.FindLibraryByType(item.Type);
                if (library != null)
                {
                    navigation.Navigate<LibraryPage>(new LibraryPage.NavigationArgs(
                        library,
                        InitialTab: "Library",
                        InitialGenre: genre));
                }
                else
                {
                    navigation.Navigate<CatalogPage>(new CatalogNavigation(
                        Title: genre,
                        Subtitle: $"Browse {genre} {item.Type}s",
                        Scope: item.Type,
                        Genre: genre));
                }
            };
            GenresBadgesPanel.Children.Add(button);
        }
        GenresBadgesPanel.Visibility = GenresBadgesPanel.Children.Count > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void BuildMangaChapters(MediaItemDetail item)
    {
        MangaChaptersPanel.Children.Clear();
        _mangaVolumes.Clear();
        _mangaResumeRow = null;
        var entries = SiloPlayer.Core.Helpers.MangaChapterPresentation.Build(item.Manga?.Chapters ?? []);
        var chapters = entries.SelectMany(entry => entry.Chapters).ToList();
        var target = chapters.FirstOrDefault(chapter => chapter.Read != true) ?? chapters.FirstOrDefault();
        _readerTargetContentId = target?.ContentId;
        SplitPlayButton.Visibility = target != null ? Visibility.Visible : Visibility.Collapsed;
        PlayButtonIcon.Glyph = "\uE736";
        SiloPlayer.Controls.MediaItemCardActions.BindText(PlayButtonText, "Text", element => element.Text = target == null ? "No chapters" : (target.Progress > 0 ? SiloPlayer.Core.Localization.AppStrings.Get("web.detail.manga.resumeReading") : chapters.Any(chapter => chapter.Read == true) && target.Read != true ? SiloPlayer.Core.Localization.AppStrings.Get("web.detail.books.continueReading") : chapters.All(chapter => chapter.Read == true) ? SiloPlayer.Core.Localization.AppStrings.Get("web.detail.manga.readAgain") : SiloPlayer.Core.Localization.AppStrings.Get("web.detail.manga.startReading")) + "  " + MangaChapterLabel(target));
        SiloPlayer.Controls.MediaItemCardActions.BindText(MangaProgressText, "Text", element => element.Text = chapters.Count == 0 ? "" : SiloPlayer.Core.Localization.AppStrings.Get("web.detail.manga.readStatus") + " · " + chapters.Count(chapter => chapter.Read == true).ToString(SiloPlayer.Core.Localization.AppStrings.FormatCulture) + " / " + chapters.Count.ToString(SiloPlayer.Core.Localization.AppStrings.FormatCulture));
        MangaJumpButton.Visibility = chapters.Count > 10 && target != null
            ? Visibility.Visible
            : Visibility.Collapsed;
        SiloPlayer.Controls.MediaItemCardActions.BindText(MangaJumpButtonText, "Text", element => element.Text = target == null ? "" : SiloPlayer.Core.Localization.AppStrings.Get("web.detail.manga.jumpTo", new Dictionary<string, object?> { ["label"] = MangaChapterLabel(target) }));

        foreach (var entry in entries)
        {
            var groupedChapters = entry.Chapters;
            var volume = entry.Volume;
            if (volume == null || groupedChapters.Count == 1)
            {
                foreach (var chapter in groupedChapters)
                {
                    var row = CreateMangaChapterRow(chapter);
                    if (chapter.ContentId == target?.ContentId) _mangaResumeRow = row;
                    MangaChaptersPanel.Children.Add(row);
                }
                continue;
            }

            var allRead = groupedChapters.All(chapter => chapter.Read == true);
            var header = new Grid { Margin = new Thickness(14, 8, 10, 8), ColumnSpacing = 10 };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var volumeLabel = SiloPlayer.Controls.MediaItemCardActions.BindText(new TextBlock
            {
                Text = SiloPlayer.Core.Helpers.MangaChapterPresentation.VolumeLabel(volume!),
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                CharacterSpacing = 35,
                Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
                VerticalAlignment = VerticalAlignment.Center,
            }, "Text", element => element.Text = SiloPlayer.Core.Helpers.MangaChapterPresentation.VolumeLabel(volume!));
            MediaItemCardActions.BindText(volumeLabel, "Text", element => element.Text = SiloPlayer.Core.Helpers.MangaChapterPresentation.VolumeLabel(volume!));
            header.Children.Add(volumeLabel);
            var summary = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            if (allRead)
                summary.Children.Add(new FontIcon
                {
                    Glyph = "\uE73E",
                    FontSize = 13,
                    Foreground = (Brush)Application.Current.Resources["AccentTextBrush"],
                });
            summary.Children.Add(MediaItemCardActions.BindText(new TextBlock
            {
                Text = SiloPlayer.Core.Localization.AppStrings.Get("web.detail.manga.chapterCount", new Dictionary<string, object?> { ["count"] = groupedChapters.Count, ["count_text"] = (groupedChapters.Count).ToString("N0", SiloPlayer.Core.Localization.AppStrings.FormatCulture) }),
                FontSize = 12,
                Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
            }, "Text", element => element.Text = SiloPlayer.Core.Localization.AppStrings.Get("web.detail.manga.chapterCount", new Dictionary<string, object?> { ["count"] = groupedChapters.Count, ["count_text"] = (groupedChapters.Count).ToString("N0", SiloPlayer.Core.Localization.AppStrings.FormatCulture) })));
            Grid.SetColumn(summary, 1);
            header.Children.Add(summary);

            var rows = new StackPanel { Spacing = 0, Margin = new Thickness(16, 0, 0, 0) };
            foreach (var chapter in groupedChapters)
            {
                var row = CreateMangaChapterRow(chapter);
                if (chapter.ContentId == target?.ContentId) _mangaResumeRow = row;
                rows.Children.Add(row);
            }

            var expander = new Expander
            {
                Header = header,
                Content = rows,
                IsExpanded = !allRead,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
            };
            _mangaVolumes.Add((expander, () => SiloPlayer.Core.Helpers.MangaChapterPresentation.VolumeLabel(volume!) + " · " + SiloPlayer.Core.Localization.AppStrings.Get("web.detail.manga.chapterCount", new Dictionary<string, object?> { ["count"] = groupedChapters.Count, ["count_text"] = (groupedChapters.Count).ToString("N0", SiloPlayer.Core.Localization.AppStrings.FormatCulture) })));
            expander.Collapsed += (_, _) => UpdateMangaStickyHeader();
            MangaChaptersPanel.Children.Add(expander);
        }
        if (chapters.Count == 0)
            MangaChaptersPanel.Children.Add(SiloPlayer.Controls.MediaItemCardActions.Localize(new TextBlock { Text = "No chapters found. Chapters appear here once the library scan completes.", Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"] }, text: "web.detail.manga.noChapters"));
        MangaChaptersSection.Visibility = Visibility.Visible;
    }

    private async void MangaJumpButton_Click(object sender, RoutedEventArgs e)
    {
        var target = _mangaResumeRow;
        if (target == null || !target.IsLoaded) return;
        var cancellation = _navigationCts?.Token ?? CancellationToken.None;
        try
        {
            // Expander reopening animates its content transform after layout
            // already reports the final height. Bringing that transient row
            // into view centers the wrong position once the animation settles.
            double Position() => target.TransformToVisual(MangaChaptersPanel).TransformPoint(new Windows.Foundation.Point()).Y;
            var position = Position(); var stableFrames = 0;
            for (var frame = 0; frame < 40 && stableFrames < 3; frame++)
            {
                await Task.Delay(25, cancellation);
                if (!target.IsLoaded || !ReferenceEquals(target, _mangaResumeRow)) return;
                var next = Position();
                stableFrames = Math.Abs(next - position) < .5 ? stableFrames + 1 : 0;
                position = next;
            }
        }
        catch (OperationCanceledException) { return; }
        target.StartBringIntoView(new BringIntoViewOptions
        {
            AnimationDesired = true,
            VerticalAlignmentRatio = 0.5,
        });
    }

    private Border CreateMangaChapterRow(MangaChapter chapter)
    {
        var row = new Grid { ColumnSpacing = 10, Margin = new Thickness(10, 7, 6, 7) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var imageHost = new Grid { Width = 32, Height = 48 };
        var placeholder = new FontIcon
        {
            Glyph = "\uE736",
            FontSize = 17,
            Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var image = new Image { FlowDirection = FlowDirection.LeftToRight, Stretch = Stretch.UniformToFill };
        imageHost.Children.Add(placeholder);
        imageHost.Children.Add(image);
        row.Children.Add(new Border
        {
            Width = 32,
            Height = 48,
            CornerRadius = new CornerRadius(4),
            Background = (Brush)Application.Current.Resources["SurfaceBrush"],
            Child = imageHost,
        });
        if (!string.IsNullOrWhiteSpace(chapter.PosterUrl))
            _ = LoadMangaChapterPosterAsync(image, placeholder, chapter);

        var labels = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(SiloPlayer.Controls.MediaItemCardActions.BindText(new TextBlock
        {
            Text = MangaChapterLabel(chapter),
            FontSize = 15,
            FontWeight = Microsoft.UI.Text.FontWeights.Medium,
            Foreground = (Brush)Application.Current.Resources[chapter.Read == true ? "SecondaryTextBrush" : "PrimaryTextBrush"],
            TextTrimming = TextTrimming.CharacterEllipsis,
        }, "Text", element => element.Text = MangaChapterLabel(chapter)));
        if (chapter.Read != true && chapter.Progress is > 0 and < 1)
        {
            var progressRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
            var track = new Grid { Width = 64, Height = 4, VerticalAlignment = VerticalAlignment.Center };
            track.Children.Add(new Border
            {
                Background = (Brush)Application.Current.Resources["BorderBrush"],
                CornerRadius = new CornerRadius(2),
            });
            track.Children.Add(new Border
            {
                Width = 64 * Math.Clamp(chapter.Progress.Value, 0, 1),
                HorizontalAlignment = HorizontalAlignment.Left,
                Background = (Brush)Application.Current.Resources["AccentBrush"],
                CornerRadius = new CornerRadius(2),
            });
            progressRow.Children.Add(track);
            progressRow.Children.Add(SiloPlayer.Controls.MediaItemCardActions.BindText(new TextBlock
            {
                Text = SiloPlayer.Core.Localization.AppStrings.Get("web.detail.manga.percent", new Dictionary<string, object?> { ["percent"] = Math.Round(chapter.Progress.Value * 100).ToString("0", SiloPlayer.Core.Localization.AppStrings.FormatCulture) }),
                FontSize = 11,
                Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
            }, "Text", element => element.Text = SiloPlayer.Core.Localization.AppStrings.Get("web.detail.manga.percent", new Dictionary<string, object?> { ["percent"] = Math.Round(chapter.Progress.Value * 100).ToString("0", SiloPlayer.Core.Localization.AppStrings.FormatCulture) })));
            labels.Children.Add(progressRow);
        }

        MediaItemCardActions.BindText((TextBlock)labels.Children[0], "Text", element => element.Text = MangaChapterLabel(chapter));
        var readButton = new Button
        {
            Style = (Style)Application.Current.Resources["GhostButtonStyle"],
            HorizontalContentAlignment = HorizontalAlignment.Left,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(0),
            Tag = chapter.ContentId,
            Content = labels,
        };
        readButton.Click += MangaRead_Click;
        Grid.SetColumn(readButton, 1);
        row.Children.Add(readButton);
        var state = new FontIcon
        {
            Glyph = chapter.Read == true ? "\uE73E" : "",
            FontSize = 15,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)Application.Current.Resources["AccentTextBrush"],
        };
        Grid.SetColumn(state, 2);
        row.Children.Add(state);
        var toggle = new Button
        {
            Content = new FontIcon { Glyph = "\uE73E", FontSize = 14 },
            Tag = chapter,
            Style = (Style)Application.Current.Resources["GhostButtonStyle"],
            Width = 34,
            Height = 34,
            Padding = new Thickness(0),
        };
        MediaItemCardActions.BindText(toggle, "ChapterRead", element =>
        {
            var label = chapter.Read == true ? SiloPlayer.Core.Localization.AppStrings.Get("web.detail.manga.markChapterUnread") : SiloPlayer.Core.Localization.AppStrings.Get("web.detail.manga.markChapterRead");
            ToolTipService.SetToolTip(element, label);
            AutomationProperties.SetName(element, label);
        });
        toggle.Click += MangaWatched_Click;
        Grid.SetColumn(toggle, 3);
        row.Children.Add(toggle);

        if (CanCurrentUserDownload())
        {
            var download = new Button
            {
                Content = new FontIcon { Glyph = "\uE896", FontSize = 14 },
                Tag = chapter,
                Style = (Style)Application.Current.Resources["GhostButtonStyle"],
                Width = 34,
                Height = 34,
                Padding = new Thickness(0),
            };
            MediaItemCardActions.Localize(download, toolTip: "web.detail.manga.downloadChapter", name: "web.detail.manga.downloadChapter");
            download.Click += MangaDownload_Click;
            Grid.SetColumn(download, 4);
            row.Children.Add(download);
        }

        return new Border
        {
            BorderBrush = (Brush)Application.Current.Resources["BorderBrush"],
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = row,
        };
    }

    private async Task LoadMangaChapterPosterAsync(Image image, FrameworkElement placeholder, MangaChapter chapter)
    {
        try
        {
            var bytes = await App.Services.GetRequiredService<ImageService>().GetImageAsync(
                chapter.ContentId,
                "poster",
                chapter.PosterUrl!,
                App.Services.GetRequiredService<HttpClient>(),
                CancellationToken.None);
            if (bytes == null) return;
            var bitmap = new BitmapImage
            {
                DecodePixelWidth = 64,
                DecodePixelType = DecodePixelType.Logical,
            };
            using var stream = new MemoryStream(bytes);
            await bitmap.SetSourceAsync(stream.AsRandomAccessStream());
            image.Source = bitmap;
            placeholder.Visibility = Visibility.Collapsed;
        }
        catch { }
    }

    private void MangaRead_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string contentId })
            App.Services.GetRequiredService<NavigationService>().Navigate<EbookReaderPage>(new EbookReaderNavigation(contentId, LibraryId: ViewModel.LibraryId));
    }

    private async void MangaWatched_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: MangaChapter chapter } button || ViewModel.Item == null) return;
        var parentContentId = ViewModel.Item.ContentId;
        var navigationToken = _navigationCts?.Token;
        if (navigationToken == null || !IsActiveDetail(parentContentId, navigationToken.Value)) return;
        button.IsEnabled = false;
        try
        {
            var api = App.Services.GetRequiredService<CatalogApi>();
            if (chapter.Read == true) await api.MarkUnwatchedAsync(chapter.ContentId, navigationToken.Value);
            else await api.MarkWatchedAsync(chapter.ContentId, navigationToken.Value);
            if (!IsActiveDetail(parentContentId, navigationToken.Value)) return;
            await ViewModel.ReloadAsync(parentContentId);
            if (!IsActiveDetail(parentContentId, navigationToken.Value)) return;
            UpdateUI();
        }
        catch (OperationCanceledException) when (navigationToken.Value.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            App.Services.GetRequiredService<Services.ToastService>().Error(ex, SiloPlayer.Controls.MediaItemCardActions.Problem(ex));
        }
        finally
        {
            button.IsEnabled = true;
        }
    }

    private async void MangaDownload_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: MangaChapter chapter } button || !CanCurrentUserDownload()) return;
        button.IsEnabled = false;
        try
        {
            var versions = await App.Services.GetRequiredService<CatalogApi>()
                .GetItemVersionsAsync(chapter.ContentId);
            if (versions.Count == 0)
            {
                App.Services.GetRequiredService<Services.ToastService>()
                    .Error("No downloadable files for this chapter.");
                return;
            }
            await ShowDownloadDialogAsync(MangaChapterLabel(chapter), versions);
        }
        catch (Exception ex)
        {
            App.Services.GetRequiredService<Services.ToastService>().Error(ex, SiloPlayer.Controls.MediaItemCardActions.Problem(ex));
        }
        finally
        {
            button.IsEnabled = true;
        }
    }

    private static string MangaChapterLabel(MangaChapter chapter)
        => SiloPlayer.Core.Helpers.MangaChapterPresentation.ChapterLabel(chapter);

    private static string FormatClock(double seconds)
    {
        var span = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return span.TotalHours >= 1 ? $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}" : $"{span.Minutes}:{span.Seconds:00}";
    }

    // ===== Scores Row =====

    private async Task EnsureEpisodeSpoilersAsync()
    {
        _episodeSpoilerPreferences ??= App.Services.GetService<EpisodeSpoilerPreferences>();
        if (_episodeSpoilerPreferences == null || ViewModel.Item?.Type is not ("series" or "season" or "episode")) return;
        try { await _episodeSpoilerPreferences.EnsureLoadedAsync(_navigationCts?.Token ?? default); ApplyEpisodeSpoilers(); }
        catch (OperationCanceledException) { }
    }
    private void EpisodeSpoilersChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(ApplyEpisodeSpoilers);
    private void ApplyEpisodeSpoilers()
    {
        if (!IsLoaded || ViewModel.Item is not { } item) return;
        ApplyOverviewSpoilers();
        if ((_overviewPendingOwner ?? _overviewConfiguredOwner) is { } overviewOwner &&
            overviewOwner.Hidden != IsOverviewHidden(item))
            ConfigureOverviewIfNeeded();
        var cardOwner = (item, ViewModel.LibraryId, ViewModel.WatchedStateRevision,
            _episodeSpoilerPreferences?.HideImages == true, _episodeSpoilerPreferences?.HideOverviews == true);
        // Retained container rows can change without advancing the watched revision.
        if (ViewModel.Episodes.Count > 0 && item.Type is "series" or "season") RefreshEpisodeCards();
        // Overview loading/reveal changes do not retire unchanged card actions or still loads.
        if (_episodeCardSpoilerOwner == cardOwner) return;
        _episodeCardSpoilerOwner = cardOwner;
        if (_seriesScreen != null)
        {
            if (_imageCts != null && item.Type == "episode") LoadSeriesHeroBackdrop(item, _imageCts.Token);
            RefreshRealizedSeriesCards();
        }
        else if (item.Type == "episode") BuildSiblingEpisodeCards();
    }
    private void RevealEpisodeOverviewButton_Click(object sender, RoutedEventArgs e)
    {
        _revealedEpisodeOverviewId = ViewModel.Item?.ContentId;
        ApplyEpisodeSpoilers();
    }

    private async Task ConfigureResetProgressAsync(MediaItemDetail item, MenuFlyoutItem action)
    {
        var api = App.Services.GetRequiredService<CatalogApi>();
        var context = api.CaptureContext();
        try
        {
            var capability = await api.GetProgressCapabilitiesAsync(_navigationCts?.Token ?? default);
            if (api.IsCurrentContext(context) && IsCurrentDetail(item.ContentId) && MoreFlyout.Items.Contains(action))
                action.Visibility = MediaItemActionPolicy.CanResetProgress(item.Type, item.UserData?.PositionSeconds, capability.ClearResumePosition) ? Visibility.Visible : Visibility.Collapsed;
        }
        catch { action.Visibility = Visibility.Collapsed; }
    }

    private void UpdateScoresRow(MediaItemDetail item)
    {
        // Server order and display values are authoritative, including unknown
        // providers. An empty list deliberately hides legacy scalar scores.
        ImdbScorePanel.Visibility = RtCriticPanel.Visibility = RtAudiencePanel.Visibility = Visibility.Collapsed;
        ScoresPanel.Children.Clear();
        var entries = new SiloPlayer.Controls.WrapPanel { HorizontalSpacing = 20, VerticalSpacing = 8 };
        foreach (var rating in item.Ratings ?? [])
            entries.Children.Add(SiloPlayer.Controls.DisplayRatingEntry.Create(rating));
        ScoresPanel.Children.Add(entries);
        ScoresPanel.Visibility = entries.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateMetadataBadgeTheme()
    {
        // app.css .metadata-badge is intentionally theme-derived rather than
        // a solid generic surface: foreground/8 fill, border/55 outline, and
        // a foreground-to-muted text mix. Recreate those colors from the
        // active server theme whenever a detail item is bound.
        var foreground = (Application.Current.Resources["PrimaryTextBrush"] as SolidColorBrush)?.Color
            ?? Microsoft.UI.Colors.White;
        var muted = (Application.Current.Resources["SecondaryTextBrush"] as SolidColorBrush)?.Color
            ?? Microsoft.UI.Colors.Gray;
        var borderColor = (Application.Current.Resources["BorderBrush"] as SolidColorBrush)?.Color
            ?? Microsoft.UI.Colors.Gray;

        static byte Mix(byte first, byte second, double firstWeight) =>
            (byte)Math.Clamp(Math.Round((first * firstWeight) + (second * (1 - firstWeight))), 0, 255);

        var fillBrush = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(
            0x14, foreground.R, foreground.G, foreground.B));
        var borderBrush = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(
            0x8C, borderColor.R, borderColor.G, borderColor.B));
        var textBrush = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(
            0xFF,
            Mix(foreground.R, muted.R, 0.72),
            Mix(foreground.G, muted.G, 0.72),
            Mix(foreground.B, muted.B, 0.72)));

        foreach (var badge in new[]
                 {
                     YearBadge, ContentRatingBadge, RuntimeBadge,
                     SeasonCountBadge, EpisodeCountBadge,
                 })
        {
            badge.Background = fillBrush;
            badge.BorderBrush = borderBrush;
        }

        foreach (var label in new[]
                 {
                     YearText, ContentRatingText, RuntimeText,
                     SeasonCountText, EpisodeCountText,
                 })
        {
            label.Foreground = textBrush;
        }
    }

    // ===== Quality Badges =====

    private void UpdateQualityBadges()
    {
        QualityBadgesPanel.Children.Clear();

        if (_watchDetail == null || _watchDetail.Versions.Count == 0)
        {
            QualityBadgesPanel.Visibility = Visibility.Collapsed;
            return;
        }

        var best = _selectedVersion ?? ResolveDetailVersion(_watchDetail.Versions, _watchDetail.PlaybackVariants, _watchDetail.UserData);
        if (best == null)
        {
            QualityBadgesPanel.Visibility = Visibility.Collapsed;
            return;
        }

        // Resolution badge (e.g., "2160p", "1080p")
        if (!string.IsNullOrEmpty(best.Resolution))
        {
            QualityBadgesPanel.Children.Add(CreateQualityBadge(
                best.Resolution));
        }

        var videoRange = MediaVideoRange.Label(best);
        if (!string.IsNullOrEmpty(videoRange))
        {
            QualityBadgesPanel.Children.Add(CreateQualityBadge(
                videoRange));
        }

        // QualityBadges.tsx receives audioLabel from pickBestAttributes().
        // Keep that exact ranking contract here: codecs not ranked by the
        // current WebUI (for example plain AC3) do not produce a hero badge,
        // while DTS/EAC3/TrueHD/Atmos still do.
        var audioLabel = VersionRanking.PickBestAttributes([best], qualityPreference: null)?.AudioLabel;
        if (!string.IsNullOrEmpty(audioLabel))
        {
            QualityBadgesPanel.Children.Add(CreateQualityBadge(
                audioLabel!));
        }

        QualityBadgesPanel.Visibility = QualityBadgesPanel.Children.Count > 0
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private static Border CreateQualityBadge(
        string text)
    {
        // QualityBadges.tsx uses the active server primary color for every
        // badge (10% fill, 20% border, full-color text). Derive those brushes
        // at creation time so a server theme change cannot leave the desktop
        // badges in the old hard-coded green/orange palette.
        var accent = Application.Current.Resources["AccentBrush"] as Microsoft.UI.Xaml.Media.SolidColorBrush
            ?? new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.White);
        var accentColor = accent.Color;
        var fill = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(
            0x1A, accentColor.R, accentColor.G, accentColor.B));
        var border = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(
            0x33, accentColor.R, accentColor.G, accentColor.B));
        return new Border
        {
            Background = fill,
            BorderBrush = border,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(2),
            Padding = new Thickness(8, 2, 8, 2),
            Child = new TextBlock
            {
                Text = text.ToUpperInvariant(),
                FontSize = 11,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                CharacterSpacing = 40,
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AccentTextBrush"]
            }
        };
    }

    // ===== Watched Toggle =====

    private void UpdateWatchedButton()
    {
        var type = ViewModel.Item?.Type;
        var compactTv = _tvViewport != null && ActualWidth < 1024;
        if (ViewModel.IsWatched)
        {
            WatchedIcon.Glyph = "\uE73E"; // Checkmark
            SiloPlayer.Controls.MediaItemCardActions.BindText(WatchedText, "Text", element => element.Text = compactTv ? (ViewModel.IsWatched ? SiloPlayer.Core.Localization.AppStrings.Get("web.item.menu.markUnwatched", fallback: "Mark Unwatched") : SiloPlayer.Core.Localization.AppStrings.Get("web.item.menu.markWatched", fallback: "Mark Watched")) : type switch
            {
                "series" => SiloPlayer.Core.Localization.AppStrings.Get("web.detail.actions.markSeriesUnwatched", fallback: "Mark Series Unwatched"),
                "season" => SiloPlayer.Core.Localization.AppStrings.Get("web.detail.actions.markSeasonUnwatched", fallback: "Mark Season Unwatched"),
                "ebook" => SiloPlayer.Core.Localization.AppStrings.Get("web.detail.actions.markUnread", fallback: "Mark Unread"),
                _ => SiloPlayer.Core.Localization.AppStrings.Get("web.item.menu.markUnwatched", fallback: "Mark Unwatched"),
            });
            WatchedIcon.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AccentTextBrush"];
        }
        else
        {
            WatchedIcon.Glyph = "\uE73E"; // Checkmark outline
            SiloPlayer.Controls.MediaItemCardActions.BindText(WatchedText, "Text", element => element.Text = compactTv ? (ViewModel.IsWatched ? SiloPlayer.Core.Localization.AppStrings.Get("web.item.menu.markUnwatched", fallback: "Mark Unwatched") : SiloPlayer.Core.Localization.AppStrings.Get("web.item.menu.markWatched", fallback: "Mark Watched")) : type switch
            {
                "series" => SiloPlayer.Core.Localization.AppStrings.Get("web.detail.actions.markSeriesWatched", fallback: "Mark Series Watched"),
                "season" => SiloPlayer.Core.Localization.AppStrings.Get("web.detail.actions.markSeasonWatched", fallback: "Mark Season Watched"),
                "ebook" => SiloPlayer.Core.Localization.AppStrings.Get("web.detail.actions.markRead", fallback: "Mark Read"),
                _ => SiloPlayer.Core.Localization.AppStrings.Get("web.item.menu.markWatched", fallback: "Mark Watched"),
            });
            WatchedIcon.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["PrimaryTextBrush"];
        }
        UpdateEbookActions();
    }

    private async void WatchedButton_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.ToggleWatchedCommand.ExecuteAsync(null);
        UpdateWatchedButton();
    }

    // ===== Star Rating =====
    // The rating control, its hover preview and its keyboard handling are HalfStarRating; see ItemDetailPage.StarRating.cs.

    // ===== Favorite & Watchlist =====

    private void UpdateFavoriteButton()
    {
        // Segoe Fluent: \uEB52 = heart filled, \uEB51 = heart outline. WebUI uses a Heart
        // icon with text-red-400 fill-current when favorited — matches the red tint below.
        FavoriteIcon.Glyph = ViewModel.IsFavorite ? "\uEB52" : "\uEB51";
        FavoriteIcon.Foreground = ViewModel.IsFavorite
            ? new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0xF8, 0x71, 0x71)) // text-red-400
            : (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["PrimaryTextBrush"];
        MediaItemCardActions.BindText(FavoriteButton, "Favorite", element =>
        {
            var label = ViewModel.IsFavorite ? SiloPlayer.Core.Localization.AppStrings.Get("web.item.menu.removeFromFavoritesShortcut") : SiloPlayer.Core.Localization.AppStrings.Get("web.item.menu.addToFavoritesShortcut");
            ToolTipService.SetToolTip(element, label);
            AutomationProperties.SetName(element, label);
        });
    }

    /// <summary>
    /// Populate the "More" kebab flyout with secondary actions: Watchlist,
    /// Mark Watched, admin-only Refresh Metadata. Rebuilds each time the
    /// item loads so labels/icons reflect current state.
    /// </summary>
    private void RetryDetail_Click(object sender, RoutedEventArgs e)
    {
        if (_currentContentId == null) return;
        App.Services.GetRequiredService<ItemDetailPrefetchCache>().Invalidate(_currentContentId);
        var retry = MediaNavigationContext.Detail(_currentContentId, ViewModel.LibraryId);
        Frame?.Navigate(typeof(ItemDetailPage), retry, PageTransitionHelper.ForPageChange());
    }

    private async void RetryMetadataRefresh_Click(object sender, RoutedEventArgs e)
    {
        var item = ViewModel.Item;
        if (item == null || !IsCurrentDetail(item.ContentId)) return;
        var client = App.Services.GetRequiredService<SiloApiClient>();
        var context = client.CaptureContext();
        var navigation = _navigationCts;
        await ViewModel.ReloadAsync(item.ContentId);
        if (ReferenceEquals(_navigationCts, navigation) && ReferenceEquals(ViewModel.Item, item)
            && client.IsCurrentContext(context) && IsCurrentDetail(item.ContentId))
            UpdateUI();
    }

    private Episode? PartyRow(string id)
    {
        if (_seriesScreen?.Rail.EpisodeById(id) is { } railRow) return railRow;
        var episodes = ViewModel.Episodes.ToArray();
        var index = EpisodeRange.IndexOfRow(episodes, id);
        if (index >= 0) return episodes[index];
        return _episodeRangeRow is { } row && EpisodeRange.IndexOfRow([row], id) >= 0 ? row : null;
    }

    private async Task<string?> PartySuggestionSubtitleAsync(MediaItemDetail selected, string contentId)
    {
        var row = PartyRow(contentId);
        if (row == null && selected.SeriesId is { } seriesId && selected.SeasonNumber is { } number)
        {
            // Shared history may point outside the season mounted on this page.
            var seasonRows = (await App.Services.GetRequiredService<CatalogApi>().GetEpisodesAsync(seriesId, number)).Episodes;
            var index = EpisodeRange.IndexOfRow(seasonRows, contentId);
            if (index >= 0) row = seasonRows[index];
        }
        var label = PartyEpisodeSubtitle(selected, row);
        if (label == null && selected.SeasonNumber is { } season && selected.EpisodeNumber is { } episode)
            label = EpisodeLabels.PartySubtitle(selected.EpisodeLabels, selected.AirDate, season, episode);
        return label == null ? null : $"{selected.SeriesTitle} · {label}";
    }

    private async Task SendDetailToRoomAsync(SiloPlayer.ViewModels.WatchTogetherRoomViewModel room, bool? suggest = null)
    {
        if (ViewModel.Item == null || room.RoomId == null || room.RoomToken == null) return;
        var item = ViewModel.Item;
        var client = App.Services.GetRequiredService<SiloApiClient>();
        var authority = client.CaptureContext();
        var owner = CaptureActionOwner();
        var contentId = EmbeddedPlayback is { } panelPlayback ? panelPlayback.FirstUnwatched
            : await ResolvePlayableContentIdForPlaybackAsync();
        if (contentId == null || !client.IsCurrentContext(authority) || ViewModel.Item != item || !OwnsAction(owner)) return;
        // The version shown with this title, even if the page moves on before it is sent.
        var fileId = contentId == item.ContentId ? _selectedVersion?.FileId : null;
        try
        {
            if (suggest.HasValue)
            {
                var coordinator = App.Services.GetRequiredService<WatchTogetherCoordinator>();
                var library = ViewModel.LibraryId;
                bool Current() => client.IsCurrentContext(authority) && OwnsAction(owner) && ReferenceEquals(ViewModel.Item, item) &&
                    ViewModel.LibraryId == library && IsCurrentDetail(item.ContentId);
                if (item.Type == "series" && room.RoomId is { } id && room.RoomToken is { } proof)
                {
                    var picker = await App.Services.GetRequiredService<PlaybackApi>().GetWatchTogetherPickerAsync(id, proof);
                    contentId = picker.SharedHistory?.FirstOrDefault(entry => entry.Item.SeriesId == item.ContentId)?.Item.ContentId ?? contentId;
                }
                var selected = contentId == item.ContentId ? item : await App.Services.GetRequiredService<CatalogApi>().GetItemDetailAsync(contentId, library);
                if (!Current() || selected.Type is not ("movie" or "episode") ||
                    item.Type == "series" && selected.SeriesId is { } series && series != item.ContentId) return;
                var subtitle = suggest.Value && selected.Type == "episode"
                    ? await PartySuggestionSubtitleAsync(selected, contentId) : null;
                if (!Current()) return;
                await coordinator.SendTitleToPartyAsync(room, contentId, selected.Type, selected.Title, subtitle,
                    item.PosterUrl, library, item.Type is "movie" or "episode" ? fileId : null,
                    suggest.Value, XamlRoot, Current, DisplayTitle(selected));
                return;
            }
            var api = App.Services.GetRequiredService<PlaybackApi>();
            if (room.IsHost && !room.IsVoteMode && room.Room?.Phase == "lobby")
                room.Room = (await api.StageWatchTogetherRoomItemAsync(room.RoomId, contentId, fileId)).Room;
            else
            {
                var episode = PartyRow(contentId);
                var subtitle = PartyEpisodeSubtitle(item, episode);
                await api.CreateWatchTogetherSuggestionAsync(room.RoomId, room.RoomToken, contentId,
                    item.Type == "movie" ? "movie" : "episode",
                    subtitle is not null && episode is not null ? episode.Title : item.Title, subtitle, item.PosterUrl);
            }
            App.Services.GetRequiredService<NavigationService>().Navigate<WatchTogetherRoomPage>(new WatchTogetherRoomNavigationArgs { RoomId = room.RoomId, RoomAccessToken = room.RoomToken });
        }
        catch (Exception ex) { App.Services.GetRequiredService<ToastService>().Error(ex, SiloPlayer.Controls.MediaItemCardActions.Problem(ex, $"Could not queue this title: {ex.Message}")); }
    }

    private static string? PartyEpisodeSubtitle(MediaItemDetail item, Episode? episode)
    {
        if (episode is not null && EpisodeRange.End(episode) is { } end)
            return EpisodeLabels.PartySubtitle(item.EpisodeLabels, episode.AirDate, episode.SeasonNumber, episode.EpisodeNumber, end);
        if (!EpisodeLabels.UsesAirDate(item.EpisodeLabels)) return null;
        if (episode is not null)
            return EpisodeLabels.PartySubtitle(item.EpisodeLabels, episode.AirDate, episode.SeasonNumber, episode.EpisodeNumber);
        return item.Type == "episode" && item.SeasonNumber is { } season && item.EpisodeNumber is { } number
            ? EpisodeLabels.PartySubtitle(item.EpisodeLabels, item.AirDate, season, number)
            : null;
    }

    private async Task ShowStartPartyAsync()
    {
        var item = ViewModel.Item;
        if (item == null) return;
        var api = App.Services.GetRequiredService<PlaybackApi>();
        var client = App.Services.GetRequiredService<SiloApiClient>();
        var authority = client.CaptureContext();
        var navigation = _navigationCts;
        var owner = CaptureActionOwner();
        var libraryId = ViewModel.LibraryId;
        // Realtime refreshes can replace the mounted season list during a read.
        var seasons = ViewModel.Seasons.ToArray();
        var seasonMembership = seasons.Select(season => (season.ContentId, season.SeasonNumber)).ToArray();
        (string ContentId, int EpisodeNumber)[]? episodeMembership = null;
        bool Current() => client.IsCurrentContext(authority) && ReferenceEquals(_navigationCts, navigation) && OwnsAction(owner)
            && ReferenceEquals(ViewModel.Item, item) && ViewModel.LibraryId == libraryId && IsCurrentDetail(item.ContentId)
            && (item.Type != "series" || ViewModel.Seasons.Select(season => (season.ContentId, season.SeasonNumber)).SequenceEqual(seasonMembership))
            && (episodeMembership == null || ViewModel.Episodes.Select(episode => (episode.ContentId, episode.EpisodeNumber)).SequenceEqual(episodeMembership));
        if (!Current()) return;
        try
        {
            var capabilities = await api.GetWatchTogetherCapabilitiesAsync();
            if (!Current()) return;
            if (!capabilities.Allowed || capabilities.State != "available" || !capabilities.StagedSelection) { App.Services.GetRequiredService<ToastService>().Error("Watch Together is unavailable on this server."); return; }
            // From the season panel a party continues with the first unwatched episode, elsewhere with the Play target.
            var target = EmbeddedPlayback is { } panelPlayback ? panelPlayback.FirstUnwatched
                : await ResolvePlayableContentIdForPlaybackAsync();
            if (!Current()) return;
            // Resolving a season target may populate its canonical episode list.
            var seasonEpisodes = ViewModel.Episodes.ToArray();
            if (item.Type == "season")
                episodeMembership = seasonEpisodes.Select(episode => (episode.ContentId, episode.EpisodeNumber)).ToArray();
            var panel = new StackPanel { Spacing = 14, Width = Math.Min(400, Math.Max(240, XamlRoot.Size.Width - 100)) };
            panel.Children.Add(new TextBlock { Text = DisplayTitle(item), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            var detailRange = _episodeRangeRow?.ContentId == target ? _episodeRangeRow : null;
            if (detailRange is not null)
            {
                panel.Children.Add(MediaItemCardActions.BindText(new TextBlock
                {
                    FontSize = 12,
                    Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
                    TextWrapping = TextWrapping.Wrap,
                }, "Text", element => element.Text = DateTimeDisplay.EpisodeAirDate(item.EpisodeLabels, item.AirDate)
                    ?? PartyEpisodeSubtitle(item, detailRange) ?? ""));
            }
            var targetChoice = SiloPlayer.Controls.MediaItemCardActions.Localize(new ComboBox { Header = "Episode", HorizontalAlignment = HorizontalAlignment.Stretch }, header: "web.watchTogether.startSheet.episode");
            ComboBoxItem? defaultChoice = null;
            var defaultTarget = target;
            void AddPartyEpisode(Episode episode, string numberedLabel)
            {
                var dateLabel = DateTimeDisplay.EpisodeAirDate(item.EpisodeLabels, episode.AirDate);
                var name = EpisodeLabels.Name(episode.EpisodeNumber, episode.Title);
                object content = dateLabel is not null
                    ? EpisodeLabels.WithTitle(dateLabel, name) : $"{numberedLabel} · {name}";
                if (EpisodeRange.Count(episode) > 1)
                {
                    var label = new TextBlock
                    {
                        Text = (string)content, TextTrimming = TextTrimming.CharacterEllipsis,
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    var choice = new Grid { ColumnSpacing = 8 };
                    choice.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
                    choice.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                    var badge = EpisodeRangeBadge.Create(EpisodeRange.Count(episode));
                    Grid.SetColumn(badge, 1);
                    choice.Children.Add(label);
                    choice.Children.Add(badge);
                    content = choice;
                }
                targetChoice.Items.Add(new ComboBoxItem
                {
                    Content = content,
                    Tag = episode,
                });
            }
            if (item.Type is "series" or "season")
            {
                if (item.Type == "series")
                {
                    foreach (var season in seasons)
                    {
                        var episodes = _seriesScreen is { Loaded: true, Failed: false } screen && screen.Selected?.ContentId == season.ContentId
                            ? screen.Episodes
                            : (await App.Services.GetRequiredService<CatalogApi>().GetEpisodesAsync(item.ContentId, season.SeasonNumber, libraryId)).Episodes;
                        if (!Current()) return;
                        foreach (var ep in episodes)
                            AddPartyEpisode(ep, $"S{season.SeasonNumber} E{EpisodeRange.Number(ep)}");
                    }
                }
                else
                    foreach (var ep in seasonEpisodes) AddPartyEpisode(ep, $"E{EpisodeRange.Number(ep)}");
                var choices = targetChoice.Items.Cast<ComboBoxItem>().ToArray();
                var index = EpisodeRange.IndexOfRow(choices.Select(choice => (Episode)choice.Tag).ToArray(), target);
                defaultChoice = index >= 0 ? choices[index] : null;
                // The season panel may not know yet what plays. Then the viewer chooses, or nothing is staged.
                targetChoice.SelectedItem = defaultChoice ?? (target == null && EmbeddedPlayback != null ? null : choices.FirstOrDefault());
                if (_isEmbeddedSeason || targetChoice.SelectedItem == null)
                    MediaItemCardActions.BindText(targetChoice, "Placeholder", element =>
                        element.PlaceholderText = AppStrings.Get("web.watchTogether.startSheet.chooseEpisode"));
                panel.Children.Add(targetChoice);
            }
            var mode = new ComboBox { Header = "How to pick", HorizontalAlignment = HorizontalAlignment.Stretch };
            SiloPlayer.Controls.MediaItemCardActions.Localize(mode, header: "web.watchTogether.startSheet.howToPick");
            mode.Items.Add(SiloPlayer.Controls.MediaItemCardActions.Localize(new ComboBoxItem { Content = AppStrings.Get("web.watchTogether.common.hostPicks") }, content: "web.watchTogether.common.hostPicks"));
            mode.Items.Add(SiloPlayer.Controls.MediaItemCardActions.Localize(new ComboBoxItem { Content = AppStrings.Get("web.watchTogether.activity.modeVote") }, content: "web.watchTogether.activity.modeVote"));
            mode.SelectedIndex = 0;
            const string policyKey = "watch_party.guest_control_policy";
            string? savedPolicy = null;
            try
            {
                var settings = await App.Services.GetRequiredService<SettingsApi>()
                    .GetContractEffectiveSettingsAsync(authority, [policyKey], ct: navigation?.Token ?? default);
                var value = settings.Settings.FirstOrDefault(entry => entry.Key == policyKey)?.Value;
                if (value is { ValueKind: System.Text.Json.JsonValueKind.String })
                    savedPolicy = value.Value.GetString();
                if (savedPolicy is not ("host_only" or "guest_play_pause")) savedPolicy = null;
            }
            catch { /* An unread fallback must never become a saved choice. */ }
            if (!Current()) return;
            bool? pauseChoice = null;
            var reflectingPolicy = false;
            var pause = new ToggleSwitch { Header = "Guests can pause", IsOn = savedPolicy == "guest_play_pause" };
            SiloPlayer.Controls.MediaItemCardActions.Localize(pause, header: "web.watchTogether.startSheet.allowPause");
            pause.Toggled += (_, _) => { if (!reflectingPolicy) pauseChoice = pause.IsOn; };
            var controls = MediaItemCardActions.Localize(new ComboBox { Header = "Playback controls", HorizontalAlignment = HorizontalAlignment.Stretch }, header: "watchParty.next.controls");
            controls.Items.Add(MediaItemCardActions.Localize(new ComboBoxItem { Content = "Use profile setting" }, content: "web.settings.library.profileDefault"));
            controls.Items.Add(MediaItemCardActions.Localize(new ComboBoxItem { Content = "Host only" }, content: "watchParty.next.hostOnly"));
            controls.Items.Add(MediaItemCardActions.Localize(new ComboBoxItem { Content = "Shared playback controls" }, content: "watchParty.next.sharedControls"));
            controls.SelectedIndex = 0;
            var policyNotice = new TextBlock { Text = savedPolicy == null ? "Saved guest controls could not be read. The room will use its saved policy unless you change this switch." : "", TextWrapping = TextWrapping.Wrap };
            var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = (Brush)Application.Current.Resources["ErrorBrush"], Visibility = Visibility.Collapsed };
            panel.Children.Add(mode);
            panel.Children.Add(capabilities.PartyUpgrades ? controls : pause);
            if (!capabilities.PartyUpgrades) panel.Children.Add(policyNotice);
            panel.Children.Add(error);
            var dialog = SiloPlayer.Controls.MediaItemCardActions.Localize(new ContentDialog { XamlRoot = XamlRoot, Title = "Start a party with this", Content = panel, PrimaryButtonText = "Create room", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary }, title: "web.watchTogether.startSheet.title", primaryButton: "web.watchTogether.hub.create", closeButton: "common.cancel");
            SiloPlayer.Controls.MediaItemCardActions.BindText(dialog, "Controls", _ =>
            {
                mode.Header = AppStrings.Get("web.watchTogether.startSheet.howToPick");
                targetChoice.Header = AppStrings.Get("web.watchTogether.startSheet.episode");
                pause.Header = AppStrings.Get("web.watchTogether.startSheet.allowPause");
                Localized.RefreshItems(mode);
            });
            var episodePicked = false;
            void OnEpisodeSelectionChanged(object sender, SelectionChangedEventArgs args)
            {
                // Assigning the current default is not a pick. Once the host picks, keep that choice.
                if (targetChoice.SelectedItem is ComboBoxItem choice && !ReferenceEquals(choice, defaultChoice)) episodePicked = true;
            }
            void AdoptPartyTarget()
            {
                // Once the room is being created, what was confirmed stands.
                if (!targetChoice.IsEnabled || episodePicked || EmbeddedPlayback is not { } playback) return;
                if (defaultTarget == playback.FirstUnwatched) return;
                var index = EpisodeRange.IndexOfRow(seasonEpisodes, playback.FirstUnwatched);
                defaultTarget = index >= 0 ? playback.FirstUnwatched : null;
                defaultChoice = index >= 0 ? (ComboBoxItem)targetChoice.Items[index] : null;
                targetChoice.SelectedItem = defaultChoice;
            }
            dialog.PrimaryButtonClick += async (_, args) =>
            {
                args.Cancel = true; var deferral = args.GetDeferral(); dialog.IsPrimaryButtonEnabled = false;
                pause.IsEnabled = controls.IsEnabled = false;
                mode.IsEnabled = targetChoice.IsEnabled = false;
                try
                {
                    if (!Current())
                    {
                        error.Text = "This title changed. Close this window and choose an episode again.";
                        error.Visibility = Visibility.Visible;
                        return;
                    }
                    // Confirmed together with this title: creating the room takes requests the page can move on during.
                    var pickedChoice = targetChoice.SelectedItem as ComboBoxItem;
                    var pickedEpisode = pickedChoice?.Tag as Episode;
                    target = defaultChoice is not null && ReferenceEquals(pickedChoice, defaultChoice)
                        ? defaultTarget : pickedEpisode?.ContentId ?? defaultTarget;
                    var confirmedFileId = target == item.ContentId && item.Type is ("movie" or "episode") ? _selectedVersion?.FileId : null;
                    var response = await api.CreateWatchTogetherRoomAsync(mode.SelectedIndex == 1 ? "vote" : "host_pick");
                    if (!client.IsCurrentContext(authority) || response.RoomAccessToken == null) return;
                    var share = capabilities.PartyUpgrades && controls.SelectedIndex == 2;
                    var policy = (capabilities.PartyUpgrades ? share : pause.IsOn) ? "guest_play_pause" : "host_only";
                    var applyPolicy = capabilities.PartyUpgrades ? controls.SelectedIndex > 0
                        : pauseChoice.HasValue && (response.Room.GuestControlPolicy != policy || savedPolicy != policy);
                    if (applyPolicy)
                    {
                        try
                        {
                            var updated = await api.UpdateWatchTogetherRoomPolicyAsync(authority, response.Room.RoomId, policy,
                                guestsCanSeek: capabilities.PartyUpgrades ? share : null);
                            if (!client.IsCurrentContext(authority)) return;
                            response.Room = updated.Room;
                            if (response.Room.GuestControlPolicy != policy || capabilities.PartyUpgrades && response.Room.GuestsCanSeek != share)
                                App.Services.GetRequiredService<ToastService>().Error("Room created. Guest controls could not be changed; the room shows its actual policy.");
                        }
                        catch
                        {
                            if (!client.IsCurrentContext(authority)) return;
                            App.Services.GetRequiredService<ToastService>().Error("Room created. Guest controls could not be changed; the room shows its actual policy.");
                        }
                    }
                    if (!client.IsCurrentContext(authority)) return;
                    // Reflect the server's actual result without turning this
                    // programmatic update into another explicit preference.
                    if (!capabilities.PartyUpgrades && savedPolicy == null && !pauseChoice.HasValue)
                        App.Services.GetRequiredService<ToastService>().Info(response.Room.GuestControlPolicy == "guest_play_pause" ? "Room created. Guests can pause." : "Room created. Only the host can pause.");
                    reflectingPolicy = true;
                    try { pause.IsOn = response.Room.GuestControlPolicy == "guest_play_pause"; }
                    finally { reflectingPolicy = false; }
                    var suggest = mode.SelectedIndex == 1;
                    var queued = false;
                    try
                    {
                        if (target != null && !OwnsAction(owner))
                            throw new InvalidOperationException("The page moved to another title while the room was created.");
                        if (target != null)
                            if (!suggest)
                            {
                                var staged = await api.StageWatchTogetherRoomItemAsync(response.Room.RoomId, target,
                                    confirmedFileId, libraryId);
                                response.Room = staged.Room;
                                response.RoomAccessToken = staged.RoomAccessToken ?? response.RoomAccessToken;
                                // A different resolved presentation needs its own catalog headline.
                                queued = staged.Room.SelectedContentId == target && staged.Room.SelectedLibraryId == libraryId;
                            }
                            else
                            {
                                var partyEpisode = pickedEpisode ?? detailRange;
                                var subtitle = PartyEpisodeSubtitle(item, partyEpisode);
                                await api.CreateWatchTogetherSuggestionAsync(response.Room.RoomId, response.RoomAccessToken,
                                    target, item.Type == "movie" ? "movie" : "episode",
                                    subtitle is not null && partyEpisode is not null ? partyEpisode.Title : item.Title,
                                    subtitle, item.PosterUrl);
                                queued = true;
                            }
                    }
                    catch { App.Services.GetRequiredService<ToastService>().Error("Room created. This title could not be queued; choose it from the room."); }
                    if (!client.IsCurrentContext(authority)) return;
                    await RecentPartyStore.RememberAsync(client, App.Services.GetRequiredService<AuthService>(), response);
                    if (!client.IsCurrentContext(authority)) return;
                    if (queued && target != null)
                    {
                        var chosen = pickedEpisode ?? detailRange;
                        await RecentPartyStore.SetTitleAsync(client, App.Services.GetRequiredService<AuthService>(),
                            response.Room.RoomId, response.RoomAccessToken!, target, libraryId, chosen == null ? DisplayTitle(item)
                                : $"{EpisodeLabels.Name(chosen.EpisodeNumber, chosen.Title)} · {EpisodeLabels.PartySubtitle(item.EpisodeLabels, chosen.AirDate, chosen.SeasonNumber, chosen.EpisodeNumber, EpisodeRange.End(chosen))}", suggest);
                    }
                    if (capabilities.PartyUpgrades && client.IsCurrentContext(authority))
                        WatchTogetherCoordinator.CopyInvite(response.Room);
                    args.Cancel = false;
                    DispatcherQueue.TryEnqueue(() => App.Services.GetRequiredService<NavigationService>().Navigate<WatchTogetherRoomPage>(new WatchTogetherRoomNavigationArgs { RoomId = response.Room.RoomId, RoomAccessToken = response.RoomAccessToken }));
                }
                catch (Exception ex) { SiloPlayer.Controls.MediaItemCardActions.BindText(error, "Text", element => element.Text = SiloPlayer.Controls.MediaItemCardActions.Problem(ex)); error.Visibility = Visibility.Visible; }
                finally
                {
                    dialog.IsPrimaryButtonEnabled = true;
                    controls.IsEnabled = pause.IsEnabled = mode.IsEnabled = targetChoice.IsEnabled = true;
                    if (args.Cancel) AdoptPartyTarget();
                    deferral.Complete();
                }
            };
            targetChoice.SelectionChanged += OnEpisodeSelectionChanged;
            _embeddedPlaybackChanged += AdoptPartyTarget;
            try
            {
                AdoptPartyTarget(); // The inventory may have arrived during the guest policy read.
                await dialog.ShowAsync();
            }
            finally
            {
                _embeddedPlaybackChanged -= AdoptPartyTarget;
                targetChoice.SelectionChanged -= OnEpisodeSelectionChanged;
            }
        }
        catch (Exception ex) { App.Services.GetRequiredService<ToastService>().Error(ex, SiloPlayer.Controls.MediaItemCardActions.Problem(ex)); }
    }

    /// <summary>
    /// Opens Edit Metadata on a fresh detail read (#4241), guarded by the visit, identity and
    /// authority. Shared by the generic More menu and the audiobook layout's curator menu.
    /// </summary>
    private async Task OpenFreshEditMetadataAsync(MediaItemDetail item, MenuFlyoutItem trigger)
    {
        var client = App.Services.GetRequiredService<SiloApiClient>();
        var authority = client.CaptureContext();
        var identity = client.CaptureIdentityContext();
        var auth = App.Services.GetRequiredService<AuthService>();
        var navigation = _navigationCts;
        if (navigation == null || !IsCurrentDetail(item.ContentId) || !AuthorizationPolicy.CanCurateMetadata(auth)) return;
        using var loading = CancellationTokenSource.CreateLinkedTokenSource(navigation.Token);
        loading.CancelAfter(TimeSpan.FromSeconds(30));
        bool IdentityCurrent() => ReferenceEquals(_navigationCts, navigation) && !navigation.IsCancellationRequested
            && IsCurrentDetail(item.ContentId) && client.IsCurrentIdentityContext(identity)
            && client.CaptureContext().AccessGeneration == authority.AccessGeneration && AuthorizationPolicy.CanCurateMetadata(auth);
        bool OwnerCurrent() => IdentityCurrent() && client.IsCurrentContext(authority);
        bool Current() => !loading.IsCancellationRequested && OwnerCurrent();
        void RetireRead() { if (!OwnerCurrent()) loading.Cancel(); }
        void DetachRead()
        {
            client.ContextInvalidated -= RetireRead;
            auth.UserChanged -= RetireRead; auth.LoggedOut -= RetireRead;
        }
        client.ContextInvalidated += RetireRead;
        auth.UserChanged += RetireRead; auth.LoggedOut += RetireRead;
        trigger.IsEnabled = false;
        var writeRevision = App.Services.GetRequiredService<MediaMaintenanceApi>().PendingWrites.Revision;
        // The editor shows the files of the library this page was opened in (official #6268).
        var libraryId = ViewModel.LibraryId;
        try
        {
            var detail = await App.Services.GetRequiredService<CatalogApi>().GetItemDetailAsync(item.ContentId, libraryId, loading.Token);
            if (!Current()) return;
            // Workspace preparation has a separate, non-fatal timeout. Keep visit cancellation.
            loading.CancelAfter(Timeout.InfiniteTimeSpan);
            var dialog = new SiloPlayer.Views.Dialogs.EditMetadataDialog(detail, writeRevision) { XamlRoot = XamlRoot, LibraryId = libraryId };
            dialog = await dialog.PrepareWorkspaceAsync(writeRevision, loading.Token);
            if (!Current()) return;
            DetachRead();
            await dialog.ShowAsync();
            if (dialog.HasSaved && IdentityCurrent())
            { await ViewModel.ReloadAsync(item.ContentId); if (IdentityCurrent()) UpdateUI(); }
        }
        catch (OperationCanceledException) when (!OwnerCurrent()) { }
        catch (Exception ex)
        {
            if (IdentityCurrent()) App.Services.GetRequiredService<Services.ToastService>().Error(ex, SiloPlayer.Controls.MediaItemCardActions.Problem(ex));
        }
        finally
        {
            DetachRead();
            trigger.IsEnabled = true;
        }
    }

    private void BuildMoreFlyout()
    {
        MoreFlyout.Items.Clear();
        var item = ViewModel.Item;
        if (item == null) return;
        var hasOverflowActions = false;
        if ((item.Type == "series" && ViewModel.Seasons.Sum(season => Math.Max(0, season.EpisodeCount)) > 1) ||
            (item.Type == "season" && (EmbeddedPlayback?.CanShuffle ?? ViewModel.Episodes.Count(episode => episode.Files.Count > 0) > 1)))
        {
            var shuffle = SiloPlayer.Controls.MediaItemCardActions.Localize(new MenuFlyoutItem { Text = "Shuffle" }, text: "web.detail.actions.shuffle");
            shuffle.Click += async (_, _) =>
            {
                if (!IsCurrentDetail(item.ContentId)) return;
                shuffle.IsEnabled = false;
                try { await App.Services.GetRequiredService<PlayerService>().StartShuffleAsync(new ShuffleScopeRequest(item.Type, item.ContentId), _navigationCts?.Token ?? default); }
                finally { shuffle.IsEnabled = true; }
            };
            MoreFlyout.Items.Add(shuffle); hasOverflowActions = true;
        }
        if (_tvViewport != null && ActualWidth < 1024 && item.Type != "audiobook")
        {
            if (item.Type != "season")
            {
                var favorite = SiloPlayer.Controls.MediaItemCardActions.BindText(new MenuFlyoutItem(), "Text", element => element.Text = ViewModel.IsFavorite ? SiloPlayer.Core.Localization.AppStrings.Get("web.detail.actions.removeFromFavorites") : SiloPlayer.Core.Localization.AppStrings.Get("web.detail.actions.addToFavorites"));
                favorite.Click += async (_, _) =>
                {
                    await ViewModel.ToggleFavoriteCommand.ExecuteAsync(null);
                    UpdateFavoriteButton(); BuildMoreFlyout();
                };
                MoreFlyout.Items.Add(favorite);
            }
            if (item.Type == "series")
            {
                MoreFlyout.Items.Add(BuildRateSubmenu());
            }
            hasOverflowActions = true;
        }
        if (ItemMaintenanceActionPolicy.CanEditDetail(
            AuthorizationPolicy.CanCurateMetadata(App.Services.GetRequiredService<AuthService>()), item.Type))
        {
            var edit = SiloPlayer.Controls.MediaItemCardActions.Localize(new MenuFlyoutItem { Text = "Edit Metadata", Icon = new FontIcon { Glyph = "\uE70F" } }, text: "web.detail.actions.editMetadata");
            edit.Click += async (_, _) => await OpenFreshEditMetadataAsync(item, edit);
            MoreFlyout.Items.Add(edit); hasOverflowActions = true;
        }
        if (item.Type is "movie" or "series" or "season" or "episode")
        {
            var party = SiloPlayer.Controls.MediaItemCardActions.Localize(new MenuFlyoutItem { Text = "Start a party with this", Icon = new FontIcon { Glyph = "\uE716" } }, text: "web.detail.actions.startWatchParty");
            party.Click += async (_, _) => await ShowStartPartyAsync();
            MoreFlyout.Items.Add(party);
            hasOverflowActions = true;
            var active = App.Services.GetRequiredService<WatchTogetherCoordinator>().ActiveRoom;
            if (active?.Room is { Phase: not "ended" } && active.RoomId != null && active.RoomToken != null)
            {
                var go = new MenuFlyoutItem { Text = "Go to live room" };
                go.Click += (_, _) => App.Services.GetRequiredService<NavigationService>().Navigate<WatchTogetherRoomPage>(new WatchTogetherRoomNavigationArgs { RoomId = active.RoomId, RoomAccessToken = active.RoomToken });
                MoreFlyout.Items.Add(go);
                // Without a known episode there is nothing to send to the room.
                var sendable = EmbeddedPlayback is not { FirstUnwatched: null };
                if (sendable && active.Capabilities.PartyUpgrades && active.IsHost && !active.IsVoteMode)
                {
                    var pick = new MenuFlyoutItem { Text = active.IsPlaying
                        ? AppStrings.Get("web.detail.actions.playInRoom", new Dictionary<string, object?> { ["code"] = active.DisplayCode }, $"Play in {active.DisplayCode}")
                        : AppStrings.Get("web.watchTogether.candidate.stageForRoom", fallback: "Stage it for the room") };
                    pick.Click += async (_, _) => await SendDetailToRoomAsync(active, suggest: false);
                    MoreFlyout.Items.Add(pick);
                }
                var suggest = new MenuFlyoutItem { Text = active.Capabilities.PartyUpgrades || !active.IsHost ? "Suggest this to live room" : "Stage this in live room" };
                suggest.Click += async (_, _) => await SendDetailToRoomAsync(active, active.Capabilities.PartyUpgrades ? true : null);
                if (sendable) MoreFlyout.Items.Add(suggest);
            }
        }


        if (item.Type.Equals("manga", StringComparison.OrdinalIgnoreCase))
        {
            var details = SiloPlayer.Controls.MediaItemCardActions.Localize(new MenuFlyoutItem
            {
                Text = "View Details",
                Icon = new FontIcon { Glyph = "\uE946" },
            }, text: "web.detail.manga.viewDetails");
            details.Click += async (_, _) => await ShowMangaDetailsDialogAsync();
            MoreFlyout.Items.Add(details);
            var mangaMaintenance = ItemMaintenanceActionPolicy.Resolve(
                AuthorizationPolicy.CanCurateMetadata(
                    App.Services.GetRequiredService<Core.Services.AuthService>()),
                item.Type);
            if (mangaMaintenance.CanRefreshMetadata)
            {
                MoreFlyout.Items.Add(new MenuFlyoutSeparator());
                var refresh = SiloPlayer.Controls.MediaItemCardActions.Localize(new MenuFlyoutItem { Text = "Refresh Metadata", Icon = new FontIcon { Glyph = "\uE72C" } }, text: "web.detail.actions.refreshMetadata");
                refresh.Click += async (_, _) => await ShowRefreshMetadataDialogAsync();
                MoreFlyout.Items.Add(refresh);
            }
            return;
        }

        if ((_watchDetail?.UserData != null ? _watchDetail.UserData.PositionSeconds : item.UserData?.PositionSeconds) is > 0)
        {
            var restart = SiloPlayer.Controls.MediaItemCardActions.Localize(new MenuFlyoutItem
            {
                Text = "Play from Beginning",
                Icon = new FontIcon { Glyph = "\uE777" },
            }, text: "web.detail.actions.playFromBeginning");
            restart.Click += (_, _) => PlayFromStart_Click(restart, new RoutedEventArgs());
            MoreFlyout.Items.Add(restart);
            hasOverflowActions = true;
        }

        if (MediaItemActionPolicy.CanResetProgress(item.Type, item.UserData?.PositionSeconds, true))
        {
            var reset = new MenuFlyoutItem { Text = "Reset Progress", Icon = new FontIcon { Glyph = "\uE777" }, Visibility = Visibility.Collapsed };
            reset.Click += async (_, _) =>
            {
                if (!reset.IsEnabled) return;
                reset.IsEnabled = false;
                var api = App.Services.GetRequiredService<CatalogApi>();
                var context = api.CaptureContext();
                var identity = api.CaptureIdentityContext();
                try
                {
                    await api.ClearResumePositionAsync(item.ContentId);
                    if (!api.IsCurrentContext(context) || !IsCurrentDetail(item.ContentId)) return;
                    App.Services.GetService<ItemDetailPrefetchCache>()?.Invalidate(item.ContentId);
                    WeakReferenceMessenger.Default.Send(new PlaybackProgressUpdated(item.ContentId, 0, item.UserData?.DurationSeconds ?? 0, item.UserData?.Played == true) { Identity = identity });
                    WeakReferenceMessenger.Default.Send(new MediaSurfaceChanged(MediaSurfaceChangeKind.PlaybackProgress, item.ContentId, item.SeriesId));
                    await ViewModel.ReloadAsync(item.ContentId);
                    if (api.IsCurrentContext(context) && IsCurrentDetail(item.ContentId)) UpdateUI();
                }
                catch (Exception ex) { App.Services.GetRequiredService<ToastService>().Error(ex, SiloPlayer.Controls.MediaItemCardActions.Problem(ex)); }
                finally { reset.IsEnabled = true; }
            };
            MoreFlyout.Items.Add(reset);
            _ = ConfigureResetProgressAsync(item, reset);
        }
        if (!MediaItemActionPolicy.CanAddToPersonalLists(item.Type) && ViewModel.IsFavorite)
        {
            var removeFavorite = SiloPlayer.Controls.MediaItemCardActions.Localize(new MenuFlyoutItem { Text = "Remove from Favorites", Icon = new FontIcon { Glyph = "\uEB52" } }, text: "web.detail.actions.removeFromFavorites");
            removeFavorite.Click += async (_, _) => { await ViewModel.ToggleFavoriteCommand.ExecuteAsync(null); BuildMoreFlyout(); };
            MoreFlyout.Items.Add(removeFavorite);
        }

        if (MediaItemActionPolicy.CanAddToPersonalLists(item.Type) || ViewModel.InWatchlist)
        {
            var wlItem = new MenuFlyoutItem
            {
                Text = ViewModel.InWatchlist ? "Remove from Watchlist" : "Add to Watchlist",
                Icon = new FontIcon { Glyph = ViewModel.InWatchlist ? "\uE73E" : "\uE710" },
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(wlItem, "watchlist");
            SiloPlayer.Controls.MediaItemCardActions.BindText(wlItem, "Text", element => element.Text = ViewModel.InWatchlist ? SiloPlayer.Core.Localization.AppStrings.Get("web.detail.actions.removeFromWatchlist") : SiloPlayer.Core.Localization.AppStrings.Get("web.detail.actions.addToWatchlist"));
            wlItem.Click += async (_, _) =>
            {
                await ViewModel.ToggleWatchlistCommand.ExecuteAsync(null);
                BuildMoreFlyout();
            };
            MoreFlyout.Items.Add(wlItem);
            hasOverflowActions = true;
        }

        if (item.Type is "movie" or "series" && item.UserState != null)
        {
            var catalog = App.Services.GetRequiredService<CatalogApi>();
            var context = catalog.CaptureContext();
            var card = new MediaItem { ContentId = item.ContentId, Type = item.Type,
                UserState = new() { NotInterested = item.UserState.NotInterested } };
            var interest = NotInterestedActions.CreateMenuItem(card);
            MoreFlyout.Items.Add(interest);
            hasOverflowActions = true;
            _ = NotInterestedActions.RefreshMenuItemAsync(interest, card, context);
        }

        if (item.Type == "series" && _requestSeasonsContentId == item.ContentId && int.TryParse(item.TmdbId, out var tmdbId))
        {
            var request = SiloPlayer.Controls.MediaItemCardActions.Localize(new MenuFlyoutItem { Text = "Request Seasons", Icon = new FontIcon { Glyph = "\uE710" } }, text: "web.detail.actions.requestSeasons");
            request.Click += async (_, _) => await RequestSeriesSeasonsAsync(item, tmdbId);
            MoreFlyout.Items.Add(request);
            hasOverflowActions = true;
        }

        if (item.Type is not ("season" or "episode"))
        {
            var addToCollection = SiloPlayer.Controls.MediaItemCardActions.Localize(new MenuFlyoutItem
            {
                Text = "Add to Collection",
                Icon = new FontIcon { Glyph = "\uE8B7" },
            }, text: "web.detail.actions.addToCollection");
            addToCollection.Click += async (_, _) => await ShowAddToCollectionDialogAsync();
            MoreFlyout.Items.Add(addToCollection);
        }

        if (_selectedVersion != null)
        {
            if (CanCurrentUserDownload())
            {
                var download = SiloPlayer.Controls.MediaItemCardActions.Localize(new MenuFlyoutItem
                {
                    Text = "Download",
                    Icon = new FontIcon { Glyph = "\uE896" },
                }, text: "web.detail.actions.download");
                download.Click += DownloadButton_Click;
                MoreFlyout.Items.Add(download);
                hasOverflowActions = true;
            }
        }

        if (CanCurrentUserDownload() && item.Type == "series")
        {
            var dlSeries = new MenuFlyoutItem { Text = "Download Series", Icon = new FontIcon { Glyph = "\uE896" } };
            dlSeries.Click += async (_, _) =>
            {
                if (!IsCurrentDetail(item.ContentId)) return;
                await ShowBatchDownloadDialogAsync(item.ContentId, null, item.Title);
            };
            MoreFlyout.Items.Add(dlSeries);
            hasOverflowActions = true;
        }

        if (CanCurrentUserDownload() && item.Type == "season" && !string.IsNullOrEmpty(item.SeriesId) && item.SeasonNumber.HasValue)
        {
            var dlSeason = new MenuFlyoutItem
            {
                Text = item.IsSpecials == true ? "Download Specials" : $"Download Season {item.SeasonNumber}",
                Icon = new FontIcon { Glyph = "\uE896" },
            };
            dlSeason.Click += async (_, _) =>
            {
                if (!IsCurrentDetail(item.ContentId)) return;
                await ShowBatchDownloadDialogAsync(item.SeriesId!, item.SeasonNumber ?? 0, item.SeriesTitle ?? item.Title);
            };
            MoreFlyout.Items.Add(dlSeason);
            hasOverflowActions = true;
        }

        var maintenance = ItemMaintenanceActionPolicy.Resolve(
            AuthorizationPolicy.CanCurateMetadata(
                App.Services.GetRequiredService<Core.Services.AuthService>()),
            item.Type);
        if (maintenance.CanMatch || maintenance.CanRefreshMetadata)
        {
            if (hasOverflowActions)
                MoreFlyout.Items.Add(new MenuFlyoutSeparator());

            if (maintenance.CanRefreshMetadata)
            {
                var refreshItem = SiloPlayer.Controls.MediaItemCardActions.Localize(new MenuFlyoutItem
                {
                    Text = "Refresh Metadata",
                    Icon = new FontIcon { Glyph = "\uE72C" },
                }, text: "web.detail.actions.refreshMetadata");
                refreshItem.Click += async (_, _) => await ShowRefreshMetadataDialogAsync();
                MoreFlyout.Items.Add(refreshItem);
            }

            if (maintenance.CanMatch)
            {
                var match = SiloPlayer.Controls.MediaItemCardActions.Localize(new MenuFlyoutItem
                {
                    Text = "Match Item",
                    Icon = new FontIcon { Glyph = "\uE721" },
                }, text: "web.detail.actions.matchItem");
                match.Click += MatchButton_Click;
                MoreFlyout.Items.Add(match);
            }
        }
        CompleteCurrentMediaMenu(item);
    }

    private async Task LoadSeriesRequestActionAsync(MediaItemDetail item, CancellationToken ct)
    {
        if (!int.TryParse(item.TmdbId, out var tmdbId)) return;
        await ReadDetailCompanionAsync(item, ct, async current =>
        {
            var api = App.Services.GetRequiredService<RequestsApi>();
            var status = await api.GetStatusAsync(ct);
            if (!current()) return false;
            if (!App.Services.GetRequiredService<RequestsApi>().DiscoveryAllowed || !status.RequestsEnabled || status.Allowed == false || !status.SeasonRequestsSupported || !status.MissingSeasonsRequestable) return true;
            var detail = await api.GetDetailAsync("series", tmdbId, ct);
            if (!current()) return false;
            if (detail.Request.Requestable && (detail.Seasons?.Any(RequestViewerPolicy.SeasonRequestable) ?? false))
            {
                _requestSeasonsContentId = item.ContentId;
                BuildMoreFlyout();
            }
            return true;
        });
    }

    private async Task RequestSeriesSeasonsAsync(MediaItemDetail item, int tmdbId)
    {
        var token = _navigationCts?.Token ?? CancellationToken.None;
        try
        {
            var api = App.Services.GetRequiredService<RequestsApi>();
            if (!api.SubmissionAllowed) return;
            var requestOwner = api.CaptureDiscoveryOwner();
            var detail = await api.GetDetailAsync("series", tmdbId, token);
            if (!IsCurrentDetail(item.ContentId) || token.IsCancellationRequested || !api.IsCurrentDiscoveryOwner(requestOwner)) return;
            var selected = await Dialogs.RequestSeasonsDialog.PickAsync(XamlRoot, detail, async seasons =>
            {
                if (!IsCurrentDetail(item.ContentId) || token.IsCancellationRequested || !api.IsCurrentDiscoveryOwner(requestOwner) || !api.SubmissionAllowed) throw new OperationCanceledException(token);
                await api.CreateAsync(new Core.Models.Requests.CreateMediaRequestInput { MediaType = "series", TmdbId = tmdbId, Title = detail.Title, Seasons = seasons }, token);
            });
            if (selected == null || !IsCurrentDetail(item.ContentId) || token.IsCancellationRequested || !api.IsCurrentDiscoveryOwner(requestOwner)) return;
            App.Services.GetRequiredService<ToastService>().Success("Season request submitted.");
            _requestSeasonsContentId = null;
            BuildMoreFlyout();
            await LoadSeriesRequestActionAsync(item, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { App.Services.GetRequiredService<ToastService>().Error(ex, SiloPlayer.Controls.MediaItemCardActions.Problem(ex, $"Season request failed: {ex.Message}")); }
    }

    private async Task ShowAddToCollectionDialogAsync()
    {
        var item = ViewModel.Item;
        if (item == null) return;
        var dialog = new Controls.AddToCollectionDialog(item.ContentId, DisplayTitle(item))
        {
            XamlRoot = XamlRoot,
        };
        dialog.MembershipChanged += () => { if (ReferenceEquals(item, ViewModel.Item)) _ = ViewModel.RefreshItemCollectionsAsync(); };
        await dialog.ShowAsync();
    }

    private async void AddCollectionButton_Click(object sender, RoutedEventArgs e)
        => await ShowAddToCollectionDialogAsync();

    private async Task ShowMangaDetailsDialogAsync()
    {
        var item = ViewModel.Item;
        if (item == null) return;
        await new Controls.MangaFilesDialog(item.ContentId, item.Title)
        {
            XamlRoot = XamlRoot,
        }.ShowAsync();
    }

    private async Task ShowMediaInfoDialogAsync(int? preferredFileId = null)
    {
        // More uses the catalog detail versions, as in the WebUI. The Media Locations
        // shortcut can also target a version from the watch detail used by that section.
        var source = preferredFileId.HasValue ? _watchDetail?.Versions : null;
        var versions = (source ?? ViewModel.Item?.Versions ?? [])
            .OrderByDescending(version => ResolutionRank(version.Resolution))
            .ToList();
        var selectedFileId = preferredFileId ?? _selectedVersion?.FileId;
        var initialFileId = (versions.Find(version => version.FileId == selectedFileId) ?? versions.FirstOrDefault())?.FileId;

        // The WebUI caps this sheet at 2xl but lets it contract with the
        // viewport. A fixed 560px native minimum clipped the labels and close
        // affordance in narrow snapped windows.
        var availableWidth = ActualWidth > 0 ? ActualWidth - 144 : 640;
        var dialogWidth = Math.Clamp(availableWidth, 300, 640);
        var availableHeight = ActualHeight > 0 ? ActualHeight * 0.65 : 680;
        var dialogHeight = Math.Clamp(availableHeight, 280, 680);
        var accessibility = App.Services.GetService<AccessibilityService>();
        var textScale = accessibility?.TextScaleFactor ?? 1;
        var body = new StackPanel { Spacing = 14, Width = dialogWidth };
        body.Children.Add(new TextBlock
        {
            Text = ViewModel.Item is { } shown ? DisplayTitle(shown) : _watchDetail?.Title ?? "",
            FontSize = 12 * textScale,
            Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        if (versions.Count == 0)
        {
            body.Children.Add(new Border
            {
                BorderBrush = (Brush)Application.Current.Resources["BorderBrush"],
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(16, 24, 16, 24),
                Child = SiloPlayer.Controls.MediaItemCardActions.Localize(new TextBlock
                {
                    Text = "No media files for this item.",
                    FontSize = 14 * textScale,
                    Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
                    HorizontalAlignment = HorizontalAlignment.Center,
                }, text: "web.detail.mediaInfo.noFiles"),
            });
        }
        else if (versions.Count == 1)
        {
            body.Children.Add(BuildMediaInfoSpecSheet(versions[0], textScale));
        }
        else
        {
            foreach (var version in versions)
            {
                var summary = BuildQualitySummary(version);
                if (string.IsNullOrWhiteSpace(summary))
                    summary = version.FileName ?? $"Version {versions.IndexOf(version) + 1}";
                var details = new List<string>();
                if (version.FileSize > 0) details.Add(FormatFileSize(version.FileSize));
                var sourceHint = ExtractReleaseHint(version.FileName);
                if (!string.IsNullOrWhiteSpace(sourceHint)) details.Add(sourceHint);
                var header = new StackPanel { Spacing = 2 };
                header.Children.Add(new TextBlock { Text = summary, FontSize = 13 * textScale, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
                if (details.Count > 0)
                    header.Children.Add(new TextBlock { Text = string.Join(" · ", details), FontSize = 11 * textScale, Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"] });
                body.Children.Add(new Expander
                {
                    Header = header,
                    Content = BuildMediaInfoSpecSheet(version, textScale),
                    IsExpanded = version.FileId == initialFileId,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                });
            }
        }

        var dialog = SiloPlayer.Controls.MediaItemCardActions.Localize(new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Media Info",
            Content = ScrollbarGutter.Reserve(new ScrollViewer { Content = body, MaxHeight = dialogHeight, HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled }),
            CloseButtonText = "Close",
        }, title: "web.detail.mediaInfo.title", closeButton: "web.ui.close");
        EditorDialogPresentation.Configure(dialog, dialogWidth + 32, new Thickness(16));
        dialog.Opened += (_, _) =>
        {
            foreach (var control in EditorDialogPresentation.Descendants<Control>(dialog).Where(control => control.Name is "Title" or "CloseButton"))
                accessibility?.ApplySaved(control);
        };
        await dialog.ShowAsync();
    }

    private StackPanel BuildMediaInfoSpecSheet(FileVersion version, double textScale)
    {
        var sheet = new StackPanel { Spacing = 16, Padding = new Thickness(0, 8, 0, 8) };
        void Refresh()
        {
            var canCurate = AuthorizationPolicy.CanCurateMetadata(App.Services.GetRequiredService<AuthService>());
            sheet.Children.Clear();
            AddMediaInfoSection(sheet, textScale, SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.section.general"),
            [
                (SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.row.container"), version.Container?.ToUpperInvariant()),
                (SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.row.fileSize"), version.FileSize > 0 ? FormatFileSize(version.FileSize) : null),
                (SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.row.duration"), version.Duration > 0 ? FormatDetailedDuration(version.Duration) : null),
                (SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.row.overallBitrate"), FormatMediaBitrate(version.Bitrate)),
                (SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.row.edition"), version.EditionRaw),
                (SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.row.added"), FormatMediaAdded(version.AddedAt)),
                (SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.row.filePath"), canCurate ? version.FilePath : null),
            ]);

            var videos = version.VideoTracks ?? [];
            for (var index = 0; index < videos.Count; index++)
            {
                var track = videos[index];
                AddMediaInfoSection(sheet, textScale, videos.Count > 1 ? SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.section.videoNumbered", new Dictionary<string, object?> { ["number"] = index + 1 }) : SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.video"),
                [
                    (SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.row.codec"), track.Codec?.ToUpperInvariant()),
                    (SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.row.profile"), track.Profile),
                    (SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.row.level"), FormatVideoLevel(track.Codec, track.Level)),
                    (SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.row.resolution"), track.Width > 0 && track.Height > 0 ? $"{track.Width}x{track.Height}" : null),
                    (SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.row.aspectRatio"), track.AspectRatio),
                    (SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.row.frameRateLabel"), string.IsNullOrWhiteSpace(track.FrameRate) ? null : SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.frameRate", new Dictionary<string, object?> { ["rate"] = track.FrameRate })),
                    (SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.row.bitrate"), FormatMediaBitrate(track.Bitrate)),
                    (SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.row.bitDepthLabel"), track.BitDepth > 0 ? SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.bitDepth", new Dictionary<string, object?> { ["depth"] = track.BitDepth }) : null),
                    (SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.row.pixelFormat"), track.PixelFormat),
                    (SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.row.chromaSubsampling"), FormatChromaSubsampling(track.PixelFormat)),
                    (SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.row.dynamicRange"), FormatTrackDynamicRange(track)),
                    (SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.row.colorPrimaries"), track.ColorPrimaries),
                    (SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.row.colorTransfer"), track.ColorTransfer),
                    (SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.row.colorSpace"), track.ColorSpace),
                    (SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.row.referenceFrames"), track.ReferenceFrames > 0 ? track.ReferenceFrames.ToString() : null),
                    (SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.row.scan"), track.Interlaced == true ? SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.interlaced") : SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.progressive")),
                ]);
            }

            var audioTracks = version.AudioTracks ?? [];
            for (var index = 0; index < audioTracks.Count; index++)
            {
                var track = audioTracks[index];
                AddMediaInfoSection(sheet, textScale, audioTracks.Count > 1 ? SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.section.audioNumbered", new Dictionary<string, object?> { ["number"] = index + 1 }) : SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.audio"),
                [
                    (SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.row.titleLabel"), !string.IsNullOrWhiteSpace(track.Title) ? track.Title : track.EmbeddedTitle),
                    (SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.row.language"), string.IsNullOrWhiteSpace(track.Language) ? null : MediaLanguageCatalog.Label(track.Language)),
                    (SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.row.codec"), NormalizeAudioCodec(track.Codec, null)),
                    (SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.row.profile"), track.Profile),
                    (SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.row.layout"), track.Layout),
                    (SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.row.channels"), FormatMediaChannels(track.Channels)),
                    (SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.row.bitrate"), FormatMediaBitrate(track.Bitrate)),
                    (SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.row.sampleRate"), track.SampleRate > 0 ? SiloPlayer.Core.Localization.AppStrings.Get("web.common.format.sampleRate", new Dictionary<string, object?> { ["rate"] = track.SampleRate.Value.ToString("N0", SiloPlayer.Core.Localization.AppStrings.FormatCulture) }) : null),
                    (SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.row.bitDepthLabel"), track.BitDepth > 0 ? SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.bitDepth", new Dictionary<string, object?> { ["depth"] = track.BitDepth }) : null),
                    (SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.row.defaultLabel"), track.Default ? SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.yes") : null),
                ]);
            }

            var subtitleTracks = version.SubtitleTracks ?? [];
            for (var index = 0; index < subtitleTracks.Count; index++)
            {
                var track = subtitleTracks[index];
                AddMediaInfoSection(sheet, textScale, subtitleTracks.Count > 1 ? SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.section.subtitleNumbered", new Dictionary<string, object?> { ["number"] = index + 1 }) : SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.subtitle"),
                [
                    (SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.row.titleLabel"), !string.IsNullOrWhiteSpace(track.Title) ? track.Title : track.EmbeddedTitle),
                    (SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.row.language"), string.IsNullOrWhiteSpace(track.Language) ? null : MediaLanguageCatalog.Label(track.Language)),
                    (SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.row.format"), track.Codec?.ToUpperInvariant()),
                    (SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.row.source"), track.External == true ? SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.external") : SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.embedded")),
                    (SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.row.file"), canCurate && track.External == true ? track.FileName : null),
                    (SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.row.resolution"), track.Resolution),
                    (SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.row.forcedLabel"), track.Forced == true ? SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.yes") : null),
                    (SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.row.defaultLabel"), track.Default == true ? SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.yes") : null),
                    (SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.row.hearingImpaired"), track.HearingImpaired == true ? SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.yes") : null),
                ]);
            }
            }
        SiloPlayer.Controls.MediaItemCardActions.BindText(sheet, "Specs", _ => Refresh());
        return sheet;
    }

    private static void AddMediaInfoSection(StackPanel sheet, double textScale, string title, IEnumerable<(string Label, string? Value)> candidates)
    {
        var rows = candidates.Where(row => !string.IsNullOrWhiteSpace(row.Value)).ToList();
        if (rows.Count == 0) return;
        var section = new StackPanel { Spacing = 6 };
        section.Children.Add(new TextBlock { Text = title.ToUpperInvariant(), FontSize = 10 * textScale, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, CharacterSpacing = 80, Foreground = (Brush)Application.Current.Resources["TertiaryTextBrush"] });
        var rowStack = new StackPanel();
        for (var index = 0; index < rows.Count; index++)
        {
            var row = new Grid { ColumnSpacing = 20, Padding = new Thickness(12, 7, 12, 7) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(new TextBlock { Text = rows[index].Label, FontSize = 12 * textScale, Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"] });
            var value = new TextBlock { Text = rows[index].Value, FontSize = 12 * textScale, TextAlignment = TextAlignment.Right, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, HorizontalAlignment = HorizontalAlignment.Right };
            Grid.SetColumn(value, 1);
            row.Children.Add(value);
            if (index < rows.Count - 1)
            {
                row.BorderBrush = (Brush)Application.Current.Resources["BorderBrush"];
                row.BorderThickness = new Thickness(0, 0, 0, 1);
            }
            rowStack.Children.Add(row);
        }
        section.Children.Add(new Border { BorderBrush = (Brush)Application.Current.Resources["BorderBrush"], BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Background = (Brush)Application.Current.Resources["SurfaceBrush"], Child = rowStack });
        sheet.Children.Add(section);
    }

    private static string? FormatMediaAdded(string? value) => DateTimeOffset.TryParse(value, out var added) ? DateTimeDisplay.FormatDateTime(added) : null;
    private static string? FormatMediaBitrate(int? bitrate) => bitrate > 0 ? bitrate >= 1_000_000 ? $"{bitrate.Value / 1_000_000d:0.##} Mbps" : $"{bitrate.Value / 1_000d:0} kbps" : null;

    private static string FormatDetailedDuration(double seconds)
    {
        var total = Math.Max(0, (int)Math.Floor(seconds));
        var hours = total / 3600;
        var minutes = total % 3600 / 60;
        var remainder = total % 60;
        return hours > 0 ? $"{hours}h {minutes}m {remainder}s" : minutes > 0 ? $"{minutes}m {remainder}s" : $"{remainder}s";
    }

    private static string? FormatMediaChannels(int? channels) => channels switch
    {
        8 => "7.1",
        6 => "5.1",
        2 => SiloPlayer.Core.Localization.AppStrings.Get("web.common.format.channels.stereo"),
        > 0 => $"{channels} ch",
        _ => null
    };

    private static string? FormatChromaSubsampling(string? pixelFormat)
    {
        var value = pixelFormat?.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (value.Contains("444")) return "4:4:4";
        if (value.Contains("440")) return "4:4:0";
        if (value.Contains("422")) return "4:2:2";
        if (value.Contains("420") || value.StartsWith("nv12") || value.StartsWith("nv21") || value.StartsWith("p010") || value.StartsWith("p016")) return "4:2:0";
        if (value.Contains("411")) return "4:1:1";
        if (value.Contains("410")) return "4:1:0";
        return null;
    }

    private static string? FormatVideoLevel(string? codec, int? level)
    {
        if (level is null or <= 0) return null;
        var normalized = codec?.ToLowerInvariant() ?? "";
        if (normalized.Contains("av1"))
            return $"{2 + (level.Value >> 2)}.{level.Value & 3}";
        var value = normalized.Contains("hevc") || normalized.Contains("h265") || normalized.Contains("265")
            ? level.Value / 30d
            : normalized.Contains("avc") || normalized.Contains("h264") || normalized.Contains("264")
                ? level.Value / 10d
                : level.Value;
        return Math.Abs(value - Math.Round(value)) < 0.001 ? Math.Round(value).ToString("0", SiloPlayer.Core.Localization.AppStrings.FormatCulture) : value.ToString("0.0", SiloPlayer.Core.Localization.AppStrings.FormatCulture);
    }

    private static readonly Dictionary<int, string> DolbyVisionCompatibilityLabels = new()
    {
        [1] = "HDR10",
        [2] = "SDR",
        [4] = "HLG",
        [6] = "HDR10",
    };

    private static readonly Dictionary<string, string> DolbyVisionRangeTypeDetails = new(StringComparer.Ordinal)
    {
        ["DOVIWithEL"] = "EL",
        ["DOVIWithELHDR10Plus"] = "EL",
        ["DOVIWithHDR10"] = "HDR10 compatible",
        ["DOVIWithHDR10Plus"] = "HDR10 compatible",
        ["DOVIWithSDR"] = "SDR compatible",
        ["DOVIWithHLG"] = "HLG compatible",
    };

    private static readonly Dictionary<string, string> VideoRangeTypeLabels = new(StringComparer.Ordinal)
    {
        ["SDR"] = "SDR",
        ["HDR10"] = "HDR10",
        ["HDR10Plus"] = "HDR10+",
        ["HLG"] = "HLG",
        ["DOVI"] = "Dolby Vision",
        ["DOVIWithEL"] = "Dolby Vision (with EL)",
        ["DOVIWithELHDR10Plus"] = "Dolby Vision (with EL) · HDR10+",
        ["DOVIWithHDR10"] = "Dolby Vision (HDR10 compatible)",
        ["DOVIWithHDR10Plus"] = "Dolby Vision · HDR10+",
        ["DOVIWithHLG"] = "Dolby Vision (HLG compatible)",
        ["DOVIWithSDR"] = "Dolby Vision (SDR compatible)",
    };

    private static string? FormatTrackDynamicRange(VersionVideoTrack track)
    {
        var dolbyVision = FormatDolbyVisionLabel(track);
        if (!string.IsNullOrWhiteSpace(dolbyVision))
            return AppendHdr10Plus(dolbyVision, track.Hdr10Plus);

        var rangeType = track.VideoRangeType?.Trim();
        if (!string.IsNullOrWhiteSpace(rangeType))
        {
            var label = VideoRangeTypeLabels.TryGetValue(rangeType, out var mapped)
                ? mapped
                : rangeType;
            return AppendHdr10Plus(label, track.Hdr10Plus);
        }

        if (track.Hdr10Plus == true) return "HDR10+";
        return track.VideoRange;
    }

    private static string? FormatDolbyVisionLabel(VersionVideoTrack track)
    {
        var raw = track.DolbyVision?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(raw) && track.DvProfile is null)
            return null;

        var baseLabel = !string.IsNullOrWhiteSpace(raw)
            ? (raw.StartsWith("Dolby Vision", StringComparison.OrdinalIgnoreCase) ? raw : $"Dolby Vision {raw}")
            : $"Dolby Vision Profile {track.DvProfile}";

        var details = new List<string>();
        if (track.DvBlCompatId is int compatId
            && DolbyVisionCompatibilityLabels.TryGetValue(compatId, out var compatibility))
        {
            details.Add($"{compatibility} compatible");
        }
        if (track.DvElPresent == true)
            details.Add("EL");

        if (details.Count == 0
            && !string.IsNullOrWhiteSpace(track.VideoRangeType)
            && DolbyVisionRangeTypeDetails.TryGetValue(track.VideoRangeType.Trim(), out var rangeDetail))
        {
            details.Add(rangeDetail);
        }

        return details.Count > 0 ? $"{baseLabel} ({string.Join(", ", details)})" : baseLabel;
    }

    private static string AppendHdr10Plus(string label, bool? hdr10Plus)
    {
        return hdr10Plus == true && !label.Contains("HDR10+", StringComparison.Ordinal)
            ? $"{label} · HDR10+"
            : label;
    }

    // ShowRefreshMetadataDialogAsync and its job follow: ItemDetailPage.ServerRefresh.cs.

    private async void FavoriteButton_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.ToggleFavoriteCommand.ExecuteAsync(null);
        UpdateFavoriteButton();
    }

    // ===== Download =====

    private static bool CanCurrentUserDownload()
        => App.Services.GetRequiredService<AuthService>().CurrentUser?.DownloadAllowed == true;

    private async void DownloadButton_Click(object sender, RoutedEventArgs e)
    {
        var item = ViewModel.Item;
        if (item == null || item.Versions.Count == 0 || !CanCurrentUserDownload()) return;

        var files = DetailVersionRanking.DownloadFiles(_selectedVersion, _watchDetail?.PlaybackVariants ?? item.PlaybackVariants, _detailVersions.Quality);
        if (files.Count > 0) await ShowDownloadDialogAsync(DisplayTitle(item), files, preserveOrder: true);
    }

    private CancellationTokenSource? _directDownloadAttempt;

    private Task ShowDownloadDialogAsync(string title, IReadOnlyCollection<FileVersion> versions, bool preserveOrder = false)
        => ShowDirectDownloadPickerAsync(title, versions, preserveOrder, PickDirectDownloadPathAsync);

    private async Task ShowDirectDownloadPickerAsync(string title, IReadOnlyCollection<FileVersion> versions,
        bool preserveOrder, Func<FileVersion, string, Task<string?>> pickPath)
    {
        if (_directDownloadAttempt != null || _navigationCts is not { } navigation ||
            ViewModel.Item is not { } item || !IsCurrentDetail(item.ContentId) || XamlRoot == null) return;
        var client = App.Services.GetRequiredService<SiloApiClient>();
        var identity = client.CaptureIdentityContext();
        var auth = App.Services.GetRequiredService<AuthService>();
        var userId = auth.CurrentUser?.Id;
        var contentId = _currentContentId;
        var library = ViewModel.LibraryId;
        // The visit owns the choices, not a transfer already accepted by the viewer.
        // Reconnect and access refreshes can replace the whole page during a save.
        using var owner = new CancellationTokenSource();
        var ct = owner.Token;
        var transferring = false;
        // The commit guard also runs on the transfer thread. Only read managed state here.
        bool SameViewer() => auth.CurrentUser?.Id == userId && client.IsCurrentIdentityContext(identity);
        bool TransferCurrent() => !ct.IsCancellationRequested && ReferenceEquals(_directDownloadAttempt, owner)
            && auth.CurrentUser?.DownloadAllowed == true && SameViewer();
        bool Current() => TransferCurrent() && (transferring ||
            (!navigation.IsCancellationRequested && ReferenceEquals(_navigationCts, navigation) && _currentContentId == contentId
            && ReferenceEquals(ViewModel.Item, item) && ViewModel.LibraryId == library));
        void EnsureCurrent()
        {
            if (!TransferCurrent()) throw new OperationCanceledException(ct);
        }

        async Task<bool> SaveDirectDownloadAsync(FileVersion version)
        {
            var toast = App.Services.GetRequiredService<Services.ToastService>();
            string? destination = null;
            try
            {
                destination = await pickPath(version, title);
                // Capture before checking the picker identity. The bound request then
                // rejects any switch between that check and taking the headers.
                var context = client.CaptureContext();
                if (destination == null || !Current()) return false;
                transferring = true;
                var path = DownloadsApi.GetDirectDownloadPath(version.FileId);
                var http = App.Services.GetRequiredService<HttpClient>();
                using var request = client.CreateAuthenticatedRequest(context, HttpMethod.Get, path);
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                EnsureCurrent();
                await DownloadFileTransfer.SaveAsync(response, destination, ct, EnsureCurrent, version.FileSize);
                if (!Current()) return false;
                toast.Success("Download saved");
                return true;
            }
            catch (Exception ex)
            {
                if (Current() || (ex is DownloadCleanupException && SameViewer()))
                    toast.Error(ex, destination == null ? SiloPlayer.Controls.MediaItemCardActions.Problem(ex)
                        : DownloadFileTransfer.GetDirectSaveErrorMessage(ex) + DownloadFileTransfer.GetEmptyDestinationNotice(destination));
                else if (transferring && SameViewer() && auth.CurrentUser?.DownloadAllowed != true)
                    toast.Warning("Save canceled: you no longer have permission to download this file."
                        + DownloadFileTransfer.GetEmptyDestinationNotice(destination));
                return false;
            }
            finally { transferring = false; }
        }

        var dialog = SiloPlayer.Controls.MediaItemCardActions.Localize(new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = $"Download: {title}",
            CloseButtonText = "Cancel",
        }, closeButton: "common.cancel");
        SiloPlayer.Controls.MediaItemCardActions.BindText(dialog, "Title", element => element.Title = AppStrings.Get("web.downloads.versionPicker.titleWithName", new Dictionary<string, object?> { ["title"] = title }));
        var content = new StackPanel { Width = 410, Spacing = 10 };
        content.Children.Add(SiloPlayer.Controls.MediaItemCardActions.Localize(new TextBlock
        {
            Text = "Choose a file to download. Make sure you have enough disk space.",
            FontSize = 12,
            Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
            TextWrapping = TextWrapping.Wrap,
        }, text: "web.downloads.versionPicker.description"));
        var versionButtons = new List<Button>();
        var downloadInProgress = false;
        IEnumerable<FileVersion> choices = preserveOrder ? versions : versions.OrderByDescending(version => ResolutionRank(version.Resolution)).ThenByDescending(version => version.Bitrate);
        foreach (var version in choices)
        {
            var quality = BuildQualitySummary(version);
            var versionButton = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Background = (Brush)Application.Current.Resources["SurfaceBrush"],
                BorderBrush = (Brush)Application.Current.Resources["BorderBrush"],
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(14, 11, 14, 11),
            };
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var iconHost = new Border
            {
                Width = 36,
                Height = 36,
                CornerRadius = new CornerRadius(18),
                Background = (Brush)Application.Current.Resources["SidebarAccentBrush"],
                Child = new FontIcon { Glyph = "\uE896", FontSize = 15, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
            };
            row.Children.Add(iconHost);
            var labels = new StackPanel { Spacing = 2 };
            labels.Children.Add(new TextBlock { Text = string.IsNullOrWhiteSpace(quality) ? version.FileName ?? "Media file" : quality, FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            if (version.FileSize > 0)
                labels.Children.Add(new TextBlock { Text = FormatFileSize(version.FileSize), FontSize = 11, Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"] });
            Grid.SetColumn(labels, 1);
            row.Children.Add(labels);
            versionButton.Content = row;
            versionButtons.Add(versionButton);
            var selected = version;
            versionButton.Click += async (_, _) =>
            {
                if (downloadInProgress) return;
                if (!Current()) { dialog.Hide(); return; }
                downloadInProgress = true;
                foreach (var button in versionButtons) button.IsEnabled = false;
                iconHost.Child = new ProgressRing
                {
                    IsActive = true,
                    Width = 16,
                    Height = 16,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                var saved = await SaveDirectDownloadAsync(selected);
                if (ct.IsCancellationRequested) return;
                if (saved || !Current())
                {
                    dialog.Hide();
                    return;
                }

                iconHost.Child = new FontIcon
                {
                    Glyph = "\uE896",
                    FontSize = 15,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                foreach (var button in versionButtons) button.IsEnabled = true;
                downloadInProgress = false;
            };
            content.Children.Add(versionButton);
        }
        if (versions.Count > 1)
            content.Children.Add(SiloPlayer.Controls.MediaItemCardActions.Localize(new TextBlock { Text = "Larger files require more storage space.", FontSize = 11, Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"] }, text: "web.downloads.versionPicker.sizeNote"));
        dialog.Content = content;
        var dispatcher = DispatcherQueue;
        void Retire() => dispatcher.TryEnqueue(() =>
        {
            if (ReferenceEquals(_directDownloadAttempt, owner) && !Current())
            {
                owner.Cancel();
                dialog.Hide();
            }
        });
        dialog.Closing += (_, _) => owner.Cancel();
        var window = App.MainWindowInstance;
        void OnWindowClosed(object sender, WindowEventArgs args) => owner.Cancel();
        if (window != null) window.Closed += OnWindowClosed;
        _directDownloadAttempt = owner;
        auth.UserChanged += Retire; auth.ProfileChanged += Retire; auth.LoggedOut += Retire;
        auth.ProfileVerificationRequired += Retire; client.ServerChanged += Retire;
        using var retirement = navigation.Token.Register(Retire);
        try { if (Current()) await dialog.ShowAsync(); }
        finally
        {
            if (window != null) window.Closed -= OnWindowClosed;
            auth.UserChanged -= Retire; auth.ProfileChanged -= Retire; auth.LoggedOut -= Retire;
            auth.ProfileVerificationRequired -= Retire; client.ServerChanged -= Retire;
            owner.Cancel();
            _directDownloadAttempt = null;
        }
    }

    private static Windows.Storage.Pickers.FileSavePicker CreateDirectDownloadPicker(FileVersion version, string title)
    {
        var fallbackExtension = string.IsNullOrWhiteSpace(version.Container) ? "mkv" : version.Container;
        var suggestion = DownloadFileTransfer.GetSaveFileSuggestion(version.FileName, title, fallbackExtension,
            fallbackIsStem: true);
        var picker = new Windows.Storage.Pickers.FileSavePicker { SuggestedFileName = suggestion.FileName };
        picker.FileTypeChoices.Add("Media file", [suggestion.Extension]);
        return picker;
    }

    private static async Task<string?> PickDirectDownloadPathAsync(FileVersion version, string title)
    {
        var picker = CreateDirectDownloadPicker(version, title);
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindowInstance!);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
        return (await picker.PickSaveFileAsync())?.Path;
    }

    // ===== Match (admin) =====

    private async void MatchButton_Click(object sender, RoutedEventArgs e)
    {
        var item = ViewModel.Item;
        if (item == null) return;

        // Pass the loaded watch-detail versions so the dialog can show on-disk
        // paths (webui parity — admin/media-locations). Watch detail is the
        // source of file_path/file_name; if it hasn't loaded yet, fall back to
        // the item-detail versions which may lack file_path for non-admins.
        var versions = _watchDetail?.Versions ?? item.Versions;
        var client = App.Services.GetRequiredService<SiloApiClient>(); var context = client.CaptureContext();
        var auth = App.Services.GetRequiredService<AuthService>(); var session = auth.SessionGeneration; var userId = auth.CurrentUser?.Id;
        var libraryId = ViewModel.LibraryId; var token = _navigationCts?.Token ?? default;
        bool Current() => !token.IsCancellationRequested && client.IsCurrentContext(context) && auth.SessionGeneration == session
            && auth.CurrentUser?.Id == userId && AuthorizationPolicy.CanCurateMetadata(auth) && IsCurrentDetail(item.ContentId) && ViewModel.LibraryId == libraryId;
        var dialog = new MatchItemDialog(
            item.ContentId,
            item.Title,
            item.Year > 0 ? item.Year : null,
            item.Type,
            libraryId: libraryId,
            versions: versions,
            folderPaths: item.FolderPaths,
            seriesId: item.SeriesId)
        {
            XamlRoot = this.XamlRoot
        };

        dialog.BindNavigation(token);
        if (!Current()) return;
        await dialog.ShowAsync();
        if (dialog.HasAppliedMatch)
        {
            if (!Current()) return;
            await CompleteAppliedMatchAsync(item, dialog.AppliedContentId, Current);
        }
    }

    private async Task CompleteAppliedMatchAsync(MediaItemDetail item, string? replacement, Func<bool>? current = null)
    {
        if (current?.Invoke() == false) return;
        if (replacement != null && replacement != item.ContentId)
        {
            if (_currentContentId == item.ContentId)
                App.Services.GetRequiredService<NavigationService>().NavigateReplacingCurrentEntry<ItemDetailPage>(MediaNavigationContext.Detail(replacement, ViewModel.LibraryId));
            return;
        }
        if (_currentContentId != item.ContentId) return;
        await ViewModel.ReloadAfterMatchAsync(item.ContentId);
        if (current?.Invoke() == false) return;
        UpdateUI();
    }

    // ===== Media Locations (permission-gated read-only detail) =====
    //
    // Mirrors web/src/components/MediaLocations.tsx. Shows folder/filename
    // for each version with a quality summary header and a copy-full-path
    // button. The server permission contract determines whether this detail is
    // available; it is not a desktop administration surface.

    private void BuildMediaLocationsSection(bool canCurateMetadata, List<SiloPlayer.Core.Models.Playback.FileVersion>? versions)
    {
        MediaLocationsPanel.Children.Clear();
        var isEbook = ViewModel.Item?.Type.Equals("ebook", StringComparison.OrdinalIgnoreCase) == true;
        // EbookContent lists its files for everyone, with "No ebook files found." when there are none.
        if ((!canCurateMetadata && !isEbook) || versions == null || (versions.Count == 0 && !isEbook))
        {
            MediaLocationsSection.Visibility = Visibility.Collapsed;
            return;
        }

        // Order: resolution desc → HDR first → fileId asc (matches web sort).
        var ordered = versions
            .Where(v => !string.IsNullOrWhiteSpace(v.FilePath))
            .OrderByDescending(v => ResolutionScore(v.Resolution))
            .ThenByDescending(v => v.Hdr)
            .ThenBy(v => v.FileId)
            .ToList();

        if (ordered.Count == 0)
        {
            if (ViewModel.Item?.Type.Equals("ebook", StringComparison.OrdinalIgnoreCase) == true)
            {
                MediaLocationsPanel.Children.Add(SiloPlayer.Controls.MediaItemCardActions.Localize(new TextBlock
                {
                    Text = "No ebook files found.",
                    Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
                    FontSize = 13,
                }, text: "web.detail.ebook.noFiles"));
                MediaLocationsSection.Visibility = Visibility.Visible;
            }
            else
            {
                MediaLocationsSection.Visibility = Visibility.Collapsed;
            }
            return;
        }

        MediaLocationsSection.Visibility = Visibility.Visible;
        int index = 0;
        foreach (var version in ordered)
        {
            index++;
            MediaLocationsPanel.Children.Add(BuildMediaLocationRow(version, index));
        }
    }

    private Border BuildMediaLocationRow(SiloPlayer.Core.Models.Playback.FileVersion version, int index)
    {
        var (folderName, folderPath, fileName) = SplitMediaPath(version.FilePath!, version.FileName);

        var card = new Border
        {
            Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SurfaceBrush"],
            BorderBrush = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["BorderBrush"],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 10, 10, 10),
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var textStack = new StackPanel { Spacing = 4 };
        // Version label (quality summary).
        var isEbook = ViewModel.Item?.Type.Equals("ebook", StringComparison.OrdinalIgnoreCase) == true;
        var versionLabel = isEbook
            ? BuildEbookVersionSummary(version)
            : BuildVersionQualitySummary(version) ?? $"Version {index}";
        textStack.Children.Add(new TextBlock
        {
            Text = versionLabel,
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["PrimaryTextBrush"],
        });

        // Folder/ filename in mono. The path reads left to right; the folder and file names are isolated, so each reads in its own
        // direction and two Arabic names can't trade places (official #5639): left-to-right marks hold the slash between them.
        var pathRow = new TextBlock
        {
            FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"),
            FontSize = 12,
            TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
            FlowDirection = FlowDirection.LeftToRight,
        };
        if (!string.IsNullOrEmpty(folderName))
        {
            var folderRun = new Microsoft.UI.Xaml.Documents.Run
            {
                Text = SiloPlayer.Core.Services.Admin.AdminPathText.Folder(folderName) + SiloPlayer.Core.Services.Admin.AdminPathText.LeftToRightMark,
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SecondaryTextBrush"],
            };
            pathRow.Inlines.Add(folderRun);
            // The official 4px me-1 gap after the folder's slash: the slash's own tracking (333/1000 em is 4px at 12px), not a space
            // character, which measures 7px in this monospace row.
            pathRow.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run
            {
                Text = "/", CharacterSpacing = 333,
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SecondaryTextBrush"],
            });
            ToolTipService.SetToolTip(pathRow, folderPath);
        }
        pathRow.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run
        {
            Text = SiloPlayer.Core.Services.Admin.AdminPathText.LeftToRightMark + SiloPlayer.Core.Services.Admin.AdminPathText.Folder(fileName),
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["PrimaryTextBrush"],
        });
        textStack.Children.Add(pathRow);
        Grid.SetColumn(textStack, 0);
        grid.Children.Add(textStack);

        var locationActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Top,
        };

        if (!isEbook)
        {
            var infoBtn = new Button
            {
                Width = 28, Height = 28, Padding = new Thickness(0),
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(6),
                Content = new FontIcon { Glyph = "\uE946", FontSize = 13 },
            };
            MediaItemCardActions.Localize(infoBtn, toolTip: "web.item.locations.viewMediaInfo");
            MediaItemCardActions.BindText(infoBtn, "Name", element => AutomationProperties.SetName(element, SiloPlayer.Core.Localization.AppStrings.Get("web.item.locations.viewMediaInfoFor", new Dictionary<string, object?> { ["file"] = fileName })));
            infoBtn.Click += async (_, _) => await ShowMediaInfoDialogAsync(version.FileId);
            locationActions.Children.Add(infoBtn);
        }

        // Copy folder path button.
        if (!string.IsNullOrEmpty(folderPath))
        {
            var copyBtn = new Button
            {
                Width = 28, Height = 28, Padding = new Thickness(0),
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(6),
                VerticalAlignment = VerticalAlignment.Top,
                Content = new FontIcon { Glyph = "\uE8C8", FontSize = 13 }, // Copy
            };
            MediaItemCardActions.Localize(copyBtn, toolTip: "web.item.locations.copyFolderPath");
            MediaItemCardActions.BindText(copyBtn, "Name", element => AutomationProperties.SetName(element, SiloPlayer.Core.Localization.AppStrings.Get("web.item.locations.copyFolderPathFor", new Dictionary<string, object?> { ["file"] = fileName })));
            copyBtn.Click += (_, _) =>
            {
                var pkg = new Windows.ApplicationModel.DataTransfer.DataPackage();
                pkg.SetText(folderPath);
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(pkg);
            };
            locationActions.Children.Add(copyBtn);
        }

        Grid.SetColumn(locationActions, 1);
        grid.Children.Add(locationActions);

        card.Child = grid;
        return card;
    }

    private static (string folderName, string folderPath, string fileName) SplitMediaPath(
        string filePath, string? fallbackName)
    {
        var slash = Math.Max(filePath.LastIndexOf('/'), filePath.LastIndexOf('\\'));
        if (slash < 0)
        {
            var name = !string.IsNullOrWhiteSpace(fallbackName) ? fallbackName!.Trim() : filePath.Trim();
            return ("", "", name);
        }
        var folder = filePath[..slash];
        var file = slash + 1 < filePath.Length ? filePath[(slash + 1)..] : (fallbackName?.Trim() ?? "Unknown file");
        var segments = folder.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
        var folderName = segments.Length > 0 ? segments[^1] : (string.IsNullOrEmpty(folder) ? "/" : folder);
        return (folderName, folder, file);
    }

    private static int ResolutionScore(string? resolution)
    {
        return (resolution?.ToLowerInvariant()) switch
        {
            "2160p" or "4k" => 4000,
            "1080p" => 1080,
            "720p" => 720,
            "480p" => 480,
            _ => 0,
        };
    }

    private static string? BuildVersionQualitySummary(SiloPlayer.Core.Models.Playback.FileVersion v)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(v.Resolution)) parts.Add(v.Resolution);
        if (!string.IsNullOrWhiteSpace(v.CodecVideo)) parts.Add(v.CodecVideo.ToUpperInvariant());
        var rangeLabel = MediaVideoRange.Label(v);
        if (!string.IsNullOrWhiteSpace(rangeLabel)) parts.Add(rangeLabel);
        if (!string.IsNullOrWhiteSpace(v.CodecAudio)) parts.Add(VersionRanking.VersionAudioLabel(v));
        if (parts.Count == 0 && !string.IsNullOrWhiteSpace(v.Container))
            parts.Add(v.Container.ToUpperInvariant());
        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }

    private static string BuildEbookVersionSummary(SiloPlayer.Core.Models.Playback.FileVersion version)
    {
        var extension = Path.GetExtension(version.FileName ?? version.FilePath ?? "").TrimStart('.');
        var parts = new List<string>
        {
            (string.IsNullOrWhiteSpace(extension) ? version.Container : extension).ToUpperInvariant(),
        };
        if (version.FileSize > 0)
            parts.Add(FormatFileSize(version.FileSize));
        if (version.Duration > 0)
        {
            var pages = Math.Round(version.Duration);
            parts.Add(SiloPlayer.Core.Localization.AppStrings.Get("web.detail.ebook.pageCount", new Dictionary<string, object?> { ["count"] = pages, ["count_text"] = (pages).ToString("N0", SiloPlayer.Core.Localization.AppStrings.FormatCulture) }));
        }
        return string.Join(" \u00B7 ", parts.Where(part => !string.IsNullOrWhiteSpace(part)));
    }

    // ===== Subtitles Section =====

    // ===== Navigation =====

    private static string ExtraKindLabel(string kind) => kind switch
    {
        "trailer" => SiloPlayer.Core.Localization.AppStrings.Get("web.detail.extras.kind.trailer"),
        "teaser" => SiloPlayer.Core.Localization.AppStrings.Get("web.detail.extras.kind.teaser"),
        "featurette" => SiloPlayer.Core.Localization.AppStrings.Get("web.detail.extras.kind.featurette"),
        "clip" => SiloPlayer.Core.Localization.AppStrings.Get("web.detail.extras.kind.clip"),
        "behind_the_scenes" => SiloPlayer.Core.Localization.AppStrings.Get("web.detail.extras.kind.behindTheScenes"),
        "bloopers" => SiloPlayer.Core.Localization.AppStrings.Get("web.detail.extras.kind.bloopers"),
        "deleted_scene" => SiloPlayer.Core.Localization.AppStrings.Get("web.detail.extras.kind.deletedScene"),
        _ => SiloPlayer.Core.Localization.AppStrings.Get("web.detail.extras.kind.otherKind"),
    };

    private static string ExtraKindGroupLabel(string kind) => kind switch
    {
        "trailer" => SiloPlayer.Core.Localization.AppStrings.Get("web.detail.extras.kindGroup.trailer"),
        "teaser" => SiloPlayer.Core.Localization.AppStrings.Get("web.detail.extras.kindGroup.teaser"),
        "featurette" => SiloPlayer.Core.Localization.AppStrings.Get("web.detail.extras.kindGroup.featurette"),
        "clip" => SiloPlayer.Core.Localization.AppStrings.Get("web.detail.extras.kindGroup.clip"),
        "behind_the_scenes" => SiloPlayer.Core.Localization.AppStrings.Get("web.detail.extras.kindGroup.behindTheScenes"),
        "bloopers" => SiloPlayer.Core.Localization.AppStrings.Get("web.detail.extras.kindGroup.bloopers"),
        "deleted_scene" => SiloPlayer.Core.Localization.AppStrings.Get("web.detail.extras.kindGroup.deletedScene"),
        _ => SiloPlayer.Core.Localization.AppStrings.Get("web.detail.extras.kindGroup.otherKind"),
    };

    private void BuildTrailers(IReadOnlyList<ItemVideo> videos)
    {
        TrailersPanel.Children.Clear();
        var playable = videos
            .Where(video => video.Site.Equals("youtube", StringComparison.OrdinalIgnoreCase)
                            && TrailerEmbedPolicy.IsSafeYouTubeKey(video.SiteKey))
            .ToList();

        TrailersSection.Visibility = playable.Count > 0
            ? Visibility.Visible
            : Visibility.Collapsed;

        foreach (var video in playable)
            TrailersPanel.Children.Add(CreateTrailerCard(video));

        TrailersScrollViewer.ChangeView(0, null, null, disableAnimation: true);
        DispatcherQueue.TryEnqueue(() =>
            UpdateDetailCarouselButtons(TrailersScrollViewer, TrailersPrevButton, TrailersNextButton));
    }


    private const double TrailerCardWidth = 280;

    private Button CreateTrailerCard(ItemVideo video)
    {
        var label = string.IsNullOrWhiteSpace(video.Name)
            ? ExtraKindLabel(video.Kind)
            : video.Name!;

        // YouTube's hqdefault is a 4:3 frame with the 16:9 picture letterboxed inside it. Centring the fill crops the
        // black bars evenly (as the WebUI's object-cover does); the default alignment pins the image to the top instead,
        // which shows the top bar and cuts the bottom of the picture off.
        var thumbnail = new Image { FlowDirection = FlowDirection.LeftToRight,
            Stretch = Stretch.UniformToFill,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Source = (ImageSource)RemoteImageConverter.Convert(
                $"https://i.ytimg.com/vi/{video.SiteKey}/hqdefault.jpg",
                typeof(ImageSource),
                TrailerCardWidth, // decode for the card's own width, so the picture stays sharp on scaled displays
                string.Empty),
        };

        var imageHost = new Grid { Width = TrailerCardWidth, Height = 158 };
        imageHost.Children.Add(thumbnail);
        var playOverlay = new Border
        {
            Width = 44,
            Height = 44,
            CornerRadius = new CornerRadius(22),
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0xA8, 0, 0, 0)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0,
            Child = new FontIcon
            {
                Glyph = "\uE768",
                FontSize = 18,
                Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
            },
        };
        imageHost.Children.Add(playOverlay);

        var imageClip = new Border
        {
            Width = 280,
            Height = 158,
            CornerRadius = new CornerRadius(8),
            Child = imageHost,
        };

        var meta = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
        meta.Children.Add(MediaItemCardActions.BindText(new TextBlock
        {
            Text = ExtraKindLabel(video.Kind),
            FontSize = 11,
            Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
        }, "Text", element => element.Text = ExtraKindLabel(video.Kind)));
        if (video.IsOfficial)
        {
            meta.Children.Add(new Border
            {
                BorderBrush = (Brush)Application.Current.Resources["BorderBrush"],
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 0, 6, 0),
                Child = SiloPlayer.Controls.MediaItemCardActions.Localize(new TextBlock
                {
                    Text = "Official",
                    FontSize = 10,
                    Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
                }, text: "web.detail.trailers.official"),
            });
        }

        var content = new StackPanel { Width = 280, Spacing = 5 };
        content.Children.Add(imageClip);
        content.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.Medium,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
        });
        content.Children.Add(meta);

        var card = new Button
        {
            Style = (Style)Application.Current.Resources["GhostButtonStyle"],
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Content = content,
            Tag = video,
        };
        card.PointerEntered += (_, _) => playOverlay.Opacity = 1;
        card.PointerExited += (_, _) => playOverlay.Opacity = card.FocusState == FocusState.Unfocused ? 0 : 1;
        card.GotFocus += (_, _) => playOverlay.Opacity = 1;
        card.LostFocus += (_, _) => playOverlay.Opacity = 0;
        card.Click += TrailerCard_Click;
        return card;
    }

    private async void TrailerCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: ItemVideo video }
            || !TrailerEmbedPolicy.IsSafeYouTubeKey(video.SiteKey))
            return;

        _trailerInvoker = sender as Control;
        App.Services.GetService<SiloPlayer.Services.ThemeMusicService>()?.Interrupt();
        SizeTrailerModal(ActualWidth, ActualHeight);
        TrailerOverlay.Visibility = Visibility.Visible;
        TrailerCloseButton.Focus(FocusState.Programmatic);
        var opened = ++_trailerOpened;
        try
        {
            await (_trailerPlayer ??= new TrailerWebPlayer(TrailerWebViewHost)).PlayAsync(video.SiteKey);
        }
        catch (Exception)
        {
            // The web view could not start (no WebView2 runtime, for example). An empty black box
            // helps nobody: play the trailer in the viewer's browser instead.
            if (opened != _trailerOpened || TrailerOverlay.Visibility != Visibility.Visible) return;
            CloseTrailerModal();
            if (ExternalBrowserUrlPolicy.TryGetSafeUri(TrailerEmbedPolicy.WatchUrl(video.SiteKey), out var target))
                _ = Windows.System.Launcher.LaunchUriAsync(target);
        }
    }

    private Control? _trailerInvoker;
    private TrailerWebPlayer? _trailerPlayer;
    private int _trailerOpened;

    private void SizeTrailerModal(double width, double height)
    {
        var modalWidth = Math.Max(320, Math.Min(896, width - 64));
        var modalHeight = modalWidth * 9 / 16;
        if (modalHeight > height - 64)
        {
            modalHeight = Math.Max(180, height - 64);
            modalWidth = modalHeight * 16 / 9;
        }
        TrailerWebViewHost.Width = modalWidth;
        TrailerWebViewHost.Height = modalHeight;
    }

    private void TrailerBackdrop_Tapped(object sender, TappedRoutedEventArgs e) => CloseTrailerModal();
    private void TrailerClose_Click(object sender, RoutedEventArgs e) => CloseTrailerModal();

    private void TrailerEscape_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (TrailerOverlay.Visibility != Visibility.Visible) return;
        CloseTrailerModal();
        args.Handled = true;
    }

    private void CloseTrailerModal()
    {
        if (TrailerOverlay.Visibility != Visibility.Visible) return;
        TrailerOverlay.Visibility = Visibility.Collapsed;
        _trailerOpened++;
        _trailerPlayer?.Stop();
        _trailerInvoker?.Focus(FocusState.Programmatic);
        _trailerInvoker = null;
    }

    private static void ReflowExtras(Grid grid, double width)
    {
        var columns = ExtraCardPresentation.ColumnCount(width);
        grid.ColumnDefinitions.Clear(); grid.RowDefinitions.Clear();
        for (var i = 0; i < columns; i++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (var i = 0; i < Math.Ceiling(grid.Children.Count / (double)columns); i++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (var i = 0; i < grid.Children.Count; i++) { if (grid.Children[i] is FrameworkElement element) { Grid.SetRow(element, i / columns); Grid.SetColumn(element, i % columns); } }
    }

    private void BuildExtras(IReadOnlyList<ItemExtra> extras)
    {
        ++_extraCardsGeneration;
        ExtrasGroupsPanel.Children.Clear();
        var playable = extras.Where(extra => !string.IsNullOrWhiteSpace(extra.ContentId)).ToList();
        ExtrasSection.Visibility = playable.Count > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (playable.Count == 0) return;

        foreach (var group in playable.GroupBy(extra => extra.Kind))
        {
            var groupPanel = new StackPanel { Spacing = 10 };
            groupPanel.Children.Add(MediaItemCardActions.BindText(new TextBlock
            {
                Text = ExtraKindGroupLabel(group.Key).ToUpperInvariant(),
                FontSize = 12,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                CharacterSpacing = 100,
                Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
            }, "Text", element => element.Text = ExtraKindGroupLabel(group.Key)));

            var grid = new Grid { ColumnSpacing = 12, RowSpacing = 12 };
            for (var column = 0; column < 3; column++)
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var groupedExtras = group.ToList();
            for (var row = 0; row < (int)Math.Ceiling(groupedExtras.Count / 3.0); row++)
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            for (var index = 0; index < groupedExtras.Count; index++)
            {
                var card = CreateExtraCard(groupedExtras[index]);
                Grid.SetRow(card, index / 3);
                Grid.SetColumn(card, index % 3);
                grid.Children.Add(card);
            }

            ReflowExtras(grid, ActualWidth);
            groupPanel.Children.Add(grid);
            ExtrasGroupsPanel.Children.Add(groupPanel);
        }
    }

    private static string FormatExtraDuration(double seconds)
    {
        var duration = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return duration.TotalHours >= 1
            ? $"{(int)duration.TotalHours}:{duration.Minutes:00}:{duration.Seconds:00}"
            : $"{duration.Minutes}:{duration.Seconds:00}";
    }

    private async Task PlayExtraAsync(string contentId)
    {
        var playerService = App.Services.GetRequiredService<Services.PlayerService>();
        await playerService.PlayAsync(contentId, libraryId: ViewModel.LibraryId,
            cancellationToken: _navigationCts?.Token ?? CancellationToken.None);
    }

    private void BackButton_Click(object sender, RoutedEventArgs e)
    {
        var nav = App.Services.GetRequiredService<NavigationService>();
        if (nav.CanGoBack)
            nav.GoBack();
        else
            nav.Navigate<HomePage>();
    }

    private async void RetrySeasonsButton_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Item?.Type != "series") return;
        SeasonsLoadError.Visibility = Visibility.Collapsed;
        SeasonsLoadingSkeleton.Visibility = Visibility.Visible;
        SeasonsScrollViewer.Visibility = Visibility.Collapsed;

        await ViewModel.LoadSeasonsCommand.ExecuteAsync(null);
        if (ViewModel.Item?.Type != "series") return;

        SeasonsLoadingSkeleton.Visibility = Visibility.Collapsed;
        SeasonsLoadError.Visibility = ViewModel.SeasonsLoadFailed
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (ViewModel.SeasonsLoadFailed) return;
        UpdateSeriesCountsFromLoadedSeasons();

        await UpdateSeriesLayoutAsync(ViewModel.Item.ContentId,
            _navigationCts?.Token ?? CancellationToken.None, reloadEpisodes: true);

        await ApplySeriesActionAsync();
    }

    private async void RetryEpisodesButton_Click(object sender, RoutedEventArgs e)
    {
        var item = ViewModel.Item;
        if (item?.Type == "series")
        {
            var navigationToken = _navigationCts?.Token ?? CancellationToken.None;
            await UpdateSeriesLayoutAsync(item.ContentId, navigationToken, reloadEpisodes: true);
            if (!ReferenceEquals(ViewModel.Item, item) || !IsActiveDetail(item.ContentId, navigationToken)) return;
            await ApplySeriesActionAsync();
            return;
        }
        if (item?.Type != "season") return;

        EpisodesLoadError.Visibility = Visibility.Collapsed;
        EpisodesLoadingSkeleton.Visibility = Visibility.Visible;
        EpisodesPanel.Visibility = Visibility.Collapsed;
        var loaded = await LoadSeasonEpisodesAsync(
            item.ContentId,
            item.SeasonNumber ?? 0,
            _navigationCts?.Token ?? CancellationToken.None);
        if (!ReferenceEquals(ViewModel.Item, item)) return;

        EpisodesLoadingSkeleton.Visibility = Visibility.Collapsed;
        EpisodesLoadError.Visibility = loaded ? Visibility.Collapsed : Visibility.Visible;
        EpisodesPanel.Visibility = loaded ? Visibility.Visible : Visibility.Collapsed;
        if (loaded) BuildEpisodeRows();
        ApplySeasonAction();
    }

    private void RetrySimilarButton_Click(object sender, RoutedEventArgs e)
    {
        SimilarLoadError.Visibility = Visibility.Collapsed;
        SimilarLoadingSkeleton.Visibility = Visibility.Visible;
        SimilarPanel.Visibility = Visibility.Collapsed;
        _ = LoadSimilarItemsAsync();
    }

    private void RetrySiblingEpisodesButton_Click(object sender, RoutedEventArgs e)
    {
        SiblingEpisodesLoadError.Visibility = Visibility.Collapsed;
        SiblingEpisodesLoadingSkeleton.Visibility = Visibility.Visible;
        SiblingEpisodesScrollViewer.Visibility = Visibility.Collapsed;
        _ = LoadSiblingEpisodesAsync();
    }

    private async void PlayButton_Click(object sender, RoutedEventArgs e)
    {
        if (_seriesSelectionRead is { IsCancellationRequested: false }) return;
        if (ViewModel.Item == null) return;
        if (IsActiveAudiobook()) { _playerService!.ToggleAudiobookPlayback(); UpdateActiveAudiobook(); return; }

        if (IsReaderItem(ViewModel.Item))
        {
            var target = _readerTargetContentId ?? ViewModel.Item.ContentId;
            App.Services.GetRequiredService<NavigationService>()
                .Navigate<EbookReaderPage>(new EbookReaderNavigation(target, _readerTargetFileId, ViewModel.LibraryId));
            return;
        }

        if (ShouldOfferResumeChoice(out var resumePosition, out var resumeDuration))
        {
            await ShowResumeChoiceDialogAsync(resumePosition, resumeDuration);
            return;
        }

        var owner = CaptureActionOwner();
        var contentId = await ResolvePlayableContentIdForPlaybackAsync();
        if (!OwnsAction(owner)) return;
        if (!string.IsNullOrEmpty(contentId))
        {
            NavigateToPlayer(contentId, fileId: _selectedVersion?.FileId);
        }
        else
        {
            ShowNoPlayableEpisodeToast(ViewModel.Item.Type);
        }
    }

    private async void PlayFromStart_Click(object sender, RoutedEventArgs e)
    {
        if (_seriesSelectionRead is { IsCancellationRequested: false }) return;
        if (ViewModel.Item == null) return;

        if (IsReaderItem(ViewModel.Item))
        {
            var target = _readerTargetContentId ?? ViewModel.Item.ContentId;
            App.Services.GetRequiredService<NavigationService>()
                .Navigate<EbookReaderPage>(new EbookReaderNavigation(target, _readerTargetFileId, ViewModel.LibraryId));
            return;
        }

        var owner = CaptureActionOwner();
        var contentId = await ResolvePlayableContentIdForPlaybackAsync();
        if (!OwnsAction(owner)) return;
        if (!string.IsNullOrEmpty(contentId))
        {
            NavigateToPlayer(contentId, fromStart: true, fileId: _selectedVersion?.FileId);
        }
        else
        {
            ShowNoPlayableEpisodeToast(ViewModel.Item.Type);
        }
    }

    private void ApplySeasonAction()
    {
        if (ViewModel.Item is not { Type: "season" } item) return;
        _playableContentId = item.HasAuthoritativePlayTarget ? item.PlayContentId
            : ViewModel.EpisodesSeasonContentId == item.ContentId ? ViewModel.Episodes.FirstOrDefault()?.ContentId : null;
        // The panel inside a series screen promises the first episode, and its screen knows which one plays.
        if (EmbeddedPlayback is { } playback) _playableContentId = playback.First;
        var playable = !string.IsNullOrWhiteSpace(_playableContentId);
        SiloPlayer.Controls.MediaItemCardActions.BindText(PlayButtonText, "Text", element => element.Text = SiloPlayer.Core.Localization.AppStrings.Get("web.detail.actions.playFirstEpisode", fallback: "Play First Episode"));
        SplitPlayButton.Visibility = playable ? Visibility.Visible : Visibility.Collapsed;
        PrimaryPlayButton.IsEnabled = playable;
        SplitPlayButton.Opacity = playable ? 1 : .5;
    }

    private async Task ApplySeriesActionAsync()
    {
        var item = ViewModel.Item;
        if (item?.Type != "series" || ApplyAuthoritativeSeriesAction()) return;
        var catalog = App.Services.GetRequiredService<CatalogApi>();
        var context = catalog.CaptureContext();
        var navigation = _navigationCts;
        var libraryId = ViewModel.LibraryId;
        var parentId = item.SeriesId;
        var primaryAction = SeriesPrimaryActionResolver.Resolve(ViewModel.Seasons);
        var season = ViewModel.Seasons.FirstOrDefault(s => s.ContentId == primaryAction.TargetSeasonId);
        IReadOnlyList<Episode>? railEpisodes = null;
        if (season != null && _seriesScreen is { } screen)
        {
            if (screen.Selected?.ContentId == season.ContentId)
            {
                if (screen.Loading && !screen.Loaded) { _playableContentId = null; return; }
                if (screen.Loaded && !screen.Failed)
                {
                    screen.LegacyTargetSeason = season.ContentId;
                    railEpisodes = screen.LegacyTargetEpisodes = screen.Episodes;
                }
            }
            else if (screen.LegacyTargetSeason == season.ContentId) railEpisodes = screen.LegacyTargetEpisodes;
        }
        if (railEpisodes == null && season != null && !ViewModel.IsSeasonsLoading && !ViewModel.IsEpisodesLoading
            && (ViewModel.EpisodesSeasonContentId != season.ContentId || ViewModel.Episodes.Count == 0
                || ViewModel.Episodes.Any(e => e.SeasonNumber != season.SeasonNumber)))
            await LoadSeriesPrimaryEpisodesAsync(season.ContentId);
        if (!ReferenceEquals(ViewModel.Item, item) || item.SeriesId != parentId || !ReferenceEquals(_navigationCts, navigation)
            || navigation?.IsCancellationRequested == true || ViewModel.LibraryId != libraryId
            || !catalog.IsCurrentContext(context)) return;
        // A remote response may have supplied an explicit target while the
        // legacy companion was loading. It always takes precedence, even null.
        if (ApplyAuthoritativeSeriesAction() || primaryAction != SeriesPrimaryActionResolver.Resolve(ViewModel.Seasons)) return;
        var episodes = railEpisodes ?? ViewModel.Episodes.Where(e => season != null
            && ViewModel.EpisodesSeasonContentId == season.ContentId && e.SeasonNumber == season.SeasonNumber).ToArray();
        var index = Math.Clamp((primaryAction.TargetEpisodeNumber ?? 1) - 1, 0, Math.Max(episodes.Count - 1, 0));
        _playableContentId = episodes.Count > 0 ? episodes[index].ContentId : null;
        MediaItemCardActions.BindText(PlayButtonText, "Text", element => element.Text = LegacySeriesActionLabel(ViewModel.Seasons));
        var playable = !string.IsNullOrWhiteSpace(_playableContentId);
        SplitPlayButton.Visibility = playable ? Visibility.Visible : Visibility.Collapsed;
        PrimaryPlayButton.IsEnabled = playable;
        SplitPlayButton.Opacity = playable ? 1 : .5;
        UpdateSeriesPlayTargetLabel();
    }

    private bool ApplyAuthoritativeSeriesAction()
    {
        var item = ViewModel.Item;
        if (item?.Type != "series" || !item.HasAuthoritativePlayTarget) return false;
        var action = SeriesPrimaryActionResolver.ResolveDetail(item);
        _playableContentId = action.ContentId;
        MediaItemCardActions.BindText(PlayButtonText, "Text", element => element.Text = SeriesActionLabel(item));
        SplitPlayButton.Visibility = Visibility.Visible;
        PrimaryPlayButton.IsEnabled = action.ContentId != null;
        SplitPlayButton.Opacity = action.ContentId == null ? .5 : 1;
        // Retain the accent pill beneath the inert native button. The default
        // disabled template otherwise paints an opaque settings surface.
        PrimaryPlayButton.Resources["ButtonBackgroundDisabled"] = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        PrimaryPlayButton.Resources["ButtonBorderBrushDisabled"] = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        PrimaryPlayButton.Resources["ButtonForegroundDisabled"] = Application.Current.Resources["AccentForegroundBrush"];
        UpdateSeriesPlayTargetLabel();
        return true;
    }

    private async Task<string?> ResolvePlayableContentIdForPlaybackAsync()
    {
        var item = ViewModel.Item;
        if (item == null) return null;
        if (item.Type == "episode" && _selectedEpisodePart is { } selectedPart)
            return selectedPart.ContentId;
        if (EmbeddedPlayback is { } playback) return playback.First;
        if ((item.Type is "series" or "season") && item.HasAuthoritativePlayTarget)
            return string.IsNullOrWhiteSpace(item.PlayContentId) ? null : item.PlayContentId;
        if (item.Type == "series")
        {
            var parentId = item.SeriesId;
            var navigation = _navigationCts;
            var targetSeason = SeriesPrimaryActionResolver.Resolve(ViewModel.Seasons).TargetSeasonId;
            if (navigation != null && _seriesScreen is { Loaded: false, PrimaryReady: { } ready } pending
                && pending.Selected?.ContentId == targetSeason && targetSeason != null)
            {
                try { await ready.WaitAsync(navigation.Token); }
                catch (OperationCanceledException) when (navigation.IsCancellationRequested) { return null; }
                if (!ReferenceEquals(ViewModel.Item, item) || !ReferenceEquals(_navigationCts, navigation)) return null;
            }
            await ApplySeriesActionAsync();
            if (!ReferenceEquals(ViewModel.Item, item) || item.SeriesId != parentId
                || !ReferenceEquals(_navigationCts, navigation) || navigation?.IsCancellationRequested == true) return null;
            targetSeason = SeriesPrimaryActionResolver.Resolve(ViewModel.Seasons).TargetSeasonId;
            if (!item.HasAuthoritativePlayTarget && ViewModel.EpisodesSeasonContentId != targetSeason
                && !(_seriesScreen is { } screen && (screen.Loaded && !screen.Failed && screen.Selected?.ContentId == targetSeason
                    || screen.LegacyTargetEpisodes != null && screen.LegacyTargetSeason == targetSeason))) return null;
            return _playableContentId;
        }

        if (string.Equals(item.Type, "season", StringComparison.OrdinalIgnoreCase))
        {
            var parentId = item.SeriesId;
            var navigation = _navigationCts;
            if (ViewModel.EpisodesSeasonContentId != item.ContentId || ViewModel.Episodes.Count == 0)
            {
                EpisodesSection.Visibility = Visibility.Visible;
                EpisodesLoadingSkeleton.Visibility = Visibility.Visible;
                EpisodesLoadError.Visibility = Visibility.Collapsed;
                EpisodesPanel.Visibility = Visibility.Collapsed;
                var loaded = await LoadSeasonEpisodesAsync(
                    item.ContentId,
                    item.SeasonNumber ?? 0,
                    _navigationCts?.Token ?? CancellationToken.None);
                EpisodesLoadingSkeleton.Visibility = Visibility.Collapsed;
                EpisodesLoadError.Visibility = loaded ? Visibility.Collapsed : Visibility.Visible;
                EpisodesPanel.Visibility = loaded ? Visibility.Visible : Visibility.Collapsed;
                if (loaded) BuildEpisodeRows();
            }

            if (!ReferenceEquals(ViewModel.Item, item) || item.SeriesId != parentId
                || !ReferenceEquals(_navigationCts, navigation) || navigation?.IsCancellationRequested == true) return null;
            // Never reuse a page-owned target from before a parent remap.
            ApplySeasonAction();
            return _playableContentId;
        }

        if (!string.IsNullOrWhiteSpace(_playableContentId))
            return _playableContentId;

        if (IsReaderItem(item))
            return _readerTargetContentId ?? item.ContentId;

        return item.ContentId;
    }

    /// <summary>
    /// The page visit and the viewer's selection that Play, Start a party or Send to room was pressed for. Each can wait
    /// for a read, and the viewer's newest choice wins: another page, episode or season chosen meanwhile replaces the
    /// action, also when that choice is still loading or then fails to open.
    /// </summary>
    private readonly record struct DetailActionOwner(CancellationTokenSource? Visit, long Selection, string? EpisodePartId);
    private DetailActionOwner CaptureActionOwner() => new(_navigationCts, _seriesSelectionRevision, _selectedEpisodePart?.ContentId);
    private bool OwnsAction(DetailActionOwner owner) => ReferenceEquals(_navigationCts, owner.Visit)
        && owner.Selection == _seriesSelectionRevision && !_seriesSwitchCommitting
        && owner.EpisodePartId == _selectedEpisodePart?.ContentId
        && _seriesSelectionRead is not { IsCancellationRequested: false };

    private static void ShowNoPlayableEpisodeToast(string? itemType)
    {
        var message = string.Equals(itemType, "season", StringComparison.OrdinalIgnoreCase)
            ? "No playable episodes found for this season."
            : "No playable episode could be resolved for this series.";
        App.Services.GetRequiredService<Services.ToastService>().Error(message);
    }

    private void NavigateToPlayer(string contentId, bool fromStart = false, int? fileId = null)
    {
        var playerService = App.Services.GetRequiredService<Services.PlayerService>();
        playerService.BeginViewerPlaybackIntent();

        // Phase 3b: pre-load the "next episode" hint so the Playing Next
        // cinematic overlay can show at the end of this episode. Applies
        // when this is a series episode with a known successor.
        SetNextEpisodeHintIfApplicable(playerService, contentId);

        // A mounted container can advance to another episode while its selectors
        // still describe the previous /watch response. Catalog-only selectors
        // belong to the displayed leaf, never to a container's new play target.
        var selectionsMatchContent = string.Equals(
            _watchDetail?.ContentId ?? ViewModel.Item?.ContentId, contentId, StringComparison.Ordinal);
        var playbackIntent = DetailPlaybackIntent.Create(_selectedVersion,
            _watchDetail?.PlaybackVariants ?? ViewModel.Item?.PlaybackVariants,
            _detailVersions.Quality, fromStart, _selectedAudioTrackIndex, _selectedSubtitleIndex, _selectedSubtitleSignature);
        if (selectionsMatchContent && fromStart) fileId = playbackIntent.File?.FileId ?? fileId;
        _ = playerService.PlayAsync(
            contentId,
            fromStart: fromStart,
            fileId: selectionsMatchContent ? fileId : null,
            audioTrackIndex: selectionsMatchContent ? playbackIntent.AudioTrackIndex : null,
            subtitleSelection: selectionsMatchContent ? playbackIntent.SubtitleIndex : null,
            prefetchedWatchDetail: string.Equals(_watchDetail?.ContentId, contentId, StringComparison.Ordinal)
                ? _watchDetail
                : null,
            subtitleTrackSignature: selectionsMatchContent ? playbackIntent.SubtitleSignature : null, libraryId: ViewModel.LibraryId,
            sourceVersionPinned: selectionsMatchContent && IsSelectedVersionPinned);
    }

    /// <summary>
    /// Phase 3b — if the content being played is a series episode in the
    /// currently-loaded Episodes list, find the next one after it and record
    /// metadata on the PlayerService so the "Up next" overlay fires at the
    /// end. Clears any stale hint from a previous playback first.
    /// </summary>
    private void SetNextEpisodeHintIfApplicable(Services.PlayerService playerService, string currentContentId)
    {
        var item = ViewModel.Item;
        IReadOnlyList<Episode> episodes;
        var currentIdx = _seriesScreen?.Rail.EpisodeIndex(currentContentId) ?? -1;
        if (currentIdx >= 0) episodes = _seriesScreen!.Rail.Episodes;
        else
        {
            if (ViewModel.IsSeries) episodes = ViewModel.Episodes;
            else if (item?.Type == "episode" && _siblingEpisodes.Any(row => EpisodeRange.Count(row) > 1))
                episodes = _siblingEpisodes;
            else return;
            currentIdx = EpisodeRange.IndexOfRow(episodes, currentContentId);
        }
        if (currentIdx < 0 || currentIdx >= episodes.Count - 1) return;

        var next = episodes[currentIdx + 1];
        // Match the current WebUI post-roll episode label.
        var label = $"S{next.SeasonNumber}:E{next.EpisodeNumber}";
        // The label and the title travel as stored; the player leaves a placeholder "Episode N" off on screen.
        playerService.SetNextEpisodeHint(
            currentContentId,
            next.ContentId,
            string.IsNullOrEmpty(next.Title) ? label : $"{label} \u2014 {next.Title}",
            item?.Type == "episode" ? item.SeriesTitle : item?.Title,
            next.StillUrl,
            next.Overview,
            next.AirDate,
            next.Runtime,
            next.SeasonNumber,
            next.EpisodeNumber,
            next.UserData?.Played,
            next.UserData?.IsInProgress,
            next.UserData?.PositionSeconds,
            next.StillIsEpisodeStill,
            ViewModel.Item?.EpisodeLabels,
            next.Title);
    }

    // ===== Initial Play Button & Quality Badges from Catalog Item Data =====

    private static WatchUserData? ToWatchUserData(ItemDetailUserData? source) => source == null
        ? null
        : new WatchUserData
        {
            PositionSeconds = source.PositionSeconds,
            DurationSeconds = source.DurationSeconds,
            Played = source.Played,
            LastFileId = source.LastFileId,
            LastResolution = source.LastResolution,
            LastHdr = source.LastHdr,
            LastCodecVideo = source.LastCodecVideo,
            LastEditionKey = source.LastEditionKey,
        };

    /// <summary>
    /// Sets the play button text using catalog item data (before watch detail loads).
    /// Shows "Resume from X:XX" if in-progress, and quality like "· 2160p HDR".
    /// </summary>
    private void UpdatePlayButtonFromItemData(MediaItemDetail item)
    {
        if (IsReaderItem(item))
        {
            SiloPlayer.Controls.MediaItemCardActions.BindText(PlayButtonText, "Text", element => element.Text = SiloPlayer.Core.Localization.AppStrings.Get("web.detail.books.read", fallback: "Read"));
            PlayButtonIcon.Glyph = "\uE736";
            VersionDropdownButton.Visibility = Visibility.Collapsed;
            VersionSeparator.Visibility = Visibility.Collapsed;
            AudioTracksButton.Visibility = Visibility.Collapsed;
            SubtitlesPopoverButton.Visibility = Visibility.Collapsed;
            EditionButton.Visibility = Visibility.Collapsed;
            DownloadButton.Visibility = Visibility.Collapsed;
            return;
        }

        // The current WebUI distinguishes an untouched episode action from a
        // movie action: episodes say "Play Episode", while movies say "Play".
        // Resume-choice items still intentionally render "Play" below, just
        // like ActionBar's displayedPlayLabel when it opens that dialog.
        if (item.Type is "movie" or "episode")
            MediaItemCardActions.BindText(PlayButtonText, "Text", element => element.Text = DefaultLeafPlayLabel(item.Type));

        // Show quality on play button from OverlaySummary or Versions
        var qualityParts = new List<string>();
        if (item.OverlaySummary != null && !string.IsNullOrEmpty(item.OverlaySummary.Resolution))
            qualityParts.Add(item.OverlaySummary.Resolution);
        if (item.Versions?.Count > 0)
        {
            var best = ResolveDetailVersion(
                item.Versions,
                item.PlaybackVariants,
                ToWatchUserData(item.UserData))
                ?? item.Versions[0];
            best = RetainExplicitVersion(item.Versions, best);
            _selectedVersion = best;
            UpdateSelectedVersionHeroSummary(best);
            VersionSummaryText.Text = DetailVersionSummary(best);
            if (qualityParts.Count == 0 && !string.IsNullOrEmpty(best.Resolution))
                qualityParts.Add(best.Resolution);
            var rangeLabel = MediaVideoRange.Label(best);
            if (!string.IsNullOrEmpty(rangeLabel)) qualityParts.Add(rangeLabel);
        }
        // Quality/HDR summary shows beside the version dropdown chevron
        // (webui commit a42f46b — no longer duplicated on the Play button).
        if (qualityParts.Count > 0)
        {
            VersionSummaryText.Text = _selectedVersion != null
                ? DetailVersionSummary(_selectedVersion)
                : string.Join(" ", qualityParts);
        }

        // Show version dropdown if multiple versions, OR if we have a quality
        // summary to display (so the single-version case still shows "4K HDR").
        if (item.Versions?.Count > 1)
        {
            VersionDropdownButton.Visibility = Visibility.Visible;
            VersionSeparator.Visibility = Visibility.Collapsed;
        }

        // Resume state from user data
        var userData = item.UserData;
        // Match resolveLeafPrimaryAction in the current WebUI: a watched item
        // can be in the middle of a rewatch, so any nonzero position remains a
        // live resume point even while the historical played flag stays true.
        if (userData != null && userData.PositionSeconds > 0)
        {
            SiloPlayer.Controls.MediaItemCardActions.BindText(PlayButtonText, "Text", element => element.Text = ShouldOfferResumeChoice(out _, out _)
                ? SiloPlayer.Core.Localization.AppStrings.Get("web.home.hero.play", fallback: "Play")
                : SiloPlayer.Core.Localization.AppStrings.Get("web.home.hero.resume", fallback: "Resume"));

            // Show progress bar
            if (userData.DurationSeconds > 0)
            {
                var fraction = userData.PositionSeconds / userData.DurationSeconds;
                _playProgressFraction = Math.Min(fraction, 1.0);
                SplitPlayButton.SizeChanged -= OnSplitPlayButtonSizeChanged;
                SplitPlayButton.SizeChanged += OnSplitPlayButtonSizeChanged;
                UpdatePlayProgressWidth();
            }

            // Restart now lives in the More menu, matching ActionBar.tsx.
            VersionDropdownButton.Visibility = item.Versions?.Count > 1
                ? Visibility.Visible
                : Visibility.Collapsed;
            VersionSeparator.Visibility = Visibility.Collapsed;
            ConfigureVersionSelectors(item.Versions ?? [], item.PlaybackVariants, _selectedVersion, isResuming: true);
        }
        else if (item.Versions?.Count > 1)
        {
            // Multiple versions available — show version picker
            ConfigureVersionSelectors(item.Versions, item.PlaybackVariants, _selectedVersion, isResuming: false);
        }
        else if (item.Versions?.Count > 0)
        {
            ConfigureVersionSelectors(item.Versions, item.PlaybackVariants, _selectedVersion, isResuming: false);
        }
    }

    /// <summary>
    /// Shows quality badges from the catalog item's OverlaySummary, Versions, or UserData
    /// before the watch detail response is available.
    /// </summary>
    private void UpdateQualityBadgesFromItemData(MediaItemDetail item)
    {
        QualityBadgesPanel.Children.Clear();

        var selectedVersion = _selectedVersion ?? (item.Versions?.Count > 0
            ? ResolveDetailVersion(
                item.Versions,
                item.PlaybackVariants,
                ToWatchUserData(item.UserData))
            : null);

        // The current WebUI summarizes the selected version. It no longer
        // combines the best attributes found across unrelated versions.
        if (selectedVersion != null)
        {
            if (!string.IsNullOrEmpty(selectedVersion.Resolution))
            {
                QualityBadgesPanel.Children.Add(CreateQualityBadge(
                    selectedVersion.Resolution));
            }

            var videoRange = MediaVideoRange.Label(selectedVersion);
            if (!string.IsNullOrEmpty(videoRange))
            {
                QualityBadgesPanel.Children.Add(CreateQualityBadge(
                    videoRange));
            }
            // The current WebUI resolves the hero audio badge from every audio
            // track on the selected file, then displays the highest-ranked codec
            // family without a channel-count suffix.
            var audioLabel = VersionRanking.PickBestAttributes([selectedVersion], qualityPreference: null)?.AudioLabel;
            if (!string.IsNullOrEmpty(audioLabel))
            {
                QualityBadgesPanel.Children.Add(CreateQualityBadge(
                    audioLabel));
            }
        }

        // Final fallback: use UserData from last playback
        if (QualityBadgesPanel.Children.Count == 0)
        {
            var userData = item.UserData;
            if (userData != null && !string.IsNullOrEmpty(userData.LastResolution))
            {
                QualityBadgesPanel.Children.Add(CreateQualityBadge(
                    userData.LastResolution));

                if (userData.LastHdr == true)
                {
                    QualityBadgesPanel.Children.Add(CreateQualityBadge(
                        "HDR"));
                }

                if (!string.IsNullOrEmpty(userData.LastCodecVideo))
                {
                    QualityBadgesPanel.Children.Add(CreateQualityBadge(
                        userData.LastCodecVideo.ToUpperInvariant()));
                }
            }
        }

        QualityBadgesPanel.Visibility = QualityBadgesPanel.Children.Count > 0
            ? Visibility.Visible : Visibility.Collapsed;
    }

    // ===== Watch Detail & Play Button =====

    private async Task LoadWatchDetailAsync(string contentId)
    {
        try
        {
            var navigation = _navigationCts;
            var client = App.Services.GetRequiredService<SiloApiClient>();
            var owner = client.CaptureContext();
            var playerService = App.Services.GetRequiredService<Services.PlayerService>();
            var watchDetail = await playerService.GetOrFetchWatchDetailAsync(contentId, libraryId: ViewModel.LibraryId);
            if (!ReferenceEquals(navigation, _navigationCts) || navigation?.IsCancellationRequested == true
                || !client.IsCurrentContext(owner) || !string.Equals(_playableContentId, contentId, StringComparison.Ordinal)) return;
            await RefreshWatchDetailPresentationAsync(watchDetail);
            if (!ReferenceEquals(navigation, _navigationCts) || navigation?.IsCancellationRequested == true
                || !client.IsCurrentContext(owner) || !ReferenceEquals(_watchDetail, watchDetail)) return;

            // The item-detail response can omit file paths while /watch has
            // the complete versions. Match the WebUI permission gate: media
            // locations are visible only to metadata curators (including an
            // admin account while its primary profile is active).
            var authService = App.Services.GetRequiredService<AuthService>();
            BuildMediaLocationsSection(
                AuthorizationPolicy.CanCurateMetadata(authService),
                _watchDetail.Versions);

            // Show download button if we have a selected version
            DownloadButton.Visibility = Visibility.Collapsed;
            BuildMoreFlyout();

        }
        catch (Exception ex)
        {
            // Log the error so we can debug
            LocalLog.AppendLine("watch_detail_error.txt", $"LoadWatchDetailAsync failed for contentId={contentId}: {ex}");
        }
    }

    private bool ShouldOfferResumeChoice(out double position, out double duration)
    {
        position = _watchDetail?.UserData?.PositionSeconds
            ?? ViewModel.Item?.UserData?.PositionSeconds
            ?? 0;
        duration = _watchDetail?.UserData?.DurationSeconds
            ?? ViewModel.Item?.UserData?.DurationSeconds
            ?? 0;
        var type = ViewModel.Item?.Type;
        var versionCount = _watchDetail?.Versions.Count
            ?? ViewModel.Item?.Versions?.Count
            ?? 0;
        var variantCount = _watchDetail?.PlaybackVariants?.Count
            ?? ViewModel.Item?.PlaybackVariants?.Count
            ?? 0;

        return _selectedEpisodePart == null && type is ("movie" or "episode")
            && position > 0
            && versionCount <= 1
            && variantCount <= 1;
    }

    private async Task ShowResumeChoiceDialogAsync(double position, double duration)
    {
        var resumeTime = FormatClock(position);
        var percent = duration > 0
            ? (int)Math.Round(Math.Clamp(position / duration, 0, 1) * 100)
            : 0;
        string ResumeDescription() => AppStrings.Get(percent > 0 ? "web.detail.actions.resumeDescriptionPercent" : "web.detail.actions.resumeDescription",
            new Dictionary<string, object?> { ["time"] = resumeTime, ["percent"] = percent });

        var resumeButton = new Button
        {
            Content = AppStrings.Get("web.detail.actions.resumeAt", new Dictionary<string, object?> { ["time"] = resumeTime }),
            Style = (Style)Application.Current.Resources["AccentButtonStyle"],
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(12, 8, 12, 8),
        };
        var restartButton = SiloPlayer.Controls.MediaItemCardActions.Localize(new Button
        {
            Content = "Play from Beginning",
            Style = (Style)Application.Current.Resources["OutlineButtonStyle"],
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(12, 8, 12, 8),
        }, content: "web.detail.actions.playFromBeginning");
        var content = new StackPanel { Spacing = 10 };
        MediaItemCardActions.BindText(resumeButton, "Content", element => element.Content = AppStrings.Get("web.detail.actions.resumeAt", new Dictionary<string, object?> { ["time"] = resumeTime }));
        content.Children.Add(MediaItemCardActions.BindText(new TextBlock
        {
            Text = ResumeDescription(),
            FontSize = 12,
            Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 2),
        }, "Text", element => element.Text = ResumeDescription()));
        content.Children.Add(resumeButton);
        content.Children.Add(restartButton);

        var dialog = SiloPlayer.Controls.MediaItemCardActions.Localize(new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Resume Playback?",
            Content = content,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.None,
        }, title: "web.detail.actions.resumeDialogTitle", closeButton: "common.cancel");
        resumeButton.Click += (_, _) =>
        {
            dialog.Hide();
            StartResolvedPlayback(fromStart: false);
        };
        restartButton.Click += (_, _) =>
        {
            dialog.Hide();
            StartResolvedPlayback(fromStart: true);
        };
        await dialog.ShowAsync();
    }

    private async void StartResolvedPlayback(bool fromStart)
    {
        var owner = CaptureActionOwner();
        var contentId = await ResolvePlayableContentIdForPlaybackAsync();
        if (!OwnsAction(owner)) return;
        if (!string.IsNullOrEmpty(contentId))
            NavigateToPlayer(contentId, fromStart, _selectedVersion?.FileId);
        else
            ShowNoPlayableEpisodeToast(ViewModel.Item?.Type);
    }

    private static bool IsReaderItem(MediaItemDetail? item) =>
        item != null && (item.Type.Equals("ebook", StringComparison.OrdinalIgnoreCase) ||
            item.Type.Equals("manga", StringComparison.OrdinalIgnoreCase) ||
            item.Type.Equals("comic", StringComparison.OrdinalIgnoreCase));

    private void UpdatePlayButton()
    {
        if (_watchDetail == null) return;

        // Show resume button text if there's saved progress
        var userData = _watchDetail.UserData;
        // Watched is historical state; a nonzero position can belong to a
        // rewatch in progress and must still present Resume like the WebUI.
        bool isResuming = userData?.PositionSeconds > 0;

        if (isResuming)
        {
            SiloPlayer.Controls.MediaItemCardActions.BindText(PlayButtonText, "Text", element => element.Text = ShouldOfferResumeChoice(out _, out _)
                ? SiloPlayer.Core.Localization.AppStrings.Get("web.home.hero.play", fallback: "Play")
                : SiloPlayer.Core.Localization.AppStrings.Get("web.home.hero.resume", fallback: "Resume"));
        }
        else
        {
            MediaItemCardActions.BindText(PlayButtonText, "Text", element => element.Text = DefaultLeafPlayLabel(ViewModel.Item?.Type));
        }

        // Show version info for the best version
        var versions = _watchDetail.Versions;
        if (versions.Count > 0)
        {
            var best = ResolveDetailVersion(versions, _watchDetail.PlaybackVariants, userData);
            best = RetainExplicitVersion(versions, best ?? versions[0]);
            _selectedVersion = best;
            BuildAudioTracksFlyout(best);
            BuildSubtitlesPopoverFlyout(best);
            if (best != null)
                UpdateSelectedVersionHeroSummary(best);

            if (best != null)
            {
                VersionSummaryText.Text = DetailVersionSummary(best);
                var qualityParts = new List<string>();
                if (!string.IsNullOrEmpty(best.Resolution))
                    qualityParts.Add(best.Resolution);
                var rangeLabel = MediaVideoRange.Label(best);
                if (!string.IsNullOrEmpty(rangeLabel))
                    qualityParts.Add(rangeLabel);

                if (qualityParts.Count > 0)
                {
                    // Quality summary now lives beside the version dropdown chevron
                    // (webui commit a42f46b — removed from the Play button).
                    VersionSummaryText.Text = DetailVersionSummary(best);
                }
            }

            // Show version dropdown if multiple versions OR if resuming (for "Play from Start")
            // OR if we have a quality summary to show beside it.
            if (versions.Count > 1)
            {
                VersionDropdownButton.Visibility = Visibility.Visible;
                VersionSeparator.Visibility = Visibility.Collapsed;
                ConfigureVersionSelectors(
                    versions,
                    _watchDetail.PlaybackVariants,
                    best,
                    isResuming);
            }
            else
            {
                ConfigureVersionSelectors(
                    versions,
                    _watchDetail.PlaybackVariants,
                    best,
                    isResuming);
            }

            // Show progress bar overlay
            if (isResuming && userData?.DurationSeconds > 0)
            {
                var fraction = userData.PositionSeconds!.Value / userData.DurationSeconds.Value;
                SplitPlayButton.SizeChanged -= OnSplitPlayButtonSizeChanged;
                SplitPlayButton.SizeChanged += OnSplitPlayButtonSizeChanged;
                _playProgressFraction = Math.Min(fraction, 1.0);
                UpdatePlayProgressWidth();
            }
        }
    }

    private double _playProgressFraction;

    private void OnSplitPlayButtonSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_playProgressFraction > 0 && e.NewSize.Width > 0)
        {
            PlayProgressBar.Width = e.NewSize.Width * _playProgressFraction;
        }
    }

    // ===== Pre-play audio track popover (Phase 2a) =====

    /// <summary>
    /// Rebuild the Audio track popover for the currently-selected file version.
    /// Hides the button if the version has fewer than 2 audio tracks. Mirrors
    /// the WebUI AudioTracksPopover behavior: "Auto: &lt;summary&gt;" option first,
    /// then every track individually. User selection is stored in
    /// <see cref="_selectedAudioTrackIndex"/> and flows into StartSessionAsync
    /// when playback starts.
    /// </summary>
    private void BuildAudioTracksFlyout(FileVersion? version)
    {
        PrepareVersionTracks(version);
        SiloPlayer.Controls.MediaItemCardActions.BindText(AudioTracksFlyoutContent, "Tracks", _ => { });
        AudioTracksFlyoutContent.Children.Clear();
        var tracks = version?.AudioTracks;
        if (tracks == null || tracks.Count == 0)
        {
            AudioTracksButton.Visibility = Visibility.Collapsed;
            _selectedAudioTrackIndex = null;
            return;
        }

        // Show only when there's a real choice — one track = no point in showing.
        AudioTracksButton.Visibility = Visibility.Visible;

        // PrepareVersionTracks resets choices only when the file or owner changes.

        // Auto index: prefer server's effective_audio_track_index, else first default, else 0.
        var autoIndex = version!.EffectiveAudioTrackIndex ?? -1;
        if (autoIndex < 0 || autoIndex >= tracks.Count)
            autoIndex = tracks.FindIndex(t => t.Default);
        if (autoIndex < 0) autoIndex = 0;
        SiloPlayer.Controls.MediaItemCardActions.BindText(AudioTracksFlyoutContent, "Tracks", _ =>
        {
            RenderAudioTracksFlyout(version, tracks, autoIndex);
            UpdateAudioTracksSummary(tracks, autoIndex);
        });
    }

    private void RenderAudioTracksFlyout(FileVersion version, List<AudioTrackInfo> tracks, int autoIndex)
    {
        AudioTracksFlyoutContent.Children.Clear();
        var autoSummary = FormatAudioTrackSummary(tracks[autoIndex]);
        var autoItem = CreateTrackSelectionRow(SiloPlayer.Core.Localization.AppStrings.Get("web.detail.tracks.auto"), autoSummary, [], _selectedAudioTrackIndex is null);
        autoItem.Click += async (_, _) =>
        {
            await SelectPrePlayAudioAsync(version, tracks, autoIndex, null);
        };
        AudioTracksFlyoutContent.Children.Add(autoItem);

        for (var i = 0; i < tracks.Count; i++)
        {
            var idx = i;
            var track = tracks[i];
            var title = !string.IsNullOrWhiteSpace(track.Language)
                ? MediaLanguageCatalog.Label(track.Language)
                : !string.IsNullOrWhiteSpace(track.Title)
                    ? track.Title!
                    : !string.IsNullOrWhiteSpace(track.EmbeddedTitle) ? track.EmbeddedTitle! : SiloPlayer.Core.Localization.AppStrings.Get("web.detail.audio.unknown");
            var embeddedTitle = track.Title?.Trim() ?? track.EmbeddedTitle?.Trim() ?? "";
            var descriptionParts = new List<string>();
            // A title that only names the format (FFprobe's codec long name) is the badge's job, not the track's title (official #4589).
            if (embeddedTitle.Length > 0 && !embeddedTitle.Equals(title, StringComparison.OrdinalIgnoreCase) && !AudioTrackDisplayText.TitleOnlyNamesAudioFormat(embeddedTitle))
                descriptionParts.Add(embeddedTitle);
            if (!string.IsNullOrWhiteSpace(track.Layout)) descriptionParts.Add(track.Layout!);
            if (track.Bitrate is > 0) descriptionParts.Add(FormatTrackBitrate(track.Bitrate.Value));
            if (track.SampleRate is > 0) descriptionParts.Add(FormatSampleRate(track.SampleRate.Value));
            if (track.BitDepth is > 0) descriptionParts.Add($"{track.BitDepth}-bit");
            var badges = new List<string>();
            if (!string.IsNullOrWhiteSpace(track.Codec)) badges.Add(VersionRanking.AudioTrackLabel(track));
            if (track.Channels.HasValue) badges.Add(FormatAudioChannels(track.Channels.Value));
            if (track.Default) badges.Add(SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.defaultBadge"));
            var item = CreateTrackSelectionRow(
                title,
                string.Join(" · ", descriptionParts),
                badges,
                _selectedAudioTrackIndex == idx);
            item.Click += async (_, _) =>
            {
                await SelectPrePlayAudioAsync(version, tracks, autoIndex, idx);
            };
            AudioTracksFlyoutContent.Children.Add(item);
        }
    }

    private async Task SelectPrePlayAudioAsync(FileVersion version, List<AudioTrackInfo> tracks, int autoIndex, int? index)
    {
        var client = App.Services.GetRequiredService<SiloApiClient>();
        var owner = client.CaptureContext();
        var selectedVersion = _selectedVersion;
        var selection = _prePlayAudioSelection ??= new(client, App.Services.GetRequiredService<CatalogApi>());
        var preferenceId = PrePlaySubtitlePreferenceId();
        if (string.IsNullOrWhiteSpace(preferenceId)) return;
        // Captured before the write: leaving the page cancels and then clears _navigationCts, so the field is gone when a cancelled write resumes.
        var token = _navigationCts?.Token ?? CancellationToken.None;
        var write = selection.SelectAsync(preferenceId, index,
            index is int i ? tracks[i] : null, token);
        void RefreshChoice()
        {
            var changed = _selectedAudioTrackIndex != selection.SelectedIndex;
            _selectedAudioTrackIndex = selection.SelectedIndex;
            UpdateAudioTracksSummary(tracks, autoIndex);
            if (changed) BuildSubtitlesPopoverFlyout(version, false);
        }
        RefreshChoice();
        AudioTracksFlyout.Hide();
        RenderAudioTracksFlyout(version, tracks, autoIndex);
        try { await write; }
        // A timeout is also an OperationCanceledException: only the page's own cancellation is silent (official #4537).
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            // The action's own message, unless the failure is developer English such as a failed or timed-out request (official #4537).
            if (client.IsCurrentContext(owner) && ReferenceEquals(selectedVersion, _selectedVersion))
                App.Services.GetRequiredService<ToastService>().Error(ex, SiloPlayer.Core.Localization.ReadableErrorText.Get(ex, index.HasValue
                    ? SiloPlayer.Core.Localization.AppStrings.Get("web.player.tracks.saveAudioFailed", fallback: "Failed to save audio preference")
                    : SiloPlayer.Core.Localization.AppStrings.Get("web.player.tracks.resetAudioFailed", fallback: "Failed to reset audio preference")));
        }
        if (!client.IsCurrentContext(owner) || !ReferenceEquals(selectedVersion, _selectedVersion) ||
            _navigationCts?.IsCancellationRequested == true) return;
        RefreshChoice();
        RenderAudioTracksFlyout(version, tracks, autoIndex);
    }

    private void UpdateAudioTracksSummary(List<AudioTrackInfo> tracks, int autoIndex)
    {
        var shownIndex = _selectedAudioTrackIndex ?? autoIndex;
        if (shownIndex < 0 || shownIndex >= tracks.Count) shownIndex = 0;
        var track = tracks[shownIndex];
        SiloPlayer.Controls.MediaItemCardActions.BindText(AudioTracksSummary, "Text", element => element.Text = _selectedAudioTrackIndex == null
            ? SiloPlayer.Core.Localization.AppStrings.Get("web.detail.tracks.autoSummary", new Dictionary<string, object?> { ["summary"] = FormatAudioTrackSummary(track) })
            : FormatAudioTrackSummary(track));
    }

    // ===== Pre-play subtitle popover (Phase 2b) =====

    /// <summary>
    /// Rebuild the Subtitles popover for the currently-selected file version.
    /// Shows "Off" + "Auto" + the selected version's embedded and external
    /// subtitle inventory. PlayerService maps the choice to the playback
    /// session's source-specific track order and uses either the native stream
    /// (direct play) or Silo's sidecar URL (remux/HLS).
    /// </summary>
    private void BuildSubtitlesPopoverFlyout(FileVersion? version, bool resetSelection = true)
    {
        resetSelection = PrepareVersionTracks(version);
        SiloPlayer.Controls.MediaItemCardActions.BindText(SubtitlesPopoverContent, "Tracks", _ => { });
        SubtitlesPopoverContent.Children.Clear();
        var subs = version?.SubtitleTracks ?? [];
        if (version == null)
        {
            SubtitlesPopoverButton.Visibility = Visibility.Collapsed;
            _selectedSubtitleIndex = null;
            return;
        }

        SubtitlesPopoverButton.Visibility = Visibility.Visible;
        if (resetSelection)
        {
            _selectedSubtitleIndex = null; // Reset only on an actual version change.
            _selectedSubtitleSignature = null; _prePlaySubtitleRollback = null;
        }
        else if (_selectedSubtitleSignature?.ExplicitStream != null)
        {
            // Same-file refreshes and save rollbacks can both leave a stale
            // position. Keep the click identity even if its row disappeared.
            _selectedSubtitleIndex = SubtitleAutoSelect.ResolveExplicitPosition(version, _selectedSubtitleSignature);
        }

        var downloaded = _downloadedSubtitles ?? [];
        var hasSubtitleInventory = subs.Count > 0 || downloaded.Count > 0;

        // WebUI SubtitlesPopover always exposes the pre-play mode controls
        // for a selected version, even before any tracks are available:
        // Auto, Off, optional candidate sections, and the empty-state copy.

        SiloPlayer.Controls.MediaItemCardActions.BindText(SubtitlesPopoverContent, "Tracks", _ =>
        {
            RenderSubtitlesPopoverFlyout(version, subs, downloaded);
            UpdateSubtitlesPopoverSummary(subs);
        });

        if (hasSubtitleInventory || _selectedSubtitleSignature?.ExplicitStream != null)
            UpdateSubtitlesPopoverSummary(subs);
        else
            SiloPlayer.Controls.MediaItemCardActions.BindText(SubtitlesSummary, "Text", element => element.Text = SiloPlayer.Core.Localization.AppStrings.Get("web.detail.tracks.autoSummary", new Dictionary<string, object?> { ["summary"] = SiloPlayer.Core.Localization.AppStrings.Get("web.detail.subtitles.off") }));
    }

    private void RenderSubtitlesPopoverFlyout(
        FileVersion version,
        List<VersionSubtitleTrack> subs,
        List<SubtitleEntry> downloaded)
    {
        SubtitlesPopoverContent.Children.Clear();
        var autoCandidate = ResolveAutoSubtitle(subs);
        var preferredSignature = _selectedSubtitleIndex is null && _selectedSubtitleSignature is null
            ? PreviewSubtitleSignature
            : null;
        var downloadedSelection = string.Equals(preferredSignature?.Source, "downloaded", StringComparison.OrdinalIgnoreCase)
            ? FindDownloadedSubtitle(preferredSignature!) : null;
        var autoItem = CreateTrackSelectionRow(
            SiloPlayer.Core.Localization.AppStrings.Get("web.detail.tracks.auto"),
            preferredSignature is null
                ? FormatAutoSubtitleSummary(autoCandidate)
                : SiloPlayer.Core.Localization.AppStrings.Get("web.detail.subtitles.resetToDefaults"),
            [],
            _selectedSubtitleIndex is null && _selectedSubtitleSignature is null && preferredSignature is null);
        autoItem.Click += async (_, _) =>
        {
            _prePlaySubtitleRollback ??= (_selectedSubtitleIndex, _selectedSubtitleSignature);
            _selectedSubtitleIndex = null;
            _selectedSubtitleSignature = null;
            UpdateSubtitlesPopoverSummary(subs);
            SubtitlesPopoverFlyout.Hide();
            if (await ResetPrePlaySubtitlePreferenceAsync()) BuildSubtitlesPopoverFlyout(_selectedVersion, false);
        };
        SubtitlesPopoverContent.Children.Add(autoItem);

        var offItem = CreateTrackSelectionRow(SiloPlayer.Core.Localization.AppStrings.Get("web.detail.subtitles.off"), null, [], _selectedSubtitleIndex == -1);
        offItem.Click += async (_, _) =>
        {
            _prePlaySubtitleRollback ??= (_selectedSubtitleIndex, _selectedSubtitleSignature);
            _selectedSubtitleIndex = -1;
            _selectedSubtitleSignature = null;
            UpdateSubtitlesPopoverSummary(subs);
            SubtitlesPopoverFlyout.Hide();
            if (await PersistPrePlaySubtitlePreferenceAsync(null, -1, "off")) BuildSubtitlesPopoverFlyout(_selectedVersion, false);
        };
        SubtitlesPopoverContent.Children.Add(offItem);

        var hasSubtitleInventory = subs.Count > 0 || downloaded.Count > 0;

        if (hasSubtitleInventory)
        {
            void AddTrackGroup(string heading, IEnumerable<(VersionSubtitleTrack Track, int Index)> tracks)
            {
                var rows = tracks.ToList();
                if (rows.Count == 0) return;

                SubtitlesPopoverContent.Children.Add(new TextBlock
                {
                    Text = heading,
                    FontSize = 11,
                    FontWeight = Microsoft.UI.Text.FontWeights.Medium,
                    Foreground = (Brush)Application.Current.Resources["TertiaryTextBrush"],
                    Margin = new Thickness(12, 5, 12, 0),
                });
                foreach (var (sub, idx) in rows)
                {
                    var signature = BuildSubtitleSignature(sub);
                    var badges = new List<string>();
                    var format = SubtitleFormatLabel(sub.Codec);
                    if (format.Length > 0) badges.Add(format);
                    if (sub.Forced == true) badges.Add("FORCED");
                    if (sub.HearingImpaired == true) badges.Add("HI");
                    if (sub.Default == true) badges.Add("DEFAULT");
                    var item = CreateTrackSelectionRow(
                        FormatSubtitleTrackSummary(sub),
                        SubtitleTrackDescription(sub),
                        badges,
                        (_selectedSubtitleIndex == idx && (_selectedSubtitleSignature?.ExplicitStream != null ||
                            SubtitleSignaturesEqual(_selectedSubtitleSignature, signature))) ||
                        (_selectedSubtitleIndex is null && _selectedSubtitleSignature is null &&
                         preferredSignature != null && downloadedSelection == null && ReferenceEquals(sub, autoCandidate)));
                    item.Click += async (_, _) =>
                    {
                        _prePlaySubtitleRollback ??= (_selectedSubtitleIndex, _selectedSubtitleSignature);
                        _selectedSubtitleIndex = idx;
                        var preferenceIndex = SubtitleAutoSelect.BindExplicitStream(signature, version.FileId, subs, idx);
                        _selectedSubtitleSignature = signature;
                        UpdateSubtitlesPopoverSummary(subs);
                        SubtitlesPopoverFlyout.Hide();
                        if (await PersistPrePlaySubtitlePreferenceAsync(signature, preferenceIndex, "always"))
                            BuildSubtitlesPopoverFlyout(_selectedVersion, false);
                    };
                    SubtitlesPopoverContent.Children.Add(item);
                }
            }

            var indexedTracks = SubtitleAutoSelect.DisplayOrder(subs);
            AddTrackGroup(SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.embedded"), indexedTracks.Where(row => row.Track.External != true));
            AddTrackGroup(SiloPlayer.Core.Localization.AppStrings.Get("web.detail.mediaInfo.external"), indexedTracks.Where(row => row.Track.External == true));

            if (_loadingDownloadedSubtitles)
                AddDownloadedSubtitlesLoadingState();

            if (downloaded.Count > 0)
            {
                SubtitlesPopoverContent.Children.Add(SiloPlayer.Controls.MediaItemCardActions.Localize(new TextBlock
                {
                    Text = "Downloaded",
                    FontSize = 11,
                    FontWeight = Microsoft.UI.Text.FontWeights.Medium,
                    Foreground = (Brush)Application.Current.Resources["TertiaryTextBrush"],
                    Margin = new Thickness(12, 5, 12, 0),
                }, text: "web.detail.subtitles.downloaded"));
                foreach (var subtitle in downloaded
                    .OrderByDescending(entry => entry.Score)
                    .ThenBy(entry => entry.Provider, StringComparer.CurrentCultureIgnoreCase)
                    .ThenBy(entry => entry.ReleaseName, StringComparer.CurrentCultureIgnoreCase))
                {
                    var downloadedSubtitle = subtitle;
                    var signature = new SubtitleTrackSignature
                    {
                        Source = "downloaded",
                        Language = downloadedSubtitle.Language,
                        Codec = downloadedSubtitle.Format,
                        Label = DownloadedSubtitleLabel(downloadedSubtitle),
                        Forced = false,
                        HearingImpaired = downloadedSubtitle.HearingImpaired,
                    };
                    var badges = new List<string>();
                    var format = SubtitleFormatLabel(downloadedSubtitle.Format);
                    if (format.Length > 0) badges.Add(format);
                    if (downloadedSubtitle.HearingImpaired) badges.Add("HI");
                    var item = CreateTrackSelectionRow(
                        FormatDownloadedSubtitleSummary(downloadedSubtitle),
                        DownloadedSubtitleLabel(downloadedSubtitle),
                        badges,
                        SubtitleSignaturesEqual(_selectedSubtitleSignature, signature) ||
                        (_selectedSubtitleIndex is null && _selectedSubtitleSignature is null &&
                         preferredSignature != null && ReferenceEquals(downloadedSelection ?? autoCandidate, downloadedSubtitle)));
                    item.Click += async (_, _) =>
                    {
                        _prePlaySubtitleRollback ??= (_selectedSubtitleIndex, _selectedSubtitleSignature);
                        _selectedSubtitleIndex = null;
                        _selectedSubtitleSignature = signature;
                        SubtitlesSummary.Text = FormatDownloadedSubtitleSummary(downloadedSubtitle);
                        SubtitlesPopoverFlyout.Hide();
                        if (await PersistPrePlaySubtitlePreferenceAsync(signature, -1, "always"))
                            BuildSubtitlesPopoverFlyout(_selectedVersion, false);
                    };
                    SubtitlesPopoverContent.Children.Add(item);
                }
            }
        }
        else if (_loadingDownloadedSubtitles)
        {
            AddDownloadedSubtitlesLoadingState();
        }
        else
        {
            SubtitlesPopoverContent.Children.Add(SiloPlayer.Controls.MediaItemCardActions.Localize(new TextBlock
            {
                Text = "No subtitles available.",
                FontSize = 13,
                Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
                Padding = new Thickness(12, 7, 12, 7),
            }, text: "web.detail.subtitles.noneAvailable"));
        }

        void AddDownloadedSubtitlesLoadingState()
        {
            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Padding = new Thickness(12, 7, 12, 7),
            };
            row.Children.Add(new ProgressRing
            {
                Width = 12,
                Height = 12,
                IsActive = true,
                VerticalAlignment = VerticalAlignment.Center,
            });
            row.Children.Add(SiloPlayer.Controls.MediaItemCardActions.Localize(new TextBlock
            {
                Text = "Loading downloaded...",
                FontSize = 12,
                Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
                VerticalAlignment = VerticalAlignment.Center,
            }, text: "web.detail.subtitles.loadingDownloaded"));
            SubtitlesPopoverContent.Children.Add(row);
        }
    }

    private static string DefaultLeafPlayLabel(string? itemType)
        => string.Equals(itemType, "episode", StringComparison.OrdinalIgnoreCase)
            ? SiloPlayer.Core.Localization.AppStrings.Get("web.detail.actions.playEpisode")
            : SiloPlayer.Core.Localization.AppStrings.Get("web.detail.actions.play");

    private void UpdatePlayProgressWidth()
    {
        if (SplitPlayButton.ActualWidth > 0)
            PlayProgressBar.Width = SplitPlayButton.ActualWidth * Math.Clamp(_playProgressFraction, 0, 1);
    }

    private async Task OpenSubtitleSearchDialogAsync()
    {
        if (_selectedVersion == null) return;
        // Default language: effective pref from watch detail, fallback to
        // profile pref, else English.
        string? defaultLang = _watchDetail?.EffectiveSubtitleLanguage;
        if (string.IsNullOrWhiteSpace(defaultLang))
            defaultLang = App.Services.GetRequiredService<AuthService>().SelectedProfile?.SubtitleLanguage;
        var dialog = new Controls.SubtitleSearchDialog(
            _selectedVersion.FileId,
            defaultLang,
            playerMode: false,
            title: ViewModel.Item?.Title,
            versionLabel: BuildVersionQualitySummary(_selectedVersion))
        {
            XamlRoot = this.XamlRoot,
        };
        dialog.SubtitleDownloaded += async _ =>
        {
            // The first text track is what a recap is written from: "Catch Me Up" appears with it.
            QueueTitleRecapRefresh();
            // Refresh the watch-detail so the new subtitle appears in
            // SubtitleTracks and the popover can reflect it next open.
            try
            {
                if (_watchDetail != null)
                    await LoadWatchDetailAsync(_watchDetail.ContentId);
            }
            catch { }
        };
        await dialog.ShowAsync();
    }

    private async void SearchSubtitlesFromPopover_Click(object sender, RoutedEventArgs e)
    {
        SubtitlesPopoverFlyout.Hide();
        await OpenSubtitleSearchDialogAsync();
    }

    private void UpdateSubtitlesPopoverSummary(List<VersionSubtitleTrack> subs)
        => SiloPlayer.Controls.MediaItemCardActions.BindText(SubtitlesSummary, "Text", _ => RefreshSubtitlesPopoverSummary(subs));

    private void RefreshSubtitlesPopoverSummary(List<VersionSubtitleTrack> subs)
    {
        if (_selectedSubtitleIndex == -1)
        {
            SubtitlesSummary.Text = SiloPlayer.Core.Localization.AppStrings.Get("web.detail.subtitles.off", fallback: "Off");
            return;
        }
        if (_selectedSubtitleSignature?.Source.Equals("downloaded", StringComparison.OrdinalIgnoreCase) == true)
        {
            var selected = _downloadedSubtitles.FirstOrDefault(subtitle =>
                string.Equals(subtitle.Language, _selectedSubtitleSignature.Language, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(subtitle.Format, _selectedSubtitleSignature.Codec, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(DownloadedSubtitleLabel(subtitle), _selectedSubtitleSignature.Label, StringComparison.OrdinalIgnoreCase) &&
                subtitle.HearingImpaired == _selectedSubtitleSignature.HearingImpaired);
            SubtitlesSummary.Text = selected != null
                ? FormatDownloadedSubtitleSummary(selected)
                : "Downloaded subtitle";
            return;
        }
        if (_selectedSubtitleIndex == null)
        {
            if (_selectedSubtitleSignature?.ExplicitStream != null)
            {
                SubtitlesSummary.Text = SiloPlayer.Core.Localization.AppStrings.Get("web.detail.page.notFoundTitle");
                return;
            }
            // Resolve what "Auto" picks using profile prefs + effective audio language
            // so the user can see what will actually turn on. The WebUI uses
            // "Auto: Off" when the policy does not resolve a candidate. A
            // stored series override is presented as the resolved selection,
            // without an "Auto:" prefix.
            var preferredSignature = PreviewSubtitleSignature;
            if (preferredSignature?.Source.Equals("downloaded", StringComparison.OrdinalIgnoreCase) == true)
            {
                var downloadedOverride = FindDownloadedSubtitle(preferredSignature);
                if (downloadedOverride != null)
                {
                    SubtitlesSummary.Text = FormatDownloadedSubtitleSummary(downloadedOverride);
                    return;
                }
            }
            var resolved = ResolveAutoSubtitle(subs);
            var summary = FormatAutoSubtitleSummary(resolved);
            SubtitlesSummary.Text = resolved != null && preferredSignature != null
                ? summary
                : SiloPlayer.Core.Localization.AppStrings.Get("web.detail.tracks.autoSummary", new Dictionary<string, object?> { ["summary"] = summary });
            return;
        }
        var idx = _selectedSubtitleIndex.Value;
        if (idx < 0 || idx >= subs.Count)
        {
            SubtitlesSummary.Text = SiloPlayer.Core.Localization.AppStrings.Get("web.detail.tracks.autoSummary", new Dictionary<string, object?> { ["summary"] = SiloPlayer.Core.Localization.AppStrings.Get("web.detail.subtitles.off") });
            return;
        }
        SubtitlesSummary.Text = FormatSubtitleTrackSummary(subs[idx]);
    }

    private MediaItemDetail? PreviewCatalogItem => _watchDetail == null &&
        ViewModel.Item is { Type: "movie" or "episode" } item &&
        (_playableContentId == null || item.ContentId == _playableContentId) &&
        item.Versions?.Any(v => v.FileId == _selectedVersion?.FileId) == true ? item : null;

    private SubtitleTrackSignature? PreviewSubtitleSignature =>
        _watchDetail?.EffectiveSubtitleTrackSignature ?? PreviewCatalogItem?.EffectiveSubtitleTrackSignature;

    private static string FormatAutoSubtitleSummary(object? candidate) => candidate switch
    {
        VersionSubtitleTrack track => FormatSubtitleTrackSummary(track),
        SubtitleEntry download => FormatDownloadedSubtitleSummary(download),
        _ => AppStrings.Get("web.detail.subtitles.off"),
    };

    // Return the original catalog or downloaded row so checkmarks retain source identity.
    private object? ResolveAutoSubtitle(List<VersionSubtitleTrack> subs)
    {
        var item = PreviewCatalogItem;
        if (_selectedVersion == null || (_watchDetail == null && item == null)) return null;

        // Effective (server-resolved per-series) values win over profile-level settings.
        var mode = _watchDetail?.EffectiveSubtitleMode ?? item?.EffectiveSubtitleMode;
        var preferredLang = _watchDetail?.EffectiveSubtitleLanguage ?? item?.EffectiveSubtitleLanguage;
        var showForced = _watchDetail?.EffectiveShowForcedSubtitles ?? item?.EffectiveShowForcedSubtitles;
        // Prefer effective values, then an available cached profile. This cache
        // can be stale; an absent profile retains the generic defaults below.
        if (App.Services.GetRequiredService<AuthService>().SelectedProfile is { } profile)
        {
            if (string.IsNullOrEmpty(mode)) mode = profile.SubtitleMode;
            if (preferredLang == null && !string.IsNullOrWhiteSpace(profile.SubtitleLanguage))
                preferredLang = profile.SubtitleLanguage;
            showForced ??= profile.ShowForcedSubtitles;
        }

        // Audio language for the current version + selected track (drives "same as audio" logic).
        string? audioLang = null;
        var tracks = _selectedVersion.AudioTracks;
        if (tracks != null && tracks.Count > 0)
        {
            var autoIdx = _selectedVersion.EffectiveAudioTrackIndex ?? -1;
            if (autoIdx < 0 || autoIdx >= tracks.Count) autoIdx = tracks.FindIndex(t => t.Default);
            if (autoIdx < 0) autoIdx = 0;
            var activeIdx = _selectedAudioTrackIndex ?? autoIdx;
            if (activeIdx >= 0 && activeIdx < tracks.Count)
                audioLang = tracks[activeIdx].Language;
            if (string.IsNullOrEmpty(audioLang) &&
                _selectedVersion.EffectiveAudioTrackIndex == activeIdx)
                audioLang = _selectedVersion.EffectiveAudioLanguage;
        }

        // A track index can occur in both embedded and external sections.
        // Resolve against catalog positions, independent of display order.
        var candidates = SubtitleAutoSelect.BuildCandidates(subs, catalogPositions: true);
        for (var i = 0; i < _downloadedSubtitles.Count; i++)
        {
            var entry = _downloadedSubtitles[i];
            if (SubtitleAutoSelect.CanServerDeliverCodec(entry.Format))
                candidates.Add(new(subs.Count + i, entry.Language, "downloaded", false,
                    entry.Format, DownloadedSubtitleLabel(entry), entry.HearingImpaired));
        }
        var idx = SubtitleAutoSelect.Resolve(new SubtitleAutoSelect.Options(
            Mode: SubtitleAutoSelect.NormalizeSubtitleMode(mode),
            Tracks: candidates,
            PreferredLanguage: preferredLang,
            FallbackLanguage: _watchDetail?.EffectiveSubtitleFallbackLanguage ?? item?.EffectiveSubtitleFallbackLanguage,
            AudioLanguage: audioLang,
            ProfileLanguage: App.Services.GetRequiredService<Core.Services.AuthService>()
                .SelectedProfile?.Language,
            ShowForcedSubtitles: showForced ?? true,
            PreferredTrackSignature: PreviewSubtitleSignature,
            SavedTrackIndex: _watchDetail?.SavedSubtitleTrackIndex));

        if (idx is not int position) return null;
        return position < subs.Count ? subs[position] : _downloadedSubtitles[position - subs.Count];
    }

    /// <summary>Current WebUI pill label: "English · SRT", "Japanese (Forced) · ASS", etc.</summary>
    private static string FormatSubtitleTrackSummary(VersionSubtitleTrack sub)
    {
        var name = SubtitleAutoSelect.PreferenceLanguage(sub.Language) is { Length: > 0 } language
            ? MediaLanguageCatalog.Label(language)
            : !string.IsNullOrWhiteSpace(sub.Title)
                ? sub.Title!
                : SiloPlayer.Core.Localization.AppStrings.Get("web.detail.subtitles.unknown");
        if (sub.HearingImpaired == true &&
            !System.Text.RegularExpressions.Regex.IsMatch(name, @"\b(?:sdh|cc|hi)\b",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            name += " " + SiloPlayer.Core.Localization.AppStrings.Get("web.detail.subtitles.sdhMarker");
        if (sub.Forced == true &&
            !name.Contains("forced", StringComparison.OrdinalIgnoreCase))
            name += " " + SiloPlayer.Core.Localization.AppStrings.Get("web.detail.subtitles.forcedMarker");

        var format = SubtitleFormatLabel(sub.Codec);
        return string.IsNullOrEmpty(format) ? name : $"{name} · {format}";
    }

    private static Button CreateTrackSelectionRow(
        string title,
        string? description,
        IReadOnlyList<string> badges,
        bool active)
    {
        var titleRow = new WrapPanel { HorizontalSpacing = 6, VerticalSpacing = 4 };
        titleRow.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 14,
            FontWeight = Microsoft.UI.Text.FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center,
        });
        foreach (var badge in badges.Where(value => !string.IsNullOrWhiteSpace(value)))
        {
            titleRow.Children.Add(new Border
            {
                Background = (Brush)Application.Current.Resources["SurfaceHoverBrush"],
                BorderBrush = (Brush)Application.Current.Resources["BorderBrush"],
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 1, 5, 1),
                Child = new TextBlock
                {
                    Text = badge,
                    FontSize = 10,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    CharacterSpacing = 30,
                },
            });
        }

        var copy = new StackPanel { Spacing = 3 };
        copy.Children.Add(titleRow);
        if (!string.IsNullOrWhiteSpace(description))
        {
            copy.Children.Add(new TextBlock
            {
                Text = description,
                FontSize = 12,
                Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 2,
            });
        }

        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
        grid.Children.Add(copy);
        if (active)
        {
            var check = new FontIcon
            {
                Glyph = "\uE73E",
                FontSize = 14,
                Foreground = (Brush)Application.Current.Resources["AccentTextBrush"],
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 2, 0, 0),
            };
            Grid.SetColumn(check, 1);
            grid.Children.Add(check);
        }

        var row = new Button
        {
            Content = grid,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Top,
            Padding = new Thickness(12, 9, 12, 9),
            CornerRadius = new CornerRadius(8),
            Background = active
                ? (Brush)Application.Current.Resources["AccentBackgroundBrush"]
                : new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
        };
        AutomationProperties.SetName(row, title);
        return row;
    }

    private static string? SubtitleTrackDescription(VersionSubtitleTrack sub)
    {
        var description = SubtitleAutoSelect.CatalogTitle(sub);
        if (string.IsNullOrWhiteSpace(description)) return null;
        var normalizedDescription = NormalizeSubtitleDisplayToken(description);
        if (normalizedDescription == NormalizeSubtitleDisplayToken(sub.Codec) ||
            normalizedDescription == NormalizeSubtitleDisplayToken(SubtitleFormatLabel(sub.Codec)) ||
            normalizedDescription == NormalizeSubtitleDisplayToken(MediaLanguageCatalog.Label(sub.Language)))
            return null;
        return description;
    }

    private static bool SubtitleSignaturesEqual(SubtitleTrackSignature? left, SubtitleTrackSignature? right)
        => left is not null && right is not null &&
           string.Equals(left.Source, right.Source, StringComparison.OrdinalIgnoreCase) &&
           string.Equals(MediaLanguageCatalog.Normalize(SubtitleAutoSelect.PreferenceLanguage(left.Language)),
               MediaLanguageCatalog.Normalize(SubtitleAutoSelect.PreferenceLanguage(right.Language)), StringComparison.OrdinalIgnoreCase) &&
           string.Equals(SubtitleFormatLabel(left.Codec), SubtitleFormatLabel(right.Codec), StringComparison.OrdinalIgnoreCase) &&
           string.Equals(left.Label?.Trim(), right.Label?.Trim(), StringComparison.OrdinalIgnoreCase) &&
           left.Forced == right.Forced &&
           left.HearingImpaired == right.HearingImpaired;

    private string? PrePlaySubtitlePreferenceId()
        => !string.IsNullOrWhiteSpace(_watchDetail?.SeriesId)
            ? _watchDetail.SeriesId
            : _watchDetail?.ContentId;

    private Task<bool> ResetPrePlaySubtitlePreferenceAsync()
        => PersistPrePlaySubtitlePreferenceAsync(null, null, "auto");

    // Serialize acknowledgements as well as requests. Every successful PUT or
    // DELETE advances rollback, but only the latest choice may request a repaint.
    private async Task<bool> PersistPrePlaySubtitlePreferenceAsync(
        SubtitleTrackSignature? signature,
        int? trackIndex,
        string mode)
    {
        var preferenceId = PrePlaySubtitlePreferenceId();
        var contentId = _watchDetail?.ContentId;
        if (string.IsNullOrWhiteSpace(preferenceId) || contentId == null) { _prePlaySubtitleRollback = null; return true; }
        var client = App.Services.GetRequiredService<SiloApiClient>();
        var owner = client.CaptureContext();
        var api = App.Services.GetRequiredService<PlaybackApi>();
        var fileId = _selectedVersion?.FileId;
        var generation = _prePlaySubtitleGeneration;
        var revision = ++_prePlaySubtitleWriteRevision;
        var choice = (_selectedSubtitleIndex, signature);
        var token = _navigationCts?.Token ?? CancellationToken.None;
        bool OwnsPreference() => !token.IsCancellationRequested && client.IsCurrentContext(owner) &&
            _watchDetail?.ContentId == contentId && PrePlaySubtitlePreferenceId() == preferenceId;
        bool Current() => OwnsPreference() && generation == _prePlaySubtitleGeneration && _selectedVersion?.FileId == fileId;

        void ApplyChoice(WatchDetailResponse detail)
        {
            detail.EffectiveSubtitleLanguage = signature?.Language;
            detail.EffectiveSubtitleMode = mode;
            if (!trackIndex.HasValue)
            {
                detail.EffectiveSubtitleFallbackLanguage = null;
                detail.EffectiveShowForcedSubtitles = null;
            }
            detail.EffectiveSubtitleTrackSignature = signature;
            detail.SavedSubtitleTrackIndex = trackIndex is >= 0 ? trackIndex : null;
        }

        await _prePlaySubtitleWrites.WaitAsync();
        try
        {
            if (trackIndex is int index)
                await api.SaveSubtitlePrefsAsync(owner, preferenceId, new SubtitlePreferenceRequest
                {
                    SubtitleLanguage = signature?.Language ?? "",
                    SubtitleTrackIndex = index,
                    SubtitleMode = mode,
                    TrackSignature = signature,
                }, token);
            else
                await api.DeleteSubtitlePrefsAsync(owner, preferenceId, token);

            if ((trackIndex.HasValue ? !Current() : !OwnsPreference()) || _watchDetail is not { } target) return false;
            ApplyChoice(target);
            _prePlaySubtitleRollback = revision == _prePlaySubtitleWriteRevision ? null : choice;
            if (revision != _prePlaySubtitleWriteRevision) return false;
            if (trackIndex.HasValue) return true;
        }
        catch (Exception ex)
        {
            // Timeouts are failures too; only a retired page or choice is silent.
            if (!Current() || revision != _prePlaySubtitleWriteRevision) return false;
            App.Services.GetRequiredService<ToastService>().Error(ex, SiloPlayer.Core.Localization.ReadableErrorText.Get(ex,
                trackIndex.HasValue
                    ? SiloPlayer.Core.Localization.AppStrings.Get("web.common.toast.subtitles.savePreferenceFailed", fallback: "Failed to save subtitle preference")
                    : SiloPlayer.Core.Localization.AppStrings.Get("web.common.toast.subtitles.resetPreferenceFailed", fallback: "Failed to reset subtitle preference")));
            if (_prePlaySubtitleRollback is not { } saved) return false;
            (_selectedSubtitleIndex, _selectedSubtitleSignature) = saved;
            _prePlaySubtitleRollback = null;
            return true;
        }
        finally { _prePlaySubtitleWrites.Release(); }

        // DELETE is final. Paint Auto now and never serialize later writes behind
        // the optional read of inherited profile/library settings.
        BuildSubtitlesPopoverFlyout(_selectedVersion, false);
        while (OwnsPreference() && revision == _prePlaySubtitleWriteRevision && _watchDetail is { } detail)
        {
            var activeFile = _selectedVersion?.FileId;
            var refreshFile = activeFile == fileId && detail.PreparedFileId == null ? null : activeFile ?? detail.PreparedFileId;
            WatchDetailResponse? inherited;
            try
            {
                inherited = await api.GetWatchDetailAsync(contentId, detail.PreparedLibraryId, refreshFile,
                    token, expectedContext: owner);
            }
            catch (Exception ex) when (ex is ApiException or System.Net.Http.HttpRequestException or
                OperationCanceledException or TimeoutException or System.Text.Json.JsonException)
            {
                inherited = null;
            }
            if (!OwnsPreference() || revision != _prePlaySubtitleWriteRevision || _watchDetail is not { } current) return false;
            if (!ReferenceEquals(current, detail))
            {
                // A refresh started before DELETE may still carry the deleted override.
                ApplyChoice(current);
                BuildSubtitlesPopoverFlyout(_selectedVersion, false);
                continue;
            }
            if (_selectedVersion?.FileId != activeFile) continue;
            if (inherited == null) return false;
            detail.EffectiveSubtitleLanguage = inherited.EffectiveSubtitleLanguage;
            detail.EffectiveSubtitleFallbackLanguage = inherited.EffectiveSubtitleFallbackLanguage;
            detail.EffectiveSubtitleMode = inherited.EffectiveSubtitleMode ?? mode;
            detail.EffectiveShowForcedSubtitles = inherited.EffectiveShowForcedSubtitles;
            return true;
        }
        return false;
    }

    private static string FormatAudioChannels(int channels) => channels switch
    {
        1 => "mono",
        2 => "stereo",
        6 => "5.1",
        8 => "7.1",
        _ => $"{channels} ch",
    };

    private static string FormatTrackBitrate(int bitrate)
    {
        var bitsPerSecond = bitrate < 10_000 ? bitrate * 1000d : bitrate;
        return bitsPerSecond >= 1_000_000
            ? $"{bitsPerSecond / 1_000_000:0.#} Mbps"
            : $"{bitsPerSecond / 1000:0} kbps";
    }

    private static string FormatSampleRate(int sampleRate)
        => sampleRate >= 1000 ? $"{sampleRate / 1000d:0.#} kHz" : $"{sampleRate} Hz";

    private static string NormalizeSubtitleDisplayToken(string? value)
        => new((value ?? "")
            .Trim()
            .ToLowerInvariant()
            .Where(char.IsLetterOrDigit)
            .ToArray());

    private async Task LoadDownloadedSubtitlesAsync(string contentId, int fileId)
    {
        var inventoryRevision = ++_subtitleInventoryRevision;
        var inventoryClient = App.Services.GetRequiredService<SiloApiClient>();
        var inventoryOwner = inventoryClient.CaptureIdentityContext();
        _downloadedSubtitles = [];
        _loadingDownloadedSubtitles = true;
        if (_selectedVersion?.FileId == fileId)
            BuildSubtitlesPopoverFlyout(_selectedVersion, resetSelection: false);

        try
        {
            var response = await App.Services.GetRequiredService<PlaybackApi>()
                .GetSubtitlesAsync(fileId);
            if (inventoryRevision != _subtitleInventoryRevision || !inventoryClient.IsCurrentIdentityContext(inventoryOwner) || !string.Equals(_playableContentId, contentId, StringComparison.Ordinal) ||
                _selectedVersion?.FileId != fileId)
                return;

            _downloadedSubtitles = response.Subtitles ?? [];
            BuildSubtitlesPopoverFlyout(_selectedVersion, resetSelection: false);
        }
        catch
        {
            // Provider subtitles are optional. Embedded and external tracks
            // remain selectable when this companion request is unavailable.
        }
        finally
        {
            if (inventoryRevision == _subtitleInventoryRevision && inventoryClient.IsCurrentIdentityContext(inventoryOwner) && string.Equals(_playableContentId, contentId, StringComparison.Ordinal) &&
                _selectedVersion?.FileId == fileId)
            {
                _loadingDownloadedSubtitles = false;
                BuildSubtitlesPopoverFlyout(_selectedVersion, resetSelection: false);
            }
        }
    }

    private static SubtitleTrackSignature BuildSubtitleSignature(VersionSubtitleTrack sub)
        => new()
        {
            Source = sub.External == true ? "external" : "embedded",
            Language = SubtitleAutoSelect.PreferenceLanguage(sub.Language),
            Codec = sub.Codec,
            Label = SubtitleAutoSelect.CatalogLabel(sub),
            Forced = sub.Forced == true,
            HearingImpaired = sub.HearingImpaired == true,
        };

    private static string DownloadedSubtitleLabel(SubtitleEntry subtitle)
    {
        var release = subtitle.ReleaseName?.Trim();
        var provider = subtitle.Provider?.Trim();
        if (!string.IsNullOrWhiteSpace(release) && !string.IsNullOrWhiteSpace(provider))
            return $"{release} ({provider})";
        if (!string.IsNullOrWhiteSpace(release)) return release;
        if (!string.IsNullOrWhiteSpace(provider)) return provider;
        return Services.PlayerService.LanguageCodeToName(subtitle.Language);
    }

    private static string FormatDownloadedSubtitleSummary(SubtitleEntry subtitle)
    {
        var language = MediaLanguageCatalog.Label(subtitle.Language);
        if (subtitle.HearingImpaired) language += " " + SiloPlayer.Core.Localization.AppStrings.Get("web.detail.subtitles.sdhMarker");
        var format = SubtitleFormatLabel(subtitle.Format);
        return string.IsNullOrEmpty(format) ? language : $"{language} · {format}";
    }

    private SubtitleEntry? FindDownloadedSubtitle(SubtitleTrackSignature signature)
        => _downloadedSubtitles.FirstOrDefault(subtitle =>
            string.Equals(
                MediaLanguageCatalog.Normalize(subtitle.Language),
                MediaLanguageCatalog.Normalize(signature.Language),
                StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrWhiteSpace(signature.Codec) ||
             string.Equals(SubtitleFormatLabel(subtitle.Format), SubtitleFormatLabel(signature.Codec),
                 StringComparison.OrdinalIgnoreCase)) &&
            (string.IsNullOrWhiteSpace(signature.Label) ||
             string.Equals(DownloadedSubtitleLabel(subtitle), signature.Label, StringComparison.OrdinalIgnoreCase)) &&
            subtitle.HearingImpaired == signature.HearingImpaired);

    private static string SubtitleFormatLabel(string? codec)
        => codec?.Trim().ToLowerInvariant() switch
        {
            "ass" or "ssa" => "ASS",
            "srt" or "subrip" => "SRT",
            "vtt" or "webvtt" => "VTT",
            "pgs" or "hdmv_pgs_subtitle" => "PGS",
            "dvd_subtitle" => "DVD",
            "dvb_subtitle" => "DVB",
            null or "" => "",
            _ => codec.Trim().ToUpperInvariant(),
        };

    /// <summary>
    /// Build the WebUI audio summary: "English · AC3 · 5.1".
    /// Mirrors the WebUI <c>formatAudioTrackSummary</c> helper.
    /// </summary>
    private static string FormatAudioTrackSummary(AudioTrackInfo track)
    {
        var parts = new List<string>();
        var lang = !string.IsNullOrWhiteSpace(track.Language)
            ? MediaLanguageCatalog.Label(track.Language)
            : null;
        var title = !string.IsNullOrWhiteSpace(track.Title) ? track.Title : track.EmbeddedTitle;
        if (!string.IsNullOrEmpty(lang)) parts.Add(lang);
        else if (!string.IsNullOrEmpty(title)) parts.Add(title!);
        else parts.Add(SiloPlayer.Core.Localization.AppStrings.Get("web.detail.audio.unknown"));

        if (!string.IsNullOrWhiteSpace(track.Codec))
            parts.Add(VersionRanking.AudioTrackLabel(track));

        if (track.Channels.HasValue)
        {
            var ch = track.Channels.Value switch
            {
                2 => "stereo",
                6 => "5.1",
                8 => "7.1",
                _ => SiloPlayer.Core.Localization.AppStrings.Get("web.common.format.channels.count", new Dictionary<string, object?> { ["count"] = track.Channels.Value, ["count_text"] = (track.Channels.Value).ToString("N0", SiloPlayer.Core.Localization.AppStrings.FormatCulture) }),
            };
            parts.Add(ch);
        }

        return string.Join(" · ", parts);
    }

    private void ConfigureVersionSelectors(
        List<FileVersion> versions,
        List<PlaybackVariant>? variants,
        FileVersion? selected,
        bool isResuming)
    {
        var editions = DetailVersionRanking.Editions(versions, variants);
        var active = editions.FirstOrDefault(edition => edition.AllVersions.Any(file => file.FileId == selected?.FileId))
            ?? editions.FirstOrDefault();
        EditionFlyout.Items.Clear();
        EditionButton.Visibility = editions.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        string Label(DetailVersionRanking.Edition edition) => !string.IsNullOrWhiteSpace(edition.Raw)
            ? edition.Raw : string.IsNullOrWhiteSpace(edition.Key) ? "Standard" : BuildEditionLabel(new PlaybackVariant { EditionKey = edition.Key }, true);
        if (active != null)
        {
            string LocalizedLabel(DetailVersionRanking.Edition edition) =>
                string.IsNullOrWhiteSpace(edition.Raw) && string.IsNullOrWhiteSpace(edition.Key)
                    ? AppStrings.Get("web.detail.versions.standardEdition") : Label(edition);
            MediaItemCardActions.BindText(EditionSummaryText, "Text", element => element.Text = LocalizedLabel(active));
            foreach (var edition in editions)
            {
                var picked = DetailVersionRanking.Rank(edition.Versions, quality: null);
                var option = new MenuFlyoutItem
                {
                    Text = Label(edition) + (picked == null ? "" : "  —  " + BuildQualitySummary(picked)),
                    Tag = edition.Key,
                    Icon = edition == active ? new SymbolIcon(Symbol.Accept) : null,
                };
                MediaItemCardActions.BindText(option, "Text", element => element.Text = LocalizedLabel(edition) + (picked == null ? "" : "  —  " + BuildQualitySummary(picked)));
                option.Click += (_, _) => ChooseDetailAuto(versions, variants, edition.Key);
                EditionFlyout.Items.Add(option);
            }
        }
        BuildVersionFlyout(active?.Versions ?? versions, isResuming, versions, variants);
    }
    internal static string BuildEditionLabel(PlaybackVariant variant, bool hasNamedEditions)
    {
        if (!string.IsNullOrWhiteSpace(variant.EditionRaw)) return variant.EditionRaw.Trim();
        if (!string.IsNullOrWhiteSpace(variant.EditionKey))
        {
            return string.Join(" ", variant.EditionKey
                .Split(['_', '-'], StringSplitOptions.RemoveEmptyEntries)
                .Select(part => part.Equals("imax", StringComparison.OrdinalIgnoreCase)
                    ? "IMAX"
                    : char.ToUpperInvariant(part[0]) + part[1..]));
        }
        return hasNamedEditions ? SiloPlayer.Core.Localization.AppStrings.Get("web.detail.versions.standardEdition") : SiloPlayer.Core.Localization.AppStrings.Get("web.detail.versions.editionFallback");
    }

    private void UpdateSelectedVersionUi(FileVersion version)
    {
        BuildAudioTracksFlyout(version);
        BuildSubtitlesPopoverFlyout(version);
        VersionSummaryText.Text = DetailVersionSummary(version);
        UpdateSelectedVersionHeroSummary(version);
        BuildMoreFlyout();
        SyncTitleRecapVersion();
    }

    private void UpdateSelectedVersionHeroSummary(FileVersion version)
    {
        var item = ViewModel.Item;
        if (item == null)
            return;

        UpdateQualityBadgesFromItemData(item);

        var variants = _watchDetail?.PlaybackVariants ?? item.PlaybackVariants;
        var selectedVariant = variants?.FirstOrDefault(variant =>
            variant.Parts.Any(part => part.Versions.Any(candidate => candidate.FileId == version.FileId)));
        var multipart = selectedVariant != null &&
            (selectedVariant.PartCount > 1 || selectedVariant.Parts.Count > 1);
        var durationSeconds = multipart && selectedVariant?.TotalDuration is > 0
            ? selectedVariant.TotalDuration.Value
            : version.Duration;

        if (durationSeconds > 0)
        {
            var minutes = (int)Math.Round(durationSeconds / 60d, MidpointRounding.AwayFromZero);
            RuntimeText.Text = minutes >= 60
                ? $"{minutes / 60}H {minutes % 60}M"
                : $"{minutes}M";
        }
        else
        {
            RuntimeText.Text = ViewModel.RuntimeDisplay.ToUpperInvariant();
        }

        MetaDot2.Visibility = Visibility.Collapsed;
    }

    private void BuildVersionFlyout(
        List<FileVersion> versions,
        bool isResuming,
        List<FileVersion>? allVersions = null,
        List<PlaybackVariant>? variants = null)
    {
        VersionFlyout.Items.Clear();
        // VersionDropdown.tsx scopes the Version control to the currently
        // selected edition. If that edition has only one file, the Edition
        // control remains visible but the redundant Version pill does not.
        VersionDropdownButton.Visibility = versions.Count > 1
            ? Visibility.Visible
            : Visibility.Collapsed;

        // "Play from Start" option when resuming
        if (isResuming)
        {
            var playFromStart = new MenuFlyoutItem { Text = "Play from Start" };
            playFromStart.Click += PlayFromStart_Click;
            VersionFlyout.Items.Add(playFromStart);

            if (versions.Count > 1)
            {
                VersionFlyout.Items.Add(new MenuFlyoutSeparator());
            }
        }

        if (versions.Count > 1)
        {
            var automatic = new MenuFlyoutItem
            {
                Text = "Auto", Tag = "auto",
                Icon = !IsSelectedVersionPinned ? new SymbolIcon(Symbol.Accept) : null,
            };
            automatic.Click += (_, _) => ChooseDetailAuto(allVersions ?? versions, variants);
            VersionFlyout.Items.Add(automatic);
        }
        // Version options (only show if multiple). Sort by resolution
        // descending (4K → 1080p → 720p → SD), matching webui
        // sortByResolution. Ties keep server order.
        if (versions.Count > 1)
        {
            foreach (var version in OrderVersionsForMenu(versions))
            {
                // Webui buildQualitySummary: "2160p · HEVC · HDR · TrueHD"
                // — resolution, video codec, HDR tag (if any), normalized
                // audio codec label. Joined with middle dots.
                var quality = BuildQualitySummary(version);

                // Webui subtitle line: "45.0 GB · Remux" — file size in
                // human-friendly units plus an extracted release hint
                // (Remux / WEB-DL / BluRay / etc.) derived from the filename.
                var detail = BuildVersionDetailLine(version);
                var label = detail.Length == 0 ? quality : quality + "  \u2014  " + detail;

                var item = new MenuFlyoutItem { Text = label, Tag = version.FileId, Icon = IsSelectedVersionPinned && _selectedVersion?.FileId == version.FileId ? new SymbolIcon(Symbol.Accept) : null };
                var fileVersion = version;
                item.Click += (_, _) =>
                {
                    SelectExplicitVersion(fileVersion);
                    UpdateSelectedVersionUi(fileVersion);
                    ConfigureVersionSelectors(allVersions ?? versions, variants, fileVersion, isResuming);

                };
                VersionFlyout.Items.Add(item);
            }
        }
    }

    // ─── Version formatting helpers (webui lib/quality.ts parity) ──────

    private void SelectExplicitVersion(FileVersion version)
    {
        EnsureDetailVersionOwner();
        _detailVersions.SelectFile(version);
        _selectedVersion = version;
        _selectedVersionWasExplicit = true;
        _selectedVersionOwner = App.Services.GetRequiredService<SiloApiClient>().CaptureIdentityContext();
    }

    private FileVersion RetainExplicitVersion(IReadOnlyList<FileVersion> versions, FileVersion automatic)
    {
        if (IsSelectedVersionPinned && versions.FirstOrDefault(version => version.FileId == _selectedVersion?.FileId) is { } selected)
            return selected;
        _selectedVersionWasExplicit = false;
        _selectedVersionOwner = null;
        return automatic;
    }

    /// <summary>
    /// Build the main quality summary line for a file version. Matches the
    /// webui <c>buildQualitySummary</c> output format
    /// <c>"2160p · HEVC · HDR · TrueHD"</c>. Empty fields are skipped.
    /// </summary>
    internal static string BuildQualitySummary(FileVersion version)
    {
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(version.Resolution))
            parts.Add(version.Resolution);
        if (!string.IsNullOrEmpty(version.CodecVideo))
            parts.Add(version.CodecVideo.ToUpperInvariant());
        var rangeLabel = MediaVideoRange.Label(version);
        if (!string.IsNullOrEmpty(rangeLabel))
            parts.Add(rangeLabel);
        var audio = string.IsNullOrWhiteSpace(version.CodecAudio)
            ? null
            : VersionRanking.VersionAudioLabel(version);
        if (!string.IsNullOrEmpty(audio))
            parts.Add(audio!);
        if (parts.Count == 0 && !string.IsNullOrWhiteSpace(version.Container))
            parts.Add(version.Container.ToUpperInvariant());
        return string.Join(" \u00B7 ", parts);
    }

    internal static IEnumerable<FileVersion> OrderVersionsForMenu(IEnumerable<FileVersion> versions)
        => versions.OrderByDescending(version => ResolutionRank(version.Resolution?.Trim() ?? "", includeSd: false));

    internal static string BuildVersionDetailLine(FileVersion version)
        => string.Join(" · ", new[] { FormatFileSize(version.FileSize), ExtractReleaseHint(version.FileName) }
            .Where(part => !string.IsNullOrEmpty(part)));

    /// <summary>
    /// Normalizes raw audio codec strings to human-friendly labels. Matches
    /// webui <c>mapAudioLabel</c>: TRUEHD → TrueHD, DTSHDMA → DTS-HD MA,
    /// etc. Appends channel count when available ("5.1", "7.1").
    /// </summary>
    private static string? NormalizeAudioCodec(string? codec, int? channels)
    {
        if (string.IsNullOrWhiteSpace(codec)) return null;
        string upper = codec.ToUpperInvariant();
        string label = upper switch
        {
            "TRUEHD" => "TrueHD",
            "DTSHDMA" or "DTS-HD MA" or "DTSHD" => "DTS-HD MA",
            "DTSHDHRA" => "DTS-HD HRA",
            "DTSX" or "DTS:X" => "DTS:X",
            "EAC3" => "E-AC3",
            "AC3" => "AC3",
            "AAC" => "AAC",
            "FLAC" => "FLAC",
            "OPUS" => "Opus",
            "MP3" => "MP3",
            "VORBIS" => "Vorbis",
            _ => codec,
        };
        if (channels.HasValue && channels.Value > 0)
        {
            string chLabel = channels.Value switch
            {
                1 => "Mono",
                2 => "Stereo",
                6 => "5.1",
                8 => "7.1",
                _ => $"{channels.Value}ch",
            };
            label += $" {chLabel}";
        }
        return label;
    }

    /// <summary>
    /// Format a file size in bytes to a human-friendly string like
    /// "45.0 GB" or "720 MB". Uses decimal (1000) not binary (1024) to
    /// match webui <c>formatFileSize</c>.
    /// </summary>
    private static string FormatFileSize(long bytes)
    {
        if (bytes <= 0) return "";
        double gb = bytes / 1_000_000_000.0;
        if (gb >= 1) return SiloPlayer.Core.Localization.AppStrings.Get("web.common.format.size.gb", new Dictionary<string, object?> { ["size"] = gb.ToString("F1", SiloPlayer.Core.Localization.AppStrings.FormatCulture) });
        double mb = bytes / 1_000_000.0;
        return SiloPlayer.Core.Localization.AppStrings.Get("web.common.format.size.mb", new Dictionary<string, object?> { ["size"] = mb.ToString("F0", SiloPlayer.Core.Localization.AppStrings.FormatCulture) });
    }

    /// <summary>
    /// Extract a release-type hint from a filename — Remux / WEB-DL /
    /// WEBRip / BluRay / BDRip / HDTV / DVDRip. Case-insensitive match.
    /// Mirrors webui <c>extractSourceHint</c>.
    /// </summary>
    private static string? ExtractReleaseHint(string? fileName)
    {
        if (string.IsNullOrEmpty(fileName)) return null;
        var upper = fileName.ToUpperInvariant();
        if (upper.Contains("REMUX")) return "Remux";
        if (upper.Contains("WEB-DL") || upper.Contains("WEBDL")) return "WEB-DL";
        if (upper.Contains("WEBRIP")) return "WEBRip";
        if (upper.Contains("BLURAY") || upper.Contains("BLU-RAY") || upper.Contains("BDMUX")) return "BluRay";
        if (upper.Contains("BDRIP")) return "BDRip";
        if (upper.Contains("HDTV")) return "HDTV";
        if (upper.Contains("DVDRIP")) return "DVDRip";
        return null;
    }

    /// <summary>
    /// Rank for resolution-descending sort. Larger numbers sort first.
    /// Unknown values land at 0 (bottom of the list).
    /// </summary>
    private static int ResolutionRank(string resolution, bool includeSd = true)
    {
        if (string.IsNullOrEmpty(resolution)) return 0;
        var r = resolution.ToLowerInvariant();
        return r switch
        {
            "8k" or "4320p" => 4320,
            "2160p" or "4k" => 2160,
            "1440p" => 1440,
            "1080p" => 1080,
            "720p" => 720,
            "480p" => 480,
            "sd" when includeSd => 300,
            _ => 0,
        };
    }

    // ===== Similar Items ("More Like This") =====

    private async Task LoadSimilarItemsAsync()
    {
        var requestedContentId = ViewModel.Item?.ContentId;
        await ViewModel.LoadSimilarCommand.ExecuteAsync(null);

        if (!string.Equals(_currentContentId, requestedContentId, StringComparison.Ordinal))
            return;

        RenderSimilarItems();
    }

    private void OnSimilarItemsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        => DispatcherQueue.TryEnqueue(() => { if (IsLoaded) RenderSimilarItems(); });

    private void RenderSimilarItems()
    {
        SimilarLoadingSkeleton.Visibility = Visibility.Collapsed;
        SimilarLoadError.Visibility = Visibility.Collapsed;
        SimilarPanel.Visibility = ViewModel.SimilarLoadFailed
            ? Visibility.Collapsed
            : Visibility.Visible;

        if (ViewModel.SimilarLoadFailed)
        {
            SimilarSection.Visibility = Visibility.Collapsed;
            return;
        }

        if (ViewModel.SimilarItems.Count == 0)
        {
            SimilarSection.Visibility = Visibility.Collapsed;
            return;
        }

        SimilarSection.Visibility = Visibility.Visible;
        var wanted = ViewModel.SimilarItems.ToHashSet();
        foreach (var child in SimilarPanel.Children.OfType<RecommendationPosterCard>().Where(child => child.Tag is not MediaItem item || !wanted.Contains(item)).ToArray())
            SimilarPanel.Children.Remove(child);
        for (var index = 0; index < ViewModel.SimilarItems.Count; index++)
        {
            var item = ViewModel.SimilarItems[index];
            var card = SimilarPanel.Children.OfType<RecommendationPosterCard>().FirstOrDefault(card => ReferenceEquals(card.Tag, item));
            if (card == null) { card = new RecommendationPosterCard(item) { Tag = item }; SimilarPanel.Children.Insert(index, card); }
            else if (SimilarPanel.Children.IndexOf(card) != index) { SimilarPanel.Children.Remove(card); SimilarPanel.Children.Insert(index, card); }
        }
        UpdateResponsiveLayout(ActualWidth);
    }

    // ===== Hero Crew Line =====

    private static string? AirDateYear(string? value)
        => !string.IsNullOrWhiteSpace(value) && value.Length >= 4
            ? value[..4]
            : null;

    private static string FormatDetailDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        if (CalendarDateValue.TryParse(value, TimeZoneInfo.Local, out var calendarDay))
            return DateTimeDisplay.FormatDate(calendarDay, medium: true);
        return DateTimeOffset.TryParse(
                value,
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal |
                System.Globalization.DateTimeStyles.AdjustToUniversal,
                out var parsed)
            ? DateTimeDisplay.FormatDate(parsed, medium: true)
            : value;
    }

    private void BuildHeroCrewLine(MediaItemDetail item)
        => SiloPlayer.Controls.MediaItemCardActions.BindText(HeroCrewLine, "Crew", _ => RefreshHeroCrewLine(item));

    private void RefreshHeroCrewLine(MediaItemDetail item)
    {
        // EbookContent.tsx crewLine: muted "By" and the extension authors
        // (crew Author only as a fallback). This refresher owns the line, so a
        // later localization refresh cannot replace it with an empty movie line.
        if (item.Type.Equals("ebook", StringComparison.OrdinalIgnoreCase))
        {
            var names = PeopleNames(item.Ebook?.Authors, item.Crew, "Author");
            HeroCrewLine.Inlines.Clear();
            if (names.Count > 0)
            {
                const string marker = "";
                var parts = SiloPlayer.Core.Localization.AppStrings.Get("web.detail.books.byAuthor", new Dictionary<string, object?> { ["author"] = marker }, fallback: "By " + marker).Split(marker);
                for (var index = 0; index < parts.Length; index++)
                {
                    if (parts[index].Length > 0)
                        HeroCrewLine.Inlines.Add(new Run { Text = parts[index], Foreground = (Brush)Application.Current.Resources["TertiaryTextBrush"] });
                    if (index < parts.Length - 1)
                        HeroCrewLine.Inlines.Add(new Run { Text = string.Join(", ", names), FontWeight = Microsoft.UI.Text.FontWeights.Medium, Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"] });
                }
            }
            HeroCrewLine.Visibility = names.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            return;
        }
        var crew = item.Crew ?? [];
        var leadJob = item.Type == "series" && crew.Any(c => c.Job == "Creator") ? "Creator" : "Director";
        var directors = crew.Where(c => c.Job == leadJob).DistinctBy(c => c.Name).Take(2).ToList();
        var writers = crew.Where(c => c.Job.Equals("Writer", StringComparison.OrdinalIgnoreCase) || c.Job.Equals("Screenplay", StringComparison.OrdinalIgnoreCase)).DistinctBy(c => c.Name).Take(2).ToList();
        var authors = crew.Where(c => c.Job.Equals("Author", StringComparison.OrdinalIgnoreCase)).DistinctBy(c => c.Name).Take(3).ToList();
        var genres = item.Type is "movie" or "series" ? item.Genres ?? [] : [];

        HeroCrewLine.Inlines.Clear();
        var hasSegment = false;
        void AddSeparator()
        {
            if (hasSegment)
                HeroCrewLine.Inlines.Add(new Run { Text = "  \u00B7  ", Foreground = (Brush)Application.Current.Resources["TertiaryTextBrush"] });
            hasSegment = true;
        }
        void AddPeople(string label, List<CrewMember> people)
        {
            if (people.Count == 0) return;
            AddSeparator();
            HeroCrewLine.Inlines.Add(new Run { Text = label, Foreground = (Brush)Application.Current.Resources["TertiaryTextBrush"] });
            for (var i = 0; i < people.Count; i++)
            {
                if (i > 0) HeroCrewLine.Inlines.Add(new Run { Text = ", " });
                var person = people[i];
                if (string.IsNullOrWhiteSpace(person.PersonId))
                {
                    HeroCrewLine.Inlines.Add(new Run { Text = person.Name });
                    continue;
                }
                var personId = person.PersonId;
                var link = new Hyperlink
                {
                    UnderlineStyle = UnderlineStyle.None,
                    Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
                };
                link.Inlines.Add(new Run { Text = person.Name });
                link.Click += (_, _) => App.Services.GetRequiredService<NavigationService>()
                    .Navigate<PersonDetailPage>(personId);
                HeroCrewLine.Inlines.Add(link);
            }
        }

        AddPeople(SiloPlayer.Core.Localization.AppStrings.Get("web.detail.overview.byAuthors") + " ", authors);
        AddPeople((item.Type == "series" ? SiloPlayer.Core.Localization.AppStrings.Get("web.detail.overview.createdBy") : SiloPlayer.Core.Localization.AppStrings.Get("web.detail.overview.directedBy")) + " ", directors);
        AddPeople(SiloPlayer.Core.Localization.AppStrings.Get("web.detail.overview.writtenBy") + " ", writers);
        if (genres.Count > 0)
        {
            AddSeparator();
            for (var i = 0; i < genres.Count; i++)
            {
                if (i > 0)
                    HeroCrewLine.Inlines.Add(new Run { Text = "  \u00B7  ", Foreground = (Brush)Application.Current.Resources["TertiaryTextBrush"] });
                HeroCrewLine.Inlines.Add(new Run { Text = genres[i] });
            }
        }

        HeroCrewLine.Visibility = hasSegment ? Visibility.Visible : Visibility.Collapsed;
    }

    // ===== Season Episode Loading =====

    private Task UpdateSeriesLayoutAsync(string seriesContentId, CancellationToken ct, bool reloadEpisodes = false)
    {
        if (!IsActiveDetail(seriesContentId, ct) || ViewModel.Item?.Type != "series")
            return Task.CompletedTask;

        SeasonsLoadingSkeleton.Visibility = Visibility.Collapsed;
        RenderEpisodeOrderSummary();
        if (!ViewModel.SeasonsLoadFailed) BuildSeasonCards();
        if (!ViewModel.SeasonsLoadFailed && ViewModel.Seasons.Count == 1)
        {
            var season = ViewModel.Seasons[0];
            SeasonsSection.Visibility = Visibility.Collapsed;
            SeasonsScrollViewer.Visibility = Visibility.Collapsed;
            if (_singleSeasonEpisodesCts is { IsCancellationRequested: false }
                && _singleSeasonEpisodesContentId == season.ContentId
                && _singleSeasonEpisodesTask is { IsCompleted: false })
                return _singleSeasonEpisodesTask;

            // State-only notifications must keep the mounted rows and their focus.
            if (!reloadEpisodes && EpisodesSection.Visibility == Visibility.Visible && EpisodesLoadError.Visibility != Visibility.Visible
                && ViewModel.EpisodesSeasonContentId == season.ContentId)
                return Task.CompletedTask;

            _singleSeasonEpisodesCts?.Cancel();
            _singleSeasonEpisodesCts?.Dispose();
            _singleSeasonEpisodesCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _singleSeasonEpisodesContentId = season.ContentId;
            return _singleSeasonEpisodesTask = ShowSingleSeasonEpisodesAsync(season, seriesContentId, _singleSeasonEpisodesCts.Token);
        }

        // Retire a single-season query before it can repopulate a now-hidden grid.
        _singleSeasonEpisodesCts?.Cancel();
        _singleSeasonEpisodesCts?.Dispose();
        _singleSeasonEpisodesCts = null;
        _singleSeasonEpisodesTask = null;
        _singleSeasonEpisodesContentId = null;
        var showSeasons = !ViewModel.SeasonsLoadFailed && ViewModel.Seasons.Count > 1;
        SeasonsSection.Visibility = showSeasons ? Visibility.Visible : Visibility.Collapsed;
        SeasonsScrollViewer.Visibility = showSeasons ? Visibility.Visible : Visibility.Collapsed;
        EpisodesSection.Visibility = Visibility.Collapsed;
        return Task.CompletedTask;
    }

    private async Task<bool> ShowSingleSeasonEpisodesAsync(
        Season singleSeason,
        string seriesContentId,
        CancellationToken ct = default)
    {
        var catalog = App.Services.GetRequiredService<CatalogApi>();
        var context = catalog.CaptureContext();
        SeasonsLoadingSkeleton.Visibility = Visibility.Collapsed;
        SeasonsScrollViewer.Visibility = Visibility.Collapsed;
        SeasonsSection.Visibility = Visibility.Collapsed;
        EpisodesSection.Visibility = Visibility.Visible;
        EpisodesLoadingSkeleton.Visibility = Visibility.Visible;
        EpisodesLoadError.Visibility = Visibility.Collapsed;
        EpisodesEmptyState.Visibility = Visibility.Collapsed;
        EpisodesPanel.Visibility = Visibility.Collapsed;

        // Match the current WebUI's single-season flow: once a series resolves to
        // one season, the visible Episodes row is loaded through the canonical
        // season item endpoint. That preserves specials (season 0) and any server
        // semantics attached to the season content_id instead of relying on the
        // legacy /series/{id}/seasons/{num}/episodes route.
        var loaded = await LoadSeasonEpisodesAsync(
            singleSeason.ContentId,
            singleSeason.SeasonNumber,
            ct);

        if (_currentContentId != seriesContentId || ViewModel.Item?.ContentId != seriesContentId)
            return false;
        if (ct.IsCancellationRequested || !catalog.IsCurrentContext(context)
            || ViewModel.Seasons.Count != 1 || ViewModel.Seasons[0].ContentId != singleSeason.ContentId)
            return false;

        EpisodesLoadingSkeleton.Visibility = Visibility.Collapsed;
        EpisodesLoadError.Visibility = loaded ? Visibility.Collapsed : Visibility.Visible;
        EpisodesPanel.Visibility = loaded ? Visibility.Visible : Visibility.Collapsed;
        if (loaded)
            BuildEpisodeRows();
        return loaded;
    }

    private async Task ReloadRemappedSeasonEpisodesAsync(MediaItemDetail item, CancellationTokenSource navigation)
    {
        var catalog = App.Services.GetRequiredService<CatalogApi>();
        var context = catalog.CaptureContext();
        var parentId = item.SeriesId;
        var parentRevision = ViewModel.ParentPlaybackRevision;
        var libraryId = ViewModel.LibraryId;
        bool Current() => !navigation.IsCancellationRequested && ReferenceEquals(_navigationCts, navigation)
            && ReferenceEquals(ViewModel.Item, item) && item.SeriesId == parentId
            && ViewModel.ParentPlaybackRevision == parentRevision
            && ViewModel.LibraryId == libraryId && catalog.IsCurrentContext(context);
        ViewModel.IsEpisodesLoading = true;
        ContentScroll.Visibility = Visibility.Visible;
        SeasonEpisodesFatalError.Visibility = Visibility.Collapsed;
        EpisodesSection.Visibility = Visibility.Visible;
        EpisodesLoadingSkeleton.Visibility = Visibility.Visible;
        EpisodesEmptyState.Visibility = Visibility.Collapsed;
        EpisodesLoadError.Visibility = Visibility.Collapsed;
        EpisodesPanel.Visibility = Visibility.Collapsed;
        try
        {
            var loaded = await LoadSeasonEpisodesAsync(item.ContentId, item.SeasonNumber ?? 0, navigation.Token);
            if (!Current()) return;
            EpisodesLoadingSkeleton.Visibility = Visibility.Collapsed;
            EpisodesLoadError.Visibility = loaded ? Visibility.Collapsed : Visibility.Visible;
            EpisodesPanel.Visibility = loaded ? Visibility.Visible : Visibility.Collapsed;
            if (loaded) BuildEpisodeRows();
            ApplySeasonAction();
        }
        finally
        {
            // A newer remap or navigation owns its own loading indicator.
            if (Current()) ViewModel.IsEpisodesLoading = false;
        }
    }

    private Task<bool> LoadSeasonEpisodesAsync(string seasonContentId, int seasonNumber, CancellationToken ct = default)
        => LoadSeasonEpisodesCoreAsync(seasonContentId, seasonNumber, ct, null);

    private async Task<bool> LoadSeasonEpisodesCoreAsync(
        string seasonContentId,
        int seasonNumber,
        CancellationToken ct,
        IReadOnlyList<Episode>? preparedEpisodes)
    {
        ++_seasonEpisodesLoads;
        try
        {
            var catalogApi = App.Services.GetRequiredService<SiloPlayer.Core.Api.CatalogApi>();
            var ownerContentId = _currentContentId;
            var libraryId = ViewModel.LibraryId;
            var item = ViewModel.Item;
            var parentId = item?.SeriesId;
            var parentRevision = ViewModel.ParentPlaybackRevision;
            var context = catalogApi.CaptureContext();
            IReadOnlyList<Episode>? episodes;
            var attempt = 0;
            while (true)
            {
                var revision = ViewModel.WatchedStateRevision;
                var remoteRevision = ViewModel.RemoteStateRevision;
                episodes = preparedEpisodes ?? (await catalogApi.GetItemEpisodesAsync(seasonContentId, libraryId, ct)).Episodes;
                if (ct.IsCancellationRequested || _currentContentId != ownerContentId || ViewModel.LibraryId != libraryId
                    || !ReferenceEquals(ViewModel.Item, item) || item?.SeriesId != parentId
                    || ViewModel.ParentPlaybackRevision != parentRevision
                    || !catalogApi.IsCurrentContext(context)) return false;
                if (revision == ViewModel.WatchedStateRevision && remoteRevision == ViewModel.RemoteStateRevision) break;
                if (++attempt == 3) return false;
            }
            if (episodes != null)
            {
                ViewModel.SelectedSeasonNumber = seasonNumber;
                ViewModel.EpisodesSeasonContentId = seasonContentId;
                ViewModel.Episodes.Clear();
                foreach (var ep in episodes)
                    ViewModel.Episodes.Add(ep);
            }
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            _seasonEpisodesErrorMessage = () => MediaItemCardActions.Problem(ex, SiloPlayer.Core.Localization.AppStrings.Get(
                DetailFailurePolicy.Classify(ex) == DetailFailureKind.NotFound ? "web.detail.seasons.notFound"
                    : DetailFailurePolicy.Classify(ex) == DetailFailureKind.AccessDenied ? "web.detail.page.unavailableTitle" : "web.detail.page.itemLoadFailed",
                fallback: DetailFailurePolicy.Message(DetailFailurePolicy.Classify(ex))));
            System.Diagnostics.Debug.WriteLine($"Season episodes load failed for {seasonContentId}: {ex}");
            return false;
        }
        finally { --_seasonEpisodesLoads; }
    }

    private void ShowSeasonEpisodesFatalError(MediaItemDetail season)
    {
        ContentScroll.Visibility = Visibility.Collapsed;
        SiloPlayer.Controls.MediaItemCardActions.BindText(SeasonEpisodesBackButton, "Content", element => element.Content = SiloPlayer.Core.Localization.AppStrings.Get("web.detail.seasons.backToSeries", new Dictionary<string, object?> { ["title"] = season.SeriesTitle ?? SiloPlayer.Core.Localization.AppStrings.Get("web.detail.hero.typeSeries") }));
        MediaItemCardActions.BindText(SeasonEpisodesFatalErrorText, "Text", element => element.Text = _seasonEpisodesErrorMessage());
        SeasonEpisodesFatalError.Visibility = Visibility.Visible;
    }

    private void SeasonEpisodesBackButton_Click(object sender, RoutedEventArgs e)
    {
        var seriesId = ViewModel.Item?.SeriesId;
        var navigation = App.Services.GetRequiredService<NavigationService>();
        if (!string.IsNullOrWhiteSpace(seriesId))
            navigation.Navigate<ItemDetailPage>(MediaNavigationContext.Detail(seriesId, ViewModel.LibraryId));
        else if (navigation.CanGoBack)
            navigation.GoBack();
        else
            navigation.Navigate<HomePage>();
    }

    // ===== Ambient Glow Color Extraction =====

    /// <summary>
    /// Extracts the dominant saturated color from RGBA pixel data.
    /// Samples center-weighted pixels and picks the most saturated hue.
    /// </summary>
    private static Windows.UI.Color ExtractDominantColor(byte[] rgba, int width, int height)
    {
        long totalR = 0, totalG = 0, totalB = 0;
        int count = 0;

        // Sample a grid of pixels, weighted toward center
        for (int y = height / 4; y < height * 3 / 4; y++)
        {
            for (int x = width / 4; x < width * 3 / 4; x++)
            {
                int idx = (y * width + x) * 4;
                if (idx + 3 >= rgba.Length) continue;
                byte r = rgba[idx], g = rgba[idx + 1], b = rgba[idx + 2], a = rgba[idx + 3];
                if (a < 128) continue;

                // Boost saturated pixels (skip near-gray)
                int max = Math.Max(r, Math.Max(g, b));
                int min = Math.Min(r, Math.Min(g, b));
                int saturation = max - min;
                if (saturation < 20) continue;

                int weight = saturation;
                totalR += r * weight;
                totalG += g * weight;
                totalB += b * weight;
                count += weight;
            }
        }

        if (count == 0)
            return Windows.UI.Color.FromArgb(255, 120, 174, 252); // Default accent blue

        byte avgR = (byte)(totalR / count);
        byte avgG = (byte)(totalG / count);
        byte avgB = (byte)(totalB / count);

        // Boost saturation slightly for more visible glow
        int maxC = Math.Max(avgR, Math.Max(avgG, avgB));
        if (maxC > 0)
        {
            float boost = Math.Min(255f / maxC, 1.4f);
            avgR = (byte)Math.Min(255, avgR * boost);
            avgG = (byte)Math.Min(255, avgG * boost);
            avgB = (byte)Math.Min(255, avgB * boost);
        }

        return Windows.UI.Color.FromArgb(255, avgR, avgG, avgB);
    }

    // ===== Sibling Episodes =====

    private async Task LoadSiblingEpisodesAsync()
    {
        var item = ViewModel.Item;
        if (item?.Type != "episode") return;
        int? seasonNum = item.SeasonNumber;
        if (string.IsNullOrEmpty(item.SeriesId) || seasonNum == null || seasonNum < 0)
        {
            HideSiblingEpisodes();
            return;
        }

        try
        {
            var catalogApi = App.Services.GetRequiredService<SiloPlayer.Core.Api.CatalogApi>();
            var context = catalogApi.CaptureContext();
            EpisodesResponse response;
            while (true)
            {
                var revision = ViewModel.WatchedStateRevision;
                response = await catalogApi.GetEpisodesAsync(item.SeriesId, seasonNum.Value, ViewModel.LibraryId);
                if (!ReferenceEquals(ViewModel.Item, item) || !catalogApi.IsCurrentContext(context)
                    || !IsCurrentDetail(item.ContentId)) return;
                if (revision == ViewModel.WatchedStateRevision) break;
            }

            _siblingEpisodes.Clear();
            _siblingEpisodes.AddRange(response.Episodes ?? []);
            UpdateEpisodeRangePresentation();

            if (_siblingEpisodes.Count <= 1)
            {
                if (_siblingEpisodes.All(row => EpisodeRange.Count(row) == 1)) _siblingEpisodes.Clear();
                HideSiblingEpisodeRail();
                return;
            }

            SiblingEpisodesSection.Visibility = Visibility.Visible;
            SiblingEpisodesLoadingSkeleton.Visibility = Visibility.Collapsed;
            SiblingEpisodesLoadError.Visibility = Visibility.Collapsed;
            SiblingEpisodesScrollViewer.Visibility = Visibility.Visible;
            SiloPlayer.Controls.MediaItemCardActions.BindText(SiblingEpisodesTitle, "Text", element => element.Text = SiloPlayer.Core.Localization.AppStrings.Get("web.detail.episodes.moreEpisodes", fallback: "More Episodes"));
            SiblingEpisodesPanel.Children.Clear();

            var currentEpisodeIndex = BuildSiblingEpisodeCards();
            if (SiblingEpisodesPanel.Children.Count == 0)
            {
                HideSiblingEpisodes();
            }
            else
            {
                UpdateSiblingEpisodeScrollButtons();
                AlignSiblingEpisodeToStart(currentEpisodeIndex);
            }
        }
        catch (Exception ex)
        {
            if (!ReferenceEquals(ViewModel.Item, item) ||
                !string.Equals(_currentContentId, item.ContentId, StringComparison.Ordinal))
                return;
            System.Diagnostics.Debug.WriteLine($"Sibling episodes load failed for {item.ContentId}: {ex}");
            HideSiblingEpisodes();
        }
    }

    private void HideSiblingEpisodes()
    {
        _siblingEpisodes.Clear();
        UpdateEpisodeRangePresentation();
        HideSiblingEpisodeRail();
    }

    private void HideSiblingEpisodeRail()
    {
        RetireSiblingEpisodeScrollRequest();
        SiblingEpisodesSection.Visibility = Visibility.Collapsed;
        SiblingEpisodesLoadingSkeleton.Visibility = Visibility.Collapsed;
        SiblingEpisodesScrollViewer.Visibility = Visibility.Collapsed;
        SiblingEpisodesLoadError.Visibility = Visibility.Collapsed;
        SiblingEpisodesArrowPanel.Visibility = Visibility.Collapsed;
        SiblingEpisodesPanel.Children.Clear();
        _pendingSiblingEpisodeIndex = -1;
    }

    private void AlignSiblingEpisodeToStart(int episodeIndex)
    {
        if (episodeIndex < 0) return;
        _pendingSiblingEpisodeIndex = episodeIndex;
        DispatcherQueue.TryEnqueue(() =>
        {
            SiblingEpisodesScrollViewer.UpdateLayout();
            TryAlignSiblingEpisodeToStart();
        });
    }

    private void TryAlignSiblingEpisodeToStart()
    {
        if (_pendingSiblingEpisodeIndex < 0 ||
            SiblingEpisodesScrollViewer.ViewportWidth <= 0 ||
            SiblingEpisodesScrollViewer.ExtentWidth <= 0)
            return;

        // The WebUI carousel uses Embla with align:"start", then calls
        // scrollTo(currentEpisodeIndex) on mount. Wait until WinUI has measured
        // the horizontal extent before applying the equivalent snap; clamping
        // against an unmeasured ScrollableWidth silently left the row at item 1.
        var cardWidth = SiblingEpisodeCardWidth();
        const double gap = 12d;
        var targetOffset = Math.Clamp(
            _pendingSiblingEpisodeIndex * (cardWidth + gap),
            0,
            Math.Max(0, SiblingEpisodesScrollViewer.ScrollableWidth));
        _pendingSiblingEpisodeIndex = -1;
        ScrollSiblingEpisodesTo(targetOffset, animate: false);
        UpdateSiblingEpisodeScrollButtons();
    }

    // ===== Backdrop Image =====

    private async Task LoadBackdropAsync(MediaItemDetail item, CancellationToken ct)
    {
        if (!TryApplyBackdropThumbhash(item, paint: true)) BackdropImage.ClearValue(Image.SourceProperty);
        if (string.IsNullOrEmpty(item.BackdropUrl)) return;

        await ReadDetailCompanionAsync(item, ct, async current =>
        {
            var imageService = App.Services.GetRequiredService<ImageService>();
            var httpClient = App.Services.GetRequiredService<HttpClient>();

            var bytes = await imageService.GetImageAsync(
                item.ContentId, "backdrop", item.BackdropUrl, httpClient, ct);

            if (!current()) return false;
            if (bytes == null) return imageService.IsKnownUnavailable(item.ContentId, "backdrop", item.BackdropUrl);

            var bitmapImage = new BitmapImage();
            using var stream = new MemoryStream(bytes);
            await bitmapImage.SetSourceAsync(stream.AsRandomAccessStream());

            if (!current()) return false;
            BackdropImage.Source = bitmapImage;
            return true;
        });
    }

    private bool TryApplyBackdropThumbhash(MediaItemDetail item, bool paint)
    {
        if (string.IsNullOrEmpty(item.BackdropThumbhash)) return true;
        try
        {
            var decoded = ThumbhashDecoder.Decode(item.BackdropThumbhash);
            if (paint)
            {
                var bitmap = new WriteableBitmap(decoded.Width, decoded.Height);

                var bgra = new byte[decoded.Rgba.Length];
                for (int i = 0; i < decoded.Rgba.Length; i += 4)
                {
                    bgra[i] = decoded.Rgba[i + 2];
                    bgra[i + 1] = decoded.Rgba[i + 1];
                    bgra[i + 2] = decoded.Rgba[i];
                    bgra[i + 3] = decoded.Rgba[i + 3];
                }

                System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.CopyTo(bgra, bitmap.PixelBuffer);
                bitmap.Invalidate();
                BackdropImage.Source = bitmap;
            }
            AmbientGlowColor.Color = ExtractDominantColor(decoded.Rgba, decoded.Width, decoded.Height);
            return true;
        }
        catch { return false; }
    }

    /// <summary>
    /// Load the 170×255 hero portrait poster via ImageService so it hits the
    /// disk cache (same cache poster cards use). Fires fire-and-forget from
    /// UpdateUI. Failures are silent — poster just stays blank.
    /// </summary>
    private async Task LoadHeroPosterAsync(string posterUrl, CancellationToken ct)
    {
        var item = ViewModel.Item;
        if (item == null) return;
        await ReadDetailCompanionAsync(item, ct, async current =>
        {
            var imageService = App.Services.GetRequiredService<ImageService>();
            var httpClient = App.Services.GetRequiredService<HttpClient>();

            var bytes = await imageService.GetImageAsync(
                item.ContentId, "poster", posterUrl, httpClient, ct);
            if (!current()) return false;
            if (bytes == null) return imageService.IsKnownUnavailable(item.ContentId, "poster", posterUrl);

            var bitmap = new BitmapImage
            {
                DecodePixelWidth = 340, // 2x for crisp on HiDPI
                DecodePixelType = DecodePixelType.Logical,
            };
            using var stream = new MemoryStream(bytes);
            await bitmap.SetSourceAsync(stream.AsRandomAccessStream());
            if (!current()) return false;
            HeroPosterImage.Source = bitmap;
            HeroPosterFallback.Visibility = Visibility.Collapsed;
            return true;
        });
    }

    private long _titleArtRevision;
    private void OnTitleArtPreferenceChanged(object? sender, EventArgs e)
    {
        var client = App.Services.GetRequiredService<SiloPlayer.Core.Api.SiloApiClient>();
        var authority = client.CaptureContext();
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!IsLoaded || !client.IsCurrentContext(authority) || ViewModel.Item is not { } item || _imageCts == null) return;
            if (_isEmbeddedSeason) return;
            if (_seriesScreen is { } screen)
            {
                screen.TitleArtEnabled = null;
                ++_titleArtRevision;
                if (item.Type == "episode")
                {
                    RenderSeriesEpisodeHero(item);
                    return;
                }
            }
            _ = LoadTitleArtPreferenceAsync(item, _imageCts.Token);
        });
    }
    private async Task LoadTitleArtPreferenceAsync(MediaItemDetail item, CancellationToken ct)
    {
        var revision = ++_titleArtRevision;
        if (string.IsNullOrWhiteSpace(item.LogoUrl)) return;
        var client = App.Services.GetRequiredService<SiloPlayer.Core.Api.SiloApiClient>();
        var authority = client.CaptureContext();
        var navigation = _navigationCts;
        // Both the preference read and the awaited logo load own the title area.
        // Reconnect must remount if either is pending or drops a retired response.
        ++_detailArtworkLoads;
        try
        {
            var show = true;
            try
            {
                show = await ReadTitleArtPreferenceAsync(_seriesScreen, ct);
            }
            catch (OperationCanceledException) { return; }
            catch { /* Missing or failed reads resolve to the published contract default. */ }
            if (ct.IsCancellationRequested || revision != _titleArtRevision || !client.IsCurrentContext(authority) || !ReferenceEquals(ViewModel.Item, item)) return;
            HeroLogoImage.Source = null; HeroLogoImage.Visibility = Visibility.Collapsed;
            TitleArtPending.Visibility = Visibility.Collapsed;
            TitleText.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
            if (show) await LoadHeroLogoAsync(item.ContentId, item.LogoUrl, ct, revision);
        }
        finally
        {
            --_detailArtworkLoads;
            if (ReferenceEquals(_navigationCts, navigation) && revision == _titleArtRevision
                && !client.IsCurrentContext(authority)) _detailArtworkInterrupted = true;
        }
    }

    private async Task LoadHeroLogoAsync(string contentId, string logoUrl, CancellationToken ct, long revision)
    {
        var client = App.Services.GetRequiredService<SiloPlayer.Core.Api.SiloApiClient>();
        var authority = client.CaptureContext();
        var completed = false;
        try
        {
            var images = App.Services.GetRequiredService<ImageService>();
            var bytes = await images.GetImageAsync(
                contentId,
                "logo",
                logoUrl,
                App.Services.GetRequiredService<HttpClient>(),
                ct);
            if (ct.IsCancellationRequested || revision != _titleArtRevision || !client.IsCurrentContext(authority)) return;
            if (bytes == null)
            {
                completed = images.IsKnownUnavailable(contentId, "logo", logoUrl);
                TitleText.Visibility = Visibility.Visible;
                return;
            }

            var bitmap = new BitmapImage
            {
                DecodePixelWidth = 960,
                DecodePixelType = DecodePixelType.Logical,
            };
            using var stream = new MemoryStream(bytes);
            await bitmap.SetSourceAsync(stream.AsRandomAccessStream());
            if (ct.IsCancellationRequested || revision != _titleArtRevision || !client.IsCurrentContext(authority) || ViewModel.Item?.ContentId != contentId) return;

            HeroLogoImage.Source = bitmap;
            HeroLogoImage.Visibility = Visibility.Visible;
            TitleText.Visibility = Visibility.Collapsed;
            completed = true;
        }
        catch (OperationCanceledException) { }
        catch
        {
            if (!ct.IsCancellationRequested && revision == _titleArtRevision && client.IsCurrentContext(authority) && ViewModel.Item?.ContentId == contentId)
                TitleText.Visibility = Visibility.Visible;
        }
        finally
        {
            if (!completed && !ct.IsCancellationRequested && revision == _titleArtRevision
                && ViewModel.Item?.ContentId == contentId) _detailArtworkInterrupted = true;
        }
    }

    // ===== Cast Section =====

    private void BuildCast(List<CastMember> cast)
    {
        var detail = ViewModel.Item;
        var combined = detail?.Type is "movie" or "series";
        var groups = combined ? CastCrewPresentation.BuildGroups(detail!.Type, detail.Crew ?? [], cast)
            : new List<CreditGroup> { new("Cast", cast.OrderBy(c => c.Order).Take(20).ToList()) };
        SiloPlayer.Controls.MediaItemCardActions.BindText(CastHeader, "Text", element => element.Text = combined ? SiloPlayer.Core.Localization.AppStrings.Get("web.detail.sections.castAndCrew", fallback: "Cast & Crew") : SiloPlayer.Core.Localization.AppStrings.Get("web.detail.castCrew.cast", fallback: "Cast"));
        var present = BuildCastCards(groups, CastPanel);
        CastSection.Visibility = CastHeader.Visibility = CastScrollViewer.Visibility = present ? Visibility.Visible : Visibility.Collapsed;
        if (!present) return;
        CastScrollViewer.ChangeView(0, null, null, disableAnimation: true);
        DispatcherQueue.TryEnqueue(() =>
            UpdateDetailCarouselButtons(CastScrollViewer, CastPrevButton, CastNextButton));
    }

    private bool BuildCastCards(IReadOnlyList<CreditGroup> groups, StackPanel panel)
    {
        panel.Children.Clear();
        var cards = groups.SelectMany((group, index) => group.Members.Select((member, offset) =>
            (Member: member, Divider: index > 0 && offset == 0 ? group.Label : null))).ToList();

        // Sort by the server-provided order field (main cast first) then
        // take top 20. Previously unsorted with .Take(20) which could miss
        // prominent actors who appeared later in the list.
        foreach (var entry in cards)
        {
            var member = entry.Member;
            if (entry.Divider != null)
            {
                var divider = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(8, 0, 8, 0), VerticalAlignment = VerticalAlignment.Stretch };
                divider.Children.Add(new Border { Width = 1, Background = (Brush)Application.Current.Resources["BorderBrush"], Margin = new Thickness(0, 0, 0, 40) });
                divider.Children.Add(new TextBlock { Text = entry.Divider, FontSize = 11, Foreground = (Brush)Application.Current.Resources["TertiaryTextBrush"], VerticalAlignment = VerticalAlignment.Top });
                panel.Children.Add(divider);
            }
            // B34: Portrait cards 110x165 (aspect 2:3) instead of 64x64 circles —
            // matches WebUI CastCarousel aspect-[2/3] frames.
            var card = new StackPanel
            {
                Width = 110,
                Spacing = 0
            };

            // Photo placeholder (portrait, rounded corners — not a circle).
            // Show initials when no photo URL instead of a generic Contact glyph.
            var photoBorder = new Border
            {
                Width = 110,
                Height = 165,
                CornerRadius = new CornerRadius(8),
                Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["CardBackgroundBrush"],
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 10)
            };

            if (!string.IsNullOrEmpty(member.PhotoUrl))
            {
                _ = LoadCastPhotoAsync(photoBorder, member);
            }
            else
            {
                // Initials fallback: first letter(s) of each name part, max 2.
                string initials = string.Join("", member.Name
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .Take(2)
                    .Select(p => char.ToUpperInvariant(p[0])));
                if (string.IsNullOrEmpty(initials)) initials = "?";

                photoBorder.Child = new TextBlock
                {
                    Text = initials,
                    FontSize = 28,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SecondaryTextBrush"],
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                };
            }

            card.Children.Add(photoBorder);

            card.Children.Add(new TextBlock
            {
                Text = member.Name,
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.Medium,
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["PrimaryTextBrush"],
                TextAlignment = TextAlignment.Left,
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(2, 0, 2, 0)
            });

            if (!string.IsNullOrEmpty(member.Character))
            {
                // Distinct secondary styling for character name (webui uses
                // separate muted text-xs; previous code reused CaptionTextStyle
                // for both which made them look identical).
                card.Children.Add(new TextBlock
                {
                    Text = member.Character,
                    FontSize = 11,
                    Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TertiaryTextBrush"],
                    TextAlignment = TextAlignment.Left,
                    TextWrapping = TextWrapping.NoWrap,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxLines = 1,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Margin = new Thickness(2, 0, 2, 0)
                });
            }

            // Make cast card clickable if PersonId is available
            if (!string.IsNullOrEmpty(member.PersonId))
            {
                var personId = member.PersonId;
                var button = new Button
                {
                    Style = (Style)Application.Current.Resources["GhostButtonStyle"],
                    Padding = new Thickness(0),
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    VerticalContentAlignment = VerticalAlignment.Top,
                    Content = card,
                    CornerRadius = new CornerRadius(8),
                };
                AutomationProperties.SetName(button,
                    string.IsNullOrWhiteSpace(member.Character)
                        ? member.Name
                        : $"{member.Name}, {member.Character}");
                button.Click += (_, _) =>
                {
                    App.Services.GetRequiredService<NavigationService>()
                        .Navigate<PersonDetailPage>(personId);
                };
                panel.Children.Add(button);
            }
            else
            {
                panel.Children.Add(card);
            }
        }

        return cards.Count > 0;
    }

    private async Task LoadCastPhotoAsync(Border photoBorder, CastMember member)
    {
        try
        {
            var imageService = App.Services.GetRequiredService<ImageService>();
            var httpClient = App.Services.GetRequiredService<HttpClient>();

            var bytes = await imageService.GetImageAsync(
                member.Name, "cast_photo", member.PhotoUrl!, httpClient, CancellationToken.None);

            if (bytes == null) return;

            var bitmapImage = new BitmapImage { DecodePixelWidth = 330 };
            using var stream = new MemoryStream(bytes);
            await bitmapImage.SetSourceAsync(stream.AsRandomAccessStream());

            var image = new Image { FlowDirection = FlowDirection.LeftToRight,
                Source = bitmapImage,
                Stretch = Microsoft.UI.Xaml.Media.Stretch.UniformToFill,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };

            // Clip to circle
            photoBorder.Child = image;
        }
        catch { }
    }

    // ===== Crew Section =====

    private void BuildCrew(List<CrewMember> crew)
    {
        if (ViewModel.Item?.Type is "movie" or "series") { CrewSection.Visibility = Visibility.Collapsed; return; }
        CreatorNamesPanel.Children.Clear();
        CreatorsPanel.Visibility = Visibility.Collapsed;
        DirectorNamesPanel.Children.Clear();
        WriterNamesPanel.Children.Clear();
        ProducerNamesPanel.Children.Clear();

        if (crew.Count == 0)
        {
            CrewSection.Visibility = Visibility.Collapsed;
            return;
        }

        // Match WebUI: group by exact job value, deduplicate by name within
        // each group (the server can return the same person twice if they
        // have multiple credits). Webui parity: Directors + Writers + Producers.
        var directors = DeduplicateByName(crew.Where(c =>
            c.Job.Equals("Director", StringComparison.OrdinalIgnoreCase)));
        var writers = DeduplicateByName(crew.Where(c =>
            c.Job.Equals("Writer", StringComparison.OrdinalIgnoreCase)));
        var producers = DeduplicateByName(crew.Where(c =>
            c.Job.Equals("Producer", StringComparison.OrdinalIgnoreCase)));

        var creators = ViewModel.Item?.Type == "series"
            ? DeduplicateByName(crew.Where(c => c.Job == "Creator")) : [];
        bool hasAny = creators.Count > 0 || directors.Count > 0 || writers.Count > 0 || producers.Count > 0;
        if (!hasAny)
        {
            CrewSection.Visibility = Visibility.Collapsed;
            return;
        }

        CrewSection.Visibility = Visibility.Visible;

        ToggleCrewGroup(CreatorsPanel, CreatorNamesPanel, creators);
        ToggleCrewGroup(DirectorsPanel, DirectorNamesPanel, directors);
        ToggleCrewGroup(WritersPanel, WriterNamesPanel, writers);
        ToggleCrewGroup(ProducersPanel, ProducerNamesPanel, producers);
    }

    private static List<CrewMember> DeduplicateByName(IEnumerable<CrewMember> source) =>
        source.GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
              .Select(g => g.First())
              .ToList();

    private void ToggleCrewGroup(FrameworkElement groupPanel, StackPanel namesPanel, List<CrewMember> members)
    {
        if (members.Count > 0)
        {
            groupPanel.Visibility = Visibility.Visible;
            BuildCrewNameLinks(namesPanel, members);
        }
        else
        {
            groupPanel.Visibility = Visibility.Collapsed;
        }
    }

    private void BuildCrewNameLinks(StackPanel panel, List<CrewMember> members)
    {
        for (int i = 0; i < members.Count; i++)
        {
            var member = members[i];

            var link = new HyperlinkButton
            {
                Content = member.Name,
                Padding = new Thickness(0),
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["PrimaryTextBrush"],
                FontSize = 13
            };

            // B33: Pass string person IDs through; supports non-numeric IDs.
            if (!string.IsNullOrEmpty(member.PersonId))
            {
                var id = member.PersonId;
                link.Click += (_, _) =>
                {
                    var nav = App.Services.GetRequiredService<NavigationService>();
                    nav.Navigate<PersonDetailPage>(id);
                };
            }
            else
            {
                link.IsEnabled = false;
            }

            panel.Children.Add(link);

            if (i < members.Count - 1)
            {
                panel.Children.Add(SiloPlayer.Controls.MediaItemCardActions.Localize(new TextBlock
                {
                    Text = ", ",
                    FontSize = 13,
                    Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TertiaryTextBrush"],
                    VerticalAlignment = VerticalAlignment.Center
                }, text: "web.detail.separator.list"));
            }
        }
    }

    // ===== Series: Season Cards =====

    private void BuildSeasonCards()
    {
        if (_seriesScreen != null || _isEmbeddedSeason) return;
        _seasonCardWidth = SeasonWidth(ActualWidth);
        var seasons = ViewModel.Seasons.OrderBy(season => season.SeasonNumber).ToArray();
        var cards = SeasonsPanel.Children.OfType<Button>().ToArray();
        if (cards.Length == seasons.Length && !cards.Where((card, index) => card.Content is not StackPanel content
            || !ReferenceEquals(content.Tag, seasons[index]) || content.Width != _seasonCardWidth).Any())
        {
            for (var index = 0; index < cards.Length; index++)
            {
                if (cards[index].Content is not StackPanel content || content.Children[0] is not Grid posterHost) continue;
                UpdateSeasonPosterState(posterHost, seasons[index]);
                ((TextBlock)content.Children[2]).Text = FormatSeasonProgressText(seasons[index]);
                AutomationProperties.SetName(cards[index], SeasonCardName(((TextBlock)content.Children[1]).Text, seasons[index]));
            }
            return;
        }
        SeasonsPanel.Children.Clear();

        if (ViewModel.Seasons.Count == 0)
        {
            UpdateSeasonScrollButtons();
            return;
        }
        SiloPlayer.Controls.MediaItemCardActions.BindText(SeasonsTotalText, "Text", element => element.Text = SiloPlayer.Core.Localization.AppStrings.Get("web.detail.seasons.totalCount", new Dictionary<string, object?> { ["count"] = ViewModel.Seasons.Count }));

        foreach (var season in ViewModel.Seasons.OrderBy(season => season.SeasonNumber))
        {
            var card = CreateSeasonCard(season);
            SeasonsPanel.Children.Add(card);
        }

        DispatcherQueue.TryEnqueue(UpdateSeasonScrollButtons);
    }

    private Button CreateSeasonCard(Season season)
    {
        var cardWidth = _seasonCardWidth > 0
            ? _seasonCardWidth
            : SeasonWidth(ActualWidth);
        string Title() => !string.IsNullOrWhiteSpace(season.Title)
            ? season.Title
            : season.SeasonNumber == 0 ? SiloPlayer.Core.Localization.AppStrings.Get("web.detail.seasons.specials") : SiloPlayer.Core.Localization.AppStrings.Get("web.detail.seasons.numbered", new Dictionary<string, object?> { ["season"] = season.SeasonNumber });

        var posterBorder = new Border
        {
            Width = cardWidth,
            Height = cardWidth * 1.5,
            CornerRadius = new CornerRadius(16),
            Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SurfaceBrush"]
        };

        var posterPlaceholder = new TextBlock
        {
            Text = Title(),
            FontSize = 14,
            FontWeight = Microsoft.UI.Text.FontWeights.Medium,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            Margin = new Thickness(16),
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SecondaryTextBrush"],
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        Localized.SetDirection(posterPlaceholder, true);
        MediaItemCardActions.BindText(posterPlaceholder, "Text", element => element.Text = Title());
        posterBorder.Child = posterPlaceholder;

        // Load poster if available
        if (!string.IsNullOrEmpty(season.PosterUrl))
        {
            _ = LoadSeasonPosterAsync(posterBorder, season);
        }

        // Artwork corners stay physical even when there are no availability badges.
        var posterHost = new Grid { Width = cardWidth, Height = cardWidth * 1.5, FlowDirection = FlowDirection.LeftToRight };
        posterHost.Children.Add(posterBorder);

        UpdateSeasonPosterState(posterHost, season);

        // Title
        var titleText = new TextBlock
        {
            Text = Title(),
            FontSize = 13,
            LineHeight = 19.5,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["PrimaryTextBrush"],
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            Margin = new Thickness(2, 10, 2, 0)
        };

        // Episode count / progress
        MediaItemCardActions.BindText(titleText, "Text", element => element.Text = Title());
        var progressText = BuildSeasonProgressText(season);

        var content = new StackPanel
        {
            Width = cardWidth,
            Children = { posterHost, titleText, progressText },
            Tag = season,
        };

        var cardButton = new Button
        {
            Style = (Style)Application.Current.Resources["GhostButtonStyle"],
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Left,
            VerticalContentAlignment = VerticalAlignment.Top,
            Content = content,
            Tag = season.ContentId,
            CornerRadius = new CornerRadius(12),
        };
        MediaItemCardActions.BindText(cardButton, "Name", element => AutomationProperties.SetName(element, SeasonCardName(Title(), season)));

        cardButton.PointerEntered += (_, _) =>
        {
            App.Services.GetRequiredService<ItemDetailPrefetchCache>()
                .Prefetch(season.ContentId, ViewModel.LibraryId);
            posterBorder.Opacity = 0.92;
        };
        cardButton.PointerExited += (_, _) =>
        {
            posterBorder.Opacity = 1;
        };
        cardButton.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(season.ContentId)) return;
            App.Services.GetRequiredService<ItemDetailPrefetchCache>()
                .Prefetch(season.ContentId, ViewModel.LibraryId);
            App.Services.GetRequiredService<NavigationService>()
                .Navigate<ItemDetailPage>(MediaNavigationContext.Detail(season.ContentId, ViewModel.LibraryId));
        };
        cardButton.GotFocus += (_, _) => App.Services
            .GetRequiredService<ItemDetailPrefetchCache>()
            .Prefetch(season.ContentId, ViewModel.LibraryId);

        return cardButton;
    }

    private void OnSeasonOverlaySettingsChanged() =>
        DispatcherQueue.TryEnqueue(() => { if (IsLoaded && ViewModel.Seasons.Count > 0) BuildSeasonCards(); });

    private void UpdateSeasonPosterState(Grid posterHost, Season season)
    {
        var overlays = App.Services.GetRequiredService<global::SiloPlayer.Services.CardOverlayService>();
        // The availability badge depends on the season's counts and on the profile's badge settings.
        var overlayState = (overlays.IsLoaded, overlays.Preset, overlays.ManifestRevision, overlays.UnstartedCounts, overlays.GetPrefs()?.GetValueOrDefault("availability"));
        var state = (season.EpisodeCount, season.UserData?.Played, season.UserData?.ReportedWatchedCount, season.UserData?.InProgressCount,
            season.UserData?.UnplayedCount, season.Availability?.Have, season.Availability?.Total, overlayState);
        if (Equals(posterHost.Tag, state)) return;
        posterHost.Tag = state;
        // Retain the poster and focusable card; only the small state overlays change.
        while (posterHost.Children.Count > 1) posterHost.Children.RemoveAt(1);
        var cardWidth = posterHost.Width;
        bool isCompleted = season.UserData?.Played == true;
        bool hasProgress = !isCompleted && season.UserData != null &&
            (season.UserData.WatchedCount > 0 || season.UserData.InProgressCount > 0);

        // Season progress bar (3px at bottom): green when completed, accent
        // otherwise. Fills proportional to watched/total episodes.
        var progressVisible = (isCompleted || hasProgress) && season.UserData != null && season.EpisodeCount > 0;
        if (progressVisible)
        {
            int watched = isCompleted ? season.EpisodeCount : (season.UserData!.WatchedCount);
            double ratio = Math.Clamp((double)watched / season.EpisodeCount, 0, 1);
            var progressLayout = MediaCardProgressGeometry.Calculate(cardWidth, ratio, episodeCard: false);
            var barTrack = new Grid
            {
                Width = progressLayout.TrackWidth,
                Height = 3,
                VerticalAlignment = VerticalAlignment.Bottom,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, progressLayout.BottomInset),
            };
            barTrack.Children.Add(new Border
            {
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                    Windows.UI.Color.FromArgb(0x66, 0x00, 0x00, 0x00)),
                CornerRadius = new CornerRadius(2),
            });
            var fill = new Border
            {
                Width = progressLayout.FillWidth,
                HorizontalAlignment = HorizontalAlignment.Left,
                Background = isCompleted
                    ? new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x4C, 0xAF, 0x50))
                    : (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AccentBrush"],
                CornerRadius = new CornerRadius(2),
            };
            barTrack.Children.Add(fill);
            posterHost.Children.Add(barTrack);
        }

        AddSeasonAvailabilityBadge(posterHost, season, cardWidth, progressVisible, overlays);
    }

    private static CardWatchStatusIndicator? CreateSeasonWatchStatus(Season season, CardOverlayGeometry geometry, bool showUnstarted)
    {
        if (season.UserData is not { } rollup) return null;
        var state = new UserState { Played = rollup.Played, WatchedCount = rollup.ReportedWatchedCount, UnplayedCount = rollup.UnplayedCount };
        if (CardWatchStatus.AccessibleName(state, showUnstarted) is null) return null;
        var indicator = new CardWatchStatusIndicator();
        indicator.Update(state, geometry, borderInset: 0, showUnstarted: showUnstarted);
        return indicator;
    }

    /// <summary>
    /// The availability ribbon of a season card: episodes in the library out of known episodes,
    /// from the season list's own field (no extra read). Corners lift clear of the progress bar.
    /// </summary>
    private void AddSeasonAvailabilityBadge(Grid posterHost, Season season, double cardWidth, bool progressVisible,
        global::SiloPlayer.Services.CardOverlayService overlays)
    {
        var geometry = CardOverlayGeometry.ForPoster(cardWidth, overlays.Preset);
        var indicator = CreateSeasonWatchStatus(season, geometry, overlays.UnstartedCounts == true);
        if (!overlays.IsLoaded)
        {
            _ = RebuildSeasonCardsAfterOverlaysLoadAsync(overlays);
        }
        else
        {
            var badges = CardBadgeHosts.ForData(global::SiloPlayer.Services.OverlayData.FromSeason(season), overlays, geometry.Scale);
            if (badges.Count > 0)
            {
                var hosts = CardBadgeHosts.Create(posterHost, geometry, CardOverlayGeometry.ProgressClearance(progressVisible));
                if (indicator != null)
                {
                    void Reserve() => hosts.ReserveWatchStatus(cardWidth, geometry, indicator);
                    indicator.Resized += Reserve;
                    Reserve();
                }
                hosts.Show(badges);
            }
        }
        // Keep the check or remaining count above the availability band's full-width scrim.
        if (indicator != null) posterHost.Children.Add(indicator);
    }

    private async Task RebuildSeasonCardsAfterOverlaysLoadAsync(global::SiloPlayer.Services.CardOverlayService overlays)
    {
        try
        {
            await overlays.EnsureLoadedAsync();
            DispatcherQueue.TryEnqueue(() => { if (IsLoaded && overlays.IsLoaded) BuildSeasonCards(); });
        }
        catch { }
    }

    private TextBlock BuildSeasonProgressText(Season season)
    {
        return SiloPlayer.Controls.MediaItemCardActions.BindText(new TextBlock
        {
            Text = FormatSeasonProgressText(season),
            Style = (Style)Application.Current.Resources["CaptionTextStyle"],
            FontSize = 12,
            LineHeight = 16,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SecondaryTextBrush"],
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            Margin = new Thickness(2, 0, 2, 0)
        }, "Text", element => element.Text = FormatSeasonProgressText(season));
    }

    /// <summary>The season card's name for assistive technology; a completed season also says Watched, as its badge does (official #5123).</summary>
    private static string SeasonCardName(string title, Season season)
        => $"{title}, {FormatSeasonProgressText(season)}" + (season.UserData?.Played == true ? ", " + SiloPlayer.Core.Localization.AppStrings.Get("web.common.overlays.watched") : "");

    private static string FormatSeasonProgressText(Season season)
    {
        var userData = season.UserData;
        var hasProgress = userData is { Played: false } &&
            (userData.WatchedCount > 0 || userData.InProgressCount > 0);
        return hasProgress
            ? SiloPlayer.Core.Localization.AppStrings.Get("web.detail.seasons.watchedProgress", new Dictionary<string, object?> { ["count"] = season.EpisodeCount, ["watched"] = userData!.WatchedCount, ["count_text"] = (season.EpisodeCount).ToString("N0", SiloPlayer.Core.Localization.AppStrings.FormatCulture) })
            : SiloPlayer.Core.Localization.AppStrings.Get("web.detail.seasons.episodeCount", new Dictionary<string, object?> { ["count"] = season.EpisodeCount, ["count_text"] = (season.EpisodeCount).ToString("N0", SiloPlayer.Core.Localization.AppStrings.FormatCulture) });
    }

    private async Task LoadSeasonPosterAsync(Border posterBorder, Season season)
    {
        var navigation = _navigationCts;
        var token = navigation?.Token ?? CancellationToken.None;
        var owner = ViewModel.Item;
        var api = App.Services.GetRequiredService<SiloApiClient>();
        var context = api.CaptureContext();
        var posterUrl = season.PosterUrl!;
        var revision = ++_cardArtworkLoadRevision;
        posterBorder.Tag = revision;
        bool Current() => !token.IsCancellationRequested && ReferenceEquals(_navigationCts, navigation)
            && ReferenceEquals(ViewModel.Item, owner) && api.IsCurrentContext(context) && Equals(posterBorder.Tag, revision);
        var completed = false;
        ++_detailArtworkLoads;
        try
        {
            var imageService = App.Services.GetRequiredService<ImageService>();
            var httpClient = App.Services.GetRequiredService<HttpClient>();

            var bytes = await imageService.GetImageAsync(
                season.ContentId, "poster", posterUrl, httpClient, token);

            if (!Current()) return;
            if (bytes == null)
            {
                completed = imageService.IsKnownUnavailable(season.ContentId, "poster", posterUrl);
                return;
            }

            var bitmapImage = new BitmapImage
            {
                DecodePixelWidth = 180,
                DecodePixelType = DecodePixelType.Logical
            };
            using var stream = new MemoryStream(bytes);
            await bitmapImage.SetSourceAsync(stream.AsRandomAccessStream());

            var image = new Image { FlowDirection = FlowDirection.LeftToRight,
                Source = bitmapImage,
                Stretch = Microsoft.UI.Xaml.Media.Stretch.UniformToFill,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };

            if (!Current()) return;
            posterBorder.Child = image;
            completed = true;
        }
        catch { }
        finally
        {
            --_detailArtworkLoads;
            if (ReferenceEquals(_navigationCts, navigation) && Equals(posterBorder.Tag, revision))
            {
                if (completed) _interruptedCardArtwork.Remove(posterBorder);
                else _interruptedCardArtwork.Add(posterBorder);
            }
        }
    }

    // ===== Series: Episode Grid =====

    // Target per-card min width. Used to derive column count from container width
    // so cards reflow responsively (mirrors upstream's grid-cols-1 → grid-cols-5).
    private const int EpisodeStillDecodeWidth = 640;

    private void BuildEpisodeRows()
    {
        _ = ConfigureEpisodesTranslationAsync();
        EpisodesPanel.Children.Clear();
        EpisodesPanel.RowDefinitions.Clear();
        EpisodesPanel.ColumnDefinitions.Clear();

        if (ViewModel.Episodes.Count == 0)
        {
            if (ViewModel.Item?.Type == "season")
            {
                EpisodesSection.Visibility = Visibility.Visible;
                SiloPlayer.Controls.MediaItemCardActions.BindText(EpisodesHeader, "Text", element => element.Text = SiloPlayer.Core.Localization.AppStrings.Get("web.detail.episodes.heading", fallback: "Episodes"));
                SiloPlayer.Controls.MediaItemCardActions.BindText(EpisodesTotalText, "Text", element => element.Text = SiloPlayer.Core.Localization.AppStrings.Get("web.detail.seasons.totalCount", new Dictionary<string, object?> { ["count"] = 0 }));
                EpisodesEmptyState.Visibility = Visibility.Visible;
            }
            else
            {
                EpisodesSection.Visibility = Visibility.Collapsed;
                EpisodesEmptyState.Visibility = Visibility.Collapsed;
            }
            return;
        }

        EpisodesSection.Visibility = Visibility.Visible;
        EpisodesEmptyState.Visibility = Visibility.Collapsed;
        if (ViewModel.Item?.Type == "season" || ViewModel.Item?.Type == "series" && ViewModel.Seasons.Count == 1)
        {
            SiloPlayer.Controls.MediaItemCardActions.BindText(EpisodesHeader, "Text", element => element.Text = SiloPlayer.Core.Localization.AppStrings.Get("web.detail.episodes.heading", fallback: "Episodes"));
            SiloPlayer.Controls.MediaItemCardActions.BindText(EpisodesTotalText, "Text", element => element.Text = SiloPlayer.Core.Localization.AppStrings.Get("web.detail.seasons.totalCount", new Dictionary<string, object?> { ["count"] = ViewModel.Item.EpisodeCount ?? ViewModel.Episodes.Count }));
        }
        else
        {
            SiloPlayer.Controls.MediaItemCardActions.BindText(EpisodesHeader, "Text", element => element.Text = ViewModel.SelectedSeasonNumber == 0 ? SiloPlayer.Core.Localization.AppStrings.Get("web.detail.seasons.specials") : SiloPlayer.Core.Localization.AppStrings.Get("web.detail.seasons.numbered", new Dictionary<string, object?> { ["season"] = ViewModel.SelectedSeasonNumber }) + " · " + SiloPlayer.Core.Localization.AppStrings.Get("web.detail.episodes.heading"));
            SiloPlayer.Controls.MediaItemCardActions.BindText(EpisodesTotalText, "Text", element => element.Text = SiloPlayer.Core.Localization.AppStrings.Get("web.detail.seasons.totalCount", new Dictionary<string, object?> { ["count"] = ViewModel.Episodes.Count }));
        }

        LayoutEpisodeGrid();
    }

    private Button EpisodesTranslationButton => _seriesScreen != null && _seriesTranslateEpisodes != null
        ? _seriesTranslateEpisodes : TranslateEpisodesButton;

    private (string? SeasonId, string? Language) EpisodeTranslationTarget()
    {
        if (_seriesScreen is { Selected: { } selected } screen)
            return (selected.ContentId, screen.Rail.PendingTranslationLanguage);
        var item = ViewModel.Item;
        var seasonId = item?.Type == "season" ? item.ContentId
            : item?.Type == "series" && ViewModel.Seasons.Count == 1 ? ViewModel.Seasons[0].ContentId : null;
        return (seasonId, ViewModel.Episodes.FirstOrDefault(e => !string.IsNullOrWhiteSpace(e.PendingTranslationLanguage))?.PendingTranslationLanguage);
    }

    private async Task ConfigureEpisodesTranslationAsync()
    {
        var (seasonId, language) = EpisodeTranslationTarget();
        var key = seasonId + ":" + language;
        if (_episodesTranslationKey == key) return;
        _episodesTranslationKey = key;
        _episodesTranslationCts?.Cancel();
        var button = EpisodesTranslationButton;
        button.Visibility = Visibility.Collapsed;
        if (string.IsNullOrWhiteSpace(seasonId) || string.IsNullOrWhiteSpace(language)) return;
        var owner = _currentContentId;
        var api = App.Services.GetRequiredService<CatalogApi>();
        var context = api.CaptureContext();
        var series = _seriesScreen;
        var navigation = series == null ? _navigationCts : _seriesSeasonLifetime;
        var token = navigation?.Token ?? default;
        ++_episodesTranslationStatusReads;
        var statusRead = false;
        try
        {
            var status = await api.GetMetadataAiStatusAsync(token);
            statusRead = true;
            if (token.IsCancellationRequested || !api.IsCurrentContext(context) || key != _episodesTranslationKey || !status.Enabled
                || (series == null ? owner == null || !IsCurrentDetail(owner)
                    : !ReferenceEquals(series, _seriesScreen) || series.Selected?.ContentId != seasonId)) return;
            if (status.OnView == "auto") await TranslateEpisodesAsync();
            else if (status.OnView == "button")
            {
                SiloPlayer.Controls.MediaItemCardActions.BindText(button, "Content", element => element.Content = SiloPlayer.Core.Localization.AppStrings.Get("web.detail.translation.translateEpisodes", fallback: "Translate descriptions"));
                button.IsEnabled = true;
                button.Visibility = Visibility.Visible;
            }
        }
        catch { }
        finally
        {
            --_episodesTranslationStatusReads;
            if (ReferenceEquals(series == null ? _navigationCts : _seriesSeasonLifetime, navigation) && key == _episodesTranslationKey
                && (!statusRead || !api.IsCurrentContext(context)))
                _episodesTranslationInterrupted = true;
        }
    }

    private async void TranslateEpisodesButton_Click(object sender, RoutedEventArgs e) => await TranslateEpisodesAsync();

    private async Task TranslateEpisodesAsync()
    {
        var (seasonId, language) = EpisodeTranslationTarget();
        if (_isTranslatingEpisodes || string.IsNullOrWhiteSpace(seasonId) || string.IsNullOrWhiteSpace(language)) return;
        var owner = _currentContentId;
        var api = App.Services.GetRequiredService<CatalogApi>();
        var context = api.CaptureContext();
        var detailLibrary = ViewModel.LibraryId;
        var series = _seriesScreen;
        var libraryId = series != null ? series.Library : detailLibrary;
        var lifetime = series == null ? _navigationCts : _seriesSeasonLifetime;
        _episodesTranslationCts?.Cancel();
        _episodesTranslationCts?.Dispose();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime?.Token ?? default);
        _episodesTranslationCts = cts;
        cts.CancelAfter(TimeSpan.FromSeconds(45));
        var ct = cts.Token;
        bool OwnsButton() => api.IsCurrentContext(context) && EpisodeTranslationTarget().SeasonId == seasonId
            && (series != null ? ReferenceEquals(series, _seriesScreen) && ReferenceEquals(lifetime, _seriesSeasonLifetime)
                : owner != null && IsCurrentDetail(owner) && ViewModel.LibraryId == detailLibrary);
        bool Current() => !ct.IsCancellationRequested && OwnsButton();
        _isTranslatingEpisodes = true;
        var button = EpisodesTranslationButton;
        button.Visibility = Visibility.Visible;
        SiloPlayer.Controls.MediaItemCardActions.BindText(button, "Content", element => element.Content = SiloPlayer.Core.Localization.AppStrings.Get("web.detail.translation.translating", fallback: "Translating descriptions…"));
        button.IsEnabled = false;
        try
        {
            await api.TranslateItemDescriptionAsync(seasonId, language, ct);
            while (Current())
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
                if (!Current()) return;
                var response = await api.GetItemEpisodesAsync(seasonId, libraryId, ct);
                if (!Current()) return;
                bool pending;
                if (_seriesScreen is { } screen)
                {
                    AdoptSeriesEpisodes(screen, response.Episodes);
                    await MergeSeriesRailAsync(screen, Current, ct, align: false);
                    if (!Current()) return;
                    if (ViewModel.Item?.Type == "episode") UpdateEpisodeRangePresentation();
                    pending = screen.Rail.PendingTranslationLanguage != null;
                }
                else
                {
                    ViewModel.Episodes.Clear();
                    foreach (var episode in response.Episodes) ViewModel.Episodes.Add(episode);
                    LayoutEpisodeGrid();
                    pending = response.Episodes.Any(e => !string.IsNullOrWhiteSpace(e.PendingTranslationLanguage));
                }
                if (!pending)
                { button.Visibility = Visibility.Collapsed; break; }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (Current()) App.Services.GetRequiredService<ToastService>().Error(ex, SiloPlayer.Controls.MediaItemCardActions.Problem(ex)); }
        finally
        {
            if (ReferenceEquals(_episodesTranslationCts, cts))
            {
                _isTranslatingEpisodes = false;
                if (!api.IsCurrentContext(context)) _episodesTranslationInterrupted = true;
                if (OwnsButton())
                { button.IsEnabled = true; SiloPlayer.Controls.MediaItemCardActions.BindText(button, "Content", element => element.Content = SiloPlayer.Core.Localization.AppStrings.Get("web.detail.translation.translateEpisodes", fallback: "Translate descriptions")); }
            }
        }
    }

    private sealed record RetainedEpisodeCard(Episode Episode, Action Refresh);

    private void RefreshEpisodeCards()
    {
        // Multi-season series auto-load season one for play routing, not display.
        if (ViewModel.Item?.Type == "series" && ViewModel.Seasons.Count != 1) return;
        if (EpisodesSection.Visibility != Visibility.Visible) return;
        var cards = EpisodesPanel.Children.OfType<FrameworkElement>().ToArray();
        if (cards.Length != ViewModel.Episodes.Count || cards.Where((card, index) =>
            card.Tag is not RetainedEpisodeCard state || !ReferenceEquals(state.Episode, ViewModel.Episodes[index])).Any())
        {
            LayoutEpisodeGrid();
            return;
        }
        foreach (var card in cards) ((RetainedEpisodeCard)card.Tag).Refresh();
    }

    private void LayoutEpisodeGrid()
    {
        if (ViewModel.Item?.Type == "series" && ViewModel.Seasons.Count != 1) return;
        EpisodesPanel.Children.Clear();
        EpisodesPanel.RowDefinitions.Clear();
        EpisodesPanel.ColumnDefinitions.Clear();

        if (ViewModel.Episodes.Count == 0) return;

        // TV navigation overrides the ordinary episode grid on narrow and
        // short landscape viewports.
        var (horizontal, cols) = EpisodeGridLayout();
        _episodesHorizontal = horizontal;
        EpisodesScroll.HorizontalScrollMode = horizontal ? ScrollMode.Enabled : ScrollMode.Disabled;
        EpisodesScroll.HorizontalScrollBarVisibility = horizontal ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        EpisodesScroll.MaxHeight = double.PositiveInfinity;
        EpisodesScroll.VerticalScrollMode = horizontal ? ScrollMode.Disabled : ScrollMode.Enabled;
        EpisodesScroll.VerticalScrollBarVisibility = horizontal ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;

        // Column definitions (equal-width fractions).
        for (int c = 0; c < cols; c++)
        {
            EpisodesPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = horizontal ? new GridLength(c == cols - 1 ? 160 : 172) : new GridLength(1, GridUnitType.Star) });
        }

        // Row definitions — one per rowful of cards.
        int rows = (int)Math.Ceiling(ViewModel.Episodes.Count / (double)cols);
        for (int r = 0; r < rows; r++)
        {
            EpisodesPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }

        // Populate.
        var hasRange = ViewModel.Episodes.Any(episode => EpisodeRange.Count(episode) > 1);
        int i = 0;
        foreach (var episode in ViewModel.Episodes)
        {
            var card = CreateEpisodeCard(episode);
            if (hasRange) card.VerticalAlignment = VerticalAlignment.Top;
            int row = i / cols;
            int col = i % cols;
            Grid.SetRow(card, row);
            Grid.SetColumn(card, col);
            card.Width = horizontal ? 160 : double.NaN;
            card.HorizontalAlignment = HorizontalAlignment.Left;
            if (!horizontal) card.HorizontalAlignment = HorizontalAlignment.Stretch;
            card.Margin = horizontal ? new Thickness(0, 0, col == cols - 1 ? 0 : 12, 8) : new Thickness(col == 0 ? 0 : 8, row == 0 ? 0 : 8, col == cols - 1 ? 0 : 8, 8);
            EpisodesPanel.Children.Add(card);
            i++;
        }
    }

    private void EpisodesPanel_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Reflow when available width crosses a column boundary. Only re-layout
        // if column count would change; skip minor resize noise.
        if (ViewModel.Episodes.Count == 0) return;
        EnsureEpisodeGridLayout();
        UpdateEpisodeRowCap();
    }

    private static int GetEpisodeGridColumnCount(double viewportWidth) => viewportWidth >= 1024 ? 5
        : viewportWidth >= 768 ? 4
        : viewportWidth >= 640 ? 3
        : viewportWidth >= 460 ? 2
        : 1;

    /// <summary>
    /// Build a compact vertical episode card for the grid layout: 16:9 still on
    /// top (with progress bar overlay), shared code/title, metadata and three-line caption.
    /// </summary>
    private FrameworkElement CreateEpisodeCard(Episode episode, bool isCurrent = false)
        => CreateDetailEpisodeCard(episode, isCurrent, seriesRail: false);

    private FrameworkElement CreateDetailEpisodeCard(Episode episode, bool isCurrent, bool seriesRail)
    {
        var api = App.Services.GetRequiredService<SiloApiClient>();
        var identity = api.CaptureIdentityContext();
        var ownerItem = ViewModel.Item;
        var ownerSeason = _seriesScreen?.Selected?.ContentId;
        var detailLibrary = ViewModel.LibraryId;
        var libraryId = seriesRail && _seriesScreen is { } screen ? screen.Library : detailLibrary;
        var contentId = episode.ContentId;
        var navigationToken = _navigationCts?.Token ?? CancellationToken.None;
        var actionLifetime = CancellationTokenSource.CreateLinkedTokenSource(navigationToken);
        var actionToken = actionLifetime.Token;
        var retired = false;
        bool IsCurrentPageOwner() => !navigationToken.IsCancellationRequested && IsLoaded &&
            api.IsCurrentIdentityContext(identity) && ReferenceEquals(ViewModel.Item, ownerItem) && ViewModel.LibraryId == detailLibrary;
        bool IsCurrentCardOwner() => !retired && !actionToken.IsCancellationRequested && IsCurrentPageOwner()
            && (!seriesRail || ownerSeason == _seriesScreen?.Selected?.ContentId);
        void RetireAction()
        {
            if (retired) return;
            retired = true;
            ViewModel.PropertyChanged -= OnOwnerChanged;
            actionLifetime.Cancel();
            actionLifetime.Dispose();
        }
        void OnOwnerChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (!ReferenceEquals(ViewModel.Item, ownerItem) || ViewModel.LibraryId != detailLibrary) RetireAction();
        }
        ViewModel.PropertyChanged += OnOwnerChanged;
        var presentation = EpisodeCardPresentation.Create(
            episode.UserData?.Played == true,
            episode.UserData?.PositionSeconds ?? 0,
            episode.UserData?.DurationSeconds ?? 0);
        bool isWatched = presentation.ShowWatchedIndicator;

        // ── Still image (16:9, fills card width) ──────────────────────────
        var stillBorder = new Border
        {
            CornerRadius = new CornerRadius(17),
            Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["CardBackgroundBrush"],
            BorderBrush = (Brush)Application.Current.Resources["BorderBrush"],
            BorderThickness = new Thickness(1),
        };
        var placeholderCanvas = new Canvas { Width = 24, Height = 24 };
        var placeholderPath = (Microsoft.UI.Xaml.Shapes.Path)Microsoft.UI.Xaml.Markup.XamlReader.Load(
            "<Path xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Data='M9 5 L21 12 L9 19 Z' StrokeThickness='2' StrokeLineJoin='Round'/>");
        placeholderPath.Stroke = (Brush)Application.Current.Resources["SecondaryTextBrush"];
        placeholderCanvas.Children.Add(placeholderPath);
        var stillPlaceholder = new Viewbox
        {
            Name = "EpisodeStillPlaceholder",
            Width = 32,
            Height = 32,
            Opacity = .3,
            Child = placeholderCanvas,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        stillBorder.Child = stillPlaceholder;
        if (!string.IsNullOrEmpty(episode.StillUrl))
            _ = LoadEpisodeCardStillAsync(stillBorder, episode, actionToken);

        // The ratio participates in the first measure, before caption layout.
        // Assigning Height from SizeChanged could leave the scrollport with
        // the old image-only extent until a later scroll/layout invalidation.
        var stillWrapper = new Grid();
        stillWrapper.Children.Add(stillBorder);
        var updateWatchStatus = AddEpisodeCardOverlays(stillWrapper, episode);
        if (seriesRail && isCurrent)
            stillWrapper.Children.Add(new Border
            {
                Name = "SelectedSeriesEpisodeOutline", IsHitTestVisible = false,
                CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(2), BorderBrush = SeriesBrush("AccentBrush"),
            });
        if (seriesRail) stillBorder.CornerRadius = new CornerRadius(12);
        var stillAspect = new EpisodeStillAspectPanel();
        stillAspect.Children.Add(stillWrapper);

        // Keep the track mounted so a later progress update needs no card rebuild.
        var progressFraction = presentation.ProgressRatio;
        var progressTrack = new Grid
        {
            Height = 3,
            VerticalAlignment = VerticalAlignment.Bottom,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(8, 0, 8, 6),
        };
        progressTrack.Children.Add(new Border
        {
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0x66, 0, 0, 0)),
            CornerRadius = new CornerRadius(2),
        });
        var fill = new Border
        {
            Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AccentBrush"],
            CornerRadius = new CornerRadius(2),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        progressTrack.Children.Add(fill);
        progressTrack.SizeChanged += (_, args) =>
            fill.Width = args.NewSize.Width * Math.Clamp(progressFraction, 0, 1);
        stillWrapper.Children.Add(progressTrack);

        var hideOverview = _episodeSpoilerPreferences?.HideOverviews == true &&
            EpisodeSpoilerPolicy.IsUnwatched(episode.UserData?.Played, episode.UserData?.IsInProgress, episode.UserData?.PositionSeconds);
        var playbackEpisode = seriesRail ? EpisodePlaybackInventory.RowFor(episode, _seriesScreen?.PlaybackEpisodes) : episode;
        // The shared still overlay owns the check on both grids and rails, not the caption.
        var caption = new EpisodeCardCaption(episode, FormatDetailDate(episode.AirDate), hideOverview,
            _tvViewport != null && ActualWidth < 1024, isCurrent, watched: false, ViewModel.Item?.EpisodeLabels, seriesRail, playbackEpisode);
        var content = new StackPanel { Spacing = 0, Children = { stillAspect, caption } };
        var defaultBg = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        var mediaItem = new MediaItem
        {
            ContentId = episode.ContentId,
            Type = "episode",
            // The card's menu and spoken name use this title.
            Title = EpisodeLabels.OwnTitle(episode.EpisodeNumber, episode.Title)
                ?? DateTimeDisplay.EpisodeAirDate(ViewModel.Item?.EpisodeLabels, episode.AirDate)
                ?? EpisodeLabels.Name(episode.EpisodeNumber, episode.Title),
            SeriesId = ViewModel.Item?.Type == "series" ? ViewModel.Item.ContentId : ViewModel.Item?.SeriesId,
            SeasonNumber = episode.SeasonNumber,
            EpisodeNumber = episode.EpisodeNumber,
            EpisodeLabels = ViewModel.Item?.EpisodeLabels,
            AirDate = episode.AirDate,
            BackdropUrl = episode.StillUrl,
            UserState = new UserState { Played = isWatched, IsInProgress = episode.UserData?.IsInProgress == true },
            PosterIsEpisodeStill = episode.StillIsEpisodeStill,
            BackdropIsEpisodeStill = episode.StillIsEpisodeStill,
            PositionSeconds = episode.UserData?.PositionSeconds,
            DurationSeconds = episode.UserData?.DurationSeconds,
        };

        var cardBorder = new Border
        {
            Padding = new Thickness(0),
            Child = content,
            Tag = episode.ContentId,
            Background = defaultBg,
            BorderThickness = new Thickness(0),
        };
        cardBorder.PointerEntered += (s, _) =>
        {
            App.Services.GetRequiredService<ItemDetailPrefetchCache>()
                .Prefetch(episode.ContentId, EpisodeLinkLibraryPolicy.LibraryFor(episode, seriesRail ? libraryId : ViewModel.LibraryId));
            if (s is Border b)
                b.Opacity = 0.9;
        };
        cardBorder.PointerExited += (s, _) =>
        {
            if (s is Border b) b.Opacity = 1;
        };
        var button = new Button
        {
            Style = (Style)Application.Current.Resources["GhostButtonStyle"],
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Top,
            Content = cardBorder,
            Tag = episode.ContentId,
        };
        AutomationProperties.SetName(button,
            caption.Presentation.SpokenTitle);
        if (isCurrent) AutomationProperties.SetItemStatus(button, "Current episode");
        button.Click += (_, _) =>
        {
            if (seriesRail)
            {
                if (IsCurrentCardOwner()) OpenSeriesEpisode(episode);
                return;
            }
            App.Services.GetRequiredService<ItemDetailPrefetchCache>()
                .Prefetch(episode.ContentId, EpisodeLinkLibraryPolicy.LibraryFor(episode, ViewModel.LibraryId));
            App.Services.GetRequiredService<NavigationService>()
                .Navigate<ItemDetailPage>(MediaNavigationContext.Detail(
                    episode.ContentId, EpisodeLinkLibraryPolicy.LibraryFor(episode, ViewModel.LibraryId)));
        };
        button.GotFocus += (_, _) => App.Services
            .GetRequiredService<ItemDetailPrefetchCache>()
            .Prefetch(episode.ContentId, EpisodeLinkLibraryPolicy.LibraryFor(episode, seriesRail ? libraryId : ViewModel.LibraryId));
        void RefreshActionState()
        {
            // Only sibling snapshots live outside the view model's reducer.
            // Season/series episodes must retain their old state until the
            // accepted event computes the parent's count delta.
            if (seriesRail || ViewModel.Item?.Type == "episode" && _siblingEpisodes.Contains(episode))
                episode.UserData = new EpisodeUserData
                {
                    Played = mediaItem.UserState?.Played == true,
                    IsInProgress = mediaItem.UserState?.IsInProgress == true,
                    PositionSeconds = mediaItem.PositionSeconds ?? 0,
                    DurationSeconds = mediaItem.DurationSeconds ?? 0,
                };
            var current = EpisodeCardPresentation.Create(
                mediaItem.UserState?.Played == true,
                mediaItem.PositionSeconds ?? 0,
                mediaItem.DurationSeconds ?? 0);
            progressTrack.Visibility = current.ShowProgress ? Visibility.Visible : Visibility.Collapsed;
            progressFraction = current.ProgressRatio;
            fill.Width = Math.Max(0, progressTrack.ActualWidth) * progressFraction;
            var hidden = _episodeSpoilerPreferences?.HideOverviews == true && EpisodeSpoilerPolicy.IsUnwatched(
                mediaItem.UserState?.Played, mediaItem.UserState?.IsInProgress, mediaItem.PositionSeconds);
            caption.UpdateState(episode, FormatDetailDate(episode.AirDate), hidden,
                _tvViewport != null && ActualWidth < 1024, watched: false, mediaItem.EpisodeLabels);
            updateWatchStatus(current.ShowWatchedIndicator);
        }

        button.ContextFlyout = MediaItemMenu.Build(
            mediaItem,
            MediaItemMenu.Surface.Default,
            showCollectionActions: false,
            stateChanged: RefreshActionState,
            owner: button);

        var root = new Grid();
        var actionLayer = new EpisodeCardActionLayer(root)
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Top,
            Opacity = 0,
            IsHitTestVisible = false,
        };
        var quickPlayButton = new Button
        {
            Width = 36,
            Height = 36,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(18),
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0xDD, 0, 0, 0)),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(0x60, 0xFF, 0xFF, 0xFF)),
            Content = new FontIcon { Glyph = "\uE768", FontSize = 15, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White) },
        };
        quickPlayButton.Click += async (_, _) =>
        {
            if (!quickPlayButton.IsEnabled || !IsCurrentCardOwner() || !EpisodePlaybackInventory.IsPlayable(playbackEpisode)) return;
            quickPlayButton.IsEnabled = false;
            // A rendered card may outlive an access revision, but not its
            // account/profile. Preparation captures fresh read contexts under
            // this original identity, including while the start is queued.
            // Cosmetic grid rebuilds retire the old button, not an accepted
            // start. Only navigation or a real page owner change cancels it.
            using var acceptedLifetime = CancellationTokenSource.CreateLinkedTokenSource(navigationToken);
            var acceptedToken = acceptedLifetime.Token;
            bool IsCurrentOwner() => !acceptedToken.IsCancellationRequested && IsCurrentPageOwner();
            void OnAcceptedOwnerChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
            {
                if (!IsCurrentPageOwner()) acceptedLifetime.Cancel();
            }
            ViewModel.PropertyChanged += OnAcceptedOwnerChanged;
            try
            {
                var player = App.Services.GetRequiredService<Services.PlayerService>();
                var coordinator = App.Services.GetRequiredService<WatchTogetherCoordinator>();
                if (coordinator.ActiveRoom is { } room)
                {
                    // Keep viewer intent within the room's existing authority
                    // path. An unrelated still must not replace its local media.
                    if (room.Room?.Phase == "playing" && room.Room.SelectedContentId == contentId &&
                        player.ContentId == contentId && room.AttachedSessionId == player.Manager?.SessionId)
                    {
                        coordinator.RequestTransport("play", player.UserSeekPosition, isPaused: false);
                        return;
                    }
                    if (room.RoomId == null || room.RoomToken == null) return;
                    var playback = App.Services.GetRequiredService<PlaybackApi>();
                    if (room.IsHost && !room.IsVoteMode && room.Room?.Phase == "lobby")
                    {
                        var response = await playback.StageWatchTogetherRoomItemAsync(room.RoomId, contentId, libraryId: libraryId, ct: acceptedToken);
                        if (!IsCurrentOwner() || !ReferenceEquals(coordinator.ActiveRoom, room)) return;
                        room.Room = response.Room;
                    }
                    else
                        await playback.CreateWatchTogetherSuggestionAsync(room.RoomId, room.RoomToken, contentId, "episode", episode.Title,
                            subtitle: ownerItem is null ? null : PartyEpisodeSubtitle(ownerItem, episode),
                            posterUrl: episode.StillUrl, ct: acceptedToken);
                    if (IsCurrentOwner() && ReferenceEquals(coordinator.ActiveRoom, room))
                        App.Services.GetRequiredService<NavigationService>().Navigate<WatchTogetherRoomPage>(new WatchTogetherRoomNavigationArgs
                        { RoomId = room.RoomId, RoomAccessToken = room.RoomToken });
                    return;
                }
                await player.PlayAsync(
                    contentId, libraryId: libraryId, cancellationToken: acceptedToken, expectedIdentityContext: identity);
            }
            catch (OperationCanceledException) when (!IsCurrentOwner()) { }
            catch (Exception ex)
            {
                if (IsCurrentOwner()) App.Services.GetRequiredService<Services.ToastService>().Error(ex, SiloPlayer.Controls.MediaItemCardActions.Problem(ex));
            }
            finally
            {
                ViewModel.PropertyChanged -= OnAcceptedOwnerChanged;
                quickPlayButton.IsEnabled = true;
            }
        };
        var quickWatchedIcon = new FontIcon { FontSize = 18, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White) };
        var quickWatchedButton = new Button
        {
            Width = 36,
            Height = 36,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(12),
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0xAA, 0, 0, 0)),
            BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            Content = quickWatchedIcon,
        };
        var moreButton = new Button
        {
            Width = 36,
            Height = 36,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(12),
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0xAA, 0, 0, 0)),
            BorderThickness = new Thickness(0),
            Content = new FontIcon { Glyph = "\uE712", FontSize = 14, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White) },
        };
        MediaItemCardActions.Localize(moreButton, name: "web.item.menu.moreActions", toolTip: "web.item.menu.moreActions");

        void UpdateQuickAction()
        {
            var watched = mediaItem.UserState?.Played == true;
            var current = EpisodeCardPresentation.Create(
                watched,
                mediaItem.PositionSeconds ?? 0,
                mediaItem.DurationSeconds ?? 0);
            quickWatchedIcon.Glyph = watched ? "\uE7B3" : "\uED1A";
            quickWatchedIcon.Foreground = watched
                ? new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x4A, 0xDE, 0x80))
                : new SolidColorBrush(Microsoft.UI.Colors.White);
            var label = MediaItemCardActions.GetWatchedActionLabel("episode", watched);
            AutomationProperties.SetName(quickWatchedButton, label);
            ToolTipService.SetToolTip(quickWatchedButton, label);
            var playLabel = (mediaItem.PositionSeconds > 0 ? SiloPlayer.Core.Localization.AppStrings.Get("web.detail.actions.resume") : SiloPlayer.Core.Localization.AppStrings.Get("web.detail.actions.play")) + " · " + caption.Presentation.SpokenTitle;
            AutomationProperties.SetName(quickPlayButton, playLabel);
            ToolTipService.SetToolTip(quickPlayButton, playLabel);
            RefreshActionState();
        }

        SiloPlayer.Services.AppLocalization.Register(quickWatchedButton, UpdateQuickAction);
        quickWatchedButton.Click += async (_, _) =>
        {
            if (!quickWatchedButton.IsEnabled) return;
            quickWatchedButton.IsEnabled = false;
            try
            {
                var operation = MediaItemCardActions.ToggleWatchedAsync(mediaItem);
                UpdateQuickAction();
                await operation;
                UpdateQuickAction();
                button.ContextFlyout = MediaItemMenu.Build(
                    mediaItem,
                    MediaItemMenu.Surface.Default,
                    showCollectionActions: false,
                    stateChanged: UpdateQuickAction,
                    owner: button);
            }
            catch (Exception ex)
            {
                App.Services.GetRequiredService<Services.ToastService>().Error(ex, SiloPlayer.Controls.MediaItemCardActions.Problem(ex));
            }
            finally
            {
                quickWatchedButton.IsEnabled = true;
            }
        };
        moreButton.Click += (_, _) => MediaItemMenu.Build(
            mediaItem,
            MediaItemMenu.Surface.Default,
            showCollectionActions: false,
            stateChanged: UpdateQuickAction,
            owner: moreButton).ShowAt(moreButton);
        actionLayer.Children.Add(quickWatchedButton);
        actionLayer.Children.Add(moreButton);
        if (EpisodePlaybackInventory.IsPlayable(playbackEpisode)) actionLayer.Children.Add(quickPlayButton);

        root.Children.Add(button);
        root.Children.Add(actionLayer);
        root.SizeChanged += (_, args) =>
        {
            actionLayer.Height = args.NewSize.Width * 9d / 16d;
            quickPlayButton.Width = quickPlayButton.Height = Math.Clamp(args.NewSize.Width - 104, 24, 36);
        };
        root.Unloaded += (_, _) => RetireAction();
        UpdateQuickAction();
        (bool?, bool?, double?, double?, bool, bool)? lastState = null;
        var hideStill = EpisodeSpoilerPolicy.HideImage("episode", episode.StillIsEpisodeStill,
            episode.UserData?.Played, episode.UserData?.IsInProgress, episode.UserData?.PositionSeconds,
            _episodeSpoilerPreferences?.HideImages == true);
        root.Tag = new RetainedEpisodeCard(episode, () =>
        {
            var state = (episode.UserData?.Played, episode.UserData?.IsInProgress, episode.UserData?.PositionSeconds,
                episode.UserData?.DurationSeconds, _episodeSpoilerPreferences?.HideImages == true, _episodeSpoilerPreferences?.HideOverviews == true);
            if (lastState == state) return;
            lastState = state;
            mediaItem.UserState ??= new();
            mediaItem.UserState.Played = episode.UserData?.Played == true;
            mediaItem.UserState.IsInProgress = episode.UserData?.IsInProgress == true;
            mediaItem.PositionSeconds = episode.UserData?.PositionSeconds;
            mediaItem.DurationSeconds = episode.UserData?.DurationSeconds;
            UpdateQuickAction();
            var nextHideStill = EpisodeSpoilerPolicy.HideImage("episode", episode.StillIsEpisodeStill,
                episode.UserData?.Played, episode.UserData?.IsInProgress, episode.UserData?.PositionSeconds,
                _episodeSpoilerPreferences?.HideImages == true);
            if (hideStill != nextHideStill && !string.IsNullOrEmpty(episode.StillUrl))
                _ = LoadEpisodeCardStillAsync(stillBorder, episode, actionToken);
            hideStill = nextHideStill;
        });

        return root;
    }

    private Action<bool> AddEpisodeCardOverlays(Grid host, Episode episode)
    {
        // 56 = the hover "More actions" button (12 margin + 36) plus an 8 gap.
        var hosts = CardBadgeHosts.Create(host, CardOverlayGeometry.ForWideCard(), episode.UserData is { Played: false, PositionSeconds: > 0, DurationSeconds: > 0 } ? 8 : 0,
            bottomRightClearance: 56);
        var service = App.Services.GetRequiredService<global::SiloPlayer.Services.CardOverlayService>();
        var state = new UserState { Played = episode.UserData?.Played == true };
        var indicator = new CardWatchStatusIndicator { Name = "SeriesEpisodeWatchedCheck" };
        host.Children.Add(indicator);
        void Arrange()
        {
            var geometry = host.ActualWidth > 0 && host.ActualHeight > 0
                ? CardOverlayGeometry.ForWideCard(host.ActualWidth, host.ActualHeight, service.Preset)
                : CardOverlayGeometry.ForWideCard(preset: service.Preset);
            indicator.Update(state, geometry, borderInset: 0);
            hosts.ReserveWatchStatus(geometry.WideWidth, geometry, indicator);
        }
        host.SizeChanged += (_, _) => Arrange();
        indicator.Resized += Arrange;
        void Render()
        {
            Arrange();
            var prefs = service.GetPrefs();
            if (prefs == null) { hosts.Clear(); return; }
            var summary = episode.OverlaySummary;
            var data = new global::SiloPlayer.Services.OverlayData
            {
                Resolution = summary?.Resolution,
                Hdr = summary?.Hdr,
                Audio = summary?.Audio,
                AudioChannels = summary?.AudioChannels,
                VideoCodec = summary?.VideoCodec,
                Container = summary?.Container,
                AspectRatio = summary?.AspectRatio,
                ReleaseType = summary?.ReleaseType,
                Edition = summary?.Edition,
                MultiAudio = summary?.MultiAudio == true,
                MultiSub = summary?.MultiSub == true,
                Runtime = episode.Runtime > 0 ? episode.Runtime : null,
            };
            hosts.Show(CardBadgeHosts.ForData(data, service, 1));
        }

        Render();
        if (!service.IsLoaded)
            _ = EnsureEpisodeCardOverlaysLoadedAsync(Render);
        return watched =>
        {
            if (state.Played == watched) return;
            state.Played = watched;
            Arrange();
        };
    }

    private async Task EnsureEpisodeCardOverlaysLoadedAsync(Action render)
    {
        try
        {
            await App.Services.GetRequiredService<global::SiloPlayer.Services.CardOverlayService>().EnsureLoadedAsync();
            DispatcherQueue.TryEnqueue(() => render());
        }
        catch { }
    }

    private Task LoadSeriesPrimaryEpisodesAsync(string seasonContentId)
    {
        // Share repeated paints of one target, but let a new primary season
        // supersede it without waiting for the old transport to complete.
        if (_seriesPrimaryEpisodesContentId == seasonContentId
            && _seriesPrimaryEpisodesTask is { IsCompleted: false }
            && _seriesPrimaryEpisodesCurrent?.Invoke() == true)
            return _seriesPrimaryEpisodesTask;

        var generation = ++_seriesPrimaryEpisodesGeneration;
        ViewModel.EpisodesLoadFailed = false;
        var item = ViewModel.Item;
        var parentId = item?.SeriesId;
        var parentRevision = ViewModel.ParentPlaybackRevision;
        var libraryId = ViewModel.LibraryId;
        var navigation = _navigationCts;
        var token = navigation?.Token ?? CancellationToken.None;
        var catalogApi = App.Services.GetRequiredService<CatalogApi>();
        var context = catalogApi.CaptureContext();
        bool Current() => generation == _seriesPrimaryEpisodesGeneration
            && item is { Type: "series", HasAuthoritativePlayTarget: false }
            && ReferenceEquals(ViewModel.Item, item) && item.SeriesId == parentId
            && ViewModel.ParentPlaybackRevision == parentRevision
            && SeriesPrimaryActionResolver.Resolve(ViewModel.Seasons).TargetSeasonId == seasonContentId
            && ReferenceEquals(_navigationCts, navigation) && IsCurrentDetail(item.ContentId)
            && ViewModel.LibraryId == libraryId && !token.IsCancellationRequested && catalogApi.IsCurrentContext(context);
        _seriesPrimaryEpisodesContentId = seasonContentId;
        _seriesPrimaryEpisodesCurrent = Current;
        return _seriesPrimaryEpisodesTask = LoadAsync();

        async Task LoadAsync()
        {
            try
            {
                EpisodesResponse response;
                var attempt = 0;
                while (true)
                {
                    var revision = ViewModel.WatchedStateRevision;
                    var remoteRevision = ViewModel.RemoteStateRevision;
                    response = await catalogApi.GetItemEpisodesAsync(seasonContentId, libraryId, token);
                    if (!Current()) return;
                    if (revision == ViewModel.WatchedStateRevision && remoteRevision == ViewModel.RemoteStateRevision) break;
                    if (++attempt == 3) { ViewModel.EpisodesLoadFailed = true; return; }
                }
                ViewModel.EpisodesSeasonContentId = seasonContentId;
                ViewModel.Episodes.Clear();
                foreach (var episode in response.Episodes)
                    ViewModel.Episodes.Add(episode);
                if (response.Episodes.Count > 0)
                    ViewModel.SelectedSeasonNumber = response.Episodes[0].SeasonNumber;
            }
            catch
            {
                if (Current()) ViewModel.Episodes.Clear();
            }
        }
    }

    /// <summary>
    /// A series' season count leaves out Specials (official #7199), so it is counted from the loaded seasons. The
    /// server's number may include Specials: until they are read it only holds the badge's place, unseen.
    /// </summary>
    private void ShowSeasonCount(MediaItemDetail item)
    {
        var loaded = ViewModel.Seasons.Count > 0;
        var count = loaded ? SeasonLabels.RegularCount(ViewModel.Seasons) : ViewModel.SeasonsLoadFailed ? 0 : item.SeasonCount ?? 0;
        SiloPlayer.Controls.MediaItemCardActions.BindText(SeasonCountText, "Text", element => element.Text = SiloPlayer.Core.Localization.AppStrings.Uppercase(SiloPlayer.Core.Localization.AppStrings.Get("web.detail.badges.seasons", new Dictionary<string, object?> { ["count_text"] = count.ToString("N0", SiloPlayer.Core.Localization.AppStrings.FormatCulture),  ["count"] = count })));
        SeasonCountBadge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SeasonCountBadge.Opacity = loaded ? 1 : 0;
    }

    /// <summary>What the page calls the title: an untitled episode reads "Episode 2" in the viewer's language.</summary>
    private static string DisplayTitle(MediaItemDetail item) => EpisodeLabels.DisplayTitle(item.Type, item.EpisodeNumber, item.Title);

    private void UpdateSeriesCountsFromLoadedSeasons()
    {
        if (ViewModel.Item?.Type != "series" || ViewModel.SeasonsLoadFailed)
            return;

        var episodeCount = ViewModel.Seasons.Sum(season => Math.Max(0, season.EpisodeCount));
        ShowSeasonCount(ViewModel.Item);
        SiloPlayer.Controls.MediaItemCardActions.BindText(EpisodeCountText, "Text", element => element.Text = SiloPlayer.Core.Localization.AppStrings.Uppercase(SiloPlayer.Core.Localization.AppStrings.Get("web.detail.badges.episodes", new Dictionary<string, object?> { ["count_text"] = (episodeCount).ToString("N0", SiloPlayer.Core.Localization.AppStrings.FormatCulture),  ["count"] = episodeCount })));
        EpisodeCountBadge.Visibility = episodeCount > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private long _cardArtworkLoadRevision;
    private Task LoadEpisodeStillAsync(Border stillBorder, Episode episode)
        => LoadEpisodeCardStillAsync(stillBorder, episode, _navigationCts?.Token ?? CancellationToken.None);

    private async Task LoadEpisodeCardStillAsync(Border stillBorder, Episode episode, CancellationToken token)
    {
        var owner = ViewModel.Item;
        var navigationOwner = _navigationCts;
        var api = App.Services.GetRequiredService<SiloApiClient>();
        var context = api.CaptureContext();
        var stillUrl = episode.StillUrl!;
        var stillRevision = ++_cardArtworkLoadRevision;
        stillBorder.Tag = stillRevision;
        bool Current() => !token.IsCancellationRequested && ReferenceEquals(_navigationCts, navigationOwner) &&
            ReferenceEquals(ViewModel.Item, owner) && api.IsCurrentContext(context) && Equals(stillBorder.Tag, stillRevision);
        var completed = false;
        ++_detailArtworkLoads;
        try
        {
            var imageService = App.Services.GetRequiredService<ImageService>();
            var httpClient = App.Services.GetRequiredService<HttpClient>();

            var bytes = await imageService.GetImageAsync(
                episode.ContentId, "still", stillUrl, httpClient, token);

            if (!Current()) return;
            if (bytes == null)
            {
                completed = imageService.IsKnownUnavailable(episode.ContentId, "still", stillUrl);
                return;
            }
            _episodeSpoilerPreferences ??= App.Services.GetService<EpisodeSpoilerPreferences>();
            if (_episodeSpoilerPreferences != null) await _episodeSpoilerPreferences.EnsureLoadedAsync(token);
            if (!Current()) return;
            bool HideStill() => EpisodeSpoilerPolicy.HideImage("episode", episode.StillIsEpisodeStill,
                episode.UserData?.Played, episode.UserData?.IsInProgress, episode.UserData?.PositionSeconds,
                _episodeSpoilerPreferences?.HideImages == true);
            var hideStill = HideStill();
            if (hideStill)
                bytes = await ArtworkEffects.BlurEpisodeStillAsync(bytes, token);

            var bitmapImage = new BitmapImage
            {
                DecodePixelWidth = EpisodeStillDecodeWidth,
                DecodePixelType = DecodePixelType.Logical
            };
            using var stream = new MemoryStream(bytes);
            await bitmapImage.SetSourceAsync(stream.AsRandomAccessStream());

            var image = new Image { FlowDirection = FlowDirection.LeftToRight,
                Source = bitmapImage,
                Stretch = Microsoft.UI.Xaml.Media.Stretch.UniformToFill,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch
            };

            // Replace the placeholder. The stillBorder may be nested inside a
            // progress-overlay Grid, but it is still the same object reference
            // so setting its Child updates the visual tree correctly. Recheck
            // spoiler policy after blur/decode awaits, even before the queued
            // preference-change callback has refreshed the retained card.
            if (!Current() || hideStill != HideStill()) return;
            stillBorder.Child = image;
            // Clear the placeholder background so the image shows through
            stillBorder.Background = null;
            completed = true;
        }
        catch { }
        finally
        {
            --_detailArtworkLoads;
            // A spoiler-policy repaint supersedes its predecessor's recovery
            // state as well as its pixels, regardless of completion order.
            if (ReferenceEquals(_navigationCts, navigationOwner) && Equals(stillBorder.Tag, stillRevision))
            {
                if (completed) _interruptedCardArtwork.Remove(stillBorder);
                else _interruptedCardArtwork.Add(stillBorder);
            }
        }
    }
}
