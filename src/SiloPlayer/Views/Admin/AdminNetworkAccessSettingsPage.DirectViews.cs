using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Services.Admin;
using Windows.Foundation;
using T = SiloPlayer.Core.Services.Admin.AdminDirectConnectionsText;
using U = SiloPlayer.Controls.AdminSettingsUi;

namespace SiloPlayer.Views.Admin;

/// <summary>
/// The summary tiles in a grid: one column below 352 wide, two from 352 (the third tile takes the second row), three from 640 (the official
/// <c>grid-cols-1 min-[352px]:grid-cols-2 min-[640px]:grid-cols-3</c>). Columns are at least 144 wide.
/// </summary>
internal sealed class DirectTileGrid : Panel
{
    private const double ColumnGap = 32, RowGap = 12, TwoColumns = 352, ThreeColumns = 640;
    private int _columns = 1;
    private double[] _rowHeights = [];
    internal int Columns => _columns;

    private static int ColumnsFor(double width, int tiles) => tiles >= 3 && width >= ThreeColumns ? 3 : tiles >= 2 && width >= TwoColumns ? 2 : 1;

    private (int Row, int Column, int Span) Place(int index)
    {
        if (_columns == 1) return (index, 0, 1);
        if (_columns == 3) return (0, index, 1);
        // Two columns: the first two tiles share the first row, a third spans the second row.
        return index < 2 ? (0, index, 1) : (1, 0, 2);
    }

    protected override Size MeasureOverride(Size available)
    {
        var width = double.IsInfinity(available.Width) ? ThreeColumns : available.Width;
        var tiles = Children.Where(child => child.Visibility == Visibility.Visible).ToArray();
        _columns = ColumnsFor(width, tiles.Length);
        var cell = (width - ColumnGap * (_columns - 1)) / _columns;
        var rows = tiles.Length == 0 ? 0 : Enumerable.Range(0, tiles.Length).Max(index => Place(index).Row) + 1;
        _rowHeights = new double[rows];
        for (var index = 0; index < tiles.Length; index++)
        {
            var (row, _, span) = Place(index);
            var span2 = span == 1 ? cell : width;
            tiles[index].Measure(new(span2, double.PositiveInfinity));
            _rowHeights[row] = Math.Max(_rowHeights[row], tiles[index].DesiredSize.Height);
        }
        return new(width, _rowHeights.Sum() + RowGap * Math.Max(0, rows - 1));
    }

    protected override Size ArrangeOverride(Size final)
    {
        var tiles = Children.Where(child => child.Visibility == Visibility.Visible).ToArray();
        var cell = (final.Width - ColumnGap * (_columns - 1)) / _columns;
        for (var index = 0; index < tiles.Length; index++)
        {
            var (row, column, span) = Place(index);
            var top = Enumerable.Range(0, row).Sum(at => _rowHeights[at] + RowGap);
            var width = span == 1 ? cell : final.Width;
            tiles[index].Arrange(new(column * (cell + ColumnGap), top, width, _rowHeights[row]));
        }
        return final;
    }
}

/// <summary>One summary tile: the label, the value (with a state dot when it is a state) and the detail lines. Server text is plain text, left to right.</summary>
internal sealed class DirectTile : StackPanel
{
    internal DirectTile(AdminDirectConnectionsTileView view, string id)
    {
        Spacing = 4; MinWidth = 0;
        AutomationProperties.SetAutomationId(this, id);
        var label = U.Text(view.Label, 12, true);
        label.FlowDirection = FlowDirection.LeftToRight;
        Children.Add(label);
        var value = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        if (view.Dot is { } dot)
        {
            var color = dot switch
            {
                AdminDirectConnectionsDot.Green => AdminMonitorUi.ToneColor(ActivityTone.Success),
                AdminDirectConnectionsDot.Amber => AdminMonitorUi.ToneColor(ActivityTone.Warning),
                _ => AdminMonitorUi.Muted,
            };
            // An 8-pixel square with half the side as radius: a circle, never an oval.
            value.Children.Add(new Border { Width = 8, Height = 8, CornerRadius = new(4), Background = AdminMonitorUi.Solid(color), VerticalAlignment = VerticalAlignment.Center });
        }
        var text = U.Text(view.Value, 14);
        text.FontWeight = FontWeights.Medium; text.FlowDirection = FlowDirection.LeftToRight;
        value.Children.Add(text);
        Children.Add(value);
        foreach (var line in view.Details)
        {
            var detail = U.Text(line, 12, true);
            detail.FlowDirection = FlowDirection.LeftToRight;
            Children.Add(detail);
        }
        AutomationProperties.SetName(this, string.Join(" ", new[] { view.Label, view.Value }.Concat(view.Details)));
    }
}

