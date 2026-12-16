using System.Collections.ObjectModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Navigation;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.ViewModels;

namespace SiloPlayer.Views;

public sealed partial class RecommendationsPage : Page
{
    public RecommendationsViewModel ViewModel { get; }
    private readonly SiloApiClient _client;
    private bool _eventsAttached;
    private bool _rowsBuildQueued;
    private bool _pageActive = true;

    public RecommendationsPage()
    {
        using var timing = LibraryPerformanceTrace.Measure("for-you-constructor");
        _client = App.Services.GetRequiredService<SiloApiClient>();
        ViewModel = App.Services.GetRequiredService<RecommendationsViewModel>();
        using (LibraryPerformanceTrace.Measure("for-you-xaml"))
            this.InitializeComponent();
        SiloPlayer.Services.AppLocalization.Register(this, ViewModel.RefreshLocalization);
        NavigationCacheMode = NavigationCacheMode.Required;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _pageActive = true;
        ViewModel.BeginVisit();
        if (!ViewModel.OwnsPresentedRows) HideRetiredContent();
        if (IsLoaded)
        {
            SlicedContent.ResumePendingBuilds();
            _ = ViewModel.LoadCommand.ExecuteAsync(null);
        }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _pageActive = false;
        ViewModel.Suspend();
        base.OnNavigatedFrom(e);
    }

    private void HideRetiredContent()
    {
        RowsPanel.Visibility = HeaderSubtitleText.Visibility = RefreshNotice.Visibility =
            TasteProfilePanel.Visibility = Visibility.Collapsed;
    }

    private void ClientContextInvalidated() => DispatcherQueue.TryEnqueue(RefreshForCurrentContext);

    internal void RefreshForCurrentContext()
    {
        if (!_pageActive || !IsLoaded || !ViewModel.RetireChangedOwner()) return;
        HideRetiredContent();
        _ = ViewModel.LoadCommand.ExecuteAsync(null);
    }

