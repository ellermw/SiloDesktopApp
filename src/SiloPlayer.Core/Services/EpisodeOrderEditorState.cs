using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Catalog;

namespace SiloPlayer.Core.Services;

public sealed record EpisodeOrderPickerOption(string Value, string Label, string? Help = null, bool Enabled = true);
public sealed record EpisodeOrderFitBadge(string Text, bool Success);

/// <summary>The saved order, editable choices and the fit response that belongs to those choices.</summary>
public sealed class EpisodeOrderEditorState(ApiResponse<AdminEpisodeOrder> initial)
{
    private EpisodeOrderDraft? _edited;
    private bool _filesChosen;
    private bool _autoFiles;
    private string? _etagOverride;
    private (EpisodeOrderChoice Basis, AdminCustomSeasons Data)? _fit;

    public AdminEpisodeOrder Saved { get; private set; } = initial.Body;
    public string? ETag => _etagOverride ?? initial.ETag;
    public string LibraryProvider => EpisodeOrderText.AsProvider(Saved.LibraryProvider);
    private EpisodeOrderDraft SavedDraft => EpisodeOrderDraft.DraftOf(Saved.Choice, LibraryProvider);
    public EpisodeOrderDraft Draft => _edited ?? SavedDraft;
    public string Structure => Draft.StructureOf(LibraryProvider);
    public EpisodeOrderChoice Choice => Draft.ChoiceOf(LibraryProvider);
    public EpisodeOrderChoice FitBasis => Choice with { Layout = "custom" };
    public bool Changed => Choice != SavedDraft.ChoiceOf(LibraryProvider);
    public bool CanApply => Changed && Choice.Layout != "custom" && ETag is { Length: > 0 };
    public bool ShowFiles { get; private set; } = initial.Body.Choice.FileOrder is "order"
        || initial.Body.Choice.FileOrder is "tvdb" or "tmdb"
        && initial.Body.Choice.FileOrder != EpisodeOrderText.AsProvider(
            initial.Body.Choice.Provider.Length > 0 ? initial.Body.Choice.Provider : initial.Body.LibraryProvider);
    public AdminCustomSeasons? Fits => _fit is { } fit && fit.Basis == FitBasis ? fit.Data : null;
    public EpisodeOrderSaveOutcome? Notice { get; private set; }
    public bool HasConflictOrder { get; private set; }

    public void ChooseSource(string source)
    {
        if (source == Draft.Source) return;
        if (source != "library" && !Saved.Providers.Any(provider => provider.Provider == source)) return;
        var files = source != "library" && Draft.Files == Structure ? source : Draft.Files;
        _autoFiles = false;
        Update(Draft with { Source = source, OrderId = "", Files = files });
    }

    public void ChooseOrder(string order)
    {
        if (Draft.Source == "library" || order == Draft.OrderId) return;
        _autoFiles = order.Length > 0 && !_filesChosen;
        Update(Draft with { OrderId = order, Files = _autoFiles ? "order" : Draft.Files });
    }

    public void RevealFiles() => ShowFiles = true;

    public void ChooseFiles(string files)
    {
        if (!FileValues.Contains(files)) return;
        _filesChosen = true;
        _autoFiles = false;
        Update(Draft with { Files = files });
    }

    public void ChooseLayout(string layout)
    {
        if (layout is "seasons" or "absolute" or "custom") Update(Draft with { Layout = layout });
    }

    public EpisodeOrderEditorState Copy() => (EpisodeOrderEditorState)MemberwiseClone();

    public void OpenStoredArrangement(EpisodeOrderChoice choice)
    {
        _autoFiles = false;
        Update(EpisodeOrderDraft.DraftOf(choice, LibraryProvider) with { Layout = "custom" });
    }

    public bool MatchesFitBasis(EpisodeOrderChoice choice) => EpisodeOrderDraft.SameBase(
        EpisodeOrderDraft.DraftOf(choice, LibraryProvider).ChoiceOf(LibraryProvider), FitBasis);

    private void Update(EpisodeOrderDraft next)
    {
        _edited = next.Normalized(LibraryProvider);
        ShowFiles |= Draft.Files != Structure;
    }

    public void AcceptFits(EpisodeOrderChoice basis, AdminCustomSeasons fits)
    {
        if (basis != FitBasis) return;
        _fit = (basis, fits);
        if (!_autoFiles) return;
        _autoFiles = false;
        if (EpisodeOrderText.BestTitledFiles(fits, Draft.Files, Structure) is { } best)
            Update(Draft with { Files = best });
    }

    public void BeginSave()
    {
        Notice = null;
        HasConflictOrder = false;
    }

    public void ObserveSave(EpisodeOrderSaveResult result)
    {
        if (result.Outcome is not (EpisodeOrderSaveOutcome.Conflict or EpisodeOrderSaveOutcome.SavedNotApplied)) return;
        Notice = result.Outcome;
        _etagOverride = result.CurrentETag ?? _etagOverride;
    }

    public void ObserveConflictOrder(ApiResponse<AdminEpisodeOrder> latest)
    {
        if (Notice != EpisodeOrderSaveOutcome.Conflict) return;
        // Preserve the visible draft while rebasing the comparison and validator.
        _edited ??= Draft;
        Saved = latest.Body;
        _etagOverride = latest.ETag ?? _etagOverride;
        HasConflictOrder = true;
    }

    public static string? FailureKey(EpisodeOrderSaveOutcome outcome) => outcome switch
    {
        EpisodeOrderSaveOutcome.Refused or EpisodeOrderSaveOutcome.SaveFailed => "web.item.episodeOrder.saveFailed",
        EpisodeOrderSaveOutcome.RenumberFailed or EpisodeOrderSaveOutcome.RenumberUnconfirmed => "web.item.episodeOrder.applyFailed",
        _ => null,
    };

