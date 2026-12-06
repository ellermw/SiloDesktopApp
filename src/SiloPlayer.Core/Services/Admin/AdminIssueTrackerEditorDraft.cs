using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

public sealed record AdminIssueTrackerRequestServer(string Id, string Name, string PluginId);

/// <summary>One tracker editor, with the connection and validator captured when the dialog opened.</summary>
public sealed class AdminIssueTrackerEditorDraft : IDisposable
{
    private readonly AdminIssueTrackerConnection? _source;
    private bool _disposed;

    public AdminIssueTrackerEditorDraft(AdminIssueTrackerConnection? source, IReadOnlyList<AdminIssueTrackerKind> kinds)
    {
        _source = source;
        Kinds = kinds;
        Kind = source == null ? kinds.FirstOrDefault() : kinds.FirstOrDefault(kind =>
            kind.PluginId == source.PluginId && kind.CapabilityId == source.CapabilityId);
        Name = source?.Name ?? "";
        BaseUrl = source?.BaseUrl ?? "";
        RequestServerId = source?.RequestIntegrationId ?? "";
        MatchByEmail = source?.MatchByEmail ?? false;
        RelayComments = source?.RelayComments ?? false;
        ShowTrackerMessages = source?.ShowTrackerMessages ?? false;
        Enabled = source?.Enabled ?? true;
        Config = CreateConfig(Kind, source);
    }

    public IReadOnlyList<AdminIssueTrackerKind> Kinds { get; }
    public AdminIssueTrackerKind? Kind { get; private set; }
    public AdminPluginConfigDraft? Config { get; private set; }
    public bool Editing => _source != null;
    public string? MissingPlugin => Editing && Kind == null ? _source!.PluginId : null;
    public string? ETag => _source?.ETag;
    public bool ApiKeyStored => _source?.ApiKeySet == true;
    public string Name { get; set; }
    public string BaseUrl { get; set; }
    public string ApiKey { private get; set; } = "";
    public string RequestServerId { get; set; }
    public bool Borrowing => RequestServerId.Length > 0;
    public bool MatchByEmail { get; set; }
    /// <summary>Official #5828: share comments with the tracker. Only sent for a kind that relays messages.</summary>
    public bool RelayComments { get; set; }
    /// <summary>Official #5828: show reporters the tracker's messages. Only sent for a kind that relays messages.</summary>
    public bool ShowTrackerMessages { get; set; }
    /// <summary>The two switches show only for a kind whose plugin relays messages.</summary>
    public bool RelaysMessages => Kind is { RelaysMessages: true };

    /// <summary>
    /// WebUI <c>categoriesNote</c>: which issue categories the chosen tracker takes, listed the way <c>joinList</c> does (unit list: "Video, Audio"),
    /// or null when it takes every category.
    /// </summary>
    public string? CategoriesNote => Kind is { TrackerCategories.Count: > 0 } kind
        ? AdminIssuesText.T("web.admin.issues.trackers.editor.categoriesNote", new { categories = string.Join(", ", kind.TrackerCategories.Select(IssueText.CategoryLabel)) })
        : null;
    public bool Enabled { get; set; }
    public bool Saving { get; private set; }
    public bool Conflict { get; private set; }
    public IReadOnlyDictionary<string, string> FieldErrors { get; private set; } = new Dictionary<string, string>();
    public string? FormError { get; private set; }

    private bool SendsConfig => !Editing || Config?.HasEditedValues == true;
    private bool SendsSettings => SendsConfig || Config?.ClearSecrets.Count > 0;
    public bool CanSave => !_disposed && !Saving && !Conflict && (Kind != null || !SendsSettings) &&
        !string.IsNullOrWhiteSpace(Name) &&
        (Borrowing || Kind is not { BaseUrlOptional: false } || !string.IsNullOrWhiteSpace(BaseUrl)) &&
        (Borrowing || Kind is not { ApiKeyOptional: false } || ApiKeyStored || !string.IsNullOrWhiteSpace(ApiKey)) &&
        (!SendsSettings || Config?.Errors().Count is null or 0);

    public bool SelectKind(AdminIssueTrackerKind kind)
    {
        if (Editing || _disposed || Saving) return false;
        var selected = Kinds.FirstOrDefault(candidate => candidate.PluginId == kind.PluginId && candidate.CapabilityId == kind.CapabilityId);
        if (selected == null || ReferenceEquals(Kind, selected)) return false;
        Kind = selected;
        BaseUrl = ApiKey = RequestServerId = "";
        Config?.Dispose();
        Config = CreateConfig(selected, null);
        ClearFailure();
        return true;
    }

    public IReadOnlyList<AdminIssueTrackerRequestServer> Borrowable(IReadOnlyList<AdminIssueTrackerRequestServer> servers) =>
        Kind is { } kind ? servers.Where(server => server.PluginId == kind.PluginId).ToArray() : [];

    public static async Task<IReadOnlyList<AdminIssueTrackerRequestServer>> ReadRequestServersAsync(
        AdminRequestsApi requests, AdminPluginsApi plugins, MonitorAuthorityLease owner, CancellationToken ct = default)
    {
        var installations = plugins.InstallationsAsync(owner, ct);
        var integrations = requests.ListIntegrationsAsync(owner, ct);
        await Task.WhenAll(installations, integrations).ConfigureAwait(false);
        var pluginIds = installations.Result.ToDictionary(row => row.Id, row => row.PluginId, StringComparer.Ordinal);
        return integrations.Result.Select(row =>
        {
            var value = row.Value;
            var installation = AdminRequestJson.Text(value, "installation_id");
            return new AdminIssueTrackerRequestServer(AdminRequestJson.Text(value, "id"), AdminRequestJson.Text(value, "name"),
                pluginIds.GetValueOrDefault(installation, ""));
        }).Where(server => server.PluginId.Length > 0).ToArray();
    }

