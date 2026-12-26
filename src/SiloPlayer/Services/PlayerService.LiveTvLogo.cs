using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services.LiveTv;
using SiloPlayer.Services.LiveTv;
using Windows.Graphics.Imaging;

namespace SiloPlayer.Services;

// The image of a scheduled channel's on-screen logo: had from the server, and made into the pixels mpv
// lays over the picture, at the size the on-screen controls ask for.
public partial class PlayerService
{
    private async Task<bool> ReadScreenLogosAsync(SettingsApi settings, SettingsIdentityContext owner)
    {
        try
        {
            var values = await settings.GetContractEffectiveSettingsAsync(owner, [LiveTvSettings.LogosKey]);
            return values.Settings.FirstOrDefault(setting => setting.Key == LiveTvSettings.LogosKey)?.Value.ValueKind == JsonValueKind.True;
        }
        catch (Exception error)
        {
            LogToFile("state_trace.txt", $"Channel logo choice not read: {error.GetType().Name}");
            throw;
        }
    }

    private sealed partial class LiveSurface
    {
        /// <summary>The strengths a logo fades through: it takes a second, so it needs more of them than the cover.</summary>
        private const int LogoSteps = 10;
        private const int LargestLogo = 1024;

        private sealed record ScreenLogo(ScreenLogoImage Image, byte[] Encoded, int Width, int Height);

        // Under _gate.
        private ScreenLogo? _screenLogo;
        private int _screenLogoSerial;
        private int _screenLogoBox;

        public async Task<bool> PrepareScreenLogoAsync(ScreenLogoImage image)
        {
            lock (_gate)
            {
                _screenLogoSerial = image.Serial;
                _screenLogo = null;
            }
            var token = _over.Token;
            var address = player._localAuthority.ApiClient.ResolveServerUrl(image.Address);
            try
            {
                var had = await Task.Run(async () =>
                {
                    var http = App.Services.GetRequiredService<HttpClient>();
                    var bytes = await http.GetByteArrayAsync(address, token).ConfigureAwait(false);
                    using var stream = await StreamOfAsync(bytes).ConfigureAwait(false);
                    var decoder = await BitmapDecoder.CreateAsync(stream);
                    return new ScreenLogo(image, bytes, (int)decoder.PixelWidth, (int)decoder.PixelHeight);
                }, token).ConfigureAwait(false);
                lock (_gate)
                {
                    if (!Mine || _screenLogoSerial != image.Serial) return false;
                    _screenLogo = had;
                }
                // The controls may have asked for a size already, for this image or the one before it.
                ComposeScreenLogo();
                return true;
            }
            catch (OperationCanceledException) { return false; }
            // A logo that cannot be had or read leaves the picture as it is. Its address is signed, so it is not logged.
            catch (Exception error)
            {
                LogToFile("state_trace.txt", $"Channel logo over the picture not had: {error.GetType().Name}");
                return false;
            }
        }

        /// <summary>The side of the square the controls fit the logo into, in pixels of the frame.</summary>
        public void SetScreenLogoBox(string box)
        {
            if (!int.TryParse(box, NumberStyles.Integer, CultureInfo.InvariantCulture, out var side) || side < 1) return;
            lock (_gate) _screenLogoBox = Math.Min(side, LargestLogo);
            ComposeScreenLogo();
        }

        private void ComposeScreenLogo()
        {
            ScreenLogo logo;
            int box;
            lock (_gate)
            {
                if (_screenLogo == null || _screenLogoBox <= 0) return;
                (logo, box) = (_screenLogo, _screenLogoBox);
            }
            bool Current()
            {
                lock (_gate) return Mine && ReferenceEquals(logo, _screenLogo) && box == _screenLogoBox;
            }
            _ = Task.Run(async () =>
            {
                if (!Current()) return;
                var (width, height) = OnScreenLogoBitmap.FitSize(box, logo.Width, logo.Height);
                var pixels = await ScaledAsync(logo.Encoded, width, height).ConfigureAwait(false);
                var bitmap = OnScreenLogoBitmap.Compose(pixels, width, height, logo.Image.White,
                    OnScreenLogoBitmap.ShadowSigma(box, logo.Image.WidthPercent), logo.Image.OpacityPercent / 100);
                Publish("screen-logo", bitmap.Pixels, bitmap.Width, bitmap.Height, Current, (path, serial) =>
                    ["osc-live-logo-image", Text(logo.Image.Serial), path, Text(bitmap.Width), Text(bitmap.Height), Text(bitmap.Width * 4),
                        Text(bitmap.Pad), Text(width), Text(height), Text(box), Text(LogoSteps), serial], LogoSteps);
            }).ContinueWith(Report, TaskContinuationOptions.OnlyOnFaulted);
        }
    }
}
