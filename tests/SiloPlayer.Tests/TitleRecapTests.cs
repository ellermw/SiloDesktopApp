using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

/// <summary>"Catch Me Up" on title pages (official #6930, #6941): requests, gate, wording and the page session.</summary>
public sealed class TitleRecapTests
{
    private const string Capability = """{"state":"available","recaps":true,"just_said":true,"text_provider":"set","revision":"1"}""";

    [Fact]
    public async Task TitlePageReadsNameTheTitlePageAndNeverAPoint()
    {
        using var server = new Server();
        server.Answer = _ => Server.Json("""{"items":[]}""");
        var api = new TitleRecapApi(server.Client);
        var context = server.Client.CaptureContext();

        await api.ReadAsync(context, "a b", null, openLastSeason: false, original: false, "pt-BR");
        await api.ReadAsync(context, "series", 7, openLastSeason: true, original: true, "en");
        await api.ReadRecappedAsync(context, "series", "7", original: true, "en");

        Assert.Equal("/api/v2/watch/a%20b/companion?title_page=true&app_language=pt-BR", server.Sent[0].Path);
        Assert.Equal("/api/v2/watch/series/companion?title_page=true&app_language=en&file_id=7&open=last_season&original=true", server.Sent[1].Path);
        Assert.Equal("/api/v2/watch/series/companion/earlier?file_id=7&recapped=true&app_language=en&original=true", server.Sent[2].Path);
        Assert.All(server.Sent, request => Assert.DoesNotContain("&at=", request.Path));
    }

    [Fact]
    public async Task RecapRequestsSendOnlyTheMembersATitlePageMayName()
    {
        using var server = new Server();
        server.Answer = _ => Server.Json("""{"state":"preparing"}""", HttpStatusCode.Accepted);
        var api = new TitleRecapApi(server.Client);
        var context = server.Client.CaptureContext();

        await api.RequestAsync(context, "series", "so_far", null, null, "en");
        var answer = await api.RequestAsync(context, "series", "episode", "9", "episode-2", "de");

        Assert.Equal("preparing", answer.State);
        Assert.Equal("POST /api/v2/watch/series/companion/recaps", server.Sent[0].Method + " " + server.Sent[0].Path);
        AssertBody(server.Sent[0].Body, ("kind", "so_far"), ("app_language", "en"));
        AssertBody(server.Sent[1].Body, ("kind", "episode"), ("app_language", "de"), ("file_id", "9"), ("episode_id", "episode-2"));
    }

    [Theory]
    [InlineData(429)]
    [InlineData(503)]
    public async Task ABusyServerIsAskedTwiceMoreAfterItsRetryAfter(int status)
    {
        using var server = new Server();
        server.Answer = _ => Server.Problem((HttpStatusCode)status, retryAfter: 7);
        var waits = new List<TimeSpan>();
        var api = new TitleRecapApi(server.Client, delay: (wait, _) => { waits.Add(wait); return Task.CompletedTask; });

        await Assert.ThrowsAsync<ApiException>(() => api.RequestAsync(server.Client.CaptureContext(), "movie", "so_far", null, null, "en"));

        Assert.Equal(3, server.Sent.Count);
        Assert.Equal([TimeSpan.FromSeconds(7), TimeSpan.FromSeconds(7)], waits);
    }

    [Fact]
    public async Task LongRetryAfterEndsTheRequestWithoutWaitingOrRetrying()
    {
        using var server = new Server();
        server.Answer = _ => Server.Problem(HttpStatusCode.TooManyRequests, retryAfter: 3600);
        var api = new TitleRecapApi(server.Client, delay: (_, _) => throw new InvalidOperationException("Unexpected wait"));
        await Assert.ThrowsAsync<ApiException>(() => api.RequestAsync(server.Client.CaptureContext(), "movie", "so_far", null, null, "en"));
        Assert.Single(server.Sent);
    }

    [Fact]
    public async Task MalformedRowsNeverReachTheDialog()
    {
        using var server = new Server();
        server.Answer = request => request.Path.Contains("/earlier?")
            ? Server.Json("""{"items":[null,{"episode":{"id":"a"},"events":[null,{"text":null},{"text":"OK","line":{"text":null}}]}]}""")
            : Server.Json("""{"so_far":{"state":"ready","events":[null,{"text":null}]},"previously":{"state":"ready","bullets":[null,{"text":null},{"text":"OK"}]}}""");
        var api = new TitleRecapApi(server.Client);
        var context = server.Client.CaptureContext();
        var read = await api.ReadAsync(context, "series", null, false, false, "en");
        Assert.Equal("failed", read.SoFar?.State);
        Assert.Empty(read.SoFar!.Events!);
        Assert.Equal("OK", Assert.Single(read.Previously!.Bullets!).Text);
        var list = await api.ReadRecappedAsync(context, "series", "1", false, "en");
        var sentence = Assert.Single(Assert.Single(list.Items!).Events!);
        Assert.Equal("OK", sentence.Text);
        Assert.Null(sentence.Line);
    }

    [Fact]
    public async Task ARefusalIsFinalAndAProfileChangeEndsTheRetries()
    {
        using var server = new Server();
        server.Answer = _ => Server.Problem(HttpStatusCode.Forbidden);
        var api = new TitleRecapApi(server.Client, delay: (_, _) => Task.CompletedTask);
        await Assert.ThrowsAsync<ApiException>(() => api.RequestAsync(server.Client.CaptureContext(), "movie", "so_far", null, null, "en"));
        Assert.Single(server.Sent);

        server.Answer = _ => Server.Problem(HttpStatusCode.ServiceUnavailable);
        var switching = new TitleRecapApi(server.Client, delay: (_, _) => { server.Client.SetProfile("other"); return Task.CompletedTask; });
        await Assert.ThrowsAsync<ApiException>(() => switching.RequestAsync(server.Client.CaptureContext(), "movie", "so_far", null, null, "en"));
        Assert.Equal(2, server.Sent.Count);
    }

    [Theory]
    [InlineData(404)]
    [InlineData(405)]
    [InlineData(501)]
    public async Task AServerWithoutTheCapabilityRouteHasNoRecaps(int status)
    {
        using var server = new Server();
        server.Answer = _ => Server.Problem((HttpStatusCode)status);
        var api = new TitleRecapApi(server.Client);
        var context = server.Client.CaptureContext();

        Assert.False(TitleRecapRules.IsOn(await api.GetCapabilityAsync(context)));
        Assert.False(TitleRecapRules.IsOn(await api.GetCapabilityAsync(context)));
        Assert.Single(server.Sent);
    }

