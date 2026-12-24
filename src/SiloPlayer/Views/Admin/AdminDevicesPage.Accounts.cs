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
    private sealed record AccountDevices(IReadOnlyList<JsonElement>? Rows, bool Failed);

    private bool _accountsOffered, _accountsFailed, _accountsLoading, _accountsPageFailed;
    private bool _fleetLoaded, _fleetLoading, _fleetFailed;
    private readonly List<JsonElement> _accounts = [];
    private readonly HashSet<string> _accountCursors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AccountDevices> _accountDevices = new(StringComparer.Ordinal);
    private string? _accountsNext;
    private JsonElement _summary;

    private bool UsesAccounts => _accountsOffered && !_accountsFailed;
    private bool ByAccount => UsesAccounts && !HasAnyFilter && _groupBy == "user";

    private void ClearAccounts()
    {
        _accountsOffered = _accountsFailed = _accountsLoading = _accountsPageFailed = _fleetLoaded = _fleetLoading = _fleetFailed = false;
        _accounts.Clear(); _accountCursors.Clear(); _accountDevices.Clear(); _accountsNext = null; _summary = default;
    }

    /// <summary>The counts around the list cover every device, so they do not change as you filter.</summary>
    private AdminDeviceFleet Stats => _summary.ValueKind == JsonValueKind.Object && (ByAccount || !_fleetLoaded)
        ? AdminDevicePresentation.Fleet(_summary) : AdminDevicePresentation.Fleet(_fleet, AnomalyKeys, DateTimeOffset.UtcNow);
    /// <summary>Facet counts follow the device scope but not the facet filters: "what would I get inside this scope".</summary>
    private AdminDeviceFleet Facets => _overridesOnly && _fleetLoaded ? AdminDevicePresentation.Fleet(Scoped.ToArray(), AnomalyKeys, DateTimeOffset.UtcNow) : Stats;
    private HashSet<string> AnomalyKeys => _anomalies.Keys.ToHashSet(StringComparer.Ordinal);

    /// <summary>One page of accounts: the first (with the counts) when <paramref name="cursor"/> is null. A failed read answers null and leaves no page error.</summary>
    private async Task<AdminDeviceAccountsPage?> ReadAccountsPageAsync(string? cursor)
    {
        return await Session.ReadAsync("accounts", async lease =>
        {
            try { return await _api.DeviceAccountsAsync(lease, cursor); }
            catch (Exception error) when (error is not OperationCanceledException) { LocalLog.AppendLine("settings_error.txt", $"Device accounts read failed: {error.GetType().Name}"); return null; }
        });
    }

    /// <summary>The first <paramref name="pages"/> pages again, replacing what is shown only when every one of them was read.</summary>
    private async Task<bool> ReadAccountsAsync(MonitorAuthorityLease? owner, int pages = 1)
    {
        var rows = new List<JsonElement>(); var cursors = new HashSet<string>(StringComparer.Ordinal); string? cursor = null; JsonElement summary = default;
        for (var page = 0; page < pages; page++)
        {
            var read = await ReadAccountsPageAsync(cursor);
            if (!Session.IsCurrent(owner) || read == null) return false;
            if (read.Summary is { } counts) summary = counts;
            rows.AddRange(read.Items);
            // A cursor the list already visited would loop; stop there.
            cursor = read.NextCursor is { } next && cursors.Add(next) ? next : null;
            if (cursor == null) break;
        }
        _accounts.Clear(); _accounts.AddRange(rows.DistinctBy(row => row.Text("user_id"))); _summary = summary;
        _accountCursors.Clear(); _accountCursors.UnionWith(cursors); _accountsNext = cursor; _accountsPageFailed = false;
        return true;
    }

    private async Task LoadMoreAccountsAsync()
    {
        if (_accountsLoading || _accountsNext is not { } cursor) return;
        var owner = Session.Owner; _accountsLoading = true; _accountsPageFailed = false;
        var read = await ReadAccountsPageAsync(cursor);
        _accountsLoading = false;
        if (!Session.IsCurrent(owner)) return;
        if (read == null) _accountsPageFailed = true;
        else
        {
            var known = _accounts.Select(row => row.Text("user_id")).ToHashSet(StringComparer.Ordinal);
            _accounts.AddRange(read.Items.Where(row => known.Add(row.Text("user_id"))));
            _accountsNext = read.NextCursor is { } next && _accountCursors.Add(next) ? next : null;
        }
        RenderList();
    }

    private async Task LoadAccountDevicesAsync(string userId, bool again = false)
    {
        if (!again && _accountDevices.TryGetValue(userId, out var state) && !state.Failed) return;
        var owner = Session.Owner;
        // A re-read keeps the rows on screen until the new ones are here.
        var first = _accountDevices.GetValueOrDefault(userId)?.Rows == null;
        if (first) _accountDevices[userId] = new(null, false);
        var read = await Session.ReadAsync("account:" + userId, async lease =>
        {
            try { return new AccountDevices(await _api.UserDevicesAsync(lease, userId), false); }
            catch (Exception error) when (error is not OperationCanceledException) { return new AccountDevices(null, true); }
        });
        if (!Session.IsCurrent(owner) || read == null) return;
        var account = _accounts.FirstOrDefault(row => row.Text("user_id") == userId);
        _accountDevices[userId] = read.Rows == null ? read
            : new(AdminDevicePresentation.OwnedBy(read.Rows, userId, account.Text("username"), account.Text("email")), false);
        if (ByAccount) RenderList();
        // The open device's flag may only be known now. Nothing is redrawn under a write, an editor or a drag.
        if (first && _device.ValueKind == JsonValueKind.Object && _device.Text("user_id") == userId && DeviceAnomaly != null &&
            !Session.Busy && !Session.NeedsReview && !_subtitleBusy && !HasSliderGesture(_rowsHost)) RenderDetailBody();
    }

    /// <summary>Every device, loaded once when a filter, a search or another grouping first needs it.</summary>
    private async Task EnsureFleetAsync()
    {
        if (_fleetLoaded || _fleetLoading) return;
        var owner = Session.Owner; _fleetLoading = true;
        var fleet = await Session.ReadAsync("fleet", lease => _api.ListAllDevicesAsync(lease));
        if (!Session.IsCurrent(owner)) return;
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

    /// <summary>After a write or a device-settings event, everything the list shows is read again: the accounts and their open devices, and the full list once it is loaded.</summary>
    private async Task RefreshListAsync(MonitorAuthorityLease? owner, CancellationToken token)
    {
        if (UsesAccounts)
        {
            var pages = Math.Max(1, (_accounts.Count + AdminUserResourcesApi.PageSize - 1) / AdminUserResourcesApi.PageSize);
            if (await ReadAccountsAsync(owner, pages) && !token.IsCancellationRequested) { RenderPulse(); RenderFilters(); RenderList(); }
            foreach (var userId in _accountDevices.Keys.ToArray())
            {
                if (token.IsCancellationRequested || !Session.IsCurrent(owner)) return;
                await LoadAccountDevicesAsync(userId, again: true);
            }
            if (!_fleetLoaded) return;
        }
        var fleet = await Session.ReadAsync("fleet", lease => _api.ListAllDevicesAsync(lease, token));
        if (!token.IsCancellationRequested && Session.IsCurrent(owner) && fleet != null) SetFleet(fleet);
    }

    // ---------- the account groups ----------
    private void RenderAccounts()
    {
        var total = Stats.Devices;
        _list.Children.Add(ListHead(D("list.count", ("count", total), ("count_text", total))));
        if (total == 0) { _list.Children.Add(EmptyList(hasDevices: false)); return; }
        var medians = AdminDevicePresentation.Medians(_summary);
        var only = Stats.Users == 1;
        foreach (var account in _accounts)
        {
            var userId = account.Text("user_id"); var key = "u:" + userId;
            var open = _groupOpen.TryGetValue(key, out var chosen) ? chosen : only || userId == ActiveUser && ActiveDevice != null;
            _list.Children.Add(GroupHeader(key, AccountLabel(account), userId, account.Number("flagged_count"), account.Number("device_count"),
                account.Number("profile_count"), account.Number("override_count"), open));
            if (!open) continue;
            var state = _accountDevices.GetValueOrDefault(userId);
            if (state?.Rows is { } devices)
            {
                var anomalies = AdminDevicePresentation.Anomalies(devices, DateTimeOffset.UtcNow, medians);
                foreach (var device in devices) _list.Children.Add(DeviceRow(device, anomalies.ContainsKey(AdminDevicePresentation.DeviceKey(device))));
            }
            else if (state?.Failed == true)
                _list.Children.Add(Problem(T("web.admin.users.detail.activity.devices.failed"), "DeviceGroupRetry_" + userId,
                    () => { _accountDevices.Remove(userId); RenderList(); }));
            else
            {
                for (var index = 0; index < Math.Min(account.Number("device_count"), 5); index++) _list.Children.Add(RowSkeleton());
                DispatcherQueue.TryEnqueue(() => _ = LoadAccountDevicesAsync(userId));
            }
        }
        if (_accountsPageFailed) _list.Children.Add(Problem(T("web.admin.users.list.loadFailed"), "DeviceAccountsRetry", () => _ = LoadMoreAccountsAsync()));
        else if (_accountsNext != null)
        {
            // Official LoadMoreOnScroll: the next page is read when the end of the list comes into view. The button also answers the keyboard.
            var more = Button(T("admin.native.userResources.showMoreUsers"), "DeviceMoreAccounts", () => _ = LoadMoreAccountsAsync());
            more.HorizontalAlignment = HorizontalAlignment.Center; more.IsEnabled = !_accountsLoading;
            more.EffectiveViewportChanged += (sender, args) => { if (args.BringIntoViewDistanceY < 1 && args.EffectiveViewport.Height > 0) _ = LoadMoreAccountsAsync(); };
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
