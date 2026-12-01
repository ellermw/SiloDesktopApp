using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Catalog;

namespace SiloPlayer.Core.Services;

public static class EpisodeOrderText
{
    public static IReadOnlyList<string> Providers { get; } = Array.AsReadOnly(new[] { "tvdb", "tmdb" });

    public static string OtherProvider(string provider) => provider == "tvdb" ? "tmdb" : "tvdb";
    public static string AsProvider(string? value) => value == "tmdb" ? "tmdb" : "tvdb";
    public static string ProviderLabel(string provider) => provider.ToUpperInvariant();

    public static string EpisodeOrderLabel(string provider, string orderId, string? orderName = null)
    {
        var brand = ProviderLabel(provider);
        return orderId.Length == 0
            ? AppStrings.Get("web.item.episodeOrder.providerOrder", new Dictionary<string, object?>
            {
                ["provider"] = brand, ["order"] = AppStrings.Get("web.item.episodeOrder.airedOrder"),
            })
            : AppStrings.Get("web.item.episodeOrder.namedOrder", new Dictionary<string, object?>
            {
                ["provider"] = brand, ["order"] = string.IsNullOrEmpty(orderName) ? orderId : orderName,
            });
    }

    public static string FileOrderLabel(string files, string chosenOrder)
        => files == "order" ? chosenOrder : EpisodeOrderLabel(files, "");

    public static string EpisodeOrderSummary(AdminEpisodeOrder state)
    {
        var choice = state.Choice;
        var provider = AsProvider(choice.Provider.Length > 0 ? choice.Provider : state.LibraryProvider);
        var order = EpisodeOrderLabel(provider, choice.OrderId, state.OrderName);
        var summary = choice.Layout switch
        {
            "absolute" => AppStrings.Get("web.item.episodeOrder.summaryAbsolute", new Dictionary<string, object?> { ["order"] = order }),
            "custom" => AppStrings.Get("web.item.episodeOrder.summaryCustom", new Dictionary<string, object?> { ["order"] = order }),
            _ => order,
        };
        if (choice.FileOrder is "tvdb" or "tmdb" && choice.FileOrder != provider)
            summary = AppStrings.Get("web.item.episodeOrder.summaryFiles", new Dictionary<string, object?>
            {
                ["order"] = summary, ["files"] = FileOrderLabel(choice.FileOrder, order),
            });
        return state.Inherited
            ? AppStrings.Get("web.item.episodeOrder.summaryLibrary", new Dictionary<string, object?> { ["summary"] = summary })
            : summary;
    }

    public static (EpisodeOrderProvider? Entry, IReadOnlyList<EpisodeOrderOption> Orders, EpisodeOrderOption? Selected)
        OrdersOf(AdminEpisodeOrder state, EpisodeOrderDraft draft, string structure)
    {
        var entry = state.Providers.FirstOrDefault(provider => provider.Provider == structure);
        var orders = entry?.Orders ?? [];
        var defaultOrder = orders.FirstOrDefault(order => order.IsDefault);
        var selected = draft.Source == "library"
            ? defaultOrder
            : orders.FirstOrDefault(order => order.Id == draft.OrderId) ?? (draft.OrderId.Length == 0 ? defaultOrder : null);
        return (entry, orders, selected);
    }

    public static string ChosenOrderLabel(AdminEpisodeOrder state, EpisodeOrderDraft draft, string structure)
    {
        var (_, _, selected) = OrdersOf(state, draft, structure);
        return EpisodeOrderLabel(structure, draft.Source == "library" || selected?.IsDefault == true ? "" : draft.OrderId,
            selected?.Name ?? (draft.OrderId == state.Choice.OrderId ? state.OrderName : null));
    }

    public static long TitleMismatches(EpisodeOrderFileFit? fit) => fit is null ? 0 : fit.TitledFiles - fit.TitleMatches;

    private static string FitFiles(EpisodeOrderFileFit fit, string structure) => fit.FileOrder switch
    {
        "" => structure,
        "order" => "order",
        _ => AsProvider(fit.FileOrder),
    };

    public static EpisodeOrderFileFit? FitOf(AdminCustomSeasons? fits, string files, string structure)
        => fits?.FileOrderFits.FirstOrDefault(fit => FitFiles(fit, structure) == files);

    public static string? SuggestedFiles(AdminCustomSeasons? fits, string files, string structure)
    {
        if (fits is null || fits.FileCount == 0) return null;
        var best = fits.FileOrderFits.MaxBy(fit => fit.MatchedFiles);
        if (best is null || best.MatchedFiles <= fits.MatchedFiles) return null;
        var suggested = FitFiles(best, structure);
        return suggested == files ? null : suggested;
    }

    public static string? BestTitledFiles(AdminCustomSeasons? fits, string preferred, string structure)
    {
        var best = fits?.FileOrderFits.Where(fit => fit.TitleMatches > 0)
            .MaxBy(fit => (fit.TitleMatches, FitFiles(fit, structure) == preferred));
        return best is null ? null : FitFiles(best, structure);
    }
}
