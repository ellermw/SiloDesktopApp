using System.Net;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

public sealed class AdminIssueSettingsControllerTests
{
    private const string Settings = "/api/v2/admin/issue-settings";
    private const string Trackers = "/api/v2/admin/issue-trackers";
    private const string Counts = "/api/v2/admin/issues/counts";
    private const string Saved = """{"enabled":true,"active_tracker_connection_id":"one","etag":"\"saved\""}""";
    private const string New = """{"enabled":false,"etag":"\"new\""}""";
    private const string Row = """{"id":"one","name":"Tracker","plugin_id":"p","capability_id":"issues","enabled":true,"etag":"\"listed\""}""";
    private const string Kinds = """{"items":[{"plugin_id":"p","capability_id":"issues","display_name":"Plugin","description":"","api_key_optional":true,"base_url_optional":true,"matches_reporters_by_email":false,"connection_schema":null}]}""";

    private sealed class Harness : IDisposable
    {
        public AdminMonitorKit Kit { get; } = AdminMonitorKit.Create();
        public AdminMonitorAuthority Authority { get; }
        public AdminIssuesApi Api { get; }
        public AdminIssueSettingsAvailability Availability { get; }
        public AdminIssueCountStore CountStore { get; }
        public AdminIssueSettingsController Page { get; }
        public List<AdminIssueSettingsNotice> Notices { get; } = [];
        public Func<HttpRequestMessage, HttpResponseMessage?> Override { get; set; } = _ => null;

        public Harness()
        {
            Authority = new(Kit.Client, Kit.Auth);
            Api = new(Kit.Client);
            Availability = new(Api, Authority);
            CountStore = new(Api, Authority);
            Page = new(Api, Availability, CountStore, Authority);
            Page.Notice += Notices.Add;
            Kit.Http.Respond = (request, _) => Task.FromResult(Override(request) ?? (request.RequestUri!.AbsolutePath switch
            {
                Settings => AdminMonitorKit.Json(Saved),
                Trackers => AdminMonitorKit.Json(Collection(Row)),
                Trackers + "/available" => AdminMonitorKit.Json(Kinds),
                Counts => AdminMonitorKit.Json("""{"open":8,"resolved":1,"dismissed":1,"enabled":true}"""),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            }));
        }

        public void Dispose()
        {
            Page.Dispose();
            CountStore.Dispose();
            Authority.Dispose();
            Kit.Dispose();
        }
    }

    [Fact]
    public async Task LoadsSettingsTrackersAndKindsIndependentlyAndDiscardsStagedChanges()
    {
        using var h = new Harness();
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var defaultRespond = h.Kit.Http.Respond;
        h.Kit.Http.Respond = (request, ct) => request.RequestUri!.AbsolutePath == Settings ? response.Task : defaultRespond(request, ct);
        var opening = h.Page.OpenAsync();
        Assert.True(h.Page.State.SettingsLoading);
        Assert.False(h.Page.State.TrackersLoading);
        Assert.Null(h.Availability.Current);
        response.SetResult(AdminMonitorKit.Json(Saved));
        await opening;
        Assert.True(h.Availability.Current);
        Assert.Equal(new AdminIssueSettingsDraft(true, "one"), h.Page.State.Draft);
        Assert.Equal("Plugin", Assert.Single(h.Page.State.Kinds).DisplayName);
        Assert.Equal("Tracker", Assert.Single(h.Page.State.Trackers).Name);

        h.Page.SetEnabled(false);
        h.Page.SetDestination("");
        Assert.True(h.Page.State.CanSave);
        Assert.Equal(2, h.Page.State.Changes);
        Assert.Equal("one", h.Page.State.Settings!.ActiveTrackerConnectionId);
        h.Page.Discard();
        Assert.False(h.Page.State.CanSave);
        Assert.Equal(new AdminIssueSettingsDraft(true, "one"), h.Page.State.Draft);
        Assert.DoesNotContain(h.Kit.Http.Requests, request => request.StartsWith("PATCH"));
    }

    [Theory]
    [InlineData(404, false)]
    [InlineData(501, false)]
    [InlineData(403, true)]
    [InlineData(503, true)]
    public async Task OnlyAnAbsentSettingsEndpointHidesThePage(int status, bool available)
    {
        using var h = new Harness();
        h.Override = request => request.RequestUri!.AbsolutePath == Settings ? Problem(status) : null;
        using var owner = h.Authority.Capture();
        await h.Availability.ProbeAsync(owner);
        Assert.Equal(available, h.Availability.Current);
        await h.Page.OpenAsync();
        Assert.Equal(!available, h.Page.State.Unsupported);
        Assert.Equal(available, h.Page.State.SettingsFailed);
        Assert.Null(h.Page.State.Draft);
    }

