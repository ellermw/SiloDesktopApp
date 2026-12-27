using SiloPlayer.Core.Localization;
using Microsoft.Extensions.DependencyInjection;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text.Json;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Collections;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;
using SiloPlayer.Controls;
using SiloPlayer.Helpers;
using SiloPlayer.Messaging;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;

namespace SiloPlayer.Views;

public sealed partial class LibraryPage : Page,
    IRecipient<MediaSurfaceChanged>,
    IRecipient<PlaybackProgressUpdated>
{
    private readonly UICustomizationService _uiCustomizationService;
    private readonly EventChannelClient _eventChannel;
    private readonly AuthService _authService;
    private double? _posterWidthOverride;
    private DispatcherTimer? _posterSizeTimer;
    private bool _settingPosterSize;
    public sealed record NavigationArgs(
        Library Library,
        string? InitialTab = null,
        string? InitialGenre = null,
        FieldFilter? InitialFilter = null);

    /// <summary>An exact-match rule a link opens the library on (a movie's studio, a series' network), limited to a media type like the WebUI's <c>buildFieldFilterHref</c>.</summary>
    public sealed record FieldFilter(string Field, string Value, string? MediaType);

    private QueryFilterEditor? _sharedFilterEditor;

    // B42: Persist last-viewed tab + filters per library across navigations.
    // Web parses this from the URL (?tab=library|collections); we don't have
    // routing yet, so we mirror the page state in a per-library in-memory dict.
    private sealed class LibraryViewState
    {
        public string Tab { get; set; } = "Recommended";
        public string Axis { get; set; } = "books";
        public string Match { get; set; } = "all";
        public List<QueryGroup> QueryGroups { get; set; } = [];
        public string Sort { get; set; } = "title";
        public string Order { get; set; } = "asc";
        public string? MediaType { get; set; }
        public string? Genre { get; set; }
        public List<string> Genres { get; set; } = [];
        public string? ContentRating { get; set; }
        public string? Studio { get; set; }
        public string? Country { get; set; }
        public string? Resolution { get; set; }
        public string? AudioLanguage { get; set; }
        public string? YearMin { get; set; }
        public string? YearMax { get; set; }
        public string? MinimumRating { get; set; }
        public string? OriginalLanguage { get; set; }
        public List<string> OriginalLanguages { get; set; } = [];
        public string? Actor { get; set; }
        public string? Director { get; set; }
        public string? Writer { get; set; }
        public string? Producer { get; set; }
        public string? Author { get; set; }
        public string? Narrator { get; set; }
        public string? Series { get; set; }
        public string? Network { get; set; }
        public string? MatchStatus { get; set; }
        public string? WatchStatus { get; set; }
        public string? AddedInLast { get; set; }
        public string? ReleasedInLast { get; set; }
        public bool FourK { get; set; }
        public bool Hdr { get; set; }
        public bool DolbyVision { get; set; }
    }

    private sealed class FilterOption(string label, string value)
    {
        public string Label { get; } = label;
        public string Value { get; } = value;

        public override string ToString() => Label;
    }

    private sealed record SortOption(string Label, string Value, string DefaultOrder);



    public LibraryViewModel ViewModel { get; }
    // XAML can raise SelectionChanged while InitializeComponent is still
    // constructing the advanced-filter panel. Start suppressed so an early
    // ComboBox event cannot read TextBox fields that have not been created yet.
    private bool _suppressFilterEvents = true;
    private readonly HashSet<string> _selectedGenres = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _selectedOriginalLanguages = new(StringComparer.OrdinalIgnoreCase);
    private bool _recommendedLoaded;
    private bool _recommendationsLoading;
    private CancellationTokenSource? _recommendationsLoadCts;
    private CancellationTokenSource? _recommendationsRefreshCts;
    private IDisposable? _recommendationsRealtimeSubscription;
    private readonly DeferredSurfaceRefreshGate _recommendedRefreshGate = new();
    private readonly ObservableCollection<HomeSectionWithItems> _recommendedSections = [];
    private IReadOnlyList<HomeSection> _recommendedLayoutOrder = [];
    private readonly Dictionary<string, HomeSectionWithItems> _rawRecommendedSections = new(StringComparer.Ordinal);
    private HashSet<string> _recommendedAvoidTypes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SectionRow> _recommendedRows = new(StringComparer.Ordinal);
    private HomeSectionWithItems? _recommendedHeroSection;
    private SectionRow? _recommendedHeroRestRow;
    private bool _collectionsLoaded;
    private bool _libraryCatalogLoaded;
    private int _recommendationsVersion;
    private bool _orderAsc = true;
    private string _currentTab = "Recommended";
    private bool _overlayMode;
    private bool _scrollListenerAttached;
    private DispatcherTimer? _yearDebounceTimer;
    private DispatcherTimer? _advancedFilterDebounceTimer;
    private DispatcherTimer? _audiobookGroupSearchTimer;
    private readonly DispatcherTimer _collectionsResizeTimer;
    private CancellationTokenSource? _audiobookGroupLoadCts;
    private string _currentAudiobookAxis = "books";
    private int _audiobookGroupsOffset;
    private int _audiobookGroupsTotal;
    private bool _audiobookGroupsTotalExact;
    private bool _audiobookGroupsHasMore;
    private bool _isLoadingAudiobookGroups;
    private bool _audiobookGroupsFillQueued;
    private sealed record AudiobookGroupsKey(int LibraryId, string Axis, string Search, string Sort);
    private AudiobookGroupsKey? _audiobookGroupsKey;
    private bool _audiobookGroupsLoadCompleted;
    private double _collectionCardWidth;
    private DispatcherTimer? _visibleRangeDebounceTimer;
    private CancellationTokenSource? _libraryReadAheadCts;
    // Downloads posters around the viewport in its own lane of 4, beside the visible cards' 8.
    private readonly ArtworkPrefetchQueue<LibraryArtworkReadAhead> _artworkReadAhead;
    // Value identity survives new DTO instances and changes with the image, query or profile context.
    private sealed record LibraryArtworkReadAhead(string ContentId, string ImageType, string Url,
        int QueryVersion, SiloPlayer.Core.Api.ApiRequestContext Context);
    private bool _forceVisibleRangeLoad;
    private int _lastRequestedStartIndex = -1;
    private int _lastRequestedEndIndex = -1;
    private int _currentFirstRow;
    private double _libraryVerticalOffset;
    private double? _pendingLibraryOffset;
    private sealed record LibraryOffsetRequest(double Offset, long Visit, Func<bool>? Owner);
    private LibraryOffsetRequest? _pendingLibraryScroll;
    private long _libraryVisit;
    private readonly Dictionary<int, LibraryGridCard> _visibleLibraryCards = [];
    private readonly List<LibraryGridCard> _libraryCardSlots = [];
    private readonly Queue<int> _pendingCardBinds = [];
    private int _lastRenderedStartIndex = -1;
    private int _lastRenderedEndIndex = -1;
    private bool _renderQueued;
    private bool _forceQueuedRender;
    private readonly ArtworkMotionPolicy _artworkMotion;
    private DispatcherTimer? _cardBindTimer;
    private volatile bool _isNavigated;
    private bool _viewModelEventsAttached;
    private bool _messengerRegistered;
    private int? _activeLibraryId;
    // Binding is cheap text and overlay work; bind by time budget, not a fixed
    // handful, so a row entering view is filled in the same frame or the next.
    private const double CardBindBudgetMs = 6;
    private const int MaxRealizedLibraryCards = 40;
    // Cards are made half a screen above and below the view (at least two rows),
    // so a scroll in either direction meets bound cards, not placeholders. The
    // window stays within one 100-item catalog page; wider grids keep one row.
    private const int MinLibraryOverscanRows = 2;
    private const int MaxLibraryOverscanWindowItems = 100;
    private const double LibraryHeaderGlassThreshold = 160;
    private const int MaxVisibleMultiSelectOptions = 80;

    public LibraryPage()
    {
        using var timing = LibraryPerformanceTrace.Measure("library-page-construction");
        ViewModel = App.Services.GetRequiredService<LibraryViewModel>();
        _uiCustomizationService = App.Services.GetRequiredService<UICustomizationService>();
        _eventChannel = App.Services.GetRequiredService<EventChannelClient>();
        _authService = App.Services.GetRequiredService<AuthService>();
        this.InitializeComponent();
        RecommendedPanel.RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
            RecommendedHeroCarousel.SetHostActive(RecommendedPanel.Visibility == Visibility.Visible));
        RecommendedHeroCarousel.SetHostActive(RecommendedPanel.Visibility == Visibility.Visible);
        Loaded += LibraryPage_Loaded;
        Unloaded += LibraryPage_Unloaded;
        SiloPlayer.Services.AppLocalization.Register(this, RefreshLibraryLocalization);
        // Posters load and decode during steady wheel and slow touchpad scrolling;
        // touchpad flicks, flings and fast scrollbar drags wait for the grid to slow.
        _artworkMotion = ArtworkViewport.For(LibraryScroller, ArtworkMotionPolicy.GridDeferSpeed);
        ArtworkViewport.For(CollectionsPanel, ArtworkMotionPolicy.GridDeferSpeed);
        _artworkReadAhead = new(workers: 4, capacity: 500, ReadAheadArtworkAsync);
        // Observe input even when the ScrollViewer or its scrollbar handles it.
        // ViewChanged also reports inertia and extent clamps, not just new intent.
        LibraryScroller.AddHandler(UIElement.PointerWheelChangedEvent,
            new PointerEventHandler(LibraryScroller_PointerWheelChanged), true);
        LibraryScroller.AddHandler(UIElement.PointerPressedEvent,
            new PointerEventHandler(LibraryScroller_PointerPressed), true);
        LibraryScroller.AddHandler(UIElement.KeyDownEvent,
            new KeyEventHandler(LibraryScroller_KeyDown), true);
        LibraryScroller.DirectManipulationStarted += LibraryScroller_DirectManipulationStarted;
        InitializeLibraryLetters();
        CatalogToolbarChoices.Apply(BrowseTypeComboBox, SortComboBox, OrderComboBox);
        var savedWidth = App.Services.GetRequiredService<SettingsService>().Load().LibraryPosterWidth;
        _posterWidthOverride = savedWidth is { } width && double.IsFinite(width) ? Math.Clamp(width, 100, 300) : null;
        ViewModel.GridPosterWidth = _posterWidthOverride;
        _settingPosterSize = true;
        PosterSizeSlider.Value = _posterWidthOverride ?? 180;
        _settingPosterSize = false;
        _posterSizeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        _posterSizeTimer.Tick += (_, _) =>
        {
            _posterSizeTimer.Stop();
            ApplyPosterWidth(PosterSizeSlider.Value);
        };
        NavigationCacheMode = NavigationCacheMode.Required;
        AttachViewModelEvents();
        UpdateVirtualGridMetrics();
        _visibleRangeDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _visibleRangeDebounceTimer.Tick += VisibleRangeDebounceTimer_Tick;
        _cardBindTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _cardBindTimer.Tick += CardBindTimer_Tick;
        _collectionsResizeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _collectionsResizeTimer.Tick += (_, _) =>
        {
            _collectionsResizeTimer.Stop();
            if (_isNavigated && HasCollectionCards && CollectionsPanel.Visibility == Visibility.Visible &&
                Math.Abs(GetCollectionCardWidth() - _collectionCardWidth) > 0.01)
                BuildCollectionCards();
        };

        OrderComboBox.SelectedIndex = 1;
        _suppressFilterEvents = false;

        ViewModel.Genres.CollectionChanged += (_, _) =>
            DispatcherQueue.TryEnqueue(() => UpdateGenreCombo());

        ViewModel.ContentRatings.CollectionChanged += (_, _) =>
            DispatcherQueue.TryEnqueue(() => UpdateContentRatingCombo());

        ViewModel.Studios.CollectionChanged += (_, _) =>
            DispatcherQueue.TryEnqueue(() => UpdateStudioCombo());

        ViewModel.Countries.CollectionChanged += (_, _) =>
            DispatcherQueue.TryEnqueue(() => UpdateCountryCombo());

        ViewModel.Resolutions.CollectionChanged += (_, _) =>
            DispatcherQueue.TryEnqueue(() => UpdateResolutionCombo());

        ViewModel.AudioLanguages.CollectionChanged += (_, _) =>
            DispatcherQueue.TryEnqueue(() => UpdateAudioLangCombo());

        ViewModel.OriginalLanguages.CollectionChanged += (_, _) =>
            DispatcherQueue.TryEnqueue(() => UpdateOriginalLanguageCombo());

        ViewModel.Networks.CollectionChanged += (_, _) =>
            DispatcherQueue.TryEnqueue(() => UpdateNetworkCombo());

        ViewModel.PropertyChanged += (_, args) =>
        {
            // StartNewCatalogQuery clears the count even when the next results arrive before layout runs.
            if (args.PropertyName == nameof(ViewModel.TotalCount) && ViewModel.TotalCount == 0)
            {
                _heldTopItem = null;
                _laidOutGrid = null;
            }
            if (args.PropertyName == nameof(ViewModel.TotalCount) ||
                args.PropertyName == nameof(ViewModel.DisplayTotalCount) ||
                args.PropertyName == nameof(ViewModel.IsExactCountLoading) ||
                args.PropertyName == nameof(ViewModel.ExactCountFailed))
            {
                DispatcherQueue.TryEnqueue(() => UpdateCountDisplay());
            }
            else if (args.PropertyName is nameof(ViewModel.IsLoading) or nameof(ViewModel.ErrorMessage))
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    // The count waits (progress ring) while the first window is read.
                    UpdateCountDisplay();
                    UpdateLibraryFailure();
                    var showSkeletons = _isNavigated && _currentTab == "Library" &&
                        ViewModel.IsLoading && ViewModel.TotalCount == 0 && _currentAudiobookAxis == "books";
                    if (showSkeletons) BuildLibrarySkeletons();
                    LibrarySkeletonScroll.Visibility = showSkeletons ? Visibility.Visible : Visibility.Collapsed;
                    LibraryEmptyText.Visibility = !ViewModel.IsLoading && _libraryCatalogLoaded &&
                        ViewModel.TotalCount == 0 && _currentTab == "Library" && string.IsNullOrWhiteSpace(ViewModel.ErrorMessage)
                        ? Visibility.Visible
                        : Visibility.Collapsed;
                });
            }
        };
    }

    private void Page_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        SizeLibraryFilterSheet();
        // Tailwind breakpoints used by LibraryPage/LibraryHeader in the current
        // WebUI: px-4, sm:px-6, lg:px-10, xl:px-12.
        var width = WebUiViewport.Width(this, e.NewSize.Width);
        var horizontalGutter = width >= 1280 ? 48d : width >= 1024 ? 40d : width >= 640 ? 24d : 16d;
        LibraryUnavailableContent.MinHeight = e.NewSize.Height * 0.6;
        LibraryUnavailableTitle.FontSize = width >= 640 ? 24 : 20;

        HeaderGrid.Margin = new Thickness(horizontalGutter, 0, horizontalGutter, 0);
        HeaderGrid.Height = width >= 1024 ? 81 : width >= 640 ? 77 : 74;
        FilterBar.Margin = new Thickness(horizontalGutter, width >= 640 ? 40 : 32, horizontalGutter, width >= 640 ? 24 : 20);
        ActiveFiltersBar.Margin = new Thickness(horizontalGutter, 0, horizontalGutter, 12);
        LibrarySkeletonScroll.Padding = new Thickness(horizontalGutter, 0, horizontalGutter, 24);
        LibraryViewportHost.Padding = new Thickness(horizontalGutter, 0, horizontalGutter, 24);
        AudiobookGroupsPanel.Padding = new Thickness(horizontalGutter, 0, horizontalGutter, 24);

        var collectionsGutter = width >= 1024 ? 40d : width >= 640 ? 24d : 16d;
        var collectionsVerticalPadding = width >= 640 ? 56d : 40d;
        CollectionsPanel.Padding = new Thickness(
            collectionsGutter,
            collectionsVerticalPadding,
            collectionsGutter,
            collectionsVerticalPadding);
        CollectionsTitle.FontSize = Math.Clamp(width * 0.04, 32, 48);
        CollectionsTitle.LineHeight = CollectionsTitle.FontSize * .95;
        CollectionsSubtitle.FontSize = width >= 640 ? 16 : 14;
        CollectionsBody.Width = Math.Min(1320, Math.Max(0, e.NewSize.Width - collectionsGutter * 2));

        var tallHeroRatio = width >= 1024 ? 0.72 : 0.60;
        RecommendedHeroSkeleton.Height = Math.Clamp(e.NewSize.Height * tallHeroRatio, 420, 760);

        var compact = width < 640;
        UpdateShuffleHeader();
        LibraryEyebrow.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        if (compact)
        {
            Grid.SetColumn(LibraryHeaderActions, 0);
            Grid.SetColumnSpan(LibraryHeaderActions, 2);
            LibraryHeaderActions.HorizontalAlignment = HorizontalAlignment.Center;
        }
        else
        {
            Grid.SetColumn(LibraryHeaderActions, 1);
            Grid.SetColumnSpan(LibraryHeaderActions, 1);
            LibraryHeaderActions.HorizontalAlignment = HorizontalAlignment.Right;
        }
    }

    private bool _catalogVisualDetached;

    private void LibraryPage_Loaded(object sender, RoutedEventArgs e)
    {
        if (_catalogVisualDetached)
        {
            _catalogVisualDetached = false;
            if (_isNavigated)
            {
                _lastRequestedStartIndex = _lastRequestedEndIndex = -1;
                ScheduleVisibleRangeLoad(force: true);
            }
        }
        WakeCatalogContentRefresh();
    }

    private void LibraryPage_Unloaded(object sender, RoutedEventArgs e)
    {
        // WinUI can deliver a queued Unloaded after the cached page reattached.
        // A real visual detachment must still retire work even while navigated.
        if (IsLoaded) return;
        _catalogVisualDetached = true;
        StopCatalogContentRefresh();
        ViewModel.SuspendCatalogLoads();
        ++_libraryVisit;
        _queuedLetterJumpVersion = 0;
        _pendingLibraryLetterCommit = null;
        ClearLibraryLetterFrame();
        if (_pendingLibraryScroll is { } pending) ClearPendingLibraryOffset(pending);
    }
    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _libraryVisit++;
        _isNavigated = true;
        _libraryRoute = e.Parameter;
        _pendingLibraryNavigation = App.Services.GetRequiredService<NavigationService>().IsRefreshingCurrentEntry
            ? NavigationMode.Refresh : e.NavigationMode;
        _artworkMotion.Reset(0, LibraryScroller.VerticalOffset);
        AttachLibraryFlagsEvents();
        _uiCustomizationService.Changed += UICustomization_Changed;
        AttachViewModelEvents();
        RegisterMediaMessages();
        AttachRecommendedRealtimeEvents();
        if (ViewModel.RequiresCatalogConfirmation) HideUnconfirmedCatalogRows();
        else if (RecommendedRowsRequireConfirmation) HideUnconfirmedRecommendedRows();

        // Keep retained layout and artwork binds alive, but don't expose a cached
        // window until the requested ID has been validated for this visit.
        LibraryRoot.Opacity = 0;
        IsEnabled = false;
        if (RequestedLibraryId is { } id && _activeLibraryId == id && _stateIdentity == _stateSettings.CaptureSettingsIdentityContext())
        {
            ArtworkViewport.SetActive(RecommendedPanel, _currentTab == "Recommended");
            UpdateLibraryArtworkActivity();
        }
        _libraryFlagsDirty = true;
        await RefreshLibraryFlagsAsync();
    }

    private async Task ActivateLibraryAsync(Library library, SettingsIdentityContext identity, object? parameter, NavigationMode? mode)
    {
        var visit = ++_stateVisit;
        var language = _stateSettings.LocalizedReads.Generation;
        AttachLibraryStateEvents();
        var navigationArgs = parameter as NavigationArgs;
        var newRequest = mode == NavigationMode.New;
        var isRefresh = mode == NavigationMode.Refresh;
        var historyReturn = mode is NavigationMode.Back or NavigationMode.Forward;
        var differentExplicitEntry = historyReturn && !ReferenceEquals(_stateEntryParameter, parameter) &&
            (navigationArgs?.InitialTab != null || !string.IsNullOrWhiteSpace(navigationArgs?.InitialGenre) || navigationArgs?.InitialFilter != null);

        LibraryUnavailableState.Visibility = Visibility.Collapsed;
        if (_isNavigated)
        {
            var sameLibrary = _activeLibraryId == library.Id && _libraryStateApplied && !LibraryScopeChanged(ViewModel.Library, library) && _stateIdentity == identity && _stateLanguage == language;
            // Reattaching a retained scroll viewer can reset its offset. Restore
            // it before enabling input so a scroll during the refresh wins.
            if (sameLibrary && historyReturn && !differentExplicitEntry &&
                _departedCollectionOffset is { } offset && HasCollectionCards)
            {
                CollectionsPanel.UpdateLayout();
                CollectionsPanel.ChangeView(null, offset, null, true);
            }
            _departedCollectionOffset = null;
            // Controls still contain the previous library until its successor is applied.
            // Do not accept input or persist that provisional view during restoration.
            _libraryStateApplied = sameLibrary;
            IsEnabled = sameLibrary;
            LibraryRoot.Opacity = sameLibrary ? 1 : 0;
            if (_stateLanguage != language) _stateSettings.LibraryPageState.Invalidate();
            if (_stateIdentity != identity) _stateSnapshot = null;
            _stateIdentity = identity;
            _stateLanguage = language;
            if (!sameLibrary)
            {
                RetireLibraryFilters();
                ResetRecommendedContent();
                ResetAudiobookGroups();
                ViewModel.CancelCatalogLoads();
                ClearVirtualCards();
                _currentFirstRow = 0;
                _libraryVerticalOffset = 0;
                QueueLibraryOffset(0);
                _lastRequestedStartIndex = -1;
                _lastRequestedEndIndex = -1;
                _recommendedLoaded = false;
                ResetCollections();
                _libraryCatalogLoaded = false;
            }

            // Departure suspension ends on return, not after server-backed state
            // restoration. Retained current binds must also resume if that work
            // exits early because only the access/request context changed.
            ArtworkViewport.SetActive(RecommendedPanel, _currentTab == "Recommended");
            UpdateLibraryArtworkActivity();

            _activeLibraryId = library.Id;
            HeaderGrid.Visibility = Visibility.Visible;
            LibraryTitle.Text = library.Name;
            LibraryEyebrowName.Text = library.Name.ToUpperInvariant();
            SiloPlayer.Controls.MediaItemCardActions.BindText(RecommendedTab, "Content", element => element.Content = library.Type is "audiobook" or "audiobooks" ? SiloPlayer.Core.Localization.AppStrings.Get("web.library.header.homeTab", fallback: "Home") : SiloPlayer.Core.Localization.AppStrings.Get("web.library.header.recommendedTab", fallback: "Recommended"));
            if (!sameLibrary) _currentAudiobookAxis = "books";
            MediaTypeFilterField.Visibility = string.Equals(library.Type, "mixed", StringComparison.OrdinalIgnoreCase)
                ? Visibility.Visible
                : Visibility.Collapsed;
            ViewModel.Library = library;
            if (sameLibrary)
            {
                RefreshPinnedCollectionTitles();
                SyncCollectionPinStates();
            }
            UpdateShuffleHeader();

            // F7: set window title to the library name
            if (App.MainWindowInstance is MainWindow mw)
                mw.SetDynamicTitle(library.Name);

            // B42: Restore previously-viewed tab + filters for this library if any.
            // Falls back to fresh defaults on first visit.
            var edit = _stateEdit;
            var revision = _stateSettings.LibraryPageState.Revision;
            // The rating-capability read is independent of the page-state
            // document. Start it first so a cold visit waits for one round
            // trip instead of two. It never throws, and its owner-scoped
            // cache gate de-duplicates concurrent callers.
            var prerequisites = LibraryPerformanceTrace.Measure("library-prerequisites");
            var ratingsApi = App.Services.GetRequiredService<CatalogApi>();
            var ratingsContext = ratingsApi.CaptureContext();
            var shownSources = CatalogSortChoices.LoadShownSourcesAsync(ratingsApi);
            var snapshot = sameLibrary && _stateSettings.LibraryPageState.TryGetConfirmed(library.Id, out var confirmed)
                ? confirmed : await RestoreLibraryStateAsync(library.Id, visit, identity);
            if (!IsLibraryStateVisitCurrent(visit, identity, library.Id)) return;
            await shownSources;
            // An access change during the restore retires the early read, so
            // warm the current authority as the serial order used to.
            if (!ratingsApi.IsCurrentContext(ratingsContext))
                await CatalogSortChoices.LoadShownSourcesAsync(ratingsApi);
            prerequisites.Dispose();
            if (!IsLibraryStateVisitCurrent(visit, identity, library.Id)) return;
            while (revision != _stateSettings.LibraryPageState.Revision)
            {
                revision = _stateSettings.LibraryPageState.Revision;
                snapshot = await RestoreLibraryStateAsync(library.Id, visit, identity);
                if (!IsLibraryStateVisitCurrent(visit, identity, library.Id)) return;
            }
            // An own save can confirm a newer document during metadata revalidation
            // without changing the invalidation revision.
            if (_stateSettings.LibraryPageState.TryGetConfirmed(library.Id, out var latestConfirmed)) snapshot = latestConfirmed;
            // A failed read cannot turn this owner's known opt-out into an unknown preference.
            if (snapshot == null && _stateSnapshot is { Remember: false }) snapshot = _stateSnapshot;
            // A newer same-library edit wins over the restore, but must not abandon
            // activation: an interrupted tab still needs its content loaded.
            var edited = sameLibrary && (edit != _stateEdit || HasLibraryFilterDraft);
            var pendingSearch = snapshot is not { Remember: false } && _pendingStateSaves.TryGetValue((identity, library.Id), out var pending)
                ? pending.Search : null;
            var sameTemporaryEntry = _temporaryGenreView && !newRequest && ReferenceEquals(_stateEntryParameter, parameter);
            var retain = sameLibrary && (!_temporaryGenreView || sameTemporaryEntry) && !differentExplicitEntry && (edited || snapshot == null || historyReturn && !snapshot.Value.Remember || snapshot.Value.Remember &&
                (snapshot == _stateSnapshot || snapshot.Value.Search == _retainedSearch || HasUnsavedLibraryState(library.Id, identity)));
            var savedSearch = pendingSearch ?? snapshot?.Search;
            var restoredState = retain ? CaptureLibraryViewState(_currentTab) :
                ParseOwnedLibrarySearch(savedSearch, visit, identity, library.Id);
            // A temporary genre view never replaces its saved outer OR query,
            // so a shell refresh must replay that genre instead of restoring the OR.
            // Otherwise replay only new/different entries or when no view supplies state.
            // An in-place recovery (no navigation mode) must honor the original link,
            // even if the profile already has a different remembered view.
            var replayRoute = mode == null || newRequest || differentExplicitEntry ||
                isRefresh && !string.IsNullOrWhiteSpace(navigationArgs?.InitialGenre) &&
                    restoredState is { Match: "any" } && restoredState.QueryGroups.Count > 0 ||
                !sameLibrary && (restoredState == null || string.IsNullOrWhiteSpace(savedSearch));
            var requestedFilter = replayRoute ? navigationArgs?.InitialFilter : null;
            var requestedTab = replayRoute ? navigationArgs?.InitialTab ?? (requestedFilter != null ? "Library" : null) : null;
            var requestedGenre = replayRoute ? navigationArgs?.InitialGenre : null;
            var state = restoredState ?? (sameLibrary ? CaptureLibraryViewState(_currentTab) : new LibraryViewState());
            if (requestedFilter != null)
            {
                // Like the WebUI's studio and network links, the rule and the media type are the whole query:
                // a mixed library lists only the movie's studio titles, and no saved filter narrows it further.
                state = new LibraryViewState
                {
                    Tab = "Library", Axis = state.Axis, Sort = state.Sort, Order = state.Order, MediaType = requestedFilter.MediaType,
                    QueryGroups = [new() { Rules = [new() { Field = requestedFilter.Field, Op = "is", Value = requestedFilter.Value }] }],
                };
            }
            var temporaryGenreView = !string.IsNullOrWhiteSpace(requestedGenre) && state.Match == "any" && state.QueryGroups.Count > 0;
            _temporaryGenreView = temporaryGenreView || retain && sameTemporaryEntry;
            if (temporaryGenreView)
            {
                // The two-level query contract cannot wrap an OR query in an AND.
                // Browse the genre alone without rewriting or saving that query.
                state = new LibraryViewState { Axis = state.Axis, Sort = state.Sort, Order = state.Order,
                    MediaType = state.MediaType, Match = state.Match };
            }
            _currentAudiobookAxis = library.Type is "audiobook" or "audiobooks" ? state.Axis : "books";
            if (requestedTab is "Recommended" or "Library" or "Collections")
                state.Tab = requestedTab;
            if (!string.IsNullOrWhiteSpace(requestedGenre))
            {
                state.Tab = "Library";
                state.Genre = requestedGenre;
                state.Genres = [requestedGenre];
                foreach (var group in state.QueryGroups) group.Rules.RemoveAll(rule => rule.Field == "genre");
                state.QueryGroups.RemoveAll(group => group.Rules.Count == 0);
                if (state.QueryGroups.Count > 0 || temporaryGenreView)
                    state.QueryGroups.Add(new() { Rules = [new() { Field = "genre", Op = "is", Value = requestedGenre }] });
            }

            if (!retain || !string.IsNullOrWhiteSpace(requestedGenre) || requestedFilter != null)
            {
                _libraryCatalogLoaded = false;
                ViewModel.CancelCatalogLoads();
                ClearVirtualCards();
                _libraryVerticalOffset = 0;
                QueueLibraryOffset(0);
            }
            // This library is already configured when a retained visit accepts
            // input. Reapplying even a captured state would erase debounced drafts.
            if (!edited || requestedTab != null || requestedGenre != null || requestedFilter != null)
                ApplyLibraryViewState(state);
            _stateSnapshot = snapshot;
            _stateEntryParameter = parameter;
            _libraryStateApplied = true;
            _stateAppliedVisit = visit;
            IsEnabled = true;
            LibraryRoot.Opacity = 1;
            // Only newly restored input establishes a baseline; retaining visible
            // input must not mark an unsaved edit as already persisted.
            if (!retain) _retainedSearch = pendingSearch ?? snapshot?.Search;
            FlushLibraryStateSave(); // Retry failed departure saves without blocking retained activation.
            if (newRequest && !temporaryGenreView && (requestedTab != null || requestedGenre != null || requestedFilter != null))
                ScheduleLibraryStateSave(library.Id, CaptureLibraryViewState(_currentTab));
            if (!retain || temporaryGenreView) _retainedSearch = FormatLibrarySearch(CaptureLibraryViewState(_currentTab));

            if (state.Tab == "Recommended")
            {
                if (!_recommendedLoaded)
                    await LoadRecommendationsAsync();
                else
                    QueueRecommendedRefresh();
            }

            if (state.Tab == "Library")
            {
                if (_currentAudiobookAxis != "books")
                {
                    var groupOffset = retain ? AudiobookGroupsPanel.VerticalOffset : 0;
                    var groupEdit = _stateEdit;
                    await LoadAudiobookGroupsAsync(true);
                    if (IsLibraryStateVisitCurrent(visit, identity, library.Id) && groupEdit == _stateEdit && _currentTab == "Library")
                    {
                        AudiobookGroupsPanel.UpdateLayout();
                        AudiobookGroupsPanel.ChangeView(null, groupOffset, null, true);
                    }
                    return;
                }
                await EnsureLibraryCatalogLoadedAsync();
                await FillViewportAsync();
                QueueRenderVirtualGrid(force: true);
            }

            if (state.Tab == "Collections")
                await LoadCollectionsAsync();
        }
    }

    private void ApplyLibraryViewState(LibraryViewState state)
    {
        _applyingLibraryState = true;
        try
        {
            _currentAudiobookAxis = ViewModel.Library!.Type is "audiobook" or "audiobooks" ? state.Axis : "books";
            var retainedQueryScope = ViewModel.CatalogQueryScopeKey();
            _suppressFilterEvents = true;
            UpdateSortOptions(ViewModel.Library!.Type, state.Sort, state.MediaType);
            ConfigureBrowseTypeSelector(ViewModel.Library!.Type, state.MediaType);
            MediaTypeComboBox.SelectedIndex = IndexOfMediaType(state.MediaType);
            GenreComboBox.SelectedIndex = -1;
            ContentRatingComboBox.SelectedIndex = -1;
            StudioComboBox.SelectedIndex = -1;
            CountryComboBox.SelectedIndex = -1;
            ResolutionComboBox.SelectedIndex = -1;
            AudioLangComboBox.SelectedIndex = -1;
            YearMinBox.Text = state.YearMin ?? "";
            YearMaxBox.Text = state.YearMax ?? "";
            DecadeComboBox.SelectedIndex = IndexOfDecade(state.YearMin, state.YearMax);
            MinimumRatingBox.Text = state.MinimumRating ?? "";
            OriginalLanguageComboBox.SelectedIndex = -1;
            _selectedGenres.Clear();
            foreach (var genre in state.Genres.Count > 0 ? state.Genres : [state.Genre ?? ""])
                if (!string.IsNullOrWhiteSpace(genre)) _selectedGenres.Add(genre);
            _selectedOriginalLanguages.Clear();
            foreach (var language in state.OriginalLanguages.Count > 0 ? state.OriginalLanguages : [state.OriginalLanguage ?? ""])
                if (!string.IsNullOrWhiteSpace(language)) _selectedOriginalLanguages.Add(language);
            UpdateMultiSelectLabels();
            ActorBox.Text = state.Actor ?? "";
            DirectorBox.Text = state.Director ?? "";
            WriterBox.Text = state.Writer ?? "";
            ProducerBox.Text = state.Producer ?? "";
            AuthorBox.Text = state.Author ?? "";
            NarratorBox.Text = state.Narrator ?? "";
            SeriesBox.Text = state.Series ?? "";
            NetworkComboBox.SelectedIndex = -1;
            MatchStatusComboBox.SelectedIndex = IndexOfTaggedItem(MatchStatusComboBox, state.MatchStatus);
            WatchStatusComboBox.SelectedIndex = IndexOfTaggedItem(WatchStatusComboBox, state.WatchStatus);
            AddedInLastBox.Text = state.AddedInLast ?? "";
            ReleasedInLastBox.Text = state.ReleasedInLast ?? "";
            FourKToggle.IsChecked = state.FourK;
            HdrToggle.IsChecked = state.Hdr;
            DolbyVisionToggle.IsChecked = state.DolbyVision;
            ConfigureFilterSections(ViewModel.Library!.Type);
            _orderAsc = state.Order != "desc";
            UpdateOrderButton();
            var restoredSort = SortComboBox.SelectedItem is SortOption restoredOption ? restoredOption.Value : "title";
            ViewModel.SelectedSort = restoredSort;
            Controls.PosterCard.CurrentSortKey = restoredSort;
            ViewModel.SelectedOrder = state.Order;
            ViewModel.SelectedType = state.MediaType;
            ViewModel.SelectedGenre = state.Genre;
            ViewModel.SelectedGenres = _selectedGenres.ToList();
            ViewModel.SelectedContentRating = state.ContentRating;
            ViewModel.SelectedStudio = state.Studio;
            ViewModel.SelectedCountry = state.Country;
            ViewModel.SelectedResolution = state.Resolution;
            ViewModel.SelectedAudioLanguage = state.AudioLanguage;
            ViewModel.SelectedYearMin = state.YearMin;
            ViewModel.SelectedYearMax = state.YearMax;
            ViewModel.SelectedMinimumRating = state.MinimumRating;
            ViewModel.SelectedOriginalLanguage = state.OriginalLanguage;
            ViewModel.SelectedOriginalLanguages = _selectedOriginalLanguages.ToList();
            ViewModel.SelectedActor = state.Actor;
            ViewModel.SelectedDirector = state.Director;
            ViewModel.SelectedWriter = state.Writer;
            ViewModel.SelectedProducer = state.Producer;
            ViewModel.SelectedAuthor = state.Author;
            ViewModel.SelectedNarrator = state.Narrator;
            ViewModel.SelectedSeries = state.Series;
            ViewModel.SelectedNetwork = state.Network;
            ViewModel.SelectedMatchStatus = state.MatchStatus;
            ViewModel.SelectedWatchStatus = state.WatchStatus;
            ViewModel.SelectedAddedInLast = state.AddedInLast;
            ViewModel.SelectedReleasedInLast = state.ReleasedInLast;
            ViewModel.SelectedFourK = state.FourK;
            ViewModel.SelectedHdr = state.Hdr;
            ViewModel.SelectedDolbyVision = state.DolbyVision;
            ViewModel.AdvancedGroups.Clear();
            foreach (var saved in state.QueryGroups)
            {
                var restoredGroup = new EditableQueryGroup { Match = saved.Match, AdditionalProperties = saved.AdditionalProperties };
                foreach (var rule in saved.Rules) restoredGroup.Rules.Add(rule);
                ViewModel.AdvancedGroups.Add(restoredGroup);
            }
            if (ViewModel.AdvancedGroups.Count == 0) ViewModel.AdvancedGroups.Add(new());
            ViewModel.UseAdvancedRules = state.QueryGroups.Any(group => group.Rules.Count > 0);
            ViewModel.AdvancedRulesMatch = state.Match;
            if (retainedQueryScope != ViewModel.CatalogQueryScopeKey())
            {
                // Saved state can change on another client while this page is
                // cached. No cursor or card may cross the restored query scope.
                _libraryCatalogLoaded = false;
                ViewModel.CancelCatalogLoads();
                ViewModel.Items.Clear();
                ClearVirtualCards();
            }
            if (ViewModel.UseAdvancedRules) { BuildAdvancedRulesPanel(); GuidedFiltersScroll.Visibility = Visibility.Collapsed; AdvancedFiltersScroll.Visibility = Visibility.Visible; }
            _suppressFilterEvents = false;
            UpdateAudiobookAxisButtons();
            UpdateActiveFilterBadges();

            ShowTab(state.Tab);

        }
        finally { _applyingLibraryState = false; _suppressFilterEvents = false; }
    }

    private void ManageLibraryVisibility_Click(object sender, RoutedEventArgs e)
        => App.Services.GetRequiredService<NavigationService>().Navigate<SettingsPage>("Libraries");

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _departedCollectionOffset = _currentTab == "Collections" && HasCollectionCards
            ? CollectionsPanel.VerticalOffset : null;
        ++_stateVisit;
        DetachLibraryFlagsEvents();
        DetachLibraryStateEvents();
        _shuffleLaunch?.Cancel();
        base.OnNavigatedFrom(e);
        // Accept debounced input and capture edits before canceling their reloads.
        // Their async continuations may not run until after this visit has ended.
        var pendingFilters = _yearDebounceTimer != null || _advancedFilterDebounceTimer != null;
        if (_yearDebounceTimer != null)
        {
            ViewModel.SelectedYearMin = NullIfWhiteSpace(YearMinBox.Text);
            ViewModel.SelectedYearMax = NullIfWhiteSpace(YearMaxBox.Text);
        }
        if (_advancedFilterDebounceTimer != null && !ViewModel.UseAdvancedRules)
            CopyAdvancedFilterInputs();
        CancelPendingFilterEdits();
        if (!ViewModel.UseAdvancedRules || _sharedFilterEditor?.IsValid != false)
            SaveViewState(_currentTab);
        FlushLibraryStateSave();
        if (pendingFilters || ViewModel.IsLoading && ViewModel.WindowStartIndex < 0)
            _libraryCatalogLoaded = false;
        _isNavigated = false;
        StopCatalogContentRefresh();
        if (_pendingLibraryScroll is { } pendingScroll) ClearPendingLibraryOffset(pendingScroll);
        _queuedLetterJumpVersion = 0;
        _pendingLibraryLetterCommit = null;
        ClearLibraryLetterFrame();
        _libraryScrollIsIntermediate = false;
        // Retire read-ahead before Reset releases any deferred warmup continuations.
        _libraryReadAheadCts?.Cancel();
        _libraryReadAheadCts?.Dispose();
        _libraryReadAheadCts = null;
        _artworkReadAhead.Clear();
        ArtworkViewport.SetActive(RecommendedPanel, false);
        foreach (var card in _libraryCardSlots) card.SuspendArtwork();
        _artworkMotion.Reset(0, LibraryScroller.VerticalOffset);
        _uiCustomizationService.Changed -= UICustomization_Changed;
        UnregisterMediaMessages();
        DetachRecommendedRealtimeEvents();
        CancelRecommendedRefresh();
        _visibleRangeDebounceTimer?.Stop();
        _posterSizeTimer?.Stop();
        _cardBindTimer?.Stop();
        _audiobookGroupSearchTimer?.Stop();
        _collectionsResizeTimer.Stop();
        if (ViewModel.IsCollectionsLoading) ResetCollections();
        CancelIncompleteRecommendedContent();
        if (_isLoadingAudiobookGroups) _audiobookGroupsLoadCompleted = false;
        _isLoadingAudiobookGroups = false;
        _audiobookGroupLoadCts?.Cancel();
        _audiobookGroupLoadCts?.Dispose();
        _audiobookGroupLoadCts = null;
        _pendingCardBinds.Clear();
        ViewModel.SuspendCatalogLoads();
        DetachViewModelEvents();
    }

    private void UICustomization_Changed(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isNavigated) return;
            ClearVirtualCards();
            QueueRenderVirtualGrid(force: true);
            if (HasCollectionCards) BuildCollectionCards();
            ResizeAudiobookSeriesCards();
        });
    }

    private void AttachViewModelEvents()
    {
        if (_viewModelEventsAttached) return;
        ViewModel.WindowLoaded += OnLibraryWindowLoaded;
        ViewModel.LetterJumpRequested += OnLibraryLetterJumpRequested;
        ViewModel.PropertyChanged += LibraryLetters_PropertyChanged;
        _viewModelEventsAttached = true;
    }

    private void DetachViewModelEvents()
    {
        if (!_viewModelEventsAttached) return;
        ViewModel.WindowLoaded -= OnLibraryWindowLoaded;
        ViewModel.LetterJumpRequested -= OnLibraryLetterJumpRequested;
        ViewModel.PropertyChanged -= LibraryLetters_PropertyChanged;
        _viewModelEventsAttached = false;
    }

    private void RegisterMediaMessages()
    {
        if (_messengerRegistered) return;
        WeakReferenceMessenger.Default.Register<MediaSurfaceChanged>(this);
        WeakReferenceMessenger.Default.Register<NotInterestedChange>(this, (_, message) => DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isNavigated || !App.Services.GetRequiredService<CatalogApi>().IsCurrentContext(message.Context) || !message.Marked.HasValue) return;
            ViewModel.UpdateCachedItems(message.ItemId, item => MediaItemStateUpdater.SetNotInterested(item, message.Marked.Value));
            QueueRecommendedRefresh();
        }));
        WeakReferenceMessenger.Default.Register<PlaybackProgressUpdated>(this);
        _messengerRegistered = true;
    }

    private void UnregisterMediaMessages()
    {
        if (!_messengerRegistered) return;
        WeakReferenceMessenger.Default.Unregister<MediaSurfaceChanged>(this);
        WeakReferenceMessenger.Default.Unregister<NotInterestedChange>(this);
        WeakReferenceMessenger.Default.Unregister<PlaybackProgressUpdated>(this);
        _messengerRegistered = false;
    }

    private void AttachRecommendedRealtimeEvents()
    {
        if (_recommendationsRealtimeSubscription != null) return;
        _eventChannel.EventReceived += OnRecommendedRealtimeEvent;
        _eventChannel.AccessChanged += OnLibraryAccessChanged;
        _recommendationsRealtimeSubscription = _eventChannel.Subscribe("catalog", "user_state");
    }

    private void DetachRecommendedRealtimeEvents()
    {
        _eventChannel.EventReceived -= OnRecommendedRealtimeEvent;
        _eventChannel.AccessChanged -= OnLibraryAccessChanged;
        _recommendationsRealtimeSubscription?.Dispose();
        _recommendationsRealtimeSubscription = null;
    }

    private void OnRecommendedRealtimeEvent(string channel, string eventName, JsonElement data)
    {
        // The channel owns the JsonDocument. Parse before returning, and carry
        // only values plus request/visit ownership across the UI dispatch.
        var context = _stateSettings.CaptureContext();
        var visit = _libraryVisit;
        if (string.Equals(channel, "catalog", StringComparison.OrdinalIgnoreCase))
        {
            var contentChanged = eventName is "catalog.library.changed" or "library.changed" or "library.item_added" or
                "catalog.item.changed" or "metadata.updated";
            // The server sends a string id; scans of other libraries must not refresh this grid.
            var libraryId = CatalogEventScope.LibraryId(data);
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_isNavigated || visit != _libraryVisit || context != _stateSettings.CaptureContext()) return;
                if (ViewModel.Library is { } library && CatalogEventScope.Refreshes(libraryId, library.Id))
                    QueueRecommendedRefresh(catalogEvent: true);
                if (contentChanged) QueueCatalogContentRefresh(context, libraryId);
            });
            return;
        }

        if (!string.Equals(channel, "user_state", StringComparison.OrdinalIgnoreCase))
            return;

        if (data.ValueKind == JsonValueKind.Object
            && data.TryGetProperty("profile_id", out var profileElement)
            && profileElement.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(profileElement.GetString())
            && !string.IsNullOrWhiteSpace(_authService.SelectedProfileId)
            && !string.Equals(profileElement.GetString(), _authService.SelectedProfileId, StringComparison.Ordinal))
        {
            return;
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isNavigated && visit == _libraryVisit && context == _stateSettings.CaptureContext())
                QueueRecommendedRefresh();
        });
    }

    private static readonly TimeSpan RecommendedRefreshDebounce = TimeSpan.FromMilliseconds(350);
    private bool _recommendedReadStarted;
    private bool _recommendedRefreshAgainCatalog, _recommendedRefreshAgainUser;
    private long? _lastRecommendedCatalogRead;

    private void QueueRecommendedRefresh(bool catalogEvent = false)
    {
        if (!_recommendedLoaded)
            return;

        if (!_recommendedRefreshGate.Request(
                _isNavigated && _currentTab == "Recommended"))
        {
            return;
        }

        // Keep the first deadline. Changes during the actual read need one follow-up.
        if (_recommendationsRefreshCts is not null)
        {
            if (_recommendedReadStarted)
            {
                if (catalogEvent) _recommendedRefreshAgainCatalog = true;
                else _recommendedRefreshAgainUser = true;
            }
            return;
        }

        var owner = new CancellationTokenSource();
        _recommendationsRefreshCts = owner;
        _ = QueueRecommendedRefreshAsync(owner, catalogEvent);
    }

    private async Task QueueRecommendedRefreshAsync(CancellationTokenSource owner, bool catalogEvent)
    {
        try
        {
            var delay = RecommendedRefreshDebounce;
            if (catalogEvent)
            {
                // Batch the first catalog event; pace later batches from the last catalog read's start.
                var remaining = HomeRealtimeRefreshGate.DefaultCatalogWindow;
                if (_lastRecommendedCatalogRead is { } last)
                    remaining -= Stopwatch.GetElapsedTime(last);
                if (remaining > delay) delay = remaining;
            }
            await Task.Delay(delay, owner.Token);
            if (!ReferenceEquals(_recommendationsRefreshCts, owner)
                || owner.IsCancellationRequested
                || !_isNavigated
                || _currentTab != "Recommended")
            {
                return;
            }

            _recommendedReadStarted = true;
            if (catalogEvent) _lastRecommendedCatalogRead = Stopwatch.GetTimestamp();
            var succeeded = await RefreshRecommendationsInPlaceAsync(owner.Token);
            if (ReferenceEquals(_recommendationsRefreshCts, owner))
                _recommendedRefreshGate.Complete(succeeded);
        }
        catch (OperationCanceledException) when (owner.IsCancellationRequested)
        {
            // A newer surface change superseded this debounce window.
        }
        finally
        {
            if (ReferenceEquals(Interlocked.CompareExchange(ref _recommendationsRefreshCts, null, owner), owner))
            {
                // Leaving during the debounce/read must not consume confirmation.
                if (_recommendedCardsAwaitingConfirmation)
                    _recommendedRefreshGate.Complete(false);
                owner.Dispose();
                _recommendedReadStarted = false;
                if (_recommendedRefreshAgainCatalog || _recommendedRefreshAgainUser)
                {
                    // A user change takes precedence when both classes are pending.
                    var followUpCatalog = !_recommendedRefreshAgainUser;
                    _recommendedRefreshAgainCatalog = _recommendedRefreshAgainUser = false;
                    QueueRecommendedRefresh(followUpCatalog);
                }
            }
        }
    }

    private void CancelRecommendedRefresh()
    {
        _recommendedReadStarted = false;
        _recommendedRefreshAgainCatalog = _recommendedRefreshAgainUser = false;
        _lastRecommendedCatalogRead = null;
        var pending = Interlocked.Exchange(ref _recommendationsRefreshCts, null);
        pending?.Cancel();
        pending?.Dispose();
    }

    public void Receive(MediaSurfaceChanged message)
    {
        var context = message.Context ?? _stateSettings.CaptureContext();
        var visit = _libraryVisit;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isNavigated || visit != _libraryVisit || context != _stateSettings.CaptureContext()) return;
            if (message.Kind == MediaSurfaceChangeKind.ItemMetadataRefreshed)
                QueueCatalogContentRefresh(context, libraryId: null);
            if (message.Kind is MediaSurfaceChangeKind.WatchedMarked or MediaSurfaceChangeKind.WatchedCleared or MediaSurfaceChangeKind.PlaybackProgress)
                ViewModel.ProgressReads.Invalidate(message.ContentId);
            var changed = ViewModel.UpdateCachedItems(message.ContentId, item => message.Kind switch
            {
                MediaSurfaceChangeKind.FavoriteAdded => MediaItemStateUpdater.SetFavorite(item, true),
                MediaSurfaceChangeKind.FavoriteRemoved => MediaItemStateUpdater.SetFavorite(item, false),
                MediaSurfaceChangeKind.WatchlistAdded => MediaItemStateUpdater.SetWatchlist(item, true),
                MediaSurfaceChangeKind.WatchlistRemoved => MediaItemStateUpdater.SetWatchlist(item, false),
                MediaSurfaceChangeKind.WatchedMarked => MediaItemStateUpdater.SetWatched(item, true),
                MediaSurfaceChangeKind.WatchedCleared => MediaItemStateUpdater.SetWatched(item, false),
                _ => false,
            });
            if (changed > 0) RefreshVisibleItemState(message.ContentId);
            QueueRecommendedRefresh();
        });
    }

    public void Receive(PlaybackProgressUpdated message)
    {
        var catalog = App.Services.GetRequiredService<CatalogApi>();
        var owner = message.Identity ?? catalog.CaptureIdentityContext();
        var visit = _libraryVisit;
        if (!catalog.IsCurrentIdentityContext(owner)) return;
        DispatcherQueue.TryEnqueue(() => _ = ViewModel.ProgressReads.RunAsync(message.ContentId, async ownsRead =>
        {
            var query = ViewModel.QueryVersion;
            bool Current() => _isNavigated && visit == _libraryVisit && query == ViewModel.QueryVersion &&
                catalog.IsCurrentIdentityContext(owner);
            if (!Current()) return;
            ViewModel.TrackPendingProgressSave(message.Persisted);
            if (message.RefreshServerProgress)
            {
                if (ViewModel.HasCachedItem(message.ContentId))
                {
                    var data = await message.ReadServerProgressAsync(catalog, owner, ViewModel.Library?.Id, () => ownsRead() && Current());
                    if (data != null && ownsRead() && Current() && ViewModel.UpdateCachedItems(message.ContentId,
                        item => MediaItemStateUpdater.ApplyPlaybackProgress(item, data, message.UpdatedAt)) > 0)
                        RefreshVisibleItemState(message.ContentId);
                }
                if (Current()) QueueRecommendedRefresh();
                return;
            }
            var changed = ViewModel.UpdateCachedItems(message.ContentId, item =>
                MediaItemStateUpdater.SetPlaybackProgress(
                    item,
                    message.PositionSeconds,
                    message.DurationSeconds,
                    message.Completed,
                    message.UpdatedAt));
            if (changed > 0) RefreshVisibleItemState(message.ContentId);
            QueueRecommendedRefresh();
        }));
    }

    private void RefreshVisibleItemState(string contentId)
    {
        foreach (var card in _visibleLibraryCards.Values)
        {
            if (string.Equals(card.MediaItem?.ContentId, contentId, StringComparison.OrdinalIgnoreCase))
                card.RefreshState();
        }
    }

    private void UpdateSortOptions(string libraryType, string? selectedSort, string? browseType = null)
    {
        var type = libraryType.Trim().ToLowerInvariant();
        var scope = type switch
        {
            "movie" or "movies" => "movie",
            "series" or "tv" when browseType == "episode" => "episode",
            "series" or "tv" => "series",
            "audiobook" or "audiobooks" => "audiobook",
            "ebook" or "ebooks" => "ebook",
            "manga" => "manga",
            "mixed" => browseType switch
            {
                "movie" or "series" or "episode" or "audiobook" or "ebook" => browseType,
                "manga" => "ebook",
                _ => "all",
            },
            _ => "all",
        };

        var allVideo = scope == "all";
        var options = new List<SortOption>
        {
            new(SiloPlayer.Core.Localization.AppStrings.Get("catalog.sort.title"), "title", "asc"),
            new(SiloPlayer.Core.Localization.AppStrings.Get("catalog.sort.added"), "added_at", "desc"),
            new(SiloPlayer.Core.Localization.AppStrings.Get("catalog.sort.released"), "release_date", "desc"),
            new(SiloPlayer.Core.Localization.AppStrings.Get("catalog.sort.year"), "year", "desc"),
        };

        if (scope is "series" or "episode")
        {
            options.Insert(3, new(SiloPlayer.Core.Localization.AppStrings.Get("web.common.sort.latestEpisodeAirDate"), "last_air_date", "desc"));
            if (scope == "series")
                options.Insert(4, new(SiloPlayer.Core.Localization.AppStrings.Get("web.common.sort.latestEpisodeAdded"), "latest_episode_added", "desc"));
        }

        if (allVideo || scope is "movie" or "series" or "episode")
        {
            options.AddRange(
            [
                new(SiloPlayer.Core.Localization.AppStrings.Get("web.common.sort.contentRating"), "content_rating", "asc"),
                new(SiloPlayer.Core.Localization.AppStrings.Get("web.common.sort.duration"), "runtime", "desc"),
                new(SiloPlayer.Core.Localization.AppStrings.Get("catalog.sort.imdbRating"), "rating_imdb", "desc"),
                new(SiloPlayer.Core.Localization.AppStrings.Get("web.common.sort.tmdbRating"), "rating_tmdb", "desc"),
                new(SiloPlayer.Core.Localization.AppStrings.Get("web.common.sort.rtCriticRating"), "rating_rt_critic", "desc"),
                new(SiloPlayer.Core.Localization.AppStrings.Get("web.common.sort.rtAudienceRating"), "rating_rt_audience", "desc"),
                new(SiloPlayer.Core.Localization.AppStrings.Get("catalog.sort.resolution"), "resolution", "desc"),
                new(SiloPlayer.Core.Localization.AppStrings.Get("web.common.sort.bitrate"), "bitrate", "desc"),
            ]);
        }
        else if (scope is "audiobook" or "ebook")
        {
            options.Add(new(SiloPlayer.Core.Localization.AppStrings.Get("web.common.sort.duration"), "runtime", "desc"));
            options.Add(new(SiloPlayer.Core.Localization.AppStrings.Get("web.common.sort.bitrate"), "bitrate", "desc"));
        }

        options.Add(new(SiloPlayer.Core.Localization.AppStrings.Get("web.common.sort.progress"), "progress", "desc"));
        options.Add(new(scope is "ebook" or "manga" ? SiloPlayer.Core.Localization.AppStrings.Get("web.common.sort.dateRead") : SiloPlayer.Core.Localization.AppStrings.Get("web.common.sort.dateViewed"), "date_viewed", "desc"));
        options.Add(new(scope is "ebook" or "manga" ? SiloPlayer.Core.Localization.AppStrings.Get("web.common.sort.reads") : SiloPlayer.Core.Localization.AppStrings.Get("web.common.sort.plays"), "plays", "desc"));

        if (scope is "audiobook" or "ebook" or "manga")
            options.Add(new(SiloPlayer.Core.Localization.AppStrings.Get("catalog.sort.author"), "author", "asc"));
        if (scope == "audiobook")
            options.Add(new(SiloPlayer.Core.Localization.AppStrings.Get("catalog.sort.narrator"), "narrator", "asc"));
        if (scope is "audiobook" or "ebook")
            options.Add(new(SiloPlayer.Core.Localization.AppStrings.Get("catalog.sort.series"), "series", "asc"));

        var normalized = selectedSort switch
        {
            "sort_title" => "title",
            "recently_added" => "added_at",
            "rating" => "rating_imdb",
            _ => selectedSort,
        };
        var shownRatings = App.Services.GetRequiredService<CatalogApi>().CachedShownRatingSources;
        options.RemoveAll(option => !CatalogRatingSortPolicy.IsAvailable(option.Value, shownRatings)
            || !CatalogRatingSortPolicy.AppliesToScope(option.Value, scope));
        var selected = options.FirstOrDefault(option => option.Value == normalized) ?? options[0];
        SortComboBox.DisplayMemberPath = nameof(SortOption.Label);
        SortComboBox.SelectedValuePath = nameof(SortOption.Value);
        SortComboBox.ItemsSource = options;
        SortComboBox.SelectedItem = selected;
    }

    private static int IndexOfMediaType(string? type) => type switch
    {
        "video" => 1,
        "movie" => 2,
        "series" => 3,
        "episode" => 4,
        "audiobook" => 5,
        "ebook" => 6,
        "manga" => 7,
        _ => 0,
    };

    private static int IndexOfTaggedItem(ComboBox comboBox, string? value)
    {
        for (var index = 0; index < comboBox.Items.Count; index++)
        {
            if (comboBox.Items[index] is ComboBoxItem item &&
                string.Equals(item.Tag as string ?? "", value ?? "", StringComparison.Ordinal))
                return index;
        }
        return 0;
    }

    private static int IndexOfDecade(string? yearMin, string? yearMax)
    {
        if (!int.TryParse(yearMin, out var from) || !int.TryParse(yearMax, out var to) || to != from + 9)
            return 0;
        var index = 1 + (2030 - from) / 10;
        return from is >= 1900 and <= 2030 && from % 10 == 0 ? index : 0;
    }

    private void ConfigureFilterSections(string libraryType)
    {
        var type = libraryType.Trim().ToLowerInvariant();
        var isAudiobook = type is "audiobook" or "audiobooks";
        var isEbook = type is "ebook" or "ebooks" or "manga";
        var isBook = isAudiobook || isEbook;

        VideoRatingFilters.Visibility = isBook ? Visibility.Collapsed : Visibility.Visible;
        VideoPeopleFilters.Visibility = isBook ? Visibility.Collapsed : Visibility.Visible;
        VideoQualityToggles.Visibility = isBook ? Visibility.Collapsed : Visibility.Visible;
        BookMetadataFilters.Visibility = isBook ? Visibility.Visible : Visibility.Collapsed;
        NarratorFilterField.Visibility = isAudiobook ? Visibility.Visible : Visibility.Collapsed;
        SiloPlayer.Controls.MediaItemCardActions.BindText(WatchStatusLabel, "Text", element => element.Text = isEbook ? SiloPlayer.Core.Localization.AppStrings.Get("web.collections.guidedRules.readStatus", fallback: "Read Status") : isAudiobook ? SiloPlayer.Core.Localization.AppStrings.Get("web.collections.guidedRules.listeningStatus", fallback: "Listening Status") : SiloPlayer.Core.Localization.AppStrings.Get("web.collections.guidedRules.watchStatus", fallback: "Watch Status"));

        if (WatchStatusComboBox.Items.Count >= 4)
        {
            SiloPlayer.Controls.MediaItemCardActions.BindText((ComboBoxItem)WatchStatusComboBox.Items[1], "Content", element => element.Content = isEbook ? SiloPlayer.Core.Localization.AppStrings.Get("web.collections.guidedRules.read") : isAudiobook ? SiloPlayer.Core.Localization.AppStrings.Get("web.collections.guidedRules.listened") : SiloPlayer.Core.Localization.AppStrings.Get("web.collections.guidedRules.watched"));
            SiloPlayer.Controls.MediaItemCardActions.BindText((ComboBoxItem)WatchStatusComboBox.Items[3], "Content", element => element.Content = isEbook ? SiloPlayer.Core.Localization.AppStrings.Get("web.collections.guidedRules.unread") : isAudiobook ? SiloPlayer.Core.Localization.AppStrings.Get("web.collections.guidedRules.unlistened") : SiloPlayer.Core.Localization.AppStrings.Get("web.collections.guidedRules.unwatched"));
        }
    }

    private void ConfigureBrowseTypeSelector(string libraryType, string? selectedType)
    {
        var type = libraryType.Trim().ToLowerInvariant();
        var isAudiobook = type is "audiobook" or "audiobooks";
        AudiobookAxisPanel.Visibility = isAudiobook ? Visibility.Visible : Visibility.Collapsed;
        UpdateCatalogToolbarVisibility(!isAudiobook || _currentAudiobookAxis == "books");
        if (isAudiobook) UpdateAudiobookAxisButtons();
        List<FilterOption>? options = null;

        if (type is "series" or "tv")
        {
            options =
            [
                new(SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.mediaType.series"), "series"),
                new(SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.mediaType.episodes"), "episode"),
            ];
            selectedType ??= "series";
        }
        else if (type == "mixed")
        {
            options =
            [
                new(SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.mediaType.allMedia"), ""),
                new(SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.mediaType.moviesAndSeries"), "video"),
                new(SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.mediaType.movies"), "movie"),
                new(SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.mediaType.series"), "series"),
                new(SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.mediaType.episodes"), "episode"),
                new(SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.mediaType.audiobooks"), "audiobook"),
                new(SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.mediaType.ebooks"), "ebook"),
                new(SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.mediaType.manga"), "manga"),
            ];
        }

        BrowseTypePanel.Visibility = options == null ? Visibility.Collapsed : Visibility.Visible;
        BrowseTypeComboBox.ItemsSource = options;
        if (options != null)
        {
            BrowseTypeComboBox.DisplayMemberPath = nameof(FilterOption.Label);
            BrowseTypeComboBox.SelectedValuePath = nameof(FilterOption.Value);
            BrowseTypeComboBox.SelectedItem = options.FirstOrDefault(option => option.Value == selectedType) ?? options[0];
        }

        var hasToolbarType = options != null;
        Grid.SetColumn(SortComboBox, hasToolbarType ? 1 : 0);
        Grid.SetColumn(OrderComboBox, hasToolbarType ? 2 : 1);
        Grid.SetColumn(OpenFiltersButton, hasToolbarType ? 3 : 2);
        // The count sits right after Filters. Without a type picker that is the Auto
        // column 3; with one it is the star column 4, which the poster-size button
        // also uses, so the text keeps clear of it with a right margin.
        Grid.SetColumn(ResultCountText, hasToolbarType ? 4 : 3);
        Grid.SetColumn(ResultCountProgress, hasToolbarType ? 4 : 3);
        ResultCountText.Margin = hasToolbarType ? new Thickness(0, 0, 48, 0) : new Thickness(0);
    }

    /// <summary>B42: Persist current page state for this library.</summary>
    private void SaveViewState(string tab)
    {
        if (ViewModel.Library == null) return;
        var state = CaptureLibraryViewState(tab);
        ScheduleLibraryStateSave(ViewModel.Library.Id, state);
    }

    private LibraryViewState CaptureLibraryViewState(string tab)
        => new LibraryViewState
        {
            Tab = tab,
            Axis = _currentAudiobookAxis,
            Match = ViewModel.UseAdvancedRules ? ViewModel.AdvancedRulesMatch : "all",
            QueryGroups = ViewModel.UseAdvancedRules ? ViewModel.AdvancedGroups.Select(group => new QueryGroup { Match = group.Match, AdditionalProperties = group.AdditionalProperties, Rules = group.Rules.ToList() }).ToList() : [],
            Sort = ViewModel.SelectedSort ?? "title",
            Order = ViewModel.SelectedOrder ?? "asc",
            MediaType = ViewModel.SelectedType,
            Genre = ViewModel.SelectedGenre,
            Genres = _selectedGenres.ToList(),
            ContentRating = ViewModel.SelectedContentRating,
            Studio = ViewModel.SelectedStudio,
            Country = ViewModel.SelectedCountry,
            Resolution = ViewModel.SelectedResolution,
            AudioLanguage = ViewModel.SelectedAudioLanguage,
            YearMin = ViewModel.SelectedYearMin,
            YearMax = ViewModel.SelectedYearMax,
            MinimumRating = ViewModel.SelectedMinimumRating,
            OriginalLanguage = ViewModel.SelectedOriginalLanguage,
            OriginalLanguages = _selectedOriginalLanguages.ToList(),
            Actor = ViewModel.SelectedActor,
            Director = ViewModel.SelectedDirector,
            Writer = ViewModel.SelectedWriter,
            Producer = ViewModel.SelectedProducer,
            Author = ViewModel.SelectedAuthor,
            Narrator = ViewModel.SelectedNarrator,
            Series = ViewModel.SelectedSeries,
            Network = ViewModel.SelectedNetwork,
            MatchStatus = ViewModel.SelectedMatchStatus,
            WatchStatus = ViewModel.SelectedWatchStatus,
            AddedInLast = ViewModel.SelectedAddedInLast,
            ReleasedInLast = ViewModel.SelectedReleasedInLast,
            FourK = ViewModel.SelectedFourK,
            Hdr = ViewModel.SelectedHdr,
            DolbyVision = ViewModel.SelectedDolbyVision,
        };

    private void ShowTab(string tag)
    {
        // Update tab button styles
        var tabs = new[] { RecommendedTab, LibraryTab, CollectionsTab };
        foreach (var tab in tabs)
        {
            tab.Style = (Style)Resources["PillTabButtonStyle"];
        }

        Button activeTab = tag switch
        {
            "Library" => LibraryTab,
            "Collections" => CollectionsTab,
            _ => RecommendedTab
        };
        activeTab.Style = (Style)Resources["PillTabButtonActiveStyle"];

        // Preserve a completed recommendation surface so returning to the tab
        // is instant. Only incomplete work is canceled when leaving it.
        if (tag != "Recommended")
            CancelIncompleteRecommendedContent();

        FilterBar.Visibility = tag == "Library" ? Visibility.Visible : Visibility.Collapsed;
        LibraryContentArea.Visibility = tag == "Library" && _currentAudiobookAxis == "books" ? Visibility.Visible : Visibility.Collapsed;
        UpdateLibraryArtworkActivity();
        AudiobookGroupsPanel.Visibility = tag == "Library" && _currentAudiobookAxis != "books" ? Visibility.Visible : Visibility.Collapsed;
        RecommendedPanel.Visibility = tag == "Recommended" && !_recommendedCardsAwaitingConfirmation
            ? Visibility.Visible : Visibility.Collapsed;
        ArtworkViewport.SetActive(RecommendedPanel, _isNavigated && tag == "Recommended");
        CollectionsPanel.Visibility = tag == "Collections" ? Visibility.Visible : Visibility.Collapsed;
        if (tag == "Collections") QueueCollectionResize();

        _currentTab = tag;
        if (tag is "Collections" or "Recommended") SyncCollectionPinStates();
        if (_isNavigated && !_applyingLibraryState && tag == "Library" && _currentAudiobookAxis == "series")
            ResumeAudiobookSeriesCovers();
        UpdateLibraryLetters();
        WakeCatalogContentRefresh();
        // B42: Persist tab selection so a return to this library lands on the same tab.
        SaveViewState(tag);

        // Overlay mode: when Recommended tab is active and hero is showing,
        // make header transparent to overlay the hero banner.
        UpdateHeaderOverlayMode(tag == "Recommended" && RecommendedHeroCarousel.Visibility == Visibility.Visible);
    }

    /// <summary>
    /// Keeps the virtualized library grid backed by data for the visible
    /// viewport after first load and filter changes.
    /// </summary>
    private async Task FillViewportAsync()
    {
        if (!_isNavigated || ViewModel.Library == null || LibraryContentArea == null)
            return;

        UpdateVirtualGridMetrics();
        RenderVirtualGrid();
        _lastRequestedStartIndex = -1;
        _lastRequestedEndIndex = -1;
        await EnsureVisibleRangeLoadedAsync(force: true);
    }

    // The sort/order/Filters toolbar is the visible one (not audiobook series,
    // author or narrator groups). Set by UpdateCatalogToolbarVisibility.
    private bool _catalogToolbarShown;

    /// <summary>
    /// The browse item count beside the Filters button (official #4316): the exact
    /// total the browse reported, named for what the library holds, with a small
    /// progress ring while it is read and nothing when it is unknown, empty or the
    /// read failed. It never shows the pager's estimated extent as a count and
    /// issues no read of its own: the view model's exact-count read feeds it.
    /// </summary>
    private void UpdateCountDisplay()
    {
        var mode = LibraryResultCount.Mode(
            _catalogToolbarShown, ViewModel.DisplayTotalCount, ViewModel.IsExactCountLoading,
            ViewModel.IsLoading, ViewModel.ExactCountFailed);
        if (mode == LibraryResultCountMode.Label)
        {
            var libraryType = ViewModel.Library?.Type;
            var browseType = ViewModel.SelectedType;
            var count = ViewModel.DisplayTotalCount;
            SiloPlayer.Controls.MediaItemCardActions.BindText(ResultCountText, "Text", element => element.Text = LibraryResultCount.Label(libraryType, browseType, browseType, count));
        }
        ResultCountText.Visibility = mode == LibraryResultCountMode.Label ? Visibility.Visible : Visibility.Collapsed;
        ResultCountProgress.IsActive = mode == LibraryResultCountMode.Loading;
        ResultCountProgress.Visibility = mode == LibraryResultCountMode.Loading ? Visibility.Visible : Visibility.Collapsed;
    }

    private static List<FilterOption> BuildFilterOptions(IEnumerable<string> values, string allLabel)
    {
        var options = new List<FilterOption> { new(allLabel, "") };
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
                options.Add(new FilterOption(value, value));
        }

        return options;
    }

    private void UpdateFilterCombo(
        ComboBox comboBox,
        IEnumerable<string> values,
        string allLabel,
        string? selectedValue,
        string breadcrumbName)
    {
        using var timing = LibraryPerformanceTrace.Measure("library-filter-controls", 16);
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var options = BuildFilterOptions(values, allLabel);
        App.SetPerfBreadcrumb($"Library filters {breadcrumbName} start count={options.Count}");

        _suppressFilterEvents = true;
        comboBox.DisplayMemberPath = nameof(FilterOption.Label);
        comboBox.SelectedValuePath = nameof(FilterOption.Value);
        comboBox.ItemsSource = options;
        comboBox.SelectedItem = options.FirstOrDefault(option => option.Value == selectedValue) ?? options[0];
        _suppressFilterEvents = false;

        App.SetPerfBreadcrumb($"Library filters {breadcrumbName} end count={options.Count} elapsed_ms={stopwatch.ElapsedMilliseconds}");
    }

    private static string? SelectedFilterValue(ComboBox comboBox)
    {
        return comboBox.SelectedItem switch
        {
            FilterOption option => string.IsNullOrEmpty(option.Value) ? null : option.Value,
            ComboBoxItem item when item.Tag is string tag => string.IsNullOrEmpty(tag) ? null : tag,
            _ => null
        };
    }

    private void UpdateGenreCombo()
    {
        UpdateMultiSelectLabels();
    }

    private void UpdateMultiSelectLabels()
    {
        GenreMultiSelectText.Text = _selectedGenres.Count == 0
            ? SiloPlayer.Core.Localization.AppStrings.Get("web.collections.guidedRules.selectGenres")
            : string.Join(", ", _selectedGenres.OrderBy(value => value, StringComparer.OrdinalIgnoreCase));
        OriginalLanguageMultiSelectText.Text = _selectedOriginalLanguages.Count == 0
            ? SiloPlayer.Core.Localization.AppStrings.Get("web.collections.guidedRules.selectLanguages")
            : string.Join(", ", _selectedOriginalLanguages.OrderBy(value => value, StringComparer.OrdinalIgnoreCase));
    }

    private void GenreMultiSelect_Click(object sender, RoutedEventArgs e)
    {
        ShowMultiSelectFlyout(
            GenreMultiSelectButton,
            ViewModel.Genres,
            _selectedGenres,
            ApplyGuidedMultiSelectFiltersAsync);
    }

    private void OriginalLanguageMultiSelect_Click(object sender, RoutedEventArgs e)
    {
        ShowMultiSelectFlyout(
            OriginalLanguageMultiSelectButton,
            ViewModel.OriginalLanguages,
            _selectedOriginalLanguages,
            ApplyGuidedMultiSelectFiltersAsync);
    }

    private void ShowMultiSelectFlyout(
        Button anchor,
        IEnumerable<string> values,
        HashSet<string> selected,
        Func<Task> applyAsync)
    {
        var allOptions = values
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var flyout = new Flyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        var root = new StackPanel { Width = 340, Spacing = 10, Padding = new Thickness(12) };
        var searchBox = new TextBox
        {
            PlaceholderText = "Filter options...",
        };
        var statusText = new TextBlock
        {
            FontSize = 12,
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TertiaryTextBrush"],
            TextWrapping = TextWrapping.Wrap,
        };
        var optionsHost = new StackPanel { Spacing = 2 };
        var optionsScroll = new ScrollViewer
        {
            MaxHeight = 360,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = optionsHost,
        };
        ScrollbarGutter.Reserve(optionsScroll); // facet checkboxes and counts stay clear of the scrollbar while it scrolls
        var footer = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(),
                new ColumnDefinition { Width = GridLength.Auto },
            },
            ColumnSpacing = 8,
        };
        var clearButton = SiloPlayer.Controls.MediaItemCardActions.Localize(new Button
        {
            Content = "Clear",
            Style = (Style)Application.Current.Resources["GhostButtonStyle"],
            HorizontalAlignment = HorizontalAlignment.Left,
        }, content: "web.catalog.page.clearSelection");
        var doneButton = SiloPlayer.Controls.MediaItemCardActions.Localize(new Button
        {
            Content = "Done",
            Style = (Style)Application.Current.Resources["AccentButtonStyle"],
            HorizontalAlignment = HorizontalAlignment.Right,
        }, content: "common.done");
        Grid.SetColumn(doneButton, 1);
        footer.Children.Add(clearButton);
        footer.Children.Add(doneButton);

        root.Children.Add(searchBox);
        root.Children.Add(statusText);
        root.Children.Add(optionsScroll);
        root.Children.Add(footer);
        flyout.Content = root;

        async Task ToggleValueAsync(string value, bool isChecked)
        {
            if (isChecked) selected.Add(value);
            else selected.Remove(value);
            UpdateMultiSelectLabels();
            await applyAsync();
        }

        void RenderOptions()
        {
            optionsHost.Children.Clear();
            var query = searchBox.Text.Trim();
            var matches = string.IsNullOrWhiteSpace(query)
                ? allOptions
                : allOptions
                    .Where(value => value.Contains(query, StringComparison.OrdinalIgnoreCase))
                    .ToList();

            var visible = matches.Take(MaxVisibleMultiSelectOptions).ToList();
            SiloPlayer.Controls.MediaItemCardActions.BindText(statusText, "Text", element => element.Text = matches.Count == 0
                ? "No matching options."
                : matches.Count > MaxVisibleMultiSelectOptions
                    ? ((FormattableString)$"Showing {MaxVisibleMultiSelectOptions:N0} of {matches.Count:N0}. Type to narrow the list.").ToString(SiloPlayer.Core.Localization.AppStrings.FormatCulture)
                    : ((FormattableString)$"{matches.Count:N0} option{(matches.Count == 1 ? "" : "s")}").ToString(SiloPlayer.Core.Localization.AppStrings.FormatCulture));

            foreach (var value in visible)
            {
                var checkBox = new CheckBox
                {
                    Content = value,
                    IsChecked = selected.Contains(value),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    MinHeight = 32,
                };
                checkBox.Checked += async (_, _) => await ToggleValueAsync(value, true);
                checkBox.Unchecked += async (_, _) => await ToggleValueAsync(value, false);
                optionsHost.Children.Add(checkBox);
            }
        }

        searchBox.TextChanged += (_, _) => RenderOptions();
        clearButton.Click += async (_, _) =>
        {
            if (selected.Count == 0) return;
            selected.Clear();
            UpdateMultiSelectLabels();
            RenderOptions();
            await applyAsync();
        };
        doneButton.Click += (_, _) => flyout.Hide();
        flyout.Opened += (_, _) =>
        {
            RenderOptions();
            searchBox.Focus(FocusState.Programmatic);
        };

        flyout.ShowAt(anchor);
    }

    private async Task ApplyGuidedMultiSelectFiltersAsync()
    {
        MarkLibraryStateEdited();
        ViewModel.SelectedGenres = _selectedGenres.ToList();
        ViewModel.SelectedGenre = _selectedGenres.FirstOrDefault();
        ViewModel.SelectedOriginalLanguages = _selectedOriginalLanguages.ToList();
        ViewModel.SelectedOriginalLanguage = _selectedOriginalLanguages.FirstOrDefault();
        UpdateMultiSelectLabels();
        await ViewModel.ApplyFilterCommand.ExecuteAsync(null);
        await FillViewportAsync();
        UpdateActiveFilterBadges();
        SaveViewState(_currentTab);
    }

    private void UpdateContentRatingCombo()
    {
        UpdateFilterCombo(ContentRatingComboBox, ViewModel.ContentRatings, "All Ratings", ViewModel.SelectedContentRating, "ratings");
    }

    private void UpdateOrderButton()
    {
        OrderComboBox.SelectedIndex = _orderAsc ? 1 : 0;
    }

    private async void SortComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        MarkLibraryStateEdited();
        if (_suppressFilterEvents) return;
        if (SortComboBox.SelectedItem is SortOption option)
        {
            ViewModel.SelectedSort = option.Value;
            _orderAsc = option.DefaultOrder == "asc";
            _suppressFilterEvents = true;
            UpdateOrderButton();
            _suppressFilterEvents = false;
            ViewModel.SelectedOrder = option.DefaultOrder;
            // Keep non-library PosterCards in sync with the current sort meta.
            // The virtualized Library tab passes ViewModel.SelectedSort directly.
            Controls.PosterCard.CurrentSortKey = option.Value;
            await ViewModel.ApplyFilterCommand.ExecuteAsync(null);
            await FillViewportAsync();
            SaveViewState(_currentTab); // B42
        }
    }

    private async void OrderComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        MarkLibraryStateEdited();
        if (_suppressFilterEvents || OrderComboBox.SelectedItem is not ComboBoxItem item || item.Tag is not string order)
            return;

        _orderAsc = order == "asc";
        ViewModel.SelectedOrder = order;
        await ViewModel.ApplyFilterCommand.ExecuteAsync(null);
        await FillViewportAsync();
        SaveViewState(_currentTab); // B42
    }

    private async void OpenFilters_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Library == null) return;
        if (!ViewModel.UseAdvancedRules)
        {
            ViewModel.SeedAdvancedRulesFromGuided();
            ViewModel.UseAdvancedRules = true;
        }
        BuildAdvancedRulesPanel();
        GuidedFiltersScroll.Visibility = Visibility.Collapsed;
        AdvancedFiltersScroll.Visibility = Visibility.Visible;
        FiltersSheet.IsOpen = true;
        var editor = _sharedFilterEditor;
        var library = ViewModel.Library;
        var catalog = App.Services.GetRequiredService<CatalogApi>();
        var context = catalog.CaptureContext();
        await ViewModel.EnsureFiltersLoadedAsync();
        if (IsLoaded && FiltersSheet.IsOpen && ReferenceEquals(editor, _sharedFilterEditor) &&
            ReferenceEquals(library, ViewModel.Library) && context == catalog.CaptureContext())
            editor?.UpdateOptions(LibraryFilterOptions());
    }

    private void CloseFilters_Click(object sender, RoutedEventArgs e)
    {
        FiltersSheet.IsOpen = false;
    }

    private void CancelPendingFilterEdits()
    {
        _yearDebounceTimer?.Stop(); _yearDebounceTimer = null;
        _advancedFilterDebounceTimer?.Stop(); _advancedFilterDebounceTimer = null;
        foreach (var owner in _facetOwners.Values) owner.Cancel();
        _facetOwners.Clear();
    }

    private void RetireLibraryFilters()
    {
        _sharedFilterEditor = null;
        FiltersSheet.IsOpen = false;
        CancelPendingFilterEdits();
        AdvancedRulesHost.Children.Clear();
        FilterBadgesPanel.Children.Clear();
        ActiveFiltersBar.Visibility = FilterCountBadge.Visibility = Visibility.Collapsed;
    }

    private void GuidedFilterMode_Click(object sender, RoutedEventArgs e)
    {
        OpenFilters_Click(sender, e);
    }

    private void AdvancedFilterMode_Click(object sender, RoutedEventArgs e)
    {
        OpenFilters_Click(sender, e);
    }

    private QueryDefinition BuildLibraryRuleDraft() => new()
    {
        Match = ViewModel.AdvancedRulesMatch,
        Sort = new() { Field = ViewModel.SelectedSort ?? "title", Order = ViewModel.SelectedOrder ?? "asc" },
        MediaScope = ViewModel.SelectedType ?? ViewModel.Library?.Type,
        Groups = ViewModel.AdvancedGroups.Select(group => new QueryGroup
        {
            Match = group.Match, AdditionalProperties = group.AdditionalProperties, Rules = group.Rules.ToList()
        }).ToList()
    };

    private CatalogFiltersResponse LibraryFilterOptions() => new()
    {
        Genres = ViewModel.Genres.Where(value => !string.IsNullOrWhiteSpace(value)).ToList(),
        Studios = ViewModel.Studios.Where(value => !string.IsNullOrWhiteSpace(value)).ToList(),
        Countries = ViewModel.Countries.Where(value => !string.IsNullOrWhiteSpace(value)).ToList(),
        Networks = ViewModel.Networks.Where(value => !string.IsNullOrWhiteSpace(value)).ToList(),
        ContentRatings = ViewModel.ContentRatings.Where(value => !string.IsNullOrWhiteSpace(value)).ToList(),
        OriginalLanguages = ViewModel.OriginalLanguages.Where(value => !string.IsNullOrWhiteSpace(value)).ToList(),
        AudioLanguages = ViewModel.AudioLanguages.Where(value => !string.IsNullOrWhiteSpace(value)).ToList()
    };

    private void BuildAdvancedRulesPanel()
    {
        AdvancedRulesHost.Children.Clear();
        var query = BuildLibraryRuleDraft();
        var editor = _sharedFilterEditor = new QueryFilterEditor();
        _sharedFilterEditor.ConfigureSort();
        _sharedFilterEditor.Load(query, query.MediaScope, ViewModel.Library?.Id, LibraryFilterOptions());
        FiltersSheet.ConfigureFilterHeader(_sharedFilterEditor.DetachModeSelector(), "Refine your catalog results", "web.catalog.filters.subtitle");
        SizeLibraryFilterSheet();
        _sharedFilterEditor.SortChanged += () =>
        {
            if (!ReferenceEquals(editor, _sharedFilterEditor)) return;
            MarkLibraryStateEdited();
            if (query.Sort is not {} sort) return;
            ViewModel.SelectedSort = sort.Field; ViewModel.SelectedOrder = sort.Order;
            _suppressFilterEvents = true;
            try
            {
                if (SortComboBox.ItemsSource is IEnumerable<SortOption> sorts) SortComboBox.SelectedItem = sorts.FirstOrDefault(option => option.Value == sort.Field);
                _orderAsc = sort.Order == "asc"; UpdateOrderButton();
            }
            finally { _suppressFilterEvents = false; }
        };
        _sharedFilterEditor.Changed += () =>
        {
            if (!ReferenceEquals(editor, _sharedFilterEditor)) return;
            StoreLibraryRuleDraft(query);
            var populated = QueryEditing.Clone(query); populated.Groups = QueryEditing.PopulatedGroups(query);
            GuidedFilterModeButton.IsEnabled = GuidedQuerySupport.CanEdit(populated, query.MediaScope);
            QueueAdvancedRuleApply();
        };
        AdvancedRulesHost.Children.Add(_sharedFilterEditor);
        var guided = QueryEditing.Clone(query); guided.Groups = QueryEditing.PopulatedGroups(query);
        GuidedFilterModeButton.IsEnabled = GuidedQuerySupport.CanEdit(guided, query.MediaScope);
    }

    private void StoreLibraryRuleDraft(QueryDefinition query)
    {
        MarkLibraryStateEdited();
        ViewModel.AdvancedRulesMatch = query.Match; ViewModel.AdvancedGroups.Clear();
        foreach (var group in query.Groups)
        {
            var editable = new EditableQueryGroup { Match = group.Match, AdditionalProperties = group.AdditionalProperties };
            foreach (var rule in group.Rules) editable.Rules.Add(rule);
            ViewModel.AdvancedGroups.Add(editable);
        }
    }

    private void SizeLibraryFilterSheet()
    {
        if (ActualWidth <= 0) return;
        var viewportWidth = WebUiViewport.Width(this, ActualWidth);
        FiltersSheet.PreferredWidth = Math.Min(ActualWidth,
            Math.Min(viewportWidth * .75, viewportWidth >= 640 ? 448 : double.PositiveInfinity));
    }

    private void RefreshSharedLibraryScope()
    {
        if (!ViewModel.UseAdvancedRules) return;
        var query = BuildLibraryRuleDraft(); QueryEditing.SetMediaScope(query, query.MediaScope);
        StoreLibraryRuleDraft(query); BuildAdvancedRulesPanel();
    }
    private void AddAdvancedGroup_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.AdvancedGroups.Add(LibraryViewModel.CreateEmptyAdvancedGroup());
        BuildAdvancedRulesPanel();
    }

    private async void AdvancedMatch_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        MarkLibraryStateEdited();
        if (_suppressFilterEvents || AdvancedMatchComboBox.SelectedItem is not ComboBoxItem { Tag: string match }) return;
        ViewModel.AdvancedRulesMatch = match == "any" ? "any" : "all";
        await ApplyAdvancedRulesAsync();
    }

    private void QueueAdvancedRuleApply()
    {
        if (!ViewModel.UseAdvancedRules) return;
        _advancedFilterDebounceTimer?.Stop();
        _advancedFilterDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _advancedFilterDebounceTimer.Tick += async (sender, _) =>
        {
            if (!ReferenceEquals(sender, _advancedFilterDebounceTimer)) return;
            _advancedFilterDebounceTimer?.Stop();
            _advancedFilterDebounceTimer = null;
            await ApplyAdvancedRulesAsync();
        };
        _advancedFilterDebounceTimer.Start();
    }

    private async Task ApplyAdvancedRulesAsync()
    {
        if (ViewModel.Library == null || _sharedFilterEditor?.IsValid == false) return;
        await ApplyPendingFiltersAsync();
    }

    private async Task ApplyPendingFiltersAsync()
    {
        var visit = _stateVisit;
        await ViewModel.ApplyFilterCommand.ExecuteAsync(null);
        if (visit != _stateVisit) return;
        await FillViewportAsync();
        if (visit != _stateVisit) return;
        UpdateActiveFilterBadges();
        SaveViewState(_currentTab);
    }

    private async void MediaTypeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        MarkLibraryStateEdited();
        if (_suppressFilterEvents) return;
        if (MediaTypeComboBox.SelectedItem is ComboBoxItem item && item.Tag is string type)
        {
            ViewModel.SelectedType = string.IsNullOrEmpty(type) ? null : type;
            RefreshSharedLibraryScope();
            _suppressFilterEvents = true;
            if (BrowseTypeComboBox.ItemsSource is IEnumerable<FilterOption> browseOptions)
                BrowseTypeComboBox.SelectedItem = browseOptions.FirstOrDefault(option => option.Value == type)
                    ?? browseOptions.FirstOrDefault();
            if (ViewModel.Library is { } library)
            {
                UpdateSortOptions(library.Type, ViewModel.SelectedSort, type);
                if (SortComboBox.SelectedItem is SortOption sort)
                {
                    ViewModel.SelectedSort = sort.Value;
                    ViewModel.SelectedOrder = sort.DefaultOrder;
                    _orderAsc = sort.DefaultOrder == "asc";
                    UpdateOrderButton();
                }
            }
            _suppressFilterEvents = false;
            await ViewModel.ApplyFilterCommand.ExecuteAsync(null);
            await FillViewportAsync();
            UpdateActiveFilterBadges();
            SaveViewState(_currentTab); // B42
        }
    }

    private async void GenreComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        MarkLibraryStateEdited();
        if (_suppressFilterEvents) return;

        ViewModel.SelectedGenre = SelectedFilterValue(GenreComboBox);
        await ViewModel.ApplyFilterCommand.ExecuteAsync(null);
        await FillViewportAsync();
        UpdateActiveFilterBadges();
        SaveViewState(_currentTab); // B42
    }

    private async void ContentRatingComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        MarkLibraryStateEdited();
        if (_suppressFilterEvents) return;

        ViewModel.SelectedContentRating = SelectedFilterValue(ContentRatingComboBox);
        await ViewModel.ApplyFilterCommand.ExecuteAsync(null);
        await FillViewportAsync();
        UpdateActiveFilterBadges();
        SaveViewState(_currentTab); // B42
    }

    private void YearFilter_TextChanged(object sender, TextChangedEventArgs e)
    {
        MarkLibraryStateEdited();
        if (_suppressFilterEvents || ViewModel.Library == null) return;

        _suppressFilterEvents = true;
        DecadeComboBox.SelectedIndex = 0;
        _suppressFilterEvents = false;

        // Debounce year filter changes
        _yearDebounceTimer?.Stop();
        _yearDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _yearDebounceTimer.Tick += async (s, args) =>
        {
            if (!ReferenceEquals(s, _yearDebounceTimer)) return;
            _yearDebounceTimer?.Stop();
            _yearDebounceTimer = null;

            ViewModel.SelectedYearMin = string.IsNullOrWhiteSpace(YearMinBox.Text) ? null : YearMinBox.Text;
            ViewModel.SelectedYearMax = string.IsNullOrWhiteSpace(YearMaxBox.Text) ? null : YearMaxBox.Text;
            await ApplyPendingFiltersAsync();
        };
        _yearDebounceTimer.Start();
    }

    private async void DecadeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        MarkLibraryStateEdited();
        if (_suppressFilterEvents ||
            DecadeComboBox.SelectedItem is not ComboBoxItem { Tag: string decade } ||
            string.IsNullOrEmpty(decade))
            return;

        _yearDebounceTimer?.Stop();
        _yearDebounceTimer = null;
        _suppressFilterEvents = true;
        YearMinBox.Text = decade;
        YearMaxBox.Text = (int.Parse(decade) + 9).ToString();
        _suppressFilterEvents = false;
        ViewModel.SelectedYearMin = YearMinBox.Text;
        ViewModel.SelectedYearMax = YearMaxBox.Text;
        await ViewModel.ApplyFilterCommand.ExecuteAsync(null);
        await FillViewportAsync();
        UpdateActiveFilterBadges();
        SaveViewState(_currentTab);
    }

    private void UpdateLibraryArtworkActivity()
    {
        if (!_isNavigated || LibraryContentArea.Visibility != Visibility.Visible)
        {
            _libraryReadAheadCts?.Cancel();
            _libraryReadAheadCts?.Dispose();
            _libraryReadAheadCts = null;
            _artworkReadAhead.Clear();
        }
        foreach (var card in _libraryCardSlots)
        {
            if (_isNavigated && LibraryContentArea.Visibility == Visibility.Visible) card.ResumeArtwork();
            else card.SuspendArtwork();
        }
    }

    private void RetireLetterJumpForManualScroll()
    {
        if (!_isNavigated) return;
        ViewModel.RetireLetterJump();
        _queuedLetterJumpVersion = 0;
        _pendingLibraryLetterCommit = null;
        ClearLibraryLetterFrame();
        _chosenLibraryEndLetter = null;
        _heldTopItem = null;
        // The seek may have cancelled the read for this very same row range.
        _lastRequestedStartIndex = _lastRequestedEndIndex = -1;
        if (_pendingLibraryScroll is { Owner: not null } pending)
            ClearPendingLibraryOffset(pending);
        ScheduleVisibleRangeLoad(force: true);
        WakeCatalogContentRefresh();
    }

    private void LibraryScroller_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var properties = e.GetCurrentPoint(LibraryScroller).Properties;
        if (!properties.IsHorizontalMouseWheel && properties.MouseWheelDelta != 0)
            RetireLetterJumpForManualScroll();
    }

    private void LibraryScroller_DirectManipulationStarted(object? sender, object e)
        => RetireLetterJumpForManualScroll();

    private void LibraryScroller_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        for (var source = e.OriginalSource as DependencyObject; source is not null && source != LibraryScroller;
            source = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(source))
        {
            if (source is ScrollBar)
            {
                RetireLetterJumpForManualScroll();
                break;
            }
        }
    }

    private void LibraryScroller_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is Windows.System.VirtualKey.Up or Windows.System.VirtualKey.Down or
            Windows.System.VirtualKey.PageUp or Windows.System.VirtualKey.PageDown or
            Windows.System.VirtualKey.Home or Windows.System.VirtualKey.End or Windows.System.VirtualKey.Space)
            RetireLetterJumpForManualScroll();
    }

    private void LibraryScroller_ViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        if (!_isNavigated) return;
        _libraryScrollIsIntermediate = e.IsIntermediate;
        if (!e.IsIntermediate && _pendingLibraryLetterCommit is { } commit)
        {
            _pendingLibraryLetterCommit = null;
            DispatcherQueue.TryEnqueue(() => commit());
        }
        if (_pendingLibraryOffset.HasValue) return;
        // Only new input retires a choice. Coasting from an earlier manipulation
        // and native extent clamps still update the viewport, but keep its owner.
        UpdateLibraryScrollPosition(LibraryScroller.VerticalOffset);
        if (!e.IsIntermediate)
        {
            CompleteLibraryScrollLanding();
            WakeCatalogContentRefresh();
        }
    }

    private void LibraryScroller_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_isNavigated) return;
        UpdateVirtualGridMetrics(); // applies a pending offset itself
    }

    private void LibraryViewport_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_isNavigated)
            return;

        UpdateVirtualGridMetrics();
        QueueRenderVirtualGrid(force: true);
        ScheduleVisibleRangeLoad(force: true);
    }

    private void SetLibraryVerticalOffset(double offset, bool force = false, Func<bool>? owner = null)
    {
        var layout = GetGridLayout();
        var maximum = VirtualGridScrollGate.GetMaxVerticalOffset(
            ViewModel.TotalCount, layout.Columns, layout.RowHeight, GetLibraryViewportHeight());
        var clamped = Math.Clamp(offset, 0, maximum);

        if (!force && clamped == _libraryVerticalOffset)
            return;

        QueueLibraryOffset(clamped, owner);
        UpdateLibraryScrollPosition(clamped, force);
        ApplyPendingLibraryOffset();
    }

    private void QueueLibraryOffset(double offset, Func<bool>? owner = null)
    {
        _pendingLibraryOffset = offset;
        _pendingLibraryScroll = new(offset, _libraryVisit, owner);
    }

    private void ClearPendingLibraryOffset(LibraryOffsetRequest request)
    {
        if (!ReferenceEquals(_pendingLibraryScroll, request)) return;
        _pendingLibraryOffset = null;
        _pendingLibraryScroll = null;
        if (request.Owner is not null)
        {
            _chosenLibraryEndLetter = null;
            _heldTopItem = null;
        }
        UpdateLibraryScrollPosition(LibraryScroller.VerticalOffset, force: true);
        WakeCatalogContentRefresh();
    }

    private void UpdateLibraryScrollPosition(double offset, bool force = false)
    {
        _artworkMotion.Observe(0, offset);
        var layout = GetGridLayout();
        _libraryVerticalOffset = offset;
        _currentFirstRow = VirtualGridScrollGate.GetFirstVisibleRow(offset, layout.RowHeight);
        UpdateActiveLibraryLetter();

        var scrollToTopVisibility = offset > layout.RowHeight ? Visibility.Visible : Visibility.Collapsed;
        if (ScrollToTopButton.Visibility != scrollToTopVisibility)
            ScrollToTopButton.Visibility = scrollToTopVisibility;

        App.SetPerfBreadcrumb($"Library native scroll offset={offset:F1} cards={_visibleLibraryCards.Count} pending={_pendingCardBinds.Count} loading={ViewModel.IsLoading}");
        QueueRenderVirtualGrid(force);
        ScheduleVisibleRangeLoad(force);
    }

    private void ApplyPendingLibraryOffset()
    {
        if (_pendingLibraryOffset is not double offset || _pendingLibraryScroll is not { } request ||
            LibraryScroller.ViewportHeight <= 0) return;
        // Wait for the new extent to be arranged (initial load or density change).
        DispatcherQueue.TryEnqueue(() =>
        {
            // Already applied by an earlier turn: a second ChangeView would land the same jump twice.
            if (!ReferenceEquals(request, _pendingLibraryScroll) || _pendingLibraryOffset is null) return;
            if (!_isNavigated || request.Visit != _libraryVisit || request.Owner?.Invoke() == false)
            {
                ClearPendingLibraryOffset(request);
                return;
            }
            _pendingLibraryOffset = null;
            // ChangeView may settle asynchronously even with animation disabled.
            // The requested offset is already published; ViewChanged supplies the
            // accepted position. Reading the old position here loses a final-letter jump.
            // Compare against the position actually requested from native scrolling.
            // The extent may grow before the landing callback arrives.
            var landing = Math.Min(offset, LibraryScroller.ScrollableHeight);
            if (request.Owner is not null && landing != request.Offset)
                _pendingLibraryScroll = request = request with { Offset = landing };
            var accepted = LibraryScroller.ChangeView(null, landing, null, disableAnimation: true);
            // Keep the native landing's owner until the accepted position has
            // crossed this dispatch boundary. ViewChanged may fire inline.
            if (!accepted)
            {
                if (ReferenceEquals(_pendingLibraryScroll, request)) _pendingLibraryScroll = null;
                UpdateLibraryScrollPosition(LibraryScroller.VerticalOffset, force: true);
            }
            else if (request.Owner is null && ReferenceEquals(_pendingLibraryScroll, request)) _pendingLibraryScroll = null;
            DispatcherQueue.TryEnqueue(() =>
            {
                CompleteLibraryScrollLanding();
                WakeCatalogContentRefresh();
            });
        });
    }

    private void CompleteLibraryScrollLanding()
    {
        if (_pendingLibraryScroll is not { Owner: not null } request || _pendingLibraryOffset.HasValue) return;
        if (request.Visit != _libraryVisit || !request.Owner()) { ClearPendingLibraryOffset(request); return; }
        if (_libraryScrollIsIntermediate || Math.Abs(LibraryScroller.VerticalOffset - Math.Min(request.Offset, LibraryScroller.ScrollableHeight)) >= 2) return;
        _pendingLibraryScroll = null;
        UpdateLibraryScrollPosition(LibraryScroller.VerticalOffset, force: true);
    }

    private void OnLibraryWindowLoaded()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isNavigated)
                return;

            // A filter or viewport recovery can publish the first result instead of LoadCommand.
            if (!_libraryCatalogLoaded)
                UpdateLibraryCatalogLoaded();
            RestoreRetryLetters();
            UpdateVirtualGridMetrics();
            // An empty recovery seek can be followed by a smaller exact count.
            // Clamp and load the new viewport even if native scrolling hasn't caught up.
            if (_currentTab == "Library" && _currentAudiobookAxis == "books" &&
                ViewModel.WindowStartIndex < 0 && ViewModel.TotalCount > 0 && _pendingLibraryScroll is null &&
                !ViewModel.IsLetterJumpInProgress && !ViewModel.IsLetterJumpViewportBlocked)
                SetLibraryVerticalOffset(_libraryVerticalOffset);
            QueueRenderVirtualGrid(force: true);
            UpdateLibraryLetters();
            WakeCatalogContentRefresh();
        });
    }

    private void QueueRenderVirtualGrid(bool force = false)
    {
        if (!_isNavigated)
            return;

        _forceQueuedRender |= force;
        if (_renderQueued) return;

        _renderQueued = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!_isNavigated)
            {
                _renderQueued = false;
                _forceQueuedRender = false;
                return;
            }

            _renderQueued = false;
            var shouldForce = _forceQueuedRender;
            _forceQueuedRender = false;
            RenderVirtualGrid(shouldForce);
        });
    }

    private void UpdateVirtualGridMetrics()
    {
        var total = ViewModel.TotalCount;
        var layout = GetGridLayout();
        var viewportHeight = GetLibraryViewportHeight();
        var contentHeight = VirtualGridScrollGate.GetMaxVerticalOffset(total, layout.Columns, layout.RowHeight, 0);

        VirtualGridCanvas.Width = layout.AvailableWidth;
        VirtualGridCanvas.Height = Math.Max(viewportHeight, contentHeight);
        KeepTopItem(layout);
        _currentFirstRow = VirtualGridScrollGate.GetFirstVisibleRow(_libraryVerticalOffset, layout.RowHeight);
        ApplyPendingLibraryOffset();
    }

    // The grid the scroll offset was last read against, and the item a re-layout is holding at the top.
    private (long Visit, GridLayoutInfo Layout)? _laidOutGrid;
    private GridAnchor? _heldTopItem;

    // A resize or a new poster width changes the columns and row height under the same pixel offset. The item at
    // the top stays there (upstream ItemGrid), including a jump that has not been scrolled to yet.
    private void KeepTopItem(GridLayoutInfo layout)
    {
        // A transient empty extent must not turn the old scroll position into a zero-offset anchor.
        if (ViewModel.TotalCount == 0) return;
        // A grid that is not showing has no size of its own; metrics taken then would anchor to a made-up row.
        if (LibraryContentArea.Visibility != Visibility.Visible || LibraryViewportHost.ActualWidth <= 0) return;
        var previous = _laidOutGrid;
        _laidOutGrid = (_libraryVisit, layout);
        if (previous is not { } laidOut || laidOut.Visit != _libraryVisit) { _heldTopItem = null; return; }
        var old = laidOut.Layout;
        if (old.Columns == layout.Columns && old.RowHeight == layout.RowHeight) return;
        // ChangeView can still be landing after the queued offset is consumed. Ignore intermediate
        // native offsets while the letter jump owns the scroll, even for a title in the first row.
        var offset = _pendingLibraryScroll?.Owner != null && _heldTopItem is { } jump
            ? jump.Offset : _pendingLibraryOffset ?? _libraryVerticalOffset;
        if (offset <= 0 && _heldTopItem is not { Offset: 0, Item: > 0 }) return;
        var anchor = VirtualGridScrollGate.Reanchor(_heldTopItem, offset, old.Columns, old.RowHeight,
            layout.Columns, layout.RowHeight, ViewModel.TotalCount, GetLibraryViewportHeight());
        _libraryVerticalOffset = anchor.Offset;
        _heldTopItem = anchor;
        QueueLibraryOffset(_libraryVerticalOffset, _pendingLibraryScroll?.Owner);
    }

    private void RenderVirtualGrid(bool force = false)
    {
        using var timing = LibraryPerformanceTrace.Measure("library-grid-render", 16);
        using var stall = UiStallLog.Shared.Measure("library-grid-render", new(nameof(LibraryPage)));
        App.SetPerfBreadcrumb($"Library render start force={force} cards={_visibleLibraryCards.Count} total={ViewModel.TotalCount}");
        var renderStart = Stopwatch.GetTimestamp();
        var total = ViewModel.TotalCount;
        LibraryEmptyText.Visibility = total <= 0 && !ViewModel.IsLoading && _libraryCatalogLoaded && string.IsNullOrWhiteSpace(ViewModel.ErrorMessage)
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (!_isNavigated || total <= 0 || LibraryContentArea == null || LibraryContentArea.Visibility != Visibility.Visible)
        {
            App.SetPerfBreadcrumb($"Library render clear cards={_visibleLibraryCards.Count} total={total}");
            ClearVirtualCards();
            _lastRenderedStartIndex = -1;
            _lastRenderedEndIndex = -1;
            App.SetPerfBreadcrumb("Library render clear end");
            return;
        }

        if (ViewModel.RequiresCatalogConfirmation)
        {
            HideUnconfirmedCatalogRows();
            // Keep slots as placeholders until their viewport read is confirmed;
            // distant held windows must not gate painting that first response.
            EnsureDeferredCatchUpRetry();
        }

        var layout = GetGridLayout();
        var range = GetVisibleItemRange(layout);
        range = ClampRealizedRange(range, layout);
        EnsureVirtualCardSlots(range.EndIndex - range.StartIndex + 1);
        var windowStartRow = range.StartIndex / layout.Columns;

        App.SetPerfBreadcrumb($"Library render range {range.StartIndex}-{range.EndIndex} row={windowStartRow} last={_lastRenderedStartIndex}-{_lastRenderedEndIndex} cards={_visibleLibraryCards.Count}");
        if (!force &&
            range.StartIndex == _lastRenderedStartIndex &&
            range.EndIndex == _lastRenderedEndIndex)
        {
            // Native composition moves the content. No per-pixel XAML layout work.
            App.SetPerfBreadcrumb($"Library render unchanged end cards={_visibleLibraryCards.Count} pending={_pendingCardBinds.Count}");
            return;
        }

        _lastRenderedStartIndex = range.StartIndex;
        _lastRenderedEndIndex = range.EndIndex;

        _pendingCardBinds.Clear();
        // Visible rows first: a growing pool skips the rows above, and binds run
        // visible, then below, then above (nearest first).
        var visibleStartIndex = Math.Clamp(_currentFirstRow * layout.Columns, range.StartIndex, Math.Max(range.StartIndex, range.EndIndex));
        var assignStartIndex = _libraryCardSlots.Count < range.EndIndex - range.StartIndex + 1
            ? visibleStartIndex
            : range.StartIndex;
        var focusedCard = XamlRoot is { } root && FocusManager.GetFocusedElement(root) is FrameworkElement { Parent: LibraryGridCard focused }
            ? focused : null;
        var assignments = VirtualGridSlotAllocator.Assign(
            _libraryCardSlots, _visibleLibraryCards, assignStartIndex, range.EndIndex,
            static card => card.MediaItem, _catalogCardsAwaitingConfirmation ? null : ViewModel.GetRenderableWindowItem,
            focusedCard?.Tag as int?);
        _visibleLibraryCards.Clear();

        foreach (var (index, card) in assignments
            .OrderBy(pair => pair.Key < visibleStartIndex ? 1 : 0)
            .ThenBy(pair => pair.Key < visibleStartIndex ? -pair.Key : pair.Key))
        {
            _visibleLibraryCards[index] = card;
            var sameIndex = card.Tag is int previousIndex && previousIndex == index;
            if (!sameIndex) card.Tag = index;
            PositionVirtualCardSlot(card, index, layout);
            var item = ViewModel.GetRenderableWindowItem(index);
            if (item == null)
                card.BindPlaceholder();
            else if (_catalogCardsAwaitingConfirmation)
                // Never expose an old binding while the normal bind queue catches up.
                card.Bind(item, ViewModel.SelectedSort);
            else if (!ReferenceEquals(card.MediaItem, item) || card.SortKey != ViewModel.SelectedSort)
            {
                // Keep the focused action live and current even when the rest of the batch is deferred.
                var recycled = !sameIndex && card.MediaItem?.ContentId != item.ContentId;
                if (!recycled && ReferenceEquals(card, focusedCard)) card.Bind(item, ViewModel.SelectedSort);
                else
                {
                    if (recycled) card.BindPlaceholder();
                    _pendingCardBinds.Enqueue(index);
                }
            }

            if (card.Visibility != Visibility.Visible)
                card.Visibility = Visibility.Visible;
        }
        _catalogCardsAwaitingConfirmation = false;

        var assignedCards = assignments.Values.ToHashSet();
        foreach (var card in _libraryCardSlots)
            if (!assignedCards.Contains(card)) HideVirtualCardSlot(card);

        // Assignments have unique indices. Schedule once per batch and keep
        // the next tick due even when the pool grows on successive frames.
        if (_pendingCardBinds.Count > 0 && Stopwatch.GetElapsedTime(renderStart).TotalMilliseconds < CardBindBudgetMs)
            DrainCardBinds(renderStart);
        if (_pendingCardBinds.Count > 0 && _cardBindTimer is { IsEnabled: false })
            _cardBindTimer.Start();
        App.SetPerfBreadcrumb($"Library render end cards={_visibleLibraryCards.Count} pending={_pendingCardBinds.Count} row={windowStartRow} total={ViewModel.TotalCount}");
    }

    private void EnsureVirtualCardSlots(int requiredCount)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        var created = 0;
        while (_libraryCardSlots.Count < requiredCount && created < 4)
        {
            var card = new LibraryGridCard { ArtworkMotion = _artworkMotion };
            HideVirtualCardSlot(card);
            _libraryCardSlots.Add(card);
            VirtualGridCanvas.Children.Add(card);
            created++;
            if (started.ElapsedMilliseconds >= 4) break;
        }
        if (_libraryCardSlots.Count < requiredCount)
            QueueRenderVirtualGrid(force: true);
    }

    private async void BrowseTypeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        MarkLibraryStateEdited();
        if (_suppressFilterEvents || BrowseTypeComboBox.SelectedItem is not FilterOption option)
            return;

        ViewModel.SelectedType = string.IsNullOrEmpty(option.Value) ? null : option.Value;
        RefreshSharedLibraryScope();
        _suppressFilterEvents = true;
        MediaTypeComboBox.SelectedIndex = IndexOfMediaType(ViewModel.SelectedType);
        if (ViewModel.Library is { } library)
        {
            UpdateSortOptions(library.Type, ViewModel.SelectedSort, option.Value);
            if (SortComboBox.SelectedItem is SortOption sort)
            {
                ViewModel.SelectedSort = sort.Value;
                ViewModel.SelectedOrder = sort.DefaultOrder;
                _orderAsc = sort.DefaultOrder == "asc";
                UpdateOrderButton();
            }
        }
        _suppressFilterEvents = false;
        await ViewModel.ApplyFilterCommand.ExecuteAsync(null);
        await FillViewportAsync();
        UpdateActiveFilterBadges();
        SaveViewState(_currentTab);
    }

    private async void AudiobookAxis_Click(object sender, RoutedEventArgs e)
    {
        MarkLibraryStateEdited();
        if (sender is not Button { Tag: string axis } || axis == _currentAudiobookAxis)
            return;

        _currentAudiobookAxis = axis;
        SaveViewState(_currentTab);
        UpdateAudiobookAxisButtons();
        var showBooks = axis == "books";
        UpdateLibraryLetters();
        LibraryContentArea.Visibility = showBooks ? Visibility.Visible : Visibility.Collapsed;
        UpdateLibraryArtworkActivity();
        AudiobookGroupsPanel.Visibility = showBooks ? Visibility.Collapsed : Visibility.Visible;
        UpdateCatalogToolbarVisibility(showBooks);
        ActiveFiltersBar.Visibility = showBooks && FilterBadgesPanel.Children.Count > 0
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (showBooks)
        {
            await EnsureLibraryCatalogLoadedAsync();
            await FillViewportAsync();
            return;
        }

        _suppressFilterEvents = true;
        AudiobookGroupSortComboBox.SelectedIndex = axis == "series" ? 0 : 1;
        _suppressFilterEvents = false;
        SiloPlayer.Controls.MediaItemCardActions.BindText(AudiobookGroupSearchBox, "PlaceholderText", element => element.PlaceholderText = SiloPlayer.Core.Localization.AppStrings.Get("web.audiobooks.groups.searchPlaceholder", new Dictionary<string, object?> { ["group_by"] = axis }));
        await LoadAudiobookGroupsAsync(reset: true);
    }

    private void UpdateCatalogToolbarVisibility(bool showBooks)
    {
        SortComboBox.Visibility = showBooks ? Visibility.Visible : Visibility.Collapsed;
        OrderComboBox.Visibility = showBooks ? Visibility.Visible : Visibility.Collapsed;
        OpenFiltersButton.Visibility = showBooks ? Visibility.Visible : Visibility.Collapsed;
        _catalogToolbarShown = showBooks;
        UpdateCountDisplay();
    }

    private void UpdateAudiobookAxisButtons()
    {
        foreach (var button in new[] { AudiobookBooksButton, AudiobookSeriesButton, AudiobookAuthorsButton, AudiobookNarratorsButton })
        {
            button.Style = (Style)Resources[
                string.Equals(button.Tag as string, _currentAudiobookAxis, StringComparison.Ordinal)
                    ? "PillTabButtonActiveStyle"
                    : "PillTabButtonStyle"];
        }
    }

    private void AudiobookGroupSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        MarkLibraryStateEdited();
        if (_suppressFilterEvents || _currentAudiobookAxis == "books") return;
        _audiobookGroupSearchTimer?.Stop();
        _audiobookGroupSearchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _audiobookGroupSearchTimer.Tick += async (_, _) =>
        {
            _audiobookGroupSearchTimer?.Stop();
            _audiobookGroupSearchTimer = null;
            await LoadAudiobookGroupsAsync(reset: true);
        };
        _audiobookGroupSearchTimer.Start();
    }

    private async void AudiobookGroupSort_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        MarkLibraryStateEdited();
        if (_suppressFilterEvents || _currentAudiobookAxis == "books") return;
        await LoadAudiobookGroupsAsync(reset: true);
    }

    private async void AudiobookGroupsPanel_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (!_isNavigated || _currentTab != "Library" || !_audiobookGroupsHasMore || _isLoadingAudiobookGroups) return;
        if (AudiobookGroupsPanel.ScrollableHeight - AudiobookGroupsPanel.VerticalOffset < 360)
            await LoadAudiobookGroupsAsync(reset: false);
    }

    private void QueueAudiobookGroupsViewportFill()
    {
        if (_audiobookGroupsFillQueued) return;
        _audiobookGroupsFillQueued = DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, async () =>
        {
            _audiobookGroupsFillQueued = false;
            if (!_isNavigated || _currentTab != "Library" || !_audiobookGroupsHasMore || _isLoadingAudiobookGroups
                || !_audiobookGroupsLoadCompleted || _audiobookGroupsKey != CurrentAudiobookGroupsKey()
                || AudiobookGroupsPanel.Visibility != Visibility.Visible || AudiobookGroupsPanel.ActualHeight <= 0)
                return;

            // Appending or resizing can leave no scrollable range, so ViewChanged
            // alone cannot request the next page. Read the updated layout first.
            AudiobookGroupsPanel.UpdateLayout();
            if (AudiobookGroupsPanel.ScrollableHeight - AudiobookGroupsPanel.VerticalOffset < 360)
                await LoadAudiobookGroupsAsync(reset: false);
        });
    }

    private AudiobookGroupsKey CurrentAudiobookGroupsKey() => new(
        ViewModel.Library?.Id ?? 0,
        _currentAudiobookAxis,
        AudiobookGroupSearchBox.Text,
        (AudiobookGroupSortComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "name");

    private void ResetAudiobookGroups()
    {
        _audiobookGroupLoadCts?.Cancel();
        _audiobookGroupLoadCts?.Dispose();
        _audiobookGroupLoadCts = null;
        _audiobookGroupsKey = null;
        _audiobookGroupsLoadCompleted = false;
        _isLoadingAudiobookGroups = false;
        _audiobookGroupsOffset = 0;
        _audiobookGroupsTotal = 0;
        _audiobookGroupsTotalExact = false;
        _audiobookGroupsHasMore = false;
        AudiobookGroupsHost.Children.Clear();
        AudiobookGroupCountText.Text = "";
        AudiobookGroupsEmpty.Visibility = Visibility.Collapsed;
        AudiobookGroupsLoading.IsActive = false;
        AudiobookGroupsLoading.Visibility = Visibility.Collapsed;
    }

    private async Task EnsureAudiobookGroupsLoadedAsync()
    {
        if (!_isNavigated || ViewModel.Library == null || _currentAudiobookAxis == "books") return;
        if (_audiobookGroupsKey == CurrentAudiobookGroupsKey())
        {
            if (_audiobookGroupsLoadCompleted)
            {
                if (_currentAudiobookAxis == "series") ResumeAudiobookSeriesCovers();
                QueueAudiobookGroupsViewportFill();
                return;
            }
            if (_isLoadingAudiobookGroups) return;
        }
        await LoadAudiobookGroupsAsync(reset: true);
    }

    private async Task LoadAudiobookGroupsAsync(bool reset)
    {
        if (ViewModel.Library == null || _currentAudiobookAxis == "books" || (_isLoadingAudiobookGroups && !reset))
            return;

        var key = CurrentAudiobookGroupsKey();
        // Never append to another query or an incomplete first page (or after departure).
        reset |= _audiobookGroupsKey != key || !_audiobookGroupsLoadCompleted;
        if (reset)
        {
            ResetAudiobookGroups();
            BuildAudiobookGroupSkeletons(_currentAudiobookAxis == "series");
        }
        _audiobookGroupsKey = key;
        // Reset invalidates completion; an append keeps the loaded pages retryable on failure.

        _audiobookGroupLoadCts ??= new CancellationTokenSource();
        var owner = _audiobookGroupLoadCts;
        var ct = owner.Token;
        var axis = key.Axis;
        var libraryId = key.LibraryId;
        var search = key.Search;
        _isLoadingAudiobookGroups = true;
        AudiobookGroupsLoading.IsActive = true;
        AudiobookGroupsLoading.Visibility = reset ? Visibility.Collapsed : Visibility.Visible;

        try
        {
            var response = await App.Services.GetRequiredService<CatalogApi>().GetAudiobookGroupsAsync(
                libraryId,
                axis,
                key.Sort,
                search,
                offset: _audiobookGroupsOffset,
                includeTotal: reset,
                ct: ct);
            if (ct.IsCancellationRequested || !ReferenceEquals(_audiobookGroupLoadCts, owner) || key != CurrentAudiobookGroupsKey()) return;

            if (reset)
            {
                _audiobookGroupsTotal = response.Total;
                _audiobookGroupsTotalExact = response.TotalExact;
                AudiobookGroupsHost.Children.Clear();
            }
            foreach (var group in response.Groups)
                AudiobookGroupsHost.Children.Add(CreateAudiobookGroupCard(group, axis == "series", ct));

            _audiobookGroupsOffset += response.Groups.Count;
            _audiobookGroupsHasMore = response.HasMore;
            _audiobookGroupsLoadCompleted = true;
            var noun = AudiobookGroupNoun(axis);
            SiloPlayer.Controls.MediaItemCardActions.BindText(AudiobookGroupCountText, "Text", element => element.Text = SiloPlayer.Core.Localization.AppStrings.Get(_audiobookGroupsTotalExact ? (_audiobookGroupsOffset == _audiobookGroupsTotal ? "web.audiobooks.groups.countAll" : "web.audiobooks.groups.countPartial") : _audiobookGroupsHasMore ? "web.audiobooks.groups.countAtLeast" : "web.audiobooks.groups.countAll", new Dictionary<string, object?> { ["group_by"] = axis, ["count"] = _audiobookGroupsTotalExact ? _audiobookGroupsTotal : _audiobookGroupsOffset, ["total"] = (_audiobookGroupsTotalExact ? _audiobookGroupsTotal : _audiobookGroupsOffset).ToString("N0", SiloPlayer.Core.Localization.AppStrings.FormatCulture), ["shown"] = _audiobookGroupsOffset.ToString("N0", SiloPlayer.Core.Localization.AppStrings.FormatCulture), ["loaded"] = _audiobookGroupsOffset.ToString("N0", SiloPlayer.Core.Localization.AppStrings.FormatCulture) }));
            SiloPlayer.Controls.MediaItemCardActions.BindText(AudiobookGroupsEmpty, "Text", element => element.Text = string.IsNullOrWhiteSpace(AudiobookGroupSearchBox.Text) ? SiloPlayer.Core.Localization.AppStrings.Get("web.audiobooks.groups.empty", new Dictionary<string, object?> { ["group_by"] = axis }) : SiloPlayer.Core.Localization.AppStrings.Get("web.audiobooks.groups.noMatch", new Dictionary<string, object?> { ["group_by"] = axis, ["filter"] = AudiobookGroupSearchBox.Text.Trim() }));
            AudiobookGroupsEmpty.Visibility = AudiobookGroupsHost.Children.Count == 0
                ? Visibility.Visible
                : Visibility.Collapsed;
            if (response.Groups.Count > 0) QueueAudiobookGroupsViewportFill();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!ReferenceEquals(_audiobookGroupLoadCts, owner) || ct.IsCancellationRequested) return;
            if (reset) AudiobookGroupsHost.Children.Clear();
            SiloPlayer.Controls.MediaItemCardActions.BindText(AudiobookGroupsEmpty, "Text", element => element.Text = SiloPlayer.Core.Localization.AppStrings.Get("web.audiobooks.groups.loadFailed", new Dictionary<string, object?> { ["group_by"] = _currentAudiobookAxis }) + ": " + (ex is SiloPlayer.Core.Api.ApiException problem ? SiloPlayer.Core.Localization.ApiProblemText.Display(problem) : ex.Message));
            AudiobookGroupsEmpty.Visibility = Visibility.Visible;
        }
        finally
        {
            if (ReferenceEquals(_audiobookGroupLoadCts, owner))
            {
                _isLoadingAudiobookGroups = false;
                AudiobookGroupsLoading.IsActive = false;
                AudiobookGroupsLoading.Visibility = Visibility.Collapsed;
            }
        }
    }

    private FrameworkElement CreateAudiobookGroupCard(AudiobookGroup group, bool large, CancellationToken ct)
    {
        var cardWidth = GetAudiobookGroupCardWidth(large);
        if (large) return CreateAudiobookSeriesCard(group, cardWidth, ct);
        var cover = CreateAudiobookGroupCover(group);
        var title = new TextBlock
        {
            Text = group.Name,
            FontSize = 14,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["PrimaryTextBrush"],
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
        };
        var stats = new TextBlock
        {
            Text = AudiobookGroupStats(group),
            FontSize = 12,
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SecondaryTextBrush"],
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
        };
        MediaItemCardActions.BindText(stats, "Text", element => element.Text = AudiobookGroupStats(group));
        var button = new Button
        {
            Width = cardWidth,
            Padding = new Thickness(16, 12, 16, 12),
            Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SurfaceBrush"],
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(12),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            Tag = group,
        };

        var text = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(title);
        text.Children.Add(stats);
        var row = new Grid { ColumnDefinitions = { new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } }, ColumnSpacing = 14 };
        row.Children.Add(cover);
        Grid.SetColumn(text, 1);
        row.Children.Add(text);
        var chevron = new FontIcon { Glyph = "\uE76C", FontSize = 13, Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TertiaryTextBrush"], VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(chevron, 2);
        row.Children.Add(chevron);
        button.Content = row;

        button.Click += async (_, _) => await SelectAudiobookGroupAsync(group.Name);
        return button;
    }

    /// <summary>
    /// A series card (official AudiobookGroupsView #4397): one square cover in
    /// the Books grid's columns, a decorative bar of its books, the name, its
    /// totals and the profile's listening, which wraps instead of clipping.
    /// </summary>
    private FrameworkElement CreateAudiobookSeriesCard(AudiobookGroup group, double cardWidth, CancellationToken ct)
    {
        var title = new TextBlock
        {
            Text = group.Name,
            FontSize = 14,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["PrimaryTextBrush"],
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            Margin = new Thickness(2, 0, 2, 0),
        };
        var totals = new TextBlock
        {
            Text = AudiobookGroupTotals(group),
            FontSize = 12,
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SecondaryTextBrush"],
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            Margin = new Thickness(2, 0, 2, 0),
        };
        MediaItemCardActions.BindText(totals, "Text", element => element.Text = AudiobookGroupTotals(group));
        var listening = new TextBlock
        {
            Text = AudiobookSeriesPresentation.Listening(group) ?? "",
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.Medium,
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["PrimaryTextBrush"],
            TextWrapping = TextWrapping.WrapWholeWords,
            Margin = new Thickness(2, 0, 2, 0),
            Visibility = AudiobookSeriesPresentation.ListeningParts(group.ItemCount, group.FinishedCount, group.InProgressCount).Count > 0
                ? Visibility.Visible
                : Visibility.Collapsed,
        };
        MediaItemCardActions.BindText(listening, "Text", element => element.Text = AudiobookSeriesPresentation.Listening(group) ?? "");

        var button = new Button
        {
            Width = cardWidth,
            Padding = new Thickness(0),
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(12),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Top,
            Tag = group,
            Content = new StackPanel
            {
                Width = cardWidth,
                Spacing = 2,
                Children =
                {
                    CreateAudiobookSeriesCover(group, cardWidth, ct),
                    CreateAudiobookSeriesRunBar(AudiobookSeriesPresentation.Run(group)),
                    title,
                    totals,
                    listening,
                },
            },
        };
        button.Click += async (_, _) => await SelectAudiobookGroupAsync(group.Name);
        return button;
    }

    private void AudiobookGroupsPanel_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (Math.Abs(e.NewSize.Width - e.PreviousSize.Width) >= 1) ResizeAudiobookSeriesCards();
        QueueAudiobookGroupsViewportFill();
    }

    /// <summary>
    /// Keeps the Series grid in the Books grid's columns when the viewport,
    /// poster size or poster-width override changes, resizing the retained
    /// cards (and loading skeletons) in place instead of refetching them.
    /// </summary>
    private void ResizeAudiobookSeriesCards()
    {
        if (_currentAudiobookAxis != "series" || AudiobookGroupsPanel.Visibility != Visibility.Visible
            || AudiobookGroupsHost.Children.Count == 0)
            return;
        var width = GetAudiobookSeriesCardWidth();
        foreach (var child in AudiobookGroupsHost.Children)
        {
            if (child is Button { Tag: AudiobookGroup, Content: StackPanel card } button)
            {
                button.Width = width;
                card.Width = width;
                if (card.Children.Count > 0 && card.Children[0] is Border cover)
                    cover.Width = cover.Height = width;
            }
            else if (child is StackPanel skeleton && skeleton.Children.Count > 1
                && skeleton.Children[0] is Border block && skeleton.Children[1] is Border line)
            {
                skeleton.Width = width;
                block.Width = block.Height = width;
                line.Width = width * 0.75;
            }
        }
        QueueAudiobookGroupsViewportFill();
    }

    private double GetAudiobookGroupCardWidth(bool large)
    {
        if (large) return GetAudiobookSeriesCardWidth();
        var viewportWidth = Math.Max(320, AudiobookGroupsPanel.ActualWidth);
        var contentWidth = Math.Max(280,
            viewportWidth - AudiobookGroupsPanel.Padding.Left - AudiobookGroupsPanel.Padding.Right);
        var columns = viewportWidth >= 1280 ? 3 : viewportWidth >= 768 ? 2 : 1;
        const double gap = 12d;
        AudiobookGroupsHost.HorizontalSpacing = gap;
        AudiobookGroupsHost.VerticalSpacing = gap;
        return Math.Max(240, (contentWidth - gap * (columns - 1)) / columns);
    }

    /// <summary>
    /// Series cards use the Books grid's columns for the profile's poster size
    /// (official cardGridClasses), including the local poster-width override,
    /// so a series cover sits at a book cover's width.
    /// </summary>
    private double GetAudiobookSeriesCardWidth()
    {
        var posterSize = _uiCustomizationService.CardPresentation.PosterSize;
        var gap = posterSize == "large" ? 16d : 12d;
        var contentWidth = Math.Max(120,
            Math.Max(320, AudiobookGroupsPanel.ActualWidth) - AudiobookGroupsPanel.Padding.Left - AudiobookGroupsPanel.Padding.Right);
        var columns = UICustomizationService.PosterColumnCount(posterSize, WebUiViewport.Width(this, ActualWidth));
        if (_posterWidthOverride is { } posterWidth)
            columns = LibraryPosterSizing.GetColumnCount(contentWidth, posterWidth);
        columns = Math.Max(1, Math.Min(columns, (int)Math.Floor((contentWidth + gap) / (SiloPlayer.Services.UICustomizationService.MinimumGridCardWidth + gap))));
        AudiobookGroupsHost.HorizontalSpacing = gap;
        // Official gap-y-6 between series rows.
        AudiobookGroupsHost.VerticalSpacing = 24;
        // Raster rounding must leave room for every column instead of wrapping
        // the last card when a fractional width rounds upward in WinUI.
        var scale = XamlRoot?.RasterizationScale ?? 1;
        return Math.Max(1, Math.Floor((contentWidth - gap * (columns - 1)) / columns * scale) / scale);
    }

    private void BuildAudiobookGroupSkeletons(bool large)
    {
        AudiobookGroupsHost.Children.Clear();
        var cardWidth = GetAudiobookGroupCardWidth(large);
        var brush = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SurfaceBrush"];
        var count = large ? 12 : 9;
        for (var index = 0; index < count; index++)
        {
            if (large)
            {
                var skeleton = new StackPanel { Width = cardWidth, Spacing = 8 };
                skeleton.Children.Add(new Border
                {
                    Width = cardWidth,
                    Height = cardWidth,
                    CornerRadius = new CornerRadius(12),
                    Background = brush,
                });
                skeleton.Children.Add(new Border
                {
                    Width = cardWidth * 0.75,
                    Height = 16,
                    CornerRadius = new CornerRadius(4),
                    Background = brush,
                });
                AudiobookGroupsHost.Children.Add(skeleton);
            }
            else
            {
                AudiobookGroupsHost.Children.Add(new Border
                {
                    Width = cardWidth,
                    Height = 80,
                    CornerRadius = new CornerRadius(12),
                    Background = brush,
                });
            }
        }
    }

    /// <summary>An author or narrator row's cover run; series cards use CreateAudiobookSeriesCover.</summary>
    private FrameworkElement CreateAudiobookGroupCover(AudiobookGroup group)
    {
        const double size = 56d;
        var host = new Grid { Width = 112, Height = size };
        var urls = group.PosterUrls.Take(3).ToList();
        if (urls.Count == 0)
        {
            host.Children.Add(new Border
            {
                Width = size,
                Height = size,
                CornerRadius = new CornerRadius(10),
                Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SurfaceRaisedBrush"],
                HorizontalAlignment = HorizontalAlignment.Left,
                Child = new TextBlock
                {
                    Text = GroupInitials(group.Name),
                    FontSize = 14,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SecondaryTextBrush"],
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            });
            return host;
        }

        for (var index = urls.Count - 1; index >= 0; index--)
        {
            var poster = new Border
            {
                Width = size,
                Height = size,
                CornerRadius = new CornerRadius(10),
                Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["CardBackgroundBrush"],
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(index * 28, 0, 0, 0),
            };
            host.Children.Add(poster);
            _ = LoadAudiobookGroupPosterAsync(poster, group.Name, urls[index], size);
        }
        return host;
    }

    private async Task LoadAudiobookGroupPosterAsync(Border host, string groupName, string url, double size)
    {
        try
        {
            var imageService = App.Services.GetRequiredService<ImageService>();
            var httpClient = App.Services.GetRequiredService<HttpClient>();
            var path = await imageService.GetImageDiskPathAsync(AudiobookGroupPosterKey(groupName, url), "poster", url, httpClient);
            if (string.IsNullOrWhiteSpace(path)) return;
            host.Child = new Image { FlowDirection = FlowDirection.LeftToRight,
                Source = new BitmapImage { UriSource = new Uri(path), DecodePixelWidth = (int)Math.Ceiling(size * 1.25) },
                Stretch = Microsoft.UI.Xaml.Media.Stretch.UniformToFill,
            };
        }
        catch { }
    }

    private sealed record AudiobookSeriesCoverState(AudiobookGroup Group, HashSet<string> Failed, CancellationToken Token);

    private void ResumeAudiobookSeriesCovers()
    {
        if (!_audiobookGroupsLoadCompleted || _audiobookGroupsKey != CurrentAudiobookGroupsKey()) return;
        foreach (var card in AudiobookGroupsHost.Children.OfType<Button>())
        {
            if (card.Content is not StackPanel { Children.Count: > 0 } content
                || content.Children[0] is not Border { Tag: AudiobookSeriesCoverState state } host
                || !state.Token.IsCancellationRequested || host.Child is TextBlock)
                continue;

            // Retained cards can outlive the departure-cancelled group token,
            // including when navigation returns to Home rather than Library.
            _audiobookGroupLoadCts ??= new CancellationTokenSource();
            var ct = _audiobookGroupLoadCts.Token;
            host.Tag = state with { Token = ct };
            _ = LoadAudiobookSeriesCoverAsync(host, state.Group, host.Width, state.Failed, ct);
        }
    }

    /// <summary>
    /// A series' one square cover: the first of its covers that loads. A URL
    /// that fails to download or decode falls through to the next, and none
    /// loading shows the initials tile. Decorative: the card's text names it.
    /// </summary>
    private FrameworkElement CreateAudiobookSeriesCover(AudiobookGroup group, double size, CancellationToken ct)
    {
        var host = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(12),
            Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["CardBackgroundBrush"],
            IsHitTestVisible = false,
        };
        AutomationProperties.SetAccessibilityView(host, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        // Failed URLs, not a count: a refetch rebuilds the card with the
        // server's new (re-signed or repaired) URLs and tries every cover again.
        var state = new AudiobookSeriesCoverState(group, new HashSet<string>(StringComparer.Ordinal), ct);
        host.Tag = state;
        _ = LoadAudiobookSeriesCoverAsync(host, group, size, state.Failed, ct);
        return host;
    }

    private async Task LoadAudiobookSeriesCoverAsync(Border host, AudiobookGroup group, double size, HashSet<string> failed, CancellationToken ct)
    {
        // One cover request at a time per card; a reset or page departure
        // cancels the group load token and with it any remaining fallthrough.
        while (!ct.IsCancellationRequested
            && AudiobookSeriesPresentation.FirstUntriedCover(group.PosterUrls, failed) is { } url)
        {
            string? path = null;
            try
            {
                var imageService = App.Services.GetRequiredService<ImageService>();
                var httpClient = App.Services.GetRequiredService<HttpClient>();
                path = await imageService.GetImageDiskPathAsync(AudiobookGroupPosterKey(group.Name, url), "poster", url, httpClient, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch { }
            if (ct.IsCancellationRequested) return;
            if (string.IsNullOrWhiteSpace(path))
            {
                failed.Add(url);
                continue;
            }

            try
            {
                var image = new Image
                {
                    FlowDirection = FlowDirection.LeftToRight,
                    Source = new BitmapImage { UriSource = new Uri(path), DecodePixelWidth = (int)Math.Ceiling(size * 1.25) },
                    Stretch = Microsoft.UI.Xaml.Media.Stretch.UniformToFill,
                };
                var attempted = url;
                image.ImageFailed += (_, _) =>
                {
                    if (ct.IsCancellationRequested || !ReferenceEquals(host.Child, image)) return;
                    failed.Add(attempted);
                    host.Child = null;
                    _ = LoadAudiobookSeriesCoverAsync(host, group, size, failed, ct);
                };
                host.Child = image;
                return;
            }
            catch
            {
                failed.Add(url);
            }
        }

        if (!ct.IsCancellationRequested)
        {
            host.Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SurfaceRaisedBrush"];
            host.Child = new TextBlock
            {
                Text = GroupInitials(group.Name),
                FontSize = 24,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SecondaryTextBrush"],
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
        }
    }

    private static string AudiobookGroupPosterKey(string groupName, string url)
        => $"audiobook-group-{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(groupName + url))).Substring(0, 16)}";

    /// <summary>
    /// The series' length and the profile's listening in one bar (official
    /// SeriesRun): a segment per book up to 12, finished books filled and
    /// in-progress books half-filled; longer series draw one continuous bar.
    /// Decorative: the listening text says the same.
    /// </summary>
    private static FrameworkElement CreateAudiobookSeriesRunBar(AudiobookSeriesRun run)
    {
        var bar = new Grid
        {
            Height = 4,
            ColumnSpacing = 2,
            Margin = new Thickness(2, 6, 2, 4),
            IsHitTestVisible = false,
        };
        AutomationProperties.SetAccessibilityView(bar, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        for (var index = 0; index < run.SegmentCount; index++)
        {
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var segment = CreateAudiobookSeriesRunSegment(run.IsContinuous ? run.ContinuousFill : run.SegmentFill(index));
            Grid.SetColumn(segment, index);
            bar.Children.Add(segment);
        }
        return bar;
    }

    private static FrameworkElement CreateAudiobookSeriesRunSegment(double fill)
    {
        var foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["PrimaryTextBrush"];
        var segment = new Grid();
        var track = new Border { Background = foreground, Opacity = 0.15, CornerRadius = new CornerRadius(2) };
        segment.Children.Add(track);
        fill = Math.Clamp(fill, 0d, 1d);
        if (fill <= 0) return segment;

        var filled = new Border { Background = foreground, CornerRadius = new CornerRadius(2) };
        if (fill < 1)
        {
            // Filled from the start edge; the Grid mirrors under right-to-left.
            segment.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(fill, GridUnitType.Star) });
            segment.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1 - fill, GridUnitType.Star) });
            Grid.SetColumnSpan(track, 2);
            filled.CornerRadius = new CornerRadius(2, 0, 0, 2);
        }
        segment.Children.Add(filled);
        return segment;
    }

    private async Task SelectAudiobookGroupAsync(string name)
    {
        MarkLibraryStateEdited();
        if (_currentAudiobookAxis is not ("author" or "narrator" or "series")) return;
        ViewModel.UseAdvancedRules = true;
        StoreLibraryRuleDraft(new QueryDefinition
        {
            Match = "all",
            Groups = [new QueryGroup { Match = "all", Rules = [new QueryRule { Field = _currentAudiobookAxis, Op = "is", Value = name }] }],
        });
        _currentAudiobookAxis = "books";
        UpdateAudiobookAxisButtons();
        AudiobookGroupsPanel.Visibility = Visibility.Collapsed;
        LibraryContentArea.Visibility = Visibility.Visible;
        UpdateCatalogToolbarVisibility(showBooks: true);
        await ViewModel.ApplyFilterCommand.ExecuteAsync(null);
        UpdateLibraryArtworkActivity();
        await FillViewportAsync();
        UpdateActiveFilterBadges();
        SaveViewState(_currentTab);
    }

    private static string AudiobookGroupNoun(string axis) => axis switch
    {
        "author" => "authors",
        "narrator" => "narrators",
        _ => "series",
    };

    /// <summary>
    /// An author or narrator row's one stats line: the group's totals, then
    /// the profile's listening by the shared official rule.
    /// </summary>
    private static string AudiobookGroupStats(AudiobookGroup group)
    {
        var listening = AudiobookSeriesPresentation.Listening(group);
        return listening == null ? AudiobookGroupTotals(group) : AudiobookGroupTotals(group) + " · " + listening;
    }

    /// <summary>"12 books · 61 hr": the group's size (official groupTotals).</summary>
    private static string AudiobookGroupTotals(AudiobookGroup group)
        => AudiobookSeriesPresentation.BooksText(group) + " · " + MediaItemCardActions.Runtime(group.TotalDurationSeconds / 60);

    private static string GroupInitials(string name) => string.Concat(name
        .Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .Take(2)
        .Select(part => char.ToUpperInvariant(part[0])));

    private static void HideVirtualCardSlot(LibraryGridCard card)
    {
        if (card.Tag == null && card.Visibility == Visibility.Collapsed) return;
        card.Tag = null;
        card.Reset();
        Canvas.SetLeft(card, -10000);
        Canvas.SetTop(card, -10000);
        card.Visibility = Visibility.Collapsed;
    }

    private void CardBindTimer_Tick(object? sender, object e)
        => DrainCardBinds(Stopwatch.GetTimestamp());

    private void DrainCardBinds(long started)
    {
        using var timing = LibraryPerformanceTrace.Measure("library-card-bind-batch", 16);
        using var stall = UiStallLog.Shared.Measure("library-card-bind", new(nameof(LibraryPage)));
        App.SetPerfBreadcrumb($"Library bind tick pending={_pendingCardBinds.Count} cards={_visibleLibraryCards.Count}");
        int attempts = 0;
        int processed = 0;

        while (_pendingCardBinds.Count > 0)
        {
            attempts++;
            var index = _pendingCardBinds.Dequeue();

            if (!_visibleLibraryCards.TryGetValue(index, out var card))
                continue;

            if (card.Tag is not int cardIndex || cardIndex != index)
                continue;

            var item = ViewModel.GetRenderableWindowItem(index);
            App.SetPerfBreadcrumb($"Library bind item index={index} hasItem={item != null} attempt={attempts} processed={processed}");
            if (item != null && (!ReferenceEquals(card.MediaItem, item) || card.SortKey != ViewModel.SelectedSort))
                card.Bind(item, ViewModel.SelectedSort);

            processed++;
            if (Stopwatch.GetElapsedTime(started).TotalMilliseconds >= CardBindBudgetMs) break;
        }

        if (_pendingCardBinds.Count == 0)
            _cardBindTimer?.Stop();
        App.SetPerfBreadcrumb($"Library bind end pending={_pendingCardBinds.Count} processed={processed} attempts={attempts}");
    }

    private void PositionVirtualCardSlot(LibraryGridCard card, int itemIndex, GridLayoutInfo layout)
    {
        card.SetLayout(layout.ItemWidth, layout.PosterHeight, layout.ItemHeight);
        var left = (itemIndex % layout.Columns) * (layout.ItemWidth + layout.ColumnGap);
        var top = VirtualGridScrollGate.GetItemTop(itemIndex, layout.Columns, layout.RowHeight, 0);
        SetCanvasCoordinateIfChanged(card, left, top);
    }

    private static void SetCanvasCoordinateIfChanged(UIElement element, double left, double top)
    {
        if (!AreClose(Canvas.GetLeft(element), left))
            Canvas.SetLeft(element, left);
        if (!AreClose(Canvas.GetTop(element), top))
            Canvas.SetTop(element, top);
    }

    private static bool AreClose(double a, double b)
    {
        if (double.IsNaN(a) || double.IsNaN(b))
            return false;
        return Math.Abs(a - b) < 0.1;
    }

    private void ClearVirtualCards()
    {
        _cardBindTimer?.Stop();
        _pendingCardBinds.Clear();
        _visibleLibraryCards.Clear();
        _lastRenderedStartIndex = -1;
        _lastRenderedEndIndex = -1;
        foreach (var card in _libraryCardSlots)
            HideVirtualCardSlot(card);
    }

    private void ScheduleVisibleRangeLoad(bool force = false)
    {
        _forceVisibleRangeLoad |= force;
        // Throttle to the latest viewport, rather than postponing all requests
        // indefinitely while a high-resolution wheel keeps producing events.
        if (_visibleRangeDebounceTimer?.IsEnabled == false)
            _visibleRangeDebounceTimer.Start();
    }

    private async void VisibleRangeDebounceTimer_Tick(object? sender, object e)
    {
        _visibleRangeDebounceTimer?.Stop();
        var force = _forceVisibleRangeLoad;
        _forceVisibleRangeLoad = false;
        await EnsureVisibleRangeLoadedAsync(force);
    }

    private async Task EnsureVisibleRangeLoadedAsync(bool force = false)
    {
        if (!_isNavigated || _pendingLibraryNavigation != null || ViewModel.Library == null ||
            LibraryContentArea == null || LibraryContentArea.Visibility != Visibility.Visible)
            return;

        // A failed scope-reset load holds an empty, retired viewport.
        // Ordinary letter errors keep Retry without blocking newly exposed rows.
        if (ViewModel.IsLetterJumpViewportBlocked)
        {
            // A new choice or manual input schedules the held range again.
            _forceVisibleRangeLoad |= force;
            return;
        }

        if (ViewModel.IsLetterJumpInProgress || _queuedLetterJumpVersion != 0)
        {
            // Recompute the latest viewport after the jump scrolls (or restores
            // its old cards), without letting this debounce cancel the seek.
            ScheduleVisibleRangeLoad(force);
            return;
        }

        if (ViewModel.TotalCount <= 0)
        {
            // Manual input or a tab return may retire a jump before its reset
            // catalog has any extent. Load initial cards, then fill the actual
            // visible range under the latest navigation/letter authority.
            await ViewModel.EnsureRangeLoadedAsync(0, 0);
            if (ViewModel.TotalCount > 0)
                ScheduleVisibleRangeLoad(force: true);
            return;
        }

        var layout = GetGridLayout();
        var range = GetVisibleItemRange(layout);
        range = ClampRealizedRange(range, layout);
        if (range.EndIndex < range.StartIndex)
            return;

        if (!force &&
            range.StartIndex == _lastRequestedStartIndex &&
            range.EndIndex == _lastRequestedEndIndex)
        {
            return;
        }

        var forward = range.StartIndex >= _lastRequestedStartIndex;
        _libraryReadAheadCts?.Cancel();
        _libraryReadAheadCts?.Dispose();
        var readAhead = _libraryReadAheadCts = new CancellationTokenSource();
        var token = readAhead.Token;
        _lastRequestedStartIndex = range.StartIndex;
        _lastRequestedEndIndex = range.EndIndex;
        var context = _stateSettings.CaptureContext();
        await ViewModel.EnsureRangeLoadedAsync(range.StartIndex, range.EndIndex);
        if (token.IsCancellationRequested || !_isNavigated || !_stateSettings.IsCurrentContext(context)) return;
        _ = WarmLibraryNeighborhoodAsync(range.StartIndex, range.EndIndex, forward, context, token);
    }

    private async Task WarmLibraryNeighborhoodAsync(int start, int end, bool forward, SiloPlayer.Core.Api.ApiRequestContext context, CancellationToken ct)
    {
        try
        {
            // Posters around the range for items already held start downloading at once, even while
            // scrolling; the queue keeps what it has started, so steady scrolling never restarts it.
            QueueArtworkReadAhead(ViewModel.CachedNeighborhood(start, end, forward), context);
            // Visible cards are bound first. The buffer then fills even if the
            // user stops touching the wheel, without adding off-screen XAML.
            await Task.Delay(150, ct);
            await ViewModel.PrefetchAroundAsync(start, end, forward, ct);
            ct.ThrowIfCancellationRequested();
            if (!_isNavigated || !_stateSettings.IsCurrentContext(context)) return;
            QueueArtworkReadAhead(ViewModel.CachedNeighborhood(start, end, forward), context);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { App.SetPerfBreadcrumb($"library read-ahead failed: {ex.GetType().Name}"); }
    }

    private void QueueArtworkReadAhead(IReadOnlyList<MediaItem> items, SiloPlayer.Core.Api.ApiRequestContext context)
    {
        var version = ViewModel.QueryVersion;
        _artworkReadAhead.Replace(items
            .Where(item => !string.IsNullOrWhiteSpace(item.PosterUrl) || !string.IsNullOrWhiteSpace(item.BackdropUrl))
            .Select(item => !string.IsNullOrWhiteSpace(item.PosterUrl)
                ? new LibraryArtworkReadAhead(item.ContentId, "poster", item.PosterUrl!, version, context)
                : new LibraryArtworkReadAhead(item.ContentId, "backdrop", item.BackdropUrl!, version, context)));
    }

    // Runs off the UI thread: reads only plain fields and thread-safe state, never a XAML control.
    // Downloads only; decoding stays with the visible cards, which wait for the scroll to slow.
    private async Task ReadAheadArtworkAsync(LibraryArtworkReadAhead work, CancellationToken ct)
    {
        if (!_isNavigated || work.QueryVersion != ViewModel.QueryVersion || !_stateSettings.IsCurrentContext(work.Context)) return;
        // Keep this worker until a started shared download completes, so the lane stays bounded.
        await App.Services.GetRequiredService<ImageService>().GetImageDiskPathAsync(work.ContentId,
            work.ImageType, work.Url, App.Services.GetRequiredService<HttpClient>(), ct, waitForSharedDownload: true);
    }

    private static int LibraryOverscanRows(int visibleRows, int columns)
    {
        var fitRows = (MaxLibraryOverscanWindowItems / Math.Max(1, columns) - visibleRows) / 2;
        return Math.Max(1, Math.Min(Math.Max(MinLibraryOverscanRows, (visibleRows + 1) / 2), fitRows));
    }

    private (int StartIndex, int EndIndex) GetVisibleItemRange(GridLayoutInfo layout)
    {
        var total = ViewModel.TotalCount;
        if (total <= 0)
            return (0, -1);

        var visibleRows = VirtualGridScrollGate.GetVisibleRowCount(GetLibraryViewportHeight(), layout.RowHeight, _libraryVerticalOffset);
        return VirtualGridScrollGate.GetWindowedItemRange(
            total,
            layout.Columns,
            _currentFirstRow,
            visibleRows,
            LibraryOverscanRows(visibleRows, layout.Columns),
            Math.Max(MaxRealizedLibraryCards, (visibleRows + 2 * LibraryOverscanRows(visibleRows, layout.Columns)) * layout.Columns));
    }

    private (int StartIndex, int EndIndex) ClampRealizedRange(
        (int StartIndex, int EndIndex) range,
        GridLayoutInfo layout)
    {
        var total = ViewModel.TotalCount;
        if (total <= 0 || range.EndIndex < range.StartIndex)
            return range;

        var visibleRows = VirtualGridScrollGate.GetVisibleRowCount(GetLibraryViewportHeight(), layout.RowHeight, _libraryVerticalOffset);
        var maxItems = Math.Max((visibleRows + 2 * LibraryOverscanRows(visibleRows, layout.Columns)) * layout.Columns, MaxRealizedLibraryCards);
        var (startIndex, endIndex) = VirtualGridScrollGate.ClampRealizedItemRange(
            total,
            layout.Columns,
            _currentFirstRow,
            range.StartIndex,
            range.EndIndex,
            maxItems);

        return (startIndex, endIndex);
    }

    private double GetLibraryViewportWidth()
    {
        var padding = LibraryViewportHost?.Padding ?? default;
        return Math.Max(
            (double)Application.Current.Resources["PosterCardWidth"],
            (LibraryScroller?.ViewportWidth > 0 ? LibraryScroller.ViewportWidth :
                (LibraryViewportHost?.ActualWidth ?? 0) - padding.Left - padding.Right) - 16);
    }

    private double GetLibraryViewportHeight()
    {
        // A short native viewport is still authoritative. Inflating it to a
        // poster height prevents exact jumps from reaching the scroll bottom.
        if (LibraryScroller?.ViewportHeight > 0) return LibraryScroller.ViewportHeight;
        var padding = LibraryViewportHost?.Padding ?? default;
        return Math.Max(
            (double)Application.Current.Resources["PosterCardTotalHeight"],
            (LibraryViewportHost?.ActualHeight ?? 0) - padding.Top - padding.Bottom);
    }

    private void PosterSizeSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_settingPosterSize || _posterSizeTimer == null) return;
        _posterSizeTimer.Stop();
        _posterSizeTimer.Start();
    }

    private void ResetPosterSize_Click(object sender, RoutedEventArgs e)
    {
        _posterSizeTimer?.Stop();
        ApplyPosterWidth(null);
        _settingPosterSize = true;
        PosterSizeSlider.Value = GetGridLayout().ItemWidth;
        _settingPosterSize = false;
    }

    private void ApplyPosterWidth(double? width)
    {
        var previousWidth = GetGridLayout().ItemWidth;
        _posterWidthOverride = width;
        ViewModel.GridPosterWidth = width;
        ResizeAudiobookSeriesCards();
        UpdateVirtualGridMetrics();
        QueueRenderVirtualGrid(force: true);
        ScheduleVisibleRangeLoad(force: true);
        // A cursor fixes the artwork width for every page. Only an explicit enlargement
        // past the current size needs a fresh snapshot; keep the mounted cards and scroll.
        if (GetGridLayout().ItemWidth > previousWidth && ViewModel.NeedsWiderGridPosters)
            QueueCatalogContentRefresh(_stateSettings.CaptureContext(), ViewModel.Library?.Id);
        var settings = App.Services.GetRequiredService<SettingsService>();
        var saved = settings.Load();
        saved.LibraryPosterWidth = width;
        settings.Save(saved);
    }

    private GridLayoutInfo GetGridLayout()
    {
        var columnGap = _uiCustomizationService.CardPresentation.PosterSize == "large" ? 16d : 12d;
        var rowGap = columnGap;
        var availableWidth = Math.Max(
            120,
            GetLibraryViewportWidth());
        var breakpointWidth = WebUiViewport.Width(this, ActualWidth);
        var columns = _uiCustomizationService.GetPosterColumnCount(breakpointWidth);
        if (_posterWidthOverride is { } posterWidth)
            columns = LibraryPosterSizing.GetColumnCount(availableWidth, posterWidth);
        columns = Math.Max(1, Math.Min(columns, (int)Math.Floor((availableWidth + columnGap) / (SiloPlayer.Services.UICustomizationService.MinimumGridCardWidth + columnGap))));
        var itemWidth = Math.Max(SiloPlayer.Services.UICustomizationService.MinimumGridCardWidth, (availableWidth - columnGap * (columns - 1)) / columns);
        // Before layout the saved slider target is the best estimate. Once measured, include the space shared by the columns.
        if (_posterWidthOverride.HasValue && LibraryScroller?.ViewportWidth > 0)
            ViewModel.GridPosterWidth = itemWidth;
        var isAudiobook = ViewModel.Library?.Type is "audiobook" or "audiobooks";
        var posterHeight = isAudiobook ? itemWidth : itemWidth * 1.5;
        var captionHeight = _uiCustomizationService.CardCaptionHeight;
        var itemHeight = posterHeight + captionHeight;
        return new GridLayoutInfo(
            Columns: columns,
            AvailableWidth: availableWidth,
            ItemWidth: itemWidth,
            PosterHeight: posterHeight,
            ItemHeight: itemHeight,
            ColumnGap: columnGap,
            RowGap: rowGap);
    }

    private readonly record struct GridLayoutInfo(
        int Columns,
        double AvailableWidth,
        double ItemWidth,
        double PosterHeight,
        double ItemHeight,
        double ColumnGap,
        double RowGap)
    {
        public double RowHeight => ItemHeight + RowGap;
    }

    private void ScrollToTop_Click(object sender, RoutedEventArgs e)
    {
        RetireLetterJumpForManualScroll();
        SetLibraryVerticalOffset(0, force: true);
        ScrollToTopButton.Visibility = Visibility.Collapsed;
        _ = EnsureVisibleRangeLoadedAsync(force: true);
    }

    // ===== Overlay Header (webui: LibraryHeader with glass-on-scroll) =====

    private void UpdateHeaderOverlayMode(bool overlay)
    {
        _overlayMode = overlay;

        // The current WebUI hero bleeds behind its marquee header. Span the
        // recommendations scroller from row zero only while a hero is present.
        Grid.SetRow(RecommendedPanel, overlay ? 0 : 3);
        Grid.SetRowSpan(RecommendedPanel, overlay ? 4 : 1);

        if (overlay)
        {
            // Attach scroll listener for glass transition
            if (!_scrollListenerAttached)
            {
                _scrollListenerAttached = true;
                RecommendedPanel.ViewChanged += RecommendedPanel_ViewChanged;
            }

            // Match WebUI LibraryHeader: evaluate the current scroll position
            // immediately when overlay activates, not only after the next
            // ViewChanged event. This prevents a transparent header over
            // normal content when returning to an already-scrolled hero page.
            ApplyRecommendedHeaderForCurrentScroll();
        }
        else
        {
            // Solid background — normal header
            HeaderGrid.Background = (Microsoft.UI.Xaml.Media.SolidColorBrush)Application.Current.Resources["AppBackgroundBrush"];
            ApplyHeaderPalette(overlay: false, glass: false);
        }
    }

    private void RecommendedPanel_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (!_overlayMode) return;
        ApplyRecommendedHeaderForCurrentScroll();
    }

    private void ApplyRecommendedHeaderForCurrentScroll()
    {
        bool pastThreshold = RecommendedPanel.VerticalOffset > LibraryHeaderGlassThreshold;

        if (pastThreshold)
        {
            // Glass mode: semi-transparent background
            HeaderGrid.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                Windows.UI.Color.FromArgb(0xB8, 0x10, 0x17, 0x22));
            ApplyHeaderPalette(overlay: true, glass: true);
        }
        else
        {
            // Transparent mode: floating over hero
            HeaderGrid.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);
            ApplyHeaderPalette(overlay: true, glass: false);
        }
    }

    private void ApplyHeaderPalette(bool overlay, bool glass)
    {
        var secondary = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SecondaryTextBrush"];
        var tertiary = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TertiaryTextBrush"];
        var primary = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["PrimaryTextBrush"];
        var border = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["BorderBrush"];

        static Microsoft.UI.Xaml.Media.SolidColorBrush Color(byte alpha, byte red, byte green, byte blue) =>
            new(Windows.UI.Color.FromArgb(alpha, red, green, blue));

        static Microsoft.UI.Xaml.Media.Brush Translucent(Microsoft.UI.Xaml.Media.Brush brush, double opacity)
        {
            if (brush is Microsoft.UI.Xaml.Media.SolidColorBrush solid)
            {
                var color = solid.Color;
                return Color((byte)Math.Round(color.A * opacity * solid.Opacity), color.R, color.G, color.B);
            }
            return brush;
        }

        LibraryEyebrowPrefix.Foreground = overlay ? Color(0xB3, 0xFF, 0xFF, 0xFF) : tertiary;
        LibraryEyebrowDivider.Foreground = overlay ? Color(0x73, 0xFF, 0xFF, 0xFF) : tertiary;
        LibraryEyebrowName.Foreground = overlay ? Color(0xEB, 0xFF, 0xFF, 0xFF) : secondary;
        TabBarBorder.Background = overlay ? Color(0x14, 0xFF, 0xFF, 0xFF) : Translucent(primary, 0.06);
        TabBarBorder.BorderBrush = overlay ? Color(0x1A, 0xFF, 0xFF, 0xFF) : Translucent(border, 0.6);
        HeaderDivider.Opacity = overlay && !glass ? 0 : 0.55;

        var tabs = new[] { RecommendedTab, LibraryTab, CollectionsTab };
        foreach (var tab in tabs)
        {
            tab.Foreground = overlay ? Color(0xAD, 0xFF, 0xFF, 0xFF) : Translucent(primary, 0.62);
            tab.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);
            tab.FontSize = 12.48;
            tab.CharacterSpacing = 10;
        }

        var activeTab = _currentTab switch
        {
            "Library" => LibraryTab,
            "Collections" => CollectionsTab,
            _ => RecommendedTab,
        };
        activeTab.Foreground = overlay ? Color(0xFF, 0x0A, 0x0A, 0x0B) : primary;
        activeTab.Background = overlay ? Color(0xEB, 0xFF, 0xFF, 0xFF) : Translucent(primary, 0.12);
        foreach (var tab in tabs)
        {
            // The default WinUI pointer states otherwise add an opaque grey fill.
            tab.Resources["ButtonBackgroundPointerOver"] = tab.Background;
            tab.Resources["ButtonBackgroundPressed"] = tab.Background;
            tab.Resources["ButtonForegroundPointerOver"] = ReferenceEquals(tab, activeTab)
                ? activeTab.Foreground : overlay ? Color(0xFF, 0xFF, 0xFF, 0xFF) : primary;
            tab.Resources["ButtonForegroundPressed"] = tab.Resources["ButtonForegroundPointerOver"];
        }
    }

    private void TabBarBorder_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // CSS clamps rounded-full to half the height. An oversized WinUI
        // corner radius instead distorts the whole border into an ellipse.
        TabBarBorder.CornerRadius = new CornerRadius(e.NewSize.Height / 2);
    }

    private async void Tab_Click(object sender, RoutedEventArgs e)
    {
        if (!_libraryStateApplied || sender is not Button clickedButton || clickedButton.Tag is not string tag)
            return;

        if (tag == _currentTab)
        {
            if (tag == "Library")
            {
                // A deliberate retry is separate from opening the saved tab,
                // which must not repeat a failed policy read in this visit.
                if (_libraryFlagsDirty) await RefreshLibraryFlagsAsync();
                if (_currentAudiobookAxis != "books")
                {
                    await EnsureAudiobookGroupsLoadedAsync();
                    return;
                }
                await EnsureLibraryCatalogLoadedAsync();
                await FillViewportAsync();
            }
            else if (tag == "Collections" && !_collectionsLoaded && !ViewModel.IsCollectionsLoading)
                await LoadCollectionsAsync();
            else if (tag == "Recommended" && (_recommendedCardsAwaitingConfirmation || _recommendedRefreshGate.Activate()))
            {
                QueueRecommendedRefresh();
            }
            return;
        }

        MarkLibraryStateEdited();
        ShowTab(tag);

        if (tag == "Recommended")
        {
            if (!_recommendedLoaded)
                await LoadRecommendationsAsync();
            else if (_recommendedCardsAwaitingConfirmation || _recommendedRefreshGate.Activate())
                QueueRecommendedRefresh();
        }

        if (tag == "Collections" && !_collectionsLoaded && !ViewModel.IsCollectionsLoading)
            await LoadCollectionsAsync();

        if (tag == "Library")
        {
            if (_currentAudiobookAxis != "books")
            {
                await EnsureAudiobookGroupsLoadedAsync();
                return;
            }
            await EnsureLibraryCatalogLoadedAsync();
            await FillViewportAsync();
        }
    }

    private void UpdateLibraryFailure()
    {
        var failed = !string.IsNullOrWhiteSpace(ViewModel.ErrorMessage);
        var nothingLoaded = !ViewModel.HasRenderableContent;
        LibraryLoadFailed.Visibility = failed && nothingLoaded ? Visibility.Visible : Visibility.Collapsed;
        // Hide placeholders without collapsing the scroll extent retained for recovery.
        VirtualGridCanvas.Opacity = failed && nothingLoaded ? 0 : 1;
        LibraryPartialFailure.Visibility = failed && !nothingLoaded ? Visibility.Visible : Visibility.Collapsed;
        if (!failed) return;
        SiloPlayer.Controls.MediaItemCardActions.BindText(LibraryPartialFailureText, "Text", element => element.Text = ViewModel.ErrorFromRefresh
            ? SiloPlayer.Core.Localization.AppStrings.Get("web.library.browse.refreshFailed", fallback: "Couldn't refresh this library.")
            : SiloPlayer.Core.Localization.AppStrings.Get("web.library.browse.someItemsFailed", fallback: "Some items couldn't be loaded."));
    }

    private bool _libraryRetrying;
    private Func<bool>? _retryLetterOwner;

    private void RestoreRetryLetters()
    {
        if (_retryLetterOwner is not { } current) return;
        if (!current() || !string.IsNullOrWhiteSpace(ViewModel.ErrorMessage))
        {
            _retryLetterOwner = null;
            return;
        }
        if (!ViewModel.HasCatalogResult) return;
        _retryLetterOwner = null;
        _ = ViewModel.EnsureLetterIndexAsync();
    }

    private async void LibraryRetry_Click(object sender, RoutedEventArgs e)
    {
        // One press, one read.
        if (_libraryRetrying || !_isNavigated || ViewModel.Library is not { } library || _currentTab != "Library" ||
            string.IsNullOrWhiteSpace(ViewModel.ErrorMessage)) return;
        var visit = _libraryVisit;
        var context = _stateSettings.CaptureContext();
        bool Current() => _isNavigated && visit == _libraryVisit && _stateSettings.IsCurrentContext(context) &&
            ViewModel.Library?.Id == library.Id && _currentTab == "Library" && _currentAudiobookAxis == "books";
        _libraryRetrying = true;
        try
        {
            if (ViewModel.TotalCount <= 0)
            {
                _libraryCatalogLoaded = false;
                var initialLoad = EnsureLibraryCatalogLoadedAsync();
                var initialQuery = ViewModel.QueryVersion;
                await initialLoad;
                if (Current() && initialQuery == ViewModel.QueryVersion && _libraryCatalogLoaded && string.IsNullOrWhiteSpace(ViewModel.ErrorMessage))
                    await FillViewportAsync();
                return;
            }

            var query = ViewModel.QueryVersion;
            ViewModel.DismissError();
            // Scrolling can replace this read after a failed catch-up retired the index.
            // Let the first successful window for this retry restore it, whichever read wins.
            _retryLetterOwner = () => Current() && query == ViewModel.QueryVersion;
            await EnsureVisibleRangeLoadedAsync(force: true);
            if (!Current() || query != ViewModel.QueryVersion) return;
            // Read-ahead can satisfy this range without raising WindowLoaded.
            QueueRenderVirtualGrid(force: true);
            RestoreRetryLetters();
        }
        finally { _libraryRetrying = false; }
    }

    private void UpdateLibraryCatalogLoaded()
    {
        if (ViewModel.HasCatalogResult)
            _libraryCatalogLoaded = _isNavigated && ViewModel.Library is not null && string.IsNullOrWhiteSpace(ViewModel.ErrorMessage);
        else
            _libraryCatalogLoaded = false;
    }

    private async Task EnsureLibraryCatalogLoadedAsync()
    {
        using var timing = LibraryPerformanceTrace.Measure("library-open");
        // Revalidate pending policy changes, even while this visit's catalog is cached.
        // A read this visit already reported as failed is not repeated here.
        if (_libraryFlagsDirty && _libraryFlagsAttemptedVisit != _libraryFlagsVisit)
            await RefreshLibraryFlagsAsync();
        if (!_isNavigated || ViewModel.Library is null) return;
        if (_libraryCatalogLoaded)
        {
            // Leaving for an item detail may have canceled optional filters
            // before they arrived, even though the cards are already cached.
            if (FiltersSheet.IsOpen) _ = ViewModel.EnsureFiltersLoadedAsync();
            _ = ViewModel.EnsureLetterIndexAsync();
            WakeCatalogContentRefresh();
            return;
        }

        BuildLibrarySkeletons();
        LibrarySkeletonScroll.Visibility = Visibility.Visible;
        var overlayWarmup = App.Services.GetRequiredService<global::SiloPlayer.Services.CardOverlayService>().EnsureLoadedAsync();
        try
        {
            var visit = _libraryVisit;
            var load = ViewModel.LoadCommand.ExecuteAsync(null);
            var query = ViewModel.QueryVersion;
            await load;
            try { await overlayWarmup; } catch { }
            if (_isNavigated && visit == _libraryVisit && query == ViewModel.QueryVersion)
                UpdateLibraryCatalogLoaded();
        }
        finally
        {
            LibrarySkeletonScroll.Visibility = Visibility.Collapsed;
            WakeCatalogContentRefresh();
        }
    }

    private void BuildLibrarySkeletons()
    {
        LibrarySkeletonHost.Children.Clear();
        var layout = GetGridLayout();
        for (var index = 0; index < 24; index++)
        {
            var skeleton = new StackPanel { Width = layout.ItemWidth, Spacing = 8 };
            skeleton.Children.Add(new Border
            {
                Width = layout.ItemWidth,
                Height = layout.PosterHeight,
                CornerRadius = new CornerRadius(8),
                Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SurfaceBrush"],
            });
            skeleton.Children.Add(new Border
            {
                Width = layout.ItemWidth * 0.75,
                Height = 16,
                CornerRadius = new CornerRadius(4),
                Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SurfaceBrush"],
                HorizontalAlignment = HorizontalAlignment.Left,
            });
            LibrarySkeletonHost.Children.Add(skeleton);
        }
    }

    private void ResetRecommendedContent()
    {
        _recommendedCardsAwaitingConfirmation = false;
        RecommendedPanel.IsHitTestVisible = true;
        _recommendationsVersion++;
        CancelRecommendedRefresh();
        _recommendationsLoadCts?.Cancel();
        _recommendationsLoadCts?.Dispose();
        _recommendationsLoadCts = null;
        _recommendationsLoading = false;

        RecommendedHeroCarousel.ItemsSource = null;
        RecommendedHeroCarousel.Visibility = Visibility.Collapsed;
        RecommendedNowListeningHero.Visibility = Visibility.Collapsed;
        RecommendedHeroSkeleton.Visibility = Visibility.Collapsed;
        RecommendedLoading.IsActive = false;
        RecommendedLoading.Visibility = Visibility.Collapsed;

        for (int i = RecommendedSectionsPanel.Children.Count - 1; i >= 0; i--)
        {
            if (RecommendedSectionsPanel.Children[i] is SectionRow)
                RecommendedSectionsPanel.Children.RemoveAt(i);
        }

        _recommendedSections.Clear();
        _rawRecommendedSections.Clear();
        _recommendedLayoutOrder = [];
        _recommendedAvoidTypes.Clear();
        _recommendedRows.Clear();
        _recommendedHeroSection = null;
        _recommendedHeroRestRow = null;
        _recommendedRefreshGate.Reset();

        _recommendedRowsContext = null;
        _recommendedLoaded = false;
    }

    private void CancelIncompleteRecommendedContent()
    {
        if (!_recommendationsLoading)
            return;

        ResetRecommendedContent();
    }

    private async Task LoadRecommendationsAsync()
    {
        var version = ++_recommendationsVersion;
        _recommendationsLoadCts?.Cancel();
        _recommendationsLoadCts?.Dispose();
        var loadCts = new CancellationTokenSource();
        _recommendationsLoadCts = loadCts;
        var cancellationToken = loadCts.Token;
        _recommendationsLoading = true;
        _recommendedLoaded = true;
        _recommendedRowsContext = _stateSettings.CaptureContext();
        // Current WebUI leaves this region empty while the layout request is
        // pending, then renders per-slot skeletons once the layout arrives.
        RecommendedLoading.IsActive = false;
        RecommendedLoading.Visibility = Visibility.Collapsed;
        RecommendedErrorPanel.Visibility = Visibility.Collapsed;
        RecommendedHeroCarousel.Visibility = Visibility.Collapsed;
        RecommendedNowListeningHero.Visibility = Visibility.Collapsed;
        RecommendedHeroSkeleton.Visibility = Visibility.Collapsed;
        UpdateHeaderOverlayMode(false);

        // Clear any previous section rows (keep loading ring, error text, hero carousel)
        for (int i = RecommendedSectionsPanel.Children.Count - 1; i >= 0; i--)
        {
            if (RecommendedSectionsPanel.Children[i] is SectionRow)
                RecommendedSectionsPanel.Children.RemoveAt(i);
        }

        try
        {
            var catalogApi = App.Services.GetRequiredService<CatalogApi>();
            var libraryId = ViewModel.Library?.Id ?? 0;
            RecommendedHeroCarousel.LibraryId = RecommendedNowListeningHero.LibraryId = libraryId;
            var layoutResponse = await catalogApi.GetLibraryLayoutAsync(libraryId, cancellationToken);
            if (version != _recommendationsVersion || _currentTab != "Recommended")
                return;

            RecommendedLoading.IsActive = false;
            RecommendedLoading.Visibility = Visibility.Collapsed;

            if (layoutResponse.Sections.Count == 0)
            {
                await LoadPinnedCollectionRowsAsync(catalogApi, libraryId, version, cancellationToken);
                return;
            }

            var heroLayout = layoutResponse.Sections.FirstOrDefault(section => section.Featured);
            if (heroLayout != null)
                RecommendedHeroSkeleton.Visibility = Visibility.Visible;

            _recommendedSections.Clear();
            _rawRecommendedSections.Clear();
            _recommendedLayoutOrder = layoutResponse.Sections;
            _recommendedRows.Clear();
            _recommendedHeroSection = null;
            _recommendedHeroRestRow = null;
            foreach (var layout in layoutResponse.Sections.Where(section => !ReferenceEquals(section, heroLayout)))
            {
                var placeholder = ToLoadingSection(layout);
                var row = CreateLibrarySectionRow(placeholder, libraryId);
                _recommendedSections.Add(placeholder);
                _recommendedRows[layout.Id] = row;
                RecommendedSectionsPanel.Children.Add(row);
            }

            _ = LoadRecommendedRecipeTypesAsync(version, libraryId, cancellationToken);
            // Multiple rows can arrive in the same dispatcher turn. Publish them
            // together without holding a request slot or waiting for slow rows.
            Task? projection = null;
            async Task PublishRowsAsync()
            {
                await Task.Yield();
                projection = null;
                if (version != _recommendationsVersion || _currentTab != "Recommended" || cancellationToken.IsCancellationRequested) return;
                try { ApplyRecommendedProjection(libraryId); }
                catch (Exception error)
                {
                    // One failed presentation must not fail every task sharing this
                    // publication or prevent pinned collections from being loaded.
                    LocalLog.AppendException("library_recommended_refresh.txt", error, "publish_rows");
                    RecommendedHeroSkeleton.Visibility = Visibility.Collapsed;
                    MediaItemCardActions.BindText(RecommendedError, "Text", element => element.Text =
                        SiloPlayer.Core.Localization.AppStrings.Get("web.library.recommended.loadFailed"));
                    RecommendedErrorPanel.Visibility = Visibility.Visible;
                }
            }
            using var gate = new SemaphoreSlim(4, 4);
            var tasks = layoutResponse.Sections.Select(async layout =>
            {
                await gate.WaitAsync(cancellationToken);
                Task? publish = null;
                try
                {
                    var response = await catalogApi.GetLibrarySectionItemsAsync(libraryId, layout.Id, cancellationToken, ReferenceEquals(layout, heroLayout));
                    if (version != _recommendationsVersion || _currentTab != "Recommended") return;
                    var section = response.Section ?? ToLoadingSection(layout);
                    section.LoadCompleted = true;
                    section.LoadFailed = false;
                    _rawRecommendedSections[layout.Id] = HomeSectionDedupe.Snapshot(section);
                    publish = projection ??= PublishRowsAsync();
                }
                catch
                {
                    if (version != _recommendationsVersion || _currentTab != "Recommended") return;
                    if (ReferenceEquals(layout, heroLayout))
                    {
                        RecommendedHeroSkeleton.Visibility = Visibility.Collapsed;
                        SiloPlayer.Controls.MediaItemCardActions.BindText(RecommendedError, "Text", element => element.Text = SiloPlayer.Core.Localization.AppStrings.Get("web.library.recommended.heroFailed", fallback: "The featured section could not be loaded right now."));
                        RecommendedErrorPanel.Visibility = Visibility.Visible;
                        return;
                    }

                    if (_recommendedRows.TryGetValue(layout.Id, out var row))
                    {
                        var failed = ToLoadingSection(layout);
                        failed.LoadFailed = true;
                        failed.LoadCompleted = true;
                        _rawRecommendedSections[layout.Id] = failed;
                        publish = projection ??= PublishRowsAsync();
                    }
                }
                finally
                {
                    gate.Release();
                }
                if (publish != null) await publish;
            });

            await Task.WhenAll(tasks);
            if (version == _recommendationsVersion && _currentTab == "Recommended")
                await LoadPinnedCollectionRowsAsync(catalogApi, libraryId, version, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Leaving the tab or page cancels incomplete discovery work. A
            // completed recommendation surface is retained for instant return.
        }
        catch (Exception ex)
        {
            if (version != _recommendationsVersion)
                return;

            RecommendedLoading.IsActive = false;
            RecommendedLoading.Visibility = Visibility.Collapsed;
            RecommendedHeroSkeleton.Visibility = Visibility.Collapsed;
            SiloPlayer.Controls.MediaItemCardActions.BindText(RecommendedError, "Text", element => element.Text = SiloPlayer.Controls.MediaItemCardActions.Problem(ex, SiloPlayer.Core.Localization.AppStrings.Get("web.library.recommended.loadFailed")));
            RecommendedErrorPanel.Visibility = Visibility.Visible;
        }
        finally
        {
            if (ReferenceEquals(_recommendationsLoadCts, loadCts))
            {
                _recommendationsLoadCts.Dispose();
                _recommendationsLoadCts = null;
                _recommendationsLoading = false;
            }
        }
    }

    private async Task<bool> RefreshRecommendationsInPlaceAsync(CancellationToken cancellationToken)
    {
        var libraryId = ViewModel.Library?.Id ?? 0;
        if (libraryId <= 0 || !_recommendedLoaded || _currentTab != "Recommended")
            return true;

        var version = _recommendationsVersion;
        var context = _stateSettings.CaptureContext();
        var confirming = _recommendedCardsAwaitingConfirmation;
        try
        {
            var catalogApi = App.Services.GetRequiredService<CatalogApi>();
            var layoutResponse = await catalogApi.GetLibraryLayoutAsync(libraryId, cancellationToken);
            if (version != _recommendationsVersion || !_stateSettings.IsCurrentContext(context) || _currentTab != "Recommended")
                return true;

            var heroLayout = layoutResponse.Sections.FirstOrDefault(section => section.Featured);
            using var gate = new SemaphoreSlim(4, 4);
            var sectionTasks = layoutResponse.Sections.Select(async layout =>
            {
                await gate.WaitAsync(cancellationToken);
                try
                {
                    var response = await catalogApi.GetLibrarySectionItemsAsync(
                        libraryId,
                        layout.Id,
                        cancellationToken,
                        ReferenceEquals(layout, heroLayout));
                    return (Layout: layout, Section: response.Section, Failed: false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    LocalLog.AppendLine(
                        "library_recommended_refresh.txt",
                        $"section={layout.Id} | {ex.GetType().Name}: {ex.Message}");
                    return (Layout: layout, Section: (HomeSectionWithItems?)null, Failed: true);
                }
                finally
                {
                    gate.Release();
                }
            }).ToArray();

            var results = await Task.WhenAll(sectionTasks);
            if (version != _recommendationsVersion
                || !_stateSettings.IsCurrentContext(context)
                || cancellationToken.IsCancellationRequested
                || !_isNavigated
                || _currentTab != "Recommended")
            {
                return true;
            }

            var heroFailed = heroLayout != null && results.Any(result => result.Failed && ReferenceEquals(result.Layout, heroLayout));
            if (confirming)
            {
                // Pinned rows are outside the layout/raw-section map. Retire those
                // old cards too, and reload them under this refresh's authority.
                foreach (var row in RecommendedSectionsPanel.Children.OfType<SectionRow>()
                    .Where(row => !_recommendedRows.ContainsValue(row) && !ReferenceEquals(row, _recommendedHeroRestRow)).ToList())
                    RecommendedSectionsPanel.Children.Remove(row);
                // A failed section becomes a failed placeholder below, as on the
                // initial load; only its old cards are dropped, not the whole surface.
                _rawRecommendedSections.Clear();
                // A failed hero keeps its mounted cards in the projection, so retire them here.
                if (heroFailed) ApplyRefreshedRecommendedHero(null, null, false, libraryId);
            }
            _recommendedLayoutOrder = layoutResponse.Sections;
            var activeIds = _recommendedLayoutOrder.Select(section => section.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var staleId in _rawRecommendedSections.Keys.Where(id => !activeIds.Contains(id)).ToList())
                _rawRecommendedSections.Remove(staleId);
            foreach (var result in results)
            {
                if (result.Section != null)
                {
                    result.Section.LoadCompleted = true;
                    result.Section.LoadFailed = false;
                    _rawRecommendedSections[result.Layout.Id] = HomeSectionDedupe.Snapshot(result.Section);
                }
                else if (!_rawRecommendedSections.ContainsKey(result.Layout.Id))
                {
                    var failed = ToLoadingSection(result.Layout);
                    failed.LoadFailed = result.Failed;
                    failed.LoadCompleted = true;
                    _rawRecommendedSections[result.Layout.Id] = failed;
                }
            }
            ApplyRecommendedProjection(libraryId);
            if (confirming)
            {
                await LoadPinnedCollectionRowsAsync(catalogApi, libraryId, version, cancellationToken);
                if (version != _recommendationsVersion || !_stateSettings.IsCurrentContext(context) ||
                    cancellationToken.IsCancellationRequested || !_isNavigated || _currentTab != "Recommended")
                    return false;
                _recommendedRowsContext = context;
                ConfirmRecommendedRows();
            }
            // This read replaced the layout, so an earlier load failure no longer applies.
            if (heroFailed && _recommendedHeroSection is null)
            {
                RecommendedHeroSkeleton.Visibility = Visibility.Collapsed;
                SiloPlayer.Controls.MediaItemCardActions.BindText(RecommendedError, "Text", element => element.Text = SiloPlayer.Core.Localization.AppStrings.Get("web.library.recommended.heroFailed", fallback: "The featured section could not be loaded right now."));
                RecommendedErrorPanel.Visibility = Visibility.Visible;
            }
            else
            {
                RecommendedError.Text = "";
                RecommendedErrorPanel.Visibility = Visibility.Collapsed;
            }
            _ = LoadRecommendedRecipeTypesAsync(version, libraryId, cancellationToken);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // A newer refresh or navigation superseded this work.
            return false;
        }
        catch (Exception ex)
        {
            // Ordinary media refreshes may retain their surface, but transport
            // catch-up cannot fall back to content whose access is unconfirmed.
            if (version == _recommendationsVersion && _stateSettings.IsCurrentContext(context))
                FailUnconfirmedRecommendedRows();
            LocalLog.AppendLine(
                "library_recommended_refresh.txt",
                $"layout | {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private async Task LoadRecommendedRecipeTypesAsync(int version, int libraryId, CancellationToken ct)
    {
        try
        {
            var recipes = await App.Services.GetRequiredService<SettingsApi>().GetRecipeCatalogAsync(ct);
            if (ct.IsCancellationRequested || version != _recommendationsVersion || _currentTab != "Recommended") return;
            _recommendedAvoidTypes = HomeSectionDedupe.AvoidTypes(recipes);
            ApplyRecommendedProjection(libraryId);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            LocalLog.AppendLine("library_recommended_refresh.txt", $"recipe_catalog | {ex.GetType().Name}");
        }
    }

    private void ApplyRecommendedProjection(int libraryId)
    {
        var projected = HomeSectionDedupe.Project(_recommendedLayoutOrder, _rawRecommendedSections, _recommendedAvoidTypes);
        var heroLayout = _recommendedLayoutOrder.FirstOrDefault(section => section.Featured);
        if (heroLayout == null)
            ApplyRefreshedRecommendedHero(null, null, false, libraryId);
        else if (projected.TryGetValue(heroLayout.Id, out var hero))
            ApplyRefreshedRecommendedHero(heroLayout, hero, hero.LoadFailed, libraryId);

        var previousMetadata = _recommendedSections.ToDictionary(section => section.Id, SectionMetadata);
        var incoming = _recommendedLayoutOrder.Where(layout => layout.Id != heroLayout?.Id)
            .Select(layout => projected.TryGetValue(layout.Id, out var section)
                ? HomeSectionDedupe.Snapshot(section) : ToLoadingSection(layout))
            .Where(section => !section.LoadCompleted || section.LoadFailed || section.Items.Count > 0)
            .ToList();
        HomeSectionCollectionReconciler.Apply(_recommendedSections, incoming);
        var metadataChanged = _recommendedSections.Where(section => previousMetadata.TryGetValue(section.Id, out var previous)
            && previous != SectionMetadata(section)).Select(section => section.Id).ToHashSet(StringComparer.Ordinal);
        ApplyRecommendedRows(libraryId, metadataChanged);
    }

    private static (string, string, int, int, bool, bool) SectionMetadata(HomeSectionWithItems section) =>
        (section.Title, section.SectionType, section.ItemLimit, section.TotalCount, section.LoadFailed, section.LoadCompleted);

    public async Task RefreshLocalizedContentAsync()
    {
        CancelRecommendedRefresh();
        _recommendationsLoadCts?.Cancel();
        _recommendationsLoadCts?.Dispose();
        _recommendationsLoadCts = null;
        _recommendationsLoading = false;
        ++_recommendationsVersion;
        if (!_isNavigated || ViewModel.Library == null) return;
        if (_currentTab == "Recommended")
        {
            if (_recommendedLoaded)
                await RefreshRecommendationsInPlaceAsync(CancellationToken.None);
            else
                await LoadRecommendationsAsync();
        }
        else if (_currentTab == "Library")
            await ViewModel.LoadCommand.ExecuteAsync(null);
        else if (_currentTab == "Collections")
            await LoadCollectionsAsync();
    }

    private void ApplyRefreshedRecommendedHero(
        HomeSection? layout,
        HomeSectionWithItems? incoming,
        bool failed,
        int libraryId)
    {
        RecommendedHeroCarousel.LibraryId = RecommendedNowListeningHero.LibraryId = libraryId;
        if (failed)
            return;

        if (layout == null || incoming == null || incoming.Items.Count == 0)
        {
            _recommendedHeroSection = null;
            RecommendedHeroCarousel.ItemsSource = null;
            RecommendedHeroCarousel.Visibility = Visibility.Collapsed;
            RecommendedNowListeningHero.Visibility = Visibility.Collapsed;
            RemoveRecommendedHeroRestRow();
            UpdateHeaderOverlayMode(false);
            return;
        }

        incoming.LoadCompleted = true;
        if (_recommendedHeroSection != null
            && string.Equals(_recommendedHeroSection.Id, incoming.Id, StringComparison.Ordinal))
        {
            HomeSectionReconciler.Apply(_recommendedHeroSection, incoming);
        }
        else
        {
            _recommendedHeroSection = HomeSectionDedupe.Snapshot(incoming);
        }

        var hero = _recommendedHeroSection;
        var isAudiobook = ViewModel.Library?.Type is "audiobook" or "audiobooks";
        if (isAudiobook && hero.SectionType == "continue_watching")
        {
            RecommendedHeroCarousel.ItemsSource = null;
            RecommendedHeroCarousel.Visibility = Visibility.Collapsed;
            RecommendedNowListeningHero.Bind(hero.Items[0]);
            RecommendedNowListeningHero.Visibility = Visibility.Visible;
            ApplyRecommendedHeroRestRow(hero, libraryId);
        }
        else
        {
            RecommendedNowListeningHero.Visibility = Visibility.Collapsed;
            RemoveRecommendedHeroRestRow();
            if (!HomeSectionReconciler.IsHeroSnapshotCurrent(
                    RecommendedHeroCarousel.ItemsSource,
                    hero.Items,
                    hero.ItemLimit))
            {
                var limit = hero.ItemLimit > 0 ? hero.ItemLimit : hero.Items.Count;
                RecommendedHeroCarousel.ItemsSource = hero.Items.Take(limit).ToList();
            }
            RecommendedHeroCarousel.Visibility = Visibility.Visible;
        }

        RecommendedHeroSkeleton.Visibility = Visibility.Collapsed;
        RecommendedErrorPanel.Visibility = Visibility.Collapsed;
        UpdateHeaderOverlayMode(true);
    }

    private void ApplyRecommendedHeroRestRow(HomeSectionWithItems hero, int libraryId)
    {
        if (hero.Items.Count <= 1)
        {
            RemoveRecommendedHeroRestRow();
            return;
        }

        var rest = new HomeSectionWithItems
        {
            Id = $"{hero.Id}-rest",
            SectionType = "continue_listening",
            Title = hero.Title,
            TitleKey = hero.TitleKey,
            TitleArgs = SiloPlayer.Core.Localization.SectionTitles.CopyArguments(hero.TitleArgs),
            KeyedTitle = hero.KeyedTitle,
            ItemLimit = hero.Items.Count - 1,
            TotalCount = hero.Items.Count - 1,
            LoadCompleted = true,
            Items = new ObservableCollection<MediaItem>(hero.Items.Skip(1)),
        };

        if (_recommendedHeroRestRow?.Section != null)
        {
            var change = HomeSectionReconciler.Apply(_recommendedHeroRestRow.Section, rest);
            ConfigureLibrarySectionRow(_recommendedHeroRestRow, _recommendedHeroRestRow.Section, libraryId);
            if ((change & HomeSectionChange.Metadata) != 0)
            {
                var mounted = _recommendedHeroRestRow.Section;
                _recommendedHeroRestRow.Section = null;
                _recommendedHeroRestRow.Section = mounted;
            }
            return;
        }

        _recommendedHeroRestRow = CreateLibrarySectionRow(rest, libraryId);
        var firstRowIndex = FindFirstRecommendedRowIndex();
        RecommendedSectionsPanel.Children.Insert(firstRowIndex, _recommendedHeroRestRow);
    }

    private void RemoveRecommendedHeroRestRow()
    {
        if (_recommendedHeroRestRow == null) return;
        RecommendedSectionsPanel.Children.Remove(_recommendedHeroRestRow);
        _recommendedHeroRestRow = null;
    }

    private void ApplyRecommendedRows(int libraryId, IReadOnlySet<string>? changedMetadata = null)
    {
        var activeIds = _recommendedSections.Select(section => section.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var staleId in _recommendedRows.Keys.Where(id => !activeIds.Contains(id)).ToList())
        {
            RecommendedSectionsPanel.Children.Remove(_recommendedRows[staleId]);
            _recommendedRows.Remove(staleId);
        }

        foreach (var section in _recommendedSections)
        {
            if (!_recommendedRows.TryGetValue(section.Id, out var row))
            {
                row = CreateLibrarySectionRow(section, libraryId);
                _recommendedRows[section.Id] = row;
                RecommendedSectionsPanel.Children.Add(row);
            }
            else
            {
                ConfigureLibrarySectionRow(row, section, libraryId);
                if (!ReferenceEquals(row.Section, section) || changedMetadata?.Contains(section.Id) == true)
                {
                    row.Section = null;
                    row.Section = section;
                }
            }
        }

        var firstIndex = FindFirstRecommendedRowIndex();
        for (var index = 0; index < _recommendedSections.Count; index++)
        {
            var row = _recommendedRows[_recommendedSections[index].Id];
            var currentIndex = RecommendedSectionsPanel.Children.IndexOf(row);
            var targetIndex = Math.Min(firstIndex + index, RecommendedSectionsPanel.Children.Count - 1);
            if (currentIndex == targetIndex) continue;

            RecommendedSectionsPanel.Children.Remove(row);
            targetIndex = Math.Min(firstIndex + index, RecommendedSectionsPanel.Children.Count);
            RecommendedSectionsPanel.Children.Insert(targetIndex, row);
        }
    }

    private int FindFirstRecommendedRowIndex()
    {
        var first = int.MaxValue;
        foreach (var row in _recommendedRows.Values)
        {
            var index = RecommendedSectionsPanel.Children.IndexOf(row);
            if (index >= 0) first = Math.Min(first, index);
        }

        if (first != int.MaxValue)
            return first;

        for (var index = 0; index < RecommendedSectionsPanel.Children.Count; index++)
        {
            if (RecommendedSectionsPanel.Children[index] is SectionRow row
                && !ReferenceEquals(row, _recommendedHeroRestRow))
            {
                return index;
            }
        }

        return RecommendedSectionsPanel.Children.Count;
    }

    private static HomeSectionWithItems ToLoadingSection(HomeSection layout) => new()
    {
        Id = layout.Id,
        SectionType = layout.SectionType,
        Title = layout.Title,
        TitleKey = layout.TitleKey,
        TitleArgs = SiloPlayer.Core.Localization.SectionTitles.CopyArguments(layout.TitleArgs),
        KeyedTitle = layout.KeyedTitle,
        Featured = layout.Featured,
        ItemLimit = layout.ItemLimit,
        IsCustom = layout.IsCustom,
        Customized = layout.Customized,
    };

    private SectionRow CreateLibrarySectionRow(HomeSectionWithItems section, int libraryId)
    {
        var row = new SectionRow { LibraryId = libraryId };
        ConfigureLibrarySectionRow(row, section, libraryId);
        row.Section = section;
        return row;
    }

    private void ConfigureLibrarySectionRow(SectionRow row, HomeSectionWithItems section, int libraryId)
    {
        row.OnRetry = ignored => { _ = RetryLibrarySectionAsync(row, section.Id, libraryId); };
        row.UseSectionBrowseLinks = true;
        row.OnViewAll = () => App.Services.GetRequiredService<NavigationService>().Navigate<CatalogPage>(new CatalogNavigation(
                Source: "section",
                Title: section.Title,
                Scope: "library",
                SectionId: section.Id,
                LibraryId: libraryId,
                TitleKey: section.TitleKey, TitleArgs: SectionTitles.CopyArguments(section.TitleArgs), KeyedTitle: section.KeyedTitle));
    }

    private async Task RetryLibrarySectionAsync(SectionRow row, string sectionId, int libraryId)
    {
        var version = _recommendationsVersion;
        var placeholder = row.Section;
        if (placeholder == null) return;
        placeholder.LoadFailed = false;
        row.Section = null;
        row.Section = placeholder;
        try
        {
            var response = await App.Services.GetRequiredService<CatalogApi>()
                .GetLibrarySectionItemsAsync(libraryId, sectionId);
            if (version != _recommendationsVersion || _currentTab != "Recommended" || !_isNavigated) return;
            var completed = response.Section ?? HomeSectionDedupe.Snapshot(placeholder);
            completed.LoadFailed = false;
            completed.LoadCompleted = true;
            _rawRecommendedSections[sectionId] = HomeSectionDedupe.Snapshot(completed);
            ApplyRecommendedProjection(libraryId);
        }
        catch
        {
            if (version != _recommendationsVersion || _currentTab != "Recommended" || !_isNavigated) return;
            placeholder.LoadFailed = true;
            row.Section = null;
            row.Section = placeholder;
        }
    }

    private long _pinRowsRequest;

    private async Task LoadPinnedCollectionRowsAsync(CatalogApi catalogApi, int libraryId, int version, CancellationToken cancellationToken)
    {
        if (App.MainWindowInstance is not { } window) return;
        var request = ++_pinRowsRequest;
        var context = catalogApi.CaptureContext();
        bool Current() => request == _pinRowsRequest && version == _recommendationsVersion && _isNavigated &&
            _currentTab == "Recommended" && ViewModel.Library?.Id == libraryId && !cancellationToken.IsCancellationRequested &&
            catalogApi.IsCurrentContext(context);
        if (!Current()) return;
        var pins = window.GetSidebarPins(libraryId, "collection");
        var rows = new Dictionary<string, SectionRow>(StringComparer.Ordinal);
        foreach (var row in RecommendedSectionsPanel.Children.OfType<SectionRow>().ToList())
        {
            if (row.Tag is not ValueTuple<string, string> previous || row.Section?.Id != $"pinned-collection-{previous.Item1}") continue;
            if (!pins.Any(pin => pin.Id == previous.Item1) || !rows.TryAdd(previous.Item1, row))
                RecommendedSectionsPanel.Children.Remove(row);
        }
        // Layout rows can change while a collection is loading. Insert before the remaining pinned rows.
        foreach (var pin in pins)
        {
            if (rows.Remove(pin.Id, out var existing))
            {
                if (!pin.Equals(existing.Tag) && existing.Section is { } mounted)
                {
                    existing.Tag = pin;
                    mounted.Title = catalogApi.ResolvePinLabel(libraryId, "collection", pin.Id, pin.Label);
                    existing.RefreshTitle();
                }
                var index = RecommendedSectionsPanel.Children.Count - rows.Count - 1;
                if (RecommendedSectionsPanel.Children.IndexOf(existing) != index)
                {
                    RecommendedSectionsPanel.Children.Remove(existing);
                    RecommendedSectionsPanel.Children.Insert(index, existing);
                }
                continue;
            }
            try
            {
                var response = await catalogApi.GetLibraryCollectionItemsAsync(libraryId, pin.Id, cancellationToken);
                if (!Current()) return;
                if (!pins.SequenceEqual(window.GetSidebarPins(libraryId, "collection"))) break;
                if (response.Items.Count == 0) continue;
                var section = new HomeSectionWithItems
                {
                    Id = $"pinned-collection-{pin.Id}",
                    SectionType = "collection",
                    Title = catalogApi.ResolvePinLabel(libraryId, "collection", pin.Id, pin.Label),
                    ItemLimit = response.Items.Count,
                    TotalCount = response.Total,
                    Items = new System.Collections.ObjectModel.ObservableCollection<MediaItem>(response.Items),
                };
                var row = new SectionRow { Section = section, Tag = pin };
                row.OnViewAll = () => App.Services.GetRequiredService<NavigationService>()
                    .Navigate<CollectionBrowsePage>(new CollectionBrowsePage.NavArgs
                    {
                        CollectionId = pin.Id,
                        Title = section.Title,
                        Subtitle = ViewModel.Library?.Name,
                        LibraryId = libraryId,
                    });
                RecommendedSectionsPanel.Children.Insert(RecommendedSectionsPanel.Children.Count - rows.Count, row);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
            catch { if (!Current()) return; }
        }
        if (Current() && !pins.SequenceEqual(window.GetSidebarPins(libraryId, "collection")))
            await LoadPinnedCollectionRowsAsync(catalogApi, libraryId, version, cancellationToken);
    }

    public void RefreshPinnedCollectionTitles()
    {
        if (!_isNavigated || ViewModel.Library is not { } library) return;
        var catalog = App.Services.GetRequiredService<CatalogApi>();
        foreach (var row in RecommendedSectionsPanel.Children.OfType<SectionRow>())
        {
            if (row.Section is not { } section || !section.Id.StartsWith("pinned-collection-", StringComparison.Ordinal) ||
                row.Tag is not ValueTuple<string, string> pin) continue;
            section.Title = catalog.ResolvePinLabel(library.Id, "collection", pin.Item1, pin.Item2);
            row.RefreshTitle();
        }
    }

    private async void RecommendedRetry_Click(object sender, RoutedEventArgs e)
    {
        _recommendedLoaded = false;
        await LoadRecommendationsAsync();
    }

    // ===== Collections Tab =====

    private bool HasCollectionCards => CollectionSectionsHost.Children.Count > 0;
    private double? _departedCollectionOffset;
    private CollectionAllowance? _collectionAllowance;
    /// <summary>Official #5951: what this load of the Collections tab may offer the acting profile to allow for limited profiles.</summary>
    private CollectionAllowance CollectionAllowanceForTab()
    {
        if (_collectionAllowance != null) return _collectionAllowance;
        CollectionAllowance? created = null;
        created = new CollectionAllowance(this, () => IsLoaded && ReferenceEquals(_collectionAllowance, created));
        return _collectionAllowance = created;
    }

    private void ResetCollections()
    {
        _departedCollectionOffset = null;
        _collectionsLoaded = false;
        ViewModel.ResetCollections();
        _collectionAllowance?.Dispose(); _collectionAllowance = null;
        RetireCollectionCardGrids();
        CollectionSectionsHost.Children.Clear();
        CollectionsHeader.Visibility = CollectionSectionsHost.Visibility = Visibility.Collapsed;
        CollectionsErrorPanel.Visibility = CollectionsEmptyCard.Visibility = CollectionsSkeletonHost.Visibility = Visibility.Collapsed;
    }

    private async Task LoadCollectionsAsync()
    {
        using var timing = LibraryPerformanceTrace.Measure("library-collections");
        var visit = _stateVisit;
        if (_activeLibraryId is not { } libraryId || _stateIdentity is not { } owner ||
            !IsLibraryStateVisitCurrent(visit, owner, libraryId)) return;
        _collectionsLoaded = false;
        CollectionsErrorPanel.Visibility = CollectionsEmptyCard.Visibility = Visibility.Collapsed;
        // ResetCollections clears retired owners. Keep this owner's cards until a replacement succeeds.
        if (!HasCollectionCards)
        {
            BuildCollectionSkeletons();
            CollectionsSkeletonHost.Visibility = Visibility.Visible;
        }

        var load = ViewModel.LoadCollectionsCommand.ExecuteAsync(null);
        await load;
        if (!IsLibraryStateVisitCurrent(visit, owner, libraryId) ||
            !ReferenceEquals(load, ViewModel.LoadCollectionsCommand.ExecutionTask)) return;
        _collectionsLoaded = ViewModel.CollectionsLoaded;

        CollectionsSkeletonHost.Visibility = Visibility.Collapsed;
        if (!_collectionsLoaded)
        {
            if (ViewModel.CollectionsLoadError is { } error)
            {
                CollectionsError.Text = SiloPlayer.Controls.MediaItemCardActions.Problem(error);
                CollectionsErrorPanel.Visibility = Visibility.Visible;
            }
            return;
        }

        _collectionAllowance?.Dispose(); _collectionAllowance = null;
        BuildCollectionCards();
    }

    private void BuildCollectionCards()
    {
        var sections = ViewModel.CollectionSections;
        _collectionCardWidth = GetCollectionCardWidth();
        RetireCollectionCardGrids();

        if (sections.Count == 0)
        {
            CollectionsHeader.Visibility = Visibility.Collapsed;
            CollectionsEmptyCard.Visibility = Visibility.Visible;
            CollectionSectionsHost.Visibility = Visibility.Collapsed;
            CollectionSectionsHost.Children.Clear();
            return;
        }

        CollectionsHeader.Visibility = Visibility.Visible;
        CollectionsEmptyCard.Visibility = Visibility.Collapsed;
        CollectionSectionsHost.Visibility = Visibility.Visible;
        CollectionSectionsHost.Children.Clear();

        var heights = MeasureCollectionCardHeights(_collectionCardWidth);
        foreach (var section in sections)
            CollectionSectionsHost.Children.Add(BuildCollectionSection(section, heights));
        BuildFirstCollectionCards();
    }

    private FrameworkElement BuildCollectionSection(LibraryTabSection section, (double Server, double User) heights)
    {
        var sectionPanel = new StackPanel { Spacing = 12 };

        if (section.HasTitle)
        {
            sectionPanel.Children.Add(new TextBlock
            {
                Text = section.Title,
                FontSize = 18,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["PrimaryTextBrush"]
            });
        }

        // A slot per collection; CreateCollectionCard fills the ones near the viewport (LibraryPage.CollectionCards.cs).
        sectionPanel.Children.Add(BuildCollectionCardGrid(section, _collectionCardWidth, heights));
        return sectionPanel;
    }

    // The card's two text lines, also measured for the height of a slot whose card is not built (LibraryPage.CollectionCards.cs).
    private static TextBlock CollectionCardTitle(string title) => new()
    {
        Text = title,
        FontSize = 13,
        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["PrimaryTextBrush"],
        TextTrimming = TextTrimming.CharacterEllipsis,
        MaxLines = 1,
        Margin = new Thickness(2, 10, 2, 0)
    };

    private static TextBlock CollectionCardUserCaption() => new()
    {
        Text = "User collection",
        FontSize = 12,
        Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TertiaryTextBrush"],
        Margin = new Thickness(2, 0, 2, 0)
    };

    // A write belongs to the collection, not to the card that happened to start it.
    private readonly HashSet<(int LibraryId, string Id)> _pendingCollectionPins = [];

    private static string CollectionPinTip(bool pinned) => AppStrings.Get(pinned
        ? "web.collections.posterCard.unpinFromSidebar" : "web.collections.posterCard.pinToSidebar");

    /// <summary>The pin list changed, here or on the web: built collection cards follow in place.</summary>
    internal void SyncCollectionPinStates()
    {
        if (App.MainWindowInstance is not { } window || !_uiCustomizationService.UsesShortcutPins) return;
        if (_isNavigated && _currentTab == "Recommended" && _recommendedLoaded && !_recommendationsLoading &&
            !_recommendedCardsAwaitingConfirmation && !RecommendedRowsRequireConfirmation && ViewModel.Library is { } library)
            _ = LoadPinnedCollectionRowsAsync(App.Services.GetRequiredService<CatalogApi>(), library.Id,
                _recommendationsVersion, CancellationToken.None);
        foreach (var card in _collectionCardGrids.SelectMany(grid => grid.Built.Values))
        {
            if (card.PinKey is not { } key || card.PinButton is not { Content: FontIcon icon } button) continue;
            var pinned = window.IsSidebarPin(key.LibraryId, "collection", key.Id);
            var glyph = pinned ? "\uE841" : "\uE840";
            if (icon.Glyph == glyph) continue;
            icon.Glyph = glyph;
            button.Opacity = pinned ? 1 : 0;
            ToolTipService.SetToolTip(button, CollectionPinTip(pinned));
        }
    }

    private async Task ToggleCollectionPinAsync(int libraryId, string id, Func<Task<bool>> write)
    {
        var key = (libraryId, id);
        if (!_pendingCollectionPins.Add(key)) return;
        IEnumerable<Button> Buttons() => _collectionCardGrids.SelectMany(grid => grid.Built.Values)
            .Where(card => card.PinKey == key).Select(card => card.PinButton).OfType<Button>();

        var apiClient = App.Services.GetRequiredService<SiloApiClient>();
        var context = apiClient.CaptureContext();
        bool? result = null;
        try
        {
            foreach (var button in Buttons()) button.IsEnabled = false;
            result = await write();
        }
        catch (OperationCanceledException) { } // The retired shell did not commit a result.
        catch (Exception ex)
        {
            if (IsLoaded && apiClient.IsCurrentContext(context) && Buttons().Any(button => button.IsLoaded))
                App.Services.GetRequiredService<ToastService>().Error(ex, MediaItemCardActions.Problem(ex, ex is InvalidDataException ? ex.Message : "Silo could not update sidebar pins."));
        }
        finally
        {
            _pendingCollectionPins.Remove(key);
            var current = App.MainWindowInstance?.IsSidebarPin(libraryId, "collection", id) == true;
            var pinned = _uiCustomizationService.UsesShortcutPins ? current : result ?? current;
            foreach (var button in Buttons())
            {
                ((FontIcon)button.Content).Glyph = pinned ? "\uE841" : "\uE840";
                button.Opacity = pinned ? 1 : 0;
                ToolTipService.SetToolTip(button, CollectionPinTip(pinned));
                button.IsEnabled = true;
            }
        }
    }

    private FrameworkElement CreateCollectionCard(LibraryTabCollectionDisplay collection, double cardWidth, CollectionCardRealization realization)
    {
        var posterHeight = cardWidth * 1.5;
        // Poster area
        var posterBorder = new Border
        {
            Width = cardWidth,
            Height = posterHeight,
            CornerRadius = new CornerRadius(12),
            Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["CardBackgroundBrush"]
        };

        // A card under 80 px (the narrowest grid columns) takes a smaller placeholder and pin.
        var narrow = cardWidth < 80;
        var posterPlaceholder = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Spacing = narrow ? 4 : 12, Margin = new Thickness(narrow ? 4 : 12) };
        if (collection.IsUserCollection && cardWidth >= 64) posterPlaceholder.Children.Add(new FontIcon { Glyph = "\uE77B", FontSize = narrow ? 20 : 32 });
        posterPlaceholder.Children.Add(new TextBlock { Text = collection.Title, TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = cardWidth < 64 ? 1 : narrow ? 2 : 0,
            TextAlignment = TextAlignment.Center, FontSize = narrow ? 11 : 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        posterBorder.Child = posterPlaceholder;

        if (!string.IsNullOrEmpty(collection.PosterUrl))
        {
            _ = LoadCollectionPosterAsync(posterBorder, collection, realization.Lifetime.Token);
        }

        var countBadge = new Border
        {
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(170, 0, 0, 0)),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8, 2, 8, 2),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 8, 8),
            Child = new TextBlock
            {
                Text = collection.ItemCount.ToString(),
                FontSize = 11,
                FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.White)
            }
        };

        var posterGrid = new Grid { Width = cardWidth, Height = posterHeight };
        posterGrid.Children.Add(posterBorder);
        posterGrid.Children.Add(countBadge);

        // Title
        var titleText = CollectionCardTitle(collection.Title);

        var content = new StackPanel
        {
            Width = cardWidth,
            Children = { posterGrid }
        };

        content.Children.Add(titleText);

        if (collection.IsUserCollection)
        {
            content.Children.Add(SiloPlayer.Controls.MediaItemCardActions.Localize(CollectionCardUserCaption(),
                text: "web.collections.posterCard.userCollection"));
        }

        var card = new Grid
        {
            Width = cardWidth,
            Tag = collection
        };
        var openButton = new Button
        {
            Padding = new Thickness(0),
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = content,
        };
        SiloPlayer.Controls.MediaItemCardActions.BindText(openButton, "Name", element => AutomationProperties.SetName(element, SiloPlayer.Core.Localization.AppStrings.Get("web.item.menu.viewDetails") + " · " + collection.Title));
        card.Children.Add(openButton);

        Button? pinButton = null;
        if (!collection.IsUserCollection && ViewModel.Library is { } ownerLibrary)
        {
            var pinned = App.MainWindowInstance?.IsSidebarPin(ownerLibrary.Id, "collection", collection.Id) == true;
            var key = (ownerLibrary.Id, collection.Id);
            realization.PinKey = key;
            realization.PinButton = pinButton = new Button
            {
                IsEnabled = !_pendingCollectionPins.Contains(key),
                Width = narrow ? 24 : 30,
                Height = narrow ? 24 : 30,
                MinWidth = 0,
                MinHeight = 0,
                Padding = new Thickness(0),
                Margin = new Thickness(narrow ? 4 : 8),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                CornerRadius = new CornerRadius(8),
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(170, 0, 0, 0)),
                Content = new FontIcon { Glyph = pinned ? "\uE841" : "\uE840", FontSize = narrow ? 12 : 14 },
                Opacity = pinned ? 1 : 0,
            };
            MediaItemCardActions.BindText(pinButton, "ToolTip", element => ToolTipService.SetToolTip(element,
                CollectionPinTip(App.MainWindowInstance?.IsSidebarPin(ownerLibrary.Id, "collection", collection.Id) == true)));
            pinButton.Tapped += (_, tapArgs) => tapArgs.Handled = true;
            pinButton.Click += async (_, args) =>
            {
                if (App.MainWindowInstance is not MainWindow window) return;
                await ToggleCollectionPinAsync(ownerLibrary.Id, collection.Id, () =>
                    window.ToggleSidebarPinAsync(ownerLibrary.Id, "collection", collection.Id, collection.Title));
            };
            card.Children.Add(pinButton);
        }

        // Official #5951: server collections allow live; the acting profile's own personal collections keep the existing live/copy choice.
        var allowance = CollectionAllowanceForTab();
        if (!collection.IsUserCollection)
            allowance.AddCardMenu(card, card, collection.Title, () => allowance.OffersServer, () => allowance.OpenServerAsync(collection.Id, collection.Title));
        else if (collection.CreatorProfileId is { Length: > 0 } creator && creator == App.Services.GetRequiredService<AuthService>().SelectedProfileId)
            allowance.AddCardMenu(card, card, collection.Title, () => allowance.OffersPersonal, () => allowance.OpenPersonalAsync(
                () => App.Services.GetRequiredService<CollectionsApi>().GetCollectionAsync(collection.Id)));

        card.PointerEntered += (s, _) =>
        {
            if (pinButton != null) pinButton.Opacity = 1;
        };
        card.PointerExited += (s, _) =>
        {
            if (pinButton != null && ViewModel.Library is { } lib
                && App.MainWindowInstance?.IsSidebarPin(lib.Id, "collection", collection.Id) != true)
                pinButton.Opacity = 0;
        };

        // B41: navigate to a standalone collection browse page instead of
        // mutating the library tab items in place. Preserves back navigation
        // and mirrors the webui /catalog?source=library_collection route.
        openButton.Click += (s, _) =>
        {
            var nav = App.Services.GetRequiredService<NavigationService>();
            nav.Navigate<CollectionBrowsePage>(new CollectionBrowsePage.NavArgs
            {
                CollectionId = collection.Id,
                Title = collection.Title,
                Subtitle = ViewModel.Library?.Name,
                IsUserCollection = collection.IsUserCollection,
                LibraryId = ViewModel.Library?.Id,
            });
        };

        return card;
    }

    private double GetCollectionCardWidth()
    {
        var viewportWidth = WebUiViewport.Width(this, ActualWidth);
        var contentWidth = Math.Min(1320, Math.Max(0, CollectionsPanel.ActualWidth - CollectionsPanel.Padding.Left - CollectionsPanel.Padding.Right));
        var columns = _uiCustomizationService.GetPosterColumnCount(viewportWidth);
        var gap = _uiCustomizationService.CardPresentation.PosterSize == "large" ? 16 : 12;
        // Raster rounding must leave room for all columns instead of wrapping
        // the last card when a fractional width rounds upward in WinUI.
        var scale = XamlRoot?.RasterizationScale ?? 1;
        return Math.Floor(Math.Max(UICustomizationService.MinimumGridCardWidth, (contentWidth - (columns - 1) * gap) / columns) * scale) / scale;
    }

    private void CollectionsPanel_SizeChanged(object sender, SizeChangedEventArgs e)
        => QueueCollectionResize();

    private void QueueCollectionResize()
    {
        if (!HasCollectionCards || CollectionsPanel.Visibility != Visibility.Visible)
            return;

        // Compare against the rendered width after layout, even if a tab switch skipped the last tick.
        _collectionsResizeTimer.Stop();
        _collectionsResizeTimer.Start();
    }

    private void BuildCollectionSkeletons()
    {
        CollectionsSkeletonHost.Children.Clear();
        var width = GetCollectionCardWidth();
        CollectionsSkeletonHost.HorizontalSpacing = CollectionsSkeletonHost.VerticalSpacing = _uiCustomizationService.CardPresentation.PosterSize == "large" ? 16 : 12;
        for (var index = 0; index < 24; index++)
        {
            var skeleton = new StackPanel { Width = width, Spacing = 8 };
            skeleton.Children.Add(new Border
            {
                Width = width,
                Height = width * 1.5,
                CornerRadius = new CornerRadius(8),
                Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SurfaceBrush"],
            });
            skeleton.Children.Add(new Border
            {
                Width = width * 0.75,
                Height = 16,
                CornerRadius = new CornerRadius(4),
                Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SurfaceBrush"],
                HorizontalAlignment = HorizontalAlignment.Left,
            });
            CollectionsSkeletonHost.Children.Add(skeleton);
        }
    }

    private async Task LoadCollectionPosterAsync(Border posterBorder, LibraryTabCollectionDisplay collection, CancellationToken lifetime)
    {
        try
        {
            var imageService = App.Services.GetRequiredService<ImageService>();
            var httpClient = App.Services.GetRequiredService<HttpClient>();
            var width = Math.Clamp((int)Math.Ceiling(posterBorder.Width * 1.25), 160, 640);
            var key = DecodedArtworkCache.Capture(imageService, App.Services.GetService<SiloApiClient>(),
                collection.PosterUrl!, width, false, target: DecodedArtworkCache.Surface.LibraryCollection,
                scale: XamlRoot?.RasterizationScale ?? 0);
            var motion = ArtworkViewport.For(CollectionsPanel);
            await ArtworkViewport.WaitAsync(posterBorder, lifetime, motion);
            if (!DecodedArtworkCache.IsCurrent(key)) return;
            if (DecodedArtworkCache.TryGet(key, out var cached))
            {
                Show(cached!);
                return;
            }

            var bytes = await imageService.GetImageAsync(
                $"{(collection.IsUserCollection ? "user" : "library")}_{collection.Id}",
                "collection_poster",
                collection.PosterUrl!,
                httpClient,
                lifetime);

            if (bytes == null || lifetime.IsCancellationRequested || !DecodedArtworkCache.IsCurrent(key)) return;

            await ArtworkViewport.WaitAsync(posterBorder, lifetime, motion);
            if (!DecodedArtworkCache.IsCurrent(key)) return;
            var bitmapImage = new BitmapImage
            {
                DecodePixelWidth = width,
                DecodePixelType = DecodePixelType.Logical
            };
            using var stream = new MemoryStream(bytes);
            await bitmapImage.SetSourceAsync(stream.AsRandomAccessStream());
            await ArtworkViewport.WaitAsync(posterBorder, lifetime, motion);
            if (lifetime.IsCancellationRequested || !DecodedArtworkCache.IsCurrent(key)) return;
            Show(bitmapImage);
            DecodedArtworkCache.Remember(key, bitmapImage, posterBorder);

            void Show(BitmapImage bitmap) => posterBorder.Child = new Image { FlowDirection = FlowDirection.LeftToRight,
                Source = bitmap,
                Stretch = Microsoft.UI.Xaml.Media.Stretch.UniformToFill
            };
        }
        catch { }
    }

    // ===== Enhanced Filters =====

    private void UpdateStudioCombo()
    {
        UpdateFilterCombo(StudioComboBox, ViewModel.Studios, "All Studios", ViewModel.SelectedStudio, "studios");
    }

    private void UpdateCountryCombo()
    {
        UpdateFilterCombo(CountryComboBox, ViewModel.Countries, "All Countries", ViewModel.SelectedCountry, "countries");
    }

    private void UpdateResolutionCombo()
    {
        UpdateFilterCombo(ResolutionComboBox, ViewModel.Resolutions, "All Quality", ViewModel.SelectedResolution, "resolutions");
    }

    private void UpdateAudioLangCombo()
    {
        UpdateFilterCombo(AudioLangComboBox, ViewModel.AudioLanguages, "All Audio", ViewModel.SelectedAudioLanguage, "audio");
    }

    private void UpdateOriginalLanguageCombo()
    {
        UpdateMultiSelectLabels();
    }

    private void UpdateNetworkCombo()
    {
        UpdateFilterCombo(NetworkComboBox, ViewModel.Networks, "All Networks", ViewModel.SelectedNetwork, "networks");
    }

    private readonly Dictionary<AutoSuggestBox, CancellationTokenSource> _facetOwners = new();
    private async void PersonFacet_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (_suppressFilterEvents || args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
        MarkLibraryStateEdited();
        if (_facetOwners.Remove(sender, out var previous)) previous.Cancel();
        var owner = new CancellationTokenSource(); _facetOwners[sender] = owner;
        var field = sender.Name.Replace("Box", "").ToLowerInvariant();
        try
        {
            await Task.Delay(300, owner.Token);
            IReadOnlyList<string> values = field is "author" or "narrator" or "series"
                ? await App.Services.GetRequiredService<CatalogApi>().SearchFacetAsync(field, sender.Text, ViewModel.Library?.Id, "audiobook", owner.Token)
                : (await App.Services.GetRequiredService<PeopleApi>().SearchScopedAsync(sender.Text, ViewModel.Library?.Type, 20, owner.Token)).Select(person => person.Name).Distinct().ToList();
            if (_facetOwners.TryGetValue(sender, out var current) && current == owner && !owner.IsCancellationRequested) sender.ItemsSource = values;
        }
        catch (OperationCanceledException) { }
        catch { if (!owner.IsCancellationRequested) sender.ItemsSource = null; }
    }
    private void PersonFacet_SuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
    {
        sender.Text = args.SelectedItem?.ToString() ?? "";
        if (!_suppressFilterEvents) AdvancedTextFilter_TextChanged(sender, null!);
    }

    private void AdvancedTextFilter_TextChanged(object sender, TextChangedEventArgs e)
    {
        MarkLibraryStateEdited();
        if (_suppressFilterEvents || ViewModel.Library == null) return;

        _advancedFilterDebounceTimer?.Stop();
        _advancedFilterDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _advancedFilterDebounceTimer.Tick += async (timer, _) =>
        {
            if (!ReferenceEquals(timer, _advancedFilterDebounceTimer)) return;
            _advancedFilterDebounceTimer?.Stop();
            _advancedFilterDebounceTimer = null;
            await ApplyAdvancedFiltersAsync();
        };
        _advancedFilterDebounceTimer.Start();
    }

    private async void AdvancedComboFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        MarkLibraryStateEdited();
        if (_suppressFilterEvents) return;
        await ApplyAdvancedFiltersAsync();
    }

    private async void AdvancedToggle_Toggled(object sender, RoutedEventArgs e)
    {
        MarkLibraryStateEdited();
        if (_suppressFilterEvents) return;
        await ApplyAdvancedFiltersAsync();
    }

    private void CopyAdvancedFilterInputs()
    {
        ViewModel.SelectedMinimumRating = NullIfWhiteSpace(MinimumRatingBox.Text);
        ViewModel.SelectedOriginalLanguages = _selectedOriginalLanguages.ToList();
        ViewModel.SelectedOriginalLanguage = _selectedOriginalLanguages.FirstOrDefault();
        ViewModel.SelectedActor = NullIfWhiteSpace(ActorBox.Text);
        ViewModel.SelectedDirector = NullIfWhiteSpace(DirectorBox.Text);
        ViewModel.SelectedWriter = NullIfWhiteSpace(WriterBox.Text);
        ViewModel.SelectedProducer = NullIfWhiteSpace(ProducerBox.Text);
        ViewModel.SelectedAuthor = NullIfWhiteSpace(AuthorBox.Text);
        ViewModel.SelectedNarrator = NullIfWhiteSpace(NarratorBox.Text);
        ViewModel.SelectedSeries = NullIfWhiteSpace(SeriesBox.Text);
        ViewModel.SelectedNetwork = SelectedFilterValue(NetworkComboBox);
        ViewModel.SelectedMatchStatus = SelectedTag(MatchStatusComboBox);
        ViewModel.SelectedWatchStatus = SelectedTag(WatchStatusComboBox);
        ViewModel.SelectedAddedInLast = NullIfWhiteSpace(AddedInLastBox.Text);
        ViewModel.SelectedReleasedInLast = NullIfWhiteSpace(ReleasedInLastBox.Text);
        ViewModel.SelectedFourK = FourKToggle.IsChecked == true;
        ViewModel.SelectedHdr = HdrToggle.IsChecked == true;
        ViewModel.SelectedDolbyVision = DolbyVisionToggle.IsChecked == true;
    }

    private async Task ApplyAdvancedFiltersAsync()
    {
        if (ViewModel.Library == null) return;
        CopyAdvancedFilterInputs();
        await ApplyPendingFiltersAsync();
    }

    private static string? NullIfWhiteSpace(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? SelectedTag(ComboBox comboBox)
    {
        if (comboBox.SelectedItem is not ComboBoxItem item || item.Tag is not string value || string.IsNullOrEmpty(value))
            return null;
        return value;
    }

    private async void StudioComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        MarkLibraryStateEdited();
        if (_suppressFilterEvents) return;

        ViewModel.SelectedStudio = SelectedFilterValue(StudioComboBox);
        await ViewModel.ApplyFilterCommand.ExecuteAsync(null);
        await FillViewportAsync();
        UpdateActiveFilterBadges();
        SaveViewState(_currentTab); // B42
    }

    private async void CountryComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        MarkLibraryStateEdited();
        if (_suppressFilterEvents) return;

        ViewModel.SelectedCountry = SelectedFilterValue(CountryComboBox);
        await ViewModel.ApplyFilterCommand.ExecuteAsync(null);
        await FillViewportAsync();
        UpdateActiveFilterBadges();
        SaveViewState(_currentTab); // B42
    }

    private async void ResolutionComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        MarkLibraryStateEdited();
        if (_suppressFilterEvents) return;

        ViewModel.SelectedResolution = SelectedFilterValue(ResolutionComboBox);
        await ViewModel.ApplyFilterCommand.ExecuteAsync(null);
        await FillViewportAsync();
        UpdateActiveFilterBadges();
        SaveViewState(_currentTab); // B42
    }

    private async void AudioLangComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        MarkLibraryStateEdited();
        if (_suppressFilterEvents) return;

        ViewModel.SelectedAudioLanguage = SelectedFilterValue(AudioLangComboBox);
        await ViewModel.ApplyFilterCommand.ExecuteAsync(null);
        await FillViewportAsync();
        UpdateActiveFilterBadges();
        SaveViewState(_currentTab); // B42
    }

    private void UpdateActiveFilterBadges()
    {
        FilterBadgesPanel.Children.Clear();
        if (ViewModel.Library == null)
        {
            ActiveFiltersBar.Visibility = FilterCountBadge.Visibility = Visibility.Collapsed;
            return;
        }

        var filters = new List<(string Label, string Value, Action ClearAction)>();

        if (ViewModel.UseAdvancedRules)
        {
            var query = BuildLibraryRuleDraft(); query.Groups = QueryEditing.PopulatedGroups(query);
            foreach (var badge in CatalogFilterBadges.Create(query, query.MediaScope))
                FilterBadgesPanel.Children.Add(CatalogFilterBadgeView.Build(badge, ViewModel.Library?.Type, async () =>
                {
                    badge.Remove(); StoreLibraryRuleDraft(query); BuildAdvancedRulesPanel(); await ApplyAdvancedRulesAsync();
                }));
            var count = CatalogFilterBadges.ActiveCount(query, query.MediaScope);
            ActiveFiltersBar.Visibility = FilterBadgesPanel.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            FilterCountText.Text = count.ToString(SiloPlayer.Core.Localization.AppStrings.FormatCulture); FilterCountBadge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
            ClearAllFiltersButton.Visibility = count > 1 ? Visibility.Visible : Visibility.Collapsed;
            return;
        }
        if (!ViewModel.UseAdvancedRules)
        {
            if (!string.IsNullOrEmpty(ViewModel.SelectedType))
            {
                var label = ViewModel.SelectedType switch
                {
                    "movie" => SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.mediaType.movies"),
                    "series" => SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.mediaType.series"),
                    "episode" => SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.mediaType.episodes"),
                    _ => ViewModel.SelectedType
                };
                filters.Add((SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.filters.typePlaceholder"), label, () => { ViewModel.SelectedType = null; MediaTypeComboBox.SelectedIndex = 0; }));
            }
            foreach (var selectedGenre in _selectedGenres.ToList())
            {
                var capturedGenre = selectedGenre;
                filters.Add(("", SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.filters.badgeGenre", new Dictionary<string, object?> { ["genre"] = capturedGenre }), () =>
                {
                    _selectedGenres.Remove(capturedGenre);
                    ViewModel.SelectedGenres = _selectedGenres.ToList();
                    ViewModel.SelectedGenre = _selectedGenres.FirstOrDefault();
                    UpdateMultiSelectLabels();
                }));
            }
            if (!string.IsNullOrEmpty(ViewModel.SelectedContentRating))
                filters.Add(("", SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.filters.badgeContentRating", new Dictionary<string, object?> { ["rating"] = ViewModel.SelectedContentRating }), () => { ViewModel.SelectedContentRating = null; ContentRatingComboBox.SelectedIndex = 0; }));
            if (!string.IsNullOrEmpty(ViewModel.SelectedStudio))
                filters.Add(("", SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.filters.badgeStudio", new Dictionary<string, object?> { ["name"] = ViewModel.SelectedStudio }), () => { ViewModel.SelectedStudio = null; StudioComboBox.SelectedIndex = 0; }));
            if (!string.IsNullOrEmpty(ViewModel.SelectedCountry))
                filters.Add(("", SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.filters.badgeCountry", new Dictionary<string, object?> { ["country"] = ViewModel.SelectedCountry }), () => { ViewModel.SelectedCountry = null; CountryComboBox.SelectedIndex = 0; }));
            if (!string.IsNullOrEmpty(ViewModel.SelectedResolution))
                filters.Add(("Quality", ViewModel.SelectedResolution, () => { ViewModel.SelectedResolution = null; ResolutionComboBox.SelectedIndex = 0; }));
            if (!string.IsNullOrEmpty(ViewModel.SelectedAudioLanguage))
                filters.Add(("", SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.filters.badgeLanguage", new Dictionary<string, object?> { ["language"] = ViewModel.SelectedAudioLanguage }), () => { ViewModel.SelectedAudioLanguage = null; AudioLangComboBox.SelectedIndex = 0; }));
            if (!string.IsNullOrEmpty(ViewModel.SelectedYearMin))
                filters.Add(("", SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.filters.badgeYearFrom", new Dictionary<string, object?> { ["year"] = ViewModel.SelectedYearMin }), () => { ViewModel.SelectedYearMin = null; YearMinBox.Text = ""; }));
            if (!string.IsNullOrEmpty(ViewModel.SelectedYearMax))
                filters.Add(("", SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.filters.badgeYearTo", new Dictionary<string, object?> { ["year"] = ViewModel.SelectedYearMax }), () => { ViewModel.SelectedYearMax = null; YearMaxBox.Text = ""; }));
            if (!string.IsNullOrEmpty(ViewModel.SelectedMinimumRating))
                filters.Add(("", SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.filters.badgeMinImdb", new Dictionary<string, object?> { ["rating"] = ViewModel.SelectedMinimumRating }), () => { ViewModel.SelectedMinimumRating = null; MinimumRatingBox.Text = ""; }));
            foreach (var selectedLanguage in _selectedOriginalLanguages.ToList())
            {
                var capturedLanguage = selectedLanguage;
                filters.Add(("", SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.filters.badgeLanguage", new Dictionary<string, object?> { ["language"] = capturedLanguage }), () =>
                {
                    _selectedOriginalLanguages.Remove(capturedLanguage);
                    ViewModel.SelectedOriginalLanguages = _selectedOriginalLanguages.ToList();
                    ViewModel.SelectedOriginalLanguage = _selectedOriginalLanguages.FirstOrDefault();
                    UpdateMultiSelectLabels();
                }));
            }
            if (!string.IsNullOrEmpty(ViewModel.SelectedActor))
                filters.Add(("", SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.filters.badgeActor", new Dictionary<string, object?> { ["name"] = ViewModel.SelectedActor }), () => { ViewModel.SelectedActor = null; ActorBox.Text = ""; }));
            if (!string.IsNullOrEmpty(ViewModel.SelectedDirector))
                filters.Add(("", SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.filters.badgeDirector", new Dictionary<string, object?> { ["name"] = ViewModel.SelectedDirector }), () => { ViewModel.SelectedDirector = null; DirectorBox.Text = ""; }));
            if (!string.IsNullOrEmpty(ViewModel.SelectedWriter))
                filters.Add(("", SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.filters.badgeWriter", new Dictionary<string, object?> { ["name"] = ViewModel.SelectedWriter }), () => { ViewModel.SelectedWriter = null; WriterBox.Text = ""; }));
            if (!string.IsNullOrEmpty(ViewModel.SelectedProducer))
                filters.Add(("", SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.filters.badgeProducer", new Dictionary<string, object?> { ["name"] = ViewModel.SelectedProducer }), () => { ViewModel.SelectedProducer = null; ProducerBox.Text = ""; }));
            if (!string.IsNullOrEmpty(ViewModel.SelectedAuthor))
                filters.Add(("", SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.filters.badgeAuthor", new Dictionary<string, object?> { ["name"] = ViewModel.SelectedAuthor }), () => { ViewModel.SelectedAuthor = null; AuthorBox.Text = ""; }));
            if (!string.IsNullOrEmpty(ViewModel.SelectedNarrator))
                filters.Add(("", SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.filters.badgeNarrator", new Dictionary<string, object?> { ["name"] = ViewModel.SelectedNarrator }), () => { ViewModel.SelectedNarrator = null; NarratorBox.Text = ""; }));
            if (!string.IsNullOrEmpty(ViewModel.SelectedSeries))
                filters.Add(("", SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.filters.badgeSeries", new Dictionary<string, object?> { ["name"] = ViewModel.SelectedSeries }), () => { ViewModel.SelectedSeries = null; SeriesBox.Text = ""; }));
            if (!string.IsNullOrEmpty(ViewModel.SelectedNetwork))
                filters.Add(("", SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.filters.badgeNetwork", new Dictionary<string, object?> { ["name"] = ViewModel.SelectedNetwork }), () => { ViewModel.SelectedNetwork = null; NetworkComboBox.SelectedIndex = 0; }));
            if (!string.IsNullOrEmpty(ViewModel.SelectedMatchStatus))
                filters.Add(("", SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.filters.badgeMatch", new Dictionary<string, object?> { ["status"] = ViewModel.SelectedMatchStatus }), () => { ViewModel.SelectedMatchStatus = null; MatchStatusComboBox.SelectedIndex = 0; }));
            if (!string.IsNullOrEmpty(ViewModel.SelectedWatchStatus))
            {
                var statusKey = (ViewModel.SelectedType ?? ViewModel.Library?.Type) switch
                {
                    "audiobook" or "audiobooks" => "web.catalog.filters.badgeListening",
                    "ebook" or "ebooks" or "manga" => "web.catalog.filters.badgeRead",
                    _ => "web.catalog.filters.badgeWatch",
                };
                filters.Add(("", SiloPlayer.Core.Localization.AppStrings.Get(statusKey, new Dictionary<string, object?> { ["status"] = ViewModel.SelectedWatchStatus }), () => { ViewModel.SelectedWatchStatus = null; WatchStatusComboBox.SelectedIndex = 0; }));
            }
            if (!string.IsNullOrEmpty(ViewModel.SelectedAddedInLast))
                filters.Add(("", SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.filters.badgeAddedInLast", new Dictionary<string, object?> { ["span"] = ViewModel.SelectedAddedInLast }), () => { ViewModel.SelectedAddedInLast = null; AddedInLastBox.Text = ""; }));
            if (!string.IsNullOrEmpty(ViewModel.SelectedReleasedInLast))
                filters.Add(("", SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.filters.badgeReleasedInLast", new Dictionary<string, object?> { ["span"] = ViewModel.SelectedReleasedInLast }), () => { ViewModel.SelectedReleasedInLast = null; ReleasedInLastBox.Text = ""; }));
            if (ViewModel.SelectedFourK)
                filters.Add(("Quality", "4K", () => { ViewModel.SelectedFourK = false; FourKToggle.IsChecked = false; }));
            if (ViewModel.SelectedHdr)
                filters.Add(("Quality", "HDR", () => { ViewModel.SelectedHdr = false; HdrToggle.IsChecked = false; }));
            if (ViewModel.SelectedDolbyVision)
                filters.Add(("Quality", "Dolby Vision", () => { ViewModel.SelectedDolbyVision = false; DolbyVisionToggle.IsChecked = false; }));
        }

        if (filters.Count == 0)
        {
            ActiveFiltersBar.Visibility = Visibility.Collapsed;
            FilterCountBadge.Visibility = Visibility.Collapsed;
            FilterCountText.Text = "";
            return;
        }

        ActiveFiltersBar.Visibility = Visibility.Visible;
        FilterCountText.Text = filters.Count.ToString(SiloPlayer.Core.Localization.AppStrings.FormatCulture);
        FilterCountBadge.Visibility = Visibility.Visible;
        ClearAllFiltersButton.Visibility = filters.Count > 1 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var (label, value, clearAction) in filters)
        {
            var badge = CreateFilterBadge(label, value, clearAction);
            FilterBadgesPanel.Children.Add(badge);
        }
    }

    private Border CreateFilterBadge(string label, string value, Action clearAction)
    {
        var closeBtn = new Button
        {
            Style = (Style)Application.Current.Resources["GhostButtonStyle"],
            Padding = new Thickness(2),
            MinWidth = 0,
            MinHeight = 0,
            Content = new FontIcon
            {
                Glyph = "\uE711",
                FontSize = 10,
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SecondaryTextBrush"]
            }
        };
        closeBtn.Click += async (_, _) =>
        {
            _suppressFilterEvents = true;
            clearAction();
            _suppressFilterEvents = false;
            SaveViewState(_currentTab);
            await ViewModel.ApplyFilterCommand.ExecuteAsync(null);
            await FillViewportAsync();
            UpdateActiveFilterBadges();
        };

        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            Children =
            {
                new TextBlock
                {
                    Text = string.IsNullOrEmpty(label) ? value : $"{label}: {value}",
                    FontSize = 12,
                    Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["PrimaryTextBrush"],
                    VerticalAlignment = VerticalAlignment.Center
                },
                closeBtn
            }
        };

        return new Border
        {
            Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SurfaceBrush"],
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(10, 4, 6, 4),
            Child = content
        };
    }

    private async void ClearAllFilters_Click(object sender, RoutedEventArgs e)
    {
        MarkLibraryStateEdited();
        _suppressFilterEvents = true;
        if (ViewModel.UseAdvancedRules)
        {
            ViewModel.AdvancedGroups.Clear();
            ViewModel.AdvancedRulesMatch = "all";
            AdvancedMatchComboBox.SelectedIndex = 0;
            BuildAdvancedRulesPanel();
        }
        ViewModel.SelectedType = null;
        ViewModel.SelectedGenre = null;
        ViewModel.SelectedGenres = [];
        _selectedGenres.Clear();
        ViewModel.SelectedContentRating = null;
        ViewModel.SelectedStudio = null;
        ViewModel.SelectedCountry = null;
        ViewModel.SelectedResolution = null;
        ViewModel.SelectedAudioLanguage = null;
        ViewModel.SelectedYearMin = null;
        ViewModel.SelectedYearMax = null;
        ViewModel.SelectedMinimumRating = null;
        ViewModel.SelectedOriginalLanguage = null;
        ViewModel.SelectedOriginalLanguages = [];
        _selectedOriginalLanguages.Clear();
        ViewModel.SelectedActor = null;
        ViewModel.SelectedDirector = null;
        ViewModel.SelectedWriter = null;
        ViewModel.SelectedProducer = null;
        ViewModel.SelectedAuthor = null;
        ViewModel.SelectedNarrator = null;
        ViewModel.SelectedSeries = null;
        ViewModel.SelectedNetwork = null;
        ViewModel.SelectedMatchStatus = null;
        ViewModel.SelectedWatchStatus = null;
        ViewModel.SelectedAddedInLast = null;
        ViewModel.SelectedReleasedInLast = null;
        ViewModel.SelectedFourK = false;
        ViewModel.SelectedHdr = false;
        ViewModel.SelectedDolbyVision = false;
        MediaTypeComboBox.SelectedIndex = 0;
        GenreComboBox.SelectedIndex = 0;
        ContentRatingComboBox.SelectedIndex = 0;
        StudioComboBox.SelectedIndex = 0;
        CountryComboBox.SelectedIndex = 0;
        ResolutionComboBox.SelectedIndex = 0;
        AudioLangComboBox.SelectedIndex = 0;
        YearMinBox.Text = "";
        YearMaxBox.Text = "";
        MinimumRatingBox.Text = "";
        OriginalLanguageComboBox.SelectedIndex = 0;
        ActorBox.Text = "";
        DirectorBox.Text = "";
        WriterBox.Text = "";
        ProducerBox.Text = "";
        AuthorBox.Text = "";
        NarratorBox.Text = "";
        SeriesBox.Text = "";
        NetworkComboBox.SelectedIndex = 0;
        MatchStatusComboBox.SelectedIndex = 0;
        WatchStatusComboBox.SelectedIndex = 0;
        AddedInLastBox.Text = "";
        ReleasedInLastBox.Text = "";
        FourKToggle.IsChecked = false;
        HdrToggle.IsChecked = false;
        DolbyVisionToggle.IsChecked = false;
        UpdateMultiSelectLabels();
        if (ViewModel.UseAdvancedRules) BuildAdvancedRulesPanel();
        _suppressFilterEvents = false;

        ActiveFiltersBar.Visibility = Visibility.Collapsed;
        FilterCountBadge.Visibility = Visibility.Collapsed;
        FilterCountText.Text = "";

        SaveViewState(_currentTab);
        await ViewModel.ApplyFilterCommand.ExecuteAsync(null);
        await FillViewportAsync();
    }
}
