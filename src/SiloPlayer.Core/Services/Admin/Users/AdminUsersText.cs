using System.Text.Json;

namespace SiloPlayer.Core.Services.Admin.Users;

/// <summary>
/// The official Users page wording: the <c>web.admin.users.*</c> messages of the pinned Silo WebUI catalog (with the invitation, invite-code, sign-in
/// card and signed-in session messages the same pages use), converted to plain ICU text. Wording the official pages do not have (native-only
/// actions and states) lives in <see cref="NativeOnly"/>, apart from the catalog copy.
/// </summary>
public static class AdminUsersText
{
    private static readonly IReadOnlyDictionary<string, string> English = Load();
    private static IReadOnlyDictionary<string, string> Load()
    {
        using var stream = typeof(AdminUsersText).Assembly.GetManifestResourceStream("SiloPlayer.Core.Models.Admin.admin-users.en.json")!;
        return JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
    }

    /// <summary>Wording for actions and states only the native page has, or that the official catalog words differently.</summary>
    public static readonly IReadOnlyDictionary<string, string> NativeOnly = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["admin.native.users.reload"] = "Reload",
        ["admin.native.users.reloadName"] = "Reload / review current server state",
        ["admin.native.users.sort"] = "Sort",
        ["admin.native.users.descending"] = "Descending",
        ["admin.native.users.rows"] = "Rows",
        ["admin.native.users.noRecords"] = "No records.",
        ["admin.native.users.noSnapshot"] = "No successful snapshot is loaded.",
        ["admin.native.users.loadMore"] = "Load next bounded page",
        ["admin.native.users.loadMoreGroups"] = "Load next bounded group page",
        ["admin.native.users.partial"] = "Partial list: {count} retained. Narrow filters when the 1,000-row/10-page bound is reached.",
        ["admin.native.users.protectedNote"] = "This server does not currently allow account management.",
        ["admin.native.users.exact.label"] = "Exact username or email",
        ["admin.native.users.invitations.unavailable"] = "Invitations are unavailable: {state}",
        ["admin.native.users.codes.unavailable"] = "Invite codes are unavailable: {state}",
        ["admin.native.users.codes.note"] = "Invite codes are sensitive. Copies are explicit; no generated values are logged.",
        ["admin.native.users.codes.copy"] = "Copy code",
        ["admin.native.users.codes.editTitle"] = "Edit invite code",
        ["admin.native.users.codes.unconfirmed"] = "We couldn't confirm that the invite code was saved. Close this window and check the list before trying again.",
        ["admin.native.users.codes.saveFailed"] = "Couldn't save the invite code.",
        ["admin.native.users.profileSaveFailed"] = "Couldn't save this profile.",
        ["admin.native.users.profileCount"] = "{count, plural, one {# profile} other {# profiles}}",
        ["admin.native.users.codes.edit"] = "Edit",
        ["admin.native.users.header.passwordLink"] = "Password reset link",
        ["admin.native.users.header.passwordEmail"] = "Email password reset",
        ["admin.native.users.access.editLimit"] = "Edit limit",
        ["admin.native.users.groupManagement.assignmentUnconfirmed"] = "Assigned group not confirmed",
        ["admin.native.users.groupManagement.policyUnconfirmed"] = "Inherited access and limits aren’t confirmed. Review the group change on the Access tab.",
        ["admin.native.users.groupManagement.inheritedUnconfirmed"] = "Not confirmed while the group assignment is unresolved",
        ["admin.native.users.groupManagement.pinScope"] = "This keeps whichever access group is assigned when the server applies the change.",
        ["admin.native.users.groupManagement.pinNotObserved"] = "The account is still unpinned. Review the current assignment before choosing again.",
        ["admin.native.users.groupManagement.unpinNotObserved"] = "The account is still pinned. Review the current assignment before choosing again.",
        ["admin.native.users.groupManagement.differentGroupPinned"] = "The account is pinned to a different access group than the one you reviewed.",
        ["admin.native.users.groupManagement.unpinProviderMissing"] = "The group is no longer pinned, but there’s no linked provider with group rules for this account.",
        ["admin.native.users.groupManagement.unpinProviderChanged"] = "The group is no longer pinned, but the server reports a different sign-in provider installation than the one you reviewed.",
        ["admin.native.users.groupManagement.unpinRulesOff"] = "The group is no longer pinned, but the provider’s rules are no longer managing it. Review the current assignment before choosing again.",
        ["admin.native.users.groupManagement.figuresLoadFailed"] = "Couldn’t load the current request limits or usage. Reload to try again.",
        ["admin.native.users.groupManagement.acknowledgeReadback"] = "I reviewed the current assignment",
        ["admin.native.users.groupManagement.recoveryUnavailable"] = "This server can’t confirm who sets this group. You can still make unrelated changes. Restore group-management support, then try again to confirm this change.",
        ["admin.native.users.groupManagement.accountValidatorUnavailable"] = "This connection didn’t provide the account revision needed to confirm the group change. Try again or review the account separately.",
        ["admin.native.users.groupManagement.accountValidatorRequired"] = "This connection didn’t provide the account revision needed to change who sets this group. No change was sent.",
        ["admin.native.users.groupManagement.reviewFirst"] = "Close this window and review the pending group change on the Access tab before making this edit.",
        ["admin.native.users.groupManagement.verify"] = "I reviewed this account separately…",
        ["admin.native.users.groupManagement.verifyDescription"] = "Confirm only if you checked this account’s assigned access group and sign-in setup outside this page. You can then edit the account, but the pin state will stay unconfirmed until the server can report it. Nothing is retried.",
        ["admin.native.users.serverRefused"] = "The server didn't accept that. Reload the page and try again.",
        ["admin.native.users.reloadFirst"] = "Reload the page and check before making another change.",
        ["admin.native.users.confirmFailed"] = "Couldn't complete that. Nothing was changed.",
        ["admin.native.users.requestUnfinished"] = "The request didn't finish. Check your connection and try again.",
        ["admin.native.users.enableFailed"] = "Couldn't enable this account.",
        ["admin.native.users.quota.resetTitle"] = "Use the default request limit for {username}?",
        ["admin.native.users.quota.resetGroup"] = "The approval and limit set on this account are removed. It follows its group's again.",
        ["admin.native.users.quota.resetServer"] = "The approval and limit set on this account are removed. It follows the server default again.",
        ["admin.native.users.quota.resetUnconfirmed"] = "This removes the account’s custom approval and limit. Each setting follows the account’s current access group if it supplies a value, or the server default if no group terms apply to that setting.",
        ["admin.native.users.quota.resetAction"] = "Reset request limit",
        ["admin.native.users.prefs.notSet"] = "Not set",
        ["admin.native.users.prefs.invalidValue"] = "Enter a valid value.",
        ["admin.native.users.prefs.levelDevice"] = "Device",
        ["admin.native.users.prefs.levelClient"] = "App family",
        ["admin.native.users.prefs.levelLibrary"] = "Library",
        ["admin.native.users.prefs.levelSeries"] = "Series",
        ["admin.native.users.prefs.levelProfile"] = "Profile",
        ["admin.native.users.prefs.levelKind"] = "Applies to",
        ["admin.native.users.prefs.idDevice"] = "Device ID",
        ["admin.native.users.prefs.idClient"] = "App family (tv, mobile, tablet, desktop or web)",
        ["admin.native.users.prefs.idLibrary"] = "Library ID",
        ["admin.native.users.prefs.idSeries"] = "Series ID",
        ["admin.native.users.prefs.idInvalid"] = "Enter the exact ID for this level.",
        ["admin.native.users.prefs.choose"] = "Continue",
        ["admin.native.users.prefs.placeAccount"] = "for the whole account",
        ["admin.native.users.prefs.placeLevel"] = "for {profile} · {level}",
        ["admin.native.users.prefs.storedTitle"] = "Stored value · {key}",
        ["admin.native.users.prefs.close"] = "Close",
        ["admin.native.users.choicesFailed"] = "Couldn't load the choices for this form. Reload and try again.",
        ["admin.native.users.refreshedNotice"] = "This page was refreshed because something changed. Open it again.",
        ["admin.native.users.access.readOnly"] = "This access policy is read only. Only the server owner may change an admin policy, including their own.",
        ["admin.native.users.overview.partialLive"] = "Live statistics are partial or unavailable, not complete account counts.",
        ["admin.native.users.activity.applyFilters"] = "Apply",
        ["admin.native.users.activity.openDevice"] = "Open exact account/device scope",
        ["admin.native.users.downloads.partial"] = "Partial device copies. Counts and groups describe retained pages only.",
        ["admin.native.users.downloads.loadMore"] = "Load next device-copy page",
        ["admin.native.users.downloads.open"] = "Open Download Management for this account",
        ["admin.native.users.downloads.disclaimer"] = "Device reports are not live storage inspection. A revoked row is not proof the device has deleted its bytes.",
        ["admin.native.users.signin.passwordNote"] = "Setting a password re-enables local password sign-in. Linking a non-network external provider normally turns it off unless this is a break-glass admin. The server refuses removal of the last viable sign-in method or break-glass admin.",
        ["admin.native.users.signin.ownerOnly"] = "Only the Owner can re-enable their own disabled local password sign-in. Use the active external method or ask the Owner to recover this account.",
        ["admin.native.users.signin.setMyPassword"] = "Set my account password",
        ["admin.native.users.signin.setPassword"] = "Set account password",
        ["admin.native.users.signin.breakGlass"] = "Configure break-glass",
        ["admin.native.users.signin.linkIdentity"] = "Link external identity",
        ["admin.native.users.signin.loadProviders"] = "Load next provider page",
        ["admin.native.users.signin.identitiesUnsupported"] = "External identity management is unsupported or disallowed for this authority.",
        ["admin.native.users.signin.sessionsUnsupported"] = "Login-session administration is unsupported or disallowed. Device registration is a different capability.",
        ["admin.native.users.signin.signOutAll"] = "Sign out all login sessions",
        ["admin.native.users.signin.signOutOne"] = "Sign out this login session",
        ["admin.native.users.prefs.unavailable"] = "Preferences are unavailable for this authority/server.",
        ["admin.native.users.prefs.note"] = "Client-family order: TV / mobile / tablet / desktop / web. Every edit or reset includes all displayed identity qualifiers. An explicit null value is distinct from removing the stored row.",
        ["admin.native.users.prefs.chooseLevel"] = "Choose a new device/library/series level",
        ["admin.native.users.prefs.addSetting"] = "Add setting",
        ["admin.native.users.prefs.addSelected"] = "Add selected setting",
        ["admin.native.users.prefs.viewJson"] = "View JSON",
        ["admin.native.users.prefs.viewStored"] = "View stored JSON",
        ["admin.native.users.prefs.edit"] = "Edit",
        ["admin.native.users.prefs.afterReset"] = "After reset: {value}",
        ["admin.native.users.prefs.stored"] = "Empty value (stored)",
        ["admin.native.users.prefs.partial"] = "Partial settings: inherited labels may omit unloaded overrides. Add, edit and reset stay blocked until a complete bounded baseline is loaded.",
        ["admin.native.users.prefs.loadMore"] = "Load next settings page",
        ["admin.native.users.prefs.unknownCard"] = "Stored setting not editable in this manifest",
        ["admin.native.users.prefs.shown"] = "Shown",
        ["admin.native.users.prefs.hidden"] = "Hidden",
        ["admin.native.users.prefs.show"] = "Show",
        ["admin.native.users.prefs.hide"] = "Hide",
        ["admin.native.users.prefs.moveUp"] = "Move up",
        ["admin.native.users.prefs.moveDown"] = "Move down",
        ["admin.native.users.prefs.resetHome"] = "Reset this profile Home layout",
    };

    public static string T(string key, params (string Name, object? Value)[] args)
    {
        var values = args.ToDictionary(x => x.Name, x => x.Value, StringComparer.Ordinal);
        if (NativeOnly.TryGetValue(key, out var native)) return args.Length == 0 ? native : AdminText.Format(native, values);
        return English.TryGetValue(key, out var pattern) ? AdminText.Format(pattern, values) : key;
    }
    public static bool Has(string key) => NativeOnly.ContainsKey(key) || English.ContainsKey(key);
}