/// <summary>
/// A collapsible group with a chevron, a title and a count, and a hairline rail at the left of its body. Its open state is a per-device preference;
/// a reason to force it open (a changed setting inside) outranks an older manual collapse.
/// </summary>
internal sealed class DirectDisclosure : StackPanel
{
    private readonly Func<LoggingDisclosurePreferences?> _preferences;
    private readonly string _key, _title;
    private readonly Button _button;
    private readonly Border _rail;
    private bool _hover, _persistedOpen, _forced, _open, _preferenceRead;
    private bool? _override;
    private int _count;

    /// <param name="id">The automation id of the toggle button.</param>
    /// <param name="key">The disclosure preference name.</param>
    internal DirectDisclosure(string id, string key, string title, Func<LoggingDisclosurePreferences?> preferences)
    {
        _key = key; _title = title; _preferences = preferences;
        _button = NewButton(id);
        Body = new StackPanel();
        _rail = new Border
        {
            Child = Body, BorderThickness = new(2, 0, 0, 0), Margin = new(6, 0, 0, 0), Padding = new(15, 0, 0, 0),
            BorderBrush = AdminMonitorUi.Solid(Windows.UI.Color.FromArgb(255, 167, 139, 250), .32), Visibility = Visibility.Collapsed,
        };
        _button.Click += (_, _) => Toggle();
        Children.Add(_button); Children.Add(_rail);
        Render();
    }

    internal Button Button => _button;
    internal StackPanel Body { get; }
    internal bool IsOpen => _open;

    /// <summary>A new page owner starts from the stored choice again.</summary>
    internal void Reset() { _preferenceRead = false; _override = null; _forced = false; }

    private void Toggle()
    {
        var next = !_open;
        _override = next; _persistedOpen = next; _open = next;
        try { _preferences()?.Write(_key, next); } catch { /* the disclosure still works this session */ }
        Render();
    }

    internal void Update(bool forced, int count)
    {
        if (!_preferenceRead)
        {
            _preferenceRead = true;
            try { _persistedOpen = _preferences()?.Read(_key) ?? false; } catch { _persistedOpen = false; }
        }
        if (forced != _forced) { _forced = forced; if (forced) _override = null; }
        var open = _override ?? (_persistedOpen || forced);
        if (open == _open && count == _count && _button.Content != null) return;
        _open = open; _count = count;
        Render();
    }

    private Button NewButton(string id)
    {
        var template = (ControlTemplate)XamlReader.Load("""
            <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" TargetType="Button">
              <Border x:Name="DisclosureRoot" Background="Transparent" Padding="{TemplateBinding Padding}"
                xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
                <ContentPresenter Content="{TemplateBinding Content}" HorizontalContentAlignment="Stretch" VerticalAlignment="Center"/>
              </Border>
            </ControlTemplate>
            """);
        var button = new Button
        {
            Template = template, MinWidth = 0, MinHeight = 0, Padding = new(0, 12, 0, 12), HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, UseSystemFocusVisuals = true,
            FocusVisualPrimaryBrush = AdminMonitorUi.Solid(AdminMonitorUi.ColorOf("FocusVisualPrimaryBrush", Microsoft.UI.Colors.White), .5),
            FocusVisualPrimaryThickness = new(3), FocusVisualSecondaryBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            CornerRadius = new(6),
        };
        AutomationProperties.SetAutomationId(button, id);
        button.PointerEntered += (_, _) => { _hover = true; Render(); };
        button.PointerExited += (_, _) => { _hover = false; Render(); };
        button.GotFocus += (_, _) => Render();
        return button;
    }

