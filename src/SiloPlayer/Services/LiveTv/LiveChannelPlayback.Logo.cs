using System.Text.Json;
using SiloPlayer.Core.Models.LiveTv;
using SiloPlayer.Core.Services.LiveTv;

namespace SiloPlayer.Services.LiveTv;

/// <summary>The image of a channel's on-screen logo, and how it is drawn. Its size is the controls' to say.</summary>
/// <param name="Serial">Names this image in every message about it.</param>
/// <param name="Address">As the channel gave it: signed, and short-lived.</param>
public sealed record ScreenLogoImage(int Serial, string Address, bool White, double WidthPercent, double OpacityPercent);

// The logo over a scheduled channel's picture; the WebUI's ChannelScreenLogo.tsx. When it is up is decided
// here (OnScreenLogoRules), by the position in the program's file; where it stands, its fade, and that it
// stays away from the controls and the subtitles are the on-screen controls'.
public sealed partial class LiveChannelPlayback
{
    // What tv.on_screen_logos was read as; null until it has been. Only a read that says true draws a logo.
    private bool? _logosOn;
    private bool _readingLogos;
    // A read that failed is tried again on the next channel, not twice a second.
    private long _logosFailedOn = -1;
    private int _logosRead;
    private string? _logoKey;
    // The same Lua VM can outlive this player and still receive a retired player's bitmap.
    private static int _nextLogoSerial;
    private int _logoSerial;
    private bool _logoReady;
    // The address an image could not be had from: one signed anew is tried again.
    private string? _logoRefused;
    // The showing a viewer gets for coming to a channel: of which change of channel, and when it ends.
    private (long Go, long EndsAtMs)? _tuneShowing;
    private bool _logoUp;
    private string _saidLogo = "";

    /// <summary>The viewer, on this device or another, changed <c>tv.on_screen_logos</c>. Called from any thread.</summary>
    public void LogoSettingChanged() => _clock.Post(() =>
    {
        if (_stopped) return;
        ++_logosRead;
        _logosOn = null;
        _readingLogos = false;
        _logosFailedOn = -1;
        PublishLogo();
    });

    private void ReadLogoSetting()
    {
        if (_readingLogos || _logosFailedOn == _goes || _deps.ScreenLogos is not { } read) return;
        _readingLogos = true;
        var (asked, go) = (++_logosRead, _goes);
        _clock.Observe(read, on =>
        {
            if (_stopped || asked != _logosRead) return;
            _readingLogos = false;
            _logosOn = on;
            PublishLogo();
        }, _ =>
        {
            if (asked != _logosRead) return;
            _readingLogos = false;
            _logosFailedOn = go;
        });
    }

    /// <summary>What the channel says of its logo; its own read first, which is asked again all through a long visit.</summary>
    private (TvPlayOnScreenLogo Logo, string Address)? ScreenLogo()
    {
        var read = _nowPlaying.View.Channel is { } own && own.Id == _channelId ? own : null;
        var channel = read ?? Known ?? _picked;
        return channel is { OnScreenLogo: { } logo, OnScreenLogoUrl: { Length: > 0 } address } && OnScreenLogoRules.CanDraw(logo)
            ? (logo, address) : null;
    }

    private void PrepareLogo(TvPlayOnScreenLogo logo, string address)
    {
        var query = address.IndexOf('?');
        // Signed anew with every read; the path is the picture.
        var key = FormattableString.Invariant($"{_goes}|{(query < 0 ? address : address[..query])}|{logo.Style}|{logo.WidthPercent}|{logo.OpacityPercent}");
        if (key == _logoKey && (_logoRefused == null || _logoRefused == address)) return;
        _logoKey = key;
        _logoRefused = null;
        _logoReady = false;
        var serial = _logoSerial = Interlocked.Increment(ref _nextLogoSerial);
        var image = new ScreenLogoImage(serial, address, logo.Style == "white", logo.WidthPercent, logo.OpacityPercent);
        _clock.Observe(() => _surface.PrepareScreenLogoAsync(image), had => Had(had), _ => Had(false));
        void Had(bool had)
        {
            if (_stopped || serial != _logoSerial || _logoRefused != null) return;
            _logoReady = had;
            if (!had) _logoRefused = address;
            PublishLogo();
        }
    }

    // A resize can fail even after the first bitmap was published.
    public void ScreenLogoFailed(ScreenLogoImage image) => _clock.Post(() =>
    {
        if (_stopped || image.Serial != _logoSerial) return;
        _logoReady = false;
        _logoRefused = image.Address;
        PublishLogo();
    });

    // Only the renderer knows that the cover, subtitles and information panel are out of the way.
    public void ScreenLogoShown(int serial) => _clock.Post(() =>
    {
        if (_stopped || serial != _logoSerial || !_logoReady || !_logoUp || _tuneShowing?.Go == _goes
            || ScreenLogo() is not { } screen || !screen.Logo.ShowOnTune) return;
        _tuneShowing = (_goes, _clock.NowMs + (long)(screen.Logo.ShowSeconds * 1000));
        PublishLogo();
    });

    private void PublishLogo()
    {
        if (_stopped || _moving > 0 || _programs is not { } programs) return;
        if (_tuner.State is not TunerOnAir || ScreenLogo() is not { } screen)
        {
            SayNoLogo();
            return;
        }
        var (logo, address) = screen;
        if (_logosOn != true)
        {
            if (_logosOn == null) ReadLogoSetting();
            SayNoLogo();
            return;
        }
        PrepareLogo(logo, address);
        var awaitingTune = false;
        if (!programs.HasPicture) _logoUp = false;
        // While mpv seeks or waits there is no position to go by: the logo stays as it was.
        else if (_deps.Scheduled?.Picture is { } picture)
        {
            var quiet = OnScreenLogoRules.QuietSpans(logo, _deps.Scheduled.Marked);
            var tuned = false;
            if (logo.ShowOnTune && picture.Playing && !OnScreenLogoRules.InQuietSpan(picture.Position, quiet))
            {
                awaitingTune = _tuneShowing?.Go != _goes && !_controlsShown && logo.ShowSeconds > 0;
                tuned = awaitingTune || (_tuneShowing is { } showing && showing.Go == _goes && _clock.NowMs < showing.EndsAtMs);
            }
            _logoUp = tuned || OnScreenLogoRules.IsUp(logo, picture.Position, quiet);
        }
        var (shiftX, shiftY) = OnScreenLogoRules.Shift(_clock.NowMs / 1000);
        SayLogo(new Dictionary<string, object?>
        {
            ["serial"] = _logoSerial,
            ["up"] = _logoUp && _logoReady,
            ["tune"] = awaitingTune && _logoReady,
            ["corner"] = logo.Corner,
            ["anchor"] = logo.Anchor,
            ["width"] = logo.WidthPercent,
            ["margin_x"] = logo.MarginXPercent,
            ["margin_y"] = logo.MarginYPercent,
            ["shift_x"] = shiftX,
            ["shift_y"] = shiftY,
        });
    }

    private void SayNoLogo()
    {
        _logoUp = false;
        if (_logoKey != null)
        {
            _logoKey = null;
            _logoSerial = 0;
            _logoReady = false;
            _surface.ClearScreenLogo();
        }
        // A channel without a logo is told nothing at all.
        if (_saidLogo.Length > 0) SayLogo(new Dictionary<string, object?> { ["up"] = false });
    }

    private void SayLogo(Dictionary<string, object?> what) => Say("osc-live-logo", what, ref _saidLogo);
}
