using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services.LiveTv;
using SiloPlayer.Services;
using SiloPlayer.Services.LiveTv;

namespace SiloPlayer.Controls.Live;

/// <summary>
/// The bar of a docked channel, above the app's pages (WebUI <c>.tv-dock-bar</c>): the picture's room, the channel and
/// what is on, and play or pause, the way back to the player and stop. Its height comes from the window alone, and
/// nothing in it moves as its texts arrive or change.
/// </summary>
internal sealed class LiveDockBar : Grid
{
    private const string Pause = "M15 3h3a1 1 0 0 1 1 1v16a1 1 0 0 1-1 1h-3a1 1 0 0 1-1-1V4a1 1 0 0 1 1-1z M6 3h3a1 1 0 0 1 1 1v16a1 1 0 0 1-1 1H6a1 1 0 0 1-1-1V4a1 1 0 0 1 1-1z";
    private const string Maximize = "M15 3h6v6 M21 3l-7 7 M3 21l7-7 M9 21H3v-6";

    private readonly TextBlock _channel = HudColors.Text(14, Microsoft.UI.Text.FontWeights.SemiBold, lineHeight: 20);
    private readonly TextBlock _line = HudColors.Text(14, lineHeight: 20, ash: true);
    private readonly StackPanel _text;
    private readonly StackPanel _actions;
    private readonly HudButton _play = Round();
    private readonly HudButton _return = new() { Height = 44, MinWidth = 44, CornerRadius = new(22), FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
    private readonly HudButton _stop = Round();
    private readonly TextBlock _returnText = new() { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.NoWrap };
    private readonly Canvas _playIcon = LiveIcon.Create("play", 22, HudColors.Paper);
    private readonly Canvas _pauseIcon = Icon(Pause);
    private bool _paused;

    internal LiveDockBar()
    {
        Background = HudColors.Ink;
        ColumnDefinitions.Add(new() { Width = LiveUi.Auto });
        ColumnDefinitions.Add(new() { Width = LiveUi.Star });
        ColumnDefinitions.Add(new() { Width = LiveUi.Auto });

        // Black until the video window stands over it, and wherever it steps aside.
        Picture = new() { Background = LiveUi.Solid(0x000000), VerticalAlignment = VerticalAlignment.Center };
        Children.Add(Picture);

        _channel.TextReadingOrder = _line.TextReadingOrder = TextReadingOrder.DetectFromContent;
        // A line that is empty keeps its room.
        _channel.Height = _line.Height = 20;
        _text = new() { VerticalAlignment = VerticalAlignment.Center, Children = { _channel, _line } };
        Children.Add(_text.At(column: 1));

        _play.Content = new Grid { Width = 22, Height = 22, Children = { _playIcon, _pauseIcon } };
        _return.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center,
            Children = { Icon(Maximize), _returnText },
        };
        var cross = LiveIcon.Create("x", 20, HudColors.Paper);
        _stop.Content = cross;
        _stop.Colors(LiveUi.Solid(0x141418, 158), LiveUi.Solid(0x28282E, 199), HudColors.Paper);
        _play.Click += (_, _) => PlayPausePressed?.Invoke();
        _return.Click += (_, _) => ReturnPressed?.Invoke();
        _stop.Click += (_, _) => StopPressed?.Invoke();
        _actions = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Children = { _play, _return, _stop } };
        Children.Add(_actions.At(column: 2));

        this.Named(AppStrings.Get("web.tv.title", null, "Live"));
        AppLocalization.Register(this, Say);
        Say();
    }

    /// <summary>The room the video window takes.</summary>
    internal Border Picture { get; }

    internal HudButton PlayPauseButton => _play;
    internal HudButton ReturnButton => _return;
    internal HudButton StopButton => _stop;
    internal TextBlock ChannelText => _channel;
    internal TextBlock LineText => _line;

    internal event Action? PlayPausePressed;
    internal event Action? ReturnPressed;
    internal event Action? StopPressed;

    internal void Fit(LiveDockLayout layout)
    {
        Height = layout.Height;
        (Picture.Width, Picture.Height) = (layout.PictureWidth, layout.PictureHeight);
        var edge = layout.Tight ? 6 : 12;
        _text.Margin = new(edge, 0, 0, 0);
        _actions.Margin = new(layout.Tight ? 4 : 8, 0, edge, 0);
        _actions.Spacing = layout.Tight ? 0 : 4;
        _channel.FontSize = _line.FontSize = layout.SmallText ? 12 : 14;
        _returnText.Visibility = layout.ReturnLabelled ? Visibility.Visible : Visibility.Collapsed;
        _return.Width = layout.ReturnLabelled ? double.NaN : 44;
        _return.Padding = layout.ReturnLabelled ? new(12, 0, 12, 0) : new(0);
    }

    /// <param name="paused">The picture is held: the button plays it.</param>
    internal void Show(LiveDockFacts facts, bool paused)
    {
        if (_channel.Text != facts.Channel) _channel.Text = facts.Channel;
        if (_line.Text != facts.Line) _line.Text = facts.Line;
        // Without a picture there is nothing to hold. The button keeps its place, and the keyboard if it is on it.
        _play.IsHitTestVisible = facts.HasPicture;
        _play.Opacity = facts.HasPicture ? 1 : 0.42;
        _paused = paused;
        SayPlayPause();
    }

    /// <summary>There is a picture to hold or to play on.</summary>
    internal bool CanPlayPause => _play.IsHitTestVisible;

    private void SayPlayPause()
    {
        _playIcon.Visibility = _paused ? Visibility.Visible : Visibility.Collapsed;
        _pauseIcon.Visibility = _paused ? Visibility.Collapsed : Visibility.Visible;
        _play.Named(_paused ? AppStrings.Get("web.player.controls.play", null, "Play") : AppStrings.Get("web.player.controls.pause", null, "Pause"), tip: true);
    }

    private void Say()
    {
        var back = AppStrings.Get("web.player.bar.returnTitle", null, "Return to player");
        _returnText.Text = back;
        _return.Named(back, tip: true);
        _stop.Named(AppStrings.Get("web.player.bar.stopTitle", null, "Stop playback"), tip: true);
        SayPlayPause();
    }

    private static HudButton Round() => new() { Width = 44, Height = 44, CornerRadius = new(22) };

    private static Canvas Icon(string data)
    {
        var path = WebUiIcon.CreatePath(data);
        path.Stroke = HudColors.Paper;
        path.RenderTransform = new ScaleTransform { ScaleX = 22d / 24, ScaleY = 22d / 24 };
        var canvas = new Canvas { Width = 22, Height = 22, IsHitTestVisible = false, Children = { path } };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAccessibilityView(canvas, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        return canvas;
    }
}
