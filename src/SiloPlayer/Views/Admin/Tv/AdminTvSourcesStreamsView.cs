using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Documents;
using SiloPlayer.Core.Services.Admin;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourcesText;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>What is being watched now, a row a stream, with what stops it (WebUI <c>StreamsPanel.tsx</c>).</summary>
internal sealed class AdminTvSourcesStreamsView
{
    private readonly Func<AdminTvSourcesStreamsPanel?> _panel;
    private readonly LogsWrapPanel _failed;
    private readonly TextBlock _none = Kit.Polite(Kit.Text("", muted: true));
    private readonly StackPanel _rows = new();
    private readonly AdminTvSourcesViews<AdminTvSourcesStreamRow, AdminTvSourcesStreamView> _views;
    private readonly TextBlock _stopFailed = AdminTvSourcesUi.Problem("TvStreamsStopError");
    private readonly StackPanel _restingPart = new() { Spacing = 6 };
    private readonly StackPanel _resting = new() { Spacing = 4 };
    private readonly AdminTvSourcesPlaces<string, TextBlock> _restingLines;
    private readonly TextBlock _scratch = Kit.Text("", 12, muted: true);

    internal AdminTvSourcesCard Card { get; }

    internal AdminTvSourcesStreamsView(AdminTvSourcesHost host, Func<AdminTvSourcesStreamsPanel?> panel)
    {
        _panel = panel;
        // The line under the title is there before the streams are counted.
        Card = new(Text.T("live.streams.title"), "TvStreams", " ");
        Card.Body.Spacing = 12;
        _failed = AdminTvSourcesUi.Failure(Text.T("live.streams.loadFailed"), "TvStreamsRetry", () => _panel()?.RetryAsync() ?? Task.CompletedTask);
        Kit.Named(_none, "TvStreamsNone");
        _views = new(_rows, row => row.Id, row => new AdminTvSourcesStreamView(host, row.Id, id => _ = _panel()?.StopAsync(id) ?? Task.CompletedTask), (view, row, first) => view.Show(row, first));
        _restingLines = new(_resting, _ => Kit.Text("", muted: true), Kit.SetText);
        var heading = Kit.Text(Text.T("live.streams.resting.heading"));
        heading.FontWeight = FontWeights.SemiBold;
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level3);
        _restingPart.Children.Add(heading);
        _restingPart.Children.Add(_resting);
        foreach (var part in new FrameworkElement[] { _failed, _none, _rows, _stopFailed, _restingPart, _scratch }) Card.Body.Children.Add(part);
    }

    internal void Fit(double window) => Card.Fit(window);

    internal void Cover()
    {
        Card.Describe(" ");
        foreach (var part in new FrameworkElement[] { _failed, _rows, _stopFailed, _restingPart, _scratch }) Kit.Show(part, false);
        _views.Set([]);
        Kit.SetText(_none, Text.T("common.loading"));
        Kit.Show(_none, true);
    }

    /// <summary>Draws it once it can be drawn whole. False while its names are being read.</summary>
    internal bool Draw()
    {
        if (_panel() is not { IsReady: true } panel)
        {
            Cover();
            return false;
        }
        Card.Describe(panel.Summary ?? " ");
        Kit.Show(_failed, panel.Failed);
        Kit.Show(_none, panel.IsEmpty);
        Kit.SetText(_none, Text.T("live.streams.none"));
        var rows = panel.Rows;
        Kit.Show(_rows, rows.Count > 0);
        _views.Set(rows);
        AdminTvSourcesUi.Say(_stopFailed, panel.StopFailed ? Text.T("live.streams.stopFailed") : null);
        var resting = panel.Resting;
        Kit.Show(_restingPart, resting.Count > 0);
        _restingLines.Set(resting);
        var scratch = panel.Scratch;
        Kit.Show(_scratch, scratch != null);
        Kit.SetText(_scratch, scratch ?? "");
        return true;
    }
}

