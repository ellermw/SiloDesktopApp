using SiloPlayer.Core.Localization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Navigation;
using System.Text.Json;
using SiloPlayer.Controls;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.ViewModels;

namespace SiloPlayer.Views;

public sealed partial class HomePage : Page
{
    public HomeViewModel ViewModel { get; }
    private bool _eventsAttached;
    // Tracks whether the section panel has been populated for the current
    // data. When the user navigates away and back, skip rebuilding so we
    // don't spike the UI thread tearing down and rebuilding ~60 PosterCards.
    private bool _contentBuilt;
    private bool _pageActive;
    private long _activationGeneration;
    private long _renderedSurfaceGeneration = -1;
    private bool _isRefreshingLayout;
    private string? _failedHeroSectionId;
    private int _lastRenderedRevision = -1;
    private readonly EventChannelClient _eventChannel;
    private readonly AuthService _authService;
    private readonly SettingsService _settings;
    private readonly SiloPlayer.Services.UICustomizationService _uiCustomization;
    private bool _heroSlotShown;
    private IDisposable? _realtimeSubscription;

    public HomePage()
    {
        ViewModel = App.Services.GetRequiredService<HomeViewModel>();
        _eventChannel = App.Services.GetRequiredService<EventChannelClient>();
        _authService = App.Services.GetRequiredService<AuthService>();
        _settings = App.Services.GetRequiredService<SettingsService>();
        _uiCustomization = App.Services.GetRequiredService<SiloPlayer.Services.UICustomizationService>();
        this.InitializeComponent();
        InitializeOnNow();
        SiloPlayer.Services.AppLocalization.Register(this, () => { ViewModel.RefreshLocalization(); RefreshHeroLocale(); });
        ArtworkViewport.For(ContentScrollViewer);
        SmoothWheelScrolling.Attach(ContentScrollViewer);
        // WinUI's blocking memory collection runs while Home is still rather than in the next scroll.
        if (Content is Panel root) MemoryCheckWhileStill.Attach(root);
        // Reuse the mounted home surface instead of reconstructing its hero,
        // section rows, and cards on every top-level navigation.
        NavigationCacheMode = NavigationCacheMode.Required;
        SizeChanged += HomePage_SizeChanged;
    }

    private async void Page_Loaded(object sender, RoutedEventArgs e)
    {
        _pageActive = true;
        var activation = ++_activationGeneration;
        App.RecordUiDiagnostic($"Home loaded built={_contentBuilt} revision={ViewModel.RenderRevision} rows={ViewModel.Sections.Count}");
        try
        {
            Task load;
            using (UiStallLog.Shared.Measure("page-load-start", new(nameof(HomePage))))
            {
                AttachViewModelEvents();
                AttachRealtimeEvents();
                App.MainWindowInstance?.SyncHomeRealtimeActivity();
                ViewModel.SetActive(true);
                _isRefreshingLayout = true;
                // Before the layout arrives, so held rows are placed with the first sections.
                ActivateOnNow();
                load = ViewModel.LoadCommand.ExecuteAsync(null);
                // The load has already said whether it needs the skeleton.
                ShowLoadingShape();
            }
            await load;
            if (!_pageActive || activation != _activationGeneration) return;
            _isRefreshingLayout = false;
            SynchronizeContent("page-load-render");
            OfferWrapped();
        }
        catch (Exception ex)
        {
            if (!_pageActive || activation != _activationGeneration) return;
            _isRefreshingLayout = false;
            LocalLog.AppendException("home_error.txt", ex, "page_load");
            ViewModel.SetLocalizedMessage(nameof(ViewModel.ErrorMessage), () => SiloPlayer.Core.Localization.AppStrings.Get("web.home.page.loadFailedTitle"), value => ViewModel.ErrorMessage = value);
        }
    }

