namespace SiloPlayer.Tests;

public sealed class SearchRuntimeRegressionTests
{
    [Fact]
    public void DesktopSearchContractMatchesThePinnedOfficialWebUiFixture()
    {
        using var fixture = System.Text.Json.JsonDocument.Parse(ReadRepoFile(
            "tests", "SiloPlayer.Tests", "Fixtures", "SiloWebUi",
            "20ae82ae05edcfef151a02738e323cf1a97034ef", "search-contract.json"));
        var contract = fixture.RootElement;
        var searchPage = ReadRepoFile("src", "SiloPlayer", "Views", "SearchPage.xaml.cs");
        var searchMarkup = ReadRepoFile("src", "SiloPlayer", "Views", "SearchPage.xaml");
        var searchViewModel = ReadRepoFile("src", "SiloPlayer", "ViewModels", "SearchViewModel.cs");
        var globalSearch = ReadRepoFile("src", "SiloPlayer", "Controls", "GlobalSearchDialog.xaml.cs");

        Assert.Equal("https://github.com/Silo-Server/silo-server", contract.GetProperty("source_repository").GetString());
        Assert.Equal("20ae82ae05edcfef151a02738e323cf1a97034ef", contract.GetProperty("source_commit").GetString());
        Assert.Equal("web/src/components/SearchBar.tsx", contract.GetProperty("sources")[0].GetString());
        Assert.Equal("web/src/components/GlobalSearch.tsx", contract.GetProperty("sources")[1].GetString());
        Assert.Equal("web/src/hooks/useSearchMediaScope.ts", contract.GetProperty("sources")[2].GetString());
        Assert.Equal("web/src/components/RequestToAddSection.tsx", contract.GetProperty("sources")[3].GetString());

        var debounceMs = contract.GetProperty("prominent_navigation_debounce_ms").GetInt32();
        Assert.Contains($"TimeSpan.FromMilliseconds({debounceMs})", searchPage, StringComparison.Ordinal);
        Assert.Equal(1, searchMarkup.Split("x:Name=\"SearchBox\"").Length - 1);
        Assert.True(contract.GetProperty("persistent_input_focus").GetBoolean());
        Assert.Contains("RestoreSearchFocus", searchPage, StringComparison.Ordinal);
        Assert.Contains($"private string _mediaScope = \"{contract.GetProperty("default_media_scope").GetString()}\"", searchViewModel, StringComparison.Ordinal);
        Assert.Equal(SiloPlayer.Core.Services.SearchResultsPresentation.RequestPageLimit, contract.GetProperty("request_page_limit").GetInt32());
        Assert.Contains("RequestSuggestions(response.Results, SearchResultsPresentation.RequestPageLimit)", searchViewModel, StringComparison.Ordinal);
        Assert.Contains($".Take({contract.GetProperty("request_dialog_limit").GetInt32()})", globalSearch, StringComparison.Ordinal);
    }

    [Fact]
    public void TypingUsesOnePersistentNativeInputAndDoesNotWaitForFilterWarmup()
    {
        var xaml = ReadRepoFile("src", "SiloPlayer", "Views", "SearchPage.xaml");
        var code = ReadRepoFile("src", "SiloPlayer", "Views", "SearchPage.xaml.cs");
        var handler = Slice(code, "private void SearchBox_TextChanged", "private async void SearchBox_KeyDown");

        Assert.DoesNotContain("SearchBoxClearButton", xaml);
        Assert.DoesNotContain("ResultsSearchBoxClearButton", xaml);
        Assert.Equal(1, xaml.Split("x:Name=\"SearchBox\"").Length - 1);
        Assert.DoesNotContain("x:Name=\"ResultsSearchBox\"", xaml);
        Assert.DoesNotContain("EnsureInitializedAsync", handler);
        Assert.Contains("TimeSpan.FromMilliseconds(100)", handler);
        Assert.Contains("ShowResultsShellForCurrentQuery();", handler);
        Assert.Contains("RestoreSearchFocus(focusState);", handler);
        var restoreFocus = handler.IndexOf("RestoreSearchFocus(focusState);", StringComparison.Ordinal);
        var executeSearch = handler.IndexOf("await ViewModel.SearchCommand.ExecuteAsync(true)", StringComparison.Ordinal);
        Assert.True(restoreFocus >= 0 && executeSearch > restoreFocus);

        var positionHelper = Slice(code, "private void PositionSearchSurface", "private async void SearchBox_KeyDown");
        Assert.Contains("? EmptySearchHost", positionHelper);
        Assert.Contains(": ResultsSearchHost", positionHelper);
        Assert.Contains("TransformToVisual(SearchRoot)", positionHelper);
        Assert.DoesNotContain("Children.Remove(SearchSurface)", code);
        Assert.DoesNotContain("Children.Add(SearchSurface)", code);
        Assert.Contains("SearchBox.Focus", positionHelper);
        Assert.Contains("SearchBox.SelectionStart = SearchBox.Text.Length", positionHelper);
    }

