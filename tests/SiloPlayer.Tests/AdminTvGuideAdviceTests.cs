using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

/// <summary>What is said of channels no guide covers (WebUI <c>sourceHealth.ts</c>, <c>liveReview.test.tsx</c> "guide timing").</summary>
public sealed class AdminTvGuideAdviceTests
{
    private static readonly DateTimeOffset Nine = new(2026, 1, 2, 9, 0, 0, TimeSpan.Zero);
    private static AdminTvSourceChannelsGuide Guide(string status = "ok") => new() { Id = "g1", Name = "Guide", Enabled = true, ConfigPresent = true, Status = status };

    [Fact]
    public void AGuideInTroubleComesBeforeAnythingElse()
    {
        var held = Guide("held") with { Id = "g2" };
        Assert.Equal(new(AdminTvGuideAdviceKind.Trouble, held), AdminTvGuideAdvice.For([Guide(), held], due: true));
        Assert.True((Guide("failed") with { ConsecutiveFailures = 2, NextRetryAt = Nine }).NeedsAttention);
        Assert.True((Guide("failed") with { ConsecutiveFailures = 1 }).NeedsAttention);
        // One failure does not count while the server tries again by itself, and a guide that is off is not read.
        Assert.False((Guide("failed") with { ConsecutiveFailures = 1, NextRetryAt = Nine }).NeedsAttention);
        Assert.False((held with { Enabled = false }).NeedsAttention);
    }

    [Fact]
    public void ARefreshIsWorthItWhileChannelsWaitOrAGuideWasNeverRead()
    {
        Assert.Equal(AdminTvGuideAdviceKind.Read, AdminTvGuideAdvice.For([Guide()], due: false).Kind);
        Assert.Equal(AdminTvGuideAdviceKind.Behind, AdminTvGuideAdvice.For([Guide()], due: true).Kind);
        Assert.Equal(AdminTvGuideAdviceKind.Behind, AdminTvGuideAdvice.For([Guide(), Guide("never_refreshed")], due: false).Kind);
        // A try that failed is not a read, unless one before it worked.
        var failed = Guide("failed") with { ConsecutiveFailures = 1, NextRetryAt = Nine };
        Assert.Equal(AdminTvGuideAdviceKind.Behind, AdminTvGuideAdvice.For([failed], due: false).Kind);
        Assert.Equal(AdminTvGuideAdviceKind.Read, AdminTvGuideAdvice.For([failed with { LastSuccessAt = Nine }], due: false).Kind);
    }

    [Theory]
    [InlineData(false, 8, true)]
    [InlineData(false, 10, false)]
    // The server itself asks for a guide read when a source that is on brings new channels.
    [InlineData(true, 8, false)]
    public void ASourceThatIsOffCanHaveListedChannelsAfterTheGuideWasRead(bool enabled, int guideReadAt, bool unseen)
    {
        var source = new AdminTvSourceChannelsSource { Enabled = enabled, LastSuccessAt = Nine };
        Assert.Equal(unseen, AdminTvGuideAdvice.IsUnseen(source, [Guide() with { LastSuccessAt = new DateTimeOffset(2026, 1, 2, guideReadAt, 0, 0, TimeSpan.Zero) }]));
    }
}