    public async Task CatchUpAfterReconnectAsync(SiloPlayer.Core.Api.ApiRequestContext context)
    {
        try { await Task.WhenAll(ViewModel.CatchUpAfterReconnectAsync(context), RefreshOnNowAsync()); }
        catch (Exception ex) { LocalLog.AppendException("home_error.txt", ex, "transport_catchup"); }
    }

    private void AttachViewModelEvents()
    {
        if (_eventsAttached) return;

        _eventsAttached = true;
        ViewModel.FeaturedSections.CollectionChanged += OnSectionsChanged;
        ViewModel.Sections.CollectionChanged += OnSectionsChanged;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        _uiCustomization.Changed += UICustomization_Changed;
    }

    private void AttachRealtimeEvents()
    {
        if (_realtimeSubscription != null) return;

        // Current WebUI subscribes these channels globally. Home responds by
        // invalidating mounted section queries and re-fetching them in place;
        // do the same without requiring a navigation round trip.
        _eventChannel.EventReceived += OnRealtimeEvent;
        _realtimeSubscription = _eventChannel.Subscribe("catalog", "user_state");
    }

    private void DetachRealtimeEvents()
    {
        _eventChannel.EventReceived -= OnRealtimeEvent;
        _realtimeSubscription?.Dispose();
        _realtimeSubscription = null;
    }

