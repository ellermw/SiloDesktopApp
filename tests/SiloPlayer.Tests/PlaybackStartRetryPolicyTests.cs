using System.Text.Json;
using SiloPlayer.Core.Api;

namespace SiloPlayer.Tests;

public sealed class PlaybackStartRetryPolicyTests
{
    private static ApiException Answer(int status, double? retryAfter = null) => new("fixture", "Fixture", status, retryAfterSeconds: retryAfter);

    [Fact]
    public void TheWaitDoublesFromHalfASecondToFive()
    {
        var policy = new PlaybackStartRetryPolicy();
        var waits = Enumerable.Range(0, 7).Select(_ => policy.Next(Answer(502), timedOut: false, TimeSpan.Zero)!.Value.TotalSeconds);
        Assert.Equal(new double[] { 0.5, 1, 2, 4, 5, 5, 5 }, waits);
    }

    [Fact]
    public void TheSixth500EndsTheStartTwelveAndAHalfSecondsAfterTheFirst()
    {
        var policy = new PlaybackStartRetryPolicy();
        var elapsed = TimeSpan.Zero;
        for (var answer = 1; answer < 6; answer++)
            elapsed += policy.Next(Answer(500), timedOut: false, elapsed)!.Value;
        Assert.Equal(TimeSpan.FromSeconds(12.5), elapsed);
        Assert.Null(policy.Next(Answer(500), timedOut: false, elapsed));
    }

    [Fact]
    public void Other5xxAnswersDoNotCountTowardTheSixth500()
    {
        var policy = new PlaybackStartRetryPolicy();
        for (var i = 0; i < 6; i++) Assert.NotNull(policy.Next(Answer(503), timedOut: false, TimeSpan.Zero));
        for (var i = 0; i < 5; i++) Assert.NotNull(policy.Next(Answer(500), timedOut: false, TimeSpan.Zero));
        Assert.Null(policy.Next(Answer(500), timedOut: false, TimeSpan.Zero));
    }

    [Theory]
    [InlineData(8.0, 0, 8.0)]
    [InlineData(0.0, 0, 0.5)]
    [InlineData(59.0, 0, 59.0)]
    [InlineData(60.0, 0, null)]
    [InlineData(20.0, 45, null)]
    [InlineData(null, 59.75, null)]
    [InlineData(double.MaxValue, 0, null)]
    public void RetryAfterRaisesTheWaitAndEndsTheStartPastTheBudget(double? retryAfter, double elapsed, double? expected)
        => Assert.Equal(expected, PlaybackStartRetryPolicy.Wait(0, 0, retryAfter, TimeSpan.FromSeconds(elapsed))?.TotalSeconds);

    [Theory]
    [InlineData(400)]
    [InlineData(404)]
    [InlineData(409)]
    [InlineData(422)]
    [InlineData(429)]
    public void AClientErrorIsFinal(int status)
        => Assert.Null(new PlaybackStartRetryPolicy().Next(Answer(status, retryAfter: 1), timedOut: false, TimeSpan.Zero));

    [Fact]
    public void LostAnswersAreAskedForAgainButACancellationIsNot()
    {
        foreach (var lost in new Exception[]
        {
            new HttpRequestException(), new IOException(), new TimeoutException(), new JsonException(),
            new TaskCanceledException("Timed out.", new TimeoutException()),
        })
        {
            var policy = new PlaybackStartRetryPolicy();
            Assert.NotNull(policy.Next(lost, timedOut: false, TimeSpan.Zero));
            Assert.True(policy.AnswerLost);
        }
        Assert.NotNull(new PlaybackStartRetryPolicy().Next(new OperationCanceledException(), timedOut: true, TimeSpan.Zero));
        Assert.Null(new PlaybackStartRetryPolicy().Next(new OperationCanceledException(), timedOut: false, TimeSpan.Zero));
        Assert.Null(new PlaybackStartRetryPolicy().Next(new InvalidOperationException(), timedOut: false, TimeSpan.Zero));
    }

    [Theory]
    [InlineData(0, 45)]
    [InlineData(15, 45)]
    [InlineData(50, 10)]
    public void ARequestGetsAtMost45SecondsAndWhatIsLeftOfTheBudget(double elapsed, double expected)
        => Assert.Equal(TimeSpan.FromSeconds(expected), PlaybackStartRetryPolicy.RequestTime(TimeSpan.FromSeconds(elapsed)));

    [Fact]
    public void AResetPolicyBeginsAgain()
    {
        var policy = new PlaybackStartRetryPolicy { Spent = TimeSpan.FromSeconds(50) };
        for (var i = 0; i < 6; i++) policy.Next(Answer(500), timedOut: false, TimeSpan.Zero);
        policy.Reset();
        Assert.Equal(TimeSpan.Zero, policy.Spent);
        Assert.Equal(TimeSpan.FromSeconds(0.5), policy.Next(Answer(500), timedOut: false, policy.Spent));
    }
}
