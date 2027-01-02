using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using Text = SiloPlayer.Core.Services.Admin.AdminTvCollectionsText;

namespace SiloPlayer.Core.Services.Admin;

// "Profile permissions" (WebUI CollectionGrantsPanel): the profiles that hold the collection, by account, and every account to grant more. Nothing is
// written until the page saves. "Who has access" (WebUI TvWhoCanWatch) is read here too.
public sealed partial class AdminTvCollectionEditorController
{
    private readonly AdminTvCollectionRead _readingGrants = new();
    private readonly AdminTvCollectionRead _readingAccounts = new();
    private IReadOnlyList<AdminTvCollectionProfile>? _storedGrants;
    private AdminTvCollectionGrants? _grants;
    private IReadOnlyList<AdminTvCollectionAccountRow>? _accounts;
    private (IReadOnlyList<AdminTvCollectionProfile>? Of, HashSet<(string, string)> Keys) _grantKeys = (null, []);

    /// <summary>The profiles that hold it, with the edits on the page. Every one is read: the collection's own answer has only their number.</summary>
    public IReadOnlyList<AdminTvCollectionProfile> Grants => _grants?.Draft ?? _storedGrants ?? [];
    /// <summary>Not read yet: nothing is shown as granted.</summary>
    public bool GrantsLoading => _storedGrants == null && !GrantsFailed;
    public bool GrantsFailed { get; private set; }
    /// <summary>It is granted to profiles that could not be read: any of them may be a child.</summary>
    public bool GrantsUnread => _grants == null && GrantsFailed && Record is { GrantedProfileCount: > 0 };
    private bool GrantsDirty => _grants is { IsDirty: true };
    private bool TooManyProfiles => GrantsDirty && Grants.Count > AdminTvCollectionsApi.ProfileLimit;
    public string GrantsTitle => Text.Counted("collections.granted.title", Grants.Count);
    public IReadOnlyList<AdminTvCollectionGrantGroup> GrantGroups => AdminTvCollectionGrants.ByAccount(Grants);
    /// <summary>A child profile sees the collections granted to it, so it gets what joins them later too.</summary>
    public int ChildProfiles => Grants.Count(profile => profile.IsChild);

    /// <summary>What is said beside "Profile permissions" while it is closed: how many hold it once that was read, whatever the guide filter says.</summary>
    public string PermissionsSummary => string.Join(Text.Separator, new[]
    {
        _storedGrants != null ? Text.Counted("collections.granted.profiles", Grants.Count) : null,
        ChildProfiles > 0 ? Text.Counted("collections.who.children", ChildProfiles) : null,
    }.OfType<string>());

    public bool IsGranted(AdminTvCollectionProfile profile)
    {
        if (!ReferenceEquals(_grantKeys.Of, Grants)) _grantKeys = (Grants, Grants.Select(held => held.Key).ToHashSet());
        return _grantKeys.Keys.Contains(profile.Key);
    }

    internal int GrantsOf(string accountId) => Grants.Count(profile => profile.UserId == accountId);

    /// <summary>Grants the collection to profiles, or takes it from them.</summary>
    public void Grant(IReadOnlyList<AdminTvCollectionProfile> profiles, bool granted)
    {
        if (!CanEdit || _storedGrants is not { } stored) return;
        // The baseline is what the page showed when the editing began.
        _grants = new(_grants?.Base ?? stored, AdminTvCollectionGrants.With(Grants, profiles, granted));
        if (!_grants.IsDirty) _grants = null;
        Edited();
    }

    public Task RetryGrantsAsync() => ReadGrantsAsync();

    private async Task ReadGrantsAsync()
    {
        if (_id.Length == 0) return;
        var failed = GrantsFailed;
        GrantsFailed = false;
        var reading = _readingGrants.RunAsync(Owner, ct => Api.ProfilesAsync(Owner!, _id, ct), profiles => _storedGrants = profiles, _ => GrantsFailed = _storedGrants == null);
        if (failed) Raise();
        if (await reading) Raise();
    }

    // --- Every account ----------------------------------------------------------------

    public string AccountSearch { get; private set; } = "";
    public bool AccountsFailed { get; private set; }
    /// <summary>The accounts whose name or address holds the search; null before they are read.</summary>
    public IReadOnlyList<AdminTvCollectionAccountRow>? Accounts
    {
        get
        {
            var needle = AccountSearch.Trim();
            return needle.Length == 0 || _accounts == null ? _accounts : [.. _accounts.Where(row =>
                row.Account.Name.Contains(needle, StringComparison.OrdinalIgnoreCase) || row.Account.Email.Contains(needle, StringComparison.OrdinalIgnoreCase))];
        }
    }

    public void SetAccountSearch(string text)
    {
        if (text == AccountSearch) return;
        AccountSearch = text;
        Raise();
    }

    /// <summary>"Profile permissions" is opened: every account to grant more is read the first time.</summary>
    public void OpenPermissions()
    {
        if (Record == null || Owner is not { IsCurrent: true } || _accounts != null || _readingAccounts.IsRunning) return;
        _ = ReadAccountsAsync();
        Raise();
    }

    /// <summary>Who may watch it, once "Who has access" was opened.</summary>
    public AdminTvCollectionReach? Reach { get; private set; }

    /// <summary>"Who has access" is opened: it is read the first time.</summary>
    public void OpenReach()
    {
        if (Reach != null || Record is not { } record || Owner is not { IsCurrent: true }) return;
        Reach = new(this, record.Id);
        Raise();
    }

    public Task RetryAccountsAsync() => ReadAccountsAsync();

    private async Task ReadAccountsAsync()
    {
        AccountsFailed = false;
        if (await _readingAccounts.RunAsync(Owner, ct => Api.AccountsAsync(Owner!, ct),
            accounts => _accounts = [.. accounts.Select(account => new AdminTvCollectionAccountRow(this, account))], _ => AccountsFailed = true)) Raise();
    }

    private void ClearGrants()
    {
        _readingGrants.Stop();
        _readingAccounts.Stop();
        foreach (var row in _accounts ?? []) row.Stop();
        Reach?.Stop();
        Reach = null;
        _storedGrants = null;
        _grants = null;
        _accounts = null;
        GrantsFailed = AccountsFailed = false;
        AccountSearch = "";
    }
}
