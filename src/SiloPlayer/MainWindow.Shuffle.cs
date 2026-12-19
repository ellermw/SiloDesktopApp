using Microsoft.Extensions.DependencyInjection;
using SiloPlayer.Core.Services;

namespace SiloPlayer;

public sealed partial class MainWindow
{
    private sealed record ShuffleAction(PlaybackManager? Manager, string ShuffleId, long Presentation);
    private ShuffleAction? _pendingShuffleAction;
    private bool ShuffleActionPending => _pendingShuffleAction is { } action &&
        action.Presentation == Volatile.Read(ref _playingNextPresentationGeneration) &&
        ReferenceEquals(action.Manager, _playerService.Manager) && action.ShuffleId == _playerService.ActiveShuffleId;

    private bool EndShuffleAction(ShuffleAction action)
    {
        // A dismissed card's request can finish after its successor started another one.
        if (!ReferenceEquals(action, _pendingShuffleAction)) return false;
        var current = ShuffleActionPending;
        _pendingShuffleAction = null;
        return current;
    }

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
        PlayingNextPlayNowButton.IsEnabled = hasNext && !ShuffleActionPending;
        PlayingNextPickAnother.IsEnabled = PlayingNextPlayNowButton.IsEnabled && _playerService.PendingShuffleHandoff == null;
        PlayingNextStopShuffle.IsEnabled = !ShuffleActionPending;
        // A new pick never shows under the previous pick's poster.
        DropStalePlayingNextArt();
        if (hasNext) _ = LoadPlayingNextPosterAsync();
        else StopPlayingNextCountdown();
        UpdatePlayingNextAutoPlayVisuals();
    }

    private async void PlayingNextPickAnother_Click(object sender, RoutedEventArgs e)
    {
        if (ShuffleActionPending || _playerService.ActiveShuffleId is not { } shuffleId) return;
        var presentation = Volatile.Read(ref _playingNextPresentationGeneration);
        var action = _pendingShuffleAction = new ShuffleAction(_playerService.Manager, shuffleId, presentation);
        StopPlayingNextCountdown(); UpdateShufflePostRoll();
        var picked = false;
        try
        {
            picked = await _playerService.PickAnotherShuffleItemAsync();
        }
        finally
        {
            if (EndShuffleAction(action) && PlayingNextOverlay.Visibility == Visibility.Visible)
            {
                if (picked && _failedShufflePresentation == presentation) _failedShufflePresentation = -1;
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
        if (ShuffleActionPending || !_playerService.IsShufflePlayback) return;
        StopPlayingNextCountdown(); PlayingNextOverlay.Visibility = Visibility.Collapsed;
        await _playerService.StopShuffleAsync();
    }
}
