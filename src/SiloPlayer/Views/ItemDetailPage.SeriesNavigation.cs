using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Messaging;
using SiloPlayer.Services;
using Windows.System;

namespace SiloPlayer.Views;

public sealed partial class ItemDetailPage
{
    private sealed class SeriesScreen(string id, int? library, CatalogApi api)
    {
        public string Id { get; } = id;
        public int? Library { get; } = library;
        public ApiIdentityContext Identity { get; } = api.CaptureIdentityContext();
        public ApiRequestContext Context { get; } = api.CaptureContext();
        public long Language { get; } = api.MetadataLanguageGeneration;
        public bool? TitleArtEnabled;
        public SharedArtworkReads<(BitmapImage Image, BitmapImage? Blur)> UnavailablePosters { get; } = new();
        public MediaItemDetail? Series;
        public IReadOnlyList<Season> Seasons = [];
        public int? ExplicitSeason;
        public Season? Selected;
        public IReadOnlyList<Episode> Episodes = [];
        public IReadOnlyList<Episode> Unavailable = [];
        public Dictionary<string, Episode>? PlaybackEpisodes;
        public bool PlaybackFailed;
        public SeriesEpisodeRail Rail = SeriesEpisodeRail.Empty;
        public IReadOnlyList<SeriesEpisodeCard> Cards => Rail.Cards;
        public HashSet<string> Unfolded { get; } = new(StringComparer.Ordinal);
        public int Page;
        public double Offset;
        public bool Browsed;
        public bool ShowSeason;
        public bool Loaded;
        public bool UnavailableLoaded;
        public bool Loading;
        public Task? PrimaryReady;
        public string? LegacyTargetSeason;
        public IReadOnlyList<Episode>? LegacyTargetEpisodes;
        public bool Failed;
        public bool SeasonMissing;
        public bool SelectionChanged;
        public bool RefreshQueued;
        public bool RefreshPending;
        public long MergeRevision;
        public DateOnly Today = DateOnly.FromDateTime(DateTime.Today);
        public CatalogSeasonRequestState? RequestState;
        public HashSet<string> RefusedRequests { get; } = new(StringComparer.Ordinal);
    }

    private SeriesScreen? _seriesScreen;
    private CancellationTokenSource? _seriesNavigationRead;
    private CancellationTokenSource? _seriesSeasonLifetime;
    private CancellationTokenSource? _seriesPlaybackRead;
    private CancellationTokenSource? _seriesSelectionRead;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _seriesDayTimer;
    private StackPanel? _seriesNavigationPanel;
    private Grid? _seriesToolbarLayout;
    private Grid? _seriesToolbar;
    private StackPanel? _seriesPills;
    private ScrollViewer? _seriesPillsScroll;
    private StackPanel? _seriesPillsHost;
    private bool? _seriesPillsOnSeparateRow;
    private Button? _seriesTranslateEpisodes;
    private Button? _seriesPreviousPills;
    private Button? _seriesNextPills;
    private bool _seasonArrowsQueued;
    private ScrollViewer? _seriesRail;
    private ItemsRepeater? _seriesRepeater;
    private StackPanel? _seriesFooter;
    private Border? _seriesSeasonPanel;
    private ContentControl? _seriesEpisodeOrderSummary;
    private TextBlock? _seriesRailStatus;
    private TextBlock? _seriesTransitionStatus;
    private TextBlock? _seriesWatchedProgress;
    private StackPanel? _seriesSkeleton;
    private Button? _seriesRetry;
    private Button? _seriesRange;
    private Button? _seriesSearch;
    private Button? _seriesPreviousRange;
    private Button? _seriesNextRange;
    private Button? _seriesPreviousCards;
    private Button? _seriesNextCards;
    private Button? _seriesMore;
    private ItemDetailPage? _embeddedSeasonPage;
    private bool _isEmbeddedSeason;
    private bool _seriesSwitchCommitting;
    private long _seriesSelectionRevision;
    private (string ContentId, int? Library, Season? Season)? _pendingSeriesSelection;
    private double _seriesEpisodeWidth = 240;
    private string? _seriesRevealKey;
    private string? _seriesFocusKey;
    private string? _seriesKeyboardFocusEpisode;
    private int _seriesKeyboardFocusAction = -1;
    private string? _retainedSeriesRoute;
    private IReadOnlyList<SeriesEpisodeCard>? _renderedSeriesCards;
    private int _renderedSeriesPage = -1;
    private string? _renderedSeriesItem;
    private EventChannelClient? _seriesEvents;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _seriesRefreshTimer;
    private ItemDetailNavigationArgs? _seriesRoute;
    private SeriesVisitState? _seriesRestore;
    private double _seriesRestoreInitialOffset;
    private bool _seriesRestoreScrolled;

    private async Task<MediaItemDetail?> ResolveSeriesRouteAsync(MediaItemDetail item, int? library, CancellationToken token)
    {
        if (item.Type != "season" || string.IsNullOrEmpty(item.SeriesId)) return null;
        try
        {
            var api = App.Services.GetRequiredService<CatalogApi>();
            var context = api.CaptureContext();
            var parent = await api.GetItemDetailAsync(item.SeriesId, library, token);
            if (token.IsCancellationRequested || !api.IsCurrentContext(context)
                || !IsCurrentDetail(item.ContentId) || parent.Type != "series" || parent.ContentId != item.SeriesId)
                return null;
            _seriesScreen = new SeriesScreen(parent.ContentId, library, api)
            {
                Series = parent,
                ExplicitSeason = item.SeasonNumber,
            };
            return parent;
        }
        catch (Exception ex) when (ex is ApiException or HttpRequestException or OperationCanceledException)
        {
            return null;
        }
    }

    private void PrepareSeriesNavigation(MediaItemDetail item)
    {
        var id = item.Type switch { "series" => item.ContentId, "episode" => item.SeriesId, _ => null };
        ViewModel.OwnsSeriesEpisodeSelection = !string.IsNullOrEmpty(id);
        if (string.IsNullOrEmpty(id))
        {
            RetireSeriesNavigation(clear: true);
            return;
        }

        var library = ViewModel.LibraryId;
        if (_seriesRestore is { } saved && saved.SeriesId == id) library = saved.SeriesLibraryId;
        else if (_seriesSwitchCommitting && _seriesScreen is { } switching && switching.Id == id)
            library = switching.Library;
        var api = App.Services.GetRequiredService<CatalogApi>();
        if (_seriesScreen is not { } screen || screen.Id != id || screen.Library != library
            || !api.IsCurrentContext(screen.Context) || screen.Language != api.MetadataLanguageGeneration)
        {
            // A reconnect or language change retires the rows. The chosen season and the switch
            // that is loading this route still belong to the viewer.
            var retained = _seriesScreen is { } previous && previous.Id == id && previous.Library == library
                && api.IsCurrentIdentityContext(previous.Identity) ? previous : null;
            RetireSeriesNavigation(clear: true, keepSwitch: retained != null);
            _seriesScreen = screen = new SeriesScreen(id, library, api) { ExplicitSeason = retained?.ExplicitSeason };
        }
        if (_seriesRestore is { } prior && prior.SeriesId == id)
        {
            screen.ExplicitSeason = prior.SeasonNumber;
            screen.ShowSeason = prior.SeasonDetailsOpen;
            screen.Page = prior.Range;
            screen.Offset = prior.RailOffset;
        }
        if (item.Type == "series") screen.Series = item;
        if (item.Type == "episode") screen.ExplicitSeason = item.SeasonNumber;
        EnsureSeriesNavigationControls();
        WeakReferenceMessenger.Default.Unregister<SeriesRequestChanged>(this);
        WeakReferenceMessenger.Default.Register<ItemDetailPage, SeriesRequestChanged>(this,
            static (page, change) => page.OnSeriesRequestChanged(change));
        WeakReferenceMessenger.Default.Unregister<MediaSurfaceChanged>(this);
        WeakReferenceMessenger.Default.Register<ItemDetailPage, MediaSurfaceChanged>(this,
            static (page, change) => page.OnSeriesWatchedChange(change));
        WeakReferenceMessenger.Default.Unregister<MediaStateInvalidated>(this);
        WeakReferenceMessenger.Default.Register<ItemDetailPage, MediaStateInvalidated>(this,
            static (page, change) => page.OnSeriesStateInvalidated(change));
        _seriesEvents ??= App.Services.GetService<EventChannelClient>();
        if (_seriesEvents != null)
        {
            _seriesEvents.EventReceived -= OnSeriesEvent;
            _seriesEvents.EventReceived += OnSeriesEvent;
        }
        _seriesNavigationPanel!.Visibility = Visibility.Visible;
        SeasonsSection.Visibility = EpisodesSection.Visibility = SiblingEpisodesSection.Visibility = Visibility.Collapsed;
        RenderSeriesNavigation();
    }

