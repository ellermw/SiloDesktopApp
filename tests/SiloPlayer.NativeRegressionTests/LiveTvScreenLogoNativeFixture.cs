using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using SiloPlayer.Services;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

/// <summary>
/// The on-screen logo of a channel made from the library, over its picture: the same shell, player service,
/// libmpv and on-screen controls as the rest of the live player's test. The file is made in code, and every
/// second of it is marked as intro, so a logo that avoids credits never shows on it.
/// </summary>
internal static partial class LiveTvPlaybackNativeFixture
{
    private const double LogoShowSeconds = 9;

    private static object ScreenLogoAs(string corner = "bottom_right", string anchor = "picture", string style = "color",
        bool avoidCredits = false, double everySeconds = 600, bool showOnTune = true) => new
    {
        enabled = true, corner, anchor, style, width_percent = 12, margin_x_percent = 4, margin_y_percent = 4, opacity_percent = 80,
        every_seconds = everySeconds, show_seconds = LogoShowSeconds, avoid_credits = avoidCredits, show_on_tune = showOnTune,
    };

    internal static async Task RunLogoAsync()
    {
        var now = DateTimeOffset.UtcNow;
        using var server = new LiveTvPlaybackServer(
        [
            new("m", "Movie Night", "5.5", "purple", 280) { Schedule = [new("one", 41, "The Long Crossing", now.AddSeconds(-60), now.AddHours(1))], ScreenLogo = ScreenLogoAs() },
            new("a", "Harbour One", "5.1", "blue", 210) { Program = "The Lighthouse" },
        ], await LogoAsync())
        {
            ScreenArt = await ScreenArtAsync(),
        };
        server.AddFilm(41, 300, 30);
        await WatchAsync(server, viewer => viewer.RunLogoAsync());
    }

