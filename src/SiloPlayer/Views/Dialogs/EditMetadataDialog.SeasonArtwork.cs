using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;

namespace SiloPlayer.Views.Dialogs;

public sealed partial class EditMetadataDialog
{
    private sealed class ArtworkChild
    {
        public MediaItemDetail? Detail;
        public bool Loading, Failed;
    }

    private bool CanWriteArtworkLocks => CurrentOwner && !WritePending && _inlineSeasonPicker?.WritePending != true
        && _resetCapability?.ImageSlotLocks == true;

    private static string ArtworkLoadFailed() =>
        AppStrings.Get("web.admin.metadata.loadFailed", fallback: "This title could not be loaded.");

    private static string ArtworkSlotStatus(string? source, int count = 0)
    {
        var state = string.IsNullOrWhiteSpace(source) ? AppStrings.Get("web.admin.metadata.artwork.none", fallback: "None")
            : AppStrings.Get("web.item.images.current", fallback: "Current");
        return count == 0 ? state : state + " · " + count.ToString("N0", AppStrings.FormatCulture);
    }

    private void ReflowSeasonArtwork(bool sideBySide)
    {
        var horizontal = CanBrowseArtwork && !sideBySide;
        _artworkSlotScroll!.HorizontalScrollBarVisibility = horizontal ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        _artworkSlotScroll.VerticalScrollBarVisibility = sideBySide ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        _artworkSideBySide = sideBySide;
        // A first bound that always fits; FitArtworkRail then gives the list the room the laid-out rail really has.
        _artworkSlotScroll.MaxHeight = sideBySide && _root.Height > 150 ? _root.Height - 145 : double.PositiveInfinity;
        FitArtworkRail();
        _artworkSlotScroll.Padding = sideBySide ? new Thickness(0, 0, 10, 0)
            : horizontal ? new Thickness(0, 0, 0, 10) : new Thickness(0);
        var direction = horizontal ? Orientation.Horizontal : Orientation.Vertical;
        _artworkSlotGroups!.Orientation = direction;
        SetSlotOrientation(_primaryArtworkSlots!);
        var button = _artworkLockAllButton!;
        var index = sideBySide ? _artworkRail!.Children.Count - 1 : 0;
        if (_artworkRail!.Children.IndexOf(button) != index)
        {
            _artworkRail.Children.Remove(button);
            _artworkRail.Children.Insert(index, button);
        }
        if (_artworkSeasonRail == null) return;
        _artworkSeasonRail.Orientation = direction;
        foreach (var section in _artworkSeasonRail.Children.OfType<StackPanel>())
            if (section.Children.OfType<StackPanel>().FirstOrDefault() is { } group) SetSlotOrientation(group);

        void SetSlotOrientation(StackPanel group)
        {
            group.Orientation = direction;
            foreach (var card in group.Children.OfType<FrameworkElement>())
                card.Width = horizontal ? 222 : double.NaN;
        }
    }

    private bool _artworkSideBySide;

    /// <summary>
    /// Side by side, the slot list fills its column (official aside: the list is <c>flex-1 overflow-y-auto</c> and Lock all stays under it): it takes
    /// the body's height less what is above it and the rows under it, so it scrolls only when the column is full and leaves no unused room.
    /// </summary>
    private void FitArtworkRail()
    {
        if (!_artworkSideBySide || _artworkSlotScroll is not { IsLoaded: true, ActualHeight: > 0 } list || _artworkRail == null || _scroll.ActualHeight <= 150) return;
        var top = list.TransformToVisual(_scroll).TransformPoint(new Windows.Foundation.Point(0, 0)).Y + _scroll.VerticalOffset;
        var after = _artworkRail.Children.OfType<FrameworkElement>().SkipWhile(child => !ReferenceEquals(child, list)).Skip(1)
            .Where(child => child.Visibility == Visibility.Visible).Sum(child => child.ActualHeight + _artworkRail.Spacing);
        var room = Math.Floor(_scroll.ActualHeight - _scroll.Padding.Bottom - top - after - 2);
        if (room >= 120 && Math.Abs(list.MaxHeight - room) > .5) list.MaxHeight = room;
    }