    private void EnsureSeriesNavigationControls()
    {
        if (_seriesNavigationPanel != null) return;
        _seriesNavigationPanel = new StackPanel { Name = "SeriesEpisodeNavigation", Spacing = 12, Margin = new Thickness(0, 0, 0, 4) };
        AutomationProperties.SetName(_seriesNavigationPanel, AppStrings.Get("web.detail.seasons.navigationRegion"));
        _seriesNavigationPanel.KeyDown += SeriesNavigation_KeyDown;
        DetailContentPanel.Children.Insert(0, _seriesNavigationPanel);

        _seriesToolbarLayout = new Grid { ColumnSpacing = 8 };
        _seriesToolbarLayout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _seriesToolbarLayout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _seriesToolbarLayout.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        _seriesToolbarLayout.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        _seriesToolbarLayout.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        _seriesToolbar = new Grid { ColumnSpacing = 8 };
        _seriesToolbar.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        _seriesToolbar.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        var filters = new WrapPanel { HorizontalSpacing = 8, VerticalSpacing = 8, VerticalAlignment = VerticalAlignment.Center };
        var actions = new WrapPanel { HorizontalSpacing = 8, VerticalSpacing = 8, VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right };
        Grid.SetColumn(actions, 1);
        _seriesToolbar.Children.Add(filters);
        _seriesToolbar.Children.Add(actions);
        Grid.SetColumn(_seriesToolbar, 2);
        var title = new TextBlock { Name = "SeriesEpisodesHeading", FontSize = 20, VerticalAlignment = VerticalAlignment.Center,
            FontWeight = Microsoft.UI.Text.FontWeights.Bold };
        Localized.SetText(title, "web.detail.episodes.heading");
        App.Services.GetService<AccessibilityService>()?.ApplySaved(title);
        _seriesToolbarLayout.Children.Add(title);
        _seriesPills = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Left };
        _seriesPillsScroll = new ScrollViewer
        {
            Name = "SeriesSeasonPills", Content = _seriesPills,
            HorizontalScrollMode = ScrollMode.Enabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        _seriesPreviousPills = SeriesIconButton("\uE76B", "web.detail.carousel.scrollLeft", () => ScrollSeasonPills(-1));
        _seriesNextPills = SeriesIconButton("\uE76C", "web.detail.carousel.scrollRight", () => ScrollSeasonPills(1));
        _seriesPreviousPills.Visibility = _seriesNextPills.Visibility = Visibility.Collapsed;
        _seriesPillsHost = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 2, HorizontalAlignment = HorizontalAlignment.Left,
            Children = { _seriesPreviousPills, _seriesPillsScroll, _seriesNextPills },
        };
        _seriesPillsScroll.ViewChanged += (_, _) => QueueSeasonPillArrows();
        _seriesPills.SizeChanged += (_, _) => QueueSeasonPillArrows();
        Grid.SetColumn(_seriesPillsHost, 1);
        _seriesToolbarLayout.Children.Add(_seriesPillsHost);
        _seriesRange = SeriesButton("web.detail.episodes.heading", () => _ = ShowSeriesPickerAsync(false), text: false);
        _seriesRange.Name = "SeriesEpisodeRange";
        filters.Children.Add(_seriesRange);
        _seriesSearch = SeriesIconButton("\uE721", "web.search.label", () => _ = ShowSeriesPickerAsync(true));
        filters.Children.Add(_seriesSearch);
        _seriesWatchedProgress = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
        actions.Children.Add(_seriesWatchedProgress);
        _seriesMore = SeriesIconButton("\uE712", "web.detail.actions.more", ToggleSeasonPanel);
        _seriesMore.Name = "SeriesSeasonDetailsButton";
        actions.Children.Add(_seriesMore);
        _seriesPreviousCards = SeriesIconButton("\uE76B", "web.detail.carousel.scrollLeft", () => ScrollSeriesRail(-1));
        _seriesNextCards = SeriesIconButton("\uE76C", "web.detail.carousel.scrollRight", () => ScrollSeriesRail(1));
        actions.Children.Add(_seriesPreviousCards);
        actions.Children.Add(_seriesNextCards);
        _seriesToolbarLayout.Children.Add(_seriesToolbar);
        _seriesNavigationPanel.Children.Add(_seriesToolbarLayout);
        _seriesTranslateEpisodes = new Button
        {
            Name = "SeriesTranslateEpisodesButton", Visibility = Visibility.Collapsed,
            HorizontalAlignment = HorizontalAlignment.Left,
            Style = (Style)Application.Current.Resources["SecondaryButtonStyle"],
        };
        _seriesTranslateEpisodes.Click += TranslateEpisodesButton_Click;
        _seriesNavigationPanel.Children.Add(_seriesTranslateEpisodes);

        _seriesTransitionStatus = new TextBlock { Visibility = Visibility.Collapsed, FontSize = 14 };
        AutomationProperties.SetLiveSetting(_seriesTransitionStatus, AutomationLiveSetting.Polite);
        _seriesNavigationPanel.Children.Add(_seriesTransitionStatus);

