using System.Net;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using P = SiloPlayer.Core.Services.Admin.AdminDirectConnectionsPeerRules;

namespace SiloPlayer.Tests;

/// <summary>
/// The connected devices' paging and search rules and wire shapes, and the address list editor's rules: the official <c>directConnections.test.ts</c>
/// hook cases, <c>addressList.test.ts</c> and <c>AddressListField.test.tsx</c> (Silo Server 82d2a3b4265292df4242058ffd04a97eb7f43ed6, #5927), on
/// synthetic data.
/// </summary>
public sealed class AdminDirectConnectionsPagingTests
{
    private static AdminDirectConnectionPeer Peer(int number) =>
        new($"d{number}", $"Device {number}", $"u{number}", $"user{number}", $"192.0.2.{number}:41641", 8094, new(2026, 11, 22, 9, 0, 0, TimeSpan.Zero), "ipv4", "direct", new("api", "api", "API"));

    private static AdminDirectConnectionPeerPage Page(int from, int count, string? next, long total, bool engine = true) =>
        new([.. Enumerable.Range(from, count).Select(Peer)], next, total, engine);

    // ── the rules ────────────────────────────────────────

    [Fact]
    public void ThePagesShowTheirRowsInOrderAndTheFirstPagesTotalAndTheLastPagesCursor()
    {
        var pages = new AdminPeerPages([Page(1, 50, "c2", 120), Page(51, 50, "c3", 120)]);
        Assert.Equal(100, pages.Rows.Count);
        Assert.Equal("d1", pages.Rows[0].DeviceId);
        Assert.Equal("d100", pages.Rows[^1].DeviceId);
        Assert.Equal(120, pages.Total);
        Assert.Equal("c3", pages.NextCursor);
        Assert.True(pages.HasMore);
        Assert.False(new AdminPeerPages([Page(1, 10, null, 10)]).HasMore);
        Assert.False(new AdminPeerPages([Page(1, 10, "", 10)]).HasMore);
        Assert.True(AdminPeerPages.Empty.IsEmpty);
        Assert.Null(AdminPeerPages.Empty.Total);
    }

    [Fact]
    public void ADeviceThePagesShowTwiceShowsOnceAtItsFirstPlace()
    {
        var pages = new AdminPeerPages([Page(1, 3, "c2", 6), Page(3, 3, null, 6)]);
        Assert.Equal(["d1", "d2", "d3", "d4", "d5"], pages.Rows.Select(row => row.DeviceId));
    }

    [Fact]
    public void AReplicaWithoutTheEngineKeepsTheCachedPagesCursorIncluded()
    {
        var cached = new AdminPeerPages([Page(1, 50, "c2", 120)]);
        var nothing = new AdminPeerPages([Page(1, 0, null, 0, engine: false)]);
        Assert.Same(cached, P.Merge(cached, nothing));
        // The same answer with nothing cached is the list.
        Assert.Same(nothing, P.Merge(AdminPeerPages.Empty, nothing));
        Assert.Same(nothing, P.Merge(null, nothing));
        // A running engine that reports no devices does replace the list.
        var empty = new AdminPeerPages([Page(1, 0, null, 0)]);
        Assert.Same(empty, P.Merge(cached, empty));
        // A deeper read that ends on a page saying nothing keeps the cache whole.
        var deep = new AdminPeerPages([Page(1, 50, "c2", 120), Page(51, 0, null, 0, engine: false)]);
        Assert.Same(cached, P.Merge(cached, deep));
    }

    [Fact]
    public void LoadMoreAppendsThePageUnlessItSaysNothing()
    {
        var cached = new AdminPeerPages([Page(1, 50, "c2", 120)]);
        var appended = P.Append(cached, Page(51, 50, "c3", 120));
        Assert.Equal(100, appended.Rows.Count);
        Assert.Equal("c3", appended.NextCursor);
        Assert.Same(cached, P.Append(cached, Page(51, 0, null, 0, engine: false)));
        // An empty page from a running engine ends the list.
        var ended = P.Append(cached, Page(51, 0, null, 120));
        Assert.Equal(50, ended.Rows.Count);
        Assert.False(ended.HasMore);
    }

    [Theory]
    [InlineData(false, 50, "", false)]
    [InlineData(false, 51, "", true)]
    [InlineData(false, null, "", false)]
    [InlineData(true, 10, "", true)]
    [InlineData(false, 10, "x", true)]
    [InlineData(false, 10, "  ", false)]
    public void TheSearchFieldNeedsMoreThanOnePageAndStaysOnceShown(bool shownBefore, int? liveTotal, string search, bool visible) =>
        Assert.Equal(visible, P.SearchVisible(shownBefore, liveTotal, search));

