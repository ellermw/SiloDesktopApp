using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;
using SiloPlayer.Services;
using SiloPlayer.Views.Dialogs;

namespace SiloPlayer.Views;

public sealed partial class ItemDetailPage
{
    private sealed record EpisodeOrderSummaryRead(string SeriesId, ApiRequestContext Owner, CancellationToken Visit,
        bool Available, AdminEpisodeOrder? Order = null);

    private EpisodeOrderSummaryRead? _episodeOrder;

    private bool HasEpisodeOrder(MediaItemDetail item)
        => _episodeOrder is { Available: true } read && item.Type == "series" && read.SeriesId == item.ContentId
            && IsActiveDetail(item.ContentId, read.Visit)
            && App.Services.GetService<SiloApiClient>()?.IsCurrentContext(read.Owner) == true
            && AuthorizationPolicy.CanCurateMetadata(App.Services.GetRequiredService<AuthService>());

    private bool IsEpisodeOrderPending(MediaItemDetail item)
        => App.Services.GetService<EpisodeOrderActivity>()?.IsPending(
            App.Services.GetRequiredService<SiloApiClient>().CaptureIdentityContext(), item.ContentId) == true;

    private void StartEpisodeOrderSummary(MediaItemDetail item, CancellationToken visit)
    {
        _episodeOrder = null;
        RenderEpisodeOrderSummary();
        if (item.Type != "series" || App.Services.GetService<EpisodeOrderApi>() is not { } api
            || App.Services.GetService<EpisodeOrderActivity>() is not { } activity
            || App.Services.GetService<SiloApiClient>() is not { } client) return;

        void RefreshForContext() => DispatcherQueue.TryEnqueue(() =>
        {
            if (!IsActiveDetail(item.ContentId, visit)) return;
            _episodeOrder = null;
            RenderEpisodeOrderSummary();
            BuildMoreFlyout();
            _ = ReadEpisodeOrderSummaryAsync(api, client, item, visit);
        });
        void ActivityChanged(ApiIdentityContext owner, string seriesId, bool orderChanged)
        {
            if (!IsActiveDetail(item.ContentId, visit) || seriesId != item.ContentId || !client.IsCurrentIdentityContext(owner)) return;
            RenderEpisodeOrderSummary();
            BuildMoreFlyout();
            if (orderChanged) _ = ReadEpisodeOrderSummaryAsync(api, client, item, visit);
        }

        client.ContextInvalidated += RefreshForContext;
        activity.Changed += ActivityChanged;
        visit.Register(() =>
        {
            client.ContextInvalidated -= RefreshForContext;
            activity.Changed -= ActivityChanged;
        });
        _ = ReadEpisodeOrderSummaryAsync(api, client, item, visit);
    }

    private async Task ReadEpisodeOrderSummaryAsync(EpisodeOrderApi api, SiloApiClient client, MediaItemDetail item, CancellationToken visit)
    {
        if (!AuthorizationPolicy.CanCurateMetadata(App.Services.GetRequiredService<AuthService>())) return;
        var owner = client.CaptureContext();
        var read = new EpisodeOrderSummaryRead(item.ContentId, owner, visit, Available: false);
        var previous = HasEpisodeOrder(item) ? _episodeOrder?.Order : null;
        _episodeOrder = read;
        AdminEpisodeOrder? order;
        try { order = (await api.GetEpisodeOrderAsync(owner, item.ContentId, false, visit))?.Body; }
        catch (OperationCanceledException) when (visit.IsCancellationRequested || !client.IsCurrentContext(owner)) { return; }
        catch (Exception) { order = previous; } // An error cannot establish support for this visit.
        if (!ReferenceEquals(_episodeOrder, read) || !IsActiveDetail(item.ContentId, visit) || !client.IsCurrentContext(owner)) return;
        _episodeOrder = read with { Available = order != null, Order = order };
        RenderEpisodeOrderSummary();
        BuildMoreFlyout();
    }

