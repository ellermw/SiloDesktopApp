namespace SiloPlayer.Tests;

// HomeViewModel lives in the WinUI project, which the unit-test project does not compile.
// These source tests pin the wiring only: they do not execute Home's loading.
public sealed class HomeLeaveStopsRowsSourceTests
{
    [Fact]
    public void LeavingHomeStillDeactivatesTheViewModelOnNavigation()
    {
        var page = Normalized("src", "SiloPlayer", "Views", "HomePage.xaml.cs");

        var leaving = MethodBody(page, "protected override void OnNavigatedFrom(NavigationEventArgs e)");
        Assert.Contains("Deactivate();", leaving);
        var deactivate = MethodBody(page, "internal void Deactivate()");
        Assert.Contains("ViewModel.SetActive(false);", deactivate);
    }

    [Fact]
    public void LeavingHomeCancelsTheLayoutReadAndTheRowReadsWithoutClearingRows()
    {
        var viewModel = Normalized("src", "SiloPlayer", "ViewModels", "HomeViewModel.cs");

        var setActive = MethodBody(viewModel, "public void SetActive(bool active)");
        Assert.Contains("_navigationCts.Cancel();", setActive);
        Assert.Contains("_sectionLoadCts?.Cancel();", setActive);
        // The generation moves on so a cut-off batch cannot count as a finished load.
        Assert.Contains("++_sectionLoadGeneration;", setActive);
        // Back keeps what had loaded: leaving never empties or reloads the mounted rows.
        Assert.DoesNotContain(".Clear()", setActive);
        Assert.DoesNotContain("_rawSections", setActive);
        Assert.DoesNotContain("LoadCompleted", setActive);
        // A refresh cut off partway has patched only some rows, so the next visit reloads.
        Assert.Contains("if (_realtimeRefreshInProgress) InvalidateCache();", setActive);
    }

    [Fact]
    public void ReturningToHomeGivesCutOffRowsALiveScope()
    {
        var viewModel = Normalized("src", "SiloPlayer", "ViewModels", "HomeViewModel.cs");

        var setActive = MethodBody(viewModel, "public void SetActive(bool active)");
        Assert.Contains("if (_sectionLoadCts is { IsCancellationRequested: true }) RenewSectionLoadScope();", setActive);
        var load = MethodBody(viewModel, "private async Task LoadAsync()");
        Assert.Contains("if (_navigationCts.IsCancellationRequested) _navigationCts = new CancellationTokenSource();", load);
    }

    [Fact]
    public void TheLayoutReadCarriesTheNavigationTokenAndCancelledReadsShowNoError()
    {
        var viewModel = Normalized("src", "SiloPlayer", "ViewModels", "HomeViewModel.cs");
        var load = MethodBody(viewModel, "private async Task LoadAsync()");

        Assert.Contains("await _homeApi.GetLayoutAsync(navigation);", load);
        Assert.DoesNotContain("GetLayoutAsync()", load);

        var cancelled = load.IndexOf("catch (Exception) when (navigation.IsCancellationRequested)", StringComparison.Ordinal);
        var failed = load.IndexOf("catch (Exception ex)", StringComparison.Ordinal);
        Assert.True(cancelled >= 0 && failed > cancelled, "the leave-cancellation catch must come before the general catch");
        var cancelledBody = load[cancelled..failed];
        Assert.Contains("IsLoading = false;", cancelledBody);
        Assert.DoesNotContain("ErrorMessage", cancelledBody);
        Assert.DoesNotContain("SetLocalizedMessage", cancelledBody);
    }

