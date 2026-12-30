namespace SiloPlayer.Core.Services;

/// <summary>Whether a watch party's connection tries again after its ticket was refused (docs/realtime-api.md, official #7004).</summary>
public static class WatchPartyReconnect
{
    /// <param name="signedIn">
    /// The account is still signed in on this profile. A 401 is answered by renewing the token and asking again, so one that stands means the renewal was
    /// refused, which signs the account out, or got no answer, which the usual reconnect delay outlasts.
    /// </param>
    public static bool Ends(int statusCode, bool signedIn) => statusCode is 403 or 404 or 409 or 410 || statusCode == 401 && !signedIn;
}
