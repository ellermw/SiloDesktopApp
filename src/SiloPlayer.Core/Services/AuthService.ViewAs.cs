using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Auth;

namespace SiloPlayer.Core.Services;

/// <summary>An administrator started or stopped viewing as an account.</summary>
/// <param name="Active">True when viewing started, false when the administrator is back.</param>
/// <param name="ReturnRoute">The admin location viewing was started from.</param>
public sealed record ViewAsChange(bool Active, string ReturnRoute);

/// <summary>
/// View as user (official <c>useAuth</c> beginImpersonation and endImpersonation). The administrator's session is set aside in
/// memory and the whole app signs in with the session the server opened for the account. Nothing of that session is written to
/// the credential store, which keeps the administrator's own sign-in: a restart comes back as the administrator.
/// </summary>
public partial class AuthService
{
    private sealed record SetAsideSession(string AccessToken, string RefreshToken, DateTimeOffset? RefreshDueAt, UserInfo User,
        string ServerUrl, string? ProfileId, string? ProfileToken, Profile? Profile, string ReturnRoute);

    // Set while viewing as an account; guarded by _stateGate.
    private SetAsideSession? _viewAsAdmin;
    private DateTimeOffset? _refreshDueAt;

    /// <summary>
    /// Raised between <see cref="LoggedOut"/> and <see cref="UserChanged"/> of a swap: what belonged to the previous session has
    /// been retired and the new one is in place, so the shell can leave the previous person's page before anything reads it again.
    /// May run on any thread.
    /// </summary>
    public event Action<ViewAsChange>? ViewAsChanged;

    /// <summary>Whether an administrator is viewing as an account in this app.</summary>
    public bool IsViewingAs { get { lock (_stateGate) return _viewAsAdmin != null; } }

    /// <summary>The administrator who is viewing, or null.</summary>
    public string? ViewAsAdminName
    {
        get
        {
            lock (_stateGate)
                return _viewAsAdmin is not { } admin ? null
                    : CurrentUser?.Impersonation?.ImpersonatorUsername is { Length: > 0 } name ? name : admin.User.Username;
        }
    }

    /// <summary>
    /// Signs the app in as the account <paramref name="response"/> names. False, changing nothing, when the session that asked for
    /// it is no longer the current one or is itself viewing as someone; the caller then revokes the unused session.
    /// </summary>
    public async Task<bool> BeginViewAsAsync(LoginResponse response, string returnRoute, long expectedGeneration, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(response.AccessToken) || string.IsNullOrWhiteSpace(response.RefreshToken) ||
            string.IsNullOrWhiteSpace(response.User.Id))
            return false;

        // A renewal in flight has already spent the administrator's refresh token. Let it finish: the token set aside must be
        // the one the server will accept later.
        await _refreshGuard.WaitAsync(ct);
        try
        {
            lock (_stateGate)
            {
                if (_disposed || _sessionGeneration != expectedGeneration || _viewAsAdmin != null || _sessionServerUrl is not { } serverUrl ||
                    CurrentUser is not { } admin || RefreshToken is not { } refreshToken || _apiClient.AccessToken is not { } accessToken)
                    return false;

                // The administrator's direct-connection enrollment ends with their session; its key is kept for their return.
                _ = NotifyDirectConnectionSessionEnding(replacing: true);
                _viewAsAdmin = new(accessToken, refreshToken, _refreshDueAt, admin, serverUrl, SelectedProfileId,
                    _apiClient.ProfileToken, SelectedProfile, returnRoute);
                // Pages ask the account whether an administrator is acting as it.
                response.User.Impersonation ??= new() { Active = true, ImpersonatorUsername = admin.Username };
                InstallSessionUnsafe(response.AccessToken, response.RefreshToken, RefreshDelay(response.ExpiresIn), response.User, serverUrl);
            }
        }
        finally { _refreshGuard.Release(); }