    [Fact]
    public async Task TheCapabilityIsKeptAMinuteThenRevalidatedWithItsTag()
    {
        using var server = new Server();
        server.Answer = request => request.ETag == null ? Server.Json(Capability, etag: "W/\"one\"") : new HttpResponseMessage(HttpStatusCode.NotModified);
        var now = DateTimeOffset.UnixEpoch;
        var api = new TitleRecapApi(server.Client, now: () => now);
        var context = server.Client.CaptureContext();
        Assert.Null(api.PeekCapability(context));

        Assert.True(TitleRecapRules.IsOn(await api.GetCapabilityAsync(context)));
        now += TimeSpan.FromSeconds(59);
        await api.GetCapabilityAsync(context);
        Assert.Single(server.Sent);
        now += TimeSpan.FromSeconds(2);
        Assert.True(TitleRecapRules.IsOn(await api.GetCapabilityAsync(context)));

        Assert.Equal(2, server.Sent.Count);
        Assert.Equal("W/\"one\"", server.Sent[1].ETag);
        Assert.True(TitleRecapRules.IsOn(api.PeekCapability(context)));
    }

    [Theory]
    [InlineData("available", true, true)]
    [InlineData("available", false, false)]
    [InlineData("disabled", true, false)]
    [InlineData("not_configured", true, false)]
    [InlineData("unsupported", true, false)]
    public void TheGateNeedsAnAvailableCompanionThatWritesRecaps(string state, bool recaps, bool on)
        => Assert.Equal(on, TitleRecapRules.IsOn(new() { State = state, Recaps = recaps }));

    [Fact]
    public void ASectionThatIsEmptyOrOffOffersNothing()
    {
        Assert.False(TitleRecapRules.HasAnyRecap(new() { Previously = new() { State = "empty" }, LastSeason = new() { State = "off" } }));
        foreach (var state in new[] { "not_started", "preparing", "ready", "failed" })
            Assert.True(TitleRecapRules.HasAnyRecap(new() { SoFar = new() { State = state } }));
    }

    [Fact]
    public void TheOfferLineSubtitleAndPlayButtonFollowTheTitleAndItsResumePoint()
    {
        var read = Read(resume: 3725, suggested: true);
        var episode = new TitleRecapPlayEpisode("S02E03", 2, 3, "The Vault");

        Assert.Equal("Recap up to 1:02:05", TitleRecapRules.OfferLine(read, isMovie: true, null));
        Assert.Equal("Catch up before S02E03", TitleRecapRules.OfferLine(read, isMovie: false, episode));
        Assert.Null(TitleRecapRules.OfferLine(read, isMovie: false, null));
        Assert.Null(TitleRecapRules.OfferLine(Read(resume: 0, suggested: true), isMovie: true, null));
        Assert.Null(TitleRecapRules.OfferLine(Read(resume: 90, suggested: false), isMovie: true, null));

        Assert.Equal("Before you resume at 1:02:05", TitleRecapRules.Subtitle(read.Target, isMovie: true, null));
        Assert.Null(TitleRecapRules.Subtitle(Read(resume: 0).Target, isMovie: true, null));
        Assert.Equal("Before you resume S02E03 at 1:02:05", TitleRecapRules.Subtitle(read.Target, isMovie: false, episode));
        Assert.Equal("Before S02E03 · The Vault", TitleRecapRules.Subtitle(Read(resume: 0).Target, isMovie: false, episode));
        Assert.Equal("Before S02E03", TitleRecapRules.Subtitle(Read(resume: 0).Target, isMovie: false, episode with { Title = "" }));

        Assert.Equal("Resume S02E03", TitleRecapRules.PlayLabel(read.Target, episode));
        Assert.Equal("Play S02E03", TitleRecapRules.PlayLabel(Read(resume: 0).Target, episode));
        Assert.Equal("Resume", TitleRecapRules.PlayLabel(read.Target, null));
        Assert.Equal("Play", TitleRecapRules.PlayLabel(Read(resume: 0).Target, null));
    }

    [Fact]
    public void TheCurrentHeadingNamesTheMoviePartOrEpisodeAndItsPoint()
    {
        var soFar = new TitleRecapSection { State = "ready", UpToSeconds = 600, Events = [new() { Text = "x" }] };
        var target = Read(resume: 640).Target;
        var episode = new TitleRecapPlayEpisode("S02E03", 2, 3, null);

        Assert.Equal("So far · Up to 10:00", TitleRecapRules.SoFarHeading(soFar, target, true, false, null));
        Assert.Equal("So far in this part · Up to 10:00", TitleRecapRules.SoFarHeading(soFar, target, true, true, null));
        Assert.Equal("Episode 3, up to 10:00", TitleRecapRules.SoFarHeading(soFar, target, false, false, episode));
        Assert.Equal("So far in this episode · Up to 10:00", TitleRecapRules.SoFarHeading(soFar, target, false, false, null));
        Assert.Equal("So far", TitleRecapRules.SoFarHeading(new() { State = "preparing" }, target, false, false, episode));
        Assert.Equal("Episode 3, up to 10:40", TitleRecapRules.SoFarHeading(new() { State = "ready", Events = [new()] }, target, false, false, episode));
    }

    [Fact]
    public void SectionsWithoutTextSayWhatTheyAreWaitingFor()
    {
        static TitleRecapSection Section(string state, string? reason = null) => new() { State = state, Reason = reason };
        Assert.Equal("Writing recap…", TitleRecapRules.Notice(Section("preparing"), "so_far", false));
        Assert.Equal("Getting earlier episodes ready…", TitleRecapRules.Notice(Section("not_started"), "previously", false));
        Assert.Equal("Writing last season’s recap…", TitleRecapRules.Notice(Section("preparing"), "last_season", false));
        Assert.Equal("Couldn’t write a recap. Try again later.", TitleRecapRules.Notice(Section("not_started"), "so_far", true));
        Assert.Equal("Couldn’t write a recap. Try again later.", TitleRecapRules.Notice(Section("failed"), "previously", false));
        Assert.Equal("Recaps aren’t available for this library.", TitleRecapRules.Notice(Section("off"), "so_far", false));
        Assert.Equal("Available on the first episode of a season.", TitleRecapRules.Notice(Section("empty", "not_a_premiere"), "last_season", false));
        Assert.Equal("Nothing earlier in this season.", TitleRecapRules.Notice(Section("empty"), "previously", false));
        Assert.Equal("No earlier season to recap.", TitleRecapRules.Notice(Section("empty"), "last_season", false));
        Assert.Null(TitleRecapRules.Notice(Section("ready"), "previously", false));
    }

