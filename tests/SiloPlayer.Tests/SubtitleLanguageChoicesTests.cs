using System.Text.RegularExpressions;
using SiloPlayer.Core.Services;
using Xunit;

namespace SiloPlayer.Tests;

/// <summary>
/// Official #6024 (player/utils/languageNames.ts): subtitle search, upload and labelling offer the common languages plus Serbian, Bosnian
/// and Macedonian, and a search opens on the preference's listed language.
/// </summary>
public sealed class SubtitleLanguageChoicesTests
{
    [Fact]
    public void SubtitleLanguagesAreTheCommonListPlusSerbianBosnianAndMacedonian()
    {
        Assert.Equal(39, SubtitleLanguageChoices.CommonCodes.Count);
        Assert.Equal(42, SubtitleLanguageChoices.Codes.Count);
        Assert.Equal(42, SubtitleLanguageChoices.Codes.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(SubtitleLanguageChoices.CommonCodes, SubtitleLanguageChoices.Codes.Take(39));
        Assert.Equal(new[] { "sr", "bs", "mk" }, SubtitleLanguageChoices.Codes.Skip(39));
        Assert.DoesNotContain("sr", SubtitleLanguageChoices.CommonCodes);
        Assert.Equal("Serbian", SubtitleLanguageChoices.SubtitleOnlyName("sr"));
        Assert.Equal("Bosnian", SubtitleLanguageChoices.SubtitleOnlyName("BS"));
        Assert.Equal("Macedonian", SubtitleLanguageChoices.SubtitleOnlyName("mk"));
        Assert.Null(SubtitleLanguageChoices.SubtitleOnlyName("en"));
        Assert.Null(SubtitleLanguageChoices.SubtitleOnlyName(null));
    }

    [Theory]
    // The exact tag when it is listed.
    [InlineData("en", "en")]
    [InlineData("sr", "sr")]
    [InlineData("bs", "bs")]
    [InlineData("mk", "mk")]
    [InlineData("pt-BR", "pt-BR")]
    [InlineData("pt-br", "pt-BR")]
    [InlineData("pt_PT", "pt-PT")]
    [InlineData(" fr ", "fr")]
    // Else its base language.
    [InlineData("fr-CA", "fr")]
    [InlineData("sr-Latn", "sr")]
    [InlineData("zh-Hant", "zh")]
    [InlineData("en-GB", "en")]
    [InlineData("deu", "de")]
    // Bokmål and Nynorsk open on the listed Norwegian.
    [InlineData("nb", "no")]
    [InlineData("nn-NO", "no")]
    [InlineData("no", "no")]
    // Else English.
    [InlineData(null, "en")]
    [InlineData("", "en")]
    [InlineData("   ", "en")]
    [InlineData("xx", "en")]
    [InlineData("is", "en")]
    public void ASearchOpensOnThePreferencesListedLanguage(string? preferred, string expected) =>
        Assert.Equal(expected, SubtitleLanguageChoices.SearchDefault(preferred));

    [Fact]
    public void TheSubtitleDialogsTwoPickersListExactlyTheSubtitleLanguagesAndOpenOnTheSharedRule()
    {
        var controls = Path.Combine(TestRepository.Root, "src", "SiloPlayer", "Controls");
        var xaml = File.ReadAllText(Path.Combine(controls, "SubtitleSearchDialog.xaml"));
        foreach (var picker in new[] { "UploadLanguageComboBox", "LanguageComboBox" })
        {
            var start = xaml.IndexOf("x:Name=\"" + picker + "\"", StringComparison.Ordinal);
            Assert.True(start >= 0, picker);
            var body = xaml[start..xaml.IndexOf("</ComboBox>", start, StringComparison.Ordinal)];
            var codes = Regex.Matches(body, "<ComboBoxItem Content=\"[^\"]+\" Tag=\"([^\"]+)\"").Select(match => match.Groups[1].Value).ToArray();
            Assert.Equal(SubtitleLanguageChoices.Codes.Order(StringComparer.Ordinal), codes.Order(StringComparer.Ordinal));
            Assert.Single(Regex.Matches(body, "IsSelected=\"True\""));
            Assert.Contains("<ComboBoxItem Content=\"English\" Tag=\"en\" IsSelected=\"True\" />", body);
        }

        var code = File.ReadAllText(Path.Combine(controls, "SubtitleSearchDialog.xaml.cs"));
        Assert.Contains("SubtitleLanguageChoices.SearchDefault(defaultLanguage)", code);
        // The player hands the dialog the viewer's subtitle language for the title, not the first listed track's language.
        var player = File.ReadAllText(Path.Combine(TestRepository.Root, "src", "SiloPlayer", "Services", "PlayerService.cs"));
        var open = player[player.IndexOf("new SiloPlayer.Controls.SubtitleSearchDialog(_activeAuthority", StringComparison.Ordinal)..];
        var before = player[..player.IndexOf("new SiloPlayer.Controls.SubtitleSearchDialog(_activeAuthority", StringComparison.Ordinal)];
        Assert.StartsWith("new SiloPlayer.Controls.SubtitleSearchDialog(_activeAuthority, session.MediaFileId, preferredLanguage)", open);
        Assert.Contains("var preferredLanguage = _playbackManager?.WatchDetail?.EffectiveSubtitleLanguage;", before[^1200..]);
    }
}
