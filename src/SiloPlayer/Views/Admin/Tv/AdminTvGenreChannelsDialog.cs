using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Services;
using Text = SiloPlayer.Core.Services.Admin.AdminTvGenreText;
using Parts = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>"One channel per genre" as the Channels page opens it.</summary>
internal sealed class AdminTvGenreChannelsDialog(AdminTvGenreApi api) : IAdminTvGenreChannels
{
    public async Task<IReadOnlyList<string>?> ShowAsync(Page owner, MonitorAuthorityLease lease)
    {
        if (owner.XamlRoot is not { } root || !lease.IsCurrent) return null;
        using var state = new AdminTvGenreChannels(api, lease);
        await new AdminTvGenreChannelsView(root, state).ShowAsync(owner, lease);
        return lease.IsCurrent ? state.Outcome : null;
    }
}

/// <summary>
/// The dialog of <see cref="AdminTvGenreChannels"/> (WebUI <c>BulkGenreDialog.tsx</c> in its <c>StepDialog</c>, shape "picker"). Its size
/// depends on the window only, so nothing in it moves when the genres, their counts or their numbers arrive; the body scrolls.
/// </summary>
internal sealed class AdminTvGenreChannelsView
{
    /// <summary>From this window width the dialog has the WebUI's centered shape.</summary>
    private const double CenteredFrom = 1024;
    private const int PlaceholderRows = 10;
    /// <summary>Room for the longest order in the app's font; the WebUI's 288 would cut the one chosen to begin with.</summary>
    private const double OrderWidth = 312;

    private readonly AdminTvGenreChannels _state;
    private readonly XamlRoot _root;
    private readonly ContentDialog _dialog;
    private readonly Grid _layout = new();
    private readonly StackPanel _header = new() { Spacing = 6 };
    private readonly StackPanel _body = new() { Spacing = 16 };
    private readonly ScrollViewer _scroll;

    private readonly Grid _controls = new() { ColumnSpacing = 12, RowSpacing = 12 };
    private readonly AdminTvSelect _order = new("TvGenreOrder", Text.T("builder.bulk.order"), OrderWidth);
    private readonly StackPanel _orderField;
    private readonly TextBox _start;
    private readonly StackPanel _startField;
    private readonly StackPanel _selection = new() { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom };
    private readonly Button _all, _none;
    private readonly TextBlock _help = Parts.Text("", 12, muted: true);

    private readonly StackPanel _failed = new() { Spacing = 8 };
    private readonly TextBlock _failedText = Parts.Text("");
    private readonly TextBlock _empty = Parts.Text(Text.T("builder.bulk.noGenres"), muted: true);
    private readonly Border _noRoom;
    private readonly Border _table;
    private readonly Grid _head = new();
    private readonly TextBlock _counting = Parts.Text(Text.T("builder.bulk.counting"), muted: true);
    private readonly List<TextBlock> _columns = [];
    private readonly StackPanel _placeholders = new();
    private readonly ItemsRepeater _rows;

