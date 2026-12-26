using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Notifications;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Localization;
using SiloPlayer.Helpers;

namespace SiloPlayer.ViewModels;

public partial class NotificationSettingsViewModel(NotificationsApi notificationsApi, AuthService? authService = null) : ObservableObject
{
    public ObservableCollection<NotificationWebhook> Webhooks { get; } = [];
    public ObservableCollection<WebPushSubscriptionView> WebPushSubscriptions { get; } = [];
    /// <summary>Other destinations: plugin-provided notification services (official #3550).</summary>
    public NotificationPluginDestinationsState PluginDestinations { get; } = new(notificationsApi);

    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string? _errorMessage;
    [ObservableProperty] private string? _statusMessage;
    [ObservableProperty] private NotificationPreferences _preferences = new();
    [ObservableProperty] private bool _notificationsEnabled;
    [ObservableProperty] private bool _notifyNextUp;
    [ObservableProperty] private NotificationCapability _capability = new();
    [ObservableProperty] private NotificationEmailPreferences _emailPreferences = new();
    [ObservableProperty] private NotificationDiscordPreferences _discordPreferences = new();
    [ObservableProperty] private string _emailMode = "off";
    [ObservableProperty] private string _discordMode = "off";
    [ObservableProperty] private string _emailAddressInput = "";
    [ObservableProperty] private bool _hasEmail;
    [ObservableProperty] private bool _hasDiscord;
    [ObservableProperty] private bool _hasWebPush;
    [ObservableProperty] private bool _hasWebhooks;
    [ObservableProperty] private bool _hasWebPushSubscriptions;
    [ObservableProperty] private bool _hasWebhookEntries;
    [ObservableProperty] private int _maxWebhooks = 10;

    public string EmailDigestDescription => $"Daily digest around {Capability.Email.DigestHour:00}:00 server time.";
    public string DiscordDigestDescription => $"Daily digest around {Capability.Discord.DigestHour:00}:00 server time.";
    public bool CanManageDiscord => authService?.SelectedProfile is { IsPrimary: true } profile
        && profile.Id == notificationsApi.RequestContext.ProfileId && !IsBusy;
    public bool DiscordPrimaryNoticeVisible => !CanManageDiscord && !IsBusy;
    public string DiscordPrimaryNotice => AppStrings.Get("web.settings.notifications.discord.primaryOnly");
    partial void OnIsBusyChanged(bool value) { OnPropertyChanged(nameof(CanManageDiscord)); OnPropertyChanged(nameof(DiscordPrimaryNoticeVisible)); }

    public void RefreshDiscordAuthority()
    { OnPropertyChanged(nameof(CanManageDiscord)); OnPropertyChanged(nameof(DiscordPrimaryNoticeVisible)); }

    private ApiRequestContext? CaptureDiscordAuthority()
    {
        RefreshDiscordAuthority();
        if (!CanManageDiscord) { ErrorMessage = DiscordPrimaryNotice; return null; }
        return notificationsApi.RequestContext;
    }
    public bool IsEmailEnabled => !string.Equals(EmailMode, "off", StringComparison.Ordinal);
    public bool IsDiscordEnabled => !string.Equals(DiscordMode, "off", StringComparison.Ordinal);
    public bool HasVerifiedEmail => !string.IsNullOrWhiteSpace(EmailPreferences.CustomEmail);
    public bool HasPendingEmail => !string.IsNullOrWhiteSpace(EmailPreferences.PendingEmail);
    public bool CanToggleEmail => IsEmailEnabled || HasVerifiedEmail;
    public string EmailAddressActionText => HasVerifiedEmail ? AppStrings.Get("web.settings.notifications.email.change") : AppStrings.Get("web.settings.notifications.email.addAddress");
    public string EmailDestinationText => HasVerifiedEmail
        ? EmailPreferences.CustomEmail
        : AppStrings.Get("web.settings.notifications.email.noAddress");
    public string EmailPendingText => HasPendingEmail
        ? AppStrings.Get("web.settings.notifications.email.pending", new Dictionary<string, object?> { ["email"] = EmailPreferences.PendingEmail })
        : "";
    public bool CanAddWebhook => HasWebhooks && Webhooks.Count < MaxWebhooks;
    public bool IsWebhookLimitReached => HasWebhooks && !CanAddWebhook;
    public string WebhookLimitText => $"Limit of {MaxWebhooks} webhooks reached";

