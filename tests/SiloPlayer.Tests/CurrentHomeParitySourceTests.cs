namespace SiloPlayer.Tests;

public sealed class CurrentHomeParitySourceTests
{
    [Fact]
    public void CachedHomeCardsRestoreArtworkAfterNavigationReload()
    {
        var landscape = ReadRepoFile("src", "SiloPlayer", "Controls", "LandscapeCard.xaml.cs");
        var poster = ReadRepoFile("src", "SiloPlayer", "Controls", "PosterCard.xaml.cs");

        Assert.Contains("this.Loaded +=", landscape);
        Assert.Contains("BackdropImage.Source == null", landscape);
        Assert.Contains("LoadImageAsync(item, _loadCts.Token)", landscape);
        Assert.Contains("this.Loaded +=", poster);
        Assert.Contains("PosterImage.Source == null", poster);
        Assert.Contains("!DeferImageLoading", poster);
        Assert.Contains("LoadPosterAsync(item, _loadCts.Token)", poster);
    }

    [Fact]
    public void CustomizeHomeOpensTheActualHomeScreenSettingsSurface()
    {
        var source = ReadRepoFile("src", "SiloPlayer", "Views", "HomePage.xaml.cs");

        Assert.Contains("Navigate<CustomizeHomePage>()", source);
        Assert.DoesNotContain("Frame.Navigate(typeof(SettingsPage), \"Home\")", source);
    }

    [Fact]
    public void EveryHomeStaticResourceIsDefinedByThePageOrApplicationTheme()
    {
        var home = ReadRepoFile("src", "SiloPlayer", "Views", "HomePage.xaml");
        var theme = ReadRepoFile("src", "SiloPlayer", "Themes", "DarkTheme.xaml");
        var referenced = System.Text.RegularExpressions.Regex.Matches(
                home,
                @"\{StaticResource\s+([^}\s]+)\}")
            .Select(match => match.Groups[1].Value)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var defined = System.Text.RegularExpressions.Regex.Matches(
                home + Environment.NewLine + theme,
                "x:Key=\"([^\"]+)\"")
            .Select(match => match.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);

        Assert.Empty(referenced.Where(key => !defined.Contains(key)));
    }

    [Fact]
    public void HomeUsesCurrentHeroAndEmptyStateWithoutATastePrompt()
    {
        var xaml = ReadRepoFile("src", "SiloPlayer", "Views", "HomePage.xaml");
        var code = ReadRepoFile("src", "SiloPlayer", "Views", "HomePage.xaml.cs");

        Assert.Contains("x:Name=\"HeroLoadingSkeleton\"", xaml);
        Assert.Contains("x:Name=\"HeroErrorPanel\"", xaml);
        // Official #6219 removed the Home favorites prompt.
        Assert.DoesNotContain("TasteSeed", xaml);
        Assert.DoesNotContain("TasteSeed", code);
        Assert.Contains("Customize Home Screen", xaml);
        Assert.DoesNotContain("Watch Tonight", xaml);
        Assert.Contains("RetrySectionAsync", code);
        Assert.Contains("else if (!heroSection.LoadCompleted)", code);
        Assert.Contains("var hasRenderableHero", code);
    }

    [Fact]
    public void SectionRowsUseCurrentBrowsePinRetryAndDismissContracts()
    {
        var xaml = ReadRepoFile("src", "SiloPlayer", "Controls", "SectionRow.xaml");
        var code = ReadRepoFile("src", "SiloPlayer", "Controls", "SectionRow.xaml.cs");
        var home = ReadRepoFile("src", "SiloPlayer", "Views", "HomePage.xaml.cs");
        var library = ReadRepoFile("src", "SiloPlayer", "Views", "LibraryPage.xaml.cs");

        Assert.Contains("FontSize=\"20\"", xaml);
        Assert.Contains("x:Name=\"PinSectionBtn\"", xaml);
        Assert.Contains("AutomationProperties.SetName(PinSectionBtn, label)", code);
        Assert.Contains("This section could not be loaded right now.", xaml);
        Assert.DoesNotContain("RefreshSectionBtn", xaml);
        Assert.Contains("!string.IsNullOrWhiteSpace(sectionType)", code);
        Assert.DoesNotContain("BrowseableSectionTypes", code);
        Assert.Contains("OnRetry", code);
        Assert.Contains("Scope: \"home\"", home);
        var reused = home[home.IndexOf("if (!ReferenceEquals(row.Section, section)) row.Section = section;", StringComparison.Ordinal)..];
        Assert.Contains("ConfigureSectionNavigation(row, section)", reused[..reused.IndexOf('}')]);
        Assert.Contains("ConfigureSectionNavigation(row, section)", home);
        Assert.DoesNotContain("row.OnViewAll = null", home);
        Assert.Contains("ApplySectionRowWidth(row, ActualWidth)", home);
        Assert.Contains("UpdateSectionRowWidths(e.NewSize.Width)", home);
        Assert.Contains("row.Width = width", home);
        Assert.Contains("UseSectionBrowseLinks = true", home);
        Assert.DoesNotContain("hasKnownOverflow", home);
        Assert.DoesNotContain("hasInferredOverflow", home);
        Assert.Contains("Scope: \"library\"", library);
        Assert.Contains("LibraryId = libraryId", library);
    }

