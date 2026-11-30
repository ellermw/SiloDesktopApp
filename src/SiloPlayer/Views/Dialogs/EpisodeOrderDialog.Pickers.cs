using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Views.Dialogs;

internal sealed partial class EpisodeOrderDialog
{
    private readonly StackPanel _editorControls = new() { Spacing = 18 };
    private readonly Grid _pickerRow = new() { ColumnSpacing = 12, RowSpacing = 10 };
    private readonly Grid _layoutOptions = new() { ColumnSpacing = 5, RowSpacing = 5 };
    private readonly StackPanel _fileControls = new();
    private readonly StackPanel _orderValue = new() { Spacing = 3 };
    private readonly StackPanel _fileValue = new() { Spacing = 3 };
    private readonly StackPanel _orderOptions = new() { Spacing = 10 };
    private readonly StackPanel _fileOptions = new() { Spacing = 5 };
    private readonly StackPanel _previewStatus = new() { Spacing = 10, HorizontalAlignment = HorizontalAlignment.Center };
    private Button _orderTrigger = null!, _fileTrigger = null!, _compact = null!;
    private Flyout _orderFlyout = null!, _fileFlyout = null!;
    private ScrollViewer _orderScroll = null!, _fileScroll = null!;
    private bool _orderFlyoutOpen, _fileFlyoutOpen;

    private void InitializePickers()
    {
        _orderTrigger = PickerButton(_orderValue, "episode-order-picker");
        _fileTrigger = PickerButton(_fileValue, "episode-order-files");
        _compact = Command("", "episode-order-files-compact");
        _compact.Click += (_, _) => Edit(state => state.RevealFiles());
        _fileControls.Children.Add(_compact);
        _fileControls.Children.Add(_fileTrigger);
        _pickerRow.Children.Add(_orderTrigger);
        _pickerRow.Children.Add(_fileControls);
        _pickerRow.Children.Add(_layoutOptions);
        _editorControls.Children.Add(_pickerRow);
        _editorControls.Children.Add(_previewStatus);
        _workspace.Children.Add(_editorControls);
        _orderScroll = Scroll(_orderOptions);
        _fileScroll = Scroll(_fileOptions);
        _orderFlyout = PickerFlyout(_orderScroll);
        _fileFlyout = PickerFlyout(_fileScroll);
        _orderTrigger.Flyout = _orderFlyout;
        _fileTrigger.Flyout = _fileFlyout;
        _orderFlyout.Opening += (_, _) => { _orderFlyoutOpen = true; RenderOrderOptions(); };
        _orderFlyout.Opened += (_, _) => _accessibility?.ApplySaved(_orderScroll);
        _orderFlyout.Closed += (_, _) => _orderFlyoutOpen = false;
        _fileFlyout.Opening += (_, _) => { _fileFlyoutOpen = true; RenderFileOptions(); };
        _fileFlyout.Opened += (_, _) => _accessibility?.ApplySaved(_fileScroll);
        _fileFlyout.Closed += (_, _) => _fileFlyoutOpen = false;
    }

