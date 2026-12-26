using System.Text.Json;

namespace SiloPlayer.Tests;

/// <summary>Live › Settings is reachable through the production registration, only on a server that has it, and is packaged.</summary>
public sealed class AdminLiveTvSettingsRegistrationTests
{
    private static string Read(string path) => File.ReadAllText(Path.Combine(TestRepository.Root, path.Replace('/', Path.DirectorySeparatorChar)));

    [Fact]
    public void TheProductionAppRegistersThePageBehindTheServersAnswer()
    {
        Assert.Contains("services.AddAdminLiveTvSettings();", Read("src/SiloPlayer/App.xaml.cs"));
        var registration = Read("src/SiloPlayer/Views/Admin/Tv/AdminLiveTvSettingsRegistration.cs");
        Assert.Contains("TryAddSingleton<AdminTvAvailability>()", registration);
        Assert.Contains("new AdminPageRegistration(AdminRoute.LiveTvSettings, typeof(AdminLiveTvSettingsPage), () => availability.Current)", registration);
    }

    [Fact]
    public void EveryFileOfThePageIsApprovedAndItsPageIsPackaged()
    {
        using var policy = JsonDocument.Parse(Read("docs/parity/admin-monitor-surfaces.json"));
        var approved = policy.RootElement.GetProperty("sourceFiles").EnumerateArray().Select(file => file.GetString()).ToHashSet();
        var files = Directory.EnumerateFiles(Path.Combine(TestRepository.Root, "src"), "AdminLiveTv*", SearchOption.AllDirectories).ToArray();
        Assert.NotEmpty(files);
        Assert.All(files.Where(file => !file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)),
            file => Assert.Contains(Path.GetRelativePath(TestRepository.Root, file).Replace('\\', '/'), approved));
        Assert.Contains("'Views/Admin/Tv/AdminLiveTvSettingsPage.xbf',", Read("installer/build.ps1"));
    }
}
