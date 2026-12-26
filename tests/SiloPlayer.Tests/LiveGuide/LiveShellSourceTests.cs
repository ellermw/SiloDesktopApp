namespace SiloPlayer.Tests.LiveGuide;

/// <summary>What the shell and the page's controls must not lose, where only a running window could show it otherwise.</summary>
public sealed class LiveShellSourceTests
{
    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine([TestRepository.Root, "src", "SiloPlayer", .. parts])).ReplaceLineEndings("\n");

    [Fact]
    public void TheEntryStandsBetweenCalendarAndNotificationsAndIsAwayUntilTheServerSaysOtherwise()
    {
        var xaml = Read("MainWindow.xaml");
        var (calendar, live, notifications) = (xaml.IndexOf("x:Name=\"CalendarNavItem\"", StringComparison.Ordinal), xaml.IndexOf("x:Name=\"LiveNavItem\"", StringComparison.Ordinal),
            xaml.IndexOf("x:Name=\"NotificationsNavItem\"", StringComparison.Ordinal));
        Assert.True(calendar > 0 && calendar < live && live < notifications);
        Assert.Contains("Visibility=\"Collapsed\"", xaml[live..xaml.IndexOf('>', live)]);
        var shell = Read("MainWindow.Live.cs");
        // Not in this build without a player: nothing is asked and nothing is shown.
        Assert.Contains("App.Services.GetService<ILiveChannelPlayer>() == null) return;", shell);
        Assert.Contains("var available = _liveTv.IsAvailable;", shell);
        // A server that has no live TV is not asked for its events.
        Assert.Contains("State: not Core.Models.Tv.TvCapabilities.Unsupported", shell);
    }

    [Fact]
    public void TheFrameCanMakeThePage()
    {
        // A frame makes only pages XAML knows. One of code alone ends the app as it is opened.
        Assert.Contains("x:Class=\"SiloPlayer.Views.LivePage\"", Read("Views", "LivePage.xaml"));
        Assert.Contains("InitializeComponent();", Read("Views", "LivePage.cs"));
    }

    [Fact]
    public void NothingOnThePageSlidesOrGrows()
    {
        foreach (var file in Directory.EnumerateFiles(Path.Combine(TestRepository.Root, "src", "SiloPlayer", "Controls", "Live"), "*.cs"))
        {
            var text = File.ReadAllText(file);
            foreach (var motion in new[] { "Storyboard", "ThemeTransition", "TranslationTransition", "UpdateLayout(" }) Assert.DoesNotContain(motion, text);
        }
    }
}