    [Fact]
    public async Task TrackerListAndKindsFailureDoesNotBlockSavingAnEnabledChange()
    {
        using var h = new Harness();
        h.Override = request =>
        {
            if (request.RequestUri!.AbsolutePath.StartsWith(Trackers, StringComparison.Ordinal)) return Problem(503);
            if (request.Method != HttpMethod.Patch || request.RequestUri.AbsolutePath != Settings) return null;
            Assert.Equal("\"saved\"", request.Headers.IfMatch.Single().ToString());
            return AdminMonitorKit.Json("""{"enabled":false,"active_tracker_connection_id":"one","etag":"\"new\""}""");
        };
        await h.Page.OpenAsync();
        Assert.True(h.Page.State.TrackersFailed);
        Assert.False(h.Page.State.KindsLoading);
        Assert.Empty(h.Page.State.Trackers);
        Assert.Empty(h.Page.State.Kinds);
        Assert.Equal(new AdminIssueSettingsDraft(true, "one"), h.Page.State.Draft);

        h.Page.SetEnabled(false);
        Assert.True(h.Page.State.CanSave);
        await h.Page.SaveAsync();

        Assert.Equal("\"new\"", h.Page.State.Settings!.ETag);
        Assert.Equal(0, h.Page.State.Changes);
        var index = Array.IndexOf(h.Kit.Http.Requests.ToArray(), "PATCH " + Settings);
        using var body = JsonDocument.Parse(h.Kit.Http.Bodies.ToArray()[index]);
        Assert.False(body.RootElement.GetProperty("enabled").GetBoolean());
        Assert.Equal("one", body.RootElement.GetProperty("active_tracker_connection_id").GetString());
    }

    [Fact]
    public async Task SaveUsesBothFieldsAndItsCapturedETagAndRefreshesDependentReads()
    {
        using var h = new Harness();
        var refreshed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Override = request =>
        {
            if (request.RequestUri!.AbsolutePath == Counts) refreshed.TrySetResult();
            if (request.Method != HttpMethod.Patch) return null;
            Assert.Equal("\"saved\"", request.Headers.IfMatch.Single().ToString());
            return AdminMonitorKit.Json(New);
        };
        var invalidations = 0;
        h.Api.ReportingSettingsChanged += () => invalidations++;
        await h.Page.OpenAsync();
        h.Page.SetDestination("");
        h.Page.SetEnabled(false);
        await h.Page.SaveAsync();
        await refreshed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var index = Array.IndexOf(h.Kit.Http.Requests.ToArray(), "PATCH " + Settings);
        using var body = JsonDocument.Parse(h.Kit.Http.Bodies.ToArray()[index]);
        Assert.False(body.RootElement.GetProperty("enabled").GetBoolean());
        Assert.Equal("", body.RootElement.GetProperty("active_tracker_connection_id").GetString());
        Assert.Equal(2, body.RootElement.EnumerateObject().Count());
        Assert.Equal("\"new\"", h.Page.State.Settings!.ETag);
        Assert.Equal(0, h.Page.State.Changes);
        Assert.Equal(1, invalidations);
        Assert.Equal(new AdminIssueSettingsNotice("Settings saved", false), Assert.Single(h.Notices));
    }

