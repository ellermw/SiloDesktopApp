namespace SiloPlayer.Tests;

public sealed class CurrentCatalogParitySourceTests
{
    [Fact]
    public void FavoritesAndWatchlistPersistCurrentProfileSortChoices()
    {
        var page = ReadRepoFile("src", "SiloPlayer", "Views", "CatalogPage.xaml.cs");
        var api = ReadRepoFile("src", "SiloPlayer.Core", "Api", "CollectionsApi.cs");

        Assert.Contains("PersonalCatalogSortPolicy.DefaultSortLabel(_source)", page);
        Assert.Contains("PersonalCatalogSortPolicy.ShouldShowOrderSelector(_source, sort)", page);
        Assert.Contains("QueuePersonalSortPreferenceSave", page);
        Assert.Contains("_sortPreferenceTail", page);
        Assert.Contains("string.Equals(_authService.SelectedProfileId, profileId", page);
        Assert.Contains("SetCollectionSortPreferenceAsync", page);
        Assert.Contains("/api/v2/collections/sort-preference", api);
    }

    [Fact]
    public void SearchSurfaceUsesCurrentEmptyResultsScopeToolbarAndRequestSections()
    {
        var xaml = ReadRepoFile("src", "SiloPlayer", "Views", "SearchPage.xaml");
        var code = ReadRepoFile("src", "SiloPlayer", "Views", "SearchPage.xaml.cs");
        var viewModel = ReadRepoFile("src", "SiloPlayer", "ViewModels", "SearchViewModel.cs");

        Assert.Contains("Find films, series, performances", xaml);
        Assert.Contains("x:Name=\"EmptySearchTitle\"", xaml);
        Assert.Contains("Text=\"Search\"", xaml);
        Assert.Contains("Margin=\"0,0,0,16\"", xaml);
        Assert.Contains("Margin=\"0,0,0,24\"", xaml);
        Assert.Contains("Margin=\"0,0,0,32\"", xaml);
        Assert.Contains("Content=\"Media\" Tag=\"video\"", xaml);
        Assert.Contains("AutomationProperties.Name=\"Search scope\"", xaml);
        Assert.Contains("x:Name=\"ResultsScopePanel\"", xaml);
        Assert.Contains("CornerRadius=\"20\"", xaml);
        Assert.Contains("CornerRadius=\"16\"", xaml);
        Assert.DoesNotContain("CornerRadius=\"999\"", xaml);
        Assert.Contains("x:Name=\"ResultsContent\"", xaml);
        Assert.Contains("Width=\"576\"", xaml);
        Assert.Contains("Height=\"56\"", xaml);
        Assert.Contains("FontWeight=\"ExtraBold\"", xaml);
        Assert.Contains("CharacterSpacing=\"-50\"", xaml);
        // Official #4450: the query is the page heading (a hero search bar), the title and subtitle are gone, and the page has
        // the full width with px-4 sm:px-6 lg:px-10 xl:px-12.
        Assert.DoesNotContain("x:Name=\"ResultsHeader\"", xaml);
        Assert.DoesNotContain("Refine the archive", xaml);
        Assert.Contains("x:Name=\"ResultsTitle\"", xaml);
        Assert.Contains("Margin=\"40,0,40,16\"", xaml);
        Assert.Contains("Margin=\"0,0,0,32\"", xaml);
        Assert.Contains("Math.Clamp(e.NewSize.Width * 0.04, 32, 60)", code);
        Assert.Contains("EmptySearchTitle.LineHeight = emptyTitleSize * 0.95;", code);
        Assert.Contains("width < 640 ? 16 : width < 1024 ? 24 : width < 1280 ? 40 : 48", code);
        Assert.Contains("width >= 1024 ? 48d : width >= 640 ? 36d : 30d", code);
        Assert.Contains("Application.Current.Resources[\"AccentBrush\"]", code);
        Assert.Contains("SolidColorBrush(Microsoft.UI.Colors.Transparent)", code);
        Assert.Contains("var pointerBackground = background;", code);
        Assert.DoesNotContain("active ? \"AccentHoverBrush\" : \"SurfaceRaisedBrush\"", code);
        Assert.Contains("button.Resources[\"ButtonBackgroundPointerOver\"]", code);
        Assert.Contains("Selected search scope", code);
        Assert.DoesNotContain("1400", code);
        Assert.DoesNotContain("1400", xaml);
        Assert.Contains("x:Name=\"ResultTypeCombo\"", xaml);
        Assert.Contains("x:Name=\"ResultSortCombo\"", xaml);
        Assert.Contains("x:Name=\"ResultFiltersButtonCountBadge\"", xaml);
        Assert.Contains("x:Name=\"ActiveResultFiltersPanel\"", xaml);
        Assert.Contains("AutomationProperties.Name=\"Active search filters\"", xaml);
        Assert.Contains("UpdateActiveResultFilters();", code);
        Assert.Contains("AddActiveResultFilter(\"genre\"", code);
        Assert.Contains("AddActiveResultFilter(\"rating\"", code);
        Assert.Contains("AddActiveResultFilter(\"resolution\"", code);
        Assert.Contains("AddActiveResultFilter(\"country\"", code);
        // Mounted chip removal/count and combined-year behavior are exercised
        // by BrowseParityNativeFixture; a handler spelling is not a contract.
        Assert.Contains("CatalogFilterBadgeView.Build", code);
        Assert.Contains("RemoveActiveResultFilterAsync", code);
        Assert.Contains("x:Name=\"ResultFiltersSheet\"", xaml);
        Assert.Contains("x:Name=\"SearchLoadingRepeater\"", xaml);
        Assert.Contains("ViewChanged=\"ResultsScroll_ViewChanged\"", xaml);
        Assert.Contains("x:Name=\"SearchScrollToTopButton\"", xaml);
        Assert.Contains("ResultsScroll.ChangeView(null, 0, null)", code);
        Assert.DoesNotContain("Discover · Outside your library", xaml);
        Assert.Contains("private void UpdateResultsState", code);
        Assert.Contains("PeopleSection.Visibility = Show(overview && (people > 0", code);
        Assert.Contains("source: \"query\"", viewModel);
        Assert.Contains("type: MediaType", viewModel);
        Assert.Contains("MediaType = MediaScope == \"all\" ? null : MediaScope", viewModel);
        Assert.DoesNotContain("scope: MediaType == null && MediaScope != \"all\" ? MediaScope : null", viewModel);
        Assert.Contains("private string? _mediaType;", viewModel);
        Assert.Contains("var typeSelection = ViewModel.MediaType", code);
        Assert.DoesNotContain("private string? _mediaType = \"video\"", viewModel);
        Assert.Contains("limit: 60", viewModel);
        Assert.Contains("LoadMoreAsync", viewModel);
        Assert.DoesNotContain("Task.Delay(300", viewModel);
        Assert.Contains("TimeSpan.FromMilliseconds(100)", code);
        Assert.Contains("x:Name=\"ResultsToolbar\"", xaml);
        Assert.Contains("x:Name=\"SearchLoadingGridLayout\"", xaml);
        Assert.Contains("ElementPrepared=\"SearchLoadingRepeater_ElementPrepared\"", xaml);
        Assert.Contains("await EnsureInitializedAsync();", code);
        Assert.Contains("ViewModel.CancelPendingSearch();", code);
        Assert.Contains("_searchDebounce.Tick += RunTypingSearch;", code);
        Assert.Contains("layout.MinItemWidth = _catalogCardWidth;", code);
        Assert.Contains("SearchLoadingGridLayout", code);
        Assert.Contains("public void CancelPendingSearch(bool retainingResults = false)", viewModel);
        Assert.Contains("ViewModel.CancelPendingSearch(retainingResults: true);", code);
        Assert.Contains("Results.Clear();", viewModel);
        Assert.Contains("IsCurrentSearchOwner(searchCts, querySnapshot)", viewModel);
    }

