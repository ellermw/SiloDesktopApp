using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

/// <summary>
/// Settings → Sign-in → "Access groups from provider groups" against official Silo Server a55887d31 (#5824). Synthetic values only; every request, header and body is read back.
/// A server that predates the feature never sends <c>group_mapping: true</c>: no section, no error and no request to the new routes.
/// </summary>
public sealed class AdminSignInGroupMappingTests
{
    private const string Root = "/api/v2/admin/plugins/installations/3/group-mapping", Capabilities = "/api/v2/admin/plugins/capabilities";
    private const string OtherRoot = "/api/v2/admin/plugins/installations/4/group-mapping", OtherTag = "\"gm-other-1\"";
    private const string DefaultRules = """[{"provider_group_id":"admins","provider_group_name":"Admins","access_group_id":"3"}]""";
    private const string DefaultSeen = """[{"id":"admins","name":"Admins","accounts":4,"last_seen_at":"2026-01-01T00:00:00Z"},{"id":"ops-team","name":"Operations","accounts":1,"last_seen_at":null}]""";

    internal static string MappingJson(string state = "on", bool active = true, bool supported = true, string source = "groups", string current = "groups", string rules = DefaultRules, string seen = DefaultSeen, string fallback = "\"2\"", int managed = 4, int pinned = 1) =>
        "{\"supported\":" + (supported ? "true" : "false") + ",\"provider_active\":" + (active ? "true" : "false") + ",\"state\":\"" + state + "\",\"fallback_access_group_id\":" + fallback +
        ",\"source\":\"" + source + "\",\"current_source\":\"" + current + "\",\"rules\":" + rules + ",\"seen_groups\":" + seen + ",\"managed_accounts\":" + managed + ",\"pinned_accounts\":" + pinned + "}";

    private static string Chars(params int[] codes) => new(codes.Select(c => (char)c).ToArray());

    private static string AccountsJson(IEnumerable<int> ids, string? next) =>
        "{\"items\":[" + string.Join(",", ids.Select(id => "{\"id\":\"" + id + "\",\"username\":\"user" + id + "\",\"access_group_id\":\"3\",\"pinned\":true,\"groups\":[{\"id\":\"admins\",\"name\":\"Admins\"}],\"groups_seen_at\":null,\"expected_access_group_id\":\"2\",\"reason\":\"pinned\"}")) +
        "],\"page\":{\"has_more\":" + (next == null ? "false" : "true") + (next == null ? "" : ",\"next_cursor\":\"" + next + "\"") + "}}";

    /// <summary>One OIDC installation that is on, the settings the page reads, and the group-rule routes a server with the feature answers.</summary>
    private sealed class Harness : IDisposable
    {
        internal readonly AdminMonitorKit Kit = AdminMonitorKit.Create();
        internal readonly AdminMonitorAuthority Authority;
        private readonly AdminServerSettingsStore _store;
        internal readonly AdminSignInController Controller;
        internal readonly List<(string? Tag, string Body)> Puts = [];
        internal readonly List<string> Adopts = [];
        internal int CapabilitiesStatus = 200, PutStatus = 200, AdoptStatus = 200;
        internal string CapabilitiesBody = """{"group_mapping":true}""", MappingBody = MappingJson(), Tag = "\"gm-1\"", PutBody = "{}", AdoptBody = """{"adopted":2}""", GroupsBody = """{"items":[{"id":"2","name":"Everyone"},{"id":"3","name":"Staff"}],"page":{"has_more":false}}""";
        internal string SavedBody = MappingJson(rules: """[{"provider_group_id":"Staff-A","provider_group_name":"","access_group_id":"2"}]"""), SavedTag = "\"gm-2\"";
        internal bool Network;
        internal TaskCompletionSource? PutGate;
        internal readonly TaskCompletionSource PutStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Func<string, HttpResponseMessage>? Accounts;

        internal Harness()
        {
            Authority = new(Kit.Client, Kit.Auth); var settings = new AdminServerSettingsApi(Kit.Client);
            _store = new(settings, Authority, ["auth.local_password_login"], []);
            Controller = new(new AdminSignInApi(Kit.Client), settings, _store, Authority);
            Kit.Http.Respond = async (request, ct) =>
            {
                var path = request.RequestUri!.AbsolutePath;
                if (request.Method != HttpMethod.Get)
                {
                    var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
                    if (path == Root && request.Method == HttpMethod.Put)
                    {
                        request.Headers.TryGetValues("If-Match", out var match); Puts.Add((match?.SingleOrDefault(), body));
                        PutStarted.TrySetResult();
                        if (PutGate != null) await PutGate.Task;
                        if (PutStatus != 200) return AdminMonitorKit.Json(PutBody, (HttpStatusCode)PutStatus);
                        MappingBody = SavedBody; Tag = SavedTag;
                        return Reply(SavedBody, SavedTag);
                    }
                    if (path == Root + "/adopt") { Adopts.Add(body); return AdminMonitorKit.Json(AdoptBody, (HttpStatusCode)AdoptStatus); }
                    return new(HttpStatusCode.NoContent);
                }
                return path switch
                {
                    "/api/v2/admin/settings/effective" => Reply("""{"auth.local_password_login":"true","auth.email_match":"false","auth.user_api_keys":"false","signup.enabled":"false","password_reset.self_service_enabled":"false","server.public_url":"https://fixture.invalid"}"""),
                    "/api/v2/admin/settings/sensitive-status" => Reply("""{"configured":[],"managed_by_env":[]}"""),
                    "/api/v2/admin/settings/restart-keys" => Reply("""{"keys":[],"prefixes":[]}"""),
                    "/api/v2/auth/external-sign-in/capabilities" => Reply("""{"available":true,"break_glass":true,"connection_test":true,"live_provider_changes":true}"""),
                    "/api/v2/admin/users" => Reply("""{"items":[{"id":"1","username":"fixture","role":"admin","enabled":true,"is_owner":true,"break_glass":true,"password_login":true}],"page":{"has_more":false}}"""),
                    "/api/v2/admin/users/1" => Reply("""{"id":"1","username":"fixture","role":"admin","enabled":true,"is_owner":true,"break_glass":true,"password_login":true}"""),
                    "/api/v2/admin/plugins/installations" => Reply(Inventory()),
                    Capabilities => AdminMonitorKit.Json(CapabilitiesBody, (HttpStatusCode)CapabilitiesStatus),
                    Root => Reply(MappingBody, Tag),
                    OtherRoot => Reply(MappingJson(rules: """[{"provider_group_id":"other-group","access_group_id":"2"}]"""), OtherTag),
                    Root + "/accounts" => Accounts?.Invoke(request.RequestUri.Query) ?? Reply(AccountsJson(new[] { 1, 2 }, null)),
                    "/api/v2/admin/access-groups" => AdminMonitorKit.Json(GroupsBody),
                    _ => Reply("{}"),
                };
            };
        }

