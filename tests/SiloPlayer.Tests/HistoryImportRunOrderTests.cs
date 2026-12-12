using System.Text.Json;
using SiloPlayer.Core.Models.HistoryImport;

namespace SiloPlayer.Tests;

public sealed class HistoryImportRunOrderTests
{
    [Fact]
    public void FirstUpdateEstablishesTheRun()
    {
        var incoming = new HistoryImportRun { Status = "running", Fetched = 25 };
        Assert.Same(incoming, HistoryImportRun.Latest(null, incoming));
    }

    [Fact]
    public void KeepsProgressCancellationAndCompletionAcrossLateEvents()
    {
        var initial = new HistoryImportRun { Status = "running", Fetched = 25, Terminal = false, Cancelable = false };
        var advanced = new HistoryImportRun { Status = "running", Fetched = 50, Terminal = false, Cancelable = false };
        Assert.Same(advanced, HistoryImportRun.Latest(initial, advanced));
        Assert.Same(advanced, HistoryImportRun.Latest(advanced, initial));

        var canceling = new HistoryImportRun { Status = "canceling", Fetched = 25, Terminal = false, Cancelable = false };
        var latest = HistoryImportRun.Latest(canceling, advanced);
        Assert.Equal("canceling", latest.Status);
        Assert.Equal(50, latest.Fetched);
        Assert.Equal(false, latest.Cancelable);
        Assert.Equal("running", advanced.Status);

        var completed = new HistoryImportRun { Status = "completed", Fetched = 75, Terminal = true };
        Assert.Same(completed, HistoryImportRun.Latest(latest, completed));
        var late = new HistoryImportRun { Status = "running", Fetched = 75, Terminal = false };
        Assert.Same(completed, HistoryImportRun.Latest(completed, late));
    }

    [Theory]
    [InlineData("queued")]
    [InlineData("canceling")]
    public void LateRunningEventPreservesRequeueOrCancellation(string status)
    {
        const string startedAt = "2026-01-01T00:00:00Z";
        var current = new HistoryImportRun { Status = status, StartedAt = startedAt, Fetched = 25, Terminal = false, Cancelable = true };
        var incoming = new HistoryImportRun { Status = "running", StartedAt = startedAt, Fetched = 25, Terminal = false, Cancelable = true };
        var latest = HistoryImportRun.Latest(current, incoming);
        Assert.Equal(status, latest.Status);
        Assert.Equal(true, latest.Cancelable);
    }

    [Fact]
    public void RequeuedRunCanResumeWithAChangedCounterOrAnHttpRead()
    {
        var queued = new HistoryImportRun { Status = "queued", StartedAt = "2026-01-01T00:00:00Z", Fetched = 25 };
        var running = new HistoryImportRun { Status = "running", Fetched = 25 };
        Assert.Same(running, HistoryImportRun.Latest(queued, running, queued));
        var earlierQueue = new HistoryImportRun { Status = "queued", StartedAt = queued.StartedAt, Fetched = 25 };
        Assert.Same(queued, HistoryImportRun.Latest(queued, running, earlierQueue));

        running.Matched = 1;
        Assert.Same(running, HistoryImportRun.Latest(queued, running));
        Assert.Same(running, HistoryImportRun.Latest(queued, running, earlierQueue));
        running.Matched = 0;
        queued.StartedAt = null;
        Assert.Same(running, HistoryImportRun.Latest(queued, running));
    }

    [Fact]
    public void UncontestedReadCanRequeueTheRun()
    {
        var current = new HistoryImportRun { Status = "running", Fetched = 25 };
        var queued = new HistoryImportRun { Status = "queued", Fetched = 25 };
        Assert.Same(queued, HistoryImportRun.Latest(current, queued, current));
        Assert.Same(current, HistoryImportRun.Latest(current, queued));
    }

