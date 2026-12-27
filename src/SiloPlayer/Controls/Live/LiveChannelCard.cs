using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Services.Tv;
using SiloPlayer.Services;
using Windows.Foundation;

namespace SiloPlayer.Controls.Live;

/// <summary>
/// One channel as a card (WebUI <c>OnNowCard</c>), the way Home draws a title: its picture with no frame, then the channel, what it
/// shows and what follows. The picture is the way in, with one quiet play mark. A channel with nothing to play keeps its place, in
/// a plainly inactive state that says why. Every card of a width has one height, so a page of them never moves as they fill.
/// </summary>
internal sealed class LiveChannelCard : LiveChannelCell
{
    // Ten to the channel's line (32), four, the title's two lines (22 each), two, its second line, four, what follows (18 each).
    // Two more for what a line of text rounds up to on a screen of another scale.
    private const double TextHeight = 134;
    // A search can say in two lines why it found the channel, where what follows is said.
    private const double MatchTextHeight = 172;

    private Grid _picture = null!;
    private ProgramArtworkView _art = null!;
    private Border _off = null!, _chip = null!, _play = null!;
    private Button _watch = null!, _star = null!, _details = null!, _match = null!;
    private Canvas _starIcon = null!, _playIcon = null!;
    private LiveProgressBar _progress = null!;
    private ChannelTile _tile = null!;
    private TextBlock _chipText = null!, _number = null!, _name = null!, _second = null!, _matchText = null!, _detailsText = null!;
    private MarkedTitle _title = null!;
    private NextLine _next = null!;
    private Border? _skeletonPicture;
    private double _width;
    private bool _quiet;

    internal LiveChannelCard(LiveContext context) : base(context) { }

    internal static double HeightFor(double width, double textScale, bool searching) => Math.Ceiling(width * 9 / 16 + (searching ? MatchTextHeight : TextHeight) * textScale);

    protected override Size MeasureOverride(Size availableSize)
    {
        if (double.IsFinite(availableSize.Width) && availableSize.Width != _width)
        {
            _width = availableSize.Width;
            Fit();
        }
        return base.MeasureOverride(availableSize);
    }

    private void Fit()
    {
        if (_width <= 0) return;
        if (_skeletonPicture != null) _skeletonPicture.Height = _width * 9 / 16;
        if (_picture == null) return;
        _picture.Height = _width * 9 / 16;
        _off.Clip = new() { Rect = new(0, 0, _width, _width * 9 / 16) };
        _detailsText.Show(_width >= 256);
        _details.MaxWidth = _width * .45;
    }

    protected override FrameworkElement BuildSkeleton()
    {
        _skeletonPicture = LiveSkeleton.Block(0, 12);
        var channel = LiveSkeleton.Block(16);
        channel.HorizontalAlignment = HorizontalAlignment.Left;
        var title = LiveSkeleton.Block(20);
        title.HorizontalAlignment = HorizontalAlignment.Left;
        SizeChanged += (_, args) => (channel.Width, title.Width) = (args.NewSize.Width * .4, args.NewSize.Width * .8);
        (channel.Width, title.Width) = (Math.Max(0, _width * .4), Math.Max(0, _width * .8));
        var skeleton = new LiveSkeleton();
        skeleton.Children.Add(new StackPanel { Children = { _skeletonPicture, new Border { Height = 18 }, channel, new Border { Height = 12 }, title } });
        Fit();
        return skeleton;
    }