    [Fact]
    public void ALayoutThatArrivesAfterLeavingStartsNoRowBatch()
    {
        var viewModel = Normalized("src", "SiloPlayer", "ViewModels", "HomeViewModel.cs");
        var load = MethodBody(viewModel, "private async Task LoadAsync()");

        var retired = load.IndexOf("if (navigation.IsCancellationRequested) _sectionLoadCts.Cancel();", StringComparison.Ordinal);
        var batch = load.IndexOf("_layoutSectionBatch = (generation, FetchSectionItemsInBatchesAsync(generation, _sectionLoadCts.Token));", StringComparison.Ordinal);
        var guard = load.IndexOf("if (!_sectionLoadCts.IsCancellationRequested)", StringComparison.Ordinal);
        Assert.True(retired >= 0 && guard > retired && batch > guard, "the batch starts only on a live scope");
        // Left and re-entered before the old load unwound: the new visit finishes it.
        Assert.Contains("if (navigation.IsCancellationRequested && _isActive) _ = LoadAsync();", load);
    }

    [Fact]
    public void ReturningWithinTheCacheWindowResumesOnlyTheUnfinishedRows()
    {
        var viewModel = Normalized("src", "SiloPlayer", "ViewModels", "HomeViewModel.cs");
        var load = MethodBody(viewModel, "private async Task LoadAsync()");

        var cached = load.IndexOf("< CacheDuration)", StringComparison.Ordinal);
        var resume = load.IndexOf("ResumeUnfinishedSections();", StringComparison.Ordinal);
        Assert.True(cached >= 0 && resume > cached, "the cached-return path resumes unfinished rows");

        var resumption = MethodBody(viewModel, "private void ResumeUnfinishedSections()");
        Assert.Contains("if (!_isActive || _realtimeRefreshInProgress) return;", resumption);
        Assert.Contains("!batch.Completion.IsCompleted) return;", resumption);
        Assert.Contains("!section.LoadCompleted", resumption);
        Assert.Contains("onlyUnfinished: true", resumption);

        var fetch = MethodBody(viewModel, "private async Task FetchSectionItemsInBatchesAsync(");
        Assert.Contains("&& (!onlyUnfinished || !section.LoadCompleted)).ToList();", fetch);
        Assert.Contains("if (refreshRows != RefreshRows.All || onlyUnfinished)", fetch);
    }

    [Fact]
    public void RowsNotYetStartedNeverStartOnceTheScopeIsCancelled()
    {
        var viewModel = Normalized("src", "SiloPlayer", "ViewModels", "HomeViewModel.cs");

        var fetch = MethodBody(viewModel, "private async Task FetchSectionItemsInBatchesAsync(");
        // A queued row waits on the cancellable gate and re-checks currency before its request.
        Assert.Contains("await gate.WaitAsync(ct).ConfigureAwait(false);", fetch);
        Assert.Contains("isCurrent = IsCurrentSectionLoad(generation, ct, sectionId)", fetch);
        var current = MethodBody(viewModel, "private bool IsCurrentSectionLoad(int generation, CancellationToken ct, string sectionId) =>");
        Assert.Contains("!ct.IsCancellationRequested", current);

        // A cancelled row is neither applied, marked failed nor shown as an error row.
        var cancelled = fetch.IndexOf("catch (OperationCanceledException) when (ct.IsCancellationRequested)", StringComparison.Ordinal);
        var failed = fetch.IndexOf("catch (Exception ex)", StringComparison.Ordinal);
        Assert.True(cancelled >= 0 && failed > cancelled);
        Assert.DoesNotContain("loadFailed: true", fetch[cancelled..failed]);
    }

    private static string Normalized(params string[] parts) => File.ReadAllText(Path.Combine([FindRepositoryRoot(), .. parts])).Replace("\r\n", "\n");

    // From a method's signature to the closing brace at its own indent (the next line that is exactly "    }").
    private static string MethodBody(string source, string signature)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, "missing " + signature);
        var end = source.IndexOf("\n    }\n", start, StringComparison.Ordinal);
        var semicolon = source.IndexOf(";\n", start, StringComparison.Ordinal);
        // An expression-bodied member ends at its semicolon, before any later block.
        if (signature.EndsWith("=>", StringComparison.Ordinal))
        {
            // The expression runs to the first ";" that ends a line.
            return source[start..(semicolon + 1)];
        }
        Assert.True(end > start, "unterminated " + signature);
        return source[start..end];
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
