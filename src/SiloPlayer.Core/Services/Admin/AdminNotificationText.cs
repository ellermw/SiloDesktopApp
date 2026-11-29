using SiloPlayer.Core.Localization;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>The official English AST rendered to ICU, 4a1ee058e web/src/locales/en.json (the Processing, paused-banner and
/// days/hours-unit messages were removed upstream by f42b93271), with these deliberate differences: rich emphasis is plain native
/// text and links are separate native actions (eight messages), and the two server-channel test-result messages
/// (<c>serverChannels.testResult</c>, <c>testResultWithMessage</c>) write ", " between the HTTP status and the duration where the
/// official text runs them together ("HTTP 200123ms", which the official source itself calls a known quirk). The native text is
/// kept readable; it is not the official string. Every other message is the official one. Admin keys are excluded
/// from the generated interface catalog, as with the existing Admin domain tables.</summary>
public static class AdminNotificationText
{
    private static readonly IReadOnlyDictionary<string, string> English = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["web.admin.settings.notifications.delivery"] = "Delivery channels",
        ["web.admin.settings.notifications.deliveryDescription"] = "Choose where Silo sends notifications. You can configure any channel before turning it on.",
        ["web.admin.settings.notifications.digestHour"] = "Daily summary hour",
        ["web.admin.settings.notifications.digestHourDescription"] = "In the server's own time zone.",
        ["web.admin.settings.notifications.discord.appConnected"] = "App configured",
        ["web.admin.settings.notifications.discord.application"] = "Application",
        ["web.admin.settings.notifications.discord.appNotConnected"] = "App not configured",
        ["web.admin.settings.notifications.discord.artwork"] = "Artwork",
        ["web.admin.settings.notifications.discord.artworkDescription"] = "Server images reveal your server URL to anyone who sees the message.",
        ["web.admin.settings.notifications.discord.artworkOff"] = "No artwork",
        ["web.admin.settings.notifications.discord.artworkProvider"] = "Provider images only",
        ["web.admin.settings.notifications.discord.artworkServer"] = "Provider and server images",
        ["web.admin.settings.notifications.discord.botToken"] = "Bot token",
        ["web.admin.settings.notifications.discord.clearConfirm"] = "Clear credentials",
        ["web.admin.settings.notifications.discord.clearCredentials"] = "Clear credentials",
        ["web.admin.settings.notifications.discord.clearDescription"] = "Account linking and Discord direct messages stop working immediately.",
        ["web.admin.settings.notifications.discord.cleared"] = "Discord credentials cleared",
        ["web.admin.settings.notifications.discord.clearTitle"] = "Clear Discord app credentials?",
        ["web.admin.settings.notifications.discord.clientId"] = "Client ID",
        ["web.admin.settings.notifications.discord.clientSecret"] = "Client secret",
        ["web.admin.settings.notifications.discord.copyLink"] = "Copy link",
        ["web.admin.settings.notifications.discord.delivery"] = "Delivery",
        ["web.admin.settings.notifications.discord.description"] = "Direct messages from your Discord bot to linked accounts.",
        ["web.admin.settings.notifications.discord.enterClientId"] = "Enter the Client ID to generate the invite link.",
        ["web.admin.settings.notifications.discord.fromBotPage"] = "From the application's Bot page.",
        ["web.admin.settings.notifications.discord.fromOAuth2Page"] = "From the application's OAuth2 page.",
        ["web.admin.settings.notifications.discord.guideBot"] = "Bot page: reset and copy the Token. Leave all Privileged Gateway Intents (Presence, Server Members, Message Content) off — Silo never connects to the gateway; it only sends DMs.",
        ["web.admin.settings.notifications.discord.guideCreate"] = "Create an application (or open an existing one).",
        ["web.admin.settings.notifications.discord.guideGrant"] = "Keep Requires OAuth2 Code Grant off, or the invite link below won't work. Enable Public Bot only if someone other than the application owner will be inviting it.",
        ["web.admin.settings.notifications.discord.guideIntro"] = "Set up at {site}:",
        ["web.admin.settings.notifications.discord.guideInvite"] = "Paste the three credentials below, save, then use the invite button to add the bot to your Discord server. It needs no role permissions — membership alone lets it DM members, and users must share that server with the bot to receive DMs.",
        ["web.admin.settings.notifications.discord.guideOAuth"] = "OAuth2 page: copy the Client ID, reset and copy the Client Secret, and under Redirects add{callback}using this server's public URL — it must match exactly.",
        ["web.admin.settings.notifications.discord.guidePublicUrl"] = "public URL",
        ["web.admin.settings.notifications.discord.invite"] = "Invite bot to server",
        ["web.admin.settings.notifications.discord.inviteCopied"] = "Invite link copied",
        ["web.admin.settings.notifications.discord.inviteCopyFailed"] = "Couldn’t copy the invite link. Use “Invite bot to server” to open it directly.",
        ["web.admin.settings.notifications.discord.mustBeInServer"] = "Users must be in that server to receive DMs.",
        ["web.admin.settings.notifications.discord.perEpisode"] = "Allow per-episode DMs",
        ["web.admin.settings.notifications.discord.saved"] = "Discord credentials saved",
        ["web.admin.settings.notifications.discord.saveFirst"] = "Save first; the test uses the stored credentials.",
        ["web.admin.settings.notifications.discord.saving"] = "Saving...",
        ["web.admin.settings.notifications.discord.setupGuide"] = "Setup guide",
        ["web.admin.settings.notifications.discord.testFailed"] = "Test request failed.",
        ["web.admin.settings.notifications.discord.testing"] = "Testing...",
        ["web.admin.settings.notifications.discord.testResult"] = "{outcome, select, ok {Success ({duration_ms}ms)} other {Failed ({duration_ms}ms)}}",
        ["web.admin.settings.notifications.discord.testResultWithMessage"] = "{outcome, select, ok {Success ({duration_ms}ms): {message}} other {Failed ({duration_ms}ms): {message}}}",
        ["web.admin.settings.notifications.discord.testToken"] = "Test bot token",
        ["web.admin.settings.notifications.email.description"] = "Daily summaries or per-episode emails for people who opt in.",
        ["web.admin.settings.notifications.email.mailMissing"] = "Mail server not set up",
        ["web.admin.settings.notifications.email.mailMissingStatus"] = "Mail server not set up. No email can send until it is; set it up on the Email page.",
        ["web.admin.settings.notifications.email.mailReady"] = "Mail server set up",
        ["web.admin.settings.notifications.email.mailReadyStatus"] = "Mail server set up. Change it on the Email page.",
        ["web.admin.settings.notifications.email.perEpisode"] = "Allow per-episode emails",
        ["web.admin.settings.notifications.email.summaryAt"] = "Summary at {time}",
        ["web.admin.settings.notifications.email.title"] = "Email",
        ["web.admin.settings.notifications.enableChannel"] = "Enable {channel}",
        ["web.admin.settings.notifications.inApp.description"] = "Notification inbox in the web, mobile, and TV apps.",
        ["web.admin.settings.notifications.inApp.title"] = "In-app",
        ["web.admin.settings.notifications.loadFailedDescription"] = "Controls are hidden so you don’t overwrite your server’s current settings. Reload to try again.",
        ["web.admin.settings.notifications.loadFailedTitle"] = "Couldn't load notification settings",
        ["web.admin.settings.notifications.perEpisodeOffDescription"] = "When off, people receive a daily summary instead.",
        ["web.admin.settings.notifications.relay.applyUrl"] = "Register or rotate the credential above to apply the new relay URL.",
        ["web.admin.settings.notifications.relay.chipConfigured"] = "Registered",
        ["web.admin.settings.notifications.relay.chipFirstSend"] = "Registers on first send",
        ["web.admin.settings.notifications.relay.chipReregister"] = "Re-registration required",
        ["web.admin.settings.notifications.relay.clearConfirm"] = "Clear credential",
        ["web.admin.settings.notifications.relay.clearCredential"] = "Clear credential",
        ["web.admin.settings.notifications.relay.clearDescription"] = "Mobile push notifications will stop immediately until you re-register a relay.",
        ["web.admin.settings.notifications.relay.cleared"] = "Push relay credential cleared",
        ["web.admin.settings.notifications.relay.clearFailed"] = "Failed to clear relay credential",
        ["web.admin.settings.notifications.relay.clearing"] = "Clearing...",
        ["web.admin.settings.notifications.relay.clearTitle"] = "Clear the push relay credential?",
        ["web.admin.settings.notifications.relay.credential"] = "Credential: {prefix}",
        ["web.admin.settings.notifications.relay.deploymentId"] = "Deployment ID",
        ["web.admin.settings.notifications.relay.deploymentIdDescription"] = "Created for you when you register.",
        ["web.admin.settings.notifications.relay.description"] = "Push notifications to iOS and Android apps via Silo’s relay (APNs and FCM).",
        ["web.admin.settings.notifications.relay.expirationUnknown"] = "Credential expiration unknown. Silo refreshes it automatically.",
        ["web.admin.settings.notifications.relay.expired"] = "Credential expired. Silo renews it before the next push.",
        ["web.admin.settings.notifications.relay.expires"] = "Credential expires {date}. Silo renews it automatically.",
        ["web.admin.settings.notifications.relay.noCredential"] = "No relay credential is registered.",
        ["web.admin.settings.notifications.relay.notRegistered"] = "Not registered yet. Silo registers automatically on the first push.",
        ["web.admin.settings.notifications.relay.ready"] = "Relay registered — deployment {deployment}.",
        ["web.admin.settings.notifications.relay.readyKey"] = "Relay registered — deployment {deployment}, key {key}.",
        ["web.admin.settings.notifications.relay.readyKeyRelay"] = "Relay registered — deployment {deployment}, key {key}, request {request}.",
        ["web.admin.settings.notifications.relay.readyRelay"] = "Relay registered — deployment {deployment}, request {request}.",
        ["web.admin.settings.notifications.relay.register"] = "Register relay",
        ["web.admin.settings.notifications.relay.registered"] = "Push relay registered",
        ["web.admin.settings.notifications.relay.registerFailed"] = "Relay registration failed",
        ["web.admin.settings.notifications.relay.reregister"] = "Re-register relay",
        ["web.admin.settings.notifications.relay.reregistrationNote"] = "Push delivery is paused because the relay credential was cleared or the relay disabled this deployment. Re-register to create a new deployment and resume delivery.",
        ["web.admin.settings.notifications.relay.rotate"] = "Rotate credential",
        ["web.admin.settings.notifications.relay.url"] = "Relay URL",
        ["web.admin.settings.notifications.relay.urlDescription"] = "Applied when you register or rotate the credential below.",
        ["web.admin.settings.notifications.reload"] = "Reload",
        ["web.admin.settings.notifications.serverChannels.add"] = "Add server channel",
        ["web.admin.settings.notifications.serverChannels.addTitle"] = "Add server channel",
        ["web.admin.settings.notifications.serverChannels.create"] = "Create",
        ["web.admin.settings.notifications.serverChannels.created"] = "Channel \"{name}\" created",
        ["web.admin.settings.notifications.serverChannels.createFailed"] = "Failed to create channel",
        ["web.admin.settings.notifications.serverChannels.currentHost"] = "Leave blank to keep {host}",
        ["web.admin.settings.notifications.serverChannels.delete"] = "Delete",
        ["web.admin.settings.notifications.serverChannels.deleteConfirm"] = "Delete",
        ["web.admin.settings.notifications.serverChannels.deleteDescription"] = "Silo will stop posting server events to this channel. This can’t be undone.",
        ["web.admin.settings.notifications.serverChannels.deleteTitle"] = "Delete \"{name}\"?",
        ["web.admin.settings.notifications.serverChannels.dialogDescription"] = "Posts server-wide events to a shared channel without filtering by account or library access. Discord webhook URLs post as embeds; other HTTPS URLs receive signed JSON.",
        ["web.admin.settings.notifications.serverChannels.disabled"] = "Disabled",
        ["web.admin.settings.notifications.serverChannels.disabledReason"] = "Disabled: {reason} Turn the channel back on to resume posting new events.",
        ["web.admin.settings.notifications.serverChannels.edit"] = "Edit",
        ["web.admin.settings.notifications.serverChannels.editTitle"] = "Edit \"{name}\"",
        ["web.admin.settings.notifications.serverChannels.empty"] = "No server channels yet. Create one to broadcast new content and request activity.",
        ["web.admin.settings.notifications.serverChannels.enabled"] = "Enabled",
        ["web.admin.settings.notifications.serverChannels.events.mediaRequests"] = "Media requests",
        ["web.admin.settings.notifications.serverChannels.events.newAudiobooks"] = "New audiobooks",
        ["web.admin.settings.notifications.serverChannels.events.newContent"] = "New content",
        ["web.admin.settings.notifications.serverChannels.events.newEbooks"] = "New ebooks",
        ["web.admin.settings.notifications.serverChannels.events.newEpisodes"] = "New episodes",
        ["web.admin.settings.notifications.serverChannels.events.newMovies"] = "New movies",
        ["web.admin.settings.notifications.serverChannels.events.requestApproved"] = "Request approved",
        ["web.admin.settings.notifications.serverChannels.events.requestDeclined"] = "Request declined",
        ["web.admin.settings.notifications.serverChannels.events.requestFulfilled"] = "Request fulfilled",
        ["web.admin.settings.notifications.serverChannels.events.requestSubmitted"] = "Request submitted",
        ["web.admin.settings.notifications.serverChannels.httpError"] = "HTTP error",
        ["web.admin.settings.notifications.serverChannels.httpStatus"] = "HTTP {status}",
        ["web.admin.settings.notifications.serverChannels.lastFailure"] = "Last failure: {detail}. Check the webhook URL.",
        ["web.admin.settings.notifications.serverChannels.lastFailureWhen"] = "Last failure {when}: {detail}. Check the webhook URL.",
        ["web.admin.settings.notifications.serverChannels.lastPost"] = "Last post: {when}",
        ["web.admin.settings.notifications.serverChannels.name"] = "Name",
        ["web.admin.settings.notifications.serverChannels.namePlaceholder"] = "Community #new-content",
        ["web.admin.settings.notifications.serverChannels.noEvents"] = "No events selected",
        ["web.admin.settings.notifications.serverChannels.replaceUrl"] = "Replace URL (optional)",
        ["web.admin.settings.notifications.serverChannels.rotateSecret"] = "Rotate secret",
        ["web.admin.settings.notifications.serverChannels.saving"] = "Saving…",
        ["web.admin.settings.notifications.serverChannels.test"] = "Test",
        ["web.admin.settings.notifications.serverChannels.testFailed"] = "Test request failed",
        // The status and duration are separate values; a literal separator keeps them readable.
        ["web.admin.settings.notifications.serverChannels.testResult"] = "{outcome, select, ok {{status, select, none {Test succeeded ({duration_ms}ms)} other {Test succeeded (HTTP {status}, {duration_ms}ms)}}} other {{status, select, none {Test failed ({duration_ms}ms)} other {Test failed (HTTP {status}, {duration_ms}ms)}}}}",
        ["web.admin.settings.notifications.serverChannels.testResultWithMessage"] = "{outcome, select, ok {{status, select, none {Test succeeded ({duration_ms}ms) — {message}} other {Test succeeded (HTTP {status}, {duration_ms}ms) — {message}}}} other {{status, select, none {Test failed ({duration_ms}ms) — {message}} other {Test failed (HTTP {status}, {duration_ms}ms) — {message}}}}}",
        ["web.admin.settings.notifications.serverChannels.url"] = "URL",
        ["web.admin.settings.notifications.serverChannels.urlRequired"] = "A webhook URL is required",
        ["web.admin.settings.notifications.serverChannelsCard.batchWindow"] = "Batch window",
        ["web.admin.settings.notifications.serverChannelsCard.batchWindowDescription"] = "New content waits this long so a season posts as one message.",
        ["web.admin.settings.notifications.serverChannelsCard.description"] = "Server-wide announcements posted to shared Discord or custom webhooks.",
        ["web.admin.settings.notifications.serverChannelsCard.destinations"] = "{count, plural, one {{count_text} channel} other {{count_text} channels}}",
        ["web.admin.settings.notifications.serverChannelsCard.failing"] = "{count, plural, one {{count_text} failing} other {{count_text} failing}}",
        ["web.admin.settings.notifications.serverChannelsCard.mentionRequester"] = "Mention the requester on Discord",
        ["web.admin.settings.notifications.serverChannelsCard.mentionRequesterDescription"] = "Unlinked accounts show their Silo username instead.",
        ["web.admin.settings.notifications.serverChannelsCard.title"] = "Server channels",
        ["web.admin.settings.notifications.title"] = "Notifications",
        ["web.admin.settings.notifications.unit.seconds"] = "seconds",
        ["web.admin.settings.notifications.webhooks.allowPrivate"] = "Allow webhooks to private addresses",
        ["web.admin.settings.notifications.webhooks.allowPrivateDescription"] = "Allows localhost and LAN addresses. For development only.",
        ["web.admin.settings.notifications.webhooks.allowPrivateWarning"] = "Any user with webhook access can make this server send requests to internal network addresses.",
        ["web.admin.settings.notifications.webhooks.deliveries"] = "Deliveries per person",
        ["web.admin.settings.notifications.webhooks.deliveriesDescription"] = "Enforced per server instance, not shared across a cluster. Extra webhook deliveries are dropped, though in-app notifications still arrive.",
        ["web.admin.settings.notifications.webhooks.description"] = "Discord or custom HTTPS webhooks that people set up for themselves.",
        ["web.admin.settings.notifications.webhooks.perMinute"] = "per minute",
        ["web.admin.settings.notifications.webhooks.perPerson"] = "Webhooks per person",
        ["web.admin.settings.notifications.webhooks.privateAllowed"] = "Private addresses allowed",
        ["web.admin.settings.notifications.webhooks.title"] = "Personal webhooks",
        ["web.admin.settings.notifications.webPush.description"] = "Browser push to subscribed devices.",
        ["web.admin.settings.notifications.webPush.title"] = "Web push",
        ["web.common.signingSecret.copied"] = "Signing secret copied",
        ["web.common.signingSecret.copy"] = "Copy signing secret",
        ["web.common.signingSecret.copyFailed"] = "Failed to copy to clipboard",
        ["web.common.signingSecret.description"] = "Silo signs webhooks with this secret so your service can verify them. Save it now — it’s shown only once, but you can rotate it if lost.",
        ["web.common.signingSecret.saved"] = "I've saved it",
        ["web.common.signingSecret.title"] = "Save your signing secret",
        ["web.notifications.pushPrivacy.generic"] = "Each push contains no private details; the app fetches the notification content directly from your server after receiving it.",
        ["web.notifications.pushPrivacy.metadata"] = "The relay does not receive notification titles, message bodies, media names, usernames, profile names, or your server URL. To deliver notifications and operate the service, it processes technical metadata including an opaque deployment ID, push delivery timing, request status, app topic, the IP address your server uses to contact the relay, and a hashed device push token. Apple or Google may also process standard push delivery metadata for their platforms.",
        ["web.notifications.pushPrivacy.relay"] = "When push notifications are enabled, your Silo Server sends a content-free request to Silo's push relay so Silo can deliver notifications through Apple Push Notification service or Firebase Cloud Messaging. The relay is fully open source.",
        ["web.notifications.pushPrivacy.title"] = "Privacy disclosure",
    };
    public static IReadOnlyCollection<string> Keys => English.Keys.ToArray();
    /// <summary>Third-party text (a channel name, a host, a server message) made safe to show: control, format, line and
    /// paragraph separator and bidirectional override/isolate characters become single spaces, runs of white space collapse,
    /// the result is trimmed and cut to <paramref name="max"/> characters with an ellipsis. Never throws and never splits a surrogate pair.
    /// U+200C (zero-width non-joiner) and U+200D (zero-width joiner) are kept where they join something, because emoji sequences and
    /// Persian and other scripts need them; a repeated joiner, one at the start or after a gap, and a trailing one are dropped.</summary>
    public static string Plain(string? value, int max = 64)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var text = new System.Text.StringBuilder(Math.Min(value.Length, max + 1)); var count = 0; var gap = false;
        static bool Joiner(char c) => c is '\u200C' or '\u200D';
        string Done() { while (text.Length > 0 && Joiner(text[^1])) text.Length--; return text.ToString(); }
        foreach (var rune in value.EnumerateRunes())
        {
            if (rune.Value is 0x200C or 0x200D)
            {
                if (text.Length == 0 || gap || Joiner(text[^1])) continue;
                if (count >= max) { var kept = Done(); return kept + "…"; }
                text.Append((char)rune.Value); count++; continue;
            }
            var category = System.Text.Rune.GetUnicodeCategory(rune);
            var neutral = System.Text.Rune.IsControl(rune) || System.Text.Rune.IsWhiteSpace(rune) || category is System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.LineSeparator
                or System.Globalization.UnicodeCategory.ParagraphSeparator or System.Globalization.UnicodeCategory.PrivateUse or System.Globalization.UnicodeCategory.OtherNotAssigned || rune.Value is 0x061C or 0x200E or 0x200F or >= 0x202A and <= 0x202E or >= 0x2066 and <= 0x2069;
            if (neutral) { gap = text.Length > 0; continue; }
            if (gap) { if (count >= max) { var kept = Done(); return kept + "…"; } text.Append(' '); count++; gap = false; }
            if (count >= max) { var kept = Done(); return kept + "…"; }
            text.Append(rune.ToString()); count++;
        }
        return Done();
    }
    public static string T(string key, params (string Name, object? Value)[] values)
    {
        if (!key.Contains('.') || key.StartsWith("common.", StringComparison.Ordinal)) return AdminText.T(key, values.ToDictionary(v => v.Name, v => v.Value));
        var arguments = values.ToDictionary(v => v.Name, v => v.Value, StringComparer.Ordinal);
        return English.TryGetValue(key, out var text) ? AdminText.Format(text, arguments) : AdminText.Has(key) ? AdminText.T(key, arguments) : AppStrings.Get(key, arguments, fallback: key);
    }
}
