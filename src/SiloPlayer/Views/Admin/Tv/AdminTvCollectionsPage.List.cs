using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using SiloPlayer.Controls;
using SiloPlayer.Core.Services.Admin;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Text = SiloPlayer.Core.Services.Admin.AdminTvCollectionsText;
using TvUi = SiloPlayer.Views.Admin.Tv.AdminTvCollectionsUi;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>Every channel collection, one row each (WebUI <c>AdminTvCollections.tsx</c>).</summary>
public sealed partial class AdminTvCollectionsPage
{
    /// <summary>How many rows the list last had: its placeholders are as many.</summary>
    private static int s_lastRows = 4;

    private AdminTvCollectionRetry _listFailed = null!;
    private AdminTvCollectionPool<AdminTvCollectionListRowView> _collections = null!;
    private Border _collectionsPanel = null!, _none = null!;
    private Button _new = null!;

    private void BuildList()
    {
        _content.Padding = new(0, 0, 0, 24);
        _new = _touch.Add(Kit.Action(Text.T("collections.new"), "TvCollectionsNew", "plus", "AccentButtonStyle", 36));
        _new.Click += (_, _) => _list?.StartCreating();
        var header = new LogsPageHeader(Text.T("nav.collections"), Text.T("collections.subtitle"), _new);
        _content.Children.Add(header.LimitSubtitleToMeasure());

        _listFailed = new("TvCollectionsFailed", _touch, () => _ = _list?.RetryAsync(), Text.T("collections.loadFailed"));
        _content.Children.Add(_listFailed.Root);

        _collections = new(() => new AdminTvCollectionListRowView(this, Go), () => _window >= TvUi.Wide ? 64 : 112);
        _collectionsPanel = Kit.Named(Kit.Panel(_collections.Root, Kit.Radius2Xl, 0), "TvCollectionsList", Text.T("nav.collections"));
        _content.Children.Add(_collectionsPanel);

        var mark = Kit.Decorative(Kit.Icon("list-video", 32, Kit.Muted));
        mark.HorizontalAlignment = HorizontalAlignment.Center;
        var title = Kit.Named(TvUi.Heading(Text.T("collections.empty.title"), 18, AutomationHeadingLevel.Level2), "TvCollectionsEmpty");
        title.LineHeight = 28;
        title.Margin = new(0, 12, 0, 0);
        var help = Kit.Text(Text.T("collections.empty.body"), muted: true);
        help.MaxWidth = 448;
        help.Margin = new(0, 4, 0, 0);
        foreach (var text in new[] { title, help })
        {
            text.TextAlignment = TextAlignment.Center;
            text.HorizontalAlignment = HorizontalAlignment.Center;
        }
        _none = Kit.Subtle(new StackPanel { Children = { mark, title, help } });
        _none.Padding = new(32);
        _none.CornerRadius = new(Kit.Radius2Xl);
        _content.Children.Add(_none);
    }

    private void FitList(double window)
    {
        foreach (var row in _collections.Rows) row.Fit(window);
    }

    private void DrawList(AdminTvCollectionsController list)
    {
        var rows = list.Rows;
        if (_move != null && !ReferenceEquals(_move.Rows, rows)) EndCollectionMove();
        _listFailed.Show(list.Failed);
        Kit.Show(_none, rows is { Count: 0 });
        Kit.Show(_collectionsPanel, rows is { Count: > 0 } || list.IsLoading);
        AutomationProperties.SetItemStatus(_collectionsPanel, list.IsLoading ? Text.T("collections.loading") : "");
        if (rows is { Count: > 0 }) s_lastRows = rows.Count;
        var count = rows?.Count ?? (list.IsLoading ? s_lastRows : 0);
        _collections.Show(count, (view, at) =>
        {
            view.Show(rows?[at], first: at == 0);
            view.Grip.IsEnabled = rows is { Count: > 1 } && !list.SavingOrder;
            view.Fit(_window);
        });
        _new.IsEnabled = list.Owner is { IsCurrent: true } && !list.SavingOrder;
        IsDrawn = !list.IsLoading;
    }
}