    [Theory]
    [InlineData(25, "history_created")]
    [InlineData(50, "history_created")]
    [InlineData(50, "favorites_imported")]
    [InlineData(50, "ratings_imported")]
    [InlineData(50, "matched")]
    [InlineData(50, "unmatched")]
    [InlineData(50, "progress_updated")]
    [InlineData(50, "skipped")]
    [InlineData(50, "watchlist_added")]
    public void LateListReadKeepsNewerCounters(int fetched, string counter)
    {
        var current = JsonSerializer.Deserialize<HistoryImportRun>($$"""{"status":"running","fetched":50,"{{counter}}":60}""", JsonOptions)!;
        var incoming = JsonSerializer.Deserialize<HistoryImportRun>($$"""{"status":"running","fetched":{{fetched}},"{{counter}}":40}""", JsonOptions)!;
        Assert.Same(current, HistoryImportRun.Latest(current, incoming));
        Assert.Same(current, HistoryImportRun.Latest(current, incoming, new HistoryImportRun()));
        Assert.Same(incoming, HistoryImportRun.Latest(current, incoming, current));
    }

    [Fact]
    public void MissingRatingsCounterDoesNotCompareAsZero()
    {
        var current = new HistoryImportRun { Status = "running", Fetched = 50, RatingsImported = 60 };
        var withoutRatings = new HistoryImportRun { Status = "running", Fetched = 50 };
        Assert.Same(withoutRatings, HistoryImportRun.Latest(current, withoutRatings));
    }

    [Fact]
    public void BehindCancellationUpdateKeepsProgressAndAppliesIncomingCancelable()
    {
        var current = new HistoryImportRun { Status = "running", Fetched = 50, Matched = 40, Cancelable = true };
        var incoming = new HistoryImportRun { Status = "canceling", Fetched = 25, Matched = 20, Cancelable = false };
        var latest = HistoryImportRun.Latest(current, incoming, new HistoryImportRun());
        Assert.Equal("canceling", latest.Status);
        Assert.Equal(50, latest.Fetched);
        Assert.Equal(40, latest.Matched);
        Assert.Equal(false, latest.Cancelable);
        Assert.Equal("running", current.Status);
        Assert.Equal(true, current.Cancelable);
    }

    [Fact]
    public void AdvancingEventWhileCancelingRetainsCurrentCancelable()
    {
        var current = new HistoryImportRun { Status = "canceling", Fetched = 25, Cancelable = true };
        var incoming = new HistoryImportRun { Status = "running", Fetched = 50, Cancelable = false };
        var latest = HistoryImportRun.Latest(current, incoming);
        Assert.Equal("canceling", latest.Status);
        Assert.Equal(50, latest.Fetched);
        Assert.Equal(true, latest.Cancelable);
        Assert.Equal(false, incoming.Cancelable);
    }

    [Fact]
    public void RealtimeCompletionSurvivesLateRunningReadAndQueuedStartResponse()
    {
        var completed = new HistoryImportRun { Status = "completed", Terminal = true, Fetched = 50 };
        var running = new HistoryImportRun { Status = "running", Terminal = false };
        var queued = new HistoryImportRun { Status = "queued", Terminal = false, Fetched = 0 };
        Assert.Same(completed, HistoryImportRun.Latest(completed, running));
        Assert.Same(completed, HistoryImportRun.Latest(completed, running, running));
        Assert.Same(completed, HistoryImportRun.Latest(completed, queued));
    }

    [Fact]
    public void TerminalReadCanReconcileATerminalResult()
    {
        var completed = new HistoryImportRun { Status = "completed", Terminal = true };
        var cancelled = new HistoryImportRun { Status = "cancelled", Terminal = true };
        Assert.Same(completed, HistoryImportRun.Latest(completed, cancelled));
        Assert.Same(cancelled, HistoryImportRun.Latest(completed, cancelled, completed));
    }

    [Theory]
    [InlineData("completed", true)]
    [InlineData("failed", true)]
    [InlineData("cancelled", true)]
    [InlineData("running", false)]
    [InlineData("queued", false)]
    [InlineData("canceling", false)]
    public void MissingFlagsUseTheLegacyStatus(string status, bool isTerminal)
    {
        var run = JsonSerializer.Deserialize<HistoryImportRun>($$"""{"status":"{{status}}"}""", JsonOptions)!;
        Assert.Null(run.Terminal);
        Assert.Null(run.Cancelable);
        Assert.Equal(isTerminal, run.IsTerminal);
    }

    [Fact]
    public void ExplicitFlagsAreReadFromTheWire()
    {
        var run = JsonSerializer.Deserialize<HistoryImportRun>("""{"status":"completed","terminal":false,"cancelable":true}""", JsonOptions)!;
        Assert.Equal(false, run.Terminal);
        Assert.Equal(true, run.Cancelable);
        Assert.False(run.IsTerminal);
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
}