    private void RenderPickers()
    {
        if (_orderTrigger == null) return;
        _editorControls.Visibility = _state == null ? Visibility.Collapsed : Visibility.Visible;
        if (_state == null)
        {
            if (_workspace.Children.Count > 1) _workspace.Children.RemoveAt(1);
            var status = _readFailed
                ? (FrameworkElement)Text(T("order.failed"), 14, muted: true)
                : new ProgressRing { Width = 22, Height = 22, IsActive = true };
            status.HorizontalAlignment = HorizontalAlignment.Center;
            status.Margin = new Thickness(0, 48, 0, 0);
            _workspace.Children.Add(status);
            return;
        }
        if (_workspace.Children.Count > 1) _workspace.Children.RemoveAt(1);
        var state = _state;
        _editorControls.IsHitTestVisible = !_saving;
        _orderTrigger.IsEnabled = _fileTrigger.IsEnabled = _compact.IsEnabled = !_saving;
        _orderTrigger.MaxWidth = _narrow ? double.PositiveInfinity : 425;
        _fileTrigger.MaxWidth = _narrow ? double.PositiveInfinity : 375;
        _compact.Visibility = state.ShowFiles ? Visibility.Collapsed : Visibility.Visible;
        _fileTrigger.Visibility = state.ShowFiles ? Visibility.Visible : Visibility.Collapsed;
        var compact = (TextBlock)_compact.Content;
        var fileNaming = T("files.compact", ("naming", state.FileLabel));
        var change = T("change");
        compact.Inlines.Clear();
        compact.Inlines.Add(new Run { Text = fileNaming + "  ", Foreground = Brush("SecondaryTextBrush") });
        compact.Inlines.Add(new Run { Text = change + " ›", Foreground = Brush("AccentBrush") });
        AutomationProperties.SetName(_compact, fileNaming + " " + change);
        AutomationProperties.SetName(_orderTrigger, T("title") + " · " + state.OrderLabel);
        AutomationProperties.SetName(_fileTrigger, T("files.label") + " · " + state.FileLabel);
        FillPickerValue(_orderValue, T("title"), state.OrderLabel, state.Badge(), state.TitleMatchText);
        FillPickerValue(_fileValue, T("files.label"), state.FileLabel);
        SetPickerGrid();
        RenderLayouts();
        if (_orderFlyoutOpen) RenderOrderOptions();
        if (_fileFlyoutOpen) RenderFileOptions();

        _previewStatus.Children.Clear();
        if (_fitsRead != null && state.Fits == null)
        {
            _previewStatus.Children.Add(new ProgressRing { Width = 20, Height = 20, IsActive = true });
            _previewStatus.Children.Add(Text(T("preview.loading"), 13, muted: true));
        }
        else if (_fitsFailed) _previewStatus.Children.Add(Text(T("preview.failed"), 13, muted: true));
    }

    private void SetPickerGrid()
    {
        _pickerRow.ColumnDefinitions.Clear();
        _pickerRow.RowDefinitions.Clear();
        var wide = (XamlRoot?.Size.Width ?? 1100) >= 1100;
        _pickerRow.ColumnDefinitions.Add(new() { Width = new GridLength(wide ? 3 : 1, GridUnitType.Star) });
        if (!_narrow) _pickerRow.ColumnDefinitions.Add(new() { Width = new GridLength(wide ? 2.5 : 1, GridUnitType.Star) });
        if (wide) _pickerRow.ColumnDefinitions.Add(new() { Width = new GridLength(4.5, GridUnitType.Star) });
        _pickerRow.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _pickerRow.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _pickerRow.RowDefinitions.Add(new() { Height = GridLength.Auto });
        Grid.SetColumn(_fileControls, _narrow ? 0 : 1);
        Grid.SetRow(_fileControls, _narrow ? 1 : 0);
        Grid.SetColumn(_layoutOptions, wide ? 2 : 0);
        Grid.SetRow(_layoutOptions, wide ? 0 : _narrow ? 2 : 1);
        Grid.SetColumnSpan(_layoutOptions, !wide && !_narrow ? 2 : 1);
        _orderTrigger.HorizontalAlignment = _fileTrigger.HorizontalAlignment = _narrow ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
        _orderTrigger.VerticalAlignment = _fileControls.VerticalAlignment = VerticalAlignment.Top;
    }

