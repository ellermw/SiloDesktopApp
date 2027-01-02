using System.Net;
using System.Text;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

/// <summary>Official 592fda18: the device settings that choose a subtitle track, for the viewer and the administrator. Synthetic values only.</summary>
public sealed class DeviceSubtitleSettingsTests
{
    private const string Mode = DeviceSubtitleSettings.ModeKey, Language = DeviceSubtitleSettings.LanguageKey,
        Fallback = DeviceSubtitleSettings.FallbackKey, Forced = DeviceSubtitleSettings.ForcedKey;
    private static JsonElement J(string value) => JsonDocument.Parse(value).RootElement.Clone();

    [Fact]
    public void BothCatalogsOfferTheFallbackOnlyFromRevision40()
    {
        Assert.DoesNotContain(DeviceSettingDisplay.ForRevision(39), definition => definition.Key == Fallback);
        var viewer = Assert.Single(DeviceSettingDisplay.ForRevision(40), definition => definition.Key == Fallback);

        Assert.False(AdminDevicePresentation.Supported(Fallback, 39));
        Assert.True(AdminDevicePresentation.Supported(Fallback, 40));
        // Not even an override an older server somehow holds makes the key appear.
        Assert.DoesNotContain(AdminDevicePresentation.ForPlatform("Windows", [Fallback], 39), definition => definition.Key == Fallback);
        var admin = Assert.Single(AdminDevicePresentation.ForPlatform("Windows", revision: 40), definition => definition.Key == Fallback);

        foreach (var definition in new[] { viewer, admin })
        {
            Assert.Equal(("language_tag", "select", "Subtitles", ""), (definition.Type, definition.Control, definition.Group, definition.Default));
            Assert.Equal(("Fallback subtitle language", "Used when a title has no subtitles in your preferred language."), (definition.Label, definition.Description));
            Assert.True(definition.Schema.GetProperty("nullable").GetBoolean());
            Assert.Equal(["profile_series", "profile_library", "profile_device", "profile", "default"],
                definition.Data.GetProperty("resolution_order").EnumerateArray().Select(scope => scope.GetString()));
        }
        Assert.Equal(("", "None"), AdminDevicePresentation.Options(admin, "")[0]);
        Assert.Equal(JsonValueKind.Null, AdminDevicePresentation.ValueFromString(Fallback, "").ValueKind);
        Assert.Equal("fr", AdminDevicePresentation.ValueFromString(Fallback, "fr").GetString());
    }

    [Fact]
    public void TheSubtitleSettingsStandTogetherWhereTheFirstOfThemStood()
    {
        string[] Ordered(params string[] keys) => DeviceSubtitleSettings.InOrder(keys, key => key).ToArray();
        Assert.Equal(["a", Mode, Language, Fallback, Forced, "b", "c"], Ordered("a", Language, "b", Fallback, Mode, "c", Forced));
        Assert.Equal(["a", Fallback, Forced, "b"], Ordered("a", Forced, "b", Fallback));
        Assert.Equal(["b", "a"], Ordered("b", "a"));
        Assert.Empty(Ordered());

        var viewer = DeviceSubtitleSettings.InOrder(DeviceSettingDisplay.ForRevision(40).Where(definition => definition.Group == "Subtitles"),
            definition => definition.Key).Select(definition => definition.Key).ToArray();
        Assert.Equal([Mode, Language, Fallback, Forced], viewer.Take(4));
        var admin = DeviceSubtitleSettings.InOrder(AdminDevicePresentation.ForPlatform("Windows", revision: 40), definition => definition.Key)
            .Select(definition => definition.Key).ToArray();
        Assert.Equal([Mode, Language, Fallback, Forced], admin.SkipWhile(key => key != Mode).Take(4));
        Assert.Equal(AdminDevicePresentation.ForPlatform("Windows", revision: 40).Count, admin.Distinct().Count());
    }

