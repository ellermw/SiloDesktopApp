using System.Net;
using System.Text;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Playback;

namespace SiloPlayer.Tests;

public sealed class WatchCompanionApiTests : IDisposable
{
    private const string Item = "episode:s02 e06/x";
    private const string Escaped = "/api/v2/watch/episode%3As02%20e06%2Fx";
    private readonly Handler _handler = new();
    private readonly HttpClient _http;
    private readonly SiloApiClient _client;
    private readonly WatchCompanionApi _api;

    public WatchCompanionApiTests()
    {
        _http = new(_handler);
        _client = new(_http);
        _client.SetBaseUrl("https://example.test");
        _client.SetAccessToken("fixture");
        _client.SetProfile("profile-1");
        _api = new(_client);
    }

    public void Dispose() => _http.Dispose();

    private ApiIdentityContext Owner => _client.CaptureIdentityContext();

    [Fact]
    public async Task TheCapabilityIsReadForTheProfileAndAMissingAskIsNone()
    {
        _handler.Body = """{"state":"available","allowed":true,"just_said":true,"recaps":true,"text_provider":"set","revision":"r1"}""";
        var capability = await _api.GetCapabilityAsync(Owner, default);
        Assert.True(capability.IsAvailable);
        Assert.True(capability.Recaps);
        Assert.Null(capability.Ask);
        Assert.Equal(("GET", "/api/v2/capabilities/watch-companion", "profile-1"), (_handler.Method, _handler.Target, _handler.Profile));
    }

    [Theory]
    [InlineData(404)]
    [InlineData(405)]
    [InlineData(501)]
    public async Task AServerWithoutTheDocumentDoesNotOfferTheCompanion(int status)
    {
        (_handler.Status, _handler.Body) = ((HttpStatusCode)status, "<html>not here</html>");
        var capability = await _api.GetCapabilityAsync(Owner, default);
        Assert.Equal((WatchCompanionCapability.UnsupportedState, false), (capability.State, capability.IsAvailable));
    }

    [Fact]
    public async Task ACapabilityThatCannotBeReadIsNotAnAnswer()
    {
        _handler.Status = HttpStatusCode.ServiceUnavailable;
        await Assert.ThrowsAsync<ApiException>(() => _api.GetCapabilityAsync(Owner, default));
    }

    [Theory]
    [InlineData("pt-BR", "?file_id=48213&at=862&language=pt-BR")]
    [InlineData(null, "?file_id=48213&at=862")]
    public async Task LinesAreReadForAWholeSecondAndTheActiveSubtitleLanguage(string? language, string query)
    {
        _handler.Body = """{"state":"ready","fallback":true,"language":"en","lines":[{"text":"Cast off!","start_seconds":860.25,"end_seconds":861.5}]}""";
        var lines = await _api.GetDialogueLinesAsync(Owner, Item, 48213, 862, language, default);
        Assert.Equal(Escaped + "/dialogue/lines" + query, _handler.Target);
        Assert.Equal((true, "en", "Cast off!", 860.25), (lines.Fallback, lines.Language, lines.Lines[0].Text, lines.Lines[0].StartSeconds));
    }