    private void Render()
    {
        var foreground = _open || _hover ? U.Brush("PrimaryTextBrush") : U.Brush("SecondaryTextBrush");
        var content = new Grid { ColumnSpacing = 10 };
        content.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var chevron = AdminMonitorUi.Icon(_open ? "chevron-down" : "chevron-right", 14, _open ? U.Accent : U.Brush("SecondaryTextBrush"));
        chevron.VerticalAlignment = VerticalAlignment.Center;
        content.Children.Add(chevron);
        var label = U.Text(_title, 13); label.FontWeight = FontWeights.Medium; label.Foreground = foreground; label.TextWrapping = TextWrapping.NoWrap;
        Grid.SetColumn(label, 1); content.Children.Add(label);
        var number = U.Text(AdminText.FormatNumber(_count), 12, true); number.TextWrapping = TextWrapping.NoWrap;
        Grid.SetColumn(number, 2); content.Children.Add(number);
        _button.Content = content;
        AutomationProperties.SetName(_button, AdminText.T("web.settings.advancedSection.accessibleLabel",
            new Dictionary<string, object?> { ["title"] = _title, ["count"] = (long)_count, ["count_text"] = AdminText.FormatNumber(_count) }));
        AutomationProperties.SetItemStatus(_button, _open ? "expanded" : "collapsed");
        _rail.Visibility = _open ? Visibility.Visible : Visibility.Collapsed;
    }
}

/// <summary>
/// A comma-separated list setting edited one entry per row (official <c>AddressListField</c>): a text box and a Remove button per entry, and Add
/// below, up to eight entries. The setting stays one string; typing a comma starts a new row. The rows rebuild from the form's value only when it is
/// not the one this editor staged last, so a row being typed in keeps its input and focus.
/// </summary>
internal sealed class DirectAddressListRow
{
    private readonly string _label, _id;
    private readonly Action<string> _stage;
    private readonly StackPanel _rows = new() { Spacing = 8 };
    private readonly Button _add;
    private readonly StackPanel _editor = new() { Spacing = 8, MinWidth = 0 };
    private AdminAddressListDraft _draft = new("");
    private bool _enabled = true, _force = true;
    private int _invalidEntry = -1;

    internal AdminSettingsRow Row { get; }
    internal Button AddButton => _add;
    internal IEnumerable<TextBox> Boxes => _rows.Children.OfType<Grid>().Select(row => row.Children.OfType<TextBox>().First());
    internal IEnumerable<Button> RemoveButtons => _rows.Children.OfType<Grid>().Select(row => row.Children.OfType<Button>().First());
    internal string Staged => _draft.Staged;

    internal DirectAddressListRow(string label, string description, string addLabel, string id, Action<string> stage)
    {
        _label = label; _id = id; _stage = stage;
        _add = U.Action(addLabel, id + "Add");
        _add.HorizontalAlignment = HorizontalAlignment.Left;
        _add.Click += (_, _) => Apply(_draft.Add());
        _editor.Children.Add(_rows); _editor.Children.Add(_add);
        AutomationProperties.SetAutomationId(_editor, id);
        Row = new AdminSettingsRow(label, description, _editor, null, nameEditor: false, stacked: true);
    }

    /// <summary>A new page owner's form is shown fresh, whatever this editor staged before.</summary>
    internal void Reset() { _force = true; }

