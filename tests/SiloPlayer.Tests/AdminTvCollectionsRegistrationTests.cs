using System.Text.Json;

namespace SiloPlayer.Tests;

/// <summary>Live › Channel collections is reachable through the production registration, only on a server that has it, and asks for another page before it links to it.</summary>
public sealed class AdminTvCollectionsRegistrationTests
{
    private const string Views = "src/SiloPlayer/Views/Admin/Tv/";

    private static string Read(string path) => File.ReadAllText(Path.Combine(TestRepository.Root, path.Replace('/', Path.DirectorySeparatorChar)));

    [Fact]
    public void TheProductionAppRegistersThePageBehindTheServersAnswer()
    {
        Assert.Contains("services.AddAdminTvCollections();", Read("src/SiloPlayer/App.xaml.cs"));
        var registration = Read(Views + "AdminTvCollectionsRegistration.cs");
        Assert.Contains("TryAddSingleton<AdminTvAvailability>()", registration);
        Assert.Contains("TryAddSingleton<AdminTvCollectionsApi>()", registration);
        Assert.Contains("new AdminPageRegistration(AdminRoute.TvCollections, typeof(AdminTvCollectionsPage), () => availability.Current)", registration);
    }

    [Fact]
    public void EveryFileOfThePageIsAnApprovedAdminSurface()
    {
        using var policy = JsonDocument.Parse(Read("docs/parity/admin-monitor-surfaces.json"));
        var approved = policy.RootElement.GetProperty("sourceFiles").EnumerateArray().Select(file => file.GetString()).ToHashSet();
        var files = Directory.EnumerateFiles(Path.Combine(TestRepository.Root, "src"), "AdminTvCollection*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(TestRepository.Root, file).Replace('\\', '/')).Where(file => !file.Contains("/obj/") && !file.Contains("/bin/")).ToArray();
        Assert.Contains(Views + "AdminTvCollectionsPage.xaml", files);
        Assert.All(files, file => Assert.Contains(file, approved));
        // The packaging check refuses a compiled Admin page that is not in its list.
        Assert.Contains("'Views/Admin/Tv/AdminTvCollectionsPage.xbf',", Read("installer/build.ps1"));
    }

    [Fact]
    public void EveryAdminPageIsInThePublishedResourceAllowlist()
    {
        var app = Path.Combine(TestRepository.Root, "src", "SiloPlayer");
        var script = Read("installer/build.ps1");
        var start = script.IndexOf("$ApprovedMonitorPublishedResources = @(", StringComparison.Ordinal);
        var allowed = script[start..script.IndexOf(')', start)];
        foreach (var file in Directory.EnumerateFiles(Path.Combine(app, "Views", "Admin"), "*.xaml", SearchOption.AllDirectories))
        {
            var resource = Path.ChangeExtension(Path.GetRelativePath(app, file), ".xbf").Replace('\\', '/');
            Assert.Contains($"'{resource}'", allowed);
        }
    }

    [Fact]
    public void ALinkToAnotherPageIsOnlyDrawnWhenItIsThere()
    {
        Assert.Contains("else if (CanOpen(href)) Item(Text.T(\"collections.link.openSource\")", Read(Views + "AdminTvCollectionsPage.Contents.cs"));
        Assert.Contains("!CanOpen(AdminTvCollectionLinks.AccessSettings)", Read(Views + "AdminTvCollectionsPage.Reach.cs"));
    }

    /// <summary>A list that can hold thousands has views only for the rows in sight, and the page never blocks or animates its arrival.</summary>
    [Fact]
    public void LongListsAreVirtualizedAndNothingSlidesIn()
    {
        Assert.Contains("ItemsRepeater Root { get; } = new()", Read(Views + "AdminTvCollectionsUi.cs"));
        Assert.Contains("AdminTvCollectionList<AdminTvCollectionAccountView>", Read(Views + "AdminTvCollectionsPage.Grants.cs"));
        Assert.Contains("AdminTvCollectionList<AdminTvCollectionGroupChoiceRow>", Read(Views + "AdminTvCollectionsPage.Add.cs"));
        foreach (var file in Directory.EnumerateFiles(Path.Combine(TestRepository.Root, "src", "SiloPlayer", "Views", "Admin", "Tv"), "AdminTvCollection*.cs"))
        {
            var text = File.ReadAllText(file);
            Assert.DoesNotContain("ThemeTransition", text);
            Assert.DoesNotContain("Storyboard", text);
            Assert.DoesNotContain(".Result", text);
            Assert.DoesNotContain(".Wait()", text);
        }
    }
}
