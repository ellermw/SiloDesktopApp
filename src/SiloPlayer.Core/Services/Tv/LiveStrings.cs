using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;

namespace SiloPlayer.Core.Services.Tv;

/// <summary>The Live page's words, with their English beside each key.</summary>
public static class LiveStrings
{
    public static string Get(string key, string english, params ReadOnlySpan<(string Name, object? Value)> values)
    {
        if (values.IsEmpty) return AppStrings.Get(key, null, english);
        var arguments = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (name, value) in values) arguments[name] = value;
        return AppStrings.Get(key, arguments, english);
    }

    /// <summary>A count as the page writes numbers: "1,204".</summary>
    public static string Count(int count) => count.ToString("N0", AppStrings.FormatCulture);

    /// <summary>"1 channel", "1,204 channels".</summary>
    public static string Channels(int count)
        => Get("web.tv.guide.channelCount", count == 1 ? "1 channel" : Count(count) + " channels", ("count", count));

    public static string Kind(string kind) => Get("web.tv.kind." + kind, char.ToUpperInvariant(kind[0]) + kind[1..]);

    /// <summary>
    /// Why something failed: the server's own sentence, or <paramref name="fallback"/> where it gave none or speaks of how the
    /// pages of a read are fetched, which says nothing to a viewer.
    /// </summary>
    public static string Failure(Exception? error, string fallback)
        => error is ApiException api && !TvProblems.IsRestartExhausted(error) && !string.IsNullOrWhiteSpace(ApiProblemText.Display(api))
            ? ApiProblemText.Display(api) : fallback;
}
