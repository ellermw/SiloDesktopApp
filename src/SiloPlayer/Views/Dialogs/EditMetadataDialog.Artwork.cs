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
using SiloPlayer.Services;

namespace SiloPlayer.Views.Dialogs;

public sealed partial class EditMetadataDialog
{
    private Grid? _artworkGrid;
    private StackPanel? _artworkRail, _artworkPickerPanel, _artworkSeasonRail;
    private Border? _artworkPickerHost, _artworkSeasonNotice;
    private ScrollViewer? _artworkSlotScroll;
    private StackPanel? _artworkSlotGroups, _primaryArtworkSlots;
    private Button? _artworkLockAllButton;
    private Dictionary<string, int> _artworkSlotCounts = [];
    private readonly List<Action> _seasonSlotRefreshers = [];
    private readonly Dictionary<string, ArtworkChild> _artworkChildren = [];
    private readonly SemaphoreSlim _artworkReads = new(4);
    private (string Id, string Slot)? _artworkSeasonTarget;
    private EditMetadataDialog? _inlineSeasonPicker;
    private bool _artworkSeasonsLoaded;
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
        _artworkPickerPanel = new StackPanel();
        _artworkPickerHost = new Border { Child = _artworkPickerPanel };
        _artworkGrid.Children.Add(_artworkRail);
        _artworkGrid.Children.Add(_artworkPickerHost);
        Grid.SetColumn(_artworkPickerHost, 1);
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
        _artworkLockAllButton = all;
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
        _primaryArtworkSlots = new StackPanel { Spacing = 6 };
        var primary = new StackPanel { Spacing = 6 };
        if (canLockAll)
        {
            var series = _item.Type == "series";
            primary.Children.Add(ArtworkSectionHeading(
                series ? "web.admin.metadata.artwork.show" : "web.admin.metadata.artwork.movie",
                series ? "Show artwork" : "Movie artwork"));
        }
        primary.Children.Add(_primaryArtworkSlots);
        _artworkSlotGroups = new StackPanel { Spacing = 12, Children = { primary } };
        _artworkSlotScroll = new ScrollViewer { Content = _artworkSlotGroups, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        _artworkRail.Children.Add(_artworkSlotScroll);
        // The list is refitted once the rail or the body has a new size (a resize, a text size, the hint or a notice appearing).
        _artworkRail.SizeChanged += (_, _) => FitArtworkRail();
        _scroll.SizeChanged += (_, _) => FitArtworkRail();

        var rows =new List<(string Slot, Button Preview, Image Image, ToggleButton Lock, TextBlock Status)>();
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
            var label = new TextBlock { Text = name, FontSize = 12, FontWeight = FontWeights.Medium, TextWrapping = TextWrapping.Wrap };
            var status = new TextBlock { FontSize = 11, TextWrapping = TextWrapping.Wrap, Foreground = Brush("SecondaryTextBrush") };
            var names = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { label, status } };
            Grid.SetColumn(names, 1);
            previewBody.Children.Add(names);
            var preview = new Button
            {
                Content = previewBody, Tag = "artwork-" + slot, Padding = new Thickness(4),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Style = (Style)Application.Current.Resources["GhostButtonStyle"],
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(preview, name);
            preview.Click += (_, _) => SelectArtworkTarget(null, slot, preview);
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
            _primaryArtworkSlots.Children.Add(row);
            rows.Add((slot, preview, image, toggle, status));
        }
        if (_item.Type == "series")
        {
            _artworkSeasonNotice = new Border { Visibility = Visibility.Collapsed };
            _artworkRail.Children.Insert(_artworkRail.Children.Count - 1, _artworkSeasonNotice);
            _artworkSeasonRail = new StackPanel { Spacing = 12 };
            _artworkSlotGroups.Children.Add(_artworkSeasonRail);
        }
        _activeArtworkSlot = rows[0].Slot;
        _workspaceArtworkRefresh = () =>
        {
            if (!UsesWorkspace) return;
            var ownsAllLock = _item.LockedFields.Contains(ItemArtworkUpload.AllImagesLock);
            var allLocked = AllArtworkLocked;
            var canWriteLocks = CanWriteArtworkLocks;
            var allKey = ownsAllLock ? "web.admin.metadata.artwork.unlockAll" : "web.admin.metadata.artwork.lockAll";
            Localized.SetContent(all, allKey);
            all.Content = AppStrings.Get(allKey, fallback: ownsAllLock ? "Unlock all artwork" : "Lock all artwork");
            all.Visibility = canLockAll || ownsAllLock ? Visibility.Visible : Visibility.Collapsed;
            all.IsEnabled = canWriteLocks;
            hint.Text = allLocked
                ? AppStrings.Get(_item.Type == "series" ? "web.admin.metadata.artwork.allLockedShow" : "web.admin.metadata.artwork.allLocked",
                    fallback: _item.Type == "series" ? "All artwork is locked, including seasons and episodes." : "All artwork is locked.")
                : AppStrings.Get("web.admin.metadata.artwork.intro",
                    fallback: "Lock an image to keep it through metadata refreshes. Choosing or uploading an image locks it.");
            hint.Visibility = allLocked || !canPickImages && canLockAll ? Visibility.Visible : Visibility.Collapsed;
            _renderingArtworkLocks = true;
            try
            {
                foreach (var (slot, preview, image, toggle, status) in rows)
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
                    preview.IsEnabled = CanBrowseArtwork && !WritePending && _inlineSeasonPicker?.WritePending != true;
                    preview.BorderBrush = Brush("AccentBrush");
                    preview.BorderThickness = CanBrowseArtwork && _artworkSeasonTarget == null && slot == _activeArtworkSlot ? new Thickness(1) : new Thickness(0);
                    var source = slot switch
                    {
                        "poster" => _item.PosterUrl,
                        "backdrop" => _item.BackdropUrl,
                        "logo" => _item.LogoUrl,
                        _ => _item.PosterIsEpisodeStill == true ? _item.PosterUrl
                            : _item.BackdropIsEpisodeStill == true ? _item.BackdropUrl : null,
                    };
                    SetArtworkSource(image, source);
                    status.Text = ArtworkSlotStatus(source, CanBrowseArtwork ? _artworkSlotCounts.GetValueOrDefault(slot) : 0);
                }
            }
            finally { _renderingArtworkLocks = false; }
            foreach (var refresh in _seasonSlotRefreshers) refresh();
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
        _ => AppStrings.Get("web.item.images.stills", fallback: "Stills"),
    };

    private async Task SetArtworkLockAsync(int field, bool locked)
    {
        if (!CanWriteArtworkLocks
            || (field != ItemArtworkUpload.AllImagesLock && AllArtworkLocked))
        {
            _workspaceArtworkRefresh?.Invoke();
            return;
        }
        _pending = true;
        RefreshWriteControls();
        try
        {
            var item = _item;
            var hostItem = _workspaceHost?._item;
            MediaItemDetail? blockingParent = null;
            var refused = false;
            int[] locks = [];
            int[]? writtenLocks = null;
            async Task<MediaItemDetail?> Preflight(CancellationToken ct)
            {
                var catalog = App.Services.GetRequiredService<CatalogApi>();
                var current = await catalog.GetItemDetailAsync(_identityOwner, item.ContentId, ct);
                if (current.ContentId != item.ContentId || current.Type != item.Type)
                    throw new InvalidOperationException(ArtworkLoadFailed());
                if (field != ItemArtworkUpload.AllImagesLock)
                {
                    if (hostItem != null)
                    {
                        var parent = await catalog.GetItemDetailAsync(_identityOwner, hostItem.ContentId, ct);
                        if (parent.ContentId != hostItem.ContentId || parent.Type != hostItem.Type)
                            throw new InvalidOperationException(ArtworkLoadFailed());
                        if (parent.LockedFields.Contains(ItemArtworkUpload.AllImagesLock)) blockingParent = parent;
                    }
                    refused = blockingParent != null || current.LockedFields.Contains(ItemArtworkUpload.AllImagesLock);
                }
                // Settle with the validated detail so observers see the refusal without a write.
                if (refused || current.LockedFields.Contains(field) == locked) return current;
                locks = ItemArtworkUpload.UpdateLocks(current.LockedFields, field, locked);
                return null;
            }
            var detail = await RunOwnedWriteAsync(async ct =>
            {
                var saved = await _api.UpdateMetadataAsync(item.ContentId, new Dictionary<string, object?> { ["locked_fields"] = locks }, ct);
                writtenLocks = saved?.LockedFields.ToArray() ?? locks;
            }, preflight: Preflight);
            if (!CurrentOwner) return;
            if (blockingParent != null && _workspaceHost is { CurrentOwner: true } host) host.RebaseItem(blockingParent);
            if (detail != null) RebaseItem(detail);
            else if (writtenLocks != null) _item.LockedFields = [.. writtenLocks];
            if (refused) Toast().Error(AppStrings.Get("web.admin.metadata.artwork.allLocked", fallback: "All artwork is locked."));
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
        _artworkPickerHost!.Visibility = CanBrowseArtwork ? Visibility.Visible : Visibility.Collapsed;
        var sideBySide = CanBrowseArtwork && (EditorXamlRoot?.Size.Width ?? 1100) >= 860;
        _artworkGrid.ColumnSpacing = sideBySide ? 16 : 0;
        _artworkGrid.ColumnDefinitions[0].Width = sideBySide ? new GridLength(272) : new GridLength(1, GridUnitType.Star);
        _artworkGrid.ColumnDefinitions[1].Width = sideBySide ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        Grid.SetColumn(_artworkPickerHost, sideBySide ? 1 : 0);
        Grid.SetRow(_artworkPickerHost, sideBySide ? 0 : 1);
        ReflowSeasonArtwork(sideBySide);
    }

}
