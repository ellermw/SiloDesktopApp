using Microsoft.Extensions.DependencyInjection;
using System.Globalization;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Services;

public partial class PlayerService
{
    private ShufflePlaybackController? _shuffleController;
    private ShufflePlaybackController ShuffleController => _shuffleController ??= new(new ShufflesApi(_apiClient), _apiClient);
    public int? ActiveLibraryId { get; private set; }
    public string? ActiveShuffleId => _shuffleController?.IsActive == true ? _shuffleController.Id : null;
    public bool IsShufflePlayback => ActiveShuffleId != null;
    public Shuffle? ActiveShuffle => IsShufflePlayback ? _shuffleController?.Snapshot : null;
    // /advance can commit before a new lobby invalidates solo confirmation.
    // Until playback catches up, Current is the pick to confirm, not Next.
    internal Shuffle? PendingShuffleHandoff => ContentId is { } outgoing && ActiveShuffle is { } shuffle &&
        shuffle.Current.ContentId != outgoing ? shuffle : null;
    public MediaItem? ShuffleNext => PendingShuffleHandoff?.Current ?? _shuffleController?.NextFor(ContentId);
    public string? ShuffleScopeLabel => ActiveShuffle?.ScopeLabel;
    public event Action? ShuffleChanged;
    public event Action<string>? ShuffleFailed;

    private void ReportShuffleFailure(string message)
    {
        ErrorMessage = message;
        InvokeSubscribersSafely(ShuffleFailed, message, nameof(ShuffleFailed));
    }

    // The next part of the same title is a continuation, not a viewer start.
    private async Task ContinueVideoPartAsync(string contentId, int fileId)
    {
        var claim = BeginPlaybackBusy(loading: false);
        try
        {
            _stillWatching.ExpectAutomaticStart(contentId);
            await PlayWithOwnerAsync(contentId, fromStart: true, fileId: fileId, startPositionOverride: 0, libraryId: ActiveLibraryId,
                shuffleId: ActiveShuffleId, authority: _activeAuthority, cancellationToken: _authorityLifetimeCts.Token,
                automaticContinuation: true,
                sourceVersionPinned: _playbackManager is { SupportsMultipartTimeline: true } manager ? manager.SourceVersionPinned : null);
        }
        finally
        {
            // PlayCore or a successor takes a new revision. An abandoned handoff takes none.
            lock (_playbackBusyLock)
                if (claim.Revision == _playbackBusyRevision) SetSwitchingContent(false);
        }
    }

    private sealed record ShuffleStart(ShufflePlaybackController Controller, Action Commit, Func<bool> Current);

    private static Func<bool> CaptureSoloRoomGuard(WatchTogetherCoordinator? coordinator)
    {
        // Solo confirmation leaves an upgraded room. Only a pre-existing legacy
        // room can still be live without invalidating that confirmation.
        var room = coordinator?.ActiveRoom;
        return () => coordinator?.ActiveRoom is not { Room: not null, ClosedReason: null } live ||
            (ReferenceEquals(live, room) && !live.Capabilities.PartyUpgrades);
    }

    public async Task StartShuffleAsync(ShuffleScopeRequest scope, CancellationToken ct = default)
    {
        if (IsWatchTogetherPlayback || _closing || ct.IsCancellationRequested) return;
        using var intent = BeginPlayIntent();
        var owner = _localAuthority;
        var authority = owner.ApiClient.CaptureContext();
        var roomCurrent = CaptureSoloRoomGuard(App.Services.GetService<WatchTogetherCoordinator>());
        var close = Volatile.Read(ref _closeGeneration);
        bool Current() => ReferenceEquals(intent, Volatile.Read(ref _latestPlayIntent)) &&
            close == Volatile.Read(ref _closeGeneration) && !_closing && !ct.IsCancellationRequested &&
            owner.ApiClient.IsCurrentContext(authority) && roomCurrent();
        try
        {
            if (!await ConfirmSoloStartAsync(intent, close, ct) || !Current()) return;
            if (HasRemoteAuthority)
            {
                await CloseAsync();
                close = Volatile.Read(ref _closeGeneration);
            }
            if (!Current() || !ReferenceEquals(owner, _activeAuthority)) return;
            // A rejected start cannot invalidate a skip on the surviving shuffle.
            // Publish the candidate only when PlayCore commits the new content.
            var controller = new ShufflePlaybackController(new ShufflesApi(owner.ApiClient), owner.ApiClient);
            await using var start = await controller.PrepareStartAsync(scope, ct);
            var shuffle = start.Shuffle;
            if (!Current()) return;
            int? libraryId = scope.Kind == "library" && int.TryParse(scope.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var library) ? library : null;
            await PlayWithOwnerAsync(shuffle.Current.ContentId, fromStart: true, libraryId: libraryId, shuffleId: shuffle.Id,
                authority: owner, cancellationToken: ct, confirmedIntent: intent, shuffleStart: new(controller, start.Activate, Current));
        }
        catch (OperationCanceledException) { }
        catch (ApiException error) when (error.StatusCode == 409) { if (Current()) ReportShuffleFailure(HudText("shuffle.nothingToPlay", "Nothing here can be played.")); }
        catch { if (Current()) ReportShuffleFailure(HudText("web.shuffle.startFailed", "Couldn't start shuffle.")); }
    }

