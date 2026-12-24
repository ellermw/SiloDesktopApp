using System.Text.Json;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;
using Model = SiloPlayer.Core.Services.Admin.AdminBackupRestoreModel;

namespace SiloPlayer.Tests;

/// <summary>Official restoreModel.ts / restoreGroups.ts behaviour at 92ee051 on synthetic previews.</summary>
public sealed class AdminBackupRestoreModelTests
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private static AdminBackupRestoreSet Set(params string[] sections) => JsonSerializer.Deserialize<AdminBackupRestoreSet>(BackupJson.RestoreSet(string.Join(",", sections)), Json)!;

    private static AdminBackupRestoreSet Library() => Set(
        BackupJson.Section("libraries", BackupJson.Item("4", "library", "not_on_this_server", extra: ",\"library\":{\"type\":\"movies\",\"paths\":[\"/media/movies\"]}")),
        BackupJson.Section("collections", BackupJson.Item("c1", "collection", "not_on_this_server", requires: "\"libraries:4\"")),
        BackupJson.Section("home_sections", BackupJson.Item("section:9", "home_section", "not_on_this_server", requires: "\"collections:c1\"",
            extra: ",\"home_section\":{\"scope\":\"home\",\"section_type\":\"collection\"}")));

    [Fact]
    public void ChoosingAnItemChoosesWhatItRequiresTransitivelyAndSaysSo()
    {
        var set = Library();
        var index = Model.Index(set);
        var change = Model.Choose(index, new HashSet<string>(), ["home_sections:section:9"]);
        Assert.Equal(new[] { "collections:c1", "home_sections:section:9", "libraries:4" }, change.Selection.OrderBy(key => key));
        Assert.NotNull(change.Notice);
        var unchosen = Model.Unchoose(index, change.Selection, ["libraries:4"]);
        Assert.Empty(unchosen.Selection);
        Assert.NotNull(unchosen.Notice);
    }

    [Fact]
    public void AnItemWhoseRequirementCannotBeChosenStaysOut()
    {
        var set = Set(BackupJson.Section("libraries", BackupJson.Item("4", "library", "folder_missing", selectable: false, extra: ",\"reason\":\"folder_missing\"")),
            BackupJson.Section("collections", BackupJson.Item("c1", "collection", "not_on_this_server", requires: "\"libraries:4\""), BackupJson.Item("c2", "collection", "not_on_this_server", requires: "\"libraries:99\"")));
        var index = Model.Index(set);
        var change = Model.Choose(index, new HashSet<string>(), ["collections:c1", "collections:c2"]);
        Assert.Empty(change.Selection);
        Assert.NotNull(change.Notice);
    }

    private static AdminBackupRestoreSet Accounts() => Set(BackupJson.Section("users",
        BackupJson.Account("u1", "new", BackupJson.Profile("p1", primary: true) + "," + BackupJson.Profile("p2")) + "," +
        BackupJson.Account("u2", "42", BackupJson.Profile("p3", target: "17"))));

    [Fact]
    public void ANewAccountRestoresItsPrimaryProfileWithAnyOther()
    {
        var set = Accounts();
        var index = Model.Index(set);
        var selection = Model.Choose(index, new HashSet<string>(), [Model.ProfileKey("u1", "p2")]).Selection;
        Assert.Contains("users:u1", selection); // a profile requires its account
        var account = index["users:u1"].Item;
        Assert.Equal(["p1", "p2"], Model.ChosenProfiles(account, selection).Select(profile => profile.Id));
        var request = Model.SelectionRequest(set, selection, Model.DefaultDataTypes);
        var user = Assert.Single(request.Users);
        Assert.Equal(("u1", "new"), (user.Account, user.Target));
        Assert.Equal(["p1", "p2"], user.Profiles.Select(profile => profile.Profile));
        // Preferences start off: only watch history is carried and chosen.
        Assert.All(user.Profiles, profile => Assert.Equal(["watch_history"], profile.DataTypes));
    }

    [Fact]
    public void TheRequestCarriesThePreviewTargetsAndEachSectionsIds()
    {
        var set = Set(BackupJson.Section("settings", BackupJson.Item("general")), BackupJson.Section("users",
            BackupJson.Account("u2", "42", BackupJson.Profile("p3", target: "17"))));
        var index = Model.Index(set);
        var selection = Model.Choose(index, new HashSet<string>(), Model.ToggleKeys("users", index["users:u2"].Item).Append("settings:general").ToArray()).Selection;
        var request = Model.SelectionRequest(set, selection, new HashSet<string> { "watch_history", "preferences" });
        Assert.Equal(["general"], request.Settings);
        var user = Assert.Single(request.Users);
        Assert.Equal(("u2", "42"), (user.Account, user.Target));
        Assert.Equal(("p3", "17"), (user.Profiles[0].Profile, user.Profiles[0].Target));
        Assert.Equal(["watch_history", "preferences"], user.Profiles[0].DataTypes);
    }

    [Fact]
    public void AReloadedPreviewKeepsOnlyWhatItStillOffers()
    {
        var first = Model.Index(Set(BackupJson.Section("settings", BackupJson.Item("general"), BackupJson.Item("email"))));
        var chosen = Model.Choose(first, new HashSet<string>(), ["settings:general", "settings:email"]).Selection;
        var reloaded = Model.Index(Set(BackupJson.Section("settings", BackupJson.Item("general"), BackupJson.Item("email", status: "on_this_server", selectable: false, extra: ",\"reason\":\"same\""))));
        Assert.Equal(["settings:general"], Model.Effective(reloaded, chosen));
    }

    [Theory]
    [InlineData("blocked")]
    [InlineData("missing")]
    [InlineData("new_requirement")]
    public void ReloadRemovesChoicesWithUnsatisfiedRequirementsTransitively(string change)
    {
        var chosen = Model.Choose(Model.Index(Library()), new HashSet<string>(), ["home_sections:section:9"]).Selection;
        var libraries = change == "missing" ? BackupJson.Section("libraries") : BackupJson.Section("libraries",
            BackupJson.Item("4", "library", selectable: change != "blocked"), BackupJson.Item("5", "library"));
        var reloaded = Set(libraries,
            BackupJson.Section("collections", BackupJson.Item("c1", "collection", requires: change == "new_requirement" ? "\"libraries:5\"" : "\"libraries:4\"")),
            BackupJson.Section("home_sections", BackupJson.Item("section:9", "home_section", requires: "\"collections:c1\"")));
        var effective = Model.Effective(Model.Index(reloaded), chosen);
        Assert.DoesNotContain("collections:c1", effective);
        Assert.DoesNotContain("home_sections:section:9", effective);
        Assert.DoesNotContain("libraries:5", effective); // Reload never silently adds a new dependency.
        var request = Model.SelectionRequest(reloaded, effective, Model.DefaultDataTypes);
        Assert.Empty(request.Collections);
        Assert.Empty(request.HomeSections);
    }

    [Fact]
    public void SectionsGroupBlockedReasonsLargestFirstAndCountStates()
    {
        var items = Set(BackupJson.Section("libraries",
            BackupJson.Item("1", "library", "folder_missing", false, extra: ",\"reason\":\"folder_missing\""),
            BackupJson.Item("2", "library", "folder_missing", false, extra: ",\"reason\":\"folder_missing\""),
            BackupJson.Item("3", "library", "ambiguous", false),
            BackupJson.Item("4", "library", "on_this_server", false, extra: ",\"reason\":\"same\""),
            BackupJson.Item("5", "library", "not_on_this_server"))).Sections![0].Items!;
        var groups = Model.GroupSection(items);
        Assert.Equal(["5"], groups.Restorable.Select(item => item.Id));
        Assert.Equal(["folder_missing", "status:ambiguous"], groups.Blocked.Select(group => group.Key));
        Assert.Equal(["4"], groups.Same.Select(item => item.Id));
        var counts = Model.CountStates(items);
        Assert.Equal(3, counts[AdminRestoreItemState.Blocked]);
        Assert.DoesNotContain("web.admin", Model.StateCountsText(counts));
        Assert.DoesNotContain("web.admin", groups.Blocked[0].Title);
    }

    [Fact]
    public void PlanAndCaveatsAreCatalogSentences()
    {
        var set = Set(BackupJson.Section("settings", BackupJson.Item("general", extra:
            ",\"restart_required\":true,\"settings\":[{\"key\":\"server.port\",\"class\":\"portable\",\"status\":\"differs\",\"masked\":false,\"backup_value\":\"1\",\"current_value\":\"2\",\"restart_required\":true}," +
            "{\"key\":\"smtp.password\",\"class\":\"external_service\",\"status\":\"needs_another_key\",\"masked\":true,\"backup_value\":\"\",\"current_value\":\"\",\"restart_required\":false}]")
            .Replace("\"restart_required\":false,\"external_service\"", "\"restart_required\":true,\"external_service\"")));
        var selection = Model.Choose(Model.Index(set), new HashSet<string>(), ["settings:general"]).Selection;
        var plan = Model.Plan(set, selection, Model.DefaultDataTypes);
        Assert.Equal("settings", Assert.Single(plan).Section);
        var caveats = Model.Caveats(set, selection);
        Assert.Contains(caveats, caveat => caveat.Key.EndsWith(":key", StringComparison.Ordinal));
        Assert.Contains(caveats, caveat => caveat.Key.EndsWith(":restart", StringComparison.Ordinal) && caveat.Text.Contains("server.port", StringComparison.Ordinal));
        Assert.All(plan.SelectMany(group => group.Sentences).Concat(caveats.Select(caveat => caveat.Text)), text => Assert.DoesNotContain("web.admin", text));
        var masked = set.Sections![0].Items![0].Settings![1];
        Assert.Equal(AdminText.T("web.admin.backups.restore.setting.otherKey"), Model.SettingValues(masked).Backup);
    }

    private static string Settings(params string[] statuses) => ",\"settings\":[" + string.Join(',', statuses.Select((status, index) =>
        $$"""{"key":"key.{{index + 1}}","class":"external_service","status":"{{status}}","masked":false,"backup_value":"","current_value":"","restart_required":false}""")) + "]";

    private static AdminBackupRestoreItem SettingsPage(string extra) =>
        Set(BackupJson.Section("settings", BackupJson.Item("general", status: "needs_another_key", selectable: false, extra: extra))).Sections![0].Items![0];

    // Official restoreExplanation.ts at cf27d9468 (#6574): one sentence per status in its fixed order, not the server's English.
    [Fact]
    public void APreviewRowExplainsASettingsPageByItsStatuses()
    {
        var page = SettingsPage(",\"message\":\"Server words.\"" + Settings("managed_by_environment", "kept_stricter", "needs_another_key", "needs_another_key", "cleared", "unverified_backup", "differs"));
        Assert.Equal([
            "2 encrypted settings saved with a different SECRET_KEY are left out.",
            "A service's address changes without its credentials in the backup, so restoring clears them here and turns the service off until they're entered again.",
            "1 setting that connects to outside services isn't restored from a backup this server can't verify.",
            "1 setting would widen access, so this server keeps its stricter current value.",
            "1 setting keeps its current value because this server's environment sets it, or part of its connection.",
        ], Model.ItemExplanation(page));
    }

    [Theory]
    // No status that needs a note, or one this build doesn't know: the server's own text stands.
    [InlineData("differs")]
    [InlineData("needs_another_key\",\"a_new_status")]
    public void APreviewRowFallsBackToTheServersText(string statuses)
    {
        var page = SettingsPage(",\"message\":\"Server words.\"" + Settings(statuses.Split("\",\"")));
        Assert.Equal(["Server words."], Model.ItemExplanation(page));
    }

    [Fact]
    public void APageKeptBackForSeveralReasonsGoesUnderTheGeneralHeading()
    {
        var items = Set(BackupJson.Section("settings",
            BackupJson.Item("one", status: "needs_another_key", selectable: false, extra: ",\"reason\":\"config_needs_another_key\"" + Settings("needs_another_key")),
            BackupJson.Item("two", status: "needs_another_key", selectable: false, extra: ",\"reason\":\"config_needs_another_key\"" + Settings("needs_another_key", "kept_stricter")),
            BackupJson.Item("three", status: "needs_another_key", selectable: false, extra: ",\"reason\":\"config_needs_another_key\"" + Settings("a_new_status"))))
            .Sections![0].Items!;
        Assert.False(Model.HasMixedReasons(items[0]));
        var blocked = Model.GroupSection(items).Blocked;
        Assert.Equal(["mixed", "config_needs_another_key"], blocked.Select(group => group.Key));
        Assert.Equal(["two", "three"], blocked[0].Items.Select(item => item.Id));
        Assert.Equal("2 can't be restored — this server can't take them", blocked[0].Title);
    }

    private static AdminBackupRestoreReportItem ReportItem(string extra, string outcome = "restored", string section = "settings") =>
        JsonSerializer.Deserialize<AdminBackupRestoreReportItem>(
            $$"""{"section":"{{section}}","id":"general","kind":"settings_page","label":"General","outcome":"{{outcome}}","restart_required":false,"restart_keys":[],"missing_blobs":[],"notes":["Server note."]{{extra}}}""", Json)!;

    [Fact]
    public void AReportNamesTheRestoredAndClearedKeysThenCountsTheRest()
    {
        var item = ReportItem(",\"message\":\"Server words.\",\"settings\":[{\"key\":\"smtp.host\",\"status\":\"restored\"},{\"key\":\"smtp.port\",\"status\":\"restored\"}," +
            "{\"key\":\"smtp.password\",\"status\":\"cleared\"},{\"key\":\"s3.secret_key\",\"status\":\"needs_another_key\"}]");
        Assert.Equal([
            "Restored: smtp.host, smtp.port.",
            "1 encrypted setting saved with a different SECRET_KEY is left out.",
            "A service’s address changed and the backup is missing credentials this server can use for it. The restore cleared or turned off: smtp.password. Set the service up again to use it.",
        ], Model.ReportExplanation(item));
    }

    [Theory]
    [InlineData("")]
    [InlineData(",\"settings\":[{\"key\":\"smtp.host\",\"status\":\"a_new_status\"}]")]
    public void AReportWithoutKnownSettingsKeepsTheServersText(string settings)
    {
        // An older server's report has no settings; a newer one may name a status this build has no words for.
        Assert.Equal(["Server words.", "Server note."], Model.ReportExplanation(ReportItem(",\"message\":\"Server words.\"" + settings)));
    }

    [Fact]
    public void ASettingsPageLeftOutAsChangedSaysOnlyTheReason()
    {
        var item = ReportItem(",\"reason\":\"changed_since_preview\",\"message\":\"Server words.\"", outcome: "left_out");
        Assert.Equal([Model.ReasonSentence("changed_since_preview"), "Server note."], Model.ReportExplanation(item));
        var library = ReportItem(",\"reason\":\"changed_since_preview\",\"message\":\"Server words.\"", outcome: "left_out", section: "libraries");
        Assert.Contains("Server words.", Model.ReportExplanation(library));
    }

    [Fact]
    public void ReportHeadlineAndRestartLinesUseOfficialText()
    {
        var headline = Model.ReportHeadline(new AdminBackupRestoreCounts { Restored = 2, Unchanged = 0, LeftOut = 1, Failed = 0 });
        Assert.DoesNotContain("web.admin", headline);
        Assert.NotEqual("web.admin.backups.restore.reportError.restoreSetChanged", Model.ReportErrorSentence("restore_set_changed"));
        Assert.NotEqual("web.admin.backups.restore.reason.overRestoreBudget", Model.ReasonSentence("over_restore_budget"));
    }
}
