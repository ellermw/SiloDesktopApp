using SiloPlayer.Core.Models.Collections;
using SiloPlayer.Core.Services;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Collections.Concurrent;
using System.Globalization;

namespace SiloPlayer.Core.Api;

public class CollectionsApi(SiloApiClient client)
{
    private readonly ConcurrentDictionary<string, (ApiRequestContext Context, string ETag)> _revisions = new();
    private readonly ConcurrentDictionary<string, (ApiRequestContext Context, string Fingerprint, DateTimeOffset? UpdatedAt)> _baselines = new();
    private readonly object _baselineLock = new();
    private readonly Dictionary<string, long> _pathWrites = new(StringComparer.Ordinal);
    private long _writeGeneration;
    private readonly Dictionary<(string Server, string Path), long> _collectionAccessWrites = new();
    private long _collectionAccessGeneration;

    // Collection metadata, artwork and membership in the server wall can change on other routes.
    // Personal group and card order writes do not invalidate this snapshot.
    public long ServerCollectionsWriteGeneration => client.ServerCollectionsWriteGeneration;

    private async Task<T> RecordServerCollectionsWriteAsync<T>(Task<T> write)
    {
        var result = await write;
        client.RecordServerCollectionsWrite();
        return result;
    }

    private void RecordCollectionAccessWrite(string path, ApiRequestContext context)
    {
        lock (_baselineLock) _collectionAccessWrites[(context.BaseUrl, path)] = ++_collectionAccessGeneration;
    }

    /// <summary>Successful local sharing changes and deletions that must retire retained pages.</summary>
    public long GetCollectionAccessRevision(string id, ApiRequestContext context)
    {
        lock (_baselineLock)
            return _collectionAccessWrites.GetValueOrDefault((context.BaseUrl, "/api/v2/collections/" + Uri.EscapeDataString(id)));
    }

