using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using SiloPlayer.Core.Services.Wrapped;
using SiloPlayer.Services;
using static SiloPlayer.Views.WrappedStory.WrappedUi;

namespace SiloPlayer.Views.WrappedStory;

/// <summary>What the seasonal card says, worded when it is drawn.</summary>
public sealed record WrappedInvitationText(string Title, string Description, string Watch)
{
    public static WrappedInvitationText Server(int year) => new(Core.Services.Admin.AdminInsightsText.T("web.admin.insights.wrapped.inviteTitle", ("year", WrappedFormat.Number(year))),
        Core.Services.Admin.AdminInsightsText.T("web.admin.insights.wrapped.inviteDescription"), Core.Services.Admin.AdminInsightsText.T("web.admin.insights.wrapped.inviteWatch"));

    public static WrappedInvitationText Personal(int year)
    {
        var label = WrappedFormat.Number(year);
        return new(WrappedFormat.T("web.wrapped.inviteTitle", $"Your {label} Silo Wrapped is here", ("year", label)),
            WrappedFormat.T("web.wrapped.inviteDescription", "Revisit the stories that filled your year and see what they say about you."),
            WrappedFormat.T("web.wrapped.inviteWatch", "Watch my Wrapped"));
    }
}

/// <summary>The seasonal card (official <c>InvitationCard.tsx</c>, <c>invitation.css</c>): the words beside the reel, or below it in a narrow window.</summary>
public sealed partial class WrappedInvitationCard : UserControl
{
    private readonly Func<WrappedInvitationText> _text;
    private readonly bool _server;
    private readonly double _rem;
    private (double Width, double Height) _window;
    private bool _entered;

    /// <param name="rem">16, at the size the profile reads text in.</param>
    public WrappedInvitationCard(Func<WrappedInvitationText> text, bool server, double rem = 16)
    {
        (_text, _server, _rem) = (text, server, rem);
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Center;
        AppLocalization.Register(this, () => { if (_window.Width > 0) Draw(); });
    }

    public event Action? Watch;
    public event Action? Later;
    public Button? WatchButton { get; private set; }
    public Button? LaterButton { get; private set; }
    public Button? CloseButton { get; private set; }

    /// <summary>Draws the card for a window of this size.</summary>
    public void Fit(double width, double height)
    {
        if (_window == (width, height) || width <= 0 || height <= 0) return;
        _window = (width, height);
        Draw();
    }

    private void Draw()
    {
        var (w, h) = _window;
        var held = WatchButton is { FocusState: not FocusState.Unfocused } ? 1 : LaterButton is { FocusState: not FocusState.Unfocused } ? 2 : CloseButton is { FocusState: not FocusState.Unfocused } ? 3 : 0;
        double Clamp(double min, double value, double max) => Math.Max(min * _rem, Math.Min(value, max * _rem));
        // The widths and heights at which the web's card changes its shape.
        var column = w <= 688 && h > 432 || w < 544;
        var tiny = w <= 688 && h <= 592;
        var low = w >= 544 && h <= 432;
        var edge = low ? 1.5 * _rem : Clamp(1.35, .05 * w, 3.25);
        var width = column ? Math.Min(29 * _rem, w - 1.5 * _rem) : Math.Min(55 * _rem, w - 2 * _rem);
        var text = _text();

        var copy = new StackPanel();
        var size = column ? Clamp(1.625, .087 * w, 2.7) : low ? Clamp(1.7, .047 * w, 2.35) : Clamp(2, .0625 * w, 3.8);
        var title = Text(text.Title, size, 700, line: 1.07, spacing: -.03);
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level2);
        var about = Text(text.Description, (tiny ? .9375 : column ? 1 : 1.05) * _rem, 400, Soft, line: 1.55);
        if (column) title.TextAlignment = about.TextAlignment = TextAlignment.Center;
        var side = column ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        copy.Children.Add(new BalancedText(title) { HorizontalAlignment = side });
        copy.Children.Add(new BalancedText(about, 35 * Ch * about.FontSize)
        {
            HorizontalAlignment = side, Margin = column ? new(0, .75 * _rem, 0, 1.125 * _rem) : low ? new(0, .75 * _rem, 0, 1.125 * _rem) : new(0, 1.2 * _rem, 0, 2 * _rem),
        });
        var watch = WatchButton = Action(Row(Icon("play", 1.12 * .95 * _rem, Theme("AccentForegroundBrush"), filled: true), Text(text.Watch, .95 * _rem, 750, Theme("AccentForegroundBrush"))), text.Watch, primary: true, column);
        watch.Click += (_, _) => Watch?.Invoke();
        var laterText = WrappedFormat.T("web.wrapped.inviteLater", "Maybe later");
        var later = LaterButton = Action(Text(laterText, .95 * _rem, 750), laterText, primary: false, column);
        later.Click += (_, _) => Later?.Invoke();
        copy.Children.Add(new FillRow { Gap = (tiny ? .6 : .75) * _rem, Stacked = column, Children = { watch, later } });

