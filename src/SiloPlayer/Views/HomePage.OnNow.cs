using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SiloPlayer.Controls;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.HomeOnNow;
using SiloPlayer.Core.Services.Tv;

namespace SiloPlayer.Views;

// The On Now rows of the profile's Home (official #7062): laid among the sections where the server places them.
public sealed partial class HomePage
{
    private HomeOnNowHomeRows? _onNow;
    private IDisposable? _tvSubscription;
    private bool _onNowAttached;

    // No rows, and no request, in a build that cannot play a channel.
    private void InitializeOnNow()
    {
        if (App.Services.GetService<HomeOnNowStore>() is not { } store) return;
        _onNow = new HomeOnNowHomeRows(store, () => _settings.Load(), settings => _ = SaveBannerHintAsync(settings),
            () => App.Services.GetService<ILiveChannelPlayer>() != null);
    }

    private IReadOnlyList<HomeOnNowFeed> OnNowFeeds => _onNow?.Rows ?? [];

    private List<HomeOnNowPlaceSlot<HomeSectionWithItems, HomeOnNowFeed>> HomeSlots()
        => HomeOnNowLayout.Merge(ViewModel.Sections, section => section.Id, OnNowFeeds, feed => feed.After);

    // Official: the empty state shows only when there are no On Now rows either.
    private void UpdateEmptyHomeState()
        => EmptyHomeState.Visibility = ViewModel.HasConfiguredSections || OnNowFeeds.Count > 0 ? Visibility.Collapsed : Visibility.Visible;

    private void ActivateOnNow()
    {
        if (_onNow == null) return;
        if (!_onNowAttached)
        {
            _onNowAttached = true;
            _onNow.RowsChanged += OnNowRowsChanged;
            _onNow.Store.RowsWritten += OnNowRowsWritten;
            _onNow.Api.Client.ContextInvalidated += OnNowContextInvalidated;
            _onNow.ItemsInvalidated += OnNowItemsInvalidated;
            _eventChannel.EventReceived += OnTvEvent;
            _eventChannel.SnapshotReceived += OnTvSnapshot;
            LiveChannelFindings.Changed += OnNowFindingChanged;
        }
        _ = RunOnNowAsync(_onNow.ActivateAsync());
        foreach (var row in SectionsPanel.Children.OfType<HomeOnNowRow>()) row.SetActive(true);
    }

    private void DeactivateOnNow()
    {
        if (_onNow == null || !_onNowAttached) return;
        _onNowAttached = false;
        _onNow.RowsChanged -= OnNowRowsChanged;
        _onNow.Store.RowsWritten -= OnNowRowsWritten;
        _onNow.Api.Client.ContextInvalidated -= OnNowContextInvalidated;
        _onNow.ItemsInvalidated -= OnNowItemsInvalidated;
        _eventChannel.EventReceived -= OnTvEvent;
        _eventChannel.SnapshotReceived -= OnTvSnapshot;
        LiveChannelFindings.Changed -= OnNowFindingChanged;
        _tvSubscription?.Dispose();
        _tvSubscription = null;
        foreach (var row in SectionsPanel.Children.OfType<HomeOnNowRow>()) row.SetActive(false);
    }

    private void OnNowRowsWritten() => DispatcherQueue.TryEnqueue(() =>
    {
        if (_onNowAttached && _onNow != null) _ = RunOnNowAsync(_onNow.ActivateAsync());
    });

    private void OnNowContextInvalidated() => DispatcherQueue.TryEnqueue(() =>
    {
        if (_onNowAttached && _onNow is { OwnerCurrent: false }) _ = RunOnNowAsync(_onNow.ActivateAsync());
    });

    private Task RefreshOnNowAsync() => _onNowAttached && _onNow != null
        ? RunOnNowAsync(_onNow.ReloadAsync()) : Task.CompletedTask;

    private async Task RunOnNowAsync(Task work)
    {
        try
        {
            await work;
            // Only a profile that may watch Live TV listens for its changes.
            if (_onNowAttached && _onNow is { Live: true, OwnerCurrent: true }) _tvSubscription ??= _eventChannel.Subscribe("tv");
            else
            {
                _tvSubscription?.Dispose();
                _tvSubscription = null;
            }
        }
        catch (Exception ex) { LocalLog.AppendException("home_error.txt", ex, "on_now"); }
    }

    private void OnNowRowsChanged()
    {
        // While the layout is loading, the render that follows it places these rows.
        if (!_pageActive || !_contentBuilt || _isRefreshingLayout || _renderedSurfaceGeneration != ViewModel.SurfaceGeneration) return;
        ReconcileRows(refreshSections: false);
        UpdateEmptyHomeState();
    }

    private void OnNowItemsInvalidated()
    {
        foreach (var row in SectionsPanel.Children.OfType<HomeOnNowRow>()) row.Evaluate();
    }

    private void OnTvEvent(string channel, string eventName, JsonElement data) => QueueTvFrame(channel, eventName, data);
    private void OnTvSnapshot(string channel, JsonElement data) => QueueTvFrame(channel, null, data);

    private void QueueTvFrame(string channel, string? eventName, JsonElement data)
    {
        if (!string.Equals(channel, "tv", StringComparison.Ordinal)) return;
        var copy = data.Clone();
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_onNowAttached && _onNow != null) _ = RunOnNowAsync(_onNow.HandleTvAsync(eventName, copy));
        });
    }

    private void OnNowFindingChanged(string channelId)
        => DispatcherQueue.TryEnqueue(() =>
        {
            foreach (var row in SectionsPanel.Children.OfType<HomeOnNowRow>()) row.Rebind();
        });

    private HomeOnNowRow CreateOnNowRow(HomeOnNowFeed feed)
    {
        var row = new HomeOnNowRow(_onNow!, feed);
        row.Resize(ActualWidth);
        return row;
    }

    private void RetireOnNowRows()
    {
        foreach (var row in SectionsPanel.Children.OfType<HomeOnNowRow>()) row.Retire();
    }
}