    internal AdminIssueTrackerConnectionCreate Build()
    {
        var schemaWrite = SendsConfig ? Config?.Build(explicitClears: Editing) : null;
        var values = schemaWrite?.Value ?? (SendsConfig ? new Dictionary<string, JsonElement>() : null);
        if (values != null)
            foreach (var key in values.Keys.ToArray())
                if (values[key].ValueKind == JsonValueKind.String && values[key].GetString() == "")
                    values[key] = JsonSerializer.SerializeToElement<object?>(null);
        return new AdminIssueTrackerConnectionCreate
        {
            PluginId = Kind?.PluginId ?? _source?.PluginId ?? "",
            CapabilityId = Kind?.CapabilityId ?? _source?.CapabilityId ?? "",
            Name = Name.Trim(),
            BaseUrl = Borrowing ? null : BaseUrl.Trim(),
            ApiKey = Borrowing || string.IsNullOrWhiteSpace(ApiKey) ? null : ApiKey.Trim(),
            Config = values,
            ClearSecrets = Editing && Config is { ClearSecrets.Count: > 0 } config ? config.ClearSecrets : null,
            Enabled = Enabled,
            MatchByEmail = Kind == null ? null : Kind.MatchesReportersByEmail && MatchByEmail,
            // An older server refuses a member it does not know (422): the two switches go only when the kind says it relays messages.
            RelayComments = Kind is { RelaysMessages: true } ? RelayComments : null,
            ShowTrackerMessages = Kind is { RelaysMessages: true } ? ShowTrackerMessages : null,
            RequestIntegrationId = Borrowing ? RequestServerId : string.IsNullOrEmpty(_source?.RequestIntegrationId) ? null : "",
        };
    }

    public async Task<bool> SaveAsync(AdminIssuesApi api, MonitorAuthorityLease owner)
    {
        if (!CanSave || !owner.IsCurrent) return false;
        Saving = true;
        ClearFailure();
        AdminIssueTrackerConnectionCreate? body = null;
        try
        {
            body = Build();
            if (_source == null) await api.CreateTrackerConnectionAsync(owner, body).ConfigureAwait(false);
            else await api.UpdateTrackerConnectionAsync(owner, _source.Id, ETag, body).ConfigureAwait(false);
            return owner.IsCurrent;
        }
        catch (Exception error)
        {
            if (owner.IsCurrent && !_disposed) RecordFailure(error);
            return false;
        }
        finally
        {
            if (body?.Config is Dictionary<string, JsonElement> values) values.Clear();
            Saving = false;
        }
    }

    internal void RecordFailure(Exception error)
    {
        ClearFailure();
        Conflict = AdminIssuesApi.IsEditConflict(error);
        if (Conflict) return;
        var fields = AdminIssuesApi.IssueTrackerFieldErrors(error);
        FieldErrors = fields.ToDictionary(field => field.Key, field => Redact(field.Value), StringComparer.Ordinal);
        var form = AdminIssuesApi.IssueTrackerFormError(error);
        if (form != null) FormError = Redact(form);
        else if (fields.Count == 0)
        {
            var reload = AdminIssuesText.T("web.admin.issues.errors.reloadFirst");
            FormError = error switch
            {
                ApiException api => Redact(ApiProblemText.Display(api)),
                InvalidOperationException invalid when invalid.Message == reload => reload,
                _ => AdminIssuesText.T("web.admin.issues.trackers.editor.saveFailed"),
            };
        }
    }

    private string Redact(string text)
    {
        var config = Config;
        IEnumerable<string?> values = config == null ? [] : config.Fields.Where(AdminPluginConfigDraft.IsSecret).Select(field => config.Get(field) as string);
        foreach (var value in values.Append(ApiKey))
        {
            if (string.IsNullOrWhiteSpace(value)) continue;
            text = text.Replace(value, "••••", StringComparison.Ordinal);
            if (value.Trim() != value) text = text.Replace(value.Trim(), "••••", StringComparison.Ordinal);
        }
        return text;
    }

    private void ClearFailure()
    {
        FormError = null;
        FieldErrors = new Dictionary<string, string>();
    }

    private static AdminPluginConfigDraft? CreateConfig(AdminIssueTrackerKind? kind, AdminIssueTrackerConnection? source)
    {
        if (kind?.ConnectionSchema is not { } schema) return null;
        return new AdminPluginConfigDraft(
            new AdminPluginSchema
            {
                Key = schema.Key, Title = schema.Title, Description = schema.Description,
                JsonSchema = schema.JsonSchema, Required = schema.Required, AdminForm = schema.AdminForm,
            },
            source == null ? null : new AdminPluginConfig
            {
                Key = schema.Key, Value = new Dictionary<string, JsonElement>(source.Config),
                ConfiguredSecrets = [.. source.SecretConfigSet],
            });
    }

    public void Dispose()
    {
        _disposed = true;
        ApiKey = "";
        Config?.Dispose();
        ClearFailure();
    }
}
