using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Helpers;
using SiloPlayer.Services;

namespace SiloPlayer.Views;

public sealed partial class CollectionEditorPage
{
    private string? _lastHeaderState;
    private SiloPlayer.Core.Models.Collections.Collection? _lastHeaderCollection;
    private string? _lastLookState;
    private Border HeaderTag(string text, string? icon = null, bool shared = false)
    {
        var color = shared ? new SolidColorBrush(Windows.UI.Color.FromArgb(255, 125, 211, 252)) : CurrentBrush("SecondaryTextBrush");
        var body = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        if (icon != null) body.Children.Add(WebUiIcon.Create(icon, 14, color));
        body.Children.Add(new TextBlock { Text = text, FontSize = 12, LineHeight = 18, LineStackingStrategy = LineStackingStrategy.BlockLineHeight, FontWeight = FontWeights.SemiBold, Foreground = color });
        return new Border { Child = body, Padding = new(8, 2, 8, 2), CornerRadius = new(6), Background = shared
            ? new SolidColorBrush(Windows.UI.Color.FromArgb(38, 14, 165, 233)) : CurrentBrush("SurfaceBrush") };
    }

    private void UpdateHeaderActions(bool phone)
    {
        var isDirty = _draftBaseline != null && CaptureDraft().Any(pair => _draftBaseline.GetValueOrDefault(pair.Key) != pair.Value);
        var state = $"{phone}|{ViewModel.CollectionId}|{ViewModel.CollectionType}|{ViewModel.IsEditing}|{ViewModel.IsShared}|{ViewModel.IsSaving}|{ViewModel.IsReadOnly}|{isDirty}|{!string.IsNullOrWhiteSpace(ViewModel.CurrentPosterUrl)}|{ViewModel.Capabilities?.Imports}|{_editorLoadGeneration}|{SiloPlayer.Core.Localization.AppStrings.Current.Generation}";
        // The allowance menu is bound to one load of one collection instance; a reload must rebuild it.
        if (state == _lastHeaderState && ReferenceEquals(ViewModel.LoadedCollection, _lastHeaderCollection)) return;
        _lastHeaderState = state; _lastHeaderCollection = ViewModel.LoadedCollection;
        _headerTags.Children.Clear();
        _headerTags.Children.Add(HeaderTag(_kindTag.Text, ViewModel.CollectionType switch { "manual" => "list-ordered", "smart" => "wand-sparkles", _ => "refresh-cw" }));
        if (ViewModel.IsShared) _headerTags.Children.Add(HeaderTag(CollectionText.Get("web.collections.tags.shared", "Shared"), "users", true));
        if (!ViewModel.IsEditing) _headerTags.Children.Add(HeaderTag(CollectionText.Get("web.collections.copy.notCreatedYet", "Not created yet")));
        var hasPoster = !string.IsNullOrWhiteSpace(ViewModel.CurrentPosterUrl);
        _currentHeader.ColumnDefinitions[0].Width = hasPoster ? GridLength.Auto : new(0);
        _currentHeader.ColumnSpacing = hasPoster ? 20 : 0;
        Grid.SetRow(_headerActions, phone ? 1 : 0);
        _currentHeader.RowSpacing = phone && ViewModel.IsEditing ? 12 : 0;
        Grid.SetColumn(_headerActions, phone ? (hasPoster ? 0 : 1) : 2);
        Grid.SetColumnSpan(_headerActions, phone && hasPoster ? 2 : 1);
        _headerActions.Children.Clear(); _headerActions.Visibility = ViewModel.IsEditing ? Visibility.Visible : Visibility.Collapsed;
        if (!ViewModel.IsEditing || ViewModel.CollectionId == null) return;
        var id = ViewModel.CollectionId;
        var open = new Button { Content = CollectionText.Get("web.collections.editorHeader.open", "Open"), Style = (Style)Application.Current.Resources["OutlineButtonStyle"], MinHeight = 32, Padding = new(12, 0, 12, 0) };
        open.Click += (_, _) => App.Services.GetRequiredService<NavigationService>().Navigate<CollectionBrowsePage>(new CollectionBrowsePage.NavArgs
            { CollectionId = id, Title = ViewModel.Name, IsUserCollection = true });
        _headerActions.Children.Add(open);
        var menu = CollectionText.Direct(new MenuFlyout());
        var allowanceVisit = _editorLoadGeneration;
        if (ViewModel.LoadedCollection is { } allowanceCollection)
            SiloPlayer.Controls.CollectionAllowanceMenu.Attach(menu, this, allowanceCollection,
                () => _editorActive && allowanceVisit == _editorLoadGeneration && ViewModel.CollectionId == id && ReferenceEquals(ViewModel.LoadedCollection, allowanceCollection),
                ShowEditorDialogAsync);
        if (ViewModel.IsImportedCollection && ViewModel.Capabilities?.Imports != false)
        {
            var dirty = _draftBaseline != null && CaptureDraft().Any(pair => _draftBaseline.GetValueOrDefault(pair.Key) != pair.Value);
            var sync = new MenuFlyoutItem { Text = CollectionText.Get("web.collections.copy.syncNow", "Sync now"), IsEnabled = !ViewModel.IsSaving && !dirty };
            if (dirty) ToolTipService.SetToolTip(sync, CollectionText.Get("web.collections.copy.saveBeforeSync", "Save changes before syncing."));
            sync.Click += async (_, _) => await ViewModel.SyncNowCommand.ExecuteAsync(null); menu.Items.Add(sync); menu.Items.Add(new MenuFlyoutSeparator());
        }
        var delete = new MenuFlyoutItem { Text = CollectionText.Get("web.collections.actions.delete", "Delete…"), IsEnabled = !ViewModel.IsSaving && !ViewModel.IsReadOnly };
        delete.Click += async (_, _) =>
        {
            var name = ViewModel.Name;
            var dialog = new ContentDialog { XamlRoot = XamlRoot, DefaultButton = ContentDialogButton.Close };
            CollectionText.Dialog(dialog, () =>
            {
                dialog.Title = CollectionText.Get("web.collections.pageActions.deleteTitle", "Delete " + name + "?", ("name", name));
                // No catalog sentence says both halves; the removal stays English, the titles' fate is the catalog's.
                dialog.Content = "The collection will be removed. " + CollectionText.Get("web.collections.copy.titlesStay", "Its titles stay in your libraries.");
                dialog.PrimaryButtonText = CollectionText.Get("web.collections.deleteDialog.delete", "Delete");
                dialog.CloseButtonText = CollectionText.Get("common.cancel", "Cancel");
            });
            if (await ShowEditorDialogAsync(dialog) != ContentDialogResult.Primary) return;
            await ViewModel.DeleteCommand.ExecuteAsync(null);
        };
        menu.Items.Add(delete);
        var more = new Button { Content = "⋯", Flyout = menu, Width = 32, Height = 32, MinWidth = 0, MinHeight = 0, Padding = new(0), Style = (Style)Application.Current.Resources["GhostButtonStyle"] };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(more, CollectionText.Get("web.collections.actions.moreActions", "More actions")); _headerActions.Children.Add(more);
    }