    /// <summary>Follows the form: the value, whether the rows can be edited, and the entry the server's rules refuse (-1 for none).</summary>
    internal void Sync(string value, bool enabled, int invalidEntry, bool loaded)
    {
        var rebuild = _draft.Reconcile(value);
        if (_force && loaded) { _draft = new AdminAddressListDraft(value); _force = false; rebuild = true; }
        _enabled = enabled; _invalidEntry = invalidEntry;
        if (rebuild) Rebuild(null, false); else Refresh();
    }

    private void Apply(AdminAddressListEdit edit)
    {
        Rebuild(edit.FocusRow, edit.FocusAdd);
        if (edit.Changed) _stage(edit.Staged);
    }

    private void Rebuild(int? focusRow, bool focusAdd)
    {
        _rows.Children.Clear();
        var rows = _draft.Rows;
        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            var number = index + 1;
            var box = new TextBox
            {
                Text = row.Text, MinHeight = 36, Height = 36, MinWidth = 0, FontSize = 14, Padding = new(12, 4, 12, 4), VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new(10),
                FontFamily = new FontFamily("Consolas"), FlowDirection = FlowDirection.LeftToRight, HorizontalAlignment = HorizontalAlignment.Stretch,
                Background = U.Brush("AppBackgroundBrush"), BorderBrush = AdminMonitorUi.Solid(AdminMonitorUi.Muted, .25),
            };
            box.Resources["TextControlBorderBrushPointerOver"] = AdminMonitorUi.Solid(AdminMonitorUi.Muted, .25);
            AutomationProperties.SetAutomationId(box, _id + "_" + number);
            AutomationProperties.SetName(box, T.T("web.admin.settings.network.direct.addressList.entryLabel", new { list = _label, index = number }));
            var rowId = row.Id;
            box.TextChanged += (_, _) =>
            {
                var before = _draft.Rows.Count;
                var edit = _draft.Change(rowId, box.Text);
                // A comma moved text to new rows below: rebuild so each entry has its own box.
                if (_draft.Rows.Count != before) Apply(edit);
                else if (edit.Changed) _stage(edit.Staged);
            };
            var remove = U.Action("", _id + "Remove_" + number);
            remove.Content = AdminMonitorUi.Icon("trash-2", 16, U.Brush("SecondaryTextBrush"));
            remove.Width = 36; remove.Height = 36; remove.MinHeight = 36; remove.Padding = new(0);
            AutomationProperties.SetName(remove, T.T("web.admin.settings.network.direct.addressList.remove", new { list = _label, index = number }));
            var at = index;
            remove.Click += (_, _) => Apply(_draft.Remove(at));
            var line = new Grid { ColumnSpacing = 8 };
            line.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            line.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            Grid.SetColumn(remove, 1);
            line.Children.Add(box); line.Children.Add(remove);
            _rows.Children.Add(line);
            if (focusRow == rowId)
            {
                void Focus(object s, RoutedEventArgs e)
                {
                    box.Loaded -= Focus;
                    box.Focus(FocusState.Programmatic);
                    box.SelectionStart = box.Text.Length;
                }
                box.Loaded += Focus;
            }
        }
        Refresh();
        if (focusAdd) _add.DispatcherQueue?.TryEnqueue(() => _add.Focus(FocusState.Programmatic));
    }

    /// <summary>Applies the editable state and marks the row of the entry the rules refuse.</summary>
    private void Refresh()
    {
        var entries = _draft.EntryIndexes();
        var normal = AdminMonitorUi.Solid(AdminMonitorUi.Muted, .25);
        var index = 0;
        foreach (var line in _rows.Children.OfType<Grid>())
        {
            var box = line.Children.OfType<TextBox>().First();
            var remove = line.Children.OfType<Button>().First();
            box.IsEnabled = _enabled; remove.IsEnabled = _enabled;
            var invalid = _invalidEntry >= 0 && index < entries.Count && entries[index] == _invalidEntry;
            box.BorderBrush = invalid ? U.Brush("ErrorBrush") : normal;
            AutomationProperties.SetItemStatus(box, invalid ? "invalid" : "");
            index++;
        }
        _add.IsEnabled = _enabled && _draft.CanAdd;
    }
}
