using System.Globalization;
using System.Text.Json.Nodes;

namespace SiloPlayer.Core.Services.Admin.Users;

public static class AdminUsersPresentation
{
    public static List<JsonObject> FilterAndSort(IReadOnlyList<JsonObject> directory, IReadOnlyList<JsonObject> groups,
        string search, string group, string field, bool descending)
    {
        var query = search.Trim();
        bool Matches(string value) => value.Contains(query, StringComparison.OrdinalIgnoreCase);
        var matchingGroups = groups.Where(row => query.Length > 0 && Matches(row.Text("name")))
            .Select(row => row.Text("id")).ToHashSet(StringComparer.Ordinal);
        var users = directory.Where(user =>
        {
            var admin = user.Text("role") == "admin";
            var membership = user.Text("access_group_id");
            if (group.Length > 0 && (admin || (group == "none" ? membership.Length != 0 : membership != group))) return false;
            return query.Length == 0 || Matches(user.Text("username")) || Matches(user.Text("email")) ||
                (!admin && matchingGroups.Contains(membership));
        });

        // WebUI keeps missing dates last and breaks ties by ascending name and numeric id in either direction.
        var compare = CultureInfo.CurrentCulture.CompareInfo;
        var text = Comparer<string>.Create((left, right) => compare.Compare(left, right,
            CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace | CompareOptions.NumericOrdering));
        string Label(JsonObject user) => field switch
        {
            "email" => user.Text("email"),
            "role" => user.Flag("is_owner") ? "Owner" : user.Text("role") == "admin" ? "Admin" : "User",
            "enabled" => user.Flag("enabled") ? "active" : "disabled",
            _ => user.Text("username")
        };
        long Time(JsonObject user) => DateTimeOffset.TryParse(user.Text(field), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var at) ? (descending ? -1 : 1) * at.ToUnixTimeMilliseconds() : long.MaxValue;
        var ordered = field is "created_at" or "last_active_at" ? users.OrderBy(Time)
            : descending ? users.OrderByDescending(Label, text) : users.OrderBy(Label, text);
        return ordered.ThenBy(user => user.Text("username"), text).ThenBy(user => user.Text("id"), text).ToList();
    }

    public static bool IsVideoTranscode(JsonObject session)
    {
        if (session.Text("effective_play_method").Length > 0) return session.Text("effective_play_method") == "transcode";
        var decision = session.Text("video_decision");
        var method = (decision.Length == 0 ? session.Text("play_method") : decision).Trim();
        return method == "transcode";
    }
    public static bool MatchesDownload(JsonObject row, string filter, bool android) => filter switch
    {
        "" => true,
        "on_device" => row.Text("status") == "completed",
        "requested" => android && row.Text("status") is "ready" or "downloading",
        "in_progress" => !android && row.Text("status") is "preparing" or "ready" or "downloading",
        _ => row.Text("status") == filter
    };
}
