using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using static SiloPlayer.Views.Admin.AdminUserResourceUi;

namespace SiloPlayer.Views.Admin;

/// <summary>
/// Official AdminDevices since #6730: the page opens on the accounts and the server's counts, and loads an account's devices when
/// its group opens. A filter, a search or another grouping needs every device, so the full list loads then; it also stands in when
/// the accounts cannot be read, and on a server without the accounts list.
/// </summary>
public sealed partial class AdminDevicesPage
{
    private sealed record AccountDevices(IReadOnlyList<JsonElement>? Rows, bool Failed, bool TooMany = false);
    /// <summary>One page of accounts, or why there is none: a failed read, or (neither) one whose answer is no longer wanted.</summary>
    private sealed record AccountsPage(AdminDeviceAccountsPage? Page, bool Failed);

    private bool _accountsOffered, _accountsFailed, _accountsLoading, _accountsPageFailed, _accountsStale;
    private bool _fleetLoaded, _fleetLoading, _fleetFailed;
    private AdminDeviceAccounts _accounts = new();
    private readonly Dictionary<string, AccountDevices> _accountDevices = new(StringComparer.Ordinal);
    private JsonElement _summary;
    // Account pages are read by one run at a time: a refresh of the pages on show, or the next page.
    private readonly SemaphoreSlim _accountsGate = new(1, 1);
    private int _accountsRefreshes;
    private Button? _moreAccounts;
    private bool _fleetStale;
    private bool MoreAccountsIdle => !_accountsLoading && _accountsRefreshes == 0;

    private bool UsesAccounts => _accountsOffered && !_accountsFailed;
    private bool ByAccount => UsesAccounts && !HasAnyFilter && _groupBy == "user";

    private void ClearAccounts()
    {
        _accountsOffered = _accountsFailed = _accountsLoading = _accountsPageFailed = _fleetLoaded = _fleetLoading = _fleetFailed = false;
        _accounts = new(); _accountDevices.Clear(); _summary = default;
        _accountsStale = false; _moreAccounts = null; _fleetStale = false;
    }

    /// <summary>The counts around the list cover every device, so they do not change as you filter.</summary>
    private AdminDeviceFleet Stats => _summary.ValueKind == JsonValueKind.Object && (ByAccount || !_fleetLoaded)
        ? AdminDevicePresentation.Fleet(_summary) : AdminDevicePresentation.Fleet(_fleet, AnomalyKeys, DateTimeOffset.UtcNow);
    /// <summary>Facet counts follow the device scope but not the facet filters: "what would I get inside this scope".</summary>
    private AdminDeviceFleet Facets => _overridesOnly && _fleetLoaded ? AdminDevicePresentation.Fleet(Scoped.ToArray(), AnomalyKeys, DateTimeOffset.UtcNow) : Stats;
    private HashSet<string> AnomalyKeys => _anomalies.Keys.ToHashSet(StringComparer.Ordinal);

    /// <summary>One page of accounts: the first (with the counts) when <paramref name="cursor"/> is null. A failed read leaves no page error.</summary>
    private async Task<AccountsPage> ReadAccountsPageAsync(string? cursor, CancellationToken token)
    {
        var read = await Session.ReadAsync("accounts", async lease =>
        {
            try { return new AccountsPage(await _api.DeviceAccountsAsync(lease, cursor, token), false); }
            catch (Exception) when (token.IsCancellationRequested || !lease.IsCurrent) { return new AccountsPage(null, false); }
            // The transport has its own deadline. A timeout on a current read is a failure, not supersession.
            catch (Exception error)
            {
                LocalLog.AppendLine("settings_error.txt", $"Device accounts read failed: {error.GetType().Name}");
                return new AccountsPage(null, true);
            }
        });
        // No answer at all: the page was left, or a newer read took this one's place. Neither is a failure.
        return read ?? new(null, false);
    }

