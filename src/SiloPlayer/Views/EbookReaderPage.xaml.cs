using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using Windows.Foundation;
using Windows.System.Display;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.Controls;

namespace SiloPlayer.Views;

public sealed partial class EbookReaderPage : Page
{
    private readonly EbooksApi _ebooksApi = App.Services.GetRequiredService<EbooksApi>();
    private readonly CatalogApi _catalogApi = App.Services.GetRequiredService<CatalogApi>();
    private readonly CancellationTokenSource _lifetime = new();
    private ExtractedEbook? _book;
    private MediaItemDetail? _item;
    private FileVersion? _selectedVersion;
    private List<FileVersion> _readerFiles = [];
    private byte[]? _sourceBytes;
    private readonly List<(string Directory, Task Writer)> _readerDirectories = [];
    private MangaChapter? _nextMangaChapter;
    private string _contentId = "";
    private int? _libraryId;
    private int _fileId;
    private int _chapterIndex;
    private double _chapterFraction;
    private bool _initialized;
    private bool _leaving;
    private bool _opening;
    private bool _rendererReady;
    private bool _rendererOpened;
    private string? _sharedLocation;
    private double _sharedProgress;
    private EbookReaderProgress? _restoreProgress;
    // The open file is only near the saved place until the reader moves: saving then would replace that place.
    private bool _openedApproximately;
    // Where the reader last was in this visit; the saved progress of a finished book can be from an earlier read.
    private double? _shownProgress;
    private int _rendererPageCount;
    private ApiIdentityContext _readerIdentity;
    private ApiRequestContext ReaderRequestContext => _ebooksApi.CaptureContext(_readerIdentity);
    private int _openGeneration;
    private const int SearchResultLimit = 1000;
    private int _searchGeneration;
    private CancellationTokenSource? _searchCancellation;
    private bool _suppressControls;
    private bool _savePending;
    private string _activePanel = "contents";
    private bool _panelOpen = true;
    private bool _rulerDragging;
    private DisplayRequest? _displayRequest;
    private bool _displayRequested;
    private string? _pendingHighlightText;
    private List<EbookReaderAnnotation> _annotations = [];
    private LatestSettingsWriter<Dictionary<string, object?>>? _settingsWriter;
    private readonly SemaphoreSlim _localSettingsGate = new(1, 1);
    private long _localSettingsRevision;
    private Dictionary<string, object?>? _latestReaderConfig;
    private string _readerSettingsDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SiloPlayer", "reader-settings");
    private static string ReaderWebViewDataDirectory => Environment.GetEnvironmentVariable("SILOPLAYER_READER_WEBVIEW_DIRECTORY") is { Length: > 0 } isolated
        ? Path.GetFullPath(isolated)
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SiloPlayer", "reader-webview");
    private readonly DispatcherTimer _progressTimer = new() { Interval = TimeSpan.FromSeconds(8) };
    private readonly DispatcherTimer _contextTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly Dictionary<Button, FrameworkElement> _profileChecks = [];

    public EbookReaderPage()
    {
        InitializeComponent();
        // Official #4287: Enter confirming an IME candidate must not start the book search.
        ImeCompositionGuard.Attach(SearchBox);
        FontSizeSlider.Value = 112;
        FontWeightSlider.Value = 400;
        LineHeightSlider.Value = 1.65;
        MarginSlider.Value = 24;
        MaxWidthSlider.Value = 74;
        BrightnessSlider.Value = 100;
        RulerPositionSlider.Value = 50;
        ThemeCombo.SelectedIndex = 0;
        FontCombo.SelectedIndex = 0;
        WritingModeCombo.SelectedIndex = 0;
        SpreadCombo.SelectedIndex = 0;
        FlowCombo.SelectedIndex = 0;
        InitializeReaderControls();
        InitializeLocalization();
        OpenPanel("contents");
        ReadingSurface.SizeChanged += (_, _) => UpdateRulerOverlay();
        UpdateReaderResponsiveLayout();
        _progressTimer.Tick += ProgressTimer_Tick;
        _contextTimer.Tick += (_, _) => ReaderContextInvalidated();
    }

    private void InitializeReaderControls()
    {
        BookmarkButton.Content = WebUiIcon.Create("bookmark", 16);
        foreach (var button in ReadingProfilesSection.Children.OfType<Button>())
        {
            var content = (FrameworkElement)button.Content;
            button.Content = null;
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var check = WebUiIcon.Create("check", 16);
            check.VerticalAlignment = VerticalAlignment.Center;
            AutomationProperties.SetName(check, "Selected profile");
            Grid.SetColumn(check, 1);
            row.Children.Add(content); row.Children.Add(check);
            button.Content = row;
            _profileChecks.Add(button, check);
        }
        UpdateReadingProfilePresentation();
    }

