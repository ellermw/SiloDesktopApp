using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Tv;
using SiloPlayer.Core.Services.LiveTv;
using SiloPlayer.Core.Services.Tv;
using TvServerClock = SiloPlayer.Core.Services.Tv.TvServerClock;

namespace SiloPlayer.Controls.Live;

/// <summary>What every row of the player's channel list is drawn with; one for the list, so a row reads no setting and no service.</summary>
internal sealed class ChannelListLook
{
    internal required string CurrentId { get; init; }
    internal required string? ProfileId { get; init; }
    internal required TvServerClock Clock { get; init; }
    internal required LiveTimeText Times { get; set; }
    /// <summary>The server's time at the list's last tick.</summary>
    internal DateTimeOffset Now { get; set; }
    internal required bool ShowsInGuide { get; init; }
    /// <summary>The accent of the app, readable on the player's panels.</summary>
    internal required Brush Lamp { get; init; }
    /// <summary>The column every number of the rows fits in.</summary>
    internal double NumberWidth { get; set; }
    /// <summary>A narrow list: a smaller tile and less room between the parts.</summary>
    internal bool Compact { get; set; }
    /// <summary>Where the first row stands in the whole list, and how long that is.</summary>
    internal int Offset { get; set; }
    internal int Total { get; set; }
    /// <summary>Raised by one when the words or what a channel was found to do changed.</summary>
    internal int Version { get; set; }
}

/// <summary>
/// One channel of the player's list (WebUI <c>ChannelTrayRow.tsx</c>): its number, logo and name, what it shows now and how long
/// is left. It is reused for others as the list moves, and touches only what differs from what it shows.
/// </summary>
internal sealed class ChannelListRowView : HudButton
{
    private readonly ChannelListLook _look;
    private readonly TextBlock _number = HudColors.Text(18, FontWeights.SemiBold, 20).Tabular();
    private readonly ChannelTile _tile = new(44, 12, 11) { OnPlayer = true, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _name = HudColors.Text(12, FontWeights.SemiBold, 16, ash: true).Foreign();
    private readonly TextBlock _title = HudColors.Text(14, FontWeights.SemiBold, 20).Foreign();
    private readonly TextBlock _nothing = HudColors.Text(14, lineHeight: 20, ash: true);
    private readonly TextBlock _laterTime = HudColors.Text(14, FontWeights.SemiBold, 20, ash: true).Tabular();
    private readonly Canvas _plays, _star, _calendar;
    private readonly Border _unplayable, _bar;
    private readonly LiveTimeLeft _left;
    private readonly LiveMarkBadge _mark = new(overPicture: true);
    private readonly LiveProgressBar _progress;
    private readonly Grid _columns;
    private ChannelListRow? _said;
    private int _version = -1;
    private double _numberWidth = -1;
    private bool? _compact;

    internal ChannelListRowView(ChannelListLook look)
    {
        _look = look;
        (_number.TextAlignment, _number.FlowDirection, _number.VerticalAlignment) = (TextAlignment.Right, FlowDirection.LeftToRight, VerticalAlignment.Center);
        _plays = LiveIcon.Create("audio-lines", 14, look.Lamp);
        _star = LiveIcon.Create("star", 14, LiveUi.Resource("WarningLabelBrush"), filled: true);
        _calendar = LiveIcon.Create("calendar-clock", 16, HudColors.Paper);
        _unplayable = new Border
        {
            BorderBrush = LiveUi.Solid(0xFFFFFF, 77), BorderThickness = new(1), CornerRadius = new(10), Padding = new(6, 1, 6, 1), Child = HudColors.Text(10, FontWeights.SemiBold, ash: true),
        };
        _left = new LiveTimeLeft(look.Clock, 12);
        (_left.Text.Foreground, _left.Text.FontWeight) = (HudColors.Ash, FontWeights.Normal);
        // The mark stands where the time left would: nobody can watch it.
        var end = new Grid { Children = { _unplayable, _left.Text } };
        _progress = new LiveProgressBar(LiveUi.Solid(0xFFFFFF, 38), 1, look.Lamp) { Height = 2, Margin = new(0, 2, 0, 0) };
        var says = new Grid { Children = { _title, _nothing } };
        var words = new StackPanel
        {
            Spacing = 2, VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new HudLine(_name, 6, end) { Children = { _plays, _name, _star, end } },
                new HudLine(says, 6) { Children = { _calendar, says, _laterTime, _mark } },
                _progress,
            },
        };
        _columns = LiveUi.Columns(12, new(0), LiveUi.Auto, LiveUi.Star);
        _columns.Children.Add(_number);
        _columns.Children.Add(_tile.At(column: 1));
        _columns.Children.Add(words.At(column: 2));
        // The playing channel: a mark in the lamp at the row's own edge, over the ring's room.
        _bar = new Border { Width = 4, CornerRadius = new(2), Background = look.Lamp, Margin = new(-2, 10, 0, 10), HorizontalAlignment = HorizontalAlignment.Left };
        Content = new Grid { Children = { _bar, _columns } };
        CornerRadius = new(16);
        HorizontalAlignment = HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalContentAlignment = VerticalAlignment.Stretch;
        // The panel says when Tab stops here.
        TabStop = false;
    }

