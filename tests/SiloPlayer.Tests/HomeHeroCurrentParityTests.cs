namespace SiloPlayer.Tests;

public sealed class HomeHeroCurrentParityTests
{
    [Fact]
    public void HeroPrimaryActionMatchesCurrentMediaNavigationSemantics()
    {
        var root = FindRepositoryRoot();
        var source = File.ReadAllText(Path.Combine(
            root, "src", "SiloPlayer", "Controls", "HeroCarousel.xaml.cs"));

        Assert.Contains("player.PlayAsync(item.ContentId, libraryId: LibraryId)", source);
        Assert.Contains("MediaNavigationContext.Detail(item.ContentId, LibraryId)", source);
        Assert.Contains("Navigate<EbookReaderPage>", source);
        Assert.Contains("item.Type is not (\"movie\" or \"episode\" or \"audiobook\")", source);
        Assert.Contains("MoreInfoButton_Click", source);
        Assert.Contains("ToggleAudiobookPlayback", source);
    }

    [Fact]
    public void HeroIncludesCurrentRuntimeAndSlideshowControls()
    {
        var root = FindRepositoryRoot();
        var code = File.ReadAllText(Path.Combine(
            root, "src", "SiloPlayer", "Controls", "HeroCarousel.xaml.cs"));
        var xaml = File.ReadAllText(Path.Combine(
            root, "src", "SiloPlayer", "Controls", "HeroCarousel.xaml"));

        Assert.Contains("FormatRuntime(runtimeSeconds)", code);
        Assert.Contains("RatingPresentation.PrimaryCardRating(item.RatingImdb, item.RatingTmdb)", code);
        Assert.Contains("DisplayRatingEntry.Create(primaryRating", code);
        Assert.Contains("width >= 1280 ? 72d", code);
        Assert.Contains("width >= 640 ? 48d", code);
        Assert.Contains("Math.Clamp(root.ActualHeight * heightRatio, 380, 760)", code);
        Assert.Contains("_sizeRoot.SizeChanged -= SizeRoot_SizeChanged", code);
        Assert.Contains("RootGrid_PointerEntered", code);
        Assert.Contains("PauseCarouselButton_Click", code);
        Assert.Contains("private bool _isPaused;", code);
        // Official #4923: the viewer's Pause and the hover/focus hold are separate.
        // A hero scrolled out of view is held the same way (WebUI HeroBanner pauses off screen) and never
        // touches the viewer's own Pause.
        Assert.Contains("private bool IsAutoAdvancePaused => _isPaused || _isPointerOver || _isKeyboardFocusWithin || _isOffScreen || !_hostActive;", code);
        Assert.Contains("_isOffScreen = !onScreen;", code);
        var normalized = code.ReplaceLineEndings("\n");
        Assert.Contains("if (_isOffScreen)\n        {\n            StopAutoAdvance();\n            PauseProgressRail();\n        }", normalized);
        // Cached Home also stops and resumes the compositor rail alongside the timer.
        var onLoaded = normalized.Split("private void OnLoaded(", 2)[1].Split("\n    private ", 2)[0];
        var onUnloaded = normalized.Split("private void OnUnloaded(", 2)[1].Split("\n    private ", 2)[0];
        Assert.Contains("ResumeCarouselCycleIfAllowed();", onLoaded);
        Assert.Contains("StopAutoAdvance();\n        PauseProgressRail();", onUnloaded);
        Assert.DoesNotContain("SetCarouselPaused(true);", code);
        Assert.DoesNotContain("SetCarouselPaused(false);", code);
        Assert.Contains("UpdateThemeGradientColors", code);
        Assert.Contains("ThumbhashDecoder.GetAmbientColor", code);
        Assert.Contains("AreSystemAnimationsEnabled", code);
        Assert.Contains("OnHeroGotFocus", code);
        Assert.Contains("HeroOverview.MaxLines = width >= 640 ? 3 : 2", code);
        Assert.Contains("_restingArrowOpacity", code);
        Assert.DoesNotContain("_manuallyPaused", code);
        Assert.DoesNotContain("_pointerPaused", code);
        Assert.Contains("x:Name=\"PauseCarouselButton\"", xaml);
        Assert.Contains("AutomationProperties.Name=\"Previous slide\"", xaml);
        Assert.Contains("AutomationProperties.Name=\"Next slide\"", xaml);
        Assert.Contains("x:Name=\"ProgressRailContainer\"", xaml);
        Assert.Contains("ProgressRailContainer.Visibility = Visibility.Collapsed", code);
        Assert.Contains("BuildOpacity(incoming, 1, 1000)", code);
        Assert.Contains("Click=\"MoreInfoButton_Click\"", xaml);
        Assert.Contains("AutomationProperties.Name=\"Featured content\"", xaml);
        Assert.Contains("x:Name=\"AmbientGlowColor\"", xaml);
    }

    private static string FindRepositoryRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            if (File.Exists(Path.Combine(dir, "SiloPlayer.sln")))
                return dir;
            dir = Directory.GetParent(dir)?.FullName ?? "";
        }

        throw new InvalidOperationException("Could not find repository root.");
    }
}
