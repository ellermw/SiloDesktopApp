using SiloPlayer.Core.Localization;
using System.ComponentModel;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.ViewModels;
using SiloPlayer.Controls;
using SiloPlayer.Services;

namespace SiloPlayer.Views;

/// <summary>
/// Desktop mirror of <c>web/src/pages/Calendar.tsx</c>: a Mon–Sun week view
/// of upcoming releases and new episodes, with filter (following/trending/everything),
/// optional library scope, and prev/today/next navigation. Each day is rendered
/// as a horizontal scroll row of event cards, closely matching the web DayGroup.
/// </summary>
public sealed partial class CalendarPage : Page
{
    private static readonly AsyncWorkThrottle PosterLoadThrottle = new(4);
    public CalendarViewModel ViewModel { get; }

    private bool _eventsAttached;
    private bool _suppressLibraryEvent;
    private string? _selectedDay;
    private readonly Dictionary<string, FrameworkElement> _dayGroups = new(StringComparer.Ordinal);
    private readonly List<Border> _skeletonPosters = [];
    private readonly List<FrameworkElement> _skeletonRows = [];
    private bool _contentBuilt;
    private bool _daysBuildQueued;
    private bool _suppressPresetEvent;
    private int _layoutBucket = -1;
    private double _gutter = 48;
    private double _eventCardWidth = 185;
    private CancellationTokenSource? _imageLoadCts;
    private readonly UICustomizationService _uiCustomization = App.Services.GetRequiredService<UICustomizationService>();
    private readonly Dictionary<string, Border> _focusedPills = new(StringComparer.Ordinal);
    private double _lastMobileHeaderScrollY;

    public CalendarPage()
    {
        ViewModel = App.Services.GetRequiredService<CalendarViewModel>();
        this.InitializeComponent();
        SiloPlayer.Services.AppLocalization.Register(this, () =>
        {
            ViewModel.RefreshLocalization();
            ViewModel.WeekRangeLabel = CalendarViewModel.FormatWeekRangeLabel(ViewModel.WeekStart);
            if (IsLoaded) RebuildAll();
        });
        BuildFilterPills();
        NavigationCacheMode = NavigationCacheMode.Required;
        BuildLoadingSkeleton();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _lastMobileHeaderScrollY = ContentScrollViewer.VerticalOffset;
        App.MainWindowInstance?.SetMobileHeaderHidden(false);
        RenewImageLoadScope();
        _uiCustomization.Changed += Presentation_Changed;
    }