    [Theory]
    // behavior, language, language unused, fallback unused, note shown, Always on asks first
    [InlineData("off", "en", true, true, false, false)]
    [InlineData("off", "", true, true, false, true)]
    [InlineData("auto", "en", false, false, false, false)]
    [InlineData("auto", "", false, true, true, true)]
    [InlineData("auto", "und", false, true, true, true)]
    [InlineData("always", "UND", false, true, true, true)]
    [InlineData("always", "en", false, false, false, false)]
    [InlineData("always", "", false, true, true, true)]
    // What is not known neither dims a control nor asks anything.
    [InlineData("auto", null, false, false, false, false)]
    [InlineData(null, "", false, true, false, true)]
    [InlineData(null, null, false, false, false, false)]
    public void ALanguageIsUnusedMissingOrAskedForByWhatIsInEffect(string? mode, string? language, bool languageUnused,
        bool fallbackUnused, bool note, bool asks)
    {
        var selection = new DeviceSubtitleSelection(mode, language);
        Assert.Equal((languageUnused, fallbackUnused), (selection.Unused(Language), selection.Unused(Fallback)));
        Assert.False(selection.Unused(Mode) || selection.Unused(Forced));
        Assert.Equal(note, selection.LacksLanguage);
        Assert.Equal(asks, selection.NeedsLanguageFor("always"));
        Assert.False(selection.NeedsLanguageFor("auto") || selection.NeedsLanguageFor("off"));
    }

    [Fact]
    public void TheNoteStandsOnTheBehaviorWhenOnlyThatIsListed()
    {
        Assert.Equal(Language, DeviceSubtitleSettings.NoteKey([Mode, Language]));
        Assert.Equal(Mode, DeviceSubtitleSettings.NoteKey([Mode, Forced]));
    }

    // ----- the viewer's device -----

    [Fact]
    public async Task ABatchServerStoresTheLanguageAndAlwaysOnTogetherForTheChosenProfileAndDevice()
    {
        using var wire = new Wire { Batched = true };
        await wire.Api.GetContractCapabilitiesAsync();
        await wire.SaveAsync("ja");
        var call = Assert.Single(wire.Writes);
        Assert.Equal("PUT /api/v2/settings/values/batch", call.Line);
        Assert.Equal([$"{Language} profile_device kid bedroom ja", $"{Mode} profile_device kid bedroom always"], Entries(call.Body));
    }

    [Fact]
    public async Task AnOlderServerStoresTheLanguageBeforeAlwaysOn()
    {
        using var wire = new Wire();
        await wire.Api.GetContractCapabilitiesAsync();
        await wire.SaveAsync("pt-BR");
        Assert.Equal(2, wire.Writes.Count);
        Assert.StartsWith($"PUT /api/v2/settings/values/{Language}?", wire.Writes[0].Line);
        Assert.StartsWith($"PUT /api/v2/settings/values/{Mode}?", wire.Writes[1].Line);
        Assert.All(wire.Writes, write => Assert.True(write.Line.Contains("scope=profile_device") && write.Line.Contains("device_id=bedroom") && write.Line.Contains("profile_id=kid")));
        Assert.Equal(["pt-BR", "always"], wire.Writes.Select(write => J(write.Body).GetProperty("value").GetString()));
    }