    private readonly TextBlock _error;
    private readonly Border _footer;
    private readonly Grid _footerRow = new() { ColumnSpacing = 12, RowSpacing = 8 };
    private readonly TextBlock _status = Parts.Text("", 13, muted: true, wrap: false);
    private readonly StackPanel _actions = new() { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
    private readonly Button _close, _cancel, _create;

    private string[] _genres = [];
    /// <summary>What the number box was last given, to tell what was typed from what the server offered.</summary>
    private string _written = "";
    private bool _leaving;
    private bool _narrow;

    internal AdminTvGenreChannelsView(XamlRoot root, AdminTvGenreChannels state)
    {
        (_root, _state) = (root, state);

        var title = Parts.Named(Parts.Text(Text.T("builder.bulk.title"), 20), "TvGenreTitle");
        title.FontWeight = FontWeights.SemiBold;
        title.LineHeight = 28;
        title.Margin = new(0, 0, 40, 0);
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level2);
        _header.Children.Add(title);
        _header.Children.Add(Parts.Text(Text.T("builder.bulk.description"), muted: true));

        _close = Parts.IconAction("x", AppStrings.Get("web.ui.close", fallback: "Close"), "TvGenreClose", size: 34);
        _close.Content = Parts.Icon("x", 18, Parts.Muted);
        _close.HorizontalAlignment = HorizontalAlignment.Right;
        _close.VerticalAlignment = VerticalAlignment.Top;
        _close.Margin = new(0, 18, 18, 0);
        _close.Click += (_, _) => Leave();

        _order.Chosen += _state.SetOrdering;
        _orderField = Field(Text.T("builder.bulk.order"), _order.Box);
        _start = LogsNativeUi.Input("", "TvGenreStart", 112);
        _start.MaxLength = 9;
        // Where the field has a line to itself, the box stays at its start, under its label.
        _start.HorizontalAlignment = HorizontalAlignment.Left;
        _start.Padding = new(12, 8, 12, 4);
        _start.BorderBrush = Ui.Brush("InputBorderBrush");
        AutomationProperties.SetName(_start, Text.T("builder.bulk.firstNumber"));
        _start.TextChanged += (_, _) =>
        {
            if (_start.Text == _written) return;
            _written = _start.Text;
            _state.SetStart(_written);
        };
        _start.LostFocus += (_, _) => _state.LeaveStart();
        _startField = Field(Text.T("builder.bulk.firstNumber"), _start);
        _all = Parts.Action(Text.T("builder.bulk.selectAll"), "TvGenreSelectAll");
        _all.Click += (_, _) => _state.ToggleAll(true);
        _none = Parts.Action(Text.T("builder.bulk.selectNone"), "TvGenreSelectNone", style: "GhostButtonStyle");
        _none.Click += (_, _) => _state.ToggleAll(false);
        _selection.Children.Add(_all);
        _selection.Children.Add(_none);
        foreach (var part in new FrameworkElement[] { _orderField, _startField, _selection }) _controls.Children.Add(part);
        Parts.Named(_help, "TvGenreStartHelp");
        AutomationProperties.SetHelpText(_start, Text.T("builder.bulk.firstNumberHelp"));
        _help.Margin = new(0, -8, 0, 0);

        _failedText.Foreground = Ui.Solid(Ui.Destructive);
        Parts.Named(_failedText, "TvGenreFailure");
        AutomationProperties.SetLiveSetting(_failedText, AutomationLiveSetting.Assertive);
        var retry = Parts.Action(AppStrings.Get("common.retry", fallback: "Retry"), "TvGenreRetry");
        retry.HorizontalAlignment = HorizontalAlignment.Left;
        retry.Click += (_, _) => _ = _state.RetryAsync();
        _failed.Children.Add(_failedText);
        _failed.Children.Add(retry);
        _empty.Margin = new(0, 24, 0, 24);
        Parts.Named(_empty, "TvGenreEmpty");

        _noRoom = Parts.Polite(Parts.Named(new Border
        {
            Child = Parts.Text(Text.T("builder.bulk.noRoom")), Padding = new(12), CornerRadius = new(Parts.RadiusLg), BorderThickness = new(1),
            Background = Ui.Solid(Ui.Warning, .10), BorderBrush = Ui.Solid(Ui.Warning, .40),
        }, "TvGenreNoRoom"));

        _counting.Margin = new(12, 0, 12, 0);
        Parts.Polite(Parts.Named(_counting, "TvGenreCounting"));
        foreach (var (key, column, margin) in new[] { ("builder.bulk.colNumber", 1, 8d), ("builder.bulk.colChannel", 2, 8d), ("builder.bulk.colMatches", 3, 12d) })
        {
            var label = Parts.Text(AppStrings.Uppercase(Text.T(key)), 12, muted: true);
            label.FontWeight = FontWeights.SemiBold;
            label.CharacterSpacing = 50;
            label.Margin = new(margin, 0, margin, 0);
            AutomationProperties.SetName(label, Text.T(key));
            Grid.SetColumn(label, column);
            _columns.Add(label);
            _head.Children.Add(label);
        }
        Grid.SetColumnSpan(_counting, 4);
        _head.Children.Add(_counting);
        for (var at = 0; at < PlaceholderRows; at++) _placeholders.Children.Add(Placeholder(at));
        _rows = new ItemsRepeater
        {
            Layout = new StackLayout(),
            ItemTemplate = (DataTemplate)XamlReader.Load(
                "<DataTemplate xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\"><ContentControl IsTabStop=\"False\" HorizontalContentAlignment=\"Stretch\" /></DataTemplate>"),
        };
        _rows.ElementPrepared += (_, args) =>
        {
            var holder = (ContentControl)args.Element;
            if (holder.Content is not AdminTvGenreRowView view) holder.Content = view = new AdminTvGenreRowView(_state.Toggle);
            Draw(view, args.Index);
        };
        var head = new Border { Child = _head, BorderThickness = new(0, 0, 0, 1), BorderBrush = Parts.Line };
        _table = Parts.Named(new Border
        {
            Child = new StackPanel { Children = { head, _placeholders, _rows } }, BorderThickness = new(1), BorderBrush = Parts.Line,
            CornerRadius = new(Parts.RadiusLg),
        }, "TvGenreTable", Text.T("builder.bulk.tableCaption"));

        foreach (var part in new FrameworkElement[] { _controls, _help, _failed, _empty, _noRoom, _table }) _body.Children.Add(part);
        _scroll = Parts.Named(new ScrollViewer
        {
            Content = _body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        }, "TvGenreBody");

        _error = Parts.Named(Parts.Text(""), "TvGenreError");
        _error.Foreground = Ui.Solid(Ui.Destructive);
        AutomationProperties.SetLiveSetting(_error, AutomationLiveSetting.Assertive);

        _cancel = Parts.Action(AppStrings.Get("common.cancel", fallback: "Cancel"), "TvGenreCancel", height: 36);
        _cancel.Click += (_, _) => Leave();
        _create = Parts.Action(Text.Counted("builder.bulk.create", 0), "TvGenreCreate", style: "AccentButtonStyle", height: 36);
        // Room for any count, so that Cancel stays where it is while genres are ticked.
        _create.MinWidth = 172;
        _create.Click += async (_, _) => await CreateAsync();
        _actions.Children.Add(_cancel);
        _actions.Children.Add(_create);
        Parts.Polite(Parts.Named(_status, "TvGenreStatus"));
        _footerRow.Children.Add(_status);
        _footerRow.Children.Add(_actions);
        _footer = new Border { Child = _footerRow, BorderThickness = new(0, 1, 0, 0), BorderBrush = Parts.Line, Background = Ui.Solid(Ui.Surface, .55) };

        foreach (var height in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto }) _layout.RowDefinitions.Add(new() { Height = height });
        Grid.SetRow(_scroll, 1);
        Grid.SetRow(_error, 2);
        Grid.SetRow(_footer, 3);
        foreach (var part in new FrameworkElement[] { _header, _close, _scroll, _error, _footer }) _layout.Children.Add(part);

