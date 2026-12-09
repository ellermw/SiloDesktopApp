using System.Net;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using R = SiloPlayer.Core.Services.Admin.AdminDirectConnectionsRules;

namespace SiloPlayer.Tests;

/// <summary>
/// The Direct connections section's state owner (official <c>DirectConnectionsSection.tsx</c>, <c>useSettingsForm</c> and
/// <c>directConnections.ts</c>): when the section exists, what is requested and when, request-order rules, Run check outcomes and
/// the batched save. Synthetic hosts only.
/// </summary>
public sealed class AdminDirectConnectionsControllerTests
{
    private const string StatusRead = "GET /api/v2/admin/direct-connections/status";
    private const string StatusRefresh = "GET /api/v2/admin/direct-connections/status?refresh=true";
    private const string PeersRead = "GET /api/v2/admin/direct-connections/peers";

    private static string StatusJson(string directState = "on", string checkedAt = "2026-11-22T10:00:00.000Z") => $$"""
        {"enabled":true,"hosts":[{"host":{"id":"api","name":"API","role":"api"},"checked_at":"{{checkedAt}}",
         "features":[{"feature":"direct","kind":"local","state":"{{directState}}"}],"knobs":[]}]}
        """;

    private sealed class Harness : IDisposable
    {
        internal readonly AdminMonitorKit Kit = AdminMonitorKit.Create();
        internal readonly AdminMonitorAuthority Authority;
        internal readonly AdminServerSettingsApi Settings;
        internal readonly AdminServerSettingsStore Store;
        internal readonly DashboardManualTime Time = new();
        internal readonly AdminDirectConnectionsController Controller;
        internal string Enabled = "true", Port = "true", Stun = "stun.fixture.invalid:3478";
        internal string? Effective;
        internal string Sensitive = """{"configured":[],"managed_by_env":[],"managed_by_env_vars":{}}""";
        internal HttpStatusCode SettingsStatus = HttpStatusCode.OK;
        internal Func<HttpRequestMessage, Task<HttpResponseMessage>>? Status, Put;
        internal Func<HttpResponseMessage>? Peers;
        /// <summary>Answers a peers request from what it asked (the query), ahead of <see cref="Peers"/>.</summary>
        internal Func<HttpRequestMessage, HttpResponseMessage>? PeersFor;
        internal bool Defer;
        internal readonly List<string> Puts = [];

        internal Harness()
        {
            Authority = new AdminMonitorAuthority(Kit.Client, Kit.Auth);
            Settings = new AdminServerSettingsApi(Kit.Client);
            Store = new AdminServerSettingsStore(Settings, Authority, R.Keys, R.Secrets);
            Controller = new AdminDirectConnectionsController(Settings, Store, new AdminDirectConnectionsApi(Kit.Client), Authority, Time, () => Defer);
            Kit.Http.Respond = async (request, _) =>
            {
                var path = request.RequestUri!.AbsolutePath;
                if (path.EndsWith("/direct-connections/status")) return Status != null ? await Status(request) : AdminMonitorKit.Json(StatusJson());
                if (path.EndsWith("/direct-connections/peers"))
                    return PeersFor?.Invoke(request) ?? Peers?.Invoke() ?? AdminMonitorKit.Json("""{"items":[]}""");
                if (request.Method == HttpMethod.Put)
                {
                    var body = await request.Content!.ReadAsStringAsync();
                    lock (Puts) Puts.Add(body + " | If-Match " + request.Headers.IfMatch);
                    return Put != null ? await Put(request) : Saved(body);
                }
                var response = path.EndsWith("effective") ? AdminMonitorKit.Json(Effective ?? $$"""
                        {"direct_connections.enabled":"{{Enabled}}","direct_connections.port_mapping":"{{Port}}","direct_connections.stun_servers":"{{Stun}}","branding.server_name":"Other page"}
                        """, SettingsStatus)
                    : path.EndsWith("sensitive-status") ? AdminMonitorKit.Json(Sensitive)
                    : AdminMonitorKit.Json("""{"keys":[],"prefixes":[]}""");
                response.Headers.ETag = new("\"one\"");
                return response;
            };
        }

        internal int Count(string request) => Kit.Http.Requests.Count(r => r == request);
        /// <summary>Every peers request so far, with its query, in the order it was made.</summary>
        internal string[] PeerRequests => Kit.Http.Requests.Where(r => r.StartsWith(PeersRead, StringComparison.Ordinal)).ToArray();
        internal int Writes => Puts.Count;
        public void Dispose() { Controller.Dispose(); Store.Dispose(); Authority.Dispose(); Kit.Dispose(); }
    }

    /// <summary>Echoes the submitted values back as the canonical ones, as the server does.</summary>
    private static HttpResponseMessage Saved(string requestBody)
    {
        using var document = JsonDocument.Parse(requestBody);
        var values = document.RootElement.GetProperty("values").GetRawText();
        var response = AdminMonitorKit.Json($$"""{"values":{{values}},"restart_required":false}""");
        response.Headers.ETag = new("\"two\"");
        return response;
    }

