namespace SiloPlayer.Core.Services.Tv;

/// <summary>
/// How the guide's lanes are drawn (WebUI <c>guideScale.ts</c>): the channel column's width, how far time runs to a pixel, and how
/// far before now the grid opens. At desktop width the column starts at this width and the viewer may change it; a narrow
/// window has the width its layout was made for.
/// </summary>
public readonly record struct GuideScale(double ColumnWidth, double PixelsPerMs, long NowLeadMs)
{
    private const double Minute = 60_000;

    /// <param name="wide">The window is at least 640 pixels wide.</param>
    public static GuideScale Of(bool wide, bool compact)
        => wide ? new(GuideColumn.Default, 5 / Minute, 30 * 60_000) : new(compact ? 136 : 104, 4 / Minute, 15 * 60_000);

    public double Pixels(long ms) => ms * PixelsPerMs;
    public long Milliseconds(double pixels) => (long)Math.Round(pixels / PixelsPerMs);
}

/// <summary>The guide's channel column at desktop width (WebUI <c>lib/tv/guideColumn.ts</c>). The choice is kept in <c>AppSettings.LiveGuideColumnWidth</c>.</summary>
public static class GuideColumn
{
    /// <summary>Room for a tile, a five-figure number and some twenty letters of a name.</summary>
    public const int Default = 304;
    public const int Min = 168, Max = 480, Step = 16;
    /// <summary>The lanes keep at least this much of the grid, whatever width was chosen on a wider screen.</summary>
    public const int MinLanes = 240;

    /// <summary>The widest the column may be in a grid this wide; its own limit for one that has not been measured.</summary>
    public static int MaxIn(double gridWidth) => gridWidth > 0 ? (int)Math.Clamp(Math.Floor(gridWidth - MinLanes), Min, Max) : Max;

    /// <summary>A width inside the column's limits. What is no number is the usual width.</summary>
    public static int Clamp(double width, int max = Max) => double.IsFinite(width) ? (int)Math.Round(Math.Clamp(width, Min, max), MidpointRounding.AwayFromZero) : Default;

    /// <summary>The width drawn: the one chosen, held to what this grid has room for. The choice itself stays.</summary>
    public static int In(double gridWidth, int? chosen) => Math.Min(Clamp(chosen ?? Default), MaxIn(gridWidth));
}