    [Fact]
    public void TheTimelineMergesBulletsWithNotedEpisodesOldestFirst()
    {
        var stops = TitleRecapRules.Timeline(
            [
                new() { Text = "Third.", Episode = Episode("c", 3) },
                new() { Text = "First.", Episode = Episode("a", 1, "Episode 1") },
                new() { Text = "Also first.", Episode = Episode("a", 1, "Episode 1") },
                new() { Text = "No episode." },
            ],
            [
                new() { Episode = Episode("b", 2, "The Map"), Synopsis = "They find a map." },
                new() { Episode = Episode("a", 1, "Episode 1"), Events = [new() { Text = "Noted." }] },
            ]);

        Assert.Equal(["a", "b", "c"], stops.Select(stop => stop.Episode.Id));
        Assert.Equal(["First.", "Also first."], stops[0].Summary);
        Assert.Equal("Noted.", Assert.Single(stops[0].Sentences).Text);
        Assert.Equal("They find a map.", Assert.Single(stops[1].Sentences).Text);
        Assert.Empty(stops[2].Sentences);
        Assert.Equal("Episode 1", TitleRecapRules.StopHeading(stops[0].Episode));
        Assert.Equal("Episode 2: The Map", TitleRecapRules.StopHeading(stops[1].Episode));
    }

    [Fact]
    public void LastSeasonAndItsRowsAreNamedAsTheWebUiNamesThem()
    {
        var range = new TitleRecapRange { Season = 1, FirstEpisode = 3, LastEpisode = 8 };
        Assert.Equal("Season 1", TitleRecapRules.LastSeasonTitle(range));
        Assert.Equal("Last season", TitleRecapRules.LastSeasonTitle(null));
        Assert.Equal("Last 6 episodes · Show", TitleRecapRules.LastSeasonMeta(range, open: false));
        Assert.Equal("Last episode · Hide", TitleRecapRules.LastSeasonMeta(new() { Season = 1, FirstEpisode = 8, LastEpisode = 8 }, open: true));
        Assert.Null(TitleRecapRules.LastSeasonMeta(null, false));

        var line = new TitleRecapLine { Text = "Run.", StartSeconds = 330.9 };
        Assert.Equal("S01E03 · 5:30", TitleRecapRules.BulletLabel(Episode("c", 3), line));
        Assert.Equal("S01E03", TitleRecapRules.BulletLabel(Episode("c", 3), null));
        Assert.Equal("Subtitle line · S01E03 · 5:30", TitleRecapRules.CitedLine(Episode("c", 3), line));
    }

    [Fact]
    public Task OpeningAsksOnceForEachRecapInTheDialogsOrder() => OnOneThread(async () =>
    {
        using var server = new Server();
        var companion = """
            {"target":{"content_id":"episode-4","file_id":"11","resume_seconds":0,"catch_up_suggested":true},
             "previously":{"state":"not_started"},"last_season":{"state":"not_started"},"so_far":{"state":"not_started"}}
            """;
        server.Answer = request => request.Path.StartsWith("/api/v2/capabilities", StringComparison.Ordinal) ? Server.Json(Capability)
            : request.Method == "POST" ? request.Body.Contains("last_season") ? Server.Problem(HttpStatusCode.Conflict) : Server.Json("""{"state":"preparing"}""", HttpStatusCode.Accepted)
            : Server.Json(companion);
        using var session = server.Session("series", isMovie: false,
            episode: (id, _) => Task.FromResult<TitleRecapPlayEpisode?>(new("S01E04", 1, 4, id)), delay: Server.Never);

        await session.LoadAsync();
        Assert.True(session.Available);
        Assert.Equal("S01E04", session.Episode?.Code);
        Assert.DoesNotContain(server.Sent, request => request.Method == "POST");

        await session.OpenAsync();

        var posts = server.Sent.Where(request => request.Method == "POST").Select(request => JsonDocument.Parse(request.Body).RootElement.GetProperty("kind").GetString()).ToArray();
        Assert.Equal(["so_far", "previously", "last_season"], posts);
        Assert.True(session.IsRefused("last_season"));
        // Accepted and then still not started: the writer is gone, so it reads as failed.
        Assert.True(session.IsRefused("so_far"));
        Assert.True(session.IsRefused("previously"));

        // Reopening asks again for what still reads as not started.
        session.Close();
        await session.OpenAsync();
        Assert.Equal(6, server.Sent.Count(request => request.Method == "POST"));
    });

    [Fact]
    public void LosingTheLastTextTrackIsSaidInOneLine()
    {
        static TitleRecapSection Section(string state, string? reason = null) => new() { State = state, Reason = reason };
        var lost = new TitleRecapRead
        {
            SoFar = Section("empty", "no_subtitles"), Previously = Section("empty", "not_an_episode"), LastSeason = Section("empty"),
        };
        var earlier = new TitleRecapRead { SoFar = Section("empty", "no_subtitles"), Previously = Section("ready") };
        var premiere = new TitleRecapRead { SoFar = Section("empty", "no_subtitles"), Previously = Section("empty"), LastSeason = Section("ready") };
        var translated = new TitleRecapRead { SoFar = Section("ready"), Previously = Section("empty") };

        Assert.True(TitleRecapRules.LostSubtitles(lost, lost));
        var movie = new TitleRecapRead { SoFar = lost.SoFar };
        Assert.True(TitleRecapRules.LostSubtitles(movie, movie));
        Assert.False(TitleRecapRules.LostSubtitles(movie, new() { SoFar = lost.SoFar, Previously = Section("off") }));
        Assert.False(TitleRecapRules.LostSubtitles(earlier, earlier));
        Assert.False(TitleRecapRules.LostSubtitles(premiere, premiere));
        // Only the original's read found the track gone.
        Assert.True(TitleRecapRules.LostSubtitles(translated, lost));
        // A library that is off while the original is read keeps saying that it is.
        Assert.False(TitleRecapRules.LostSubtitles(translated, new() { SoFar = Section("off"), Previously = Section("off") }));
        Assert.Equal("No text subtitles for this video.", TitleRecapRules.NoSubtitlesText);
    }

    [Fact]
    public Task OnlyAMatchingOriginalCanReportLostSubtitles() => OnOneThread(async () =>
    {
        using var server = new Server();
        const string lost = """{"state":"empty","reason":"no_subtitles"}""";
        var original = Movie(lost, "31");
        server.Answer = request => request.Path.StartsWith("/api/v2/capabilities", StringComparison.Ordinal) ? Server.Json(Capability)
            : request.Path.Contains("original=true") ? Server.Json(original)
            : Server.Json(Movie("""{"state":"ready","language":"es","translation":{"state":"ready"},"up_to_seconds":600,"events":[{"text":"Translated."}]}"""));
        using var session = server.Session("movie", true, delay: Server.Never);
        await session.LoadAsync();
        await session.OpenAsync();
        await session.SetOriginalAsync(true);
        Assert.True(session.OriginalFailed);
        Assert.Null(session.Original);

        original = Movie(lost).Replace("600", "300", StringComparison.Ordinal);
        await session.SetOriginalAsync(true);
        Assert.True(session.OriginalFailed);
        Assert.Null(session.Original);

        original = """{"target":{"content_id":"movie","file_id":"30","resume_seconds":600},"previously":{"state":"ready"},"so_far":{"state":"empty","reason":"no_subtitles"}}""";
        await session.SetOriginalAsync(true);
        Assert.True(session.OriginalFailed);
        Assert.Null(session.Original);

        original = """{"target":{"content_id":"movie","file_id":"30","resume_seconds":600},"so_far":{"state":"empty","reason":"no_subtitles"}}""";
        await session.SetOriginalAsync(true);
        Assert.False(session.OriginalFailed);
        Assert.NotNull(session.Original);
        Assert.True(TitleRecapRules.LostSubtitles(session.Read!, session.Original));
    });

