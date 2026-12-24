using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

/// <summary>Official 217ff25 admin devices rules: the override rows, their values, anomalies and inheritance. Synthetic values only.</summary>
public sealed class AdminUserResourceDeviceTests
{
    private static JsonElement J(string value) => JsonDocument.Parse(value).RootElement.Clone();
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);

    private const string Summary = """
        {"accounts":2,"devices":6,"profiles":7,"flagged_devices":2,"hdr_capable":1,
         "override_counts":[{"overrides":7,"devices":1},{"overrides":3,"devices":2},{"overrides":0,"devices":3}],
         "platform_kinds":[{"kind":"tv","devices":1,"median_overrides":0},{"kind":"desktop","devices":5,"median_overrides":3}],
         "activity":{"day":2,"week":1,"month":1,"older":1,"unknown":1}}
        """;

    // Official fleetStatsOfSummary (#6730): the counts before any device is loaded.
    [Fact]
    public void TheServersSummaryGivesTheSameCountsAsTheDevices()
    {
        var fleet = AdminDevicePresentation.Fleet(J(Summary));
        Assert.Equal((2, 6, 7, 13, 3), (fleet.Users, fleet.Devices, fleet.Profiles, fleet.Overrides, fleet.WithOverrides));
        Assert.Equal([7, 3, 3, 0, 0, 0], fleet.OverrideCounts);
        Assert.Equal(new Dictionary<string, int> { ["tv"] = 1, ["desktop"] = 5 }, fleet.Platforms);
        Assert.Equal(new Dictionary<string, int> { ["none"] = 3, ["3-5"] = 2, ["6+"] = 1 }, fleet.Ranges);
        // Devices with no date count as older than 30 days, and are not dormant.
        Assert.Equal(new Dictionary<string, int> { ["<24h"] = 2, ["<7d"] = 1, ["<30d"] = 1, [">30d"] = 2 }, fleet.Recency);
        Assert.Equal(new Dictionary<string, int> { ["anomalies"] = 2, ["recent"] = 3, ["hdr"] = 1, ["subtitle"] = 3, ["dormant"] = 1 }, fleet.SavedViews);
    }

    // One account's devices are judged against every device's median, not only against each other.
    [Fact]
    public void AnAccountsDevicesUseTheServersMedians()
    {
        var rows = AdminDevicePresentation.OwnedBy([J("""{"device_id":"a","device_platform":"Windows","override_count":5,"last_updated":"2026-11-19T00:00:00Z"}""")], "7", "member", "m@example.invalid");
        Assert.Equal(("7", "member", "m@example.invalid", "7/a"), (rows[0].Text("user_id"), rows[0].Text("username"), rows[0].Text("email"), AdminDevicePresentation.DeviceKey(rows[0])));
        Assert.Empty(AdminDevicePresentation.Anomalies(rows, Now));
        var medians = AdminDevicePresentation.Medians(J("""{"platform_kinds":[{"kind":"desktop","devices":9,"median_overrides":2}]}"""));
        var flagged = AdminDevicePresentation.Anomalies(rows, Now, medians)["7/a"];
        Assert.True(flagged.Outlier);
        Assert.Equal(2, flagged.PlatformMedian);
    }

    [Fact]
    public void UnicodeNextToTvUsesTheServersAsciiWordBoundaryAndMedian()
    {
        var row = J("""{"user_id":"7","device_id":"a","device_platform":"スマートTV","override_count":4,"last_updated":"2026-11-19T00:00:00Z"}""");
        var medians = AdminDevicePresentation.Medians(J("""{"platform_kinds":[{"kind":"tv","median_overrides":1}]}"""));
        Assert.Equal("tv", AdminDevicePresentation.Platform(row.Text("device_platform")));
        Assert.Equal("unknown", AdminDevicePresentation.Platform("smartTV"));
        Assert.True(AdminDevicePresentation.Anomalies([row], Now, medians)["7/a"].Outlier);
    }

    [Fact]
    public void SummaryTotalsHoldForAFleetLargerThanAnyList()
    {
        var fleet = AdminDevicePresentation.Fleet(J("""{"accounts":3,"devices":300001,"override_counts":[{"overrides":1,"devices":200000},{"overrides":7,"devices":1},{"overrides":4,"devices":100000}]}"""));
        Assert.Equal((600007, 300001), (fleet.Overrides, fleet.WithOverrides));
        Assert.Equal((200000, 100000, 1), (fleet.Ranges["1-2"], fleet.Ranges["3-5"], fleet.Ranges["6+"]));
        Assert.Equal(100001, fleet.SavedViews["subtitle"]);
        // Read highest first, as the histogram samples it.
        Assert.Equal(300001, fleet.OverrideCounts.Count);
        Assert.Equal((7, 4, 4, 1, 1), (fleet.OverrideCounts[0], fleet.OverrideCounts[1], fleet.OverrideCounts[100000], fleet.OverrideCounts[100001], fleet.OverrideCounts[300000]));
    }

    [Fact]
    public async Task AccountsAreReadInPagesWithTheCountsOnTheFirstAndDevicesByAccount()
    {
        using var kit = AdminMonitorKit.Create(); using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth); using var owner = authority.Capture();
        var paths = new List<string>();
        kit.Http.Respond = (request, _) =>
        {
            var path = request.RequestUri!.PathAndQuery; paths.Add(path);
            if (path.EndsWith("/users/7/devices", StringComparison.Ordinal))
                return Task.FromResult(AdminMonitorKit.Json("""{"items":[{"device_id":"a"},{"device_id":"b"}]}"""));
            return Task.FromResult(AdminMonitorKit.Json(path.Contains("cursor=", StringComparison.Ordinal)
                ? """{"items":[{"user_id":"8"}],"page":{"has_more":false}}"""
                : """{"items":[{"user_id":"7"}],"page":{"has_more":true,"next_cursor":"two"},"summary":{"accounts":2}}"""));
        };
        var api = new AdminUserResourcesApi(kit.Client);
        var first = await api.DeviceAccountsAsync(owner);
        Assert.Equal(("two", 2), (first.NextCursor, first.Summary!.Value.Number("accounts")));
        var second = await api.DeviceAccountsAsync(owner, first.NextCursor);
        Assert.Null(second.NextCursor); Assert.Null(second.Summary);
        Assert.Equal(2, (await api.UserDevicesAsync(owner, "7")).Count);
        Assert.Equal(["/api/v2/admin/devices/accounts?limit=100&summary=true", "/api/v2/admin/devices/accounts?limit=100&cursor=two", "/api/v2/admin/users/7/devices"], paths);
    }

    [Theory]
    [InlineData(2000)]
    [InlineData(2001)]
    [InlineData(10000)]
    [InlineData(10001)]
    public async Task AnUnpagedAccountUsesTheDeviceLimit(int count)
    {
        using var kit = AdminMonitorKit.Create(); using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth); using var owner = authority.Capture();
        var body = JsonSerializer.Serialize(new { items = Enumerable.Range(1, count).Select(id => new { device_id = $"device-{id}" }), page = new { has_more = false } });
        kit.Http.Respond = (_, _) => Task.FromResult(AdminMonitorKit.Json(body));
        var api = new AdminUserResourcesApi(kit.Client);
        if (count > 10_000) await Assert.ThrowsAsync<AdminResourceTooManyException>(() => api.UserDevicesAsync(owner, "7"));
        else Assert.Equal(count, (await api.UserDevicesAsync(owner, "7")).Count);
    }

    [Fact]
    public async Task AnAccountOverTheTransportByteLimitFallsBackToOnlyItsOwnFleetRows()
    {
        using var kit = AdminMonitorKit.Create(); using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth); using var owner = authority.Capture();
        kit.Http.Respond = (request, _) => Task.FromResult(AdminMonitorKit.Json(request.RequestUri!.AbsolutePath.EndsWith("/users/7/devices", StringComparison.Ordinal)
            ? new string(' ', 2 * 1024 * 1024) + """{"items":[]}"""
            : """{"items":[{"user_id":"7","device_id":"a"},{"user_id":"8","device_id":"b"}],"page":{"has_more":false}}"""));
        var rows = await new AdminUserResourcesApi(kit.Client).UserDevicesAsync(owner, "7");
        Assert.Equal("a", Assert.Single(rows).Text("device_id"));
    }

    [Fact]
    public async Task PartialDevicesAndEmptyAccountContinuationsAreRejected()
    {
        using var kit = AdminMonitorKit.Create(); using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth); using var owner = authority.Capture();
        var api = new AdminUserResourcesApi(kit.Client);
        kit.Http.Respond = (_, _) => Task.FromResult(AdminMonitorKit.Json("""{"items":[{"device_id":"a"}],"page":{"has_more":true,"next_cursor":"two"}}"""));
        await Assert.ThrowsAsync<InvalidDataException>(() => api.UserDevicesAsync(owner, "7"));
        kit.Http.Respond = (_, _) => Task.FromResult(AdminMonitorKit.Json("""{"items":[],"page":{"has_more":true,"next_cursor":"three"}}"""));
        await Assert.ThrowsAsync<InvalidDataException>(() => api.DeviceAccountsAsync(owner, "two"));
    }

    [Fact]
    public void AccountPagesRejectCyclesAndNonProgressWithoutChangingTheRetryCursor()
    {
        var list = new AdminDeviceAccounts();
        var first = J("""{"user_id":"1"}"""); var second = J("""{"user_id":"2"}""");
        Assert.True(list.TryAppend(new([first], "two", null)));
        Assert.False(list.TryAppend(new([], "three", null)));
        Assert.False(list.TryAppend(new([first], "two", null)));
        Assert.False(list.TryAppend(new([second], "two", null)));
        Assert.Equal("two", list.NextCursor);
        Assert.True(list.TryAppend(new([second], null, null)));
        Assert.Equal(2, list.Rows.Count);
    }

    [Fact]
    public void RenamedAccountsDoNotBlockNewRowsOrLaterPages()
    {
        var list = new AdminDeviceAccounts();
        var alice = J("""{"user_id":"1","username":"alice"}""");
        var renamed = J("""{"user_id":"1","username":"zoe"}""");
        var bob = J("""{"user_id":"2","username":"bob"}""");
        Assert.True(list.TryAppend(new([alice], "two", null)));
        Assert.True(list.TryAppend(new([bob, renamed], "three", null)));
        Assert.Equal("three", list.NextCursor);
        Assert.Equal(["1", "2"], list.Rows.Select(row => row.Text("user_id")));
        Assert.True(list.TryAppend(new([renamed], "four", null)));
        Assert.Equal((3, "four"), (list.Pages, list.NextCursor));
        Assert.False(list.TryAppend(new([bob], "two", null)));
        Assert.Equal("four", list.NextCursor);
        Assert.True(list.TryAppend(new([J("""{"user_id":"3"}""")], null, null)));
        Assert.Equal(["1", "2", "3"], list.Rows.Select(row => row.Text("user_id")));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(100, true)]
    [InlineData(100, false)]
    public void AccountPageAndRowLimitsDistinguishTruncationFromAnExactFit(int pageSize, bool more)
    {
        var list = new AdminDeviceAccounts();
        for (var page = 1; page <= AdminDeviceAccounts.MaxPages; page++)
        {
            var rows = Enumerable.Range(list.Rows.Count + 1, pageSize).Select(id => JsonSerializer.SerializeToElement(new { user_id = $"{id}" })).ToArray();
            Assert.True(list.TryAppend(new(rows, more || page < AdminDeviceAccounts.MaxPages ? $"cursor-{page}" : null, null)));
        }
        Assert.Equal(more, list.Truncated);
        Assert.False(list.TryAppend(new([J("""{"user_id":"10001"}""")], null, null)));
        Assert.Equal(pageSize == 100 ? AdminDeviceAccounts.MaxRows : AdminDeviceAccounts.MaxPages, list.Rows.Count);
    }

    [Theory]
    [InlineData("direct", "Direct")]
    [InlineData("local", "Local network")]
    [InlineData("remote", "Remote connection")]
    [InlineData("provider:Example", "Network access: Example")]
    [InlineData("unknown", "Other connection")]
    public void ConnectionLabelsUseTheOfficialDirectName(string connection, string label) =>
        Assert.Equal(label, AdminDevicePresentation.ConnectionLabel(connection));

    [Fact]
    public void ANumberControlWritesOnlyARealChangeAtTheStepsPrecision()
    {
        var speed = AdminDevicePresentation.Definition("player.playback_speed")!; var sync = AdminDevicePresentation.Definition("player.audio_sync_ms")!;
        Assert.Equal(2, AdminDevicePresentation.StepDigits(speed)); Assert.Equal(0, AdminDevicePresentation.StepDigits(sync));
        // Focus loss reads the shown text back: the same value, or one that differs only past the digits shown, is not a change.
        Assert.Null(AdminDevicePresentation.NumberChange(speed, 1.25, 1.25)); Assert.Null(AdminDevicePresentation.NumberChange(speed, 1.25, 1.2500000000004));
        Assert.Null(AdminDevicePresentation.NumberChange(speed, 1.234, 1.234)); Assert.Null(AdminDevicePresentation.NumberChange(speed, 1.25, double.NaN));
        // A spin step carries no floating-point noise into the request.
        Assert.Equal("1.3", AdminDevicePresentation.NumberChange(speed, 1.25, 1.25 + 0.05)); Assert.Equal("1.2", AdminDevicePresentation.NumberChange(speed, 1.25, 1.25 - 0.05));
        Assert.Equal("1.23", AdminDevicePresentation.NumberChange(speed, 1.234, 1.23)); Assert.Equal("1", AdminDevicePresentation.NumberChange(speed, 1.25, 1));
        Assert.Equal("4501", AdminDevicePresentation.NumberChange(sync, 4500, 4501)); Assert.Equal("-20", AdminDevicePresentation.NumberChange(sync, 0, -20.4));
    }

    [Fact]
    public void ASliderRunsOverTheManifestRangeInTheManifestStepAndReadsOutWithItsUnit()
    {
        var speed = AdminDevicePresentation.Definition("player.playback_speed")!; var sync = AdminDevicePresentation.Definition("player.audio_sync_ms")!; var prompt = AdminDevicePresentation.Definition("playback.next_up_prompt_seconds")!;
        // The range is the manifest's; a missing step is the official slider's default of one.
        Assert.Equal((-5000d, 5000d), (sync.Minimum, sync.Maximum)); Assert.Equal((0.25, 3d), (speed.Minimum, speed.Maximum)); Assert.Equal((0d, 120d), (prompt.Minimum, prompt.Maximum));
        Assert.Equal(1, AdminDevicePresentation.SliderStep(sync)); Assert.Equal(1, AdminDevicePresentation.SliderStep(prompt)); Assert.Equal(0.05, AdminDevicePresentation.SliderStep(speed));
        // The value beside the slider is the shown value at the step's precision with the manifest's unit, whole numbers through the unit's own message.
        Assert.Equal("4500 milliseconds", AdminDevicePresentation.SliderReadout(sync, 4500)); Assert.Equal("-20 milliseconds", AdminDevicePresentation.SliderReadout(sync, -20));
        Assert.Equal("1.25 x", AdminDevicePresentation.SliderReadout(speed, 1.25)); Assert.Equal("1.3 x", AdminDevicePresentation.SliderReadout(speed, 1.25 + 0.05));
        Assert.Equal("30 seconds", AdminDevicePresentation.SliderReadout(prompt, 30));
        // A drag that passes through many values is one change from the saved value to the released one; coming back to the saved value is none.
        Assert.Equal("2500", AdminDevicePresentation.NumberChange(sync, 4500, 2500)); Assert.Null(AdminDevicePresentation.NumberChange(sync, 2500, 2500));
        Assert.Equal("1.3", AdminDevicePresentation.NumberChange(speed, 1.25, 1.3000000000000003));
    }

    [Fact]
    public void AProfilesAccentIsTheOfficialHashOfItsId()
    {
        // 'p' is 112 and '7' is 55: 112 * 31 + 55 = 3527, which is 7 modulo 8, and the eighth hue is 335. An empty id hashes to 0, the first hue.
        Assert.Equal(335, AdminDevicePresentation.ProfileAccentHue("p7")); Assert.Equal(12, AdminDevicePresentation.ProfileAccentHue("")); Assert.Equal(38, AdminDevicePresentation.ProfileAccentHue("a"));
        // The hash wraps as a 32-bit integer, so a long id still picks one of the eight.
        Assert.Contains(AdminDevicePresentation.ProfileAccentHue(new string('z', 200)), new[] { 12, 38, 145, 195, 220, 265, 295, 335 });
    }

    [Fact]
    public void DefinitionsAreTheDeviceScopedManifestInOrderWithOnlyRetiredThemeWithheld()
    {
        var keys = AdminDevicePresentation.AllDefinitions.Select(x => x.Key).ToArray();
        Assert.Equal(43, keys.Length);
        Assert.Contains("playback.next_up_enabled", keys);
        Assert.False(AdminDevicePresentation.Supported("playback.next_up_enabled", 32));
        Assert.True(AdminDevicePresentation.Supported("playback.next_up_enabled", 33));
        Assert.Equal("playback.buffering_quality_mode", keys[0]);
        Assert.DoesNotContain("ui.theme", keys);
        Assert.Contains("ui.text_scale", keys); Assert.Contains("nav.primary_menu", keys); Assert.Contains("playback.auto_skip_intro", keys); // shown, unlike the profile's own device screen
        Assert.Equal(Array.IndexOf(keys, "player.hdr_enabled"), AdminDevicePresentation.Order("player.hdr_enabled"));
        Assert.Equal(int.MaxValue, AdminDevicePresentation.Order("unknown.key"));
    }

    [Fact]
    public void PlatformTagsHideInertSettingsButNeverAStoredOverrideOrAnUnknownPlatform()
    {
        string[] Keys(string platform, params string[] stored) => AdminDevicePresentation.ForPlatform(platform, stored).Select(x => x.Key).ToArray();
        Assert.DoesNotContain("player.audio_sync_ms", Keys("Chrome Web"));
        Assert.Contains("player.audio_sync_ms", Keys("Chrome Web", "player.audio_sync_ms"));
        Assert.Contains("player.audio_sync_ms", Keys("Toaster OS")); // an unrecognized platform offers everything
        Assert.Contains("player.audio_sync_ms", Keys("iOS"));
    }

    [Fact]
    public void SubtitleBrightnessIsOfferedOnlyFromSettingsRevision32()
    {
        // Official #5994: rows, editors and show-all keys are filtered by the contract revision first, so even a stored
        // override of a newer key is not offered by an older server.
        const string key = "playback.subtitle_brightness";
        string[] Keys(int? revision, params string[] stored) => AdminDevicePresentation.ForPlatform("Windows", stored, revision).Select(x => x.Key).ToArray();
        Assert.DoesNotContain(key, Keys(31));
        Assert.DoesNotContain(key, Keys(31, key));
        Assert.Contains(key, Keys(32));
        Assert.Contains("ui.app_language", Keys(31)); Assert.DoesNotContain("ui.app_language", Keys(27, "ui.app_language"));
        Assert.Contains(key, Keys(null)); // no revision given: the whole manifest, as before
        Assert.False(AdminDevicePresentation.Supported(key, 31));
        Assert.True(AdminDevicePresentation.Supported(key, 32));
        Assert.True(AdminDevicePresentation.Supported("future.key", 1)); // a key the manifest does not know stays as it was
        var definition = AdminDevicePresentation.Definition(key)!;
        Assert.True(AdminDevicePresentation.IsStructured(definition));
        Assert.Equal(Array.IndexOf(AdminDevicePresentation.AllDefinitions.Select(x => x.Key).ToArray(), "playback.subtitle_appearance") + 1, AdminDevicePresentation.Order(key));
        Assert.Null(AdminDevicePresentation.RowAnomaly(key, """{"sdr":10,"hdr":100,"dolbyVision":40}""", true, new Dictionary<string, AdminSettingAnomaly>(), null));
    }

    [Fact]
    public void ValuesAreRetypedThroughTheManifestAndBadInputIsRefusedWithoutSending()
    {
        Assert.Equal(JsonValueKind.True, AdminDevicePresentation.ValueFromString("player.hdr_enabled", "true").ValueKind);
        Assert.Equal(JsonValueKind.False, AdminDevicePresentation.ValueFromString("player.hdr_enabled", "anything else").ValueKind);
        Assert.Equal(12, AdminDevicePresentation.ValueFromString("player.audio_sync_ms", " 12.7 ").GetInt64());
        Assert.Throws<ArgumentException>(() => AdminDevicePresentation.ValueFromString("player.audio_sync_ms", "twelve"));
        Assert.Throws<ArgumentException>(() => AdminDevicePresentation.ValueFromString("player.audio_sync_ms", "NaN"));
        Assert.Equal(JsonValueKind.Null, AdminDevicePresentation.ValueFromString("playback.max_bitrate_kbps", " ").ValueKind); // a nullable value clears with empty text
        Assert.Equal("future value", AdminDevicePresentation.ValueFromString("future.key", "future value").GetString()); // unknown keys travel as themselves
        Assert.Equal("1", AdminDevicePresentation.ValueString(J("1"))); Assert.Equal("", AdminDevicePresentation.ValueString(J("null"))); Assert.Equal("{\"a\":1}", AdminDevicePresentation.ValueString(J("{\"a\":1}")));
    }

    [Fact]
    public void FleetAnomaliesFlagOutliersAndDormantOverridersWithTheirNumbers()
    {
        JsonElement Device(string id, int overrides, string updated) => J($$"""{"user_id":"1","device_id":"{{id}}","device_name":"{{id}}","device_platform":"iOS","override_count":{{overrides}},"last_updated":"{{updated}}","profiles":[]}""");
        var fleet = new[] { Device("a", 1, "2026-11-19T12:00:00Z"), Device("b", 1, "2026-11-19T12:00:00Z"), Device("c", 6, "2026-11-19T12:00:00Z"), Device("d", 2, "2026-09-01T00:00:00Z"), Device("e", 0, "2026-09-01T00:00:00Z") };
        var anomalies = AdminDevicePresentation.Anomalies(fleet, Now);
        Assert.Equal(["1/c", "1/d"], anomalies.Keys.Order().ToArray());
        Assert.True(anomalies["1/c"].Outlier); Assert.False(anomalies["1/c"].Stale);
        Assert.True(anomalies["1/d"].Stale); Assert.Equal(80, anomalies["1/d"].StaleDays);
        Assert.Contains("6 overrides", anomalies["1/c"].Summary); Assert.Contains("stale 80d", anomalies["1/d"].Summary);
        Assert.Empty(AdminDevicePresentation.Anomalies([], Now));
    }

    [Fact]
    public void OverridesRowsFlagConflictsExtremeValuesAndDormantDevices()
    {
        var conflicts = AdminDevicePresentation.Conflicts(new Dictionary<string, string> { ["player.hdr_enabled"] = "false", ["player.dv_profile7_hdr10_fallback"] = "true", ["playback.auto_skip_credits"] = "true", ["playback.auto_play_next"] = "false" });
        Assert.Equal(3, conflicts.Count); Assert.All(conflicts.Values, x => Assert.Equal("conflict", x.Kind));
        Assert.Empty(AdminDevicePresentation.Conflicts(new Dictionary<string, string> { ["player.hdr_enabled"] = "true", ["player.dv_profile7_hdr10_fallback"] = "true" }));
        var none = new Dictionary<string, AdminSettingAnomaly>();
        Assert.Equal("extreme", AdminDevicePresentation.RowAnomaly("player.audio_sync_ms", "4500", true, none, null)!.Kind);
        Assert.Null(AdminDevicePresentation.RowAnomaly("player.audio_sync_ms", "3000", true, none, null));
        Assert.Null(AdminDevicePresentation.RowAnomaly("player.audio_sync_ms", "4500", false, none, null)); // a row that is not an override is never flagged
        Assert.Equal("stale", AdminDevicePresentation.RowAnomaly("player.hdr_enabled", "true", true, none, 45)!.Kind);
        Assert.Null(AdminDevicePresentation.RowAnomaly("player.hdr_enabled", "true", true, none, 30));
        Assert.Equal("conflict", AdminDevicePresentation.RowAnomaly("player.hdr_enabled", "false", true, conflicts, 45)!.Kind);
    }

    [Fact]
    public void InheritedValueFollowsTheResolutionOrderAndSaysWhenAnotherScopeMayApply()
    {
        var definition = AdminDevicePresentation.Definition("playback.audio_language")!;
        var values = new[] { J("""{"key":"playback.audio_language","scope":"profile","profile_id":"p1","value":"fr"}"""), J("""{"key":"playback.audio_language","scope":"profile_library","profile_id":"p1","library_id":"3","value":"de"}""") };
        var inherited = AdminDevicePresentation.Inherited(definition, "p1", "Alex", values);
        Assert.Equal("Alex", inherited.ProfileName); Assert.Equal("fr", inherited.Raw); Assert.Equal("library", inherited.Varies);
        Assert.Contains("Alex", AdminDevicePresentation.InheritedSource(inherited));
        var other = AdminDevicePresentation.Inherited(definition, "p2", "Sam", values); // another profile's values never leak in
        Assert.Null(other.ProfileName); Assert.Null(other.Varies); Assert.Equal("", other.Raw);
        Assert.Equal("app default", AdminDevicePresentation.InheritedSource(other));
        var hdr = AdminDevicePresentation.Inherited(AdminDevicePresentation.Definition("player.hdr_enabled")!, "p1", "Alex", values);
        Assert.Equal("true", hdr.Raw); Assert.Equal("Enabled", hdr.Display);
    }

    [Fact]
    public void ValuesPrintAsTheOfficialRowsDo()
    {
        Assert.Equal("Enabled", AdminDevicePresentation.FormatValue("player.hdr_enabled", "true"));
        Assert.Equal("Disabled", AdminDevicePresentation.FormatValue("player.hdr_enabled", "false"));
        Assert.Equal("No limit", AdminDevicePresentation.FormatValue("playback.max_bitrate_kbps", ""));
        Assert.Equal("8 Mbps", AdminDevicePresentation.FormatValue("playback.max_bitrate_kbps", "8000"));
        Assert.Equal("future", AdminDevicePresentation.FormatValue("unknown.key", "future"));
        Assert.Contains("500", AdminDevicePresentation.FormatValue("player.audio_sync_ms", "500"));
        var options = AdminDevicePresentation.Options(AdminDevicePresentation.Definition("playback.max_bitrate_kbps")!, "7000").Select(x => x.Value).ToArray();
        Assert.Equal("", options[0]); Assert.Contains("7000", options); Assert.True(Array.IndexOf(options, "7000") > Array.IndexOf(options, "6000"));
    }
}
