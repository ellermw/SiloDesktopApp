using System.Text;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Auth;

namespace SiloPlayer.Core.Services;

public partial class AuthService : IDisposable
{
    private readonly SiloApiClient _apiClient;
    private readonly AuthApi _authApi;
    private readonly ICredentialStore? _credentialStore;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly object _stateGate = new();
    private readonly object _credentialGate = new();
    private CancellationTokenSource? _refreshScheduleCancellation;
    private Task? _refreshScheduleTask;
    private readonly SemaphoreSlim _refreshGuard = new(1, 1);
    private readonly SemaphoreSlim _accountReadGuard = new(1, 1);
    private long _sessionGeneration;
    private long _sessionApiGeneration;
    private bool _disposed;
    private string? _sessionServerUrl;
    private static readonly TimeSpan TransientRefreshRetryDelay = TimeSpan.FromSeconds(30);

    public AuthService(SiloApiClient apiClient, AuthApi authApi, ICredentialStore? credentialStore = null)
        : this(apiClient, authApi, credentialStore, Task.Delay)
    {
    }

    public AuthService(
        SiloApiClient apiClient,
        AuthApi authApi,
        ICredentialStore? credentialStore,
        Func<TimeSpan, CancellationToken, Task> delayAsync)
    {
        _apiClient = apiClient;
        _authApi = authApi;
        _credentialStore = credentialStore;
        _delayAsync = delayAsync ?? throw new ArgumentNullException(nameof(delayAsync));
    }

    public bool IsLoggedIn => CurrentUser != null;
    public bool PasswordChangeRequired => CurrentUser?.PasswordChangeRequired == true;
    public long SessionGeneration { get { lock (_stateGate) return _sessionGeneration; } }
    public string ConfiguredServerUrl => _apiClient.BaseUrl;
    public UserInfo? CurrentUser { get; private set; }
    public string? RefreshToken { get; private set; }
    public string? SelectedProfileId { get; private set; }
    public Profile? SelectedProfile { get; private set; }

    public event Action? LoggedOut;
    // Invoked under _stateGate before the API identity is retired. Subscribers capture
    // request authority and queue cleanup here; they must not wait for network I/O.
    internal event Func<DirectConnectionSession, bool, Task>? DirectConnectionSessionEnding;
    public event Action? TokenRefreshed;
    public event Action? ProfileVerificationRequired;
    public event Action<Exception>? CredentialStoreFailed;
    /// <summary>
    /// Fires whenever CurrentUser transitions from null (or a different user)
    /// to a non-null authenticated user. Subscribers should re-evaluate any
    /// role-gated UI (e.g. admin-only indicators) that may have mounted before
    /// login completed.
    /// </summary>
    public event Action? UserChanged;

    /// <summary>
    /// Fires synchronously after profile authority is selected, including a
    /// same-ID selection that replaces its metadata or PIN grant.
    /// </summary>
    public event Action? ProfileChanged;

    public void ConfigureServer(string serverUrl)
    {
        var normalized = ServerUrlIdentity.Normalize(serverUrl);
        if (string.Equals(_apiClient.BaseUrl, normalized, StringComparison.OrdinalIgnoreCase))
            return;

        // Switching servers invalidates only live in-memory state. Saved credentials
        // remain scoped to the old server so the user can return to it later.
        _ = ClearSession(
            expectedGeneration: null,
            expectedRefreshToken: null,
            deletePersistedCredentials: false,
            notifyListeners: false,
            replacing: true);
        _apiClient.SetBaseUrl(normalized);
    }

    public async Task<LoginResponse> LoginAsync(string username, string password, CancellationToken ct = default)
    {
        var response = await LoginAsync(username, password, provider: null, ct);
        return response;
    }

    public async Task<LoginResponse> LoginAsync(string username, string password, string? provider, CancellationToken ct = default)
    {
        var serverUrl = _apiClient.BaseUrl;
        if (string.IsNullOrWhiteSpace(serverUrl))
            throw new InvalidOperationException("A Silo server must be configured before login.");
        var response = await _authApi.LoginAsync(serverUrl, username, password, provider, ct);
        StartSession(
            response.AccessToken,
            response.RefreshToken,
            response.ExpiresIn,
            response.User,
            expectedServerUrl: serverUrl);
        RaiseSafely(UserChanged);
        return response;
    }

