using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Collections;
using SiloPlayer.Core.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Helpers;
using SiloPlayer.Services;

namespace SiloPlayer.Views;

public sealed partial class CollectionEditorPage
{
    private bool _newSynced;
    private Func<Task>? _retrySyncedLoad;
    private string _syncedSource = "mdblist";
    private readonly Border _syncedCreatePanel = new();
    private readonly StackPanel _syncedBody = new() { Spacing = 16 };
    private readonly StackPanel _syncedChoices = new() { Spacing = 0 };
    private readonly TextBox _syncedLink = new();
    private readonly TextBlock _syncedError = new() { TextWrapping = TextWrapping.Wrap, FontSize = 13 };
    private readonly StackPanel _syncedChart = new() { Spacing = 8 };
    private readonly ComboBox _chartPreset = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ComboBox _chartMedia = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ComboBox _chartWindow = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private CollectionsViewModel? _syncedImports;
    private CollectionTemplate? _syncedPick;
    private int _syncedLoadGeneration;
    private bool _sourceChoiceLoading;
    private readonly TextBox _listSearch = new() { PlaceholderText = "Search MDBList and popular picks", MinHeight = 44 };
    private bool _syncedCheckFailed;
    private readonly StackPanel _listSearchPanel = new() { Spacing = 8 };
    private readonly StackPanel _syncedLibraryChoices = new() { Spacing = 4 };
    private readonly TextBox _titleLimit = new() { PlaceholderText = "No limit", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ComboBox _newSchedule = new() { HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 44 };
    private CancellationTokenSource? _listSearchDebounce;
    private CollectionCapabilitiesResponse? _creationCapabilities;
    private bool _pickingTemplate;
    private readonly Dictionary<string, string> _sourceLinks = new();
    private MDBListFeedOrder _syncedMdbListOrder = MDBListFeedOrder.Rank;
    private string _previousSyncedMdbListLink = "";
    private StackPanel? _syncedMdbListOrderField;
    private RadioButton? _syncedMdbListRank;
    private RadioButton? _syncedMdbListCustom;
    private bool _updatingNewMdbListOrder;

    private async Task ConfigureSyncedCreationAsync()
    {
        _newSynced = true;
        ViewModel.CollectionType = "synced";
        _syncedCreatePanel.Child = _syncedBody; PanelStyle(_syncedCreatePanel, ActualWidth < 640 ? 20 : 24);
        EditorPrimaryColumn.Children.Insert(1, _syncedCreatePanel);
        _syncedBody.Spacing = 20;
        _syncedBody.Children.Add(new StackPanel { Spacing = 4, Children = {
            CollectionText.Keyed(new TextBlock { Text = "The list it follows", FontSize = 17, LineHeight = 25.5, LineStackingStrategy = LineStackingStrategy.BlockLineHeight, FontWeight = FontWeights.SemiBold }, "web.collections.copy.syncedHeading"),
            CollectionText.Keyed(new TextBlock { Text = "Titles come from this list and update on its schedule.", FontSize = 13.5, LineHeight = 20.25, LineStackingStrategy = LineStackingStrategy.BlockLineHeight, Foreground = CurrentBrush("SecondaryTextBrush"), TextWrapping = TextWrapping.Wrap }, "web.collections.copy.syncedCaption")
        } });
        var client = App.Services.GetRequiredService<SiloApiClient>();
        var context = client.CaptureContext();
        try { _creationCapabilities = await App.Services.GetRequiredService<CollectionsApi>().GetCollectionCapabilitiesAsync(); }
        catch { _syncedCheckFailed = true; _syncedError.Text = SyncedCheckFailedText(); }
        if (!_editorActive || !client.IsCurrentContext(context)) return;
        var offeredSources = new[] { "mdblist", "tmdb", "tmdb_list" }.Where(source => _creationCapabilities?.ImportSources?.Contains(source) == true).ToArray();
        _syncedSource = offeredSources.FirstOrDefault() ?? "";
        var tabs = new SiloPlayer.Controls.WrapPanel { HorizontalSpacing = 4, VerticalSpacing = 4 };
        foreach (var (source, label, key) in new[] { ("mdblist", "MDBList", "sourceMdblist"), ("tmdb", "TMDB chart", "sourceTmdbChart"), ("tmdb_list", "TMDB list", "sourceTmdbList") })
        {
            if (!offeredSources.Contains(source)) continue;
            var button = CollectionText.KeyedContent(SyncedSourceTab(label, source == _syncedSource), "web.collections.types." + key);
            button.Checked += (_, _) => { _sourceLinks[_syncedSource] = _syncedLink.Text; _syncedSource = source; _syncedPick = null; _pickingTemplate = true; _syncedLink.Text = _sourceLinks.GetValueOrDefault(source, ""); _pickingTemplate = false; RenderSyncedSource(newPick: true); }; tabs.Children.Add(button);
        }
        _syncedBody.Children.Add(new Border { Child = tabs, Padding = new(4), CornerRadius = new(12), Background = CurrentBrush("SurfaceBrush"), HorizontalAlignment = HorizontalAlignment.Left });
        _listSearch.IsEnabled = _creationCapabilities?.MdblistSearch == true;
        AutomationProperties.SetName(_listSearch, "Search lists"); Localized.SetName(_listSearch, "web.collections.templateGallery.searchLists");
        Localized.SetPlaceholder(_listSearch, "web.collections.templateGallery.searchPlaceholder");
        _listSearch.TextChanged += async (_, _) => await SearchSyncedListsAsync();
        _listSearchPanel.Spacing = 12;
        _listSearch.Height = 42; _listSearch.MinHeight = 0; _listSearch.FontSize = 14; _listSearch.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent); _listSearch.BorderThickness = new(0); _listSearch.Padding = new(0, 8, 0, 8);
        var searchLine = new Grid { ColumnSpacing = 8 }; searchLine.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); searchLine.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        var searchIcon = WebUiIcon.Create("search", 16, CurrentBrush("SecondaryTextBrush")); searchIcon.VerticalAlignment = VerticalAlignment.Center; searchLine.Children.Add(searchIcon); Grid.SetColumn(_listSearch, 1); searchLine.Children.Add(_listSearch);
        _listSearchPanel.Children.Add(new Border { Child = searchLine, Height = 44, Padding = new(12, 0, 12, 0), CornerRadius = new(12), Background = CurrentBrush("AppBackgroundBrush"), BorderBrush = CurrentBrush("BorderBrush"), BorderThickness = new(1) });
        _searchOffNote.Foreground = CurrentBrush("SecondaryTextBrush"); _searchOffNote.Visibility = _listSearch.IsEnabled ? Visibility.Collapsed : Visibility.Visible;
        _listSearchPanel.Children.Add(_searchOffNote);
        _listSearchPanel.Children.Add(_syncedThemes);
        _syncedChoiceFrame.Child = new ScrollViewer { Content = _syncedChoices, MaxHeight = 420, HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        _syncedBody.Children.Add(_listSearchPanel); _syncedBody.Children.Add(_syncedChoiceFrame);
        _syncedLink.Style = (Style)Application.Current.Resources["DarkTextBoxStyle"];
        _syncedLink.TextChanged += (_, _) =>
        {
            ViewModel.SourceUrl = _syncedLink.Text;
            var pickedLink = _syncedPick?.Mdblist?.Url ?? _syncedPick?.TmdbList?.Url;
            // WinUI can deliver TextChanged after the pick handler has ended.
            // A link filled by that pick still belongs to the same selection.
            if (_syncedSource != "tmdb" && !_pickingTemplate && !string.Equals(_syncedLink.Text, pickedLink, StringComparison.Ordinal))
            {
                if (_syncedPick != null)
                {
                    _syncedPick = null;
                    RefreshSyncedLibraries();
                }
                ApplySyncedPickFields("", "", null, "");
            }
            if (_syncedSource == "mdblist" && !_pickingTemplate)
            {
                if (!string.Equals(_syncedLink.Text, _previousSyncedMdbListLink, StringComparison.Ordinal))
                {
                    _syncedMdbListOrder = MDBListOrder.AfterLinkChange(_previousSyncedMdbListLink, _syncedLink.Text, _syncedMdbListOrder);
                    _previousSyncedMdbListLink = _syncedLink.Text;
                }
                UpdateNewMdbListOrderUi();
                UpdateDirtyDock();
            }
        };
        _syncedLink.MinHeight = 0; _syncedLink.Height = 44; _syncedLink.FontSize = 14;
        _syncedLinkField = Field(null, "Or paste any MDBList link", _syncedLink); _syncedBody.Children.Add(_syncedLinkField);
        BuildMdblistAccountUi();
        _syncedMdbListOrderField = BuildMdbListOrderField(
            "synced-new-mdblist-order-" + GetHashCode(),
            _syncedMdbListOrder,
            order => { if (_updatingNewMdbListOrder) return; _syncedMdbListOrder = order; UpdateDirtyDock(); },
            out _syncedMdbListRank,
            out _syncedMdbListCustom,
            "CollectionMdbListOrder");
        _syncedMdbListOrderField.Visibility = Visibility.Collapsed;
        _syncedBody.Children.Add(_syncedMdbListOrderField);
        foreach (var (key, label) in new[] { ("trending", "Trending"), ("popular", "Popular"), ("top_rated", "Top rated"), ("now_playing", "Now playing"), ("upcoming", "Upcoming"), ("airing_today", "Airing today"), ("on_the_air", "On the air") })
            _chartPreset.Items.Add(new ComboBoxItem { Content = label, Tag = key });
        _chartWindow.Items.Add(new ComboBoxItem { Content = "Today", Tag = "day" }); _chartWindow.Items.Add(new ComboBoxItem { Content = "This week", Tag = "week" }); _chartWindow.SelectedIndex = 0;
        _chartPreset.SelectionChanged += (_, _) => NormalizeChart();
        _chartMedia.SelectionChanged += (_, _) => { if (_normalizingChart) return; BuildSyncedLibraries(newPick: true); ApplySyncedChartFields(); RebuildSyncedChart(); UpdateDirtyDock(); };
        _chartWindow.SelectionChanged += (_, _) => { ApplySyncedChartFields(); RebuildSyncedChart(); UpdateDirtyDock(); };
        ConfigureSyncedChart();
        _syncedBody.Children.Add(_syncedChart);
        _syncedMatchButton.Flyout = new Flyout { Content = new ScrollViewer { Content = _syncedLibraryChoices, MaxHeight = 320, MinWidth = 200, HorizontalScrollMode = ScrollMode.Disabled } };
        _syncedBody.Children.Add(SyncedDivider(new StackPanel { Spacing = 8, Children = { _syncedMatchButton } }));
        RefreshSyncedLibraries();
        Detach(ImportedDefaultSortCombo); Detach(_syncedDirection);
        _titleLimit.Text = ViewModel.MaxItemsText ?? "";
        _titleLimit.LostFocus += (_, _) => CommitSyncedLimit();
        _titleLimit.KeyDown += (_, args) => { if (args.Key == Windows.System.VirtualKey.Enter) { args.Handled = true; CommitSyncedLimit(); } };
        _syncedBody.Children.Add(BuildSyncedOrder());
        foreach (var (value, label, key) in new[] { ("", "Manual only", "scheduleManualOnly"), ("daily", "Daily", "scheduleDaily"), ("weekly", "Weekly", "scheduleWeekly"), ("monthly", "Monthly", "scheduleMonthly") })
            _newSchedule.Items.Add(CollectionText.KeyedItem(_newSchedule, new ComboBoxItem { Tag = value, Content = label }, "web.collections.fields." + key));
        _newSchedule.SelectedIndex = 0; ViewModel.SyncSchedule = "";
        _newSchedule.SelectionChanged += (_, _) => { if (!CollectionText.Relabeling) ViewModel.SyncSchedule = (_newSchedule.SelectedItem as ComboBoxItem)?.Tag?.ToString(); };
        _newSchedule.MinHeight = 0; _newSchedule.Height = 36; _newSchedule.FontSize = 14; _newSchedule.Width = 280; _newSchedule.HorizontalAlignment = HorizontalAlignment.Left;
        AutomationProperties.SetName(_newSchedule, "Sync schedule"); Localized.SetName(_newSchedule, "web.collections.copy.fieldSchedule");
        _syncedBody.Children.Add(SyncedDivider(Field("web.collections.syncedList.syncHeading", "Sync", _newSchedule)));
        _syncedError.Foreground = CurrentBrush("ErrorBrush"); _syncedBody.Children.Add(_syncedError);
        _syncedImports = new(App.Services.GetRequiredService<CollectionsApi>(), App.Services.GetRequiredService<CatalogApi>(), requestClient: client);
        RenderSyncedSource(); UpdateCurrentEditor();
        _ = LoadOwnListsAsync();
        await LoadSyncedPicksAsync();
    }
    private void RefreshSyncedLibraries() => BuildSyncedLibraries(newPick: false);

