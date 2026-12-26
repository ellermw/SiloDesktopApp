using SiloPlayer.Core.Localization;

namespace SiloPlayer.Core.Services.LiveTv;

/// <summary>A sentence of the shared catalog, with the English it has there for a catalog without it.</summary>
public readonly record struct LiveText(string Key, string English)
{
    public string Localized => AppStrings.Get(Key, null, English);
}

/// <summary>What stands in place of the picture: a heading, what it means, and whether another try can help.</summary>
/// <param name="Detail">None where there is a wait to tell instead, or nothing more to say.</param>
public sealed record LiveMessage(LiveText Title, LiveText? Detail = null, bool Retry = false);

/// <summary>What a channel that did not start says.</summary>
public static class LiveRefusalText
{
    private static readonly LiveText NoStream = new("web.tv.live.refused.limit.title", "No stream is free");
    private static readonly LiveText DidNotStart = new("web.tv.live.refused.error.title", "The channel did not start");
    private static readonly LiveText CannotPlay = new("web.tv.live.refused.unsupported.title", "This channel cannot be played");
    private static readonly LiveText AtLimit = new("tv.live.refused.limit.conversion_limit",
        "This channel must be converted to play here, and your account or the server is at its limit. Stop a stream on another device, or try again later.");

    public static LiveMessage For(LiveRefusal refusal)
    {
        var message = Of(refusal);
        return refusal.Again ? message with { Retry = true } : message;
    }

    private static LiveMessage Of(LiveRefusal refusal) => refusal.Kind switch
    {
        LiveRefusalKind.StreamLimit => refusal.Limit switch
        {
            LiveStreamLimit.Source => new(NoStream, new("web.tv.live.refused.limit.source",
                "This channel's source is already playing as many channels as it can. Try again when someone stops watching, or pick a channel that is already on."), true),
            LiveStreamLimit.Server => new(NoStream, new("web.tv.live.refused.limit.server",
                "The server is already playing as many live channels as it is set up for. Try again when someone stops watching."), true),
            LiveStreamLimit.Account => new(NoStream, new("web.tv.live.refused.limit.account",
                "Your account has reached its stream limit. Stop a stream on another device, then try again."), true),
            // The server is at its limit when it is too busy, too.
            LiveStreamLimit.ConversionLimit or LiveStreamLimit.ConversionTooSlow => new(NoStream, AtLimit, true),
            // No stream that comes free would help: it waits for an administrator.
            LiveStreamLimit.ConversionOff => new(CannotPlay, new("tv.live.refused.limit.conversion_off",
                "This channel has to be converted to play here, and that is turned off for your account or this server. An administrator can turn it on.")),
            _ => new(NoStream, new("web.tv.live.refused.limit.unknown", "Try again when someone stops watching."), true),
        },
        LiveRefusalKind.Unsupported => new(CannotPlay, LiveEndText.Unsupported),
        LiveRefusalKind.Stopped => new(LiveEndText.Title, LiveEndText.StoppedByAdmin, true),
        LiveRefusalKind.RepeatingClip => new(new("web.tv.live.refused.repeatingClip.title", "The source isn’t sending this channel"), LiveEndText.RepeatingClip, true),
        LiveRefusalKind.SourceRefused => new(DidNotStart, new("error.tv_source_refused",
            "This channel can’t be played until an administrator changes its source.")),
        LiveRefusalKind.Denied => new(DidNotStart, new("error.permission_denied", "You don’t have permission to do that."), true),
        LiveRefusalKind.Unreachable => new(new("web.tv.live.refused.unreachable.title", "The server cannot be reached"),
            new("web.tv.live.refused.unreachable.body", "Check your connection. The channel picks up where it is when you try again."), true),
        LiveRefusalKind.Disabled => new(new("web.tv.live.refused.disabled.title", "Live channels are not available"),
            new("web.tv.live.refused.disabled.body", "They are turned off on this server.")),
        LiveRefusalKind.NotFound => ChannelGone,
        LiveRefusalKind.Unavailable when refusal.RetryAtMs == null => new(Unanswering,
            new("web.tv.live.refused.unavailable.gaveUp", "It has not answered for ten minutes, so this page has stopped trying. Try again later."), true),
        LiveRefusalKind.Unavailable => new(Unanswering),
        _ => new(DidNotStart, new("web.tv.live.refused.error.body", "Something went wrong while opening it."), true),
    };

