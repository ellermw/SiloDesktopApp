using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Converters;
using SiloPlayer.Core.Models.Requests;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.Views;

namespace SiloPlayer.Controls;

public static class ExternalTitleCard
{
    private static Brush Brush(string key) => (Brush)Application.Current.Resources[key];
    public static Border StatusBadge(string label, bool overlay = false, Func<string>? display = null)
    {
        var primary = label == "Available"; var destructive = label == "Failed";
        var secondary = label is "Approved" or "Processing" or "Partially available";
        var foreground = primary ? "AccentForegroundBrush" : destructive ? "DestructiveForegroundBrush" : label is "Declined" or "Cancelled" or "Unavailable" ? "SecondaryTextBrush" : "PrimaryTextBrush";
        return new Border { Padding = new Thickness(8, 2, 8, 2), CornerRadius = new CornerRadius(10), HorizontalAlignment = HorizontalAlignment.Left,
            BorderThickness = new Thickness(1), BorderBrush = primary || destructive || secondary ? new SolidColorBrush(Microsoft.UI.Colors.Transparent) : Brush("BorderBrush"),
            Background = primary ? Brush("AccentBrush") : destructive ? Brush("DestructiveFillBrush") : secondary ? Brush("SecondaryBackgroundBrush") : overlay ? Brush("AppBackgroundBrush") : new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Child = MediaItemCardActions.BindText(new TextBlock { Text = label, FontSize = 12, LineHeight = 16, LineStackingStrategy = LineStackingStrategy.BlockLineHeight, FontWeight = FontWeights.Medium, Foreground = Brush(foreground), TextTrimming = TextTrimming.CharacterEllipsis }, "Text", element => element.Text = display?.Invoke() ?? label) };
    }

