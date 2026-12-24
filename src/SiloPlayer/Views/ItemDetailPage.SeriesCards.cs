using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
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
    private static readonly ConcurrentDictionary<(ApiIdentityContext Owner, string Series), string> SeriesWrites = new();
    private CancellationTokenSource? _seriesRequestRead;
    private string? _seriesPendingRequestLabel;
    private SeasonRequestOffer _seriesPendingOffer;

    private FrameworkElement BuildSeriesRailCard(SeriesEpisodeCard card)
    {
        var screen = _seriesScreen!;
        var episode = card.Episode;
        FrameworkElement result;
        if (card.Kind == SeriesEpisodeKind.Playable)
        {
            var active = ViewModel.Item?.Type == "episode" && EpisodeRange.IndexOfRow([episode], ViewModel.Item.ContentId) >= 0;
            result = CreateDetailEpisodeCard(episode, active, seriesRail: true);
        }
        else result = BuildUnavailableSeriesCard(screen, card);
        result.Width = _seriesEpisodeWidth;
        result.VerticalAlignment = VerticalAlignment.Top;
        result.Loaded += (_, _) =>
        {
            if (_seriesFocusKey == card.Key) FocusSeriesCard(result);
        };
        return result;
    }

    private static Border SeriesWatchedDisc()
    {
        var tick = new FontIcon
        {
            Glyph = "\uE73E", FontSize = 13, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        var badge = new Border
        {
            Name = "SeriesEpisodeWatchedCheck", Width = 18, Height = 18, CornerRadius = new CornerRadius(99),
            Background = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 5, 150, 105)),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(6), IsHitTestVisible = false, Child = tick,
        };
        Localized.SetName(badge, "web.item.card.watched");
        return badge;
    }

    private FrameworkElement BuildUnavailableSeriesCard(SeriesScreen screen, SeriesEpisodeCard card)
    {
        var episode = card.Episode;
        var upcoming = card.Kind == SeriesEpisodeKind.Upcoming;
        var stack = card.Kind == SeriesEpisodeKind.MissingStack;
        var amber = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(170, 245, 158, 11));
        var aspect = new EpisodeStillAspectPanel();
        var frame = new Grid();
        aspect.Children.Add(frame);
        if (stack)
        {
            foreach (var inset in new[] { 0, 4 })
                frame.Children.Add(new Border
                {
                    Margin = new Thickness(8 - inset, 8 - inset, inset, inset), CornerRadius = new CornerRadius(12),
                    BorderThickness = new Thickness(2), BorderBrush = amber, Background = SeriesBrush("SurfaceBrush"),
                });
        }
        var image = new Image { Stretch = Stretch.UniformToFill, Opacity = upcoming ? .25 : .4 };
        var blur = new Image { Stretch = Stretch.UniformToFill, Opacity = upcoming ? .13 : .22 };
        var calendar = new FontIcon
        {
            Glyph = "\uE787", FontSize = 28, Opacity = .55,
            Foreground = upcoming ? SeriesBrush("AccentBrush") : amber,
        };
        var still = new Grid { Children = { blur, image, calendar } };
        var border = new Border
        {
            CornerRadius = new CornerRadius(12), Background = SeriesBrush("CardBackgroundBrush"),
            BorderThickness = upcoming ? new Thickness(0) : new Thickness(2), BorderBrush = amber,
            Margin = stack ? new Thickness(0, 0, 8, 8) : new Thickness(0), Child = still,
        };
        frame.Children.Add(border);
        if (upcoming)
        {
            var dashes = new Rectangle
            {
                RadiusX = 12, RadiusY = 12, Stroke = SeriesBrush("BorderBrush"), StrokeThickness = 2,
                StrokeDashArray = new DoubleCollection { 4, 3 }, IsHitTestVisible = false,
            };
            still.Children.Add(dashes);
            var stripes = new Canvas { IsHitTestVisible = false, Opacity = .15 };
            still.Children.Add(stripes);
            stripes.SizeChanged += (_, args) =>
            {
                var width = args.NewSize.Width;
                var height = args.NewSize.Height;
                stripes.Children.Clear();
                for (var x = -height; x < width; x += 12)
                {
                    var y1 = Math.Max(0, -x);
                    var y2 = Math.Min(height, width - x);
                    stripes.Children.Add(new Line
                    {
                        X1 = x + y1, Y1 = y1, X2 = x + y2, Y2 = y2,
                        Stroke = SeriesBrush("SecondaryTextBrush"), StrokeThickness = 1,
                    });
                }
            };
        }

        var firstDate = FormatDetailDate(episode.AirDate);
        var lastDate = FormatDetailDate(card.Last.AirDate);
        var day = SeriesEpisodeNavigation.AirDay(episode.AirDate);
        var sameDay = firstDate == lastDate;
        var dateArgs = new Dictionary<string, object?> { ["date"] = firstDate, ["first"] = firstDate, ["last"] = lastDate };
        var dateKey = upcoming ? day == screen.Today ? "web.detail.upcoming.airsToday" : "web.detail.upcoming.airs"
            : stack && !sameDay ? "web.detail.missing.stackAired" : "web.detail.missing.aired";
        var pill = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(8), Padding = new Thickness(8, 3, 8, 3), CornerRadius = new CornerRadius(12),
            Background = SeriesBrush("SurfaceBrush"), MaxWidth = Math.Max(120, _seriesEpisodeWidth - 24),
            Child = new TextBlock
            {
                FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = upcoming ? SeriesBrush("AccentBrush") : amber, TextWrapping = TextWrapping.Wrap,
                Text = AppStrings.Get(dateKey, dateArgs),
            },
        };
        still.Children.Add(pill);
        if (!upcoming && CreateSeriesRequestChip(screen) is { } requestChip) still.Children.Add(requestChip);
        var leading = SeriesEpisodeCode(episode) ?? "";
        var title = stack
            ? $"\u200E{leading}–E{card.Last.EpisodeNumber:00}\u200E"
            : string.IsNullOrWhiteSpace(episode.Title) ? leading : $"\u200E{leading}\u200E · {episode.Title}";
        var summary = new StackPanel { Spacing = 4, Margin = new Thickness(0, 8, 0, 0) };
        summary.Children.Add(new TextBlock
        {
            Text = title, FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            FontStyle = upcoming ? Windows.UI.Text.FontStyle.Italic : Windows.UI.Text.FontStyle.Normal,
            Foreground = SeriesBrush(upcoming ? "SecondaryTextBrush" : "PrimaryTextBrush"),
            MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis,
        });
        var detail = AppStrings.Get(upcoming ? "web.detail.upcoming.tag" : "web.detail.missing.tag");
        if (upcoming && day is { } air && air > screen.Today)
        {
            var days = air.DayNumber - screen.Today.DayNumber;
            detail += " · " + (days == 1 ? AppStrings.Get("web.detail.upcoming.tomorrow")
                : AppStrings.Get("web.detail.upcoming.inDays", new Dictionary<string, object?> { ["count"] = days }));
        }
        if (stack)
            detail = AppStrings.Get("web.detail.missing.stackCount", new Dictionary<string, object?> { ["count"] = card.Run!.Count });
        summary.Children.Add(new TextBlock { Text = detail, FontSize = 12, Foreground = upcoming ? SeriesBrush("SecondaryTextBrush") : amber });
        if (card.Run is { Count: > 0 } run && (stack || ReferenceEquals(episode, run[0]) || ReferenceEquals(episode, run[^1])))
        {
            var button = SeriesButton(stack ? "web.detail.missing.showAll" : "web.detail.missing.fold",
                () => _ = ToggleMissingStackAsync(screen, card));
            button.Name = "SeriesMissingStackToggle";
            summary.Children.Add(button);
        }
        var result = new StackPanel { Name = upcoming ? "SeriesUpcomingEpisode" : stack ? "SeriesMissingStack" : "SeriesMissingEpisode" };
        result.Children.Add(aspect);
        result.Children.Add(summary);
        var labelArgs = new Dictionary<string, object?>(dateArgs) { ["title"] = title, ["count"] = card.Run?.Count ?? 1 };
        AutomationProperties.SetName(result, AppStrings.Get(upcoming ? "web.detail.upcoming.cardLabel" : !stack ? "web.detail.missing.cardLabel"
            : sameDay ? "web.detail.missing.stackLabelOneDay" : "web.detail.missing.stackLabel", labelArgs));
        CancellationTokenSource? artwork = null;
        result.Loaded += (_, _) =>
        {
            if (_navigationCts is not { } owner || !ReferenceEquals(_seriesScreen, screen)) return;
            artwork?.Cancel();
            artwork?.Dispose();
            artwork = CancellationTokenSource.CreateLinkedTokenSource(owner.Token);
            _ = LoadUnavailableSeriesArtAsync(screen, episode, image, blur, calendar, artwork.Token);
        };
        result.Unloaded += (_, _) => { artwork?.Cancel(); artwork?.Dispose(); artwork = null; };
        return result;
    }

    private async Task LoadUnavailableSeriesArtAsync(SeriesScreen screen, Episode episode, Image image, Image blur,
        FrameworkElement fallback, CancellationToken token)
    {
        var api = App.Services.GetRequiredService<SiloApiClient>();
        var owner = api.CaptureContext();
        var season = screen.Selected;
        bool Current() => !token.IsCancellationRequested && api.IsCurrentContext(owner)
            && ReferenceEquals(screen, _seriesScreen) && ReferenceEquals(season, screen.Selected);
        var hide = _episodeSpoilerPreferences?.IsLoadedForCurrentContext != true || _episodeSpoilerPreferences.HideImages;
        foreach (var (url, poster) in SeriesEpisodeNavigation.Artwork(episode, season?.PosterUrl, screen.Series?.PosterUrl, hide))
        {
            if (!Current()) return;
            try
            {
                var resolved = new Uri(new Uri(api.BaseUrl.TrimEnd('/') + "/"), url);
                if (resolved.Scheme is not ("https" or "http")) continue;
                var bytes = await App.Services.GetRequiredService<ImageService>().GetImageAsync(episode.ContentId,
                    poster ? "poster" : "still", resolved.AbsoluteUri, App.Services.GetRequiredService<HttpClient>(), token);
                if (!Current()) return;
                if (bytes is not { Length: > 0 }) continue;
                var grey = await ArtworkEffects.TransformAsync(bytes, blur: false, token);
                var bitmap = new BitmapImage { DecodePixelWidth = 480 };
                using var stream = new MemoryStream(grey);
                await bitmap.SetSourceAsync(stream.AsRandomAccessStream());
                if (!Current()) return;
                image.Stretch = poster ? Stretch.Uniform : Stretch.UniformToFill;
                image.Source = bitmap;
                fallback.Visibility = Visibility.Collapsed;
                if (poster)
                {
                    var softened = await ArtworkEffects.BlurEpisodeStillAsync(grey, token);
                    var blurred = new BitmapImage { DecodePixelWidth = 480 };
                    using var blurStream = new MemoryStream(softened);
                    await blurred.SetSourceAsync(blurStream.AsRandomAccessStream());
                    if (Current()) blur.Source = blurred;
                }
                return;
            }
            catch (OperationCanceledException) { return; }
            catch { /* Try the next artwork offered by the catalog. */ }
        }
    }

    private async Task ToggleMissingStackAsync(SeriesScreen screen, SeriesEpisodeCard card)
    {
        if (_navigationCts is not { } visit || card.Run is not { Count: > 0 } run
            || !ReferenceEquals(screen, _seriesScreen)) return;
        var season = screen.Selected;
        var key = $"stack:{run[0].ContentId}";
        if (!screen.Unfolded.Add(key)) screen.Unfolded.Remove(key);
        var destination = screen.Unfolded.Contains(key) ? run[0].ContentId : key;
        try
        {
            await MergeSeriesRailAsync(screen, () => ReferenceEquals(screen, _seriesScreen)
                && ReferenceEquals(season, screen.Selected) && ReferenceEquals(visit, _navigationCts), visit.Token, align: false);
            if (!ReferenceEquals(visit, _navigationCts) || !ReferenceEquals(season, screen.Selected)) return;
            _seriesRevealKey = _seriesFocusKey = destination;
            screen.Page = SeriesEpisodeNavigation.PageFor(screen.Cards, destination);
            RenderSeriesNavigation();
        }
        catch (OperationCanceledException) { }
    }

    private void FocusSeriesCard(FrameworkElement card)
    {
        if (card is StackPanel stack && stack.Children.OfType<StackPanel>().SelectMany(row => row.Children)
            .OfType<Button>().FirstOrDefault(button => button.Name == "SeriesMissingStackToggle") is { } toggle)
        {
            toggle.Focus(FocusState.Programmatic);
            _seriesFocusKey = null;
        }
    }

    private Button? CreateSeriesRequestChip(SeriesScreen screen)
    {
        if (screen.Selected is not { } season) return null;
        var requests = App.Services.GetRequiredService<RequestsApi>();
        var owner = requests.CaptureIdentityContext();
        var busy = SeriesWrites.TryGetValue((owner, screen.Id), out var sendingFor);
        var pending = busy && sendingFor == season.ContentId ? _seriesPendingRequestLabel : null;
        var offer = busy ? _seriesPendingOffer : SeriesEpisodeNavigation.RequestOffer(screen.RequestState,
            season.ContentId, season.SeasonNumber, screen.RefusedRequests);
        if (pending == null && (busy || offer == SeasonRequestOffer.None)) return null;
        var key = pending ?? (offer switch
        {
            SeasonRequestOffer.Request => "web.detail.missing.request",
            SeasonRequestOffer.Follow => "web.detail.missing.notifyMe",
            SeasonRequestOffer.Unfollow => "web.detail.missing.notifying",
            _ => "web.detail.missing.requested",
        });
        var button = SeriesButton(key, () => _ = ChangeSeriesRequestAsync(screen, season, offer));
        button.Name = "SeriesSeasonRequest";
        button.MinHeight = 26;
        button.FontSize = 11;
        button.Padding = new Thickness(8, 3, 8, 3);
        button.Margin = new Thickness(8);
        button.HorizontalAlignment = HorizontalAlignment.Right;
        button.VerticalAlignment = VerticalAlignment.Bottom;
        button.IsEnabled = !busy && offer != SeasonRequestOffer.Requested;
        var hint = offer switch
        {
            SeasonRequestOffer.Request => "web.detail.missing.requestHint",
            SeasonRequestOffer.Follow => "web.detail.missing.notifyHint",
            SeasonRequestOffer.Unfollow => "web.detail.missing.stopNotifyHint",
            _ => null,
        };
        if (hint != null) ToolTipService.SetToolTip(button, AppStrings.Get(hint,
            new Dictionary<string, object?> { ["season"] = SeriesSeasonTitle(season) }));
        return button;
    }

    private async Task RefreshSeriesRequestStateAsync(SeriesScreen screen)
    {
        if (_navigationCts is not { } visit || screen.Selected is not { } season) return;
        _seriesRequestRead?.Cancel();
        _seriesRequestRead?.Dispose();
        var read = CancellationTokenSource.CreateLinkedTokenSource(visit.Token);
        _seriesRequestRead = read;
        var token = read.Token;
        var api = App.Services.GetRequiredService<CatalogApi>();
        var context = api.CaptureContext();
        bool Current() => !token.IsCancellationRequested && ReferenceEquals(_seriesRequestRead, read)
            && ReferenceEquals(_seriesScreen, screen) && ReferenceEquals(screen.Selected, season)
            && api.IsCurrentContext(context) && ViewModel.LibraryId == screen.Library;
        screen.RequestState = null;
        try
        {
            var answer = await api.GetSeasonRequestStateAsync(season.ContentId, screen.Library, token);
            if (Current()) screen.RequestState = answer;
        }
        catch (Exception ex) when (ex is ApiException or HttpRequestException or OperationCanceledException) { }
        finally
        {
            if (Current()) RefreshRealizedSeriesCards();
        }
    }

    private async Task ChangeSeriesRequestAsync(SeriesScreen screen, Season season, SeasonRequestOffer offer)
    {
        if (_navigationCts is not { } visit || !ReferenceEquals(screen, _seriesScreen)
            || !ReferenceEquals(season, screen.Selected) || screen.RequestState is not { } state
            || offer != SeriesEpisodeNavigation.RequestOffer(state, season.ContentId, season.SeasonNumber, screen.RefusedRequests)) return;
        var requests = App.Services.GetRequiredService<RequestsApi>();
        var api = App.Services.GetRequiredService<SiloApiClient>();
        var identity = requests.CaptureIdentityContext();
        var key = (identity, screen.Id);
        if (!SeriesWrites.TryAdd(key, season.ContentId)) return;
        _seriesPendingOffer = offer;
        _seriesPendingRequestLabel = offer == SeasonRequestOffer.Request ? "web.detail.missing.requesting"
            : offer == SeasonRequestOffer.Follow ? "web.detail.missing.notifyMe" : "web.detail.missing.notifying";
        RefreshRealizedSeriesCards();
        try
        {
            if (offer == SeasonRequestOffer.Request)
            {
                await requests.CreateCatalogSeasonRequestAsync(state.Request, identity, visit.Token);
                _seriesPendingRequestLabel = "web.detail.missing.requested";
            }
            else if (offer is SeasonRequestOffer.Follow or SeasonRequestOffer.Unfollow && state.TmdbId is int tmdbId)
                await requests.SetCatalogSeasonFollowAsync(season.ContentId, tmdbId, offer == SeasonRequestOffer.Follow, identity, visit.Token);
        }
        catch (ApiException ex) when (ex.StatusCode == 409) { }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (offer == SeasonRequestOffer.Request && ex is ApiException refusal && SeriesEpisodeNavigation.IsRequestRefusal(refusal.StatusCode))
                screen.RefusedRequests.Add(SeriesEpisodeNavigation.RequestKey(season.ContentId, state.Request));
            if (ReferenceEquals(_seriesScreen, screen) && _navigationCts != null && api.IsCurrentIdentityContext(identity))
                App.Services.GetRequiredService<ToastService>().Error(ex, MediaItemCardActions.Problem(ex));
        }
        finally
        {
            // State is only cached for the visible season. Any other season starts a fresh read when opened.
            if (ReferenceEquals(_seriesScreen, screen) && _navigationCts != null && api.IsCurrentIdentityContext(identity))
                await RefreshSeriesRequestStateAsync(screen);
            SeriesWrites.TryRemove(key, out _);
            _seriesPendingRequestLabel = null;
            if (ReferenceEquals(_seriesScreen, screen) && _navigationCts != null) RefreshRealizedSeriesCards();
        }
    }

    private void StartSeriesDayWatch(SeriesScreen screen)
    {
        if (_seriesDayTimer == null)
        {
            _seriesDayTimer = DispatcherQueue.CreateTimer();
            _seriesDayTimer.IsRepeating = false;
            _seriesDayTimer.Tick += (_, _) => _ = RefreshSeriesLocalDayAsync();
        }
        _seriesDayTimer.Stop();
        if (screen.Unavailable.Count == 0) return;
        var localNow = DateTimeOffset.Now;
        var next = localNow.Date.AddDays(1);
        _seriesDayTimer.Interval = new DateTimeOffset(next, TimeZoneInfo.Local.GetUtcOffset(next)) - localNow;
        _seriesDayTimer.Start();
    }

    private async Task RefreshSeriesLocalDayAsync()
    {
        if (_seriesScreen is not { } screen || _navigationCts is not { } visit) return;
        try
        {
            if (screen.Today != DateOnly.FromDateTime(DateTime.Today))
            {
                await MergeSeriesRailAsync(screen, () => ReferenceEquals(screen, _seriesScreen)
                    && ReferenceEquals(visit, _navigationCts), visit.Token, align: false);
                if (ReferenceEquals(screen, _seriesScreen) && ReferenceEquals(visit, _navigationCts)
                    && screen.Cards.Any(card => card.Kind is SeriesEpisodeKind.Missing or SeriesEpisodeKind.MissingStack))
                    await RefreshSeriesRequestStateAsync(screen);
            }
            if (ReferenceEquals(screen, _seriesScreen) && ReferenceEquals(visit, _navigationCts)) StartSeriesDayWatch(screen);
        }
        catch (OperationCanceledException) { }
    }

    private void RefreshRealizedSeriesCards()
    {
        if (_seriesRepeater == null) return;
        _seriesRepeater.ItemsSource = null;
        RenderSeriesNavigation();
    }
}
