using System.Text.Json;
using System.Text.RegularExpressions;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

/// <summary>Live › Sources is reachable through the production registration, only on a server that has it, and every link of it asks for its page first.</summary>
public sealed class AdminTvSourcesRegistrationTests
{
    private const string Folder = "src/SiloPlayer/Views/Admin/Tv/";
    private static string Read(string path) => File.ReadAllText(Path.Combine(TestRepository.Root, path.Replace('/', Path.DirectorySeparatorChar)));

    private static string[] Files() =>
    [
        .. Directory.EnumerateFiles(Path.Combine(TestRepository.Root, "src", "SiloPlayer", "Views", "Admin", "Tv"))
            .Where(file => Regex.IsMatch(Path.GetFileName(file), "^I?AdminTv(Source|GuideSource|NewSource|FollowedGroups)")),
    ];

    [Fact]
    public void TheProductionAppRegistersBothPagesBehindTheServersAnswer()
    {
        Assert.Contains("services.AddAdminTvSources();", Read("src/SiloPlayer/App.xaml.cs"));
        var registration = Read(Folder + "AdminTvSourcesRegistration.cs");
        Assert.Contains("TryAddSingleton<AdminTvAvailability>()", registration);
        Assert.Contains("new AdminPageRegistration(AdminRoute.TvSources, typeof(AdminTvSourcesPage), () => availability.Current)", registration);
        Assert.Contains("new AdminPageRegistration(AdminRoute.TvGuideSource, typeof(AdminTvGuideSourcePage), () => availability.Current)", registration);
        Assert.Contains("AddSingleton<IAdminNavBadgeSource>(provider => provider.GetRequiredService<AdminTvSourceAttention>())", registration);
        // Dates and times of these pages follow the account's formats.
        Assert.Contains("AdminTvSourcesText.DateAndTime = value => DateTimeDisplay.FormatDate(value, medium: true)", registration);
        Assert.Contains("AdminTvSourcesText.TimeOfDay = value => DateTimeDisplay.FormatTime(value)", registration);
    }

    [Fact]
    public void EveryFileOfThePagesIsAnApprovedAdminSurfaceOnce()
    {
        using var policy = JsonDocument.Parse(Read("docs/parity/admin-monitor-surfaces.json"));
        var listed = policy.RootElement.GetProperty("sourceFiles").EnumerateArray().Select(file => file.GetString()!).ToArray();
        var files = Files();
        Assert.True(files.Length > 20);
        Assert.All(files, file => Assert.Single(listed, name => name == Path.GetRelativePath(TestRepository.Root, file).Replace('\\', '/')));
        // These two came with the other Live pages, each of which lists them.
        Assert.Contains("src/SiloPlayer.Core/Services/Admin/AdminTvAvailability.cs", listed);
        Assert.Contains("src/SiloPlayer.Core/Services/Admin/AdminTvNavigation.cs", listed);
        // The packaging check refuses a compiled Admin page that is not in its list.
        var installer = Read("installer/build.ps1");
        Assert.Contains("'Views/Admin/Tv/AdminTvSourcesPage.xbf',", installer);
        Assert.Contains("'Views/Admin/Tv/AdminTvGuideSourcePage.xbf',", installer);
    }

