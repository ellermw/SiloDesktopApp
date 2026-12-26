using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using Health = SiloPlayer.Core.Services.Admin.AdminTvSourceHealth;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourcesText;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>The page of one guide source (WebUI <c>AdminTvGuideSourceDetail</c>).</summary>
public sealed class AdminTvGuideSourceEditor(AdminTvSourcesApi api, AdminTvSourcesStore store, AdminMonitorAuthority authority, TimeProvider? time = null)
    : AdminTvRecordEditor<AdminTvGuideSourceRecord, AdminTvGuideSourceDraft>(api, store, authority, time)
{
    private protected override Task<AdminTvGuideSourceRecord> ReadAsync(MonitorAuthorityLease owner, string id, CancellationToken ct) => Api.GuideSourceAsync(owner, id, ct);
    private protected override Task<AdminTvGuideSourceRecord> WriteAsync(MonitorAuthorityLease owner, AdminTvGuideSourceRecord record, JsonObject patch, CancellationToken ct) =>
        Api.UpdateGuideSourceAsync(owner, record, patch, ct);
    private protected override Task DeleteAsync(MonitorAuthorityLease owner, AdminTvGuideSourceRecord record, CancellationToken ct) => Api.DeleteGuideSourceAsync(owner, record, ct);
    private protected override Task<AdminTvSourcesJob> StartRefreshAsync(MonitorAuthorityLease owner, string id, bool force, CancellationToken ct) => Api.RefreshGuideSourceAsync(owner, id, force, ct);
    private protected override IReadOnlyList<AdminTvGuideSourceRecord>? Listed => Store.Guides.Value;
    private protected override AdminTvGuideSourceDraft DraftOf(AdminTvGuideSourceRecord record) => AdminTvGuideSourceDraft.Of(record);
    private protected override IReadOnlyList<AdminTvDraftField<AdminTvGuideSourceDraft>> Fields => AdminTvGuideSourceDraft.Fields;
    private protected override bool EditsDetails(AdminTvGuideSourceDraft draft, AdminTvGuideSourceRecord record) => draft.Patch(record, AdminTvAddressDraft.Keep).Count > 0;
    private protected override bool IsPlaced(string field) => field is "name" or "url" or "file" or "headers" or "allow_private";
    private protected override string DeleteText => Text.T("live.detail.deleteGuideDescription");
    public override AdminTvAddressKind AddressKind => AdminTvAddressKind.Guide;

    public void SetName(string name)
    {
        if (Draft is not { } draft || draft.Name == name) return;
        NameMissing = false;
        Edit(draft with { Name = name }, "name");
    }

    public void SetRefreshEvery(long seconds)
    {
        if (Draft is { } draft) Edit(draft with { RefreshSeconds = seconds });
    }

    public async Task SaveAsync()
    {
        if (Draft is not { } draft || Record == null || IsBusy || HasConflict || Owner is not { IsCurrent: true } owner) return;
        Problem = Address.Problem();
        NameMissing = draft.Name.Trim().Length == 0;
        if (NameMissing || Problem != null)
        {
            Raise();
            AskFocus(NameMissing ? AdminTvSourceField.Name : AdminTvSourceField.Address);
            return;
        }
        var saved = await AttemptAsync(async (lease, current) => await WriteEditsAsync(lease, current, draft.Patch(current, Address)), ofEdits: true);
        if (!IsMine(owner)) return;
        InvalidateLists();
        if (saved)
        {
            Reloaded = null;
            Say(AdminTvSourcesToastKind.Success, Text.T("live.detail.saved"));
        }
        Raise();
        if (saved) AskFocus(AdminTvSourceField.Details);
    }

    /// <summary>A guide source is turned on or off at once: no stream ends with it.</summary>
    public Task SetEnabledAsync(bool enable) => CanSwitch && Record!.Enabled != enable ? SwitchAsync(enable) : Task.CompletedTask;

    public override string? StatusNotice => Status is { } status && Health.LostListings(status) is > 0 and var lost ? Text.Counted("live.guide.lost", lost) : null;
    public string RefreshLabel => Text.T(IsRefreshing ? "live.refresh.running" : "live.refresh.now");

    /// <summary>The channels the guide names.</summary>
    public AdminTvGuideSourceChannels? Channels { get; private set; }

    private protected override void Opened(MonitorAuthorityLease owner) => Channels = new(this, owner);
    private protected override void Loaded() => Channels?.Follow();

    private protected override void Settle()
    {
        base.Settle();
        Channels?.Follow();
    }

    private protected override void Clear()
    {
        base.Clear();
        Channels?.Dispose();
        Channels = null;
    }
}