        var room = new Grid();
        double reel;
        if (column)
        {
            var inner = width - 2 * edge;
            reel = tiny ? Math.Min(.5 * inner, .18 * h) : Math.Min(.57 * inner, .24 * h);
            var art = new Grid { Height = reel, Margin = new(0, 0, 0, (tiny ? .45 : .85) * _rem), Children = { new WrappedReel(reel, 15, !_entered) { HorizontalAlignment = HorizontalAlignment.Center } } };
            room.Children.Add(new StackPanel { Padding = new(edge, _rem, edge, edge), Children = { art, copy } });
        }
        else
        {
            var half = .45 * (width - 2);
            reel = low ? Math.Min(.8 * half, .58 * h) : .9 * half;
            room.ColumnDefinitions.Add(new() { Width = new(55, GridUnitType.Star) });
            room.ColumnDefinitions.Add(new() { Width = new(45, GridUnitType.Star) });
            copy.VerticalAlignment = VerticalAlignment.Center;
            copy.Padding = new(edge, edge, 0, edge);
            var art = new WrappedReel(reel, -4, !_entered) { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new(0, (low ? .75 : 1) * _rem, 0, (low ? .75 : 1) * _rem) };
            Grid.SetColumn(art, 1);
            room.Children.Add(art);
            room.Children.Add(copy);
        }
        var scroller = new ScrollViewer { Content = room, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, IsTabStop = false };

        var cross = CloseButton = MakeButton(Icon("x", 1.12 * .95 * _rem, Ink), primary: false, 1.4375 * _rem, .95 * _rem);
        (cross.Width, cross.Height, cross.Padding, cross.Margin) = (2.875 * _rem, 2.875 * _rem, new(0), new(0, .85 * _rem, .85 * _rem, 0));
        (cross.HorizontalAlignment, cross.VerticalAlignment) = (HorizontalAlignment.Right, VerticalAlignment.Top);
        Dress(cross, "Button", Theme("SurfaceBrush"), Theme("SurfaceHoverBrush"), Ink, Solid(Hairline));
        cross.Click += (_, _) => Later?.Invoke();
        AutomationProperties.SetName(cross, WrappedFormat.T("web.ui.close", "Close"));

        var glow = Hidden(new Border { Background = Glow(column ? .5 : .9, .42, Fade(_server ? Red : Blue, .29)) });
        var stripe = Hidden(new Rectangle { Height = 2.5, Fill = Stripe(), Opacity = .55, VerticalAlignment = VerticalAlignment.Top });
        var inside = new Grid { Children = { glow, scroller, stripe, cross } };
        var card = new Border
        {
            Width = width, MaxHeight = h - 2 * _rem, CornerRadius = new(1.35 * _rem), BorderThickness = new(1), BorderBrush = Solid(Hairline),
            Background = CssGradient(125, width, .5 * width, (0, Navy), (.72, Night)), Child = inside,
        };
        card.SizeChanged += (_, args) =>
        {
            card.Background = CssGradient(125, args.NewSize.Width, args.NewSize.Height, (0, Navy), (.72, Night));
            // The film runs out of the reel and ends with the card.
            inside.Clip = new() { Rect = new(0, 0, args.NewSize.Width - 2, args.NewSize.Height - 2) };
        };
        Content = card;
        _entered = true;
        if (held > 0) (held == 1 ? watch : held == 2 ? later : cross).Focus(FocusState.Programmatic);
    }

    private static StackPanel Row(FrameworkElement icon, TextBlock text)
    {
        text.VerticalAlignment = VerticalAlignment.Center;
        return new() { Orientation = Orientation.Horizontal, Spacing = 8.4, Children = { icon, text } };
    }

    private Button Action(FrameworkElement content, string name, bool primary, bool column)
    {
        var button = MakeButton(content, primary, .75 * _rem, .95 * _rem);
        (button.MinHeight, button.Padding, button.HorizontalAlignment) = (2.875 * _rem, new((column ? 1 : 1.25) * _rem, .6 * _rem, (column ? 1 : 1.25) * _rem, .6 * _rem), HorizontalAlignment.Stretch);
        AutomationProperties.SetName(button, name);
        return button;
    }
}
