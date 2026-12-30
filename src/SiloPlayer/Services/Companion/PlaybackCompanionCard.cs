using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using SiloPlayer.Controls;
using SiloPlayer.Core.Services.WatchCompanion;
using SiloPlayer.Services.PlaybackMenus;
using Windows.Graphics;

namespace SiloPlayer.Services.Companion;

/// <summary>
/// "Catch me up": the card of a sustained pause (official PauseCard). It takes clicks without taking the keyboard from the video,
/// and only its own outline does: the video around it stays the video. Each row opens the panel on its tab.
/// </summary>
internal sealed class PlaybackCompanionCard : CompanionSurface
{
    private const double CardWidth = 340, MaximumHeight = 420;

    private readonly WatchCompanionSession _session;
    private readonly Grid _root;
    private readonly Border _frame;
    private readonly TextBlock _title = new()
    {
        FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = PlaybackMenuStyle.Ash, VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly Button _close;
    private readonly CompanionRows _rows = new();
    // The rows that show a bar where their words will be: those words fade in as they arrive.
    private readonly HashSet<CompanionTab> _waited = [];
    private double _scale = 1;

    private sealed record Line(CompanionTab Tab, bool LastSeason, CompanionLabel Title, string? Preview)
    {
        public override string ToString() => nameof(Line);
    }

    internal PlaybackCompanionCard(MpvVideoWindow owner, WatchCompanionSession session) : this(owner, session, new Grid { RequestedTheme = ElementTheme.Dark }) { }

    private PlaybackCompanionCard(MpvVideoWindow owner, WatchCompanionSession session, Grid root) : base(owner, root, WatchCompanionText.CardTitle, activates: false)
    {
        _session = session;
        _root = root;
        _close = CompanionParts.IconButton("x", WatchCompanionText.CloseButton, session.DismissCard);
        var header = CompanionParts.Columns(_title, _close);
        header.Padding = new Thickness(16, 10, 8, 6);
        var body = new StackPanel();
        body.Children.Add(header); body.Children.Add(_rows.Host);
        _frame = new Border
        {
            Background = PlaybackMenuStyle.Panel, BorderBrush = PlaybackMenuStyle.Hairline, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(PlaybackMenuStyle.PanelRadius),
            Padding = new Thickness(0, 5, 0, 5), VerticalAlignment = VerticalAlignment.Top, Child = body,
        };
        root.Children.Add(_frame);
        root.LayoutUpdated += OnLayoutUpdated;
    }

    /// <summary>The end of the player's top bar, in pixels: the card stands under it.</summary>
    internal int TopEnd { get; set; }
    internal FrameworkElement Root => _root;

    internal void Apply(CompanionPauseCard card)
    {
        AppLocalization.ApplyDirection(_root);
        CompanionParts.SetText(_title, WatchCompanionText.CardTitle);
        AutomationProperties.SetName(_root, WatchCompanionText.CardTitle);
        AutomationProperties.SetName(_close, WatchCompanionText.CloseButton);
        _rows.Set(Lines(card), (line, _) => line, (line, _) => Row(line));
    }

    /// <summary>So far, then a recap, then Just said. The first row is also what the one button of a short player opens.</summary>
    private static List<Line> Lines(CompanionPauseCard card)
    {
        var lines = new List<Line>();
        if (card.SoFar is { } soFar) lines.Add(new(CompanionTab.SoFar, false, WatchCompanionText.CardSoFar(soFar), soFar.Preview));
        if (card.Recap is { } recap) lines.Add(new(CompanionTab.Previously, recap.LastSeason, WatchCompanionText.CardRecap(recap), WatchCompanionText.CardRecapPreview(recap)));
        if (card.JustSaid is { } said) lines.Add(new(CompanionTab.JustSaid, false, WatchCompanionText.CardLines(said), said.Preview));
        return lines;
    }

    internal static (CompanionTab Tab, bool LastSeason)? First(CompanionPauseCard card) => Lines(card) is [var first, ..] ? (first.Tab, first.LastSeason) : null;

    private Button Row(Line line)
    {
        var words = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        words.Children.Add(CompanionParts.Label(line.Title));
        if (line.Preview != null)
        {
            var preview = PlaybackMenuStyle.Secondary(line.Preview);
            preview.TextReadingOrder = TextReadingOrder.DetectFromContent;
            preview.TextAlignment = TextAlignment.DetectFromContent;
            words.Children.Add(preview);
            if (_waited.Remove(line.Tab)) RecapMotion.FadeIn(preview);
        }
        // The bar takes the height of the line it stands for, so the row stays as it is when the words arrive.
        else
        {
            _waited.Add(line.Tab);
            words.Children.Add(new Grid { Height = 16, Children = { Waiting() } });
        }
        return CompanionParts.Row(new Button(), CompanionParts.Columns(words, CompanionParts.Icon("chevron-right", 16, PlaybackMenuStyle.Ash, mirrored: true)),
            () => _session.OpenCard(line.Tab, line.LastSeason), line.Preview is { Length: > 0 } said ? $"{line.Title.Text}, {said}" : line.Title.Text);
    }

    private static Border Waiting()
    {
        var bar = new Border
        {
            Width = 176, Height = 10, CornerRadius = new CornerRadius(5), Background = PlaybackMenuStyle.Rgb(38, 255, 255, 255), HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (!Helpers.SystemMotion.AnimationsEnabled) return bar;
        var pulse = new DoubleAnimation { From = 1, To = .5, Duration = TimeSpan.FromSeconds(1), AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } };
        Storyboard.SetTarget(pulse, bar);
        Storyboard.SetTargetProperty(pulse, "Opacity");
        var story = new Storyboard();
        story.Children.Add(pulse);
        bar.Loaded += (_, _) => story.Begin();
        bar.Unloaded += (_, _) => story.Stop();
        return bar;
    }

    /// <summary>The card goes. Its rows leave with it, so nothing of them moves or waits behind a hidden window.</summary>
    internal void Leave()
    {
        Hide();
        _rows.Clear();
        _waited.Clear();
        // It comes back with the outline of its new rows, never with that of the old ones.
        Outline(1, 1, 0, CompanionCorners.All);
    }

    protected override void OnLaidOut() => App.Services?.GetService<AccessibilityService>()?.ApplySavedToNew(_root);

    internal override void Place()
    {
        if (!TryGetVideo(out var video, out var scale)) return;
        _scale = scale;
        var wide = video.Width / scale >= PlaybackCompanionPanel.NarrowWidth;
        var left = wide ? 32 : 16;
        var top = Math.Max((wide ? 80 : 64) * scale, TopEnd + (wide ? 12 : 4) * scale);
        var width = Math.Min(CardWidth, video.Width / scale - 2 * left);
        // The window keeps one size; its outline follows the rows.
        Move(new RectInt32(video.X + (int)Math.Round(left * scale), video.Y + (int)Math.Round(top), Math.Max(1, (int)Math.Round(width * scale)), (int)Math.Round(MaximumHeight * scale)));
    }

    private void OnLayoutUpdated(object? sender, object args)
    {
        if (_rows.Count == 0 || _frame.ActualWidth <= 0 || _frame.ActualHeight <= 0) return;
        Outline((int)Math.Round(_frame.ActualWidth * _scale), (int)Math.Ceiling(_frame.ActualHeight * _scale), (int)Math.Round(PlaybackMenuStyle.PanelRadius * _scale), CompanionCorners.All);
    }

    public override void Dispose()
    {
        _root.LayoutUpdated -= OnLayoutUpdated;
        base.Dispose();
    }
}