        private static HttpResponseMessage Reply(string body, string tag = "\"fixture-1\"") { var response = AdminMonitorKit.Json(body); response.Headers.TryAddWithoutValidation("ETag", tag); return response; }
        private string Inventory()
        {
            var capability = new JsonObject { ["id"] = "oidc", ["type"] = "auth_provider.v1", ["sign_in_mode"] = Network ? "network" : "oauth", ["display_name"] = "Fixture OIDC", ["metadata"] = new JsonObject { ["connection_test"] = true } };
            var binding = new JsonObject { ["capability_id"] = "oidc", ["enabled"] = true, ["display_order"] = 4, ["auto_provision"] = true, ["default_login"] = false, ["callback_url"] = "https://fixture.invalid/api/v2/auth/oauth/3/callback", ["post_logout_redirect_url"] = "", ["callback_mode"] = "installation", ["callback_pending"] = false };
            var install = new JsonObject { ["id"] = "3", ["plugin_id"] = "fixture-oidc", ["enabled"] = true, ["capabilities"] = new JsonArray(capability), ["auth_bindings"] = new JsonArray(binding), ["global_config_schema"] = new JsonArray(), ["global_configs"] = new JsonArray() };
            return new JsonObject { ["items"] = new JsonArray(install) }.ToJsonString();
        }
        internal AdminSignInGroupMappingSection Section => Controller.GroupMapping;
        internal Task Open() => Controller.OpenAsync();
        internal string[] Requests => Kit.Http.Requests.ToArray();
        internal string[] GroupRuleRequests => Requests.Where(r => r.Contains("/group-mapping") || r.Contains("/access-groups")).ToArray();
        internal JsonDocument PutDocument(int index = 0) => JsonDocument.Parse(Puts[index].Body);
        public void Dispose() { Controller.Dispose(); _store.Dispose(); Authority.Dispose(); Kit.Dispose(); }
    }

    // ── The older-server gate ──

    [Theory]
    [InlineData(404, "{}")]
    [InlineData(200, "{}")]
    [InlineData(200, """{"group_mapping":false}""")]
    [InlineData(200, """{"something_else":true}""")]
    [InlineData(500, "{}")]
    public async Task AServerWithoutTheFeatureGetsNoSectionNoErrorAndNoRequestToTheNewRoutes(int status, string body)
    {
        using var h = new Harness { CapabilitiesStatus = status, CapabilitiesBody = body };
        await h.Open();
        Assert.False(h.Section.Available); Assert.Equal(AdminGroupMappingPhase.None, h.Section.Phase); Assert.Null(h.Section.Mapping); Assert.Null(h.Section.Feedback);
        Assert.Empty(h.GroupRuleRequests);
        Assert.Single(h.Requests, r => r == "GET " + Capabilities);
        // The rest of the page is as it was without the feature.
        Assert.True(h.Controller.Loaded); Assert.Single(h.Controller.Providers); Assert.Null(h.Controller.ProviderError);
    }

    [Fact]
    public async Task OnlyGroupMappingTrueOpensTheSectionAndReadsTheRulesWithTheirTag()
    {
        using var h = new Harness();
        await h.Open();
        Assert.True(h.Section.Available); Assert.Equal(AdminGroupMappingPhase.Ready, h.Section.Phase);
        Assert.Contains("GET " + Root, h.Requests); Assert.Contains(h.Requests, r => r.StartsWith("GET /api/v2/admin/access-groups"));
        Assert.Equal("\"gm-1\"", h.Section.SaveTag); Assert.False(h.Section.Dirty); Assert.False(h.Section.CanSave); Assert.False(h.Section.CanDiscard);
        Assert.Equal(["Everyone", "Staff"], h.Section.Groups.Select(g => g.Name));
        Assert.Equal(["admins"], h.Section.Draft!.Rules.Select(r => r.ProviderGroupId));
    }

    [Fact]
    public async Task ANetworkSignInHasNoGroupRulesAndAsksNothing()
    {
        using var h = new Harness { Network = true };
        await h.Open();
        Assert.False(h.Section.Available); Assert.Empty(h.GroupRuleRequests); Assert.DoesNotContain(Capabilities, string.Join(" ", h.Requests));
    }

    [Fact]
    public async Task ARuleListLongerThanTheSchemaAllowsIsNotAMapping()
    {
        var rules = "[" + string.Join(",", Enumerable.Range(0, AdminSignInGroupMappingRules.MaxRules + 1).Select(i => "{\"provider_group_id\":\"g" + i + "\",\"provider_group_name\":null,\"access_group_id\":\"3\"}")) + "]";
        using var h = new Harness { MappingBody = MappingJson(rules: rules) };
        await h.Open();
        Assert.Equal(AdminGroupMappingPhase.Failed, h.Section.Phase); Assert.Null(h.Section.Mapping); Assert.True(h.Controller.Loaded);
    }

