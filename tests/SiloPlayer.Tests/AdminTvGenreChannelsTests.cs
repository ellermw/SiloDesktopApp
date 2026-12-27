using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

/// <summary>"One channel per genre": the cases of the WebUI's <c>builderRest.test.tsx</c> against the desktop's state and requests.</summary>
public sealed class AdminTvGenreChannelsTests
{
    /// <summary>The genres, the virtual channels and the bulk creation as the server answers them.</summary>
    private sealed class Server : IDisposable
    {
        public readonly AdminMonitorKit Kit = AdminMonitorKit.Create();
        public readonly AdminMonitorAuthority Authority;
        public readonly MonitorAuthorityLease Lease;
        public readonly AdminTvGenreApi Api;
        public List<string> Genres = ["Charlie", "Comedy", "Drama", "Western"];
        public List<(string Name, string Number)> Channels = [("Charlie", "3")];
        public readonly List<JsonObject> Bulk = [];
        public Func<JsonObject, Task>? BeforeReply;
        public Func<JsonObject, HttpResponseMessage?> Intercept = _ => null;
        public Func<HttpRequestMessage, HttpResponseMessage?> Read = _ => null;
        public int ChannelPageSize = 200;

        public Server()
        {
            Authority = new(Kit.Client, Kit.Auth);
            Lease = Authority.Capture();
            Api = new(Kit.Client);
            Kit.Http.Respond = async (request, ct) =>
            {
                // An answer never comes in the moment it is asked for.
                await Task.Yield();
                var path = request.RequestUri!.AbsolutePath;
                if (request.Method == HttpMethod.Get)
                {
                    if (Read(request) is { } failed) return failed;
                    if (path == "/api/v2/catalog/filters") return Json(new() { ["genres"] = Strings(Genres) });
                    var query = request.RequestUri.Query;
                    var from = query.Contains("cursor=", StringComparison.Ordinal) ? int.Parse(query[(query.LastIndexOf('=') + 1)..]) : 0;
                    var more = from + ChannelPageSize < Channels.Count;
                    var items = new JsonArray();
                    foreach (var channel in Channels.Skip(from).Take(ChannelPageSize))
                        items.Add((JsonNode)new JsonObject { ["id"] = channel.Name, ["name"] = channel.Name, ["number"] = channel.Number });
                    var page = new JsonObject { ["has_more"] = more };
                    if (more) page["next_cursor"] = (from + ChannelPageSize).ToString();
                    return Json(new() { ["items"] = items, ["page"] = page });
                }
                var body = (JsonObject)JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
                lock (Bulk) Bulk.Add(body);
                if (BeforeReply != null) await BeforeReply(body);
                return Intercept(body) ?? Made(body);
            };
        }

        /// <summary>What a dry run or a write answers: numbers counted on from the first, three movies a title; "Western" plays nothing.</summary>
        public HttpResponseMessage Made(JsonObject body, bool store = true)
        {
            var dry = body["dry_run"]!.GetValue<bool>();
            var number = body["start_number"]?.GetValue<long>() ?? 4;
            var items = new JsonArray();
            foreach (var draft in body["items"]!.AsArray())
            {
                var name = draft!["name"]!.GetValue<string>();
                while (Channels.Any(channel => channel.Number == number.ToString())) number++;
                var item = new JsonObject { ["number"] = number.ToString(), ["number_in_use"] = false, ["number_used_by"] = new JsonArray(), ["warnings"] = dry ? new JsonArray() : Strings(["schedule_not_built"]) };
                if (dry && draft["schedule_rule"] != null)
                {
                    var none = name == "Western";
                    item["title_count"] = none ? 0 : 10;
                    item["movie_count"] = none ? 0 : 7;
                    item["series_count"] = none ? 0 : 3;
                }
                items.Add((JsonNode)item);
                if (!dry && store) Channels.Add((name, number.ToString()));
                number++;
            }
            return Json(new() { ["dry_run"] = dry, ["items"] = items });
        }

