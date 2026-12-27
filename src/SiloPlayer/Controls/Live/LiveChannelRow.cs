using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using SiloPlayer.Core.Services.Tv;
using Windows.Foundation;

namespace SiloPlayer.Controls.Live;

/// <summary>
/// One channel as a line of a list (WebUI <c>OnNowRow</c>): the dense way through a long lineup. The channel, a small picture,
/// what is on and how long it has left, what follows where there is room, and the same three things a card can do.
/// </summary>
internal sealed class LiveChannelRow : LiveChannelCell
{
    private const double WideHeight = 71, NarrowHeight = 104, MatchRoom = 40;

    private Grid _row = null!, _columns = null!;
    private ChannelTile _tile = null!;
    private TextBlock _number = null!, _name = null!, _title = null!, _left = null!, _second = null!, _span = null!, _spanLeft = null!, _matchText = null!, _nextSaid = null!, _nextTitle = null!;
    private LiveMarkBadge _mark = null!;
    private ProgramArtworkView _art = null!;
    private Border _picture = null!, _unplayable = null!;
    private Grid _channel = null!, _facts = null!, _spanLine = null!;
    private StackPanel _words = null!, _times = null!, _nextUp = null!, _buttons = null!;
    private LiveProgressBar _wordsProgress = null!, _timesProgress = null!;
    private Button _star = null!, _details = null!, _watch = null!, _match = null!;
    private Canvas _starIcon = null!;
    private Canvas _playIcon = null!, _clockIcon = null!;
    private double _width;

    internal LiveChannelRow(LiveContext context) : base(context) { }

    internal static double HeightFor(double width, double textScale, bool searching)
        => Math.Round(((width < 640 ? NarrowHeight : WideHeight) + (searching ? MatchRoom : 0)) * textScale);

    protected override Size MeasureOverride(Size availableSize)
    {
        if (double.IsFinite(availableSize.Width) && availableSize.Width != _width)
        {
            _width = availableSize.Width;
            Fit();
        }
        return base.MeasureOverride(availableSize);
    }

    protected override FrameworkElement BuildSkeleton()
    {
        var block = LiveSkeleton.Block(double.NaN, 12);
        (block.Margin, block.VerticalAlignment) = (new(0, 4, 0, 4), VerticalAlignment.Stretch);
        var skeleton = new LiveSkeleton();
        skeleton.Children.Add(block);
        return skeleton;
    }