    internal TvOnNowItem? Item { get; private set; }

    internal void Show(TvOnNowItem item, int place)
    {
        var known = ReferenceEquals(item, Item) && _version == _look.Version;
        (Item, _version) = (item, _look.Version);
        Fit();
        AutomationProperties.SetPositionInSet(this, _look.Offset + place + 1);
        AutomationProperties.SetSizeOfSet(this, _look.Total);
        if (!known)
        {
            _tile.Show(item.Channel);
            // Everything is said again: another channel can have the same words, and a language has others.
            _said = null;
        }
        Tick();
    }

    /// <summary>The time moved on: a program that has ended gives way to the next, between two reads.</summary>
    internal void Tick()
    {
        if (Item is not { } item) return;
        var channel = item.Channel;
        var unplayable = LiveChannelFindings.IsUnplayable(_look.ProfileId, channel.Id, !string.IsNullOrEmpty(channel.Unplayable));
        var said = ChannelListRow.Of(item, _look.Now, _look.Times, channel.Id == _look.CurrentId, unplayable, _look.ShowsInGuide);
        var before = _said;
        _said = said;
        _progress.Show(said.Progress, ChannelColors.Of(channel.Color));
        if (said.EndsAt is { } ends) _left.Show(ends);
        else _left.Stop();
        if (before == null || before with { Progress = said.Progress, Left = said.Left } != said) Draw(said);
        else if (before.Left == said.Left) return;
        this.Named(said.Label ?? string.Join(LiveProgramText.Separator, new[]
        {
            LiveProgramText.ChannelName(channel), said.Program ?? said.LaterTitle ?? said.Nothing, said.LaterTime,
            said.Unplayable ? LiveStrings.Get("web.tv.live.unplayable", "Can\u2019t be played") : said.Left,
        }.Where(static part => part.Length > 0)));
    }

    private void Draw(ChannelListRow said)
    {
        Colors(said.Current ? HudColors.Hover : LiveUi.Clear, HudColors.Hover, HudColors.Paper);
        _bar.Show(said.Current);
        _plays.Show(said.Current);
        _number.Set(said.Number);
        _number.Foreground = said.Current ? HudColors.Paper : HudColors.Ash;
        _tile.Opacity = said.Unplayable ? .5 : 1;
        _name.Set(said.Name);
        _star.Show(said.Favorite);
        _unplayable.Show(said.Unplayable);
        if (said.Unplayable) ((TextBlock)_unplayable.Child).Set(LiveStrings.Get("web.tv.live.unplayable", "Can\u2019t be played"));
        _left.Text.Show(said.EndsAt != null);

        var title = said.Program ?? said.LaterTitle;
        _title.Show(title != null);
        _title.Set(title ?? "");
        _title.Foreground = said.Unplayable && said.LaterTitle == null ? HudColors.Ash : HudColors.Paper;
        _nothing.Show(title == null);
        _nothing.Set(said.Nothing);
        _calendar.Show(said.LaterTitle != null);
        _laterTime.Show(said.LaterTitle != null);
        _laterTime.Set(said.LaterTime);
        _mark.Show(said.Mark, force: true);
        // Its room is kept where nothing runs, so the lines of every row stand at the same height.
        _progress.Opacity = said.Program != null ? 1 : 0;

        AutomationProperties.SetItemStatus(this, said.Current ? AppStrings.Get("web.player.quality.selected", fallback: "Selected") : "");
    }

    private void Fit()
    {
        if (_numberWidth != _look.NumberWidth) _columns.ColumnDefinitions[0].Width = new(_numberWidth = _look.NumberWidth);
        if (_compact == _look.Compact) return;
        _compact = _look.Compact;
        _tile.Resize(_look.Compact ? 32 : 44, 12);
        _columns.ColumnSpacing = _look.Compact ? 8 : 12;
        // The ring takes two of them.
        _columns.Margin = _look.Compact ? new(6, 0, 6, 0) : new(10, 0, 10, 0);
    }

    /// <summary>Out of the list for now: it counts nothing down.</summary>
    internal void Rest() => _left.Stop();
}
