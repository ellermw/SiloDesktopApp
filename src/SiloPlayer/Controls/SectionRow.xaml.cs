using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Animation;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;
using SiloPlayer.Services;
using SiloPlayer.Helpers;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;
using Windows.System;

namespace SiloPlayer.Controls;

public sealed partial class SectionRow : UserControl
{
    private readonly UICustomizationService _uiCustomizationService;
    public static readonly DependencyProperty SectionProperty =
        DependencyProperty.Register(
            nameof(Section),
            typeof(HomeSectionWithItems),
            typeof(SectionRow),
            new PropertyMetadata(null, OnSectionChanged));

    public HomeSectionWithItems? Section
    {
        get => (HomeSectionWithItems?)GetValue(SectionProperty);
        set => SetValue(SectionProperty, value);
    }

    // B45: hover/focus-reveal arrows. The WebUI exposes carousel arrows on
    // pointer hover and focus-visible, and each arrow is independently enabled
    // based on scroll position (can-scroll-prev / next).
    private bool _isHovered;
    private bool _hasKeyboardFocus;
    private bool _canScrollPrev;
    private bool _canScrollNext;
    private bool _completionDemandArmed;
    private double _lastHorizontalOffset;
    private bool _isPinned;
    private int? _libraryId;
    private bool _useTitleViewLink;
    private double _posterWidth = 178;
    private double _landscapeWidth = 315;
    private uint? _dragPointerId;
    private double _dragStartX;
    private double _dragStartOffset;
    private bool _isDragging;
    private bool _dragCompletionDemandStarted;
    private System.Collections.ObjectModel.ObservableCollection<MediaItem>? _observedItems;
    private RepeaterItemsSource<MediaItem>? _cardsSource;
    // A row of collections binds its cards as a plain list; the title guard above then stays unbound.
    private List<SectionCollectionCard>? _boundCollections;
    private bool _showsCollections;
    // The server may still retitle this loading row, so its header shows a placeholder with nothing to read, focus or press.
    private bool _headingPending;
    private MediaItem? _resyncFocusItem;
    private FocusState _resyncFocusState;
    private string? _lastRenderedSectionId;
    private long _activationGeneration;
    private long _offsetRestoreGeneration;
    private double? _pendingRestoreOffset;
    private double? _navigationTargetOffset;
    private const double DragThreshold = 7;

    /// <summary>The containing library. Home sections intentionally leave this null.</summary>
    public int? LibraryId
    {
        get => _libraryId;
        set
        {
            if (_libraryId == value) return;
            _libraryId = value;
            UpdatePinAvailability();
            SyncPinState();
        }
    }

    public static bool IsBrowseSupported(string? sectionType) =>
        !string.IsNullOrWhiteSpace(sectionType);

    /// <summary>Home and library rows expose both their title and Explore all.</summary>
    public bool UseSectionBrowseLinks { get; set; }

    internal bool IsHomeRow { get; init; }

    /// <summary>
    /// Optional callback invoked when the "Explore all" button is clicked.
    /// When set, the button becomes visible in the title row.
    /// </summary>
    private Action? _onViewAll;
    public Action? OnViewAll
    {
        get => _onViewAll;
        set
        {
            _onViewAll = value;
            UpdateNavigationPresentation();
            UpdateArrowsOpacity();
        }
    }

    /// <summary>
    /// Uses the current WebUI recommendation-section treatment: the title is
    /// the navigation target and carries a small "View" suffix.
    /// </summary>
    public bool UseTitleViewLink
    {
        get => _useTitleViewLink;
        set
        {
            if (_useTitleViewLink == value) return;
            _useTitleViewLink = value;
            UpdateNavigationPresentation();
        }
    }

    public Action<HomeSectionWithItems>? OnRetry { get; set; }
    private Action<HomeSectionWithItems>? _onNearEnd;
    public Action<HomeSectionWithItems>? OnNearEnd
    {
        get => _onNearEnd;
        set
        {
            if (_onNearEnd == value) return;
            _onNearEnd = value;
            _completionDemandArmed = false;
            UpdateScrollBounds();
        }
    }

    public SectionRow()
    {
        using var timing = LibraryPerformanceTrace.Measure("section-row-constructor");
        this.InitializeComponent();
        // The layout builds this row's cards ahead while the row is out of view (see SectionRowLayout).
        CardsRepeater.Layout = SectionRowLayout.Shared;
        SectionRowLayout.SetSpacing(CardsRepeater, 16);
        _uiCustomizationService = App.Services.GetRequiredService<UICustomizationService>();
        AppLocalization.Register(this, () => { if (Section is { } shown) UpdateTitle(shown); });
        UpdateThemeFadeColors();
        Loaded += (_, _) =>
        {
            ++_activationGeneration;
            App.RecordUiDiagnostic($"SectionRow loaded type={Section?.SectionType} count={Section?.Items.Count}");
            ObserveItems(Section?.Items);
            // Unloaded detached the guard along with this row's model handler.
            // Attach it again behind that handler: UpdateSection must stay
            // queued ahead of a recovery Reset.
            _cardsSource?.Resubscribe();
            // Recovery gave up while this row was unloaded; rebind it now.
            if (_cardsSource is { IsStale: true }) CardsSource_GaveUp();
            _uiCustomizationService.Changed += UICustomization_Changed;
            _uiCustomizationService.ShortcutsChanged += Pins_Changed;
            // Pins may have changed while the row was away.
            SyncSharedPinState();
            ApplyResponsiveCardWidths(ActualWidth);
            RefreshPresentation();
            CardsRepeater.InvalidateMeasure();
        };
        CardsScrollViewer.ViewChanging += CardsScrollViewer_ViewChanging;
        Unloaded += (_, _) =>
        {
            if (IsLoaded) return;
            ++_activationGeneration;
            App.RecordUiDiagnostic($"SectionRow unloaded type={Section?.SectionType} count={Section?.Items.Count}");
            ObserveItems(null);
            // Release the guard's model subscription too, so a retired row and
            // its repeater are not kept alive and driven by the shared model.
            _cardsSource?.Detach();
            _uiCustomizationService.Changed -= UICustomization_Changed;
            _uiCustomizationService.ShortcutsChanged -= Pins_Changed;
        };
    }

