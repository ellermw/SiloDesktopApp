using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Auth;

namespace SiloPlayer.Core.Services;

public sealed class PasswordResetLookup
{
    public string Username { get; set; } = "";
    public string ServerName { get; set; } = "";
    public string ExpiresAt { get; set; } = "";
}
public sealed class PasswordResetCompletion
{
    public string Status { get; set; } = "";
    public string Username { get; set; } = "";
    public string LoginStatus { get; set; } = "";
    public LoginResponse? Tokens { get; set; }
}
public sealed class PasswordResetCapability { public string State { get; set; } = ""; }

/// <summary>Public recovery never inherits an account token or replays a spent link.</summary>
public sealed class PasswordRecovery
{
    private readonly AuthService _auth;
    private readonly SiloApiClient _client;
    private readonly long _generation;
    private readonly ApiRequestContext _context;
    private string? _verifiedToken;
    private bool _busy;
    private bool _legacyTransport;
    private bool _signInLinkAttempted;
    private string? _setPasswordToken;
    public bool NeedsReload { get; private set; }

    public PasswordRecovery(AuthService auth, SiloApiClient client)
    { _auth = auth; _client = client; _generation = auth.SessionGeneration; _context = client.CaptureContext(); }
    public PasswordPolicy Policy { get; private set; } = PasswordPolicy.Default;

    public async Task RefreshPolicyAsync(CancellationToken ct = default)
    {
        Check(ct);
        var policy = await new AuthApi(_client).ReadPasswordPolicyAsync(_context.BaseUrl, Policy, ct);
        Check(ct);
        Policy = policy;
    }

