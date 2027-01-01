using SiloPlayer.Core.Api;

namespace SiloPlayer.Core.Services;

/// <summary>
/// Whether Settings lists "API Keys" for the acting profile (official silo-server #5840, web/src/hooks/useUserSettingsGroups.ts and
/// web/src/lib/userSettingsNav.ts): only while the server lets profiles create keys, or while the profile still holds keys it
/// can revoke. The rule is the same for administrators. Nothing is listed until the answer is known.
/// </summary>
public static class ApiKeysEntryPolicy
{
    /// <summary>The scopes read says every account and profile may create keys (<c>available</c> and <c>user_keys_enabled</c>).</summary>
    public static bool UserKeysEnabled(PersonalApiKeyScopes? scopes) => scopes is { Available: true, UserKeysEnabled: true };

    /// <summary>
    /// Whether the profile's own key list must be read. Only once the scopes read has settled, and not when the server says keys
    /// are unavailable or lets everyone create them. A failed scopes read (<paramref name="scopes"/> null) still reads the list,
    /// so a key holder keeps the entry.
    /// </summary>
    public static bool ShouldReadKeys(bool scopesSettled, PersonalApiKeyScopes? scopes)
        => scopesSettled && scopes is not { Available: false } && !UserKeysEnabled(scopes);

    /// <summary>
    /// Whether the entry is listed. <paramref name="holdsKeys"/> is null when the list was not read (or not yet), which counts as
    /// "no keys". Before the scopes read has settled nothing is listed, as the web's entry is absent until its queries answer.
    /// </summary>
    public static bool IsListed(bool scopesSettled, PersonalApiKeyScopes? scopes, bool? holdsKeys)
        => scopesSettled && (UserKeysEnabled(scopes) || holdsKeys == true);
}

/// <summary>
/// Reads what <see cref="ApiKeysEntryPolicy"/> needs for the account and profile in <c>owner</c>. Both reads are bound to that
/// identity: once it changes they are refused before they are sent, and the caller drops the answer.
/// </summary>
public sealed class ApiKeysEntryProbe(ApiKeysApi api)
{
    /// <summary>
    /// True when the entry is listed. A scopes read that fails (a server too old to have the route, a server error) falls back to
    /// the key list. A key list that fails reads as "no keys". Cancelling <c>ct</c> throws; an identity change makes both reads fail,
    /// so the caller checks the identity before it uses the answer.
    /// </summary>
    public async Task<bool> ReadListedAsync(ApiIdentityContext owner, CancellationToken ct = default) =>
        (await ReadEntryAsync(owner, ct).ConfigureAwait(false)).Listed;

    public async Task<(bool Listed, bool CanCreate)> ReadEntryAsync(ApiIdentityContext owner, CancellationToken ct = default)
    {
        PersonalApiKeyScopes? scopes = null;
        try { scopes = await api.GetScopesAsync(owner, ct).ConfigureAwait(false); }
        catch (Exception) when (!ct.IsCancellationRequested) { }
        if (!ApiKeysEntryPolicy.ShouldReadKeys(true, scopes)) return (ApiKeysEntryPolicy.IsListed(true, scopes, null), ApiKeysEntryPolicy.UserKeysEnabled(scopes));
        bool? holdsKeys = null;
        try { holdsKeys = (await api.GetPageAsync(owner, null, ct).ConfigureAwait(false)).Items.Count > 0; }
        catch (Exception) when (!ct.IsCancellationRequested) { }
        return (ApiKeysEntryPolicy.IsListed(true, scopes, holdsKeys), false);
    }
}