    [Fact]
    public void EventsOfAnEarlierPointSayWhereThoseOfTheResumePointStand()
    {
        static TitleRecapSection Section(string state) => new() { State = state, Events = [new() { Text = "x" }] };

        Assert.Equal(("Writing up to 30:30…", true), TitleRecapRules.StandIn(Section("preparing"), refused: false, 1859.9));
        Assert.Equal(("Writing up to 30:30…", true), TitleRecapRules.StandIn(Section("not_started"), refused: false, 1830));
        Assert.Equal(("Couldn’t write a recap. Try again later.", false), TitleRecapRules.StandIn(Section("not_started"), refused: true, 1830));
        Assert.Equal(("Couldn’t write a recap. Try again later.", false), TitleRecapRules.StandIn(Section("failed"), refused: false, 1830));
        Assert.Null(TitleRecapRules.StandIn(Section("ready"), refused: false, 1830));
        Assert.Null(TitleRecapRules.StandIn(null, refused: false, 1830));
    }

    [Fact]
    public void EachDifferentStateOfTheTwoTranslationsHasItsOwnRow()
    {
        var previously = new TitleRecapSection { State = "ready" };
        var soFar = new TitleRecapSection { State = "ready" };
        IReadOnlyList<TitleRecapSection> Rows(string? first, string? second)
            => TitleRecapRules.TranslationRows(previously, soFar, section => ReferenceEquals(section, previously) ? first : second);

        Assert.Equal([soFar, previously], Rows("ready", "preparing"));
        Assert.Equal([soFar, previously], Rows("ready", "failed"));
        Assert.Equal([previously, soFar], Rows("preparing", "failed"));
        Assert.Same(previously, Assert.Single(Rows("ready", "ready")));
        soFar.Language = "es";
        Assert.Same(soFar, Assert.Single(Rows("ready", "ready")));
        previously.Language = "fr";
        Assert.Same(previously, Assert.Single(Rows("ready", "ready")));
        Assert.Same(soFar, Assert.Single(Rows(null, "ready")));
        Assert.Empty(Rows(null, "not_started"));
        Assert.Empty(TitleRecapRules.TranslationRows(null, null, _ => "ready"));
    }

    [Fact]
    public void TheNoteCountsLastSeasonOnlyWhileItsGroupIsOpen()
    {
        var read = new TitleRecapRead { LastSeason = new() { State = "ready" }, Previously = new() { State = "empty" } };

        Assert.False(TitleRecapRules.SummaryShown(read, read, lastSeasonOpen: true));
        read.LastSeason.Bullets = [new() { Text = "Last season." }];
        Assert.False(TitleRecapRules.SummaryShown(read, read, lastSeasonOpen: false));
        Assert.True(TitleRecapRules.SummaryShown(read, read, lastSeasonOpen: true));
        Assert.True(TitleRecapRules.SummaryShown(read, new() { Previously = new() { State = "ready" } }, lastSeasonOpen: false));
        Assert.True(TitleRecapRules.SummaryShown(read, new() { SoFar = new() { State = "preparing", Events = [new()] } }, lastSeasonOpen: false));
        Assert.False(TitleRecapRules.SummaryShown(read, new() { SoFar = new() { State = "preparing" } }, lastSeasonOpen: false));
    }

    [Fact]
    public Task APremiereHasNoSummaryWhileLastSeasonIsPendingOrFailed() => OnOneThread(async () =>
    {
        using var server = new Server();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.BeforeAnswer = request => request.Path.Contains("open=last_season") ? held.Task : Task.CompletedTask;
        server.Answer = request => request.Path.StartsWith("/api/v2/capabilities", StringComparison.Ordinal) ? Server.Json(Capability)
            : request.Path.Contains("open=last_season") ? Server.Problem(HttpStatusCode.Forbidden)
            : Server.Json("""{"target":{"content_id":"premiere","file_id":"30"},"previously":{"state":"empty"},"last_season":{"state":"ready","range":{"season":1}}}""");
        using var session = server.Session("premiere", false, delay: Server.Never);
        await session.LoadAsync();
        await session.OpenAsync();
        var pending = session.SetLastSeasonOpenAsync(true);
        Assert.True(session.LastSeasonOpen);
        Assert.False(pending.IsCompleted);
        Assert.False(TitleRecapRules.SummaryShown(session.LastSeasonRead, session.Read!, session.LastSeasonOpen));
        held.SetResult();
        await pending;
        Assert.True(session.LastSeasonFailed);
        Assert.False(TitleRecapRules.SummaryShown(session.LastSeasonRead, session.Read!, session.LastSeasonOpen));
    });

    [Fact]
    public Task ADiscardedPostDoesNotReserveItsLanguageOnReturn() => OnOneThread(async () =>
    {
        using var server = new Server();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var language = "es";
        var posts = 0;
        server.BeforeAnswer = request => request.Method == "POST" && ++posts == 1 ? held.Task : Task.CompletedTask;
        server.Answer = request => request.Path.StartsWith("/api/v2/capabilities", StringComparison.Ordinal) ? Server.Json(Capability)
            : request.Method == "POST" ? Server.Json("""{"state":"preparing"}""", HttpStatusCode.Accepted)
            : language == "en" ? Server.Json(Movie("""{"state":"ready","language":"en"}"""))
            : Server.Json(Movie(posts < 2 ? """{"state":"not_started","language":"es"}""" : """{"state":"preparing","language":"es"}"""));
        using var session = server.Session("movie", true, delay: Server.Never);
        await session.LoadAsync();
        var opening = session.OpenAsync();
        await Until(() => posts == 1);
        language = "en";
        await session.RefreshAsync();
        Assert.Equal("en", session.Read?.SoFar?.Language);
        held.SetResult();
        await opening;
        language = "es";
        await session.RefreshAsync();
        await Until(() => session.Read?.SoFar?.State == "preparing");
        Assert.Equal(2, posts);
        Assert.False(session.IsRefused("so_far"));
    });