    private async void Page_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!_eventsAttached)
            {
                _eventsAttached = true;
                ViewModel.Days.CollectionChanged += OnDaysChanged;
                ViewModel.PropertyChanged += OnViewModelPropertyChanged;
                ViewModel.Libraries.CollectionChanged += OnLibrariesChanged;
            }

            if ((!ViewModel.HasLoaded && ViewModel.ErrorMessage == null) || !ViewModel.HasCurrentContext)
                await ViewModel.LoadCommand.ExecuteAsync(null);

            if (!_contentBuilt)
                RebuildAll();
        }
        catch (Exception ex)
        {
            ViewModel.SetLocalizedMessage(nameof(ViewModel.ErrorMessage), () => SiloPlayer.Controls.MediaItemCardActions.Problem(ex, $"Error: {ex.Message}"), value => ViewModel.ErrorMessage = value);
        }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        App.MainWindowInstance?.SetMobileHeaderHidden(false);
        ViewModel.CancelLoad();
        CancelImageLoads();
        _uiCustomization.Changed -= Presentation_Changed;
        if (_eventsAttached)
        {
            ViewModel.Days.CollectionChanged -= OnDaysChanged;
            ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            ViewModel.Libraries.CollectionChanged -= OnLibrariesChanged;
            _eventsAttached = false;
        }
    }

    private void ContentScrollViewer_ViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        UpdateWeekNavigatorPosition();
        var y = ContentScrollViewer.VerticalOffset;
        var delta = y - _lastMobileHeaderScrollY;
        if (Math.Abs(delta) <= 4)
            return;

        if (delta > 0 && y > 80)
            App.MainWindowInstance?.SetMobileHeaderHidden(true);
        else if (delta < 0)
            App.MainWindowInstance?.SetMobileHeaderHidden(false);

        _lastMobileHeaderScrollY = y;
    }

    private void HeaderGrid_SizeChanged(object sender, SizeChangedEventArgs e)
        => UpdateWeekNavigatorPosition();

    private void WeekNavigator_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        WeekNavigatorSpace.Height = e.NewSize.Height;
        UpdateWeekNavigatorPosition();
    }

    private void UpdateWeekNavigatorPosition()
    {
        // Keep one interactive navigator outside the scrolling viewport. The
        // spacer preserves its original position and prevents content jumping.
        if (WeekNavigatorTranslation == null) return;
        var originalTop = HeaderGrid.Margin.Top + HeaderGrid.ActualHeight + HeaderGrid.Margin.Bottom;
        WeekNavigatorTranslation.Y = Math.Max(8, originalTop - ContentScrollViewer.VerticalOffset);
    }

    // ---------- Reactive wiring ----------

    private void OnDaysChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (_daysBuildQueued) return;
        _daysBuildQueued = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            _daysBuildQueued = false;
            BuildWeekStrip();
            BuildDayRows();
            _contentBuilt = true;
        });
    }

    private void OnLibrariesChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        => DispatcherQueue.TryEnqueue(BuildLibraryDropdown);

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ViewModel.WeekStart))
            DispatcherQueue.TryEnqueue(BuildWeekStrip);
        else if (e.PropertyName == nameof(ViewModel.Filter))
            DispatcherQueue.TryEnqueue(() => { BuildFilterPills(); UpdateEmptyState(); });
        else if (e.PropertyName == nameof(ViewModel.IsEmpty))
            DispatcherQueue.TryEnqueue(UpdateEmptyState);
        else if (e.PropertyName == nameof(ViewModel.IsLoading))
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!ViewModel.IsLoading) UpdateEmptyState();
            });
    }

    private void RebuildAll()
    {
        BuildWeekStrip();
        BuildFilterPills();
        BuildLibraryDropdown();
        BuildDayRows();
        UpdateEmptyState();
        _contentBuilt = true;
    }

    // ---------- Header: filter pills ----------

    private void BuildFilterPills()
    {
        ApplyPillStyle(FilterFollowingBtn, ViewModel.Filter == "following");
        ApplyPillStyle(FilterTrendingBtn, ViewModel.Filter == "trending");
        ApplyPillStyle(FilterEverythingBtn, ViewModel.Filter == "everything");
        _suppressPresetEvent = true;
        try
        {
            CompactPresetComboBox.SelectedIndex = ViewModel.Filter switch
            {
                "trending" => 1,
                "everything" => 2,
                _ => 0,
            };
            // The preset items stay in the closed dropdown, so their keys are applied from here.
            // Restoring the selection for the new text is not a choice the person made.
            SiloPlayer.Services.Localized.RefreshItems(CompactPresetComboBox);
        }
        finally { _suppressPresetEvent = false; }
    }

    private void ApplyPillStyle(Button btn, bool active)
    {
        var key = active ? "FilterPillActiveButtonStyle" : "FilterPillButtonStyle";
        btn.Style = (Style)Resources[key];
    }

    private async void FilterFollowingBtn_Click(object sender, RoutedEventArgs e)
        => await ViewModel.SetFilterAsync("following");

    private async void FilterTrendingBtn_Click(object sender, RoutedEventArgs e)
        => await ViewModel.SetFilterAsync("trending");

    private async void FilterEverythingBtn_Click(object sender, RoutedEventArgs e)
        => await ViewModel.SetFilterAsync("everything");

    private async void CompactPresetComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressPresetEvent || CompactPresetComboBox.SelectedItem is not ComboBoxItem item) return;
        await ViewModel.SetFilterAsync(item.Tag?.ToString() ?? "following");
    }

    private async void ShowTrending_Click(object sender, RoutedEventArgs e)
        => await ViewModel.SetFilterAsync("trending");

    private async void ShowEverything_Click(object sender, RoutedEventArgs e)
        => await ViewModel.SetFilterAsync("everything");

    // ---------- Header: library dropdown ----------

    private void BuildLibraryDropdown()
    {
        // Web parity: only show the library filter when the user has 2+ libraries.
        if (ViewModel.Libraries.Count <= 1)
        {
            LibraryComboBox.Visibility = Visibility.Collapsed;
            return;
        }

        _suppressLibraryEvent = true;
        try
        {
            LibraryComboBox.Items.Clear();
            LibraryComboBox.Items.Add(SiloPlayer.Controls.MediaItemCardActions.Localize(new ComboBoxItem { Content = "All Libraries", Tag = null }, content: "web.calendar.allLibraries"));
            foreach (var lib in ViewModel.Libraries)
                LibraryComboBox.Items.Add(new ComboBoxItem { Content = lib.Name, Tag = lib.Id });

            // New items do not load while the dropdown is closed: apply their keys before selecting.
            SiloPlayer.Services.Localized.RefreshItems(LibraryComboBox);
            LibraryComboBox.SelectedIndex = 0;
            if (ViewModel.LibraryId.HasValue)
            {
                for (int i = 1; i < LibraryComboBox.Items.Count; i++)
                {
                    if (LibraryComboBox.Items[i] is ComboBoxItem cbi
                        && cbi.Tag is int id
                        && id == ViewModel.LibraryId.Value)
                    {
                        LibraryComboBox.SelectedIndex = i;
                        break;
                    }
                }
            }
        }
        finally
        {
            _suppressLibraryEvent = false;
        }

        LibraryComboBox.Visibility = Visibility.Visible;
    }

    private async void LibraryComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressLibraryEvent) return;
        if (LibraryComboBox.SelectedItem is not ComboBoxItem item) return;
        int? id = item.Tag is int i ? i : null;
        await ViewModel.SetLibraryAsync(id);
    }

    // ---------- Week strip (7 day cells with event dots) ----------

    private void BuildWeekStrip()
    {
        var compact = WebUiViewport.Width(this, ActualWidth) < 640;
        WeekStripPanel.Children.Clear();
        WeekStripPanel.ColumnDefinitions.Clear();
        for (var i = 0; i < 7; i++)
            WeekStripPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var datesWithEvents = new HashSet<string>();
        foreach (var d in ViewModel.Days) datesWithEvents.Add(d.Date);

        var days = CalendarViewModel.GetWeekDays(ViewModel.WeekStart);
        var activeSelectedDay = _selectedDay != null && days.Contains(_selectedDay) ? _selectedDay : null;
        for (var dayIndex = 0; dayIndex < days.Count; dayIndex++)
        {
            var dateStr = days[dayIndex];
            var (shortLabel, compactLabel, day) = CalendarViewModel.FormatShortDay(dateStr);
            // Below the md breakpoint (768) the button is too narrow for a long short name (#5230); the button's name keeps the full day heading.
            var label = WebUiViewport.Width(this, ActualWidth) < 768 ? compactLabel : shortLabel;
            var today = CalendarViewModel.IsToday(dateStr);
            var hasEvents = datesWithEvents.Contains(dateStr);
            var selected = dateStr == activeSelectedDay;

            var cellSurface = new Border
            {
                Style = (Style)Resources["WeekDayCellBorderStyle"],
                Padding = compact ? new Thickness(2, 8, 2, 8) : new Thickness(8, 10, 8, 10),
                MinHeight = compact ? 52 : 56,
            };
            if (selected)
            {
                cellSurface.Background = (Brush)Application.Current.Resources["AccentBrush"];
                cellSurface.BorderBrush = (Brush)Application.Current.Resources["AccentBrush"];
            }
            else if (today)
            {
                // Highlight today with a subtle accent background (web: bg-primary/15 ring)
                cellSurface.Background = new SolidColorBrush(((SolidColorBrush)Application.Current.Resources["AccentBrush"]).Color) { Opacity = .15 };
                cellSurface.BorderBrush = (Brush)Application.Current.Resources["AccentMarkBrush"];
            }

            var stack = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                Spacing = compact ? 2 : 4,
            };

            // Day label (MON/TUE/…) — text-[11px] font-medium uppercase
            stack.Children.Add(new TextBlock
            {
                Text = label.ToUpperInvariant(),
                FontSize = compact ? 10 : 11,
                LineHeight = compact ? 15 : 16.5,
                LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                CharacterSpacing = 25,
                FontWeight = Microsoft.UI.Text.FontWeights.Medium,
                Foreground = selected
                    ? (Brush)Application.Current.Resources["AccentForegroundBrush"]
                    : today ? (Brush)Application.Current.Resources["AccentBrush"]
                    : (Brush)Application.Current.Resources["SecondaryTextBrush"],
                HorizontalAlignment = HorizontalAlignment.Center,
            });

            // Day number — text-base (16) font-semibold
            stack.Children.Add(new TextBlock
            {
                Text = day.ToString(),
                FontSize = compact ? 14 : 16,
                LineHeight = compact ? 21 : 24,
                LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                Foreground = selected
                    ? (Brush)Application.Current.Resources["AccentForegroundBrush"]
                    : today ? (Brush)Application.Current.Resources["AccentBrush"]
                    : (Brush)Application.Current.Resources["PrimaryTextBrush"],
                HorizontalAlignment = HorizontalAlignment.Center,
            });

            // Event dot — h-1.5 w-1.5 = 6x6. Always allocates 6px row so cells
            // with/without events have identical heights.
            var dotContainer = new Grid { Height = 4, Width = 4, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 2, 0, 0) };
            if (hasEvents)
            {
                dotContainer.Children.Add(new Ellipse
                {
                    Width = 4,
                    Height = 4,
                    Fill = selected
                        ? (Brush)Application.Current.Resources["AccentForegroundBrush"]
                        : today ? (Brush)Application.Current.Resources["AccentBrush"]
                        : (Brush)Application.Current.Resources["SecondaryTextBrush"],
                });
            }
            stack.Children.Add(dotContainer);

            cellSurface.Child = stack;
            // CSS rings do not consume layout space. Keep the outline separate
            // so today's/selected cell does not make the whole week strip taller.
            var cellContent = new Grid();
            cellContent.Children.Add(cellSurface);
            if (selected || today)
                cellContent.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(16),
                    BorderBrush = cellSurface.BorderBrush,
                    BorderThickness = new Thickness(1),
                    Opacity = selected ? 1 : .25,
                    IsHitTestVisible = false,
                });
            var cell = new Button
            {
                Content = cellContent,
                Padding = new Thickness(0),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                CornerRadius = new CornerRadius(16),
            };
            AutomationProperties.SetName(
                cell,
                $"{CalendarViewModel.FormatDayHeading(dateStr)}{(hasEvents ? ", scheduled releases" : ", nothing scheduled")}");
            AutomationProperties.SetHelpText(cell, selected ? "Selected day" : "Select day");
            cell.Click += (_, _) => SelectDay(dateStr, hasEvents);
            Grid.SetColumn(cell, dayIndex);
            WeekStripPanel.Children.Add(cell);
        }

        SelectedDayEmptyState.Visibility = activeSelectedDay != null &&
            !datesWithEvents.Contains(activeSelectedDay) && !ViewModel.IsLoading
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (SelectedDayEmptyState.Visibility == Visibility.Visible)
            SelectedDayEmptyText.Text = SiloPlayer.Core.Localization.AppStrings.Get("web.calendar.nothingScheduledFor", new Dictionary<string, object?> { ["date"] = CalendarViewModel.FormatDayHeading(activeSelectedDay!) });
    }

    // ---------- Day rows ----------

    private void BuildDayRows()
    {
        // A week, preset, or responsive rebuild replaces every card. Stop the
        // detached poster work before queuing the replacement set.
        RenewImageLoadScope();
        DaysPanel.Children.Clear();
        _dayGroups.Clear();
        _focusedPills.Clear();

        foreach (var day in ViewModel.Days)
        {
            if (day.Items.Count == 0) continue;
            var group = BuildDayGroup(day);
            _dayGroups[day.Date] = group;
            DaysPanel.Children.Add(group);
        }

        UpdateEmptyState();
    }

    private void SelectDay(string date, bool hasEvents)
    {
        _selectedDay = date;
        BuildWeekStrip();
        foreach (var (day, pill) in _focusedPills) pill.Visibility = day == date ? Visibility.Visible : Visibility.Collapsed;
        if (!hasEvents || !_dayGroups.TryGetValue(date, out var group)) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (ContentScrollViewer.Content is not UIElement content) return;
            var point = group.TransformToVisual(content).TransformPoint(new Point(0, 0));
            ContentScrollViewer.ChangeView(null, Math.Max(0, point.Y - WeekNavigatorBorder.ActualHeight - 24), null, !SystemMotion.AnimationsEnabled);
        });
    }

    private FrameworkElement BuildDayGroup(CalendarDay day)
    {
        // Web parity (DayGroup.tsx): day heading + horizontally scrolling row of cards.
        var container = new Grid();
        container.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        container.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // --- Heading row: "Monday, April 7th" + optional "Today" pill ---
        var headingGrid = new Grid { Margin = new Thickness(_gutter, 0, _gutter, 20) };
        headingGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headingGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headingGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var headingText = new TextBlock
        {
            Text = CalendarViewModel.FormatDayHeading(day.Date),
            FontSize = 20,
            LineHeight = 28,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            CharacterSpacing = -25,
            Foreground = (Brush)Application.Current.Resources["PrimaryTextBrush"],
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(headingText, 0);
        headingGrid.Children.Add(headingText);

        if (CalendarViewModel.IsToday(day.Date))
        {
            var todayPill = new Border
            {
                Background = (Brush)Application.Current.Resources["AccentBrush"],
                Height = 20,
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(8, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left,
                Child = SiloPlayer.Controls.MediaItemCardActions.Localize(new TextBlock
                {
                    Text = "TODAY",
                    FontSize = 10,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = (Brush)Application.Current.Resources["AccentForegroundBrush"],
                    VerticalAlignment = VerticalAlignment.Center,
                }, text: "web.calendar.today", uppercase: true),
            };
            Grid.SetColumn(todayPill, 1);
            headingGrid.Children.Add(todayPill);
        }

        var pills = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        foreach (var existing in headingGrid.Children.OfType<Border>().ToArray()) { headingGrid.Children.Remove(existing); pills.Children.Add(existing); }
        var focused = new Border { Height = 21, Padding = new Thickness(8, 2, 8, 2), CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1), BorderBrush = new SolidColorBrush(((SolidColorBrush)Application.Current.Resources["AccentMarkBrush"]).Color) { Opacity = .4 }, Visibility = day.Date == _selectedDay ? Visibility.Visible : Visibility.Collapsed, Child = SiloPlayer.Controls.MediaItemCardActions.Localize(new TextBlock { Text = "FOCUSED", FontSize = 10, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = (Brush)Application.Current.Resources["AccentBrush"], VerticalAlignment = VerticalAlignment.Center }, text: "web.calendar.focused", uppercase: true) };
        pills.Children.Add(focused); _focusedPills[day.Date] = focused; Grid.SetColumn(pills, 1); headingGrid.Children.Add(pills);
        Grid.SetRow(headingGrid, 0);
        container.Children.Add(headingGrid);

        // --- Horizontal scroll row of event cards ---
        var scroller = SiloPlayer.Helpers.ScrollbarGutter.ReserveBottom(new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollMode = ScrollMode.Enabled,
            VerticalScrollMode = ScrollMode.Disabled,
        });

        var cardsPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = WebUiViewport.Width(this, ActualWidth) >= 1024 ? 20 : 16,
            Margin = new Thickness(_gutter, 0, _gutter, 0),
        };

        foreach (var ev in day.Items)
            cardsPanel.Children.Add(BuildEventCard(ev));

        scroller.Content = cardsPanel;
        var rail = new CarouselRail(scroller, webUiEdges: true);
        Grid.SetRow(rail, 1);
        container.Children.Add(rail);

        return container;
    }

    private FrameworkElement BuildEventCard(CalendarEvent ev)
    {
        // Mirrors web CalendarEventCard: poster (2:3), title, subtitle (e.g. S1 · E3), optional air time,
        // plus top-left badge pills from ev.Badges.
        var cardWidth = _eventCardWidth;
        var posterHeight = cardWidth * 1.5; // 2:3 aspect

        var root = new Grid { Width = cardWidth, Margin = new Thickness(0) };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(posterHeight) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var backgroundColor = ((SolidColorBrush)Application.Current.Resources["AppBackgroundBrush"]).Color;
        // The watched marker and the badges sit outside the dimmed artwork layer and keep full strength (official #4807).
        var markerColor = backgroundColor;
        // The source grayscale filter covers the artwork layer, which includes the scrim.
        if (ev.Watched)
        {
            var gray = (byte)Math.Round(backgroundColor.R * .2126 + backgroundColor.G * .7152 + backgroundColor.B * .0722);
            backgroundColor = Windows.UI.Color.FromArgb(255, gray, gray, gray);
        }
        // --- Poster panel ---
        var posterPanel = new Grid
        {
            CornerRadius = new CornerRadius(16),
            // The page background behind a watched card keeps its dimmed artwork as dark as when the whole card faded into the page.
            Background = (Brush)Application.Current.Resources[ev.Watched ? "AppBackgroundBrush" : "CardBackgroundBrush"],
        };
        // Only the artwork (poster, fallback art and scrim) is dimmed on a watched card.
        var artworkLayer = new Grid { Opacity = ev.Watched ? .6 : 1 };
        posterPanel.Children.Add(artworkLayer);

        var artworkFallback = new DefaultArtwork { MediaType = ev.Type == "movie" ? "movie" : "series", Thumbhash = ev.PosterThumbhash };
        artworkFallback.Visibility = string.IsNullOrEmpty(ev.PosterUrl) ? Visibility.Visible : Visibility.Collapsed;
        artworkLayer.Children.Add(artworkFallback);
        var posterImage = new Image { FlowDirection = FlowDirection.LeftToRight,
            Stretch = Stretch.UniformToFill,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0,
        };
        artworkLayer.Children.Add(posterImage);
        posterImage.ImageOpened += (_, _) => artworkFallback.Visibility = Visibility.Collapsed;
        posterImage.ImageFailed += (_, _) => { posterImage.Source = null; posterImage.Opacity = 0; artworkFallback.Visibility = Visibility.Visible; _ = artworkFallback.ShowThumbhashAsync(); };
        if (ev.Watched)
        {
            var check = new Border { Width = 32, Height = 32, CornerRadius = new CornerRadius(16), Background = new SolidColorBrush(Windows.UI.Color.FromArgb(179, markerColor.R, markerColor.G, markerColor.B)), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false, Child = new FontIcon { Glyph = "\uE73E", FontSize = 16 } };
            Canvas.SetZIndex(check, 2); SiloPlayer.Controls.MediaItemCardActions.Localize(check, name: "web.calendar.watched"); posterPanel.Children.Add(check);
        }

        // Bottom gradient overlay for legibility
        var gradient = new Border
        {
            VerticalAlignment = VerticalAlignment.Bottom,
            Height = 96,
            Opacity = .9,
            IsHitTestVisible = false,
        };
        var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        brush.GradientStops.Add(new GradientStop { Offset = 0.0, Color = Microsoft.UI.Colors.Transparent });

        brush.GradientStops.Add(new GradientStop { Offset = 1.0, Color = Windows.UI.Color.FromArgb(179, backgroundColor.R, backgroundColor.G, backgroundColor.B) });
        gradient.Background = brush;
        artworkLayer.Children.Add(gradient);

        // Badges (top-left) — only the first badge to keep the card clean, matching the web card's pill row size
        if (ev.Badges is { Count: > 0 })
        {
            var badgeStack = new WrapPanel
            {
                HorizontalSpacing = 4,
                VerticalSpacing = 4,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(10, 10, 10, 0),
            };
            foreach (var badge in ev.Badges)
            {
                badgeStack.Children.Add(BuildBadgePill(badge));
            }
            posterPanel.Children.Add(badgeStack);
        }

        Grid.SetRow(posterPanel, 0);
        root.Children.Add(posterPanel);

        // --- Text block under the poster ---
        var textStack = new StackPanel { Margin = new Thickness(4, 12, 4, 0), Spacing = 0 };

        textStack.Children.Add(new TextBlock
        {
            Text = ev.Title,
            CharacterSpacing = -25,
            FontSize = 14,
            LineHeight = 21,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = (Brush)Application.Current.Resources[ev.Watched ? "SecondaryTextBrush" : "PrimaryTextBrush"],
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
        });

        var subtitle = FormatSubtitle(ev);
        if (!string.IsNullOrEmpty(subtitle))
        {
            textStack.Children.Add(new TextBlock
            {
                Text = subtitle.ToUpperInvariant(),
                FontSize = 11,
                LineHeight = 16.5,
                LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                FontWeight = Microsoft.UI.Text.FontWeights.Medium,
                Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
                CharacterSpacing = 140,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1,
                Margin = new Thickness(0, 4, 0, 0),
            });
        }

        var airTime = FormatAirTime(ev.AirTime, ev.AirAt);
        if (!string.IsNullOrEmpty(airTime))
        {
            textStack.Children.Add(new TextBlock
            {
                Text = airTime,
                FontSize = 11,
                LineHeight = 16.5,
                LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                Margin = new Thickness(0, 2, 0, 0),
                FontWeight = Microsoft.UI.Text.FontWeights.Medium,
                Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
            });
        }

        Grid.SetRow(textStack, 1);
        textStack.Visibility = Visibility.Visible;
        root.Children.Add(textStack);

        // Use an actual button rather than a mouse-only tapped Grid. This keeps
        // CalendarEventCard parity for keyboard, controller, and accessibility
        // clients while retaining the exact visual card surface.
        var cardButton = new Button
        {
            Content = root,
            Width = cardWidth,
            Padding = new Thickness(0),
            Margin = new Thickness(0),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Left,
            VerticalContentAlignment = VerticalAlignment.Top,
            CornerRadius = new CornerRadius(12),
        };
        var accessibleSubtitle = FormatSubtitle(ev);
        var accessibleTime = FormatAirTime(ev.AirTime, ev.AirAt);
        AutomationProperties.SetName(cardButton, string.Join(", ", new[]
        {
            ev.Title,
            accessibleSubtitle,
            accessibleTime,
        }.Where(value => !string.IsNullOrWhiteSpace(value))));
        cardButton.Click += (_, _) =>
        {
            var nav = App.Services.GetRequiredService<NavigationService>();
            var targetId = ev.Type == "movie"
                ? ev.ContentId
                : (ev.SeriesId ?? ev.ContentId);
            if (!string.IsNullOrEmpty(targetId))
                nav.Navigate<ItemDetailPage>(targetId);
        };

        // Load the poster asynchronously (don't block UI on dozens of simultaneous decodes)
        _ = LoadEventPosterAsync(posterImage, ev, artworkFallback);

        return cardButton;
    }

    private Border BuildBadgePill(string badge)
    {
        var label = UpcomingBadgePresentation.Label(badge);

        var isPremiere = badge is "series_premiere" or "season_premiere";

        Brush background;
        Brush foreground;
        Brush outline;

        // Finale, Digital and Physical keep the WebUI's dark pill on every theme.
        static SolidColorBrush Argb(uint value) => new(Windows.UI.Color.FromArgb(
            (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value));

        if (isPremiere)
        {
            foreground = (Brush)Application.Current.Resources["AccentBrush"];
            background = new SolidColorBrush(((SolidColorBrush)foreground).Color) { Opacity = .2 };
            outline = new SolidColorBrush(((SolidColorBrush)foreground).Color) { Opacity = .4 };
        }
        else if (UpcomingBadgePresentation.FixedPalette(badge) is { } palette)
        {
            background = Argb(palette.Background);
            foreground = Argb(palette.Foreground);
            outline = Argb(palette.Outline);
        }
        else
        {
            background = (Brush)Application.Current.Resources["SurfaceBrush"];
            foreground = (Brush)Application.Current.Resources["PrimaryTextBrush"];
            outline = new SolidColorBrush(((SolidColorBrush)Application.Current.Resources["BorderBrush"]).Color) { Opacity = .5 };
        }

        //10px line +2px vertical padding +1px border on each side.
        return new Border
        {
            Background = background,
            CornerRadius = new CornerRadius(8),
            Height = 16,
            Padding = new Thickness(8, 2, 8, 2),
            BorderThickness = new Thickness(1),
            BorderBrush = outline,
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = new TextBlock
            {
                Text = label.ToUpperInvariant(),
                FontSize = 10,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                CharacterSpacing = 50,
                LineHeight = 10,
                LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                Foreground = foreground,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
    }

    /// <summary>
    /// Mirrors <c>formatUpcomingSubtitle</c> from
    /// <c>web/src/lib/upcomingEventPresentation.ts</c>.
    /// </summary>
    private static string FormatSubtitle(CalendarEvent ev)
    {
        if ((ev.Type == "episode" || ev.Type == "season_premiere") && ev.SeasonNumber.HasValue)
        {
            if (ev.EpisodeNumber.HasValue)
            {
                var title = !string.IsNullOrEmpty(ev.EpisodeTitle) ? $" - {ev.EpisodeTitle}" : "";
                return $"S{ev.SeasonNumber} \u00B7 E{ev.EpisodeNumber}{title}";
            }
            var extra = !string.IsNullOrEmpty(ev.EpisodeTitle) ? $" \u00B7 {ev.EpisodeTitle}" : "";
            return $"Season {ev.SeasonNumber}{extra}";
        }
        if (ev.Type == "movie") return "Movie";
        return "";
    }

    /// <summary>Mirrors <c>formatUpcomingTime</c> — HH:MM[:SS] → localized h:mm.</summary>
    private static string? FormatAirTime(string? airTime, string? airAt)
    {
        if (!string.IsNullOrWhiteSpace(airAt) &&
            DateTimeOffset.TryParse(airAt, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AllowWhiteSpaces, out var instant))
            return DateTimeDisplay.FormatTime(instant);
        if (string.IsNullOrEmpty(airTime)) return null;
        if (TimeSpan.TryParse(airTime, out var ts))
        {
            var dt = DateTime.Today.Add(ts);
            return DateTimeDisplay.FormatTime(new DateTimeOffset(dt, TimeZoneInfo.Local.GetUtcOffset(dt)));
        }
        return null;
    }

    private async Task LoadEventPosterAsync(Image target, CalendarEvent ev, DefaultArtwork artworkFallback)
    {
        var url = ev.PosterUrl;
        if (string.IsNullOrEmpty(url)) { await artworkFallback.ShowThumbhashAsync(); return; }
        var ct = _imageLoadCts?.Token ?? CancellationToken.None;

        try
        {
            var imageService = App.Services.GetRequiredService<ImageService>();
            var httpClient = App.Services.GetRequiredService<HttpClient>();

            var bytes = await PosterLoadThrottle.RunAsync(
                token => imageService.GetImageAsync(ev.ContentId, "poster", url, httpClient, token),
                ct);
            ct.ThrowIfCancellationRequested();
            if (bytes == null) { await artworkFallback.ShowThumbhashAsync(); return; }

            if (ev.Watched) bytes = await ArtworkEffects.TransformAsync(bytes, blur: false, ct);
            var bitmap = new BitmapImage
            {
                DecodePixelWidth = 220,
                DecodePixelType = DecodePixelType.Logical,
            };
            using var stream = new MemoryStream(bytes);
            await bitmap.SetSourceAsync(stream.AsRandomAccessStream());
            ct.ThrowIfCancellationRequested();

            target.Source = bitmap;
            target.Opacity = 1;
        }
        catch { if (!ct.IsCancellationRequested) await artworkFallback.ShowThumbhashAsync(); }
    }

    private void RenewImageLoadScope()
    {
        CancelImageLoads();
        _imageLoadCts = new CancellationTokenSource();
    }

    private void CancelImageLoads()
    {
        _imageLoadCts?.Cancel();
        _imageLoadCts?.Dispose();
        _imageLoadCts = null;
    }

    // ---------- Empty state ----------

    private void UpdateEmptyState()
    {
        var empty = !ViewModel.IsLoading && ViewModel.IsEmpty && ViewModel.ErrorMessage == null;
        EmptyState.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;

        if (empty)
        {
            EmptyStateText.Text = ViewModel.Filter switch
            {
                "following" => AppStrings.Get("web.calendar.emptyFollowing"),
                "everything" => AppStrings.Get("web.calendar.emptyEverything"),
                "trending" => AppStrings.Get("web.calendar.emptyTrending"),
                _ => AppStrings.Get("web.calendar.emptyFallback")
            };
            EmptyActionsPanel.Visibility = Visibility.Visible;
            EmptyFollowingButton.Visibility = ViewModel.Filter == "following" ? Visibility.Collapsed : Visibility.Visible;
            EmptyTrendingButton.Visibility = ViewModel.Filter == "trending" ? Visibility.Collapsed : Visibility.Visible;
            EmptyEverythingButton.Visibility = ViewModel.Filter is "everything" or "all" ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    private void BuildLoadingSkeleton()
    {
        CalendarLoadingSkeleton.Children.Clear();
        _skeletonPosters.Clear();
        _skeletonRows.Clear();

        for (var day = 0; day < 7; day++)
        {
            var group = new StackPanel { Spacing = 12 };
            var heading = new SkeletonText
            {
                Width = 170 + (day % 3) * 22,
                Height = 16,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(_gutter, 0, _gutter, 0),
                Tag = "edge",
            };
            _skeletonRows.Add(heading);
            group.Children.Add(heading);

            var cards = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 20,
                Margin = new Thickness(_gutter, 0, _gutter, 0),
                Tag = "edge",
            };
            _skeletonRows.Add(cards);
            for (var item = 0; item < 18; item++)
            {
                var poster = new Border
                {
                    Width = _eventCardWidth,
                    Height = _eventCardWidth * 1.5,
                    CornerRadius = new CornerRadius(16),
                    Background = (Brush)Application.Current.Resources["SurfaceRaisedBrush"],
                    Opacity = 0.62,
                };
                _skeletonPosters.Add(poster);
                cards.Children.Add(poster);
            }

            group.Children.Add(new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                HorizontalScrollMode = ScrollMode.Disabled,
                VerticalScrollMode = ScrollMode.Disabled,
                Content = cards,
            });
            CalendarLoadingSkeleton.Children.Add(group);
        }
    }

    private void Presentation_Changed(object? sender, EventArgs e)
        => DispatcherQueue.TryEnqueue(() => { ApplyCalendarLayout(ActualWidth); });

    private void Page_SizeChanged(object sender, SizeChangedEventArgs e) => ApplyCalendarLayout(e.NewSize.Width);

    private bool? _narrowWeekdayNames;

    private void ApplyCalendarLayout(double width)
    {
        if (width <= 0) return;
        var viewportWidth = WebUiViewport.Width(this, width);
        _gutter = viewportWidth < 640 ? 16 : viewportWidth < 1024 ? 24 : viewportWidth < 1280 ? 40 : 48;

        HeaderGrid.Margin = new Thickness(_gutter, viewportWidth < 640 ? 32 : viewportWidth < 1024 ? 40 : 56, _gutter, 24);
        CalendarTitle.FontSize = viewportWidth < 640 ? 24 : 30;
        CalendarTitle.LineHeight = viewportWidth < 640 ? 32 : 36;
        WeekNavigatorBorder.Margin = new Thickness(_gutter, 0, _gutter, 0);
        SelectedDayEmptyState.Margin = new Thickness(_gutter, 0, _gutter, 16);
        EmptyState.Margin = new Thickness(_gutter, 8, _gutter, 0);
        EmptyState.MinWidth = 0;
        EmptyState.HorizontalAlignment = HorizontalAlignment.Stretch;

        var stackHeader = width < 700;
        HeaderGrid.RowSpacing = stackHeader ? 12 : 0;
        Grid.SetRow(HeaderActions, stackHeader ? 1 : 0);
        Grid.SetColumn(HeaderActions, stackHeader ? 0 : 1);
        Grid.SetColumnSpan(HeaderActions, stackHeader ? 2 : 1);
        HeaderActions.HorizontalAlignment = stackHeader ? HorizontalAlignment.Left : HorizontalAlignment.Right;

        PresetPillGroup.Visibility = viewportWidth >= 1024 ? Visibility.Visible : Visibility.Collapsed;
        CompactPresetComboBox.Visibility = viewportWidth < 1024 ? Visibility.Visible : Visibility.Collapsed;
        WeekNavigatorBorder.Padding = viewportWidth < 640 ? new Thickness(8) : new Thickness(12);
        WeekStripPanel.ColumnSpacing = viewportWidth < 640 ? 4 : 6;

        var bucket = viewportWidth < 640 ? 0 : viewportWidth < 1024 ? 1 : 2;
        var previousCardWidth = _eventCardWidth;
        _eventCardWidth = _uiCustomization.CardPresentation.PosterSize switch
        {
            "compact" => bucket switch { 0 => 120, 1 => 140, _ => 160 },
            "large" => bucket switch { 0 => 170, 1 => 195, _ => 220 },
            _ => bucket switch { 0 => 140, 1 => 160, _ => 185 },
        };
        foreach (var poster in _skeletonPosters)
        {
            poster.Width = _eventCardWidth;
            poster.Height = _eventCardWidth * 1.5;
        }
        foreach (var element in _skeletonRows)
            element.Margin = new Thickness(_gutter, 0, _gutter, 0);

        var narrowNames = viewportWidth < 768;
        var namesChanged = _narrowWeekdayNames != narrowNames;
        _narrowWeekdayNames = narrowNames;
        if (_layoutBucket != bucket || previousCardWidth != _eventCardWidth || namesChanged)
        {
            var hadLayout = _layoutBucket >= 0;
            _layoutBucket = bucket;
            BuildWeekStrip();
            if (hadLayout && ViewModel.HasLoaded)
                BuildDayRows();
        }
    }
}
