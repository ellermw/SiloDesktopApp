using SiloPlayer.Core.Models.Playback;

namespace SiloPlayer.Core.Services;

/// <summary>
/// Raised when a playback-start response describes an impossible transport
/// combination for the native client.
/// </summary>
public sealed class PlaybackTransportContractException(string message)
    : InvalidOperationException(message);

/// <summary>
/// Converts the server's semantic playback decision and stream descriptor into
/// the concrete transport the desktop player must prepare.
/// </summary>
public static class PlaybackTransportPlanner
{
    /// <summary>
    /// The next plan's media comes over the path the loaded transport reads: the same gateway binding, or none for both. The same
    /// file over another path is another transport, whatever its URL says.
    /// </summary>
    public static bool KeepsMediaPath(PlaybackStartResponse current, PlaybackStartResponse next)
        => ReferenceEquals(current.DirectTransport, next.DirectTransport);

    public static bool KeepsOriginalStream(PlaybackStartResponse current, PlaybackStartResponse next)
        => KeepsMediaPath(current, next) && current.ProtocolPlan is { } currentPlan && next.ProtocolPlan is { } nextPlan &&
           KeepsOriginalStream(currentPlan, nextPlan);

    /// <summary>A subtitle replan can keep the original file on the loaded transport.</summary>
    public static bool KeepsOriginalStream(PlaybackPlanV3 current, PlaybackPlanV3 next)
    {
        if (current.Delivery != "original_http" || next.Delivery != "original_http" ||
            current.Subtitle.Mode == "burn_in" || next.Subtitle.Mode == "burn_in" ||
            string.IsNullOrWhiteSpace(current.SessionId) || current.SessionId != next.SessionId ||
            current.EffectiveMediaFileId != next.EffectiveMediaFileId)
            return false;

        var playing = current.Stream;
        var answered = next.Stream;
        var currentAudio = current.SelectedTracks.Audio;
        var nextAudio = next.SelectedTracks.Audio;
        return playing.Protocol == answered.Protocol && playing.Container == answered.Container &&
               playing.MimeType == answered.MimeType && playing.HeaderRefresh == answered.HeaderRefresh &&
               AddressPath(playing.Url) == AddressPath(answered.Url) &&
               AddressPath(playing.HeaderRefreshUrl) == AddressPath(answered.HeaderRefreshUrl) &&
               AddressPath(playing.ParallelRangeUrl) == AddressPath(answered.ParallelRangeUrl) &&
               playing.Headers.Count == answered.Headers.Count &&
               playing.Headers.All(header => answered.Headers.TryGetValue(header.Key, out var value) && value == header.Value) &&
               currentAudio?.Id == nextAudio?.Id && currentAudio?.Index == nextAudio?.Index &&
               SameRecipe(current.EffectiveRecipe, next.EffectiveRecipe) &&
               current.Timeline.StreamOriginSeconds == next.Timeline.StreamOriginSeconds &&
               current.Timeline.TimelineOffsetSeconds == next.Timeline.TimelineOffsetSeconds &&
               current.Timeline.CanSeekAnywhere == next.Timeline.CanSeekAnywhere;
    }

    // Original-file stream tokens live in the query. Keep the authority and
    // path, including any proxy address whose identity lives in that path.
    private static string? AddressPath(string? url)
    {
        var query = url?.IndexOf('?') ?? -1;
        return query >= 0 ? url![..query] : url;
    }

    private static bool SameRecipe(PlaybackRecipeV3 current, PlaybackRecipeV3 next)
        => current.VideoCodec == next.VideoCodec && current.AudioCodec == next.AudioCodec &&
           current.Width == next.Width && current.Height == next.Height &&
           current.FrameRate == next.FrameRate && current.BitrateKbps == next.BitrateKbps &&
           current.DynamicRange == next.DynamicRange && current.AudioChannels == next.AudioChannels &&
           current.AudioLayout == next.AudioLayout;