    private static HttpResponseMessage Problem(HttpStatusCode status, string type, string? detail = null) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(new { type = "https://siloserver.org/docs/api/v2/problems/" + type, title = "Problem", status = (int)status, detail }), System.Text.Encoding.UTF8, "application/problem+json") };

    private static async Task Until(Func<bool> condition, string label)
    {
        for (var i = 0; i < 600 && !condition(); i++) await Task.Delay(5);
        Assert.True(condition(), "Timed out: " + label);
    }

    private static async Task<Harness> OpenedAsync(bool active = true, Action<Harness>? configure = null)
    {
        var h = new Harness();
        configure?.Invoke(h);
        h.Controller.SetActive(active);
        await h.Controller.OpenAsync();
        return h;
    }

    // ── when the section exists ──────────────────────────

    [Fact]
    public async Task ASectionSavedOffReadsAndPollsTheStatusButNeverTheDevicesOrRunCheck()
    {
        using var h = await OpenedAsync(configure: h => h.Enabled = "false");
        Assert.True(h.Controller.State.Loaded);
        Assert.True(h.Controller.State.SectionVisible);
        Assert.True(h.Controller.State.StatusVisible, "the UDP port tile and the addresses read the status whether or not it is on");
        Assert.False(h.Controller.State.DiagnosticsVisible);
        Assert.False(h.Controller.State.PeersVisible);
        Assert.True(h.Controller.IsPolling);
        await Until(() => h.Controller.State.Status != null, "status read while saved off");
        Assert.Equal(1, h.Count(StatusRead));
        h.Time.Advance(TimeSpan.FromSeconds(15));
        await Until(() => h.Count(StatusRead) == 2, "status poll while saved off");
        Assert.Equal(0, h.Count(StatusRefresh));
        Assert.Empty(h.PeerRequests);
        Assert.Null(h.Controller.State.Peers);
        Assert.Null(h.Controller.State.PeersCount);
        await h.Controller.RunCheckAsync();
        Assert.Equal(0, h.Count(StatusRefresh));
    }

    [Fact]
    public async Task EffectiveSettingsWithoutTheEnableKeyHideTheSectionAndPreventWrites()
    {
        using var h = await OpenedAsync(configure: h => h.Effective = """{"branding.server_name":"Older server"}""");
        Assert.True(h.Controller.State.Loaded);
        Assert.False(h.Controller.State.SectionVisible);
        Assert.False(h.Controller.State.DiagnosticsVisible);
        Assert.False(h.Controller.State.PeersVisible);
        Assert.False(h.Controller.IsPolling);
        Assert.False(h.Controller.SetEnabled(true));
        Assert.False(h.Controller.SetPortMapping(true));
        Assert.Empty(h.Controller.State.DirtyKeys);
        Assert.False(h.Controller.State.CanSave);
        await h.Controller.SaveAsync();
        Assert.Equal(0, h.Writes);
        Assert.Equal(0, h.Count(StatusRead));
        Assert.Equal(0, h.Count(PeersRead));
    }

    [Fact]
    public async Task StagedSettingsKeepTheirDraftButDoNotStartTheDevicesOrChecksWhileSavedOff()
    {
        using var h = await OpenedAsync(configure: h => h.Enabled = "false");
        Assert.True(h.Controller.SetPortMapping(false));
        Assert.True(h.Controller.State.SectionVisible);
        Assert.True(R.AdvancedForcedOpen(h.Controller.State.DirtyKeys));
        Assert.True(h.Controller.SetEnabled(true));
        Assert.False(h.Controller.State.DiagnosticsVisible);
        h.Controller.Discard();
        Assert.True(h.Controller.State.SectionVisible);
        Assert.Empty(h.Controller.State.DirtyKeys);
        h.Time.Advance(TimeSpan.FromSeconds(30));
        await Task.Delay(50);
        Assert.Equal(0, h.Count(PeersRead));
        Assert.Equal(0, h.Count(StatusRefresh));
    }

    [Fact]
    public async Task ASavedOnSectionReadsOnceOnOpenWithNoQueryAndNoBody()
    {
        using var h = await OpenedAsync();
        await Until(() => h.Controller.State.Status != null && h.Controller.State.Peers != null, "status and peers read");
        Assert.True(h.Controller.State.SectionVisible);
        Assert.Equal(1, h.Count(StatusRead));
        Assert.Equal(0, h.Count(StatusRefresh));
        Assert.Equal(1, h.Count(PeersRead));
        Assert.Empty(h.Controller.State.Peers!);
        Assert.Equal("on", h.Controller.State.Status!.Hosts.Single().Features.Single().State);
        Assert.All(h.Kit.Http.Bodies, body => Assert.Equal("", body));
    }

    [Fact]
    public async Task SavingOffKeepsTheSectionAndTheStatusButStopsTheDevicesAndTheCheck()
    {
        using var h = await OpenedAsync();
        await Until(() => h.Controller.State.Status != null && h.Controller.State.Peers != null, "status and peers read");
        Assert.True(h.Controller.SetEnabled(false));
        Assert.True(h.Controller.State.DiagnosticsVisible, "diagnostics follow the saved value");
        await h.Controller.SaveAsync();
        Assert.Equal(["{\"values\":{\"direct_connections.enabled\":\"false\"}} | If-Match \"one\""], h.Puts);
        Assert.True(h.Controller.State.SectionVisible);
        Assert.False(h.Controller.State.DiagnosticsVisible);
        Assert.True(h.Controller.State.StatusVisible);
        Assert.True(h.Controller.IsPolling);
        Assert.NotNull(h.Controller.State.Status);
        Assert.Null(h.Controller.State.Peers);
        Assert.Null(h.Controller.State.PeersCount);
        var reads = h.Count(StatusRead);
        var peerReads = h.Count(PeersRead);
        h.Time.Advance(TimeSpan.FromSeconds(15));
        await Until(() => h.Count(StatusRead) > reads, "the status keeps polling");
        Assert.Equal(peerReads, h.Count(PeersRead));
    }

    [Fact]
    public async Task AFailedSettingsReadIsVisibleAndAReloadRecovers()
    {
        using var h = await OpenedAsync(configure: h => h.SettingsStatus = HttpStatusCode.ServiceUnavailable);
        Assert.False(h.Controller.State.Loaded);
        Assert.NotNull(h.Controller.State.LoadFailure);
        Assert.True(h.Controller.State.SectionVisible);
        Assert.False(h.Controller.SetEnabled(true));
        h.SettingsStatus = HttpStatusCode.OK;
        await h.Controller.ReloadAsync(false);
        Assert.Null(h.Controller.State.LoadFailure);
        Assert.True(h.Controller.State.SectionVisible);
        await Until(() => h.Controller.State.Status != null, "status read");
    }

    // ── polling ──────────────────────────────────────────

    [Fact]
    public async Task ItPollsEveryFifteenSecondsOnlyWhileActive()
    {
        using var h = await OpenedAsync();
        await Until(() => h.Controller.State.Status != null && h.Controller.State.Peers != null, "first reads");
        h.Time.Advance(TimeSpan.FromSeconds(14));
        await Task.Delay(30);
        Assert.Equal(1, h.Count(StatusRead));
        Assert.Equal(1, h.Count(PeersRead));
        h.Time.Advance(TimeSpan.FromSeconds(1));
        await Until(() => h.Count(StatusRead) == 2 && h.Count(PeersRead) == 2, "first poll");
        // The request is out; wait until its answer is applied, so activation sees a finished read.
        for (long seen = -1; seen != h.Controller.State.Revision;) { seen = h.Controller.State.Revision; await Task.Delay(120); }
        h.Controller.SetActive(false);
        Assert.False(h.Controller.IsPolling);
        h.Time.Advance(TimeSpan.FromSeconds(60));
        await Task.Delay(30);
        Assert.Equal(2, h.Count(StatusRead));
        Assert.Equal(2, h.Count(PeersRead));
        // Activation reads again only when the last read is a full interval old.
        h.Controller.SetActive(true);
        await Until(() => h.Count(StatusRead) == 3 && h.Count(PeersRead) == 3, "activation read");
        Assert.Equal(0, h.Count(StatusRefresh));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.MethodNotAllowed)]
    public async Task UnsupportedPeersStayHiddenAndOnlyStatusKeepsPollingUntilReopen(HttpStatusCode status)
    {
        using var h = await OpenedAsync(configure: h => h.Peers = () => status == HttpStatusCode.NotFound
            ? new HttpResponseMessage(status)
            : Problem(status, "method_not_allowed", "This route is not available."));
        await Until(() => h.Count(PeersRead) == 1 && !h.Controller.State.PeersVisible && h.Controller.State.Status != null,
            "unsupported peers with working status");
        Assert.True(h.Controller.State.DiagnosticsVisible);
        Assert.False(h.Controller.State.PeersLoading);
        Assert.Null(h.Controller.State.Peers);
        Assert.Null(h.Controller.State.PeersFailure);
        Assert.Null(h.Controller.State.PeersErrorDetail);

        // If queried again by a poll or on activation, peers would now succeed; only a new owner should try.
        h.Peers = null;
        h.Status = _ => Task.FromResult(AdminMonitorKit.Json(StatusJson("capped")));
        h.Time.Advance(TimeSpan.FromSeconds(15));
        await Until(() => h.Controller.State.Status?.Hosts.Single().Features.Single().State == "capped", "status still polls");
        h.Controller.SetActive(false);
        h.Time.Advance(TimeSpan.FromSeconds(15));
        h.Status = _ => Task.FromResult(AdminMonitorKit.Json(StatusJson("off")));
        h.Controller.SetActive(true);
        await Until(() => h.Controller.State.Status?.Hosts.Single().Features.Single().State == "off", "status refreshes on activation");
        Assert.False(h.Controller.State.PeersVisible);
        Assert.Equal(1, h.Count(PeersRead));

        await h.Controller.OpenAsync();
        await Until(() => h.Controller.State.Peers is not null, "new owner reads peers");
        Assert.True(h.Controller.State.PeersVisible);
        Assert.Equal(2, h.Count(PeersRead));
    }

    [Fact]
    public async Task PeerFailuresShowTheProblemDetailAndTheNextPollRecovers()
    {
        const string detail = "The direct connections service is temporarily unavailable.";
        using var h = await OpenedAsync(configure: h => h.Peers = () => Problem(HttpStatusCode.ServiceUnavailable, "dependency_unavailable", detail));
        await Until(() => h.Controller.State.PeersFailure != null, "peer failure");
        Assert.Null(h.Controller.State.Peers);
        Assert.False(h.Controller.State.PeersLoading);
        Assert.Equal(detail, h.Controller.State.PeersErrorDetail);
        h.Peers = null;
        h.Time.Advance(TimeSpan.FromSeconds(15));
        await Until(() => h.Controller.State.Peers != null, "successful peer poll");
        Assert.Null(h.Controller.State.PeersFailure);
        Assert.Null(h.Controller.State.PeersErrorDetail);
    }

    [Fact]
    public async Task APollIsSkippedWhilePlaybackStartKeepsTheNetwork()
    {
        using var h = await OpenedAsync();
        await Until(() => h.Controller.State.Status != null, "first read");
        h.Defer = true;
        h.Time.Advance(TimeSpan.FromSeconds(15));
        await Task.Delay(30);
        Assert.Equal(1, h.Count(StatusRead));
        h.Defer = false;
        h.Time.Advance(TimeSpan.FromSeconds(15));
        await Until(() => h.Count(StatusRead) == 2, "next tick");
    }

    [Fact]
    public async Task AFailedPollKeepsTheDataOnScreenAndKeepsPolling()
    {
        using var h = await OpenedAsync();
        await Until(() => h.Controller.State.Status != null, "first read");
        h.Status = _ => Task.FromResult(AdminMonitorKit.Json("""{"title":"down"}""", HttpStatusCode.ServiceUnavailable));
        h.Time.Advance(TimeSpan.FromSeconds(15));
        await Until(() => h.Controller.State.StatusFailure != null, "failed poll");
        Assert.NotNull(h.Controller.State.Status);
        Assert.False(h.Controller.State.StatusLoading);
        h.Status = null;
        h.Time.Advance(TimeSpan.FromSeconds(15));
        await Until(() => h.Controller.State.StatusFailure == null, "recovered poll");
        Assert.Equal(3, h.Count(StatusRead));
    }

    [Fact]
    public async Task AFailedFirstReadIsVisibleKeepsPollingAndHasAReachableRetry()
    {
        using var h = await OpenedAsync(configure: h => h.Status = _ => Task.FromResult(AdminMonitorKit.Json("{}", HttpStatusCode.ServiceUnavailable)));
        await Until(() => h.Controller.State.StatusFailure != null, "failed read");
        Assert.Null(h.Controller.State.Status);
        Assert.False(h.Controller.State.StatusLoading);
        h.Status = null;
        h.Controller.RetryStatus();
        await Until(() => h.Controller.State.Status != null, "retry");
        Assert.Null(h.Controller.State.StatusFailure);
        Assert.Equal(0, h.Count(StatusRefresh));
    }

    [Fact]
    public async Task APollThatStartedBeforeARunCheckResultWasPublishedIsDropped()
    {
        var oldPoll = new TaskCompletionSource<HttpResponseMessage>();
        var refresh = new TaskCompletionSource<HttpResponseMessage>();
        using var h = await OpenedAsync();
        await Until(() => h.Controller.State.Status != null, "first read");
        var reads = 0;
        h.Status = request =>
        {
            if (request.RequestUri!.Query.Contains("refresh")) return refresh.Task;
            return Interlocked.Increment(ref reads) == 1 ? oldPoll.Task : Task.FromResult(AdminMonitorKit.Json(StatusJson("on")));
        };
        var run = h.Controller.RunCheckAsync();
        // A poll that starts while the check runs asks before the check's result exists.
        h.Time.Advance(TimeSpan.FromSeconds(15));
        await Until(() => reads == 1, "poll started");
        refresh.SetResult(AdminMonitorKit.Json(StatusJson("capped", "2026-11-22T10:00:20.000Z")));
        await run;
        Assert.Equal("capped", h.Controller.State.Status!.Hosts.Single().Features.Single().State);
        // The poll answers last, with an older check time and a different state: request order says it is older than the cache.
        oldPoll.SetResult(AdminMonitorKit.Json(StatusJson("off", "2026-11-22T09:00:00.000Z")));
        await Task.Delay(80);
        Assert.Equal("capped", h.Controller.State.Status!.Hosts.Single().Features.Single().State);
        Assert.Equal(1, h.Count(StatusRefresh));
    }

    [Fact]
    public async Task APollInFlightWhenRunCheckStartsIsSupersededAndRaisesNothingLate()
    {
        var oldPoll = new TaskCompletionSource<HttpResponseMessage>();
        using var h = await OpenedAsync();
        await Until(() => h.Controller.State.Status != null, "first read");
        var reads = 0;
        h.Status = request => request.RequestUri!.Query.Contains("refresh") ? Task.FromResult(AdminMonitorKit.Json(StatusJson("capped")))
            : Interlocked.Increment(ref reads) == 1 ? oldPoll.Task : Task.FromResult(AdminMonitorKit.Json(StatusJson("on")));
        h.Time.Advance(TimeSpan.FromSeconds(15));
        await Until(() => reads == 1, "poll started");
        await h.Controller.RunCheckAsync();
        // Its late failure is not an error: it was superseded.
        oldPoll.SetResult(AdminMonitorKit.Json("{}", HttpStatusCode.InternalServerError));
        await Task.Delay(80);
        Assert.Null(h.Controller.State.StatusFailure);
        Assert.Equal("capped", h.Controller.State.Status!.Hosts.Single().Features.Single().State);
    }

    [Fact]
    public async Task APollResultWithAnOlderCheckTimeStillReplacesAnEarlierPollResult()
    {
        // Request order decides, not the server's clock: no refresh was published in between.
        using var h = await OpenedAsync();
        await Until(() => h.Controller.State.Status != null, "first read");
        h.Status = _ => Task.FromResult(AdminMonitorKit.Json(StatusJson("degraded", "2026-11-22T08:00:00.000Z")));
        h.Time.Advance(TimeSpan.FromSeconds(15));
        await Until(() => h.Controller.State.Status!.Hosts.Single().Features.Single().State == "degraded", "later poll");
    }

    // ── Run check ────────────────────────────────────────

    [Fact]
    public async Task RunCheckSendsOneRefreshAndTheResultReplacesTheStatus()
    {
        using var h = await OpenedAsync();
        await Until(() => h.Controller.State.Status != null, "first read");
        var gate = new TaskCompletionSource<HttpResponseMessage>();
        h.Status = request => request.RequestUri!.Query.Contains("refresh") ? gate.Task : Task.FromResult(AdminMonitorKit.Json(StatusJson("on")));
        var run = h.Controller.RunCheckAsync();
        Assert.True(h.Controller.State.Checking);
        gate.SetResult(AdminMonitorKit.Json(StatusJson("fallback")));
        await run;
        Assert.False(h.Controller.State.Checking);
        Assert.Equal("fallback", h.Controller.State.Status!.Hosts.Single().Features.Single().State);
        Assert.Equal(AdminDirectConnectionsCheckOutcome.None, h.Controller.State.CheckOutcome);
        Assert.Equal(1, h.Count(StatusRefresh));
    }

    [Fact]
    public async Task ASecondRunCheckCannotStartWhileOneIsRunning()
    {
        var gate = new TaskCompletionSource<HttpResponseMessage>();
        using var h = await OpenedAsync();
        await Until(() => h.Controller.State.Status != null, "first read");
        h.Status = request => request.RequestUri!.Query.Contains("refresh") ? gate.Task : Task.FromResult(AdminMonitorKit.Json(StatusJson()));
        var first = h.Controller.RunCheckAsync();
        await h.Controller.RunCheckAsync();
        gate.SetResult(AdminMonitorKit.Json(StatusJson("capped")));
        await first;
        Assert.Equal(1, h.Count(StatusRefresh));
    }

    [Fact]
    public async Task ARefusedRunCheckShowsTheServersDetailAndKeepsTheStatus()
    {
        using var h = await OpenedAsync();
        await Until(() => h.Controller.State.Status != null, "first read");
        h.Status = request => Task.FromResult(request.RequestUri!.Query.Contains("refresh")
            ? Problem(HttpStatusCode.Forbidden, "permission_denied", "Only the acting administrator may run this check.") : AdminMonitorKit.Json(StatusJson()));
        await h.Controller.RunCheckAsync();
        var state = h.Controller.State;
        Assert.Equal(AdminDirectConnectionsCheckOutcome.Refused, state.CheckOutcome);
        Assert.Equal("Only the acting administrator may run this check.", state.CheckDetail);
        Assert.Equal(AdminFailureKind.Forbidden, state.CheckFailure);
        Assert.NotNull(state.Status);
        Assert.False(state.Checking);
        Assert.Equal(1, h.Count(StatusRefresh));
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.RequestTimeout)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task AnUnknownRunCheckOutcomeIsNeverResentAndTheStateIsReadAgain(HttpStatusCode status)
    {
        using var h = await OpenedAsync();
        await Until(() => h.Controller.State.Status != null, "first read");
        h.Status = request => Task.FromResult(request.RequestUri!.Query.Contains("refresh")
            ? AdminMonitorKit.Json("""{"title":"timed out"}""", status) : AdminMonitorKit.Json(StatusJson("fallback")));
        await h.Controller.RunCheckAsync();
        Assert.Equal(AdminDirectConnectionsCheckOutcome.Unknown, h.Controller.State.CheckOutcome);
        await Until(() => h.Count(StatusRead) == 2, "re-read");
        await Until(() => h.Controller.State.Status!.Hosts.Single().Features.Single().State == "fallback", "re-read applied");
        Assert.Equal(1, h.Count(StatusRefresh));
        // A new check clears the old message.
        h.Status = _ => Task.FromResult(AdminMonitorKit.Json(StatusJson("on")));
        await h.Controller.RunCheckAsync();
        Assert.Equal(AdminDirectConnectionsCheckOutcome.None, h.Controller.State.CheckOutcome);
    }

    [Fact]
    public async Task AStaleRunCheckAnswerIsDiscardedWhenThePageDepartsOrTheSectionGoes()
    {
        var gate = new TaskCompletionSource<HttpResponseMessage>();
        using var h = await OpenedAsync();
        await Until(() => h.Controller.State.Status != null, "first read");
        h.Status = request => request.RequestUri!.Query.Contains("refresh") ? gate.Task : Task.FromResult(AdminMonitorKit.Json(StatusJson()));
        var run = h.Controller.RunCheckAsync();
        h.Controller.Suspend();
        gate.SetResult(AdminMonitorKit.Json(StatusJson("capped")));
        await run;
        Assert.Null(h.Controller.State.Status);
        Assert.False(h.Controller.State.Loaded);
        Assert.Equal(AdminDirectConnectionsCheckOutcome.None, h.Controller.State.CheckOutcome);
    }

    [Fact]
    public async Task ARunCheckAnswerAfterDisablingDirectConnectionsIsDiscarded()
    {
        var gate = new TaskCompletionSource<HttpResponseMessage>();
        using var h = await OpenedAsync();
        await Until(() => h.Controller.State.Status != null, "first read");
        h.Status = request => request.RequestUri!.Query.Contains("refresh") ? gate.Task : Task.FromResult(AdminMonitorKit.Json(StatusJson()));
        var run = h.Controller.RunCheckAsync();
        h.Controller.SetEnabled(false);
        await h.Controller.SaveAsync();
        gate.SetResult(AdminMonitorKit.Json(StatusJson("capped")));
        await run;
        Assert.True(h.Controller.State.SectionVisible);
        Assert.False(h.Controller.State.DiagnosticsVisible);
        Assert.NotEqual("capped", h.Controller.State.Status?.Hosts.Single().Features.Single().State);
        Assert.False(h.Controller.State.Checking);
    }

    // ── the batched settings form ────────────────────────

    [Fact]
    public async Task AnUntouchedFormSendsNothingAndTheDraftStartsFromTheRawSavedValues()
    {
        using var h = await OpenedAsync(configure: h => h.Stun = "STUN.Fixture.Invalid:3478, a:b");
        var state = h.Controller.State;
        Assert.Equal("STUN.Fixture.Invalid:3478, a:b", state.Values[R.StunServers]);
        Assert.Empty(state.DirtyKeys);
        Assert.False(state.CanSave);
        // A saved value that fails the client check stays in the field, is not checked and is not sent.
        Assert.True(state.Stun.IsValid);
        await h.Controller.SaveAsync();
        Assert.Equal(0, h.Writes);
    }

    [Fact]
    public async Task OnlyTheEditedKeysAreSentWithTheValidatorAndEditingBackUndoesTheEdit()
    {
        using var h = await OpenedAsync();
        h.Controller.SetPortMapping(false);
        Assert.Equal([R.PortMapping], h.Controller.State.DirtyKeys);
        h.Controller.SetPortMapping(true);
        Assert.Empty(h.Controller.State.DirtyKeys);
        h.Controller.SetPortMapping(false);
        h.Controller.SetStunServers("STUN.fixture.invalid:3478 , 192.0.2.1:19302");
        Assert.True(h.Controller.State.CanSave);
        await h.Controller.SaveAsync();
        var sent = JsonDocument.Parse(h.Puts.Single().Split(" | ")[0]).RootElement.GetProperty("values");
        Assert.Equal(["direct_connections.port_mapping", "direct_connections.stun_servers"], sent.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal("false", sent.GetProperty("direct_connections.port_mapping").GetString());
        Assert.Equal("STUN.fixture.invalid:3478 , 192.0.2.1:19302", sent.GetProperty("direct_connections.stun_servers").GetString());
        Assert.EndsWith("If-Match \"one\"", h.Puts.Single());
        Assert.Empty(h.Controller.State.DirtyKeys);
        Assert.Equal("false", h.Controller.State.PersistedValues[R.PortMapping]);
    }

    [Fact]
    public async Task TheAnnouncedEndpointsAreStagedAndSentAsTypedAndNeverBlockedByTheStunCheck()
    {
        using var h = await OpenedAsync();
        Assert.True(h.Controller.SetAnnouncedEndpoints(" 203.0.113.7:8094 , Home.Fixture.Invalid:8094 "));
        Assert.Equal([R.AnnouncedEndpoints], h.Controller.State.DirtyKeys);
        Assert.True(h.Controller.State.Stun.IsValid);
        Assert.True(h.Controller.State.CanSave);
        h.Controller.SetAnnouncedEndpoints("");
        Assert.Empty(h.Controller.State.DirtyKeys);
        h.Controller.SetAnnouncedEndpoints("203.0.113.7:8094");
        await h.Controller.SaveAsync();
        var sent = JsonDocument.Parse(h.Puts.Single().Split(" | ")[0]).RootElement.GetProperty("values");
        Assert.Equal(["direct_connections.announced_endpoints"], sent.EnumerateObject().Select(p => p.Name));
        Assert.Equal("203.0.113.7:8094", sent.GetProperty("direct_connections.announced_endpoints").GetString());
        Assert.Empty(h.Controller.State.DirtyKeys);
    }

    [Fact]
    public async Task AnInvalidStunDraftBlocksSaveWithTheServersMessageAndKeepsTheText()
    {
        using var h = await OpenedAsync();
        h.Controller.SetStunServers("stun.fixture.invalid");
        var state = h.Controller.State;
        Assert.False(state.Stun.IsValid);
        Assert.False(state.CanSave);
        Assert.Equal("stun.fixture.invalid", state.Values[R.StunServers]);
        await h.Controller.SaveAsync();
        Assert.Equal(0, h.Writes);
        h.Controller.SetStunServers("a:1,b:1,c:1,d:1,e:1,f:1,g:1,h:1,i:1");
        Assert.Equal(AdminStunProblem.TooMany, h.Controller.State.Stun.Problem);
        h.Controller.SetStunServers("stun.fixture.invalid:3478");
        Assert.True(h.Controller.State.Stun.IsValid);
        Assert.False(h.Controller.State.CanSave, "equal to the saved value: nothing to save");
    }

    [Fact]
    public async Task AnEmptiedStunListIsAStagedClearNotARemovedKey()
    {
        using var h = await OpenedAsync();
        h.Controller.SetStunServers("");
        Assert.Equal([R.StunServers], h.Controller.State.DirtyKeys);
        Assert.True(h.Controller.State.CanSave);
        await h.Controller.SaveAsync();
        Assert.StartsWith("{\"values\":{\"direct_connections.stun_servers\":\"\"}}", h.Puts.Single());
    }

    [Fact]
    public async Task ARefusedSaveShowsTheServersDetailKeepsTheDraftAndAllowsACorrectedRetry()
    {
        using var h = await OpenedAsync();
        h.Put = _ => Task.FromResult(Problem(HttpStatusCode.BadRequest, "validation_failed", "direct_connections.stun_servers requires host:port entries: address x: missing port in address"));
        h.Controller.SetStunServers("x:1234");
        await h.Controller.SaveAsync();
        var state = h.Controller.State;
        Assert.Equal("direct_connections.stun_servers requires host:port entries: address x: missing port in address", state.SaveDetail);
        Assert.Equal(AdminFailureKind.Validation, state.SaveFailure);
        Assert.False(state.OutcomeUnknown);
        Assert.Equal("x:1234", state.Values[R.StunServers]);
        Assert.Equal([R.StunServers], state.DirtyKeys);
        Assert.True(state.CanSave);
        h.Put = null;
        h.Controller.SetStunServers("stun2.fixture.invalid:3478");
        Assert.Null(h.Controller.State.SaveDetail);
        await h.Controller.SaveAsync();
        Assert.Empty(h.Controller.State.DirtyKeys);
        Assert.Equal(2, h.Writes);
    }

    [Fact]
    public async Task ATimedOutSaveIsAnUnknownOutcomeThatBlocksWritesUntilTheStateIsReadAgain()
    {
        using var h = await OpenedAsync();
        h.Put = _ => Task.FromResult(AdminMonitorKit.Json("{}", HttpStatusCode.GatewayTimeout));
        h.Controller.SetPortMapping(false);
        await h.Controller.SaveAsync();
        Assert.True(h.Controller.State.OutcomeUnknown);
        Assert.False(h.Controller.State.CanSave);
        Assert.Equal([R.PortMapping], h.Controller.State.DirtyKeys);
        await h.Controller.SaveAsync();
        Assert.Equal(1, h.Writes);
        h.Port = "false";
        await h.Controller.ReloadAsync(preserveDraft: true);
        Assert.False(h.Controller.State.OutcomeUnknown);
        // The draft survives the reload for review; the baseline now shows what the server holds.
        Assert.Equal([R.PortMapping], h.Controller.State.DirtyKeys);
        Assert.Equal("false", h.Controller.State.PersistedValues[R.PortMapping]);
        Assert.Equal(1, h.Writes);
    }

    [Fact]
    public async Task AStaleValidatorIsAConflictThatKeepsTheDraft()
    {
        using var h = await OpenedAsync();
        h.Put = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.PreconditionFailed) { Content = new StringContent("{}") });
        h.Controller.SetPortMapping(false);
        await h.Controller.SaveAsync();
        Assert.True(h.Controller.State.Conflict);
        Assert.False(h.Controller.State.CanSave);
        Assert.Equal([R.PortMapping], h.Controller.State.DirtyKeys);
    }

    [Fact]
    public async Task AKeyTheEnvironmentSetsIsNeverStagedOrSentAndShowsItsVariable()
    {
        using var h = await OpenedAsync(configure: h => h.Sensitive = """{"configured":[],"managed_by_env":["direct_connections.enabled"],"managed_by_env_vars":{"direct_connections.enabled":"SILO_FIXTURE_DIRECT"}}""");
        Assert.True(h.Controller.State.EnvManaged.IsManaged(R.Enabled));
        Assert.Equal("Set by SILO_FIXTURE_DIRECT in the server’s environment.", h.Controller.State.EnvManaged.Note(R.Enabled));
        Assert.False(h.Controller.SetEnabled(false));
        Assert.Empty(h.Controller.State.DirtyKeys);
        h.Controller.SetPortMapping(false);
        await h.Controller.SaveAsync();
        Assert.DoesNotContain("direct_connections.enabled", h.Puts.Single());
    }

    [Fact]
    public async Task AnEditsIsRefusedWhileASaveRunsAndAfterTheOwnerRetires()
    {
        var gate = new TaskCompletionSource<HttpResponseMessage>();
        using var h = await OpenedAsync();
        h.Put = _ => gate.Task;
        h.Controller.SetPortMapping(false);
        var save = h.Controller.SaveAsync();
        await Until(() => h.Controller.State.Saving, "saving");
        Assert.False(h.Controller.SetStunServers("stun2.fixture.invalid:3478"));
        gate.SetResult(Saved("""{"values":{"direct_connections.port_mapping":"false"}}"""));
        await save;
        h.Controller.Suspend();
        Assert.False(h.Controller.SetPortMapping(true));
    }

    [Fact]
    public async Task ReopeningNeverInheritsAnotherSessionsStatusOrDraft()
    {
        using var h = await OpenedAsync();
        await Until(() => h.Controller.State.Status != null, "first read");
        h.Controller.SetPortMapping(false);
        h.Controller.Suspend();
        Assert.Null(h.Controller.State.Status);
        Assert.Empty(h.Controller.State.DirtyKeys);
        await h.Controller.OpenAsync();
        Assert.Empty(h.Controller.State.DirtyKeys);
        await Until(() => h.Controller.State.Status != null, "read after reopening");
    }

    // ── connected devices: paging, search and old servers (official useAdminDirectConnectionPeers and its tests) ──

    private const int ServerPage = 50;
    private static string DeviceName(int number) => $"Device {number}";
    private static int[] Matching(int total, string? query) =>
        [.. Enumerable.Range(1, total).Where(number => string.IsNullOrEmpty(query) || DeviceName(number).Contains(query, StringComparison.OrdinalIgnoreCase))];

    private static string PeerJson(int number) => $$"""
        {"host":{"id":"api","role":"api","name":"API"},"user_id":"u{{number}}","username":"user{{number}}","device_id":"d{{number}}","device_name":"{{DeviceName(number)}}",
         "class":"direct","address_family":"ipv4","peer_endpoint":"192.0.2.{{number % 250}}:41641","local_port":8094,"connected_at":"2026-11-22T09:00:00Z"}
        """;

    private static HttpResponseMessage PeerPage(IEnumerable<int> devices, string? next, long total, bool engine = true)
    {
        var items = string.Join(",", devices.Select(PeerJson));
        var cursor = next == null ? "null" : "\"" + next + "\"";
        return AdminMonitorKit.Json("{\"items\":[" + items + "],\"page\":{\"next_cursor\":" + cursor + "},\"total\":" + total + ",\"engine_running\":" + (engine ? "true" : "false") + "}");
    }

    /// <summary>A server that pages <paramref name="total"/> devices 50 at a time (cursor "pN") and searches their names.</summary>
    private static Func<HttpRequestMessage, HttpResponseMessage> PagedServer(int total) => request =>
    {
        var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query);
        var matching = Matching(total, query["q"]);
        var cursor = query["cursor"];
        var page = cursor is { Length: > 1 } && cursor[0] == 'p' ? int.Parse(cursor[1..]) : 1;
        return PeerPage(matching.Skip((page - 1) * ServerPage).Take(ServerPage), page * ServerPage < matching.Length ? "p" + (page + 1) : null, matching.Length);
    };

    private static string[] SearchRequests(Harness h) => [.. h.PeerRequests.Where(request => request.Contains("q=", StringComparison.Ordinal))];

    private static async Task<Harness> OpenedWithDevicesAsync(int total)
    {
        var h = await OpenedAsync(configure: h => h.PeersFor = PagedServer(total));
        await Until(() => h.Controller.State.Peers != null, "first page of devices");
        return h;
    }

    [Fact]
    public async Task TheFirstPageIsReadWithNoQueryAndGivesTheCountTheRowsAndTheSearchField()
    {
        using var h = await OpenedWithDevicesAsync(120);
        var state = h.Controller.State;
        Assert.Equal([PeersRead], h.PeerRequests);
        Assert.Equal(50, state.Peers!.Count);
        Assert.Equal(120, state.PeersTotal);
        Assert.Equal(120, state.PeersCount);
        Assert.False(state.PeersCountLoading);
        Assert.True(state.PeersHasMore);
        Assert.True(state.PeersSearchVisible);
        Assert.Equal("", state.PeersSearch);
    }

    [Fact]
    public async Task AListThatFitsOnePageHasNeitherLoadMoreNorSearch()
    {
        using var h = await OpenedWithDevicesAsync(30);
        Assert.Equal(30, h.Controller.State.Peers!.Count);
        Assert.False(h.Controller.State.PeersHasMore);
        Assert.False(h.Controller.State.PeersSearchVisible);
        Assert.Equal(30, h.Controller.State.PeersCount);
    }

    [Fact]
    public async Task LoadMoreAddsTheNextPageWithItsCursorAndNeverReadsTheFirstPageAgain()
    {
        using var h = await OpenedWithDevicesAsync(120);
        h.Controller.LoadMorePeers();
        await Until(() => h.Controller.State.Peers!.Count == 100, "second page");
        Assert.Equal([PeersRead, PeersRead + "?limit=50&cursor=p2"], h.PeerRequests);
        Assert.True(h.Controller.State.PeersHasMore);
        Assert.Equal(["Device 1", "Device 51"], new[] { 0, 50 }.Select(index => h.Controller.State.Peers![index].DeviceName));
        h.Controller.LoadMorePeers();
        await Until(() => h.Controller.State.Peers!.Count == 120, "last page");
        Assert.False(h.Controller.State.PeersHasMore);
        Assert.Equal(PeersRead + "?limit=50&cursor=p3", h.PeerRequests.Last());
        // Load more is not offered at the end of the list, and asking anyway reads nothing.
        h.Controller.LoadMorePeers();
        await Task.Delay(50);
        Assert.Equal(3, h.PeerRequests.Length);
    }

    [Fact]
    public async Task ThePollReadsEveryLoadedPageInOrderAndStopsWhereTheListNowEnds()
    {
        using var h = await OpenedWithDevicesAsync(120);
        h.Controller.LoadMorePeers();
        await Until(() => h.Controller.State.Peers!.Count == 100, "second page");
        h.Time.Advance(TimeSpan.FromSeconds(15));
        await Until(() => h.PeerRequests.Length == 4, "a poll of both loaded pages");
        Assert.Equal([PeersRead, PeersRead + "?limit=50&cursor=p2"], h.PeerRequests[2..]);
        await Task.Delay(50);
        Assert.Equal(4, h.PeerRequests.Length);
        // A device left: the list now ends after the first page, and the poll stops there.
        h.PeersFor = PagedServer(40);
        h.Time.Advance(TimeSpan.FromSeconds(15));
        await Until(() => h.Controller.State.Peers!.Count == 40, "the list that shrank");
        Assert.False(h.Controller.State.PeersHasMore);
        Assert.Equal(5, h.PeerRequests.Length);
    }

    [Fact]
    public async Task AReplicaWithoutTheEngineNeverReplacesTheRowsOrEndsTheList()
    {
        using var h = await OpenedWithDevicesAsync(120);
        h.PeersFor = _ => PeerPage([], null, 0, engine: false);
        h.Time.Advance(TimeSpan.FromSeconds(15));
        await Until(() => h.PeerRequests.Length == 2, "poll answered without the engine");
        await Task.Delay(50);
        Assert.Equal(50, h.Controller.State.Peers!.Count);
        Assert.True(h.Controller.State.PeersHasMore);
        Assert.Equal(120, h.Controller.State.PeersCount);
        // Load more answered that way adds nothing and keeps the button.
        h.Controller.LoadMorePeers();
        await Until(() => h.PeerRequests.Length == 3, "load more answered without the engine");
        await Task.Delay(50);
        Assert.Equal(50, h.Controller.State.Peers!.Count);
        Assert.True(h.Controller.State.PeersHasMore);
        Assert.False(h.Controller.State.PeersLoadingMore);
    }

    [Fact]
    public async Task ASearchReadsItsOwnFirstPageAndShowsTheMatchesWhileTheCountLineStaysTheLiveOne()
    {
        using var h = await OpenedWithDevicesAsync(120);
        h.Controller.SetPeerSearch("  Device 7 ");
        await Until(() => h.Controller.State.PeersSearch == "Device 7" && h.Controller.State.Peers?.Count == Matching(120, "Device 7").Length, "search results");
        Assert.Equal([PeersRead + "?limit=50&q=Device%207"], SearchRequests(h));
        Assert.Equal(Matching(120, "Device 7").Length, h.Controller.State.PeersTotal);
        Assert.Equal(120, h.Controller.State.PeersCount);
        Assert.True(h.Controller.State.PeersSearchVisible);
        // A search does not poll; the live list does, and the search is left alone.
        h.Time.Advance(TimeSpan.FromSeconds(15));
        await Until(() => h.PeerRequests.Length == 3, "live poll");
        await Task.Delay(50);
        Assert.Single(SearchRequests(h));
        // An empty search returns to the live list at once, with no read of it.
        h.Controller.SetPeerSearch("");
        Assert.Equal("", h.Controller.State.PeersSearch);
        Assert.Equal(50, h.Controller.State.Peers!.Count);
        Assert.Equal(3, h.PeerRequests.Length);
    }

    [Fact]
    public async Task ASearchedListPagesWithItsOwnCursorAndTheSearchStaysWhileTheListShrinks()
    {
        using var h = await OpenedWithDevicesAsync(400);
        h.Controller.SetPeerSearch("Device");
        await Until(() => h.Controller.State.PeersSearch == "Device" && h.Controller.State.Peers?.Count == 50, "first search page");
        Assert.True(h.Controller.State.PeersHasMore);
        h.Controller.LoadMorePeers();
        await Until(() => h.Controller.State.Peers!.Count == 100, "second search page");
        Assert.Equal(PeersRead + "?limit=50&q=Device&cursor=p2", h.PeerRequests.Last());
        // The search field stays once shown, even when the live list has shrunk to one page.
        h.PeersFor = PagedServer(10);
        h.Time.Advance(TimeSpan.FromSeconds(15));
        await Until(() => h.Controller.State.PeersCount == 10, "live list shrank");
        Assert.True(h.Controller.State.PeersSearchVisible);
    }

    [Fact]
    public async Task ASearchWithNoMatchIsAnEmptyListNotAnError()
    {
        using var h = await OpenedWithDevicesAsync(120);
        h.Controller.SetPeerSearch("zzzz");
        await Until(() => h.Controller.State.PeersSearch == "zzzz" && h.Controller.State.Peers != null, "empty search result");
        Assert.Empty(h.Controller.State.Peers!);
        Assert.Equal(0, h.Controller.State.PeersTotal);
        Assert.False(h.Controller.State.PeersHasMore);
        Assert.Null(h.Controller.State.PeersFailure);
        Assert.Equal(120, h.Controller.State.PeersCount);
    }

    [Fact]
    public async Task ALeftSearchIsDroppedSoTypingItAgainReadsAFreshFirstPage()
    {
        using var h = await OpenedWithDevicesAsync(120);
        h.Controller.SetPeerSearch("Device 9");
        await Until(() => h.Controller.State.PeersSearch == "Device 9" && h.Controller.State.Peers != null, "first search");
        h.Controller.SetPeerSearch("");
        h.Controller.SetPeerSearch("Device 9");
        await Until(() => SearchRequests(h).Length == 2, "second read of the same search");
        Assert.Equal(SearchRequests(h)[0], SearchRequests(h)[1]);
    }

    [Fact]
    public async Task ASearchAnsweredByAReplicaWithoutTheEngineIsAskedAgainAfterOneThenTwoSecondsThenFails()
    {
        using var h = await OpenedWithDevicesAsync(120);
        h.PeersFor = request => request.RequestUri!.Query.Contains("q=") ? PeerPage([], null, 0, engine: false) : PagedServer(120)(request);
        h.Controller.SetPeerSearch("Device 7");
        await Until(() => SearchRequests(h).Length == 1, "first search read");
        Assert.True(h.Controller.State.PeersLoading);
        // The retries wait on the clock the controller was given: one second, then two.
        for (var step = 0; step < 12 && SearchRequests(h).Length < 2; step++) { h.Time.Advance(TimeSpan.FromSeconds(1)); await Task.Delay(15); }
        Assert.Equal(2, SearchRequests(h).Length);
        for (var step = 0; step < 12 && SearchRequests(h).Length < 3; step++) { h.Time.Advance(TimeSpan.FromSeconds(1)); await Task.Delay(15); }
        Assert.Equal(3, SearchRequests(h).Length);
        await Until(() => h.Controller.State.PeersFailure != null, "the generic error");
        Assert.Equal(AdminDirectConnectionsText.T("web.common.ui.loadError.generic"), h.Controller.State.PeersErrorDetail);
        Assert.Null(h.Controller.State.Peers);
        await Task.Delay(50);
        Assert.Equal(3, SearchRequests(h).Length);
        // The retry rule's third read answers with the matches.
        h.PeersFor = PagedServer(120);
        h.Controller.RetryPeers();
        await Until(() => h.Controller.State.Peers != null, "Try again");
        Assert.Null(h.Controller.State.PeersFailure);
        Assert.Equal(4, SearchRequests(h).Length);
    }

    [Fact]
    public async Task AFailedSearchIsNotAskedAgainOnItsOwnAndTryAgainReadsItFromTheFirstPage()
    {
        using var h = await OpenedWithDevicesAsync(120);
        h.PeersFor = request => request.RequestUri!.Query.Contains("q=")
            ? Problem(HttpStatusCode.ServiceUnavailable, "dependency_unavailable", "The direct connections service is temporarily unavailable.") : PagedServer(120)(request);
        h.Controller.SetPeerSearch("Device 7");
        await Until(() => h.Controller.State.PeersFailure != null, "search failure");
        Assert.Equal("The direct connections service is temporarily unavailable.", h.Controller.State.PeersErrorDetail);
        h.Time.Advance(TimeSpan.FromSeconds(40));
        await Task.Delay(60);
        Assert.Single(SearchRequests(h));
        h.PeersFor = PagedServer(120);
        h.Controller.RetryPeers();
        await Until(() => h.Controller.State.Peers != null && h.Controller.State.PeersFailure == null, "Try again");
        Assert.Equal(2, SearchRequests(h).Length);
    }

    [Fact]
    public async Task ALoadMoreThatFailsKeepsTheRowsAndTheButtonAndAnotherTryAppends()
    {
        using var h = await OpenedWithDevicesAsync(120);
        h.PeersFor = request => request.RequestUri!.Query.Contains("cursor=")
            ? Problem(HttpStatusCode.UnprocessableEntity, "invalid_cursor", "The cursor is no longer valid.") : PagedServer(120)(request);
        h.Controller.LoadMorePeers();
        await Until(() => h.Controller.State.PeersLoadMoreFailure != null, "load more failure");
        var state = h.Controller.State;
        Assert.Equal(50, state.Peers!.Count);
        Assert.True(state.PeersHasMore);
        Assert.False(state.PeersLoadingMore);
        Assert.Null(state.PeersFailure);
        Assert.Equal("The cursor is no longer valid.", state.PeersLoadMoreDetail);
        h.PeersFor = PagedServer(120);
        h.Controller.LoadMorePeers();
        await Until(() => h.Controller.State.Peers!.Count == 100, "load more after the failure");
        Assert.Null(h.Controller.State.PeersLoadMoreFailure);
    }

    private static Func<HttpRequestMessage, HttpResponseMessage> UnpagedServer(int total) => request =>
        request.RequestUri!.Query.Length == 0
            ? AdminMonitorKit.Json("{\"items\":[" + string.Join(",", Enumerable.Range(1, total).Select(PeerJson)) + "]}")
            : Problem(HttpStatusCode.UnprocessableEntity, "validation_failed");

    [Theory]
    [InlineData(3)]
    [InlineData(ServerPage + 1)]
    public async Task AnOldServersAnswerIsReadWithNoQueryShowsTheWholeListAndOffersNeitherSearchNorLoadMore(int total)
    {
        using var h = await OpenedAsync(configure: h => h.PeersFor = UnpagedServer(total));
        await Until(() => h.Controller.State.Peers != null, "the whole list");
        h.Controller.SetPeerSearch("Device");
        h.Controller.LoadMorePeers();
        Assert.Equal("", h.Controller.State.PeersSearch);
        h.Time.Advance(TimeSpan.FromSeconds(15));
        await Until(() => h.PeerRequests.Length == 2, "poll");
        await Task.Delay(50);
        Assert.Equal([PeersRead, PeersRead], h.PeerRequests);
        var state = h.Controller.State;
        Assert.Equal(total, state.Peers!.Count);
        Assert.False(state.PeersHasMore);
        Assert.False(state.PeersSearchVisible);
        Assert.Null(state.PeersCount);
        Assert.False(state.PeersCountLoading);
    }

    [Fact]
    public async Task AnUnpagedLivePollDropsTheActiveSearchAndRestoresTheWholeList()
    {
        using var h = await OpenedWithDevicesAsync(120);
        h.Controller.SetPeerSearch("Device");
        await Until(() => h.Controller.State.PeersSearch == "Device" && h.Controller.State.PeersHasMore, "paged search results");
        h.PeersFor = UnpagedServer(60);
        h.Time.Advance(TimeSpan.FromSeconds(15));
        await Until(() => h.Controller.State.Peers?.Count == 60, "unpaged live list");
        var state = h.Controller.State;
        Assert.Equal("", state.PeersSearch);
        Assert.False(state.PeersSearchVisible);
        Assert.False(state.PeersHasMore);
        Assert.Equal([PeersRead, PeersRead + "?limit=50&q=Device", PeersRead], h.PeerRequests);
    }
}
