using System.Net;
using System.Text;
using SiloPlayer.Core.Api;

namespace SiloPlayer.Tests;

public sealed class WatchTogetherCurrentParityTests
{
    [Fact]
    public async Task RoomSnapshot_DeserializesCurrentAdditiveMembers()
    {
        var handler = new DelegateHandler((request, _) =>
        {
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal("token", request.Headers.Authorization?.Parameter);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                {
                  "room": {
                    "room_id":"room-1",
                    "code":"ABCD1234",
                    "phase":"lobby",
                    "selection_mode":"vote",
                    "member_count":2,
                    "members":[
                      {"user_id":1,"profile_id":"p1","display_name":"Host","is_host":true,"is_self":true,"connected":true},
                      {"user_id":2,"profile_id":"p2","display_name":"Guest","is_host":false,"is_self":false,"connected":false}
                    ]
                  }
                }
                """, Encoding.UTF8, "application/json"),
            });
        });
        var client = new SiloApiClient(new HttpClient(handler));
        client.SetBaseUrl("https://example.test");
        client.SetAccessToken("token");

        var response = await new PlaybackApi(client).GetWatchTogetherRoomAsync("room-1", "room-token");

        Assert.Equal(2, response.Room.Members.Count);
        Assert.Equal("Host (you)", response.Room.Members[0].DisplayLabel);
        Assert.True(response.Room.Members[0].IsHost);
        Assert.False(response.Room.Members[1].Connected);
    }

    [Fact]
    public void NativeRoomPage_CoversCurrentRoomActionsAndDiscoveryLayout()
    {
        var xaml = File.ReadAllText(SourcePath("src", "SiloPlayer", "Views", "WatchTogetherRoomPage.xaml"));
        var code = File.ReadAllText(SourcePath("src", "SiloPlayer", "Views", "WatchTogetherRoomPage.xaml.cs"));

        Assert.Contains("MembersWrapPanel", xaml);
        Assert.Contains("LeaveButton_Click", xaml);
        Assert.Contains("EndButton_Click", xaml);
        Assert.Contains("CandidateBackdrop", xaml);
        Assert.Contains("UniformGridLayout MinItemWidth=\"145\"", xaml);
        Assert.Contains("HostSearchBox_TextChanged", xaml);
        Assert.Contains("End watch party?", code);
        Assert.Contains("inviteUri.ToString()", code);
        // Empty suggestions now use the WebUI key (actual-control coverage: reader-party-language native group).
        Assert.Contains("web.watchTogether.voting.noSuggestions", code);
        Assert.Contains("AutomationProperties.Name=\"Copy invite link\"", xaml);
        Assert.Contains("x:Name=\"TerminalStatePanel\"", xaml);
        Assert.Contains("This invite link is incomplete", code);
        Assert.Contains("The link is missing its access token", code);
        Assert.Contains("Start a new watch party or join another room", code);
        Assert.Contains("ShowTerminalState", code);
    }

    [Fact]
    public void LeavingTheRoomPageDuringLoadCannotReattachItsAutoStartHandler()
    {
        // OnNavigatedFrom unsubscribes the auto-start handler. A continuation
        // that resumes afterwards must not re-add it: the stale page shares the
        // coordinator's ActiveRoom view model and would start playback again.
        var page = File.ReadAllText(SourcePath("src", "SiloPlayer", "Views", "WatchTogetherRoomPage.xaml.cs"));
        var navigatedTo = page[page.IndexOf("protected override async void OnNavigatedTo(", StringComparison.Ordinal)..page.IndexOf("private void OnCoordinatorStartRequested(", StringComparison.Ordinal)];
        var navigatedFrom = page[page.IndexOf("protected override void OnNavigatedFrom(", StringComparison.Ordinal)..];
        var initialized = navigatedTo.IndexOf("await joiningRoom.InitializeCurrentJoinAsync(", StringComparison.Ordinal);
        var staleCheck = navigatedTo.IndexOf("if (navigation != _navigationGeneration)", StringComparison.Ordinal);
        var subscribe = navigatedTo.IndexOf("coordinator.PlaybackStartRequested += OnCoordinatorStartRequested;", StringComparison.Ordinal);

        Assert.Contains("var navigation = ++_navigationGeneration;", navigatedTo);
        Assert.True(initialized >= 0 && initialized < staleCheck && staleCheck < subscribe);
        Assert.Contains("++_navigationGeneration;", navigatedFrom[..navigatedFrom.IndexOf("PlaybackStartRequested -= OnCoordinatorStartRequested", StringComparison.Ordinal)]);
    }

    [Fact]
    public void StartPartySnapshotsSeasonsAndRejectsStaleEpisodeReads()
    {
        var page = File.ReadAllText(SourcePath("src", "SiloPlayer", "Views", "ItemDetailPage.xaml.cs"));
        var setup = page[page.IndexOf("private async Task ShowStartPartyAsync()", StringComparison.Ordinal)
            ..page.IndexOf("private void BuildMoreFlyout()", StringComparison.Ordinal)];
        var firstAwait = setup.IndexOf("await ", StringComparison.Ordinal);
        var captured = setup[..firstAwait];

        Assert.Contains("var seasons = ViewModel.Seasons.ToArray();", captured);
        Assert.Contains("var libraryId = ViewModel.LibraryId;", captured);
        Assert.Contains("var navigation = _navigationCts;", captured);
        Assert.Contains("client.IsCurrentContext(authority)", captured);
        Assert.Contains("ReferenceEquals(_navigationCts, navigation)", captured);
        Assert.Contains("ReferenceEquals(ViewModel.Item, item)", captured);
        Assert.Contains("ViewModel.LibraryId == libraryId", captured);
        Assert.Contains("IsCurrentDetail(item.ContentId)", captured);
        Assert.Contains("foreach (var season in seasons)", setup);
        Assert.DoesNotContain("foreach (var season in ViewModel.Seasons)", setup);
        // Reuse the current rail when it owns the season, and retain the guard on the fallback read.
        Assert.Contains("screen.Selected?.ContentId == season.ContentId", setup);
        Assert.Contains("? screen.Episodes", setup);
        var episodeRead = setup.IndexOf(
            "await App.Services.GetRequiredService<CatalogApi>().GetEpisodesAsync(item.ContentId, season.SeasonNumber, libraryId)",
            StringComparison.Ordinal);
        Assert.True(episodeRead >= 0);
        var staleCheck = setup.IndexOf("if (!Current()) return;", episodeRead, StringComparison.Ordinal);
        // Population now goes through the shared chooser helper; its call must still follow the stale-read guard.
        var populate = setup.IndexOf("AddPartyEpisode(ep, $\"S{season.SeasonNumber} E{EpisodeRange.Number(ep)}\");", episodeRead, StringComparison.Ordinal);
        Assert.True(episodeRead < staleCheck && staleCheck < populate);
        var addPartyEpisode = setup.IndexOf("void AddPartyEpisode(Episode episode, string numberedLabel)", StringComparison.Ordinal);
        Assert.InRange(addPartyEpisode, 0, episodeRead - 1);
        Assert.Contains("targetChoice.Items.Add(new ComboBoxItem", setup[addPartyEpisode..episodeRead]);
        Assert.Contains("await api.GetWatchTogetherCapabilitiesAsync();\n            if (!Current()) return;", setup.Replace("\r\n", "\n"));
        Assert.Contains("await ResolvePlayableContentIdForPlaybackAsync();\n            if (!Current()) return;", setup.Replace("\r\n", "\n"));
    }

    private static string SourcePath(params string[] parts)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !Directory.Exists(Path.Combine(directory.FullName, "src", "SiloPlayer")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        return Path.Combine([directory.FullName, .. parts]);
    }

    private sealed class DelegateHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => handler(request, cancellationToken);
    }
}
