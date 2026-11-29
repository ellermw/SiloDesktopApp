using System.Globalization;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.Player;

namespace SiloPlayer.Services;

public partial class PlayerService
{
    public void ShowSiloCastNotice(string controller, string profile)
        => ShowNotice("SiloCast connected", $"{controller} is playing as {profile}. Use Settings > Desktop playback to disconnect.", "info");
    private string _castVideoGravity = "fit";
    private string _castSubtitlePosition = "bottom";
    private int _castSubtitleSyncMs;
    private sealed record CastSubtitleRows(
        MpvPlayer? Player, PlaybackStartResponse Session, long File, long NativeTracks, long Sidecars,
        bool Native, bool BurnedIn, string? SelectedTrackId, int? SelectedTrackIndex,
        NativeSubtitleIdentity[] Inventory, JsonArray Rows);
    private sealed record CastRows<T>(IReadOnlyList<T>? Source, JsonArray Rows);
    private CastSubtitleRows? _castSubtitleRows;
    private CastRows<AudioTrackInfo>? _castAudioRows;
    private CastRows<PlaybackQualityV3>? _castQualityRows;

    private JsonArray CaptureCastSubtitleRows(MpvPlayer? player, PlaybackStartResponse session)
    {
        var file = Volatile.Read(ref _fileLoadGeneration);
        var nativeTracks = player?.TrackListRevision ?? 0;
        var sidecars = CurrentSubtitleSidecarGeneration();
        var native = CanUseNativeEmbeddedSubtitleTrack();
        var inventory = session.SubtitleUrls;
        if (_castSubtitleRows is { } cached && ReferenceEquals(player, cached.Player) &&
            ReferenceEquals(session, cached.Session) && cached.File == file && cached.NativeTracks == nativeTracks &&
            cached.Sidecars == sidecars && cached.Native == native && cached.BurnedIn == session.IsSubtitleBurnedIn &&
            cached.SelectedTrackId == session.SelectedSubtitleTrackId && cached.SelectedTrackIndex == session.SelectedSubtitleTrackIndex &&
            NativeSubtitleInventoryMatches(inventory, cached.Inventory))
            return (JsonArray)cached.Rows.DeepClone();

        var routes = CaptureSubtitleSelectionRoutes(inventory);
        var rows = new JsonArray();
        foreach (var track in inventory.Where(track => HasSubtitleSelectionRoute(track, routes)))
            rows.Add(new JsonObject { ["kind"] = "subtitle", ["trackId"] = track.Index + 1,
                ["title"] = track.Label ?? track.Language ?? $"Subtitle {track.Index + 1}", ["detail"] = track.Codec });
        // Keep the serialized array lazy; each snapshot needs a distinct node
        // parent, but it need not rebuild or materialize every row on a poll.
        var frozenRows = JsonNode.Parse(rows.ToJsonString())!.AsArray();
        _castSubtitleRows = new(player, session, file, nativeTracks, sidecars, native, session.IsSubtitleBurnedIn,
            session.SelectedSubtitleTrackId, session.SelectedSubtitleTrackIndex,
            inventory.Select(CaptureNativeSubtitleIdentity).ToArray(), frozenRows);
        return (JsonArray)frozenRows.DeepClone();
    }

