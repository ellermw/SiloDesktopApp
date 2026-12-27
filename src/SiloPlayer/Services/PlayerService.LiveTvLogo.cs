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
        private const int LogoSteps = OnScreenLogoBitmap.FadeSteps;
        private const int LargestLogo = 1024;
        private readonly string _logoServer = player._liveOwner.BaseUrl;

        private sealed class ScreenLogo(ScreenLogoImage image)
        {
            public ScreenLogoImage Image { get; } = image;
            public TaskCompletionSource<bool> Published { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public byte[]? Encoded { get; set; }
            public int Box { get; set; }
        }

        // Under _gate. A resize supersedes the pixel work, but not the download for this image.
        private ScreenLogo? _screenLogo;
        private CancellationTokenSource? _logoDownload;
        private CancellationTokenSource? _scalingLogo;

        public Task<bool> PrepareScreenLogoAsync(ScreenLogoImage image)
        {
            lock (_gate)
            {
                ClearScreenLogo();
                if (!Mine) return Task.FromResult(false);
                _screenLogo = new(image);
                // The first box must come from Lua for this serial, never from the previous image.
                return _screenLogo.Published.Task;
            }
        }

        public void ClearScreenLogo()
        {
            lock (_gate)
            {
                _screenLogo?.Published.TrySetResult(false);
                _screenLogo = null;
                _scalingLogo?.Cancel();
                _logoDownload?.Cancel();
            }
        }

        /// <summary>The side of the square the controls fit the logo into, in pixels of the frame.</summary>
        public void SetScreenLogoBox(string box, string serial)
        {
            if (!int.TryParse(box, NumberStyles.Integer, CultureInfo.InvariantCulture, out var side) || side < 1) return;
            side = Math.Min(side, LargestLogo);
            lock (_gate)
            {
                if (!Mine || _screenLogo is not { } logo || Text(logo.Image.Serial) != serial || logo.Box == side) return;
                logo.Box = side;
                if (_scalingLogo != null) _scalingLogo.Cancel();
                else ComposeScreenLogo();
            }
        }

        // Called under _gate. Only the exiting worker starts its successor, using the latest box.
        private void ComposeScreenLogo()
        {
            if (!Mine || _screenLogo is not { Box: > 0 } logo) return;
            var box = logo.Box;
            var token = (_scalingLogo = new()).Token;
            if (logo.Encoded == null) _logoDownload = new(TimeSpan.FromSeconds(15));
            var download = _logoDownload;
            bool Current() => Mine && !token.IsCancellationRequested;
            _ = Task.Run(async () =>
            {
                try
                {
                    if (download != null)
                        logo.Encoded = await OnScreenLogoSource.ReadAsync(App.Services.GetRequiredService<HttpClient>(),
                            _logoServer, logo.Image.Address, download.Token).ConfigureAwait(false);
                    // Let a burst of window layout changes settle before decoding.
                    await Task.Delay(60, token).ConfigureAwait(false);
                    await OnScreenLogoBitmap.PublishWithRetryAsync(async () =>
                    {
                        using var stream = await StreamOfAsync(logo.Encoded!).ConfigureAwait(false);
                        var decoder = await BitmapDecoder.CreateAsync(stream);
                        if (!OnScreenLogoSource.Fits(decoder.PixelWidth, decoder.PixelHeight)) throw new InvalidDataException();
                        if (!Current()) return;
                        var (width, height) = OnScreenLogoBitmap.FitSize(box, (int)decoder.PixelWidth, (int)decoder.PixelHeight);
                        var pixels = await ScaledAsync(decoder, width, height).ConfigureAwait(false);
                        if (!Current()) return;
                        var bitmap = OnScreenLogoBitmap.Compose(pixels, width, height, logo.Image.White,
                            OnScreenLogoBitmap.ShadowSigma(box, logo.Image.WidthPercent), logo.Image.OpacityPercent / 100, token);
                        if (Publish("screen-logo", bitmap.Pixels, bitmap.Width, bitmap.Height, Current, (path, serial) =>
                            ["osc-live-logo-image", Text(logo.Image.Serial), path, Text(bitmap.Width), Text(bitmap.Height), Text(bitmap.Width * 4),
                                Text(bitmap.Pad), Text(width), Text(height), Text(box), Text(LogoSteps), serial], LogoSteps))
                            logo.Published.TrySetResult(true);
                        else if (Current()) throw new IOException("Logo bitmap was not published.");
                    }, token).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    lock (_gate)
                    {
                        // A failed download belongs to the image even if a resize superseded its first box.
                        if (!Mine || _screenLogo != logo || (logo.Encoded != null && token.IsCancellationRequested)) return;
                        _screenLogo = null;
                        if (!logo.Published.TrySetResult(false)) Channel?.ScreenLogoFailed(logo.Image);
                    }
                    LogToFile("state_trace.txt", $"Channel logo not drawn: {error.GetType().Name}");
                }
                finally
                {
                    lock (_gate)
                    {
                        _logoDownload?.Dispose();
                        _logoDownload = null;
                        _scalingLogo!.Dispose();
                        _scalingLogo = null;
                        if (token.IsCancellationRequested) ComposeScreenLogo();
                    }
                }
            }).ContinueWith(Report, TaskContinuationOptions.OnlyOnFaulted);
        }
    }
}