    private void RenderEpisodeOrderSummary()
    {
        var item = ViewModel.Item;
        if (item == null || !HasEpisodeOrder(item) || _episodeOrder?.Order is not { } order
            || ViewModel.SeasonsLoadFailed || ViewModel.Seasons.Count == 0)
        {
            EpisodeOrderSummaryHost.Visibility = Visibility.Collapsed;
            EpisodeOrderSummaryHost.Content = null;
            return;
        }
        var muted = (Brush)Application.Current.Resources["SecondaryTextBrush"];
        var text = new TextBlock
        {
            Text = AppStrings.Get("web.item.episodeOrder.summary", new Dictionary<string, object?>
            {
                ["summary"] = EpisodeOrderText.EpisodeOrderSummary(order),
            }),
            TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = muted,
        };
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        var icon = WebUiIcon.Create("info", 14, muted);
        icon.VerticalAlignment = VerticalAlignment.Top;
        icon.Margin = new Thickness(0, 2, 0, 0);
        row.Children.Add(icon);
        var content = new WrapPanel { HorizontalSpacing = 6, VerticalSpacing = 3 };
        content.Children.Add(text);
        if (IsEpisodeOrderPending(item))
        {
            var pending = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
            pending.Children.Add(new ProgressRing { Width = 13, Height = 13, IsActive = true });
            pending.Children.Add(new TextBlock { Text = AppStrings.Get("web.item.episodeOrder.renumbering"), FontSize = 12, Foreground = muted });
            AutomationProperties.SetLiveSetting(pending, AutomationLiveSetting.Polite);
            content.Children.Add(pending);
        }
        else
        {
            var change = new HyperlinkButton { Content = AppStrings.Get("web.item.episodeOrder.change"), FontSize = 12,
                Padding = new Thickness(2, 0, 2, 0), MinHeight = 0, VerticalAlignment = VerticalAlignment.Center };
            change.Click += async (_, _) => await ShowEpisodeOrderAsync(item);
            content.Children.Add(change);
        }
        Grid.SetColumn(content, 1);
        row.Children.Add(content);
        var seriesNavigation = _seriesScreen == null ? null : _seriesNavigationPanel;
        var section = seriesNavigation ?? (ViewModel.Seasons.Count == 1 ? EpisodesSection : SeasonsSection);
        if (!section.Children.Contains(EpisodeOrderSummaryHost))
        {
            if (EpisodeOrderSummaryHost.Parent is Panel parent) parent.Children.Remove(EpisodeOrderSummaryHost);
            var railIndex = seriesNavigation != null && _seriesRail != null ? section.Children.IndexOf(_seriesRail) : -1;
            section.Children.Insert(railIndex >= 0 ? railIndex : section.Children.Count, EpisodeOrderSummaryHost);
        }
        EpisodeOrderSummaryHost.Content = row;
        EpisodeOrderSummaryHost.Visibility = Visibility.Visible;
        App.Services.GetService<AccessibilityService>()?.ApplySaved(row);
    }

    private async Task ShowEpisodeOrderAsync(MediaItemDetail item)
    {
        if (!HasEpisodeOrder(item) || IsEpisodeOrderPending(item) || XamlRoot is not { } root) return;
        var navigation = _navigationCts;
        if (navigation == null) return;
        var visit = navigation.Token;
        var watch = _serverMetadataWatch;

        async Task RefreshSeriesAsync()
        {
            if (!IsActiveDetail(item.ContentId, visit)) return;
            var api = App.Services.GetRequiredService<MediaMaintenanceApi>();
            var toast = App.Services.GetRequiredService<ToastService>();
            if (await MetadataRefreshFlow.StartAsync(api, toast, item.ContentId, "quick") is { } start)
                await FollowMetadataRefreshAsync(item, "quick", start, watch);
        }

        void Unsupported()
        {
            if (!IsActiveDetail(item.ContentId, visit) || _episodeOrder is not { } read) return;
            _episodeOrder = read with { Available = false, Order = null };
            RenderEpisodeOrderSummary();
            BuildMoreFlyout();
        }

        var dialog = new EpisodeOrderDialog(item.ContentId, item.Title, visit, RefreshSeriesAsync, Unsupported) { XamlRoot = root };
        await dialog.ShowAsync();
    }
}