    [Fact]
    public void TheSearchTextIsTrimmedBoundedAndRetriedOnTheQueryDefaults()
    {
        Assert.Equal("a b", P.NormalizeSearch("  a b  "));
        Assert.Equal("", P.NormalizeSearch(null));
        Assert.Equal(200, P.BoundSearch(new string('x', 300)).Length);
        Assert.Equal("short", P.BoundSearch("short"));
        Assert.Equal(TimeSpan.FromMilliseconds(250), P.SearchDebounce);
        Assert.Equal(2, P.SearchWithoutEngineRetries);
        Assert.Equal(TimeSpan.FromSeconds(1), P.SearchRetryDelay(0));
        Assert.Equal(TimeSpan.FromSeconds(2), P.SearchRetryDelay(1));
        Assert.Equal(50, P.PageSize);
    }

    [Fact]
    public void TheCountLineComesFromTheLiveFirstPageOfAReplicaThatRunsTheEngineOnly()
    {
        Assert.Equal(120, P.SummaryCount(new AdminPeerPages([Page(1, 50, "c2", 120)])));
        Assert.Null(P.SummaryCount(new AdminPeerPages([Page(1, 0, null, 0, engine: false)])));
        Assert.Null(P.SummaryCount(new AdminPeerPages([new AdminDirectConnectionPeerPage([Peer(1)], null, 1, true, Paged: false)])));
        Assert.Null(P.SummaryCount(AdminPeerPages.Empty));
    }

    [Fact]
    public async Task TheLoadedPagesAreReadAgainInOrderEachFromTheCursorBeforeItAndTheReadStopsAtTheEnd()
    {
        var asked = new List<string?>();
        Task<AdminDirectConnectionPeerPage> Read(string? cursor)
        {
            asked.Add(cursor);
            return Task.FromResult(cursor switch { null => Page(1, 50, "c2", 120), "c2" => Page(51, 50, "c3", 120), _ => Page(101, 20, null, 120) });
        }
        var three = await P.ReadLoadedAsync(3, Read);
        Assert.Equal([null, "c2", "c3"], asked);
        Assert.Equal(120, three.Rows.Count);
        asked.Clear();
        // Two pages loaded, three on the server: the poll reads two.
        Assert.Equal(100, (await P.ReadLoadedAsync(2, Read)).Rows.Count);
        Assert.Equal([null, "c2"], asked);
        // More pages asked than the list now has: it stops where it ends.
        asked.Clear();
        var shrunk = await P.ReadLoadedAsync(5, cursor => { asked.Add(cursor); return Task.FromResult(Page(1, 10, null, 10)); });
        Assert.Equal([null], asked);
        Assert.Equal(10, shrunk.Rows.Count);
        // No depth still reads the first page.
        asked.Clear();
        await P.ReadLoadedAsync(0, cursor => { asked.Add(cursor); return Task.FromResult(Page(1, 10, null, 10)); });
        Assert.Equal([null], asked);
    }

    // ── the wire ─────────────────────────────────────────

    private static async Task<(AdminDirectConnectionsApi Api, AdminMonitorKit Kit, AdminMonitorAuthority Authority)> ApiAsync(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var kit = AdminMonitorKit.Create();
        kit.Http.Respond = (request, _) => Task.FromResult(respond(request));
        var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        await Task.CompletedTask;
        return (new AdminDirectConnectionsApi(kit.Client), kit, authority);
    }

    private const string PeerBody = """
        {"host":{"id":"api","role":"api","name":"API"},"user_id":"7","username":"viewer","device_id":"tv","device_name":"TV","class":"direct","address_family":"ipv4",
         "peer_endpoint":"192.0.2.1:41641","local_port":8094,"connected_at":"2026-11-22T10:00:00Z"}
        """;

