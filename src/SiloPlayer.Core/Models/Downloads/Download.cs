namespace SiloPlayer.Core.Models.Downloads;

public class Download
{
    public string Id { get; set; } = "";
    public string ContentId { get; set; } = "";
    public string? EpisodeId { get; set; }
    public string? BatchId { get; set; }
    public string? DeviceId { get; set; }
    public int MediaFileId { get; set; }
    public long FileSize { get; set; }
    public long BytesSent { get; set; }
    public string Kind { get; set; } = "";
    public string Status { get; set; } = "";
    public string Quality { get; set; } = "original";
    public string EffectiveQuality { get; set; } = "original";
    public string DeliveryFormat { get; set; } = "original";
    public int TargetBitrateKbps { get; set; }
    public int Revision { get; set; }
    public string CreatedAt { get; set; } = "";
    public string? CompletedAt { get; set; }
    /// <summary>Listed preparing entries only, when the capability reports preparation_progress.</summary>
    public DownloadPreparation? Preparation { get; set; }

    /// <summary>Takes a newer read of the same entry in place; true when anything changed.</summary>
    public bool UpdateFrom(Download other)
    {
        var changed = ContentId != other.ContentId || EpisodeId != other.EpisodeId || MediaFileId != other.MediaFileId
            || FileSize != other.FileSize || BytesSent != other.BytesSent || Status != other.Status || EffectiveQuality != other.EffectiveQuality
            || DeliveryFormat != other.DeliveryFormat || Revision != other.Revision || CreatedAt != other.CreatedAt
            || DeviceId != other.DeviceId || Preparation != other.Preparation;
        ContentId = other.ContentId; EpisodeId = other.EpisodeId; BatchId = other.BatchId; DeviceId = other.DeviceId;
        MediaFileId = other.MediaFileId; FileSize = other.FileSize; BytesSent = other.BytesSent; Kind = other.Kind;
        Status = other.Status; Quality = other.Quality; EffectiveQuality = other.EffectiveQuality;
        DeliveryFormat = other.DeliveryFormat; TargetBitrateKbps = other.TargetBitrateKbps; Revision = other.Revision;
        CreatedAt = other.CreatedAt; CompletedAt = other.CompletedAt; Preparation = other.Preparation;
        return changed;
    }
}

/// <summary>Where a preparing entry's file is in the server's preparation queue (docs/downloads-api.md section 5).</summary>
public sealed record DownloadPreparation
{
    public string State { get; set; } = "";
    public int? QueuePosition { get; set; }
    public double? Progress { get; set; }
    public int? RemainingSeconds { get; set; }
}

/// <summary>The catalog card members a download row shows. Item detail is a superset, so both reads fill it.</summary>
public sealed class DownloadCard
{
    public string ContentId { get; set; } = "";
    public string Title { get; set; } = "";
    public int Year { get; set; }
    public string? SeriesTitle { get; set; }
    public int? SeasonNumber { get; set; }
    public int? EpisodeNumber { get; set; }
    public string? EpisodeLabels { get; set; }
    public string? AirDate { get; set; }
    public string? PosterUrl { get; set; }
    public string? PosterThumbhash { get; set; }
    public string? SeriesPosterUrl { get; set; }
    public string? SeriesPosterThumbhash { get; set; }
    public string? SeasonPosterUrl { get; set; }
    public string? SeasonPosterThumbhash { get; set; }
}

public sealed class DownloadCards
{
    public List<DownloadCard> Items { get; set; } = [];
    public List<string> MissingIds { get; set; } = [];
}

public class DownloadsResponse
{
    public List<Download> Downloads { get; set; } = [];
    public List<SkippedDownload> Skipped { get; set; } = [];
}

public class SkippedDownload
{
    public string? ContentId { get; set; }
    public string? EpisodeId { get; set; }
    public string? Reason { get; set; }
}

public class DownloadRequest
{
    public string ContentId { get; set; } = "";
    public string? EpisodeId { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("media_file_id")]
    public int? FileId { get; set; }
    public int? ExpectedRevision { get; set; }
    public string? ExpectedDownloadId { get; set; }
    public string? BatchId { get; set; }
    public string Quality { get; set; } = "original";
    public bool Series { get; set; }
    public int? SeasonNumber { get; set; }
    public Dictionary<string, DownloadEntryExpectation>? ExpectedEntries { get; set; }
}

public class DownloadEntryExpectation
{
    public string? Id { get; set; }
    public int Revision { get; set; }
}

public class DownloadCapability
{
    public bool Enabled { get; set; }
    public bool? Allowed { get; set; }
    public bool? BoundedCreation { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool CanCreateBatch => Enabled && DownloadAllowed && SeasonDownload && Allowed != false && BoundedCreation != false;
    public bool DownloadAllowed { get; set; }
    public List<string> QualityPresets { get; set; } = [];
    public bool TranscodeEnabled { get; set; }
    public bool TranscodeUserAllowed { get; set; }
    public bool SeasonDownload { get; set; }
    public bool SeriesMonitoring { get; set; }
    public List<string> MonitoringModes { get; set; } = [];
    public bool BulkQuality { get; set; }
    public bool BatchVersion { get; set; }
    public bool OrderedStatus { get; set; }
    public bool PreparationProgress { get; set; }
    public bool PrepareAgain { get; set; }
}
