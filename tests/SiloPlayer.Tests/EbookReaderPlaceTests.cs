using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

/// <summary>Opening a book's other file keeps the saved place (official #7015).</summary>
public sealed class EbookReaderPlaceTests
{
    [Theory]
    [InlineData(0.4, null, 0.4)]
    [InlineData(0.4, 0.7, 0.4)]
    [InlineData(0.0, 0.7, 0.0)]
    [InlineData(0.899, null, 0.899)]
    // A finished book keeps this value while it is read again.
    [InlineData(0.9, null, 0.0)]
    [InlineData(1.0, 0.25, 0.25)]
    [InlineData(1.5, null, 0.0)]
    [InlineData(-0.5, null, 0.0)]
    public void OpensAtTheSavedFractionUntilTheBookIsFinished(double saved, double? shown, double expected)
        => Assert.Equal(expected, EbookReaderPlace.OpeningFraction(saved, shown), 6);
}
