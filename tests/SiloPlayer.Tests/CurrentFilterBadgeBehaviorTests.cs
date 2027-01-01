using SiloPlayer.Core.Models.Collections;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public sealed class CurrentFilterBadgeBehaviorTests
{
    [Fact]
    public void BlankEditorRowsNeitherCountNorHideRemovableBounds()
    {
        var blank = new QueryRule { Field = "genre", Op = "is", Value = "" };
        var query = new QueryDefinition { Groups = [new() { Rules = [blank] }] };
        Assert.Empty(CatalogFilterBadges.CreatePopulated(query, "movie", out var count));
        Assert.Equal(0, count);

        query.Groups[0].Rules.Add(new() { Field = "year", Op = "gte", Value = 2000 });
        query.Groups[0].Rules.Add(new() { Field = "year", Op = "lte", Value = 2009 });
        var range = Assert.Single(CatalogFilterBadges.CreatePopulated(query, "movie", out count));
        Assert.Equal(1, count);
        range.Remove();
        Assert.Same(blank, Assert.Single(Assert.Single(query.Groups).Rules));
        Assert.Empty(QueryEditing.PopulatedGroups(query));
    }

    [Fact]
    public void OneDisplayPassCountsCombinedBoundsAndOpaqueRules()
    {
        var query = new QueryDefinition { Groups = [new() { Rules = [
            new() { Field = "year", Op = "gte", Value = 1980 },
            new() { Field = "year", Op = "lte", Value = 1999 },
            new() { Field = "genre", Op = "is", Value = "Crime" }
        ] }] };
        var badges = CatalogFilterBadges.Create(query, "movie", out var count);
        Assert.Equal(2, count);
        Assert.Equal(count, badges.Count);
        query.Groups[0].Rules.Add(new() { Field = "unknown", Op = "fixture", Value = "opaque" });
        Assert.Empty(CatalogFilterBadges.Create(query, "movie", out count));
        Assert.Equal(4, count);
    }

    [Fact]
    public void ComplexRulesHaveNoMisleadingGuidedBadges()
    {
        var query = new QueryDefinition { Groups = [new() { Rules = [new() { Field = "genre", Op = "is_not", Value = "Crime" }, new() { Field = "fixture_unknown", Op = "fixture_op", Value = "Retain me" }] }] };
        Assert.Empty(CatalogFilterBadges.Create(query));
        Assert.Equal(2, CatalogFilterBadges.ActiveCount(query));
        Assert.Equal(2, query.Groups[0].Rules.Count);
    }

    [Fact]
    public void UnwatchedIsOneBadgeWhoseRemovalClearsBothPredicates()
    {
        var query = new QueryDefinition { Groups = [new() { Rules = [new() { Field = "watched", Op = "is", Value = false }, new() { Field = "in_progress", Op = "is", Value = false }] }] };
        var badge = Assert.Single(CatalogFilterBadges.Create(query));
        Assert.Equal(1, CatalogFilterBadges.ActiveCount(query));
        badge.Remove(); Assert.Empty(query.Groups);
    }

    [Fact]
    public void RemovingOneOfTwoAlternativeLanguagesKeepsTheOtherInGuided()
    {
        var query = new QueryDefinition { Groups = [new() { Rules = [new() { Field = "genre", Op = "is", Value = "Crime" }] }, new() { Match = "any", Rules = [new() { Field = "original_language", Op = "is", Value = "en" }, new() { Field = "original_language", Op = "is", Value = "fr" }] }] };
        CatalogFilterBadges.Create(query).Single(badge => badge.Label == "Language: English").Remove();
        Assert.Single(query.Groups);
        Assert.Equal(new[] { "genre", "original_language" }, query.Groups[0].Rules.Select(rule => rule.Field));
        Assert.Equal("fr", query.Groups[0].Rules[1].Value);
    }
}
