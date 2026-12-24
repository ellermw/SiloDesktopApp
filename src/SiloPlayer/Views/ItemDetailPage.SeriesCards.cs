using System.Collections.Concurrent;
using CommunityToolkit.Mvvm.Messaging;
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
    private sealed record SeriesRequestWrite(string SeasonId, SeasonRequestOffer Offer, string Label);
    private sealed record SeriesRequestChanged(ApiIdentityContext Owner, string Series, bool Settled, string? RefusedBody = null);
    private static readonly ConcurrentDictionary<(ApiIdentityContext Owner, string Series), SeriesRequestWrite> SeriesWrites = new();
    private CancellationTokenSource? _seriesRequestRead;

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
        result.GotFocus += (_, args) =>
        {
            // Tab can scroll a card into view without a navigation key reaching the rail.
            if (args.OriginalSource is not Button { FocusState: FocusState.Keyboard }
                || _seriesKeyboardFocusEpisode == episode.ContentId) return;
            var target = ViewModel.Item is { Type: "episode" } item ? item.ContentId : SeriesRailPlayTarget(screen);
            if (screen.Rail.CardIndex(card.Key) != screen.Rail.CardIndex(target)) screen.Browsed = true;
        };
        result.Loaded += (_, _) =>
        {
            if (_seriesFocusKey == card.Key) FocusSeriesCard(result);
            else if (card.Kind == SeriesEpisodeKind.Playable && _seriesKeyboardFocusEpisode == episode.ContentId)
                RestoreSeriesCardFocus(result, episode.ContentId);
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
            Name = "SeriesEpisodeWatchedCheck", Width = 18, Height = 18, CornerRadius = new CornerRadius(9),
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
        var artworkLayout = new Grid();
        artworkLayout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        if (stack)
        {
            artworkLayout.RowDefinitions.Add(new() { Height = new GridLength(8) });
            foreach (var depth in new[] { 2, 1 })
            {
                var inset = _seriesEpisodeWidth * .04 * depth;
                var layer = new Border
                {
                    Margin = new Thickness(inset, 6 * depth, inset, depth == 1 ? 4 : 0), CornerRadius = new CornerRadius(12),
                    BorderThickness = new Thickness(1), BorderBrush = amber, Background = SeriesBrush("SurfaceBrush"),
                    Opacity = depth == 1 ? .75 : .5, IsHitTestVisible = false,
                };
                Grid.SetRowSpan(layer, 2);
                artworkLayout.Children.Add(layer);
            }
        }
        artworkLayout.Children.Add(aspect);
        var image = new Image { Stretch = Stretch.UniformToFill, Opacity = upcoming ? .25 : .4 };
        var blur = new Image { Stretch = Stretch.UniformToFill, Opacity = upcoming ? .13 : .22 };
        var still = new Grid { Children = { blur, image } };
        var border = new Border
        {
            CornerRadius = new CornerRadius(12), Background = SeriesBrush("CardBackgroundBrush"),
            BorderThickness = upcoming ? new Thickness(0) : new Thickness(2), BorderBrush = amber,
            Child = still,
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

        var byAirDate = EpisodeLabels.UsesAirDate(screen.Series?.EpisodeLabels ?? ViewModel.Item?.EpisodeLabels);
        var start = byAirDate ? card.EarliestAiring ?? episode : episode;
        var end = byAirDate ? card.LatestAiring ?? card.Last : card.Last;
        var firstDate = FormatDetailDate(start.AirDate);
        var lastDate = FormatDetailDate(end.AirDate);
        var day = SeriesEpisodeNavigation.AirDay(episode.AirDate);
        var sameDay = firstDate == lastDate;
        var dateArgs = new Dictionary<string, object?> { ["date"] = firstDate, ["first"] = firstDate, ["last"] = lastDate };
        var dateKey = upcoming ? day == screen.Today ? "web.detail.upcoming.airsToday" : "web.detail.upcoming.airs"
            : stack && !sameDay ? "web.detail.missing.stackAired" : "web.detail.missing.aired";
        var countArgs = new Dictionary<string, object?> { ["count"] = card.Run?.Count ?? 1 };
        var foreground = upcoming ? SeriesBrush("AccentForegroundBrush") : new SolidColorBrush(Microsoft.UI.Colors.Black);
        var pill = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8), Padding = new Thickness(12, 4, 12, 4), CornerRadius = new CornerRadius(16),
            Background = upcoming ? SeriesBrush("AccentBrush") : new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 245, 158, 11)),
            MaxWidth = Math.Max(120, _seriesEpisodeWidth - 20),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 6,
                Children =
                {
                    new FontIcon { FontSize = 13, Glyph = upcoming ? "\uE787" : "\uE946", Foreground = foreground },
                    new TextBlock { FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = foreground,
                        Text = stack ? AppStrings.Get("web.detail.missing.stackCount", countArgs) : AppStrings.Get(dateKey, dateArgs),
                        MaxWidth = Math.Max(90, _seriesEpisodeWidth - 70), TextTrimming = TextTrimming.CharacterEllipsis },
                },
            },
        };
        if (stack)
        {
            var date = new Grid { HorizontalAlignment = HorizontalAlignment.Center };
            date.Children.Add(new Border { Background = SeriesBrush("AppBackgroundBrush"), Opacity = .8, CornerRadius = new CornerRadius(12) });
            date.Children.Add(new TextBlock { Text = AppStrings.Get(dateKey, dateArgs), Margin = new Thickness(8, 2, 8, 2), FontSize = 11 });
            var badges = new StackPanel { Spacing = 4, Children = { pill, date },
                VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
            var expand = new Button { Name = "SeriesMissingStackStill", Content = badges, Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch,
                Style = (Style)Application.Current.Resources["GhostButtonStyle"] };
            expand.Click += (_, _) => _ = ToggleMissingStackAsync(screen, card);
            still.Children.Add(expand);
            still.SizeChanged += (_, args) =>
            {
                badges.VerticalAlignment = args.NewSize.Width <= 224 ? VerticalAlignment.Top : VerticalAlignment.Center;
                date.Visibility = args.NewSize.Width <= 224 ? Visibility.Collapsed : Visibility.Visible;
            };
        }
        else
        {
            still.Children.Add(pill);
            if (!upcoming) still.SizeChanged += (_, args) => pill.VerticalAlignment = args.NewSize.Width <= 224
                ? VerticalAlignment.Top : VerticalAlignment.Center;
        }
        if (!upcoming && CreateSeriesRequestChip(screen) is { } requestChip) still.Children.Add(requestChip);
        var leading = SeriesEpisodeCode(episode) ?? "";
        var range = new Dictionary<string, object?> { ["first"] = SeriesEpisodeCode(start), ["last"] = SeriesEpisodeCode(end) };
        var title = stack
            ? byAirDate
                ? sameDay ? (string?)range["first"] ?? firstDate : AppStrings.Get("web.detail.missing.stackDateRange", range)
                : $"\u200E{leading}–E{card.Last.EpisodeNumber:00}\u200E"
            : string.IsNullOrWhiteSpace(episode.Title) ? leading : $"\u200E{leading}\u200E · {episode.Title}";
        var summary = new StackPanel { Spacing = 4, Margin = new Thickness(0, 8, 0, 0) };
        summary.Children.Add(new TextBlock
        {
            Text = title, FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            FontStyle = upcoming ? Windows.UI.Text.FontStyle.Italic : Windows.UI.Text.FontStyle.Normal,
            Foreground = SeriesBrush(upcoming ? "SecondaryTextBrush" : "PrimaryTextBrush"),
            MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis,
        });
        var details = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        details.Children.Add(new Border { BorderThickness = new Thickness(1), BorderBrush = upcoming ? SeriesBrush("AccentBrush") : amber,
            CornerRadius = new CornerRadius(3), Padding = new Thickness(5, 1, 5, 1), VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { FontSize = 10, FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                Text = AppStrings.Get(upcoming ? "web.detail.upcoming.tag" : "web.detail.missing.tag").ToUpper(AppStrings.FormatCulture),
                Foreground = upcoming ? SeriesBrush("AccentBrush") : amber } });
        if (upcoming && day is { } air && air > screen.Today)
        {
            var days = air.DayNumber - screen.Today.DayNumber;
            details.Children.Add(new TextBlock { FontSize = 12, Foreground = SeriesBrush("SecondaryTextBrush"),
                Text = days == 1 ? AppStrings.Get("web.detail.upcoming.tomorrow")
                    : AppStrings.Get("web.detail.upcoming.inDays", new Dictionary<string, object?> { ["count"] = days }) });
        }
        summary.Children.Add(details);
        if (card.Run is { Count: > 0 } run && (stack || ReferenceEquals(episode, run[0]) || ReferenceEquals(episode, run[^1])))
        {
            var button = SeriesButton(stack ? "web.detail.missing.showAll" : "web.detail.missing.fold",
                () => _ = ToggleMissingStackAsync(screen, card), text: false);
            button.Name = "SeriesMissingStackToggle";
            button.Style = (Style)Application.Current.Resources["GhostButtonStyle"];
            button.Padding = new Thickness(0);
            button.MinHeight = 20;
            button.BorderThickness = new Thickness(0);
            var key = stack ? "web.detail.missing.showAll" : "web.detail.missing.fold";
            var linkText = new TextBlock { FontSize = 12 };
            Localized.SetText(linkText, key);
            Localized.SetName(button, key);
            button.Content = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 4,
                Children = { linkText, new FontIcon { FontSize = 10, Glyph = stack ? "\uE70D" : "\uE70E" } },
            };
            details.Children.Add(button);
        }
        var result = new StackPanel { Name = upcoming ? "SeriesUpcomingEpisode" : stack ? "SeriesMissingStack" : "SeriesMissingEpisode" };
        result.Children.Add(artworkLayout);
        result.Children.Add(summary);
        var labelArgs = new Dictionary<string, object?>(range) { ["date"] = firstDate, ["title"] = title, ["count"] = card.Run?.Count ?? 1 };
        var label = AppStrings.Get(upcoming ? "web.detail.upcoming.cardLabel" : !stack ? "web.detail.missing.cardLabel"
            : byAirDate && sameDay ? "web.detail.missing.stackLabelOneDay" : "web.detail.missing.stackLabel", labelArgs);
        AutomationProperties.SetName(result, label);
        if (stack && still.Children.OfType<Button>().FirstOrDefault() is { } stackButton) AutomationProperties.SetName(stackButton, label);
        CancellationTokenSource? artwork = null;
        result.Loaded += (_, _) =>
        {
            if (_navigationCts is not { } owner || !ReferenceEquals(_seriesScreen, screen)) return;
            artwork?.Cancel();
            artwork?.Dispose();
            artwork = CancellationTokenSource.CreateLinkedTokenSource(owner.Token);
            _ = LoadUnavailableSeriesArtAsync(screen, episode, image, blur, artwork.Token);
        };
        result.Unloaded += (_, _) => { artwork?.Cancel(); artwork?.Dispose(); artwork = null; };
        return result;
    }

    private async Task LoadUnavailableSeriesArtAsync(SeriesScreen screen, Episode episode, Image image, Image blur,
        CancellationToken token)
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
                Task<(BitmapImage Image, BitmapImage? Blur)?> read;
                if (poster)
                {
                    var id = season != null && url == season.PosterUrl ? season.ContentId : screen.Id;
                    var visitToken = _navigationCts?.Token ?? token;
                    read = screen.UnavailablePosters.Get(id, resolved, () => ReadUnavailableArtAsync(id, resolved, poster: true, visitToken));
                }
                else read = ReadUnavailableArtAsync(episode.ContentId, resolved, poster: false, token);
                var art = await read.WaitAsync(token);
                if (!Current()) return;
                if (art == null) continue;
                image.Stretch = poster ? Stretch.Uniform : Stretch.UniformToFill;
                image.Source = art.Value.Image;
                blur.Source = art.Value.Blur;
                return;
            }
            catch (OperationCanceledException) { return; }
            catch { /* Try the next artwork offered by the catalog. */ }
        }
    }

    private static async Task<(BitmapImage Image, BitmapImage? Blur)?> ReadUnavailableArtAsync(string id, Uri uri, bool poster,
        CancellationToken token)
    {
        var bytes = await App.Services.GetRequiredService<ImageService>().GetImageAsync(id,
            poster ? "poster" : "still", uri.AbsoluteUri, App.Services.GetRequiredService<HttpClient>(), token);
        if (bytes is not { Length: > 0 }) return null;
        var grey = await ArtworkEffects.TransformAsync(bytes, blur: false, token);
        var bitmap = new BitmapImage { DecodePixelWidth = 480 };
        using var stream = new MemoryStream(grey);
        await bitmap.SetSourceAsync(stream.AsRandomAccessStream());
        if (!poster) return (bitmap, null);
        var softened = await ArtworkEffects.BlurEpisodeStillAsync(grey, token);
        var blurred = new BitmapImage { DecodePixelWidth = 480 };
        using var blurStream = new MemoryStream(softened);
        await blurred.SetSourceAsync(blurStream.AsRandomAccessStream());
        return (bitmap, blurred);
    }

    private async Task ToggleMissingStackAsync(SeriesScreen screen, SeriesEpisodeCard card)
    {
        if (_navigationCts is not { } visit || card.Run is not { Count: > 0 } run
            || !ReferenceEquals(screen, _seriesScreen)) return;
        var season = screen.Selected;
        var key = $"stack:{run[0].ContentId}";
        if (!screen.Unfolded.Add(key)) screen.Unfolded.Remove(key);
        var destination = screen.Unfolded.Contains(key) ? run[0].ContentId : key;
        screen.Browsed = true;
        try
        {
            await MergeSeriesRailAsync(screen, () => ReferenceEquals(screen, _seriesScreen)
                && ReferenceEquals(season, screen.Selected) && ReferenceEquals(visit, _navigationCts), visit.Token, align: false);
            if (!ReferenceEquals(visit, _navigationCts) || !ReferenceEquals(season, screen.Selected)) return;
            _seriesRevealKey = _seriesFocusKey = destination;
            screen.Page = screen.Rail.PageFor(destination);
            RenderSeriesNavigation();
        }
        catch (OperationCanceledException) { }
    }

    private void FocusSeriesCard(FrameworkElement card)
    {
        if (FindSeriesCardButton(card, button => button.Name is "SeriesMissingStackStill" or "SeriesMissingStackToggle") is { } toggle)
        {
            toggle.Focus(FocusState.Programmatic);
            _seriesFocusKey = null;
        }
    }

    private static Button? FindSeriesCardButton(DependencyObject node, Func<Button, bool> match)
    {
        if (node is Button button && match(button)) return button;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(node); index++)
            if (FindSeriesCardButton(VisualTreeHelper.GetChild(node, index), match) is { } found) return found;
        return null;
    }

    private void RestoreSeriesCardFocus(UIElement card, string? episodeId)
    {
        if (episodeId == null || episodeId != _seriesKeyboardFocusEpisode) return;
        var target = _seriesKeyboardFocusAction < 0 ? null
            : FindSeriesCardButton(card, button => SeriesCardActionIndex(button) == _seriesKeyboardFocusAction);
        target ??= FindSeriesCardButton(card, button => Equals(button.Tag, episodeId));
        if (target?.Focus(FocusState.Keyboard) == true) _seriesKeyboardFocusEpisode = null;
    }

    private Button? CreateSeriesRequestChip(SeriesScreen screen)
    {
        if (screen.Selected is not { } season) return null;
        var requests = App.Services.GetRequiredService<RequestsApi>();
        var owner = requests.CaptureIdentityContext();
        var busy = SeriesWrites.TryGetValue((owner, screen.Id), out var sendingFor);
        var pending = sendingFor?.SeasonId == season.ContentId ? sendingFor : null;
        var offer = pending?.Offer ?? SeriesEpisodeNavigation.RequestOffer(screen.RequestState,
            season.ContentId, season.SeasonNumber, screen.RefusedRequests);
        if (pending == null && (busy || offer == SeasonRequestOffer.None)) return null;
        var key = pending?.Label ?? (offer switch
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
        var detailLibrary = ViewModel.LibraryId;
        bool Current() => !token.IsCancellationRequested && ReferenceEquals(_seriesRequestRead, read)
            && ReferenceEquals(_seriesScreen, screen) && ReferenceEquals(screen.Selected, season)
            && api.IsCurrentContext(context) && ViewModel.LibraryId == detailLibrary;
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
        var label = offer == SeasonRequestOffer.Request ? "web.detail.missing.requesting"
            : offer == SeasonRequestOffer.Follow ? "web.detail.missing.notifyMe" : "web.detail.missing.notifying";
        if (!SeriesWrites.TryAdd(key, new(season.ContentId, offer, label))) return;
        WeakReferenceMessenger.Default.Send(new SeriesRequestChanged(identity, screen.Id, Settled: false));
        string? refusedBody = null;
        try
        {
            if (offer == SeasonRequestOffer.Request)
            {
                await requests.CreateCatalogSeasonRequestAsync(state.Request, identity, CancellationToken.None);
            }
            else if (offer is SeasonRequestOffer.Follow or SeasonRequestOffer.Unfollow && state.TmdbId is int tmdbId)
                await requests.SetCatalogSeasonFollowAsync(season.ContentId, tmdbId, offer == SeasonRequestOffer.Follow, identity, CancellationToken.None);
        }
        catch (ApiException ex) when (ex.StatusCode == 409) { }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (offer == SeasonRequestOffer.Request && ex is ApiException refusal && SeriesEpisodeNavigation.IsRequestRefusal(refusal.StatusCode))
            {
                refusedBody = SeriesEpisodeNavigation.RequestKey(season.ContentId, state.Request);
                screen.RefusedRequests.Add(refusedBody);
            }
            if (ReferenceEquals(_seriesScreen, screen) && ReferenceEquals(_navigationCts, visit)
                && !visit.IsCancellationRequested && api.IsCurrentIdentityContext(identity))
                App.Services.GetRequiredService<ToastService>().Error(ex, MediaItemCardActions.Problem(ex));
        }
        finally
        {
            // State is only cached for the visible season. Any other season starts a fresh read when opened.
            SeriesWrites.TryRemove(key, out _);
            WeakReferenceMessenger.Default.Send(new SeriesRequestChanged(identity, screen.Id, Settled: true, refusedBody));
        }
    }

    private void OnSeriesRequestChanged(SeriesRequestChanged change)
        => DispatcherQueue.TryEnqueue(() =>
        {
            if (_seriesScreen is not { } screen || screen.Id != change.Series
                || _navigationCts is not { IsCancellationRequested: false }
                || !App.Services.GetRequiredService<SiloApiClient>().IsCurrentIdentityContext(change.Owner)) return;
            if (change.RefusedBody != null) screen.RefusedRequests.Add(change.RefusedBody);
            if (change.Settled && screen.Rail.HasMissingEpisodes) _ = RefreshSeriesRequestStateAsync(screen);
            else RefreshRealizedSeriesCards();
        });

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
                    && screen.Rail.HasMissingEpisodes)
                    await RefreshSeriesRequestStateAsync(screen);
            }
            if (ReferenceEquals(screen, _seriesScreen) && ReferenceEquals(visit, _navigationCts)) StartSeriesDayWatch(screen);
        }
        catch (OperationCanceledException) { }
    }

    private void RefreshRealizedSeriesCards()
    {
        if (_seriesRepeater == null) return;
        // Let RenderSeriesNavigation capture keyboard focus before replacing the slice.
        _renderedSeriesCards = null;
        RenderSeriesNavigation();
    }
}
