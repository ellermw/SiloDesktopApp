using System.Text.Json;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Models.Collections;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>Page-owned authority, single-write gate and bounded reads. No background catalog walk or permanent polling.</summary>
public sealed class AdminCollectionsController : IDisposable
{
    private readonly AdminCollectionsApi _api;
    private readonly AdminLibrariesApi _libraries;
    private readonly object _stateGate = new();
    private int _readGeneration;
    private CancellationTokenSource? _reads;
    public AdminAuthorityLifetime Lifetime { get; }
    public MonitorAuthorityLease? Owner => Lifetime.Owner;
    public AdminCollectionsList? List { get; private set; }
    public AdminCollectionsBoard? Board { get; private set; }
    public IReadOnlyList<AdminLibrary> Libraries { get; private set; } = [];
    public AdminCollectionsCapabilities? Capabilities { get; private set; }
    public AdminCollectionSnapshot? Editor { get; private set; }
    public JsonObject? Draft { get; private set; }
    /// <summary>The MDBList link as typed or shown (with an MDBList link's order taken out for a saved list).</summary>
    public string MdbListTypedLink { get; private set; } = "";
    /// <summary>An MDBList list's order, kept apart from its link (official <c>mdblistOrder</c>, silo-server #5933).</summary>
    public MDBListFeedOrder MdbListOrder { get; private set; } = MDBListFeedOrder.Rank;
    private string _mdbListStoredLink = "";
    private string _mdbListStoredSourceUrl = "";
    private string _mdbListInitialLink = "";
    private MDBListFeedOrder _mdbListInitialOrder = MDBListFeedOrder.Rank;
    private string _mdbListPreviousLink = "";
    private string? _savedDraft;
    private string? _createdId;
    /// <summary>A create the server confirmed. While its canonical editor cannot be read, Save reloads this identity and never creates again.</summary>
    public string? CreatedId { get { lock (_stateGate) return _createdId; } }
    /// <summary>The starter-pack job this page observes. It belongs to the current authority and is dropped with it.</summary>
    public string? StarterJobId { get; private set; }
    public int StarterJobReads { get; private set; }
    /// <summary>Remembers a job only for the authority that queued it. False when that authority has retired or been replaced since: the id then belongs to nobody and must not block deletes or starter packs.</summary>
    public bool BeginStarterJob(MonitorAuthorityLease? owner, string id)
    {
        var current = Owner;
        lock (_stateGate)
        {
            // Retirement flips IsCurrent before it clears this state, so a lease that is current here is cleared with the page, never stranded.
            if (owner is not { IsCurrent: true } || !ReferenceEquals(owner, current)) return false;
            StarterJobId = id; StarterJobReads = 0; return true;
        }
    }
    public bool BeginStarterJob(string id) => BeginStarterJob(Owner, id);
    public int CountStarterJobRead() { lock (_stateGate) return ++StarterJobReads; }
    public void EndStarterJob() { lock (_stateGate) { StarterJobId = null; StarterJobReads = 0; } }
    /// <summary>A follow-up step of a confirmed save that failed (for example hiding an imported list). The collection exists; the page says what still holds.</summary>
    public string? SaveWarning { get; private set; }
    public bool OutcomeUnknown { get; private set; }
    public bool Dirty => Owner?.IsCurrent == true && Draft != null && Draft.ToJsonString() != _savedDraft;
    public bool Busy { get; private set; }
    public bool Loading { get; private set; }
    public string? Error { get; private set; }
    public event Action? Retired;