    [Fact]
    public void EveryAdminPageIsInThePublishedResourceAllowList()
    {
        var app = Path.Combine(TestRepository.Root, "src", "SiloPlayer");
        var approved = Regex.Match(Read("installer/build.ps1"), @"\$ApprovedMonitorPublishedResources = @\(([^)]*)\)").Groups[1].Value;
        foreach (var page in Directory.EnumerateFiles(Path.Combine(app, "Views", "Admin"), "*.xaml", SearchOption.AllDirectories))
        {
            var resource = Path.ChangeExtension(Path.GetRelativePath(app, page), ".xbf").Replace('\\', '/');
            Assert.Contains("'" + resource + "'", approved);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void SourceManagementIncludesDisabledChannels(int enabled)
    {
        var source = AdminTvSourcesServer.Record(("enabled_count", enabled), ("present_enabled_count", enabled));
        Assert.True(source.Enabled && source.ChannelCount > enabled);
        Assert.True(AdminRouteCatalog.TryResolve(AdminTvSourcesLinks.ChannelsOf(source.Id), out var route));
        var choice = AdminTvChannelChoice.FromRoute(route.Request).Choice;
        Assert.Equal(AdminTvChannelState.All, choice.State);
        var filter = AdminTvChannelFilter.From(choice);
        Assert.Equal("source_id=s1", string.Join('&', filter.ToQuery().Select(pair => pair.Key + "=" + pair.Value)));
    }

    [Fact]
    public void WhatBelongsToAnotherPartOfTheAppIsAskedForAndNotAssumed()
    {
        var source = Read(Folder + "AdminTvSourceDetailView.cs");
        Assert.Contains("GetService<IAdminTvSourceChannelsFactory>() is { } factory", source);
        // Without the section of the channels: a line that counts them, and the channel list when there is one.
        Assert.Contains("Host.Opener(AdminTvSourcesLinks.ChannelsOf(record.Id)) is { } press", source);
        var host = Read(Folder + "AdminTvSourcesHost.cs");
        Assert.Contains("Opener(string href) => CanOpen(href) ? () => Go(href) : null", host);
        Assert.Contains("AdminShellPage.CanOpenHref(href)", host);
    }

    /// <summary>An icon without a path is drawn as a plus sign.</summary>
    [Fact]
    public void EveryIconOfThePagesHasItsOwnPath()
    {
        var known = string.Concat(Read("src/SiloPlayer/Controls/AdminMonitorUi.cs"), Read(Folder + "AdminTvChannelsUi.cs"), Read(Folder + "AdminTvSourcesUi.cs"));
        foreach (var icon in new[]
                 {
                     "antenna", "calendar-clock", "radio", "gauge", "circle-pause", "circle-alert", "circle-check", "refresh-cw", "loader-circle", "trash-2", "arrow-left", "check",
                     "chevron-left", "chevron-right", "chevron-down", "search-x",
                 })
            Assert.Matches("\"" + icon + "\"( or \"[a-z-]+\")* => \"M|\"" + icon + "\" => \"m", known);
        Assert.Contains("\"plus\" => \"M5 12h14 M12 5v14\"", known);
    }

    [Theory]
    [InlineData("/admin/live/sources?tab=guides", AdminRoute.TvSources, null, "tab", "guides")]
    [InlineData("/admin/live/sources?add=tuner", AdminRoute.TvSources, null, "add", "tuner")]
    [InlineData("/admin/live/sources/s1?added=1", AdminRoute.TvSources, "s1", "added", "1")]
    [InlineData("/admin/live/guide-sources/g1?added=1", AdminRoute.TvGuideSource, "g1", "added", "1")]
    public void TheAddressesOfThePagesKeepWhatTheySay(string href, AdminRoute route, string? id, string key, string value)
    {
        Assert.True(AdminRouteCatalog.TryResolve(href, out var resolution));
        Assert.True(resolution.OpensRoute);
        Assert.Equal(route, resolution.Request!.Route);
        Assert.Equal(id, resolution.Request.Segment(0));
        Assert.Equal(value, resolution.Request.Get(key));
    }

    /// <summary>What is entered in these forms can be an address with an account's password: it goes to the server and nowhere else.</summary>
    [Fact]
    public void NothingOfTheFormsIsLogged()
    {
        foreach (var file in Files())
            foreach (var line in File.ReadLines(file).Where(line => line.Contains("LocalLog.", StringComparison.Ordinal)))
                Assert.Matches("LocalLog\\.AppendException\\(\"admin_monitor\\.txt\", error, \"tv sources (draw|dialog)\"\\);", line);
    }

    /// <summary>The Dashboard says first what live sources need, each as a way to the source.</summary>
    [Fact]
    public void TheDashboardPutsTheSourcesBeforeTheSettings()
    {
        var page = Read("src/SiloPlayer/Views/Admin/AdminDashboardPage.cs");
        Assert.Contains("[.. _sourceAttention?.Items ?? [], .. store.Attention().Visible]", page);
        Assert.Contains("_sourceAttention.Changed -= OnSourceAttentionChanged", page);
        Assert.Contains("opener?.Invoke(href) is { } open", Read("src/SiloPlayer/Controls/Admin/DashboardGrid.cs"));
    }
}
