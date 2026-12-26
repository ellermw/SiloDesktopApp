using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Documents;
using SiloPlayer.Controls;
using SiloPlayer.Core.Services.Admin;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourcesText;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>The two lists of the page: the channel sources, and the guides.</summary>
internal sealed partial class AdminTvSourcesListView
{
    private AdminTvSourcesList _sources = null!, _guideSources = null!;

    private void BuildLists()
    {
        _sources = new(Host, Text.T("live.sources.channelSources"), Text.T("live.sources.channelSourcesHelp"), "TvSourcesList", "antenna", AdminTvSourceRowView.UsualHeight,
            Text.T("live.sources.empty.title"), Text.T("live.sources.empty.body"), _controller.RetrySourcesAsync,
            // Asked first: on publishes its channels, off ends its streams.
            _controller.AskSwitch);
        _guideSources = new(Host, Text.T("live.sources.guideSources"), Text.T("live.sources.guideSourcesHelp"), "TvGuideSourcesList", "calendar-clock", AdminTvSourceRowView.UsualGuideHeight,
            Text.T("live.sources.emptyGuide.title"), Text.T("live.sources.emptyGuide.body"), _controller.RetryGuidesAsync,
            (id, enable) => _ = _controller.SwitchGuideAsync(id, enable));
    }
}

/// <summary>A list of sources in its card (WebUI <c>SourceRows</c>). A failed read keeps the rows of the one before it.</summary>
internal sealed class AdminTvSourcesList
{
    private const int Placeholders = 3;

    private readonly StackPanel _cover = new();
    private readonly LogsWrapPanel _failed;
    private readonly StackPanel _empty = new() { Padding = new(24), Visibility = Visibility.Collapsed };
    private readonly StackPanel _rows = new();
    private readonly AdminTvSourcesViews<AdminTvSourceRow, AdminTvSourceRowView> _views;
    private readonly double _usual;
    private double _side = 20;

    internal AdminTvSourcesCard Card { get; }

    internal AdminTvSourcesList(AdminTvSourcesHost host, string title, string description, string id, string icon, double usual, string emptyTitle, string emptyBody, Func<Task> retry,
        Action<string, bool> turn)
    {
        Card = new(title, id, description, padded: false);
        _usual = usual;
        for (var at = 0; at < Placeholders; at++) _cover.Children.Add(Kit.Decorative(Placeholder(at == 0)));
        _failed = AdminTvSourcesUi.Failure(Text.T("live.sources.loadFailed"), id + "Retry", retry);

        var mark = Kit.Decorative(AdminTvSourcesUi.Icon(icon, 28, Kit.Muted));
        mark.HorizontalAlignment = HorizontalAlignment.Center;
        var heading = Kit.Text(emptyTitle);
        heading.FontWeight = FontWeights.SemiBold;
        heading.Margin = new(0, 8, 0, 0);
        AutomationProperties.SetHeadingLevel(heading, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level3);
        Kit.Named(heading, id + "Empty");
        var body = Kit.Text(emptyBody, muted: true);
        body.MaxWidth = 448;
        body.Margin = new(0, 4, 0, 0);
        _empty.Children.Add(mark);
        foreach (var text in new[] { heading, body })
        {
            text.TextAlignment = TextAlignment.Center;
            text.HorizontalAlignment = HorizontalAlignment.Center;
            _empty.Children.Add(text);
        }
        _views = new(_rows, row => row.Id, row => new AdminTvSourceRowView(host, row, icon, turn), (view, row, first) => view.Show(row, first));
        foreach (var part in new FrameworkElement[] { _cover, _failed, _empty, _rows }) Card.Body.Children.Add(part);
    }

    private static Border Placeholder(bool first)
    {
        var row = new Grid { ColumnSpacing = 12 };
        foreach (var width in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto }) row.ColumnDefinitions.Add(new() { Width = width });
        row.Children.Add(Center(AdminTvSourcesUi.Skeleton(40, 40, Kit.RadiusXl)));
        var words = new StackPanel { Spacing = 8, VerticalAlignment = VerticalAlignment.Center, Children = { AdminTvSourcesUi.UpTo(200, AdminTvSourcesUi.Skeleton(16, radius: 6)), AdminTvSourcesUi.UpTo(280, AdminTvSourcesUi.Skeleton(12, radius: 6)), AdminTvSourcesUi.UpTo(140, AdminTvSourcesUi.Skeleton(12, radius: 6)) } };
        Grid.SetColumn(words, 1);
        row.Children.Add(words);
        var toggle = Center(AdminTvSourcesUi.Skeleton(18, 32));
        Grid.SetColumn(toggle, 2);
        row.Children.Add(toggle);
        return new Border { Child = row, BorderThickness = new(0, first ? 0 : 1, 0, 0), BorderBrush = AdminTvSourcesUi.Rule };

        static Border Center(Border border)
        {
            border.VerticalAlignment = VerticalAlignment.Center;
            return border;
        }
    }

    internal void Fit(double window)
    {
        Card.Fit(window);
        _side = AdminTvSourcesCard.Gutter(window);
        _failed.Margin = new(_side);
        foreach (var row in _cover.Children.OfType<Border>())
        {
            row.Padding = new(_side, 0, _side, 0);
            // On a phone the address has a line of its own, and the counts take two.
            ((FrameworkElement)row.Child).Height = window >= 480 ? _usual : AdminTvSourceRowView.UsualPhoneHeight;
        }
        foreach (var row in _rows.Children.OfType<AdminTvSourceRowView>()) row.Padding = new(_side, 0, _side, 0);
    }

    internal void Cover()
    {
        Kit.Show(_cover, true);
        Kit.Show(_failed, false);
        Kit.Show(_empty, false);
        _views.Set([]);
    }

    internal void Draw(IReadOnlyList<AdminTvSourceRow>? rows, bool failed, bool switching)
    {
        Kit.Show(_cover, rows == null && !failed);
        Kit.Show(_failed, failed);
        Kit.Show(_empty, rows is { Count: 0 });
        _views.Set(rows ?? []);
        foreach (var row in rows ?? []) if (_views.Of(row.Id) is { } view)
        {
            view.Allow(!switching);
            if (view.Padding.Left != _side) view.Padding = new(_side, 0, _side, 0);
        }
    }
}