        _dialog = new ContentDialog { XamlRoot = root, Content = _layout, CornerRadius = new(Parts.Radius2Xl) };
        // The dialog is as large as its content, which is sized from the window.
        _dialog.Resources["ContentDialogPadding"] = new Thickness(0);
        _dialog.Resources["ContentDialogTitleMargin"] = new Thickness(0);
        _dialog.Resources["ContentDialogMaxWidth"] = 4000d;
        _dialog.Resources["ContentDialogMaxHeight"] = 4000d;
        _dialog.Resources["ContentDialogMinHeight"] = 0d;
        Parts.Named(_dialog, "TvGenreDialog", Text.T("builder.bulk.title"));
        _dialog.Opened += (_, _) => _order.Box.Focus(FocusState.Programmatic);
        // Escape. While channels are being created the dialog stays.
        _dialog.Closing += (_, args) => { if (!_leaving && _state.Creating) args.Cancel = true; };
    }

    internal async Task ShowAsync(Page owner, MonitorAuthorityLease lease)
    {
        var queue = owner.DispatcherQueue;
        void Gone() { _leaving = true; _dialog.Hide(); }
        void Left(object sender, RoutedEventArgs args) { if (!owner.IsLoaded) Gone(); }
        void Resized(XamlRoot sender, XamlRootChangedEventArgs args) => Fit();
        Fit();
        _state.Changed += Follow;
        owner.Unloaded += Left;
        _root.Changed += Resized;
        try
        {
            // The page's lease ends with the page and with its authority; the dialog goes with it.
            using var retired = lease.Token.Register(() => queue.TryEnqueue(Gone));
            var shown = _dialog.ShowAsync();
            Follow();
            _ = _state.LoadAsync();
            await shown;
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            // Another dialog of the app is open: this one is not opened over it.
        }
        finally
        {
            _state.Changed -= Follow;
            owner.Unloaded -= Left;
            _root.Changed -= Resized;
        }
    }

    private void Leave()
    {
        if (_state.Creating) return;
        _leaving = true;
        _dialog.Hide();
    }

    private async Task CreateAsync()
    {
        if (!await _state.CreateAsync() || _leaving || !_state.IsCurrent) return;
        App.Services.GetService<ToastService>()?.Success(Text.Counted("builder.bulk.created", _state.CreatedCount));
        _leaving = true;
        _dialog.Hide();
    }

    /// <summary>The WebUI's picker: 1000 by 860 at most from 1024 wide, and below that as much of the window as it can have.</summary>
    private void Fit()
    {
        var window = _root.Size;
        var centered = window.Width >= CenteredFrom;
        _narrow = window.Width < 640;
        var width = Math.Max(288, centered ? Math.Min(1000, window.Width - 48) : window.Width - 16);
        var height = Math.Max(360, centered ? Math.Min(860, window.Height - 64) : window.Height - 40);
        // Inside the dialog's own edge.
        _layout.Width = width - 2;
        _layout.Height = height - 2;
        var side = _narrow ? 20 : 28;
        _header.Padding = new(side, _narrow ? 20 : 24, side, 16);
        _body.Padding = new(side, 0, side, 20);
        _error.Margin = new(side, 0, side, 12);
        _footer.Padding = new(side, 16, side, 16);
        LayOutControls(width - 2 - 2 * side);
        LayOutFooter();
        Columns(_head);
        // On a narrow window a column name may take two lines; the header has their room in both of its states.
        _head.MinHeight = _narrow ? 44 : 36;
        foreach (Grid row in _placeholders.Children.Cast<Border>().Select(border => (Grid)border.Child)) Columns(row);
        for (var at = 0; at < _genres.Length; at++)
            if (_rows.TryGetElement(at) is ContentControl { Content: AdminTvGenreRowView view }) Draw(view, at);
    }

    /// <summary>Order, number and the two buttons on one line, as far as they fit, as the WebUI wraps them.</summary>
    private void LayOutControls(double width)
    {
        var lines = width >= 644 ? 1 : width >= 436 ? 2 : 3;
        _controls.ColumnDefinitions.Clear();
        _controls.RowDefinitions.Clear();
        if (lines < 3)
        {
            _controls.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            _controls.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        }
        _controls.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        for (var at = 0; at < lines; at++) _controls.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _order.Box.Width = lines < 3 ? OrderWidth : double.NaN;
        _order.Box.HorizontalAlignment = lines < 3 ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
        Place(_orderField, 0, 0, 1);
        Place(_startField, lines == 3 ? 1 : 0, lines == 3 ? 0 : 1, 1);
        Place(_selection, lines - 1, lines == 1 ? 2 : 0, lines == 1 ? 1 : lines == 2 ? 3 : 1);

        static void Place(FrameworkElement part, int row, int column, int span)
        {
            Grid.SetRow(part, row);
            Grid.SetColumn(part, column);
            Grid.SetColumnSpan(part, span);
        }
    }

    /// <summary>On a narrow window what will be made has a line of its own, instead of being cut beside the buttons.</summary>
    private void LayOutFooter()
    {
        _footerRow.ColumnDefinitions.Clear();
        _footerRow.RowDefinitions.Clear();
        _footerRow.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        if (_narrow)
        {
            _footerRow.RowDefinitions.Add(new() { Height = GridLength.Auto });
            _footerRow.RowDefinitions.Add(new() { Height = GridLength.Auto });
        }
        else _footerRow.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        _status.MinHeight = 20;
        Grid.SetRow(_actions, _narrow ? 1 : 0);
        Grid.SetColumn(_actions, _narrow ? 0 : 1);
    }

    private void Follow()
    {
        var view = _state.View;
        var table = view == AdminTvGenreView.Table;
        var ready = _state.Ready;
        _all.IsEnabled = _none.IsEnabled = ready;
        _order.Box.IsEnabled = _start.IsEnabled = !_state.Creating;
        _order.Set(AdminTvGenreRules.Orders, _state.Ordering);

        var offered = _state.Offered ?? "";
        if (_start.PlaceholderText != offered) _start.PlaceholderText = offered;
        var number = _state.TypedStart ?? offered;
        // Text that was typed and is not yet told to the state is not written over.
        if (_start.Text == _written && _written != number) _start.Text = _written = number;
        var bad = _state.BadStart;
        AutomationProperties.SetLiveSetting(_help, bad ? AutomationLiveSetting.Assertive : AutomationLiveSetting.Off);
        _help.Foreground = bad ? Ui.Solid(Ui.Destructive) : Parts.Muted;
        AdminSettingsUi.UpdateLiveText(_help, Text.T(bad ? "live.field.numberStartInvalid" : "builder.bulk.firstNumberHelp"));

        Parts.Show(_failed, view == AdminTvGenreView.Failed);
        if (view == AdminTvGenreView.Failed) AdminSettingsUi.UpdateLiveText(_failedText, _state.FailureText);
        Parts.Show(_empty, view == AdminTvGenreView.NoGenres);
        Parts.Show(_noRoom, table && _state.NoRoom);
        Parts.Show(_table, table || view == AdminTvGenreView.Counting);
        Parts.Show(_counting, !table);
        foreach (var column in _columns) Parts.Show(column, table);
        Parts.Show(_placeholders, !table);
        Parts.Show(_rows, table);
        if (table)
        {
            var genres = _state.Rows.Select(row => row.Genre).ToArray();
            if (!_genres.SequenceEqual(genres)) _rows.ItemsSource = _genres = genres;
            // Rows on screen change in place; those that scroll in are drawn as they are prepared.
            for (var at = 0; at < _genres.Length; at++)
                if (_rows.TryGetElement(at) is ContentControl { Content: AdminTvGenreRowView drawn }) Draw(drawn, at);
        }

        var count = table ? _state.Chosen.Count : 0;
        AdminSettingsUi.UpdateLiveText(_status, !ready || _state.SelectionError != null ? ""
            : _state.Numbering ? Text.UpdatingNumbers : Text.Counted("builder.bulk.willCreate", count));
        Parts.SetTip(_status, _status.Text.Length > 0 ? _status.Text : null);
        Parts.Relabel(_create, _state.Creating ? AppStrings.Get("web.ui.saving", fallback: "Saving\u2026") : Text.Counted("builder.bulk.create", count));
        _create.IsEnabled = _state.CanCreate;
        _cancel.IsEnabled = _close.IsEnabled = !_state.Creating;

        var error = _state.SelectionError ?? _state.Error;
        Parts.Show(_error, error != null);
        AdminSettingsUi.UpdateLiveText(_error, error ?? "");
    }

    private void Draw(AdminTvGenreRowView view, int index)
    {
        if (index < 0 || index >= _state.Rows.Count) return;
        var row = _state.Rows[index];
        Columns(view);
        view.Show(row, _state.IsTicked(row), _state.NumberOf(row), _state.Ready, _state.Unconfirmed(row.Genre), divided: index > 0);
    }

    /// <summary>Tick, number, channel and matching titles, the same in the header, the placeholders and every row.</summary>
    private void Columns(Grid grid)
    {
        double number = _narrow ? 72 : 80;
        if (grid.ColumnDefinitions.Count == 4 && grid.ColumnDefinitions[1].Width.Value == number) return;
        grid.ColumnDefinitions.Clear();
        foreach (var width in new[] { new GridLength(40), new GridLength(number), new GridLength(3, GridUnitType.Star), new GridLength(2, GridUnitType.Star) })
            grid.ColumnDefinitions.Add(new() { Width = width });
    }

    private Border Placeholder(int index)
    {
        var cells = new Grid { MinHeight = 40 };
        foreach (var (column, width, margin) in new[] { (0, 16d, 12d), (1, 20d, 8d), (2, 120d + index % 3 * 24, 8d), (3, 96d + index % 2 * 24, 12d) })
        {
            var bar = AdminSettingsUi.Skeleton(column == 0 ? 16 : 12, width);
            bar.CornerRadius = new(4);
            bar.Margin = new(margin, 0, 0, 0);
            bar.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(bar, column);
            cells.Children.Add(bar);
        }
        return Parts.Decorative(new Border { Child = cells, BorderThickness = new(0, index > 0 ? 1 : 0, 0, 0), BorderBrush = Ui.Solid(Ui.Border, .6) });
    }

    private static StackPanel Field(string label, FrameworkElement input)
    {
        var text = Parts.Text(label, medium: true);
        return new() { Spacing = 6, VerticalAlignment = VerticalAlignment.Bottom, Children = { text, input } };
    }
}