    // For You retains the existing repeater and its layout, with cheap sized
    // placeholders until each realized poster can be constructed on an idle turn.
    internal void SlicePosterCards(Func<bool> isCurrent, double viewportWidth)
    {
        _posterBuildIsCurrent = isCurrent;
        CardsRepeater.HorizontalCacheLength = .25;
        CardsRepeater.ElementClearing += (_, args) => (args.Element as SlicedContent)?.Clear();
        ApplyResponsiveCardWidths(viewportWidth);
    }

    private Func<bool>? _posterBuildIsCurrent;
    private bool _preparedFirstPoster;
    private double _slicedCaptionHeight;
    private SectionRowShape _rowShape = SectionRowShape.For("recently_added", null);
    // The page width the cards were last sized for.
    private double _viewportWidth;

    // The width of this row's cover cards: the profile's poster width, one size down for a row of audiobooks.
    private double CoverWidth => _rowShape.Artwork == SectionRowArtwork.Square && _viewportWidth > 0
        ? PosterWidthForViewport(_viewportWidth, _rowShape.PosterSize(_uiCustomizationService.CardPresentation.PosterSize))
        : _posterWidth;

    private void UICustomization_Changed(object? sender, EventArgs e)
    {
        var activation = _activationGeneration;
        DispatcherQueue.TryEnqueue(() => { if (IsLoaded && activation == _activationGeneration) { ApplyResponsiveCardWidths(ActualWidth); SyncSharedPinState(); } });
    }

    // The shell takes the new list first (it subscribed first), then each row follows.
    private void Pins_Changed(object? sender, EventArgs e)
    {
        var activation = _activationGeneration;
        DispatcherQueue.TryEnqueue(() => { if (IsLoaded && activation == _activationGeneration) SyncSharedPinState(); });
    }

    // Older servers' pins are not shared: a row there keeps what it showed while a new shell loads them.
    private void SyncSharedPinState()
    {
        if (_uiCustomizationService.UsesShortcutPins) SyncPinState();
    }

