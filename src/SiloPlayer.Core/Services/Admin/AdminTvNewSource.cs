using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;
using Health = SiloPlayer.Core.Services.Admin.AdminTvSourceHealth;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourcesText;

namespace SiloPlayer.Core.Services.Admin;

public enum AdminTvNewSourceKind { Tuner, Playlist, Guide }

public enum AdminTvNewSourceWork { None, Test, Create }

/// <summary>A field of these forms, for moving the keyboard to it.</summary>
public enum AdminTvSourceField { Name, Address, StreamLimit, NumberStart, RemoveDays, Details, Dialog }

/// <summary>
/// The dialog that adds a tuner, a playlist or a guide source (WebUI <c>NewSourceDialog</c>). Everything is on one screen, and a channel source can be
/// tried before it is stored. What is added is on from the start; its channels start off. A guide is offered once a channel source was added, so that
/// its channels can be picked by whether they have listings.
/// </summary>
public sealed class AdminTvNewSource : IDisposable
{
    /// <summary>The device picked when a tuner is named by its address.</summary>
    public const string Manual = "manual";
    /// <summary>How long typing rests before an address is looked up.</summary>
    internal static readonly TimeSpan LookupWait = TimeSpan.FromMilliseconds(400);

    private readonly AdminTvSourcesController _page;
    private readonly MonitorAuthorityLease _owner;
    private readonly AdminTvSourcesTurn _lookup = new();
    private bool _disposed;
    private bool _scanned;
    private (AdminTvNewSourceKind Kind, string Id, string Name)? _added;
    private AdminTvAddressProblem? _problem;
    private bool _nameMissing;
    private bool _limitWrong;
    private IReadOnlyDictionary<string, string> _refusals = new Dictionary<string, string>();
    private string? _error;
    private AdminTvSourcesTestResult? _tested;
    // The address may hold an account's password: it is compared here and goes nowhere else.
    private (bool Guide, string Url) _lookingFor;
    private (bool Guide, string Url, string? Id) _lookedUp;

    internal AdminTvNewSource(AdminTvSourcesController page, MonitorAuthorityLease owner, AdminTvNewSourceKind kind)
    {
        _page = page;
        _owner = owner;
        Kind = kind;
    }

    public AdminTvNewSourceKind Kind { get; private set; }
    /// <summary>A channel source was added, and a guide is offered after it.</summary>
    public bool IsGuideStep => _added != null;
    /// <summary>What is being done. Nothing can be changed or left meanwhile.</summary>
    public AdminTvNewSourceWork Work { get; private set; }
    public bool IsWorking => Work != AdminTvNewSourceWork.None;

    /// <summary>A field that is wrong has to be moved to, or the dialog itself when it turned to its second step.</summary>
    public event Action<AdminTvSourceField>? FocusAsked;

    // --- Words ----------------------------------------------------------------------

    public string Title => Text.T(IsGuideStep ? "live.steps.guide.title" : Kind == AdminTvNewSourceKind.Guide ? "live.sources.addGuide" : "live.new.title");
    public string Description => _added is { } added ? Text.T("live.new.guideStep.body", ("name", added.Name))
        : Text.T(Kind == AdminTvNewSourceKind.Guide ? "live.sources.guideSourcesHelp" : "setup.importHint");
    public string LeaveLabel => Text.T(IsGuideStep ? "web.ui.skipForNow" : "common.cancel");
    public string TestLabel => Text.T(Work == AdminTvNewSourceWork.Test ? "live.test.running" : "live.test.run");
    public string SubmitLabel => Text.T(Work == AdminTvNewSourceWork.Create ? "web.ui.saving" : "live.new.submit");
    /// <summary>A guide is not tried: only a channel source is.</summary>
    public bool OffersTest => Kind != AdminTvNewSourceKind.Guide;
    public bool OffersLimit => Kind == AdminTvNewSourceKind.Playlist;
    public bool NeedsAddress => Kind != AdminTvNewSourceKind.Tuner || Device == Manual;

    // --- The fields -------------------------------------------------------------------

