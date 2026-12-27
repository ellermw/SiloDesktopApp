using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;
using P = SiloPlayer.Core.Services.Admin.AdminPlaybackHistoryPresentation;

namespace SiloPlayer.Tests;

/// <summary>Official #7062 <c>TvOriginPill</c>: a play the server marks with origin <c>tv</c> says "Live" wherever the administrator reads plays.</summary>
public sealed class AdminActivityTvOriginTests
{
    private static readonly JsonSerializerOptions Wire = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    [Theory]
    [InlineData("tv", true)]
    [InlineData("library", false)]
    [InlineData("TV", false)]
    [InlineData("", false)]
    // A server that does not say: nothing changes.
    [InlineData(null, false)]
    public void OnlyATvOriginIsMarked(string? origin, bool marked) => Assert.Equal(marked, AdminActivityPresentation.IsTvOrigin(origin));

    [Fact]
    public void ThePillSaysTheFeaturesNameAndWhatItMeans()
    {
        using var _ = AppStrings.UseForCurrentFlow(new LocaleService().Create(AppLocaleResolution.Resolve("en", [], "en-US")));

        Assert.Equal("Live", AdminActivityPresentation.TvOriginLabel);
        Assert.Equal("Started from a Live channel", AdminActivityPresentation.TvOriginTitle);
    }

    [Theory]
    [InlineData(",\"origin\":\"tv\"", "tv")]
    [InlineData(",\"origin\":\"library\"", "library")]
    [InlineData("", null)]
    public void ASessionAndAHistoryEntryCarryTheOriginToEveryReader(string member, string? origin)
    {
        var live = JsonSerializer.Deserialize<AdminActivitySession>("{\"session_id\":\"s1\"" + member + "}", Wire)!;
        Assert.Equal(origin, live.Origin);
        // The dashboard's Now Playing card is mapped from the live session, or read from the response itself.
        Assert.Equal(origin, ServerActivityDashboardFeed.MapSession(live).Origin);
        Assert.Equal(origin, JsonSerializer.Deserialize<DashboardSession>("{\"session_id\":\"s1\"" + member + "}")!.Origin);

        var entry = "{\"session_id\":\"s1\",\"user_id\":\"7\",\"username\":\"u\",\"profile_id\":\"p1\",\"profile_name\":\"P\",\"media_item_id\":\"m1\",\"media_file_id\":\"42\","
            + "\"media_title\":\"T\",\"media_type\":\"movie\",\"play_method\":\"direct\",\"started_at\":\"2026-11-01T10:00:00Z\",\"ended_at\":\"2026-11-01T11:00:00Z\","
            + "\"end_position_seconds\":3000,\"duration_seconds\":3600,\"completed\":true,\"played_seconds\":60,\"series_title\":\"\",\"season_number\":null,\"episode_number\":null"
            + member + "}";
        var page = JsonSerializer.Deserialize<AdminPlaybackHistoryWirePage>("{\"items\":[" + entry + "],\"page\":{\"has_more\":false}}", Wire)!;
        var row = Assert.Single(AdminPlaybackHistoryApi.ValidateWindow(page, 25).Rows);
        Assert.Equal(origin, row.Origin);
        // The history's detail sheet reads the row as a session.
        Assert.Equal(origin, P.AsActivitySession(row).Origin);
    }
}
