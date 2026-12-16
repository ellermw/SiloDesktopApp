using SiloPlayer.Core.Models.Auth;

namespace SiloPlayer.Core.Api;

public sealed class SiloSyncApi(SiloApiClient client)
{
    private const string KeyPath = "/api/v2/auth/keys";
    private const string PreapprovalPath = "/api/v2/auth/device/preapprovals";

    public async Task<AppKeyCapability> GetCapabilityAsync(string server, CancellationToken ct = default)
    {
        try { return await client.GetUnauthenticatedAsync<AppKeyCapability>(server, KeyPath + "/capability", ct); }
        catch (ApiException error) when (error.StatusCode is 404 or 405 or 501)
        { return new() { State = "unsupported" }; }
    }

    public Task<AppKeySessionAccess> GetSessionAccessAsync(ApiRequestContext owner, CancellationToken ct = default)
        => client.SendRequestAsync<AppKeySessionAccess>(owner, HttpMethod.Get, KeyPath + "/session", null, ct);

    public Task<AppKeyList> GetKeysAsync(ApiRequestContext owner, CancellationToken ct = default)
        => client.SendRequestAsync<AppKeyList>(owner, HttpMethod.Get, KeyPath, null, ct);

    public Task<DevicePreapprovals> GetPreapprovalsAsync(ApiRequestContext owner, CancellationToken ct = default)
        => client.SendRequestAsync<DevicePreapprovals>(owner, HttpMethod.Get, PreapprovalPath, null, ct);

    public Task RevokeDeviceAsync(ApiRequestContext owner, string deviceId, CancellationToken ct = default)
        => DeleteAsync(owner, KeyPath + "/devices/" + Id(deviceId), ct);

    public Task WithdrawPreapprovalAsync(ApiRequestContext owner, string id, CancellationToken ct = default)
        => DeleteAsync(owner, PreapprovalPath + "/" + Id(id), ct);

    public Task DenyPendingAsync(ApiRequestContext owner, string id, CancellationToken ct = default)
        => client.SendNoContentRequestWithoutRefreshAsync(owner, HttpMethod.Post,
            KeyPath + "/pending/" + Id(id) + "/deny", new { }, ct);

    public Task ApprovePendingAsync(ApiRequestContext owner, string id, CancellationToken ct = default, string? profileProof = null)
        => SendWithOptionalProofAsync<object>(owner, KeyPath + "/pending/" + Id(id) + "/approve", ct, profileProof, allowNoContent: true);

    public async Task<AppSetupCode> IssueSessionCodeAsync(ApiRequestContext owner, CancellationToken ct = default, string? profileProof = null)
    {
        var code = await SendWithOptionalProofAsync<AppSetupCode>(owner, "/api/v2/auth/app-codes", ct, profileProof);
        code.EnsureValid();
        return code;
    }

    public async Task<AppSetupCode> IssueInvitationCodeAsync(string server, string token, string? username, string? email,
        CancellationToken ct = default)
    {
        var body = new Dictionary<string, object?> { ["token"] = token };
        if (!string.IsNullOrWhiteSpace(username)) body.Add("username", username);
        if (!string.IsNullOrWhiteSpace(email)) body.Add("email", email);
        var code = await client.PostUnauthenticatedAsync<AppSetupCode>(server, "/api/v2/invitations/app-code", body, ct);
        code.EnsureValid();
        return code;
    }

    private Task DeleteAsync(ApiRequestContext owner, string path, CancellationToken ct)
        => client.SendNoContentRequestWithoutRefreshAsync(owner, HttpMethod.Delete, path, null, ct);

    private static string Id(string id) => Guid.TryParseExact(id, "D", out var value)
        ? value.ToString("D") : throw new ArgumentException("A valid device ID is required.", nameof(id));

    private Task<T> SendWithOptionalProofAsync<T>(ApiRequestContext owner, string path, CancellationToken ct,
        string? profileProof, bool allowNoContent = false) => profileProof == null
        ? client.SendProfileManagementWithoutRefreshAsync<T>(owner, path, new { }, ct, allowNoContent)
        : client.SendCapturedProfileAsync<T>(client.CaptureProfileAuthority(owner,
            owner.ProfileId ?? throw new OperationCanceledException("The profile changed."), profileProof),
            HttpMethod.Post, path, new { }, ct, allowNoContent);
}
