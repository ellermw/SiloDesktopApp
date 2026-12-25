using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Requests;
using SiloPlayer.Core.Services;
using SiloPlayer.Controls;
using SiloPlayer.Converters;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;

namespace SiloPlayer.Views;

public sealed partial class RequestBrowsePage : Page
{
    private readonly RequestsApi _api = App.Services.GetRequiredService<RequestsApi>();
    private readonly UICustomizationService? _presentation = App.Services.GetService<UICustomizationService>();
    private readonly RequestBrowseSession _browse = new();
    private readonly CancellationTokenSource _lifetime = new();
    private RequestBrowseNavigation? _navigation;
    private RequestDiscoverySection? _sectionTitle;
    private RequestFeatureStatus _features = new();
    private RequestDiscoveryOwner? _contentOwner;
    private ScrollViewer? _scroll;
    private bool _initialized;
    private string _mediaType = "movie";
    private double _browseCardWidth = 184;
    private double _gap = 12;

    public RequestBrowsePage()
    {
        InitializeComponent(); ResultsGrid.ItemsSource = _browse.Results; UpdateMediaTabs();
        _browse.Changed += UpdateState;
        SiloPlayer.Services.AppLocalization.Register(this, RefreshInlineChoices);
        Unloaded += (_, _) => DetachScroll();
    }
    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (!EnsureDiscoveryAccess()) return;
        App.Services.GetRequiredService<AuthService>().ProfileChanged += ProfileAuthorityChanged;
        _api.StatusChanged += ProfileAuthorityChanged;
        if (e.Parameter is not RequestBrowseNavigation nav) { Fail("web.requests.discoverSection.notFound"); return; }
        _navigation = nav;
        var title = HumanizeSlug(nav.Slug); TitleText.Text = title; HeaderTileText.Text = title;
        MediaTypeTabs.Visibility = nav.Kind == "genre" ? Visibility.Visible : Visibility.Collapsed;
        SortCombo.Visibility = nav.Kind == "section" ? Visibility.Collapsed : Visibility.Visible;
        if (_presentation != null) _presentation.Changed += Presentation_Changed;
        _initialized = true;
        await LoadAsync();
    }
    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _initialized = false; _browse.Cancel(); _lifetime.Cancel(); DetachScroll();
        if (_presentation != null) _presentation.Changed -= Presentation_Changed;
        App.Services.GetRequiredService<AuthService>().ProfileChanged -= ProfileAuthorityChanged;
        _api.StatusChanged -= ProfileAuthorityChanged;
        base.OnNavigatedFrom(e);
    }
    private void ProfileAuthorityChanged() => DispatcherQueue.TryEnqueue(() => EnsureDiscoveryAccess());
    private bool EnsureDiscoveryAccess()
    {
        if (_api.DiscoveryAllowed) return true;
        var owner = _api.CaptureIdentityContext();
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_lifetime.IsCancellationRequested && _api.IsCurrentIdentityContext(owner) && !_api.DiscoveryAllowed)
                App.Services.GetRequiredService<NavigationService>().NavigateReplacingCurrentEntry<HomePage>();
        });
        return false;
    }

    private async Task LoadAsync()
    {
        if (!EnsureDiscoveryAccess() || _navigation is not { } nav) return;
        var type = nav.Kind switch { "studio" => "movie", "network" => "series", _ => _mediaType };
        var sort = (SortCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "popularity";
        var owner = _api.CaptureDiscoveryOwner();
        try { _features = await _api.GetStatusAsync(_lifetime.Token); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return; }
        catch { _features = new(); }
        if (_lifetime.IsCancellationRequested) return;
        if (!_api.IsCurrentDiscoveryOwner(owner)) { EnsureDiscoveryAccess(); return; }
        _contentOwner = owner;
        await _browse.ResetAsync(async (page, token) =>
        {
            if (!_api.IsCurrentDiscoveryOwner(owner)) throw new OperationCanceledException("Request browse owner changed.", token);
            if (nav.Kind == "section")
            {
                var section = await _api.GetDiscoverySectionAsync(nav.Slug, page, token);
                if (page == 1 && !token.IsCancellationRequested) _sectionTitle = section;
                return (new DiscoverBrowseResponse { DisplayName = section.Title, Results = section.Results, TotalPages = section.TotalPages }, RequestDiscoveryPaging.Next(section, page));
            }
            var response = await _api.BrowseDiscoverAsync(nav.Kind, nav.Slug, type, sort, page, token);
            return (response, page < Math.Min(500, response.TotalPages) ? page + 1 : (int?)null);
        });
        if (_lifetime.IsCancellationRequested) return;
        RebuildRealizedCards();
        await TraverseEmptyPagesAsync();
    }
    private async Task TraverseEmptyPagesAsync()
    {
        while (_initialized && !_browse.IsLoading && !_browse.IsLoadingMore && _browse.Results.Count == 0 && _browse.HasMore && _browse.MoreError == null)
            await _browse.LoadMoreAsync();
    }
    private void UpdateState()
    {
        if (_browse.FirstPage is { } first)
        {
            SiloPlayer.Controls.MediaItemCardActions.BindText(TitleText, "Text", element =>
            {
                var title = _sectionTitle?.DisplayTitle ?? first.DisplayName;
                element.Text = title;
                if (_initialized && App.MainWindowInstance is MainWindow window) window.SetDynamicTitle(title);
            });
            SiloPlayer.Controls.MediaItemCardActions.BindText(HeaderTileText, "Text", element => element.Text = _sectionTitle?.DisplayTitle ?? first.DisplayName);
            HeaderTileText.Visibility = string.IsNullOrWhiteSpace(first.LogoUrl) ? Visibility.Visible : Visibility.Collapsed;
            HeaderLogo.Source = string.IsNullOrWhiteSpace(first.LogoUrl) ? null : (ImageSource)new UrlToImageSourceConverter().Convert(first.LogoUrl, typeof(ImageSource), null!, "");
        }
        SiloPlayer.Controls.MediaItemCardActions.BindText(PageText, "Text", element => element.Text = _browse.IsLoading ? SiloPlayer.Core.Localization.AppStrings.Get("web.requests.browse.loading", fallback: "Loading...") : _navigation?.Kind switch { "studio" => SiloPlayer.Core.Localization.AppStrings.Get("web.requests.browse.studio", fallback: "Studio"), "network" => SiloPlayer.Core.Localization.AppStrings.Get("web.requests.browse.network", fallback: "Network"), "genre" => SiloPlayer.Core.Localization.AppStrings.Get("web.requests.browse.genre", fallback: "Genre"), _ => SiloPlayer.Core.Localization.AppStrings.Get("web.requests.discoverSection.fallbackTitle", fallback: "Discover") });
        LoadingLayer.Visibility = _browse.IsLoading || _browse.Error != null ? Visibility.Visible : Visibility.Collapsed;
        BrowseSkeleton.Visibility = _browse.IsLoading ? Visibility.Visible : Visibility.Collapsed;
        LoadingText.Visibility = _browse.Error != null ? Visibility.Visible : Visibility.Collapsed;
        var missing = _browse.Error is ApiException { StatusCode: 404 };
        SiloPlayer.Controls.MediaItemCardActions.BindText(LoadingText, "Text", element => element.Text = missing ? SiloPlayer.Core.Localization.AppStrings.Get("web.requests.discoverSection.notFound") : SiloPlayer.Core.Localization.AppStrings.Get("web.requests.browse.loadFailed", fallback: "Could not load this browse page. Try a different sort or media type."));
        RetryBrowseButton.Visibility = _browse.Error != null && !missing ? Visibility.Visible : Visibility.Collapsed;
        EmptyState.Visibility = !_browse.IsLoading && _browse.Error == null && !_browse.HasMore && _browse.Results.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        FooterPanel.Visibility = _browse.HasMore && _browse.Error == null ? Visibility.Visible : Visibility.Collapsed;
        MoreLoadingRing.Visibility = _browse.IsLoadingMore ? Visibility.Visible : Visibility.Collapsed; MoreLoadingRing.IsActive = _browse.IsLoadingMore;
        MoreErrorText.Visibility = _browse.MoreError != null ? Visibility.Visible : Visibility.Collapsed;
        SiloPlayer.Controls.MediaItemCardActions.BindText(LoadMoreButton, "Content", element => element.Content = _browse.MoreError != null ? SiloPlayer.Core.Localization.AppStrings.Get("common.tryAgain", fallback: "Try again") : SiloPlayer.Core.Localization.AppStrings.Get("web.common.ui.loadMore.button", fallback: "Load more")); LoadMoreButton.IsEnabled = !_browse.IsLoadingMore;
    }
    private async void RetryBrowse_Click(object sender, RoutedEventArgs e) => await LoadAsync();
    private async void Filter_Changed(object sender, SelectionChangedEventArgs e) { if (_initialized) await LoadAsync(); }
    private async void MediaType_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string type }) return;
        if (_mediaType == type || !_initialized) return; _mediaType = type; UpdateMediaTabs(); await LoadAsync();
    }
    private void UpdateMediaTabs()
    {
        foreach (var tab in new[] { MoviesTab, SeriesTab })
        {
            var selected = tab.Tag?.ToString() == _mediaType;
            tab.Background = selected ? (Brush)Application.Current.Resources["SurfaceRaisedBrush"] : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            tab.Foreground = (Brush)Application.Current.Resources[selected ? "PrimaryTextBrush" : "SecondaryTextBrush"];
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(tab, $"{tab.Content}{(selected ? ", selected" : "")}");
        }
    }
    private async void LoadMore_Click(object sender, RoutedEventArgs e) { await _browse.LoadMoreAsync(); await TraverseEmptyPagesAsync(); }
    private void ResultsGrid_Loaded(object sender, RoutedEventArgs e)
    {
        DetachScroll(); _scroll = FindScroll(ResultsGrid); if (_scroll != null) _scroll.ViewChanged += Scroll_ViewChanged;
        ApplyLayout(ActualWidth);
    }
    private async void Scroll_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_scroll == null || _browse.MoreError != null || _scroll.ScrollableHeight - _scroll.VerticalOffset > 600) return;
        await _browse.LoadMoreAsync(); await TraverseEmptyPagesAsync();
    }
    private void DetachScroll() { if (_scroll != null) _scroll.ViewChanged -= Scroll_ViewChanged; _scroll = null; }
    private static ScrollViewer? FindScroll(DependencyObject root)
    {
        if (root is ScrollViewer scroll) return scroll;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (FindScroll(VisualTreeHelper.GetChild(root, i)) is { } found) return found;
        return null;
    }
    private void ResultsGrid_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (!args.InRecycleQueue && args.Item is RequestMediaResult item && args.ItemContainer.ContentTemplateRoot is ContentControl host) BuildCard(host, item);
    }
    private void BuildCard(ContentControl host, RequestMediaResult item)
    {
        host.Tag = item; host.Margin = new Thickness(_gap / 2); host.Content = ExternalTitleCard.Build(item, _browseCardWidth, discoveryOwner: _contentOwner,
            watchlist: _features.WatchlistTitlesSupported ? async () =>
            {
                if (item.InWatchlist == true) await _api.RemoveWatchlistTitleAsync(item.MediaType, item.TmdbId, _lifetime.Token);
                else await _api.AddWatchlistTitleAsync(item.MediaType, item.TmdbId, _lifetime.Token);
                item.InWatchlist = item.InWatchlist != true;
                App.Services.GetService<WatchlistViewModel>()?.InvalidateExternalTitles();
            } : null);
    }
    private void RebuildRealizedCards()
    {
        if (ResultsGrid.ItemsPanelRoot is not { } panel) return;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(panel); i++)
            if (VisualTreeHelper.GetChild(panel, i) is GridViewItem { Content: RequestMediaResult item, ContentTemplateRoot: ContentControl host }) BuildCard(host, item);
    }
    private void Presentation_Changed(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(() => ApplyLayout(ActualWidth));
    private void Page_SizeChanged(object sender, SizeChangedEventArgs e) => ApplyLayout(e.NewSize.Width);
    private void ApplyLayout(double width)
    {
        if (width <= 0) return;
        var gutter = width < 640 ? 16d : width < 1024 ? 24d : width < 1280 ? 40d : 48d;
        HeaderPanel.Padding = new Thickness(gutter, width < 640 ? 64 : 72, gutter, 12);
        BackButton.Margin = new Thickness(8, width < 640 ? 16 : 24, 0, 0);
        TitleText.FontSize = width < 640 ? 24 : 30;
        TitleText.LineHeight = width < 640 ? 32 : 36;
        TitleText.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        _gap = _presentation?.CardPresentation.PosterSize == "large" ? 16 : 12;
        ResultsGrid.Padding = new Thickness(gutter - _gap / 2, 8, gutter - _gap / 2, 20);
        FooterPanel.Padding = new Thickness(gutter, 8, gutter, 18); BrowseSkeleton.Padding = new Thickness(gutter, 8, gutter, 20);
        var compact = width < 700; Grid.SetRow(FilterPanel, compact ? 1 : 0); Grid.SetColumn(FilterPanel, compact ? 0 : 1); Grid.SetColumnSpan(FilterPanel, compact ? 2 : 1);
        var size = _presentation?.CardPresentation.PosterSize;
        _gap = size == "large" ? 16 : 12;
        // The web's request grid is the poster grid (cardGridClasses): columns by window width, whatever the sidebar takes.
        var columns = UICustomizationService.PosterColumnCount(size, SiloPlayer.Helpers.WebUiViewport.Width(this, width));
        _browseCardWidth = Math.Max(UICustomizationService.MinimumGridCardWidth, Math.Floor((width - gutter * 2 - (columns - 1) * _gap) / columns));
        if (ResultsGrid.ItemsPanelRoot is ItemsWrapGrid panel) { panel.ItemWidth = _browseCardWidth + _gap; panel.ItemHeight = _browseCardWidth * 1.5 + 72 + _gap; }
        // The loading rows are the loaded grid's columns, so nothing shifts when the titles arrive.
        foreach (var row in BrowseSkeleton.Children.OfType<StackPanel>())
        {
            row.Spacing = _gap;
            while (row.Children.Count < columns) row.Children.Add(new SiloPlayer.Controls.SkeletonPoster());
            while (row.Children.Count > columns) row.Children.RemoveAt(row.Children.Count - 1);
            foreach (var placeholder in row.Children.OfType<SiloPlayer.Controls.SkeletonPoster>())
                (placeholder.Width, placeholder.Height) = (_browseCardWidth, _browseCardWidth * 1.5);
        }
        RebuildRealizedCards();
    }
    private void Back_Click(object sender, RoutedEventArgs e) => App.Services.GetRequiredService<NavigationService>().GoBack();
    private void Fail(string text) { EmptyState.Visibility = Visibility.Collapsed; BrowseSkeleton.Visibility = Visibility.Collapsed; FooterPanel.Visibility = Visibility.Collapsed; SiloPlayer.Controls.MediaItemCardActions.BindText(LoadingText, "Text", element => element.Text = SiloPlayer.Core.Localization.AppStrings.Get(text)); LoadingText.Visibility = Visibility.Visible; }
    private static string HumanizeSlug(string slug) => string.Join(" ", slug.Split('-', StringSplitOptions.RemoveEmptyEntries).Select(part => char.ToUpperInvariant(part[0]) + part[1..]));

    private void RefreshInlineChoices()
    {
        var previous = _initialized;
        _initialized = false;
        try
        {
            SiloPlayer.Services.Localized.RefreshItems(SortCombo);
        }
        finally { _initialized = previous; }
    }
}
public sealed record RequestBrowseNavigation(string Kind, string Slug);
