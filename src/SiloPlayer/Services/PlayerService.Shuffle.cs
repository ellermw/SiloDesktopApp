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
    public MediaItem? ShuffleNext => _shuffleController?.NextFor(ContentId);
    public bool CanPickAnotherShuffleItem => _shuffleController?.CanPickAnother == true;
    internal bool NeedsShuffleRefresh => _shuffleController?.NeedsAdvanceRefresh == true;
    internal string ShufflePickUnavailable => HudText("upNext.pickAnotherUnavailable", "Play the pending shuffle pick before choosing another.");
    public string? ShuffleScopeLabel => ActiveShuffle?.Scope.Label;
    public event Action? ShuffleChanged;
    public event Action<string>? ShuffleFailed;

    private void ReportShuffleFailure(string message)
    {
        ErrorMessage = message;
        InvokeSubscribersSafely(ShuffleFailed, message, nameof(ShuffleFailed));
    }

    public async Task StartShuffleAsync(ShuffleScopeRequest scope, CancellationToken ct = default)
    {
        if (IsWatchTogetherPlayback || _closing) return;
        if (HasRemoteAuthority) await CloseAsync();
        ct.ThrowIfCancellationRequested();
        var owner = _localAuthority;
        var closeGeneration = Volatile.Read(ref _closeGeneration);
        var start = ShuffleController.BeginStart(scope, ct);
        bool Current() => ReferenceEquals(owner, _activeAuthority) && closeGeneration == Volatile.Read(ref _closeGeneration) &&
            !_closing && !IsWatchTogetherPlayback && _shuffleController?.IsCurrent(start) == true;
        try
        {
            var shuffle = await start.Creation;
            if (!Current()) return;
            int? libraryId = scope.Kind == "library" && int.TryParse(scope.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var library) ? library : null;
            await PlayWithOwnerAsync(shuffle.Current.ContentId, fromStart: true, libraryId: libraryId, shuffleId: shuffle.Id,
                authority: owner, cancellationToken: ct, shuffleStart: start);
        }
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
        if (!IsShufflePlayback || IsWatchTogetherPlayback) return false;
        _stillWatching.RecordViewerInteraction();
        var shuffleId = ActiveShuffleId; var generation = Volatile.Read(ref _playRequestGeneration);
        bool Current() => ActiveShuffleId == shuffleId && generation == Volatile.Read(ref _playRequestGeneration) && !_closing;
        try
        {
            var picked = await ShuffleController.PickAnotherAsync();
            if (!Current()) return false;
            if (!picked) ReportShuffleFailure(ShufflePickUnavailable);
            else InvokeSubscribersSafely(ShuffleChanged, nameof(ShuffleChanged));
            return picked;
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

    private async Task ContinueShuffleAsync(PlaybackStartTrigger trigger = PlaybackStartTrigger.Viewer)
    {
        if (ContentId == null || !IsShufflePlayback) return;
        // The pick is the server's, so an automatic advance is claimed before
        // asking for it and announced once the pick is known.
        var contentId = ContentId; var shuffleId = ActiveShuffleId;
        long? viewerRevision = trigger == PlaybackStartTrigger.Viewer ? ShuffleController.PendingStartRevision : null;
        if (trigger == PlaybackStartTrigger.Automatic &&
            !_stillWatching.TryBeginAutomaticAdvance(contentId, null, StillWatchingThresholdSetting, IsWatchTogetherPlayback)) return;
        var started = false;
        var owner = _activeAuthority;
        var ownerToken = _authorityLifetimeCts.Token;
        var generation = Volatile.Read(ref _playRequestGeneration);
        var authority = owner.ApiClient.CaptureContext();
        var libraryId = ActiveLibraryId;
        bool Current() => ContentId == contentId && generation == Volatile.Read(ref _playRequestGeneration)
            && (!viewerRevision.HasValue || viewerRevision == _shuffleController?.PendingStartRevision)
            && ActiveShuffleId == shuffleId && !_closing && !ownerToken.IsCancellationRequested && ReferenceEquals(owner, _activeAuthority) && owner.ApiClient.IsCurrentContext(authority);
        var restoreFullscreen = _restoreFullscreenAfterPostRollContinue || State == PlayerState.Fullscreen || _videoWindow?.IsFullscreen == true;
        try
        {
            var advance = ShuffleController.AdvanceAsync(contentId, deferUntilPlayback: true);
            InvokeSubscribersSafely(ShuffleChanged, nameof(ShuffleChanged));
            var shuffle = await advance;
            if (shuffle == null || !Current()) return;
            if (trigger == PlaybackStartTrigger.Automatic) _stillWatching.ExpectAutomaticStart(shuffle.Current.ContentId);
            started = true;
            await PlayWithOwnerAsync(shuffle.Current.ContentId, fromStart: true, libraryId: libraryId, shuffleId: shuffle.Id,
                authority: owner, cancellationToken: ownerToken, automaticContinuation: trigger == PlaybackStartTrigger.Automatic,
                viewerShuffleRevision: viewerRevision);
            if (restoreFullscreen && !ownerToken.IsCancellationRequested && ReferenceEquals(owner, _activeAuthority)) RestoreFullscreenAfterPostRollContinue();
        }
        catch (OperationCanceledException) { }
        catch { if (Current()) ReportShuffleFailure(HudText("upNext.shuffleContinueFailed", "Couldn't continue the shuffle.")); }
        finally
        {
            // A pick that failed, was cancelled or was superseded started nothing:
            // the attempt does not count and this title may still advance.
            if (trigger == PlaybackStartTrigger.Automatic && !started) _stillWatching.CancelAutomaticAdvance(contentId);
            if (ContentId == contentId && ActiveShuffleId == shuffleId && !_closing)
                InvokeSubscribersSafely(ShuffleChanged, nameof(ShuffleChanged));
            _restoreFullscreenAfterPostRollContinue = false;
        }
    }

    private static string WatchPreparationKey(string contentId, int? libraryId, int? fileId)
        => libraryId == null && fileId == null ? contentId : $"{contentId}\0library:{libraryId}\0file:{fileId}";
}
