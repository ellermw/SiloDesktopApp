namespace SiloPlayer.Core.Services.Wrapped;

/// <summary>Whether this profile can open Silo Wrapped (<c>GET /api/v2/history/wrapped/capabilities</c>).</summary>
public sealed class WrappedCapabilities
{
    public string? State { get; set; }
    public bool Allowed { get; set; }
    /// <summary>Absent on servers that have no seasonal invitation.</summary>
    public bool Invitations { get; set; }

    public bool CanOpen => State == "available" && Allowed;
    public bool CanInvite => CanOpen && Invitations;
}

public sealed class WrappedImport
{
    public string Source { get; set; } = "";
    public string CompletedAt { get; set; } = "";
}

/// <summary>A movie or series in the recap. A field the server left out is null.</summary>
public sealed class WrappedTitle
{
    public string Title { get; set; } = "";
    /// <summary><c>movie</c> or <c>series</c>.</summary>
    public string Kind { get; set; } = "";
    public int? Year { get; set; }
    public string? PosterUrl { get; set; }
    public string? BackdropUrl { get; set; }
    public double? WatchSeconds { get; set; }
    public int? Episodes { get; set; }
    /// <summary>A local calendar day, <c>YYYY-MM-DD</c>.</summary>
    public string? Day { get; set; }
    /// <summary>1 to 12.</summary>
    public int? Month { get; set; }
    public int? Watches { get; set; }
}

/// <summary>One profile's year (<c>GET /api/v2/history/wrapped</c>). A highlight without qualifying viewing is absent, and so is its scene.</summary>
public sealed class WrappedReport
{
    public int Year { get; set; }
    public string? Tz { get; set; }
    public double WatchSeconds { get; set; }
    public bool Estimated { get; set; }
    public int ActiveDays { get; set; }
    public string? BusiestDay { get; set; }
    public double BusiestDaySeconds { get; set; }
    /// <summary>January to December, zeroes included.</summary>
    public List<double>? Months { get; set; }
    public int Movies { get; set; }
    public int Episodes { get; set; }
    public string? FirstWatchedAt { get; set; }
    public List<WrappedImport>? Imports { get; set; }
    public WrappedTitle? FirstTitle { get; set; }
    public WrappedTitle? LatestTitle { get; set; }
    public WrappedTitle? EpisodeRun { get; set; }
    public WrappedTitle? Rewatch { get; set; }
    public List<WrappedTitle>? TopMovies { get; set; }
    public List<WrappedTitle>? TopSeries { get; set; }
    public List<WrappedTitle>? MonthlyWinners { get; set; }
    public WrappedTitle? OriginTitle { get; set; }
    public string? Actor { get; set; }
    public int? ActorTitles { get; set; }
    public string? ActorPhotoUrl { get; set; }
    public List<WrappedTitle>? ActorWorks { get; set; }
    public string? Genre { get; set; }
    public WrappedTitle? GenreTitle { get; set; }
    public int? Decade { get; set; }
    public WrappedTitle? DecadeTitle { get; set; }
    public int? LongestStreak { get; set; }
    public string? StreakStart { get; set; }
    public WrappedTitle? StreakTitle { get; set; }
    public WrappedTitle? PremiereTitle { get; set; }
    public int? PremiereEpisodes { get; set; }
    public WrappedTitle? SeasonTitle { get; set; }
    public int? SeasonNumber { get; set; }
    public int? SeasonDays { get; set; }
    public int? Series { get; set; }
    public int? SeriesSampled { get; set; }
    /// <summary>1 for Monday to 7 for Sunday.</summary>
    public int? Weekday { get; set; }
    public double? WeekdaySeconds { get; set; }
    /// <summary>0 to 23; 0 is midnight, not "unknown".</summary>
    public int? UsualHour { get; set; }
}