    [Fact]
    public async Task ThePeersQueryHasNothingForTheFirstPageAndEscapesTheSearchAndTheCursor()
    {
        var (api, kit, authority) = await ApiAsync(_ => AdminMonitorKit.Json("{\"items\":[],\"page\":{\"next_cursor\":null},\"total\":0,\"engine_running\":true}"));
        using (kit) using (authority)
        {
            using var lease = authority.Capture();
            await api.GetPeerPageAsync(lease);
            await api.GetPeerPageAsync(lease, "   ", "");
            await api.GetPeerPageAsync(lease, null, "c2");
            await api.GetPeerPageAsync(lease, "  Ann & Bo ", null);
            await api.GetPeerPageAsync(lease, "a b", "cur/sor+1=");
            Assert.Equal(
            [
                "GET /api/v2/admin/direct-connections/peers",
                "GET /api/v2/admin/direct-connections/peers",
                "GET /api/v2/admin/direct-connections/peers?limit=50&cursor=c2",
                "GET /api/v2/admin/direct-connections/peers?limit=50&q=Ann%20%26%20Bo",
                "GET /api/v2/admin/direct-connections/peers?limit=50&q=a%20b&cursor=cur%2Fsor%2B1%3D",
            ], kit.Http.Requests);
            Assert.All(kit.Http.Bodies, body => Assert.Equal("", body));
        }
    }

    [Fact]
    public async Task APagedAnswerCarriesItsCursorTotalAndWhetherTheReplicaRunsTheEngine()
    {
        var (api, kit, authority) = await ApiAsync(_ => AdminMonitorKit.Json("{\"items\":[" + PeerBody + "],\"page\":{\"next_cursor\":\"c2\"},\"total\":120,\"engine_running\":true}"));
        using (kit) using (authority)
        {
            using var lease = authority.Capture();
            var page = await api.GetPeerPageAsync(lease);
            Assert.True(page.Paged);
            Assert.Equal("c2", page.NextCursor);
            Assert.Equal(120, page.Total);
            Assert.True(page.EngineRunning);
            Assert.False(page.SaysNothing);
            Assert.Single(page.Items);
        }
    }

    [Theory]
    [InlineData("{\"items\":[],\"page\":{\"next_cursor\":null},\"total\":0,\"engine_running\":false}", true)]
    [InlineData("{\"items\":[],\"total\":0}", true)]
    [InlineData("{\"items\":[],\"page\":{},\"total\":0,\"engine_running\":true}", false)]
    public async Task AnEmptyPageFromAReplicaWithoutTheEngineSaysNothing(string body, bool saysNothing)
    {
        var (api, kit, authority) = await ApiAsync(_ => AdminMonitorKit.Json(body));
        using (kit) using (authority)
        {
            using var lease = authority.Capture();
            var page = await api.GetPeerPageAsync(lease);
            Assert.Equal(saysNothing, page.SaysNothing);
            Assert.Null(page.NextCursor);
        }
    }

    [Fact]
    public async Task AnOldServersItemsAloneAreTheWholeListWithNoCursorAndNoSayingNothing()
    {
        var (api, kit, authority) = await ApiAsync(_ => AdminMonitorKit.Json("{\"items\":[]}"));
        using (kit) using (authority)
        {
            using var lease = authority.Capture();
            var page = await api.GetPeerPageAsync(lease);
            Assert.False(page.Paged);
            Assert.False(page.SaysNothing);
            Assert.True(page.EngineRunning);
            Assert.Null(page.NextCursor);
        }
    }

    [Theory]
    [InlineData("{\"total\":1}")]
    [InlineData("{\"items\":[{\"device_id\":\"x\"}],\"total\":1}")]
    [InlineData("{\"items\":[],\"total\":-1,\"engine_running\":true}")]
    public async Task AnUnusablePeersAnswerIsAnInvalidResponse(string body)
    {
        var (api, kit, authority) = await ApiAsync(_ => AdminMonitorKit.Json(body));
        using (kit) using (authority)
        {
            using var lease = authority.Capture();
            await Assert.ThrowsAsync<InvalidDataException>(() => api.GetPeerPageAsync(lease));
        }
    }

    [Fact]
    public async Task APageOverTwoHundredRowsOrACursorOverItsBoundIsRefused()
    {
        var many = string.Join(",", Enumerable.Range(0, AdminDirectConnectionsApi.MaxPeersPage + 1).Select(number => PeerBody.Replace("\"tv\"", $"\"tv{number}\"")));
        var (api, kit, authority) = await ApiAsync(request => request.RequestUri!.Query.Contains("cursor=")
            ? AdminMonitorKit.Json("{\"items\":[],\"page\":{\"next_cursor\":\"" + new string('c', AdminDirectConnectionsApi.MaxCursorLength + 1) + "\"},\"total\":1,\"engine_running\":true}")
            : AdminMonitorKit.Json("{\"items\":[" + many + "],\"page\":{},\"total\":201,\"engine_running\":true}"));
        using (kit) using (authority)
        {
            using var lease = authority.Capture();
            await Assert.ThrowsAsync<InvalidDataException>(() => api.GetPeerPageAsync(lease));
            await Assert.ThrowsAsync<InvalidDataException>(() => api.GetPeerPageAsync(lease, null, "c2"));
        }
    }

