using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

public sealed class NewProfileSubtitlesTests
{
    private const string Key = NewProfileSubtitles.Key;

    [Fact]
    public void FallbackSurvivesPairedSelectionAndDistinguishesMissingFromNone()
    {
        var initial = NewProfileSubtitles.Read("{}");
        Assert.DoesNotContain(NewProfileSubtitles.FallbackKey, initial.WithAlwaysOn("fr"));
        var second = NewProfileSubtitles.Read(initial.WithFallback("pt-BR"));
        var draft = NewProfileSubtitles.Read(second.WithAlwaysOn("fr"));
        Assert.Equal(("fr", "always", "pt-BR"), (draft.Language, draft.Mode, draft.Fallback));
        using var cleared = JsonDocument.Parse(draft.WithFallback(""));
        Assert.Equal(JsonValueKind.Null, cleared.RootElement.GetProperty(NewProfileSubtitles.FallbackKey).ValueKind);
        Assert.Throws<ArgumentException>(() => initial.WithAlwaysOn(""));
    }

    [Theory]
    [InlineData("""{"playback.subtitle_fallback_language":42}""")]
    [InlineData("""{"playback.subtitle_fallback_language":"not a tag"}""")]
    public void InvalidFallbackCannotBeSaved(string raw) => Assert.False(NewProfileSubtitles.IsValid(raw));

    [Fact]
    public void ANewDraftOnlyWritesTheFieldsThatChanged()
    {
        var initial = NewProfileSubtitles.Read("{}");
        Assert.Equal(("", "auto", true, 100), (initial.Language, initial.Mode, initial.Forced, initial.Appearance.TextOpacity));
        var changed = NewProfileSubtitles.Read(initial.WithLanguage("pt-BR"));
        changed = NewProfileSubtitles.Read(changed.WithMode("always"));
        changed = NewProfileSubtitles.Read(changed.WithForced(false));
        changed = NewProfileSubtitles.Read(changed.WithAppearance("fontSize", "large"));
        var raw = changed.WithAppearance("position", "top");
        using var result = JsonDocument.Parse(raw);
        Assert.Equal(4, result.RootElement.EnumerateObject().Count());
        Assert.Equal("pt-BR", result.RootElement.GetProperty(NewProfileSubtitles.LanguageKey).GetString());
        Assert.Equal("always", result.RootElement.GetProperty(NewProfileSubtitles.ModeKey).GetString());
        Assert.False(result.RootElement.GetProperty(NewProfileSubtitles.ForcedKey).GetBoolean());
        var style = result.RootElement.GetProperty(NewProfileSubtitles.StyleKey);
        Assert.Equal(2, style.EnumerateObject().Count());
        Assert.Equal("large", style.GetProperty("fontSize").GetString());
        Assert.Equal("top", style.GetProperty("position").GetString());
        Assert.Equal("top", NewProfileSubtitles.Read(raw).Appearance.Position);
        Assert.True(NewProfileSubtitles.IsValid(raw));
        Assert.Equal("", initial.Language);
    }

