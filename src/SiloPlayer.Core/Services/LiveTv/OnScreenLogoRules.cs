using SiloPlayer.Core.Models.LiveTv;
using SiloPlayer.Core.Models.Playback;

namespace SiloPlayer.Core.Services.LiveTv;

/// <summary>Seconds of a file during which the logo stays off.</summary>
public readonly record struct LogoQuietSpan(double Start, double End);

/// <summary>
/// When a channel's on-screen logo is up, and the small moves that spare the screen; the WebUI's
/// <c>onScreenLogo.ts</c>.
/// </summary>
public static class OnScreenLogoRules
{
    /// <summary>The logo moves to its next place this often, by the device's clock.</summary>
    public const long ShiftSeconds = 180;

    private static readonly (int X, int Y)[] Shifts =
        [(0, 0), (1, 0), (1, 1), (0, 1), (-1, 1), (-1, 0), (-1, -1), (0, -1), (1, -1)];

    /// <summary>It is on and says where and how to stand in words that are known here. Anything else draws nothing.</summary>
    public static bool CanDraw(TvPlayOnScreenLogo logo) => logo.Enabled
        && logo.WidthPercent is >= 1 and <= 100 && logo.OpacityPercent is > 0 and <= 100
        && logo.MarginXPercent is >= 0 and <= 100 && logo.MarginYPercent is >= 0 and <= 100
        && double.IsFinite(logo.EverySeconds) && logo.EverySeconds >= 0
        && double.IsFinite(logo.ShowSeconds) && logo.ShowSeconds >= 0
        && logo.Corner is "top_left" or "top_right" or "bottom_left" or "bottom_right"
        && logo.Anchor is "picture" or "screen"
        && logo.Style is "color" or "white";

    /// <summary>
    /// The marked ranges of a file, in order of their start: the list of every occurrence where the server
    /// sends one, else the single ranges older servers name.
    /// </summary>
    public static IReadOnlyList<LogoQuietSpan> MarkedSpans(FileVersion? version)
    {
        if (version == null) return [];
        var spans = version.MarkerSegments is { } segments
            ? segments.Where(segment => segment != null).Select(segment => new LogoQuietSpan(segment.StartSeconds, segment.EndSeconds))
            : new[] { version.Intro, version.Recap, version.Credits, version.Preview }
                .Where(range => range != null).Select(range => new LogoQuietSpan(range!.Start, range.End));
        return [.. spans
            .Where(span => double.IsFinite(span.Start) && double.IsFinite(span.End) && span.Start >= 0 && span.End > span.Start)
            .OrderBy(span => span.Start).ThenBy(span => span.End)];
    }

    /// <summary>The spans a logo set to avoid credits stays off for.</summary>
    public static IReadOnlyList<LogoQuietSpan> QuietSpans(TvPlayOnScreenLogo logo, IReadOnlyList<LogoQuietSpan> marked)
        => logo.AvoidCredits ? marked : [];

    public static bool InQuietSpan(double position, IReadOnlyList<LogoQuietSpan> quiet)
        => quiet.Any(span => span.Start <= position && position < span.End);

    // The first moment from "at" on that is in no quiet span. "quiet" is ordered by start.
    private static double AfterQuiet(double at, IReadOnlyList<LogoQuietSpan> quiet)
    {
        foreach (var span in quiet)
            if (span.Start <= at && at < span.End) at = span.End;
        return at;
    }

    /// <summary>
    /// Whether the logo is up at <paramref name="position"/>, in seconds of the program. It follows from the
    /// position alone: every viewer sees the logo over the same pictures. Each period of
    /// <c>every_seconds</c> has one showing, due at its start; one due in a quiet span comes up when that
    /// ends, unless its period is over by then, and a quiet span that begins during a showing takes it off.
    /// </summary>
    public static bool IsUp(TvPlayOnScreenLogo logo, double position, IReadOnlyList<LogoQuietSpan> quiet)
    {
        if (!logo.Enabled || !(position >= 0)) return false;
        if (InQuietSpan(position, quiet)) return false;
        if (logo.EverySeconds <= 0) return true;
        var due = Math.Floor(position / logo.EverySeconds) * logo.EverySeconds;
        var start = AfterQuiet(due, quiet);
        return position >= start && position < start + logo.ShowSeconds
            && !quiet.Any(span => span.Start > start && span.Start <= position);
    }

    /// <summary>
    /// Where the logo sits around its place at <paramref name="seconds"/> of the device's clock: a step of
    /// -1, 0 or 1 each way. Not by the position in the program, which starts over with each one.
    /// </summary>
    public static (int X, int Y) Shift(long seconds) => Shifts[(int)(Math.Max(0, seconds) / ShiftSeconds % Shifts.Length)];
}