    [Fact]
    public void PersonalCatalogSurfacesUseCurrentHeaderToolbarFilterSheetAndLockedSectionState()
    {
        var xaml = ReadRepoFile("src", "SiloPlayer", "Views", "CatalogPage.xaml");
        var code = ReadRepoFile("src", "SiloPlayer", "Views", "CatalogPage.xaml.cs");

        // Official #6752: the shared page header replaced the 56px catalog heading and its count column.
        Assert.Contains("<controls:PageHeaderPanel x:Name=\"HeaderGrid\"", xaml);
        Assert.Contains("Style=\"{StaticResource PageHeaderTitleStyle}\"", xaml);
        Assert.DoesNotContain("CountPanel", xaml);
        Assert.Contains("x:Name=\"FilterPanel\"", xaml);
        Assert.Contains("x:Name=\"FilterCountBadge\"", xaml);
        Assert.Contains("x:Name=\"FiltersSheet\"", xaml);
        Assert.Contains("Filters are locked to this source.", xaml);
        Assert.Contains("Watch History", xaml);
        Assert.Contains("MaximumRowsOrColumns=\"8\"", xaml);
        Assert.Contains("x:Name=\"CatalogScrollToTopButton\"", xaml);
        Assert.Contains("CatalogScrollViewer.ChangeView(null, 0, null)", code);
        Assert.Contains("Current WebUI ItemGrid does not expose a manual \"Load more\"", code);
        Assert.DoesNotContain("LoadMoreButton.Visibility = _hasMore ? Visibility.Visible : Visibility.Collapsed;", code);
        Assert.Contains("LockedFiltersPanel.Visibility = Visibility.Visible", code);
        Assert.Contains("UpdateFilterCount", code);
    }

