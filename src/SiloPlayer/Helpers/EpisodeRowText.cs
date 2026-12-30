using SiloPlayer.Core.Services;

namespace SiloPlayer.Helpers;

/// <summary>An episode row's name for a compiled binding, which a recycled row evaluates again for its new episode.</summary>
public static class EpisodeRowText
{
    public static string Name(int? episodeNumber, string title) => EpisodeLabels.Name(episodeNumber, title);
}
