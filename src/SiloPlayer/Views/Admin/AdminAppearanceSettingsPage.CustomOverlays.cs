using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Services;
using U = SiloPlayer.Controls.AdminSettingsUi;
using A = SiloPlayer.Controls.AdminMonitorUi;
using T = SiloPlayer.Core.Services.Admin.AdminAppearanceText;
using OverlayText = SiloPlayer.Core.Services.Admin.AdminAppearanceOverlayText;

namespace SiloPlayer.Views.Admin;

/// <summary>
/// The Custom overlays group (official CustomOverlaysManager.tsx, #6447): the server-defined badges with their default
/// position, default-on switch and delete. Edits apply at once, not through the save bar; definitions are made over the
/// API. Rows are kept and updated in place.
/// </summary>
public sealed partial class AdminAppearanceSettingsPage
{
    private static readonly (string Value, string Key)[] CustomOverlayPositions =
    [
        ("top-left", "topLeft"), ("left-edge", "leftEdge"), ("right-edge", "rightEdge"), ("bottom-left", "bottomLeft"), ("bottom-right", "bottomRight"),
    ];

    private sealed record CustomOverlayRow(Border Root, TextBlock Name, TextBlock Source, TextBlock Count, TextBlock Description,
        Grid Error, ComboBox Position, ToggleSwitch Show, Button Delete);

    private readonly Dictionary<string, CustomOverlayRow> _customRows = new(StringComparer.Ordinal);
    private readonly StackPanel _customList = new();
    private readonly TextBlock _customLoading = U.Text(T.T("web.admin.settings.appearance.customOverlays.loading"), 14, true);
    private readonly Button _customRetry = U.Action(AdminText.T("common.retry"), "AppearanceCustomOverlaysRetry");
    private FrameworkElement _customError = null!;
    private FrameworkElement _customEmpty = null!;
    private FrameworkElement _customFrame = null!;
    /// <summary>Writes are serialized. On departure wait for the last one before refreshing the app's cards.</summary>
    private Task? _customOverlayWrite;