    public AdminCollectionsController(AdminCollectionsApi api, AdminLibrariesApi libraries, AdminMonitorAuthority authority)
    {
        _api = api; _libraries = libraries; Lifetime = new(authority);
        Lifetime.Retired += OnRetired;
    }
    private void Clear() { lock (_stateGate) { ++_readGeneration; _reads?.Cancel(); _reads = null; List = null; Board = null; Libraries = []; Capabilities = null; Editor = null; Draft = null; _savedDraft = null; _createdId = null; ResetMdbListStateCore(); StarterJobId = null; StarterJobReads = 0; OutcomeUnknown = false; SaveWarning = null; Error = null; Loading = false; } }
    private (int Generation, CancellationTokenSource Reads) BeginRead(MonitorAuthorityLease owner)
    {
        lock (_stateGate)
        {
            _reads?.Cancel(); var reads = CancellationTokenSource.CreateLinkedTokenSource(owner.Token); _reads = reads;
            return (++_readGeneration, reads);
        }
    }
    private void OnRetired() { Clear(); Retired?.Invoke(); }
    public void Suspend() { Lifetime.Retire(); Clear(); }
    public void Open() { Lifetime.Resume(); Lifetime.Open(); }
    public async Task LoadAsync(string? library, bool arrange, bool editorOnly = false)
    {
        var owner = Owner ?? throw new MonitorAuthorityRetiredException();
        var (generation, reads) = BeginRead(owner);
        lock (_stateGate) { Loading = true; Error = null; }
        try
        {
            var capabilities = await _api.CapabilitiesAsync(owner, reads.Token).ConfigureAwait(false);
            var libraries = await _libraries.ListAsync(owner, reads.Token).ConfigureAwait(false);
            if (!libraries.IsComplete) throw new InvalidDataException("Libraries could not be completely read.");
            lock (_stateGate) { owner.ThrowIfRetired(); if (generation != _readGeneration) return; Capabilities = capabilities; Libraries = libraries.Items; }
            library ??= arrange ? libraries.Items.FirstOrDefault()?.Id : null;
            var board = arrange && library != null && capabilities.Groups ? await _api.BoardAsync(owner, library, reads.Token).ConfigureAwait(false) : null;
            var list = editorOnly ? new AdminCollectionsList() : board?.List ?? await _api.ListAsync(owner, library, reads.Token).ConfigureAwait(false);
            lock (_stateGate)
            {
                owner.ThrowIfRetired();
                if (generation != _readGeneration) return;
                Capabilities = capabilities; Libraries = libraries.Items; Board = board; List = list;
                // Only a re-read of the canonical list answers a lost create; an editor-only load reads none.
                if (!editorOnly) OutcomeUnknown = false;
            }
        }
        finally { lock (_stateGate) { if (generation == _readGeneration && owner.IsCurrent) Loading = false; if (ReferenceEquals(_reads, reads)) _reads = null; } reads.Dispose(); }
    }
    private static readonly string[] EditableFields = ["title", "description", "slug", "library_ids", "collection_type", "visibility", "query_definition", "sort_config", "source_config", "source_url", "sync_schedule", "hide_watched"];
    public async Task EditAsync(string? id, string kind = "manual", string? library = null, string? importSource = null, bool refreshCapabilities = false)
    {
        // A confirmed create whose canonical read failed is reloaded by identity. A fresh draft here would create it again.
        lock (_stateGate) { if (id == null && Editor == null && _createdId != null) id = _createdId; }
        var owner = Owner ?? throw new MonitorAuthorityRetiredException(); var (generation, reads) = BeginRead(owner);
        try
        {
        // Only what the page has already read can be stale.
        if (refreshCapabilities && Capabilities != null)
        {
            var capabilities = await _api.CapabilitiesAsync(owner, reads.Token).ConfigureAwait(false);
            lock (_stateGate) { owner.ThrowIfRetired(); if (generation != _readGeneration) return; Capabilities = capabilities; }
        }
        var editor = id == null ? null : await _api.GetAsync(owner, id, reads.Token).ConfigureAwait(false);
        var draft = new JsonObject();
        if (editor != null)
        {
            foreach (var key in EditableFields) if (editor.Value.TryGetPropertyValue(key, out var value)) draft[key] = value?.DeepClone();
            if (draft["library_ids"] is not JsonArray { Count: > 0 } && editor.Value["library_id"] is { } lib) draft["library_ids"] = new JsonArray(lib.DeepClone());
        }
        else
        {
            draft = new() { ["title"] = "", ["description"] = "", ["collection_type"] = kind == "synced" ? "mdblist" : kind, ["visibility"] = "visible", ["library_ids"] = library == null ? new JsonArray() : new JsonArray(library),
                // Smart rules name their own libraries (none: every library). Opened from a library, a new one starts there.
                ["query_definition"] = new JsonObject { ["library_ids"] = AdminCollectionsApi.RuleLibraryIds(library == null ? new JsonArray() : new JsonArray(library)), ["match"] = "all", ["groups"] = new JsonArray() }, ["sort_config"] = new JsonObject(), ["source_config"] = new JsonObject() };
            // A new synced list is an import, which takes no such switch.
            if (kind != "synced" && Capabilities?.HideWatched == true) draft["hide_watched"] = false;
            if (kind == "synced")
            {
                var requested = importSource == "tmdb_chart" ? "tmdb" : importSource;
                var source = requested != null && Capabilities?.ImportSources.Contains(requested) == true ? requested : Capabilities?.ImportSources.FirstOrDefault() ?? "mdblist";
                draft["collection_type"] = source == "mdblist" ? "mdblist" : "tmdb";
                draft["source_config"] = new JsonObject { ["mode"] = source == "mdblist" ? "mdblist_json" : source == "tmdb_list" ? "tmdb_list" : "tmdb_preset" };
            }
        }
        lock (_stateGate)
        {
            owner.ThrowIfRetired(); if (generation != _readGeneration) return;
            Editor = editor; _createdId = editor == null ? null : AdminCollectionsApi.CanonicalId(editor.Value["id"]);
            // Reading a collection answers its own state. A fresh draft answers nothing about a create whose outcome is unknown.
            if (editor != null) OutcomeUnknown = false;
            Draft = draft; _savedDraft = draft.ToJsonString();
            InitializeMdbListState();
        }
        }
        finally { lock (_stateGate) { if (ReferenceEquals(_reads, reads)) _reads = null; } reads.Dispose(); }
    }
    /// <summary>Reload the open editor: the saved collection, or the confirmed create whose canonical read failed, or a fresh draft. What the server takes is read again with it.</summary>
    public Task ReloadEditorAsync(string kind = "manual", string? library = null, string? importSource = null) =>
        EditAsync(Editor == null ? null : AdminCollectionsApi.CanonicalId(Editor.Value["id"]), kind, library, importSource, refreshCapabilities: true);
    /// <summary>
    /// The conflict review's read: what the server takes now and its copy of the collection. A field it no longer takes leaves the draft,
    /// so it is neither offered for keeping nor sent.
    /// </summary>
    public async Task<AdminCollectionSnapshot> ReadForReviewAsync(string id)
    {
        var owner = Owner ?? throw new MonitorAuthorityRetiredException();
        var capabilities = await _api.CapabilitiesAsync(owner, owner.Token).ConfigureAwait(false);
        var latest = await _api.GetAsync(owner, id, owner.Token).ConfigureAwait(false);
        lock (_stateGate)
        {
            owner.ThrowIfRetired();
            Capabilities = capabilities;
            foreach (var field in EditableFields.Where(field => !Takes(field)))
            {
                Draft?.Remove(field);
                if (_savedDraft != null && JsonNode.Parse(_savedDraft) is JsonObject saved && saved.Remove(field)) _savedDraft = saved.ToJsonString();
            }
        }
        return latest;
    }
    /// <summary>False for a member an older server refuses.</summary>
    private bool Takes(string field) => field != "hide_watched" || Capabilities?.HideWatched == true;
    public void CloseEditor() { lock (_stateGate) { ++_readGeneration; _reads?.Cancel(); _reads = null; Editor = null; Draft = null; _savedDraft = null; _createdId = null; ResetMdbListStateCore(); SaveWarning = null; } }
    public JsonObject? StoredDefaultSort
    {
        get
        {
            if (Draft is null || Draft["sort_config"] is not JsonObject config) return null;
            return config.TryGetPropertyValue("field", out var node) && node is JsonValue value && value.TryGetValue<string>(out var sortField) && !string.IsNullOrWhiteSpace(sortField) ? config : null;
        }
    }
    /// <summary>A stored default sort wins over the rules Order, so changing Order clears it. Other sort settings stay.</summary>
    public static JsonObject WithoutDefaultSort(JsonObject? config)
    {
        var rest = (JsonObject?)config?.DeepClone() ?? new JsonObject();
        rest.Remove("field"); rest.Remove("order");
        return rest;
    }
    public void ClearStoredDefaultSort() { if (Draft != null && Draft["sort_config"] is JsonObject config) Draft["sort_config"] = WithoutDefaultSort(config); }
    /// <summary>The libraries a smart collection draws its titles from. Independent of where it shows; none means every library.</summary>
    public void SetRuleLibraries(IEnumerable<string> libraries)
    {
        if (Draft == null) throw new InvalidOperationException("Open a collection first.");
        var rules = Draft["query_definition"] as JsonObject ?? new JsonObject();
        rules["library_ids"] = AdminCollectionsApi.RuleLibraryIds(new JsonArray(libraries.Distinct().Select(id => (JsonNode?)JsonValue.Create(id)).ToArray()));
        Draft["query_definition"] = rules;
    }
    public void Discard() { if (_savedDraft != null) { Draft = JsonNode.Parse(_savedDraft)!.AsObject(); InitializeMdbListState(); } }

