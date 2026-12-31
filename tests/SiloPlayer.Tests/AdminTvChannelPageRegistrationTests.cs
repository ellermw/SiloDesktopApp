using System.Text.Json;
using System.Text.RegularExpressions;

namespace SiloPlayer.Tests;

/// <summary>The page of a channel is reachable through the production registration, only on a server that has it, and takes nothing for granted that belongs to another part of the app.</summary>
public sealed class AdminTvChannelPageRegistrationTests
{
    private const string Views = "src/SiloPlayer/Views/Admin/Tv/";

    private static string Read(string path) => File.ReadAllText(Path.Combine(TestRepository.Root, path.Replace('/', Path.DirectorySeparatorChar)));

    [Fact]
    public void TheProductionAppRegistersThePageBehindTheServersAnswer()
    {
        Assert.Contains("services.AddAdminTvChannelPage();", Read("src/SiloPlayer/App.xaml.cs"));
        var registration = Read(Views + "AdminTvChannelPageRegistration.cs");
        Assert.Contains("TryAddSingleton<AdminTvAvailability>()", registration);
        Assert.Contains("TryAddSingleton<AdminTvChannelPageApi>()", registration);
        Assert.Contains("new AdminPageRegistration(AdminRoute.TvChannelEditor, typeof(AdminTvChannelPage), () => availability.Current)", registration);
        // When a schedule was built is said in the account's own formats.
        Assert.Contains("AdminTvChannelPageText.DateAndTime = value => DateTimeDisplay.FormatDate(value, medium: true)", registration);
    }

    [Fact]
    public void EveryFileOfThePageIsAnApprovedAdminSurfaceAndThePageIsPackaged()
    {
        using var policy = JsonDocument.Parse(Read("docs/parity/admin-monitor-surfaces.json"));
        var approved = policy.RootElement.GetProperty("sourceFiles").EnumerateArray().Select(file => file.GetString()).ToHashSet();
        var files = Directory.EnumerateFiles(Path.Combine(TestRepository.Root, "src"), "AdminTvChannelPage*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(TestRepository.Root, file).Replace('\\', '/')).Where(file => !file.Contains("/obj/") && !file.Contains("/bin/")).ToArray();
        Assert.True(files.Length > 15, files.Length.ToString());
        Assert.All(files.Append(Views + "IAdminTvScheduleSection.cs"), file => Assert.Contains(file, approved));
        Assert.Contains("'Views/Admin/Tv/AdminTvChannelPage.xbf',", Read("installer/build.ps1"));
    }

    [Fact]
    public void WhatTheChannelPlaysIsAskedForAndNotAssumed()
    {
        var page = Read(Views + "AdminTvChannelPage.cs");
        Assert.Contains("GetService<IAdminTvScheduleSectionFactory>()", page);
        Assert.DoesNotContain("GetRequiredService<IAdminTvScheduleSectionFactory>", page);
        // A save on its way keeps the page without a question.
        Assert.Contains("public Task<bool> CanLeaveAsync() => Stays ? Task.FromResult(false)", page);
    }

    /// <summary>The seam is the text both units were given: the section of the other one fits as it is.</summary>
    [Fact]
    public void TheSeamOfTheScheduleSectionHasEveryMemberTheSaveNeeds()
    {
        static IEnumerable<string> Members(string source) => Regex.Matches(source, @"^    (?:event \S+|[\w<>?.]+) (\w+)(?: \{ get; \}|;|\()", RegexOptions.Multiline).Select(match => match.Groups[1].Value);
        var section = Members(Read(Views + "IAdminTvScheduleSection.cs")).ToHashSet();
        var draft = Members(Read("src/SiloPlayer.Core/Services/Admin/IAdminTvScheduleDraft.cs")).ToArray();
        Assert.True(draft.Length >= 10, string.Join(", ", draft));
        Assert.All(draft, member => Assert.Contains(member, section));
        Assert.Superset(new HashSet<string> { "Root", "ShowChannel", "FormatTime", "FocusStart", "FocusSources", "FocusLibraries" }, section);
    }

    /// <summary>A link to a page of another part of the app is drawn only when that page is there.</summary>
    [Theory]
    [InlineData("AdminTvChannelPageForm.cs", "host.CanOpen(Href)")]
    [InlineData("AdminTvChannelPageLive.cs", "host.CanOpen(GuidesHref)")]
    [InlineData("AdminTvChannelPageLive.cs", "Host.CanOpen(href)")]
    public void LinksAskForTheirPageFirst(string file, string asks) => Assert.Contains(asks, Read(Views + file));

    /// <summary>Pages change in place, and nothing on this one slides, grows or fades in but a logo in its own box.</summary>
    [Fact]
    public void NothingOnThePageMovesByItself()
    {
        foreach (var file in Directory.EnumerateFiles(Path.Combine(TestRepository.Root, Views), "AdminTvChannelPage*.cs"))
            foreach (var motion in new[] { "Storyboard", "ThemeTransition", "Expander", "OpacityTransition", "TranslationTransition" })
                Assert.DoesNotContain(motion, File.ReadAllText(file));
        Assert.Contains("AnimationDesired = false", Read(Views + "AdminTvChannelPage.cs"));
    }
}