    [Fact]
    public async Task TwoHundredRulesAndFiveHundredSeenGroupsAreTheMostAMappingHolds()
    {
        var rules = "[" + string.Join(",", Enumerable.Range(0, AdminSignInGroupMappingRules.MaxRules).Select(i => "{\"provider_group_id\":\"g" + i + "\",\"access_group_id\":\"3\"}")) + "]";
        var seen = "[" + string.Join(",", Enumerable.Range(0, AdminSignInGroupMappingRules.MaxSeenGroups).Select(i => "{\"id\":\"s" + i + "\",\"name\":\"S" + i + "\",\"accounts\":1}")) + "]";
        using var ok = new Harness { MappingBody = MappingJson(rules: rules, seen: seen) };
        await ok.Open();
        Assert.Equal(AdminGroupMappingPhase.Ready, ok.Section.Phase); Assert.Equal(200, ok.Section.Draft!.Rules.Count);
        var tooMany = "[" + string.Join(",", Enumerable.Range(0, AdminSignInGroupMappingRules.MaxSeenGroups + 1).Select(i => "{\"id\":\"s" + i + "\",\"name\":\"S" + i + "\",\"accounts\":1}")) + "]";
        using var bad = new Harness { MappingBody = MappingJson(seen: tooMany) };
        await bad.Open();
        Assert.Equal(AdminGroupMappingPhase.Failed, bad.Section.Phase);
    }

    [Fact]
    public async Task AnUnreadableOrUnknownMappingReadLeavesTheLoadFailedStateAndTheRestOfThePage()
    {
        using var unknown = new Harness { MappingBody = MappingJson(state: "paused") };
        await unknown.Open();
        Assert.Equal(AdminGroupMappingPhase.Failed, unknown.Section.Phase); Assert.True(unknown.Controller.Loaded);
        using var broken = new Harness { MappingBody = """{"supported":true}""" };
        await broken.Open();
        Assert.Equal(AdminGroupMappingPhase.Failed, broken.Section.Phase);
    }

    [Fact]
    public async Task NumericAccessGroupIdsAreReadAsText()
    {
        using var h = new Harness { MappingBody = MappingJson(rules: """[{"provider_group_id":"admins","access_group_id":3}]""", fallback: "2"), GroupsBody = """{"items":[{"id":2,"name":"Everyone"},{"id":3,"name":"Staff"}]}""" };
        await h.Open();
        Assert.Equal("2", h.Section.Draft!.Fallback); Assert.Equal("3", h.Section.Draft.Rules[0].AccessGroupId); Assert.Equal(["2", "3"], h.Section.Groups.Select(g => g.Id));
    }

    [Fact]
    public async Task AFailedReadOfTheAccessGroupsLeavesThePickersEmptyAndTheRulesShown()
    {
        using var h = new Harness { GroupsBody = """{"items":"broken"}""" };
        await h.Open();
        Assert.Equal(AdminGroupMappingPhase.Ready, h.Section.Phase); Assert.Empty(h.Section.Groups);
    }

    // ── Saving ──

    [Fact]
    public async Task ASaveSendsOnceWithTheTagOfTheReadItStartedFromAndTheOfficialBody()
    {
        using var h = new Harness();
        await h.Open(); var s = h.Section;
        Assert.True(s.AddRule());
        Assert.True(s.SetRuleProviderGroup(1, "  Staff-A ")); Assert.True(s.SetRuleAccessGroup(1, "2")); Assert.True(s.SetFallback("3"));
        Assert.True(s.Dirty); Assert.True(s.CanSave);
        h.Tag = "\"gm-9\""; // another read lands meanwhile: this draft still belongs to the first one
        await s.SaveAsync();
        var put = Assert.Single(h.Puts);
        Assert.Equal("\"gm-1\"", put.Tag);
        using var doc = h.PutDocument(); var root = doc.RootElement;
        Assert.True(root.GetProperty("enabled").GetBoolean()); Assert.Equal("3", root.GetProperty("fallback_access_group_id").GetString()); Assert.Equal("groups", root.GetProperty("source").GetString());
        var rules = root.GetProperty("rules").EnumerateArray().ToArray();
        Assert.Equal(2, rules.Length);
        Assert.Equal("admins", rules[0].GetProperty("provider_group_id").GetString()); Assert.Equal("Admins", rules[0].GetProperty("provider_group_name").GetString()); Assert.Equal("3", rules[0].GetProperty("access_group_id").GetString());
        Assert.Equal("Staff-A", rules[1].GetProperty("provider_group_id").GetString()); Assert.Equal("2", rules[1].GetProperty("access_group_id").GetString());
        Assert.Equal(["enabled", "fallback_access_group_id", "source", "rules"], root.EnumerateObject().Select(p => p.Name));
        // The answer is shown and the rules are read again.
        Assert.Equal(new AdminGroupMappingFeedback(true, "Saved."), s.Feedback); Assert.False(s.Dirty); Assert.False(s.Saving);
        Assert.Equal(2, h.Requests.Count(r => r == "GET " + Root));
        Assert.Equal(["PUT " + Root], h.Requests.Where(r => r.StartsWith("PUT")));
    }

