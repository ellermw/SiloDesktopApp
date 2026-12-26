using Microsoft.UI.Xaml.Automation;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourcesText;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>The page of one guide source (WebUI <c>AdminTvGuideSourceDetail.tsx</c>): its details are open, and the channels it names are under them.</summary>
internal sealed class AdminTvGuideSourceDetailView : AdminTvSourcesRecordView<AdminTvGuideSourceRecord, AdminTvGuideSourceDraft>
{
    private readonly AdminTvGuideSourceEditor _editor;
    private readonly AdminTvGuideSourceChannelsView _channels;

    internal AdminTvGuideSourceDetailView(AdminTvSourcesHost host, AdminTvGuideSourceEditor editor, string id)
        : base(host, editor, id, Text.T("live.kind.guide"), Text.T("live.guide.onHelp"), Text.T("live.guide.refreshEveryHelp"),
        [AdminTvSourcesUi.Skeleton(355, radius: Kit.Radius2Xl), AdminTvSourcesUi.Skeleton(240, radius: Kit.Radius2Xl)])
    {
        _editor = editor;
        Add(Details.Root);
        _channels = new(() => _editor.Channels);
        Add(_channels.Card.Root);
    }

    protected override string ListHref => AdminTvSourcesLinks.Guides;
    protected override string RefreshLabel => _editor.RefreshLabel;
    protected override string DraftName => _editor.Draft?.Name ?? "";
    protected override long DraftRefreshEvery => _editor.Draft?.RefreshSeconds ?? 0;
    /// <summary>At once: no stream ends with a guide.</summary>
    protected override void AskEnable(bool enable) => _ = _editor.SetEnabledAsync(enable);
    protected override void SetName(string name) => _editor.SetName(name);
    protected override void SetRefreshEvery(long seconds) => _editor.SetRefreshEvery(seconds);
    protected override Task SaveAsync() => _editor.SaveAsync();
    protected override void DrawMore() => _channels.Draw();
    protected override void CoverMore() => _channels.Cover();

    internal override void Fit(double window)
    {
        base.Fit(window);
        // On a phone the help of the address takes a second line, and the card has less padding.
        Covers[0].Height = window >= 640 ? 355 : 363;
        _channels.Fit(window);
    }
}

/// <summary>The channels a guide names, found by the server and added to at the end (WebUI <c>GuideChannelsPanel</c>). Only those near the window are made.</summary>
internal sealed class AdminTvGuideSourceChannelsView
{
    /// <summary>From this window width two channels stand on a line.</summary>
    private const double TwoColumnsFrom = 768;

    private sealed record Line(AdminTvGuideChannelRow First, AdminTvGuideChannelRow? Second, bool IsFirst);

    private readonly Func<AdminTvGuideSourceChannels?> _channels;
    private readonly TextBlock _empty = Kit.Text(Text.T("live.guide.noChannels"), muted: true);
    private readonly AdminTvSourcesField _searchField;
    private readonly AdminTvSourcesInput _search;
    private readonly LogsWrapPanel _failed;
    private readonly StackPanel _loading = new() { Spacing = 25, Padding = new(0, 12, 0, 12) };
    private readonly TextBlock _none = Kit.Polite(Kit.Text(Text.T("live.mapping.noneFound"), muted: true));
    private readonly AdminTvSourcesRepeater _rows;
    private readonly Button _more;
    private IReadOnlyList<Line> _lines = [];
    private bool _two = true;

    internal AdminTvSourcesCard Card { get; }

