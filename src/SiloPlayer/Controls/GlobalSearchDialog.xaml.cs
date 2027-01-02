using SiloPlayer.Core.Localization;
using Microsoft.Extensions.DependencyInjection;
using CommunityToolkit.Mvvm.Messaging;
using SiloPlayer.Messaging;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Models.Requests;
using SiloPlayer.Core.Services;
using SiloPlayer.Converters;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.Views;
using Windows.System;
using Windows.UI;

namespace SiloPlayer.Controls;

/// <summary>
/// Command-palette style global search dialog — webui parity with
/// <c>web/src/components/GlobalSearch.tsx</c>. Opens via Ctrl+K and shows a
/// debounced live preview (up to 8 results) from /catalog?q=. Arrow Up/Down
/// cycles results, Enter navigates to the selected item or opens the full
/// search page when no result is selected. Ctrl+K toggles the palette.
/// </summary>
public sealed partial class GlobalSearchDialog : ContentDialog
{
    private const int PreviewLimit = 8;
    private const int DebounceMs = 200;
    private static readonly UrlToImageSourceConverter RemoteImageConverter = new();

    private readonly CatalogApi _catalogApi;
    private readonly BoxSetSearchState _boxSets;
    private readonly SettingsApi _settingsApi;
    private readonly RequestsApi _requestsApi;
    private readonly PeopleApi _peopleApi;
    private readonly AuthService _auth;
    private readonly SiloApiClient _apiClient;
    private readonly ApiRequestContext _dialogContext;
    private bool _requestDiscoveryEnabled;
    private string _mediaScope = "video";
    private readonly Task _scopeLoadTask;
    private DispatcherTimer? _debounceTimer;
    private CancellationTokenSource? _searchCts;
    private readonly List<MediaItem> _results = [];
    private readonly List<RequestMediaResult> _requestResults = [];
    private readonly List<Person> _peopleResults = [];
    private readonly SearchSelectionState _selection = new();
    private readonly ImeCompositionState _imeComposition;
    private string _renderedQuery = "";
    private string _announcedQuery = "";
    private FrameworkElement? _selectedRow;
    private bool _searchFailed;
    private bool _peopleFirst;
    private bool _peoplePending;
    private bool _requestsPending;
    private bool _peopleSearchFailed;
    private bool _catalogPending;
    private bool _selectedByPointer;
    private UIElement? _dismissBackdrop;
    public string InitialQuery { get; set; } = "";
    public string ReopenQuery { get; private set; } = "";

    public void CloseFromShortcut()
    {
        ReopenQuery = SearchBox.Text;
        Hide();
    }