    public long SetTokens(
        string accessToken,
        string refreshToken,
        int expiresIn,
        bool preserveStoredProfile = false,
        string? expectedServerUrl = null)
    {
        var generation = StartSession(
            accessToken,
            refreshToken,
            expiresIn,
            user: null,
            preserveStoredProfile: preserveStoredProfile,
            expectedServerUrl: expectedServerUrl);
        RaiseSafely(UserChanged);
        return generation;
    }

    public bool CompleteRecoveryLogin(LoginResponse response, long expectedGeneration, string expectedServer)
    {
        lock (_stateGate)
        {
            if (_sessionGeneration != expectedGeneration || _apiClient.BaseUrl != expectedServer || CurrentUser != null)
                return false;
            StartSession(response.AccessToken, response.RefreshToken, response.ExpiresIn, response.User,
                expectedServerUrl: expectedServer);
        }
        RaiseSafely(UserChanged);
        return true;
    }

    public bool SetCurrentUser(UserInfo user, long? expectedGeneration = null)
    {
        lock (_stateGate)
        {
            if (expectedGeneration.HasValue && _sessionGeneration != expectedGeneration.Value)
                return false;
            CurrentUser = user;
        }
        RaiseSafely(UserChanged);
        return true;
    }

    /// <summary>Read current account access, retaining credentials/profile and rejecting a replaced login's response.</summary>
    public async Task<bool> RefreshAccountAsync(CancellationToken ct = default)
    {
        var context = _apiClient.CaptureContext();
        long generation; string? userId;
        lock (_stateGate) { generation = _sessionGeneration; userId = CurrentUser?.Id; }
        if (userId == null) return false;
        await _accountReadGuard.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_apiClient.IsCurrentContext(context)) return false;
            var user = await _authApi.GetMeAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            lock (_stateGate)
            {
                if (_sessionGeneration != generation || CurrentUser?.Id != userId ||
                    !_apiClient.IsCurrentContext(context) || user.Id != userId) return false;
                CurrentUser = user;
            }
            RaiseSafely(UserChanged);
            return true;
        }
        finally { _accountReadGuard.Release(); }
    }

    /// <summary>Refresh profile metadata without changing the PIN grant or selected profile.</summary>
    public void RefreshSelectedProfile(Profile profile)
    {
        var refreshed = false;
        var permissionChanged = false;
        lock (_stateGate)
        {
            if (SelectedProfileId == profile.Id)
            {
                permissionChanged = (SelectedProfile?.RequestsAllowed ?? true) != profile.RequestsAllowed;
                SelectedProfile = profile;
                refreshed = true;
            }
        }
        // Metadata participates in the shell hydration key even when the
        // selected profile and its PIN/request authority remain unchanged.
        if (permissionChanged) _apiClient.InvalidateAccessContext();
        if (refreshed) RaiseSafely(ProfileChanged);
    }

    public void SelectProfile(string profileId, string? profileToken = null, Profile? profile = null, bool keepIdentity = false)
    {
        string? serverUrl;
        long generation;
        bool viewingAs;
        lock (_stateGate)
        {
            viewingAs = _viewAsAdmin != null;
            SelectedProfileId = profileId;
            SelectedProfile = profile?.Id == profileId ? profile : SelectedProfile?.Id == profileId ? SelectedProfile : null;
            _apiClient.SetProfile(profileId, profileToken, keepIdentity);
            serverUrl = _sessionServerUrl;
            generation = _sessionGeneration;
        }

        RaiseSafely(ProfileChanged);

        // The stored profile is the administrator's while they view as an account.
        if (viewingAs || string.IsNullOrWhiteSpace(serverUrl))
            return;
        if (!string.IsNullOrWhiteSpace(profileToken))
            PersistProfileSession(serverUrl, profileId, profileToken, generation);
        else
            DeletePersistedProfile(serverUrl);
    }

    public (string ProfileId, string ProfileToken)? LoadPersistedProfileSession(string serverUrl)
    {
        if (_credentialStore == null || string.IsNullOrWhiteSpace(serverUrl))
            return null;

        lock (_credentialGate)
        {
            try
            {
                var profileId = _credentialStore.LoadCredential(serverUrl, "profile_id");
                var profileToken = _credentialStore.LoadCredential(serverUrl, "profile_token");
                if (!string.IsNullOrWhiteSpace(profileId) && !string.IsNullOrWhiteSpace(profileToken))
                    return (profileId, profileToken);

                _credentialStore.DeleteCredential(serverUrl, "profile_id");
                _credentialStore.DeleteCredential(serverUrl, "profile_token");
            }
            catch (Exception ex)
            {
                ReportCredentialStoreFailure(ex);
            }
        }
        return null;
    }

    public void HandleProfileVerificationRequired(ProfileVerificationContext context)
    {
        string? serverUrl;
        bool hadProfile;
        lock (_stateGate)
        {
            if (!_apiClient.TryClearProfile(context))
                return;

            hadProfile = SelectedProfileId != null;
            serverUrl = _viewAsAdmin == null ? _sessionServerUrl : null;
            SelectedProfileId = null;
            SelectedProfile = null;
        }

        if (!string.IsNullOrWhiteSpace(serverUrl))
            DeletePersistedProfile(serverUrl);
        if (hadProfile)
            RaiseSafely(ProfileVerificationRequired);
    }

    public void ClearSelectedProfile()
    {
        string? serverUrl;
        bool hadProfile;
        lock (_stateGate)
        {
            hadProfile = SelectedProfileId != null || _apiClient.ProfileId != null;
            serverUrl = _viewAsAdmin == null ? _sessionServerUrl : null;
            SelectedProfileId = null;
            SelectedProfile = null;
            _apiClient.ClearProfile();
        }

        if (!string.IsNullOrWhiteSpace(serverUrl))
            DeletePersistedProfile(serverUrl);
        if (hadProfile)
            RaiseSafely(ProfileVerificationRequired);
    }

    public void Logout()
    {
        _ = ClearSession(
            expectedGeneration: null,
            expectedRefreshToken: null,
            deletePersistedCredentials: true,
            notifyListeners: true);
    }

    /// <summary>
    /// Clears a partially restored in-memory session while retaining its rotated
    /// refresh credential for a later retry. Used only when startup restoration is
    /// interrupted by a transient network failure or an explicit timeout.
    /// </summary>
    public void AbandonRestoreAttempt(long expectedGeneration)
    {
        _ = ClearSession(
            expectedGeneration,
            expectedRefreshToken: null,
            deletePersistedCredentials: false,
            notifyListeners: false,
            replacing: true);
    }

    /// <summary>Rolls back an incomplete login/OAuth/signup transaction.</summary>
    public void AbortAuthenticationAttempt(long expectedGeneration)
    {
        _ = ClearSession(
            expectedGeneration,
            expectedRefreshToken: null,
            deletePersistedCredentials: true,
            notifyListeners: false);
    }

    /// <summary>
    /// Invalidates local state first, then performs bounded best-effort server
    /// revocation with the captured token. A late response can never clear a newer
    /// login because no state mutation happens after the await.
    /// </summary>
    public async Task LogoutAsync(CancellationToken ct = default)
    {
        string? serverUrl;
        string? accessToken;
        string? refreshToken;
        SetAsideSession? admin;
        long generation;
        lock (_stateGate)
        {
            serverUrl = _sessionServerUrl;
            accessToken = _apiClient.AccessToken;
            admin = _viewAsAdmin;
            refreshToken = RefreshToken;
            generation = _sessionGeneration;
        }

        // Clear local state immediately, but let the captured enrollment DELETE
        // finish before server logout revokes the bearer it needs.
        await ClearSession(
            generation,
            refreshToken,
            deletePersistedCredentials: true,
            notifyListeners: true).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(serverUrl)) return;
        await SignOutQuietlyAsync(serverUrl, accessToken, ct).ConfigureAwait(false);
        // Signing out while viewing as an account leaves neither session on this device.
        if (admin != null)
            await SignOutQuietlyAsync(admin.ServerUrl, admin.AccessToken, ct, admin).ConfigureAwait(false);
    }

    public async Task<bool> TryRefreshAsync(CancellationToken ct = default)
    {
        string? refreshTokenSnapshot;
        string? serverUrlSnapshot;
        long sessionGenerationSnapshot;
        lock (_stateGate)
        {
            if (_disposed) return false;
            refreshTokenSnapshot = RefreshToken;
            serverUrlSnapshot = _sessionServerUrl;
            sessionGenerationSnapshot = _sessionGeneration;
        }
        if (refreshTokenSnapshot == null || string.IsNullOrWhiteSpace(serverUrlSnapshot))
            return false;
        if (!string.Equals(_apiClient.BaseUrl, serverUrlSnapshot, StringComparison.OrdinalIgnoreCase))
        {
            await ClearSession(
                sessionGenerationSnapshot,
                refreshTokenSnapshot,
                deletePersistedCredentials: false,
                notifyListeners: true).ConfigureAwait(false);
            return false;
        }

        await _refreshGuard.WaitAsync(ct).ConfigureAwait(false);
        var refreshGuardHeld = true;
        try
        {
            lock (_stateGate)
            {
                // Another waiter may already have refreshed this session. A replaced
                // session must not be treated as a successful refresh for the old one.
                if (_sessionGeneration != sessionGenerationSnapshot)
                    return false;
                if (!string.Equals(_sessionServerUrl, serverUrlSnapshot, StringComparison.OrdinalIgnoreCase))
                    return false;
                if (!string.Equals(RefreshToken, refreshTokenSnapshot, StringComparison.Ordinal))
                    return RefreshToken != null && _apiClient.AccessToken != null;
            }

            var response = await _authApi.RefreshAsync(serverUrlSnapshot, refreshTokenSnapshot, ct);
            var parsedUser = TryParseUserFromJwt(response.AccessToken);
            bool provisionalUserChanged;
            lock (_stateGate)
            {
                // Logout or a replacement login may have completed while the network
                // request was in flight. In that case the refresh response is stale.
                if (_sessionGeneration != sessionGenerationSnapshot ||
                    !string.Equals(_sessionServerUrl, serverUrlSnapshot, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(RefreshToken, refreshTokenSnapshot, StringComparison.Ordinal))
                {
                    return false;
                }

                _apiClient.SetAccessToken(response.AccessToken);
                RefreshToken = response.RefreshToken;
                ScheduleRefreshUnsafe(TimeSpan.FromSeconds(response.ExpiresIn * 0.8));

                provisionalUserChanged = CurrentUser == null && parsedUser != null;
                if (provisionalUserChanged)
                    CurrentUser = parsedUser;
            }

            PersistRefreshToken(response.RefreshToken, sessionGenerationSnapshot, serverUrlSnapshot);
            _refreshGuard.Release();
            refreshGuardHeld = false;
            RaiseSafely(TokenRefreshed);
            // Must fire UserChanged AFTER setting CurrentUser so subscribers
            // observe the restored account state. Without this, auto-login leaves
            // role-gated user actions stale until another account refresh occurs.
            if (provisionalUserChanged)
                RaiseSafely(UserChanged);

            // The rotated token pair is already durable. Fetch authoritative account
            // fields afterward so cancellation cannot lose a successful renewal.
            try
            {
                var authoritativeUser = await _authApi.GetMeAsync(
                    serverUrlSnapshot,
                    response.AccessToken,
                    ct).ConfigureAwait(false);
                bool applied;
                lock (_stateGate)
                {
                    applied = _sessionGeneration == sessionGenerationSnapshot &&
                        string.Equals(_sessionServerUrl, serverUrlSnapshot, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(RefreshToken, response.RefreshToken, StringComparison.Ordinal);
                    if (applied)
                        CurrentUser = authoritativeUser;
                }
                if (applied)
                    RaiseSafely(UserChanged);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (ApiException ex) when (ex.StatusCode is 401 or 403)
            {
                await RetireRefusedSession(sessionGenerationSnapshot, response.RefreshToken).ConfigureAwait(false);
                return false;
            }
            catch
            {
                // Keep the last authoritative user during a temporary /account/me outage.
            }
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Cancellation belongs to the caller (startup timeout, navigation, app
            // shutdown). It must never destroy an otherwise valid refresh session.
            throw;
        }
        catch (ApiException ex) when (ex.StatusCode is 400 or 401 or 403)
        {
            // Invalid, revoked, or forbidden refresh credentials are terminal for this
            // session. Clear only if it is still the session that issued the request.
            _refreshGuard.Release();
            refreshGuardHeld = false;
            await RetireRefusedSession(sessionGenerationSnapshot, refreshTokenSnapshot).ConfigureAwait(false);
            return false;
        }
        catch
        {
            // Network outages, server errors, and malformed transient responses should
            // not sign the user out. Keep the refresh token and retry shortly.
            ScheduleTransientRetry(sessionGenerationSnapshot, refreshTokenSnapshot);
            return false;
        }
        finally
        {
            if (refreshGuardHeld)
                _refreshGuard.Release();
        }
    }

    /// <summary>Extracts user info (username, role) from a JWT access token payload.</summary>
    private static UserInfo? TryParseUserFromJwt(string jwt)
    {
        try
        {
            var parts = jwt.Split('.');
            if (parts.Length < 2) return null;

            // JWT payload is base64url-encoded
            var payload = parts[1];
            // Pad to multiple of 4
            payload = payload.Replace('-', '+').Replace('_', '/');
            switch (payload.Length % 4)
            {
                case 2: payload += "=="; break;
                case 3: payload += "="; break;
            }

            var json = Encoding.UTF8.GetString(Convert.FromBase64String(payload));
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var user = new UserInfo();

            if (root.TryGetProperty("sub", out var sub))
                user.Username = sub.GetString() ?? "";
            if (root.TryGetProperty("username", out var username))
                user.Username = username.GetString() ?? "";
            if (root.TryGetProperty("role", out var role))
                user.Role = role.GetString() ?? "user";
            if (root.TryGetProperty("user_id", out var userId))
                user.Id = userId.ValueKind == JsonValueKind.String ? userId.GetString() ?? "" : userId.GetRawText();

            return user;
        }
        catch
        {
            return null;
        }
    }

    private long StartSession(
        string? accessToken,
        string refreshToken,
        int expiresInSeconds,
        UserInfo? user,
        bool preserveStoredProfile = false,
        string? expectedServerUrl = null)
    {
        var serverUrl = _apiClient.BaseUrl;
        if (string.IsNullOrWhiteSpace(serverUrl))
            throw new InvalidOperationException("A Silo server must be configured before starting an authentication session.");
        if (!string.IsNullOrWhiteSpace(expectedServerUrl) &&
            !string.Equals(serverUrl, expectedServerUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The configured Silo server changed before authentication completed.");
        }

        long sessionGeneration;
        lock (_stateGate)
        {
            // A replacement login may not have read its account yet. Retire the
            // old enrollment now, retaining its key if the account proves unchanged.
            _ = NotifyDirectConnectionSessionEnding(replacing: true);
            // Signing in replaces both the viewed session and the administrator it would have returned to.
            _viewAsAdmin = null;
            sessionGeneration = InstallSessionUnsafe(accessToken, refreshToken, RefreshDelay(expiresInSeconds), user, serverUrl);
        }

        PersistRefreshToken(refreshToken, sessionGeneration, serverUrl);
        if (!preserveStoredProfile)
            DeletePersistedProfile(serverUrl);
        return sessionGeneration;
    }

    private long InstallSessionUnsafe(string? accessToken, string refreshToken, TimeSpan refreshDelay, UserInfo? user, string serverUrl)
    {
        _sessionGeneration++;
        _apiClient.BeginAuthenticationSession(accessToken);
        _sessionApiGeneration = _apiClient.CaptureContext().AuthenticationGeneration;
        RefreshToken = refreshToken;
        CurrentUser = user;
        SelectedProfileId = null;
        SelectedProfile = null;
        _sessionServerUrl = serverUrl;
        ScheduleRefreshUnsafe(refreshDelay);
        return _sessionGeneration;
    }

    internal void WithDirectConnectionSession(Action<DirectConnectionSession> useSession)
    {
        lock (_stateGate)
            if (GetDirectConnectionSessionUnsafe() is { } session) useSession(session);
    }

    // An administrator viewing as an account never enrolls this device for it.
    private DirectConnectionSession? GetDirectConnectionSessionUnsafe()
        => _viewAsAdmin == null && CurrentUser?.Id is { Length: > 0 } accountId && _sessionServerUrl is { } serverUrl
            ? new(serverUrl, accountId, _sessionApiGeneration) : null;

    private Task NotifyDirectConnectionSessionEnding(bool replacing)
    {
        if (DirectConnectionSessionEnding is not { } handlers || GetDirectConnectionSessionUnsafe() is not { } session)
            return Task.CompletedTask;

        var pending = new List<Task>();
        foreach (Func<DirectConnectionSession, bool, Task> handler in handlers.GetInvocationList())
        {
            try { pending.Add(handler(session, replacing)); }
            catch { }
        }
        return Task.WhenAll(pending);
    }

    private Task ClearSession(
        long? expectedGeneration,
        string? expectedRefreshToken,
        bool deletePersistedCredentials,
        bool notifyListeners,
        bool replacing = false)
    {
        bool hadSession;
        string? credentialServerUrl;
        long clearedGeneration;
        Task withdrawal;
        lock (_stateGate)
        {
            if (expectedGeneration.HasValue && _sessionGeneration != expectedGeneration.Value)
                return Task.CompletedTask;
            if (expectedRefreshToken != null &&
                !string.Equals(RefreshToken, expectedRefreshToken, StringComparison.Ordinal))
            {
                return Task.CompletedTask;
            }

            hadSession = CurrentUser != null || RefreshToken != null ||
                _apiClient.AccessToken != null || SelectedProfileId != null;
            credentialServerUrl = _sessionServerUrl;
            withdrawal = NotifyDirectConnectionSessionEnding(replacing);
            _viewAsAdmin = null;

            _sessionGeneration++;
            clearedGeneration = _sessionGeneration;
            CancelRefreshScheduleUnsafe();
            _apiClient.ClearAuth();
            CurrentUser = null;
            RefreshToken = null;
            SelectedProfileId = null;
            SelectedProfile = null;
            _sessionServerUrl = null;
        }

        if (deletePersistedCredentials && !string.IsNullOrWhiteSpace(credentialServerUrl))
            DeletePersistedCredentials(credentialServerUrl, clearedGeneration);
        if (hadSession && notifyListeners)
        {
            RaiseSafely(LoggedOut);
            RaiseSafely(UserChanged);
        }
        return withdrawal;
    }

    private void ScheduleTransientRetry(long expectedGeneration, string expectedRefreshToken)
    {
        lock (_stateGate)
        {
            if (_sessionGeneration != expectedGeneration ||
                !string.Equals(RefreshToken, expectedRefreshToken, StringComparison.Ordinal))
            {
                return;
            }

            ScheduleRefreshUnsafe(TransientRefreshRetryDelay);
        }
    }

    private void ScheduleRefreshUnsafe(TimeSpan dueTime)
    {
        CancelRefreshScheduleUnsafe();
        _refreshDueAt = null;
        if (_disposed || dueTime == Timeout.InfiniteTimeSpan || dueTime <= TimeSpan.Zero)
            return;

        _refreshDueAt = DateTimeOffset.UtcNow + dueTime;
        _refreshScheduleCancellation = new CancellationTokenSource();
        _refreshScheduleTask = RunScheduledRefreshAsync(
            dueTime,
            _refreshScheduleCancellation.Token);
    }

    private async Task RunScheduledRefreshAsync(TimeSpan dueTime, CancellationToken ct)
    {
        try
        {
            await _delayAsync(dueTime, ct).ConfigureAwait(false);
            // Do not hand the schedule token to the refresh: a successful refresh
            // reschedules, which cancels this token while the same call still
            // needs it for the authoritative account read. Session generation
            // checks already discard a refresh that logout or a new login replaced.
            await TryRefreshAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch
        {
            // TryRefreshAsync classifies terminal and transient failures. Scheduled
            // work is observed here so no background exception escapes the process.
        }
    }

    private void CancelRefreshScheduleUnsafe()
    {
        _refreshScheduleCancellation?.Cancel();
        _refreshScheduleCancellation?.Dispose();
        _refreshScheduleCancellation = null;
        _refreshScheduleTask = null;
    }

    private void PersistRefreshToken(
        string refreshToken,
        long expectedGeneration,
        string serverUrl)
    {
        if (_credentialStore == null || string.IsNullOrWhiteSpace(serverUrl))
            return;

        lock (_credentialGate)
        {
            lock (_stateGate)
            {
                if (_viewAsAdmin != null || _sessionGeneration != expectedGeneration ||
                    !string.Equals(_sessionServerUrl, serverUrl, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(RefreshToken, refreshToken, StringComparison.Ordinal))
                {
                    return;
                }
            }

            try
            {
                _credentialStore.SaveCredential(serverUrl, "refresh_token", refreshToken);
                // Access tokens must remain memory-only. Remove leftovers from older builds.
                _credentialStore.DeleteCredential(serverUrl, "access_token");
            }
            catch (Exception ex)
            {
                // Credential Manager failure should not invalidate an active in-memory
                // session; the next launch will simply require sign-in.
                ReportCredentialStoreFailure(ex);
            }
        }
    }

    private void PersistProfileSession(
        string serverUrl,
        string profileId,
        string profileToken,
        long expectedGeneration)
    {
        if (_credentialStore == null)
            return;

        lock (_credentialGate)
        {
            lock (_stateGate)
            {
                if (_sessionGeneration != expectedGeneration ||
                    !string.Equals(_sessionServerUrl, serverUrl, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(SelectedProfileId, profileId, StringComparison.Ordinal) ||
                    !string.Equals(_apiClient.ProfileToken, profileToken, StringComparison.Ordinal))
                {
                    return;
                }
            }

            try
            {
                _credentialStore.SaveCredential(serverUrl, "profile_id", profileId);
                _credentialStore.SaveCredential(serverUrl, "profile_token", profileToken);
            }
            catch (Exception ex)
            {
                try
                {
                    _credentialStore.DeleteCredential(serverUrl, "profile_id");
                    _credentialStore.DeleteCredential(serverUrl, "profile_token");
                }
                catch
                {
                    // Preserve the original persistence error.
                }
                ReportCredentialStoreFailure(ex);
            }
        }
    }

    private void DeletePersistedProfile(string serverUrl)
    {
        if (_credentialStore == null || string.IsNullOrWhiteSpace(serverUrl))
            return;

        lock (_credentialGate)
        {
            try
            {
                _credentialStore.DeleteCredential(serverUrl, "profile_id");
                _credentialStore.DeleteCredential(serverUrl, "profile_token");
            }
            catch (Exception ex)
            {
                ReportCredentialStoreFailure(ex);
            }
        }
    }

    private void DeletePersistedCredentials(string serverUrl, long clearedGeneration)
    {
        if (_credentialStore == null || string.IsNullOrWhiteSpace(serverUrl))
            return;

        lock (_credentialGate)
        {
            lock (_stateGate)
            {
                // A replacement session for the same server may have started while
                // the old session was clearing. Never delete the newer credentials.
                if (_sessionGeneration > clearedGeneration &&
                    string.Equals(_sessionServerUrl, serverUrl, StringComparison.OrdinalIgnoreCase) &&
                    RefreshToken != null)
                {
                    return;
                }
            }

            try
            {
                _credentialStore.DeleteAllForServer(serverUrl);
            }
            catch (Exception ex)
            {
                // The in-memory session has already been cleared. Do not resurrect it or
                // suppress logout because the OS credential vault is unavailable.
                ReportCredentialStoreFailure(ex);
            }
        }
    }

    private void ReportCredentialStoreFailure(Exception exception)
    {
        var handlers = CredentialStoreFailed;
        if (handlers == null)
            return;
        foreach (Action<Exception> handler in handlers.GetInvocationList())
        {
            try { handler(exception); }
            catch { }
        }
    }

    private static void RaiseSafely(Action? handlers)
    {
        if (handlers == null)
            return;
        foreach (Action handler in handlers.GetInvocationList())
        {
            try { handler(); }
            catch { }
        }
    }

    public void Dispose()
    {
        lock (_stateGate)
        {
            if (_disposed) return;
            _disposed = true;
            // Invalidate in-flight results without canceling the separate
            // authoritative read merely because a refresh rescheduled itself.
            _sessionGeneration++;
            CancelRefreshScheduleUnsafe();
        }
    }
}