    partial void OnEmailModeChanged(string value)
    {
        OnPropertyChanged(nameof(IsEmailEnabled));
        OnPropertyChanged(nameof(CanToggleEmail));
    }
    partial void OnDiscordModeChanged(string value) => OnPropertyChanged(nameof(IsDiscordEnabled));
    partial void OnEmailPreferencesChanged(NotificationEmailPreferences value)
    {
        OnPropertyChanged(nameof(HasVerifiedEmail));
        OnPropertyChanged(nameof(HasPendingEmail));
        OnPropertyChanged(nameof(CanToggleEmail));
        OnPropertyChanged(nameof(EmailAddressActionText));
        OnPropertyChanged(nameof(EmailDestinationText));
        OnPropertyChanged(nameof(EmailPendingText));
    }

    partial void OnMaxWebhooksChanged(int value)
    {
        OnPropertyChanged(nameof(CanAddWebhook));
        OnPropertyChanged(nameof(IsWebhookLimitReached));
        OnPropertyChanged(nameof(WebhookLimitText));
    }

    public async Task LoadAsync()
    {
        if (IsLoading) return;
        RefreshDiscordAuthority();
        IsLoading = true;
        ErrorMessage = null;
        try
        {
            var loadContext = notificationsApi.RequestContext;
            var prefsTask = notificationsApi.GetPreferencesAsync();
            var capabilityTask = notificationsApi.GetCapabilityAsync();
            await Task.WhenAll(prefsTask, capabilityTask);
            Preferences = prefsTask.Result;
            NotificationsEnabled = Preferences.Enabled;
            NotifyNextUp = Preferences.NotifyNextUp;
            Capability = capabilityTask.Result;
            HasEmail = Capability.Email.Available;
            HasDiscord = Capability.Discord.Available;
            HasWebPush = Capability.WebPush.Available;
            HasWebhooks = Capability.Webhooks.Available;
            MaxWebhooks = Capability.Webhooks.MaxPerProfile > 0 ? Capability.Webhooks.MaxPerProfile : 10;

            var optional = new List<Task>();
            Task<NotificationEmailPreferences>? emailTask = null;
            Task<NotificationDiscordPreferences>? discordTask = null;
            Task<List<WebPushSubscriptionView>>? pushTask = null;
            Task<List<NotificationWebhook>>? webhooksTask = null;
            if (HasEmail) { emailTask = notificationsApi.GetEmailPreferencesAsync(); optional.Add(emailTask); }
            if (HasDiscord) { discordTask = notificationsApi.GetDiscordPreferencesAsync(); optional.Add(discordTask); }
            if (HasWebPush) { pushTask = notificationsApi.GetWebPushSubscriptionsAsync(); optional.Add(pushTask); }
            if (HasWebhooks) { webhooksTask = notificationsApi.GetWebhooksAsync(); optional.Add(webhooksTask); }
            await Task.WhenAll(optional);

            if (emailTask is not null)
            {
                EmailPreferences = emailTask.Result;
                EmailMode = EmailPreferences.Mode;
            }
            if (discordTask is not null)
            {
                DiscordPreferences = discordTask.Result;
                DiscordMode = DiscordPreferences.Mode;
            }
            WebPushSubscriptions.Clear();
            if (pushTask is not null)
                foreach (var subscription in pushTask.Result) WebPushSubscriptions.Add(subscription);
            Webhooks.Clear();
            if (webhooksTask is not null)
                foreach (var webhook in webhooksTask.Result) Webhooks.Add(webhook);
            RefreshCollectionState();
            await PluginDestinations.LoadAsync(Capability, loadContext);
            OnPropertyChanged(nameof(EmailDigestDescription));
            OnPropertyChanged(nameof(DiscordDigestDescription));
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.DisplayMessage();
        }
        finally
        {
            IsLoading = false;
        }
    }