    private void BuildSyncedLibraries(bool newPick)
    {
        _syncedLibraryChoices.Children.Clear();
        var allLibraries = new Button { Content = CollectionText.Get("web.collections.copy.allMyLibraries", "All my libraries"), IsEnabled = ViewModel.SelectedLibraryIds.Count > 0, Style = (Style)Application.Current.Resources["GhostButtonStyle"], HorizontalAlignment = HorizontalAlignment.Stretch };
        allLibraries.Click += (_, _) => { ViewModel.SelectedLibraryIds.Clear(); RefreshSyncedLibraries(); };
        _syncedLibraryChoices.Children.Add(allLibraries);
        void Changed()
        {
            allLibraries.IsEnabled = ViewModel.SelectedLibraryIds.Count > 0;
            UpdateSyncedMatchLabel();
        }
        LibrarySelection.AddUnavailable(_syncedLibraryChoices, ViewModel.SelectedLibraryIds, ViewModel.AvailableLibraries, Changed);
        var media = _newSynced && _syncedSource == "tmdb" ? (_chartMedia.SelectedItem as ComboBoxItem)?.Tag?.ToString() : _syncedPick?.MediaKind;
        foreach (var library in ViewModel.AvailableLibraries)
        {
            var eligible = CollectionImportPolicy.FitsLibrary(media, library.Type);
            // Only an explicit new source can drop a known mismatch. A late
            // library read must leave an existing choice available to untick.
            if (newPick && !eligible) ViewModel.SelectedLibraryIds.Remove(library.Id);
            var selected = ViewModel.SelectedLibraryIds.Contains(library.Id);
            if (!eligible && !selected) continue;
            var box = new CheckBox { Content = library.Name, IsChecked = selected };
            box.Checked += (_, _) => { if (!ViewModel.SelectedLibraryIds.Contains(library.Id)) ViewModel.SelectedLibraryIds.Add(library.Id); Changed(); };
            box.Unchecked += (_, _) =>
            {
                ViewModel.SelectedLibraryIds.Remove(library.Id);
                if (!eligible) _syncedLibraryChoices.Children.Remove(box);
                Changed();
            };
            _syncedLibraryChoices.Children.Add(box);
        }
        Changed();
    }
    private async Task LoadSyncedPicksAsync()
    {
        if (_syncedImports == null || _sourceChoiceLoading) return;
        var generation = ++_syncedLoadGeneration; var client = App.Services.GetRequiredService<SiloApiClient>(); var context = client.CaptureContext();
        _sourceChoiceLoading = true; _syncedError.Text = ""; RenderSyncedSource();
        try
        {
            await _syncedImports.LoadTemplateFlowAsync();
            if (!_editorActive || generation != _syncedLoadGeneration || !client.IsCurrentContext(context)) return;
            _syncedError.Text = _syncedImports.TemplateErrorMessage ?? "";
        }
        finally
        {
            if (generation == _syncedLoadGeneration) { _sourceChoiceLoading = false; if (_editorActive && client.IsCurrentContext(context)) RenderSyncedSource(); }
        }
    }
    private void RenderSyncedSource(bool newPick = false)
    {
        _syncedChoices.Children.Clear(); _syncedChart.Visibility = _syncedSource == "tmdb" ? Visibility.Visible : Visibility.Collapsed;
        _listSearchPanel.Visibility = _syncedSource == "mdblist" ? Visibility.Visible : Visibility.Collapsed;
        BuildSyncedThemes();
        UpdateMdblistViewControls();
        UpdateNewMdbListOrderUi();
        BuildSyncedLibraries(newPick);
        if (_syncedLinkField != null) _syncedLinkField.Visibility = _syncedSource == "tmdb" ? Visibility.Collapsed : Visibility.Visible;
        _syncedLink.PlaceholderText = _syncedSource == "mdblist" ? "https://mdblist.com/lists/…" : CollectionText.Get("web.collections.copy.pasteTmdbListLink", "Paste a public TMDB list link or list ID");
        if (_syncedLinkField?.Children.FirstOrDefault() is TextBlock linkLabel)
            linkLabel.Text = _syncedSource == "mdblist" ? CollectionText.Get("web.collections.copy.pasteMdblistLink", "Or paste any MDBList link") : CollectionText.Get("web.collections.copy.tmdbListLink", "Public TMDB list link or list ID");
        AutomationProperties.SetName(_syncedLink, _syncedSource == "mdblist" ? CollectionText.Get("web.collections.copy.mdblistLink", "MDBList link") : CollectionText.Get("web.collections.copy.tmdbListLink", "TMDB list link"));
        if (_syncedCheckFailed) _syncedError.Text = SyncedCheckFailedText();
        // Your lists need no templates: they show while popular picks still load.
        if (!MdblistBrowsing) { _syncedChoiceFrame.Visibility = Visibility.Visible; RenderOwnLists(); return; }
        if (_sourceChoiceLoading) { _syncedChoices.Children.Add(new SkeletonText { Width = 160, Height = 20, HorizontalAlignment = HorizontalAlignment.Left }); return; }
        if (_syncedImports?.TemplateErrorMessage != null && _syncedImports.TemplateGroups.Count == 0)
        {
            var retry = new Button { Content = "Retry lists", HorizontalAlignment = HorizontalAlignment.Left }; retry.Click += async (_, _) => await LoadSyncedPicksAsync(); _syncedChoices.Children.Add(retry); return;
        }
        var picks = (_syncedImports?.TemplateGroups.Where(group => _syncedSource != "mdblist" || _syncedTheme == "all" || group.Category == _syncedTheme).SelectMany(group => group.Templates).Where(pick => pick.Source == _syncedSource && !string.IsNullOrWhiteSpace(pick.Mdblist?.Url ?? pick.TmdbList?.Url ?? (pick.Source == "tmdb" ? pick.Id : null)) && (_syncedSource != "mdblist" || string.IsNullOrWhiteSpace(_listSearch.Text) || (pick.Title + " " + pick.Description + " " + string.Join(" ", pick.Tags)).Contains(_listSearch.Text.Trim(), StringComparison.OrdinalIgnoreCase))) ?? []).ToArray();
        if (_syncedSource != "mdblist") picks = [];
        _syncedChoiceFrame.Visibility = _syncedSource == "mdblist" ? Visibility.Visible : Visibility.Collapsed;
        if (picks.Length > 0) _syncedChoices.Children.Add(SyncedGroupHeading(CollectionText.Get("web.collections.copy.popularPicks", "Popular picks"), CollectionText.Get("web.collections.copy.popularPicksHelp", "Ready-made lists that work well here")));
        foreach (var pick in picks)
        {
            var row = CollectionPickRow.Create(pick, ReferenceEquals(pick, _syncedPick), "personal-list-" + GetHashCode());
            row.Checked += (_, _) =>
            {
                _syncedPick = pick;
                _pickingTemplate = true;
                ApplySyncedTemplateFields(pick);
                if (pick.Source == "tmdb" && pick.Tmdb != null)
                {
                    _chartPreset.SelectedItem = _chartPreset.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, pick.Tmdb.Preset));
                    _chartMedia.SelectedItem = _chartMedia.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, pick.Tmdb.MediaType));
                    _chartWindow.SelectedIndex = pick.Tmdb.TimeWindow == "week" ? 1 : 0;
                }
                else
                {
                    var pickedUrl = pick.Mdblist?.Url ?? pick.TmdbList?.Url ?? "";
                    if (pick.Source == "mdblist") ApplyPickedMdbListLink(pickedUrl);
                    _syncedLink.Text = pickedUrl;
                }
                _syncedPick = pick; _pickingTemplate = false; UpdateNewMdbListOrderUi(); BuildSyncedLibraries(newPick: true); UpdateCurrentEditor();
            };
            _syncedChoices.Children.Add(row);
        }
        if (_syncedSource == "mdblist" && _syncedImports != null && !string.IsNullOrWhiteSpace(_listSearch.Text))
        {
            // The catalog's MDBList help ("Public lists by other people") means something else; this help stays English.
            _syncedChoices.Children.Add(SyncedGroupHeading(CollectionText.Get("web.collections.copy.fromMdblist", "From MDBList"), "Public lists matching your search"));
            foreach (var list in _syncedImports.MdblistResults)
            {
                var url = (list.Url ?? $"https://mdblist.com/lists/{list.UserName}/{list.Slug}").TrimEnd('/');
                if (!url.EndsWith("/json", StringComparison.OrdinalIgnoreCase)) url += "/json";
                var row = new RadioButton { GroupName = "personal-list-" + GetHashCode(), Content = new StackPanel { Spacing = 2, Children = { new TextBlock { Text = list.Name, FontSize = 14.5, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, TextReadingOrder = TextReadingOrder.DetectFromContent }, new TextBlock { Text = CollectionText.Get("web.collections.templateGallery.byUser", $"by {list.UserName}", ("user", list.UserName)) + " · " + CollectionText.Titles(list.Items), FontSize = 12.5, Foreground = CurrentBrush("SecondaryTextBrush") } } } };
                row.Checked += (_, _) => { _pickingTemplate = true; ApplyPickedMdbListLink(url); _syncedLink.Text = url; _syncedPick = new() { Source = "mdblist", MediaKind = list.Mediatype == "show" ? "tv" : list.Mediatype, Mdblist = new() { Url = url } }; ApplySyncedPickFields(list.Name, list.Description, null, ""); _pickingTemplate = false; UpdateNewMdbListOrderUi(); BuildSyncedLibraries(newPick: true); UpdateCurrentEditor(); };
                _syncedChoices.Children.Add(row);
            }
        }
        if (_syncedChoices.Children.Count == 0 && _syncedSource == "mdblist") _syncedChoices.Children.Add(new TextBlock { Text = CollectionText.Get("web.collections.templateGallery.noPicks", "No popular picks here. Search MDBList or paste a link."), FontSize = 13, Margin = new(14, 12, 14, 12), TextWrapping = TextWrapping.Wrap, Foreground = CurrentBrush("SecondaryTextBrush") });
    }
    private void NormalizeChart()
    {
        var preset = (_chartPreset.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        var previous = (_chartMedia.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        var allowed = preset switch { "trending" => new[] { "movie", "tv", "all" }, "airing_today" or "on_the_air" => ["tv"], "now_playing" or "upcoming" => ["movie"], _ => ["movie", "tv"] };
        _normalizingChart = true;
        try
        {
            _chartMedia.Items.Clear();
            foreach (var value in allowed) _chartMedia.Items.Add(new ComboBoxItem { Tag = value, Content = value switch { "movie" => "Movies", "tv" => "TV shows", _ => "Both" } });
            _chartMedia.SelectedItem = _chartMedia.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, previous)) ?? _chartMedia.Items.OfType<ComboBoxItem>().First(item => Equals(item.Tag, previous == null && preset == "trending" ? "all" : allowed[0]));
        }
        finally { _normalizingChart = false; }
        BuildSyncedLibraries(newPick: true); ApplySyncedChartFields(); RebuildSyncedChart(); UpdateDirtyDock();
    }
    private static string? SyncedNamedSchedule(string? cron)
    {
        if (cron is "daily" or "weekly" or "monthly") return cron;
        var fields = cron?.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return fields?.Length == 5 ? fields[2] == "1" && fields[3] == "*" ? "monthly" : fields[2] == "*" && fields[3] == "*" && fields[4] != "*" ? "weekly" : "daily" : null;
    }
    private async Task SearchSyncedListsAsync()
    {
        _listSearchDebounce?.Cancel();
        _listSearchDebounce?.Dispose();
        var debounce = _listSearchDebounce = new CancellationTokenSource();
        var query = _listSearch.Text.Trim();
        RenderSyncedSource();
        // Typing in Your lists only filters them; MDBList is searched while browsing with search on.
        if (query.Length == 0 || !MdblistBrowsing || _creationCapabilities?.MdblistSearch != true || _syncedImports == null) return;
        var client = App.Services.GetRequiredService<SiloApiClient>(); var context = client.CaptureContext();
        try
        {
            await Task.Delay(300, debounce.Token);
            await _syncedImports.SearchMDBListAsync(query);
            if (debounce.IsCancellationRequested || !_editorActive || !client.IsCurrentContext(context) || !MdblistBrowsing) return;
            _syncedError.Text = _syncedImports.TemplateErrorMessage ?? "";
            RenderSyncedSource();
        }
        catch (OperationCanceledException) { }
    }
    private async Task SaveSyncedCreationAsync()
    {
        if (ViewModel.IsSaving || _syncedImports == null) return;
        CommitSyncedLimit();
        var client = App.Services.GetRequiredService<SiloApiClient>();
        var identity = client.CaptureIdentityContext();
        bool StillOwned() => _editorActive && client.IsCurrentIdentityContext(identity);
        if (_creationCapabilities?.ImportSources?.Contains(_syncedSource) != true) { _syncedError.Text = CollectionText.Get("web.collections.copy.syncedOff", "Synced lists are off on this server."); return; }
        var pick = _syncedSource == "tmdb" ? new CollectionTemplate { Source = "tmdb", Tmdb = new() { Preset = (_chartPreset.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "", MediaType = (_chartMedia.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "", TimeWindow = (_chartPreset.SelectedItem as ComboBoxItem)?.Tag?.ToString() == "trending" ? (_chartWindow.SelectedItem as ComboBoxItem)?.Tag?.ToString() : null } } : _syncedPick ?? new CollectionTemplate { Source = _syncedSource };
        if (pick.Source == "tmdb" && string.IsNullOrEmpty(pick.Tmdb?.Preset)) { _syncedError.Text = CollectionText.Get("web.collections.copy.pickAChart", "Pick a chart first."); return; }
        if (!string.IsNullOrWhiteSpace(ViewModel.MaxItemsText) && (!int.TryParse(ViewModel.MaxItemsText, out var limit) || limit < 1)) { _syncedError.Text = "Title limit must be a positive whole number."; return; }
        var poster = ViewModel.PosterFileBytes; var fileName = ViewModel.PosterFileName; var contentType = ViewModel.PosterContentType; var visible = ViewModel.IncludeInServerCollections;
        ViewModel.IsSaving = true;
        try
        {
            var draft = new TemplateImportDraft
            {
                Template = pick, Title = ViewModel.Name, Description = ViewModel.Description, MaxItems = int.TryParse(ViewModel.MaxItemsText, out var max) ? max : null,
                LibraryIds = ViewModel.SelectedLibraryIds.ToList(), IsShared = ViewModel.IsShared, MDBListUrl = _syncedLink.Text, MdbListOrder = _syncedMdbListOrder, TMDBListUrl = _syncedLink.Text,
                SyncSchedule = ViewModel.SyncSchedule, PosterUrl = poster is { Length: > 0 } || ViewModel.RemovePosterOnSave ? null : !string.IsNullOrWhiteSpace(ViewModel.PosterSourceUrl) ? ViewModel.PosterSourceUrl : _syncedPickedPosterUrl, DisplayQueryDefinition = ViewModel.CaptureDisplayQuery()
            };
            if (_creationCapabilities?.CollectionDefaultSort == true)
                draft.SortConfig = ViewModel.CaptureSortConfig();
            var created = await _syncedImports.ImportTemplateAsync(draft, ViewModel.EditorLifetime);
            if (!StillOwned()) return;
            if (created == null) { _syncedError.Text = _syncedImports.TemplateErrorMessage ?? "Couldn't create the list."; return; }
            // The import is durable: retain its ID before artwork or preference
            // requests. Their failure must never repeat the creation POST.
            _newSynced = false; _syncedCreatePanel.Visibility = Visibility.Collapsed;
            Detach(ImportedDefaultSortCombo);
            Body(ImportedSourceSection).Children.Add(Field("web.collections.copy.fieldOrder", "Order", ImportedDefaultSortCombo));
            ViewModel.CollectionId = created.Id; ViewModel.IsEditing = true; ViewModel.CollectionType = created.CollectionType;
            _editingCollectionId = created.Id;
            await LoadCreatedAsync();
            if (!StillOwned() || _retrySyncedLoad != null) return;
            if (visible || poster is { Length: > 0 }) { ViewModel.IsSaving = false; await ViewModel.SaveCommand.ExecuteAsync(null); }

            async Task LoadCreatedAsync()
            {
                if (!StillOwned()) return;
                // A reconnect retires both in-flight reads and the collection's ETag, not the
                // import. Refresh the editor once, never the POST, before applying local edits.
                var context = client.CaptureContext();
                await LoadEditorAsync(created.Id);
                if (!StillOwned()) return;
                if (!client.IsCurrentContext(context))
                {
                    context = client.CaptureContext();
                    await LoadEditorAsync(created.Id);
                    if (!StillOwned()) return;
                }

                ViewModel.IncludeInServerCollections = visible;
                if (poster is { Length: > 0 } && fileName != null) ViewModel.SetPosterFile(fileName, poster, contentType);
                if (!client.IsCurrentContext(context) || ViewModel.IsLoadUnavailable || ViewModel.IsNotFound || ViewModel.LoadedCollection?.Id != created.Id)
                {
                    // Retry must restore the edits after the server baseline is captured, too.
                    _retrySyncedLoad = LoadCreatedAsync;
                    ViewModel.IsLoadUnavailable = !ViewModel.IsNotFound;
                    ViewModel.ErrorMessage ??= "The list was created, but couldn't be loaded. Retry to finish editing it.";
                    if (visible) _draftBaseline?.Remove("visible");
                    if (poster is { Length: > 0 }) _draftBaseline?.Remove("poster_file");
                    return;
                }
                _retrySyncedLoad = null;
            }
        }
        finally { ViewModel.IsSaving = false; UpdateCurrentEditor(); }
    }

    private void ApplyPickedMdbListLink(string url)
    {
        _syncedMdbListOrder = MDBListOrder.AfterLinkChange(_previousSyncedMdbListLink, url, _syncedMdbListOrder);
        _previousSyncedMdbListLink = url;
    }

    private void UpdateNewMdbListOrderUi()
    {
        if (_syncedMdbListOrderField == null || _syncedMdbListRank == null || _syncedMdbListCustom == null) return;
        var hasMdbList = _syncedSource == "mdblist" && (_syncedPick?.Source == "mdblist" || CollectionImportPolicy.IsMDBListUrl(_syncedLink.Text));
        _syncedMdbListOrderField.Visibility = hasMdbList ? Visibility.Visible : Visibility.Collapsed;
        _updatingNewMdbListOrder = true;
        try
        {
            _syncedMdbListRank.IsChecked = _syncedMdbListOrder == MDBListFeedOrder.Rank;
            _syncedMdbListCustom.IsChecked = _syncedMdbListOrder == MDBListFeedOrder.Custom;
        }
        finally { _updatingNewMdbListOrder = false; }
    }
}