    [Fact]
    public void SearchChromeUsesTheWebUiDimensionsWithoutOversizedCornerRadii()
    {
        var xaml = ReadRepoFile("src", "SiloPlayer", "Views", "SearchPage.xaml");
        var code = ReadRepoFile("src", "SiloPlayer", "Views", "SearchPage.xaml.cs");

        Assert.True(xaml.Split("Height=\"56\"").Length - 1 >= 3);
        Assert.True(xaml.Split("VerticalContentAlignment=\"Center\"").Length - 1 >= 1);
        // The end padding leaves room for the clear button (official pe-10 / pe-12).
        Assert.Contains("Padding=\"48,16,48,16\"", xaml);
        Assert.DoesNotContain("Padding=\"48,0,12,0\"", xaml);
        Assert.True(xaml.Split("TextWrapping=\"NoWrap\"").Length - 1 >= 1);
        Assert.Contains("AutomationProperties.Name=\"Search scope\"", xaml);
        Assert.Contains("Height=\"40\"", xaml);
        Assert.Contains("CornerRadius=\"20\"", xaml);
        Assert.True(xaml.Split("Height=\"32\"").Length - 1 >= 3);
        Assert.True(xaml.Split("CornerRadius=\"16\"").Length - 1 >= 3);
        Assert.DoesNotContain("CornerRadius=\"999\"", xaml);
        Assert.DoesNotContain("new CornerRadius(999)", code);
        Assert.Contains("new CornerRadius(16)", code);
    }

    [Fact]
    public void PrimarySearchMatchesWebUiDefaultSortAndDefersFacetScanUntilFiltersOpen()
    {
        var xaml = ReadRepoFile("src", "SiloPlayer", "Views", "SearchPage.xaml");
        var viewModel = ReadRepoFile("src", "SiloPlayer", "ViewModels", "SearchViewModel.cs");
        var page = ReadRepoFile("src", "SiloPlayer", "Views", "SearchPage.xaml.cs");
        var initialize = Slice(page, "private async Task InitializeAsync()", "private void UpdateResultsState()");
        var fetch = Slice(viewModel, "private Task<CatalogResponse> FetchCatalogPageAsync", "private string? RequestSearchType()");
        var debounce = Slice(page, "private void SearchBox_TextChanged", "private void ShowResultsShellForCurrentQuery");
        var enter = Slice(page, "private async void SearchBox_KeyDown", "private void PersonCard_Click");
        var openFilters = Slice(page, "private async void OpenResultFilters_Click", "private async void CloseResultFilters_Click");

        Assert.DoesNotContain("LoadFiltersAsync", initialize);
        Assert.Contains("await ViewModel.LoadMediaScopeAsync();", initialize);
        Assert.DoesNotContain("EnsureSearchFiltersLoadedAsync", debounce);
        Assert.DoesNotContain("EnsureSearchFiltersLoadedAsync", enter);
        Assert.Contains("await EnsureSearchFiltersLoadedAsync();", openFilters);
        Assert.Contains("ViewModel.LoadFiltersAsync(mediaType)", page);
        Assert.DoesNotContain("q: normalizedQuery", viewModel);
        Assert.Contains("type: normalizedType", viewModel);
        // Official #4450: a text search ranks by relevance until the viewer picks another sort.
        Assert.Contains("private string _sortField = SearchResultsPresentation.RelevanceSort", viewModel);
        Assert.Contains("Content=\"Relevance\" Tag=\"relevance\" IsSelected=\"True\"", xaml);
        Assert.Contains("loc:Localized.Content=\"web.catalog.sort.relevance\"", xaml);
        Assert.Contains("Content=\"Date Added\" Tag=\"added_at\"", xaml);
        Assert.DoesNotContain("Content=\"Date Added\" Tag=\"added_at\" IsSelected=\"True\"", xaml);
        Assert.Contains("var requestSort = GetRequestSortField();", fetch);
        Assert.Contains("sort: requestSort", fetch);
        Assert.Contains("order: GetRequestSortOrder()", fetch);
        Assert.Contains("SearchResultsPresentation.RequestSort(SortField, RelevanceChosen, SortOrder)", viewModel);
        Assert.Contains("search_timing.txt", viewModel);
    }

