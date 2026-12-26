using SiloPlayer.Core.Models.Notifications;
using System.Collections.Concurrent;
using System.Text.Json;

namespace SiloPlayer.Core.Api;

public sealed partial class NotificationsApi(SiloApiClient client)
{
    public ApiRequestContext RequestContext => client.CaptureContext();
    public ApiIdentityContext CaptureIdentityContext() => client.CaptureIdentityContext();
    public bool IsCurrentIdentityContext(ApiIdentityContext owner) => client.IsCurrentIdentityContext(owner);
    private readonly ConcurrentDictionary<string, (ApiRequestContext Context, string ETag)> _webhookRevisions = new();
    private readonly ConcurrentDictionary<(ApiIdentityContext Owner, string Email), string> _emailIntents = new();
    private (ApiRequestContext Context, string Cutoff)? _readCutoff;
    // The sign-in and profile whose capability read advertised POST /notifications/read.
    private ApiRequestContext? _batchReadContext;
    public event Action<ApiRequestContext>? MarkedAllRead;
    public bool CanMarkAllRead => _readCutoff is { } snapshot && client.IsCurrentContext(snapshot.Context);

    public async Task<NotificationListResponse> GetNotificationsAsync(
        string status = "all",
        string? before = null,
        int limit = 25,
        CancellationToken ct = default)
    {
        var qs = new List<string> { $"limit={limit}" };
        if (string.Equals(status, "unread", StringComparison.OrdinalIgnoreCase))
            qs.Add("status=unread");
        if (!string.IsNullOrWhiteSpace(before))
            qs.Add($"cursor={Uri.EscapeDataString(before)}");

        var context = client.CaptureContext();
        var result = await client.GetAsync<NotificationListResponse>(
            $"/api/v2/notifications?{string.Join("&", qs)}",
            ct);
        if (!client.IsCurrentContext(context)) throw new OperationCanceledException("Notification context changed.", ct);
        // Mark all applies through the first displayed page's cutoff. An older
        // continuation must not replace it with an earlier boundary.
        if (string.IsNullOrWhiteSpace(before))
            _readCutoff = string.IsNullOrEmpty(result.ReadCutoff) ? null : (context, result.ReadCutoff);
        return result;
    }

    public async Task<int> GetUnreadCountAsync(CancellationToken ct = default)
        => (await GetCurrentAsync<NotificationUnreadCountResponse>("/api/v2/notifications/unread-count", ct)).Count;

    public Task<NotificationPreferences> GetPreferencesAsync(CancellationToken ct = default)
        => GetCurrentAsync<NotificationPreferences>("/api/v2/notifications/preferences", ct);

    private async Task<T> GetCurrentAsync<T>(string path, CancellationToken ct)
    {
        var context = RequestContext;
        var result = await client.GetAsync<T>(path, ct);
        if (!client.IsCurrentContext(context)) throw new OperationCanceledException("Notification context changed.", ct);
        return result;
    }

    public Task<NotificationPreferences> UpdatePreferencesAsync(NotificationPreferences preferences, CancellationToken ct = default)
        => client.PutAsync<NotificationPreferences>("/api/v2/notifications/preferences", new Dictionary<string, object?>
        {
            ["enabled"] = preferences.Enabled,
            ["notify_next_up"] = preferences.NotifyNextUp
        }, ct);

    public Task MarkReadAsync(string id, CancellationToken ct = default)
        => MarkReadAsync(RequestContext, id, ct);

    public async Task MarkReadAsync(ApiRequestContext context, string id, CancellationToken ct = default)
    {
        RequireSeriesContext(context, ct);
        // An idempotent read may refresh authentication, as before; the
        // context-bound request rechecks the profile on any refresh retry.
        await client.SendNoContentRequestAsync(context, HttpMethod.Post,
            $"/api/v2/notifications/{Uri.EscapeDataString(id)}/read", new Dictionary<string, object?>(), ct);
        RequireSeriesContext(context, ct);
    }

