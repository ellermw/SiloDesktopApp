using System.Text.Json;
using System.Text.RegularExpressions;

namespace SiloPlayer.Tests;

/// <summary>The schedule section reaches the channel's page through the production registration, and stays apart from it: it has no page of its own.</summary>
public sealed class AdminTvScheduleRegistrationTests
{
    private const string Views = "src/SiloPlayer/Views/Admin/Tv/";
    private static string Read(string path) => File.ReadAllText(Path.Combine(TestRepository.Root, path.Replace('/', Path.DirectorySeparatorChar)));

    [Fact]
    public void TheProductionAppRegistersTheSectionForThePageToAskFor()
    {
        Assert.Contains("services.AddAdminTvSchedule();", Read("src/SiloPlayer/App.xaml.cs"));
        var registration = Read(Views + "AdminTvScheduleRegistration.cs");
        Assert.Contains("TryAddSingleton<AdminTvScheduleApi>()", registration);
        Assert.Contains("TryAddSingleton<IAdminTvScheduleSectionFactory, AdminTvScheduleSectionFactory>()", registration);
        Assert.DoesNotContain("AdminPageRegistration(", registration);
    }

    [Fact]
    public void ThePreviewsOwnNewsIsNotThePages()
    {
        var section = Read(Views + "AdminTvScheduleSection.cs");
        Assert.Contains("_section.Preview.Changed += QueuePane", section);
        Assert.Matches(new Regex(@"void OnChanged\(\) => Changed\?\.Invoke\(\);"), section);
        Assert.Single(Regex.Matches(section, @"Changed\?\.Invoke"));
        // The minimum guide duration is known before the first preview is asked for.
        Assert.True(section.IndexOf("_section.SetGuideMin(", StringComparison.Ordinal) < section.IndexOf("_section.Start();", StringComparison.Ordinal));
    }

    [Fact]
    public void TheSectionsSeamIsAnApprovedAdminSurface()
    {
        using var surfaces = JsonDocument.Parse(Read("docs/parity/admin-monitor-surfaces.json"));
        Assert.Contains(Views + "IAdminTvScheduleSection.cs", surfaces.RootElement.GetProperty("sourceFiles").EnumerateArray().Select(file => file.GetString()));
    }
}
