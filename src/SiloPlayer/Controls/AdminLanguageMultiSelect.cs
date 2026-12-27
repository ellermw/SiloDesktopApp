using System.Collections.ObjectModel;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Localization;
using U = SiloPlayer.Controls.AdminSettingsUi;

namespace SiloPlayer.Controls;

/// <summary>
/// Official <c>SearchableMultiSelect</c> for a settings row: a select-like trigger naming up to three choices and a
/// flyout with a search box, "Clear all" and a virtualized list of checkable options.
/// </summary>
internal sealed class AdminLanguageMultiSelect : Button
{
    private const double RowHeight = 32;

    /// <summary>One list row; a null value is "Clear all".</summary>
    private sealed record Row(string? Value, string Label);

    private static readonly Lazy<DataTemplate> RowTemplate = new(() => (DataTemplate)XamlReader.Load(
        "<DataTemplate xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\"><ContentControl HorizontalContentAlignment=\"Stretch\" IsTabStop=\"False\"/></DataTemplate>"));

    private readonly string _placeholder;
    private readonly Func<string, string> _label;
    private readonly TextBlock _text = U.Text("", 14);
    private readonly ObservableCollection<Row> _rows = [];
    private readonly TextBox _search;
    private readonly ListView _list;
    private readonly TextBlock _empty;
    private readonly StackPanel _panel = new();
    private readonly Flyout _flyout;
    private IReadOnlyList<string> _options = [];
    private List<string> _selected = [];

    /// <summary>Raised with the whole selection after the viewer changes it.</summary>
    internal event Action<IReadOnlyList<string>>? SelectionChanged;

