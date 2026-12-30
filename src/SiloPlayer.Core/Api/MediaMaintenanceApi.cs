using System.Collections.Concurrent;
using System.Globalization;
using SiloPlayer.Core.Models.MediaMaintenance;
using System.Text.Json;

namespace SiloPlayer.Core.Api;

/// <summary>
/// Permission-gated metadata curation and artwork operations.
/// </summary>
public sealed class MediaMaintenanceApi(SiloApiClient client)
{
    // MediaMaintenanceApi is a singleton, shared by card/detail editor openings.
    public Services.ItemMetadataWriteRegistry PendingWrites { get; } = new();

    // Servers, per sign-in, that refused the refresh's library_id.
    private readonly ConcurrentDictionary<(string Server, long Authentication), bool> _serversWithoutRefreshLibrary = new();
    private readonly ConcurrentDictionary<(string Server, long Authentication), bool> _serversWithoutLockChanges = new();

    public Task<MetadataRefreshReceipt> ResetToProviderAsync(string itemId, CancellationToken ct = default)
        => ResetToProviderAsync(itemId, Array.Empty<int>(), ct);

    public Task<MetadataRefreshReceipt> ResetToProviderAsync(string itemId, IReadOnlyCollection<int> locksToKeep, CancellationToken ct = default)
        => ResetToProviderAsync(itemId, locksToKeep, libraryId: null, ct);

    public async Task<MetadataRefreshReceipt> ResetToProviderAsync(string itemId, IReadOnlyCollection<int> locksToKeep, int? libraryId, CancellationToken ct = default)
        => await ResetToProviderAsync(await GetResetCapabilityAsync(client.CaptureContext(), ct).ConfigureAwait(false), itemId, locksToKeep, libraryId, ct).ConfigureAwait(false);

    public ApiRequestContext CaptureContext() => client.CaptureContext();
    public bool IsCurrentContext(ApiRequestContext context) => client.IsCurrentContext(context);
    public ApiIdentityContext CaptureIdentityContext() => client.CaptureIdentityContext();
    public bool IsCurrentIdentityContext(ApiIdentityContext context) => client.IsCurrentIdentityContext(context);

    /// <summary>
    /// Reads an admin job (<c>GET /api/v2/admin/jobs/{id}</c>) for the account and
    /// profile that started it. Bound to identity rather than the request context,
    /// so a transport catch-up or socket rebind does not end a wait; a sign-out or
    /// account, profile or server switch does.
    /// </summary>
    public async Task<MaintenanceJobRead> GetJobAsync(ApiIdentityContext identity, string jobId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        EnsureSecureBaseUrl();
        var (job, retryAfter) = await client.SendIdentityBoundReadWithRetryAfterAsync<MaintenanceJobStatus>(identity,
            $"/api/v2/admin/jobs/{Uri.EscapeDataString(jobId)}", ct).ConfigureAwait(false);
        return new MaintenanceJobRead(job ?? new MaintenanceJobStatus(), retryAfter);
    }

    public async Task<MetadataResetCapability> GetResetCapabilityAsync(ApiRequestContext owner, CancellationToken ct = default)
    {
        EnsureSecureBaseUrl();
        RequireCurrent(owner, ct);
        MetadataResetCapability result;
        try
        {
            var capability = await client.SendRequestAsync<JsonElement>(owner, HttpMethod.Get,
                "/api/v2/admin/catalog/capabilities", null, ct).ConfigureAwait(false);
            bool Enabled(string name) => capability.ValueKind == JsonValueKind.Object
                && capability.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
            result = new(owner, Enabled("item_metadata_reset"), Enabled("image_slot_locks"),
                Enabled("episode_stills"), Enabled("metadata_listing"));
        }
        catch (ApiException ex) when (ex.StatusCode is 404 or 405) { result = new(owner, false); }
        // The capability document is admin-only, while reset itself permits
        // delegated curators. Offer only the atomic command in that case:
        // an older server rejects its enum with 422 before changing anything.
        catch (ApiException ex) when (ex.StatusCode == 403) { result = new(owner, true, ImageSlotLocks: null); }
        RequireCurrent(owner, ct);
        return result;
    }

