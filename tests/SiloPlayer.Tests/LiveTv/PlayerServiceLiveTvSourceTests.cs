namespace SiloPlayer.Tests.LiveTv;

/// <summary>
/// A live channel has no playback session: a library path that ran for it would report progress, open a
/// playback socket or start recovery for nothing. Each of the player's entry points looks for one first.
/// </summary>
public sealed class PlayerServiceLiveTvSourceTests
{
    private static string Read(params string[] path) => File.ReadAllText(Path.Combine([TestRepository.Root, "src", "SiloPlayer", .. path])).Replace("\r\n", "\n");
    private static readonly string Service = Read("Services", "PlayerService.cs");

    [Theory]
    [InlineData("_mpvPositionHandler = (pos) =>\n        {")]
    [InlineData("_mpvDurationHandler = (dur) =>\n        {")]
    [InlineData("_mpvPauseHandler = (paused) =>\n        {")]
    [InlineData("_mpvBufferingHandler = (buffering) =>\n        {")]
    [InlineData("_mpvFileLoadedHandler = () =>\n        {")]
    [InlineData("_mpvPlaybackRestartedHandler = () =>\n        {")]
    [InlineData("_mpvPlaybackEndedHandler = () =>\n        {")]
    [InlineData("private void CheckPlaybackStall()\n    {")]
    [InlineData("public void RequestUserPauseToggle()\n    {")]
    [InlineData("public void SetPaused(bool paused)\n    {")]
    public void TheFirstLineOfAnEntryPointLooksForALiveChannel(string entry)
    {
        var at = Service.IndexOf(entry, StringComparison.Ordinal);
        Assert.True(at >= 0, entry);
        Assert.StartsWith("if (_live ", Service[(at + entry.Length)..].TrimStart());
    }

    [Fact]
    public void EveryMpvEventIsGuarded()
    {
        var wiring = Service[Service.IndexOf("private void WireMpvEvents()", StringComparison.Ordinal)..Service.IndexOf("private void ReconcilePlaybackSurfaceStateAfterLoad", StringComparison.Ordinal)];
        // A handler added later has to say what a live channel makes of it.
        Assert.Equal(13, System.Text.RegularExpressions.Regex.Count(wiring, @"_mpv\.\w+ \+= "));
        Assert.Contains("if (_live != null) return;", Service[Service.IndexOf("private void HandleMpvFailure(", StringComparison.Ordinal)..][..300]);
        Assert.Contains("if (_live is { } live) { live.OnInputFailed(failure.FileGeneration); return; }", Read("Services", "PlayerService.Preferences.cs"));
    }

    [Fact]
    public void TheChannelIsGivenUpBeforeAnythingElseIsStopped()
    {
        var close = Service[Service.IndexOf("private async Task CloseCoreAsync()", StringComparison.Ordinal)..];
        var live = close.IndexOf("await StopLiveChannelAsync();", StringComparison.Ordinal);
        Assert.InRange(live, 0, close.IndexOf("_mpv?.Stop();", StringComparison.Ordinal));
        // Nothing is awaited before it: a profile switch that follows finds the session's stop already sent.
        Assert.DoesNotContain("await", close[..live]);

        var play = Service[Service.IndexOf("private async Task PlayWithOwnerAsync(", StringComparison.Ordinal)..];
        var gate = play.IndexOf("await _authoritySwitchGate.WaitAsync(cancellationToken);", StringComparison.Ordinal);
        Assert.InRange(play.IndexOf("if (_channel != null && tvProgram == null) await CloseAsync();", StringComparison.Ordinal), gate, play.IndexOf("await PlayRequestAsync(", StringComparison.Ordinal));

        var stop = Read("Services", "PlayerService.LiveTv.cs");
        var stopping = stop[stop.IndexOf("private void StopLiveChannel(", StringComparison.Ordinal)..];
        Assert.InRange(stopping.IndexOf("live.StopAsync()", StringComparison.Ordinal), 0, stopping.IndexOf("mpv.Stop();", StringComparison.Ordinal));
        // Without a video output mpv would draw no cover before the first picture. It goes with the channel.
        Assert.InRange(stopping.IndexOf("KeepVideoOutput(mpv, false);", StringComparison.Ordinal), stopping.IndexOf("mpv.Stop();", StringComparison.Ordinal), stopping.IndexOf("_live = null;", StringComparison.Ordinal));
        var opening = stop[stop.IndexOf("private void BeginLiveChannel(", StringComparison.Ordinal)..];
        Assert.InRange(opening.IndexOf("KeepVideoOutput(mpv, true);", StringComparison.Ordinal), 0, opening.IndexOf("SetState(PlayerState.Expanded);", StringComparison.Ordinal));
        Assert.Contains("Volatile.Read(ref _liveStopping)", Service);
    }

    /// <summary>A program is the library's to play and the channel's to end: each way out of the library's player asks for the channel first.</summary>
    [Theory]
    [InlineData("private void EnterPlaybackTerminalState(", "FailTvProgram(tv, error);", "RetireNativeMenus();")]
    [InlineData("private void ProcessClaimedMpvEnd(", "tv.Channel.OnProgramEnded(", "HandleSeriesEnd(end);")]
    [InlineData("private async Task MonitorFileLoadAsync(", "tv.Channel.OnProgramFailed(", "await CloseAsync();")]
    [InlineData("private void SeekCore(", "Math.Min(positionSeconds, tv.LivePosition)", "SeekLoadedTransport(")]
    [InlineData("private string? GetPrefsKey()", "if (_tvProgram != null) return null;", "return wd.SeriesId;")]
    [InlineData("private async Task AutoDetectNextEpisodeAsync(", "_tvProgram != null) return;", "_episodeNavigation.TrySetResolved(")]
    public void WhatTheLibraryDoesWithATitleIsAskedOfTheChannelFirst(string entry, string channel, string library)
    {
        var at = Service.IndexOf(entry, StringComparison.Ordinal);
        Assert.True(at >= 0, entry);
        var asked = Service.IndexOf(channel, at, StringComparison.Ordinal);
        Assert.InRange(asked, at, Service.IndexOf(library, at, StringComparison.Ordinal));
    }

