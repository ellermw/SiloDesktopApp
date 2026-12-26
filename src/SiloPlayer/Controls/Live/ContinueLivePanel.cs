using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Tv;
using SiloPlayer.Core.Services.Tv;
using Windows.UI;

namespace SiloPlayer.Controls.Live;

/// <summary>
/// The way back to the channel this PC watched last, above the lineup (WebUI <c>ContinueWatching</c>): what it shows now, over
/// that program's picture. Its Resume is the page's one filled button. It has one height for a width, taken before the channel
/// has answered, so the lineup under it does not move when it does.
/// </summary>
internal sealed class ContinueLivePanel : Grid
{
    private readonly LiveContext _context;
    private readonly ProgramArtworkView _art = new();
    private readonly Grid _picture = new(), _content = new() { RowSpacing = 16, ColumnSpacing = 32 };
    private readonly Border _shade = new(), _foot = new();
    private readonly TextBlock _label = LiveUi.Text(11, FontWeights.Bold, "SecondaryForegroundBrush", 14);
    private readonly ChannelTile _tile = new(24, 6, 9);
    private readonly TextBlock _name = LiveUi.Text(14, FontWeights.SemiBold).Foreign();
    private readonly TextBlock _span = LiveUi.Text(14, brush: "SecondaryTextBrush").Tabular();
    private readonly MarkedTitle _title = new(24, FontWeights.ExtraBold, 30, overPicture: true);
    private readonly TextBlock _second = LiveUi.Text(14, FontWeights.Medium, "SecondaryTextBrush", 20).Foreign();
    private readonly TextBlock _overview = LiveUi.Text(14, brush: "SecondaryForegroundBrush", lineHeight: 22, lines: 2).Foreign();
    private readonly Grid _progress = LiveUi.Columns(12, LiveUi.Star, LiveUi.Auto);
    private readonly LiveProgressBar _bar = new(LiveUi.Solid(0xA4A4AE, 77)) { VerticalAlignment = VerticalAlignment.Center };
    private readonly LiveTimeLeft _left;
    private readonly StackPanel _words, _buttons;
    private readonly Button _resume, _details;
    private readonly TextBlock _resumeText;
    private readonly LiveSkeleton _skeleton = new();
    private TvOnNowItem? _item;
    private int _version = -1;
    private Color _card;

