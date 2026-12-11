using System.Net;
using SiloPlayer.Core.Api;
using SiloPlayer.ViewModels;

namespace SiloPlayer.Tests;

/// <summary>
/// Search "load more" continues from the rows the server has returned (official silo-server
/// internal/apiv2/catalog_items.go browseCatalog: the next position is the rows it returned, and page.has_more is
/// always sent), not from the number of cards shown.
/// </summary>
public sealed class SearchContinuationBehaviorTests
{
    private static string Body(string[] ids, bool? hasMore = null, int? total = null, string? window = null)
    {
        var parts = new List<string>
        {
            "\"items\":[" + string.Join(",", ids.Select(id => "{\"content_id\":\"" + id + "\",\"title\":\"" + id + "\"}")) + "]"
        };
        if (total is { } count) parts.Add("\"total\":" + count);
        if (window != null) parts.Add("\"window_cursor\":\"" + window + "\"");
        if (hasMore is { } more) parts.Add("\"page\":{\"has_more\":" + (more ? "true" : "false") + "}");
        return "{" + string.Join(",", parts) + "}";
    }

    [Fact]
    public async Task APageThatRepeatsACardStillAdvancesTheNextSeekByTheRowsReturned()
    {
        using var wire = new Wire((_, seek) => seek switch
        {
            0 => Body(["a", "b", "c"], hasMore: true, window: "w"),
            3 => Body(["c", "d", "e"], hasMore: true),
            6 => Body(["f"], hasMore: false),
            _ => throw new InvalidOperationException("unexpected seek " + seek),
        });
        var vm = wire.Model("fixture");
        await vm.SearchCommand.ExecuteAsync(null);
        await vm.LoadMoreAsync();
        Assert.Equal(["a", "b", "c", "d", "e"], vm.Results.Select(item => item.ContentId));
        await vm.LoadMoreAsync();
        Assert.Equal(["a", "b", "c", "d", "e", "f"], vm.Results.Select(item => item.ContentId));
        Assert.Equal([0, 3, 6], wire.Seeks); // six rows were returned before the third request, five cards shown
        Assert.Null(vm.ErrorMessage);
    }

    [Fact]
    public async Task AFirstPageRepeatShowsOnceAndCountsTowardTheRetainedWindow()
    {
        var firstCards = Enumerable.Range(0, 59).Select(i => "a" + i).ToArray();
        using var wire = new Wire((_, seek) => seek switch
        {
            0 => Body([.. firstCards, "a0"], hasMore: true, window: "w"),
            60 => Body(["b"], hasMore: true),
            61 => Body(["z"], hasMore: false),
            _ => throw new InvalidOperationException("unexpected seek " + seek),
        });
        var vm = wire.Model("fixture");
        await vm.SearchCommand.ExecuteAsync(null);
        Assert.Equal(firstCards, vm.Results.Select(item => item.ContentId));
        await vm.LoadMoreAsync();
        Assert.Equal(firstCards.Append("b"), vm.Results.Select(item => item.ContentId));

        Assert.True(await vm.RefreshCatalogMetadataAsync());
        Assert.Equal(firstCards.Append("b"), vm.Results.Select(item => item.ContentId));
        await vm.LoadMoreAsync();
        Assert.Equal([0, 60, 0, 60, 61], wire.Seeks);
        Assert.Equal("z", vm.Results[^1].ContentId);
    }

    [Fact]
    public async Task APageOfOnlyRepeatedCardsDoesNotAskForTheSamePositionAgain()
    {
        using var wire = new Wire((_, seek) => seek switch
        {
            0 => Body(["a", "b", "c"], hasMore: true, window: "w"),
            3 => Body(["a", "b"], hasMore: true),
            5 => Body(["d"], hasMore: false),
            _ => throw new InvalidOperationException("unexpected seek " + seek),
        });
        var vm = wire.Model("fixture");
        await vm.SearchCommand.ExecuteAsync(null);
        await vm.LoadMoreAsync();
        Assert.Equal(["a", "b", "c"], vm.Results.Select(item => item.ContentId));
        Assert.True(vm.LibraryHasMore);
        await vm.LoadMoreAsync();
        Assert.Equal(["a", "b", "c", "d"], vm.Results.Select(item => item.ContentId));
        Assert.Equal([0, 3, 5], wire.Seeks);
    }

    [Fact]
    public async Task HasMoreFalseEndsTheWindowEvenWhenNoTotalIsSent()
    {
        using var wire = new Wire((_, seek) => seek switch
        {
            0 => Body(["a", "b"], hasMore: true, window: "w"),
            2 => Body(["c", "d"], hasMore: false), // skip_total: no total, and the server says this is the last page
            _ => throw new InvalidOperationException("unexpected seek " + seek),
        });
        var vm = wire.Model("fixture");
        await vm.SearchCommand.ExecuteAsync(null);
        await vm.LoadMoreAsync();
        Assert.False(vm.LibraryHasMore);
        await vm.LoadMoreAsync();
        Assert.Equal([0, 2], wire.Seeks);
        Assert.Equal(4, vm.Results.Count);
    }