    [Fact]
    public void SectionRowsSupportWebStyleDragKeyboardAndResponsivePageScrolling()
    {
        var xaml = ReadRepoFile("src", "SiloPlayer", "Controls", "SectionRow.xaml");
        var code = ReadRepoFile("src", "SiloPlayer", "Controls", "SectionRow.xaml.cs");

        Assert.Contains("IsTabStop=\"True\"", xaml);
        Assert.Contains("KeyDown=\"CardsScrollViewer_KeyDown\"", xaml);
        Assert.Contains("GotFocus=\"CardsScrollViewer_GotFocus\"", xaml);
        Assert.Contains("LostFocus=\"CardsScrollViewer_LostFocus\"", xaml);
        Assert.Contains("PointerMoved=\"CardsScrollViewer_PointerMoved\"", xaml);
        Assert.Contains("private bool _hasKeyboardFocus;", code);
        Assert.Contains("(_isHovered || _hasKeyboardFocus)", code);
        Assert.Contains("CardsScrollViewer.CapturePointer", code);
        Assert.Contains("CardsScrollViewer.ViewportWidth * 0.82", code);
        Assert.Contains("case VirtualKey.Left", code);
        Assert.Contains("case VirtualKey.Right", code);
        // Same-section rebinds preserve position and demand even when the card template changes.
        Assert.Contains("RestoreScrollPositionAfterRebind(isSameSection, previousOffset)", code);
        Assert.Matches(@"if \(!isSameSection\)\s*\{\s*_completionDemandArmed = false;", code);
        Assert.Contains("_lastHorizontalOffset = clamped;", code);
    }

    [Fact]
    public void SectionRowsUseCurrentWebCarouselEdgeFades()
    {
        var xaml = ReadRepoFile("src", "SiloPlayer", "Controls", "SectionRow.xaml");
        Assert.Contains("x:Name=\"LeftFadeGradient\"", xaml);
        Assert.Contains("x:Name=\"RightFadeGradient\"", xaml);
        Assert.Contains("Width=\"40\"", xaml);
        Assert.Contains("Width=\"44\"", xaml);
        Assert.Contains("Background=\"Transparent\"", xaml);
        Assert.DoesNotContain("Width=\"64\"", xaml);
    }

    [Fact]
    public void HomeLoadingSkeletonKeepsTheHeroFullBleedAndRowsResponsive()
    {
        var xaml = ReadRepoFile("src", "SiloPlayer", "Views", "HomePage.xaml");
        var code = ReadRepoFile("src", "SiloPlayer", "Views", "HomePage.xaml.cs");

        // Official #6555: the loading screen starts at the page's top padding, and its banner waits for the profile's record.
        Assert.Contains("x:Name=\"LoadingSkeletonPanel\" Padding=\"0,56,0,8\"", xaml);
        Assert.Contains("HomeBannerHint.Get(", code);
        Assert.Contains("x:Name=\"LoadingSectionOne\" Padding=\"48,0\"", xaml);
        Assert.Contains("x:Name=\"HeroLoadingSkeleton\" Height=\"380\" Margin=\"0,0,0,40\"", xaml);
        Assert.Contains("x:Name=\"HeroCarouselControl\" Margin=\"0,0,0,40\"", xaml);
        Assert.Contains("LoadingSectionOne.Padding = sectionPadding", code);
        // The breakpoints are the window's, as for the rows that replace the skeleton.
        Assert.Contains("viewport >= 1280 ? 48d", code);
        Assert.Contains("viewport >= 1024 ? 40d", code);
        Assert.Contains("card.SetShape(shape, cardWidth)", code);
    }

