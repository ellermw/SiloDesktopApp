namespace SiloPlayer.Core.Models.HistoryImport;

public class HistoryImportRun
{
    public string Id { get; set; } = "";
    public int UserId { get; set; }
    public string ProfileId { get; set; } = "";
    public string SourceType { get; set; } = "";
    public string ConnectionMode { get; set; } = "";
    public string Status { get; set; } = "";
    public bool? Terminal { get; set; }
    public bool? Cancelable { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsTerminal => Terminal ?? (Status is "completed" or "failed" or "cancelled");
    public int? MappingId { get; set; }
    public int Fetched { get; set; }
    public int Matched { get; set; }
    public int Unmatched { get; set; }
    public int ProgressUpdated { get; set; }
    public int HistoryCreated { get; set; }
    public int FavoritesImported { get; set; }
    public int? RatingsImported { get; set; }
    public int WatchlistAdded { get; set; }
    public int Skipped { get; set; }
    // Skipped is a subset of matched, not additional processed input.
    [System.Text.Json.Serialization.JsonIgnore]
    public long Processed => (long)Matched + Unmatched;
    [System.Text.Json.Serialization.JsonIgnore]
    public double ProgressPercent => Fetched > 0 ? Math.Clamp(100.0 * Processed / Fetched, 0, 100) : 0;
    public List<string> Warnings { get; set; } = [];
    public List<HistoryImportUnmatchedSample> UnmatchedSamples { get; set; } = [];
    public string? ErrorMessage { get; set; }
    public string CreatedAt { get; set; } = "";
    public string? StartedAt { get; set; }
    public string? CompletedAt { get; set; }

    /// <summary>Reconciles out-of-order updates to the same run, following WebUI's latestImportRun.</summary>
    public static HistoryImportRun Latest(HistoryImportRun? current, HistoryImportRun incoming, HistoryImportRun? atRequestStart = null)
    {
        if (current is null) return incoming;
        if (current.IsTerminal) return atRequestStart is not null && incoming.IsTerminal ? incoming : current;
        if (incoming.IsTerminal) return incoming;

        // Only an uncontested read can confirm a checkpoint restart without a counter change.
        if (!ReferenceEquals(current, atRequestStart) && current.Status == "queued" && !string.IsNullOrEmpty(current.StartedAt) &&
            incoming.Status == "running" && Counters(incoming) == Counters(current))
            return current;

        if (!ReferenceEquals(current, atRequestStart) &&
            (incoming.Fetched < current.Fetched ||
             (incoming.Fetched == current.Fetched &&
              (incoming.Matched < current.Matched || incoming.Unmatched < current.Unmatched ||
               incoming.HistoryCreated < current.HistoryCreated || incoming.ProgressUpdated < current.ProgressUpdated ||
               incoming.Skipped < current.Skipped || incoming.WatchlistAdded < current.WatchlistAdded ||
               incoming.FavoritesImported < current.FavoritesImported || incoming.RatingsImported < current.RatingsImported)) ||
             (incoming.Status == "queued" && current.Status != "queued")))
            return incoming.Status == "canceling" ? WithCancellation(current, incoming.Cancelable) : current;

        // Socket payloads omit pending cancellation.
        if (current.Status == "canceling" && incoming.Status != "canceling")
            return WithCancellation(incoming, current.Cancelable);

        return incoming;

        static (int, int, int, int, int, int, int, int, int?) Counters(HistoryImportRun run) =>
            (run.Fetched, run.Matched, run.Unmatched, run.HistoryCreated, run.ProgressUpdated,
             run.Skipped, run.WatchlistAdded, run.FavoritesImported, run.RatingsImported);

        static HistoryImportRun WithCancellation(HistoryImportRun run, bool? cancelable)
        {
            var copy = (HistoryImportRun)run.MemberwiseClone();
            copy.Status = "canceling";
            copy.Cancelable = cancelable;
            return copy;
        }
    }
}