    public string ChosenOrder => EpisodeOrderText.ChosenOrderLabel(Saved, Draft, Structure);
    public string OrderLabel => Draft.Source == "library"
        ? Text("web.item.episodeOrder.summaryLibrary", ("summary", ChosenOrder)) : ChosenOrder;
    public string FileLabel => EpisodeOrderText.FileOrderLabel(Draft.Files, ChosenOrder);
    public IReadOnlyList<string> FileValues => Draft.Source != "library" && Draft.OrderId.Length > 0
        ? ["tvdb", "tmdb", "order"] : EpisodeOrderText.Providers;

    public IReadOnlyList<EpisodeOrderPickerOption> Sources =>
    [
        new("library", Text("web.item.episodeOrder.source.library", ("provider", EpisodeOrderText.ProviderLabel(LibraryProvider))),
            Text("web.item.episodeOrder.source.libraryBody", ("provider", EpisodeOrderText.ProviderLabel(LibraryProvider)),
                ("other", EpisodeOrderText.ProviderLabel(EpisodeOrderText.OtherProvider(LibraryProvider))))),
        .. EpisodeOrderText.Providers.Select(provider => new EpisodeOrderPickerOption(provider, EpisodeOrderText.ProviderLabel(provider),
            Text(provider == "tvdb" ? "web.item.episodeOrder.source.tvdbBody" : "web.item.episodeOrder.source.tmdbBody"),
            Saved.Providers.Any(entry => entry.Provider == provider))),
    ];

    public IReadOnlyList<EpisodeOrderPickerOption> Orders => EpisodeOrderText.OrdersOf(Saved, Draft, Structure).Orders
        .Select(order => new EpisodeOrderPickerOption(order.IsDefault ? "" : order.Id,
            order.IsDefault ? Text("web.item.episodeOrder.order.defaultName") : order.Name, OrderMeta(order), Draft.Source != "library")).ToArray();

    public string? SelectedOrder => EpisodeOrderText.OrdersOf(Saved, Draft, Structure).Selected is { } selected
        ? selected.IsDefault ? "" : selected.Id : null;

    public string OrderHelp
    {
        get
        {
            var entry = EpisodeOrderText.OrdersOf(Saved, Draft, Structure).Entry;
            return Text(entry switch
            {
                { Failed: true } => "web.item.episodeOrder.order.failed",
                { Supported: false } => "web.item.episodeOrder.order.unsupported",
                _ when Draft.Source == "library" => "web.item.episodeOrder.order.helpLibrary",
                _ => "web.item.episodeOrder.order.help",
            });
        }
    }

    private static string OrderMeta(EpisodeOrderOption order)
    {
        var meta = new List<string> { Text(order.Kind switch
        {
            "aired" => "web.item.episodeOrder.kind.aired",
            "dvd" => "web.item.episodeOrder.kind.dvd",
            "absolute" => "web.item.episodeOrder.kind.absolute",
            "digital" => "web.item.episodeOrder.kind.digital",
            "story_arc" => "web.item.episodeOrder.kind.storyArc",
            "production" => "web.item.episodeOrder.kind.production",
            "tv" => "web.item.episodeOrder.kind.tv",
            _ => "web.item.episodeOrder.kind.alternate",
        }) };
        if (order.SeasonCount > 0) meta.Add(Text("web.item.episodeOrder.order.seasons", ("count", order.SeasonCount)));
        if (order.EpisodeCount > 0) meta.Add(Text("web.item.episodeOrder.order.episodes", ("count", order.EpisodeCount)));
        return string.Join(" · ", meta);
    }

    public IReadOnlyList<EpisodeOrderPickerOption> Layouts =>
    [
        new("seasons", Text("web.item.episodeOrder.layout.seasons"), Text("web.item.episodeOrder.layout.seasonsBody",
            ("provider", EpisodeOrderText.ProviderLabel(Structure)))),
        new("absolute", Text("web.item.episodeOrder.layout.absolute"), Text("web.item.episodeOrder.layout.absoluteBody")),
        new("custom", Text("web.item.episodeOrder.layout.custom"), Text("web.item.episodeOrder.layout.customBody")),
    ];

    public string? TitleMatchText => EpisodeOrderText.FitOf(Fits, Draft.Files, Structure) is { TitledFiles: > 0 } fit
        ? Text("web.item.episodeOrder.files.titlesMatch", ("matches", fit.TitleMatches), ("titled", fit.TitledFiles)) : null;

    public EpisodeOrderFitBadge? Badge(string? files = null)
    {
        if (Fits is not { FileCount: > 0 } fits) return null;
        var fit = EpisodeOrderText.FitOf(fits, files ?? Draft.Files, Structure);
        if (files != null && fit == null) return null;
        var matched = files == null ? fits.MatchedFiles : fit!.MatchedFiles;
        var all = matched == fits.FileCount;
        var text = all ? Text("web.item.episodeOrder.files.fitsAll")
            : Text("web.item.episodeOrder.files.fit", ("matched", matched), ("total", fits.FileCount));
        return new(text, all && EpisodeOrderText.TitleMismatches(fit) == 0);
    }

    public long Unplaced => Fits is { } fits ? Math.Max(0, fits.FileCount - fits.MatchedFiles) : 0;

    private static string Text(string key, params (string Name, object Value)[] args)
        => AppStrings.Get(key, args.ToDictionary(arg => arg.Name, arg => (object?)arg.Value));
}
