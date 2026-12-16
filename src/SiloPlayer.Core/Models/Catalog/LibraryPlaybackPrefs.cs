namespace SiloPlayer.Core.Models.Catalog;

public class LibraryPlaybackPrefsResponse
{
    // Only an explicit empty list confirms that no overrides remain after a lost response.
    [System.Text.Json.Serialization.JsonPropertyName("items"), System.Text.Json.Serialization.JsonRequired]
    public List<LibraryPlaybackPreference> Preferences { get; set; } = [];
}

public class LibraryPlaybackPreference
{
    [System.Text.Json.Serialization.JsonNumberHandling(System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString)]
    public int LibraryId { get; set; }
    public string? AudioLanguage { get; set; }
    public string? SubtitleLanguage { get; set; }
    public string? SubtitleMode { get; set; }
    public bool? ShowForcedSubtitles { get; set; }
}
