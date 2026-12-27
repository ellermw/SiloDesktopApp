using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

public enum AdminTvGuideAdviceKind
{
    /// <summary>A guide was never read, or channels changed since: a refresh can help.</summary>
    Behind,
    /// <summary>The guide was read and does not have the channels.</summary>
    Read,
    /// <summary>A guide source keeps failing or holds a refresh: the listings may be in what it cannot bring.</summary>
    Trouble,
}

/// <summary>What to say of channels no guide covers (WebUI <c>guideAdvice</c>). The guide in trouble comes first.</summary>
public sealed record AdminTvGuideAdvice(AdminTvGuideAdviceKind Kind, AdminTvSourceChannelsGuide? Trouble = null)
{
    /// <param name="guides">The guide sources that are on and have an address.</param>
    /// <param name="due">Channels were turned on, matched or added since the guides were read.</param>
    public static AdminTvGuideAdvice For(IReadOnlyList<AdminTvSourceChannelsGuide> guides, bool due) =>
        guides.FirstOrDefault(guide => guide.NeedsAttention) is { } trouble ? new(AdminTvGuideAdviceKind.Trouble, trouble)
        : new(due || !guides.All(guide => guide.WasRead) ? AdminTvGuideAdviceKind.Behind : AdminTvGuideAdviceKind.Read);

    /// <summary>
    /// Whether a source that is off listed its channels after a guide was last read. The server asks for a guide read when a source that is on
    /// brings new channels, and not for one that is off; the guide does match them when it is read. Both times are the server's.
    /// </summary>
    public static bool IsUnseen(AdminTvSourceChannelsSource source, IReadOnlyList<AdminTvSourceChannelsGuide> guides) => !source.Enabled &&
        guides.Any(guide => (source.LastSuccessAt ?? DateTimeOffset.MinValue) > (guide.LastSuccessAt ?? DateTimeOffset.MinValue));
}

/// <summary>Follows a guide refresh until it ends (WebUI <c>followJob</c>).</summary>
internal static class AdminTvGuideRefresh
{
    /// <summary>How long between two reads of a running job.</summary>
    internal static readonly TimeSpan Every = TimeSpan.FromMilliseconds(1500);
    /// <summary>How long a job is followed before the section stops asking.</summary>
    internal static readonly TimeSpan GiveUpAfter = TimeSpan.FromMinutes(10);
    private const int ReadsLost = 4;

    /// <summary>
    /// Starts a refresh and answers its finished job; null when it is not known how it ended: the server no longer knows the job, its state could
    /// not be read several times in a row, it could not be started, or it runs too long.
    /// </summary>
    public static async Task<AdminTvGuideRefreshJob?> RunAsync(AdminTvSourceChannelsApi api, MonitorAuthorityLease owner, string guideSourceId, TimeProvider time,
        CancellationToken ct)
    {
        try
        {
            var began = time.GetUtcNow();
            var failures = 0;
            var job = await api.RefreshGuideAsync(owner, guideSourceId, ct);
            while (job is { IsRunning: true })
            {
                if (time.GetUtcNow() - began >= GiveUpAfter) return null;
                await Task.Delay(Every, time, ct);
                try
                {
                    job = await api.JobAsync(owner, job.Id, ct);
                    failures = 0;
                }
                catch (Exception) when (!ct.IsCancellationRequested && ++failures < ReadsLost) { }
            }
            return job;
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return null; }
    }
}