    [Fact]
    public async Task ARefusedLanguageNeverTurnsAlwaysOnOn()
    {
        using var wire = new Wire { Fail = line => line.Contains(Language) ? HttpStatusCode.UnprocessableEntity : null };
        await wire.Api.GetContractCapabilitiesAsync();
        await Assert.ThrowsAsync<ApiException>(() => wire.SaveAsync("ja"));
        Assert.Single(wire.Writes);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, 1)]
    [InlineData(HttpStatusCode.MethodNotAllowed, 1)]
    [InlineData(HttpStatusCode.NotImplemented, 1)]
    // A refusal of the values or an unknown outcome is reported, never sent again another way.
    [InlineData(HttpStatusCode.UnprocessableEntity, 1)]
    [InlineData(HttpStatusCode.Forbidden, 1)]
    [InlineData(HttpStatusCode.InternalServerError, 1)]
    public async Task AnAdvertisedBatchIsNeverRetriedAsPartialWrites(HttpStatusCode status, int writes)
    {
        using var wire = new Wire { Batched = true, Fail = line => line.EndsWith("/batch") ? status : null };
        await wire.Api.GetContractCapabilitiesAsync();
        await Assert.ThrowsAnyAsync<Exception>(() => wire.SaveAsync("ja"));
        Assert.Equal(writes, wire.Writes.Count);
    }

    [Fact]
    public async Task ADevicePromptLeftOverFromAnotherProfileWritesNothing()
    {
        using var wire = new Wire { Batched = true };
        await wire.Api.GetContractCapabilitiesAsync();
        var context = wire.Api.CaptureContext();
        wire.Client.SetProfile("someone-else");
        await Assert.ThrowsAsync<OperationCanceledException>(() => wire.Api.SaveDeviceAlwaysOnSubtitlesAsync(context, Wire.Device, "ja"));
        await Assert.ThrowsAsync<ArgumentException>(() => wire.Api.SaveDeviceAlwaysOnSubtitlesAsync(wire.Api.CaptureContext(), Wire.Device, ""));
        Assert.Empty(wire.Writes);
    }

    // ----- an administrator's device -----

    private const string AdminBatch = "PUT /api/v2/admin/users/7/settings/values/batch";
    private static string Row(string key, string value, string device = "desk") =>
        $$"""{"key":"{{key}}","scope":"profile_device","profile_id":"p7","device_id":"{{device}}","value":"{{value}}","is_set":true}""";

    private static async Task<(List<string> Requests, List<string> Bodies, List<JsonElement> Stored, Exception? Error)> AdminSaveAsync(
        bool supportsBatch, Func<string, HttpResponseMessage> respond, string language = "ja")
    {
        using var kit = AdminMonitorKit.Create(); using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth); using var lease = authority.Capture();
        kit.Http.Respond = (request, _) => Task.FromResult(respond(request.RequestUri!.AbsolutePath));
        var stored = new List<JsonElement>();
        var error = await Record.ExceptionAsync(() => new AdminUserResourcesApi(kit.Client)
            .SetDeviceAlwaysOnSubtitlesAsync(lease, "7", "p7", "desk", language, supportsBatch, stored.Add));
        return (kit.Http.Requests.ToList(), kit.Http.Bodies.ToList(), stored, error);
    }

    [Theory]
    [InlineData("und")]
    [InlineData("UND")]
    public async Task AnUndeterminedLanguageCannotEnableAlwaysOn(string language)
    {
        var playback = new SubtitleAutoSelect.Options("always", [new(7, "en", "embedded", false)], language, "ja", null, false, FallbackLanguage: "en");
        Assert.Null(SubtitleAutoSelect.Resolve(playback));
        Assert.Equal(7, SubtitleAutoSelect.Resolve(playback with { PreferredLanguage = "en" }));

        using var wire = new Wire { Batched = true };
        await Assert.ThrowsAsync<ArgumentException>(() => wire.SaveAsync(language));
        Assert.Empty(wire.Writes);
        var admin = await AdminSaveAsync(true, _ => AdminMonitorKit.Json("{}"), language);
        Assert.IsType<ArgumentException>(admin.Error);
        Assert.Empty(admin.Requests);
    }

    [Fact]
    public async Task AnAdministratorStoresBothInOneRequest()
    {
        var (requests, bodies, stored, error) = await AdminSaveAsync(true, _ =>
            AdminMonitorKit.Json($$"""{"items":[{{Row(Language, "ja")}},{{Row(Mode, "always")}}]}"""));
        Assert.Null(error);
        Assert.Equal([AdminBatch], requests);
        Assert.Equal([$"{Language} profile_device p7 desk ja", $"{Mode} profile_device p7 desk always"], Entries(Assert.Single(bodies)));
        Assert.Equal([(Language, "ja"), (Mode, "always")], stored.Select(row => (row.Text("key"), row.Text("value"))));
    }

    [Theory]
    [InlineData(false, 404)]
    [InlineData(true, 404)]
    [InlineData(true, 405)]
    [InlineData(true, 400)]
    [InlineData(true, 422)]
    [InlineData(true, 403)]
    public async Task AdminWritePathIsSelectedBeforeSending(bool supportsBatch, int status)
    {
        var (requests, _, stored, error) = await AdminSaveAsync(supportsBatch, path =>
            path.EndsWith("/batch", StringComparison.Ordinal) ? AdminMonitorKit.Json("{}", (HttpStatusCode)status)
            : AdminMonitorKit.Json(path.EndsWith(Language, StringComparison.Ordinal) ? Row(Language, "ja") : Row(Mode, "always")));
        if (supportsBatch)
        {
            Assert.IsType<ApiException>(error);
            Assert.Equal([AdminBatch], requests);
            Assert.Empty(stored);
            return;
        }
        Assert.Null(error);
        Assert.Equal([
            $"PUT /api/v2/admin/users/7/settings/values/{Language}?scope=profile_device&profile_id=p7&device_id=desk",
            $"PUT /api/v2/admin/users/7/settings/values/{Mode}?scope=profile_device&profile_id=p7&device_id=desk"], requests);
        Assert.Equal([Language, Mode], stored.Select(row => row.Text("key")));
    }

    [Fact]
    public async Task AnUnconfirmedAdministratorWriteIsNeverSentAgain()
    {
        var failed = await AdminSaveAsync(true, _ => AdminMonitorKit.Json("{}", HttpStatusCode.InternalServerError));
        Assert.IsType<AdminResourceOutcomeUnknownException>(failed.Error);
        Assert.Equal([AdminBatch], failed.Requests);

        // An answer for another device, or for only one of the two, does not confirm the write.
        foreach (var items in new[] { Row(Language, "ja"), Row(Language, "ja") + "," + Row(Mode, "always", "other"), "" })
        {
            var answer = await AdminSaveAsync(true, _ => AdminMonitorKit.Json($$"""{"items":[{{items}}]}"""));
            Assert.IsType<AdminResourceOutcomeUnknownException>(answer.Error);
            Assert.Equal([AdminBatch], answer.Requests);
            Assert.Empty(answer.Stored);
        }
    }

    [Fact]
    public async Task AdminConfirmationPreservesTheRequestedRegionAfterCanonicalization()
    {
        var answer = await AdminSaveAsync(true, _ => AdminMonitorKit.Json(
            $$"""{"items":[{{Row(Mode, "always")}},{{Row(Language, "pt-BR")}}]}"""), "PT_br");
        Assert.Null(answer.Error);
        Assert.Equal([Language, Mode], answer.Stored.Select(row => row.Text("key")));
    }

    [Theory]
    [InlineData(Language, "null")]
    [InlineData(Language, "\"\"")]
    [InlineData(Language, "42")]
    [InlineData(Language, "\"und\"")]
    [InlineData(Language, "\"fr\"")]
    [InlineData(Language, "\"ja-JP\"")]
    [InlineData(Mode, "null")]
    [InlineData(Mode, "\"\"")]
    [InlineData(Mode, "true")]
    [InlineData(Mode, "\"off\"")]
    public async Task ContradictoryAdminValuesNeverConfirmOrAdvanceAWrite(string key, string json)
    {
        var wrong = Row(key, "placeholder").Replace("\"placeholder\"", json);
        var language = key == Language ? wrong : Row(Language, "ja");
        var mode = key == Mode ? wrong : Row(Mode, "always");
        var batch = await AdminSaveAsync(true, _ => AdminMonitorKit.Json($$"""{"items":[{{language}},{{mode}}]}"""));
        Assert.IsType<AdminResourceOutcomeUnknownException>(batch.Error);
        Assert.Equal([AdminBatch], batch.Requests);
        Assert.Empty(batch.Stored);

        var legacy = await AdminSaveAsync(false, path => AdminMonitorKit.Json(path.EndsWith(Language, StringComparison.Ordinal) ? language : mode));
        Assert.IsType<AdminResourceOutcomeUnknownException>(legacy.Error);
        Assert.Equal(key == Language ? 1 : 2, legacy.Requests.Count);
        if (key == Language) Assert.Empty(legacy.Stored);
        else Assert.Equal(Language, Assert.Single(legacy.Stored).Text("key"));
    }

    [Fact]
    public async Task ARefusedBehaviorStillReportsTheLanguageThatWasStored()
    {
        var (_, _, stored, error) = await AdminSaveAsync(false, path =>
            path.EndsWith("/batch", StringComparison.Ordinal) ? AdminMonitorKit.Json("{}", HttpStatusCode.NotFound)
            : path.EndsWith(Language, StringComparison.Ordinal) ? AdminMonitorKit.Json(Row(Language, "ja"))
            : AdminMonitorKit.Json("{}", HttpStatusCode.UnprocessableEntity));
        Assert.IsType<ApiException>(error);
        Assert.Equal(Language, Assert.Single(stored).Text("key"));
    }

    // A stored null is the device's own choice of None; only a reset brings the profile's language back.
    [Fact]
    public void AnExplicitNoneIsNotTheInheritedLanguage()
    {
        IReadOnlyList<JsonElement> rows =
        [
            J($$"""{"key":"{{Language}}","scope":"profile","profile_id":"p7","value":"en"}"""),
            J($$"""{"key":"{{Language}}","scope":"profile_device","profile_id":"p7","device_id":"desk","value":null}"""),
        ];
        Assert.Equal("", AdminDevicePresentation.ValueString(rows[1].Member("value")));
        Assert.Equal("en", AdminDevicePresentation.Inherited(AdminDevicePresentation.Definition(Language, 40)!, "p7", "Alex", rows).Raw);
        Assert.Equal(rows[0].GetRawText(), Assert.Single(AdminDevicePresentation.RemoveOverride(rows, "p7", "desk", Language)).GetRawText());
    }

    private static string[] Entries(string body) => J(body).GetProperty("entries").EnumerateArray().Select(entry => string.Join(" ",
        new[] { "key", "scope", "profile_id", "device_id", "value" }.Select(name => entry.GetProperty(name).GetString()))).ToArray();

    private sealed class Wire : HttpMessageHandler
    {
        public static readonly UserDevice Device = new() { DeviceId = "bedroom", ProfileId = "kid" };
        public SiloApiClient Client { get; }
        public SettingsApi Api { get; }
        public bool Batched;
        public Func<string, HttpStatusCode?> Fail = _ => null;
        public List<(string Line, string Body)> Writes { get; } = [];
        public Wire()
        {
            Client = new SiloApiClient(new HttpClient(this));
            Client.SetBaseUrl("https://fixture.invalid");
            Client.SetProfile("viewer");
            Client.SetDeviceMetadata("test-device", "Fixture", "windows");
            Api = new SettingsApi(Client);
        }
        public Task SaveAsync(string language) => Api.SaveDeviceAlwaysOnSubtitlesAsync(Api.CaptureContext(), Device, language);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath.EndsWith("/capabilities", StringComparison.Ordinal))
                return Reply(JsonSerializer.Serialize(new { api_version = 1, manifest_revision = 40, supports_batched_writes = Batched }));
            var line = request.Method.Method + " " + Uri.UnescapeDataString(uri.PathAndQuery);
            Writes.Add((line, request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct)));
            return Fail(line) is { } status ? Reply("{}", status) : Reply("{}");
        }
        private static HttpResponseMessage Reply(string body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
