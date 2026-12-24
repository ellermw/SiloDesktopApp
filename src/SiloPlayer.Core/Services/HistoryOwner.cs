using SiloPlayer.Core.Models.Auth;

namespace SiloPlayer.Core.Services;

/// <summary>
/// Whose pages the shell's Back and Forward history holds (official <c>lib/pageOwner</c>, #6668). A page can
/// say what someone searched for, filtered or opened, so it belongs to the person it was shown to (one profile
/// of one account on one server) and only that person gets it back.
/// </summary>
public sealed class HistoryOwner
{
    private string? _person;

    /// <summary>Whether the history is somebody's and that person is not the one using the app now: another one,
    /// nobody signed in, or no profile chosen yet. Changes nothing.</summary>
    public bool IsForeign(bool signedIn, string? person)
        => _person is not null && (!signedIn || !string.Equals(_person, person, StringComparison.Ordinal));

    /// <summary>The person using the app, or null until a profile is chosen. An administrator viewing as an
    /// account is not that account's own person.</summary>
    public static string? Person(string? server, UserInfo? user, string? profileId)
        => user is null || string.IsNullOrEmpty(profileId) ? null
            : string.Join('|', ServerUrlIdentity.Normalize(server), user.Id,
                user.Impersonation is { Active: true } by ? "viewed by " + by.ImpersonatorUserId : "", profileId);

    /// <summary>Records who is using the app now. True when the history holds another person's pages, which
    /// must be dropped. A refresh of the same person, or the profile picker, drops nothing.</summary>
    public bool Observe(bool signedIn, string? person)
    {
        if (!signedIn)
        {
            var held = _person is not null;
            _person = null;
            return held;
        }
        if (person is null) return false;
        var changed = _person is not null && !string.Equals(_person, person, StringComparison.Ordinal);
        _person = person;
        return changed;
    }
}