    internal ContinueLivePanel(LiveContext context)
    {
        _context = context;
        Background = LiveUi.Resource("CardBackgroundBrush");
        CornerRadius = new(20);
        _left = new(context.Clock, 12);

        _picture.Children.Add(_art);
        _picture.Children.Add(_shade);
        _picture.Children.Add(_foot);
        _picture.Decorative();
        // The picture is the right 62 percent, and all of a narrow panel.
        ColumnDefinitions.Add(new() { Width = new(38, GridUnitType.Star) });
        ColumnDefinitions.Add(new() { Width = new(62, GridUnitType.Star) });
        Children.Add(new Border { CornerRadius = new(20), Child = _picture }.At(column: 1));

        var badge = new Border { Background = LiveUi.Resource("SecondaryBackgroundBrush"), CornerRadius = new(11), Padding = new(10, 4, 10, 4), Child = _label, VerticalAlignment = VerticalAlignment.Center };
        _tile.VerticalAlignment = _name.VerticalAlignment = _span.VerticalAlignment = VerticalAlignment.Center;
        var channel = LiveUi.Columns(8, LiveUi.Auto, LiveUi.Auto, LiveUi.Auto, LiveUi.Star);
        channel.Children.Add(badge);
        channel.Children.Add(_tile.At(column: 1));
        channel.Children.Add(_name.At(column: 2));
        channel.Children.Add(_span.At(column: 3));
        channel.SizeChanged += (_, args) => _name.MaxWidth = Math.Max(60, args.NewSize.Width * .4);
        AutomationProperties.SetHeadingLevel(_title.Title, AutomationHeadingLevel.Level2);
        _overview.MaxWidth = 576;
        _overview.HorizontalAlignment = HorizontalAlignment.Left;
        _progress.Children.Add(_bar);
        _progress.Children.Add(_left.Text.At(column: 1));
        (_progress.MaxWidth, _progress.HorizontalAlignment, _progress.Margin) = (384, HorizontalAlignment.Left, new(0, 4, 0, 0));
        _words = new StackPanel
        {
            Spacing = 8, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 672, HorizontalAlignment = HorizontalAlignment.Left,
            Children = { channel, new StackPanel { Children = { _title, _second } }, _overview, _progress },
        };
        _words.SizeChanged += (_, args) => _progress.Width = Math.Min(384, args.NewSize.Width);

        _resumeText = LiveUi.Text(14, FontWeights.Medium, "AccentForegroundBrush");
        _resume = LiveUi.Pill("AccentButtonStyle", 36, new(16, 0, 16, 0), LiveUi.IconLabel(LiveIcon.Create("play", 16, LiveUi.Resource("AccentForegroundBrush"), filled: true), _resumeText, 8));
        _details = LiveUi.Pill("SecondaryButtonStyle", 36, new(16, 0, 16, 0));
        _resume.Click += (_, _) => { if (_item is { } item) _context.Watch(item.Channel); };
        _details.Click += (_, _) => { if (_item is { } item) _context.Details(item); };
        _buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _resume, _details }, VerticalAlignment = VerticalAlignment.Bottom };

        _content.ColumnDefinitions.Add(new() { Width = LiveUi.Star });
        _content.ColumnDefinitions.Add(new() { Width = LiveUi.Auto });
        _content.RowDefinitions.Add(new() { Height = LiveUi.Star });
        _content.RowDefinitions.Add(new() { Height = LiveUi.Auto });
        _content.Children.Add(_words);
        _content.Children.Add(_buttons);
        Grid.SetColumnSpan(_content, 2);
        Children.Add(_content);

        foreach (var (height, width, top) in new (double, double, double)[] { (24, 280, 0), (30, 360, 14), (18, 420, 12) })
        {
            var block = LiveSkeleton.Block(height, 6);
            (block.Width, block.HorizontalAlignment, block.Margin) = (width, HorizontalAlignment.Left, new(0, top, 0, 0));
            if (_skeleton.Children.Count == 0) _skeleton.Children.Add(new StackPanel { VerticalAlignment = VerticalAlignment.Center });
            ((StackPanel)_skeleton.Children[0]).Children.Add(block);
        }
        Grid.SetColumnSpan(_skeleton, 2);
        Children.Add(_skeleton);
        SizeChanged += (_, args) => Fit(args.NewSize.Width);
        Loaded += (_, _) => Shade();
        _content.Show(false);
        Fit(1100);
    }

    /// <summary>Draws the channel; null holds the panel's place while it is asked about.</summary>
    internal void Show(TvOnNowItem? item)
    {
        if (ReferenceEquals(item, _item) && _version == _context.Version)
        {
            Tick();
            return;
        }
        (_item, _version) = (item, _context.Version);
        _content.Show(item != null);
        _picture.Show(item?.Now is { Program.IsUnlisted: false });
        if (item == null)
        {
            if (!Children.Contains(_skeleton)) Children.Add(_skeleton);
            return;
        }
        Children.Remove(_skeleton);
        var said = LiveProgramText.Describe(item, _context.Now);
        var name = LiveProgramText.ChannelName(item.Channel);
        _label.Set(AppStrings.Uppercase(LiveStrings.Get("web.tv.continue.label", "Continue watching")));
        _tile.Show(item.Channel);
        _name.Set(name);
        _span.Show(said.Program != null);
        if (said.Program is { } program)
        {
            var (start, end) = _context.Time.Span(program.StartAt, program.EndAt);
            _span.Set(LiveStrings.Get("web.tv.cell.timeRange", $"{start} \u2013 {end}", ("start", start), ("end", end)));
            _art.Show(said.Summary, program, item.Channel, Math.Max(320, ActualWidth * .62));
        }
        _title.Show(said.Heading, LiveMarks.Of(said.Program, !said.Ended));
        _title.Title.Foreground = LiveUi.Resource(said.Unlisted ? "SecondaryTextBrush" : "PrimaryTextBrush");
        // Nothing on that the profile may play: what follows is still worth saying.
        var next = said.Program == null && item.Next != null && said.NextHeading != null
            ? LiveStrings.Get("web.tv.onNow.upNext", "Up next") + "  " + _context.Time.Time(item.Next.Program.StartAt) + "  " + said.NextHeading : "";
        _second.Set(said.SecondLine.Length > 0 ? said.SecondLine : next);
        _second.Show(_second.Text.Length > 0);
        var overview = LiveProgramText.Overview(said.Summary?.Overview);
        _overview.Set(overview);
        _overview.Show(overview.Length > 0);
        _resumeText.Set(LiveStrings.Get("web.tv.continue.resume", "Resume"));
        _resume.Named(LiveStrings.Get("web.tv.lastTuned.resume", $"Resume {name}", ("channel", name)));
        _details.Show(said.Program != null);
        _details.Content = LiveStrings.Get("web.tv.onNow.details", "Details");
        _details.Named(LiveStrings.Get("web.tv.onNow.detailsOf", $"Details of {said.Heading}", ("title", said.Heading)));
        this.Named(LiveStrings.Get("web.tv.continue.label", "Continue watching") + ": " + name);
        Tick();
    }

    internal void Tick()
    {
        if (_item == null) return;
        var said = LiveProgramText.Describe(_item, _context.Now);
        var running = said is { Program: not null, Ended: false };
        // Kept as empty room once it has ended: what follows is a moment away.
        _progress.Opacity = running ? 1 : 0;
        if (!running)
        {
            _left.Stop();
            return;
        }
        _bar.Show(said.Progress, ChannelColors.Of(_item.Channel.Color));
        _left.Show(said.Program!.EndAt);
    }

    private void Fit(double width)
    {
        var (narrow, stacked) = (width < 640, width < 900);
        Height = Math.Round((stacked ? 288 : 236) * _context.TextScale);
        _content.Padding = _skeleton.Padding = new(narrow ? 16 : 24);
        // Beside the words from a desktop's width, under them before.
        Grid.SetColumn(_buttons, stacked ? 0 : 1);
        Grid.SetRow(_buttons, stacked ? 1 : 0);
        Grid.SetColumnSpan(_words, stacked ? 2 : 1);
        Grid.SetRowSpan(_words, stacked ? 1 : 2);
        Grid.SetRowSpan(_buttons, stacked ? 1 : 2);
        var frame = (Border)Children[0];
        // Only the panel's own corners are round: its other edge dissolves into the panel.
        frame.CornerRadius = narrow ? new(20) : new(0, 20, 20, 0);
        Grid.SetColumn(frame, narrow ? 0 : 1);
        Grid.SetColumnSpan(frame, narrow ? 2 : 1);
    }

    /// <summary>The picture dissolves into the panel on the reading side and at the foot.</summary>
    private void Shade()
    {
        var card = ((SolidColorBrush)LiveUi.Resource("CardBackgroundBrush")).Color;
        if (card == _card) return;
        _card = card;
        Color At(double strength) => Color.FromArgb((byte)Math.Round(255 * strength), card.R, card.G, card.B);
        _shade.Background = new LinearGradientBrush
        {
            StartPoint = new(0, .5), EndPoint = new(1, .5),
            GradientStops = { new() { Color = At(1), Offset = 0 }, new() { Color = At(.8), Offset = .5 }, new() { Color = At(.35), Offset = 1 } },
        };
        _foot.Background = new LinearGradientBrush
        {
            StartPoint = new(.5, 1), EndPoint = new(.5, 0),
            GradientStops = { new() { Color = At(.85), Offset = 0 }, new() { Color = At(0), Offset = 1 } },
        };
    }
}
