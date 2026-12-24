using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Controls;

/// <summary>A passive poster status corner; it does not own watched actions.</summary>
public sealed class CardWatchStatusIndicator : UserControl
{
    private readonly Border _circle = new();
    private (string? Name, WatchStatusMetrics Metrics, double EdgeInset, double BorderInset)? _shown;
    public double ReservedWidth { get; private set; }
    /// <summary>How far down the shown mark reaches from the artwork's top, its text-scaled size and inset included.</summary>
    public double BottomEdge => Visibility == Visibility.Visible ? Margin.Top + Height : 0;
    /// <summary>
    /// The watched check is black on the emerald circle: white on that green is 2.5:1, below the 3:1 a graphic needs, and black is 8.5:1
    /// (official CardWatchStatus, #5080). The remaining-episodes count stays white on its dark circle.
    /// </summary>
    internal static readonly Windows.UI.Color PlayedForeground = Microsoft.UI.Colors.Black;
    internal static readonly Windows.UI.Color CountForeground = Microsoft.UI.Colors.White;

    private readonly TextBlock _text = new()
    {
        Foreground = new SolidColorBrush(CountForeground),
        FontWeight = Microsoft.UI.Text.FontWeights.Bold,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
    };

    public CardWatchStatusIndicator()
    {
        // The implicit style's font only arrives in the tree; cards measure the mark before that, so name it here.
        if (Application.Current.Resources.TryGetValue("ThemeFontFamily", out var font) && font is FontFamily family) _text.FontFamily = family;
        IsHitTestVisible = false;
        HorizontalAlignment = HorizontalAlignment.Right;
        VerticalAlignment = VerticalAlignment.Top;
        Visibility = Visibility.Collapsed;
        _circle.Child = _text;
        Content = _circle;
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Content);
        Loaded += (_, _) => { Observe(true); Refresh(); };
        // WinUI can deliver a queued Unloaded after the card is back in the tree.
        Unloaded += (_, _) => { if (!IsLoaded) Observe(false); };
    }

    private (UserState? State, CardOverlayGeometry Geometry, double BorderInset, bool ShowUnstarted)? _asked;
    private SiloPlayer.Services.AccessibilityService? _textSizes;
    /// <summary>Raised when a text-size change altered the mark, so its card reserves room for it again.</summary>
    internal event Action? Resized;

    private void Observe(bool attached)
    {
        if (_textSizes != null) _textSizes.TextScaleChanged -= TextScaleChanged;
        _textSizes = attached ? App.Services?.GetService<SiloPlayer.Services.AccessibilityService>() : null;
        if (_textSizes != null) _textSizes.TextScaleChanged += TextScaleChanged;
    }

    // Queued: the page's typography is applied after the announcement.
    private void TextScaleChanged() => DispatcherQueue.TryEnqueue(Refresh);

    private void Refresh()
    {
        if (_asked is not { } asked) return;
        var before = _shown;
        Update(asked.State, asked.Geometry, asked.BorderInset, asked.ShowUnstarted);
        if (before != _shown) Resized?.Invoke();
    }

    public void Update(UserState? state, CardOverlayGeometry geometry, double borderInset = 1, bool showUnstarted = false)
    {
        _asked = (state, geometry, borderInset, showUnstarted);
        // A wide card shows only the watched check, never an episode count (official CardWatchStatus, #6456).
        if (geometry.Wide && state?.Played != true) state = null;
        var accessibility = App.Services?.GetService<SiloPlayer.Services.AccessibilityService>();
        var metrics = geometry.WatchStatus(accessibility?.TextScaleFactor ?? 1);
        var name = CardWatchStatus.AccessibleName(state, showUnstarted);
        var presentation = (name, metrics, geometry.EdgeInset, borderInset);
        if (_shown == presentation) return;
        var updateName = _shown?.Name != name;
        _shown = presentation;
        Visibility = name is null ? Visibility.Collapsed : Visibility.Visible;
        var remaining = CardWatchStatus.RemainingEpisodes(state, showUnstarted);
        if (updateName)
            MediaItemCardActions.BindText(this, "Name", element => AutomationProperties.SetName(element,
                remaining is { } left ? AppStrings.Get("web.common.overlays.episodesLeft",
                    new Dictionary<string, object?> { ["count"] = left, ["count_text"] = left.ToString("N0", AppStrings.FormatCulture) })
                : name is null ? "" : AppStrings.Get("web.common.overlays.watched")));
        var played = state?.Played == true;
        var height = played ? metrics.CheckDiameter : metrics.CountHeight;
        MinWidth = Height = height;
        _circle.Width = played ? height : double.NaN;
        _circle.CornerRadius = new CornerRadius(height / 2);
        // Whole pixels, so the pill is drawn exactly as wide as it is reserved.
        var side = played ? 0 : Math.Round(.4 * metrics.FontSize * metrics.TextFactor);
        _circle.Padding = new Thickness(side, 0, side, 0);
        _circle.BorderThickness = new Thickness(1);
        _circle.BorderBrush = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(played ? (byte)89 : (byte)51, 255, 255, 255));
        _circle.Background = new SolidColorBrush(played
            ? Microsoft.UI.ColorHelper.FromArgb(255, 16, 185, 129)
            : Microsoft.UI.ColorHelper.FromArgb(166, 0, 0, 0));
        _text.Foreground = new SolidColorBrush(played ? PlayedForeground : CountForeground);
        _text.Text = played ? "\u2713" : remaining?.ToString() ?? "";
        // The tick is 70% of the disc, which already grew with the text size; the digits grow with it here.
        var size = played ? .7 * height / metrics.TextFactor : metrics.FontSize;
        var line = Math.Ceiling(size * 1.25);
        _text.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        if (accessibility is null) { _text.FontSize = size; _text.LineHeight = line; }
        else accessibility.SetLayoutTextSize(_text, size, line);
        _text.Measure(new Windows.Foundation.Size(double.PositiveInfinity, height));
        var width = played ? height : Math.Max(height, _text.DesiredSize.Width + _circle.Padding.Left + _circle.Padding.Right + 2);
        var corner = borderInset + metrics.Inset;
        var artwork = geometry.Wide ? geometry.WideWidth : geometry.Scale * CardOverlayGeometry.PosterReferenceWidth;
        var left = Math.Min(corner, artwork + 2 * borderInset - corner - width);
        Margin = new Thickness(left, corner, corner, corner);
        // Too wide for its card, the mark stays against the right and the artwork's edge cuts it, as the web's
        // overlay layer does; its digits never shrink.
        Clip = left < 0 ? new RectangleGeometry { Rect = new(-left, 0, Math.Max(0, width + left), height) } : null;
        // Callers leave "two corner insets plus this" free beside the badges; the mark has its own inset.
        ReservedWidth = Math.Ceiling(width + metrics.Inset - geometry.EdgeInset);
    }
}