    protected override FrameworkElement BuildContent()
    {
        _tile = new ChannelTile(28, 6, 10) { VerticalAlignment = VerticalAlignment.Center };
        _number = LiveUi.Text(14, FontWeights.Bold).Tabular();
        // Five figures wide, set to the end, so the names after it start on one line down the list.
        (_number.MinWidth, _number.TextAlignment, _number.FlowDirection) = (44 * Context.TextScale, TextAlignment.Right, FlowDirection.LeftToRight);
        _name = LiveUi.Text(13, FontWeights.SemiBold).Foreign();
        _number.VerticalAlignment = _name.VerticalAlignment = VerticalAlignment.Center;
        _channel = LiveUi.Columns(8, LiveUi.Auto, LiveUi.Auto, LiveUi.Star);
        _channel.Children.Add(_tile);
        _channel.Children.Add(_number.At(column: 1));
        _channel.Children.Add(_name.At(column: 2));

        _art = new ProgramArtworkView();
        _picture = new Border { Width = 96, Height = 54, CornerRadius = new(8), Child = _art, VerticalAlignment = VerticalAlignment.Center };

        _title = LiveUi.Text(14, FontWeights.SemiBold, lineHeight: 20).Foreign();
        _mark = new LiveMarkBadge { Margin = new(6, 0, 0, 0) };
        _unplayable = new Border
        {
            BorderBrush = LiveUi.Resource("BorderBrush"), BorderThickness = new(1), CornerRadius = new(8), Padding = new(6, 1, 6, 1), Margin = new(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center, Child = LiveUi.Text(10, FontWeights.SemiBold, "SecondaryTextBrush"),
        };
        var titleLine = LiveUi.Columns(0, LiveUi.Auto, LiveUi.Auto, LiveUi.Auto);
        titleLine.HorizontalAlignment = HorizontalAlignment.Left;
        titleLine.Children.Add(_title);
        titleLine.Children.Add(_mark.At(column: 1));
        titleLine.Children.Add(_unplayable.At(column: 2));
        // An automatic column gives the title all the room it asks for: it is held to what the marks leave.
        titleLine.SizeChanged += (_, _) => FitTitle();
        _left = LiveUi.Text(12, FontWeights.SemiBold, lineHeight: 16).Tabular();
        _left.Margin = new(0, 0, 6, 0);
        _second = LiveUi.Text(12, brush: "SecondaryForegroundBrush", lineHeight: 16).Foreign();
        _facts = LiveUi.Columns(0, LiveUi.Auto, LiveUi.Star);
        _facts.Children.Add(_left);
        _facts.Children.Add(_second.At(column: 1));
        _wordsProgress = new LiveProgressBar(LiveUi.Solid(0xA4A4AE, 64)) { Margin = new(0, 6, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        (_match, _matchText) = MatchChip();
        (_match.Margin, _match.Padding, _matchText.MaxLines, _matchText.TextWrapping) = (new(0, 6, 0, 0), new(10, 6, 10, 6), 1, TextWrapping.NoWrap);
        _match.Show(false);
        _words = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { titleLine, _facts, _wordsProgress, _match } };
        _words.SizeChanged += (_, _) => FitTitle();

        _span = LiveUi.Text(12, brush: "SecondaryForegroundBrush", lineHeight: 16).Tabular();
        _spanLeft = LiveUi.Text(12, FontWeights.SemiBold, lineHeight: 16).Tabular();
        _spanLine = LiveUi.Columns(8, LiveUi.Star, LiveUi.Auto);
        _spanLine.Children.Add(_span);
        _spanLine.Children.Add(_spanLeft.At(column: 1));
        _timesProgress = new LiveProgressBar(LiveUi.Solid(0xA4A4AE, 64)) { Margin = new(0, 6, 0, 0) };
        _times = new StackPanel { Width = 176, VerticalAlignment = VerticalAlignment.Center, Children = { _spanLine, _timesProgress } };

        _nextSaid = LiveUi.Text(12, brush: "SecondaryForegroundBrush", lineHeight: 16).Tabular();
        _nextTitle = LiveUi.Text(12, FontWeights.SemiBold, lineHeight: 16).Foreign();
        _nextUp = new StackPanel { Width = 208, VerticalAlignment = VerticalAlignment.Center, Children = { _nextSaid, _nextTitle } };

        _star = Star(36, LiveUi.Clear, out _starIcon);
        _details = Round("GhostButtonStyle", LiveIcon.Create("info"));
        _details.Click += (_, _) => { if (Item is { } item) Context.Details(item); };
        _playIcon = LiveIcon.Create("play", 16, LiveUi.Resource("SecondaryForegroundBrush"), filled: true);
        _clockIcon = LiveIcon.Create("clock", 16, LiveUi.Resource("SecondaryForegroundBrush"));
        _watch = Round("SecondaryButtonStyle", new Grid { Children = { _playIcon, _clockIcon } });
        _watch.Click += (_, _) => { if (Item is { } item) Context.Watch(item.Channel); };
        _buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { _star, _details, _watch } };

        _columns = LiveUi.Columns(16, LiveUi.Auto, LiveUi.Auto, LiveUi.Star, LiveUi.Auto, LiveUi.Auto, LiveUi.Auto);
        _columns.Margin = new(8, 0, 8, 1);
        _columns.RowDefinitions.Add(new() { Height = LiveUi.Star });
        _columns.RowDefinitions.Add(new() { Height = LiveUi.Auto });
        foreach (var (element, column) in new (FrameworkElement, int)[] { (_channel, 0), (_picture, 1), (_words, 2), (_times, 3), (_nextUp, 4), (_buttons, 5) })
            _columns.Children.Add(element.At(column: column));
        _row = new Grid
        {
            Background = LiveUi.Clear, CornerRadius = new(12),
            Children = { _columns, new Border { Height = 1, Background = LiveUi.Resource("BorderBrush"), Opacity = .6, VerticalAlignment = VerticalAlignment.Bottom }.Decorative() },
        };
        _row.PointerEntered += (_, _) => _row.Background = LiveUi.Resource("SurfaceBrush");
        _row.PointerExited += (_, _) => _row.Background = LiveUi.Clear;
        _row.PointerCanceled += (_, _) => _row.Background = LiveUi.Clear;
        Fit();
        return _row;

        static Button Round(string style, FrameworkElement icon) => new()
        {
            Style = LiveUi.StyleOf(style), Width = 36, Height = 36, MinWidth = 0, MinHeight = 0, Padding = new(0), CornerRadius = new(18), Content = icon,
        };
    }

    // By the room the list has: 640 a line each, 768 the picture, 800 the times, 1000 what follows.
    private bool Narrow => _width < 640;
    private bool ShowsTimes => _width >= 800;
    private bool ShowsNext => _width >= 1000;

    private void Fit()
    {
        if (_columns == null || _width <= 0) return;
        FitNumber();
        _channel.Width = Narrow ? double.NaN : ShowsNext ? 256 : 240;
        _columns.ColumnSpacing = Narrow ? 0 : 16;
        _columns.RowSpacing = Narrow ? 4 : 0;
        // Narrower than a tablet: the channel and its controls over what is on.
        Grid.SetColumnSpan(_channel, Narrow ? 5 : 1);
        Grid.SetRow(_words, Narrow ? 1 : 0);
        Grid.SetColumn(_words, Narrow ? 0 : 2);
        Grid.SetColumnSpan(_words, Narrow ? 6 : 1);
        _columns.Margin = Narrow ? new(8, 8, 8, 9) : new(8, 0, 8, 1);
        // The two lines stand together in the row's height, also where the second is short.
        _columns.VerticalAlignment = Narrow ? VerticalAlignment.Center : VerticalAlignment.Stretch;
        _columns.RowDefinitions[0].Height = Narrow ? LiveUi.Auto : LiveUi.Star;
        _picture.Show(!Narrow && _width >= 768);
        _times.Show(ShowsTimes);
        _nextUp.Show(ShowsNext);
        _left.Show(!ShowsTimes);
        if (Item != null) DrawTime();
    }

    private void FitNumber() => _number.Show(!string.IsNullOrEmpty(Item?.Channel.Number) || Context.Numbered && !Narrow);

    private void FitTitle()
    {
        var room = _words.ActualWidth;
        if (room <= 0) return;
        _wordsProgress.Width = Math.Min(224, room);
        double Marks(FrameworkElement mark) => mark.Visibility == Visibility.Visible ? mark.ActualWidth + 6 : 0;
        var width = Math.Max(40, room - Marks(_mark) - Marks(_unplayable));
        if (Math.Abs(_title.MaxWidth - width) > .5) _title.MaxWidth = width;
    }

    protected override void Draw()
    {
        var channel = Item!.Channel;
        _tile.Show(channel);
        _tile.Opacity = Unplayable ? .5 : 1;
        _number.Set(channel.Number ?? "");
        FitNumber();
        _name.Set(channel.Name);
        // A picture's place is kept where there is none, so every title starts at the same place.
        _art.Show(Said.Program != null);
        if (Said.Program != null) _art.Show(Said.Summary, Said.Program, channel, 96);
        _art.Opacity = Unplayable ? .4 : 1;
        _title.Set(Said.Heading);
        _title.Foreground = LiveUi.Resource(Said.Unlisted || Unplayable ? "SecondaryTextBrush" : "PrimaryTextBrush");
        _unplayable.Show(Unplayable);
        if (Unplayable) ((TextBlock)_unplayable.Child).Set(LiveStrings.Get("web.tv.live.unplayable", "Can\u2019t be played"));
        _second.Set(Said.SecondLine);
        DrawStar(_star, _starIcon, channel, LiveUi.Resource("SecondaryForegroundBrush"));
        // Its place is kept where there is nothing to say more of, so the columns stand in line down the list.
        var details = Said.Program != null;
        (_details.Opacity, _details.IsHitTestVisible, _details.IsTabStop) = (details ? 1 : 0, details, details);
        AutomationProperties.SetAccessibilityView(_details, details ? AccessibilityView.Content : AccessibilityView.Raw);
        if (details) _details.Named(DetailsName);
        ToolTipService.SetToolTip(_details, LiveStrings.Get("web.tv.onNow.details", "Details"));
        _playIcon.Show(Plays);
        _clockIcon.Show(!Plays);
        var watch = LiveProgramText.WatchLabel(LiveProgramText.ChannelName(channel), Unplayable);
        _watch.Named(watch);
        ToolTipService.SetToolTip(_watch, NothingPlaying ?? watch);

        var next = Item.Next != null && Said.NextHeading != null;
        _nextUp.Opacity = Said.Unlisted ? 0 : 1;
        _nextSaid.Set(next ? LiveStrings.Get("web.tv.onNow.upNext", "Up next") + "  " + Context.Time.Time(Item.Next!.Program.StartAt) : LiveStrings.Get("web.tv.onNow.nothingNext", "Nothing scheduled next"));
        _nextTitle.Set(next ? Said.NextHeading! : "");
        _nextTitle.Show(next);
        if (Said.Program is { } program)
        {
            var (start, end) = Context.Time.Span(program.StartAt, program.EndAt);
            _span.Set(LiveStrings.Get("web.tv.cell.timeRange", $"{start} \u2013 {end}", ("start", start), ("end", end)));
        }
        else _span.Set(Said.Unlisted ? "" : LiveStrings.Get("web.tv.onNow.offAir", "Off air"));
    }

    protected override void DrawTime()
    {
        var running = Said is { Program: not null, Ended: false };
        var color = ChannelColors.Of(Item!.Channel.Color);
        // Beside the times the title has little room: that the channel can't be played matters more than that this is live.
        _mark.Show(Unplayable && ShowsTimes && _width < 1300 ? LiveMark.None : LiveMarks.Of(Said.Program, !Said.Ended));
        // Narrower than the time column: how long is left leads the second line.
        _left.Set(Said.Left ?? "");
        _left.Show(!ShowsTimes && Said.Left != null);
        _facts.Show(Said.SecondLine.Length > 0 || _left.Visibility == Visibility.Visible);
        _wordsProgress.Show(!ShowsTimes && running);
        _wordsProgress.Show(Said.Progress, color);
        _spanLeft.Set(Said.Left ?? "");
        _timesProgress.Show(running);
        _timesProgress.Show(Said.Progress, color);
        var match = Context.Searching ? UpcomingMatch : null;
        _match.Show(match != null);
        if (match is { } found) ShowMatch(_match, _matchText, found);
    }

    protected override void DrawActive(bool active) => _art.SetActive(active);
}