    /// <summary>Updates the MDBList link and its derived order, applying the official link rules to the draft.</summary>
    public void SetMdbListLink(string? raw)
    {
        if (Draft == null) return;
        var next = raw ?? "";
        MdbListOrder = MDBListOrder.AfterLinkChange(_mdbListPreviousLink, next, MdbListOrder, _mdbListStoredLink);
        MdbListTypedLink = next;
        _mdbListPreviousLink = next;
        ApplyMdbListToDraft();
    }

    /// <summary>Updates the MDBList order and applies the official link rules to the draft.</summary>
    public void SetMdbListOrder(MDBListFeedOrder order)
    {
        if (Draft == null) return;
        MdbListOrder = order;
        ApplyMdbListToDraft();
    }

    /// <summary>Clears the MDBList link and order state when switching synced source types on a new draft.</summary>
    public void ResetMdbListState() => ResetMdbListStateCore();

    private void ResetMdbListStateCore()
    {
        MdbListTypedLink = "";
        MdbListOrder = MDBListFeedOrder.Rank;
        _mdbListStoredLink = "";
        _mdbListStoredSourceUrl = "";
        _mdbListInitialLink = "";
        _mdbListInitialOrder = MDBListFeedOrder.Rank;
        _mdbListPreviousLink = "";
    }