    public async Task<MetadataItemPage> ListMetadataItemsAsync(ApiRequestContext owner, MetadataItemQuery query,
        CancellationToken ct = default)
    {
        EnsureSecureBaseUrl();
        RequireCurrent(owner, ct);
        var parts = new List<string> { "limit=" + query.Limit.ToString(CultureInfo.InvariantCulture) };
        if (query.LibraryId is int libraryId) parts.Add("library_id=" + libraryId.ToString(CultureInfo.InvariantCulture));
        if (!string.IsNullOrWhiteSpace(query.Search)) parts.Add("q=" + Uri.EscapeDataString(query.Search.Trim()));
        if (!string.IsNullOrEmpty(query.Type)) parts.Add("type=" + Uri.EscapeDataString(query.Type));
        if (query.Locked) parts.Add("filter=locked");
        if (query.MissingArtwork) parts.Add("filter=missing_artwork");
        if (!string.IsNullOrEmpty(query.Cursor)) parts.Add("cursor=" + Uri.EscapeDataString(query.Cursor));
        var page = await client.SendRequestAsync<MetadataItemPage>(owner, HttpMethod.Get,
            "/api/v2/admin/metadata/items?" + string.Join("&", parts), null, ct).ConfigureAwait(false);
        RequireCurrent(owner, ct);
        return page;
    }

    public Task<MetadataRefreshReceipt> ResetToProviderAsync(MetadataResetCapability capability, string itemId,
        IReadOnlyCollection<int> locksToKeep, CancellationToken ct = default)
        => ResetToProviderAsync(capability, itemId, locksToKeep, libraryId: null, ct);

    /// <summary><paramref name="libraryId"/> is the library the item was opened in; null outside a library.</summary>
    public async Task<MetadataRefreshReceipt> ResetToProviderAsync(MetadataResetCapability capability, string itemId,
        IReadOnlyCollection<int> locksToKeep, int? libraryId, CancellationToken ct = default)
    {
        EnsureSecureBaseUrl();
        var owner = capability.Owner;
        // Captured before the owner check: identity cannot change without retiring the owner.
        var identity = client.CaptureIdentityContext();
        RequireCurrent(owner, ct);
        var path = $"/api/v2/admin/items/{Uri.EscapeDataString(itemId)}";
        if (!capability.AtomicReset)
        {
            // Explicit legacy behavior: no atomic failure/empty-field guarantees.
            await client.SendRequestAsync<SiloPlayer.Core.Models.Catalog.MediaItemDetail>(owner,
                HttpMethod.Patch, path + "/metadata", new { locked_fields = locksToKeep.ToArray() }, ct).ConfigureAwait(false);
            // A reconnect must not strand the committed unlock without its refresh.
            owner = RequireCommitted(identity, owner, ct);
        }
        var receipt = await RefreshInLibraryAsync(identity, owner, capability.AtomicReset ? "reset" : "quick", libraryId,
            (context, body) => client.SendRequestAsync<MetadataRefreshReceipt>(context, HttpMethod.Post,
                path + "/refresh-metadata", body, ct), ct).ConfigureAwait(false);
        RequireCommitted(identity, owner, ct);
        return receipt;
    }

