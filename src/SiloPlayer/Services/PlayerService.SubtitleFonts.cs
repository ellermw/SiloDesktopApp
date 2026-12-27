using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.DirectConnections;
using SiloPlayer.Player;

namespace SiloPlayer.Services;

/// <summary>
/// The fonts a media file carries for its styled (ASS/SSA) subtitles. Playing the original file, libmpv reads them from
/// the file. A converted stream has no attachments, so the plan's font bundle is read beside the subtitle sidecar into
/// a folder that lives as long as the playback session (official player: useASSSubtitles). The picture never waits for
/// it, and a bundle that cannot be read only costs its fonts.
/// </summary>
public partial class PlayerService
{
    // The server extracts the fonts from the media file, which can take far longer than the subtitle itself. As in the
    // official player: once the subtitle is there it waits this long for them, then shows with other fonts, and fonts
    // that arrive later are added to the subtitle on screen.
    private static readonly TimeSpan AttachedFontWait = TimeSpan.FromSeconds(3);
    // The server gives an extraction 30 seconds.
    private static readonly TimeSpan AttachedFontReadTimeout = TimeSpan.FromSeconds(60);
    // One viewer choice asks more than once. A failed read is asked again by a later choice or load, not by the same one.
    private static readonly TimeSpan AttachedFontRetryDelay = TimeSpan.FromSeconds(30);

    // Guarded by _subtitleTrackStateLock.
    private AttachedSubtitleFonts? _attachedSubtitleFonts;

    private sealed class AttachedSubtitleFonts(string sessionId, int mediaFileId)
    {
        public readonly CancellationTokenSource Lifetime = new();
        public readonly SubtitleFontFolder Folder = new();
        public readonly Dictionary<string, AttachedFontRead> Reads = new(StringComparer.Ordinal);
        public int Load;
        // A slot covers the response, decoded bundle and folder write, not just the HTTP request.
        public int Available = 2;
        public readonly List<AttachedFontRead> Waiting = [];
        /// <summary>libmpv has the folder: a subtitle shown from now on is drawn with these fonts.</summary>
        public volatile bool Applied;

        public bool BelongsTo(PlaybackStartResponse session) => sessionId == session.SessionId && mediaFileId == session.MediaFileId;

        public void Retire()
        {
            // Off this thread: a caller may hold the subtitle locks.
            _ = Lifetime.CancelAsync();
            Folder.Delete();
        }
    }

    private sealed class AttachedFontRead(string identity, int index, int load, DirectMediaSessionTransport? transport)
    {
        public readonly string Identity = identity;
        public readonly int Index = index;
        public readonly int Load = load;
        public readonly DirectMediaSessionTransport? Transport = transport;
        public readonly TaskCompletionSource<bool> Turn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Completion = Task.CompletedTask;
        public long? WaitUntil;
        public long? FailedAt;
    }

    private async Task<SubtitlePrefetchOutcome> WithAttachedSubtitleFontsAsync(SubtitleTrackInfo track, Func<bool> current,
        Task<SubtitlePrefetchOutcome> sidecar)
    {
        var request = RequestAttachedSubtitleFonts(track);
        var outcome = await sidecar;
        if (outcome != SubtitlePrefetchOutcome.Ready || request is not var (fonts, read)) return outcome;
        var generation = CurrentSubtitleSidecarGeneration();
        long until;
        lock (_subtitleTrackStateLock)
            until = read.WaitUntil ??= Environment.TickCount64 + (long)AttachedFontWait.TotalMilliseconds;
        // Another track of this file may have brought the fonts already; what this one adds is then added when it arrives.
        while (!read.Completion.IsCompleted && !fonts.Applied && current())
        {
            var left = until - Environment.TickCount64;
            if (left <= 0) break;
            await Task.WhenAny(read.Completion, Task.Delay((int)Math.Min(left, 100)));
        }
        return current() && generation == CurrentSubtitleSidecarGeneration() ? outcome : SubtitlePrefetchOutcome.Retired;
    }

