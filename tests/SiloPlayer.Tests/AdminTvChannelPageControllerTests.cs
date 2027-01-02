using System.Net.Sockets;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services.Admin;
using Server = SiloPlayer.Tests.AdminTvChannelServer;

namespace SiloPlayer.Tests;

/// <summary>
/// The page of a virtual channel (WebUI <c>AdminTvChannelEditor.test.tsx</c>, <c>AdminTvChannelGuideMin.test.tsx</c>, <c>OnScreenLogoPanel.test.tsx</c>).
/// </summary>
public sealed class AdminTvChannelPageControllerTests
{
    private const string StoredRule = """{"sources":{"library_collection_ids":["lc_1"]},"filter":{},"ordering":"shuffle","seed":41,"anchor_at":"2026-01-01T00:00:00.000Z"}""";
    private const string OtherRule = """{"sources":{"library_collection_ids":["lc_1"]},"filter":{},"ordering":"added"}""";

    private static void Run(Server server, Func<AdminTvChannelBench, Task> test, bool withSchedule = false) => AdminTvChannelBench.Run(server, test, withSchedule);
    private static Server Existing(string json = "{}") => new(Server.Record(json));
    private static string[] Bodies(Server server, string op) => [.. server.Of(op).Select(call => call.Body!.ToJsonString())];
    private static string[] Said(AdminTvChannelBench bench) => [.. bench.Toasts.Select(toast => toast.Message)];
    private const string OnAir = """{"program":{"id":"slot-42","title":"Night Harbor","subtitle":"Pilot","start_at":"2026-01-01T00:00:00Z","end_at":"2026-01-01T02:00:00Z"},"viewer_count":2}""";

    private static async Task<AdminTvScheduleController> OpenWithScheduleAsync(AdminTvChannelBench bench, AdminTvScheduleServer schedule)
    {
        bench.Kit.Http.Respond = (request, ct) => request.RequestUri!.AbsolutePath is
            "/api/v2/libraries" or "/api/v2/admin/collections" or "/api/v2/admin/tv/schedule-rule-preview"
            ? schedule.RespondAsync(request, ct) : bench.Server.RespondAsync(request, ct);
        var api = new AdminTvScheduleApi(bench.Kit.Client, bench.Time);
        bench.Page.CreateSchedule = start =>
        {
            var section = new AdminTvScheduleController(api, start.Owner, start.ChannelId, start.StoredRule, start.Airing, null, AdminTvScheduleBench.Times, bench.Time);
            section.Start();
            return section;
        };
        await bench.OpenAsync();
        return Assert.IsType<AdminTvScheduleController>(bench.Page.Schedule);
    }

    [Theory]
    [InlineData("""["1","99"]""", false, """["1"]""")]
    [InlineData("""["99"]""", false, null)]
    [InlineData("""["99"]""", true, """["99"]""")]
    public void OnlyAScheduleWriteWaitsForTheSelectedLibraries(string ids, bool failed, string? expected)
    {
        var server = Existing("""{"enabled":false}""");
        server.Channel!["schedule_rule"] = JsonNode.Parse($$"""{"filter":{"library_ids":{{ids}}},"ordering":"shuffle","seed":41}""");
        Run(server, async bench =>
        {
            var libraries = new AdminTvScheduleServer();
            var held = new TaskCompletionSource();
            libraries.Held[AdminTvScheduleServer.Libraries] = held.Task;
            if (failed) libraries.Answers[AdminTvScheduleServer.Libraries] = _ => AdminTvServer.Problem(500, "internal", "Offline.");
            var section = await OpenWithScheduleAsync(bench, libraries);
            var page = bench.Page;
            page.SetName("Renamed");
            await page.SaveAsync();
            Assert.Equal([Server.Patch], server.Writes);
            section.Choose(AdminTvOrderChoice.Added);
            var save = page.SaveAsync();
            Assert.False(save.IsCompleted);
            Assert.True(page.IsBusy);
            Assert.Null(section.WriteBody());
            await page.SaveAsync();
            Assert.Empty(server.Of(Server.Rule));
            held.SetResult();
            await save;
            Assert.False(page.IsBusy);
            Assert.Equal(failed, section.LibrariesFailed);
            if (expected == null)
            {
                Assert.Empty(server.Of(Server.Rule));
                Assert.True(page.IsDirty);
                Assert.Equal(AdminTvChannelFocus.Libraries, bench.Focused.Last());
            }
            else Assert.Equal(expected, Assert.Single(server.Of(Server.Rule)).Body!["filter"]!["library_ids"]!.ToJsonString());
        });
    }