    [Fact]
    public async Task AResponseWithoutAPageObjectFallsBackToTheTotalRule()
    {
        using var wire = new Wire((_, seek) => seek switch
        {
            0 => Body(["a", "b"], hasMore: true, window: "w"),
            2 => Body(["c", "d"]), // no page object and no total: more is assumed
            4 => Body(["e"], total: 5), // the rows read reach the total: no more
            _ => throw new InvalidOperationException("unexpected seek " + seek),
        });
        var vm = wire.Model("fixture");
        await vm.SearchCommand.ExecuteAsync(null);
        await vm.LoadMoreAsync();
        Assert.True(vm.LibraryHasMore);
        await vm.LoadMoreAsync();
        Assert.False(vm.LibraryHasMore);
        await vm.LoadMoreAsync();
        Assert.Equal([0, 2, 4], wire.Seeks);
        Assert.Equal(5, vm.Results.Count);
    }

    [Fact]
    public async Task AnEmptyResponseWithoutAPageObjectEndsTheWindow()
    {
        using var wire = new Wire((_, seek) => seek switch
        {
            0 => Body(["a", "b"], hasMore: true, window: "w"),
            2 => Body([]),
            _ => throw new InvalidOperationException("unexpected seek " + seek),
        });
        var vm = wire.Model("fixture");
        await vm.SearchCommand.ExecuteAsync(null);
        await vm.LoadMoreAsync();
        Assert.False(vm.LibraryHasMore);
        Assert.Equal(2, vm.Results.Count);
    }

    [Fact]
    public async Task ANewQueryStartsAtTheTopAndMayShowCardsTheLastQueryShowed()
    {
        using var wire = new Wire((query, seek) => (query, seek) switch
        {
            ("alpha", 0) => Body(["a", "b"], hasMore: true, window: "wa"),
            ("alpha", 2) => Body(["b", "c"], hasMore: true),
            ("beta", 0) => Body(["b", "x"], hasMore: true, window: "wb"),
            ("beta", 2) => Body(["a"], hasMore: false),
            _ => throw new InvalidOperationException($"unexpected {query} seek {seek}"),
        });
        var vm = wire.Model("alpha");
        await vm.SearchCommand.ExecuteAsync(null);
        await vm.LoadMoreAsync();
        Assert.Equal(["a", "b", "c"], vm.Results.Select(item => item.ContentId));

        vm.Query = "beta";
        await vm.SearchCommand.ExecuteAsync(null);
        Assert.Equal(["b", "x"], vm.Results.Select(item => item.ContentId));
        await vm.LoadMoreAsync();
        // Two rows were read for this query (not four from the last one), and "a" is new on this result set.
        Assert.Equal(["b", "x", "a"], vm.Results.Select(item => item.ContentId));
        Assert.Equal(["alpha:0", "alpha:2", "beta:0", "beta:2"], wire.Requests.Select(request => request.Query + ":" + request.Seek));
    }

    [Fact]
    public async Task AFailedLoadMoreAfterARepeatedPageRetriesTheSamePosition()
    {
        using var wire = new Wire((_, seek) => seek switch
        {
            0 => Body(["a", "b"], hasMore: true, window: "w"),
            2 => Body(["b", "c"], hasMore: true),
            4 => Body(["d"], hasMore: false),
            _ => throw new InvalidOperationException("unexpected seek " + seek),
        });
        var vm = wire.Model("fixture");
        await vm.SearchCommand.ExecuteAsync(null);
        await vm.LoadMoreAsync();
        Assert.Equal(["a", "b", "c"], vm.Results.Select(item => item.ContentId));

        wire.FailNext = true;
        await vm.LoadMoreAsync();
        Assert.NotNull(vm.ErrorMessage);
        Assert.Equal(["a", "b", "c"], vm.Results.Select(item => item.ContentId)); // the titles stay
        Assert.True(vm.LibraryHasMore);

        await vm.LoadMoreAsync(); // retry from the same position
        Assert.Null(vm.ErrorMessage);
        Assert.Equal(["a", "b", "c", "d"], vm.Results.Select(item => item.ContentId));
        // The read that failed and the retry both ask for position 4: a failed page moves nothing.
        Assert.Equal([0, 2], wire.Seeks.Take(2));
        Assert.True(wire.Seeks.Count >= 4);
        Assert.All(wire.Seeks.Skip(2), seek => Assert.Equal(4, seek));
    }