    public string Name { get; private set; } = "";
    public AdminTvAddressDraft Address { get; private set; } = AdminTvAddressDraft.Web;
    public AdminTvAddressKind AddressKind => Kind switch { AdminTvNewSourceKind.Tuner => AdminTvAddressKind.Tuner, AdminTvNewSourceKind.Guide => AdminTvAddressKind.Guide, _ => AdminTvAddressKind.Playlist };
    /// <summary>The id of the tuner picked, <see cref="Manual"/>, or empty.</summary>
    public string Device { get; private set; } = "";
    public string Limit { get; private set; } = "1";

    public string? NameError => _nameMissing ? Text.T("live.field.nameRequired") : _refusals.GetValueOrDefault("name");
    public string? LimitError => _limitWrong ? Text.T("live.field.streamLimitInvalid") : _refusals.GetValueOrDefault("stream_limit");
    public string? AddressError => NeedsAddress ? Address.ProblemText(_problem) ?? Refusal : null;
    public string? HeadersError => AdminTvAddressDraft.HeadersProblemText(_problem);
    /// <summary>
    /// A tuner that was found is refused at its id when it has gone away since: that is said under the list it was picked from, not at an address field
    /// the form does not show for it.
    /// </summary>
    public string? TunerError => NeedsAddress ? null : Refusal;
    private string? Refusal => Address.RefusalText(_refusals, AddressKind);

    /// <summary>A failure that no field above says.</summary>
    public string? Error => _error != null && Refusal == null && !_refusals.ContainsKey("name") ? _error : null;
    public AdminTvSourceTestText? Tested => _tested == null ? null : Health.TestText(_tested, Address.Mode == AdminTvAddressMode.File ? Address.Value.Trim() : null);

    /// <summary>That the address was added before. Said, never refused: a provider can have two lists at one address.</summary>
    public string? Warning
    {
        get
        {
            if (!NeedsAddress) return null;
            var guide = Kind == AdminTvNewSourceKind.Guide;
            var sources = _page.Store.Sources.Value ?? [];
            var guides = _page.Store.Guides.Value ?? [];
            var kind = Kind == AdminTvNewSourceKind.Tuner ? "tuner" : "playlist";
            var name = (guide ? Address.SameFile(guides)?.Name : Address.SameFile(sources.Where(source => source.Kind == kind))?.Name) ?? Known();
            return name == null ? null : Text.T("live.new.duplicate.same", ("name", name));

            string? Known()
            {
                if (_lookedUp.Id is not { } id || (_lookedUp.Guide, _lookedUp.Url) != Wanted()) return null;
                return guide ? guides.FirstOrDefault(source => source.Id == id)?.Name : sources.FirstOrDefault(source => source.Id == id)?.Name;
            }
        }
    }

    public void SetName(string name)
    {
        if (name == Name) return;
        Name = name;
        _nameMissing = false;
        _page.Raise();
    }

    public void SetLimit(string limit)
    {
        if (limit == Limit) return;
        Limit = limit;
        _limitWrong = false;
        _page.Raise();
    }

    public void SetAddress(AdminTvAddressDraft address)
    {
        if (address == Address) return;
        if (Refusal != null)
        {
            _error = null;
            _refusals = _refusals.Where(pair => !AdminTvAddressDraft.IsAddressField(pair.Key)).ToDictionary();
        }
        _problem = null;
        _tested = null;
        Address = address;
        LookUp();
        _page.Raise();
    }

    /// <summary>The kind of channel source. Another kind starts its address, its device and what was found out over.</summary>
    public void SetKind(AdminTvNewSourceKind kind)
    {
        if (kind == Kind || IsWorking || IsGuideStep) return;
        TurnTo(kind);
        _page.Raise();
    }

    private void TurnTo(AdminTvNewSourceKind kind)
    {
        Forget();
        Kind = kind;
        Address = AdminTvAddressDraft.Web;
        Device = "";
        LookUp();
        if (kind == AdminTvNewSourceKind.Tuner && !_scanned) _ = ScanAsync();
    }

    private void Forget()
    {
        _tested = null;
        _error = null;
        _refusals = new Dictionary<string, string>();
        _problem = null;
    }

    // --- Tuners ------------------------------------------------------------------------