    private void RenderLayouts()
    {
        var state = _state!;
        var focused = FocusedChoice(_layoutOptions);
        _layoutOptions.Children.Clear();
        _layoutOptions.RowDefinitions.Clear();
        _layoutOptions.ColumnDefinitions.Clear();
        _layoutOptions.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        if (!_narrow)
            for (var index = 0; index < 2; index++) _layoutOptions.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        _layoutOptions.MaxWidth = _narrow ? double.PositiveInfinity : 590;
        _layoutOptions.HorizontalAlignment = _narrow ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
        AutomationProperties.SetName(_layoutOptions, T("layout.label"));
        _layoutOptions.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var indexInLayout = 0;
        foreach (var option in state.Layouts)
        {
            var layout = option.Value;
            var item = Radio(option, "episode-order-layout", state.Draft.Layout == layout, _narrow, () => Edit(s => s.ChooseLayout(layout)));
            if (_narrow) _layoutOptions.RowDefinitions.Add(new() { Height = GridLength.Auto });
            Grid.SetRow(item, _narrow ? indexInLayout : 0);
            Grid.SetColumn(item, _narrow ? 0 : indexInLayout);
            _layoutOptions.Children.Add(item);
            indexInLayout++;
        }
        if (!_narrow)
        {
            var help = Text(state.Layouts.First(option => option.Value == state.Draft.Layout).Help ?? "", 12, muted: true);
            _layoutOptions.RowDefinitions.Add(new() { Height = GridLength.Auto });
            Grid.SetColumnSpan(help, 3);
            Grid.SetRow(help, 1);
            _layoutOptions.Children.Add(help);
        }
        RestoreChoiceFocus(_layoutOptions, focused);
    }

    private void RenderOrderOptions()
    {
        if (_state == null) return;
        var state = _state;
        var focused = FocusedChoice(_orderOptions);
        SizePopup(_orderScroll, 650);
        var narrow = (XamlRoot?.Size.Width ?? 1100) < 680;
        var sources = new StackPanel { Spacing = 4 };
        var orders = new StackPanel { Spacing = 4 };
        sources.Children.Add(Caption(T("source.label")));
        orders.Children.Add(Caption(T("order.label")));
        foreach (var source in state.Sources)
            sources.Children.Add(Radio(source, "episode-order-source", source.Value == state.Draft.Source, true,
                () => Edit(s => s.ChooseSource(source.Value))));
        foreach (var order in state.Orders)
            orders.Children.Add(Radio(order, "episode-order-option", order.Value == state.SelectedOrder, true, () =>
            {
                _orderFlyout.Hide();
                Edit(s => s.ChooseOrder(order.Value));
            }));
        orders.Children.Add(Text(state.OrderHelp, 12, muted: true));
        var grid = new Grid { ColumnSpacing = 12, RowSpacing = 14 };
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        if (narrow) { grid.RowDefinitions.Add(new() { Height = GridLength.Auto }); grid.RowDefinitions.Add(new() { Height = GridLength.Auto }); }
        else grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(sources);
        grid.Children.Add(orders);
        Grid.SetRow(orders, narrow ? 1 : 0);
        Grid.SetColumn(orders, narrow ? 0 : 1);
        _orderOptions.Children.Clear();
        _orderOptions.Children.Add(grid);
        if (_orderScroll.IsLoaded) _accessibility?.ApplySaved(_orderScroll);
        RestoreChoiceFocus(_orderOptions, focused);
    }

    private void RenderFileOptions()
    {
        if (_state == null) return;
        var state = _state;
        var focused = FocusedChoice(_fileOptions);
        SizePopup(_fileScroll, 374);
        _fileOptions.Children.Clear();
        foreach (var files in state.FileValues)
        {
            var option = new EpisodeOrderPickerOption(files, EpisodeOrderText.FileOrderLabel(files, state.ChosenOrder));
            _fileOptions.Children.Add(Radio(option, "episode-order-file-option", files == state.Draft.Files, false, () =>
            {
                _fileFlyout.Hide();
                Edit(s => s.ChooseFiles(files));
            }, state.Badge(files)));
        }
        _fileOptions.Children.Add(Text(T("files.help"), 12, muted: true));
        if (_fileScroll.IsLoaded) _accessibility?.ApplySaved(_fileScroll);
        RestoreChoiceFocus(_fileOptions, focused);
    }

