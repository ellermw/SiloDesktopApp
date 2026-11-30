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
    private IDisposable? _realtimeSubscription;

    public HomePage()
    {
        ViewModel = App.Services.GetRequiredService<HomeViewModel>();
        _eventChannel = App.Services.GetRequiredService<EventChannelClient>();
        _authService = App.Services.GetRequiredService<AuthService>();
        this.InitializeComponent();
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
                load = ViewModel.LoadCommand.ExecuteAsync(null);
            }
            await load;
            if (!_pageActive || activation != _activationGeneration) return;
            _isRefreshingLayout = false;
            SynchronizeContent("page-load-render");

            await UpdateTasteSeedBannerAsync();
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
        try { await ViewModel.CatchUpAfterReconnectAsync(context); }
        catch (Exception ex) { LocalLog.AppendException("home_error.txt", ex, "transport_catchup"); }
    }

    private void AttachViewModelEvents()
    {
        if (_eventsAttached) return;

        _eventsAttached = true;
        ViewModel.FeaturedSections.CollectionChanged += OnSectionsChanged;
        ViewModel.Sections.CollectionChanged += OnSectionsChanged;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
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

        var ratio = e.NewSize.Width >= 1024 ? 0.66 : 0.54;
        var heroHeight = Math.Clamp(e.NewSize.Height * ratio, 380, 760);
        InitialHeroSkeleton.Height = heroHeight;
        HeroLoadingSkeleton.Height = heroHeight;
        HeroErrorPanel.Height = heroHeight;

        var gutter = e.NewSize.Width >= 1280 ? 48d
            : e.NewSize.Width >= 1024 ? 40d
            : e.NewSize.Width >= 640 ? 24d
            : 16d;
        var skeletonGutter = e.NewSize.Width >= 1024 ? 48d : e.NewSize.Width >= 640 ? 24d : 16d;
        var sectionPadding = new Thickness(skeletonGutter, 0, skeletonGutter, 0);
        LoadingSectionOne.Padding = sectionPadding;
        LoadingSectionTwo.Padding = sectionPadding;
        LoadingSectionThree.Padding = sectionPadding;
        EmptyHomeState.Margin = new Thickness(gutter, 0, gutter, 40);
        TasteSeedBanner.Margin = new Thickness(gutter, 0, gutter, 40);

        var skeletonWidth = e.NewSize.Width < 640 ? 130d
            : e.NewSize.Width < 1024 ? 150d
            : 178d;
        ResizeSkeletonPosters(LoadingSectionOne, skeletonWidth);
        ResizeSkeletonPosters(LoadingSectionTwo, skeletonWidth);
        ResizeSkeletonPosters(LoadingSectionThree, skeletonWidth);

        var isCompact = e.NewSize.Width < 640;
        TasteSeedBanner.Padding = isCompact
            ? new Thickness(20, 16, 20, 16)
            : new Thickness(24, 16, 24, 16);
        Grid.SetRow(TasteSeedActions, isCompact ? 1 : 0);
        Grid.SetColumn(TasteSeedActions, isCompact ? 0 : 2);
        Grid.SetColumnSpan(TasteSeedActions, isCompact ? 3 : 1);
        TasteSeedActions.HorizontalAlignment = isCompact
            ? HorizontalAlignment.Left
            : HorizontalAlignment.Right;
        TasteSeedTitle.FontSize = isCompact ? 14 : 16;
        TasteSeedDescription.FontSize = isCompact ? 12 : 14;

        var errorGutter = e.NewSize.Width >= 1024 ? 48 : e.NewSize.Width >= 640 ? 24 : 16;
        var errorBottom = e.NewSize.Width >= 1024 ? 64 : e.NewSize.Width >= 640 ? 48 : 40;
        HeroErrorPanel.Padding = new Thickness(errorGutter, 0, errorGutter, errorBottom);
    }

    private static void ResizeSkeletonPosters(Panel panel, double width)
    {
        foreach (var poster in panel.Children.OfType<SkeletonPoster>())
            poster.SetResponsiveWidth(width);
        foreach (var nested in panel.Children.OfType<Panel>())
            ResizeSkeletonPosters(nested, width);
    }

    private void BuildContent()
    {
        // Web parity (Home.tsx renderHeroSlot): the hero banner renders the FIRST
        // featured section only, capped to that section's item_limit. It does NOT
        // merge items from multiple featured sections.
        RefreshHero();

        // Non-featured sections as rows
        SectionsPanel.Children.Clear();
        foreach (var section in ViewModel.Sections)
        {
            // F12: sections with empty Items are still loading (skeleton shown
            // by SectionRow). Include them so skeletons render.
            var row = CreateSectionRow(section);

            SectionsPanel.Children.Add(row);
        }

        // Empty state matches the current WebUI and links to the per-profile
        // Home Screen editor.
        EmptyHomeState.Visibility = ViewModel.HasConfiguredSections
            ? Visibility.Collapsed
            : Visibility.Visible;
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
            var desired = ViewModel.Sections;
            var ids = desired.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
            for (var i = SectionsPanel.Children.Count - 1; i >= 0; i--)
                if (SectionsPanel.Children[i] is not SectionRow row || row.Section == null || !ids.Contains(row.Section.Id))
                    SectionsPanel.Children.RemoveAt(i);
            for (var index = 0; index < desired.Count; index++)
            {
                var section = desired[index];
                var row = SectionsPanel.Children.OfType<SectionRow>().FirstOrDefault(r => r.Section?.Id == section.Id);
                if (row == null)
                {
                    row = CreateSectionRow(section);
                    SectionsPanel.Children.Insert(index, row);
                }
                else
                {
                    var oldIndex = SectionsPanel.Children.IndexOf(row);
                    if (oldIndex != index)
                    {
                        SectionsPanel.Children.RemoveAt(oldIndex);
                        SectionsPanel.Children.Insert(index, row);
                    }
                    if (!ReferenceEquals(row.Section, section)) row.Section = section;
                    else row.RefreshPresentation();
                    ConfigureSectionNavigation(row, section);
                }
            }
            RefreshHeroIfChanged();
            EmptyHomeState.Visibility = ViewModel.HasConfiguredSections ? Visibility.Collapsed : Visibility.Visible;
        }
        _lastRenderedRevision = ViewModel.RenderRevision;
        UpdateUndoBanner();
        ObserveStartupHome();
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

    private async Task UpdateTasteSeedBannerAsync()
    {
        TasteSeedBanner.Visibility = Visibility.Collapsed;
        var auth = App.Services.GetRequiredService<AuthService>();
        var profileId = auth.SelectedProfileId;
        if (string.IsNullOrWhiteSpace(profileId)) return;

        var settingsService = App.Services.GetRequiredService<SettingsService>();
        var settings = settingsService.Load();
        if (!settings.TasteSeedDismissedProfileIds.Contains(profileId, StringComparer.Ordinal)
            || settings.TasteSeedBannerDismissedProfileIds.Contains(profileId, StringComparer.Ordinal))
            return;

        try
        {
            var catalog = App.Services.GetRequiredService<SiloPlayer.Core.Api.CatalogApi>();
            var context = catalog.CaptureContext();
            var favorites = await catalog.GetFavoritesAsync();
            if (!IsLoaded || catalog.CaptureContext() != context || auth.SelectedProfileId != profileId) return;
            TasteSeedBanner.Visibility = favorites.Items.Count == 0
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
        catch
        {
            // The prompt is optional. A temporary favorites failure must not
            // interfere with loading the home surface.
        }
    }

    private void PersonalizeHome_Click(object sender, RoutedEventArgs e)
        => App.Services.GetRequiredService<NavigationService>().NavigateImmediately(typeof(TasteSeedPage), null);

    private void DismissTasteSeed_Click(object sender, RoutedEventArgs e)
    {
        var auth = App.Services.GetRequiredService<AuthService>();
        if (string.IsNullOrWhiteSpace(auth.SelectedProfileId)) return;
        var service = App.Services.GetRequiredService<SettingsService>();
        var settings = service.Load();
        if (!settings.TasteSeedBannerDismissedProfileIds.Contains(auth.SelectedProfileId, StringComparer.Ordinal))
            settings.TasteSeedBannerDismissedProfileIds.Add(auth.SelectedProfileId);
        service.Save(settings);
        TasteSeedBanner.Visibility = Visibility.Collapsed;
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
        var hasRenderableHero = heroSection != null
            && (!heroSection.LoadCompleted || heroSection.LoadFailed || heroSection.Items.Count > 0);
        ContentPanel.Padding = hasRenderableHero
            ? new Thickness(0, 0, 0, 8)
            : new Thickness(0, 24, 0, 8);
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

    private async void RetryLayout_Click(object sender, RoutedEventArgs e) => await ViewModel.RetryLayoutAsync();

    private void RetryHero_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_failedHeroSectionId))
            _ = ViewModel.RetrySectionAsync(_failedHeroSectionId);
    }

    private void UpdateSectionRow(HomeSectionWithItems updated)
    {
        foreach (var child in SectionsPanel.Children)
        {
            if (child is SectionRow row && row.Section?.Id == updated.Id)
            {
                row.Section = updated;
                ConfigureSectionNavigation(row, updated);
                return;
            }
        }
        // Row didn't exist yet (section arrived after initial build) — append it.
        AddSectionRow(updated, IndexOfSection(updated.Id));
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

    private void AddSectionRow(HomeSectionWithItems section, int? preferredIndex = null)
    {
        var row = CreateSectionRow(section);
        var index = preferredIndex is >= 0
            ? Math.Min(preferredIndex.Value, SectionsPanel.Children.Count)
            : SectionsPanel.Children.Count;
        SectionsPanel.Children.Insert(index, row);
    }

    private void UpdateSectionRowWidths(double width)
    {
        foreach (var child in SectionsPanel.Children)
            if (child is SectionRow row)
                ApplySectionRowWidth(row, width);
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

    private void RemoveSectionRow(string sectionId)
    {
        for (int i = 0; i < SectionsPanel.Children.Count; i++)
        {
            if (SectionsPanel.Children[i] is SectionRow row && row.Section?.Id == sectionId)
            {
                SectionsPanel.Children.RemoveAt(i);
                return;
            }
        }
    }

    private int? IndexOfSection(string sectionId)
    {
        for (var i = 0; i < ViewModel.Sections.Count; i++)
        {
            if (ViewModel.Sections[i].Id == sectionId)
                return i;
        }
        return null;
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (!_pageActive) return;
        var activation = _activationGeneration;
        var owner = ViewModel.SurfaceContext;
        bool IsCurrent() => _pageActive && activation == _activationGeneration && owner == ViewModel.SurfaceContext;
        if (e.PropertyName == nameof(ViewModel.ShowUndoBanner))
        {
            DispatcherQueue.TryEnqueue(() => { if (IsCurrent()) UpdateUndoBanner(); });
        }
        else if (e.PropertyName == nameof(ViewModel.HasConfiguredSections))
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (IsCurrent()) EmptyHomeState.Visibility = ViewModel.HasConfiguredSections ? Visibility.Collapsed : Visibility.Visible;
            });
        }
        else if (e.PropertyName == nameof(ViewModel.RenderRevision))
        {
            var revision = ViewModel.RenderRevision;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!IsCurrent() || _isRefreshingLayout) return;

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
                ObserveStartupHome();
            });
        }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);

        _pageActive = false;
        ++_activationGeneration;
        _isRefreshingLayout = false;
        ViewModel.SetActive(false);
        DetachRealtimeEvents();

        if (_eventsAttached)
        {
            ViewModel.FeaturedSections.CollectionChanged -= OnSectionsChanged;
            ViewModel.Sections.CollectionChanged -= OnSectionsChanged;
            ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _eventsAttached = false;
        }
    }
}
