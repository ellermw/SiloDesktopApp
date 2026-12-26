using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;
namespace SiloPlayer.Tests;
public class HomeRecipePresentationTests
{
    private static readonly AppLocale English = new LocaleService().Create(AppLocaleResolution.Resolve("en", [], "en-US"));
    private static readonly AppLocale German = new LocaleService().Create(AppLocaleResolution.Resolve("de", [], "de-DE"));

    [Fact] public void MostSpecificPresetWinsAndUnmatchedDraftHasNoSelection()
    {
        var common=new GalleryPreset{Key="base",DefaultParams=new(){["genre"]="Drama"}};
        var specific=new GalleryPreset{Key="specific",DefaultParams=new(){["genre"]="Drama",["min_rating"]=8d}};
        var definition=new RecipeDefinition{Presets=[common,specific]};
        Assert.Same(specific,HomeRecipePresentation.FindMatchingPreset(definition,new(){["genre"]="Drama",["min_rating"]=8d}));
        Assert.Null(HomeRecipePresentation.FindMatchingPreset(definition,new(){["genre"]="Comedy"}));
    }
    [Fact] public void PresetSelectionHandlesJsonValuesAndEmptyPresetWithoutMutatingDraft()
    {
        var values=System.Text.Json.JsonSerializer.Deserialize<Dictionary<string,object>>("{\"window\":\"7d\",\"future\":true}")!;
        var definition=new RecipeDefinition{Presets=[new(){Key="empty"},new(){Key="week",DefaultParams=new(){["window"]="7d"}}]};
        Assert.Equal("week",HomeRecipePresentation.FindMatchingPreset(definition,values)!.Key);
        Assert.True(values.ContainsKey("future"));
    }
    [Theory]
    [InlineData("hidden_gems","Rated 7.5+ on TMDB with 100+ votes, and never watched")]
    [InlineData("critically_acclaimed","Rated 8.0+ on TMDB with 500+ votes")]
    [InlineData("forgotten_favorites","Rated 7.0+ on TMDB with 100+ votes, and not watched in the past year")]
    [InlineData("genre_roulette","A different genre every week, rated 6.0+ on TMDB with 100+ votes")]
    [InlineData("short_watches","Movies of 95 minutes or less, rated 6.0+ on TMDB with 100+ votes")]
    [InlineData("recommended_for_you","Picked from your watch history")]
    [InlineData("requested_by_you","What you requested that is now in the library")]
    [InlineData("recently_requested","Everyone's requests, now in the library")]
    public void CurrentProfileDescriptionsSayWhatActuallyQualifies(string type,string expected)
    {
        using var _=AppStrings.UseForCurrentFlow(English);
        Assert.Equal(expected,HomeRecipePresentation.Describe(new(){SectionType=type}));
    }
    [Fact] public void CustomFloorsPlayCountsAndCadenceAreReflected()
    {
        using var _=AppStrings.UseForCurrentFlow(English);
        Assert.Equal("Rated 8.2+ on TMDB with 100+ votes, and watched twice or less",HomeRecipePresentation.Describe(new(){SectionType="hidden_gems",Config=new(){["min_rating"]=8.2,["max_play_count"]=2}}));
        Assert.Equal("A different genre every day, rated 6.5+ on TMDB with 100+ votes",HomeRecipePresentation.Describe(new(){SectionType="genre_roulette",Config=new(){["rotation_cadence"]="daily",["min_rating"]=6.5}}));
    }
    [Fact] public void RenamesAndLibraryScopeKeepTheirMeaning()
    {
        using var _=AppStrings.UseForCurrentFlow(English);
        Assert.Equal("Renamed from Original",HomeRecipePresentation.Describe(new(){Title="Mine",DefaultTitle="Original",SectionType="favorites"}));
        Assert.Equal("Newest movies in this library",HomeRecipePresentation.Describe(new(){SectionType="recently_added",Config=new(){["media_scope"]="movie"}},true));
        Assert.Equal("1 title",HomeRecipePresentation.TitleCount(1));
    }

    // The sentences official #7062 reworded are checked by key, never by their English.
    [Theory]
    [InlineData("continue_watching",null,"ownCwWatching")]
    [InlineData("continue_watching","listening","ownCwListening")]
    [InlineData("continue_watching","reading","ownCwReading")]
    [InlineData("next_up",null,"ownNextUp")]
    [InlineData("next_in_series",null,"ownNextInSeries")]
    [InlineData("watchlist",null,"ownWatchlist")]
    [InlineData("favorites",null,"ownFavorites")]
    [InlineData("requested_by_you",null,"ownRequestedByYou")]
    [InlineData("returning_shows",null,"ownReturningShows")]
    [InlineData("recommended_for_you",null,"ownRecommended")]
    [InlineData("because_you_watched",null,"ownBecauseYouWatched")]
    [InlineData("taste_match",null,"ownTasteMatch")]
    public void PersonalizedRowsUseTheProfileSentenceInTheInterfaceLanguage(string type,string? continueType,string key)
    {
        var row=new SettingsSectionEntry{SectionType=type,Config=continueType==null?null:new(){["continue_type"]=continueType}};
        foreach(var locale in new[]{English,German})
        {
            using var _=AppStrings.UseForCurrentFlow(locale);
            var text=HomeRecipePresentation.Describe(row);
            Assert.Equal(AppStrings.Get("web.home.rows.describe."+key),text);
            Assert.NotEqual("web.home.rows.describe."+key,text);
            Assert.Equal(text,HomeRecipePresentation.Describe(row,true));
        }
    }
    [Theory]
    [InlineData("ebook")]
    [InlineData("audiobook")]
    [InlineData("movie")]
    public void RuleRowsNameTheirScopeFromTheCatalog(string scope)
    {
        using var _=AppStrings.UseForCurrentFlow(English);
        var row=new SettingsSectionEntry{SectionType="custom_filter",Config=new(){["media_scope"]=scope}};
        Assert.Equal(AppStrings.Get("web.home.rows.describe.rulesAll",new Dictionary<string,object?>{["scope"]=scope}),HomeRecipePresentation.Describe(row));
        Assert.Equal(AppStrings.Get("web.home.rows.describe.recentlyAddedLibrary",new Dictionary<string,object?>{["scope"]=scope}),
            HomeRecipePresentation.Describe(new(){SectionType="recently_added",Config=row.Config},true));
    }
    [Fact] public void SharedSentencesRenamesAndCountsFollowTheInterfaceLanguage()
    {
        using var _=AppStrings.UseForCurrentFlow(German);
        Assert.Equal(AppStrings.Get("web.home.rows.describe.genre"),HomeRecipePresentation.Describe(new(){SectionType="genre"}));
        Assert.Equal(AppStrings.Get("web.home.rows.describe.collectionUnknown"),HomeRecipePresentation.Describe(new(){SectionType="collection"}));
        Assert.Equal(AppStrings.Get("web.home.rows.kinds.unknown"),HomeRecipePresentation.Describe(new(){SectionType="from_a_newer_server"}));
        Assert.Equal(AppStrings.Get("web.home.rows.describe.renamedFrom",new Dictionary<string,object?>{["name"]="Original"}),
            HomeRecipePresentation.Describe(new(){Title="Mine",DefaultTitle="Original",SectionType="favorites"}));
        Assert.Equal(AppStrings.Get("web.home.rows.describe.titleCount",new Dictionary<string,object?>{["count"]=20L,["count_text"]="20"}),HomeRecipePresentation.TitleCount(20));
        Assert.NotEqual("20 titles",HomeRecipePresentation.TitleCount(20));
    }
}
