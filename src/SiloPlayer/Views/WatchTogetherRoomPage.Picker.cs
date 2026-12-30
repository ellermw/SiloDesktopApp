using Microsoft.Extensions.DependencyInjection;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Automation;
using Windows.UI;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer.Controls;
using SiloPlayer.Helpers;
using System.Runtime.InteropServices.WindowsRuntime;

namespace SiloPlayer.Views;

public sealed partial class WatchTogetherRoomPage
{
    private sealed class PickerEpisodeItem : MediaItem
    {
        public long? EpisodeNumberEnd { get; init; }
        public int EpisodeCount { get; init; }
    }

    private static long? PickerEpisodeRangeEnd(MediaItem? item) => (item as PickerEpisodeItem)?.EpisodeNumberEnd;

    private static object PickerEpisodeNumber(MediaItem? item) => PickerEpisodeRangeEnd(item) is { } end
        ? EpisodeRange.Number(item?.EpisodeNumber ?? 0, end)
        : item?.EpisodeNumber ?? 0;

    private EpisodeSpoilerPreferences? _pickerSpoilers;
    private int _pickerSpoilerRenderRevision;
    private readonly Dictionary<string, TextBlock> _pickerOverviews = [];
    private void ObservePickerSpoilers()
    {
        _pickerSpoilers = App.Services.GetService<EpisodeSpoilerPreferences>();
        if (_pickerSpoilers != null) { _pickerSpoilers.Changed -= PickerSpoilersChanged; _pickerSpoilers.Changed += PickerSpoilersChanged; _ = _pickerSpoilers.EnsureLoadedAsync(); }
    }
    private void PickerSpoilersChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(() =>
    {
        if (!IsLoaded) return;
        ++_pickerSpoilerRenderRevision;
        if (CandidateSpotlight.Visibility == Visibility.Visible && CandidatePlayBtn.Tag is MediaItem { Type: "episode" } candidate)
            ApplyCandidatePresentation(candidate);
        foreach (var text in _pickerOverviews.Values.ToList()) ApplyPickerOverview(text);
        foreach (var border in _pickerStills.Values.ToList())
            if (border.Child is Image image && image.Tag is MediaItem item) { image.Source = null; _ = LoadPickerEpisodeStillAsync(image, item); }
    });
    private async Task LoadCandidatePresentationAsync(MediaItem item, long revision)
    {
        if (item.Type == "episode" && (_pickerSpoilers ??= App.Services.GetService<EpisodeSpoilerPreferences>()) is { } preferences)
        {
            CandidateOverview.Text = "";
            CandidatePoster.Source = CandidateBackdrop.Source = null;
            var client = App.Services.GetRequiredService<SiloApiClient>();
            var context = client.CaptureContext();
            await preferences.EnsureLoadedAsync();
            if (revision != _candidateDetailRevision || !client.IsCurrentContext(context) ||
                !ReferenceEquals(CandidatePlayBtn.Tag, item) || CandidateSpotlight.Visibility != Visibility.Visible) return;
        }
        ApplyCandidatePresentation(item);
    }

    private void ApplyCandidatePresentation(MediaItem item)
    {
        var played = item.UserState?.Played;
        var inProgress = item.UserState?.IsInProgress;
        var protect = item.Type == "episode" && EpisodeSpoilerPolicy.IsUnwatched(played, inProgress, item.PositionSeconds);
        CandidateOverview.Text = protect && _pickerSpoilers?.ShouldHideOverviews == true ? "" : item.Overview ?? "";
        bool Hide(bool? still) => EpisodeSpoilerPolicy.HideImage(item.Type, still, played, inProgress, item.PositionSeconds,
            _pickerSpoilers is { HideImages: true } or { IsLoadedForCurrentContext: false });
        if (Hide(item.PosterIsEpisodeStill)) CandidatePoster.Source = null;
        else SetImageSource(CandidatePoster, item.PosterUrl);
        if (Hide(item.BackdropIsEpisodeStill)) CandidateBackdrop.Source = null;
        else SetImageSource(CandidateBackdrop, item.BackdropUrl);
    }