    public IReadOnlyList<AdminTvSourcesTuner> Tuners { get; private set; } = [];
    public bool IsScanning { get; private set; }
    public bool HasUsableDevice => NeedsAddress || (!IsScanning && Device.Length > 0 && Tuners.Any(tuner => tuner.DeviceId == Device && string.IsNullOrEmpty(tuner.SourceId)));
    /// <summary>Why the scan failed.</summary>
    public string? ScanError { get; private set; }

    public static string TunerName(AdminTvSourcesTuner tuner) => string.IsNullOrEmpty(tuner.Model) ? Text.T("live.new.tuners.unnamed") : tuner.Model;
    public static string TunerFacts(AdminTvSourcesTuner tuner) => Text.Counted("live.new.tuners.facts", tuner.TunerCount, ("id", tuner.DeviceId));

    internal void Start()
    {
        if (Kind == AdminTvNewSourceKind.Tuner) _ = ScanAsync();
    }

    /// <summary>Searches the server's network. It starts by itself once, and again only when it is asked to.</summary>
    public async Task ScanAsync()
    {
        if (IsScanning || IsWorking || _disposed) return;
        _scanned = true;
        IsScanning = true;
        _page.Raise();
        IReadOnlyList<AdminTvSourcesTuner>? found = null;
        Exception? failed = null;
        try { found = await _page.Api.DiscoverTunersAsync(_owner, _owner.Token); }
        catch (Exception error) { failed = error; }
        if (_disposed) return;
        IsScanning = false;
        ScanError = failed == null ? null : Text.Failure(failed);
        Tuners = found ?? Tuners;
        if (found != null && Device.Length > 0 && !HasUsableDevice)
        {
            Device = "";
            Forget();
        }
        _page.Raise();
    }

    /// <summary>Picks a tuner that was found, or <see cref="Manual"/>. One that has a source already cannot be picked.</summary>
    public void PickDevice(string device)
    {
        if (device == Device || IsWorking) return;
        var tuner = Tuners.FirstOrDefault(found => found.DeviceId == device);
        if (device != Manual && (tuner == null || !string.IsNullOrEmpty(tuner.SourceId))) return;
        Forget();
        Device = device;
        if (tuner != null && Name.Trim().Length == 0)
        {
            Name = tuner.Model ?? "";
            _nameMissing &= Name.Length == 0;
        }
        LookUp();
        _page.Raise();
    }

    // --- An address that was added before -------------------------------------------------

    /// <summary>The address to ask about; empty while there is none that could be sent.</summary>
    private (bool Guide, string Url) Wanted() => (Kind == AdminTvNewSourceKind.Guide,
        NeedsAddress && Address.Mode == AdminTvAddressMode.Url && Address.Problem() == null ? Address.Value.Trim() : "");

    /// <summary>
    /// Asks, once typing rests, whether a source is read from this address already. Only the server can tell: a stored address is never sent here. A
    /// lookup that fails says nothing; the source can be added all the same.
    /// </summary>
    private void LookUp()
    {
        var wanted = Wanted();
        if (wanted == _lookingFor) return;
        _lookingFor = wanted;
        _lookup.Dispose();
        if (wanted.Url.Length > 0) _ = LookUpAsync(wanted);
    }

    private async Task LookUpAsync((bool Guide, string Url) wanted)
    {
        var turn = _lookup.Begin(_owner);
        string? id = null;
        var answered = false;
        try
        {
            await Task.Delay(LookupWait, _page.Time, turn.Token);
            id = await _page.Api.LookupAsync(_owner, wanted.Guide, wanted.Url, turn.Token);
            answered = true;
        }
        catch (Exception) { }
        if (!_lookup.End(turn) || _disposed || !answered) return;
        _lookedUp = (wanted.Guide, wanted.Url, id);
        _page.Raise();
    }

    // --- Trying and adding -------------------------------------------------------------------