    private (AttachedSubtitleFonts Fonts, AttachedFontRead Read)? RequestAttachedSubtitleFonts(SubtitleTrackInfo track)
    {
        if (!SubtitleFontBundle.IsOffered(track) || track.Unplayable) return null;
        var manager = _playbackManager;
        if (_mpv == null || manager?.CurrentSession is not { } session || IsBurnedInSubtitle(session, track) ||
            string.Equals(track.Source, "embedded", StringComparison.OrdinalIgnoreCase) &&
            CanUseNativeEmbeddedSubtitleTrack() && ResolveNativeEmbeddedSid(track) > 0 ||
            !Uri.TryCreate(manager.GetSubtitleFontBundleUrl(track), UriKind.Absolute, out var url) ||
            url.Scheme is not ("http" or "https"))
            return null;
        var identity = SubtitleFontBundle.Identity(track.FontBundleUrl!);
        var ownerToken = _authorityLifetimeCts.Token;
        lock (_subtitleTrackStateLock)
        {
            if (_closing || !ReferenceEquals(manager, _playbackManager) || !ReferenceEquals(session, manager.CurrentSession)) return null;
            var fonts = _attachedSubtitleFonts;
            if (fonts?.BelongsTo(session) != true)
            {
                fonts?.Retire();
                fonts = _attachedSubtitleFonts = new(session.SessionId, session.MediaFileId);
            }
            var transport = session.DirectTransport;
            // Keep late reads for displayed tracks, but don't download every abandoned preflight.
            foreach (var queued in fonts.Waiting.ToArray())
            {
                if (queued.Load == fonts.Load && ReferenceEquals(queued.Transport, transport) &&
                    (queued.Identity == identity || _loadedExternalSubtitleSids.ContainsKey(queued.Index))) continue;
                fonts.Waiting.Remove(queued);
                fonts.Reads.Remove(queued.Identity);
                queued.Turn.SetResult(false);
            }
            if (fonts.Reads.TryGetValue(identity, out var known))
            {
                var sameRoute = known.Load == fonts.Load && ReferenceEquals(known.Transport, transport);
                if (known.FailedAt is long failed
                    ? sameRoute && Environment.TickCount64 - failed < (long)AttachedFontRetryDelay.TotalMilliseconds
                    : sameRoute || known.Completion.IsCompletedSuccessfully)
                {
                    if (fonts.Waiting.Remove(known)) fonts.Waiting.Add(known);
                    return (fonts, known);
                }
            }
            var read = new AttachedFontRead(identity, track.Index, fonts.Load, transport) { WaitUntil = known != null ? 0 : null };
            fonts.Reads[identity] = read;
            read.Completion = ReadAttachedSubtitleFontsAsync(fonts, read, url, ownerToken);
            if (fonts.Available == 0) fonts.Waiting.Add(read);
            else
            {
                fonts.Available--;
                read.Turn.SetResult(true);
            }
            return (fonts, read);
        }
    }