    private const string StatusHead = """{"enabled":true,"hosts":[{"host":{"id":"api","name":"API","role":"api"},"checked_at":"2026-11-22T10:00:00Z","features":[{"feature":"direct","kind":"local","state":"on"}],"knobs":[]""";

    [Fact]
    public async Task TheEndpointCandidatesAreReadWhenSentAndAreAbsentWhenNot()
    {
        var (api, kit, authority) = await ApiAsync(request => AdminMonitorKit.Json(request.RequestUri!.Query.Contains("refresh")
            ? StatusHead + "}]}"
            : StatusHead + ",\"endpoint_candidates\":{\"items\":[{\"endpoint\":\"192.0.2.1:8094\",\"source\":\"stun\"},{\"endpoint\":\"10.0.0.1:8094\",\"source\":\"local\"}]}}]}"));
        using (kit) using (authority)
        {
            using var lease = authority.Capture();
            var candidates = (await api.GetStatusAsync(lease)).Hosts.Single().EndpointCandidates;
            Assert.Equal([new("192.0.2.1:8094", "stun"), new("10.0.0.1:8094", "local")], candidates!);
            Assert.Null((await api.RefreshAsync(lease)).Hosts.Single().EndpointCandidates);
        }
    }

    [Fact]
    public async Task ACandidateListOverItsBoundIsReportedAndABrokenCandidateIsRefused()
    {
        var many = string.Join(",", Enumerable.Range(0, AdminDirectConnectionsApi.MaxEndpointCandidates + 1).Select(number => $"{{\"endpoint\":\"192.0.2.{number}:1\",\"source\":\"local\"}}"));
        var (api, kit, authority) = await ApiAsync(request => AdminMonitorKit.Json(request.RequestUri!.Query.Contains("refresh")
            ? StatusHead + ",\"endpoint_candidates\":{\"items\":[{\"endpoint\":\"192.0.2.1:1\"}]}}]}"
            : StatusHead + ",\"endpoint_candidates\":{\"items\":[" + many + "]}}]}"));
        using (kit) using (authority)
        {
            using var lease = authority.Capture();
            var error = await Assert.ThrowsAsync<AdminNetworkAccessLimitException>(() => api.GetStatusAsync(lease));
            Assert.Equal(AdminDirectConnectionsApi.MaxEndpointCandidates, error.Limit);
            await Assert.ThrowsAsync<AdminDirectConnectionsOutcomeUnknownException>(() => api.RefreshAsync(lease));
        }
    }

    // ── the address list editor (official addressList.test.ts and AddressListField.test.tsx) ──

    [Theory]
    [InlineData("", new string[0])]
    [InlineData("a:1", new[] { "a:1" })]
    [InlineData("a:1,b:2", new[] { "a:1", "b:2" })]
    [InlineData("a:1,", new[] { "a:1", "" })]
    [InlineData(",a:1", new[] { "", "a:1" })]
    [InlineData(" a:1 , b:2", new[] { " a:1 ", " b:2" })]
    public void ASavedValueSplitsAtCommasAndAnEmptyValueIsNoRows(string value, string[] rows) => Assert.Equal(rows, AdminAddressList.Split(value));

    [Theory]
    [InlineData(new string[0], "")]
    [InlineData(new[] { "a:1" }, "a:1")]
    [InlineData(new[] { " a:1 ", "", "  ", "b:2" }, "a:1,b:2")]
    [InlineData(new[] { "a:1, b:2 ,c:3", "d:4" }, "a:1,b:2,c:3,d:4")]
    [InlineData(new[] { ",,", " , " }, "")]
    public void TheRowsJoinTrimmedWithEmptyEntriesDroppedAndAPastedListSplit(string[] rows, string joined) => Assert.Equal(joined, AdminAddressList.Join(rows));