    /// <summary>The source as the form has it, or null after saying what is missing.</summary>
    private JsonObject? Draft(bool create)
    {
        _problem = NeedsAddress ? Address.Problem() : null;
        _nameMissing = create && Name.Trim().Length == 0;
        _limitWrong = OffersLimit && AdminTvSourceDraft.ParseStreamLimit(Limit) == null;
        if (!HasUsableDevice)
        {
            _error = Text.T("live.new.pickTuner");
            return null;
        }
        AdminTvSourceField? wrong = _nameMissing ? AdminTvSourceField.Name : _problem != null ? AdminTvSourceField.Address : _limitWrong ? AdminTvSourceField.StreamLimit : null;
        if (wrong is { } field)
        {
            _page.Raise();
            FocusAsked?.Invoke(field);
            return null;
        }
        return Kind switch
        {
            AdminTvNewSourceKind.Guide => Address.Body(),
            AdminTvNewSourceKind.Tuner => new() { ["kind"] = "tuner", ["tuner"] = Device == Manual ? new JsonObject { ["base_url"] = Address.Value.Trim() } : new JsonObject { ["device_id"] = Device } },
            _ => new() { ["kind"] = "playlist", ["playlist"] = Address.Body() },
        };
    }

    public Task TestAsync() => RunAsync(async () =>
    {
        _tested = null;
        if (!OffersTest || Draft(create: false) is not { } body) return;
        Working(AdminTvNewSourceWork.Test);
        var tested = await _page.Api.TestDraftAsync(_owner, body, _owner.Token);
        if (!_disposed) _tested = tested;
    });

    public Task SubmitAsync() => RunAsync(async () =>
    {
        if (Draft(create: true) is not { } body) return;
        Working(AdminTvNewSourceWork.Create);
        body["name"] = Name.Trim();
        // On from the start: its channels are what an administrator picks, and they start off.
        body["enabled"] = true;
        if (Kind == AdminTvNewSourceKind.Guide)
        {
            var guide = await _page.Api.CreateGuideSourceAsync(_owner, body, _owner.Token);
            _page.FinishAdding(this, _added is { } before ? (before.Kind, before.Id) : (AdminTvNewSourceKind.Guide, guide.Id));
            return;
        }
        if (OffersLimit) body["stream_limit"] = AdminTvSourceDraft.ParseStreamLimit(Limit) ?? 1;
        var created = await _page.Api.CreateSourceAsync(_owner, body, _owner.Token);
        // Its channels load while a guide is offered; its page follows the same refresh.
        _ = RefreshAsync(created.Id);
        if (_disposed) return;
        _added = (Kind, created.Id, created.Name);
        TurnTo(AdminTvNewSourceKind.Guide);
        // The button that was pressed is gone with the first step.
        Work = AdminTvNewSourceWork.None;
        _page.Raise();
        FocusAsked?.Invoke(AdminTvSourceField.Dialog);
    });

    private async Task RefreshAsync(string id)
    {
        try { await _page.Api.RefreshSourceAsync(_owner, id, force: false, _owner.Token); }
        catch (Exception) { } // The source's page starts one when it finds that none ran.
    }

    private bool _running;

    private async Task RunAsync(Func<Task> run)
    {
        if (_running || _disposed) return;
        _running = true;
        _error = null;
        _refusals = new Dictionary<string, string>();
        try { await run(); }
        catch (Exception error)
        {
            _error = Text.Failure(error);
            _refusals = AdminTvSourcesRefusals.Of(error);
        }
        _running = false;
        Work = AdminTvNewSourceWork.None;
        if (!_disposed) _page.Raise();
    }

    private void Working(AdminTvNewSourceWork work)
    {
        Work = work;
        _page.Raise();
    }

    /// <summary>Closes the dialog. After a channel source was added this skips the guide, and that source's page opens.</summary>
    public void Leave()
    {
        if (IsWorking) return;
        _page.FinishAdding(this, _added is { } added ? (added.Kind, added.Id) : null);
    }

    public void Dispose()
    {
        _disposed = true;
        _lookup.Dispose();
        FocusAsked = null;
    }
}

/// <summary>The fields a refused write names (WebUI <c>tvFieldErrors</c>): each by the member after <c>body.</c>, with its text.</summary>
internal static class AdminTvSourcesRefusals
{
    public static IReadOnlyDictionary<string, string> Of(Exception error)
    {
        var refusals = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var refused in (error as ApiException)?.FieldErrors ?? [])
            if (refused.Location is { } location && location.StartsWith("body.", StringComparison.Ordinal) && location.Length > "body.".Length)
                refusals.TryAdd(location["body.".Length..], ApiProblemText.FieldDetail(refused));
        return refusals;
    }
}
