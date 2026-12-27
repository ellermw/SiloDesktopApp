using System.Net;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public sealed class SharedAppearanceTests
{
    [Theory]
    [InlineData("#4f46e5", "#4F46E5", true)]
    [InlineData("#abc", "#AABBCC", false)]
    public async Task BrandingSetsPrimarySidebarAndFocusWithContrastingLabels(string accent, string expected, bool white)
    {
        using var f = new Fixture();
        f.Body = JsonSerializer.Serialize(new { accent_color = accent });
        var document = await f.State.RefreshAsync();
        Assert.Equal(accent, document?.AccentColor);
        Assert.Equal(expected, f.State.Colors["primary"]);
        // The focus ring is a mark: the accent lightened to 3:1 on Cinema Dark (official #5729); fills keep the stored accent.
        var marks = AccentMarks.Derive(accent)!;
        Assert.Equal(marks.Mark, f.State.Colors["ring"]);
        Assert.Equal(marks.Mark, f.State.Colors["primary-mark"]);
        Assert.Equal(marks.MarkHighContrast, f.State.Colors["primary-mark-high-contrast"]);
        Assert.True(AccentMarks.ContrastRatio(f.State.Colors["ring"], AccentMarks.LightestSurface) >= 3);
        // Text and icons in the accent take the 4.5:1 reading (official --primary-text).
        Assert.Equal(marks.Text, f.State.Colors["primary-text"]);
        Assert.Equal(marks.TextHighContrast, f.State.Colors["primary-text-high-contrast"]);
        Assert.True(AccentMarks.ContrastRatio(f.State.Colors["primary-text"], AccentMarks.LightestSurface) >= 4.5);
        Assert.Equal(expected, f.State.Colors["sidebar-primary"]);
        Assert.Equal(white, f.State.Colors.ContainsKey("primary-foreground"));
        if (white) Assert.Equal("#FFFFFF", f.State.Colors["primary-foreground"]);
        Assert.Equal(new[] { "GET /api/v2/theme/branding" }, f.Requests);
        Assert.False(f.HadAuthorization);
    }

    [Fact]
    public async Task RefreshFailureAndServerResetRemoveOldOverrides()
    {
        using var f = new Fixture();
        f.Body = Payload(new() { ["primary"] = "#112233" });
        await f.State.RefreshAsync();
        Assert.NotEmpty(f.State.Colors);
        f.Body = Payload(new());
        await f.State.RefreshAsync();
        Assert.Empty(f.State.Colors);
        f.Body = Payload(new() { ["primary"] = "#445566" });
        await f.State.RefreshAsync();
        f.Fail = true;
        await f.State.RefreshAsync();
        Assert.Empty(f.State.Colors);
    }

    [Fact]
    public async Task OlderRefreshCannotOverwriteNewerServerOrProfile()
    {
        using var f = new Fixture();
        var gate = new TaskCompletionSource<HttpResponseMessage>();
        f.Next = _ => gate.Task;
        var old = f.State.RefreshAsync();
        f.Client.SetBaseUrl("https://second.invalid");
        f.Next = null;
        f.Body = Payload(new() { ["primary"] = "#AABBCC" });
        await f.State.RefreshAsync();
        gate.SetResult(Response(Payload(new() { ["primary"] = "#112233" })));
        Assert.Null(await old);
        Assert.Equal("#AABBCC", f.State.Colors["primary"]);
        gate = new TaskCompletionSource<HttpResponseMessage>();
        f.Next = _ => gate.Task;
        var profileRead = f.State.RefreshAsync();
        f.Client.SetProfile("other-profile");
        gate.SetResult(Response(Payload(new() { ["primary"] = "#445566" })));
        Assert.Null(await profileRead);
        Assert.Empty(f.State.Colors);
    }

    [Fact]
    public async Task ResetInvalidatesInflightReadAndCancellationDoesNotRestoreOverrides()
    {
        using var f = new Fixture();
        f.Body = Payload(new() { ["primary"] = "#112233" });
        await f.State.RefreshAsync();
        var gate = new TaskCompletionSource<HttpResponseMessage>();
        f.Next = _ => gate.Task;
        var pending = f.State.RefreshAsync();
        f.State.Reset();
        gate.SetResult(Response(Payload(new() { ["primary"] = "#445566" })));
        await pending;
        Assert.Empty(f.State.Colors);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.State.RefreshAsync(cancelled.Token));
        Assert.Empty(f.State.Colors);
    }

    [Theory]
    [InlineData("#12345678")]
    [InlineData("#abcd")]
    [InlineData("red")]
    [InlineData("#ffffff; color:red")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{\"primary\":null,\"ring\":42,\"background\":\"#ffffff; color:red\"}")]
    public async Task InvalidTokensAndRawCssNeverBecomeNativeColors(string vars)
    {
        using var f = new Fixture();
        f.Body = JsonSerializer.Serialize(new { accent_color = vars, vars, raw_css = "body { color: #123456; } @import url(https://example.invalid)" });
        await f.State.RefreshAsync();
        Assert.Empty(f.State.Colors);
    }

    [Fact]
    public async Task SameContextRefreshAppliesOnceWithoutAnIntermediateBaseTheme()
    {
        using var f = new Fixture();
        f.Body = Payload(new() { ["primary"] = "#112233" });
        await f.State.RefreshAsync();
        var snapshots = new List<string>();
        f.State.Changed += () => snapshots.Add(f.State.Colors.GetValueOrDefault("primary", "BASE"));
        f.Body = Payload(new() { ["primary"] = "#445566" });
        await f.State.RefreshAsync();
        Assert.Equal(new[] { "#445566" }, snapshots);
    }
    [Fact]
    public async Task FocusRefreshUsesFreshResultButContextChangesBypassFreshness()
    {
        using var f = new Fixture();
        f.Body = Payload(new() { ["primary"] = "#112233" });
        await f.State.RefreshIfStaleAsync();
        f.Body = Payload(new() { ["primary"] = "#445566" });
        await f.State.RefreshIfStaleAsync();
        Assert.Single(f.Requests);
        Assert.Equal("#112233", f.State.Colors["primary"]);
        f.Client.SetProfile("new-profile");
        await f.State.RefreshIfStaleAsync();
        Assert.Equal(2, f.Requests.Count);
        Assert.Equal("#445566", f.State.Colors["primary"]);
    }
    private static string Payload(Dictionary<string, string> vars) => JsonSerializer.Serialize(new { accent_color = vars.GetValueOrDefault("primary") });
    private static HttpResponseMessage Response(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private sealed class Fixture : HttpMessageHandler
    {
        private readonly HttpClient _http;
        public SiloApiClient Client { get; }
        public SharedAppearanceState State { get; }
        public string Body = Payload(new());
        public bool Fail, HadAuthorization;
        public Func<HttpRequestMessage, Task<HttpResponseMessage>>? Next;
        public List<string> Requests { get; } = [];
        public Fixture()
        {
            _http = new HttpClient(this);
            Client = new SiloApiClient(_http);
            Client.SetBaseUrl("https://first.invalid");
            State = new SharedAppearanceState(new SettingsApi(Client));
        }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request.Method + " " + request.RequestUri!.PathAndQuery);
            HadAuthorization |= request.Headers.Authorization != null;
            return Next?.Invoke(request) ?? Task.FromResult(Fail ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : Response(Body));
        }
    }
}
