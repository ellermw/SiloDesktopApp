using System.Net;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

public sealed class AdminIssueTrackerEditorDraftTests
{
    private const string DummyKey = "DUMMY-FIXTURE-KEY";
    private const string DummySecret = "DUMMY-FIXTURE-SECRET";
    private const string Validator = "\"reviewed\"";
    private static readonly AdminIssueTrackerKind Kind = new("plugin", "track", "Tracker", "", false, false, true, new()
    {
        Key = "tracker",
        JsonSchema = """
            {"type":"object","required":["project","required_secret"],"properties":{
              "project":{"type":"string"},"port":{"type":"integer"},"notify":{"type":"boolean"},
              "required_secret":{"type":"string","writeOnly":true},"optional_secret":{"type":"string","writeOnly":true}}}
            """,
    });
    private static readonly AdminIssueTrackerKind Other = new("other", "track", "Other", "", true, true, false, null);
    private static readonly AdminIssueTrackerConnection Source = new()
    {
        Id = "row", PluginId = Kind.PluginId, CapabilityId = Kind.CapabilityId, Name = "Tracker",
        BaseUrl = "https://old.invalid", Enabled = true, MatchByEmail = true, ApiKeySet = true,
        Config = new Dictionary<string, JsonElement> { ["project"] = JsonSerializer.SerializeToElement("Example") },
        SecretConfigSet = ["required_secret", "optional_secret"], ETag = Validator,
    };

    [Fact]
    public void CreateValidatesRequiredFieldsAndWritesTypedSettings()
    {
        using var draft = new AdminIssueTrackerEditorDraft(null, [Kind]);
        Assert.Same(Kind, draft.Kind);
        Assert.False(draft.CanSave);
        draft.Name = "  New tracker  ";
        draft.BaseUrl = "  https://new.invalid  ";
        Assert.False(draft.CanSave);
        draft.ApiKey = DummyKey;
        Set(draft, "port", "8080");
        Set(draft, "notify", true);
        Set(draft, "project", "Demo");
        Assert.False(draft.CanSave);
        Set(draft, "required_secret", DummySecret);
        draft.MatchByEmail = true;
        draft.Enabled = false;
        Assert.True(draft.CanSave);
        draft.Name = " ";
        Assert.False(draft.CanSave);
        draft.Name = "  New tracker  ";
        draft.BaseUrl = "";
        Assert.False(draft.CanSave);
        draft.BaseUrl = "  https://new.invalid  ";
        var write = draft.Build();
        Assert.Equal("New tracker", write.Name);
        Assert.Equal("https://new.invalid", write.BaseUrl);
        Assert.True(write.ApiKey == DummyKey, "The typed key is sent.");
        Assert.Equal(Kind.PluginId, write.PluginId);
        Assert.Equal(Kind.CapabilityId, write.CapabilityId);
        Assert.True(write.MatchByEmail);
        Assert.False(write.Enabled);
        Assert.Equal(8080, write.Config!["port"].GetInt32());
        Assert.True(write.Config["notify"].GetBoolean());
        Assert.Equal("Demo", write.Config["project"].GetString());
        Assert.True(write.Config["required_secret"].GetString() == DummySecret, "The required replacement is sent.");
        Assert.DoesNotContain("optional_secret", write.Config.Keys);
        Assert.Null(write.RequestIntegrationId);
        Assert.Null(write.ClearSecrets);
    }

    private static readonly AdminIssueTrackerKind Relaying = new("relay", "track", "Relaying", "", true, true, false, null, RelaysMessages: true, Categories: ["video", "subtitles"]);

    [Fact]
    public void TheRelaySwitchesAreSentOnlyForAKindThatRelaysMessages()
    {
        using var draft = new AdminIssueTrackerEditorDraft(null, [Relaying, Other]);
        Assert.True(draft.RelaysMessages);
        Assert.Equal("This tracker takes Video, Subtitles issues. Other issues stay on this server.", draft.CategoriesNote);
        draft.Name = "Tracker";
        var off = draft.Build();
        Assert.False(off.RelayComments);
        Assert.False(off.ShowTrackerMessages);
        draft.RelayComments = true;
        draft.ShowTrackerMessages = true;
        var on = draft.Build();
        Assert.True(on.RelayComments);
        Assert.True(on.ShowTrackerMessages);

        Assert.True(draft.SelectKind(Other));
        Assert.False(draft.RelaysMessages);
        Assert.Null(draft.CategoriesNote);
        var older = draft.Build();
        Assert.Null(older.RelayComments);
        Assert.Null(older.ShowTrackerMessages);
    }

