using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.Player;
using SiloPlayer.Services;

internal static class UpstreamOct18QualityNativeFixture
{
    internal static async Task RunAsync(Window window)
    {
        var player = SiloPlayer.App.Services.GetRequiredService<PlayerService>();
        var playerType = typeof(PlayerService);
        var field = playerType.GetField("_playbackManager", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var previous = field.GetValue(player);
        var client = (SiloApiClient)playerType.GetProperty("_apiClient", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(player)!;
        var auth = (AuthService)playerType.GetProperty("_authService", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(player)!;
        using var manager = new PlaybackManager(new PlaybackApi(client), new CatalogApi(client), auth, client);
        field.SetValue(player, manager);
        var mpvField = playerType.GetField("_mpv", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var videoField = playerType.GetField("_videoWindow", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var previousMpv = mpvField.GetValue(player);
        var previousVideo = videoField.GetValue(player);
        var state = playerType.GetProperty("State")!;
        var previousState = player.State;
        using var video = new MpvVideoWindow();
        using var mpv = new MpvPlayer();
        video.Create(WinRT.Interop.WindowNative.GetWindowHandle(window));
        video.Show();
        mpv.Initialize(16, 16);
        mpvField.SetValue(player, mpv);
        videoField.SetValue(player, video);
        state.SetValue(player, PlayerState.Expanded);
        try
        {
            foreach (var legacy in new[] { false, true })
            {
                var qualities = new List<PlaybackQualityV3> { new() { Label = "1080p-medium", Height = 1080, BitrateKbps = 6000 } };
                if (legacy) qualities.Add(new() { Label = "original", PreservesSource = true });
                typeof(PlaybackManager).GetProperty("CurrentSession")!.SetValue(manager, new PlaybackStartResponse { ProtocolVersion = 3, AvailableQualities = qualities });
                playerType.GetField("_activeQualityTier", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(player, "auto");
                var menu = await PlaybackMenuFixture.OpenAsync(player, "quality");
                try
                {
                    var list = PlaybackMenuFixture.List(menu);
                    var rows = list.Items.OfType<ListViewItem>().Select(row => row.Tag).OfType<string>()
                        .Where(id => id.StartsWith("quality:", StringComparison.Ordinal)).ToArray();
                    if (!rows.SequenceEqual(new[] { "quality:auto", "quality:1080p-medium" }))
                        throw new InvalidOperationException("Native quality menu must show one Auto and the fixed tier: " + string.Join(",", rows));
                    var auto = list.Items.OfType<ListViewItem>().Single(row => Equals(row.Tag, "quality:auto"));
                    if (!PlaybackMenuFixture.Descendants<TextBlock>((DependencyObject)auto.Content).Any(text =>
                        text.Text == "Auto" && text.FontWeight.Weight == Microsoft.UI.Text.FontWeights.SemiBold.Weight))
                        throw new InvalidOperationException("Current Auto intent label missing.");
                    await MediaParityNativeFixture.CaptureAsync(list, $"oct18-quality-legacy-{legacy}.png");
                }
                finally { await PlaybackMenuFixture.CloseAsync(player, menu); }
                var cast = player.CaptureSiloCastState();
                var ids = cast["qualityOptions"]!.AsArray().Select(option => option!["id"]!.GetValue<string>()).ToArray();
                if (!ids.SequenceEqual(new[] { "auto", "1080p-medium" }) || cast["activeQualityId"]!.GetValue<string>() != "auto")
                    throw new InvalidOperationException("SiloCast must publish the same normalized quality choices and intent as the native picker.");
            }
            Program.Log("PASS: actual native quality picker offers one Auto and fixed tiers for current/legacy plans, with no Original choice.");
        }
        finally
        {
            playerType.GetMethod("RetireNativeMenus", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(player, null);
            state.SetValue(player, previousState);
            mpvField.SetValue(player, previousMpv);
            videoField.SetValue(player, previousVideo);
            field.SetValue(player, previous);
        }
    }
}