    public async Task MarkManyReadAsync(ApiRequestContext context, IEnumerable<string> notificationIds, CancellationToken ct = default)
    {
        RequireSeriesContext(context, ct);
        var ids = notificationIds.Distinct(StringComparer.Ordinal).ToArray();
        var marked = 0;
        if (_batchReadContext == context)
        {
            try
            {
                foreach (var batch in ids.Chunk(100))
                {
                    RequireSeriesContext(context, ct);
                    await client.SendRequestAsync<NotificationReadBatchResult>(context, HttpMethod.Post, "/api/v2/notifications/read",
                        new Dictionary<string, object?> { ["ids"] = batch }, ct);
                    marked += batch.Length;
                }
            }
            // No such route here, or one id in the batch is gone (the batch then changes nothing):
            // the rest is written one notification at a time.
            catch (ApiException error) when (error.StatusCode is 404 or 405 or 501) { }
        }
        // Report a missing delivery only after attempting the remaining selections.
        ApiException? missing = null;
        foreach (var batch in ids.Skip(marked).Chunk(6))
        {
            RequireSeriesContext(context, ct);
            await Task.WhenAll(batch.Select(async id =>
            {
                try { await MarkReadAsync(context, id, ct); }
                catch (ApiException error) when (error.StatusCode == 404)
                {
                    Interlocked.CompareExchange(ref missing, error, null);
                }
            }));
        }
        RequireSeriesContext(context, ct);
        if (missing != null) throw missing;
    }

    public async Task MarkAllReadAsync(CancellationToken ct = default)
    {
        var snapshot = _readCutoff;
        if (snapshot == null || !client.IsCurrentContext(snapshot.Value.Context))
            throw new InvalidOperationException("Reload notifications before marking them all read.");
        var (context, cutoff) = snapshot.Value;
        await client.SendNoContentRequestAsync(context, HttpMethod.Post, "/api/v2/notifications/read-all",
            new Dictionary<string, object?> { ["through"] = cutoff }, ct);
        if (client.IsCurrentContext(context)) MarkedAllRead?.Invoke(context);
    }

    public Task<NotificationCapability> GetCapabilityAsync(CancellationToken ct = default)
        => client.GetAsync<NotificationCapability>("/api/v2/notifications/capabilities", ct);

    public Task<NotificationEmailPreferences> GetEmailPreferencesAsync(CancellationToken ct = default)
        => client.GetAsync<NotificationEmailPreferences>("/api/v2/notifications/email-preferences", ct);

    public Task<NotificationEmailPreferences> UpdateEmailPreferencesAsync(NotificationEmailPreferencesUpdate update, CancellationToken ct = default)
        => client.PutAsync<NotificationEmailPreferences>("/api/v2/notifications/email-preferences", update, ct);

    public async Task<NotificationEmailPreferences> RequestEmailAddressAsync(string email, CancellationToken ct = default)
    {
        var context = client.CaptureContext();
        await QueueEmailVerificationAsync(context, email, ct);
        if (!client.IsCurrentContext(context)) throw new OperationCanceledException("Notification context changed.", ct);
        return await GetEmailPreferencesAsync(ct);
    }

    public async Task<NotificationEmailVerificationReceipt> QueueEmailVerificationAsync(ApiRequestContext context, string email, CancellationToken ct = default)
    {
        var key = (client.CaptureIdentityContext(), email);
        var intent = _emailIntents.GetOrAdd(key, _ => Guid.NewGuid().ToString());
        var receipt = await client.SendRequestAsync<NotificationEmailVerificationReceipt>(context, HttpMethod.Put, "/api/v2/notifications/email-preferences/address",
            new Dictionary<string, object?> { ["verification_id"] = intent, ["email"] = email }, ct);
        _emailIntents.TryRemove(key, out _);
        return receipt;
    }

    public Task<NotificationEmailPreferences> ClearEmailAddressAsync(CancellationToken ct = default)
        => client.DeleteReturningAsync<NotificationEmailPreferences>("/api/v2/notifications/email-preferences/address", ct);

    public Task<NotificationDiscordPreferences> GetDiscordPreferencesAsync(CancellationToken ct = default)
        => client.GetAsync<NotificationDiscordPreferences>("/api/v2/notifications/discord-preferences", ct);

    public Task<NotificationDiscordPreferences> UpdateDiscordPreferencesAsync(string mode, CancellationToken ct = default)
        => client.PutAsync<NotificationDiscordPreferences>(
            "/api/v2/notifications/discord-preferences",
            new Dictionary<string, object?> { ["mode"] = mode },
            ct);

    public Task<NotificationDiscordPreferences> UpdateDiscordPreferencesAsync(ApiRequestContext context, string mode, CancellationToken ct = default)
        => client.SendRequestAsync<NotificationDiscordPreferences>(context, HttpMethod.Put, "/api/v2/notifications/discord-preferences",
            new Dictionary<string, object?> { ["mode"] = mode }, ct);

