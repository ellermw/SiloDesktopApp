namespace SiloPlayer.Tests;

/// <summary>
/// Lifecycle rules of the player that only the WinUI host can run. They are pinned on the source,
/// as the other window and player rules in this project are.
/// </summary>
public sealed class PlaybackCloseLifecycleSourceTests
{
    private static string Source(params string[] path) =>
        File.ReadAllText(Path.Combine([TestRepository.Root, "src", "SiloPlayer", .. path]));

    private static string Between(string text, string start, string end)
    {
        var from = text.IndexOf(start, StringComparison.Ordinal);
        Assert.True(from >= 0, $"Missing: {start}");
        var to = text.IndexOf(end, from + start.Length, StringComparison.Ordinal);
        Assert.True(to > from, $"Missing after it: {end}");
        return text[from..to];
    }

    [Fact]
    public void AnOrdinaryWindowCloseStopsPlaybackAndWaitsForTheFinalPositionBeforeClosing()
    {
        var shell = Source("MainWindow.xaml.cs");
        var close = Between(shell, "private async Task CloseWithAppUpdatesAsync()", "private async Task DrainPlaybackForCloseAsync()");
        var guard = close.IndexOf("if (!await PrepareAppUpdateExitAsync()) return;", StringComparison.Ordinal);
        var drain = close.IndexOf("await DrainPlaybackForCloseAsync();", StringComparison.Ordinal);
        var receiver = close.IndexOf("ShutdownAsync()", StringComparison.Ordinal);
        var closed = close.IndexOf("Close();", StringComparison.Ordinal);
        // After the guards that may keep the window open, before anything that ends the process.
        Assert.True(guard >= 0 && drain > guard && receiver > drain && closed > receiver);

        var body = Between(shell, "private async Task DrainPlaybackForCloseAsync()", "private void OnWindowClosed(");
        Assert.Contains("await _playerService.CloseAsync().WaitAsync(drain.Token);", body);
        Assert.Contains("await _playerService.AllPendingProgressSaves.WaitAsync(drain.Token);", body);
        // An unreachable server must not hold the window open, and a failed stop must not block the close.
        Assert.Contains("new CancellationTokenSource(TimeSpan.FromSeconds(5))", body);
        Assert.Contains("catch (Exception ex)", body);
        // The SiloCast receiver ends a cast session itself in the shutdown that follows.
        Assert.Contains("if (_playerService.HasRemoteAuthority) return;", body);
    }

    [Fact]
    public void APlayerThatFailsToStartIsDroppedSoTheNextRequestBuildsANewOne()
    {
        var player = Source("Services", "PlayerService.cs");
        var ensure = Between(player, "private void EnsureMpvInitialized()", "private void SendThemeToOsc()");
        var publication = Between(ensure, "lock (_mpvLifecycleGate)", "\n        }");
        Assert.Contains("_videoWindow = video = new MpvVideoWindow();", publication);
        Assert.Contains("_mpv = player = new MpvPlayer();", publication);

        var startup = ensure[ensure.IndexOf("lock (_mpvLifecycleGate)", StringComparison.Ordinal)..];
        var guarded = Between(startup, "try", "\n        }");
        var create = guarded.IndexOf("video.Create(", StringComparison.Ordinal);
        var initialize = guarded.IndexOf("player.InitializeWithWindow(", StringComparison.Ordinal);
        Assert.True(create >= 0 && initialize > create, "Window and player initialization must sit inside the guarded block.");
        var handler = Between(startup, "catch", "\n        }");
        var reset = handler.IndexOf("ResetFailedMpvInitialization();", StringComparison.Ordinal);
        Assert.True(reset >= 0 && handler.IndexOf("throw;", StringComparison.Ordinal) > reset);
    }

    [Fact]
    public void TheAudiobookSleepTimerCannotEndTheProcessFromItsPoolThread()
    {
        var player = Source("Services", "PlayerService.cs");
        var timer = Between(player, "_audiobookSleepTimer = new Timer(_ =>", "}, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));");
        var outerTry = timer.IndexOf("try", StringComparison.Ordinal);
        Assert.True(outerTry >= 0 && outerTry < timer.IndexOf("AudiobookSleepDeadline.HasValue", StringComparison.Ordinal));
        Assert.Contains("catch (Exception ex)", timer);
        // A retired player must still clear the timer, or it would fire every second.
        var innerTry = timer.IndexOf("try", outerTry + 1, StringComparison.Ordinal);
        var pause = timer.IndexOf("_mpv?.Pause();", StringComparison.Ordinal);
        Assert.True(innerTry > outerTry && pause > innerTry);
        Assert.Contains("finally { ClearAudiobookSleepTimer(); }", timer[pause..]);
    }

    [Fact]
    public void WatchTogetherHandlesSignOutOnTheUiThread()
    {
        var coordinator = Source("Services", "WatchTogetherCoordinator.cs");
        Assert.Contains("auth.LoggedOut += () => Dispatch(ClearActiveRoom);", coordinator);
        Assert.Contains("auth.ProfileVerificationRequired += () => Dispatch(ClearActiveRoom);", coordinator);
        Assert.Contains("auth.UserChanged += () => Dispatch(() => EnsureCurrentAuthority());", coordinator);
        // Direct subscriptions ran the room and timer cleanup on the token-refresh pool thread.
        Assert.DoesNotContain("+= ClearActiveRoom;", coordinator);
        var dispatch = Between(coordinator, "private void Dispatch(Action action)", "public WatchTogetherRoomViewModel? ActiveRoom");
        Assert.Contains("if (_dispatcher.HasThreadAccess) action();", dispatch);
    }
}