    /// <summary>
    /// The pages on show again, replacing them only when every one was read. It waits for a next page already on its way, and no further
    /// page is asked for until it is done (official AdminDevices holds load-more while the list refetches).
    /// </summary>
    private async Task<bool> ReadAccountsAsync(MonitorAuthorityLease? owner, CancellationToken token = default)
    {
        _accountsRefreshes++;
        if (_moreAccounts != null) _moreAccounts.IsEnabled = false;
        try
        {
            await _accountsGate.WaitAsync(token);
            try
            {
                var accounts = new AdminDeviceAccounts(); JsonElement summary = default;
                do
                {
                    if (!Session.IsCurrent(owner)) return false;
                    var read = await ReadAccountsPageAsync(accounts.NextCursor, token);
                    if (!Session.IsCurrent(owner) || token.IsCancellationRequested || read.Page is not { } page || !accounts.TryAppend(page)) return false;
                    if (accounts.Pages == 1 && page.Summary is { } counts) summary = counts;
                }
                while (accounts.NextCursor != null && !accounts.Truncated && accounts.Pages < _accounts.Pages);
                _accounts = accounts; _summary = summary; _accountsPageFailed = _accountsStale = false;
                return true;
            }
            finally { _accountsGate.Release(); }
        }
        finally
        {
            _accountsRefreshes--;
            if (_moreAccounts != null) _moreAccounts.IsEnabled = MoreAccountsIdle;
        }
    }

    private async Task LoadMoreAccountsAsync()
    {
        if (!MoreAccountsIdle || _accountsStale || _accounts.Truncated || _accounts.NextCursor is not { } cursor) return;
        var owner = Session.Owner; _accountsLoading = true; _accountsPageFailed = false;
        if (_moreAccounts != null) _moreAccounts.IsEnabled = false;
        await _accountsGate.WaitAsync();
        try
        {
            var read = await ReadAccountsPageAsync(cursor, default);
            if (!Session.IsCurrent(owner)) return;
            _accountsLoading = false;
            _accountsPageFailed = read.Failed || read.Page is { } page && !_accounts.TryAppend(page);
        }
        finally { _accountsGate.Release(); }
        RenderList();
    }

    private async Task LoadAccountDevicesAsync(string userId, bool again = false, CancellationToken token = default, bool render = true)
    {
        if (!again && _accountDevices.ContainsKey(userId)) return;
        var owner = Session.Owner;
        // Keep the last good rows. The entry also identifies this read if it is superseded or dropped.
        var pending = new AccountDevices(_accountDevices.GetValueOrDefault(userId)?.Rows, false);
        _accountDevices[userId] = pending;
        var read = await Session.ReadAsync("account:" + userId, async lease =>
        {
            try { return new AccountDevices(await _api.UserDevicesAsync(lease, userId, token), false); }
            catch (Exception) when (token.IsCancellationRequested || !lease.IsCurrent) { return new AccountDevices(null, false); }
            catch (AdminResourceTooManyException) { return new AccountDevices(null, true, TooMany: true); }
            catch (Exception) { return new AccountDevices(null, true); }
        });
        if (!Session.IsCurrent(owner) || !ReferenceEquals(_accountDevices.GetValueOrDefault(userId), pending)) return;
        if (token.IsCancellationRequested || read is { Rows: null, Failed: false })
        {
            if (pending.Rows == null)
            {
                _accountDevices.Remove(userId);
                if (render && ByAccount) RenderList();
            }
            return;
        }
        if (read?.Rows is { } rows)
        {
            var account = _accounts.Rows.FirstOrDefault(row => row.Text("user_id") == userId);
            _accountDevices[userId] = new(AdminDevicePresentation.OwnedBy(rows, userId, account.Text("username"), account.Text("email")), false);
        }
        else if (pending.Rows == null) _accountDevices[userId] = read ?? new(null, true);
        if (render && ByAccount) RenderList();
        // The open device's flag may only be known now. Nothing is redrawn under a write, an editor or a drag.
        if (pending.Rows == null && _device.ValueKind == JsonValueKind.Object && _device.Text("user_id") == userId && DeviceAnomaly != null &&
            !Session.Busy && !Session.NeedsReview && !_subtitleBusy && !HasSliderGesture(_rowsHost)) RenderDetailBody();
    }

