using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Core.Services.Admin.Users;
using static SiloPlayer.Views.Admin.AdminUserResourceUi;

namespace SiloPlayer.Views.Admin;

public sealed partial class AdminHistoryImportPage
{
    private async Task EditMappingAsync(AdminResourceDocument source, AdminResourceDocument displayed)
    {
        var owner = Session.Owner;
        var editor = displayed;
        var id = displayed.Value.Text("id");
        var reloadPage = false;
        bool Current() => Session.IsCurrent(owner) && ReferenceEquals(_source, source) && ProfileEdits;

        ContentDialog Create()
        {
            var panel = Stack(12);
            var description = Text("", 14);
            var select = Id(Select(H("discover.profile"), [], ""), "ImportEditProfile");
            select.PlaceholderText = H("discover.selectProfile");
            select.HorizontalAlignment = HorizontalAlignment.Stretch;
            var status = Id(Text("", 13), "ImportEditMessage");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetLiveSetting(status,
                Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
            var retry = Button(T("common.retry"), "ImportEditRetry", () => { });
            panel.Children.Add(description);
            panel.Children.Add(select);
            panel.Children.Add(status);
            panel.Children.Add(retry);
            var dialog = new ContentDialog
            {
                Title = H("discover.selectProfile"), Content = panel, PrimaryButtonText = H("discover.saveMapping"),
                CloseButtonText = T("common.cancel"), IsPrimaryButtonEnabled = false,
            };
            var open = true;
            var loading = false;
            var saving = false;
            var conflict = false;
            bool Active() => open && Current();

            void State(string message = "", bool canRetry = false)
            {
                if (!Active()) return;
                var row = editor.Value;
                var external = row.Text("external_user_name");
                if (external.Length == 0) external = row.Text("external_user_id");
                description.Text = Safe(external) + "  →  " + Safe(DestinationAccount(row));
                dialog.PrimaryButtonText = saving ? H("credential.saving") : H("discover.saveMapping");
                retry.Content = conflict ? H("conflict.reload") : T("common.retry");
                retry.Visibility = canRetry ? Visibility.Visible : Visibility.Collapsed;
                retry.IsEnabled = !loading && !saving;
                select.IsEnabled = !loading && !saving && !conflict && !Session.NeedsReview && select.Items.Count > 0;
                dialog.IsPrimaryButtonEnabled = select.IsEnabled && select.SelectedItem is ComboBoxItem { Tag: JsonElement profile } &&
                    profile.Text("id") != row.Text("silo_profile_id") && !string.IsNullOrWhiteSpace(profile.Text("name"));
                AdminSettingsUi.UpdateLiveText(status, message);
            }

            async Task LoadAsync()
            {
                if (!Active() || loading || saving || Session.NeedsReview) return;
                loading = true;
                State(T("common.loading"));
                try
                {
                    if (conflict)
                    {
                        var fresh = await Session.ReadAsync("mapping-editor", lease => _api.GetImportMappingAsync(lease, id));
                        if (!Active()) return;
                        if (fresh == null || !fresh.CanWrite || fresh.Value.Text("source_id") != source.Value.Text("id") ||
                            fresh.Value.Text("external_user_id") != displayed.Value.Text("external_user_id") ||
                            fresh.Value.Text("silo_user_id") != displayed.Value.Text("silo_user_id") ||
                            string.IsNullOrWhiteSpace(fresh.Value.Text("silo_profile_id")))
                        {
                            loading = false;
                            State(H("conflict.reloadFailed"), true);
                            return;
                        }
                        editor = fresh;
                    }
                    select.Items.Clear();
                    var account = editor.Value.Text("silo_user_id");
                    var profiles = await Session.ReadAsync("mapping-profiles", lease =>
                        _api.ConfigurationAsync(lease, cursor => _api.ListProfilesAsync(lease, account, cursor)));
                    if (!Active()) return;
                    if (profiles == null || profiles.Any(profile => string.IsNullOrWhiteSpace(profile.Text("name"))))
                    {
                        loading = false;
                        State(AdminUsersText.T("web.admin.users.detail.common.loadProfilesFailed"), true);
                        return;
                    }
                    foreach (var profile in profiles)
                    {
                        var item = new ComboBoxItem { Content = profile.Text("name"), Tag = profile };
                        select.Items.Add(item);
                        if (profile.Text("id") == editor.Value.Text("silo_profile_id")) select.SelectedItem = item;
                    }
                    conflict = false;
                    loading = false;
                    State();
                }
                catch (Exception error)
                {
                    loading = false;
                    if (Active()) State(AdminUserResourceText.Failure(error), true);
                }
            }

            select.SelectionChanged += (_, _) => { if (!loading && !saving && !conflict) State(); };
            retry.Click += (_, _) => _ = LoadAsync();
            dialog.Opened += (_, _) => _ = LoadAsync();
            dialog.Closing += (_, args) => { if (saving && Current()) args.Cancel = true; };
            dialog.Closed += (_, _) => open = false;
            dialog.PrimaryButtonClick += async (_, args) =>
            {
                args.Cancel = true;
                if (!Active() || !dialog.IsPrimaryButtonEnabled || saving ||
                    select.SelectedItem is not ComboBoxItem { Tag: JsonElement profile }) return;
                var deferral = args.GetDeferral();
                saving = true;
                State();
                try
                {
                    var ok = await Session.WriteAsync(async lease =>
                    {
                        try
                        {
                            await _api.UpdateImportMappingProfileAsync(lease, editor, profile.Text("id"), profile.Text("name"));
                        }
                        catch (ApiException error) when (error.StatusCode is 409 or 412 or 428)
                        {
                            // The server refused the write. The open editor owns the reload and the next selection.
                            conflict = true;
                        }
                    });
                    if (!Active()) return;
                    saving = false;
                    reloadPage |= ok;
                    if (conflict) State(H("conflict.message"), true);
                    else if (!ok) State(Session.Error ?? H("conflict.reloadFailed"));
                    else args.Cancel = false;
                }
                finally { saving = false; deferral.Complete(); }
            };
            return dialog;
        }

        await _host.CustomDialogAsync(Create, async _ =>
        {
            if (reloadPage && Current()) await LoadSourceDataAsync();
        }, () => Current() && _mappings.Any(row => ReferenceEquals(row, displayed)));
    }
}
