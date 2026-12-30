using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Services;

public partial class PlayerService
{
    // Equal indices still create different pending owners (A -> B -> A).
    private sealed class SubtitleSelectionOperation : IDisposable
    {
        private readonly CancellationTokenSource source = new();
        public CancellationToken Token { get; }
        public SiloPlayer.Core.Api.ApiRequestContext? Context { get; set; }
        public SubtitlePreferenceOwner? PreferenceOwner { get; set; }
        public SubtitleTrackInfo? RequestedTrack { get; set; }
        public int? SourceFile { get; set; }
        public long PlayRequest { get; set; }
        public string? Content { get; set; }
        public bool PreflightPending { get; set; } = true;
        public bool Accepted { get; set; }
        public int PreferenceClaimed;
        public SubtitleSelectionOperation() => Token = source.Token;
        public void Cancel() { try { source.Cancel(); } catch (ObjectDisposedException) { } }
        public void Dispose() => source.Dispose();
    }
    private SubtitleSelectionOperation? _subtitleSelectionOperation;

    // A refused pick still owns its choice epoch, but no longer needs the read slot.
    // Cover every pre-acceptance exit, including a restore during preflight.
    private readonly struct SubtitlePreflight(PlayerService player, SubtitleSelectionOperation choice) : IDisposable
    {
        public void Dispose()
        {
            lock (player._subtitleTrackStateLock)
            {
                if (!choice.PreflightPending) return;
                choice.PreflightPending = false;
                if (player.IsCurrentSubtitleChoice(choice) && player._executedSubtitleTrack is { } retained)
                    player.RequestDirectionalSubtitleUpgrade(retained);
            }
        }
    }

    private sealed record PreparedSubtitleReload(SubtitleSelectionOperation? Owner, string SessionId, int MediaFileId, int Index,
        string? TrackId, string? SyncKey, long? Id, string Path, long PlayRequest, string? Content,
        SiloPlayer.Core.Api.ApiRequestContext Context);
    private PreparedSubtitleReload? _preparedSubtitleReload;

    private void PrepareSubtitleFileForReload(PlaybackStartResponse previous, PlaybackStartResponse granted, int? index)
    {
        var after = granted.SubtitleUrls.FirstOrDefault(t => !t.Unplayable && t.Index == index);
        var matches = after == null ? Array.Empty<SubtitleTrackInfo>() : previous.SubtitleUrls.Where(t => !t.Unplayable &&
            HasSameSubtitleReloadIdentity(after.TrackId, after.SyncKey, after.Id, t)).Take(2).ToArray();
        PrepareSubtitleReload(previous.SessionId, previous.MediaFileId, matches.Length == 1 ? matches[0] : null, granted, after);
    }

    private void PrepareAppliedSubtitleFileForReload()
    {
        // Same-session replacement loads can carry applied bytes once when
        // the granted identity is unchanged. New sessions must fetch fresh cues.
        if (_preparedSubtitleReload != null || _playbackManager?.CurrentSession is not { } granted ||
            _activeSubtitleServerIndex < 0 || _executedSubtitleContext is not { } context ||
            !_activeAuthority.ApiClient.IsCurrentContext(context)) return;
        var after = granted.SubtitleUrls.FirstOrDefault(t => !t.Unplayable &&
            t.Index == (_pendingInitialServerSubtitleIndex ?? _playbackManager.SubtitleSelectionForLoad));
        PrepareSubtitleReload(_executedSubtitleSessionId, _executedSubtitleFileId, _executedSubtitleTrack, granted, after);
    }

    private void PrepareSubtitleReload(string? previousSessionId, int? previousFileId, SubtitleTrackInfo? before,
        PlaybackStartResponse granted, SubtitleTrackInfo? after)
    {
        var owner = Volatile.Read(ref _subtitleSelectionOperation);
        var context = owner?.Context ?? _executedSubtitleContext;
        // Never carry bytes across a session, file or authority boundary.
        // A replacement session may have missed timing changes while offline.
        // An automatic applied selection has no manual owner, but owns bytes.
        if (context is not { } captured || !_activeAuthority.ApiClient.IsCurrentContext(captured) ||
            previousSessionId != granted.SessionId ||
            before == null || after == null || previousFileId != granted.MediaFileId ||
            before.Unplayable || after.Unplayable ||
            !HasSameSubtitleReloadIdentity(before.TrackId, before.SyncKey, before.Id, after)) return;
        lock (_subtitleTrackStateLock)
        {
            if (!_prefetchedSubtitleFiles.TryGetValue(before.Index, out var path)) return;
            _preparedSubtitleReload = new(owner, granted.SessionId, granted.MediaFileId, after.Index, after.TrackId, after.SyncKey, after.Id, path,
                Volatile.Read(ref _playRequestGeneration), ContentId, captured);
        }
    }

