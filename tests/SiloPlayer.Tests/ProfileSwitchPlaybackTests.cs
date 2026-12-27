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
        var ended = new TaskCompletionSource<bool>();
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

        ended.SetResult(true);
        await choosing;
        Assert.Equal("second", kit.Auth.SelectedProfileId);
        Assert.False(kit.Client.IsCurrentIdentityContext(before));
        Assert.True(kit.Model.CanUseProfileCards);
        Assert.Equal(1, selected);
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task AChoiceTheViewerLeftWhilePlaybackEndedIsDropped(bool signedOut)
    {
        using var kit = new Kit();
        var ended = new TaskCompletionSource<bool>();
        kit.Model.BeforeProfileSwitch = _ => ended.Task;
        kit.Model.ProfileSelected += () => Assert.Fail("A departed picker entered the app.");
        var choosing = kit.Model.SelectProfileCommand.ExecuteAsync(new Profile { Id = "second", Name = "Second" });
        if (signedOut) kit.Auth.SetTokens("another-access", "another-refresh", 86400);
        else kit.Model.CancelProfileLoad();
        ended.SetResult(true);
        await choosing;
        Assert.NotEqual("second", kit.Auth.SelectedProfileId);
        Assert.True(kit.Model.CanUseProfileCards);
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task IncompletePlaybackCloseKeepsTheCurrentProfile(bool managing)
    {
        using var kit = new Kit();
        var primary = new Profile { Id = "second", Name = "Second", IsPrimary = true };
        kit.Model.Profiles.Add(primary);
        var before = kit.Client.CaptureIdentityContext();
        string? asked = null;
        kit.Model.BeforeProfileSwitch = id => { asked = id; return Task.FromResult(false); };
        var navigated = false;
        kit.Model.ProfileSelected += () => navigated = true;
        kit.Model.ManageProfilesSelected += () => navigated = true;

        if (managing) await kit.Model.BeginManagementAsync(adding: false);
        else await kit.Model.SelectProfileCommand.ExecuteAsync(primary);

        Assert.Equal("second", asked);
        Assert.Equal("first", kit.Auth.SelectedProfileId);
        Assert.True(kit.Client.IsCurrentIdentityContext(before));
        Assert.False(navigated);
        Assert.True(kit.Model.CanUseProfileCards);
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
        // Without explicit continuity, even the same ID starts a new identity.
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
