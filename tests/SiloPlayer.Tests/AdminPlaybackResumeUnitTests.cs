using System.Globalization;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using R = SiloPlayer.Core.Services.Admin.AdminPlaybackSettingsRules;

namespace SiloPlayer.Tests;

/// <summary>Official MinResumeField.tsx and admin_settings.go at silo-server cf27d9468: Continue Watching after a share of the runtime or a fixed time.</summary>
public sealed class AdminPlaybackResumeUnitTests
{
    private const string Newer = """{"playback.watched_threshold":"90","playback.min_resume_threshold":"5","playback.min_resume_unit":"percent","playback.min_resume_minutes":"1"}""";
    private const string Older = """{"playback.watched_threshold":"90","playback.min_resume_threshold":"5"}""";

    private sealed class Harness : IDisposable
    {
        internal readonly AdminMonitorKit Kit = AdminMonitorKit.Create();
        internal readonly AdminMonitorAuthority Authority;
        internal readonly AdminServerSettingsStore Store;
        internal readonly AdminPlaybackSettingsController Controller;
        internal readonly List<Dictionary<string, string>> Writes = [];
        /// <summary>What the next settings read answers; the next write is refused as stale while <see cref="Stale"/>.</summary>
        internal string Effective;
        internal bool Stale;

        internal Harness(string effective)
        {
            Effective = effective;
            Authority = new(Kit.Client, Kit.Auth);
            var api = new AdminServerSettingsApi(Kit.Client);
            Store = new(api, Authority, R.Keys, []);
            Controller = new(api, Store, Authority, false);
            Kit.Http.Respond = async (request, _) =>
            {
                var path = request.RequestUri!.AbsolutePath;
                string body;
                if (request.Method == HttpMethod.Put && Stale) { Stale = false; return AdminMonitorKit.Json("{}", System.Net.HttpStatusCode.PreconditionFailed); }
                if (request.Method == HttpMethod.Put)
                {
                    using var sent = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                    Writes.Add(sent.RootElement.GetProperty("values").EnumerateObject().ToDictionary(value => value.Name, value => value.Value.GetString()!));
                    body = JsonSerializer.Serialize(new { values = Writes[^1], restart_required = false });
                }
                else body = path.EndsWith("effective", StringComparison.Ordinal) ? Effective
                    : path.EndsWith("restart-keys", StringComparison.Ordinal) ? """{"keys":[],"prefixes":[]}""" : """{"configured":[],"managed_by_env":[]}""";
                var response = AdminMonitorKit.Json(body);
                response.Headers.ETag = new($"\"settings-{Writes.Count + 1}\"");
                return response;
            };
        }

        public void Dispose() { Controller.Dispose(); Store.Dispose(); Authority.Dispose(); Kit.Dispose(); }
    }

    [Fact]
    public void TheTextIsTheOfficialOne()
    {
        static string T(string key, object? values = null) => AdminPlaybackAdministrationText.T("web.admin.settings.playback.watch." + key, values);
        Assert.Equal("Unit", T("minResumeUnit.label"));
        Assert.Equal("% of the runtime", T("minResumeUnit.percent"));
        Assert.Equal("minute into playback", T("minResumeUnit.minutes", new { count = 1 }));
        Assert.Equal("minutes into playback", T("minResumeUnit.minutes", new { count = 5 }));
        Assert.Equal("minutes into playback", T("minResumeUnit.minutes", new { count = 0 }));
        Assert.Equal("Show in Continue Watching after", AdminText.T("web.admin.settings.search.playback.setting.showInContinueWatchingAfter"));
    }

    [Fact]
    public async Task AnOlderServerKeepsThePercentageFieldAndNeverHearsOfTheUnit()
    {
        using var h = new Harness(Older);
        await h.Controller.OpenAsync();
        var values = h.Controller.State.Values;
        Assert.False(R.ResumeUnitOffered(values));
        Assert.True(R.IsShown(R.MinResumePercentKey, values, true, true, []));
        Assert.False(R.IsShown(R.MinResumeUnitKey, values, true, true, []));
        h.Controller.SetResumeUnit(R.MinResumeUnitMinutes);
        Assert.Empty(h.Controller.State.DirtyKeys);
        h.Controller.Set(R.MinResumePercentKey, "10");
        await h.Controller.SaveAsync();
        Assert.Equal(new Dictionary<string, string> { [R.MinResumePercentKey] = "10" }, Assert.Single(h.Writes));
    }