    [Fact]
    public async Task ARereadWindowContinuesAfterEveryRowItRead()
    {
        string[] Ids(string prefix, int from, int count) => Enumerable.Range(from, count).Select(i => prefix + i).ToArray();
        using var wire = new Wire((_, seek) => seek switch
        {
            0 => Body(Ids("a", 0, 60), hasMore: true, window: "w"),
            60 => Body([.. Ids("a", 59, 1), .. Ids("b", 0, 59)], hasMore: true), // repeats the last card of the first page
            120 => Body(["z"], hasMore: false),
            _ => throw new InvalidOperationException("unexpected seek " + seek),
        });
        var vm = wire.Model("fixture");
        await vm.SearchCommand.ExecuteAsync(null);
        await vm.LoadMoreAsync();
        Assert.Equal(119, vm.Results.Select(item => item.ContentId).Distinct().Count());

        Assert.True(await vm.RefreshCatalogMetadataAsync());
        Assert.Equal(Ids("a", 0, 60).Concat(Ids("b", 0, 59)), vm.Results.Select(item => item.ContentId));
        Assert.True(vm.LibraryHasMore);
        await vm.LoadMoreAsync();
        Assert.Equal(120, wire.Seeks[^1]); // 120 rows were read by the reread window
        Assert.Equal("z", vm.Results[^1].ContentId);
    }

    [Fact]
    public async Task AFailedRereadDoesNotLetAnOldLoadMoreReviveItsWindow()
    {
        using var wire = new Wire((_, seek) => seek switch
        {
            0 => Body(["a", "b"], hasMore: true, window: "old"),
            2 => Body(["b", "stale"], hasMore: true, total: 5, window: "old"),
            _ => throw new InvalidOperationException("unexpected seek " + seek),
        });
        var vm = wire.Model("fixture");
        await vm.SearchCommand.ExecuteAsync(null);
        // Leave and return to the retained results without creating a new search owner.
        vm.CancelPendingSearch();
        vm.BeginSearchVisit();

        var oldPageStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldPageReply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rereadReply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        wire.BeforeCatalogReply = seek =>
        {
            if (seek == 0) return rereadReply.Task;
            oldPageStarted.TrySetResult();
            return oldPageReply.Task;
        };
        var loadMore = vm.LoadMoreAsync();
        await oldPageStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var reread = vm.RefreshCatalogMetadataAsync();
        oldPageReply.SetResult();
        await loadMore;
        rereadReply.SetException(new InvalidOperationException("fixture reread failed"));

        Assert.False(await reread);
        Assert.Equal(["a", "b"], vm.Results.Select(item => item.ContentId));
        Assert.Equal(2, vm.TotalCount);
        Assert.False(vm.LibraryHasMore);
        Assert.False(vm.IsLoadingMore);
        await vm.LoadMoreAsync();
        Assert.Equal([0, 2, 0], wire.Seeks);
    }

    private sealed class Wire(Func<string, int, string> catalog) : HttpMessageHandler
    {
        private readonly object _gate = new();
        private readonly List<(string Query, int Seek)> _requests = [];
        public bool FailNext;
        public Func<int, Task>? BeforeCatalogReply;

        public List<(string Query, int Seek)> Requests { get { lock (_gate) return [.. _requests]; } }
        public List<int> Seeks { get { lock (_gate) return _requests.Select(request => request.Seek).ToList(); } }

        public SearchViewModel Model(string query)
        {
            var client = new SiloApiClient(new HttpClient(this)); client.SetBaseUrl("https://search-continuation.invalid");
            return new(new CatalogApi(client), new PeopleApi(client), new RequestsApi(client), new SettingsApi(client))
            { Query = query, MediaScope = "audiobook", MediaType = "audiobook" };
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            string json;
            if (uri.AbsolutePath == "/api/v2/catalog")
            {
                var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
                    .Select(part => part.Split('=', 2)).ToDictionary(part => Uri.UnescapeDataString(part[0]),
                        part => part.Length > 1 ? Uri.UnescapeDataString(part[1]) : "");
                var seek = query.TryGetValue("seek", out var value) ? int.Parse(value) : 0;
                lock (_gate) _requests.Add((query["q"], seek));
                if (FailNext)
                {
                    FailNext = false;
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{\"error\":\"fixture\"}") };
                }
                if (BeforeCatalogReply is { } wait) await wait(seek).WaitAsync(ct).ConfigureAwait(false);
                json = catalog(query["q"], seek);
            }
            else if (uri.AbsolutePath == "/api/v2/catalog/search/capabilities") json = "{\"people_media_scope\":true}";
            else if (uri.AbsolutePath == "/api/v2/requests/status") json = "{\"requests_enabled\":false}";
            else json = "{\"items\":[]}";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
        }
    }
}