    private void Check(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_auth.SessionGeneration != _generation || !_client.IsCurrentContext(_context) || _client.AccessToken != null)
            throw new OperationCanceledException("Sign out before using a password reset link.");
    }
    /// <summary>Only a full selected-server WebUI reset URL is an activation route. Raw tokens belong in the form.</summary>
    public static bool TryParseActivation(string? argument, string selectedServer, out string link)
    {
        link = "";
        var candidate = argument?.Trim().Trim('"');
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https") || string.IsNullOrWhiteSpace(selectedServer)) return false;
        try
        {
            if (AccountLinkToken.LooksLikeLink(candidate, AccountLinkToken.SignInPage))
            {
                if (!TryParseSignInLink(candidate, selectedServer, out _)) return false;
            }
            else _ = ParseToken(candidate!, selectedServer);
            link = candidate!;
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or UriFormatException)
        {
            return false;
        }
    }
    /// <summary>
    /// Whether an activation argument is an http(s) reset link (fragment or old path form, any server), so the shell can
    /// hold it until a server is selected. This says nothing about whether the link is acceptable.
    /// </summary>
    public static bool IsResetLinkRoute(string? argument) => AccountLinkToken.LooksLikeLink(argument, AccountLinkToken.ResetPage) ||
        AccountLinkToken.LooksLikeLink(argument, AccountLinkToken.SignInPage);

    public static bool TryParseSignInLink(string? link, string server, out string token)
    {
        token = "";
        return Uri.TryCreate(link?.Trim().Trim('"'), UriKind.Absolute, out var address) &&
            address.Query.Length == 0 && address.Fragment.Length > 1 &&
            address.AbsolutePath.TrimEnd('/').EndsWith("/" + AccountLinkToken.SignInPage, StringComparison.Ordinal) &&
            AccountLinkToken.TryParse(link, AccountLinkToken.SignInPage, server, out token, out _);
    }

    private sealed class RedeemedSignInLink
    {
        public string? SetPasswordToken { get; set; }
        public string? Code { get; set; }
        public string? ServerAddress { get; set; }
        public int ExpiresIn { get; set; }
    }

    public async Task<(bool CanSetPassword, AppSetupCode? AppCode)> RedeemSignInLinkAsync(string link, CancellationToken ct = default)
    {
        Check(ct);
        if (_signInLinkAttempted || _busy || !TryParseSignInLink(link, _context.BaseUrl, out var token))
            throw new InvalidOperationException("Open an unused sign-in link from the selected server.");
        _signInLinkAttempted = true;
        RedeemedSignInLink result;
        try
        {
            result = await _client.PostUnauthenticatedAsync<RedeemedSignInLink>(_context.BaseUrl,
                "/api/v2/auth/sign-in-links/redeem", new { token }, ct);
        }
        catch (ApiException ex) when (ex.StatusCode == 404) { throw; }
        catch
        {
            // Never replay a one-use POST automatically. Other refusals can
            // leave the link valid, so a new press of Continue may try again.
            _signInLinkAttempted = false;
            throw;
        }
        Check(ct);
        var passwordToken = result.SetPasswordToken;
        if (!string.IsNullOrEmpty(passwordToken) && passwordToken.Length <= AccountLinkToken.MaxLength &&
            passwordToken.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) _setPasswordToken = passwordToken;

        AppSetupCode? code = null;
        if (result.Code is { } raw && result.ServerAddress is { } server)
        {
            var candidate = new AppSetupCode { Code = raw, ServerAddress = server, ExpiresIn = result.ExpiresIn };
            var expires = DateTimeOffset.UtcNow.AddSeconds(result.ExpiresIn);
            try
            {
                candidate.EnsureValid();
                var capability = await new SiloSyncApi(_client).GetCapabilityAsync(_context.BaseUrl, ct);
                candidate.ExpiresIn = (int)(expires - DateTimeOffset.UtcNow).TotalSeconds;
                if (capability.CanIssueAppCodes && candidate.ExpiresIn > 0) code = candidate;
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // A failed enrollment check never prevents the password route from working.
            }
        }
        Check(ct);
        if (_setPasswordToken == null && code == null)
            throw new InvalidDataException("The sign-in link offered no available recovery option.");
        return (_setPasswordToken != null, code);
    }

    public async Task SetSignInLinkPasswordAsync(string password, string confirmation, CancellationToken ct = default)
    {
        Check(ct);
        if (_busy || _setPasswordToken is not { } token) throw new InvalidOperationException("Open a new sign-in link to set a password.");
        if (NewPassword.Problem(password, confirmation, Policy) is { } problem) throw new ArgumentException(problem);
        _busy = true;
        try
        {
            await _client.PostUnauthenticatedNoContentAsync(_context.BaseUrl, "/api/v2/auth/sign-in-links/set-password",
                new { token, new_password = password }, ct);
            _setPasswordToken = null;
            Check(ct);
        }
        catch (ApiException ex) when (ex.StatusCode == 404)
        {
            _setPasswordToken = null;
            throw;
        }
        finally { _busy = false; }
    }

    public bool HasSignInPasswordChoice => _setPasswordToken != null;
    public void ForgetSignInLink() => _setPasswordToken = null;

    /// <summary>
    /// Accepts a current fragment link (<c>/reset-password#token</c>) or a legacy path link
    /// (<c>/reset-password/token</c>) on the selected server, or a bare token.
    /// </summary>
    public static string ParseToken(string value, string server)
    {
        if (AccountLinkToken.TryParse(value, AccountLinkToken.ResetPage, server, out var token, out var failure)) return token;
        throw new InvalidOperationException(failure == AccountLinkFailure.WrongServer
            ? "Use a reset link from the selected server."
            : "Paste a valid password reset link or token.");
    }
    public async Task<bool> CanRequestAsync(CancellationToken ct = default)
    {
        Check(ct);
        var result = await _client.GetUnauthenticatedAsync<PasswordResetCapability>("/api/v2/capabilities/password-reset", ct);
        Check(ct); return result.State == "available";
    }
    public async Task RequestAsync(string login, CancellationToken ct = default)
    {
        Check(ct);
        if (string.IsNullOrWhiteSpace(login)) throw new InvalidOperationException("Enter your username or email.");
        if (!await CanRequestAsync(ct)) throw new InvalidOperationException("Email recovery is unavailable. Ask your administrator for a reset link.");
        await _client.PostUnauthenticatedNoContentAsync(_context.BaseUrl, "/api/v2/password-resets", new { login = login.Trim() }, ct);
        Check(ct);
    }
    public async Task<PasswordResetLookup> LookupAsync(string link, CancellationToken ct = default)
    {
        Check(ct); _verifiedToken = null; _legacyTransport = false;
        var token = ParseToken(link, _context.BaseUrl);
        PasswordResetLookup result;
        try
        {
            // The token travels in the body so it never reaches a proxy's request line.
            result = await _client.PostUnauthenticatedAsync<PasswordResetLookup>(_context.BaseUrl,
                "/api/v2/password-resets/lookup", new Dictionary<string, object?> { ["token"] = token }, ct);
        }
        catch (ApiException ex) when (ex.StatusCode == 405)
        {
            // A server that predates the body operations answers 405 for the unregistered method at this path
            // (404 stays a dead link). Nothing was read or spent, so the idempotent path lookup is safe; the same
            // transport then carries the completion. The deprecated path form is still served by current servers.
            Check(ct);
            _legacyTransport = true;
            result = await _client.GetUnauthenticatedAsync<PasswordResetLookup>(_context.BaseUrl,
                $"/api/v2/password-resets/{Uri.EscapeDataString(token)}", ct);
        }
        Check(ct);
        if (string.IsNullOrWhiteSpace(result.Username) || string.IsNullOrWhiteSpace(result.ServerName) ||
            !DateTimeOffset.TryParse(result.ExpiresAt, out _)) throw new InvalidOperationException("The server returned an incomplete reset link.");
        _verifiedToken = token; NeedsReload = false;
        return result;
    }
    public async Task<PasswordResetCompletion> CompleteAsync(string link, string password, string confirmation, CancellationToken ct = default)
    {
        Check(ct);
        if (_busy || NeedsReload || _verifiedToken == null || _verifiedToken != ParseToken(link, _context.BaseUrl))
            throw new InvalidOperationException("Reload this link before saving a password.");
        if (NewPassword.Problem(password, confirmation, Policy) is { } problem)
            throw new InvalidOperationException(problem);
        _busy = true;
        try
        {
            // The write is sent once, over the transport the lookup established, and is never retried on another route.
            var result = _legacyTransport
                ? await _client.PostUnauthenticatedAsync<PasswordResetCompletion>(_context.BaseUrl,
                    $"/api/v2/password-resets/{Uri.EscapeDataString(_verifiedToken)}/complete",
                    new Dictionary<string, object?> { ["password"] = password }, ct)
                : await _client.PostUnauthenticatedAsync<PasswordResetCompletion>(_context.BaseUrl,
                    "/api/v2/password-resets/complete",
                    new Dictionary<string, object?> { ["token"] = _verifiedToken, ["password"] = password }, ct);
            Check(ct);
            NeedsReload = true; _verifiedToken = null;
            if (result.Status != "completed" || string.IsNullOrEmpty(result.Username))
                throw new InvalidOperationException("The server did not confirm the password change.");
            if (result.LoginStatus == "sign_in_required" && result.Tokens == null) return result;
            var pair = result.Tokens;
            if (result.LoginStatus != "signed_in" || pair == null || string.IsNullOrEmpty(pair.AccessToken) ||
                string.IsNullOrEmpty(pair.RefreshToken) || pair.User.Username != result.Username ||
                !_auth.CompleteRecoveryLogin(pair, _generation, _context.BaseUrl))
                throw new InvalidOperationException("Password changed. Sign in using the new password.");
            return result;
        }
        catch (ApiException ex) when (ex.ErrorCode == "validation_failed") { throw; }
        catch { NeedsReload = true; _verifiedToken = null; throw; }
        finally { _busy = false; }
    }
}