    private void UpdateReadingProfilePresentation()
    {
        // Match the source preset by its four settings rather than the last
        // clicked label; restored/custom settings can change the active choice.
        foreach (var (button, check) in _profileChecks)
        {
            var preset = (button.Tag as string) switch
            {
                "accessible" => (Font: "ui-sans-serif, system-ui, -apple-system, BlinkMacSystemFont, 'Segoe UI', sans-serif", Size: 126d, Line: 1.9d, Margin: 32d),
                "compact" => (Font: "inherit", Size: 96d, Line: 1.5d, Margin: 16d),
                _ => (Font: "ui-serif, Georgia, Cambria, 'Times New Roman', Times, serif", Size: 112d, Line: 1.75d, Margin: 28d),
            };
            var active = SelectedTag(FontCombo, "inherit") == preset.Font
                && Math.Abs(FontSizeSlider.Value - preset.Size) < 0.00001
                && Math.Abs(LineHeightSlider.Value - preset.Line) < 0.00001
                && Math.Abs(MarginSlider.Value - preset.Margin) < 0.00001;
            button.Background = (Brush)Application.Current.Resources[active ? "SurfaceRaisedBrush" : "AppBackgroundBrush"];
            button.BorderBrush = (Brush)Application.Current.Resources["BorderBrush"];
            AutomationProperties.SetItemStatus(button, active ? "Selected" : "Not selected");
            check.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _readerIdentity = _ebooksApi.CaptureIdentityContext();
        _ebooksApi.ContextInvalidated += ReaderContextInvalidated;
        _contextTimer.Start();
        _contentId = e.Parameter switch
        {
            EbookReaderNavigation n => n.ContentId,
            string id => id,
            _ => ""
        };
        var requestedFileId = e.Parameter is EbookReaderNavigation nav ? nav.FileId : null;
        _libraryId = e.Parameter is EbookReaderNavigation scoped ? scoped.LibraryId : null;
        if (string.IsNullOrWhiteSpace(_contentId))
        {
            ShowFailure(NotFound);
            return;
        }

        try
        {
            _item = await _catalogApi.GetItemDetailAsync(_contentId, _libraryId, _lifetime.Token);
            EnsureReaderContext();
            if (!string.Equals(_item.Type, "ebook", StringComparison.OrdinalIgnoreCase))
            {
                ShowFailure(NotFound);
                return;
            }
            TitleText.Text = _item.Title;
            if (App.MainWindowInstance is MainWindow window) window.SetDynamicTitle(_item.Title);
            _readerFiles = _item.Versions.Where(EbookReaderFormat.IsSupported).ToList();
            BuildFileSelector();
            await LoadMangaNavigationAsync();
            // A link such as a Home card names no file: open the one that holds the saved place, chosen once per visit.
            if (_readerFiles.Count > 1 && _readerFiles.All(file => file.FileId != requestedFileId))
                requestedFileId = await SavedFileIdAsync() ?? requestedFileId;
            var version = ChooseVersion(_readerFiles, requestedFileId);
            if (version == null)
            {
                ShowFailure(() => T("web.reader.page.unsupportedFormat", "Unsupported ebook format."));
                return;
            }
            var readerEnvironment = await CoreWebView2Environment.CreateWithOptionsAsync(
                null, ReaderWebViewDataDirectory, new CoreWebView2EnvironmentOptions());
            EnsureReaderContext();
            await ReaderWebView.EnsureCoreWebView2Async(readerEnvironment);
            EnsureReaderContext();
            ConfigureReaderWebView();
            await LoadPreferencesAsync();
            EnsureReaderContext();
            await LoadAnnotationsAsync();
            EnsureReaderContext();
            await OpenVersionAsync(version, restoreProgress: true);
            _progressTimer.Start();
            Focus(FocusState.Programmatic);
        }
        catch (OperationCanceledException ex)
        {
            if (!_leaving && !_lifetime.IsCancellationRequested && _ebooksApi.IsCurrentIdentityContext(_readerIdentity))
                ShowFailure(ex);
        }
        catch (Exception ex)
        {
            if (_item == null) ShowFailure(NotFound);
            else ShowFailure(ex);
        }
    }

    protected override async void OnNavigatedFrom(NavigationEventArgs e)
    {
        _leaving = true;
        RetireSearch();
        _contextTimer.Stop();
        _ebooksApi.ContextInvalidated -= ReaderContextInvalidated;
        await ClearRendererSearchAsync();
        _progressTimer.Stop();
        if (_initialized)
        {
            await ReadScrollFractionAsync();
            await SaveProgressAsync();
        }
        _lifetime.Cancel();
        ReleaseDisplayRequest();
        if (ReaderWebView.CoreWebView2 is { } core)
        {
            core.WebMessageReceived -= ReaderWebView_WebMessageReceived;
            core.NavigationStarting -= ReaderWebView_NavigationStarting;
            core.NewWindowRequested -= ReaderWebView_NewWindowRequested;
            core.PermissionRequested -= ReaderWebView_PermissionRequested;
            core.WebResourceRequested -= ReaderWebView_WebResourceRequested;
            core.ProcessFailed -= ReaderWebView_ProcessFailed;
        }
        ReaderWebView.Close();
        var readerDirectories = _readerDirectories.ToArray();
        _readerDirectories.Clear();
        _ = Task.Run(async () =>
        {
            foreach (var reader in readerDirectories)
                await EbookReaderCache.ReleaseAfterAsync(reader.Directory, reader.Writer);
        });
        base.OnNavigatedFrom(e);
    }

    private void EnsureReaderContext()
    {
        _lifetime.Token.ThrowIfCancellationRequested();
        if (_leaving || !_ebooksApi.IsCurrentIdentityContext(_readerIdentity)) throw new OperationCanceledException("Reader context changed.");
    }

    private void ReaderContextInvalidated()
    {
        if (_leaving || _lifetime.IsCancellationRequested || _ebooksApi.IsCurrentIdentityContext(_readerIdentity)) return;
        _lifetime.Cancel();
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_leaving) return;
            _initialized = false;
            _rendererReady = false;
            _rendererOpened = false;
            _openGeneration++;
            RetireSearch();
            _progressTimer.Stop();
            _contextTimer.Stop();
            ReleaseDisplayRequest();
            ReaderWebView.Close();
            ShowFailure(NotFound);
        });
    }

    private void ConfigureReaderWebView()
    {
        var core = ReaderWebView.CoreWebView2;
        core.Settings.AreHostObjectsAllowed = false;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.AreDefaultScriptDialogsEnabled = false;
        core.WebMessageReceived += ReaderWebView_WebMessageReceived;
        core.NavigationStarting += ReaderWebView_NavigationStarting;
        core.NewWindowRequested += ReaderWebView_NewWindowRequested;
        core.PermissionRequested += ReaderWebView_PermissionRequested;
        core.ProcessFailed += ReaderWebView_ProcessFailed;
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += ReaderWebView_WebResourceRequested;
    }

    private void ReaderWebView_NavigationStarting(CoreWebView2 sender, CoreWebView2NavigationStartingEventArgs args)
    {
        if (!EbookReaderWebPolicy.IsTrustedReaderUri(args.Uri))
            args.Cancel = true;
    }

    private void ReaderWebView_ProcessFailed(CoreWebView2 sender, CoreWebView2ProcessFailedEventArgs args)
    {
        if (_leaving || _lifetime.IsCancellationRequested) return;
        if (args.ProcessFailedKind is not (CoreWebView2ProcessFailedKind.BrowserProcessExited
            or CoreWebView2ProcessFailedKind.RenderProcessExited or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)) return;
        _rendererReady = false;
        _rendererOpened = false;
        ShowFailure(() => T(RendererOpenFailedKey, "Unable to open ebook") + $" ({args.ProcessFailedKind})");
    }

    private void ReaderWebView_NewWindowRequested(CoreWebView2 sender, CoreWebView2NewWindowRequestedEventArgs args)
    {
        args.Handled = true;
    }

    private void ReaderWebView_PermissionRequested(CoreWebView2 sender, CoreWebView2PermissionRequestedEventArgs args)
    {
        args.State = CoreWebView2PermissionState.Deny;
    }

    private void ReaderWebView_WebResourceRequested(CoreWebView2 sender, CoreWebView2WebResourceRequestedEventArgs args)
    {
        if (EbookReaderWebPolicy.IsAllowedSubresource(args.Request.Uri))
            return;

        args.Response = sender.Environment.CreateWebResourceResponse(
            new Windows.Storage.Streams.InMemoryRandomAccessStream(),
            403,
            "Blocked",
            "Content-Type: text/plain");
    }

    private static FileVersion? ChooseVersion(IEnumerable<FileVersion> versions, int? requested)
    {
        var list = versions.ToList();
        if (requested.HasValue)
        {
            var requestedVersion = list.FirstOrDefault(v => v.FileId == requested.Value);
            if (requestedVersion != null && EbookReaderFormat.IsSupported(requestedVersion))
                return requestedVersion;
        }
        return list.FirstOrDefault(v => FormatOf(v).Equals("epub", StringComparison.OrdinalIgnoreCase))
            ?? list.FirstOrDefault(EbookReaderFormat.IsSupported);
    }

    private static string FormatOf(FileVersion version) => EbookReaderFormat.Detect(version);

    private void BuildFileSelector()
    {
        _suppressControls = true;
        FileSelector.Items.Clear();
        foreach (var version in _readerFiles)
        {
            FileSelector.Items.Add(new ComboBoxItem
            {
                Content = FileOptionLabel(version),
                Tag = version.FileId,
            });
        }
        FileSelector.Visibility = _readerFiles.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        _suppressControls = false;
    }

    private async Task OpenVersionAsync(FileVersion version, bool restoreProgress)
    {
        if (_opening || _leaving) return;
        EnsureReaderContext();
        _opening = true;
        RetireSearch();
        try
        {
        await ClearRendererSearchAsync();
        if (_initialized)
        {
            await ReadScrollFractionAsync();
            await SaveProgressAsync();
        }

        _initialized = false;
        _openGeneration++;
        _rendererReady = false;
        _rendererOpened = false;
        _sharedLocation = null;
        _openedApproximately = false;
        // The last file's selection is gone with it.
        SetHighlightAvailable(false);
        _selectedVersion = version;
        _fileId = version.FileId;
        FormatText.Text = FormatOf(version).ToUpperInvariant();
        LoadingLayer.Visibility = Visibility.Visible;
        if (LoadingLayer.Children.FirstOrDefault() is StackPanel panel && panel.Children.FirstOrDefault() is ProgressRing ring)
            ring.IsActive = true;
        // No upstream key distinguishes the download step; English fallback.
        SetLoading(() => "Downloading book…");
        _sourceBytes = await _ebooksApi.ReadFileAsync(_contentId, _fileId, ReaderRequestContext, _lifetime.Token);
        _lifetime.Token.ThrowIfCancellationRequested();
        if (_leaving) return;
        SetLoading(() => T("web.reader.loading", "Loading reader..."));
        if (_readerDirectories.Count == 0)
            _ = Task.Run(() => EbookReaderCache.PruneInactive(EbookReaderCache.DefaultRoot));
        var cacheRoot = EbookReaderCache.Allocate(EbookReaderCache.DefaultRoot);
        var sourceBytes = _sourceBytes;
        var format = FormatOf(version);
        var materialization = Task.Run(async () =>
        {
            var book = EbookPackageExtractor.Extract(sourceBytes, cacheRoot, format);
            _lifetime.Token.ThrowIfCancellationRequested();
            await EbookPackageExtractor.WriteReaderSourceAsync(book, sourceBytes, _lifetime.Token);
            return book;
        }, _lifetime.Token);
        _readerDirectories.Add((cacheRoot, materialization));
        _book = await materialization;
        EnsureReaderContext();
        _lifetime.Token.ThrowIfCancellationRequested();
        if (_leaving) return;
        if (UsesSharedRenderer)
        {
            ReaderWebView.CoreWebView2.SetVirtualHostNameToFolderMapping(
                EbookReaderWebPolicy.BookHost, cacheRoot, CoreWebView2HostResourceAccessKind.Allow);
        }
        ReaderWebView.CoreWebView2.SetVirtualHostNameToFolderMapping(
            EbookReaderWebPolicy.ReaderHost,
            UsesSharedRenderer ? Path.Combine(AppContext.BaseDirectory, "Assets", "Reader") : _book.RootDirectory,
            CoreWebView2HostResourceAccessKind.DenyCors);
        BuildContents();
        UpdateFormatSpecificChrome();

        var saved = restoreProgress ? await TryGetProgressAsync() : null;
        if (_leaving) return;
        _restoreProgress = saved;
        _chapterIndex = saved == null || saved.FileId != _fileId ? 0 : ChapterFromProgress(saved.Progress);
        _chapterFraction = saved == null || saved.FileId != _fileId ? 0 : FractionWithinChapter(saved.Progress);
        _suppressControls = true;
        FileSelector.SelectedItem = FileSelector.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, _fileId));
        _suppressControls = false;
        _initialized = true;
        if (UsesSharedRenderer)
            ReaderWebView.Source = new Uri($"https://{EbookReaderWebPolicy.ReaderHost}/index.html?generation={_openGeneration}&fileId={_fileId}");
        else NavigateToChapter(_chapterIndex, _chapterFraction);
        }
        finally { _opening = false; }
    }

    private async Task LoadMangaNavigationAsync()
    {
        _nextMangaChapter = null;
        NextChapterButton.Visibility = Visibility.Collapsed;
        EndOfBookNextButton.Visibility = Visibility.Collapsed;
        if (string.IsNullOrWhiteSpace(_item?.SeriesId)) return;
        try
        {
            var series = await _catalogApi.GetItemDetailAsync(_item.SeriesId, _libraryId, _lifetime.Token);
            var chapters = SiloPlayer.Core.Helpers.MangaChapterPresentation.Flatten(series.Manga?.Chapters ?? []);
            var index = chapters.FindIndex(chapter => chapter.ContentId == _contentId);
            if (index < 0 || index + 1 >= chapters.Count) return;
            _nextMangaChapter = chapters[index + 1];
            ApplyNextChapterLabels();
            NextChapterButton.Visibility = Visibility.Visible;
        }
        catch (ApiException) { }
    }

    private void UpdateFormatSpecificChrome()
    {
        var comic = IsComicBook;
        SearchTab.IsEnabled = !comic;
        SearchBookVisibility(SearchTab.IsEnabled);
        ReadingProfilesSection.Visibility = comic ? Visibility.Collapsed : Visibility.Visible;
        ReadAloudSection.Visibility = comic ? Visibility.Collapsed : Visibility.Visible;
        FontSection.Visibility = comic ? Visibility.Collapsed : Visibility.Visible;
        ProseLayoutSection.Visibility = comic ? Visibility.Collapsed : Visibility.Visible;
        WidthSection.Visibility = comic || SelectedTag(FlowCombo, "paginated") == "scrolled" ? Visibility.Collapsed : Visibility.Visible;
        HyphenationCheck.Visibility = comic ? Visibility.Collapsed : Visibility.Visible;
        ReadingRulerCheck.Visibility = comic ? Visibility.Collapsed : Visibility.Visible;
        ReadingRulerToolbarButton.Visibility = comic ? Visibility.Collapsed : Visibility.Visible;
        RulerPositionSection.Visibility = !comic && ReadingRulerCheck.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        WritingModeSection.Visibility = comic ? Visibility.Collapsed : Visibility.Visible;
        SpreadSection.Visibility = SelectedTag(FlowCombo, "paginated") == "scrolled" ? Visibility.Collapsed : Visibility.Visible;
        if (comic && _panelOpen) SetPanelOpen(false);
        UpdateRulerOverlay();
        UpdateReadingProfilePresentation();
    }

    private void SearchBookVisibility(bool enabled)
    {
        if (!enabled && _activePanel == "search") OpenPanel("contents");
    }

    private async void FileSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressControls || !_initialized || FileSelector.SelectedItem is not ComboBoxItem item || item.Tag is not int fileId || fileId == _fileId)
            return;
        var version = _readerFiles.FirstOrDefault(candidate => candidate.FileId == fileId);
        if (version == null) return;
        try { await OpenVersionAsync(version, restoreProgress: true); }
        catch (OperationCanceledException ex)
        {
            if (!_leaving && !_lifetime.IsCancellationRequested && _ebooksApi.IsCurrentIdentityContext(_readerIdentity))
                ShowFailure(ex);
        }
        catch (Exception ex) { ShowFailure(ex); }
    }

    private void BuildContents()
    {
        ContentsList.Items.Clear();
        ContentsEmptyText.Visibility = Visibility.Collapsed;
        if (_book == null) return;
        // Shared formats publish their actual TOC through the trusted renderer
        // bridge. Keep the extracted spine for legacy saved-location migration.
        if (UsesSharedRenderer) return;
        for (var i = 0; i < _book.Chapters.Count; i++)
            ContentsList.Items.Add(new ListViewItem { Content = _book.Chapters[i].Title, Tag = i });
    }

    private void AdoptSharedContents(JsonElement message)
    {
        _suppressControls = true;
        ContentsList.Items.Clear();
        if (message.TryGetProperty("toc", out var toc) && toc.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in toc.EnumerateArray().Take(2048))
            {
                if (!entry.TryGetProperty("label", out var label) || label.ValueKind != JsonValueKind.String ||
                    !entry.TryGetProperty("href", out var href) || href.ValueKind != JsonValueKind.String) continue;
                var depth = entry.TryGetProperty("depth", out var level) && level.TryGetInt32(out var number)
                    ? Math.Clamp(number, 0, 32) : 0;
                ContentsList.Items.Add(new ListViewItem
                {
                    Tag = href.GetString(),
                    Content = new TextBlock { Text = label.GetString(), FontSize = 14, TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(depth * 16, 0, 0, 0) }
                });
            }
        }
        _suppressControls = false;
        ContentsEmptyText.Visibility = _activePanel == "contents" && ContentsList.Items.Count == 0
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void NavigateToChapter(int index, double fraction = 0)
    {
        if (_book == null || _book.Chapters.Count == 0) return;
        if (UsesSharedRenderer)
        {
            _ = NavigateSharedChapterAsync(index, fraction);
            return;
        }
        _chapterIndex = Math.Clamp(index, 0, _book.Chapters.Count - 1);
        _chapterFraction = Math.Clamp(fraction, 0, 1);
        var chapter = _book.Chapters[_chapterIndex];
        ContentsList.SelectedIndex = _chapterIndex;
        PreviousButton.IsEnabled = true;
        NextButton.IsEnabled = true;
        var path = string.Join('/', chapter.RelativePath.Split('/').Select(Uri.EscapeDataString));
        ReaderWebView.Source = new Uri($"https://{EbookReaderWebPolicy.ReaderHost}/{path}");
        UpdateProgressControls();
    }

    private async void ReaderWebView_NavigationCompleted(WebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        if (_leaving || _lifetime.IsCancellationRequested) return;
        if (!args.IsSuccess && args.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
        {
            ShowFailure(() => T(RendererOpenFailedKey, "Unable to open ebook") + $" ({args.WebErrorStatus})");
            return;
        }
        if (UsesSharedRenderer) return;
        LoadingLayer.Visibility = Visibility.Collapsed;
        if (!args.IsSuccess || _book == null) return;
        if (IsHtmlBook)
        {
            await ApplyAppearanceAsync();
            await ReaderWebView.ExecuteScriptAsync("(()=>{if(window.__siloSelectionBridge)return;window.__siloSelectionBridge=true;document.addEventListener('selectionchange',()=>{const text=(getSelection()?.toString()||'').trim();chrome.webview.postMessage(JSON.stringify({type:'selection',text}));});speechSynthesis.addEventListener?.('voiceschanged',()=>chrome.webview.postMessage(JSON.stringify({type:'voices'})));})()") ;
            await PopulateVoicesAsync();
            if (_chapterFraction > 0)
            {
                var axis = SelectedTag(FlowCombo, "paginated") == "paginated" ? "x" : "y";
                var script = axis == "x"
                    ? $"window.scrollTo(Math.max(0,(document.documentElement.scrollWidth-window.innerWidth)*{_chapterFraction.ToString(CultureInfo.InvariantCulture)}),0);"
                    : $"window.scrollTo(0,Math.max(0,(document.documentElement.scrollHeight-window.innerHeight)*{_chapterFraction.ToString(CultureInfo.InvariantCulture)}));";
                await ReaderWebView.ExecuteScriptAsync(script);
            }
            foreach (var annotation in _annotations.Where(a => a.Kind == "highlight" && AnnotationChapter(a) == _chapterIndex && !string.IsNullOrWhiteSpace(a.SelectedText)))
                await HighlightTextAsync(annotation.SelectedText);
            if (!string.IsNullOrWhiteSpace(_pendingHighlightText))
            {
                await HighlightTextAsync(_pendingHighlightText);
                _pendingHighlightText = null;
            }
        }
    }

    private async void ReaderWebView_WebMessageReceived(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (_leaving || _lifetime.IsCancellationRequested || !_ebooksApi.IsCurrentIdentityContext(_readerIdentity) || !EbookReaderWebPolicy.IsTrustedReaderUri(args.Source))
            return;

        try
        {
            using var message = JsonDocument.Parse(args.TryGetWebMessageAsString());
            if (UsesSharedRenderer && (!message.RootElement.TryGetProperty("hostGeneration", out var generation) || generation.GetInt32() != _openGeneration)) return;
            var type = message.RootElement.TryGetProperty("type", out var typeElement) ? typeElement.GetString() : null;
            if (type == "shell-ready" && UsesSharedRenderer)
            {
                await PushRendererLocaleAsync();
                await OpenSharedRendererAsync();
            }
            else if (type == "reader-ready" && UsesSharedRenderer)
            {
                _rendererReady = true;
                _rendererOpened = true;
                LoadingLayer.Visibility = Visibility.Collapsed;
                _rendererPageCount = message.RootElement.GetProperty("count").GetInt32();
                AdoptSharedContents(message.RootElement);
                await PopulateVoicesAsync();
                UpdateProgressControls();
            }
            else if (type == "relocate" && UsesSharedRenderer)
            {
                AdoptSharedSnapshot(message.RootElement);
            }
            else if (type is "reader-load-error" or "reader-open-error")
            {
                _rendererReady = false;
                _rendererOpened = false;
                ShowFailure(() => T(RendererOpenFailedKey, "Unable to open ebook"));
            }
            else if (type == "reader-error")
            {
                if (message.RootElement.TryGetProperty("count", out _) && message.RootElement.TryGetProperty("toc", out _))
                {
                    // An unresolved restore leaves the publication open for TOC
                    // recovery, but must not enable saves until reader-ready.
                    _rendererOpened = true;
                    AdoptSharedContents(message.RootElement);
                }
                LoadingLayer.Visibility = Visibility.Collapsed;
                // The renderer words its errors from the keyed locale payload.
                App.Services.GetRequiredService<ToastService>().Error(message.RootElement.GetProperty("message").GetString() ?? LocationUnavailableEnglish);
            }
            else if (type == "search-results")
            {
                if (_opening) return;
                if (message.RootElement.GetProperty("searchId").GetInt32() != _searchGeneration
                    || message.RootElement.GetProperty("hostGeneration").GetInt32() != _openGeneration
                    || message.RootElement.GetProperty("fileId").GetInt32() != _fileId) return;
                SearchResultsList.Items.Clear();
                if (message.RootElement.TryGetProperty("failed", out var failed) && failed.GetBoolean())
                {
                    SetSearchStatus(() => T("web.shell.errorBoundary.title", "Something went wrong"));
                    return;
                }
                foreach (var item in message.RootElement.GetProperty("items").EnumerateArray())
                {
                    var result = new BookSearchResult(0, item.GetProperty("chapterTitle").GetString() ?? "", item.GetProperty("snippet").GetString() ?? "", SearchBox.Text, item.GetProperty("cfi").GetString());
                    SearchResultsList.Items.Add(new ListViewItem { Content = $"{result.ChapterTitle}\n{result.Snippet}", Tag = result });
                }
                var count = SearchResultsList.Items.Count;
                var truncated = message.RootElement.GetProperty("truncated").GetBoolean();
                SetSearchStatus(() => SearchResultText(count, truncated));
            }
            else if (type == "selection")
            {
                var text = message.RootElement.TryGetProperty("text", out var textElement) ? textElement.GetString() : null;
                // Keep the slot measured so selecting text cannot move or resize the WebView.
                SetHighlightAvailable(!string.IsNullOrWhiteSpace(text));
            }
            else if (type == "voices")
            {
                await PopulateVoicesAsync();
            }
        }
        catch (JsonException) { }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!_leaving) ShowFailure(ex); }
    }

    private void SetHighlightAvailable(bool available)
    {
        HighlightButton.Opacity = available ? 1 : 0;
        HighlightButton.IsEnabled = HighlightButton.IsHitTestVisible = available;
        AutomationProperties.SetAccessibilityView(HighlightButton, available ? AccessibilityView.Content : AccessibilityView.Raw);
    }

    private async Task PopulateVoicesAsync()
    {
        if (ReaderWebView.CoreWebView2 == null || !IsHtmlBook) return;
        try
        {
            var selected = SelectedTag(VoiceCombo, "");
            var json = await ReaderWebView.ExecuteScriptAsync("JSON.stringify(speechSynthesis.getVoices().map(v=>({name:v.name,uri:v.voiceURI})))");
            var serialized = JsonSerializer.Deserialize<string>(json);
            var voices = string.IsNullOrWhiteSpace(serialized)
                ? []
                : JsonSerializer.Deserialize<List<ReaderVoice>>(serialized, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
            _suppressControls = true;
            VoiceCombo.Items.Clear();
            VoiceCombo.Items.Add(new ComboBoxItem { Content = T("web.reader.settings.voiceDefault", "Default"), Tag = "" });
            foreach (var voice in voices)
                VoiceCombo.Items.Add(new ComboBoxItem { Content = voice.Name, Tag = voice.Uri });
            SetComboByTag(VoiceCombo, selected);
            _suppressControls = false;
        }
        catch (JsonException) { }
    }

    private async Task ApplyAppearanceAsync()
    {
        if (UsesSharedRenderer)
        {
            await ReaderWebView.ExecuteScriptAsync($"window.siloReader?.appearance({JsonSerializer.Serialize(SharedSettings())})");
            UpdateRulerOverlay();
            return;
        }
        if (ReaderWebView.CoreWebView2 == null || !IsHtmlBook) return;
        var theme = SelectedTag(ThemeCombo, "light");
        var font = SelectedTag(FontCombo, "inherit");
        var colors = theme switch
        {
            "light" => ("#faf8f2", "#24211d"),
            "sepia" => ("#f4ecd8", "#433b2d"),
            _ => ("#111318", "#eceef3")
        };
        var flow = SelectedTag(FlowCombo, "paginated");
        var writingMode = SelectedTag(WritingModeCombo, "auto");
        var direction = RtlCheck.IsChecked == true ? "rtl" : "inherit";
        var hyphens = HyphenationCheck.IsChecked == true ? "auto" : "none";
        var brightness = BrightnessSlider.Value.ToString(CultureInfo.InvariantCulture);
        var maxWidth = MaxWidthSlider.Value.ToString(CultureInfo.InvariantCulture);
        var spread = SelectedTag(SpreadCombo, "auto");
        var columnRule = spread == "none" ? "column-count:1!important;" : $"column-width:{maxWidth}ch!important;";
        var flowCss = flow == "paginated"
            ? "height:calc(100vh - 64px)!important;max-width:none!important;" + columnRule + "column-gap:7vw!important;column-fill:auto!important;overflow-x:auto!important;overflow-y:hidden!important;"
            : "max-width:" + maxWidth + "ch!important;overflow:visible!important;";
        var css = $"html{{background:{colors.Item1}!important;color:{colors.Item2}!important;scroll-behavior:smooth;}}body{{{flowCss}margin:0 auto!important;padding:32px {MarginSlider.Value.ToString(CultureInfo.InvariantCulture)}px 80px!important;font-family:{font}!important;font-size:{FontSizeSlider.Value.ToString(CultureInfo.InvariantCulture)}%!important;font-weight:{FontWeightSlider.Value.ToString(CultureInfo.InvariantCulture)}!important;line-height:{LineHeightSlider.Value.ToString(CultureInfo.InvariantCulture)}!important;color:{colors.Item2}!important;background:{colors.Item1}!important;filter:brightness({brightness}%)!important;hyphens:{hyphens}!important;direction:{direction}!important;writing-mode:{(writingMode == "auto" ? "inherit" : writingMode)}!important;}}img,svg{{max-width:100%!important;height:auto!important;}}a{{color:#75a7ff!important;}}mark.silo-highlight{{background:#facc15;color:inherit;border-radius:2px;}}";
        var js = $"(()=>{{let s=document.getElementById('silo-reader-style');if(!s){{s=document.createElement('style');s.id='silo-reader-style';document.head.appendChild(s);}}s.textContent={JsonSerializer.Serialize(css)};document.documentElement.style.colorScheme={JsonSerializer.Serialize(theme == "light" || theme == "sepia" ? "light" : "dark")};}})();";
        await ReaderWebView.ExecuteScriptAsync(js);
        UpdateRulerOverlay();
    }

    private async Task ReadScrollFractionAsync()
    {
        if (UsesSharedRenderer)
        {
            if (!_rendererReady || ReaderWebView.CoreWebView2 == null) return;
            try
            {
                var generation = _openGeneration;
                var file = _fileId;
                var snapshot = await ReaderWebView.ExecuteScriptAsync("window.siloReader?.snapshot()");
                if (generation != _openGeneration || file != _fileId) return;
                using var value = JsonDocument.Parse(snapshot);
                if (value.RootElement.ValueKind == JsonValueKind.Object) AdoptSharedSnapshot(value.RootElement);
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Reader snapshot unavailable: {ex.Message}"); }
            return;
        }
        if (ReaderWebView.CoreWebView2 == null || !IsHtmlBook) return;
        try
        {
            var script = SelectedTag(FlowCombo, "paginated") == "paginated"
                ? "Math.max(0,Math.min(1,window.scrollX/Math.max(1,document.documentElement.scrollWidth-window.innerWidth)))"
                : "Math.max(0,Math.min(1,window.scrollY/Math.max(1,document.documentElement.scrollHeight-window.innerHeight)))";
            var json = await ReaderWebView.ExecuteScriptAsync(script);
            if (double.TryParse(json, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)) _chapterFraction = value;
        }
        catch { }
    }

    private double OverallProgress => UsesSharedRenderer ? _sharedProgress : _book == null || _book.Chapters.Count == 0 ? 0 : Math.Clamp((_chapterIndex + _chapterFraction) / _book.Chapters.Count, 0, 1);

    private void UpdateProgressControls()
    {
        _suppressControls = true;
        ProgressSlider.Value = OverallProgress;
        ProgressText.Text = ProgressPercentText();
        HeaderProgressText.Text = ProgressText.Text;
        var pageDetail = PageDetailText(ProgressText.Text);
        ToolTipService.SetToolTip(ProgressText, pageDetail);
        ToolTipService.SetToolTip(HeaderProgressText, pageDetail);
        EndOfBookNextButton.Visibility = _nextMangaChapter != null && OverallProgress >= 0.995
            ? Visibility.Visible : Visibility.Collapsed;
        _suppressControls = false;
    }

    private int ChapterFromProgress(double progress)
    {
        if (_book == null || _book.Chapters.Count == 0) return 0;
        return Math.Clamp(
            (int)Math.Floor(Math.Clamp(progress, 0, 0.999999) * _book.Chapters.Count),
            0,
            _book.Chapters.Count - 1);
    }

    private double FractionWithinChapter(double progress)
    {
        if (_book == null || _book.Chapters.Count == 0) return 0;
        return Math.Clamp(progress * _book.Chapters.Count - ChapterFromProgress(progress), 0, 1);
    }

    private async void ProgressTimer_Tick(object? sender, object e)
    {
        if (_savePending) return;
        _savePending = true;
        try
        {
            await ReadScrollFractionAsync();
            UpdateProgressControls();
            await SaveProgressAsync();
        }
        finally { _savePending = false; }
    }

    private async Task SaveProgressAsync()
    {
        if (!_initialized || (UsesSharedRenderer && (!_rendererReady || string.IsNullOrEmpty(_sharedLocation) || _openedApproximately))) return;
        try
        {
            await _ebooksApi.SaveProgressAsync(_contentId, new EbookReaderProgressInput
            {
                FileId = _fileId,
                Location = CurrentLocation,
                Progress = OverallProgress
            }, ReaderRequestContext, _lifetime.Token);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            // Navigating away cancels the page lifetime; progress saving is best effort.
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Ebook progress save failed: {ex}");
        }
    }

    private async Task<int?> SavedFileIdAsync()
    {
        // A failed read picks the default file; opening it reads again and reports the failure.
        try
        {
            var saved = await TryGetProgressAsync();
            EnsureReaderContext();
            return saved?.FileId;
        }
        catch (ApiException) { EnsureReaderContext(); return null; }
    }

    private async Task<EbookReaderProgress?> TryGetProgressAsync()
    {
        try
        {
            // A book never read answers with no progress, which names no file: there is no saved place.
            var saved = await _ebooksApi.GetProgressAsync(_contentId, _lifetime.Token);
            return saved.FileId > 0 ? saved : null;
        }
        catch (ApiException ex) when (ex.StatusCode == 404) { return null; }
    }

    private async Task LoadPreferencesAsync()
    {
        try
        {
            JsonElement config;
            JsonElement? local = null;
            var localPending = false;
            try { if (File.Exists(LocalReaderConfigPath)) { using var stored = JsonDocument.Parse(await File.ReadAllTextAsync(LocalReaderConfigPath)); local = stored.RootElement.GetProperty("config").Clone(); localPending = stored.RootElement.TryGetProperty("pending", out var pending) && pending.GetBoolean(); } } catch { }
            try { config = JsonSerializer.SerializeToElement((await _ebooksApi.GetReaderConfigAsync(_contentId, _lifetime.Token)).Config); }
            catch (Exception ex) when (ex is not OperationCanceledException && local.HasValue) { config = local.Value; SetSyncStatus(() => T("web.reader.sync.settingsFailed", "Reader settings are saved on this device, but could not sync. Reopen the book to reload server settings.")); }
            if (localPending && local.HasValue) config = local.Value;
            var settings = ReaderSettingsObject(JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(config.GetRawText()) ?? []);
            _suppressControls = true;
            SetComboByTag(ThemeCombo, GetString(settings, ["theme"], "light"));
            SetComboByTag(FontCombo, NormalizeFontFamily(GetString(settings, ["fontFamily", "font_family"], "inherit")));
            var fontSize = GetDouble(settings, ["fontSize", "font_size"], 112);
            FontSizeSlider.Value = Math.Clamp(fontSize <= 40 ? fontSize / 16d * 100d : fontSize, 80, 180);
            FontWeightSlider.Value = Math.Clamp(GetDouble(settings, ["fontWeight", "font_weight"], 400), 300, 800);
            LineHeightSlider.Value = Math.Clamp(GetDouble(settings, ["lineHeight", "line_height"], 1.65), 1.1, 2.4);
            MarginSlider.Value = Math.Clamp(GetDouble(settings, ["margin"], 24), 0, 64);
            BrightnessSlider.Value = Math.Clamp(GetDouble(settings, ["fontBrightness", "font_brightness"], 100), 70, 125);
            MaxWidthSlider.Value = Math.Clamp(GetDouble(settings, ["maxWidth", "max_width"], 74), 42, 96);
            RulerPositionSlider.Value = Math.Clamp(GetDouble(settings, ["readingRulerTop", "reading_ruler_top"], 50), 0, 100);
            HyphenationCheck.IsChecked = GetBool(settings, ["hyphenation"], true);
            RtlCheck.IsChecked = GetBool(settings, ["rtl"], false);
            ReadingRulerCheck.IsChecked = GetBool(settings, ["readingRuler", "reading_ruler"], false);
            SetComboByTag(WritingModeCombo, GetString(settings, ["writingMode", "writing_mode"], "auto"));
            SetComboByTag(SpreadCombo, GetString(settings, ["spread"], "auto"));
            SetComboByTag(FlowCombo, GetString(settings, ["flow"], "paginated"));
            _suppressControls = false;
            UpdateDisplayRequest();
            UpdateFormatSpecificChrome();
        }
        catch (ApiException ex) when (ex.StatusCode == 404) { }
    }

    private async Task SavePreferencesAsync()
    {
        if (!_initialized || _leaving || !_ebooksApi.IsCurrentIdentityContext(_readerIdentity)) return;
        var config = new Dictionary<string, object?>
        {
            ["settings"] = new Dictionary<string, object?>
            {
                ["theme"] = SelectedTag(ThemeCombo, "light"),
                ["fontFamily"] = SelectedTag(FontCombo, "inherit"),
                ["fontSize"] = FontSizeSlider.Value,
                ["fontWeight"] = FontWeightSlider.Value,
                ["hyphenation"] = HyphenationCheck.IsChecked == true,
                ["lineHeight"] = LineHeightSlider.Value,
                ["margin"] = MarginSlider.Value,
                ["maxWidth"] = MaxWidthSlider.Value,
                ["spread"] = SelectedTag(SpreadCombo, "auto"),
                ["flow"] = SelectedTag(FlowCombo, "paginated"),
                ["fontBrightness"] = BrightnessSlider.Value,
                ["rtl"] = RtlCheck.IsChecked == true,
                ["writingMode"] = SelectedTag(WritingModeCombo, "auto"),
                ["readingRuler"] = ReadingRulerCheck.IsChecked == true,
                ["readingRulerTop"] = RulerPositionSlider.Value,
            }
        };
        _latestReaderConfig = config;
        var revision = Interlocked.Increment(ref _localSettingsRevision);
        await SaveLocalReaderConfigAsync(config, pending: true, revision);
        if (revision != Volatile.Read(ref _localSettingsRevision)) return;
        _settingsWriter ??= new LatestSettingsWriter<Dictionary<string, object?>>(WriteReaderConfigAsync,
            error => SetSyncStatus(error == null ? null : () => T("web.reader.sync.settingsFailed", "Reader settings are saved on this device, but could not sync. Reopen the book to reload server settings.")), TimeSpan.FromMilliseconds(400));
        await _settingsWriter.SaveAsync(config, _lifetime.Token);
    }

    private string LocalReaderConfigPath => Path.Combine(_readerSettingsDirectory,
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(_readerIdentity.BaseUrl + "|" + _readerIdentity.ProfileId + "|" + _contentId))) + ".json");
    private async Task SaveLocalReaderConfigAsync(Dictionary<string, object?> config, bool pending, long revision)
    {
        await _localSettingsGate.WaitAsync();
        try
        {
            if (revision != Volatile.Read(ref _localSettingsRevision)) return;
            Directory.CreateDirectory(Path.GetDirectoryName(LocalReaderConfigPath)!);
            var temp = LocalReaderConfigPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(new { pending, config }));
            File.Move(temp, LocalReaderConfigPath, true);
        }
        catch (Exception) { SetSyncStatus(() => T("web.setup.wizard.saveFailed", "Failed to save")); }
        finally { _localSettingsGate.Release(); }
    }
    private async Task WriteReaderConfigAsync(Dictionary<string, object?> config, CancellationToken ct)
    {
        if (!_ebooksApi.IsCurrentIdentityContext(_readerIdentity)) throw new OperationCanceledException(ct);
        if (!_ebooksApi.HasReaderConfigRevision(_contentId))
            await _ebooksApi.GetReaderConfigAsync(_contentId, ct);
        try { await _ebooksApi.SaveReaderConfigAsync(_contentId, config, ct); }
        catch (ApiException ex) when (ex.StatusCode is 409 or 412)
        {
            await _ebooksApi.GetReaderConfigAsync(_contentId, ct);
            if (!_ebooksApi.IsCurrentIdentityContext(_readerIdentity)) throw new OperationCanceledException(ct);
            await _ebooksApi.SaveReaderConfigAsync(_contentId, config, ct);
        }
        if (ReferenceEquals(config, _latestReaderConfig))
            await SaveLocalReaderConfigAsync(config, pending: false, Volatile.Read(ref _localSettingsRevision));
    }

    private async Task LoadAnnotationsAsync()
    {
        if (_leaving || !_ebooksApi.IsCurrentIdentityContext(_readerIdentity)) return;
        AnnotationsList.Children.Clear();
        try
        {
            _annotations = await _ebooksApi.GetAnnotationsAsync(_contentId, _lifetime.Token);
            if (_leaving || !_ebooksApi.IsCurrentIdentityContext(_readerIdentity)) return;
            RenderAnnotations();
            if (UsesSharedRenderer && _rendererReady)
                await ReaderWebView.ExecuteScriptAsync($"window.siloReader?.annotations({JsonSerializer.Serialize(_annotations, ReaderJsonOptions)})");
        }
        catch (ApiException ex) when (ex.StatusCode == 404)
        {
            _annotations = [];
            EmptyAnnotationsText.Visibility = Visibility.Visible;
        }
    }

    private async Task ReloadAnnotationsAfterCancellationAsync()
    {
        if (_leaving || _lifetime.IsCancellationRequested || !_ebooksApi.IsCurrentIdentityContext(_readerIdentity)) return;
        // A canceled POST may already have committed. Reconcile instead of retrying it.
        try { await LoadAnnotationsAsync(); }
        catch (OperationCanceledException) { }
        catch (ApiException ex) { if (!_leaving) App.Services.GetRequiredService<ToastService>().Error(ex); }
    }

    private async void Bookmark_Click(object sender, RoutedEventArgs e)
    {
        if (_leaving || _book == null || UsesSharedRenderer && !_rendererReady) return;
        var generation = _openGeneration;
        try
        {
        await ReadScrollFractionAsync();
        if (_leaving || generation != _openGeneration) return;
        await _ebooksApi.CreateAnnotationAsync(_contentId, new EbookReaderAnnotationInput
        {
            // The note is saved annotation data, not interface text: keep the stored English form.
            Kind = "bookmark", Location = CurrentLocation, Note = _book.Format == "pdf" ? $"Page {_chapterIndex + 1}" : _book.Chapters[Math.Min(_chapterIndex, _book.Chapters.Count - 1)].Title
        }, ReaderRequestContext, _lifetime.Token);
        await LoadAnnotationsAsync();
        OpenPanel("annotations");
        }
        catch (OperationCanceledException) { await ReloadAnnotationsAfterCancellationAsync(); }
        catch (ApiException ex) { if (!_leaving) App.Services.GetRequiredService<ToastService>().Error(ex); }
    }

    private void NavigateToAnnotation(EbookReaderAnnotation annotation)
    {
        if (UsesSharedRenderer)
        {
            _ = ReaderWebView.ExecuteScriptAsync($"window.siloReader?.go({JsonSerializer.Serialize(annotation.CfiRange ?? annotation.Location)})");
            return;
        }
        if (string.IsNullOrWhiteSpace(annotation.Location)) return;
        var parts = annotation.Location.Split(';');
        if (!int.TryParse(parts.FirstOrDefault(p => p.StartsWith("chapter:"))?[8..], out var chapter) || _book == null || chapter < 0 || chapter >= _book.Chapters.Count)
        {
            App.Services.GetRequiredService<ToastService>().Error(LocationUnavailableEnglish);
            return;
        }
        var fractionText = parts.FirstOrDefault(p => p.StartsWith("fraction:"))?[9..];
        var fraction = double.TryParse(fractionText, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? f : 0;
        NavigateToChapter(chapter, fraction);
    }

    private void ContentsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_suppressControls && _initialized && UsesSharedRenderer && _rendererOpened &&
            ContentsList.SelectedItem is ListViewItem { Tag: string href })
        {
            // The renderer validates CFI and publication-local hrefs before navigation.
            _ = ReaderWebView.ExecuteScriptAsync($"window.siloReader?.go({JsonSerializer.Serialize(href)})");
            return;
        }
        if (_suppressControls || !_initialized || ContentsList.SelectedItem is not ListViewItem { Tag: int index } || index == _chapterIndex && (!UsesSharedRenderer || _rendererReady)) return;
        NavigateToChapter(index);
    }

    private async void Appearance_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_suppressControls) UpdateReadingProfilePresentation();
        if (_suppressControls || !_initialized) return;
        UpdateFormatSpecificChrome();
        await ApplyAppearanceAsync();
        await SavePreferencesAsync();
    }

    private async void AppearanceSlider_Changed(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (!_suppressControls) UpdateReadingProfilePresentation();
        if (_suppressControls || !_initialized) return;
        UpdateFormatSpecificChrome();
        await ApplyAppearanceAsync();
        await SavePreferencesAsync();
    }

    private async void AppearanceCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressControls || !_initialized) return;
        UpdateFormatSpecificChrome();
        await ApplyAppearanceAsync();
        await SavePreferencesAsync();
    }

    private void ProgressSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_suppressControls || !_initialized || _book == null) return;
        if (UsesSharedRenderer)
        {
            _ = ReaderWebView.ExecuteScriptAsync($"window.siloReader?.go('fraction:{e.NewValue.ToString("F6", CultureInfo.InvariantCulture)}')");
            return;
        }
        NavigateToChapter(ChapterFromProgress(e.NewValue), FractionWithinChapter(e.NewValue));
    }

    private async void Previous_Click(object sender, RoutedEventArgs e)
    {
        if (UsesSharedRenderer) { await ReaderWebView.ExecuteScriptAsync("window.siloReader?.prev()"); return; }
        if (SelectedTag(FlowCombo, "paginated") == "paginated" && ReaderWebView.CoreWebView2 != null)
        {
            var moved = await ReaderWebView.ExecuteScriptAsync("(()=>{if(window.scrollX>4){window.scrollBy({left:-window.innerWidth,behavior:'smooth'});return true;}return false;})()");
            if (string.Equals(moved, "true", StringComparison.OrdinalIgnoreCase)) return;
        }
        await ReadScrollFractionAsync();
        if (_chapterIndex > 0) NavigateToChapter(_chapterIndex - 1, 1);
    }

    private async void Next_Click(object sender, RoutedEventArgs e)
    {
        if (UsesSharedRenderer) { await ReaderWebView.ExecuteScriptAsync("window.siloReader?.next()"); return; }
        if (SelectedTag(FlowCombo, "paginated") == "paginated" && ReaderWebView.CoreWebView2 != null)
        {
            var moved = await ReaderWebView.ExecuteScriptAsync("(()=>{const max=document.documentElement.scrollWidth-window.innerWidth;if(window.scrollX<max-4){window.scrollBy({left:window.innerWidth,behavior:'smooth'});return true;}return false;})()");
            if (string.Equals(moved, "true", StringComparison.OrdinalIgnoreCase)) return;
        }
        await ReadScrollFractionAsync();
        if (_book != null && _chapterIndex + 1 < _book.Chapters.Count) NavigateToChapter(_chapterIndex + 1);
    }
    private void ReaderToolbar_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (Math.Abs(e.NewSize.Width - e.PreviousSize.Width) > .5) LayoutReaderToolbar();
    }

    // The least the title keeps on a one-row toolbar (or its whole width, when shorter), and the least it keeps before the
    // header position text is added beside the tools.
    private const double ReaderTitleMinimum = 96, ReaderTitleComfort = 168;
    private bool _readerToolbarHooked, _readerToolbarStacked, _readerToolbarLayingOut;

    /// <summary>
    /// One toolbar row while the tools (including a reserved Highlight slot) leave the title its room. When they do not,
    /// the tools take a second row and the title the whole first row. The header position text
    /// shows from 640px wherever it fits without taking the title's room. Measured, not a fixed breakpoint: a quiet toolbar stays one row at 460px.
    /// </summary>
    private void LayoutReaderToolbar()
    {
        if (ReaderToolbar == null) return;
        if (!_readerToolbarHooked)
        {
            _readerToolbarHooked = true;
            foreach (var element in new FrameworkElement[] { NextChapterButton, NextChapterLabel, FileSelector, ReadingRulerToolbarButton, DownloadButton })
                element.RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => LayoutReaderToolbar());
            TitleText.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => LayoutReaderToolbar());
            NextChapterLabel.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => LayoutReaderToolbar());
        }
        if (ReaderToolbar.ActualWidth <= 0 || _readerToolbarLayingOut) return;
        _readerToolbarLayingOut = true;
        try { LayoutReaderToolbarCore(); } finally { _readerToolbarLayingOut = false; }
    }

    private void LayoutReaderToolbarCore()
    {
        var compact = ActualWidth < 640;
        // Reserve only the icon at narrow widths, so a quiet toolbar can still fit on one row.
        ReaderToolbar.ColumnSpacing = compact ? 4 : 8;
        HighlightLabel.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        HighlightButton.Width = compact ? 32 : double.NaN;
        HighlightButton.Padding = compact ? new Thickness(0) : new Thickness(9, 0, 9, 0);
        // The next-chapter label shows from 640px (official), and on a crowded second row only while it fits.
        NextChapterLabel.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        FileSelector.Width = FileSelector.MaxWidth;
        var free = new Size(double.PositiveInfinity, double.PositiveInfinity);
        double Natural(FrameworkElement element)
        {
            if (element.Visibility != Visibility.Visible) return 0;
            element.Measure(free);
            return element.DesiredSize.Width;
        }
        double Cluster(StackPanel panel, UIElement? skip)
        {
            var widths = panel.Children.OfType<FrameworkElement>().Where(child => !ReferenceEquals(child, skip)).Select(Natural).Where(width => width > 0).ToArray();
            return widths.Sum() + panel.Spacing * Math.Max(0, widths.Length - 1);
        }
        double TextWidth(TextBlock text)
        {
            var probe = new TextBlock { Text = text.Text, FontSize = text.FontSize, FontWeight = text.FontWeight, FontFamily = text.FontFamily, CharacterSpacing = text.CharacterSpacing };
            probe.Measure(free);
            return probe.DesiredSize.Width;
        }
        var row = ReaderToolbar.ActualWidth - ReaderToolbar.Padding.Left - ReaderToolbar.Padding.Right;
        // Five columns: four column gaps whether or not a column has content.
        var gaps = ReaderToolbar.ColumnSpacing * (ReaderToolbar.ColumnDefinitions.Count - 1);
        var back = ReaderToolbar.Children.OfType<Button>().First().Width;
        var progress = Cluster(ReaderProgressCluster, HeaderProgressText);
        var position = HeaderProgressText.Width + (progress > 0 ? ReaderProgressCluster.Spacing : 0);
        var actions = Cluster(ReaderActionsCluster, null);
        var download = Natural(DownloadButton);
        var title = Math.Max(TextWidth(TitleText), FormatText.Text.Length > 0 ? TextWidth(FormatText) : 0) + TitleStack.Margin.Left + TitleStack.Margin.Right;
        var titleRoom = row - gaps - back - progress - actions - download;
        var stacked = titleRoom < Math.Min(title, ReaderTitleMinimum);
        bool showPosition;
        if (stacked)
        {
            // Second row: the progress cluster spans the first three columns, leaving two gaps between clusters.
            var room = row - 2 * ReaderToolbar.ColumnSpacing - actions - download;
            if (progress > room && NextChapterLabel.Visibility == Visibility.Visible)
            {
                NextChapterLabel.Visibility = Visibility.Collapsed;
                progress = Cluster(ReaderProgressCluster, HeaderProgressText);
            }
            if (progress > room && FileSelector.Visibility == Visibility.Visible)
            {
                // Keep the file picker usable; the main progress row already shows the position.
                FileSelector.Width = Math.Max(0, Math.Floor(room - (progress - FileSelector.Width)));
                progress = Cluster(ReaderProgressCluster, HeaderProgressText);
            }
            showPosition = progress + position <= room;
        }
        else showPosition = titleRoom - position >= Math.Min(title, ReaderTitleComfort);
        // Official: the header position is hidden below 640px (the progress row below still shows it).
        showPosition &= !compact;
        HeaderProgressText.Visibility = showPosition ? Visibility.Visible : Visibility.Collapsed;
        if (stacked != _readerToolbarStacked || Grid.GetRow(ReaderActionsCluster) != (stacked ? 1 : 0))
        {
            _readerToolbarStacked = stacked;
            Grid.SetColumnSpan(TitleStack, stacked ? 4 : 1);
            Grid.SetRow(ReaderProgressCluster, stacked ? 1 : 0);
            Grid.SetColumn(ReaderProgressCluster, stacked ? 0 : 2);
            Grid.SetColumnSpan(ReaderProgressCluster, stacked ? 3 : 1);
            ReaderProgressCluster.HorizontalAlignment = stacked ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
            Grid.SetRow(ReaderActionsCluster, stacked ? 1 : 0);
            Grid.SetRow(DownloadButton, stacked ? 1 : 0);
        }
        // The probes above measured the controls unconstrained; lay the toolbar out again with its real widths.
        ReaderToolbar.InvalidateMeasure();
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        var navigation = App.Services.GetRequiredService<NavigationService>();
        if (!string.IsNullOrWhiteSpace(_item?.SeriesId))
            navigation.Navigate<ItemDetailPage>(new ItemDetailNavigationArgs(_item.SeriesId, _libraryId));
        else
            navigation.GoBack();
    }
    private void Contents_Click(object sender, RoutedEventArgs e) => OpenPanel("contents");
    private void Search_Click(object sender, RoutedEventArgs e) => OpenPanel("search");
    private void Annotations_Click(object sender, RoutedEventArgs e) => OpenPanel("annotations");
    private void Settings_Click(object sender, RoutedEventArgs e) => OpenPanel("settings");
    private void PanelToggle_Click(object sender, RoutedEventArgs e) => SetPanelOpen(!_panelOpen);

    private void OpenPanel(string panel)
    {
        _activePanel = panel;
        SetPanelOpen(true);
        SettingsPanel.Visibility = panel == "settings" ? Visibility.Visible : Visibility.Collapsed;
        ContentsList.Visibility = panel == "contents" ? Visibility.Visible : Visibility.Collapsed;
        ContentsEmptyText.Visibility = panel == "contents" && UsesSharedRenderer && _rendererOpened && ContentsList.Items.Count == 0
            ? Visibility.Visible : Visibility.Collapsed;
        SearchPanel.Visibility = panel == "search" ? Visibility.Visible : Visibility.Collapsed;
        AnnotationsPanel.Visibility = panel == "annotations" ? Visibility.Visible : Visibility.Collapsed;
        foreach (var (tab, key) in new[] { (ContentsTab, "contents"), (SearchTab, "search"), (AnnotationsTab, "annotations"), (SettingsTab, "settings") })
        {
            tab.Background = panel == key ? (Brush)Application.Current.Resources["SurfaceRaisedBrush"] : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            tab.Opacity = 1;
            AutomationProperties.SetItemStatus(tab, panel == key ? "Selected" : "Not selected");
        }
        if (panel == "search") SearchBox.Focus(FocusState.Programmatic);
    }

    private void Reader_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateReaderResponsiveLayout();
    private void UpdateReaderResponsiveLayout()
    {
        if (SideColumn == null || PanelRow == null) return;
        var narrow = ActualWidth < 1024;
        SideColumn.Width = new GridLength(_panelOpen && !narrow ? 320 : 0);
        // The official narrow grid uses intrinsic panel rows: short contents
        // leave a reading viewport; Settings can consume the whole body.
        PanelRow.Height = _panelOpen && narrow
            ? _book?.Format == "pdf" && _activePanel == "settings"
                ? new GridLength(1, GridUnitType.Star) : GridLength.Auto
            : new GridLength(0);
        SidePanel.MaxHeight = narrow ? Math.Max(0, ActualHeight - 96) : double.PositiveInfinity;
        Grid.SetColumn(SidePanel, narrow ? 0 : 1);
        Grid.SetRow(SidePanel, narrow ? 1 : 0);
        FileSelector.Visibility = ActualWidth >= 640 && _readerFiles.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        SidePanel.BorderThickness = narrow ? new Thickness(0, 1, 0, 0) : new Thickness(1, 0, 0, 0);
        LayoutReaderToolbar();
    }

    private void SetPanelOpen(bool open)
    {
        _panelOpen = open;
        UpdateReaderResponsiveLayout();
        SidePanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        PanelToggleIcon.Glyph = open ? "\uE89F" : "\uE8A0";
        UpdatePanelToggleLabel();
    }

    private async void Highlight_Click(object sender, RoutedEventArgs e)
    {
        if (_leaving || ReaderWebView.CoreWebView2 == null || (!IsHtmlBook && !UsesSharedRenderer) || UsesSharedRenderer && !_rendererReady) return;
        var generation = _openGeneration;
        try
        {
        var json = await ReaderWebView.ExecuteScriptAsync(UsesSharedRenderer ? "window.siloReader?.selection()" : "(()=>{const s=getSelection();const text=(s?.toString()||'').trim();if(!text)return null;try{document.execCommand('hiliteColor',false,'#facc15');}catch{}return {text};})()");
        var selection = JsonSerializer.Deserialize<ReaderSelection>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        if (string.IsNullOrWhiteSpace(selection?.Text)) return;
        await ReadScrollFractionAsync();
        if (_leaving || generation != _openGeneration) return;
        await _ebooksApi.CreateAnnotationAsync(_contentId, new EbookReaderAnnotationInput
        {
            Kind = "highlight",
            Location = selection.Cfi ?? CurrentLocation,
            CfiRange = selection.Cfi,
            SelectedText = selection.Text,
            Style = "highlight",
            Color = "#facc15",
            // The WebUI draws a highlight only in the format it was made in.
            Metadata = new() { ["format"] = FormatOf(_selectedVersion!) }
        }, ReaderRequestContext, _lifetime.Token);
        await LoadAnnotationsAsync();
        }
        catch (OperationCanceledException) { await ReloadAnnotationsAfterCancellationAsync(); }
        catch (ApiException ex) { if (!_leaving) App.Services.GetRequiredService<ToastService>().Error(ex); }
    }

    private Border CreateAnnotationRow(EbookReaderAnnotation annotation)
    {
        // Notes, highlighted text and locations are the person's data; only the kind and action are interface text.
        var label = annotation.Kind == "bookmark"
            ? (string.IsNullOrWhiteSpace(annotation.Note) ? annotation.Location : annotation.Note)
            : (string.IsNullOrWhiteSpace(annotation.SelectedText) ? annotation.Note : annotation.SelectedText);
        var kind = AnnotationKindLabel(annotation);
        var open = new Button
        {
            Content = new TextBlock { Text = label ?? kind, TextWrapping = TextWrapping.Wrap, MaxLines = 3 },
            HorizontalContentAlignment = HorizontalAlignment.Left,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Tag = annotation
        };
        open.Click += (_, _) =>
        {
            NavigateToAnnotation(annotation);
        };
        var deleteLabel = T("web.reader.notes.delete", "Delete annotation");
        var delete = new Button { Content = deleteLabel, Tag = annotation, HorizontalAlignment = HorizontalAlignment.Right };
        AutomationProperties.SetName(delete, deleteLabel);
        delete.Click += async (_, _) =>
        {
            try
            {
                EnsureReaderContext();
                await _ebooksApi.DeleteAnnotationAsync(_contentId, annotation.Id, _lifetime.Token);
                EnsureReaderContext();
                await LoadAnnotationsAsync();
                // LoadAnnotationsAsync already refreshes the shared overlay without moving the reader.
                if (!UsesSharedRenderer && AnnotationChapter(annotation) == _chapterIndex)
                    NavigateToChapter(_chapterIndex, _chapterFraction);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ApiException or InvalidOperationException)
            {
                if (!_leaving && !_lifetime.IsCancellationRequested && _ebooksApi.IsCurrentIdentityContext(_readerIdentity))
                    App.Services.GetRequiredService<ToastService>().Error(ex);
            }
        };
        var stack = new StackPanel { Spacing = 6 };
        stack.Children.Add(new TextBlock { Text = kind, FontSize = 11, Opacity = 0.65 });
        stack.Children.Add(open);
        stack.Children.Add(delete);
        return new Border { Padding = new Thickness(8), CornerRadius = new CornerRadius(8), Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["CardBackgroundBrush"], Child = stack };
    }

    private async void RunSearch_Click(object sender, RoutedEventArgs e) => await RunSearchAsync();

    private async void SearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (ImeCompositionGuard.Attach(SearchBox).ShouldIgnore(e)) return;
        if (e.Key != Windows.System.VirtualKey.Enter) return;
        e.Handled = true;
        await RunSearchAsync();
    }

    private void RetireSearch()
    {
        ++_searchGeneration;
        _searchCancellation?.Cancel();
        _searchCancellation = null;
        SearchResultsList.Items.Clear();
        SetSearchStatus(() => "");
    }

    private async Task ClearRendererSearchAsync()
    {
        if (!UsesSharedRenderer || ReaderWebView.CoreWebView2 == null) return;
        try { await ReaderWebView.ExecuteScriptAsync("window.siloReader?.clearSearch()"); }
        catch (Exception) when (_leaving || _opening) { }
    }

    private async Task RunSearchAsync()
    {
        if (_opening || _leaving || (UsesSharedRenderer && !_rendererReady)) return;
        RetireSearch();
        var searchGeneration = _searchGeneration;
        var openGeneration = _openGeneration;
        var fileId = _fileId;
        var book = _book;
        var query = SearchBox.Text.Trim();
        await ClearRendererSearchAsync();
        if (_leaving || _opening || (UsesSharedRenderer && !_rendererReady) || searchGeneration != _searchGeneration || openGeneration != _openGeneration || fileId != _fileId) return;
        if (book == null || query.Length < 2) { SetSearchStatus(() => "Enter at least two characters."); return; }
        SetSearchStatus(() => T("web.search.searching", "Searching..."));
        if (UsesSharedRenderer)
        {
            // Preserve the page's own identity; only a missing renderer gets a host-scoped failure.
            await ReaderWebView.ExecuteScriptAsync($"Promise.resolve(window.siloReader?.find({JsonSerializer.Serialize(query)},{searchGeneration})).then(outcome=>{{if(outcome === undefined) outcome={{hostGeneration:{openGeneration},fileId:{fileId},searchId:{searchGeneration},items:[],truncated:false,failed:true}};if(outcome != null) chrome.webview.postMessage(JSON.stringify({{type:'search-results',...outcome}}))}})");
            return;
        }
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _searchCancellation = cancellation;
        var token = cancellation.Token;
        try
        {
            var outcome = await Task.Run(() => SearchBook(book, query, token), token);
            if (_leaving || _opening || token.IsCancellationRequested || searchGeneration != _searchGeneration || openGeneration != _openGeneration || fileId != _fileId) return;
            foreach (var result in outcome.Items)
                SearchResultsList.Items.Add(new ListViewItem { Content = $"{result.ChapterTitle}\n{result.Snippet}", Tag = result });
            SetSearchStatus(() => SearchResultText(outcome.Items.Count, outcome.Truncated));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(_searchCancellation, cancellation)) _searchCancellation = null;
        }
    }

    private static (List<BookSearchResult> Items, bool Truncated) SearchBook(ExtractedEbook book, string query, CancellationToken cancellationToken)
    {
        var results = new List<BookSearchResult>();
        for (var index = 0; index < book.Chapters.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var chapter = book.Chapters[index];
            var path = Path.GetFullPath(Path.Combine(book.RootDirectory, chapter.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
            if (!path.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(book.RootDirectory)) + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase) || !File.Exists(path)) continue;
            var html = File.ReadAllText(path);
            cancellationToken.ThrowIfCancellationRequested();
            var text = WebUtility.HtmlDecode(Regex.Replace(Regex.Replace(html, "<(script|style)[^>]*>.*?</\\1>", " ", RegexOptions.IgnoreCase | RegexOptions.Singleline), "<[^>]+>", " "));
            text = Regex.Replace(text, "\\s+", " ").Trim();
            var start = 0;
            while ((start = text.IndexOf(query, start, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (results.Count == SearchResultLimit) return (results, true);
                var left = Math.Max(0, start - 55);
                var length = Math.Min(text.Length - left, query.Length + 110);
                results.Add(new BookSearchResult(index, chapter.Title, (left > 0 ? "..." : "") + text.Substring(left, length) + (left + length < text.Length ? "..." : ""), query));
                start += Math.Max(1, query.Length);
            }
        }
        return (results, false);
    }

    private void SearchResultsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SearchResultsList.SelectedItem is not ListViewItem { Tag: BookSearchResult result }) return;
        if (UsesSharedRenderer && result.Cfi != null)
        {
            _ = ReaderWebView.ExecuteScriptAsync($"window.siloReader.go({JsonSerializer.Serialize(result.Cfi)})");
            return;
        }
        _pendingHighlightText = result.Query;
        NavigateToChapter(result.ChapterIndex);
    }

    private async Task HighlightTextAsync(string text)
    {
        var encoded = JsonSerializer.Serialize(text);
        await ReaderWebView.ExecuteScriptAsync($"(()=>{{const q={encoded}.toLowerCase();const w=document.createTreeWalker(document.body,NodeFilter.SHOW_TEXT);let n;while(n=w.nextNode()){{const i=n.nodeValue.toLowerCase().indexOf(q);if(i<0)continue;const r=document.createRange();r.setStart(n,i);r.setEnd(n,i+q.length);const m=document.createElement('mark');m.className='silo-highlight';r.surroundContents(m);m.scrollIntoView({{block:'center'}});return true;}}return false;}})()");
    }

    private async void Speak_Click(object sender, RoutedEventArgs e)
    {
        if (ReaderWebView.CoreWebView2 == null) return;
        var rate = SpeechRateSlider.Value.ToString(CultureInfo.InvariantCulture);
        var voice = JsonSerializer.Serialize(SelectedTag(VoiceCombo, ""));
        var textSource = UsesSharedRenderer ? "window.siloReader.text()" : "(getSelection()?.toString()||document.body.innerText)";
        await ReaderWebView.ExecuteScriptAsync($"(()=>{{speechSynthesis.cancel();const u=new SpeechSynthesisUtterance(({textSource}).trim());u.rate={rate};const uri={voice};if(uri)u.voice=speechSynthesis.getVoices().find(v=>v.voiceURI===uri)||null;speechSynthesis.speak(u);}})()");
    }

    private async void PauseSpeech_Click(object sender, RoutedEventArgs e)
    {
        if (ReaderWebView.CoreWebView2 != null) await ReaderWebView.ExecuteScriptAsync("speechSynthesis.paused?speechSynthesis.resume():speechSynthesis.pause()");
    }

    private async void StopSpeech_Click(object sender, RoutedEventArgs e)
    {
        if (ReaderWebView.CoreWebView2 != null) await ReaderWebView.ExecuteScriptAsync("speechSynthesis.cancel()");
    }

    private async void ResetSettings_Click(object sender, RoutedEventArgs e)
    {
        _suppressControls = true;
        SetComboByTag(ThemeCombo, "light"); SetComboByTag(FontCombo, "inherit"); SetComboByTag(WritingModeCombo, "auto"); SetComboByTag(SpreadCombo, "auto"); SetComboByTag(FlowCombo, "paginated");
        FontSizeSlider.Value = 112; FontWeightSlider.Value = 400; BrightnessSlider.Value = 100; LineHeightSlider.Value = 1.65; MarginSlider.Value = 24; MaxWidthSlider.Value = 74; RulerPositionSlider.Value = 50;
        HyphenationCheck.IsChecked = true; RtlCheck.IsChecked = false; ReadingRulerCheck.IsChecked = false;
        _suppressControls = false;
        UpdateFormatSpecificChrome();
        await ApplyAppearanceAsync();
        await SavePreferencesAsync();
    }

    private async void Profile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string profile }) return;
        _suppressControls = true;
        switch (profile)
        {
            case "accessible": SetComboByTag(FontCombo, "ui-sans-serif, system-ui, -apple-system, BlinkMacSystemFont, 'Segoe UI', sans-serif"); FontSizeSlider.Value = 126; LineHeightSlider.Value = 1.9; MarginSlider.Value = 32; break;
            case "compact": SetComboByTag(FontCombo, "inherit"); FontSizeSlider.Value = 96; LineHeightSlider.Value = 1.5; MarginSlider.Value = 16; break;
            default: SetComboByTag(FontCombo, "ui-serif, Georgia, Cambria, 'Times New Roman', Times, serif"); FontSizeSlider.Value = 112; LineHeightSlider.Value = 1.75; MarginSlider.Value = 28; break;
        }
        _suppressControls = false;
        UpdateReadingProfilePresentation();
        await ApplyAppearanceAsync();
        await SavePreferencesAsync();
    }

    private async void WakeLock_Click(object sender, RoutedEventArgs e)
    {
        UpdateDisplayRequest();
        await Task.CompletedTask;
    }

    private async void ReadingRulerToolbar_Click(object sender, RoutedEventArgs e)
    {
        if (IsComicBook) return;
        ReadingRulerCheck.IsChecked = ReadingRulerCheck.IsChecked != true;
        UpdateFormatSpecificChrome();
        await SavePreferencesAsync();
    }

    private void UpdateRulerOverlay()
    {
        var visible = !IsComicBook && ReadingRulerCheck.IsChecked == true;
        // Matches the WebUI's keyed toggle label; the ruler state is shown by the button paint and the overlay.
        AutomationProperties.SetName(ReadingRulerToolbarButton, T("web.reader.toolbar.toggleRuler", "Toggle reading ruler"));
        ReadingRulerToolbarButton.Background = visible
            ? (Brush)Application.Current.Resources["SurfaceRaisedBrush"] : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        RulerOverlay.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        RulerDragButton.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        RulerPositionSection.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible || ReadingSurface.ActualHeight <= 0) return;
        var y = ReadingSurface.ActualHeight * Math.Clamp(RulerPositionSlider.Value, 0, 100) / 100d;
        var bandHeight = Math.Clamp(16d * (FontSizeSlider.Value / 100d) * LineHeightSlider.Value + 6d, 28d, 96d);
        RulerBand.Height = bandHeight;
        RulerBand.Margin = new Thickness(0, Math.Max(0, y - bandHeight / 2d), 0, 0);
        RulerShadeAbove.Height = Math.Max(0, y - bandHeight / 2d);
        RulerDragButton.Margin = new Thickness(0, Math.Clamp(y - 22d, 0, Math.Max(0, ReadingSurface.ActualHeight - 44d)), 8, 0);
    }

    private void RulerDragButton_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _rulerDragging = true;
        RulerDragButton.CapturePointer(e.Pointer);
        MoveRulerTo(e.GetCurrentPoint(ReadingSurface).Position);
        e.Handled = true;
    }

    private void RulerDragButton_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_rulerDragging) return;
        MoveRulerTo(e.GetCurrentPoint(ReadingSurface).Position);
        e.Handled = true;
    }

    private async void RulerDragButton_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_rulerDragging) return;
        MoveRulerTo(e.GetCurrentPoint(ReadingSurface).Position);
        _rulerDragging = false;
        RulerDragButton.ReleasePointerCapture(e.Pointer);
        await SavePreferencesAsync();
        e.Handled = true;
    }

    private void MoveRulerTo(Point point)
    {
        if (ReadingSurface.ActualHeight <= 0) return;
        _suppressControls = true;
        RulerPositionSlider.Value = Math.Clamp(point.Y / ReadingSurface.ActualHeight * 100d, 0, 100);
        _suppressControls = false;
        UpdateRulerOverlay();
    }

    private async void NextChapter_Click(object sender, RoutedEventArgs e)
    {
        if (_nextMangaChapter == null) return;
        await ReadScrollFractionAsync();
        await SaveProgressAsync();
        App.Services.GetRequiredService<NavigationService>()
            .Navigate<EbookReaderPage>(new EbookReaderNavigation(_nextMangaChapter.ContentId, LibraryId: _libraryId));
    }

    private static Windows.Storage.Pickers.FileSavePicker CreateReaderDownloadPicker(FileVersion version, string? title)
    {
        var format = FormatOf(version).ToLowerInvariant();
        var basename = DownloadFileTransfer.SafeFileName(version.FileName ?? version.FilePath ?? title, "book");
        var extension = DownloadFileTransfer.GetSaveFileSuggestion(null, "book", format).Extension;
        var suggestion = DownloadFileTransfer.GetSaveFileSuggestion(Path.GetFileNameWithoutExtension(basename) + extension, "book");
        var picker = new Windows.Storage.Pickers.FileSavePicker { SuggestedFileName = suggestion.FileName };
        picker.FileTypeChoices.Add("Book file", [suggestion.Extension]);
        return picker;
    }

    private async void Download_Click(object sender, RoutedEventArgs e)
    {
        if (_sourceBytes == null || _selectedVersion == null || App.MainWindowInstance == null) return;
        var picker = CreateReaderDownloadPicker(_selectedVersion, _item?.Title);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindowInstance));
        var file = await picker.PickSaveFileAsync();
        if (file != null) await Windows.Storage.FileIO.WriteBytesAsync(file, _sourceBytes);
    }

    private void UpdateDisplayRequest()
    {
        try
        {
            if (WakeLockCheck.IsChecked == true && !_displayRequested)
            {
                _displayRequest ??= new DisplayRequest();
                _displayRequest.RequestActive();
                _displayRequested = true;
            }
            else if (WakeLockCheck.IsChecked != true) ReleaseDisplayRequest();
        }
        catch { _displayRequested = false; }
    }

    private void ReleaseDisplayRequest()
    {
        if (!_displayRequested || _displayRequest == null) return;
        try { _displayRequest.RequestRelease(); } catch { }
        _displayRequested = false;
    }

    private void Page_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.OriginalSource is TextBox or PasswordBox or ComboBox) return;
        if (e.Key == Windows.System.VirtualKey.Left) { Previous_Click(sender, new RoutedEventArgs()); e.Handled = true; }
        else if (e.Key == Windows.System.VirtualKey.Right) { Next_Click(sender, new RoutedEventArgs()); e.Handled = true; }
        else if (e.Key == Windows.System.VirtualKey.Escape) { Back_Click(sender, new RoutedEventArgs()); e.Handled = true; }
    }

    private static string SelectedTag(ComboBox combo, string fallback) => (combo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? fallback;
    private static void SetComboByTag(ComboBox combo, string value) => combo.SelectedItem = combo.Items.OfType<ComboBoxItem>().FirstOrDefault(i => string.Equals(i.Tag?.ToString(), value, StringComparison.OrdinalIgnoreCase)) ?? combo.Items[0];
    private static Dictionary<string, JsonElement> ReaderSettingsObject(Dictionary<string, JsonElement> config)
    {
        if (!config.TryGetValue("settings", out var settings) || settings.ValueKind != JsonValueKind.Object)
            return new Dictionary<string, JsonElement>(config, StringComparer.OrdinalIgnoreCase);
        return settings.EnumerateObject().ToDictionary(property => property.Name, property => property.Value, StringComparer.OrdinalIgnoreCase);
    }
    private static bool TryGet(Dictionary<string, JsonElement> config, IEnumerable<string> keys, out JsonElement value)
    {
        foreach (var key in keys)
            if (config.TryGetValue(key, out value)) return true;
        value = default;
        return false;
    }
    private static string GetString(Dictionary<string, JsonElement> config, IEnumerable<string> keys, string fallback)
        => TryGet(config, keys, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? fallback : fallback;
    private static double GetDouble(Dictionary<string, JsonElement> config, IEnumerable<string> keys, double fallback)
        => TryGet(config, keys, out var value) && value.TryGetDouble(out var result) ? result : fallback;
    private static bool GetBool(Dictionary<string, JsonElement> config, IEnumerable<string> keys, bool fallback)
        => TryGet(config, keys, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : fallback;
    private static string NormalizeFontFamily(string value) => value switch
    {
        "Georgia" or "Georgia, serif" or "Merriweather, Georgia, serif" or "ui-serif, Georgia, Cambria, serif" => "ui-serif, Georgia, Cambria, 'Times New Roman', Times, serif",
        "Segoe UI" or "Atkinson Hyperlegible" or "Inter, ui-sans-serif, system-ui, sans-serif" => "ui-sans-serif, system-ui, -apple-system, BlinkMacSystemFont, 'Segoe UI', sans-serif",
        _ => value,
    };
    private static readonly JsonSerializerOptions ReaderJsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private bool UsesSharedRenderer => _book != null;
    private string CurrentLocation => UsesSharedRenderer ? _sharedLocation ?? "" : $"chapter:{_chapterIndex};fraction:{_chapterFraction.ToString("F6", CultureInfo.InvariantCulture)}";

    private object SharedSettings() => new
    {
        theme = SelectedTag(ThemeCombo, "light"), fontFamily = SelectedTag(FontCombo, "inherit"),
        fontSize = FontSizeSlider.Value, fontWeight = FontWeightSlider.Value, lineHeight = LineHeightSlider.Value,
        margin = MarginSlider.Value, maxWidth = MaxWidthSlider.Value, fontBrightness = BrightnessSlider.Value,
        flow = SelectedTag(FlowCombo, "paginated"), spread = SelectedTag(SpreadCombo, "auto"),
        writingMode = SelectedTag(WritingModeCombo, "auto"), rtl = RtlCheck.IsChecked == true, hyphenation = HyphenationCheck.IsChecked == true
    };

    private async Task OpenSharedRendererAsync()
    {
        if (_book == null || _leaving) return;
        var saved = _restoreProgress;
        var sameFile = saved?.FileId == _fileId;
        var options = new
        {
            url = $"https://{EbookReaderWebPolicy.BookHost}/reader-source.{_book.Format}",
            format = _book.Format, fileFormat = _selectedVersion == null ? _book.Format : FormatOf(_selectedVersion),
            // A location resolves only in the file it was saved from; elsewhere the book opens at about the same fraction.
            location = sameFile ? saved!.Location : null, progress = sameFile ? saved!.Progress : (double?)null,
            fallback = saved == null ? (double?)null : EbookReaderPlace.OpeningFraction(saved.Progress, _shownProgress),
            chapters = _book.LegacyChapterPaths ?? _book.Chapters.Select(chapter => chapter.RelativePath).ToArray(),
            settings = SharedSettings(), annotations = _annotations
        };
        await ReaderWebView.ExecuteScriptAsync($"window.siloReader.open({JsonSerializer.Serialize(options, ReaderJsonOptions)}).catch(e=>chrome.webview.postMessage(JSON.stringify({{type:'reader-open-error',hostGeneration:{_openGeneration},message:e.message}})))");
    }

    private async Task NavigateSharedChapterAsync(int index, double fraction)
    {
        if (_book == null || _leaving) return;
        var command = _book.Format == "pdf" ? $"window.siloReader?.chapter({index})"
            : $"window.siloReader?.go('chapter:{index};fraction:{fraction.ToString("F6", CultureInfo.InvariantCulture)}')";
        await ReaderWebView.ExecuteScriptAsync(command);
    }

    private void AdoptSharedSnapshot(JsonElement value)
    {
        var location = value.GetProperty("location").GetString();
        var progress = value.GetProperty("progress").GetDouble();
        if (string.IsNullOrWhiteSpace(location) || !double.IsFinite(progress)) return;
        _sharedLocation = location;
        _sharedProgress = Math.Clamp(progress, 0, 1);
        _openedApproximately = value.TryGetProperty("atOpening", out var opening) && opening.ValueKind == JsonValueKind.True;
        if (!_openedApproximately) _shownProgress = _sharedProgress;
        _chapterIndex = value.GetProperty("index").GetInt32();
        if (_book?.Format == "epub" && value.TryGetProperty("chapterIndex", out var chapter) && chapter.GetInt32() >= 0)
            _chapterIndex = chapter.GetInt32();
        _suppressControls = true;
        if (!UsesSharedRenderer) ContentsList.SelectedIndex = _chapterIndex;
        _suppressControls = false;
        UpdateProgressControls();
    }

    private bool IsHtmlBook => _book?.Format is "epub" or "fb2";
    private bool IsComicBook => _book?.Format is "cbz" or "cbr";
    private static int AnnotationChapter(EbookReaderAnnotation annotation)
    {
        var part = annotation.Location?.Split(';').FirstOrDefault(value => value.StartsWith("chapter:", StringComparison.OrdinalIgnoreCase));
        return part != null && int.TryParse(part[8..], out var chapter) ? chapter : -1;
    }
}

public sealed record EbookReaderNavigation(string ContentId, int? FileId = null, int? LibraryId = null);
internal sealed record ReaderSelection(string Text, string? Cfi = null);
internal sealed record BookSearchResult(int ChapterIndex, string ChapterTitle, string Snippet, string Query, string? Cfi = null);
internal sealed record ReaderVoice(string Name, string Uri);