    /// <summary>
    /// Sends one item refresh, restricted to the library the item was opened in (official #6268). A server from
    /// before it has a closed request schema and refuses <c>library_id</c> with 422 before queueing anything, and
    /// advertises nothing to ask first: the same refresh is then sent once without it, and later refreshes on that
    /// server and sign-in leave it out.
    /// </summary>
    private async Task<MetadataRefreshReceipt> RefreshInLibraryAsync(ApiIdentityContext identity, ApiRequestContext owner,
        string mode, int? libraryId, Func<ApiRequestContext, Dictionary<string, object?>, Task<MetadataRefreshReceipt>> send,
        CancellationToken ct)
    {
        var body = new Dictionary<string, object?> { ["mode"] = mode };
        var server = (owner.BaseUrl, owner.AuthenticationGeneration);
        if (libraryId is not > 0 || _serversWithoutRefreshLibrary.ContainsKey(server))
            return await send(owner, body).ConfigureAwait(false);
        try
        {
            return await send(owner, new(body) { ["library_id"] = libraryId.Value.ToString(CultureInfo.InvariantCulture) }).ConfigureAwait(false);
        }
        catch (ApiException ex) when (ex.StatusCode == 422
            && ex.FieldErrors.Any(error => error is { Location: "body.library_id", Code: "unknown_field" }))
        {
            _serversWithoutRefreshLibrary[server] = true;
            // A reconnect between the two sends must not drop the refresh that was asked for.
            return await send(RequireCommitted(identity, owner, ct), body).ConfigureAwait(false);
        }
    }

    /// <summary>Wait within the write budget; false means accepted, completion still unknown.</summary>
    public Task<bool> ResetToProviderAndWaitAsync(MetadataResetCapability capability, string itemId,
        IReadOnlyCollection<int> locksToKeep, CancellationToken ct)
        => ResetToProviderAndWaitAsync(capability, itemId, locksToKeep, libraryId: null, ct);