    [Fact]
    public void HomeHeroKeepsCurrentWebBorderAndStackRhythm()
    {
        var home = ReadRepoFile("src", "SiloPlayer", "Views", "HomePage.xaml");
        var hero = ReadRepoFile("src", "SiloPlayer", "Controls", "HeroCarousel.xaml");

        Assert.Contains("x:Name=\"HeroCarouselControl\" Margin=\"0,0,0,40\"", home);
        Assert.Contains("border-b border-border/60", hero, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Height=\"1\"", hero);
        Assert.Contains("Opacity=\"0.6\"", hero);
    }

    [Fact]
    public void HomeHeroPreservesTheActiveSlideAcrossBackgroundRefreshes()
    {
        var hero = ReadRepoFile("src", "SiloPlayer", "Controls", "HeroCarousel.xaml.cs");
        Assert.Contains("previousContentId", hero);
        Assert.Contains("preservedIndex", hero);
        Assert.Contains("isSameVisibleSlide", hero);
        Assert.Contains("if (!isSameVisibleSlide)", hero);
        Assert.Contains("AnimateProgressRail();", hero);
        Assert.Contains("ShowSlideBackdrop(item);", hero);
        Assert.Contains("ArtworkRungs.IsWider(_lastDisplayedBackdropUrl, item.BackdropUrl)", hero);
        Assert.Contains("_lastDisplayedBackdropUrl = picture == null ? null : url;", hero);
        Assert.Contains("ShowBackdrop(item);", hero);
        Assert.Contains("_shownBackdrop = new(item, incoming, picture, hidden,", hero);

        var backdrop = ReadRepoFile("src", "SiloPlayer", "Controls", "HeroCarousel.BackdropDecode.cs");
        Assert.Contains("shown.Item.ContentId == item.ContentId && shown.Hidden == hidden", backdrop);
        Assert.Contains("shown.Artwork == ArtworkKey(item)", backdrop);
        Assert.Matches(@"_shownBackdrop = shown with \{ Item = item \};\s*GrowBackdrop\(\);\s*return;", backdrop);
    }

    [Fact]
    public void SectionCatalogNavigationPreservesStoredRecipeScope()
    {
        var api = ReadRepoFile("src", "SiloPlayer.Core", "Api", "CatalogApi.cs");
        var page = ReadRepoFile("src", "SiloPlayer", "Views", "CatalogPage.xaml.cs");
        var shell = ReadRepoFile("src", "SiloPlayer", "MainWindow.xaml.cs");

        Assert.Contains("section_id=", api);
        Assert.Contains("&scope=", api);
        Assert.Contains("_source == \"section\"", page);
        Assert.Contains("FilterPanel.Visibility = Visibility.Collapsed", page);
        Assert.Contains("SectionId: pinTag.PinId", shell);
        Assert.Contains("IsSidebarPin", shell);
    }

    [Fact]
    public void FailedHomeSectionsRemainRetryableInsteadOfDisappearing()
    {
        var model = ReadRepoFile("src", "SiloPlayer.Core", "Models", "Home", "HomeSectionsResponse.cs");
        var viewModel = ReadRepoFile("src", "SiloPlayer", "ViewModels", "HomeViewModel.cs");

        Assert.Contains("LoadFailed", model);
        Assert.Contains("CloneSection(section, loadFailed: true, loadCompleted: true)", viewModel);
        Assert.Contains("public async Task RetrySectionAsync", viewModel);
        Assert.Contains("LoadCompleted", model);
        Assert.Contains("completed.LoadCompleted = true", viewModel);
        Assert.DoesNotContain("RemoveFromBoundCollection(sectionId)", viewModel);
    }

    [Fact]
    public void PartialHomeSectionResponsesCannotCrashTheMountedSurface()
    {
        var viewModel = ReadRepoFile("src", "SiloPlayer", "ViewModels", "HomeViewModel.cs");

        Assert.Contains("resp?.Section ?? CloneSection(section, loadFailed: false)", viewModel);
        Assert.Contains("response?.Section ?? CloneSection(current, loadFailed: false)", viewModel);
        Assert.Contains("source.Items ?? []", viewModel);
        Assert.Contains("$\"section={sectionId} | {ex}\"", viewModel);
    }

    [Fact]
    public void HomeSectionRetryCannotPatchAStaleProfileOrLayoutGeneration()
    {
        var viewModel = ReadRepoFile("src", "SiloPlayer", "ViewModels", "HomeViewModel.cs");

        Assert.Contains("var retryGeneration = _sectionLoadGeneration;", viewModel);
        Assert.Contains("var retryProfileId = _loadedProfileId;", viewModel);
        Assert.Contains("IsCurrentSectionRetry(retryGeneration, retryToken, retryProfileId, sectionId)", viewModel);
        Assert.Contains("string.Equals(_loadedProfileId, profileId, StringComparison.Ordinal)", viewModel);
    }