    public static Grid Build(RequestMediaResult item, double width, Func<Task>? request = null,
        Func<Task>? watchlist = null, bool removeOnly = false, string? statusCaption = null, bool attention = false, string? statusBadge = null,
        bool watchlistCard = false, Action? statusSearchAction = null, Func<string>? captionText = null, Func<string>? badgeText = null,
        SiloPlayer.Core.Api.RequestDiscoveryOwner? discoveryOwner = null, Func<bool>? isCurrentPresentation = null, string? detailLine = null)
    {
        var api = App.Services.GetService<SiloPlayer.Core.Api.RequestsApi>();
        var owner = discoveryOwner ?? api?.CaptureDiscoveryOwner();
        bool CanDiscover() => isCurrentPresentation?.Invoke() != false &&
            (api == null || owner is { } context && api.IsCurrentDiscoveryOwner(context) && api.DiscoveryAllowed);
        var card = new Grid { Width = width, RowSpacing = 0 };
        card.RowDefinitions.Add(new RowDefinition { Height = new GridLength(width * 1.5) });
        card.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        card.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var artworkWidth = Math.Max(0, width - 2);
        var artworkHeight = Math.Max(0, width * 1.5 - 2);
        var dim = attention || (!watchlistCard && !item.Request.Requestable);
        var image = new Image { FlowDirection = FlowDirection.LeftToRight, Width = artworkWidth, Height = artworkHeight, Stretch = Stretch.UniformToFill };
        if (item.PosterUrl is { } url)
            image.Source = (ImageSource)new UrlToImageSourceConverter().Convert(url, typeof(ImageSource), dim ? "request-dim" : null!, "");
        var poster = new Grid { Width = artworkWidth, Height = artworkHeight };
        poster.Background = Brush("CardBackgroundBrush"); poster.Children.Add(image);
        var fallback = new DefaultArtwork { MediaType = item.MediaType, Dim = dim };
        fallback.Visibility = image.Source == null ? Visibility.Visible : Visibility.Collapsed;
        image.Loaded += (_, _) => { fallback.Visibility = image.Source == null ? Visibility.Visible : Visibility.Collapsed; _ = fallback.ObserveConvertedImageAsync(image); };
        image.ImageOpened += (_, _) => fallback.Visibility = Visibility.Collapsed;
        image.ImageFailed += (_, _) => { image.Source = null; fallback.Visibility = Visibility.Visible; };
        poster.Children.Insert(0, fallback);
        poster.Children.Add(new Border { Height = 96, VerticalAlignment = VerticalAlignment.Bottom, IsHitTestVisible = false,
            Background = new LinearGradientBrush { StartPoint = new Windows.Foundation.Point(0, 1), EndPoint = new Windows.Foundation.Point(0, 0),
                GradientStops = { new GradientStop { Offset = 0, Color = Microsoft.UI.ColorHelper.FromArgb(126, 0, 0, 0) },
                    new GradientStop { Offset = 1, Color = Microsoft.UI.ColorHelper.FromArgb(0, 0, 0, 0) } } } });
        card.Children.Add(new Border { CornerRadius = new CornerRadius(16), BorderBrush = AlphaBrush("BorderBrush", .65), BorderThickness = new Thickness(1), Child = poster });
        void ClipPoster()
        {
            var visual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(poster);
            var geometry = visual.Compositor.CreateRoundedRectangleGeometry();
            geometry.Size = new System.Numerics.Vector2((float)poster.ActualWidth, (float)poster.ActualHeight);
            geometry.CornerRadius = new System.Numerics.Vector2(15);
            visual.Clip = visual.Compositor.CreateGeometricClip(geometry);
        }
        poster.Loaded += (_, _) => ClipPoster(); poster.SizeChanged += (_, _) => { if (poster.IsLoaded) ClipPoster(); };
        var title = new TextBlock { Text = item.Title, FontSize = 14, FontWeight = FontWeights.SemiBold, LineHeight = 21, LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            TextTrimming = TextTrimming.CharacterEllipsis, CharacterSpacing = -25, Margin = new Thickness(4, 12, 4, 0) };
        Grid.SetRow(title, 1); card.Children.Add(title);
        var meta = string.Join(" · ", new[] { item.MediaType == "series" ? "Series" : "Movie", item.YearText }.Where(s => s.Length > 0)).ToUpperInvariant();
        var caption = new StackPanel { Margin = new Thickness(4, 4, 4, 0), Spacing = 6,
            Visibility = Visibility.Visible };
        caption.Children.Add(MediaItemCardActions.BindText(new TextBlock { Text = meta, FontSize = 11, FontWeight = FontWeights.Medium, LineHeight = 16.5, LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            CharacterSpacing = 140, Foreground = Brush("SecondaryTextBrush"), TextTrimming = TextTrimming.CharacterEllipsis }, "Text", element => element.Text = SiloPlayer.Core.Localization.AppStrings.Uppercase(string.Join(" · ", new[] { SiloPlayer.Core.Localization.AppStrings.Get(item.MediaType == "series" ? "web.requests.toAdd.series" : "web.requests.toAdd.movie"), item.YearText }.Where(value => value.Length > 0)))));
        if (statusCaption != null)
        {
            var statusText = new TextBlock { FontSize = 12, LineHeight = 18,
                Foreground = attention ? Brush("WarningBrush") : Brush("SecondaryTextBrush"), TextTrimming = TextTrimming.CharacterEllipsis };
            var statusRun = new Run { Text = statusCaption };
            statusText.Inlines.Add(statusRun);
            MediaItemCardActions.BindText(statusText, "Caption", _ => statusRun.Text = captionText?.Invoke() ?? statusCaption);
            if (statusSearchAction != null)
            {
                statusText.Inlines.Add(new Run { Text = " · " });
                var find = new Hyperlink { Foreground = statusText.Foreground, FontWeight = FontWeights.Medium };
                var findRun = new Run { Text = "Find it" };
                find.Inlines.Add(findRun);
                SiloPlayer.Services.AppLocalization.Register(statusText, () => findRun.Text = SiloPlayer.Core.Localization.AppStrings.Get("web.library.watchlist.findIt", fallback: "Find it"));
                find.Click += (_, _) => { if (CanDiscover()) statusSearchAction(); };
                statusText.Inlines.Add(find);
            }
            caption.Children.Add(statusText);
        }
        Grid.SetRow(caption, 2); card.Children.Add(caption);
        // One muted line under the caption, such as a person's roles (official RequestPosterCard detail). It has its own
        // row below the card's hit target, so its tooltip gives the full text.
        if (!string.IsNullOrEmpty(detailLine))
        {
            var detail = new TextBlock { Text = detailLine, FontSize = 12, FontWeight = FontWeights.Medium, LineHeight = 18, LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                Foreground = Brush("SecondaryTextBrush"), TextTrimming = TextTrimming.CharacterEllipsis, TextReadingOrder = TextReadingOrder.DetectFromContent,
                Margin = new Thickness(4, 4, 4, 0) };
            ToolTipService.SetToolTip(detail, detailLine);
            card.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(detail, 3); card.Children.Add(detail);
        }
        var navigation = App.Services.GetRequiredService<NavigationService>();
        var open = new Button { Tag = new RequestDetailNavigation(item.MediaType, item.TmdbId),
            Style = (Style)Application.Current.Resources["PosterHitTargetButtonStyle"],
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch };
        MediaItemCardActions.BindText(open, "Name", element => AutomationProperties.SetName(element, SiloPlayer.Core.Localization.AppStrings.Get("web.item.menu.viewDetails") + " · " + item.Title));
        open.Click += (_, _) => { if (CanDiscover()) navigation.Navigate<RequestDetailPage>((RequestDetailNavigation)open.Tag); };
        Grid.SetRowSpan(open, statusSearchAction == null ? 3 : 2); card.Children.Add(open);
        if (item.LibraryContentId is { Length: > 0 } libraryId)
        {
            var chip = new Button { Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4,
                Children = { WebUiIcon.Create("library", 12, strokeThickness: 2.4), SiloPlayer.Controls.MediaItemCardActions.Localize(new TextBlock { Text = "LIBRARY", FontSize = 10, FontWeight = FontWeights.SemiBold, CharacterSpacing = 140 }, text: "web.library.page.titleFallback") } },
                Margin = new Thickness(8), Padding = new Thickness(10, 4, 10, 4),
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
            RoundedBadge.SetRadius(chip, 999);
            // A card too narrow for the word keeps the library icon; the chip's accessible name stays.
            if (width < 104) ((StackPanel)chip.Content).Children.RemoveAt(1);
            // The narrowest posters also carry a bookmark and a request button, so the chip is a small round mark.
            if (width < 72) { chip.Height = 20; chip.MinHeight = 0; chip.MinWidth = 0; chip.Padding = new Thickness(4, 0, 4, 0); chip.Margin = new Thickness(2); }
            MediaItemCardActions.BindText(chip, "Name", element => AutomationProperties.SetName(element, SiloPlayer.Core.Localization.AppStrings.Get("web.requests.hub.openInLibraryFor", new Dictionary<string, object?> { ["title"] = item.Title })));
            chip.Click += (_, _) => { if (isCurrentPresentation?.Invoke() != false) navigation.Navigate<ItemDetailPage>(libraryId); };
            card.Children.Add(chip);
        }
        var state = item.Request.Status.Length > 0 || item.Request.State?.Length > 0 || item.Availability == "available";
        var overlayService = App.Services.GetService<CardOverlayService>();
        var overlayPrefs = overlayService?.GetPrefs();
        var showWatchlistBadge = overlayPrefs?.TryGetValue("request_status", out var preference) == true && preference.Enabled;
        if (watchlistCard && overlayService != null && overlayPrefs != null)
        {
            var data = new OverlayData { RequestStatus = statusBadge, Year = item.Year, RatingTmdb = item.VoteAverage,
                ContentRating = (item as WatchlistTitle)?.ContentRating };
            var geometry = CardOverlayGeometry.ForPoster(artworkWidth, overlayService.Preset);
            var percent = item.Request.Download is { Phase: "queued" or "downloading" or "paused" or "stalled" or "importing" or "import_blocked" } download
                ? download.Percent : null;
            var progressVisible = showWatchlistBadge && !string.IsNullOrWhiteSpace(statusBadge) && percent != null;
            if (progressVisible)
            {
                var progress = new ProgressBar { Value = Math.Clamp(percent!.Value, 0, 100), Minimum = 0, Maximum = 100,
                    Height = 4, MinHeight = 4, VerticalAlignment = VerticalAlignment.Bottom,
                    IsHitTestVisible = false, Foreground = Brush("AccentBrush"), Background = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(76, 255, 255, 255)) };
                MediaItemCardActions.Localize(progress, name: "web.requests.download.progress");
                poster.Children.Add(progress);
            }
            var hosts = CardBadgeHosts.Create(poster, geometry, progressVisible ? 8 : 0);
            var badges = CardBadgeHosts.ForData(data, overlayService, geometry.Scale, requestStatus: badgeText);
            if (attention)
                badges = badges.Select(badge => badge.OverlayId == "request_status" && badge.Config.AccentColor is null
                    ? badge with { Config = badge.Config with { AccentColor = "#f59e0b" } } : badge).ToList();
            hosts.Show(badges);
        }
        if (!watchlistCard && (state || !item.Request.Requestable || statusBadge != null))
        {
            var label = RequestViewerPolicy.Label(item.Request.Status, null, item.Request.State, item.Availability);
            if (!state) label = RequestViewerPolicy.Reason(item.Request.Reason);
            if (statusBadge != null) label = statusBadge;
            var badge = StatusBadge(label, overlay: true, display: badgeText ?? (() => state ? MediaItemCardActions.RequestStatus(item.Request.Status, state: item.Request.State, availability: item.Availability) : MediaItemCardActions.RequestReason(item.Request.Reason))); badge.Margin = new Thickness(8);
            badge.HorizontalAlignment = watchlistCard ? HorizontalAlignment.Left : HorizontalAlignment.Right; badge.VerticalAlignment = VerticalAlignment.Top;
            if (watchlistCard)
            {
                badge.Padding = new Thickness(8, 0, 8, 0);
                badge.BorderThickness = new Thickness(1);
                badge.Background = attention ? new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(100, 245, 158, 11)) : new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(178, 0, 0, 0));
                if (badge.Child is TextBlock text) { text.Text = label.ToUpperInvariant(); text.FontSize = 11; text.Foreground = new SolidColorBrush(Microsoft.UI.Colors.White); }
            }
            var linked = item.LibraryContentId is { Length: > 0 };
            // Beside the library chip where both fit; a narrow card has no room for two, so the badge goes under it.
            var below = linked && width - 88 < 72;
            var edge = width < 72 ? 2 : 8;
            // Under the chip's margin and button: 8 + 32, or 2 + 20 on the narrowest posters.
            badge.Margin = new Thickness(edge, below ? width < 72 ? 24 : 44 : edge, edge, edge);
            badge.MaxWidth = Math.Max(0, width - (linked && !below ? 88 : 2 * edge));
            card.Children.Add(badge);
        }
        var actions = new List<(Button Button, Func<bool> Pending)>();
        var hovered = false;
        void UpdateReveal()
        {
            foreach (var action in actions)
            {
                var revealed = hovered || action.Pending() || action.Button.FocusState != FocusState.Unfocused;
                action.Button.Opacity = revealed ? 1 : 0;
                action.Button.IsHitTestVisible = revealed;
            }
        }
        if (request != null && CanDiscover() && api?.SubmissionAllowed != false && item.Request.Requestable)
        {
            var pending = false;
            // A poster too narrow for the word keeps the plus, in the corner the bookmark leaves free: centred it
            // would lie over the chip and the status badge. The accessible name is unchanged.
            var iconOnly = width < 110;
            var side = width < 72 ? 20 : 32;
            var button = new Button { Height = iconOnly ? side : 36, MinHeight = 0, Padding = new Thickness(iconOnly ? 0 : 14, 0, iconOnly ? 0 : 14, 0),
                Style = (Style)Application.Current.Resources["AccentButtonStyle"], HorizontalAlignment = iconOnly ? HorizontalAlignment.Left : HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center, Opacity = 0 };
            if (iconOnly)
            {
                button.Width = side; button.MinWidth = 0;
                button.VerticalAlignment = VerticalAlignment.Bottom;
                button.Margin = new Thickness(width < 72 ? 2 : 6);
            }
            RoundedBadge.SetRadius(button, 999);
            object NormalContent() => iconOnly ? WebUiIcon.Create("plus", width < 72 ? 12 : 14, Brush("AccentForegroundBrush"), 2.5) : new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6,
                Children = { WebUiIcon.Create("plus", 14, Brush("AccentForegroundBrush"), 2.5), SiloPlayer.Controls.MediaItemCardActions.Localize(new TextBlock { Text = "Request", FontSize = 12, FontWeight = FontWeights.SemiBold }, text: "web.requests.request") } };
            button.Content = NormalContent(); MediaItemCardActions.BindText(button, "Name", element => AutomationProperties.SetName(element, SiloPlayer.Core.Localization.AppStrings.Get("web.requests.card.requestTitle", new Dictionary<string, object?> { ["title"] = item.Title })));
            button.Click += async (_, _) => { if (pending || !CanDiscover()) return; pending = true; button.IsEnabled = false;
                MediaItemCardActions.BindText(button, "Name", element => AutomationProperties.SetName(element, SiloPlayer.Core.Localization.AppStrings.Get("web.requests.card.sendingFor", new Dictionary<string, object?> { ["title"] = item.Title })));
                button.Content = iconOnly ? new ProgressRing { IsActive = true, Width = 14, Height = 14, MinWidth = 0, MinHeight = 0 }
                    : new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { new ProgressRing { IsActive = true, Width = 14, Height = 14 }, SiloPlayer.Controls.MediaItemCardActions.Localize(new TextBlock { Text = "Sending", FontSize = 12, FontWeight = FontWeights.SemiBold }, text: "web.requests.card.sending") } }; UpdateReveal();
                try { await request(); }
                catch (Exception ex) { App.Services.GetRequiredService<ToastService>().Error(ex, SiloPlayer.Controls.MediaItemCardActions.Problem(ex)); }
                finally { pending = false; button.IsEnabled = true; button.Content = NormalContent(); MediaItemCardActions.BindText(button, "Name", element => AutomationProperties.SetName(element, SiloPlayer.Core.Localization.AppStrings.Get("web.requests.card.requestTitle", new Dictionary<string, object?> { ["title"] = item.Title }))); UpdateReveal(); } };
            actions.Add((button, () => pending)); card.Children.Add(button);
        }
        if (watchlist != null && CanDiscover())
        {
            var pending = false;
            var button = new Button { Width = 32, Height = 32, MinWidth = 0, MinHeight = 0, Padding = new Thickness(0), CornerRadius = new CornerRadius(10),
                Margin = new Thickness(10), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Opacity = 0,
                Background = AlphaBrush("AppBackgroundBrush", .8), BorderBrush = AlphaBrush("BorderBrush", .2), BorderThickness = new Thickness(1) };
            void UpdateBookmark() { var wide = width >= 96 && (card.XamlRoot == null || card.XamlRoot.Size.Width >= 640);
                button.Width = button.Height = wide ? 32 : 24; button.Margin = new Thickness(wide ? 10 : width < 72 ? 2 : 6);
                button.Content = WebUiIcon.Create(item.InWatchlist == true || removeOnly ? "bookmark-check" : "bookmark", wide ? 16 : 12,
                item.InWatchlist == true || removeOnly ? Brush("AccentTextBrush") : Brush("PrimaryTextBrush"));
                ToolTipService.SetToolTip(button, SiloPlayer.Core.Localization.AppStrings.Get(item.InWatchlist == true || removeOnly ? "web.requests.card.onWatchlist" : "web.requests.card.addToWatchlist"));
                MediaItemCardActions.BindText(button, "Name", element => AutomationProperties.SetName(element, SiloPlayer.Core.Localization.AppStrings.Get(item.InWatchlist == true || removeOnly ? "web.requests.card.removeFromWatchlist" : "web.requests.card.addToWatchlistFor", new Dictionary<string, object?> { ["title"] = item.Title }))); }
            UpdateBookmark();
            AppLocalization.Register(button, UpdateBookmark);
            XamlRoot? observedRoot = null;
            void RootChanged(XamlRoot _, XamlRootChangedEventArgs __) => UpdateBookmark();
            card.Loaded += (_, _) => { if (observedRoot != null) observedRoot.Changed -= RootChanged; observedRoot = card.XamlRoot; if (observedRoot != null) observedRoot.Changed += RootChanged; UpdateBookmark(); };
            card.Unloaded += (_, _) => { if (observedRoot != null) observedRoot.Changed -= RootChanged; observedRoot = null; };
            button.Click += async (_, _) => { if (pending || !CanDiscover()) return; pending = true; button.IsEnabled = false; UpdateReveal();
                try { await watchlist(); UpdateBookmark(); } catch (Exception ex) { App.Services.GetRequiredService<ToastService>().Error(ex, SiloPlayer.Controls.MediaItemCardActions.Problem(ex)); }
                finally { pending = false; button.IsEnabled = true; UpdateReveal(); } };
            actions.Add((button, () => pending)); card.Children.Add(button);
        }
        foreach (var action in actions) { action.Button.GotFocus += (_, _) => UpdateReveal(); action.Button.LostFocus += (_, _) => UpdateReveal(); }
        card.PointerEntered += (_, _) => { hovered = true; UpdateReveal(); };
        card.PointerExited += (_, _) => { hovered = false; UpdateReveal(); };
        UpdateReveal();
        return card;
    }

    private static Brush AlphaBrush(string key, double opacity)
    {
        var color = ((SolidColorBrush)Brush(key)).Color;
        color.A = (byte)Math.Round(color.A * opacity);
        return new SolidColorBrush(color);
    }
}
