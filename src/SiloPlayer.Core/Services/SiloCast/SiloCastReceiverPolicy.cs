using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace SiloPlayer.Core.Services.SiloCast;

/// <summary>
/// Receiver decisions about which phone connection may reuse a temporary playback identity without a new
/// approval, as the official Silo receiver decides them. A phone's device ID is self-reported, so it proves
/// nothing on its own.
/// </summary>
public static class SiloCastReceiverPolicy
{
    /// <summary>Official hello feature: the receiver issues <c>resumeToken</c> in <c>handoff_ready</c>, and the
    /// phone sends it back in a later <c>handoff_offer</c> to reuse that identity from a new connection.</summary>
    public const string ResumeTokenFeature = "resume_token";

    /// <summary>Features this receiver lists in its hello.</summary>
    public static readonly IReadOnlyList<string> ReceiverFeatures = [ResumeTokenFeature];

    public static bool ListsFeature(JsonObject? hello, string feature) =>
        hello?["features"] is JsonArray features &&
        features.Any(value => value is JsonValue text && text.TryGetValue<string>(out var name) && name == feature);

    /// <summary>
    /// An offer matching the active identity's server, profile and device ID reuses it without another approval
    /// only from the connection that completed its handoff, or with the resume token issued to that connection.
    /// </summary>
    public static bool MayReuseIdentity(bool offerMatchesIdentity, Guid? identityConnection, Guid connection,
        string? issuedResumeToken, string? offeredResumeToken)
    {
        if (!offerMatchesIdentity) return false;
        if (identityConnection == connection) return true;
        if (string.IsNullOrEmpty(issuedResumeToken) || string.IsNullOrEmpty(offeredResumeToken)) return false;
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(issuedResumeToken), Encoding.UTF8.GetBytes(offeredResumeToken));
    }

    /// <summary>256 random bits as 64 lowercase hex characters, the same shape the official receiver issues.</summary>
    public static string NewResumeToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
}
