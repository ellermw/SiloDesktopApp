using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Models.Sessions;

namespace SiloPlayer.Core.Api;

public partial class AuthApi(SiloApiClient client)
{
    public ApiRequestContext CaptureContext() => client.CaptureContext();
    public bool IsCurrentContext(ApiRequestContext context) => client.IsCurrentContext(context);
    public CapturedProfileAuthority CapturePrimaryAuthority(ApiRequestContext owner, Profile primary, string? proof)
        => client.CapturePrimaryAuthority(owner, primary, proof);
    public Task<VerifyPinResponse> VerifyPinAsync(ApiRequestContext owner, string profileId, string pin, CancellationToken ct = default)
        => client.VerifyProfilePinForManagementAsync(owner, profileId, pin, ct);
    public Task<Profile> CreateProfileAsync(CapturedProfileAuthority authority, CreateProfileRequest request, CancellationToken ct = default)
        => client.WithResolvedAvatar(() => client.SendCapturedProfileAsync<Profile>(authority, HttpMethod.Post, "/api/v2/profiles", ProfileBody(request, false), ct));
    public Task<Profile> UploadProfileAvatarAsync(CapturedProfileAuthority authority, string profileId,
        string fileName, byte[] bytes, string contentType, CancellationToken ct = default)
        => client.WithResolvedAvatar(() => client.UploadCapturedProfileAsync<Profile>(authority, $"/api/v2/profiles/{Uri.EscapeDataString(profileId)}/avatar", fileName, bytes, contentType, ct));
    public Task<LoginResponse> LoginAsync(string username, string password, CancellationToken ct = default)
        => LoginAsync(username, password, provider: null, ct);

    public Task<LoginResponse> LoginAsync(string username, string password, string? provider, CancellationToken ct = default)
        => LoginAsync(client.BaseUrl, username, password, provider, ct);

    public Task<LoginResponse> LoginAsync(string baseUrl, string username, string password, string? provider, CancellationToken ct = default)
        => client.PostUnauthenticatedAsync<LoginResponse>(baseUrl, "/api/v2/auth/login", new LoginRequest
        {
            Username = username,
            Password = password,
            Provider = string.IsNullOrWhiteSpace(provider) ? null : provider
        }, ct);

    public Task<RefreshResponse> RefreshAsync(string refreshToken, CancellationToken ct = default)
        => RefreshAsync(client.BaseUrl, refreshToken, ct);

    public Task<RefreshResponse> RefreshAsync(string baseUrl, string refreshToken, CancellationToken ct = default)
        => client.PostUnauthenticatedAsync<RefreshResponse>(baseUrl, "/api/v2/auth/refresh", new RefreshRequest { RefreshToken = refreshToken }, ct);

    public Task<ProfilesResponse> GetProfilesAsync(CancellationToken ct = default)
        => client.WithResolvedAvatars(() => client.GetAsync<ProfilesResponse>("/api/v2/profiles", ct));

