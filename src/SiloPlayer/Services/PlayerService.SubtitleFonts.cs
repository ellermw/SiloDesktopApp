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

    private sealed class AttachedFontRead
    {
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
            var retry = fonts.Reads.TryGetValue(identity, out var known);
            if (known != null && (known.FailedAt is not long failed ||
                Environment.TickCount64 - failed < (long)AttachedFontRetryDelay.TotalMilliseconds)) return (fonts, known);
            // A read that failed before is not waited for again.
            var read = new AttachedFontRead { WaitUntil = retry ? 0 : null };
            fonts.Reads[identity] = read;
            var owner = fonts;
            read.Completion = Task.Run(() => ReadAttachedSubtitleFontsAsync(owner, read, url, session.DirectTransport, ownerToken));
            return (fonts, read);
        }
    }

    private async Task ReadAttachedSubtitleFontsAsync(AttachedSubtitleFonts fonts, AttachedFontRead read, Uri url,
        DirectMediaSessionTransport? directTransport, CancellationToken ownerToken)
    {
        try
        {
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(fonts.Lifetime.Token, ownerToken);
            bounded.CancelAfter(AttachedFontReadTimeout);
            // The sidecar's own route and authority: a direct session's gateway handler, no account header on any address.
            using var directClient = directTransport == null ? null
                : new HttpClient(directTransport.CreateHandler(new HttpClientHandler()), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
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
            // A subtitle shown before these fonts came keeps the ones it was given. Replace the one on screen now; any
            // other is loaded again from its local file when it is chosen next.
            foreach (var track in tracks)
                if (_loadedExternalSubtitleSids.TryGetValue(track.Index, out var sid) &&
                    _prefetchedSubtitleFiles.TryGetValue(track.Index, out var path) && File.Exists(path) &&
                    !ReloadShownSubtitle(mpv, track, sid, path))
                    _staleExternalSubtitleIndices.Add(track.Index);
        }
    }

    // Called under the add gate and the state lock. The old track stays until the new one is selected.
    private bool ReloadShownSubtitle(MpvPlayer mpv, SubtitleTrackInfo track, int sid, string path)
    {
        int Selected() => (int)Math.Round(mpv.GetPropertyDouble("sid"));
        if (_staleExternalSubtitleIndices.Contains(track.Index) || Selected() != sid) return false;
        var previousIds = mpv.GetSubtitleTrackIds().ToHashSet();
        var label = !string.IsNullOrEmpty(track.Label) ? track.Label : track.Language ?? "Unknown";
        var added = mpv.AddSubtitle(path, label, track.Language, select: false);
        var newIds = mpv.GetSubtitleTrackIds(externalOnly: true, externalFilename: path).Where(id => !previousIds.Contains(id)).ToArray();
        if (added && newIds.Length == 1 && Selected() == sid)
        {
            mpv.SetSubtitleTrack(newIds[0]);
            if (Selected() == newIds[0])
            {
                _loadedExternalSubtitleSids[track.Index] = newIds[0];
                mpv.RemoveSubtitle(sid);
                return true;
            }
        }
        foreach (var id in newIds) mpv.RemoveSubtitle(id);
        return false;
    }
}
