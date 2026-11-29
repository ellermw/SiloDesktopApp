using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using SiloPlayer.Controls;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Helpers;
using U = SiloPlayer.Controls.AdminSettingsUi;

namespace SiloPlayer.Views.Admin;

public sealed partial class AdminSignInSettingsPage
{
    private async Task<bool> ConfirmPasswordOffAsync(MonitorAuthorityLease owner, AdminPasswordOffContext context)
    {
        if (!ReferenceEquals(owner, Controller.Owner) || !owner.IsCurrent || XamlRoot is not { } root) return false;
        using var closed = CancellationTokenSource.CreateLinkedTokenSource(owner.Token);
        var matched = Controller.CreatePasswordOffAccountList(owner, context, AdminPasswordOffGroup.EmailMatch);
        var unmatched = Controller.CreatePasswordOffAccountList(owner, context, AdminPasswordOffGroup.AdminLink);
        var provider = new { provider = context.Provider };
        var accounts = new StackPanel { Spacing = 16, Margin = new(0, 0, 12, 0) };
        AutomationProperties.SetLiveSetting(accounts, AutomationLiveSetting.Polite);
        var scroll = new ScrollViewer
        {
            Content = accounts, MaxHeight = root.Size.Height * .55,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, ZoomMode = ZoomMode.Disabled,
        };
        AutomationProperties.SetAutomationId(scroll, "SignInPasswordOffAccounts");
        var loading = AdminAccessPageUi.Stack(U.Skeleton(16, 300), U.Skeleton(16, 200));
        AutomationProperties.SetName(loading, T("passwordsOff.loading"));
        AutomationProperties.SetAutomationId(loading, "SignInPasswordOffLoading");
        AutomationProperties.SetAccessibilityView(loading, AccessibilityView.Content);
        accounts.Children.Add(loading);

        var openUsers = false;
        const string users = "Users";
        var content = AdminAccessPageUi.Stack(U.Text(T("passwordsOff.description", provider), 14, true), scroll);
        content.Width = Math.Min(454, Math.Max(160, root.Size.Width - 88));
        var dialog = CreateConfirmation(T("passwordsOff.title"), content, T("passwordsOff.confirm"), destructive: true, enabled: false);
        dialog.Resources["ContentDialogMaxWidth"] = 512d;
        dialog.Resources["ContentDialogMinWidth"] = 0d;
        AutomationProperties.SetAutomationId(dialog, "SignInPasswordOffDialog");

        void RequestUsers() { openUsers = true; dialog.Hide(); }
        content.Children.Add(Linked(T("passwordsOff.sessions"), users, RequestUsers, "SignInPasswordOffSessions", 14));

        dialog.Opened += async (_, _) =>
        {
            ArrangePasswordOffActions(dialog);
            try { await Task.WhenAll(matched.LoadNextAsync(closed.Token), unmatched.LoadNextAsync(closed.Token)); }
            catch (OperationCanceledException) when (closed.IsCancellationRequested) { return; }
            if (closed.IsCancellationRequested) return;

            accounts.Children.Clear();
            if (matched.Failed || unmatched.Failed)
                accounts.Children.Add(PasswordOffAlert(T("passwordsOff.loadFailed"), "SignInPasswordOffFailed"));
            else if (matched.Total == 0 && unmatched.Total == 0 && matched.Items.Count == 0 && unmatched.Items.Count == 0)
                accounts.Children.Add(U.Text(T("passwordsOff.nobodyAffected")));
            else
            {
                if (matched.Total > 0 || matched.Items.Count > 0)
                    accounts.Children.Add(PasswordOffGroup(matched, context, closed.Token));
                if (unmatched.Total > 0 || unmatched.Items.Count > 0)
                    accounts.Children.Add(PasswordOffGroup(unmatched, context, closed.Token));
                var usersLink = T("passwordsOff.usersLink");
                accounts.Children.Add(Linked(usersLink, usersLink, RequestUsers, "SignInPasswordOffUsers", 12));
            }
            dialog.IsPrimaryButtonEnabled = true;
            ArrangePasswordOffActions(dialog);
            (FrameworkElementAutomationPeer.FromElement(accounts) ?? FrameworkElementAutomationPeer.CreatePeerForElement(accounts))
                ?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        };

        ContentDialogResult result;
        try { result = await _ui.ShowAsync(dialog); }
        finally { closed.Cancel(); }
        if (!ReferenceEquals(owner, Controller.Owner) || !owner.IsCurrent) return false;
        if (_settings.TryGetValue(AdminSignInController.Local, out var toggle)) toggle.Focus(FocusState.Programmatic);
        if (openUsers) AdminShellPage.TryOpenHref("/admin/users");
        return result == ContentDialogResult.Primary && Controller.ConfirmPasswordOff(owner, context);
    }

