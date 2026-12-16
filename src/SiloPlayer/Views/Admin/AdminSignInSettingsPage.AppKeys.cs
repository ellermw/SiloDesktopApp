using Microsoft.UI.Xaml.Automation;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Helpers;
using U = SiloPlayer.Controls.AdminSettingsUi;

namespace SiloPlayer.Views.Admin;

public sealed partial class AdminSignInSettingsPage
{
    private void AddAppKeySignInGroup()
    {
        const string key = AdminSignInController.AppKeys;
        if (!Controller.SupportedKeys.Contains(key)) return;
        var group = new AdminSettingsGroup(T("appKeys.group"));
        var toggle = new ToggleSwitch { OnContent = "", OffContent = "" };
        AutomationProperties.SetAutomationId(toggle, "SignInAppKeys");
        var row = new AdminSettingsRow(T("appKeys.label"), T("appKeys.description"), toggle);
        var recovery = new StackPanel { Spacing = 8 };
        var readRecovery = U.Action("Review accounts that still need a sign-in link", "ReviewAppSignInRisk");
        recovery.Children.Add(readRecovery);
        group.Add(row);
        group.Add(recovery);
        _ui.Fields.Children.Add(group);
        bool changing = false;

        _syncs.Add(editable =>
        {
            var on = Controller.SavedValue(key) != "false";
            toggle.IsOn = on;
            toggle.IsEnabled = editable && !changing && !Controller.Managed.Contains(key);
            recovery.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
            row.SetEnvironmentNote(Controller.EnvironmentNote(key));
        });
        toggle.Toggled += async (_, _) =>
        {
            if (_sync || changing || Controller.Owner is not { IsCurrent: true } owner) return;
            var enable = toggle.IsOn;
            changing = true;
            toggle.IsOn = Controller.SavedValue(key) != "false";
            toggle.IsEnabled = false;
            try
            {
                if (enable)
                {
                    if (await ConfirmAsync(T("appKeys.onDialog.title"), T("appKeys.onDialog.description"), T("appKeys.onDialog.confirm")))
                        await Controller.SetAppKeySignInAsync(owner, true, null);
                }
                else await ShowAppSignInRiskAsync(owner, turningOff: true);
            }
            finally { changing = false; Render(); }
        };
        readRecovery.Click += async (_, _) =>
        {
            if (Controller.Owner is not { IsCurrent: true } owner) return;
            readRecovery.IsEnabled = false;
            try { await ShowAppSignInRiskAsync(owner, turningOff: false); }
            finally { readRecovery.IsEnabled = true; }
        };
    }

    private async Task ShowAppSignInRiskAsync(MonitorAuthorityLease owner, bool turningOff)
    {
        if (XamlRoot is not { } root || !owner.IsCurrent) return;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(owner.Token);
        var riskRows = new StackPanel { Spacing = 8 };
        var content = new StackPanel { Spacing = 12, Children =
        {
            U.Text(turningOff ? "Turning off Silo app sign-in ends sessions opened by app keys. Each affected account needs a live sign-in link before you can continue." : "Review accounts that still need a sign-in link.", 14, true),
            new ScrollViewer { Content = riskRows, MaxHeight = Math.Max(100, root.Size.Height * .45), HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled }
        } };
        var dialog = new ContentDialog
        {
            Title = turningOff ? "Turn off Silo app sign-in?" : "Accounts that need a sign-in link",
            Content = content, PrimaryButtonText = turningOff ? "Turn off" : "", CloseButtonText = AdminText.T("common.close"),
            DefaultButton = ContentDialogButton.Close, IsPrimaryButtonEnabled = false
        };
        AutomationProperties.SetAutomationId(dialog, "AppSignInRiskDialog");
        if (turningOff) AdminSignInDestructiveFill.Apply(dialog);
        IReadOnlyList<AppSignInRisk>? reviewed = null;
        string? openAccount = null;
        async Task ReadAsync()
        {
            riskRows.Children.Clear();
            riskRows.Children.Add(U.Text("Loading accounts…"));
            dialog.IsPrimaryButtonEnabled = false;
            try
            {
                var read = await Controller.ReadAppSignInRiskAsync(owner, lifetime.Token);
                if (lifetime.IsCancellationRequested) return;
                reviewed = read;
                riskRows.Children.Clear();
                if (read.Count == 0) riskRows.Children.Add(U.Text("No accounts need a sign-in link."));
                foreach (var account in read)
                {
                    var label = U.Action(Plain(account.Username, 255), "AppSignInRiskAccount-" + account.Id);
                    label.Click += (_, _) => { openAccount = account.Id; dialog.Hide(); };
                    riskRows.Children.Add(label);
                    var expires = account.SignInLinkExpiresAt;
                    riskRows.Children.Add(U.Text(expires > DateTimeOffset.UtcNow
                        ? $"Link expires {DateTimeDisplay.FormatDate(expires!.Value.LocalDateTime, medium: true)} {DateTimeDisplay.FormatTime(expires.Value.LocalDateTime)}"
                        : "Needs a sign-in link", 12, true));
                }
                dialog.IsPrimaryButtonEnabled = turningOff && AppSignInRisk.CanTurnOff(read, DateTimeOffset.UtcNow);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (Exception)
            {
                if (lifetime.IsCancellationRequested) return;
                riskRows.Children.Clear();
                riskRows.Children.Add(U.Text("Couldn't load the accounts that need sign-in links."));
                var retry = U.Action(AdminText.T("common.retry"), "RetryAppSignInRisk");
                retry.Click += async (_, _) => await ReadAsync();
                riskRows.Children.Add(retry);
            }
        }
        dialog.Opened += async (_, _) => await ReadAsync();
        ContentDialogResult result;
        try { result = await _ui.ShowAsync(dialog); }
        finally { lifetime.Cancel(); }
        if (!owner.IsCurrent) return;
        if (openAccount != null) AdminShellPage.TryOpenHref("/admin/users/" + AdminUsersApi.Segment(openAccount) + "?tab=sign-in");
        else if (result == ContentDialogResult.Primary && turningOff)
            await Controller.SetAppKeySignInAsync(owner, false, reviewed);
    }
}
