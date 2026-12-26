using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Core.Services.Admin.Users;
using SiloPlayer.Views.Admin.Tv;
using static SiloPlayer.Views.Admin.AdminUsersUi;
using LiveText = SiloPlayer.Core.Services.Admin.AdminTvAccessText;

namespace SiloPlayer.Views.Admin;

/// <summary>
/// Live on an account's page (official 8050e7785): the Live card of Access and limits, last in its right column, and "Live access" in a
/// profile's menu. Nothing is drawn on a server without the Live administration routes. While the card holds unsaved changes the other cards
/// cannot be edited, the account cannot be deleted, and leaving the tab or the page asks first.
/// </summary>
public sealed partial class AdminUsersPage
{
    private readonly AdminTvAccessGate? _liveGate = App.Services.GetService<AdminTvAccessGate>();
    private readonly AdminTvAccessApi? _liveApi = App.Services.GetService<AdminTvAccessApi>();
    private AdminTvAllowancesCard? _liveCard;
    private Button? _liveDelete;
    private readonly List<Button> _liveLocked = [];

    private bool LiveSupported => _liveApi != null && _liveGate?.Supported == true;
    private bool LiveDirty => _liveCard?.Model.Dirty == true;

    private Task ProbeLiveAsync() => _liveGate?.ProbeAsync() ?? Task.CompletedTask;

    /// <summary>
    /// Takes the card out of the tree the page is about to drop. Once that tree has left the screen the card can no longer be asked for its
    /// parent, and could not be placed again.
    /// </summary>
    private void DetachLiveCard()
    {
        if (_liveCard != null) AdminUserResourceUi.Detach(_liveCard.Root);
    }

    private void RetireLiveCard()
    {
        if (_liveCard == null) return;
        DetachLiveCard();
        _liveCard.Dispose();
        _liveCard = null;
    }

    /// <summary>The account's card, or for an administrator a sentence instead of it.</summary>
    private FrameworkElement? LiveAccessOfAccount(JsonObject user)
    {
        if (!LiveSupported) return null;
        if (user.Text("role") == "admin")
        {
            var note = Text(LiveText.T("access.card.administrator"), 14, true);
            AutomationProperties.SetAutomationId(note, "LiveAccess_Administrator");
            return note;
        }
        var id = user.Text("id");
        if (_liveCard == null || _liveCard.Model.Subject.Id != id)
        {
            RetireLiveCard();
            _liveCard = new(_liveApi!, App.Services.GetRequiredService<AdminMonitorAuthority>(), AdminTvAccessSubjectRef.User(id));
            _liveCard.Changed += LiveAccessChanged;
        }
        DetachLiveCard();
        // Until the group list is read the card keeps the group it had.
        if (_rows.ContainsKey("groups"))
        {
            var group = user.Text("access_group_id") is { Length: > 0 } member ? Rows("groups").FirstOrDefault(row => row.Text("id") == member) : null;
            _liveCard.SetGroup(group?.Text("id"), group?.Text("name"));
        }
        static bool Zero(JsonNode? value) => value is JsonValue number && number.TryGetValue<long>(out var count) && count == 0;
        _liveCard.SetNoLiveStreams(Zero(user["reserved_live_streams"]) && Zero((user["effective_policy"] as JsonObject)?["conditional_live_streams"]));
        _liveCard.Show();
        return _liveCard.Root;
    }

    private void LiveAccessChanged()
    {
        var clean = !LiveDirty;
        foreach (var button in _liveLocked) button.IsEnabled = clean;
        if (_liveDelete != null) _liveDelete.IsEnabled = clean;
    }

    /// <summary>"Leave without saving?" for the card: keep editing, discard, or save and go on (official <c>UnsavedCardGuard</c>).</summary>
    private async Task<bool> ConfirmLeaveLiveAsync()
    {
        if (_dialog != null || XamlRoot == null || _liveCard is not { } card || card.Model.Saving) return false;
        var generation = _generation;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = T("web.admin.users.detail.common.unsaved.title"),
            Content = Text(T("web.admin.users.detail.common.unsaved.description", ("count", card.Model.Changes), ("card", LiveText.Label)), 14),
            PrimaryButtonText = T("web.admin.users.detail.common.unsaved.saveAndContinue"),
            SecondaryButtonText = T("web.admin.users.detail.common.unsaved.discard"),
            CloseButtonText = T("web.admin.users.detail.common.unsaved.keepEditing"), DefaultButton = ContentDialogButton.Close,
        };
        AutomationProperties.SetAutomationId(dialog, "LiveAccessLeave");
        _dialog = dialog;
        ContentDialogResult answer;
        try { answer = await dialog.ShowAsync(); }
        finally { if (ReferenceEquals(_dialog, dialog)) _dialog = null; }
        if (!_workspace.IsCurrent(generation) || !ReferenceEquals(_liveCard, card)) return true;
        if (answer == ContentDialogResult.Primary) return await card.Model.SaveAsync();
        if (answer != ContentDialogResult.Secondary) return false;
        card.Model.Discard();
        return true;
    }

    private async Task NavigateOnceLeftAsync(string? id, string tab, string? level, bool force)
    {
        if (await ConfirmLeaveLiveAsync() && !LiveDirty) Navigate(id, tab, level, force);
    }

    private async Task LiveAccessProfileAsync(JsonObject profile)
    {
        if (_dialog != null || XamlRoot == null || !LiveSupported) return;
        var account = _review!.User.Text("id");
        var id = profile.Text("id");
        using var card = new AdminTvAllowancesCard(_liveApi!, App.Services.GetRequiredService<AdminMonitorAuthority>(),
            AdminTvAccessSubjectRef.Profile(account, id));
        var dialog = AdminTvAccessDialog.Create(XamlRoot, card, account, id, AdminNameText.Label(profile.Text("name"), 120),
            shown => ReferenceEquals(_dialog, shown));
        void Track() => _dialogDirty = card.Model.Dirty;
        card.Changed += Track;
        _dialog = dialog;
        try { await dialog.ShowAsync(); }
        finally
        {
            card.Changed -= Track;
            if (ReferenceEquals(_dialog, dialog)) { _dialog = null; _dialogDirty = false; }
        }
    }
}