    private void ApplyPickerOverview(TextBlock text)
    {
        if (text.Tag is not MediaItem item) return;
        text.Visibility = _pickerSpoilers?.HideOverviews == true && EpisodeSpoilerPolicy.IsUnwatched(item.UserState?.Played, item.UserState?.IsInProgress, item.PositionSeconds)
            ? Visibility.Collapsed : Visibility.Visible;
    }
    private async void EpisodeOverview_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not TextBlock { Tag: MediaItem item } text) return;
        _pickerOverviews[item.ContentId] = text;
        _pickerSpoilers ??= App.Services.GetService<EpisodeSpoilerPreferences>();
        try { if (_pickerSpoilers != null) await _pickerSpoilers.EnsureLoadedAsync(_browseCts?.Token ?? default); if (text.IsLoaded) ApplyPickerOverview(text); }
        catch (OperationCanceledException) { }
    }
    private async void EpisodeStillImage_Loaded(object sender, RoutedEventArgs e)
    { if (sender is Image { Tag: MediaItem item } image) await LoadPickerEpisodeStillAsync(image, item); }
    private async Task LoadPickerEpisodeStillAsync(Image image, MediaItem item)
    {
        var revision = _browseRevision;
        var spoilerRevision = _pickerSpoilerRenderRevision;
        var api = App.Services.GetRequiredService<SiloApiClient>();
        var context = api.CaptureContext();
        var ct = _browseCts?.Token ?? default;
        try
        {
            _pickerSpoilers ??= App.Services.GetService<EpisodeSpoilerPreferences>();
            if (_pickerSpoilers != null) await _pickerSpoilers.EnsureLoadedAsync(ct);
            if (string.IsNullOrWhiteSpace(item.PosterUrl)) return;
            var bytes = await App.Services.GetRequiredService<ImageService>().GetImageAsync(item.ContentId, "still", item.PosterUrl, App.Services.GetRequiredService<HttpClient>(), ct);
            if (bytes == null) return;
            if (EpisodeSpoilerPolicy.HideImage(item.Type, item.PosterIsEpisodeStill, item.UserState?.Played, item.UserState?.IsInProgress, item.PositionSeconds, _pickerSpoilers?.HideImages == true))
                bytes = await ArtworkEffects.BlurEpisodeStillAsync(bytes, ct);
            var bitmap = new BitmapImage { DecodePixelWidth = 336 };
            using var stream = new MemoryStream(bytes);
            await bitmap.SetSourceAsync(stream.AsRandomAccessStream());
            if (!ct.IsCancellationRequested && api.IsCurrentContext(context) && revision == _browseRevision && spoilerRevision == _pickerSpoilerRenderRevision && image.IsLoaded && ReferenceEquals(image.Tag, item)) image.Source = bitmap;
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private long _candidateStateRevision;
    private Task _drillDownMemberStateTask = Task.CompletedTask;
    private MediaItem? _seriesPicked;
    private int? _pickerSeasonNumber;
    private string? _pickerNextUpId, _pickerScrolledNextId;
    private int _pickerNextUpCount;
    private bool _pickerScrollRequest;
    private bool _pickerScrollQueued;
    private readonly Dictionary<string, Border> _pickerRows = [];
    private readonly Dictionary<string, Border> _pickerStills = [];
    private readonly Dictionary<string, TextBlock> _pickerNextCaptions = [];
    private readonly Dictionary<string, Button> _pickerActions = [];

    private void InitializeSeriesPicker()
    {
        PickerConfirmation.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        PickerConfirmation.RowDefinitions.Add(new RowDefinition { Height = new GridLength(0) });
        DrillDownPanel.SizeChanged += (_, _) => UpdateSeriesPickerLayout(DrillDownPanel.ActualWidth);
        PickerSeriesHeader.SizeChanged += (_, _) => UpdateSeriesPickerLayout(DrillDownPanel.ActualWidth);
        PickerConfirmation.SizeChanged += (_, _) => UpdateSeriesPickerLayout(DrillDownPanel.ActualWidth);
        DrillDownItems.ElementPrepared += (_, args) =>
        {
            if (args.Element is Border { Tag: MediaItem item } row)
            { _pickerRows[item.ContentId] = row; UpdatePickerRows(); }
        };
        DrillDownItems.ElementClearing += (_, args) =>
        {
            if (args.Element is Border { Tag: MediaItem item } row && _pickerRows.GetValueOrDefault(item.ContentId) == row)
            {
                _pickerRows.Remove(item.ContentId); _pickerStills.Remove(item.ContentId);
                _pickerNextCaptions.Remove(item.ContentId); _pickerActions.Remove(item.ContentId);
            }
        };
    }

    private void SetSeriesPickerHeader(MediaItem series, MediaItemDetail? detail, int? count = null)
    {
        PickerSeriesTitle.Text = series.Title;
        var meta = new List<string>();
        var year = detail?.Year ?? series.Year;
        if (year > 0) meta.Add(year.ToString());
        if (!string.IsNullOrWhiteSpace(detail?.ContentRating)) meta.Add(detail.ContentRating);
        if (detail?.Genres.Count > 0) meta.Add(string.Join(", ", detail.Genres.Take(2)));
        // Year, rating and genres are data; only the season count is interface text.
        // A show of Specials alone names no season count.
        LocalizeText(PickerSeriesMeta, () => string.Join(" · ", count is > 0
            ? meta.Append(T("web.watchTogether.series.seasonCount", count == 1 ? "1 season" : $"{count} seasons", CountArguments(count.Value)))
            : meta));
        PickerSeriesOverview.Text = detail?.Overview ?? "";
        SetPickerPlaceholder(PickerSeriesPosterBorder, string.IsNullOrWhiteSpace(detail?.PosterThumbhash) ? series.PosterThumbhash : detail.PosterThumbhash);
        SetImageSource(PickerSeriesPoster, string.IsNullOrWhiteSpace(detail?.PosterUrl) ? series.PosterUrl : detail.PosterUrl);
        SetImageSource(PickerSeriesBackdrop, detail?.BackdropUrl);
    }

    private async Task RefreshSeriesPickerHeaderAsync(MediaItem series, int count)
    {
        var client = App.Services.GetRequiredService<SiloApiClient>();
        var authority = client.CaptureContext(); var room = ViewModel.RoomId; var proof = ViewModel.RoomToken;
        var detail = await ReadPickerSeriesDetailAsync(App.Services.GetRequiredService<CatalogApi>(), series.ContentId, CancellationToken.None);
        if (ReferenceEquals(_drillDownSeries, series) && DrillDownPanel.Visibility == Visibility.Visible
            && ViewModel.RoomId == room && ViewModel.RoomToken == proof && client.IsCurrentContext(authority)) SetSeriesPickerHeader(series, detail, count);
    }

    private void BuildPickerSeasons(IEnumerable<Season> seasons)
    {
        PickerSeasons.Children.Clear();
        ForgetLocalized("seasons");
        _specialSeasons = seasons.Where(season => season.IsSpecials).Select(season => season.SeasonNumber).ToHashSet();
        foreach (var season in seasons)
        {
            var number = season.SeasonNumber;
            var text = new StackPanel { Spacing = 2 };
            var labelText = new TextBlock { FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
            text.Children.Add(labelText);
            var button = new Button { Tag = number, Content = text, Padding = new Thickness(12, 6, 12, 6),
                CornerRadius = new CornerRadius(8), Style = (Style)Application.Current.Resources["GhostButtonStyle"], HorizontalContentAlignment = HorizontalAlignment.Left };
            Localize(button, "label", () => { labelText.Text = SeasonLabel(number); AutomationProperties.SetName(button, SeasonLabel(number)); }, "seasons");
            if (season.UserData is { } data && data.WatchedCount + data.UnplayedCount is var total && total > 0)
            {
                var watched = data.WatchedCount; var inProgress = data.InProgressCount;
                var progressText = new TextBlock { FontSize = 10, Opacity = .7 };
                LocalizeText(progressText, () => T("web.watchTogether.series.youProgress", "You · " + (watched == 0 && inProgress == 0 ? "unwatched" : watched == total ? "all watched" : $"{watched} of {total} watched"),
                    new Dictionary<string, object?> { ["progress"] = watched == 0 && inProgress == 0 ? T("web.watchTogether.series.unwatched", "unwatched")
                        : watched == total ? T("web.watchTogether.series.allWatched", "all watched")
                        : T("web.watchTogether.series.watchedOf", $"{watched} of {total} watched", new Dictionary<string, object?> { ["seen"] = Count(watched), ["total"] = Count(total) }) }), "seasons");
                text.Children.Add(progressText);
            }
            button.Click += async (_, _) => await ShowEpisodesAsync(new MediaItem { Type = "season", Year = number, Title = SeasonLabel(number) });
            PickerSeasons.Children.Add(button);
        }
        UpdatePickerSeasonButtons();
        UpdateSeriesPickerLayout(DrillDownPanel.ActualWidth);
    }

    private void UpdatePickerSeasonButtons()
    {
        foreach (var button in PickerSeasons.Children.OfType<Button>())
        {
            var active = button.Tag is int number && number == _pickerSeasonNumber;
            button.Background = active ? (Brush)Application.Current.Resources["PrimaryTextBrush"] : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            button.Foreground = (Brush)Application.Current.Resources[active ? "AppBackgroundBrush" : "SecondaryTextBrush"];
            AutomationProperties.SetItemStatus(button, active ? "Selected" : ""); // a11y state word: English fallback (no upstream key)
        }
    }

    private void UpdateSeriesPickerLayout(double width)
    {
        var wide = width >= 672; // Source container @2xl, independent of the room width.
        PickerSeasons.Orientation = wide ? Orientation.Vertical : Orientation.Horizontal;
        PickerSeasonScroll.Width = wide ? 176 : double.NaN;
        PickerSeasonScroll.HorizontalScrollBarVisibility = wide ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        PickerSeasonScroll.VerticalScrollBarVisibility = wide ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        PickerSeasonScroll.Padding = wide ? new Thickness(8, 12, 8, 12) : new Thickness(12, 8, 12, 8);
        Grid.SetRowSpan(PickerSeasonScroll, wide ? 2 : 1); Grid.SetColumnSpan(PickerSeasonScroll, wide ? 1 : 2);
        Grid.SetRow(PickerEpisodeArea, wide ? 0 : 1); Grid.SetColumn(PickerEpisodeArea, wide ? 1 : 0);
        Grid.SetRowSpan(PickerEpisodeArea, wide ? 2 : 1); Grid.SetColumnSpan(PickerEpisodeArea, wide ? 1 : 2);
        foreach (var button in PickerSeasons.Children.OfType<Button>()) button.HorizontalAlignment = wide ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
        PickerSeriesPosterBorder.Width = width >= 576 ? 80 : 64;
        PickerSeriesPosterBorder.Height = PickerSeriesPosterBorder.Width * 1.5;
        PickerDotsLegend.Visibility = width >= 576 && (ViewModel.Room?.Members.Count ?? 0) > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var still in _pickerStills.Values)
        {
            still.Visibility = width >= 576 ? Visibility.Visible : Visibility.Collapsed;
            still.Width = width >= 768 ? 144 : 112; still.Height = still.Width * 9 / 16;
        }
        // The outer stage scroll must not expand the inner episode list without bound.
        var maximum = Math.Min(896, Math.Max(320, ActualHeight) * .78);
        DrillDownPanel.MaxHeight = maximum;
        PickerEpisodeScroll.MaxHeight = Math.Max(80, maximum - PickerSeriesHeader.ActualHeight
            - (PickerConfirmation.Visibility == Visibility.Visible ? PickerConfirmation.ActualHeight : 0) - (wide ? 0 : PickerSeasonScroll.ActualHeight) - 50);
        PickerSeasonScroll.MaxHeight = wide ? PickerEpisodeScroll.MaxHeight + 34 : double.PositiveInfinity;
        PickerConfirmation.RowDefinitions[1].Height = width < 500 ? GridLength.Auto : new GridLength(0);
        var pickText = (FrameworkElement)PickerConfirmation.Children[0];
        Grid.SetColumnSpan(pickText, width < 500 ? 3 : 1);
        foreach (var action in PickerConfirmation.Children.OfType<Button>()) Grid.SetRow(action, width < 500 ? 1 : 0);
        PickerConfirmation.RowSpacing = width < 500 ? 8 : 0;
        TryScrollPickerNextUp();
    }

    private bool IsSeriesPickerCandidate(MediaItem item) => ReferenceEquals(_seriesPicked, item) && DrillDownPanel.Visibility == Visibility.Visible && PickerConfirmation.Visibility == Visibility.Visible;
    private bool IsCurrentCandidateVisible(MediaItem item) => CandidateSpotlight.Visibility == Visibility.Visible || IsSeriesPickerCandidate(item);
    private void ClearSeriesPick()
    {
        _seriesPicked = null; ++_candidateStateRevision;
        PickerConfirmation.Visibility = Visibility.Collapsed;
        UpdatePickerRows();
    }

    private static string PickerEpisodeMeta(MediaItem item)
    {
        var label = DateTimeDisplay.EpisodeAirDate(item.EpisodeLabels, item.AirDate)
            ?? (PickerEpisodeRangeEnd(item) is { } end && item.SeasonNumber is { } season && item.EpisodeNumber is { } start
                ? EpisodeLabels.PartySubtitle(null, null, season, start, end)
                : $"S{item.SeasonNumber} E{item.EpisodeNumber}");
        return $"{item.SeriesTitle} · {label}";
    }

    private void ShowSeriesEpisodePick(MediaItem item)
    {
        if (!_showingEpisodes || item.Type != "episode") { ShowCandidateSpotlight(item); return; }
        _seriesPicked = item;
        CandidateSpotlight.Visibility = Visibility.Collapsed;
        CandidatePlayBtn.Tag = item;
        LocalizeText(CandidateTitle, () => EpisodeLabels.Name(item.EpisodeNumber, item.Title));
        LocalizeText(CandidateMeta, () => PickerEpisodeMeta(item));
        var ownTitle = EpisodeLabels.OwnTitle(item.EpisodeNumber, item.Title);
        LocalizeText(PickerPickTitle, () => DateTimeDisplay.EpisodeAirDate(item.EpisodeLabels, item.AirDate) is { } dateLabel
            ? EpisodeLabels.WithTitle(dateLabel, ownTitle)
            : T(ownTitle is null ? "web.watchTogether.common.episodeCode" : "web.watchTogether.series.pickedEpisode",
                $"S{item.SeasonNumber} E{item.EpisodeNumber}" + (ownTitle is null ? "" : $" “{ownTitle}”"),
                new Dictionary<string, object?>
                {
                    ["season"] = item.SeasonNumber ?? 0,
                    ["episode"] = PickerEpisodeRangeEnd(item) is { } end ? $"{item.EpisodeNumber}–E{end}" : item.EpisodeNumber ?? 0,
                    ["title"] = ownTitle,
                }));
        PickerConfirmation.Visibility = Visibility.Visible;
        _ = LoadCandidateMemberStateAsync(item);
        UpdatePickerRows(); UpdateSeriesPickerLayout(DrillDownPanel.ActualWidth);
    }

    private void UpdatePickerConfirmation()
    {
        if (_seriesPicked is not { } item) return;
        PickerConfirmButton.IsEnabled = !ViewModel.IsBusy && !_candidateStateLoading;
        PickerConfirmButton.Content = ViewModel.IsBusy ? T("web.watchTogether.common.working", "Working…") : ActionLabel();
        var picked = _drillDownEpisodes.FirstOrDefault(episode => episode.ContentId == item.ContentId);
        var risk = !_candidateStateLoading && picked != null ? WatchPartyPickerPolicy.FindSpoilerRisk(picked, _drillDownEpisodes, ViewModel.Room?.Members ?? _stateMembers, _memberStates) : null;
        // "Checking member watch state…" has no upstream key; English fallback.
        PickerPickRisk.Text = _candidateStateLoading ? "Checking member watch state…" : risk != null
            ? SpoilerRiskText(risk)
            : ViewModel.Room?.SelectedContentId is { } staged && staged != item.ContentId
                ? T("web.watchTogether.common.replaces", $"Replaces {StagedTitle.Text}", new Dictionary<string, object?> { ["title"] = StagedTitle.Text }) : "";
        PickerPickRisk.Foreground = (Brush)Application.Current.Resources[risk != null ? "WarningBrush" : "SecondaryTextBrush"];
    }

    private void CloseSeriesPicker_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.IsBusy) return;
        _browseCts?.Cancel(); ++_browseRevision; ClearSeriesPick();
        DrillDownPanel.Visibility = Visibility.Collapsed; CandidateSpotlight.Visibility = Visibility.Collapsed;
        SetBrowseResultsVisible(true);
    }
    private void SeriesConfirm_Click(object sender, RoutedEventArgs e) => CandidatePlay_Click(CandidatePlayBtn, e);

    private void EpisodeRow_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Border { Tag: MediaItem item } row) return;
        _pickerRows[item.ContentId] = row;
        row.PointerEntered += (_, _) => { if (row.Tag is MediaItem current && _pickerActions.TryGetValue(current.ContentId, out var button)) button.Opacity = 1; };
        row.PointerExited += (_, _) => UpdatePickerRows();
        UpdatePickerRows();
    }
    private void EpisodeRow_SizeChanged(object sender, SizeChangedEventArgs e) => TryScrollPickerNextUp();
    private void EpisodeStill_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is Border { Tag: MediaItem item } still)
        { _pickerStills[item.ContentId] = still; SetPickerPlaceholder(still, item.PosterThumbhash); UpdateSeriesPickerLayout(DrillDownPanel.ActualWidth); }
    }
    private static void SetPickerPlaceholder(Border border, string? hash)
    {
        border.Background = (Brush)Application.Current.Resources["SurfaceRaisedBrush"];
        if (string.IsNullOrWhiteSpace(hash)) return;
        try
        {
            var decoded = ThumbhashDecoder.Decode(hash);
            var bitmap = new WriteableBitmap(decoded.Width, decoded.Height);
            var bgra = new byte[decoded.Rgba.Length];
            for (var index = 0; index < bgra.Length; index += 4)
            { bgra[index] = decoded.Rgba[index + 2]; bgra[index + 1] = decoded.Rgba[index + 1]; bgra[index + 2] = decoded.Rgba[index]; bgra[index + 3] = decoded.Rgba[index + 3]; }
            System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.CopyTo(bgra, bitmap.PixelBuffer);
            bitmap.Invalidate(); border.Background = new ImageBrush { ImageSource = bitmap, Stretch = Stretch.UniformToFill };
        }
        catch { /* Optional malformed artwork must not interrupt selection. */ }
    }
    private void PickerImage_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is not Image image) return;
        var backdrop = ReferenceEquals(image, PickerSeriesBackdrop);
        var animation = new DoubleAnimation { From = 0, To = backdrop ? .3 : 1, Duration = new Duration(TimeSpan.FromMilliseconds(backdrop ? 700 : 300)) };
        Storyboard.SetTarget(animation, image); Storyboard.SetTargetProperty(animation, "Opacity");
        var storyboard = new Storyboard(); storyboard.Children.Add(animation); storyboard.Begin();
    }
    private void EpisodeStill_Tapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
    {
        if (sender is Border { Tag: MediaItem item }) { ShowSeriesEpisodePick(item); e.Handled = true; }
    }
    private void EpisodeTitle_Loaded(object sender, RoutedEventArgs e)
    {
        // A repeater can reuse the same text block for a different row without another Loaded event.
        if (sender is TextBlock text)
            LocalizeText(text, () => text.Tag is MediaItem item ? EpisodeRowText.Name(item.EpisodeNumber, item.Title) : "", "episodes");
    }
    private void EpisodeNextUp_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is TextBlock { Tag: MediaItem item } text) { _pickerNextCaptions[item.ContentId] = text; UpdatePickerRows(); }
    }
    private void EpisodeAction_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: MediaItem item } button)
        {
            _pickerActions[item.ContentId] = button;
            button.GotFocus += (_, _) => button.Opacity = 1;
            button.LostFocus += (_, _) => UpdatePickerRows();
            UpdatePickerRows();
        }
    }
    private void UpdatePickerRows()
    {
        foreach (var (id, row) in _pickerRows)
        {
            var picked = _seriesPicked?.ContentId == id; var next = _pickerNextUpId == id;
            row.Background = new SolidColorBrush(Color.FromArgb(picked ? (byte)15 : next ? (byte)13 : (byte)0, 255, 255, 255));
            row.BorderBrush = picked ? (Brush)Application.Current.Resources["AccentMarkBrush"] : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        }
        foreach (var (id, text) in _pickerNextCaptions)
        {
            text.Text = Upper(T("web.watchTogether.series.nextUp", $"Next up for {_pickerNextUpCount} of you", CountArguments(_pickerNextUpCount)));
            text.Visibility = _pickerNextUpId == id ? Visibility.Visible : Visibility.Collapsed;
        }
        foreach (var (id, button) in _pickerActions)
        {
            var next = _pickerNextUpId == id;
            button.Style = (Style)Application.Current.Resources[next ? "AccentButtonStyle" : "OutlineButtonStyle"];
            var label = ActionLabel();
            if (next)
            {
                var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                content.Children.Add(SiloPlayer.Controls.WebUiIcon.Create("play", 12));
                content.Children.Add(new TextBlock { Text = label, FontSize = 12 }); button.Content = content;
            }
            else button.Content = label;
            // Reserve action width while revealing pointer-only secondary actions.
            button.Opacity = next || _seriesPicked?.ContentId == id || button.FocusState != FocusState.Unfocused ? 1 : 0;
            var item = button.Tag as MediaItem;
            var dateLabel = DateTimeDisplay.EpisodeAirDate(item?.EpisodeLabels, item?.AirDate);
            AutomationProperties.SetName(button, dateLabel is not null ? $"{label} {dateLabel}" : T("web.watchTogether.series.pickLabel", $"{label} S{_pickerSeasonNumber} E{item?.EpisodeNumber}",
                new Dictionary<string, object?> { ["action"] = label, ["season"] = _pickerSeasonNumber ?? 0, ["episode"] = PickerEpisodeNumber(item) }));
        }
        TryScrollPickerNextUp();
    }

    private void TryScrollPickerNextUp()
    {
        if (_pickerScrollQueued || _pickerScrollRequest || _pickerNextUpId == null || _pickerNextUpId == _pickerScrolledNextId || !HasCurrentBrowseState() || !_showingEpisodes) return;
        // ElementPrepared/SizeChanged can run inside repeater layout. Realizing
        // another row there reenters layout and throws; scroll on the next turn.
        _pickerScrollQueued = DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _pickerScrollQueued = false;
            ScrollPickerNextUp();
        });
    }

    private void ScrollPickerNextUp()
    {
        if (_pickerScrollRequest || _pickerNextUpId is not { } id || id == _pickerScrolledNextId || !HasCurrentBrowseState() || !_showingEpisodes || PickerEpisodeScroll.ViewportHeight <= 0) return;
        if (!_pickerRows.TryGetValue(id, out var row) || !row.IsLoaded)
        {
            var index = _drillDownEpisodes.FindIndex(episode => episode.ContentId == id);
            if (index >= 0)
            {
                _pickerScrollRequest = true;
                try { DrillDownItems.GetOrCreateElement(index).StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = .5, AnimationDesired = false }); }
                finally { _pickerScrollRequest = false; }
            }
            return;
        }
        if (row.ActualHeight <= 0) return;
        var point = row.TransformToVisual(PickerEpisodeScroll).TransformPoint(new Windows.Foundation.Point());
        var offset = PickerEpisodeScroll.VerticalOffset + point.Y - (PickerEpisodeScroll.ViewportHeight - row.ActualHeight) / 2;
        if (PickerEpisodeScroll.ChangeView(null, Math.Max(0, offset), null, true)) _pickerScrolledNextId = id;
    }

    private void CapturePickerAuthority()
    {
        _browseRoomId = ViewModel.RoomId; _browseRoomToken = ViewModel.RoomToken;
        _browseContext = App.Services.GetRequiredService<SiloApiClient>().CaptureContext();
    }

    private void SetDrillDownPending(bool pending)
    {
        DrillDownLoading.Visibility = pending ? Visibility.Visible : Visibility.Collapsed;
        DrillDownItems.Visibility = pending ? Visibility.Collapsed : Visibility.Visible;
        DrillDownEmptyText.Visibility = Visibility.Collapsed;
    }

    private static async Task<MediaItemDetail?> ReadPickerSeriesDetailAsync(CatalogApi api, string contentId, CancellationToken ct)
    {
        try { return await api.GetItemDetailAsync(contentId, ct); }
        catch (OperationCanceledException) { throw; }
        catch { return null; } // A failed optional detail read uses normal first-season fallback.
    }

    private void UpdatePickerNextUp()
    {
        if (!_showingEpisodes) return;
        var next = _memberStates.Count == 0 ? null : WatchPartyPickerPolicy.NextUpForRoom(_drillDownEpisodes, ViewModel.Room?.Members ?? _stateMembers, _memberStates);
        _pickerNextUpId = next?.Episode.ContentId; _pickerNextUpCount = next?.Count ?? 0;
        // Always collapsed (hidden); English only.
        DrillDownSubtitle.Text = next == null ? "" : $"Next up for {next.Count} of you · E{next.Episode.EpisodeNumber} {EpisodeLabels.Name(next.Episode.EpisodeNumber, next.Episode.Title)}";
        DrillDownSubtitle.Visibility = Visibility.Collapsed;
        UpdatePickerRows();
    }

    private async Task RefreshPickerMembersAsync()
    {
        // Membership refresh must not clear the selected title/season. Source
        // refreshes member-state for the current stage rather than reselecting.
        if (!HasCurrentBrowseState()) return;
        var revision = _browseRevision;
        bool Current() => revision == _browseRevision && HasCurrentBrowseState();
        if (CandidatePlayBtn.Tag is MediaItem item && IsCurrentCandidateVisible(item))
        {
            ++_candidateStateRevision;
            _candidateStateLoading = true;
            CandidatePlayBtn.IsEnabled = false;
            UpdatePickerConfirmation();
            _drillDownMemberStateTask = LoadMemberStatesAsync(_drillDownEpisodes.Select(episode => episode.ContentId), revision, _browseCts?.Token ?? CancellationToken.None);
            await _drillDownMemberStateTask;
            if (Current() && ReferenceEquals(CandidatePlayBtn.Tag, item)) { UpdatePickerNextUp(); await LoadCandidateMemberStateAsync(item); }
        }
        else if (DrillDownPanel.Visibility == Visibility.Visible)
        {
            _drillDownMemberStateTask = LoadMemberStatesAsync(_drillDownEpisodes.Select(episode => episode.ContentId), revision, _browseCts?.Token ?? CancellationToken.None);
            await _drillDownMemberStateTask;
            if (Current()) UpdatePickerNextUp();
        }
        else await RunHostSearchAsync();
    }

    private void EpisodeNumber_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not TextBlock { Tag: MediaItem item } text) return;
        LocalizeText(text, () => item.Type == "episode" ? DateTimeDisplay.EpisodeAirDate(item.EpisodeLabels, item.AirDate)
            ?? T("web.watchTogether.common.episodeNumber", $"E{item.EpisodeNumber}", new Dictionary<string, object?> { ["number"] = PickerEpisodeNumber(item) }) : "", "episodes");
        text.Visibility = item.Type == "episode" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void EpisodeRangeBadge_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Border badge) return;
        if (badge.Tag is PickerEpisodeItem { EpisodeCount: > 1 } episode)
        {
            badge.Child = EpisodeRangeBadge.Create(episode.EpisodeCount);
            badge.Visibility = Visibility.Visible;
        }
        else
        {
            badge.Child = null;
            badge.Visibility = Visibility.Collapsed;
        }
    }

    private void EpisodeRuntime_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not TextBlock { Tag: MediaItem item } text) return;
        LocalizeText(text, () => item.Type == "episode" && item.Runtime > 0 ? T("web.watchTogether.series.runtime", $"{item.Runtime}m", new Dictionary<string, object?> { ["minutes"] = item.Runtime }) : "", "episodes");
        text.Visibility = text.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}
