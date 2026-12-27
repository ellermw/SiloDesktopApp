using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

/// <summary>Every request names the app's release (official #6691): the same value playback start reports.</summary>
public sealed class UpdateClientIdentityVersionHeaderTests
{
    [Theory]
    [InlineData("1.2.3137-beta.1+4c1f0a9", "1.2.3137-beta.1")]
    [InlineData("1.2.3137", "1.2.3137")]
    [InlineData(" 1.2.3137 ", "1.2.3137")]
    [InlineData("+4c1f0a9", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void The_release_is_the_product_version_without_build_metadata(string? productVersion, string? release)
        => Assert.Equal(release, InstalledClientVersion.FromProductVersion(productVersion));

    [Fact]
    public void The_app_sends_it_from_startup_and_playback_start_reports_the_same()
    {
        var app = File.ReadAllText(Path.Combine(TestRepository.Root, "src", "SiloPlayer", "App.xaml.cs")).ReplaceLineEndings("\n");
        Assert.Contains("SiloApiClient.DefaultClientName,\n                SiloPlayer.Core.Services.InstalledClientVersion.Current);", app);
        var playback = File.ReadAllText(Path.Combine(TestRepository.Root, "src", "SiloPlayer.Core", "Services", "PlaybackManager.cs"));
        Assert.Contains("s_appVersion = InstalledClientVersion.Current ?? \"unknown\";", playback);
    }
}