    private static bool HasSameSubtitleReloadIdentity(string? trackId, string? syncKey, long? id, SubtitleTrackInfo track)
    {
        // Refreshed downloads can acquire a v3 TrackId later. A shared stored
        // identity is sufficient, but conflicting identities must never carry.
        if ((!string.IsNullOrEmpty(trackId) && !string.IsNullOrEmpty(track.TrackId) && trackId != track.TrackId) ||
            syncKey != track.SyncKey || (id is > 0 && track.Id is > 0 && id != track.Id)) return false;
        return (!string.IsNullOrEmpty(trackId) && trackId == track.TrackId) ||
            !string.IsNullOrEmpty(syncKey) || (id is > 0 && id == track.Id);
    }

    // Called under the subtitle file-state lock. This cache handoff is consumed
    // exactly once by the matching loaded-file initializer.
    private PreparedSubtitleReload? TakePreparedSubtitleReload()
    {
        var prepared = _preparedSubtitleReload; _preparedSubtitleReload = null;
        if (prepared == null || !ReferenceEquals(prepared.Owner, Volatile.Read(ref _subtitleSelectionOperation)) ||
            prepared.Owner?.Token.IsCancellationRequested == true || prepared.PlayRequest != Volatile.Read(ref _playRequestGeneration) ||
            prepared.Content != ContentId || !_activeAuthority.ApiClient.IsCurrentContext(prepared.Context) ||
            _playbackManager?.CurrentSession is not { } session || session.SessionId != prepared.SessionId ||
            session.MediaFileId != prepared.MediaFileId ||
            !session.SubtitleUrls.Any(t => !t.Unplayable && t.Index == prepared.Index &&
                HasSameSubtitleReloadIdentity(prepared.TrackId, prepared.SyncKey, prepared.Id, t)) ||
            !File.Exists(prepared.Path)) return null;
        return prepared;
    }
    private SubtitleSelectionOperation BeginSubtitleSelection()
    {
        var next = new SubtitleSelectionOperation();
        SubtitleSelectionOperation? previous;
        lock (_subtitleTrackStateLock)
            previous = Interlocked.Exchange(ref _subtitleSelectionOperation, next);
        previous?.Cancel(); previous?.Dispose();
        CancelSubtitleSelectionRead();
        return next;
    }
    private sealed class SubtitleReadOperation : IDisposable
    {
        private readonly CancellationTokenSource source = new();
        public CancellationToken Token { get; }
        public SubtitleReadOperation() => Token = source.Token;
        public void Cancel() { try { source.Cancel(); } catch (ObjectDisposedException) { } }
        public void Dispose() => source.Dispose();
    }
    private SubtitleReadOperation? _subtitleReadOperation;
    private SubtitleReadOperation? BeginSubtitleRead(Func<bool>? current = null)
    {
        SubtitleReadOperation next;
        SubtitleReadOperation? previous;
        lock (_subtitleTrackStateLock)
        {
            if (current?.Invoke() == false) return null;
            next = new SubtitleReadOperation();
            previous = Interlocked.Exchange(ref _subtitleReadOperation, next);
        }
        // Cancellation can run callbacks synchronously. Neither callbacks nor
        // prefetch I/O may run while owning the subtitle state lock.
        previous?.Cancel();
        return next;
    }
    private void CancelSubtitleSelectionRead() => Volatile.Read(ref _subtitleReadOperation)?.Cancel();

    private bool IsCurrentSubtitleChoice(SubtitleSelectionOperation owner) =>
        ReferenceEquals(owner, Volatile.Read(ref _subtitleSelectionOperation)) && !owner.Token.IsCancellationRequested &&
        !_closing && owner.PlayRequest == Volatile.Read(ref _playRequestGeneration) && owner.Content == ContentId &&
        owner.PreferenceOwner is { } preference && !preference.Token.IsCancellationRequested &&
        ReferenceEquals(preference.Authority, _activeAuthority) && ReferenceEquals(preference.Manager, _playbackManager) &&
        preference.Authority.ApiClient.IsCurrentContext(preference.Context);

    private void RefusePendingSubtitleSelectionWithoutLoad()
    {
        // No FILE_LOADED will consume a pick queued during an aborted/no-op
        // switch. Keep the applied choice, and never replay this pick on an
        // unrelated later load or report an unapplied preference as saved.
        if (_switchingContent || IsLoading || !_pendingInitialServerSubtitleIndex.HasValue ||
            Volatile.Read(ref _subtitleSelectionOperation) is not { Accepted: true } owner ||
            !IsCurrentSubtitleChoice(owner)) return;
        RestoreExecutedSubtitleSelection(reapply: false);
        ShowSubtitleSelectionUnavailable();
    }