    [Fact]
    public void HomeRetainsItsVisualTreeAndCoalescesLayoutRefreshes()
    {
        var page = ReadRepoFile("src", "SiloPlayer", "Views", "HomePage.xaml.cs");
        var viewModel = ReadRepoFile("src", "SiloPlayer", "ViewModels", "HomeViewModel.cs");

        Assert.Contains("NavigationCacheMode = NavigationCacheMode.Required", page);
        Assert.Contains("AttachViewModelEvents();", page);
        // Native warm-return tests exercise identity, artwork and scroll. This
        // source guard keeps the retained-owner reconciliation boundary wired.
        Assert.Contains("SynchronizeContent(\"page-load-render\");", page);
        Assert.Contains("SynchronizeContent(\"home-content-sync\");", page);
        Assert.Contains("_renderedSurfaceGeneration != ViewModel.SurfaceGeneration", page);
        Assert.Contains("row.RefreshPresentation();", page);
        // The banner placeholder takes the height HeroCarousel gives itself (a share of the window), so rows do not move.
        Assert.Contains("Math.Clamp(height * (width >= 1024 ? 0.66 : 0.54), 380, 760)", page);
        Assert.Contains("if (_layoutLoad != null) return;", viewModel);
        Assert.Contains("IsLoading = !hadContent;", viewModel);
        Assert.Contains("private int _renderRevision", viewModel);
        Assert.Contains("BumpRenderRevision", viewModel);
        Assert.Contains("var featuredChanged = ReconcileCollection", viewModel);
        // A row of collections has no title to show as the hero (official homeSectionState, #4410): it stays a normal row.
        Assert.Contains("var heroSectionId = layout.Sections.FirstOrDefault(section => section.Featured && section.SectionType != \"collection_posters\")?.Id", viewModel);
        Assert.Contains("string.Equals(meta.Id, heroSectionId, StringComparison.Ordinal)", viewModel);
    }

    [Fact]
    public void MountedHomeRefreshesFromCurrentCatalogAndUserStateRealtimeSignals()
    {
        var page = ReadRepoFile("src", "SiloPlayer", "Views", "HomePage.xaml.cs");
        var viewModel = ReadRepoFile("src", "SiloPlayer", "ViewModels", "HomeViewModel.cs");
        Assert.Contains("_eventChannel.Subscribe(\"catalog\", \"user_state\")", page);
        Assert.Contains("HomeRealtimeRefreshGate.ClassifyCatalogEvent(eventName, data)", page);
        Assert.Contains("ViewModel.QueueUserStateRefresh(eventName, change)", page);
        Assert.Contains("profile_id", page);
        Assert.Contains("public void QueueRealtimeRefresh(string reason, ApiRequestContext? context = null)", viewModel);
        Assert.Contains("QueueRealtimeRefreshAsync(reason, delay, cts, context)", viewModel);
        Assert.Contains("if (context.HasValue && (!_homeApi.IsCurrentContext(context.Value) || _loadedContext != context)) return", viewModel);
        // A realtime refresh applies each refreshed row once the page has stopped scrolling.
        Assert.Contains("await FetchSectionItemsInBatchesAsync(generation, _sectionLoadCts.Token, waitForStillSurface: true, refreshRows: refreshRows)", viewModel);
        Assert.Contains("if (waitForStillSurface) await WaitForStillSurfaceAsync(ct).ConfigureAwait(false);", viewModel);
        // Batch refresh and retry share the read-result helper, which must
        // preserve whole-read projection ownership for expanded rows.
        Assert.Contains("ApplySectionReadResult(completed, shown, whole, removalRevision, deferProjection: true)", viewModel);
        Assert.Contains("ApplySectionReadResult(completed, shown, whole, removalRevision)", viewModel);
        Assert.Contains("ApplyRefreshedSection(completed, whole, deferProjection)", viewModel);
        Assert.Contains("persisted.WaitAsync(TimeSpan.FromSeconds(5))", viewModel);
        Assert.Contains("\"watched\" => RefreshRows.All", viewModel);
        Assert.Contains("message.Completed || message.CanCompleteMultipartItem ? RefreshRows.All : RefreshRows.Progress", viewModel);
        Assert.Contains("var progressSections = message.RefreshServerProgress", viewModel);
        Assert.Contains("QueueRealtimeRefresh(save.Rows == RefreshRows.All ? \"playback_completed\" : \"playback_progress\", context, save.Rows)", viewModel);
    }

