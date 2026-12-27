using System.Globalization;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>The profiles of one account that hold the collection.</summary>
public sealed record AdminTvCollectionGrantGroup(string UserId, string UserName, IReadOnlyList<AdminTvCollectionProfile> Profiles)
{
    /// <summary>The account as the page names it: one without a sign-in name goes by its id.</summary>
    public string Title => UserName.Length > 0 ? UserName : AdminTvCollectionsText.T("collections.granted.account", ("id", UserId));
}

/// <summary>
/// The administrator's unsaved grants, with the set they were made from (WebUI <c>collectionGrants.ts</c>). The baseline is taken when the editing
/// starts and stays while it lasts: the grants can be read again under the edits, and a baseline that moved would turn someone else's grant into
/// this administrator's revoke.
/// </summary>
public sealed record AdminTvCollectionGrants(IReadOnlyList<AdminTvCollectionProfile> Base, IReadOnlyList<AdminTvCollectionProfile> Draft)
{
    public bool IsDirty => !Base.Select(profile => profile.Key).ToHashSet().SetEquals(Draft.Select(profile => profile.Key));

    /// <summary>
    /// The grants to write: the set as the server holds it now, with only this administrator's changes applied. A grant made or revoked elsewhere
    /// meanwhile stays as it was left.
    /// </summary>
    public IReadOnlyList<AdminTvCollectionProfile> Merge(IReadOnlyList<AdminTvCollectionProfile> now)
    {
        var was = Base.Select(profile => profile.Key).ToHashSet();
        var wanted = Draft.Select(profile => profile.Key).ToHashSet();
        return With([.. now.Where(profile => !was.Contains(profile.Key) || wanted.Contains(profile.Key))],
            [.. Draft.Where(profile => !was.Contains(profile.Key))], true);
    }

    /// <summary>The grants with these profiles added, once each, or taken away.</summary>
    public static IReadOnlyList<AdminTvCollectionProfile> With(IReadOnlyList<AdminTvCollectionProfile> current, IReadOnlyList<AdminTvCollectionProfile> profiles, bool granted)
    {
        var keys = profiles.Select(profile => profile.Key).ToHashSet();
        var kept = current.Where(profile => !keys.Contains(profile.Key));
        return granted ? [.. kept, .. profiles] : [.. kept];
    }

    /// <summary>The grants by account, accounts and profiles each in name order.</summary>
    public static IReadOnlyList<AdminTvCollectionGrantGroup> ByAccount(IReadOnlyList<AdminTvCollectionProfile> profiles)
    {
        var byName = StringComparer.Create(AppStrings.FormatCulture, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace | CompareOptions.NumericOrdering);
        return [.. profiles.GroupBy(profile => profile.UserId, StringComparer.Ordinal)
            .Select(account => new AdminTvCollectionGrantGroup(account.Key, account.First().UserName, [.. account.OrderBy(profile => profile.ProfileName, byName)]))
            .OrderBy(account => account.UserName, byName)];
    }
}