    /// <summary>Every device, loaded once when a filter, a search or another grouping first needs it.</summary>
    private async Task EnsureFleetAsync()
    {
        if (_fleetLoaded || _fleetLoading) return;
        var owner = Session.Owner; _fleetLoading = true;
        IReadOnlyList<JsonElement>? fleet;
        // A change that arrives while the list is on its way makes it read once more.
        do
        {
            _fleetStale = false;
            fleet = await Session.ReadAsync("fleet", lease => _api.ListAllDevicesAsync(lease));
            if (!Session.IsCurrent(owner)) return;
        }
        while (_fleetStale && fleet != null);
        _fleetLoading = false;
        if (fleet == null) { if (!_fleetLoaded) { _fleetFailed = true; RenderList(); } return; }
        SetFleet(fleet);
        // The open device is now judged against every device.
        if (_device.ValueKind == JsonValueKind.Object && !Session.Busy && !Session.NeedsReview && !_subtitleBusy && !HasSliderGesture(_rowsHost)) RenderDetailBody();
    }

    private void SetFleet(IReadOnlyList<JsonElement> fleet)
    {
        _fleet = fleet; _anomalies = AdminDevicePresentation.Anomalies(fleet, DateTimeOffset.UtcNow); _fleetLoaded = true; _fleetLoading = _fleetFailed = false;
        RenderPulse(); RenderFilters(); RenderList();
    }

    /// <summary>An account whose devices are on screen: its group is open in the account list, or it holds the open device.</summary>
    private bool AccountShown(string userId) =>
        userId == ActiveUser && ActiveDevice != null || ByAccount && _groupState.TryGetValue("u:" + userId, out var group) && group.Open;

    /// <summary>
    /// After a write or a device-settings event, what is on screen is read again: the account pages, the open accounts' devices, and the
    /// full list while a filter, a search or a grouping shows it. Everything else is dropped and read when next needed.
    /// </summary>
    private async Task RefreshListAsync(MonitorAuthorityLease? owner, CancellationToken token)
    {
        if (UsesAccounts)
        {
            var refreshed = await ReadAccountsAsync(owner, token);
            if (token.IsCancellationRequested || !Session.IsCurrent(owner)) return;
            if (!refreshed)
            {
                // Keep the previous snapshot together, including its medians and open groups.
                _accountsStale = true;
                RenderList();
                return;
            }
            var shown = _accountDevices.Keys.Where(AccountShown).ToArray();
            foreach (var userId in _accountDevices.Keys.Except(shown).ToArray()) _accountDevices.Remove(userId);
            await Task.WhenAll(shown.Select(userId => LoadAccountDevicesAsync(userId, again: true, token, render: false)));
            if (!Session.IsCurrent(owner)) return;
            if (token.IsCancellationRequested)
            {
                // A refresh may have superseded a group's first read. Restart any still-open placeholders.
                if (ByAccount) { RenderPulse(); RenderFilters(); RenderList(); }
                return;
            }
            if (_fleetLoading) _fleetStale = true;
            var fleetShown = _fleetLoaded && !ByAccount;
            if (!fleetShown)
            {
                _fleetLoaded = _fleetFailed = false; _fleet = []; _anomalies = new Dictionary<string, AdminDeviceAnomaly>();
                RenderPulse(); RenderFilters(); RenderList(); return;
            }
        }
        var fleet = await Session.ReadAsync("fleet", lease => _api.ListAllDevicesAsync(lease, token));
        if (!token.IsCancellationRequested && Session.IsCurrent(owner) && fleet != null) SetFleet(fleet);
    }