    protected override FrameworkElement BuildContent()
    {
        _art = new ProgramArtworkView();
        _off = new Border { Background = LiveUi.Resource("SurfaceBrush"), Child = new Grid { Children = { LiveUi.Hatch(), Centered(LiveIcon.Create("circle-off", 28, LiveUi.Resource("SecondaryTextBrush"))) } } }.Decorative();
        _playIcon = LiveIcon.Create("play", 16, LiveUi.White, filled: true);
        _play = new Border { Width = 36, Height = 36, CornerRadius = new(18), Background = LiveUi.Solid(0, 153), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new(0, 0, 10, 14), Child = Centered(_playIcon) }.Decorative();
        // The picture watches the channel: the card's one way in.
        _watch = new Button
        {
            Style = LiveUi.StyleOf("PosterHitTargetButtonStyle"), CornerRadius = new(12), HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
            BorderThickness = new(0),
        };
        _watch.Click += (_, _) => { if (Item is { } item) Context.Watch(item.Channel); };
        _watch.PointerEntered += (_, _) => Lift(true);
        _watch.PointerExited += (_, _) => Lift(false);
        _watch.PointerCanceled += (_, _) => Lift(false);
        _watch.GotFocus += (_, _) => Lift(_watch.FocusState == FocusState.Keyboard);
        _watch.LostFocus += (_, _) => Lift(false);
        (_chip, _chipText) = LiveUi.PictureChip();
        (_chip.HorizontalAlignment, _chip.VerticalAlignment, _chip.Margin) = (HorizontalAlignment.Left, VerticalAlignment.Top, new(10, 10, 50, 0));
        _star = Star(32, LiveUi.OverPicture, out _starIcon);
        (_star.HorizontalAlignment, _star.VerticalAlignment, _star.Margin) = (HorizontalAlignment.Right, VerticalAlignment.Top, new(0, 10, 10, 0));
        _progress = new LiveProgressBar(LiveUi.Solid(0, 140), 0) { VerticalAlignment = VerticalAlignment.Bottom };
        _picture = new Grid { Children = { new Border { CornerRadius = new(12), Child = new Grid { Children = { _off, _art, _play, _progress } } }, _watch, _chip, _star } };

        _tile = new ChannelTile(24, 6, 9) { VerticalAlignment = VerticalAlignment.Center };
        _number = LiveUi.Text(13, FontWeights.Bold).Tabular();
        _name = LiveUi.Text(13, FontWeights.SemiBold).Foreign();
        // Left to right in every language: "12-1" and "12A" read as they are written.
        _number.FlowDirection = FlowDirection.LeftToRight;
        _number.VerticalAlignment = _name.VerticalAlignment = VerticalAlignment.Center;
        _number.Margin = new(0, 0, 6, 0);
        _detailsText = LiveUi.Text(12, FontWeights.SemiBold, "SecondaryForegroundBrush");
        _details = LiveUi.Pill("SecondaryButtonStyle", 32, new(10, 0, 10, 0), LiveUi.IconLabel(LiveIcon.Create("info", 14, LiveUi.Resource("SecondaryForegroundBrush")), _detailsText));
        _details.Click += (_, _) => { if (Item is { } item) Context.Details(item); };
        var channel = LiveUi.Columns(0, LiveUi.Auto, new(8), LiveUi.Auto, LiveUi.Star, LiveUi.Auto);
        channel.Height = 32;
        channel.Children.Add(_tile);
        channel.Children.Add(_number.At(column: 2));
        channel.Children.Add(_name.At(column: 3));
        channel.Children.Add(_details.At(column: 4));
        if (Context.TextScale > 1) (channel.Height, channel.MinHeight, _details.Height) = (double.NaN, 32 * Context.TextScale, 32 * Context.TextScale);

        _title = new MarkedTitle(16, FontWeights.SemiBold, 22) { Margin = new(0, 4, 0, 0) };
        _second = LiveUi.Text(13, brush: "SecondaryForegroundBrush", lineHeight: 18).Foreign();
        _second.Margin = new(0, 2, 0, 0);
        _next = new NextLine(13, 18);
        _next.Text.Margin = new(0, 4, 0, 0);
        (_match, _matchText) = MatchChip();
        _match.Margin = new(0, 8, 0, 0);
        _match.Show(false);
        var said = new StackPanel { Padding = new(2, 10, 2, 0), Children = { channel, _title, _second, _next.Text, _match } };
        var card = new StackPanel { Children = { _picture, said } };
        Fit();
        return card;
    }

    protected override void Draw()
    {
        var item = Item!;
        var channel = item.Channel;
        _art.Show(Plays);
        _off.Show(!Plays);
        if (Plays) _art.Show(Said.Summary, Said.Program, channel, _width > 0 ? _width : 296);
        _art.Opacity = Unplayable ? .4 : 1;
        _play.Show(Plays && !Unplayable);
        _watch.Named(LiveProgramText.WatchLabel(LiveProgramText.ChannelName(channel), Unplayable));
        ToolTipService.SetToolTip(_watch, NothingPlaying);
        DrawStar(_star, _starIcon, channel, LiveUi.White);

        _tile.Show(channel);
        _number.Set(channel.Number ?? "");
        _number.Show(!string.IsNullOrEmpty(channel.Number));
        _name.Set(channel.Name);
        _details.Show(Said.Program != null);
        if (Said.Program != null)
        {
            _detailsText.Set(LiveStrings.Get("web.tv.onNow.details", "Details"));
            _details.Named(DetailsName);
        }

        _title.Show(Said.Heading, LiveMarks.Of(Said.Program, !Said.Ended));
        _title.Title.Foreground = LiveUi.Resource(Said.Unlisted || Unplayable ? "SecondaryTextBrush" : "PrimaryTextBrush");
        if (_quiet != Said.Unlisted)
        {
            // That there are no listings is a remark, not a title.
            _quiet = Said.Unlisted;
            App.Services.GetService<AccessibilityService>()?.SetLayoutTextSize(_title.Title, _quiet ? 14 : 16, 22);
        }
        ToolTipService.SetToolTip(_title, Said.Heading);
        _second.Set(Said.SecondLine);
        _second.Show(Said.SecondLine.Length > 0);
    }

    protected override void DrawTime()
    {
        // A program that has just ended has no time left to show until the next read answers: no chip, not an empty one.
        _chipText.Set(Unplayable ? LiveStrings.Get("web.tv.live.unplayable", "Can\u2019t be played") : Plays ? Said.Left ?? "" : LiveStrings.Get("web.tv.onNow.offAir", "Off air"));
        _chip.Show(_chipText.Text.Length > 0);
        _progress.Show(Said is { Program: not null, Ended: false });
        _progress.Show(Said.Progress, ChannelColors.Of(Item!.Channel.Color));
        var match = Context.Searching ? UpcomingMatch : null;
        _match.Show(match != null);
        if (match is { } found) ShowMatch(_match, _matchText, found);
        if (match == null) _next.Show(Said, Item, Context.Time);
        else _next.Text.Show(false);
    }

    protected override void DrawActive(bool active) => _art.SetActive(active);

    private void Lift(bool lifted)
    {
        _play.Background = lifted ? LiveUi.White : LiveUi.Solid(0, 153);
        LiveIcon.Paint(_playIcon, lifted ? LiveUi.Solid(0) : LiveUi.White, filled: true);
    }

    private static FrameworkElement Centered(FrameworkElement element)
    {
        (element.HorizontalAlignment, element.VerticalAlignment) = (HorizontalAlignment.Center, VerticalAlignment.Center);
        return element;
    }
}