        RaiseSwap(new(true, returnRoute));
        return true;
    }

    /// <summary>
    /// Ends viewing on the server and returns to the administrator's session. A server that no longer knows the session, or no
    /// longer counts it as viewing, has ended it already. Any other failure throws and keeps the session. False when another
    /// sign-in, a sign-out or a refused renewal replaced the session first.
    /// </summary>
    public async Task<bool> EndViewAsAsync(CancellationToken ct = default)
    {
        long generation;
        lock (_stateGate)
        {
            if (_viewAsAdmin == null) return false;
            generation = _sessionGeneration;
        }

        try { await _authApi.EndViewAsAsync(ct); }
        // A refused renewal already restored the administrator. A 401 in the same generation can be
        // the original response after a transient renewal failure, not confirmation that viewing ended.
        catch (Exception) when (SessionGeneration != generation) { return false; }
        catch (ApiException ex) when (ex is { StatusCode: 409, ErrorCode: "conflict" } or { StatusCode: 409, ProblemType: "conflict" }
            or { StatusCode: 400, ErrorCode: "not_impersonating" })
        {
        }
        catch (ApiException ex) when (ex.StatusCode is 404 or 405 or 501)
        {
            // The end request may have renewed the viewing session before discovering the missing route.
            string serverUrl;
            string? accessToken;
            lock (_stateGate)
            {
                if (_sessionGeneration != generation || _viewAsAdmin is not { } admin) return false;
                serverUrl = admin.ServerUrl;
                accessToken = _apiClient.AccessToken;
            }
            await SignOutQuietlyAsync(serverUrl, accessToken, ct);
        }
        return RestoreViewAsAdmin(generation);
    }

    /// <summary>Returns to the administrator's session with the profile they had chosen. False when it is not the viewing session that asks.</summary>
    private bool RestoreViewAsAdmin(long expectedGeneration)
    {
        SetAsideSession admin;
        lock (_stateGate)
        {
            if (_disposed || _sessionGeneration != expectedGeneration || _viewAsAdmin is not { } kept) return false;
            admin = kept;
            _viewAsAdmin = null;
            var delay = admin.RefreshDueAt is not { } due ? Timeout.InfiniteTimeSpan
                : due - DateTimeOffset.UtcNow is { TotalSeconds: > 1 } remaining ? remaining : TimeSpan.FromSeconds(1);
            InstallSessionUnsafe(admin.AccessToken, admin.RefreshToken, delay, admin.User, admin.ServerUrl);
            if (admin.ProfileId != null)
            {
                SelectedProfileId = admin.ProfileId;
                SelectedProfile = admin.Profile;
                _apiClient.SetProfile(admin.ProfileId, admin.ProfileToken);
            }
        }

        RaiseSwap(new(false, admin.ReturnRoute));
        RaiseSafely(ProfileChanged);
        // The account may have changed meanwhile, and its access token may have run out: one read finds out both.
        _ = RereadRestoredAccountAsync();
        return true;
    }

    private async Task RereadRestoredAccountAsync()
    {
        try { await RefreshAccountAsync().ConfigureAwait(false); }
        catch { /* A refused session has signed out by now; anything else is read again with the next page. */ }
    }

    /// <summary>
    /// The server refused to renew the session. While viewing as an account that ends the viewing, not the administrator's sign-in.
    /// </summary>
    private Task RetireRefusedSession(long generation, string refreshToken)
    {
        lock (_stateGate)
            if (!string.Equals(RefreshToken, refreshToken, StringComparison.Ordinal)) return Task.CompletedTask;
        return RestoreViewAsAdmin(generation) ? Task.CompletedTask
            : ClearSession(generation, refreshToken, deletePersistedCredentials: true, notifyListeners: true);
    }

    private void RaiseSwap(ViewAsChange change)
    {
        RaiseSafely(LoggedOut);
        foreach (Action<ViewAsChange> handler in ViewAsChanged?.GetInvocationList() ?? [])
        {
            try { handler(change); }
            catch { }
        }
        RaiseSafely(UserChanged);
    }

    private async Task SignOutQuietlyAsync(string serverUrl, string? accessToken, CancellationToken ct, SetAsideSession? admin = null)
    {
        if (string.IsNullOrWhiteSpace(accessToken)) return;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            // The set-aside session had no scheduled renewal. Renew at most once, solely for
            // revocation: never install the result into a signed-out or replacement session.
            if (admin != null)
            {
                var due = admin.RefreshDueAt <= DateTimeOffset.UtcNow;
                if (!due)
                {
                    try
                    {
                        await _authApi.LogoutAsync(serverUrl, accessToken, timeout.Token).ConfigureAwait(false);
                        return;
                    }
                    catch (ApiException ex) when (ex.StatusCode == 401) { }
                }
                try
                {
                    var renewed = await _authApi.RefreshAsync(serverUrl, admin.RefreshToken, timeout.Token).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(renewed.AccessToken)) accessToken = renewed.AccessToken;
                }
                catch when (due && !timeout.IsCancellationRequested)
                {
                    // Renewal is due before expiry, so the original bearer may still work.
                }
            }
            await _authApi.LogoutAsync(serverUrl, accessToken, timeout.Token).ConfigureAwait(false);
        }
        catch
        {
            // Local token and credential removal is authoritative for this device.
        }
    }

    private static TimeSpan RefreshDelay(int expiresInSeconds) =>
        expiresInSeconds > 0 ? TimeSpan.FromSeconds(expiresInSeconds * 0.8) : Timeout.InfiniteTimeSpan;
}