    [Fact]
    public void EditingStartsFromTheSavedRelaySwitchesAndAServerFieldErrorLandsOnTheSwitch()
    {
        var source = Source with { PluginId = Relaying.PluginId, CapabilityId = Relaying.CapabilityId, RelayComments = true, ShowTrackerMessages = false, RelaysMessages = true };
        using var draft = new AdminIssueTrackerEditorDraft(source, [Relaying]);
        Assert.True(draft.RelayComments);
        Assert.False(draft.ShowTrackerMessages);
        var body = draft.Build();
        Assert.True(body.RelayComments);
        Assert.False(body.ShowTrackerMessages);

        Assert.Null(new AdminIssueTrackerEditorDraft(null, [Other]).CategoriesNote);
        Assert.Null(new AdminIssueTrackerEditorDraft(null, [Relaying with { Categories = [] }]).CategoriesNote);
    }

    [Fact]
    public void KindChangeClearsAllConnectionValuesAndPreservesCommonSettings()
    {
        using var draft = new AdminIssueTrackerEditorDraft(null, [Kind, Other]);
        draft.Name = "New";
        draft.Enabled = false;
        draft.MatchByEmail = true;
        draft.BaseUrl = "https://discard.invalid";
        draft.ApiKey = DummyKey;
        draft.RequestServerId = "discard-server";
        Set(draft, "project", "Discard this");
        Assert.True(draft.SelectKind(Other));
        Assert.False(draft.SelectKind(Other));
        Assert.True(draft.CanSave);
        Assert.False(draft.Borrowing);
        Assert.Null(draft.Config);
        var body = draft.Build();
        Assert.Equal("New", body.Name);
        Assert.Equal("", body.BaseUrl);
        Assert.True(body.ApiKey == null, "Changing kind erases the typed key.");
        Assert.Empty(body.Config!);
        Assert.False(body.Enabled);
        Assert.False(body.MatchByEmail);
        Assert.True(draft.SelectKind(Kind));
        Assert.Empty((string)draft.Config!.Get(Field(draft, "project"))!);
        Assert.False(draft.CanSave);
    }

    [Fact]
    public void EditKeepsSavedSecretsAndOnlySendsSettingsAfterChanges()
    {
        using var draft = new AdminIssueTrackerEditorDraft(Source, [Kind, Other]);
        Assert.False(draft.SelectKind(Other));
        Assert.True(draft.ApiKeyStored);
        Assert.True(draft.CanSave);
        draft.Name = "Renamed";
        var keep = draft.Build();
        Assert.Equal("Renamed", keep.Name);
        Assert.Null(keep.Config);
        Assert.Null(keep.ClearSecrets);
        Assert.True(keep.ApiKey == null, "The saved key is left untouched.");
        Assert.True(draft.Config!.Get(Field(draft, "required_secret")) is "", "A saved plugin secret never populates the input.");
        Assert.False(draft.Config.CanClear("required_secret"));
        draft.Config.ToggleClear("optional_secret");
        var clear = draft.Build();
        Assert.Null(clear.Config);
        Assert.Equal("optional_secret", Assert.Single(clear.ClearSecrets!));
        Set(draft, "optional_secret", DummySecret);
        draft.ApiKey = DummyKey;
        var replace = draft.Build();
        Assert.Null(replace.ClearSecrets);
        Assert.True(replace.ApiKey == DummyKey, "The typed key replaces the stored one.");
        Assert.True(replace.Config!["optional_secret"].GetString() == DummySecret, "A typed secret replaces the stored one.");
        Assert.DoesNotContain("required_secret", replace.Config.Keys);
        Assert.Equal(JsonValueKind.Null, replace.Config["port"].ValueKind);
    }

    [Fact]
    public void BorrowingFiltersByPluginAndOmitsManualFieldsUntilUnlinked()
    {
        using var draft = new AdminIssueTrackerEditorDraft(Source with { RequestIntegrationId = "request-1" }, [Kind, Other]);
        Assert.Equal("request-1", Assert.Single(draft.Borrowable(
            [new("request-1", "Match", Kind.PluginId), new("request-2", "Other", Other.PluginId)])).Id);
        draft.ApiKey = DummyKey;
        var borrow = draft.Build();
        Assert.Equal("request-1", borrow.RequestIntegrationId);
        Assert.Null(borrow.BaseUrl);
        Assert.True(borrow.ApiKey == null, "Borrowing omits the manual key.");
        draft.RequestServerId = "";
        Assert.Equal("", draft.Build().RequestIntegrationId);
        Assert.Equal(Source.BaseUrl, draft.Build().BaseUrl);
        Assert.True(draft.Build().ApiKey == DummyKey, "Manual entry sends the typed key.");
    }

