using Microsoft.UI.Xaml.Automation;
using SiloPlayer.Core.Localization;
using Text = SiloPlayer.Core.Services.Admin.AdminTvAccessText;
using U = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// "Live access for {name}" from a profile's menu (official <c>ProfileTvAccessDialog</c>): the profile's card without a panel and, below a
/// rule, the fold-out access check. It opens at its final size. Closing it with unsaved changes asks first, in the dialog itself.
/// </summary>
internal static class AdminTvAccessDialog
{
    /// <param name="owned">False once the page has given the dialog up (it is being left), so it closes without asking.</param>
    internal static ContentDialog Create(XamlRoot root, AdminTvAllowancesCard card, string userId, string profileId, string name, Func<ContentDialog, bool> owned)
    {
        var checker = (AdminTvAccessChecker?)null;
        var host = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, IsTabStop = false, Visibility = Visibility.Collapsed };
        var chevron = U.Icon("chevron-down", 16);
        chevron.RenderTransformOrigin = new(0.5, 0.5);
        var turn = new Microsoft.UI.Xaml.Media.RotateTransform();
        chevron.RenderTransform = turn;
        var caption = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        caption.Children.Add(chevron);
        caption.Children.Add(U.Text(Text.T("access.explain.title"), medium: true));
        var check = U.Named(new Microsoft.UI.Xaml.Controls.Primitives.ToggleButton
        {
            Content = caption, Height = 36, MinHeight = 36, Padding = new(12, 0, 12, 0), CornerRadius = new(U.RadiusMd),
            Background = U.Clear, BorderThickness = new(0),
        }, "LiveAccess_Check", Text.T("access.explain.title"));
        // Open is said by the chevron and the content below, not by a filled button.
        foreach (var key in new[] { "ToggleButtonBackgroundChecked", "ToggleButtonBackgroundCheckedPointerOver", "ToggleButtonBackgroundCheckedPressed",
            "ToggleButtonBackgroundDisabled", "ToggleButtonBackgroundCheckedDisabled" })
            check.Resources[key] = U.Clear;
        foreach (var key in new[] { "ToggleButtonForegroundChecked", "ToggleButtonForegroundCheckedPointerOver", "ToggleButtonForegroundCheckedPressed" })
            check.Resources[key] = U.Ink;

        void Fold()
        {
            var open = check.IsChecked == true && !card.Model.Dirty;
            turn.Angle = open ? 180 : 0;
            turn.CenterX = turn.CenterY = 0;
            U.Show(host, open);
            if (open && checker == null)
            {
                // The server can only check saved permissions, so the check is made anew each time it is opened.
                checker = new AdminTvAccessChecker(card.Model, userId, profileId);
                host.Content = checker.Root;
                _ = checker.CheckAsync();
            }
            else if (!open && checker != null)
            {
                checker.Dispose();
                checker = null;
                host.Content = null;
            }
        }
        check.Checked += (_, _) => Fold();
        check.Unchecked += (_, _) => Fold();

        var rule = new Border { Child = new StackPanel { Spacing = 8, Children = { check, host } }, BorderBrush = U.Line, BorderThickness = new(0, 1, 0, 0), Padding = new(0, 12, 0, 0) };
        var body = new StackPanel { Spacing = 16 };
        body.Children.Add(card.Root);
        body.Children.Add(rule);

        // One size from the start: the permissions and the check arrive into room that is already there.
        var scroller = SiloPlayer.Helpers.ScrollbarGutter.Reserve(new ScrollViewer
        {
            Content = body, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        });
        void Fit()
        {
            // Inside the 672 dialog's padding and border.
            scroller.Width = Math.Max(240, Math.Min(620, root.Size.Width - 96));
            scroller.Height = Math.Max(160, Math.Min(520, root.Size.Height - 260));
        }
        void Resized(XamlRoot sender, XamlRootChangedEventArgs args) => Fit();
        Fit();
        root.Changed += Resized;

        var ask = new StackPanel { Spacing = 8 };
        var title = U.Text("", 16, medium: true);
        var warning = U.Text("", 14, true);
        ask.Children.Add(title);
        ask.Children.Add(warning);
        var answers = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        var stay = U.Action(AppStrings.Get("common.cancel", fallback: "Cancel"), "LiveAccess_KeepEditing", height: 36);
        var leave = U.Action(AppStrings.Get("web.shell.unsavedChanges.discard", fallback: "Discard"), "LiveAccess_DiscardAndClose", style: "DestructiveButtonStyle", height: 36);
        answers.Children.Add(stay);
        answers.Children.Add(leave);
        ask.Children.Add(answers);
        // Over the foot of the content: the dialog already has its size, and nothing more fits under it.
        var confirm = new Border
        {
            Child = ask, BorderBrush = U.Line, BorderThickness = new(1), CornerRadius = new(U.RadiusLg), Padding = new(12), VerticalAlignment = VerticalAlignment.Bottom,
            Background = LogsNativeUi.Brush("SurfaceBrush"), Visibility = Visibility.Collapsed,
        };
        AutomationProperties.SetAutomationId(confirm, "LiveAccess_Confirm");

        var content = new Grid();
        content.Children.Add(scroller);
        content.Children.Add(confirm);

        var dialog = new ContentDialog
        {
            XamlRoot = root, Title = Text.T("access.profileTitle", ("label", Text.Label), ("name", name)), Content = content,
            CloseButtonText = AppStrings.Get("common.close", fallback: "Close"), DefaultButton = ContentDialogButton.None,
        };
        dialog.Resources["ContentDialogMaxWidth"] = 672d;
        AutomationProperties.SetAutomationId(dialog, "LiveAccessDialog");

        var discarding = false;
        var unverified = false;
        dialog.Closing += (_, args) =>
        {
            if (discarding || !owned(dialog)) return;
            if (card.Model.Saving) args.Cancel = true;
            else if (card.Model.Dirty)
            {
                args.Cancel = true;
                unverified = card.Model.OutcomeUnknown;
                title.Text = unverified ? Text.T("access.card.leaveTitle") : AppStrings.Get("web.shell.unsavedChanges.title", fallback: "Discard unsaved changes?");
                warning.Text = unverified ? Text.T("access.card.leaveWarning") : AppStrings.Get("web.shell.unsavedChanges.description", fallback: "This page has edits that were never saved. Leaving now throws them away.");
                U.Relabel(leave, unverified ? Text.T("access.card.leave") : Text.T("access.card.discard"));
                confirm.Visibility = Visibility.Visible;
                stay.DispatcherQueue.TryEnqueue(() => stay.Focus(FocusState.Programmatic));
            }
        };
        stay.Click += (_, _) => confirm.Visibility = Visibility.Collapsed;
        leave.Click += (_, _) =>
        {
            if (card.Model.Saving || unverified != card.Model.OutcomeUnknown) return;
            discarding = true;
            dialog.Hide();
        };

        void Changed()
        {
            check.IsEnabled = !card.Model.Dirty;
            caption.Opacity = check.IsEnabled ? 1 : 0.5;
            if (!card.Model.Dirty || card.Model.Saving || unverified != card.Model.OutcomeUnknown) confirm.Visibility = Visibility.Collapsed;
            Fold();
        }
        card.Changed += Changed;
        dialog.Closed += (_, _) =>
        {
            root.Changed -= Resized;
            card.Changed -= Changed;
            checker?.Dispose();
            checker = null;
        };
        Changed();
        card.Show();
        return dialog;
    }
}
