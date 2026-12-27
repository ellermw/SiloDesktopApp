namespace SiloPlayer.Core.Services.Tv;

/// <summary>A span of time in Unix milliseconds, half open.</summary>
public readonly record struct GuideSpan(long FromMs, long ToMs)
{
    public bool Contains(long ms) => ms >= FromMs && ms < ToMs;
}

/// <summary>An inclusive run of numbers: rows, blocks or stretches.</summary>
public readonly record struct GuideRange(int From, int To)
{
    public bool Contains(int number) => number >= From && number <= To;
}

/// <summary>
/// The time the Full Guide's lanes are laid out over (WebUI <c>lib/tv/guideTimeline.ts</c>), fixed when the guide opens:
/// nothing in it may move under the viewer. It is read in stretches of six hours, the longest one request may span; stretch
/// <c>n</c> starts <c>n</c> stretches after <see cref="AnchorMs"/>. <see cref="MinMs"/> and <see cref="MaxMs"/> are the
/// first and last instants the server keeps, on a half hour, and the stretches at the two ends are cut there. Instants are
/// the server's.
/// </summary>
public sealed record GuideFrame(long AnchorMs, long MinMs, long MaxMs)
{
    private const long Minute = 60_000, Hour = 60 * Minute;
    /// <summary>The guide starts on a half hour, so its ruler reads :00 and :30.</summary>
    public const long StepMs = 30 * Minute;
    /// <summary>How far Earlier and Later move the view.</summary>
    public const long ShiftMs = 3 * Hour;
    /// <summary>The longest window one guide request may span.</summary>
    public const long StretchMs = 6 * Hour;
    private const long PastMs = 48 * Hour, FutureMs = 14 * 24 * Hour;
    // A stretch is read once what is on screen comes this close to it: sooner ahead, where a guide is mostly scrolled.
    private const long NeedAheadMs = Hour, NeedBehindMs = 30 * Minute;
    // One that was read is drawn until what is on screen is this far from it. Wider than the distance it is read at, so going
    // back and forth near its edge does not drop it and join it again.
    private const long KeepMs = 3 * Hour;

    /// <summary>
    /// The frame of a guide opened at <paramref name="now"/>. The first stretch starts far enough before where the guide opens
    /// that the one before it is not needed yet, so a screen whose lanes show up to four hours opens on one stretch.
    /// </summary>
    public static GuideFrame At(DateTimeOffset now)
    {
        var nowMs = now.ToUnixTimeMilliseconds();
        return new(Clamp(StepStart(nowMs) - 2 * StepMs, nowMs), Clamp(long.MinValue, nowMs), Clamp(long.MaxValue, nowMs) + StretchMs);
    }

    /// <summary>The half hour that holds <paramref name="ms"/>.</summary>
    public static long StepStart(long ms) => Floor(ms, StepMs) * StepMs;

    /// <summary>Keeps the start of a six hour window inside what the server holds around <paramref name="nowMs"/>.</summary>
    public static long Clamp(long startMs, long nowMs)
        => Math.Clamp(startMs, StepStart(nowMs - PastMs), StepStart(nowMs + FutureMs - StretchMs) - StepMs);

    /// <summary>The stretch that holds <paramref name="ms"/>, kept inside what the server keeps.</summary>
    public int StretchAt(long ms) => (int)Floor(Math.Clamp(ms, MinMs, MaxMs - 1) - AnchorMs, StretchMs);

    /// <summary>The time a stretch covers. Empty for one past the ends.</summary>
    public GuideSpan SpanOf(int stretch)
    {
        var from = AnchorMs + stretch * StretchMs;
        return new(Math.Max(from, MinMs), Math.Min(from + StretchMs, MaxMs));
    }

    /// <summary>The stretches on screen.</summary>
    public GuideRange Shown(GuideSpan view) => Around(view, 0, 0);

    /// <summary>The stretches to have for <paramref name="view"/>: those on screen and those it is close to.</summary>
    public GuideRange Needed(GuideSpan view) => Around(view, NeedBehindMs, NeedAheadMs);

    /// <summary>The stretches drawn for <paramref name="view"/> once they are read.</summary>
    public GuideRange Kept(GuideSpan view) => Around(view, KeepMs, KeepMs);

    private GuideRange Around(GuideSpan view, long behind, long ahead)
    {
        var from = StretchAt(view.FromMs - behind);
        return new(from, Math.Max(from, StretchAt(Math.Max(view.FromMs, view.ToMs + ahead - 1))));
    }

    private static long Floor(long value, long by) => value / by - (value % by < 0 ? 1 : 0);
}