    private void SizePopup(ScrollViewer scroll, double maximumWidth)
    {
        var size = XamlRoot?.Size ?? new Windows.Foundation.Size(1100, 840);
        scroll.Width = Math.Min(maximumWidth, Math.Max(160, size.Width - 38));
        scroll.MaxHeight = Math.Max(110, size.Height * .64);
        scroll.Padding = new Thickness(5, 5, 15, 5);
    }

    private RadioButton Radio(EpisodeOrderPickerOption option, string group, bool selected, bool withHelp,
        Action choose, EpisodeOrderFitBadge? badge = null)
    {
        var content = new StackPanel { Spacing = 3 };
        content.Children.Add(Text(option.Label, 13, bold: true));
        if (withHelp && option.Help != null) content.Children.Add(Text(option.Help, 12, muted: true));
        if (badge != null) content.Children.Add(Badge(badge));
        var radio = new RadioButton
        {
            GroupName = group, Content = content, IsChecked = selected, IsEnabled = option.Enabled && !_saving,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(9, 6, 9, 6), MinWidth = 0, MinHeight = 32,
            CornerRadius = new CornerRadius(9), BorderThickness = new Thickness(1),
            BorderBrush = Brush(selected ? "AccentBrush" : "BorderBrush"),
            Background = Brush(selected ? "SurfaceRaisedBrush" : "SurfaceBrush"),
        };
        AutomationProperties.SetName(radio, option.Label);
        AutomationProperties.SetAutomationId(radio, group + "-" + option.Value);
        if (option.Help != null) AutomationProperties.SetHelpText(radio, option.Help);
        radio.Checked += (_, _) => choose();
        return radio;
    }

    private static Button PickerButton(StackPanel body, string id)
    {
        var button = new Button
        {
            Content = body, Style = (Style)Application.Current.Resources["SecondaryButtonStyle"], CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 8, 12, 8), MinWidth = 0, HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        AutomationProperties.SetAutomationId(button, id);
        return button;
    }

    private static Flyout PickerFlyout(ScrollViewer scroll) => new()
    {
        Content = scroll,
        Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft,
        AreOpenCloseAnimationsEnabled = false,
        FlyoutPresenterStyle = new Style(typeof(FlyoutPresenter))
        {
            Setters =
            {
                new Setter(FrameworkElement.MaxWidthProperty, 700d),
                new Setter(Control.PaddingProperty, new Thickness(6)),
            },
        },
    };

    private static void FillPickerValue(StackPanel target, string caption, string value, EpisodeOrderFitBadge? badge = null, string? titles = null)
    {
        target.Children.Clear();
        target.Children.Add(Caption(caption));
        var line = new Grid { ColumnSpacing = 8 };
        line.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        line.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        line.Children.Add(Text(value, 14, bold: true));
        var caret = WebUiIcon.Create("chevron-down", 14, Brush("SecondaryTextBrush"));
        Grid.SetColumn(caret, 1);
        line.Children.Add(caret);
        target.Children.Add(line);
        if (badge != null) target.Children.Add(Badge(badge));
        if (titles != null) target.Children.Add(Text(titles, 11, muted: true));
    }

    private static TextBlock Caption(string label) => Text(Core.Localization.AppStrings.Uppercase(label), 11, muted: true, bold: true);

    private static Border Badge(EpisodeOrderFitBadge badge)
    {
        var key = badge.Success ? "SuccessBrush" : "WarningBrush";
        var label = Text(badge.Text, 11, bold: true);
        label.Foreground = Brush(key);
        return new Border
        {
            Child = label, CornerRadius = new CornerRadius(10), Padding = new Thickness(6, 2, 6, 2),
            HorizontalAlignment = HorizontalAlignment.Left, Background = Tinted(key, .14),
        };
    }
}
