using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

/// <summary>The posters that the missing and upcoming episode cards of one series share.</summary>
public sealed class SharedArtworkReadsTests
{
    private static readonly Uri Poster = new("https://art.invalid/season.jpg?sig=1");

    [Fact]
    public async Task CardsShareOneReadWhileItRunsAndAfterItSucceeds()
    {
        var reads = new SharedArtworkReads<int>();
        var gate = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        Task<int?> Read() { started++; return gate.Task; }
        var first = reads.Get("season", Poster, Read);
        Assert.Same(first, reads.Get("season", Poster, Read));
        gate.SetResult(7);
        Assert.Equal(7, await first);
        Assert.Same(first, reads.Get("season", Poster, Read));
        Assert.Equal(1, started);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARefusedPosterIsNotAskedForAgainUntilTheRetryTimePasses(bool throws)
    {
        var clock = new Clock();
        var reads = new SharedArtworkReads<int>(clock);
        var started = 0;
        Task<int?> Refused()
        {
            started++;
            return throws ? Task.FromException<int?>(new HttpRequestException("500")) : Task.FromResult<int?>(null);
        }
        async Task Ask()
        {
            var read = reads.Get("season", Poster, Refused);
            if (throws) await Assert.ThrowsAsync<HttpRequestException>(() => read);
            else Assert.Null(await read);
        }

        for (var card = 0; card < 50; card++) await Ask();
        Assert.Equal(1, started);
        clock.Advance(SharedArtworkReads<int>.RetryAfter - TimeSpan.FromMilliseconds(1));
        await Ask();
        Assert.Equal(1, started);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await Ask();
        await Ask();
        Assert.Equal(2, started);
        clock.Advance(SharedArtworkReads<int>.RetryAfter);
        Assert.Equal(9, await reads.Get("season", Poster, () => Task.FromResult<int?>(9)));
    }

    [Fact]
    public async Task TheRetryTimeStartsWhenTheReadFailsNotWhenItBegins()
    {
        var clock = new Clock();
        var reads = new SharedArtworkReads<int>(clock);
        var gate = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        Task<int?> Slow() { started++; return gate.Task; }
        var read = reads.Get("season", Poster, Slow);
        clock.Advance(TimeSpan.FromMinutes(5));
        gate.SetResult(null);
        await read;
        Assert.Same(read, reads.Get("season", Poster, Slow));
        Assert.Equal(1, started);
    }

    [Fact]
    public async Task ANewAddressAnotherPictureOrACancelledPageIsReadAtOnce()
    {
        var reads = new SharedArtworkReads<int>(new Clock());
        Task<int?> Missing() => Task.FromResult<int?>(null);
        Assert.Null(await reads.Get("season", Poster, Missing));
        Assert.Equal(1, await reads.Get("series", Poster, () => Task.FromResult<int?>(1)));
        Assert.Equal(2, await reads.Get("season", new Uri("https://art.invalid/season.jpg?sig=2"), () => Task.FromResult<int?>(2)));

        using var page = new CancellationTokenSource();
        var left = reads.Get("left", Poster, () => Task.Delay(Timeout.Infinite, page.Token).ContinueWith<int?>(_ => null, page.Token));
        page.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => left);
        Assert.Equal(3, await reads.Get("left", Poster, () => Task.FromResult<int?>(3)));

        reads.Clear();
        Assert.Equal(4, await reads.Get("season", Poster, () => Task.FromResult<int?>(4)));
    }

    private sealed class Clock : TimeProvider
    {
        private long _ticks = 1;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }
}
