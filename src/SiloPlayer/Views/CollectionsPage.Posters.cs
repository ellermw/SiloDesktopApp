using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Converters;
using SiloPlayer.Core.Models.Collections;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;

namespace SiloPlayer.Views;

public sealed partial class CollectionsPage
{
    private void BuildCollectionSkeletons()
    {
        Grid Skeleton()
        {
            var cards = new List<FrameworkElement>();
            // The WebUI's skeleton is eight posters; they wrap at the viewer's column count.
            for (var index = 0; index < 8; index++)
            {
                var picture = new Border { Height = PosterWidth * 1.5, CornerRadius = new(16), Background = (Brush)Application.Current.Resources["SurfaceBrush"] };
                var title = new Border { Height = 16, Width = PosterWidth * .75, CornerRadius = new(6), Background = (Brush)Application.Current.Resources["SurfaceBrush"], HorizontalAlignment = HorizontalAlignment.Left };
                picture.SizeChanged += (_, _) => { if (picture.ActualWidth > 0) { picture.Height = picture.ActualWidth * 1.5; title.Width = picture.ActualWidth * .75; } };
                cards.Add(new StackPanel { Spacing = 10, Children = { picture, title } });
            }
            return BuildPosterBoard(cards);
        }
        CollectionsLoadingShell.Children.Clear(); CollectionsLoadingShell.Children.Add(Skeleton());
        ServerCollectionsLoadingRows.Children.Clear(); ServerCollectionsLoadingRows.Children.Add(Skeleton());
    }
    private Grid BuildPosterBoard(IReadOnlyList<FrameworkElement> cards)
    {
        // The wall follows the viewer's poster size: its column count and gap, not a fixed seven.
        var columns = PosterColumnCount;
        var board = new Grid { ColumnSpacing = PosterGap, RowSpacing = 20 };
        for (var column = 0; column < columns; column++) board.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        for (var row = 0; row < Math.Max(1, (cards.Count + columns - 1) / columns); row++) board.RowDefinitions.Add(new() { Height = GridLength.Auto });
        for (var index = 0; index < cards.Count; index++) { cards[index].VerticalAlignment = VerticalAlignment.Top; Grid.SetColumn(cards[index], index % columns); Grid.SetRow(cards[index], index / columns); board.Children.Add(cards[index]); }
        return board;
    }
    private Border BuildCollectionCard(Collection collection) => BuildCollectionPosterCard(collection, null);
    /// <summary>Another profile's shared collection: read-only, with its owner named under the title.</summary>
    private Border BuildSharedCollectionCard(Collection collection, string owner) => BuildCollectionPosterCard(collection, owner);
    private Border BuildCollectionPosterCard(Collection collection, string? ownerName)
    {
        Brush Brush(string key) => (Brush)Application.Current.Resources[key];
        var width = PosterWidth;
        var poster = new Border { Width = width, Height = width * 1.5, CornerRadius = new CornerRadius(16), Background = Brush("SurfaceBrush"), BorderThickness = new(1), BorderBrush = CollectionPosterBorder() };
        if (!string.IsNullOrWhiteSpace(collection.PosterUrl))
        {
            var image = new Image { Stretch = Stretch.UniformToFill, Source = (ImageSource)new UrlToImageSourceConverter().Convert(collection.PosterUrl, typeof(ImageSource), null!, "") };
            poster.Child = image;
        }
        StackPanel? placeholder = null; Viewbox? placeholderIcon = null; TextBlock? placeholderTitle = null;
        if (poster.Child == null)
        {
            placeholder = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center, Margin = new(12) };
            var user = WebUiIcon.Create("user", 20, Brush("SecondaryTextBrush")); user.Opacity = .6; user.HorizontalAlignment = HorizontalAlignment.Center; placeholder.Children.Add(user);
            // Lines break between words only, as in the WebUI title: a word wider than a narrow card runs to its edge instead of splitting.
            placeholderTitle = new TextBlock { Text = collection.Name, FontSize = 14, FontWeight = FontWeights.Medium, Foreground = Brush("SecondaryTextBrush"), MaxLines = 3,
                TextWrapping = TextWrapping.WrapWholeWords, TextAlignment = TextAlignment.Center };
            placeholder.Children.Add(placeholderTitle); poster.Child = placeholder; placeholderIcon = user;
        }
        poster.Loaded += (_, _) => ClipCollectionPoster(poster); poster.SizeChanged += (_, _) => ClipCollectionPoster(poster);
        var posterLayer = new Grid(); posterLayer.Children.Add(poster);
        var stack = new StackPanel(); stack.Children.Add(posterLayer);
        stack.Children.Add(new TextBlock { Text = collection.Name, FontSize = 13, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(2, 10, 2, 0) });
        if (ownerName != null)
            stack.Children.Add(new TextBlock { Text = CollectionText.Get("web.collections.posterCard.byOwner", "by " + ownerName, ("owner", ownerName)), FontSize = 12, Foreground = Brush("SecondaryTextBrush"), TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(2, 0, 2, 0) });
        var type = collection.CollectionType switch
        {
            "manual" => CollectionText.Get("web.collections.types.kindManual", "Manual"),
            "smart" => CollectionText.Get("web.collections.types.kindSmart", "Smart"),
            _ => CollectionText.Get("web.collections.types.kindSynced", "Synced list"),
        };
        var status = collection.LastSyncStatus switch
        {
            "running" => " · " + CollectionText.Get("web.collections.list.syncingNow", "Syncing now"),
            "failed" => " · " + CollectionText.Get("web.collections.list.syncFailed", "Sync failed"),
            _ => "",
        };
        var metadata = new TextBlock { FontSize = 12, Foreground = Brush("SecondaryTextBrush"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 0, 2, 0) };
        metadata.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = $"{type} · {CollectionText.Titles(collection.ItemCount)}" });
        if (status.Length > 0)
        {
            metadata.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = status, Foreground = collection.LastSyncStatus == "failed" ? Brush("ErrorBrush") : Brush("SecondaryTextBrush"), FontWeight = collection.LastSyncStatus == "failed" ? FontWeights.Medium : FontWeights.Normal });
            if (!string.IsNullOrWhiteSpace(collection.LastSyncMessage)) ToolTipService.SetToolTip(metadata, collection.LastSyncMessage);
        }
        stack.Children.Add(metadata);
        var layer = new Grid();
        var open = new Button { Content = stack, Padding = new Thickness(0), Style = (Style)Application.Current.Resources["PosterHitTargetButtonStyle"],
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(open, CollectionText.Open(collection.Name));
        open.Click += (_, _) => App.Services.GetRequiredService<NavigationService>().Navigate<CollectionBrowsePage>(new CollectionBrowsePage.NavArgs
        { CollectionId = collection.Id, Title = collection.Name, Subtitle = collection.IsShared ? "Shared collection" : "Personal collection", IsUserCollection = true });
        layer.Children.Add(open); var card = new Border { Child = layer, Tag = collection }; ConfigurePosterImageHover(card, poster);
        if (collection.IsShared && PersonalCollectionOwnership.IsOwn(collection, App.Services.GetRequiredService<AuthService>().SelectedProfileId))
        {
            var shared = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            shared.Children.Add(WebUiIcon.Create("users", 12, new SolidColorBrush(Windows.UI.Color.FromArgb(255, 125, 211, 252))));
            shared.Children.Add(new TextBlock { Text = CollectionText.Get("web.collections.tags.shared", "Shared"), FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 125, 211, 252)) });
            stack.Children.Add(RoundedBadge.Apply(new Border { Child = shared, IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Left, Margin = new(2, 6, 2, 0), Padding = new(8, 2, 8, 2), BorderThickness = new(1), BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(102, 14, 165, 233)), Background = new SolidColorBrush(Windows.UI.Color.FromArgb(38, 14, 165, 233)) }, 999));
        }
        card.SizeChanged += (_, _) => { if (card.ActualWidth > 0 && Math.Abs(poster.Width - card.ActualWidth) > .5) { poster.Width = card.ActualWidth; poster.Height = card.ActualWidth * 1.5; } };
        var profile = App.Services.GetRequiredService<AuthService>().SelectedProfileId;
        if (!PersonalCollectionOwnership.IsOwn(collection, profile)) { card.ContextFlyout = new MenuFlyout(); return card; }
        var menu = CollectionText.Direct(new MenuFlyout());
        var allowanceVisit = _collectionsPageGeneration;
        CollectionAllowanceMenu.Attach(menu, card, collection, () => IsLoaded && allowanceVisit == _collectionsPageGeneration);
        MenuFlyoutItem? syncAction = null;
        var shareHelp = CollectionText.Get("web.collections.copy.showToOtherProfilesShortHelp", "Every profile on this account sees it");
        var edit = CollectionText.Key(new MenuFlyoutItem { Text = "Edit collection" }, "web.collections.admin.editCollection"); edit.Click += (_, _) => NavigateToCollectionEditor(collection); menu.Items.Add(edit);
        if (ViewModel.Capabilities?.Imports == true && CanSyncCollection(collection))
        { var sync = new MenuFlyoutItem { Text = CollectionText.Get("web.collections.copy.syncNow", "Sync now") }; sync.Click += async (_, _) => await ViewModel.SyncCollectionCommand.ExecuteAsync(collection.Id); menu.Items.Add(sync); menu.Opened += (_, _) => { sync.IsEnabled = !ViewModel.IsCollectionMutationPending; sync.Text = ViewModel.SyncCollectionCommand.IsRunning ? CollectionText.Get("web.collections.actions.syncing", "Syncing…") : CollectionText.Get("web.collections.copy.syncNow", "Sync now"); }; syncAction = sync; }
        var home = CollectionText.Key(new MenuFlyoutItem { Text = "Add to my Home…" }, "web.collections.copy.addToMyHomeItem");
        var homeHelp = CollectionText.Get("web.collections.copy.addToMyHomeHelp", "A row on your Home");
        AutomationProperties.SetHelpText(home, homeHelp); ToolTipService.SetToolTip(home, homeHelp);
        home.Click += (_, _) => App.Services.GetRequiredService<NavigationService>().Navigate<CustomizeHomePage>(new CustomizeHomeNavigationArgs(collection.Id, collection.Name)); menu.Items.Add(home);
        var move = new MenuFlyoutSubItem { Text = "Move to group", Icon = WebUiIcon.Navigation("folder", 16, Brush("SecondaryTextBrush")) };
        foreach (var group in ViewModel.Groups.Cast<CollectionGroup?>().Prepend(null))
        {
            var targetGroupId = group?.Id;
            var entry = new MenuFlyoutItem { Text = group?.Name ?? "Ungrouped" };
            CollectionActionMenuPresentation.Configure(entry);
            entry.Click += async (_, _) => await ViewModel.MoveCollectionToGroupAsync(collection, targetGroupId);
            move.Items.Add(entry);
        }
        menu.Items.Add(move);
        if (ViewModel.Profiles.Any(profile => profile.Id != collection.CreatorProfileId))
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            var share = CollectionText.Key(new ToggleMenuFlyoutItem { Text = "Show to other profiles", IsChecked = collection.IsShared, IsEnabled = !ViewModel.IsCollectionMutationPending }, "web.collections.copy.showToOtherProfilesLabel");
            AutomationProperties.SetHelpText(share, shareHelp); ToolTipService.SetToolTip(share, shareHelp);
            menu.Opened += (_, _) => share.IsEnabled = !ViewModel.IsCollectionMutationPending;
            share.Click += async (_, _) =>
            {
                var desired = share.IsChecked; share.IsChecked = collection.IsShared;
                if (!desired)
                {
                    var names = ViewModel.Profiles.Where(profile => profile.Id != collection.CreatorProfileId).Select(profile => profile.Name).ToArray();
                    var dialog = new ContentDialog { XamlRoot = XamlRoot, DefaultButton = ContentDialogButton.Close };
                    CollectionText.Dialog(dialog, () =>
                    {
                        dialog.Title = CollectionText.Get("web.collections.page.stopSharingTitle", $"Stop sharing {collection.Name}?", ("name", collection.Name));
                        dialog.Content = UnshareConsequence(names);
                        dialog.PrimaryButtonText = CollectionText.Get("web.collections.page.stopSharing", "Stop sharing");
                        dialog.CloseButtonText = CollectionText.Get("common.cancel", "Cancel");
                    });
                    if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
                }
                share.IsEnabled = false;
                try { if (await ViewModel.SetSharedAsync(collection, desired)) share.IsChecked = desired; }
                finally { share.IsEnabled = true; }
            };
            menu.Items.Add(share);
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        var delete = CollectionText.Key(new MenuFlyoutItem { Text = "Delete…" }, "web.collections.actions.delete"); delete.Click += async (_, _) => await ShowDeleteConfirmationAsync(collection); menu.Items.Add(delete);
        CollectionActionMenuPresentation.Configure(menu);
        foreach (var entry in menu.Items)
        {
            if (entry is ToggleMenuFlyoutItem sharing)
            {
                sharing.Icon = WebUiIcon.Navigation("users-round", 16, (Brush)Application.Current.Resources["SecondaryTextBrush"]);
                CollectionActionMenuPresentation.Configure(sharing, shareHelp);
            }
            else if (entry is MenuFlyoutItem action)
            {
                // Icons follow the entry itself, never its (translated) text.
                var mark = action == edit ? "pencil" : action == syncAction ? "refresh-cw" : action == home ? "house" : action == delete ? "trash-2" : "plus";
                action.Icon = WebUiIcon.Navigation(mark, 16, (Brush)Application.Current.Resources[action == delete ? "ErrorBrush" : "SecondaryTextBrush"]);
                CollectionActionMenuPresentation.Configure(action, action == home ? homeHelp : null, action == delete);
            }
        }
        card.ContextFlyout = menu;
        // A FlyoutBase has one owner. ContextFlyout owns this menu; invoking it
        // from the visible trigger must not attach it to a second control.
        var more = new Button { Content = WebUiIcon.Create("ellipsis", 16, new SolidColorBrush(Microsoft.UI.Colors.White)), Width = ActualWidth < 1024 ? 36 : 32, Height = ActualWidth < 1024 ? 36 : 32,
            MinWidth = 0, MinHeight = 0, Padding = new Thickness(0), CornerRadius = new CornerRadius(10), Background = new SolidColorBrush(Windows.UI.Color.FromArgb(140, 0, 0, 0)),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(8) };
        AutomationProperties.SetName(more, CollectionText.Get("web.collections.admin.moreFor", "More for " + collection.Name, ("name", collection.Name))); layer.Children.Add(more);
        more.Click += (_, _) => menu.ShowAt(more);
        more.Resources["ButtonBackgroundPointerOver"] = new SolidColorBrush(Windows.UI.Color.FromArgb(179, 0, 0, 0));
        menu.Opened += (_, _) => more.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(204, 0, 0, 0));
        menu.Closed += (_, _) => more.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(140, 0, 0, 0));
        if (ViewModel.Capabilities?.ItemReorder == true)
        {
            ConfigureCollectionDrag(card, collection);
            var handle = new Button { Content = WebUiIcon.Create("grip-vertical", 16), Width = 32, Height = 32, MinWidth = 0, MinHeight = 0, Padding = new(0), CornerRadius = new(10),
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Margin = new(8), Background = new SolidColorBrush(Windows.UI.Color.FromArgb(140, 0, 0, 0)) };
            AutomationProperties.SetName(handle, CollectionText.Get("web.ui.listRow.move", "Move " + collection.Name, ("title", collection.Name)));
            var picked = false; string? target = null;
            handle.KeyDown += async (_, args) =>
            {
                if (args.Key == Windows.System.VirtualKey.Space)
                {
                    args.Handled = true;
                    if (!picked) { picked = true; target = collection.Id; await ViewModel.BeginCollectionDragAsync(); handle.Content = "✓"; }
                    else { picked = false; if (target != null && target != collection.Id) await ViewModel.DropCollectionAsync(collection.Id, target, null); else ViewModel.CancelCollectionDrag(); handle.Content = WebUiIcon.Create("grip-vertical", 16); }
                }
                else if (picked && args.Key == Windows.System.VirtualKey.Escape) { args.Handled = true; picked = false; ViewModel.CancelCollectionDrag(); handle.Content = WebUiIcon.Create("grip-vertical", 16); }
                else if (picked && args.Key is Windows.System.VirtualKey.Left or Windows.System.VirtualKey.Right or Windows.System.VirtualKey.Up or Windows.System.VirtualKey.Down)
                {
                    args.Handled = true;
                    var own = ViewModel.Collections.Where(item => PersonalCollectionOwnership.IsOwn(item, profile)).ToArray();
                    if (own.Length == 0) { picked = false; ViewModel.CancelCollectionDrag(); return; }
                    var offset = args.Key switch { Windows.System.VirtualKey.Left => -1, Windows.System.VirtualKey.Right => 1, Windows.System.VirtualKey.Up => -PosterColumnCount, _ => PosterColumnCount };
                    var index = Array.FindIndex(own, item => item.Id == target);
                    target = own[Math.Clamp(index + offset, 0, own.Length - 1)].Id;
                    AutomationProperties.SetHelpText(handle, $"Move to position {Array.FindIndex(own, item => item.Id == target) + 1} of {own.Length}. Space drops; Escape cancels.");
                }
            };
            layer.Children.Add(handle);
            ConfigurePosterHover(card, handle);
            FitCornerChips(card, handle, more, placeholder, placeholderIcon, placeholderTitle);
        }
        return card;
    }
    /// <summary>
    /// Official d01262d97 (#5612, POSTER_CHIP_SIZE): a card with a drag handle too narrow for both corner chips side by side (under 88 px below
    /// the 1024 px layout, 80 px above it) shrinks both to share the top edge with a 4 px gap, never below 24 px, with 6 px insets under
    /// 96 px. Without artwork its placeholder keeps the title below the chips: a chip-tall spacer above, two title lines under 96 px, no
    /// person icon under 72 px, and a spacer below that gives way first.
    /// </summary>
    private void FitCornerChips(Border card, Button handle, Button more, StackPanel? placeholder, Viewbox? icon, TextBlock? title)
    {
        var top = new Border(); var bottom = new Border();
        if (placeholder != null) { placeholder.Children.Insert(0, top); placeholder.Children.Add(bottom); }
        void Fit()
        {
            var width = card.ActualWidth;
            if (width <= 0) return;
            var narrowLayout = ActualWidth < 1024;
            var inset = width < 96 ? 6 : 8;
            // Half the card less the 6 px inset and half the 4 px gap, floored to a device pixel: layout rounding would round a half pixel
            // up on both chips and leave a 3 px gap.
            var scale = card.XamlRoot?.RasterizationScale ?? 1;
            var chip = width < (narrowLayout ? 88 : 80) ? Math.Max(24, Math.Floor((width / 2 - 8) * scale) / scale) : narrowLayout ? 36 : 32;
            foreach (var corner in new[] { handle, more }) { corner.Width = chip; corner.Height = chip; corner.Margin = new Thickness(inset); }
            // Under 64 px two chips cannot sit side by side: the handle goes under More, still there for keyboard reorder.
            var stacked = width < 64;
            handle.HorizontalAlignment = stacked ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            if (stacked) handle.Margin = new Thickness(inset, inset + chip + 4, inset, inset);
            if (placeholder == null || icon == null || title == null) return;
            placeholder.Margin = new Thickness(12, inset, 12, 12);
            top.Height = chip;
            icon.Visibility = width < 72 ? Visibility.Collapsed : Visibility.Visible;
            title.MaxLines = width < 96 ? 2 : 3;
            bottom.Height = 0;
            placeholder.Measure(new Windows.Foundation.Size(Math.Max(0, width - 26), double.PositiveInfinity));
            var content = placeholder.DesiredSize.Height - inset - 12;
            var room = width * 1.5 - 2 - inset - 12;
            bottom.Height = Math.Clamp(room - content - placeholder.Spacing, 0, chip);
            // Centred while it fits; a placeholder taller than the card starts at the top (official justify-center-safe).
            placeholder.VerticalAlignment = content > room ? VerticalAlignment.Top : VerticalAlignment.Center;
        }
        card.SizeChanged += (_, _) => Fit();
    }

    internal static void ConfigurePosterImageHover(FrameworkElement card, Border poster)
    {
        if (poster.Child is not Image image) return;
        image.RenderTransformOrigin = new(.5, .5);
        card.PointerEntered += (_, _) => image.RenderTransform = new ScaleTransform { ScaleX = 1.05, ScaleY = 1.05 };
        card.PointerExited += (_, _) => image.RenderTransform = null;
    }
    internal static Brush CollectionPosterBorder() => new SolidColorBrush(((SolidColorBrush)Application.Current.Resources["BorderBrush"]).Color) { Opacity = .65 };
    private static void ConfigurePosterHover(FrameworkElement card, Control action)
    {
        var over = false;
        void Show(bool visible) { action.Opacity = visible ? 1 : 0; action.IsHitTestVisible = visible; }
        Show(false);
        card.PointerEntered += (_, _) => { over = true; Show(true); };
        card.PointerExited += (_, _) => { over = false; if (action.FocusState == FocusState.Unfocused) Show(false); };
        card.GotFocus += (_, _) => Show(true);
        card.LostFocus += (_, _) => { if (!over) Show(false); };
    }
    internal static void ClipCollectionPoster(Border frame)
    {
        var visual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(frame);
        var geometry = visual.Compositor.CreateRoundedRectangleGeometry(); geometry.Size = new((float)frame.ActualWidth, (float)frame.ActualHeight); geometry.CornerRadius = new(16);
        visual.Clip = visual.Compositor.CreateGeometricClip(geometry);
    }
}