    [Fact]
    public Task ARecapThatMovesToAnotherLanguageIsAskedForOnceMore() => OnOneThread(async () =>
    {
        using var server = new Server();
        var language = "es";
        server.Answer = request =>
        {
            if (request.Path.StartsWith("/api/v2/capabilities", StringComparison.Ordinal)) return Server.Json(Capability);
            if (request.Method != "POST") return Server.Json(Movie("{\"state\":\"not_started\",\"language\":\"" + language + "\"}"));
            // The server could not read the subtitles it meant to use: the recap is now in another language.
            language = "en";
            return Server.Json("""{"state":"preparing"}""", HttpStatusCode.Accepted);
        };
        using var session = server.Session("movie", isMovie: true, delay: Server.Never);
        await session.LoadAsync();

        await session.OpenAsync();

        Assert.Equal(2, server.Sent.Count(request => request.Method == "POST"));
        // The second was accepted and nothing is being written for it: it is not asked for again.
        Assert.True(session.IsRefused("so_far"));
        await session.RefreshAsync();
        Assert.Equal(2, server.Sent.Count(request => request.Method == "POST"));
    });

    [Fact]
    public Task WhatWasRefusedForOneLanguageSaysNothingAboutTheNext() => OnOneThread(async () =>
    {
        using var server = new Server();
        var language = "es";
        var state = "not_started";
        var posts = 0;
        server.Answer = request =>
        {
            if (request.Path.StartsWith("/api/v2/capabilities", StringComparison.Ordinal)) return Server.Json(Capability);
            if (request.Method != "POST") return Server.Json(Movie("{\"state\":\"" + state + "\",\"language\":\"" + language + "\"}"));
            if (++posts == 1) return Server.Problem(HttpStatusCode.Conflict);
            state = "preparing";
            return Server.Json("""{"state":"preparing"}""", HttpStatusCode.Accepted);
        };
        using var session = server.Session("movie", isMovie: true, delay: Server.Never);
        await session.LoadAsync();
        await session.OpenAsync();
        Assert.True(session.IsRefused("so_far"));
        await session.RefreshAsync();
        Assert.Equal(1, posts);

        language = "en";
        await session.RefreshAsync();
        await Until(() => session.Read?.SoFar?.State == "preparing");

        Assert.Equal(2, posts);
        Assert.False(session.IsRefused("so_far"));
    });

