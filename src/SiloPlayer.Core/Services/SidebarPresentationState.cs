namespace SiloPlayer.Core.Services;

/// <summary>The desktop pane width belongs to the viewer. Visiting a route must never move it.</summary>
public sealed class SidebarPresentationState
{
    public bool BrowsingOpen { get; set; } = true;

    public bool Toggle(bool open)
    {
        if (BrowsingOpen == open) return false;
        BrowsingOpen = open;
        return true;
    }
}