    // Wire IDs are stable choices from the server inventory; mpv IDs can change on reload.
    public JsonObject CaptureSiloCastState()
    {
        var audioTracks = ActiveVersion?.AudioTracks;
        var audio = _castAudioRows;
        if (audio == null || !ReferenceEquals(audio.Source, audioTracks))
        {
            var rows = new JsonArray();
            foreach (var (track, index) in (audioTracks ?? []).Select((track, index) => (track, index)))
                rows.Add(new JsonObject { ["kind"] = "audio", ["trackId"] = index + 1,
                    ["title"] = track.Title ?? track.Language ?? $"Audio {index + 1}", ["detail"] = track.Codec });
            audio = _castAudioRows = new(audioTracks, JsonNode.Parse(rows.ToJsonString())!.AsArray());
        }
        var subtitles = new JsonArray();
        var mpv = _mpv;
        int? selectedSubtitleTrackId = null;
        var manager = _playbackManager;
        if (manager != null)
        {
            lock (manager.SubtitleInventorySyncRoot)
            {
                if (manager.CurrentSession is { } current)
                {
                    subtitles = CaptureCastSubtitleRows(mpv, current);
                    selectedSubtitleTrackId = State == PlayerState.Idle || _activeSubtitleServerIndex < 0
                        ? null : _activeSubtitleServerIndex + 1;
                }
            }
        }
        if (manager?.CurrentSession == null) _castSubtitleRows = null;
        var qualityOptions = manager?.CurrentSession?.AvailableQualities;
        var qualities = _castQualityRows;
        if (qualities == null || !ReferenceEquals(qualities.Source, qualityOptions))
        {
            var rows = new JsonArray();
            foreach (var quality in AvailableQualities)
                rows.Add(new JsonObject { ["id"] = quality.Label, ["label"] = quality.DisplayName ?? quality.Label });
            qualities = _castQualityRows = new(qualityOptions, JsonNode.Parse(rows.ToJsonString())!.AsArray());
        }
        var volume = mpv?.ObservedVolume ?? Volume;
        var speed = mpv?.ObservedSpeed ?? 1;
        return new JsonObject
        {
            ["contentId"] = ContentId, ["sessionId"] = _playbackManager?.SessionId,
            ["title"] = State == PlayerState.Idle ? "Ready" : Title, ["subtitle"] = Subtitle,
            ["isPlaying"] = State != PlayerState.Idle && !IsPaused && !IsLoading,
            ["isLoading"] = IsLoading, ["isBuffering"] = IsBufferingForCache,
            ["currentTime"] = CurrentMediaPosition, ["duration"] = CurrentMediaDuration,
            ["audioTracks"] = audio.Rows.DeepClone(), ["subtitleTracks"] = subtitles,
            ["selectedAudioTrackId"] = _playbackManager?.CurrentSession is { } session ? session.AudioTrackIndex + 1 : null,
            ["selectedSubtitleTrackId"] = selectedSubtitleTrackId,
            ["qualityOptions"] = qualities.Rows.DeepClone(), ["activeQualityId"] = SelectedQualityMenuId,
            ["isQualitySwitching"] = IsQualitySwitchActive, ["playbackSpeed"] = speed > 0 ? speed : 1,
            ["videoGravity"] = _castVideoGravity, ["hdrEnabled"] = ActiveVersion?.Hdr ?? false,
            ["supportsVideoGravity"] = State != PlayerState.Idle, ["supportsHDRToggle"] = false,
            ["subtitleSyncMs"] = (int)Math.Round((mpv?.GetPropertyDouble("sub-delay") ?? 0) * 1000),
            ["subtitlePosition"] = _castSubtitlePosition,
            ["supportsSubtitleDelay"] = State != PlayerState.Idle,
            ["supportsSubtitlePosition"] = State != PlayerState.Idle,
            ["volume"] = Math.Clamp(volume / 100, 0, 1), ["isMuted"] = mpv?.GetMute() ?? IsMuted,
            ["hasNextEpisode"] = HasNextEpisodeForCurrentPlayback, ["nextEpisodeTitle"] = NextEpisodeTitle,
            ["error"] = ErrorMessage
        };
    }

