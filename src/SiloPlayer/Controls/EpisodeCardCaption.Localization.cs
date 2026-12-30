using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;

namespace SiloPlayer.Controls;

public sealed partial class EpisodeCardCaption
{
    private EpisodeCaptionPresentation Present(Episode episode, string? formattedAirDate,
        bool hideOverview, string? episodeLabels)
        => EpisodeCardPresentation.Caption(episode, formattedAirDate, hideOverview, episodeLabels,
            DateTimeDisplay.EpisodeAirDate(episodeLabels, episode.AirDate), _playbackEpisode);

    private void RefreshDisplay(Episode episode, string? formattedAirDate, bool hideOverview, string? episodeLabels)
    {
        Presentation = Present(episode, formattedAirDate, hideOverview, episodeLabels);
        TitleText.Text = Presentation.Title;
        var title = EpisodeLabels.OwnTitle(episode.EpisodeNumber, episode.Title);
        var key = episode.SeasonNumber == 0
            ? title is null ? "web.detail.episodes.spokenSpecial" : "web.detail.episodes.spokenSpecialTitled"
            : title is null ? "web.detail.episodes.spoken" : "web.detail.episodes.spokenTitled";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(TitleText, EpisodeLabels.UsesAirDate(episodeLabels) || EpisodeRange.End(episode).HasValue
            ? Presentation.SpokenTitle : AppStrings.Get(key,
                new Dictionary<string, object?> { ["season"] = episode.SeasonNumber, ["episode"] = episode.EpisodeNumber, ["title"] = title ?? "" }));
        // An untitled episode of a date-labeled series is headed by its date: it is not repeated below.
        var date = title is null && DateTimeDisplay.EpisodeAirDate(episodeLabels, episode.AirDate) != null ? ""
            : CalendarDateValue.TryParse(episode.AirDate, TimeZoneInfo.Local, out var day)
                ? DateTimeDisplay.FormatDate(day, medium: true) : formattedAirDate ?? "";
        MetadataText.Text = string.Join("  ·  ", new[] { date, episode.Runtime > 0 ? MediaItemCardActions.Runtime(episode.Runtime) : "" }
            .Where(value => value.Length > 0));
    }
}