    public GlobalSearchDialog()
    {
        _catalogApi = App.Services.GetRequiredService<CatalogApi>();
        _boxSets = new BoxSetSearchState(_catalogApi);
        _settingsApi = App.Services.GetRequiredService<SettingsApi>();
        _requestsApi = App.Services.GetRequiredService<RequestsApi>();
        _peopleApi = App.Services.GetRequiredService<PeopleApi>();
        _auth = App.Services.GetRequiredService<AuthService>();
        _apiClient = App.Services.GetRequiredService<SiloApiClient>();
        _dialogContext = _apiClient.CaptureContext();
        this.InitializeComponent();
        SiloPlayer.Services.AppLocalization.Register(this, Render);
        _boxSets.Items.CollectionChanged += (_, _) => Render();
        _boxSets.PropertyChanged += (_, _) => Render();
        // TextBox consumes arrow navigation before ordinary routed handlers.
        SearchBox.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(SearchBox_KeyDown), true);
        _imeComposition = ImeCompositionGuard.Attach(SearchBox);
        _scopeLoadTask = LoadScopeAsync();
        CornerRadius = new CornerRadius(12);
        SearchFooterHints.Children.Add(CreateKeyHint(["↑", "↓"], () => SiloPlayer.Core.Localization.AppStrings.Get("web.search.navigate")));
        SearchFooterHints.Children.Add(CreateKeyHint(["Esc"], () => SiloPlayer.Core.Localization.AppStrings.Get("web.search.close")));
        Resources["ContentDialogPadding"] = new Thickness(0);
        Resources["ContentDialogMinHeight"] = 0d;
        Resources["ContentDialogMinWidth"] = 0d;
        this.Opened += (_, _) =>
        {
            _catalogApi.LibraryCacheInvalidated += RefreshBoxSets;
            _apiClient.LocalizedReads.Invalidated += BoxSetLanguageChanged;
            _auth.ProfileChanged += RequestAuthorityChanged;
            UpdateDialogGeometry();
            if (XamlRoot != null) XamlRoot.Changed += SearchRoot_Changed;
            // WinUI hosts this template part in a separate popup, so its
            // pointer events cannot bubble through the ContentDialog.
            _dismissBackdrop = GetTemplateChild("SmokeLayerBackground") as UIElement;
            // The legacy WinUI template instead creates an unnamed, full-root
            // Rectangle in the dialog's dedicated smoke popup.
            if (_dismissBackdrop == null && XamlRoot is { } searchRoot)
                _dismissBackdrop = VisualTreeHelper.GetOpenPopupsForXamlRoot(searchRoot)
                    .Select(popup => popup.Child)
                    .OfType<Microsoft.UI.Xaml.Shapes.Rectangle>()
                    .SingleOrDefault(rectangle => Math.Abs(rectangle.Width - searchRoot.Size.Width) < 1
                        && Math.Abs(rectangle.Height - searchRoot.Size.Height) < 1);
            _dismissBackdrop?.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnBackdropPressed), true);
            SearchBox.Text = InitialQuery;
            SearchBox.Focus(FocusState.Programmatic);
        };
        this.Closed += OnClosed;
        WeakReferenceMessenger.Default.Register<MediaSurfaceChanged>(this, (_, change) =>
        {
            if (change.Context is {} owner && !_apiClient.IsCurrentContext(owner)) return;
            if (change.Kind is MediaSurfaceChangeKind.WatchedMarked or MediaSurfaceChangeKind.WatchedCleared or MediaSurfaceChangeKind.ItemMetadataRefreshed)
                DispatcherQueue.TryEnqueue(RefreshBoxSets);
        });
        WeakReferenceMessenger.Default.Register<PlaybackProgressUpdated>(this, (_, change) => RefreshBoxSetsAfterPlayback(change));
    }

    private void SearchRoot_Changed(XamlRoot sender, XamlRootChangedEventArgs args) => UpdateDialogGeometry();
    private void OnBackdropPressed(object sender, PointerRoutedEventArgs args)
    {
        args.Handled = true;
        Hide();
    }
    private void UpdateDialogGeometry()
    {
        if (XamlRoot == null) return;
        var viewport = XamlRoot.Size;
        Resources["ContentDialogMaxWidth"] = 512d;
        Resources["ContentDialogMaxHeight"] = Math.Max(72, Math.Min(512, viewport.Height - 96));
        var outerWidth = Math.Max(120, Math.Min(512, viewport.Width - 32));
        SearchSurface.Width = outerWidth;
        SearchSurface.MaxHeight = Math.Max(72, Math.Min(512, viewport.Height - 96));
        ResultsScroll.MaxHeight = Math.Max(40, Math.Min(352, viewport.Height * 0.55));
        Margin = new Thickness(0);
        // The default template centers BackgroundElement independently of the
        // dialog's alignment. Place that actual frame at the WebUI's20% top.
        if (GetTemplateChild("BackgroundElement") is Border frame)
        {
            SearchSurface.Width = Math.Max(0, outerWidth - frame.BorderThickness.Left - frame.BorderThickness.Right);
            frame.VerticalAlignment = VerticalAlignment.Top;
            frame.Margin = new Thickness(0, viewport.Height * .20, 0, 0);
        }
        SearchInputRow.Padding = new Thickness(viewport.Width >= 640 ? 24 : 20, 0, viewport.Width >= 640 ? 24 : 20, 0);
        SyncSelectionHighlight();
    }

    private static Border CreateKeyChip(string key) => new()
    {
        CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 2, 6, 2),
        BorderThickness = new Thickness(1), BorderBrush = (Brush)Application.Current.Resources["BorderBrush"],
        Background = (Brush)Application.Current.Resources["SurfaceBrush"], VerticalAlignment = VerticalAlignment.Center,
        IsHitTestVisible = false,
        Child = new TextBlock { Text = key, FontFamily = new FontFamily("Consolas"), FontSize = 10, FontWeight = FontWeights.Medium,
            LineHeight = 40d / 3, LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"] },
    };

    private static StackPanel CreateKeyHint(string[] keys, Func<string> label)
    {
        var hint = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        foreach (var key in keys) hint.Children.Add(CreateKeyChip(key));
        hint.Children.Add(MediaItemCardActions.BindText(new TextBlock { Text = label(), FontSize = 12, LineHeight = 16,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight, VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"] }, "Text", element => element.Text = label()));
        return hint;
    }

    private async Task LoadScopeAsync()
    {
        await Task.WhenAll(LoadMediaScopeAsync(), LoadRequestCapabilityAsync());
    }

    private async Task LoadMediaScopeAsync()
    {
        try
        {
            var value = (await _settingsApi.GetSettingAsync("search.media_scope")).Value;
            if (_apiClient.IsCurrentContext(_dialogContext) && value is ("all" or "video" or "audiobook")) _mediaScope = value;
        }
        catch { }
    }

    private async Task LoadRequestCapabilityAsync()
    {
        try
        {
            if (string.IsNullOrEmpty(_auth.SelectedProfileId)) return;
            var status = await _requestsApi.GetStatusAsync();
            if (!_apiClient.IsCurrentContext(_dialogContext)) return;
            _requestDiscoveryEnabled = _auth.SelectedProfile?.RequestsAllowed != false && status.RequestsEnabled && _auth.SelectedProfileId == _dialogContext.ProfileId;
        }
        catch { _requestDiscoveryEnabled = false; }
        if (_apiClient.IsCurrentContext(_dialogContext)) RefreshSearchPlaceholder();
    }

    private void RefreshSearchPlaceholder() => SearchBox.PlaceholderText = AppStrings.Get(
        _requestDiscoveryEnabled ? "web.search.placeholderRequest" : "web.search.placeholderLibrary");

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _results.Clear(); _peopleResults.Clear(); _requestResults.Clear();
        _catalogPending = _peoplePending = !string.IsNullOrWhiteSpace(SearchBox.Text);
        _requestsPending = false;
        _boxSets.Retire();
        _selectedByPointer = false;
        _selection.ClearSelection();
        _announcedQuery = "";
        SyncSelectionHighlight();
        ScheduleSearch();
    }

    private void ScheduleSearch()
    {
        if (_debounceTimer == null)
        {
            _debounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(DebounceMs) };
            _debounceTimer.Tick += async (_, _) =>
            {
                _debounceTimer!.Stop();
                await RunSearchAsync();
            };
        }
        _debounceTimer.Stop();
        _debounceTimer.Start();
    }

    private async Task RunSearchAsync()
    {
        var query = SearchBox.Text.Trim();
        var previousOwner = Interlocked.Exchange(ref _searchCts, null);
        if (previousOwner != null)
        {
            previousOwner.Cancel();
            previousOwner.Dispose();
        }

        if (string.IsNullOrEmpty(query))
        {
            _results.Clear();
            _requestResults.Clear();
            _peopleResults.Clear();
            _searchFailed = false;
            Render();
            return;
        }

        var cts = new CancellationTokenSource();
        _searchCts = cts;
        _results.Clear();
        _searchFailed = false;
        _catalogPending = true;
        _requestResults.Clear();
        _peopleResults.Clear();
        _selection.Replace([]);
        _peoplePending = true;
        _requestsPending = true;
        _peopleSearchFailed = false;

        Render();

        try
        {
            await _scopeLoadTask;
            if (!IsCurrentSearchOwner(cts, query)) return;
            _ = _boxSets.SearchAsync(query, enabled: _mediaScope != "audiobook", isCurrent: () => IsCurrentSearchOwner(cts, query));
            var catalogTask = _catalogApi.SearchAsync(query, PreviewLimit, _mediaScope, cts.Token, ArtworkSurface.SearchThumb);
            var requestsTask = _requestDiscoveryEnabled && query.Length > 1 ? SearchRequestsAsync(query, cts.Token) : Task.FromResult(new List<RequestMediaResult>());
            var peopleTask = _peopleApi.SearchScopedAsync(query, _mediaScope == "all" ? null : _mediaScope, 4, cts.Token);
            _ = PublishRequestResultsAsync(requestsTask, query, cts);
            _ = PublishPeopleResultsAsync(peopleTask, query, cts);
            var response = await catalogTask;
            if (!IsCurrentSearchOwner(cts, query)) return;

            _results.Clear();
            _results.AddRange(response.Items);
            _catalogPending = false;
            _searchFailed = false;
            Render();
        }
        catch (OperationCanceledException) when (!IsCurrentSearchOwner(cts, query)) { /* superseded by a newer query */ }
        catch
        {
            if (!IsCurrentSearchOwner(cts, query)) return;
            _results.Clear();
            _catalogPending = false;
            _searchFailed = true;
            Render();
        }
    }

    private async Task PublishRequestResultsAsync(
        Task<List<RequestMediaResult>> requestsTask,
        string query,
        CancellationTokenSource owner)
    {
        try
        {
            var results = await requestsTask;
            if (!IsCurrentSearchOwner(owner, query)) return;

            _requestResults.Clear();
            _requestResults.AddRange(results);
            Render();
        }
        catch (OperationCanceledException)
        {
            // Closing the dialog or typing a newer query owns the surface now.
        }
        catch
        {
            // Discovery is optional; a failed first read hides its section.
        }
        finally
        {
            if (IsCurrentSearchOwner(owner, query)) { _requestsPending = false; Render(); }
        }
    }

    private async Task PublishPeopleResultsAsync(Task<List<Person>> task, string query, CancellationTokenSource owner)
    {
        try
        {
            var people = await task;
            if (!IsCurrentSearchOwner(owner, query)) return;
            var exactPeople = people.Where(person => person.Name.Trim().Equals(query, StringComparison.OrdinalIgnoreCase)).ToList();
            _peopleResults.Clear();
            _peopleResults.AddRange(exactPeople.Count > 0 ? exactPeople : people);
            Render();
        }
        catch (OperationCanceledException) { }
        catch { if (IsCurrentSearchOwner(owner, query)) _peopleSearchFailed = true; }
        finally
        {
            if (IsCurrentSearchOwner(owner, query)) { _peoplePending = false; Render(); }
        }
    }

    private bool IsCurrentSearchOwner(CancellationTokenSource owner, string query) =>
        !owner.IsCancellationRequested
         && _apiClient.IsCurrentContext(_dialogContext)
        && ReferenceEquals(_searchCts, owner)
        && string.Equals(SearchBox.Text.Trim(), query, StringComparison.Ordinal);

    private void RequestAuthorityChanged() => DispatcherQueue.TryEnqueue(() =>
    {
        if (_auth.SelectedProfile?.RequestsAllowed != false) return;
        _requestDiscoveryEnabled = false; _requestsPending = false; _requestResults.Clear();
        RefreshSearchPlaceholder(); Render();
    });

    private void OnClosed(ContentDialog sender, ContentDialogClosedEventArgs args)
    {
        _catalogApi.LibraryCacheInvalidated -= RefreshBoxSets;
        _apiClient.LocalizedReads.Invalidated -= BoxSetLanguageChanged;
        _auth.ProfileChanged -= RequestAuthorityChanged;
        _boxSets.Retire();
        _dismissBackdrop?.RemoveHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnBackdropPressed));
        _dismissBackdrop = null;
        if (XamlRoot != null) XamlRoot.Changed -= SearchRoot_Changed;
        _debounceTimer?.Stop();
        var owner = Interlocked.Exchange(ref _searchCts, null);
        if (owner != null)
        {
            owner.Cancel();
            owner.Dispose();
        }

        _results.Clear();
        _requestResults.Clear();
        _peopleResults.Clear();
        _selection.Replace([]);
        _searchFailed = false;
        SearchBox.Text = string.Empty;
        _debounceTimer?.Stop();
    }

    private void BoxSetLanguageChanged(long _) => DispatcherQueue.TryEnqueue(RefreshBoxSets);

    private void RefreshBoxSets()
    {
        if (!DispatcherQueue.HasThreadAccess) { DispatcherQueue.TryEnqueue(RefreshBoxSets); return; }
        var owner = _searchCts; var query = SearchBox.Text.Trim();
        if (owner == null || !IsCurrentSearchOwner(owner, query)) return;
        _ = _boxSets.SearchAsync(query, enabled: _mediaScope != "audiobook",
            isCurrent: () => IsCurrentSearchOwner(owner, query), refresh: true);
    }

    private async void RefreshBoxSetsAfterPlayback(PlaybackProgressUpdated change)
    {
        if (!DispatcherQueue.HasThreadAccess) { DispatcherQueue.TryEnqueue(() => RefreshBoxSetsAfterPlayback(change)); return; }
        var search = _searchCts; var query = SearchBox.Text.Trim();
        if (search == null || !IsCurrentSearchOwner(search, query)) return;
        try { await change.Persisted; } catch { return; }
        DispatcherQueue.TryEnqueue(() =>
        {
            if (IsCurrentSearchOwner(search, query)) RefreshBoxSets();
        });
    }

    private async Task<List<RequestMediaResult>> SearchRequestsAsync(string query, CancellationToken ct)
    {
        if (!_requestDiscoveryEnabled || !_apiClient.IsCurrentContext(_dialogContext)) return [];
        return (await _requestsApi.SearchAsync("all", query, 1, ct)).Results
            .Where(item => !string.Equals(item.Availability, "available", StringComparison.OrdinalIgnoreCase))
            .Take(4)
            .ToList();
    }

    private void Render()
    {
        RefreshSearchPlaceholder();
        LoadingPanel.Visibility = (_catalogPending || _peoplePending || _boxSets.IsLoading) && !_searchFailed && _results.Count + _peopleResults.Count + _boxSets.Items.Count == 0
            ? Visibility.Visible : Visibility.Collapsed;

        var query = SearchBox.Text.Trim();
        _renderedQuery = query;
        _peopleFirst = _peopleResults.Any(person => person.Name.Trim().Equals(query, StringComparison.OrdinalIgnoreCase));
        var catalogKeys = _results.Select(item => "catalog:" + item.ContentId);
        var peopleKeys = _peopleResults.Select(person => "person:" + person.Id);
        _selection.Replace(_boxSets.Items.Select(set => $"box-set:{set.LibraryId}:{set.Id}")
            .Concat(_peopleFirst ? peopleKeys.Concat(catalogKeys) : catalogKeys.Concat(peopleKeys))
            .Concat(_requestResults.Select(item => $"request:{item.MediaType}:{item.TmdbId}")));
        SyncSelectionHighlight();
        if (string.IsNullOrEmpty(query))
        {
            ResultsScroll.Visibility = Visibility.Collapsed;
            EmptyText.Visibility = Visibility.Collapsed;
            ResultsDivider.Visibility = Visibility.Collapsed;
            SearchFooter.Visibility = Visibility.Collapsed;
            return;
        }

        ResultsDivider.Visibility = Visibility.Visible;
        ResultsScroll.Visibility = Visibility.Visible;
        SearchFooter.Visibility = XamlRoot?.Size.Width >= 640 ? Visibility.Visible : Visibility.Collapsed;
        ResultsPanel.Children.Clear();

        EmptyText.Visibility = Visibility.Collapsed;
        if (SearchResultsPresentation.PreviewFailed(_searchFailed, _peopleSearchFailed, _results.Count + _peopleResults.Count + _boxSets.Items.Count))
        {
            SiloPlayer.Controls.MediaItemCardActions.BindText(EmptyText, "Text", element => element.Text = SiloPlayer.Core.Localization.AppStrings.Get("web.search.loadFailed", fallback: "Could not load results. Press Enter to open the search page."));
            EmptyText.Foreground = (Brush)Application.Current.Resources["ErrorBrush"];
            EmptyText.Padding = new Thickness(12, 16, 12, 16);
            EmptyText.Visibility = Visibility.Visible;
        }
        else if (!_catalogPending && !_peoplePending && !_requestsPending && !_boxSets.IsLoading && _results.Count + _peopleResults.Count + _requestResults.Count + _boxSets.Items.Count == 0)
        {
            SiloPlayer.Controls.MediaItemCardActions.BindText(EmptyText, "Text", element => element.Text = SiloPlayer.Core.Localization.AppStrings.Get("web.search.noMatches", fallback: "No matches"));
            EmptyText.Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"];
            EmptyText.Padding = new Thickness(12, 24, 12, 24);
            EmptyText.Visibility = Visibility.Visible;
        }

        void AddCatalogRows()
        {
            if (_results.Count > 0 && (_peopleResults.Count > 0 || _boxSets.Items.Count > 0))
            {
                if (_peopleFirst) AddGroupDivider();
                AddGroupHeading(SiloPlayer.Core.Localization.AppStrings.Get("web.search.titles"));
            }
            for (int i = 0; i < _results.Count; i++)
                ResultsPanel.Children.Add(BuildResultRow(_results[i], _boxSets.Items.Count + (_peopleFirst ? _peopleResults.Count : 0) + i));
        }
        void AddGroupHeading(string text) => ResultsPanel.Children.Add(new TextBlock { Text = text, FontSize = 10, FontWeight = FontWeights.Medium, LineHeight = 40d / 3, LineStackingStrategy = LineStackingStrategy.BlockLineHeight, CharacterSpacing = 100, Margin = new Thickness(12, 8, 12, 4), Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"] });
        void AddGroupDivider() => ResultsPanel.Children.Add(new Border { Height = 1, Margin = new Thickness(0, 4, 0, 4), Background = new SolidColorBrush(Colors.White) { Opacity = .05 } });
        if (_boxSets.Items.Count > 0)
        {
            // One kind of result needs no heading: each row already says Box set.
            if (_results.Count + _peopleResults.Count > 0) AddGroupHeading(SiloPlayer.Core.Localization.AppStrings.Get("web.search.boxSets"));
            for (var i = 0; i < _boxSets.Items.Count; i++) ResultsPanel.Children.Add(BuildBoxSetRow(_boxSets.Items[i], i));
            if (_results.Count + _peopleResults.Count > 0) AddGroupDivider();
        }
        if (!_peopleFirst) AddCatalogRows();
        if (_peopleResults.Count > 0)
        {
            if (!_peopleFirst && _results.Count > 0) AddGroupDivider();
            AddGroupHeading(SiloPlayer.Core.Localization.AppStrings.Get("web.search.people"));
            for (var i = 0; i < _peopleResults.Count; i++)
            {
                var person = _peopleResults[i];
                ResultsPanel.Children.Add(BuildResultRow(new MediaItem { ContentId = person.Id, Title = person.Name, PosterUrl = person.PhotoUrl, Type = "person" }, _boxSets.Items.Count + (_peopleFirst ? 0 : _results.Count) + i));
            }
        }
        if (_peopleFirst) AddCatalogRows();
        if (_requestResults.Count > 0)
        {
            ResultsPanel.Children.Add(new Border
            {
                Height = 1,
                Background = new SolidColorBrush(((SolidColorBrush)Application.Current.Resources["BorderBrush"]).Color) { Opacity = .6 },
            });
            if (_results.Count > 0)
            {
                var header = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    Margin = new Thickness(12, 12, 12, 4),
                };
                header.Children.Add(SiloPlayer.Controls.MediaItemCardActions.Localize(new TextBlock
                {
                    Text = "REQUEST TO ADD",
                    FontSize = 10,
                    FontWeight = FontWeights.Medium,
                    LineHeight = 15, LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                    CharacterSpacing = 100,
                    Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
                }, text: "web.requests.toAdd.heading"));
                header.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(6, 0, 6, 0),
                    Background = (Brush)Application.Current.Resources["SurfaceBrush"],
                    Child = new TextBlock
                    {
                        Text = _requestResults.Count.ToString(SiloPlayer.Core.Localization.AppStrings.FormatCulture),
                        FontSize = 10,
                        LineHeight = 15, LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                        Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
                    },
                });
                ResultsPanel.Children.Add(header);
            }
            else
            {
                ResultsPanel.Children.Add(new TextBlock
                {
                    Text = SiloPlayer.Core.Localization.AppStrings.Get(_catalogPending || _searchFailed ? "web.requests.toAdd.headerUnknown" : "web.requests.toAdd.headerNoHits"),
                    Margin = new Thickness(12, 16, 12, 4),
                    FontSize = 12,
                    LineHeight = 16, LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                    Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
                });
            }
            var suggestions = new StackPanel { Padding = new Thickness(4) };
            for (var i = 0; i < _requestResults.Count; i++)
                suggestions.Children.Add(BuildRequestRow(_requestResults[i], _boxSets.Items.Count + _results.Count + _peopleResults.Count + i));
            ResultsPanel.Children.Add(suggestions);
        }
        SyncSelectionHighlight();
        AnnounceResults(query);
    }

    private Button BuildBoxSetRow(BoxSetSummary set, int index)
    {
        var thumb = new Grid { Width = 40, Height = 56, Margin = new Thickness(0, 4, 4, 0) };
        thumb.Children.Add(new Border { Background = (Brush)Application.Current.Resources["BorderBrush"], CornerRadius = new CornerRadius(5), Margin = new Thickness(4, -4, -4, 4) });
        thumb.Children.Add(new Border { Background = (Brush)Application.Current.Resources["SurfaceBrush"], CornerRadius = new CornerRadius(5), Margin = new Thickness(2, -2, -2, 2) });
        var face = new Grid(); var fallback = new DefaultArtwork(); fallback.Reset("movie", set.PosterThumbhash); _ = fallback.ShowThumbhashAsync(); face.Children.Add(fallback);
        if (!string.IsNullOrWhiteSpace(set.PosterUrl)) face.Children.Add(new Image { FlowDirection = FlowDirection.LeftToRight, Source = RemoteImageConverter.Convert(set.PosterUrl, typeof(ImageSource), null!, "") as ImageSource, Stretch = Stretch.UniformToFill });
        thumb.Children.Add(face);
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        // Aligned to the start, the star column is only as wide as the title; a long title gives way to the label.
        var heading = new Grid { ColumnSpacing = 8, HorizontalAlignment = HorizontalAlignment.Left };
        heading.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); heading.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        heading.Children.Add(new TextBlock { Text = set.Title, FontSize = 14, FontWeight = FontWeights.Medium, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1 });
        var kind = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), BorderBrush = (Brush)Application.Current.Resources["BorderBrush"], Padding = new Thickness(6, 1, 6, 1), VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = AppStrings.Uppercase(AppStrings.Get("web.detail.boxSet.label")), FontSize = 9, FontWeight = FontWeights.SemiBold, CharacterSpacing = 120, Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"] } };
        Grid.SetColumn(kind, 1); heading.Children.Add(kind); text.Children.Add(heading);
        text.Children.Add(new TextBlock { Text = SiloPlayer.Core.Localization.AppStrings.Get("web.detail.boxSet.filmCount", new Dictionary<string, object?> { ["count"] = set.MovieCount }) + (set.Years.Length > 0 ? " · " + set.Years : ""), FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"] });
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        grid.Children.Add(thumb); Grid.SetColumn(text, 1); grid.Children.Add(text);
        var enter = CreateKeyChip("↵"); enter.Tag = "QuickSelectedEnter"; enter.Visibility = Visibility.Collapsed; AutomationProperties.SetAccessibilityView(enter, AccessibilityView.Raw); Grid.SetColumn(enter, 2); grid.Children.Add(enter);
        var row = new Button { Tag = index, Padding = new Thickness(0), BorderThickness = new Thickness(0), Background = new SolidColorBrush(Colors.Transparent), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = new Border { CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 8, 12, 8), Child = grid } };
        MediaItemCardActions.BindText(row, "Name", element => AutomationProperties.SetName(element, SiloPlayer.Core.Localization.AppStrings.Get("web.detail.boxSet.searchOptionLabel", new Dictionary<string, object?> { ["title"] = set.Title, ["detail"] = SiloPlayer.Core.Localization.AppStrings.Get("web.detail.boxSet.filmCount", new Dictionary<string, object?> { ["count"] = set.MovieCount }) + " · " + set.Years })));
        var owner = _searchCts; var query = _renderedQuery; var generation = _boxSets.Generation;
        row.Click += (_, _) => { if (owner != null && IsCurrentSearchOwner(owner, query) && _boxSets.CanOpen(set, generation)) PickResult(index); };
        row.PointerMoved += (_, _) => { if (_boxSets.CanOpen(set, generation)) SelectResultByPointer($"box-set:{set.LibraryId}:{set.Id}"); };
        return row;
    }

    private FrameworkElement BuildResultRow(MediaItem item, int index)
    {
        var shown = SiloPlayer.Core.Services.EpisodeLabels.DisplayTitle(item.Type, item.EpisodeNumber, item.Title);
        var surface = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 8, 12, 8),
        };
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var thumb = new Border
        {
            Width = 40, Height = item.Type == "person" ? 40 : 56,
            CornerRadius = new CornerRadius(item.Type == "person" ? 20 : 10),
            Background = (Brush)Application.Current.Resources["SurfaceBrush"],
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (!string.IsNullOrWhiteSpace(item.PosterUrl))
        {
            thumb.Child = new Image { FlowDirection = FlowDirection.LeftToRight,
                Source = (ImageSource)RemoteImageConverter.Convert(
                    item.PosterUrl,
                    typeof(ImageSource),
                    null!,
                    string.Empty),
                Stretch = Stretch.UniformToFill
            };
        }
        else
        {
            thumb.Child = new TextBlock
            {
                Text = item.Type == "person" ? SiloPlayer.Core.Localization.AvatarInitials.OfWords((item.Title ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2)) : shown[..Math.Min(shown.Length, 24)],
                FontSize = item.Type == "person" ? 12 : 10,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.WrapWholeWords,
                LineHeight = item.Type == "person" ? 16 : 12.5, LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                MaxLines = 3,
                Margin = new Thickness(4, 0, 4, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
            };
        }
        Grid.SetColumn(thumb, 0);
        grid.Children.Add(thumb);

        var textStack = new StackPanel { Spacing = 0, VerticalAlignment = VerticalAlignment.Center };
        textStack.Children.Add(new TextBlock
        {
            Text = shown,
            FontSize = 14,
            FontWeight = FontWeights.Medium,
            LineHeight = 20, LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            Foreground = (Brush)Application.Current.Resources["PrimaryTextBrush"],
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
        });
        var subtitle = new List<string>();
        if (item.Year > 0) subtitle.Add(item.Year.ToString());
        subtitle.Add(TypeLabel(item.Type));
        textStack.Children.Add(new TextBlock
        {
            Text = item.Year > 0
                ? AppStrings.Get("web.search.yearAndType", new Dictionary<string, object?> { ["year"] = item.Year.ToString(), ["type"] = TypeLabel(item.Type) }, fallback: string.Join(" \u00B7 ", subtitle))
                : TypeLabel(item.Type),
            FontSize = 12,
            LineHeight = 16, LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
        });
        Grid.SetColumn(textStack, 1);
        grid.Children.Add(textStack);
        var enterHint = CreateKeyChip("↵");
        enterHint.Tag = "QuickSelectedEnter";
        enterHint.Visibility = Visibility.Collapsed;
        AutomationProperties.SetAccessibilityView(enterHint, AccessibilityView.Raw);
        Grid.SetColumn(enterHint, 2);
        grid.Children.Add(enterHint);

        surface.Child = grid;
        var row = new Button
        {
            Padding = new Thickness(0),
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Tag = index,
            Content = surface,
        };
        AutomationProperties.SetName(row,
            $"{AppStrings.Get("web.collections.editorHeader.open")} {shown}, {string.Join(", ", subtitle)}");
        var callbackOwner = _searchCts; var callbackQuery = _renderedQuery;
        row.Click += (_, _) => { if (callbackOwner != null && IsCurrentSearchOwner(callbackOwner, callbackQuery)) PickResultByKey((item.Type == "person" ? "person:" : "catalog:") + item.ContentId); };
        row.PointerMoved += (_, _) => SelectResultByPointer((item.Type == "person" ? "person:" : "catalog:") + item.ContentId);
        if (string.IsNullOrWhiteSpace(item.PlayContentId)) return row;
        var container = new Grid { Tag = index };
        container.Children.Add(row);
        var play = new Button { Width = 24, Height = 24, MinHeight = 0, MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(20,0,0,0), Padding = new Thickness(0), CornerRadius = new CornerRadius(12), Content = new FontIcon { Glyph = "\uE768", FontSize = 10 }, Opacity = 0 };
        MediaItemCardActions.BindText(play, "Name", element => AutomationProperties.SetName(element, SiloPlayer.Core.Localization.AppStrings.Get("web.item.card.play", new Dictionary<string, object?> { ["title"] = shown })));
        var rowQuery = _renderedQuery;
        var rowOwner = _searchCts;
        play.Click += (_, _) =>
        {
            if (rowOwner == null || !IsCurrentSearchOwner(rowOwner, rowQuery)) return;
            Hide();
            _ = App.Services.GetRequiredService<PlayerService>().PlayAsync(item.PlayContentId);
        };
        container.PointerEntered += (_, _) => play.Opacity = 1;
        container.PointerExited += (_, _) => { if (play.FocusState == FocusState.Unfocused) play.Opacity = 0; };
        play.GotFocus += (_, _) => play.Opacity = 1;
        play.LostFocus += (_, _) => play.Opacity = 0;
        container.Children.Add(play); return container;
    }

    private Button BuildRequestRow(RequestMediaResult item, int index)
    {
        var poster = new Border { Width = 40, Height = 56, CornerRadius = new CornerRadius(10), Background = (Brush)Application.Current.Resources["SurfaceBrush"], Opacity = item.Request.Requestable ? 1 : .7 };
        if (!string.IsNullOrWhiteSpace(item.PosterUrl))
        {
            poster.Child = new Image { FlowDirection = FlowDirection.LeftToRight,
                Source = (ImageSource)RemoteImageConverter.Convert(
                    item.PosterUrl,
                    typeof(ImageSource),
                    null!,
                    string.Empty),
                Stretch = Stretch.UniformToFill,
            };
        }
        else
        {
            poster.Child = new FontIcon
            {
                Glyph = "\uE7F4",
                FontSize = 16,
                Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
        }
        var text = new StackPanel { Spacing = 0, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = item.Title, FontSize = 14, FontWeight = FontWeights.Medium, LineHeight = 20, LineStackingStrategy = LineStackingStrategy.BlockLineHeight, TextTrimming = TextTrimming.CharacterEllipsis });
        var metadata = new List<string>();
        if (!string.IsNullOrWhiteSpace(item.YearText)) metadata.Add(item.YearText);
        metadata.Add(TypeLabel(item.MediaType));
        text.Children.Add(new TextBlock { Text = string.Join(" \u00B7 ", metadata), FontSize = 12, LineHeight = 16, LineStackingStrategy = LineStackingStrategy.BlockLineHeight, Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"] });
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(text, 1); grid.Children.Add(poster); grid.Children.Add(text);
        var requestable = item.Request.Requestable;
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        if (!string.IsNullOrEmpty(item.Request.Status))
        {
            var badge = ExternalTitleCard.StatusBadge(RequestViewerPolicy.Label(item.Request.Status, null, item.Request.State), display: () => MediaItemCardActions.RequestStatus(item.Request.Status, state: item.Request.State));
            badge.CornerRadius = new CornerRadius(10);
            badge.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(badge, 2); grid.Children.Add(badge);
        }
        else if (!requestable)
        {
            var reason = new TextBlock { Text = MediaItemCardActions.RequestReason(item.Request.Reason), FontSize = 11, VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"] };
            Grid.SetColumn(reason, 2); grid.Children.Add(reason);
        }
        var enter = CreateKeyChip("↵"); enter.Tag = "QuickSelectedEnter"; enter.Visibility = Visibility.Collapsed;
        AutomationProperties.SetAccessibilityView(enter, AccessibilityView.Raw);
        Grid.SetColumn(enter, 3); grid.Children.Add(enter);
        var surface = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 8, 12, 8),
            Child = grid,
        };
        var row = new Button
        {
            Padding = new Thickness(0),
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = surface,
            Tag = index,
        };
        AutomationProperties.SetName(row,
            $"{AppStrings.Get("web.collections.editorHeader.open")} {item.Title}, {string.Join(", ", metadata)}");
        var callbackOwner = _searchCts; var callbackQuery = _renderedQuery;
        row.Click += (_, _) => { if (callbackOwner != null && IsCurrentSearchOwner(callbackOwner, callbackQuery)) PickResultByKey($"request:{item.MediaType}:{item.TmdbId}"); };
        row.PointerMoved += (_, _) => SelectResultByPointer($"request:{item.MediaType}:{item.TmdbId}");
        return row;
    }

    // Kinds go through the shared itemTypeLabel mapping (official 5b953b3c6 added podcast); people and a missing type stay as before.
    private static string TypeLabel(string? type) => type?.ToLowerInvariant() switch
    {
        "person" => AppStrings.Get("web.search.person", fallback: "Person"),
        { } kind when SiloPlayer.Core.Localization.ItemTypeLabels.KeyFor(kind) != null => SiloPlayer.Core.Localization.ItemTypeLabels.Label(kind),
        _ => type ?? "",
    };

    private void SelectResultByPointer(string key)
    {
        if (_renderedQuery != SearchBox.Text.Trim()) return;
        var previousIndex = _selection.Index;
        _selectedByPointer = true;
        _selection.Select(key);
        if (_selection.Index == previousIndex) return;
        SyncSelectionHighlight();
    }

    private void SyncSelectionHighlight()
    {
        var wide = XamlRoot?.Size.Width >= 640;
        var hasQuery = !string.IsNullOrEmpty(SearchBox.Text.Trim());
        EscapeHint.Visibility = wide && !hasQuery ? Visibility.Visible : Visibility.Collapsed;
        SeeAllHint.Visibility = wide && hasQuery && _selection.Index < 0 && LoadingPanel.Visibility != Visibility.Visible
            && ResultsScroll.Visibility == Visibility.Visible && _boxSets.Items.Count + _results.Count + _peopleResults.Count + _requestResults.Count > 0
            ? Visibility.Visible : Visibility.Collapsed;
        SearchFooter.Visibility = wide && hasQuery ? Visibility.Visible : Visibility.Collapsed;
        FrameworkElement? selectedElement = null;
        foreach (var child in ResultsPanel.Children.SelectMany(child => child is StackPanel group
                     ? group.Children.Cast<UIElement>() : new[] { child }))
        {
            var candidate = child is Grid host ? host.Children.OfType<Button>().FirstOrDefault() : child;
            if (candidate is Button { Tag: int resultIndex, Content: Border surface } button)
            {
                surface.Background = resultIndex == _selection.Index
                    ? (Brush)Application.Current.Resources["AccentBackgroundBrush"]
                    : new SolidColorBrush(Colors.Transparent);
                if (surface.Child is Grid rowGrid)
                    foreach (var hint in rowGrid.Children.OfType<Border>().Where(hint => hint.Tag as string == "QuickSelectedEnter"))
                        hint.Visibility = wide && resultIndex == _selection.Index ? Visibility.Visible : Visibility.Collapsed;
                if (resultIndex == _selection.Index)
                {
                    selectedElement = button;
                }
            }
        }

        _selectedRow = selectedElement;
        // Scroll selected into view.
        if (selectedElement is not null && !_selectedByPointer)
        {
            selectedElement.StartBringIntoView(new Microsoft.UI.Xaml.BringIntoViewOptions
            {
                VerticalAlignmentRatio = 0.5,
                AnimationDesired = false,
            });
        }
    }

    // Keyboard focus stays in the search box while the arrows move, so a screen reader hears the row from here
    // (the official dialog points aria-activedescendant at it).
    private void AnnounceSelection()
    {
        if (_selectedRow is { } row) Announce(AutomationProperties.GetName(row), "search-selection");
    }

    /// <summary>Says once per search how many results it found (the official dialog's status line).</summary>
    private void AnnounceResults(string query)
    {
        if (query == _announcedQuery || _catalogPending || _peoplePending || _requestsPending || _boxSets.IsLoading) return;
        _announcedQuery = query;
        if (EmptyText.Visibility == Visibility.Visible) { Announce(EmptyText.Text, "search-results"); return; }
        var count = _results.Count + _peopleResults.Count + _boxSets.Items.Count;
        Announce(_requestResults.Count > 0
            ? AppStrings.Get("web.search.statusResultsAndRequests", new Dictionary<string, object?> { ["count"] = count, ["requests"] = _requestResults.Count })
            : AppStrings.Get("web.search.statusResults", new Dictionary<string, object?> { ["count"] = count }), "search-results");
    }

    private void Announce(string text, string activity)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var peer = FrameworkElementAutomationPeer.FromElement(SearchBox) ?? FrameworkElementAutomationPeer.CreatePeerForElement(SearchBox);
        peer?.RaiseNotificationEvent(AutomationNotificationKind.Other, AutomationNotificationProcessing.MostRecent, text, activity);
    }

    private void SearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        // Official #4287: candidate Enter, arrows and Escape belong to the IME.
        if (_imeComposition.ShouldIgnore(e)) return;
        switch (e.Key)
        {
            case VirtualKey.K when (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
                & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0:
                CloseFromShortcut();
                e.Handled = true;
                break;
            case VirtualKey.Down:
                if (_renderedQuery == SearchBox.Text.Trim())
                {
                    _selectedByPointer = false;
                    _selection.Move(1);
                    SyncSelectionHighlight();
                    AnnounceSelection();
                    e.Handled = true;
                }
                break;
            case VirtualKey.Up:
                if (_renderedQuery == SearchBox.Text.Trim())
                {
                    _selectedByPointer = false;
                    _selection.Move(-1);
                    SyncSelectionHighlight();
                    AnnounceSelection();
                    e.Handled = true;
                }
                break;
            case VirtualKey.Enter:
                if (_selection.Index >= 0 && _renderedQuery == SearchBox.Text.Trim())
                {
                    PickResult(_selection.Index);
                }
                else if (!string.IsNullOrWhiteSpace(SearchBox.Text))
                {
                    // No selection: navigate to full search page with query.
                    this.Hide();
                    var nav = App.Services.GetRequiredService<NavigationService>();
                    var query = SearchBox.Text.Trim();
                    nav.Navigate(typeof(SearchPage), new SearchVisit(query, query) { FromQuickSearch = true });
                }
                e.Handled = true;
                break;
            case VirtualKey.Escape:
                this.Hide();
                e.Handled = true;
                break;
        }
    }

    private void PickResultByKey(string key)
    {
        _selection.Select(key);
        PickResult(_selection.Index);
    }

    private void PickResult(int index)
    {
        if (_searchCts == null || !IsCurrentSearchOwner(_searchCts, _renderedQuery) || index < 0
            || index >= _boxSets.Items.Count + _results.Count + _peopleResults.Count + _requestResults.Count) return;
        var nav = App.Services.GetRequiredService<NavigationService>();
        if (index < _boxSets.Items.Count)
        {
            var set = _boxSets.Items[index];
            if (!_boxSets.CanOpen(set, _boxSets.Generation)) return;
            Hide(); nav.Navigate(typeof(BoxSetPage), new BoxSetNavigationArgs(set.Id, set.LibraryId)); return;
        }
        index -= _boxSets.Items.Count;
        this.Hide();
        if (_peopleFirst && index < _peopleResults.Count)
            nav.Navigate(typeof(PersonDetailPage), _peopleResults[index].Id);
        else if (_peopleFirst && index < _peopleResults.Count + _results.Count)
            nav.Navigate(typeof(ItemDetailPage), _results[index - _peopleResults.Count].ContentId);
        else if (!_peopleFirst && index < _results.Count) nav.Navigate(typeof(ItemDetailPage), _results[index].ContentId);
        else if (!_peopleFirst && index < _results.Count + _peopleResults.Count)
            nav.Navigate(typeof(PersonDetailPage), _peopleResults[index - _results.Count].Id);
        else
        {
            if (_auth.SelectedProfile?.RequestsAllowed == false) return;
            var item = _requestResults[index - _results.Count - _peopleResults.Count];
            nav.Navigate<RequestDetailPage>(new RequestDetailNavigation(item.MediaType, item.TmdbId));
        }
    }
}