    private void InitializeMdbListState()
    {
        if (Draft == null || Draft["collection_type"]?.ToString() != "mdblist")
        {
            ResetMdbListStateCore();
            return;
        }
        if (Editor != null)
        {
            var baselineSourceUrl = Editor.Value["source_url"]?.ToString() ?? "";
            var baselineConfigUrl = Editor.Value["source_config"]?["url"]?.ToString();
            var baselineFollowed = MDBListOrder.FollowedLink(baselineConfigUrl, baselineSourceUrl);
            _mdbListStoredLink = baselineFollowed.Trim();
            _mdbListStoredSourceUrl = baselineSourceUrl.Trim();
            _mdbListInitialOrder = MDBListOrder.Of(baselineFollowed);
            _mdbListInitialLink = MDBListOrder.WithOrder(baselineFollowed, MDBListFeedOrder.Rank);

            var currentFollowed = MDBListOrder.FollowedLink(Draft["source_config"]?["url"]?.ToString(), Draft["source_url"]?.ToString());
            MdbListOrder = MDBListOrder.Of(currentFollowed);
            MdbListTypedLink = MDBListOrder.WithOrder(currentFollowed, MDBListFeedOrder.Rank);
            _mdbListPreviousLink = MdbListTypedLink;
        }
        else
        {
            _mdbListStoredLink = "";
            _mdbListStoredSourceUrl = "";
            _mdbListInitialOrder = MDBListFeedOrder.Rank;
            _mdbListInitialLink = "";
            var current = MDBListOrder.FollowedLink(Draft["source_config"]?["url"]?.ToString(), Draft["source_url"]?.ToString());
            MdbListOrder = MDBListOrder.Of(current);
            MdbListTypedLink = current;
            _mdbListPreviousLink = current;
        }
    }

