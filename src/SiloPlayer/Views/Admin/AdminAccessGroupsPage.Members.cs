using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using static SiloPlayer.Views.Admin.AdminUserResourceUi;

namespace SiloPlayer.Views.Admin;

/// <summary>Official AccessGroupMembers: move selected members, add users, and the confirmation that names what changes for them.</summary>
public sealed partial class AdminAccessGroupsPage
{
    private AdminGroupAccount[] _accounts = [], _groupMembers = [];
    private bool _accountsReady, _accountsFailed, _failedAdding;
    private bool _movePending;
    private long _selectionRevision, _memberLoadRevision;
    private readonly HashSet<string> _selected = new(StringComparer.Ordinal), _addRetry = new(StringComparer.Ordinal);
    private readonly List<string> _memberFailures = [];
    private readonly List<Button> _memberWrites = [];
    private string _memberQuery = "", _moveTarget = "", _memberNotice = "";
    private int _memberVisible = 10;
    private const int MemberPage = 10, PickerPage = 50;

    private async Task LoadMembersAsync(MonitorAuthorityLease? pageOwner)
    {
        var revision = ++_memberLoadRevision;
        var accounts = await Session.ReadAsync("members", owner => _api.GroupAccountsAsync(owner));
        if (revision != _memberLoadRevision || !Session.IsCurrent(pageOwner) || _editor == null) return;
        _accounts = accounts ?? []; _accountsReady = accounts != null; _accountsFailed = accounts == null;
        RenderMembers();
    }
    private async Task ReloadGroupsAsync(MonitorAuthorityLease? pageOwner)
    {
        var groups = await Session.ReadAsync("groups", owner => _api.ConfigurationAsync(owner, cursor => _api.ListGroupsAsync(owner, cursor)));
        if (!Session.IsCurrent(pageOwner) || groups == null) return;
        _groups = groups.OrderBy(x => x.Text("name").ToLowerInvariant(), StringComparer.CurrentCulture).ThenBy(x => long.TryParse(x.Text("id"), out var id) ? id : long.MaxValue).ToArray();
    }
    private Button MemberButton(string label, string id, Action command, Func<bool>? enabled = null)
    {
        var owner = Session.Owner;
        var button = Button(label, id, () => { if (Session.IsCurrent(owner) && !_movePending && !Session.Busy && !Session.NeedsReview) command(); });
        button.Tag = enabled; _memberWrites.Add(button); return button;
    }

