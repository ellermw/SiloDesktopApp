namespace SiloPlayer.Core.Services;

/// <summary>The measured parts of a top-left badge and the room it has beside the watch-status mark.</summary>
public readonly record struct TopBadgeMeasure(
    double Available, double Border, double NormalPadding, double CompactPadding, double Media, double Text,
    double NormalGap, double CompactGap, bool HasSourceChip, bool CanSplit, bool CanStack);

public enum TopBadgeForm { Single, Split, StackRating, Hidden }

public readonly record struct TopBadgeDecision(TopBadgeForm Form, bool Compact = false, double ScaleX = 1, bool Truncate = false);

/// <summary>
/// How a top-left badge gives way to the watch-status mark sharing its edge (official <c>topBadgeFit</c>, #6456):
/// normal spacing, compact spacing, glyphs condensed to 0.8, then the combined format on two pills or the rating's
/// source over its whole score, and only then a shortened or hidden badge.
/// </summary>
public static class TopBadgeFit
{
    public const double CompactPadding = 3;
    public const double CompactIconGap = 2;
    public const double MinimumCondense = .8;
    public const double MinimumRatingScale = .5;
    private const double Epsilon = .5;

    /// <summary>
    /// A badge's compact side padding and icon gap as drawn: the preset's, capped at 3 and 2, then scaled with the
    /// card like every other badge length. Fitting and drawing both use this (official <c>TopFittedBadge</c>).
    /// </summary>
    public static (double Padding, double Gap) Compact(double paddingInline, double iconGap, double scale)
        => (Math.Min(CompactPadding, paddingInline) * scale, Math.Min(CompactIconGap, iconGap) * scale);

    public static TopBadgeDecision Select(in TopBadgeMeasure badge)
    {
        if (badge.Available <= 0) return new(TopBadgeForm.Hidden);
        var limit = badge.Available + Epsilon;
        if (badge.Border + badge.NormalPadding + badge.Media + badge.NormalGap + badge.Text <= limit) return new(TopBadgeForm.Single);
        if (badge.Border + badge.CompactPadding + badge.Media + badge.CompactGap + badge.Text <= limit) return new(TopBadgeForm.Single, true);

        // Only glyphs condense; icons and uploaded images keep their shape. A source chip is text too.
        var fixedWidth = badge.Border + badge.CompactPadding + badge.CompactGap + (badge.HasSourceChip ? 0 : badge.Media);
        var scalable = badge.Text + (badge.HasSourceChip ? badge.Media : 0);
        var budget = badge.Available - 1; // a pixel of room so rounding never clips the last glyph
        if (scalable > 0 && budget > fixedWidth && fixedWidth + scalable * MinimumCondense <= budget)
            return new(TopBadgeForm.Single, true, Math.Clamp((budget - fixedWidth) / scalable, MinimumCondense, 1));

        if (badge.CanSplit) return new(TopBadgeForm.Split);
        var inner = badge.Available - badge.Border - badge.CompactPadding;
        if (badge.CanStack) return inner <= 0 ? new(TopBadgeForm.Hidden) : new(TopBadgeForm.StackRating);
        var textRoom = inner - badge.CompactGap - (badge.HasSourceChip ? 0 : badge.Media);
        return inner <= 0 || badge.Text <= 0 || textRoom <= 0
            ? new(TopBadgeForm.Hidden)
            : new(TopBadgeForm.Single, true, MinimumCondense, true);
    }

    /// <summary>The size of a stacked rating's two lines: whole down to half size, else null (no room).</summary>
    public static double? StackedRatingScale(double available, double chrome, double widestLine)
    {
        var inner = available - chrome;
        if (inner <= 0) return null;
        if (widestLine <= inner + Epsilon) return 1;
        var scale = inner / widestLine;
        return scale < MinimumRatingScale ? null : scale;
    }
}