    /// <summary>A logo in two colors on nothing, wider than high, as an administrator uploads one.</summary>
    private static async Task<byte[]> ScreenArtAsync()
    {
        const int width = 400, height = 160;
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var disc = Math.Sqrt(Math.Pow(x - 80, 2) + Math.Pow(y - 80, 2));
                var at = pixels.AsSpan((y * width + x) * 4, 4);
                if (disc < 76 && !(disc < 30)) new byte[] { 30, 180, 255, 255 }.CopyTo(at);
                else if (x is > 180 and < 392 && (y is > 30 and < 70 || y is > 95 and < 130)) new byte[] { 255, 255, 255, 255 }.CopyTo(at);
            }
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, width, height, 96, 96, pixels);
        await encoder.FlushAsync();
        var bytes = new byte[stream.Size];
        stream.Seek(0);
        await stream.AsStreamForRead().ReadExactlyAsync(bytes);
        return bytes;
    }

    /// <summary>Where the logo's bitmap is on the frame, its shadow's room included, and in which strength of ten.</summary>
    private readonly record struct LogoAt(int Step, double X, double Y, double W, double H)
    {
        internal static LogoAt? Of(State state)
        {
            var parts = state.ScreenLogo.Split('|');
            if (parts.Length != 7) return null;
            double Number(int at) => double.Parse(parts[at], CultureInfo.InvariantCulture);
            return new((int)Number(2), Number(3), Number(4), Number(5), Number(6));
        }
    }

    private sealed partial class Viewer
    {
        internal Task RunLogoAsync() => StepsAsync(ItWaitsForTheControlsAndComesUpOnTuning, TheControlsTakeItsPlaceAndItsShowingEnds,
            ALogoSetAnewStandsWhereItIsTold, ItStaysOffTheMarkedParts, ItKeepsItsShareOfASmallWindow, ALiveChannelAndExitHaveNone);

        private async Task<(State State, LogoAt At)> LogoUp(string message, double seconds = 10)
        {
            var state = await screen.Until(state => LogoAt.Of(state) is { Step: 10 }, message, seconds);
            return (state, LogoAt.Of(state)!.Value);
        }

        /// <summary>The logo's room is 12 % of the area's width; it moves by 0.2 % of it.</summary>
        private static void RequireCorner(LogoAt at, double left, double top, double width, double height, string corner)
        {
            // The bitmap has the shadow's room around the logo: its middle says where the logo is.
            var wide = width * 0.12;
            var tall = wide * 160 / 400;
            var x = corner.EndsWith("left", StringComparison.Ordinal) ? left + width * 0.04 + wide / 2 : left + width * 0.96 - wide / 2;
            var y = corner.StartsWith("top", StringComparison.Ordinal) ? top + width * 0.04 + tall / 2 : top + height - width * 0.04 - tall / 2;
            var slack = width * 0.002 + 3;
            Require(Math.Abs(at.X + at.W / 2 - x) <= slack && Math.Abs(at.Y + at.H / 2 - y) <= slack && at.W >= wide && at.W <= wide + 16,
                $"The logo is not in the {corner} corner: {at} in {left},{top} {width}x{height}, wanted its middle at {x:0},{y:0} and {wide:0} wide.");
        }

        /// <summary>The fitted picture of the 640x352 file in the window.</summary>
        private static (double Left, double Top, double Width, double Height) Fitted(double width, double height)
        {
            var scale = Math.Min(width / 640, height / 352);
            return ((width - 640 * scale) / 2, (height - 352 * scale) / 2, 640 * scale, 352 * scale);
        }

        private double FrameHeight()
        {
            Require(GetClientRect(screen.Video.Hwnd, out var client), "The video window has no size.");
            return client.Bottom;
        }

        private async Task ItWaitsForTheControlsAndComesUpOnTuning()
        {
            await provider.GetRequiredService<SiloPlayer.Core.Services.Tv.ILiveChannelPlayer>().OpenAsync(new("m", auth.SelectedProfileId));
            var state = await screen.Until(state => state.Scheduled && !state.Cover && state.Alpha <= 0, "The program did not play.", 20);
            state = await screen.ShowControls();
            Require(state.ScreenLogo.Length == 0, "The logo stands with the controls: " + state.ScreenLogo);
            // The controls go by themselves, and the showing for tuning in begins.
            var (shown, at) = await LogoUp("The logo did not come up once the controls had gone.", 14);
            var area = Fitted(shown.Width, FrameHeight());
            RequireCorner(at, area.Left, area.Top, area.Width, area.Height, "bottom_right");
            await Task.Delay(300);
            var (pixels, width, height) = await Task.Run(screen.Shot);
            await Screen.SaveAsync("screen-logo-wide.png", pixels, width, height);
            // Sample inside the amber ring and the upper white bar of ScreenArtAsync, not the script's intent.
            int Pixel(double x, double y) => ((int)(at.Y + at.H * y) * width + (int)(at.X + at.W * x)) * 4;
            var ring = Pixel(0.10, 0.50);
            var bar = Pixel(0.70, 0.33);
            Require(pixels[ring + 2] > 175 && pixels[ring + 1] > 110 && pixels[ring] < 125
                && pixels[bar] > 175 && pixels[bar + 1] > 175 && pixels[bar + 2] > 175,
                "The displayed frame does not contain the logo's amber ring and white bar.");
            Program.Log($"PASS: a scheduled channel's logo waits while the controls are up and then comes up in the fitted picture's bottom right corner ({at.W:0}x{at.H:0} at {at.X:0},{at.Y:0}).");
        }

        private async Task TheControlsTakeItsPlaceAndItsShowingEnds()
        {
            await screen.ShowControls();
            await screen.Until(state => state.ScreenLogo.Length == 0, "The logo stayed over the controls.", 2);
            // Windows has the frame without it a moment after mpv was told.
            await Task.Delay(400);
            await screen.CaptureAsync("screen-logo-controls.png");
            // The showing's own seconds are counted from when it was first seen, controls or not.
            await Task.Delay(TimeSpan.FromSeconds(LogoShowSeconds + 1));
            var state = await screen.QueryAsync();
            Require(state.ScreenLogo.Length == 0, "The showing for tuning in did not end: " + state.ScreenLogo);
            await screen.CaptureAsync("screen-logo-over.png");
            Program.Log("PASS: the controls take the logo off at once, and the showing for tuning in ends after its seconds.");
        }

        private void SetLogo(object logo)
        {
            server["m"].ScreenLogo = logo;
            service.LiveChannelForTests()!.GuideChanged(null);
        }

        private async Task ALogoSetAnewStandsWhereItIsTold()
        {
            // Kept up, white, in the top left corner of the whole player: the administrator's change reaches the channel that is on.
            SetLogo(ScreenLogoAs("top_left", "screen", "white", everySeconds: 0, showOnTune: false));
            var state = await screen.Until(state => LogoAt.Of(state) is { Step: 10, X: var x, Y: var y } && x < state.Width / 2 && y < 200, "The logo did not move to its new corner.", 14);
            var at = LogoAt.Of(state)!.Value;
            RequireCorner(at, 0, 0, state.Width, FrameHeight(), "top_left");
            await Task.Delay(1200);
            await screen.CaptureAsync("screen-logo-white-top.png");
            Require(server.Calls.Count(call => call.Path == "/api/v2/artwork/screen-logo.png") == 2, "Each look of the logo was not read once: "
                + server.Calls.Count(call => call.Path == "/api/v2/artwork/screen-logo.png"));
            Program.Log("PASS: a logo set to the player's top left corner, white and always up, moves there while the program plays.");
        }

        private async Task ItStaysOffTheMarkedParts()
        {
            SetLogo(ScreenLogoAs("top_left", "screen", "white", avoidCredits: true, everySeconds: 0, showOnTune: false));
            await screen.Until(state => state.ScreenLogo.Length == 0, "A logo that avoids credits stands on a marked part of the file.", 10);
            Require(service.ActiveIntro == null, "A channel's program offers a marker.");
            SetLogo(ScreenLogoAs("bottom_left", everySeconds: 0, showOnTune: false));
            var (state, at) = await LogoUp("The logo did not come back.");
            var area = Fitted(state.Width, FrameHeight());
            RequireCorner(at, area.Left, area.Top, area.Width, area.Height, "bottom_left");
            Program.Log("PASS: a logo that avoids credits stays off the file's marked parts, which are otherwise not offered for a channel.");
        }

        private async Task ItKeepsItsShareOfASmallWindow()
        {
            window.AppWindow.ResizeClient(new(620, 480));
            var state = await screen.Until(state => state.Width < 680 && LogoAt.Of(state) is { Step: 10, W: < 100 }, "The logo did not follow the window.", 10);
            await Task.Delay(500);
            state = await screen.QueryAsync();
            var area = Fitted(state.Width, FrameHeight());
            RequireCorner(LogoAt.Of(state)!.Value, area.Left, area.Top, area.Width, area.Height, "bottom_left");
            await screen.CaptureAsync("screen-logo-narrow.png");
            window.AppWindow.ResizeClient(new(1440, 900));
            await screen.Until(state => state.Width > 1200 && LogoAt.Of(state) is { W: > 150 }, "The logo did not grow with the window.", 10);
            Program.Log("PASS: the logo keeps its share of the picture in a narrow window.");
        }

        private async Task ALiveChannelAndExitHaveNone()
        {
            Press(PageUp);
            await Watching("a");
            var state = await screen.Until(state => state.ScreenLogo.Length == 0, "The logo went along to a live channel.", 4);
            Press(PageDown);
            await LogoUp("The logo did not come up again on the channel.", 24);
            await screen.ShowControls();
            await ClickAsync("btn_exit");
            await Until(() => service.State == PlayerState.Idle && !service.IsLiveTv, "Exit did not leave the channel.");
            state = await screen.QueryAsync();
            Require(state.ScreenLogo.Length == 0, "The logo outlived the channel: " + state.ScreenLogo);
            Program.Log("PASS: a live channel has no logo, going back to the channel brings it again, and Exit leaves nothing.");
        }
    }
}