    private void Page_Unloaded(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) _client.ContextInvalidated -= ClientContextInvalidated;
    }

    private async void Page_Loaded(object sender, RoutedEventArgs e)
    {
        _client.ContextInvalidated -= ClientContextInvalidated;
        _client.ContextInvalidated += ClientContextInvalidated;
        if (!ViewModel.OwnsPresentedRows) HideRetiredContent();
        var timing = LibraryPerformanceTrace.Measure("for-you-loaded-start");
        if (!_eventsAttached)
        {
            _eventsAttached = true;
            ViewModel.Rows.CollectionChanged += (_, _) =>
            {
                // Rows are replaced as a batch while IsLoading is true. The
                // IsLoading transition below queues one rebuild after the batch
                // instead of reconstructing every carousel twice.
                if (ViewModel.Rows.Count == 0) RowsPanel.Visibility = Visibility.Collapsed;
                if (!ViewModel.IsLoading)
                    QueueRowsBuild();
            };
            ViewModel.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(ViewModel.TasteProfile))
                {
                    DispatcherQueue.TryEnqueue(BuildTasteProfile);
                }
                else if (args.PropertyName == nameof(ViewModel.RefreshError))
                {
                    if (_pageActive && IsLoaded) UpdatePageState();
                }
                else if (args.PropertyName is nameof(ViewModel.IsLoading) or nameof(ViewModel.ErrorMessage) or nameof(ViewModel.Rows))
                {
                    if (ViewModel.IsLoading)
                    {
                        DispatcherQueue.TryEnqueue(() =>
                        {
                            if (_pageActive && IsLoaded && ViewModel.IsLoading) UpdatePageState();
                        });
                    }
                    else
                    {
                        QueueRowsBuild();
                    }
                }
            };
        }

        var load = ViewModel.LoadCommand.ExecuteAsync(null);
        if (ViewModel.IsLoading) UpdatePageState();
        timing.Dispose();
        await load;
        using var completionTiming = LibraryPerformanceTrace.Measure("for-you-loaded-completion");
        BuildTasteProfile();
        QueueRowsBuild();
    }

    private void QueueRowsBuild()
    {
        if (_rowsBuildQueued || !_pageActive || ViewModel.IsLoading) return;
        _rowsBuildQueued = true;
        if (!DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            _rowsBuildQueued = false;
            if (!_pageActive || !IsLoaded || ViewModel.IsLoading) return;
            BuildRows();
            PublishRows();
        })) _rowsBuildQueued = false;
    }

    private void PublishRows()
    {
        if (!_pageActive || !IsLoaded || _rowsBuildQueued) return;
        UpdatePageState();
        if (RowsPanel.Visibility == Visibility.Visible) SlicedContent.ResumePendingBuilds();
    }

    private void BuildTasteProfile()
    {
        if (!_pageActive || !IsLoaded) return;
        var profile = ViewModel.TasteProfile;
        if (profile == null || !ViewModel.OwnsPresentedRows)
        {
            TasteProfilePanel.Visibility = Visibility.Collapsed;
            return;
        }

        // Web parity: only show the panel if at least one of top_genres or
        // favorite_directors is populated.
        var hasGenres = profile.TopGenres.Count > 0;
        var hasDirectors = profile.FavoriteDirectors.Count > 0;

        if (!hasGenres && !hasDirectors)
        {
            TasteProfilePanel.Visibility = Visibility.Collapsed;
            return;
        }

        TasteProfilePanel.Visibility = Visibility.Visible;

        // Top genres pills
        TopGenresList.Children.Clear();
        if (hasGenres)
        {
            TopGenresPanel.Visibility = Visibility.Visible;
            foreach (var genre in profile.TopGenres)
            {
                TopGenresList.Children.Add(CreateGenrePill(genre));
            }
        }
        else
        {
            TopGenresPanel.Visibility = Visibility.Collapsed;
        }

        // Favorite directors pills
        FavoriteDirectorsList.Children.Clear();
        if (hasDirectors)
        {
            FavoriteDirectorsPanel.Visibility = Visibility.Visible;
            foreach (var director in profile.FavoriteDirectors)
            {
                FavoriteDirectorsList.Children.Add(CreateDirectorPill(director));
            }
        }
        else
        {
            FavoriteDirectorsPanel.Visibility = Visibility.Collapsed;
        }
    }

    private Border CreateGenrePill(string text)
    {
        return new Border
        {
            Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AccentBackgroundBrush"],
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(10, 2, 10, 2),
            Child = new TextBlock
            {
                Text = text,
                FontSize = 12,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["PrimaryTextBrush"]
            }
        };
    }

    private Border CreateDirectorPill(string text)
    {
        return new Border
        {
            BorderBrush = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["BorderBrush"],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(10, 2, 10, 2),
            Child = new TextBlock
            {
                Text = text,
                FontSize = 12,
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["PrimaryTextBrush"]
            }
        };
    }

    private void BuildRows()
    {
        using var timing = LibraryPerformanceTrace.Measure("for-you-build-rows");
        foreach (var stale in RowsPanel.Children.OfType<SlicedContent>().Where(slot => slot.Tag is not RecommendationRowDisplay row || !ViewModel.Rows.Contains(row)).ToArray())
        {
            stale.Clear();
            RowsPanel.Children.Remove(stale);
        }

        if (ViewModel.Rows.Count == 0)
            return;

        var rowIndex = 0;
        foreach (var row in ViewModel.Rows)
        {
            var existing = RowsPanel.Children.OfType<SlicedContent>().FirstOrDefault(slot => ReferenceEquals(slot.Tag, row));
            if (existing != null)
            {
                if (existing.Children.FirstOrDefault() is SectionRow mounted)
                {
                    mounted.Section!.Title = row.Label;
                    mounted.Section.TitleKey = SiloPlayer.Core.Localization.SectionTitles.Normalize(row.TitleKey);
                    mounted.Section.TitleArgs = SiloPlayer.Core.Localization.SectionTitles.CopyArguments(row.TitleArgs);
                    mounted.Section.KeyedTitle = string.IsNullOrEmpty(row.TitleKey) ? null : row.Label;
                    mounted.RefreshPresentation();
                }
                else SizeRowSlot(existing);
                if (RowsPanel.Children.IndexOf(existing) != rowIndex) { RowsPanel.Children.Remove(existing); RowsPanel.Children.Insert(rowIndex, existing); }
                rowIndex++;
                continue;
            }

            var slot = new SlicedContent { Tag = row };
            SizeRowSlot(slot);
            slot.Prepare(() => new SectionRow { Tag = row }, () => IsCurrentRow(row), element =>
            {
                ConfigureRow((SectionRow)element, row);
                slot.MinHeight = 0;
            });
            RowsPanel.Children.Insert(rowIndex++, slot);
        }
    }

    private void SizeRowSlot(SlicedContent slot)
    {
        var presentation = App.Services.GetRequiredService<SiloPlayer.Services.UICustomizationService>();
        var width = SectionRow.PosterWidthForViewport(ActualWidth, presentation.CardPresentation.PosterSize);
        // SectionRow's minimum title, header gutter and bottom margin.
        slot.MinHeight = 28 + 20 + 40 + width * 1.5 + presentation.CardCaptionHeight;
    }

    private void ConfigureRow(SectionRow sectionRow, RecommendationRowDisplay row)
    {
        sectionRow.SlicePosterCards(() => IsCurrentRow(row), ActualWidth);
        if (!string.IsNullOrWhiteSpace(row.SectionKind))
        {
            sectionRow.UseTitleViewLink = true;
            sectionRow.OnViewAll = () =>
            {
                if (!IsCurrentRow(row)) return;
                var nav = App.Services.GetRequiredService<NavigationService>();
                nav.Navigate<RecommendationSectionPage>(
                    new RecommendationSectionNavigationArgs(row.SectionKind, row.SectionKey, row.Label, row.TitleKey, SiloPlayer.Core.Localization.SectionTitles.CopyArguments(row.TitleArgs)));
            };
        }
        sectionRow.Section = new HomeSectionWithItems
        {
            Title = row.Label,
            TitleKey = SiloPlayer.Core.Localization.SectionTitles.Normalize(row.TitleKey),
            TitleArgs = SiloPlayer.Core.Localization.SectionTitles.CopyArguments(row.TitleArgs),
            KeyedTitle = string.IsNullOrEmpty(row.TitleKey) ? null : row.Label,
            SectionType = row.Type,
            Items = row.Items
        };
    }

    private bool IsCurrentRow(RecommendationRowDisplay row) => _pageActive && IsLoaded && ViewModel.OwnsPresentedRows && ViewModel.Rows.Contains(row);

    private void UpdatePageState()
    {
        var loaded = !ViewModel.IsLoading;
        var hasError = loaded && !string.IsNullOrWhiteSpace(ViewModel.ErrorMessage);
        var hasContent = loaded && !hasError && ViewModel.OwnsPresentedRows && ViewModel.Rows.Any(row => row.Items.Count > 0);

        LoadingState.Visibility = loaded ? Visibility.Collapsed : Visibility.Visible;
        SiloPlayer.Controls.MediaItemCardActions.BindText(HeaderSubtitleText, "Text", element => element.Text = ViewModel.Rows.Count == 0 ? ""
            : SiloPlayer.Core.Localization.AppStrings.Get(ViewModel.Rows.Any(row => row.Type is "cluster" or "similar_users_liked") ? "web.recommendations.subtitlePersonal" : "web.recommendations.subtitleDefault"));
        HeaderSubtitleText.Visibility = hasContent ? Visibility.Visible : Visibility.Collapsed;

        RefreshNotice.Visibility = hasContent && !string.IsNullOrEmpty(ViewModel.RefreshError)
            ? Visibility.Visible : Visibility.Collapsed;
        AdminSettingsUi.UpdateLiveText(RefreshMessage, ViewModel.RefreshError ?? "");
        ErrorState.Visibility = hasError ? Visibility.Visible : Visibility.Collapsed;
        RowsPanel.Visibility = hasContent ? Visibility.Visible : Visibility.Collapsed;
        EmptyState.Visibility = loaded && !hasError && !hasContent
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void HeaderGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var width = e.NewSize.Width;
        var pageWidth = ActualWidth > 0 ? ActualWidth : width;
        var gutter = pageWidth < 640 ? 16d
            : pageWidth < 1024 ? 24d
            : pageWidth < 1280 ? 40d
            : 48d;

        HeaderGrid.Margin = new Thickness(gutter, 24, gutter, 16);
        LoadingState.Padding = new Thickness(gutter, 2, gutter, 24);
        HeaderTitleText.FontSize = pageWidth < 640 ? 24 : 30;

        var stackHeader = pageWidth < 640;
        RefreshNotice.Margin = new Thickness(gutter, 0, gutter, 16);
        RefreshLayout.RowSpacing = stackHeader ? 12 : 0;
        Grid.SetRow(RefreshRetry, stackHeader ? 1 : 0);
        Grid.SetColumn(RefreshRetry, stackHeader ? 0 : 1);
        Grid.SetRow(TasteProfileLoadingPanel, stackHeader ? 1 : 0);
        Grid.SetColumn(TasteProfileLoadingPanel, stackHeader ? 0 : 1);
        Grid.SetRow(TasteProfilePanel, stackHeader ? 1 : 0);
        Grid.SetColumn(TasteProfilePanel, stackHeader ? 0 : 1);

        var profileMargin = stackHeader ? new Thickness(0, 24, 0, 0) : new Thickness(24, 0, 0, 0);
        TasteProfileLoadingPanel.Margin = profileMargin;
        TasteProfilePanel.Margin = profileMargin;
        TasteProfileLoadingPanel.HorizontalAlignment = stackHeader
            ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
        TasteProfilePanel.HorizontalAlignment = stackHeader
            ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
        TasteProfilePanel.MaxWidth = stackHeader ? Math.Max(260, pageWidth - gutter * 2) : 360;
        foreach (var slot in RowsPanel.Children.OfType<SlicedContent>().Where(slot => slot.Children.Count == 0))
            SizeRowSlot(slot);
    }
}
