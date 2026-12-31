using System.Text.Json.Nodes;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>What a virtual channel's page tells the schedule section when it opens.</summary>
/// <param name="Airing">The channel is on, with files found for it, and past its start.</param>
public sealed record AdminTvScheduleStart(MonitorAuthorityLease Owner, string? ChannelId, JsonObject? StoredRule, bool Airing);

/// <summary>What a reload after a conflict did to the schedule, each part already named for display.</summary>
public sealed record AdminTvScheduleRebased(IReadOnlyList<string> Updated, IReadOnlyList<string> Kept, IReadOnlyList<string> Overwrites);

/// <summary>
/// What a virtual channel plays, as the page's Save sees it. The schedule section of the page (<c>IAdminTvScheduleSection</c>) is behind it; where
/// there is none the channel is saved without touching its rule.
/// </summary>
public interface IAdminTvScheduleDraft : IDisposable
{
    event Action? Changed;
    /// <summary>A save would change the stored rule.</summary>
    bool Dirty { get; }
    /// <summary>For a channel not created yet: the draft differs from what it started with.</summary>
    bool Touched { get; }
    /// <summary>Nothing is named to play: the server refuses such a rule.</summary>
    bool SelectsNothing { get; }
    /// <summary>The check of the selected libraries, or null once it succeeds or fails.</summary>
    Task? PendingLibraries { get; }
    bool AllLibrariesGone { get; }
    /// <summary>"Collection order" is chosen and the picks no longer allow it.</summary>
    bool OrderUnavailable { get; }
    /// <summary>The body of the rule to store, or null when there is none to send.</summary>
    JsonObject? WriteBody();
    /// <summary>The channel's rule was stored: it is the baseline now and nothing is unsaved.</summary>
    void Adopt(string channelId, JsonObject? storedRule, bool airing);
    void Discard();
    AdminTvScheduleRebased Rebase(JsonObject? latestRule, bool airing);
    /// <summary>Refusals of the last save by rule member, without the <c>body.</c> or <c>schedule_rule.</c> prefix.</summary>
    void ShowRefusals(IReadOnlyDictionary<string, string> refusals);
    void SetBusy(bool busy);
}
