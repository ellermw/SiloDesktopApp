using System.Text.Json;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Core.Api;

public sealed partial class AdminUserResourcesApi
{
    private const string Import = "/api/v2/admin/history-imports";
    private const string ImportSources = "/api/v2/admin/history-import-sources";
    public Task<JsonElement> ImportCapabilitiesAsync(MonitorAuthorityLease owner, CancellationToken ct = default) => ReadAsync(owner, Import + "/capabilities", ct);
    public Task<AdminResourcePage> ListImportSourcesAsync(MonitorAuthorityLease owner, string? cursor = null, CancellationToken ct = default) => PageAsync(owner, ImportSources, cursor, Id, ct);
    public Task<AdminResourceDocument> GetImportSourceAsync(MonitorAuthorityLease owner, string id, CancellationToken ct = default) => DocumentAsync(owner, ImportSources + "/" + NumericId(id), id, ct);
    public async Task<AdminResourceDocument> CreateImportSourceAsync(MonitorAuthorityLease owner, JsonElement body, CancellationToken ct = default)
    {
        ValidateSource(body, true);
        var result = await SendAsync(owner, HttpMethod.Post, ImportSources, body, ct: ct).ConfigureAwait(false);
        string id; try { id = NumericId(result.Body.Text("id")); } catch { throw new AdminResourceOutcomeUnknownException(); }
        if (!Services.Admin.AdminValidators.IsStrong(result.ETag)) throw new AdminResourceOutcomeUnknownException();
        return Bind(owner, result, ImportSources + "/" + id);
    }
    public Task<AdminResourceDocument> SaveImportSourceAsync(MonitorAuthorityLease owner, AdminResourceDocument editor, JsonElement body, CancellationToken ct = default)
    {
        var path = ImportSources + "/" + NumericId(editor.Value.Text("id")); editor.RequireOwner(owner, path); ValidateSource(body, false);
        if (editor.Value.Flag("has_admin_token") && (body.Text("base_url", editor.Value.Text("base_url")) != editor.Value.Text("base_url") || body.Text("system_id", editor.Value.Text("system_id")) != editor.Value.Text("system_id")) && body.Member("admin_token") == null)
            throw new ArgumentException("Replace or explicitly clear the saved credential when changing the source address.");
        return SaveDocumentAsync(owner, editor, path, body, ct);
    }
    public Task DeleteImportSourceAsync(MonitorAuthorityLease owner, AdminResourceDocument editor, CancellationToken ct = default)
    {
        var path = ImportSources + "/" + NumericId(editor.Value.Text("id")); editor.RequireOwner(owner, path); return SendAsync(owner, HttpMethod.Delete, path, etag: editor.ETag, ct: ct);
    }
    public async Task<AdminResourceDocument> SetImportTokenAsync(MonitorAuthorityLease owner, AdminResourceDocument editor, string token, CancellationToken ct = default)
    {
        var id = NumericId(editor.Value.Text("id")); editor.RequireOwner(owner, ImportSources + "/" + id);
        if (string.IsNullOrWhiteSpace(token) || token.Length > 64 * 1024) throw new ArgumentException("Enter the replacement credential.");
        var result = await SendAsync(owner, HttpMethod.Put, Import + "/sources/" + id + "/token", new { token }, editor.ETag, ct).ConfigureAwait(false);
        if (result.Body.Text("id") != id || !Services.Admin.AdminValidators.IsStrong(result.ETag)) throw new AdminResourceOutcomeUnknownException();
        return Bind(owner, result, editor.Path);
    }
    public async Task ClearImportTokenAsync(MonitorAuthorityLease owner, AdminResourceDocument editor, CancellationToken ct = default)
    {
        var id = NumericId(editor.Value.Text("id")); editor.RequireOwner(owner, ImportSources + "/" + id);
        await SendAsync(owner, HttpMethod.Delete, Import + "/sources/" + id + "/token", etag: editor.ETag, ct: ct).ConfigureAwait(false);
    }
    public async Task<string> ImportPlexLoginAsync(MonitorAuthorityLease owner, string username, string password, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password)) throw new ArgumentException("Enter Plex sign-in details.");
        var result = await SendAsync(owner, HttpMethod.Post, Import + "/plex/login", new { username, password }, ct: ct).ConfigureAwait(false);
        var token = result.Body.Text("token"); if (token.Length == 0) throw new AdminResourceOutcomeUnknownException(); return token;
    }
    public Task<AdminResourcePage> ListImportMappingsAsync(MonitorAuthorityLease owner, string source, string? cursor = null, CancellationToken ct = default) =>
        PageAsync(owner, Import + "/mappings?source_id=" + NumericId(source), cursor, Id, ct);
    public Task<AdminResourceDocument> GetImportMappingAsync(MonitorAuthorityLease owner, string id, CancellationToken ct = default) => DocumentAsync(owner, Import + "/mappings/" + NumericId(id), id, ct);
    // A guarded run must use the same destination that was rendered, even if an
    // account or profile is renamed without changing its ID in the meantime.
    public async Task<IReadOnlyList<AdminResourceDocument>> LoadImportMappingsAsync(MonitorAuthorityLease owner,
        string source, bool guarded, CancellationToken ct = default)
    {
        var rows = await ConfigurationAsync(owner, cursor => ListImportMappingsAsync(owner, source, cursor, ct)).ConfigureAwait(false);
        var documents = new List<AdminResourceDocument>(rows.Count);
        var tags = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var id = NumericId(row.Text("id"));
            var path = Import + "/mappings/" + id;
            var tag = row.Text("etag");
            var document = guarded && row.Member("etag") == null
                ? await GetImportMappingAsync(owner, id, ct).ConfigureAwait(false)
                : new AdminResourceDocument(row, tag, path, owner.Epoch, owner.AccountId) { Authority = owner.Owner };
            var value = document.Value;
            if (row.Text("source_id") != source || value.Text("source_id") != source ||
                string.IsNullOrWhiteSpace(value.Text("external_user_id")) ||
                string.IsNullOrWhiteSpace(value.Text("silo_profile_id")))
                throw new InvalidDataException("Invalid import mapping destination.");
            NumericId(value.Text("silo_user_id"));
            if (guarded && (!document.CanWrite || !tags.Add(document.ETag!)))
                throw new InvalidDataException("Invalid import mapping validator.");
            documents.Add(document);
        }
        owner.ThrowIfRetired();
        return documents.AsReadOnly();
    }

    public async Task<AdminResourceDocument> UpdateImportMappingProfileAsync(MonitorAuthorityLease owner,
        AdminResourceDocument editor, string profile, string name, CancellationToken ct = default)
    {
        var original = editor.Value;
        var path = Import + "/mappings/" + NumericId(original.Text("id"));
        Segment(profile);
        if (string.IsNullOrWhiteSpace(name) || profile == original.Text("silo_profile_id"))
            throw new ArgumentException("Choose another named profile.");
        var saved = await SaveDocumentAsync(owner, editor, path,
            new { silo_profile_id = profile, expected_profile_name = name }, ct).ConfigureAwait(false);
        if (saved.Value.Text("source_id") != original.Text("source_id") ||
            saved.Value.Text("external_user_id") != original.Text("external_user_id") ||
            saved.Value.Text("silo_user_id") != original.Text("silo_user_id") ||
            saved.Value.Text("silo_profile_id") != profile ||
            saved.Value.Text("silo_profile_name") is { Length: > 0 } returnedName && returnedName != name)
            throw new AdminResourceOutcomeUnknownException();
        return saved;
    }

    public async Task<JsonElement> CreateImportMappingAsync(MonitorAuthorityLease owner, string source, string external, string externalName, string user, string profile, CancellationToken ct = default)
    {
        NumericId(source); NumericId(user); Segment(external); Segment(profile);
        var result = await SendAsync(owner, HttpMethod.Post, Import + "/mappings", new { source_id = source, external_user_id = external, external_user_name = externalName, silo_user_id = user, silo_profile_id = profile }, ct: ct).ConfigureAwait(false);
        if (result.Body.Text("source_id") != source || result.Body.Text("external_user_id") != external || result.Body.Text("silo_user_id") != user || result.Body.Text("silo_profile_id") != profile) throw new AdminResourceOutcomeUnknownException();
        return result.Body;
    }
    public Task DeleteImportMappingAsync(MonitorAuthorityLease owner, AdminResourceDocument editor, CancellationToken ct = default)
    {
        var path = Import + "/mappings/" + NumericId(editor.Value.Text("id")); editor.RequireOwner(owner, path); return SendAsync(owner, HttpMethod.Delete, path, etag: editor.ETag, ct: ct);
    }
    public Task<AdminResourcePage> DiscoverImportUsersAsync(MonitorAuthorityLease owner, string source, string? cursor = null, CancellationToken ct = default) =>
        PageAsync(owner, Import + "/sources/" + NumericId(source) + "/users", cursor, Id, ct);
    public static object? RunBody(string sourceType, int? lookbackHours, bool supported, int maximum,
        IReadOnlyList<string>? mappingEtags = null)
    {
        if (mappingEtags != null && (mappingEtags.Count is < 1 or > 200 ||
            mappingEtags.Any(tag => !Services.Admin.AdminValidators.IsStrong(tag)) ||
            mappingEtags.Distinct(StringComparer.Ordinal).Count() != mappingEtags.Count))
            throw new ArgumentException("Review the displayed import destinations.");
        if (lookbackHours == null) return mappingEtags == null ? null : new { mapping_etags = mappingEtags };
        if (sourceType != "jellyfin" || !supported || lookbackHours < 1 || lookbackHours > Math.Min(maximum, 8760)) throw new ArgumentException("Lookback requires a supported Jellyfin source and an allowed whole-hour window.");
        return mappingEtags == null ? new { lookback_hours = lookbackHours.Value }
            : new { lookback_hours = lookbackHours.Value, mapping_etags = mappingEtags };
    }
    public async Task<AdminImportReceipt> StartImportAsync(MonitorAuthorityLease owner, string mapping, string sourceType, int? hours, bool lookbackSupported, int maximum,
        CancellationToken ct = default, AdminResourceDocument? displayedMapping = null)
    {
        var path = Import + "/mappings/" + NumericId(mapping);
        displayedMapping?.RequireOwner(owner, path);
        var body = RunBody(sourceType, hours, lookbackSupported, maximum,
            displayedMapping == null ? null : [displayedMapping.ETag!]);
        var result = await SendAsync(owner, HttpMethod.Post, path + "/run", body, ct: ct).ConfigureAwait(false);
        if (displayedMapping != null) RequireRunDestination(result.Body, displayedMapping);
        return Receipt(result, requireLocation: true);
    }
    private static void RequireRunDestination(JsonElement run, AdminResourceDocument mapping)
    {
        if (run.Text("mapping_id") != mapping.Value.Text("id") || run.Text("profile_id") != mapping.Value.Text("silo_profile_id"))
            throw new AdminResourceOutcomeUnknownException();
    }
    public async Task<JsonElement> BulkImportAsync(MonitorAuthorityLease owner, string source, string sourceType, int? hours, bool lookbackSupported, int maximum,
        CancellationToken ct = default, IReadOnlyList<AdminResourceDocument>? displayedMappings = null)
    {
        var reviewed = new Dictionary<string, AdminResourceDocument>(StringComparer.Ordinal);
        var tags = displayedMappings?.Select(mapping =>
        {
            var id = NumericId(mapping.Value.Text("id"));
            mapping.RequireOwner(owner, Import + "/mappings/" + id);
            if (mapping.Value.Text("source_id") != source) throw new ArgumentException("Mapping belongs to a different source.");
            reviewed.Add(id, mapping);
            return mapping.ETag!;
        }).ToArray();
        var body = RunBody(sourceType, hours, lookbackSupported, maximum, tags);
        var result = await SendAsync(owner, HttpMethod.Post, Import + "/sources/" + NumericId(source) + "/bulk-run", body, ct: ct).ConfigureAwait(false);
        var outcomes = result.Body.Rows("outcomes");
        if (result.Body.Member("outcomes")?.ValueKind != JsonValueKind.Array || outcomes.Count > 200 || outcomes.Select(x => x.Text("mapping_id")).Distinct().Count() != outcomes.Count ||
            outcomes.Any(x => string.IsNullOrEmpty(x.Text("mapping_id")) || x.Text("status") is not ("accepted" or "active" or "failed")) ||
            outcomes.Count(x => x.Text("status") == "accepted") != result.Body.Number("accepted", -1) || outcomes.Count(x => x.Text("status") == "active") != result.Body.Number("active", -1) || outcomes.Count(x => x.Text("status") == "failed") != result.Body.Number("failed", -1)) throw new AdminResourceOutcomeUnknownException();
        if (displayedMappings != null && (outcomes.Count != reviewed.Count || outcomes.Any(x => !reviewed.ContainsKey(x.Text("mapping_id")))))
            throw new AdminResourceOutcomeUnknownException();
        var runDestinations = new Dictionary<string, (string Mapping, string Profile)>(StringComparer.Ordinal);
        foreach (var outcome in outcomes.Where(x => x.Text("status") is "accepted" or "active"))
        {
            if (outcome.Member("run") is not { ValueKind: JsonValueKind.Object } run || outcome.Text("location") != ReceiptPath(run))
                throw new AdminResourceOutcomeUnknownException();
            if (displayedMappings == null) continue;
            // An active run may predate the reviewed profile, but a durable run has only one destination.
            var runId = run.Text("id");
            var destination = (run.Text("mapping_id"), run.Text("profile_id"));
            if (runDestinations.TryGetValue(runId, out var previous) && previous != destination)
                throw new AdminResourceOutcomeUnknownException();
            runDestinations[runId] = destination;
            if (outcome.Text("status") == "accepted")
                RequireRunDestination(run, reviewed[outcome.Text("mapping_id")]);
        }
        return result.Body;
    }
    public Task<AdminResourcePage> ListImportRunsAsync(MonitorAuthorityLease owner, string source, string? cursor = null, CancellationToken ct = default) =>
        PageAsync(owner, Import + "/runs?source_id=" + NumericId(source), cursor, Id, ct, 50);
    public async Task<AdminImportReceipt> GetImportRunAsync(MonitorAuthorityLease owner, string id, CancellationToken ct = default)
    {
        var result = await SendAsync(owner, HttpMethod.Get, RunPath(id), ct: ct).ConfigureAwait(false);
        if (result.Body.Text("id") != id) throw new InvalidDataException("Import run identity changed.");
        return Receipt(result, false);
    }
    public async Task<AdminImportReceipt> CancelImportRunAsync(MonitorAuthorityLease owner, string id, CancellationToken ct = default)
    {
        var result = await SendAsync(owner, HttpMethod.Post, RunPath(id) + "/cancel", ct: ct).ConfigureAwait(false);
        if (result.Body.Text("id") != id) throw new AdminResourceOutcomeUnknownException(); return Receipt(result, result.Status == 202);
    }
    private static string RunPath(string id) => Import + "/runs/" + Segment(id);
    private static string ReceiptPath(JsonElement run)
    {
        try { return RunPath(run.Text("id")); } catch { throw new AdminResourceOutcomeUnknownException(); }
    }
    private static AdminImportReceipt Receipt(AdminResourceResponse response, bool requireLocation)
    {
        var path = ReceiptPath(response.Body);
        if ((requireLocation || response.Location != null) && response.Location != path || response.Body.Member("terminal")?.ValueKind is not (JsonValueKind.True or JsonValueKind.False) || response.Body.Member("cancelable")?.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new AdminResourceOutcomeUnknownException();
        return new(response.Body, path, response.RetryAfter);
    }
    private static void ValidateSource(JsonElement body, bool creating)
    {
        if (string.IsNullOrWhiteSpace(body.Text("name")) || !Uri.TryCreate(body.Text("base_url"), UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https") || url.UserInfo.Length != 0 || url.Query.Length != 0 || url.Fragment.Length != 0)
            throw new ArgumentException("Enter a name and an HTTP(S) source address without credentials, query or fragment.");
        if (creating && body.Text("source_type") is not ("emby" or "jellyfin" or "plex")) throw new ArgumentException("Choose Jellyfin, Emby or Plex.");
    }
}
