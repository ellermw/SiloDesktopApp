using SiloPlayer.Core.Localization;

namespace SiloPlayer.Services.LiveTv;

/// <summary>What the bar beside a docked picture says of its channel (WebUI <c>.tv-dock-bar</c>).</summary>
/// <param name="Line">The program; what stands in place of the picture when there is none to name it over.</param>
/// <param name="Paused">Whether the viewer paused a live channel; null for a program, which the library's player pauses.</param>
public sealed record LiveDockFacts(string ChannelId, string Channel, string Line, bool HasPicture, bool? Paused);

// The controls and the cover are not drawn on a docked picture: its bar says which channel it is, what is on,
// and why there is no picture.
public sealed partial class LiveChannelPlayback
{
    // What the cover says now; null while there is a picture.
    private CoverText? _coverSaid;

    public LiveDockFacts Dock { get; private set; } = new("", "", "", false, null);

    /// <summary><see cref="Dock"/> says something else.</summary>
    public event Action? DockChanged;

    private void TellDock()
    {
        var channel = Known ?? _picked;
        var name = channel == null ? AppStrings.Get("web.tv.title", null, "Live") : NameOf(channel);
        // A refusal or an end has a title; a wait has only its status, which the program's name stands before.
        var line = _coverSaid is { Title.Length: > 0 } refused ? refused.Title
            : Program?.Title is { Length: > 0 } program ? program
            : _coverSaid?.Status ?? "";
        var facts = new LiveDockFacts(_channelId ?? "", name, line, HasPicture, _programs is { HasPicture: true } ? null : _paused);
        if (facts == Dock) return;
        Dock = facts;
        DockChanged?.Invoke();
    }
}
