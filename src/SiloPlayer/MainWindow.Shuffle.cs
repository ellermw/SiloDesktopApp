using Microsoft.Extensions.DependencyInjection;
using SiloPlayer.Core.Services;

namespace SiloPlayer;

public sealed partial class MainWindow
{
    private sealed record PendingShufflePick(string ShuffleId, string? ContentId, long Presentation);
    private PendingShufflePick? _pendingShufflePick;
    private bool ShufflePickPending => _pendingShufflePick is { } pick &&
        pick.Presentation == _playingNextPresentationGeneration && pick.ShuffleId == _playerService.ActiveShuffleId &&
        pick.ContentId == _playerService.ContentId;
    private bool _retryShuffleRefresh;
    private long? _heldShufflePresentation;
    private void OnShuffleChanged() => DispatcherQueue.TryEnqueue(UpdateShufflePostRoll);
    private void OnShuffleFailed(string message) => DispatcherQueue.TryEnqueue(() =>
        App.Services.GetRequiredService<Services.ToastService>().Error(message));

    private void RestoreEndedShufflePostRoll(string? contentId, string? shuffleId, long presentation)
    {
        if (shuffleId == null || shuffleId != _playerService.ActiveShuffleId || contentId != _playerService.ContentId ||
            presentation != _playingNextPresentationGeneration || !_playerService.IsPostRollVideoEnded ||
            _playerService.IsSwitchingContent || PlayingNextOverlay.Visibility != Visibility.Collapsed) return;

        // No new EOF will arrive for this card. Leave the next attempt to the viewer.
        _heldShufflePresentation = presentation;
        PlayingNextOverlay.Visibility = Visibility.Visible;
        ShowPlayingNextFinishingArtAtEnd();
        UpdateShufflePostRoll();
        if (!_playingNextAutoPlayLoaded) _ = RefreshPlayingNextAutoPlayAsync(presentation);
    }

    private void UpdateShufflePostRoll()
    {
        var active = _playerService.IsShufflePlayback;
        PlayingNextShuffleScope.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        PlayingNextShuffleActions.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        PlayingNextFinishedDescription.Text = PlayingNextFinishedDescriptionText(active);
        if (!active || PlayingNextOverlay.Visibility != Visibility.Visible) return;
        PlayingNextShuffleScope.Text = PlayingNextShuffleScopeText(_playerService.ShuffleScopeLabel);
        var hasNext = _playerService.HasNextEpisodeForCurrentPlayback;
        PlayingNextLabelText.Text = PlayingNextLabel(hasNext);
        PlayingNextEpisodePanel.Visibility = hasNext ? Visibility.Visible : Visibility.Collapsed;
        PlayingNextFinishedPanel.Visibility = hasNext ? Visibility.Collapsed : Visibility.Visible;
        PlayingNextTitleText.Text = _playerService.NextEpisodeHeading ?? "";
        PlayingNextSeriesText.Text = _playerService.NextEpisodeSeriesTitle ?? "";
        // The overview follows the same spoiler policy as regular Playing Next.
        var spoilers = App.Services.GetRequiredService<EpisodeSpoilerPreferences>();
        ShowPlayingNextOverview(spoilers.ShouldHideOverviews);
        if (!spoilers.IsLoadedForCurrentContext) _ = UpdatePlayingNextOverviewAsync(_playingNextPresentationGeneration);
        PlayingNextMetaText.Text = FormatPlayingNextMeta(
            _playerService.NextEpisodeAirDateLabel is null ? _playerService.NextEpisodeAirDate : null,
            _playerService.NextEpisodeRuntime);
        PlayingNextMetaText.Visibility = string.IsNullOrWhiteSpace(PlayingNextMetaText.Text) ? Visibility.Collapsed : Visibility.Visible;
        PlayingNextPlayNowButton.IsEnabled = hasNext && !ShufflePickPending;
        _retryShuffleRefresh = hasNext && _playerService.NeedsShuffleRefresh;
        Services.Localized.SetContent(PlayingNextPickAnother, _retryShuffleRefresh ? "common.retry" : "upNext.pickAnother");
        var pickUnavailable = hasNext && !_retryShuffleRefresh && !_playerService.CanPickAnotherShuffleItem;
        PlayingNextPickAnother.IsEnabled = PlayingNextPlayNowButton.IsEnabled && !pickUnavailable;
        Microsoft.UI.Xaml.Controls.ToolTipService.SetToolTip(PlayingNextPickAnother,
            pickUnavailable ? _playerService.ShufflePickUnavailable : null);
        PlayingNextStopShuffle.IsEnabled = !ShufflePickPending;
        // A new pick never shows under the previous pick's poster.
        DropStalePlayingNextArt();
        if (hasNext) _ = LoadPlayingNextPosterAsync();
        else StopPlayingNextCountdown();
        UpdatePlayingNextAutoPlayVisuals();
    }

    private async void PlayingNextPickAnother_Click(object sender, RoutedEventArgs e)
    {
        if (ShufflePickPending || _playerService.ActiveShuffleId is not { } shuffleId) return;
        var pick = new PendingShufflePick(shuffleId, _playerService.ContentId, _playingNextPresentationGeneration);
        var retry = _retryShuffleRefresh;
        var succeeded = false;
        _pendingShufflePick = pick;
        StopPlayingNextCountdown(); UpdateShufflePostRoll();
        try
        {
            if (retry)
            {
                await _playerService.RefreshShuffleNextAsync();
                succeeded = true;
            }
            else succeeded = await _playerService.PickAnotherShuffleItemAsync();
        }
        finally
        {
            // A later card can start its own pick before this request returns.
            var ownsPick = ReferenceEquals(_pendingShufflePick, pick);
            var current = ownsPick && ShufflePickPending;
            if (ownsPick) _pendingShufflePick = null;
            if (current && PlayingNextOverlay.Visibility == Visibility.Visible)
            {
                if (succeeded && !_playerService.NeedsShuffleRefresh) _heldShufflePresentation = null;
                _playingNextRemaining = PlayingNextCountdownSeconds;
                PlayingNextCountdownText.Text = PlayingNextCountdown(_playingNextRemaining);
                PlayingNextCountdownRing.Value = _playingNextRemaining;
                UpdateShufflePostRoll();
                if (PlayingNextCountdownAllowed && _playerService.HasNextEpisodeForCurrentPlayback && _playerService.IsPostRollVideoEnded) StartPlayingNextCountdown();
            }
        }
    }

    private async void PlayingNextStopShuffle_Click(object sender, RoutedEventArgs e)
    {
        if (ShufflePickPending || !_playerService.IsShufflePlayback) return;
        StopPlayingNextCountdown(); PlayingNextOverlay.Visibility = Visibility.Collapsed;
        await _playerService.StopShuffleAsync();
    }
}