/// <summary>One source in its list: what it is, how it is doing, and its switch. The words are one link to its page.</summary>
internal sealed partial class AdminTvSourceRowView : Grid
{
    /// <summary>The height of a row whose state is one line, without the rule above it: its placeholder has it. A guide has no badge beside its name.</summary>
    internal const double UsualHeight = 98, UsualGuideHeight = 96, UsualPhoneHeight = 134;

    private readonly TextBlock _name = AdminTvSourcesUi.Name();
    private readonly TextBlock _badgeText = Kit.Text("");
    private readonly Border _badge;
    private readonly TextBlock _address = Kit.Text("", 12, muted: true, wrap: false);
    private readonly TextBlock _facts = Kit.Text("", 12, muted: true);
    private readonly AdminTvSourcesLines _state = new(12);
    private readonly Button? _link;
    private readonly ToggleSwitch _switch;
    private bool _enabled = true, _syncing;

    internal AdminTvSourceRowView(AdminTvSourcesHost host, AdminTvSourceRow row, string icon, Action<string, bool> turn)
    {
        var id = row.Id;
        BorderBrush = AdminTvSourcesUi.Rule;
        Kit.Named(this, "TvSourcesRow_" + id);
        _badge = Kit.Badge(_badgeText, "secondary");
        LogsNativeUi.LeftToRight(_address);
        var head = new LogsWrapPanel { Spacing = 8, RowSpacing = 4, CenterItemsVertically = true };
        head.Children.Add(_name);
        head.Children.Add(_badge);
        head.Children.Add(_address);
        var words = new StackPanel { Spacing = 4, Children = { head, _facts, _state } };

        var grid = new Grid { ColumnSpacing = 12, Margin = new(0, 12, 0, 12) };
        foreach (var width in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto }) grid.ColumnDefinitions.Add(new() { Width = width });
        grid.Children.Add(AdminTvSourcesUi.Square(icon, 40, 20, Kit.RadiusXl));
        FrameworkElement body;
        if (host.Opener(row.Href) is { } open)
        {
            _link = new Button
            {
                Content = words, Style = (Style)Application.Current.Resources["GhostButtonStyle"], HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            };
            _link.MinHeight = 0;
            _link.Padding = new(8, 6, 8, 6);
            _link.Margin = new(-8, 0, -8, 0);
            _link.CornerRadius = new(Kit.RadiusLg);
            _link.Click += (_, _) => open();
            Kit.Named(_link, "TvSourcesOpen_" + id);
            body = _link;
        }
        else body = new Border { Child = words, Padding = new(0, 6, 0, 6) };
        SetColumn(body, 1);
        grid.Children.Add(body);
        _switch = AdminTvSourcesUi.Switch("TvSourcesOn_" + id, row.SwitchLabel);
        _switch.Toggled += (_, _) =>
        {
            if (_syncing || _switch.IsOn == _enabled) return;
            var wanted = _switch.IsOn;
            // It shows what the server has: it turns once the write is answered and the list was read again.
            Turn(_enabled, back: true);
            turn(id, wanted);
        };
        SetColumn(_switch, 2);
        grid.Children.Add(_switch);
        Children.Add(grid);
    }

    private void Turn(bool on, bool back = false)
    {
        _syncing = true;
        try
        {
            if (back) AdminTvSourcesUi.TurnBack(_switch, on);
            else if (_switch.IsOn != on) _switch.IsOn = on;
        }
        finally { _syncing = false; }
    }

    internal void Allow(bool allowed)
    {
        if (_switch.IsEnabled != allowed) _switch.IsEnabled = allowed;
    }

    internal void Show(AdminTvSourceRow row, bool first)
    {
        var line = first ? 0 : 1;
        if (BorderThickness.Top != line) BorderThickness = new(0, line, 0, 0);
        Kit.SetText(_name, row.Name);
        Kit.SetTip(_name, row.Name);
        // The switch says it is off; this is for reading down the list.
        if (_name.Tag as bool? != row.Enabled)
        {
            _name.Tag = row.Enabled;
            _name.Foreground = row.Enabled ? Kit.Ink : Kit.Muted;
        }
        Kit.Show(_badge, row.Badge != null);
        Kit.SetText(_badgeText, row.Badge ?? "");
        Kit.Show(_address, row.Address != null);
        Kit.SetText(_address, row.Address + row.AddressHidden);
        Kit.SetText(_facts, row.Facts);
        _state.Set(row.State);
        if (_link != null)
        {
            AutomationProperties.SetName(_link, string.Join(", ", new[] { row.Name, row.Badge }.Where(part => !string.IsNullOrEmpty(part))));
            AutomationProperties.SetHelpText(_link, string.Join(' ', row.State.Select(state => state.Text).Prepend(row.Facts)));
        }
        AutomationProperties.SetName(_switch, row.SwitchLabel);
        _enabled = row.Enabled;
        Turn(row.Enabled);
    }
}