    [Fact]
    public async Task SectionsAreReadForTheFileAndOnlyNameWhatIsAskedFor()
    {
        _handler.Body = """
            {"chip_hidden":false,"earlier_available":true,
             "previously":{"state":"ready","language":"fr","translation":{"state":"ready","language":"en"},
               "bullets":[{"text":"Mara found it.","episode":{"id":"e5","season":2,"number":5},"line":{"text":"Here.","start_seconds":90.5}},{"text":"A storm came."}]},
             "last_season":{"state":"ready","range":{"season":1,"first_episode":8,"last_episode":10}},
             "so_far":{"state":"not_started","up_to_seconds":1050,"exact":false,"events":[{"text":"They left.","line":{"text":"Go.","start_seconds":250}}]}}
            """;
        var sections = await _api.GetSectionsAsync(Owner, new(Item, 48213, "en"), default);
        Assert.Equal(Escaped + "/companion?file_id=48213&app_language=en", _handler.Target);
        Assert.True(sections.EarlierAvailable);
        Assert.Equal((5, 90.5), (sections.Previously.Bullets![0].Episode!.Number, sections.Previously.Bullets[0].Line!.StartSeconds));
        Assert.Null(sections.Previously.Bullets[1].Line);
        Assert.Equal(("fr", "ready", "en"), (sections.Previously.Language, sections.Previously.Translation!.State, sections.Previously.Translation.Language));
        Assert.Equal(3, sections.LastSeason.Range!.EpisodeCount);
        Assert.Equal((1050d, false, 250d), (sections.SoFar!.UpToSeconds, sections.SoFar.Exact, sections.SoFar.Events![0].Line!.StartSeconds));

        await _api.GetSectionsAsync(Owner, new(Item, 48213, "pt-BR", OpenLastSeason: true, Original: true, AtSeconds: 1213), default);
        Assert.Equal(Escaped + "/companion?file_id=48213&open=last_season&at=1213&app_language=pt-BR&original=true", _handler.Target);
    }

    [Theory]
    [InlineData(200)]
    [InlineData(202)]
    public async Task ARecapRequestNamesTheFileTheKindAndTheAttempt(int status)
    {
        (_handler.Status, _handler.Body) = ((HttpStatusCode)status, """{"state":"preparing"}""");
        var section = await _api.RequestRecapAsync(Owner, new(Item, 48213, WatchRecapRequest.Previously, "attempt-1", "en"), default);
        Assert.Equal("preparing", section.State);
        Assert.Equal(("POST", Escaped + "/companion/recaps"), (_handler.Method, _handler.Target));
        Assert.Equal("""{"file_id":"48213","kind":"previously","playback_attempt_id":"attempt-1","app_language":"en"}""", _handler.Sent);

        await _api.RequestRecapAsync(Owner, new(Item, 48213, WatchRecapRequest.SoFar, "attempt-1", "en", 1213), default);
        Assert.Equal("""{"file_id":"48213","kind":"so_far","playback_attempt_id":"attempt-1","app_language":"en","at_seconds":1213}""", _handler.Sent);
    }

    [Fact]
    public async Task EarlierEpisodesPageWithTheServersCursor()
    {
        _handler.Body = """
            {"items":[{"episode":{"id":"e2","season":1,"number":2},"events":[{"text":"They split."}]},
                      {"episode":{"id":"e1","season":1,"number":1},"synopsis":"The crew meets."},
                      {"episode":{"id":"e0","season":1,"number":0}}],
             "page":{"has_more":true,"next_cursor":"c/1"}}
            """;
        var page = await _api.GetEarlierAsync(Owner, Item, 48213, null, default);
        Assert.Equal(Escaped + "/companion/earlier?file_id=48213", _handler.Target);
        Assert.Equal(["They split.", "The crew meets."], page.Items.SelectMany(item => item.ToBullets()).Select(row => row.Text));
        await _api.GetEarlierAsync(Owner, Item, 48213, page.Page!.NextCursor, default);
        Assert.Equal(Escaped + "/companion/earlier?file_id=48213&cursor=c%2F1", _handler.Target);
    }

