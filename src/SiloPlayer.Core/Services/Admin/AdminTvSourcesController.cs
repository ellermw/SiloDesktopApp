using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using Health = SiloPlayer.Core.Services.Admin.AdminTvSourceHealth;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourcesText;

namespace SiloPlayer.Core.Services.Admin;

public enum AdminTvSourcesTab { Channels, Guides, Watching, Playback }

/// <summary>A source or a guide source in its list.</summary>
/// <param name="Badge">What kind it is; a guide source has none.</param>
/// <param name="AddressHidden">What follows <paramref name="Address"/>, muted: the part that is not shown.</param>
public sealed record AdminTvSourceRow(string Id, string Href, string Name, bool Enabled, string? Badge, string? Address, string? AddressHidden, string Facts,
    IReadOnlyList<AdminTvSourceLine> State)
{
    public string SwitchLabel => Text.T("live.sources.enable", ("name", Name));
}

/// <summary>A source whose refresh is held, for the notice above the lists.</summary>
public sealed record AdminTvHeldSource(string Name, string Href, string Text);

/// <summary>
/// Live › Sources (WebUI <c>AdminTvSources</c>): the two lists with their switches, the notices, the setup steps, the dialog that adds a source, and
/// the panels of the last two tabs.
/// </summary>
public sealed class AdminTvSourcesController(AdminTvSourcesApi api, AdminTvSourcesStore store, AdminMonitorAuthority authority, TimeProvider? time = null)
    : AdminTvSourcesModel(api, store, authority, time)
{
    private bool _switching;
    private AdminTvSourcesWatching? _watching;

    // --- The tabs -----------------------------------------------------------------

    public static AdminTvSourcesTab TabOf(string? value) => value switch
    {
        "guides" => AdminTvSourcesTab.Guides,
        "watching" => AdminTvSourcesTab.Watching,
        "playback" => AdminTvSourcesTab.Playback,
        _ => AdminTvSourcesTab.Channels,
    };

    /// <summary>The tab's name in the page's address; the first has none.</summary>
    public static string? ValueOf(AdminTvSourcesTab tab) => tab switch
    {
        AdminTvSourcesTab.Guides => "guides",
        AdminTvSourcesTab.Watching => "watching",
        AdminTvSourcesTab.Playback => "playback",
        _ => null,
    };

    public static string TitleOf(AdminTvSourcesTab tab) => Text.T(tab switch
    {
        AdminTvSourcesTab.Guides => "setup.guideTab",
        AdminTvSourcesTab.Watching => "setup.watching",
        AdminTvSourcesTab.Playback => "live.performance.title",
        _ => "nav.channels",
    });

    public AdminTvSourcesTab Tab { get; private set; }

    /// <summary>The number beside a tab's name; null where there is none, or not yet.</summary>
    public int? CountOf(AdminTvSourcesTab tab) => tab switch
    {
        AdminTvSourcesTab.Channels => Store.Sources.Value?.Count,
        AdminTvSourcesTab.Guides => Store.Guides.Value?.Count,
        AdminTvSourcesTab.Watching => _watching?.Ingests.Count ?? 0,
        _ => null,
    };

    public void SetTab(AdminTvSourcesTab tab)
    {
        if (tab == Tab) return;
        Tab = tab;
        SyncPanels();
        Raise();
    }

    /// <summary>What the page's button adds on this tab; null where it has none.</summary>
    public AdminTvNewSourceKind? OffersAdd => IsNotInBuild ? null : Tab switch
    {
        AdminTvSourcesTab.Channels => AdminTvNewSourceKind.Tuner,
        AdminTvSourcesTab.Guides => AdminTvNewSourceKind.Guide,
        _ => null,
    };

    /// <summary>What is being watched, while its tab is shown.</summary>
    public AdminTvSourcesStreamsPanel? Streams { get; private set; }
    /// <summary>How channels have played, while its tab is shown or a delay is being saved.</summary>
    public AdminTvSourcesPlaybackPanel? Playback { get; private set; }

    private void SyncPanels()
    {
        if (Owner is not { IsCurrent: true } owner || IsNotInBuild)
        {
            ClosePanels();
            return;
        }
        if (Tab != AdminTvSourcesTab.Watching) { Streams?.Dispose(); Streams = null; }
        else Streams ??= new(this, owner, _watching!);
        if (Tab == AdminTvSourcesTab.Playback) Playback ??= new(this, owner);
        else if (Playback is { IsSaving: false }) { Playback.Dispose(); Playback = null; }
    }

    internal void DelaySettled()
    {
        SyncPanels();
        Raise();
    }

    private void ClosePanels()
    {
        Streams?.Dispose();
        Streams = null;
        Playback?.Dispose();
        Playback = null;
    }

    // --- Opening ------------------------------------------------------------------

    /// <param name="adding">The dialog the page's address opens it with.</param>
    public void Open(AdminTvSourcesTab tab = AdminTvSourcesTab.Channels, AdminTvNewSourceKind? adding = null)
    {
        OpenOwner();
        Tab = tab;
        _watching = new(Store, OnShared, !Shown);
        SyncPanels();
        if (adding is { } kind) StartAdding(kind);
        Raise();
    }

    /// <summary><c>?add=tuner</c>, <c>playlist</c> or <c>guide</c>.</summary>
    public static AdminTvNewSourceKind? AddingOf(string? value) => value switch
    {
        "tuner" => AdminTvNewSourceKind.Tuner,
        "playlist" => AdminTvNewSourceKind.Playlist,
        "guide" => AdminTvNewSourceKind.Guide,
        _ => null,
    };

    /// <summary>A build without the live part answers every list the same way: one notice in place of the page, and no retry.</summary>
    public bool IsNotInBuild => Store.Sources.IsNotInBuild || Store.Guides.IsNotInBuild;

    /// <summary>
    /// Something that decides how the page is laid out was not answered yet. The page shows its placeholders until then, so that no notice and no
    /// setup card is put in above the lists later.
    /// </summary>
    public bool IsOpening => !IsNotInBuild && !(Store.Settings.Answered && Store.Sources.Answered && Store.Guides.Answered);

    // --- The lists ----------------------------------------------------------------

    /// <summary>The channel sources, or null before the first answer.</summary>
    public IReadOnlyList<AdminTvSourceRow>? Sources => Store.Sources.Value?.Select(source => Row(source, AdminTvSourcesLinks.Source(source.Id), Health.KindText(source))).ToArray();
    public IReadOnlyList<AdminTvSourceRow>? Guides => Store.Guides.Value?.Select(source => Row(source, AdminTvSourcesLinks.Guide(source.Id), null)).ToArray();
    /// <summary>The last read of the list failed. The rows of the one before it stay.</summary>
    public bool SourcesFailed => Store.Sources.Error != null;
    public bool GuidesFailed => Store.Guides.Error != null;
    public Task RetrySourcesAsync() => Store.Sources.ReadAgainAsync();
    public Task RetryGuidesAsync() => Store.Guides.ReadAgainAsync();

    private AdminTvSourceRow Row(AdminTvAnySource source, string href, string? badge)
    {
        var address = Health.Address(source);
        return new(source.Id, href, source.Name, source.Enabled, badge, address?.Text, address?.Hidden, Health.RowFacts(source), Health.RowState(source, ImportDir));
    }

    /// <summary>That live channels are off. Without a source there is nothing for the notice to be about: the setup steps say what to turn on.</summary>
    public IReadOnlyList<(string Text, string? Tag)>? ListOffNotice => Store.Sources.Value is { Count: 0 } ? null : OffNotice;

    /// <summary>
    /// The sources that hold a refresh. Nothing applies one by itself, so the page names each, what it read, and leads to where it can be applied.
    /// </summary>
    public IReadOnlyList<AdminTvHeldSource> HeldSources =>
    [
        .. (Store.Sources.Value ?? []).Select(source => (Source: (AdminTvAnySource)source, Href: AdminTvSourcesLinks.Source(source.Id)))
            .Concat((Store.Guides.Value ?? []).Select(source => (Source: (AdminTvAnySource)source, Href: AdminTvSourcesLinks.Guide(source.Id))))
            .Where(row => Health.Held(row.Source) != null)
            .Select(row => new AdminTvHeldSource(row.Source.Name, row.Href, Health.HeldText(Health.Held(row.Source)!))),
    ];

    /// <summary>What is left to set up, or null when nothing is or it is not known yet.</summary>
    public IReadOnlyList<AdminTvSetupStep>? SetupSteps => Settings is { } settings && Store.Sources.Value is { } sources && Store.Guides.Value is { } guides
        ? AdminTvSetupSteps.For(settings, sources, guides) : null;

    // --- Turning one on or off ------------------------------------------------------

    /// <summary>A switch is on its way, and the lists after it: no other switch is taken.</summary>
    public bool IsSwitching => _switching;
    public override bool IsWriting => _switching || Adding is { IsWorking: true } || Streams is { IsStopping: true } || Playback is { IsSaving: true };
    /// <summary>The question about a channel source, while it is asked.</summary>
    public AdminTvSourceSwitch? Asking { get; private set; }

    /// <summary>Asks before a channel source is turned on or off: on publishes its channels, off ends its streams.</summary>
    public void AskSwitch(string id, bool enable)
    {
        if (_switching || Asking != null || Owner is not { IsCurrent: true } || Store.Sources.Value?.FirstOrDefault(source => source.Id == id) is not { } source) return;
        Asking = new(Store, source, enable, OnShared, !Shown);
        Raise();
    }

    public void CloseSwitch()
    {
        if (Asking is not { Working: false } asking) return;
        asking.Dispose();
        Asking = null;
        Raise();
    }

    public async Task ConfirmSwitchAsync()
    {
        if (Asking is not { Working: false } asking || Owner is not { IsCurrent: true } owner) return;
        asking.Working = true;
        var landed = await SwitchAsync(owner, () => Api.UpdateSourceAsync(owner, asking.Source, Enabled(asking.Enable), owner.Token));
        asking.Working = false;
        if (landed && asking.Enable) _ = WarnSharedNumbersAsync(owner, asking.Source.Id);
        if (ReferenceEquals(Asking, asking)) CloseSwitch();
    }

    /// <summary>A guide source is switched at once.</summary>
    public async Task SwitchGuideAsync(string id, bool enable)
    {
        if (Owner is not { IsCurrent: true } owner || Store.Guides.Value?.FirstOrDefault(source => source.Id == id) is not { } source) return;
        await SwitchAsync(owner, () => Api.UpdateGuideSourceAsync(owner, source, Enabled(enable), owner.Token));
    }

    internal static JsonObject Enabled(bool enabled) => new() { ["enabled"] = enabled };

    /// <summary>Writes under the validator the row was listed with, and reads the lists again whatever the answer.</summary>
    private async Task<bool> SwitchAsync(MonitorAuthorityLease owner, Func<Task> write)
    {
        if (_switching) return false;
        _switching = true;
        Raise();
        var landed = false;
        try
        {
            await write();
            landed = true;
        }
        catch (Exception error)
        {
            if (owner.IsCurrent)
                Say(AdminTvSourcesToastKind.Error, error is ApiException { StatusCode: 412 } ? Text.T("live.sources.changedElsewhere") : Text.Failure(error));
        }
        if (owner.IsCurrent)
        {
            Store.Invalidate();
            await Task.WhenAll(Store.Sources.ReadAsync(), Store.Guides.ReadAsync());
        }
        // A page left meanwhile, and opened again, has a switch of its own.
        if (!ReferenceEquals(owner, Owner)) return landed;
        _switching = false;
        Raise();
        return landed;
    }

    // --- Adding ---------------------------------------------------------------------

    /// <summary>The dialog that adds a source, while it is open.</summary>
    public AdminTvNewSource? Adding { get; private set; }
    /// <summary>A source was added, and its page is to be opened: the kind, and the id.</summary>
    public event Action<AdminTvNewSourceKind, string>? Added;

    public void StartAdding(AdminTvNewSourceKind kind)
    {
        if (Adding != null || Owner is not { IsCurrent: true } owner) return;
        Adding = new(this, owner, kind);
        Adding.Start();
        Raise();
    }

    /// <summary>The dialog is done: with nothing added, or with what was.</summary>
    internal void FinishAdding(AdminTvNewSource adding, (AdminTvNewSourceKind Kind, string Id)? added)
    {
        if (!ReferenceEquals(adding, Adding)) return;
        Adding = null;
        adding.Dispose();
        Raise();
        if (added is not { } made) return;
        Store.Invalidate();
        Added?.Invoke(made.Kind, made.Id);
    }

    private protected override void SharedChanged()
    {
        SyncPanels();
        Streams?.Follow();
    }

    private protected override void ShownChanged()
    {
        if (_watching != null) _watching.Paused = !Shown;
        if (Asking != null) Asking.Paused = !Shown;
    }

    private protected override void Clear()
    {
        ClosePanels();
        _watching?.Dispose();
        _watching = null;
        Asking?.Dispose();
        Asking = null;
        Adding?.Dispose();
        Adding = null;
        _switching = false;
    }
}
