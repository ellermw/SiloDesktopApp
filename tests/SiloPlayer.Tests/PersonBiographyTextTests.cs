using SiloPlayer.Helpers;

namespace SiloPlayer.Tests;

// Official #5505/#5548: the person bio is trimmed and rendered white-space: pre-line.
public sealed class PersonBiographyTextTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \r\n\t \n ")]
    public void WhitespaceOnlyBioRendersNothing(string? bio)
        => Assert.Empty(PersonBiographyText.Lines(bio));

    [Fact]
    public void KeepsLineAndParagraphBreaksAndCollapsesSpaces()
    {
        var lines = PersonBiographyText.Lines("\r\n  First  line\t\tcontinues \r\nSecond line\r\n\r\n\n  Next paragraph\f here.  \n");

        Assert.Equal(new[] { "First line continues", "Second line", "", "", "Next paragraph here." }, lines);
    }

    [Fact]
    public void KeepsNonbreakingSpacesAndEachDirectionalParagraph()
    {
        var lines = PersonBiographyText.Lines("A\u00A0\u00A0B\n\u0633\u064A\u0631\u0629 \u0630\u0627\u062A\u064A\u0629.\rEnglish again.");

        Assert.Equal(new[] { "A\u00A0\u00A0B", "\u0633\u064A\u0631\u0629 \u0630\u0627\u062A\u064A\u0629.", "English again." }, lines);
    }
}