    [Fact]
    public void DesktopApiTransportMatchesBrowserCompressionAndStreamsJsonResponses()
    {
        var app = ReadRepoFile("src", "SiloPlayer", "App.xaml.cs");
        var transport = ReadRepoFile("src", "SiloPlayer.Core", "Api", "SiloHttpClientFactory.cs");
        var apiClient = ReadRepoFile("src", "SiloPlayer.Core", "Api", "SiloApiClient.cs");

        Assert.Contains("SiloHttpClientFactory.CreateClient()", app);
        Assert.Contains("AutomaticDecompression = DecompressionMethods.All", transport);
        Assert.Contains("DefaultRequestVersion = HttpVersion.Version20", transport);
        Assert.Contains("DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower", transport);
        Assert.Contains("HttpCompletionOption.ResponseHeadersRead", apiClient);
    }

    [Fact]
    public void LocalCatalogResultsAreNotBlockedByOptionalDiscovery()
    {
        var source = ReadRepoFile("src", "SiloPlayer", "ViewModels", "SearchViewModel.cs");
        var searchMethod = Slice(source, "private async Task SearchAsync(bool? liveTyping", "private async Task SearchCompanionsAsync");
        var catalogPublish = source.IndexOf("var response = await catalogTask", StringComparison.Ordinal);
        var discoveryPublish = source.IndexOf("_ = SetOutsidePageAsync(1)", StringComparison.Ordinal);

        Assert.True(catalogPublish >= 0);
        Assert.True(discoveryPublish > catalogPublish);
        Assert.Contains("[RelayCommand(AllowConcurrentExecutions = true)]", source);
        Assert.DoesNotContain("await Task.WhenAll(catalogTask, peopleTask, outsideTask)", source);
        Assert.Contains("timeout.CancelAfter(TimeSpan.FromSeconds(6))", source);
        Assert.Contains("ReferenceEquals(_searchCts, owner)", source);
        Assert.Contains("IsCurrentSearchOwner(searchCts, querySnapshot)", source);
        Assert.Contains("BuildSearchKey(querySnapshot)", source);
        Assert.Contains("string.Equals(_lastAppliedSearchKey, searchKey, StringComparison.Ordinal)", source);
        Assert.Contains("ReplaceMediaResults(response.Items)", source);
        Assert.Contains("BulkObservableCollection<MediaItem> Results", source);
        Assert.Contains("Results.AddRange(items)", source);
        Assert.Contains("ReplacePeopleResults(people)", source);
        Assert.Contains("_lastAppliedSearchKey = searchKey", source);
        Assert.Contains("IsCurrentSearchQuery(querySnapshot)", source);
        Assert.DoesNotContain("if (ct.IsCancellationRequested || !IsCurrentSearchQuery(querySnapshot)) return;", searchMethod);
        Assert.Contains("private bool IsCurrentSearchOwner(CancellationTokenSource owner, string querySnapshot)", source);
        Assert.Contains("ReferenceEquals(_searchCts, owner)", source);
        Assert.Contains("public async Task SetOutsidePageAsync(int page)", source);
        Assert.Contains("generation != _queryGeneration", source);
        Assert.Contains("key != BuildSearchKey(Query.Trim())", source);
        var replaceMedia = searchMethod.IndexOf("ReplaceMediaResults(response.Items)", StringComparison.Ordinal);
        var searchOutside = searchMethod.IndexOf("StartOutsideSearchAfterDelayAsync(querySnapshot,", StringComparison.Ordinal);
        Assert.True(replaceMedia >= 0 && searchOutside > replaceMedia);
    }

