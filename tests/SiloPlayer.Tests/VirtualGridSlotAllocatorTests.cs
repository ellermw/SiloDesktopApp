using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public class VirtualGridSlotAllocatorTests
{
    [Fact]
    public void ShiftKeepsTheFocusedTitleEvenWhenItsMetadataChanged()
    {
        var slots = new[] { "a", "b", "c", "d" }.Select(id => new MediaItem { ContentId = id }).ToArray();
        var current = Enumerable.Range(10, 4).ToDictionary(index => index, index => slots[index - 10]);
        MediaItem[] next = [new() { ContentId = "x" }, slots[0], new() { ContentId = "b", Title = "Renamed" }, slots[2]];

        var result = VirtualGridSlotAllocator.Assign(slots, current, 10, 13, slot => slot, index => next[index - 10], focusedIndex: 11);

        Assert.Same(slots[3], result[10]);
        Assert.Same(slots[0], result[11]);
        Assert.Same(slots[1], result[12]);
        Assert.Same(slots[2], result[13]);
    }

    [Fact]
    public void RemovedFocusedTitleKeepsItsPositionInsteadOfMovingToTheEnteringEdge()
    {
        var slots = new[] { "a", "b", "c", "d" }.Select(id => new MediaItem { ContentId = id }).ToArray();
        var current = Enumerable.Range(10, 4).ToDictionary(index => index, index => slots[index - 10]);
        MediaItem[] next = [slots[0], slots[2], slots[3], new() { ContentId = "e" }];

        var result = VirtualGridSlotAllocator.Assign(slots, current, 10, 13, slot => slot, index => next[index - 10], focusedIndex: 11);

        Assert.Same(slots[0], result[10]);
        Assert.Same(slots[1], result[11]);
        Assert.Same(slots[3], result[12]);
        Assert.Same(slots[2], result[13]);
    }

    [Fact]
    public void GrowingRangeBeforeRetainedCardsDoesNotExhaustSmallCreationBatch()
    {
        var slots = Enumerable.Range(0, 44).Select(_ => new object()).ToArray();
        var current = Enumerable.Range(96, 40).ToDictionary(index => index, index => slots[index - 96]);
        var result = VirtualGridSlotAllocator.Assign(slots, current, 76, 209);
        Assert.Equal(44, result.Count);
        Assert.Equal(44, result.Values.Distinct().Count());
        foreach (var (index, slot) in current) Assert.Same(slot, result[index]);
        Assert.Equal(new[] { 76, 77, 78, 79 }, result.Keys.Where(index => index < 96).Order().ToArray());
    }

    [Fact]
    public void DisjointWindowReusesOnlyExistingSlots()
    {
        var slots = Enumerable.Range(0, 4).Select(_ => new object()).ToArray();
        var current = Enumerable.Range(0, 4).ToDictionary(index => index, index => slots[index]);
        var result = VirtualGridSlotAllocator.Assign(slots, current, 100, 199);
        Assert.Equal(new[] { 100, 101, 102, 103 }, result.Keys.ToArray());
        Assert.Equal(slots, result.Values.ToArray());
    }

    [Fact]
    public void SmallerWindowRetainsIdentityWithoutAssigningHiddenSlots()
    {
        var slots = Enumerable.Range(0, 8).Select(_ => new object()).ToArray();
        var current = Enumerable.Range(0, 8).ToDictionary(index => index, index => slots[index]);
        var result = VirtualGridSlotAllocator.Assign(slots, current, 3, 5);
        Assert.Equal(3, result.Count);
        foreach (var (index, slot) in result) Assert.Same(slots[index], slot);
    }
}
