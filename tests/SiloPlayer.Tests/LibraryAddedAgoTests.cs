using SiloPlayer.Core.Localization;

namespace SiloPlayer.Tests;

/// <summary>Official lib/timeAgo.ts: the wording and limits of a card's date-added line.</summary>
public sealed class LibraryAddedAgoTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(-30, "Added just now")]
    [InlineData(59, "Added just now")]
    [InlineData(60, "Added 1 minute ago")]
    [InlineData(239, "Added 3 minutes ago")]
    [InlineData(3599, "Added 59 minutes ago")]
    [InlineData(3600, "Added 1 hour ago")]
    [InlineData(86399, "Added 23 hours ago")]
    [InlineData(86400, "Added 1 day ago")]
    [InlineData(2678399, "Added 30 days ago")]
    [InlineData(2678400, null)]
    public void CountsUpAndStopsAfterThirtyDays(int seconds, string? expected)
    {
        using var english = AppStrings.UseForCurrentFlow(LocaleService.Shared.Create(AppLocaleResolution.Resolve("en", ["en-US"], "en-US")));
        Assert.Equal(expected, AddedAgoText.Format(Now.AddSeconds(-seconds).ToString("O"), Now));
    }

    [Theory] [InlineData(null)] [InlineData("")] [InlineData("not a date")]
    public void AMissingDateHasNoLine(string? addedAt) => Assert.Null(AddedAgoText.Format(addedAt, Now));

    [Fact]
    public void FollowsTheInterfaceLanguage()
    {
        string? In(string language)
        {
            using var scope = AppStrings.UseForCurrentFlow(LocaleService.Shared.Create(AppLocaleResolution.Resolve(language, ["en-US"], "en-US")));
            return AddedAgoText.Format(Now.AddMinutes(-3).ToString("O"), Now);
        }
        Assert.Contains("vor 3 Minuten", In("de"));
        Assert.Equal("Added 3 minutes ago", In("en"));
        Assert.Contains("3", In("ar")); // Latin digits, as every other message in the Arabic interface.
    }
}