    [Fact]
    public async Task AQuestionCarriesEveryRequiredMember()
    {
        _handler.Body = """
            {"state":"ready","retry_after_seconds":null,"answer":"Because [1].",
             "sources":[{"n":1,"file_id":"48200","content_id":"episode:s02e03","season":2,"episode":3,"start_seconds":90,"text":"We knew."}],
             "coverage":{"episodes_total":5,"episodes_read":3,"partial":true,"playing_subtitles":"none"}}
            """;
        var answer = await _api.AskAsync(Owner, new(Item, 48213, "attempt-1", 30.4, "Why did Oren lie?"), default);
        Assert.Equal(("POST", Escaped + "/companion/ask"), (_handler.Method, _handler.Target));
        using var sent = JsonDocument.Parse(_handler.Sent!);
        Assert.Equal(["file_id", "playback_attempt_id", "at_seconds", "question"], sent.RootElement.EnumerateObject().Select(member => member.Name));
        Assert.Equal(("48213", "attempt-1", 30.4, "Why did Oren lie?"), (sent.RootElement.GetProperty("file_id").GetString(),
            sent.RootElement.GetProperty("playback_attempt_id").GetString(), sent.RootElement.GetProperty("at_seconds").GetDouble(),
            sent.RootElement.GetProperty("question").GetString()));
        Assert.Equal(("48200", 3, null), (answer.Sources[0].FileId, answer.Sources[0].Episode, answer.Sources[0].Part));
        Assert.Equal((true, "none", null), (answer.Coverage.Partial, answer.Coverage.PlayingSubtitles, answer.RetryAfterSeconds));

        _handler.Body = """
            {"state":"preparing","retry_after_seconds":3,"answer":null,"sources":[],"coverage":{"episodes_total":0,"episodes_read":0,"partial":false,"playing_subtitles":"preparing"}}
            """;
        answer = await _api.AskAsync(Owner, new(Item, 48213, "attempt-1", 30, "Why?"), default);
        Assert.Equal(("preparing", 3d, null), (answer.State, answer.RetryAfterSeconds, answer.Answer));
    }

    [Theory]
    [InlineData(409, null, false)]
    [InlineData(422, null, false)]
    [InlineData(404, null, false)]
    [InlineData(429, 12, true)]
    [InlineData(503, 30, true)]
    [InlineData(500, null, true)]
    public async Task ARefusalSaysWhetherAndWhenToTryAgain(int status, int? wait, bool transient)
    {
        (_handler.Status, _handler.RetryAfter) = ((HttpStatusCode)status, wait);
        var before = _handler.Requests;
        var error = await Assert.ThrowsAsync<ApiException>(() => _api.AskAsync(Owner, new(Item, 48213, "attempt-1", 30, "Why?"), default));
        Assert.Equal((status, transient), (error.StatusCode, WatchCompanionErrors.IsTransient(error)));
        Assert.Equal(TimeSpan.FromSeconds(wait ?? 2), WatchCompanionErrors.RetryDelay(error, 1));
        Assert.Equal(before + 1, _handler.Requests);
    }

    [Fact]
    public void OnlyALostConnectionOrTheClientsOwnTimeoutPassesWithoutAStatus()
    {
        Assert.True(WatchCompanionErrors.IsTransient(new HttpRequestException()));
        Assert.True(WatchCompanionErrors.IsTransient(new TaskCanceledException("slow", new TimeoutException())));
        Assert.False(WatchCompanionErrors.IsTransient(new OperationCanceledException()));
        Assert.False(WatchCompanionErrors.IsTransient(new JsonException()));
        Assert.Equal(TimeSpan.FromSeconds(30), WatchCompanionErrors.RetryDelay(new HttpRequestException(), 9));
    }

    [Fact]
    public async Task ARequestOfAnotherProfileIsNeverSent()
    {
        var owner = Owner;
        _client.SetProfile("profile-2");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _api.RequestRecapAsync(owner, new(Item, 1, WatchRecapRequest.Previously, "attempt-1", "en"), default));
        Assert.Equal(0, _handler.Requests);
    }

    private sealed class Handler : HttpMessageHandler
    {
        public HttpStatusCode Status = HttpStatusCode.OK;
        public string Body = "{}";
        public int? RetryAfter;
        public int Requests;
        public string? Method, Target, Profile, Sent;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            Method = request.Method.Method;
            Target = request.RequestUri!.PathAndQuery;
            Profile = request.Headers.TryGetValues("X-Profile-Id", out var values) ? values.Single() : null;
            Sent = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            var response = new HttpResponseMessage(Status) { Content = new StringContent(Body, Encoding.UTF8, "application/json") };
            if (RetryAfter is { } seconds) response.Headers.RetryAfter = new(TimeSpan.FromSeconds(seconds));
            return response;
        }
    }
}