    private void RenderMembers()
    {
        _members.Children.Clear(); _memberWrites.Clear();
        if (_editor == null) return;
        var groupId = _editor.Value.Text("id");
        var members = _groupMembers = _accounts.Where(x => x.GroupId == groupId)
            .OrderBy(x => x.Username, StringComparer.CurrentCultureIgnoreCase).ToArray();
        if (_accountsReady && _selected.Count > 0)
            _selected.IntersectWith(members.Select(x => x.Id));
        var head = Inline(8); head.Children.Add(Text(G("members.heading"), 16)); if (_accountsReady && members.Length > 0) head.Children.Add(Chip(members.Length.ToString()));
        var top = new Grid { ColumnSpacing = 12 }; top.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) }); top.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var titles = Stack(2); titles.Children.Add(head); titles.Children.Add(Text(G("members.manageHelp"), 12, true));
        var add = MemberButton(G("members.addUsers"), "GroupAddMembers", () => _ = AddMembersAsync(), () => _accountsReady); Grid.SetColumn(add, 1);
        top.Children.Add(titles); top.Children.Add(add); _members.Children.Add(top);
        if (_accountsFailed) { _members.Children.Add(Text(G("members.loadFailed"), 12)); _members.Children.Add(MemberButton(T("common.retry"), "GroupRetryMembers", () => _ = LoadMembersAsync(Session.Owner))); UpdateActions(); return; }
        if (!_accountsReady) { _members.Children.Add(Text(G("members.loading"), 12, true)); UpdateActions(); return; }
        if (_memberNotice.Length > 0) _members.Children.Add(Text(_memberNotice, 12));
        if (_memberFailures.Count > 0)
        {
            var failures = Stack(2); failures.Children.Add(Text(G(_failedAdding ? "members.addFailed" : "members.moveFailed"), 12));
            foreach (var failure in _memberFailures) { var line = Text("• " + failure, 12); line.Foreground = Brush("ErrorBrush"); failures.Children.Add(line); }
            _members.Children.Add(failures);
        }
        if (members.Length == 0) _members.Children.Add(Text(G("members.empty"), 12, true));
        var searchable = members.Length > MemberPage;
        if (searchable)
        {
            var search = Input(G("members.search"), "GroupMemberSearch", _memberQuery);
            search.PlaceholderText = SiloPlayer.Core.Services.Admin.Users.AdminUsersText.T("web.admin.users.list.searchPlaceholder");
            search.TextChanged += (_, _) => { _memberQuery = search.Text; _memberVisible = MemberPage; RenderMemberRows(); };
            _members.Children.Add(search);
        }
        _memberRows = Stack(2); _members.Children.Add(_memberRows); RenderMemberRows();
        var others = _groups.Where(x => x.Text("id") != groupId).ToArray();
        if (members.Length > 0 && others.Length > 0)
        {
            var target = Select(G("members.moveTarget"), others.Select(x => (x.Text("id"), x.Text("name"))), _moveTarget, value => { _moveTarget = value; _selectionRevision++; UpdateActions(); }); Id(target, "GroupMoveTarget");
            target.PlaceholderText = G("members.moveTargetPlaceholder"); target.MaxWidth = 360; target.HorizontalAlignment = HorizontalAlignment.Left;
            var selectedCount = _selected.Count;
            var move = MemberButton(selectedCount > 0 ? G("members.moveSelectedCount", ("count", selectedCount.ToString())) : G("members.moveSelected"), "GroupMoveMembers",
                () => _ = MoveSelectedAsync(), () => _accountsReady && _moveTarget.Length > 0 && _selected.Count > 0);
            _members.Children.Add(target); _members.Children.Add(move);
        }
        UpdateActions();
    }
    private StackPanel? _memberRows;
    private AdminGroupAccount[] SelectedMembers() =>
        _accounts.Where(x => x.GroupId == _editor?.Value.Text("id") && _selected.Contains(x.Id)).ToArray();

    private void RenderMemberRows()
    {
        if (_memberRows == null || _editor == null) return; _memberRows.Children.Clear();
        var needle = _groupMembers.Length > MemberPage ? _memberQuery.Trim() : "";
        var matches = _groupMembers.Where(x => x.Matches(needle)).Take(_memberVisible + 1).ToArray();
        if (_groupMembers.Length > 0 && matches.Length == 0) _memberRows.Children.Add(Text(G("members.noMatches"), 12, true));
        var hidden = _selected.Count;
        foreach (var member in matches.Take(_memberVisible))
        {
            var id = member.Id; var username = member.Username;
            if (_selected.Contains(id)) hidden--;
            var row = new Grid { ColumnSpacing = 8 }; row.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            var check = Toggle("", _selected.Contains(id), on => { if (on) _selected.Add(id); else _selected.Remove(id); _selectionRevision++; RenderMemberSelection(); }); check.MinWidth = 0;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(check, G("members.selectMember", ("username", Safe(username)))); Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(check, "GroupMember_" + id);
            var identity = Stack(0); identity.Children.Add(Truncated(username, 14, auto: true)); if (member.Email.Length > 0) identity.Children.Add(EmailLine(member.Email));
            FrameworkElement name = identity;
            if (AdminShellPage.CanOpen(AdminRouteRequest.UserDetail(id)))
            {
                var link = Id(new Button { Content = identity, HorizontalContentAlignment = HorizontalAlignment.Left, HorizontalAlignment = HorizontalAlignment.Stretch, Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new(0), Padding = new(8, 4, 8, 4) }, "GroupMemberOpen_" + id);
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(link, AdminNameText.Label(username, 200)); link.Click += (_, _) => AdminShellPage.Open(AdminRouteRequest.UserDetail(id)); name = link;
            }
            Grid.SetColumn(name, 1); row.Children.Add(check); row.Children.Add(name); _memberRows.Children.Add(row);
        }
        if (matches.Length > _memberVisible) _memberRows.Children.Add(Button(AdminPreparedFilesText.T("web.admin.downloads.deviceCopies.showMore"), "GroupMoreMembers", () => { _memberVisible += MemberPage; RenderMemberRows(); }));
        if (hidden > 0) _memberRows.Children.Add(Text(G("members.selectedHidden", ("count", hidden)), 12, true));
        UpdateActions();
    }
    /// <summary>A selection change only refreshes what depends on it; the rows keep their focus.</summary>
    private void RenderMemberSelection()
    {
        UpdateActions();
        if (_memberWrites.FirstOrDefault(x => Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(x) == "GroupMoveMembers") is { } move)
        {
            var count = _selected.Count; var label = count > 0 ? G("members.moveSelectedCount", ("count", count.ToString())) : G("members.moveSelected");
            move.Content = label; Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(move, label);
        }
    }

    // ---------- add users ----------
    private async Task AddMembersAsync()
    {
        if (_editor == null || !_accountsReady) return; var owner = Session.Owner; var editor = _editor; var accounts = _accounts; var groups = _groups; var group = editor.Value; var groupId = group.Text("id");
        var eligible = _accounts.Where(x => x.GroupId != groupId)
            .OrderBy(x => x.Username, StringComparer.CurrentCultureIgnoreCase).ToArray();
        var chosen = eligible.Where(x => _addRetry.Contains(x.Id)).Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
        var names = _groups.ToDictionary(x => x.Text("id"), x => x.Text("name"), StringComparer.Ordinal);
        var panel = Stack(8); panel.Children.Add(Text(G("addUsers.description"), 12, true));
        var search = Input(G("addUsers.search"), "GroupAddSearch", ""); search.PlaceholderText = G("addUsers.searchPlaceholder");
        var rows = Stack(2); var summary = Text("", 12, true); var visible = PickerPage;
        panel.Children.Add(search); panel.Children.Add(rows); panel.Children.Add(summary);
        void Render()
        {
            rows.Children.Clear(); var needle = search.Text.Trim(); var matches = eligible.Where(x => x.Matches(needle)).Take(visible + 1).ToArray();
            if (eligible.Length == 0) rows.Children.Add(Text(G("addUsers.none"), 12, true));
            else if (matches.Length == 0) rows.Children.Add(Text(G("addUsers.noMatches"), 12, true));
            foreach (var user in matches.Take(visible))
            {
                var id = user.Id; var current = user.GroupId;
                var check = Toggle("", chosen.Contains(id), on => { if (on) chosen.Add(id); else chosen.Remove(id); Summarize(); });
                // The username is the checkbox's content, cut at the row's share, and the account's current group sits at the row's end.
                check.Content = Truncated(user.Username, 14, auto: true);
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(check, AdminNameText.Label(user.Username, 200));
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(check, "GroupAddUser_" + id);
                var where = Truncated(current.Length == 0 ? G("addUsers.noGroup") : names.TryGetValue(current, out var name) ? name : G("addUsers.unknownGroup"), 12, true, auto: true);
                rows.Children.Add(new SharedNamesRow(check, where));
            }
            if (matches.Length > visible) rows.Children.Add(Button(AdminPreparedFilesText.T("web.admin.downloads.deviceCopies.showMore"), "GroupAddMore", () => { visible += PickerPage; Render(); }));
            Summarize();
        }
        void Summarize() => summary.Text = chosen.Count > 0 ? G("addUsers.addSelectedCount", ("count", chosen.Count.ToString())) : "";
        search.TextChanged += (_, _) => { visible = PickerPage; Render(); }; Render();
        var accepted = await _host.DialogAsync(G("addUsers.title", ("group", Safe(group.Text("name")))), SiloPlayer.Helpers.ScrollbarGutter.Reserve(new ScrollViewer { Content = panel, MaxHeight = 520 }), G("addUsers.addSelected"), () => chosen.Count > 0, stillCurrent: () => ReferenceEquals(_editor, editor) && ReferenceEquals(_accounts, accounts) && ReferenceEquals(_groups, groups));
        if (!accepted || !Session.IsCurrent(owner)) return;
        await ConfirmMoveAsync(eligible.Where(x => chosen.Contains(x.Id)).ToArray(), groupId, isAdd: true);
    }

    private async Task MoveSelectedAsync()
    {
        var users = SelectedMembers(); if (users.Length == 0 || _moveTarget.Length == 0) return;
        await ConfirmMoveAsync(users, _moveTarget, isAdd: false);
    }

    // ---------- confirmation and apply ----------
    private async Task ConfirmMoveAsync(IReadOnlyList<AdminGroupAccount> users, string targetId, bool isAdd)
    {
        if (_movePending || users.Count == 0 || !_accountsReady) return;
        _movePending = true;
        try { UpdateActions(); await ReviewMoveAsync(users, targetId, isAdd); }
        finally { _movePending = false; UpdateActions(); }
    }

    private async Task<AdminRequestServerDefaults> MoveDefaultsAsync(MonitorAuthorityLease lease)
    {
        var value = await _api.RequestDefaultsAsync(lease);
        if (value.Member("requests_enabled")?.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            value.Member("global_auto_approval_enabled")?.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            value.Number("global_max_requests", -1) < 0 || value.Number("global_window_days") < 1)
            throw new InvalidDataException("Invalid request defaults.");
        return AdminRequestServerDefaults.From(value);
    }

    private async Task<AdminRequestLayer> MoveLayerAsync(MonitorAuthorityLease lease, string id)
    {
        var value = (await _api.GetGroupLimitAsync(lease, id)).Value;
        if (value.Text("approval_mode") is not ("inherit" or "manual" or "auto" or "blocked") ||
            value.Text("limit_mode") is not ("inherit" or "custom" or "unlimited" or "blocked") ||
            value.Text("limit_mode") == "custom" && (value.Number("max_requests", -1) < 0 || value.Number("window_days") < 1))
            throw new InvalidDataException("Invalid group request terms.");
        return AdminRequestLayer.From(value);
    }

    private async Task ReviewMoveAsync(IReadOnlyList<AdminGroupAccount> users, string targetId, bool isAdd)
    {
        var owner = Session.Owner; var selection = _selectionRevision;
        var editor = _editor; var accounts = _accounts; var groups = _groups;
        bool Current() => Session.IsCurrent(owner) && !Session.Busy && !Session.NeedsReview && (isAdd || selection == _selectionRevision)
            && ReferenceEquals(_editor, editor) && ReferenceEquals(_accounts, accounts) && ReferenceEquals(_groups, groups);
        // The picker can predate a conflict reload or a group save whose request-limit follow-up failed.
        var policies = await Session.ReadAsync("move-groups", lease => _api.ConfigurationAsync(lease, cursor => _api.ListGroupsAsync(lease, cursor)));
        if (!Current() || policies == null) return;
        var target = policies.FirstOrDefault(x => x.Text("id") == targetId);
        if (target.ValueKind != JsonValueKind.Object) { _memberNotice = ReviewMoveAgain; RenderMembers(); return; }
        var bySource = users.GroupBy(user => user.GroupId).ToArray();
        var unresolved = bySource.Any(group => group.Key.Length > 0 && policies.All(x => x.Text("id") != group.Key));
        var groupIds = bySource.Select(group => group.Key).Append(targetId).Where(id => id.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        // Request limits and approval are stored per group apart from the group's policy. An account override can allow requests even when the target does not.
        var termsMatter = users.Any(user => user.Requests is "true" or "false" ? user.Requests == "true" : target.Flag("requests_allowed"));
        AdminRequestServerDefaults? server = null; var layers = new Dictionary<string, AdminRequestLayer>(StringComparer.Ordinal); var termsFailed = false;
        if (termsMatter)
        {
            server = await Session.ReadAsync("move-defaults", MoveDefaultsAsync);
            if (!Current()) return;
            termsFailed = server == null;
            foreach (var id in groupIds)
            {
                var limit = await Session.ReadAsync("move-limit-" + id, lease => MoveLayerAsync(lease, id));
                if (!Current()) return;
                if (limit == null) termsFailed = true; else layers[id] = limit;
            }
        }
        var names = _libraries.GroupBy(x => x.Text("id")).ToDictionary(x => x.Key, x => x.First().Text("name"), StringComparer.Ordinal);
        var panel = Stack(12); panel.Children.Add(Text(G("moveConfirm.description"), 12, true));
        var liveNotCompared = _liveApi != null && _liveGate?.Availability != false;
        if (liveNotCompared) panel.Children.Add(Text(AdminTvAccessText.T("access.card.move")));
        foreach (var source in bySource)
        {
            var count = source.Count().ToString(); var key = source.Key; var sourceGroup = policies.FirstOrDefault(x => x.Text("id") == key);
            var who = key.Length == 0 ? G("moveConfirm.fromNoGroup", ("count", count)) : sourceGroup.ValueKind == JsonValueKind.Object ? G("moveConfirm.fromGroup", ("count", count), ("group", Safe(sourceGroup.Text("name")))) : G("moveConfirm.fromUnknownGroup", ("count", count), ("id", key));
            var block = Stack(2); block.Children.Add(Text(who, 14));
            if (key.Length > 0 && sourceGroup.ValueKind != JsonValueKind.Object) block.Children.Add(Text(G("moveConfirm.sourceUnknown"), 12, true));
            else if (termsFailed) block.Children.Add(Text(G("moveConfirm.termsFailed"), 12, true));
            else
            {
                var changes = AdminAccessGroupBody.PolicyChanges(key.Length == 0 ? AdminAccessGroupBody.NoGroupPolicy : sourceGroup, target, names).ToList();
                if (termsMatter && server is { RequestsEnabled: true }) changes.AddRange(AdminRequestAccess.TermsChanges(layers.GetValueOrDefault(key), layers.GetValueOrDefault(targetId), server));
                if (changes.Count == 0 && !liveNotCompared) block.Children.Add(Text(G("moveConfirm.noChanges"), 12, true));
                foreach (var change in changes) block.Children.Add(Text("• " + G("moveConfirm.change", ("label", Safe(change.Label, 200)), ("from", Safe(change.From, 400)), ("to", Safe(change.To, 400))), 12, true));
            }
            panel.Children.Add(block);
        }
        var accepted = await _host.DialogAsync(G("moveConfirm.title", ("count", users.Count), ("group", Safe(target.Text("name")))), SiloPlayer.Helpers.ScrollbarGutter.Reserve(new ScrollViewer { Content = panel, MaxHeight = 520 }), G("moveConfirm.move"), () => !unresolved && !termsFailed, stillCurrent: Current);
        if (!accepted || !Current()) return;
        var reviewed = policies.Where(x => groupIds.Contains(x.Text("id"))).ToDictionary(x => x.Text("id"), AdminAccessGroupBody.Stored);
        await ApplyMoveAsync(users, targetId, target.Text("name"), isAdd, reviewed, server, layers);
    }

    private const string ReviewMoveAgain = "A group changed. Review the move again before continuing.";

    /// <summary>
    /// One account at a time, each re-read first and refused if its group or request switch changed since the confirmation. A failure is reported
    /// for that account and never repeated; an unknown outcome stops the rest, which are listed as not attempted.
    /// </summary>
    private async Task ApplyMoveAsync(IReadOnlyList<AdminGroupAccount> users, string targetId, string targetName, bool isAdd,
        IReadOnlyDictionary<string, JsonObject> reviewed, AdminRequestServerDefaults? server,
        IReadOnlyDictionary<string, AdminRequestLayer> layers)
    {
        var owner = Session.Owner; var failures = new List<string>(); var failedIds = new HashSet<string>(StringComparer.Ordinal); var moved = 0;
        var stop = false;
        static AdminRequestTerms Terms(AdminRequestServerDefaults defaults, AdminRequestLayer? layer) =>
            AdminRequestAccess.Resolve(layer == null ? [] : [(new AdminRequestSource("group"), layer)], defaults);
        async Task CheckGroupAsync(MonitorAuthorityLease lease, string groupId, AdminRequestServerDefaults? defaults)
        {
            if (server != null && defaults != null)
            {
                var layer = groupId.Length == 0 ? null : await MoveLayerAsync(lease, groupId);
                if (Terms(server, layers.GetValueOrDefault(groupId)) != Terms(defaults, layer))
                    throw new InvalidOperationException(ReviewMoveAgain);
            }
            if (groupId.Length == 0) return;
            var group = await _api.GetGroupAsync(lease, groupId);
            if (!AdminAccessGroupBody.Same(reviewed[groupId], AdminAccessGroupBody.Stored(group.Value)))
                throw new InvalidOperationException(ReviewMoveAgain);
        }
        foreach (var user in users)
        {
            var id = user.Id; var username = user.Username;
            if (!Session.IsCurrent(owner)) return;
            if (stop || Session.NeedsReview) { failedIds.Add(id); failures.Add(G("members.failure", ("username", Safe(username)), ("reason", "not attempted; reload and review first"))); continue; }
            var ok = await Session.WriteAsync(async lease =>
            {
                var fresh = await _api.GetMemberAsync(lease, id);
                // The PUT takes only the account validator. Recheck both policies after the account read, destination last.
                try
                {
                    var defaults = server == null ? null : await MoveDefaultsAsync(lease);
                    if (defaults?.RequestsEnabled != server?.RequestsEnabled) throw new InvalidOperationException(ReviewMoveAgain);
                    await CheckGroupAsync(lease, user.GroupId, defaults);
                    await CheckGroupAsync(lease, targetId, defaults);
                }
                catch { stop = true; throw; }
                await _api.MoveMemberAsync(lease, user, fresh, targetId);
            });
            if (!Session.IsCurrent(owner)) return;
            if (ok) { moved++; continue; }
            failedIds.Add(id);
            var reason = Session.Error is { Length: > 0 } text ? text : G(isAdd ? "members.couldNotAdd" : "members.couldNotMove");
            failures.Add(G("members.failure", ("username", Safe(username)), ("reason", reason)));
        }
        // Keep the accounts that failed ready for a retry: members moving out stay selected; users being added are pre-selected when Add users reopens.
        if (isAdd) _addRetry.Clear(); else { _selected.Clear(); _addRetry.Clear(); }
        foreach (var id in failedIds) (isAdd ? _addRetry : _selected).Add(id);
        if (!isAdd && failedIds.Count == 0) _moveTarget = "";
        _failedAdding = isAdd; _memberFailures.Clear(); _memberFailures.AddRange(failures);
        _memberNotice = moved > 0 ? G(isAdd ? "members.added" : "members.moved", ("count", moved), ("group", Safe(targetName))) : "";
        if (!Session.NeedsReview)
        {
            await ReloadGroupsAsync(owner); if (!Session.IsCurrent(owner)) return;
            await LoadMembersAsync(owner);
            return;
        }
        RenderMembers(); UpdateActions();
    }
}
