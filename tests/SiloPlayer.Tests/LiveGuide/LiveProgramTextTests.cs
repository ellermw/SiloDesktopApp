using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Tv;
using SiloPlayer.Core.Services.Tv;

namespace SiloPlayer.Tests.LiveGuide;

public sealed class LiveProgramTextTests : IDisposable
{
    private static readonly DateTimeOffset T0 = TvTestClock.Start;
    private readonly IDisposable _english = AppStrings.UseForCurrentFlow(TvJson.English);
    public void Dispose() => _english.Dispose();

    [Fact]
    public void ATitleGetsItsYearOnceAndOnlyWhenThereIsOne()
    {
        Assert.Equal("The Glass Horizon (2024)", LiveProgramText.WithYear("The Glass Horizon", 2024));
        Assert.Equal("The Glass Horizon", LiveProgramText.WithYear("The Glass Horizon", null));
        Assert.Equal("The Glass Horizon", LiveProgramText.WithYear("The Glass Horizon", 0));
        Assert.Equal("Blade of Tin (1982)", LiveProgramText.WithYear("Blade of Tin (1982)", 1982));
        Assert.Equal("Blade of Tin ( 1982 ) ", LiveProgramText.WithYear("Blade of Tin ( 1982 ) ", 1982));
        // A remake named for the original's year, or a year inside the title.
        Assert.Equal("Blade of Tin (1982) (2019)", LiveProgramText.WithYear("Blade of Tin (1982)", 2019));
        Assert.Equal("2001: A Space Odyssey (1968)", LiveProgramText.WithYear("2001: A Space Odyssey", 1968));
    }

    [Fact]
    public void AnEpisodeIsKnownByItsSeriesAndTheCatalogStandsOverTheGuide()
    {
        var program = new TvProgram { Title = "Harbor", Subtitle = "Guide name", SeasonNumber = 1, EpisodeNumber = 1, Year = 1995 };
        var summary = new TvProgramSummary { Type = "episode", Title = "The Lighthouse", SeriesTitle = "Harbor of Salt", Year = 2021, SeasonNumber = 2, EpisodeNumber = 6 };
        Assert.Equal("Harbor of Salt (2021)", LiveProgramText.Heading(program, summary));
        Assert.Equal("Harbor (1995)", LiveProgramText.Heading(program, null));
        Assert.Equal("S2:E6 \u00b7 The Lighthouse", LiveProgramText.EpisodeLine(program, summary));
        Assert.Equal("S1:E1 \u00b7 Guide name", LiveProgramText.EpisodeLine(program, null));
        Assert.Equal("", LiveProgramText.EpisodeLine(new() { Title = "Film" }, new() { Type = "movie", Title = "Film" }));
    }

    private static TvOnNowItem Item(TvProgram? program, TvProgramSummary? summary = null, TvProgram? next = null)
        => new() { Channel = new() { Id = "c", Name = "C" }, Now = program == null ? null : new() { Program = program, Summary = summary }, Next = next == null ? null : new() { Program = next } };

    [Fact]
    public void ACardSaysWhatIsOnHowLongIsLeftAndWhatFollows()
    {
        var film = new TvProgram { Title = "Film", StartAt = T0.AddMinutes(-30), EndAt = T0.AddMinutes(36.5), Rating = "PG" };
        var text = LiveProgramText.Describe(Item(film, new() { Title = "Film", Genres = ["Drama", "Sea", "War"], Year = 2020 }, new() { Title = "Later" }), T0);
        Assert.Equal("Film (2020)|Drama \u00b7 Sea \u00b7 PG|37m left|Later", $"{text.Heading}|{text.SecondLine}|{text.Left}|{text.NextHeading}");
        Assert.InRange(text.Progress, 0.45, 0.46);

        // It ran out and the next read has not answered: nothing is counted down.
        text = LiveProgramText.Describe(Item(film), T0.AddMinutes(40));
        Assert.True(text.Ended);
        Assert.Null(text.Left);
        Assert.Null(text.NextHeading);

        text = LiveProgramText.Describe(Item(null, next: new() { Title = "Later" }), T0);
        Assert.Equal("Nothing is on right now|Later", $"{text.Heading}|{text.NextHeading}");
        text = LiveProgramText.Describe(Item(new() { Title = "C", Listing = "none", StartAt = T0, EndAt = T0.AddHours(1) }, next: new() { Title = "C" }), T0);
        Assert.Equal("No listings|True||", $"{text.Heading}|{text.Unlisted}|{text.NextHeading}|{text.Program}");
    }