    private AdminSettingsGroup BuildCustomOverlays()
    {
        var group = new AdminSettingsGroup(T.T("web.admin.settings.appearance.customOverlays.group"));
        AutomationProperties.SetAutomationId(group, "AppearanceCustomOverlays");
        var content = new StackPanel { Spacing = 16 };
        content.Children.Add(CustomOverlayDescription());

        AutomationProperties.SetAutomationId(_customLoading, "AppearanceCustomOverlaysLoading");
        content.Children.Add(_customLoading);

        var failure = new Grid { ColumnSpacing = 8 };
        failure.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        failure.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        failure.Children.Add(A.Icon("alert-circle", 16, A.Destructive));
        var reason = U.Text(T.T("web.common.ui.loadError.generic"));
        reason.Foreground = A.Solid(A.Destructive);
        AutomationProperties.SetAutomationId(reason, "AppearanceCustomOverlaysError");
        AutomationProperties.SetLiveSetting(reason, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        Grid.SetColumn(reason, 1);
        failure.Children.Add(reason);
        var errorLine = new LogsWrapPanel { Spacing = 12, CenterItemsVertically = true, TrailingActions = _customRetry };
        errorLine.Children.Add(failure);
        errorLine.Children.Add(_customRetry);
        _customRetry.Click += async (_, _) =>
        {
            if (_controller is { } controller) await controller.RetryCustomOverlaysAsync();
        };
        _customError = AdminLibrariesUi.DashedFrame(new Border { Child = errorLine, Padding = new(16) }, 8, U.Brush("BorderBrush"), null);
        content.Children.Add(_customError);

        var empty = U.Text(T.T("web.admin.settings.appearance.customOverlays.empty"), 14, true);
        AutomationProperties.SetAutomationId(empty, "AppearanceCustomOverlaysEmpty");
        _customEmpty = AdminLibrariesUi.DashedFrame(new Border { Child = empty, Padding = new(16, 20, 16, 20) }, 8, U.Brush("BorderBrush"), null);
        content.Children.Add(_customEmpty);

        _customFrame = new Border { Child = _customList, CornerRadius = new(12), BorderThickness = new(1), BorderBrush = U.Brush("BorderBrush") };
        AutomationProperties.SetAutomationId(_customFrame, "AppearanceCustomOverlaysList");
        content.Children.Add(_customFrame);

        _customError.Visibility = _customEmpty.Visibility = _customFrame.Visibility = Visibility.Collapsed;
        group.Add(new Border { Child = content, Padding = new(0, 14, 0, 14) });
        return group;
    }

    /// <summary>The official sentence with its one code span, the key scope, in the foreground colour.</summary>
    private static TextBlock CustomOverlayDescription()
    {
        var pattern = T.T("web.admin.settings.appearance.customOverlays.description");
        var text = U.Text("", 13, true);
        var start = pattern.IndexOf("<code>", StringComparison.Ordinal);
        var end = pattern.IndexOf("</code>", StringComparison.Ordinal);
        if (start >= 0 && end > start)
        {
            var code = pattern[(start + "<code>".Length)..end];
            text.Inlines.Add(new Run { Text = pattern[..start] });
            text.Inlines.Add(new Run { Text = code, FontFamily = new FontFamily("Consolas"), FontSize = 12, Foreground = U.Brush("PrimaryTextBrush") });
            text.Inlines.Add(new Run { Text = pattern[(end + "</code>".Length)..] });
        }
        else text.Text = pattern;
        text.MaxWidth = 672;
        text.HorizontalAlignment = HorizontalAlignment.Left;
        AutomationProperties.SetAutomationId(text, "AppearanceCustomOverlaysDescription");
        return text;
    }

    private void RenderCustomOverlays(AdminAppearanceSettingsState state, bool shown)
    {
        var custom = state.CustomOverlays;
        _customGroup.Visibility = shown && custom.Supported ? Visibility.Visible : Visibility.Collapsed;
        _customLoading.Visibility = !custom.Failed && custom.Items == null ? Visibility.Visible : Visibility.Collapsed;
        _customError.Visibility = custom.Failed ? Visibility.Visible : Visibility.Collapsed;
        _customRetry.IsEnabled = !custom.Reading;
        _customEmpty.Visibility = !custom.Failed && custom.Items is { Count: 0 } ? Visibility.Visible : Visibility.Collapsed;
        _customFrame.Visibility = !custom.Failed && custom.Items is { Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        var items = custom.Items ?? [];
        var slugs = items.Select(item => item.Slug).ToHashSet(StringComparer.Ordinal);
        foreach (var slug in _customRows.Keys.Where(slug => !slugs.Contains(slug)).ToArray())
        {
            _customList.Children.Remove(_customRows[slug].Root);
            _customRows.Remove(slug);
        }
        // One edit at a time across all rows, and every row control waits for it.
        var editable = state.Owner?.IsCurrent == true && custom.PendingSlug == null;
        for (var index = 0; index < items.Count; index++)
        {
            var overlay = items[index];
            if (!_customRows.TryGetValue(overlay.Slug, out var row)) _customRows.Add(overlay.Slug, row = CreateCustomOverlayRow(overlay.Slug));
            var at = _customList.Children.IndexOf(row.Root);
            if (at < 0) _customList.Children.Insert(index, row.Root);
            else if (at != index) _customList.Children.Move((uint)at, (uint)index);
            row.Root.BorderThickness = new(0, 0, 0, index == items.Count - 1 ? 0 : 1);
            UpdateCustomOverlayRow(row, overlay, custom, editable);
        }
    }

    private void UpdateCustomOverlayRow(CustomOverlayRow row, AdminCustomOverlay overlay, AdminCustomOverlaysState custom, bool editable)
    {
        row.Name.Text = overlay.Name;
        row.Delete.Tag = overlay;
        row.Source.Text = overlay.Source == "items"
            ? string.IsNullOrEmpty(overlay.ManagedBy) ? T.T("web.admin.settings.appearance.customOverlays.source.apiItems")
                : T.T("web.admin.settings.appearance.customOverlays.source.apiManaged", ("tool", overlay.ManagedBy))
            : T.T("web.admin.settings.appearance.customOverlays.source.collection");
        row.Count.Text = T.T("web.admin.settings.appearance.customOverlays.titleCount",
            ("count", overlay.ItemCount), ("count_text", AdminText.FormatNumber(overlay.ItemCount)));
        row.Description.Text = overlay.Description ?? "";
        row.Description.Visibility = string.IsNullOrEmpty(overlay.Description) ? Visibility.Collapsed : Visibility.Visible;
        row.Error.Visibility = overlay.LastErrorCode == "collection_deleted" ? Visibility.Visible : Visibility.Collapsed;

        // The row being saved keeps showing the choice just made; a refusal puts the server's value back.
        var pending = custom.PendingSlug == overlay.Slug ? custom.PendingPatch : null;
        var position = pending?.DefaultPosition ?? overlay.DefaultPosition;
        row.Position.SelectedItem = row.Position.Items.Cast<ComboBoxItem>().FirstOrDefault(item => item.Tag as string == position);
        row.Show.IsOn = pending?.DefaultEnabled ?? overlay.DefaultEnabled;
        row.Position.IsEnabled = row.Show.IsEnabled = row.Delete.IsEnabled = editable;
        row.Delete.Opacity = editable ? 1 : .5;
        AutomationProperties.SetName(row.Position, OverlayText.T("web.admin.settings.appearance.overlays.position", ("label", overlay.Name)));
        AutomationProperties.SetName(row.Show, OverlayText.T("web.admin.settings.appearance.overlays.show", ("label", overlay.Name)));
        AutomationProperties.SetName(row.Delete, T.T("web.admin.settings.appearance.customOverlays.deleteLabel", ("name", overlay.Name)));
    }

    private CustomOverlayRow CreateCustomOverlayRow(string slug)
    {
        var name = U.Text("", 14);
        name.FontWeight = FontWeights.Medium;
        name.TextReadingOrder = TextReadingOrder.DetectFromContent;
        AutomationProperties.SetAutomationId(name, "AppearanceCustomOverlayName-" + slug);
        var source = U.Text("", 11, true);
        source.FontWeight = FontWeights.Medium;
        source.TextWrapping = TextWrapping.NoWrap;
        source.TextTrimming = TextTrimming.CharacterEllipsis;
        AutomationProperties.SetAutomationId(source, "AppearanceCustomOverlaySource-" + slug);
        var count = U.Text("", 12, true);
        count.TextWrapping = TextWrapping.NoWrap;
        Typography.SetNumeralAlignment(count, FontNumeralAlignment.Tabular);
        AutomationProperties.SetAutomationId(count, "AppearanceCustomOverlayCount-" + slug);
        var heading = new LogsWrapPanel { Spacing = 8, RowSpacing = 4, CenterItemsVertically = true };
        heading.Children.Add(name);
        heading.Children.Add(new Border { Child = source, Padding = new(8, 2, 8, 2), CornerRadius = new(10), Background = U.Brush("MutedBrush") });
        heading.Children.Add(count);
        var description = U.Text("", 12, true);
        description.TextReadingOrder = TextReadingOrder.DetectFromContent;
        AutomationProperties.SetAutomationId(description, "AppearanceCustomOverlayDescription-" + slug);
        var error = new Grid { ColumnSpacing = 6, Visibility = Visibility.Collapsed };
        error.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        error.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        var mark = A.Icon("alert-circle", 14, A.Destructive);
        mark.VerticalAlignment = VerticalAlignment.Top;
        mark.Margin = new(0, 1, 0, 0);
        error.Children.Add(mark);
        var status = U.Text(T.T("web.admin.settings.appearance.customOverlays.statusError.collectionDeleted"), 12);
        status.Foreground = A.Solid(A.Destructive);
        AutomationProperties.SetAutomationId(status, "AppearanceCustomOverlayStatus-" + slug);
        Grid.SetColumn(status, 1);
        error.Children.Add(status);
        var labels = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(heading);
        labels.Children.Add(description);
        labels.Children.Add(error);

        var position = U.Select("", "AppearanceCustomOverlayPosition-" + slug,
            CustomOverlayPositions.Select(option => (option.Value, OverlayText.T("web.settings.overlays.position." + option.Key))));
        position.Width = double.NaN;
        position.MinWidth = 144;
        position.HorizontalAlignment = HorizontalAlignment.Left;
        // The switch template keeps 12 after its track for the empty state text; the delete button sits the official 8 away.
        var show = new ToggleSwitch { OnContent = "", OffContent = "", MinWidth = 0, Margin = new(0, 0, -12, 0), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAutomationId(show, "AppearanceCustomOverlayShow-" + slug);
        var delete = new Button
        {
            Content = A.Icon("trash-2", 16, U.Brush("PrimaryTextBrush")), Width = 36, Height = 36, MinWidth = 0, Padding = new(0),
            CornerRadius = new(10), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new(0),
        };
        // A ghost button: disabled it fades, and draws no fill.
        foreach (var key in new[] { "ButtonBackgroundDisabled", "ButtonBorderBrushDisabled" })
            delete.Resources[key] = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        AutomationProperties.SetAutomationId(delete, "AppearanceCustomOverlayDelete-" + slug);
        // A control disabled while a change is sent keeps the keyboard focus, so nothing scrolls to another one.
        position.AllowFocusWhenDisabled = show.AllowFocusWhenDisabled = delete.AllowFocusWhenDisabled = true;
        position.SelectionChanged += (_, _) =>
        {
            if (_syncing || (position.SelectedItem as ComboBoxItem)?.Tag is not string value) return;
            if (CustomOverlay(slug) is { } overlay && overlay.DefaultPosition != value) _ = ChangeCustomOverlayAsync(overlay, new(DefaultPosition: value));
        };
        show.Toggled += (_, _) =>
        {
            if (_syncing) return;
            if (CustomOverlay(slug) is { } overlay && overlay.DefaultEnabled != show.IsOn) _ = ChangeCustomOverlayAsync(overlay, new(DefaultEnabled: show.IsOn));
        };
        delete.Click += async (_, _) =>
        {
            if (delete.Tag is AdminCustomOverlay overlay) await DeleteCustomOverlayAsync(overlay);
        };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        actions.Children.Add(position);
        actions.Children.Add(show);
        actions.Children.Add(delete);

        var layout = new Grid { ColumnSpacing = 12, RowSpacing = 12 };
        layout.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        layout.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        layout.Children.Add(labels);
        layout.Children.Add(actions);
        var root = new Border { Child = layout, Padding = new(16, 12, 16, 12), BorderBrush = A.Solid(A.Border, .5) };
        AutomationProperties.SetAutomationId(root, "AppearanceCustomOverlayRow-" + slug);
        // Official sm: the controls sit beside the text from a 640 window, under it below that.
        void Reflow()
        {
            var wide = (XamlRoot?.Size.Width ?? ActualWidth) >= 640;
            Grid.SetColumn(actions, wide ? 1 : 0);
            Grid.SetRow(actions, wide ? 0 : 1);
            Grid.SetColumnSpan(labels, wide ? 1 : 2);
            Grid.SetColumnSpan(actions, wide ? 1 : 2);
        }
        root.SizeChanged += (_, _) => Reflow();
        root.Loading += (_, _) => Reflow();
        return new(root, name, source, count, description, error, position, show, delete);
    }

    private AdminCustomOverlay? CustomOverlay(string slug) => _controller?.State.CustomOverlays.Items?.FirstOrDefault(item => item.Slug == slug);

    private async Task ChangeCustomOverlayAsync(AdminCustomOverlay overlay, AdminCustomOverlayPatch? patch)
    {
        var controller = _controller;
        if (controller == null || !_active || _customOverlayWrite is { IsCompleted: false }) return;
        var epoch = _authority.Epoch;
        bool SameAdmin() => _authority.Epoch == epoch && _authority.IsAvailable;
        try
        {
            var write = patch == null ? controller.DeleteCustomOverlayAsync(overlay) : controller.UpdateCustomOverlayAsync(overlay.Slug, patch);
            _customOverlayWrite = write;
            if (await write is { } message && SameAdmin())
                App.Services.GetService<ToastService>()?.Error(message, isCurrent: SameAdmin);
        }
        catch (OperationCanceledException) { }
        finally { if (ReferenceEquals(controller, _controller)) QueueRender(); }
    }

    /// <summary>The official destructive confirmation; it stays open, with its button busy, until the server has answered.</summary>
    private async Task DeleteCustomOverlayAsync(AdminCustomOverlay overlay)
    {
        var controller = _controller;
        if (controller == null || _dialog != null || XamlRoot == null || controller.State.CustomOverlays.PendingSlug != null) return;
        ContentDialog? dialog = null;
        try
        {
            using var action = controller.CaptureAction();
            Button DialogAction(string label, string style, string id)
            {
                var button = new Button
                {
                    Content = label, Style = (Style)Application.Current.Resources[style],
                    MinWidth = 0, Height = 36, Padding = new(12, 0, 12, 0), CornerRadius = new(10), UseSystemFocusVisuals = true,
                };
                AutomationProperties.SetName(button, label);
                AutomationProperties.SetAutomationId(button, id);
                return button;
            }
            var confirmLabel = T.T("web.admin.settings.appearance.customOverlays.deleteConfirm.confirm");
            var cancel = DialogAction(AdminText.T("common.cancel"), "OutlineButtonStyle", "AppearanceCustomOverlayDeleteCancel");
            var confirm = DialogAction(confirmLabel, "DestructiveButtonStyle", "AppearanceCustomOverlayDeleteConfirm");
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
            actions.Children.Add(cancel);
            actions.Children.Add(confirm);
            var content = new StackPanel { Spacing = 24 };
            content.Children.Add(U.Text(T.T("web.admin.settings.appearance.customOverlays.deleteConfirm.description")));
            content.Children.Add(actions);
            var shown = dialog = new ContentDialog
            {
                XamlRoot = XamlRoot, Content = content,
                Title = T.T("web.admin.settings.appearance.customOverlays.deleteConfirm.title", ("name", overlay.Name)),
            };
            shown.Resources["ContentDialogMaxWidth"] = 512d;
            AutomationProperties.SetAutomationId(shown, "AppearanceCustomOverlayDeleteDialog");
            var sent = false;
            cancel.Click += (_, _) => { if (!sent) shown.Hide(); };
            shown.Closing += (_, args) =>
            {
                // HideDialog clears _dialog first on authority loss or page departure.
                if (sent && ReferenceEquals(_dialog, shown)) args.Cancel = true;
            };
            confirm.Click += async (_, _) =>
            {
                if (sent || !_active || !action.IsCurrent || !ReferenceEquals(controller, _controller)) return;
                sent = true;
                cancel.IsEnabled = false;
                var busy = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                busy.Children.Add(A.Spinner(12, Microsoft.UI.Colors.White, "loader-circle"));
                busy.Children.Add(new TextBlock { Text = confirmLabel });
                confirm.Content = busy;
                confirm.IsEnabled = false;
                try { await ChangeCustomOverlayAsync(overlay, null); }
                finally
                {
                    if (ReferenceEquals(_dialog, shown)) HideDialog();
                }
            };
            var queue = DispatcherQueue;
            shown.Opened += (_, _) => queue.TryEnqueue(() => { if (ReferenceEquals(_dialog, shown)) cancel.Focus(FocusState.Programmatic); });
            _dialog = shown;
            await shown.ShowAsync();
        }
        catch (OperationCanceledException) { }
        catch (System.Runtime.InteropServices.COMException) { /* Another dialog is open. */ }
        finally { if (ReferenceEquals(_dialog, dialog)) _dialog = null; }
    }

    /// <summary>
    /// Cards in the app follow a changed definition. Read once the page is left, so the badge thumbnails and preview here do
    /// not reload for a change they never draw; the overlay service is the whole app's, so leaving does not cancel it.
    /// </summary>
    private async Task ReloadCardOverlayConfigurationAsync(Task write)
    {
        try
        {
            await write;
            await _overlays.ReloadConfigurationAsync();
        }
        catch { /* The change is already stored; cards follow at the next load. */ }
    }
}
