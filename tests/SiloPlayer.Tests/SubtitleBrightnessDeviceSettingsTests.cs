using System.Text.Json;
using SiloPlayer.Core.Models.Settings;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

/// <summary>Official #5994: Your Devices lists subtitle brightness only from settings revision 32.</summary>
public sealed class SubtitleBrightnessDeviceSettingsTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(30)]
    [InlineData(31)]
    public void Older_servers_do_not_list_subtitle_brightness(int revision) =>
        Assert.DoesNotContain(DeviceSettingDisplay.ForRevision(revision), definition => definition.Key == SubtitlePreferences.BrightnessKey);

    [Fact]
    public void Revision_32_lists_subtitle_brightness_as_a_subtitles_panel()
    {
        var definition = Assert.Single(DeviceSettingDisplay.ForRevision(32), item => item.Key == SubtitlePreferences.BrightnessKey);
        Assert.Equal("panel", definition.Control);
        Assert.Equal("Subtitles", definition.Group);
        Assert.Equal("object", definition.Type);
        Assert.Equal("Subtitle brightness", definition.Label);
        Assert.Equal("Set separate subtitle brightness for SDR, HDR, and Dolby Vision playback.", definition.Description);
        Assert.False(definition.ProfileFirst);
        Assert.Equal(SubtitleBrightness.Default, SubtitleBrightness.Parse(definition.Data.GetProperty("default_value")));
        Assert.Equal(["profile", "profile_device"], definition.Data.GetProperty("allowed_scopes").EnumerateArray().Select(scope => scope.GetString()));
        Assert.True(definition.AppliesTo("Windows"));
        Assert.True(definition.AppliesTo("Android TV"));
    }

    [Fact]
    public void Brightness_follows_subtitle_appearance_in_the_device_list()
    {
        var keys = DeviceSettingDisplay.ForRevision(32).Select(definition => definition.Key).ToList();
        Assert.Equal(keys.IndexOf(SubtitlePreferences.AppearanceKey) + 1, keys.IndexOf(SubtitlePreferences.BrightnessKey));
    }
}
