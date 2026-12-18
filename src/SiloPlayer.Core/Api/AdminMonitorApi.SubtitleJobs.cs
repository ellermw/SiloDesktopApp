using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Core.Api;

public sealed partial class AdminMonitorApi
{
    private const string SubtitleJobsPath = "/api/v2/admin/subtitle-jobs";
    private static readonly TimeSpan SubtitleJobDeadline = TimeSpan.FromSeconds(30);

    public Task<AdminSubtitleJobCapability> GetSubtitleJobCapabilityAsync(MonitorAuthorityLease owner, CancellationToken ct = default) =>
        ReadSubtitleJobsAsync<AdminSubtitleJobCapability>(owner, SubtitleJobsPath + "/capabilities", ct);

    public Task<AdminSubtitleJobPage> ListSubtitleJobsAsync(MonitorAuthorityLease owner, string? cursor = null, CancellationToken ct = default) =>
        ReadSubtitleJobsAsync<AdminSubtitleJobPage>(owner, SubtitleJobsPath + "?limit=10" +
            (string.IsNullOrEmpty(cursor) ? "" : "&cursor=" + Uri.EscapeDataString(cursor)), ct);

    public Task<AdminSubtitleJobHistory> GetSubtitleJobHistoryAsync(MonitorAuthorityLease owner, AdminSubtitleJobPeriod period, CancellationToken ct = default) =>
        ReadSubtitleJobsAsync<AdminSubtitleJobHistory>(owner, SubtitleJobsPath + "/history?period=" + period.ToString().ToLowerInvariant(), ct);

    private async Task<T> ReadSubtitleJobsAsync<T>(MonitorAuthorityLease owner, string path, CancellationToken ct) where T : class
    {
        owner.ThrowIfRetired();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(owner.Token, ct);
        linked.CancelAfter(SubtitleJobDeadline);
        T response;
        try
        {
            response = await client.SendRequestAsync<T>(owner.Context, HttpMethod.Get, path, null, linked.Token).ConfigureAwait(false);
        }
        catch (System.Text.Json.JsonException error)
        {
            throw new InvalidDataException("Invalid subtitle jobs response.", error);
        }
        owner.ThrowIfRetired();
        ct.ThrowIfCancellationRequested();
        if (response is AdminSubtitleJobPage page &&
            (page.Page == null || page.Items == null || page.Items.Any(job => job == null)))
            throw new InvalidDataException("Invalid subtitle jobs page.");
        if (response is AdminSubtitleJobHistory history &&
            (history.Recent == null || history.Recent.Any(job => job == null) ||
             history.Languages == null || history.Languages.Any(entry => entry == null)))
            throw new InvalidDataException("Invalid subtitle jobs history.");
        return response ?? throw new InvalidDataException("Empty subtitle jobs response.");
    }

    public async Task CancelSubtitleJobAsync(MonitorAuthorityLease owner, string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        owner.ThrowIfRetired();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(owner.Token);
        linked.CancelAfter(SubtitleJobDeadline);
        await client.SendNoContentRequestWithoutRefreshAsync(owner.Context, HttpMethod.Post,
            SubtitleJobsPath + "/" + Uri.EscapeDataString(id) + "/cancel", null, linked.Token).ConfigureAwait(false);
        owner.ThrowIfRetired();
    }
}
