using System.Collections.ObjectModel;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Markup;
using SiloPlayer.Core.Services.Admin;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourcesText;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// Rows that are only made while they are near the window, in a scroller of the page. The items are what tells one row from another; a row that stays
/// is not made again.
/// </summary>
internal sealed class AdminTvSourcesRepeater
{
    private static readonly Lazy<DataTemplate> Slot = new(() => (DataTemplate)XamlReader.Load(
        """
        <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
            <ContentControl IsTabStop="False" HorizontalContentAlignment="Stretch" />
        </DataTemplate>
        """));

    private readonly ObservableCollection<object> _items = [];

    internal ItemsRepeater View { get; }

    internal AdminTvSourcesRepeater(Func<int, FrameworkElement> make)
    {
        View = new ItemsRepeater { Layout = new StackLayout(), VerticalCacheLength = 1, ItemTemplate = Slot.Value, ItemsSource = _items };
        View.ElementPrepared += (_, args) => ((ContentControl)args.Element).Content = make(args.Index);
        View.ElementClearing += (_, args) => ((ContentControl)args.Element).Content = null;
    }

    /// <summary>Takes over a newer list: what is alike stays, what follows it is added to the end.</summary>
    internal void Set(IReadOnlyList<object> items)
    {
        for (var at = 0; at < Math.Min(items.Count, _items.Count); at++) if (!items[at].Equals(_items[at])) _items[at] = items[at];
        while (_items.Count > items.Count) _items.RemoveAt(_items.Count - 1);
        for (var at = _items.Count; at < items.Count; at++) _items.Add(items[at]);
    }

    /// <summary>The rows that are made now, with their places.</summary>
    internal IEnumerable<(int At, T View)> Made<T>() where T : class
    {
        for (var at = 0; at < _items.Count; at++)
            if (View.TryGetElement(at) is ContentControl { Content: T view }) yield return (at, view);
    }
}

/// <summary>How live channels have played lately, and how far behind live each starts (WebUI <c>PerformancePanel.tsx</c>).</summary>
internal sealed class AdminTvSourcesPlaybackView
{
    private readonly AdminTvSourcesHost _host;
    private readonly Func<AdminTvSourcesPlaybackPanel?> _panel;
    private readonly StackPanel _failed = new() { Spacing = 8, Margin = new(20), HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Border _loading = AdminTvSourcesUi.Skeleton(128);
    private readonly TextBlock _none = Kit.Text(Text.T("live.performance.empty"), muted: true);
    private readonly StackPanel _table = new();
    private readonly ScrollViewer _across;
    private readonly AdminTvSourcesRepeater _rows;
    private readonly TextBlock _help = Kit.Text("", 13, muted: true);
    private IReadOnlyList<AdminTvSourcesPlayedRow> _played = [];

    internal AdminTvSourcesCard Card { get; }

    internal AdminTvSourcesPlaybackView(AdminTvSourcesHost host, Func<AdminTvSourcesPlaybackPanel?> panel)
    {
        (_host, _panel) = (host, panel);
        Card = new(Text.T("live.performance.title"), "TvPlayback", Text.T("live.performance.intro"), padded: false);
        var again = Kit.Action(Text.T("common.tryAgain"), "TvPlaybackRetry");
        again.Click += (_, _) => _ = _panel()?.ReadAsync() ?? Task.CompletedTask;
        _failed.Children.Add(Kit.Polite(Kit.Text(Text.T("live.performance.loadFailed"))));
        _failed.Children.Add(again);
        _loading.Margin = _none.Margin = new(20);
        Kit.Named(_none, "TvPlaybackNone");

        _rows = new(at => new AdminTvSourcesPlayedView(_host, _played[at], at == 0, (channel, seconds) => _ = _panel()?.SetDelayAsync(channel, seconds) ?? Task.CompletedTask));
        Kit.Named(_rows.View, "TvPlaybackRows", Text.T("live.performance.title"));
        var head = AdminTvSourcesPlayedView.Columns(40);
        string[] titles = ["live.performance.channel", "live.performance.stalls", "live.performance.gap", "live.performance.delay"];
        for (var at = 0; at < titles.Length; at++)
        {
            var title = Kit.Text(Text.T(titles[at]), medium: true, wrap: false);
            Grid.SetColumn(title, at);
            head.Children.Add(title);
        }
        _table.Children.Add(new Border { Child = head, BorderThickness = new(0, 0, 0, 1), BorderBrush = Kit.Line });
        _table.Children.Add(_rows.View);
        _across = new ScrollViewer
        {
            Content = _table, HorizontalScrollMode = ScrollMode.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, IsTabStop = false,
        };
        // A table narrower than its columns goes sideways; a wide one fills the card.
        _across.SizeChanged += (_, args) => _table.Width = Math.Max(AdminTvSourcesPlayedView.LeastWidth, args.NewSize.Width);
        _help.LineHeight = 21;
        _help.MaxWidth = 672;
        _help.HorizontalAlignment = HorizontalAlignment.Left;
        _help.Margin = new(20, 12, 20, 16);
        foreach (var part in new FrameworkElement[] { _failed, _loading, _none, _across, _help }) Card.Body.Children.Add(part);
    }

    internal void Fit(double window) => Card.Fit(window);

    internal void Cover()
    {
        _played = [];
        _rows.Set([]);
        Kit.Show(_loading, true);
        foreach (var part in new FrameworkElement[] { _failed, _none, _across, _help }) Kit.Show(part, false);
    }

    /// <summary>False while it was not read yet.</summary>
    internal bool Draw()
    {
        if (_panel() is not { } panel)
        {
            Cover();
            return false;
        }
        var rows = panel.Rows;
        Kit.Show(_failed, panel.Failed);
        Kit.Show(_loading, rows == null && !panel.Failed);
        Kit.Show(_none, rows is { Count: 0 });
        Kit.Show(_across, rows is { Count: > 0 });
        Kit.Show(_help, rows is { Count: > 0 });
        Kit.SetText(_help, panel.Help);
        _played = rows ?? [];
        _rows.Set([.. _played.Select(row => (object)row.ChannelId)]);
        foreach (var (at, view) in _rows.Made<AdminTvSourcesPlayedView>()) view.Show(_played[at]);
        return rows != null || panel.Failed;
    }
}

/// <summary>One channel of the table.</summary>
internal sealed partial class AdminTvSourcesPlayedView : Grid
{
    internal const double LeastWidth = 920;
    private const string Automatic = "automatic";