    private static void OnSectionChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not SectionRow row) return;

        if (e.NewValue is HomeSectionWithItems section)
        {
            row.ObserveItems(section.Items);
            row.UpdateSection(section);
        }
        else
        {
            row.ObserveItems(null);
        }
    }

    private void ObserveItems(System.Collections.ObjectModel.ObservableCollection<MediaItem>? items)
    {
        if (ReferenceEquals(_observedItems, items)) return;
        if (_observedItems != null)
            _observedItems.CollectionChanged -= OnSectionItemsChanged;
        _observedItems = items;
        if (_observedItems != null)
            _observedItems.CollectionChanged += OnSectionItemsChanged;
    }

    private void OnSectionItemsChanged(
        object? sender,
        System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        var section = Section;
        if (!IsLoaded || section == null || !ReferenceEquals(sender, section.Items)) return;
        var activation = _activationGeneration;
        App.RecordUiDiagnostic($"SectionRow collection type={Section.SectionType} action={e.Action} oldIndex={e.OldStartingIndex} newIndex={e.NewStartingIndex} count={Section.Items.Count} loaded={IsLoaded}");
        // A removal can change Continue Watching from a mixed episode row to
        // an all-cover row (or vice versa), so recompute both visibility and
        // the WebUI card variant instead of only hiding an emptied row.
        var operation = IsHomeRow ? HomeViewModel.CurrentUndoRestoreOperation : null;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!IsLoaded || activation != _activationGeneration || !ReferenceEquals(Section, section)) return;
            using var stall = IsHomeRow ? MeasureHomeRowRender(operation) : default;
            UpdateSection(section);
        });
    }

    private static UiStallLog.Operation MeasureHomeRowRender(string? operation = null) =>
        UiStallLog.Shared.Measure(operation ?? "home-row-render", new(nameof(HomePage)));

    internal void RefreshPresentation()
    {
        if (Section is { } section) UpdateSection(section);
    }

    // Display only: pins, edits and saves keep the server's stored Title. Runs again
    // on interface-language changes (AppLocalization.Register in the constructor).
    internal void RefreshTitle()
    {
        if (Section is { } section) UpdateTitle(section);
    }

    private void UpdateTitle(HomeSectionWithItems section)
    {
        var title = section.DisplayTitle;
        SectionTitle.Text = title;
        TitleLinkTitle.Text = title;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(
            TitleLinkBtn,
            SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.carousel.view") + " · " + title);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(
            ExploreAllBtn,
            SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.carousel.exploreAllLabel", new Dictionary<string, object?> { ["title"] = title }));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(
            CardsScrollViewer,
            SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.carousel.label"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(
            ScrollLeftBtn,
            SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.carousel.scrollLeft"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(
            ScrollRightBtn,
            SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.carousel.scrollRight"));
        UpdatePinLabel();
    }

    // The heading's size follows the row's state, also after the row was shown: the app's text size stays on top of it.
    private static void SizeHeading(TextBlock heading, bool compact)
    {
        var (size, line) = compact ? (14d, 20d) : (20d, 28d);
        if (App.Services.GetService<AccessibilityService>() is { } accessibility)
        {
            accessibility.SetLayoutTextSize(heading, size, line);
            return;
        }
        heading.FontSize = size;
        heading.LineHeight = line;
    }

    private void UpdateSection(HomeSectionWithItems section)
    {
        var previousOffset = CardsScrollViewer.HorizontalOffset;
        var isSameSection = string.Equals(_lastRenderedSectionId, section.Id, StringComparison.Ordinal);
        UpdateTitle(section);

        var holdsCollections = section.HoldsCollections;
        bool hasItems = section.Items != null && section.Items.Count > 0 || holdsCollections;
        // Home and library rows only, as on the WebUI (official #6547); a failed row keeps its title.
        _headingPending = (IsHomeRow || LibraryId != null) && !hasItems && !section.LoadCompleted && !section.LoadFailed
            && SiloPlayer.Core.Localization.SectionTitles.TitledWithItems(section.SectionType, section.Title);
        UpdateNavigationPresentation();
        UpdatePinAvailability();
        SyncPinState();

        if (section.SectionType is "continue_watching" or "next_up")
        {
            // The row type is authoritative. Some section-item payloads omit
            // item_source even though the full /home/sections response carries
            // it; normalize both API paths so card menus and Next Up behavior
            // do not silently lose their surface-specific actions.
            foreach (var item in section.Items)
                item.ItemSource = section.SectionType;
        }
        // The same rule draws the loading placeholder (SectionRowShape): Continue Watching and Next Up stay wide
        // while they hold video, a row of books draws covers, and a row of audiobooks draws them square.
        var shape = SectionRowShape.For(section);
        var previousArtwork = _rowShape.Artwork;
        _rowShape = shape;
        // Title cards and collection cards bind different item types: the repeater lets go of one before it takes the other's template.
        if (holdsCollections != _showsCollections)
        {
            CardsRepeater.ItemsSource = null;
            _cardsSource?.Dispose(); _cardsSource = null; _boundCollections = null;
            _showsCollections = holdsCollections;
        }
        string templateKey = holdsCollections ? "CollectionCardTemplate" : shape.Card switch
        {
            SectionRowCard.AudiobookSquare => "AudiobookCardTemplate",
            SectionRowCard.ContinuePoster => "ContinuePosterCardTemplate",
            SectionRowCard.Landscape => "LandscapeCardTemplate",
            _ when _posterBuildIsCurrent != null => "SlicedPosterCardTemplate",
            _ => shape.Artwork == SectionRowArtwork.Square ? "SquarePosterCardTemplate" : "PosterCardTemplate",
        };
        if (!isSameSection)
        {
            _completionDemandArmed = false;
            _lastHorizontalOffset = CardsScrollViewer.HorizontalOffset;
        }
        var template = (DataTemplate)this.Resources[templateKey];
        if (!ReferenceEquals(CardsRepeater.ItemTemplate, template)) CardsRepeater.ItemTemplate = template;
        if (holdsCollections) BindCollections(section.Collections);
        else BindCards(section.Items);
        // Cards already realized keep their width when a row becomes, or stops being, one of audiobooks alone.
        if (shape.Artwork != previousArtwork) SizeRealizedCards();
        _lastRenderedSectionId = section.Id;

        // F6: show a skeleton row while items are still loading (empty list
        // during F12 per-section fetch). Replaced by the real cards as soon
        // as Items gets populated and UpdateSection is called again.
        // A loading row's header is as high as the loaded one, so nothing moves when its cards arrive (official #6555, #6547).
        var compactStatusHeader = section.LoadFailed;
        SizeHeading(SectionTitle, compactStatusHeader);
        SizeHeading(TitleLinkTitle, compactStatusHeader);
        SizeHeading(HeadingPlaceholderLine, compactStatusHeader);
        SectionHeader.MinHeight = compactStatusHeader ? 20 : 28;
        SectionHeader.Margin = new Thickness(
            SectionHeader.Margin.Left,
            SectionHeader.Margin.Top,
            SectionHeader.Margin.Right,
            compactStatusHeader ? 12 : 20);
        UpdateSectionVisibility(section);
        if (section.LoadFailed)
        {
            SkeletonPanel.Visibility = Visibility.Collapsed;
            CardsScrollViewer.Visibility = Visibility.Collapsed;
            ErrorPanel.Visibility = Visibility.Visible;
        }
        else if (hasItems || section.LoadCompleted)
        {
            ErrorPanel.Visibility = Visibility.Collapsed;
            SkeletonPanel.Visibility = Visibility.Collapsed;
            SkeletonPanel.Children.Clear();
            CardsScrollViewer.Visibility = hasItems ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            ErrorPanel.Visibility = Visibility.Collapsed;
            BuildSkeletonRow();
            SkeletonPanel.Visibility = Visibility.Visible;
            CardsScrollViewer.Visibility = Visibility.Collapsed;
        }

        // Keep the mounted position and demand latch for the same section,
        // even when completion changes its card shape. The deferred restore
        // clamps against the rebound extent and re-evaluates near-end demand
        // without treating the restored offset as forward navigation.
        RestoreScrollPositionAfterRebind(isSameSection, previousOffset);
        UpdateScrollBounds();
    }

    private void BindCollections(List<SectionCollectionCard> cards)
    {
        if (ReferenceEquals(_boundCollections, cards)) return;
        _boundCollections = cards;
        CardsRepeater.ItemsSource = cards;
    }

    private void BindCards(System.Collections.ObjectModel.ObservableCollection<MediaItem> items, bool rebind = false)
    {
        if (!rebind && ReferenceEquals(_cardsSource?.Source, items)) return;
        // The repeater listens through a guard so an ItemsRepeater rejection
        // (a change reaching it mid-layout) resyncs this row instead of
        // throwing into the Home reconciler and aborting the section update.
        var previous = _cardsSource;
        var next = new RepeaterItemsSource<MediaItem>(items, DispatcherQueue)
        {
            CaptureResyncOperation = IsHomeRow ? static () => HomeViewModel.CurrentUndoRestoreOperation : null,
            MeasureResync = IsHomeRow ? MeasureHomeRowRender : null,
        };
        next.Resyncing += CardsSource_Resyncing;
        next.Resynced += CardsSource_Resynced;
        next.GaveUp += CardsSource_GaveUp;
        try
        {
            CardsRepeater.ItemsSource = next;
        }
        catch
        {
            // The repeater may already hold the new guard when its change
            // handling throws. Put the previous guard back, then keep only the
            // guard the repeater is actually bound to and dispose the rest: it
            // must never hold a disposed guard, and only one guard may observe
            // the model.
            if (previous != null && ReferenceEquals(CardsRepeater.ItemsSource, next))
            {
                try { CardsRepeater.ItemsSource = previous; }
                catch (Exception restoreEx) { App.RecordUiDiagnostic($"SectionRow restoring the previous cards source failed hr=0x{restoreEx.HResult:X8}"); }
            }
            var held = CardsRepeater.ItemsSource;
            var bound = ReferenceEquals(held, next) ? next
                : previous != null && ReferenceEquals(held, previous) ? previous
                : null;
            if (!ReferenceEquals(bound, next)) next.Dispose();
            if (previous != null && !ReferenceEquals(bound, previous)) previous.Dispose();
            // With neither guard bound, clear the source so the next
            // UpdateSection (model change or reload) binds the repeater again.
            _cardsSource = bound;
            if (bound == null)
                App.RecordUiDiagnostic("SectionRow cards binding failed and the repeater holds neither guard; rebinding on the next update");
            // The repeater did not take the binding cleanly, so its view may
            // be out of step: the next model change (or reload) resyncs it.
            bound?.MarkStale();
            if (!IsLoaded) bound?.Detach();
            throw;
        }
        _cardsSource = next;
        previous?.Dispose();
        // An unloaded row observes the model only once it loads again.
        if (!IsLoaded) next.Detach();
    }

    private void CardsSource_GaveUp()
    {
        // The repeater rejected every recovery Reset. A fresh guard gives it a
        // new ItemsSourceView over the model as it is now, so the row converges
        // instead of showing stale cards until its next change. An unloaded
        // row is rebound when it loads again.
        if (!IsLoaded || _cardsSource is not { } stale) return;
        try
        {
            BindCards(stale.Source, rebind: true);
        }
        catch (Exception ex)
        {
            // Rejected as well, whatever the error: BindCards left the repeater
            // on a live guard marked stale, or unbound, so the next model
            // change or reload retries. This runs from the dispatcher or
            // Loaded, where a rethrow would only abandon the recovery.
            App.RecordUiDiagnostic($"SectionRow rebind after rejected resyncs failed type={ex.GetType().Name} hr=0x{ex.HResult:X8}");
            return;
        }
        // The rebind recycled every card; hand keyboard focus back as a
        // recovery Reset would.
        CardsSource_Resynced();
    }

    private void CardsSource_Resyncing()
    {
        // The guard's recovery Reset recycles every card, the focused one
        // included. Remember which item held keyboard focus so it gets it back.
        _resyncFocusItem = null;
        if (XamlRoot == null || FocusManager.GetFocusedElement(XamlRoot) is not UIElement focused) return;
        MediaItem? item = null;
        for (DependencyObject? node = focused; node != null; node = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(node))
        {
            // Realized cards sit under the repeater's layout panel, not
            // directly under it, so take the nearest card and require only
            // that the repeater is an ancestor.
            if (ReferenceEquals(node, CardsRepeater))
            {
                if (item == null) return;
                _resyncFocusItem = item;
                _resyncFocusState = focused.FocusState == FocusState.Unfocused ? FocusState.Programmatic : focused.FocusState;
                return;
            }
            // The templates use x:Bind, so the card's item is not its DataContext.
            item ??= node switch
            {
                IMediaItemOwner owner => owner.MediaItem,
                AudiobookSquareCard audiobook => audiobook.MediaItem,
                _ => null,
            };
        }
    }

    private void CardsSource_Resynced()
    {
        var item = _resyncFocusItem;
        _resyncFocusItem = null;
        if (item == null || !IsLoaded || _cardsSource is not { } source) return;
        var index = -1;
        for (var i = 0; i < source.Count; i++)
            if (ReferenceEquals(source[i], item)) { index = i; break; }
        // The reconciler replaces a changed item with a new object under the
        // same ContentId, so the focused card may now hold that object.
        if (index < 0 && !string.IsNullOrEmpty(item.ContentId))
        {
            for (var i = 0; i < source.Count; i++)
                if (source[i] is MediaItem candidate && string.Equals(candidate.ContentId, item.ContentId, StringComparison.Ordinal)) { index = i; break; }
        }
        // A card whose item left the row has nothing to return focus to.
        if (index < 0) return;
        var element = CardsRepeater.GetOrCreateElement(index);
        element.UpdateLayout();
        var state = _resyncFocusState;
        if (element is SlicedContent slot && XamlRoot is { } focusRoot)
        {
            var activation = _activationGeneration;
            var focusAfterReset = FocusManager.GetFocusedElement(focusRoot);
            slot.WhenBuilt(content =>
            {
                if (IsLoaded && activation == _activationGeneration && ReferenceEquals(source, _cardsSource) &&
                    ReferenceEquals(XamlRoot, focusRoot) && ReferenceEquals(FocusManager.GetFocusedElement(focusRoot), focusAfterReset) &&
                    content is PosterCard poster && poster.IsCurrentPresentation?.Invoke() != false)
                    poster.Focus(state);
            });
            return;
        }
        var target = element is Control { IsTabStop: true } card ? card : FocusManager.FindFirstFocusableElement(element) as Control;
        target?.Focus(state);
    }

    private void RestoreScrollPositionAfterRebind(bool preserveOffset, double previousOffset)
    {
        // A rebind before an earlier restore landed keeps that earlier target.
        var pendingOffset = _pendingRestoreOffset;
        CancelPendingOffsetRestore();
        // The row's own animated navigation may still be short of its target;
        // land it there rather than at the offset it had mid-animation.
        var navigationTarget = _navigationTargetOffset;
        _navigationTargetOffset = null;
        if (!preserveOffset)
        {
            CardsScrollViewer.ChangeView(0, null, null, disableAnimation: true);
            return;
        }

        var targetOffset = Math.Max(0, pendingOffset ?? navigationTarget ?? previousOffset);
        if (targetOffset <= 1)
            return;

        var activation = _activationGeneration;
        var restore = _offsetRestoreGeneration;
        var section = Section;
        _pendingRestoreOffset = targetOffset;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (restore != _offsetRestoreGeneration) return;
            _pendingRestoreOffset = null;
            if (!IsLoaded || activation != _activationGeneration || !ReferenceEquals(section, Section)) return;
            // A rebind can only pull the offset back toward the start, so a
            // forward move since then is the user's and must not be undone.
            if (CardsScrollViewer.HorizontalOffset > targetOffset + 1) return;
            var clamped = Math.Clamp(targetOffset, 0, CardsScrollViewer.ScrollableWidth);
            // Restoring the mounted position is not new forward navigation.
            _lastHorizontalOffset = clamped;
            CardsScrollViewer.ChangeView(clamped, null, null, disableAnimation: true);
            UpdateScrollBounds();
        });
    }

    /// <summary>Retires a queued rebind restore once the user scrolls.</summary>
    private void CancelPendingOffsetRestore()
    {
        ++_offsetRestoreGeneration;
        _pendingRestoreOffset = null;
    }

    private void CancelPendingOffsetRestoreIfMovedForward(double offset)
    {
        if (_pendingRestoreOffset is { } target && offset > target + 1)
            CancelPendingOffsetRestore();
    }

    /// <summary>
    /// Hands a queued rebind restore over to the row's own navigation, so the
    /// navigation starts from the restored position instead of discarding it.
    /// </summary>
    private double? TakePendingOffsetRestore()
    {
        if (_pendingRestoreOffset is not { } target) return null;
        CancelPendingOffsetRestore();
        // Measure the rebound extent so the restored base is not clamped short.
        CardsScrollViewer.UpdateLayout();
        return Math.Clamp(Math.Max(target, CardsScrollViewer.HorizontalOffset), 0, CardsScrollViewer.ScrollableWidth);
    }

    /// <summary>
    /// Starts the row's own navigation and remembers where it lands. It animates unless
    /// Windows animation effects are off; then it jumps (official #4311 reduced motion).
    /// </summary>
    private void NavigateTo(double target)
    {
        _navigationTargetOffset = Math.Abs(target - CardsScrollViewer.HorizontalOffset) > 1 ? target : null;
        CardsScrollViewer.ChangeView(target, null, null, disableAnimation: !SystemMotion.AnimationsEnabled);
    }

    private void UpdateSectionVisibility(HomeSectionWithItems section)
    {
        var completedEmpty = section.LoadCompleted
            && !section.LoadFailed
            && section.Items.Count == 0 && !section.HoldsCollections;
        Visibility = completedEmpty ? Visibility.Collapsed : Visibility.Visible;
    }

    // Only predict from the layout while loading. Once cards arrive, their kind decides.
    private bool IsCollectionRow => Section is { HoldsCollections: true } or
        { SectionType: "collection_posters", LoadCompleted: false, LoadFailed: false, Items.Count: 0 };

    private void UpdateNavigationPresentation()
    {
        if (ExploreAllBtn == null || TitleLinkBtn == null || SectionTitle == null) return;
        // A row of collections has no Explore all: its collections are the whole row, and each has its own page.
        var canOpen = OnViewAll != null && !IsCollectionRow;
        var hasTarget = canOpen && !_headingPending;
        var titleLink = hasTarget && (UseTitleViewLink || UseSectionBrowseLinks);
        TitleLinkBtn.Visibility = titleLink
            ? Visibility.Visible : Visibility.Collapsed;
        SectionTitle.Visibility = titleLink || _headingPending
            ? Visibility.Collapsed : Visibility.Visible;
        HeadingPlaceholder.Visibility = _headingPending ? Visibility.Visible : Visibility.Collapsed;
        // The title link and Explore all are higher than the heading's line; a pending header is as high as they will make it.
        HeadingPlaceholder.MinHeight = canOpen ? ExploreAllBtn.MinHeight : 0;
        ExploreAllBtn.Visibility = hasTarget && (!UseTitleViewLink || UseSectionBrowseLinks)
            ? Visibility.Visible : Visibility.Collapsed;
        TitleViewSuffix.Visibility = UseSectionBrowseLinks ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>
    /// Populate the skeleton row with 7 placeholder cards (matching the
    /// webui <c>SectionLoadingRow</c>). Cards are lightweight
    /// <see cref="SkeletonPoster"/> instances pulsing opacity.
    /// </summary>
    private void BuildSkeletonRow()
    {
        if (IsHomeRow)
        {
            SizeHomeSkeletonRow(ActualWidth);
            return;
        }
        if (SkeletonPanel.Children.Count > 0) return;
        for (int i = 0; i < 7; i++)
        {
            var skeleton = new SkeletonPoster();
            skeleton.SetResponsiveWidth(GetSkeletonWidth(ActualWidth));
            SkeletonPanel.Children.Add(skeleton);
        }
    }

    // Home's loading row has the card width, artwork shape and caption of the row that replaces it (official #6555,
    // SectionRowShape), and as many cards as reach its right edge.
    private void SizeHomeSkeletonRow(double rowWidth)
    {
        if (Section is not { } section) return;
        if (rowWidth <= 0) rowWidth = double.IsNaN(Width) ? 1280 : Width;
        var viewport = WebUiViewport.Width(this, rowWidth);
        var shape = SectionRowShape.For(section);
        var cardWidth = shape.Card switch
        {
            SectionRowCard.AudiobookSquare => SectionSkeletonCard.AudiobookSquareWidth,
            SectionRowCard.Landscape => LandscapeWidthForViewport(viewport),
            _ => PosterWidthForViewport(viewport, shape.PosterSize(_uiCustomizationService.CardPresentation.PosterSize)),
        };
        var spacing = viewport < 1024 ? 16d : 20d;
        SkeletonPanel.Spacing = spacing;
        var count = SectionSkeletonCard.CountForWidth(rowWidth, cardWidth, spacing);
        while (SkeletonPanel.Children.Count > count) SkeletonPanel.Children.RemoveAt(SkeletonPanel.Children.Count - 1);
        while (SkeletonPanel.Children.Count < count) SkeletonPanel.Children.Add(new SectionSkeletonCard());
        foreach (var card in SkeletonPanel.Children.OfType<SectionSkeletonCard>()) card.SetShape(shape, cardWidth);
    }

    private static double LandscapeWidthForViewport(double width) => width < 640 ? 260d : 315d;

    // ─── Scroll bounds tracking ─────────────────────────────────────────

    private void CardsScrollViewer_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        // Initial layout can already be within one viewport of the tail on
        // wide displays. Wait for forward movement or explicit navigation.
        var offset = CardsScrollViewer.HorizontalOffset;
        if (!e.IsIntermediate) _navigationTargetOffset = null;
        CancelPendingOffsetRestoreIfMovedForward(offset);
        // Custom drags arm once in PointerMoved, not on each scroll update.
        if (_dragPointerId == null && offset > _lastHorizontalOffset + 1) _completionDemandArmed = true;
        _lastHorizontalOffset = offset;
        UpdateScrollBounds();
    }

    private void CardsScrollViewer_ViewChanging(object? sender, ScrollViewerViewChangingEventArgs e)
        => CancelPendingOffsetRestoreIfMovedForward(e.FinalView.HorizontalOffset);

    private void CardsScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // A vertically clipped row can measure with a zero-width viewport.
        // Its realization rect stays empty when the scroller gets its width,
        // so the repeater needs an explicit chance to join the idle queue.
        if (e.NewSize.Width > 0 && e.NewSize.Width != e.PreviousSize.Width)
            CardsRepeater.InvalidateMeasure();
        UpdateScrollBounds();
    }

    private void CardsScrollViewer_GotFocus(object sender, RoutedEventArgs e)
    {
        _hasKeyboardFocus = true;
        UpdateArrowsOpacity();
    }

    private void CardsScrollViewer_LostFocus(object sender, RoutedEventArgs e)
    {
        _hasKeyboardFocus = false;
        UpdateArrowsOpacity();
    }

    private void CardsScrollViewer_KeyDown(object sender, KeyRoutedEventArgs e) => e.Handled = HandleNavigationKey(e.Key);

    private bool HandleNavigationKey(VirtualKey key)
    {
        switch (key)
        {
            case VirtualKey.Left:
                ScrollByPage(-1);
                return true;
            case VirtualKey.Right:
                ScrollByPage(1);
                return true;
            case VirtualKey.Home:
                CancelPendingOffsetRestore();
                NavigateTo(0);
                return true;
            case VirtualKey.End:
                TakePendingOffsetRestore();
                _completionDemandArmed = true;
                NavigateTo(CardsScrollViewer.ScrollableWidth);
                UpdateScrollBounds();
                return true;
        }
        return false;
    }

    private void CardsScrollViewer_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(CardsScrollViewer);
        if (!point.Properties.IsLeftButtonPressed && !point.IsInContact)
            return;

        ResetDragState();
        _dragPointerId = e.Pointer.PointerId;
        _dragStartX = point.Position.X;
        _dragStartOffset = _pendingRestoreOffset ?? CardsScrollViewer.HorizontalOffset;
        _isDragging = false;
    }

    private void CardsScrollViewer_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_dragPointerId != e.Pointer.PointerId)
            return;

        var point = e.GetCurrentPoint(CardsScrollViewer);
        var delta = point.Position.X - _dragStartX;
        if (!_isDragging)
        {
            if (Math.Abs(delta) < DragThreshold)
                return;

            _isDragging = CardsScrollViewer.CapturePointer(e.Pointer);
            if (!_isDragging)
            {
                ResetDragState();
                return;
            }
            if (TakePendingOffsetRestore() is { } restored) _dragStartOffset = restored;
            _navigationTargetOffset = null;
        }

        var target = Math.Clamp(
            _dragStartOffset - delta,
            0,
            CardsScrollViewer.ScrollableWidth);
        if (delta < 0) ArmDragCompletionDemand();
        // A deferred ViewChanged after release is still part of this drag.
        _lastHorizontalOffset = target;
        CardsScrollViewer.ChangeView(target, null, null, disableAnimation: true);
        UpdateScrollBounds();
        e.Handled = true;
    }

    private void CardsScrollViewer_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_dragPointerId != e.Pointer.PointerId)
            return;

        var handled = _isDragging;
        if (_isDragging)
            CardsScrollViewer.ReleasePointerCapture(e.Pointer);
        ResetDragState();
        e.Handled = handled;
    }

    private void CardsScrollViewer_PointerCanceled(object sender, PointerRoutedEventArgs e)
        => ResetDragState();

    private void CardsScrollViewer_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
        => ResetDragState();

    private void ArmDragCompletionDemand()
    {
        if (_dragCompletionDemandStarted) return;
        _dragCompletionDemandStarted = true;
        _completionDemandArmed = true;
    }

    private void ResetDragState()
    {
        _dragPointerId = null;
        _isDragging = false;
        _dragCompletionDemandStarted = false;
        _completionDemandArmed = false;
    }

    private void UpdateScrollBounds()
    {
        double extent = CardsScrollViewer.ExtentWidth;
        double viewport = CardsScrollViewer.ViewportWidth;
        double offset = CardsScrollViewer.HorizontalOffset;

        _canScrollPrev = offset > 1;
        // Only callers with a completion consumer can navigate beyond the
        // loaded tail. Library rows share the model but have no such consumer.
        _canScrollNext = (offset < extent - viewport - 1 && extent > viewport + 1)
            || (OnNearEnd != null && Section is { CanComplete: true, LoadCompleted: true });

        ScrollLeftBtn.IsEnabled = _canScrollPrev;
        ScrollRightBtn.IsEnabled = _canScrollNext;
        UpdateArrowsOpacity();

        // Edge fade gradients match the scroll-button enabled state — fade in
        // only when there's more content in that direction.
        LeftFadeGradient.Opacity = _canScrollPrev ? 1.0 : 0.0;
        RightFadeGradient.Opacity = _canScrollNext ? 1.0 : 0.0;
        if (IsLoaded && _completionDemandArmed && OnNearEnd is { } onNearEnd
            && Section is { CanComplete: true, LoadCompleted: true } section && viewport > 0 && extent > 0
            && extent - viewport - offset <= viewport)
        {
            // Consume this gesture. Size/presentation changes at the same offset
            // are not fresh demand after a completion cycle has failed.
            _completionDemandArmed = false;
            onNearEnd(section);
        }
    }

    // ─── Hover-reveal ───────────────────────────────────────────────────

    private void RootGrid_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _isHovered = true;
        UpdateArrowsOpacity();
    }

    private void RootGrid_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        _isHovered = false;
        UpdateArrowsOpacity();
    }

    private void UpdateArrowsOpacity()
    {
        // WebUI reveals carousel edge arrows on hover/focus-visible. The
        // optional Explore all header action is controlled separately by the
        // page that owns the section.
        bool show = (_isHovered || _hasKeyboardFocus) && (_canScrollPrev || _canScrollNext);
        double target = show ? 1.0 : 0.0;
        ArrowsPanel.IsHitTestVisible = show;
        if (PinSectionBtn.Visibility == Visibility.Visible)
            PinSectionBtn.Opacity = _isPinned || _isHovered ? 1.0 : 0.0;
        if (Math.Abs(ArrowsPanel.Opacity - target) < 0.01) return;

        var anim = new DoubleAnimation
        {
            To = target,
            Duration = new Duration(TimeSpan.FromMilliseconds(140)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(anim, ArrowsPanel);
        Storyboard.SetTargetProperty(anim, "Opacity");
        var sb = new Storyboard();
        sb.Children.Add(anim);
        sb.Begin();

    }

    private void UpdatePinAvailability()
    {
        var canPin = _libraryId is > 0 && IsBrowseSupported(Section?.SectionType) && !IsCollectionRow;
        PinSectionBtn.Visibility = canPin && !_headingPending ? Visibility.Visible : Visibility.Collapsed;
        if (!canPin) _isPinned = false;
        UpdatePinVisual();
    }

    private void SyncPinState()
    {
        if (_libraryId is not > 0 || Section == null || !IsBrowseSupported(Section.SectionType) || IsCollectionRow)
            return;
        _isPinned = App.MainWindowInstance is MainWindow window
            && window.IsSidebarPin(_libraryId.Value, "section", Section.Id);
        UpdatePinVisual();
    }

    private async void PinSection_Click(object sender, RoutedEventArgs e)
    {
        if (_libraryId is not > 0 || Section == null) return;
        PinSectionBtn.IsEnabled = false;
        try
        {
            if (App.MainWindowInstance is not MainWindow window) return;
            _isPinned = await window.ToggleSidebarPinAsync(
                _libraryId.Value, "section", Section.Id, Section.Title);
            UpdatePinVisual();
        }
        catch
        {
            // Pinning is a convenience action; keep the carousel usable if a
            // transient settings write fails.
        }
        finally
        {
            PinSectionBtn.IsEnabled = true;
        }
    }

    private void UpdatePinVisual()
    {
        if (PinSectionBtn == null) return;
        PinSectionIcon.Glyph = _isPinned ? "\uE841" : "\uE840";
        PinSectionBtn.Opacity = _isPinned || _isHovered ? 1.0 : 0.0;
        UpdatePinLabel();
    }

    // Official #4294: the localized action names the button and the row's shown
    // title describes it (the WebUI's aria-label plus aria-describedby), so a screen
    // reader can tell one row's pin from the next. UpdateTitle also calls this, so a
    // language change or a refreshed title updates it.
    private void UpdatePinLabel()
    {
        if (PinSectionBtn == null || SectionTitle == null) return;
        var label = SiloPlayer.Core.Localization.AppStrings.Get(
            _isPinned ? "web.home.sectionRow.unpin" : "web.home.sectionRow.pin");
        ToolTipService.SetToolTip(PinSectionBtn, label);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(PinSectionBtn, label);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(PinSectionBtn, SectionTitle.Text);
    }

    // ─── Explore all ────────────────────────────────────────────────────

    private void ExploreAll_Click(object sender, RoutedEventArgs e)
    {
        OnViewAll?.Invoke();
    }

    private void TitleLink_Click(object sender, RoutedEventArgs e)
    {
        OnViewAll?.Invoke();
    }

    private void SectionRow_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateThemeFadeColors();
        ApplyResponsiveCardWidths(e.NewSize.Width);
    }

    private void ApplyResponsiveCardWidths(double width)
    {
        if (width <= 0) return;
        if (IsHomeRow && SkeletonPanel.Children.Count > 0) SizeHomeSkeletonRow(width);
        width = WebUiViewport.Width(this, width);
        _viewportWidth = width;

        var gutter = width < 640 ? 16d
            : width < 1024 ? 24d
            : width < 1280 ? 40d
            : 48d;
        var posterWidth = PosterWidthForViewport(width, _uiCustomizationService.CardPresentation.PosterSize);
        var landscapeWidth = LandscapeWidthForViewport(width);

        var edgeMargin = new Thickness(gutter, 0, gutter, 0);
        SectionHeader.Margin = new Thickness(gutter, 0, gutter, 20);
        CardsRepeater.Margin = edgeMargin;
        SkeletonPanel.Margin = edgeMargin;
        ErrorPanel.Margin = edgeMargin;
        SectionRowLayout.SetSpacing(CardsRepeater, width < 1024 ? 16 : 20);

        foreach (var child in SkeletonPanel.Children.OfType<SkeletonPoster>())
            child.SetResponsiveWidth(GetSkeletonWidth(width));

        var posterChanged = Math.Abs(_posterWidth - posterWidth) >= 0.1;
        var landscapeChanged = Math.Abs(_landscapeWidth - landscapeWidth) >= 0.1;
        var captionHeight = _uiCustomizationService.CardCaptionHeight;
        var slicedCaptionChanged = _posterBuildIsCurrent != null && _slicedCaptionHeight != captionHeight;
        if (!posterChanged && !landscapeChanged && !slicedCaptionChanged) return;
        _posterWidth = posterWidth;
        _landscapeWidth = landscapeWidth;
        _slicedCaptionHeight = captionHeight;
        SizeRealizedCards();
    }

    private void SizeRealizedCards()
    {
        if (Section == null) return;
        for (var i = 0; i < Section.Collections.Count; i++)
            if (CardsRepeater.TryGetElement(i) is CollectionPosterCard collection) collection.SetCardWidth(_posterWidth);
        for (var i = 0; i < Section.Items.Count; i++)
        {
            if (CardsRepeater.TryGetElement(i) is PosterCard card)
                card.SetCatalogGridLayout(CoverWidth);
            else if (CardsRepeater.TryGetElement(i) is SlicedContent slot)
                SizePosterSlot(slot, Section.Items[i]);
            else if (CardsRepeater.TryGetElement(i) is LandscapeCard landscape)
                landscape.SetCardWidth(landscape.UsePosterAspect ? CoverWidth : _landscapeWidth);
        }
    }

    internal static double PosterWidthForViewport(double width, string? posterSize) => posterSize switch
        {
            "compact" => width < 640 ? 120d : width < 1024 ? 140d : 160d,
            "large" => width < 640 ? 170d : width < 1024 ? 195d : 220d,
            _ => width < 640 ? 140d : width < 1024 ? 160d : 185d,
        };

    private void SizePosterSlot(SlicedContent slot, MediaItem item)
    {
        slot.Width = _posterWidth;
        slot.Height = _posterWidth * 1.5 + _uiCustomizationService.CardCaptionHeight;
        if (slot.BuiltContent is PosterCard card) card.SetCatalogGridLayout(_posterWidth);
        // The placeholder has the shape of the cover that replaces it.
        else slot.SetPosterPlaceholder(SectionRowShape.HasSquareCover(item.Type) ? _posterWidth : _posterWidth * 1.5,
            (CornerRadius)Application.Current.Resources["PosterCornerRadius"]);
    }

    private void CardsRepeater_ElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        // A Reset can leave card preparation to a later WinUI layout pass.
        // Time our presentation work there without forcing layout on Reset.
        // Synchronous preparation during recovery is already timed by the Reset.
        using var stall = IsHomeRow && IsLoaded && _cardsSource is not { IsResyncing: true }
            ? MeasureHomeRowRender(HomeViewModel.CurrentUndoRestoreOperation) : default;
        App.RecordUiDiagnostic($"SectionRow prepared type={Section?.SectionType} index={args.Index} count={Section?.Items.Count} loaded={IsLoaded}");
        if (args.Element is CollectionPosterCard collection)
            collection.SetCardWidth(_posterWidth);
        else if (args.Element is PosterCard card)
            card.SetCatalogGridLayout(CoverWidth);
        else if (args.Element is SlicedContent slot && _posterBuildIsCurrent is { } isCurrent &&
            Section is { } section && args.Index >= 0 && args.Index < section.Items.Count)
        {
            var item = section.Items[args.Index];
            bool IsCurrent() => isCurrent() && ReferenceEquals(Section, section) && section.Items.Contains(item);
            if (!_preparedFirstPoster)
            {
                _preparedFirstPoster = true;
                // Keep cold template initialization and first data binding on separate turns.
                slot.Prepare(CreatePoster, IsCurrent, element => BindPoster((PosterCard)element, item, IsCurrent));
            }
            else slot.Prepare(() => BindPoster(CreatePoster(), item, IsCurrent), IsCurrent);
            SizePosterSlot(slot, item);
        }
        else if (args.Element is LandscapeCard landscape)
            landscape.SetCardWidth(landscape.UsePosterAspect ? CoverWidth : _landscapeWidth);
    }

    private static PosterCard CreatePoster()
    {
        using var timing = LibraryPerformanceTrace.Measure("for-you-poster-template", 3);
        return new PosterCard();
    }

    private PosterCard BindPoster(PosterCard poster, MediaItem item, Func<bool> isCurrent)
    {
        using var timing = LibraryPerformanceTrace.Measure("for-you-poster-binding", 3);
        poster.SetCatalogGridLayout(_posterWidth);
        poster.IsCurrentPresentation = isCurrent;
        poster.MediaItem = item;
        return poster;
    }

    private static double GetSkeletonWidth(double width) => width < 640 ? 130d
        : width < 1024 ? 150d
        : 178d;

    private void UpdateThemeFadeColors()
    {
        if (Application.Current.Resources["AppBackgroundColor"] is not Windows.UI.Color background)
            return;
        var solid = Microsoft.UI.ColorHelper.FromArgb(255, background.R, background.G, background.B);
        var clear = Microsoft.UI.ColorHelper.FromArgb(0, background.R, background.G, background.B);
        LeftFadeSolid.Color = RightFadeSolid.Color = solid;
        LeftFadeClear.Color = RightFadeClear.Color = clear;
    }

    private void RetrySection_Click(object sender, RoutedEventArgs e)
    {
        if (Section != null)
            OnRetry?.Invoke(Section);
    }


    // ─── Scroll actions ─────────────────────────────────────────────────

    private void ScrollLeft_Click(object sender, RoutedEventArgs e)
    {
        ScrollByPage(-1);
    }

    private void ScrollRight_Click(object sender, RoutedEventArgs e)
    {
        ScrollByPage(1);
    }

    private void ScrollByPage(int direction)
    {
        var baseOffset = TakePendingOffsetRestore() ?? CardsScrollViewer.HorizontalOffset;
        if (direction > 0) _completionDemandArmed = true;
        var page = Math.Max(240, CardsScrollViewer.ViewportWidth * 0.82);
        var target = Math.Clamp(
            baseOffset + (page * direction),
            0,
            CardsScrollViewer.ScrollableWidth);
        NavigateTo(target);
        // ChangeView need not raise ViewChanged when already at the end.
        UpdateScrollBounds();
    }
}
