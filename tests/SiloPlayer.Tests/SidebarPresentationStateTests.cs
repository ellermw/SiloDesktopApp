using SiloPlayer.Core.Services;

public sealed class SidebarPresentationStateTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlyAnExplicitChangeNeedsPersistence(bool open)
    {
        var state = new SidebarPresentationState { BrowsingOpen = open };
        Assert.False(state.Toggle(open));
        Assert.Equal(open, state.BrowsingOpen);
        Assert.True(state.Toggle(!open));
        Assert.Equal(!open, state.BrowsingOpen);
        Assert.False(state.Toggle(!open));
    }
}