        _seriesSkeleton = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, Visibility = Visibility.Collapsed };
        for (var i = 0; i < 2; i++)
            _seriesSkeleton.Children.Add(new SkeletonBackdrop { Width = 240, Height = 135 });
        _seriesNavigationPanel.Children.Add(_seriesSkeleton);
        _seriesRailStatus = new TextBlock { FontSize = 14, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        _seriesNavigationPanel.Children.Add(_seriesRailStatus);
        _seriesRetry = SeriesButton("common.tryAgain", () =>
        {
            if (_seriesScreen is { PlaybackFailed: true, Failed: false, SeasonMissing: false } screen)
                _ = LoadSeriesPlaybackAsync(screen);
            else _ = LoadSeriesNavigationAsync(reload: true);
        });
        _seriesNavigationPanel.Children.Add(_seriesRetry);
        _seriesEpisodeOrderSummary = new ContentControl
        {
            Name = "SeriesEpisodeOrderSummary", Visibility = Visibility.Collapsed,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        _seriesNavigationPanel.Children.Add(_seriesEpisodeOrderSummary);

        _seriesRepeater = new ItemsRepeater
        {
            HorizontalCacheLength = 0,
            VerticalCacheLength = 0,
            Layout = new StackLayout { Orientation = Orientation.Horizontal, Spacing = 16 },
            ItemTemplate = Resources["SeriesEpisodeCardTemplate"],
            Margin = new Thickness(3, 3, 3, 3),
        };
        _seriesRepeater.ElementPrepared += (sender, args) =>
        {
            if (args.Element is SlicedContent cell && sender.ItemsSource is SeriesEpisodeCard[] slice
                && args.Index >= 0 && args.Index < slice.Length)
            {
                var index = args.Index;
                var screen = _seriesScreen;
                var card = slice[index];
                cell.Prepare(() => BuildSeriesRailCard(card), () => screen != null && ReferenceEquals(screen, _seriesScreen)
                    && ReferenceEquals(sender.ItemsSource, slice) && _navigationCts is { IsCancellationRequested: false });
                SizeSeriesSlot(cell);
            }
        };
        _seriesRepeater.ElementClearing += (_, args) =>
        {
            if (args.Element is SlicedContent cell) cell.Clear();
        };
        _seriesRail = new ScrollViewer
        {
            Name = "SeriesEpisodeRail", Content = _seriesRepeater,
            HorizontalScrollMode = ScrollMode.Enabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        // Programmatic reveals and layout changes also raise ViewChanged. Only user input
        // should stop a late availability merge from following the selected episode.
        void Browse() { if (_seriesScreen is { } screen) screen.Browsed = true; }
        _seriesRail.DirectManipulationStarted += (_, _) => Browse();
        _seriesRail.AddHandler(PointerWheelChangedEvent, new PointerEventHandler((_, args) =>
        {
            if (args.GetCurrentPoint(_seriesRail).Properties.IsHorizontalMouseWheel
                || Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
                    .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down)) Browse();
        }), true);
        _seriesRail.AddHandler(KeyDownEvent, new KeyEventHandler((_, args) =>
        {
            if (args.Key is VirtualKey.Left or VirtualKey.Right or VirtualKey.Home or VirtualKey.End) Browse();
        }), true);
        _seriesRail.ViewChanged += (_, _) =>
        {
            if (_seriesScreen is { } screen && _seriesRevealKey == null) screen.Offset = _seriesRail.HorizontalOffset;
            UpdateSeriesArrowState();
        };
        _seriesRail.SizeChanged += (_, _) => UpdateSeriesArrowState();
        _seriesNavigationPanel.Children.Add(_seriesRail);
        _seriesFooter = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center };
        _seriesPreviousRange = SeriesButton("web.detail.carousel.scrollLeft", () => ChangeSeriesRange(-1), text: false);
        _seriesNextRange = SeriesButton("web.detail.carousel.scrollRight", () => ChangeSeriesRange(1), text: false);
        Localized.SetName(_seriesPreviousRange, "web.detail.carousel.scrollLeft");
        Localized.SetName(_seriesNextRange, "web.detail.carousel.scrollRight");
        _seriesFooter.Children.Add(_seriesPreviousRange);
        _seriesFooter.Children.Add(SeriesButton("web.detail.episodes.heading", () =>
        {
            if (_seriesScreen is not { } screen || SeriesRailPlayTarget(screen) is not { } target) return;
            if (ViewModel.Item is { Type: "episode" } episode && episode.ContentId != target && screen.Rail.EpisodeById(target) is { } row)
                OpenSeriesEpisode(row, target);
            else
            {
                screen.Browsed = false;
                screen.Page = screen.Rail.PageFor(target);
                _seriesRevealKey = target;
                RenderSeriesNavigation();
            }
        }, text: false));
        _seriesFooter.Children.Add(_seriesNextRange);
        _seriesNavigationPanel.Children.Add(_seriesFooter);
        _seriesSeasonPanel = new Border
        {
            Name = "SeriesSeasonDetails", CornerRadius = new CornerRadius(12),
            BorderBrush = SeriesBrush("BorderBrush"), BorderThickness = new Thickness(1),
            Background = SeriesBrush("SurfaceBrush"), Padding = new Thickness(16),
            Visibility = Visibility.Collapsed,
        };
        _seriesNavigationPanel.Children.Add(_seriesSeasonPanel);
    }

    private static Brush SeriesBrush(string resource) => (Brush)Application.Current.Resources[resource];

    private static Button SeriesButton(string key, Action action, bool text = true)
    {
        var button = new Button
        {
            Style = (Style)Application.Current.Resources["SecondaryButtonStyle"],
            MinHeight = 36, Padding = new Thickness(12, 4, 12, 4), CornerRadius = new CornerRadius(18),
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 14,
        };
        if (text) Localized.SetContent(button, key);
        button.Click += (_, _) => action();
        return button;
    }

    private static Button SeriesIconButton(string glyph, string key, Action action)
    {
        var button = SeriesButton(key, action, text: false);
        button.Content = new FontIcon { Glyph = glyph, FontSize = 14 };
        Localized.SetName(button, key);
        Localized.SetToolTip(button, key);
        return button;
    }

    private static string SeriesSeasonTitle(Season season)
        => SeriesSeasonTitle(season.SeasonNumber, season.IsSpecials);

    // The shared season name; the server's specials mark decides before the number, which can be any.
    private static string SeriesSeasonTitle(int? number, bool specials)
        => specials ? SeasonLabels.DisplayName(0)
            : number is { } season ? SeasonLabels.DisplayName(season) : AppStrings.Get("web.detail.seasons.seasonFallback");

    private async Task LoadSeriesNavigationAsync(bool reload)
    {
        if (_seriesScreen is not { } screen || _navigationCts is not { } navigation || ViewModel.Item is not { } item)
            return;
        if (!reload && screen.Loading) return;
        var reuse = !reload && screen.Loaded && !screen.Failed && !screen.SeasonMissing
            && (item.Type != "episode" || screen.Selected?.SeasonNumber == item.SeasonNumber);
        if (reuse)
        {
            _seriesSeasonLifetime ??= new();
            if (_seriesPlaybackRead == null && screen.PlaybackEpisodes == null && !screen.PlaybackFailed)
                _ = LoadSeriesPlaybackAsync(screen);
            _ = ConfigureEpisodesTranslationAsync();
            ApplySeriesEpisodeSelection(screen);
            if (screen.ShowSeason && screen.Selected is { } selectedSeason) _ = LoadEmbeddedSeasonAsync(screen, selectedSeason);
            _ = RefreshSeriesLocalDayAsync();
            RestoreSeriesVisit(screen, item);
            if (screen.UnavailableLoaded)
            {
                if (screen.Rail.HasMissingEpisodes && screen.RequestState == null) _ = RefreshSeriesRequestStateAsync(screen);
                if (screen.RefreshPending) QueueSeriesRefresh();
                return;
            }
        }

        _seriesNavigationRead?.Cancel();
        _seriesNavigationRead?.Dispose();
        var read = CancellationTokenSource.CreateLinkedTokenSource(navigation.Token);
        _seriesNavigationRead = read;
        var token = read.Token;
        var api = App.Services.GetRequiredService<CatalogApi>();
        var context = api.CaptureContext();
        var parentRevision = ViewModel.ParentPlaybackRevision;
        var detailLibrary = ViewModel.LibraryId;
        bool Current() => !token.IsCancellationRequested && ReferenceEquals(_seriesNavigationRead, read)
            && ReferenceEquals(_seriesScreen, screen) && IsCurrentDetail(item.ContentId)
            && ViewModel.LibraryId == detailLibrary && api.IsCurrentContext(context)
            && ViewModel.ParentPlaybackRevision == parentRevision;
        screen.Loading = true;
        screen.Failed = screen.SeasonMissing = false;
        if (reload)
        {
            screen.LegacyTargetSeason = null;
            screen.LegacyTargetEpisodes = null;
        }
        var primary = reuse ? null : new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        screen.PrimaryReady = primary?.Task;
        RenderSeriesNavigation();
        try
        {
            if (!reuse)
            {
                if (item.Type == "series")
                {
                    screen.Series = item;
                    if (reload)
                    {
                        var seasons = await api.GetSeasonsAsync(screen.Id, screen.Library, token);
                        if (!Current()) return;
                        screen.Seasons = seasons.Seasons;
                        ViewModel.AdoptSeriesSeasons(screen.Seasons);
                        UpdateSeriesCountsFromLoadedSeasons();
                        RenderEpisodeOrderSummary();
                        BuildMoreFlyout();
                    }
                    else if (ViewModel.SeasonsLoadFailed)
                    {
                        screen.Failed = true;
                        return;
                    }
                    else if (ViewModel.Seasons.Count > 0 || screen.Seasons.Count == 0)
                        screen.Seasons = ViewModel.Seasons.ToArray();
                }
                else if (screen.Seasons.Count == 0 || reload)
                {
                    var seasons = api.GetSeasonsAsync(screen.Id, screen.Library, token);
                    var parent = screen.Series == null || reload ? ReadSeriesParentAsync(api, screen, token)
                        : Task.FromResult(screen.Series);
                    await Task.WhenAll(seasons, parent);
                    if (!Current()) return;
                    screen.Series = await parent ?? screen.Series;
                    screen.Seasons = (await seasons).Seasons;
                    if (screen.Series != null)
                    {
                        RenderSeriesEpisodeHero(item);
                        RenderSeriesSections(screen.Series);
                    }
                }

                if (!Current()) return;
                var selected = SeriesEpisodeNavigation.SelectSeason(screen.Seasons, screen.Series ?? item, screen.ExplicitSeason);
                if (selected == null)
                {
                    RetireSeriesSeason();
                    screen.Selected = null;
                    screen.Episodes = screen.Unavailable = [];
                    screen.Rail = SeriesEpisodeRail.Empty;
                    if (item.Type == "episode") UpdateEpisodeRangePresentation();
                    screen.SeasonMissing = screen.ExplicitSeason != null;
                    screen.UnavailableLoaded = screen.Loaded = true;
                    if (item.Type == "series") await ApplySeriesActionAsync();
                    return;
                }
                if (screen.Selected?.ContentId != selected.ContentId) SetSeriesRailSeason(screen, selected);
                screen.Selected = selected;
            }
            if (screen.Selected is not { } season) return;
            _seriesSeasonLifetime ??= new();
            screen.UnavailableLoaded = false;
            var unavailableTask = ReadSeriesUnavailableAsync(api, season, screen.Library, token);
            if (!reuse)
            {
                var episodes = await api.GetItemEpisodesAsync(season.ContentId, screen.Library, token);
                if (!Current()) return;
                AdoptSeriesEpisodes(screen, episodes.Episodes);
                _ = LoadSeriesPlaybackAsync(screen);
                await MergeSeriesRailAsync(screen, Current, token, align: false);
                if (!Current()) return;
                screen.Loaded = true;
                if (screen.SelectionChanged || !reload || !screen.Browsed) ApplySeriesEpisodeSelection(screen);
                else if (item.Type == "episode") UpdateEpisodeRangePresentation();
                primary?.TrySetResult();
                screen.SelectionChanged = false;
                RestoreSeriesVisit(screen, item);
                _ = ConfigureEpisodesTranslationAsync();
                if (screen.ShowSeason && _embeddedSeasonPage?._currentContentId != season.ContentId)
                    _ = LoadEmbeddedSeasonAsync(screen, season);
                if (item.Type == "series") _ = ApplySeriesActionAsync();
            }
            var unavailable = await unavailableTask;
            if (!Current()) return;
            if (unavailable.Count > 0 || screen.Unavailable.Count > 0)
            {
                screen.Unavailable = unavailable;
                await MergeSeriesRailAsync(screen, Current, token, align: true);
                if (!Current()) return;
                StartSeriesDayWatch(screen);
            }
            screen.UnavailableLoaded = true;
            if (screen.Rail.HasMissingEpisodes)
                _ = RefreshSeriesRequestStateAsync(screen);
        }
        catch (OperationCanceledException) when (!Current()) { }
        catch (Exception ex)
        {
            if (Current())
            {
                screen.Failed = true;
                System.Diagnostics.Debug.WriteLine($"Series episode rail load failed: {ex.GetType().Name}");
            }
        }
        finally
        {
            primary?.TrySetResult();
            if (ReferenceEquals(_seriesNavigationRead, read) && ReferenceEquals(_seriesScreen, screen))
            {
                screen.Loading = false;
                if (Current())
                {
                    RenderSeriesNavigation();
                    RestoreSeriesVisit(screen, item);
                    if (screen.RefreshPending) QueueSeriesRefresh();
                }
            }
        }
    }

    // The inventory below may still be waiting for its own answer, or never get one: the newer rows decide their own files.
    private static void AdoptSeriesEpisodes(SeriesScreen screen, IReadOnlyList<Episode> episodes)
    {
        screen.PlaybackEpisodes = EpisodePlaybackInventory.Reconcile(screen.PlaybackEpisodes, screen.Episodes, episodes);
        screen.Episodes = episodes;
    }

    private static bool NeedsSeriesPlayback(SeriesScreen screen)
        => screen.Library != null && screen.Episodes.Any(row => row.Files is not { Count: > 0 });

    // Version scoping can leave a display row empty even though another library has a
    // playable file. Keep the optional inventory independent of the current hero.
    private async Task LoadSeriesPlaybackAsync(SeriesScreen screen)
    {
        _seriesPlaybackRead?.Cancel();
        _seriesPlaybackRead = null;
        screen.PlaybackFailed = false;
        if (screen.Selected is not { } season || _seriesSeasonLifetime == null || !NeedsSeriesPlayback(screen))
        {
            screen.PlaybackEpisodes = null;
            return;
        }
        // Until the new answer arrives, cards keep the reconciled last one: a refresh must not take Play away.
        using var read = CancellationTokenSource.CreateLinkedTokenSource(_seriesSeasonLifetime.Token);
        _seriesPlaybackRead = read;
        _seriesRetry!.Visibility = _seriesRailStatus!.Visibility = Visibility.Collapsed;
        var api = App.Services.GetRequiredService<CatalogApi>();
        var context = api.CaptureContext();
        bool Current() => !read.IsCancellationRequested && ReferenceEquals(_seriesPlaybackRead, read)
            && ReferenceEquals(screen, _seriesScreen) && screen.Selected?.ContentId == season.ContentId
            && api.IsCurrentContext(context) && api.IsCurrentIdentityContext(screen.Identity)
            && api.MetadataLanguageGeneration == screen.Language;
        try
        {
            var response = await api.GetEpisodesAsync(screen.Id, season.SeasonNumber, null, read.Token);
            if (!Current()) return;
            var playback = new Dictionary<string, Episode>(StringComparer.Ordinal);
            foreach (var row in response.Episodes) playback.TryAdd(row.ContentId, row);
            screen.PlaybackEpisodes = playback;
        }
        catch (Exception ex) when (ex is ApiException or HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            if (!Current()) return;
            screen.PlaybackFailed = screen.PlaybackEpisodes == null;
            RenderSeriesNavigation();
            return;
        }
        finally
        {
            if (ReferenceEquals(_seriesPlaybackRead, read)) _seriesPlaybackRead = null;
        }
        RefreshRealizedSeriesCards();
    }

    private static async Task<MediaItemDetail?> ReadSeriesParentAsync(CatalogApi api, SeriesScreen screen, CancellationToken token)
    {
        try
        {
            var item = await api.GetItemDetailAsync(screen.Id, screen.Library, token);
            return item.ContentId == screen.Id && item.Type == "series" ? item : null;
        }
        catch (ApiException ex) when (ex.StatusCode is 403 or 404) { return null; }
    }

    private static async Task<IReadOnlyList<Episode>> ReadSeriesUnavailableAsync(CatalogApi api, Season season,
        int? libraryId, CancellationToken token)
    {
        try
        {
            if (await api.CanShowUnavailableEpisodesAsync(token))
                return (await api.GetUnavailableEpisodesAsync(season.ContentId, libraryId, token)).Episodes;
        }
        catch (Exception ex) when (ex is ApiException or HttpRequestException or OperationCanceledException or System.Text.Json.JsonException) { }
        return [];
    }

    private async Task MergeSeriesRailAsync(SeriesScreen screen, Func<bool> current, CancellationToken token, bool align)
    {
        var episodes = screen.Episodes;
        var unavailable = screen.Unavailable;
        var revision = ++screen.MergeRevision;
        var day = screen.Today = DateOnly.FromDateTime(DateTime.Today);
        var unfolded = screen.Unfolded.ToHashSet(StringComparer.Ordinal);
        var rail = await Task.Run(() => new SeriesEpisodeRail(episodes, unavailable,
            SeriesEpisodeNavigation.Merge(episodes, unavailable, day, unfolded)), token);
        if (!current() || revision != screen.MergeRevision) return;
        screen.Rail = rail;
        if (align && !screen.Browsed) ApplySeriesEpisodeSelection(screen);
        else RenderSeriesNavigation();
    }

    private void ApplySeriesEpisodeSelection(SeriesScreen screen)
    {
        screen.Browsed = false;
        var item = ViewModel.Item;
        if (item?.Type == "episode") UpdateEpisodeRangePresentation();
        var target = _seriesRestore != null ? null : item?.Type == "episode" ? item.ContentId : SeriesRailPlayTarget(screen);
        if (target != null)
        {
            screen.Page = screen.Rail.PageFor(target);
            _seriesRevealKey = target;
        }
        else if (screen.SelectionChanged)
        {
            screen.Page = 0;
            screen.Offset = 0;
        }
        RenderSeriesNavigation();
        if (item?.Type == "series" && !ApplyAuthoritativeSeriesAction()) UpdateSeriesPlayTargetLabel();
    }

    private string? SeriesRailPlayTarget(SeriesScreen screen)
    {
        var seriesTarget = screen.Series?.PlayContentId ?? (ViewModel.Item?.Type == "series" ? _playableContentId : null);
        return screen.Rail.PlayTarget(seriesTarget, screen.Selected?.PlayContentId);
    }

    private void RenderSeriesNavigation()
    {
        if (_seriesScreen is not { } screen || _seriesNavigationPanel == null) return;
        _seriesToolbarLayout!.Visibility = screen.Loaded && screen.Selected == null ? Visibility.Collapsed : Visibility.Visible;
        if (screen.Seasons.Count > 1)
        {
            if (_seriesPills!.Children.Count != screen.Seasons.Count ||
                _seriesPills.Children.OfType<Button>().Where((button, index) => ((Season)button.Tag).ContentId != screen.Seasons[index].ContentId).Any())
            {
                _seriesPills.Children.Clear();
                foreach (var season in screen.Seasons)
                {
                    var id = season.ContentId;
                    var pill = SeriesButton("web.detail.seasons.heading", () =>
                    {
                        if (_seriesScreen?.Seasons.FirstOrDefault(current => current.ContentId == id) is { } current)
                            _ = SelectSeriesSeasonAsync(current);
                    });
                    pill.Tag = season;
                    MediaItemCardActions.BindText(pill, "Content", element => element.Content = SeriesSeasonTitle((Season)element.Tag));
                    _seriesPills.Children.Add(pill);
                }
            }
            for (var pillIndex = 0; pillIndex < _seriesPills.Children.Count; pillIndex++)
            {
                var pill = (Button)_seriesPills.Children[pillIndex];
                var season = screen.Seasons[pillIndex];
                if (((Season)pill.Tag).SeasonNumber != season.SeasonNumber || ((Season)pill.Tag).IsSpecials != season.IsSpecials)
                {
                    pill.Tag = season;
                    pill.Content = SeriesSeasonTitle(season);
                }
                var selected = season.ContentId == screen.Selected?.ContentId;
                pill.Background = selected ? SeriesBrush("SurfaceBrush") : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                pill.BorderBrush = selected ? SeriesBrush("SecondaryTextBrush") : pill.Background;
                pill.BorderThickness = new Thickness(1);
                AutomationProperties.SetItemStatus(pill, selected ? AppStrings.Get("web.detail.episodes.nowViewing") : "");
            }
        }
        _seriesPillsHost!.Visibility = _seriesPillsScroll!.Visibility = screen.Seasons.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        _seriesSkeleton!.Visibility = screen.Loading && screen.Cards.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _seriesMore!.Visibility = screen.Selected != null ? Visibility.Visible : Visibility.Collapsed;
        _seriesMore.IsEnabled = screen.Loaded && !screen.Failed;
        _seriesSeasonPanel!.Visibility = screen.ShowSeason && screen.Selected != null ? Visibility.Visible : Visibility.Collapsed;
        // As on the web page, a failed playback answer belongs to the open season panel, with its reason. Both show and
        // hide together, whatever else the rail is still reading.
        var playbackFailed = screen.PlaybackFailed && screen.ShowSeason;
        _seriesRetry!.Visibility = screen.Failed || screen.SeasonMissing || playbackFailed ? Visibility.Visible : Visibility.Collapsed;
        var showStatus = playbackFailed || !screen.Loading && (screen.Failed || screen.SeasonMissing
            || screen.Loaded && screen.Selected != null && screen.Cards.Count == 0);
        _seriesRailStatus!.Visibility = showStatus ? Visibility.Visible : Visibility.Collapsed;
        if (showStatus)
            _seriesRailStatus.Text = AppStrings.Get(screen.Failed ? "detail.error.loadEpisodes"
                : screen.SeasonMissing ? "web.detail.seasons.notFound"
                : playbackFailed ? "web.detail.page.itemLoadFailed" : "web.detail.seasons.noEpisodes");

        var pages = SeriesEpisodeNavigation.PageCount(screen.Cards.Count);
        screen.Page = Math.Clamp(screen.Page, 0, Math.Max(0, pages - 1));
        _seriesRange!.Visibility = _seriesSearch!.Visibility = _seriesFooter!.Visibility =
            pages > 1 ? Visibility.Visible : Visibility.Collapsed;
        if (pages > 1)
        {
            _seriesRange.Content = SeriesRangeLabel(screen, screen.Page);
            _seriesPreviousRange!.IsEnabled = screen.Page > 0;
            _seriesNextRange!.IsEnabled = screen.Page + 1 < pages;
            _seriesPreviousRange.Content = "‹" + (screen.Page > 0 ? " " + SeriesRangeLabel(screen, screen.Page - 1) : "");
            _seriesNextRange.Content = (screen.Page + 1 < pages ? SeriesRangeLabel(screen, screen.Page + 1) + " " : "") + "›";
            if (_seriesFooter.Children[1] is Button target)
            {
                var targetId = SeriesRailPlayTarget(screen);
                var targetEpisode = screen.Rail.EpisodeById(targetId);
                target.Visibility = targetEpisode == null ? Visibility.Collapsed : Visibility.Visible;
                if (targetEpisode != null) target.Content = SeriesEpisodeCode(targetEpisode, targetId);
            }
        }
        _seriesRail!.Visibility = screen.Cards.Count > 0 && !screen.Failed ? Visibility.Visible : Visibility.Collapsed;
        // At most one page of data is handed to WinUI. Its repeater realizes only the viewport.
        var active = ViewModel.Item?.ContentId;
        var changed = !ReferenceEquals(_renderedSeriesCards, screen.Cards) || _renderedSeriesPage != screen.Page
            || _renderedSeriesItem != active || _seriesRepeater!.ItemsSource is not SeriesEpisodeCard[];
        var focusId = changed ? FocusedSeriesEpisodeId() : null;
        if (focusId != null) _seriesKeyboardFocusEpisode = focusId;
        if (changed)
        {
            _seriesRepeater!.ItemsSource = screen.Rail.Slice(screen.Page);
            _renderedSeriesCards = screen.Cards;
            _renderedSeriesPage = screen.Page;
            _renderedSeriesItem = active;
        }
        var slice = (SeriesEpisodeCard[])_seriesRepeater!.ItemsSource;
        var cardIndex = screen.Rail.CardIndex(_seriesRevealKey);
        var index = cardIndex < 0 ? -1 : cardIndex - screen.Page * SeriesEpisodeNavigation.PageSize;
        if (index >= slice.Length) index = -1;
        var offset = index < 0 ? screen.Offset : Math.Max(0, index - (ActualWidth >= 768 ? 1 : 0)) * (_seriesEpisodeWidth + 16);
        var focusIndex = focusId == null ? -1 : screen.Rail.CardIndex(focusId) - screen.Page * SeriesEpisodeNavigation.PageSize;
        var repeated = _seriesRepeater;
        if (changed || _seriesRevealKey != null) DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!ReferenceEquals(_seriesScreen, screen) || repeated.ItemsSource != slice) return;
            _seriesRail.ChangeView(offset, null, null, disableAnimation: true);
            _seriesRevealKey = null;
            if (_seriesFocusKey != null && index >= 0 && repeated.TryGetElement(index) is SlicedContent cell)
                cell.WhenBuilt(element => { if (element is FrameworkElement card) FocusSeriesCard(card); });
            else if (focusIndex >= 0 && focusIndex < slice.Length && repeated.TryGetElement(focusIndex) is SlicedContent focusedSlot)
                focusedSlot.WhenBuilt(element => RestoreSeriesCardFocus(element, focusId));
        });
        UpdateSeriesNavigationSize(ActualWidth);
        UpdateSeriesArrowState();
        _embeddedSeasonPage?.RefreshEmbeddedPlayback();
    }

    private static int SeriesCardActionIndex(Button button)
        => VisualTreeHelper.GetParent(button) is EpisodeCardActionLayer layer ? layer.Children.IndexOf(button) : -1;

    private string? FocusedSeriesEpisodeId()
    {
        if (XamlRoot == null || FocusManager.GetFocusedElement(XamlRoot) is not Button { FocusState: FocusState.Keyboard } button)
            return null;
        string? id = null;
        for (DependencyObject? node = button; node != null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is FrameworkElement { Tag: RetainedEpisodeCard card }) id = card.Episode.ContentId;
            if (ReferenceEquals(node, _seriesRepeater) && id != null)
            {
                _seriesKeyboardFocusAction = SeriesCardActionIndex(button);
                return id;
            }
        }
        return null;
    }

    private string SeriesRangeLabel(SeriesScreen screen, int page, IReadOnlyList<SeriesEpisodeCard>? snapshot = null)
    {
        var cards = snapshot ?? screen.Cards;
        var first = cards[page * SeriesEpisodeNavigation.PageSize].Episode;
        var last = cards[Math.Min(cards.Count, (page + 1) * SeriesEpisodeNavigation.PageSize) - 1].Last;
        var labels = screen.Series?.EpisodeLabels ?? ViewModel.Item?.EpisodeLabels;
        var from = DateTimeDisplay.EpisodeAirDate(labels, first.AirDate) ?? first.EpisodeNumber.ToString("00");
        var to = DateTimeDisplay.EpisodeAirDate(labels, last.AirDate) ?? (EpisodeRange.End(last) ?? last.EpisodeNumber).ToString("00");
        return from == to ? from : AppStrings.Get("web.detail.episodes.numberRange",
            new Dictionary<string, object?> { ["start"] = from, ["end"] = to });
    }

    private void UpdateSeriesNavigationSize(double width)
    {
        if (_seriesScreen is not { } screen || _seriesPillsScroll == null || width <= 0) return;
        var separatePills = width < 768;
        if (_seriesPillsOnSeparateRow != separatePills)
        {
            Grid.SetRow(_seriesPillsHost!, separatePills ? 1 : 0);
            Grid.SetColumn(_seriesPillsHost!, separatePills ? 0 : 1);
            Grid.SetColumnSpan(_seriesPillsHost!, separatePills ? 3 : 1);
            Grid.SetColumn(_seriesToolbar!, separatePills ? 1 : 2);
            Grid.SetColumnSpan(_seriesToolbar!, separatePills ? 2 : 1);
            _seriesPillsOnSeparateRow = separatePills;
        }
        _seriesToolbarLayout!.RowSpacing = separatePills && screen.Seasons.Count > 1 ? 8 : 0;
        _seriesPillsHost!.MaxWidth = width < 768 ? Math.Max(0, width - 32) : Math.Clamp(width * .32, 180, 500);
        QueueSeasonPillArrows();
        var cardWidth = width < 1024 ? Math.Min(width * .64, 272) : Math.Clamp(width * .20, 224, 352);
        if (_seriesEpisodeWidth != cardWidth)
        {
            _seriesEpisodeWidth = cardWidth;
            if (_seriesRepeater!.ItemsSource is SeriesEpisodeCard[] cards)
                for (var i = 0; i < cards.Length; i++)
                    if (_seriesRepeater.TryGetElement(i) is SlicedContent cell) SizeSeriesSlot(cell);
        }
        foreach (var child in _seriesSkeleton!.Children.OfType<FrameworkElement>())
        {
            child.Width = cardWidth;
            child.Height = cardWidth * 9 / 16;
        }
        _seriesSkeleton.Children[1].Visibility = width < 640 ? Visibility.Collapsed : Visibility.Visible;
        _seriesPreviousCards!.Visibility = _seriesNextCards!.Visibility =
            width >= 640 && screen.Cards.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        _seriesWatchedProgress!.Visibility = width >= 1024 && screen.Selected != null ? Visibility.Visible : Visibility.Collapsed;
        if (screen.Selected is { } selected)
            _seriesWatchedProgress.Text = AppStrings.Get("web.detail.seasons.watchedProgress", new Dictionary<string, object?>
            {
                ["watched"] = selected.UserData?.WatchedCount ?? 0, ["count"] = selected.EpisodeCount,
                ["count_text"] = selected.EpisodeCount.ToString("N0", AppStrings.FormatCulture),
            });
    }

    private void SizeSeriesSlot(SlicedContent cell)
    {
        cell.Width = _seriesEpisodeWidth;
        cell.MinHeight = _seriesEpisodeWidth * 9 / 16 + 105;
        if (cell.BuiltContent is FrameworkElement card) card.Width = _seriesEpisodeWidth;
        else cell.SetPosterPlaceholder(_seriesEpisodeWidth * 9 / 16, new CornerRadius(12));
    }

    private void UpdateSeriesArrowState()
    {
        if (_seriesRail == null || _seriesScreen is not { } screen) return;
        _seriesPreviousCards!.IsEnabled = screen.Page > 0 || _seriesRail.HorizontalOffset > 1;
        _seriesNextCards!.IsEnabled = screen.Page + 1 < SeriesEpisodeNavigation.PageCount(screen.Cards.Count)
            || _seriesRail.HorizontalOffset + 1 < _seriesRail.ScrollableWidth;
    }

    private void QueueSeasonPillArrows()
    {
        if (_seasonArrowsQueued) return;
        _seasonArrowsQueued = DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _seasonArrowsQueued = false;
            UpdateSeasonPillArrows();
        });
    }

    private void UpdateSeasonPillArrows()
    {
        if (_seriesPillsScroll == null || _seriesPillsHost == null || _seriesPillsHost.MaxWidth <= 0
            || !double.IsFinite(_seriesPillsHost.MaxWidth)) return;
        var available = _seriesPillsHost.MaxWidth;
        // Arranged content can stretch to the scrollport. Size from the pill strip's
        // unconstrained measurement so the scrollport cannot grow on every layout pass.
        var desired = _seriesPills!.DesiredSize.Width;
        var needsArrows = desired > available + 1;
        var width = needsArrows ? Math.Max(0, available - 84) : desired > 0 ? Math.Min(available, desired) : available;
        if (double.IsNaN(_seriesPillsScroll.Width) || Math.Abs(_seriesPillsScroll.Width - width) > .5)
            _seriesPillsScroll.Width = width;
        _seriesPreviousPills!.Visibility = _seriesNextPills!.Visibility = needsArrows ? Visibility.Visible : Visibility.Collapsed;
        _seriesPreviousPills.IsEnabled = _seriesPillsScroll.HorizontalOffset > 1;
        _seriesNextPills.IsEnabled = _seriesPillsScroll.HorizontalOffset + 1 < _seriesPillsScroll.ScrollableWidth;
    }

    private void ScrollSeasonPills(int direction)
    {
        if (_seriesPillsScroll == null) return;
        var delta = direction * Math.Max(80, _seriesPillsScroll.ViewportWidth * .75);
        _seriesPillsScroll.ChangeView(Math.Clamp(_seriesPillsScroll.HorizontalOffset + delta, 0, _seriesPillsScroll.ScrollableWidth),
            null, null, disableAnimation: true);
    }

    private void ScrollSeriesRail(int direction)
    {
        if (_seriesRail == null || _seriesScreen is not { } screen) return;
        if (direction < 0 && _seriesRail.HorizontalOffset <= 1)
        {
            if (screen.Page > 0) ChangeSeriesRange(-1, fromEnd: true);
            return;
        }
        if (direction > 0 && _seriesRail.HorizontalOffset + 1 >= _seriesRail.ScrollableWidth)
        {
            if (screen.Page + 1 < SeriesEpisodeNavigation.PageCount(screen.Cards.Count)) ChangeSeriesRange(1);
            return;
        }
        screen.Browsed = true;
        var step = Math.Max(1, Math.Floor(_seriesRail.ViewportWidth / (_seriesEpisodeWidth + 16)));
        _seriesRail.ChangeView(Math.Clamp(_seriesRail.HorizontalOffset + direction * step * (_seriesEpisodeWidth + 16),
            0, _seriesRail.ScrollableWidth), null, null, disableAnimation: true);
    }

    private void ChangeSeriesRange(int delta, bool fromEnd = false)
    {
        if (_seriesScreen is not { } screen) return;
        screen.Browsed = true;
        _seriesRevealKey = null;
        screen.Page = Math.Clamp(screen.Page + delta, 0, Math.Max(0, SeriesEpisodeNavigation.PageCount(screen.Cards.Count) - 1));
        screen.Offset = fromEnd ? SeriesEpisodeNavigation.PageSize * (_seriesEpisodeWidth + 16) : 0;
        _renderedSeriesPage = -1;
        RenderSeriesNavigation();
    }

    private async Task SelectSeriesSeasonAsync(Season season)
    {
        if (_seriesScreen is not { } screen || !screen.Seasons.Contains(season)) return;
        if (ViewModel.Item?.Type == "episode" || _seriesSwitchCommitting)
        {
            await SwitchSeriesDetailAsync(screen.Id, screen.Library, season);
            return;
        }
        ++_seriesSelectionRevision;
        _seriesSelectionRead?.Cancel();
        if (screen.Selected?.ContentId == season.ContentId && !screen.Failed) return;
        StopSeriesNavigationRead(screen);
        screen.ExplicitSeason = season.SeasonNumber;
        SetSeriesRailSeason(screen, season);
        await LoadSeriesNavigationAsync(reload: false);
    }

    private void SetSeriesRailSeason(SeriesScreen screen, Season season)
    {
        screen.Selected = season;
        screen.SelectionChanged = true;
        screen.UnavailableLoaded = screen.Loaded = false;
        screen.Unfolded.Clear();
        screen.RequestState = null;
        screen.UnavailablePosters.Clear();
        screen.Episodes = screen.Unavailable = [];
        screen.Rail = SeriesEpisodeRail.Empty;
        if (_seriesRestore == null) screen.ShowSeason = false;
        RetireSeriesSeason();
        if (_seriesRestore == null)
        {
            screen.Offset = 0;
            screen.Page = 0;
        }
    }

    private void RetireSeriesSeason()
    {
        if (_seriesPicker?.IsLoaded == true) _seriesPicker.Hide();
        RetireEmbeddedSeason();
        _seriesPlaybackRead = null;
        if (_seriesScreen is { } screen)
        {
            screen.PlaybackEpisodes = null;
            screen.PlaybackFailed = false;
        }
        _seriesSeasonLifetime?.Cancel();
        _seriesSeasonLifetime?.Dispose();
        _seriesSeasonLifetime = null;
        _episodesTranslationCts?.Cancel();
        _episodesTranslationCts?.Dispose();
        _episodesTranslationCts = null;
        _episodesTranslationKey = null;
        _isTranslatingEpisodes = false;
        EpisodesTranslationButton.Visibility = Visibility.Collapsed;
    }

    private void OpenSeriesEpisode(Episode episode, string? partId = null)
    {
        if (_seriesScreen is not { } screen) return;
        var id = partId ?? episode.ContentId;
        if (id == ViewModel.Item?.ContentId && !_seriesSwitchCommitting)
        {
            ++_seriesSelectionRevision;
            _seriesSelectionRead?.Cancel();
            screen.Browsed = false;
            screen.Page = screen.Rail.PageFor(id);
            _seriesRevealKey = id;
            RenderSeriesNavigation();
            return;
        }
        _ = SwitchSeriesDetailAsync(id, EpisodeLinkLibraryPolicy.LibraryFor(episode, screen.Library));
    }

    private async Task SwitchSeriesDetailAsync(string contentId, int? library, Season? season = null)
    {
        if (_seriesScreen is not { } screen || _navigationCts is not { } visit) return;
        ++_seriesSelectionRevision;
        if (_seriesSwitchCommitting)
        {
            _pendingSeriesSelection = (contentId, library, season);
            return;
        }
        _pendingSeriesSelection = null;
        _seriesSelectionRead?.Cancel();
        _seriesSelectionRead?.Dispose();
        using var read = CancellationTokenSource.CreateLinkedTokenSource(visit.Token);
        _seriesSelectionRead = read;
        var api = App.Services.GetRequiredService<CatalogApi>();
        var context = api.CaptureContext();
        bool Current() => !read.IsCancellationRequested && ReferenceEquals(_seriesSelectionRead, read)
            && ReferenceEquals(_seriesScreen, screen) && api.IsCurrentContext(context);
        _seriesTransitionStatus!.Text = AppStrings.Get("web.detail.page.loadingDetails");
        _seriesTransitionStatus.Visibility = Visibility.Visible;
        HeroContentGrid.IsHitTestVisible = false;
        try
        {
            var cache = App.Services.GetRequiredService<ItemDetailPrefetchCache>();
            var preparedProgress = cache.CaptureSettledProgressSaves();
            var item = library == null || cache.SupportsLibraryScope
                ? await cache.GetSnapshotAsync(contentId, library, read.Token)
                : await api.GetItemDetailAsync(contentId, library, read.Token);
            if (!Current() || item.ContentId != contentId || (contentId == screen.Id
                ? item.Type != "series" : item.Type != "episode" || item.SeriesId != screen.Id)) return;
            var fromSeries = ViewModel.Item?.Type == "series";
            StopSeriesNavigationRead(screen);
            _seriesSwitchCommitting = true;
            _retainedSeriesRoute = contentId;
            if (season != null)
            {
                screen.ExplicitSeason = season.SeasonNumber;
                if (screen.Selected?.ContentId != season.ContentId || screen.Failed) SetSeriesRailSeason(screen, season);
            }
            else if (item.Type == "episode")
            {
                screen.ExplicitSeason = item.SeasonNumber;
                if (screen.Selected?.SeasonNumber != item.SeasonNumber)
                {
                    if (screen.Seasons.FirstOrDefault(candidate => candidate.SeasonNumber == item.SeasonNumber) is { } containingSeason)
                        SetSeriesRailSeason(screen, containingSeason);
                    else screen.Loaded = false;
                }
                if (fromSeries) ContentScroll.ChangeView(null, 0, null, disableAnimation: true);
            }
            await LoadDetailRouteAsync(contentId, library, item, preparedProgress: preparedProgress);
            if (IsCurrentDetail(contentId)) SaveSeriesVisit();
        }
        catch (OperationCanceledException) when (!Current()) { }
        catch (Exception ex)
        {
            if (Current())
                App.Services.GetRequiredService<ToastService>().Error(ex, AppStrings.Get("web.detail.page.itemLoadFailed"));
        }
        finally
        {
            FinishSeriesSwitch(read);
        }
    }

    private void FinishSeriesSwitch(CancellationTokenSource read)
    {
        if (!ReferenceEquals(_seriesSelectionRead, read)) return;
        _seriesSelectionRead = null;
        _seriesSwitchCommitting = false;
        _seriesTransitionStatus!.Visibility = Visibility.Collapsed;
        HeroContentGrid.IsHitTestVisible = true;
        if (_pendingSeriesSelection is not { } pending || _navigationCts is not { } visit) return;
        _pendingSeriesSelection = null;
        var screen = _seriesScreen;
        var revision = _seriesSelectionRevision;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (ReferenceEquals(visit, _navigationCts) && ReferenceEquals(screen, _seriesScreen)
                && revision == _seriesSelectionRevision && _seriesSelectionRead == null && !visit.IsCancellationRequested)
                _ = SwitchSeriesDetailAsync(pending.ContentId, pending.Library, pending.Season);
        });
    }

    private void StopSeriesNavigationRead(SeriesScreen screen)
    {
        _seriesNavigationRead?.Cancel();
        _seriesNavigationRead?.Dispose();
        _seriesNavigationRead = null;
        screen.Loading = false;
        if (screen.RefreshQueued) _seriesRefreshTimer?.Stop();
        screen.RefreshQueued = false;
    }

    private void RetireSeriesNavigation(bool clear, bool keepSwitch = false)
    {
        WeakReferenceMessenger.Default.Unregister<SeriesRequestChanged>(this);
        WeakReferenceMessenger.Default.Unregister<MediaSurfaceChanged>(this);
        WeakReferenceMessenger.Default.Unregister<MediaStateInvalidated>(this);
        _seriesNavigationRead?.Cancel();
        _seriesNavigationRead?.Dispose();
        _seriesNavigationRead = null;
        if (!keepSwitch)
        {
            _seriesSelectionRead?.Cancel();
            _seriesSelectionRead = null;
            _seriesSwitchCommitting = false;
            _pendingSeriesSelection = null;
            if (_seriesTransitionStatus != null) _seriesTransitionStatus.Visibility = Visibility.Collapsed;
        }
        _seriesRequestRead?.Cancel();
        _seriesRequestRead?.Dispose();
        _seriesRequestRead = null;
        _seriesPlayLabelRead?.Cancel();
        _seriesPlayLabelRead?.Dispose();
        _seriesPlayLabelRead = null;
        HeroContentGrid.IsHitTestVisible = true;
        _seriesDayTimer?.Stop();
        _seriesRefreshTimer?.Stop();
        if (_seriesEvents != null) _seriesEvents.EventReceived -= OnSeriesEvent;
        _seriesEvents = null;
        if (_seriesScreen is { } screen)
        {
            RetireSeriesSeason();
            screen.Loading = false;
            screen.RequestState = null;
            screen.RefreshQueued = false;
            screen.RefreshPending = false;
        }
        if (!clear) return;
        _seriesScreen = null;
        if (!keepSwitch) _retainedSeriesRoute = null;
        _renderedSeriesBackdrop = null;
        _seriesKeyboardFocusEpisode = null;
        HeroMetadataRow.MinHeight = 0;
        if (_seriesBackToSeries != null) _seriesBackToSeries.Visibility = Visibility.Collapsed;
        if (_originalSeriesScrim != null)
        {
            DetailLeftGradient.Background = _originalSeriesScrim;
            DetailLeftGradient.Visibility = Visibility.Visible;
            _originalSeriesScrim = null;
            DetailBackdropTint.Opacity = .1;
            BackdropImage.Height = double.NaN;
            BackdropImage.VerticalAlignment = VerticalAlignment.Stretch;
            BackdropImage.Margin = new Thickness(0);
            DetailBottomGradient.Height = double.NaN;
            DetailBottomGradient.VerticalAlignment = VerticalAlignment.Stretch;
        }
        _seriesPlayLabelId = _seriesPlayLabelCode = _seriesPlayLabelMode = null;
        if (_seriesNavigationPanel != null) _seriesNavigationPanel.Visibility = Visibility.Collapsed;
        if (_seriesRepeater != null) _seriesRepeater.ItemsSource = null;
    }

    private void QueueSeriesRefresh(bool recoverFailed = false)
    {
        if (_seriesScreen is not { } screen || _navigationCts is not { IsCancellationRequested: false }
            || !screen.Loaded && !screen.Loading && !(recoverFailed && screen.Failed)) return;
        screen.RefreshPending = true;
        if (screen.RefreshQueued || screen.Loading || _seriesSwitchCommitting) return;
        screen.RefreshQueued = true;
        if (_seriesRefreshTimer == null)
        {
            _seriesRefreshTimer = DispatcherQueue.CreateTimer();
            _seriesRefreshTimer.Interval = TimeSpan.FromSeconds(1);
            _seriesRefreshTimer.IsRepeating = false;
            _seriesRefreshTimer.Tick += async (_, _) =>
            {
                if (_seriesScreen is not { } current || _navigationCts is not { IsCancellationRequested: false }) return;
                current.RefreshQueued = current.RefreshPending = false;
                if (ViewModel.Item is { Type: "episode" } episode && episode.SeriesId != current.Id)
                {
                    PrepareSeriesNavigation(episode);
                    UpdateUI();
                }
                await LoadSeriesNavigationAsync(reload: true);
            };
        }
        _seriesRefreshTimer.Start();
    }

    private void OnSeriesWatchedChange(MediaSurfaceChanged change)
    {
        if (change.Kind is not (MediaSurfaceChangeKind.WatchedMarked or MediaSurfaceChangeKind.WatchedCleared)) return;
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => OnSeriesWatchedChange(change));
            return;
        }
        if (_seriesScreen is not { } screen || _navigationCts is not { IsCancellationRequested: false }
            || change.Context is { } context && !App.Services.GetRequiredService<CatalogApi>().IsCurrentContext(context)) return;
        if (change.SeriesId != screen.Id && change.ContentId != screen.Id && change.ContentId != ViewModel.Item?.ContentId
            && change.ContentId != screen.Selected?.ContentId
            && !screen.Rail.ContainsEpisode(change.ContentId)) return;
        // The episode detail has no Seasons collection. Supply its parent to the normal cascade reducer.
        if (screen.Selected is { } season && season.ContentId == change.ContentId
            && ViewModel.Item is { Type: "episode" } item && item.SeriesId == screen.Id)
            ViewModel.ApplyWatchedChange(change, season);
        QueueSeriesRefresh(recoverFailed: true);
    }

    // Watched and progress changes made elsewhere arrive here, already batched. An episode's own view model
    // ignores those of its siblings, and a series' only follows its totals.
    private void OnSeriesStateInvalidated(MediaStateInvalidated change)
    {
        if (!change.RefreshDetails) return; // The immediate copy retires reads; the batched one that follows refreshes.
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => OnSeriesStateInvalidated(change));
            return;
        }
        if (_seriesScreen is not { } screen || !App.Services.GetRequiredService<CatalogApi>().IsCurrentContext(change.Context)) return;
        var played = change.PlaybackStateContentIds ?? change.ContentIds;
        // A batch does not say which item belongs to which series, so a mixed one may refresh once too often, never too rarely.
        var related = played.Count > 0 && (change.SeriesIds.Contains(screen.Id) || played.Contains(screen.Id)
            || screen.Selected != null && played.Contains(screen.Selected.ContentId) || played.Any(screen.Rail.ContainsEpisode));
        // Events can be lost while the connection was down. Rows read since it came back already include them.
        if (related || change.CatchUp && screen.Context != change.Context) QueueSeriesRefresh(recoverFailed: true);
    }

    private void OnSeriesEvent(string channel, string eventName, System.Text.Json.JsonElement data)
    {
        var contentId = DetailMetadataChangeHub.ChangedItemId(channel, eventName, data);
        var request = channel == "notifications" && eventName == "notification.created"
            && data.ValueKind == System.Text.Json.JsonValueKind.Object && data.TryGetProperty("type", out var type)
            && type.ValueKind == System.Text.Json.JsonValueKind.String && type.GetString()?.StartsWith("request.", StringComparison.Ordinal) == true;
        if (contentId == null && !request) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_seriesScreen is not { } screen) return;
            if ((request && screen.Unavailable.Count > 0) || contentId == screen.Id || contentId == screen.Selected?.ContentId
                || contentId != null && screen.Rail.ContainsEpisode(contentId))
                QueueSeriesRefresh(recoverFailed: true);
        });
    }

    private void SaveSeriesVisit()
    {
        if (_seriesRoute == null || _seriesScreen is not { } screen || ViewModel.Item?.ContentId is not { } current
            || !IsCurrentDetail(current) || _seriesRestore != null) return;
        var identity = App.Services.GetRequiredService<SiloApiClient>().CaptureIdentityContext();
        _seriesRoute.SeriesVisit = new SeriesVisitState(identity, screen.Id, current, screen.Library, ViewModel.LibraryId,
            screen.ExplicitSeason, screen.ShowSeason, screen.Page, screen.Offset, ContentScroll.VerticalOffset);
    }

    private void RestoreSeriesVisit(SeriesScreen screen, MediaItemDetail item)
    {
        if (_seriesRestore is not { } prior || prior.SeriesId != screen.Id) return;
        _seriesRestore = null;
        screen.Browsed = true;
        screen.Page = prior.Range;
        screen.Offset = prior.RailOffset;
        RenderSeriesNavigation();
        if (_seriesRestoreScrolled) return;
        var owner = _navigationCts;
        var originalOffset = ContentScroll.VerticalOffset;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!ReferenceEquals(owner, _navigationCts) || !IsCurrentDetail(item.ContentId)
                || Math.Abs(ContentScroll.VerticalOffset - originalOffset) > 1) return;
            ContentScroll.UpdateLayout();
            ContentScroll.ChangeView(null, Math.Min(prior.PageOffset, ContentScroll.ScrollableHeight), null, disableAnimation: true);
        });
    }

}
