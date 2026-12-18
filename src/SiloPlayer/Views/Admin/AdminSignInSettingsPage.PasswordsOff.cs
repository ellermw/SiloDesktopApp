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
        var blocking = Controller.CreatePasswordOffAccountList(owner, context, AdminPasswordOffGroup.Blocking);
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
        string? providerAccount = null;
        const string users = "Users";
        var content = new Grid { RowSpacing = 12 };
        AddConfirmationRow(content, U.Text(T("passwordsOff.description", provider), 14, true), GridLength.Auto);
        AddConfirmationRow(content, scroll, new GridLength(1, GridUnitType.Star));
        var dialog = new ContentDialog { Title = T("passwordsOff.title") };

        void RequestUsers() { openUsers = true; dialog.Hide(); }
        AddConfirmationRow(content, Linked(T("passwordsOff.sessions"), users, RequestUsers, "SignInPasswordOffSessions", 14), GridLength.Auto);
        var confirmation = new PasswordOffConfirmation(dialog, content, root, T("passwordsOff.confirm"), enabled: false);

        dialog.Opened += async (_, _) =>
        {
            var blockingNeeded = false;
            try
            {
                await Task.WhenAll(matched.LoadNextAsync(closed.Token), unmatched.LoadNextAsync(closed.Token));
                blockingNeeded = Math.Max(matched.BlockingCount, unmatched.BlockingCount) > 0;
                if (blockingNeeded) await blocking.LoadNextAsync(closed.Token);
            }
            catch (OperationCanceledException) when (closed.IsCancellationRequested) { return; }
            if (closed.IsCancellationRequested) return;

            accounts.Children.Clear();
            var failed = matched.Failed || unmatched.Failed || blocking.Failed;
            if (failed)
                accounts.Children.Add(PasswordOffAlert(T("passwordsOff.loadFailed"), "SignInPasswordOffFailed"));
            else if (matched.Total == 0 && unmatched.Total == 0 && blocking.Total.GetValueOrDefault() == 0 &&
                matched.Items.Count == 0 && unmatched.Items.Count == 0)
                accounts.Children.Add(U.Text(T("passwordsOff.nobodyAffected")));
            else
            {
                if (blocking.Total > 0)
                    accounts.Children.Add(PasswordOffGroup(blocking, context, closed.Token, id => { providerAccount = id; dialog.Hide(); }));
                if (matched.Total > 0 || matched.Items.Count > 0)
                    accounts.Children.Add(PasswordOffGroup(matched, context, closed.Token));
                if (unmatched.Total > 0 || unmatched.Items.Count > 0)
                    accounts.Children.Add(PasswordOffGroup(unmatched, context, closed.Token));
                var usersLink = T("passwordsOff.usersLink");
                accounts.Children.Add(Linked(usersLink, usersLink, RequestUsers, "SignInPasswordOffUsers", 12));
            }
            confirmation.Confirm.IsEnabled = failed || !blockingNeeded || blocking.Total == 0;
            (FrameworkElementAutomationPeer.FromElement(accounts) ?? FrameworkElementAutomationPeer.CreatePeerForElement(accounts))
                ?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        };

        try { await _ui.ShowAsync(dialog); }
        finally { closed.Cancel(); }
        if (!ReferenceEquals(owner, Controller.Owner) || !owner.IsCurrent) return false;
        if (_settings.TryGetValue(AdminSignInController.Local, out var toggle)) toggle.Focus(FocusState.Programmatic);
        if (providerAccount != null) AdminShellPage.TryOpenHref("/admin/users/" + SiloPlayer.Core.Api.AdminUsersApi.Segment(providerAccount) + "?tab=sign-in");
        else if (openUsers) AdminShellPage.TryOpenHref("/admin/users");
        return confirmation.Accepted && Controller.ConfirmPasswordOff(owner, context);
    }

    private static void AddConfirmationRow(Grid content, FrameworkElement element, GridLength height)
    {
        Grid.SetRow(element, content.RowDefinitions.Count);
        content.RowDefinitions.Add(new RowDefinition { Height = height });
        content.Children.Add(element);
    }

    // Like the settings discard confirmation, place the standard actions in the body so the native command template cannot reorder them.
    private sealed class PasswordOffConfirmation
    {
        public Button Confirm { get; }
        public bool Accepted { get; private set; }

        public PasswordOffConfirmation(ContentDialog dialog, Grid content, XamlRoot root, string action, bool enabled)
        {
            void SizeContent()
            {
                var height = Math.Max(0, root.Size.Height - 64);
                dialog.Resources["ContentDialogMaxHeight"] = height;
                content.Width = Math.Min(454, Math.Max(160, root.Size.Width - 88));
                // Reserve the dialog's padding and title above the bounded grid. Only its list row can shrink.
                content.MaxHeight = Math.Max(0, height - 112);
            }
            SizeContent();
            dialog.Content = content;
            dialog.Resources["ContentDialogMaxWidth"] = 512d;
            dialog.Resources["ContentDialogMinWidth"] = 0d;
            AutomationProperties.SetAutomationId(dialog, "SignInPasswordOffDialog");
            var cancel = U.Action(AdminText.T("common.cancel"), "SignInPasswordOffCancel");
            cancel.Height = 36;
            Confirm = new Button { Content = action, IsEnabled = enabled, FontSize = 14, MinWidth = 0 };
            AutomationProperties.SetAutomationId(Confirm, "SignInPasswordOffConfirm");
            AdminSignInDestructiveFill.Apply(dialog, Confirm);

            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
            actions.Children.Add(cancel);
            actions.Children.Add(Confirm);
            AddConfirmationRow(content, actions, GridLength.Auto);
            cancel.Click += (_, _) => dialog.Hide();
            Confirm.Click += (_, _) => { if (Confirm.IsEnabled) { Accepted = true; dialog.Hide(); } };
            void Resized(XamlRoot sender, XamlRootChangedEventArgs args) => SizeContent();
            dialog.Opened += (_, _) =>
            {
                root.Changed += Resized;
                cancel.Focus(FocusState.Programmatic);
            };
            dialog.Closed += (_, _) => root.Changed -= Resized;
        }
    }

    private static FrameworkElement PasswordOffGroup(AdminPasswordOffAccountList group, AdminPasswordOffContext context, CancellationToken ct,
        Action<string>? linkProvider = null)
    {
        var matched = group.Group == AdminPasswordOffGroup.EmailMatch;
        var blocking = group.Group == AdminPasswordOffGroup.Blocking;
        var suffix = blocking ? "Blocking" : matched ? "EmailMatch" : "AdminLink";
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
        panel.Children.Add(U.Text(T(blocking ? "passwordsOff.blockedExplain" : matched ? "passwordsOff.matchExplain" : "passwordsOff.linkExplain", provider), 14, true));
        if (!matched && !blocking && context.AutoProvision) panel.Children.Add(U.Text(T("passwordsOff.linkAutoCreate", provider), 14, true));
        panel.Children.Add(rows);
        panel.Children.Add(error);
        panel.Children.Add(more);

        void Update()
        {
            var total = group.Total.GetValueOrDefault();
            heading.Text = T(blocking ? "passwordsOff.blockedHeading" : matched ? "passwordsOff.matchHeading" : "passwordsOff.linkHeading", AdminText.Count(total));
            for (var i = rows.Children.Count; i < group.Items.Count; i++)
            {
                var account = group.Items[i];
                var row = PasswordOffAccountRow(account, showReason: !matched);
                if (linkProvider == null) rows.Children.Add(row);
                else
                {
                    var providerLink = U.Action(T("passwordsOff.linkProvider"), "LinkProvider-" + account.Id);
                    providerLink.Click += (_, _) => linkProvider(account.Id);
                    rows.Children.Add(new StackPanel { Spacing = 4, Children = { row, providerLink } });
                }
            }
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
                "keys_only" => "keysOnly",
                "no_way_in" => "noWayIn",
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