    [Fact]
    public Task AnOpenRevisitRequestsFreshMissingSectionsOncePerTarget() => OnOneThread(async () =>
    {
        using var server = new Server();
        var api = new TitleRecapApi(server.Client);
        var context = server.Client.CaptureContext();
        api.Remember(context, "series", new(Read(60), null));
        var id = "one";
        server.Answer = request => request.Path.StartsWith("/api/v2/capabilities", StringComparison.Ordinal) ? Server.Json(Capability)
            : request.Method == "POST" ? Server.Problem(HttpStatusCode.Conflict)
            : Server.Json(JsonSerializer.Serialize(new { target = new { content_id = id, file_id = "30" }, previously = new { state = "not_started" } }));
        using var session = new TitleRecapSession(api, context, "series", false, "en", delay: Server.Never);
        Assert.True(session.Available);
        await session.OpenAsync();
        await session.LoadAsync();
        await Until(() => session.IsRefused("previously"));
        await session.RefreshAsync();
        Assert.Single(server.Sent, request => request.Method == "POST");
        id = "two";
        await session.RefreshAsync();
        await Until(() => session.IsRefused("previously"));
        Assert.Equal(2, server.Sent.Count(request => request.Method == "POST"));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task AcceptedWorkSurvivesATransientFollowUpRead(bool translation) => OnOneThread(async () =>
    {
        using var server = new Server();
        var reads = 0;
        var initial = translation ? """{"state":"ready","translation":{"state":"not_started","language":"en"}}""" : """{"state":"not_started"}""";
        server.Answer = request => request.Path.StartsWith("/api/v2/capabilities", StringComparison.Ordinal) ? Server.Json(Capability)
            : request.Method == "POST" ? Server.Json("""{"state":"preparing"}""", HttpStatusCode.Accepted)
            : (++reads) switch
            {
                1 => Server.Json(Movie(initial)),
                2 => Server.Problem(HttpStatusCode.ServiceUnavailable),
                _ => Server.Json(Movie("""{"state":"ready","events":[{"text":"Done"}],"translation":{"state":"ready"}}""")),
            };
        using var session = server.Session("movie", true, delay: (_, _) => Task.CompletedTask);
        await session.LoadAsync();
        await session.OpenAsync();
        await Until(() => session.Read?.SoFar?.Events?.FirstOrDefault()?.Text == "Done");
        Assert.Equal(3, reads);
        Assert.Single(server.Sent, request => request.Method == "POST");
    });

    [Fact]
    public Task PermanentFollowUpRefusalEndsAcceptedWork() => OnOneThread(async () =>
    {
        using var server = new Server();
        var reads = 0;
        server.Answer = request => request.Path.StartsWith("/api/v2/capabilities", StringComparison.Ordinal) ? Server.Json(Capability)
            : request.Method == "POST" ? Server.Json("""{"state":"preparing"}""", HttpStatusCode.Accepted)
            : ++reads == 1 ? Server.Json(Movie("""{"state":"not_started"}""")) : Server.Problem(HttpStatusCode.Forbidden);
        using var session = server.Session("movie", true, delay: Server.Never);
        await session.LoadAsync();
        await session.OpenAsync();
        Assert.True(session.IsRefused("so_far"));
        Assert.Equal(2, reads);
    });

    [Fact]
    public Task AnOpenDialogFollowsARecapWhileItIsWritten() => OnOneThread(async () =>
    {
        using var server = new Server();
        var reads = 0;
        server.Answer = request => request.Path.StartsWith("/api/v2/capabilities", StringComparison.Ordinal) ? Server.Json(Capability)
            : Server.Json(Movie(++reads < 3 ? """{"state":"preparing"}""" : """{"state":"ready","events":[{"text":"They leave."}],"up_to_seconds":600}"""));
        var waits = new List<TimeSpan>();
        using var session = server.Session("movie", isMovie: true, delay: (wait, _) => { waits.Add(wait); return Task.CompletedTask; });

        await session.LoadAsync();
        Assert.Empty(waits);
        await session.OpenAsync();
        await Until(() => session.Read?.SoFar?.State == "ready");

        Assert.Equal(3, reads);
        Assert.Equal([TitleRecapSession.PollInterval, TitleRecapSession.PollInterval], waits);
        Assert.DoesNotContain(server.Sent, request => request.Method == "POST");
    });

    [Fact]
    public Task ARefusedReadEndsTheWaitAndKeepsWhatWasShown() => OnOneThread(async () =>
    {
        using var server = new Server();
        var reads = 0;
        server.Answer = request => request.Path.StartsWith("/api/v2/capabilities", StringComparison.Ordinal) ? Server.Json(Capability)
            : ++reads == 1 ? Server.Json(Movie("""{"state":"preparing"}""")) : Server.Problem(HttpStatusCode.Forbidden);
        using var session = server.Session("movie", isMovie: true, delay: (_, _) => Task.CompletedTask);

        await session.LoadAsync();
        await session.OpenAsync();
        await Task.Delay(100);

        Assert.Equal(2, reads);
        Assert.Equal("preparing", session.Read?.SoFar?.State);
    });

    [Fact]
    public Task AThrottledSectionTranslationRetriesOnlyOnReopen() => OnOneThread(async () =>
    {
        using var server = new Server();
        var posts = 0;
        server.Answer = request => request.Path.StartsWith("/api/v2/capabilities", StringComparison.Ordinal) ? Server.Json(Capability)
            : request.Method == "POST" ? ++posts == 1 ? Server.Problem(HttpStatusCode.TooManyRequests, retryAfter: 60)
                : Server.Json("""{"state":"ready"}""")
            : posts < 2 ? Server.Json(Movie("""{"state":"ready","events":[{"text":"Se van."}],"translation":{"state":"not_started"}}"""))
            : Server.Json(Movie("""{"state":"ready","events":[{"text":"They leave."}],"translation":{"state":"ready"}}"""));
        using var session = server.Session("movie", isMovie: true, delay: Server.Never);
        await session.LoadAsync();
        await session.OpenAsync();
        await Until(() => session.TranslationState(session.Read?.SoFar) == "failed");
        await session.RefreshAsync();
        Assert.Equal(1, posts);
        Assert.Equal("Se van.", session.Read?.SoFar?.Events?[0].Text);

        session.Close();
        await session.OpenAsync();
        await Until(() => session.TranslationState(session.Read?.SoFar) == "ready");
        Assert.Equal(2, posts);
        Assert.Equal("They leave.", session.Read?.SoFar?.Events?[0].Text);
    });

    [Fact]
    public Task AReadyRecapInAnotherLanguageIsTranslatedOnceAndTheOriginalCanBeRead() => OnOneThread(async () =>
    {
        using var server = new Server();
        server.Answer = request => request.Path.StartsWith("/api/v2/capabilities", StringComparison.Ordinal) ? Server.Json(Capability)
            : request.Method == "POST" ? Server.Problem(HttpStatusCode.Conflict)
            : request.Path.Contains("original=true") ? Server.Json(Movie("""{"state":"ready","events":[{"text":"Se van."}],"language":"es"}"""))
            : Server.Json(Movie("""{"state":"ready","events":[{"text":"They leave."}],"language":"es","translation":{"state":"not_started","language":"en"}}"""));
        using var session = server.Session("movie", isMovie: true, delay: Server.Never);
        await session.LoadAsync();
        Assert.DoesNotContain(server.Sent, request => request.Method == "POST");

        await session.OpenAsync();
        session.Close();
        await session.OpenAsync();
        await session.SetOriginalAsync(true);

        var post = Assert.Single(server.Sent, request => request.Method == "POST");
        AssertBody(post.Body, ("kind", "so_far"), ("app_language", "en"));
        Assert.Equal("Se van.", session.Original?.SoFar?.Events?[0].Text);
        Assert.Equal("They leave.", session.Read?.SoFar?.Events?[0].Text);
    });

    [Fact]
    public Task OriginalFollowsNewSectionsAndRewindsWithoutFlashingOnUnchangedReads() => OnOneThread(async () =>
    {
        using var server = new Server();
        var resume = 3000;
        var through = 3000;
        var state = "preparing";
        server.Answer = request =>
        {
            if (request.Path.StartsWith("/api/v2/capabilities", StringComparison.Ordinal)) return Server.Json(Capability);
            if (request.Path.Contains("/earlier?")) return Server.Json("""{"items":[]}""");
            var original = request.Path.Contains("original=true");
            return Server.Json(JsonSerializer.Serialize(new
            {
                target = new { content_id = "episode", file_id = "30", resume_seconds = resume },
                previously = new { state },
                so_far = new
                {
                    state = "ready", language = "es", up_to_seconds = original ? through : resume,
                    translation = original ? null : new { state = "ready", language = "en" },
                    events = new[] { new { text = original ? "Original " + through : "Translated" } },
                },
            }));
        };
        using var session = server.Session("series", false, delay: Server.Never);
        await session.LoadAsync();
        await session.OpenAsync();
        await session.SetOriginalAsync(true);
        var first = session.Original;
        Assert.Equal("preparing", first?.Previously?.State);
        var flashed = false;
        var spoiled = false;
        session.Changed += () =>
        {
            flashed |= state == "preparing" && session.Original != first;
            spoiled |= session.Read?.Target?.ResumeSeconds == 600 && session.Original?.SoFar?.UpToSeconds == 3000;
        };
        await session.RefreshAsync();
        Assert.False(flashed);
        Assert.Same(first, session.Original);
        state = "ready";
        await session.RefreshAsync();
        Assert.Equal("ready", session.Original?.Previously?.State);
        resume = through = 600;
        await session.RefreshAsync();
        Assert.Equal("Original 600", session.Original?.SoFar?.Events?[0].Text);
        session.Close();
        resume = 300;
        through = 3000;
        await session.RefreshAsync();
        await session.OpenAsync();
        Assert.Null(session.Original);
        Assert.True(session.OriginalFailed);
        Assert.False(spoiled);
    });

    [Fact]
    public Task LateOriginalCannotReplaceTheNextEpisode() => OnOneThread(async () =>
    {
        using var server = new Server();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = true;
        Sent? delayed = null;
        server.BeforeAnswer = request =>
        {
            if (!first || !request.Path.Contains("original=true")) return Task.CompletedTask;
            delayed = request;
            return held.Task;
        };
        server.Answer = request => request.Path.StartsWith("/api/v2/capabilities", StringComparison.Ordinal) ? Server.Json(Capability)
            : Server.Json(JsonSerializer.Serialize(new
            {
                target = new { content_id = first || ReferenceEquals(request, delayed) ? "old" : "new", file_id = "5" },
                so_far = new { state = "ready" },
            }));
        using var session = server.Session("series", false);
        await session.LoadAsync();
        await session.OpenAsync();
        var pending = session.SetOriginalAsync(true);
        await Until(() => delayed != null);
        first = false;
        await session.RefreshAsync();
        held.SetResult();
        await pending;
        Assert.Equal("new", session.Original?.Target?.ContentId);
    });

    [Fact]
    public Task EpisodeMetadataIsRevalidatedOnRefreshAndRevisitAndScopedByLanguage() => OnOneThread(async () =>
    {
        using var server = new Server();
        var api = new TitleRecapApi(server.Client);
        var context = server.Client.CaptureContext();
        server.Answer = request => request.Path.StartsWith("/api/v2/capabilities", StringComparison.Ordinal) ? Server.Json(Capability)
            : Server.Json("""{"target":{"content_id":"ep","file_id":"5"},"so_far":{"state":"ready"}}""");
        var number = 1;
        Task<TitleRecapPlayEpisode?> Resolve(string id, CancellationToken ct)
            => Task.FromResult<TitleRecapPlayEpisode?>(new("S01E0" + number, 1, number, id));
        using (var first = new TitleRecapSession(api, context, "series", false, "en", Resolve))
        {
            await first.LoadAsync();
            Assert.Equal("S01E01", first.Episode?.Code);
            number = 2;
            await first.RefreshAsync();
            Assert.Equal("S01E02", first.Episode?.Code);
        }
        using var revisit = new TitleRecapSession(api, context, "series", false, "en", Resolve);
        Assert.Equal("S01E02", revisit.Episode?.Code);
        number = 3;
        await revisit.LoadAsync();
        Assert.Equal("S01E03", revisit.Episode?.Code);
        using var other = new TitleRecapSession(api, context, "series", false, "de", Resolve);
        Assert.Null(other.Read);
        await other.LoadAsync();
        Assert.Contains("app_language=de", server.Sent.Last().Path);
    });

    [Fact]
    public Task DisabledCapabilityCannotBeRestoredByALateRead() => OnOneThread(async () =>
    {
        using var server = new Server();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var now = DateTimeOffset.UnixEpoch;
        var api = new TitleRecapApi(server.Client, now: () => now);
        var enabled = true;
        server.Answer = request => request.Path.StartsWith("/api/v2/capabilities", StringComparison.Ordinal)
            ? Server.Json(enabled ? Capability : """{"state":"disabled"}""") : Server.Json(Movie("""{"state":"ready"}"""));
        using var session = new TitleRecapSession(api, server.Client.CaptureContext(), "movie", true, "en");
        await session.LoadAsync();
        await session.OpenAsync();
        server.BeforeAnswer = request => request.Path.Contains("/companion?") ? held.Task : Task.CompletedTask;
        var pending = session.RefreshAsync();
        await Until(() => server.Sent.Count == 3);
        enabled = false;
        now += TimeSpan.FromMinutes(2);
        await session.RefreshAsync();
        Assert.Null(session.Read);
        held.SetResult();
        await pending;
        Assert.Null(session.Read);
    });

    [Fact]
    public Task LastSeasonIsReadOnlyOnceOpenedAndEpisodesOnceReady() => OnOneThread(async () =>
    {
        using var server = new Server();
        server.Answer = request => request.Path.StartsWith("/api/v2/capabilities", StringComparison.Ordinal) ? Server.Json(Capability)
            : request.Path.Contains("/earlier?") ? Server.Json("""{"items":[{"episode":{"id":"e1","season":2,"number":1},"events":[{"text":"x"}],"translation":{"state":"not_started","language":"en"}}]}""")
            : request.Method == "POST" ? Server.Json("""{"state":"ready"}""")
            : Server.Json("""
                {"target":{"content_id":"episode-2","file_id":"22","resume_seconds":0,"catch_up_suggested":false},
                 "previously":{"state":"ready","bullets":[{"text":"A."}]},"last_season":{"state":"ready","range":{"season":1,"first_episode":1,"last_episode":8}}}
                """);
        using var session = server.Session("series", isMovie: false, delay: Server.Never);
        await session.LoadAsync();
        Assert.DoesNotContain(server.Sent, request => request.Path.Contains("/earlier") || request.Path.Contains("open="));

        await session.OpenAsync();
        await Until(() => session.Earlier.Count == 1);
        await session.SetLastSeasonOpenAsync(true);
        Assert.True(session.LastSeasonLoaded);
        Assert.Contains(server.Sent, request => request.Path.EndsWith("&open=last_season", StringComparison.Ordinal));
        Assert.Contains(server.Sent, request => request.Path == "/api/v2/watch/series/companion/earlier?file_id=22&recapped=true&app_language=en");

        await session.OpenEpisodeAsync(session.Earlier[0]);
        await session.OpenEpisodeAsync(session.Earlier[0]);
        var post = Assert.Single(server.Sent, request => request.Method == "POST");
        AssertBody(post.Body, ("kind", "episode"), ("app_language", "en"), ("file_id", "22"), ("episode_id", "e1"));
    });

    [Fact]
    public Task EpisodeTranslationRefusalKeepsTheOriginalAndStopsPolling() => OnOneThread(async () =>
    {
        using var server = new Server();
        var earlier = 0;
        server.Answer = request => request.Path.StartsWith("/api/v2/capabilities", StringComparison.Ordinal) ? Server.Json(Capability)
            : request.Method == "POST" ? Server.Problem(HttpStatusCode.Conflict)
            : request.Path.Contains("/earlier?") ? ++earlier == 1 ? Server.Json("""
                {"items":[{"episode":{"id":"e1"},"synopsis":"One","translation":{"state":"not_started"}},
                          {"episode":{"id":"e2"},"synopsis":"Two","translation":{"state":"preparing"}}]}
                """) : Server.Problem(HttpStatusCode.Forbidden)
            : Server.Json("""{"target":{"content_id":"e3","file_id":"4"},"previously":{"state":"ready"}}""");
        var tick = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waits = 0;
        using var session = server.Session("series", false, delay: (_, token) => ++waits == 1 ? tick.Task : Server.Never(default, token));
        await session.LoadAsync();
        await session.OpenAsync();
        await Until(() => waits == 1);
        await session.OpenEpisodeAsync(session.Earlier[0]);
        Assert.Equal("failed", session.EpisodeTranslationState(session.Earlier[0]));
        Assert.Equal("preparing", session.EpisodeTranslationState(session.Earlier[1]));
        tick.SetResult();
        await Until(() => session.EpisodeTranslationState(session.Earlier[1]) == "failed");
        Assert.Equal("Two", session.Earlier[1].Synopsis);
        Assert.Equal(2, earlier);
        Assert.Equal(1, waits);
    });

    [Theory]
    [InlineData(404, false)]
    [InlineData(503, false)]
    [InlineData(404, true)]
    [InlineData(503, true)]
    public Task AFailedOutstandingReadStillLoadsTheLatestVersion(int status, bool initial) => OnOneThread(async () =>
    {
        using var server = new Server();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Answer = request => request.Path.StartsWith("/api/v2/capabilities", StringComparison.Ordinal) ? Server.Json(Capability)
            : request.Path.Contains("file_id=50") ? Server.Json(Movie("""{"state":"ready"}""", "50"))
            : initial || request.Path.Contains("file_id=99") ? Server.Problem((HttpStatusCode)status) : Server.Json(Movie("""{"state":"ready"}"""));
        using var session = server.Session("movie", true);
        if (!initial) await session.LoadAsync();
        server.BeforeAnswer = request => request.Path.Contains("/companion?") ? held.Task : Task.CompletedTask;
        var pending = initial ? session.LoadAsync() : session.SelectFileAsync(99);
        await Until(() => server.Sent.Any(request => request.Path.Contains(initial ? "/companion?" : "file_id=99")));
        Assert.False(session.Available);
        await session.SelectFileAsync(50);
        held.SetResult();
        await pending;
        Assert.Equal("50", session.Read?.Target?.FileId);
        Assert.Single(server.Sent, request => request.Path.Contains("file_id=50"));
    });

    [Fact]
    public Task ATransientVersionFailureCannotOfferThePreviousEdition() => OnOneThread(async () =>
    {
        using var server = new Server();
        var fail = true;
        server.Answer = request => request.Path.StartsWith("/api/v2/capabilities", StringComparison.Ordinal) ? Server.Json(Capability)
            : !request.Path.Contains("file_id=40") ? Server.Json(Movie("""{"state":"ready"}"""))
            : fail ? Server.Problem(HttpStatusCode.ServiceUnavailable) : Server.Json(Movie("""{"state":"ready"}""", "40"));
        using var session = server.Session("movie", true);
        await session.LoadAsync();
        await session.SelectFileAsync(40);
        Assert.Null(session.Read);
        fail = false;
        await session.SelectFileAsync(40);
        Assert.Equal("40", session.Read?.Target?.FileId);
    });

    [Fact]
    public Task AnotherVersionIsReadForItsOwnFileAndARefusedOneOffersNothing() => OnOneThread(async () =>
    {
        using var server = new Server();
        server.Answer = request => request.Path.StartsWith("/api/v2/capabilities", StringComparison.Ordinal) ? Server.Json(Capability)
            : request.Path.Contains("file_id=99") ? Server.Problem(HttpStatusCode.NotFound)
            : Server.Json(Movie("""{"state":"ready","events":[{"text":"x"}]}""", request.Path.Contains("file_id=40") ? "40" : "30"));
        using var session = server.Session("movie", isMovie: true, delay: Server.Never);
        await session.LoadAsync();
        var reads = server.Sent.Count;

        await session.SelectFileAsync(30);
        Assert.Equal(reads, server.Sent.Count);
        await session.SelectFileAsync(40);
        Assert.Equal("40", session.Read?.Target?.FileId);
        await session.SelectFileAsync(99);

        Assert.False(session.Available);
    });

    [Fact]
    public Task ARevisitShowsTheLastAnswerBeforeReadingAgainAndOffForgetsIt() => OnOneThread(async () =>
    {
        using var server = new Server();
        var state = Capability;
        server.Answer = request => request.Path.StartsWith("/api/v2/capabilities", StringComparison.Ordinal) ? Server.Json(state)
            : Server.Json(Movie("""{"state":"ready","events":[{"text":"x"}]}"""));
        var now = DateTimeOffset.UnixEpoch;
        var api = new TitleRecapApi(server.Client, now: () => now);
        var context = server.Client.CaptureContext();
        using (var first = new TitleRecapSession(api, context, "movie", true, "en")) await first.LoadAsync();

        state = """{"state":"disabled","recaps":false}""";
        now += TimeSpan.FromMinutes(2);
        using var second = new TitleRecapSession(api, context, "movie", true, "en");
        Assert.True(second.Available);
        await second.LoadAsync();

        Assert.False(second.Available);
        Assert.Null(api.Recall(context, "movie"));
    });

    private static TitleRecapRead Read(double resume, bool suggested = false) => new()
    {
        Target = new() { ContentId = "target", FileId = "5", ResumeSeconds = resume, CatchUpSuggested = suggested },
        SoFar = new() { State = "ready" },
    };

    private static TitleRecapEpisode Episode(string id, int number, string? title = null) => new() { Id = id, Season = 1, Number = number, Title = title };

    private static string Movie(string soFar, string file = "30")
        => "{\"target\":{\"content_id\":\"movie\",\"file_id\":\"" + file + "\",\"resume_seconds\":600,\"catch_up_suggested\":true},"
           + "\"previously\":{\"state\":\"empty\",\"reason\":\"not_an_episode\"},\"last_season\":{\"state\":\"empty\"},\"so_far\":" + soFar + "}";

    private static void AssertBody(string body, params (string Name, string Value)[] members)
    {
        var root = JsonDocument.Parse(body).RootElement;
        Assert.Equal(members.Select(member => member.Name).Order(), root.EnumerateObject().Select(member => member.Name).Order());
        foreach (var (name, value) in members) Assert.Equal(value, root.GetProperty(name).GetString());
    }

    private static async Task Until(Func<bool> ready)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!ready() && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.True(ready());
    }

    // The session belongs to one thread, as it does on a page: its continuations are queued to it.
    private static Task OnOneThread(Func<Task> test)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var pump = new Pump();
            SynchronizationContext.SetSynchronizationContext(pump);
            var task = test();
            _ = task.ContinueWith(_ => pump.Stop(), TaskScheduler.Default);
            pump.Run();
            if (task.IsFaulted) done.SetException(task.Exception!.InnerExceptions);
            else done.SetResult();
        }) { IsBackground = true };
        thread.Start();
        return done.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private sealed class Pump : SynchronizationContext
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = [];
        public override void Post(SendOrPostCallback d, object? state)
        {
            try { _queue.Add((d, state)); }
            catch (InvalidOperationException) { }
        }
        public void Run() { foreach (var (callback, state) in _queue.GetConsumingEnumerable()) callback(state); }
        public void Stop() => _queue.CompleteAdding();
    }

    private sealed record Sent(string Method, string Path, string Body, string? ETag);

    private sealed class Server : HttpMessageHandler
    {
        private readonly HttpClient _http;

        public Server()
        {
            _http = new HttpClient(this);
            Client = new SiloApiClient(_http);
            Client.SetBaseUrl("https://recap.invalid");
            Client.SetProfile("me");
        }

        public SiloApiClient Client { get; }
        public List<Sent> Sent { get; } = [];
        public Func<Sent, HttpResponseMessage> Answer { get; set; } = _ => Json("{}");
        public Func<Sent, Task>? BeforeAnswer { get; set; }

        public static Task Never(TimeSpan wait, CancellationToken ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct);

        public TitleRecapSession Session(string contentId, bool isMovie,
            Func<string, CancellationToken, Task<TitleRecapPlayEpisode?>>? episode = null,
            Func<TimeSpan, CancellationToken, Task>? delay = null)
            => new(new TitleRecapApi(Client), Client.CaptureContext(), contentId, isMovie, "en", episode, delay);

        public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK, string? etag = null)
        {
            var response = new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            if (etag != null) response.Headers.TryAddWithoutValidation("ETag", etag);
            return response;
        }

        public static HttpResponseMessage Problem(HttpStatusCode status, int? retryAfter = null)
        {
            var response = Json("{\"status\":" + (int)status + ",\"title\":\"refused\",\"detail\":\"refused\"}", status);
            if (retryAfter is { } seconds) response.Headers.RetryAfter = new(TimeSpan.FromSeconds(seconds));
            return response;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            var sent = new Sent(request.Method.Method, request.RequestUri!.PathAndQuery, body,
                request.Headers.TryGetValues("If-None-Match", out var tags) ? tags.First() : null);
            lock (Sent) Sent.Add(sent);
            if (BeforeAnswer != null) await BeforeAnswer(sent);
            return Answer(sent);
        }
    }
}