/// <summary>One genre of the review table. It is filled again in place, also when the list reuses it for another genre.</summary>
internal sealed class AdminTvGenreRowView : Grid
{
    // The template is 32 high with a 20 box in its middle: 4 from the top centres it on the first line.
    private readonly CheckBox _tick = new() { MinWidth = 0, MinHeight = 0, Width = 20, Height = 32, Padding = new(0), Margin = new(12, 4, 0, 0), VerticalAlignment = VerticalAlignment.Top };
    private readonly TextBlock _number = Cell(muted: false);
    private readonly TextBlock _name = Cell(muted: false);
    private readonly TextBlock _existing = Parts.Text("", 12);
    private readonly TextBlock _matches = Cell(muted: false);
    private string _genre = "";
    private bool _filling;

    internal AdminTvGenreRowView(Action<string, bool> toggle)
    {
        MinHeight = 40;
        BorderBrush = Ui.Solid(Ui.Border, .6);
        _tick.Checked += (_, _) => { if (!_filling) toggle(_genre, true); };
        _tick.Unchecked += (_, _) => { if (!_filling) toggle(_genre, false); };
        Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(_number, FontNumeralAlignment.Tabular);
        Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(_matches, FontNumeralAlignment.Tabular);
        _number.Margin = new(8, 10, 4, 10);
        _name.FontWeight = FontWeights.Medium;
        _name.TextReadingOrder = TextReadingOrder.DetectFromContent;
        // A press on the name ticks it, as a label does.
        _name.Tapped += (_, _) => { if (_tick.IsEnabled) _tick.IsChecked = _tick.IsChecked != true; };
        _existing.Foreground = Ui.Solid(Ui.Warning);
        _existing.TextReadingOrder = TextReadingOrder.DetectFromContent;
        var channel = new StackPanel { Margin = new(8, 10, 8, 10), Children = { _name, _existing } };
        _matches.Margin = new(12, 10, 12, 10);
        Grid.SetColumn(_number, 1);
        Grid.SetColumn(channel, 2);
        Grid.SetColumn(_matches, 3);
        foreach (var part in new FrameworkElement[] { _tick, _number, channel, _matches }) Children.Add(part);
    }