    private void OnRealtimeEvent(string channel, string eventName, JsonElement data)
    {
        if (string.Equals(channel, "catalog", StringComparison.OrdinalIgnoreCase))
        {
            ViewModel.QueueRealtimeRefresh(
                HomeRealtimeRefreshGate.ClassifyCatalogEvent(eventName, data));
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

        var change = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("change", out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        ViewModel.QueueUserStateRefresh(eventName, change);
    }

    private void HomePage_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateSectionRowWidths(e.NewSize.Width);

        // Breakpoints follow the whole window, as the loaded rows' do.
        var viewport = WebUiViewport.Width(this, e.NewSize.Width);
        var heroHeight = HeroPlaceholderHeight(e.NewSize);
        InitialHeroSkeleton.Height = heroHeight;
        HeroLoadingSkeleton.Height = heroHeight;
        HeroErrorPanel.Height = heroHeight;

        var gutter = viewport >= 1280 ? 48d
            : viewport >= 1024 ? 40d
            : viewport >= 640 ? 24d
            : 16d;
        var sectionPadding = new Thickness(gutter, 0, gutter, 0);
        LoadingSectionOne.Padding = sectionPadding;
        LoadingSectionTwo.Padding = sectionPadding;
        LoadingSectionThree.Padding = sectionPadding;
        EmptyHomeState.Margin = new Thickness(gutter, 0, gutter, 40);
        SizeLoadingRows(e.NewSize.Width);
        ApplyTopPadding(e.NewSize.Width);

        var errorGutter = viewport >= 1024 ? 48 : viewport >= 640 ? 24 : 16;
        var errorBottom = viewport >= 1024 ? 64 : viewport >= 640 ? 48 : 40;
        HeroErrorPanel.Padding = new Thickness(errorGutter, 0, errorGutter, errorBottom);
    }

    // The height HeroCarousel gives itself: a share of the window, not of this page.
    private double HeroPlaceholderHeight(Windows.Foundation.Size page)
    {
        var (width, height) = XamlRoot?.Content is FrameworkElement { ActualHeight: > 0 } root
            ? (root.ActualWidth, root.ActualHeight) : (page.Width, page.Height);
        return Math.Clamp(height * (width >= 1024 ? 0.66 : 0.54), 380, 760);
    }

    // Before the layout arrives: the banner only when this profile's Home had one last time.
    private void ShowLoadingShape()
    {
        InitialHeroSkeleton.Visibility = HomeBannerHint.Get(
            _settings.Load(), _authService.ConfiguredServerUrl, _authService.SelectedProfileId)
            ? Visibility.Visible : Visibility.Collapsed;
        SizeLoadingRows(ActualWidth);
        ApplyTopPadding(ActualWidth);
    }

    // Three rows of poster placeholders, as many cards as reach the right edge.
    private void SizeLoadingRows(double pageWidth)
    {
        if (!ViewModel.IsLoading)
        {
            // Nothing keeps pulsing behind the loaded page.
            LoadingCardsOne.Children.Clear();
            LoadingCardsTwo.Children.Clear();
            LoadingCardsThree.Children.Clear();
            return;
        }
        if (double.IsNaN(pageWidth) || pageWidth <= 0) return;
        var viewport = WebUiViewport.Width(this, pageWidth);
        var shape = SectionRowShape.For("recently_added", null);
        var cardWidth = SectionRow.PosterWidthForViewport(viewport, _uiCustomization.CardPresentation.PosterSize);
        var spacing = viewport < 1024 ? 16d : 20d;
        var count = SectionSkeletonCard.CountForWidth(pageWidth, cardWidth, spacing);
        foreach (var cards in new[] { LoadingCardsOne, LoadingCardsTwo, LoadingCardsThree })
        {
            cards.Spacing = spacing;
            while (cards.Children.Count > count) cards.Children.RemoveAt(cards.Children.Count - 1);
            while (cards.Children.Count < count) cards.Children.Add(new SectionSkeletonCard());
            foreach (var card in cards.Children.OfType<SectionSkeletonCard>()) card.SetShape(shape, cardWidth);
        }
    }

    // Without a banner the page starts 24 down, 56 from 1024 (official Home: pt-6 lg:pt-14).
    private void ApplyTopPadding(double pageWidth)
    {
        var top = WebUiViewport.Width(this, pageWidth) >= 1024 ? 56d : 24d;
        ContentPanel.Padding = new Thickness(0, _heroSlotShown ? 0 : top, 0, 8);
        LoadingSkeletonPanel.Padding = new Thickness(0, InitialHeroSkeleton.Visibility == Visibility.Visible ? 0 : top, 0, 8);
    }

    private void UICustomization_Changed(object? sender, EventArgs e)
        => DispatcherQueue.TryEnqueue(() => { if (_pageActive) SizeLoadingRows(ActualWidth); });

    // Remember whether this profile's Home has a banner once that is settled, keyed to the profile Home opened with
    // (the active one can change while this Home is still loading), so its next cold load reserves one only then.
    private void RecordHeroBannerHint()
    {
        if (!ViewModel.HasLoadedLayout || ViewModel.SurfaceContext is not { } surface) return;
        var hero = ViewModel.FeaturedSections.FirstOrDefault();
        if (hero is { LoadCompleted: false, LoadFailed: false }) return;
        var shown = hero != null && (hero.LoadFailed || hero.Items.Count > 0);
        var settings = _settings.Load();
        if (HomeBannerHint.Set(settings, surface.BaseUrl, ViewModel.LoadedProfileId, shown))
            _ = SaveBannerHintAsync(settings);
    }

    private async Task SaveBannerHintAsync(SiloPlayer.Core.Models.AppSettings settings)
    {
        try { await _settings.SaveInBackground(settings); }
        catch (Exception ex) { LocalLog.AppendException("home_error.txt", ex, "banner_hint"); }
    }

    private void BuildContent()
    {
        // Web parity (Home.tsx renderHeroSlot): the hero banner renders the FIRST
        // featured section only, capped to that section's item_limit. It does NOT
        // merge items from multiple featured sections.
        RefreshHero();

        // Non-featured sections as rows, with the On Now rows among them
        RetireOnNowRows();
        SectionsPanel.Children.Clear();
        foreach (var slot in HomeSlots())
        {
            // F12: sections with empty Items are still loading (skeleton shown
            // by SectionRow). Include them so skeletons render.
            SectionsPanel.Children.Add(slot.Section != null ? (FrameworkElement)CreateSectionRow(slot.Section) : CreateOnNowRow(slot.Row!));
        }

        // Empty state matches the current WebUI and links to the per-profile
        // Home Screen editor.
        UpdateEmptyHomeState();
    }

    private void SynchronizeContent(string operation)
    {
        if (!_pageActive) return;
        using var stall = UiStallLog.Shared.Measure(operation, new(nameof(HomePage)));
        if (!_contentBuilt || _renderedSurfaceGeneration != ViewModel.SurfaceGeneration)
        {
            // A different authority must never inherit the previous profile's
            // controls. Same-owner revisions describe data changes, not a
            // reason to discard the cached visual surface.
            BuildContent();
            _contentBuilt = true;
            _renderedSurfaceGeneration = ViewModel.SurfaceGeneration;
        }
        else
        {
            ReconcileRows(refreshSections: true);
            RefreshHeroIfChanged();
            UpdateEmptyHomeState();
        }
        _lastRenderedRevision = ViewModel.RenderRevision;
        RecordHeroBannerHint();
        UpdateUndoBanner();
        ObserveStartupHome();
    }

    /// <summary>
    /// Keeps every row that stays in its control, inserts the new ones and moves what moved, section rows and On Now
    /// rows alike. Section rows are refreshed only when the sections changed.
    /// </summary>
    private void ReconcileRows(bool refreshSections)
    {
        var slots = HomeSlots();
        var ids = slots.Where(slot => slot.Section != null).Select(slot => slot.Section!.Id).ToHashSet(StringComparer.Ordinal);
        var feeds = slots.Where(slot => slot.Row != null).Select(slot => slot.Row!).ToHashSet();
        for (var i = SectionsPanel.Children.Count - 1; i >= 0; i--)
        {
            var child = SectionsPanel.Children[i];
            if (child is SectionRow { Section: { } kept } && ids.Contains(kept.Id)) continue;
            if (child is HomeOnNowRow onNow)
            {
                if (feeds.Contains(onNow.Feed)) continue;
                onNow.Retire();
            }
            SectionsPanel.Children.RemoveAt(i);
        }
        for (var index = 0; index < slots.Count; index++)
        {
            var slot = slots[index];
            var existing = slot.Section is { } wanted
                ? (FrameworkElement?)SectionsPanel.Children.OfType<SectionRow>().FirstOrDefault(r => r.Section?.Id == wanted.Id)
                : SectionsPanel.Children.OfType<HomeOnNowRow>().FirstOrDefault(r => ReferenceEquals(r.Feed, slot.Row));
            var control = existing
                ?? (slot.Section != null ? (FrameworkElement)CreateSectionRow(slot.Section) : CreateOnNowRow(slot.Row!));
            var oldIndex = existing == null ? -1 : SectionsPanel.Children.IndexOf(control);
            if (oldIndex != index)
            {
                if (oldIndex >= 0) SectionsPanel.Children.RemoveAt(oldIndex);
                SectionsPanel.Children.Insert(index, control);
            }
            if (existing is HomeOnNowRow shownRow) shownRow.Render();
            else if (refreshSections && existing is SectionRow row && slot.Section is { } section)
            {
                if (!ReferenceEquals(row.Section, section)) row.Section = section;
                else row.RefreshPresentation();
                ConfigureSectionNavigation(row, section);
            }
        }
    }

    private void ObserveStartupHome()
    {
        if (StartupTiming.Current is not { } timing) return;
        if (EmptyHomeState.Visibility == Visibility.Visible || HeroCarouselControl.Visibility == Visibility.Visible ||
            SectionsPanel.Children.OfType<SectionRow>().Any(row => row.Section is { } section &&
                (section.Items.Count > 0 || section.HoldsCollections)))
            timing.ObserveHomeContent();
    }

    private void RefreshHeroIfChanged()
    {
        var hero = ViewModel.FeaturedSections.FirstOrDefault();
        HeroCarouselControl.LibraryId = hero?.LibraryId;
        if (hero is { LoadFailed: false } && hero.Items.Count > 0
            && HeroCarouselControl.Visibility == Visibility.Visible
            && HomeSectionReconciler.IsHeroSnapshotCurrent(HeroCarouselControl.ItemsSource, hero.Items, hero.ItemLimit))
            return;
        RefreshHero();
    }

    private void UpdateUndoBanner()
    {
        if (ViewModel.ShowUndoBanner)
        {
            UndoBannerText.Text = ViewModel.UndoMessage;
            UndoBanner.Visibility = Visibility.Visible;
        }
        else
        {
            UndoBanner.Visibility = Visibility.Collapsed;
        }
    }

    private async void UndoButton_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.UndoDismissalCommand.ExecuteAsync(null);
        SynchronizeContent("home-undo-render");
    }

