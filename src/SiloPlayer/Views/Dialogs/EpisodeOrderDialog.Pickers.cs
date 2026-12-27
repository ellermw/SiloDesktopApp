using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Views.Dialogs;

internal sealed partial class EpisodeOrderDialog
{
    private readonly Grid _editorControls = new();
    private readonly Grid _pickerRow = new() { ColumnSpacing = 12, RowSpacing = 10 };
    private readonly Grid _layoutOptions = new() { ColumnSpacing = 5, RowSpacing = 5 };
    private readonly StackPanel _fileControls = new();
    private readonly StackPanel _orderValue = new() { Spacing = 3 };
    private readonly StackPanel _fileValue = new() { Spacing = 3 };
    private readonly StackPanel _orderOptions = new() { Spacing = 10 };
    private readonly StackPanel _fileOptions = new() { Spacing = 5 };
    private Button _orderTrigger = null!, _fileTrigger = null!, _compact = null!;
    private Flyout _orderFlyout = null!, _fileFlyout = null!;
    private ScrollViewer _orderScroll = null!, _fileScroll = null!;
    private bool _orderFlyoutOpen, _fileFlyoutOpen;
    private ControlTemplate? _plainRadio;
    // A closing dialog stays mounted for a moment and still follows a window resize. With shared group
    // names, the radios it rebuilds then would clear the selection of the dialog opened after it.
    private readonly string _radioScope = "-" + Guid.NewGuid().ToString("N");

    private ControlTemplate PlainRadio => _plainRadio ??= (ControlTemplate)XamlReader.Load("""
        <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                         xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="RadioButton">
            <Border Background="{TemplateBinding Background}" BorderBrush="{TemplateBinding BorderBrush}"
                    BorderThickness="{TemplateBinding BorderThickness}" CornerRadius="{TemplateBinding CornerRadius}"
                    Padding="{TemplateBinding Padding}">
                <ContentPresenter x:Name="ChoiceContent" Content="{TemplateBinding Content}"
                                  HorizontalAlignment="{TemplateBinding HorizontalContentAlignment}"
                                  VerticalAlignment="{TemplateBinding VerticalContentAlignment}" />
            </Border>
        </ControlTemplate>
        """);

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
        _editorControls.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _editorControls.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        _pickerRow.Margin = new Thickness(0, 0, 0, 18);
        Grid.SetRow(_previewHost, 1);
        Grid.SetRow(_arrangerHost, 1);
        _editorControls.Children.Add(_pickerRow);
        _editorControls.Children.Add(_previewHost);
        _editorControls.Children.Add(_arrangerHost);
        _workspace.Children.Add(_editorControls);
        _orderScroll = Scroll(_orderOptions);
        _fileScroll = Scroll(_fileOptions);
        _orderScroll.Background = _fileScroll.Background = Brush("SurfaceBrush");
        _orderFlyout = PickerFlyout(_orderScroll);
        _fileFlyout = PickerFlyout(_fileScroll);
        _orderTrigger.Flyout = _orderFlyout;
        _fileTrigger.Flyout = _fileFlyout;
        _orderFlyout.Opening += (_, _) => { _orderFlyoutOpen = true; RenderOrderOptions(); };
        _orderFlyout.Closed += (_, _) => _orderFlyoutOpen = false;
        _fileFlyout.Opening += (_, _) => { _fileFlyoutOpen = true; RenderFileOptions(); };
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
        _orderTrigger.MinWidth = _fileTrigger.MinWidth = _narrow ? 0 : 240;
        _compact.Visibility = state.ShowFiles ? Visibility.Collapsed : Visibility.Visible;
        _fileTrigger.Visibility = state.ShowFiles ? Visibility.Visible : Visibility.Collapsed;
        var compact = (TextBlock)_compact.Content;
        var fileNaming = T("files.compact", ("naming", state.FileLabel));
        var change = T("change");
        compact.Inlines.Clear();
        compact.Inlines.Add(new Run { Text = fileNaming + "  ", Foreground = Brush("SecondaryTextBrush") });
        compact.Inlines.Add(new Run { Text = change + " ›", Foreground = Brush("AccentTextBrush") });
        AutomationProperties.SetName(_compact, fileNaming + " " + change);
        AutomationProperties.SetName(_orderTrigger, T("title") + " · " + state.OrderLabel);
        AutomationProperties.SetName(_fileTrigger, T("files.label") + " · " + state.FileLabel);
        FillPickerValue(_orderValue, T("title"), state.OrderLabel, state.Badge(), state.TitleMatchText);
        FillPickerValue(_fileValue, T("files.label"), state.FileLabel);
        SetPickerGrid();
        RenderLayouts();
        if (_orderFlyoutOpen) RenderOrderOptions();
        if (_fileFlyoutOpen) RenderFileOptions();