    [Fact]
    public async Task AStaleTagShowsTheServersMessageIsNotRetriedAndKeepsTheDraftAndItsTag()
    {
        const string said = "Someone else saved these rules after you opened them.";
        using var h = new Harness { PutStatus = 412, PutBody = "{\"type\":\"https://siloserver.org/docs/api/v2/problems/precondition_failed\",\"status\":412,\"detail\":\"" + said + "\"}" };
        await h.Open(); var s = h.Section;
        s.SetFallback("3"); h.Tag = "\"gm-9\"";
        await s.SaveAsync();
        Assert.Single(h.Puts); Assert.Equal(new AdminGroupMappingFeedback(false, said), s.Feedback);
        Assert.True(s.Dirty); Assert.Equal("3", s.Draft!.Fallback); Assert.Equal("\"gm-1\"", s.SaveTag); Assert.True(s.FocusFeedback > 0);
        s.Discard();
        Assert.False(s.Dirty); Assert.Equal("\"gm-9\"", s.SaveTag); Assert.Equal("2", s.Draft!.Fallback); Assert.Null(s.Feedback);
    }

    [Fact]
    public async Task AConflictShowsTheServersMessageAndAnUnexplainedFailureShowsTheSectionsOwn()
    {
        using var conflict = new Harness { PutStatus = 409, PutBody = """{"type":"https://siloserver.org/docs/api/v2/problems/conflict","status":409,"title":"Conflict","detail":"These rules were just changed."}""" };
        await conflict.Open(); conflict.Section.SetFallback("3"); await conflict.Section.SaveAsync();
        Assert.Equal("These rules were just changed.", conflict.Section.Feedback!.Text); Assert.False(conflict.Section.Feedback.Ok);
        using var plain = new Harness { PutStatus = 400, PutBody = """{"type":"https://siloserver.org/docs/api/v2/problems/bad_request","status":400,"detail":"secret details"}""" };
        await plain.Open(); plain.Section.SetFallback("3"); await plain.Section.SaveAsync();
        Assert.Equal("Couldn’t save the group rules.", plain.Section.Feedback!.Text); Assert.Single(plain.Puts);
    }

