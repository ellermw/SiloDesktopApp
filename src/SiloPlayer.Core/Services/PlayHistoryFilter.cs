namespace SiloPlayer.Core.Services;

public static class PlayHistoryFilter
{
    public static string QueryName(string? type) => type == "series" ? "series_id" : "media_item_id";
}
