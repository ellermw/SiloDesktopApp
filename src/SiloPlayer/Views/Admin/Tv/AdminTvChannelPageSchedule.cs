using System.Text.Json.Nodes;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>The schedule section on the page, as the controller's Save sees it.</summary>
internal sealed class AdminTvChannelPageSchedule(IAdminTvScheduleSection section) : IAdminTvScheduleDraft
{
    private AdminTvScheduleChannel? _shown;

    internal IAdminTvScheduleSection Section => section;

    public event Action? Changed
    {
        add => section.Changed += value;
        remove => section.Changed -= value;
    }

    public bool Dirty => section.Dirty;
    public bool Touched => section.Touched;
    public bool SelectsNothing => section.SelectsNothing;
    public Task? PendingLibraries => section.PendingLibraries;
    public bool AllLibrariesGone => section.AllLibrariesGone;
    public bool OrderUnavailable => section.OrderUnavailable;
    public JsonObject? WriteBody() => section.WriteBody();
    public void Adopt(string channelId, JsonObject? storedRule, bool airing) => section.Adopt(channelId, storedRule, airing);
    public void Discard() => section.Discard();
    public void ShowRefusals(IReadOnlyDictionary<string, string> refusals) => section.ShowRefusals(refusals);
    public void SetBusy(bool busy) => section.SetBusy(busy);
    public void Dispose() => section.Dispose();

    public AdminTvScheduleRebased Rebase(JsonObject? latestRule, bool airing)
    {
        var rebase = section.Rebase(latestRule, airing);
        return new(rebase.Updated, rebase.Kept, rebase.Overwrites);
    }

    /// <summary>The channel as it is typed now, for the preview's row. It is told only what changed.</summary>
    internal void ShowChannel(AdminTvScheduleChannel channel)
    {
        if (channel == _shown) return;
        _shown = channel;
        section.ShowChannel(channel);
    }
}