    public async Task SavePreferencesAsync()
        => await RunAsync(async () =>
        {
            Preferences = await notificationsApi.UpdatePreferencesAsync(new NotificationPreferences
            {
                ProfileId = Preferences.ProfileId,
                Enabled = NotificationsEnabled,
                NotifyNextUp = NotifyNextUp,
            });
            NotificationsEnabled = Preferences.Enabled;
            NotifyNextUp = Preferences.NotifyNextUp;
            StatusMessage = "Notification preferences saved.";
        });

    public async Task SaveEmailEnabledAsync(bool enabled)
    {
        if (enabled && !HasVerifiedEmail) return;
        EmailMode = enabled ? "daily_digest" : "off";
        await SaveEmailModeAsync();
    }

    public async Task SaveDiscordEnabledAsync(bool enabled)
    {
        if (!DiscordPreferences.Linked || !CanManageDiscord) return;
        DiscordMode = enabled ? "daily_digest" : "off";
        await SaveDiscordModeAsync();
    }

    public async Task SaveEmailModeAsync()
        => await RunAsync(async () =>
        {
            EmailPreferences = await notificationsApi.UpdateEmailPreferencesAsync(
                new NotificationEmailPreferencesUpdate { Mode = EmailMode });
            EmailMode = EmailPreferences.Mode;
            StatusMessage = "Email notification frequency saved.";
        });

    public async Task<bool> RequestEmailAddressAsync()
    {
        var address = EmailAddressInput.Trim();
        if (address.Length == 0) return false;
        var owner = notificationsApi.CaptureIdentityContext();
        var context = notificationsApi.RequestContext;
        NotificationEmailVerificationReceipt? receipt = null;
        await RunAsync(async () =>
        {
            receipt = await notificationsApi.QueueEmailVerificationAsync(context, address);
            await RefreshAfterWriteAsync(owner, () => notificationsApi.GetEmailPreferencesAsync(),
                preferences => EmailPreferences = preferences);
        }, () => receipt is null
            ? AppStrings.Get("web.notifications.queries.verificationFailed", fallback: "Failed to queue verification request")
            : AppStrings.Get("web.notifications.preferences.loadFailed", fallback: "Couldn’t load preferences."));

        if (receipt is null || !notificationsApi.IsCurrentIdentityContext(owner)) return false;
        StatusMessage = receipt.Current
            ? AppStrings.Get("web.notifications.queries.verificationQueued", fallback: "Verification request queued.")
            : AppStrings.Get("web.notifications.queries.verificationNotPending", fallback: "This verification request is no longer pending.");
        if (EmailAddressInput.Trim() != address) return false;
        EmailAddressInput = "";
        return true;
    }

    public async Task ClearEmailAddressAsync()
        => await RunAsync(async () =>
        {
            EmailPreferences = await notificationsApi.ClearEmailAddressAsync();
            EmailMode = EmailPreferences.Mode;
            StatusMessage = "Email destination removed.";
        });

    public async Task<string?> StartDiscordLinkAsync(Func<Uri, Task<bool>>? launch = null)
    {
        var owner = notificationsApi.CaptureIdentityContext();
        var context = CaptureDiscordAuthority(); if (!context.HasValue) return null;
        bool Current() => notificationsApi.IsCurrentIdentityContext(owner)
            && notificationsApi.RequestContext.AccessGeneration == context.Value.AccessGeneration
            && authService?.SelectedProfile is { IsPrimary: true } profile && profile.Id == context.Value.ProfileId;
        string? url = null;
        await RunAsync(async () =>
        {
            if (!Current()) return;
            var link = await notificationsApi.StartDiscordLinkAsync(context.Value);
            if (!Current()) return;
            if (!ExternalBrowserUrlPolicy.TryGetSafeUri(link.Url, out var uri) || (launch is not null && !await launch(uri)))
                throw new InvalidOperationException("Discord authorization could not be opened.");
            url = link.Url;
        }, () => AppStrings.Get("web.notifications.queries.discordLinkFailed", fallback: "Failed to start Discord link"), Current);
        return Current() ? url : null;
    }