        RenderLayoutBody(state);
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
        _orderTrigger.HorizontalAlignment = HorizontalAlignment.Stretch;
        _fileTrigger.HorizontalAlignment = _narrow ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
        _orderTrigger.VerticalAlignment = _fileControls.VerticalAlignment = VerticalAlignment.Top;
    }

    private void RenderLayouts()
    {
        var state = _state!;
        var focused = FocusedChoice(_layoutOptions);
        _layoutOptions.Children.Clear();
        _layoutOptions.RowDefinitions.Clear();
        var choices = new Grid { ColumnSpacing = 2, RowSpacing = 6 };
        choices.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        if (!_narrow)
            for (var index = 0; index < 2; index++) choices.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        _layoutOptions.MaxWidth = _narrow ? double.PositiveInfinity : 590;
        _layoutOptions.HorizontalAlignment = HorizontalAlignment.Stretch;
        AutomationProperties.SetName(_layoutOptions, T("layout.label"));
        _layoutOptions.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var indexInLayout = 0;
        foreach (var option in state.Layouts)
        {
            var layout = option.Value;
            var item = Radio(option, "episode-order-layout", state.Draft.Layout == layout, _narrow, () => Edit(s => s.ChooseLayout(layout)));
            if (_narrow) choices.RowDefinitions.Add(new() { Height = GridLength.Auto });
            Grid.SetRow(item, _narrow ? indexInLayout : 0);
            Grid.SetColumn(item, _narrow ? 0 : indexInLayout);
            choices.Children.Add(item);
            indexInLayout++;
        }
        if (_narrow) _layoutOptions.Children.Add(choices);
        else
        {
            var pill = new Border { Child = choices, Padding = new Thickness(4), CornerRadius = new CornerRadius(12),
                BorderThickness = new Thickness(1), BorderBrush = Brush("BorderBrush"), Background = Brush("SurfaceBrush") };
            AutomationProperties.SetAutomationId(pill, "episode-order-layout-pill");
            _layoutOptions.Children.Add(pill);
            var help = Text(state.Layouts.First(option => option.Value == state.Draft.Layout).Help ?? "", 12, muted: true);
            _layoutOptions.RowDefinitions.Add(new() { Height = GridLength.Auto });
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
        var segment = group == "episode-order-layout" && !_narrow;
        var phoneLayout = group == "episode-order-layout" && _narrow;
        var source = group == "episode-order-source";
        var order = group == "episode-order-option";
        var content = new StackPanel { Spacing = 2 };
        var label = Text(option.Label, 14, bold: true);
        content.Children.Add(label);
        if (withHelp && option.Help != null) content.Children.Add(Text(option.Help, 12, muted: true));
        FrameworkElement body = content;
        if (badge != null || selected && (order || group == "episode-order-file-option"))
        {
            var line = new Grid { ColumnSpacing = 8 };
            line.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            line.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            line.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            line.Children.Add(content);
            if (badge != null)
            {
                var fit = Badge(badge);
                Grid.SetColumn(fit, 1);
                fit.VerticalAlignment = VerticalAlignment.Center;
                line.Children.Add(fit);
            }
            if (selected)
            {
                var check = WebUiIcon.Create("check", 16, Brush("PrimaryTextBrush"));
                AutomationProperties.SetAutomationId(check, group + "-indicator");
                Grid.SetColumn(check, 2);
                line.Children.Add(check);
            }
            body = line;
        }
        var normal = selected
            ? segment ? Brush("PrimaryTextBrush") : source ? Tinted("PrimaryTextBrush", .10) : Brush("SurfaceRaisedBrush")
            : Tinted("PrimaryTextBrush", 0);
        var radio = new RadioButton
        {
            GroupName = group + _radioScope, Content = body, IsChecked = selected, IsEnabled = option.Enabled && !_saving,
            Opacity = option.Enabled ? 1 : .55,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = segment ? new Thickness(8, 4, 8, 4) : new Thickness(12, 8, 12, 8),
            MinWidth = 0, MinHeight = segment ? 36 : 32,
            CornerRadius = new CornerRadius(phoneLayout ? 12 : 8), BorderThickness = new Thickness(phoneLayout || source ? 1 : 0),
            BorderBrush = phoneLayout ? selected ? Tinted("PrimaryTextBrush", .70) : Brush("BorderBrush")
                : Tinted("PrimaryTextBrush", selected ? .30 : 0),
            Background = phoneLayout && !selected ? Brush("SurfaceBrush") : normal,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        if (!phoneLayout)
        {
            radio.Template = PlainRadio;
            radio.UseSystemFocusVisuals = true;
            radio.PointerEntered += (_, _) =>
            {
                if (selected || !radio.IsEnabled) return;
                if (segment) label.Foreground = Brush("PrimaryTextBrush");
                else radio.Background = Tinted("SurfaceRaisedBrush", .50);
            };
            radio.PointerExited += (_, _) =>
            {
                radio.Background = normal;
                if (segment && !selected) label.Foreground = Brush("SecondaryTextBrush");
            };
        }
        if (segment)
        {
            radio.VerticalAlignment = VerticalAlignment.Stretch;
            label.TextAlignment = TextAlignment.Center;
            label.Foreground = Brush(selected ? "SurfaceBrush" : "SecondaryTextBrush");
        }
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
            Content = body, Style = (Style)Application.Current.Resources["SecondaryButtonStyle"], CornerRadius = new CornerRadius(12),
            Padding = new Thickness(12, 6, 12, 6), MinWidth = 0, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            BorderThickness = new Thickness(1), BorderBrush = Brush("BorderBrush"), Background = Brush("SurfaceBrush"),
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
                new Setter(Control.BackgroundProperty, Brush("SurfaceBrush")),
            },
        },
    };

    private void FillPickerValue(StackPanel target, string caption, string value, EpisodeOrderFitBadge? badge = null, string? titles = null)
    {
        target.Children.Clear();
        target.Children.Add(Caption(caption, 10));
        var line = new Grid { ColumnSpacing = 8 };
        line.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        line.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        line.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var valueText = Text(value, 14, bold: true);
        valueText.MaxLines = 1;
        valueText.TextTrimming = TextTrimming.CharacterEllipsis;
        ToolTipService.SetToolTip(valueText, value);
        line.Children.Add(valueText);
        if (badge != null)
        {
            var fit = Badge(badge);
            fit.MaxWidth = 114 * _textScale;
            fit.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(fit, 1);
            line.Children.Add(fit);
        }
        var caret = WebUiIcon.Create("chevron-down", 16, Brush("SecondaryTextBrush"));
        Grid.SetColumn(caret, 2);
        line.Children.Add(caret);
        target.Children.Add(line);
        if (ReferenceEquals(target, _orderValue))
        {
            var match = Text(titles ?? "", 11, muted: true);
            match.MinHeight = 16;
            target.Children.Add(match);
        }
    }

    private TextBlock Caption(string label, double size = 11) => Text(Core.Localization.AppStrings.Uppercase(label), size, muted: true, bold: true);

    private Border Badge(EpisodeOrderFitBadge badge)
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
