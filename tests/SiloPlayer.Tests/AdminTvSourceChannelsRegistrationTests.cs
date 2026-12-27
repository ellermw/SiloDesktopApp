using System.Text.Json;

namespace SiloPlayer.Tests;

/// <summary>A source's channels are registered behind the interface its page asks for, and everything of another page is asked for first.</summary>
public sealed class AdminTvSourceChannelsRegistrationTests
{
    private const string Folder = "src/SiloPlayer/Views/Admin/Tv/";
    private static string Read(string path) => File.ReadAllText(Path.Combine(TestRepository.Root, path.Replace('/', Path.DirectorySeparatorChar)));

    private static string[] Files() =>
    [
        .. new[] { "AdminTvSourceChannel*", "AdminTvGuidePicker*", "AdminTvGuideOfferList*", "AdminTvGroupCollection*", "AdminTvSourceAddToCollection*", "IAdminTvSourceChannels*" }
            .SelectMany(pattern => Directory.EnumerateFiles(Path.Combine(TestRepository.Root, "src", "SiloPlayer", "Views", "Admin", "Tv"), pattern))
            .Select(file => Path.GetRelativePath(TestRepository.Root, file).Replace('\\', '/')).Distinct(),
    ];

    [Fact]
    public void TheProductionAppRegistersTheSectionBehindItsSeam()
    {
        Assert.Contains("services.AddAdminTvSourceChannels();", Read("src/SiloPlayer/App.xaml.cs"));
        var registration = Read(Folder + "AdminTvSourceChannelsRegistration.cs");
        Assert.Contains("TryAddSingleton<AdminTvSourceChannelsApi>()", registration);
        Assert.Contains("TryAddSingleton<IAdminTvSourceChannelsFactory>", registration);
        // The account's date and time formats are followed.
        Assert.Contains("AdminTvSourceChannelsText.DateAndTime = value => DateTimeDisplay.FormatDate(value, medium: true)", registration);
        // It is a section of the source's page, not a page.
        Assert.DoesNotContain("AdminPageRegistration", registration);
    }

    [Fact]
    public void TheProductionAppRegistersAndPackagesTheSourcesHost()
    {
        Assert.Contains("services.AddAdminTvSources();", Read("src/SiloPlayer/App.xaml.cs"));
        Assert.Contains("new AdminPageRegistration(AdminRoute.TvSources, typeof(AdminTvSourcesPage), () => availability.Current)", Read(Folder + "AdminTvSourcesRegistration.cs"));
        Assert.Contains("CanOpen(ImportSource)", Read(Folder + "AdminTvChannelsPage.Setup.cs"));
        Assert.Contains("'Views/Admin/Tv/AdminTvSourcesPage.xbf',", Read("installer/build.ps1"));
    }

    /// <summary>The source's page is written apart from this section, against the same file: neither may change it alone.</summary>
    [Fact]
    public void TheSeamIsTheOneTheSourcePageIsWrittenAgainst()
    {
        var seam = Read(Folder + "IAdminTvSourceChannels.cs");
        foreach (var line in new[]
        {
            "internal sealed record AdminTvSourceChannelsContext(MonitorAuthorityLease Owner, Page Page, string SourceId, Action SourceChanged);",
            "    IAdminTvSourceChannels Create(AdminTvSourceChannelsContext context);", "internal interface IAdminTvSourceChannels : IDisposable", "    FrameworkElement Root { get; }",
            "    void Show(JsonObject source, IReadOnlyList<JsonObject> guideSources);", "    void ChannelsAdded();", "    void MatchNow();",
        }) Assert.Contains(line, seam);
    }

    [Fact]
    public void EveryFileOfTheSectionIsAnApprovedAdminSurface()
    {
        using var policy = JsonDocument.Parse(Read("docs/parity/admin-monitor-surfaces.json"));
        var approved = policy.RootElement.GetProperty("sourceFiles").EnumerateArray().Select(file => file.GetString()).ToHashSet();
        var files = Files();
        Assert.True(files.Length >= 15, files.Length + " files");
        Assert.All(files, file => Assert.Contains(file, approved));
    }

    [Fact]
    public void PagesOfOtherPartsOfTheAppAreAskedForAndNotAssumed()
    {
        var section = Read(Folder + "AdminTvSourceChannelsSection.cs");
        Assert.Contains("CanOpen(GuideHref(guide.Id))", section);
        Assert.Contains("AdminShellPage.CanOpenHref(shared)", section);
    }

    /// <summary>Nothing slides or fades into the section, and no dialog or flyout of it moves as it opens.</summary>
    [Fact]
    public void NothingOfTheSectionIsAnimated()
    {
        Assert.All(Files(), file =>
        {
            var source = Read(file);
            Assert.DoesNotContain("Storyboard", source);
            Assert.DoesNotContain("ThemeTransition", source);
            Assert.DoesNotContain("AreOpenCloseAnimationsEnabled = true", source);
        });
        Assert.Contains("AreOpenCloseAnimationsEnabled = false", Read(Folder + "AdminTvGuidePicker.cs"));
    }
}