    public async Task SaveDiscordModeAsync()
    {
        var context = CaptureDiscordAuthority(); if (!context.HasValue) return;
        await RunAsync(async () =>
        {
            if (!notificationsApi.IsCurrentContext(context.Value) || authService?.SelectedProfile?.IsPrimary != true) return;
            var saved = await notificationsApi.UpdateDiscordPreferencesAsync(context.Value, DiscordMode);
            if (!notificationsApi.IsCurrentContext(context.Value)) return;
            DiscordPreferences = saved;
            DiscordMode = DiscordPreferences.Mode;
            StatusMessage = "Discord notification frequency saved.";
        });
    }

    public async Task UnlinkDiscordAsync()
    {
        var context = CaptureDiscordAuthority(); if (!context.HasValue) return;
        await RunAsync(async () =>
        {
            if (!notificationsApi.IsCurrentContext(context.Value) || authService?.SelectedProfile?.IsPrimary != true) return;
            await notificationsApi.UnlinkDiscordAsync(context.Value);
            if (!notificationsApi.IsCurrentContext(context.Value)) return;
            DiscordPreferences = new NotificationDiscordPreferences();
            DiscordMode = "off";
            StatusMessage = AppStrings.Get("web.notifications.queries.discordUnlinked", fallback: "Discord account unlinked.");
        });
    }

    public async Task<NotificationWebhook?> SaveWebhookAsync(string? id, NotificationWebhookInput input)
    {
        var owner = notificationsApi.CaptureIdentityContext();
        NotificationWebhook? result = null;
        await RunAsync(async () =>
        {
            try
            {
                result = id is null
                    ? await notificationsApi.CreateWebhookAsync(input)
                    : await notificationsApi.UpdateWebhookAsync(id, input);
            }
            catch (Exception ex) when (id is not null && input.Enabled.HasValue && notificationsApi.IsCurrentIdentityContext(owner)
                && ex is not ApiException { StatusCode: >= 400 and < 500 and not 408 })
            {
                // A lost response may hide a committed toggle. Read once, never replay the PUT.
                try
                {
                    await ReloadWebhooksAsync(owner);
                    if (Webhooks.Any(row => row.Id == id && row.Enabled == input.Enabled)) return;
                }
                catch (Exception readError) { System.Diagnostics.Debug.WriteLine(readError); }
                throw;
            }
            await ReloadWebhooksAsync(owner);
        }, () => result is not null ? WebhookRefreshFailed() : id is null ? WebhookCreateFailed() : WebhookUpdateFailed());
        if (result is null || !notificationsApi.IsCurrentIdentityContext(owner)) return null;
        StatusMessage = id is null
            ? AppStrings.Get("web.settings.notifications.webhooks.created", new Dictionary<string, object?> { ["name"] = result.Name })
            : "Webhook saved.";
        // PUT returns the confirmed row. POST returns only identity and a one-time secret, never list data.
        if (ErrorMessage is not null && id is not null && Webhooks.FirstOrDefault(row => row.Id == id) is { } old)
            Webhooks[Webhooks.IndexOf(old)] = result;
        return result;
    }

    public Task ToggleWebhookAsync(NotificationWebhook webhook, bool enabled)
        => SaveWebhookAsync(webhook.Id, new NotificationWebhookInput { Enabled = enabled });

    private static string WebhookRefreshFailed()
        => AppStrings.Get("web.common.ui.carousel.loadFailed", new Dictionary<string, object?>
        {
            ["title_lower"] = AppStrings.Get("web.settings.notifications.webhooks.title").ToLower(AppStrings.FormatCulture),
        }, "Could not load webhooks.");
    private static string WebhookCreateFailed()
        => AppStrings.Get("web.settings.notifications.webhooks.createFailed", fallback: "Failed to create webhook");
    private static string WebhookUpdateFailed()
        => AppStrings.Get("web.common.toast.notificationWebhooks.updateFailed", fallback: "Failed to update webhook");