    private void ApplyMdbListToDraft()
    {
        if (Draft == null) return;
        if (Draft["source_config"] is not JsonObject config) Draft["source_config"] = config = new JsonObject();
        config["mode"] = "mdblist_json";
        if (Editor == null)
        {
            var url = MDBListOrder.WithOrder(CollectionImportPolicy.CleanMDBListLink(MdbListTypedLink), MdbListOrder);
            config["url"] = url;
            Draft["source_url"] = url;
        }
        else
        {
            var url = MDBListOrder.SentSavedLink(MdbListTypedLink, MdbListOrder, _mdbListInitialLink, _mdbListInitialOrder, _mdbListStoredLink);
            var unchanged = string.Equals(url, _mdbListStoredLink, StringComparison.Ordinal);
            config["url"] = url;
            Draft["source_url"] = unchanged && _mdbListStoredSourceUrl.Length > 0 ? _mdbListStoredSourceUrl : url;
        }
    }
    /// <summary>At least one rule has a field, an operator and a filled value. With none, a smart collection would match every title.</summary>
    public static bool HasCompleteRule(QueryDefinition rules) => rules.Groups.Any(group => group.Rules.Any(rule => !string.IsNullOrEmpty(rule.Field) && !string.IsNullOrEmpty(rule.Op) && Filled(rule.Value)));
    private static bool Filled(object? value) => value switch
    {
        null => false,
        string text => !string.IsNullOrWhiteSpace(text),
        JsonElement element => element.ValueKind switch
        {
            JsonValueKind.String => !string.IsNullOrWhiteSpace(element.GetString()),
            JsonValueKind.Array => element.GetArrayLength() > 0 && element.EnumerateArray().All(item => Filled(item)),
            JsonValueKind.Null or JsonValueKind.Undefined => false,
            _ => true
        },
        System.Collections.IEnumerable items => items.Cast<object?>().Any() && items.Cast<object?>().All(Filled),
        _ => true
    };
    public static void NormalizeChart(JsonObject config)
    {
        var preset = config["preset"]?.ToString() ?? "trending";
        if (preset is not ("trending" or "popular" or "top_rated" or "now_playing" or "upcoming" or "airing_today" or "on_the_air")) preset = "trending";
        string[] allowed = preset switch { "trending" => ["movie", "tv", "all"], "now_playing" or "upcoming" => ["movie"], "airing_today" or "on_the_air" => ["tv"], _ => ["movie", "tv"] };
        var media = config["media_type"]?.ToString() ?? "all";
        config["mode"] = "tmdb_preset"; config["preset"] = preset; config["media_type"] = allowed.Contains(media) ? media : allowed[0];
        if (preset != "trending") config.Remove("time_window");
        else if (config["time_window"]?.ToString() is not ("day" or "week")) config["time_window"] = "day";
    }
    public IReadOnlyList<string> ChangedDraftFields() => Draft == null || _savedDraft == null ? [] :
        EditableFields.Where(key => Takes(key) && !JsonNode.DeepEquals(Draft[key], JsonNode.Parse(_savedDraft)![key])).ToArray();
    /// <summary>Explicit review adopts the fresh validator and selected local fields, without sending a write.</summary>
    public void Rebase(AdminCollectionSnapshot latest, IReadOnlySet<string> keepLocal)
    {
        var owner = Owner ?? throw new MonitorAuthorityRetiredException(); owner.ThrowIfRetired(); latest.Owner.ThrowIfRetired();
        if (Editor == null || latest.Path != Editor.Path || latest.Value["id"]?.ToString() != Editor.Value["id"]?.ToString() || latest.Owner.Epoch != owner.Epoch || latest.Owner.AccountId != owner.AccountId)
            throw new MonitorAuthorityRetiredException();
        AdminCollectionsApi.Strong(latest.ETag);
        var next = new JsonObject(); foreach (var key in EditableFields) if (latest.Value.TryGetPropertyValue(key, out var value)) next[key] = value?.DeepClone();
        if (next["library_ids"] is not JsonArray { Count: > 0 } && latest.Value["library_id"] is { } library) next["library_ids"] = new JsonArray(library.DeepClone());
        foreach (var key in EditableFields.Where(key => !Takes(key))) next.Remove(key);
        var baseline = next.ToJsonString();
        foreach (var key in keepLocal.Where(key => EditableFields.Contains(key) && Takes(key))) if (Draft?.TryGetPropertyValue(key, out var value) == true) next[key] = value?.DeepClone();
        Editor = latest; Draft = next; _savedDraft = baseline; OutcomeUnknown = false;
        InitializeMdbListState();
    }
    /// <summary>
    /// After this page's own title change (add, remove, move): the collection's revision moves with its counters, so the fresh validator is adopted and the draft is kept.
    /// Details that changed elsewhere keep the old validator: Save then stops for review instead of overwriting them. No write is sent.
    /// </summary>
    public async Task AdoptOwnChangeAsync()
    {
        var owner = Owner ?? throw new MonitorAuthorityRetiredException(); var editor = Editor;
        var id = AdminCollectionsApi.CanonicalId(editor?.Value["id"]); if (id == null) return;
        var latest = await _api.GetAsync(owner, id, owner.Token).ConfigureAwait(false);
        var details = new JsonObject(); foreach (var key in EditableFields) if (latest.Value.TryGetPropertyValue(key, out var value)) details[key] = value?.DeepClone();
        if (details["library_ids"] is not JsonArray { Count: > 0 } && latest.Value["library_id"] is { } library) details["library_ids"] = new JsonArray(library.DeepClone());
        lock (_stateGate)
        {
            owner.ThrowIfRetired();
            // An editor read or reviewed meanwhile is newer than this answer.
            if (!ReferenceEquals(editor, Editor) || _savedDraft == null || !JsonNode.DeepEquals(details, JsonNode.Parse(_savedDraft))) return;
            Editor = latest;
        }
    }
    public async Task<T> CommandAsync<T>(Func<MonitorAuthorityLease, Task<T>> command)
    {
        if (Busy) throw new InvalidOperationException("A collection change is already in progress.");
        if (OutcomeUnknown) throw new InvalidOperationException("The outcome is unknown. Reload and review before making another change.");
        using var lease = Lifetime.CaptureAction(); Busy = true; Error = null;
        try { var result = await command(lease).ConfigureAwait(false); lease.ThrowIfRetired(); return result; }
        catch (Exception error)
        {
            if (lease.IsCurrent) { Error = Message(error); OutcomeUnknown = error is HttpRequestException or TaskCanceledException or InvalidDataException or JsonException || error is ApiException { StatusCode: >= 500 }; }
            throw;
        }
        finally { Busy = false; }
    }
    public static string Message(Exception error) => error switch
    {
        ApiException { StatusCode: 412 } => "It changed since you opened this. Reload and review before trying again.",
        ApiException { StatusCode: 409 } => "The collection changed or is used by a section. Reload and review it.",
        ApiException { StatusCode: 401 or 403 } => "Administrator access is required. Sign in again.",
        // A rejected request (duplicate name, bad schedule, bad link, bad rule) says why, as the official page does. A server fault stays generic.
        ApiException { StatusCode: >= 400 and < 500 } rejected when RejectionText(rejected) is { } reason => reason,
        ApiException => "The server could not complete the collection request.",
        HttpRequestException or TaskCanceledException => "The outcome is unknown. Reload and review before making another change. The request was not replayed.",
        AdminCollectionChangedException or InvalidDataException or ArgumentException or InvalidOperationException => error.Message,
        _ => "The collection request failed. Reload and review before trying again."
    };
    private const int MaxRejectionText = 300;
    /// <summary>The server's own sentence for a rejected request, bounded and redacted; null when it said nothing usable.</summary>
    private static string? RejectionText(ApiException error)
    {
        var text = SiloPlayer.Core.Localization.ApiProblemText.Display(error).ReplaceLineEndings(" ").Trim();
        if (text.Length == 0 || text.StartsWith("HTTP ", StringComparison.Ordinal)) return null;
        text = SiloPlayer.Core.Services.LocalLog.RedactDiagnosticText(text);
        return text.Length > MaxRejectionText ? text[..MaxRejectionText].TrimEnd() + "…" : text;
    }
    /// <param name="posterStaged">The poster slot replaces or removes a template's poster, so an import does not send it.</param>
    public async Task<string> SaveAsync(bool posterStaged = false)
    {
        if (OutcomeUnknown) throw new InvalidOperationException("The outcome is unknown. Reload and review before saving again.");
        // Reloading a confirmed create keeps what its save warned about: the list still shows until that is fixed.
        if (Editor == null && _createdId != null) { await EditAsync(_createdId).ConfigureAwait(false); return _createdId; }
        lock (_stateGate) SaveWarning = null;
        var draft = Draft ?? throw new InvalidOperationException("Open a collection first.");
        if (string.IsNullOrWhiteSpace(draft["title"]?.GetValue<string>())) throw new ArgumentException("Name it, then create it.");
        if (draft["library_ids"] is not JsonArray { Count: > 0 }) throw new ArgumentException("Pick libraries first.");
        var body = (JsonObject)draft.DeepClone();
        // A template's poster rides only on an import. Nothing else ever carries it.
        var posterUrl = body["poster_url"] is JsonValue poster && poster.TryGetValue<string>(out var posterText) && !string.IsNullOrWhiteSpace(posterText) ? posterText.Trim() : null;
        body.Remove("poster_url");
        if (body["collection_type"]?.GetValue<string>() == "smart")
        {
            var rules = body["query_definition"] as JsonObject ?? throw new ArgumentException("Add at least one rule.");
            var typed = rules.Deserialize<QueryDefinition>(AdminCollectionsApi.Json)!;
            if (!HasCompleteRule(typed)) throw new ArgumentException("Add at least one rule.");
            // The rules keep their own libraries. Where the collection shows (library_ids) never rewrites them.
            rules["library_ids"] = AdminCollectionsApi.RuleLibraryIds(rules["library_ids"]);
        }
        else body.Remove("query_definition");
        // An older server refuses a member it does not know.
        if (!Takes("hide_watched")) body.Remove("hide_watched");
        var imported = Editor == null && body["collection_type"]?.GetValue<string>() is "mdblist" or "tmdb";
        var result = await CommandAsync(lease =>
        {
            if (!imported) return _api.SaveAsync(lease, Editor, body);
            var source = body["source_config"] as JsonObject ?? new();
            var mode = source["mode"]?.GetValue<string>();
            var provider = body["collection_type"]!.GetValue<string>() == "mdblist" ? "mdblist" : mode == "tmdb_list" ? "tmdb_list" : "tmdb";
            var request = new JsonObject();
            foreach (var key in new[] { "title", "description", "library_ids", "sort_config", "sync_schedule" })
                if (body[key] != null) request[key] = body[key]!.DeepClone();
            foreach (var key in new[] { "url", "preset", "media_type", "time_window", "limit" })
                if (source[key] != null) request[key] = source[key]!.DeepClone();
            if (posterUrl != null && !posterStaged) request["poster_url"] = posterUrl;
            return _api.ImportAsync(lease, provider, request);
        }).ConfigureAwait(false);
        var id = AdminCollectionsApi.CanonicalId(imported ? result.Value["collection"]?["id"] : result.Value["id"]);
        if (id == null)
        {
            // The server may have written something. A reply without a usable identity is an unconfirmed outcome, not "nothing was sent".
            lock (_stateGate) { OutcomeUnknown = true; Error = "The server answered without identifying the saved collection."; }
            throw new InvalidDataException("The server answered without identifying the saved collection. Reload the collections list and review it before saving again.");
        }
        lock (_stateGate) { _createdId = id; }
        if (imported && body["visibility"]?.GetValue<string>() == "hidden")
        {
            // The import takes no visibility, so hiding is a guarded follow-up. The list exists either way: a failure is a warning that it still shows, never a lost create.
            var owner = Owner;
            try
            {
                await CommandAsync(async lease => await _api.SaveAsync(lease, await _api.GetAsync(lease, id).ConfigureAwait(false), new() { ["visibility"] = "hidden" }).ConfigureAwait(false)).ConfigureAwait(false);
            }
            catch (Exception error) when (owner is { IsCurrent: true } && error is not MonitorAuthorityRetiredException)
            {
                // The confirmed collection is read next by its identity and that read answers what the hide did. A later Save only reloads it.
                lock (_stateGate) { OutcomeUnknown = false; SaveWarning = "It still shows on Collections tabs: " + Message(error); }
            }
        }
        // Persisted metadata may be normalized. Reload a strong canonical editor; no write is replayed if this read fails.
        await EditAsync(id).ConfigureAwait(false);
        return id;
    }
    public void Dispose() { Lifetime.Retired -= OnRetired; Lifetime.Dispose(); Clear(); Retired = null; }
}