    [Fact]
    public void ExplicitNoneAndSparseDeviceStyleSurviveAnUnrelatedEdit()
    {
        var value = NewProfileSubtitles.Read("""
            {"playback.subtitle_language":"fr-CA","playback.subtitle_appearance":{"fontFamily":"Hiragino Sans","textOpacity":1,"backgroundOpacity":0}}
            """);
        Assert.Equal("Hiragino Sans", value.Style("fontFamily"));
        Assert.Equal("sans-serif", NewProfileSubtitles.Read(value.WithAppearance("fontFamily", "sans-serif")).Style("fontFamily"));
        var raw = NewProfileSubtitles.Read(value.WithLanguage("")).WithAppearance("textOutline", true);
        using var document = JsonDocument.Parse(raw);
        Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty(NewProfileSubtitles.LanguageKey).ValueKind);
        var style = document.RootElement.GetProperty(NewProfileSubtitles.StyleKey);
        Assert.Equal("Hiragino Sans", style.GetProperty("fontFamily").GetString());
        Assert.Equal(1, style.GetProperty("textOpacity").GetInt32());
        Assert.Equal(0, style.GetProperty("backgroundOpacity").GetInt32());
        Assert.True(style.GetProperty("textOutline").GetBoolean());
        Assert.False(document.RootElement.TryGetProperty(NewProfileSubtitles.ModeKey, out _));
    }

    [Fact]
    public void ChangingForcedConvertsAnEmptyLegacyLanguageToExplicitNone()
    {
        const string saved = """{"playback.subtitle_language":"","playback.subtitle_mode":"off","playback.subtitle_appearance":{"fontSize":"small"}}""";
        var draft = NewProfileSubtitles.Read(saved).WithForced(false);
        Assert.Empty(AdminPlaybackSettingsRules.Validate(new Dictionary<string, string> { [Key] = draft }, [Key]));
        using var document = JsonDocument.Parse(draft);
        var root = document.RootElement;
        Assert.Equal(JsonValueKind.Null, root.GetProperty(NewProfileSubtitles.LanguageKey).ValueKind);
        Assert.Equal("off", root.GetProperty(NewProfileSubtitles.ModeKey).GetString());
        Assert.Equal("small", root.GetProperty(NewProfileSubtitles.StyleKey).GetProperty("fontSize").GetString());
        Assert.False(root.GetProperty(NewProfileSubtitles.ForcedKey).GetBoolean());
    }

    [Fact]
    public void ChangingForcedPreservesLegacyLanguageAndOtherDefaultsUntilLanguageIsCorrected()
    {
        const string saved = """{"playback.subtitle_language":"German","playback.subtitle_mode":"off","playback.subtitle_appearance":{"fontSize":"small"}}""";
        var draft = NewProfileSubtitles.Read(saved).WithForced(false);
        var edited = NewProfileSubtitles.Read(draft);
        Assert.Equal("German", edited.Language);
        Assert.Equal("off", edited.Mode);
        Assert.Equal("small", edited.Style("fontSize"));
        Assert.False(edited.Forced);
        Assert.Contains(Key, AdminPlaybackSettingsRules.Validate(new Dictionary<string, string> { [Key] = draft }, [Key]).Keys);

        var corrected = edited.WithLanguage("de");
        Assert.True(NewProfileSubtitles.IsValid(corrected));
        var result = NewProfileSubtitles.Read(corrected);
        Assert.Equal(("de", "off", "small", false), (result.Language, result.Mode, result.Style("fontSize"), result.Forced));
        Assert.True(NewProfileSubtitles.IsValid(edited.WithLanguage(null)));
    }

    [Fact]
    public void FutureKeysAndEnumValuesSurviveAnEditOnAnOlderClient()
    {
        var value = NewProfileSubtitles.Read("""
            {"playback.subtitle_language":"es-MX","playback.subtitle_mode":"smart","playback.subtitle_brightness":{"enabled":true},
             "playback.subtitle_appearance":{"future":42,"position":"center","textOpacity":65}}
            """);
        var draft = NewProfileSubtitles.Read(value.WithForced(false)).WithAppearance("fontSize", "large");
        Assert.True(NewProfileSubtitles.IsValid(draft));
        using var document = JsonDocument.Parse(draft);
        var root = document.RootElement;
        Assert.True(root.GetProperty("playback.subtitle_brightness").GetProperty("enabled").GetBoolean());
        Assert.Equal("smart", root.GetProperty(NewProfileSubtitles.ModeKey).GetString());
        Assert.Equal("es-MX", root.GetProperty(NewProfileSubtitles.LanguageKey).GetString());
        var style = root.GetProperty(NewProfileSubtitles.StyleKey);
        Assert.Equal(42, style.GetProperty("future").GetInt32());
        Assert.Equal("center", style.GetProperty("position").GetString());
        Assert.Equal("center", NewProfileSubtitles.Read(draft).Style("position"));
        Assert.Equal(65, style.GetProperty("textOpacity").GetInt32());
    }

    [Theory]
    [InlineData("ca", true)]
    [InlineData("es-MX", true)]
    [InlineData("zh-Hant", true)]
    [InlineData("zh-Hant-TW", true)]
    [InlineData("pt_BR", true)]
    [InlineData("fil-PH", true)]
    [InlineData("es-419", true)]
    [InlineData("en-US-u-ca-gregory-x-test", true)]
    [InlineData("en-u-attr-kn", true)]
    [InlineData("en-t-de-Latn-DE", true)]
    [InlineData("en-t-a0-abc", true)]
    [InlineData("en-t-zh-Hant-m0-ungegn-u-ca-gregory", true)]
    [InlineData("German", false)]
    [InlineData("Deutsch", false)]
    [InlineData("English", false)]
    [InlineData("en-u", false)]
    [InlineData("en-u-12", false)]
    [InlineData("en-U-ca-gregory-a0", false)]
    [InlineData("en-t-a0", false)]
    [InlineData("en-T-fr-a0-x-test", false)]
    [InlineData("en-t-a0-abc-b1", false)]
    [InlineData("en-t-12-abc", false)]
    [InlineData("en-x", false)]
    [InlineData("en-US-GB", false)]
    [InlineData("en-a-test-A-test", false)]
    [InlineData("de-1901-1901", false)]
    [InlineData("es--MX", false)]
    [InlineData("invalid tag", false)]
    [InlineData("", false)]
    public void CustomSubtitleLanguageMatchesTheViewerPicker(string tag, bool allowed)
    {
        Assert.Equal(allowed, MediaLanguageCatalog.IsLanguageTag(tag));
        var snapshot = JsonSerializer.Serialize(new Dictionary<string, string> { [NewProfileSubtitles.LanguageKey] = tag });
        Assert.Equal(allowed, NewProfileSubtitles.IsValid(snapshot));
        if (allowed) Assert.Equal(tag, NewProfileSubtitles.Read(snapshot).Language);
    }

    [Theory]
    [InlineData("not JSON")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("""{"playback.subtitle_language":42}""")]
    [InlineData("""{"playback.subtitle_mode":42}""")]
    [InlineData("""{"playback.subtitle_mode":"always","playback.subtitle_mode":"off"}""")]
    [InlineData("""{"playback.show_forced_subtitles":"false"}""")]
    [InlineData("""{"playback.subtitle_appearance":{}}""")]
    [InlineData("""{"playback.subtitle_appearance":{"textOpacity":0}}""")]
    [InlineData("""{"playback.subtitle_appearance":{"fontColor":"red"}}""")]
    [InlineData("""{"playback.subtitle_appearance":{"position":"top","position":"bottom"}}""")]
    public void MalformedOldValuesKeepResetAvailableAndDoNotLeakIntoTheNextDraft(string raw)
    {
        var values = new Dictionary<string, string> { [Key] = raw };
        Assert.True(AdminPlaybackSettingsRules.Visible(Key, values, false, false));
        Assert.Empty(AdminPlaybackSettingsRules.Validate(values, []));
        Assert.Contains(Key, AdminPlaybackSettingsRules.Validate(values, [Key]).Keys);
        var safe = NewProfileSubtitles.Read(raw);
        Assert.Equal("auto", safe.Mode);
        Assert.Equal("""{"playback.subtitle_mode":"off"}""", safe.WithMode("off"));
        Assert.True(NewProfileSubtitles.IsValid("{}"));
    }

    [Fact]
    public void RebaseDistinguishesExplicitNoneFromOmissionAndProtectsConcurrentEditsFromReset()
    {
        var none = NewProfileSubtitles.Read("{}").WithLanguage("");
        var remote = NewProfileSubtitles.Read("{}").WithMode("off");
        var (merged, conflict) = NewProfileSubtitles.Rebase("{}", none, remote);
        Assert.False(conflict);
        using var result = JsonDocument.Parse(merged);
        Assert.Equal(JsonValueKind.Null, result.RootElement.GetProperty(NewProfileSubtitles.LanguageKey).ValueKind);
        Assert.Equal("off", result.RootElement.GetProperty(NewProfileSubtitles.ModeKey).GetString());
        Assert.True(NewProfileSubtitles.Rebase(remote, "{}", merged).Conflict);
        Assert.Equal((merged, false), NewProfileSubtitles.Rebase("{}", none, merged));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConflictReloadPreservesOtherAdminsChangesAndRequiresReviewForOverlaps(bool overlap)
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        var api = new AdminServerSettingsApi(kit.Client);
        using var store = new AdminServerSettingsStore(api, authority, AdminPlaybackSettingsRules.Keys, []);
        using var controller = new AdminPlaybackSettingsController(api, store, authority, false);
        var saved = """{"playback.subtitle_language":"fr","playback.subtitle_mode":"auto","playback.subtitle_appearance":{"position":"bottom","fontSize":"medium"}}""";
        var writes = 0;
        string? written = null;
        kit.Http.Respond = async (request, ct) =>
        {
            if (request.Method == HttpMethod.Put)
            {
                if (++writes == 1) return AdminMonitorKit.Json("""{"type":"precondition_failed","status":412}""", System.Net.HttpStatusCode.PreconditionFailed);
                Assert.Equal("\"settings-2\"", request.Headers.IfMatch.Single().ToString());
                using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                written = doc.RootElement.GetProperty("values").GetProperty(Key).GetString();
                var ack = AdminMonitorKit.Json(JsonSerializer.Serialize(new { values = new Dictionary<string, string?> { [Key] = written }, restart_required = false }));
                ack.Headers.ETag = new("\"settings-3\"");
                return ack;
            }
            var path = request.RequestUri!.AbsolutePath;
            var response = AdminMonitorKit.Json(path.EndsWith("effective") ? JsonSerializer.Serialize(new Dictionary<string, string> { [Key] = saved })
                : path.EndsWith("restart-keys") ? """{"keys":[],"prefixes":[]}""" : """{"configured":[],"managed_by_env":[]}""");
            response.Headers.ETag = new(writes == 0 ? "\"settings-1\"" : "\"settings-2\"");
            return response;
        };

        await controller.OpenAsync();
        var draft = NewProfileSubtitles.Read(saved).WithMode("always");
        controller.Set(Key, NewProfileSubtitles.Read(draft).WithAppearance("position", "top"));
        saved = """{"playback.subtitle_language":"es","playback.subtitle_mode":"auto","future":42,"playback.subtitle_appearance":{"position":"bottom","fontSize":"large","other":true}}""";
        if (overlap) saved = NewProfileSubtitles.Read(saved).WithAppearance("position", "lower-third");
        await controller.SaveAsync();
        Assert.True(controller.State.Conflict);
        await controller.ReloadAsync(true);
        Assert.Equal(overlap, controller.State.SubtitleConflict);
        Assert.Equal(saved, controller.State.PersistedValues[Key]);
        var merged = controller.State.Values[Key];
        var data = NewProfileSubtitles.Read(merged);
        Assert.Equal(("es", "always", "top", "large"), (data.Language, data.Mode, data.Style("position"), data.Style("fontSize")));
        using var result = JsonDocument.Parse(merged);
        Assert.Equal(42, result.RootElement.GetProperty("future").GetInt32());
        Assert.True(result.RootElement.GetProperty(NewProfileSubtitles.StyleKey).GetProperty("other").GetBoolean());
        if (overlap)
        {
            await controller.ReloadAsync(true);
            await controller.SaveAsync();
            Assert.Equal(1, writes);
            controller.ResolveSubtitleConflict(keepDraft: true);
        }
        await controller.SaveAsync();
        Assert.Equal(merged, written);
        Assert.Empty(controller.State.DirtyKeys);
    }

    [Fact]
    public async Task OnlyAdvertisedDefaultsUseTheRevisionCheckedSettingsWriteAndHiddenDraftsAreRetired()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        var api = new AdminServerSettingsApi(kit.Client);
        using var store = new AdminServerSettingsStore(api, authority, AdminPlaybackSettingsRules.Keys, []);
        using var controller = new AdminPlaybackSettingsController(api, store, authority, false);
        var snapshot = new Dictionary<string, string> { ["markers.mode"] = "both" };
        string? written = null, revision = null;
        kit.Http.Respond = async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Put)
            {
                revision = request.Headers.IfMatch.Single().ToString();
                using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var property = Assert.Single(doc.RootElement.GetProperty("values").EnumerateObject());
                Assert.Equal(Key, property.Name);
                written = snapshot[Key] = property.Value.GetString()!;
                var ack = AdminMonitorKit.Json(JsonSerializer.Serialize(new { values = snapshot, restart_required = false }));
                ack.Headers.ETag = new("\"settings-2\"");
                return ack;
            }
            var response = AdminMonitorKit.Json(path.EndsWith("effective") ? JsonSerializer.Serialize(snapshot)
                : path.EndsWith("restart-keys") ? """{"keys":[],"prefixes":[]}""" : """{"configured":[],"managed_by_env":[]}""");
            response.Headers.ETag = new("\"settings-1\"");
            return response;
        };

        await controller.OpenAsync();
        Assert.False(AdminPlaybackSettingsRules.Visible(Key, controller.State.Values, true, true));
        controller.Set(Key, "{}");
        Assert.Empty(controller.State.DirtyKeys);
        snapshot[Key] = "{}";
        await controller.ReloadAsync(true);
        Assert.True(AdminPlaybackSettingsRules.Visible(Key, controller.State.Values, false, false));
        var draft = NewProfileSubtitles.Read("{}").WithMode("always");
        controller.Set(Key, draft);
        await controller.SaveAsync();
        Assert.Equal(draft, written);
        Assert.Equal("\"settings-1\"", revision);
        Assert.Empty(controller.State.DirtyKeys);
        controller.Set(Key, "{}");
        await controller.SaveAsync();
        Assert.Equal("{}", written);
        Assert.Equal("\"settings-2\"", revision);

        controller.Set(Key, draft);
        controller.Set("markers.mode", "off");
        snapshot.Remove(Key);
        await controller.ReloadAsync(true);
        Assert.Equal("markers.mode", Assert.Single(controller.State.DirtyKeys));
        Assert.Empty(controller.State.Values[Key]);
    }
}