    [Fact]
    public async Task ConflictBlocksSaveAndAnUnsuccessfulReloadKeepsTheDraft()
    {
        using var h = new Harness();
        await h.Page.OpenAsync();
        h.Page.SetDestination("");
        h.Override = request => request.Method == HttpMethod.Patch ? Problem(412) : Problem(503);
        await h.Page.SaveAsync();
        Assert.True(h.Page.State.Conflict);
        Assert.False(h.Page.State.CanSave);
        Assert.Empty(h.Notices);
        await h.Page.SaveAsync();
        Assert.Single(h.Kit.Http.Requests.Where(request => request == "PATCH " + Settings));
        await h.Page.ReloadAsync();
        Assert.True(h.Page.State.Conflict);
        Assert.True(h.Page.State.SettingsFailed);
        Assert.Equal("", h.Page.State.Draft!.Destination);
        Assert.Equal("\"saved\"", h.Page.State.Settings!.ETag);

        h.Override = _ => AdminMonitorKit.Json(New);
        await h.Page.ReloadAsync();
        Assert.False(h.Page.State.Conflict);
        Assert.False(h.Page.State.SettingsFailed);
        Assert.Equal(new AdminIssueSettingsDraft(false, ""), h.Page.State.Draft);
        Assert.Equal("\"new\"", h.Page.State.Settings!.ETag);
        Assert.Equal(0, h.Page.State.Changes);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(409)]
    [InlineData(422)]
    [InlineData(428)]
    [InlineData(503)]
    public async Task SaveRefusalsShowTheProblemAndKeepTheDraft(int status)
    {
        using var h = new Harness();
        var invalidated = false;
        h.Api.ReportingSettingsChanged += () => invalidated = true;
        h.Override = request => request.Method == HttpMethod.Patch ? Problem(status) : null;
        await h.Page.OpenAsync();
        h.Page.SetEnabled(false);
        await h.Page.SaveAsync();
        Assert.Equal(new AdminIssueSettingsNotice("The operation was refused.", true), Assert.Single(h.Notices));
        Assert.Equal(new AdminIssueSettingsDraft(false, "one"), h.Page.State.Draft);
        Assert.True(h.Page.State.CanSave);
        Assert.False(invalidated);
    }

    [Theory]
    [InlineData(true, "Reload this page before making changes.")]
    [InlineData(false, "Couldn't save the settings.")]
    public async Task SaveHandlesMissingValidatorAndTransportError(bool missingValidator, string expected)
    {
        using var h = new Harness();
        h.Override = request => request.Method == HttpMethod.Patch ? throw new HttpRequestException()
            : missingValidator && request.RequestUri!.AbsolutePath == Settings ? AdminMonitorKit.Json("""{"enabled":true,"etag":"*"}""") : null;
        await h.Page.OpenAsync();
        h.Page.SetEnabled(false);
        await h.Page.SaveAsync();
        Assert.Equal(new AdminIssueSettingsNotice(expected, true), Assert.Single(h.Notices));
        Assert.Equal(!missingValidator, h.Kit.Http.Requests.Contains("PATCH " + Settings));
    }