    private TextBlock ArtworkSectionHeading(string key, string fallback) => new()
    {
        Text = AppStrings.Uppercase(AppStrings.Get(key, fallback: fallback)), FontSize = 11,
        FontWeight = FontWeights.SemiBold, Foreground = Brush("SecondaryTextBrush"), TextWrapping = TextWrapping.Wrap,
    };

    private async Task LoadArtworkSeasonsAsync()
    {
        if (_artworkSeasonRail == null || _artworkSeasonNotice == null || _artworkSeasonsLoading || _artworkSeasonsLoaded || !CurrentOwner) return;
        _artworkSeasonsLoading = true;
        _artworkSeasonNotice.Child = new ProgressRing { IsActive = true, Width = 24, Height = 24, HorizontalAlignment = HorizontalAlignment.Left };
        _artworkSeasonNotice.Visibility = Visibility.Visible;
        try
        {
            var seasons = await GetWorkspaceSeasonsAsync();
            if (!CurrentOwner) return;
            _artworkSeasonRail.Children.Clear();
            _artworkSeasonNotice.Visibility = Visibility.Collapsed;
            _artworkSeasonNotice.Child = null;
            _artworkSeasonsLoaded = true;
            if (seasons.Count == 0) return;
            foreach (var season in seasons) _artworkChildren.TryAdd(season.ContentId, new());
            foreach (var slot in ItemArtworkUpload.SlotsFor("season"))
            {
                var poster = slot == "poster";
                var section = new StackPanel { Spacing = 6 };
                section.Children.Add(ArtworkSectionHeading(poster ? "web.admin.metadata.artwork.seasonPosters" : "web.admin.metadata.artwork.seasonBackdrops",
                    poster ? "Season posters" : "Season backdrops"));
                Panel group;
                if (CanBrowseArtwork) group = new StackPanel { Spacing = 6 };
                else
                {
                    var cards = new WrapPanel { HorizontalSpacing = 12, VerticalSpacing = 12 };
                    cards.SizeChanged += (_, _) =>
                    {
                        if (cards.ActualWidth <= 0) return;
                        var columns = Math.Max(1, Math.Floor((cards.ActualWidth + 12) / (poster ? 177 : 252)));
                        var width = Math.Floor((cards.ActualWidth - 12 * (columns - 1)) / columns);
                        foreach (var card in cards.Children.OfType<Border>()) card.Width = width;
                    };
                    group = cards;
                }
                foreach (var season in seasons) group.Children.Add(BuildSeasonArtworkSlot(season, slot));
                section.Children.Add(group);
                _artworkSeasonRail.Children.Add(section);
            }
            ReflowArtwork();
            _workspaceArtworkRefresh?.Invoke();
            await Task.WhenAll(seasons.Select(season => LoadArtworkChildAsync(season.ContentId, "season")));
        }
        catch (OperationCanceledException) when (!CurrentOwner) { }
        catch (Exception)
        {
            if (!CurrentOwner) return;
            _artworkSeasonsLoaded = false;
            _seasonSlotRefreshers.Clear();
            _artworkSeasonRail.Children.Clear();
            _artworkSeasonNotice.Child = ArtworkRetry(LoadArtworkSeasonsAsync);
            _artworkSeasonNotice.Visibility = Visibility.Visible;
        }
        finally { _artworkSeasonsLoading = false; }
    }

