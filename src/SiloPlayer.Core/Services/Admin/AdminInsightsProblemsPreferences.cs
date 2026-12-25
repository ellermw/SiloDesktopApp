using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>What the Problems tab remembers: the filters and grouping of the location, and the size of each list's pages.</summary>
public sealed record AdminInsightsProblemsSaved(string Filters = "", int Groups = 10, int Problems = 10, int Refusals = 10)
{
    public bool IsDefault => Filters.Length == 0 && Groups == AdminInsightsProblemsPreferences.DefaultSize &&
        Problems == AdminInsightsProblemsPreferences.DefaultSize && Refusals == AdminInsightsProblemsPreferences.DefaultSize;
}

/// <summary>
/// The Problems tab's remembered view (official <c>useProblemPreferences</c>, #6431), kept per server and account as the WebUI's
/// browser storage is. Nothing here is sent to the server. A store that cannot be read or written keeps the choices for the session.
/// </summary>
public sealed class AdminInsightsProblemsPreferences(string? directory = null)
{
    public const int DefaultSize = 10;
    public static IReadOnlyList<int> Sizes { get; } = [DefaultSize, 25, 50, 100];

    /// <summary>The location parameters that make up a view, in the order they are written.</summary>
    public static IReadOnlyList<string> FilterNames { get; } =
    [
        "range", "from", "to", "tz", "library_id", "user_id", "group_by", "client_name", "device_platform", "device_model",
        "play_method", "adaptation_reason", "problem_kind", "refusal_kind",
    ];

    // Each of the three 1,024-character names can take nine bytes per UTF-16 unit after percent encoding.
    private const int MaxFileLength = 32 * 1024;
    private readonly object _gate = new();
    private readonly Dictionary<string, AdminInsightsProblemsSaved> _session = new(StringComparer.Ordinal);

    /// <summary>The view part of a location as one string; empty when the location asks for nothing.</summary>
    public static string FiltersOnly(IReadOnlyDictionary<string, string>? query) => query == null ? "" : string.Join("&",
        FilterNames.Where(name => query.TryGetValue(name, out var value) && value.Length > 0)
            .Select(name => name + "=" + Uri.EscapeDataString(query[name])));

    /// <summary>The parameters a saved view names; anything else in it is ignored.</summary>
    public static IReadOnlyDictionary<string, string> Parse(string filters)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in filters.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var at = pair.IndexOf('=');
            if (at <= 0) continue;
            var name = pair[..at];
            var value = Uri.UnescapeDataString(pair[(at + 1)..]);
            if (value.Length > 0 && FilterNames.Contains(name)) result[name] = value;
        }
        return result;
    }

    private static string FileName(string server, string account) =>
        "insights-problems-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(server.TrimEnd('/') + "\n" + account)))[..32] + ".json";

    public AdminInsightsProblemsSaved Read(string server, string account)
    {
        var name = FileName(server, account);
        lock (_gate)
        {
            if (_session.TryGetValue(name, out var cached)) return cached;
            var saved = new AdminInsightsProblemsSaved();
            if (directory != null)
            {
                try
                {
                    var file = new FileInfo(Path.Combine(directory, name));
                    if (file.Exists && file.Length <= MaxFileLength && JsonNode.Parse(File.ReadAllText(file.FullName)) is JsonObject stored)
                    {
                        int Size(string key) => stored[key] is JsonValue value && value.TryGetValue<int>(out var size) && Sizes.Contains(size) ? size : DefaultSize;
                        var filters = stored["filters"] is JsonValue text && text.TryGetValue<string>(out var written) ? FiltersOnly(Parse(written)) : "";
                        saved = new(filters, Size("groups"), Size("problems"), Size("refusals"));
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or UriFormatException or InvalidOperationException) { }
            }
            return _session[name] = saved;
        }
    }

    /// <summary>Remembers the view; the default view removes what was stored.</summary>
    public void Write(string server, string account, AdminInsightsProblemsSaved saved)
    {
        var name = FileName(server, account);
        lock (_gate)
        {
            if (_session.TryGetValue(name, out var current) && current == saved) return;
            _session[name] = saved;
            if (directory == null) return;
            string? temporary = null;
            try
            {
                var target = Path.Combine(directory, name);
                if (saved.IsDefault) { File.Delete(target); return; }
                var json = new JsonObject
                {
                    ["filters"] = saved.Filters, ["groups"] = saved.Groups, ["problems"] = saved.Problems, ["refusals"] = saved.Refusals,
                }.ToJsonString();
                if (Encoding.UTF8.GetByteCount(json) > MaxFileLength) return;
                Directory.CreateDirectory(directory);
                temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(temporary, json);
                File.Move(temporary, target, overwrite: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            finally
            {
                if (temporary != null)
                {
                    try { File.Delete(temporary); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                }
            }
        }
    }
}