    public async Task<bool> ResetToProviderAndWaitAsync(MetadataResetCapability capability, string itemId,
        IReadOnlyCollection<int> locksToKeep, int? libraryId, CancellationToken ct)
    {
        var identity = client.CaptureIdentityContext();
        var receipt = await ResetToProviderAsync(capability, itemId, locksToKeep, libraryId, ct).ConfigureAwait(false);
        var state = receipt.Status;
        try
        {
            while (state is not ("succeeded" or "completed"))
            {
                RequireCommitted(identity, capability.Owner, ct);
                if (state is "failed" or "canceled" or "cancelled")
                    throw new InvalidOperationException(SiloPlayer.Core.Localization.AppStrings.Get("web.item.toast.refreshFailed"));
                if (state is not ("queued" or "running" or "canceling") || string.IsNullOrWhiteSpace(receipt.Id))
                    return false;
                try
                {
                    var job = await client.SendIdentityBoundRequestAsync<JsonElement>(identity, HttpMethod.Get,
                        $"/api/v2/admin/jobs/{Uri.EscapeDataString(receipt.Id)}", null, ct).ConfigureAwait(false);
                    RequireCommitted(identity, capability.Owner, ct);
                    state = job.TryGetProperty("state", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
                }
                catch (ApiException ex) when (ex.StatusCode is 403 or 404)
                {
                    // Delegated curators can submit a reset without access to
                    // admin job reads. The accepted POST must not be replayed.
                    RequireCommitted(identity, capability.Owner, ct);
                    return false;
                }
                catch (ApiException ex) when (ex.StatusCode is 429 or 502 or 503 or 504)
                {
                    var delay = Math.Max(1.5, ex.RetryAfterSeconds ?? 1.5);
                    await Task.Delay(delay > 120 ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(delay), ct).ConfigureAwait(false);
                    continue;
                }
                catch (Exception)
                {
                    // A failed job read cannot undo the accepted POST. Only
                    // owner retirement prevents publishing the queued outcome.
                    RequireCommitted(identity, capability.Owner, ct);
                    return false;
                }
                if (state is "queued" or "running" or "canceling")
                    await Task.Delay(TimeSpan.FromMilliseconds(1500), ct).ConfigureAwait(false);
            }
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // A budget expiry cannot undo an accepted reset. Identity/access
            // retirement still cancels publication, rather than becoming success.
            RequireCommitted(identity, capability.Owner, CancellationToken.None);
            return false;
        }
    }

    // Transport catch-up retires reads only. A write the server has already
    // accepted stays publishable while its identity and access are unchanged.
    private ApiRequestContext RequireCommitted(ApiIdentityContext identity, ApiRequestContext owner, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var current = client.CaptureContext();
        if (!client.IsCurrentIdentityContext(identity) || current.AccessGeneration != owner.AccessGeneration)
            throw new OperationCanceledException("Metadata reset owner changed.", ct);
        return current;
    }

    public Task<SiloPlayer.Core.Models.Catalog.MediaItemDetail> UpdateMetadataAsync(string itemId,
        IReadOnlyDictionary<string, object?> changes, CancellationToken ct = default)
    {
        EnsureSecureBaseUrl();
        return client.SendRequestWithoutRefreshAsync<SiloPlayer.Core.Models.Catalog.MediaItemDetail>(
            client.CaptureContext(), HttpMethod.Patch,
            $"/api/v2/admin/items/{Uri.EscapeDataString(itemId)}/metadata", changes, ct);
    }

    /// <summary>
    /// Sends edited values and the locks this edit sets and clears, and nothing about the item's other locks (official #6848). A server from before it
    /// refuses the members with 422 and changes nothing; only an administrator could have asked it first. The edit is then sent once with the full list,
    /// made from the locks the item has now, and later edits on that server and sign-in go that way at once.
    /// </summary>
    /// <param name="currentLocks">Reads the item's locks; asked only for such a server.</param>
    public async Task<SiloPlayer.Core.Models.Catalog.MediaItemDetail> UpdateMetadataAsync(string itemId, IReadOnlyDictionary<string, object?> values,
        Services.MetadataLockChange locks, Func<CancellationToken, Task<IReadOnlyCollection<int>>> currentLocks, CancellationToken ct = default)
    {
        if (locks.IsEmpty) return await UpdateMetadataAsync(itemId, values, ct).ConfigureAwait(false);
        var context = client.CaptureContext();
        var server = (context.BaseUrl, context.AuthenticationGeneration);
        if (!_serversWithoutLockChanges.ContainsKey(server))
        {
            var body = new Dictionary<string, object?>(values);
            if (locks.Lock.Count > 0) body["lock_fields"] = locks.Lock.ToArray();
            if (locks.Unlock.Count > 0) body["unlock_fields"] = locks.Unlock.ToArray();
            try { return await UpdateMetadataAsync(itemId, body, ct).ConfigureAwait(false); }
            catch (ApiException ex) when (ex.StatusCode == 422
                && ex.FieldErrors.Any(error => error is { Location: "body.lock_fields" or "body.unlock_fields", Code: "unknown_field" }))
            {
                _serversWithoutLockChanges[server] = true;
            }
        }
        var whole = new Dictionary<string, object?>(values) { ["locked_fields"] = locks.ApplyTo(await currentLocks(ct).ConfigureAwait(false)) };
        return await UpdateMetadataAsync(itemId, whole, ct).ConfigureAwait(false);
    }

    public Task<JsonElement> GetMetadataAiCapabilityAsync(CancellationToken ct = default)
        => client.GetAsync<JsonElement>("/api/v2/capabilities/metadata-ai", ct);
    public Task<JsonElement> TranslateMetadataAsync(string id, string language, bool children, bool force, CancellationToken ct = default)
        => client.PostAsync<JsonElement>($"/api/v2/admin/items/{Uri.EscapeDataString(id)}/metadata-translation",
            new { target_language = language, include_children = children, force }, ct);
    public Task<JsonElement> GetTranslationJobsAsync(string id, CancellationToken ct = default)
        => client.GetAsync<JsonElement>($"/api/v2/admin/items/{Uri.EscapeDataString(id)}/metadata-translation/jobs", ct);
    public Task<JsonElement> ApplyImageAsync(string id, string url, string type, string provider, CancellationToken ct = default)
    {
        EnsureSecureBaseUrl();
        if (!Services.ItemArtworkUpload.IsSlot(type)) throw new ArgumentException("Invalid artwork slot.", nameof(type));
        return client.SendRequestWithoutRefreshAsync<JsonElement>(client.CaptureContext(), HttpMethod.Post,
            $"/api/v2/admin/items/{Uri.EscapeDataString(id)}/images/apply",
            new { original_url = url, type, provider_id = provider }, ct);
    }
    /// <summary>
    /// <c>POST /api/v2/admin/items/{id}/images/upload</c>: one multipart request with the slot and the image,
    /// sent once for the account and profile that started it. A rejection, a lost connection or an expired
    /// token ends the call; it is never retried or replayed.
    /// </summary>
    public async Task<JsonElement> UploadImageAsync(ApiIdentityContext owner, string id, string slot, byte[] bytes,
        string fileName, string contentType, CancellationToken ct = default)
    {
        EnsureSecureBaseUrl();
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("An item is required.", nameof(id));
        if (!Services.ItemArtworkUpload.IsSlot(slot)) throw new ArgumentException("Invalid artwork slot.", nameof(slot));
        ct.ThrowIfCancellationRequested();
        // Capture, then confirm the owner still holds it: the request is bound to this exact context.
        var context = client.CaptureContext();
        if (!client.IsCurrentIdentityContext(owner)) throw new OperationCanceledException("Image upload owner changed.", ct);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(slot), "type");
        var image = new ByteArrayContent(bytes);
        image.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(string.IsNullOrEmpty(contentType) ? Services.ItemArtworkUpload.UnnamedType : contentType);
        form.Add(image, "image", string.IsNullOrWhiteSpace(fileName) ? "image" : Path.GetFileName(fileName));
        var result = await client.SendMultipartOnceAsync<JsonElement>(context, HttpMethod.Post,
            $"/api/v2/admin/items/{Uri.EscapeDataString(id)}/images/upload", form, ct).ConfigureAwait(false);
        // A reply that arrives after an account, profile or server switch belongs to no one now.
        if (!client.IsCurrentIdentityContext(owner)) throw new OperationCanceledException("Image upload owner changed.", ct);
        return result;
    }

