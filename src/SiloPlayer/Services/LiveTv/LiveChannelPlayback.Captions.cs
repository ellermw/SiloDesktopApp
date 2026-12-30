using SiloPlayer.Core.Services.LiveTv;

namespace SiloPlayer.Services.LiveTv;

// A channel's closed captions, which travel inside its picture. The viewer's choice goes with them from
// channel to channel until they leave, and is off at first, as in the WebUI (useLiveCaptions.ts). mpv
// decodes one of the CEA-608 services, so there is one thing to choose: on or off.
public sealed partial class LiveChannelPlayback
{
    /// <summary>The button's id, and what the C key says as well.</summary>
    public const string CaptionsButton = "captions";

    private bool _captionsWanted;
    private bool _captionsDrawn;
    private bool _captionsButtonShown;

    /// <summary>The picture carries captions mpv can read. The server may find them only while it plays: a heartbeat then says so.</summary>
    private bool HasCaptions => _load is { Started: true } load && (load.Relay is ILiveDirectRelay direct
        ? direct.HasCaptions
        : Mine is LivePlaying { Session.Inventory.Captions: { } services } &&
          services.Exists(static service => service?.StartsWith("CC", StringComparison.Ordinal) == true));

    private void ToggleCaptions()
    {
        if (_stopped || !HasCaptions) return;
        _captionsWanted = !_captionsWanted;
        SettleCaptionsButton();
        Publish();
    }

    /// <summary>The volume stands beside the button, so it comes only as the controls do: not while the viewer is about to press something.</summary>
    private void SettleCaptionsButton() => _captionsButtonShown = HasCaptions;

    private IEnumerable<LiveExtraButton> Buttons()
    {
        if (!_captionsButtonShown) return ExtraButtons;
        // Keep the slot until the controls cycle, even if a heartbeat withdrew the service.
        var enabled = HasCaptions;
        var on = enabled && _captionsWanted;
        return [new(CaptionsButton, on ? "captions" : "captions-off", On: on, Enabled: enabled), .. ExtraButtons];
    }

    private void PublishCaptions()
    {
        var drawn = _captionsWanted && HasCaptions;
        if (drawn != _captionsDrawn) _surface.ShowCaptions(_captionsDrawn = drawn);
    }
}
