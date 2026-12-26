using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;
using Server = SiloPlayer.Tests.AdminTvChannelServer;

namespace SiloPlayer.Tests;

/// <summary>One save of the page of a channel (WebUI <c>channelSave.test.ts</c>).</summary>
public sealed class AdminTvChannelSaveTests
{
    private sealed record Landed(AdminTvHeldChannel Channel, AdminTvSaveStep Step, IReadOnlyList<string> Warnings);

    private static JsonObject Rule => JsonNode.Parse("""{"filter":{"media_scope":"video","library_ids":["3"]},"ordering":"shuffle"}""")!.AsObject();
    private static JsonObject Name => new() { ["name"] = "New" };
    private static AdminTvLogoDraft Image => AdminTvLogoDraft.Upload(AdminTvChannelBench.Image());

    private static void Run(Server server, Func<AdminTvChannelBench, List<Landed>, Func<AdminTvSavePlan, Task<AdminTvHeldChannel>>, Task> test) =>
        AdminTvChannelBench.Run(server, async bench =>
        {
            using var lease = bench.Authority.Capture();
            var start = server.Channel == null ? null : await bench.Api.ReadAsync(lease, "7");
            server.Calls.Clear();
            var landed = new List<Landed>();
            await test(bench, landed, plan => AdminTvChannelSave.RunAsync(bench.Api, lease, start, plan, (channel, step, warnings) => landed.Add(new(channel, step, warnings))));
        });

    private static string[] Sent(Server server) => [.. server.Calls.Select(call => call.Op + " " + (call.IfMatch ?? "-"))];

