namespace SiloPlayer.Core.Services;

/// <summary>Where to open a book file from the book's one saved place.</summary>
public static class EbookReaderPlace
{
    /// <summary>The server keeps a finished book at this progress or more while it is read again.</summary>
    public const double FinishedProgress = 0.9;

    /// <summary>
    /// The fraction to open at when a file cannot follow the saved location: the saved progress, or for a
    /// finished book what this visit last showed, else the start.
    /// </summary>
    public static double OpeningFraction(double savedProgress, double? shownThisVisit)
        => Math.Clamp(savedProgress < FinishedProgress ? savedProgress : shownThisVisit ?? 0, 0, 1);
}