    [Fact]
    public void ScopeChangesStartTheVisibleSearchBeforePersistingPreferenceCompletes()
    {
        var source = ReadRepoFile("src", "SiloPlayer", "ViewModels", "SearchViewModel.cs");
        var scopeHandler = Slice(source, "public async Task SetMediaScopeAsync", "public async Task SetMediaTypeAsync");
        var typeHandler = Slice(source, "public async Task SetMediaTypeAsync", "private async Task SaveMediaScopePreferenceAsync");

        Assert.Contains("_ = SaveMediaScopePreferenceAsync(MediaScope);", scopeHandler);
        Assert.Contains("_ = SaveMediaScopePreferenceAsync(MediaScope);", typeHandler);
        Assert.DoesNotContain("await _settingsApi.PutSettingAsync(\"search.media_scope\"", scopeHandler);
        Assert.DoesNotContain("await _settingsApi.PutSettingAsync(\"search.media_scope\"", typeHandler);
        var scopeSave = scopeHandler.IndexOf("_ = SaveMediaScopePreferenceAsync(MediaScope);", StringComparison.Ordinal);
        var scopeSearch = scopeHandler.IndexOf("await SearchAsync();", StringComparison.Ordinal);
        var typeSave = typeHandler.IndexOf("_ = SaveMediaScopePreferenceAsync(MediaScope);", StringComparison.Ordinal);
        var typeSearch = typeHandler.IndexOf("await SearchAsync();", StringComparison.Ordinal);
        Assert.True(scopeSave >= 0 && scopeSearch > scopeSave);
        Assert.True(typeSave >= 0 && typeSearch > typeSave);
    }

    [Fact]
    public void OptionalDiscoveryAndErrorsRefreshVisibleSearchState()
    {
        var source = ReadRepoFile("src", "SiloPlayer", "Views", "SearchPage.xaml.cs");
        var ctor = Slice(source, "public SearchPage()", "protected override void OnNavigatedTo");
        var state = Slice(source, "private void UpdateResultsState", "private void UpdateRequestResults");

        Assert.Contains("ViewModel.OutsideLibraryResults.CollectionChanged", ctor);
        Assert.Contains("UpdateResultsState();", ctor);
        Assert.Contains("nameof(ViewModel.ErrorMessage)", ctor);
        Assert.Contains("nameof(ViewModel.OutsideSettled)", ctor);
        Assert.Contains("ViewModel.OutsideLibraryResults.Count", Slice(source, "private void UpdateRequestRegion", "private void UpdateRequestResults"));
        Assert.Contains("NoResultsText.Visibility = Show(overview && nothingFound)", state);
        // Official #4450: no header count over the results; the library count lives in the result views.
        Assert.DoesNotContain("ResultCountPanel", source);
        Assert.DoesNotContain("web.catalog.page.inLibraryCount", state);
        Assert.Contains("SearchLoadingRepeater.Visibility = Show(", state);
        Assert.Contains("ViewModel.Results.Count == 0", state);
        Assert.Contains("UpdateRequestRegion(", state);

        // The request row reads the discovery answer, and nothing is said about "no items" before it arrives.
        var requestState = Slice(source, "private void UpdateRequestRegion", "private void UpdateRequestResults");
        Assert.Contains("RequestResultsSection.Visibility = Show(wanted && !hidden)", requestState);
        Assert.Contains("RequestOverviewSection.Visibility = Show(row)", requestState);
        Assert.Contains("var requestsSettled = !requestsEnabled || (!deciding && !ViewModel.IsOutsideLoading);", state);
        Assert.DoesNotContain("hasLocalResults", requestState);
    }

    [Fact]
    public void ReloadedPeopleAndRequestResultsDoNotKeepRetiredCardState()
    {
        var source = ReadRepoFile("src", "SiloPlayer", "Views", "SearchPage.xaml.cs");
        var ctor = Slice(source, "public SearchPage()", "protected override void OnNavigatedTo");

        // A cancelled photo source is dropped, so the next people list loads its photos with a fresh one.
        Assert.DoesNotContain("_peoplePhotosCts?.Cancel();", source);
        Assert.Contains("CancelPeoplePhotos();", Slice(ctor, "ViewModel.PeopleResults.CollectionChanged", "ViewModel.OutsideLibraryResults.CollectionChanged"));
        Assert.Contains("_peoplePhotosCts = null;", Slice(source, "private void CancelPeoplePhotos()", "private void BuildResultChrome()"));
        // The rail's cards hold the result objects, so reloaded results with the same titles rebuild it.
        Assert.Contains("_railKey = null;", Slice(ctor, "ViewModel.OutsideLibraryResults.CollectionChanged", "ViewModel.PropertyChanged +="));
        // Only a failed search hides the library's titles.
        Assert.Contains("var failed = ViewModel.SearchFailed;", source);
    }

