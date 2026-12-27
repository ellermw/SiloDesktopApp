using System.Text.RegularExpressions;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;
using P = SiloPlayer.Core.Services.Admin.AdminTvSourceChannelsPresentation;

namespace SiloPlayer.Tests;

/// <summary>The words of a source's channels.</summary>
public sealed partial class AdminTvSourceChannelsPresentationTests
{
    [Fact]
    public void AnUnlistedChannelSaysWhenItIsRemovedExceptWhileItsSourceIsOff()
    {
        AdminTvSourceChannel Gone(long? seconds) => new() { Present = false, RemovalInSeconds = seconds };
        Assert.Null(P.GoneText(new(), true));
        Assert.Equal("Unlisted", P.GoneText(Gone(null), true));
        Assert.Equal("Unlisted (due for removal)", P.GoneText(Gone(0), true));
        Assert.Equal("Unlisted (removes in 1 day)", P.GoneText(Gone(86_400), true));
        Assert.Equal("Unlisted (removes in 2 days)", P.GoneText(Gone(86_401), true));
        Assert.Equal("Unlisted (kept while source is disabled)", P.GoneText(Gone(86_401), false));
    }

    [Fact]
    public void AnUnplayableChannelNamesItsFormatsAndSinceWhen()
    {
        Assert.Null(P.UnplayableText(new() { VideoCodec = "hevc" }));
        var channel = new AdminTvSourceChannel { UnsupportedReason = "unsupported_source", VideoCodec = "mpeg2video", AudioCodec = "vorbis" };
        Assert.Equal(("Video MPEG-2, audio VORBIS", "Marked unplayable by source."), P.UnplayableText(channel));
        var since = P.UnplayableText(channel with { VideoCodec = null, UnsupportedSince = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero) })!.Value;
        Assert.StartsWith("Video \u2014, audio", since.Codecs);
        Assert.StartsWith("Marked unplayable Dec", since.When);
        Assert.EndsWith("Retries after 24 hours or when the source updates it.", since.When);
    }

    [Theory]
    [InlineData("override", "Manual")]
    [InlineData("guide_id", "Matched by guide ID")]
    [InlineData("name", "Matched by name")]
    [InlineData("shared_guide_id", "Shared guide ID")]
    [InlineData("off", "No guide")]
    [InlineData("something_new", "No match")]
    public void AMatchThisAppDoesNotKnowIsNoMatch(string match, string text)
    {
        Assert.Equal(text, P.MatchText(match));
        Assert.Equal(match == "shared_guide_id", P.MatchReason(match) != null);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData(" 5 ", false)]
    [InlineData("5.1", false)]
    [InlineData("5-2", false)]
    [InlineData("A5", false)]
    [InlineData("A6", true)]
    [InlineData("5.", true)]
    [InlineData("5.1.2", true)]
    public void ANumberIsDigitsWithOneMorePartUnlessTheChannelHasIt(string text, bool bad) => Assert.Equal(bad, P.IsBadNumber(text, "A5", null));

    [Fact]
    public void AHeldGuideIsSaidWithItsNumbers()
    {
        Assert.Contains("(3 of 200 channels and 12 of 9,000 programs)", P.HeldText(new() { Code = "shrank", From = 200, To = 3, FromPrograms = 9000, ToPrograms = 12 }));
        Assert.StartsWith("Latest guide contains no current", P.HeldText(new() { Code = "expired" }));
    }

    [Fact]
    public void TheMenusOfTheEditorOfferWhatTheChannelHas()
    {
        Assert.Equal([0L, 900, 1800, 3600, 7200, 14400], P.PlaceholderChoices(900));
        Assert.Equal(["Show nothing", "15-minute slots", "30-minute slots", "1-hour slots", "2-hour slots", "4-hour slots"], P.PlaceholderChoices(900).Select(P.PlaceholderText));
        Assert.Equal(["Automatic", "Movie", "Series", "Sports", "News", "Kids", "Music", "Documentary", "Shopping", "No type"], P.ProgramKinds.Select(P.KindText));
        Assert.Equal(["none", "", ""], new[] { "none", "cartoons", null }.Select(P.KnownKind));
        Assert.Equal("1,200 channels \u00B7 30 enabled \u00B7 4 with guide", P.Summary(new() { ChannelCount = 1200, EnabledCount = 30, MappedCount = 4 }));
    }

    /// <summary>Every message is written out, and none of them twice: what the Channels page says too is said from its table.</summary>
    [Fact]
    public void EveryMessageIsKnownOnce()
    {
        Assert.All(AdminTvSourceChannelsText.Keys, key => Assert.NotEqual("", AdminTvSourceChannelsText.T(key)));
        Assert.Empty(AdminTvSourceChannelsText.Keys.Intersect(AdminTvChannelsText.Keys));
        var known = AdminTvSourceChannelsText.Keys.Concat(AdminTvChannelsText.Keys).ToHashSet();
        var folder = Path.Combine(TestRepository.Root, "src", "SiloPlayer.Core", "Services", "Admin");
        var files = Directory.EnumerateFiles(folder, "AdminTvSourceC*.cs").Concat(Directory.EnumerateFiles(folder, "AdminTvGuide*.cs"))
            // The pages of the sources have a table of their own.
            .Where(file => !Path.GetFileName(file).StartsWith("AdminTvGuideSource", StringComparison.Ordinal)).ToArray();
        var said = files.SelectMany(file => Said().Matches(File.ReadAllText(file))).Select(match => match.Groups[1].Value).Distinct().ToArray();
        Assert.True(said.Length > 40);
        Assert.All(said, key => Assert.Contains(key, known));
    }

    [GeneratedRegex("""(?:T|Counted)\([^"()]*"((?:live|channels|collections|common)\.[A-Za-z0-9.]*[A-Za-z0-9])"[,)]""")]
    private static partial Regex Said();
}
