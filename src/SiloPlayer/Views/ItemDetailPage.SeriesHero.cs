using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;

namespace SiloPlayer.Views;

public sealed partial class ItemDetailPage
{
    private (string Id, string Url)? _renderedSeriesBackdrop;
    private TextBlock? _episodeSeriesName;
    private Image? _episodeSeriesLogoImage;
    private string? _seriesPlayLabelId;
    private string? _seriesPlayLabelCode;
    private string? _seriesPlayLabelMode;
    private CancellationTokenSource? _seriesPlayLabelRead;
    private StackPanel? _seriesCastSection;
    private StackPanel? _seriesCastCards;
    private Brush? _originalSeriesScrim;
    private long _seriesBackdropRevision;
    private Button? _seriesBackToSeries;

    // The hero heading is chosen again on every resize: the profile's text size stays on top of it.
    private void SizeHeroTitle(double size, double lineHeight)
        => SizeHeroText(TitleText, size, lineHeight);

    private static void SizeHeroText(TextBlock text, double size, double lineHeight = 0)
    {
        if (App.Services.GetService<AccessibilityService>() is { } accessibility)
        {
            accessibility.SetLayoutTextSize(text, size, lineHeight);
            return;
        }
        text.FontSize = size;
        text.LineHeight = lineHeight;
    }