        public List<JsonObject> Writes { get { lock (Bulk) return [.. Bulk.Where(body => !body["dry_run"]!.GetValue<bool>())]; } }
        public static string[] Names(JsonObject body) => [.. body["items"]!.AsArray().Select(item => item!["name"]!.GetValue<string>())];
        public static HttpResponseMessage Json(JsonObject body) => AdminMonitorKit.Json(body.ToJsonString());
        public static HttpResponseMessage Problem(HttpStatusCode status, string detail) => AdminMonitorKit.Json(
            new JsonObject { ["type"] = "https://silo.test/docs/api/v2/problems/refused", ["title"] = "Refused", ["status"] = (int)status, ["detail"] = detail }.ToJsonString(), status);

        private static JsonArray Strings(IEnumerable<string> values)
        {
            var array = new JsonArray();
            foreach (var value in values) array.Add((JsonNode?)JsonValue.Create(value));
            return array;
        }

        public AdminTvGenreChannels State(Func<TimeSpan, CancellationToken, Task>? delay = null) => new(Api, Lease, delay ?? ((_, _) => Task.CompletedTask), () => 7);

        public void Dispose()
        {
            Lease.Dispose();
            Authority.Dispose();
            Kit.Dispose();
        }
    }

    private static async Task Loaded(AdminTvGenreChannels state)
    {
        await state.LoadAsync();
        await Numbered(state);
    }

    private static async Task Numbered(AdminTvGenreChannels state)
    {
        for (var i = 0; i < 10 && !state.NumbersSettled.IsCompleted; i++) await state.NumbersSettled;
    }

    private static AdminTvGenreRow Row(AdminTvGenreChannels state, string genre) => state.Rows.Single(row => row.Genre == genre);

