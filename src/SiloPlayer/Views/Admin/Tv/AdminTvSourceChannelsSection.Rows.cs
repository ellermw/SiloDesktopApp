using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using SiloPlayer.Controls;
using SiloPlayer.Core.Models.Admin;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Parts = SiloPlayer.Views.Admin.Tv.AdminTvSourceChannelsUi;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourceChannelsText;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>The rows of the page of channels shown, what stands in their place, and the pager under them.</summary>
internal sealed partial class AdminTvSourceChannelsSection : IAdminTvSourceChannelRowHost
{
    /// <summary>Rows made at once: more than a window shows. The rest follow while nothing else is to be done.</summary>
    private const int FirstRows = 14, MoreRows = 9;
    private const int Placeholders = 12;

    private readonly AdminTvSourceChannelTable _table = new();
    private readonly List<AdminTvSourceChannelRow> _rows = [];
    private readonly List<AdminTvSourceChannelPlaceholder> _placeholders = [];
    private readonly Border _tablePanel = new() { BorderThickness = new(1), CornerRadius = new(Kit.Radius2Xl) };
    private readonly StackPanel _failed = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly TextBlock _noMatch = Kit.Polite(Kit.Named(Kit.Text(Text.T("live.channels.noMatch"), muted: true), "TvSourceChannelsNoMatch"));
    private readonly StackPanel _pager = new() { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
    private readonly TextBlock _pageText = Kit.Polite(Kit.Named(Kit.Text("", muted: true, wrap: false), "TvSourceChannelsPage"));
    private Button _previous = null!, _next = null!;
    private AdminTvGuidePicker? _picker;
    private int _rowsMissing;
    private bool _rowsQueued;

    AdminTvLogos? IAdminTvSourceChannelRowHost.Logos => _disposed ? null : _logos;

    private void BuildRows()
    {
        var look = Kit.Panel(new Border(), Kit.Radius2Xl, 0);
        (_tablePanel.Background, _tablePanel.BorderBrush) = (look.Background, look.BorderBrush);
        _tablePanel.Child = _table;
        for (var at = 0; at < Placeholders; at++)
        {
            var row = new AdminTvSourceChannelPlaceholder { HasLine = at < Placeholders - 1 };
            _placeholders.Add(row);
            _table.Children.Add(row);
        }

        _failed.Children.Add(Kit.Text(Text.T("live.channels.loadFailed")));
        var retry = Kit.Action(Text.T("common.retry"), "TvSourceChannelsRetry");
        retry.Click += (_, _) => _controller.Retry();
        _failed.Children.Add(retry);
        AutomationProperties.SetLiveSetting(_failed, AutomationLiveSetting.Assertive);
        Kit.Named(_failed, "TvSourceChannelsFailed", Text.T("live.channels.loadFailed"));
        _noMatch.HorizontalAlignment = HorizontalAlignment.Center;
        _noMatch.Margin = new(0, 16, 0, 16);

        _previous = Kit.IconAction("chevron-left", Text.T("web.ui.pagination.previous"), "TvSourceChannelsPrevious", "OutlineButtonStyle");
        _next = Kit.IconAction("chevron-right", Text.T("web.ui.pagination.next"), "TvSourceChannelsNext", "OutlineButtonStyle");
        _previous.Click += (_, _) => _controller.PreviousPage();
        _next.Click += (_, _) => _controller.NextPage();
        foreach (var part in new FrameworkElement[] { _pageText, _previous, _next }) _pager.Children.Add(part);
        AutomationProperties.SetName(_pager, Text.T("web.ui.pagination.label"));
    }

    private void ClearRows()
    {
        foreach (var row in _rows) Parts.Show(row, false);
        foreach (var row in _placeholders) Parts.Show(row, true);
        _table.SetNumbers("");
        _rowsMissing = 0;
        Parts.Show(_tablePanel, true);
        AutomationProperties.SetItemStatus(_table, Text.T("common.loading"));
    }

    private void DrawRows()
    {
        var rows = _controller.Rows;
        var failed = _controller.Failed;
        var first = _controller.Page == null && !failed;
        Parts.Show(_failed, failed || _controller.CountFailed);
        Parts.Show(_noMatch, !first && !failed && rows.Count == 0);
        Parts.Show(_tablePanel, first || rows.Count > 0);
        foreach (var row in _placeholders) Parts.Show(row, first);

        // The rows of the list before stay until the next one is there, dimmed. They keep the keyboard, and nothing is done to them.
        var waits = !first && !_controller.CanChoose;
        _tablePanel.Opacity = waits ? .6 : 1;
        _table.IsHitTestVisible = !waits;
        AutomationProperties.SetItemStatus(_table, first || waits ? Text.T("common.loading") : "");

        // Rows there are views for are drawn at once; views that are missing are made a few at a time, from the top.
        while (_rows.Count < Math.Min(FirstRows, rows.Count)) AddRow();
        _rowsMissing = Math.Max(0, rows.Count - _rows.Count);
        if (_rowsMissing > 0) QueueRows();
        _table.SetNumbers(rows.Select(row => row.Number ?? "").DefaultIfEmpty("").MaxBy(number => number.Length)!);
        var (canMatch, sourceEnabled) = (_controller.CanMatch, _controller.Source.Enabled);
        for (var at = 0; at < _rows.Count; at++)
        {
            var row = _rows[at];
            Parts.Show(row, at < rows.Count);
            if (at >= rows.Count) continue;
            row.HasLine = at < rows.Count - 1;
            row.Update(new(rows[at], _controller.IsChosen(rows[at]), _controller.IsOn(rows[at]), canMatch, sourceEnabled));
        }
    }

    private void AddRow()
    {
        var row = new AdminTvSourceChannelRow(this);
        _rows.Add(row);
        _table.Children.Add(row);
    }

    private void QueueRows()
    {
        if (_rowsQueued) return;
        _rowsQueued = _dispatcher.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            _rowsQueued = false;
            if (_disposed || !_revealed) return;
            for (var more = 0; more < MoreRows && _rows.Count < _controller.Rows.Count; more++) AddRow();
            QueueDraw();
        });
    }

    private void DrawPager()
    {
        // Also after a page that could not be read: the one before it can be gone back to.
        Parts.Show(_pager, _controller.HasPager && _rowsMissing == 0);
        // The page is said once it is the page shown, never while the rows of the last one are still up.
        if (_controller.Settled)
        {
            var page = Text.Number(_controller.PageNumber);
            Kit.SetText(_pageText, _controller.PageCount is { } pages
                ? Text.T("web.ui.pagination.compact", ("page", page), ("pages", Text.Number(pages))) : Text.T("web.ui.pagination.page", ("page", page)));
        }
        Parts.HoldPager(_previous, _next, _controller.CanGoBack, _controller.CanGoNext, _controller.Settled);
    }

    // --- What a row asks for ------------------------------------------------------------

    void IAdminTvSourceChannelRowHost.Choose(AdminTvSourceChannel channel, bool on, bool extend)
    {
        _controller.ChooseRow(channel, on, extend);
        // Also when it was refused: the tick goes back then.
        QueueDraw();
    }

    void IAdminTvSourceChannelRowHost.Turn(AdminTvSourceChannel channel, bool on)
    {
        _ = _controller.SetOnAsync(channel, on);
        QueueDraw();
    }

    void IAdminTvSourceChannelRowHost.Edit(AdminTvSourceChannel channel) => _controller.Edit(channel);

    void IAdminTvSourceChannelRowHost.PickGuide(AdminTvSourceChannel channel, FrameworkElement at)
    {
        if (_disposed || _controller.OpenPicker(channel) is not { } model) return;
        // Only this opening: by the time its flyout is gone another one can be open.
        (_picker ??= new()).Open(model, at, () => { if (ReferenceEquals(_controller.Picker, model)) _controller.ClosePicker(); });
    }
}