    [Fact]
    public void SearchResultsExposeWebStyleScrollToTopAffordance()
    {
        var xaml = ReadRepoFile("src", "SiloPlayer", "Views", "SearchPage.xaml");
        var source = ReadRepoFile("src", "SiloPlayer", "Views", "SearchPage.xaml.cs");

        Assert.Contains("x:Name=\"SearchScrollToTopButton\"", xaml);
        Assert.Contains("ToolTipService.ToolTip=\"Back to top\"", xaml);
        Assert.Contains("AutomationProperties.Name=\"Back to top\"", xaml);
        Assert.Contains("ResultsScroll.VerticalOffset > 720", source);
        Assert.Contains("ResultsScroll.ChangeView(null, 0, null)", source);
        Assert.Contains("SearchBox.Focus(FocusState.Programmatic)", source);
        Assert.Contains("_resultsScrollUserScrolled", source);
        Assert.Contains("ResultsScroll.ChangeView(null, 0, null, disableAnimation: true)", source);
        Assert.Contains("ResultsScroll.VerticalOffset > Presentation.ScrollStart", source);
        Assert.Contains("Avoid firing an automatic \"load more\" while the initial result grid", source);
        Assert.Contains("!_resultsScrollUserScrolled ||", source);
        // Only the full library list windows through the pages; the overview reads the first page.
        Assert.Contains("_shownView != SearchView.Library ||", source);
        // A load-more that failed waits for Retry or a new search; scrolling near the bottom does not send it again.
        Assert.Contains("ViewModel.ErrorMessage != null ||", Slice(source, "private async void ResultsScroll_ViewChanged", "private void SearchScrollToTop_Click"));
    }

    [Fact]
    public void TextThePageSetsItselfIsNotSearchedAgainAsTyping()
    {
        var source = ReadRepoFile("src", "SiloPlayer", "Views", "SearchPage.xaml.cs");
        Assert.Contains("SearchBox.RegisterPropertyChangedCallback(TextBox.TextProperty", source);
        Assert.Contains("if (_isNavigated) SearchBox_TextChanged(SearchBox);", source);
        var handler = Slice(source, "private void SearchBox_TextChanged", "private async void RunTypingSearch");
        var compared = handler.IndexOf("var edited = textBox.Text != ViewModel.Query;", StringComparison.Ordinal);
        var assigned = handler.IndexOf("ViewModel.Query = textBox.Text;", StringComparison.Ordinal);
        var skipped = handler.IndexOf("if (!edited) return;", StringComparison.Ordinal);
        var debounced = handler.IndexOf("_searchDebounce.Start();", StringComparison.Ordinal);
        Assert.True(compared >= 0 && compared < assigned && assigned < skipped && skipped < debounced);
        Assert.Contains("_visit.Query = textBox.Text;", handler);
    }

    [Fact]
    public void EachSearchHistoryEntryCarriesItsOwnVisit()
    {
        var navigation = ReadRepoFile("src", "SiloPlayer", "Helpers", "NavigationService.cs");
        Assert.Contains("if (pageType == typeof(SearchPage) && parameter is not SearchVisit)", navigation);
        Assert.Contains("if (pageType == typeof(SearchPage)) return SearchPage.VisitFor(left).Shows(SearchPage.VisitFor(right));", navigation);
        var page = ReadRepoFile("src", "SiloPlayer", "Views", "SearchPage.xaml.cs");
        Assert.Contains("_visit.Filters = ViewModel.CaptureFilters();", Slice(page, "protected override void OnNavigatedFrom", "private void UICustomization_Changed"));
        // A search opened for one kind of title does not become the viewer's saved scope.
        Assert.Contains("SetMediaTypeAsync(requestedScope, remember: false)", page);
        // The placeholder stays the localized one from the markup.
        Assert.DoesNotContain("SearchBox.PlaceholderText =", page);
    }

