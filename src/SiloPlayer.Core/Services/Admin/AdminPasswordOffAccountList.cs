using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>One group's live pages for a single opening of the password sign-in confirmation.</summary>
public sealed class AdminPasswordOffAccountList
{
    private readonly Func<string?, CancellationToken, Task<AdminPasswordOffAccounts>> _read;
    private readonly HashSet<string> _cursors = new(StringComparer.Ordinal);
    private readonly HashSet<string> _ids = new(StringComparer.Ordinal);
    private readonly List<AdminPasswordOffAccount> _items = [];
    private string? _cursor;

    internal AdminPasswordOffAccountList(AdminPasswordOffGroup group, Func<string?, CancellationToken, Task<AdminPasswordOffAccounts>> read)
    {
        Group = group;
        _read = read;
        Items = _items.AsReadOnly();
    }

    public AdminPasswordOffGroup Group { get; }
    public IReadOnlyList<AdminPasswordOffAccount> Items { get; }
    public int? Total { get; private set; }
    public int BlockingCount { get; private set; }
    public bool HasMore => _cursor != null;
    public bool Loading { get; private set; }
    public bool Failed { get; private set; }

    public async Task LoadNextAsync(CancellationToken ct = default)
    {
        if (Loading || (Total.HasValue && !HasMore)) return;
        Loading = true;
        Failed = false;
        try
        {
            var page = await _read(_cursor, ct);
            ct.ThrowIfCancellationRequested();
            var cursor = page.Page!.NextCursor;
            if (cursor != null && !_cursors.Add(cursor)) throw new AdminAccessException("invalid_response");
            foreach (var account in page.Items)
                if (_ids.Add(account.Id)) _items.Add(account);
            var totals = page.Totals!;
            BlockingCount = totals.Blocking;
            Total = Group switch { AdminPasswordOffGroup.EmailMatch => totals.EmailMatch,
                AdminPasswordOffGroup.Blocking => totals.Blocking, _ => totals.AdminLink };
            _cursor = cursor;
        }
        catch (AdminAccessException) { Failed = true; }
        finally { Loading = false; }
    }
}
