using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Automation;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Services;
using SiloPlayer.Views.Dialogs;

namespace SiloPlayer.Views;

public sealed partial class SettingsPage
{
    private CancellationTokenSource? _siloSyncVisit;
    private AppKeyCapability? _siloSyncCapability;
    private AppKeySessionAccess? _siloSyncAccess;
    private Action? _stopWatchingSiloSyncContext;
    private bool _scrollToAppDevices;

    private void DeactivateSiloSync()
    {
        _stopWatchingSiloSyncContext?.Invoke();
        _stopWatchingSiloSyncContext = null;
        _siloSyncVisit?.Cancel();
        _siloSyncVisit?.Dispose();
        _siloSyncVisit = null;
        _siloSyncCapability = null;
        _siloSyncAccess = null;
        AccountAppCodeHost.Children.Clear();
        SessionAppCodeHost.Children.Clear();
        SessionAppDevicesHost.Children.Clear();
        AccountAppCodeHost.Visibility = SessionAppCodeHost.Visibility = SessionAppDevicesHost.Visibility = Visibility.Collapsed;
        AccountPasswordAppKeysNote.Visibility = Visibility.Collapsed;
    }

    private async Task LoadSiloSyncAsync(bool sessions, AppCodeRefusal? previousRefusal = null)
    {
        DeactivateSiloSync();
        var auth = App.Services.GetRequiredService<AuthService>();
        if (!_canManageProfiles || auth.CurrentUser?.Impersonation?.Active == true) return;
        var client = App.Services.GetRequiredService<SiloApiClient>();
        var owner = client.CaptureContext();
        var api = new SiloSyncApi(client);
        _siloSyncVisit = new CancellationTokenSource();
        var ct = _siloSyncVisit.Token;
        void ContextChanged()
        {
            if (ct.IsCancellationRequested || client.IsCurrentContext(owner)) return;
            DispatcherQueue.TryEnqueue(() => { if (!ct.IsCancellationRequested) DeactivateSiloSync(); });
        }
        client.ContextInvalidated += ContextChanged;
        auth.ProfileChanged += ContextChanged;
        auth.UserChanged += ContextChanged;
        _stopWatchingSiloSyncContext = () =>
        {
            client.ContextInvalidated -= ContextChanged;
            auth.ProfileChanged -= ContextChanged;
            auth.UserChanged -= ContextChanged;
        };
        var deviceHost = sessions ? SessionAppDevicesHost : AccountAppCodeHost;
        if (previousRefusal != null)
        {
            var noticeHost = sessions ? SessionAppCodeHost : AccountAppCodeHost;
            noticeHost.Children.Add(ErrorText(previousRefusal.Message()));
            noticeHost.Visibility = Visibility.Visible;
        }
        bool Current() => !ct.IsCancellationRequested && client.IsCurrentContext(owner) &&
            (sessions ? SessionsPanel : AccountPasswordPanel).Visibility == Visibility.Visible;
        try
        {
            var capability = await api.GetCapabilityAsync(owner.BaseUrl, ct);
            if (!Current() || !capability.SupportsManagement) return;
            _siloSyncCapability = capability;
            if (!sessions)
            {
                AccountPasswordAppKeysNote.Visibility = capability.CanSignBackIn ? Visibility.Visible : Visibility.Collapsed;
                if (!capability.CanIssueAppCodes) return;
            }
            var access = await api.GetSessionAccessAsync(owner, ct);
            if (!Current()) return;
            _siloSyncAccess = access;
            if (capability.CanIssueAppCodes)
            {
                var host = sessions ? SessionAppCodeHost : AccountAppCodeHost;
                var group = CreateSettingsGroup(L("web.settings.openInSilo.title", "Open in Silo"),
                    L("web.settings.openInSilo.description", "Create a one-time code to set up the Silo app on another device."));
                var body = (StackPanel)group.Child;
                body.Children.Add(SecondaryText($"{auth.CurrentUser?.Username} · {SiloPlayer.Helpers.ServerOriginDisplay.Format(owner.BaseUrl)}"));
                if (!access.Manage) body.Children.Add(SecondaryText(AppKeyAccessNotice(access)));
                else if (auth.SelectedProfile?.IsPrimary == false)
                    body.Children.Add(SecondaryText(L("web.settings.openInSilo.mainProfileOnly", "Use the main profile to create an app code.")));
                else
                {
                    var issue = SyncButton(L("web.settings.openInSilo.action", "Create app code"), "IssueSiloAppCode");
                    var error = ErrorText("");
                    issue.Click += async (_, _) =>
                    {
                        if (!Current()) return;
                        issue.IsEnabled = false;
                        error.Text = "";
                        try
                        {
                            var code = await WithSiloSyncPinAsync(owner, Current, ct, proof => api.IssueSessionCodeAsync(owner, ct, proof));
                            if (Current() && code != null) await AppSetupCodeDialog.ShowAsync(XamlRoot, code, ct);
                        }
                        catch (OperationCanceledException) when (!Current()) { }
                        catch (ApiException ex)
                        {
                            if (!Current()) return;
                            var refusal = AppCodeRefusal.For(ex);
                            if ((ex.ProblemType ?? ex.ErrorCode) is "capability_disabled" or "permission_denied")
                                await LoadSiloSyncAsync(sessions, refusal);
                            else error.Text = refusal.Message();
                        }
                        catch (Exception) { if (Current()) error.Text = L("web.auth.appCode.failed", "Couldn't create an app code. Try again."); }
                        finally { if (Current()) issue.IsEnabled = true; }
                    };
                    body.Children.Add(issue);
                    body.Children.Add(error);
                }
                if (!sessions)
                {
                    var devices = SyncButton(L("web.settings.appKeys.title", "Silo app devices"), "OpenSiloAppDevices");
                    devices.Click += (_, _) => OpenSiloAppDevices();
                    body.Children.Add(devices);
                }
                host.Children.Add(group);
                host.Visibility = Visibility.Visible;
            }
            if (!sessions) return;

            var devicesGroup = CreateSettingsGroup(L("web.settings.appKeys.title", "Silo app devices"),
                L("web.settings.appKeys.description", "Manage the devices and connected apps that can sign in to your account."));
            var list = (StackPanel)devicesGroup.Child;
            if (!capability.CanSignBackIn && capability.State == "disabled")
                list.Children.Add(SecondaryText(L("web.settings.appKeys.off", "Silo app sign-in is off. You can still remove devices.")));
            else if (capability.State == "not_configured")
                list.Children.Add(SecondaryText(L("web.settings.appKeys.unavailable", "Silo app sign-in is unavailable. You can still remove devices.")));
            deviceHost.Children.Add(devicesGroup);
            deviceHost.Visibility = Visibility.Visible;
            if (_scrollToAppDevices) { _scrollToAppDevices = false; devicesGroup.StartBringIntoView(); }
            RebuildSessionCards();
            if (!access.List)
            {
                list.Children.Add(SecondaryText(AppKeyAccessNotice(access)));
                return;
            }

            var keysEmpty = false;
            var approvalsEmpty = false;
            await Task.WhenAll(
                LoadSectionAsync(() => api.GetKeysAsync(owner, ct), ShowKeys,
                    "Couldn't load Silo app devices.", "RetrySiloAppKeys"),
                LoadSectionAsync(() => ReadOwnPreapprovalsAsync(api, owner, ct), ShowApprovals,
                    "Couldn't load advance sign-in approvals.", "RetrySiloPreapprovals"));

            async Task LoadSectionAsync<T>(Func<Task<T>> read, Action<T> show, string message, string retryId)
            {
                try
                {
                    var result = await read();
                    if (!Current()) return;
                    show(result);
                    if (keysEmpty && approvalsEmpty)
                        list.Children.Add(SecondaryText(L("web.settings.appKeys.empty", "No Silo app devices or connected apps.")));
                }
                catch (Exception)
                {
                    if (!Current()) return;
                    var error = ErrorText(message);
                    var retry = SyncButton(L("common.retry", "Retry"), retryId);
                    retry.Click += async (_, _) =>
                    {
                        if (!Current()) return;
                        list.Children.Remove(error);
                        list.Children.Remove(retry);
                        await LoadSectionAsync(read, show, message, retryId);
                    };
                    list.Children.Add(error);
                    list.Children.Add(retry);
                }
            }

            void ShowKeys(AppKeyList keys)
            {
                if (keys.Devices.Any(device => device == null)) throw new InvalidDataException();
                keysEmpty = keys.Devices.Count == 0;
                if (keys.PersonKey is { } key)
                    list.Children.Add(SecondaryText(SyncKeyDetails(L("web.settings.appKeys.personKey.title", "Account key"), key)));
                foreach (var device in keys.Devices)
                {
                    var card = SettingsSurface();
                    var row = (StackPanel)card.Child;
                    row.Children.Add(SecondaryText(SyncDeviceDetails(device)));
                    AutomationProperties.SetAutomationId(card, "SiloAppDevice-" + device.Id);
                    if (device.Status == "pending")
                    {
                        if (capability.CanSignBackIn && access.Manage && (access.Approve || auth.SelectedProfile?.IsPrimary == true))
                            AddAction(row, "Approve", "ApproveSiloDevice", "Allow this device to sign in to your account?", async () =>
                            {
                                await WithSiloSyncPinAsync(owner, Current, ct, async proof =>
                                {
                                    await api.ApprovePendingAsync(owner, device.Id, ct, proof);
                                    return new object();
                                });
                            });
                        AddAction(row, "Deny", "DenySiloDevice", "Refuse this device's sign-in request?",
                            () => api.DenyPendingAsync(owner, device.Id, ct: ct));
                    }
                    else if (device.Status == "active")
                        AddAction(row, "Remove", "RemoveSiloDevice", "Remove this key and end its signed-in sessions?",
                            () => api.RevokeDeviceAsync(owner, device.Id, ct: ct));
                    list.Children.Add(card);
                }
            }

            void ShowApprovals(DevicePreapprovals? approvals)
            {
                if (approvals == null) return;
                if (approvals.Items.Any(item => item == null)) throw new InvalidDataException();
                approvalsEmpty = approvals.Items.Count == 0;
                foreach (var item in approvals.Items)
                {
                    var card = SettingsSurface();
                    var row = (StackPanel)card.Child;
                    row.Children.Add(SecondaryText($"{item.DeviceName} · Approved in advance · Expires {SessionDate(item.ExpiresAt)}"));
                    AddAction(row, "Withdraw", "WithdrawSiloPreapproval", "Withdraw this advance sign-in approval?",
                        () => api.WithdrawPreapprovalAsync(owner, item.Id, ct: ct));
                    list.Children.Add(card);
                }
            }
        }
        catch (OperationCanceledException) when (!Current()) { }
        catch (Exception)
        {
            if (!Current()) return;
            var retry = SyncButton(L("common.retry", "Retry"), "RetrySiloAppDevices");
            retry.Click += async (_, _) => { if (Current()) await LoadSiloSyncAsync(sessions); };
            deviceHost.Children.Add(ErrorText(L("web.settings.appKeys.loadFailed", "Couldn't load Silo app settings.")));
            deviceHost.Children.Add(retry);
            deviceHost.Visibility = Visibility.Visible;
        }

        void AddAction(StackPanel row, string label, string id, string question, Func<Task> action)
        {
            var button = SyncButton(label, id);
            var error = ErrorText("");
            row.Children.Add(button);
            row.Children.Add(error);
            button.Click += async (_, _) =>
            {
                if (!Current()) return;
                button.IsEnabled = false;
                error.Text = "";
                try
                {
                    var confirm = new ContentDialog { XamlRoot = XamlRoot, Title = label, Content = SecondaryText(question),
                        PrimaryButtonText = label, CloseButtonText = L("common.cancel", "Cancel"), DefaultButton = ContentDialogButton.Close };
                    using var cancel = ct.Register(() => DispatcherQueue.TryEnqueue(() => confirm.Hide()));
                    if (await confirm.ShowAsync() != ContentDialogResult.Primary || !Current()) return;
                    await action();
                    if (!Current()) return;
                    await Task.WhenAll(LoadSiloSyncAsync(true), LoadSessionsAsync());
                }
                catch (OperationCanceledException) when (!Current()) { }
                catch (Exception) { if (Current()) error.Text = "Couldn't update the device. Refresh the list and review its status."; }
                finally { if (Current()) button.IsEnabled = true; }
            };
        }
    }