    public async Task RefreshShuffleNextAsync()
    {
        if (!IsShufflePlayback) return;
        var shuffleId = ActiveShuffleId;
        try { await ShuffleController.RefreshAsync(); }
        catch (OperationCanceledException) { return; }
        catch { /* A transient read failure keeps the last server pick. */ }
        if (ActiveShuffleId == shuffleId) InvokeSubscribersSafely(ShuffleChanged, nameof(ShuffleChanged));
    }

    public async Task<bool> PickAnotherShuffleItemAsync()
    {
        if (!IsShufflePlayback || IsWatchTogetherPlayback || PendingShuffleHandoff != null) return false;
        _stillWatching.RecordViewerInteraction();
        var previous = ShuffleNext?.ContentId;
        var controller = ShuffleController;
        var shuffleId = ActiveShuffleId;
        var manager = _playbackManager;
        var lifetime = _playbackCts;
        var owner = _activeAuthority;
        var ownerToken = _authorityLifetimeCts.Token;
        var authority = owner.ApiClient.CaptureContext();
        bool Current() => ReferenceEquals(controller, _shuffleController) && ActiveShuffleId == shuffleId &&
            ReferenceEquals(manager, _playbackManager) && manager?.CurrentSessionEnded != true &&
            ReferenceEquals(lifetime, _playbackCts) && lifetime?.IsCancellationRequested != true &&
            !_closing && !IsWatchTogetherPlayback && !ownerToken.IsCancellationRequested &&
            ReferenceEquals(owner, _activeAuthority) && owner.ApiClient.IsCurrentContext(authority);
        try
        {
            await controller.PickAnotherAsync();
            if (!Current()) return false;
            InvokeSubscribersSafely(ShuffleChanged, nameof(ShuffleChanged));
            return ShuffleNext is { } next && next.ContentId != previous;
        }
        catch (OperationCanceledException) { }
        catch { if (Current()) ReportShuffleFailure(HudText("upNext.pickAnotherFailed", "Couldn't pick another.")); }
        return false;
    }

    public async Task StopShuffleAsync()
    {
        if (!IsShufflePlayback) return;
        var stop = ShuffleController.StopAsync(); // Retire authority before awaiting delete.
        CancelPlayingNext();
        try { await stop; } catch { /* Stop is locally final even if deletion fails. */ }
    }