    private async Task ReadAttachedSubtitleFontsAsync(AttachedSubtitleFonts fonts, AttachedFontRead read, Uri url,
        CancellationToken ownerToken)
    {
        // Turn always resumes off the caller's subtitle lock, including for an immediately available slot.
        if (!await read.Turn.Task.ConfigureAwait(false)) return;
        try
        {
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(fonts.Lifetime.Token, ownerToken);
            bounded.Token.ThrowIfCancellationRequested();
            bounded.CancelAfter(AttachedFontReadTimeout);
            // The sidecar's own route and authority: a direct session's gateway handler, no account header on any address.
            using var directClient = read.Transport == null ? null
                : new HttpClient(read.Transport.CreateHandler(new HttpClientHandler()), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
            var bundle = await SubtitleFontBundle.ReadAsync(directClient ?? SubtitleSidecarDownloadClient, url, bounded.Token).ConfigureAwait(false);
            if (bundle.Count > 0) ApplyAttachedSubtitleFonts(fonts, fonts.Folder.Add(bundle, bounded.Token));
        }
        catch (Exception ex)
        {
            // Optional: the subtitle stays with the fonts this PC has. The address is not logged, it carries credentials.
            lock (_subtitleTrackStateLock) read.FailedAt = Environment.TickCount64;
            if (!fonts.Lifetime.IsCancellationRequested)
                LogToFile("state_trace.txt", $"Attached subtitle fonts skipped: {ex.GetType().Name} {(ex as HttpRequestException)?.StatusCode}");
        }
        finally
        {
            lock (_subtitleTrackStateLock)
            {
                if (fonts.Waiting.Count == 0) fonts.Available++;
                else
                {
                    var next = fonts.Waiting[^1];
                    fonts.Waiting.RemoveAt(fonts.Waiting.Count - 1);
                    next.Turn.SetResult(true);
                }
            }
        }
    }

    private void ApplyAttachedSubtitleFonts(AttachedSubtitleFonts fonts, bool added)
    {
        lock (_subtitleAddGate)
        lock (_subtitleTrackStateLock)
        {
            var manager = _playbackManager;
            if (_closing || _mpv is not { } mpv || manager == null || !ReferenceEquals(fonts, _attachedSubtitleFonts)) return;
            mpv.SetSubtitleFontsDirectory(fonts.Folder.FolderPath);
            fonts.Applied = true;
            if (!added) return;
            SubtitleTrackInfo[] tracks;
            lock (manager.SubtitleInventorySyncRoot)
                tracks = manager.CurrentSession?.SubtitleUrls.Where(SubtitleFontBundle.IsOffered).ToArray() ?? [];
            // Refresh inactive tracks without selecting them: the keyboard cycle uses only loaded SIDs.
            // Even if a font refresh fails, the original cues are still valid.
            foreach (var track in tracks)
                if (!_staleExternalSubtitleIndices.Contains(track.Index) &&
                    _loadedExternalSubtitleSids.TryGetValue(track.Index, out var sid) &&
                    _prefetchedSubtitleFiles.TryGetValue(track.Index, out var path) && File.Exists(path))
                    ReloadSubtitleWithFonts(mpv, track, sid, path);
        }
    }

    // Called under the add gate and the state lock. Keep the old SID until its replacement is proven.
    private void ReloadSubtitleWithFonts(MpvPlayer mpv, SubtitleTrackInfo track, int sid, string path)
    {
        int Selected() => (int)Math.Round(mpv.GetPropertyDouble("sid"));
        var selected = Selected();
        var previousIds = mpv.GetSubtitleTrackIds().ToHashSet();
        if (!previousIds.Contains(sid)) return;
        var label = !string.IsNullOrEmpty(track.Label) ? track.Label : track.Language ?? "Unknown";
        var added = mpv.AddSubtitle(path, label, track.Language, select: false);
        var newIds = mpv.GetSubtitleTrackIds(externalOnly: true, externalFilename: path).Where(id => !previousIds.Contains(id)).ToArray();
        if (added && newIds.Length == 1 && Selected() == selected)
        {
            if (selected == sid) mpv.SetSubtitleTrack(newIds[0]);
            if (Selected() == (selected == sid ? newIds[0] : selected))
            {
                _loadedExternalSubtitleSids[track.Index] = newIds[0];
                // Live captions can cover this SID. Rollback still needs proof of the underlying choice.
                lock (_liveSubtitleLock)
                {
                    var load = Volatile.Read(ref _fileLoadGeneration);
                    if (_liveSubtitleFileLoadGeneration == load && _preLiveSubtitleSid == sid)
                        _preLiveSubtitleSid = newIds[0];
                    if (_liveSubtitleSelection is { } live && live.FileLoadGeneration == load && live.PreviousSid == sid)
                        Volatile.Write(ref _liveSubtitleSelection, live with { PreviousSid = newIds[0] });
                }
                mpv.RemoveSubtitle(sid);
                return;
            }
        }
        foreach (var id in newIds) mpv.RemoveSubtitle(id);
    }
}
