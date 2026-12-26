using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;
using P = SiloPlayer.Core.Services.Admin.AdminTvChannelsPresentation;

namespace SiloPlayer.Tests;

/// <summary>What the rows and the notices of the Channels page say (WebUI <c>channelListColumns.test.tsx</c>).</summary>
public sealed class AdminTvChannelsPresentationTests
{
    private static readonly AdminTvListSettings AllOn = new() { Enabled = true, LiveEnabled = true };
    private static readonly JsonElement Rule = JsonDocument.Parse("""{"ordering":"shuffle"}""").RootElement.Clone();
    private static AdminTvListChannel Scheduled(AdminTvListSchedule? schedule = null) => new() { Id = "s1", Name = "Movie Night", Enabled = true, ScheduleRule = Rule, Schedule = schedule ?? new() };
    private static AdminTvListChannel Live(bool present = true, bool sourceOn = true, string? group = null) => new()
    {
        Id = "l1", Name = "World News", Enabled = true, Live = new() { Present = present, SourceGroup = group, Source = new() { Id = "src-1", Name = "Made-up list", Enabled = sourceOn } },
    };

    [Fact]
    public void TypeSaysTheSourceOfALiveChannelAndItsGroupUnderIt()
    {
        Assert.Equal(new AdminTvChannelType(true, "Live", "Made-up list", null, "Live \u00B7 Made-up list"), P.Type(Live()));
        Assert.Equal(new AdminTvChannelType(true, "Live", "Made-up list", "US | News", "Live \u00B7 Made-up list \u00B7 US | News"), P.Type(Live(group: "US | News")));
    }