    private static readonly LiveText Unanswering = new("web.tv.live.refused.unavailable.title", "The channel is not answering");

    public static LiveMessage ChannelGone { get; } = new(new("web.tv.player.channelGone.title", "This channel isn’t available"),
        new("web.tv.player.channelGone.body", "It may have been removed, or it isn’t part of this profile’s channels."));

    // A wait this long is told in minutes, not as "a moment".
    private const long LongWaitSeconds = 45;

    /// <summary>What a channel that is tried again by itself says meanwhile: "in a moment", or the minutes when its source asked for a long pause.</summary>
    public static string WaitText(long retryAtMs, long nowMs)
    {
        var wait = Math.Max(0, (long)Math.Ceiling((retryAtMs - nowMs) / 1000.0));
        if (wait < LongWaitSeconds)
            return AppStrings.Get("web.tv.live.refused.unavailable.body", null, "Trying again by itself in a moment.");
        var minutes = (wait + 59) / 60;
        var text = minutes.ToString("N0", AppStrings.FormatCulture);
        return AppStrings.Get("web.tv.live.refused.unavailable.wait", new Dictionary<string, object?> { ["count"] = minutes, ["count_text"] = text },
            minutes == 1 ? $"Its source asked for a pause. Trying again by itself in about {text} minute."
                : $"Its source asked for a pause. Trying again by itself in about {text} minutes.");
    }
}

/// <summary>What a channel whose session is over says.</summary>
public static class LiveEndText
{
    internal static readonly LiveText Title = new("web.tv.live.ended.title", "The channel stopped");
    internal static readonly LiveText Unsupported = new("web.tv.live.refused.unsupported.body",
        "Its stream is in a format this server cannot play. An administrator can see the details under Sources.");
    internal static readonly LiveText StoppedByAdmin = new("web.tv.live.ended.stoppedByAdmin", "An administrator stopped this stream. You can tune in again.");
    internal static readonly LiveText RepeatingClip = new("web.tv.live.ended.repeatingClip",
        "The source is sending a repeating clip. The account behind it may have expired or reached its connection limit.");
    private static readonly LiveText Interrupted = new("web.tv.live.ended.interrupted", "The channel was interrupted and did not come back. Try again in a moment.");
    private static readonly LiveText SignedOut = new("web.tv.live.ended.signedOut", "You were signed out, or the profile changed.");

    public static LiveMessage For(string? reason) => reason switch
    {
        "stopped" => new(Title, new("web.tv.live.ended.stopped", "It was stopped."), true),
        "replaced" => new(Title, new("web.tv.live.ended.replaced", "This player started another channel."), true),
        "expired" => new(Title, new("web.tv.live.ended.expired", "It stopped after no sign of anyone watching. Try again to keep watching."), true),
        "ingest_ended" or "upstream_lost" or "server_stopping" => new(Title, Interrupted, true),
        "source_changed" => new(Title, new("web.tv.live.ended.sourceChanged", "An administrator changed this channel. The channel list has been reloaded."), true),
        // Never by itself: the viewer may try again by hand.
        "stopped_by_admin" => new(Title, StoppedByAdmin, true),
        "repeating_clip" => new(Title, RepeatingClip, true),
        "outranked" => new(Title, new("web.tv.live.ended.outranked", "The live stream limit was reached. Try again later."), true),
        "access_changed" => new(Title, new("web.tv.live.ended.access", "This profile may no longer watch this channel or what is on it now.")),
        "profile_changed" or "signed_out" => new(Title, SignedOut),
        // Shown through the "cannot be played" refusal; kept for a server that ends with it.
        "unsupported_source" => new(Title, Unsupported),
        // A reason this build does not know: the channel stopped, no more said.
        _ => new(Title),
    };
}