    public async Task ApplySiloCastControlAsync(JsonObject command, CancellationToken ct = default, bool deferSubtitleSelection = false)
    {
        ct.ThrowIfCancellationRequested();
        var name = command["name"]?.GetValue<string>() ?? throw new ArgumentException("Missing command name.");
        if (name == "stop") { await CloseAsync(); return; }
        if (_mpv == null || State == PlayerState.Idle) throw new InvalidOperationException("The player is not ready.");
        static double Number(JsonObject c, string key)
        {
            var n = c[key]?.GetValue<double>() ?? throw new ArgumentException($"Missing {key}.");
            if (!double.IsFinite(n)) throw new ArgumentException($"Invalid {key}.");
            return n;
        }
        switch (name)
        {
            case "play": SetPaused(false); break;
            case "pause": SetPaused(true); break;
            case "play_pause":
                SetPaused(_idleRemuxResume.IsReopening ? !_idleRemuxResume.DesiredPaused : !_mpv.IsPaused);
                break;
            case "seek": SeekFastTo(Math.Clamp(Number(command, "seconds"), 0, Math.Max(0, CurrentMediaDuration))); break;
            case "select_audio_track":
                var aid = command["trackId"]?.GetValue<int>() ?? throw new ArgumentException("Missing audio track.");
                if (aid < 1 || ActiveVersion?.AudioTracks?.ElementAtOrDefault(aid - 1) == null)
                    throw new ArgumentException("This audio track is unavailable.");
                await SwitchAudioTrackAsync(aid - 1);
                break;
            case "select_subtitle_track":
                // Optional track IDs encode Off as either an omitted key or JSON null.
                if (command["trackId"] == null)
                {
                    if (deferSubtitleSelection) StartSiloCastSubtitleSelection(-1);
                    else if (!await SelectSubtitleByServerIndexAsync(-1))
                        throw new ArgumentException("Subtitles could not be turned off.");
                    break;
                }
                if (command["trackId"] is not JsonValue subtitleId || !subtitleId.TryGetValue<int>(out var sid))
                    throw new ArgumentException("Invalid subtitle track.");
                var subtitleTrack = _playbackManager?.CurrentSession?.SubtitleUrls.FirstOrDefault(t => t.Index + 1 == sid);
                if (sid < 1 || subtitleTrack == null || subtitleTrack.Unplayable || !HasSubtitleSelectionRoute(subtitleTrack))
                    throw new ArgumentException("This subtitle track is unavailable.");
                if (deferSubtitleSelection) StartSiloCastSubtitleSelection(sid - 1);
                else if (!await SelectSubtitleByServerIndexAsync(sid - 1))
                    throw new ArgumentException("This subtitle track is unavailable.");
                break;
            case "set_playback_speed":
                _mpv.SetProperty("speed", Math.Clamp(Number(command, "speed"), 0.25, 4).ToString(CultureInfo.InvariantCulture)); break;
            case "set_quality":
                var quality = command["value"]?.GetValue<string>();
                if (quality?.ToLowerInvariant() is "original" or "source" or "max") quality = "auto";
                if (quality == null || !AvailableQualities.Any(q => q.Label == quality))
                    throw new ArgumentException("This quality is unavailable.");
                await SelectQualityAsync(quality); break;
            case "set_video_gravity":
                var gravity = command["value"]?.GetValue<string>();
                if (gravity is not ("fit" or "fill" or "stretch")) throw new ArgumentException("Invalid aspect mode.");
                _castVideoGravity = gravity;
                _mpv.SetProperty("keepaspect", gravity == "stretch" ? "no" : "yes");
                _mpv.SetProperty("panscan", gravity == "fill" ? "1" : "0");
                break;
            case "set_subtitle_sync_ms":
                _subtitleOffsetSessionOverride = true;
                _subtitleOffsetDelay?.Cancel(); _subtitleOffsetDraft = null;
                Interlocked.Increment(ref _subtitleOffsetEdit);
                _castSubtitleSyncMs = (int)Math.Clamp(Number(command, "milliseconds"), -600000, 600000);
                _subtitleOffsetMs = _castSubtitleSyncMs;
                PublishSubtitlePreferenceStatus();
                _mpv.SetProperty("sub-delay", (_castSubtitleSyncMs / 1000d).ToString(CultureInfo.InvariantCulture)); break;
            case "set_subtitle_position":
                var position = command["value"]?.GetValue<string>();
                if (position is not ("bottom" or "lower-third" or "top")) throw new ArgumentException("Invalid subtitle position.");
                _castSubtitlePosition = position;
                _mpv.SetProperty("sub-align-y", position == "top" ? "top" : "bottom");
                _mpv.SetProperty("sub-margin-y", position == "lower-third" ? "160" : "22"); break;
            case "set_volume":
                Volume = Math.Clamp(Number(command, "volume"), 0, 1) * 100;
                _mpv.SetVolume(Volume); SaveVolumeState(); break;
            case "set_muted":
                IsMuted = command["enabled"]?.GetValue<bool>() ?? throw new ArgumentException("Missing mute value.");
                _mpv.SetMute(IsMuted); SaveVolumeState(); break;
            case "play_next":
                if (!HasNextEpisodeForCurrentPlayback) throw new InvalidOperationException("No next episode is available.");
                await ContinuePlayingNextAsync(); break;
            default: throw new ArgumentException("This command is not supported.");
        }
    }

    private void StartSiloCastSubtitleSelection(int index)
    {
        // Reserve the manual owner on the dispatcher, without keeping the
        // receiver's serialized control lane occupied by the download.
        // Once accepted, the desktop owns the pick: a controller disconnect
        // must not cancel it. New choices and playback/authority retirement do.
        var pending = SelectSubtitleByServerIndexAsync(index);
        var owner = Volatile.Read(ref _subtitleSelectionOperation);
        _ = ObserveSiloCastSubtitleSelectionAsync(pending, owner);
    }

    private async Task ObserveSiloCastSubtitleSelectionAsync(Task<bool> pending,
        SubtitleSelectionOperation? owner)
    {
        try { await pending; } // Selection publishes applied state and read failures.
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            LogToFile("silocast.txt", $"subtitle_selection_failed | {ex.GetType().Name}");
            if (owner != null && IsCurrentSubtitleChoice(owner))
                ShowSubtitleReadFailure(SubtitlePrefetchOutcome.Error);
        }
    }
}
