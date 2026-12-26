using System.Text.RegularExpressions;

namespace SiloPlayer.Tests;

/// <summary>
/// PlayerService needs WinUI and libmpv, so its use of a session's media path is guarded here: every place that opens media or
/// subtitles of a plan takes the session's transport, and a lost direct path is an outage, never a slow link.
/// </summary>
public sealed class DirectConnectionPlayerSourceTests
{
    [Fact]
    public void DirectConnectionEveryMediaOpenerOfThePlayerTakesTheSessionsPath()
    {
        var player = PlayerSources();
        // One place prepares a plan's media, for every load: start, seek, recovery, version, audio, subtitle and quality changes,
        // an invalidated plan and the parts of a multi-part item.
        foreach (var opener in new[] { "PrepareHlsStreamForMpv(", "PrepareDirectStreamForMpv(" })
            Assert.Equal(2, Count(player, opener)); // the declaration and the one call
        var prepare = Between(player, "private Task<PreparedPlaybackTransport> PreparePlaybackTransportAsync(", "private static double? GetKnownDuration(");
        Assert.Contains("var directTransport = session.DirectTransport;", prepare);
        Assert.Contains("PrepareHlsStreamForMpv(NormalizePlaybackUrl(remoteStreamUrl), directTransport)", prepare);
        Assert.Contains("DirectTransport = directTransport,", prepare);
        var openers = Between(player, "private string PrepareDirectStreamForMpv(", "HLS stream via local proxy");
        Assert.Equal(Count(player, "new DirectStreamProxy("), Count(openers, "new DirectStreamProxy("));
        Assert.Equal(Count(player, "new HlsProxy("), Count(openers, "new HlsProxy("));
        Assert.Contains("mediaHandler: directTransport?.CreateHandler(CreateRegularMediaHandler())", openers);
        Assert.Contains("directTransport.CreateHandler(CreateRegularMediaHandler())", openers[openers.IndexOf("new HlsProxy(", StringComparison.Ordinal)..]);

        // One place loads it, and it follows the path of what it loads.
        Assert.Equal(1, Count(player, ".LoadFile("));
        Assert.Equal(1, Count(player, ".LoadFileWithMediaHandler("));
        var load = player[..player.IndexOf(".LoadFileWithMediaHandler(", StringComparison.Ordinal)];
        Assert.Contains("WatchDirectTransport(prepared.DirectTransport);", load[^600..]);
        Assert.Contains("() => CreateDirectReaderHandler(directTransport)", player);

        // Sidecars and cue reloads read over the same path; libmpv is only ever given their local files.
        var sidecar = Between(player, "private async Task<SubtitlePrefetchOutcome> PrefetchSubtitleSidecarForOwnerAsync(", "catch (DirectMediaPathUnavailableException ex)");
        Assert.Contains("session?.DirectTransport is { } directTransport", sidecar);
        Assert.Contains("var SubtitleSidecarDownloadClient = directSidecarClient ?? PlayerService.SubtitleSidecarDownloadClient;", sidecar);
        Assert.Equal(1, Count(player, "SubtitleSidecarReader.ReadAsync("));
        Assert.Contains("var downloadClient = directClient ??", player);
        // The shared clients are used nowhere else: their declarations and the fallbacks above.
        Assert.Equal(1, Count(player, "PlayerService.SubtitleSidecarDownloadClient"));
        Assert.Equal(2, Regex.Matches(player, @"(?<!Authenticated)SubtitleSyncDownloadClient\b").Count);
        Assert.Equal(2, Count(player, "AuthenticatedSubtitleSyncDownloadClient"));
    }

    [Fact]
    public void DirectConnectionSubtitleInventoryReloadsWhenThePlansPathChanged()
    {
        var reload = Between(Read("PlayerService.SubtitleReady.cs"), "private static bool SubtitleInventoryRequiresTransportReload(",
            "// The video file is unchanged.");
        // Before either delivery's own comparison, so it holds for the original file and for a produced stream alike.
        var path = reload.IndexOf("!PlaybackTransportPlanner.KeepsMediaPath(previous, next) ||", StringComparison.Ordinal);
        Assert.True(path >= 0 && path < reload.IndexOf("previous.Delivery == \"original_http\"", StringComparison.Ordinal));
    }

    [Fact]
    public void DirectConnectionWaitingOnALostPathIsAnOutageAndNeverALowering()
    {
        var buffering = Read("PlayerService.BufferingQuality.cs");
        var observe = Between(buffering, "private void ObserveBufferingQualityCore(", "public void SetBufferingPillObscured(");
        var read = observe.IndexOf("DirectMedia?.IsPathDown(Volatile.Read(ref _watchedDirectTransport))", StringComparison.Ordinal);
        Assert.True(read >= 0 && read < observe.IndexOf("lock (_bufferingGate)", StringComparison.Ordinal));
        Assert.Contains("IsOutage(wait, sample.TransportFailing || pathDown, silence, segmented)", observe);

        // A lowering decided just before the loss is taken back before it is sent.
        var apply = Between(buffering, "private async Task ApplyBufferingQualityAsync(", "private void PublishBufferingPillCore(");
        var lost = apply.IndexOf("if (replan.LearnedLimit != \"clear\" && IsDirectPathLost(actionOwner.Session))", StringComparison.Ordinal);
        Assert.True(lost >= 0 && apply.IndexOf("ReplanFailed(unsent: true);", lost, StringComparison.Ordinal) <
            apply.IndexOf("manager.KeptBufferingEstimateKbps =", StringComparison.Ordinal));
        Assert.Contains("|| IsDirectPathLost(_bufferingSession)) return false;", buffering);
        // The reading kept on the device is the regular connection's.
        Assert.Contains("if (headroom is int rate && _bufferingSession.DirectTransport == null)", buffering);
    }

    [Fact]
    public void DirectConnectionLossAfterThePlanMovedOpensTheAcceptedPlan()
    {
        var recovery = Between(PlayerSources(), "private async Task RecoverInterruptedStreamCoreAsync(", "private void EnterPlaybackTerminalState(");
        var moved = recovery.IndexOf("if (reason == DirectPathUnavailableRecoveryReason && !directPathLost && manager.CurrentSession != null &&", StringComparison.Ordinal);
        Assert.True(moved >= 0);
        var kept = recovery.IndexOf("replannedSession = session;", moved, StringComparison.Ordinal);
        Assert.True(kept > moved && kept < recovery.IndexOf("ReplanRegularAfterDirectLossAsync(", StringComparison.Ordinal));
        var lost = Between(Read("PlayerService.DirectConnections.cs"), "private void OnDirectTransportUnavailable(", "private static bool IsDirectPathLost(");
        Assert.Contains("!ReferenceEquals(accepted.DirectTransport, transport) &&", lost);
    }

    private static string PlayerSources()
        => string.Join("\n", Directory.GetFiles(Services(), "PlayerService*.cs").OrderBy(path => path, StringComparer.Ordinal).Select(File.ReadAllText));

    private static string Read(string file) => File.ReadAllText(Path.Combine(Services(), file));

    private static string Services()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "SiloPlayer.sln"))) root = root.Parent;
        Assert.NotNull(root);
        return Path.Combine(root!.FullName, "src", "SiloPlayer", "Services");
    }

    private static int Count(string text, string value) => Regex.Matches(text, Regex.Escape(value)).Count;

    private static string Between(string text, string from, string to)
    {
        var start = text.IndexOf(from, StringComparison.Ordinal);
        Assert.True(start >= 0, from);
        var end = text.IndexOf(to, start, StringComparison.Ordinal);
        Assert.True(end > start, to);
        return text[start..end];
    }
}