    [Fact]
    public void AChannelPlaysItsGenreAsTheOfficialDraftSaysIt()
    {
        var shows = AdminTvGenreRules.Draft("Noir", "shuffle_shows", 7);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""
            {"name":"Noir","auto_number":true,"enabled":true,"schedule_rule":{
              "filter":{"media_scope":"video","match":"all","groups":[{"match":"all","rules":[{"field":"genre","op":"is","value":"Noir"}]}]},
              "ordering":"shuffle_shows","seed":7,"rotation":{"balance":"equal","episodes_per_turn":1,"start":"first"}}}
            """), shows), shows.ToJsonString());
        Assert.Equal("{}", AdminTvGenreRules.Draft("Noir", "shuffle", 7)["schedule_rule"]!["rotation"]!.ToJsonString());
        Assert.False(AdminTvGenreRules.Draft("Noir", "added", 7)["schedule_rule"]!.AsObject().ContainsKey("rotation"));
        Assert.Equal("""{"name":"Noir","auto_number":true}""", AdminTvGenreRules.NumberDraft("Noir").ToJsonString());
        for (var i = 0; i < 100; i++) Assert.InRange(AdminTvGenreRules.RandomSeed(), 0, (1L << 53) - 1);
    }

    [Fact]
    public void RowsFlagAGenreThatHasAChannelAndTickWhatWouldPlaySomething()
    {
        AdminTvGenreBulkItem Count(long titles, long movies = 0, long series = 0) => new() { TitleCount = titles, MovieCount = movies, SeriesCount = series };
        var counts = new[] { Count(2, 2), Count(0), Count(5, 1, 4) };
        var rows = AdminTvGenreRules.Rows(["A", "B", "C"], counts, []);
        Assert.Equal(["A", "C"], rows.Where(AdminTvGenreRules.TickedByDefault).Select(row => row.Genre));
        Assert.Equal(["2 movies", "No matching titles", "1 movie, 4 shows"], rows.Select(AdminTvGenreRules.Matches));

        // A genre that already has a channel of its name is flagged and starts unticked.
        var again = AdminTvGenreRules.Rows(["A", "B", "C"], counts, [new() { Id = "9", Name = " a ", Number = "12" }]);
        Assert.Equal("Existing channel: 12  a ", AdminTvGenreRules.Existing(again[0].Existing!));
        Assert.Equal(["C"], again.Where(AdminTvGenreRules.TickedByDefault).Select(row => row.Genre));
        Assert.Equal("Existing channel: Noir", AdminTvGenreRules.Existing(new() { Name = "Noir" }));

        // Without a count there is nothing to say and nothing is ticked.
        var uncounted = AdminTvGenreRules.Rows(["A"], null, []);
        Assert.Equal(AdminTvGenreText.None, AdminTvGenreRules.Matches(uncounted[0]));
        Assert.False(AdminTvGenreRules.TickedByDefault(uncounted[0]));
    }

    [Theory]
    [InlineData("1", 1L)]
    [InlineData(" 50 ", 50L)]
    [InlineData("1000000", 1000000L)]
    [InlineData("0", null)]
    [InlineData("1000001", null)]
    [InlineData("5.1", null)]
    [InlineData("-3", null)]
    [InlineData("", null)]
    public void AFirstNumberIsAWholeNumberInRange(string typed, long? expected) => Assert.Equal(expected, AdminTvGenreRules.NumberStartOf(typed));

    [Fact]
    public void CountsNumbersTicksThenOneCreation() => AdminTvPump.Run(async () =>
    {
        using var server = new Server { ChannelPageSize = 1 };
        server.Channels.Add(("Another", "900"));
        using var state = server.State();
        Assert.Equal(AdminTvGenreView.Counting, state.View);
        Assert.False(state.CanCreate);
        await Loaded(state);

        Assert.Equal(AdminTvGenreView.Table, state.View);
        Assert.True(state.Ready);
        Assert.Contains("GET /api/v2/catalog/filters?type=video&skip_technical=true", server.Kit.Http.Requests);
        Assert.Contains("GET /api/v2/admin/tv/channels?limit=200&kind=scheduled", server.Kit.Http.Requests);
        Assert.Contains("GET /api/v2/admin/tv/channels?limit=200&kind=scheduled&cursor=1", server.Kit.Http.Requests);
        // The count asks every genre with a rule, the numbers only the ticked ones without one.
        var counted = server.Bulk[0];
        Assert.True(counted["dry_run"]!.GetValue<bool>());
        Assert.Equal(["Charlie", "Comedy", "Drama", "Western"], Server.Names(counted));
        Assert.Equal("shuffle", counted["items"]![0]!["schedule_rule"]!["ordering"]!.GetValue<string>());
        Assert.Equal(["Comedy", "Drama"], Server.Names(server.Bulk[^1]));
        Assert.False(server.Bulk[^1]["items"]![0]!.AsObject().ContainsKey("schedule_rule"));
        Assert.Equal(["Comedy", "Drama"], state.Chosen.Select(row => row.Genre));
        Assert.Equal("4", state.NumberOf(Row(state, "Comedy")));
        Assert.Equal("5", state.NumberOf(Row(state, "Drama")));
        Assert.Null(state.NumberOf(Row(state, "Western")));
        Assert.Equal("4", state.Offered);
        Assert.NotNull(Row(state, "Charlie").Existing);

        // Unticking renumbers the rest, as the server counts on in the order sent.
        state.Toggle("Comedy", false);
        await Numbered(state);
        Assert.Equal("4", state.NumberOf(Row(state, "Drama")));
        state.Toggle("Comedy", true);
        state.SetStart("50");
        await Numbered(state);
        Assert.Equal("51", state.NumberOf(Row(state, "Drama")));

        Assert.True(await state.CreateAsync());
        var created = Assert.Single(server.Writes);
        Assert.Equal(50, created["start_number"]!.GetValue<long>());
        Assert.Equal(["Comedy", "Drama"], Server.Names(created));
        Assert.Equal("shuffle_shows", created["items"]![0]!["schedule_rule"]!["ordering"]!.GetValue<string>());
        Assert.Equal(7, created["items"]![0]!["schedule_rule"]!["seed"]!.GetValue<long>());
        Assert.Equal(2, state.CreatedCount);
        Assert.Equal(["schedule_not_built"], state.Outcome);
        // Nothing can be made twice while the dialog closes.
        Assert.False(state.CanCreate);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EachGenreChannelIsMadeOnceWhenTheSecondRequestFails(bool stored) => AdminTvPump.Run(async () =>
    {
        using var server = new Server { Genres = [.. Enumerable.Range(0, 60).Select(index => $"Genre {index:00}")], Channels = [] };
        var fail = true;
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.BeforeReply = body =>
        {
            if (body["dry_run"]!.GetValue<bool>() || server.Writes.Count != 2) return Task.CompletedTask;
            second.SetResult();
            return release.Task;
        };
        server.Intercept = body =>
        {
            if (body["dry_run"]!.GetValue<bool>() || Server.Names(body)[0] != "Genre 50" || !fail) return null;
            fail = false;
            // Refused: nothing of it was done. A server error: it may have been.
            if (!stored) return Server.Problem(HttpStatusCode.UnprocessableEntity, "The second request was refused.");
            server.Made(body);
            return Server.Problem(HttpStatusCode.InternalServerError, "The database went away.");
        };
        using var state = server.State();
        await Loaded(state);
        // The second request counts on from the first.
        Assert.Equal(54, server.Bulk[1]["start_number"]!.GetValue<long>());
        Assert.Equal("63", state.NumberOf(Row(state, "Genre 59")));
        state.ToggleAll(true);
        await Numbered(state);

        var creating = state.CreateAsync();
        await second.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(state.Creating);
        Assert.False(state.Ready);
        state.ToggleAll(true);
        state.Toggle("Genre 00", true);
        state.Toggle("Genre 59", false);
        state.SetOrdering("added");
        state.SetStart("100");
        Assert.Equal(AdminTvGenreRules.DefaultOrdering, state.Ordering);
        Assert.Null(state.TypedStart);
        Assert.Equal(server.Genres.Skip(50), state.Chosen.Select(row => row.Genre));
        release.SetResult();
        Assert.False(await creating);
        await Numbered(state);
        Assert.Equal(stored ? "The database went away." : "The second request was refused.", state.Error);
        Assert.Equal(AdminTvGenreView.Table, state.View);
        Assert.NotNull(Row(state, "Genre 00").Existing);
        Assert.Equal(54, server.Writes[1]["start_number"]!.GetValue<long>());
        // What was made is told to the page however the dialog is closed.
        Assert.Equal(["schedule_not_built"], state.Outcome);
        if (stored)
        {
            Assert.NotNull(Row(state, "Genre 59").Existing);
            Assert.Empty(state.Chosen);
            Assert.False(state.CanCreate);
        }
        else
        {
            Assert.Equal(10, state.Chosen.Count);
            Assert.True(await state.CreateAsync());
            Assert.Equal(10, state.CreatedCount);
            Assert.Equal(server.Genres.Skip(50), Server.Names(server.Writes[^1]));
        }
        Assert.Equal(server.Genres, server.Channels.Select(channel => channel.Name));
    });

    [Fact]
    public void AnUncertainFirstRequestIsToldAsPossiblyMadeAndARefusedOneIsNot() => AdminTvPump.Run(async () =>
    {
        using var server = new Server();
        var status = HttpStatusCode.UnprocessableEntity;
        server.Intercept = body => body["dry_run"]!.GetValue<bool>() ? null : Server.Problem(status, "No.");
        using var state = server.State();
        await Loaded(state);
        Assert.Null(state.Outcome);
        Assert.False(await state.CreateAsync());
        Assert.Null(state.Outcome);
        Assert.Equal(["Comedy", "Drama"], state.Chosen.Select(row => row.Genre));

        await Numbered(state);
        status = HttpStatusCode.BadGateway;
        Assert.False(await state.CreateAsync());
        Assert.Empty(state.Outcome!);
    });

    [Fact]
    public void ACommitAfterReconciliationIsNotAutomaticallyQueuedAgain() => AdminTvPump.Run(async () =>
    {
        using var server = new Server { Channels = [], Genres = ["Comedy", "Drama"] };
        server.Intercept = body => body["dry_run"]!.GetValue<bool>() ? null : Server.Problem(HttpStatusCode.GatewayTimeout, "Timed out.");
        using var state = server.State();
        await Loaded(state);
        Assert.False(await state.CreateAsync());
        Assert.Null(Row(state, "Comedy").Existing);
        Assert.True(state.Unconfirmed("Comedy"));
        Assert.Empty(state.Chosen);
        using var late = server.Made(Assert.Single(server.Writes));
        state.ToggleAll(true);
        await Numbered(state);
        Assert.False(await state.CreateAsync());
        Assert.Single(server.Writes);
        state.Toggle("Drama", true);
        await Numbered(state);
        Assert.Equal("Drama", Assert.Single(state.Chosen).Genre);
        Assert.True(state.CanCreate);
    });

    [Theory]
    [InlineData(440, 70)]
    [InlineData(0, 501)]
    public void TheWholeSelectionMustFitBeforeWriting(int existing, int count) => AdminTvPump.Run(async () =>
    {
        using var server = new Server
        {
            Genres = [.. Enumerable.Range(1, count).Select(i => $"Genre {i}")],
            Channels = [.. Enumerable.Range(1, existing).Select(i => ($"Other {i}", (1000 + i).ToString()))],
        };
        using var state = server.State();
        await Loaded(state);
        Assert.Equal(count, state.Chosen.Count);
        Assert.Equal(AdminTvGenreText.TooManyChannels, state.SelectionError);
        Assert.False(await state.CreateAsync());
        Assert.Empty(server.Writes);
        foreach (var genre in server.Genres.Skip(500 - existing)) state.Toggle(genre, false);
        await Numbered(state);
        Assert.Null(state.SelectionError);
        Assert.True(state.CanCreate);
    });

    [Theory]
    [InlineData("1000000", 0, false)]
    [InlineData("999951", 0, false)]
    [InlineData("999950", 2, false)]
    [InlineData("999950", 1, false)]
    [InlineData("999950", 0, true)]
    public void ASecondBatchNeedsARepresentableStart(string start, int occupied, bool fits) => AdminTvPump.Run(async () =>
    {
        using var server = new Server { Genres = [.. Enumerable.Range(1, 51).Select(i => $"Genre {i}")] };
        for (var i = 0; i < occupied; i++) server.Channels.Add(($"Other {i}", (999960 + i).ToString()));
        using var state = server.State();
        await Loaded(state);
        state.SetStart(start);
        await Numbered(state);
        Assert.False(state.BadStart);
        Assert.Equal(fits, state.CanCreate);
        Assert.Equal(fits, await state.CreateAsync());
        if (fits)
        {
            Assert.Equal(1_000_000L, server.Writes[1]["start_number"]!.GetValue<long>());
            Assert.Equal("1000000", server.Channels[^1].Number);
        }
        else
        {
            Assert.Equal(AdminTvGenreText.CannotContinue, state.SelectionError);
            Assert.Null(state.Offered);
            Assert.Empty(server.Writes);
        }
        Assert.DoesNotContain(server.Bulk, body => body["start_number"]?.GetValue<long>() > 1_000_000);
    });

    [Fact]
    public void WithoutRoomGenresAreTickedByHandAndARefusedCreationKeepsThem() => AdminTvPump.Run(async () =>
    {
        using var server = new Server();
        server.Intercept = body => body["items"]!.AsArray().Count > 1 && body["items"]![0]!["schedule_rule"] != null
            ? Server.Problem(HttpStatusCode.Conflict, "The server holds 500 channels.") : null;
        using var state = server.State();
        await Loaded(state);
        Assert.True(state.NoRoom);
        Assert.Equal(AdminTvGenreView.Table, state.View);
        Assert.Empty(state.Chosen);
        Assert.Equal(AdminTvGenreText.None, AdminTvGenreRules.Matches(state.Rows[0]));

        state.Toggle("Comedy", true);
        state.Toggle("Drama", true);
        await Numbered(state);
        Assert.False(await state.CreateAsync());
        Assert.Equal(AdminTvGenreText.T("channels.limitReached"), state.Error);
        Assert.Equal(["Comedy", "Drama"], state.Chosen.Select(row => row.Genre));
        state.Toggle("Comedy", false);
        await Numbered(state);
        Assert.True(await state.CreateAsync());
        Assert.Equal(["Drama"], Server.Names(server.Writes[^1]));
    });

    [Fact]
    public void AFailedReadSaysSoAndRetryRepeatsOnlyWhatFailed() => AdminTvPump.Run(async () =>
    {
        using var server = new Server();
        var broken = true;
        server.Read = request => broken && request.RequestUri!.AbsolutePath.EndsWith("/channels", StringComparison.Ordinal)
            ? Server.Problem(HttpStatusCode.ServiceUnavailable, "Scheduled channels unavailable") : null;
        using var state = server.State();
        await Loaded(state);
        // A dry run alone cannot say whether a genre has a channel already.
        Assert.Equal(AdminTvGenreView.Failed, state.View);
        Assert.Equal("Scheduled channels unavailable", state.FailureText);
        Assert.False(state.Ready);
        broken = false;
        await state.RetryAsync();
        await Numbered(state);
        Assert.Equal(AdminTvGenreView.Table, state.View);
        Assert.Single(server.Kit.Http.Requests, request => request.Contains("catalog/filters", StringComparison.Ordinal));
    });

    [Theory]
    [InlineData("{}", false)]
    [InlineData("""{"page":{"has_more":false}}""", false)]
    [InlineData("""{"items":[]}""", false)]
    [InlineData("""{"items":[null],"page":{"has_more":false}}""", false)]
    [InlineData("""{"items":[{"name":null}],"page":{"has_more":false}}""", false)]
    [InlineData("""{"items":[],"page":{"next_cursor":"2"}}""", true)]
    [InlineData("""{"items":[],"page":{"has_more":false,"next_cursor":"2"}}""", true)]
    [InlineData("""{"items":[],"page":{"has_more":true}}""", true)]
    public void AnIncompleteLineupCannotRuleOutDuplicates(string response, bool continuation) => AdminTvPump.Run(async () =>
    {
        using var server = new Server { ChannelPageSize = 1 };
        server.Channels.Add(("Drama", "10"));
        server.Read = request => request.RequestUri!.AbsolutePath.EndsWith("/channels", StringComparison.Ordinal)
            && (!continuation || request.RequestUri.Query.Contains("cursor=", StringComparison.Ordinal)) ? AdminMonitorKit.Json(response) : null;
        using var state = server.State();
        await Loaded(state);
        Assert.Equal(AdminTvGenreView.Failed, state.View);
        Assert.False(state.CanCreate);
        server.Read = _ => null;
        await state.RetryAsync();
        await Numbered(state);
        Assert.Equal("Comedy", Assert.Single(state.Chosen).Genre);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NullGenreOrCountCanBeRetried(bool genre) => AdminTvPump.Run(async () =>
    {
        using var server = new Server { Genres = ["Comedy"] };
        if (genre) server.Read = request => request.RequestUri!.AbsolutePath.EndsWith("/filters", StringComparison.Ordinal)
            ? AdminMonitorKit.Json("""{"genres":[null]}""") : null;
        else server.Intercept = _ => AdminMonitorKit.Json("""{"items":[null]}""");
        using var state = server.State();
        await Loaded(state);
        Assert.Equal(AdminTvGenreView.Failed, state.View);
        server.Read = _ => null;
        server.Intercept = _ => null;
        await state.RetryAsync();
        await Numbered(state);
        Assert.True(state.CanCreate);
    });

    [Fact]
    public void MalformedNumberPreviewSettlesWithoutPreventingCreation() => AdminTvPump.Run(async () =>
    {
        using var server = new Server();
        server.Intercept = body => body["items"]![0]!["schedule_rule"] == null
            ? AdminMonitorKit.Json("""{"items":[null,{"number":"2"}]}""") : null;
        using var state = server.State();
        await Loaded(state);
        Assert.Equal(AdminTvGenreView.Table, state.View);
        Assert.False(state.Numbering);
        Assert.Null(state.Offered);
        Assert.True(await state.CreateAsync());
    });

    [Fact]
    public void ALibraryWithoutGenresSaysSoAndAsksNothingElse() => AdminTvPump.Run(async () =>
    {
        using var server = new Server { Genres = [] };
        using var state = server.State();
        await Loaded(state);
        Assert.Equal(AdminTvGenreView.NoGenres, state.View);
        Assert.False(state.Ready);
        Assert.Empty(server.Bulk);
    });

    [Fact]
    public void CancellingAPendingRestKeepsNumbersAndCreationWaitsForTheNewPreview() => AdminTvPump.Run(async () =>
    {
        using var server = new Server();
        var resting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var state = server.State((_, ct) =>
        {
            if (!resting.TrySetResult()) return Task.CompletedTask;
            var delay = new TaskCompletionSource(); // The cancellation continuation can run inside Cancel().
            ct.Register(() => delay.TrySetCanceled(ct));
            return delay.Task;
        });
        await Loaded(state);
        server.BeforeReply = body =>
        {
            if (!body["dry_run"]!.GetValue<bool>()) return Task.CompletedTask;
            held.TrySetResult();
            return release.Task;
        };
        state.SetStart("5");
        await resting.Task.WaitAsync(TimeSpan.FromSeconds(5));
        state.SetStart("50");
        Assert.Equal("4", state.Offered);
        Assert.Equal("5", state.NumberOf(Row(state, "Drama")));
        Assert.False(state.CanCreate);
        await held.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("4", state.Offered);
        Assert.True(state.Numbering);
        Assert.False(await state.CreateAsync());
        Assert.Empty(server.Writes);
        release.SetResult();
        await Numbered(state);
        Assert.Equal("50", state.Offered);
        Assert.True(state.CanCreate);
    });

    [Fact]
    public void ATypedStartIsAskedForOnceItRestsAndATextThatIsNoNumberAsksNothing() => AdminTvPump.Run(async () =>
    {
        using var server = new Server();
        var rests = new List<(TimeSpan After, TaskCompletionSource Done)>();
        using var state = server.State((rest, ct) =>
        {
            var done = new TaskCompletionSource();
            ct.Register(() => done.TrySetCanceled(ct));
            rests.Add((rest, done));
            return done.Task;
        });
        await Loaded(state);
        // The first numbers are asked for at once, before the table is shown.
        Assert.Empty(rests);
        var asked = server.Bulk.Count;
        state.SetStart("5");
        state.SetStart("50");
        for (var i = 0; i < 20 && rests.Count < 2; i++) await Task.Delay(10);
        Assert.All(rests, one => Assert.Equal(TimeSpan.FromMilliseconds(200), one.After));
        // What is on screen stays until the new numbers are in.
        Assert.Equal("4", state.Offered);
        rests[^1].Done.SetResult();
        await Numbered(state);
        Assert.Equal(asked + 1, server.Bulk.Count);
        Assert.Equal("50", state.Offered);

        state.SetStart("0");
        Assert.True(state.BadStart);
        Assert.False(state.CanCreate);
        Assert.Equal(asked + 1, server.Bulk.Count);
        // Emptied and left, it is the server's again.
        state.SetStart("");
        Assert.False(state.BadStart);
        state.LeaveStart();
        Assert.Null(state.TypedStart);
    });

    [Fact]
    public void TheAppOffersItThroughItsRegistration()
    {
        static string Read(string path) => File.ReadAllText(Path.Combine(TestRepository.Root, path.Replace('/', Path.DirectorySeparatorChar)));
        Assert.Contains("services.AddAdminTvGenreChannels();", Read("src/SiloPlayer/App.xaml.cs"));
        var registration = Read("src/SiloPlayer/Views/Admin/Tv/AdminTvGenreRegistration.cs");
        Assert.Contains("TryAddSingleton<AdminTvGenreApi>()", registration);
        Assert.Contains("TryAddSingleton<IAdminTvGenreChannels>", registration);
        using var policy = JsonDocument.Parse(Read("docs/parity/admin-monitor-surfaces.json"));
        var approved = policy.RootElement.GetProperty("sourceFiles").EnumerateArray().Select(file => file.GetString()).ToHashSet();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(TestRepository.Root, "src"), "AdminTvGenre*.cs", SearchOption.AllDirectories))
            Assert.Contains(Path.GetRelativePath(TestRepository.Root, file).Replace('\\', '/'), approved);
    }
}
