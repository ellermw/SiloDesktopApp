using System.Net;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Services;
using SiloPlayer.ViewModels;

namespace SiloPlayer.Tests;

/// <summary>Playback ends before the picker selects another profile, while its identity can still send (official #6608).</summary>
public sealed class ProfileSwitchPlaybackTests
{
    [Fact]
    public async Task AnotherProfileIsSelectedOnlyAfterPlaybackEnded()
    {
        using var kit = new Kit();
        var ended = new TaskCompletionSource<IDisposable?>();
        var asked = new List<string>();
        kit.Model.BeforeProfileSwitch = id => { asked.Add(id); return ended.Task; };
        var selected = 0;
        kit.Model.ProfileSelected += () => selected++;
        var before = kit.Client.CaptureIdentityContext();

        var choosing = kit.Model.SelectProfileCommand.ExecuteAsync(new Profile { Id = "second", Name = "Second" });
        Assert.Equal(["second"], asked);
        Assert.False(choosing.IsCompleted);
        Assert.True(kit.Client.IsCurrentIdentityContext(before));
        Assert.Equal("first", kit.Auth.SelectedProfileId);
        Assert.False(kit.Model.CanUseProfileCards);
        Assert.False(kit.Model.IsLoading); // The cards stay where they are: no skeleton takes their place.

        using var lease = new MemoryStream();
        var heldAtCommit = false;
        kit.Auth.ProfileChanged += () => heldAtCommit = lease.CanRead;
        ended.SetResult(lease);
        await choosing;
        Assert.True(heldAtCommit);
        Assert.False(lease.CanRead);
        Assert.Equal("second", kit.Auth.SelectedProfileId);
        Assert.False(kit.Client.IsCurrentIdentityContext(before));
        Assert.True(kit.Model.CanUseProfileCards);
        Assert.Equal(1, selected);
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task AChoiceTheViewerLeftWhilePlaybackEndedIsDropped(bool signedOut)
    {
        using var kit = new Kit();
        var ended = new TaskCompletionSource<IDisposable?>();
        kit.Model.BeforeProfileSwitch = _ => ended.Task;
        kit.Model.ProfileSelected += () => Assert.Fail("A departed picker entered the app.");
        var choosing = kit.Model.SelectProfileCommand.ExecuteAsync(new Profile { Id = "second", Name = "Second" });
        if (signedOut) kit.Auth.SetTokens("another-access", "another-refresh", 86400);
        else kit.Model.CancelProfileLoad();
        using var lease = new MemoryStream();
        ended.SetResult(lease);
        await choosing;
        Assert.False(lease.CanRead);
        Assert.NotEqual("second", kit.Auth.SelectedProfileId);
        Assert.True(kit.Model.CanUseProfileCards);
    }

    [Fact]
    public async Task FailedLocalCloseDoesNotTransferThePlayer()
    {
        using var kit = new Kit();
        kit.Model.BeforeProfileSwitch = _ => Task.FromException<IDisposable?>(new TimeoutException());
        kit.Model.ProfileSelected += () => Assert.Fail("The profile was selected before local close completed.");
        await kit.Model.SelectProfileCommand.ExecuteAsync(new Profile { Id = "second", Name = "Second" });
        Assert.Equal("first", kit.Auth.SelectedProfileId);
        Assert.True(kit.Model.CanUseProfileCards);
        Assert.NotNull(kit.Model.ErrorMessage);
    }

    [Fact]
    public async Task TheSameProfileChosenAgainKeepsItsPlaybackIdentity()
    {
        using var kit = new Kit();
        var before = kit.Client.CaptureIdentityContext();
        var selected = 0;
        kit.Model.ProfileSelected += () => selected++;
        await kit.Model.SelectProfileCommand.ExecuteAsync(new Profile { Id = "first", Name = "First" });
        Assert.True(kit.Client.IsCurrentIdentityContext(before));
        Assert.Equal(1, selected);
        // An explicit identity reset, unlike a metadata refresh, still retires playback.
        kit.Auth.SelectProfile("first");
        Assert.False(kit.Client.IsCurrentIdentityContext(before));
    }

    private sealed class Kit : IDisposable
    {
        private readonly HttpClient _http = new(new NoWire());
        private readonly string _folder = Path.Combine(Path.GetTempPath(), "ProfileSwitchPlaybackTests", Guid.NewGuid().ToString("N"));
        internal SiloApiClient Client { get; }
        internal AuthService Auth { get; }
        internal ProfileSelectViewModel Model { get; }
        internal Kit()
        {
            Client = new(_http);
            Client.SetBaseUrl("https://profile-switch.invalid");
            var api = new AuthApi(Client);
            Auth = new(Client, api);
            Auth.SetTokens("synthetic-access", "synthetic-refresh", 86400);
            Auth.SelectProfile("first");
            Model = new(api, new(Client), new(Client), Auth, new SettingsService(_folder));
        }
        public void Dispose()
        {
            Auth.Dispose(); _http.Dispose();
            try { Directory.Delete(_folder, true); } catch (IOException) { }
        }
    }

    private sealed class NoWire : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") });
    }
}