    // A contains_item projection is specific to one title. Never cache it as
    // an editor's general collection or ordering baseline.
    public sealed class Membership
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string CollectionType { get; set; } = "";
        public string CreatorProfileId { get; set; } = "";
        public bool? Contains { get; set; }
        public int ItemCount { get; set; }
        public bool IsShared { get; set; }
        public string? PosterUrl { get; set; }
        public string? PosterThumbhash { get; set; }
    }
    private sealed class MembershipList { public List<Membership> Items { get; set; } = []; }

    private async Task<CollectionCapabilitiesResponse> MembershipCapabilitiesAsync(ApiRequestContext context, CancellationToken ct)
    {
        try { return await client.SendRequestAsync<CollectionCapabilitiesResponse>(context, HttpMethod.Get, "/api/v2/collections/capabilities", null, ct); }
        catch (ApiException e) when (e.StatusCode == 404) { return new(); } // Pre-capability server.
    }

    public async Task<IReadOnlyList<Membership>> GetMembershipsAsync(ApiRequestContext context, string itemId, CancellationToken ct)
    {
        EnsureWriteCurrent(context, ct);
        var profile = client.CaptureIdentityContext().ProfileId;
        if (string.IsNullOrWhiteSpace(profile)) throw new OperationCanceledException(ct);
        var supportsMarks = (await MembershipCapabilitiesAsync(context, ct)).ContainsItem;
        EnsureWriteCurrent(context, ct);
        var path = "/api/v2/collections" + (supportsMarks ? "?contains_item=" + Uri.EscapeDataString(itemId) : "");
        var result = await client.SendRequestAsync<MembershipList>(context, HttpMethod.Get, path, null, ct);
        EnsureWriteCurrent(context, ct);
        var own = result.Items.Where(c => c.CollectionType == "manual" && c.CreatorProfileId == profile &&
            !string.IsNullOrWhiteSpace(c.Id) && !string.IsNullOrWhiteSpace(c.Name)).DistinctBy(c => c.Id).ToList();
        // A missing mark is unknown. Only old servers need member reads. Keep
        // them sequential, cancellable and separate from the editor's order baseline.
        foreach (var choice in own.Where(c => !supportsMarks || c.Contains == null))
        {
            EnsureWriteCurrent(context, ct);
            var members = await client.GetAllItemsAsync<CollectionItem>(
                $"/api/v2/collections/{Uri.EscapeDataString(choice.Id)}/items", ct);
            EnsureWriteCurrent(context, ct);
            choice.Contains = members.Any(m => m.MediaItemId == itemId);
        }
        return own;
    }

    public async Task<string> CreatePersonalManualAsync(ApiRequestContext context, string name, CancellationToken ct)
    {
        EnsureWriteCurrent(context, ct);
        var created = await RecordServerCollectionsWriteAsync(client.SendRequestAsync<Collection>(context,
            HttpMethod.Post, "/api/v2/collections", new { name, collection_type = "manual", is_shared = false,
                include_in_server_collections = false }, ct));
        if (string.IsNullOrWhiteSpace(created.Id)) throw new InvalidDataException("Missing collection ID.");
        return created.Id;
    }

    public async Task SetMembershipAsync(ApiRequestContext context, string collectionId, string itemId, bool member, CancellationToken ct)
    {
        EnsureWriteCurrent(context, ct);
        var path = $"/api/v2/collections/{Uri.EscapeDataString(collectionId)}/items";
        var itemPath = path + "/" + Uri.EscapeDataString(itemId);
        if (!member)
            await client.SendNoContentRequestAsync(context, HttpMethod.Delete, itemPath, null, ct);
        else if ((await MembershipCapabilitiesAsync(context, ct)).ItemsBatch)
            await client.SendNoContentRequestAsync(context, HttpMethod.Patch, path, new { add = new[] { itemId } }, ct);
        else
        {
            // Read all positions without replacing an open editor's order baseline.
            EnsureWriteCurrent(context, ct);
            var items = await client.GetAllItemsAsync<CollectionItem>(path, ct);
            EnsureWriteCurrent(context, ct);
            if (items.Any(item => item.MediaItemId == itemId)) return;
            var position = items.Count == 0 ? 0 : checked(items.Max(item => item.Position) + 1);
            await client.SendNoContentRequestAsync(context, HttpMethod.Put, itemPath, new { position }, ct);
        }
        client.RecordServerCollectionsWrite();
        // Keep an editor's original fingerprint for conflict detection, but retire its cached revision.
        lock (_baselineLock)
        {
            var order = path + "/order";
            _pathWrites[order] = ++_writeGeneration;
            if (_revisions.TryGetValue(order, out var saved) && saved.Context == context)
                _revisions.TryRemove(order, out _);
        }
    }

    public async Task<CollectionsResponse> GetCollectionsAsync(CancellationToken ct = default)
    {
        var context = client.CaptureContext();
        var readGeneration = CaptureReadGeneration();
        var result = await client.GetAsync<CollectionList>("/api/v2/collections", ct);
        if (!client.IsCurrentContext(context)) throw new OperationCanceledException("Collection context changed.", ct);
        foreach (var collection in result.Items) RememberBaseline("/api/v2/collections/" + Uri.EscapeDataString(collection.Id), collection, context, readGeneration: readGeneration);
        foreach (var group in result.Groups) RememberBaseline("/api/v2/collections/groups/" + Uri.EscapeDataString(group.Id), group, context, readGeneration: readGeneration);
        RememberBaseline("/api/v2/collections/groups/order", new { ordered_ids = result.Groups.OrderBy(g => g.SortOrder).Select(g => g.Id).ToArray() }, context, readGeneration: readGeneration);
        foreach (var group in result.Groups.Select(g => g.Id).Prepend(null))
            RememberBaseline(OrderPath(group), new { ordered_ids = result.Items.Where(c => c.GroupId == group).OrderBy(c => c.SortOrder).Select(c => c.Id).ToArray() }, context, readGeneration: readGeneration);
        return new() { Collections = result.Items, Groups = result.Groups };
    }

    public async Task<Collection> GetCollectionAsync(string id, CancellationToken ct = default)
    {
        var path = "/api/v2/collections/" + Uri.EscapeDataString(id);
        var context = client.CaptureContext();
        var readGeneration = CaptureReadGeneration();
        var result = await client.GetWithETagAsync<Collection>(path, ct);
        if (!client.IsCurrentContext(context)) throw new OperationCanceledException("Collection context changed.", ct);
        RememberBaseline(path, result.Body, context, result.ETag, readGeneration);
        return result.Body;
    }

    private sealed class CollectionList { public List<Collection> Items { get; set; } = []; public List<CollectionGroup> Groups { get; set; } = []; }

    public async Task<ServerCollectionsResponse> GetServerCollectionsAsync(CancellationToken ct = default)
    {
        var context = client.CaptureContext();
        var result = await client.GetAsync<ServerCollectionsResponse>("/api/v2/collections/server", ct);
        if (!client.IsCurrentContext(context)) throw new OperationCanceledException("Collection context changed.", ct);
        return result;
    }

    public Task<CollectionTemplateCatalog> GetCollectionTemplatesAsync(CancellationToken ct = default)
        => client.GetAsync<CollectionTemplateCatalog>("/api/v2/collections/templates", ct);

    public async Task<CollectionCapabilitiesResponse> GetCollectionCapabilitiesAsync(CancellationToken ct = default)
    {
        var context = client.CaptureContext();
        var result = await client.GetAsync<CollectionCapabilitiesResponse>("/api/v2/collections/capabilities", ct);
        if (!client.IsCurrentContext(context)) throw new OperationCanceledException("Collection context changed.", ct);
        return result;
    }

    // Pages can be replaced while a write is in flight. Only the tail of each profile/collection
    // queue is retained; readers wait for settlement even if the writer reports a failure.
    private readonly Dictionary<(ApiIdentityContext Identity, string Kind, string Id), Task> _sortWrites = new();

    public async Task WaitForCollectionSortAsync(ApiIdentityContext identity, string kind, string id, CancellationToken ct)
    {
        while (true)
        {
            Task? pending;
            lock (_sortWrites) pending = _sortWrites.GetValueOrDefault((identity, kind, id));
            if (pending == null) return;
            await pending.WaitAsync(ct);
        }
    }

    private async Task WriteSortPreferenceAsync(string kind, string id, HttpMethod method, string path, object? body, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var identity = client.CaptureIdentityContext();
        var context = client.CaptureContext();
        var key = (identity, kind, id);
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? previous;
        lock (_sortWrites)
        {
            previous = _sortWrites.GetValueOrDefault(key);
            _sortWrites[key] = settled.Task;
        }
        try
        {
            if (previous != null) await previous;
            // Skip a queued pick superseded before it reached the wire.
            lock (_sortWrites)
                if (_sortWrites[key] != settled.Task) throw new OperationCanceledException();
            if (!client.IsCurrentContext(context)) throw new OperationCanceledException();
            await client.SendIdentityBoundNoContentAsync(identity, method, path, body, ct);
        }
        finally
        {
            lock (_sortWrites)
                if (_sortWrites[key] == settled.Task) _sortWrites.Remove(key);
            settled.SetResult();
        }
    }

    public Task SetCollectionSortPreferenceAsync(
        string collectionKind,
        string collectionId,
        string field,
        string order,
        CancellationToken ct = default)
        => WriteSortPreferenceAsync(collectionKind, collectionId, HttpMethod.Put,
            "/api/v2/collections/sort-preference",
            new Dictionary<string, object?>
            {
                ["collection_kind"] = collectionKind,
                ["collection_id"] = collectionId,
                ["field"] = field,
                ["order"] = order,
            },
            ct);

    /// <summary>Removes the sort the profile saved for a collection, so it follows its creator's default again.</summary>
    public Task ClearCollectionSortPreferenceAsync(string collectionKind, string collectionId, CancellationToken ct = default)
        => WriteSortPreferenceAsync(collectionKind, collectionId, HttpMethod.Delete,
            $"/api/v2/collections/sort-preference?collection_kind={Uri.EscapeDataString(collectionKind)}&collection_id={Uri.EscapeDataString(collectionId)}", null, ct);

    public Task<MDBListDiscoveryResponse> SearchMDBListAsync(string query, CancellationToken ct = default)
        => ReadDiscoveryAsync($"/api/v2/collections/import/mdblist/search?q={Uri.EscapeDataString(query)}", ct);

    public Task<MDBListDiscoveryResponse> GetTopMDBListAsync(CancellationToken ct = default)
        => ReadDiscoveryAsync("/api/v2/collections/import/mdblist/top", ct);

    /// <summary>The lists of the acting profile's own MDBList connection, private ones included. Asked only when the capabilities report mdblist_account_lists.</summary>
    public async Task<MDBListAccountListsResponse> GetMyMDBListListsAsync(CancellationToken ct = default)
    {
        var context = client.CaptureContext();
        var body = await client.GetAsync<JsonElement>("/api/v2/collections/import/mdblist/mine", ct);
        if (!client.IsCurrentContext(context)) throw new OperationCanceledException("Collection context changed.", ct);
        return MDBListAccountLists.Parse(body, V2Json.Options);
    }

    public async Task<Collection> CreateCollectionAsync(CreateCollectionRequest request, CancellationToken ct = default)
    {
        var body = JsonNode.Parse(V2Json.Body(request).GetRawText())!.AsObject();
        body.Remove("description"); body.Remove("group_id");
        var created = await RecordServerCollectionsWriteAsync(
            client.PostAsync<Collection>("/api/v2/collections", JsonSerializer.SerializeToElement(body), ct));
        if (request.Description != null || request.GroupId != null)
            created = await UpdateCollectionAsync(created.Id, new() { Description = request.Description, GroupId = request.GroupId }, ct);
        return created;
    }

    public async Task<Collection> CreateCollectionAsync(
        CreateCollectionRequest request, string posterFileName, byte[] posterBytes,
        string contentType, CancellationToken ct = default)
    {
        var created = await CreateCollectionAsync(request, ct);
        return await UploadCollectionPosterAsync(created.Id, posterFileName, posterBytes, contentType, ct);
    }

    public Task<ImportUserCollectionResponse> ImportUserMDBListCollectionAsync(ImportUserMDBListCollectionRequest request, CancellationToken ct = default)
        => RecordServerCollectionsWriteAsync(client.PostAsync<ImportUserCollectionResponse>("/api/v2/collections/import/mdblist", V2Json.Body(request), ct));

    public Task<ImportUserCollectionResponse> ImportUserTMDBCollectionAsync(ImportUserTMDBCollectionRequest request, CancellationToken ct = default)
        => RecordServerCollectionsWriteAsync(client.PostAsync<ImportUserCollectionResponse>("/api/v2/collections/import/tmdb", V2Json.Body(request), ct));

    public Task<ImportUserCollectionResponse> ImportUserTMDBListCollectionAsync(ImportUserTMDBListCollectionRequest request, CancellationToken ct = default)
        => RecordServerCollectionsWriteAsync(client.PostAsync<ImportUserCollectionResponse>("/api/v2/collections/import/tmdb-list", V2Json.Body(request), ct));

    public Task<CollectionPreviewResponse> PreviewCollectionAsync(CollectionPreviewRequest request, CancellationToken ct = default)
        => client.PostAsync<CollectionPreviewResponse>("/api/v2/collections/preview", V2Json.Body(request), ct);

    private void EnsureWriteCurrent(ApiRequestContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!client.IsCurrentContext(context)) throw new OperationCanceledException("Collection context changed.", ct);
    }

    public async Task<Collection> UpdateCollectionAsync(string id, UpdateCollectionRequest request, CancellationToken ct = default)
    {
        var context = client.CaptureContext();
        var path = $"/api/v2/collections/{Uri.EscapeDataString(id)}";
        var body = JsonNode.Parse(V2Json.Body(request).GetRawText())!.AsObject();
        body.Remove("poster_source_url");
        var result = body.Count > 0
            ? await PatchAsync<Collection>(path, JsonSerializer.SerializeToElement(body), ct, affectsServerCollections: true)
            : await GetCollectionAsync(id, ct);
        if (!string.IsNullOrWhiteSpace(request.PosterSourceUrl))
        {
            EnsureWriteCurrent(context, ct);
            result = await RecordServerCollectionsWriteAsync(client.PutMultipartFieldsAsync<Collection>(path + "/poster",
                new Dictionary<string, string> { ["source_url"] = request.PosterSourceUrl }, ct));
        }
        return result;
    }

    public async Task<Collection> UpdateCollectionAsync(
        string id, UpdateCollectionRequest request, string posterFileName,
        byte[] posterBytes, string contentType, CancellationToken ct = default)
    {
        var context = client.CaptureContext();
        await UpdateCollectionAsync(id, request, ct);
        EnsureWriteCurrent(context, ct);
        return await UploadCollectionPosterAsync(id, posterFileName, posterBytes, contentType, ct);
    }

    private Task<Collection> UploadCollectionPosterAsync(string id, string fileName, byte[] bytes, string contentType, CancellationToken ct)
        => RecordServerCollectionsWriteAsync(client.PutMultipartAsync<Collection>(
            $"/api/v2/collections/{Uri.EscapeDataString(id)}/poster", "poster", fileName, bytes, contentType, ct));

    public Task DeleteCollectionAsync(string id, CancellationToken ct = default)
        => DeleteAsync($"/api/v2/collections/{Uri.EscapeDataString(id)}", ct);

    public Task<CollectionGroup> CreateCollectionGroupAsync(string name, string slug, CancellationToken ct = default)
        => client.PostAsync<CollectionGroup>(
            "/api/v2/collections/groups",
            new Dictionary<string, object?> { ["name"] = name, ["slug"] = slug },
            ct);

    public Task<CollectionGroup> UpdateCollectionGroupAsync(string id, string name, CancellationToken ct = default)
        => PatchAsync<CollectionGroup>(
            $"/api/v2/collections/groups/{Uri.EscapeDataString(id)}",
            new Dictionary<string, object?> { ["name"] = name },
            ct);

    public Task<Collection> MoveCollectionToGroupAsync(string id, string? groupId, CancellationToken ct = default)
        => PatchAsync<Collection>(
            $"/api/v2/collections/{Uri.EscapeDataString(id)}",
            new Dictionary<string, object?> { ["group_id"] = groupId },
            ct);

    public Task DeleteCollectionGroupAsync(string id, CancellationToken ct = default)
        => DeleteAsync($"/api/v2/collections/groups/{Uri.EscapeDataString(id)}", ct);

    public Task ReorderCollectionsAsync(IReadOnlyList<string> orderedIds, string? groupId, CancellationToken ct = default)
        => PutAsync("/api/v2/collections/order",
            new ReorderCollectionsRequest { OrderedIds = [.. orderedIds], GroupId = groupId }, ct, OrderPath(groupId));

    public sealed record PersonalOrderSnapshot(ApiRequestContext Context, string ETag, IReadOnlyList<string> OrderedIds);
    private sealed class OrderResponse { public List<string> OrderedIds { get; set; } = []; }
    public async Task<PersonalOrderSnapshot> PreparePersonalOrderAsync(IReadOnlyList<string> displayedIds, CancellationToken ct = default)
    {
        var context = client.CaptureContext();
        var response = await client.GetWithETagAsync<OrderResponse>("/api/v2/collections/order", ct);
        if (!client.IsCurrentContext(context)) throw new OperationCanceledException("Collection context changed.", ct);
        if (!response.Body.OrderedIds.SequenceEqual(displayedIds, StringComparer.Ordinal))
            throw new ApiException("precondition_failed", "Collection order changed. Reload before moving collections.", 412);
        return new(context, response.ETag ?? throw new InvalidDataException("The server did not return the collection order revision."), response.Body.OrderedIds.ToArray());
    }
    public async Task ReorderPersonalCollectionsAsync(PersonalOrderSnapshot snapshot, IReadOnlyList<string> orderedIds, CancellationToken ct = default)
    {
        if (!client.IsCurrentContext(snapshot.Context)) throw new OperationCanceledException("Collection context changed.", ct);
        if (orderedIds.Count != snapshot.OrderedIds.Count || orderedIds.Distinct(StringComparer.Ordinal).Count() != orderedIds.Count || !orderedIds.ToHashSet(StringComparer.Ordinal).SetEquals(snapshot.OrderedIds))
            throw new InvalidOperationException("Only the complete own-collection order can be moved.");
        var body = new { ordered_ids = orderedIds };
        await client.PutWithETagAsync<JsonElement>("/api/v2/collections/order", body, snapshot.ETag, ct);
        if (!client.IsCurrentContext(snapshot.Context)) throw new OperationCanceledException("Collection context changed.", ct);
        RememberBaseline("/api/v2/collections/order", body, snapshot.Context);
    }

    public Task ReorderCollectionGroupsAsync(IReadOnlyList<string> orderedIds, CancellationToken ct = default)
        => PutAsync(
            "/api/v2/collections/groups/order",
            new ReorderCollectionGroupsRequest { OrderedIds = [.. orderedIds] },
            ct);

    public async Task DeleteCollectionImageAsync(string id, CancellationToken ct = default)
    {
        await client.DeleteAsync($"/api/v2/collections/{Uri.EscapeDataString(id)}/image?type=poster", ct);
        client.RecordServerCollectionsWrite();
    }

    public Task<UserCollectionSyncResult> SyncCollectionAsync(string id, CancellationToken ct = default)
        => RecordServerCollectionsWriteAsync(client.SendRequestAsync<UserCollectionSyncResult>(HttpMethod.Post,
            $"/api/v2/collections/{Uri.EscapeDataString(id)}/sync",
            null, null,
            ct));

    public async Task<CollectionItemsResponse> GetCollectionItemsAsync(string id, CancellationToken ct = default)
    {
        var context = client.CaptureContext();
        var readGeneration = CaptureReadGeneration();
        var items = await client.GetAllItemsAsync<CollectionItem>($"/api/v2/collections/{Uri.EscapeDataString(id)}/items", ct);
        if (!client.IsCurrentContext(context)) throw new OperationCanceledException("Collection context changed.", ct);
        RememberBaseline($"/api/v2/collections/{Uri.EscapeDataString(id)}/items/order", new { ordered_ids = items.OrderBy(i => i.Position).Select(i => i.MediaItemId).ToArray() }, context, readGeneration: readGeneration);
        return new() { Items = items, Total = items.Count };
    }

    public Task AddCollectionItemAsync(string collectionId, string itemId, CancellationToken ct = default)
        => AddCollectionItemAsync(client.CaptureContext(), collectionId, itemId, ct);

    public async Task AddCollectionItemAsync(ApiRequestContext context, string collectionId, string itemId, CancellationToken ct = default)
    {
        EnsureWriteCurrent(context, ct);
        var existing = await GetCollectionItemsAsync(collectionId, ct);
        EnsureWriteCurrent(context, ct);
        var position = existing.Items.Count == 0 ? 0 : existing.Items.Max(item => item.Position) + 1;
        await client.SendNoContentRequestAsync(context, HttpMethod.Put, $"/api/v2/collections/{Uri.EscapeDataString(collectionId)}/items/{Uri.EscapeDataString(itemId)}", new { position }, ct);
        client.RecordServerCollectionsWrite();
        if (!client.IsCurrentContext(context)) return;
        RememberBaseline($"/api/v2/collections/{Uri.EscapeDataString(collectionId)}/items/order", new { ordered_ids = existing.Items.OrderBy(i => i.Position).Select(i => i.MediaItemId).Where(id => id != itemId).Append(itemId).ToArray() }, context);
    }

    /// <summary>
    /// Adds at a position the caller derived from server positions it already
    /// holds (as the WebUI editor does), without re-reading every page of the
    /// collection. A remembered order baseline gains the item at its end.
    /// </summary>
    public async Task AddCollectionItemAtAsync(string collectionId, string itemId, int position, CancellationToken ct = default)
    {
        if (position < 0) throw new ArgumentOutOfRangeException(nameof(position));
        var context = client.CaptureContext();
        var orderPath = $"/api/v2/collections/{Uri.EscapeDataString(collectionId)}/items/order";
        _baselines.TryGetValue(orderPath, out var baseline);
        await client.PutNoContentAsync($"/api/v2/collections/{Uri.EscapeDataString(collectionId)}/items/{Uri.EscapeDataString(itemId)}", new { position }, ct);
        client.RecordServerCollectionsWrite();
        if (baseline.Context == context && baseline.Fingerprint != null)
            RememberBaseline(orderPath, new { ordered_ids = JsonSerializer.Deserialize<string[]>(baseline.Fingerprint)!.Where(id => id != itemId).Append(itemId).ToArray() }, context);
    }

    /// <summary>
    /// Removes and adds manual members in one transaction (official #6505); added titles go after the existing ones in order.
    /// Send it only when the capabilities say items_batch, with at most max_items_per_patch ids. A title the profile cannot
    /// see answers 404 and nothing is written.
    /// </summary>
    public async Task PatchCollectionItemsAsync(string collectionId, IReadOnlyList<string> add, IReadOnlyList<string> remove, CancellationToken ct = default)
    {
        var context = client.CaptureContext();
        var path = $"/api/v2/collections/{Uri.EscapeDataString(collectionId)}/items";
        var orderPath = path + "/order";
        _baselines.TryGetValue(orderPath, out var baseline);
        var body = new Dictionary<string, object?>();
        if (add.Count > 0) body["add"] = add;
        if (remove.Count > 0) body["remove"] = remove;
        await client.SendNoContentRequestAsync(HttpMethod.Patch, path, body, null, ct);
        client.RecordServerCollectionsWrite();
        if (baseline.Context == context && baseline.Fingerprint != null)
            RememberBaseline(orderPath, new { ordered_ids = JsonSerializer.Deserialize<string[]>(baseline.Fingerprint)!
                .Where(id => !remove.Contains(id) && !add.Contains(id)).Concat(add).ToArray() }, context);
    }

    public async Task RemoveCollectionItemAsync(string collectionId, string itemId, CancellationToken ct = default)
    {
        var context = client.CaptureContext();
        var orderPath = $"/api/v2/collections/{Uri.EscapeDataString(collectionId)}/items/order";
        _baselines.TryGetValue(orderPath, out var baseline);
        await client.DeleteAsync($"/api/v2/collections/{Uri.EscapeDataString(collectionId)}/items/{Uri.EscapeDataString(itemId)}", ct);
        client.RecordServerCollectionsWrite();
        if (baseline.Context == context && baseline.Fingerprint != null)
            RememberBaseline(orderPath, new { ordered_ids = JsonSerializer.Deserialize<string[]>(baseline.Fingerprint)!.Where(id => id != itemId).ToArray() }, context);
    }

    public async Task RestoreCollectionItemAsync(string collectionId, string itemId, int position, CancellationToken ct = default)
    {
        if (position < 0) throw new ArgumentOutOfRangeException(nameof(position));
        var context = client.CaptureContext();
        await client.PutNoContentAsync($"/api/v2/collections/{Uri.EscapeDataString(collectionId)}/items/{Uri.EscapeDataString(itemId)}", new { position }, ct);
        client.RecordServerCollectionsWrite();
        if (!client.IsCurrentContext(context)) throw new OperationCanceledException("Collection context changed.", ct);
        await GetCollectionItemsAsync(collectionId, ct);
    }

    private static string OrderPath(string? groupId) => "/api/v2/collections/order" + (groupId == null ? "" : "?group_id=" + Uri.EscapeDataString(groupId));
    private long CaptureReadGeneration()
    {
        lock (_baselineLock) return _writeGeneration;
    }

    // Reads carry their request-start generation; omitting it records a successful write.
    private void RememberBaseline(string path, object body, ApiRequestContext context, string? etag = null, long? readGeneration = null)
    {
        DateTimeOffset? updatedAt = body is Collection collection && DateTimeOffset.TryParse(collection.UpdatedAt,
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var timestamp) ? timestamp : null;
        var fingerprint = Fingerprint(path, JsonSerializer.SerializeToElement(body, V2Json.Options));
        lock (_baselineLock)
        {
            // Groups and orders have no updated_at. A read begun before a write must not
            // replace that path's post-write baseline or retire its revision either.
            if (readGeneration is { } started && _pathWrites.TryGetValue(path, out var written) && written > started)
                return;
            // An older list/header response must not roll back a newer snapshot or its ETag.
            if (readGeneration != null && _baselines.TryGetValue(path, out var baseline) && baseline.Context == context
                && baseline.UpdatedAt is { } remembered && updatedAt is { } incoming && incoming < remembered)
                return;
            if (readGeneration == null) _pathWrites[path] = ++_writeGeneration;

            // Install the baseline and its revision together, so a concurrent stale read cannot
            // replace either half. A current body without an ETag still retires the old revision.
            _revisions.TryRemove(path, out _);
            _baselines[path] = (context, fingerprint, updatedAt);
            if (etag != null) _revisions[path] = (context, etag);
        }
    }
    private static string Fingerprint(string path, JsonElement body)
    {
        string Value(string name) => body.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value.ToString() : "";
        if (path.Contains("/order", StringComparison.Ordinal))
            return JsonSerializer.Serialize(body.GetProperty("ordered_ids").EnumerateArray().Select(v => v.GetString()).ToArray());
        if (path.Contains("/groups/", StringComparison.Ordinal))
            return JsonSerializer.Serialize(new[] { Value("id"), Value("name"), Value("slug"), Value("default_sort_mode"), Value("sort_order") });
        return JsonSerializer.Serialize(new[] { Value("id"), Value("updated_at"), Value("name"), Value("group_id") });
    }

    public async Task<bool> IsCompleteItemOrderAsync(string collectionId, IReadOnlyList<string> displayedIds, CancellationToken ct = default)
    {
        var context = client.CaptureContext();
        var path = $"/api/v2/collections/{Uri.EscapeDataString(collectionId)}/items/order";
        var readGeneration = CaptureReadGeneration();
        var result = await client.GetWithETagAsync<JsonElement>(path, ct);
        if (!client.IsCurrentContext(context)) throw new OperationCanceledException("Collection context changed.", ct);
        if (result.Body.TryGetProperty("has_more", out var more) && more.ValueKind == JsonValueKind.True) return false;
        var ids = result.Body.GetProperty("ordered_ids").EnumerateArray().Select(value => value.GetString() ?? "").ToArray();
        if (!ids.SequenceEqual(displayedIds, StringComparer.Ordinal)) return false;
        if (string.IsNullOrWhiteSpace(result.ETag)) return false;
        RememberBaseline(path, result.Body, context, result.ETag, readGeneration);
        return true;
    }

    public Task ReorderCollectionItemsAsync(string collectionId, IReadOnlyList<string> orderedIds, CancellationToken ct = default)
        => PutAsync(
            $"/api/v2/collections/{Uri.EscapeDataString(collectionId)}/items/order",
            new ReorderCollectionsRequest { OrderedIds = [.. orderedIds] },
            ct, affectsServerCollections: true);

    private async Task<string> RevisionAsync(string path, CancellationToken ct)
    {
        var context = client.CaptureContext();
        if (_revisions.TryGetValue(path, out var saved) && saved.Context == context) return saved.ETag;
        var result = await client.GetWithETagAsync<JsonElement>(path, ct);
        if (!client.IsCurrentContext(context)) throw new OperationCanceledException("Collection context changed.", ct);
        var comparison = result.Body;
        if (path.EndsWith("/items/order", StringComparison.Ordinal) && result.Body.TryGetProperty("has_more", out var hasMore) && hasMore.ValueKind == JsonValueKind.True)
        {
            var items = await client.GetAllItemsAsync<CollectionItem>(path[..^"/order".Length], ct);
            comparison = JsonSerializer.SerializeToElement(new { ordered_ids = items.OrderBy(i => i.Position).Select(i => i.MediaItemId).ToArray() });
            if (!client.IsCurrentContext(context)) throw new OperationCanceledException("Collection context changed.", ct);
        }
        if (_baselines.TryGetValue(path, out var baseline) && (baseline.Context != context || baseline.Fingerprint != Fingerprint(path, comparison)))
            throw new ApiException("precondition_failed", "Collections changed elsewhere. Reload before saving.", 412);
        return result.ETag ?? throw new InvalidDataException("The server did not return the collection revision.");
    }
    private async Task<T> PatchAsync<T>(string path, object body, CancellationToken ct, bool affectsServerCollections = false)
    {
        var context = client.CaptureContext();
        var tag = await RevisionAsync(path, ct);
        EnsureWriteCurrent(context, ct);
        try
        {
            var result = await client.PatchWithETagResponseAsync<T>(path, body, tag, ct);
            if (affectsServerCollections) client.RecordServerCollectionsWrite();
            if (body is JsonElement patch && (patch.TryGetProperty("is_shared", out _) || patch.TryGetProperty("allowed_profile_ids", out _)))
                RecordCollectionAccessWrite(path, context);
            if (!client.IsCurrentContext(context)) throw new OperationCanceledException("Collection context changed.", ct);
            RememberBaseline(path, result.Body!, context, result.ETag);
            return result.Body;
        }
        catch (ApiException ex) when (ex.StatusCode == 412)
        {
            // Retire a rejected server revision, not the displayed baseline. A retry must
            // still reject concurrent edits until the caller reloads.
            _revisions.TryRemove(path, out _);
            throw new ApiException("precondition_failed", "Collections changed elsewhere. Reload before saving.", 412);
        }
    }
    private async Task PutAsync(string path, object body, CancellationToken ct, string? revisionPath = null, bool affectsServerCollections = false)
    {
        var context = client.CaptureContext();
        var readPath = revisionPath ?? path;
        var tag = await RevisionAsync(readPath, ct);
        EnsureWriteCurrent(context, ct);
        try
        {
            await client.PutWithETagAsync<JsonElement>(path, V2Json.Body(body), tag, ct);
            if (affectsServerCollections) client.RecordServerCollectionsWrite();
        }
        catch (ApiException ex) when (ex.StatusCode == 412)
        {
            _revisions.TryRemove(readPath, out _);
            throw new ApiException("precondition_failed", "Collections changed elsewhere. Reload before saving.", 412);
        }
        if (!client.IsCurrentContext(context)) throw new OperationCanceledException("Collection context changed.", ct);
        RememberBaseline(readPath, body, context);
    }
    private async Task DeleteAsync(string path, CancellationToken ct)
    {
        var context = client.CaptureContext();
        var tag = await RevisionAsync(path, ct);
        EnsureWriteCurrent(context, ct);
        try
        {
            await client.DeleteWithETagAsync(path, tag, ct);
        }
        catch (ApiException ex) when (ex.StatusCode == 412)
        {
            _revisions.TryRemove(path, out _);
            throw new ApiException("precondition_failed", "Collections changed elsewhere. Reload before saving.", 412);
        }
        if (!path.StartsWith("/api/v2/collections/groups/", StringComparison.Ordinal))
        {
            client.RecordServerCollectionsWrite();
            RecordCollectionAccessWrite(path, context);
        }
        if (!client.IsCurrentContext(context)) throw new OperationCanceledException("Collection context changed.", ct);
        lock (_baselineLock)
        {
            _pathWrites[path] = ++_writeGeneration;
            _revisions.TryRemove(path, out _);
            _baselines.TryRemove(path, out _);
        }
    }
    private async Task<MDBListDiscoveryResponse> ReadDiscoveryAsync(string path, CancellationToken ct)
    {
        var context = client.CaptureContext();
        var body = await client.GetAsync<JsonElement>(path, ct);
        if (!client.IsCurrentContext(context)) throw new OperationCanceledException("Collection context changed.", ct);
        return new() { Configured = body.GetProperty("configured").GetBoolean(), Lists = body.GetProperty("items").Deserialize<List<MDBListListSummary>>(V2Json.Options) ?? [] };
    }
}
