using System.Globalization;
using System.Text;
using System.Text.Json;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Core.Api;

/// <summary>
/// Insights › Live reads (official Silo Server cd3a4e46d, <c>web/src/api/v2/adminTvLive.ts</c>). Both take the window every Insights tab
/// reads (range, time zone, custom dates, account) and nothing else: no library, profile or refresh flag. Every call runs under the
/// caller's captured <see cref="MonitorAuthorityLease"/> with a deadline through the response body.
/// </summary>
public sealed class AdminLiveInsightsApi(SiloApiClient client, TimeSpan? readDeadline = null)
{
    public const string BasePath = "/api/v2/admin/tv/live";
    /// <summary>Sessions per page of the history, as the official tab asks.</summary>
    public const int HistoryPageSize = 25;

    public static string SummaryPath(AdminInsightsWindow window) => BasePath + "/insights" + Query(window);

    public static string HistoryPath(AdminInsightsWindow window, string? cursor = null) =>
        BasePath + "/history" + Query(window) + "&limit=" + HistoryPageSize.ToString(CultureInfo.InvariantCulture) +
        (string.IsNullOrEmpty(cursor) ? "" : "&cursor=" + Uri.EscapeDataString(cursor));

    public async Task<AdminLiveInsights> GetSummaryAsync(MonitorAuthorityLease lease, AdminInsightsWindow window, CancellationToken ct = default)
    {
        var body = await ReadAsync<AdminLiveInsights>(lease, SummaryPath(window), ct).ConfigureAwait(false);
        Require(body.TopChannels);
        Require(body.PlayMethods);
        Require(body.TranscodeReasons);
        Require(body.Failures);
        return body;
    }

    public async Task<AdminLiveHistoryPage> GetHistoryAsync(MonitorAuthorityLease lease, AdminInsightsWindow window, string? cursor = null,
        CancellationToken ct = default)
    {
        var body = await ReadAsync<AdminLiveHistoryPage>(lease, HistoryPath(window, cursor), ct).ConfigureAwait(false);
        Require(body.Items);
        foreach (var item in body.Items)
        {
            Require(item.Programs);
            Require(item.Reasons);
        }
        return body;
    }

    private static string Query(AdminInsightsWindow window)
    {
        ArgumentNullException.ThrowIfNull(window);
        var query = new StringBuilder();
        void Add(string name, string value) =>
            query.Append(query.Length == 0 ? '?' : '&').Append(name).Append('=').Append(Uri.EscapeDataString(value));

        Add("range", window.Range.Wire());
        Add("tz", string.IsNullOrWhiteSpace(window.Tz) ? "UTC" : window.Tz.Trim());
        if (window.Range == AdminInsightsRange.Custom)
        {
            var from = window.FromDate?.Trim();
            var to = window.ToDate?.Trim();
            if (string.IsNullOrEmpty(from) || string.IsNullOrEmpty(to))
                throw new ArgumentException("A custom range needs both dates (YYYY-MM-DD).", nameof(window));
            // Chosen the wrong way round, the days between them are read.
            if (string.CompareOrdinal(from, to) > 0) (from, to) = (to, from);
            Add("from_date", from);
            Add("to_date", to);
        }
        if (!string.IsNullOrWhiteSpace(window.UserId)) Add("user_id", window.UserId.Trim());
        return query.ToString();
    }

    private async Task<T> ReadAsync<T>(MonitorAuthorityLease lease, string path, CancellationToken ct) where T : class
    {
        lease.ThrowIfRetired();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lease.Token, ct);
        linked.CancelAfter(readDeadline ?? AdminInsightsApi.ReadDeadline);
        T? body;
        try
        {
            body = await client.SendRequestAsync<T?>(lease.Context, HttpMethod.Get, path, null, linked.Token).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            lease.ThrowIfRetired();
            throw Unusable();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && lease.IsCurrent && linked.IsCancellationRequested)
        {
            // Our deadline, not the caller and not a retired lease: report it as a transport timeout.
            throw new TaskCanceledException("The Live insights read timed out.", new TimeoutException());
        }
        lease.ThrowIfRetired();
        ct.ThrowIfCancellationRequested();
        return body ?? throw Unusable();
    }

    // JsonRequired checks that a list is present, not that it or its rows are not null.
    private static void Require<T>(List<T>? rows) where T : class
    {
        if (rows == null || rows.Any(row => row == null)) throw Unusable();
    }

    private static InvalidDataException Unusable() => new("The server sent an unusable Live insights response.");
}