    [Fact]
    public void ARowTypedInStagesTheJoinedValueAndANewValueFromTheFormReplacesTheRowsOnlyWhenItIsNotTheOneStaged()
    {
        var draft = new AdminAddressListDraft("a:1,b:2");
        Assert.Equal(["a:1", "b:2"], draft.Rows.Select(row => row.Text));
        var first = draft.Rows[0].Id;
        var edit = draft.Change(first, "a:10");
        Assert.True(edit.Changed);
        Assert.Equal("a:10,b:2", edit.Staged);
        Assert.Null(edit.FocusRow);
        // The form hands the staged value back: the rows (and the row being typed in) stay.
        Assert.False(draft.Reconcile("a:10,b:2"));
        Assert.Equal(first, draft.Rows[0].Id);
        // Another administrator's change rebuilds the rows.
        Assert.True(draft.Reconcile("c:3"));
        Assert.Equal(["c:3"], draft.Rows.Select(row => row.Text));
        Assert.NotEqual(first, draft.Rows[0].Id);
        // A Discard back to the saved text is a value that is not the staged one, so it rebuilds too.
        Assert.True(draft.Reconcile("a:1,b:2"));
        Assert.Equal(["a:1", "b:2"], draft.Rows.Select(row => row.Text));
    }

    [Fact]
    public void AnEditThatChangesNothingTheFormStagesIsNotReportedAsAChange()
    {
        var draft = new AdminAddressListDraft("a:1");
        var id = draft.Rows[0].Id;
        Assert.False(draft.Change(id, "a:1 ").Changed);
        Assert.False(draft.Add().Changed);
        Assert.Equal(["a:1 ", ""], draft.Rows.Select(row => row.Text)); // rows keep what was typed; only the staged value is trimmed
        Assert.Equal("a:1", draft.Staged);
    }

    [Fact]
    public void ACommaStartsANewRowAndFocusGoesToTheLastNewOne()
    {
        var draft = new AdminAddressListDraft("a:1,z:9");
        var id = draft.Rows[0].Id;
        var edit = draft.Change(id, "a:1, b:2,c:3");
        Assert.Equal(["a:1", "b:2", "c:3", "z:9"], draft.Rows.Select(row => row.Text));
        Assert.Equal(id, draft.Rows[0].Id);
        Assert.Equal(draft.Rows[2].Id, edit.FocusRow);
        Assert.Equal("a:1,b:2,c:3,z:9", edit.Staged);
        Assert.True(edit.Changed);
    }

    [Fact]
    public void AddAppendsAnEmptyRowThatTakesFocusAndStopsAtEightRows()
    {
        var draft = new AdminAddressListDraft("");
        Assert.Empty(draft.Rows);
        for (var count = 1; count <= AdminAddressListDraft.MaxRows; count++)
        {
            Assert.True(draft.CanAdd);
            var edit = draft.Add();
            Assert.Equal(count, draft.Rows.Count);
            Assert.Equal(draft.Rows[^1].Id, edit.FocusRow);
            Assert.False(edit.FocusAdd);
        }
        Assert.False(draft.CanAdd);
        Assert.Equal(8, AdminAddressListDraft.MaxRows);
    }

    [Fact]
    public void RemoveFocusesTheNextRowThenThePreviousOneThenAdd()
    {
        var draft = new AdminAddressListDraft("a:1,b:2,c:3");
        var ids = draft.Rows.Select(row => row.Id).ToArray();
        var edit = draft.Remove(1);
        Assert.Equal("a:1,c:3", edit.Staged);
        Assert.True(edit.Changed);
        Assert.Equal(ids[2], edit.FocusRow);
        edit = draft.Remove(1);
        Assert.Equal(ids[0], edit.FocusRow);
        Assert.Equal("a:1", edit.Staged);
        edit = draft.Remove(0);
        Assert.Null(edit.FocusRow);
        Assert.True(edit.FocusAdd);
        Assert.Equal("", edit.Staged);
        Assert.Empty(draft.Rows);
    }

    [Fact]
    public void EachRowKnowsTheEntryItStagesSoTheFaultTheServersRulesNameMarksItsRow()
    {
        var draft = new AdminAddressListDraft("a:1,,b:2");
        Assert.Equal([0, -1, 1], draft.EntryIndexes());
        var check = AdminDirectConnectionsRules.CheckStunServers(AdminAddressList.Join(draft.Rows.Select(row => row.Text)));
        Assert.True(check.IsValid);
        var bad = AdminDirectConnectionsRules.CheckStunServers("good.invalid:3478,nonsense,other.invalid:1");
        Assert.Equal(AdminStunProblem.HostPort, bad.Problem);
        Assert.Equal(1, bad.EntryIndex);
        Assert.Equal(-1, AdminDirectConnectionsRules.CheckStunServers("a:1,b:2,c:3,d:4,e:5,f:6,g:7,h:8,i:9").EntryIndex);
        Assert.Equal(-1, AdminDirectConnectionsRules.CheckStunServers("a:1").EntryIndex);
    }
}
