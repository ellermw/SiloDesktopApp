using SiloPlayer.Core.Models;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public sealed class SiloCastDefaultTests
{
    [Fact]
    public void ReceiverKeepsImmediateAddressRefreshAndProbesCategoryTwicePerMinute()
    {
        DirectoryInfo? source = new(AppContext.BaseDirectory);
        while (source != null && !File.Exists(Path.Combine(source.FullName, "SiloPlayer.sln"))) source = source.Parent;
        Assert.NotNull(source);
        var receiver = File.ReadAllText(Path.Combine(source.FullName, "src", "SiloPlayer", "Services", "SiloCast", "SiloCastReceiverService.cs"));
        Assert.Contains("NetworkChange.NetworkAddressChanged += OnNetworkChanged;", receiver);
        Assert.Contains("OnNetworkChanged(object? sender, EventArgs e) => _ = RefreshSafelyAsync();", receiver);
        Assert.Contains("NetworkChange.NetworkAddressChanged -= OnNetworkChanged;", receiver);
        Assert.Contains("NetworkCategoryCheckInterval = TimeSpan.FromSeconds(30);", receiver);
        Assert.Contains("networkCheck = DateTimeOffset.UtcNow + NetworkCategoryCheckInterval;", receiver);
    }

    [Fact]
    public void FreshAndMissingPreferencesEnableCastButExplicitOffIsPreserved()
    {
        Assert.True(new AppSettings().SiloCastEnabled);
        var dir = Path.Combine(Path.GetTempPath(), "SiloPlayer.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "settings.json"), "{}");
            Assert.True(new SettingsService(dir).Load().SiloCastEnabled);
            File.WriteAllText(Path.Combine(dir, "settings.json"), "{\"siloCastEnabled\":false}");
            Assert.False(new SettingsService(dir).Load().SiloCastEnabled);
        }
        finally { File.Delete(Path.Combine(dir, "settings.json")); Directory.Delete(dir); }
    }
}