    [Fact]
    public void ContinueWatchingCardsUseCurrentWideMenuOverlayAndMetadataLayout()
    {
        var xaml = ReadRepoFile("src", "SiloPlayer", "Controls", "LandscapeCard.xaml");
        var code = ReadRepoFile("src", "SiloPlayer", "Controls", "LandscapeCard.xaml.cs");
        var menu = ReadRepoFile("src", "SiloPlayer", "Controls", "MediaItemMenu.cs");

        Assert.Contains("Width=\"315\"", xaml);
        Assert.Contains("ToolTipService.ToolTip=\"More actions\"", xaml);
        Assert.Contains("x:Name=\"OverlayTopLeft\"", xaml);
        Assert.Contains("x:Name=\"TimeLeftText\"", xaml);
        Assert.Contains("Tapped=\"OnPlayTapped\"", xaml);
        Assert.Contains("CornerRadius=\"22\"", xaml);
        Assert.Contains("x:Key=\"ButtonBackgroundPointerOver\" Color=\"Transparent\"", xaml);
        Assert.Contains("x:Key=\"ButtonBackgroundPressed\" Color=\"Transparent\"", xaml);
        Assert.Contains("Navigate<ItemDetailPage>(MediaNavigationContext.Detail(MediaItem.ContentId, MediaNavigationContext.LibraryId(this)))", code);
        Assert.Contains("Navigate<EbookReaderPage>", code);
        Assert.Contains("ToggleAudiobookPlayback", code);
        Assert.Contains("item.BackdropUrl", code);
        Assert.Contains("CardBadgeHosts.For(item, service", code);
        Assert.Contains("x:Name=\"BadgePill\"", xaml);
        Assert.Contains("GetBadgeLabel(item)", code);
        Assert.Contains("web.calendar.event.badge.seasonPremiere", code);
        Assert.Contains("web.home.continueWatching.nextEpisode", code);
        Assert.Contains("TimeLeftText.Visibility = badgeLabel == null ? Visibility.Visible : Visibility.Collapsed", code);
        Assert.Contains("item.ProgressUpdatedAt", menu);
        Assert.Contains("MediaSurfaceChangeKind.HomeDismissed", menu);
    }

    [Fact]
    public void CardOverlaysHydrateBeforeRenderingAndHonorCurrentProfileOrder()
    {
        var service = ReadRepoFile("src", "SiloPlayer", "Services", "CardOverlayService.cs");
        var shell = ReadRepoFile("src", "SiloPlayer", "MainWindow.xaml.cs");
        var poster = ReadRepoFile("src", "SiloPlayer", "Controls", "PosterCard.xaml.cs");
        var landscape = ReadRepoFile("src", "SiloPlayer", "Controls", "LandscapeCard.xaml.cs");
        var library = ReadRepoFile("src", "SiloPlayer", "Controls", "LibraryGridCard.cs");
        var detail = ReadRepoFile("src", "SiloPlayer", "Views", "ItemDetailPage.xaml.cs");
        var badges = ReadRepoFile("src", "SiloPlayer", "Controls", "CardBadges.cs");

        Assert.Contains("public bool IsLoaded => _initialized;", service);
        Assert.Contains("GetOrderedDefinitions()", service);
        Assert.Contains("configuredOrder.TryGetValue", service);
        Assert.Contains("Interlocked.Increment(ref _loadGeneration)", service);
        Assert.Contains("_document = BuildDefaultDocument();", service);
        Assert.Contains("\"card_overlay_settings\"", shell);
        Assert.All(new[] { poster, landscape, library }, source => Assert.Contains("CardBadgeHosts.For(item, service", source));
        Assert.Contains("GetOrderedDefinitions()", badges);
        Assert.Contains("CardBadgeHosts.ForData(data, service", detail);
    }

    private static string ReadRepoFile(params string[] parts)
    {
        var all = new string[parts.Length + 1];
        all[0] = FindRepositoryRoot();
        Array.Copy(parts, 0, all, 1, parts.Length);
        return File.ReadAllText(Path.Combine(all));
    }

    private static string FindRepositoryRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            if (File.Exists(Path.Combine(dir, "SiloPlayer.sln"))) return dir;
            dir = Directory.GetParent(dir)?.FullName ?? "";
        }
        throw new InvalidOperationException("Could not find repository root.");
    }
}
