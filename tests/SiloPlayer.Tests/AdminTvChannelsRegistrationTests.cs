using System.Text.Json;

namespace SiloPlayer.Tests;

/// <summary>Live › Channels is reachable through the production registration, only on a server that has it, and every link of it asks for its page first.</summary>
public sealed class AdminTvChannelsRegistrationTests
{
    private static string Read(string path) => File.ReadAllText(Path.Combine(TestRepository.Root, path.Replace('/', Path.DirectorySeparatorChar)));

    [Fact]
    public void TheProductionAppRegistersThePageBehindTheServersAnswer()
    {
        Assert.Contains("services.AddAdminTvChannels();", Read("src/SiloPlayer/App.xaml.cs"));
        var registration = Read("src/SiloPlayer/Views/Admin/Tv/AdminTvChannelsRegistration.cs");
        Assert.Contains("TryAddSingleton<AdminTvAvailability>()", registration);
        Assert.Contains("TryAddSingleton<AdminTvChannelsApi>()", registration);
        Assert.Contains("new AdminPageRegistration(AdminRoute.TvChannels, typeof(AdminTvChannelsPage), () => availability.Current)", registration);
    }

    [Fact]
    public void EveryFileOfThePageIsAnApprovedAdminSurface()
    {
        using var policy = JsonDocument.Parse(Read("docs/parity/admin-monitor-surfaces.json"));
        var approved = policy.RootElement.GetProperty("sourceFiles").EnumerateArray().Select(file => file.GetString()).ToHashSet();
        var files = Directory.EnumerateFiles(Path.Combine(TestRepository.Root, "src", "SiloPlayer", "Views", "Admin", "Tv"), "AdminTvChannel*").ToArray();
        Assert.NotEmpty(files);
        Assert.All(files, file => Assert.Contains(Path.GetRelativePath(TestRepository.Root, file).Replace('\\', '/'), approved));
        Assert.Contains("src/SiloPlayer/Views/Admin/AdminShellPage.TvTabs.cs", approved);
        // The packaging check refuses a compiled Admin page that is not in its list.
        Assert.Contains("'Views/Admin/Tv/AdminTvChannelsPage.xbf',", Read("installer/build.ps1"));
    }

    [Fact]
    public void WhatBelongsToAnotherPartOfTheAppIsAskedForAndNotAssumed()
    {
        var setup = Read("src/SiloPlayer/Views/Admin/Tv/AdminTvChannelsPage.Setup.cs");
        // A template is taken by the page of a new channel only with the section for what it plays.
        Assert.Contains("CanBuild => CanOpen(NewChannel) && App.Services.GetService<IAdminTvScheduleSectionFactory>() != null", setup);
        Assert.Contains("CanOpen(\"/admin/live/sources\")", setup);
        Assert.Contains("GetService<IAdminTvGenreChannels>()", setup);
        var page = Read("src/SiloPlayer/Views/Admin/Tv/AdminTvChannelsPage.cs");
        Assert.Contains("GetService<ILivePage>() != null", page);
        Assert.DoesNotContain("GetRequiredService<ILivePage>", page);
    }

    /// <summary>The menu's icons are files: a name without one draws nothing.</summary>
    [Theory]
    [InlineData("settings")]
    [InlineData("arrow-up-down")]
    [InlineData("rotate-ccw")]
    [InlineData("copy")]
    public void TheMenusOfTheListHaveTheirIcons(string icon)
    {
        Assert.Contains($"\"{icon}\"", Read("src/SiloPlayer/Views/Admin/Tv/AdminTvChannelsPage.Rows.cs"));
        Assert.StartsWith("<!-- Lucide 0.576.0", Read($"src/SiloPlayer/Assets/Icons/{icon}.svg"));
    }
}