    [Fact]
    public void ImageRemovalRechecksLibrariesIntroducedByAnotherAdministrator()
    {
        var server = Existing("""{"enabled":false,"logo_url":"/logo","schedule_rule":{"filter":{"library_ids":["1"]},"ordering":"shuffle"}}""");
        Run(server, async bench =>
        {
            var libraries = new AdminTvScheduleServer();
            libraries.LibraryList.RemoveAt(1);
            var section = await OpenWithScheduleAsync(bench, libraries);
            await AdminTvChannelBench.UntilAsync(() => !section.LibrariesLoading, "the first library list");
            bench.Page.SetLogo(AdminTvLogoDraft.Remove);
            var held = new TaskCompletionSource();
            server.Held[Server.Read] = held.Task;
            var saving = bench.Page.SaveAsync();
            await AdminTvChannelBench.UntilAsync(() => server.Of(Server.Read).Count() == 2, "the image removal readback");
            libraries.LibraryList.Add(JsonNode.Parse("""{"id":"2","name":"Shows","type":"series"}"""));
            Server.Merge(server.Channel!, new()
            {
                ["schedule_rule"] = JsonNode.Parse("""{"filter":{"library_ids":["1","2"]},"ordering":"shuffle"}"""), ["etag"] = "\"theirs\"",
            });
            held.SetResult();
            await saving;
            await AdminTvChannelBench.UntilAsync(() => !section.LibrariesLoading, "the adopted rule's library list");
            Assert.Equal(2, libraries.CountOf(AdminTvScheduleServer.Libraries));
            Assert.Empty(section.GoneLibraries);
            section.Choose(AdminTvOrderChoice.Added);
            await bench.Page.SaveAsync();
            Assert.Equal("""["1","2"]""", Assert.Single(server.Of(Server.Rule)).Body!["filter"]!["library_ids"]!.ToJsonString());
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AChangedScheduleWritesOnlyAfterAnExplicitOnAirChoice(bool replace)
    {
        var server = Existing($$"""{"schedule_rule":{{StoredRule}}}""");
        server.Answers[Server.OnAir] = () => AdminTvServer.Json(JsonNode.Parse(OnAir)!.AsObject());
        server.RuleWarnings = replace ? ["on_air_kept"] : [];
        Run(server, async bench =>
        {
            await bench.OpenAsync();
            var page = bench.Page;
            bench.Schedule!.Choose(OtherRule);
            await page.SaveAsync();
            Assert.Empty(server.Writes);
            Assert.Equal(("slot-42", "Night Harbor", "Pilot", (int?)2),
                (page.OnAir?.Program?.Id, page.OnAir?.Program?.Title, page.OnAir?.Program?.Subtitle, page.OnAir?.ViewerCount));
            Assert.False(page.CanSave);
            page.CloseOnAir();
            Assert.True(page.IsDirty);
            Assert.Empty(server.Writes);
            await page.SaveAsync();
            await page.ConfirmOnAirAsync(replace);
            var put = Assert.Single(server.Of(Server.Rule));
            Assert.Equal("\"c1\"", put.IfMatch);
            Assert.Equal(replace, put.Body!.ContainsKey("replace_program_id"));
            if (replace)
            {
                Assert.Equal("slot-42", put.Body["replace_program_id"]!.GetValue<string>());
                Assert.Equal(["The program that’s on now wasn’t replaced. It plays to its end."], page.Warnings);
            }
            Assert.Equal("added", put.Body["ordering"]!.GetValue<string>());
            Assert.Null(page.OnAir);
        }, withSchedule: true);
    }

    [Theory]
    [InlineData(200, false)]
    [InlineData(200, true)]
    [InlineData(404, false)]
    [InlineData(405, false)]
    [InlineData(501, false)]
    [InlineData(503, false)]
    public void AnUnavailableOnAirProgramKeepsTheNormalRuleWrite(int status, bool programWithoutCount)
    {
        var server = Existing($$"""{"schedule_rule":{{StoredRule}}}""");
        if (status == 200)
        {
            var body = JsonNode.Parse(OnAir)!.AsObject();
            body.Remove(programWithoutCount ? "viewer_count" : "program");
            server.Answers[Server.OnAir] = () => AdminTvServer.Json(body);
        }
        else server.Refuse(Server.OnAir, status, "unavailable", "No program was read.");
        Run(server, async bench =>
        {
            await bench.OpenAsync();
            bench.Schedule!.Choose(OtherRule);
            await bench.Page.SaveAsync();
            Assert.Null(bench.Page.OnAir);
            Assert.Single(server.Of(Server.OnAir));
            Assert.False(Assert.Single(server.Of(Server.Rule)).Body!.ContainsKey("replace_program_id"));
        }, withSchedule: true);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void ChannelsThatWontStayOnSaveWithoutAnOnAirLookup(bool enabled, bool staysOn)
    {
        var server = Existing($$"""{"enabled":{{(enabled ? "true" : "false")}},"schedule_rule":{{StoredRule}}}""");
        Run(server, async bench =>
        {
            await bench.OpenAsync();
            bench.Schedule!.Choose(OtherRule);
            bench.Page.SetEnabled(staysOn);
            await bench.Page.SaveAsync();
            Assert.Empty(server.Of(Server.OnAir));
            Assert.False(Assert.Single(server.Of(Server.Rule)).Body!.ContainsKey("replace_program_id"));
        }, withSchedule: true);
    }

    [Fact]
    public void GoneLibrariesBlockOnlyTheChangedRuleAndAreRecheckedWhenTheQuestionIsAnswered()
    {
        var server = Existing($$"""{"schedule_rule":{{StoredRule}}}""");
        server.Answers[Server.OnAir] = () => AdminTvServer.Json(JsonNode.Parse(OnAir)!.AsObject());
        Run(server, async bench =>
        {
            await bench.OpenAsync();
            var page = bench.Page;
            var schedule = bench.Schedule!;
            schedule.AllLibrariesGone = true;
            page.SetName("Harbor Nights");
            await page.SaveAsync();
            Assert.Equal([Server.Patch], server.Writes);
            schedule.Choose(OtherRule);
            await page.SaveAsync();
            Assert.Equal(AdminTvChannelFocus.Libraries, bench.Focused.Last());
            Assert.Empty(server.Of(Server.OnAir));
            schedule.AllLibrariesGone = false;
            await page.SaveAsync();
            Assert.NotNull(page.OnAir);
            schedule.AllLibrariesGone = true;
            await page.ConfirmOnAirAsync(replace: true);
            Assert.Equal(AdminTvChannelFocus.Libraries, bench.Focused.Last());
            Assert.Null(page.OnAir);
            Assert.Equal([Server.Patch], server.Writes);
        }, withSchedule: true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DiscardingOrLeavingDuringTheLookupCannotWriteTheSchedule(bool discard)
    {
        var server = Existing($$"""{"schedule_rule":{{StoredRule}}}""");
        var held = new TaskCompletionSource();
        server.Held[Server.OnAir] = held.Task;
        server.Answers[Server.OnAir] = () => AdminTvServer.Json(JsonNode.Parse(OnAir)!.AsObject());
        Run(server, async bench =>
        {
            await bench.OpenAsync();
            bench.Schedule!.Choose(OtherRule);
            var save = bench.Page.SaveAsync();
            await AdminTvChannelBench.UntilAsync(() => server.Of(Server.OnAir).Any(), "the on-air lookup");
            await bench.Page.SaveAsync();
            if (discard)
            {
                Assert.True(bench.Page.CanDiscard);
                bench.Page.Discard();
                Assert.False(bench.Page.IsDirty || bench.Page.IsBusy);
            }
            else bench.Page.Suspend();
            held.SetResult();
            await save;
            Assert.Single(server.Of(Server.OnAir));
            Assert.Empty(server.Writes);
            Assert.Null(bench.Page.OnAir);
        }, withSchedule: true);
    }

    // --- Opening ----------------------------------------------------------------------

    [Fact]
    public void AChannelIsReadFirstAndOneThatIsGoneOrCannotBeReadIsSaid()
    {
        var server = Existing();
        server.Answers[Server.Read] = () => AdminTvServer.Problem(404, "not_found", "No such channel.");
        Run(server, async bench =>
        {
            bench.Page.Open("7");
            Assert.Equal(AdminTvChannelPageState.Loading, bench.Page.State);
            await AdminTvChannelBench.UntilAsync(() => bench.Page.State == AdminTvChannelPageState.NotFound, "not found");
            server.Refuse(Server.Read, 500, "internal_error", "The read broke.");
            bench.Page.Open("7");
            await AdminTvChannelBench.UntilAsync(() => bench.Page.State == AdminTvChannelPageState.Failed, "the failure");
            Assert.Equal("The read broke.", bench.Page.LoadError);
            server.Answers.Clear();
            await bench.Page.RetryLoadAsync();
            Assert.Equal((AdminTvChannelPageState.Ready, "Movie Night", "12", false, false), (bench.Page.State, bench.Page.ShownName, bench.Page.ShownNumber, bench.Page.IsNew, bench.Page.IsLive));
            Assert.False(bench.Page.ShowsSaveBar);
            bench.Page.Suspend();
            Assert.Null(bench.Page.Channel);
        });
    }

    [Fact]
    public void ANewChannelStartsAtTheNextFreeNumberAndSaysWhatIsMissingBeforeItCreates()
    {
        var server = new Server { Others = { ("1", "One", "4"), ("2", "Two", "10") } };
        Run(server, async bench =>
        {
            await bench.OpenAsync();
            var page = bench.Page;
            Assert.Equal(("New channel", "11", "Nothing is saved until you click Create channel."), (page.ShownName, page.ShownNumber, page.Subtitle));
            Assert.Equal((true, false, "Not created yet", "Enter a channel name; you can choose what plays later.", "Create channel", "Cancel"),
                (page.ShowsSaveBar, page.IsDirty, page.SaveMessage, page.SaveHint, page.SaveLabel, page.DiscardLabel));
            await page.SaveAsync();
            Assert.Equal("Enter a channel name.", page.NameError);
            Assert.Equal([AdminTvChannelFocus.Name], bench.Focused);
            Assert.Empty(server.Writes);
            page.SetName("Sci-Fi");
            Assert.Null(page.NameError);
            Assert.Equal(("Unsaved: channel details", "No content selected yet. You can create the channel and configure it later.", true), (page.SaveMessage, page.SaveHint, page.IsDirty));
        });
    }

    [Fact]
    public void ANumberTypedBeforeTheFreeOneIsKnownIsKept()
    {
        var server = new Server();
        var held = new TaskCompletionSource();
        server.Held[Server.Numbers] = held.Task;
        Run(server, async bench =>
        {
            bench.Page.Open(null);
            bench.Page.SetNumber("");
            bench.Page.SetName("A");
            bench.Page.SetNumber("77");
            held.SetResult();
            await bench.NumbersAsync();
            Assert.Equal("77", bench.Page.Details.Number);
            // Emptied again, it stays empty: the page has offered its number, and only a press takes it.
            bench.Page.SetNumber("");
            await bench.NumbersAsync();
            Assert.Equal(("", "1"), (bench.Page.Details.Number, bench.Page.FreeNumber));
        });
    }

    // --- Creating -----------------------------------------------------------------------

    [Fact]
    public void CreatesAChannelWithOneSaveThenMovesToItsAddress()
    {
        var server = new Server { Collections = { Server.Collection() } };
        Run(server, async bench =>
        {
            await bench.OpenAsync();
            var page = bench.Page;
            Assert.Equal((null, null, false), (bench.Schedule!.Start.ChannelId, bench.Schedule.Start.StoredRule, bench.Schedule.Start.Airing));
            page.SetName("Sci-Fi Horizon");
            page.SetMembership("3", true);
            bench.Schedule!.Choose(OtherRule);
            Assert.Equal(("Unsaved: schedule, channel details, channel collections", "Ready to create this channel."), (page.SaveMessage, page.SaveHint));
            var save = page.SaveAsync();
            // While it is on its way the inputs are off, and leaving waits.
            Assert.Equal((true, false, false, true, "Saving..."), (page.IsBusy, page.CanEdit, page.CanSave, bench.Schedule.Busy, page.SaveLabel));
            page.SetName("Too late");
            await page.SaveAsync();
            await save;
            // One request: the channel, its rule and its collections, stored together or not at all.
            Assert.Equal([Server.Create], server.Writes);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse($$"""
                {"name":"Sci-Fi Horizon","number":"1","enabled":true,"guide_min_duration_seconds":300,"schedule_rule":{{OtherRule}},"collection_ids":["3"]}
                """), server.Of(Server.Create).Single().Body), Bodies(server, Server.Create)[0]);
            Assert.Equal(["9"], bench.Moves);
            Assert.Equal((false, false, false, 1), (page.IsNew, page.ShowsSaveBar, bench.Schedule.Busy, bench.Schedule.Adopted));
            Assert.Equal(["Created Sci-Fi Horizon"], Said(bench));
            Assert.Equal(["Schedule hasn’t updated yet. It rebuilds in the background while Live and this channel are enabled."], page.Warnings);
            Assert.Equal([AdminTvChannelFocus.Title], bench.Focused);
        }, withSchedule: true);
    }

    [Fact]
    public void WithoutAScheduleSectionAChannelIsCreatedWithoutARuleAndAnExistingRuleIsLeftAlone()
    {
        Run(new Server(), async bench =>
        {
            await bench.OpenAsync();
            bench.Page.SetName("Sci-Fi");
            await bench.Page.SaveAsync();
            Assert.Equal(["""{"name":"Sci-Fi","number":"1","enabled":true,"guide_min_duration_seconds":300}"""], Bodies(bench.Server, Server.Create));
        });
        Run(Existing($$"""{"schedule_rule":{{StoredRule}}}"""), async bench =>
        {
            await bench.OpenAsync();
            bench.Page.SetName("Renamed");
            await bench.Page.SaveAsync();
            Assert.Equal([Server.Patch], bench.Server.Writes);
            Assert.NotNull(bench.Page.Channel!.ScheduleRule);
        });
    }

    [Fact]
    public void ACreationWhoseLogoIsRefusedAlreadyHasItsAddressAndKeepsThePendingImages()
    {
        var server = new Server();
        server.Refuse(Server.Logo, 422, "validation_failed", "Invalid image.", "body.image", "The file is not a supported image.");
        Run(server, async bench =>
        {
            await bench.OpenAsync();
            var page = bench.Page;
            page.SetName("Sci-Fi");
            page.SetLogo(AdminTvLogoDraft.Upload(AdminTvChannelBench.Image()));
            page.SetScreenImage(AdminTvLogoDraft.Upload(AdminTvChannelBench.Image("mark.png")));
            await page.SaveAsync();
            Assert.Equal((false, "Unsaved: logo, On-screen logo", "Try again"), (page.IsNew, page.SaveMessage, page.SaveLabel));
            // Both uploads name a refused file "image": while the logo is staged it is the logo's, and it is said at the field alone.
            Assert.Equal(("The file is not a supported image.", null, null, true), (page.LogoProblem, page.ScreenImageProblem, page.WriteError, page.AppearanceRefused));
            Assert.Equal(["9"], bench.Moves);
            Assert.True(page.IsDirty);
            server.Answers.Clear();
            await page.SaveAsync();
            Assert.Equal([Server.Create, Server.Logo, Server.Logo, Server.ScreenLogo], server.Writes);
            Assert.Equal(["9"], bench.Moves);
        });
    }

    [Theory]
    [InlineData(409, "conflict", null, "Virtual channel limit reached (500). Delete a virtual channel to add another.")]
    [InlineData(500, "internal_error", null, "It broke.")]
    [InlineData(422, "validation_failed", "body.schedule_rule.filter", "It broke.")]
    public void ARefusedCreationSaysWhy(int status, string type, string? field, string text)
    {
        var server = new Server();
        server.Refuse(Server.Create, status, type, "It broke.", field, "Not that rule.");
        Run(server, async bench =>
        {
            await bench.OpenAsync();
            bench.Page.SetName("Sci-Fi");
            await bench.Page.SaveAsync();
            Assert.Equal(text, bench.Page.WriteError!.Text);
            // Without the schedule section there is no field to say a rule's refusal at.
            Assert.Equal(field == null ? "" : "filter Not that rule.", string.Join(',', bench.Page.WriteError.Others.Select(other => other.Member + " " + other.Detail)));
            Assert.Equal((true, "Create channel"), (bench.Page.IsNew, bench.Page.SaveLabel));
        });
    }

    [Theory]
    [InlineData(HttpRequestError.Unknown, null)]
    [InlineData(HttpRequestError.ConnectionError, SocketError.ConnectionReset)]
    [InlineData(HttpRequestError.ConnectionError, SocketError.TimedOut)]
    [InlineData(HttpRequestError.ResponseEnded, null)]
    [InlineData(null, null)]
    public void ALostCreationAcknowledgementCannotBeRetriedBlindly(HttpRequestError? error, SocketError? socketError)
    {
        var server = new Server();
        server.Answers[Server.Create] = () =>
        {
            server.Channel = Server.Record("""{"id":"9","name":"New channel"}""");
            if (error == HttpRequestError.Unknown) throw new HttpRequestException("Connection closed.");
            if (error is { } failure)
            {
                Exception? cause = socketError is { } code ? new SocketException((int)code) : null;
                if (socketError == SocketError.TimedOut) cause = new IOException("Read timed out.", cause);
                throw new HttpRequestException(failure, "Connection lost.", cause);
            }
            return AdminMonitorKit.Json("""{"id":"9","name":"New channel"}""", System.Net.HttpStatusCode.Created);
        };
        server.Answers["GET channels"] = () => AdminMonitorKit.Json("""{"items":[{"id":"9","name":"New channel"}],"counts":{"matching":1}}""");
        Run(server, async bench =>
        {
            await bench.OpenAsync();
            var page = bench.Page;
            page.SetName("New channel");
            await page.SaveAsync();
            Assert.Equal((true, false, true, "New channel"), (page.CreationUncertain, page.CanSave, page.IsDirty, page.Details.Name));
            Assert.Contains("Check All channels", page.SaveHint);
            await page.SaveAsync();
            await page.CheckCreationAsync();
            Assert.Contains("New channel (9)", page.CreationCheck);
            Assert.False(page.CanSave);
            await page.SaveAsync();
            Assert.Equal("New channel", page.Details.Name);
            Assert.Equal([Server.Create], server.Writes);
            Assert.NotNull(server.Channel);
            page.Open("9");
            await AdminTvChannelBench.UntilAsync(() => page.IsSettled, "the created channel");
            Assert.Equal((false, false, "9"), (page.CreationUncertain, page.IsNew, page.Channel!.Id));
        });
    }

    [Fact]
    public void NeitherAFailedNorAnEmptySearchAllowsAnotherPostWhileTheOriginalCanStillCommit()
    {
        var server = new Server();
        server.Refuse(Server.Create, 504, "timeout", "Timed out.");
        server.Refuse("GET channels", 503, "unavailable", "Offline.");
        Run(server, async bench =>
        {
            await bench.OpenAsync();
            var page = bench.Page;
            page.SetName("New station");
            await page.SaveAsync();
            await page.CheckCreationAsync();
            Assert.NotEmpty(page.CreationCheck!);
            Assert.False(page.CanSave);
            server.Answers.Clear();
            server.Answers["GET channels"] = () => AdminMonitorKit.Json("""{"items":[],"counts":{"matching":0}}""");
            await page.CheckCreationAsync();
            Assert.Contains("may still finish", page.CreationCheck);
            Assert.False(page.CanSave);
            await page.SaveAsync();
            Assert.Equal([Server.Create], server.Writes);
            server.Channel = Server.Record("""{"id":"9","name":"New station"}""");
            server.Answers["GET channels"] = () => AdminMonitorKit.Json("""{"items":[{"id":"9","name":"New station"}],"counts":{"matching":1}}""");
            await page.CheckCreationAsync();
            Assert.Contains("New station (9)", page.CreationCheck);
            Assert.True(page.CreationUncertain);
            await page.SaveAsync();
            Assert.Equal([Server.Create], server.Writes);
            page.Open("9");
            await AdminTvChannelBench.UntilAsync(() => page.IsSettled, "the delayed creation");
            Assert.Equal("New station", page.Channel!.Name);
        });
    }

    [Theory]
    [InlineData(HttpRequestError.NameResolutionError, null)]
    [InlineData(HttpRequestError.SecureConnectionError, null)]
    [InlineData(HttpRequestError.ConnectionError, SocketError.ConnectionRefused)]
    [InlineData(HttpRequestError.ConnectionError, SocketError.NetworkUnreachable)]
    [InlineData(HttpRequestError.ConnectionError, SocketError.HostUnreachable)]
    [InlineData(HttpRequestError.ConnectionError, SocketError.NetworkDown)]
    [InlineData(HttpRequestError.ConnectionError, SocketError.HostDown)]
    [InlineData(HttpRequestError.ConnectionError, SocketError.AddressNotAvailable)]
    [InlineData(HttpRequestError.ConnectionError, SocketError.TimedOut)]
    public void AFailureToConnectKeepsTheDraftForAnExplicitRetry(HttpRequestError error, SocketError? socketError)
    {
        var server = new Server();
        Run(server, async bench =>
        {
            await bench.OpenAsync();
            var page = bench.Page;
            page.SetName("New station");
            page.SetLogo(AdminTvLogoDraft.Upload(AdminTvChannelBench.Image()));
            bench.Schedule!.Choose(OtherRule);
            var attempts = 0;
            bench.Kit.Http.Respond = (request, ct) =>
            {
                if (request.Method == HttpMethod.Post && ++attempts == 1)
                    throw new HttpRequestException(error, "Offline.", error switch
                    {
                        HttpRequestError.ConnectionError => new SocketException((int)socketError!.Value),
                        HttpRequestError.SecureConnectionError => new System.Security.Authentication.AuthenticationException(),
                        _ => null,
                    });
                return server.RespondAsync(request, ct);
            };
            await page.SaveAsync();
            Assert.Empty(server.Writes);
            Assert.Equal((true, false, true, true), (page.CanSave, page.CreationUncertain, page.Logo.IsStaged, bench.Schedule.Dirty));
            await page.SaveAsync();
            Assert.Equal([Server.Create, Server.Logo], server.Writes);
            Assert.Equal("New station", page.Channel!.Name);
            Assert.Equal(OtherRule, page.Channel.ScheduleRule!.ToJsonString());
            Assert.False(page.IsDirty);
        }, withSchedule: true);
    }

    [Fact]
    public void AHandlerConnectTimeoutKeepsTheDraftForAnExplicitRetry()
    {
        var server = new Server();
        Run(server, async bench =>
        {
            await bench.OpenAsync();
            var page = bench.Page;
            page.SetName("New station");
            var sockets = SiloHttpClientFactory.CreateHandler();
            sockets.UseProxy = false;
            sockets.ConnectTimeout = TimeSpan.FromMilliseconds(100);
            sockets.ConnectCallback = async (_, token) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                throw new InvalidOperationException();
            };
            using var transport = new HttpMessageInvoker(new SiloHttpClientFactory.ConnectTimeoutHandler(sockets));
            var attempts = 0;
            bench.Kit.Http.Respond = (request, ct) => request.Method == HttpMethod.Post && ++attempts == 1
                ? transport.SendAsync(request, ct) : server.RespondAsync(request, ct);
            await page.SaveAsync();
            Assert.Empty(server.Writes);
            Assert.Equal((true, false, "New station"), (page.CanSave, page.CreationUncertain, page.Details.Name));
            await page.SaveAsync();
            Assert.Equal([Server.Create], server.Writes);
            Assert.Equal("New station", page.Channel!.Name);
        });
    }

    [Fact]
    public void ACreationDeadlineAfterSendingStillBlocksAnotherPost()
    {
        var server = new Server();
        server.Answers[Server.Create] = () =>
        {
            // The 60-second AdminLibraryWithinDeadlineAsync result, without waiting out the deadline.
            var token = new CancellationToken(canceled: true);
            throw new TaskCanceledException("Deadline exceeded.", new TimeoutException("Timed out.", new OperationCanceledException(token)), token);
        };
        Run(server, async bench =>
        {
            await bench.OpenAsync();
            var page = bench.Page;
            page.SetName("New station");
            await page.SaveAsync();
            Assert.True(page.CreationUncertain);
            Assert.False(page.CanSave);
            await page.SaveAsync();
            Assert.Equal([Server.Create], server.Writes);
        });
    }

    [Fact]
    public void ADefinitiveCreationRefusalCanStillBeCorrectedAndRetried()
    {
        var server = new Server();
        server.Refuse(Server.Create, 422, "validation_failed", "Invalid name.", "body.name");
        Run(server, async bench =>
        {
            await bench.OpenAsync();
            var page = bench.Page;
            page.SetName("Old station");
            await page.SaveAsync();
            server.Answers.Clear();
            page.SetName("New station");
            Assert.True(page.CanSave);
            await page.SaveAsync();
            Assert.Equal([Server.Create, Server.Create], server.Writes);
            Assert.Equal("New station", page.Channel!.Name);
        });
    }

    [Theory]
    [InlineData("""{"counts":{"matching":1}}""")]
    [InlineData("""{"counts":{"matching":0}}""")]
    [InlineData("""{"items":[],"counts":{}}""")]
    [InlineData("""{"items":[],"counts":{"matching":0},"page":{"has_more":true}}""")]
    [InlineData("""{"items":[],"counts":{"matching":0},"page":{"has_more":true,"next_cursor":" "}}""")]
    [InlineData("""{"items":[],"counts":{"matching":0},"page":{"has_more":false,"next_cursor":"next"}}""")]
    [InlineData("""{"items":[],"counts":{"matching":1}}""")]
    [InlineData("""{"items":[{"id":"9","name":"New"}],"counts":{"matching":0}}""")]
    public void AnIncompleteCreationSearchIsNotReportedAsEvidence(string answer)
    {
        var server = new Server();
        server.Refuse(Server.Create, 504, "timeout", "Timed out.");
        server.Answers["GET channels"] = () => AdminMonitorKit.Json(answer);
        Run(server, async bench =>
        {
            await bench.OpenAsync();
            bench.Page.SetName("New");
            await bench.Page.SaveAsync();
            await bench.Page.CheckCreationAsync();
            Assert.Contains("incomplete results", bench.Page.CreationCheck);
            Assert.True(bench.Page.CreationUncertain);
            Assert.False(bench.Page.CanSave);
            await bench.Page.SaveAsync();
            Assert.Equal([Server.Create], server.Writes);
        });
    }

    [Fact]
    public void AnUnroutableCreationNeverMovesThePageOrUploadsAnImage()
    {
        foreach (var id in new[] { "new", "a/1", "a\n1", new string('a', AdminRouteCatalog.MaxSegmentLength + 1) })
        {
            var server = new Server();
            var answer = Server.Record();
            answer["id"] = id;
            server.Answers[Server.Create] = () => AdminTvServer.Json(answer);
            Run(server, async bench =>
            {
                await bench.OpenAsync();
                var page = bench.Page;
                page.SetName("New");
                page.SetLogo(AdminTvLogoDraft.Upload(AdminTvChannelBench.Image()));
                await page.SaveAsync();
                Assert.True(page.IsNew && page.CreationUncertain && page.Logo.IsStaged);
                Assert.False(page.CanSave);
                Assert.Empty(bench.Moves);
                Assert.Equal([Server.Create], server.Writes);
            });
        }
    }

    [Fact]
    public void APendingImageBlocksSaveAndAnOldPickCannotLandAfterDiscard()
    {
        Run(Existing(), async bench =>
        {
            await bench.OpenAsync();
            var page = bench.Page;
            page.SetName("Pending");
            var first = new TaskCompletionSource();
            var picking = page.PickImageAsync(AdminTvChannelImage.Logo, async _ => { await first.Task; return AdminTvChannelBench.Image(); });
            Assert.False(page.CanSave);
            await page.SaveAsync();
            Assert.Empty(bench.Server.Writes);
            page.Discard();
            Assert.False(page.IsDirty);
            var second = new TaskCompletionSource();
            var next = page.PickImageAsync(AdminTvChannelImage.OnScreenLogo, async _ => { await second.Task; return AdminTvChannelBench.Image(); });
            first.SetResult();
            await picking;
            Assert.Equal((true, false, false), (page.PickingImage, page.CanSave, page.Logo.IsStaged));
            second.SetResult();
            await next;
            await page.SaveAsync();
            Assert.Equal([Server.ScreenLogo], bench.Server.Writes);
        });
    }

    // --- Saving --------------------------------------------------------------------------

    [Fact]
    public void SavesDetailsAndRuleWithOneSaveAndKeepsWhatLandedWhenTheRuleIsRefused()
    {
        var server = Existing($$"""{"schedule_rule":{{StoredRule}}}""");
        server.Refuse(Server.Rule, 422, "validation_failed", "Invalid rule.", "body.ordering", "This order needs one collection.");
        Run(server, async bench =>
        {
            await bench.OpenAsync();
            var (page, schedule) = (bench.Page, bench.Schedule!);
            page.SetName("Late Movies");
            schedule.Choose(OtherRule);
            Assert.Equal("Unsaved: schedule, channel details", page.SaveMessage);
            await page.SaveAsync();
            // The name is saved; only what it plays is still unsaved, and the refusal is said at its part alone.
            Assert.Equal(("Late Movies", "Unsaved: schedule", null), (page.Channel!.Name, page.SaveMessage, page.WriteError));
            Assert.Equal("This order needs one collection.", schedule.Refusals["ordering"]);
            // A refusal of the rule is of the rule as it was sent.
            schedule.Choose(StoredRule);
            Assert.Empty(schedule.Refusals);
            Assert.False(page.ShowsSaveBar);
            schedule.Choose(OtherRule);
            server.Answers.Clear();
            server.RuleWarnings = ["selector_matches_nothing"];
            await page.SaveAsync();
            Assert.Equal(["\"c1\"", "\"c2\"", "\"c2\""], server.Calls.Where(call => call.Writes).Select(call => call.IfMatch));
            Assert.Equal((false, "Channel saved"), (page.IsDirty, Said(bench).Single()));
            Assert.Equal(["No library titles match this channel’s rules, so nothing is scheduled."], page.Warnings);
            // The logo does not touch the schedule: what is said of it stays.
            page.SetLogo(AdminTvLogoDraft.Upload(AdminTvChannelBench.Image()));
            await page.SaveAsync();
            Assert.Single(page.Warnings);
        }, withSchedule: true);
    }

    [Fact]
    public void ARuleThatPlaysNothingOrLostItsOrderIsNotSaved()
    {
        Run(Existing($$"""{"schedule_rule":{{StoredRule}}}"""), async bench =>
        {
            await bench.OpenAsync();
            bench.Schedule!.Choose(null);
            Assert.Equal("Pick a show or library collection, or add a rule.", bench.Schedule.Refusals["sources"]);
            Assert.Equal("Can’t save yet: nothing to play.", bench.Page.SaveHint);
            await bench.Page.SaveAsync();
            bench.Schedule.OrderUnavailable = true;
            bench.Schedule.Choose(OtherRule);
            Assert.Equal("Can’t save yet: choose another order.", bench.Page.SaveHint);
            await bench.Page.SaveAsync();
            Assert.Equal([AdminTvChannelFocus.Sources, AdminTvChannelFocus.Sources], bench.Focused);
            Assert.Empty(bench.Server.Writes);
            // The order does not stand in the way of a new name while the rule is left alone.
            bench.Page.Discard();
            bench.Page.SetName("Renamed");
            await bench.Page.SaveAsync();
            Assert.Equal([Server.Patch], bench.Server.Writes);
        }, withSchedule: true);
    }

    [Fact]
    public void TurningTheChannelOffTellsTheScheduleSectionThatItIsNotOnTheAirAnyMore()
    {
        Run(Existing($$"""{"schedule":{"built_at":"2026-01-01T00:00:00.000Z","candidate_count":40},"schedule_rule":{{StoredRule}}}"""), async bench =>
        {
            await bench.OpenAsync();
            Assert.True(bench.Schedule!.Start.Airing);
            bench.Page.SetEnabled(false);
            await bench.Page.SaveAsync();
            Assert.Equal((false, 1), (bench.Schedule.Airing, bench.Schedule.Adopted));
        }, withSchedule: true);
    }

    [Fact]
    public void AFailedSavesErrorGoesOnceTheEditIsTakenBack()
    {
        var server = Existing();
        server.Refuse(Server.Patch, 500, "internal_error", "The save broke.");
        Run(server, async bench =>
        {
            await bench.OpenAsync();
            bench.Page.SetName("Late Movies");
            await bench.Page.SaveAsync();
            Assert.Equal(("The save broke.", "Try again"), (bench.Page.WriteError!.Text, bench.Page.SaveLabel));
            bench.Page.SetName("Movie Night");
            Assert.Null(bench.Page.WriteError);
        });
    }

    [Fact]
    public void DiscardGoesBackToWhatIsSaved()
    {
        Run(Existing("""{"collection_ids":["3"],"logo_url":"/logo"}"""), async bench =>
        {
            await bench.OpenAsync();
            var page = bench.Page;
            page.SetName("X"); page.SetMembership("3", false); page.SetLogo(AdminTvLogoDraft.Remove); page.SetGuideMin("77");
            page.SetScreenLogo(page.ScreenLogo with { Enabled = true });
            Assert.Equal("Unsaved: channel details, channel collections, logo, On-screen logo", page.SaveMessage);
            var shown = page.GuideMinShown;
            page.Discard();
            Assert.Equal(("Movie Night", "300", false, AdminTvLogoDraft.Keep, shown + 1), (page.Details.Name, page.Details.GuideMin, page.IsDirty, page.Logo, page.GuideMinShown));
            Assert.Equal([AdminTvChannelFocus.Title], bench.Focused);
        });
    }

    // --- Another administrator ---------------------------------------------------------------

    [Fact]
    public void AConflictKeepsTheEditsAndAReloadCarriesThemOverFieldByField()
    {
        var server = Existing("""{"logo_url":"/logos/first?sig=1"}""");
        server.Refuse(Server.Patch, 412, "precondition_failed", "stale");
        Run(server, async bench =>
        {
            await bench.OpenAsync();
            var page = bench.Page;
            page.SetName("Mine");
            page.SetLogo(AdminTvLogoDraft.Remove);
            await page.SaveAsync();
            Assert.Equal((true, false, false, "Reload the latest version to save.", null), (page.HasConflict, page.CanSave, page.CanDelete, page.SaveMessage, page.WriteError));
            Assert.StartsWith("This channel was modified elsewhere", page.ConflictText);
            await page.SaveAsync();
            Assert.Single(server.Writes);
            // A reload that fails says so, and changes nothing.
            server.Refuse(Server.Read, 500, "internal_error", "offline");
            await page.ReloadAsync();
            Assert.Equal((true, "offline", "Mine"), (page.HasConflict, page.WriteError!.Text, page.Details.Name));
            server.Answers.Clear();
            server.Channel = Server.Record("""{"name":"Theirs","number":"14","logo_url":"/logos/second?sig=2","etag":"\"theirs\""}""");
            await page.ReloadAsync();
            Assert.Equal((false, "Mine", "14", null), (page.HasConflict, page.Details.Name, page.Details.Number, page.WriteError));
            Assert.Equal(new("Reloaded latest values for: Channel number.", "Unsaved edits kept: Name, logo.", "Another admin also edited Name, logo. Saving will overwrite their changes."), page.Reloaded);
            await page.SaveAsync();
            Assert.Equal("""{"name":"Mine"}""", Bodies(server, Server.Patch).Last());
            Assert.Equal("\"theirs\"", server.Of(Server.Patch).Last().IfMatch);
            Assert.Null(page.Reloaded);
        });
    }

    [Fact]
    public void MalformedVersionsKeepTheConflictAndDraftUntilAValidReload()
    {
        var server = Existing($$"""{"schedule_rule":{{StoredRule}}}""");
        server.Refuse(Server.Rule, 412, "precondition_failed", "stale");
        Run(server, async bench =>
        {
            await bench.OpenAsync();
            var page = bench.Page;
            var original = page.Channel;
            var schedule = bench.Schedule!;
            var draft = JsonNode.Parse(StoredRule)!.AsObject();
            draft["versions"] = "has_4k";
            schedule.Choose(draft.ToJsonString());
            await page.SaveAsync();
            Assert.True(page.HasConflict);

            server.Answers.Clear();
            server.Channel = Server.Record("""{"number":"14","etag":"\"theirs\"","schedule_rule":{"versions":false}}""");
            await page.ReloadAsync();
            Assert.Same(original, page.Channel);
            Assert.Equal((true, false, "12"), (page.HasConflict, page.CanSave, page.Details.Number));
            Assert.NotEmpty(page.WriteError!.Text);
            Assert.True(JsonNode.DeepEquals(draft, schedule.WriteBody()));
            Assert.True(schedule.Dirty);

            server.Channel["schedule_rule"] = JsonNode.Parse(OtherRule);
            await page.ReloadAsync();
            Assert.Equal((false, null, "14"), (page.HasConflict, page.WriteError, page.Details.Number));
            await page.SaveAsync();
            Assert.Equal("\"theirs\"", server.Of(Server.Rule).Last().IfMatch);
            Assert.True(JsonNode.DeepEquals(draft, server.Of(Server.Rule).Last().Body));
        }, withSchedule: true);
    }

    [Fact]
    public void AReloadThatFoundNothingElseSaysSoAndNamesTheScheduleWithTheRest()
    {
        var server = Existing($$"""{"schedule_rule":{{StoredRule}}}""");
        server.Refuse(Server.Rule, 412, "precondition_failed", "stale");
        Run(server, async bench =>
        {
            await bench.OpenAsync();
            bench.Schedule!.Choose(OtherRule);
            await bench.Page.SaveAsync();
            await bench.Page.ReloadAsync();
            Assert.Equal(new("Reloaded. No other fields changed.", "Unsaved edits kept: Rules.", null), bench.Page.Reloaded);
        }, withSchedule: true);
    }

    [Fact]
    public void AMembershipAnotherAdministratorChangedStaysAsTheyLeftIt()
    {
        var server = Existing("""{"collection_ids":["3"]}""");
        server.Collections.AddRange([Server.Collection(json: """{"channel_ids":["7","8"]}"""), Server.Collection("4", "Late Night", """{"default_visible":true,"channel_count":1}""")]);
        Run(server, async bench =>
        {
            await bench.OpenAsync();
            var page = bench.Page;
            Assert.Equal(["Kids 2 channels Guide filter for granted profiles only True", "Late Night 1 channel Guide filter shown by default False"], page.Memberships.Select(row => $"{row.Name} {row.Channels} {row.Visibility} {row.Ticked}"));
            Assert.Equal("Kids", page.MembershipsSummary);
            // Meanwhile someone puts it in "4" and in one that did not exist when the page was opened.
            server.Channel!["collection_ids"] = new JsonArray("3", "4", "5");
            page.SetMembership("3", false);
            Assert.Equal(("None", "Unsaved: channel collections"), (page.MembershipsSummary, page.SaveMessage));
            await page.SaveAsync();
            Assert.Equal(["""{"channel_ids":["8"]}"""], Bodies(server, "PUT collections/3/channels"));
            Assert.Equal(["PUT collections/3/channels"], server.Writes);
            Assert.Equal("""["4","5"]""", server.Channel!["collection_ids"]!.ToJsonString());
            Assert.Equal("Late Night, Channel collection 5", page.MembershipsSummary);
            Assert.Equal((3, "5", true, null), (page.Memberships.Count, page.Memberships[2].Id, page.Memberships[2].Ticked, page.Memberships[2].Channels));
            // A change made elsewhere is not taken for an edit of this page when something else is saved.
            server.Channel!["collection_ids"] = new JsonArray("3");
            page.SetName("Renamed");
            await page.SaveAsync();
            Assert.Equal(("Kids", false), (page.MembershipsSummary, page.IsDirty));
            Assert.Equal(["PUT collections/3/channels", Server.Patch], server.Writes);
        });
    }

    [Fact]
    public void ReloadCarriesOnlyThePendingTicksAndUndoRevealsTheNewBaseline()
    {
        var server = Existing("""{"collection_ids":["3"]}""");
        server.Collections.AddRange([Server.Collection(), Server.Collection("4", "Late Night")]);
        server.Refuse(Server.Patch, 412, "precondition_failed", "Changed.");
        Run(server, async bench =>
        {
            await bench.OpenAsync();
            var page = bench.Page;
            page.SetGuideMin("0300");
            Assert.False(page.IsDirty);
            page.SetName("Mine");
            page.SetMembership("4", true);
            await page.SaveAsync();
            Assert.Equal(["""{"name":"Mine"}"""], Bodies(server, Server.Patch));
            server.Channel = Server.Record("""{"name":"Mine","collection_ids":["3","5"],"guide_min_duration_seconds":60}""");
            await page.ReloadAsync();
            Assert.Equal("60", page.Details.GuideMin);
            Assert.Equal(["3", "4", "5"], page.Memberships.Where(row => row.Ticked).Select(row => row.Id));
            page.SetMembership("4", false);
            Assert.Equal((false, "Kids, Channel collection 5"), (page.IsDirty, page.MembershipsSummary));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADeletedCollectionDoesNotBlockAnotherMembershipOrBypassTheLogoValidator(bool channelChanged)
    {
        var server = Existing("""{"collection_ids":["3"]}""");
        server.Collections.AddRange([Server.Collection(), Server.Collection("4", "Late", """{"channel_ids":[]}""")]);
        Run(server, async bench =>
        {
            await bench.OpenAsync();
            var page = bench.Page;
            page.SetMembership("3", false);
            page.SetMembership("4", true);
            page.SetLogo(AdminTvLogoDraft.Upload(AdminTvChannelBench.Image()));
            server.Collections.RemoveAt(0);
            server.Refuse("GET collections/3", 404, "not_found", "Deleted.");
            server.Channel!["collection_ids"] = new JsonArray();
            if (channelChanged) server.Channel["etag"] = "\"other\"";
            await page.SaveAsync();
            Assert.Equal(["PUT collections/4/channels", Server.Logo], server.Writes);
            Assert.Equal("\"c1\"", server.Of(Server.Logo).Single().IfMatch);
            Assert.Equal(["4"], page.Channel!.CollectionIds!);
            Assert.Equal(channelChanged, page.HasConflict);
            Assert.Equal(channelChanged, page.Logo.IsStaged);
            Assert.Equal(channelChanged, page.IsDirty);
            if (channelChanged)
            {
                Assert.Null(server.Channel["logo_url"]);
                await page.ReloadAsync();
                await page.SaveAsync();
                Assert.Equal(["PUT collections/4/channels", Server.Logo, Server.Logo], server.Writes);
                Assert.Equal("\"other\"", server.Of(Server.Logo).Last().IfMatch);
            }
            Assert.NotNull(server.Channel["logo_url"]);
            Assert.False(page.IsDirty);
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MissingCollectionsCannotConfirmAnAdditionOrAStillListedRemoval(bool add)
    {
        var server = Existing(add ? "{}" : """{"collection_ids":["3"]}""");
        server.Collections.Add(Server.Collection());
        server.Refuse("GET collections/3", 404, "not_found", "Missing.");
        Run(server, async bench =>
        {
            await bench.OpenAsync();
            bench.Page.SetMembership("3", add);
            bench.Page.SetLogo(AdminTvLogoDraft.Upload(AdminTvChannelBench.Image()));
            server.Collections.Clear();
            await bench.Page.SaveAsync();
            Assert.True(bench.Page.Logo.IsStaged);
            Assert.Equal(!add, bench.Page.HasConflict);
            if (add) Assert.NotNull(bench.Page.WriteError);
            Assert.Empty(server.Writes);
            if (!add) await bench.Page.ReloadAsync();
            await AdminTvChannelBench.UntilAsync(() => bench.Page.Memberships is [{ Channels: null }], "the unknown collection");
            Assert.Equal(add, Assert.Single(bench.Page.Memberships).Ticked);
            bench.Page.SetMembership("3", !add);
            await bench.Page.SaveAsync();
            Assert.Equal([Server.Logo], server.Writes);
        });
    }

    [Fact]
    public void ACollectionConflictLeavesOnlyTheUnfinishedMembershipToRetry()
    {
        var server = Existing("""{"collection_ids":["3"]}""");
        server.Collections.Add(Server.Collection(json: """{"channel_ids":["7"]}"""));
        server.Collections.Add(Server.Collection("4", "Late Night", """{"channel_ids":[]}"""));
        const string add = "PUT collections/4/channels";
        server.Refuse(add, 412, "precondition_failed", "Changed.");
        Run(server, async bench =>
        {
            await bench.OpenAsync();
            var page = bench.Page;
            page.SetMembership("3", false);
            page.SetMembership("4", true);
            await page.SaveAsync();
            Assert.Equal(["PUT collections/3/channels", add, add], server.Writes);
            Assert.Empty(page.Channel!.CollectionIds!);
            Assert.Equal((true, true, "Late Night"), (page.HasConflict, page.IsDirty, page.MembershipsSummary));
            // A later re-addition to 3 is not this retry's to undo.
            server.Channel!["collection_ids"] = new JsonArray("3");
            server.Collections[0]["channel_ids"] = new JsonArray("7");
            server.Answers.Clear();
            await page.ReloadAsync();
            await page.SaveAsync();
            Assert.Equal(["PUT collections/3/channels", add, add, add], server.Writes);
            Assert.Equal((false, false, "Kids, Late Night"), (page.HasConflict, page.IsDirty, page.MembershipsSummary));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ImageRemovalAdoptsConcurrentDetailsAndScheduleEvenIfTheNextImageFails(bool screen)
    {
        var server = Existing($$"""{"logo_url":"/logo","on_screen_logo_url":"/mark","schedule_rule":{{StoredRule}}}""");
        Run(server, async bench =>
        {
            await bench.OpenAsync();
            var page = bench.Page;
            if (screen) page.UseLogoOnScreen();
            else
            {
                page.SetLogo(AdminTvLogoDraft.Remove);
                page.SetScreenImage(AdminTvLogoDraft.Upload(AdminTvChannelBench.Image()));
                server.Refuse(Server.ScreenLogo, 422, "validation_failed", "Bad image.");
            }
            var held = new TaskCompletionSource();
            server.Held[Server.Read] = held.Task;
            var saving = page.SaveAsync();
            await AdminTvChannelBench.UntilAsync(() => server.Of(Server.Read).Count() == 2, "the image removal readback");
            Server.Merge(server.Channel!, new()
            {
                ["name"] = "Theirs", ["enabled"] = false, ["guide_min_duration_seconds"] = 60,
                ["schedule_rule"] = JsonNode.Parse(OtherRule), ["etag"] = "\"theirs\"",
            });
            held.SetResult();
            await saving;
            Assert.Equal(("Theirs", false, "60", !screen), (page.Details.Name, page.Details.Enabled, page.Details.GuideMin, page.IsDirty));
            Assert.Equal(OtherRule, bench.Schedule!.WriteBody()!.ToJsonString());
            Assert.Equal(!screen, page.ScreenImage.IsStaged);
            server.Answers.Clear();
            page.SetCallsign("MN");
            await page.SaveAsync();
            Assert.Equal(["""{"callsign":"MN"}"""], Bodies(server, Server.Patch));
            Assert.Equal("\"theirs\"", server.Of(Server.Patch).Single().IfMatch);
            Assert.False(page.IsDirty);
        }, withSchedule: true);
    }

    [Fact]
    public void ALogoThatIsGoneWhileTheChannelCannotBeReadAsksForAReload()
    {
        var server = Existing("""{"logo_url":"/logo","on_screen_logo_url":"/mark","on_screen_logo":{"enabled":true}}""");
        Run(server, async bench =>
        {
            await bench.OpenAsync();
            var page = bench.Page;
            page.UseLogoOnScreen();
            server.Refuse(Server.Read, 500, "internal_error", "The read broke.");
            await page.SaveAsync();
            // The removal landed: nothing is left to save again, and the logo is not said to be gone.
            Assert.Equal((true, false, "Uploaded on-screen logo removed, but the channel couldn’t be reloaded. Reload to continue editing."), (page.HasConflict, page.IsDirty, page.ConflictText));
            Assert.Empty(bench.Toasts);
            server.Answers.Clear();
            await page.ReloadAsync();
            page.SetLogo(AdminTvLogoDraft.Remove);
            server.Refuse(Server.Read, 500, "internal_error", "The read broke.");
            await page.SaveAsync();
            Assert.Equal("Logo removed, but the channel couldn’t be reloaded. Reload to continue editing.", page.ConflictText);
            Assert.Equal(["Logo removed."], Said(bench));
        });
    }

    // --- Fields ----------------------------------------------------------------------------------

    [Fact]
    public void WarnsWhenAnotherChannelHasTheNumberAndOffersTheNextFreeOne()
    {
        var server = Existing();
        server.Others.Add(("8", "Noir", "5"));
        Run(server, async bench =>
        {
            await bench.OpenAsync();
            var page = bench.Page;
            // Its own number is no clash, though the server lists the channel among its users.
            Assert.Equal((null, "13"), (page.NumberClash, page.FreeNumber));
            page.SetNumber("5");
            Assert.Null(page.NumberClash);
            await bench.NumbersAsync();
            // A warning, never a blocker: two channels may share a number.
            Assert.Equal(("Noir", null), (page.NumberClash, page.Blocked));
            page.UseFreeNumber();
            Assert.Equal(("13", null), (page.Details.Number, page.NumberClash));
            page.SetNumber("5.");
            Assert.Equal("Enter a valid channel number, such as 5 or 5.1.", page.NumberError);
            await page.SaveAsync();
            Assert.Equal([AdminTvChannelFocus.Number], bench.Focused);
            Assert.Empty(server.Writes);
        });
    }

    [Fact]
    public void ARefusedGuideDurationIsSaidAtItsFieldAndOpensItsSection()
    {
        var server = Existing("""{"guide_min_duration_seconds":45}""");
        Run(server, async bench =>
        {
            await bench.OpenAsync();
            var page = bench.Page;
            foreach (var typed in new[] { "3601", "-5", "2.5", "five", "" })
            {
                page.SetGuideMin(typed);
                Assert.False(page.AppearanceRefused);
                await page.SaveAsync();
                Assert.Equal(("Enter a whole number of seconds from 0 to 3,600.", true), (page.GuideMinError, page.AppearanceRefused));
                Assert.Equal(("Unsaved: channel details", "Enter a valid minimum guide duration."), (page.SaveMessage, page.SaveHint));
            }
            Assert.Empty(server.Writes);
            Assert.All(bench.Focused, focus => Assert.Equal(AdminTvChannelFocus.GuideMin, focus));
            server.Refuse(Server.Patch, 422, "validation_failed", "The request did not pass validation.", "body.guide_min_duration_seconds", "must be between 0 and 3600");
            page.SetGuideMin("3600");
            await page.SaveAsync();
            Assert.Equal(("must be between 0 and 3600", null), (page.GuideMinError, page.WriteError));
            page.SetGuideMin("120");
            Assert.Null(page.GuideMinError);
        });
    }

    [Fact]
    public void ATooLargeImageIsRefusedHereAndNothingIsSent()
    {
        Run(Existing(), async bench =>
        {
            await bench.OpenAsync();
            bench.Page.SetLogo(AdminTvLogoDraft.Upload(AdminTvChannelBench.Image("big.png", AdminTvChannelPageApi.ImageMaxBytes + 1)));
            Assert.Equal(("File exceeds 10 MB. Choose a smaller image.", "Selected big.png. Save to apply."), (bench.Page.LogoProblem, bench.Page.LogoStatus));
            await bench.Page.SaveAsync();
            Assert.Equal([AdminTvChannelFocus.Logo], bench.Focused);
            Assert.Empty(bench.Server.Writes);
        });
    }

    [Fact]
    public void TheClosedSectionsSayWhatIsMostOftenLookedFor()
    {
        Run(Existing(), async bench =>
        {
            await bench.OpenAsync();
            var page = bench.Page;
            Assert.Equal("Automatic program type · No rating · No logo · Guide minimum: 5 minutes", page.AppearanceSummary);
            page.SetProgramKind("movie"); page.SetRating("PG"); page.SetGuideMin("90"); page.SetColor("teal"); page.SetCallsign(" MN ");
            page.SetLogo(AdminTvLogoDraft.Upload(AdminTvChannelBench.Image()));
            Assert.Equal("Movie · PG · Logo · Guide minimum: 2m · Teal · MN", page.AppearanceSummary);
            page.SetProgramKind("none"); page.SetGuideMin("x"); page.SetColor(""); page.SetCallsign("");
            Assert.Equal("No type · PG · Logo", page.AppearanceSummary);
            page.SetGuideMin("0");
            Assert.EndsWith("Show every program", page.AppearanceSummary);
            await AdminTvChannelBench.UntilAsync(() => page.Ratings.Tv.Count > 0, "the ratings");
            Assert.Equal(("PG", "TV-Y,TV-MA", "Unrated"), (string.Join(',', page.Ratings.Movie), string.Join(',', page.Ratings.Tv), string.Join(',', page.Ratings.Other)));
            Assert.Equal("?type=video&skip_technical=true", bench.Server.Of(Server.Ratings).Single().Query);
        });
    }

    [Fact]
    public void TheHeadSaysHowFarTheScheduleIsBuilt()
    {
        static string Facts(string json) => string.Join("|", AdminTvChannelPageController.ScheduleFacts(System.Text.Json.JsonSerializer.Deserialize<SiloPlayer.Core.Models.Admin.AdminTvChannelRecord>(json,
            new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.SnakeCaseLower })!));
        Assert.Equal("No schedule configured", Facts("{}"));
        Assert.Equal("Schedule not built yet", Facts("""{"schedule_rule":{},"schedule":{}}"""));
        var built = Facts("""{"schedule_rule":{},"schedule":{"built_at":"2026-12-20T12:00:00Z","candidate_count":1}}""");
        Assert.Matches("^Schedule built .+\\|1 file matched\\|Nothing scheduled$", built);
        Assert.Matches("\\|1,200 files matched\\|Scheduled until .+$", Facts("""{"schedule_rule":{},"schedule":{"built_at":"2026-12-20T12:00:00Z","candidate_count":1200,"horizon_at":"2027-01-03T12:00:00Z"}}"""));
    }

    // --- The on-screen logo ---------------------------------------------------------------------------

    [Fact]
    public void TheOnScreenLogoIsTurnedOnWithALookThatCanBeStoredAndSavedWhole()
    {
        Run(Existing(), async bench =>
        {
            await bench.OpenAsync();
            var page = bench.Page;
            Assert.Equal((false, false), (page.ScreenLogoOpen, page.ScreenLogo.Enabled));
            page.SetScreenLogo(page.ScreenLogo with { Enabled = true });
            Assert.Equal((true, true, ""), (page.ScreenLogoOpen, page.ScreenLogoNeedsImage, page.ScreenImageStatus));
            page.SetScreenLogo(page.ScreenLogo with { MarginYPercent = 5 });
            Assert.Equal("Unsaved: On-screen logo", page.SaveMessage);
            await page.SaveAsync();
            var sent = bench.Server.Of(Server.Patch).Single().Body!["on_screen_logo"]!.AsObject();
            Assert.Equal((12, true, 5, 900), (sent.Count, sent["enabled"]!.GetValue<bool>(), sent["margin_y_percent"]!.GetValue<int>(), sent["every_seconds"]!.GetValue<int>()));
            Assert.False(page.IsDirty);
        });
    }

    [Fact]
    public void AnImageJustForTheScreenIsSavedOnItsOwnAndShownInPlaceOfTheLogo()
    {
        var server = Existing("""{"logo_url":"/logo","on_screen_logo":{"enabled":true}}""");
        Run(server, async bench =>
        {
            await bench.OpenAsync();
            var page = bench.Page;
            Assert.Equal(("Using channel’s logo. Upload a different image here.", "/logo", false), (page.ScreenImageStatus, page.ScreenLogoShown.Url, page.HasScreenImage));
            page.SetScreenImage(AdminTvLogoDraft.Upload(AdminTvChannelBench.Image("mark.png")));
            Assert.Equal(("Selected mark.png. Save to apply.", "mark.png"), (page.ScreenImageStatus, page.ScreenLogoShown.File!.Name));
            // Refused after the logo was turned off, it stays in sight with its reason.
            page.SetScreenLogo(page.ScreenLogo with { Enabled = false });
            server.Refuse(Server.ScreenLogo, 422, "validation_failed", "Invalid image.", "body.image", "The file is not a supported image.");
            await page.SaveAsync();
            Assert.Equal((true, "The file is not a supported image.", null, false), (page.ScreenLogoOpen, page.ScreenImageProblem, page.LogoProblem, page.AppearanceRefused));
            server.Answers.Clear();
            await page.SaveAsync();
            Assert.Equal([Server.Patch, Server.ScreenLogo, Server.ScreenLogo], server.Writes);
            Assert.Equal(("Using an uploaded image.", true, false), (page.ScreenImageStatus, page.HasScreenImage, page.IsDirty));
            // An image only chosen here goes at once; a stored one with the next save.
            page.UseLogoOnScreen();
            Assert.Equal((AdminTvLogoDraft.Remove, "/logo"), (page.ScreenImage, page.ScreenLogoShown.Url));
        });
    }

    [Fact]
    public void ARefusedSettingOfTheOnScreenLogoIsSaidInItsPanelUntilItIsChanged()
    {
        var server = Existing();
        server.Refuse(Server.Patch, 422, "validation_failed", "No.", "body.on_screen_logo.show_seconds", "must be shorter");
        Run(server, async bench =>
        {
            await bench.OpenAsync();
            var page = bench.Page;
            page.SetScreenLogo(page.ScreenLogo with { Enabled = true });
            await page.SaveAsync();
            Assert.Equal(("must be shorter", null), (page.ScreenLogoRefusal, page.WriteError));
            page.SetScreenLogo(page.ScreenLogo with { ShowSeconds = 10 });
            Assert.Null(page.ScreenLogoRefusal);
        });
    }

    // --- Delete -----------------------------------------------------------------------------------------------

    [Fact]
    public void DeletingAsksThenDeletesUnderTheValidatorAndLeavesNothingToLose()
    {
        var server = Existing();
        Run(server, async bench =>
        {
            await bench.OpenAsync();
            var page = bench.Page;
            page.SetName("Unsaved");
            page.AskDelete();
            Assert.Equal((true, "Delete Movie Night?"), (page.AskingDelete, page.DeleteTitle));
            server.Refuse(Server.Delete, 500, "internal_error", "It broke.");
            await page.ConfirmDeleteAsync();
            Assert.Equal((true, "It broke.", false), (page.AskingDelete, page.DeleteError, page.IsDeleted));
            server.Answers.Clear();
            var held = new TaskCompletionSource();
            server.Held[Server.Delete] = held.Task;
            var delete = page.ConfirmDeleteAsync();
            page.CloseDelete();
            await page.ConfirmDeleteAsync();
            Assert.Equal((true, true), (page.AskingDelete, page.IsDeleting));
            held.SetResult();
            await delete;
            Assert.Equal((true, false, false), (page.IsDeleted, page.IsDirty, page.AskingDelete));
            Assert.Equal(["\"c1\"", "\"c1\""], server.Of(Server.Delete).Select(call => call.IfMatch));
            Assert.Equal(["Movie Night deleted"], Said(bench));
        });
    }

    [Fact]
    public void ADeleteOfAChannelThatChangedShowsTheConflict()
    {
        var server = Existing();
        server.Refuse(Server.Delete, 412, "precondition_failed", "stale");
        Run(server, async bench =>
        {
            await bench.OpenAsync();
            bench.Page.AskDelete();
            await bench.Page.ConfirmDeleteAsync();
            Assert.Equal((false, true, false), (bench.Page.AskingDelete, bench.Page.HasConflict, bench.Page.CanDelete));
            await bench.Page.ReloadAsync();
            Assert.True(bench.Page.CanDelete);
        });
    }

    // --- Leaving --------------------------------------------------------------------------------------------------

    [Fact]
    public void LeavingWhileASaveRunsShowsNothingOfItAndDropsTheSection()
    {
        var server = Existing();
        server.Held[Server.Patch] = new TaskCompletionSource().Task;
        Run(server, async bench =>
        {
            await bench.OpenAsync();
            bench.Page.SetName("Late Movies");
            var save = bench.Page.SaveAsync();
            await AdminTvChannelBench.UntilAsync(() => server.Of(Server.Patch).Any(), "the write");
            bench.Page.Suspend();
            await save;
            Assert.Equal((AdminTvChannelPageState.Loading, false, true), (bench.Page.State, bench.Page.IsBusy, bench.Schedule!.Disposed));
            Assert.Empty(bench.Toasts);
            // The page can be opened again, with nothing of what was typed.
            server.Held.Clear();
            await bench.OpenAsync();
            Assert.Equal(("Movie Night", false), (bench.Page.Details.Name, bench.Page.IsDirty));
        }, withSchedule: true);
    }

    [Fact]
    public void AnEndedAuthorityClearsThePageAndSaysSo()
    {
        Run(Existing(), async bench =>
        {
            await bench.OpenAsync();
            var retired = 0;
            bench.Page.Retired += () => retired++;
            bench.Kit.SetRole("user");
            await AdminTvChannelBench.UntilAsync(() => retired == 1, "the retirement");
            Assert.Equal((null, false), (bench.Page.Channel, bench.Page.CanEdit));
            bench.Page.SetName("X");
            await bench.Page.SaveAsync();
            Assert.Empty(bench.Server.Writes);
        });
    }
}