    [Fact]
    public void CollectionCatalogShowsAndIndividuallyClearsAppliedFilterBadges()
    {
        var xaml = ReadRepoFile("src", "SiloPlayer", "Views", "CollectionBrowsePage.xaml");
        var code = ReadRepoFile("src", "SiloPlayer", "Views", "CollectionBrowsePage.xaml.cs");

        Assert.Contains("x:Name=\"ActiveFiltersPanel\"", xaml);
        Assert.Contains("CatalogFilterBadges.Create(_browseQuery", code);
        Assert.Contains("CollectionQueryFilters.Load(_browseQuery", code);
        // Native chip-removal coverage invokes combined Year and verifies
        // exact query/count changes; this guard only verifies page integration.
        Assert.Contains("ActiveFilterCountText.Text", code);
        Assert.Contains("await LoadFirstPageAsync();", code);
    }

    [Fact]
    public void LibraryMultiSelectFiltersUseSearchableBoundedFlyout()
    {
        var code = ReadRepoFile("src", "SiloPlayer", "Views", "LibraryPage.xaml.cs");

        Assert.Contains("private const int MaxVisibleMultiSelectOptions = 80;", code);
        Assert.Contains("PlaceholderText = \"Filter options...\"", code);
        Assert.Contains("matches.Take(MaxVisibleMultiSelectOptions)", code);
        Assert.Contains("Type to narrow the list.", code);
        Assert.DoesNotContain("var flyout = new MenuFlyout();\n        foreach (var value in values.Where", code.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void LibraryCatalogLoadedFlagIsOnlySetAfterSuccessfulLoadAndCurrentTabCanRetry()
    {
        var code = ReadRepoFile("src", "SiloPlayer", "Views", "LibraryPage.xaml.cs");

        Assert.DoesNotContain("if (_libraryCatalogLoaded) return;\n        _libraryCatalogLoaded = true;", code.ReplaceLineEndings("\n"));
        Assert.Contains("_libraryCatalogLoaded = _isNavigated && ViewModel.Library is not null && string.IsNullOrWhiteSpace(ViewModel.ErrorMessage);", code);
        // Even a cached catalog must let the current tab retry dirty library flags.
        var retryStart = code.IndexOf("if (tag == _currentTab)", StringComparison.Ordinal);
        Assert.True(retryStart >= 0);
        var retryEnd = code.IndexOf("ShowTab(tag);", retryStart, StringComparison.Ordinal);
        var retry = code[retryStart..retryEnd];
        Assert.Contains("if (tag == \"Library\")", retry);
        Assert.Contains("if (_libraryFlagsDirty) await RefreshLibraryFlagsAsync();", retry);
        Assert.Contains("await EnsureLibraryCatalogLoadedAsync();", retry);
        Assert.Contains("await FillViewportAsync();", retry);
        Assert.True(retry.IndexOf("await RefreshLibraryFlagsAsync()", StringComparison.Ordinal) < retry.IndexOf("await EnsureLibraryCatalogLoadedAsync()", StringComparison.Ordinal));
        // Opening the tab does not repeat a policy read this visit already attempted.
        Assert.Contains("if (_libraryFlagsDirty && _libraryFlagsAttemptedVisit != _libraryFlagsVisit)\n            await RefreshLibraryFlagsAsync();\n        if (!_isNavigated || ViewModel.Library is null) return;\n        if (_libraryCatalogLoaded)", code.ReplaceLineEndings("\n"));
        Assert.Contains("await EnsureLibraryCatalogLoadedAsync();", code);
        Assert.Contains("await FillViewportAsync();", code);
    }

    [Fact]
    public void LibraryCollectionsRenderGroupedSectionsWithoutStaleDynamicInsertion()
    {
        var xaml = ReadRepoFile("src", "SiloPlayer", "Views", "LibraryPage.xaml");
        var code = ReadRepoFile("src", "SiloPlayer", "Views", "LibraryPage.xaml.cs");
        var viewModel = ReadRepoFile("src", "SiloPlayer", "ViewModels", "LibraryViewModel.cs");

        Assert.Contains("x:Name=\"CollectionSectionsHost\"", xaml);
        Assert.Contains("CollectionSectionsHost.Children.Clear();", code);
        Assert.Contains("var heights = MeasureCollectionCardHeights(_collectionCardWidth);", code);
        Assert.Contains("CollectionSectionsHost.Children.Add(BuildCollectionSection(section, heights));", code);
        Assert.Contains("BuildCollectionSections(response)", viewModel);
        Assert.Contains("response.Groups.Where(g => g.Collections.Count > 0)", viewModel);
        Assert.Contains("response.Ungrouped?.Collections.Count > 0", viewModel);
        Assert.Contains("OrderBy(s => s.SortOrder)", viewModel);
        Assert.DoesNotContain("CollectionsRepeater", xaml);
        Assert.DoesNotContain("RemoveDynamicCollectionPanels", code);
        Assert.DoesNotContain("Tag = \"CollectionGrid\"", code);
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