    // ---------- the account groups ----------
    private void RenderAccounts()
    {
        var total = Stats.Devices;
        _moreAccounts = null;
        _list.Children.Add(ListHead(D("list.count", ("count", total), ("count_text", total))));
        if (total == 0) { _list.Children.Add(EmptyList(hasDevices: false)); return; }
        var medians = AdminDevicePresentation.Medians(_summary);
        var only = Stats.Users == 1;
        foreach (var account in _accounts.Rows)
        {
            var userId = account.Text("user_id"); var key = "u:" + userId;
            var open = GroupOpen(key, only || userId == ActiveUser && ActiveDevice != null);
            _list.Children.Add(GroupHeader(key, AccountLabel(account), userId, account.Number("flagged_count"), account.Number("device_count"),
                account.Number("profile_count"), account.Number("override_count"), open));
            if (!open) continue;
            var state = _accountDevices.GetValueOrDefault(userId);
            if (state?.Rows is { } devices)
            {
                var anomalies = AdminDevicePresentation.Anomalies(devices, DateTimeOffset.UtcNow, medians);
                foreach (var device in devices) _list.Children.Add(DeviceRow(device, anomalies.ContainsKey(AdminDevicePresentation.DeviceKey(device))));
            }
            else if (state?.TooMany == true)
                _list.Children.Add(Text(T("admin.native.userResources.accountDevicesTooMany"), 12, true));
            else if (state?.Failed == true)
                _list.Children.Add(Problem(T("web.admin.users.detail.activity.devices.failed"), "DeviceGroupRetry_" + userId,
                    () => { _accountDevices.Remove(userId); RenderList(); }));
            else
            {
                for (var index = 0; index < Math.Min(account.Number("device_count"), 5); index++) _list.Children.Add(RowSkeleton());
                DispatcherQueue.TryEnqueue(() => _ = LoadAccountDevicesAsync(userId));
            }
        }
        if (_accountsStale) return;
        if (_accounts.Truncated) _list.Children.Add(Text(T("admin.native.userResources.accountsTruncated"), 12, true));
        else if (_accountsPageFailed) _list.Children.Add(Problem(T("web.admin.users.list.loadFailed"), "DeviceAccountsRetry", () => _ = LoadMoreAccountsAsync()));
        else if (_accounts.NextCursor != null)
        {
            // Official LoadMoreOnScroll: the next page is read when the end of the list comes into view. The button also answers the keyboard.
            var more = Button(T("admin.native.userResources.showMoreUsers"), "DeviceMoreAccounts", () => _ = LoadMoreAccountsAsync());
            more.HorizontalAlignment = HorizontalAlignment.Center; more.IsEnabled = MoreAccountsIdle; _moreAccounts = more;
            more.EffectiveViewportChanged += (sender, args) => { if (more == _moreAccounts && !_accountsPageFailed && args.BringIntoViewDistanceY < 1 && args.EffectiveViewport.Height > 0) _ = LoadMoreAccountsAsync(); };
            _list.Children.Add(more);
        }
    }

    private static string AccountLabel(JsonElement account) => account.Text("username") is { Length: > 0 } name ? name
        : account.Text("email") is { Length: > 0 } email ? email : D("group.userFallback", ("id", account.Text("user_id")));

    private static FrameworkElement RowSkeleton() => new Border { Height = 44, Margin = new(6, 2, 6, 2), CornerRadius = new(6), Background = LogsNativeUi.Tint("MutedBrush", .6), Opacity = .7 };

    private static FrameworkElement Problem(string message, string retryId, Action retry)
    {
        var row = new Grid { ColumnSpacing = 8, Margin = new(12, 6, 12, 6) };
        row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) }); row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var text = Text(message, 12, true); text.VerticalAlignment = VerticalAlignment.Center; row.Children.Add(text);
        var button = Button(T("common.retry"), retryId, retry); Grid.SetColumn(button, 1); row.Children.Add(button);
        return row;
    }
}
