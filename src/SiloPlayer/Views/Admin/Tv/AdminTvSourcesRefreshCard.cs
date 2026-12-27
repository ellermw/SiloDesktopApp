using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Documents;
using SiloPlayer.Controls;
using SiloPlayer.Core.Services.Admin;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourcesText;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>What the status card tells of a source now.</summary>
/// <param name="Review">The source has no channels and was never read: its refresh is what the page is for.</param>
/// <param name="CanRefresh">Not while one runs, nor while there is nothing to read.</param>
internal sealed record AdminTvSourcesRefreshView(string Label, bool Review, bool Running, bool CanRefresh, bool CanApplyHeld, bool HasAddress, IReadOnlyList<AdminTvSourceFact> Facts,
    IReadOnlyList<AdminTvSourceLine> Lines, bool ReadFailed, string? Held, string? HeldAgain, string? Notice);

/// <summary>
/// The state of a source or a guide source, and what reads it again (WebUI <c>RefreshPanel</c>). What a refresh says has one line of the card from the
/// start, so that starting one moves nothing.
/// </summary>
internal sealed class AdminTvSourcesRefreshCard
{
    /// <summary>From this window width the facts stand in two columns.</summary>
    private const double TwoColumnsFrom = 1024;

    private readonly Button _refresh;
    private readonly Grid _facts = new() { ColumnSpacing = 16, RowSpacing = 8 };
    private readonly List<(TextBlock Label, FrameworkElement Value)> _cells = [];
    private readonly Border _heldBox;
    private readonly TextBlock _held = Kit.Text(""), _heldAgain = Kit.Text("", 12, muted: true);
    private readonly Button _apply;
    private readonly AdminTvSourcesNote _notice = new("circle-alert", Kit.Polite(Kit.Text("")), AdminTvSourcesUi.Amber);
    private readonly TextBlock _noAddress = Kit.Text(Text.T("live.refresh.noAddress"), muted: true);
    private readonly AdminTvSourcesLines _lines = new(14) { MinHeight = 20 };
    private readonly LogsWrapPanel _readFailed;
    private string? _factsKey, _buttonKey;
    private double _window = 1440;
    private AdminTvSourcesRefreshView? _shown;

    internal AdminTvSourcesCard Card { get; }

    internal AdminTvSourcesRefreshCard(Func<Task> refresh, Action applyHeld, Func<Task> readAgain)
    {
        _refresh = Kit.Action(Text.T("live.refresh.now"), "TvSourceRefresh", height: 36);
        // It keeps the keyboard while the refresh it started runs.
        _refresh.AllowFocusWhenDisabled = true;
        _refresh.Click += (_, _) => _ = refresh();
        Card = new(Text.T("live.refresh.title"), "TvSourceStatus", actions: _refresh);
        Card.Body.Spacing = 12;
        Card.Body.Children.Add(_facts);

        Kit.Named(_held, "TvSourceHeld");
        _apply = Kit.Action(Text.T("live.held.apply"), "TvSourceHeldApply");
        _apply.HorizontalAlignment = HorizontalAlignment.Left;
        _apply.Click += (_, _) => applyHeld();
        _heldBox = Kit.Warning("circle-pause", new StackPanel { Spacing = 8, Children = { _held, _heldAgain, _apply } });
        _heldBox.CornerRadius = new(Kit.RadiusMd);
        Card.Body.Children.Add(_heldBox);
        Kit.Named(_notice.Block, "TvSourceNotice");
        _notice.Block.Foreground = AdminTvSourcesUi.Amber;
        Card.Body.Children.Add(_notice);
        Card.Body.Children.Add(_noAddress);
        Kit.Polite(Kit.Named(_lines, "TvSourceRefreshLines"));
        Card.Body.Children.Add(_lines);
        _readFailed = AdminTvSourcesUi.Failure(Text.T("live.refresh.readFailed"), "TvSourceStatusRetry", readAgain);
        Card.Body.Children.Add(_readFailed);
    }

    internal void Fit(double window)
    {
        Card.Fit(window);
        _window = window;
        if (_shown is { } shown) ShowFacts(shown.Facts);
    }