    [Fact]
    public void AProgramLeavesTheWindowAndItsStateToTheChannel()
    {
        var core = Service[Service.IndexOf("private async Task PlayCoreAsync(", StringComparison.Ordinal)..Service.IndexOf("DescribePlaybackError(Exception ex)", StringComparison.Ordinal)];
        Assert.Contains("ForChannel = tvProgram != null,", core);
        Assert.Contains("if (tvProgram == null) SetState(IsAudiobook", core);
        var failed = core.IndexOf("FailTvProgram(tvProgram, ex);", StringComparison.Ordinal);
        Assert.InRange(failed, 0, core.LastIndexOf("SetState(PlayerState.Idle);", StringComparison.Ordinal));
        var schedule = Read("Services", "PlayerService.TvSchedule.cs");
        Assert.DoesNotContain("SetState(", schedule);
        Assert.DoesNotContain("PlaybackProgressUpdated", schedule);
        // The next program, or a live channel, may need the stream this one had.
        Assert.Contains("program.Channel.ProgramStopping(stopping);", schedule);
        Assert.Contains("AddSingleton<SiloPlayer.Services.LiveTv.IScheduledChannelPlayer, ScheduledChannelPlayer>()", Read("App.xaml.cs"));
    }

    [Fact]
    public void AProfileSwitchLeavesTheChannelFirst()
    {
        var window = Read("MainWindow.xaml.cs");
        var handler = window[window.IndexOf("private void SwitchProfile_Click(", StringComparison.Ordinal)..window.IndexOf("private async void Logout_Click(", StringComparison.Ordinal)];
        Assert.Contains("Navigate<ProfileSelectPage>", handler);
        Assert.DoesNotContain("CloseAsync()", handler);
        var picker = Read("Views", "ProfileSelectPage.xaml.cs");
        Assert.Contains("ViewModel.BeforeProfileSwitch = player.CloseBeforeProfileSwitchAsync;", picker);
        Assert.Contains("await player.LogoutAfterPlaybackAsync();", picker);
        var model = Read("ViewModels", "ProfileSelectViewModel.cs");
        var select = model[model.IndexOf("private async Task<bool> SelectAfterPlaybackAsync(", StringComparison.Ordinal)..];
        Assert.InRange(select.IndexOf("await end(profile.Id)", StringComparison.Ordinal), 0, select.IndexOf("_authService.SelectProfile(", StringComparison.Ordinal));
        var service = Read("Services", "PlayerService.ProfileSwitch.cs");
        var change = service[service.IndexOf("public async Task<IDisposable?> CloseBeforeProfileSwitchAsync(", StringComparison.Ordinal)..];
        var close = change.IndexOf("await CloseLocalAsync()", StringComparison.Ordinal);
        Assert.InRange(change.IndexOf("IsLiveTv", StringComparison.Ordinal), 0, close);
        Assert.InRange(close, 0, change.IndexOf("await DrainOutgoingPlaybackAsync()", StringComparison.Ordinal));
        Assert.Contains("live.DrainRetirementAsync()", Read("Services", "PlayerService.LiveTv.cs"));
    }

    [Fact]
    public void TheChannelListIsRegisteredAndGivesThePictureItsWindowBack()
    {
        Assert.Contains("AddSingleton<SiloPlayer.Services.LiveTv.ITvChannelTray, SiloPlayer.Services.LiveTv.LiveChannelTray>()", Read("App.xaml.cs"));
        var window = Read("Services", "LiveTv", "ChannelTrayWindow.cs");
        var close = window[window.IndexOf("internal void Close()", StringComparison.Ordinal)..];
        // Every way out of the list comes through here, and leaving the channel is one of them.
        Assert.Contains("_player.InsetLivePicture(0, 0);", close);
        Assert.Contains("_live.SetBrowsing(false);", close);
        // mpv draws anew for it: never on the UI thread.
        var inset = Read("Services", "PlayerService.LiveTvTray.cs");
        Assert.InRange(inset.IndexOf("_liveOutput.ContinueWith(", StringComparison.Ordinal), 0, inset.IndexOf("SetProperty(\"video-margin-ratio-right\"", StringComparison.Ordinal));
        // The number pad's digits are digits as well.
        Assert.Contains(">= 0x60 and <= 0x69 => ((char)(vk - 0x30)).ToString()", Read("Services", "MpvVideoWindow.cs"));
    }

    [Fact]
    public void TheRowInTheSidebarIsMadeOnlyWithoutALivePage()
    {
        var entry = Read("MainWindow.LiveTv.cs");
        Assert.Contains("if (App.Services.GetService<ILivePage>() != null", entry);
        Assert.Contains("Visibility = Visibility.Collapsed", entry);
        Assert.Contains("AddSingleton<SiloPlayer.Core.Services.Tv.ILiveChannelPlayer, LiveChannelPlayer>()", Read("App.xaml.cs"));
    }

    [Fact]
    public void TheSessionsAddressIsNeverLogged()
    {
        foreach (var file in new[] { "PlayerService.LiveTv.cs", "PlayerService.LiveTvOsc.cs", Path.Combine("LiveTv", "LiveChannelPlayback.cs") })
            foreach (var line in Read("Services", file).Split('\n').Where(line => line.Contains("LogToFile(", StringComparison.Ordinal)))
                Assert.DoesNotMatch("(?i)url|master|address|\\.Message", line);
    }
}