    private void SizeSeriesHero(double width)
    {
        if (width <= 0) return;
        var narrow = width < 1024;
        var episode = ViewModel.Item?.Type == "episode";
        DetailContentPanel.Padding = _isEmbeddedSeason ? new Thickness(0, 16, 0, 0)
            : new Thickness(narrow ? 16 : 40, 16, narrow ? 16 : 40, 48);
        DetailBackdropTint.Opacity = _isEmbeddedSeason ? 0 : .25;
        BackdropImage.EnableKenBurns = false;
        BackdropContainer.Height = double.NaN;
        BackdropContainer.MaxHeight = double.PositiveInfinity;
        BackdropContainer.MinHeight = _isEmbeddedSeason || narrow ? 0 : Math.Clamp(ActualHeight * .58, 384, 704);
        BackdropImage.Height = narrow ? Math.Clamp(width * .72, 240, 512) : double.NaN;
        BackdropImage.VerticalAlignment = narrow ? VerticalAlignment.Top : VerticalAlignment.Stretch;
        BackdropImage.Margin = narrow ? new Thickness(0) : new Thickness(width * .12, 0, 0, 0);
        if (!_isEmbeddedSeason)
        {
            DetailBottomGradient.Height = BackdropImage.Height;
            DetailBottomGradient.VerticalAlignment = BackdropImage.VerticalAlignment;
            _originalSeriesScrim ??= DetailLeftGradient.Background;
            var pageColor = (SeriesBrush("AppBackgroundBrush") as SolidColorBrush)?.Color ?? Microsoft.UI.Colors.Black;
            DetailLeftGradient.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
            var scrim = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(1, 0) };
            scrim.GradientStops.Add(new GradientStop { Color = pageColor, Offset = .12 });
            scrim.GradientStops.Add(new GradientStop
            {
                Color = Microsoft.UI.ColorHelper.FromArgb(168, pageColor.R, pageColor.G, pageColor.B), Offset = .36,
            });
            scrim.GradientStops.Add(new GradientStop
            {
                Color = Microsoft.UI.ColorHelper.FromArgb(0, pageColor.R, pageColor.G, pageColor.B), Offset = .73,
            });
            DetailLeftGradient.Background = scrim;
        }
        HeroContentGrid.VerticalAlignment = VerticalAlignment.Bottom;
        HeroContentGrid.Margin = _isEmbeddedSeason ? new Thickness(0) : narrow
            ? new Thickness(16, Math.Clamp(width * .32, 96, 256), 16, 12)
            : new Thickness(40, 64, 40, 20);
        HeroInfoPanel.MaxWidth = _isEmbeddedSeason ? 704 : narrow ? width - 32 : Math.Min(704, width * .56);
        // The window chooses this size again on every resize; the profile's text size stays on top of it.
        var titleSize = _isEmbeddedSeason ? 18 : episode ? (narrow ? 24 : 36)
            : narrow ? Math.Clamp(width * .06, 20, 30) : 56;
        SizeHeroTitle(titleSize, titleSize * 1.15);
        TitleText.MaxLines = 2;
        HeroLogoImage.Height = HeroLogoImage.MaxHeight = TitleArtPending.Height = narrow ? 56 : 80;
        HeroLogoImage.MaxWidth = TitleArtPending.MaxWidth = narrow ? Math.Min(width * .78, 320) : 480;
        HeroMetadataRow.MinHeight = !narrow && ViewModel.Item is { Type: "series", SeasonCount: > 0 } ? 24 : 0;
        if (_episodeSeriesLogoImage != null) _episodeSeriesLogoImage.Height = narrow ? 36 : 56;
        if (_seriesBackToSeries != null)
        {
            _seriesBackToSeries.Margin = new Thickness(48, BackButton.Margin.Top, 16, 0);
            _seriesBackToSeries.Visibility = episode ? Visibility.Visible : Visibility.Collapsed;
        }
        if (_seriesScreen != null)
        {
            HeroPosterContainer.Visibility = Visibility.Collapsed;
            Grid.SetRow(HeroInfoPanel, 0);
            Grid.SetColumn(HeroInfoPanel, 0);
            Grid.SetColumnSpan(HeroInfoPanel, 2);
            HeroContentGrid.ColumnSpacing = 0;
            WatchedIcon.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
            HeroActionsRow.HorizontalSpacing = narrow ? 6 : 12;
            SplitPlayButton.MinWidth = width < 380 ? Math.Max(0, width - 32) : 0;
        }
        else
        {
            var stacked = width < 360;
            Grid.SetRow(HeroInfoPanel, stacked ? 1 : 0);
            Grid.SetColumn(HeroInfoPanel, stacked ? 0 : 1);
            Grid.SetColumnSpan(HeroInfoPanel, stacked ? 2 : 1);
            HeroPosterContainer.Width = 96;
            HeroPosterContainer.Height = 144;
            HeroPosterContainer.VerticalAlignment = VerticalAlignment.Top;
            HeroContentGrid.ColumnSpacing = 16;
            HeroContentGrid.RowSpacing = 16;
            HeroInfoPanel.VerticalAlignment = VerticalAlignment.Top;
        }
        UpdateSeriesNavigationSize(width);
    }

    private void RenderSeriesEpisodeHero(MediaItemDetail item)
    {
        if (_seriesScreen is not { } screen || item.Type != "episode") return;
        BreadcrumbPanel.Children.Clear();
        BreadcrumbPanel.Orientation = Orientation.Vertical;
        BreadcrumbPanel.Spacing = 8;
        BreadcrumbPanel.Visibility = Visibility.Visible;
        var name = screen.Series?.Title ?? item.SeriesTitle ?? "";
        if (_seriesBackToSeries == null)
        {
            _seriesBackToSeries = SeriesButton("web.detail.seasons.backToSeries", () =>
            {
                if (_seriesScreen is { } current) _ = SwitchSeriesDetailAsync(current.Id, current.Library);
            }, text: false);
            _seriesBackToSeries.HorizontalAlignment = HorizontalAlignment.Left;
            _seriesBackToSeries.VerticalAlignment = VerticalAlignment.Top;
            BackdropContainer.Children.Add(_seriesBackToSeries);
        }
        _seriesBackToSeries.Visibility = Visibility.Visible;
        MediaItemCardActions.BindText(_seriesBackToSeries, "Content", element => element.Content = AppStrings.Get("web.detail.seasons.backToSeries",
            new Dictionary<string, object?> { ["title"] = name }));
        _episodeSeriesName = new TextBlock
        {
            Text = name, FontSize = 16, VerticalAlignment = VerticalAlignment.Center,
            Foreground = SeriesBrush("SecondaryTextBrush"), TextTrimming = TextTrimming.CharacterEllipsis,
        };
        _episodeSeriesLogoImage = new Image
        {
            Height = ActualWidth < 1024 ? 36 : 56, MaxWidth = 260, Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Left, Visibility = Visibility.Collapsed,
        };
        BreadcrumbPanel.Children.Add(_episodeSeriesLogoImage);
        BreadcrumbPanel.Children.Add(_episodeSeriesName);
        UpdateSeriesEpisodeTitle(item);
        TitleText.Visibility = Visibility.Visible;
        if (_imageCts is { } image)
        {
            if (screen.Series?.LogoUrl is { Length: > 0 } logo)
                _ = LoadEpisodeSeriesLogoAsync(item, screen, logo, _episodeSeriesLogoImage, _episodeSeriesName, image.Token);
            LoadSeriesHeroBackdrop(item, image.Token);
        }
    }

    private void UpdateSeriesEpisodeTitle(MediaItemDetail item)
    {
        if (_seriesScreen is not { } screen || item.Type != "episode") return;
        var date = DateTimeDisplay.EpisodeAirDate(item.EpisodeLabels ?? screen.Series?.EpisodeLabels, item.AirDate);
        if (date != null)
        {
            TitleText.Text = EpisodeLabels.OwnTitle(item.EpisodeNumber, item.Title) ?? date;
            return;
        }
        var code = _episodeRangeRow is { } row && row.ContentId == item.ContentId ? EpisodeRange.Code(row)
            : item.SeasonNumber is int season && item.EpisodeNumber is int episode ? EpisodeLabels.Code(season, episode) : null;
        var own = EpisodeLabels.OwnTitle(item.EpisodeNumber, item.Title);
        TitleText.Text = string.IsNullOrEmpty(code) || own is null ? code ?? EpisodeLabels.Name(item.EpisodeNumber, item.Title)
            : $"\u200E{code}\u200E {AppStrings.Get("web.detail.separator.dot")} {own}";
    }

    private void RenderSeriesSections(MediaItemDetail series)
    {
        MoveSeriesSectionBefore(CastSection, ExtrasSection);
        MoveSeriesSectionBefore(CrewSection, ExtrasSection);
        BuildTrailers(series.Videos ?? []);
        BuildExtras(series.Extras ?? []);
        if (_seriesCastSection == null)
        {
            _seriesCastCards = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16 };
            var rail = new ScrollViewer
            {
                Content = _seriesCastCards, HorizontalScrollMode = ScrollMode.Enabled,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
                VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            };
            var heading = new TextBlock { FontSize = 20, FontWeight = Microsoft.UI.Text.FontWeights.Bold };
            Localized.SetText(heading, "web.detail.sections.castAndCrew");
            _seriesCastSection = new StackPanel { Spacing = 12, Children = { heading, rail } };
            var afterTrailers = DetailContentPanel.Children.IndexOf(TrailersSection) + 1;
            DetailContentPanel.Children.Insert(afterTrailers, _seriesCastSection);
        }
        var groups = CastCrewPresentation.BuildGroups("series", series.Crew ?? [], series.Cast ?? []);
        _seriesCastSection.Visibility = BuildCastCards(groups, _seriesCastCards!) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RestoreSeriesSections()
    {
        if (_seriesCastSection == null) return;
        _seriesCastSection.Visibility = Visibility.Collapsed;
        MoveSeriesSectionBefore(ExtrasSection, CastSection);
        MoveSeriesSectionBefore(TrailersSection, CastSection);
    }

    private void MoveSeriesSectionBefore(FrameworkElement section, FrameworkElement anchor)
    {
        var children = DetailContentPanel.Children;
        var from = children.IndexOf(section);
        var to = children.IndexOf(anchor);
        if (from < 0 || to < 0 || from + 1 == to) return;
        children.RemoveAt(from);
        children.Insert(from < to ? to - 1 : to, section);
    }

    private async Task LoadEpisodeSeriesLogoAsync(MediaItemDetail item, SeriesScreen screen, string url,
        Image image, TextBlock name, CancellationToken token)
    {
        var revision = _titleArtRevision;
        await ReadDetailCompanionAsync(item, token, async current =>
        {
            var show = await ReadTitleArtPreferenceAsync(screen, token);
            if (!current() || revision != _titleArtRevision) return false;
            if (!show) return true;
            var bitmap = await ReadSeriesArtAsync(screen.Id, "logo", url, 400, token);
            if (!current() || revision != _titleArtRevision || !ReferenceEquals(image, _episodeSeriesLogoImage) || bitmap == null) return false;
            image.Source = bitmap;
            image.Visibility = Visibility.Visible;
            name.Visibility = Visibility.Collapsed;
            return true;
        });
    }

    private async Task<bool> ReadTitleArtPreferenceAsync(SeriesScreen? screen, CancellationToken token)
    {
        if (screen?.TitleArtEnabled is { } cached) return cached;
        var revision = _titleArtRevision;
        var preference = await App.Services.GetRequiredService<SettingsApi>().GetEffectiveSettingsAsync(["ui.title_art"], token);
        var value = preference.Settings.FirstOrDefault(setting => setting.Key == "ui.title_art")?.EffectiveValue;
        var show = !bool.TryParse(value, out var choice) || choice;
        if (screen != null && ReferenceEquals(screen, _seriesScreen) && revision == _titleArtRevision
            && !token.IsCancellationRequested) screen.TitleArtEnabled = show;
        return show;
    }

    private void LoadSeriesHeroBackdrop(MediaItemDetail item, CancellationToken token)
    {
        if (_seriesScreen is not { } screen) return;
        var revision = ++_seriesBackdropRevision;
        var art = item;
        if (item.Type == "episode")
        {
            var user = item.UserData;
            var hidden = EpisodeSpoilerPolicy.HideImage("episode", item.BackdropIsEpisodeStill, user?.Played,
                user?.IsInProgress, user?.PositionSeconds,
                _episodeSpoilerPreferences?.IsLoadedForCurrentContext != true || _episodeSpoilerPreferences.HideImages);
            if (hidden || string.IsNullOrWhiteSpace(item.BackdropUrl))
            {
                // A protected still (including its thumbhash) cannot wait for the parent read.
                if (hidden && _renderedSeriesBackdrop?.Id != screen.Id)
                {
                    _renderedSeriesBackdrop = null;
                    BackdropImage.ClearValue(SiloPlayer.Controls.BackdropImage.SourceProperty);
                }
                if (screen.Series == null) return;
                art = screen.Series;
            }
        }
        var url = art.BackdropUrl;
        var key = (art.ContentId, url);
        if (_renderedSeriesBackdrop == key && BackdropImage.Source != null) return;
        TryApplyBackdropThumbhash(art, paint: BackdropImage.Source == null);
        if (string.IsNullOrWhiteSpace(url)) return;
        _ = ReadDetailCompanionAsync(item, token, async current =>
        {
            var selected = art;
            var bitmap = await ReadSeriesArtAsync(art.ContentId, "backdrop", url, SeriesBackdropDecodeWidth, token);
            if (!current() || _seriesBackdropRevision != revision) return false;
            if (bitmap == null && !ReferenceEquals(art, screen.Series) && screen.Series is { BackdropUrl: { Length: > 0 } } parent)
            {
                bitmap = await ReadSeriesArtAsync(parent.ContentId, "backdrop", parent.BackdropUrl, SeriesBackdropDecodeWidth, token);
                selected = parent;
            }
            if (!current() || _seriesBackdropRevision != revision || bitmap == null) return false;
            if (!ReferenceEquals(selected, art)) TryApplyBackdropThumbhash(selected, paint: false);
            BackdropImage.Source = bitmap;
            _renderedSeriesBackdrop = (selected.ContentId, selected.BackdropUrl!);
            return true;
        });
    }

    // A window wider than 1920 reads a wider backdrop, so it is not decoded back down to 1920.
    private static int SeriesBackdropDecodeWidth => (int)Math.Ceiling(Math.Max(1920,
        App.Services.GetRequiredService<SiloApiClient>().Artwork.Drawn(ArtworkSurface.Detail)?.Backdrop ?? 0));

    private static async Task<BitmapImage?> ReadSeriesArtAsync(string contentId, string kind, string url, int width, CancellationToken token)
    {
        var bytes = await App.Services.GetRequiredService<ImageService>().GetImageAsync(contentId, kind, url,
            App.Services.GetRequiredService<HttpClient>(), token);
        if (token.IsCancellationRequested || bytes is not { Length: > 0 }) return null;
        var bitmap = new BitmapImage { DecodePixelWidth = width, DecodePixelType = DecodePixelType.Logical };
        using var stream = new MemoryStream(bytes);
        await bitmap.SetSourceAsync(stream.AsRandomAccessStream());
        return token.IsCancellationRequested ? null : bitmap;
    }

    private string? SeriesEpisodeCode(Episode episode, string? contentId = null)
    {
        var part = episode.SpannedEpisodes?.FirstOrDefault(value => value.ContentId == contentId);
        var labels = _seriesScreen?.Series?.EpisodeLabels ?? ViewModel.Item?.EpisodeLabels;
        return (part == null ? DateTimeDisplay.EpisodeAirDate(labels, episode.AirDate) : null)
            ?? EpisodeLabels.Code(episode.SeasonNumber, part?.EpisodeNumber ?? episode.EpisodeNumber);
    }

    private void UpdateSeriesPlayTargetLabel()
    {
        if (_seriesScreen is not { } screen || ViewModel.Item is not { Type: "series" } item
            || string.IsNullOrWhiteSpace(_playableContentId) || _navigationCts is not { } visit) return;
        var targetId = _playableContentId;
        var labels = item.EpisodeLabels;
        var row = screen.Rail.EpisodeById(targetId);
        var targetSeason = row == null ? null : screen.Seasons.FirstOrDefault(season => season.SeasonNumber == row.SeasonNumber);
        var mode = item.UserData?.InProgressCount > 0 || !item.HasAuthoritativePlayTarget && row?.UserData?.IsInProgress == true ? "resume"
            : (item.UserData is { WatchedCount: > 0, Played: false }
                || !item.HasAuthoritativePlayTarget && targetSeason?.UserData is { WatchedCount: > 0, Played: false })
                ? "playNext" : "play";
        void Display(string code) => MediaItemCardActions.BindText(PlayButtonText, "Text",
            element => element.Text = $"{AppStrings.Get($"web.detail.actions.{mode}")} \u200E{code}\u200E");
        if (row != null && (!EpisodeLabels.UsesAirDate(labels) || row.ContentId == targetId && row.AirDate != null))
        {
            if (SeriesEpisodeCode(row, targetId) is { } code)
            {
                _seriesPlayLabelId = targetId;
                _seriesPlayLabelCode = code;
                _seriesPlayLabelMode = mode;
                Display(code);
            }
            return;
        }
        if (_seriesPlayLabelId == targetId && _seriesPlayLabelCode != null)
        {
            if (!item.HasAuthoritativePlayTarget && mode == "play") mode = _seriesPlayLabelMode ?? mode;
            Display(_seriesPlayLabelCode);
            return;
        }
        if (!screen.Loaded && !screen.Failed) return;
        if (_seriesPlayLabelId == targetId && _seriesPlayLabelRead is { IsCancellationRequested: false }) return;
        _seriesPlayLabelRead?.Cancel();
        _seriesPlayLabelRead?.Dispose();
        _seriesPlayLabelId = targetId;
        _seriesPlayLabelCode = null;
        _seriesPlayLabelRead = CancellationTokenSource.CreateLinkedTokenSource(visit.Token);
        _ = ReadLabelAsync(_seriesPlayLabelRead.Token);

        async Task ReadLabelAsync(CancellationToken token)
        {
            try
            {
                var api = App.Services.GetRequiredService<CatalogApi>();
                var context = api.CaptureContext();
                var target = await api.GetItemDetailAsync(targetId, screen.Library, token);
                if (token.IsCancellationRequested || !api.IsCurrentContext(context) || !ReferenceEquals(_seriesScreen, screen)
                    || !ReferenceEquals(ViewModel.Item, item) || targetId != _playableContentId
                    || target is not { SeasonNumber: int season, EpisodeNumber: int episode }) return;
                _seriesPlayLabelCode = DateTimeDisplay.EpisodeAirDate(labels, target.AirDate) ?? EpisodeLabels.Code(season, episode);
                _seriesPlayLabelMode = mode;
                Display(_seriesPlayLabelCode);
            }
            catch (Exception ex) when (ex is ApiException or HttpRequestException or OperationCanceledException) { }
        }
    }

    private void ToggleSeasonPanel()
    {
        if (_seriesScreen is not { Selected: { } selected } screen) return;
        screen.ShowSeason = !screen.ShowSeason;
        RenderSeriesNavigation();
        if (screen.ShowSeason) _ = LoadEmbeddedSeasonAsync(screen, selected);
        else RetireEmbeddedSeason();
    }

    // The season panel plays what its series screen knows to be playable, which can still change after it opened
    // (WebUI SeasonDetails). Null leaves the choice to the season itself.
    private Func<SeasonPlaybackTargets?>? _embeddedPlaybackSource;
    private SeasonPlaybackTargets? _shownEmbeddedPlayback;
    private Action? _embeddedPlaybackChanged;
    private SeasonPlaybackTargets? EmbeddedPlayback => _embeddedPlaybackSource?.Invoke();

    private void RefreshEmbeddedPlayback()
    {
        var playback = EmbeddedPlayback;
        if (playback == _shownEmbeddedPlayback) return;
        _shownEmbeddedPlayback = playback;
        ApplySeasonAction();
        BuildMoreFlyout();
        _embeddedPlaybackChanged?.Invoke();
    }

    private async Task LoadEmbeddedSeasonAsync(SeriesScreen screen, Season season)
    {
        if (_seriesSeasonPanel == null || _navigationCts == null || !screen.ShowSeason) return;
        if (_embeddedSeasonPage?._currentContentId == season.ContentId) return;
        RetireEmbeddedSeason();
        var panel = new ItemDetailPage
        {
            _isEmbeddedSeason = true,
            _embeddedPlaybackSource = () => ReferenceEquals(screen, _seriesScreen) && screen.Loaded
                && screen.Selected?.ContentId == season.ContentId
                ? EpisodePlaybackInventory.Targets(screen.Episodes, screen.PlaybackEpisodes,
                    pending: screen.PlaybackEpisodes == null && NeedsSeriesPlayback(screen))
                : null,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
        };
        _embeddedSeasonPage = panel;
        panel.BackButton.Visibility = Visibility.Collapsed;
        panel.BackdropImage.Visibility = Visibility.Collapsed;
        panel.DetailBackdropTint.Visibility = Visibility.Collapsed;
        panel.DetailBottomGradient.Visibility = Visibility.Collapsed;
        panel.DetailLeftGradient.Visibility = Visibility.Collapsed;
        panel.DetailVignette.Visibility = Visibility.Collapsed;
        panel.DetailHeroDivider.Visibility = Visibility.Collapsed;
        panel.AmbientGlowBorder.Visibility = Visibility.Collapsed;
        panel.DetailSkeletonHero.MinHeight = 120;
        panel.DetailSkeletonPoster.Visibility = Visibility.Collapsed;
        panel.DetailSkeletonSections.Visibility = Visibility.Collapsed;
        panel.ContentScroll.VerticalScrollMode = ScrollMode.Disabled;
        panel.ContentScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        _seriesSeasonPanel.Child = panel;
        await panel.LoadDetailRouteAsync(season.ContentId, screen.Library,
            preparedSeasonEpisodes: screen.Loaded ? screen.Episodes : null);
        if (!ReferenceEquals(_embeddedSeasonPage, panel) || !screen.ShowSeason || screen.Selected?.ContentId != season.ContentId) return;
        if (panel.ViewModel.Item is not { Type: "season" })
        {
            RetireEmbeddedSeason();
            var failed = new StackPanel { Spacing = 8 };
            failed.Children.Add(new TextBlock { Text = AppStrings.Get("web.detail.page.itemLoadFailed") });
            failed.Children.Add(SeriesButton("common.retry", () => _ = LoadEmbeddedSeasonAsync(screen, season)));
            _seriesSeasonPanel.Child = failed;
            return;
        }
        panel.TitleText.Text = SeriesSeasonTitle(season);
        panel.TitleText.Visibility = Visibility.Visible;
        panel.HeroPosterContainer.Visibility = Visibility.Visible;
        panel.HeroPosterFallback.Text = SeriesSeasonTitle(season);
        panel.HeroPosterFallback.Margin = new Thickness(4);
        if (panel.HeroPosterContainer.Child is Grid poster)
        {
            var overlays = App.Services.GetRequiredService<CardOverlayService>();
            panel.AddSeasonAvailabilityBadge(poster, season, 96, progressVisible: false, overlays);
        }
        panel.TaglineText.Visibility = Visibility.Collapsed;
        panel.SeasonCountBadge.Visibility = Visibility.Collapsed;
        panel.HeroLogoImage.Visibility = panel.TitleArtPending.Visibility = Visibility.Collapsed;
        panel.MediaLocationsSection.Visibility = Visibility.Collapsed;
        panel.DetailContentPanel.Spacing = 20;
        panel.SizeSeriesHero(_seriesSeasonPanel.ActualWidth);
    }

    private void RetireEmbeddedSeason()
    {
        if (_embeddedSeasonPage is { } page)
        {
            _embeddedSeasonPage = null;
            page.DetachDetailVisit();
        }
        if (_seriesSeasonPanel != null) _seriesSeasonPanel.Child = null;
    }
}