    [Fact]
    public void TypeSaysHowFarAScheduleReachesOrWhyItDoesNot()
    {
        Assert.Equal("No schedule configured", P.Type(Scheduled() with { ScheduleRule = null }).Fact);
        var notBuilt = P.Type(Scheduled());
        Assert.Equal(("Virtual", "Schedule not built yet"), (notBuilt.Kind, notBuilt.Fact));

        var built = P.Type(Scheduled(new() { BuiltAt = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero), CandidateCount = 40, HorizonAt = new(2027, 1, 3, 12, 0, 0, TimeSpan.Zero) }));
        Assert.StartsWith("Scheduled until ", built.Kind);
        Assert.Null(built.Fact);
        // The tooltip leads with what it plays, and ends with when it was built.
        Assert.StartsWith("Virtual \u00B7 40 files matched \u00B7 Scheduled until ", built.Tooltip);
        Assert.Contains("\u00B7 Schedule built ", built.Tooltip);
        Assert.Equal("Nothing scheduled", P.Type(Scheduled(new() { BuiltAt = DateTimeOffset.UnixEpoch })).Kind);
    }

    [Fact]
    public void StatusIsEnabledOnlyWhenNothingKeepsTheChannelOut()
    {
        static string Said(AdminTvListChannel channel, AdminTvListSettings? settings)
        {
            var status = P.Status(channel, settings);
            return string.Join(", ", status.Warnings.Select(warning => $"{warning.Text}>{warning.Target}").Prepend((status.State ?? "-") + (status.Available ? "+" : "")));
        }
        Assert.Equal("Enabled+", Said(Live(), AllOn));
        Assert.Equal("Enabled+", Said(Live(), null));
        Assert.Equal("Disabled", Said(Live() with { Enabled = false }, AllOn));
        Assert.Equal("-, Unlisted by source>Source, Source disabled>Source", Said(Live(false, false), AllOn));
        Assert.Equal("-, No schedule>Channel", Said(Scheduled() with { ScheduleRule = null }, AllOn));
        Assert.Equal("-, Live disabled.>Settings", Said(Scheduled(), new()));
        Assert.Equal("-, Sources disabled.>Settings", Said(Live(), new() { Enabled = true }));
        Assert.Equal("Enabled+", Said(Scheduled(), new() { Enabled = true }));
        // Sharing its number keeps no channel out.
        Assert.Equal("Enabled+, Shares its number>Move", Said(Live() with { SharesNumber = true }, AllOn));
    }

    [Fact]
    public void CountsAndPlacesAreSaidInWords()
    {
        var counts = new AdminTvListCounts { Total = 130, Available = 70, Matching = 60 };
        Assert.Equal("130 channels \u00B7 70 enabled \u00B7 next number 910", P.Subtitle(counts, "910"));
        Assert.Equal("Virtual channels from your library and live channels from your sources.", P.Subtitle(counts, null));
        Assert.Equal("Showing 51-60 of 60", P.ShownText(50, 10, 60));
        Assert.Equal("1 channel", P.ShownText(0, 1, 1));
        Assert.Equal("60 channels", P.ShownText(0, 0, 60));
        Assert.Equal("Collection c9", P.CollectionName("c9", new Dictionary<string, string> { ["c0"] = "Kids" }));
        Assert.Equal("Kids", P.CollectionName("c0", new Dictionary<string, string> { ["c0"] = "Kids" }));
        Assert.StartsWith("Last bulk enable (", P.LastSwitchText(new(DateTimeOffset.UnixEpoch, true, 33, 27)));
        Assert.EndsWith("): 33 disabled, 27 failed.", P.LastSwitchText(new(DateTimeOffset.UnixEpoch, false, 33, 27)));
    }

    [Fact]
    public void FailuresAndWarningsAreSaidInWords()
    {
        AdminTvListSource[] sources = [new() { Id = "src-1", Name = "Made-up list" }];
        Assert.Equal("25 channels in Made-up list could not be updated. The source no longer exists.", P.SwitchFailure(new() { Count = 25, SourceId = "src-1", Reason = "source_gone" }, sources));
        Assert.Equal("1 channel could not be updated. Modified by another edit. Try again.", P.SwitchFailure(new() { Count = 1, Reason = "changed_meanwhile" }, sources));
        Assert.Equal("2 channels could not be updated. Server error. Check server logs for details.", P.SwitchFailure(new() { Count = 2, Reason = "a new one" }, null));
        Assert.Equal(2, P.Warnings(["schedule_capped", "schedule_capped", "selector_truncated", "a new one"]).Count);
        Assert.Empty(P.Warnings(null));
        // A server's own sentence is shown; a broken connection has none.
        Assert.Equal("Said by the server.", P.ErrorText(new ApiException("x", "Said by the server.", 422) { ProblemType = "validation_failed" }));
        Assert.Equal("Something went wrong. Try again.", P.ErrorText(new ApiException("unknown", "HTTP 502", 502)));
        Assert.Equal("Something went wrong. Try again.", P.ErrorText(new HttpRequestException("socket")));
    }

    [Theory]
    [InlineData(3, AdminTvWatchingState.Checking, 0, "Hides these channels from Live and stops their streams immediately. Checking active viewers\u2026 Re-enabling")]
    [InlineData(3, AdminTvWatchingState.Unknown, 0, "Hides these channels from Live and stops their streams immediately. Could not check active viewers. Re-enabling")]
    [InlineData(3, AdminTvWatchingState.Known, 0, "Hides these channels from Live. No one is currently watching. Re-enabling")]
    [InlineData(3, AdminTvWatchingState.Known, 2, "Hides these channels from Live. 2 active viewers will be disconnected. Re-enabling")]
    [InlineData(1, AdminTvWatchingState.Known, 1, "Hides this channel from Live. 1 active viewer will be disconnected.")]
    public void TheQuestionBeforeTurningOffSaysWhoIsWatching(int count, AdminTvWatchingState state, int watching, string text) =>
        Assert.StartsWith(text, P.OffDescription(count, state, watching));

    [Fact]
    public void ASourceFailsOnceItsRetriesDo()
    {
        AdminTvListSource Source(long? failures, bool retries, bool on = true, string status = "failed") =>
            new() { Enabled = on, Status = status, ConsecutiveFailures = failures, NextRetryAt = retries ? DateTimeOffset.UnixEpoch : null };
        Assert.False(Source(1, true).IsFailing);
        Assert.True(Source(1, false).IsFailing);
        Assert.True(Source(2, true).IsFailing);
        Assert.True(Source(null, true).IsFailing);
        Assert.False(Source(5, false, on: false).IsFailing);
        Assert.False(Source(null, false, status: "ok").IsFailing);
    }

    [Theory]
    [InlineData("Movie Night", "MN")]
    [InlineData("(ABC 12) | Nature Hour", "NH")]
    [InlineData("ZZ | Daily News | HD", "DN")]
    [InlineData("ZZ: Harbour", "HA")]
    [InlineData("[HD]", "HD")]
    [InlineData("4", "4")]
    [InlineData("!!", "?")]
    public void ATileShowsTheInitialsThatTellAChannelFromItsNeighbours(string name, string letters) => Assert.Equal(letters, P.Monogram(name));

    [Fact]
    public void ASourcesLogoIsAskedForAtOneSizeAndKnownWithoutItsSignature()
    {
        const string source = "/api/v2/tv/channel-logos/9?sig=abc";
        Assert.Equal(source + "&w=128", P.LogoSource(source));
        Assert.Equal("/api/v2/tv/channel-logos/9", P.LogoIdentity(source));
        Assert.Equal("https://assets.test/logo.webp?sig=1", P.LogoSource("https://assets.test/logo.webp?sig=1"));
        Assert.Equal("https://assets.test/logo.webp?sig=1", P.LogoIdentity("https://assets.test/logo.webp?sig=1"));
    }

    [Fact]
    public void EveryMessageIsKnownAndComplete()
    {
        Assert.All(AdminTvChannelsText.Keys, key => Assert.NotEqual("", AdminTvChannelsText.T(key)));
        var link = AdminTvChannelsText.Rich("channels.offNotice", ("label", AdminTvChannelsText.Label));
        Assert.Equal([("Live is disabled. ", null), ("Enable it in settings", "link"), (" so viewers can watch.", null)], link);
        // Names are data: one that looks like markup is shown as it is.
        Assert.Equal("Move <b>One</b>", AdminTvChannelsText.T("channels.arrange.titleOne", ("name", "<b>One</b>")));
    }
}