    private Border BuildSeasonArtworkSlot(Season season, string slot)
    {
        var poster = slot == "poster";
        var tag = season.ContentId + "-" + slot;
        var slotName = ArtworkSlotName(slot);
        var child = _artworkChildren[season.ContentId];
        var field = ItemArtworkUpload.SlotLock(slot);
        var title = new TextBlock { Text = season.Title, TextWrapping = TextWrapping.Wrap, FontSize = 12, FontWeight = FontWeights.Medium };
        var state = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 11, Foreground = Brush("SecondaryTextBrush") };
        var image = new Image { Stretch = Stretch.UniformToFill };
        var placeholder = WebUiIcon.Create("image", 16, Brush("SecondaryTextBrush"));
        placeholder.HorizontalAlignment = HorizontalAlignment.Center;
        placeholder.VerticalAlignment = VerticalAlignment.Center;
        var picture = new Border
        {
            CornerRadius = new CornerRadius(4), Background = Brush("MutedBrush"),
            Child = new Grid { Children = { placeholder, image } },
        };
        var toggle = NestedArtworkLock("lock-" + tag, season.Title + " " + slotName,
            locked => SetChildArtworkLockAsync(season.ContentId, "season", field, locked));
        var row = new Grid { ColumnSpacing = 4 };
        row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        Grid.SetColumn(toggle, 1);
        row.Children.Add(toggle);
        var content = new StackPanel { Spacing = 6, Children = { row } };
        var card = new Border { Tag = "artwork-card-" + tag, Child = content, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
            VerticalAlignment = VerticalAlignment.Top, Padding = new Thickness(CanBrowseArtwork ? 3 : 8), Background = Brush("SurfaceRaisedBrush") };
        Button? preview = null;
        if (CanBrowseArtwork)
        {
            picture.Width = poster ? 38 : 64;
            picture.Height = poster ? 57 : 36;
            var body = new Grid { ColumnSpacing = 8 };
            body.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            body.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            var copy = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { title, state } };
            Grid.SetColumn(copy, 1);
            body.Children.Add(picture);
            body.Children.Add(copy);
            preview = new Button
            {
                Tag = "artwork-" + tag, Content = body, Padding = new Thickness(5), HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, Style = (Style)Application.Current.Resources["GhostButtonStyle"],
            };
            AutomationProperties.SetName(preview, season.Title + " " + slotName);
            preview.Click += (_, _) =>
            {
                card.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
                SelectArtworkTarget(season.ContentId, slot, preview);
            };
            row.Children.Add(preview);
        }
        else
        {
            row.Children.Add(title);
            title.VerticalAlignment = VerticalAlignment.Center;
            content.Children.Add(picture);
            picture.SizeChanged += (_, _) =>
            {
                if (picture.ActualWidth > 0) picture.Height = Math.Floor(picture.ActualWidth * (poster ? 1.5 : 9d / 16));
            };
            ((Grid)picture.Child).Children.Add(state);
            state.HorizontalAlignment = HorizontalAlignment.Center;
            state.VerticalAlignment = VerticalAlignment.Bottom;
        }
        var retry = WorkspaceButton("web.admin.metadata.retry", "Try again", "retry-" + tag);
        ToolTipService.SetToolTip(retry, ArtworkLoadFailed());
        retry.Click += async (_, _) => await LoadArtworkChildAsync(season.ContentId, "season");
        content.Children.Add(retry);
        _seasonSlotRefreshers.Add(() =>
        {
            var detail = child.Detail;
            var source = poster ? (detail == null ? season.PosterUrl : detail.PosterUrl) : detail?.BackdropUrl;
            SetArtworkSource(image, source);
            placeholder.Visibility = string.IsNullOrEmpty(source) ? Visibility.Visible : Visibility.Collapsed;
            state.Text = preview == null ? ArtworkSlotStatus(source) : slotName + " · " + ArtworkSlotStatus(source);
            state.Visibility = preview != null || string.IsNullOrEmpty(source) ? Visibility.Visible : Visibility.Collapsed;
            var selected = _artworkSeasonTarget == (season.ContentId, slot);
            var locked = RefreshNestedArtworkLock(toggle, child, season.ContentId, field);
            card.BorderBrush = Brush(selected ? "AccentBrush" : locked ? "WarningBrush" : "BorderBrush");
            if (preview != null)
            {
                preview.IsEnabled = CurrentOwner && !WritePending && _inlineSeasonPicker?.WritePending != true;
                AutomationProperties.SetItemStatus(preview, selected ? AppStrings.Get("web.item.images.selected", fallback: "Selected") : "");
            }
            retry.Visibility = child.Failed ? Visibility.Visible : Visibility.Collapsed;
            retry.IsEnabled = !child.Loading;
        });
        return card;
    }

    private ToggleButton NestedArtworkLock(string tag, string name, Func<bool, Task> change, bool still = false)
    {
        var toggle = new ToggleButton
        {
            Tag = tag, Width = 32, Height = 32, MinHeight = 0, MinWidth = 0, Padding = new Thickness(6),
            VerticalAlignment = VerticalAlignment.Center, Style = (Style)Application.Current.Resources["GhostToggleButtonStyle"],
        };
        AutomationProperties.SetName(toggle, still ? AppStrings.Get("web.admin.metadata.lock.still", fallback: "Lock still")
            : AppStrings.Get("web.admin.metadata.lock.slot", new Dictionary<string, object?> { ["name"] = name }, $"Lock {name}"));
        async void ToggleLock(object sender, RoutedEventArgs args)
        {
            if (!_renderingArtworkLocks) await change(toggle.IsChecked == true);
        }
        toggle.Checked += ToggleLock;
        toggle.Unchecked += ToggleLock;
        return toggle;
    }

    private bool RefreshNestedArtworkLock(ToggleButton toggle, ArtworkChild child, string id, int field, bool still = false)
    {
        var inherited = AllArtworkLocked || child.Detail?.LockedFields.Contains(ItemArtworkUpload.AllImagesLock) == true;
        var locked = inherited || child.Detail?.LockedFields.Contains(field) == true;
        _renderingArtworkLocks = true;
        try { toggle.IsChecked = locked; }
        finally { _renderingArtworkLocks = false; }
        toggle.IsEnabled = CanWriteArtworkLocks && !inherited && child.Detail != null && !child.Loading && !child.Failed
            && !_api.PendingWrites.IsPending(_identityOwner, id);
        var foreground = Brush(locked ? "WarningBrush" : "SecondaryTextBrush");
        var icon = WebUiIcon.Create(locked ? "lock-keyhole" : "lock-keyhole-open", 14, foreground);
        var showLabel = locked && (still || !CanBrowseArtwork);
        toggle.Width = showLabel ? double.NaN : 32;
        toggle.Content = showLabel
            ? new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children =
            {
                icon, new TextBlock { Text = AppStrings.Get("web.admin.metadata.lock.locked", fallback: "Locked"), FontSize = 10, Foreground = foreground },
            }}
            : icon;
        ToolTipService.SetToolTip(toggle, inherited
            ? AppStrings.Get("web.admin.metadata.lock.inheritedHint", fallback: "Locked by “Lock all artwork”")
            : still
                ? locked ? AppStrings.Get("web.admin.metadata.lock.stillLockedHint", fallback: "Locked: refreshes keep this still. Click to unlock.")
                    : AppStrings.Get("web.admin.metadata.lock.stillUnlockedHint", fallback: "Unlocked: a refresh may replace this still. Click to lock.")
                : locked ? AppStrings.Get("web.admin.metadata.lock.lockedHint", fallback: "Locked: refreshes keep this image. Click to unlock.")
                    : AppStrings.Get("web.admin.metadata.lock.unlockedHint", fallback: "Unlocked: a refresh may replace this image. Click to lock."));
        return locked;
    }

    private StackPanel ArtworkRetry(Func<Task> retryAction)
    {
        var retry = WorkspaceButton("web.admin.metadata.retry", "Try again", "retry-artwork");
        retry.Click += async (_, _) => await retryAction();
        return new StackPanel { Spacing = 6, Children = { new TextBlock { Text = ArtworkLoadFailed(), TextWrapping = TextWrapping.Wrap }, retry } };
    }

    private async Task<MediaItemDetail> ReadWorkspaceChildAsync(string id, string type, CancellationToken ct)
    {
        var detail = await App.Services.GetRequiredService<CatalogApi>().GetItemDetailAsync(_identityOwner, id, ct);
        if (detail.ContentId != id || detail.Type != type || detail.SeriesId != _item.ContentId)
            throw new InvalidOperationException(ArtworkLoadFailed());
        return detail;
    }

    private async Task LoadArtworkChildAsync(string id, string type)
    {
        var child = _artworkChildren[id];
        if (child.Loading || !CurrentOwner) return;
        var previous = child.Detail;
        child.Loading = true;
        RefreshArtworkChild(id, type);
        try
        {
            await _artworkReads.WaitAsync(_lifetime.Token);
            try
            {
                var context = _api.CaptureContext();
                using var read = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                read.CancelAfter(TimeSpan.FromSeconds(30));
                var detail = await _api.PendingWrites.WaitForIdleAsync(_identityOwner, id, read.Token)
                    ?? await ReadWorkspaceChildAsync(id, type, read.Token);
                if (!CurrentOwner) return;
                if (!_api.IsCurrentContext(context)) throw new OperationCanceledException();
                // An editor may have published newer detail while this read was in flight.
                if (ReferenceEquals(child.Detail, previous))
                {
                    child.Detail = detail;
                    child.Failed = false;
                }
            }
            finally { _artworkReads.Release(); }
        }
        catch (OperationCanceledException) when (!CurrentOwner) { }
        catch (Exception) { if (ReferenceEquals(child.Detail, previous)) child.Failed = true; }
        finally { child.Loading = false; if (CurrentOwner) RefreshArtworkChild(id, type); }
    }

    private void UpdateArtworkChild(MediaItemDetail detail)
    {
        if (!_artworkChildren.TryGetValue(detail.ContentId, out var child)) return;
        child.Detail = detail;
        child.Failed = false;
        _workspaceArtworkRefresh?.Invoke();
        RefreshSeasonBrowse();
    }

    private void RefreshArtworkChild(string id, string type)
    {
        if (type == "episode")
        {
            if (_refreshEpisodeRows.TryGetValue(id, out var refresh)) refresh();
            return;
        }
        _workspaceArtworkRefresh?.Invoke();
        RefreshSeasonBrowse();
        if (_artworkSeasonTarget != null && _inlineSeasonPicker == null) ShowSeasonArtworkPicker();
    }

    private void SelectArtworkTarget(string? id, string slot, Button anchor)
    {
        if (!CurrentOwner || WritePending || _inlineSeasonPicker?.WritePending == true) return;
        if (id == null && _artworkSeasonTarget == null && slot == _activeArtworkSlot
            || id != null && _artworkSeasonTarget == (id, slot)) return;
        var editor = _inlineSeasonPicker ?? this;
        void Change()
        {
            if (WritePending || _inlineSeasonPicker?.WritePending == true) return;
            editor._discardArtworkDraft?.Invoke();
            CloseInlineSeasonPicker();
            _artworkSeasonTarget = id == null ? null : (id, slot);
            if (id == null)
            {
                _artworkPickerHost!.Child = _artworkPickerPanel;
                _selectArtworkSlot?.Invoke(slot);
                _visitImages?.Invoke();
            }
            else ShowSeasonArtworkPicker();
            _workspaceArtworkRefresh?.Invoke();
            UpdateWorkspaceFooter();
        }
        if (editor._hasArtworkDraft) ConfirmDiscard(anchor, Change);
        else Change();
    }

    private void ShowSeasonArtworkPicker()
    {
        if (_artworkSeasonTarget is not { } target || _inlineSeasonPicker != null) return;
        var child = _artworkChildren[target.Id];
        if (child.Detail == null)
        {
            _artworkPickerHost!.Child = child.Failed && !child.Loading
                ? ArtworkRetry(() => LoadArtworkChildAsync(target.Id, "season"))
                : new ProgressRing { IsActive = true, Width = 24, Height = 24 };
            return;
        }
        var editor = new EditMetadataDialog(child.Detail, _api.PendingWrites.Revision, embedded: true)
        {
            _workspaceHost = this,
            _openingCapability = _resetCapability,
        };
        _inlineSeasonPicker = editor;
        editor.EnableWorkspace();
        editor._selectArtworkSlot?.Invoke(target.Slot);
        editor.ShowWorkspaceTab("artwork");
        editor._artworkPickerHost!.Child = null;
        editor._body.Children.Remove(editor._writeNotice!);
        _artworkPickerHost!.Child = new StackPanel { Spacing = 8, Children = { editor._writeNotice!, editor._artworkPickerPanel! } };
        _ = editor._startEditor!();
    }

    private void CloseInlineSeasonPicker()
    {
        if (_inlineSeasonPicker is not { } editor) return;
        _inlineSeasonPicker = null;
        editor._stopEditor!();
        _artworkPickerHost!.Child = null;
    }

    private async Task SetChildArtworkLockAsync(string id, string type, int field, bool locked)
    {
        var child = _artworkChildren[id];
        if (!CanWriteArtworkLocks || child.Loading || child.Failed || child.Detail == null || AllArtworkLocked
            || child.Detail.LockedFields.Contains(ItemArtworkUpload.AllImagesLock) || _api.PendingWrites.IsPending(_identityOwner, id))
        {
            RefreshArtworkChild(id, type);
            return;
        }
        _pending = true;
        RefreshWriteControls();
        try
        {
            var item = _item;
            MediaItemDetail? blockingParent = null;
            var refused = false;
            int[] locks = [];
            async Task<MediaItemDetail?> Preflight(CancellationToken ct)
            {
                var current = await ReadWorkspaceChildAsync(id, type, ct);
                var parent = await App.Services.GetRequiredService<CatalogApi>().GetItemDetailAsync(_identityOwner, item.ContentId, ct);
                if (parent.ContentId != item.ContentId || parent.Type != item.Type)
                    throw new InvalidOperationException(ArtworkLoadFailed());
                if (parent.LockedFields.Contains(ItemArtworkUpload.AllImagesLock)) blockingParent = parent;
                refused = blockingParent != null || current.LockedFields.Contains(ItemArtworkUpload.AllImagesLock);
                if (refused || current.LockedFields.Contains(field) == locked) return current;
                locks = ItemArtworkUpload.UpdateLocks(current.LockedFields, field, locked);
                return null;
            }
            var detail = await RunOwnedWriteAsync(ct => _api.UpdateMetadataAsync(id, new Dictionary<string, object?> { ["locked_fields"] = locks }, ct),
                id, preflight: Preflight);
            if (!CurrentOwner) return;
            if (blockingParent != null) RebaseItem(blockingParent);
            if (refused) Toast().Error(AppStrings.Get("web.admin.metadata.artwork.allLocked", fallback: "All artwork is locked."));
            if (detail != null && detail.ContentId == id && detail.Type == type && detail.SeriesId == _item.ContentId)
                UpdateArtworkChild(detail);
            else await LoadArtworkChildAsync(id, type);
        }
        catch (OperationCanceledException) when (!CurrentOwner) { }
        catch (Exception ex)
        {
            if (!CurrentOwner) return;
            Toast().Error(ex);
            await LoadArtworkChildAsync(id, type);
        }
        finally { _pending = false; if (CurrentOwner) RefreshWriteControls(); }
    }
}
