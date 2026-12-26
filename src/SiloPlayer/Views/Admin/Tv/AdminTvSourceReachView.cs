using SiloPlayer.Controls;
using SiloPlayer.Core.Services.Admin;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourcesText;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>Someone who may watch, and by which permissions.</summary>
internal sealed partial class AdminTvReachLine : Grid
{
    private readonly TextBlock _subject = Kit.Text("", medium: true);
    private readonly TextBlock _extent = Kit.Text("", 12, muted: true, wrap: false);
    private readonly TextBlock _via = Kit.Text("", 12, muted: true);

    internal AdminTvReachLine(bool first)
    {
        Padding = new(12, 8, 12, 8);
        RowSpacing = 2;
        ColumnSpacing = 8;
        BorderThickness = new(0, first ? 0 : 1, 0, 0);
        BorderBrush = Kit.Line;
        ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        RowDefinitions.Add(new() { Height = GridLength.Auto });
        RowDefinitions.Add(new() { Height = GridLength.Auto });
        _subject.TextReadingOrder = _via.TextReadingOrder = TextReadingOrder.DetectFromContent;
        Children.Add(_subject);
        SetColumn(_extent, 1);
        Children.Add(_extent);
        SetRow(_via, 1);
        SetColumnSpan(_via, 2);
        Children.Add(_via);
    }

    internal void Show(AdminTvReachRow row)
    {
        Kit.SetText(_subject, row.Subject);
        Kit.SetText(_extent, row.Extent ?? "");
        Kit.SetText(_via, row.Via);
    }
}

/// <summary>Who may watch a source, in a section that opens (WebUI <c>TvWhoCanWatch.tsx</c>). Read only.</summary>
internal sealed class AdminTvSourceReachView
{
    private readonly AdminTvSourcesHost _host;
    private readonly Func<AdminTvSourceReach?> _reach;
    private readonly Border _loading = AdminTvSourcesUi.Skeleton(48);
    private readonly LogsWrapPanel _failed;
    private readonly StackPanel _read = new() { Spacing = 12 };
    private readonly Border _everyone;
    private readonly TextBlock _everyoneText = Kit.Text("", muted: true);
    private readonly TextBlock _none = Kit.Text("", muted: true), _channels = Kit.Text("", 12, muted: true);
    private readonly TextBlock _moreFailed = AdminTvSourcesUi.Problem("TvSourceReachMoreError");
    private readonly StackPanel _rows = new();
    private readonly Border _list;
    private readonly AdminTvSourcesPlaces<AdminTvReachRow, AdminTvReachLine> _lines;
    private readonly Button _more;

    /// <summary>What it says of most sources, as long as the server has not been asked.</summary>
    internal static string UsualFacts => Text.T("access.reach.summary.everyone") + Text.Separator + Text.Counted("access.reach.channels", 100);

    internal AdminTvSourcesSection Section { get; }

    internal AdminTvSourceReachView(AdminTvSourcesHost host, Func<AdminTvSourceReach?> reach)
    {
        (_host, _reach) = (host, reach);
        _failed = AdminTvSourcesUi.Failure(Text.T("access.reach.loadFailed"), "TvSourceReachRetry", () => _reach()?.ReadAgainAsync() ?? Task.CompletedTask, Text.T("common.tryAgain"));
        _everyone = new Border { Child = _everyoneText, Padding = new(12, 8, 12, 8), CornerRadius = new(Kit.RadiusLg), Background = Ui.Tint("MutedBrush", .4, Ui.Surface) };
        _lines = new(_rows, at => new AdminTvReachLine(at == 0), (line, row) => line.Show(row));
        _list = new Border { Child = _rows, CornerRadius = new(Kit.RadiusLg), BorderThickness = new(1), BorderBrush = Kit.Line };
        _more = Kit.Action(Text.T("access.reach.more"), "TvSourceReachMore", height: 36);
        _more.HorizontalAlignment = HorizontalAlignment.Left;
        _more.AllowFocusWhenDisabled = true;
        _more.Click += (_, _) => _ = _reach()?.ReadMoreAsync() ?? Task.CompletedTask;
        foreach (var part in new FrameworkElement[] { _everyone, Kit.Text(Text.T("access.reach.limits"), muted: true), _none, _list, _channels, _moreFailed, _more }) _read.Children.Add(part);
        var body = new StackPanel { Spacing = 12, Margin = new(4, 16, 4, 0), Children = { _loading, _failed, _read } };
        Section = new(Text.T("access.reach.title"), "TvSourceReach", body);
    }

    internal void Draw()
    {
        if (_reach() is not { } reach) return;
        Section.SetFacts(reach.Summary, UsualFacts);
        Kit.Show(_loading, reach.IsLoading);
        Kit.Show(_failed, reach.Failed);
        Kit.Show(_read, !reach.IsLoading && !reach.Failed);
        if (reach.IsLoading || reach.Failed) return;
        Kit.Show(_everyone, reach.EveryoneNotice != null);
        if (reach.EveryoneNotice is { } notice) AdminTvSourcesUi.SetRich(_everyoneText, notice, _host.Opener(AdminTvSourcesLinks.Settings));
        Kit.Show(_none, reach.EmptyText != null);
        Kit.SetText(_none, reach.EmptyText ?? "");
        var rows = reach.Rows;
        Kit.Show(_list, rows.Count > 0);
        _lines.Set(rows);
        Kit.Show(_channels, reach.ChannelsText != null);
        Kit.SetText(_channels, reach.ChannelsText ?? "");
        AdminTvSourcesUi.Say(_moreFailed, reach.MoreFailed ? Text.T("access.reach.moreFailed") : null);
        Kit.Show(_more, reach.HasMore || reach.MoreFailed);
        Kit.Relabel(_more, reach.MoreLabel);
        _more.IsEnabled = !reach.IsLoadingMore;
    }
}