    [Fact]
    public void PeopleResultsScrollSidewaysInTheSharedCarousel()
    {
        var xaml = ReadRepoFile("src", "SiloPlayer", "Views", "SearchPage.xaml");
        var scroller = Slice(xaml, "x:Name=\"PeopleScroller\"", "</ScrollViewer>");
        Assert.Contains("x:Name=\"PeopleRepeater\"", scroller);
        Assert.Contains("HorizontalScrollMode=\"Enabled\"", scroller);
        Assert.Contains("new CarouselRail(PeopleScroller, webUiEdges: true)", ReadRepoFile("src", "SiloPlayer", "Views", "SearchPage.xaml.cs"));
    }

    [Fact]
    public void DiscoveryResultsMatchTheCurrentWebUiVariants()
    {
        var pageXaml = ReadRepoFile("src", "SiloPlayer", "Views", "SearchPage.xaml");
        var pageCode = ReadRepoFile("src", "SiloPlayer", "Views", "SearchPage.xaml.cs");
        var viewModel = ReadRepoFile("src", "SiloPlayer", "ViewModels", "SearchViewModel.cs");
        var dialog = ReadRepoFile("src", "SiloPlayer", "Controls", "GlobalSearchDialog.xaml.cs");
        Assert.Contains("SearchResultsPresentation.RequestPageLimit", viewModel);
        Assert.DoesNotContain("x:Name=\"RequestResultsEyebrow\"", pageXaml);
        Assert.Contains("x:Name=\"RequestResultsTitle\"", pageXaml);
        Assert.Contains("x:Name=\"RequestOverviewSection\"", pageXaml);
        Assert.DoesNotContain("x:Name=\"RequestResultsCount\"", pageXaml);
        Assert.Contains("ElementPrepared=\"ExternalRequestCard_Prepared\"", pageXaml);
        Assert.Contains("ExternalTitleCard.Build(item", pageCode);
        var sharedCard = ReadRepoFile("src", "SiloPlayer", "Controls", "ExternalTitleCard.cs");
        Assert.Contains("if (pending || !CanDiscover()) return", sharedCard);
        Assert.Contains("finally { pending = false", sharedCard);
        Assert.DoesNotContain("await ViewModel.RequestOutsideTitleAsync(item)", pageCode);
        Assert.Contains("_requestsApi.CreateAsync(new()", viewModel);
        Assert.Contains("generation != _queryGeneration", viewModel);
        Assert.Contains("Text = \"Sending\"", sharedCard);

        Assert.Contains(".Take(4)", dialog);
        Assert.Contains("Text = \"REQUEST TO ADD\"", dialog);
        Assert.Contains("\"web.requests.toAdd.headerNoHits\"", dialog);
        Assert.Contains("Width = 40, Height = 56", dialog);
        Assert.Contains("metadata.Add(TypeLabel(item.MediaType))", dialog);
        Assert.DoesNotContain("Request to add\", FontSize = 11", dialog);
        Assert.Contains("Navigate<RequestDetailPage>", dialog);
    }

    [Fact]
    public void NullableArtworkStringsAreConvertedBeforeReachingImageSource()
    {
        var views = Path.Combine(FindRepositoryRoot(), "src", "SiloPlayer", "Views");
        foreach (var path in Directory.EnumerateFiles(views, "*.xaml", SearchOption.AllDirectories))
        {
            var xaml = File.ReadAllText(path);
            Assert.DoesNotContain("Source=\"{x:Bind PosterUrl}\"", xaml);
            Assert.DoesNotContain("Source=\"{x:Bind Item.PosterUrl}\"", xaml);
        }

        var converter = ReadRepoFile("src", "SiloPlayer", "Converters", "UrlToImageSourceConverter.cs");
        Assert.Contains("Uri.TryCreate", converter);
        Assert.Contains("GetImageAsync", converter);
        Assert.Contains("await bitmap.SetSourceAsync", converter);
    }

    private static string Slice(string source, string start, string end)
    {
        var startIndex = source.IndexOf(start, StringComparison.Ordinal);
        Assert.True(startIndex >= 0, $"Marker not found: {start}");
        var endIndex = source.IndexOf(end, startIndex, StringComparison.Ordinal);
        Assert.True(endIndex > startIndex, $"Marker not found after start: {end}");
        return source[startIndex..endIndex];
    }

    private static string ReadRepoFile(params string[] parts) =>
        File.ReadAllText(Path.Combine([FindRepositoryRoot(), .. parts]));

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
