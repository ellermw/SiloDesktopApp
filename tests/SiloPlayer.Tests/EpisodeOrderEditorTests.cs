using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public sealed class EpisodeOrderEditorTests
{
    private static readonly EpisodeOrderOption Default = new("aired", "Provider default", "aired", null, 2, 10, true);
    private static readonly EpisodeOrderOption Alternate = new("dvd", "DVD Order", "dvd", null, 2, 10, false);
    private static AdminEpisodeOrder Initial => new(new(), true, "tvdb", "", [new("tvdb", true, false, [Default, Alternate])]);
    private static EpisodeOrderEditorState Editor() => new(new(Initial, "\"1\""));
    private static AdminCustomSeasons Fits(params EpisodeOrderFileFit[] variants) => new(false, new(), "tvdb", [],
        FileCount: 6, MatchedFiles: 6, UnmatchedFiles: [], FileOrderFits: variants);

    [Fact]
    public void PickerAvailabilityDefaultsAndHelpFollowTheProviderResponse()
    {
        using var locale = English();
        var editor = Editor();
        Assert.Equal("TVDB aired order (library default)", editor.OrderLabel);
        Assert.Equal("Library default · TVDB", editor.Sources[0].Label);
        Assert.False(editor.Sources.Single(source => source.Value == "tmdb").Enabled);
        Assert.All(editor.Orders, option => Assert.False(option.Enabled));
        Assert.Equal("Pick TVDB or TMDB under Source to choose another order.", editor.OrderHelp);
        editor.ChooseSource("tmdb");
        Assert.Equal("library", editor.Draft.Source);
        editor.ChooseSource("tvdb");
        Assert.Equal("Aired order", editor.Orders[0].Label);
        Assert.Equal("", editor.SelectedOrder);
        Assert.Equal("DVD · 2 seasons · 10 episodes", editor.Orders[1].Help);
        Assert.Equal(["tvdb", "tmdb"], editor.FileValues);
        Assert.Equal("Where seasons, episode numbers and titles come from.", editor.OrderHelp);
        editor.ChooseOrder("dvd");
        Assert.Equal(["tvdb", "tmdb", "order"], editor.FileValues);
        Assert.Equal("TVDB \u201cDVD Order\u201d", editor.FileLabel);
        Assert.True(editor.ShowFiles);
        Assert.True(editor.CanApply);
    }

    [Theory]
    [InlineData(false, false, "This provider's plugin offers only its default order.")]
    [InlineData(true, true, "Couldn't load this provider's orders. Try again later.")]
    public void ProviderStatusHasPriorityOverLibraryHelp(bool failed, bool supported, string expected)
    {
        using var locale = English();
        var editor = new EpisodeOrderEditorState(new(Initial with { Providers = [new("tvdb", supported, failed, [Default])] }, "\"1\""));
        Assert.Equal(expected, editor.OrderHelp);
    }

    [Fact]
    public void AutomaticFileNamingIgnoresSupersededFitsAndKeepsExplicitChoices()
    {
        var editor = Editor();
        editor.ChooseSource("tvdb");
        var first = editor.FitBasis;
        editor.ChooseOrder("dvd");
        Assert.Equal("order", editor.Draft.Files);
        var fresh = Fits(new("tmdb", 6, 6, 6), new("order", 6, 6, 4));
        editor.AcceptFits(first, fresh);
        Assert.Null(editor.Fits);
        editor.AcceptFits(editor.FitBasis, fresh);
        Assert.Equal("tmdb", editor.Draft.Files);
        Assert.Null(editor.Fits);
        editor.ChooseFiles("tvdb");
        editor.ChooseOrder("");
        editor.ChooseOrder("dvd");
        editor.AcceptFits(editor.FitBasis, fresh);
        Assert.Equal("tvdb", editor.Draft.Files);
        Assert.True(editor.ShowFiles);
    }

    [Fact]
    public void FitBadgeUsesTitleAgreementForItsToneEvenWhenEveryFileWasPlaced()
    {
        using var locale = English();
        var editor = Editor();
        var fits = Fits(new("", 6, 6, 4), new("tmdb", 5, 5, 5));
        editor.AcceptFits(editor.FitBasis, fits);
        Assert.Equal(new EpisodeOrderFitBadge("Every file placed", false), editor.Badge());
        Assert.Equal("4 of 6 file titles match", editor.TitleMatchText);
        Assert.Equal(new EpisodeOrderFitBadge("5 of 6 files placed", false), editor.Badge("tmdb"));
        editor.AcceptFits(editor.FitBasis, fits with { FileOrderFits = [new("", 6, 6, 6)] });
        Assert.Equal(new EpisodeOrderFitBadge("Every file placed", true), editor.Badge());
        editor.AcceptFits(editor.FitBasis, fits with { MatchedFiles = 4 });
        Assert.Equal(2, editor.Unplaced);
    }

    [Fact]
    public void FitStatisticsAreHiddenUntilTheNewOrderHasItsOwnPreview()
    {
        using var locale = English();
        var editor = Editor();
        editor.ChooseSource("tvdb");
        var aired = editor.FitBasis;
        var airedFit = Fits(new("", 4, 4, 4), new("tmdb", 6, 6, 6)) with { MatchedFiles = 4 };
        editor.AcceptFits(aired, airedFit);
        editor.ChooseLayout("absolute");
        Assert.Same(airedFit, editor.Fits);
        Assert.NotNull(editor.Badge());
        Assert.NotNull(editor.TitleMatchText);
        Assert.Equal(2, editor.Unplaced);

        editor.ChooseOrder("dvd");
        editor.AcceptFits(aired, airedFit);
        Assert.Null(editor.Fits);
        Assert.Null(editor.Badge());
        Assert.Null(editor.Badge("tmdb"));
        Assert.Null(editor.TitleMatchText);
        Assert.Equal(0, editor.Unplaced);

        editor.AcceptFits(editor.FitBasis, Fits(new EpisodeOrderFileFit("order", 6, 6, 6)));
        Assert.Equal(new EpisodeOrderFitBadge("Every file placed", true), editor.Badge());
        Assert.Equal("6 of 6 file titles match", editor.TitleMatchText);
    }

    [Fact]
    public void ApplyRequiresAChangedSupportedLayoutAndObservedValidator()
    {
        var editor = Editor();
        Assert.False(editor.CanApply);
        Assert.True(editor.Layouts.Single(option => option.Value == "custom").Enabled);
        editor.ChooseLayout("custom");
        Assert.True(editor.Changed);
        Assert.Equal("custom", editor.Choice.Layout);
        Assert.False(editor.CanApply);
        editor.ChooseLayout("absolute");
        Assert.True(editor.CanApply);
        Assert.Equal(new EpisodeOrderChoice(Layout: "absolute"), editor.Choice);
        editor.ChooseLayout("seasons");
        Assert.False(editor.CanApply);
        var savedArrangement = new EpisodeOrderEditorState(new(Initial with { Choice = new(Layout: "custom") }, null));
        Assert.Equal("custom", savedArrangement.Draft.Layout);
        savedArrangement.ChooseLayout("seasons");
        Assert.True(savedArrangement.Changed);
        Assert.False(savedArrangement.CanApply);
    }

    [Fact]
    public void AProposedBaseChangeDoesNotReplaceTheDraftAndStoredCustomUsesItsOwnBase()
    {
        var editor = Editor();
        var proposed = editor.Copy();
        proposed.ChooseLayout("custom");
        proposed.OpenStoredArrangement(new("tvdb", "dvd", "tmdb", "custom"));
        Assert.Equal(new(), editor.Choice);
        Assert.Equal(new EpisodeOrderChoice("tvdb", "dvd", "tmdb", "custom"), proposed.Choice);
        Assert.True(proposed.ShowFiles);
        Assert.False(proposed.CanApply);
    }

    [Theory]
    [InlineData("tvdb", "dvd")]
    [InlineData("", "")]
    public void StoredArrangementMatchesFitBasisWithExplicitStructureFileOrder(string provider, string order)
    {
        var choice = new EpisodeOrderChoice(provider, order, "tvdb", "custom");
        var editor = new EpisodeOrderEditorState(new(Initial with { Choice = choice }, "\"1\""));

        Assert.Equal("", editor.FitBasis.FileOrder);
        Assert.True(editor.MatchesFitBasis(choice));
        Assert.False(editor.MatchesFitBasis(choice with { FileOrder = "tmdb" }));
    }

    [Fact]
    public void ConflictRetainsTheDraftAndAdoptsTheLatestOrderAndValidator()
    {
        var editor = Editor();
        editor.ChooseLayout("absolute");
        var draft = editor.Choice;
        editor.BeginSave();
        editor.ObserveSave(new(EpisodeOrderSaveOutcome.Conflict, "\"2\""));
        Assert.Equal(EpisodeOrderSaveOutcome.Conflict, editor.Notice);
        Assert.False(editor.HasConflictOrder);
        Assert.Equal(draft, editor.Choice);
        Assert.Equal("\"2\"", editor.ETag);
        editor.ObserveConflictOrder(new(Initial with { Choice = new("tvdb", "dvd"), Inherited = false, OrderName = "DVD Order" }, "\"3\""));
        Assert.True(editor.HasConflictOrder);
        Assert.Equal("DVD Order", editor.Saved.OrderName);
        Assert.Equal("\"3\"", editor.ETag);
        Assert.Equal(draft, editor.Choice);
        Assert.True(editor.CanApply);
        editor.BeginSave();
        Assert.Null(editor.Notice);
        Assert.False(editor.HasConflictOrder);
    }

    [Fact]
    public void SavedNotAppliedKeepsTheDraftAndTheReturnedValidator()
    {
        var editor = Editor();
        editor.ChooseLayout("absolute");
        editor.ObserveSave(new(EpisodeOrderSaveOutcome.SavedNotApplied, "\"4\""));
        Assert.Equal(EpisodeOrderSaveOutcome.SavedNotApplied, editor.Notice);
        Assert.Equal("\"4\"", editor.ETag);
        Assert.Equal("absolute", editor.Choice.Layout);
    }

    [Theory]
    [InlineData(EpisodeOrderSaveOutcome.Refused, "web.item.episodeOrder.saveFailed")]
    [InlineData(EpisodeOrderSaveOutcome.SaveFailed, "web.item.episodeOrder.saveFailed")]
    [InlineData(EpisodeOrderSaveOutcome.RenumberFailed, "web.item.episodeOrder.applyFailed")]
    [InlineData(EpisodeOrderSaveOutcome.RenumberUnconfirmed, "web.item.episodeOrder.applyFailed")]
    [InlineData(EpisodeOrderSaveOutcome.Conflict, null)]
    [InlineData(EpisodeOrderSaveOutcome.SavedNotApplied, null)]
    [InlineData(EpisodeOrderSaveOutcome.NotSupported, null)]
    [InlineData(EpisodeOrderSaveOutcome.Applied, null)]
    public void AssignsEachOutcomeItsWebMessageOrInlineState(EpisodeOrderSaveOutcome outcome, string? expected)
        => Assert.Equal(expected, EpisodeOrderEditorState.FailureKey(outcome));

    private static IDisposable English() =>
        AppStrings.UseForCurrentFlow(LocaleService.Shared.Create(AppLocaleResolution.Resolve(null, ["en-US"], "en-US")));
}
