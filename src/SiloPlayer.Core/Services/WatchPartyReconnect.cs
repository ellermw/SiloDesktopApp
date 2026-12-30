namespace SiloPlayer.Core.Services;

/// <summary>Whether a watch party's connection tries again after its ticket was refused (docs/realtime-api.md, official #7004).</summary>
public static class WatchPartyReconnect
{
    // A signed-in viewer can retry after an unanswered renewal or a stale request, but
    // not when the server has already rejected the replay with the renewed credential.
    public static bool Ends(int statusCode, bool signedIn, bool refreshReplayRejected = false) =>
        statusCode is 403 or 404 or 409 or 410 || statusCode == 401 && (!signedIn || refreshReplayRejected);
}
