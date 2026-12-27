using System.Net;
using System.Text;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Downloads;
using SiloPlayer.Core.Services;
using SiloPlayer.ViewModels;

namespace SiloPlayer.Tests;

public sealed class DownloadsPageTests
{
    private const string Capable = """{"ordered_status":true,"preparation_progress":true,"prepare_again":true}""";

    private static string Entry(string id, string content, string? episode, string status, int revision = 1, string extra = "")
        => $$"""{"id":"{{id}}","content_id":"{{content}}",{{(episode == null ? "" : $"\"episode_id\":\"{episode}\",")}}"device_id":"device","media_file_id":"4","status":"{{status}}","revision":{{revision}}{{extra}}}""";

    private static string Page(params string[] entries) => "{\"items\":[" + string.Join(",", entries) + "],\"page\":{\"has_more\":false}}";

    [Fact]
    public async Task TitlesComeFromOneBatchReadAndALaterReadChangesTheSameRows()
    {
        var server = new Server();
        server.List = Page(
            Entry("a", "series", "ep", "preparing", extra: ""","preparation":{"state":"running","progress":0.25,"remaining_seconds":90}"""),
            Entry("b", "movie", null, "ready"));
        var vm = server.ViewModel();

        await vm.RefreshAsync(page: true, CancellationToken.None);

        var batch = Assert.Single(server.Requests, r => r.Path == "/api/v2/catalog/items/batch");
        Assert.Equal(["series", "ep", "movie"], JsonDocument.Parse(batch.Body).RootElement.GetProperty("ids").EnumerateArray().Select(id => id.GetString()));
        var first = vm.Downloads[0];
        Assert.Equal(0.25, first.Preparation!.Progress);
        Assert.True(vm.HasPreparing);
        var titles = vm.TitlesFor(first);
        Assert.Equal(("Half Loop", "Severance", true), (titles.Card!.Title, titles.Series!.Title, titles.Read));
        var changed = new List<Download>();
        vm.EntryChanged += changed.Add;

        server.List = Page(Entry("a", "series", "ep", "ready"), Entry("b", "movie", null, "ready"));
        await vm.RefreshAsync(page: false, CancellationToken.None);

        Assert.Same(first, vm.Downloads[0]);
        Assert.Equal("ready", first.Status);
        Assert.Null(first.Preparation);
        Assert.Same(first, Assert.Single(changed));
        Assert.False(vm.HasPreparing);
        Assert.Single(server.Requests, r => r.Path == "/api/v2/catalog/items/batch");
        Assert.Single(server.Requests, r => r.Path == "/api/v2/capabilities/downloads");
    }

    [Fact]
    public async Task ANewEntryIsInsertedAndARemovedOneLeavesWithoutDisturbingTheRest()
    {
        var server = new Server { List = Page(Entry("b", "movie", null, "ready"), Entry("c", "movie", null, "ready")) };
        var vm = server.ViewModel();
        await vm.RefreshAsync(page: true, CancellationToken.None);
        var kept = vm.Downloads[1];

        server.List = Page(Entry("a", "movie", null, "ready"), Entry("c", "movie", null, "ready"));
        await vm.RefreshAsync(page: false, CancellationToken.None);

        Assert.Equal(["a", "c"], vm.Downloads.Select(entry => entry.Id));
        Assert.Same(kept, vm.Downloads[1]);
    }