    [Fact]
    public void WritesDetailsRuleAndLogoInTurnEachUnderTheValidatorTheLastOneAnswered()
    {
        var server = new Server(Server.Record()) { RuleWarnings = ["selector_truncated"] };
        Run(server, async (_, landed, save) =>
        {
            var saved = await save(new() { Patch = Name, Rule = Rule, Logo = Image });
            Assert.Equal([Server.Patch + " \"c1\"", Server.Rule + " \"c2\"", Server.Logo + " \"c3\""], Sent(server));
            Assert.Equal([AdminTvSaveStep.Details, AdminTvSaveStep.Rule, AdminTvSaveStep.Logo], landed.Select(step => step.Step));
            Assert.Equal(["", "selector_truncated", "selector_truncated"], landed.Select(step => string.Join(',', step.Warnings)));
            Assert.Equal("\"c4\"", saved.Etag);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TurnsAnEditedCopyOnOnlyAfterItsRuleIsAccepted(bool refused)
    {
        var server = new Server(Server.Record("""{"enabled":false}"""));
        if (refused) server.Refuse(Server.Rule, 422, "validation_failed", "bad rule");
        Run(server, async (_, _, save) =>
        {
            var plan = new AdminTvSavePlan { Patch = new() { ["enabled"] = true }, Rule = Rule };
            if (refused)
            {
                Assert.Equal(AdminTvSaveStep.Rule, (await Assert.ThrowsAsync<AdminTvSaveException>(() => save(plan))).Step);
                Assert.Equal([Server.Rule + " \"c1\""], Sent(server));
                return;
            }
            await save(plan);
            Assert.Equal([Server.Rule + " \"c1\"", Server.Patch + " \"c2\""], Sent(server));
        });
    }

    [Fact]
    public void ATurnedOffChannelKeepsTheUsualOrder()
    {
        var server = new Server(Server.Record());
        Run(server, async (_, _, save) =>
        {
            await save(new() { Patch = new() { ["enabled"] = false }, Rule = Rule });
            Assert.Equal([Server.Patch, Server.Rule], server.Writes);
        });
    }

    [Fact]
    public void CreatesAChannelWithItsRuleAndCollectionsInOneRequestAndPassesOnWhatItSaid()
    {
        var server = new Server();
        Run(server, async (_, landed, save) =>
        {
            var saved = await save(new() { Create = new() { ["name"] = "Sci-Fi", ["schedule_rule"] = Rule, ["collection_ids"] = new JsonArray("4") } });
            Assert.Equal([Server.Create + " -"], Sent(server));
            Assert.Equal(("9", "\"c2\""), (saved.Value.Id, saved.Etag));
            Assert.Equal(["schedule_not_built"], Assert.Single(landed).Warnings);
        });
    }

    [Fact]
    public void SavesCollectionsAfterTheRuleWithNoValidatorOfTheirOwn()
    {
        var server = new Server(Server.Record("""{"collection_ids":["1","2"]}"""));
        Run(server, async (_, landed, save) =>
        {
            // Someone else put it in "5" and took it out of "1" since the page was read.
            server.Channel!["collection_ids"] = new JsonArray("2", "5");
            var saved = await save(new() { Rule = Rule, Collections = new(["4"], ["2"]) });
            // The set is read again just before it is written.
            Assert.Equal([Server.Rule + " \"c1\"", Server.Read + " -", Server.Memberships + " -"], Sent(server));
            Assert.Equal("""{"collection_ids":["5","4"]}""", server.Calls.Last().Body!.ToJsonString());
            Assert.Equal([AdminTvSaveStep.Rule, AdminTvSaveStep.Collections], landed.Select(step => step.Step));
            Assert.Equal(["5", "4"], saved.Value.CollectionIds!);
            Assert.Equal("\"c2\"", saved.Etag);
        });
    }

    [Fact]
    public void SkipsWhatDidNotChange()
    {
        var server = new Server(Server.Record());
        Run(server, async (_, _, save) =>
        {
            await save(new() { Patch = [], Rule = Rule, Collections = new([], []) });
            Assert.Equal([Server.Rule + " \"c1\""], Sent(server));
        });
    }

    [Fact]
    public void StopsAtTheWriteThatIsRefusedWithWhatLandedBeforeItReported()
    {
        var server = new Server(Server.Record());
        server.Refuse(Server.Rule, 422, "validation_failed", "bad rule");
        Run(server, async (_, landed, save) =>
        {
            var stopped = await Assert.ThrowsAsync<AdminTvSaveException>(() => save(new() { Patch = Name, Rule = Rule, Logo = Image }));
            Assert.Equal((AdminTvSaveStep.Rule, false), (stopped.Step, stopped.Unread));
            Assert.Equal(422, Assert.IsType<ApiException>(stopped.InnerException).StatusCode);
            // The details are saved; the page holds their validator for the next try.
            Assert.Equal("\"c2\"", Assert.Single(landed).Channel.Etag);
            Assert.Equal([Server.Patch, Server.Rule], server.Writes);
        });
    }

    [Fact]
    public void ReadsTheChannelAgainAfterRemovingItsLogoForTheNextValidator()
    {
        var server = new Server(Server.Record("""{"logo_url":"/logo.webp"}"""));
        Run(server, async (_, _, save) =>
        {
            var saved = await save(new() { Logo = AdminTvLogoDraft.Remove, ScreenLogo = Image });
            Assert.Equal([Server.NoLogo + " \"c1\"", Server.Read + " -", Server.ScreenLogo + " \"c2\""], Sent(server));
            Assert.Equal(("\"c3\"", null), (saved.Etag, saved.Value.LogoUrl));
        });
    }

    [Fact]
    public void DoesNotReplaceAnOnScreenImageAnotherAdministratorChangedWhileTheLogoWasRemoved()
    {
        var server = new Server(Server.Record("""{"logo_url":"/logo.webp","on_screen_logo_url":"/on-screen/first?sig=1"}"""));
        server.Refuse(Server.ScreenLogo, 412, "precondition_failed", "changed");
        Run(server, async (_, _, save) =>
        {
            server.Answers[Server.NoLogo] = () =>
            {
                Server.Merge(server.Channel!, JsonNode.Parse("""{"logo_url":null,"on_screen_logo_url":"/on-screen/theirs","etag":"\"theirs\""}""")!.AsObject());
                return new(System.Net.HttpStatusCode.NoContent);
            };
            var stopped = await Assert.ThrowsAsync<AdminTvSaveException>(() => save(new() { Logo = AdminTvLogoDraft.Remove, ScreenLogo = Image }));
            Assert.Equal(AdminTvSaveStep.ScreenLogo, stopped.Step);
            // Not under the validator of their image, which the server would take.
            Assert.Equal(Server.ScreenLogo + " \"c1\"", Sent(server).Last());
        });
    }

    [Fact]
    public void SaysTheLogoIsGoneWhenOnlyTheReadAfterItFails()
    {
        var server = new Server(Server.Record("""{"logo_url":"/logo.webp"}"""));
        Run(server, async (_, landed, save) =>
        {
            server.Refuse(Server.Read, 500, "internal_error", "offline");
            var stopped = await Assert.ThrowsAsync<AdminTvSaveException>(() => save(new() { Logo = AdminTvLogoDraft.Remove }));
            Assert.Equal((AdminTvSaveStep.Logo, true), (stopped.Step, stopped.Unread));
            Assert.Null(landed.Last().Channel.Value.LogoUrl);
        });
    }
}