    public async Task<List<PlaybackSessionSummary>> GetHouseholdSessionsAsync(CancellationToken ct = default)
    {
        var response = await client.GetAsync<JsonObject>("/api/v2/profiles/household/sessions", ct);
        var result = new List<PlaybackSessionSummary>();
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            NumberHandling = JsonNumberHandling.AllowReadingFromString,
        };
        foreach (var item in response["items"]?.AsArray() ?? throw new JsonException("Missing household sessions."))
        {
            var row = item?.AsObject() ?? throw new JsonException("Invalid household session.");
            // This UI model is also used by legacy admin reads. Adapt the v2 resource
            // name and string identifiers only at this verified v2 boundary.
            row["session_id"] = row["id"]?.DeepClone();
            result.Add(row.Deserialize<PlaybackSessionSummary>(options) ?? throw new JsonException("Invalid household session."));
        }
        return result;
    }

    public Task<VerifyPinResponse> VerifyPinAsync(string profileId, string pin, CancellationToken ct = default)
        => client.PostAsync<VerifyPinResponse>($"/api/v2/profiles/{Uri.EscapeDataString(profileId)}/verify-pin", new VerifyPinRequest { Pin = pin }, ct);

    public Task<Profile> CreateProfileAsync(string name, string? pin = null, bool isChild = false, CancellationToken ct = default)
        => CreateProfileAsync(new CreateProfileRequest
        {
            Name = name,
            Pin = string.IsNullOrWhiteSpace(pin) ? null : pin,
            IsChild = isChild,
        }, ct);

    public Task<Profile> CreateProfileAsync(CreateProfileRequest request, CancellationToken ct = default)
        => BeginProfileEdit().SaveAsync(null, request, ct);

    public Task DeleteProfileAsync(string profileId, CancellationToken ct = default)
        => client.DeleteAsync($"/api/v2/profiles/{Uri.EscapeDataString(profileId)}", ct);

    /// <summary>
    /// Updates a profile's name and optional PIN. Pass an empty string for
    /// <paramref name="pin"/> to clear the existing PIN (webui parity with
    /// the "Remove PIN" toggle in the profile editor). Pass null to leave it
    /// unchanged.
    /// </summary>
    public Task<Profile> UpdateProfileAsync(string profileId, string name, string? pin, CancellationToken ct = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["name"] = name,
        };
        // Send pin explicitly so server can tell "clear" ("") from "unchanged" (missing).
        if (pin != null) body["pin"] = pin.Length == 0 ? null : pin;
        return client.WithResolvedAvatar(() => client.PatchAsync<Profile>($"/api/v2/profiles/{Uri.EscapeDataString(profileId)}", body, ct));
    }

    public Task<Profile> UpdateProfileAsync(string profileId, CreateProfileRequest request, CancellationToken ct = default)
        => BeginProfileEdit().SaveAsync(profileId, request, ct);

    private static Dictionary<string, object?> ProfileBody(CreateProfileRequest request, bool updating)
    {
        var body = new Dictionary<string, object?>
        {
            ["name"] = request.Name,
            ["is_child"] = request.IsChild,
            ["library_restrictions_enabled"] = !request.IsPrimary && request.LibraryRestrictionsEnabled,
            ["allowed_library_ids"] = request.IsPrimary ? Array.Empty<string>() : request.AllowedLibraryIds.Select(id => id.ToString(CultureInfo.InvariantCulture)).ToArray(),
        };
        if (!string.IsNullOrEmpty(request.MaxContentRating)) body["max_content_rating"] = request.MaxContentRating;
        else if (updating) body["max_content_rating"] = null;
        if (request.MaxAdvisoryAgeSupported)
        {
            if (request.MaxAdvisoryAge.HasValue || updating) body["max_advisory_age"] = request.MaxAdvisoryAge;
            if (request.RequireAdvisoryAgeSupported)
                body["require_advisory_age"] = request.MaxAdvisoryAge.HasValue && request.RequireAdvisoryAge;
        }
        if (request.RequestsAllowedSupported) body["requests_allowed"] = request.RequestsAllowed;
        if (request.ExcludedTagsSupported && request.ExcludedTags != null) body["excluded_tags"] = request.ExcludedTags.ToArray();
        if (request.Avatar != null)
            body["avatar"] = updating && request.Avatar.Length == 0 ? null : request.Avatar;
        if (!string.IsNullOrEmpty(request.Pin)) body["pin"] = request.Pin;
        else if (updating && request.Pin != null) body["pin"] = null;
        if (!string.IsNullOrEmpty(request.MaxPlaybackQuality)) body["max_playback_quality"] = request.MaxPlaybackQuality;
        else if (updating) body["max_playback_quality"] = null;
        return body;
    }

    public Task<Profile> UploadProfileAvatarAsync(
        string profileId,
        string fileName,
        byte[] fileBytes,
        string contentType,
        CancellationToken ct = default)
        => BeginProfileEdit().UploadProfileAvatarAsync(profileId, fileName, fileBytes, contentType, ct);

    public Task<Profile> DeleteProfileAvatarAsync(Profile profile, CancellationToken ct = default)
        => BeginProfileEdit().DeleteProfileAvatarAsync(profile, ct);

    public ProfileEditSession BeginProfileEdit() => new(client);

    /// <summary>Reconnects retire requests, not the open editor. Never use the comparison key as request credentials.</summary>
    public sealed class ProfileEditSession
    {
        private readonly SiloApiClient _client;
        private readonly ApiRequestContext _authority;

        internal ProfileEditSession(SiloApiClient client)
        {
            _client = client;
            _authority = client.CaptureTransportStableContext().Authority;
        }

        public bool IsCurrent => _client.CaptureTransportStableContext().Authority == _authority;

        private ApiRequestContext CurrentRequest(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var (request, authority) = _client.CaptureTransportStableContext();
            if (authority != _authority) throw new OperationCanceledException("Profile response authority changed.", ct);
            return request;
        }

        private async Task<Profile> WriteAsync(Func<ApiRequestContext, Task<Profile>> send, CancellationToken ct)
        {
            var profile = await send(CurrentRequest(ct)).ConfigureAwait(false);
            CurrentRequest(ct);
            profile.AvatarUrl = SiloApiClient.ResolveServerUrl(profile.AvatarUrl, _authority.BaseUrl);
            return profile;
        }

        /// <summary>Exclusions are replaced as a whole. Check the opening list before sending an edit.</summary>
        public async Task<bool> ExclusionsUnchangedAsync(Profile opening, CancellationToken ct = default)
        {
            var list = await _client.SendRequestAsync<ProfilesResponse>(CurrentRequest(ct), HttpMethod.Get, "/api/v2/profiles", null, ct).ConfigureAwait(false);
            CurrentRequest(ct);
            var current = list.Profiles.FirstOrDefault(profile => profile.Id == opening.Id);
            return list.ExcludedTagsSupported && current != null &&
                (current.ExcludedTags ?? []).SequenceEqual(opening.ExcludedTags ?? [], StringComparer.Ordinal);
        }

        public Task<Profile> SaveAsync(string? profileId, CreateProfileRequest request, CancellationToken ct = default)
            => WriteAsync(context => _client.SendRequestAsync<Profile>(context,
                profileId == null ? HttpMethod.Post : HttpMethod.Patch,
                profileId == null ? "/api/v2/profiles" : $"/api/v2/profiles/{Uri.EscapeDataString(profileId)}",
                ProfileBody(request, updating: profileId != null), ct), ct);

        public Task<Profile> UploadProfileAvatarAsync(string profileId, string fileName, byte[] fileBytes,
            string contentType, CancellationToken ct = default)
            => WriteAsync(context => _client.PutMultipartAsync<Profile>(context,
                $"/api/v2/profiles/{Uri.EscapeDataString(profileId)}/avatar", "avatar", fileName, fileBytes, contentType, ct), ct);

        /// <summary>
        /// The server answers 204 (official <c>deleteProfileAvatar</c>), so read the profile again as the web does.
        /// A failed read is not a failed removal: return <paramref name="profile"/> without its avatar.
        /// </summary>
        public async Task<Profile> DeleteProfileAvatarAsync(Profile profile, CancellationToken ct = default)
        {
            await _client.SendNoContentRequestAsync(CurrentRequest(ct), HttpMethod.Delete,
                $"/api/v2/profiles/{Uri.EscapeDataString(profile.Id)}/avatar", null, ct);
            var readback = CurrentRequest(ct);
            ProfilesResponse? list = null;
            try
            {
                list = await _client.SendRequestAsync<ProfilesResponse>(readback, HttpMethod.Get, "/api/v2/profiles", null, ct);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && !_client.IsCurrentContext(readback) && IsCurrent)
            {
                // Reconnect retired the GET, not the editor. The DELETE already succeeded.
            }
            catch (Exception ex) when (ex is ApiException or HttpRequestException or IOException or JsonException
                or InvalidDataException or InvalidOperationException { InnerException: ArgumentException }
                or TimeoutException or TaskCanceledException { InnerException: TimeoutException }) { }

            var current = list?.Profiles?.FirstOrDefault(candidate => candidate?.Id == profile.Id);
            if (current != null) current.AvatarUrl = SiloApiClient.ResolveServerUrl(current.AvatarUrl, _authority.BaseUrl);
            CurrentRequest(ct);
            if (current != null) return current;
            profile.Avatar = "";
            profile.AvatarUrl = null;
            profile.AvatarSource = "none";
            return profile;
        }
    }

    // ===== Signup =====

    public Task<LoginResponse> SignupAsync(SignupRequest request, CancellationToken ct = default)
        => SignupAsync(client.BaseUrl, request, ct);

    public Task<LoginResponse> SignupAsync(string baseUrl, SignupRequest request, CancellationToken ct = default)
        => client.PostUnauthenticatedAsync<LoginResponse>(baseUrl, "/api/v2/auth/signup", request, ct);

    public Task<PasswordPolicy> GetPasswordPolicyAsync(CancellationToken ct = default)
        => ReadPasswordPolicyAsync(client.BaseUrl, PasswordPolicy.Default, ct);

    public Task<PasswordPolicy> GetPasswordPolicyAsync(string baseUrl, CancellationToken ct = default)
        => ReadPasswordPolicyAsync(baseUrl, PasswordPolicy.Default, ct);

    internal async Task<PasswordPolicy> ReadPasswordPolicyAsync(string baseUrl, PasswordPolicy fallback, CancellationToken ct)
    {
        try
        {
            return await client.GetUnauthenticatedAsync<PasswordPolicy>(baseUrl, "/api/v2/auth/password-policy", ct)
                .ConfigureAwait(false) ?? fallback;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // The public route is optional, including on older servers. The server still validates writes.
            return fallback;
        }
    }

    public Task<SignupStatusResponse> GetSignupStatusAsync(CancellationToken ct = default)
        => client.GetUnauthenticatedAsync<SignupStatusResponse>("/api/v2/auth/signup", ct);

    // ===== Emailed invitations =====

    public Task<InvitationCapabilitiesResponse> GetInvitationCapabilitiesAsync(CancellationToken ct = default)
        => client.GetUnauthenticatedAsync<InvitationCapabilitiesResponse>("/api/v2/invitations/capabilities", ct);

    /// <summary>
    /// Reads an invitation over the transport the server supports and reports which one it used, so acceptance
    /// follows the same transport. Servers that advertise <c>token_in_body</c> never see the token in a URL;
    /// servers that omit it (or lack the capability route) are read through the deprecated path form.
    /// A 404 from a lookup is always a dead invitation, never a hint that the server is old.
    /// </summary>
    public async Task<(InvitationLookupResponse Invitation, bool TokenInBody)> LookupInvitationAsync(string token, CancellationToken ct = default)
    {
        var capabilities = await TryGetInvitationCapabilitiesAsync(ct).ConfigureAwait(false);
        if (capabilities != null &&
            !string.Equals(capabilities.State, "available", StringComparison.Ordinal))
            throw new InvalidOperationException("Invitation acceptance is unavailable.");
        var tokenInBody = capabilities?.TokenInBody == true;
        var invitation = tokenInBody
            ? await LookupInvitationLinkAsync(token, ct).ConfigureAwait(false)
            : await GetInvitationAsync(token, ct).ConfigureAwait(false);
        return (invitation, tokenInBody);
    }

    private async Task<InvitationCapabilitiesResponse?> TryGetInvitationCapabilitiesAsync(CancellationToken ct)
    {
        try { return await GetInvitationCapabilitiesAsync(ct).ConfigureAwait(false); }
        // No capability route at all: a server from before the capability existed. Anything else (transport, 5xx)
        // is a real failure the caller reports rather than silently downgrading to a URL-token request.
        catch (ApiException ex) when (ex.StatusCode is 404 or 405) { return null; }
    }

    /// <summary><c>POST /api/v2/invitations/lookup</c> with <c>{ token }</c>: an idempotent read.</summary>
    public Task<InvitationLookupResponse> LookupInvitationLinkAsync(string token, CancellationToken ct = default)
        => client.PostUnauthenticatedAsync<InvitationLookupResponse>(
            "/api/v2/invitations/lookup",
            new Dictionary<string, object?> { ["token"] = token },
            ct);

    /// <summary><c>POST /api/v2/invitations/accept</c> with <c>{ token, password, email? }</c>. Never replayed by this layer.</summary>
    public async Task<InvitationAcceptanceResponse> AcceptInvitationLinkAsync(string token, string password, string? email = null, CancellationToken ct = default)
    {
        var body = new Dictionary<string, object?> { ["token"] = token };
        if (email != null) body["email"] = email;
        body["password"] = password;
        return ConfirmAcceptance(await client.PostUnauthenticatedAsync<InvitationAcceptanceResponse>("/api/v2/invitations/accept", body, ct));
    }

    /// <summary>Accepts through the lookup's transport: the body operation, or the deprecated path form on older servers.</summary>
    public Task<InvitationAcceptanceResponse> AcceptInvitationAsync(
        string token, string password, string? email, bool tokenInBody, CancellationToken ct = default)
        => tokenInBody
            ? AcceptInvitationLinkAsync(token, password, email, ct)
            : AcceptInvitationAsync(token, password, email, ct);

    /// <summary>Deprecated path-token lookup, kept for servers that predate <c>token_in_body</c>.</summary>
    public Task<InvitationLookupResponse> GetInvitationAsync(string token, CancellationToken ct = default)
        => client.GetUnauthenticatedAsync<InvitationLookupResponse>(
            $"/api/v2/invitations/{Uri.EscapeDataString(token)}", ct);

    /// <summary>Deprecated path-token acceptance, kept for servers that predate <c>token_in_body</c>.</summary>
    public Task<InvitationAcceptanceResponse> AcceptInvitationAsync(string token, string password, CancellationToken ct = default)
        => AcceptInvitationAsync(token, password, null, ct);

    /// <summary>Deprecated path-token acceptance with the address a link invitation asks for.</summary>
    public async Task<InvitationAcceptanceResponse> AcceptInvitationAsync(string token, string password, string? email, CancellationToken ct = default)
    {
        var body = new Dictionary<string, object?>();
        if (email != null) body["email"] = email;
        body["password"] = password;
        return ConfirmAcceptance(await client.PostUnauthenticatedAsync<InvitationAcceptanceResponse>(
            $"/api/v2/invitations/{Uri.EscapeDataString(token)}/accept", body, ct));
    }

    private static InvitationAcceptanceResponse ConfirmAcceptance(InvitationAcceptanceResponse response)
    {
        if (response.Status != "accepted" || string.IsNullOrWhiteSpace(response.Username))
            throw new InvalidDataException("The invitation acceptance result could not be confirmed.");
        return response;
    }

    // ===== Setup =====

    public Task<SetupStatusResponse> GetSetupStatusAsync(CancellationToken ct = default)
        => client.GetUnauthenticatedAsync<SetupStatusResponse>("/api/v2/system/setup", ct);

    // ===== Auth Providers =====

    public async Task<List<AuthProvider>> GetAuthProvidersAsync(CancellationToken ct = default)
        => (await client.GetUnauthenticatedAsync<AuthProvidersResponse>("/api/v2/auth/providers", ct)).Providers;

    public Task<ServerIdentity> GetServerIdentityAsync(string serverBase, CancellationToken ct = default)
    {
        if (client.BaseUrl != serverBase) throw new OperationCanceledException("The selected server changed.");
        return client.GetUnauthenticatedAsync<ServerIdentity>("/api/v2/system/identity", ct);
    }

    public Task<OAuthCompleteResponse> CompleteOAuthAsync(string code, CancellationToken ct = default)
        => CompleteOAuthAsync(client.BaseUrl, code, ct);

    public Task<OAuthCompleteResponse> CompleteOAuthAsync(string baseUrl, string code, CancellationToken ct = default)
        => client.PostUnauthenticatedAsync<OAuthCompleteResponse>(baseUrl, "/api/v2/auth/oauth/complete",
            new Dictionary<string, object?> { ["code"] = code }, ct);

    public Task<OAuthCompleteResponse> CompleteNativeOAuthAsync(string baseUrl, string code, string codeVerifier, CancellationToken ct = default)
        => client.PostUnauthenticatedAsync<OAuthCompleteResponse>(baseUrl, "/api/v2/auth/oauth/complete",
            new Dictionary<string, object?> { ["code"] = code, ["code_verifier"] = codeVerifier }, ct);

    public Task DeviceCancelAsync(string baseUrl, string deviceCode, CancellationToken ct = default)
        => client.PostUnauthenticatedNoContentAsync(baseUrl, "/api/v2/auth/device/cancel", new { device_code = deviceCode }, ct);

    // ===== Device Login (originating device and manual approver) =====
    //
    // Used by the Activate Device page. Device A calls /device/start, displays a
    // short user_code (e.g. "ABCD-EFGH") to the user, then polls /device/poll until
    // an approver signs in on device B, calls /device (lookup) to review the pending
    // request, and confirms with /device/approve or /device/deny.
    //
    // Normal phone sign-in uses DeviceLoginSetup to keep a bound start and every
    // poll together. These public overloads deliberately retain unbound behavior.

    public Task<DeviceLoginCapability> GetDeviceLoginCapabilityAsync(string baseUrl, CancellationToken ct = default)
        => DeviceBootstrapAsync(() => client.GetUnauthenticatedAsync<DeviceLoginCapability>(baseUrl, "/api/v2/auth/device/capability", ct), ct);

    public Task<DeviceLoginStartResponse> DeviceStartAsync(string? deviceName = null, string? devicePlatform = null, CancellationToken ct = default)
        => DeviceStartAsync(client.BaseUrl, deviceName, devicePlatform, ct);

    public Task<DeviceLoginStartResponse> DeviceStartAsync(string baseUrl, string? deviceName, string? devicePlatform, CancellationToken ct = default)
        => DeviceStartAsync(baseUrl, deviceName, devicePlatform, binding: null, ct);

    internal Task<DeviceLoginStartResponse> DeviceStartAsync(string baseUrl, string? deviceName, string? devicePlatform, string? binding, CancellationToken ct)
    {
        var body = new Dictionary<string, object?> { ["device_name"] = deviceName ?? "", ["device_platform"] = devicePlatform ?? "" };
        if (binding is not null) body["binding"] = binding;
        return DeviceBootstrapAsync(() => client.PostDeviceBootstrapAsync<DeviceLoginStartResponse>(baseUrl, "/api/v2/auth/device/start", body, ct), ct);
    }

    /// <summary>
    /// Look up a pending device login request. Exactly one of <paramref name="token"/>
    /// (browser_code from a deep link) or <paramref name="code"/> (user-typed short code)
    /// should be provided. Mirrors the web ActivateDevice query params.
    /// </summary>
    public Task<DeviceLoginLookupResponse> DeviceLookupAsync(string? token, string? code, CancellationToken ct = default)
    {
        var qs = new List<string>();
        if (!string.IsNullOrEmpty(token)) qs.Add($"token={Uri.EscapeDataString(token)}");
        else if (!string.IsNullOrEmpty(code)) qs.Add($"code={Uri.EscapeDataString(code)}");
        var query = qs.Count > 0 ? "?" + string.Join("&", qs) : "";
        return client.GetUnauthenticatedAsync<DeviceLoginLookupResponse>($"/api/v2/auth/device{query}", ct);
    }

    public Task<DeviceLoginPollResponse> DevicePollAsync(string deviceCode, CancellationToken ct = default)
        => DevicePollAsync(client.BaseUrl, deviceCode, ct);

    public Task<DeviceLoginPollResponse> DevicePollAsync(string baseUrl, string deviceCode, CancellationToken ct = default)
        => DevicePollAsync(baseUrl, deviceCode, bindingSecret: null, ct);

    internal Task<DeviceLoginPollResponse> DevicePollAsync(string baseUrl, string deviceCode, string? bindingSecret, CancellationToken ct)
    {
        var body = new Dictionary<string, object?> { ["device_code"] = deviceCode };
        if (bindingSecret is not null) body["binding_secret"] = bindingSecret;
        return DeviceBootstrapAsync(() => client.PostDeviceBootstrapAsync<DeviceLoginPollResponse>(baseUrl, "/api/v2/auth/device/poll", body, ct), ct);
    }

    // Problem details/validation fields (and even problem codes) can echo request
    // values. Do not carry those values or an inner exception across this boundary.
    private static async Task<T> DeviceBootstrapAsync<T>(Func<Task<T>> send, CancellationToken ct)
    {
        try { return await send(); }
        catch (OperationCanceledException) { throw new OperationCanceledException("Device sign-in canceled.", ct); }
        catch (ApiException ex)
        {
            var code = ex.ErrorCode is "device_binding_mismatch" or "validation_failed" or "not_found" or "rate_limited"
                or "device_denied" or "device_expired" or "device_consumed" or "device_canceled" ? ex.ErrorCode : "device_login_failed";
            throw new ApiException(code, "The server could not complete device sign-in.", ex.StatusCode, retryAfterSeconds: ex.RetryAfterSeconds);
        }
        catch (HttpRequestException) { throw new HttpRequestException("Could not reach the device sign-in server."); }
        catch (Exception) { throw new InvalidOperationException("The server returned an invalid device sign-in response."); }
    }

    public Task DeviceApproveAsync(string? token, string? code, CancellationToken ct = default)
        => client.PostNoContentAsync("/api/v2/auth/device/approve",
            new DeviceDecisionRequest { Token = token, Code = code }, ct);

    public Task DeviceApproveHandoffAsync(string? token, string? code, CancellationToken ct = default)
        => client.PostNoContentAsync("/api/v2/auth/device/approve-handoff",
            new DeviceDecisionRequest { Token = token, Code = code }, ct);

    public Task DeviceDenyAsync(string? token, string? code, CancellationToken ct = default)
        => client.PostNoContentAsync("/api/v2/auth/device/deny",
            new DeviceDecisionRequest { Token = token, Code = code }, ct);

    // ===== Session Management =====

    public Task LogoutAsync(CancellationToken ct = default)
        => client.PostNoContentWithoutRefreshAsync("/api/v2/auth/logout", new Dictionary<string, object?>(), ct);

    public Task LogoutAsync(string baseUrl, string accessToken, CancellationToken ct = default)
        => client.PostNoContentWithBearerAsync(
            baseUrl,
            "/api/v2/auth/logout",
            accessToken,
            new Dictionary<string, object?>(),
            ct);

    /// <summary>Ends the administrator's viewing session this request is signed in with.</summary>
    public Task EndViewAsAsync(CancellationToken ct = default)
        => client.PostNoContentAsync("/api/v2/auth/impersonation/end", new Dictionary<string, object?>(), ct);

    public Task<UserInfo> GetMeAsync(CancellationToken ct = default)
        => client.GetAsync<UserInfo>("/api/v2/account/me", ct);

    public Task<UserInfo> GetMeAsync(string baseUrl, string accessToken, CancellationToken ct = default)
        => client.GetWithBearerAsync<UserInfo>(baseUrl, "/api/v2/account/me", accessToken, ct);

    public async Task<AuthSessionsResponse> GetSessionsAsync(CancellationToken ct = default)
        => new() { Sessions = await client.GetAllItemsAsync<AuthSession>("/api/v2/auth/sessions?limit=100", ct) };

    public Task<LoginSessionCapabilities> GetLoginSessionCapabilitiesAsync(CancellationToken ct = default)
        => client.GetAsync<LoginSessionCapabilities>("/api/v2/auth/sessions/capabilities", ct);

    public async Task<AuthSessionsResponse> GetSessionsPageAsync(string? cursor = null, CancellationToken ct = default)
    {
        var page = await client.GetAsync<AuthSessionsResponse>("/api/v2/auth/sessions?limit=50" +
            (cursor == null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)), ct);
        if (page.Page == null || page.Page.HasMore && string.IsNullOrWhiteSpace(page.Page.NextCursor))
            throw new InvalidDataException("Invalid session pagination. Reload the list.");
        return page;
    }

    public Task RevokeSessionAsync(string id, CancellationToken ct = default)
        => RevokeSessionAsync(client.CaptureContext(), id, ct);

    public Task RevokeSessionAsync(ApiRequestContext context, string id, CancellationToken ct = default)
        => client.SendNoContentRequestWithoutRefreshAsync(context, HttpMethod.Delete,
            $"/api/v2/auth/sessions/{Uri.EscapeDataString(id)}", null, ct);
}