    // A server that reports only one of the two keys has no combined row, and neither key is staged or sent.
    [Theory]
    [InlineData("playback.min_resume_unit", "minutes")]
    [InlineData("playback.min_resume_minutes", "3")]
    public async Task AServerThatReportsOneOfTheTwoKeysKeepsThePercentageFieldAlone(string only, string saved)
    {
        using var h = new Harness(Older.Replace("}", $",\"{only}\":\"{saved}\"}}"));
        await h.Controller.OpenAsync();
        var values = h.Controller.State.Values;
        Assert.False(R.ResumeUnitOffered(values));
        Assert.True(R.IsShown(R.MinResumePercentKey, values, true, true, []));
        Assert.False(R.IsShown(R.MinResumeUnitKey, values, true, true, []));
        h.Controller.SetResumeUnit(R.MinResumeUnitPercent);
        h.Controller.Set(R.MinResumeUnitKey, "minutes");
        h.Controller.Set(R.MinResumeMinutesKey, "7");
        Assert.Empty(h.Controller.State.DirtyKeys);
        h.Controller.Set(R.MinResumePercentKey, "10");
        await h.Controller.SaveAsync();
        Assert.Equal(new Dictionary<string, string> { [R.MinResumePercentKey] = "10" }, Assert.Single(h.Writes));
    }

    [Theory]
    [InlineData("playback.min_resume_unit", false)]
    [InlineData("playback.min_resume_minutes", false)]
    [InlineData("playback.min_resume_unit", true)]
    [InlineData("playback.min_resume_minutes", true)]
    public async Task APreservedReloadThatLosesEitherKeyDropsBothDrafts(string lost, bool afterConflict)
    {
        using var h = new Harness(Newer);
        await h.Controller.OpenAsync();
        h.Controller.SetResumeUnit(R.MinResumeUnitMinutes);
        h.Controller.Set(R.MinResumeMinutesKey, "7");
        h.Controller.Set("playback.watched_threshold", "85");
        if (afterConflict)
        {
            h.Stale = true;
            await h.Controller.SaveAsync();
            Assert.True(h.Controller.State.Conflict);
        }

        var reported = JsonSerializer.Deserialize<Dictionary<string, string>>(Newer)!;
        reported.Remove(lost);
        h.Effective = JsonSerializer.Serialize(reported);
        await h.Controller.ReloadAsync(preserveDraft: true);
        Assert.False(h.Controller.State.Conflict);
        if (afterConflict)
        {
            // Losing support is a page change: after a 412 even the unrelated edit must be entered again.
            Assert.Empty(h.Controller.State.DirtyKeys);
            Assert.Equal("90", h.Controller.State.Values["playback.watched_threshold"]);
            Assert.Empty(h.Writes);
            h.Controller.Set("playback.watched_threshold", "85");
        }
        Assert.Equal(["playback.watched_threshold"], h.Controller.State.DirtyKeys);
        Assert.False(R.ResumeUnitOffered(h.Controller.State.Values));
        await h.Controller.SaveAsync();
        Assert.Equal(new Dictionary<string, string> { ["playback.watched_threshold"] = "85" }, Assert.Single(h.Writes));
    }

    // Another admin changes the saved unit while this one holds a number: the number of the hidden unit is never sent.
    [Theory]
    [InlineData("percent", "minutes", R.MinResumePercentKey, "20")]
    [InlineData("percent", "minutes", R.MinResumePercentKey, "not a number")]
    [InlineData("minutes", "percent", R.MinResumeMinutesKey, "7")]
    [InlineData("minutes", "percent", R.MinResumeMinutesKey, "99")]
    public async Task AReloadThatChangesTheUnitDropsTheNumberItHides(string before, string after, string hidden, string typed)
    {
        using var h = new Harness(Newer.Replace("\"percent\"", $"\"{before}\""));
        await h.Controller.OpenAsync();
        h.Controller.Set(hidden, typed);
        h.Controller.Set("playback.watched_threshold", "85");

        h.Effective = Newer.Replace("\"percent\"", $"\"{after}\"");
        await h.Controller.ReloadAsync(preserveDraft: true);
        Assert.Equal(["playback.watched_threshold"], h.Controller.State.DirtyKeys);
        Assert.Empty(h.Controller.State.Errors);
        Assert.Equal(after, h.Controller.State.Values[R.MinResumeUnitKey]);
        await h.Controller.SaveAsync();
        Assert.Equal(new Dictionary<string, string> { ["playback.watched_threshold"] = "85" }, Assert.Single(h.Writes));
    }