    public static PlaybackTransportPlan Plan(PlaybackStartResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        var plan = Plan(response.PlayMethod, response.StreamUrl, response.PlaybackInfo?.StreamType);
        // Protocol v3 plans contain an executable stream URL. Legacy HLS
        // responses were descriptors that required a second client-authored
        // /transcode/start recipe; v3 explicitly forbids that route choice.
        if (response.ProtocolVersion < 3 || !plan.IsHls) return plan;
        plan = plan with { RequiresTranscodeStartPreparation = false };

        // Protocol v3 #5776: only a completed copy playlist has *both* source bounds.
        // Runtime, the current demuxer cache and the end of a growing playlist are not bounds.
        if (plan.TransportKind == PlaybackTransportKind.RemuxHls &&
            response.ProtocolPlan is { Delivery: "server_remux_hls", Timeline: { CanSeekAnywhere: false,
                SeekWindowStartSeconds: double start, SeekWindowEndSeconds: double end } timeline } &&
            double.IsFinite(start) && double.IsFinite(end) && start >= 0 && end > start &&
            start == timeline.StreamOriginSeconds && start == timeline.TimelineOffsetSeconds &&
            start == response.TimelineOffsetSeconds)
            return plan with { PlannedCopyWindow = (start, end) };
        return plan;
    }

    public static PlaybackTransportPlan Plan(
        string? playMethod,
        string? streamUrl,
        string? reportedStreamType = null)
    {
        var semanticMethod = ParseSemanticMethod(playMethod);
        var hlsTransport = IsHlsStreamUrl(streamUrl) ||
            string.Equals(reportedStreamType?.Trim(), "hls", StringComparison.OrdinalIgnoreCase);

        return semanticMethod switch
        {
            PlaybackSemanticMethod.Direct when hlsTransport =>
                throw new PlaybackTransportContractException(
                    "A direct-play session cannot be delivered over an HLS transport."),

            PlaybackSemanticMethod.Direct => new PlaybackTransportPlan(
                semanticMethod,
                PlaybackTransportKind.DirectProgressive,
                RequiresTranscodeStartPreparation: false),

            PlaybackSemanticMethod.Remux when hlsTransport => new PlaybackTransportPlan(
                semanticMethod,
                PlaybackTransportKind.RemuxHls,
                RequiresTranscodeStartPreparation: true),

            PlaybackSemanticMethod.Remux => new PlaybackTransportPlan(
                semanticMethod,
                PlaybackTransportKind.RemuxProgressive,
                RequiresTranscodeStartPreparation: false),

            // A transcode start response always needs POST /playback/transcode/start.
            // The stream_url on POST /playback/start is only a descriptor/placeholder.
            PlaybackSemanticMethod.Transcode => new PlaybackTransportPlan(
                semanticMethod,
                PlaybackTransportKind.TranscodeHls,
                RequiresTranscodeStartPreparation: true),

            _ => throw new PlaybackTransportContractException(
                $"Unsupported playback method '{playMethod}'."),
        };
    }

    /// <summary>
    /// Detects HLS from the URL itself. URL evidence deliberately wins over a
    /// stale <c>playback_info.stream_type</c>; distributed remux currently returns
    /// a <c>/stream/transcode/.../master.m3u8</c> URL while reporting
    /// <c>progressive</c> metadata.
    /// </summary>
    public static bool IsHlsStreamUrl(string? streamUrl)
    {
        if (string.IsNullOrWhiteSpace(streamUrl))
            return false;

        var value = streamUrl.Trim();
        string path;

        if (Uri.TryCreate(value, UriKind.Absolute, out var absoluteUri) &&
            (absoluteUri.Scheme == Uri.UriSchemeHttp || absoluteUri.Scheme == Uri.UriSchemeHttps))
        {
            path = absoluteUri.AbsolutePath;
        }
        else
        {
            var delimiter = value.IndexOfAny(['?', '#']);
            path = delimiter >= 0 ? value[..delimiter] : value;
        }

        return path.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("/stream/transcode/", StringComparison.OrdinalIgnoreCase);
    }

    private static PlaybackSemanticMethod ParseSemanticMethod(string? playMethod)
    {
        return playMethod?.Trim().ToLowerInvariant() switch
        {
            "direct" => PlaybackSemanticMethod.Direct,
            "remux" => PlaybackSemanticMethod.Remux,
            "transcode" => PlaybackSemanticMethod.Transcode,
            _ => throw new PlaybackTransportContractException(
                $"Unsupported playback method '{playMethod ?? "<null>"}'."),
        };
    }
}