    internal void Show(AdminTvSourcesRefreshView view)
    {
        _shown = view;
        ShowButton(view);
        ShowFacts(view.Facts);
        Kit.Show(_heldBox, view.Held != null);
        AdminSettingsUi.UpdateLiveText(_held, view.Held ?? "");
        Kit.SetText(_heldAgain, view.HeldAgain ?? "");
        _apply.IsEnabled = view.CanApplyHeld;
        _notice.Say(view.Notice);
        Kit.Show(_noAddress, !view.HasAddress);
        _lines.Set(view.Lines);
        Kit.Show(_readFailed, view.ReadFailed);
    }

    private void ShowButton(AdminTvSourcesRefreshView view)
    {
        _refresh.IsEnabled = view.CanRefresh;
        var key = view.Label + view.Review + view.Running;
        if (key == _buttonKey) return;
        _buttonKey = key;
        _refresh.Style = (Style)Application.Current.Resources[view.Review ? "AccentButtonStyle" : "OutlineButtonStyle"];
        var ink = view.Review ? Ui.ColorOf("AccentForegroundBrush", Microsoft.UI.Colors.Black) : Ui.Foreground;
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        content.Children.Add(view.Running ? Ui.Spinner(16, ink, "loader-circle") : Ui.Icon("refresh-cw", 16, ink));
        content.Children.Add(new TextBlock { Text = view.Label, FontSize = 14, Foreground = Ui.Solid(ink), VerticalAlignment = VerticalAlignment.Center });
        _refresh.Content = content;
        AutomationProperties.SetName(_refresh, view.Label);
    }

    private void ShowFacts(IReadOnlyList<AdminTvSourceFact> facts)
    {
        var pairs = _window >= TwoColumnsFrom ? 2 : 1;
        var size = _window >= 640 ? 14 : 12;
        var key = pairs + "\n" + size + "\n" + string.Join('\n', facts.Select(fact => fact.Label + fact.Wide + (fact.Hidden != null)));
        if (key != _factsKey)
        {
            _factsKey = key;
            LayOut(facts, pairs, size);
        }
        for (var at = 0; at < facts.Count; at++)
        {
            Kit.SetText(_cells[at].Label, facts[at].Label);
            if (_cells[at].Value is AdminTvSourcesLines lines) lines.Set(facts[at].Lines);
            else if (_cells[at].Value is TextBlock address)
            {
                ((Run)address.Inlines[0]).Text = facts[at].Lines[0].Text;
                ((Run)address.Inlines[1]).Text = facts[at].Hidden ?? "";
            }
        }
    }

    private void LayOut(IReadOnlyList<AdminTvSourceFact> facts, int pairs, double size)
    {
        _cells.Clear();
        _facts.Children.Clear();
        _facts.ColumnDefinitions.Clear();
        _facts.RowDefinitions.Clear();
        for (var pair = 0; pair < pairs; pair++)
        {
            _facts.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            _facts.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        }
        var (row, place) = (0, 0);
        foreach (var fact in facts)
        {
            // A wide one has a line of its own.
            if (place == pairs || fact.Wide && place > 0) { row++; place = 0; }
            while (_facts.RowDefinitions.Count <= row) _facts.RowDefinitions.Add(new() { Height = GridLength.Auto });
            var label = Kit.Text("", size, muted: true, wrap: false);
            label.VerticalAlignment = VerticalAlignment.Top;
            FrameworkElement value;
            if (fact.Hidden == null) value = new AdminTvSourcesLines(size);
            else
            {
                var address = Kit.Text("", size);
                address.Inlines.Add(new Run());
                address.Inlines.Add(new Run { Foreground = Kit.Muted });
                value = LogsNativeUi.Address(address);
            }
            value.VerticalAlignment = VerticalAlignment.Top;
            Grid.SetRow(label, row);
            Grid.SetColumn(label, place * 2);
            Grid.SetRow(value, row);
            Grid.SetColumn(value, place * 2 + 1);
            if (fact.Wide) Grid.SetColumnSpan(value, pairs * 2 - 1);
            _facts.Children.Add(label);
            _facts.Children.Add(value);
            _cells.Add((label, value));
            place = fact.Wide ? pairs : place + 1;
        }
    }
}