    [Fact]
    public async Task AServerWithoutTheBatchReadIsAskedForEachTitle()
    {
        var server = new Server { List = Page(Entry("a", "movie", null, "ready")), ItemsBatch = false, Capability = "{}" };
        var vm = server.ViewModel();

        await vm.RefreshAsync(page: true, CancellationToken.None);

        Assert.DoesNotContain(server.Requests, r => r.Path == "/api/v2/catalog/items/batch");
        Assert.Contains(server.Requests, r => r.Path == "/api/v2/catalog/items/movie");
        Assert.Equal("Heat", vm.TitlesFor(vm.Downloads[0]).Card!.Title);

        // Without ordered_status nothing is reported.
        await vm.ReportStatusAsync(vm.Downloads[0], "completed", 1, server.Client.CaptureIdentityContext());
        Assert.DoesNotContain(server.Requests, r => r.Method == "PATCH");
        Assert.False(vm.CanPrepareAgain);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyUnansweredTitlesAreRetriedOnBackgroundRead(bool batch)
    {
        var server = new Server { List = Page(Entry("a", "movie", null, "ready")), ItemsBatch = batch, FailCatalog = true };
        var vm = server.ViewModel();
        await vm.RefreshAsync(true, default);
        var row = Assert.Single(vm.Downloads);
        Assert.False(vm.TitlesFor(row).Read);
        Assert.True(vm.NeedsTitleRetry);
        server.FailCatalog = false;
        await vm.RefreshAsync(false, default);
        Assert.Equal("Heat", vm.TitlesFor(row).Card!.Title);
        Assert.False(vm.NeedsTitleRetry);
        await vm.RefreshAsync(false, default);
        Assert.Equal(2, server.Requests.Count(r => r.Path.StartsWith("/api/v2/catalog/items/", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ViewerChangeDuringBatchDoesNotPublishOrAskForAnotherChunk()
    {
        var server = new Server { List = Page(Enumerable.Range(0, 101).Select(i => Entry($"a{i}", $"movie{i}", null, "ready")).ToArray()) };
        var vm = server.ViewModel();
        var held = server.Hold("POST", "/api/v2/catalog/items/batch");
        var read = vm.RefreshAsync(true, default);
        await held.WaitForRequestAsync();
        server.Client.SetProfile("another");
        held.Release.SetResult();
        await read;
        Assert.Empty(vm.Downloads);
        Assert.False(vm.HasLoaded);
        Assert.Null(vm.TitlesFor(new Download { ContentId = "movie" }).Card);
        Assert.Single(server.Requests, r => r.Path == "/api/v2/catalog/items/batch");
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.PartialContent)]
    public async Task RefusedOrPartialGetDoesNotReportAStart(HttpStatusCode status)
    {
        var server = new Server { List = Page(Entry("a", "movie", null, "ready")) };
        var vm = server.ViewModel();
        await vm.RefreshAsync(true, default);
        using var head = new HttpResponseMessage(HttpStatusCode.OK);
        DownloadFileTransfer.EnsureSuccessfulResponse(head);
        using var get = new HttpResponseMessage(status);
        await Assert.ThrowsAsync<HttpRequestException>(() => vm.ReportStartedAsync(vm.Downloads[0], 1, server.Client.CaptureIdentityContext(), get));
        Assert.DoesNotContain(server.Requests, r => r.Method == "PATCH");
    }

    [Fact]
    public async Task ASaveIsReportedWithItsRevisionAndTheEntryTakesTheAnswer()
    {
        var server = new Server { List = Page(Entry("a", "movie", null, "ready", revision: 3)) };
        var vm = server.ViewModel();
        await vm.RefreshAsync(page: true, CancellationToken.None);
        server.Patch = (HttpStatusCode.OK, Entry("a", "movie", null, "completed", revision: 3));

        await vm.ReportStatusAsync(vm.Downloads[0], "completed", 3, server.Client.CaptureIdentityContext());

        var patch = Assert.Single(server.Requests, r => r.Method == "PATCH");
        Assert.Equal("/api/v2/downloads/a", patch.Path);
        var body = JsonDocument.Parse(patch.Body).RootElement;
        Assert.Equal(["status", "updated_at", "revision"], body.EnumerateObject().Select(member => member.Name));
        Assert.Equal("completed", body.GetProperty("status").GetString());
        Assert.Equal(3, body.GetProperty("revision").GetInt32());
        Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}Z$", body.GetProperty("updated_at").GetString());
        Assert.Equal("completed", vm.Downloads[0].Status);
    }

    [Fact]
    public async Task ACompletionTheServerDidNotHearIsSentAgainAsItWas()
    {
        var server = new Server { List = Page(Entry("a", "movie", null, "ready")) };
        var vm = server.ViewModel();
        await vm.RefreshAsync(page: true, CancellationToken.None);
        server.Patch = (HttpStatusCode.ServiceUnavailable, "{}");
        await vm.ReportStatusAsync(vm.Downloads[0], "completed", 1, server.Client.CaptureIdentityContext());
        server.Patch = (HttpStatusCode.OK, Entry("a", "movie", null, "completed"));

        await vm.RefreshAsync(page: false, CancellationToken.None);
        await vm.RefreshAsync(page: false, CancellationToken.None);

        var sent = server.Requests.Where(r => r.Method == "PATCH").Select(r => r.Body).ToList();
        Assert.True(sent.Count >= 2);
        Assert.Single(sent.Distinct());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task OldSnapshotCannotUndoAcknowledgedWrite(bool prepare, bool missing)
    {
        var server = new Server { List = Page(Entry("a", "movie", null, prepare ? "completed" : "downloading")) };
        var vm = server.ViewModel();
        await vm.RefreshAsync(true, default);
        var row = Assert.Single(vm.Downloads);
        if (missing) server.List = Page();
        var held = server.Hold("GET", "/api/v2/downloads");
        var read = vm.RefreshAsync(false, default);
        await held.WaitForRequestAsync();
        var status = prepare ? "preparing" : "completed";
        var answer = Entry("a", "movie", null, status);
        server.List = Page(answer);
        server.Prepare = answer;
        server.Patch = (HttpStatusCode.OK, answer);
        if (prepare) await vm.PrepareAgainAsync("a", default);
        else await vm.ReportStatusAsync(row, status, 1, server.Client.CaptureIdentityContext());
        Assert.Equal(status, row.Status);
        var changes = new List<string>();
        vm.EntryChanged += entry => changes.Add(entry.Status);
        held.Release.SetResult();
        await read;
        Assert.Same(row, Assert.Single(vm.Downloads));
        Assert.Equal(status, row.Status);
        Assert.Empty(changes);
    }

    [Theory]
    [InlineData(false, false, 1)]
    [InlineData(false, true, 1)]
    [InlineData(true, false, 1)]
    [InlineData(true, true, 1)]
    [InlineData(false, false, 2)]
    [InlineData(true, false, 2)]
    public async Task LaterRegistryStateWinsInEitherReplyOrder(bool prepare, bool writeRepliesFirst, int revision)
    {
        var server = new Server { List = Page(Entry("a", "movie", null, prepare ? "completed" : "downloading")) };
        var vm = server.ViewModel();
        await vm.RefreshAsync(true, default);
        var row = Assert.Single(vm.Downloads);
        server.Prepare = Entry("a", "movie", null, "preparing");
        server.Patch = (HttpStatusCode.OK, Entry("a", "movie", null, "completed"));
        var post = prepare ? server.Hold("POST", "/api/v2/downloads/a/prepare") : server.Hold("PATCH", "/api/v2/downloads/a");
        Task write = prepare ? vm.PrepareAgainAsync("a", default)
            : vm.ReportStatusAsync(row, "completed", 1, server.Client.CaptureIdentityContext());
        await post.WaitForRequestAsync();
        var latest = prepare ? "ready" : "revoked";
        server.List = Page(Entry("a", "movie", null, latest, revision));
        var get = server.Hold("GET", "/api/v2/downloads");
        var read = vm.RefreshAsync(false, default);
        await get.WaitForRequestAsync();
        if (writeRepliesFirst) { post.Release.SetResult(); await write; get.Release.SetResult(); }
        else { get.Release.SetResult(); await read; post.Release.SetResult(); }
        await Task.WhenAll(write, read);
        Assert.Equal((latest, revision), (row.Status, row.Revision));
        if (revision == 1) Assert.Equal(3, server.Requests.Count(r => r.Path == "/api/v2/downloads"));
    }

    [Fact]
    public async Task ConflictDuringReadQueuesAnotherRead()
    {
        var server = new Server { List = Page(Entry("a", "movie", null, "ready")) };
        var vm = server.ViewModel();
        await vm.RefreshAsync(true, default);
        var held = server.Hold("GET", "/api/v2/downloads");
        var read = vm.RefreshAsync(false, default);
        await held.WaitForRequestAsync();
        server.Patch = (HttpStatusCode.Conflict, "{}");
        server.List = Page(Entry("a", "movie", null, "ready", 2));
        await vm.ReportStatusAsync(vm.Downloads[0], "completed", 1, server.Client.CaptureIdentityContext());
        held.Release.SetResult();
        await read;
        Assert.Equal(2, vm.Downloads[0].Revision);
        Assert.Single(server.Requests, r => r.Method == "PATCH");
    }

    [Fact]
    public async Task DeletingAnotherRowDoesNotCancelTheFirstRequest()
    {
        var server = new Server { List = Page(Entry("a", "movie", null, "ready"), Entry("b", "movie", null, "ready")) };
        var vm = server.ViewModel();
        await vm.RefreshAsync(true, default);
        var held = server.Hold("DELETE", "/api/v2/downloads/a");
        var first = vm.DeleteDownloadAsync("a", default);
        await held.WaitForRequestAsync();
        await vm.DeleteDownloadAsync("b", default);
        Assert.Equal("a", Assert.Single(vm.Downloads).Id);
        held.Release.SetResult();
        await first;
        Assert.Empty(vm.Downloads);
        Assert.Null(vm.ErrorMessage);
    }

    [Theory]
    [InlineData("transport", true)]
    [InlineData("access", true)]
    [InlineData("profile", false)]
    [InlineData("device", false)]
    [InlineData("server", false)]
    [InlineData("login", false)]
    public async Task FailedCompletionSurvivesOnlySameOwnerRemounts(string change, bool retry)
    {
        var server = new Server { List = Page(Entry("a", "movie", null, "ready")) };
        var vm = server.ViewModel();
        await vm.RefreshAsync(true, default);
        server.Patch = (HttpStatusCode.ServiceUnavailable, "{}");
        var client = server.Client;
        await vm.ReportStatusAsync(vm.Downloads[0], "completed", 1, client.CaptureIdentityContext());
        switch (change)
        {
            case "transport": client.TryInvalidateAccessContext(client.CaptureContext(), out _, transportCatchUp: true); break;
            case "access": client.InvalidateAccessContext(); break;
            case "profile": client.SetProfile("other"); break;
            case "device": client.SetDeviceMetadata("other", "Desktop", "Windows"); break;
            case "server": client.SetBaseUrl("https://other.test"); break;
            case "login": client.BeginAuthenticationSession(null); break;
        }
        server.Patch = (HttpStatusCode.OK, Entry("a", "movie", null, "completed"));
        var replacement = server.ViewModel();
        await replacement.RefreshAsync(true, default);
        await replacement.RefreshAsync(false, default);
        var patches = server.Requests.Where(r => r.Method == "PATCH").ToList();
        Assert.Equal(retry ? 2 : 1, patches.Count);
        Assert.Single(patches.Select(r => r.Body).Distinct());
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, true)]
    [InlineData(HttpStatusCode.RequestTimeout, true)]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    [InlineData(HttpStatusCode.Forbidden, false)]
    [InlineData(HttpStatusCode.NotFound, false)]
    [InlineData(HttpStatusCode.Conflict, false)]
    public async Task RemountRetriesOnlyRecoverableClientErrors(HttpStatusCode failure, bool retry)
    {
        var server = new Server { List = Page(Entry("a", "movie", null, "ready")), Patch = (failure, "{}") };
        var vm = server.ViewModel();
        await vm.RefreshAsync(true, default);
        await vm.ReportStatusAsync(vm.Downloads[0], "completed", 1, server.Client.CaptureIdentityContext());
        server.Patch = (HttpStatusCode.OK, Entry("a", "movie", null, "completed"));
        await server.ViewModel().RefreshAsync(true, default);
        Assert.Equal(retry ? 2 : 1, server.Requests.Count(r => r.Method == "PATCH"));
    }

    [Fact]
    public async Task RemountCanDrainACommitEvenWhileTheStartReportIsHeld()
    {
        var server = new Server { List = Page(Entry("a", "movie", null, "ready")) };
        var vm = server.ViewModel();
        await vm.RefreshAsync(true, default);
        var held = server.Hold("PATCH", "/api/v2/downloads/a");
        server.Patch = (HttpStatusCode.OK, Entry("a", "movie", null, "downloading"));
        var viewer = server.Client.CaptureIdentityContext();
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
        var started = vm.ReportStartedAsync(vm.Downloads[0], 1, viewer, response);
        await held.WaitForRequestAsync();
        var authority = vm.SaveAuthority;
        var path = Path.GetTempFileName();
        try
        {
            await DownloadFileTransfer.SaveAsync(response, path, beforeCommit: () =>
            {
                server.Client.TryInvalidateAccessContext(server.Client.CaptureContext(), out _, transportCatchUp: true);
                if (vm.SaveAuthority != authority) throw new OperationCanceledException();
            });
            Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(path));
            var completed = vm.ReportStatusAsync(vm.Downloads[0], "completed", 1, viewer, after: started);
            Assert.False(completed.IsCompleted);
            server.Patch = (HttpStatusCode.OK, Entry("a", "movie", null, "completed"));
            await server.ViewModel().RefreshAsync(true, default);
            Assert.Contains(server.Requests, r => r.Method == "PATCH" && r.Body.Contains("completed"));
            held.Release.SetResult();
            await completed;
            Assert.Equal(2, server.Requests.Count(r => r.Method == "PATCH"));
            server.Client.InvalidateAccessContext();
            Assert.NotEqual(authority, vm.SaveAuthority);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task OldReplyAndLateOldCommitCannotDisplaceNewerPendingRevision()
    {
        var server = new Server { List = Page(Entry("a", "movie", null, "ready")) };
        var vm = server.ViewModel();
        await vm.RefreshAsync(true, default);
        var viewer = server.Client.CaptureIdentityContext();
        var held = server.Hold("PATCH", "/api/v2/downloads/a");
        server.Patch = (HttpStatusCode.OK, Entry("a", "movie", null, "completed"));
        var first = vm.ReportStatusAsync(vm.Downloads[0], "completed", 1, viewer);
        await held.WaitForRequestAsync();
        server.List = Page(Entry("a", "movie", null, "ready", 2));
        await vm.RefreshAsync(false, default);
        server.Patch = (HttpStatusCode.ServiceUnavailable, "{}");
        await vm.ReportStatusAsync(vm.Downloads[0], "completed", 2, viewer);
        held.Release.SetResult();
        await first;
        await vm.ReportStatusAsync(vm.Downloads[0], "completed", 1, viewer);
        server.Patch = (HttpStatusCode.OK, Entry("a", "movie", null, "completed", 2));
        await server.ViewModel().RefreshAsync(true, default);
        var patches = server.Requests.Where(r => r.Method == "PATCH").ToList();
        Assert.Equal(3, patches.Count);
        Assert.Equal(patches[1].Body, patches[2].Body);
        Assert.Equal(2, JsonDocument.Parse(patches[2].Body).RootElement.GetProperty("revision").GetInt32());
    }

    [Fact]
    public async Task AReplacedEntryAnswersConflictAndTheRegistryIsReadAgain()
    {
        var server = new Server { List = Page(Entry("a", "movie", null, "ready")) };
        var vm = server.ViewModel();
        await vm.RefreshAsync(page: true, CancellationToken.None);
        server.Patch = (HttpStatusCode.Conflict, "{}");
        server.List = Page(Entry("a", "movie", null, "preparing", revision: 2));

        await vm.ReportStatusAsync(vm.Downloads[0], "completed", 1, server.Client.CaptureIdentityContext());

        Assert.Equal(2, vm.Downloads[0].Revision);
        Assert.Single(server.Requests, r => r.Method == "PATCH");
    }

    [Fact]
    public async Task PreparingAgainPostsToTheEntryAndUpdatesItsRow()
    {
        var server = new Server { List = Page(Entry("a", "movie", null, "completed")) };
        var vm = server.ViewModel();
        await vm.RefreshAsync(page: true, CancellationToken.None);
        Assert.True(vm.CanPrepareAgain);
        server.Prepare = Entry("a", "movie", null, "preparing");

        await vm.PrepareAgainAsync("a", CancellationToken.None);

        Assert.Contains(server.Requests, r => r is { Method: "POST", Path: "/api/v2/downloads/a/prepare" });
        Assert.Equal("preparing", vm.Downloads[0].Status);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.RequestTimeout)]
    [InlineData(HttpStatusCode.OK)]
    public async Task PreparationUncertaintyIsReconciledAndReadyIsNotRevoked(HttpStatusCode status)
    {
        var server = new Server { List = Page(Entry("a", "movie", null, "completed")), PrepareStatus = status };
        var vm = server.ViewModel();
        await vm.RefreshAsync(true, default);
        server.Prepare = Entry("a", "movie", null, "ready");
        server.List = Page(Entry("a", "movie", null, "preparing"));
        var result = await vm.ResolveConflictAsync("a", default);
        Assert.DoesNotContain("revoked", result.Message);
        Assert.Equal(status != HttpStatusCode.OK, result.Error);
        Assert.Equal(status == HttpStatusCode.OK ? "ready" : "preparing", vm.Downloads[0].Status);
        Assert.NotEmpty(result.Message);
    }

    [Fact]
    public async Task NullWireFieldsYieldAnUnknownUnsavableRow()
    {
        var server = new Server { List = Page("""{"id":"a","content_id":null,"status":null}""") };
        var vm = server.ViewModel();
        await vm.RefreshAsync(true, default);
        var entry = Assert.Single(vm.Downloads);
        var titles = vm.TitlesFor(entry);
        var row = DownloadPresentation.Row(entry, titles.Card, titles.Series, titles.Read, false, value => value);
        Assert.Equal(("Title unavailable", "Unknown", false), (row.Title, row.Status, row.CanSave));
    }

    [Fact]
    public async Task BytesOnlyRefreshChangesProgressWithoutReplacingRow()
    {
        var server = new Server { List = Page(Entry("a", "movie", null, "downloading", extra: ",\"file_size\":1000,\"bytes_sent\":500")) };
        var vm = server.ViewModel();
        await vm.RefreshAsync(true, default);
        var row = Assert.Single(vm.Downloads);
        double? Progress() => DownloadPresentation.Row(row, null, null, true, false, value => value).Progress;
        Assert.Equal(0.5, Progress());
        var changes = new List<Download>();
        vm.EntryChanged += changes.Add;
        server.List = Page(Entry("a", "movie", null, "downloading", extra: ",\"file_size\":1000,\"bytes_sent\":750"));
        await vm.RefreshAsync(false, default);
        Assert.Same(row, Assert.Single(changes));
        Assert.Equal(0.75, Progress());
        row.Status = "completed";
        Assert.Null(Progress());
        row.Status = "downloading";
        row.FileSize = 0;
        Assert.Null(Progress());
    }

    [Fact]
    public void EpisodeFallbackOmitsUnclassifiedStillsAndValidatesGregorianDates()
    {
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("th-TH");
            var entry = new Download { EpisodeId = "ep" };
            var card = new DownloadCard { PosterUrl = "/still", PosterThumbhash = "blur", EpisodeLabels = "air_date",
                AirDate = "2024-02-29", SeasonNumber = 1, EpisodeNumber = 2 };
            DownloadRowText Row() => DownloadPresentation.Row(entry, card, null, true, false, value => value);
            Assert.Null(Row().PosterUrl);
            Assert.Null(Row().PosterThumbhash);
            Assert.Equal("2024-02-29", Row().Subtitle);
            card.AirDate = "2026-02-30";
            Assert.Equal("S1 E2", Row().Subtitle);
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = previous; }
    }

    [Theory]
    [InlineData("queued", 3, null, null, "Waiting to be prepared · number 3 in the queue")]
    [InlineData("running", null, 0.429, 90, "Preparing the file · 42% · about 2 min left")]
    [InlineData("running", null, null, 30, "Preparing the file · less than a minute left")]
    [InlineData("running", null, 0.5, 3900, "Preparing the file · 50% · about 1 h 5 min left")]
    [InlineData("retrying", null, null, null, "An attempt failed. The server will try again.")]
    [InlineData("paused", null, null, null, "Paused by an administrator")]
    public void PreparationReads(string state, int? position, double? progress, int? seconds, string expected)
        => Assert.Equal(expected, DownloadPresentation.Preparation(new() { State = state, QueuePosition = position, Progress = progress, RemainingSeconds = seconds }));

    [Fact]
    public void ARowNamesItsEpisodeAndNeverShowsAnId()
    {
        var entry = new Download { Id = "a", ContentId = "series-9", EpisodeId = "episode-9", Status = "completed", EffectiveQuality = "10mbps", DeliveryFormat = "transcode" };
        var card = new DownloadCard { Title = "Half Loop", SeasonNumber = 1, EpisodeNumber = 2, PosterUrl = "/still", SeriesPosterUrl = "/series" };

        var row = DownloadPresentation.Row(entry, card, new DownloadCard { Title = "Severance" }, true, false, value => value);
        var unknown = DownloadPresentation.Row(entry, null, null, true, false, value => value);
        var reading = DownloadPresentation.Row(entry, null, null, false, false, value => value);

        Assert.Equal(("Severance", "S1 E2 · Half Loop", "Downloaded", "10 Mbps · Transcode", "/series", true),
            (row.Title, row.Subtitle, row.Status, row.Meta, row.PosterUrl, row.CanSave));
        Assert.Equal("Title unavailable", unknown.Title);
        Assert.Equal("", reading.Title);
    }

    [Theory]
    [InlineData("preparing", "Preparing", false)]
    [InlineData("ready", "Ready", true)]
    [InlineData("downloading", "Not finished", true)]
    [InlineData("completed", "Downloaded", true)]
    [InlineData("failed", "Failed", false)]
    [InlineData("revoked", "Revoked", false)]
    public void StatusesTheServerSendsReadAndOnlyServableOnesSave(string status, string label, bool saveable)
    {
        Assert.Equal(label, DownloadPresentation.Status(status, saving: false));
        Assert.Equal(saveable, DownloadPresentation.CanSave(status));
        Assert.Equal("Downloading", DownloadPresentation.Status(status, saving: true));
    }

    [Fact]
    public void AnOriginalIsNamedOnce() => Assert.Equal("Original", DownloadPresentation.Quality("original", "original"));

    private sealed class Gate
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task WaitForRequestAsync() => Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private sealed class Server : HttpMessageHandler
    {
        public readonly List<(string Method, string Path, string Body)> Requests = [];
        public string List = "";
        public string Capability = Capable;
        public bool ItemsBatch = true;
        public bool FailCatalog;
        public HttpStatusCode PrepareStatus = HttpStatusCode.OK;
        public (HttpStatusCode Status, string Body) Patch = (HttpStatusCode.NotFound, "{}");
        public string Prepare = "{}";
        public readonly SiloApiClient Client;
        private readonly DownloadsApi _api;
        private readonly Dictionary<(string Method, string Path), Gate> _holds = [];

        public Server()
        {
            Client = new SiloApiClient(new HttpClient(this));
            Client.SetBaseUrl("https://downloads.test");
            _api = new DownloadsApi(Client);
        }

        public DownloadsViewModel ViewModel() => new(_api);
        public Gate Hold(string method, string path) => _holds[(method, path)] = new Gate();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (Requests) Requests.Add((request.Method.Method, path, body));
            var (status, text) = (request.Method.Method, path) switch
            {
                (_, "/api/v2/capabilities/downloads") => (HttpStatusCode.OK, Capability),
                (_, "/api/v2/catalog/search/capabilities") => (HttpStatusCode.OK, ItemsBatch ? """{"items_batch":true}""" : "{}"),
                (_, "/api/v2/catalog/items/batch" or "/api/v2/catalog/items/movie") when FailCatalog => (HttpStatusCode.ServiceUnavailable, "{}"),
                (_, "/api/v2/catalog/items/batch") => (HttpStatusCode.OK,
                    """{"items":[{"content_id":"series","title":"Severance"},{"content_id":"ep","title":"Half Loop"},{"content_id":"movie","title":"Heat"}],"missing_ids":[]}"""),
                (_, "/api/v2/catalog/items/movie") => (HttpStatusCode.OK, """{"content_id":"movie","title":"Heat"}"""),
                ("GET", "/api/v2/downloads") => (HttpStatusCode.OK, List),
                ("PATCH", _) => Patch,
                ("DELETE", _) => (HttpStatusCode.NoContent, ""),
                ("POST", _) when PrepareStatus == HttpStatusCode.RequestTimeout => throw new TaskCanceledException("Timeout"),
                ("POST", _) => (PrepareStatus, Prepare),
                _ => (HttpStatusCode.NotFound, "{}")
            };
            // Snapshot before waiting so a held response can arrive after a newer server state.
            if (_holds.Remove((request.Method.Method, path), out var gate))
            {
                gate.Started.SetResult();
                await gate.Release.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            }
            return new HttpResponseMessage(status) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
        }
    }
}
