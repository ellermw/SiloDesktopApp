using System.Security.Cryptography;

namespace SiloPlayer.Core.Services.DirectConnections;

/// <summary>
/// A node private key: 32 random bytes. It is a secret: <see cref="ToString"/> never shows it, and the only way out is the
/// hex form the engine helper receives on its standard input.
/// </summary>
public sealed class DirectNodePrivateKey : IDisposable
{
    public const int Length = 32;
    private readonly byte[] _bytes;

    internal DirectNodePrivateKey(byte[] bytes)
    {
        if (bytes.Length != Length) throw new ArgumentException("A node private key is 32 bytes.", nameof(bytes));
        _bytes = bytes;
    }

    /// <summary>64 lowercase hex digits, for the helper's <c>start</c> message only.</summary>
    internal string ToHex() => Convert.ToHexString(_bytes).ToLowerInvariant();

    internal static DirectNodePrivateKey Generate()
    {
        while (true)
        {
            var bytes = RandomNumberGenerator.GetBytes(Length);
            if (bytes.Any(b => b != 0)) return new(bytes);
        }
    }

    internal static DirectNodePrivateKey? TryParse(string? hex)
    {
        if (hex is not { Length: Length * 2 } || !hex.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'))) return null;
        var bytes = Convert.FromHexString(hex);
        return bytes.Any(b => b != 0) ? new(bytes) : null;
    }

    public void Dispose() => CryptographicOperations.ZeroMemory(_bytes);
    public override string ToString() => "DirectNodePrivateKey <redacted>";
}

/// <summary>
/// One node private key per server identity (<c>server_id</c>) and account, kept in Windows Credential Manager as
/// <c>SiloPlayer:direct-server:{server_id}:direct_node_key:{account}</c> (both escaped), so two saved addresses of one server share
/// a key and a server behind a reused address never gets another's. Each saved address also records the identities it reached
/// (<c>SiloPlayer:{serverUrl}:direct_server_identity</c>, one per line, not a secret) so <see cref="CredentialStore.DeleteAllForServer"/>
/// can find every key made through it. A key is never written to <c>settings.json</c>, never logged and never reused for another server or account. The public
/// key is not computed here: the helper answers it.
/// </summary>
public sealed class DirectConnectionNodeKeyStore(ICredentialStore store)
{
    public const string KeyNamePrefix = "direct_node_key:";
    public const string ServerScopePrefix = "direct-server:";
    public const string ServerIdentityKey = "direct_server_identity";

    /// <summary>The credential "server" part of a server identity's keys, escaped so it holds no <c>:</c> or <c>*</c>.</summary>
    public static string ServerScope(string serverId)
    {
        if (string.IsNullOrWhiteSpace(serverId)) throw new ArgumentException("A server identity is required.", nameof(serverId));
        return ServerScopePrefix + Uri.EscapeDataString(serverId);
    }

    /// <summary>The credential key for <paramref name="accountId"/>, escaped so it cannot reach another account's name.</summary>
    public static string KeyName(string accountId)
    {
        if (string.IsNullOrWhiteSpace(accountId)) throw new ArgumentException("An account is required.", nameof(accountId));
        return KeyNamePrefix + Uri.EscapeDataString(accountId);
    }

    /// <summary>The saved key, or a new one saved first. A damaged saved value is replaced. Records the address's identity.</summary>
    public DirectNodePrivateKey GetOrCreate(string serverUrl, string serverId, string accountId)
    {
        RememberIdentity(serverUrl, serverId);
        var saved = DirectNodePrivateKey.TryParse(store.LoadCredential(ServerScope(serverId), KeyName(accountId)));
        return saved ?? Replace(serverUrl, serverId, accountId);
    }

    /// <summary>Makes and saves a new key (<c>direct_node_key_conflict</c>, or no usable key saved).</summary>
    public DirectNodePrivateKey Replace(string serverUrl, string serverId, string accountId)
    {
        RememberIdentity(serverUrl, serverId);
        var key = DirectNodePrivateKey.Generate();
        try { store.SaveCredential(ServerScope(serverId), KeyName(accountId), key.ToHex()); }
        catch { key.Dispose(); throw; }
        return key;
    }

    /// <summary>Sign-out: this account's key for this server identity.</summary>
    public void Delete(string serverId, string accountId) => store.DeleteCredential(ServerScope(serverId), KeyName(accountId));

    /// <summary>The identities a saved address reached, as <see cref="RememberIdentity"/> records them.</summary>
    public static IReadOnlyList<string> ReadIdentities(string? record)
        => string.IsNullOrEmpty(record) ? [] : record.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private void RememberIdentity(string serverUrl, string serverId)
    {
        if (serverId.Contains('\n') || serverId.Contains('\r')) throw new ArgumentException("Not a server identity.", nameof(serverId));
        var known = ReadIdentities(store.LoadCredential(serverUrl, ServerIdentityKey));
        if (known.Contains(serverId, StringComparer.Ordinal)) return;
        // Bounded: the oldest identity is forgotten first (its keys are already gone if it was signed out).
        store.SaveCredential(serverUrl, ServerIdentityKey, string.Join("\n", known.Append(serverId).TakeLast(MaxIdentitiesPerAddress)));
    }

    public const int MaxIdentitiesPerAddress = 8;
}