    internal void Show(AdminTvGenreRow row, bool ticked, string? number, bool enabled, bool unconfirmed, bool divided)
    {
        _genre = row.Genre;
        _tick.IsEnabled = enabled;
        BorderThickness = new(0, divided ? 1 : 0, 0, 0);
        _filling = true;
        try { _tick.IsChecked = ticked; }
        finally { _filling = false; }
        var name = Text.T("builder.bulk.tick", ("name", row.Genre));
        AutomationProperties.SetName(_tick, name);
        AutomationProperties.SetAutomationId(_tick, "TvGenreTick_" + row.Genre);
        AutomationProperties.SetAutomationId(_number, "TvGenreNumber_" + row.Genre);
        Parts.SetText(_number, number ?? Text.None);
        Parts.SetText(_name, row.Genre);
        var warning = row.Existing is { } channel ? AdminTvGenreRules.Existing(channel) : "";
        if (unconfirmed) warning = warning.Length == 0 ? Text.UnknownOutcome : warning + "\n" + Text.UnknownOutcome;
        Parts.Show(_existing, warning.Length > 0);
        Parts.SetText(_existing, warning);
        Parts.SetText(_matches, AdminTvGenreRules.Matches(row));
        var ink = ticked ? Parts.Ink : Parts.Muted;
        _number.Foreground = _name.Foreground = _matches.Foreground = ink;
    }

    private static TextBlock Cell(bool muted)
    {
        var text = Parts.Text("", muted: muted);
        text.VerticalAlignment = VerticalAlignment.Top;
        return text;
    }
}