    private async Task CompleteExecutedSubtitleSelectionAsync(SubtitleSelectionOperation? owner, SubtitleTrackInfo? applied)
    {
        if (!ReferenceEquals(owner, Volatile.Read(ref _subtitleSelectionOperation))) return;
        _activeSubtitleServerIndex = applied?.Index ?? -1;
        CommitExecutedSubtitleSelection(applied);
        _mpv?.SendScriptMessage("osc-set-active-subtitle", _activeSubtitleServerIndex.ToString(System.Globalization.CultureInfo.InvariantCulture));
        PublishSubtitlePreferenceStatus();
        if (owner == null || !IsCurrentSubtitleChoice(owner) || !owner.Accepted) return;
        var expected = owner.RequestedTrack == null ? null : ResolveReloadSubtitleChoice(owner.RequestedTrack, owner.SourceFile);
        if ((owner.RequestedTrack != null && expected == null) || expected?.Index != applied?.Index) return;
        // Reserve before awaiting so repeated initializers cannot duplicate an
        // in-flight write. Only success consumes the claim; failures can retry.
        if (Interlocked.CompareExchange(ref owner.PreferenceClaimed, 1, 0) != 0) return;
        // A newer pending pick cancels reads, not the preference for captions
        // already on screen. Authority/profile retirement still owns the send.
        if (!await SaveExecutedSubtitlePreferenceAsync(owner.PreferenceOwner, applied))
            Volatile.Write(ref owner.PreferenceClaimed, 0);
    }

    private SubtitleTrackInfo? ResolveReloadSubtitleChoice(SubtitleTrackInfo requested, int? sourceFile)
    {
        var session = _playbackManager?.CurrentSession;
        var tracks = session?.SubtitleUrls.ToList();
        if (tracks == null) return null;
        if (session!.MediaFileId == sourceFile && SubtitleStoredIdentity.HasIdentity(requested))
            return SubtitleStoredIdentity.Resolve(requested, tracks);
        if (!string.IsNullOrEmpty(requested.TrackId))
        {
            var exact = tracks.Where(t => t.TrackId == requested.TrackId).ToList();
            if (exact.Count > 0) return exact.Count == 1 && !exact[0].Unplayable ? exact[0] : null;
            if (session!.MediaFileId == sourceFile) return null;
        }
        if (session!.MediaFileId == sourceFile)
        {
            return tracks.FirstOrDefault(t => !t.Unplayable && t.Index == requested.Index);
        }
        tracks = tracks.Where(t => !t.Unplayable).ToList();
        var index = SubtitleAutoSelect.Resolve(new("always", SubtitleAutoSelect.BuildCandidates(tracks),
            requested.Language, null, null, true, new SubtitleTrackSignature
            {
                Source = requested.Source ?? "embedded", Language = requested.Language, Codec = requested.Codec,
                Label = SubtitleAutoSelect.PlaybackLabel(requested), Forced = requested.Forced, HearingImpaired = requested.HearingImpaired,
            }, SubtitleAutoSelect.GrantedIndex(session)));
        return tracks.FirstOrDefault(t => t.Index == index);
    }

    private enum SubtitlePrefetchOutcome { Ready, Fallback, Busy, Error, DownloadLimit, BitmapDownloadLimit, Timeout, TooLarge, TimedOut, Retired }

    private static bool IsSubtitleReadFailure(SubtitlePrefetchOutcome outcome)
        => outcome is SubtitlePrefetchOutcome.Busy or SubtitlePrefetchOutcome.Error or SubtitlePrefetchOutcome.DownloadLimit
            or SubtitlePrefetchOutcome.BitmapDownloadLimit or SubtitlePrefetchOutcome.Timeout
            or SubtitlePrefetchOutcome.TooLarge or SubtitlePrefetchOutcome.TimedOut;

    private void ShowSubtitleReadFailure(SubtitlePrefetchOutcome outcome)
    {
        if (outcome == SubtitlePrefetchOutcome.Busy)
            ShowSubtitleReadBusy();
        else if (IsSubtitleReadFailure(outcome))
        {
            _mpv?.SendScriptMessage("osc-set-active-subtitle", _activeSubtitleServerIndex.ToString(System.Globalization.CultureInfo.InvariantCulture));
            var detail = outcome switch
            {
                SubtitlePrefetchOutcome.DownloadLimit => "This subtitle exceeds the 16 MiB download limit. Choose another subtitle or turn subtitles off.",
                SubtitlePrefetchOutcome.BitmapDownloadLimit => "This subtitle exceeds the 256 MiB download limit. Choose another subtitle or turn subtitles off.",
                SubtitlePrefetchOutcome.TooLarge => "This subtitle exceeds its download limit. Choose another subtitle or turn subtitles off.",
                SubtitlePrefetchOutcome.Timeout or SubtitlePrefetchOutcome.TimedOut => "Subtitle download timed out. The server may still be extracting the track. Try again or choose another subtitle.",
                _ => "This subtitle could not be loaded. Choose another subtitle or try again after checking your connection and available disk space.",
            };
            ShowNotice("Subtitle could not be loaded", detail, "warning");
        }
    }

    private void ShowSubtitleReadBusy()
    {
        // OSC shortcuts optimistically highlight a pending choice. Reassert
        // the accepted choice without changing native SID or preference.
        _mpv?.SendScriptMessage("osc-set-active-subtitle", _activeSubtitleServerIndex.ToString(System.Globalization.CultureInfo.InvariantCulture));
        ShowNotice("Subtitle still preparing", "The server is still preparing this subtitle. Try again shortly.", "warning");
    }
}
