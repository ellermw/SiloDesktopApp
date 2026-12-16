using System.Text.Json.Serialization;

namespace SiloPlayer.Core.Models.Admin;

public sealed class AdminSubtitleJobCapability
{
    public string State { get; init; } = "";
    public bool Available { get; init; }
    public bool Allowed { get; init; }

    public bool CanMonitor => State == "available" && Available && Allowed;
}

public sealed record AdminSubtitleJob
{
    public string Id { get; init; } = "";
    public string MediaFileId { get; init; } = "";
    public string Title { get; init; } = "";
    public int? Season { get; init; }
    public int? Episode { get; init; }
    public string Requester { get; init; } = "";
    public string Kind { get; init; } = "";
    public string Status { get; init; } = "";
    public string Language { get; init; } = "";
    public double Progress { get; init; }
    public string UpdatedAt { get; init; } = "";

    public bool IsActive => Status is "pending" or "running";
}

public sealed class AdminSubtitleJobPage
{
    [JsonRequired] public IReadOnlyList<AdminSubtitleJob> Items { get; init; } = [];
    [JsonRequired] public AdminProviderPageInfo Page { get; init; } = new();
    public int? Total { get; init; }
}

public enum AdminSubtitleJobPeriod { Day, Week, Month }

public sealed class AdminSubtitleJobHistory
{
    [JsonRequired] public IReadOnlyList<AdminSubtitleJob> Recent { get; init; } = [];
    public int Completed { get; init; }
    public int Failed { get; init; }
    [JsonRequired] public IReadOnlyList<AdminSubtitleJobLanguageCount> Languages { get; init; } = [];
}

public sealed class AdminSubtitleJobLanguageCount
{
    public string Language { get; init; } = "";
    public int Completed { get; init; }
}
