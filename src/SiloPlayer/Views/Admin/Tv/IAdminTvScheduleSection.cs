// src/SiloPlayer/Views/Admin/Tv/IAdminTvScheduleSection.cs  (identical in units page and schedule)
using System.Text.Json.Nodes;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>What a virtual channel's page tells its schedule section when it opens.</summary>
internal sealed record AdminTvScheduleContext(MonitorAuthorityLease Owner, string? ChannelId, JsonObject? StoredRule, bool Airing, string? Preset);

/// <summary>The channel as it is typed now, for the preview's guide row.</summary>
internal sealed record AdminTvScheduleChannel(string Name, string Number, string? Color, string? LogoUrl, string ProgramKind, int GuideMinSeconds);

/// <summary>What a reload after a conflict did to the section, each part already named for display.</summary>
internal sealed record AdminTvScheduleRebase(IReadOnlyList<string> Updated, IReadOnlyList<string> Kept, IReadOnlyList<string> Overwrites);

internal interface IAdminTvScheduleSectionFactory
{
    IAdminTvScheduleSection Create(AdminTvScheduleContext context);
}

/// <summary>What a virtual channel plays and how, with its live preview. The page owns saving; the section owns the draft.</summary>
internal interface IAdminTvScheduleSection : IDisposable
{
    FrameworkElement Root { get; }
    event Action? Changed;
    /// <summary>A save would change the stored rule.</summary>
    bool Dirty { get; }
    /// <summary>For a channel not created yet: the draft differs from what its preset started with.</summary>
    bool Touched { get; }
    /// <summary>No show, collection, library or finished rule is named: the server refuses such a rule.</summary>
    bool SelectsNothing { get; }
    Task? PendingLibraries { get; }
    bool AllLibrariesGone { get; }
    /// <summary>"Collection order" is chosen and the picks no longer allow it.</summary>
    bool OrderUnavailable { get; }
    /// <summary>The body of the rule to store, or null when there is none to send.</summary>
    JsonObject? WriteBody();
    /// <summary>The channel was read or written: its rule is the baseline now and nothing is unsaved.</summary>
    void Adopt(string channelId, JsonObject? storedRule, bool airing);
    void Discard();
    AdminTvScheduleRebase Rebase(JsonObject? latestRule, bool airing);
    void ShowChannel(AdminTvScheduleChannel channel);
    string FormatTime(DateTimeOffset at);
    /// <summary>Refusals of the last save by rule member, without the <c>body.</c> or <c>schedule_rule.</c> prefix.</summary>
    void ShowRefusals(IReadOnlyDictionary<string, string> refusals);
    void SetBusy(bool busy);
    /// <summary>Puts focus on the one value the preset leaves to choose; false when that is the channel's name.</summary>
    bool FocusStart();
    void FocusSources();
    void FocusLibraries();
}
