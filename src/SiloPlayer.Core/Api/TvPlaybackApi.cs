using System.Globalization;
using SiloPlayer.Core.Models.LiveTv;
using SiloPlayer.Core.Models.Playback;

namespace SiloPlayer.Core.Api;

/// <summary>
/// The account, profile or server changed since the owner of this call was captured. The call was
/// not made as anyone else, and asking again would not help.
/// </summary>
public sealed class TvPlayOwnerChangedException() : InvalidOperationException("The profile that started this channel is no longer signed in here.");

/// <summary>
/// The TV routes a live channel player calls. Every call names the identity it belongs to: a live
/// session is read, kept alive and stopped as the profile that started it, never as another.
/// </summary>
public sealed class TvPlaybackApi(SiloApiClient client)
{
    private const string Root = "/api/v2/tv";

    public Task<TvPlayCapabilities> CapabilitiesAsync(ApiIdentityContext owner, CancellationToken ct = default)
        => SendAsync<TvPlayCapabilities>(owner, HttpMethod.Get, Root + "/capabilities", null, ct);

    /// <summary>The installation a session start is checked against, as a playback start is.</summary>
    public async Task<string> InstallationIdAsync(ApiIdentityContext owner, CancellationToken ct = default)
        => (await SendAsync<PlaybackCapabilityV3>(owner, HttpMethod.Get, "/api/v2/playback/capabilities", null, ct).ConfigureAwait(false)).InstallationId;

    public Task<TvPlayChannelList> ChannelsAsync(ApiIdentityContext owner, TvPlayChannelQuery query, CancellationToken ct = default)
    {
        var parts = new List<string>();
        void Add(string name, string? value) { if (value != null) parts.Add(name + "=" + Uri.EscapeDataString(value)); }
        Add("around", query.Around);
        Add("limit", query.Limit.ToString(CultureInfo.InvariantCulture));
        Add("offset", query.Offset?.ToString(CultureInfo.InvariantCulture));
        Add("cursor", query.Cursor);
        Add("mode", query.Mode);
        return SendAsync<TvPlayChannelList>(owner, HttpMethod.Get, Root + "/channels?" + string.Join('&', parts), null, ct);
    }

    public Task<TvPlayChannel> ChannelAsync(ApiIdentityContext owner, string channelId, CancellationToken ct = default)
        => SendAsync<TvPlayChannel>(owner, HttpMethod.Get, Channel(channelId), null, ct);

    /// <summary>What the profile gets on the channel now. Starts nothing; safe to repeat.</summary>
    public Task<TvPlayTune> TuneAsync(ApiIdentityContext owner, string channelId, CancellationToken ct = default)
        => SendAsync<TvPlayTune>(owner, HttpMethod.Post, Channel(channelId) + "/tune", null, ct);

    /// <summary>One channel's program on air and the five after it.</summary>
    public Task<TvPlayOnNow> OnNowAsync(ApiIdentityContext owner, string channelId, CancellationToken ct = default)
        => SendAsync<TvPlayOnNow>(owner, HttpMethod.Get, Root + "/on-now?channel_id=" + Uri.EscapeDataString(channelId) + "&upcoming=5&limit=1", null, ct);

    public Task<TvPlaySession> StartSessionAsync(ApiIdentityContext owner, string channelId, TvPlaySessionStart start, CancellationToken ct = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["installation_id"] = start.InstallationId,
            ["player_instance_id"] = start.PlayerInstanceId,
            ["attempt_id"] = start.AttemptId,
            ["client_capabilities"] = start.ClientCapabilities,
        };
        if (start.ReplaceSessionId != null) body["replace_session_id"] = start.ReplaceSessionId;
        if (start.MaxTimeshiftWindowSeconds is { } window) body["max_timeshift_window_seconds"] = window;
        return SendAsync<TvPlaySession>(owner, HttpMethod.Post, Channel(channelId) + "/session", body, ct);
    }

    public Task<TvPlaySession> ReadSessionAsync(ApiIdentityContext owner, string sessionId, int? waitSeconds = null, CancellationToken ct = default)
        => SendAsync<TvPlaySession>(owner, HttpMethod.Get, Session(sessionId) +
            (waitSeconds is > 0 ? "?wait_seconds=" + Math.Min(10, waitSeconds.Value).ToString(CultureInfo.InvariantCulture) : ""), null, ct);

    /// <summary>
    /// Says the player is still watching and answers the session as it is now. <paramref name="stalls"/>
    /// are totals since the session began, given only to a server that said it takes them.
    /// </summary>
    public Task<TvPlaySession> HeartbeatAsync(ApiIdentityContext owner, string sessionId, bool paused, TvPlayStalls? stalls, CancellationToken ct = default)
    {
        var body = new Dictionary<string, object?> { ["is_paused"] = paused };
        if (stalls is { } totals)
        {
            body["stall_count"] = totals.Count;
            body["stalled_ms"] = totals.Ms;
        }
        return SendAsync<TvPlaySession>(owner, HttpMethod.Post, Session(sessionId) + "/heartbeat", body, ct);
    }

    /// <summary>Stops a session; one already gone is not an error.</summary>
    public async Task StopSessionAsync(ApiIdentityContext owner, string sessionId, bool release = false, CancellationToken ct = default)
    {
        Task Delete(string suffix) => Owned(owner, ct, () =>
            client.SendIdentityBoundNoContentAsync(owner, HttpMethod.Delete, Session(sessionId) + suffix, null, ct));
        try { await Delete(release ? "?release=true" : "").ConfigureAwait(false); }
        catch (ApiException error) when (release && error.StatusCode == 422)
        {
            // An older node refused the parameter and still holds the viewer's stream.
            await Delete("").ConfigureAwait(false);
        }
    }

    public Task SetFavoriteAsync(ApiIdentityContext owner, string channelId, bool favorite, CancellationToken ct = default)
        => Owned(owner, ct, () => client.SendIdentityBoundNoContentAsync(owner, favorite ? HttpMethod.Put : HttpMethod.Delete,
            Root + "/favorites/" + Uri.EscapeDataString(channelId), null, ct));

    private static string Channel(string id) => Root + "/channels/" + Uri.EscapeDataString(id);
    private static string Session(string id) => Root + "/sessions/" + Uri.EscapeDataString(id);

    private async Task<T> SendAsync<T>(ApiIdentityContext owner, HttpMethod method, string path, object? body, CancellationToken ct)
    {
        try { return await client.SendIdentityBoundRequestAsync<T>(owner, method, path, body, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !client.IsCurrentIdentityContext(owner)) { throw new TvPlayOwnerChangedException(); }
    }

    private async Task Owned(ApiIdentityContext owner, CancellationToken ct, Func<Task> call)
    {
        try { await call().ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !client.IsCurrentIdentityContext(owner)) { throw new TvPlayOwnerChangedException(); }
    }
}
