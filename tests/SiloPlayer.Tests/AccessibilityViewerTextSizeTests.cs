namespace SiloPlayer.Tests;

/// <summary>
/// The text size applies to what a viewer page draws after it was shown, and to headings whose layout code chooses their size again.
/// The behaviour itself is measured by the native <c>viewer-text-size</c> fixture; these pin the calls it rests on.
/// </summary>
public sealed class AccessibilityViewerTextSizeTests
{
    private static string Source(params string[] path)
        => File.ReadAllText(Path.Combine(new[] { TestRepository.Root, "src", "SiloPlayer" }.Concat(path).ToArray())).ReplaceLineEndings("\n");

    [Fact]
    public void The_shell_watches_the_viewer_page_after_walking_it()
    {
        var window = Source("MainWindow.xaml.cs");
        var walk = window.IndexOf(".ApplySaved(ContentFrame.Content as DependencyObject);", StringComparison.Ordinal);
        var watch = window.IndexOf(".WatchViewerPage(App.Services.GetRequiredService<AccessibilityService>(), ContentFrame.Content);", StringComparison.Ordinal);
        Assert.True(walk >= 0 && watch > walk, "The page is walked first and watched from then on.");
        Assert.Contains("_viewerTextSize?.Stop();", window);
    }

    [Fact]
    public void Pages_that_watch_themselves_are_not_watched_twice()
        => Assert.Contains("content is not FrameworkElement page || content is Views.Admin.AdminShellPage or Views.SettingsPage", Source("Services", "TextSizeWatch.cs"));

    [Theory]
    [InlineData("Controls/HeroCarousel.xaml.cs", "HeroTitle.FontSize =")]
    [InlineData("Controls/HeroCarousel.xaml.cs", "HeroOverview.FontSize =")]
    [InlineData("Controls/SectionRow.xaml.cs", "SectionTitle.FontSize =")]
    [InlineData("Views/ItemDetailPage.xaml.cs", "TitleText.FontSize =")]
    [InlineData("Views/ItemDetailPage.BookLayout.cs", "AudiobookTitleText.FontSize =")]
    [InlineData("Views/ItemDetailPage.BookLayout.cs", "BookAuthorLine.FontSize =")]
    [InlineData("Views/ItemDetailPage.BookLayout.cs", "BookNarratorLine.FontSize =")]
    [InlineData("Views/ItemDetailPage.xaml.cs", "FontSize = BookNarratorLine.FontSize")]
    public void A_resized_heading_keeps_the_text_size(string file, string rawAssignment)
        => Assert.DoesNotContain(rawAssignment, Source(file.Split('/')));

    [Fact]
    public void A_rebound_card_puts_the_text_size_back_on_the_lines_it_wrote()
        => Assert.Contains("ApplyToRewritten(TitleText, SubtitleText, TimeLeftText);", Source("Controls", "LandscapeCard.xaml.cs"));
}
