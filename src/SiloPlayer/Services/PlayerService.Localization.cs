using System.Text.Json;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Player;

namespace SiloPlayer.Services;

// Interface-language changes for an already open player. Only display text is
// re-rendered: the session, menus, panels, wire values and playback ownership
// stay exactly as they are.
public partial class PlayerService
{
    private EventHandler<AppLocaleChangedEventArgs>? _playbackLocaleChanged;
    // Re-describes the visible failure panel in the current language.
    private Func<PlaybackFailurePresentation>? _playbackFailureText;

    /// <summary>Raised after playback-owned text was re-rendered for a new interface language.</summary>
    public event Action? PlaybackTextChanged;

    private void AttachPlaybackLocalization()
    {
        _playbackLocaleChanged = (_, _) =>
        {
            var dispatcher = App.MainWindowInstance?.DispatcherQueue ?? _nativeMenuDispatcher;
            if (dispatcher == null || dispatcher.HasThreadAccess) RefreshPlaybackText();
            else dispatcher.TryEnqueue(RefreshPlaybackText);
        };
        LocaleService.Shared.Changed += _playbackLocaleChanged;
    }

    private void DetachPlaybackLocalization()
    {
        if (_playbackLocaleChanged != null) LocaleService.Shared.Changed -= _playbackLocaleChanged;
        _playbackLocaleChanged = null;
    }

    // Keep the raw inputs for both HUD lines across interface language changes.
    private (int Season, int Episode, string? Title, string? Labels, string? AirDate, string? SeriesTitle)? _hudEpisode;

    private void UpdateHudEpisodeText()
    {
        if (_hudEpisode is not { } episode) return;
        Title = string.IsNullOrWhiteSpace(episode.SeriesTitle)
            ? EpisodeLabels.Name(episode.Episode, episode.Title) : episode.SeriesTitle;
        Subtitle = HudEpisodeLine();
    }

    /// <summary>"S2 · E10 — Title" (VideoPlayer.tsx HUD copy); the episode title stays raw.</summary>
    private string? HudEpisodeLine()
    {
        if (_hudEpisode is not { } episode) return null;
        var title = EpisodeLabels.OwnTitle(episode.Episode, episode.Title);
        if (DateTimeDisplay.EpisodeAirDate(episode.Labels, episode.AirDate) is { } dateLabel)
            return EpisodeLabels.WithTitle(dateLabel, title);
        var numbers = new Dictionary<string, object?> { ["season"] = episode.Season, ["episode"] = episode.Episode };
        if (title is null)
            return AppStrings.Get("web.player.hud.episode", numbers, fallback: $"S{episode.Season} · E{episode.Episode}");
        numbers["title"] = title;
        return AppStrings.Get("web.player.hud.episodeWithTitle", numbers,
            fallback: $"S{episode.Season} · E{episode.Episode} — {title}");
    }

    /// <summary>The OSC's explicit localized text payload (ordinary script-message strings).</summary>
    private static void PublishOscLocalization(MpvPlayer mpv)
        => mpv.SendScriptMessage([OscLocalization.MessageName, .. OscLocalization.Build(AppStrings.Current)]);

    private void RefreshPlaybackText()
    {
        if (_closing) return;
        try
        {
            UpdateHudEpisodeText();
            // Reannounce translated headings and labels once after a language change.
            ResetPlaybackInfoAnnouncements();
            var mpv = _mpv;
            if (mpv != null)
            {
                PublishPlaybackHudPreferences(mpv);
                SendTitleToOsc();
                SendMediaInfoToOsc();
                PublishOscQuality(labelsOnly: true);
                SendSubtitleSyncState();
                RefreshCompanionText();
                if (_markersEdited) QueueMarkerEditor();
                if (_playbackTerminalState != null && _playbackFailureText is { } describe)
                {
                    var description = describe();
                    ErrorMessage = description.Message;
                    mpv.SendScriptMessage("osc-update-playback-failure", JsonSerializer.Serialize(new Dictionary<string, object>
                    {
                        ["title"] = description.Title,
                        ["message"] = description.Message,
                    }));
                }
            }
        }
        catch (Exception ex)
        {
            LogToFile("state_trace.txt", $"Playback text refresh skipped: {ex.Message}");
        }
        InvokeSubscribersSafely(PlaybackTextChanged, nameof(PlaybackTextChanged));
    }
}