/// <summary>
/// One collection of the list: its name, then how many channels it holds, who sees it and how it is ordered, each in a column of its own, so that a
/// list is read down. The whole row opens it. Before the list is read, bars stand where its words will be.
/// </summary>
internal sealed class AdminTvCollectionListRowView : Grid
{
    internal readonly AdminTvGrip Grip = new() { Margin = new(4, 0, 0, 0) };
    internal readonly Border Target = new() { Height = 2, IsHitTestVisible = false, Visibility = Visibility.Collapsed,
        Background = Ui.Brush("AccentBrush") };
    private readonly Button _open = new();
    private const double Bar = 12;
    private readonly Border _line;
    private readonly Grid _mark = new() { Width = 40, Height = 40, CornerRadius = new(Kit.RadiusXl), VerticalAlignment = VerticalAlignment.Center };
    private readonly Viewbox _own = Kit.Icon("layers", 20, Kit.Muted), _synced = Kit.Icon("link-2", 20, Kit.Muted);
    private readonly TextBlock _name = TvUi.FromContent(Kit.Text("", wrap: false));
    private readonly TextBlock _sync = TvUi.FromContent(Kit.Text("", 12, muted: true, wrap: false));
    private readonly Border _syncTag;
    private readonly TextBlock _channels = Kit.Text(""), _order = Kit.Text("", muted: true);
    private readonly TextBlock _visibility = Kit.Text("", muted: true), _granted = Kit.Text("", muted: true);
    private readonly Viewbox _arrow = Kit.Icon("chevron-right", 16, Kit.Muted);
    private readonly Grid _columns = new(), _whole = new() { ColumnSpacing = 12, MinHeight = 64, Padding = new(20, 12, 20, 12) };
    private readonly Border _markBar = AdminSettingsUi.Skeleton(40, 40);
    private readonly FrameworkElement[] _cells;
    private readonly Border[] _bars;
    private AdminTvCollectionListRow? _row;
    private bool? _wide;
    private bool _waits;