    [Fact]
    public void MissingPluginAllowsRenameAndInvalidUneditedSettingsDoNotBlockEdit()
    {
        using var missing = new AdminIssueTrackerEditorDraft(Source, [Other]);
        Assert.Equal(Kind.PluginId, missing.MissingPlugin);
        missing.Enabled = false;
        Assert.True(missing.CanSave);
        Assert.Null(missing.Build().MatchByEmail);
        Assert.Null(missing.Build().Config);
        using var invalid = new AdminIssueTrackerEditorDraft(Source with { Config = new Dictionary<string, JsonElement>() }, [Kind]);
        Assert.True(invalid.CanSave);
        invalid.Config!.ToggleClear("optional_secret");
        Assert.False(invalid.CanSave);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData(" * ")]
    public async Task UnusableEditorValidatorRejectsWithoutSending(string? validator)
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var owner = authority.Capture();
        using var draft = new AdminIssueTrackerEditorDraft(Source with { ETag = validator }, [Kind]);
        Assert.False(await draft.SaveAsync(new(kit.Client), owner));
        Assert.Equal("Reload this page before making changes.", draft.FormError);
        Assert.Empty(kit.Http.Requests);
        Assert.False(draft.Saving);
    }

    [Fact]
    public async Task EditPinsTheOriginalValidatorAndConflictPreventsRetry()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var owner = authority.Capture();
        using var draft = new AdminIssueTrackerEditorDraft(Source, [Kind]);
        var tag = "";
        kit.Http.Respond = (request, _) =>
        {
            tag = request.Headers.IfMatch.Single().ToString();
            return Task.FromResult(AdminMonitorKit.Json("""{"detail":"Changed"}""", HttpStatusCode.PreconditionFailed));
        };
        draft.Name = "Retained after conflict";
        Assert.False(await draft.SaveAsync(new(kit.Client), owner));
        Assert.Equal(Validator, tag);
        Assert.True(draft.Conflict);
        Assert.Equal("Retained after conflict", draft.Name);
        Assert.Null(draft.FormError);
        Assert.False(draft.CanSave);
        Assert.False(await draft.SaveAsync(new(kit.Client), owner));
        Assert.Single(kit.Http.Requests);
    }

    [Fact]
    public void ValidationErrorsKeepDistinctLocationsAndRedactBothTypesOfTypedSecret()
    {
        using var draft = new AdminIssueTrackerEditorDraft(Source, [Kind]) { ApiKey = DummyKey };
        Set(draft, "optional_secret", DummySecret);
        draft.RecordFailure(new ApiException("validation_failed", "Invalid", 422)
        {
            FieldErrors = [
                new("body.name", "invalid", "Choose another name."),
                new("body.base_url", "invalid", "Enter a URL."),
                new("body.api_key", "invalid", "Key rejected: " + DummyKey),
                new("body.request_integration_id", "invalid", "Choose another server."),
                new("body.config.project", "invalid", "Project not found."),
                new("body", "invalid", "Plugin rejected " + DummySecret),
            ],
        });
        Assert.Equal(5, draft.FieldErrors.Count);
        Assert.Equal("Choose another name.", draft.FieldErrors["name"]);
        Assert.Equal("Enter a URL.", draft.FieldErrors["base_url"]);
        Assert.True(draft.FieldErrors["api_key"] == "Key rejected: ••••", "The API key is hidden from inline errors.");
        Assert.Equal("Choose another server.", draft.FieldErrors["request_integration_id"]);
        Assert.Equal("Project not found.", draft.FieldErrors["config.project"]);
        Assert.True(draft.FormError == "Plugin rejected ••••", "The schema secret is hidden from the form error.");
        draft.RecordFailure(new ApiException("validation_failed", "Invalid", 422)
        {
            FieldErrors = [new("body.name", "invalid", "Choose another name.")],
        });
        Assert.Null(draft.FormError);
        Assert.Equal("Choose another name.", Assert.Single(draft.FieldErrors).Value);
    }

    [Fact]
    public void GeneralFailureUsesServerDetailOrTheOfficialFallback()
    {
        using var draft = new AdminIssueTrackerEditorDraft(Source, [Kind]);
        draft.RecordFailure(new ApiException("bad_gateway", "Tracker unreachable.", 502));
        Assert.Equal("Tracker unreachable.", draft.FormError);
        draft.RecordFailure(new InvalidDataException());
        Assert.Equal("Couldn't save the tracker.", draft.FormError);
    }

    private static AdminPluginField Field(AdminIssueTrackerEditorDraft draft, string key) =>
        draft.Config!.Fields.Single(field => field.Key == key);

    private static void Set(AdminIssueTrackerEditorDraft draft, string key, object value) =>
        draft.Config!.Set(Field(draft, key), value);
}
