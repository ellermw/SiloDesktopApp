using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services.HomeOnNow;
using SiloPlayer.Views.Dialogs;
using Windows.ApplicationModel.DataTransfer;

namespace SiloPlayer.Views;

// The On Now rows in the Home rows list: they move, hide and delete like the sections they stand among.
public sealed partial class SettingsPage
{
    private Border BuildHomeOnNowRow(HomeOnNowEditRow entry)
    {
        var enabled = ViewModel.CanEditHomeSections;
        var title = entry.Title.Length > 0 ? entry.Title : HomeOnNowText.T("web.home.rows.kinds.tvOnNow", "On Now");
        var row = new Border
        {
            Background = entry.Shown ? (Brush)Application.Current.Resources["SurfaceBrush"] : null,
            BorderBrush = (Brush)Application.Current.Resources["BorderBrush"], BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16), Padding = new Thickness(12), AllowDrop = enabled,
        };
        var grid = new Grid { ColumnSpacing = 8 };
        foreach (var width in new[] { GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto })
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = width });

        var grip = new Button
        {
            Content = new FontIcon { Glyph = "\uE700", FontSize = 14 }, Style = (Style)Application.Current.Resources["GhostButtonStyle"],
            Padding = new Thickness(4), CanDrag = enabled, IsEnabled = enabled,
        };
        AutomationProperties.SetName(grip, L("web.home.rows.sections.drag", $"Drag {title}", Args(("section", title))));
        grip.DragStarting += (_, args) => { args.Data.SetText(entry.EditorId); args.Data.RequestedOperation = DataPackageOperation.Move; };
        grid.Children.Add(grip);
        // An On Now row keeps its icon: its cards are channels, not titles.
        var art = new Grid { Width = 72, Height = 60, Visibility = entry.Shown ? Visibility.Visible : Visibility.Collapsed };
        art.Children.Add(WebUiIcon.Create("tv", 22, (Brush)Application.Current.Resources["SecondaryTextBrush"]));
        Grid.SetColumn(art, 1);
        grid.Children.Add(art);

        var info = new StackPanel { Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        var heading = new WrapPanel { HorizontalSpacing = 6, VerticalSpacing = 4 };
        heading.Children.Add(new TextBlock { Text = title, FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        heading.Children.Add(RowOriginBadge.Create(SiloPlayer.Core.Services.HomeRowCollections.OriginOf(entry.Own)));
        info.Children.Add(heading);
        var line = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.Wrap, Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"] };
        var shownCount = Math.Clamp(entry.ItemLimit, 1, HomeOnNowSource.MostShown);
        var countText = shownCount.ToString(CultureInfo.InvariantCulture);
        var channels = HomeOnNowText.T("web.home.rows.describe.channelCount", countText + (shownCount == 1 ? " channel" : " channels"),
            ("count", shownCount), ("count_text", countText));
        line.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run
        {
            Text = entry.Shown ? HomeOnNowText.T("web.home.rows.kinds.tvOnNow", "On Now") + " \u00b7 " + channels : "Hidden from this page",
        });
        if (!entry.Available)
            line.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run
            {
                Text = " \u00b7 " + HomeOnNowText.T("web.home.rows.onNow.unavailable", "No longer available"),
                Foreground = (Brush)Application.Current.Resources["WarningLabelBrush"],
            });
        info.Children.Add(line);
        var open = new Button
        {
            Content = info, HorizontalContentAlignment = HorizontalAlignment.Stretch, HorizontalAlignment = HorizontalAlignment.Stretch,
            Style = (Style)Application.Current.Resources["GhostButtonStyle"], Padding = new Thickness(0), IsEnabled = enabled,
        };
        // A profile changes what its own rows show, never the server's: the server's row reads like any other and opens nothing.
        if (entry.Own)
        {
            AutomationProperties.SetName(open, L("web.home.rows.sections.edit", $"Edit {title}", Args(("section", title))));
            open.Click += async (_, _) => await EditHomeOnNowAsync(entry);
        }
        else
        {
            open.IsHitTestVisible = false;
            open.IsTabStop = false;
            AutomationProperties.SetName(open, title);
        }
        Grid.SetColumn(open, 2);
        grid.Children.Add(open);

        var shown = new ToggleSwitch { IsOn = entry.Shown, OnContent = "", OffContent = "", MinWidth = 0, IsEnabled = enabled, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(shown, $"Show {title} on this page");
        shown.Toggled += async (_, _) =>
        {
            if (!ViewModel.CanEditHomeSections || shown.IsOn == entry.Shown) return;
            await ViewModel.ChangeHomeOnNowRowAsync(entry.EditorId, current => current with { Shown = shown.IsOn });
        };
        Grid.SetColumn(shown, 3);
        grid.Children.Add(shown);

        var order = ViewModel.HomeRowOrder;
        var menu = new MenuFlyout();
        void Action(string label, Func<Task> act, bool allowed = true)
        {
            var item = new MenuFlyoutItem { Text = label, IsEnabled = ViewModel.CanEditHomeSections && allowed };
            item.Click += async (_, _) => { if (ViewModel.CanEditHomeSections) await act(); };
            menu.Items.Add(item);
        }
        Action(L("web.settings.homeScreen.editRow", "Edit row\u2026"), () => EditHomeOnNowAsync(entry), entry.Own);
        Action(L("web.home.rows.page.moveToTop", "Move to top"), () => ViewModel.MoveHomeRowAsync(entry.EditorId, 0), order.FirstOrDefault() != entry.EditorId);
        Action(L("web.home.rows.page.moveToBottom", "Move to bottom"), () => ViewModel.MoveHomeRowAsync(entry.EditorId, int.MaxValue), order.LastOrDefault() != entry.EditorId);
        menu.Items.Add(new MenuFlyoutSeparator());
        Action(entry.Own ? L("web.settings.homeScreen.deleteRow", "Delete row\u2026") : "Remove from my page\u2026", () => RemoveHomeOnNowAsync(entry, title));
        var more = new Button { Content = new FontIcon { Glyph = "\uE712", FontSize = 16 }, Flyout = menu, Style = (Style)Application.Current.Resources["GhostButtonStyle"], Padding = new Thickness(5) };
        AutomationProperties.SetName(more, $"More actions for {title}");
        Grid.SetColumn(more, 4);
        grid.Children.Add(more);

        row.Child = grid;
        row.SizeChanged += (_, args) => art.Visibility = !entry.Shown || args.NewSize.Width < 480 ? Visibility.Collapsed : Visibility.Visible;
        AcceptHomeRowDrop(row, entry.EditorId, title);
        return row;
    }

    // Dropping a section or a row on another puts it in that one's place.
    private void AcceptHomeRowDrop(Border row, string targetId, string title)
    {
        row.DragOver += (_, args) =>
        {
            if (!ViewModel.CanEditHomeSections || !args.DataView.Contains(StandardDataFormats.Text)) return;
            args.AcceptedOperation = DataPackageOperation.Move;
            args.DragUIOverride.Caption = $"Move before {title}";
        };
        row.Drop += async (_, args) =>
        {
            var api = App.Services.GetRequiredService<SettingsApi>();
            var context = api.CaptureContext();
            if (!ViewModel.CanEditHomeSections || !args.DataView.Contains(StandardDataFormats.Text)) return;
            var sourceId = await args.DataView.GetTextAsync();
            if (!api.IsCurrentContext(context) || sourceId == targetId) return;
            var order = ViewModel.HomeRowOrder;
            if (order.Contains(sourceId) && order.IndexOf(targetId) is var index && index >= 0)
                await ViewModel.MoveHomeRowAsync(sourceId, index);
        };
    }

    private async Task EditHomeOnNowAsync(HomeOnNowEditRow entry)
    {
        if (!ViewModel.CanEditHomeSections || !entry.Own || XamlRoot is not { } root) return;
        var api = App.Services.GetRequiredService<SettingsApi>(); var context = api.CaptureContext();
        var form = await RecipeGalleryDialog.ShowOnNowEditorAsync(root, entry);
        if (form == null || !_layoutTransferActive || !api.IsCurrentContext(context) || !ViewModel.CanEditHomeSections) return;
        if (!ViewModel.HomeOnNowRows.Any(row => row.EditorId == entry.EditorId))
        {
            App.Services.GetRequiredService<SiloPlayer.Services.ToastService>().Error("This row was removed while you were editing it.");
            return;
        }
        await ViewModel.ChangeHomeOnNowRowAsync(entry.EditorId,
            current => current with { Title = form.Title, Source = form.Source, ItemLimit = form.ItemLimit });
    }

    private async Task RemoveHomeOnNowAsync(HomeOnNowEditRow entry, string title)
    {
        if (!ViewModel.CanEditHomeSections) return;
        var api = App.Services.GetRequiredService<SettingsApi>(); var context = api.CaptureContext(); var scope = ViewModel.SelectedScope;
        var dialog = new ContentDialog
        {
            Title = entry.Own ? "Delete row?" : "Remove from my page?",
            Content = entry.Own ? $"Delete \u201c{title}\u201d from this profile?" : $"Remove \u201c{title}\u201d from this profile's page? You can bring it back by resetting the page.",
            PrimaryButtonText = entry.Own ? L("web.home.rows.deleteRow", "Delete row") : L("web.home.rows.remove.confirm", "Remove row"),
            CloseButtonText = L("common.cancel", "Cancel"), XamlRoot = XamlRoot,
            DefaultButton = ContentDialogButton.Close, PrimaryButtonStyle = (Style)Application.Current.Resources["DestructiveButtonStyle"],
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || !_layoutTransferActive || !api.IsCurrentContext(context)
            || scope != ViewModel.SelectedScope || !ViewModel.CanEditHomeSections) return;
        await ViewModel.RemoveHomeOnNowRowAsync(entry.EditorId);
    }
}