    [Theory]
    [InlineData("""{"ok":true}""", 200, "Connected", false)]
    [InlineData("""{"ok":false,"message":"No response"}""", 200, "Connection failed: No response", true)]
    [InlineData("""{"ok":false}""", 200, "Connection failed", true)]
    [InlineData("", 503, "The operation was refused.", true)]
    public async Task TestingShowsTheResultAndRereadsTheRecordedCheck(string result, int code, string expected, bool error)
    {
        using var h = new Harness();
        var tested = false;
        h.Override = request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                tested = true;
                return code == 200 ? AdminMonitorKit.Json(result) : Problem(code);
            }
            return tested && request.RequestUri!.AbsolutePath == Trackers
                ? AdminMonitorKit.Json(Collection(Row.Replace("\"enabled\":true", """ "enabled":true,"last_check_at":"2026-11-30T12:00:00Z" """, StringComparison.Ordinal))) : null;
        };
        await h.Page.OpenAsync();
        await h.Page.TestAsync("one");
        Assert.Equal(new AdminIssueSettingsNotice(expected, error), Assert.Single(h.Notices));
        Assert.NotNull(Assert.Single(h.Page.State.Trackers).LastCheckAt);
        Assert.False(h.Page.State.Testing);
        Assert.Contains("POST " + Trackers + "/one/test", h.Kit.Http.Requests);
        Assert.Equal(2, h.Kit.Http.Requests.Count(request => request == "GET " + Trackers));
    }

    [Theory]
    [InlineData(204, false)]
    [InlineData(204, true)]
    [InlineData(404, false)]
    [InlineData(404, true)]
    [InlineData(412, false)]
    [InlineData(428, false)]
    public async Task DeleteUsesTheReviewedValidatorAndRereadsSettingsAndTrackersOnSuccessAndError(int status, bool dirty)
    {
        using var h = new Harness();
        await h.Page.OpenAsync();
        var captured = Assert.Single(h.Page.State.Trackers);
        var owner = h.Page.State.Owner!;
        if (dirty) h.Page.SetEnabled(false);
        var trackerGone = status is 204 or 404;
        h.Override = request =>
        {
            if (request.Method == HttpMethod.Delete)
            {
                Assert.Equal("\"listed\"", request.Headers.IfMatch.Single().ToString());
                return status == 204 ? new(HttpStatusCode.NoContent) : Problem(status);
            }
            return !trackerGone ? null : request.RequestUri!.AbsolutePath == Settings
                ? AdminMonitorKit.Json("""{"enabled":true,"etag":"\"cleared\""}""")
                : AdminMonitorKit.Json("""{"items":[]}""");
        };
        Assert.Equal(status == 204, await h.Page.DeleteAsync(captured, owner));
        Assert.Equal(new AdminIssueSettingsNotice(status == 204 ? "Tracker deleted" : "The operation was refused.", status != 204), Assert.Single(h.Notices));
        Assert.Equal(2, h.Kit.Http.Requests.Count(request => request == "GET " + Trackers));
        Assert.Equal(2, h.Kit.Http.Requests.Count(request => request == "GET " + Settings));
        Assert.Equal(trackerGone ? "\"cleared\"" : "\"saved\"", h.Page.State.Settings!.ETag);
        if (dirty)
        {
            Assert.Equal(new AdminIssueSettingsDraft(false, ""), h.Page.State.Draft);
            Assert.Equal(1, h.Page.State.Changes);
            Assert.True(h.Page.State.CanSave);
            h.Page.Discard();
            Assert.Equal(new AdminIssueSettingsDraft(true, ""), h.Page.State.Draft);
            Assert.Equal("\"cleared\"", h.Page.State.Settings!.ETag);

            h.Override = request =>
            {
                if (request.Method != HttpMethod.Patch) return null;
                Assert.Equal("\"cleared\"", request.Headers.IfMatch.Single().ToString());
                return AdminMonitorKit.Json(New);
            };
            h.Page.SetEnabled(false);
            await h.Page.SaveAsync();
            var index = Array.IndexOf(h.Kit.Http.Requests.ToArray(), "PATCH " + Settings);
            using var body = JsonDocument.Parse(h.Kit.Http.Bodies.ToArray()[index]);
            Assert.False(body.RootElement.GetProperty("enabled").GetBoolean());
            Assert.Equal("", body.RootElement.GetProperty("active_tracker_connection_id").GetString());
            Assert.Equal("\"new\"", h.Page.State.Settings!.ETag);
        }
        if (trackerGone) Assert.Empty(h.Page.State.Trackers);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeleteDoesNotEnableSavingAgainstFailedOrConflictingSettingsRead(bool readFailed)
    {
        using var h = new Harness();
        await h.Page.OpenAsync();
        h.Page.SetEnabled(false);
        h.Override = request => request.Method == HttpMethod.Delete ? new(HttpStatusCode.NoContent)
            : request.RequestUri!.AbsolutePath == Settings ? (readFailed ? Problem(503) : AdminMonitorKit.Json(New))
            : AdminMonitorKit.Json("""{"items":[]}""");

        Assert.True(await h.Page.DeleteAsync(Assert.Single(h.Page.State.Trackers), h.Page.State.Owner!));
        Assert.Equal(new AdminIssueSettingsDraft(false, ""), h.Page.State.Draft);
        Assert.Equal(readFailed, h.Page.State.SettingsFailed);
        Assert.Equal(!readFailed, h.Page.State.Conflict);
        Assert.False(h.Page.State.CanSave);
        await h.Page.SaveAsync();
        Assert.DoesNotContain("PATCH " + Settings, h.Kit.Http.Requests);
    }

    [Fact]
    public async Task ADeletedOrRetiredRowCannotActUnderAnotherPageOwner()
    {
        using var h = new Harness();
        await h.Page.OpenAsync();
        var oldOwner = h.Page.State.Owner!;
        var oldRow = Assert.Single(h.Page.State.Trackers);
        h.Authority.Retire();
        Assert.Null(h.Availability.Current);
        Assert.Null(h.Page.State.Owner);
        await h.Page.OpenAsync();
        Assert.False(await h.Page.DeleteAsync(oldRow, oldOwner));
        await h.Page.TestAsync("one", oldOwner);
        Assert.DoesNotContain(h.Kit.Http.Requests, request => request.StartsWith("DELETE") || request.StartsWith("POST"));
    }

    private static string Collection(string row) => "{\"items\":[" + row + "]}";
    private static HttpResponseMessage Problem(int status) =>
        AdminMonitorKit.Json("""{"type":"conflict","detail":"The operation was refused."}""", (HttpStatusCode)status);
}
