using System.Net;
using System.Text;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

/// <summary>Official <c>useTrackChoicePersistence</c>: a failed audio preference save is reported to the profile that made the pick.</summary>
public sealed class AudioPreferenceSaveTests
{
    [Fact]
    public async Task ASavedPickSaysNothing()
    {
        var (message, failures) = await SaveAsync(HttpStatusCode.NoContent);

        Assert.Null(message);
        Assert.Empty(failures);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{\"type\":\"about:blank\",\"status\":502}")]
    public async Task AFailureWithoutWordsForTheViewerSaysThePreferenceWasNotSaved(string? body)
    {
        var (message, failures) = await SaveAsync(HttpStatusCode.BadGateway, body);

        Assert.Equal("Failed to save audio preference", message);
        Assert.Single(failures);
    }

    [Fact]
    public async Task AServersOwnProblemTextIsShown()
    {
        var (message, _) = await SaveAsync(HttpStatusCode.UnprocessableEntity,
            """{"type":"validation_failed","title":"Invalid","status":422,"detail":"Audio preferences are locked."}""");

        Assert.Equal("Audio preferences are locked.", message);
    }

    [Fact]
    public async Task ARequestThatTimesOutIsReportedToo()
    {
        var (message, _) = await SaveAsync(HttpStatusCode.NoContent, timeout: true);

        Assert.Equal("Failed to save audio preference", message);
    }

    [Theory]
    [InlineData(HttpStatusCode.NoContent)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task AWriteTheProfileChangeDroppedSaysNothing(HttpStatusCode status)
    {
        var (message, failures) = await SaveAsync(status, switchProfile: true);

        Assert.Null(message);
        Assert.Single(failures);
    }

    [Theory]
    [InlineData(true, HttpStatusCode.BadGateway)]
    [InlineData(true, HttpStatusCode.NoContent)]
    [InlineData(false, HttpStatusCode.BadGateway)]
    [InlineData(false, HttpStatusCode.NoContent)]
    public async Task SameProfileRefreshDuringTheWriteReportsOnlyRealFailures(bool transportCatchUp, HttpStatusCode status)
    {
        var refreshed = false;
        var (message, failures) = await SaveAsync(status, duringSend: client =>
            refreshed = client.TryInvalidateAccessContext(client.CaptureContext(), out _, transportCatchUp));

        Assert.True(refreshed);
        if (status == HttpStatusCode.NoContent)
        {
            Assert.Null(message);
            Assert.Empty(failures);
        }
        else
        {
            Assert.Equal("Failed to save audio preference", message);
            Assert.Equal((int)status, Assert.IsType<ApiException>(Assert.Single(failures)).StatusCode);
        }
    }

    [Fact]
    public void TheInPlayerPickReportsThroughTheSharedRule()
    {
        var source = File.ReadAllText(Path.Combine(TestRepository.Root, "src", "SiloPlayer", "Services", "PlayerService.cs"));

        Assert.Contains("await AudioPreferenceSave.RunAsync(", source, StringComparison.Ordinal);
        Assert.Contains("Error(notice, isCurrent: OwnerIsCurrent)", source, StringComparison.Ordinal);
    }

    private static async Task<(string? Message, List<Exception> Failures)> SaveAsync(HttpStatusCode status, string? body = null,
        bool switchProfile = false, bool timeout = false, Action<SiloApiClient>? duringSend = null)
    {
        SiloApiClient? client = null;
        using var http = new HttpClient(new Handler(() =>
        {
            duringSend?.Invoke(client!);
            if (switchProfile) client!.SetProfile("another-profile");
            if (timeout) throw new TaskCanceledException("The request timed out.", new TimeoutException());
            var response = new HttpResponseMessage(status);
            if (body != null) response.Content = new StringContent(body, Encoding.UTF8, "application/problem+json");
            return response;
        }));
        client = new SiloApiClient(http);
        client.SetBaseUrl("https://audio-preference.invalid");
        client.SetProfile("picking-profile");
        var owner = client.CaptureIdentityContext();
        var catalog = new CatalogApi(client);
        var failures = new List<Exception>();

        var message = await AudioPreferenceSave.RunAsync(
            () => catalog.SetAudioPrefsAsync(owner, "series-1", new AudioPreference { AudioTrackIndex = 1, AudioLanguage = "fr" }),
            () => client.IsCurrentIdentityContext(owner),
            failures.Add);
        return (message, failures);
    }

    private sealed class Handler(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond());
    }
}