    // The unit this admin chose stays staged across a reload, with the number typed under it.
    [Theory]
    [InlineData("percent", "minutes", R.MinResumeMinutesKey, "7")]
    [InlineData("minutes", "percent", R.MinResumePercentKey, "20")]
    public async Task AReloadKeepsAStagedUnitAndTheNumberShownWithIt(string saved, string chosen, string shown, string typed)
    {
        var effective = Newer.Replace("\"percent\"", $"\"{saved}\"");
        using var h = new Harness(effective);
        await h.Controller.OpenAsync();
        h.Controller.SetResumeUnit(chosen);
        h.Controller.Set(shown, typed);

        await h.Controller.ReloadAsync(preserveDraft: true);
        Assert.Equal(new[] { R.MinResumeUnitKey, shown }.Order(), h.Controller.State.DirtyKeys.Order());
        await h.Controller.SaveAsync();
        Assert.Equal(new Dictionary<string, string> { [R.MinResumeUnitKey] = chosen, [shown] = typed }, Assert.Single(h.Writes));
    }

    [Fact]
    public async Task ChangingTheUnitDropsTheUnsavedNumberOfTheHiddenOneAndSavesOnlyTheUnit()
    {
        using var h = new Harness(Newer);
        await h.Controller.OpenAsync();
        Assert.True(R.ResumeUnitOffered(h.Controller.State.Values));
        Assert.False(R.IsShown(R.MinResumePercentKey, h.Controller.State.Values, true, true, [R.MinResumePercentKey]));
        h.Controller.Set(R.MinResumePercentKey, "20");
        h.Controller.SetResumeUnit(R.MinResumeUnitMinutes);
        Assert.Equal([R.MinResumeUnitKey], h.Controller.State.DirtyKeys);
        Assert.Equal("5", h.Controller.State.Values[R.MinResumePercentKey]);
        Assert.Equal(R.MinResumeMinutesKey, R.ResumeValueKey(h.Controller.State.Values));
        await h.Controller.SaveAsync();
        Assert.Equal(new Dictionary<string, string> { [R.MinResumeUnitKey] = "minutes" }, Assert.Single(h.Writes));

        // Back again with an unsaved minutes number: it goes, and each unit keeps its own saved value.
        h.Controller.Set(R.MinResumeMinutesKey, "7");
        h.Controller.SetResumeUnit(R.MinResumeUnitPercent);
        Assert.Equal([R.MinResumeUnitKey], h.Controller.State.DirtyKeys);
        Assert.Equal("1", h.Controller.State.Values[R.MinResumeMinutesKey]);
    }

    [Theory]
    [InlineData("0", false)]
    [InlineData("1", true)]
    [InlineData("60", true)]
    [InlineData("61", false)]
    public async Task MinutesRunFromOneToSixty(string minutes, bool valid)
    {
        using var h = new Harness(Newer);
        await h.Controller.OpenAsync();
        h.Controller.SetResumeUnit(R.MinResumeUnitMinutes);
        h.Controller.Set(R.MinResumeMinutesKey, minutes);
        Assert.Equal(valid, !h.Controller.State.Errors.ContainsKey(R.MinResumeMinutesKey));
    }

    [Fact]
    public async Task SwitchingToPercentChecksSignedThresholdsRegardlessOfCulture()
    {
        using var h = new Harness(Newer.Replace("\"playback.min_resume_threshold\":\"5\"", "\"playback.min_resume_threshold\":\"95\"")
            .Replace("\"percent\"", "\"minutes\""));
        await h.Controller.OpenAsync();
        var previous = CultureInfo.CurrentCulture;
        var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        culture.NumberFormat.PositiveSign = "\u061C+";
        try
        {
            CultureInfo.CurrentCulture = culture;
            h.Controller.Set("playback.watched_threshold", "+80");
            Assert.Empty(h.Controller.State.Errors);
            h.Controller.SetResumeUnit(R.MinResumeUnitPercent);
            Assert.Contains(R.MinResumePercentKey, h.Controller.State.Errors.Keys);
            await h.Controller.SaveAsync();
            Assert.Empty(h.Writes);
            h.Controller.Set(R.MinResumePercentKey, "+80");
            Assert.Contains(R.MinResumePercentKey, h.Controller.State.Errors.Keys);
            h.Controller.Set(R.MinResumePercentKey, "+79");
            Assert.Empty(h.Controller.State.Errors);
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    [Fact]
    public async Task ThePercentageMustStayBelowTheWatchedThresholdOnlyWhileItIsTheUnit()
    {
        using var h = new Harness(Newer.Replace("\"playback.min_resume_threshold\":\"5\"", "\"playback.min_resume_threshold\":\"95\"")
            .Replace("\"percent\"", "\"minutes\""));
        await h.Controller.OpenAsync();
        h.Controller.Set("playback.watched_threshold", "80");
        Assert.Empty(h.Controller.State.Errors);
        // The server would refuse the saved 95% once it applies again.
        h.Controller.SetResumeUnit(R.MinResumeUnitPercent);
        Assert.Contains(R.MinResumePercentKey, h.Controller.State.Errors.Keys);
        h.Controller.Set(R.MinResumePercentKey, "5");
        Assert.Empty(h.Controller.State.Errors);
    }
}
