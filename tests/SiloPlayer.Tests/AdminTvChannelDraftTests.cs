using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

/// <summary>The form of a channel and what it sends (WebUI <c>tvDrafts.ts</c>, <c>logoDraft.ts</c>).</summary>
public sealed class AdminTvChannelDraftTests
{
    private static readonly AdminTvChannelRecord Stored = new()
    {
        Id = "7", Name = "Movie Night", Number = "12", Callsign = "MN", ContentRating = "PG", Color = "teal", ProgramKind = "movie", Enabled = true, GuideMinDurationSeconds = 300,
    };

    private static void Same(string expected, JsonObject actual) => Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), actual), actual.ToJsonString());

    [Fact]
    public void AnUntouchedFormSendsNothing()
    {
        var form = AdminTvChannelDraft.Of(Stored);
        Same("{}", AdminTvChannelDraft.Patch(form, Stored));
        // Spaces around what is stored are no change.
        Same("{}", AdminTvChannelDraft.Patch(form with { Name = " Movie Night ", Number = "12 " }, Stored));
    }

    [Fact]
    public void OnlyWhatChangedIsSentAndWhatWasEmptiedIsClearedWithNull()
    {
        var form = AdminTvChannelDraft.Of(Stored) with
        {
            Name = "Late Movies", Number = " ", Callsign = "", Rating = "", Color = "", ProgramKind = "", Enabled = false, GuideMin = "0",
        };
        Same("""{"name":"Late Movies","number":null,"callsign":null,"content_rating":null,"color":null,"program_kind":null,"enabled":false,"guide_min_duration_seconds":0}""",
            AdminTvChannelDraft.Patch(form, Stored));
        // A duration the server would refuse is not sent.
        Same("{}", AdminTvChannelDraft.Patch(AdminTvChannelDraft.Of(Stored) with { GuideMin = "3601" }, Stored));
    }

    [Fact]
    public void AColorOrAKindOfALaterServerReadsAsNoneAndIsLeftAlone()
    {
        var stored = Stored with { Color = "magenta", ProgramKind = "weather" };
        var form = AdminTvChannelDraft.Of(stored);
        Assert.Equal(("", ""), (form.Color, form.ProgramKind));
        Same("{}", AdminTvChannelDraft.Patch(form, stored));
        Assert.Equal("none", AdminTvChannelDraft.Of(Stored with { ProgramKind = "none" }).ProgramKind);
    }

    [Fact]
    public void ANewChannelSendsWhatIsFilledInAndLeavesOutWhatIsEmpty()
    {
        Same("""{"name":"Sci-Fi","number":"11","content_rating":"PG-13","enabled":true,"guide_min_duration_seconds":300}""",
            AdminTvChannelDraft.CreateBody(AdminTvChannelDraft.New("11") with { Name = "  Sci-Fi  ", Rating = "PG-13" }));
        var logo = AdminTvChannelDraft.CreateBody(AdminTvChannelDraft.New() with { Name = "A", ScreenLogo = new() });
        Same("""
            {"enabled":true,"corner":"bottom_right","anchor":"picture","style":"color","width_percent":9,"margin_x_percent":4,"margin_y_percent":4,"opacity_percent":60,
             "every_seconds":900,"show_seconds":20,"avoid_credits":true,"show_on_tune":true}
            """, logo["on_screen_logo"]!.AsObject());
        // One that was looked at and left as it was never set is not sent.
        Assert.False(AdminTvChannelDraft.CreateBody(AdminTvChannelDraft.New() with { Name = "A", ScreenLogo = AdminTvScreenLogo.Unset }).ContainsKey("on_screen_logo"));
    }

    [Fact]
    public void AnOnScreenLogoIsSentWholeAlsoWhenItWasSetUpAndLeftOff()
    {
        var off = AdminTvScreenLogo.Unset with { OpacityPercent = 65 };
        var patch = AdminTvChannelDraft.Patch(AdminTvChannelDraft.Of(Stored) with { ScreenLogo = off }, Stored);
        Assert.Equal((12, false, 65), (patch["on_screen_logo"]!.AsObject().Count, patch["on_screen_logo"]!["enabled"]!.GetValue<bool>(), patch["on_screen_logo"]!["opacity_percent"]!.GetValue<int>()));
        Same("{}", AdminTvChannelDraft.Patch(AdminTvChannelDraft.Of(Stored) with { ScreenLogo = AdminTvScreenLogo.Unset }, Stored));
        Same("{}", AdminTvChannelDraft.Patch(AdminTvChannelDraft.Of(Stored with { OnScreenLogo = off }), Stored with { OnScreenLogo = off with { } }));
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("5", false)]
    [InlineData(" 5.1 ", false)]
    [InlineData("5-2", false)]
    [InlineData("5.", true)]
    [InlineData("5.1.2", true)]
    [InlineData("A5", true)]
    [InlineData("\u0665", true)]
    [InlineData("old text", false)]
    [InlineData("source text", false)]
    public void ANumberIsDigitsWithOneMorePartOrWhatIsStored(string typed, bool bad) =>
        Assert.Equal(bad, AdminTvChannelDraft.IsBadNumber(typed, "old text", "source text", null));

    [Theory]
    [InlineData("0", 0)]
    [InlineData(" 90 ", 90)]
    [InlineData("3600", 3600)]
    [InlineData("3601", null)]
    [InlineData("-5", null)]
    [InlineData("2.5", null)]
    [InlineData("five", null)]
    [InlineData("", null)]
    public void AGuideDurationIsAWholeNumberOfSecondsUpToAnHour(string typed, int? seconds) => Assert.Equal(seconds, AdminTvChannelDraft.ParseGuideMin(typed));

    [Fact]
    public void RatingsAreGroupedAndTheStoredOneIsNeverLost()
    {
        var groups = AdminTvChannelDraft.GroupRatings(["TV-MA", "R", " G ", "Unrated", "TV-Y", "TV-X", ""], "NC-17");
        Assert.Equal(["G", "R", "NC-17"], groups.Movie);
        Assert.Equal(["TV-Y", "TV-MA", "TV-X"], groups.Tv);
        Assert.Equal(["Unrated"], groups.Other);
        Assert.Equal(["FSK 12"], AdminTvChannelDraft.GroupRatings(null, "FSK 12").Other);
    }

    [Fact]
    public void ASetChangeIsAppliedToTheSetAsItIsNow()
    {
        var change = AdminTvSetChange.Between(["1", "2"], ["2", "3"]);
        Assert.Equal("3", Assert.Single(change.Add));
        Assert.Equal("1", Assert.Single(change.Remove));
        Assert.Equal(["9", "3"], change.ApplyTo(["1", "9"]));
        Assert.Equal(["3"], change.ApplyTo(["3", "1"]));
        Assert.True(AdminTvSetChange.Between(["1", "2"], ["2", "1"]).IsEmpty);
    }

    [Fact]
    public void AStagedImageStaysAcrossAReloadAndSaysWhatItWouldReplace()
    {
        var upload = AdminTvLogoDraft.Upload(AdminTvChannelBench.Image());
        // The signature after the path can change on any read.
        Assert.Equal((AdminTvLogoDraft.Keep, false, false, false), AdminTvLogoDraft.Keep.Rebase("/a?sig=1", "/a?sig=2"));
        Assert.Equal((AdminTvLogoDraft.Keep, true, false, false), AdminTvLogoDraft.Keep.Rebase("/a", "/b"));
        Assert.Equal((upload, false, true, false), upload.Rebase("/a", "/a"));
        Assert.Equal((upload, false, true, true), upload.Rebase("/a", "/b"));
        Assert.Equal((AdminTvLogoDraft.Remove, false, true, true), AdminTvLogoDraft.Remove.Rebase("/a", "/b"));
        // The removal of an image that is already gone is done.
        Assert.Equal((AdminTvLogoDraft.Keep, false, false, false), AdminTvLogoDraft.Remove.Rebase("/a", null));
    }

    [Fact]
    public void ADraftShowsWhatASaveWouldLeave()
    {
        var file = AdminTvChannelBench.Image();
        Assert.Equal(new(null, file), AdminTvLogoDraft.Upload(file).Shown("/a"));
        Assert.Equal(new("/a", null), AdminTvLogoDraft.Keep.Shown("/a"));
        Assert.True(AdminTvLogoDraft.Keep.Shown(null).IsEmpty);
        Assert.True(AdminTvLogoDraft.Remove.Shown("/a").IsEmpty);
        Assert.False(AdminTvLogoDraft.Upload(AdminTvChannelBench.Image(size: AdminTvChannelPageApi.ImageMaxBytes)).IsTooLarge);
        Assert.True(AdminTvLogoDraft.Upload(AdminTvChannelBench.Image(size: AdminTvChannelPageApi.ImageMaxBytes + 1)).IsTooLarge);
    }
}