    internal AdminLanguageMultiSelect(string automationId, string placeholder, Func<string, string> label)
    {
        _placeholder = placeholder; _label = label;
        Width = 240; MinWidth = 0; Height = 36; MinHeight = 36; Padding = new(12, 0, 12, 0); CornerRadius = new(10);
        HorizontalContentAlignment = HorizontalAlignment.Stretch; UseSystemFocusVisuals = true;
        var border = AdminMonitorUi.Solid(AdminMonitorUi.Muted, .25);
        Background = U.Brush("AppBackgroundBrush"); BorderBrush = border; BorderThickness = new(1);
        foreach (var state in new[] { "", "PointerOver", "Pressed", "Disabled" })
        {
            Resources["ButtonBackground" + state] = U.Brush("AppBackgroundBrush");
            Resources["ButtonBorderBrush" + state] = border;
        }
        var content = new Grid { ColumnSpacing = 8 };
        content.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        _text.TextWrapping = TextWrapping.NoWrap; _text.TextTrimming = TextTrimming.CharacterEllipsis;
        content.Children.Add(_text);
        var chevrons = AdminMonitorUi.Icon("chevrons-up-down", 16, U.Brush("SecondaryTextBrush"));
        chevrons.Opacity = .7; Grid.SetColumn(chevrons, 1); content.Children.Add(chevrons);
        Content = content;
        AutomationProperties.SetAutomationId(this, automationId);

        var searchLabel = AppStrings.Get("web.ui.select.searchOptions", fallback: "Search options");
        _search = U.Input(searchLabel, automationId + "Search", AppStrings.Get("web.ui.select.searchPlaceholder", fallback: "Search..."));
        _search.Width = double.NaN; _search.Height = 32; _search.MinHeight = 32; _search.Margin = new(8, 8, 8, 4);
        _search.HorizontalAlignment = HorizontalAlignment.Stretch; _search.CornerRadius = new(6); _search.Padding = new(8, 4, 8, 4);
        _search.TextChanged += (_, _) => Fill();
        _search.KeyDown += (_, args) =>
        {
            if (args.Key != Windows.System.VirtualKey.Down || _rows.Count == 0) return;
            _list!.ScrollIntoView(_rows[0]);
            if (_list.ContainerFromIndex(0) is Control first) { first.Focus(FocusState.Keyboard); args.Handled = true; }
        };

        _list = new ListView
        {
            ItemsSource = _rows, ItemTemplate = RowTemplate.Value, SelectionMode = ListViewSelectionMode.None,
            IsItemClickEnabled = true, MaxHeight = 240, Padding = new(4, 0, 4, 4),
            // Choosing an option is a direct change: no row slides or fades.
            ItemContainerTransitions = new(),
        };
        var containerStyle = new Style(typeof(ListViewItem));
        containerStyle.Setters.Add(new Setter(MinHeightProperty, RowHeight));
        containerStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(8, 0, 8, 0)));
        containerStyle.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
        _list.ItemContainerStyle = containerStyle;
        AutomationProperties.SetAutomationId(_list, automationId + "Options");
        _list.ContainerContentChanging += (_, args) =>
        {
            if (args.InRecycleQueue || args.Item is not Row row || args.ItemContainer.ContentTemplateRoot is not ContentControl host) return;
            host.Content = Present(row);
            AutomationProperties.SetName(args.ItemContainer, row.Label);
            Describe(args.ItemContainer, row);
        };
        _list.ItemClick += (_, args) => { if (args.ClickedItem is Row row) Choose(row.Value); };

        _empty = U.Text(AppStrings.Get("web.ui.select.noResults", fallback: "No results found"), 14, true);
        _empty.TextAlignment = TextAlignment.Center; _empty.Margin = new(0, 16, 0, 20); _empty.Visibility = Visibility.Collapsed;
        _panel.Children.Add(_search); _panel.Children.Add(_list); _panel.Children.Add(_empty);

        _flyout = new Flyout { Content = _panel, Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        _flyout.Opening += (_, _) =>
        {
            _flyout.FlyoutPresenterStyle = PresenterStyle(Math.Max(240, ActualWidth));
            _search.Text = "";
            Fill();
        };
        _flyout.Opened += (_, _) => _search.Focus(FocusState.Programmatic);
        Click += (_, _) => _flyout.ShowAt(this);
        IsEnabledChanged += (_, _) => { if (!IsEnabled) Close(); };
        Unloaded += (_, _) => { if (!IsLoaded) Close(); };
        RenderText();
    }

    /// <summary>The options offered and the chosen ones; an open list changes its check marks in place.</summary>
    internal void Update(IReadOnlyList<string> options, IReadOnlyList<string> selected)
    {
        var sameOptions = _options.SequenceEqual(options, StringComparer.Ordinal);
        var sameSelection = _selected.SequenceEqual(selected, StringComparer.Ordinal);
        _options = options.ToArray(); _selected = [.. selected];
        if (!sameSelection || !sameOptions) RenderText();
        if (!_flyout.IsOpen) return;
        if (!sameOptions) Fill();
        else if (!sameSelection) Mark();
    }

    internal void Close() => _flyout.Hide();

    private void Choose(string? value)
    {
        if (value == null) _selected = [];
        else if (!_selected.Remove(value)) _selected.Add(value);
        RenderText();
        Mark();
        SelectionChanged?.Invoke(_selected.ToArray());
    }

    private void RenderText()
    {
        var shown = _selected.Count;
        _text.Text = shown == 0 ? _placeholder
            : shown <= 3 ? AppStrings.JoinList(_selected.Select(_label).ToArray())
            : AppStrings.Get("web.ui.selectedCount", new Dictionary<string, object?> { ["count"] = (long)shown, ["shown"] = shown },
                fallback: shown.ToString(AppStrings.FormatCulture) + " selected");
        _text.Foreground = U.Brush(shown == 0 ? "SecondaryTextBrush" : "PrimaryTextBrush");
        AutomationProperties.SetName(this, _text.Text);
    }

    private void Fill()
    {
        var query = _search.Text.Trim();
        var matches = _options.Where(value => query.Length == 0 || value.Contains(query, StringComparison.OrdinalIgnoreCase)
            || _label(value).Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToArray();
        _rows.Clear();
        if (matches.Length > 0 && _selected.Count > 0) _rows.Add(ClearRow());
        foreach (var value in matches) _rows.Add(new(value, _label(value)));
        _empty.Visibility = matches.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        _list.Visibility = matches.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private static Row ClearRow() => new(null, AppStrings.Get("web.ui.select.clearAll", fallback: "Clear all"));

    /// <summary>Adds or removes "Clear all" and redraws the shown rows' check marks without refilling the list.</summary>
    private void Mark()
    {
        var clear = _rows.Count > 0 && _rows[0].Value == null;
        if (clear && _selected.Count == 0) _rows.RemoveAt(0);
        else if (!clear && _rows.Count > 0 && _selected.Count > 0) _rows.Insert(0, ClearRow());
        foreach (var row in _rows)
            if (_list.ContainerFromItem(row) is ListViewItem { ContentTemplateRoot: ContentControl { Content: Grid grid } } item)
            {
                Check(grid, row);
                Describe(item, row);
            }
    }

    private Grid Present(Row row)
    {
        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new() { Width = new(16) });
        grid.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        if (row.Value != null) grid.Children.Add(AdminMonitorUi.Icon("check", 16, U.Brush("PrimaryTextBrush")));
        var label = U.Text(row.Label, 14, row.Value == null);
        label.TextWrapping = TextWrapping.NoWrap; label.TextTrimming = TextTrimming.CharacterEllipsis;
        if (row.Value == null) label.FontStyle = Windows.UI.Text.FontStyle.Italic;
        Grid.SetColumn(label, 1); grid.Children.Add(label);
        Check(grid, row);
        return grid;
    }

    private void Check(Grid grid, Row row)
    {
        if (row.Value == null) return;
        var on = _selected.Contains(row.Value);
        foreach (var child in grid.Children.OfType<FrameworkElement>())
            if (child is Viewbox icon) icon.Opacity = on ? 1 : 0;
            else if (child is TextBlock text) text.FontWeight = on ? FontWeights.Medium : FontWeights.Normal;
    }

    private void Describe(DependencyObject container, Row row) => AutomationProperties.SetItemStatus(container,
        row.Value != null && _selected.Contains(row.Value) ? AppStrings.Get("web.detail.books.selected", fallback: "Selected") : "");

    private static Style PresenterStyle(double width)
    {
        var style = new Style(typeof(FlyoutPresenter));
        // Not Width: the flyout clears it when it places the presenter, which then shrinks to its content.
        style.Setters.Add(new Setter(MinWidthProperty, width));
        style.Setters.Add(new Setter(MaxWidthProperty, width));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(0)));
        style.Setters.Add(new Setter(Control.CornerRadiusProperty, new CornerRadius(8)));
        style.Setters.Add(new Setter(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled));
        return style;
    }
}