    [Fact]
    public void TimesAreRoundedSoThatNothingSaysZero()
    {
        Assert.Equal("1h 20m", LiveProgramText.Length(T0, T0.AddMinutes(80)));
        Assert.Equal("1m", LiveProgramText.Length(T0, T0.AddSeconds(5)));
        Assert.Equal("1m", LiveProgramText.TimeLeft(T0.AddSeconds(5), T0));
        Assert.Equal("5s", LiveProgramText.TimeLeftExact(T0.AddSeconds(4.2), T0));
        Assert.Equal("2m", LiveProgramText.TimeLeftExact(T0.AddSeconds(61), T0));
        Assert.Equal("3m", LiveProgramText.AverageLength(T0, T0.AddHours(1), 18));
        Assert.Equal("12s", LiveProgramText.AverageLength(T0, T0.AddHours(1), 300));
        Assert.Equal("37m left", LiveProgramText.Left("37m"));
    }

    [Fact]
    public void AnOverviewTheServerCutEndsAtAWholeWord()
    {
        Assert.Equal("", LiveProgramText.Overview(null));
        Assert.Equal("A city that moves.", LiveProgramText.Overview("A city that moves."));
        var cut = ("In the twelfth year of his unforgettable odyssey he " + string.Concat(Enumerable.Repeat("struggles on and ", 20)))[..280].TrimEnd() + "x";
        var text = LiveProgramText.Overview(cut);
        Assert.EndsWith("\u2026", text);
        Assert.StartsWith(text[..^1], cut);
        Assert.Equal(' ', cut[text.Length - 1]);
        var whole = string.Join(' ', Enumerable.Repeat("Word", 56)) + ".";
        Assert.Equal(whole, LiveProgramText.Overview(whole));
        // A cut text that has no spaces keeps every character.
        Assert.Equal(new string('\u5b57', 280) + "\u2026", LiveProgramText.Overview(new string('\u5b57', 280)));
    }

    [Fact]
    public void AChannelThatCannotPlaySaysSoInItsLabel()
    {
        Assert.Equal("Watch 5 News", LiveProgramText.WatchLabel(LiveProgramText.ChannelName(new() { Number = "5", Name = "News" }), false));
        Assert.Equal("Watch News \u00b7 Can\u2019t be played", LiveProgramText.WatchLabel(LiveProgramText.ChannelName(new() { Name = "News" }), true));
        Assert.Equal("movie", LiveProgramText.KnownKind("movie"));
        Assert.Null(LiveProgramText.KnownKind("opera"));
    }

    [Fact]
    public void AnImageTheServerServesTakesASizeAndAnyOtherIsLeftAsItIs()
    {
        Assert.Equal("/api/v2/tv/channel-logos/c/ab?exp=1&sig=2&w=128", TvImages.Logo("/api/v2/tv/channel-logos/c/ab?exp=1&sig=2"));
        Assert.Equal("/api/v2/tv/program-images/p/ab?exp=1&w=640", TvImages.Program("/api/v2/tv/program-images/p/ab?exp=1", 348));
        Assert.Equal("/api/v2/tv/program-images/p/ab?w=1280", TvImages.Program("/api/v2/tv/program-images/p/ab", 4000));
        Assert.Equal("https://cdn.invalid/logo.webp?exp=1", TvImages.Logo("https://cdn.invalid/logo.webp?exp=1"));
        Assert.False(TvImages.IsServed("/api/v2/artwork/tv-channel-images/c/logo/w300.webp"));
        Assert.Equal("/api/v2/tv/channel-logos/c/ab", TvImages.Identity("/api/v2/tv/channel-logos/c/ab?exp=1&sig=2"));
    }
}
