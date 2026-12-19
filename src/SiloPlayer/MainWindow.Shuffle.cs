using Microsoft.Extensions.DependencyInjection;
using SiloPlayer.Core.Services;

namespace SiloPlayer;

public sealed partial class MainWindow
{
    private bool _shufflePickPending;
    private void OnShuffleChanged() => DispatcherQueue.TryEnqueue(UpdateShufflePostRoll);
    private void OnShuffleFailed(string message) => DispatcherQueue.TryEnqueue(() =>
        App.Services.GetRequiredService<Services.ToastService>().Error(message));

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
        PlayingNextPickAnother.IsEnabled = PlayingNextPlayNowButton.IsEnabled && _playerService.PendingShuffleHandoff == null;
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
        var presentation = Volatile.Read(ref _playingNextPresentationGeneration);
        _shufflePickPending = true; StopPlayingNextCountdown(); UpdateShufflePostRoll();
        try
        {
            if (await _playerService.PickAnotherShuffleItemAsync() && _failedShufflePresentation == presentation)
                _failedShufflePresentation = -1;
        }
        finally
        {
            _shufflePickPending = false;
            if (owner == _playerService.ActiveShuffleId && presentation == Volatile.Read(ref _playingNextPresentationGeneration) &&
                PlayingNextOverlay.Visibility == Visibility.Visible)
            {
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
