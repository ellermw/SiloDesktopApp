namespace SiloPlayer.Core.Models.Auth;

public sealed class DeviceLoginCapability
{
    /// <summary>Null when the answer does not mention binding, which is not an explicit refusal.</summary>
    public bool? SessionBinding { get; set; }

    /// <summary>"available" when this server takes device sign-ins.</summary>
    public string? State { get; set; }
}

/// <summary>
/// Response from <c>POST /api/v2/auth/device/start</c> — kicks off a device login
/// flow where device A displays a short code that the user enters on device B
/// (this client, when acting as the approver).
/// </summary>
public class DeviceLoginStartResponse
{
    public string DeviceCode { get; set; } = "";
    public string UserCode { get; set; } = "";
    public string MatchCode { get; set; } = "";
    public string VerificationUri { get; set; } = "";
    public string VerificationUriComplete { get; set; } = "";
    public string ExpiresAt { get; set; } = "";
    public int ExpiresIn { get; set; }
    public int Interval { get; set; }
    public string DeviceName { get; set; } = "";
    public string DevicePlatform { get; set; } = "";
    public string ClientPurpose { get; set; } = "";
    public bool Temporary { get; set; }
}

/// <summary>
/// Response from <c>GET /api/v2/auth/device?token=|code=</c> — describes a pending
/// device login request so the approver can review the device details before
/// approving or denying.
/// </summary>
public class DeviceLoginLookupResponse
{
    /// <summary>Public setup hash; manual approvers still compare every request's code.</summary>
    public string? Binding { get; set; }
    /// <summary>One of: pending, approved, denied, consumed, canceled, expired.</summary>
    public string Status { get; set; } = "";
    public string? UserCode { get; set; }
    public string? MatchCode { get; set; }
    public string? DeviceName { get; set; }
    public string? DevicePlatform { get; set; }
    public string? IpAddressHint { get; set; }
    public string? ExpiresAt { get; set; }
    public string? ClientPurpose { get; set; }
    public bool Temporary { get; set; }
    /// <summary>When the device opened the request (RFC 3339); shown as "requested 5m ago".</summary>
    public string? RequestedAt { get; set; }
    /// <summary>The server display name the approver signs the device in to.</summary>
    public string? ServerName { get; set; }
}

/// <summary>
/// Request body for <c>POST /api/v2/auth/device/approve</c> and
/// <c>POST /api/v2/auth/device/deny</c>. Exactly one of Token (browser_code)
/// or Code (user_code) should be provided — matches the webui payload.
/// </summary>
public class DeviceDecisionRequest
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Token { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Code { get; set; }
}

/// <summary>
/// Response from <c>POST /api/v2/auth/device/poll</c> — the originating device
/// polls this to collect its tokens once an approver has accepted the request.
/// Used by desktop phone sign-in and the separate temporary SiloCast handoff.
/// </summary>
public class DeviceLoginPollResponse
{
    public string Status { get; set; } = "";
    public int PollAfter { get; set; }
    public LoginResponse? Tokens { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? AccessToken => Tokens?.AccessToken;
    [System.Text.Json.Serialization.JsonIgnore]
    public string? RefreshToken => Tokens?.RefreshToken;
    [System.Text.Json.Serialization.JsonIgnore]
    public int? ExpiresIn => Tokens?.ExpiresIn;
    [System.Text.Json.Serialization.JsonIgnore]
    public UserInfo? User => Tokens?.User;
    /// <summary>
    /// True when the tokens can open a session: both tokens, a positive lifetime to
    /// schedule the refresh from, and an account id. An omitted <c>user</c> still
    /// deserializes as an empty account, so a non-null <see cref="User"/> proves nothing.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasUsableTokens => !string.IsNullOrWhiteSpace(AccessToken) && !string.IsNullOrWhiteSpace(RefreshToken)
        && ExpiresIn > 0 && !string.IsNullOrWhiteSpace(User?.Id);
    public string? ProfileId { get; set; }
    public string? ProfileToken { get; set; }
    public bool Temporary { get; set; }
    public string? SessionExpiresAt { get; set; }
}

/// <summary>Response to a device sign-in decision: the state after it (approved or denied).</summary>
public sealed class DeviceDecisionResult
{
    public string Status { get; set; } = "";
}