    internal AdminTvGuideSourceChannelsView(Func<AdminTvGuideSourceChannels?> channels)
    {
        _channels = channels;
        Card = new(Text.T("live.guide.channelsTitle"), "TvGuideChannels", Text.T("live.guide.channelsHelp"));
        Card.Body.Spacing = 12;
        Kit.Named(_empty, "TvGuideChannelsEmpty");
        _search = new(Text.T("live.mapping.search"), "TvGuideChannelsSearch");
        _search.Typed += text => _channels()?.SetTyped(text);
        _searchField = new(Text.T("live.mapping.search"), AdminTvSourcesUi.UpTo(448, _search.Box), "TvGuideChannelsSearch", input: _search);
        _failed = AdminTvSourcesUi.Failure(Text.T("live.mapping.searchFailed"), "TvGuideChannelsRetry", () => _channels()?.RetryAsync() ?? Task.CompletedTask);
        for (var at = 0; at < 4; at++) _loading.Children.Add(AdminTvSourcesUi.Skeleton(20, 260, 6));
        _rows = new(at => Row(_lines[at]));
        Kit.Named(_rows.View, "TvGuideChannelsRows", Text.T("live.guide.channelsTitle"));
        _more = Kit.Action(Text.T("live.mapping.more"), "TvGuideChannelsMore");
        _more.HorizontalAlignment = HorizontalAlignment.Left;
        _more.AllowFocusWhenDisabled = true;
        _more.Click += (_, _) => _ = _channels()?.ReadMoreAsync() ?? Task.CompletedTask;
        foreach (var part in new FrameworkElement[] { _empty, _searchField.Root, _failed, Kit.Decorative(_loading), _none, _rows.View, _more }) Card.Body.Children.Add(part);
    }

    private Grid Row(Line line)
    {
        var row = new Grid { ColumnSpacing = 32 };
        for (var at = 0; at < (_two ? 2 : 1); at++) row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        Add(line.First, 0);
        if (line.Second != null) Add(line.Second, 1);
        return row;

        void Add(AdminTvGuideChannelRow channel, int column)
        {
            var names = Kit.Text(channel.Names, wrap: false);
            names.TextReadingOrder = TextReadingOrder.DetectFromContent;
            Kit.SetTip(names, channel.Names);
            var key = Kit.Text(channel.Key, 12, muted: true, wrap: false);
            LogsNativeUi.Address(key);
            var cell = new Border
            {
                Child = new StackPanel { Children = { names, key } }, Padding = new(0, 8, 0, 8), BorderThickness = new(0, line.IsFirst ? 0 : 1, 0, 0), BorderBrush = AdminTvSourcesUi.Rule,
            };
            AutomationProperties.SetName(cell, channel.Names);
            Grid.SetColumn(cell, column);
            row.Children.Add(cell);
        }
    }

    internal void Fit(double window)
    {
        Card.Fit(window);
        if (window >= TwoColumnsFrom == _two) return;
        _two = !_two;
        _lines = [];
        _rows.Set([]);
        ShowRows(_channels()?.Rows ?? []);
    }

    internal void Cover()
    {
        _lines = [];
        _rows.Set([]);
        foreach (var part in new FrameworkElement[] { _empty, _failed, _none, _more }) Kit.Show(part, false);
        Kit.Show(_loading, true);
    }

    private void ShowRows(IReadOnlyList<AdminTvGuideChannelRow> rows)
    {
        var step = _two ? 2 : 1;
        var lines = new List<Line>((rows.Count + step - 1) / step);
        for (var at = 0; at < rows.Count; at += step) lines.Add(new(rows[at], step == 2 && at + 1 < rows.Count ? rows[at + 1] : null, at == 0));
        if (lines.SequenceEqual(_lines)) return;
        _lines = lines;
        _rows.Set(lines);
    }

    internal void Draw()
    {
        if (_channels() is not { } channels) return;
        Kit.Show(_empty, channels.IsEmpty);
        Kit.Show(_searchField.Root, !channels.IsEmpty);
        _search.Show(channels.Typed);
        Kit.Show(_failed, channels.Failed);
        Kit.Show(_loading, channels.IsLoading);
        Kit.Show(_none, channels.HasNoMatches);
        var rows = channels.IsEmpty ? [] : channels.Rows;
        Kit.Show(_rows.View, rows.Count > 0);
        ShowRows(rows);
        Kit.Show(_more, channels.HasMore);
        _more.IsEnabled = !channels.IsLoadingMore;
    }
}