/// <summary>One stream: the channel and its state, where it comes from, who watches it, and how they hold it.</summary>
internal sealed partial class AdminTvSourcesStreamView : Grid
{
    private readonly AdminTvSourcesHost _host;
    private readonly TextBlock _name = AdminTvSourcesUi.Name();
    private readonly TextBlock _playingText = Kit.Text(""), _stateText = Kit.Text("");
    private readonly Border _playing, _state, _wouldStop, _transcoding;
    private readonly Button _stop;
    private readonly TextBlock _origin = Kit.Text("", 12, muted: true);
    private readonly TextBlock _watching = Kit.Text("");
    private readonly TextBlock _standing = Kit.Text("", 12, muted: true);
    private string? _originKey;

    internal AdminTvSourcesStreamView(AdminTvSourcesHost host, string id, Action<string> stop)
    {
        _host = host;
        BorderBrush = AdminTvSourcesUi.Rule;
        Kit.Named(this, "TvStream_" + id);
        _playing = Kit.Badge(_playingText, "secondary");
        _state = Kit.Badge(_stateText);
        _wouldStop = Kit.Badge(Kit.Text(Text.T("tieBreak.wouldStop")));
        _transcoding = Kit.Badge(Kit.Text(Text.T("live.streams.transcoding")));
        var words = new LogsWrapPanel { Spacing = 12, RowSpacing = 4, CenterItemsVertically = true, VerticalAlignment = VerticalAlignment.Center };
        foreach (var part in new FrameworkElement[] { _name, _playing, _state, _wouldStop, _transcoding }) words.Children.Add(part);
        _stop = Kit.Action(Text.T("live.streams.stop"), "TvStreamStop_" + id);
        _stop.VerticalAlignment = VerticalAlignment.Top;
        _stop.AllowFocusWhenDisabled = true;
        _stop.Click += (_, _) => stop(id);
        var head = new Grid { ColumnSpacing = 12 };
        head.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        head.Children.Add(words);
        SetColumn(_stop, 1);
        head.Children.Add(_stop);
        _watching.TextReadingOrder = TextReadingOrder.DetectFromContent;
        Children.Add(new StackPanel { Spacing = 6, Children = { head, _origin, _watching, _standing } });
    }

    internal void Show(AdminTvSourcesStreamRow row, bool first)
    {
        // The first has the card's own padding above it, the last what is under the list.
        BorderThickness = new(0, first ? 0 : 1, 0, 0);
        Padding = new(0, first ? 0 : 12, 0, 12);
        Kit.SetText(_name, row.Channel);
        Kit.SetTip(_name, row.Channel);
        Kit.Show(_playing, row.IsPlaying);
        Kit.Show(_state, !row.IsPlaying);
        Kit.SetText(_playingText, row.State);
        Kit.SetText(_stateText, row.State);
        Kit.Show(_wouldStop, row.WouldStop);
        Kit.Show(_transcoding, row.Transcoding);
        AutomationProperties.SetName(_stop, row.StopLabel);
        _stop.IsEnabled = row.CanStop;
        var key = row.Source + "\n" + row.Format;
        if (key != _originKey)
        {
            _originKey = key;
            _origin.Inlines.Clear();
            if (!string.IsNullOrEmpty(row.Source))
                _origin.Inlines.Add(_host.Opener(row.SourceHref) is { } open ? AdminTvSourcesUi.Link(row.Source, open, Kit.Muted) : new Run { Text = row.Source });
            if (row.Format.Length > 0) _origin.Inlines.Add(new Run { Text = _origin.Inlines.Count > 0 ? Text.Separator + row.Format : row.Format });
        }
        Kit.Show(_origin, _origin.Inlines.Count > 0);
        Kit.SetText(_watching, row.Watching);
        Kit.Show(_standing, row.Standing != null);
        Kit.SetText(_standing, row.Standing ?? "");
    }
}
