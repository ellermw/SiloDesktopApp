using SiloPlayer.Core.Models.Admin;
using Text = SiloPlayer.Core.Services.Admin.AdminTvCollectionsText;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>One account in "Grant access to profiles": its profiles are read when it is opened (WebUI <c>AccountProfiles</c>).</summary>
public sealed class AdminTvCollectionAccountRow
{
    private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(60);
    private readonly AdminTvCollectionEditorController _page;
    private readonly AdminTvCollectionRead _read = new();
    private DateTimeOffset _readAt;

    internal AdminTvCollectionAccountRow(AdminTvCollectionEditorController page, AdminTvCollectionAccount account)
    {
        _page = page;
        Account = account;
    }

    internal AdminTvCollectionAccount Account { get; }
    public string Id => Account.Id;
    public string Name => Account.Name;
    public bool IsOpen { get; private set; }
    /// <summary>Its profiles; null while they are read.</summary>
    public IReadOnlyList<AdminTvCollectionProfile>? Profiles { get; private set; }
    public bool Failed { get; private set; }
    /// <summary>How many of its profiles hold the collection, or null for none.</summary>
    public string? Granted => _page.GrantsOf(Id) is > 0 and var count ? Text.Counted("builder.grants.grantedCount", count) : null;
    /// <summary>There is more than one, so all can be granted at once.</summary>
    public bool OffersAll => Profiles is { Count: > 1 };

    public void Toggle()
    {
        IsOpen = !IsOpen;
        if (IsOpen && (Profiles == null || _page.Time.GetUtcNow() - _readAt >= Fresh)) _ = ReadAsync();
        _page.Raise();
    }

    public void GrantAll()
    {
        if (Profiles != null) _page.Grant(Profiles, true);
    }

    private async Task ReadAsync()
    {
        if (_read.IsRunning) return;
        Failed = false;
        if (await _read.RunAsync(_page.Owner, ct => _page.Api.AccountProfilesAsync(_page.Owner!, Account, ct),
            profiles => { Profiles = profiles; _readAt = _page.Time.GetUtcNow(); }, _ => Failed = Profiles == null)) _page.Raise();
    }

    internal void Stop() => _read.Stop();
}
