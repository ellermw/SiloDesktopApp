using System.Globalization;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

// Official #5910 (web/src/pages/admin-issues/issueSummary.test.ts): the copy-summary text and the sheet's links.
public sealed class AdminIssueSummaryTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 30, 22, 15, 0, TimeSpan.Zero);

    private static string Date(DateTimeOffset value) => value.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    private static AdminIssueDetail Movie(Func<AdminIssueDetail, AdminIssueDetail>? change = null)
    {
        var issue = new AdminIssueDetail
        {
            Id = "iss-1",
            Status = "open",
            Category = "version",
            Target = new() { Kind = "movie", ContentId = "mov-1", Title = "In Your Dreams", Year = 2025 },
            ReportCount = 1,
            Tracker = new() { State = "none" },
            CreatedAt = At,
            UpdatedAt = At,
            Reports =
            [
                new()
                {
                    Id = "rep-1", UserId = "1", ProfileId = "p1", ReporterName = "VALFAM",
                    Description = "Plays wrong movie. It plays a foreign film.", CreatedAt = At,
                },
            ],
        };
        return change?.Invoke(issue) ?? issue;
    }

    [Fact]
    public void AnAllVersionsMovieIssueListsEveryFileAndLeavesTheReporterNameOut()
    {
        var issue = Movie(i => i with
        {
            ProviderIds = new Dictionary<string, string> { ["tmdb"] = "12345", ["imdb"] = "tt1234567" },
            Files =
            [
                new()
                {
                    FileId = "10", FilePath = "/media/movies/In Your Dreams (2025)/In.Your.Dreams.2025.2160p.mkv", LibraryName = "Movies",
                    Label = "2160p HDR · HEVC", Hdr = true, FileSize = 10L * 1024 * 1024 * 1024, Present = true,
                },
                new()
                {
                    FileId = "11", FilePath = "/media/movies/In Your Dreams (2025)/In.Your.Dreams.2025.1080p.mkv", LibraryName = "Movies",
                    Label = "1080p · H264", FileSize = 4L * 1024 * 1024 * 1024, Present = true,
                },
            ],
        });

        var summary = AdminIssueSummary.Format(issue, Date);

        Assert.Contains("In Your Dreams (2025) — Wrong version or edition", summary);
        Assert.Contains("Status: Open", summary);
        Assert.DoesNotContain("/admin/issues", summary);
        Assert.DoesNotContain("/item/", summary);
        Assert.Contains("IDs: TMDB 12345, IMDb tt1234567", summary);
        Assert.Contains("Version: All versions", summary);
        Assert.Contains("Files:", summary);
        Assert.Contains("- Movies, 2160p HDR · HEVC, " + AdminPreparationPresentation.FormatFileSize(10L * 1024 * 1024 * 1024) + ": /media/movies/In Your Dreams (2025)/In.Your.Dreams.2025.2160p.mkv", summary);
        Assert.Contains("/media/movies/In Your Dreams (2025)/In.Your.Dreams.2025.1080p.mkv", summary);
        Assert.Contains("Report (1):", summary);
        Assert.DoesNotContain("VALFAM", summary);
        Assert.Contains("  Plays wrong movie. It plays a foreign film.", summary);
        Assert.Contains("- 2026-11-30 22:15", summary);
    }

    [Fact]
    public void AnEpisodeIssueCarriesItsVersionMissingFilePlaybackClientDetailsAndComments()
    {
        var issue = Movie(i => i with
        {
            Category = "audio",
            Target = new()
            {
                Kind = "episode", ContentId = "ep-1", SeriesId = "ser-1", SeasonNumber = 1, EpisodeNumber = 3,
                Title = "Severance", EpisodeTitle = "In Perpetuity", Year = 2022,
            },
            Version = new() { FileId = "42", Label = "2160p HDR · HEVC", Hdr = true },
            ProviderIds = new Dictionary<string, string> { ["tmdb"] = "95396", ["tvdb"] = "371980" },
            EpisodeProviderIds = new Dictionary<string, string> { ["imdb"] = "tt11280740", ["tvdb"] = "888888" },
            Files =
            [
                new() { FileId = "42", FilePath = "/media/tv/Severance/Season 01/S01E03.mkv", LibraryName = "TV", Label = "2160p HDR · HEVC", Hdr = true, Present = false },
            ],
            Reports =
            [
                new()
                {
                    Id = "rep-1", UserId = "1", ProfileId = "p1", ReporterName = "Alex", Description = "Audio out of sync.",
                    PositionMs = 754000, CreatedAt = At,
                    PlaybackContext = new() { SessionId = "sess-1", PlayMethod = "direct", ClientName = "Silo Web", ClientVersion = "1.0", AudioTrackIndex = 1 },
                    ClientObservations = new(-250, 12, "videotoolbox"),
                },
            ],
            Activity =
            [
                new() { Id = "act-1", Kind = "status", Audience = "reporters", Author = "admin", StatusFrom = "open", StatusTo = "resolved", CreatedAt = At.AddMinutes(45) },
                new()
                {
                    Id = "act-2", Kind = "comment", Audience = "report", ReportId = "rep-1", Author = "reporter", AuthorName = "Alex",
                    Body = "Still happens after seeking.", CreatedAt = At.AddMinutes(50),
                },
            ],
        });

        var summary = AdminIssueSummary.Format(issue, Date);

        Assert.Contains("Severance (2022) · S01E03 · In Perpetuity — Audio", summary);
        Assert.Contains("Version: 2160p HDR · HEVC", summary);
        Assert.Contains("File: /media/tv/Severance/Season 01/S01E03.mkv (TV, Missing)", summary);
        Assert.Contains("at 12:34", summary);
        Assert.Contains("Playback: direct, Silo Web 1.0, Audio track 1", summary);
        Assert.Contains("Client: Subtitle delay -250 ms, Dropped frames 12, Decoder videotoolbox", summary);
        Assert.Contains("Comments:", summary);
        Assert.DoesNotContain("Alex", summary);
        Assert.Contains("Reporter (", summary);
        Assert.Contains("Still happens after seeking.", summary);
        Assert.DoesNotContain("resolved", summary.Split("Comments:")[1]);
    }

    [Fact]
    public void ASummaryWithoutTheNewFieldsStillNamesTheTitleStatusAndReports()
    {
        // An older server sends no provider ids, files or folders: the summary has no ids, file or folder lines.
        var summary = AdminIssueSummary.Format(Movie(), Date);

        Assert.DoesNotContain("IDs:", summary);
        Assert.DoesNotContain("File", summary);
        Assert.DoesNotContain("Folder", summary);
        Assert.Contains("Report (1):", summary);
    }

    [Fact]
    public void AnIssueSummaryShowsTheTrackerLinkOrIdAndTheResolutionNote()
    {
        var withLink = Movie(i => i with
        {
            Tracker = new() { State = "sent", ExternalId = "T-1", ExternalUrl = "https://tracker.invalid/T-1" },
            ResolutionNote = "Replaced the file.",
        });
        var summary = AdminIssueSummary.Format(withLink, Date);
        Assert.Contains("Tracker: https://tracker.invalid/T-1", summary);
        Assert.Contains("Resolution note: Replaced the file.", summary);

        var unsafeLink = Movie(i => i with { Tracker = new() { State = "sent", ExternalId = "T-1", ExternalUrl = "javascript:alert(1)" } });
        Assert.Contains("Tracker: T-1", AdminIssueSummary.Format(unsafeLink, Date));
    }

    [Fact]
    public void ManyFoldersAreListedAndOneFolderIsAFolderLine()
    {
        var one = Movie(i => i with { Target = i.Target with { Kind = "series" }, FolderPaths = ["/media/tv/Severance (2022)"] });
        Assert.Contains("Folder: /media/tv/Severance (2022)", AdminIssueSummary.Format(one, Date));
        Assert.DoesNotContain("Version:", AdminIssueSummary.Format(one, Date));

        var many = Movie(i => i with { Target = i.Target with { Kind = "series" }, FolderPaths = ["/a", "/b"] });
        var summary = AdminIssueSummary.Format(many, Date);
        Assert.Contains("Folders:\n- /a\n- /b", summary);
    }

    [Fact]
    public void ProviderLinksAreValidatedAndFormatPathsListsFilesElseFolders()
    {
        var issue = Movie(i => i with
        {
            Target = new() { Kind = "episode", ContentId = "ep-1", SeriesId = "ser-1", SeasonNumber = 2, EpisodeNumber = 5, Title = "Severance" },
            ProviderIds = new Dictionary<string, string> { ["tmdb"] = "95396", ["imdb"] = "tt11280740", ["tvdb"] = "not-a-number" },
            EpisodeProviderIds = new Dictionary<string, string> { ["tvdb"] = "9001" },
            FolderPaths = ["/media/tv/Severance (2022)"],
        });

        Assert.Equal(new AdminIssueProviderLink[]
        {
            new AdminIssueProviderLink("TMDB", "95396", "https://www.themoviedb.org/tv/95396"),
            new AdminIssueProviderLink("IMDb", "tt11280740", "https://www.imdb.com/title/tt11280740"),
            new AdminIssueProviderLink("TVDB", "9001", "https://thetvdb.com/dereferrer/episode/9001"),
        }, AdminIssueSummary.ExternalProviderLinks(issue));
        Assert.Equal("/media/tv/Severance (2022)", AdminIssueSummary.FormatPaths(issue));
        Assert.Equal("/a\n/b", AdminIssueSummary.FormatPaths(issue with
        {
            Files = [new() { FileId = "1", FilePath = "/a" }, new() { FileId = "2", FilePath = "/b" }],
        }));
        Assert.Equal("", AdminIssueSummary.FormatPaths(Movie()));
    }

    [Fact]
    public void MovieProviderLinksUseTheMovieRoutesAndAnEpisodeImdbIdWins()
    {
        var movie = Movie(i => i with
        {
            ProviderIds = new Dictionary<string, string> { ["tmdb"] = "603", ["imdb"] = "TT0133093", ["tvdb"] = "169" },
        });
        Assert.Equal(new AdminIssueProviderLink[]
        {
            new AdminIssueProviderLink("TMDB", "603", "https://www.themoviedb.org/movie/603"),
            new AdminIssueProviderLink("IMDb", "TT0133093", "https://www.imdb.com/title/TT0133093"),
            new AdminIssueProviderLink("TVDB", "169", "https://thetvdb.com/dereferrer/movie/169"),
        }, AdminIssueSummary.ExternalProviderLinks(movie));

        var episode = Movie(i => i with
        {
            Target = new() { Kind = "episode", ContentId = "ep-1", Title = "Show" },
            ProviderIds = new Dictionary<string, string> { ["imdb"] = "tt1", ["tvdb"] = "10" },
            EpisodeProviderIds = new Dictionary<string, string> { ["imdb"] = "tt2" },
        });
        Assert.Equal(new AdminIssueProviderLink[]
        {
            new AdminIssueProviderLink("IMDb", "tt2", "https://www.imdb.com/title/tt2"),
            new AdminIssueProviderLink("TVDB", "10", "https://thetvdb.com/dereferrer/series/10"),
        }, AdminIssueSummary.ExternalProviderLinks(episode));

        Assert.Empty(AdminIssueSummary.ExternalProviderLinks(Movie()));
    }

    [Fact]
    public void LinksAndPathNamesFollowTheWebUi()
    {
        Assert.Equal("/admin/issues?issue=iss%201%2F2", AdminIssueSummary.IssueHref("iss 1/2"));
        Assert.Equal("/item/mov-1", AdminIssueSummary.ItemHref("mov-1"));
        Assert.Equal("https://silo.example/admin/issues?issue=a", AdminIssueSummary.AbsoluteUrl("/admin/issues?issue=a", "https://silo.example/"));
        Assert.Equal("https://silo.example:8443/item/x", AdminIssueSummary.AbsoluteUrl("/item/x", "https://silo.example:8443/some/path"));
        Assert.Equal("/item/x", AdminIssueSummary.AbsoluteUrl("/item/x", null));
        Assert.Equal("/item/x", AdminIssueSummary.AbsoluteUrl("/item/x", "ftp://silo.example"));
        Assert.Equal("Severance (2022)", AdminIssueSummary.PathBasename("/media/tv/Severance (2022)/"));
        Assert.Equal("Movie.mkv", AdminIssueSummary.PathBasename("C:\\Media\\Movie.mkv"));
        Assert.Equal("", AdminIssueSummary.PathBasename("/"));
        Assert.Equal("plain", AdminIssueSummary.PathBasename(" plain "));
    }

    [Fact]
    public void TheTitleCarriesItsYearOnlyWhenThereIsOne()
    {
        Assert.Equal("In Your Dreams (2025)", AdminIssueSummary.TitleWithYear(new() { Kind = "movie", Title = "In Your Dreams", Year = 2025 }));
        Assert.Equal("In Your Dreams", AdminIssueSummary.TitleWithYear(new() { Kind = "movie", Title = "In Your Dreams" }));
        Assert.Equal("In Your Dreams", AdminIssueSummary.TitleWithYear(new() { Kind = "movie", Title = "In Your Dreams", Year = 0 }));
    }
}