    private static void ArrangePasswordOffActions(ContentDialog dialog)
    {
        // Let WinUI finish applying its command visibility state before moving the buttons.
        dialog.DispatcherQueue.TryEnqueue(() =>
        {
            var commands = EditorDialogPresentation.Descendants<Grid>(dialog).FirstOrDefault(grid => grid.Name == "CommandSpace");
            if (commands?.ColumnDefinitions.Count != 5) return;
            var cancel = commands.Children.OfType<Button>().FirstOrDefault(button => button.Name == "CloseButton");
            var confirm = commands.Children.OfType<Button>().FirstOrDefault(button => button.Name == "PrimaryButton");
            if (cancel == null || confirm == null) return;
            commands.ColumnDefinitions[2].Width = GridLength.Auto;
            commands.ColumnDefinitions[4].Width = GridLength.Auto;
            Grid.SetColumn(cancel, 2);
            Grid.SetColumn(confirm, 4);
            cancel.TabIndex = 0;
            confirm.TabIndex = 1;
        });
    }

    private static FrameworkElement PasswordOffGroup(AdminPasswordOffAccountList group, AdminPasswordOffContext context, CancellationToken ct)
    {
        var matched = group.Group == AdminPasswordOffGroup.EmailMatch;
        var suffix = matched ? "EmailMatch" : "AdminLink";
        var provider = new { provider = context.Provider };
        var heading = U.Text("");
        heading.FontWeight = FontWeights.Medium;
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level3);
        var rows = new StackPanel { Spacing = 4 };
        var error = PasswordOffAlert(T("passwordsOff.moreFailed"), "SignInPasswordOffMoreFailed" + suffix);
        var more = U.Action("", "SignInPasswordOffMore" + suffix);
        more.HorizontalAlignment = HorizontalAlignment.Left;
        more.BorderThickness = new(0);
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(heading);
        panel.Children.Add(U.Text(T(matched ? "passwordsOff.matchExplain" : "passwordsOff.linkExplain", provider), 14, true));
        if (!matched && context.AutoProvision) panel.Children.Add(U.Text(T("passwordsOff.linkAutoCreate", provider), 14, true));
        panel.Children.Add(rows);
        panel.Children.Add(error);
        panel.Children.Add(more);

        void Update()
        {
            var total = group.Total.GetValueOrDefault();
            heading.Text = T(matched ? "passwordsOff.matchHeading" : "passwordsOff.linkHeading", AdminText.Count(total));
            for (var i = rows.Children.Count; i < group.Items.Count; i++)
                rows.Children.Add(PasswordOffAccountRow(group.Items[i], showReason: !matched));
            error.Visibility = group.Failed ? Visibility.Visible : Visibility.Collapsed;
            more.Visibility = group.HasMore ? Visibility.Visible : Visibility.Collapsed;
            more.IsEnabled = !group.Loading;
            var remaining = total - group.Items.Count;
            var label = remaining > 0 ? T("passwordsOff.more", AdminText.Count(remaining))
                : AdminPreparedFilesText.T("web.admin.downloads.deviceCopies.showMore");
            more.Content = label;
            AutomationProperties.SetName(more, label);
        }

        more.Click += async (_, _) =>
        {
            var task = group.LoadNextAsync(ct);
            more.IsEnabled = false;
            try { await task; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            if (!ct.IsCancellationRequested) Update();
        };
        Update();
        return panel;
    }

    private static TextBlock PasswordOffAccountRow(AdminPasswordOffAccount account, bool showReason)
    {
        var row = U.Text("");
        Add(Plain(account.Username, 255), weight: true);
        Add(Plain(account.Email, 320));
        if (showReason)
        {
            var key = account.Reason switch
            {
                "administrator" => "administrator",
                "no_email" => "noEmail",
                "email_match_off" => "emailMatchOff",
                _ => null,
            };
            if (key != null) Add(T("passwordsOff.reason." + key), reason: true);
        }
        return row;

        void Add(string text, bool weight = false, bool reason = false)
        {
            if (text.Length == 0) return;
            if (row.Inlines.Count > 0) row.Inlines.Add(new Run { Text = "  " });
            row.Inlines.Add(new Run
            {
                Text = text, FontSize = reason ? 12 : 14, FontWeight = weight ? FontWeights.Medium : FontWeights.Normal,
                Foreground = U.Brush(weight ? "PrimaryTextBrush" : "SecondaryTextBrush"),
            });
        }
    }

    private static TextBlock PasswordOffAlert(string text, string id)
    {
        var alert = U.Text(text);
        alert.Foreground = AdminMonitorUi.Solid(AdminMonitorUi.Destructive);
        AutomationProperties.SetAutomationId(alert, id);
        AutomationProperties.SetLiveSetting(alert, AutomationLiveSetting.Assertive);
        return alert;
    }
}
