using System.Text.Json;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Core.Models.Admin;

/// <summary>A canonical editor, bound to the exact authority and resource path that read its validator.</summary>
public sealed record AdminResourceDocument(JsonElement Value, string? ETag, string Path, long Epoch, string AccountId)
{
    internal AdminMonitorAuthority? Authority { get; init; }
    public bool CanWrite => AdminValidators.IsStrong(ETag);
    public void RequireOwner(MonitorAuthorityLease lease, string path)
    {
        lease.ThrowIfRetired();
        if (!ReferenceEquals(Authority, lease.Owner) || lease.Epoch != Epoch || lease.AccountId != AccountId || Path != path) throw new MonitorAuthorityRetiredException();
        AdminValidators.RequireStrong(ETag);
    }
    public override string ToString() => nameof(AdminResourceDocument);
}

/// <summary>Only the fields needed to find and review a group member.</summary>
public sealed record AdminGroupAccount(string Id, string Username, string Email, string GroupId, string? Requests)
{
    public bool Matches(string query) => query.Length == 0 ||
        Username.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
        Email.Contains(query, StringComparison.CurrentCultureIgnoreCase);
}

public sealed record AdminImportAccount(string Id, string Username)
{
    public override string ToString() => Username;
}

public sealed record AdminResourcePage(IReadOnlyList<JsonElement> Items, string? NextCursor, int? Revision = null);
/// <summary>One page of the accounts that have devices; the first carries the counts over every device.</summary>
public sealed record AdminDeviceAccountsPage(IReadOnlyList<JsonElement> Items, string? NextCursor, JsonElement? Summary);

/// <summary>Account pages retained for display. A refresh builds a new list before replacing the visible one.</summary>
public sealed class AdminDeviceAccounts
{
    public const int MaxPages = 100, MaxRows = 10_000;
    private readonly List<JsonElement> _rows = [];
    private readonly HashSet<string> _users = new(StringComparer.Ordinal), _cursors = new(StringComparer.Ordinal);
    public IReadOnlyList<JsonElement> Rows => _rows;
    public int Pages { get; private set; }
    public string? NextCursor { get; private set; }
    public bool Truncated => NextCursor != null && (Pages >= MaxPages || _rows.Count >= MaxRows);

    public bool TryAppend(AdminDeviceAccountsPage page)
    {
        if (Truncated || Pages > 0 && NextCursor == null || _rows.Count + page.Items.Count > MaxRows ||
            page.NextCursor is { } next && (page.Items.Count == 0 || _cursors.Contains(next))) return false;
        // The cursor follows the current name, so a rename can move a known account onto a later page.
        foreach (var row in page.Items)
            if (_users.Add(row.Text("user_id"))) _rows.Add(row);
        Pages++;
        NextCursor = page.NextCursor;
        if (NextCursor != null) _cursors.Add(NextCursor);
        return true;
    }
}

public sealed record AdminDeviceValues(IReadOnlyList<JsonElement> Items, int Revision);
public sealed record AdminImportReceipt(JsonElement Value, string Location, TimeSpan RetryAfter);
public sealed record AdminDeviceResetResult(int Completed, bool OutcomeUnknown, int? FailureStatus = null);

/// <summary>Safe scalar access for the bounded wire projections. Objects and arrays never become display strings.</summary>
public static class AdminResourceJson
{
    public static string Text(this JsonElement value, string key, string fallback = "") =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var child) && child.ValueKind == JsonValueKind.String ? child.GetString() ?? fallback : fallback;
    public static bool Flag(this JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var child) && child.ValueKind == JsonValueKind.True;
    public static int Number(this JsonElement value, string key, int fallback = 0) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var child) && child.TryGetInt32Safe(out var result) ? result : fallback;
    private static bool TryGetInt32Safe(this JsonElement value, out int result)
    {
        result = 0; return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out result);
    }
    public static IReadOnlyList<JsonElement> Rows(this JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var child) && child.ValueKind == JsonValueKind.Array ? child.EnumerateArray().ToArray() : [];
    public static JsonElement? Member(this JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var child) ? child : null;
}
