using Microsoft.Extensions.DependencyInjection;
using SiloPlayer.Core.Services;

namespace SiloPlayer;

public sealed partial class MainWindow
{
    private bool _shufflePickPending;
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
        PlayingNextPlayNowButton.IsEnabled = hasNext && !_shufflePickPending;
        _retryShuffleRefresh = hasNext && _playerService.NeedsShuffleRefresh;
        Services.Localized.SetContent(PlayingNextPickAnother, _retryShuffleRefresh ? "common.retry" : "upNext.pickAnother");
        var pickUnavailable = hasNext && !_retryShuffleRefresh && !_playerService.CanPickAnotherShuffleItem;
        PlayingNextPickAnother.IsEnabled = PlayingNextPlayNowButton.IsEnabled && !pickUnavailable;
        Microsoft.UI.Xaml.Controls.ToolTipService.SetToolTip(PlayingNextPickAnother,
            pickUnavailable ? _playerService.ShufflePickUnavailable : null);
        PlayingNextStopShuffle.IsEnabled = !_shufflePickPending;
        // A new pick never shows under the previous pick's poster.
        DropStalePlayingNextArt();
        if (hasNext) _ = LoadPlayingNextPosterAsync();
        else StopPlayingNextCountdown();
        UpdatePlayingNextAutoPlayVisuals();
    }

    private async void PlayingNextPickAnother_Click(object sender, RoutedEventArgs e)
    {
        if (_shufflePickPending || !_playerService.IsShufflePlayback) return;
        var owner = _playerService.ActiveShuffleId;
        var retry = _retryShuffleRefresh;
        var succeeded = false;
        _shufflePickPending = true; StopPlayingNextCountdown(); UpdateShufflePostRoll();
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
            _shufflePickPending = false;
            if (owner == _playerService.ActiveShuffleId && PlayingNextOverlay.Visibility == Visibility.Visible)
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
        if (_shufflePickPending || !_playerService.IsShufflePlayback) return;
        StopPlayingNextCountdown(); PlayingNextOverlay.Visibility = Visibility.Collapsed;
        await _playerService.StopShuffleAsync();
    }
}