    public async Task<(List<JsonElement> Items, JsonElement Current, Dictionary<string, string> Errors)> GetImagesAsync(string id, CancellationToken ct = default)
    {
        EnsureSecureBaseUrl();
        var context = client.CaptureContext(); var images = new List<JsonElement>();
        var errors = new Dictionary<string, string>(); JsonElement current = default;
        string? cursor = null; var seen = new HashSet<string>();
        do
        {
            if (!client.IsCurrentContext(context)) throw new OperationCanceledException("Image request context changed.", ct);
            var page = await client.SendRequestAsync<JsonElement>(context, HttpMethod.Get,
                $"/api/v2/admin/items/{Uri.EscapeDataString(id)}/images?limit=200" +
                (cursor == null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)), null, ct);
            if (!client.IsCurrentContext(context)) throw new OperationCanceledException("Image request context changed.", ct);
            images.AddRange(page.GetProperty("items").EnumerateArray().Select(value => value.Clone()));
            current = page.GetProperty("current").Clone();
            if (page.TryGetProperty("provider_errors", out var warnings))
                foreach (var property in warnings.EnumerateObject()) errors[property.Name] = property.Value.GetString() ?? "";
            var pagination = page.GetProperty("page");
            if (!pagination.GetProperty("has_more").GetBoolean()) break;
            cursor = pagination.GetProperty("next_cursor").GetString();
            if (string.IsNullOrEmpty(cursor) || !seen.Add(cursor)) throw new InvalidOperationException("Image choices changed. Reload to try again.");
        } while (true);
        return (images, current, errors);
    }

    public async Task<ItemMatchHints> GetMatchHintsAsync(ApiRequestContext context, string itemId, int? libraryId, CancellationToken ct = default)
    {
        EnsureSecureBaseUrl();
        RequireCurrent(context, ct);
        var result = await client.SendRequestAsync<ItemMatchHints>(context, HttpMethod.Get,
            $"/api/v2/admin/items/{Uri.EscapeDataString(itemId)}/match/hints" +
            (libraryId.HasValue ? $"?library_id={libraryId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)}" : ""), null, ct);
        RequireCurrent(context, ct);
        return result;
    }

    public Task<ItemMatchSearchResponse> SearchMatchesAsync(
        string itemId,
        ItemMatchSearchRequest request,
        CancellationToken ct = default)
        => SearchMatchesAsync(client.CaptureContext(), itemId, request, ct);

    public async Task<ItemMatchSearchResponse> SearchMatchesAsync(
        ApiRequestContext context, string itemId, ItemMatchSearchRequest request, CancellationToken ct = default)
    {
        EnsureSecureBaseUrl();
        RequireCurrent(context, ct);
        var result = await client.SendRequestAsync<ItemMatchSearchResponse>(context, HttpMethod.Post,
            $"/api/v2/admin/items/{Uri.EscapeDataString(itemId)}/match/search",
            V2Json.Body(request),
            ct);
        RequireCurrent(context, ct);
        return result;
    }

    public Task<ItemMatchApplyResponse> ApplyMatchAsync(
        string itemId,
        ItemMatchApplyRequest request,
        CancellationToken ct = default)
        => ApplyMatchAsync(client.CaptureContext(), itemId, request, ct);

    public async Task<ItemMatchApplyResponse> ApplyMatchAsync(
        ApiRequestContext context, string itemId, ItemMatchApplyRequest request, CancellationToken ct = default)
    {
        EnsureSecureBaseUrl();
        RequireCurrent(context, ct);
        var result = await client.SendRequestWithoutRefreshAsync<ItemMatchApplyResponse>(context, HttpMethod.Post,
            $"/api/v2/admin/items/{Uri.EscapeDataString(itemId)}/match/apply",
            V2Json.Body(request),
            ct, allowNoContent: true);
        ct.ThrowIfCancellationRequested();
        if (!client.IsCurrentContext(context)) throw new OperationCanceledException("Match response authority changed.", ct);
        return result ?? new();
    }

    private void RequireCurrent(ApiRequestContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!client.IsCurrentContext(context)) throw new OperationCanceledException("Media maintenance request context changed.", ct);
    }

    public Task<MetadataRefreshReceipt> RefreshMetadataAsync(
        string itemId,
        string mode = "quick",
        CancellationToken ct = default)
        => RefreshMetadataAsync(itemId, mode, libraryId: null, ct);

    /// <summary><paramref name="libraryId"/> is the library the item was opened in; null outside a library.</summary>
    public Task<MetadataRefreshReceipt> RefreshMetadataAsync(
        string itemId,
        string mode,
        int? libraryId,
        CancellationToken ct = default)
    {
        if (mode == "reset") return ResetToProviderAsync(itemId, Array.Empty<int>(), libraryId, ct);
        if (mode is not ("quick" or "complete"))
            throw new ArgumentOutOfRangeException(nameof(mode));

        EnsureSecureBaseUrl();
        var path = $"/api/v2/admin/items/{Uri.EscapeDataString(itemId)}/refresh-metadata";
        return RefreshInLibraryAsync(client.CaptureIdentityContext(), client.CaptureContext(), mode, libraryId,
            (context, body) => client.SendRequestWithoutRefreshAsync<MetadataRefreshReceipt>(context, HttpMethod.Post, path, body, ct), ct);
    }

    private void EnsureSecureBaseUrl()
    {
        if (!Uri.TryCreate(client.BaseUrl, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Media maintenance requires an HTTPS Silo server connection.");
        }
    }
}
