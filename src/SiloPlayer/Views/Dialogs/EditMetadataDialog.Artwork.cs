using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;

namespace SiloPlayer.Views.Dialogs;

public sealed partial class EditMetadataDialog
{
    private Grid? _artworkGrid;
    private StackPanel? _artworkRail, _artworkPickerPanel, _artworkSeasonRail;
    private bool _artworkHasPicker, _renderingArtworkLocks, _artworkSeasonsLoading;
    private string? _activeArtworkSlot;
    private Action<string>? _selectArtworkSlot;
    private Action? _attachArtworkLayout;
    private FrameworkElement? _commandResetFooter;
    private bool CanBrowseArtwork => _artworkHasPicker && (_item.Type != "episode" || _resetCapability?.EpisodeStills == true);

    private StackPanel BuildArtworkLayout(StackPanel section, bool canPickImages)
    {
        _artworkHasPicker = canPickImages;
        _artworkGrid = new Grid { ColumnSpacing = 16, RowSpacing = 12 };
        _artworkGrid.ColumnDefinitions.Add(new() { Width = new GridLength(0) });
        _artworkGrid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        _artworkGrid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _artworkGrid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _artworkRail = new StackPanel { Spacing = 8, Visibility = Visibility.Collapsed };
        _artworkPickerPanel = new StackPanel { Visibility = canPickImages ? Visibility.Visible : Visibility.Collapsed };
        _artworkGrid.Children.Add(_artworkRail);
        _artworkGrid.Children.Add(_artworkPickerPanel);
        Grid.SetColumn(_artworkPickerPanel, 1);
        _attachArtworkLayout = () =>
        {
            foreach (var child in section.Children.ToArray())
            {
                section.Children.Remove(child);
                _artworkPickerPanel.Children.Add(child);
            }
            _artworkPickerPanel.Spacing = section.Spacing;
            section.Children.Add(_artworkGrid);
        };

        var all = WorkspaceButton("web.admin.metadata.artwork.lockAll", "Lock all artwork", "lock-all");
        var canLockAll = _item.Type is "movie" or "series";
        all.Visibility = Visibility.Collapsed;
        var hint = new TextBlock { FontSize = 11, Foreground = Brush("SecondaryTextBrush"), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        all.Click += async (_, _) =>
        {
            var ownsAllLock = _item.LockedFields.Contains(ItemArtworkUpload.AllImagesLock);
            if (canLockAll || ownsAllLock) await SetArtworkLockAsync(ItemArtworkUpload.AllImagesLock, !ownsAllLock);
        };
        _artworkRail.Children.Add(all);
        _artworkRail.Children.Add(hint);

        var rows = new List<(string Slot, Button Preview, Image Image, ToggleButton Lock)>();
        foreach (var slot in ItemArtworkUpload.SlotsFor(_item.Type))
        {
            var name = ArtworkSlotName(slot);
            var image = new Image { Stretch = slot == "logo" ? Stretch.Uniform : Stretch.UniformToFill };
            var previewBody = new Grid { ColumnSpacing = 8 };
            previewBody.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            previewBody.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            previewBody.Children.Add(new Border
            {
                Child = image, Height = 40, Width = slot == "poster" ? 28 : 64,
                CornerRadius = new CornerRadius(4), Background = Brush("MutedBrush"),
            });
            var label = new TextBlock { Text = name, FontSize = 12, FontWeight = FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(label, 1);
            previewBody.Children.Add(label);
            var preview = new Button
            {
                Content = previewBody, Tag = "artwork-" + slot, Padding = new Thickness(4),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Style = (Style)Application.Current.Resources["GhostButtonStyle"],
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(preview, name);
            preview.Click += (_, _) => _selectArtworkSlot?.Invoke(slot);
            var toggle = new ToggleButton
            {
                Tag = "lock-" + slot, Width = 32, Height = 32, MinHeight = 0, MinWidth = 0,
                Padding = new Thickness(6), VerticalAlignment = VerticalAlignment.Center,
                Style = (Style)Application.Current.Resources["GhostToggleButtonStyle"],
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(toggle,
                AppStrings.Get("web.admin.metadata.lock.slot", new Dictionary<string, object?> { ["name"] = name }, $"Lock {name}"));
            async void ChangeLock(object sender, RoutedEventArgs args)
            {
                if (_renderingArtworkLocks) return;
                var locked = toggle.IsChecked == true;
                await SetArtworkLockAsync(ItemArtworkUpload.SlotLock(slot), locked);
            }
            toggle.Checked += ChangeLock;
            toggle.Unchecked += ChangeLock;
            var row = new Grid { ColumnSpacing = 4 };
            row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            row.Children.Add(preview);
            Grid.SetColumn(toggle, 1);
            row.Children.Add(toggle);
            _artworkRail.Children.Add(row);
            rows.Add((slot, preview, image, toggle));
        }
        if (_item.Type == "series")
        {
            _artworkSeasonRail = new StackPanel { Spacing = 4 };
            _artworkRail.Children.Add(_artworkSeasonRail);
        }
        _activeArtworkSlot = rows[0].Slot;
        _workspaceArtworkRefresh = () =>
        {
            if (!UsesWorkspace) return;
            var ownsAllLock = _item.LockedFields.Contains(ItemArtworkUpload.AllImagesLock);
            var allLocked = AllArtworkLocked;
            var canWriteLocks = CurrentOwner && !WritePending && _resetCapability?.ImageSlotLocks == true;
            var allKey = ownsAllLock ? "web.admin.metadata.artwork.unlockAll" : "web.admin.metadata.artwork.lockAll";
            Localized.SetContent(all, allKey);
            all.Content = AppStrings.Get(allKey, fallback: ownsAllLock ? "Unlock all artwork" : "Lock all artwork");
            all.Visibility = canLockAll || ownsAllLock ? Visibility.Visible : Visibility.Collapsed;
            all.IsEnabled = canWriteLocks;
            hint.Text = allLocked
                ? AppStrings.Get(_item.Type == "series" ? "web.admin.metadata.artwork.allLockedShow" : "web.admin.metadata.artwork.allLocked",
                    fallback: _item.Type == "series" ? "All artwork is locked, including seasons and episodes." : "All artwork is locked.")
                : "";
            hint.Visibility = allLocked ? Visibility.Visible : Visibility.Collapsed;
            _renderingArtworkLocks = true;
            try
            {
                foreach (var (slot, preview, image, toggle) in rows)
                {
                    var locked = allLocked || _item.LockedFields.Contains(ItemArtworkUpload.SlotLock(slot));
                    toggle.IsChecked = locked;
                    toggle.IsEnabled = canWriteLocks && !allLocked;
                    toggle.Content = WebUiIcon.Create(locked ? "lock-keyhole" : "lock-keyhole-open", 14, Brush(locked ? "WarningBrush" : "SecondaryTextBrush"));
                    ToolTipService.SetToolTip(toggle, AppStrings.Get(allLocked ? "web.admin.metadata.lock.inheritedHint" :
                        locked ? "web.admin.metadata.lock.lockedHint" : "web.admin.metadata.lock.unlockedHint",
                        fallback: allLocked ? "Locked by “Lock all artwork”" : locked
                            ? "Locked: refreshes keep this image. Click to unlock."
                            : "Unlocked: a refresh may replace this image. Click to lock."));
                    preview.IsEnabled = CanBrowseArtwork && !WritePending;
                    preview.BorderBrush = Brush("AccentBrush");
                    preview.BorderThickness = CanBrowseArtwork && slot == _activeArtworkSlot ? new Thickness(1) : new Thickness(0);
                    SetArtworkSource(image, slot switch
                    {
                        "poster" => _item.PosterUrl,
                        "backdrop" => _item.BackdropUrl,
                        "logo" => _item.LogoUrl,
                        _ => _item.PosterIsEpisodeStill == true ? _item.PosterUrl
                            : _item.BackdropIsEpisodeStill == true ? _item.BackdropUrl : null,
                    });
                }
            }
            finally { _renderingArtworkLocks = false; }
        };
        return section;
    }

    private bool AllArtworkLocked => _item.LockedFields.Contains(ItemArtworkUpload.AllImagesLock)
        || _workspaceHost?._item.LockedFields.Contains(ItemArtworkUpload.AllImagesLock) == true;

    private static string ArtworkSlotName(string slot) => slot switch
    {
        "poster" => AppStrings.Get("web.admin.metadata.artwork.poster", fallback: "Poster"),
        "backdrop" => AppStrings.Get("web.admin.metadata.artwork.backdrop", fallback: "Backdrop"),
        "logo" => AppStrings.Get("web.admin.metadata.artwork.logo", fallback: "Logo"),
        _ => AppStrings.Get("web.admin.metadata.artwork.still", fallback: "Still"),
    };

    private async Task SetArtworkLockAsync(int field, bool locked)
    {
        if (WritePending || !CurrentOwner || _resetCapability?.ImageSlotLocks != true
            || (field != ItemArtworkUpload.AllImagesLock && AllArtworkLocked))
        {
            _workspaceArtworkRefresh?.Invoke();
            return;
        }
        _pending = true;
        RefreshWriteControls();
        try
        {
            int[]? writtenLocks = null;
            var detail = await RunOwnedWriteAsync(async ct =>
            {
                var catalog = App.Services.GetRequiredService<CatalogApi>();
                var current = await catalog.GetItemDetailAsync(_identityOwner, _item.ContentId, ct);
                if (current.ContentId != _item.ContentId || current.Type != _item.Type)
                    throw new InvalidOperationException(AppStrings.Get("web.admin.metadata.loadFailed", fallback: "Could not load metadata"));
                if (field != ItemArtworkUpload.AllImagesLock)
                {
                    var parentLocked = false;
                    if (_workspaceHost is { } host)
                    {
                        var parent = await catalog.GetItemDetailAsync(_identityOwner, host._item.ContentId, ct);
                        parentLocked = parent.LockedFields.Contains(ItemArtworkUpload.AllImagesLock);
                    }
                    if (parentLocked || current.LockedFields.Contains(ItemArtworkUpload.AllImagesLock))
                        throw new InvalidOperationException(AppStrings.Get("web.admin.metadata.artwork.allLocked", fallback: "Artwork is locked"));
                }
                var locks = ItemArtworkUpload.UpdateLocks(current.LockedFields, field, locked);
                var saved = await _api.UpdateMetadataAsync(_item.ContentId, new Dictionary<string, object?> { ["locked_fields"] = locks }, ct);
                writtenLocks = saved?.LockedFields.ToArray() ?? locks;
            });
            if (!CurrentOwner) return;
            if (detail != null) RebaseItem(detail);
            else if (writtenLocks != null) _item.LockedFields = [.. writtenLocks];
        }
        catch (OperationCanceledException) when (!CurrentOwner) { }
        catch (Exception ex) { if (CurrentOwner) Toast().Error(ex); }
        finally { _pending = false; RefreshWriteControls(); }
    }

    private void ReflowArtwork()
    {
        if (_artworkGrid == null || !UsesWorkspace) return;
        var workspace = _workspaceTab;
        var artwork = workspace == "artwork";
        _scroll.Visibility = workspace == "seasons" ? Visibility.Collapsed : Visibility.Visible;
        _navigationScroll.Visibility = workspace == "details" ? Visibility.Visible : Visibility.Collapsed;
        _artworkRail!.Visibility = Visibility.Visible;
        if (!artwork) return;

        _root.ColumnDefinitions[0].Width = new GridLength(0);
        Grid.SetColumn(_scroll, 0);
        Grid.SetColumnSpan(_scroll, 2);
        _artworkPickerPanel!.Visibility = CanBrowseArtwork ? Visibility.Visible : Visibility.Collapsed;
        var sideBySide = CanBrowseArtwork && (EditorXamlRoot?.Size.Width ?? 1100) >= 860;
        _artworkGrid.ColumnDefinitions[0].Width = sideBySide ? new GridLength(200) : new GridLength(1, GridUnitType.Star);
        _artworkGrid.ColumnDefinitions[1].Width = sideBySide ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        Grid.SetColumn(_artworkPickerPanel, sideBySide ? 1 : 0);
        Grid.SetRow(_artworkPickerPanel, sideBySide ? 0 : 1);
    }

    private async Task LoadArtworkSeasonsAsync()
    {
        if (_artworkSeasonRail == null || _artworkSeasonsLoading || _artworkSeasonRail.Children.Count > 0 || !CurrentOwner) return;
        _artworkSeasonsLoading = true;
        try
        {
            var seasons = await GetWorkspaceSeasonsAsync();
            if (!CurrentOwner) return;
            foreach (var season in seasons)
            {
                var title = new TextBlock { Text = season.Title, FontSize = 12, TextWrapping = TextWrapping.Wrap };
                _artworkSeasonRail.Children.Add(title);
                var actions = new WrapPanel { HorizontalSpacing = 4 };
                foreach (var slot in ItemArtworkUpload.SlotsFor("season"))
                {
                    var button = WorkspaceButton("web.admin.metadata.artwork." + slot, ArtworkSlotName(slot), season.ContentId + "-" + slot);
                    button.Click += async (_, _) =>
                    {
                        async Task Open()
                        {
                            _discardArtworkDraft?.Invoke();
                            await OpenSeasonEditorAsync(season.ContentId, "season", season.SeasonNumber, button, slot);
                        }
                        if (_hasArtworkDraft) ConfirmDiscard(button, () => _ = Open());
                        else await Open();
                    };
                    actions.Children.Add(button);
                }
                _artworkSeasonRail.Children.Add(actions);
            }
        }
        catch (OperationCanceledException) when (!CurrentOwner) { }
        catch (Exception)
        {
            if (!CurrentOwner) return;
            var retry = WorkspaceButton("web.admin.metadata.retry", "Retry seasons", "retry-season-artwork");
            retry.Click += async (_, _) =>
            {
                _artworkSeasonRail.Children.Clear();
                await LoadArtworkSeasonsAsync();
            };
            _artworkSeasonRail.Children.Add(retry);
        }
        finally { _artworkSeasonsLoading = false; }
    }
}