    internal AdminTvCollectionListRowView(AdminTvCollectionsPage page, Action<string> open)
    {
        TvUi.AsRow(_open, new(0));
        ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        Grid.SetColumn(_open, 1);
        Grid.SetColumnSpan(Target, 2);
        Children.Add(Grip);
        Children.Add(_open);
        Children.Add(Target);
        page.WireCollectionGrip(this);
        _name.FontWeight = FontWeights.SemiBold;
        TvUi.Tabular(_channels);
        _own.HorizontalAlignment = _synced.HorizontalAlignment = HorizontalAlignment.Center;
        _mark.Background = Ui.Brush("MutedBrush");
        _mark.Children.Add(_own);
        _mark.Children.Add(_synced);
        _mark.Children.Add(_markBar);
        Kit.Decorative(_mark);
        _syncTag = new Border { Child = _sync, Padding = new(8, 1, 8, 1), CornerRadius = new(Kit.RadiusMd), BorderThickness = new(1), VerticalAlignment = VerticalAlignment.Center };
        var name = new LogsWrapPanel { Spacing = 8, RowSpacing = 4, CenterItemsVertically = true, Children = { _name, _syncTag } };
        var seen = new LogsWrapPanel { Spacing = 8, RowSpacing = 0, CenterItemsVertically = true, Children = { _visibility, _granted } };
        _cells = [name, _channels, seen, _order];
        _bars = new Border[_cells.Length];
        for (var at = 0; at < _cells.Length; at++)
        {
            _cells[at].VerticalAlignment = VerticalAlignment.Center;
            _bars[at] = Kit.Decorative(AdminSettingsUi.Skeleton(Bar, at == 0 ? 160 : 110));
            _bars[at].CornerRadius = new(6);
            _bars[at].VerticalAlignment = VerticalAlignment.Center;
            // As high as the line of text that comes.
            _columns.Children.Add(new Grid { MinHeight = 20, Children = { _cells[at], _bars[at] } });
        }
        _columns.VerticalAlignment = VerticalAlignment.Center;
        foreach (var width in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto }) _whole.ColumnDefinitions.Add(new() { Width = width });
        _whole.Children.Add(_mark);
        Grid.SetColumn(_columns, 1);
        _whole.Children.Add(_columns);
        Grid.SetColumn(_arrow, 2);
        _whole.Children.Add(_arrow);
        // The line between two rows goes from edge to edge.
        _line = TvUi.Divided(_whole);
        _open.Content = _line;
        _open.Click += (_, _) => { if (_row != null) open(_row.Href); };
    }

    internal void Fit(double window)
    {
        var wide = window >= TvUi.Wide;
        var side = window >= TvUi.Small ? 20d : 16d;
        if (_whole.Padding.Left != side) _whole.Padding = new(side, 12, side, 12);
        if (_wide == wide) return;
        _wide = wide;
        _columns.ColumnDefinitions.Clear();
        _columns.RowDefinitions.Clear();
        _columns.ColumnSpacing = wide ? 16 : 0;
        _columns.RowSpacing = wide ? 0 : 2;
        double[] shares = [2, 1, 1.5, 1];
        for (var at = 0; at < shares.Length; at++)
        {
            if (wide) _columns.ColumnDefinitions.Add(new() { Width = new(shares[at], GridUnitType.Star) });
            else _columns.RowDefinitions.Add(new() { Height = GridLength.Auto });
            Grid.SetColumn((FrameworkElement)_columns.Children[at], wide ? at : 0);
            Grid.SetRow((FrameworkElement)_columns.Children[at], wide ? 0 : at);
        }
    }

    /// <param name="row">The collection, or null while the list is read.</param>
    internal void Show(AdminTvCollectionListRow? row, bool first)
    {
        var top = first ? 0d : 1d;
        if (_line.BorderThickness.Top != top) _line.BorderThickness = new(0, top, 0, 0);
        if (row == null)
        {
            if (_waits) return;
            _waits = true;
            _row = null;
            Wait(true);
            return;
        }
        if (row == _row) return;
        if (_waits || _row == null) Wait(false);
        _waits = false;
        _row = row;
        Kit.SetText(_name, row.Name);
        Kit.SetTip(_name, row.Name);
        TvUi.ShowPart(_syncTag, row.Sync != null);
        Kit.SetText(_sync, row.Sync ?? "");
        Kit.SetTip(_syncTag, row.Sync);
        _sync.Foreground = row.SyncIsMissing ? Ui.Solid(Ui.Destructive) : Kit.Muted;
        _syncTag.BorderBrush = row.SyncIsMissing ? Ui.Solid(Ui.Destructive, .4) : Kit.Line;
        Kit.SetText(_channels, row.Channels);
        Kit.SetText(_visibility, row.Visibility);
        TvUi.ShowPart(_granted, row.Granted != null);
        Kit.SetText(_granted, row.Granted ?? "");
        Kit.SetText(_order, row.Order);
        Kit.Show(_own, !row.IsSynced);
        Kit.Show(_synced, row.IsSynced);
        Kit.Named(Grip, "TvCollectionMove_" + row.Id, Text.T("collections.reorder.drag", ("name", row.Name)));
        Kit.Named(_open, "TvCollection_" + row.Id, row.Name);
        AutomationProperties.SetHelpText(_open, string.Join(Text.Separator, new[] { row.Sync, row.Channels, row.Visibility, row.Granted, row.Order }.OfType<string>()));
    }

    private void Wait(bool waits)
    {
        Grip.Opacity = waits ? 0 : 1;
        IsHitTestVisible = _open.IsTabStop = !waits;
        foreach (var cell in _cells) Kit.Show(cell, !waits);
        foreach (var bar in _bars.Append(_markBar)) Kit.Show(bar, waits);
        _own.Opacity = _synced.Opacity = _arrow.Opacity = waits ? 0 : 1;
        AutomationProperties.SetAccessibilityView(this, waits ? AccessibilityView.Raw : AccessibilityView.Content);
    }
}