    private void UpdateLookPresentation(bool phone)
    {
        var state = $"{phone}|{_lookOpen}|{ViewModel.PosterFileName}|{ViewModel.PosterSourceUrl}|{ViewModel.CurrentPosterUrl}|{ViewModel.CurrentPosterIsCollage}|{ViewModel.RemovePosterOnSave}|{SiloPlayer.Core.Localization.AppStrings.Current.Generation}";
        if (_lastLookState == state) return;
        _lastLookState = state;
        _lookToggle.Padding = _lookOpen ? new(0) : new(16, 16, phone ? 16 : 24, 16);
        // Collapsed templates can have logical children without a visual Parent.
        // Release the previous row's owned controls before replacing its content.
        RemoveFrom(_lookToggle.Content, _lookCover);
        RemoveFrom(_lookToggle.Content, _lookSummary);
        if (_lookOpen) { _lookToggle.Content = CollectionText.Get("web.collections.look.heading", "Look") + " · " + CollectionText.Get("common.done", "Done"); return; }
        var row = new Grid { ColumnSpacing = 16 };
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) }); row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        _lookCover.Child = _lookThumbnail; _lookThumbnail.Source = ViewModel.RemovePosterOnSave ? null : ImportedPosterPreview.Source ?? _headerPoster.Source;
        if (_lookThumbnail.Source == null) _lookCover.Child = new TextBlock { Text = "▦", FontSize = 20, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Foreground = CurrentBrush("SecondaryTextBrush") };
        _lookCover.Background = CurrentBrush("SurfaceBrush");
        if (_lookCover.Parent is Panel oldCoverParent) oldCoverParent.Children.Remove(_lookCover);
        row.Children.Add(_lookCover);
        // The WebUI's Look summary: a new image (uploaded or linked), the saved image, or the collage.
        var (posterState, posterEnglish) = ViewModel.PosterFileName != null ? ("new", "Poster: uploaded image")
            : !string.IsNullOrWhiteSpace(ViewModel.PosterSourceUrl) ? ("new", "Poster: image from a link")
            : !ViewModel.RemovePosterOnSave && !ViewModel.CurrentPosterIsCollage && _headerPoster.Source != null ? ("saved", "Poster: custom image")
            : ("collage", "Poster: a collage of its titles");
        _lookSummary.Text = CollectionText.Get("web.collections.copy.lookPoster", posterEnglish, ("state", posterState));
        _lookSummary.Foreground = CurrentBrush("SecondaryTextBrush");
        if (_lookSummary.Parent is Panel oldSummaryParent) oldSummaryParent.Children.Remove(_lookSummary);
        var labels = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(new TextBlock { Text = CollectionText.Get("web.collections.look.heading", "Look"), FontSize = 15, FontWeight = FontWeights.SemiBold }); labels.Children.Add(_lookSummary);
        Grid.SetColumn(labels, 1); row.Children.Add(labels);
        if (!phone)
        {
            var change = new Border { Height = 32, VerticalAlignment = VerticalAlignment.Center, Padding = new(12, 0, 12, 0), CornerRadius = new(10), BorderThickness = new(1), BorderBrush = CurrentBrush("BorderBrush"),
                Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center, Children = {
                    new TextBlock { Text = CollectionText.Get("web.collections.look.change", "Change"), FontSize = 13.5, FontWeight = FontWeights.Medium }, WebUiIcon.Create("chevron-down", 14, CurrentBrush("SecondaryTextBrush")) } } };
            Grid.SetColumn(change, 2); row.Children.Add(change);
        }
        _lookToggle.Content = row;
    }
}