    public Task<NotificationDiscordLinkInit> StartDiscordLinkAsync(CancellationToken ct = default)
        => client.PostAsync<NotificationDiscordLinkInit>("/api/v2/notifications/discord/link/init", new Dictionary<string, object?>(), ct);

    public Task<NotificationDiscordLinkInit> StartDiscordLinkAsync(ApiRequestContext context, CancellationToken ct = default)
        => client.SendRequestAsync<NotificationDiscordLinkInit>(context, HttpMethod.Post, "/api/v2/notifications/discord/link/init", new Dictionary<string, object?>(), ct);

    public Task UnlinkDiscordAsync(CancellationToken ct = default)
        => client.DeleteAsync("/api/v2/notifications/discord-link", ct);

    public Task UnlinkDiscordAsync(ApiRequestContext context, CancellationToken ct = default)
        => client.SendNoContentRequestAsync(context, HttpMethod.Delete, "/api/v2/notifications/discord-link", null, ct);

    public async Task<List<NotificationWebhook>> GetWebhooksAsync(CancellationToken ct = default)
    {
        var context = client.CaptureContext();
        var rows = await BrowseV2.AllAsync<NotificationWebhook>(client, "/api/v2/notifications/webhooks", ct);
        foreach (var row in rows) RememberWebhook(row, context, ct);
        return rows;
    }

    public Task<NotificationWebhook> CreateWebhookAsync(NotificationWebhookInput input, CancellationToken ct = default)
        => client.PostAsync<NotificationWebhook>("/api/v2/notifications/webhooks", JsonSerializer.SerializeToElement(input, V2Json.Options), ct);

    public async Task<NotificationWebhook> UpdateWebhookAsync(string id, NotificationWebhookInput input, CancellationToken ct = default)
    {
        var owner = client.CaptureIdentityContext();
        var context = client.CaptureContext();
        var saved = await client.PutWithETagAsync<NotificationWebhook>($"/api/v2/notifications/webhooks/{Uri.EscapeDataString(id)}",
            JsonSerializer.SerializeToElement(input, V2Json.Options), WebhookRevision(id), ct);
        // The write is confirmed, but a retired read generation cannot supply the next validator.
        if (!client.IsCurrentContext(context) && client.IsCurrentIdentityContext(owner)) return saved;
        RememberWebhook(saved, context, ct);
        return saved;
    }

    public async Task DeleteWebhookAsync(string id, CancellationToken ct = default)
    {
        await client.DeleteWithETagAsync($"/api/v2/notifications/webhooks/{Uri.EscapeDataString(id)}", WebhookRevision(id), ct);
        _webhookRevisions.TryRemove(id, out _);
    }

    public Task<SigningSecretResponse> RotateWebhookSecretAsync(string id, CancellationToken ct = default)
        => client.PostAsync<SigningSecretResponse>(
            $"/api/v2/notifications/webhooks/{Uri.EscapeDataString(id)}/rotate-secret",
            new Dictionary<string, object?>(),
            ct);

    public Task<NotificationWebhookTestResult> TestWebhookAsync(string id, CancellationToken ct = default)
        => client.PostAsync<NotificationWebhookTestResult>(
            $"/api/v2/notifications/webhooks/{Uri.EscapeDataString(id)}/test",
            new Dictionary<string, object?>(),
            ct);

    public async Task<List<WebPushSubscriptionView>> GetWebPushSubscriptionsAsync(CancellationToken ct = default)
        => await BrowseV2.AllAsync<WebPushSubscriptionView>(client, "/api/v2/notifications/web-push/subscriptions", ct);

    public Task DeleteWebPushSubscriptionAsync(string id, CancellationToken ct = default)
        => client.DeleteAsync($"/api/v2/notifications/web-push/subscriptions/{Uri.EscapeDataString(id)}", ct);

    private string WebhookRevision(string id)
        => _webhookRevisions.TryGetValue(id, out var revision) && client.IsCurrentContext(revision.Context)
            ? revision.ETag : throw new InvalidOperationException("Reload notification destinations before saving changes.");

    private void RememberWebhook(NotificationWebhook row, ApiRequestContext context, CancellationToken ct)
    {
        if (!client.IsCurrentContext(context)) throw new OperationCanceledException("Notification context changed.", ct);
        if (!string.IsNullOrEmpty(row.ETag)) _webhookRevisions[row.Id] = (context, row.ETag);
        else _webhookRevisions.TryRemove(row.Id, out _);
    }

}
