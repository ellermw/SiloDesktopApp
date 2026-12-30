using System.Collections.Specialized;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Models.HistoryImport;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Models.Plugins;
using SiloPlayer.Core.Models.Sessions;
using SiloPlayer.Core.Models.Settings;
using SiloPlayer.Core.Models.WatchProviders;
using SiloPlayer.Core.Services;
using SiloPlayer.Controls;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views.Dialogs;
using Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;
using SiloPlayer.Core.Localization;

namespace SiloPlayer.Views;

public sealed partial class SettingsPage : Page
{
    public sealed record SettingsNavigationEntry(string Group, string Section, string Label, string SearchText = "");
    public IReadOnlyList<SettingsNavigationEntry> SidebarEntries { get; private set; } = [];
    public event Action? SidebarEntriesChanged;
    public event Action<string>? SettingsSectionChanged;
    public string? ActiveSettingsSection { get; private set; }
    private bool _shellSidebarHosted;
    private double SettingsViewportWidth => ActualWidth > 0
        ? WebUiViewport.Width(this, ActualWidth)
        : Frame is { } frame ? WebUiViewport.Width(frame, frame.ActualWidth) : 0;
    public void SelectSettingsSection(string section)
    {
        if (ResolveSettingsTabButton(section) is { } button) ShowSettingsDetail(button);
    }
    public void SetShellSidebarHosted(bool hosted)
    {
        _shellSidebarHosted = hosted;
        // Frame navigation may run before this page acquires a XamlRoot or a
        // measured width. The shell already established the desktop breakpoint.
        if (hosted && ActiveSettingsSection is null) ShowSettingsDetail(PlaybackTab);
        SettingsNavigationScroller.Visibility = hosted || SettingsViewportWidth < 1024 ? Visibility.Collapsed : Visibility.Visible;
        SettingsLayoutGrid.ColumnDefinitions[0].Width = hosted || SettingsViewportWidth < 1024 ? new GridLength(0) : new GridLength(240);
        Grid.SetColumn(SettingsContentPanel, hosted || SettingsViewportWidth < 1024 ? 0 : 1);
        Grid.SetColumnSpan(SettingsContentPanel, hosted || SettingsViewportWidth < 1024 ? 2 : 1);
        ReflowSettingsShell();
    }

    public SettingsViewModel ViewModel { get; }
    private readonly CardOverlayService _cardOverlayService;
    private readonly UICustomizationService _uiCustomizationService;
    private readonly List<PrimaryMenuItem> _interfaceMenuDraft = [];
    private bool _interfaceMenuDirty;
    private bool _suppressInterfaceEvents;
    private int _interfaceLoadGeneration;
    private CardOverlayPrefs? _cardOverlayDraft;
    private string _cardOverlayPreviewVariant = "movie";
    private CancellationTokenSource? _overlaySaveCts;
    private Task _overlaySaveTask = Task.CompletedTask;
    private bool _rememberLibraryPagesLoaded;
    private bool _pageInitialized;
    private bool _selectingInitialSettingsSection;
    private CancellationTokenSource? _playbackSectionRefresh;
    private CancellationTokenSource? _watchProviderRead;
    private long _settingsVisit;
    private readonly SemaphoreSlim _playbackSectionRefreshGate = new(1, 1);
    private bool _suppressRequestSetting;
    private int _requestSettingGeneration;
    private ApiRequestContext _requestSettingContext;
    private int _profilesLoadGeneration;
    private DispatcherTimer? _householdSessionsTimer;
    private AuthService? _householdSessionsAuth;
    private SiloApiClient? _householdSessionsClient;
    private HouseholdSessionOwner? _householdSessionsOwner;
    private CancellationTokenSource? _householdSessionsLifetime;
    private CancellationTokenSource? _householdSessionsRead;
    private HouseholdStreamsView? _householdStreams;
    private DateTime _loadedAtUtc;
    private bool _showingSettingsOverview;
    private bool _canManageProfiles;
    private bool _requestsAvailable;
    private ApiIdentityContext? _requestAvailabilityOwner;
    private readonly List<SettingsOverviewCard> _settingsOverviewCards = [];
    // Start suppressed — handlers that fire during XAML parse (before all sibling
    // x:Name fields are assigned) would otherwise null-ref on their forward references
    // and surface as a cryptic "Failed to assign to RangeBase.Value" XamlParseException.
    // Set back to false after the page finishes loading.
    private bool _suppressEvents = true;

    // Option labels are read when a list is built, so a rebuilt list uses the current
    // interface language. Tags and hex values are the stored values and never change.
    private static readonly SiloPlayer.Converters.UrlToImageSourceConverter AvatarImages = new();
    private static (string Tag, string Label)[] AudioLanguageOptions(int revision)
    {
        var rows = new List<(string, string)> { ("", L("web.settings.library.profileDefault", "Profile default")) };
        if (revision < PlaybackAudioLanguage.OriginalByDefaultRevision)
            rows.Add(("none", PlaybackAudioLanguage.UnsetLabel(revision)));
        rows.Add((PlaybackAudioLanguage.Original, PlaybackAudioLanguage.OriginalLabel));
        rows.AddRange(MediaLanguageCatalog.All.Select(language => (language.Code, language.Label)));
        return rows.ToArray();
    }

    // Language options for subtitles (includes "None")
    private static (string Tag, string Label)[] SubtitleLanguageOptions =>
        [("", L("web.settings.library.profileDefault", "Profile default")), ("none", L("settingsManifest.playback.subtitle_language.unsetLabel", "None")),
         .. MediaLanguageCatalog.All.Select(language => (language.Code, language.Label))];

    private static (string Tag, string Label)[] SubtitleModeOptions =>
    [
        ("", L("web.settings.library.profileDefault", "Profile default")),
        ("auto", L("settingsManifest.playback.subtitle_mode.option.auto", "Auto")),
        ("always", L("settingsManifest.playback.subtitle_mode.option.always", "Always")),
        ("off", L("settingsManifest.playback.subtitle_mode.option.off", "Off")),
    ];

    private static (string Tag, string Label)[] ForcedSubtitleOptions =>
    [
        ("", L("web.settings.library.profileDefault", "Profile default")),
        ("on", L("web.settings.library.on", "On")),
        ("off", L("web.settings.library.off", "Off")),
    ];

    // Subtitle font color options
    private static (string Hex, string Label)[] SubtitleColorOptions =>
    [
        ("#ffffff", L("web.settings.subtitleOptions.fontColor.white", "White")),
        ("#facc15", L("web.settings.subtitleOptions.fontColor.yellow", "Yellow")),
        ("#22c55e", L("web.settings.subtitleOptions.fontColor.green", "Green")),
        ("#06b6d4", L("web.settings.subtitleOptions.fontColor.cyan", "Cyan")),
        ("#d946ef", L("web.settings.subtitleOptions.fontColor.magenta", "Magenta")),
        ("#ef4444", L("web.settings.subtitleOptions.fontColor.red", "Red")),
        ("#3b82f6", L("web.settings.subtitleOptions.fontColor.blue", "Blue")),
        ("#9ca3af", L("web.settings.subtitleOptions.fontColor.gray", "Gray")),
        ("#000000", L("web.settings.subtitleOptions.fontColor.black", "Black")),
    ];

    private static (string Hex, string Label)[] SubtitleBackgroundColorOptions =>
    [
        ("#000000", L("web.settings.subtitleOptions.backgroundColor.black", "Black")),
        ("#374151", L("web.settings.subtitleOptions.backgroundColor.darkGray", "Dark Gray")),
        ("#1e3a5f", L("web.settings.subtitleOptions.backgroundColor.navy", "Navy")),
        ("#7f1d1d", L("web.settings.subtitleOptions.backgroundColor.darkRed", "Dark Red")),
        ("#14532d", L("web.settings.subtitleOptions.backgroundColor.darkGreen", "Dark Green")),
    ];

    public SettingsPage()
    {
        ViewModel = App.Services.GetRequiredService<SettingsViewModel>();
        _cardOverlayService = App.Services.GetRequiredService<CardOverlayService>();
        _uiCustomizationService = App.Services.GetRequiredService<UICustomizationService>();
        this.InitializeComponent();
        OverlayPreviewWatch.Resized += UpdateCardOverlayPreview;
        ((Grid)NavigationPreviewPoster.Child).SizeChanged += (_, _) => UpdateCardOverlayPreview();
        InitializeWebhookOwnership();
        InitializeSettingsPresentation();
        InitializeAppLanguageSettings();
        InitializeSettingsLocalization();
        Loaded += (_, _) => InitializeAppUpdateSettings();
        Unloaded += (_, _) => ReleaseAppUpdateSettings();
        InitializeAppUpdateSettings();
        PersonalizeTasteIcon.Child = WebUiIcon.Create("sparkles", 24, (Brush)Application.Current.Resources["AccentTextBrush"]);
        PersonalizeTourIcon.Child = WebUiIcon.Create("map", 24, (Brush)Application.Current.Resources["AccentTextBrush"]);
        PersonalizeFavoritesRow.Children.RemoveAt(0);
        PersonalizeFavoritesRow.Children.Insert(0, WebUiIcon.Create("heart", 16, (Brush)Application.Current.Resources["SecondaryTextBrush"]));
        PersonalizePickerButton.Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4,
            Children = { new TextBlock { Text = "Open the picker", FontSize = 14, FontWeight = FontWeights.Medium, Foreground = (Brush)Application.Current.Resources["AccentForegroundBrush"] }.Keyed("web.settings.personalize.openPicker"), WebUiIcon.Create("arrow-right", 16, (Brush)Application.Current.Resources["AccentForegroundBrush"]) } };
        InitializeAccountPassword();
        InitializeAccountSignIn();
        SettingsAllSettingsButton.Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children =
            { WebUiIcon.Create("back", 16, (Brush)Application.Current.Resources["SecondaryTextBrush"]), new TextBlock { Text = "All settings", FontSize = 14, Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"] }.Keyed("web.settings.layout.allSettings") } };
        AutomationProperties.SetName(SettingsAllSettingsButton, "All settings"); SettingsAllSettingsButton.KeyedName("web.settings.layout.allSettings");
        NavigationCacheMode = NavigationCacheMode.Required;
        PopulateProfileLanguageChoices();

        ViewModel.LibraryCards.CollectionChanged += LibraryCards_CollectionChanged;
        ViewModel.HomeSections.CollectionChanged += HomeSections_CollectionChanged;
        ViewModel.HomeOnNowRowsChanged += RebuildHomeSectionItems;
        ViewModel.ImportRuns.CollectionChanged += ImportRuns_CollectionChanged;
        ViewModel.PluginSettingsList.CollectionChanged += PluginSettings_CollectionChanged;
        ViewModel.WatchProviderCards.CollectionChanged += WatchProviderCards_CollectionChanged;
        ViewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SettingsViewModel.SelectedScope)) _homeSectionAddOwner = null;
            if (args.PropertyName is nameof(SettingsViewModel.IsLoading) or nameof(SettingsViewModel.ErrorMessage) or nameof(SettingsViewModel.StatusMessage))
                DispatcherQueue.TryEnqueue(SynchronizeSettingsStatusPresentation);
            if (args.PropertyName is nameof(SettingsViewModel.DisplayRun) or nameof(SettingsViewModel.SelectedRunId))
                RebuildRunSummaryCard();
            if (args.PropertyName == nameof(SettingsViewModel.SelectedRunId))
                RebuildImportRunCards();
            if (args.PropertyName is nameof(SettingsViewModel.CanStartImport) or nameof(SettingsViewModel.ImportCapability) or nameof(SettingsViewModel.EffectiveImportEmbyMode)
                or nameof(SettingsViewModel.ImportStartErrorShown) or nameof(SettingsViewModel.EmbyServerUrlInvalid) or nameof(SettingsViewModel.CanEmbyConnectLogin))
                DispatcherQueue.TryEnqueue(() => { if (IsLoaded) UpdateImportPanelVisibility(); });
            if (args.PropertyName == nameof(SettingsViewModel.QualityPreference))
                DispatcherQueue.TryEnqueue(SynchronizeQualityDescription);
            if (args.PropertyName is nameof(SettingsViewModel.SubtitleOffsetMs) or nameof(SettingsViewModel.SubtitlePreferencesLoaded)
                or nameof(SettingsViewModel.IsSavingSubtitlePreferences) or nameof(SettingsViewModel.HasSubtitleAppearanceDeviceOverride)
                or nameof(SettingsViewModel.SupportsProfileSubtitleTiming)) DispatcherQueue.TryEnqueue(SyncSubtitlePreferenceStatus);
            if (args.PropertyName == nameof(SettingsViewModel.VisibleLibraryCount))
                DispatcherQueue.TryEnqueue(() => App.MainWindowInstance?.UpdateLibraryNavItems());
            if (args.PropertyName == nameof(SettingsViewModel.NextUpPrompt))
                DispatcherQueue.TryEnqueue(() => { if (IsLoaded) BuildNextUpPromptChoices(); });
            if (args.PropertyName is nameof(SettingsViewModel.NextUpMode) or nameof(SettingsViewModel.NextUpPreferenceLoaded))
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!IsLoaded) return;
                    var suppressed = _suppressEvents; _suppressEvents = true;
                    try { SelectComboBoxByTag(NextUpModeComboBox, ViewModel.NextUpMode); }
                    finally { _suppressEvents = suppressed; }
                });
        };

        Loaded += (_, _) => ViewModel.SubtitleSettingsApi.LocalProfileSettingChanged += OnSubtitlePreferenceChanged;
        Unloaded += (_, _) =>
        {
            ViewModel.SubtitleSettingsApi.LocalProfileSettingChanged -= OnSubtitlePreferenceChanged;
            ViewModel.CloseNewEpisodesPreference();
            StopHouseholdSessionsPolling();
            DeactivateDevices();
            DeactivateSiloSync();
        };
        BuildSubtitleColorSwatches();
        InitializeNotInterested();
        SizeChanged += SettingsPage_SizeChanged;
        var searchShortcut = new Microsoft.UI.Xaml.Input.KeyboardAccelerator { Key = Windows.System.VirtualKey.K, Modifiers = Windows.System.VirtualKeyModifiers.Control };
        searchShortcut.Invoked += (_, args) => { if (App.MainWindowInstance?.FocusSettingsSidebarSearch() == true) { args.Handled = true; return; } ShowSettingsOverview(); SettingsSearchBox.Focus(FocusState.Keyboard); SettingsSearchBox.SelectAll(); args.Handled = true; };
        KeyboardAccelerators.Add(searchShortcut);
        _initializingSiloCast = true;
        SiloCastToggle.IsOn = App.Services.GetRequiredService<SettingsService>().Load().SiloCastEnabled;
        _initializingSiloCast = false;
        BuildSettingsOverview();
        ShowSettingsOverview();
    }

    private void SettingsPage_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // SettingsLayout.tsx switches from the grouped 220 px rail to a horizontal
        // pill strip at Tailwind's `lg` breakpoint. Keep the native page on the same
        // responsive geometry instead of squeezing the desktop rail into narrow windows.
        var isCompact = WebUiViewport.Width(this, e.NewSize.Width) < 1024;
        var isPhoneWidth = e.NewSize.Width < 640;
        foreach (var choices in new[] { DateFormatButtons, TimeFormatButtons, TextSizeButtons, TextWeightButtons, ContrastButtons })
            choices.Orientation = e.NewSize.Width < 760 ? Orientation.Vertical : Orientation.Horizontal;

        SettingsPageShell.Margin = isPhoneWidth
            ? new Thickness(16, 16, 16, 32)
            : isCompact
                ? new Thickness(24, 24, 24, 40)
                : new Thickness(e.NewSize.Width < 1280 ? 40 : 48, 24, e.NewSize.Width < 1280 ? 40 : 48, 48);

        SettingsHeaderGrid.ColumnDefinitions[0].Width = isPhoneWidth
            ? new GridLength(1, GridUnitType.Star)
            : new GridLength(1, GridUnitType.Star);
        SettingsHeaderGrid.ColumnDefinitions[1].Width = isPhoneWidth
            ? new GridLength(0)
            : GridLength.Auto;
        Grid.SetRow(SettingsSearchPanel, isPhoneWidth ? 1 : 0);
        Grid.SetColumn(SettingsSearchPanel, isPhoneWidth ? 0 : 1);
        SettingsSearchPanel.Width = isPhoneWidth ? double.NaN : 384;
        SettingsSearchPanel.HorizontalAlignment = isPhoneWidth
            ? HorizontalAlignment.Stretch
            : HorizontalAlignment.Right;

        SettingsLayoutGrid.ColumnDefinitions[0].Width = isCompact || _shellSidebarHosted
            ? new GridLength(0)
            : new GridLength(240);
        SettingsLayoutGrid.ColumnDefinitions[1].Width = new GridLength(1, GridUnitType.Star);

        Grid.SetRow(SettingsNavigationScroller, 0);
        Grid.SetColumn(SettingsNavigationScroller, 0);
        Grid.SetColumnSpan(SettingsNavigationScroller, 1);
        Grid.SetRow(SettingsContentPanel, 0);
        Grid.SetColumn(SettingsContentPanel, isCompact || _shellSidebarHosted ? 0 : 1);
        Grid.SetColumnSpan(SettingsContentPanel, isCompact || _shellSidebarHosted ? 2 : 1);

        SettingsNavigationScroller.Visibility = isCompact || _shellSidebarHosted ? Visibility.Collapsed : Visibility.Visible;
        SettingsAllSettingsButton.Visibility = isCompact && !_showingSettingsOverview
            ? Visibility.Visible
            : Visibility.Collapsed;

        SettingsNavigationScroller.VerticalScrollBarVisibility = isCompact
            ? ScrollBarVisibility.Disabled
            : ScrollBarVisibility.Auto;
        SettingsNavigationScroller.HorizontalScrollBarVisibility = isCompact
            ? ScrollBarVisibility.Auto
            : ScrollBarVisibility.Disabled;
        SettingsNavigationScroller.Padding = isCompact
            ? new Thickness(4)
            : new Thickness(0, 0, 12, 0);
        SettingsNavigationScroller.Background = isCompact
            ? (Brush)Application.Current.Resources["CardBackgroundBrush"]
            : new SolidColorBrush(Colors.Transparent);

        SettingsNavigationGroups.Orientation = Orientation.Vertical;
        SettingsNavigationGroups.Spacing = 20;
        SetSettingsNavigationGroupLayout(PlaybackNavGroup, false);
        SetSettingsNavigationGroupLayout(AppearanceNavGroup, false);
        SetSettingsNavigationGroupLayout(HomeDiscoveryNavGroup, false);
        SetSettingsNavigationGroupLayout(ConnectionsNavGroup, false);
        SetSettingsNavigationGroupLayout(AccountNavGroup, false);

        SettingsContentPanel.Padding = new Thickness(0);
        SettingsContentPanel.MaxWidth = DevicesPanel.Visibility == Visibility.Visible ? double.PositiveInfinity : 1120;
        SettingsContentPanel.HorizontalAlignment = HorizontalAlignment.Left;
        SettingsHeaderGrid.Visibility = isCompact && !_showingSettingsOverview ? Visibility.Collapsed : Visibility.Visible;
        ReflowSettingsRows(SettingsContentPanel, SettingsViewportWidth < 768);
        ReflowSettingsDirectory();
        ReflowSettingsShell();
    }

    private void ReflowSettingsShell()
    {
        SynchronizeSettingsStatusPresentation();
        var gutter = ActualWidth < 640 ? 16 : SettingsViewportWidth < 1024 ? 24 : ActualWidth < 1280 ? 40 : 48;
        SettingsPageShell.MaxWidth = _showingSettingsOverview ? 768 : 1520 - gutter * 2;
        if (SettingsHeaderGrid.Children.OfType<StackPanel>().FirstOrDefault() is { } heading && heading.Children.OfType<TextBlock>().FirstOrDefault() is { } headerTitle)
        {
            headerTitle.FontSize = _showingSettingsOverview ? SettingsViewportWidth < 640 ? 28 : 32 : Math.Clamp(SettingsViewportWidth * .04, 32, 48);
            headerTitle.LineHeight = headerTitle.FontSize * (_showingSettingsOverview ? 1.15 : .95);
            headerTitle.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
            heading.Spacing = 8;
        }
        SettingsHeaderSubtitle.FontSize = 14;
        SettingsHeaderSubtitle.LineHeight = 22.75;
        SettingsHeaderSubtitle.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        SettingsHeaderGrid.Margin = new Thickness(0, _showingSettingsOverview ? 8 : 40, 0, 0);
        SettingsSearchPanel.Width = double.NaN;
        SettingsSearchPanel.HorizontalAlignment = HorizontalAlignment.Stretch;
        SettingsCurrentProfileButton.MaxWidth = double.PositiveInfinity;
        SettingsCurrentProfileButton.HorizontalAlignment = HorizontalAlignment.Stretch;
        SettingsCurrentProfileButton.Width = double.NaN;
        SettingsCurrentProfileButton.MinHeight = 56;
        SettingsCurrentProfileButton.Background = new SolidColorBrush(((SolidColorBrush)Application.Current.Resources["SurfaceBrush"]).Color) { Opacity = .72 };
        SettingsCurrentProfileButton.BorderBrush = new SolidColorBrush(((SolidColorBrush)Application.Current.Resources["BorderBrush"]).Color) { Opacity = .62 };
        SettingsCurrentProfileButton.BorderThickness = new Thickness(1);
        var hostedDesktop = _shellSidebarHosted && SettingsViewportWidth >= 1024;
        var compactDetail = SettingsViewportWidth < 1024 && !_showingSettingsOverview;
        var plainDetail = hostedDesktop || compactDetail;
        SettingsHeaderGrid.Visibility = plainDetail ? Visibility.Collapsed : Visibility.Visible;
        SettingsBackButton.Visibility = plainDetail ? Visibility.Collapsed : Visibility.Visible;
        SettingsAllSettingsButton.Visibility = compactDetail ? Visibility.Visible : Visibility.Collapsed;
        SettingsLayoutGrid.Margin = new Thickness(0, hostedDesktop ? 0 : compactDetail ? 12 : 40, 0, 0);
        SettingsLayoutGrid.Background = plainDetail ? new SolidColorBrush(Colors.Transparent) : (Brush)Resources["SettingsPanelBrush"];
        SettingsLayoutGrid.BorderThickness = plainDetail ? new Thickness(0) : new Thickness(1);
        SettingsLayoutGrid.CornerRadius = plainDetail ? new CornerRadius(0) : new CornerRadius(27.2);
        SettingsPageShell.Width = double.NaN;
        SettingsPageShell.HorizontalAlignment = HorizontalAlignment.Stretch;
        SettingsContentPanel.Width = double.NaN;
        if (hostedDesktop)
        {
            var inset = SettingsViewportWidth < 1280 ? 40 : 48;
            var frameWidth = Math.Min(1560, Math.Max(0, ActualWidth - inset * 2));
            // ScrollViewer's stretch arrangement still centres a MaxWidth child
            // using its narrower desired width. Own the PageFrame width and
            // position explicitly so the reading column stays at its left edge.
            SettingsPageShell.Width = frameWidth;
            SettingsPageShell.HorizontalAlignment = HorizontalAlignment.Left;
            SettingsPageShell.Margin = new Thickness(inset + Math.Max(0, (ActualWidth - inset * 2 - frameWidth) / 2), 64, inset, 48);
            SettingsPageShell.MaxWidth = 1560;
            SettingsContentPanel.Padding = new Thickness(0);
            SettingsContentPanel.Width = DevicesPanel.Visibility == Visibility.Visible ? frameWidth : Math.Min(1120, frameWidth);
        }
        NormalizeSettingsPageHeaders();
        ReflowSettingsSections();
    }


    private static void SetSettingsNavigationGroupLayout(StackPanel group, bool isCompact)
    {
        group.Orientation = isCompact ? Orientation.Horizontal : Orientation.Vertical;
        group.Spacing = isCompact ? 4 : 2;
        if (group.Children.Count > 0)
            group.Children[0].Visibility = isCompact ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ClearSettingsSearch_Click(object sender, RoutedEventArgs e)
    {
        // Focus first: the button leaves once the field is empty (official #5983).
        SettingsSearchBox.Focus(FocusState.Programmatic);
        SettingsSearchBox.Text = "";
    }

    private static void SetSettingsEnabled(DependencyObject parent, bool enabled)
    {
        if (parent is Control control) control.IsEnabled = enabled;
        if (parent is Panel panel)
            foreach (var child in panel.Children) SetSettingsEnabled(child, enabled);
        else if (parent is Border border && border.Child != null) SetSettingsEnabled(border.Child, enabled);
    }

    private readonly Dictionary<Grid, (GridLength First, GridLength Second, List<(FrameworkElement Child, int Row, int Column)> Children)> _responsiveRows = [];
    private readonly Dictionary<ComboBox, (double Width, HorizontalAlignment Alignment)> _responsiveSettingsControls = [];
    private void ReflowSettingsRows(DependencyObject parent, bool compact)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is Grid grid && grid.ColumnDefinitions.Count == 2 && grid.Children.Count >= 2
                && grid.Children[0] is TextBlock or StackPanel && grid != SettingsLayoutGrid && grid.Tag as string != "preset-icon-row" && grid.Tag as string != "title-art-row"
                && grid.Tag is not ("device-inline-row" or "device-value-row" or "settings-section-layout"))
            {
                if (!_responsiveRows.TryGetValue(grid, out var original))
                {
                    original = (grid.ColumnDefinitions[0].Width, grid.ColumnDefinitions[1].Width,
                        grid.Children.OfType<FrameworkElement>().Select(element => (element, Grid.GetRow(element), Grid.GetColumn(element))).ToList());
                    _responsiveRows[grid] = original;
                }
                // A pair of fields (username and password) has the same look in both columns; any other row styles its label column only.
                var pair = grid.Tag as string == "field-pair";
                var labelPanels = pair ? grid.Children.OfType<StackPanel>().ToList() : grid.Children[0] is StackPanel first ? new List<StackPanel> { first } : new List<StackPanel>();
                foreach (var label in labelPanels)
                {
                    label.Spacing = 4;
                    foreach (var text in label.Children.OfType<TextBlock>())
                    {
                        text.LineHeight = text.FontSize == 13 ? 21.125 : 20;
                        text.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
                    }
                }
                // Stacked, the second column is 0 wide but the gap between columns would still narrow the first: a stacked pair is as wide as the field above it.
                if (pair) grid.ColumnSpacing = compact ? 0 : 12;
                foreach (var control in original.Children.Where(child => child.Column == 1).Select(child => child.Child).OfType<ComboBox>())
                {
                    control.MinHeight = 36;
                    if (!compact && double.IsNaN(control.Width)) control.Width = 220;
                }
                if (compact)
                {
                    while (grid.RowDefinitions.Count < 2) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    grid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
                    grid.ColumnDefinitions[1].Width = new GridLength(0);
                    grid.RowSpacing = 12;
                    foreach (var (element, row, column) in original.Children)
                    {
                        Grid.SetColumn(element, 0); Grid.SetRow(element, column == 1 ? 1 : row);
                        if (column == 1 && element is ToggleSwitch toggle) toggle.HorizontalAlignment = HorizontalAlignment.Left;
                        if (column == 1 && element is ComboBox combo)
                        {
                            _responsiveSettingsControls.TryAdd(combo, (combo.Width, combo.HorizontalAlignment));
                            combo.Width = double.NaN;
                            combo.HorizontalAlignment = HorizontalAlignment.Stretch;
                        }
                    }
                }
                else
                {
                    grid.ColumnDefinitions[0].Width = original.First; grid.ColumnDefinitions[1].Width = original.Second;
                    foreach (var (element, row, column) in original.Children)
                    {
                        Grid.SetColumn(element, column); Grid.SetRow(element, row);
                        if (column == 1 && element is ToggleSwitch toggle) toggle.HorizontalAlignment = HorizontalAlignment.Right;
                        if (element is ComboBox combo && _responsiveSettingsControls.TryGetValue(combo, out var control))
                        { combo.Width = double.IsNaN(control.Width) ? 220 : control.Width; combo.HorizontalAlignment = control.Alignment; }
                    }
                }
            }
            ReflowSettingsRows(child, compact);
        }
    }

    private static void BuildInterfaceRadioChoices(WrapPanel host, ComboBox value)
    {
        host.Children.Clear();
        foreach (var item in value.Items.OfType<ComboBoxItem>())
        {
            var radio = new RadioButton { Content = item.Content, GroupName = host.Name, IsChecked = ReferenceEquals(value.SelectedItem, item),
                Padding = new Thickness(10, 7, 10, 7) };
            radio.Click += (_, _) => value.SelectedItem = item;
            host.Children.Add(radio);
        }
        TextSizeWatch.Rebuilt(host);
    }

    private void PopulateProfileLanguageChoices()
    {
        PopulateLanguageCombo(SpokenLanguageComboBox, PlaybackAudioLanguage.UnsetLabel(ViewModel.AudioLanguageRevision),
            tag => PlaybackAudioLanguage.PickerValue(tag, ViewModel.AudioLanguageRevision));
        PopulateMetadataLanguageCombo();
        PopulateLanguageCombo(SubtitleLanguageComboBox, L("settingsManifest.playback.subtitle_language.unsetLabel", "None"));
    }

    private void PopulateMetadataLanguageCombo()
    {
        MetadataLanguageComboBox.Items.Clear();
        MetadataLanguageComboBox.Items.Add(new ComboBoxItem { Content = L("web.settings.metadataLanguage.libraryDefault", "Library default"), Tag = "" });
        MetadataLanguageComboBox.Items.Add(new ComboBoxItem { Content = L("web.settings.metadataLanguage.originalLanguage", "Original language"), Tag = "original" });
        foreach (var language in MediaLanguageCatalog.All)
            MetadataLanguageComboBox.Items.Add(new ComboBoxItem { Content = language.Label, Tag = language.Code });
        MetadataLanguageComboBox.SelectedIndex = 0;
        ConfigureLanguageCombo(MetadataLanguageComboBox);
    }

    private static void PopulateLanguageCombo(ComboBox combo, string emptyLabel, Func<string, string>? pickerValue = null)
    {
        combo.Items.Clear();
        combo.Items.Add(new ComboBoxItem { Content = emptyLabel, Tag = "" });
        foreach (var language in MediaLanguageCatalog.All)
            combo.Items.Add(new ComboBoxItem { Content = language.Label, Tag = language.Code });
        combo.SelectedIndex = 0;
        ConfigureLanguageCombo(combo, pickerValue);
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ComboBox, object> ConfiguredLanguageCombos = new();
    private static void ConfigureLanguageCombo(ComboBox combo, Func<string, string>? pickerValue = null)
    {
        if (!ConfiguredLanguageCombos.TryAdd(combo, new object())) return;
        combo.IsEditable = true;
        combo.PlaceholderText = "Other language tag…";
        combo.TextSubmitted += (_, args) =>
        {
            args.Handled = true;
            var tag = args.Text.Trim();
            if (!MediaLanguageCatalog.IsLanguageTag(tag))
            {
                App.Services.GetRequiredService<ToastService>().Error("Enter a valid language tag, such as pt-BR or zh-Hant."); // desktop-only free-form tag input: no catalog key
                if (combo.SelectedItem is ComboBoxItem selected) combo.Text = selected.Content?.ToString() ?? "";
                return;
            }
            SelectComboBoxByTag(combo, pickerValue?.Invoke(tag) ?? tag);
        };
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        _layoutTransferActive = true;
        var visit = ++_settingsVisit;
        base.OnNavigatedTo(e);
        var requests = App.Services.GetService<RequestsApi>();
        var requestOwner = requests?.CaptureIdentityContext();
        if (_requestAvailabilityOwner != requestOwner) _requestsAvailable = false;
        _requestAvailabilityOwner = requestOwner;
        ResetApiKeysEntryOwner();
        _ = ViewModel.OpenMarkerDetailsSettingsAsync();
        var receiver = App.Services.GetRequiredService<SiloPlayer.Services.SiloCast.SiloCastReceiverService>();
        receiver.StatusChanged -= OnSiloCastStatusChanged;
        receiver.StatusChanged += OnSiloCastStatusChanged;
        _initializingSiloCast = true;
        SiloCastToggle.IsOn = App.Services.GetRequiredService<SettingsService>().Load().SiloCastEnabled;
        _initializingSiloCast = false;
        OnSiloCastStatusChanged();

        // Pick the visible route before awaiting network data. A late response
        // must not reset a tab the user selected while settings was loading.
        BuildSettingsOverview();
        // Back from device approval reopens the section it was opened from, not the one this entry first showed.
        var returnSection = e.NavigationMode == NavigationMode.Back ? DeviceApprovalReturnSection(Frame) : null;
        _deviceApproval = null;
        _selectingInitialSettingsSection = true;
        try
        {
            if ((returnSection ?? e.Parameter as string) is { } requestedTab && ResolveSettingsTabButton(requestedTab) is { } button)
                ShowSettingsDetail(button);
            else if (SettingsViewportWidth >= 1024)
                ShowSettingsDetail(PlaybackTab);
            else
                ShowSettingsOverview();
        }
        finally { _selectingInitialSettingsSection = false; }

        _ = RefreshApiKeysEntryAsync();
        var homePreferenceTask = ViewModel.ReloadNewEpisodesPreferenceCommand.ExecuteAsync(null);
        var stale = !_pageInitialized || DateTime.UtcNow - _loadedAtUtc > TimeSpan.FromMinutes(2);
        if (stale)
        {
            ShowLibraryLoadingState();
            var rememberLibraryPagesTask = LoadRememberLibraryPagesAsync();
            if (ViewModel.LoadCommand.IsRunning) await ViewModel.LoadCommand.ExecutionTask!;
            if (visit != _settingsVisit) return;
            await ViewModel.LoadCommand.ExecuteAsync(null);
            await rememberLibraryPagesTask;
            if (visit != _settingsVisit) return;
            RebuildLibraryCards();
            SyncComboBoxes();
            SyncSubtitleAppearanceControls();
BuildDateTimeFormatControls();
            BuildAccessibilityControls();
AudioPassthroughToggle.IsOn = App.Services.GetRequiredService<SiloPlayer.Core.Services.SettingsService>().Load().AudioBitstreamPassthrough;
            await InitializeRtxUpscalingSettingAsync();
            _pageInitialized = true;
            _loadedAtUtc = DateTime.UtcNow;
        }
        else if (ActiveSettingsSection is "Playback" or "Subtitles")
            await RefreshPlaybackSectionAsync(ActiveSettingsSection);

        await homePreferenceTask;
        if (requests == null || requestOwner is not { } owner)
        {
            BuildSettingsOverview();
            return;
        }
        if (!requests.IsCurrentIdentityContext(owner)) return;
        var available = false;
        try { available = (await requests.GetStatusAsync()).RequestsEnabled; }
        catch { }
        if (!requests.IsCurrentIdentityContext(owner)) return;
        _requestsAvailable = available;
        BuildSettingsOverview();
    }

    private Button? ResolveSettingsTabButton(string requestedTab) => requestedTab switch
    {
        "Playback" => PlaybackTab,
        "Subtitles" or "SubtitleAppearance" => SubtitlesTab,
        "Appearance" or "ThemeEditor" => AccessibilityTab,
        "Interface" or "NavigationCards" => InterfaceTab,
        "Accessibility" => AccessibilityTab,
        "HomeScreen" => HomeScreenTab,
        "CardOverlays" => InterfaceTab,
        "TitlePages" => TitlePagesTab,
        "Personalize" => PersonalizeTab,
        "Requests" => RequestsTab,
        "Libraries" => LibrariesTab,
        "Import" or "HistoryImport" => ImportTab,
        "WebhookSync" => WebhookSyncTab,
        "WatchProviders" => WatchProvidersTab,
        "Devices" => DevicesTab,
        "Notifications" or "NotificationsSettings" => NotificationsSettingsTab,
        "ConnectApps" => ConnectAppsTab,
        "ApiKeys" => ApiKeysTab,
        "Profiles" => ProfilesTab,
        "Account" or "Password" => AccountPasswordTab,
        "Sessions" or "SignedInSessions" => SessionsTab,
        "YourData" => YourDataTab,
        _ => null,
    };

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        ++_settingsVisit;
        if (App.Services.GetService<NavigationService>() is { IsRefreshingCurrentEntry: false } navigation)
            ++navigation.SettingsProfileUseRevision;
        _deviceApproval = null;
        ViewModel.CancelLibraryCardRead();
        _watchProviderRead?.Cancel();
        _playbackSectionRefresh?.Cancel();
        CancelLiveTvSettingsRead();
        ViewModel.CloseMarkerDetailsSettings();
        App.Services.GetRequiredService<SiloPlayer.Services.SiloCast.SiloCastReceiverService>().StatusChanged -= OnSiloCastStatusChanged;
        DeactivateDevices();
        DeactivateApiKeys();
        DeactivateLoginSessions();
        DeactivateSiloSync();
        DeactivateLayoutTransfer();
        ViewModel.CloseNewEpisodesPreference();
        ViewModel.DeactivateTitleArt();
        ViewModel.DeactivateInheritedPreferences();
        DeactivateAccountSignIn();
        DeactivateYourData();
        RetireWebhookOwnership();
        ++_overlayLoadGeneration;
        _requestSettingGeneration++;
        _accountPassword.Deactivate();
        // Stop the history_import event channel subscription when leaving Settings.
        StopImportEventSubscription();
_webhookPlexAuthCts?.Cancel();
        _webhookPlexAuthCts?.Dispose();
        _webhookPlexAuthCts = null;
        _webhookRefreshTimer?.Stop();
        StopHouseholdSessionsPolling();
        _textSize?.Stop();
        base.OnNavigatedFrom(e);
    }

    private void SyncComboBoxes()
    {
        _suppressEvents = true;

        SelectComboBoxByTag(QualityComboBox, ViewModel.QualityPreference);
        SelectComboBoxByTag(MaxBitrateComboBox, ViewModel.MaxBitrateKbps);
        MeteredQualityComboBox.IsEnabled = ViewModel.MeteredQualitySupported;
        MeteredBitrateComboBox.IsEnabled = ViewModel.MeteredQualitySupported;
        SelectComboBoxByTag(MeteredQualityComboBox, ViewModel.MeteredQuality);
        SelectComboBoxByTag(MeteredBitrateComboBox, ViewModel.MeteredBitrate);
        SelectComboBoxByTag(SubtitleLanguageComboBox, ViewModel.SubtitleLanguage);
        SelectComboBoxByTag(SubtitleModeComboBox, ViewModel.SubtitleMode);
        SelectComboBoxByTag(NextUpModeComboBox, ViewModel.NextUpMode);
        BuildNextUpPromptChoices();

        var revision = ViewModel.AudioLanguageRevision;
        if (SpokenLanguageComboBox.Items.FirstOrDefault() is ComboBoxItem { Tag: "" } empty)
            empty.Content = PlaybackAudioLanguage.UnsetLabel(revision);
        // A revision change can turn a previously separate explicit option into the unset row.
        foreach (var previous in SpokenLanguageComboBox.Items.OfType<ComboBoxItem>()
            .Where(item => PlaybackAudioLanguage.IsOriginal(item.Tag as string)).ToArray())
            SpokenLanguageComboBox.Items.Remove(previous);
        if (revision is >= 9 and < PlaybackAudioLanguage.OriginalByDefaultRevision ||
            PlaybackAudioLanguage.IsOriginal(ViewModel.AudioLanguage))
            SpokenLanguageComboBox.Items.Insert(1, new ComboBoxItem { Content = PlaybackAudioLanguage.OriginalLabel,
                Tag = PlaybackAudioLanguage.PickerValue(PlaybackAudioLanguage.Original, revision) });
        SelectComboBoxByTag(SpokenLanguageComboBox, PlaybackAudioLanguage.PickerValue(ViewModel.AudioLanguage, revision));
        SelectComboBoxByTag(MetadataLanguageComboBox, ViewModel.PreferredMetadataLanguage);
        BuildMetadataLanguageExceptions();

        _suppressEvents = false;
    }

    private void BuildMetadataLanguageExceptions()
    {
        MetadataLanguageExceptionsPanel.Children.Clear();
        MetadataExceptionSourceComboBox.Items.Clear();

        foreach (var pair in ViewModel.MetadataLanguageOverrides)
        {
            var row = new Grid { ColumnSpacing = 8, Padding = new Thickness(0, 8, 0, 8) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.35, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var source = new TextBlock
            {
                Text = MediaLanguageCatalog.Label(pair.Key),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            var target = CreateMetadataTargetCombo(pair.Key, pair.Value);
            var remove = new Button
            {
                Content = new FontIcon { Glyph = "\uE74D", FontSize = 14 },
                Style = (Style)Application.Current.Resources["GhostButtonStyle"],
                Width = 36,
                Height = 36,
                Tag = pair.Key,
            };
            ToolTipService.SetToolTip(remove, L("web.settings.metadataLanguage.removeException", $"Remove {MediaLanguageCatalog.Label(pair.Key)} exception", Args(("language", MediaLanguageCatalog.Label(pair.Key)))));
            remove.Click += RemoveMetadataLanguageException_Click;
            Grid.SetColumn(source, 0);
            Grid.SetColumn(target, 1);
            Grid.SetColumn(remove, 2);
            row.Children.Add(source);
            row.Children.Add(target);
            row.Children.Add(remove);
            MetadataLanguageExceptionsPanel.Children.Add(row);
        }

        foreach (var language in MediaLanguageCatalog.All.Where(language =>
                     !ViewModel.MetadataLanguageOverrides.ContainsKey(language.Code)))
            MetadataExceptionSourceComboBox.Items.Add(new ComboBoxItem { Content = language.Label, Tag = language.Code });

        ConfigureLanguageCombo(MetadataExceptionSourceComboBox);
        MetadataExceptionSourceComboBox.SelectedItem = null;
        AddMetadataLanguageExceptionButton.IsEnabled = false;
    }

    private void MetadataExceptionSourceComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        AddMetadataLanguageExceptionButton.IsEnabled =
            MetadataExceptionSourceComboBox.SelectedItem is ComboBoxItem { Tag: string };
    }

    private ComboBox CreateMetadataTargetCombo(string sourceLanguage, string selectedValue)
    {
        var combo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, Tag = sourceLanguage };
        combo.Items.Add(new ComboBoxItem { Content = L("web.settings.metadataLanguage.originalLanguage", "Original language"), Tag = "original" });
        foreach (var language in MediaLanguageCatalog.All)
            combo.Items.Add(new ComboBoxItem { Content = language.Label, Tag = language.Code });
        SelectComboBoxByTag(combo, selectedValue);
        ConfigureLanguageCombo(combo);
        combo.SelectionChanged += MetadataLanguageTarget_SelectionChanged;
        return combo;
    }

    private async void AddMetadataLanguageException_Click(object sender, RoutedEventArgs e)
    {
        if (MetadataExceptionSourceComboBox.SelectedItem is not ComboBoxItem { Tag: string source }) return;
        await ViewModel.SetMetadataLanguageOverrideAsync(source, "original");
        BuildMetadataLanguageExceptions();
    }

    private async void RemoveMetadataLanguageException_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string source }) return;
        await ViewModel.SetMetadataLanguageOverrideAsync(source, null);
        BuildMetadataLanguageExceptions();
    }

    private async void MetadataLanguageTarget_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents || sender is not ComboBox { Tag: string source, SelectedItem: ComboBoxItem { Tag: string target } }) return;
        await ViewModel.SetMetadataLanguageOverrideAsync(source, target);
    }

    private void AudioPassthroughToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        var settingsService = App.Services.GetRequiredService<SiloPlayer.Core.Services.SettingsService>();
        var settings = settingsService.Load();
        settings.AudioBitstreamPassthrough = AudioPassthroughToggle.IsOn;
        settingsService.Save(settings);
    }

    private bool _initializingRtxUpscaling = true;
    private bool _initializingSiloCast = true;

    private void OnSiloCastStatusChanged()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            var receiver = App.Services.GetRequiredService<SiloPlayer.Services.SiloCast.SiloCastReceiverService>();
            var status = receiver.Status;
            SiloCastStatusText.Text = status;
            SiloCastDisconnectButton.Visibility = receiver.CanDisconnect
                ? Visibility.Visible : Visibility.Collapsed;
        });
    }

    private async void SiloCastToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_initializingSiloCast) return;
        var store = App.Services.GetRequiredService<SettingsService>();
        var config = store.Load();
        config.SiloCastEnabled = SiloCastToggle.IsOn;
        store.Save(config);
        try { await App.Services.GetRequiredService<SiloPlayer.Services.SiloCast.SiloCastReceiverService>().RefreshAsync(); }
        catch { OnSiloCastStatusChanged(); }
    }

    private async void SiloCastDisconnect_Click(object sender, RoutedEventArgs e)
    {
        await App.Services.GetRequiredService<SiloPlayer.Services.SiloCast.SiloCastReceiverService>().DisconnectAsync();
    }

    private async Task InitializeRtxUpscalingSettingAsync()
    {
        _initializingRtxUpscaling = true;
        try
        {
            var settings = App.Services.GetRequiredService<SettingsService>().Load();
            var mode = SiloPlayer.Player.VideoUpscalingPolicy.ResolveMode(settings.VideoUpscalingMode, settings.NvidiaVideoUpscaling);
            VideoUpscalingComboBox.SelectedItem = VideoUpscalingComboBox.Items.OfType<ComboBoxItem>()
                .First(item => string.Equals(item.Tag?.ToString(), mode.ToString(), StringComparison.OrdinalIgnoreCase));
            await Task.Run(() => SiloPlayer.Player.RtxVideoAdapter.Adapters);
            VideoUpscalingComboBox.IsEnabled = true;
            UpdateUpscalingHardwareText(mode);
        }
        finally { _initializingRtxUpscaling = false; }
    }

    private void UpdateUpscalingHardwareText(SiloPlayer.Player.VideoUpscalingMode mode)
    {
        var selection = SiloPlayer.Player.VideoUpscalingPolicy.SelectAdapter(mode, SiloPlayer.Player.RtxVideoAdapter.Adapters);
        var hint = selection.Mode switch
        {
            SiloPlayer.Player.VideoUpscalingMode.Nvidia => "Enable Video Super Resolution in NVIDIA App → System → Video. Processing is limited to 2× per dimension.",
            SiloPlayer.Player.VideoUpscalingMode.Intel => "Intel GPU detected; VSR driver support is not yet verified. Processing is limited to 2× per dimension.",
            _ => "FSRCNNX reconstructs luma at 2×, then fits the display. It runs when the display is more than 1.3× larger per dimension. This is a portable neural shader, not AMD driver VSR.",
        };
        RtxUpscalingHardwareText.Text = mode == SiloPlayer.Player.VideoUpscalingMode.Off
            ? "AI enhancement is off."
            : selection.Adapter == null ? "No matching hardware detected for this mode. Playback will use normal scaling."
            : $"Selected GPU: {selection.Adapter.Name}. {hint}";
    }

    private void VideoUpscalingComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializingRtxUpscaling || _suppressEvents) return;
        if (VideoUpscalingComboBox.SelectedItem is not ComboBoxItem { Tag: string mode }) return;
        var service = App.Services.GetRequiredService<SettingsService>();
        var settings = service.Load();
        settings.VideoUpscalingMode = mode;
        settings.NvidiaVideoUpscaling = mode == "nvidia"; // Safe preference if an older build is opened again.
        service.Save(settings);
        UpdateUpscalingHardwareText(SiloPlayer.Player.VideoUpscalingPolicy.ResolveMode(mode, false));
        RtxUpscalingHardwareText.Text += " Saved for this PC. Applies the next time you start playback after closing the player.";
    }

    private async Task LoadRememberLibraryPagesAsync()
    {
        try
        {
            const string key = "ui.remember_library_page_state";
            var response = await App.Services.GetRequiredService<SettingsApi>().GetEffectiveSettingsAsync([key]);
            var value = response.Settings.FirstOrDefault(entry => entry.Key == key)?.EffectiveValue;
            _suppressEvents = true;
            RememberLibraryPagesToggle.IsOn = !string.Equals(value, "false", StringComparison.OrdinalIgnoreCase);
            _suppressEvents = false;
            _rememberLibraryPagesLoaded = true;
        }
        catch
        {
            _rememberLibraryPagesLoaded = false;
        }
    }

    private async void RememberLibraryPagesToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || !_rememberLibraryPagesLoaded) return;
        var api = App.Services.GetRequiredService<SettingsApi>();
        RememberLibraryPagesToggle.IsEnabled = false;
        try
        {
            if (RememberLibraryPagesToggle.IsOn)
            {
                await api.DeleteDeviceSettingAsync("ui.remember_library_page_state");
            }
            else
            {
                await api.DeleteDeviceSettingAsync("ui.library_page_state");
                await api.PutDeviceSettingAsync("ui.remember_library_page_state", "false");
            }
            App.Services.GetRequiredService<ToastService>().Success(L("web.settings.library.rememberPages.saved", "Library page preference saved"));
        }
        catch (Exception ex)
        {
            _suppressEvents = true;
            RememberLibraryPagesToggle.IsOn = !RememberLibraryPagesToggle.IsOn;
            _suppressEvents = false;
            App.Services.GetRequiredService<ToastService>().Error(ex, $"Failed to save library page preference: {ex.DisplayMessage()}");
        }
        finally
        {
            RememberLibraryPagesToggle.IsEnabled = true;
        }
    }

    private void BuildAccessibilityControls()
    {
        BuildAccessibilityOptions(TextSizeButtons,
            [("default", L("settingsManifest.ui.text_scale.option.default", "Default")), ("large", L("web.settings.accessibility.textSizeLarge", "Large")), ("x-large", L("web.settings.accessibility.textSizeExtraLarge", "Extra Large"))],
            ViewModel.TextScale,
            async value => await ViewModel.SetAccessibilityAsync(textScale: value));
        BuildAccessibilityOptions(TextWeightButtons,
            [("default", L("settingsManifest.ui.text_weight.option.default", "Default")), ("strong", L("web.settings.accessibility.textWeightBolder", "Bolder"))],
            ViewModel.TextWeight,
            async value => await ViewModel.SetAccessibilityAsync(textWeight: value));
        BuildAccessibilityOptions(ContrastButtons,
            [("false", L("web.settings.accessibility.contrastStandard", "Standard")), ("true", L("web.settings.accessibility.contrastHigh", "High Contrast"))],
            ViewModel.HighContrast ? "true" : "false",
            async value => await ViewModel.SetAccessibilityAsync(highContrast: value == "true"));
        App.Services.GetRequiredService<AccessibilityService>().ApplySaved(this);
    }

    private void BuildAccessibilityOptions(Panel host, (string Value, string Label)[] options,
        string selected, Func<string, Task> onSelected)
    {
        host.Children.Clear();
        foreach (var option in options)
        {
            var button = new Button
            {
                Content = option.Label,
                Tag = option.Value,
                Padding = new Thickness(14, 7, 14, 7),
                Style = (Style)Application.Current.Resources[
                    option.Value == selected ? "AccentButtonStyle" : "SecondaryButtonStyle"],
            };
            button.Click += async (_, _) =>
            {
                await onSelected(option.Value);
                BuildAccessibilityControls();
            };
            host.Children.Add(button);
        }
    }

    private void OnSubtitlePreferenceChanged(string key)
    {
        if (key is not (SubtitlePreferences.AppearanceKey or SubtitlePreferences.OffsetKey or SubtitlePreferences.BrightnessKey)) return;
        DispatcherQueue.TryEnqueue(async () =>
        {
            if (ViewModel.IsSavingSubtitlePreferences) return;
            await ViewModel.ReloadSubtitlePreferencesAsync();
            SyncSubtitleAppearanceControls();
        });
    }

    private void SyncSubtitlePreferenceStatus()
    {
        var enabled = ViewModel.SubtitlePreferencesLoaded && !ViewModel.IsSavingSubtitlePreferences;
        SubtitleSaveButton.IsEnabled = SubtitleDiscardButton.IsEnabled = enabled;
        // Official #5994: Reset waits until every value it clears has loaded.
        SubtitleResetButton.IsEnabled = enabled && ViewModel.CanResetSubtitlePreferences;
        SubtitleEarlierButton.IsEnabled = enabled && ViewModel.SubtitleOffsetMs > -10000;
        SubtitleLaterButton.IsEnabled = enabled && ViewModel.SubtitleOffsetMs < 10000;
        SubtitleOffsetResetButton.IsEnabled = enabled && ViewModel.SubtitleOffsetMs != 0;
        SubtitleReloadButton.IsEnabled = !ViewModel.IsSavingSubtitlePreferences;
        SubtitleReloadButton.Visibility = ViewModel.SubtitlePreferencesLoaded ? Visibility.Collapsed : Visibility.Visible;
        SubtitleOffsetLabel.Text = L("web.settings.subtitleAppearance.timing.offsetValue", ViewModel.SubtitleOffsetMs == 0 ? "0 ms" : $"{ViewModel.SubtitleOffsetMs:+#;-#} ms",
            Args(("offset", ViewModel.SubtitleOffsetMs == 0 ? "0" : ViewModel.SubtitleOffsetMs.ToString("+#;-#", System.Globalization.CultureInfo.InvariantCulture))));
        SubtitleTimingDescription.Text = ViewModel.SubtitleTimingDescription;
        SubtitleResetButton.Visibility = ViewModel.HasSubtitleAppearanceDeviceOverride || ViewModel.SubtitleBrightnessCustomized ? Visibility.Visible : Visibility.Collapsed;
        SyncSubtitleBrightnessControls();
    }

    private async void SubtitleEarlier_Click(object sender, RoutedEventArgs e) => await ViewModel.SetSubtitleOffsetAsync(ViewModel.SubtitleOffsetMs - 100);
    private async void SubtitleLater_Click(object sender, RoutedEventArgs e) => await ViewModel.SetSubtitleOffsetAsync(ViewModel.SubtitleOffsetMs + 100);
    private async void SubtitleOffsetReset_Click(object sender, RoutedEventArgs e) => await ViewModel.SetSubtitleOffsetAsync(0, reset: true);
    private async void SubtitleReload_Click(object sender, RoutedEventArgs e) { await ViewModel.ReloadSubtitlePreferencesAsync(); SyncSubtitleAppearanceControls(); }

    private void SyncSubtitleAppearanceControls()
    {
        SyncSubtitlePreferenceStatus();
        _suppressEvents = true;
        SelectComboBoxByTag(SubtitleFontSizeComboBox, ViewModel.SubFontSize);
        SelectComboBoxByTag(SubtitleFontFamilyComboBox, ViewModel.SubFontFamily);
        SelectComboBoxByTag(SubtitleBgStyleComboBox, ViewModel.SubBackgroundStyle);
        SelectComboBoxByTag(SubtitlePositionComboBox, ViewModel.SubPosition);
        SubtitleOutlineToggle.IsOn = ViewModel.SubOutlineEnabled;
        // B55: SubBackgroundOpacity is now int 0-100 (matching webui) — no
        // more /*100 scaling.
        SubtitleBgOpacitySlider.Value = ViewModel.SubBackgroundOpacity;
        SubtitleBgOpacityLabel.Text = $"{ViewModel.SubBackgroundOpacity}%";
        UpdateSubtitleColorSelection();
        UpdateSubtitleDependentControls();
        SubtitleResetButton.Visibility = ViewModel.HasSubtitleAppearanceDeviceOverride || ViewModel.SubtitleBrightnessCustomized ? Visibility.Visible : Visibility.Collapsed;
        UpdateSubtitlePreview();
        _suppressEvents = false;
    }

    private static void SelectComboBoxByTag(ComboBox combo, string tagValue)
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item && (item.Tag as string ?? "") == tagValue)
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        // Retain a saved off-list value; opening a picker must never mislabel it as unset.
        var current = new ComboBoxItem { Content = tagValue, Tag = tagValue };
        combo.Items.Add(current);
        combo.SelectedItem = current;
    }

    // ===== Tab switching =====
    private void BuildSettingsOverview()
    {
        SettingsOverviewGroups.Children.Clear();
        _settingsOverviewCards.Clear();

        var auth = App.Services.GetRequiredService<AuthService>();
        var profile = auth.SelectedProfile;
        var profileName = string.IsNullOrWhiteSpace(profile?.Name) ? AppStrings.Get("web.settings.currentProfileLink.fallbackName") : profile.Name;
        var avatarHost = new Border
        {
            Width = 32,
            Height = 32,
            CornerRadius = new CornerRadius(16),
            Background = (Brush)Application.Current.Resources["AccentBackgroundBrush"],
        };
        if (AvatarImages.Convert(profile?.AvatarUrl!, typeof(ImageSource), null!, string.Empty) is ImageSource avatarSource)
        {
            avatarHost.Child = new Image
            {
                Source = avatarSource,
                Stretch = Stretch.UniformToFill,
            };
        }
        else
        {
            avatarHost.Child = new TextBlock
            {
                Text = profileName[..1].ToUpperInvariant(),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
        }
        var profileText = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        profileText.Children.Add(new TextBlock
        {
            Text = AppStrings.Get("web.settings.currentProfileLink.caption"),
            FontSize = 12,
            Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
        });
        profileText.Children.Add(new TextBlock
        {
            Text = profileName,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        var profileContent = new Grid { ColumnSpacing = 12 };
        profileContent.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        profileContent.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        profileContent.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        profileContent.Children.Add(avatarHost);
        Grid.SetColumn(profileText, 1);
        profileContent.Children.Add(profileText);
        var profileChevron = new FontIcon
        {
            Glyph = "\uE76C",
            FontSize = 13,
            Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(profileChevron, 2);
        profileContent.Children.Add(profileChevron);
        SettingsCurrentProfileButton.Content = profileContent;
        AutomationProperties.SetName(SettingsCurrentProfileButton, $"{AppStrings.Get("web.settings.currentProfileLink.caption")}: {profileName}");

        _canManageProfiles = AuthorizationPolicy.IsActingAdmin(auth) || profile?.IsPrimary == true;
        WebhookSyncTab.Visibility = WebhookAvailable ? Visibility.Visible : Visibility.Collapsed;
        ProfilesTab.Visibility = AccountPasswordTab.Visibility = _canManageProfiles ? Visibility.Visible : Visibility.Collapsed;
        RequestsTab.Visibility = _requestsAvailable ? Visibility.Visible : Visibility.Collapsed;
        ApiKeysTab.Visibility = _apiKeysListed ? Visibility.Visible : Visibility.Collapsed;
        var groups = new (string Label, (string Tag, string Label, string Description, string Glyph, string Search)[] Items)[]
        {
            (L("web.settings.nav.group.playback", "Playback"),
            [
                ("Playback", L("web.settings.playback.title", "Playback"), L("web.settings.nav.playback.description", "Quality, skipping, and what plays next."), "\uE768", "video quality bitrate bandwidth auto skip intros credits recaps preview auto play seek rewind fast forward fast-forward skip interval audiobook controls"),
                ("Subtitles", L("web.settings.subtitleAppearance.title", "Language & Subtitles"), L("web.settings.nav.subtitleAppearance.description", "Spoken and metadata languages, subtitles, and their appearance."), "\uED1E", "spoken audio track metadata language translation add exception subtitle behavior forced captions font size family color text opacity outline background style opacity position preview brightness hdr dolby vision save appearance discard changes"),
                // The catalog description names "this browser"; the desktop wording stays an English fallback.
                ("Devices", L("web.settings.device.title", "Your Devices"), "Per-device quality, HDR, sync, and the profile this app opens.", "\uE7F4", "devices tv phone tablet browser hdr dolby vision sound delay lip sync who's watching profile picker remember profile launch"),
            ]),
            (L("web.settings.nav.group.appearance", "Appearance"),
            [
                ("Interface", L("web.settings.interface.title", "Navigation & Cards"), L("web.settings.nav.interface.description", "Poster size, shortcuts and badges on posters, and your menu."), "\uE7F8", "navigation menu poster size card title year artwork badges overlay accent color corner position quick actions favorite watched server defaults add link reset"),
                ("TitlePages", L("web.settings.titlePages.title", "Title Pages"), L("web.settings.nav.titlePages.description", "Title art, theme music, spoilers, and age guidance."), "\uE8B2", "title art logo clearlogo theme music loop spoilers blur unwatched descriptions advisory age"),
                ("Accessibility", L("web.settings.accessibility.title", "Accessibility"), L("web.settings.nav.accessibility.description", "Text size, weight, contrast, and date and time formats."), "\uE7F3", "contrast readability motion transparency text size weight date time clock"),
            ]),
            (L("web.settings.nav.group.homeDiscovery", "Home & Discovery"),
            [
                ("HomeScreen", L("web.settings.homeScreen.title", "Home Screen"), L("web.settings.nav.homeScreen.description", "Which rows appear on Home, and in what order."), "\uECA5", "sections rows continue watching next up episodes hide watched items recently added library pages export import layout reset home"),
                ("Libraries", L("web.settings.library.title", "Libraries"), L("web.settings.nav.libraries.description", "Which libraries you see, their order, and per-library audio."), "\uE8F1", "library visibility access disabled order playback spoken subtitle"),
                ("Personalize", L("web.settings.personalize.title", "Personalize"), L("web.settings.nav.personalize.description", "Re-tune the taste profile behind your recommendations."), "\uE735", "taste profile recommendations ratings likes dislikes"),
                ("Requests", L("web.settings.requests.title", "Requests"), L("web.settings.nav.requests.description", "Choose whether watchlist additions also request titles."), "\uE710", "watchlist automatic request preference"),
            ]),
            (L("web.settings.nav.group.connections", "Connections"),
            [
                ("ConnectApps", L("web.settings.connectApps.title", "Connect Apps"), L("web.settings.nav.connectApps.description", "Sign-in details for Silo and Jellyfin-compatible apps."), "\uE839", "jellyfin infuse swiftfin jellycon findroid sign in login server username password pin"),
                ("ApiKeys", L("web.settings.apiKeys.title", "API Keys"), L("web.settings.nav.apiKeys.description", "Keys for scripts and apps that work with your watch history and lists."), "", "api key token script automation export sync websocket create"),
                ("WatchProviders", L("web.settings.watchProviders.title", "Watch Providers"), L("web.settings.nav.watchProviders.description", "Sync watch history, ratings, and watchlists with services like Simkl."), "\uE823", "simkl import export scrobble favorites watch history"),
                ("WebhookSync", L("web.settings.webhooks.title", "Webhook Sync"), L("web.settings.nav.webhookSync.description", "Take progress from Plex, Emby, and Jellyfin webhooks."), "\uE968", "plex emby jellyfin webhook progress watched"),
                ("HistoryImport", L("web.settings.historyImport.title", "History Import"), L("web.settings.nav.historyImport.description", "Bring an existing Emby watch history into Silo."), "\uE8B5", "emby watched history import mapping sync"),
            ]),
            (L("web.settings.nav.group.account", "Account"),
            [
                ("NotificationsSettings", L("web.settings.notifications.title", "Notifications"), L("web.settings.notifications.subtitle", "New-episode alerts by email, Discord, push, or webhook."), "\uEA8F", "new episodes email discord browser push webhooks alerts digest url"),
                ("Profiles", L("web.settings.profiles.title", "Profiles"), L("web.settings.nav.profiles.description", "Household profile names, PINs, and library access."), "\uE77B", "profile name pin access primary household library create delete"),
                ("Account", L("web.settings.account.title", "Account"), L("web.settings.nav.account.description", "Manage the shared account password."), "\uE72E", "account password credential sign in security"),
                ("YourData", L("web.settings.yourData.title", "Your Data"), L("web.settings.yourData.subtitle", "Export and import this profile's data."), "\uEBC3", "export import profile data backup transfer history ratings favorites"),
                ("Sessions", L("web.settings.nav.sessions.label", "Signed-in sessions"), L("web.settings.nav.sessions.description", "See active sign-ins and sign out a browser or app."), "\uE7F4", "sessions active client device last seen sign out revoke security"),
            ]),
        };

        SidebarEntries = groups.SelectMany(group => group.Items
            .Where(entry => !((entry.Tag is "Profiles" or "Account" or "Sessions") && !_canManageProfiles) && !(entry.Tag == "Requests" && !_requestsAvailable) && !(entry.Tag == "ApiKeys" && !_apiKeysListed) && !(entry.Tag == "WebhookSync" && !WebhookAvailable))
            .Select(entry => new SettingsNavigationEntry(group.Label, entry.Tag, entry.Label, SettingsSearchText(entry.Tag, entry.Label, entry.Description, entry.Search)))).ToArray();
        SidebarEntriesChanged?.Invoke();
        foreach (var group in groups)
        {
            var section = new StackPanel { Spacing = 12 };
            section.Children.Add(new TextBlock
            {
                Text = group.Label,
                Tag = group.Label,
                FontSize = 20,
                FontWeight = FontWeights.SemiBold,
            });
            var cards = new Grid { ColumnSpacing = 12, RowSpacing = 12, Tag = "settings-directory" };
            section.Children.Add(cards);
            foreach (var entry in group.Items)
            {
                if ((entry.Tag is "Profiles" or "Account" or "Sessions") && !_canManageProfiles || entry.Tag == "Requests" && !_requestsAvailable) continue;
                if (entry.Tag == "WebhookSync" && !WebhookAvailable) continue;
                if (entry.Tag == "ApiKeys" && !_apiKeysListed) continue;
                var card = BuildSettingsOverviewCard(entry.Tag, entry.Label, entry.Description);
                cards.Children.Add(card);
                _settingsOverviewCards.Add(new SettingsOverviewCard(
                    card,
                    section,
                    SettingsSearchText(entry.Tag, entry.Label, entry.Description, entry.Search)));
            }
            if (cards.Children.Count > 0)
                SettingsOverviewGroups.Children.Add(section);
        }
        ReflowSettingsDirectory();
        TextSizeWatch.Rebuilt(SettingsOverviewGroups);
        TextSizeWatch.Rebuilt(SettingsCurrentProfileButton, profileContent);
    }

    private void ReflowSettingsDirectory()
    {
        if (SettingsOverviewGroups == null) return;
        var accessibility = App.Services.GetService<AccessibilityService>();
        if (accessibility?.NeedsApplySaved != true) accessibility = null;
        void SizeLabel(TextBlock text, double size)
        {
            if (accessibility != null) accessibility.SetLayoutTextSize(text, size, 0);
            else text.FontSize = size;
        }
        var desktop = ActualWidth >= 1024;
        var columns = 1;
        SettingsOverviewGroups.Spacing = desktop ? 40 : 24;
        foreach (var section in SettingsOverviewGroups.Children.OfType<StackPanel>())
        {
            if (section.Children.FirstOrDefault() is TextBlock heading)
            {
                SizeLabel(heading, desktop ? 16 : 12);
                heading.CharacterSpacing = desktop ? -25 : 160;
                if (heading.Tag is string label) heading.Text = desktop ? label : label.ToUpperInvariant();
            }
            foreach (var grid in section.Children.OfType<Grid>().Where(grid => Equals(grid.Tag, "settings-directory")))
            {
                grid.ColumnDefinitions.Clear(); grid.RowDefinitions.Clear();
                grid.Background = desktop ? new SolidColorBrush(Colors.Transparent) : (Brush)Application.Current.Resources["CardBackgroundBrush"];
                grid.CornerRadius = new CornerRadius(desktop ? 0 : 16);
                for (var index = 0; index < columns; index++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var visible = grid.Children.OfType<Button>().Where(button => button.Visibility == Visibility.Visible).ToArray();
                for (var index = 0; index < (visible.Length + columns - 1) / columns; index++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                for (var index = 0; index < visible.Length; index++)
                {
                    var card = visible[index]; Grid.SetColumn(card, index % columns); Grid.SetRow(card, index / columns);
                    card.Width = double.NaN; card.Height = desktop ? 112 : double.NaN; card.MinHeight = 72;
                    card.CornerRadius = new CornerRadius(desktop ? 16 : 0);
                    card.HorizontalAlignment = HorizontalAlignment.Stretch;
                    card.Background = new SolidColorBrush(((SolidColorBrush)Application.Current.Resources["CardBackgroundBrush"]).Color) { Opacity = desktop ? .45 : 0 };
                    card.BorderBrush = new SolidColorBrush(((SolidColorBrush)Application.Current.Resources["BorderBrush"]).Color) { Opacity = desktop ? .70 : .60 };
                    card.BorderThickness = desktop ? new Thickness(1) : new Thickness(0, 0, 0, index == visible.Length - 1 ? 0 : 1);
                    card.Padding = new Thickness(16, desktop ? 16 : 12, 16, desktop ? 16 : 12);
                    if (card.Content is Grid content && content.Children.OfType<StackPanel>().FirstOrDefault() is { } text)
                    {
                        if (content.Children.OfType<Border>().FirstOrDefault() is { } icon) icon.Width = icon.Height = desktop ? 40 : 36;
                        if (text.Children.FirstOrDefault() is TextBlock label) SizeLabel(label, desktop ? 15 : 14);
                        if (text.Children.LastOrDefault() is TextBlock description) description.MaxLines = desktop ? 3 : 0;
                    }
                }
                grid.RowSpacing = desktop ? 12 : 0;
            }
        }
    }

    private Button BuildSettingsOverviewCard(string tag, string label, string description)
    {
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = label, FontSize = 15, FontWeight = FontWeights.SemiBold });
        text.Children.Add(new TextBlock
        {
            Text = description,
            FontSize = 12,
            Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
        });
        var content = new Grid { ColumnSpacing = 12 };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.Children.Add(new Border
        {
            Width = 40, Height = 40, CornerRadius = new CornerRadius(12), Background = (Brush)Application.Current.Resources["SurfaceBrush"],
            VerticalAlignment = VerticalAlignment.Center,
            Child = tag == "Accessibility" ? WebUiIcon.Create("eye", 18) : WebUiIcon.Navigation(tag switch { "Playback" => "play", "Subtitles" => "subtitles", "Devices" or "Sessions" => "monitor-smartphone", "Interface" => "panel-top", "CardOverlays" => "layers", "TitlePages" => "clapperboard", "HomeScreen" => "layout-dashboard", "Personalize" => "sparkles", "Requests" => "bookmark", "Libraries" => "library", "ConnectApps" => "cast", "ApiKeys" => "key-round", "WatchProviders" => "cloud", "WebhookSync" => "server", "Import" => "clock", "Account" => "key-round", "Profiles" => "users-round", "Notifications" => "bell", _ => "settings" }, 18),
        });
        Grid.SetColumn(text, 1);
        content.Children.Add(text);
        var chevron = new FontIcon
        {
            Glyph = "\uE76C",
            FontSize = 12,
            Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(chevron, 2);
        content.Children.Add(chevron);
        var button = new Button
        {
            Tag = tag,
            Width = 330,
            MinHeight = 92,
            Padding = new Thickness(16, 13, 14, 13),
            CornerRadius = new CornerRadius(18),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            Style = (Style)Application.Current.Resources["SecondaryButtonStyle"],
            Content = content,
        };
        button.Click += SettingsOverviewCard_Click;
        AutomationProperties.SetName(button, $"{label}. {description}");
        return button;
    }

    private void ShowSettingsOverview()
    {
        _watchProviderRead?.Cancel();
        _playbackSectionRefresh?.Cancel();
        CancelLiveTvSettingsRead();
        PlaybackConnectionPanel.SetHostActive(false);
        StopHouseholdSessionsPolling();
        RetireWebhookOwnership();
        DeactivateDevices();
        DeactivateLoginSessions();
        DeactivateSiloSync();
        DeactivateApiKeys();
        DeactivateConnectApps();
        DeactivateYourData();
        ViewModel.DeactivateTitleArt();
        DeactivateAccountSignIn();
        ++_overlayLoadGeneration;
        _accountPassword.Deactivate();
        _showingSettingsOverview = true;
        _homeSectionAddOwner = null;
        ActiveSettingsSection = null;
        SettingsSectionChanged?.Invoke("");
        SettingsHeaderSubtitle.Text = AppStrings.Get("web.settings.layout.subtitle");
        SettingsOverviewPanel.Visibility = Visibility.Visible;
        SettingsLayoutGrid.Visibility = Visibility.Collapsed;
        SettingsHeaderGrid.Visibility = Visibility.Visible;
        SettingsAllSettingsButton.Visibility = Visibility.Collapsed;
        SettingsSearchBox_TextChanged(SettingsSearchBox, null!);
        ReflowSettingsShell();
        WatchTextSize();
    }

    private void ShowSettingsDetail(Button button)
    {
        if (button.Tag is "WebhookSync" && !WebhookAvailable) { ShowSettingsOverview(); return; }
        if (button.Tag is "ApiKeys" && !_apiKeysListed) { ShowSettingsOverview(); return; }
        if ((button.Tag is "Account" or "Profiles" or "Sessions") && !_canManageProfiles || button.Tag is "Requests" && !_requestsAvailable) { ShowSettingsOverview(); return; }
        _showingSettingsOverview = false;
        SettingsHeaderSubtitle.Text = AppStrings.Get("web.settings.layout.subtitle");
        SettingsOverviewPanel.Visibility = Visibility.Collapsed;
        SettingsLayoutGrid.Visibility = Visibility.Visible;
        SettingsAllSettingsButton.Visibility = SettingsViewportWidth < 1024
            ? Visibility.Visible
            : Visibility.Collapsed;
        Tab_Click(button, new RoutedEventArgs());
        SettingsHeaderGrid.Visibility = SettingsViewportWidth < 1024 ? Visibility.Collapsed : Visibility.Visible;
        SettingsContentPanel.MaxWidth = button.Tag is "Devices" ? double.PositiveInfinity : 1120;
        ReflowSettingsRows(SettingsContentPanel, SettingsViewportWidth < 768);
        ReflowSettingsShell();
    }

    private void SettingsOverviewCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && ResolveSettingsTabButton(tag) is Button target)
            ShowSettingsDetail(target);
    }

    private void SettingsCurrentProfile_Click(object sender, RoutedEventArgs e)
        => App.Services.GetRequiredService<NavigationService>().Navigate<ProfileSelectPage>();

    private void SettingsAllSettings_Click(object sender, RoutedEventArgs e) => ShowSettingsOverview();

    private void SettingsSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (SettingsSearchBox is null || SettingsSearchStatus is null)
            return;

        // Any text, spaces included, gets the clear button.
        if (ClearSettingsSearchButton is not null)
            ClearSettingsSearchButton.Visibility = SettingsSearchBox.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        var query = SettingsSearchBox.Text.Trim();
        var tokens = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (_showingSettingsOverview)
        {
            foreach (var entry in _settingsOverviewCards)
                entry.Button.Visibility = tokens.Length == 0 || tokens.All(token =>
                    entry.SearchText.Contains(token, StringComparison.OrdinalIgnoreCase))
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            foreach (var section in _settingsOverviewCards.Select(entry => entry.Section).Distinct())
                section.Visibility = _settingsOverviewCards.Any(entry =>
                    ReferenceEquals(entry.Section, section) && entry.Button.Visibility == Visibility.Visible)
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            ReflowSettingsDirectory();
            var overviewMatches = _settingsOverviewCards.Count(entry => entry.Button.Visibility == Visibility.Visible);
            SettingsSearchStatus.Text = tokens.Length == 0
                ? "Press Ctrl+K to search"
                : overviewMatches == 0 ? AppStrings.Get("web.settings.search.noMatches") : SettingsMatchCount(overviewMatches);
            return;
        }
        var entries = new (Button Button, string SearchText)[]
        {
            (PlaybackTab, "playback quality language skipping video spoken metadata auto skip intros credits recaps auto play next up show next up episodes seek rewind fast-forward audiobook intervals"),
            (SubtitlesTab, "subtitles subtitle language behavior forced captions font size family color outline background opacity position preview brightness hdr dolby vision"),
            (InterfaceTab, "navigation cards menu poster size card title year artwork primary menu title art logo clearlogo apply all devices"),
            (AccessibilityTab, "accessibility readability contrast motion transparency text size weight high contrast preview date time format clock"),
            (HomeScreenTab, "home screen sections layout rows continue watching next up recently added library order scope reset"),
            (TitlePagesTab, "title pages title art logo theme music loop spoilers blur unwatched episode descriptions advisory age"),
            (PersonalizeTab, "personalize taste profile recommendations ratings likes dislikes refine"),
            (RequestsTab, "requests watchlist automatic titles request preference"),
            (LibrariesTab, "libraries library visibility access disabled order playback preferences spoken subtitle forced remember"),
            (ImportTab, "history import emby jellyfin plex watched mapping sync fetched matched unmatched progress skipped"),
            (WebhookSyncTab, "webhook sync plex emby jellyfin intake progress watched connections deliveries server url token"),
            (WatchProvidersTab, "watch providers simkl import export scrobble favorites history progress removals"),
            (DevicesTab, "your devices device tv phone tablet browser this device forget hdr dolby vision frame rate fill screen audio subtitle sync offset profile launch remember ask who's watching"),
            (NotificationsSettingsTab, "notifications new episodes email discord browser push webhooks per episode alerts digest url"),
            (ConnectAppsTab, "connect apps silo jellyfin compatible infuse swiftfin jellycon findroid sign in login server address username password pin"),
            (ApiKeysTab, "api keys key token script automation export sync websocket create revoke scopes"),
            (ProfilesTab, "profiles profile names pin access rules primary household library create delete"),
            (AccountPasswordTab, "account password credential sign in security"),
            (YourDataTab, "your data export import profile backup transfer history ratings favorites collections preferences"),
            (SessionsTab, "signed-in sessions active client device last seen sign out revoke security"),
        };

        var matches = 0;
        foreach (var entry in entries)
        {
            if (ReferenceEquals(entry.Button, WebhookSyncTab) && !WebhookAvailable) { entry.Button.Visibility = Visibility.Collapsed; continue; }
            if (ReferenceEquals(entry.Button, ApiKeysTab) && !_apiKeysListed) { entry.Button.Visibility = Visibility.Collapsed; continue; }
            if ((ReferenceEquals(entry.Button, ProfilesTab) || ReferenceEquals(entry.Button, AccountPasswordTab) || ReferenceEquals(entry.Button, SessionsTab)) && !_canManageProfiles || ReferenceEquals(entry.Button, RequestsTab) && !_requestsAvailable)
            {
                entry.Button.Visibility = Visibility.Collapsed;
                continue;
            }
            // The tab's displayed (localized) label joins its stable English terms.
            var searchText = (entry.Button.Content is Panel { Children: var parts } ? string.Join(" ", parts.OfType<TextBlock>().Select(part => part.Text)) : "") + " " + entry.SearchText;
            var visible = tokens.Length == 0 || tokens.All(token =>
                searchText.Contains(token, StringComparison.OrdinalIgnoreCase));
            entry.Button.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            if (visible) matches++;
        }

        PlaybackNavGroup.Visibility = new[] { PlaybackTab, SubtitlesTab, DevicesTab }
            .Any(button => button.Visibility == Visibility.Visible)
            ? Visibility.Visible : Visibility.Collapsed;
        AppearanceNavGroup.Visibility = new[] { InterfaceTab, TitlePagesTab, AccessibilityTab }
            .Any(button => button.Visibility == Visibility.Visible) ? Visibility.Visible : Visibility.Collapsed;
        HomeDiscoveryNavGroup.Visibility = new[] { HomeScreenTab, PersonalizeTab, LibrariesTab, RequestsTab }
            .Any(button => button.Visibility == Visibility.Visible) ? Visibility.Visible : Visibility.Collapsed;
        ConnectionsNavGroup.Visibility = new[] { ConnectAppsTab, ApiKeysTab, WatchProvidersTab, WebhookSyncTab, ImportTab }
            .Any(button => button.Visibility == Visibility.Visible)
            ? Visibility.Visible : Visibility.Collapsed;
        AccountNavGroup.Visibility = new[] { SessionsTab, AccountPasswordTab, ProfilesTab, NotificationsSettingsTab, YourDataTab }
            .Any(button => button.Visibility == Visibility.Visible)
            ? Visibility.Visible : Visibility.Collapsed;

        var availableSettingsCount = _canManageProfiles ? entries.Length : entries.Length - 1;
        SettingsSearchStatus.Text = tokens.Length == 0
            ? "Press Ctrl+K to search"
            : matches == 0 ? AppStrings.Get("web.settings.search.noMatches") : SettingsMatchCount(matches);
    }

    private sealed record SettingsOverviewCard(Button Button, FrameworkElement Section, string SearchText);

    private void Tab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button clickedButton || clickedButton.Tag is not string tag)
            return;

        if (tag == "WebhookSync" && !WebhookAvailable) { ShowSettingsOverview(); return; }

        if (tag == "CardOverlays") { SelectSettingsSection("Interface"); return; }
        var tabs = new[] { InterfaceTab, PlaybackTab, LibrariesTab, SubtitlesTab, HomeScreenTab, TitlePagesTab, CardOverlaysTab, PersonalizeTab, RequestsTab, ImportTab, WebhookSyncTab, WatchProvidersTab, DevicesTab, NotificationsSettingsTab, ConnectAppsTab, ApiKeysTab, ProfilesTab, AccountPasswordTab, AccessibilityTab, PluginsTab, YourDataTab, SessionsTab };
        DeactivateSiloSync();
        foreach (var tab in tabs)
        {
            tab.Style = (Style)Resources["InactiveTabStyle"];
        }

        clickedButton.Style = (Style)Resources["ActiveTabStyle"];

        AccountPasswordPanel.Visibility = tag == "Account" ? Visibility.Visible : Visibility.Collapsed;
        if (tag == "Account") { _ = _accountPassword.LoadAsync(); _ = LoadAccountSignInAsync(); _ = LoadSiloSyncAsync(false); }
        else { _accountPassword.Deactivate(); DeactivateAccountSignIn(); }
        if (tag != "Interface") ++_overlayLoadGeneration;
        InterfacePanel.Visibility = tag == "Interface" ? Visibility.Visible : Visibility.Collapsed;
        PlaybackPanel.Visibility = tag == "Playback" ? Visibility.Visible : Visibility.Collapsed;
        PlaybackConnectionPanel.SetHostActive(tag == "Playback");
        if (tag == "Playback") _ = LoadLiveTvSettingsAsync();
        else CancelLiveTvSettingsRead();
        LibrariesPanel.Visibility = tag == "Libraries" ? Visibility.Visible : Visibility.Collapsed;
        SubtitlesPanel.Visibility = tag == "Subtitles" ? Visibility.Visible : Visibility.Collapsed;
        HomeScreenPanel.Visibility = tag == "HomeScreen" ? Visibility.Visible : Visibility.Collapsed;
        CardOverlaysPanel.Visibility = tag == "Interface" ? Visibility.Visible : Visibility.Collapsed;
        TitlePagesPanel.Visibility = tag == "TitlePages" ? Visibility.Visible : Visibility.Collapsed;
        if (tag != ActiveSettingsSection) _homeSectionAddOwner = null;
        ActiveSettingsSection = tag;
        if (tag != "WatchProviders") _watchProviderRead?.Cancel();
        if (tag is "Playback" or "Subtitles")
        {
            if (_pageInitialized && !_selectingInitialSettingsSection) _ = RefreshPlaybackSectionAsync(tag);
        }
        else _playbackSectionRefresh?.Cancel();
        SettingsSectionChanged?.Invoke(tag);
        PersonalizePanel.Visibility = tag == "Personalize" ? Visibility.Visible : Visibility.Collapsed;
        RequestsPanel.Visibility = tag == "Requests" ? Visibility.Visible : Visibility.Collapsed;
        ImportPanel.Visibility = tag == "Import" ? Visibility.Visible : Visibility.Collapsed;
        PluginsPanel.Visibility = tag == "Plugins" ? Visibility.Visible : Visibility.Collapsed;
        ProfilesPanel.Visibility = tag == "Profiles" ? Visibility.Visible : Visibility.Collapsed;
        WebhookSyncPanel.Visibility = tag == "WebhookSync" ? Visibility.Visible : Visibility.Collapsed;
        WatchProvidersPanel.Visibility = tag == "WatchProviders" ? Visibility.Visible : Visibility.Collapsed;
        NotificationsSettingsPanel.Visibility = tag == "NotificationsSettings" ? Visibility.Visible : Visibility.Collapsed;
        DevicesPanel.Visibility = tag == "Devices" ? Visibility.Visible : Visibility.Collapsed;
        if (tag != "Devices") DeactivateDevices();
        ConnectAppsPanel.Visibility = tag == "ConnectApps" ? Visibility.Visible : Visibility.Collapsed;
        if (tag != "ConnectApps") DeactivateConnectApps();
        AccessibilityPanel.Visibility = tag == "Accessibility" ? Visibility.Visible : Visibility.Collapsed;
        if (tag == "Accessibility") ActivateAppLanguageSettings();
        YourDataPanel.Visibility = tag == "YourData" ? Visibility.Visible : Visibility.Collapsed;
        if (tag != "YourData") DeactivateYourData();
        SessionsPanel.Visibility = tag == "Sessions" ? Visibility.Visible : Visibility.Collapsed;
        if (tag != "Sessions") DeactivateLoginSessions();
        ApiKeysPanel.Visibility = tag == "ApiKeys" ? Visibility.Visible : Visibility.Collapsed;
        if (tag != "ApiKeys") DeactivateApiKeys();
        if (tag != "WebhookSync") RetireWebhookOwnership();
        if (tag != "Profiles") StopHouseholdSessionsPolling();

        if (tag == "Interface")
        {
            _ = LoadInterfaceCustomizationAsync();
            _ = LoadCardOverlaySettingsAsync();
        }
        if (tag == "TitlePages") _ = ViewModel.LoadTitleArtAsync();
        else ViewModel.DeactivateTitleArt();
        if (tag == "Profiles") _ = OpenProfilesAsync();

        if (tag == "YourData")
        {
            _ = LoadYourDataAsync();
        }
        else if (tag == "Sessions")
        {
            _ = LoadSessionsAsync();
            _ = LoadSiloSyncAsync(true);
        }
        else if (tag == "ApiKeys")
        {
            _ = LoadApiKeysAsync();
        }
        else if (tag == "WebhookSync")
        {
            _ = LoadWebhookConnectionsAsync();
        }
        else if (tag == "HomeScreen")
        {
            _ = ViewModel.LoadHomeSectionsCommand.ExecuteAsync(null);
        }
        else if (tag == "Import")
        {
            _ = EnsureImportTabLoadedAsync();
        }
        else if (tag == "Plugins")
        {
            _ = ViewModel.LoadPluginSettingsCommand.ExecuteAsync(null);
        }
        else if (tag == "WatchProviders")
        {
            _ = LoadWatchProvidersAsync();
        }
        else if (tag == "CardOverlays")
        {
            _ = LoadCardOverlaySettingsAsync();
        }
        else if (tag == "Personalize")
        {
            _ = LoadPersonalizeSummaryAsync();
            // The WebUI reads the picker's first page from here (official #6451).
            if (App.Services.GetService<SiloPlayer.Core.Api.RecommendationsApi>() is { } recommendations)
                SiloPlayer.ViewModels.TasteSeedReads.Prefetch(recommendations);
        }
        else if (tag == "Requests") { _ = LoadRequestPreferenceAsync(); }
        else if (tag == "Devices")
        {
            _ = LoadDevicesAsync();
        }
        else if (tag == "ConnectApps")
        {
            _ = LoadConnectAppsAsync();
        }
        else if (tag == "NotificationsSettings" && NotificationsSettingsHost.Content is null)
        {
            NotificationsSettingsHost.Content = new global::SiloPlayer.Controls.NotificationSettingsControl();
        }
        WatchTextSize();
    }

    private TextSizeWatch? _textSize;

    /// <summary>Rows a section builds after it is shown take the app's text size too (<see cref="TextSizeWatch"/>).</summary>
    private void WatchTextSize()
    {
        var visit = _settingsVisit;
        // After the section switch has finished laying out, and not for a visit that has ended by then.
        DispatcherQueue.TryEnqueue(() =>
        {
            if (visit == _settingsVisit)
                (_textSize ??= new TextSizeWatch(DispatcherQueue))
                    .Start(App.Services.GetService<AccessibilityService>(), _showingSettingsOverview ? SettingsOverviewPanel : SettingsContentPanel, newOnly: true);
        });
    }

    private async Task RefreshPlaybackSectionAsync(string section)
    {
        _playbackSectionRefresh?.Cancel();
        using var refresh = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        _playbackSectionRefresh = refresh;
        var acquired = false;
        try
        {
            await _playbackSectionRefreshGate.WaitAsync(refresh.Token);
            acquired = true;
            await ViewModel.RefreshPlaybackSettingsSectionAsync(section == "Subtitles", refresh.Token);
            if (refresh.IsCancellationRequested || ActiveSettingsSection != section) return;
            SyncComboBoxes();
            if (section == "Subtitles") SyncSubtitleAppearanceControls();
            else
            {
                _suppressEvents = true;
                try { AudioPassthroughToggle.IsOn = App.Services.GetRequiredService<SettingsService>().Load().AudioBitstreamPassthrough; }
                finally { _suppressEvents = false; }
                await InitializeRtxUpscalingSettingAsync();
            }
        }
        catch (OperationCanceledException) when (refresh.IsCancellationRequested) { }
        finally
        {
            if (acquired) _playbackSectionRefreshGate.Release();
            if (ReferenceEquals(_playbackSectionRefresh, refresh)) _playbackSectionRefresh = null;
        }
    }

    private sealed record InterfaceMenuChoice(string Label, PrimaryMenuItem Item)
    {
        public override string ToString() => Label;
    }

    private async Task LoadInterfaceCustomizationAsync()
    {
        var loadGeneration = ++_interfaceLoadGeneration;
        var ownerApi = App.Services.GetRequiredService<SettingsApi>();
        var ownerContext = ownerApi.CaptureContext();
        InterfaceControls.IsHitTestVisible = false;
        InterfaceControls.Opacity = 0.55;
        InterfaceStatusCard.Visibility = Visibility.Visible;
        InterfaceStatusTitle.Text = "Checking server support…";
        InterfaceStatusText.Text = "Loading the current desktop navigation and card layout.";
        try
        {
            await _uiCustomizationService.RefreshAsync();
            if (loadGeneration != _interfaceLoadGeneration || !ownerApi.IsCurrentContext(ownerContext)) return;
            if (_uiCustomizationService.IsUnavailable)
            {
                ShowInterfaceUnavailable(
                    "Customization unavailable",
                    "Saved navigation and card settings could not be loaded. Editing stays disabled to protect your existing choices.");
                return;
            }
            if (!_uiCustomizationService.IsSupported)
            {
                ShowInterfaceUnavailable(
                    "Server upgrade required",
                    "This server does not support synchronized navigation and card customization yet.");
                return;
            }

            InterfaceStatusCard.Visibility = Visibility.Collapsed;
            InterfaceControls.IsHitTestVisible = true;
            InterfaceControls.Opacity = 1;
            _interfaceMenuDraft.Clear();
            _interfaceMenuDraft.AddRange(
                (_uiCustomizationService.PrimaryMenu?.Items ?? UICustomizationService.DefaultDesktopMenu())
                .Select(item => item.Clone()));
            _interfaceMenuDirty = false;
            SyncInterfaceControls();
        }
        catch (Exception ex)
        {
            if (loadGeneration != _interfaceLoadGeneration || !ownerApi.IsCurrentContext(ownerContext)) return;
            ShowInterfaceUnavailable("Customization unavailable", ex.DisplayMessage());
        }
        finally
        {
            if (loadGeneration == _interfaceLoadGeneration && !ownerApi.IsCurrentContext(ownerContext))
                ShowInterfaceUnavailable(
                    "Customization changed",
                    "Your session or permissions changed while loading. Reopen Interface to load the current settings.");
        }
    }

    private void ShowInterfaceUnavailable(string title, string message)
    {
        InterfaceStatusCard.Visibility = Visibility.Visible;
        InterfaceStatusTitle.Text = title;
        InterfaceStatusText.Text = message;
        InterfaceControls.IsHitTestVisible = false;
        InterfaceControls.Opacity = 0.55;
    }

    private void SyncInterfaceControls()
    {
        var presentation = _uiCustomizationService.CardPresentation;
        _suppressInterfaceEvents = true;
        SelectComboBoxByTag(InterfacePosterSizeCombo, presentation.PosterSize);
        _suppressInterfaceEvents = false;
        BuildInterfaceRadioChoices(InterfacePosterSizeChoices, InterfacePosterSizeCombo);

        var cardDeviceOverride = string.Equals(
            _uiCustomizationService.CardPresentationSource,
            "profile_device",
            StringComparison.OrdinalIgnoreCase);
        var menuDeviceOverride = string.Equals(
            _uiCustomizationService.PrimaryMenuSource,
            "profile_device",
            StringComparison.OrdinalIgnoreCase);
        InterfaceCardDeviceOverrideNotice.Visibility = cardDeviceOverride ? Visibility.Visible : Visibility.Collapsed;
        InterfaceMenuDeviceOverrideNotice.Visibility = menuDeviceOverride ? Visibility.Visible : Visibility.Collapsed;
        InterfacePosterSizeCombo.IsEnabled = !cardDeviceOverride;
        SetSettingsEnabled(InterfacePosterSizeChoices, !cardDeviceOverride);

        BuildInterfaceCardPreview();
        BuildInterfacePrimaryMenu();
        BuildInterfaceAddMenuChoices();
        InterfacePrimaryMenuHost.IsHitTestVisible = !menuDeviceOverride;
        InterfacePrimaryMenuHost.Opacity = menuDeviceOverride ? 0.55 : 1;
        InterfaceAddMenuCombo.IsEnabled = !menuDeviceOverride;
        SaveInterfaceMenuButton.IsEnabled = _interfaceMenuDirty && !menuDeviceOverride;
        ResetDesktopCardLayoutButton.Visibility = string.Equals(
            _uiCustomizationService.CardPresentationSource,
            "profile_client",
            StringComparison.OrdinalIgnoreCase)
                ? Visibility.Visible
                : Visibility.Collapsed;
    }


    private async void InterfaceCardOption_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshingInlineChoices) return;
        if (_suppressInterfaceEvents ||
            InterfacePosterSizeCombo.SelectedItem is not ComboBoxItem { Tag: string posterSize })
            return;
        await SaveInterfaceCardPresentationAsync(new CardPresentation
        {
            PosterSize = posterSize,
            Caption = "title_metadata",
        });
    }

    private async Task SaveInterfaceCardPresentationAsync(CardPresentation presentation)
    {
        var ownerApi = App.Services.GetRequiredService<SettingsApi>();
        var ownerContext = ownerApi.CaptureContext();
        var loadGeneration = _interfaceLoadGeneration;
        InterfaceControls.IsHitTestVisible = false;
        try
        {
            var committed = await _uiCustomizationService.SaveCardPresentationAsync(presentation);
            if (!committed || !IsLoaded || !ownerApi.IsCurrentContext(ownerContext)) return;
            SyncInterfaceControls();
            App.Services.GetRequiredService<ToastService>().Success("Desktop card layout saved");
        }
        catch (Exception ex)
        {
            if (!IsLoaded || !ownerApi.IsCurrentContext(ownerContext)) return;
            App.Services.GetRequiredService<ToastService>().Error(ex, $"Could not save card layout: {ex.DisplayMessage()}");
        }
        finally
        {
            if (IsLoaded && loadGeneration == _interfaceLoadGeneration && ownerApi.IsCurrentContext(ownerContext))
                InterfaceControls.IsHitTestVisible = true;
        }
    }

    private async void ResetDesktopCardLayout_Click(object sender, RoutedEventArgs e)
    {
        var ownerApi = App.Services.GetRequiredService<SettingsApi>();
        var ownerContext = ownerApi.CaptureContext();
        try
        {
            var committed = await _uiCustomizationService.ResetCardPresentationAsync();
            if (!committed || !IsLoaded || !ownerApi.IsCurrentContext(ownerContext)) return;
            SyncInterfaceControls();
            App.Services.GetRequiredService<ToastService>().Success("Desktop card layout reset");
        }
        catch (Exception ex)
        {
            if (!IsLoaded || !ownerApi.IsCurrentContext(ownerContext)) return;
            App.Services.GetRequiredService<ToastService>().Error(ex, $"Could not reset card layout: {ex.DisplayMessage()}");
        }
    }

    private async void ClearInterfaceCardDeviceOverride_Click(object sender, RoutedEventArgs e)
    {
        await ClearInterfaceDeviceOverrideAsync(UICustomizationSettingKeys.CardPresentation, "Card layout");
    }

    private async void ClearInterfaceMenuDeviceOverride_Click(object sender, RoutedEventArgs e)
    {
        await ClearInterfaceDeviceOverrideAsync(UICustomizationSettingKeys.PrimaryMenu, "Navigation");
    }

    private async Task ClearInterfaceDeviceOverrideAsync(string key, string label)
    {
        var ownerApi = App.Services.GetRequiredService<SettingsApi>();
        var ownerContext = ownerApi.CaptureContext();
        try
        {
            if (!await _uiCustomizationService.ClearDeviceOverrideAsync(key)) return;
            if (!ownerApi.IsCurrentContext(ownerContext)) return;
            if (key == UICustomizationSettingKeys.PrimaryMenu)
            {
                _interfaceMenuDraft.Clear();
                _interfaceMenuDraft.AddRange(
                    (_uiCustomizationService.PrimaryMenu?.Items ?? UICustomizationService.DefaultDesktopMenu())
                    .Select(item => item.Clone()));
                _interfaceMenuDirty = false;
            }
            SyncInterfaceControls();
            App.Services.GetRequiredService<ToastService>().Success($"{label} now follows the desktop-family preference");
        }
        catch (Exception ex)
        {
            if (!ownerApi.IsCurrentContext(ownerContext)) return;
            App.Services.GetRequiredService<ToastService>().Error(ex, $"Could not clear {label.ToLowerInvariant()}: {ex.DisplayMessage()}");
        }
    }


    private void BuildInterfaceCardPreview()
    {
        var presentation = _uiCustomizationService.CardPresentation;
        NavigationPreviewPoster.Width = presentation.PosterSize switch { "compact" => 146, "large" => 218, _ => 178 };
        NavigationPreviewPoster.Height = NavigationPreviewPoster.Width * 1.5;
        NavigationPreviewCaption.Visibility = Visibility.Visible;
        NavigationPreviewYear.Visibility = Visibility.Visible;
    }

    private void BuildInterfacePrimaryMenu()
    {
        InterfacePrimaryMenuHost.Children.Clear();
        for (var index = 0; index < _interfaceMenuDraft.Count; index++)
        {
            var item = _interfaceMenuDraft[index];
            var row = new Grid { ColumnSpacing = 8, Padding = new Thickness(10, 7, 8, 7), Tag = item };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(new TextBlock
            {
                Text = (index + 1).ToString(),
                Foreground = (Brush)Application.Current.Resources["TertiaryTextBrush"],
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            });
            var label = new TextBlock
            {
                Text = InterfaceMenuLabel(item),
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(label, 1);
            row.Children.Add(label);

            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
            actions.Children.Add(CreateInterfaceMenuAction("\uE74A", L("web.settings.interface.moveUp", $"Move {label.Text} up", Args(("label", label.Text))), index, -1, index == 0));
            actions.Children.Add(CreateInterfaceMenuAction("\uE74B", L("web.settings.interface.moveDown", $"Move {label.Text} down", Args(("label", label.Text))), index, 1, index == _interfaceMenuDraft.Count - 1));
            var home = item.Type == "builtin" && item.Destination == "home";
            actions.Children.Add(CreateInterfaceMenuAction("\uE74D", home ? L("web.settings.interface.homeNotRemovable", "Home cannot be removed") : L("web.settings.interface.remove", $"Remove {label.Text}", Args(("label", label.Text))), index, 0, home));
            Grid.SetColumn(actions, 2);
            row.Children.Add(actions);

            InterfacePrimaryMenuHost.Children.Add(new Border
            {
                Background = (Brush)Application.Current.Resources["CardBackgroundBrush"],
                BorderBrush = (Brush)Application.Current.Resources["BorderBrush"],
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Child = row,
            });
        }
        TextSizeWatch.Rebuilt(InterfacePrimaryMenuHost);
    }

    private Button CreateInterfaceMenuAction(string glyph, string name, int index, int direction, bool disabled)
    {
        var button = new Button
        {
            Content = new FontIcon { Glyph = glyph, FontSize = 14 },
            Width = 34,
            Height = 34,
            Padding = new Thickness(0),
            IsEnabled = !disabled,
            Tag = (index, direction),
        };
        AutomationProperties.SetName(button, name);
        button.Click += InterfaceMenuAction_Click;
        return button;
    }

    private void InterfaceMenuAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ValueTuple<int, int> action }) return;
        var (index, direction) = action;
        if (index < 0 || index >= _interfaceMenuDraft.Count) return;
        if (direction == 0)
        {
            _interfaceMenuDraft.RemoveAt(index);
        }
        else
        {
            var target = index + direction;
            if (target < 0 || target >= _interfaceMenuDraft.Count) return;
            (_interfaceMenuDraft[index], _interfaceMenuDraft[target]) =
                (_interfaceMenuDraft[target], _interfaceMenuDraft[index]);
        }
        _interfaceMenuDirty = true;
        SyncInterfaceControls();
    }

    private void BuildInterfaceAddMenuChoices()
    {
        InterfaceAddMenuCombo.Items.Clear();
        var current = _interfaceMenuDraft.Select(item => item.SemanticKey).ToHashSet(StringComparer.Ordinal);
        var candidates = new List<PrimaryMenuItem>
        {
            PrimaryMenuItem.Builtin("for_you"),
            PrimaryMenuItem.Builtin("calendar"),
        };
        candidates.AddRange(ViewModel.LibraryCards.Select(card => new PrimaryMenuItem
        {
            Type = "library",
            LibraryId = card.LibraryId,
            Label = card.LibraryName,
        }));
        candidates.AddRange(_uiCustomizationService.Shortcuts.Items.Select(item => item.Clone()));

        foreach (var item in candidates
                     .Where(item => !current.Contains(item.SemanticKey))
                     .DistinctBy(item => item.SemanticKey, StringComparer.Ordinal))
        {
            InterfaceAddMenuCombo.Items.Add(new ComboBoxItem
            {
                Content = InterfaceMenuLabel(item),
                Tag = new InterfaceMenuChoice(InterfaceMenuLabel(item), item),
            });
        }
        InterfaceAddMenuCombo.SelectedItem = null;
    }

    private void AddInterfaceMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (InterfaceAddMenuCombo.SelectedItem is not ComboBoxItem { Tag: InterfaceMenuChoice choice }) return;
        if (_interfaceMenuDraft.Count >= 64) return;
        _interfaceMenuDraft.Add(choice.Item.Clone());
        _interfaceMenuDirty = true;
        SyncInterfaceControls();
    }

    private async void SaveInterfaceMenu_Click(object sender, RoutedEventArgs e)
    {
        var ownerApi = App.Services.GetRequiredService<SettingsApi>();
        var ownerContext = ownerApi.CaptureContext();
        try
        {
            if (!await _uiCustomizationService.SavePrimaryMenuAsync(_interfaceMenuDraft)) return;
            if (!ownerApi.IsCurrentContext(ownerContext)) return;
            _interfaceMenuDirty = false;
            SyncInterfaceControls();
            App.Services.GetRequiredService<ToastService>().Success("Desktop navigation saved");
        }
        catch (Exception ex)
        {
            if (!ownerApi.IsCurrentContext(ownerContext)) return;
            App.Services.GetRequiredService<ToastService>().Error(ex, $"Could not save navigation: {ex.DisplayMessage()}");
        }
    }

    private async void ResetInterfaceMenu_Click(object sender, RoutedEventArgs e)
    {
        var ownerApi = App.Services.GetRequiredService<SettingsApi>();
        var ownerContext = ownerApi.CaptureContext();
        try
        {
            if (!await _uiCustomizationService.ResetPrimaryMenuAsync()) return;
            if (!ownerApi.IsCurrentContext(ownerContext)) return;
            _interfaceMenuDraft.Clear();
            _interfaceMenuDraft.AddRange(UICustomizationService.DefaultDesktopMenu());
            _interfaceMenuDirty = false;
            SyncInterfaceControls();
            App.Services.GetRequiredService<ToastService>().Success("Desktop navigation reset");
        }
        catch (Exception ex)
        {
            if (!ownerApi.IsCurrentContext(ownerContext)) return;
            App.Services.GetRequiredService<ToastService>().Error(ex, $"Could not reset navigation: {ex.DisplayMessage()}");
        }
    }

    private static string InterfaceMenuLabel(PrimaryMenuItem item) => item.Type switch
    {
        "builtin" when item.Destination == "home" => L("web.settings.interface.builtin.home", "Home"),
        "builtin" when item.Destination == "for_you" => L("web.settings.interface.builtin.forYou", "For You"),
        "builtin" when item.Destination == "calendar" => L("web.settings.interface.builtin.calendar", "Calendar"),
        "builtin" => item.Destination ?? "Destination",
        "library" => L("web.settings.interface.menuLibrary", $"{item.Label} · Library", Args(("name", item.Label))),
        "section" => PinMenuDescription(item, "web.settings.interface.menuSection", "Section"),
        "collection" => PinMenuDescription(item, "web.settings.interface.menuCollection", "Collection"),
        _ => item.Label ?? "Destination",
    };

    private static string PinMenuDescription(PrimaryMenuItem item, string key, string kind)
    {
        var title = App.MainWindowInstance?.ResolveMenuPinLabel(item) ?? item.Label ?? "";
        return L(key, $"{title} · {kind}", Args(("name", title)));
    }

    public void RefreshInterfacePinLabels()
    {
        if (!IsLoaded) return;
        foreach (var border in InterfacePrimaryMenuHost.Children.OfType<Border>())
        {
            if (border.Child is not Grid { Tag: PrimaryMenuItem item } row || item.Type is not ("section" or "collection")) continue;
            var label = row.Children.OfType<TextBlock>().Last();
            label.Text = InterfaceMenuLabel(item);
            var actions = row.Children.OfType<StackPanel>().Single().Children.OfType<Button>().ToArray();
            AutomationProperties.SetName(actions[0], L("web.settings.interface.moveUp", $"Move {label.Text} up", Args(("label", label.Text))));
            AutomationProperties.SetName(actions[1], L("web.settings.interface.moveDown", $"Move {label.Text} down", Args(("label", label.Text))));
            AutomationProperties.SetName(actions[2], L("web.settings.interface.remove", $"Remove {label.Text}", Args(("label", label.Text))));
        }
    }

    private async Task LoadPersonalizeSummaryAsync()
    {
        _ = LoadNotInterestedAsync();
        try
        {
            var favorites = await App.Services.GetRequiredService<CatalogApi>().GetFavoritesAsync();
            var count = favorites.Items.Count;
            PersonalizeFavoritesText.Text = count switch
            {
                0 => L("web.settings.personalize.noFavorites", "You haven't favorited anything yet."),
                _ => L("web.settings.personalize.favoriteCount", count == 1 ? "1 favorite is shaping your recommendations." : $"{count:N0} favorites are shaping your recommendations.",
                    Args(("count", count), ("count_text", Count(count)))),
            };
        }
        catch
        {
            PersonalizeFavoritesText.Text = "Favorite count is unavailable.";
        }
    }

    private async Task LoadRequestPreferenceAsync()
    {
        const string key = "requests.watchlist_auto_request";
        var generation = ++_requestSettingGeneration;
        var client = App.Services.GetRequiredService<SiloApiClient>();
        var context = client.CaptureContext();
        WatchlistAutoRequestToggle.Visibility = Visibility.Collapsed;
        WatchlistRequestSettingStatus.Text = "Loading request preference…";
        try
        {
            var api = App.Services.GetRequiredService<SettingsApi>();
            var capabilities = await api.GetContractCapabilitiesAsync();
            if (generation != _requestSettingGeneration || !client.IsCurrentContext(context)) return;
            if (capabilities.Revision < 15) { WatchlistRequestSettingStatus.Text = "This server doesn't support the watchlist request preference yet."; return; }
            var status = await App.Services.GetRequiredService<RequestsApi>().GetStatusAsync();
            var effective = await api.GetContractEffectiveSettingsAsync([key]);
            if (generation != _requestSettingGeneration || !client.IsCurrentContext(context)) return;
            var entry = effective.Settings.FirstOrDefault(setting => setting.Key == key);
            var value = entry?.Value.ValueKind != JsonValueKind.False;
            _requestSettingContext = context;
            _suppressRequestSetting = true;
            WatchlistAutoRequestToggle.IsOn = value;
            _suppressRequestSetting = false;
            WatchlistAutoRequestToggle.IsEnabled = true;
            var show = App.Services.GetRequiredService<RequestsApi>().ProfileRequestsAllowed && RequestViewerPolicy.ShowAutoRequestControl(status, value);
            WatchlistAutoRequestToggle.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            WatchlistRequestSettingStatus.Text = show ? "" : status.RequestsEnabled ? "Automatic watchlist requests are unavailable for this profile or server." : L("web.settings.requests.disabledOnServer", "Requests are turned off on this server.");
        }
        catch (Exception ex) { if (generation == _requestSettingGeneration && client.IsCurrentContext(context)) WatchlistRequestSettingStatus.Text = $"Couldn't load request preference: {ex.DisplayMessage()}"; }
    }

    private async void WatchlistAutoRequestToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressRequestSetting || !WatchlistAutoRequestToggle.IsEnabled) return;
        var client = App.Services.GetRequiredService<SiloApiClient>();
        var context = _requestSettingContext;
        if (!client.IsCurrentContext(context) || !App.Services.GetRequiredService<RequestsApi>().SubmissionAllowed) return;
        var enabled = WatchlistAutoRequestToggle.IsOn;
        WatchlistAutoRequestToggle.IsEnabled = false;
        try
        {
            var api = App.Services.GetRequiredService<SettingsApi>();
            if (enabled)
            {
                try { await api.DeleteContractSettingValueAsync("requests.watchlist_auto_request", "profile", profileId: context.ProfileId); }
                catch (ApiException ex) when (ex.StatusCode == 404) { }
            }
            else await api.SetContractSettingValueAsync("requests.watchlist_auto_request", "profile", false, profileId: context.ProfileId);
            if (client.IsCurrentContext(context))
            {
                App.Services.GetRequiredService<RequestsApi>().InvalidateStatus();
                await LoadRequestPreferenceAsync();
            }
        }
        catch (Exception ex)
        {
            if (!client.IsCurrentContext(context)) return;
            App.Services.GetRequiredService<RequestsApi>().InvalidateStatus();
            _suppressRequestSetting = true; WatchlistAutoRequestToggle.IsOn = !enabled; _suppressRequestSetting = false;
            WatchlistAutoRequestToggle.IsEnabled = true; WatchlistRequestSettingStatus.Text = $"Couldn't save request preference: {ex.DisplayMessage()}";
        }
    }

    private void OpenTasteSeed_Click(object sender, RoutedEventArgs e)
        => Frame.Navigate(typeof(TasteSeedPage), true, PageTransitionHelper.ForPageChange());

    private async void StartFeatureTour_Click(object sender, RoutedEventArgs e)
    {
        StartFeatureTourButton.IsEnabled = false;
        try
        {
            var flow = await App.Services.GetRequiredService<SettingsApi>()
                .GetOnboardingFlowAsync("web");
            var dialog = new FeatureTourDialog(flow) { XamlRoot = XamlRoot };
            await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            App.Services.GetRequiredService<ToastService>()
                .Error(ex, $"Couldn’t start the feature tour: {ex.DisplayMessage()}");
        }
        finally
        {
            StartFeatureTourButton.IsEnabled = true;
        }
    }

    private int _overlayLoadGeneration;
    private bool _restoringOverlays;
    private Button? _restoreOverlayDefaults;
    private IReadOnlySet<string> _overlayShownRatings = new HashSet<string>();
    private bool OverlayOffered(string id) => id switch
    {
        // A server below the badge's settings revision rejects a document that holds it.
        "resolution_hdr_audio" or "availability" => _cardOverlayService.OffersOverlay(id),
        "rating_imdb" or "imdb_top_250" => _overlayShownRatings.Contains("imdb"),
        "rating_tmdb" => _overlayShownRatings.Contains("tmdb"),
        "rating_rt" or "rt_certified_fresh" => _overlayShownRatings.Contains("rt_critic"),
        "rating_rt_audience" => _overlayShownRatings.Contains("rt_audience"),
        _ => true
    };
    private async Task LoadCardOverlaySettingsAsync()
    {
        if (_restoringOverlays) return;
        var generation = ++_overlayLoadGeneration;
        var client = App.Services.GetRequiredService<SiloApiClient>(); var context = client.CaptureContext();
        // The draft belongs to the profile; reconnect catch-up retires only the request context.
        var draftOwner = client.CaptureIdentityContext();
        try
        {
            await _cardOverlayService.LoadForSettingsAsync();
            var catalog = App.Services.GetRequiredService<CatalogApi>();
            IReadOnlySet<string> shown;
            try { shown = await catalog.GetShownRatingSourcesAsync(); }
            catch { shown = catalog.CachedShownRatingSources; }
            if (generation != _overlayLoadGeneration || !client.IsCurrentContext(context) || !_cardOverlayService.IsLoadedFor(draftOwner)) return;
            _overlayShownRatings = shown;
            _cardOverlayDraft = _cardOverlayService.GetDocument();
            _customOverlayDraft = _cardOverlayService.CanEditCustomOverlays ? _cardOverlayService.CustomPreferences : null;
            _cardOverlayDraftOwner = draftOwner;
            CardOverlaysDisabledBanner.Visibility = _cardOverlayService.Enabled
                ? Visibility.Collapsed
                : Visibility.Visible;
            var editable = _cardOverlayService.Enabled && _cardOverlayService.ProfileBadgesEnabled && _cardOverlayService.OverlayDocumentAvailable;
            CardOverlaysContentHost.Opacity = editable ? 1 : 0.5;
            CardOverlaysContentHost.IsHitTestVisible = editable;
            BuildCardOverlayGeneralControls();
            OverlayRequestedPreviewButton.Visibility = _requestsAvailable ? Visibility.Visible : Visibility.Collapsed;
            BuildCardOverlayControls();
            BuildCardOverlayPresetCards();
            UpdateCardOverlayPreview();
            SetSettingsEnabled(CardOverlaysContentHost, editable);
            // Choices that could not be read are not offered for editing: a save would replace them unseen.
            if (_customOverlayGroup is not null && !_cardOverlayService.CanEditCustomOverlays) SetSettingsEnabled(_customOverlayGroup, false);
        }
        catch (Exception ex)
        {
            if (generation == _overlayLoadGeneration && client.IsCurrentContext(context)) ViewModel.ErrorMessage = $"Failed to load card overlays: {ex.DisplayMessage()}";
        }
    }

    private void UpdateRestoreOverlayVisibility()
    {
        if (_restoreOverlayDefaults is not null)
            _restoreOverlayDefaults.Visibility = _cardOverlayService.HasProfileOverride || _cardOverlayService.HasCustomOverride
                ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task RestoreCardOverlaysAsync(ApiIdentityContext owner)
    {
        if (!_cardOverlayService.IsCurrentImageOwner(owner) || !IsCurrentCardOverlayDraft()) return;
        _restoringOverlays = true;
        ++_overlayLoadGeneration;
        // Cancel the delays, not dispatched PUTs. The service drains those before deleting.
        Interlocked.Exchange(ref _overlaySaveCts, null)?.Cancel();
        Interlocked.Exchange(ref _customOverlaySaveCts, null)?.Cancel();
        SetSettingsEnabled(CardOverlaysGeneralHost, false);
        SetSettingsEnabled(CardOverlaysContentHost, false);
        _cardOverlayDraft = null;
        _customOverlayDraft = null;
        string? error = null;
        try { await _cardOverlayService.RestoreServerDefaultsAsync(owner); }
        catch (Exception ex) { error = $"Couldn't restore all badge settings: {ex.DisplayMessage()}"; }
        finally { _restoringOverlays = false; }
        // Even a failed second DELETE leaves the built-in document cleared.
        if (!_cardOverlayService.IsCurrentImageOwner(owner)) return;
        await LoadCardOverlaySettingsAsync();
        if (error is not null && _cardOverlayService.IsCurrentImageOwner(owner)) ViewModel.ErrorMessage = error;
    }

    private void BuildCardOverlayGeneralControls()
    {
        CardOverlaysGeneralHost.Children.Clear();
        var general = CreateSettingsGroup("General", "Override the server defaults for this profile.");
        var body = (StackPanel)general.Child;
        var api = App.Services.GetRequiredService<SettingsApi>();
        var actionRow = SettingsRow(L("settingsManifest.ui.card_quick_actions.label", "Card quick actions"), "Choose the favorite and watched shortcuts shown for this profile.", out var actions);
        var mode = new ComboBox { Width = 190, IsEnabled = _cardOverlayService.QuickActionsEnabled };
        foreach (var (value, label) in new[] { ("both", "Favorite and watched"), ("favorites", "Favorite only"), ("watched", "Watched only") }) mode.Items.Add(new ComboBoxItem { Content = label, Tag = value });
        SelectComboBoxByTag(mode, _cardOverlayService.QuickActionMode);
        var enabled = new ToggleSwitch { IsOn = _cardOverlayService.QuickActionsEnabled, OnContent = "", OffContent = "" };
        var badges = new ToggleSwitch { IsOn = _cardOverlayService.ProfileBadgesEnabled, OnContent = "", OffContent = "" };
        async Task SaveAsync(string key, object value)
        {
            SetSettingsEnabled(general, false);
            try { await api.SetContractSettingValueAsync(key, "profile", value); await _cardOverlayService.RefreshPreferencesAsync(); }
            catch (Exception ex) { ViewModel.ErrorMessage = ex.DisplayMessage(); }
            await LoadCardOverlaySettingsAsync();
        }
        mode.SelectionChanged += async (_, _) => { if (mode.SelectedItem is ComboBoxItem { Tag: string value }) await SaveAsync("ui.card_quick_actions", value); };
        enabled.Toggled += async (_, _) => await SaveAsync("ui.card_quick_actions_enabled", enabled.IsOn);
        badges.Toggled += async (_, _) => await SaveAsync("ui.card_overlays_enabled", badges.IsOn);
        actions.Children.Add(mode); actions.Children.Add(enabled); body.Children.Add(actionRow);
        var badgeRow = SettingsRow("Card overlay badges", "Show overlay badges on media cards for this profile.", out var badgeControl);
        badgeControl.Children.Add(badges); body.Children.Add(badgeRow);
        var afterBadges = body.Children.Count;
        _restoreOverlayDefaults = new Button { Content = "Restore default server settings", HorizontalAlignment = HorizontalAlignment.Left };
        UpdateRestoreOverlayVisibility();
        _restoreOverlayDefaults.Click += async (_, _) =>
        {
            var owner = _cardOverlayDraftOwner ?? _cardOverlayService.CaptureImageOwner();
            if (!IsCurrentCardOverlayDraft()) return;
            if (!await ConfirmAsync("Restore default server settings", "Discard your badge customizations and follow the server defaults again, including later administrator changes?")) return;
            await RestoreCardOverlaysAsync(owner);
        };
        body.Children.Add(_restoreOverlayDefaults);
        if (!_cardOverlayService.OverlayDocumentAvailable || (_cardOverlayService.SupportsCustomOverlays && !_cardOverlayService.CanEditCustomOverlays && _cardOverlayService.CustomOverlays.Count == 0))
            body.Children.Add(SecondaryText("Couldn't load all badge settings. Reopen this page to retry."));
        if (!_cardOverlayService.GeneralPreferencesAvailable)
        {
            body.Children.Add(SecondaryText("These controls need a compatible server and successfully loaded profile settings. Reopen this page to retry."));
            SetSettingsEnabled(general, false);
        }
        // The watch-status corner is available even when the server or profile turns badges off.
        if (_cardOverlayService.SupportsUnstartedCounts || _cardOverlayService.CountsReadFailed)
            body.Children.Insert(afterBadges, BuildUnstartedCountsRow(api));
        CardOverlaysGeneralHost.Children.Add(general);
    }

    private ApiIdentityContext? _savingUnstartedCounts;
    private event Action? UnstartedSaveFinished;

    private Grid BuildUnstartedCountsRow(SettingsApi api)
    {
        var owner = api.CaptureIdentityContext();
        var generation = _overlayLoadGeneration;
        var label = L("settingsManifest.ui.card_unstarted_episode_counts.label", "Episode counts on unstarted shows");
        var description = L("settingsManifest.ui.card_unstarted_episode_counts.description",
            "Show how many episodes a series or season has on its poster before you start watching it.");
        var row = SettingsRow(label, description, out var controls);
        var detail = (TextBlock)((StackPanel)row.Children[0]).Children[1];
        var toggle = new ToggleSwitch { OnContent = "", OffContent = "" };
        AutomationProperties.SetName(toggle, label);
        AutomationProperties.SetAutomationId(toggle, "CardUnstartedEpisodeCounts");
        var binding = false;
        bool Current() => generation == _overlayLoadGeneration && IsCurrentCardOverlayDraft() &&
            _cardOverlayService.IsCurrentImageOwner(owner);
        void Render()
        {
            var value = _cardOverlayService.UnstartedCounts;
            row.Visibility = Current() && _cardOverlayService.SupportsUnstartedCounts ? Visibility.Visible : Visibility.Collapsed;
            detail.Text = _cardOverlayService.CountsReadFailed
                ? L("web.settings.cardOverlay.unstartedCountsLoadFailed", "Couldn't load this setting. Refresh the page to try again.")
                : description;
            if (value is not bool known) { controls.Children.Clear(); return; }
            binding = true;
            toggle.IsOn = known;
            toggle.IsEnabled = _savingUnstartedCounts != owner;
            if (controls.Children.Count == 0) controls.Children.Add(toggle);
            binding = false;
        }
        void Refresh() => row.DispatcherQueue.TryEnqueue(() => { if (row.IsLoaded) Render(); });
        row.Loaded += (_, _) =>
        {
            _cardOverlayService.Changed -= Refresh;
            _cardOverlayService.Changed += Refresh;
            UnstartedSaveFinished -= Refresh;
            UnstartedSaveFinished += Refresh;
            Render();
        };
        row.Unloaded += (_, _) =>
        {
            if (row.IsLoaded) return;
            _cardOverlayService.Changed -= Refresh;
            UnstartedSaveFinished -= Refresh;
        };
        toggle.Toggled += async (_, _) =>
        {
            if (binding || !row.IsLoaded || !Current() || _savingUnstartedCounts == owner ||
                _cardOverlayService.UnstartedCounts is not bool known || known == toggle.IsOn) return;
            _savingUnstartedCounts = owner;
            toggle.IsEnabled = false;
            try
            {
                await _cardOverlayService.SaveUnstartedCountsAsync(owner, toggle.IsOn);
            }
            catch (Exception ex)
            {
                if (Current() && row.IsLoaded) ViewModel.ErrorMessage = ex.DisplayMessage();
            }
            finally
            {
                if (_savingUnstartedCounts == owner) _savingUnstartedCounts = null;
                UnstartedSaveFinished?.Invoke();
            }
        };
        Render();
        return row;
    }

    private static readonly (string Title, string Description, string[] Ids)[] OverlayGroups =
    [
        ("Technical", "Video, audio, format, and release details.",
            ["resolution", "hdr", "resolution_hdr", "resolution_hdr_audio", "audio", "audio_channels", "video_codec", "container", "aspect_ratio", "release_type", "edition", "multi_audio", "multi_sub"]),
        ("Ratings", "IMDb, TMDB, Rotten Tomatoes, and age-rating badges.",
            ["rating_imdb", "rating_tmdb", "rating_rt", "rating_rt_audience", "content_rating", "advisory_age"]),
        ("Metadata", "Year, runtime, language, studio, and network context.",
            ["year", "runtime", "original_language", "studio", "network"]),
        ("Ribbons", "Show status, awards, and chart recognition.",
            ["show_status", "request_status", "availability"]),
    ];

    private static (string Label, string? Value)[] OverlayAccentOptions =>
    [
        (L("web.settings.cardOverlay.colorDefault", "Default"), null), (L("web.settings.overlays.accent.gold", "Gold"), "#f5c518"), (L("web.settings.overlays.accent.tomato", "Tomato"), "#fa320a"),
        (L("web.settings.overlays.accent.orange", "Orange"), "#f97316"), (L("web.settings.overlays.accent.amber", "Amber"), "#f59e0b"), (L("web.settings.overlays.accent.emerald", "Emerald"), "#10b981"),
        (L("web.settings.overlays.accent.cyan", "Cyan"), "#06b6d4"), (L("web.settings.overlays.accent.blue", "Blue"), "#3b82f6"), (L("web.settings.overlays.accent.indigo", "Indigo"), "#6366f1"),
        (L("web.settings.overlays.accent.violet", "Violet"), "#8b5cf6"), (L("web.settings.overlays.accent.pink", "Pink"), "#ec4899"), (L("web.settings.overlays.accent.slate", "Slate"), "#64748b"), (L("web.settings.overlays.accent.white", "White"), "#ffffff"),
    ];

    private void BuildCardOverlayControls()
    {
        CardOverlayControlsContainer.Children.Clear();
        if (_cardOverlayDraft is null) return;

        var definitions = OverlayRegistry.All.ToDictionary(def => def.Id, StringComparer.Ordinal);
        foreach (var group in OverlayGroups)
        {
            var card = new Border { Style = (Style)Resources["SettingsGroupStyle"] };
            var stack = new StackPanel { Spacing = 0 };
            stack.Children.Add(new TextBlock { Text = group.Title, FontSize = 18, FontWeight = FontWeights.SemiBold });
            stack.Children.Add(new TextBlock
            {
                Text = group.Description,
                FontSize = 12,
                Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
                Margin = new Thickness(0, 3, 0, 12),
            });

            foreach (var id in group.Ids)
            {
                if (!OverlayOffered(id)) continue;
                if (id == "request_status" && _cardOverlayService.ManifestRevision < 15) continue;
                if (id == "advisory_age" && _cardOverlayService.ManifestRevision < 13) continue;
                if (!definitions.TryGetValue(id, out var def) || !_cardOverlayDraft.Items.TryGetValue(id, out var config))
                    continue;
                if (stack.Children.Count > 2)
                    stack.Children.Add(new Border { Style = (Style)Resources["SettingsSeparator"] });
                stack.Children.Add(BuildCardOverlayRow(def, config));
            }
            card.Child = stack;
            CardOverlayControlsContainer.Children.Add(card);
        }
        if (BuildCustomOverlayGroup() is { } custom) CardOverlayControlsContainer.Children.Add(custom);
    }

    private void CardOverlaySectionTab_Click(object sender, RoutedEventArgs e)
    {
        var showStyle = sender is Button { Tag: "style" };
        CardOverlayControlsContainer.Visibility = showStyle ? Visibility.Collapsed : Visibility.Visible;
        CardOverlayStylePanel.Visibility = showStyle ? Visibility.Visible : Visibility.Collapsed;
        CardOverlayOverlaysTab.Style = (Style)Resources[showStyle ? "InactiveTabStyle" : "ActiveTabStyle"];
        CardOverlayStyleTab.Style = (Style)Resources[showStyle ? "ActiveTabStyle" : "InactiveTabStyle"];
    }

    private void OverlayPreviewVariant_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string variant }) return;
        _cardOverlayPreviewVariant = variant;
        OverlayMoviePreviewButton.Style = (Style)Resources[variant == "movie" ? "ActiveTabStyle" : "InactiveTabStyle"];
        OverlayShowPreviewButton.Style = (Style)Resources[variant == "show" ? "ActiveTabStyle" : "InactiveTabStyle"];
        OverlayRequestedPreviewButton.Style = (Style)Resources[variant == "requested" ? "ActiveTabStyle" : "InactiveTabStyle"];
        UpdateCardOverlayPreview();
    }

    private FrameworkElement BuildCardOverlayRow(OverlayDef definition, OverlayItemConfig initial)
    {
        var badgeKey = Regex.Replace(definition.Id, "_([a-z])", match => match.Groups[1].Value.ToUpperInvariant());
        var badgeLabel = definition.Id == "availability" ? L("web.settings.overlays.badge.availability.label", definition.Label)
            : L($"web.settings.overlays.badge.{badgeKey}.label", definition.Label);
        var suppressed = initial.Enabled && _cardOverlayDraft is not null &&
            _cardOverlayService.SuppressesStandalone(definition.Id, _cardOverlayDraft.Items);
        var hint = suppressed
            ? "Hidden while a combined badge is enabled."
            : OverlayAvailabilityNote(definition.Id);
        return BuildBadgeRow(new(definition.Id, badgeLabel, OverlaySupportsIcon(definition.Id), OverlaySupportsValueImages(definition.Id),
            () => _cardOverlayDraft?.Items.GetValueOrDefault(definition.Id), config => UpdateCardOverlayItem(definition.Id, config)),
            OverlayDescription(definition.Id), hint, initial);
    }

    private FrameworkElement BuildBadgeRow(BadgeEdit edit, string? description, string? hint, OverlayItemConfig initial)
    {
        var grid = new Grid { ColumnSpacing = 16 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var label = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        label.Children.Add(new TextBlock { Text = edit.Label, FontSize = 14, FontWeight = FontWeights.Medium, TextWrapping = TextWrapping.Wrap });
        if (!string.IsNullOrWhiteSpace(description))
        {
            label.Children.Add(new TextBlock
            {
                Text = description,
                FontSize = 11,
                Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
                TextWrapping = TextWrapping.Wrap,
            });
        }
        if (!string.IsNullOrWhiteSpace(hint))
        {
            label.Children.Add(new TextBlock
            {
                Text = hint,
                FontSize = 11,
                FontStyle = Windows.UI.Text.FontStyle.Italic,
                Foreground = (Brush)Application.Current.Resources["TertiaryTextBrush"],
                TextWrapping = TextWrapping.Wrap,
            });
        }
        grid.Children.Add(label);

        var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        var adjust = BuildBadgeAdjust(edit);
        adjust.Visibility = initial.Enabled ? Visibility.Visible : Visibility.Collapsed;
        var enabled = new ToggleSwitch { IsOn = initial.Enabled, OnContent = "", OffContent = "", MinWidth = 0 };
        AutomationProperties.SetName(enabled, edit.Label);
        enabled.Toggled += (_, _) =>
        {
            if (edit.Read() is not { } current || current.Enabled == enabled.IsOn) return;
            edit.Write(current with { Enabled = enabled.IsOn });
            // A reload or an owner change can make the row read-only while it is mounted.
            enabled.IsOn = edit.Read()?.Enabled ?? current.Enabled;
            adjust.Visibility = enabled.IsOn ? Visibility.Visible : Visibility.Collapsed;
        };
        controls.Children.Add(adjust);
        controls.Children.Add(enabled);
        Grid.SetColumn(controls, 1);
        grid.Children.Add(controls);
        return grid;
    }

    private void UpdateCardOverlayItem(string id, OverlayItemConfig config)
    {
        if (_cardOverlayDraft is null || !IsCurrentCardOverlayDraft()) return;
        if (!_cardOverlayDraft.Items.TryGetValue(id, out var current) || current == config) return;
        var items = _cardOverlayDraft.Items.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        items[id] = config;
        _cardOverlayDraft = _cardOverlayDraft with { Items = items };
        if (current.Enabled != config.Enabled && id is ("resolution_hdr" or "resolution_hdr_audio")) BuildCardOverlayControls();
        UpdateCardOverlayPreview();
        ScheduleCardOverlaySave();
    }

    private static bool OverlaySupportsIcon(string id) => id is not
        ("year" or "container" or "release_type" or "edition" or "rating_imdb" or "rating_tmdb" or "rating_rt" or "rating_rt_audience");

    private static bool OverlaySupportsValueImages(string id) => id is "resolution" or "hdr" or "resolution_hdr" or "resolution_hdr_audio" or "audio" or "audio_channels" or "video_codec"
        or "container" or "aspect_ratio" or "release_type" or "edition" or "content_rating" or "original_language" or "studio" or "network" or "show_status";

    private static readonly (string Id, string Label, string Description)[] CardOverlayPresets =
    [
        ("minimal", L("web.settings.overlays.preset.minimal.label", "Minimal"), L("web.settings.overlays.preset.minimal.description", "Near-invisible. Tiny text, no background.")),
        ("classic", L("web.settings.overlays.preset.classic.label", "Classic"), L("web.settings.overlays.preset.classic.description", "Semi-transparent dark pill with a white border. The default.")),
        ("vibrant", L("web.settings.overlays.preset.vibrant.label", "Vibrant"), L("web.settings.overlays.preset.vibrant.description", "Opaque, accent-colored badges. High contrast.")),
        ("pill", L("web.settings.overlays.preset.pill.label", "Pill"), L("web.settings.overlays.preset.pill.description", "Larger pill with more padding. Works well with icons.")),
        ("square", L("web.settings.overlays.preset.square.label", "Square"), L("web.settings.overlays.preset.square.description", "Blocky, high-density. Plex-inspired.")),
        ("plate", L("web.settings.overlays.preset.plate.label", "Plate"), L("web.settings.overlays.preset.plate.description", "Large plates with rating source chips.")),
        ("band", L("web.settings.overlays.preset.band.label", "Edge band"), L("web.settings.overlays.preset.band.description", "Whole marks on a shared edge scrim.")),
    ];

    private void BuildCardOverlayPresetCards()
    {
        CardOverlayPresetHost.Children.Clear();
        if (_cardOverlayDraft is null) return;
        BuildAdvancedOverlayLook();
        foreach (var preset in CardOverlayPresets.Where(preset => _cardOverlayService.AdvancedAvailable || preset.Id is not "plate" and not "band"))
        {
            var active = string.Equals(_cardOverlayDraft.Preset, preset.Id, StringComparison.Ordinal);
            var sampleConfig = new OverlayItemConfig(true, OverlayPosition.TopLeft,
                preset.Id == "vibrant" ? "#f5c518" : null);
            var content = new StackPanel { Spacing = 7 };
            var preview = new Border
            {
                Height = 48,
                CornerRadius = new CornerRadius(10),
                Background = new LinearGradientBrush
                {
                    StartPoint = new Windows.Foundation.Point(0, 0),
                    EndPoint = new Windows.Foundation.Point(1, 1),
                    GradientStops =
                    {
                        new GradientStop { Color = ColorHelper.FromArgb(255, 51, 65, 85), Offset = 0 },
                        new GradientStop { Color = ColorHelper.FromArgb(255, 15, 23, 42), Offset = 1 },
                    },
                },
                Child = global::SiloPlayer.Controls.PosterCard.BuildBadge("4K", "resolution", sampleConfig, preset.Id),
            };
            content.Children.Add(preview);
            content.Children.Add(new TextBlock { Text = preset.Label, FontSize = 14, FontWeight = FontWeights.SemiBold });
            content.Children.Add(new TextBlock
            {
                Text = preset.Description,
                FontSize = 12,
                Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
                TextWrapping = TextWrapping.Wrap,
            });
            var card = new Button
            {
                Width = 172,
                MinHeight = 124,
                Padding = new Thickness(12),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Top,
                Background = active
                    ? (Brush)Application.Current.Resources["AccentBackgroundBrush"]
                    : new SolidColorBrush(Colors.Transparent),
                BorderBrush = (Brush)Application.Current.Resources[active ? "AccentMarkBrush" : "BorderBrush"],
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Content = content,
                Tag = preset.Id,
            };
            card.Click += (_, _) => SetCardOverlayPreset(preset.Id);
            CardOverlayPresetHost.Children.Add(card);
        }
    }

    private void SetCardOverlayPreset(string preset)
    {
        if (_cardOverlayDraft is null || !IsCurrentCardOverlayDraft() || _cardOverlayDraft.Preset == preset) return;
        _cardOverlayDraft = _cardOverlayDraft with { Preset = preset };
        BuildCardOverlayControls();
        BuildCardOverlayPresetCards();
        UpdateCardOverlayPreview();
        ScheduleCardOverlaySave();
    }

    private void ScheduleCardOverlaySave()
    {
        if (_cardOverlayDraft is null) return;
        var owner = _cardOverlayDraftOwner ?? _cardOverlayService.CaptureImageOwner();
        if (!_cardOverlayService.IsCurrentImageOwner(owner)) return;
        var snapshot = _cardOverlayDraft;
        var cts = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _overlaySaveCts, cts);
        previous?.Cancel();
        previous?.Dispose();
        _overlaySaveTask = SaveCardOverlayAfterDelayAsync(snapshot, cts, owner, _overlaySaveTask);
    }

    private async Task SaveCardOverlayAfterDelayAsync(CardOverlayPrefs snapshot, CancellationTokenSource ownerCts, ApiIdentityContext owner, Task previousSave)
    {
        try
        {
            // A successful built-in PUT advances the load generation. Start the next save only afterwards.
            await Task.WhenAll(previousSave, Task.Delay(250, ownerCts.Token));
            if (!ReferenceEquals(_overlaySaveCts, ownerCts) || !_cardOverlayService.IsCurrentImageOwner(owner)) return;
            await _cardOverlayService.SaveAsync(snapshot);
            if (_cardOverlayService.IsCurrentImageOwner(owner) && !_restoringOverlays) UpdateRestoreOverlayVisibility();
            if (ReferenceEquals(_overlaySaveCts, ownerCts)) ViewModel.StatusMessage = "Setting saved";
        }
        catch (OperationCanceledException) when (ownerCts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (ReferenceEquals(_overlaySaveCts, ownerCts)) ViewModel.ErrorMessage = ex.DisplayMessage();
        }
        finally
        {
            Interlocked.CompareExchange(ref _overlaySaveCts, null, ownerCts);
            ownerCts.Dispose();
        }
    }

    private global::SiloPlayer.Controls.CardBadgeHosts? _cardPreviewHosts;
    private ApiIdentityContext? _cardOverlayDraftOwner;
    private bool IsCurrentCardOverlayDraft() => !_restoringOverlays && (_cardOverlayDraftOwner is not { } owner || _cardOverlayService.IsCurrentImageOwner(owner));
    private void UpdateCardOverlayPreview()
    {
        if (_cardOverlayDraft is null || !IsCurrentCardOverlayDraft()) return;
        _cardPreviewHosts ??= new(OverlayPreviewTopLeft, OverlayPreviewTopRight, OverlayPreviewBottomLeft, OverlayPreviewBottomRight, OverlayPreviewLeftEdge, OverlayPreviewRightEdge);
        var data = new OverlayData
        {
            Resolution = "2160p", Hdr = "DV HDR10", Audio = "Atmos", AudioChannels = "7.1", VideoCodec = "H.265", Container = "MKV", AspectRatio = "2.39:1",
            ReleaseType = "REMUX", Edition = "Director's Cut", MultiAudio = true, MultiSub = true,
            RatingImdb = 8.7, RatingTmdb = 8.4, RatingRtCritic = 96, RatingRtAudience = 92,
            ContentRating = _cardOverlayPreviewVariant == "movie" ? "PG-13" : "TV-MA", Year = _cardOverlayPreviewVariant == "show" ? 2024 : 2026,
            Runtime = _cardOverlayPreviewVariant == "show" ? 47 * 60 : 118 * 60, OriginalLanguage = "en", Studio = "Studio",
            Network = _cardOverlayPreviewVariant == "show" ? "Network" : null, ShowStatus = _cardOverlayPreviewVariant == "show" ? "Returning" : null,
            // The WebUI's show sample: two of three seasons complete.
            AvailabilityHave = _cardOverlayPreviewVariant == "show" ? 2 : null, AvailabilityTotal = _cardOverlayPreviewVariant == "show" ? 3 : null,
        };
        // The download sample, with its bar, as both of the web's previews show it.
        if (_cardOverlayPreviewVariant == "requested") data = global::SiloPlayer.Controls.AdminAppearanceOverlayEditor.Sample("requested");
        var layer = (Grid)NavigationPreviewPoster.Child;
        var border = NavigationPreviewPoster.BorderThickness;
        var width = layer.ActualWidth > 0 ? layer.ActualWidth
            : NavigationPreviewPoster.Width - border.Left - border.Right - layer.Margin.Left - layer.Margin.Right;
        var geometry = CardOverlayGeometry.ForPoster(width, _cardOverlayDraft.Preset);
        OverlayPreviewWatch.Update(global::SiloPlayer.Controls.AdminAppearanceOverlayEditor.PreviewWatchState(_cardOverlayPreviewVariant), geometry, borderInset: 0);
        var downloading = _cardOverlayPreviewVariant == "requested" && _cardOverlayDraft.Items.TryGetValue("request_status", out var status) && status.Enabled;
        OverlayPreviewDownload.Visibility = downloading ? Visibility.Visible : Visibility.Collapsed;
        global::SiloPlayer.Controls.CardBadgeHosts.ArrangePreview(
            [OverlayPreviewTopLeft, OverlayPreviewTopRight, OverlayPreviewBottomLeft, OverlayPreviewBottomRight, OverlayPreviewLeftEdge, OverlayPreviewRightEdge],
            OverlayPreviewWatch, geometry, width, downloading, _cardOverlayService.ManifestRevision < 25);
        var scale = geometry.Scale;
        _cardPreviewHosts.Show(global::SiloPlayer.Controls.CardBadgeHosts.ForData(data, _cardOverlayService, scale, _cardOverlayDraft)
            .Where(badge => OverlayOffered(badge.OverlayId)).ToArray());
    }

    private static string OverlayDescription(string id) => id switch
    {
        "resolution" => L("web.settings.overlays.badge.resolution.description", "Video resolution (4K, 1080p, 720p, etc.)"),
        "hdr" => L("web.settings.overlays.badge.hdr.description", "Dynamic range format (HDR10, DV, HLG)"),
        "resolution_hdr" => "Single badge combining resolution and dynamic range (e.g. \"4K DV\", \"1080p HDR\")",
        "resolution_hdr_audio" => "Single badge combining resolution, dynamic range, and audio (e.g. \"4K DV Atmos\")",
        "audio" => L("web.settings.overlays.badge.audio.description", "Audio codec (Atmos, DTS-HD, TrueHD, etc.)"),
        "audio_channels" => L("web.settings.overlays.badge.audioChannels.description", "Channel layout (Stereo, 5.1, 7.1)"),
        "video_codec" => L("web.settings.overlays.badge.videoCodec.description", "Video codec (H.264, H.265, AV1)"),
        "container" => L("web.settings.overlays.badge.container.description", "File container (MKV, MP4, etc.)"),
        "aspect_ratio" => L("web.settings.overlays.badge.aspectRatio.description", "Display aspect ratio (16:9, 2.39:1, etc.)"),
        "release_type" => L("web.settings.overlays.badge.releaseType.description", "Source format (REMUX, BluRay, WEB-DL, etc.)"),
        "edition" => L("web.settings.overlays.badge.edition.description", "Edition label from the best available media version"),
        "multi_audio" => L("web.settings.overlays.badge.multiAudio.description", "Shown when the file has audio in 2+ languages"),
        "multi_sub" => L("web.settings.overlays.badge.multiSub.description", "Shown when the file has any subtitle track"),
        "rating_imdb" => L("web.settings.overlays.badge.ratingImdb.description", "IMDb score out of 10"),
        "rating_tmdb" => L("web.settings.overlays.badge.ratingTmdb.description", "TMDB score out of 10"),
        "rating_rt" => "Rotten Tomatoes critic score",
        "rating_rt_audience" => "Rotten Tomatoes audience score",
        "content_rating" => L("web.settings.overlays.badge.contentRating.description", "Content rating (PG-13, TV-MA, R, etc.)"),
        "year" => L("web.settings.overlays.badge.year.description", "Release year"),
        "runtime" => L("web.settings.overlays.badge.runtime.description", "Item runtime in hours and minutes"),
        "original_language" => L("web.settings.overlays.badge.originalLanguage.description", "Original language of the content"),
        "studio" => L("web.settings.overlays.badge.studio.description", "Primary production studio (movies)"),
        "network" => L("web.settings.overlays.badge.network.description", "Primary network (series)"),
        "show_status" => L("web.settings.overlays.badge.showStatus.description", "Series lifecycle: Returning, Ended, Cancelled"),
        "availability" => L("web.settings.overlays.badge.availability.description", "Complete seasons on a series, or episodes in the library on a season"),
        _ => "Poster card badge.",
    };

    private static string? OverlayAvailabilityNote(string id) => id == "show_status"
        ? L("web.settings.overlays.badge.showStatus.availabilityNote", "Populated by metadata plugins (TMDB/TVDB updates pending)")
        : null;

    private void BuildDateTimeFormatControls()
    {
        BuildFormatButtons(DateFormatButtons,
        [
            ("auto", "Auto (Windows)"), ("DD/MM/YYYY", "DD/MM/YYYY"),
            ("MM/DD/YYYY", "MM/DD/YYYY"), ("YYYY-MM-DD", "YYYY-MM-DD")
        ], ViewModel.DateFormat, async value => await ViewModel.SetDateFormatAsync(value));
        BuildFormatButtons(TimeFormatButtons,
        [
            ("auto", "Auto (Windows)"), ("12h", "12-hour"), ("24h", "24-hour")
        ], ViewModel.TimeFormat, async value => await ViewModel.SetTimeFormatAsync(value));
        UpdateDateTimePreview();
    }

    private void BuildFormatButtons(StackPanel panel, IReadOnlyList<(string Value, string Label)> choices,
        string selected, Func<string, Task> save)
    {
        panel.Children.Clear();
        foreach (var choice in choices)
        {
            var button = new Button
            {
                Content = choice.Label,
                Tag = choice.Value,
                Style = (Style)Application.Current.Resources[choice.Value == selected ? "AccentButtonStyle" : "SecondaryButtonStyle"],
                Padding = new Thickness(12, 6, 12, 6)
            };
            button.Click += async (_, _) =>
            {
                await save(choice.Value);
                BuildDateTimeFormatControls();
            };
            panel.Children.Add(button);
        }
    }

    private void UpdateDateTimePreview()
    {
        var now = DateTimeOffset.Now;
        DateTimePreviewText.Text = L("web.settings.accessibility.dateTimePreview", $"Preview: {DateTimeDisplay.FormatDate(now)} · {DateTimeDisplay.FormatDate(now, medium: true)} · {DateTimeDisplay.FormatTime(now)}",
            Args(("short", DateTimeDisplay.FormatDate(now)), ("medium", DateTimeDisplay.FormatDate(now, medium: true)), ("time", DateTimeDisplay.FormatTime(now))));
    }

    // ===== Library cards =====
    private void LibraryCards_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        RebuildLibraryCards();
        RebuildHomeScopeOptions();
    }

    private void RebuildHomeScopeOptions()
    {
        var selected = ViewModel.SelectedScope;
        HomeScopeComboBox.Items.Clear();
        HomeScopeComboBox.Items.Add(new ComboBoxItem { Content = "Home", Tag = "home" });
        foreach (var library in ViewModel.LibraryCards.Where(library => library.IsEnabled))
            HomeScopeComboBox.Items.Add(new ComboBoxItem { Content = library.LibraryName, Tag = $"library:{library.LibraryId}" });
        HomeScopeComboBox.SelectedItem = HomeScopeComboBox.Items.OfType<ComboBoxItem>().FirstOrDefault(i => Equals(i.Tag, selected)) ?? HomeScopeComboBox.Items[0];
    }

    private async void HomeScopeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshingInlineChoices) return;
        if (HomeScopeComboBox.SelectedItem is not ComboBoxItem { Tag: string scope } || scope == ViewModel.SelectedScope) return;
        if (ViewModel.IsSavingHomeSections)
        {
            HomeScopeComboBox.SelectedItem = HomeScopeComboBox.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, ViewModel.SelectedScope));
            return;
        }
        ViewModel.SelectedScope = scope;
        await ViewModel.LoadHomeSectionsCommand.ExecuteAsync(null);
    }

    private void RebuildLibraryCards()
    {
        LibraryCardsContainer.Children.Clear();

        if (ViewModel.LibraryCards.Count == 0)
        {
            var emptyText = new TextBlock
            {
                Text = L("web.settings.library.empty", "No libraries are available for this account right now."),
                Style = (Style)Application.Current.Resources["SecondaryTextStyle"],
                Margin = new Thickness(0, 8, 0, 0),
            };
            LibraryCardsContainer.Children.Add(emptyText);
            LibraryVisibilitySummary.Visibility = Visibility.Collapsed;
            return;
        }

        if (!ViewModel.HasSelectedProfile)
        {
            LibraryCardsContainer.Children.Add(new TextBlock
            {
                Text = L("web.settings.library.noProfile", "Choose a profile to manage libraries."),
                Style = (Style)Application.Current.Resources["SecondaryTextStyle"],
                Margin = new Thickness(0, 8, 0, 0),
            });
            LibraryVisibilitySummary.Visibility = Visibility.Collapsed;
            return;
        }

        LibraryVisibilitySummary.Visibility = Visibility.Visible;

        foreach (var card in ViewModel.LibraryCards)
        {
            LibraryCardsContainer.Children.Add(BuildLibraryCard(card));
        }
    }

    private void ShowLibraryLoadingState()
    {
        LibraryVisibilitySummary.Visibility = Visibility.Collapsed;
        LibraryCardsContainer.Children.Clear();
        LibraryCardsContainer.Children.Add(new TextBlock
        {
            Text = L("web.settings.library.loading", "Loading libraries..."),
            Style = (Style)Application.Current.Resources["SecondaryTextStyle"],
            Margin = new Thickness(0, 8, 0, 0),
        });
    }

    private Border BuildLibraryCard(LibraryCardViewModel vm)
    {
        var cardBorder = new Border
        {
            Background = (Brush)Application.Current.Resources["CardBackgroundBrush"],
            CornerRadius = new CornerRadius(24),
            Padding = new Thickness(20),
            BorderThickness = new Thickness(0),
        };

        var outerStack = new StackPanel { Spacing = 12 };

        // === Row 1: reorder controls, name + badges, visibility toggle ===
        var headerGrid = new Grid();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var dragHandle = new Button
        {
            Content = new FontIcon { Glyph = "\uE700", FontSize = 15 },
            Padding = new Thickness(6),
            MinWidth = 28,
            Margin = new Thickness(0, 0, 10, 0),
            CanDrag = true,
        };
        AutomationProperties.SetName(dragHandle, $"Drag to reorder {vm.LibraryName}");
        ToolTipService.SetToolTip(dragHandle, L("web.settings.library.dragToReorder", "Drag to reorder"));
        dragHandle.DragStarting += (_, args) =>
        {
            args.Data.SetText(vm.LibraryId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            args.Data.RequestedOperation = DataPackageOperation.Move;
        };
        dragHandle.KeyDown += async (_, args) =>
        {
            if (args.Key == Windows.System.VirtualKey.Up)
            {
                args.Handled = true;
                await ViewModel.MoveLibraryAsync(vm.LibraryId, -1);
            }
            else if (args.Key == Windows.System.VirtualKey.Down)
            {
                args.Handled = true;
                await ViewModel.MoveLibraryAsync(vm.LibraryId, 1);
            }
        };
        Grid.SetColumn(dragHandle, 0);
        headerGrid.Children.Add(dragHandle);

        cardBorder.AllowDrop = true;
        cardBorder.DragOver += (_, args) =>
        {
            args.AcceptedOperation = DataPackageOperation.Move;
            args.DragUIOverride.Caption = $"Move before {vm.LibraryName}";
        };
        cardBorder.Drop += async (_, args) =>
        {
            if (!args.DataView.Contains(StandardDataFormats.Text)) return;
            var value = await args.DataView.GetTextAsync();
            if (!int.TryParse(value, out var sourceId) || sourceId == vm.LibraryId) return;
            var targetIndex = ViewModel.LibraryCards.ToList().FindIndex(card => card.LibraryId == vm.LibraryId);
            await ViewModel.MoveLibraryToAsync(sourceId, targetIndex);
        };

        var headerRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };

        headerRow.Children.Add(new TextBlock
        {
            Text = vm.LibraryName,
            Foreground = (Brush)Application.Current.Resources["PrimaryTextBrush"],
            FontWeight = FontWeights.SemiBold,
            FontSize = 14,
            VerticalAlignment = VerticalAlignment.Center,
        });

        // Type badge
        var typeBadge = new Border
        {
            BorderBrush = (Brush)Application.Current.Resources["BorderBrush"],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8, 2, 8, 2),
            VerticalAlignment = VerticalAlignment.Center,
        };
        typeBadge.Child = new TextBlock
        {
            Text = vm.LibraryType,
            Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
            FontSize = 11,
        };
        headerRow.Children.Add(typeBadge);

        // Custom badge
        var customBadge = new Border
        {
            Background = (Brush)Application.Current.Resources["SurfaceBrush"],
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8, 2, 8, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = vm.HasCustomOverrides ? Visibility.Visible : Visibility.Collapsed,
        };
        customBadge.Child = new TextBlock
        {
            Text = "Custom",
            Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
            FontSize = 11,
        };
        headerRow.Children.Add(customBadge);

        vm.PropertyChanged += (s, e) =>
        {
            if (e.PropertyName == nameof(LibraryCardViewModel.HasCustomOverrides))
            {
                customBadge.Visibility = vm.HasCustomOverrides ? Visibility.Visible : Visibility.Collapsed;
            }
        };

        Grid.SetColumn(headerRow, 1);
        headerGrid.Children.Add(headerRow);

        // Visibility toggle
        var togglePanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };

        var visibilityLabel = new TextBlock
        {
            Text = L("web.settings.library.visibleInNavigation", "Visible in navigation"),
            FontSize = 12,
            Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
            VerticalAlignment = VerticalAlignment.Center,
        };
        togglePanel.Children.Add(visibilityLabel);

        var visibilityToggle = new ToggleSwitch
        {
            IsOn = vm.IsEnabled,
            MinWidth = 0,
            MinHeight = 0,
            OnContent = "",
            OffContent = "",
        };
        visibilityToggle.Toggled += (s, e) =>
        {
            vm.IsEnabled = visibilityToggle.IsOn;
            visibilityLabel.Text = L("web.settings.library.visibleInNavigation", "Visible in navigation");
        };
        togglePanel.Children.Add(visibilityToggle);

        Grid.SetColumn(togglePanel, 2);
        headerGrid.Children.Add(togglePanel);

        outerStack.Children.Add(headerGrid);

        // === Row 2: Summary text ===
        var summaryText = new TextBlock
        {
            Text = vm.SummaryText,
            FontSize = 12,
            Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
            TextWrapping = TextWrapping.Wrap,
        };
        vm.PropertyChanged += (s, e) =>
        {
            if (e.PropertyName == nameof(LibraryCardViewModel.SummaryText))
                summaryText.Text = vm.SummaryText;
        };
        outerStack.Children.Add(summaryText);

        // === Row 3: Edit button ===
        var editButton = new Button
        {
            Style = (Style)Application.Current.Resources["GhostButtonStyle"],
            Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
            Padding = new Thickness(0, 4, 0, 4),
            FontSize = 12,
        };
        var editButtonText = new TextBlock();
        UpdateEditButtonText(editButtonText, vm.IsExpanded);
        editButton.Content = editButtonText;

        // === Expandable section ===
        var expandPanel = new StackPanel
        {
            Spacing = 16,
            Visibility = vm.IsExpanded ? Visibility.Visible : Visibility.Collapsed,
            Margin = new Thickness(0, 4, 0, 0),
        };
        expandPanel.Children.Add(new TextBlock
        {
            Text = L("web.settings.library.overridesIntro", "Override your profile's playback defaults for this library. Changes save automatically."),
            FontSize = 12,
            Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
            TextWrapping = TextWrapping.Wrap,
        });

        editButton.Click += (s, e) =>
        {
            vm.ToggleExpandedCommand.Execute(null);
            expandPanel.Visibility = vm.IsExpanded ? Visibility.Visible : Visibility.Collapsed;
            UpdateEditButtonText(editButtonText, vm.IsExpanded);
        };

        outerStack.Children.Add(editButton);

        // --- Spoken language dropdown ---
        StackPanel SpokenLanguageRow() => BuildDropdownRow(
            L("web.settings.library.spokenLanguage", "Spoken language"), AudioLanguageOptions(vm.AudioLanguageRevision), vm.AudioLanguage,
            (tag) => vm.AudioLanguage = tag, languages: true);
        var spokenLanguageIndex = expandPanel.Children.Count;
        expandPanel.Children.Add(SpokenLanguageRow());

        // --- Subtitle language dropdown ---
        expandPanel.Children.Add(BuildDropdownRow(
            L("web.settings.library.subtitleLanguage", "Subtitle language"), SubtitleLanguageOptions, vm.SubtitleLanguage,
            (tag) => vm.SubtitleLanguage = tag, languages: true));

        // --- Subtitle behavior dropdown ---
        expandPanel.Children.Add(BuildDropdownRow(
            L("web.settings.library.subtitleBehavior", "Subtitle behavior"), SubtitleModeOptions, vm.SubtitleMode,
            (tag) => vm.SubtitleMode = tag));

        // --- Forced subtitles dropdown ---
        expandPanel.Children.Add(BuildDropdownRow(
            L("web.settings.library.forcedSubtitles", "Forced subtitles"), ForcedSubtitleOptions, vm.ForcedSubtitles,
            (tag) => vm.ForcedSubtitles = tag));

        // --- Reset button ---
        var resetButton = new Button
        {
            Content = L("web.settings.library.resetToProfileDefaults", "Reset to profile defaults"),
            Style = (Style)Application.Current.Resources["GhostButtonStyle"],
            Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
            FontSize = 12,
            Margin = new Thickness(0, 4, 0, 0),
        };
        resetButton.Click += (s, e) => vm.ResetToDefaultsCommand.Execute(null);

        vm.PropertyChanged += (s, e) =>
        {
            if (e.PropertyName == nameof(LibraryCardViewModel.AudioLanguageRevision))
                expandPanel.Children[spokenLanguageIndex] = SpokenLanguageRow();
            else if (e.PropertyName is nameof(LibraryCardViewModel.AudioLanguage)
                or nameof(LibraryCardViewModel.SubtitleLanguage)
                or nameof(LibraryCardViewModel.SubtitleMode)
                or nameof(LibraryCardViewModel.ForcedSubtitles))
            {
                SyncExpandPanelCombos(expandPanel, vm);
            }
        };

        expandPanel.Children.Add(resetButton);
        outerStack.Children.Add(expandPanel);

        cardBorder.Child = outerStack;
        return cardBorder;
    }

    private static void UpdateEditButtonText(TextBlock textBlock, bool isExpanded)
    {
        textBlock.Text = isExpanded ? "\u25BC " + L("web.settings.library.hideOverrides", "Hide playback overrides") : "\u25B6 " + L("web.settings.library.editOverrides", "Edit playback overrides");
    }

    private StackPanel BuildDropdownRow(string label, (string Tag, string Label)[] options, string currentValue, Action<string> onChanged, bool languages = false)
    {
        var row = new StackPanel { Spacing = 4 };
        row.Children.Add(new TextBlock
        {
            Text = label,
            Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
            FontWeight = FontWeights.Medium,
            FontSize = 12,
        });

        var combo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, MaxWidth = 300 };
        if (languages) ConfigureLanguageCombo(combo,
            options.Any(item => item.Tag == PlaybackAudioLanguage.Original) ? PlaybackAudioLanguage.LibraryTag : null);
        foreach (var (tag, lbl) in options)
        {
            combo.Items.Add(new ComboBoxItem { Content = lbl, Tag = tag });
        }

        SelectComboBoxByTag(combo, currentValue);

        bool ready = false;
        combo.Loaded += (s, e) => ready = true;

        combo.SelectionChanged += (s, e) =>
        {
            if (!ready) return;
            if (combo.SelectedItem is ComboBoxItem item && item.Tag is string tag)
            {
                onChanged(tag);
            }
        };

        row.Children.Add(combo);
        return row;
    }

    private static void SyncExpandPanelCombos(StackPanel expandPanel, LibraryCardViewModel vm)
    {
        string[] values = [vm.AudioLanguage, vm.SubtitleLanguage, vm.SubtitleMode, vm.ForcedSubtitles];
        int idx = 0;
        foreach (var child in expandPanel.Children)
        {
            if (child is StackPanel rowPanel && idx < values.Length)
            {
                foreach (var rowChild in rowPanel.Children)
                {
                    if (rowChild is ComboBox combo)
                    {
                        SelectComboBoxByTag(combo, values[idx]);
                        break;
                    }
                }
                idx++;
            }
        }
    }

    // ===== ComboBox change handlers =====
    private void QualityComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshingInlineChoices) return;
        if (_suppressEvents) return;
        if (QualityComboBox.SelectedItem is ComboBoxItem item && item.Tag is string val)
        {
            ViewModel.QualityPreference = val;
            _ = ViewModel.SaveQualityPreferenceCommand.ExecuteAsync(null);
        }
    }

    private void MaxBitrateComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshingInlineChoices) return;
        if (_suppressEvents) return;
        if (MaxBitrateComboBox.SelectedItem is ComboBoxItem item && item.Tag is string value)
        {
            ViewModel.MaxBitrateKbps = value;
            _ = ViewModel.SaveMaxBitrateKbpsCommand.ExecuteAsync(null);
        }
    }

    private void MeteredQualityComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents || !ViewModel.MeteredQualitySupported) return;
        if (MeteredQualityComboBox.SelectedItem is ComboBoxItem { Tag: string value })
        {
            ViewModel.MeteredQuality = value;
            _ = ViewModel.SaveMeteredQualityCommand.ExecuteAsync(null);
        }
    }

    private void MeteredBitrateComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents || !ViewModel.MeteredQualitySupported) return;
        if (MeteredBitrateComboBox.SelectedItem is ComboBoxItem item)
        {
            ViewModel.MeteredBitrate = item.Tag as string ?? "";
            _ = ViewModel.SaveMeteredBitrateCommand.ExecuteAsync(null);
        }
    }
    private void SpokenLanguageComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        if (SpokenLanguageComboBox.SelectedItem is ComboBoxItem item && item.Tag is string val)
        {
            ViewModel.AudioLanguage = val;
            _ = ViewModel.SaveAudioLanguageCommand.ExecuteAsync(null);
        }
    }

    private void MetadataLanguageComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        if (MetadataLanguageComboBox.SelectedItem is ComboBoxItem item && item.Tag is string value)
        {
            ViewModel.PreferredMetadataLanguage = value;
            _ = ViewModel.SavePreferredMetadataLanguageCommand.ExecuteAsync(null);
        }
    }

    private void SubtitleLanguageComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        if (SubtitleLanguageComboBox.SelectedItem is ComboBoxItem item && item.Tag is string val)
        {
            ViewModel.SubtitleLanguage = val;
            _ = ViewModel.SaveSubtitleLanguageCommand.ExecuteAsync(null);
        }
    }

    private void SubtitleModeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshingInlineChoices) return;
        if (_suppressEvents) return;
        if (SubtitleModeComboBox.SelectedItem is ComboBoxItem item && item.Tag is string val)
        {
            ViewModel.SubtitleMode = val;
            _ = ViewModel.SaveSubtitleModeCommand.ExecuteAsync(null);
        }
    }

    private void NextUpModeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshingInlineChoices) return;
        if (_suppressEvents) return;
        if (NextUpModeComboBox.SelectedItem is ComboBoxItem item && item.Tag is string val)
        {
            ViewModel.NextUpMode = val;
            _ = ViewModel.SaveNextUpModeCommand.ExecuteAsync(null);
        }
    }

    // ===== Subtitle appearance handlers =====

    private void BuildSubtitleColorSwatches()
    {
        BuildSubtitleSwatches(SubtitleColorSwatches, SubtitleColorOptions,
            hex => ViewModel.SubFontColor = hex);
        BuildSubtitleSwatches(SubtitleOutlineColorSwatches, SubtitleColorOptions,
            hex => ViewModel.SubOutlineColor = hex);
        BuildSubtitleSwatches(SubtitleBgColorSwatches, SubtitleBackgroundColorOptions,
            hex => ViewModel.SubBackgroundColor = hex);
    }

    private void BuildSubtitleSwatches(Panel host, (string Hex, string Label)[] options, Action<string> setter)
    {
        host.Children.Clear();
        foreach (var (hex, label) in options)
        {
            var color = ColorFromHex(hex);
            var swatch = new Border
            {
                Width = 28,
                Height = 28,
                CornerRadius = new CornerRadius(14),
                Background = new SolidColorBrush(color),
                BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(0x40, 255, 255, 255)),
                BorderThickness = new Thickness(1),
            };
            // The selected mark is a ring in the accent's mark colour past a 2px gap on the page, so it stays visible
            // whatever the swatch's own colour is (official #5729). The button's -2 margin keeps the row's spacing.
            var ring = new Border
            {
                Width = 36,
                Height = 36,
                CornerRadius = new CornerRadius(18),
                BorderThickness = new Thickness(2),
                BorderBrush = new SolidColorBrush(Colors.Transparent),
                Padding = new Thickness(2),
                Child = swatch,
            };
            var button = new Button
            {
                Width = 36,
                Height = 36,
                Margin = new Thickness(-2),
                Padding = new Thickness(0),
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(18),
                Tag = hex,
                Content = ring,
            };
            AutomationProperties.SetName(button, label);
            ToolTipService.SetToolTip(button, label);
            button.Click += (_, _) =>
            {
                setter(hex);
                UpdateSubtitleColorSelection();
                UpdateSubtitlePreview();
            };
            host.Children.Add(button);
        }
    }

    private void UpdateSubtitleColorSelection()
    {
        UpdateSwatchSelection(SubtitleColorSwatches, ViewModel.SubFontColor);
        UpdateSwatchSelection(SubtitleOutlineColorSwatches, ViewModel.SubOutlineColor);
        UpdateSwatchSelection(SubtitleBgColorSwatches, ViewModel.SubBackgroundColor);
    }

    private static void UpdateSwatchSelection(Panel host, string selected)
    {
        foreach (var child in host.Children)
        {
            if (child is Button { Tag: string hex, Content: Border border } button)
            {
                var isSelected = hex.Equals(selected, StringComparison.OrdinalIgnoreCase);
                border.BorderBrush = isSelected
                    ? (Brush)Application.Current.Resources["AccentMarkBrush"]
                    : new SolidColorBrush(Colors.Transparent);
                AutomationProperties.SetHelpText(button, isSelected ? "Selected" : "Not selected");
            }
        }
    }

    private void SubtitleFontSize_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshingInlineChoices) return;
        if (_suppressEvents) return;
        if (SubtitleFontSizeComboBox.SelectedItem is ComboBoxItem item && item.Tag is string val)
        {
            ViewModel.SubFontSize = val;
            UpdateSubtitlePreview();
        }
    }

    private void SubtitleFontFamily_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshingInlineChoices) return;
        if (_suppressEvents) return;
        if (SubtitleFontFamilyComboBox.SelectedItem is ComboBoxItem item && item.Tag is string val)
        {
            ViewModel.SubFontFamily = val;
            UpdateSubtitlePreview();
        }
    }

    private void SubtitleBgStyle_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshingInlineChoices) return;
        if (_suppressEvents) return;
        if (SubtitleBgStyleComboBox.SelectedItem is ComboBoxItem item && item.Tag is string val)
        {
            ViewModel.SubBackgroundStyle = val;
            UpdateSubtitleDependentControls();
            UpdateSubtitlePreview();
        }
    }

    private void SubtitleOutline_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        ViewModel.SubOutlineEnabled = SubtitleOutlineToggle.IsOn;
        UpdateSubtitleDependentControls();
        UpdateSubtitlePreview();
    }

    private void SubtitleBgOpacity_Changed(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_suppressEvents) return;
        // B55: 0-100 integer scale
        ViewModel.SubBackgroundOpacity = (int)Math.Round(SubtitleBgOpacitySlider.Value);
        SubtitleBgOpacityLabel.Text = $"{ViewModel.SubBackgroundOpacity}%";
        UpdateSubtitlePreview();
    }

    private void SubtitleTextOpacity_Changed(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_suppressEvents) return;
        ViewModel.SubTextOpacity = Math.Clamp((int)Math.Round(e.NewValue), 1, 100);
        UpdateSubtitlePreview();
    }

    private void SubtitlePosition_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshingInlineChoices) return;
        if (_suppressEvents) return;
        if (SubtitlePositionComboBox.SelectedItem is ComboBoxItem item && item.Tag is string val)
        {
            ViewModel.SubPosition = val;
            UpdateSubtitlePreview();
        }
    }

    private void UpdateSubtitlePreview()
    {
        // Font size
        double fontSize = ViewModel.SubFontSize switch
        {
            "small" => 13,
            "large" => 20,
            "xlarge" => 26,
            "xxlarge" => 31,
            _ => 16,
        };
        SubtitlePreviewLine1.FontSize = fontSize;
        SubtitlePreviewLine2.FontSize = fontSize;

        // Font color
        var fontColor = DimSubtitlePreview(ColorFromHex(ViewModel.SubFontColor));
        fontColor.A = (byte)Math.Round(ViewModel.SubTextOpacity * 2.55);
        var fontBrush = new SolidColorBrush(fontColor);
        SubtitlePreviewLine1.Foreground = fontBrush;
        SubtitlePreviewLine2.Foreground = fontBrush;

        // Font family
        if (ViewModel.SubFontFamily == "monospace")
        {
            var ff = new FontFamily("Consolas");
            SubtitlePreviewLine1.FontFamily = ff;
            SubtitlePreviewLine2.FontFamily = ff;
        }
        else if (ViewModel.SubFontFamily == "serif")
        {
            var ff = new FontFamily("Times New Roman");
            SubtitlePreviewLine1.FontFamily = ff;
            SubtitlePreviewLine2.FontFamily = ff;
        }
        else
        {
            var ff = new FontFamily("Segoe UI");
            SubtitlePreviewLine1.FontFamily = ff;
            SubtitlePreviewLine2.FontFamily = ff;
        }

        // Background
        if (ViewModel.SubBackgroundStyle == "box")
        {
            var bgColor = DimSubtitlePreview(ColorFromHex(ViewModel.SubBackgroundColor));
            // B55: SubBackgroundOpacity is 0-100 integer — convert to 0-255 alpha.
            byte alpha = (byte)Math.Round(ViewModel.SubBackgroundOpacity * 2.55);
            var bgBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(alpha, bgColor.R, bgColor.G, bgColor.B));
            SubtitlePreviewBg1.Background = bgBrush;
            SubtitlePreviewBg2.Background = bgBrush;
        }
        else
        {
            SubtitlePreviewBg1.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));
            SubtitlePreviewBg2.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));
        }

        // Position
        SubtitlePreviewStack.VerticalAlignment = ViewModel.SubPosition switch
        {
            "top" => VerticalAlignment.Top,
            "lower-third" => VerticalAlignment.Center,
            _ => VerticalAlignment.Bottom,
        };
    }

    private void UpdateSubtitleDependentControls()
    {
        var isBox = ViewModel.SubBackgroundStyle == "box";
        SubtitleBgOpacityRow.Opacity = isBox ? 1 : 0.4;
        SubtitleBgColorRow.Opacity = isBox ? 1 : 0.4;
        SubtitleBgOpacitySlider.IsEnabled = isBox;
        SubtitleBgColorSwatches.IsHitTestVisible = isBox;

        var usesOutline = ViewModel.SubOutlineEnabled || ViewModel.SubBackgroundStyle == "outline";
        SubtitleOutlineColorRow.Opacity = usesOutline ? 1 : 0.4;
        SubtitleOutlineColorSwatches.IsHitTestVisible = usesOutline;
    }

    private async void SubtitleSave_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.SaveSubtitleAppearanceCommand.ExecuteAsync(null);
        SyncSubtitleBrightnessControls();
    }

    private void SubtitleDiscard_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.DiscardSubtitleAppearanceCommand.Execute(null);
        SyncSubtitleAppearanceControls();
    }

    private async void SubtitleReset_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.ResetSubtitleAppearanceCommand.ExecuteAsync(null);
        SyncSubtitleAppearanceControls();
    }

    // ===== Home Screen Section Handlers =====

    private void HomeSections_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        RebuildHomeSectionItems();
    }

    private void RebuildHomeSectionItems()
    {
        HomeSectionItemsContainer.Children.Clear();
        var slots = ViewModel.HomeRowSlots();
        HomeSectionsCountText.Text = $"{slots.Count} {(slots.Count == 1 ? "row" : "rows")}";

        if (slots.Count == 0)
        {
            HomeSectionItemsContainer.Children.Add(new TextBlock
            {
                Text = "No rows on this page yet. Add a row to get started.",
                FontSize = 13,
                Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
                Margin = new Thickness(0, 8, 0, 0),
            });
            return;
        }

        foreach (var slot in slots)
        {
            HomeSectionItemsContainer.Children.Add(slot.Section != null ? BuildHomeSectionRow(slot.Section) : BuildHomeOnNowRow(slot.Row!));
        }
    }

    private Border BuildHomeSectionRow(SettingsSectionEntry section)
    {
        var row = new Border
        {
            Background = section.Hidden ? null : (Brush)Application.Current.Resources["SurfaceBrush"],
            BorderBrush = (Brush)Application.Current.Resources["BorderBrush"], BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16), Padding = new Thickness(12), AllowDrop = ViewModel.CanEditHomeSections
        };
        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var grip = new Button
        {
            Content = new FontIcon { Glyph = "\uE700", FontSize = 14 }, Style = (Style)Application.Current.Resources["GhostButtonStyle"],
            Padding = new Thickness(4), CanDrag = ViewModel.CanEditHomeSections, IsEnabled = ViewModel.CanEditHomeSections
        };
        AutomationProperties.SetName(grip, L("web.home.rows.sections.drag", $"Drag {section.DisplayTitle}", Args(("section", section.DisplayTitle))));
        grip.DragStarting += (_, args) => { args.Data.SetText(section.Id); args.Data.RequestedOperation = DataPackageOperation.Move; };
        grid.Children.Add(grip);
        var art = new Grid { Width = 72, Height = 60, Visibility = section.Hidden ? Visibility.Collapsed : Visibility.Visible };
        Grid.SetColumn(art, 1); grid.Children.Add(art);
        if (!section.Hidden)
        {
            // Behind the poster peek stands the row's group icon (official rowIcons.ts GROUP_ICONS).
            art.Children.Add(SiloPlayer.Views.Admin.AdminHomeSectionsUi.Icon(SiloPlayer.Views.Admin.AdminHomeSectionsUi.GroupIconName(
                SiloPlayer.Core.Services.Admin.AdminHomeSectionsKinds.Group(section.SectionType)), 22, (Brush)Application.Current.Resources["SecondaryTextBrush"]));
            AttachHomeRowPeek(art, section);
        }
        var info = new StackPanel { Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        var title = new WrapPanel { HorizontalSpacing = 6, VerticalSpacing = 4 };
        if (section.Hidden)
        {
            var page = CurrentHomePageName();
            var pageKind = ViewModel.SelectedScope == "home" || page == "Home" ? "home" : "library";
            var sentence = page == null ? "· " + L("web.home.rows.sections.hidden", "Hidden")
                : AppStrings.Get("web.home.rows.describe.collapsedProfile", Args(("page_kind", pageKind), ("page", page)));
            var heading = new TextBlock { FontSize = 14, TextWrapping = TextWrapping.Wrap };
            heading.Inlines.Add(new Run { Text = section.DisplayTitle, FontWeight = FontWeights.SemiBold });
            heading.Inlines.Add(new Run { Text = " " + sentence, Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"] });
            title.Children.Add(heading);
        }
        else
        {
            var serverTitle = SiloPlayer.Core.Localization.SectionTitles.IsServerTitle(section);
            title.Children.Add(new TextBlock
            {
                Text = section.DisplayTitle, FontSize = 14, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = serverTitle ? TextWrapping.Wrap : TextWrapping.NoWrap,
                MaxLines = serverTitle ? SiloPlayer.Core.Localization.SectionTitles.WrappedLines : 1,
            });
        }
        if (section.Featured) title.Children.Add(BuildHomeSectionBadge(L("web.home.rows.line.heroBanner", "Hero banner"), true));
        // Official #4702: every row says whose it is, the server's or this profile's own.
        title.Children.Add(SiloPlayer.Controls.RowOriginBadge.Create(SiloPlayer.Core.Services.HomeRowCollections.OriginOf(section.IsCustom)));
        info.Children.Add(title);
        if (!section.Hidden) info.Children.Add(new TextBlock
        {
            Text = HomeSectionLineText(section),
            FontSize = 13, TextWrapping = TextWrapping.Wrap, Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"]
        });
        var open = new Button { Content = info, HorizontalContentAlignment = HorizontalAlignment.Stretch, HorizontalAlignment = HorizontalAlignment.Stretch,
            Style = (Style)Application.Current.Resources["GhostButtonStyle"], Padding = new Thickness(0), IsEnabled = ViewModel.CanEditHomeSections };
        AutomationProperties.SetName(open, L("web.home.rows.sections.edit", $"Edit {section.DisplayTitle}", Args(("section", section.DisplayTitle)))); open.Click += async (_, _) => await EditHomeSectionAsync(section);
        Grid.SetColumn(open, 2); grid.Children.Add(open);
        var shown = new ToggleSwitch { IsOn = !section.Hidden, OnContent = "", OffContent = "", MinWidth = 0, IsEnabled = ViewModel.CanEditHomeSections, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(shown, $"Show {section.DisplayTitle} on this page");
        shown.Toggled += async (_, _) =>
        {
            if (!ViewModel.CanEditHomeSections || shown.IsOn == !section.Hidden) return;
            ViewModel.ToggleSectionVisibility(section); await ViewModel.SaveHomeSectionsCommand.ExecuteAsync(section.Id);
        };
        Grid.SetColumn(shown, 3); grid.Children.Add(shown);
        var menu = new MenuFlyout();
        void Action(string label, Func<Task> act, bool enabled = true)
        {
            var item = new MenuFlyoutItem { Text = label, IsEnabled = ViewModel.CanEditHomeSections && enabled };
            item.Click += async (_, _) => { if (ViewModel.CanEditHomeSections) await act(); }; menu.Items.Add(item);
        }
        Action(L("web.settings.homeScreen.editRow", "Edit row…"), () => EditHomeSectionAsync(section));
        if (!section.IsCustom && !string.IsNullOrEmpty(section.DefaultTitle) && section.Title != section.DefaultTitle)
            Action(L("web.settings.homeScreen.useOriginalName", "Use the original name"), async () => { RestoreDefaultTitle(section); ViewModel.TakeHeroFor(section); RebuildHomeSectionItems(); await ViewModel.SaveHomeSectionsCommand.ExecuteAsync(section.Id); });
        Action(section.Featured ? L("web.settings.homeScreen.stopHero", "Stop using as hero banner") : L("web.settings.homeScreen.useHero", "Use as hero banner"), async () =>
        { section.Featured = !section.Featured; ViewModel.TakeHeroFor(section); RebuildHomeSectionItems(); await ViewModel.SaveHomeSectionsCommand.ExecuteAsync(section.Id); },
            // Official: a row of collections cannot become the hero; a flag it already has can still be cleared.
            section.Featured || !SiloPlayer.Core.Services.HomeRowCollections.Holds(section.SectionType));
        var order = ViewModel.HomeRowOrder;
        Action(L("web.home.rows.page.moveToTop", "Move to top"), () => ViewModel.MoveHomeRowAsync(section.Id, 0), order.FirstOrDefault() != section.Id);
        Action(L("web.home.rows.page.moveToBottom", "Move to bottom"), () => ViewModel.MoveHomeRowAsync(section.Id, int.MaxValue), order.LastOrDefault() != section.Id);
        menu.Items.Add(new MenuFlyoutSeparator());
        Action(section.IsCustom ? L("web.settings.homeScreen.deleteRow", "Delete row…") : "Remove from my page…", () => RemoveHomeRowAsync(section));
        var more = new Button { Content = new FontIcon { Glyph = "\uE712", FontSize = 16 }, Flyout = menu, Style = (Style)Application.Current.Resources["GhostButtonStyle"], Padding = new Thickness(5) };
        AutomationProperties.SetName(more, $"More actions for {section.DisplayTitle}"); Grid.SetColumn(more, 4); grid.Children.Add(more);
        row.Child = grid;
        row.SizeChanged += (_, args) =>
        {
            art.Visibility = section.Hidden || args.NewSize.Width < 480 ? Visibility.Collapsed : Visibility.Visible;
            shown.MinWidth = 0;
        };
        AcceptHomeRowDrop(row, section.Id, section.DisplayTitle);
        return row;
    }
    private static Border BuildHomeSectionBadge(string text, bool accent) => new()
    {
        Background = (Brush)Application.Current.Resources[accent ? "AccentBackgroundBrush" : "SurfaceHoverBrush"],
        BorderBrush = (Brush)Application.Current.Resources[accent ? "AccentBrush" : "BorderBrush"],
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(8),
        Padding = new Thickness(7, 2, 7, 2),
        Child = new TextBlock
        {
            Text = text,
            FontSize = 10,
            Foreground = (Brush)Application.Current.Resources[accent ? "AccentTextBrush" : "SecondaryTextBrush"],
        },
    };

    /// <summary>The row line's description and title limit. A row of collections has no title limit: its description counts its collections.</summary>
    private string HomeSectionLineText(SettingsSectionEntry section)
    {
        var description = HomeRecipePresentation.Describe(section, ViewModel.SelectedScope.StartsWith("library:"));
        return SiloPlayer.Core.Services.HomeRowCollections.ShowsTitleLimit(section.SectionType) ? $"{description} · {HomeRecipePresentation.TitleCount(section.ItemLimit)}" : description;
    }

    private Func<bool>? _homeSectionAddOwner;

    private async void HomeSectionsAdd_Click(object sender, RoutedEventArgs e)
        => await AddHomeSectionAsync();

    private async Task AddHomeSectionAsync()
    {
        if (!_layoutTransferActive || !IsLoaded || !ViewModel.CanEditHomeSections || XamlRoot is not { } root || _homeSectionAddOwner?.Invoke() == true) return;
        var api = App.Services.GetRequiredService<SettingsApi>(); var context = api.CaptureContext();
        var scope = ViewModel.SelectedScope;
        var generation = _customizeHomeGeneration;
        var section = ActiveSettingsSection;
        Func<bool> ownsEditor = () => _layoutTransferActive && generation == _customizeHomeGeneration && section == ActiveSettingsSection
            && IsLoaded && XamlRoot == root && api.IsCurrentContext(context) && ViewModel.SelectedScope == scope && ViewModel.CanEditHomeSections;
        bool Current() => ReferenceEquals(_homeSectionAddOwner, ownsEditor) && ownsEditor();

        _homeSectionAddOwner = ownsEditor;
        try
        {
            var catalog = await LoadAllowedRecipeCatalogAsync();
            if (!Current()) return;
            // Official: the On Now kind is offered on Home while Live TV is on.
            if (ViewModel.HomeOnNowOffered && scope == "home") catalog = RecipeGalleryDialog.WithOnNowKind(catalog);
            var selected = await RecipeGalleryDialog.ShowAsync(root, catalog, CurrentHomePageLabel(), Current);
            if (selected is null || !Current()) return;
            if (selected.SectionType == SiloPlayer.Core.Services.HomeOnNow.HomeOnNowEditRow.Kind)
            {
                await ViewModel.AddHomeOnNowRowAsync(selected.Title, RecipeGalleryDialog.OnNowSourceOf(selected.Config), selected.ItemLimit);
                return;
            }

            ViewModel.AddHomeSection(new SettingsSectionEntry
            {
                Id = Guid.NewGuid().ToString(),
                SectionType = selected.SectionType,
                Title = selected.Title,
                Featured = selected.Featured,
                ItemLimit = selected.ItemLimit,
                Hidden = false,
                IsCustom = true,
                Customized = true,
                Position = ViewModel.HomeSections.Count,
                Config = selected.Config,
            });
            await ViewModel.SaveHomeSectionsCommand.ExecuteAsync(null);
        }
        catch (Exception ex)
        {
            if (Current()) App.Services.GetRequiredService<ToastService>().Error(ex, $"Could not add row: {ex.DisplayMessage()}");
        }
        finally { if (ReferenceEquals(_homeSectionAddOwner, ownsEditor)) _homeSectionAddOwner = null; }
    }

    private void HomeSectionsAddCustom_Click(object sender, RoutedEventArgs e)
        => HomeSectionsAdd_Click(sender, e);

    private async Task EditHomeSectionAsync(SettingsSectionEntry section)
    {
        if (!ViewModel.CanEditHomeSections || !ViewModel.HomeSections.Contains(section)) return;
        var api = App.Services.GetRequiredService<SettingsApi>(); var context = api.CaptureContext();
        var scope = ViewModel.SelectedScope;
        var original = HomeSectionWritePolicy.Snapshot(section);
        RecipeCatalogResponse catalog;
        try
        {
            catalog = await LoadAllowedRecipeCatalogAsync();
        }
        catch (Exception ex)
        {
            App.Services.GetRequiredService<ToastService>().Error(ex, $"Could not load section editor: {ex.DisplayMessage()}");
            return;
        }
        var configured = await RecipeGalleryDialog.ShowEditorAsync(XamlRoot, catalog, section, CurrentHomePageLabel());
        if (configured is null || !_layoutTransferActive || !api.IsCurrentContext(context) || ViewModel.SelectedScope != scope || !ViewModel.CanEditHomeSections) return;
        section = ViewModel.HomeSections.FirstOrDefault(row => row.Id == original.Id)!;
        if (section == null) { App.Services.GetRequiredService<ToastService>().Error("This row was removed while you were editing it."); return; }
        // Apply only fields changed in this dialog, preserving newer row toggles or reads.
        if (section.IsCustom && configured.SectionType != original.SectionType) section.SectionType = configured.SectionType;
        if (configured.Title != original.Title) section.Title = configured.Title;
        if (configured.Featured != original.Featured) section.Featured = configured.Featured;
        if (configured.ItemLimit != original.ItemLimit) section.ItemLimit = configured.ItemLimit;
        if (section.IsCustom && !HomeSectionWritePolicy.EqualConfig(configured.Config, original.Config)) section.Config = configured.Config;
        section.Customized = true;
        ViewModel.TakeHeroFor(section);
        RebuildHomeSectionItems();
        await ViewModel.SaveHomeSectionsCommand.ExecuteAsync(section.Id);
    }

    // B57: Confirm before destructive reset of all section customizations.
    private async void HomeSectionsReset_Click(object sender, RoutedEventArgs e)
    {
        if (!ViewModel.CanEditHomeSections || ViewModel.IsSavingHomeSections) return;
        var api = App.Services.GetRequiredService<SettingsApi>(); var context = api.CaptureContext(); var scope = ViewModel.SelectedScope;
        var dialog = new ContentDialog
        {
            Title = "Reset this page to the server's rows?",
            Content = "Brings back hidden rows and original names, and removes rows you added. Only this profile changes.",
            PrimaryButtonText = L("web.home.rows.reset.confirm", "Reset"),
            CloseButtonText = L("common.cancel", "Cancel"),
            XamlRoot = this.XamlRoot,
            DefaultButton = ContentDialogButton.Close,
        };

        SiloPlayer.Controls.MediaItemCardActions.Localize(dialog, primaryButton: "web.home.rows.reset.confirm", closeButton: "common.cancel");
        SiloPlayer.Controls.MediaItemCardActions.BindText(dialog, "Reset", element =>
        {
            var arguments = Args(("page_kind", scope.StartsWith("library:", StringComparison.OrdinalIgnoreCase) ? "library" : "home"), ("page", CurrentHomePageLabel()));
            element.Title = L("web.home.rows.profilePage.resetTitle", "Reset this page to the server's rows?", arguments);
            element.Content = L("web.home.rows.profilePage.resetDescription", "This page goes back to the server's rows.", arguments)
                + "\n\n" + L("web.home.rows.reset.hidden", "Rows you hid come back.")
                + "\n" + L("web.home.rows.reset.changed", "Rows you changed go back to their original settings.")
                + "\n" + L("web.home.rows.reset.added", "Rows you added are deleted.", Args(("rows", ViewModel.HomeSections.Count(row => row.IsCustom) + ViewModel.HomeOnNowRows.Count(row => row.Own))))
                + "\n\n" + L("web.home.rows.reset.otherPages", "Your other pages and profiles don't change.");
        });
        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary && _layoutTransferActive && api.IsCurrentContext(context) && scope == ViewModel.SelectedScope)
        {
            await ViewModel.ResetHomeSectionsCommand.ExecuteAsync(null);
        }
    }

    // ===================================================================
    // ===== Import Handlers (rebuilt to match WebUI 2026-04-10) =====
    // ===================================================================

    /// <summary>
    /// Styles for the three source cards — highlights the currently-selected one
    /// with an accent border. Called whenever the source type changes.
    /// </summary>
    private void UpdateImportSourceCardStyles()
    {
        var selected = ViewModel.ImportSourceType;
        var accent = (Brush)Application.Current.Resources["AccentBrush"];
        var border = (Brush)Application.Current.Resources["BorderBrush"];
        ImportSourceEmbyCard.BorderBrush = selected == "emby" ? accent : border;
        ImportSourceEmbyCard.BorderThickness = new Thickness(selected == "emby" ? 2 : 1);
        ImportSourceJellyfinCard.BorderBrush = selected == "jellyfin" ? accent : border;
        ImportSourceJellyfinCard.BorderThickness = new Thickness(selected == "jellyfin" ? 2 : 1);
        ImportSourcePlexCard.BorderBrush = selected == "plex" ? accent : border;
        ImportSourcePlexCard.BorderThickness = new Thickness(selected == "plex" ? 2 : 1);
    }

    /// <summary>Clicked on one of the three source cards (Emby/Jellyfin/Plex).</summary>
    private void ImportSourceCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string source) return;
        ViewModel.ImportSourceType = source;
        UpdateImportPanelVisibility();
    }

    /// <summary>Emby sub-mode buttons — Connect / Saved.</summary>
    private void ImportEmbyMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string mode) return;
        ViewModel.ImportEmbyMode = mode;
        UpdateImportPanelVisibility();
    }

    /// <summary>Plex sub-mode buttons — OAuth / Saved.</summary>
    private void ImportPlexMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string mode) return;
        ViewModel.ImportPlexMode = mode;
        UpdateImportPanelVisibility();
    }

    /// <summary>
    /// Syncs visibility of the source-card highlight, mode selectors, and per-mode
    /// auth panels to the current ViewModel source/mode state.
    /// </summary>
    private void UpdateImportPanelVisibility()
    {
        UpdateImportSourceCardStyles();

        var source = ViewModel.ImportSourceType;

        // Mode selectors
        ImportEmbyModeSelector.Visibility = source == "emby" ? Visibility.Visible : Visibility.Collapsed;
        ImportPlexModeSelector.Visibility = source == "plex" ? Visibility.Visible : Visibility.Collapsed;

        // Style Emby mode buttons as accent/secondary based on ImportEmbyMode
        var emodeAccent = (Style)Application.Current.Resources["AccentButtonStyle"];
        var emodeSecondary = (Style)Application.Current.Resources["SecondaryButtonStyle"];
        var embyMode = ViewModel.EffectiveImportEmbyMode;
        ImportEmbyDirectModeBtn.Visibility = ViewModel.SupportsEmbyDirect ? Visibility.Visible : Visibility.Collapsed;
        ImportEmbyConnectModeBtn.Style = embyMode == "connect" ? emodeAccent : emodeSecondary;
        ImportEmbyDirectModeBtn.Style = embyMode == "direct" ? emodeAccent : emodeSecondary;
        ImportEmbySavedModeBtn.Style = embyMode == "saved" ? emodeAccent : emodeSecondary;

        // Style Plex mode buttons
        ImportPlexOAuthModeBtn.Style = ViewModel.ImportPlexMode == "oauth" ? emodeAccent : emodeSecondary;
        ImportPlexSavedModeBtn.Style = ViewModel.ImportPlexMode == "saved" ? emodeAccent : emodeSecondary;

        // Auth panels
        ImportEmbyConnectPanel.Visibility = (source == "emby" && embyMode == "connect") ? Visibility.Visible : Visibility.Collapsed;
        ImportEmbyDirectPanel.Visibility  = (source == "emby" && embyMode == "direct")  ? Visibility.Visible : Visibility.Collapsed;
        ImportEmbySavedPanel.Visibility   = (source == "emby" && embyMode == "saved")   ? Visibility.Visible : Visibility.Collapsed;
        ImportPlexOAuthPanel.Visibility   = (source == "plex" && ViewModel.ImportPlexMode == "oauth")   ? Visibility.Visible : Visibility.Collapsed;
        ImportPlexSavedPanel.Visibility   = (source == "plex" && ViewModel.ImportPlexMode == "saved")   ? Visibility.Visible : Visibility.Collapsed;
        ImportJellyfinPanel.Visibility    = source == "jellyfin" ? Visibility.Visible : Visibility.Collapsed;

        // Saved-source panels mirror the WebUI's explicit loading and empty states.
        EmbySavedSourcesLoadingText.Visibility = ViewModel.IsLoadingImportSources ? Visibility.Visible : Visibility.Collapsed;
        EmbySavedSourcesEmptyNotice.Visibility = !ViewModel.IsLoadingImportSources && ViewModel.EmbySavedSources.Count == 0
            ? Visibility.Visible : Visibility.Collapsed;
        EmbySavedSourcesFields.Visibility = !ViewModel.IsLoadingImportSources && ViewModel.EmbySavedSources.Count > 0
            ? Visibility.Visible : Visibility.Collapsed;
        PlexSavedSourcesLoadingText.Visibility = ViewModel.IsLoadingImportSources ? Visibility.Visible : Visibility.Collapsed;
        PlexSavedSourcesEmptyNotice.Visibility = !ViewModel.IsLoadingImportSources && ViewModel.PlexSavedSources.Count == 0
            ? Visibility.Visible : Visibility.Collapsed;
        PlexSavedSourcesFields.Visibility = !ViewModel.IsLoadingImportSources && ViewModel.PlexSavedSources.Count > 0
            ? Visibility.Visible : Visibility.Collapsed;

        // Plex OAuth sub-states
        PlexAuthPendingPanel.Visibility = ViewModel.PlexAuthPending ? Visibility.Visible : Visibility.Collapsed;
        PlexAuthPendingText.Text = L("web.settings.historyImport.finishingPlexSignIn", "Finishing Plex sign-in…");
        PlexAuthErrorPanel.Visibility = !string.IsNullOrEmpty(ViewModel.PlexAuthError) ? Visibility.Visible : Visibility.Collapsed;
        PlexAuthErrorText.Text = ViewModel.PlexAuthError ?? "";

        bool plexConnected = ViewModel.PlexOAuthServers.Count > 0 && !ViewModel.PlexAuthPending;
        PlexAuthConnectedPanel.Visibility = plexConnected ? Visibility.Visible : Visibility.Collapsed;
        PlexAuthSignInButton.Visibility = (plexConnected || ViewModel.PlexAuthPending || !string.IsNullOrEmpty(ViewModel.PlexAuthError))
            ? Visibility.Collapsed : Visibility.Visible;

        EmbyConnectLoginButton.IsEnabled = ViewModel.CanEmbyConnectLogin;

        // Emby Connect connected panel
        bool embyConnected = ViewModel.EmbyConnectServers.Count > 0;
        EmbyConnectConnectedPanel.Visibility = embyConnected ? Visibility.Visible : Visibility.Collapsed;

        // The start error shows at the form it came from; a refused server address flags its own field.
        ImportStartErrorPanel.Visibility = ViewModel.ImportStartErrorShown != null ? Visibility.Visible : Visibility.Collapsed;
        ImportStartErrorText.Text = ViewModel.ImportStartErrorShown ?? "";
        if (ViewModel.EmbyServerUrlInvalid) EmbyServerUrlBox.BorderBrush = (Brush)Application.Current.Resources["ErrorBrush"];
        else EmbyServerUrlBox.ClearValue(Control.BorderBrushProperty);

        // Start button enabled state
        StartImportButton.IsEnabled = ViewModel.CanStartImport && !ViewModel.IsImporting;
    }

    // ----- Password box handlers (PasswordBox can't x:Bind directly to VM) -----
    private void EmbyConnectPassword_Changed(object sender, RoutedEventArgs e)
        => ViewModel.EmbyConnectPassword = EmbyConnectPasswordBox.Password;
    private void EmbySavedPassword_Changed(object sender, RoutedEventArgs e)
        => ViewModel.EmbySavedPassword = EmbySavedPasswordBox.Password;
    private void PlexSavedToken_Changed(object sender, RoutedEventArgs e)
        => ViewModel.PlexSavedToken = PlexSavedTokenBox.Password;
    private void EmbyDirectPassword_Changed(object sender, RoutedEventArgs e)
        => ViewModel.EmbyDirectPassword = EmbyDirectPasswordBox.Password;
    private void JellyfinPassword_Changed(object sender, RoutedEventArgs e)
        => ViewModel.JellyfinPassword = JellyfinPasswordBox.Password;

    // ----- Emby Connect login -----
    private async void EmbyConnectLogin_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.EmbyConnectLoginCommand.ExecuteAsync(null);
        // Populate server combo from VM state.
        EmbyConnectServerCombo.Items.Clear();
        foreach (var server in ViewModel.EmbyConnectServers)
            EmbyConnectServerCombo.Items.Add(new ComboBoxItem { Content = server.Name, Tag = server });
        if (EmbyConnectServerCombo.Items.Count > 0) EmbyConnectServerCombo.SelectedIndex = 0;
        UpdateImportPanelVisibility();
    }

    private void EmbyConnectServer_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (EmbyConnectServerCombo.SelectedItem is ComboBoxItem item && item.Tag is HistoryImportConnectServer srv)
            ViewModel.SelectedEmbyConnectServer = srv;
        StartImportButton.IsEnabled = ViewModel.CanStartImport && !ViewModel.IsImporting;
    }

    // ----- Emby Saved -----
    private void EmbySavedSource_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (EmbySavedSourceCombo.SelectedItem is ComboBoxItem item && item.Tag is HistoryImportSource src)
            ViewModel.SelectedEmbySavedSource = src;
        StartImportButton.IsEnabled = ViewModel.CanStartImport && !ViewModel.IsImporting;
    }

    // ----- Plex OAuth -----
    private async void PlexAuthStart_Click(object sender, RoutedEventArgs e)
    {
        // Show pending panel immediately.
        UpdateImportPanelVisibility();
        await ViewModel.PlexAuthStartCommand.ExecuteAsync(null);
        // Populate server combo and refresh UI.
        PlexOAuthServerCombo.Items.Clear();
        foreach (var s in ViewModel.PlexOAuthServers)
            PlexOAuthServerCombo.Items.Add(new ComboBoxItem { Content = s.Name, Tag = s });
        if (PlexOAuthServerCombo.Items.Count > 0) PlexOAuthServerCombo.SelectedIndex = 0;
        UpdateImportPanelVisibility();
    }

    private void PlexOAuthServer_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PlexOAuthServerCombo.SelectedItem is ComboBoxItem item && item.Tag is PlexServer srv)
            ViewModel.SelectedPlexOAuthServer = srv;
        StartImportButton.IsEnabled = ViewModel.CanStartImport && !ViewModel.IsImporting;
    }

    // ----- Plex Saved -----
    private void PlexSavedSource_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PlexSavedSourceCombo.SelectedItem is ComboBoxItem item && item.Tag is HistoryImportSource src)
            ViewModel.SelectedPlexSavedSource = src;
        StartImportButton.IsEnabled = ViewModel.CanStartImport && !ViewModel.IsImporting;
    }

    // ----- Profile -----
    private void ImportProfile_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ImportProfileCombo.SelectedItem is ComboBoxItem item && item.Tag is string profileId)
            ViewModel.ImportProfileId = profileId;
        StartImportButton.IsEnabled = ViewModel.CanStartImport && !ViewModel.IsImporting;
    }

    // ----- Start import -----
    private async void StartImport_Click(object sender, RoutedEventArgs e)
    {
        var submittedConnectSession = ViewModel.ImportSourceType == "emby" && ViewModel.ImportEmbyMode == "connect"
            ? ViewModel.EmbyConnectSessionId : null;
        var submittedBoxes = (Direct: EmbyDirectPasswordBox.Password, Saved: EmbySavedPasswordBox.Password, Token: PlexSavedTokenBox.Password, Jellyfin: JellyfinPasswordBox.Password);
        await ViewModel.StartImportCommand.ExecuteAsync(null);
        // A started run took the password or token it was sent: the boxes are cleared, unless something else was typed since.
        void Cleared(PasswordBox box, string submitted, string model) { if (model.Length == 0 && submitted.Length > 0 && box.Password == submitted) box.Password = ""; }
        Cleared(EmbyDirectPasswordBox, submittedBoxes.Direct, ViewModel.EmbyDirectPassword);
        Cleared(EmbySavedPasswordBox, submittedBoxes.Saved, ViewModel.EmbySavedPassword);
        Cleared(PlexSavedTokenBox, submittedBoxes.Token, ViewModel.PlexSavedToken);
        Cleared(JellyfinPasswordBox, submittedBoxes.Jellyfin, ViewModel.JellyfinPassword);
        // Only a consumed authorization clears the native controls. PasswordChanged
        // can still be queued when a failed request completes; copying the model
        // back on failure would discard that usable input.
        if (!string.IsNullOrEmpty(submittedConnectSession) &&
            ViewModel.EmbyConnectSessionId is null && ViewModel.EmbyConnectServers.Count == 0)
        {
            EmbyConnectPasswordBox.Password = "";
            EmbyConnectServerCombo.Items.Clear();
        }
        UpdateImportPanelVisibility();
    }

    // ----- Saved sources + profiles combo population -----
    private void RebuildImportSourcesCombos()
    {
        // Emby saved sources
        EmbySavedSourceCombo.Items.Clear();
        foreach (var s in ViewModel.EmbySavedSources)
            EmbySavedSourceCombo.Items.Add(new ComboBoxItem { Content = s.Name, Tag = s });
        if (EmbySavedSourceCombo.Items.Count > 0 && EmbySavedSourceCombo.SelectedIndex < 0)
            EmbySavedSourceCombo.SelectedIndex = 0;

        // Plex saved sources
        PlexSavedSourceCombo.Items.Clear();
        foreach (var s in ViewModel.PlexSavedSources)
            PlexSavedSourceCombo.Items.Add(new ComboBoxItem { Content = s.Name, Tag = s });
        if (PlexSavedSourceCombo.Items.Count > 0 && PlexSavedSourceCombo.SelectedIndex < 0)
            PlexSavedSourceCombo.SelectedIndex = 0;
    }

    private void RebuildImportProfilesCombo()
    {
        ImportProfileCombo.IsEnabled = ViewModel.CanImportForOthers;
        ImportProfileCombo.Items.Clear();
        foreach (var p in ViewModel.ImportProfiles)
            ImportProfileCombo.Items.Add(new ComboBoxItem { Content = p.Name, Tag = p.Id });
        // Preselect the VM's current profile id.
        for (int i = 0; i < ImportProfileCombo.Items.Count; i++)
        {
            if (ImportProfileCombo.Items[i] is ComboBoxItem item && (item.Tag as string) == ViewModel.ImportProfileId)
            {
                ImportProfileCombo.SelectedIndex = i;
                break;
            }
        }
        if (ImportProfileCombo.SelectedIndex < 0 && ImportProfileCombo.Items.Count > 0)
            ImportProfileCombo.SelectedIndex = 0;
    }

    // ----- Run history list -----
    private void ImportRuns_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        RebuildImportRunCards();
    }

    private void RebuildImportRunCards()
    {
        ImportRunsContainer.Children.Clear();

        if (ViewModel.ImportRuns.Count == 0)
        {
            ImportRunsContainer.Children.Add(new Border
            {
                Background = (Brush)Application.Current.Resources["SurfaceBrush"],
                BorderBrush = (Brush)Application.Current.Resources["BorderBrush"],
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(14, 12, 14, 12),
                Child = new TextBlock
                {
                    Text = L("web.settings.historyImport.history.empty", "No imports have been started yet."),
                    FontSize = 13,
                    Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
                },
            });
            return;
        }

        foreach (var run in ViewModel.ImportRuns)
        {
            ImportRunsContainer.Children.Add(BuildHistoryRunCard(run));
        }
    }

    /// <summary>Build one card for the Import history list. Click selects the run
    /// for display in the summary card above.</summary>
    private Button BuildHistoryRunCard(HistoryImportRun run)
    {
        var isActive = ViewModel.SelectedRunId == run.Id;

        var card = new Border
        {
            Background = (Brush)Application.Current.Resources["SurfaceBrush"],
            BorderBrush = (Brush)Application.Current.Resources[isActive ? "AccentMarkBrush" : "BorderBrush"],
            BorderThickness = new Thickness(isActive ? 2 : 1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 12, 14, 12),
        };

        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Source letter icon
        var (iconLetter, iconBg, iconFg) = run.SourceType switch
        {
            "emby"     => ("E", "#1DCFA1", Microsoft.UI.Colors.White),
            "jellyfin" => ("J", "#00A4DC", Microsoft.UI.Colors.White),
            "plex"     => ("P", "#E5A00D", Microsoft.UI.Colors.Black),
            _          => ("?", "#6B7280", Microsoft.UI.Colors.White),
        };
        var iconBorder = new Border
        {
            Width = 28, Height = 28,
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(HexToColor(iconBg)),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = iconLetter,
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(iconFg),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        Grid.SetColumn(iconBorder, 0);
        row.Children.Add(iconBorder);

        // Title + meta
        var textStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        textStack.Children.Add(new TextBlock
        {
            Text = L("web.settings.historyImport.runTitle", $"{CapitalizeSource(run.SourceType)} import", Args(("source", CapitalizeSource(run.SourceType)))),
            FontSize = 14,
            FontWeight = FontWeights.Medium,
            Foreground = (Brush)Application.Current.Resources["PrimaryTextBrush"],
        });
        var metaBits = new List<string> { ViewModel.ImportTargetName(run), FormatRelativeTime(run.CreatedAt) };
        if (run.Matched > 0) metaBits.Add($"{run.Matched} matched");
        textStack.Children.Add(new TextBlock
        {
            Text = string.Join("  \u00b7  ", metaBits),
            FontSize = 12,
            Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
        });
        Grid.SetColumn(textStack, 1);
        row.Children.Add(textStack);

        // Status badge
        var badge = BuildRunStatusBadge(run.Status);
        Grid.SetColumn(badge, 2);
        row.Children.Add(badge);

        card.Child = row;
        var button = new Button
        {
            Padding = new Thickness(0),
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = card,
        };
        AutomationProperties.SetName(button,
            $"Open {CapitalizeSource(run.SourceType)} import from {FormatRelativeTime(run.CreatedAt)}, {run.Status}");
        button.Click += (_, _) => ViewModel.SelectRunForDisplay(run);
        return button;
    }

    private Border BuildRunStatusBadge(string status)
    {
        // Failed follows the shared red roles (official: text-destructive on bg-destructive/10, border-destructive/20).
        // The other statuses keep their literals: official draws them from the info, warning, success and muted
        // tokens, which this theme change does not touch.
        var (label, glyph, fg, bg) = status switch
        {
            "queued"    => (L("web.settings.historyImport.status.queued", "Queued"),    "\uE916", "#78AEFC", "#143056"),
            "running"   => (L("web.settings.historyImport.status.running", "Running"),   "\uE895", "#FBBF24", "#3B2A0E"),
            "completed" => (L("web.settings.historyImport.status.completed", "Completed"), "\uE73E", "#4ADE80", "#0E2E18"),
            "failed"    => (L("web.settings.historyImport.status.failed", "Failed"),    "\uE711", (string?)null, (string?)null),
            "cancelled" => (L("web.settings.historyImport.status.cancelled", "Cancelled"), "\uE7A7", "#9CA3AF", "#1F2126"),
            _           => (status,      "\uE916", "#9CA3AF", "#1F2126"),
        };
        Brush foreground = fg is null
            ? (Brush)Application.Current.Resources["ErrorLabelBrush"]
            : new SolidColorBrush(HexToColor(fg));
        var badge = new Border
        {
            Background = bg is null
                ? (Brush)Application.Current.Resources["ErrorTintBrush"]
                : new SolidColorBrush(HexToColor(bg)),
            BorderBrush = fg is null
                ? new SolidColorBrush(((SolidColorBrush)Application.Current.Resources["ErrorBrush"]).Color) { Opacity = 0.2 }
                : new SolidColorBrush(HexToColor(fg) with { A = 0x55 }),
            BorderThickness = new Thickness(1),
            Height = 22,
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(10, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(new FontIcon { Glyph = glyph, FontSize = 11, Foreground = foreground });
        row.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 11,
            FontWeight = FontWeights.Medium,
            Foreground = foreground,
            VerticalAlignment = VerticalAlignment.Center,
        });
        badge.Child = row;
        return badge;
    }

    // ----- Run summary card -----
    private void RebuildRunSummaryCard()
    {
        RunSummaryContainer.Children.Clear();
        var run = ViewModel.DisplayRun;

        // Title/subtitle state
        RunSummaryTitle.Text = ViewModel.SelectedRunId != null ? L("web.settings.historyImport.selectedImport.title", "Selected import") : L("web.settings.historyImport.latestImport.title", "Latest import");
        RunSummarySubtitle.Text = ViewModel.SelectedRunId != null
            ? L("web.settings.historyImport.selectedImport.description", "Details from the selected import run.")
            : L("web.settings.historyImport.latestImport.description", "Results from the most recent import run.");

        if (run == null)
        {
            RunSummaryContainer.Children.Add(new TextBlock
            {
                Text = L("web.settings.historyImport.summary.empty", "Import summaries will appear here after you start a run."),
                FontSize = 13,
                Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
            });
            return;
        }

        // Header: source + status
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, VerticalAlignment = VerticalAlignment.Center };
        header.Children.Add(new TextBlock
        {
            Text = $"{CapitalizeSource(run.SourceType)} import for {ViewModel.ImportTargetName(run)}",
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)Application.Current.Resources["PrimaryTextBrush"],
            VerticalAlignment = VerticalAlignment.Center,
        });
        header.Children.Add(BuildRunStatusBadge(run.Status));
        RunSummaryContainer.Children.Add(header);

        var relative = FormatRelativeTime(run.CreatedAt);
        if (!string.IsNullOrEmpty(relative))
        {
            RunSummaryContainer.Children.Add(new TextBlock
            {
                Text = relative,
                FontSize = 12,
                Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
            });
        }

        // Progress bar (when running and fetched > 0)
        bool isActive = run.Status == "running" || run.Status == "queued";
        if (isActive && run.Fetched > 0)
        {
            var progressValue = run.ProgressPercent;
            var progressBar = new ProgressBar
            {
                Minimum = 0,
                Maximum = 100,
                Value = Math.Clamp(progressValue, 0, 100),
                Height = 6,
                Foreground = new SolidColorBrush(HexToColor("#FBBF24")),
                Background = new SolidColorBrush(HexToColor("#1F2937")),
            };
            RunSummaryContainer.Children.Add(progressBar);
            RunSummaryContainer.Children.Add(new TextBlock
            {
                Text = $"{run.Processed} / {run.Fetched} processed",
                FontSize = 12,
                Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
            });
        }

        var metrics = new List<(string Label, int Value, string? AccentColor)>
        {
            (L("web.settings.historyImport.metric.fetched", "Fetched"), run.Fetched, null),
            (L("web.settings.historyImport.metric.matched", "Matched"), run.Matched, "#4ADE80"),
            (L("web.settings.historyImport.metric.unmatched", "Unmatched"), run.Unmatched, "#FBBF24"),
            (L("web.settings.historyImport.metric.progress", "Progress"), run.ProgressUpdated, "#4ADE80"),
            (L("web.settings.historyImport.metric.history", "History"), run.HistoryCreated, "#4ADE80"),
            (L("web.settings.historyImport.metric.watchlist", "Watchlist"), run.WatchlistAdded, "#4ADE80"),
            (L("web.settings.historyImport.metric.favorites", "Favorites"), run.FavoritesImported, "#4ADE80"),
        };
        if (run.RatingsImported is { } ratingsImported)
            metrics.Add((L("web.settings.historyImport.metric.ratings", "Ratings"), ratingsImported, "#4ADE80"));
        metrics.Add((L("web.settings.historyImport.metric.skipped", "Skipped"), run.Skipped, null));

        // Official HistoryImportSettings.tsx (#5953): grid-cols-2 sm:grid-cols-3.
        var metricsGrid = new Grid { ColumnSpacing = 10, RowSpacing = 10 };
        var cards = new List<Border>(metrics.Count);
        foreach (var (label, value, accentColor) in metrics)
        {
            var box = new Border
            {
                Background = (Brush)Application.Current.Resources["SurfaceBrush"],
                BorderBrush = (Brush)Application.Current.Resources["BorderBrush"],
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(10, 8, 10, 8),
            };
            var sp = new StackPanel { Spacing = 2 };
            sp.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = 11,
                Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
            });
            sp.Children.Add(new TextBlock
            {
                Text = value.ToString("N0"),
                FontSize = 18,
                FontWeight = FontWeights.SemiBold,
                Foreground = (accentColor != null && value > 0)
                    ? new SolidColorBrush(HexToColor(accentColor))
                    : (Brush)Application.Current.Resources["PrimaryTextBrush"],
            });
            box.Child = sp;
            cards.Add(box);
            metricsGrid.Children.Add(box);
        }
        var appliedColumns = 0;
        void LayoutMetrics()
        {
            var columns = ActualWidth > 0 && ActualWidth < 640 ? 2 : 3;
            if (columns == appliedColumns) return;
            appliedColumns = columns;
            metricsGrid.ColumnDefinitions.Clear();
            metricsGrid.RowDefinitions.Clear();
            for (int c = 0; c < columns; c++) metricsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var rows = (cards.Count + columns - 1) / columns;
            for (int r = 0; r < rows; r++) metricsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (int i = 0; i < cards.Count; i++)
            {
                Grid.SetColumn(cards[i], i % columns);
                Grid.SetRow(cards[i], i / columns);
            }
        }
        LayoutMetrics();
        metricsGrid.SizeChanged += (_, _) => LayoutMetrics();
        RunSummaryContainer.Children.Add(metricsGrid);

        // Error box
        if (!string.IsNullOrEmpty(run.ErrorMessage))
        {
            var errBorder = new Border
            {
                Background = new SolidColorBrush(HexToColor("#1A0E0E")),
                BorderBrush = new SolidColorBrush(HexToColor("#3A1313")),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(14, 10, 14, 10),
            };
            var errRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            errRow.Children.Add(new FontIcon { Glyph = "\uE711", FontSize = 14, Foreground = new SolidColorBrush(HexToColor("#F87171")) });
            errRow.Children.Add(new TextBlock
            {
                Text = run.ErrorMessage,
                FontSize = 13,
                Foreground = new SolidColorBrush(HexToColor("#F87171")),
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 540,
            });
            errBorder.Child = errRow;
            RunSummaryContainer.Children.Add(errBorder);
        }

        // Warnings
        if (run.Warnings != null && run.Warnings.Count > 0)
        {
            RunSummaryContainer.Children.Add(new TextBlock
            {
                Text = L("web.settings.historyImport.warnings", "Warnings"),
                FontSize = 13,
                FontWeight = FontWeights.Medium,
                Foreground = (Brush)Application.Current.Resources["PrimaryTextBrush"],
                Margin = new Thickness(0, 6, 0, 0),
            });
            foreach (var w in run.Warnings)
            {
                var wRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                wRow.Children.Add(new FontIcon { Glyph = "\uE7BA", FontSize = 12, Foreground = new SolidColorBrush(HexToColor("#FBBF24")), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) });
                wRow.Children.Add(new TextBlock
                {
                    Text = w,
                    FontSize = 12,
                    Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
                    TextWrapping = TextWrapping.Wrap,
                    MaxWidth = 540,
                });
                RunSummaryContainer.Children.Add(wRow);
            }
        }

        // Unmatched samples
        if (run.UnmatchedSamples != null && run.UnmatchedSamples.Count > 0)
        {
            RunSummaryContainer.Children.Add(new TextBlock
            {
                Text = L("web.settings.historyImport.unmatchedExamples", "Unmatched examples"),
                FontSize = 13,
                FontWeight = FontWeights.Medium,
                Foreground = (Brush)Application.Current.Resources["PrimaryTextBrush"],
                Margin = new Thickness(0, 6, 0, 0),
            });
            foreach (var s in run.UnmatchedSamples)
            {
                var card = new Border
                {
                    Background = (Brush)Application.Current.Resources["SurfaceBrush"],
                    BorderBrush = (Brush)Application.Current.Resources["BorderBrush"],
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(12, 8, 12, 8),
                };
                var sp = new StackPanel { Spacing = 2 };
                var titleText = s.Year > 0 ? $"{s.Title} ({s.Year})" : s.Title;
                sp.Children.Add(new TextBlock
                {
                    Text = titleText,
                    FontSize = 13,
                    FontWeight = FontWeights.Medium,
                    Foreground = (Brush)Application.Current.Resources["PrimaryTextBrush"],
                });
                sp.Children.Add(new TextBlock
                {
                    Text = $"{s.Kind} · {s.Reason}",
                    FontSize = 11,
                    Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
                });
                card.Child = sp;
                RunSummaryContainer.Children.Add(card);
            }
        }
    }

    // ----- Event channel wiring -----
    private Core.Services.EventChannelClient? _importEventsClient;
    private bool _importTabInitialized;

    private async Task EnsureImportTabLoadedAsync()
    {
        if (_importTabInitialized) return;
        _importTabInitialized = true;

        var loadTask = ViewModel.LoadImportTabCommand.ExecuteAsync(null);
        UpdateImportPanelVisibility();
        await loadTask;
        RebuildImportSourcesCombos();
        RebuildImportProfilesCombo();
        RebuildRunSummaryCard();
        RebuildImportRunCards();
        UpdateImportPanelVisibility();

        // Start the event channel subscription for live run updates.
        StartImportEventSubscription();
    }

    private void StartImportEventSubscription()
    {
        try
        {
            _importEventsClient ??= App.Services.GetRequiredService<Core.Services.EventChannelClient>();
            _importEventsClient.SnapshotReceived -= OnImportEventSnapshot;
            _importEventsClient.EventReceived -= OnImportEventFrame;
            _importEventsClient.SnapshotReceived += OnImportEventSnapshot;
            _importEventsClient.EventReceived += OnImportEventFrame;
            _importEventsClient.Start("history_import");
        }
        catch { /* Best-effort — polling fallback is via LoadImportRunsAsync on entry */ }
    }

    private void StopImportEventSubscription()
    {
        if (_importEventsClient == null) return;
        _importEventsClient.SnapshotReceived -= OnImportEventSnapshot;
        _importEventsClient.EventReceived -= OnImportEventFrame;
        _importEventsClient.Stop();
    }

    private void OnImportEventSnapshot(string channel, System.Text.Json.JsonElement data)
    {
        if (channel != "history_import" || data.ValueKind != System.Text.Json.JsonValueKind.Array) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            foreach (var element in data.EnumerateArray())
            {
                var run = DeserializeHistoryImportRun(element);
                if (run != null) ViewModel.ApplyImportRunUpdate(run);
            }
            // Snapshots contain active runs only, even if a run completed while disconnected.
            _ = ViewModel.LoadImportRunsCommand.ExecuteAsync(null);
        });
    }

    private void OnImportEventFrame(string channel, string eventName, System.Text.Json.JsonElement data)
    {
        if (channel != "history_import") return;
        DispatcherQueue.TryEnqueue(() =>
        {
            var run = DeserializeHistoryImportRun(data);
            if (run != null) ViewModel.ApplyImportRunUpdate(run);
        });
    }

    private static HistoryImportRun? DeserializeHistoryImportRun(System.Text.Json.JsonElement el)
    {
        if (el.ValueKind != System.Text.Json.JsonValueKind.Object) return null;
        try
        {
            // Reuse the API client's snake-case options.
            var options = new System.Text.Json.JsonSerializerOptions
            {
                PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.SnakeCaseLower,
                TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
            };
            return System.Text.Json.JsonSerializer.Deserialize<HistoryImportRun>(el.GetRawText(), options);
        }
        catch
        {
            return null;
        }
    }

    // ----- Helpers -----
    private static string CapitalizeSource(string s)
    {
        if (string.IsNullOrEmpty(s)) return s;
        return char.ToUpperInvariant(s[0]) + s[1..];
    }

    private static Windows.UI.Color HexToColor(string hex)
    {
        hex = hex.TrimStart('#');
        if (hex.Length == 6) hex = "FF" + hex;
        uint value = Convert.ToUInt32(hex, 16);
        return Windows.UI.Color.FromArgb(
            (byte)((value >> 24) & 0xFF),
            (byte)((value >> 16) & 0xFF),
            (byte)((value >> 8) & 0xFF),
            (byte)(value & 0xFF));
    }

    private static string FormatRelativeTime(string iso)
    {
        if (!DateTime.TryParse(iso, out var dt)) return "";
        var diff = DateTimeOffset.UtcNow - dt.ToUniversalTime();
        if (diff.TotalSeconds < 60) return L("web.settings.webhooks.justNow", "just now");
        if (diff.TotalMinutes < 60) return L("web.settings.webhooks.minutesAgo", $"{(int)diff.TotalMinutes}m ago", Args(("minutes", Count((int)diff.TotalMinutes))));
        if (diff.TotalHours < 24) return L("web.settings.webhooks.hoursAgo", $"{(int)diff.TotalHours}h ago", Args(("hours", Count((int)diff.TotalHours))));
        if (diff.TotalDays < 7) return L("web.settings.webhooks.daysAgo", $"{(int)diff.TotalDays}d ago", Args(("days", Count((int)diff.TotalDays))));
        return DateTimeDisplay.FormatDate(dt, medium: true);
    }

    // ===== Plugin Settings Handlers =====

    private void PluginSettings_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        RebuildPluginCards();
    }

    private void RebuildPluginCards()
    {
        PluginCardsContainer.Children.Clear();

        if (ViewModel.PluginSettingsList.Count == 0)
        {
            PluginCardsContainer.Children.Add(new TextBlock
            {
                Text = "No plugins with user settings installed.",
                FontSize = 13,
                Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
            });
            return;
        }

        foreach (var plugin in ViewModel.PluginSettingsList)
        {
            PluginCardsContainer.Children.Add(BuildPluginCard(plugin));
        }
    }

    private Border BuildPluginCard(PluginSettingsSummary plugin)
    {
        var card = new Border
        {
            Background = (Brush)Application.Current.Resources["CardBackgroundBrush"],
            CornerRadius = new CornerRadius(27.2),
            Padding = new Thickness(24, 20, 24, 20),
            BorderBrush = (Brush)Application.Current.Resources["BorderBrush"],
            BorderThickness = new Thickness(1),
        };

        var stack = new StackPanel { Spacing = 16 };

        // Header: plugin ID + version
        var headerRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        headerRow.Children.Add(new TextBlock
        {
            Text = plugin.PluginId,
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)Application.Current.Resources["PrimaryTextBrush"],
        });
        headerRow.Children.Add(new Border
        {
            Background = (Brush)Application.Current.Resources["SurfaceBrush"],
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2, 6, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = $"v{plugin.Version}",
                FontSize = 11,
                Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
            },
        });
        stack.Children.Add(headerRow);

        // Get current values for this plugin
        ViewModel.PluginSettingsValues.TryGetValue(plugin.Id, out var currentValues);
        currentValues ??= new Dictionary<string, string>();
        ViewModel.PluginSettingsValues[plugin.Id] = currentValues;

        // Dynamic form fields based on UserConfigSchema
        foreach (var schema in plugin.UserConfigSchema)
        {
            if (schema.AdminForm?.Fields == null)
            {
                var input = new TextBox { Header = schema.Title, Text = currentValues.GetValueOrDefault(schema.Key) ?? "", PlaceholderText = schema.Description ?? "", HorizontalAlignment = HorizontalAlignment.Stretch };
                input.TextChanged += (_, _) => currentValues[schema.Key] = input.Text;
                stack.Children.Add(input);
                continue;
            }

            foreach (var field in schema.AdminForm.Fields)
            {
                var fieldStack = new StackPanel { Spacing = 4 };

                // Label
                fieldStack.Children.Add(new TextBlock
                {
                    Text = field.Label,
                    FontSize = 13,
                    FontWeight = FontWeights.Medium,
                    Foreground = (Brush)Application.Current.Resources["PrimaryTextBrush"],
                });

                if (!string.IsNullOrEmpty(field.Description))
                {
                    fieldStack.Children.Add(new TextBlock
                    {
                        Text = field.Description,
                        FontSize = 12,
                        Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
                        TextWrapping = TextWrapping.Wrap,
                    });
                }

                currentValues.TryGetValue(field.Key, out var currentVal);

                switch (field.Control.ToUpperInvariant())
                {
                    case "SELECT" when field.Options != null:
                    {
                        var combo = new ComboBox { Width = 300 };
                        foreach (var opt in field.Options)
                        {
                            var comboItem = new ComboBoxItem { Content = opt.Label, Tag = opt.Value };
                            combo.Items.Add(comboItem);
                            if (opt.Value == currentVal)
                                combo.SelectedItem = comboItem;
                        }
                        var capturedKey = field.Key;
                        var capturedId = plugin.Id;
                        combo.SelectionChanged += (_, _) =>
                        {
                            if (combo.SelectedItem is ComboBoxItem selItem && selItem.Tag is string val)
                            {
                                if (ViewModel.PluginSettingsValues.TryGetValue(capturedId, out var vals))
                                    vals[capturedKey] = val;
                            }
                        };
                        fieldStack.Children.Add(combo);
                        break;
                    }
                    case "TOGGLE":
                    {
                        var toggle = new ToggleSwitch
                        {
                            IsOn = currentVal == "true",
                            OnContent = "",
                            OffContent = "",
                        };
                        var capturedKey = field.Key;
                        var capturedId = plugin.Id;
                        toggle.Toggled += (_, _) =>
                        {
                            if (ViewModel.PluginSettingsValues.TryGetValue(capturedId, out var vals))
                                vals[capturedKey] = toggle.IsOn ? "true" : "false";
                        };
                        fieldStack.Children.Add(toggle);
                        break;
                    }
                    default: // TEXT, TEXTAREA
                    {
                        var textBox = new TextBox
                        {
                            Text = currentVal ?? "",
                            PlaceholderText = field.Placeholder ?? "",
                            Width = 360,
                            HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Left,
                        };
                        if (field.Secret)
                        {
                            // Use PasswordBox-like styling
                        }
                        if (field.Multiline)
                        {
                            textBox.AcceptsReturn = true;
                            textBox.TextWrapping = TextWrapping.Wrap;
                            textBox.MinHeight = 80;
                        }
                        var capturedKey = field.Key;
                        var capturedId = plugin.Id;
                        textBox.TextChanged += (_, _) =>
                        {
                            if (ViewModel.PluginSettingsValues.TryGetValue(capturedId, out var vals))
                                vals[capturedKey] = textBox.Text;
                        };
                        fieldStack.Children.Add(textBox);
                        break;
                    }
                }

                stack.Children.Add(fieldStack);
            }
        }

        // Save button
        var saveBtn = new Button
        {
            Content = L("common.save", "Save"),
            Style = (Style)Application.Current.Resources["AccentButtonStyle"],
            Padding = new Thickness(16, 8, 16, 8),
        };
        var pluginId = plugin.Id;
        saveBtn.Click += async (_, _) =>
        {
            await ViewModel.SavePluginSettingsCommand.ExecuteAsync(pluginId);
        };
        stack.Children.Add(saveBtn);

        var routes = new WrapPanel { HorizontalSpacing = 8, VerticalSpacing = 8 };
        foreach (var route in plugin.Routes.Where(route => route.Navigable && route.Access != "admin"))
        {
            var label = string.IsNullOrWhiteSpace(route.NavigationLabel) ? route.Path : route.NavigationLabel;
            var open = new Button { Content = label, Style = (Style)Application.Current.Resources["SecondaryButtonStyle"] };
            open.Click += (_, _) => App.Services.GetRequiredService<NavigationService>().Navigate<PluginRoutePage>(new PluginRoutePage.NavigationArgs(plugin.Id, route.Path, label));
            routes.Children.Add(open);
        }
        if (routes.Children.Count > 0) stack.Children.Add(routes);
        card.Child = stack;
        return card;
    }

    // ===== Helper =====
    private static Windows.UI.Color ColorFromHex(string hex)
    {
        hex = hex.TrimStart('#');
        byte a = 0xFF;
        byte r, g, b;

        if (hex.Length == 8)
        {
            a = Convert.ToByte(hex[..2], 16);
            r = Convert.ToByte(hex[2..4], 16);
            g = Convert.ToByte(hex[4..6], 16);
            b = Convert.ToByte(hex[6..8], 16);
        }
        else if (hex.Length == 6)
        {
            r = Convert.ToByte(hex[..2], 16);
            g = Convert.ToByte(hex[2..4], 16);
            b = Convert.ToByte(hex[4..6], 16);
        }
        else
        {
            r = g = b = 0;
        }

        return Windows.UI.Color.FromArgb(a, r, g, b);
    }

    // ===== Watch Providers Tab =====

    private async Task LoadWatchProvidersAsync()
    {
        _watchProviderRead?.Cancel();
        using var owner = _watchProviderRead = new CancellationTokenSource();
        try
        {
            await ViewModel.LoadWatchProvidersAsync(owner.Token);
            if (!owner.IsCancellationRequested) RebuildWatchProviderCards();
        }
        finally
        {
            if (ReferenceEquals(_watchProviderRead, owner)) _watchProviderRead = null;
        }
    }

    private void WatchProviderCards_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        RebuildWatchProviderCards();
    }

    private void RebuildWatchProviderCards()
    {
        WatchProvidersCardsPanel.Children.Clear();

        var hasProviders = ViewModel.WatchProviderCards.Count > 0;
        NoWatchProvidersText.Visibility = hasProviders ? Visibility.Collapsed : Visibility.Visible;
        if (!hasProviders) return;

        foreach (var card in ViewModel.WatchProviderCards)
            WatchProvidersCardsPanel.Children.Add(BuildWatchProviderCard(card));
    }

    private Border BuildWatchProviderCard(WatchProviderCardViewModel vm)
    {
        var connection = vm.Connection;
        var latestRun = vm.LatestRun;
        var displayName = vm.DisplayName;
        var showAuth = vm.AuthSession != null && !vm.Connected;
        var showApiKey = vm.ApiKeyPromptVisible && vm.UsesApiKey && !vm.Connected;
        var hasError = !string.IsNullOrWhiteSpace(latestRun?.Error) || !string.IsNullOrWhiteSpace(connection?.LastError);
        var statusText = showAuth ? L("web.settings.watchProviders.status.activationPending", "Activation pending") : showApiKey ? L("web.settings.watchProviders.status.apiKeyRequired", "API key required") : vm.Connected ? hasError ? L("web.settings.watchProviders.status.syncError", "Sync error") : L("web.settings.watchProviders.status.connected", "Connected") : L("web.settings.watchProviders.status.notConnected", "Not connected");
        var statusKind = showAuth || showApiKey ? "pending" : vm.Connected ? hasError ? "error" : "connected" : "muted";

        var card = new Border
        {
            Background = (Brush)Application.Current.Resources["CardBackgroundBrush"],
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(20, 18, 20, 18),
            BorderBrush = (Brush)Application.Current.Resources["BorderBrush"],
            BorderThickness = new Thickness(1),
        };

        var outer = new StackPanel { Spacing = 16 };

        var header = new Grid { ColumnSpacing = 16 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleStack = new StackPanel { Spacing = 4 };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        titleRow.Children.Add(new TextBlock
        {
            Text = displayName,
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)Application.Current.Resources["PrimaryTextBrush"],
            VerticalAlignment = VerticalAlignment.Center,
        });
        titleRow.Children.Add(BuildWatchProviderStatusPill(statusText, statusKind));
        titleStack.Children.Add(titleRow);
        titleStack.Children.Add(new TextBlock
        {
            Text = GetWatchProviderSubtitle(vm),
            FontSize = 13,
            Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
            TextWrapping = TextWrapping.Wrap,
        });
        Grid.SetColumn(titleStack, 0);
        header.Children.Add(titleStack);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Top };
        if (showAuth || showApiKey)
        {
            // The active auth block owns its close action, matching the WebUI.
        }
        else if (vm.Connected)
        {
            var syncButton = new Button
            {
                Content = IsWatchProviderRunActive(latestRun) ? L("web.settings.watchProviders.syncing", "Syncing...") : L("web.settings.watchProviders.syncNow", "Sync now"),
                Style = (Style)Application.Current.Resources["OutlineButtonStyle"],
                Padding = new Thickness(12, 7, 12, 7),
                FontSize = 13,
                IsEnabled = !vm.IsBusy && !IsWatchProviderRunActive(latestRun),
            };
            syncButton.Click += async (_, _) =>
            {
                await ViewModel.TriggerWatchProviderSyncAsync(vm);
                RebuildWatchProviderCards();
            };
            actions.Children.Add(syncButton);

            var disconnectButton = new Button
            {
                Content = L("web.settings.watchProviders.disconnect", "Disconnect"),
                Style = (Style)Application.Current.Resources["SecondaryButtonStyle"],
                Padding = new Thickness(12, 7, 12, 7),
                FontSize = 13,
                IsEnabled = !vm.IsBusy,
            };
            disconnectButton.Click += async (_, _) =>
            {
                var dialog = new ContentDialog
                {
                    Title = L("web.settings.watchProviders.disconnectConfirm", $"Disconnect {displayName}?", Args(("provider", displayName))),
                    PrimaryButtonText = L("web.settings.watchProviders.disconnect", "Disconnect"),
                    PrimaryButtonStyle = (Style)Application.Current.Resources["DestructiveButtonStyle"],
                    CloseButtonText = L("common.cancel", "Cancel"),
                    XamlRoot = XamlRoot,
                    DefaultButton = ContentDialogButton.Close,
                };
                if (await dialog.ShowAsync() == ContentDialogResult.Primary)
                {
                    await ViewModel.DeleteWatchProviderConnectionAsync(vm);
                    RebuildWatchProviderCards();
                }
            };
            actions.Children.Add(disconnectButton);
        }
        else
        {
            var connect = new Button
            {
                Content = vm.CredentialsConfigured ? L("web.settings.watchProviders.connect", "Connect") : "Credentials required",
                Style = (Style)Application.Current.Resources["AccentButtonStyle"],
                Padding = new Thickness(12, 7, 12, 7),
                FontSize = 13,
                IsEnabled = vm.CredentialsConfigured && !vm.IsBusy,
            };
            connect.Click += async (_, _) =>
            {
                if (vm.UsesApiKey)
                {
                    vm.ApiKeyPromptVisible = true;
                }
                else
                {
                    await ViewModel.StartWatchProviderAuthAsync(vm);
                }
                RebuildWatchProviderCards();
            };
            actions.Children.Add(connect);
        }
        Grid.SetColumn(actions, 1);
        header.Children.Add(actions);
        outer.Children.Add(header);

        if (showAuth && vm.AuthSession != null)
            outer.Children.Add(BuildWatchProviderAuthPanel(vm));

        if (showApiKey)
            outer.Children.Add(BuildWatchProviderApiKeyPanel(vm));

        if (vm.Connected && connection != null)
        {
            outer.Children.Add(BuildWatchProviderStats(connection, latestRun));
            var toggles = new StackPanel { Spacing = 8 };
            toggles.Children.Add(BuildWatchProviderToggle(vm, "import_watched_enabled", L("web.settings.watchProviders.toggle.importWatched.label", "Import watched history"), L("web.settings.watchProviders.toggle.importWatched.description", $"Bring completed {displayName} plays into this profile.", Args(("provider", displayName))), connection.ImportWatchedEnabled));
            toggles.Children.Add(BuildWatchProviderToggle(vm, "import_progress_enabled", L("web.settings.watchProviders.toggle.importProgress.label", "Import paused progress"), L("web.settings.watchProviders.toggle.importProgress.description", $"Use newer {displayName} resume points when local progress is older.", Args(("provider", displayName))), connection.ImportProgressEnabled));
            toggles.Children.Add(BuildWatchProviderToggle(vm, "export_watched_enabled", L("web.settings.watchProviders.toggle.exportWatched.label", "Send watched changes"), L("web.settings.watchProviders.toggle.exportWatched.description", "Send local watched marks and completed plays to this provider."), connection.ExportWatchedEnabled));

            var favoritesSupported = connection.Capabilities.ImportFavorites || connection.Capabilities.ExportFavorites;
            if (favoritesSupported)
            {
                var favoritesEnabled = connection.ImportFavoritesEnabled || connection.ExportFavoritesEnabled;
                toggles.Children.Add(BuildWatchProviderToggle(vm, "favorites_sync", L("web.settings.watchProviders.toggle.favorites.label", "Sync favorites"), $"Import {displayName} favorites and send local favorite adds.", favoritesEnabled, async isOn =>
                {
                    await ViewModel.UpdateWatchProviderConnectionAsync(vm, new Dictionary<string, object?>
                    {
                        ["import_favorites_enabled"] = isOn,
                        ["export_favorites_enabled"] = isOn,
                        ["sync_favorite_removals_enabled"] = isOn ? connection.SyncFavoriteRemovalsEnabled : false,
                    });
                }));
            }

            if (connection.Capabilities.RemoveFavorites)
            {
                var favoritesEnabled = connection.ImportFavoritesEnabled || connection.ExportFavoritesEnabled;
                toggles.Children.Add(BuildWatchProviderToggle(vm, "sync_favorite_removals_enabled", L("web.settings.watchProviders.toggle.favoriteRemovals.label", "Sync favorite removals"), "Remove provider-synced favorites on the other side when explicitly unfavorited.", connection.SyncFavoriteRemovalsEnabled, isEnabled: favoritesEnabled));
            }

            if (connection.Capabilities.ScrobblePlayback)
                toggles.Children.Add(BuildWatchProviderToggle(vm, "scrobble_enabled", L("web.settings.watchProviders.toggle.scrobble.label", "Scrobble playback"), L("web.settings.watchProviders.toggle.scrobble.description", "Report starts, pauses, resumes, and stops live during playback."), connection.ScrobbleEnabled));

            if (connection.Capabilities.ImportWatchlist)
                toggles.Children.Add(BuildWatchProviderToggle(vm, "import_watchlist_enabled", "Import watchlist", $"Bring your {displayName} watchlist into this profile.", connection.ImportWatchlistEnabled));
            if (connection.Capabilities.ExportWatchlist)
                toggles.Children.Add(BuildWatchProviderToggle(vm, "export_watchlist_enabled", "Send watchlist", "Send local watchlist additions to this provider.", connection.ExportWatchlistEnabled));
            if (connection.Capabilities.RemoveWatchlist)
                toggles.Children.Add(BuildWatchProviderToggle(vm, "sync_watchlist_removals_enabled", L("web.settings.watchProviders.toggle.watchlistRemovals.label", "Sync watchlist removals"), "Remove items on the other side when removed locally.", connection.SyncWatchlistRemovalsEnabled,
                    isEnabled: connection.ImportWatchlistEnabled || connection.ExportWatchlistEnabled));
            if (connection.Capabilities.ProvidesWatchlistOrder)
                toggles.Children.Add(BuildWatchProviderToggle(vm, "sync_watchlist_order_enabled", L("web.settings.watchProviders.toggle.watchlistOrder.label", "Mirror watchlist order"), $"Match the {displayName} watchlist order.", connection.SyncWatchlistOrderEnabled, isEnabled: connection.ImportWatchlistEnabled));
            if (connection.Capabilities.ImportRatings)
                toggles.Children.Add(BuildWatchProviderToggle(vm, "import_ratings_enabled", L("web.settings.watchProviders.toggle.importRatings.label", "Import ratings"), $"Bring {displayName} movie and show ratings in. A 7/10 becomes 3.5 stars.", connection.ImportRatingsEnabled));
            if (connection.Capabilities.ExportRatings)
                toggles.Children.Add(BuildWatchProviderToggle(vm, "export_ratings_enabled", L("web.settings.watchProviders.toggle.exportRatings.label", "Send ratings"), $"Send your ratings to {displayName} and clear ones you remove. 3.5 stars becomes 7/10.", connection.ExportRatingsEnabled));
            if (connection.Capabilities.SyncDropped)
                toggles.Children.Add(BuildWatchProviderToggle(vm, "sync_dropped_enabled", L("web.settings.watchProviders.toggle.syncDropped.label", "Sync dropped shows"), "Dropped shows leave Continue Watching and Next Up. Watching again restores them.", connection.SyncDroppedEnabled));

            if (!string.IsNullOrWhiteSpace(vm.SettingsError)) toggles.Children.Insert(0, ErrorText(vm.SettingsError));
            var expansion = new Expander { Header = "Sync settings", Content = toggles, IsExpanded = vm.SettingsExpanded, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            expansion.Expanding += (_, _) => vm.SettingsExpanded = true;
            expansion.Collapsed += (_, _) => vm.SettingsExpanded = false;
            outer.Children.Add(expansion);
        }

        card.Child = outer;
        return card;
    }

    private Border BuildWatchProviderAuthPanel(WatchProviderCardViewModel vm)
    {
        var session = vm.AuthSession!;
        var panel = new Border
        {
            Background = (Brush)Application.Current.Resources["SurfaceBrush"],
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(16),
            BorderBrush = (Brush)Application.Current.Resources["AccentBrush"],
            BorderThickness = new Thickness(1),
            Opacity = 0.95,
        };

        var stack = new StackPanel { Spacing = 12 };
        var heading = new Grid { ColumnSpacing = 12 };
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var headingCopy = new StackPanel { Spacing = 2 };
        headingCopy.Children.Add(new TextBlock
        {
            Text = L("web.settings.watchProviders.auth.copyCodeFirst", "Copy this code first"),
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)Application.Current.Resources["PrimaryTextBrush"],
        });
        headingCopy.Children.Add(new TextBlock
        {
            Text = L("web.settings.watchProviders.auth.copyCodeHint", $"{vm.DisplayName} will ask for it after the activation page opens.", Args(("provider", vm.DisplayName))),
            FontSize = 12,
            Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
            TextWrapping = TextWrapping.Wrap,
        });
        heading.Children.Add(headingCopy);
        var cancel = new Button
        {
            Content = new FontIcon { Glyph = "\uE711", FontSize = 13 },
            Style = (Style)Application.Current.Resources["GhostButtonStyle"],
            Padding = new Thickness(6),
            IsEnabled = !vm.IsBusy,
        };
        AutomationProperties.SetName(cancel, L("web.settings.watchProviders.auth.cancel", "Cancel activation"));
        cancel.Click += (_, _) =>
        {
            vm.AuthSession = null;
            RebuildWatchProviderCards();
        };
        Grid.SetColumn(cancel, 1);
        heading.Children.Add(cancel);
        stack.Children.Add(heading);

        var codeRow = new Grid { ColumnSpacing = 8 };
        codeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        codeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var codeBox = new Border
        {
            Background = (Brush)Application.Current.Resources["AppBackgroundBrush"],
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 8, 14, 8),
            BorderBrush = (Brush)Application.Current.Resources["BorderBrush"],
            BorderThickness = new Thickness(1),
            Child = new TextBlock
            {
                Text = session.UserCode,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 18,
                FontWeight = FontWeights.SemiBold,
                CharacterSpacing = 180,
                Foreground = (Brush)Application.Current.Resources["PrimaryTextBrush"],
                HorizontalAlignment = HorizontalAlignment.Center,
            },
        };
        codeRow.Children.Add(codeBox);

        var copy = new Button
        {
            Content = new FontIcon { Glyph = "\uE8C8", FontSize = 16 },
            Style = (Style)Application.Current.Resources["OutlineButtonStyle"],
            Padding = new Thickness(10),
        };
        AutomationProperties.SetName(copy, L("web.settings.watchProviders.auth.copyCode", "Copy code"));
        ToolTipService.SetToolTip(copy, L("web.settings.watchProviders.auth.copyCode", "Copy code"));
        copy.Click += (_, _) =>
        {
            var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
            package.SetText(session.UserCode);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
        };
        Grid.SetColumn(copy, 1);
        codeRow.Children.Add(copy);
        stack.Children.Add(codeRow);

        var actionRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var open = new Button
        {
            Content = L("web.settings.watchProviders.auth.openActivation", $"Open {vm.DisplayName} activation", Args(("provider", vm.DisplayName))),
            Style = (Style)Application.Current.Resources["OutlineButtonStyle"],
            Padding = new Thickness(12, 8, 12, 8),
            FontSize = 13,
            IsEnabled = !string.IsNullOrWhiteSpace(session.VerificationUrl),
        };
        open.Click += (_, _) =>
        {
            var toast = App.Services.GetRequiredService<ToastService>();
            if (!ExternalBrowserUrlPolicy.TryGetSafeUri(session.VerificationUrl, out var verificationUri))
            {
                toast.Error("The server returned an invalid activation URL.");
                return;
            }

            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(verificationUri.AbsoluteUri)
                {
                    UseShellExecute = true,
                });
            }
            catch (Exception ex)
            {
                toast.Error(ex, $"Could not open the activation page: {ex.DisplayMessage()}");
            }
        };
        actionRow.Children.Add(open);

        var poll = new Button
        {
            Content = L("web.settings.watchProviders.auth.entered", "I've entered it"),
            Style = (Style)Application.Current.Resources["AccentButtonStyle"],
            Padding = new Thickness(12, 8, 12, 8),
            FontSize = 13,
            IsEnabled = !vm.IsBusy,
        };
        poll.Click += async (_, _) =>
        {
            await ViewModel.PollWatchProviderAuthAsync(vm);
            RebuildWatchProviderCards();
        };
        actionRow.Children.Add(poll);
        stack.Children.Add(actionRow);

        panel.Child = stack;
        return panel;
    }

    private Border BuildWatchProviderApiKeyPanel(WatchProviderCardViewModel vm)
    {
        var panel = new Border
        {
            Background = (Brush)Application.Current.Resources["SurfaceBrush"],
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(16),
            BorderBrush = (Brush)Application.Current.Resources["AccentBrush"],
            BorderThickness = new Thickness(1),
            Opacity = 0.95,
        };

        var stack = new StackPanel { Spacing = 12 };
        var heading = new Grid { ColumnSpacing = 12 };
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var headingCopy = new StackPanel { Spacing = 2 };
        headingCopy.Children.Add(new TextBlock
        {
            Text = L("web.settings.watchProviders.apiKey.title", $"Paste your {vm.DisplayName} API key", Args(("provider", vm.DisplayName))),
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)Application.Current.Resources["PrimaryTextBrush"],
        });
        headingCopy.Children.Add(new TextBlock
        {
            Text = L("web.settings.watchProviders.apiKey.hint", $"Find it under your account settings on the {vm.DisplayName} site.", Args(("provider", vm.DisplayName))),
            FontSize = 12,
            Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
            TextWrapping = TextWrapping.Wrap,
        });
        heading.Children.Add(headingCopy);
        var cancel = new Button
        {
            Content = new FontIcon { Glyph = "\uE711", FontSize = 13 },
            Style = (Style)Application.Current.Resources["GhostButtonStyle"],
            Padding = new Thickness(6),
            IsEnabled = !vm.IsBusy,
        };
        AutomationProperties.SetName(cancel, L("web.settings.watchProviders.apiKey.cancel", "Cancel connection"));
        cancel.Click += (_, _) =>
        {
            vm.ApiKey = "";
            vm.ApiKeyPromptVisible = false;
            RebuildWatchProviderCards();
        };
        Grid.SetColumn(cancel, 1);
        heading.Children.Add(cancel);
        stack.Children.Add(heading);

        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var keyBox = new PasswordBox
        {
            PlaceholderText = L("web.settings.watchProviders.apiKey.placeholder", "API key"),
            Password = vm.ApiKey,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 13,
            CornerRadius = new CornerRadius(10),
            MinWidth = 0,
        };
        row.Children.Add(keyBox);

        var connect = new Button
        {
            Content = vm.IsBusy ? L("web.settings.accountSignIn.connecting", "Connecting...") : L("web.settings.watchProviders.connect", "Connect"),
            Style = (Style)Application.Current.Resources["AccentButtonStyle"],
            Padding = new Thickness(12, 8, 12, 8),
            FontSize = 13,
            IsEnabled = !vm.IsBusy && !string.IsNullOrWhiteSpace(vm.ApiKey),
        };
        keyBox.PasswordChanged += (_, _) =>
        {
            vm.ApiKey = keyBox.Password;
            RefreshConnectionValidity();
        };
        void RefreshConnectionValidity()
        {
            try { ProviderConnectionConfig.Build(vm.ConnectionSchemas, vm.ConnectionConfigDraft); connect.IsEnabled = !vm.IsBusy && !string.IsNullOrWhiteSpace(keyBox.Password); }
            catch (InvalidOperationException) { connect.IsEnabled = false; }
        }
        foreach (var schema in vm.ConnectionSchemas)
        {
            var form = ProviderConnectionConfig.Form(schema); if (form == null) { if (schema.Required) stack.Children.Add(new TextBlock { Text = $"{schema.Title} requires a configuration form this client cannot display.", TextWrapping = TextWrapping.Wrap }); continue; }
            stack.Children.Add(new TextBlock { Text = schema.Title, FontWeight = FontWeights.SemiBold });
            if (!vm.ConnectionConfigDraft.TryGetValue(schema.Key, out var draft)) vm.ConnectionConfigDraft[schema.Key] = draft = [];
            var schemaForm = new ProviderSchemaForm(form, draft);
            schemaForm.Changed += RefreshConnectionValidity;
            stack.Children.Add(schemaForm);
        }
        RefreshConnectionValidity();
        connect.Click += async (_, _) =>
        {
            vm.ApiKey = keyBox.Password;
            // APIKeyConnectPanel keeps the draft and Cancel editable while the
            // submitted snapshot is pending; only the submit action is disabled.
            connect.IsEnabled = false;
            connect.Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
                Children = { new ProgressRing { IsActive = true, Width = 16, Height = 16 }, new TextBlock { Text = L("web.settings.watchProviders.connect", "Connect") } } };
            try { await ViewModel.ConnectWatchProviderApiKeyAsync(vm); }
            finally { RebuildWatchProviderCards(); }
        };
        Grid.SetColumn(connect, 1);
        row.Children.Add(connect);
        row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        void ReflowApiKeyRow()
        {
            var narrow = ActualWidth < 640;
            row.ColumnDefinitions[1].Width = narrow ? new GridLength(0) : GridLength.Auto;
            Grid.SetRow(connect, narrow ? 1 : 0); Grid.SetColumn(connect, narrow ? 0 : 1);
            row.RowSpacing = narrow ? 8 : 0;
            connect.HorizontalAlignment = narrow ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
        }
        row.SizeChanged += (_, _) => ReflowApiKeyRow();
        ReflowApiKeyRow();

        stack.Children.Add(row);
        panel.Child = stack;
        return panel;
    }

    private Border BuildWatchProviderStats(WatchProviderConnection connection, WatchProviderSyncRun? latestRun)
    {
        var shell = new Border
        {
            Background = (Brush)Application.Current.Resources["SurfaceBrush"],
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(12),
        };
        var grid = new Grid { ColumnSpacing = 16 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        AddWatchProviderStat(grid, 0, "Last sync", FormatWatchProviderLastSync(connection, latestRun));
        AddWatchProviderStat(grid, 1, "Watched / ratings", $"{latestRun?.InboundWatchedImported ?? 0:N0} watched · {latestRun?.InboundRatingsImported ?? 0:N0} ratings");
        AddWatchProviderStat(grid, 2, L("web.settings.watchProviders.stats.progress", "Progress"), L("web.settings.watchProviders.stats.resumed", $"{latestRun?.InboundProgressImported ?? 0:N0} resumed", Args(("count", Count(latestRun?.InboundProgressImported ?? 0)))));
        var exported = (latestRun?.OutboundSent ?? 0) + (latestRun?.OutboundFavoritesSent ?? 0) + (latestRun?.OutboundRatingsSent ?? 0);
        AddWatchProviderStat(grid, 3, L("web.settings.watchProviders.stats.exported", "Exported"), L("web.settings.watchProviders.stats.sent", $"{exported:N0} sent", Args(("count", Count(exported)))));
        shell.Child = grid;
        return shell;
    }

    private static void AddWatchProviderStat(Grid grid, int column, string label, string value)
    {
        var stack = new StackPanel { Spacing = 2 };
        stack.Children.Add(new TextBlock
        {
            Text = label.ToUpperInvariant(),
            FontSize = 10,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)Application.Current.Resources["TertiaryTextBrush"],
        });
        stack.Children.Add(new TextBlock
        {
            Text = value,
            FontSize = 13,
            FontWeight = FontWeights.Medium,
            Foreground = (Brush)Application.Current.Resources["PrimaryTextBrush"],
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        Grid.SetColumn(stack, column);
        grid.Children.Add(stack);
    }

    private Grid BuildWatchProviderToggle(
        WatchProviderCardViewModel vm,
        string field,
        string label,
        string description,
        bool isChecked,
        Func<bool, Task>? customSave = null,
        bool isEnabled = true)
    {
        var row = new Grid { ColumnSpacing = 16, Padding = new Thickness(0, 5, 0, 5) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var text = new StackPanel { Spacing = 2 };
        text.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 13,
            FontWeight = FontWeights.Medium,
            Foreground = (Brush)Application.Current.Resources["PrimaryTextBrush"],
        });
        text.Children.Add(new TextBlock
        {
            Text = description,
            FontSize = 12,
            Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
            TextWrapping = TextWrapping.Wrap,
        });
        row.Children.Add(text);

        var toggle = new ToggleSwitch
        {
            IsOn = isChecked,
            OnContent = "",
            OffContent = "",
            MinWidth = 64,
            IsEnabled = isEnabled && !vm.IsBusy,
        };
        toggle.Toggled += async (_, _) =>
        {
            if (customSave != null)
                await customSave(toggle.IsOn);
            else
                await ViewModel.UpdateWatchProviderConnectionAsync(vm, field, toggle.IsOn);

            RebuildWatchProviderCards();
        };
        Grid.SetColumn(toggle, 1);
        row.Children.Add(toggle);
        return row;
    }

    private Border BuildWatchProviderStatusPill(string text, string kind)
    {
        var color = kind switch
        {
            "connected" => Windows.UI.Color.FromArgb(0xFF, 52, 211, 153),
            "pending" => Windows.UI.Color.FromArgb(0xFF, 251, 191, 36),
            "error" => Windows.UI.Color.FromArgb(0xFF, 248, 113, 113),
            _ => Windows.UI.Color.FromArgb(0xFF, 148, 163, 184),
        };

        return new Border
        {
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(9, 3, 9, 3),
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0x26, color.R, color.G, color.B)),
            BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(0x40, color.R, color.G, color.B)),
            BorderThickness = new Thickness(1),
            Child = new TextBlock
            {
                Text = text,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(color),
            },
        };
    }

    private static bool IsWatchProviderRunActive(WatchProviderSyncRun? run)
        => run?.Status == "queued" || run?.Status == "running";

    private static string GetWatchProviderSubtitle(WatchProviderCardViewModel vm)
    {
        if (vm.AuthSession != null && !vm.Connected)
            return L("web.settings.watchProviders.subtitle.waitingForCode", "Waiting for you to enter the code below.");

        if (vm.ApiKeyPromptVisible && vm.UsesApiKey && !vm.Connected)
            return L("web.settings.watchProviders.subtitle.pasteApiKey", $"Paste your {vm.DisplayName} API key to finish connecting.", Args(("provider", vm.DisplayName)));

        var connection = vm.Connection;
        if (connection?.Connected == true)
        {
            var username = string.IsNullOrWhiteSpace(connection.ProviderUsername) ? vm.DisplayName : connection.ProviderUsername;
            return $"{username} · {FormatWatchProviderLastSync(connection, vm.LatestRun)}";
        }

        if (connection?.CredentialsConfigured == false)
            return "Server credentials required.";

        if (vm.UsesApiKey)
            return L("web.settings.watchProviders.subtitle.connectApiKey", $"Connect with your {vm.DisplayName} API key to import watch history and scrobble playback.", Args(("provider", vm.DisplayName)));

        return L("web.settings.watchProviders.subtitle.connect", "Connect to start importing watch history and scrobbling playback.");
    }

    private static string FormatWatchProviderLastSync(WatchProviderConnection connection, WatchProviderSyncRun? latestRun)
    {
        var candidates = new[]
        {
            latestRun?.CompletedAt,
            connection.LastInboundSyncAt,
            connection.LastProgressSyncAt,
            connection.LastOutboundSyncAt,
            connection.LastFavoritesSyncAt,
        };

        var newest = candidates
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => DateTimeOffset.TryParse(value, out var parsed) ? parsed : (DateTimeOffset?)null)
            .Where(value => value.HasValue)
            .Select(value => value!.Value)
            .OrderByDescending(value => value)
            .FirstOrDefault();

        return newest == default ? L("web.settings.watchProviders.neverSynced", "Never synced") : L("web.settings.watchProviders.synced", $"Synced {FormatWatchProviderRelativeTime(newest)}", Args(("time", FormatWatchProviderRelativeTime(newest))));
    }

    private static string FormatWatchProviderRelativeTime(DateTimeOffset timestamp)
    {
        var seconds = Math.Max(0, (int)(DateTimeOffset.Now - timestamp.ToLocalTime()).TotalSeconds);
        if (seconds < 60) return L("web.settings.watchProviders.justNow", "just now");
        var minutes = seconds / 60;
        if (minutes < 60) return L("web.settings.webhooks.minutesAgo", $"{minutes}m ago", Args(("minutes", Count(minutes))));
        var hours = minutes / 60;
        if (hours < 24) return L("web.settings.webhooks.hoursAgo", $"{hours}h ago", Args(("hours", Count(hours))));
        return L("web.settings.webhooks.daysAgo", $"{hours / 24}d ago", Args(("days", Count(hours / 24))));
    }

    // ===== Webhook Sync Tab =====

    private void SettingsBackButton_Click(object sender, RoutedEventArgs e)
    {
        var nav = App.Services.GetRequiredService<SiloPlayer.Helpers.NavigationService>();
        if (nav.CanGoBack) nav.GoBack();
        else nav.Navigate<HomePage>();
    }

    private WebhookSyncConnection? _selectedWebhookConnection;
    private readonly Dictionary<string, ComboBox> _webhookActorSelectors = new(StringComparer.Ordinal);
    private List<Profile> _webhookProfiles = [];
    private List<WebhookSyncEventLog> _webhookEvents = [];
    private int _webhookEventsPage;
    private List<PlexBrowserResource> _webhookPlexServers = [];
    private CancellationTokenSource? _webhookPlexAuthCts;
    private readonly Dictionary<string, Button> _webhookConnectionCards = new(StringComparer.Ordinal);
    private DispatcherTimer? _webhookRefreshTimer;
    private bool _webhookRefreshBusy;

    private async Task LoadWebhookConnectionsAsync()
    {
        if (CaptureWebhookOwner() is not { } owner) return;
        WebhookConnectionsPanel.Children.Clear();
        _webhookConnectionCards.Clear();
        NoConnectionsText.Text = L("web.settings.webhooks.servers.loading", "Loading connections...");
        NoConnectionsText.HorizontalAlignment = HorizontalAlignment.Left;
        NoConnectionsText.Visibility = Visibility.Visible;
        try
        {
            if (_webhookProfiles.Count == 0)
            {
                var profiles = await _webhookClient.SendRequestAsync<ProfilesResponse>(owner.Context, HttpMethod.Get, "/api/v2/profiles", null, owner.Token);
                if (!CurrentWebhook(owner)) return;
                _webhookProfiles = profiles.Profiles;
                WebhookDefaultProfileCombo.Items.Clear();
                foreach (var profile in _webhookProfiles)
                    WebhookDefaultProfileCombo.Items.Add(new ComboBoxItem { Content = profile.Name, Tag = profile.Id });
                var activeProfileId = App.Services.GetRequiredService<SettingsService>().Load().LastProfileId;
                SelectComboBoxByTag(WebhookDefaultProfileCombo, activeProfileId ?? "");
                if (WebhookDefaultProfileCombo.SelectedIndex < 0 && WebhookDefaultProfileCombo.Items.Count > 0)
                    WebhookDefaultProfileCombo.SelectedIndex = 0;
                UpdateWebhookCreateButtonState();
            }
            var api = App.Services.GetRequiredService<WebhookSyncApi>();
            var connections = await api.GetConnectionsAsync(owner.Context, owner.Token);
            if (!CurrentWebhook(owner)) return;
            NoConnectionsText.Text = L("web.settings.webhooks.servers.empty", "No webhook connections yet. Create one above to generate a provider-specific endpoint.");
            NoConnectionsText.HorizontalAlignment = HorizontalAlignment.Left;
            NoConnectionsText.Visibility = connections.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (connections.Count == 0) WebhookConnectionDetail.Visibility = Visibility.Collapsed;
            foreach (var connection in connections)
            {
                var isSelected = connection.Id == _selectedWebhookConnection?.Id;
                var card = new Button
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Background = (Brush)Application.Current.Resources[isSelected ? "SidebarAccentBrush" : "SurfaceBrush"],
                    BorderBrush = (Brush)Application.Current.Resources["BorderBrush"],
                    BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14), Padding = new Thickness(14),
                };
                var row = new Grid { ColumnSpacing = 12 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var identity = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                identity.Children.Add(new Border
                {
                    Width = 8,
                    Height = 8,
                    CornerRadius = new CornerRadius(4),
                    VerticalAlignment = VerticalAlignment.Center,
                    Background = (Brush)Application.Current.Resources[WebhookHealth(connection) switch
                    {
                        "Healthy" => "SuccessBrush",
                        "Needs attention" => "ErrorBrush",
                        _ => "WarningBrush",
                    }],
                });
                identity.Children.Add(new TextBlock { Text = connection.ServerName, FontWeight = FontWeights.SemiBold, FontSize = 14 });
                identity.Children.Add(new TextBlock { Text = FormatWebhookProvider(connection.Provider), FontSize = 11, Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"], VerticalAlignment = VerticalAlignment.Center });
                var info = new StackPanel { Spacing = 3 };
                info.Children.Add(identity);
                info.Children.Add(new TextBlock
                {
                    Text = $"{connection.UserCount} user{(connection.UserCount == 1 ? "" : "s")}" +
                           (connection.LastWebhookReceivedAt.HasValue ? $" · last event {DateTimeDisplay.FormatDateTime(connection.LastWebhookReceivedAt.Value)}" : ""),
                    FontSize = 12, Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
                });
                row.Children.Add(info);
                var health = BuildWebhookHealthBadge(connection);
                Grid.SetColumn(health, 1); row.Children.Add(health);
                card.Content = row;
                card.Click += async (_, _) => { if (CurrentWebhook(owner)) await SelectWebhookConnectionAsync(connection); };
                _webhookConnectionCards[connection.Id] = card;
                WebhookConnectionsPanel.Children.Add(card);
            }
            if (connections.Count > 0)
            {
                var selected = connections.FirstOrDefault(connection => connection.Id == _selectedWebhookConnection?.Id) ?? connections[0];
                await SelectWebhookConnectionAsync(selected);
            }
            if (CurrentWebhook(owner)) EnsureWebhookRefreshTimer();
        }
        catch (Exception ex)
        {
            // Transport catch-up retires a dispatched read, not its manager;
            // read again instead of leaving the loading state behind.
            var retiredRead = ex is OperationCanceledException && !_webhookClient.IsCurrentContext(owner.Context);
            if (!CurrentWebhook(owner)) return;
            if (retiredRead) { await LoadWebhookConnectionsAsync(); return; }
            if (ex is OperationCanceledException) return;
            WebhookFailure(owner, ex);
            NoConnectionsText.Text = "Could not load webhook connections: " + AuthorizationPolicy.HouseholdManagementGuidance(ex);
            NoConnectionsText.Visibility = Visibility.Visible;
        }
    }

    private static string WebhookHealth(WebhookSyncConnection connection)
    {
        if (connection.LastWebhookErrorAt.HasValue &&
            (!connection.LastWebhookReceivedAt.HasValue || connection.LastWebhookErrorAt > connection.LastWebhookReceivedAt)) return "Needs attention";
        if (connection.LastWebhookReceivedAt.HasValue) return "Healthy";
        if (!string.IsNullOrWhiteSpace(connection.LastWebhookErrorMessage)) return "Needs attention";
        return "Waiting for first delivery";
    }

    /// <summary>Display text for a <see cref="WebhookHealth"/> state; the state itself stays the stable English value.</summary>
    private static string WebhookHealthText(string health) => health switch
    {
        "Healthy" => L("web.settings.webhooks.health.healthy", "Healthy"),
        "Needs attention" => L("web.settings.webhooks.health.error", "Needs attention"),
        _ => L("web.settings.webhooks.health.waiting", "Waiting for first delivery"),
    };

    private void EnsureWebhookRefreshTimer()
    {
        if (_webhookRefreshTimer == null)
        {
            _webhookRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
            _webhookRefreshTimer.Tick += async (_, _) =>
            {
                if (_webhookRefreshBusy || _selectedWebhookConnection == null || CaptureWebhookOwner() is not { } owner) return;
                var connectionId = _selectedWebhookConnection.Id;
                _webhookRefreshBusy = true;
                try
                {
                    var events = await App.Services.GetRequiredService<WebhookSyncApi>()
                        .GetEventsAsync(owner.Context, connectionId, ct: owner.Token);
                    if (!CurrentWebhook(owner) || _selectedWebhookConnection?.Id != connectionId) return;
                    _webhookEvents = events;
                    BuildWebhookEvents();
                }
                catch (Exception ex) { WebhookFailure(owner, ex, silentTransient: true); }
                finally { if (CurrentWebhook(owner)) _webhookRefreshBusy = false; }
            };
        }
        _webhookRefreshTimer.Stop();
        _webhookRefreshTimer.Start();
    }

    private static string FormatWebhookProvider(string provider)
        => string.IsNullOrWhiteSpace(provider)
            ? "Unknown"
            : char.ToUpperInvariant(provider[0]) + provider[1..];

    private static Border BuildWebhookHealthBadge(WebhookSyncConnection connection)
    {
        var health = WebhookHealth(connection);
        var brushKey = health switch
        {
            "Healthy" => "SuccessBrush",
            "Needs attention" => "ErrorBrush",
            _ => "WarningBrush",
        };
        var foreground = (Brush)Application.Current.Resources[brushKey];
        return new Border
        {
            BorderBrush = foreground,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 3, 8, 3),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = WebhookHealthText(health), FontSize = 10, Foreground = foreground },
        };
    }

    private void WebhookProviderCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (WebhookPlexAuthPanel == null) return;
        var provider = (WebhookProviderCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "plex";
        var isPlex = provider == "plex";
        WebhookPlexAuthPanel.Visibility = isPlex ? Visibility.Visible : Visibility.Collapsed;
        WebhookManualServerPanel.Visibility = isPlex ? Visibility.Collapsed : Visibility.Visible;
        WebhookManualServerName.PlaceholderText = provider == "emby" ? L("web.settings.webhooks.add.embyNamePlaceholder", "My Emby Server") : L("web.settings.webhooks.add.jellyfinNamePlaceholder", "My Jellyfin Server");
        UpdateWebhookCreateButtonState();
    }

    private void WebhookCreateField_Changed(object sender, RoutedEventArgs e) => UpdateWebhookCreateButtonState();

    private void UpdateWebhookCreateButtonState()
    {
        if (WebhookCreateConnectionButton == null) return;
        var provider = (WebhookProviderCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "plex";
        var profileId = (WebhookDefaultProfileCombo.SelectedItem as ComboBoxItem)?.Tag as string;
        var canCreate = WebhookAvailable && !string.IsNullOrWhiteSpace(profileId) &&
            (provider == "plex"
                ? WebhookPlexServerCombo.SelectedItem is ComboBoxItem { Tag: PlexBrowserResource }
                : !string.IsNullOrWhiteSpace(WebhookManualServerName.Text));
        WebhookCreateConnectionButton.IsEnabled = canCreate;
    }

    private void SetWebhookPlexServers(List<PlexBrowserResource> servers)
    {
        _webhookPlexServers = servers;
        WebhookPlexServerCombo.Items.Clear();
        foreach (var server in servers)
            WebhookPlexServerCombo.Items.Add(new ComboBoxItem { Content = server.Name, Tag = server });
        if (servers.Count > 0) WebhookPlexServerCombo.SelectedIndex = 0;
        WebhookPlexServerRow.Visibility = servers.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateWebhookCreateButtonState();
    }

    private async void WebhookPlexSignIn_Click(object sender, RoutedEventArgs e)
    {
        if (CaptureWebhookOwner() is not { } owner) return;
        _webhookPlexAuthCts?.Cancel();
        _webhookPlexAuthCts?.Dispose();
        _webhookPlexAuthCts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var ct = _webhookPlexAuthCts.Token;
        WebhookPlexSignInButton.IsEnabled = false;
        WebhookPlexAuthStatus.Text = "Starting Plex sign-in…";
        SetWebhookPlexServers([]);
        // Official #6922: which sentence a failure gets depends on whether the browser opened.
        var approvalOpened = false;
        try
        {
            var auth = App.Services.GetRequiredService<PlexBrowserAuthApi>();
            var pin = await auth.CreatePinAsync(ct);
            if (!CurrentWebhook(owner)) return;
            if (!await Windows.System.Launcher.LaunchUriAsync(auth.BuildAuthenticationUri(pin)))
                throw new InvalidOperationException("Windows could not open the Plex sign-in page.");
            approvalOpened = true;
            if (!CurrentWebhook(owner)) return;
            WebhookPlexAuthStatus.Text = "Complete sign-in in your browser. Waiting for Plex…";

            string? token = null;
            while (!ct.IsCancellationRequested && string.IsNullOrWhiteSpace(token))
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
                if (!CurrentWebhook(owner)) return;
                token = await auth.CheckPinAsync(pin, ct);
                if (!CurrentWebhook(owner)) return;
            }
            if (string.IsNullOrWhiteSpace(token)) ct.ThrowIfCancellationRequested();

            var servers = await auth.GetServersAsync(token, ct);
            if (!CurrentWebhook(owner)) return;
            SetWebhookPlexServers(servers);
            WebhookPlexAuthStatus.Text = _webhookPlexServers.Count == 0
                ? "Plex sign-in succeeded, but no media servers were found."
                : $"{_webhookPlexServers.Count} server{(_webhookPlexServers.Count == 1 ? "" : "s")} available";
            WebhookPlexSignInButton.Content = L("web.settings.webhooks.add.reauthenticate", "Re-authenticate");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (CurrentWebhook(owner)) WebhookPlexAuthStatus.Text = "Plex sign-in expired or was cancelled. Please try again.";
        }
        catch (Exception ex)
        {
            // Includes a request that timed out on its own, which is not the sign-in expiring.
            System.Diagnostics.Debug.WriteLine($"Plex sign-in failed: {ex}");
            if (CurrentWebhook(owner))
                WebhookPlexAuthStatus.Text = SiloPlayer.Core.Localization.ApiProblemText.Failure(ex, approvalOpened
                    ? L("web.settings.webhooks.plexAuth.finishFailed", "Failed to finish Plex sign-in")
                    : L("web.settings.webhooks.plexAuth.startFailed", "Failed to start Plex sign-in"));
        }
        finally
        {
            if (CurrentWebhook(owner)) WebhookPlexSignInButton.IsEnabled = true;
        }
    }

    private async void WebhookCreateConnection_Click(object sender, RoutedEventArgs e)
    {
        if (CaptureWebhookOwner() is not { } owner) return;
        var provider = (WebhookProviderCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "plex";
        var profileId = (WebhookDefaultProfileCombo.SelectedItem as ComboBoxItem)?.Tag as string;
        var plexServer = provider == "plex" ? (WebhookPlexServerCombo.SelectedItem as ComboBoxItem)?.Tag as PlexBrowserResource : null;
        if (string.IsNullOrWhiteSpace(profileId) ||
            (provider == "plex" && plexServer == null) ||
            (provider != "plex" && string.IsNullOrWhiteSpace(WebhookManualServerName.Text)))
        {
            ViewModel.ErrorMessage = provider == "plex"
                ? "Sign in to Plex, select a server, and choose a default profile."
                : "Enter a connection name and choose a default profile.";
            return;
        }

        var body = new Dictionary<string, object?>
        {
            ["provider"] = provider,
            ["server_name"] = provider == "plex" ? plexServer!.Name : WebhookManualServerName.Text.Trim(),
            ["default_profile_id"] = profileId,
        };
        if (plexServer != null)
        {
            body["server_id"] = plexServer.ClientIdentifier;
            body["base_url"] = plexServer.PreferredUrl;
            body["access_token"] = plexServer.AccessToken;
        }

        WebhookCreateConnectionButton.IsEnabled = false;
        _webhookCreating = true;
        WebhookCreateConnectionButton.Content = L("web.watchTogether.hub.creating", "Creating…");
        try
        {
            var created = await App.Services.GetRequiredService<WebhookSyncApi>().CreateConnectionAsync(owner.Context, body, owner.Token);
            if (!CurrentWebhook(owner)) return;
            _selectedWebhookConnection = created.Connection;
            await LoadWebhookConnectionsAsync();
            if (!CurrentWebhook(owner)) return;
            await SelectWebhookConnectionAsync(created.Connection);
            if (!CurrentWebhook(owner)) return;
            WebhookUrlBox.Text = created.WebhookUrl;
            WebhookManualServerName.Text = "";
            ViewModel.StatusMessage = L("web.common.toast.webhookSync.created", "Webhook connection created");
        }
        catch (Exception ex)
        {
            WebhookFailure(owner, ex);
        }
        finally
        {
            if (CurrentWebhook(owner)) { _webhookCreating = false; WebhookCreateConnectionButton.Content = L("web.settings.webhooks.add.create", "Create connection"); UpdateWebhookCreateButtonState(); }
        }
    }

    private async Task SelectWebhookConnectionAsync(WebhookSyncConnection connection)
    {
        if (CaptureWebhookOwner() is not { } owner) return;
        var detailGeneration = ++_webhookDetailGeneration;
        _selectedWebhookConnection = connection;
        foreach (var pair in _webhookConnectionCards)
            pair.Value.Background = (Brush)Application.Current.Resources[
                pair.Key == connection.Id ? "SidebarAccentBrush" : "SurfaceBrush"];
        WebhookConnectionDetail.Visibility = Visibility.Visible;
        WebhookDetailName.Text = connection.ServerName;
        WebhookDetailHealth.Text = L("web.settings.webhooks.detail.description", $"{FormatWebhookProvider(connection.Provider)} webhook endpoint", Args(("provider", FormatWebhookProvider(connection.Provider))));
        WebhookDetailStatus.Text = !string.IsNullOrWhiteSpace(connection.LastWebhookErrorMessage) && WebhookHealth(connection) == "Needs attention"
            ? connection.LastWebhookErrorMessage
            : L("web.settings.webhooks.detail.ready", "Ready to receive webhook traffic");
        WebhookUrlBox.Text = connection.WebhookUrl ?? "";
        WebhookConnectionNameBox.Text = connection.ServerName;
        WebhookConnectionProfileCombo.Items.Clear();
        WebhookConnectionProfileCombo.Items.Add(new ComboBoxItem { Content = L("web.settings.webhooks.detail.noDefaultProfile", "No default profile"), Tag = "" });
        foreach (var profile in _webhookProfiles)
            WebhookConnectionProfileCombo.Items.Add(new ComboBoxItem { Content = profile.Name, Tag = profile.Id });
        SelectComboBoxByTag(WebhookConnectionProfileCombo, connection.DefaultProfileId);
        if (WebhookConnectionProfileCombo.SelectedIndex < 0) WebhookConnectionProfileCombo.SelectedIndex = 0;
        WebhookActorsHost.Children.Clear();
        WebhookEventsHost.Children.Clear();
        WebhookActorsHost.Children.Add(new TextBlock
        {
            Text = L("web.settings.webhooks.mapping.loading", "Loading users..."),
            FontSize = 12,
            Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
        });
        WebhookEventsHost.Children.Add(new TextBlock
        {
            Text = L("web.settings.webhooks.deliveries.loading", "Loading deliveries..."),
            FontSize = 12,
            Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
        });
        BuildWebhookSetupInstructions(connection.Provider);
        try
        {
            var api = App.Services.GetRequiredService<WebhookSyncApi>();
            if (_webhookProfiles.Count == 0)
            {
                var profiles = await _webhookClient.SendRequestAsync<ProfilesResponse>(owner.Context, HttpMethod.Get, "/api/v2/profiles", null, owner.Token);
                if (!CurrentWebhook(owner) || detailGeneration != _webhookDetailGeneration) return;
                _webhookProfiles = profiles.Profiles;
            }
            var actorsTask = api.GetProfileMappingsAsync(owner.Context, connection.Id, owner.Token);
            var eventsTask = api.GetEventsAsync(owner.Context, connection.Id, ct: owner.Token);
            await Task.WhenAll(actorsTask, eventsTask);
            if (!CurrentWebhook(owner) || detailGeneration != _webhookDetailGeneration) return;
            BuildWebhookActors(actorsTask.Result);
            _webhookEvents = eventsTask.Result;
            _webhookEventsPage = 0;
            BuildWebhookEvents();
        }
        catch (Exception ex)
        {
            if (detailGeneration != _webhookDetailGeneration) return;
            // As above: reload details whose reads a transport catch-up retired.
            var retiredRead = ex is OperationCanceledException && !_webhookClient.IsCurrentContext(owner.Context);
            if (retiredRead && CurrentWebhook(owner)) await SelectWebhookConnectionAsync(connection);
            else WebhookFailure(owner, ex);
        }
    }

    private void BuildWebhookActors(WebhookSyncProfileMappingsResponse response)
    {
        _webhookActorSelectors.Clear();
        WebhookActorsHost.Children.Clear();
        var actors = response.Mappings.Select(mapping => (ExternalActorId: mapping.ExternalUserId, ExternalActorName: mapping.ExternalUserName, ProfileId: mapping.SiloProfileId))
            .Concat(response.DiscoveredUsers
                .Where(actor => response.Mappings.All(mapping => mapping.ExternalUserId != actor.ExternalUserId))
                .Select(actor => (ExternalActorId: actor.ExternalUserId, ExternalActorName: actor.ExternalUserName, ProfileId: (string?)null)))
            .OrderBy(actor => actor.ExternalActorName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        WebhookSaveActorsButton.Visibility = actors.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (actors.Count == 0)
        {
            WebhookActorsHost.Children.Add(new TextBlock { Text = L("web.settings.webhooks.mapping.empty", "No users discovered yet. Send a webhook event first, then map them here."), FontSize = 12 });
            return;
        }
        foreach (var actor in actors)
        {
            var row = new Grid { ColumnSpacing = 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(220) });
            row.Children.Add(new TextBlock { Text = actor.ExternalActorName, VerticalAlignment = VerticalAlignment.Center, FontSize = 13 });
            var combo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
            combo.Items.Add(new ComboBoxItem { Content = L("web.settings.webhooks.mapping.ignore", "Ignore this user"), Tag = "" });
            foreach (var profile in _webhookProfiles) combo.Items.Add(new ComboBoxItem { Content = profile.Name, Tag = profile.Id });
            SelectComboBoxByTag(combo, actor.ProfileId ?? "");
            Grid.SetColumn(combo, 1); row.Children.Add(combo);
            _webhookActorSelectors[actor.ExternalActorId] = combo;
            combo.DataContext = actor.ExternalActorName;
            WebhookActorsHost.Children.Add(row);
        }
    }

    private void BuildWebhookEvents()
    {
        if (CaptureWebhookOwner() is not { } eventOwner) return;
        WebhookEventsHost.Children.Clear();
        const int pageSize = 15;
        var outcome = (WebhookEventOutcomeFilter.SelectedItem as ComboBoxItem)?.Tag as string ?? "all";
        var query = WebhookEventSearchBox.Text.Trim();
        var filtered = _webhookEvents
            .Where(item => outcome == "all" || string.Equals(item.Outcome, outcome, StringComparison.OrdinalIgnoreCase))
            .Where(item => string.IsNullOrWhiteSpace(query) ||
                           item.Summary.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                           (item.ErrorMessage?.Contains(query, StringComparison.CurrentCultureIgnoreCase) ?? false) ||
                           WebhookEventUserLabel(item).Contains(query, StringComparison.CurrentCultureIgnoreCase))
            .ToList();
        var pageCount = Math.Max(1, (int)Math.Ceiling(filtered.Count / (double)pageSize));
        _webhookEventsPage = Math.Clamp(_webhookEventsPage, 0, pageCount - 1);
        var rangeStart = filtered.Count == 0 ? 0 : (_webhookEventsPage * pageSize) + 1;
        var rangeEnd = Math.Min((_webhookEventsPage + 1) * pageSize, filtered.Count);
        WebhookEventsPageLabel.Text = L("web.settings.webhooks.deliveries.range", $"{rangeStart}–{rangeEnd} of {filtered.Count}",
            Args(("start", Count(rangeStart)), ("end", Count(rangeEnd)), ("total", Count(filtered.Count))));
        WebhookEventsPrevious.IsEnabled = _webhookEventsPage > 0;
        WebhookEventsNext.IsEnabled = _webhookEventsPage + 1 < pageCount;
        WebhookEventsFirst.IsEnabled = _webhookEventsPage > 0;
        WebhookEventsLast.IsEnabled = _webhookEventsPage + 1 < pageCount;
        if (filtered.Count == 0)
        {
            WebhookEventsHost.Children.Add(new TextBlock
            {
                Text = _webhookEvents.Count == 0
                    ? L("web.settings.webhooks.deliveries.empty", "No deliveries yet. Send a test event from the provider to confirm the connection.")
                    : L("web.settings.webhooks.deliveries.noMatches", "No deliveries match the current filters."),
                FontSize = 12,
                Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 12, 0, 12),
            });
            return;
        }
        foreach (var item in filtered.Skip(_webhookEventsPage * pageSize).Take(pageSize))
        {
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(92) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });

            var badge = BuildWebhookOutcomeBadge(item.Outcome);
            row.Children.Add(badge);
            var eventStack = new StackPanel { Spacing = 2 };
            eventStack.Children.Add(new TextBlock { Text = item.Summary, FontSize = 12, TextWrapping = TextWrapping.Wrap });
            if (!string.IsNullOrWhiteSpace(item.ErrorMessage))
                eventStack.Children.Add(new TextBlock { Text = item.ErrorMessage, FontSize = 11, Foreground = (Brush)Application.Current.Resources["ErrorBrush"], TextWrapping = TextWrapping.Wrap });
            Grid.SetColumn(eventStack, 1);
            row.Children.Add(eventStack);
            var itemText = new TextBlock { Text = WebhookEventAttribute(item, "matched_media_item_title") ?? "—", FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(itemText, 2);
            row.Children.Add(itemText);
            var userText = new TextBlock { Text = WebhookEventUserLabel(item), FontSize = 11, Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"], TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(userText, 3);
            row.Children.Add(userText);
            var timeText = new TextBlock { Text = DateTimeDisplay.FormatDateTime(item.ReceivedAt), FontSize = 11, Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"], HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(timeText, 4);
            row.Children.Add(timeText);

            var card = new Button
            {
                Content = row,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Background = (Brush)Application.Current.Resources["SurfaceBrush"],
                BorderBrush = (Brush)Application.Current.Resources["BorderBrush"],
                BorderThickness = new Thickness(0, 0, 0, 1),
                CornerRadius = new CornerRadius(0),
                Padding = new Thickness(10, 9, 10, 9),
            };
            card.Click += async (_, _) => { if (CurrentWebhook(eventOwner)) await ShowWebhookEventDetailAsync(item); };
            WebhookEventsHost.Children.Add(card);
        }
    }

    private void WebhookEventFilter_Changed(object sender, RoutedEventArgs e)
    {
        if (_refreshingInlineChoices) return;
        if (WebhookEventsHost == null) return;
        _webhookEventsPage = 0;
        BuildWebhookEvents();
    }

    private static Border BuildWebhookOutcomeBadge(string outcome)
    {
        var brushKey = outcome.ToLowerInvariant() switch
        {
            "applied" => "SuccessBrush",
            "unmatched" => "WarningBrush",
            "rejected" or "error" => "ErrorBrush",
            _ => "SecondaryTextBrush",
        };
        var foreground = (Brush)Application.Current.Resources[brushKey];
        return new Border
        {
            BorderBrush = foreground,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(7, 2, 7, 2),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(outcome) ? "Unknown" : char.ToUpperInvariant(outcome[0]) + outcome[1..],
                FontSize = 10,
                FontWeight = FontWeights.SemiBold,
                Foreground = foreground,
            },
        };
    }

    private static string? WebhookEventAttribute(WebhookSyncEventLog item, string key)
    {
        if (item.Attrs == null || !item.Attrs.TryGetValue(key, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.ToString(),
            _ => null,
        };
    }

    private static string WebhookEventUserLabel(WebhookSyncEventLog item)
    {
        var name = WebhookEventAttribute(item, "external_user_name");
        var id = WebhookEventAttribute(item, "external_user_id");
        return !string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(id)
            ? $"{name} ({id})"
            : name ?? id ?? L("web.settings.webhooks.unknownUser", "Unknown user");
    }

    private static string WebhookEventAttributeLabel(string key) => key switch
    {
        "event_kind" => L("web.settings.webhooks.attr.eventKind", "Event kind"),
        "action" => L("web.settings.webhooks.attr.action", "Action"),
        "external_user_id" => L("web.settings.webhooks.attr.externalUserId", "External user ID"),
        "external_user_name" => L("web.settings.webhooks.attr.externalUserName", "External user"),
        "external_item_id" => L("web.settings.webhooks.attr.externalItemId", "External item ID"),
        "media_kind" => L("web.settings.webhooks.attr.mediaKind", "Media kind"),
        "matched_media_item_id" => L("web.settings.webhooks.attr.matchedMediaItemId", "Matched item ID"),
        "matched_media_item_title" => L("web.settings.webhooks.attr.matchedMediaItemTitle", "Matched item"),
        "profile_id" => L("web.settings.webhooks.attr.profileId", "Profile ID"),
        "client_ip" => L("web.settings.webhooks.attr.clientIp", "Client IP"),
        "content_type" => L("web.settings.webhooks.attr.contentType", "Content type"),
        "user_agent" => L("web.settings.webhooks.attr.userAgent", "User agent"),
        "path_pattern" => L("web.settings.webhooks.attr.pathPattern", "Path pattern"),
        _ => key.Replace('_', ' '),
    };

    private static bool TryFormatWebhookEventAttribute(JsonElement value, out string text)
    {
        text = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? "",
            JsonValueKind.Null or JsonValueKind.Undefined => "",
            _ => value.GetRawText(),
        };
        return !string.IsNullOrWhiteSpace(text);
    }

    private void BuildWebhookSetupInstructions(string provider)
    {
        WebhookSetupInstructionsHost.Children.Clear();
        var instructions = new StackPanel { Spacing = 7, Margin = new Thickness(0, 8, 0, 0) };
        void AddStep(string text) => instructions.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
        });

        if (string.Equals(provider, "plex", StringComparison.OrdinalIgnoreCase))
        {
            AddStep("1. In Plex, open Settings → Webhooks (Plex Pass required).");
            AddStep("2. Click Add Webhook and paste the URL above.");
            AddStep("3. Save. Plex sends events automatically — no per-event toggles to configure.");
        }
        else if (string.Equals(provider, "emby", StringComparison.OrdinalIgnoreCase))
        {
            AddStep("1. In the Emby dashboard, open Notifications and add a Webhooks notification.");
            AddStep("2. Paste the URL above into Url, and set Request content type to application/json.");
            AddStep("3. Enable the events listed below, then save.");
            AddStep(AppStrings.Uppercase(L("web.settings.webhooks.setup.events.required", "Required")));
            AddStep("Playback → Stop — Records watch progress and completion.");
            AddStep(AppStrings.Uppercase(L("web.settings.webhooks.setup.events.recommended", "Recommended")));
            AddStep("Users → Add to Favorites, Remove from Favorites — Syncs favorites to the mapped Silo profile.");
            AddStep("Users → Mark Played, Mark Unplayed — Needed only if your household manually marks items watched without playing them. Mark Played will duplicate Stop for normal completions, but the result is the same.");
            AddStep(AppStrings.Uppercase(L("web.settings.webhooks.setup.events.skip", "Skip")));
            AddStep("Playback → Start, Pause, Unpause — Silo only records completion, not in-progress state.");
        }
        else
        {
            AddStep("1. Install the official Webhook plugin from Dashboard → Plugins → Catalog and restart Jellyfin.");
            AddStep("2. Open Dashboard → Plugins → Webhook and add a Generic Destination.");
            AddStep("3. Paste the URL above into Webhook Url.");
            AddStep("4. Under Notification Type, enable only Playback Stop. Leave Playback Progress and User Data Saved off — Silo ignores them and they generate heavy traffic.");
            AddStep("5. Paste the template below into Template and save.");
            var template = """
            {
              "provider": "jellyfin",
              "notification_type": "{{NotificationType}}",
              "timestamp": "{{UtcTimestamp}}",
              "server_name": "{{ServerName}}",
              "user": { "id": "{{UserId}}", "name": "{{{Username}}}" },
              "item": {
                "id": "{{ItemId}}", "type": "{{ItemType}}", "name": "{{{Name}}}",
                "series_name": "{{{SeriesName}}}",
                "year": {{#if_exist Year}}{{Year}}{{else}}0{{/if_exist}},
                "season_number": {{#if_exist SeasonNumber}}{{SeasonNumber}}{{else}}0{{/if_exist}},
                "episode_number": {{#if_exist EpisodeNumber}}{{EpisodeNumber}}{{else}}0{{/if_exist}},
                "runtime_ticks": {{#if_exist RunTimeTicks}}{{RunTimeTicks}}{{else}}0{{/if_exist}},
                "provider_ids": { "imdb": "{{Provider_imdb}}", "tmdb": "{{Provider_tmdb}}", "tvdb": "{{Provider_tvdb}}" }
              },
              "playback": {
                "position_ticks": {{#if_exist PlaybackPositionTicks}}{{PlaybackPositionTicks}}{{else}}0{{/if_exist}},
                "played_to_completion": {{#if_equals PlayedToCompletion 'true'}}true{{else}}false{{/if_equals}},
                "runtime_ticks": {{#if_exist RunTimeTicks}}{{RunTimeTicks}}{{else}}0{{/if_exist}}
              }
            }
            """;
            instructions.Children.Add(new TextBox
            {
                Header = L("web.settings.webhooks.setup.jellyfin.template", "Webhook payload template"),
                Text = template,
                IsReadOnly = true,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.NoWrap,
                MinHeight = 210,
                MaxHeight = 260,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 11,
            });
            var copy = new Button { Content = L("web.settings.webhooks.setup.jellyfin.copyTemplate", "Copy template"), HorizontalAlignment = HorizontalAlignment.Left };
            copy.Click += (_, _) =>
            {
                var package = new DataPackage();
                package.SetText(template);
                Clipboard.SetContent(package);
                ViewModel.StatusMessage = "Jellyfin template copied";
            };
            instructions.Children.Add(copy);
        }

        WebhookSetupInstructionsHost.Children.Add(new Expander
        {
            Header = L("web.settings.webhooks.setup.title", "Setup instructions"),
            Content = instructions,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        });
    }

    private async Task ShowWebhookEventDetailAsync(WebhookSyncEventLog item)
    {
        if (CaptureWebhookOwner() is not { } owner) return;
        var secondaryBrush = (Brush)Application.Current.Resources["SecondaryTextBrush"];
        // The scroller holds the 500px width, so a scrolling body narrows beside its gutter instead of running under the bar.
        var content = new StackPanel { Spacing = 16 };

        content.Children.Add(new TextBlock
        {
            Text = L("web.settings.webhooks.event.receivedHttp", $"{DateTimeDisplay.FormatDateTime(item.ReceivedAt)} · HTTP {item.HttpStatus}",
                Args(("time", DateTimeDisplay.FormatDateTime(item.ReceivedAt)), ("status", item.HttpStatus.ToString(System.Globalization.CultureInfo.InvariantCulture)))),
            FontSize = 12,
            Foreground = secondaryBrush,
        });

        var outcomeRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
        };
        outcomeRow.Children.Add(BuildWebhookOutcomeBadge(item.Outcome));
        var matchedItem = WebhookEventAttribute(item, "matched_media_item_title");
        if (!string.IsNullOrWhiteSpace(matchedItem))
        {
            outcomeRow.Children.Add(new TextBlock
            {
                Text = matchedItem,
                FontSize = 14,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 390,
            });
        }
        content.Children.Add(outcomeRow);

        if (!string.IsNullOrWhiteSpace(item.ErrorMessage))
        {
            content.Children.Add(new TextBlock
            {
                Text = item.ErrorMessage,
                FontSize = 14,
                TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)Application.Current.Resources["ErrorBrush"],
            });
        }

        if (item.Attrs is { Count: > 0 })
        {
            var formattedAttrs = item.Attrs
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => TryFormatWebhookEventAttribute(pair.Value, out var value)
                    ? (pair.Key, Value: value)
                    : (Key: "", Value: ""))
                .Where(pair => pair.Key.Length > 0)
                .ToList();
            if (formattedAttrs.Count > 0)
            {
                var attrsSection = new StackPanel { Spacing = 6 };
                attrsSection.Children.Add(new TextBlock
                {
                    Text = L("web.settings.webhooks.event.attributes", "Attributes"),
                    FontSize = 12,
                    Foreground = secondaryBrush,
                });
                var attrsGrid = new Grid { ColumnSpacing = 24, RowSpacing = 6 };
                attrsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                attrsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                for (var index = 0; index < formattedAttrs.Count; index++)
                {
                    var row = index / 2;
                    var column = index % 2;
                    while (attrsGrid.RowDefinitions.Count <= row)
                        attrsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    var pair = formattedAttrs[index];
                    var cell = new StackPanel { MinWidth = 0, Spacing = 1 };
                    cell.Children.Add(new TextBlock
                    {
                        Text = WebhookEventAttributeLabel(pair.Key),
                        FontSize = 11,
                        Foreground = secondaryBrush,
                    });
                    cell.Children.Add(new TextBlock
                    {
                        Text = pair.Value,
                        FontSize = 12,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        TextWrapping = TextWrapping.Wrap,
                    });
                    Grid.SetRow(cell, row);
                    Grid.SetColumn(cell, column);
                    attrsGrid.Children.Add(cell);
                }
                attrsSection.Children.Add(attrsGrid);
                content.Children.Add(attrsSection);
            }
        }

        if (!string.IsNullOrWhiteSpace(item.BodyExcerpt))
        {
            content.Children.Add(new TextBox
            {
                Header = L("web.settings.webhooks.event.bodyExcerpt", "Body excerpt"),
                Text = item.BodyExcerpt,
                IsReadOnly = true,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                MaxHeight = 180,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 11,
            });
        }
        if (!string.IsNullOrWhiteSpace(item.RequestId))
        {
            content.Children.Add(new TextBlock
            {
                Text = L("web.settings.webhooks.event.requestId", $"Request ID: {item.RequestId}", Args(("id", item.RequestId))),
                FontSize = 11,
                Foreground = secondaryBrush,
                TextWrapping = TextWrapping.Wrap,
            });
        }

        var dialog = new ContentDialog
        {
            Title = item.Summary,
            Content = SiloPlayer.Helpers.ScrollbarGutter.Reserve(new ScrollViewer { Content = content, Width = 500, MaxHeight = 560 }),
            CloseButtonText = L("web.ui.close", "Close"),
            XamlRoot = XamlRoot,
        };
        if (!CurrentWebhook(owner)) return;
        _webhookEventDialog = dialog;
        try { await dialog.ShowAsync(); }
        finally { if (ReferenceEquals(_webhookEventDialog, dialog)) _webhookEventDialog = null; }
    }

    private void WebhookEventsPrevious_Click(object sender, RoutedEventArgs e) { _webhookEventsPage--; BuildWebhookEvents(); }
    private void WebhookEventsNext_Click(object sender, RoutedEventArgs e) { _webhookEventsPage++; BuildWebhookEvents(); }
    private void WebhookEventsFirst_Click(object sender, RoutedEventArgs e) { _webhookEventsPage = 0; BuildWebhookEvents(); }
    private void WebhookEventsLast_Click(object sender, RoutedEventArgs e)
    {
        const int pageSize = 15;
        var outcome = (WebhookEventOutcomeFilter.SelectedItem as ComboBoxItem)?.Tag as string ?? "all";
        var query = WebhookEventSearchBox.Text.Trim();
        var count = _webhookEvents.Count(item =>
            (outcome == "all" || string.Equals(item.Outcome, outcome, StringComparison.OrdinalIgnoreCase)) &&
            (string.IsNullOrWhiteSpace(query) || item.Summary.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
             (item.ErrorMessage?.Contains(query, StringComparison.CurrentCultureIgnoreCase) ?? false) ||
             WebhookEventUserLabel(item).Contains(query, StringComparison.CurrentCultureIgnoreCase)));
        _webhookEventsPage = Math.Max(0, (int)Math.Ceiling(count / (double)pageSize) - 1);
        BuildWebhookEvents();
    }

    private async void WebhookSaveConnection_Click(object sender, RoutedEventArgs e)
    {
        if (CaptureWebhookOwner() is not { } owner) return;
        if (_selectedWebhookConnection == null || string.IsNullOrWhiteSpace(WebhookConnectionNameBox.Text)) return;
        var button = (Button)sender;
        button.IsEnabled = false;
        try
        {
            var updated = await App.Services.GetRequiredService<WebhookSyncApi>().UpdateConnectionAsync(
                owner.Context, _selectedWebhookConnection.Id,
                new Dictionary<string, object?>
                {
                    ["server_name"] = WebhookConnectionNameBox.Text.Trim(),
                    ["default_profile_id"] = (WebhookConnectionProfileCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "",
                }, owner.Token);
            if (!CurrentWebhook(owner)) return;
            _selectedWebhookConnection = updated;
            WebhookDetailName.Text = updated.ServerName;
            await LoadWebhookConnectionsAsync();
            if (CurrentWebhook(owner)) ViewModel.StatusMessage = L("web.common.toast.webhookSync.updated", "Webhook connection updated");
        }
        catch (Exception ex)
        {
            WebhookFailure(owner, ex);
        }
        finally
        {
            if (CurrentWebhook(owner)) button.IsEnabled = true;
        }
    }

    private void WebhookCopyUrl_Click(object sender, RoutedEventArgs e)
    {
        if (CaptureWebhookOwner() is not { }) return;
        var package = new DataPackage();
        package.SetText(WebhookUrlBox.Text ?? "");
        Clipboard.SetContent(package);
        ViewModel.StatusMessage = "Webhook URL copied";
    }

    private async void WebhookRotate_Click(object sender, RoutedEventArgs e)
    {
        if (CaptureWebhookOwner() is not { } owner) return;
        if (_selectedWebhookConnection == null) return;
        var connection = _selectedWebhookConnection;
        try
        {
            var rotated = await App.Services.GetRequiredService<WebhookSyncApi>().RotateWebhookAsync(owner.Context, connection.Id, owner.Token);
            if (!CurrentWebhook(owner) || _selectedWebhookConnection?.Id != connection.Id) return;
            WebhookUrlBox.Text = rotated.WebhookUrl;
            _selectedWebhookConnection.WebhookUrl = rotated.WebhookUrl;
            ViewModel.StatusMessage = L("web.common.toast.webhookSync.urlRotated", "Webhook URL rotated");
        }
        catch (Exception ex) { WebhookFailure(owner, ex); }
    }

    private async void WebhookDelete_Click(object sender, RoutedEventArgs e)
    {
        if (CaptureWebhookOwner() is not { } owner) return;
        if (_selectedWebhookConnection == null) return;
        var connection = _selectedWebhookConnection;
        WebhookDeleteConnectionButton.IsEnabled = false;
        _webhookDeleting = true;
        WebhookDeleteConnectionButton.Content = "Deleting…";
        try
        {
            await App.Services.GetRequiredService<WebhookSyncApi>().DeleteConnectionAsync(owner.Context, connection.Id, owner.Token);
            if (!CurrentWebhook(owner)) return;
            _selectedWebhookConnection = null;
            WebhookConnectionDetail.Visibility = Visibility.Collapsed;
            await LoadWebhookConnectionsAsync();
            if (CurrentWebhook(owner)) ViewModel.StatusMessage = L("web.common.toast.webhookSync.deleted", "Webhook connection deleted");
        }
        catch (Exception ex) { WebhookFailure(owner, ex); }
        finally
        {
            if (CurrentWebhook(owner)) { _webhookDeleting = false; WebhookDeleteConnectionButton.Content = L("web.settings.webhooks.detail.delete", "Delete connection"); WebhookDeleteConnectionButton.IsEnabled = true; }
        }
    }

    private async void WebhookSaveActors_Click(object sender, RoutedEventArgs e)
    {
        if (CaptureWebhookOwner() is not { } owner) return;
        if (_selectedWebhookConnection == null) return;
        var mappings = _webhookActorSelectors.Select(pair => new Dictionary<string, object?>
        {
            ["external_user_id"] = pair.Key,
            ["external_user_name"] = pair.Value.DataContext as string ?? pair.Key,
            ["silo_profile_id"] = (pair.Value.SelectedItem as ComboBoxItem)?.Tag as string is { Length: > 0 } id ? id : null,
        }).ToList();
        try
        {
            await App.Services.GetRequiredService<WebhookSyncApi>().UpdateProfileMappingsAsync(owner.Context, _selectedWebhookConnection.Id,
                new Dictionary<string, object?> { ["mappings"] = mappings }, owner.Token);
            if (!CurrentWebhook(owner)) return;
            ViewModel.StatusMessage = L("web.common.toast.webhookSync.mappingsSaved", "Profile mappings saved");
        }
        catch (Exception ex) { WebhookFailure(owner, ex); }
    }

    // ===== Profiles Tab =====

    private async Task OpenProfilesAsync()
    {
        if (!await UnlockHouseholdForViewAsAsync()) return;
        _ = LoadProfilesAsync();
        StartHouseholdSessionsPolling();
    }

    private async Task LoadProfilesAsync()
    {
        var generation = Interlocked.Increment(ref _profilesLoadGeneration);
        var authApi = App.Services.GetRequiredService<AuthApi>();
        var owner = authApi.CaptureContext();
        _ = LoadHouseholdSessionsAsync(showLoading: HouseholdStreamsPanel.Children.Count == 0);
        try
        {
            var response = await authApi.GetProfilesAsync();
            if (generation != Volatile.Read(ref _profilesLoadGeneration) || authApi.CaptureContext() != owner) return;
            var profiles = response.Profiles;
            var canAdd = ProfileLimits.CanAdd(profiles.Count, response.MaxProfiles);
            AddProfileButton.Visibility = canAdd ? Visibility.Visible : Visibility.Collapsed;
            ProfileLimitText.Visibility = canAdd ? Visibility.Collapsed : Visibility.Visible;
            ProfileLimitText.Text = !canAdd && response.MaxProfiles is {} maximum ? L("web.settings.profiles.limitReached", ProfileLimits.Message(maximum), Args(("count", maximum))) : "";
            ProfileCardsPanel.Children.Clear();

            if (profiles.Count == 0)
            {
                NoProfilesText.Text = L("web.settings.profiles.empty.title", "No profiles yet") + "\n"
                    + L("web.settings.profiles.empty.body", "Create a profile to manage access and playback identity.");
                NoProfilesText.Visibility = Visibility.Visible;
                return;
            }
            NoProfilesText.Visibility = Visibility.Collapsed;

            var activeProfileId = App.Services.GetRequiredService<SiloPlayer.Core.Services.AuthService>().SelectedProfileId;

            foreach (var profile in profiles)
            {
                bool isActive = profile.Id == activeProfileId;
                var card = new Border
                {
                    Background = (Microsoft.UI.Xaml.Media.SolidColorBrush)Application.Current.Resources["CardBackgroundBrush"],
                    BorderBrush = (Brush)Application.Current.Resources["BorderBrush"],
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(16, 12, 16, 12),
                };
                var row = new Grid { ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                // Avatar
                var avatar = new Border
                {
                    Width = 40, Height = 40, CornerRadius = new CornerRadius(20),
                    Background = (Microsoft.UI.Xaml.Media.SolidColorBrush)Application.Current.Resources["AccentBrush"],
                    VerticalAlignment = VerticalAlignment.Center,
                };
                avatar.Child = new TextBlock
                {
                    Text = SiloPlayer.Core.Localization.AvatarInitials.One(profile.Name),
                    FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                    Foreground = (Microsoft.UI.Xaml.Media.SolidColorBrush)Application.Current.Resources["AccentForegroundBrush"],
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                };
                // Converted sources accept only absolute URLs; a malformed
                // avatar must not abort the remaining profile cards.
                if (AvatarImages.Convert(profile.AvatarUrl!, typeof(ImageSource), null!, string.Empty) is ImageSource avatarSource)
                {
                    avatar.Child = new Image
                    {
                        Source = avatarSource,
                        Stretch = Stretch.UniformToFill,
                    };
                }
                Grid.SetColumn(avatar, 0);

                // Name + badges
                var info = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
                var nameRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                nameRow.Children.Add(new TextBlock
                {
                    Text = profile.Name, FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = (Microsoft.UI.Xaml.Media.SolidColorBrush)Application.Current.Resources["PrimaryTextBrush"],
                });
                if (isActive)
                {
                    nameRow.Children.Add(new Border
                    {
                        Background = (Microsoft.UI.Xaml.Media.SolidColorBrush)Application.Current.Resources["AccentBackgroundBrush"],
                        CornerRadius = new CornerRadius(10), Padding = new Thickness(8, 2, 8, 2),
                        VerticalAlignment = VerticalAlignment.Center,
                        Child = new TextBlock
                        {
                            Text = L("web.settings.profiles.badge.current", "Current"), FontSize = 10, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                            Foreground = (Microsoft.UI.Xaml.Media.SolidColorBrush)Application.Current.Resources["AccentTextBrush"],
                        }
                    });
                }
                if (profile.IsPrimary)
                {
                    // Upstream c3f2da5: primary profile badge next to Active/PIN.
                    nameRow.Children.Add(new Border
                    {
                        BorderBrush = (Microsoft.UI.Xaml.Media.SolidColorBrush)Application.Current.Resources["SecondaryTextBrush"],
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(10), Padding = new Thickness(8, 2, 8, 2),
                        VerticalAlignment = VerticalAlignment.Center,
                        Child = new TextBlock
                        {
                            Text = L("web.settings.profiles.badge.primary", "Primary"), FontSize = 10, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                            Foreground = (Microsoft.UI.Xaml.Media.SolidColorBrush)Application.Current.Resources["SecondaryTextBrush"],
                        }
                    });
                }
                if (profile.IsChild)
                    nameRow.Children.Add(ProfileBadge(L("web.settings.profiles.badge.kids", "Kids")));
                if (profile.HasPin)
                    nameRow.Children.Add(ProfileBadge(L("web.settings.profiles.badge.pin", "PIN")));
                info.Children.Add(nameRow);
                info.Children.Add(new TextBlock
                {
                    Text = BuildProfileAccessSummary(profile),
                    FontSize = 12,
                    Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
                Grid.SetColumn(info, 1);

                var useBtn = new Button
                {
                    Content = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 6,
                        Children =
                        {
                            new FontIcon { Glyph = "\uE77B", FontSize = 12 },
                            new TextBlock { Text = L("web.settings.profiles.use", "Use") },
                        },
                    },
                    Padding = new Thickness(11, 5, 11, 5),
                    Visibility = isActive ? Visibility.Collapsed : Visibility.Visible,
                };
                useBtn.Click += async (_, _) => await UseProfileAsync(profile);

                // Edit button — opens the profile editor dialog. Visible to
                // admins, to the user's own active profile, and to primary
                // profiles managing the household. We let the server enforce
                // exact gating; the desktop shows the button for all rows.
                var editBtn = new Button
                {
                    Padding = new Thickness(11, 5, 11, 5),
                    CornerRadius = new CornerRadius(10),
                    Content = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 6,
                        Children =
                        {
                            new FontIcon { Glyph = "\uE70F", FontSize = 12 },
                            new TextBlock { Text = L("web.settings.profiles.edit", "Edit") },
                        },
                    },
                };
                ToolTipService.SetToolTip(editBtn, L("web.profiles.editor.titleEdit", "Edit profile"));
                var profileForEdit = profile;
                editBtn.Click += async (_, _) => await ShowEditProfileDialogAsync(profileForEdit);

                // Delete button (blocked for active AND primary profiles).
                // Upstream c3f2da5: primary profiles can only be removed by
                // deleting the account.
                var deleteBlocked = profiles.Count <= 1 || isActive || profile.IsPrimary;
                var deleteGuardReason = profiles.Count <= 1 ? L("web.settings.profiles.deleteGuard.lastProfile", "At least one profile is required.")
                    : profile.IsPrimary ? L("web.settings.profiles.deleteGuard.primary", "The primary profile can only be removed by deleting the account.")
                    : isActive ? L("web.settings.profiles.deleteGuard.active", "Switch to another profile before deleting this one.")
                    : null;
                var deleteBtn = new Button
                {
                    Padding = new Thickness(11, 5, 11, 5),
                    CornerRadius = new CornerRadius(10),
                    Content = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 6,
                        Children =
                        {
                            new FontIcon { Glyph = "\uE74D", FontSize = 12 },
                            new TextBlock { Text = L("web.settings.profiles.delete", "Delete") },
                        },
                    },
                    IsEnabled = !deleteBlocked,
                    Opacity = deleteBlocked ? 0.3 : 1.0,
                };
                ToolTipService.SetToolTip(deleteBtn, deleteGuardReason ?? L("web.settings.profiles.deleteTitle", "Delete profile"));
                var capturedProfile = profile;
                deleteBtn.Click += async (_, _) =>
                {
                    var error = new TextBlock
                    {
                        Foreground = (Brush)Application.Current.Resources["ErrorBrush"],
                        FontSize = 12,
                        TextWrapping = TextWrapping.Wrap,
                        Visibility = Visibility.Collapsed,
                    };
                    var dialogContent = new StackPanel
                    {
                        Spacing = 10,
                        Children =
                        {
                            new TextBlock
                            {
                                Text = $"Delete profile \"{capturedProfile.Name}\"? This action cannot be undone.",
                                TextWrapping = TextWrapping.Wrap,
                            },
                            error,
                        },
                    };
                    var dialog = new ContentDialog
                    {
                        Title = L("web.settings.profiles.deleteTitle", "Delete profile"),
                        Content = dialogContent,
                        PrimaryButtonText = L("web.settings.profiles.delete", "Delete"), PrimaryButtonStyle = (Style)Application.Current.Resources["DestructiveButtonStyle"],
                        CloseButtonText = L("common.cancel", "Cancel"), XamlRoot = this.XamlRoot, DefaultButton = ContentDialogButton.Close
                    };

                    dialog.PrimaryButtonClick += async (_, args) =>
                    {
                        args.Cancel = true;
                        var deferral = args.GetDeferral();
                        try
                        {
                            dialog.IsPrimaryButtonEnabled = false;
                            dialog.PrimaryButtonText = "Deleting...";
                            error.Visibility = Visibility.Collapsed;
                            var deleteApi = App.Services.GetRequiredService<SiloPlayer.Core.Api.AuthApi>();
                            await deleteApi.DeleteProfileAsync(capturedProfile.Id);
                            args.Cancel = false;
                        }
                        catch (Exception ex)
                        {
                            error.Text = $"Couldn't delete profile: {ex.DisplayMessage()}";
                            error.Visibility = Visibility.Visible;
                            dialog.PrimaryButtonText = L("web.settings.profiles.delete", "Delete");
                            dialog.IsPrimaryButtonEnabled = true;
                        }
                        finally
                        {
                            deferral.Complete();
                        }
                    };

                    if (await dialog.ShowAsync() == ContentDialogResult.Primary)
                        await LoadProfilesAsync();
                };
                var actionButtons = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    HorizontalAlignment = HorizontalAlignment.Right,
                };
                actionButtons.Children.Add(useBtn);
                actionButtons.Children.Add(editBtn);
                actionButtons.Children.Add(deleteBtn);
                var actions = new StackPanel
                {
                    Spacing = 6,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children = { actionButtons },
                };
                if (deleteGuardReason != null)
                {
                    actions.Children.Add(new TextBlock
                    {
                        Text = deleteGuardReason,
                        FontSize = 11,
                        Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
                        TextAlignment = TextAlignment.Right,
                        TextWrapping = TextWrapping.Wrap,
                        MaxWidth = 300,
                    });
                }
                Grid.SetColumn(actions, 2);

                row.Children.Add(avatar);
                row.Children.Add(info);
                row.Children.Add(actions);
                card.Child = row;
                ProfileCardsPanel.Children.Add(card);
            }
        }
        catch (OperationCanceledException) when (authApi.CaptureContext() != owner) { }
        catch (Exception ex)
        {
            NoProfilesText.Text = $"Failed to load profiles: {ex.DisplayMessage()}";
            NoProfilesText.Visibility = Visibility.Visible;
        }
    }

    private static Border ProfileBadge(string label) => new()
    {
        BorderBrush = (Brush)Application.Current.Resources["BorderBrush"],
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(10),
        Padding = new Thickness(7, 2, 7, 2),
        Child = new TextBlock { Text = label, FontSize = 10, Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"] }
    };

    private static string BuildProfileAccessSummary(SiloPlayer.Core.Models.Auth.Profile profile)
    {
        var rating = string.IsNullOrWhiteSpace(profile.MaxContentRating)
            ? L("web.profiles.helpers.contentRating.any", "Any content")
            : L("web.profiles.helpers.contentRating.max", $"{profile.MaxContentRating} max", Args(("rating", profile.MaxContentRating)));
        var libraryCount = profile.AllowedLibraryIds?.Distinct().Count() ?? 0;
        var libraries = profile.LibraryRestrictionsEnabled
            ? $"{libraryCount} {(libraryCount == 1 ? "library" : "libraries")}"
            : L("web.profiles.helpers.access.allLibraries", "All libraries");
        var quality = (profile.MaxPlaybackQuality ?? "").Trim().ToLowerInvariant() switch
        {
            "2160p" or "4k" or "uhd" or "4320p" => "4K quality",
            "1080p" or "720p" or "480p" or "standard" => "Standard quality",
            _ => L("web.profiles.helpers.access.anyQuality", "Any quality"),
        };
        var age = profile.MaxAdvisoryAge.HasValue ? $"Advisory age {profile.MaxAdvisoryAge} and under{(profile.RequireAdvisoryAge ? "; rated titles only" : "")}" : null;
        var tagCount = profile.ExcludedTags?.Count ?? 0;
        var hiddenTags = tagCount == 0 ? null : L("web.profiles.helpers.access.hiddenTags", tagCount == 1 ? "Hides 1 tag" : $"Hides {tagCount} tags",
            Args(("count", tagCount), ("count_text", tagCount.ToString("N0", AppStrings.FormatCulture))));
        return string.Join(" · ", new[] { rating, age, libraries, quality, profile.RequestsAllowed ? null : L("web.profiles.helpers.access.noRequests", "No requests"), hiddenTags }.Where(value => value != null));
    }

    private async Task UseProfileAsync(SiloPlayer.Core.Models.Auth.Profile profile)
    {
        var navigation = App.Services.GetRequiredService<NavigationService>();
        var chosen = ++navigation.SettingsProfileUseRevision;
        var client = App.Services.GetRequiredService<SiloApiClient>();
        var current = client.CaptureIdentityContext();
        bool StillChosen() => chosen == navigation.SettingsProfileUseRevision;
        string? profileToken = null;
        // View as opens a locked profile without its PIN; the server allows it too.
        if (profile.HasPin && !App.Services.GetRequiredService<AuthService>().IsViewingAs &&
            (profileToken = await VerifyProfilePinAsync(profile)) == null) return;

        if (!StillChosen() || !client.IsCurrentIdentityContext(current)) return;
        if (App.Services.GetService<PlayerService>() is { } player && !await player.CloseBeforeProfileSwitchAsync(profile.Id)) return;
        if (!StillChosen() || !client.IsCurrentIdentityContext(current)) return;

        // Leave management before switching: a viewed profile may only be authorized to browse.
        StopHouseholdSessionsPolling();
        SelectHouseholdProfile(profile, profileToken);
        var selected = client.CaptureIdentityContext();
        if (!App.Services.GetRequiredService<AuthService>().IsViewingAs && navigation.Frame?.Content is SettingsPage settingsPage)
            await settingsPage.LoadProfilesAsync();
        if (!StillChosen() || !client.IsCurrentIdentityContext(selected)) return;
        App.MainWindowInstance?.NavigateToHome();
    }

    /// <summary>
    /// View as opens a locked profile without its PIN, but managing the household still needs the primary profile's (official
    /// ProfilesSettings). It is asked for before anything that needs it is read: the server refuses those reads, and that refusal
    /// would send the app back to the profile picker. False when the section must not load.
    /// </summary>
    private async Task<bool> UnlockHouseholdForViewAsAsync()
    {
        var auth = App.Services.GetRequiredService<AuthService>();
        if (!auth.IsViewingAs || auth.SelectedProfile is not { HasPin: true } ||
            App.Services.GetRequiredService<SiloApiClient>().ProfileToken != null) return true;
        if (_unlockingHousehold) return false;
        _unlockingHousehold = true;
        var authApi = App.Services.GetRequiredService<AuthApi>();
        var owner = authApi.CaptureContext();
        bool Current() => IsLoaded && !_showingSettingsOverview && ProfilesPanel.Visibility == Visibility.Visible && authApi.IsCurrentContext(owner);
        try
        {
            // Settings can open on this section before the page has a window to ask in.
            if (!IsLoaded)
            {
                var loaded = new TaskCompletionSource();
                RoutedEventHandler ready = (_, _) => loaded.TrySetResult();
                Loaded += ready;
                try { await loaded.Task; } finally { Loaded -= ready; }
            }
            var primary = (await authApi.GetProfilesAsync()).Profiles.FirstOrDefault(profile => profile.IsPrimary);
            if (!Current()) return false;
            var token = primary == null ? null
                : await VerifyProfilePinAsync(primary, L("web.profiles.picker.manageNeedsPin", "Managing profiles needs the primary profile's PIN."));
            if (!Current()) return false;
            if (primary == null || token == null) { ShowSettingsOverview(); return false; }
            if (auth.SelectedProfileId != primary.Id && App.Services.GetService<PlayerService>() is { } player &&
                !await player.CloseBeforeProfileSwitchAsync(primary.Id)) return false;
            if (!Current()) return false;
            SelectHouseholdProfile(primary, token);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (!Current()) return false;
            NoProfilesText.Text = $"Failed to load profiles: {ex.DisplayMessage()}";
            NoProfilesText.Visibility = Visibility.Visible;
            return false;
        }
        catch (OperationCanceledException) { return false; }
        finally { _unlockingHousehold = false; }
    }
    private bool _unlockingHousehold;

    private static void SelectHouseholdProfile(SiloPlayer.Core.Models.Auth.Profile profile, string? profileToken)
    {
        App.Services.GetRequiredService<AuthService>().SelectProfile(profile.Id, profileToken, profile, keepIdentity: true);
        App.Services.GetRequiredService<CatalogApi>().InvalidateLibraryCache();
        var settingsService = App.Services.GetRequiredService<SettingsService>();
        var settings = settingsService.Load();
        settings.LastProfileId = profile.Id;
        settingsService.Save(settings);
    }

    /// <summary>Asks for a profile's PIN. The proof the server answers with, or null when the window was closed without it.</summary>
    private async Task<string?> VerifyProfilePinAsync(SiloPlayer.Core.Models.Auth.Profile profile, string? reason = null)
    {
        string? profileToken = null;
        var pin = new PasswordBox
        {
            PlaceholderText = L("web.profiles.pin.placeholder", "Enter 4-digit PIN"),
            MaxLength = 4,
            PasswordRevealMode = PasswordRevealMode.Hidden,
            InputScope = new InputScope
            {
                Names = { new InputScopeName(InputScopeNameValue.NumericPin) },
            },
        };
        var error = new TextBlock
        {
            Foreground = (Brush)Application.Current.Resources["ErrorBrush"],
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };
        var content = new StackPanel
        {
            Width = 280,
            Spacing = 8,
            Children =
            {
                new TextBlock { Text = L("web.profiles.pin.label", "PIN"), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
                pin,
                error,
            },
        };
        if (reason != null) content.Children.Insert(0, new TextBlock { Text = reason, TextWrapping = TextWrapping.Wrap });
        var dialog = new ContentDialog
        {
            Title = L("web.profiles.pin.title", $"Enter PIN for {profile.Name}", Args(("name", profile.Name))),
            Content = content,
            PrimaryButtonText = L("web.profiles.pin.confirm", "Confirm"),
            CloseButtonText = L("common.cancel", "Cancel"),
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
            XamlRoot = XamlRoot,
        };
        var verified = false;
        pin.PasswordChanged += (_, _) =>
            dialog.IsPrimaryButtonEnabled = pin.Password.Length > 0;
        dialog.Opened += (_, _) => pin.Focus(FocusState.Programmatic);
        dialog.PrimaryButtonClick += async (sender, args) =>
        {
            args.Cancel = true;
            var deferral = args.GetDeferral();
            try
            {
                sender.IsPrimaryButtonEnabled = false;
                sender.PrimaryButtonText = L("web.profiles.pin.verifying", "Verifying...");
                error.Visibility = Visibility.Collapsed;
                var result = await App.Services.GetRequiredService<AuthApi>()
                    .VerifyPinAsync(profile.Id, pin.Password);
                if (result.Valid && !string.IsNullOrWhiteSpace(result.ProfileToken))
                {
                    profileToken = result.ProfileToken;
                    verified = true;
                    args.Cancel = false;
                    return;
                }

                error.Text = L("web.profiles.pin.incorrect", "Incorrect PIN");
                error.Visibility = Visibility.Visible;
                pin.Password = "";
                pin.Focus(FocusState.Programmatic);
            }
            catch (Exception ex)
            {
                error.Text = ProfilePinFeedback.Lockout(ex) ?? L("web.profiles.pin.verifyFailed", "Verification failed");
                if (ProfilePinFeedback.Lockout(ex) != null) pin.Password = "";
                error.Visibility = Visibility.Visible;
                pin.Focus(FocusState.Programmatic);
            }
            finally
            {
                sender.PrimaryButtonText = L("web.profiles.pin.confirm", "Confirm");
                sender.IsPrimaryButtonEnabled = pin.Password.Length > 0;
                deferral.Complete();
            }
        };

        await dialog.ShowAsync();
        return verified ? profileToken : null;
    }

    private sealed record HouseholdSessionOwner(ApiIdentityContext Identity, long AccessGeneration, string? AccountId);
    private sealed record HouseholdStreamDisplay(string Id, string? Poster, string Profile, bool Paused, string Delivery,
        bool Jellyfin, string Title, string? ItemId, int FileId, string? Subtitle);
    private sealed record HouseholdStreamRow(HouseholdStreamDisplay Display, Border Element, TextBlock Meta);
    private sealed class HouseholdStreamsView(StackPanel content, Border badge, TextBlock count, ProgressRing busy, TextBlock empty)
    {
        public StackPanel Content { get; } = content;
        public Border Badge { get; } = badge;
        public TextBlock Count { get; } = count;
        public ProgressRing Busy { get; } = busy;
        public TextBlock Empty { get; } = empty;
        public List<HouseholdStreamRow> Rows { get; set; } = [];
        public bool HasResult { get; set; }
    }

    private void StartHouseholdSessionsPolling()
    {
        if (_householdSessionsTimer == null)
        {
            _householdSessionsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
            _householdSessionsTimer.Tick += async (_, _) =>
            {
                if (IsLoaded && !_showingSettingsOverview && ProfilesPanel.Visibility == Visibility.Visible)
                    await LoadHouseholdSessionsAsync(showLoading: false);
            };
        }
        _householdSessionsTimer.Start();
    }

    private void StopHouseholdSessionsPolling()
    {
        _householdSessionsTimer?.Stop();
        if (_householdSessionsAuth is { } auth)
        {
            auth.UserChanged -= OnHouseholdIdentityChanged;
            auth.ProfileChanged -= OnHouseholdIdentityChanged;
            _householdSessionsAuth = null;
        }
        if (_householdSessionsClient is { } client)
        {
            client.ContextInvalidated -= OnHouseholdIdentityChanged;
            _householdSessionsClient = null;
        }
        RetireHouseholdSessions();
    }

    private void RetireHouseholdSessions()
    {
        _householdSessionsOwner = null;
        _householdSessionsRead = null;
        var lifetime = _householdSessionsLifetime;
        _householdSessionsLifetime = null;
        lifetime?.Cancel();
        lifetime?.Dispose();
        _householdStreams = null;
        HouseholdStreamsPanel.Children.Clear();
        HouseholdStreamsPanel.Visibility = Visibility.Collapsed;
    }

    private void OnHouseholdIdentityChanged()
    {
        void Retire()
        {
            if (_householdSessionsOwner is { } owner && _householdSessionsClient is { } client && owner != HouseholdOwner(client, _householdSessionsAuth!))
                RetireHouseholdSessions();
        }
        if (DispatcherQueue.HasThreadAccess) Retire();
        else DispatcherQueue.TryEnqueue(Retire);
    }

    private static HouseholdSessionOwner HouseholdOwner(SiloApiClient client, AuthService auth) =>
        new(client.CaptureIdentityContext(), client.CaptureContext().AccessGeneration, auth.CurrentUser?.Id);

    private async Task LoadHouseholdSessionsAsync(bool showLoading)
    {
        var client = App.Services.GetRequiredService<SiloApiClient>();
        var auth = App.Services.GetRequiredService<AuthService>();
        if (!AuthorizationPolicy.CanManageHousehold(auth) || auth.SelectedProfileId != client.ProfileId ||
            (auth.SelectedProfile is { HasPin: true } && string.IsNullOrWhiteSpace(client.ProfileToken)))
        {
            StopHouseholdSessionsPolling();
            return;
        }
        if (_householdSessionsClient == null)
        {
            _householdSessionsClient = client;
            client.ContextInvalidated += OnHouseholdIdentityChanged;
            _householdSessionsAuth = auth;
            auth.ProfileChanged += OnHouseholdIdentityChanged;
            auth.UserChanged += OnHouseholdIdentityChanged;
        }
        var owner = HouseholdOwner(client, auth);
        if (owner != _householdSessionsOwner)
        {
            RetireHouseholdSessions();
            _householdSessionsOwner = owner;
        }
        if (_householdSessionsRead != null) return;

        var lifetime = _householdSessionsLifetime ??= new CancellationTokenSource();
        using var read = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        read.CancelAfter(TimeSpan.FromSeconds(10));
        _householdSessionsRead = read;
        bool Current() => ReferenceEquals(_householdSessionsRead, read) && HouseholdOwner(client, auth) == owner;
        HouseholdStreamsPanel.Visibility = Visibility.Visible;
        var view = _householdStreams ??= BuildHouseholdStreamsCard(showLoading);
        view.Busy.Visibility = Visibility.Visible;
        view.Busy.IsActive = true;
        try
        {
            var sessions = await App.Services.GetRequiredService<AuthApi>().GetHouseholdSessionsAsync(read.Token);
            if (Current() && !read.IsCancellationRequested)
                UpdateHouseholdStreams(view, sessions, owner, lifetime.Token);
        }
        catch (ApiException ex) when (ex.StatusCode is 403 or 404)
        {
            if (Current()) RetireHouseholdSessions();
        }
        catch
        {
            if (Current() && !view.HasResult) UpdateHouseholdStreams(view, [], owner, lifetime.Token);
        }
        finally
        {
            if (ReferenceEquals(_householdSessionsRead, read))
            {
                _householdSessionsRead = null;
                view.Busy.IsActive = false;
                view.Busy.Visibility = Visibility.Collapsed;
            }
        }
    }

    private HouseholdStreamsView BuildHouseholdStreamsCard(bool showLoading)
    {
        var card = new Border
        {
            Background = (Brush)Application.Current.Resources["CardBackgroundBrush"],
            BorderBrush = (Brush)Application.Current.Resources["BorderBrush"],
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(16),
        };
        var header = new Grid { ColumnSpacing = 12 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleStack = new StackPanel { Spacing = 4 };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        titleRow.Children.Add(new TextBlock
        {
            Text = L("web.profiles.streams.heading", "Active streams"),
            FontSize = 14, FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)Application.Current.Resources["PrimaryTextBrush"],
            VerticalAlignment = VerticalAlignment.Center,
        });
        var count = new TextBlock { FontSize = 10, FontWeight = FontWeights.SemiBold };
        var live = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        live.Children.Add(new FontIcon { Glyph = "\uE720", FontSize = 10, VerticalAlignment = VerticalAlignment.Center });
        live.Children.Add(count);
        var badge = new Border
        {
            Background = (Brush)Application.Current.Resources["AccentBackgroundBrush"],
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(7, 2, 7, 2), Child = live, Visibility = Visibility.Collapsed,
        };
        titleRow.Children.Add(badge);
        titleStack.Children.Add(titleRow);
        titleStack.Children.Add(new TextBlock
        {
            Text = L("web.profiles.streams.hint", "Playback happening on any profile in this account."),
            FontSize = 13, Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
            TextWrapping = TextWrapping.Wrap,
        });
        header.Children.Add(titleStack);

        var busy = new ProgressRing { Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Top };
        Grid.SetColumn(busy, 1);
        header.Children.Add(busy);
        var empty = new TextBlock
        {
            Text = L("web.profiles.streams.empty", "No one is streaming right now."),
            FontSize = 13, Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
            Visibility = showLoading ? Visibility.Collapsed : Visibility.Visible,
        };
        var content = new StackPanel { Spacing = 12, Children = { header, empty } };
        if (showLoading)
        {
            for (var index = 0; index < 2; index++)
            {
                content.Children.Add(new Border
                {
                    Height = 80, Background = (Brush)Application.Current.Resources["SurfaceBrush"],
                    BorderBrush = (Brush)Application.Current.Resources["BorderBrush"], BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(10), Opacity = 0.62,
                });
            }
        }
        card.Child = content;
        HouseholdStreamsPanel.Children.Add(card);
        return new(content, badge, count, busy, empty);
    }

    private void UpdateHouseholdStreams(HouseholdStreamsView view, IReadOnlyList<PlaybackSessionSummary> sessions,
        HouseholdSessionOwner owner, CancellationToken lifetime)
    {
        var next = new List<HouseholdStreamRow>(sessions.Count);
        var reusable = new List<HouseholdStreamRow>(view.Rows);
        foreach (var session in sessions)
        {
            var display = DescribeHouseholdStream(session);
            var previous = reusable.FindIndex(row => row.Display == display);
            var row = previous < 0 ? BuildHouseholdStreamRow(display, owner, lifetime) : reusable[previous];
            if (previous >= 0) reusable.RemoveAt(previous);
            var meta = HouseholdStreamMeta(session);
            if (row.Meta.Text != meta) row.Meta.Text = meta;
            next.Add(row);
        }

        var children = view.Content.Children;
        var retained = next.Select(row => row.Element).ToHashSet();
        for (var index = children.Count - 1; index >= 2; index--)
            if (children[index] is not Border row || !retained.Contains(row)) children.RemoveAt(index);
        for (var index = 0; index < next.Count; index++)
        {
            var row = next[index].Element;
            var position = index + 2;
            if (position < children.Count && ReferenceEquals(children[position], row)) continue;
            if (children.Contains(row)) children.Remove(row);
            children.Insert(position, row);
        }
        view.Rows = next;
        view.HasResult = true;
        var count = $"{sessions.Count} live";
        if (view.Count.Text != count) view.Count.Text = count;
        view.Badge.Visibility = sessions.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        view.Empty.Visibility = sessions.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static HouseholdStreamDisplay DescribeHouseholdStream(PlaybackSessionSummary session)
    {
        var method = session.PlayMethod?.Trim().ToLowerInvariant() switch
        {
            "direct" => L("web.player.info.delivery.directPlay", "Direct play"),
            "remux" => L("web.common.activity.method.remux.label", "Remux"),
            "transcode" or "hls" => L("web.common.activity.method.transcode.label", "Transcode"),
            _ => L("web.common.activity.method.unknown.label", "Unknown"),
        };
        var bitrate = SessionDisplayText.FormatBitrate(session.StreamBitrateKbps);
        var delivery = string.IsNullOrWhiteSpace(bitrate) ? method : $"{method} · {bitrate}";
        var profile = string.IsNullOrWhiteSpace(session.ProfileName) ? L("web.profiles.streams.profileFallback", "Profile") : session.ProfileName.Trim();
        return new(session.SessionId, session.PosterUrl, profile, session.IsPaused, delivery, session.IsJellyfinClient,
            SessionDisplayText.GetTitle(session), SessionDisplayText.GetItemId(session), session.MediaFileId, SessionDisplayText.GetSubtitle(session));
    }

    private static string HouseholdStreamMeta(PlaybackSessionSummary session) => string.Join(" · ", new[]
    {
        FormatHouseholdStreamElapsed(session.StartedAt), SessionDisplayText.GetClientLabel(session),
        session.ClientIp?.Trim() ?? "", session.NodeDisplayName?.Trim() ?? "",
    }.Where(value => !string.IsNullOrWhiteSpace(value)));

    private HouseholdStreamRow BuildHouseholdStreamRow(HouseholdStreamDisplay display, HouseholdSessionOwner owner,
        CancellationToken lifetime)
    {
        var row = new Border
        {
            BorderBrush = (Brush)Application.Current.Resources["BorderBrush"],
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(12),
        };
        var layout = new Grid { ColumnSpacing = 12 };
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var poster = new Border
        {
            Width = 40, Height = 56, Background = (Brush)Application.Current.Resources["SurfaceBrush"],
            CornerRadius = new CornerRadius(4), VerticalAlignment = VerticalAlignment.Top,
        };
        var client = _householdSessionsClient!;
        var auth = _householdSessionsAuth!;
        bool Current() => !lifetime.IsCancellationRequested && HouseholdOwner(client, auth) == owner;
        if (AdminPosterArtwork.WebUrl(display.Poster) is { } url)
        {
            var image = new Image { Stretch = Stretch.UniformToFill };
            poster.Child = image;
            var artwork = new AdminPosterArtwork(row, "household-poster:" + owner.AccountId, Current, lifetime, 40, source => image.Source = source);
            artwork.SetUrl(url);
        }
        layout.Children.Add(poster);

        var content = new StackPanel { Spacing = 6 };
        var badgeRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        badgeRow.Children.Add(ProfileBadge(display.Profile));
        badgeRow.Children.Add(ProfileBadge(display.Paused ? "\u23F8  Paused" : "\u25B6  Playing"));
        badgeRow.Children.Add(new TextBlock
        {
            Text = display.Delivery, FontSize = 11,
            Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
            VerticalAlignment = VerticalAlignment.Center,
        });
        if (display.Jellyfin) badgeRow.Children.Add(ProfileBadge("JF"));
        content.Children.Add(badgeRow);

        if (display.ItemId is { } item && display.FileId > 0)
        {
            var link = new HyperlinkButton
            {
                Content = display.Title, Padding = new Thickness(0), FontSize = 13, FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)Application.Current.Resources["PrimaryTextBrush"],
            };
            link.Click += (_, _) =>
            {
                if (row.IsLoaded && Current()) _ = App.Services.GetRequiredService<PlayerService>().PlayAsync(item, fileId: display.FileId);
            };
            content.Children.Add(link);
        }
        else
        {
            content.Children.Add(new TextBlock
            {
                Text = display.Title, FontSize = 13, FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)Application.Current.Resources["PrimaryTextBrush"],
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        }

        if (!string.IsNullOrWhiteSpace(display.Subtitle))
            content.Children.Add(new TextBlock { Text = display.Subtitle, FontSize = 11, Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"], TextTrimming = TextTrimming.CharacterEllipsis });

        var meta = new TextBlock
        {
            FontSize = 11, Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        content.Children.Add(meta);
        Grid.SetColumn(content, 1);
        layout.Children.Add(content);
        row.Child = layout;
        return new(display, row, meta);
    }

    private static string FormatHouseholdStreamElapsed(string startedAt)
    {
        if (!DateTimeOffset.TryParse(startedAt, out var started)) return "";
        var minutes = Math.Max(0, (int)Math.Floor((DateTimeOffset.UtcNow - started.ToUniversalTime()).TotalMinutes));
        if (minutes < 60) return L("web.profiles.streams.elapsedMinutes", $"{minutes}m", Args(("minutes", Count(minutes))));
        var hours = minutes / 60;
        var remainder = minutes % 60;
        return remainder > 0 ? L("web.common.format.runtime.hoursMinutes", $"{hours}h {remainder}m", Args(("hours", Count(hours)), ("minutes", Count(remainder))))
            : L("web.profiles.streams.elapsedHours", $"{hours}h", Args(("hours", Count(hours))));
    }

    private async void AddProfileButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await Dialogs.ProfileEditorDialog.ShowAsync(XamlRoot, profile: null);
            // A fresh read in the editor can refuse an Add that another client
            // has filled. Refresh even then so the limit replaces the stale action.
            await LoadProfilesAsync();
        }
        catch (Exception ex) { ViewModel.ErrorMessage = $"Couldn't open the new profile form: {ex.DisplayMessage()}"; }
    }

    /// <summary>
    /// Opens the current WebUI-equivalent editor for identity, PIN, avatars,
    /// content limits, playback quality, and library access.
    /// </summary>
    private async Task ShowEditProfileDialogAsync(SiloPlayer.Core.Models.Auth.Profile profile)
    {
        try
        {
            var result = await Dialogs.ProfileEditorDialog.ShowWithContextAsync(XamlRoot, profile);
            if (result.ProfileMissing)
            {
                App.Services.GetRequiredService<SiloPlayer.Services.ToastService>()
                    .Warning(L("web.settings.profiles.unavailable", "This profile is no longer available."));
                await LoadProfilesAsync();
                return;
            }
            if (result.Profile is { } saved) await ApplyEditedProfileAsync(saved, result.Pin);
        }
        catch (Exception ex)
        {
            var errDialog = new ContentDialog
            {
                Title = "Couldn't update profile",
                Content = ex.DisplayMessage(),
                CloseButtonText = "OK",
                XamlRoot = this.XamlRoot,
            };
            await errDialog.ShowAsync();
        }
    }

    private async Task ApplyEditedProfileAsync(Profile saved, string? pin)
    {
        var auth = App.Services.GetRequiredService<AuthService>();
        if (string.Equals(saved.Id, auth.SelectedProfileId, StringComparison.Ordinal))
        {
            var client = App.Services.GetRequiredService<SiloApiClient>();
            var owner = client.CaptureIdentityContext();
            var profileToken = client.ProfileToken;
            if (string.IsNullOrWhiteSpace(profileToken) && !string.IsNullOrWhiteSpace(pin) && saved.HasPin)
            {
                try
                {
                    var verification = await App.Services.GetRequiredService<AuthApi>().VerifyPinAsync(saved.Id, pin);
                    if (verification.Valid && !string.IsNullOrWhiteSpace(verification.ProfileToken))
                        profileToken = verification.ProfileToken;
                    else
                    {
                        App.Services.GetRequiredService<SiloPlayer.Services.ToastService>()
                            .Error(L("web.settings.profiles.savedPinFailed", "Profile saved, but PIN verification failed"));
                        await LoadProfilesAsync();
                        return;
                    }
                }
                catch (Exception ex)
                {
                    App.Services.GetRequiredService<SiloPlayer.Services.ToastService>()
                        .Error(ProfilePinFeedback.Lockout(ex) is { } lockout
                            ? L("web.settings.profiles.savedWithLockout", $"Profile saved. {lockout}", Args(("lockout", lockout))) : L("web.settings.profiles.savedPinFailed", "Profile saved, but PIN verification failed"));
                    await LoadProfilesAsync();
                    return;
                }
            }

            if (!client.IsCurrentIdentityContext(owner)) return;
            auth.SelectProfile(saved.Id, profileToken, saved, keepIdentity: true);
        }
        await LoadProfilesAsync();
    }
}