    private void CustomizeHome_Click(object sender, RoutedEventArgs e)
        => App.Services.GetRequiredService<NavigationService>().Navigate<CustomizeHomePage>();

    private void OnSectionsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (!_pageActive || _isRefreshingLayout) return;
        var activation = _activationGeneration;
        // Read the current projection when dispatched; captured collection event
        // indices/items can belong to a departed page or an older profile.
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_pageActive || activation != _activationGeneration || _isRefreshingLayout) return;
            SynchronizeContent("home-content-sync");
        });
    }
    private void RefreshHeroLocale()
    {
        // Relabel the failure without resetting a mounted carousel or its active slide.
        if (ViewModel.FeaturedSections.FirstOrDefault() is { LoadFailed: true } heroSection)
            HeroErrorTitle.Text = heroSection.DisplayTitle;
    }

    private void RefreshHero()
    {
        HeroCarouselControl.Visibility = Visibility.Collapsed;
        HeroLoadingSkeleton.Visibility = Visibility.Collapsed;
        HeroErrorPanel.Visibility = Visibility.Collapsed;
        _failedHeroSectionId = null;

        var heroSection = ViewModel.FeaturedSections.FirstOrDefault();
        HeroCarouselControl.LibraryId = heroSection?.LibraryId;
        var hasRenderableHero = heroSection != null
            && (!heroSection.LoadCompleted || heroSection.LoadFailed || heroSection.Items.Count > 0);
        _heroSlotShown = hasRenderableHero;
        ApplyTopPadding(ActualWidth);
        if (heroSection == null) return;

        if (heroSection.LoadFailed)
        {
            _failedHeroSectionId = heroSection.Id;
            HeroErrorTitle.Text = heroSection.DisplayTitle;
            HeroErrorPanel.Visibility = Visibility.Visible;
        }
        else if (heroSection.Items.Count > 0)
        {
            var limit = heroSection.ItemLimit > 0 ? heroSection.ItemLimit : heroSection.Items.Count;
            HeroCarouselControl.ItemsSource = heroSection.Items.Take(limit).ToList();
            HeroCarouselControl.Visibility = Visibility.Visible;
        }
        else if (!heroSection.LoadCompleted)
        {
            HeroLoadingSkeleton.Visibility = Visibility.Visible;
        }
    }

    private void ContentScrollViewer_ViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        // A realtime refresh applies its rows once the page has been still briefly.
        ViewModel.NoteSurfaceMotion();
        if (!e.IsIntermediate)
            App.RecordUiDiagnostic($"Home scrolled offset={ContentScrollViewer.VerticalOffset:F0} extent={ContentScrollViewer.ExtentHeight:F0} viewport={ContentScrollViewer.ViewportHeight:F0}");
    }

    private async void RetryLayout_Click(object sender, RoutedEventArgs e)
        => await Task.WhenAll(ViewModel.RetryLayoutAsync(), RefreshOnNowAsync());

    private void RetryHero_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_failedHeroSectionId))
            _ = ViewModel.RetrySectionAsync(_failedHeroSectionId);
    }

    private SectionRow CreateSectionRow(HomeSectionWithItems section)
    {
        var row = new SectionRow
        {
            IsHomeRow = true,
            Section = section,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        ApplySectionRowWidth(row, ActualWidth);
        row.OnRetry = failed => _ = ViewModel.RetrySectionAsync(failed.Id);
        row.OnNearEnd = partial => _ = ViewModel.CompleteSectionAsync(partial.Id);
        ConfigureSectionNavigation(row, section);
        return row;
    }

    private void ConfigureSectionNavigation(SectionRow row, HomeSectionWithItems section)
    {
        row.UseSectionBrowseLinks = true;
        row.OnViewAll = () =>
        {
            var nav = App.Services.GetRequiredService<NavigationService>();
            nav.Navigate<CatalogPage>(new CatalogNavigation(
                Source: "section", Title: section.Title, Scope: "home", SectionId: section.Id,
                TitleKey: section.TitleKey, TitleArgs: SectionTitles.CopyArguments(section.TitleArgs), KeyedTitle: section.KeyedTitle));
        };
    }

    private void UpdateSectionRowWidths(double width)
    {
        foreach (var child in SectionsPanel.Children)
            if (child is SectionRow row)
                ApplySectionRowWidth(row, width);
            else if (child is HomeOnNowRow onNow)
                onNow.Resize(width);
    }

    private static void ApplySectionRowWidth(SectionRow row, double width)
    {
        if (double.IsNaN(width) || width <= 0)
            return;

        // SectionRow contains an internal horizontal carousel that can measure
        // wider than the viewport. In a vertical StackPanel that lets the row
        // become as wide as its cards. Pin the row to the visible page width;
        // the cards still overflow inside their own ScrollViewer.
        row.Width = width;
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (!_pageActive) return;
        var activation = _activationGeneration;
        var owner = ViewModel.SurfaceContext;
        bool IsCurrent() => _pageActive && activation == _activationGeneration && owner == ViewModel.SurfaceContext;
        if (e.PropertyName == nameof(ViewModel.IsLoading))
        {
            // A reload that shows the skeleton again (another profile) takes that profile's banner record.
            DispatcherQueue.TryEnqueue(() => { if (IsCurrent()) ShowLoadingShape(); });
        }
        else if (e.PropertyName == nameof(ViewModel.ShowUndoBanner))
        {
            DispatcherQueue.TryEnqueue(() => { if (IsCurrent()) UpdateUndoBanner(); });
        }
        else if (e.PropertyName == nameof(ViewModel.HasConfiguredSections))
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (IsCurrent()) UpdateEmptyHomeState();
            });
        }
        else if (e.PropertyName == nameof(ViewModel.RenderRevision))
        {
            var revision = ViewModel.RenderRevision;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!IsCurrent() || _isRefreshingLayout || revision != ViewModel.RenderRevision) return;

                var heroSection = ViewModel.FeaturedSections.FirstOrDefault();
                var itemLimit = heroSection?.ItemLimit ?? 0;
                if (!HomeSectionReconciler.IsHeroSnapshotCurrent(
                        HeroCarouselControl.ItemsSource,
                        heroSection?.Items,
                        itemLimit))
                {
                    using var stall = UiStallLog.Shared.Measure("page-load-render", new(nameof(HomePage)));
                    RefreshHero();
                }

                _lastRenderedRevision = Math.Max(_lastRenderedRevision, revision);
                RecordHeroBannerHint();
                ObserveStartupHome();
            });
        }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        Deactivate();
    }

    internal void Deactivate()
    {
        _pageActive = false;
        ++_activationGeneration;
        _isRefreshingLayout = false;
        ViewModel.SetActive(false);
        DetachRealtimeEvents();
        DeactivateOnNow();
        _wrapped?.Stop();

        if (_eventsAttached)
        {
            ViewModel.FeaturedSections.CollectionChanged -= OnSectionsChanged;
            ViewModel.Sections.CollectionChanged -= OnSectionsChanged;
            ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _uiCustomization.Changed -= UICustomization_Changed;
            _eventsAttached = false;
        }
    }
}
