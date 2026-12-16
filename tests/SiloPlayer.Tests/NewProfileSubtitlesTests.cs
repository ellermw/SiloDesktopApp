using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

public sealed class NewProfileSubtitlesTests
{
    private const string Key = NewProfileSubtitles.Key;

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

    [Theory]
    [InlineData("not JSON")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("""{"playback.subtitle_language":42}""")]
    [InlineData("""{"playback.subtitle_mode":"default"}""")]
    [InlineData("""{"playback.subtitle_mode":"always","playback.subtitle_mode":"off"}""")]
    [InlineData("""{"playback.show_forced_subtitles":"false"}""")]
    [InlineData("""{"playback.subtitle_appearance":{}}""")]
    [InlineData("""{"playback.subtitle_appearance":{"textOpacity":0}}""")]
    [InlineData("""{"playback.subtitle_appearance":{"fontColor":"red"}}""")]
    [InlineData("""{"playback.subtitle_appearance":{"position":"top","position":"bottom"}}""")]
    [InlineData("""{"playback.subtitle_brightness":{}}""")]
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
