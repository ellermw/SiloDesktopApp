using System.Text.Json.Nodes;
using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>A rectangle of the preview.</summary>
public readonly record struct AdminTvPreviewBox(double X, double Y, double Width, double Height);

/// <summary>The on-screen logo of a virtual channel: what it can be set to, and where the preview draws it (WebUI <c>onScreenLogo.ts</c>, <c>OnScreenLogo.tsx</c>).</summary>
public static class AdminTvScreenLogo
{
    public const int WidthMin = 4, WidthMax = 20, OpacityMin = 10, OpacityMax = 100, OpacityStep = 5, MarginMax = 20;

    /// <summary>What a logo that was never set reads as: off, with nothing chosen to keep.</summary>
    public static AdminTvOnScreenLogo Unset { get; } = new() { Enabled = false };

    public static IReadOnlyList<string> Corners { get; } = ["top_left", "top_right", "bottom_left", "bottom_right"];
    public static IReadOnlyList<string> Anchors { get; } = ["picture", "screen"];
    public static IReadOnlyList<string> Styles { get; } = ["color", "white"];
    /// <summary>The shapes the preview can show a picture in: what a corner of the picture means depends on it.</summary>
    public static IReadOnlyList<(string Name, double Aspect)> Shapes { get; } = [("16:9", 16d / 9), ("2.39:1", 2.39), ("4:3", 4d / 3)];

    private static readonly int[] Every = [0, 300, 600, 900, 1800, 3600];
    private static readonly int[] Show = [10, 20, 30, 60, 120, 300, 480];

    public static bool IsLeft(AdminTvOnScreenLogo logo) => logo.Corner.EndsWith("left", StringComparison.Ordinal);
    public static bool IsTop(AdminTvOnScreenLogo logo) => logo.Corner.StartsWith("top", StringComparison.Ordinal);

    /// <summary>How often it can show, with the stored amount among them.</summary>
    public static IReadOnlyList<int> EveryChoices(AdminTvOnScreenLogo logo) => [.. Every.Append(logo.EverySeconds).Distinct().Order()];

    /// <summary>How long it can show, with the stored amount among them: always shorter than its period.</summary>
    public static IReadOnlyList<int> ShowChoices(AdminTvOnScreenLogo logo) =>
        [.. Show.Append(logo.ShowSeconds).Distinct().Order().Where(seconds => seconds < logo.EverySeconds)];

    /// <summary>Another period. A showing is shorter than its period, or the server refuses both.</summary>
    public static AdminTvOnScreenLogo WithEvery(AdminTvOnScreenLogo logo, int seconds) => logo with
    {
        EverySeconds = seconds,
        ShowSeconds = seconds > 0 && logo.ShowSeconds >= seconds ? Unset.ShowSeconds : logo.ShowSeconds,
    };

    /// <summary>An opaque logo that never leaves is the one a screen can keep a trace of.</summary>
    public static bool RisksBurnIn(AdminTvOnScreenLogo logo) => logo is { Enabled: true, EverySeconds: 0, OpacityPercent: > 50 };

    /// <summary>Where a picture of this shape is in a frame: as large as fits, in the middle.</summary>
    public static AdminTvPreviewBox Picture(double width, double height, double aspect)
    {
        var (w, h) = (Math.Min(width, height * aspect), Math.Min(height, width / aspect));
        return new((width - w) / 2, (height - h) / 2, w, h);
    }

    /// <summary>
    /// The square the logo is fitted into, aligned to its corner, in a frame that shows a picture of this shape. Its side and both distances are
    /// percents of the width of the picture, or of the whole frame when the logo is fixed on the screen.
    /// </summary>
    public static AdminTvPreviewBox Place(AdminTvOnScreenLogo logo, double width, double height, double aspect)
    {
        var inside = logo.Anchor == "screen" ? new AdminTvPreviewBox(0, 0, width, height) : Picture(width, height, aspect);
        var part = inside.Width / 100;
        var (side, x, y) = (logo.WidthPercent * part, logo.MarginXPercent * part, logo.MarginYPercent * part);
        return new(IsLeft(logo) ? inside.X + x : inside.X + inside.Width - x - side, IsTop(logo) ? inside.Y + y : inside.Y + inside.Height - y - side, side, side);
    }

    public static JsonObject ToJson(AdminTvOnScreenLogo logo) => new()
    {
        ["enabled"] = logo.Enabled, ["corner"] = logo.Corner, ["anchor"] = logo.Anchor, ["style"] = logo.Style, ["width_percent"] = logo.WidthPercent,
        ["margin_x_percent"] = logo.MarginXPercent, ["margin_y_percent"] = logo.MarginYPercent, ["opacity_percent"] = logo.OpacityPercent,
        ["every_seconds"] = logo.EverySeconds, ["show_seconds"] = logo.ShowSeconds, ["avoid_credits"] = logo.AvoidCredits, ["show_on_tune"] = logo.ShowOnTune,
    };
}