    [Fact]
    public async Task AnAnswerThatNeverCameIsReportedAsUnknownAndNothingIsReplayed()
    {
        using var h = new Harness { PutStatus = 500 };
        await h.Open(); h.Section.SetFallback("3");
        await h.Section.SaveAsync();
        Assert.Single(h.Puts); Assert.False(h.Section.Feedback!.Ok); Assert.NotEqual("Couldn’t save the group rules.", h.Section.Feedback.Text);
        Assert.DoesNotContain(h.Requests, r => r.Contains("refresh", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ARefusedSignInIsNotReplayedWithANewToken()
    {
        using var h = new Harness { PutStatus = 401, PutBody = """{"type":"https://siloserver.org/docs/api/v2/problems/unauthorized","status":401}""" };
        await h.Open(); h.Section.SetFallback("3");
        await h.Section.SaveAsync();
        Assert.Single(h.Puts); Assert.DoesNotContain(h.Requests, r => r.Contains("refresh", StringComparison.OrdinalIgnoreCase)); Assert.False(h.Section.Feedback!.Ok);
    }

    [Fact]
    public async Task WhileASaveIsInFlightTheSectionTakesNoEditAndASecondSaveDoesNothing()
    {
        using var h = new Harness { PutGate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        await h.Open(); var s = h.Section; s.SetFallback("3");
        var save = s.SaveAsync();
        Assert.True(s.Saving); Assert.False(s.CanSave); Assert.False(s.SetFallback("2")); Assert.False(s.AddRule());
        await s.SaveAsync();
        h.PutGate.SetResult(); await save;
        Assert.Single(h.Puts); Assert.False(s.Saving);
    }

    [Theory]
    [InlineData(200, false)]
    [InlineData(412, false)]
    [InlineData(200, true)]
    [InlineData(412, true)]
    public async Task AProviderSwitchDiscardsALateSaveResultEvenAfterSwitchingBack(int status, bool switchBack)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var h = new Harness { PutGate = gate, PutStatus = status, SavedBody = MappingJson(state: "off", managed: 0) };
        await h.Open(); var s = h.Section;
        var owner = h.Controller.Owner!;
        var original = Assert.Single(h.Controller.Providers);
        var other = new AdminSignInProvider { Id = "4", Capabilities = original.Capabilities, AuthBindings = original.AuthBindings };
        Assert.True(s.SetEnabled(false));
        var save = s.SaveAsync();
        try
        {
            await h.PutStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(s.Saving);
            await s.RefreshAsync(owner, [other]);
            if (switchBack) await s.RefreshAsync(owner, [original]);
            Assert.Equal(switchBack ? "3" : "4", s.Provider?.Id);
            Assert.False(s.Saving);
            Assert.True(s.SetFallback("3"));
            var draft = s.Draft;
            var mapping = s.Mapping;
            var focus = s.FocusFeedback;
            var requests = h.Requests;

            gate.SetResult();
            await save;

            Assert.Same(draft, s.Draft);
            Assert.Same(mapping, s.Mapping);
            Assert.Equal(switchBack ? "\"gm-1\"" : OtherTag, s.SaveTag);
            Assert.Null(s.Feedback);
            Assert.Equal(focus, s.FocusFeedback);
            Assert.False(s.Saving);
            Assert.Equal(requests, h.Requests);
        }
        finally { gate.TrySetResult(); await save; }
    }

    [Fact]
    public async Task RefreshingTheSameProviderDoesNotInvalidateAnInFlightSave()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var h = new Harness { PutGate = gate };
        await h.Open(); var s = h.Section;
        Assert.True(s.SetFallback("3"));
        var save = s.SaveAsync();
        try
        {
            await h.PutStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await s.RefreshAsync(h.Controller.Owner!, h.Controller.Providers);
            Assert.True(s.Saving);
        }
        finally { gate.TrySetResult(); await save; }
        Assert.False(s.Saving);
        Assert.Equal(h.SavedTag, s.SaveTag);
        Assert.Equal(new AdminGroupMappingFeedback(true, "Saved."), s.Feedback);
    }

    [Fact]
    public async Task SaveIsOffUntilTheDraftIsCompleteAndDifferent()
    {
        using var h = new Harness();
        await h.Open(); var s = h.Section;
        Assert.False(s.CanSave);
        Assert.True(s.AddRule()); Assert.True(s.Incomplete); Assert.False(s.CanSave);
        s.SetRuleProviderGroup(1, "  "); s.SetRuleAccessGroup(1, "2"); Assert.True(s.Incomplete); Assert.False(s.CanSave);
        s.SetRuleProviderGroup(1, "x"); Assert.False(s.Incomplete); Assert.True(s.CanSave);
        s.RemoveRule(1); Assert.False(s.CanSave); Assert.False(s.Dirty);
        s.SetFallback(""); Assert.True(s.Incomplete); Assert.False(s.CanSave);
    }

    [Fact]
    public async Task TypingARuleIsNotAStructureChangeButAddingMovingAndRemovingAre()
    {
        using var h = new Harness();
        await h.Open(); var s = h.Section;
        var before = s.Structure;
        s.SetRuleProviderGroup(0, "a"); s.SetRuleAccessGroup(0, "2"); s.SetFallback("3");
        Assert.Equal(before, s.Structure);
        s.AddRule(); Assert.NotEqual(before, s.Structure);
        var added = s.Structure; s.MoveRule(1, -1); Assert.NotEqual(added, s.Structure); Assert.Equal("a", s.Draft!.Rules[1].ProviderGroupId);
        var moved = s.Structure; s.RemoveRule(0); Assert.NotEqual(moved, s.Structure); Assert.Single(s.Draft.Rules);
    }

    [Fact]
    public async Task RuleIdsAreComparedExactlyAndNeverReCased()
    {
        using var h = new Harness();
        await h.Open(); var s = h.Section;
        s.SetRuleProviderGroup(0, "Admins"); Assert.True(s.Dirty);
        s.SetRuleProviderGroup(0, "admins"); Assert.False(s.Dirty);
        s.SetRuleProviderGroup(0, "admins "); Assert.True(s.Dirty); Assert.Equal("admins ", s.Draft!.Rules[0].ProviderGroupId);
        s.SetRuleProviderGroup(0, "ADMINS"); await s.SaveAsync();
        using var doc = h.PutDocument();
        Assert.Equal("ADMINS", doc.RootElement.GetProperty("rules")[0].GetProperty("provider_group_id").GetString());
    }

    // ── Turning the rules off, and what locks the switch ──

    [Fact]
    public async Task TurningTheRulesOffNeedsAConfirmationAndSendsEnabledFalse()
    {
        using var h = new Harness();
        await h.Open(); var s = h.Section;
        Assert.False(s.NeedsTurnOffConfirmation);
        Assert.True(s.SetEnabled(false)); Assert.True(s.NeedsTurnOffConfirmation); Assert.True(s.CanSave);
        Assert.Contains("4 accounts move to Everyone now", AdminSignInGroupMappingRules.TurnOffDescription(s.Mapping!, s.Draft!, s.Groups));
        await s.SaveAsync();
        using var doc = h.PutDocument(); Assert.False(doc.RootElement.GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public async Task TheSwitchIsLockedWhileTheProviderIsOffAndWhileAccountsAreMovingToTheFallback()
    {
        using var off = new Harness { MappingBody = MappingJson(state: "off", active: false, rules: "[]") };
        await off.Open();
        Assert.False(off.Section.SetEnabled(true)); Assert.Equal(AdminGroupMappingEnabledStatus.ProviderOff, AdminSignInGroupMappingRules.EnabledStatus(off.Section.Mapping!, off.Section.Draft!));
        using var releasing = new Harness { MappingBody = MappingJson(state: "releasing") };
        await releasing.Open();
        Assert.False(releasing.Section.SetEnabled(false)); Assert.Equal(AdminGroupMappingEnabledStatus.Releasing, AdminSignInGroupMappingRules.EnabledStatus(releasing.Section.Mapping!, releasing.Section.Draft!));
        using var idle = new Harness { MappingBody = MappingJson(state: "off", active: true, rules: "[]") };
        await idle.Open();
        Assert.True(idle.Section.SetEnabled(true)); Assert.False(idle.Section.NeedsTurnOffConfirmation);
    }

    [Fact]
    public async Task AChangedSourceIsNoticedAndUsingTheNewOneIsPartOfTheDraft()
    {
        using var h = new Harness { MappingBody = MappingJson(source: "groups", current: "roles") };
        await h.Open(); var s = h.Section;
        Assert.True(AdminSignInGroupMappingRules.SourceChanged(s.Mapping!, s.Draft!));
        Assert.True(s.UseNewSource()); Assert.False(AdminSignInGroupMappingRules.SourceChanged(s.Mapping!, s.Draft!)); Assert.True(s.CanSave);
        await s.SaveAsync();
        using var doc = h.PutDocument(); Assert.Equal("roles", doc.RootElement.GetProperty("source").GetString());
    }

    [Fact]
    public async Task ARulesetWrittenBeforeAnyGroupWasSeenSendsTheCurrentSource()
    {
        using var h = new Harness { MappingBody = MappingJson(source: "", current: "groups", rules: "[]", seen: "[]") };
        await h.Open(); var s = h.Section;
        Assert.False(AdminSignInGroupMappingRules.SourceChanged(s.Mapping!, s.Draft!));
        s.AddRule(); s.SetRuleProviderGroup(0, "g"); s.SetRuleAccessGroup(0, "3"); await s.SaveAsync();
        using var doc = h.PutDocument(); Assert.Equal("groups", doc.RootElement.GetProperty("source").GetString());
    }

    // ── Accounts an administrator keeps ──

    [Fact]
    public async Task TheAccountListReadsFiftyAtATimeAndListsNobodyTwice()
    {
        var pages = new List<string>();
        using var h = new Harness();
        h.Accounts = query =>
        {
            pages.Add(query);
            return query.Contains("cursor=c1") ? AdminMonitorKit.Json(AccountsJson(new[] { 50, 51, 52 }, null)) : AdminMonitorKit.Json(AccountsJson(Enumerable.Range(1, 50), "c1"));
        };
        await h.Open();
        var list = h.Section.CreateAccountList()!;
        await list.LoadNextAsync(); Assert.True(list.Loaded); Assert.True(list.HasMore); Assert.Equal(50, list.Items.Count);
        await list.LoadNextAsync(); Assert.False(list.HasMore); Assert.Equal(52, list.Items.Count); Assert.Equal(52, list.Items.Select(a => a.Id).Distinct().Count());
        Assert.All(pages, p => { Assert.Contains("limit=50", p); Assert.Contains("pinned=true", p); });
        Assert.Contains("cursor=c1", pages[1]);
        await list.LoadNextAsync(); Assert.Equal(2, pages.Count);
    }

    [Fact]
    public async Task ACursorTheServerRepeatsIsABrokenList()
    {
        using var h = new Harness();
        h.Accounts = query => AdminMonitorKit.Json(AccountsJson(query.Contains("cursor=") ? new[] { 60, 61 } : new[] { 1, 2 }, "c1"));
        await h.Open();
        var list = h.Section.CreateAccountList()!;
        await list.LoadNextAsync(); await list.LoadNextAsync();
        Assert.True(list.Failed); Assert.False(list.Loaded);
    }

    [Fact]
    public async Task TheAccountListStopsGrowingAtItsBound()
    {
        var next = 0;
        using var h = new Harness();
        h.Accounts = _ => { var from = next; next += 50; return AdminMonitorKit.Json(AccountsJson(Enumerable.Range(from + 1, 50), "c" + next)); };
        await h.Open();
        var list = h.Section.CreateAccountList()!;
        for (var i = 0; i < 40 && list.HasMore || i == 0; i++) await list.LoadNextAsync();
        Assert.Equal(AdminSignInGroupMappingRules.MaxListedAccounts, list.Items.Count); Assert.False(list.HasMore);
    }

    [Fact]
    public async Task HandingAccountsOverPostsTheChosenIdsOnceAndReadsTheRulesAgain()
    {
        using var h = new Harness();
        await h.Open();
        var list = h.Section.CreateAccountList()!;
        await list.LoadNextAsync();
        Assert.Null(await list.AdoptAsync(["2", "1"]));
        Assert.Equal("""{"user_ids":["2","1"]}""", Assert.Single(h.Adopts));
        Assert.Contains("POST " + Root + "/adopt", h.Requests);
        Assert.Equal(2, h.Requests.Count(r => r == "GET " + Root));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AProviderSwitchInvalidatesTheAccountListEvenAfterSwitchingBack(bool switchBack)
    {
        using var h = new Harness();
        h.Accounts = _ => AdminMonitorKit.Json(AccountsJson([1], "c1"));
        await h.Open();
        var owner = h.Controller.Owner!;
        var original = Assert.Single(h.Controller.Providers);
        var list = h.Section.CreateAccountList()!;
        await list.LoadNextAsync();
        Assert.Equal("1", Assert.Single(list.Items).Id);
        Assert.True(list.HasMore);

        var other = new AdminSignInProvider { Id = "4", Capabilities = original.Capabilities, AuthBindings = original.AuthBindings };
        await h.Section.RefreshAsync(owner, [other]);
        Assert.Equal("4", h.Section.Provider?.Id);
        Assert.Equal(AdminGroupMappingPhase.Ready, h.Section.Phase);
        if (switchBack) await h.Section.RefreshAsync(owner, [original]);
        Assert.Equal(switchBack ? "3" : "4", h.Section.Provider?.Id);
        Assert.False(list.IsCurrent);

        var requests = h.Requests;
        await list.LoadNextAsync();
        Assert.Equal("This account list is out of date. Close it and choose accounts again.", await list.AdoptAsync(["1"]));
        Assert.Equal(requests, h.Requests);
    }

    [Fact]
    public async Task AFailedHandOverSaysWhyOnceAndIsNotRepeated()
    {
        using var h = new Harness { AdoptStatus = 409, AdoptBody = """{"type":"https://siloserver.org/docs/api/v2/problems/conflict","status":409,"detail":"The rules are being turned off."}""" };
        await h.Open();
        Assert.Equal("The rules are being turned off.", await h.Section.CreateAccountList()!.AdoptAsync(["1"]));
        Assert.Single(h.Adopts);
        using var other = new Harness { AdoptStatus = 400, AdoptBody = "{}" };
        await other.Open();
        Assert.Equal("Couldn’t hand over the accounts.", await other.Section.CreateAccountList()!.AdoptAsync(["1"]));
    }

    [Fact]
    public async Task NothingIsSentWithoutAccountsOrWithMoreThanTheSchemaAllows()
    {
        using var h = new Harness();
        await h.Open();
        var list = h.Section.CreateAccountList()!;
        Assert.Equal("Couldn’t hand over the accounts.", await list.AdoptAsync([]));
        Assert.Equal("Couldn’t hand over the accounts.", await list.AdoptAsync(Enumerable.Range(1, AdminSignInGroupMappingRules.MaxAdoptedAtOnce + 1).Select(i => i.ToString()).ToArray()));
        Assert.Empty(h.Adopts);
    }

    // ── The pure rules ──

    private static AdminGroupMapping Sample(string state = "on", bool active = true, string source = "groups", string current = "groups") => new()
    {
        Supported = true, ProviderActive = active, State = state, FallbackAccessGroupId = "2", Source = source, CurrentSource = current, ManagedAccounts = 3, PinnedAccounts = 1,
        Rules = [new() { ProviderGroupId = "admins", ProviderGroupName = "Admins", AccessGroupId = "3" }],
        SeenGroups = [new() { Id = "admins", Name = "Admins", Accounts = 4 }, new() { Id = "ops-team", Name = "Operations", Accounts = 1 }, new() { Id = "same", Name = "same", Accounts = 2 }],
    };

    [Fact]
    public void ADraftStartsFromTheReadAndComparesOnlyWhatASaveSends()
    {
        var mapping = Sample(); var a = AdminSignInGroupMappingRules.DraftOf(mapping); var b = AdminSignInGroupMappingRules.Copy(a);
        Assert.True(a.Enabled); Assert.Equal("2", a.Fallback); Assert.Equal("Admins", a.Rules[0].ProviderGroupName); Assert.Equal(a.Rules[0].Key, b.Rules[0].Key);
        Assert.True(AdminSignInGroupMappingRules.SameDraft(a, b));
        b.Rules[0].ProviderGroupName = "Renamed"; Assert.True(AdminSignInGroupMappingRules.SameDraft(a, b));
        b.Rules[0].ProviderGroupId = "Admins"; Assert.False(AdminSignInGroupMappingRules.SameDraft(a, b));
        b = AdminSignInGroupMappingRules.Copy(a); b.Source = "roles"; Assert.False(AdminSignInGroupMappingRules.SameDraft(a, b));
        b = AdminSignInGroupMappingRules.Copy(a); b.Rules.Add(AdminSignInGroupMappingRules.NewRule()); Assert.False(AdminSignInGroupMappingRules.SameDraft(a, b));
        Assert.NotEqual(AdminSignInGroupMappingRules.NewRule().Key, AdminSignInGroupMappingRules.NewRule().Key);
        Assert.False(AdminSignInGroupMappingRules.DraftOf(Sample(state: "releasing")).Enabled);
    }

    [Fact]
    public void ABodyTrimsTheGroupIdKeepsTheNameAndFallsBackToTheSeenNameAndTheCurrentSource()
    {
        var mapping = Sample(source: "", current: "claims");
        var draft = AdminSignInGroupMappingRules.DraftOf(mapping);
        draft.Rules.Add(new() { Key = 90, ProviderGroupId = "﻿ ops-team\n", AccessGroupId = "2" });
        draft.Rules.Add(new() { Key = 91, ProviderGroupId = "typed-only", ProviderGroupName = "", AccessGroupId = "2" });
        var body = JsonSerializer.Serialize(AdminSignInGroupMappingRules.Body(mapping, draft));
        using var doc = JsonDocument.Parse(body); var rules = doc.RootElement.GetProperty("rules").EnumerateArray().ToArray();
        Assert.Equal("claims", doc.RootElement.GetProperty("source").GetString());
        Assert.Equal("Admins", rules[0].GetProperty("provider_group_name").GetString());
        Assert.Equal("ops-team", rules[1].GetProperty("provider_group_id").GetString()); Assert.Equal("Operations", rules[1].GetProperty("provider_group_name").GetString());
        Assert.Equal("typed-only", rules[2].GetProperty("provider_group_id").GetString()); Assert.Equal("", rules[2].GetProperty("provider_group_name").GetString());
        Assert.False(rules[0].TryGetProperty("Key", out _)); Assert.False(rules[0].TryGetProperty("key", out _));
    }

    [Fact]
    public void JsTrimIsJavaScriptsTrim()
    {
        Assert.Equal("a b", AdminSignInGroupMappingRules.JsTrim(Chars(9, 10, 11, 12, 13, 32, 0xA0, 0x1680, 0x2000, 0x200A, 0x2028, 0x2029, 0x202F, 0x205F, 0x3000, 0xFEFF) + "a b" + Chars(0xFEFF, 0x3000, 32)));
        Assert.Equal("\u0085a\u0085", AdminSignInGroupMappingRules.JsTrim("\u0085a\u0085")); Assert.Equal("a​b", AdminSignInGroupMappingRules.JsTrim("a​b"));
        Assert.Equal("", AdminSignInGroupMappingRules.JsTrim("   ")); Assert.Equal("", AdminSignInGroupMappingRules.JsTrim(""));
        Assert.Equal("Admins", AdminSignInGroupMappingRules.JsTrim("Admins"));
    }

    [Fact]
    public void ADraftIsIncompleteWithoutAFallbackAProviderGroupOrAnAccessGroup()
    {
        var draft = AdminSignInGroupMappingRules.DraftOf(Sample());
        Assert.False(AdminSignInGroupMappingRules.Incomplete(draft));
        draft.Fallback = ""; Assert.True(AdminSignInGroupMappingRules.Incomplete(draft)); draft.Fallback = "2";
        draft.Rules[0].ProviderGroupId = "  "; Assert.True(AdminSignInGroupMappingRules.Incomplete(draft)); draft.Rules[0].ProviderGroupId = "admins";
        draft.Rules[0].AccessGroupId = ""; Assert.True(AdminSignInGroupMappingRules.Incomplete(draft));
    }

    [Fact]
    public void ASwitchTurnedOffFromOnIsTheOnlyTurningOff()
    {
        var on = Sample(); var draft = AdminSignInGroupMappingRules.DraftOf(on);
        Assert.False(AdminSignInGroupMappingRules.TurningOff(on, draft)); draft.Enabled = false; Assert.True(AdminSignInGroupMappingRules.TurningOff(on, draft));
        var off = Sample(state: "off"); var offDraft = AdminSignInGroupMappingRules.DraftOf(off); Assert.False(AdminSignInGroupMappingRules.TurningOff(off, offDraft));
        Assert.False(AdminSignInGroupMappingRules.EnabledSwitchLocked(on, AdminSignInGroupMappingRules.DraftOf(on)));
        Assert.True(AdminSignInGroupMappingRules.EnabledSwitchLocked(Sample(state: "off", active: false), AdminSignInGroupMappingRules.DraftOf(Sample(state: "off", active: false))));
        // A provider turned off while the rules are still on can still have the rules turned off.
        var stranded = Sample(active: false); Assert.False(AdminSignInGroupMappingRules.EnabledSwitchLocked(stranded, AdminSignInGroupMappingRules.DraftOf(stranded)));
    }

    [Fact]
    public void ASuggestionMatchesTheIdOrTheNameIgnoringCaseAndShowsTheCount()
    {
        var mapping = Sample();
        Assert.Equal(3, AdminSignInGroupMappingRules.Suggestions(mapping, "").Count);
        Assert.Equal(["ops-team"], AdminSignInGroupMappingRules.Suggestions(mapping, "OPS").Select(s => s.Id)); Assert.Equal(["ops-team"], AdminSignInGroupMappingRules.Suggestions(mapping, "operat").Select(s => s.Id));
        Assert.Empty(AdminSignInGroupMappingRules.Suggestions(mapping, "nothing")); Assert.Single(AdminSignInGroupMappingRules.Suggestions(mapping, "", 1));
        var all = AdminSignInGroupMappingRules.Suggestions(mapping, "");
        Assert.Equal("Admins · 4 accounts\nadmins", all[0].Label); Assert.Equal("Operations · 1 account\nops-team", all[1].Label); Assert.Equal("same · 2 accounts", all[2].Label);
    }

    [Fact]
    public void AnAccountLineNamesWhatItHasAndWhatTheRulesGive()
    {
        IReadOnlyList<AdminSignInAccessGroup> groups = [new() { Id = "2", Name = "Everyone" }, new() { Id = "3", Name = "Staff" }];
        var account = new AdminGroupMappingAccount { Id = "1", Username = "u", AccessGroupId = "3", ExpectedAccessGroupId = "2", Reason = "pinned" };
        Assert.Equal("Now Staff · rules give Everyone", AdminSignInGroupMappingRules.AccountLine(account, groups));
        account.AccessGroupId = null; account.ExpectedAccessGroupId = "9";
        Assert.Equal("Now no group · rules give not known yet", AdminSignInGroupMappingRules.AccountLine(account, groups));
        Assert.Equal("No groups reported yet", AdminSignInGroupMappingRules.ProviderGroupsText(account));
        account.Groups = []; Assert.Equal("In no groups", AdminSignInGroupMappingRules.ProviderGroupsText(account));
        account.Groups = [new() { Id = "a", Name = "Admins" }, new() { Id = "b", Name = "" }]; Assert.Equal("Admins, b", AdminSignInGroupMappingRules.ProviderGroupsText(account));
        Assert.Equal("1 account moves to Everyone now.", AdminSignInGroupMappingRules.TurnOffDescription(new() { ManagedAccounts = 1 }, new() { Fallback = "2" }, groups)[..32]);
    }

    [Fact]
    public void TheMessageForAFailureIsTheServersWhereItExplainsItselfElseThePagesOwn()
    {
        const string fallback = "Couldn’t save the group rules.";
        Assert.Equal("Changed.", AdminSignInGroupMappingRules.ErrorText(new AdminAccessException("conflict", 409, serverText: "Changed."), fallback));
        Assert.Equal("Changed.", AdminSignInGroupMappingRules.ErrorText(new AdminAccessException("request_failed", 412, serverText: "Changed."), fallback));
        Assert.Equal("Bad value.", AdminSignInGroupMappingRules.ErrorText(new AdminAccessException("validation_failed", 422, serverText: "Bad value."), fallback));
        Assert.Equal("Send the current version.", AdminSignInGroupMappingRules.ErrorText(new AdminAccessException("request_failed", 428, serverText: "Send the current version."), fallback));
        var noText = new AdminAccessException("conflict", 409);
        Assert.Equal(noText.Message, AdminSignInGroupMappingRules.ErrorText(noText, fallback));
        var down = new AdminAccessException("request_failed", 500, uncertain: true, serverText: "ignored");
        Assert.Equal(down.Message, AdminSignInGroupMappingRules.ErrorText(down, fallback));
        Assert.Equal(fallback, AdminSignInGroupMappingRules.ErrorText(new AdminAccessException("request_failed", 400), fallback));
        Assert.Equal(fallback, AdminSignInGroupMappingRules.ErrorText(new InvalidOperationException("never shown"), fallback));
        Assert.Equal(new AdminAccessException("permission_denied", 403).Message, AdminSignInGroupMappingRules.ErrorText(new AdminAccessException("permission_denied", 403), fallback));
    }

    [Fact]
    public void AMappingThatBreaksTheSchemaIsRefusedAsAWhole()
    {
        Assert.Throws<AdminAccessException>(() => AdminSignInGroupMappingRules.Validate(Sample(state: "paused")));
        var negative = Sample(); negative.ManagedAccounts = -1; Assert.Throws<AdminAccessException>(() => AdminSignInGroupMappingRules.Validate(negative));
        var empty = Sample(); empty.Rules[0].ProviderGroupId = ""; Assert.Throws<AdminAccessException>(() => AdminSignInGroupMappingRules.Validate(empty));
        var noAccess = Sample(); noAccess.Rules[0].AccessGroupId = ""; Assert.Throws<AdminAccessException>(() => AdminSignInGroupMappingRules.Validate(noAccess));
        AdminSignInGroupMappingRules.Validate(Sample());
        Assert.Throws<AdminAccessException>(() => AdminSignInGroupMappingRules.Validate(new AdminGroupMappingAccount { Id = "1", Username = new string('x', 2000), Reason = "" }));
    }
}
