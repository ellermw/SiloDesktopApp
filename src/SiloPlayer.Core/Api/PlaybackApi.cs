using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Core.Api;

public partial class PlaybackApi(SiloApiClient client)
{
    public Task<WatchDetailResponse> GetWatchDetailAsync(string contentId, CancellationToken ct = default)
        => GetWatchDetailAsync(contentId, libraryId: null, fileId: null, ct);

    public async Task<WatchDetailResponse> GetWatchDetailAsync(string contentId, int? libraryId, int? fileId = null, CancellationToken ct = default,
        ApiRequestContext? expectedContext = null, int? backdropWidth = null)
    {
        var context = expectedContext ?? client.CaptureContext();
        var path = $"/api/v2/watch/{Uri.EscapeDataString(contentId)}";
        var query = new List<string>();
        if (libraryId.HasValue) query.Add("library_id=" + libraryId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (fileId.HasValue) query.Add("file_id=" + fileId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (backdropWidth is > 0 && !client.Artwork.IsRefused) query.Add("backdrop_width=" + Math.Clamp(backdropWidth.Value, 320, 7680).ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (query.Count > 0) path += "?" + string.Join('&', query);
        var detail = await client.SendRequestAsync<WatchDetailResponse>(context, HttpMethod.Get, path, null, ct);
        if (detail.EffectiveSubtitleTrackSignature is { } signature &&
            SubtitleAutoSelect.PreferenceLanguage(signature.Language) == "" && string.IsNullOrWhiteSpace(signature.Label) &&
            detail.Versions.Any(v => SubtitleAutoSelect.HasAmbiguousAnonymousMatch(v, signature)))
        {
            var preferenceId = string.IsNullOrWhiteSpace(detail.SeriesId) ? contentId : detail.SeriesId;
            try
            {
                var saved = await client.SendRequestAsync<SubtitlePreferenceRequest>(context, HttpMethod.Get,
                    $"/api/v2/subtitle-prefs/{Uri.EscapeDataString(preferenceId)}", null, ct);
                if (saved.SubtitleTrackIndex >= 0 && saved.TrackSignature is { } track &&
                    track.Source == signature.Source && SubtitleAutoSelect.CanonicalCodec(track.Codec) == SubtitleAutoSelect.CanonicalCodec(signature.Codec) &&
                    track.Forced == signature.Forced && track.HearingImpaired == signature.HearingImpaired &&
                    SubtitleAutoSelect.PreferenceLanguage(track.Language) == "" && string.IsNullOrWhiteSpace(track.Label))
                    detail.SavedSubtitleTrackIndex = saved.SubtitleTrackIndex;
            }
            catch (Exception ex) when (ex is ApiException or HttpRequestException or System.Text.Json.JsonException or OperationCanceledException)
            {
                // A missing or unavailable tie-breaker must not prevent playback.
                ct.ThrowIfCancellationRequested();
            }
        }
        if (!client.IsCurrentContext(context)) throw new OperationCanceledException("Watch preparation authority changed.", ct);
        detail.PreparedLibraryId = libraryId; detail.PreparedFileId = fileId;
        return detail;
    }

    public Task<PlaybackDecisionResponseV3> StartPlaybackV3Async(PlaybackStartRequestV3 request, CancellationToken ct = default,
        ApiIdentityContext? expectedIdentityContext = null)
        => StartV2Async(request, ct, expectedIdentityContext, ct);

    internal Task<PlaybackDecisionResponseV3> StartPlaybackV3Async(PlaybackStartRequestV3 request, CancellationToken deliveryToken,
        ApiIdentityContext expectedIdentityContext, CancellationToken summaryWaitToken)
        => StartV2Async(request, deliveryToken, expectedIdentityContext, summaryWaitToken);

    public Task<PlaybackDecisionResponseV3> ReplanPlaybackV3Async(
        string sessionId,
        PlaybackReplanRequestV3 request,
        CancellationToken ct = default)
        => ReplanPlaybackV3Async(sessionId, request, ct, outageOwner: null);

    public Task<PlaybackMutationReceipt> ReportProgressAsync(string sessionId, double position, bool isPaused, CancellationToken ct = default)
        => ReportProgressV2Async(sessionId, position, isPaused, ct);

    public Task<PlaybackMutationReceipt> StopPlaybackAsync(string sessionId, CancellationToken ct = default)
        => StopV2Async(sessionId, ct);
    public Task<SubtitleAiStatus> GetSubtitleAiStatusAsync(CancellationToken ct = default)
        => client.GetAsync<SubtitleAiStatus>("/api/v2/subtitles/ai/status", ct);

    public Task<SubtitleProviderStatus> GetSubtitleProviderStatusAsync(CancellationToken ct = default)
        => client.GetAsync<SubtitleProviderStatus>("/api/v2/subtitles/providers/status", ct);

    public async Task<bool> CanSearchSubtitlesAsync(CancellationToken ct = default)
    {
        var context = client.CaptureContext();
        bool enabled;
        try
        {
            // Deliberately read afresh for each dialog; availability belongs to
            // the current server/profile, not the previous playback session.
            enabled = (await GetSubtitleProviderStatusAsync(ct))?.Enabled != false;
        }
        catch (Exception)
        {
            enabled = true;
        }
        ct.ThrowIfCancellationRequested();
        if (!client.IsCurrentContext(context))
            throw new OperationCanceledException("Subtitle provider context changed.", ct);
        return enabled;
    }

    public Task<SubtitleAiStartResponse> StartSubtitleAiAsync(SubtitleAiRequest request, CancellationToken ct = default)
        => StartSubtitleAiAsync(client.CaptureContext(), request, ct);

    public Task<SubtitleAiStartResponse> StartSubtitleAiAsync(ApiRequestContext context, SubtitleAiRequest request, CancellationToken ct = default)
        => client.SendRequestAsync<SubtitleAiStartResponse>(context, HttpMethod.Post, "/api/v2/subtitles/ai/translate", new Dictionary<string, object?>
        {
            ["media_file_id"] = request.MediaFileId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["kind"] = request.Kind ?? "translate",
            ["source_index"] = request.SourceIndex,
            ["source_language"] = request.SourceLanguage,
            ["target_language"] = request.TargetLanguage,
            ["session_id"] = request.SessionId,
            ["start_position"] = request.StartPosition,
        }, ct);

    public Task<SubtitleAiJob> GetSubtitleAiJobAsync(long jobId, CancellationToken ct = default)
        => GetSubtitleAiJobAsync(client.CaptureContext(), jobId, ct);

    public async Task<SubtitleAiJob> GetSubtitleAiJobAsync(ApiRequestContext context, long jobId, CancellationToken ct = default)
        => (await client.SendRequestAsync<SubtitleAiStartResponse>(context, HttpMethod.Get,
            $"/api/v2/subtitles/ai/jobs/{jobId.ToString(System.Globalization.CultureInfo.InvariantCulture)}", null, ct).ConfigureAwait(false)).Job;

    public Task<SubtitleAiQuota> GetSubtitleAiQuotaAsync(CancellationToken ct = default)
        => client.GetAsync<SubtitleAiQuota>("/api/v2/subtitles/ai/quota", ct);

    // ===== Subtitle Preferences =====

    public Task SaveSubtitlePrefsAsync(string seriesId, string language, string mode, CancellationToken ct = default)
        => SaveSubtitlePrefsAsync(seriesId, new SubtitlePreferenceRequest
        {
            SubtitleLanguage = language,
            SubtitleMode = mode,
            SubtitleTrackIndex = mode == "off" ? -1 : 0,
        }, ct);

    public Task SaveSubtitlePrefsAsync(string seriesId, SubtitlePreferenceRequest request, CancellationToken ct = default)
        => SaveSubtitlePrefsAsync(client.CaptureContext(), seriesId, request, ct);

    private static Dictionary<string, object?> BuildSubtitlePreferenceBody(SubtitlePreferenceRequest request)
    {
        // Use Dictionary<string,object?> so the .NET 8 trimmer doesn't strip the
        // anonymous-type properties (established gotcha in this codebase).
        var body = new Dictionary<string, object?>
        {
            ["subtitle_language"] = SubtitleAutoSelect.PreferenceLanguage(request.SubtitleLanguage),
            ["subtitle_track_index"] = request.SubtitleTrackIndex,
            ["subtitle_mode"] = request.SubtitleMode,
        };
        if (!string.IsNullOrEmpty(request.ExternalSubtitlePath))
            body["external_subtitle_path"] = request.ExternalSubtitlePath;
        if (request.TrackSignature != null)
        {
            body["track_signature"] = new Dictionary<string, object?>
            {
                ["source"] = request.TrackSignature.Source,
                ["language"] = SubtitleAutoSelect.PreferenceLanguage(request.TrackSignature.Language),
                ["codec"] = request.TrackSignature.Codec,
                ["label"] = request.TrackSignature.Label ?? "",
                ["forced"] = request.TrackSignature.Forced,
                ["hearing_impaired"] = request.TrackSignature.HearingImpaired,
            };
        }
        if (request.ShowForcedSubtitles.HasValue)
            body["show_forced_subtitles"] = request.ShowForcedSubtitles.Value;
        return body;
    }

    public Task DeleteSubtitlePrefsAsync(string seriesId, CancellationToken ct = default)
        => DeleteSubtitlePrefsAsync(client.CaptureContext(), seriesId, ct);

    // ===== Home Dismissals =====

    // ===== Subtitles =====

    public Task<SubtitleListResponse> GetSubtitlesAsync(int mediaFileId, CancellationToken ct = default,
        ApiRequestContext? expectedContext = null)
        => client.SendRequestAsync<SubtitleListResponse>(expectedContext ?? client.CaptureContext(), HttpMethod.Get,
            $"/api/v2/subtitles/{mediaFileId}", null, ct);

    public Task<SubtitleSearchResponse> SearchSubtitlesAsync(int mediaFileId, string[] languages, CancellationToken ct = default)
        => client.PostAsync<SubtitleSearchResponse>("/api/v2/subtitles/search",
            new Dictionary<string, object?>
            {
                ["media_file_id"] = mediaFileId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["languages"] = languages,
            }, ct);

    public Task<SubtitleDownloadResponse> DownloadSubtitleAsync(int mediaFileId, SubtitleSearchResult result, CancellationToken ct = default)
        => client.PostAsync<SubtitleDownloadResponse>("/api/v2/subtitles/download",
            new Dictionary<string, object?>
            {
                ["media_file_id"] = mediaFileId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["provider"] = result.Provider,
                ["subtitle_id"] = result.SubtitleId,
                ["language"] = result.Language,
                ["release_name"] = result.ReleaseName,
                ["score"] = result.Score,
                ["hearing_impaired"] = result.HearingImpaired,
            }, ct);

    public Task<SubtitleDownloadResponse> UploadSubtitleAsync(
        int mediaFileId,
        string fileName,
        byte[] fileBytes,
        string contentType,
        string? language = null,
        bool languageOverride = false,
        string? releaseName = null,
        bool hearingImpaired = false,
        CancellationToken ct = default)
    {
        var fields = new Dictionary<string, string?>
        {
            ["media_file_id"] = mediaFileId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["language"] = language,
            ["language_override"] = languageOverride ? "true" : null,
            ["release_name"] = releaseName,
            ["hearing_impaired"] = hearingImpaired ? "true" : null,
        };
        return client.PostMultipartAsync<SubtitleDownloadResponse>(
            "/api/v2/subtitles/upload",
            fields,
            "file",
            fileName,
            fileBytes,
            contentType,
            ct);
    }

    public Task<SubtitleLanguageDetection> DetectSubtitleLanguageAsync(
        string fileName,
        byte[] fileBytes,
        string contentType,
        string? fallbackLanguage = null,
        CancellationToken ct = default)
    {
        var fields = new Dictionary<string, string?>
        {
            ["language"] = fallbackLanguage,
        };
        return client.PostMultipartAsync<SubtitleLanguageDetection>(
            "/api/v2/subtitles/detect-language",
            fields,
            "file",
            fileName,
            fileBytes,
            contentType,
            ct);
    }

}

public class SubtitleListResponse
{
    public List<SubtitleEntry> Subtitles { get; set; } = [];
}

public class SubtitleEntry
{
    public SubtitleTiming Timing { get; set; } = new();
    public SubtitleSyncJob? Sync { get; set; }
    public long Id { get; set; }
    public int MediaFileId { get; set; }
    public string Provider { get; set; } = "";
    public string Language { get; set; } = "";
    public string Format { get; set; } = "";
    public string ReleaseName { get; set; } = "";
    public double Score { get; set; }
    public bool HearingImpaired { get; set; }
    public string CreatedAt { get; set; } = "";
    public string? Codec { get; set; }
    public string? Title { get; set; }
    public string Source { get; set; } = "";
    public bool Forced { get; set; }
}

public class SubtitleSearchResponse
{
    public List<SubtitleSearchResult> Results { get; set; } = [];
    public List<string> Warnings { get; set; } = [];
}

public class SubtitleSearchResult
{
    public string Provider { get; set; } = "";
    [System.Text.Json.Serialization.JsonPropertyName("id")]
    public string SubtitleId { get; set; } = "";
    public string Language { get; set; } = "";
    public string ReleaseName { get; set; } = "";
    public string Format { get; set; } = "srt";
    public double Score { get; set; }
    public int Downloads { get; set; }
    public bool HearingImpaired { get; set; }
    public string? UploadDate { get; set; }
}

public class SubtitleDownloadResponse
{
    public SubtitleEntry? Subtitle { get; set; }
    public long Id { get; set; }
    public string Language { get; set; } = "";
    public string Format { get; set; } = "";
}

public class SubtitleLanguageDetection
{
    public string Language { get; set; } = "";
    public string Source { get; set; } = "";
}

