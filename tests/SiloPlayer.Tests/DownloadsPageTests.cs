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

    private sealed class Server : HttpMessageHandler
    {
        public readonly List<(string Method, string Path, string Body)> Requests = [];
        public string List = "";
        public string Capability = Capable;
        public bool ItemsBatch = true;
        public (HttpStatusCode Status, string Body) Patch = (HttpStatusCode.NotFound, "{}");
        public string Prepare = "{}";
        public SiloApiClient Client = null!;

        public DownloadsViewModel ViewModel()
        {
            Client = new SiloApiClient(new HttpClient(this));
            Client.SetBaseUrl("https://downloads.test");
            return new DownloadsViewModel(new DownloadsApi(Client));
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (Requests) Requests.Add((request.Method.Method, path, body));
            var (status, text) = (request.Method.Method, path) switch
            {
                (_, "/api/v2/capabilities/downloads") => (HttpStatusCode.OK, Capability),
                (_, "/api/v2/catalog/search/capabilities") => (HttpStatusCode.OK, ItemsBatch ? """{"items_batch":true}""" : "{}"),
                (_, "/api/v2/catalog/items/batch") => (HttpStatusCode.OK,
                    """{"items":[{"content_id":"series","title":"Severance"},{"content_id":"ep","title":"Half Loop"},{"content_id":"movie","title":"Heat"}],"missing_ids":[]}"""),
                (_, "/api/v2/catalog/items/movie") => (HttpStatusCode.OK, """{"content_id":"movie","title":"Heat"}"""),
                ("GET", "/api/v2/downloads") => (HttpStatusCode.OK, List),
                ("PATCH", _) => Patch,
                ("POST", _) => (HttpStatusCode.OK, Prepare),
                _ => (HttpStatusCode.NotFound, "{}")
            };
            return new HttpResponseMessage(status) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
        }
    }
}
