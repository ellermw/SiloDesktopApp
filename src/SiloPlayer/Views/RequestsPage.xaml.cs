using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Requests;
using SiloPlayer.Core.Services;
using SiloPlayer.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using SiloPlayer.Controls;
using SiloPlayer.Converters;
using SiloPlayer.Helpers;

namespace SiloPlayer.Views;

public sealed partial class RequestsPage : Page
{
    private static readonly UrlToImageSourceConverter RemoteImageConverter = new();
    public RequestsViewModel ViewModel { get; }
    private string _activeTab = "discover";
    private int _renderedDataVersion = -1;
    private int _layoutBucket = -1;
    private double _requestCardWidth = 184;
    private readonly Dictionary<string, StackPanel> _brandRegions = new(StringComparer.Ordinal);
    private readonly StackPanel _mineLoadingSkeleton = new() { Spacing = 12, Visibility = Visibility.Collapsed };
    private readonly Grid _mineHeading = new() { ColumnSpacing = 8, RowSpacing = 8 };
    private Button? _mineHelp;
    private readonly DispatcherTimer _downloadRefreshTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    private CancellationTokenSource? _downloadRefreshOwner;
    private bool _downloadTickInProgress;
    // Owns library-access checks started from this mounted page; retired on departure so a slow read cannot
    // pull the viewer back into a library item after they navigated elsewhere.
    private CancellationTokenSource? _libraryCheckOwner;
    private readonly HashSet<string> _libraryChecks = new(StringComparer.Ordinal);
    private TextBlock? _failedStatusGuide;
    private bool _requestConfirmationOpen;
    private bool _mineNeedsRender = true;
    private bool _renderQueued;
    private RequestDiscoverRow[] _discoveryRows = [];
    private RequestDiscoverySection[] _discoverySections = [];
    private double _discoveryWidth;
    private bool? _discoveryLoading;
    private string? _discoveryError;
    private RequestDiscoveryOwner? _renderedDiscoveryOwner;
    private long _discoveryGeneration;

    public RequestsPage()
    {
        using var timing = LibraryPerformanceTrace.Measure("requests-constructor");
        ViewModel = App.Services.GetRequiredService<RequestsViewModel>();
        using (LibraryPerformanceTrace.Measure("requests-xaml"))
            InitializeComponent();
        // Official #4287: Enter confirming an IME candidate must not start the search.
        ImeCompositionGuard.Attach(SearchBox);
        SiloPlayer.Services.AppLocalization.Register(this, () => { ViewModel.RefreshLocalization(); _renderedDataVersion = -1; Render(); });
        PageContent.Children.Insert(PageContent.Children.IndexOf(LoadingSkeleton), _mineLoadingSkeleton);
        MyRequestsSection.Children.Remove(StatusGuide);
        foreach (var (brandRegion, type) in BrandsSection.Children.OfType<StackPanel>().ToArray().Zip(new[] { "studios", "networks", "genres" }))
        {
            if (brandRegion.Children.OfType<ScrollViewer>().FirstOrDefault() is not { } scroll) continue;
            brandRegion.Children.Remove(scroll); brandRegion.Children.Add(new SiloPlayer.Controls.CarouselRail(scroll));
            BrandsSection.Children.Remove(brandRegion); _brandRegions[type] = brandRegion;
        }
        BrandsSection.Visibility = Visibility.Collapsed;
        var customization = App.Services.GetService<SiloPlayer.Services.UICustomizationService>();
        _downloadRefreshTimer.Tick += DownloadRefresh_Tick;
        Loaded += (_, _) => { if (customization != null) { customization.Changed -= CardPresentationChanged; customization.Changed += CardPresentationChanged; } };
        Unloaded += (_, _) => { StopDownloadRefresh(); RetireLibraryChecks(); if (customization != null) customization.Changed -= CardPresentationChanged; };
        NavigationCacheMode = NavigationCacheMode.Required;
    }