    private async Task<PlayingNextResult> ContinueShuffleAsync(PlaybackStartTrigger trigger = PlaybackStartTrigger.Viewer)
    {
        if (ContentId == null || !IsShufflePlayback) return PlayingNextResult.Withheld;
        // The pick is the server's, so an automatic advance is claimed before
        // asking for it and announced once the pick is known.
        var contentId = ContentId; var shuffleId = ActiveShuffleId;
        var automatic = trigger == PlaybackStartTrigger.Automatic;
        if (automatic && (PendingShuffleHandoff != null || PendingReplacement() != null ||
            !_stillWatching.TryBeginAutomaticAdvance(contentId, null, StillWatchingThresholdSetting, IsWatchTogetherPlayback))) return PlayingNextResult.Withheld;
        var started = false;
        var owner = _activeAuthority;
        var ownerToken = _authorityLifetimeCts.Token;
        var manager = _playbackManager;
        var lifetime = _playbackCts;
        var controller = ShuffleController;
        var authority = owner.ApiClient.CaptureContext();
        var libraryId = ActiveLibraryId;
        // A canceled transport drain changes the request generation without replacing playback.
        bool SamePlayback() => ReferenceEquals(manager, _playbackManager) && ReferenceEquals(lifetime, _playbackCts) &&
            ContentId == contentId && ReferenceEquals(controller, _shuffleController) && ActiveShuffleId == shuffleId;
        bool Current() => SamePlayback() && manager?.CurrentSessionEnded != true && lifetime?.IsCancellationRequested != true &&
            !_closing && !ownerToken.IsCancellationRequested && ReferenceEquals(owner, _activeAuthority) && owner.ApiClient.IsCurrentContext(authority);
        var restoreFullscreen = _restoreFullscreenAfterPostRollContinue || State == PlayerState.Fullscreen || _videoWindow?.IsFullscreen == true;
        using var viewer = automatic ? null : BeginPlayIntent();
        var roomCurrent = CaptureSoloRoomGuard(viewer != null && ReferenceEquals(owner, _localAuthority)
            ? App.Services.GetService<WatchTogetherCoordinator>() : null);
        bool CanHandoff() => Current() && !IsWatchTogetherPlayback && roomCurrent();
        try
        {
            // Order and confirm the click before mutating the shuffle, not after the server commits it.
            if (viewer != null && ReferenceEquals(owner, _localAuthority) &&
                !await ConfirmSoloStartAsync(viewer, Volatile.Read(ref _closeGeneration), ownerToken)) return PlayingNextResult.Withheld;
            if (!CanHandoff()) return PlayingNextResult.Withheld;
            var shuffle = PendingShuffleHandoff ?? await controller.AdvanceAsync(contentId);
            if (shuffle == null) return PlayingNextResult.Withheld;
            void Commit()
            {
                // Reservation can be canceled during the transport drain. Only
                // consume the pick when PlayCore takes the outgoing playback.
                started = true;
                if (automatic) _stillWatching.ExpectAutomaticStart(shuffle.Current.ContentId);
                _stillWatching.ConsumeStart(shuffle.Current.ContentId);
            }
            var handoff = new ShuffleStart(controller, Commit, CanHandoff);
            // A newer prompt doesn't own playback. An accepted replacement does take priority,
            // even if it reserves between this check and admission. Never repeat /advance.
            while (!started && CanHandoff())
            {
                if (PendingReplacement() is { } replacement) await replacement;
                else await PlayWithOwnerAsync(shuffle.Current.ContentId, fromStart: true, libraryId: libraryId, shuffleId: shuffle.Id,
                    authority: owner, cancellationToken: ownerToken, automaticContinuation: automatic, confirmedIntent: viewer,
                    committedShufflePick: true, shuffleStart: handoff);
            }
            if (started && restoreFullscreen && !ownerToken.IsCancellationRequested && ReferenceEquals(owner, _activeAuthority)) RestoreFullscreenAfterPostRollContinue();
        }
        catch (Exception error)
        {
            if (Current())
            {
                // A canceled mutation (including an HTTP timeout) must not start a retry loop either.
                if (error is not OperationCanceledException)
                    ReportShuffleFailure(HudText("upNext.shuffleContinueFailed", "Couldn't continue the shuffle."));
                if (!started) return PlayingNextResult.ShuffleFailed;
            }
        }
        finally
        {
            // A pick that failed, was cancelled or was superseded started nothing:
            // the attempt does not count and this title may still advance.
            if (automatic && !started && SamePlayback())
                _stillWatching.CancelAutomaticAdvance(contentId);
            if (started) _restoreFullscreenAfterPostRollContinue = false;
        }
        return started ? PlayingNextResult.Admitted : PlayingNextResult.Withheld;
    }

    private static string WatchPreparationKey(string contentId, int? libraryId, int? fileId)
        => libraryId == null && fileId == null ? contentId : $"{contentId}\0library:{libraryId}\0file:{fileId}";
}
