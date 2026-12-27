using System.Text.Json.Nodes;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>What a source's page tells its channel section when it opens.</summary>
internal sealed record AdminTvSourceChannelsContext(MonitorAuthorityLease Owner, Page Page, string SourceId, Action SourceChanged);

internal interface IAdminTvSourceChannelsFactory
{
    IAdminTvSourceChannels Create(AdminTvSourceChannelsContext context);
}

/// <summary>The channels a source lists. The page owns the source; the section owns its list, its choice and its writes.</summary>
internal interface IAdminTvSourceChannels : IDisposable
{
    FrameworkElement Root { get; }
    /// <summary>The source and the guide sources as the server last answered them. Called again after every read.</summary>
    void Show(JsonObject source, IReadOnlyList<JsonObject> guideSources);
    /// <summary>A lineup or guide event can change rows without changing source counts.</summary>
    void LineupChanged();
    /// <summary>A refresh started on the page ended and added channels.</summary>
    void ChannelsAdded();
    /// <summary>The source was just added and has been read: read its guides once, without being asked.</summary>
    void MatchNow();
}