    private void EnsureMineLoadingSkeleton()
    {
        if (_mineLoadingSkeleton.Children.Count != 0) return;
        for (var i = 0; i < 4; i++)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, Padding = new Thickness(0, 12, 0, 12) };
            row.Children.Add(new SiloPlayer.Controls.SkeletonBox { Width = 48, Height = 72, CornerRadius = new CornerRadius(6) });
            var text = new StackPanel { Spacing = 8, Margin = new Thickness(0, 4, 0, 0) };
            foreach (var (width, height) in new[] { (192d, 16d), (128d, 12d), (160d, 12d) })
                text.Children.Add(new SiloPlayer.Controls.SkeletonBox { Width = width, Height = height, HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(4) });
            row.Children.Add(text); _mineLoadingSkeleton.Children.Add(row);
        }
    }

    private void EnsureMineHeading()
    {
        if (_mineHelp != null) return;
        var help = new Button { Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
            Children = { SiloPlayer.Controls.WebUiIcon.Create("info", 16, Brush("SecondaryTextBrush")), SiloPlayer.Controls.MediaItemCardActions.Localize(new TextBlock { Text = "What the statuses mean", FontSize = 14, FontWeight = FontWeights.Normal, Foreground = Brush("SecondaryTextBrush") }, text: "web.requests.hub.statusHelp") } }, HorizontalAlignment = HorizontalAlignment.Left,
            Style = (Style)Application.Current.Resources["GhostButtonStyle"], FontSize = 14, MinHeight = 0, Height = 32, Padding = new Thickness(12,0,12,0) };
        var descriptions = new[]
        {
            ("pending", "Pending", "web.requests.hub.statusPending"), ("approved", "Approved", "web.requests.hub.statusApproved"),
            ("processing", "Processing", "web.requests.hub.statusProcessing"), ("partially_available", "Partially available", "web.requests.hub.statusPartial"),
            ("available", "Available", "web.requests.hub.statusAvailable"), ("declined", "Declined", "web.requests.hub.statusDeclined"),
            ("cancelled", "Cancelled", "web.requests.hub.statusCancelled"), ("failed", "Failed", "web.requests.hub.statusFailed")
        };
        for (var index = 0; index < descriptions.Length; index++)
        {
            var descriptor = descriptions[index];
            var badge = SiloPlayer.Controls.ExternalTitleCard.StatusBadge(descriptor.Item2, display: () => SiloPlayer.Controls.MediaItemCardActions.RequestStatus(descriptor.Item1));
            badge.VerticalAlignment = VerticalAlignment.Top;
            var text = SiloPlayer.Controls.MediaItemCardActions.Localize(new TextBlock { Text = "", FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = Brush("SecondaryTextBrush") }, text: descriptor.Item1 == "failed" ? null : descriptor.Item3);
            if (descriptor.Item1 == "failed") _failedStatusGuide = text;
            Grid.SetRow(badge, index); Grid.SetRow(text, index); Grid.SetColumn(text, 1); StatusGuideGrid.Children.Add(badge); StatusGuideGrid.Children.Add(text);
        }
        SiloPlayer.Services.Localized.SetDirection(StatusGuide, true);
        var statusPresenter = new Style { TargetType = typeof(FlyoutPresenter) };
        statusPresenter.Setters.Add(new Setter(FrameworkElement.WidthProperty, 320d));
        statusPresenter.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(16)));
        statusPresenter.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
        statusPresenter.Setters.Add(new Setter(Control.CornerRadiusProperty, new CornerRadius(12)));
        statusPresenter.Setters.Add(new Setter(Control.BackgroundProperty, Brush("PopoverBrush")));
        statusPresenter.Setters.Add(new Setter(Control.BorderBrushProperty, Brush("BorderBrush")));
        help.Flyout = new Flyout { Content = StatusGuide, Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight,
            FlyoutPresenterStyle = statusPresenter };
        MineSummaryPanel.Visibility = Visibility.Collapsed;
        _mineHeading.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        _mineHeading.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        _mineHeading.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _mineHeading.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _mineHeading.Children.Add(SiloPlayer.Controls.MediaItemCardActions.Localize(new TextBlock { Text = "Requests from your account, grouped by what happens next.", FontSize = 14, LineHeight = 20,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight, TextWrapping = TextWrapping.Wrap,
            Foreground = Brush("SecondaryTextBrush"), VerticalAlignment = VerticalAlignment.Center }, text: "web.requests.hub.yoursIntro"));
        _mineHelp = help; Grid.SetColumn(help, 1); _mineHeading.Children.Add(help); MyRequestsSection.Children.Insert(0, _mineHeading);
        var compact = ActualWidth < 640;
        Grid.SetRow(help, compact ? 1 : 0);
        Grid.SetColumn(help, compact ? 0 : 1);
        help.Margin = compact ? new Thickness(-8, 0, 0, 0) : new Thickness(0);
    }

    private void CardPresentationChanged(object? sender, EventArgs e)
    {
        UpdateCardWidth(ActualWidth); Render();
    }
    private async void RetryMine_Click(object sender, RoutedEventArgs e) { if (sender is Button button) button.IsEnabled = false; await ViewModel.RetryMineAsync(); Render(); if (sender is Button retry) retry.IsEnabled = true; }
    private async void RetryDiscovery_Click(object sender, RoutedEventArgs e) { if (sender is Button button) button.IsEnabled = false; await ViewModel.RetryDiscoveryAsync(); Render(); if (sender is Button retry) retry.IsEnabled = true; }
    private void BrowseDiscover_Click(object sender, RoutedEventArgs e) { if (!ViewModel.DiscoveryAllowed) return; _activeTab = "discover"; UpdateTabState(); }

    private async void Page_Loaded(object sender, RoutedEventArgs e)
    {
        var timing = LibraryPerformanceTrace.Measure("requests-loaded-start");
        StopDownloadRefresh();
        RetireLibraryChecks();
        _libraryCheckOwner = new CancellationTokenSource();
        var api = App.Services.GetRequiredService<RequestsApi>();
        _visitIdentity = api.CaptureIdentityContext(); _visitRequestsAllowed = api.ProfileRequestsAllowed;
        ViewModel.PropertyChanged += RequestsStateChanged;
        App.Services.GetRequiredService<AuthService>().ProfileChanged += ProfileAuthorityChanged;
        var owner = _downloadRefreshOwner = new CancellationTokenSource();
        _downloadRefreshTimer.Start();
        timing.Dispose();
        // Give the shell a turn after its cold XAML mount before starting the reads.
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => ready.TrySetResult())) return;
        await ready.Task;
        if (!ReferenceEquals(owner, _downloadRefreshOwner) || !IsLoaded) return;
        await ViewModel.LoadCommand.ExecuteAsync(null);
        // The data can finish loading for the cache. Only the mounted visit builds controls.
        if (!ReferenceEquals(owner, _downloadRefreshOwner) || !IsLoaded) return;
        if (_renderedDataVersion != ViewModel.DataVersion)
        {
            Render();
            _renderedDataVersion = ViewModel.DataVersion;
        }
    }

    private ApiIdentityContext _visitIdentity;
    private bool _visitRequestsAllowed;
    private async void ProfileAuthorityChanged()
    {
        if (!DispatcherQueue.HasThreadAccess) { DispatcherQueue.TryEnqueue(() => ProfileAuthorityChanged()); return; }
        var api = App.Services.GetRequiredService<RequestsApi>();
        var identity = api.CaptureIdentityContext();
        if (!IsLoaded || identity.AuthenticationGeneration != _visitIdentity.AuthenticationGeneration ||
            identity.BaseUrl != _visitIdentity.BaseUrl || identity.ProfileId != _visitIdentity.ProfileId ||
            _visitRequestsAllowed == api.ProfileRequestsAllowed) return;
        _visitIdentity = identity;
        _visitRequestsAllowed = api.ProfileRequestsAllowed;
        UpdateTabState();
        await ViewModel.RefreshAsync();
        if (IsLoaded) Render();
    }

    private void RequestsStateChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (!IsLoaded || _downloadTickInProgress || e.PropertyName is not (nameof(RequestsViewModel.DataVersion) or nameof(RequestsViewModel.IsLoading))) return;
        // Own-history and discovery settle independently. The blocked-profile
        // visit still publishes its current history as soon as its read settles.
        if (!ViewModel.ProfileRequestsAllowed) { Render(); return; }
        if (_renderQueued || _downloadRefreshOwner is not { } owner) return;
        _renderQueued = true;
        if (!DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (!ReferenceEquals(owner, _downloadRefreshOwner)) return;
            _renderQueued = false;
            if (IsLoaded) Render();
        })) _renderQueued = false;
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        using var timing = LibraryPerformanceTrace.Measure("requests-navigate-from");
        StopDownloadRefresh();
        RetireLibraryChecks();
        ViewModel.CancelSearch();
        base.OnNavigatedFrom(e);
    }

    private void RetireLibraryChecks()
    {
        var owner = Interlocked.Exchange(ref _libraryCheckOwner, null);
        owner?.Cancel(); owner?.Dispose();
        _libraryChecks.Clear();
    }

    private void StopDownloadRefresh()
    {
        ViewModel.PropertyChanged -= RequestsStateChanged;
        App.Services.GetRequiredService<AuthService>().ProfileChanged -= ProfileAuthorityChanged;
        _downloadRefreshTimer.Stop();
        _downloadRefreshOwner?.Cancel();
        _downloadRefreshOwner?.Dispose();
        _downloadRefreshOwner = null;
        _renderQueued = false;
    }

    private async void DownloadRefresh_Tick(object? sender, object e)
    {
        if (_downloadTickInProgress || _downloadRefreshOwner is not { } owner) return;
        var previousVersion = ViewModel.DataVersion;
        _downloadTickInProgress = true;
        try { await ViewModel.RefreshDownloadsAsync(owner.Token); }
        finally { _downloadTickInProgress = false; }
        if (!ReferenceEquals(owner, _downloadRefreshOwner) || !IsLoaded || ViewModel.DataVersion == previousVersion) return;
        _mineNeedsRender = true;
        _renderedDataVersion = ViewModel.DataVersion;
        UpdateTabState();
    }

    private async void Search_Click(object sender, RoutedEventArgs e)
    {
        await RunSearchAsync();
    }

    private async void SearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (ImeCompositionGuard.Attach(SearchBox).ShouldIgnore(e)) return;
        if (e.Key != Windows.System.VirtualKey.Enter) return;
        e.Handled = true;
        await RunSearchAsync();
    }

    private Task RunSearchAsync()
    {
        var query = SearchBox.Text.Trim();
        if (!ViewModel.DiscoveryAllowed || query.Length < 2) return Task.CompletedTask;
        App.Services.GetRequiredService<NavigationService>().Navigate<SearchPage>(query);
        return Task.CompletedTask;
    }

    private async void MediaType_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || string.IsNullOrWhiteSpace(ViewModel.SearchQuery)) return;
        ViewModel.SelectedMediaType = SelectedTag(MediaTypeComboBox, "all");
        ViewModel.SearchPage = 1;
        var searchTask = ViewModel.SearchCommand.ExecuteAsync(null);
        Render();
        await searchTask;
        Render();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        ClearSearchButton.Visibility = string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Collapsed : Visibility.Visible;
        SearchButton.IsEnabled = SearchBox.Text.Trim().Length >= 2;
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Text = "";
        ViewModel.ClearSearch();
        Render();
    }

    private async void PreviousSearch_Click(object sender, RoutedEventArgs e)
    {
        var searchTask = ViewModel.SetSearchPageAsync(ViewModel.SearchPage - 1);
        Render();
        await searchTask;
        Render();
        PageScrollViewer.ChangeView(null, 360, null, !SystemMotion.AnimationsEnabled);
    }

    private async void NextSearch_Click(object sender, RoutedEventArgs e)
    {
        var searchTask = ViewModel.SetSearchPageAsync(ViewModel.SearchPage + 1);
        Render();
        await searchTask;
        Render();
        PageScrollViewer.ChangeView(null, 360, null, !SystemMotion.AnimationsEnabled);
    }

    private void RequestTab_Click(object sender, RoutedEventArgs e)
    {
        var yours = (sender as FrameworkElement)?.Tag?.ToString() == "yours";
        _activeTab = yours ? "yours" : "discover";
        UpdateTabState();
    }

    private void RequestTab_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is not (Windows.System.VirtualKey.Left or Windows.System.VirtualKey.Right
            or Windows.System.VirtualKey.Home or Windows.System.VirtualKey.End)) return;
        var target = e.Key switch
        {
            Windows.System.VirtualKey.Home => DiscoverTabButton,
            Windows.System.VirtualKey.End => YoursTabButton,
            _ => ReferenceEquals(sender, DiscoverTabButton) ? YoursTabButton : DiscoverTabButton,
        };
        _activeTab = ReferenceEquals(target, YoursTabButton) ? "yours" : "discover";
        UpdateTabState();
        target.Focus(FocusState.Keyboard);
        e.Handled = true;
    }

    private void UpdateTabState()
    {
        var allowed = ViewModel.ProfileRequestsAllowed;
        if (!allowed) _activeTab = "yours";
        RequestTabs.Visibility = SearchBarGrid.Visibility = allowed ? Visibility.Visible : Visibility.Collapsed;
        RequestsHeader.ColumnDefinitions[1].Width = !allowed || ActualWidth < 640 ? new GridLength(0) : new GridLength(288);
        MineEmptyHint.Visibility = MineBrowseButton.Visibility = allowed ? Visibility.Visible : Visibility.Collapsed;
        SiloPlayer.Services.Localized.SetText(HubIntroText, allowed ? "web.requests.hub.intro" : "web.requests.hub.blockedIntro");
        var yours = _activeTab == "yours";
        var busy = ViewModel.IsLoading || ViewModel.IsSearching;
        if (yours)
        {
            EnsureMineHeading();
            if (_mineHeading.Children.FirstOrDefault() is TextBlock intro)
                SiloPlayer.Services.Localized.SetText(intro, allowed ? "web.requests.hub.yoursIntro" : "web.requests.hub.yoursIntroProfile");
            if (busy || ViewModel.IsLoadingMine) EnsureMineLoadingSkeleton();
            else if (_mineNeedsRender)
            {
                BuildMyRequests();
                _mineNeedsRender = false;
            }
        }
        var showDiscoveryLoading = busy && !yours;
        if (showDiscoveryLoading && LoadingSkeleton.Children.Count == 0)
            LoadingSkeleton.Children.Add((UIElement)((DataTemplate)Resources["RequestsLoadingTemplate"]).LoadContent());
        LoadingSkeleton.Visibility = showDiscoveryLoading ? Visibility.Visible : Visibility.Collapsed;
        _mineLoadingSkeleton.Visibility = (busy || ViewModel.IsLoadingMine) && yours ? Visibility.Visible : Visibility.Collapsed;
        MyRequestsSection.Visibility = yours && !busy && !ViewModel.IsLoadingMine ? Visibility.Visible : Visibility.Collapsed;
        DiscoverySection.Visibility = !yours && !busy ? Visibility.Visible : Visibility.Collapsed;
        DiscoverTabButton.Foreground = Brush(yours ? "SecondaryTextBrush" : "PrimaryTextBrush");
        YoursTabButton.Foreground = Brush(yours ? "PrimaryTextBrush" : "SecondaryTextBrush");
        DiscoverTabUnderline.Visibility = yours ? Visibility.Collapsed : Visibility.Visible;
        YoursTabUnderline.Visibility = yours ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Render()
    {
        using var timing = LibraryPerformanceTrace.Measure("requests-render");
        var busy = ViewModel.IsLoading || ViewModel.IsSearching;
        var pageError = !ViewModel.RequestsEnabled ? SiloPlayer.Core.Localization.AppStrings.Get("web.requests.status.reason.requestsDisabled", fallback: "Requests are disabled on this server.")
            : string.IsNullOrWhiteSpace(ViewModel.SearchQuery) ? ViewModel.ErrorMessage ?? "" : "";
        ErrorText.Text = pageError;
        ErrorText.Visibility = string.IsNullOrWhiteSpace(pageError) ? Visibility.Collapsed : Visibility.Visible;

        SiloPlayer.Controls.MediaItemCardActions.BindText(YoursCountText, "Text", element => element.Text = ViewModel.MyRequests.Count.ToString("N0", SiloPlayer.Core.Localization.AppStrings.FormatCulture));
        YoursCountBadge.Visibility = ViewModel.MyRequests.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        // Preserve the mounted cards while a request or search is in flight.
        // The skeleton covers the content state; rebuilding the hidden rows here
        // caused a visible hitch before and after every search.
        if (busy)
        {
            UpdateTabState();
            return;
        }

        _mineNeedsRender = true;
        BuildSearchResults();
        BuildDiscovery();
        BuildBrands();
        UpdateTabState();
        _renderedDataVersion = ViewModel.DataVersion;
    }

    private void BuildMyRequests()
    {
        MyRequestsList.Children.Clear(); MineSummaryPanel.Children.Clear(); StatusGuide.Visibility = Visibility.Visible;
        if (_failedStatusGuide != null)
            _failedStatusGuide.Text = ViewModel.Features.RemoveFailedSupported ? SiloPlayer.Core.Localization.AppStrings.Get("web.requests.hub.statusFailed") : "Silo or the download automation hit an error.";
        MineErrorPanel.Visibility = string.IsNullOrWhiteSpace(ViewModel.MineError) ? Visibility.Collapsed : Visibility.Visible;
        MineEmptyPanel.Visibility = ViewModel.MyRequests.Count == 0 && string.IsNullOrWhiteSpace(ViewModel.MineError) ? Visibility.Visible : Visibility.Collapsed;
        if (!string.IsNullOrWhiteSpace(ViewModel.MineError)) return;
        var groups = new[]
        {
            (SiloPlayer.Core.Localization.AppStrings.Get("web.requests.hub.needsAttention"), ViewModel.MyRequests.Where(r => RequestDisplayLabel(r) is "Declined" or "Failed")),
            (SiloPlayer.Core.Localization.AppStrings.Get("web.requests.hub.onTheWay"), ViewModel.MyRequests.Where(r => RequestDisplayLabel(r) is "Pending" or "Approved" or "Processing" or "Partially available")),
            (SiloPlayer.Core.Localization.AppStrings.Get("web.requests.hub.inLibrary"), ViewModel.MyRequests.Where(r => RequestDisplayLabel(r) == "Available")),
            (SiloPlayer.Core.Localization.AppStrings.Get("web.requests.hub.cancelled"), ViewModel.MyRequests.Where(r => RequestDisplayLabel(r) == "Cancelled")),
        };
        foreach (var (title, items) in groups)
        {
            var values = items.ToList(); if (values.Count == 0) continue;
            var region = new StackPanel { Spacing = 4 };
            AutomationProperties.SetName(region, title);
            var groupHeading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            groupHeading.Children.Add(new TextBlock { Text = title, FontSize = 18, FontWeight = FontWeights.SemiBold, LineHeight = 28,
                LineStackingStrategy = LineStackingStrategy.BlockLineHeight });
            groupHeading.Children.Add(new TextBlock { Text = values.Count.ToString(SiloPlayer.Core.Localization.AppStrings.FormatCulture), FontSize = 14, Foreground = Brush("SecondaryTextBrush"), VerticalAlignment = VerticalAlignment.Center });
            region.Children.Add(groupHeading);
            var rows = new StackPanel();
            foreach (var request in values)
            {
                var row = BuildRequestRow(request);
                if (rows.Children.Count > 0 && Brush("BorderBrush") is SolidColorBrush divider)
                {
                    row.BorderBrush = new SolidColorBrush(divider.Color) { Opacity = .6 };
                    row.BorderThickness = new Thickness(0, 1, 0, 0);
                }
                rows.Children.Add(row);
            }
            region.Children.Add(rows);
            MyRequestsList.Children.Add(region);
        }
    }

    private void BuildSearchResults()
    {
        SearchResultsList.Children.Clear();
        var hasSearch = !string.IsNullOrWhiteSpace(ViewModel.SearchQuery);
        SearchSection.Visibility = hasSearch ? Visibility.Visible : Visibility.Collapsed;
        DiscoveryContent.Visibility = hasSearch ? Visibility.Collapsed : Visibility.Visible;
        if (!hasSearch) return;

        var typeLabel = ViewModel.SelectedMediaType switch { "movie" => SiloPlayer.Core.Localization.AppStrings.Get("web.requests.browse.movies"), "series" => SiloPlayer.Core.Localization.AppStrings.Get("web.requests.browse.series"), _ => SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.mediaType.allMedia") };
        SearchEyebrowText.Text = SiloPlayer.Core.Localization.AppStrings.Get("web.search.label") + " · " + typeLabel;
        SearchTitleText.Text = $"“{ViewModel.SearchQuery}”";
        SearchCountText.Text = ViewModel.SearchResults.Count > 0
            ? SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.page.resultCount", new Dictionary<string, object?> { ["count"] = ViewModel.SearchTotalResults, ["shown"] = (ViewModel.SearchTotalResults).ToString("N0", SiloPlayer.Core.Localization.AppStrings.FormatCulture) }) + (ViewModel.SearchTotalPages > 1 ? " · " + SiloPlayer.Core.Localization.AppStrings.Get("web.requests.toAdd.pageOf", new Dictionary<string, object?> { ["page"] = ViewModel.SearchPage, ["total"] = ViewModel.SearchTotalPages }) : "") : "";
        foreach (var item in ViewModel.SearchResults)
            SearchResultsList.Children.Add(BuildMediaPosterCard(item));

        var empty = !ViewModel.IsSearching && ViewModel.SearchResults.Count == 0;
        SearchEmptyPanel.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        SearchEmptyTitle.Text = string.IsNullOrWhiteSpace(ViewModel.ErrorMessage) ? SiloPlayer.Core.Localization.AppStrings.Get("web.search.noMatches") : SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.page.searchFailed");
        SearchEmptyDetail.Text = string.IsNullOrWhiteSpace(ViewModel.ErrorMessage)
            ? $"No titles matched “{ViewModel.SearchQuery}”. Try a different spelling or media type."
            : SiloPlayer.Core.Localization.AppStrings.Get("web.requests.discoverSection.unreachable");
        SearchPager.Visibility = ViewModel.SearchTotalPages > 1 ? Visibility.Visible : Visibility.Collapsed;
        SearchPageText.Text = SiloPlayer.Core.Localization.AppStrings.Get("web.requests.toAdd.pageOf", new Dictionary<string, object?> { ["page"] = ViewModel.SearchPage, ["total"] = ViewModel.SearchTotalPages });
    }

    private void BuildDiscovery()
    {
        if (_discoveryLoading == ViewModel.IsLoadingDiscovery && _discoveryError == ViewModel.DiscoveryError &&
            _discoveryWidth == _requestCardWidth && _renderedDiscoveryOwner == ViewModel.DiscoveryOwner &&
            _discoveryRows.SequenceEqual(ViewModel.DiscoveryRows) && _discoverySections.SequenceEqual(ViewModel.DiscoverySections)) return;
        _discoveryLoading = ViewModel.IsLoadingDiscovery;
        _discoveryError = ViewModel.DiscoveryError;
        _discoveryWidth = _requestCardWidth;
        _renderedDiscoveryOwner = ViewModel.DiscoveryOwner;
        _discoveryRows = ViewModel.DiscoveryRows.ToArray();
        _discoverySections = ViewModel.DiscoverySections.ToArray();
        var generation = ++_discoveryGeneration;
        var api = App.Services.GetRequiredService<RequestsApi>();
        var loadedOwner = ViewModel.DiscoveryOwner;
        var owner = loadedOwner ?? api.CaptureDiscoveryOwner();
        foreach (var shell in DiscoveryList.Children.OfType<StackPanel>())
            foreach (var oldRail in shell.Children.OfType<SlicedContent>()) oldRail.Clear();
        DiscoveryList.Children.Clear();
        if (ViewModel.IsLoadingDiscovery)
        {
            for (var row = 0; row < 2; row++)
            {
                var section = new StackPanel { Spacing = 20 };
                section.Children.Add(new SiloPlayer.Controls.SkeletonText { Width = 150, Height = 20, HorizontalAlignment = HorizontalAlignment.Left });
                var cards = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16 };
                for (var i = 0; i < 6; i++) cards.Children.Add(new SiloPlayer.Controls.SkeletonPoster { Width = _requestCardWidth, Height = _requestCardWidth * 1.5 });
                section.Children.Add(new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = cards });
                DiscoveryList.Children.Add(section);
            }
            DiscoveryErrorPanel.Visibility = Visibility.Collapsed;
            // Older servers have fixed independent brand queries; their ready
            // rows remain usable while the title discovery read is pending.
            foreach (var row in ViewModel.DiscoveryRows.Where(row => RequestDiscoveryLayout.BrandKind(row.Type) != null)) AddBrandRegion(row);
            return;
        }
        DiscoveryErrorPanel.Visibility = string.IsNullOrWhiteSpace(ViewModel.DiscoveryError)
            ? Visibility.Collapsed : Visibility.Visible;
        foreach (var row in ViewModel.DiscoveryRows)
        {
            if (RequestDiscoveryLayout.BrandKind(row.Type) != null)
            {
                AddBrandRegion(row);
                continue;
            }
            var section = ViewModel.DiscoverySections.FirstOrDefault(section => section.Key == row.Key);
            if (section == null || section.Results.Count == 0) continue;
            bool IsCurrent() => generation == _discoveryGeneration && CanBuildDiscovery() &&
                loadedOwner == ViewModel.DiscoveryOwner && api.IsCurrentDiscoveryOwner(owner) &&
                ViewModel.DiscoverySections.Contains(section);
            var panel = new StackPanel { Spacing = 20 };
            var heading = new Grid { ColumnDefinitions = { new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }, new ColumnDefinition { Width = GridLength.Auto } } };
            heading.Children.Add(SiloPlayer.Controls.MediaItemCardActions.BindText(new TextBlock
            {
                Text = row.Title,
                FontSize = 20,
                FontWeight = FontWeights.SemiBold,
                Foreground = Brush("PrimaryTextBrush"),
            }, "Text", element => element.Text = row.DisplayTitle));
            var explore = new Button { Content = SiloPlayer.Controls.MediaItemCardActions.Localize(new TextBlock { Text = "EXPLORE ALL", FontSize = 11, FontWeight = FontWeights.SemiBold, CharacterSpacing = 140 }, text: "web.catalog.carousel.exploreAll", uppercase: true),
                Height = 24, MinHeight = 0, Padding = new Thickness(0), Foreground = Brush("SecondaryTextBrush"),
                Style = (Style)Application.Current.Resources["GhostButtonStyle"],
                Visibility = RequestDiscoveryLayout.HasExploreAll(section) ? Visibility.Visible : Visibility.Collapsed };
            explore.Click += (_, _) => { if (IsCurrent()) App.Services.GetRequiredService<NavigationService>().Navigate<RequestBrowsePage>(new RequestBrowseNavigation("section", section.Key)); };
            SiloPlayer.Controls.MediaItemCardActions.BindText(explore, "Name", element => AutomationProperties.SetName(element, SiloPlayer.Core.Localization.AppStrings.Get("web.catalog.carousel.exploreAllLabel", new Dictionary<string, object?> { ["title"] = row.DisplayTitle })));
            Grid.SetColumn(explore, 1); heading.Children.Add(explore); panel.Children.Add(heading);

            // Reserve the artwork and its two caption lines while this rail waits.
            var rail = new SlicedContent { MinHeight = _requestCardWidth * 1.5 + 53.5 };
            rail.Prepare(() => CreateDiscoveryRail(section.Results, owner, IsCurrent), IsCurrent);
            panel.Children.Add(rail);

            DiscoveryList.Children.Add(panel);
        }
    }

    private bool CanBuildDiscovery() => _downloadRefreshOwner != null && IsLoaded && _activeTab == "discover" &&
        DiscoveryContent.Visibility == Visibility.Visible && DiscoverySection.Visibility == Visibility.Visible;

    private CarouselRail CreateDiscoveryRail(IReadOnlyList<RequestMediaResult> items, RequestDiscoveryOwner owner, Func<bool> isCurrent)
    {
        using var timing = LibraryPerformanceTrace.Measure("requests-discovery-rail", 4);
        var width = _requestCardWidth;
        var height = width * 1.5 + 53.5;
        var cards = new ItemsRepeater
        {
            // Reacquire each visible index on measure. StackLayout can leave
            // a hole when the page and rail jump together after recycling.
            Layout = SectionRowLayout.Shared,
            HorizontalCacheLength = .25,
            ItemTemplate = (DataTemplate)Resources["DiscoveryCardTemplate"],
            MinHeight = height,
        };
        SectionRowLayout.SetSpacing(cards, 16);
        cards.ElementPrepared += (_, args) =>
        {
            var slot = (SlicedContent)args.Element;
            var item = items[args.Index];
            slot.Width = width;
            slot.MinHeight = height;
            slot.Prepare(() => CreateMediaPosterCard(item, owner, isCurrent), isCurrent);
            slot.SetPosterPlaceholder(width * 1.5, new CornerRadius(16));
        };
        cards.ElementClearing += (_, args) => (args.Element as SlicedContent)?.Clear();
        cards.ItemsSource = items;
        var scroll = new ScrollViewer
        {
            IsTabStop = true,
            TabFocusNavigation = KeyboardNavigationMode.Local,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = cards,
        };
        MediaItemCardActions.Localize(scroll, name: "web.catalog.carousel.label");
        return new CarouselRail(scroll);
    }

    private void AddBrandRegion(RequestDiscoverRow row)
    {
        if (!_brandRegions.TryGetValue(row.Type, out var region)) return;
        SiloPlayer.Controls.MediaItemCardActions.BindText(region.Children.OfType<TextBlock>().First(), "Text", element => element.Text = row.DisplayTitle);
        DiscoveryList.Children.Add(region);
    }

    private FrameworkElement BuildMediaPosterCard(RequestMediaResult result) => CreateMediaPosterCard(result, ViewModel.DiscoveryOwner);

    private FrameworkElement CreateMediaPosterCard(RequestMediaResult result, RequestDiscoveryOwner? owner, Func<bool>? isCurrent = null)
    {
        using var timing = LibraryPerformanceTrace.Measure("requests-discovery-card", 4);
        return SiloPlayer.Controls.ExternalTitleCard.Build(result, _requestCardWidth, discoveryOwner: owner, isCurrentPresentation: isCurrent,
            watchlist: ViewModel.Features.WatchlistTitlesSupported ? async () =>
            {
                var api = App.Services.GetRequiredService<SiloPlayer.Core.Api.RequestsApi>();
                if (result.InWatchlist == true) await api.RemoveWatchlistTitleAsync(result.MediaType, result.TmdbId);
                else
                {
                    var entry = await api.AddWatchlistTitleAsync(result.MediaType, result.TmdbId);
                    if (ViewModel.Features.WatchlistRequests && !string.IsNullOrEmpty(entry.Request.Reason) && !entry.Request.Requestable && string.IsNullOrEmpty(entry.Request.Status))
                        App.Services.GetRequiredService<SiloPlayer.Services.ToastService>().Info("Added to watchlist. " + SiloPlayer.Core.Services.RequestViewerPolicy.Reason(entry.Request.Reason));
                }
                result.InWatchlist = result.InWatchlist != true;
                App.Services.GetRequiredService<WatchlistViewModel>().InvalidateExternalTitles();
            } : null);
    }

    private void BuildBrands()
    {
        foreach (var row in ViewModel.DiscoveryRows)
        {
            if (RequestDiscoveryLayout.BrandKind(row.Type) is not { } kind) continue;
            var (panel, cards) = kind switch
            {
                "studio" => (StudiosPanel, ViewModel.Studios),
                "network" => (NetworksPanel, ViewModel.Networks),
                _ => (GenresPanel, ViewModel.Genres),
            };
            BuildBrandRow(panel, kind, cards);
        }
    }

    private void BuildBrandRow(StackPanel panel, string kind, IEnumerable<DiscoverBrandCard> cards)
    {
        panel.Children.Clear();
        if (ViewModel.IsBrandLoading(kind))
        {
            for (var i = 0; i < 4; i++) panel.Children.Add(new SiloPlayer.Controls.SkeletonBox { Width = ActualWidth < 640 ? 208 : 256, Height = ActualWidth < 640 ? 112 : 128, CornerRadius = new CornerRadius(12) });
            return;
        }
        if (ViewModel.BrandErrors.TryGetValue(kind, out var error))
        {
            var recovery = new StackPanel { Spacing = 12, Padding = new Thickness(0, 24, 0, 24) };
            recovery.Children.Add(new TextBlock { Text = error, FontSize = 14, Foreground = Brush("SecondaryTextBrush") });
            var retry = SiloPlayer.Controls.MediaItemCardActions.Localize(new Button { Content = "Retry", HorizontalAlignment = HorizontalAlignment.Left, Style = (Style)Application.Current.Resources["GhostButtonStyle"] }, content: "common.retry");
            retry.Click += async (_, _) => { retry.IsEnabled = false; await ViewModel.RetryBrandAsync(kind); BuildBrands(); };
            recovery.Children.Add(retry); panel.Children.Add(recovery); return;
        }
        foreach (var card in cards)
        {
            var button = new Button
            {
                Tag = new RequestBrowseNavigation(kind, card.Slug),
                Width = ActualWidth < 640 ? 208 : 256,
                Height = ActualWidth < 640 ? 112 : 128,
                Padding = new Thickness(ActualWidth < 640 ? 24 : 32),
                CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1), BorderBrush = Brush("BorderBrush"),
                Background = kind == "genre" ? GenreGradient(card) : new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 31, 41, 55)),
                HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch,
            };
            if (!string.IsNullOrWhiteSpace(card.LogoUrl))
                button.Content = new Image { FlowDirection = FlowDirection.LeftToRight,
                    Source = (ImageSource)RemoteImageConverter.Convert(
                        card.LogoUrl,
                        typeof(ImageSource),
                        null!,
                        string.Empty),
                    Stretch = Stretch.Uniform,
                };
            else
                button.Content = new TextBlock { Text = card.DisplayName, FontSize = 16, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White), FontWeight = FontWeights.SemiBold, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
            var brandOwner = ViewModel.DiscoveryOwner;
            button.Click += (sender, args) => { if (brandOwner is { } owner && App.Services.GetRequiredService<RequestsApi>().IsCurrentDiscoveryOwner(owner)) Brand_Click(sender, args); };
            panel.Children.Add(button);
        }
    }

    private void Brand_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.DiscoveryAllowed && sender is Button { Tag: RequestBrowseNavigation nav })
            App.Services.GetRequiredService<NavigationService>().Navigate<RequestBrowsePage>(nav);
    }

    private static Brush GenreGradient(DiscoverBrandCard card)
    {
        static Windows.UI.Color Parse(string? value, string fallback)
        {
            var hex = value?.Trim().TrimStart('#'); if (hex?.Length != 6) hex = fallback;
            try { return Microsoft.UI.ColorHelper.FromArgb(255, Convert.ToByte(hex[..2], 16), Convert.ToByte(hex[2..4], 16), Convert.ToByte(hex[4..6], 16)); }
            catch { return Microsoft.UI.ColorHelper.FromArgb(255, 71, 85, 105); }
        }
        return new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(1, 1), GradientStops = { new GradientStop { Color = Parse(card.GradientFrom, "475569"), Offset = 0 }, new GradientStop { Color = Parse(card.GradientTo, "0f172a"), Offset = 1 } } };
    }

    private Border BuildRequestRow(MediaRequest request)
    {
        var row = new Grid { Padding = new Thickness(0,12,0,12), ColumnSpacing = ActualWidth < 640 ? 12 : 16 };
        row.ColumnDefinitions.Add(new() { Width = new GridLength(48) }); row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var poster = new Image { FlowDirection = FlowDirection.LeftToRight, Width = 48, Height = 72, Stretch = Stretch.UniformToFill };
        if (!string.IsNullOrWhiteSpace(request.PosterPath)) poster.Source = (ImageSource)RemoteImageConverter.Convert($"https://image.tmdb.org/t/p/w92{request.PosterPath}", typeof(ImageSource), null!, "");
        UIElement posterContent = poster;
        if (string.IsNullOrWhiteSpace(request.PosterPath))
            posterContent = new Border { Width = 48, Height = 72, Background = Brush("CardBackgroundBrush"), CornerRadius = new CornerRadius(6),
                Child = SiloPlayer.Controls.WebUiIcon.Create(request.MediaType == "series" ? "tv" : "film", 16, Brush("SecondaryTextBrush")) };
        var openPoster = new Button { Content = posterContent, Padding = new Thickness(0), Width = 48, Height = 72, VerticalAlignment = VerticalAlignment.Top, Style = (Style)Application.Current.Resources["PosterHitTargetButtonStyle"] };
        var rowOwner = ViewModel.DiscoveryOwner;
        bool CanOpenTitle() => ViewModel.DiscoveryAllowed && rowOwner is { } owner && App.Services.GetRequiredService<RequestsApi>().IsCurrentDiscoveryOwner(owner);
        openPoster.Click += (_,_) => { if (CanOpenTitle()) App.Services.GetRequiredService<NavigationService>().Navigate<RequestDetailPage>(new RequestDetailNavigation(request.MediaType,request.TmdbId)); };
        row.Children.Add(ViewModel.ProfileRequestsAllowed ? openPoster : posterContent);
        var content = new StackPanel { Spacing = 4, VerticalAlignment = ActualWidth < 640 ? VerticalAlignment.Top : VerticalAlignment.Center };
        var titleRow = new SiloPlayer.Controls.WrapPanel { HorizontalSpacing = 8, VerticalSpacing = 4 };
        var title = new HyperlinkButton { Content = new TextBlock { Text = request.Title, FontSize = 14, LineHeight = 20,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight, FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis }, Height = 20, MinHeight = 0,
            Padding = new Thickness(0), Foreground = Brush("PrimaryTextBrush") };
        title.Click += (_,_) => { if (CanOpenTitle()) App.Services.GetRequiredService<NavigationService>().Navigate<RequestDetailPage>(new RequestDetailNavigation(request.MediaType,request.TmdbId)); };
        titleRow.Children.Add(ViewModel.ProfileRequestsAllowed ? title : new TextBlock { Text = request.Title, FontSize = 14, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis }); titleRow.Children.Add(SiloPlayer.Controls.ExternalTitleCard.StatusBadge(RequestDisplayLabel(request), display: () => SiloPlayer.Controls.MediaItemCardActions.RequestStatus(request.Status, request.Outcome, request.State)));
        content.Children.Add(titleRow);
        var details = new List<string> { FormatMediaType(request.MediaType) };
        if (request.Year is >0) details.Add(request.Year.ToString()!);
        if (request.Seasons?.Count >0) details.Add(FormatRequestedSeasons(request.Seasons));
        var progress = RequestDisplayLabel(request) == "Partially available" ? SiloPlayer.Controls.MediaItemCardActions.SeasonProgress(request.SeasonProgress) : "";
        if (progress.Length>0) details.Add(progress);
        content.Children.Add(new TextBlock { Text = string.Join(" · ", details), FontSize=12, LineHeight=16, LineStackingStrategy=LineStackingStrategy.BlockLineHeight, Foreground=Brush("SecondaryTextBrush"), TextWrapping=TextWrapping.Wrap });
        if (request.Download != null) content.Children.Add(SiloPlayer.Controls.RequestDownloadProgress.Build(request.Download, 256));
        var updated = LastChange(request);
        var dates = new TextBlock { Text = RequestDates(request), FontSize=12, LineHeight=16, LineStackingStrategy=LineStackingStrategy.BlockLineHeight, Foreground=Brush("SecondaryTextBrush"), TextWrapping=TextWrapping.Wrap };
        SiloPlayer.Controls.MediaItemCardActions.BindText(dates, "Dates", element => { element.Text = RequestDates(request); ToolTipService.SetToolTip(element, element.Text); });
        content.Children.Add(dates);
        if (!string.IsNullOrEmpty(request.LastError) || !string.IsNullOrEmpty(request.OutcomeReason)) content.Children.Add(new TextBlock { Text = request.LastError.Length>0 ? request.LastError : SiloPlayer.Core.Localization.AppStrings.Get("web.requests.hub.reason", new Dictionary<string, object?> { ["reason"] = request.OutcomeReason }), FontSize=12, LineHeight=16.5, LineStackingStrategy=LineStackingStrategy.BlockLineHeight, Foreground=Brush(request.LastError.Length>0 ? "ErrorBrush" : "SecondaryTextBrush"), TextWrapping=TextWrapping.Wrap });
        var actions = new SiloPlayer.Controls.WrapPanel { HorizontalSpacing=8, VerticalSpacing=8, Margin=new Thickness(0,8,0,0) };
        if (request.LibraryContentId is { Length:>0 } id)
        {
            var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            label.Children.Add(SiloPlayer.Controls.WebUiIcon.Create("library", 14));
            label.Children.Add(SiloPlayer.Controls.MediaItemCardActions.Localize(new TextBlock { Text = "Open in library", FontSize = 14, VerticalAlignment = VerticalAlignment.Center }, text: "web.requests.hub.openInLibrary"));
            var library = new Button { Content = label, FontSize = 14, Height = 32, MinHeight = 0,
                Padding = new Thickness(12, 0, 12, 0), Style = (Style)Application.Current.Resources["OutlineButtonStyle"] };
            SiloPlayer.Controls.MediaItemCardActions.BindText(library, "Name", element => AutomationProperties.SetName(element, SiloPlayer.Core.Localization.AppStrings.Get("web.requests.hub.openInLibraryFor", new Dictionary<string, object?> { ["title"] = request.Title })));
            // The server's library match is global, not proof this profile can open it: read the item first.
            library.Click += async (_, _) => await OpenLibraryAsync(id);
            actions.Children.Add(library);
        }
        if (SiloPlayer.Core.Services.RequestViewerPolicy.CanCancel(request))
        {
            var cancel = SiloPlayer.Controls.MediaItemCardActions.Localize(new Button { Content = "Cancel request", Tag = request, FontSize = 14, Height = 32, MinHeight = 0,
                Padding = new Thickness(12, 0, 12, 0), Style = (Style)Application.Current.Resources["OutlineButtonStyle"] }, content: "web.requests.cancel.action");
            SiloPlayer.Controls.MediaItemCardActions.BindText(cancel, "Name", element => AutomationProperties.SetName(element, SiloPlayer.Core.Localization.AppStrings.Get("web.requests.cancel.actionFor", new Dictionary<string, object?> { ["title"] = request.Title })));
            var cancelOwner = ViewModel.CaptureRemovalOwner();
            cancel.Click += (sender, args) => { if (App.Services.GetRequiredService<RequestsApi>().IsCurrentIdentityContext(cancelOwner)) CancelRequest_Click(sender, args); }; actions.Children.Add(cancel);
        }
        if (ViewModel.CanRemoveRequest(request))
        {
            var remove = SiloPlayer.Controls.MediaItemCardActions.Localize(new Button { Content = "Remove request", Tag = request, FontSize = 14, Height = 32, MinHeight = 0,
                Padding = new Thickness(12, 0, 12, 0), Style = (Style)Application.Current.Resources["OutlineButtonStyle"] }, content: "web.requests.remove.action");
            SiloPlayer.Controls.MediaItemCardActions.BindText(remove, "Name", element => AutomationProperties.SetName(element, SiloPlayer.Core.Localization.AppStrings.Get("web.requests.remove.actionFor", new Dictionary<string, object?> { ["title"] = request.Title })));
            if (ViewModel.IsRemovingRequest(request.Id))
            {
                // Pending content must survive the button's Loaded localization refresh.
                SiloPlayer.Services.Localized.SetContent(remove, null);
                remove.IsEnabled = false;
                remove.Content = new ProgressRing { IsActive = true, Width = 16, Height = 16 };
            }
            var removeOwner = ViewModel.CaptureRemovalOwner();
            remove.Click += (sender, args) => { if (App.Services.GetRequiredService<RequestsApi>().IsCurrentIdentityContext(removeOwner)) RemoveRequest_Click(sender, args); }; actions.Children.Add(remove);
        }
        if (actions.Children.Count > 0)
        {
            if (ActualWidth < 640) content.Children.Add(actions);
            else { actions.VerticalAlignment = VerticalAlignment.Center; Grid.SetColumn(actions,2); row.Children.Add(actions); }
        }
        Grid.SetColumn(content,1); row.Children.Add(content);
        return new Border { Child=row };
    }

    private static string RequestDisplayLabel(MediaRequest request) => SiloPlayer.Core.Services.RequestViewerPolicy.Label(request.Status, request.Outcome, request.State);

    private static string FormatRequestedSeasons(IReadOnlyList<int> seasons)
    {
        var sorted = seasons.Distinct().Order().ToArray();
        var runs = new List<string>();
        for (var i = 0; i < sorted.Length; i++)
        {
            var first = sorted[i];
            while (i + 1 < sorted.Length && sorted[i + 1] == sorted[i] + 1) i++;
            runs.Add(first == sorted[i] ? first.ToString(SiloPlayer.Core.Localization.AppStrings.FormatCulture) : first.ToString(SiloPlayer.Core.Localization.AppStrings.FormatCulture) + "–" + sorted[i].ToString(SiloPlayer.Core.Localization.AppStrings.FormatCulture));
        }
        return SiloPlayer.Core.Localization.AppStrings.Get("web.requests.status.seasonList", new Dictionary<string, object?> { ["count"] = sorted.Length, ["list"] = string.Join(", ", runs) });
    }

    private async void CancelRequest_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: MediaRequest request } || _requestConfirmationOpen) return;
        var owner = ViewModel.CaptureRemovalOwner();
        var visit = _libraryCheckOwner;
        var confirmation = SiloPlayer.Controls.MediaItemCardActions.Localize(new ContentDialog
        {
            Title = "Cancel this request?", Content = $"Your request for \"{request.Title}\" will be withdrawn before it is sent to the download automation.",
            PrimaryButtonText = "Cancel request", CloseButtonText = "Keep request", XamlRoot = XamlRoot,
            DefaultButton = ContentDialogButton.Close,
            PrimaryButtonStyle = (Style)Application.Current.Resources["DestructiveButtonStyle"],
        }, title: "web.requests.cancel.title", primaryButton: "web.requests.cancel.action", closeButton: "web.requests.cancel.keep");
        SiloPlayer.Controls.MediaItemCardActions.BindText(confirmation, "Content", element => element.Content = SiloPlayer.Core.Localization.AppStrings.Get("web.requests.cancel.description", new Dictionary<string, object?> { ["title"] = request.Title }));
        ContentDialogResult choice;
        _requestConfirmationOpen = true;
        try { choice = await confirmation.ShowAsync(); }
        finally { _requestConfirmationOpen = false; }
        if (choice != ContentDialogResult.Primary || visit?.IsCancellationRequested != false) return;
        await ViewModel.CancelOwnRequestAsync(request, owner);
        Render();
    }

    private async void RemoveRequest_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: MediaRequest request } button || _requestConfirmationOpen || ViewModel.IsRemovingRequest(request.Id) ||
            _libraryCheckOwner is not { IsCancellationRequested: false } pageOwner) return;
        // The account that sees this row owns the deletion, even if the confirmation is open while profiles change.
        var visit = pageOwner.Token;
        var owner = ViewModel.CaptureRemovalOwner();
        var api = App.Services.GetRequiredService<SiloPlayer.Core.Api.RequestsApi>();
        bool IsCurrent() => !visit.IsCancellationRequested && ReferenceEquals(_libraryCheckOwner, pageOwner) && IsLoaded &&
            api.IsCurrentIdentityContext(owner);
        var confirmation = SiloPlayer.Controls.MediaItemCardActions.Localize(new ContentDialog
        {
            Title = "Remove this request?", Content = $"Your failed request for \"{request.Title}\" will be deleted. You can request the title again later.",
            PrimaryButtonText = "Remove request", CloseButtonText = "Keep request", XamlRoot = XamlRoot,
            DefaultButton = ContentDialogButton.Close,
            PrimaryButtonStyle = (Style)Application.Current.Resources["DestructiveButtonStyle"],
        }, title: "web.requests.remove.title", primaryButton: "web.requests.remove.action", closeButton: "web.requests.cancel.keep");
        SiloPlayer.Controls.MediaItemCardActions.BindText(confirmation, "Content", element => element.Content = SiloPlayer.Core.Localization.AppStrings.Get("web.requests.remove.description", new Dictionary<string, object?> { ["title"] = request.Title }));
        // ContentDialog permits only one open dialog, even when another row is activated.
        ContentDialogResult choice;
        _requestConfirmationOpen = true;
        try { choice = await confirmation.ShowAsync(); }
        finally { _requestConfirmationOpen = false; }
        if (choice != ContentDialogResult.Primary) return;
        // Read invalidation does not revoke this identity's confirmation. The view model rechecks the
        // current row, and the server's guarded DELETE remains authoritative if the request changed.
        if (!IsCurrent()) return;
        button.IsEnabled = false; button.Content = new ProgressRing { IsActive = true, Width = 16, Height = 16 };
        // The view model publishes pending state (rebuilding this row disabled) and the refreshed lists.
        var result = await ViewModel.RemoveFailedRequestAsync(request, owner, visit);
        if (!IsCurrent()) return;
        Render();
        var toast = App.Services.GetService<SiloPlayer.Services.ToastService>();
        switch (result.Outcome)
        {
            case RequestRemovalOutcome.Removed: toast?.Success(SiloPlayer.Core.Localization.AppStrings.Get("web.common.requests.toast.removed")); break;
            case RequestRemovalOutcome.Skipped:
                toast?.Error("Could not remove the request - the list changed, try again"); break;
            case RequestRemovalOutcome.Refused or RequestRemovalOutcome.Failed:
                toast?.Error(string.IsNullOrWhiteSpace(result.Error) ? SiloPlayer.Core.Localization.AppStrings.Get("web.common.requests.toast.removeFailed") : result.Error); break;
        }
    }

    private async Task OpenLibraryAsync(string contentId)
    {
        if (_libraryCheckOwner is not { } owner || owner.IsCancellationRequested || !_libraryChecks.Add(contentId)) return;
        var api = App.Services.GetRequiredService<SiloPlayer.Core.Api.RequestsApi>();
        var viewer = api.CaptureContext();
        try
        {
            var access = await RequestLibraryLinks.CheckAsync(contentId, App.Services.GetRequiredService<ItemDetailPrefetchCache>(),
                () => !owner.IsCancellationRequested && IsLoaded && api.IsCurrentContext(viewer), owner.Token);
            if (access == RequestLibraryAccess.Open) App.Services.GetRequiredService<NavigationService>().Navigate<ItemDetailPage>(contentId);
            else if (access == RequestLibraryAccess.Unavailable) App.Services.GetService<SiloPlayer.Services.ToastService>()?.Error(RequestLibraryLinks.UnavailableNotice);
        }
        finally { if (ReferenceEquals(_libraryCheckOwner, owner)) _libraryChecks.Remove(contentId); }
    }

    private static TextBlock TitleText(string text) => new()
    {
        Text = text,
        FontSize = 14,
        FontWeight = FontWeights.SemiBold,
        Foreground = Brush("PrimaryTextBrush"),
        TextTrimming = TextTrimming.CharacterEllipsis,
    };

    private static Brush Brush(string key) => (Brush)Application.Current.Resources[key];

    private static string SelectedTag(ComboBox comboBox, string fallback)
        => comboBox.SelectedItem is ComboBoxItem item && item.Tag is string tag ? tag : fallback;

    private static string FormatMediaType(string value) => SiloPlayer.Core.Localization.AppStrings.Get(string.Equals(value, "series", StringComparison.OrdinalIgnoreCase) ? "web.requests.toAdd.series" : "web.requests.toAdd.movie");

    private static string FormatDate(string value)
        => DateTime.TryParse(value, out var dt) ? DateTimeDisplay.FormatDate(new DateTimeOffset(dt), medium: true) : value;

    private static string? LastChange(MediaRequest request)
    {
        if (!DateTimeOffset.TryParse(request.CreatedAt, out var created) || !DateTimeOffset.TryParse(request.UpdatedAt, out var updated) || updated - created < TimeSpan.FromMinutes(1)) return null;
        var age = DateTimeOffset.UtcNow - updated;
        var minutes = Math.Floor(age.TotalMinutes + .5);
        if (minutes < 1) return "just now";
        if (minutes < 60) return $"{minutes:0}m ago";
        var hours = Math.Floor(age.TotalHours + .5);
        if (hours < 24) return $"{hours:0}h ago";
        var days = Math.Floor(age.TotalDays + .5);
        return days < 7 ? $"{days:0}d ago" : FormatDate(request.UpdatedAt);
    }

    private void Page_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var width = e.NewSize.Width;
        if (width <= 0) return;

        var gutter = width < 640 ? 16d
            : width < 1024 ? 24d
            : width < 1280 ? 40d
            : 48d;
        PageContent.Padding = new Thickness(gutter, 24, gutter, 40);
        PageTitleText.FontSize = width < 640 ? 24 : 30;
        PageTitleText.LineHeight = width < 640 ? 32 : 36;
        PageTitleText.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;

        var compact = width < 640;
        RequestsHeader.RowSpacing = compact ? 16 : 0;
        _mineHeading.RowSpacing = compact ? 8 : 0;
        if (_mineHelp != null)
        {
            Grid.SetRow(_mineHelp, compact ? 1 : 0); Grid.SetColumn(_mineHelp, compact ? 0 : 1);
            _mineHelp.Margin = compact ? new Thickness(-8, 0, 0, 0) : new Thickness(0, 0, -8, 0);
        }
        RequestsHeader.ColumnDefinitions[1].Width = compact || !ViewModel.ProfileRequestsAllowed ? new GridLength(0) : new GridLength(288);
        Grid.SetRow(SearchBarGrid, compact ? 1 : 0); Grid.SetColumn(SearchBarGrid, compact ? 0 : 1);
        Grid.SetColumnSpan(SearchBarGrid, compact ? 2 : 1);
        Grid.SetRow(MediaTypeComboBox, 0);
        Grid.SetColumn(MediaTypeComboBox, compact ? 0 : 0);
        Grid.SetColumnSpan(MediaTypeComboBox, compact ? 3 : 1);
        Grid.SetRow(SearchInputGrid, compact ? 1 : 0);
        Grid.SetColumn(SearchInputGrid, compact ? 0 : 1);
        Grid.SetColumnSpan(SearchInputGrid, compact ? 3 : 1);
        Grid.SetRow(SearchButton, compact ? 2 : 0);
        Grid.SetColumn(SearchButton, compact ? 0 : 2);
        Grid.SetColumnSpan(SearchButton, compact ? 3 : 1);
        SearchButton.HorizontalAlignment = compact ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;

        StatusGuide.Width = Math.Min(286, Math.Max(120, width - 66));
        MyRequestsSection.MaxWidth = Math.Max(280, 1024 - gutter * 2);
        MyRequestsSection.Width = Math.Min(width - gutter * 2, MyRequestsSection.MaxWidth);
        MyRequestsSection.HorizontalAlignment = HorizontalAlignment.Left;

        var bucket = width < 640 ? 0 : width < 1024 ? 1 : 2;
        UpdateCardWidth(width);
        if (_layoutBucket != bucket)
        {
            var hadLayout = _layoutBucket >= 0;
            _layoutBucket = bucket;
            if (hadLayout && IsLoaded && _renderedDataVersion >= 0)
                Render();
        }
    }
    private void UpdateCardWidth(double width)
    {
        var bucket = width < 640 ? 0 : width < 1024 ? 1 : 2;
        _requestCardWidth = App.Services.GetService<SiloPlayer.Services.UICustomizationService>()?.CardPresentation.PosterSize switch
        {
            "compact" => bucket switch { 0 => 120, 1 => 140, _ => 160 },
            "large" => bucket switch { 0 => 170, 1 => 195, _ => 220 },
            _ => bucket switch { 0 => 140, 1 => 160, _ => 185 },
        };
    }
}
