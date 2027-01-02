using System.Text.Json.Nodes;
using SiloPlayer.Core.Services.Admin.Users;
using static SiloPlayer.Core.Services.Admin.Users.AdminUserSubtitlePreferences;

namespace SiloPlayer.Tests;

public sealed class AdminUserSubtitlePreferencesTests
{
    private static JsonObject Definition(string key, string? defaultValue = null) => new()
    {
        ["key"] = key,
        ["default_value"] = defaultValue,
        ["resolution_order"] = new JsonArray("profile_series", "profile_library", "profile_device", "profile", "default"),
    };

    private static JsonObject Stored(AdminUserSettingIdentity identity, string key, string? value)
    {
        var row = identity.ToRow();
        row["key"] = key;
        row["value"] = value;
        return row;
    }

    [Fact]
    public void GroupsSubtitleRowsInSelectionOrderAtTheFirstManifestPosition()
    {
        JsonObject[] definitions =
        [
            Definition("first"), Definition(Forced), Definition("second"), Definition(Fallback),
            Definition(Language), Definition(Mode), Definition("last"),
        ];
        Assert.Equal(new[] { "first", Mode, Language, Fallback, Forced, "second", "last" }, InDisplayOrder(definitions).Select(row => row.Text("key")));
        Assert.Equal(new[] { "first", Language, "last" }, InDisplayOrder([definitions[0], definitions[4], definitions[6]]).Select(row => row.Text("key")));
    }

    [Theory]
    [InlineData("auto", null, true, false, true, true)]
    [InlineData("always", "", true, false, true, true)]
    [InlineData("always", "und", true, false, true, true)]
    [InlineData("auto", "UnD", true, false, true, true)]
    [InlineData("auto", "unknown", true, false, true, true)]
    [InlineData("auto", "original", true, false, true, true)]
    [InlineData("auto", "x-silo-original", true, false, true, true)]
    [InlineData("always", "yue-Hant", false, false, false, false)]
    [InlineData("off", "en", false, true, true, false)]
    [InlineData("auto", "pt-BR", false, false, false, false)]
    public void ProfileUsesExactStoredModeAndLanguage(string mode, string? language,
        bool note, bool preferredUnused, bool fallbackUnused, bool prompt)
    {
        var profile = new AdminUserSettingIdentity("profile", "p2");
        var usage = Inspect(profile, [Definition(Mode, "auto"), Definition(Language)],
            [Stored(profile, Mode, mode), Stored(profile, Language, language)]);
        Assert.Equal(new Usage(note, preferredUnused, fallbackUnused, prompt), usage);
    }

    [Fact]
    public void MalformedOrMissingValuesAreNotExplicitNone()
    {
        var profile = new AdminUserSettingIdentity("profile", "p2");
        var device = new AdminUserSettingIdentity("profile_device", "p2", DeviceId: "tv-1");
        var mode = Definition(Mode, "auto");
        var language = Definition(Language);
        var stored = Stored(profile, Language, null);
        Assert.True(Inspect(device, [mode, language], [stored]).PromptForAlways);
        stored["value"] = false;
        var unknown = new Usage(false, false, false, false, LanguageUnknown: true);
        Assert.Equal(unknown, Inspect(device, [mode, language], [stored]));
        Assert.Equal(unknown, Inspect(profile, [mode, language], [stored]));
        stored.Remove("value");
        Assert.Equal(unknown, Inspect(device, [mode, language], [stored]));
        language["default_value"] = 17;
        Assert.Equal(unknown, Inspect(device, [mode, language], []));
        language.Remove("default_value");
        Assert.Equal(unknown, Inspect(device, [mode, language], []));

        var badMode = Stored(profile, Mode, null);
        badMode["value"] = false;
        Assert.False(Inspect(device, [mode, Definition(Language)], [badMode]).LacksLanguage);
        mode["default_value"] = new JsonObject();
        Assert.False(Inspect(device, [mode, Definition(Language)], []).LacksLanguage);
    }

    [Fact]
    public void LibraryResetDescribesDeviceVariationAndTheUnderlyingProfileOrDefault()
    {
        var profile = new AdminUserSettingIdentity("profile", "p2");
        var library = new AdminUserSettingIdentity("profile_library", "p2", LibraryId: "17");
        var device = new AdminUserSettingIdentity("profile_device", "p2", DeviceId: "tv-1");
        var deviceRow = Stored(device, Language, "en");
        var destination = ResolveInheritance(Definition(Language), library, [deviceRow, Stored(profile, Language, "fr")]);
        Assert.Equal("fr", destination.Value!.GetValue<string>());
        Assert.Equal("Primary: French or per device", destination.Describe("Primary", "French", preview: false));
        destination = ResolveInheritance(Definition(Language), library, [deviceRow]);
        Assert.Equal("App default: None or per device", destination.Describe("Primary", "None", preview: false));
    }

    [Fact]
    public void ExactNoneOverridesInheritanceAndSiblingOverridesOnlyAffectApplicableLevels()
    {
        var profile = new AdminUserSettingIdentity("profile", "p2");
        var library = new AdminUserSettingIdentity("profile_library", "p2", LibraryId: "17");
        var device = new AdminUserSettingIdentity("profile_device", "p2", DeviceId: "tv-1");
        var otherProfile = new AdminUserSettingIdentity("profile", "other");
        JsonObject[] definitions = [Definition(Mode, "auto"), Definition(Language, "en")];
        JsonObject[] rows = [Stored(profile, Language, null), Stored(device, Language, "fr"), Stored(otherProfile, Language, "es")];

        Assert.Null(InheritedValue(definitions[1], library, rows));
        Assert.Equal(new Usage(true, false, true, true), Inspect(profile, definitions, rows));
        Assert.Equal(new Usage(false, false, false, true), Inspect(library, definitions, rows));
        Assert.Equal(new Usage(true, false, true, true), Inspect(library, definitions, [rows[0], rows[2]]));
        Assert.Equal(new Usage(false, false, false, false), Inspect(device, definitions, rows));

        var series = new AdminUserSettingIdentity("profile_series", "p2", SeriesId: "tv:55");
        Assert.False(Inspect(series, definitions, [rows[0]]).LacksLanguage);
    }
}