    private void OpenSiloAppDevices(string? keyId = null)
    {
        if (SessionsPanel.Visibility == Visibility.Visible && SessionAppDevicesHost.Children.Count != 0)
        {
            var target = SessionAppDevicesHost.Children.OfType<Border>().Select(border => border.Child).OfType<StackPanel>()
                .SelectMany(panel => panel.Children).OfType<Border>().FirstOrDefault(border =>
                    keyId != null && AutomationProperties.GetAutomationId(border) == "SiloAppDevice-" + keyId);
            ((FrameworkElement?)target ?? SessionAppDevicesHost).StartBringIntoView();
        }
        else { _scrollToAppDevices = true; ShowSettingsDetail(SessionsTab); }
    }

    private static async Task<DevicePreapprovals?> ReadOwnPreapprovalsAsync(SiloSyncApi api, ApiRequestContext owner, CancellationToken ct)
    {
        try { return await api.GetPreapprovalsAsync(owner, ct: ct) ?? throw new InvalidDataException(); }
        catch (ApiException ex) when (ex.StatusCode is 403 or 404 or 501) { return null; }
    }

    private static Button SyncButton(string label, string id)
    {
        var button = new Button { Content = label, HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetAutomationId(button, id);
        return button;
    }

    private static string AppKeyAccessNotice(AppKeySessionAccess access) => access.SignInAgain
        ? "Sign in again with your password or sign-in provider to manage Silo app devices."
        : "This session can't manage Silo app devices.";

    private static string SyncKeyDetails(string name, AppKeyDetails key) => string.Join(" · ", new[]
    {
        name, SessionDate(key.EnrolledAt), key.EnrolledIpAddress
    }.Where(value => !string.IsNullOrWhiteSpace(value)));

    private static string SyncDeviceDetails(AppDeviceKey device) => string.Join(" · ", new[]
    {
        device.Kind == "app" ? L("web.settings.appKeys.row.kindApp", "App") : "Device",
        device.Name, device.Platform, device.Status == "pending" ? "Waiting for approval" : null,
        device.AllowedBy is { Length: > 0 } by ? $"Allowed by {by}" : null,
        SyncKeyDetails("Added", device), device.LastUsedAt == null ? null : $"Last signed in {SessionDate(device.LastUsedAt)}"
    }.Where(value => !string.IsNullOrWhiteSpace(value)));

    private async Task<T?> WithSiloSyncPinAsync<T>(ApiRequestContext owner, Func<bool> current, CancellationToken ct,
        Func<string?, Task<T>> send) where T : class
    {
        try { return await send(null); }
        catch (ApiException ex) when (ex.ProblemType == "profile_verification_required" && owner.ProfileId is not null && current())
        {
            var pin = new PasswordBox { Header = L("web.profiles.pin.placeholder", "Enter profile PIN") };
            var error = ErrorText("");
            string? proof = null;
            var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = "Verify the main profile", PrimaryButtonText = "Verify",
                CloseButtonText = L("common.cancel", "Cancel"), Content = new StackPanel { Spacing = 8, Children = { pin, error } } };
            dialog.PrimaryButtonClick += async (_, args) =>
            {
                args.Cancel = true;
                var deferral = args.GetDeferral();
                dialog.IsPrimaryButtonEnabled = false;
                try
                {
                    if (!current() || pin.Password.Length == 0) return;
                    var result = await App.Services.GetRequiredService<AuthApi>().VerifyPinAsync(owner, owner.ProfileId, pin.Password, ct);
                    if (!current()) return;
                    if (result.Valid && !string.IsNullOrEmpty(result.ProfileToken)) { proof = result.ProfileToken; args.Cancel = false; }
                    else error.Text = L("web.profiles.pin.incorrect", "Incorrect PIN");
                }
                catch (Exception) { if (current()) error.Text = "Couldn't verify the profile PIN."; }
                finally { pin.Password = ""; dialog.IsPrimaryButtonEnabled = true; deferral.Complete(); }
            };
            using var cancel = ct.Register(() => DispatcherQueue.TryEnqueue(() => dialog.Hide()));
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || proof is null || !current()) return null;
            return await send(proof);
        }
    }
}
