using System.Diagnostics;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public class StartupFrameTelemetryTests
{
    [Fact]
    public void First_output_is_once_per_attempt_and_rebuffers_cannot_overwrite_startup()
    {
        var timer = new StartupFrameTelemetry(); timer.Reset(100);
        Assert.Equal("2000", timer.Observe("a", 100 + 2 * Stopwatch.Frequency)!["first_frame_ms"]);
        Assert.Null(timer.Observe("a", 100 + 7 * Stopwatch.Frequency));
        Assert.Empty(timer.Observe("replan", 100 + 9 * Stopwatch.Frequency)!);
    }
    [Fact]
    public void Automatic_start_has_no_invented_viewer_latency()
    {
        var timer = new StartupFrameTelemetry(); timer.Reset(null);
        Assert.Empty(timer.Observe("auto", Stopwatch.GetTimestamp())!);
    }

    [Theory]
    [InlineData("loading failed", PlaybackRouteFailure.MediaLoad)]
    [InlineData("unrecognized file format", PlaybackRouteFailure.MediaLoad)]
    [InlineData("no audio or video data played", PlaybackRouteFailure.MediaLoad)]
    [InlineData("audio output initialization failed", PlaybackRouteFailure.MediaLoad)]
    [InlineData("video output initialization failed", PlaybackRouteFailure.MediaLoad)]
    [InlineData("error running command", PlaybackRouteFailure.MediaLoad)]
    [InlineData("not supported", PlaybackRouteFailure.MediaLoad)]
    [InlineData("something happened", PlaybackRouteFailure.MediaLoad)]
    [InlineData("decoding failed", PlaybackRouteFailure.Decoder)]
    [InlineData("decoder error", PlaybackRouteFailure.Decoder)]
    public void GenericMpvErrorsDoNotClaimDecoderFailure(string error, PlaybackRouteFailure expected)
        => Assert.Equal(expected, PlaybackRouteFailureClassifier.FromMpvError(error));

    [Fact]
    public void BothStartupWatchdogsOfferQualityRecoveryBeforeReportingTheTimeout()
    {
        var services = Path.Combine(TestRepository.Root, "src", "SiloPlayer", "Services");
        var player = File.ReadAllText(Path.Combine(services, "PlayerService.cs"));
        var preferences = File.ReadAllText(Path.Combine(services, "PlayerService.Preferences.cs"));

        var loadWatchdog = player[player.IndexOf("private async Task MonitorFileLoadAsync(", StringComparison.Ordinal)
            ..player.IndexOf("private void CheckPlaybackStall()", StringComparison.Ordinal)];
        Assert.Contains("if (TryHandleStartupTimeout(output)) return;", loadWatchdog);
        Assert.DoesNotContain("PlaybackRouteFailure.StartupTimeout", loadWatchdog);
        var stallWatchdog = player[player.IndexOf("private void CheckPlaybackStall()", StringComparison.Ordinal)
            ..player.IndexOf("private Task RecoverInterruptedStreamAsync(", StringComparison.Ordinal)];
        Assert.Contains("if (output is { FileLoaded: true } && TryHandleStartupTimeout(output)) return;", stallWatchdog);

        var timeout = preferences[preferences.IndexOf("private bool TryHandleStartupTimeout(", StringComparison.Ordinal)
            ..preferences.IndexOf("private void ReportOwnedInputFailure(", StringComparison.Ordinal)];
        var lower = timeout.IndexOf("if (TryBufferingStartupRecovery()) return true;", StringComparison.Ordinal);
        var report = timeout.IndexOf("ReportNativePlanFailure(PlaybackRouteFailure.StartupTimeout, output);", StringComparison.Ordinal);
        Assert.Contains("_transportHasFirstOutput", timeout);
        Assert.True(lower >= 0 && report > lower);
    }
}
