using System.Text.Json;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Models.Settings;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Core.Api;

public sealed partial class AdminUserResourcesApi
{
    private const string Devices = "/api/v2/admin/devices";
    private const int MaxDeviceRows = 10_000;
    public Task<JsonElement> DeviceCapabilitiesAsync(MonitorAuthorityLease owner, CancellationToken ct = default) => ReadAsync(owner, Devices + "/capabilities", ct);
    /// <summary>The whole fleet, a bounded number of pages, as the official list reads it; a larger fleet is refused with the official message.</summary>
    public Task<IReadOnlyList<JsonElement>> ListAllDevicesAsync(MonitorAuthorityLease owner, CancellationToken ct = default) =>
        ConfigurationAsync(owner, cursor => ListDevicesAsync(owner, cursor, ct), maxPages: 100, maxRows: MaxDeviceRows, tooManyMessage: Services.Admin.AdminUserResourceText.T("web.admin.errors.devicesTooMany"));
    public Task<AdminResourcePage> ListDevicesAsync(MonitorAuthorityLease owner, string? cursor = null, CancellationToken ct = default) =>
        PageAsync(owner, Devices, cursor, row => NumericId(row.Text("user_id")) + "/" + row.Text("device_id"), ct);
    /// <summary>Official listAdminDeviceAccounts (#6730): 100 accounts a page, by name. Only a server whose capabilities name `accounts` has it.</summary>
    public async Task<AdminDeviceAccountsPage> DeviceAccountsAsync(MonitorAuthorityLease owner, string? cursor = null, CancellationToken ct = default)
    {
        var path = AdminPaging.WithPage(Devices + "/accounts", PageSize, cursor) + (cursor == null ? "&summary=true" : "");
        var body = await ReadAsync(owner, path, ct).ConfigureAwait(false);
        if (body.Member("items") is not { ValueKind: JsonValueKind.Array } items || body.Member("page") is not { ValueKind: JsonValueKind.Object } page ||
            page.Member("has_more")?.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new InvalidDataException("Invalid resource page.");
        var rows = items.EnumerateArray().ToArray();
        if (rows.Length > PageSize || rows.Select(row => NumericId(row.Text("user_id"))).Distinct(StringComparer.Ordinal).Count() != rows.Length)
            throw new InvalidDataException("Invalid or duplicate resource identity.");
        var next = page.Text("next_cursor");
        if (page.Flag("has_more") ? rows.Length == 0 || !AdminPaging.IsValidCursor(next) || next == cursor : next.Length > 0) throw new InvalidDataException("Invalid resource continuation.");
        var summary = body.Member("summary") is { ValueKind: JsonValueKind.Object } counts ? counts : (JsonElement?)null;
        if (cursor == null && summary == null) throw new InvalidDataException("The device counts are missing.");
        owner.ThrowIfRetired();
        return new(Array.AsReadOnly(rows), page.Flag("has_more") ? next : null, summary);
    }
    /// <summary>One account's devices, newest activity first. The collection is not paginated.</summary>
    public async Task<IReadOnlyList<JsonElement>> UserDevicesAsync(MonitorAuthorityLease owner, string userId, CancellationToken ct = default)
    {
        JsonElement body;
        try { body = await ReadAsync(owner, Users + "/" + NumericId(userId) + "/devices", ct).ConfigureAwait(false); }
        catch (InvalidDataException) when (owner.IsCurrent && !ct.IsCancellationRequested)
        {
            // The unpaged response can exceed the transport byte bound. Keep that bound and use the paged fleet instead.
            var fleet = await ListAllDevicesAsync(owner, ct).ConfigureAwait(false);
            return fleet.Where(row => row.Text("user_id") == userId).ToArray();
        }
        if (body.Member("items") is { ValueKind: JsonValueKind.Array } items && items.GetArrayLength() > MaxDeviceRows)
            throw new AdminResourceTooManyException(AdminUserResourceText.T("admin.native.userResources.accountDevicesTooMany"));
        var page = ParsePage(owner, body, null, row => row.Text("device_id"), 0, MaxDeviceRows);
        if (page.NextCursor != null) throw new InvalidDataException("Incomplete account device list.");
        return page.Items;
    }
    public async Task<JsonElement> GetDeviceAsync(MonitorAuthorityLease owner, string userId, string deviceId, CancellationToken ct = default)
    {
        var body = await ReadAsync(owner, DevicePath(userId, deviceId), ct).ConfigureAwait(false);
        if (body.Text("user_id") != userId || body.Text("device_id") != deviceId || body.Member("profiles")?.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Device identity changed.");
        return body;
    }
    public Task ResetLearnedLimitAsync(MonitorAuthorityLease owner, string userId, string deviceId, string connectionId, CancellationToken ct = default) =>
        SendAsync(owner, HttpMethod.Delete, DevicePath(userId, deviceId) + "/connections/" + Segment(connectionId) + "/learned-limit", ct: ct);
    public Task<AdminResourcePage> ListAccountValuesAsync(MonitorAuthorityLease owner, string userId, string? cursor = null, CancellationToken ct = default) =>
        PageAsync(owner, Users + "/" + NumericId(userId) + "/settings/values", cursor, SettingIdentity, ct);
    public async Task<AdminDeviceValues> GetDeviceValuesAsync(MonitorAuthorityLease owner, string userId, CancellationToken ct = default)
    {
        int? revision = null;
        var items = await ConfigurationAsync(owner, async cursor =>
        {
            var page = await ListAccountValuesAsync(owner, userId, cursor, ct).ConfigureAwait(false);
            if (page.Revision == null || revision != null && page.Revision != revision) throw new InvalidDataException("Setting contract revision changed during paging.");
            revision = page.Revision; return page;
        }).ConfigureAwait(false);
        return new(items, revision!.Value);
    }
    public async Task<JsonElement> SetDeviceSettingAsync(MonitorAuthorityLease owner, string userId, string profileId, string deviceId, string key, JsonElement value, CancellationToken ct = default)
    {
        var path = SettingPath(userId, profileId, deviceId, key);
        if (value.ValueKind == JsonValueKind.Undefined || value.GetRawText().Length > 64 * 1024) throw new ArgumentException("Invalid setting value.");
        var response = await SendAsync(owner, HttpMethod.Put, path, new { value }, ct: ct).ConfigureAwait(false);
        try
        {
            if (response.Body.Text("key") != key || response.Body.Text("scope") != "profile_device" || response.Body.Text("profile_id") != profileId || response.Body.Text("device_id") != deviceId ||
                response.Body.Member("value") is not { } stored || (key is "playback.subtitle_appearance" or "playback.subtitle_brightness" && stored.ValueKind != JsonValueKind.Object))
                throw new AdminResourceOutcomeUnknownException();
            if (key == "playback.subtitle_appearance") _ = SubtitleAppearance.ParseStored(stored);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            throw new AdminResourceOutcomeUnknownException();
        }
        return response.Body;
    }
    public async Task DeleteDeviceSettingAsync(MonitorAuthorityLease owner, string userId, string profileId, string deviceId, string key, CancellationToken ct = default)
    {
        try { await SendAsync(owner, HttpMethod.Delete, SettingPath(userId, profileId, deviceId, key), ct: ct).ConfigureAwait(false); }
        catch (ApiException error) when (error.StatusCode == 404)
        {
            // A route-level 404 is indistinguishable from a missing override. Confirm absence before changing the cache.
            var companion = AdminDevicePresentation.IntroSkipCompanion(key);
            AdminDeviceValues values;
            try { values = await GetDeviceValuesAsync(owner, userId, ct).ConfigureAwait(false); }
            catch (Exception) when (owner.IsCurrent && !ct.IsCancellationRequested) { throw new AdminResourceOutcomeUnknownException(); }
            if (values.Items.Any(row => AdminDevicePresentation.MatchesOverride(row, profileId, deviceId) &&
                (row.Text("key") == key || row.Text("key") == companion))) throw;
        }
    }
    /// <summary>Reset snapshot rows until the first failure. A confirmed intro reset clears both aliases and invokes the callback once.</summary>
    public async Task<AdminDeviceResetResult> ResetDeviceProfileAsync(MonitorAuthorityLease owner, string userId, string profileId, string deviceId, IReadOnlyList<string> keys,
        CancellationToken ct = default, Action<string>? confirmedDelete = null)
    {
        if (keys.Count > 200 || keys.Distinct(StringComparer.Ordinal).Count() != keys.Count) throw new ArgumentException("Invalid override set.");
        var completed = 0;
        foreach (var key in AdminDevicePresentation.OverrideResetKeys(keys))
        {
            owner.ThrowIfRetired();
            try { await DeleteDeviceSettingAsync(owner, userId, profileId, deviceId, key, ct).ConfigureAwait(confirmedDelete != null); }
            catch (AdminResourceOutcomeUnknownException) { return new(completed, true); }
            catch (ApiException error) { return new(completed, false, error.StatusCode); }
            completed++;
            confirmedDelete?.Invoke(key);
        }
        return new(completed, false);
    }
    private static string DevicePath(string userId, string deviceId) => Devices + "/" + NumericId(userId) + "/" + Segment(deviceId);
    private static string SettingPath(string userId, string profileId, string deviceId, string key) => Users + "/" + NumericId(userId) + "/settings/values/" + Segment(key, 128) +
        "?scope=profile_device&profile_id=" + Segment(profileId) + "&device_id=" + Segment(deviceId, 128);
    private static string SettingIdentity(JsonElement row)
    {
        if (row.Text("key").Length == 0 || row.Text("scope").Length == 0) throw new InvalidDataException("Invalid setting identity.");
        return JsonSerializer.Serialize(new[] { row.Text("key"), row.Text("scope"), row.Text("profile_id"), row.Text("client_family"), row.Text("device_id"), row.Text("library_id"), row.Text("series_id") });
    }
}