    public async Task<NotificationWebhookTestResult?> TestWebhookAsync(string id)
    {
        NotificationWebhookTestResult? result = null;
        await RunAsync(async () => result = await notificationsApi.TestWebhookAsync(id));
        return result;
    }

    public async Task<string?> RotateWebhookSecretAsync(string id)
    {
        string? secret = null;
        await RunAsync(async () => secret = (await notificationsApi.RotateWebhookSecretAsync(id)).SigningSecret);
        return secret;
    }

    public async Task DeleteWebhookAsync(string id)
        => await RunAsync(async () =>
        {
            var owner = notificationsApi.CaptureIdentityContext();
            await notificationsApi.DeleteWebhookAsync(id);
            await ReloadWebhooksAsync(owner);
            if (!notificationsApi.IsCurrentIdentityContext(owner)) return;
            StatusMessage = AppStrings.Get("web.common.toast.notificationWebhooks.deleted", fallback: "Webhook deleted.");
        });

    public async Task DeleteWebPushSubscriptionAsync(string id)
        => await RunAsync(async () =>
        {
            await notificationsApi.DeleteWebPushSubscriptionAsync(id);
            var existing = WebPushSubscriptions.FirstOrDefault(item => item.Id == id);
            if (existing is not null) WebPushSubscriptions.Remove(existing);
            RefreshCollectionState();
            StatusMessage = "Browser subscription removed.";
        });

    private Task ReloadWebhooksAsync(ApiIdentityContext owner)
        => RefreshAfterWriteAsync(owner, () => notificationsApi.GetWebhooksAsync(), values =>
        {
            Webhooks.Clear();
            foreach (var value in values) Webhooks.Add(value);
            RefreshCollectionState();
        });

    // Catch-up retires the read, not the owner's write. Retry only the read, at most once.
    private async Task RefreshAfterWriteAsync<T>(ApiIdentityContext owner, Func<Task<T>> read, Action<T> publish)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var context = notificationsApi.RequestContext;
            if (!notificationsApi.IsCurrentIdentityContext(owner)) return;
            T value;
            try { value = await read(); }
            catch (OperationCanceledException) when (!notificationsApi.IsCurrentContext(context)) { continue; }
            if (!notificationsApi.IsCurrentContext(context)) continue;
            publish(value);
            return;
        }
        throw new OperationCanceledException("Notification context changed.");
    }

    private void RefreshCollectionState()
    {
        HasWebPushSubscriptions = WebPushSubscriptions.Count > 0;
        HasWebhookEntries = Webhooks.Count > 0;
        OnPropertyChanged(nameof(CanAddWebhook));
        OnPropertyChanged(nameof(IsWebhookLimitReached));
    }

    /// <param name="action">The work to run.</param>
    /// <param name="actionFailed">The sentence for a failure the server did not word (official #6922);
    /// null keeps the general presentation.</param>
    /// <param name="stillCurrent">Additional authority checks for account-only actions.</param>
    private async Task RunAsync(Func<Task> action, Func<string>? actionFailed = null, Func<bool>? stillCurrent = null)
    {
        if (IsBusy) return;
        var owner = notificationsApi.CaptureIdentityContext();
        IsBusy = true;
        ErrorMessage = null;
        StatusMessage = null;
        try { await action(); }
        catch (Exception ex)
        {
            if (!notificationsApi.IsCurrentIdentityContext(owner) || stillCurrent?.Invoke() == false) return;
            System.Diagnostics.Debug.WriteLine($"Notification settings request failed: {ex}");
            ErrorMessage = actionFailed?.Invoke() is { } sentence ? ApiProblemText.Failure(ex, sentence) : ex.DisplayMessage();
        }
        finally { IsBusy = false; }
    }
}