    private readonly TextBlock _channel = Kit.Text("", medium: true, wrap: false);
    private readonly TextBlock _source = Kit.Text("", 12, muted: true, wrap: false);
    private readonly TextBlock _stalls = Number(), _gap = Number();
    private readonly AdminTvSelect _delay;
    private readonly Button? _link;
    private string _id;

    internal AdminTvSourcesPlayedView(AdminTvSourcesHost host, AdminTvSourcesPlayedRow row, bool first, Action<string, long?> choose)
    {
        _id = row.ChannelId;
        BorderBrush = Kit.Line;
        BorderThickness = new(0, first ? 0 : 1, 0, 0);
        var columns = Columns(52);
        _channel.TextReadingOrder = _source.TextReadingOrder = TextReadingOrder.DetectFromContent;
        FrameworkElement name = _channel;
        if (host.Opener(row.ChannelHref) is { } open) name = _link = Kit.Bare(_channel, "TvPlaybackOpen_" + _id, row.Channel, open);
        columns.Children.Add(new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { name, _source } });
        SetColumn(_stalls, 1);
        columns.Children.Add(_stalls);
        SetColumn(_gap, 2);
        columns.Children.Add(_gap);
        _delay = new("TvPlaybackDelay_" + _id, row.DelayLabel, 208);
        _delay.Box.HorizontalAlignment = HorizontalAlignment.Left;
        _delay.Box.VerticalAlignment = VerticalAlignment.Center;
        _delay.Chosen += value => choose(_id, value == Automatic ? null : long.Parse(value, System.Globalization.CultureInfo.InvariantCulture));
        SetColumn(_delay.Box, 3);
        columns.Children.Add(_delay.Box);
        Children.Add(columns);
        Show(row);
    }

    private static TextBlock Number()
    {
        var number = Kit.Text("", wrap: false);
        Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(number, FontNumeralAlignment.Tabular);
        return number;
    }

    /// <summary>The columns every row and the head share: rows are made one by one, so their widths do not come from what they say.</summary>
    internal static Grid Columns(double height)
    {
        var columns = new Grid { MinHeight = height, ColumnSpacing = 24, Padding = new(12, 0, 12, 0) };
        foreach (var width in (GridLength[])[new(1, GridUnitType.Star), new(288), new(160), new(208)]) columns.ColumnDefinitions.Add(new() { Width = width });
        return columns;
    }

    internal void Show(AdminTvSourcesPlayedRow row)
    {
        _id = row.ChannelId;
        Kit.SetText(_channel, row.Channel);
        Kit.SetTip(_channel, row.Channel);
        if (_link != null) AutomationProperties.SetName(_link, row.Channel);
        Kit.SetText(_source, row.Source);
        Kit.SetText(_stalls, row.Stalls);
        Kit.SetTip(_stalls, row.Stalls);
        Kit.SetText(_gap, row.Gap);
        _delay.Box.IsEnabled = !row.Saving;
        // What was chosen stays in the box while it is saved: the stored one would show again for a moment.
        if (!row.Saving) _delay.Set([.. row.Delays.Select(delay => (ValueOf(delay.Seconds), delay.Text))], ValueOf(row.Delay));
    }

    private static string ValueOf(long? seconds) => seconds == null ? Automatic : Text.Digits(seconds.Value);
}
