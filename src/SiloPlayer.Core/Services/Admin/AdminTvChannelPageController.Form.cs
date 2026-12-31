using System.Net.Sockets;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;
using Presentation = SiloPlayer.Core.Services.Admin.AdminTvChannelsPresentation;
using Text = SiloPlayer.Core.Services.Admin.AdminTvChannelPageText;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>What keeps a save from being sent, and where to put it right.</summary>
public sealed record AdminTvSaveBlock(string Text, AdminTvChannelFocus Focus);

/// <summary>A failed write in words: the server's summary, then each refusal the page has no field for.</summary>
public sealed record AdminTvPageRefusal(string Text, IReadOnlyList<(string Member, string Detail)> Others);

/// <summary>What a reload after a conflict changed on screen and what saving will do, a sentence each; null for what there is nothing of.</summary>
public sealed record AdminTvReloadNotice(string Updated, string? Kept, string? Overwrites);

/// <summary>The form: what is typed and staged, what of it is unsaved, and its one Save.</summary>
public sealed partial class AdminTvChannelPageController
{
    /// <summary>The members a form of a virtual channel shows a refusal of at their own field.</summary>
    private static readonly string[] Fields = ["name", "number", "callsign", "content_rating", "color", "program_kind", "guide_min_duration_seconds", "image", "collection_ids"];
    private static readonly string[] LiveFields = ["name", "number", "callsign", "program_kind", "color", "image"];
    private static readonly string[] AppearanceFields = ["program_kind", "callsign", "content_rating", "guide_min_duration_seconds", "color"];
    private static readonly string[] RuleMembers = ["sources", "filter", "episodes", "versions", "rotation", "ordering", "seed"];
    private const string RulePrefix = "schedule_rule.";

    private List<string> _chosen = [];
    private List<string> _chosenFrom = [];
    // The image that was removed when the read for the next validator failed.
    private AdminTvSaveStep? _unread;
    private string? _ruleSent;
    private string _refusalsShown = "";
    private bool _busyShown;
    private bool _moved;
    private object? _deleting;

    // --- What is typed and staged ------------------------------------------------------

    public AdminTvChannelDetails Details { get; private set; } = new();
    public AdminTvLogoDraft Logo { get; private set; } = AdminTvLogoDraft.Keep;
    /// <summary>The image that shows over the picture in place of the logo.</summary>
    public AdminTvLogoDraft ScreenImage { get; private set; } = AdminTvLogoDraft.Keep;
    /// <summary>What the channel plays; null on a live channel, and where the page has no schedule section.</summary>
    public IAdminTvScheduleDraft? Schedule { get; private set; }

    /// <summary>
    /// Grows each time the form goes back to what is saved: the minimum guide duration then shows by its name again, also when it was typed.
    /// </summary>
    public int GuideMinShown { get; private set; }

    public void SetName(string name) { _nameError = ""; if (name != Details.Name) Edit(Details with { Name = name, ResetName = false }, "name"); }
    public void SetNumber(string number) { _numberTouched |= number != Details.Number; if (number != Details.Number) Edit(Details with { Number = number, ResetNumber = false }, "number"); }
    public void SetCallsign(string callsign) => Edit(Details with { Callsign = callsign }, "callsign");
    public void SetRating(string rating) => Edit(Details with { Rating = rating }, "content_rating");
    public void SetColor(string color) => Edit(Details with { Color = color }, "color");
    public void SetProgramKind(string kind) => Edit(Details with { ProgramKind = kind }, "program_kind");
    public void SetEnabled(bool enabled) => Edit(Details with { Enabled = enabled }, "enabled");
    public void SetGuideMin(string seconds) { _guideMinError = ""; Edit(Details with { GuideMin = seconds }, "guide_min_duration_seconds"); }
    /// <summary>Takes the next free number the server gave.</summary>
    public void UseFreeNumber() { if (FreeNumber is { } free) SetNumber(free); }

    // While a write runs the inputs are off: its answer takes their place, and must not take an edit made meanwhile with it.
    private void Edit(AdminTvChannelDetails next, string member)
    {
        if (!CanEdit || next == Details) return;
        Details = next;
        _record!.ClearFieldErrors(key => key == member);
        Raise();
    }

    public bool CanEdit => State == AdminTvChannelPageState.Ready && !IsBusy && !IsDeleted;
    public bool CanDiscard => CanEdit || _saveLookup != null;

    private CancellationTokenSource? _picking;
    public bool PickingImage => _picking != null;

    public async Task PickImageAsync(AdminTvChannelImage which, Func<CancellationToken, Task<AdminTvImageFile?>> pick)
    {
        if (PickingImage || !CanEdit || AskingOff || AskingDelete || Owner is not { IsCurrent: true } owner) return;
        using var picking = CancellationTokenSource.CreateLinkedTokenSource(owner.Token);
        _picking = picking;
        Raise();
        try
        {
            var image = await pick(picking.Token);
            if (image == null || !ReferenceEquals(_picking, picking) || !owner.IsCurrent) return;
            if (which == AdminTvChannelImage.Logo) SetLogo(AdminTvLogoDraft.Upload(image));
            else SetScreenImage(AdminTvLogoDraft.Upload(image));
        }
        catch (Exception) when (picking.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(_picking, picking))
            {
                _picking = null;
                Raise();
            }
        }
    }

    public void CancelImagePick()
    {
        if (!PickingImage) return;
        Cancel(ref _picking);
        Raise();
    }

    public void SetLogo(AdminTvLogoDraft logo)
    {
        if (!CanEdit) return;
        Logo = logo;
        _record!.ClearFieldErrors(key => key == "image");
        Raise();
    }

    public void SetScreenImage(AdminTvLogoDraft image)
    {
        if (!CanEdit) return;
        ScreenImage = image;
        _record!.ClearFieldErrors(key => key == "image");
        Raise();
    }

    /// <summary>"Use channel's logo": the uploaded image goes with the next save, and one only chosen here goes at once.</summary>
    public void UseLogoOnScreen() => SetScreenImage(string.IsNullOrEmpty(Channel?.OnScreenLogoUrl) ? AdminTvLogoDraft.Keep : AdminTvLogoDraft.Remove);

    public void SetMembership(string id, bool on)
    {
        if (!CanEdit || _chosen.Contains(id) == on || !on && IsSynced(id)) return;
        if (on) _chosen.Add(id); else _chosen.Remove(id);
        if (!IsLive) _record!.ClearFieldErrors(key => key == "collection_ids");
        Raise();
    }

    private bool IsSynced(string id) => _collections.Value?.Any(row => row.Id == id && SyncedGroup(row) != null) == true;

    /// <summary>Carry only outstanding ticks over each new baseline, including each individually confirmed membership.</summary>
    private void Follow(IReadOnlyList<string>? now, bool saved)
    {
        var pending = saved ? null : MembershipChange;
        _chosenFrom = [.. now ?? []];
        _chosen = pending == null ? [.. _chosenFrom] : [.. pending.ApplyTo(_chosenFrom)];
        if (pending != null)
            foreach (var id in pending.Remove.Where(IsSynced)) _chosen.Add(id);
    }

    private AdminTvSetChange MembershipChange => AdminTvSetChange.Between(_chosenFrom, _chosen);

    private void ClearForm()
    {
        _uncertainName = CreationCheck = null;
        Cancel(ref _picking);
        Details = new();
        Logo = ScreenImage = AdminTvLogoDraft.Keep;
        if (Schedule is { } schedule)
        {
            Schedule = null;
            schedule.Changed -= OnSchedule;
            schedule.Dispose();
        }
        _chosen = [];
        _chosenFrom = [];
        _nameError = _guideMinError = _numberAsked = _suggested = _refusalsShown = "";
        _numbers = null;
        NumbersAnswered = _numberTouched = _busyShown = _moved = false;
        _unread = null;
        _ruleSent = null;
        _deleting = null;
        Warnings = [];
        Reloaded = null;
        AskingDelete = IsDeleted = false;
        DeleteError = null;
    }

    // --- The on-screen logo ------------------------------------------------------------

    /// <summary>How the logo shows over the picture: what is set, or off with the first settings while it was never set.</summary>
    public AdminTvOnScreenLogo ScreenLogo => Details.ScreenLogo ?? AdminTvScreenLogo.Unset;

    public void SetScreenLogo(AdminTvOnScreenLogo logo)
    {
        if (!CanEdit || logo == ScreenLogo) return;
        Details = Details with { ScreenLogo = logo };
        _record!.ClearFieldErrors(IsScreenLogoMember);
        Raise();
    }

    /// <summary>The settings are in sight: the logo is on, or an image is still to be saved, or was refused.</summary>
    public bool ScreenLogoOpen => ScreenLogo.Enabled || ScreenImage.IsStaged || ScreenImageRefusal != null;
    /// <summary>What the preview shows over the picture: the image for the screen, else the logo, as Save would leave them.</summary>
    public AdminTvShownLogo ScreenLogoShown => ScreenImage.Shown(Channel?.OnScreenLogoUrl).Or(LogoShown);
    /// <summary>The logo is on and there is nothing to show.</summary>
    public bool ScreenLogoNeedsImage => ScreenLogo.Enabled && ScreenLogoShown.IsEmpty;
    /// <summary>An image of its own is used on the screen, stored or chosen.</summary>
    public bool HasScreenImage => ScreenImage.Change == AdminTvLogoChange.Upload || (!ScreenImage.IsStaged && !string.IsNullOrEmpty(Channel?.OnScreenLogoUrl));
    public string ScreenImageStatus => ScreenImage.File is { } file ? Text.T("builder.identity.logoChosen", ("file", file.Name))
        : HasScreenImage ? Text.T("channels.screenLogo.imageOwn") : ScreenLogoShown.IsEmpty ? "" : Text.T("channels.screenLogo.imageLogo");
    public string? ScreenImageProblem => ScreenImage.IsTooLarge ? Text.T("channels.logo.tooLarge") : ScreenImageRefusal;
    public string? ScreenLogoRefusal => Refusals.FirstOrDefault(pair => IsScreenLogoMember(pair.Key)).Value;

    private static bool IsScreenLogoMember(string member) => member.StartsWith("on_screen_logo", StringComparison.Ordinal);

    // --- The logo ------------------------------------------------------------------------

    private string? SourceLogoUrl => string.IsNullOrEmpty(Channel?.Live?.SourceLogoUrl) ? null : Channel.Live.SourceLogoUrl;
    /// <summary>The logo as Save would leave it. A live channel without an uploaded one shows its source's.</summary>
    public AdminTvShownLogo LogoShown => Logo.Shown(Channel?.LogoUrl).Or(new(SourceLogoUrl, null));
    /// <summary>The channel has a logo of its own to remove. On a live channel that goes back to the source's.</summary>
    public bool CanRemoveLogo => !Logo.IsStaged && !string.IsNullOrEmpty(Channel?.LogoUrl);
    public string RemoveLogoLabel => Text.T(SourceLogoUrl != null ? "channels.live.useSourceLogo" : "channels.logo.remove");
    public string? LogoProblem => Logo.IsTooLarge ? Text.T("channels.logo.tooLarge") : LogoRefusal;

    public string LogoStatus
    {
        get
        {
            if (Logo.File is { } file) return Text.T("builder.identity.logoChosen", ("file", file.Name));
            var fromSource = SourceLogoUrl != null;
            if (Logo.Change == AdminTvLogoChange.Remove) return Text.T(fromSource ? "channels.live.logoBack" : "builder.identity.logoRemoved");
            if (!string.IsNullOrEmpty(Channel?.LogoUrl)) return Text.T(fromSource ? "channels.live.logoOverSource" : "channels.logo.current");
            return Text.T(fromSource ? "channels.live.logoSource" : "builder.identity.logoNone");
        }
    }

    /// <summary>What the closed section "Appearance and guide" says.</summary>
    public string AppearanceSummary
    {
        get
        {
            var facts = new List<string>
            {
                Details.ProgramKind.Length == 0 ? Text.T("builder.identity.kindAuto") : AdminTvChannelDraft.KindText(Details.ProgramKind),
                Details.Rating.Length > 0 ? Details.Rating : Text.T("builder.identity.ratingNone"),
                Text.T(LogoShown.IsEmpty ? "builder.identity.noLogo" : "builder.identity.hasLogo"),
            };
            // Nothing is said of a duration while it is being typed wrong.
            if (AdminTvChannelDraft.ParseGuideMin(Details.GuideMin) is { } seconds)
                facts.Add(seconds == 0 ? AdminTvChannelDraft.GuideMinText(0) : Text.T("builder.identity.guideMinimum", ("duration", seconds % 60 == 0
                    ? Text.Duration(seconds) : Tv.LiveProgramText.Runtime(Math.Max(1, (int)Math.Round(seconds / 60d, MidpointRounding.AwayFromZero))))));
            if (Details.Color.Length > 0) facts.Add(AdminTvChannelDraft.ColorText(Details.Color));
            if (Details.Callsign.Trim() is { Length: > 0 } callsign) facts.Add(callsign);
            return string.Join(Text.Separator, facts);
        }
    }

    // --- What the page says of the last write ----------------------------------------------

    private string _nameError = "", _guideMinError = "";

    /// <summary>A write, a reload or the question of who is watching runs: the inputs are off, and leaving waits.</summary>
    public bool IsBusy => _record?.IsBusy == true || _deciding != null || _saveLookup != null || OnAir != null;
    public bool HasConflict => _record?.HasConflict == true;
    public string ConflictText => Text.T(_unread switch
    {
        null => "conflict.channel",
        AdminTvSaveStep.ScreenLogo => "conflict.screenLogoRemoved",
        _ => "conflict.logoRemoved",
    });
    /// <summary>What the last reload did, until the next save lands. Not shown while there is a conflict again.</summary>
    public AdminTvReloadNotice? Reloaded { get; private set; }
    /// <summary>What the last write found about the schedule, in words.</summary>
    public IReadOnlyList<string> Warnings { get; private set; } = [];

    /// <summary>The refusals by member. A creation names a refused rule under <c>schedule_rule.</c>: its own controls know it by what follows.</summary>
    private IReadOnlyDictionary<string, string> Refusals
    {
        get
        {
            var refusals = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (member, text) in _record?.FieldErrors ?? new Dictionary<string, string>())
                refusals.TryAdd(member.StartsWith(RulePrefix, StringComparison.Ordinal) ? member[RulePrefix.Length..] : member, text);
            return refusals;
        }
    }

    private string? RefusalOf(string member) => Refusals.TryGetValue(member, out var text) && text.Length > 0 ? text : null;
    private static bool IsRuleMember(string member) => RuleMembers.Any(name => member.StartsWith(name, StringComparison.Ordinal));

    /// <summary>A failed write or reload, or null when all of it is said at its own fields: saying it here too would say it twice.</summary>
    public AdminTvPageRefusal? WriteError
    {
        get
        {
            if (_record is not { Error.Length: > 0 } record) return null;
            var refusals = Refusals;
            var others = refusals.Where(pair => IsLive ? !LiveFields.Contains(pair.Key)
                : !Fields.Contains(pair.Key) && !IsScreenLogoMember(pair.Key) && !(Schedule != null && IsRuleMember(pair.Key))).ToArray();
            return others.Length == 0 && refusals.Count > 0 ? null : new(record.Error, [.. others.Select(pair => (pair.Key, pair.Value))]);
        }
    }

    public string? NameError => MissingSourceName ? Text.T("channels.live.resetUnavailable") : _nameError.Length > 0 ? _nameError : RefusalOf("name");
    public bool IsBadNumber => AdminTvChannelDraft.IsBadNumber(Details.Number, Channel?.Number, Channel?.Live?.SourceNumber);
    public string? NumberError => MissingSourceNumber ? Text.T("channels.live.resetUnavailable") : IsBadNumber ? Text.T("channels.field.numberInvalid") : RefusalOf("number");
    public string? GuideMinError => _guideMinError.Length > 0 ? _guideMinError : RefusalOf("guide_min_duration_seconds");
    public string? CallsignError => RefusalOf("callsign");
    public string? RatingError => RefusalOf("content_rating");
    public string? ColorError => RefusalOf("color");
    public string? ProgramKindError => RefusalOf("program_kind");
    public string? CollectionsError => IsLive ? null : RefusalOf("collection_ids");
    // Both uploads name a refused file "image", and the logo is sent first: while it is still staged, it is the one that was refused.
    private string? LogoRefusal => IsLive || Logo.Change == AdminTvLogoChange.Upload ? RefusalOf("image") : null;
    private string? ScreenImageRefusal => IsLive || Logo.Change == AdminTvLogoChange.Upload ? null : RefusalOf("image");
    /// <summary>A field of the closed section "Appearance" is refused: when this becomes true the section opens, and only the administrator closes it.</summary>
    public bool AppearanceRefused => _guideMinError.Length > 0 || LogoRefusal != null || AppearanceFields.Any(member => RefusalOf(member) != null);
    /// <summary>Why the schedule section is not saved as it stands, at its sources.</summary>
    private bool RuleEmptied => Channel != null && Schedule is { Dirty: true, SelectsNothing: true };

    // --- What is unsaved -----------------------------------------------------------------------

    private JsonObject Patch => Channel is { } channel ? AdminTvChannelDraft.Patch(Details, channel) : [];
    // A duration the server would refuse is in no patch, and is still an edit.
    private bool DetailsDirty(JsonObject patch) => patch.Any(member => member.Key != "on_screen_logo")
        || (!IsLive && AdminTvChannelDraft.ParseGuideMin(Details.GuideMin) == null);

    /// <summary>The parts of the page a save would write, as they are named in the save bar.</summary>
    private IReadOnlyList<string> Parts()
    {
        var parts = new List<string>();
        void Add(bool changed, string key) { if (changed) parts.Add(Text.T(key)); }
        if (Channel == null)
        {
            // What a channel not created yet holds of the administrator's own.
            Add(Schedule?.Touched == true, "builder.save.partPlays");
            Add(Details != AdminTvChannelDraft.New(_suggested), "builder.save.partDetails");
            Add(_chosen.Count > 0, "builder.save.partGroups");
            Add(PickingImage || Logo.IsStaged || ScreenImage.IsStaged, "builder.save.partLogo");
            return parts;
        }
        var patch = Patch;
        Add(Schedule?.Dirty == true, "builder.save.partPlays");
        Add(DetailsDirty(patch), "builder.save.partDetails");
        Add(!MembershipChange.IsEmpty, "builder.save.partGroups");
        Add(PickingImage || Logo.IsStaged, "builder.save.partLogo");
        Add(patch.ContainsKey("on_screen_logo") || ScreenImage.IsStaged, "channels.field.screenLogo");
        return parts;
    }

    /// <summary>Something is typed or staged that leaving would lose. A deleted channel has nothing left to lose.</summary>
    public bool IsDirty => State == AdminTvChannelPageState.Ready && !IsDeleted && Parts().Count > 0;

    /// <summary>What stops a save, the most pressing first.</summary>
    public AdminTvSaveBlock? Blocked
    {
        get
        {
            if (MissingSourceName) return new(NameError!, AdminTvChannelFocus.Name);
            if (MissingSourceNumber) return new(NumberError!, AdminTvChannelFocus.Number);
            if (Details.Name.Trim().Length == 0) return new(Text.T(IsLive ? "channels.nameRequired" : "builder.save.needsName"), AdminTvChannelFocus.Name);
            if (IsBadNumber) return new(Text.T("channels.field.numberInvalid"), AdminTvChannelFocus.Number);
            if (!IsLive && AdminTvChannelDraft.ParseGuideMin(Details.GuideMin) == null) return new(Text.T("builder.save.needsGuideMin"), AdminTvChannelFocus.GuideMin);
            if (Logo.IsTooLarge) return new(Text.T("channels.logo.tooLarge"), AdminTvChannelFocus.Logo);
            if (ScreenImage.IsTooLarge) return new(Text.T("channels.logo.tooLarge"), AdminTvChannelFocus.ScreenLogo);
            if (RuleEmptied) return new(Text.T("builder.save.cannot"), AdminTvChannelFocus.Sources);
            if (Schedule is { Dirty: true, AllLibrariesGone: true }) return new(Text.T("builder.save.needsLibrary"), AdminTvChannelFocus.Libraries);
            if (Schedule is { Dirty: true, OrderUnavailable: true }) return new(Text.T("builder.save.cannotOrder"), AdminTvChannelFocus.Sources);
            return null;
        }
    }

    // --- The save bar -----------------------------------------------------------------------------

    /// <summary>The bar of a new channel is always there; another's only while something is unsaved.</summary>
    public bool ShowsSaveBar => IsNew || IsDirty;
    /// <summary>The mark of the bar is muted: nothing of a stored channel is at stake.</summary>
    public bool SaveBarIsIdle => IsNew;
    public string SaveBarLabel => Text.T(IsLive ? "channels.live.title" : "builder.save.label");
    private string? _uncertainName;
    public bool CreationUncertain => _uncertainName != null;
    public string? CreationCheck { get; private set; }
    public bool CanSave => !IsBusy && !HasConflict && !IsDeleted && !CreationUncertain && !PickingImage;

    // Even a complete search can precede the original POST's commit. Never unlock another POST from this draft.
    public async Task CheckCreationAsync()
    {
        if (!CanEdit || _uncertainName is not { } name || CreationCheck == "" || Owner is not { IsCurrent: true } owner) return;
        CreationCheck = "";
        Raise();
        try
        {
            var page = await _api.FindCreatedAsync(owner, name);
            if (!owner.IsCurrent || !ReferenceEquals(Owner, owner)) return;
            var matches = page.Items.Select(item => $"{item.Name} ({item.Number ?? item.Id})");
            CreationCheck = page.Items.Count == 0 ? Text.T("builder.save.noMatches")
                : Text.T("builder.save.matches", ("channels", string.Join(", ", matches)));
        }
        catch (Exception error)
        {
            if (!owner.IsCurrent || !ReferenceEquals(Owner, owner)) return;
            CreationCheck = error is InvalidDataException or System.Text.Json.JsonException ? Text.T("builder.save.incompleteSearch") : Presentation.ErrorText(error);
        }
        Raise();
    }

    public string SaveLabel => IsBusy ? Text.T("web.ui.saving") : IsNew ? Text.T("channels.create.submit") : Text.T(_record?.Error.Length > 0 ? "common.tryAgain" : "common.save");
    /// <summary>The second button: Cancel leaves the page of a channel that is not created, Discard takes an existing one back to what is saved.</summary>
    public string DiscardLabel => Text.T(IsNew ? "common.cancel" : "web.shell.unsavedChanges.discard");

    public string SaveMessage
    {
        get
        {
            if (IsLive) return Text.T("builder.save.unsaved", ("parts", Text.T("channels.live.title")));
            if (HasConflict) return Text.T("builder.save.afterReload");
            var parts = Parts();
            return IsNew && parts.Count == 0 ? Text.T("builder.save.notCreated") : Text.T("builder.save.unsaved", ("parts", AppStrings.JoinList([.. parts])));
        }
    }

    /// <summary>What follows the message, muted: what blocks the save, or for a new channel what it would create. Empty when there is nothing to say.</summary>
    public string SaveHint
    {
        get
        {
            if (CreationUncertain) return Text.T("builder.save.uncertain");
            if (IsLive || HasConflict) return "";
            if (!IsNew) return Blocked?.Text ?? "";
            var nothing = Schedule?.SelectsNothing != false;
            if (Details.Name.Trim().Length == 0 && nothing) return Text.T("builder.save.needsBoth");
            return Blocked?.Text ?? Text.T(nothing ? "builder.save.nothingToPlay" : "builder.save.ready");
        }
    }

    // --- Save, reload, discard -------------------------------------------------------------------------

    /// <summary>What is missing is said at once, at its field; only a real save takes the page's one flight.</summary>
    public async Task SaveAsync()
    {
        if (State != AdminTvChannelPageState.Ready || !CanSave || Owner is not { IsCurrent: true }) return;
        if (!await CheckSaveAsync()) return;
        if (IsLive) await SaveLiveAsync();
        else if (Channel is { Enabled: true } channel && Details.Enabled
            && Schedule is { Dirty: true, SelectsNothing: false } schedule && schedule.WriteBody() != null)
            await AskOnAirAsync(channel.Id);
        else await WriteAsync();
    }

    private async Task<bool> CheckSaveAsync()
    {
        // Discard cancels this save, not the section's read. A failed read confirms no deletions.
        while (Schedule is { Dirty: true, PendingLibraries: { } pending })
        {
            if (Owner is not { IsCurrent: true } owner) return false;
            using var lookup = _saveLookup = CancellationTokenSource.CreateLinkedTokenSource(owner.Token);
            Raise();
            try { await pending.WaitAsync(lookup.Token); }
            catch (OperationCanceledException) when (lookup.IsCancellationRequested) { return false; }
            if (!ReferenceEquals(_saveLookup, lookup) || !owner.IsCurrent) return false;
            _saveLookup = null;
        }
        if (Blocked is { } blocked)
        {
            if (blocked.Focus == AdminTvChannelFocus.Name && !MissingSourceName) _nameError = blocked.Text;
            if (blocked.Focus == AdminTvChannelFocus.GuideMin)
                _guideMinError = Text.T("channels.guideMin.range", ("max", AdminText.FormatNumber(AdminTvChannelDraft.GuideMinMax)));
            Raise();
            FocusAsked?.Invoke(blocked.Focus);
            return false;
        }
        return true;
    }

    private CancellationTokenSource? _saveLookup;
    public AdminTvChannelOnAir? OnAir { get; private set; }

    private async Task AskOnAirAsync(string channelId)
    {
        if (Owner is not { IsCurrent: true } owner) return;
        using var lookup = _saveLookup = CancellationTokenSource.CreateLinkedTokenSource(owner.Token);
        Raise();
        AdminTvChannelOnAir? now = null;
        try
        {
            now = await _api.OnAirAsync(owner, channelId, lookup.Token);
        }
        catch (Exception)
        {
            // An older server, or an unavailable read: the usual write lets it finish.
        }
        if (!ReferenceEquals(_saveLookup, lookup) || !owner.IsCurrent) return;
        _saveLookup = null;
        if (now is { ViewerCount: >= 0, Program: { Id: { } id, Title: { } title, EndAt: not null } }
            && !string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(title))
        {
            OnAir = now;
            Raise();
        }
        else if (await CheckSaveAsync()) await WriteAsync();
    }

    public void CloseOnAir()
    {
        if (OnAir == null) return;
        OnAir = null;
        Raise();
    }

    public async Task ConfirmOnAirAsync(bool replace)
    {
        if (OnAir?.Program is not { } program || Owner is not { IsCurrent: true }) return;
        OnAir = null;
        if (await CheckSaveAsync()) await WriteAsync(replace ? program.Id : null);
    }

    private async Task WriteAsync(string? replaceProgramId = null)
    {
        if (_record is not { } record) return;
        var (creates, live) = (Channel == null, IsLive);
        var rule = Schedule is { Dirty: true, SelectsNothing: false } schedule ? schedule.WriteBody()?.DeepClone() as JsonObject : null;
        _ruleSent = rule?.ToJsonString();
        var plan = new AdminTvSavePlan { Logo = Logo, ScreenLogo = ScreenImage };
        if (creates)
        {
            var body = AdminTvChannelDraft.CreateBody(Details);
            if (rule != null) body["schedule_rule"] = rule;
            if (_chosen.Count > 0) body["collection_ids"] = AdminTvChannelDraft.Ids(_chosen);
            plan = plan with { Create = body };
        }
        else
        {
            if (rule != null && replaceProgramId != null) rule["replace_program_id"] = replaceProgramId;
            plan = plan with { Patch = Patch, Rule = rule, Collections = MembershipChange };
        }

        AdminTvHeldChannel? saved = null;
        MonitorAuthorityLease? lease = null;
        try
        {
            lease = _lifetime.CaptureAction();
            await record.SaveAsync(async start =>
            {
                try { return saved = await AdminTvChannelSave.RunAsync(_api, lease, start, plan, (channel, step, found) => Land(record, channel, step, found)); }
                catch (AdminTvSaveException stopped) when (stopped.Unread && Owner is { IsCurrent: true })
                {
                    // The image is gone; only the read for the next validator failed.
                    _unread = stopped.Step;
                    record.MarkConflict();
                    // The notice says it of an on-screen image, whose removal leaves the logo.
                    if (stopped.Step == AdminTvSaveStep.Logo) Say(AdminTvToastKind.Success, Text.T("channels.logo.removed"));
                    return null;
                }
                catch (AdminTvSaveException stopped)
                {
                    // A lost or malformed acknowledgement (including a server timeout) isn't proof the POST failed.
                    if (stopped.Step == AdminTvSaveStep.Create && record.Record == null && ReferenceEquals(record, _record)
                        && !CreationDefinitelyFailed(stopped.InnerException))
                        _uncertainName = plan.Create!["name"]!.GetValue<string>();
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(stopped.InnerException!);
                    throw;
                }
            }, creates ? CreateError : null);
        }
        catch (MonitorAuthorityRetiredException) { }
        finally { lease?.Dispose(); }
        // The page was cleared with its authority, or shows another channel by now.
        if (!ReferenceEquals(record, _record)) return;
        ReadAgain();
        if (saved == null) { Raise(); return; }
        Reloaded = null;
        if (live) ResetTo(saved.Value);
        Raise();
        Say(AdminTvToastKind.Success, creates ? Text.T("builder.save.created", ("name", saved.Value.Name)) : Text.T("channels.saved"));
        if (!live) FocusAsked?.Invoke(AdminTvChannelFocus.Title);
    }

    // SocketsHttpHandler reports DNS and TLS handshake failures separately. For TCP, match only direct
    // connect errors: a socket error wrapped in an IOException could mean the acknowledgement was lost.
    private static bool CreationDefinitelyFailed(Exception? error) => error is
        ApiException { StatusCode: >= 400 and < 500 and not 408 }
        or SiloHttpClientFactory.ConnectTimeoutException
        or HttpRequestException { StatusCode: null, HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.SecureConnectionError }
        or HttpRequestException { StatusCode: null, HttpRequestError: HttpRequestError.ConnectionError,
            InnerException: SocketException { SocketErrorCode: SocketError.ConnectionRefused or SocketError.NetworkUnreachable
                or SocketError.HostUnreachable or SocketError.NetworkDown or SocketError.HostDown or SocketError.AddressNotAvailable
                or SocketError.TimedOut } };

    /// <summary>Each write that landed is saved: its part of the form follows it, so that a later refusal leaves only the rest unsaved.</summary>
    private void Land(AdminTvGuardedRecord<AdminTvHeldChannel> record, AdminTvHeldChannel held, AdminTvSaveStep step, IReadOnlyList<string> found)
    {
        if (!ReferenceEquals(record, _record)) return;
        record.Adopt(held);
        var channel = held.Value;
        // Image removal reads the whole channel after DELETE. All detail and rule writes have already landed,
        // so adopt the readback with its validator now, even if a second image later fails.
        var removed = step == AdminTvSaveStep.Logo && Logo.Change == AdminTvLogoChange.Remove
            || step == AdminTvSaveStep.ScreenLogo && ScreenImage.Change == AdminTvLogoChange.Remove;
        if (removed || step is AdminTvSaveStep.Create or AdminTvSaveStep.Details)
        {
            Details = AdminTvChannelDraft.Of(channel);
            GuideMinShown++;
        }
        // The details change what a rule with nothing unsaved goes on from: whether the channel is on, and its minimum guide duration.
        if (step is AdminTvSaveStep.Create or AdminTvSaveStep.Rule || (removed || step == AdminTvSaveStep.Details) && Schedule is { Dirty: false })
            Schedule?.Adopt(channel.Id, channel.ScheduleRule, IsAiring);
        // Every answer carries the channel's collections as they now are.
        Follow(channel.CollectionIds, saved: step == AdminTvSaveStep.Create);
        if (step == AdminTvSaveStep.Logo) Logo = AdminTvLogoDraft.Keep;
        if (step == AdminTvSaveStep.ScreenLogo) ScreenImage = AdminTvLogoDraft.Keep;
        // The collections and the images do not touch the schedule: a save of those alone leaves what is said of it.
        if (!IsLive && step is AdminTvSaveStep.Create or AdminTvSaveStep.Details or AdminTvSaveStep.Rule) Warnings = Presentation.Warnings(found);
        Raise();
    }

    /// <summary>Why a channel was not created: the name's own refusal, the limit in plain words, else the server's answer.</summary>
    private static string CreateError(Exception error)
    {
        if (AdminTvGuardedRecord<AdminTvHeldChannel>.Refusals(error).TryGetValue("name", out var name)) return name;
        return error is ApiException { StatusCode: 409 } ? Text.T("channels.limitReached") : Presentation.ErrorText(error);
    }

    /// <summary>After a conflict: takes the latest channel, with the administrator's own edits kept.</summary>
    public async Task ReloadAsync()
    {
        if (PickingImage || _record is not { } record || Owner is not { IsCurrent: true }) return;
        (AdminTvHeldChannel Previous, AdminTvHeldChannel Latest)? moved = null;
        MonitorAuthorityLease? lease = null;
        try
        {
            lease = _lifetime.CaptureAction();
            moved = await record.ReloadAsync(async held =>
            {
                var latest = await _api.ReadAsync(lease, held.Value.Id);
                // Only an explicit false confirms that an outstanding reset has already landed.
                if (Details.ResetName && latest.Value.Live?.NameOverridden == null ||
                    Details.ResetNumber && latest.Value.Live?.NumberOverridden == null)
                    throw new InvalidDataException("The channel came without its override status.");
                // A rule the schedule cannot rebase onto must fail the read before its validator is adopted.
                if (Schedule != null) _ = AdminTvStoredRule.From(latest.Value.ScheduleRule);
                return latest;
            });
        }
        catch (MonitorAuthorityRetiredException) { }
        finally { lease?.Dispose(); }
        if (!ReferenceEquals(record, _record)) return;
        if (moved is { } both)
        {
            _unread = null;
            CarryOver(both.Previous.Value, both.Latest.Value);
            ReadAgain();
        }
        Raise();
    }

    private static readonly AdminTvFormField<AdminTvChannelDetails>[] FormFields =
    [
        new("name", form => (form.Name, form.ResetName), (form, from) => form with { Name = from.Name }),
        new("number", form => (form.Number, form.ResetNumber), (form, from) => form with { Number = from.Number }),
        new("callsign", form => form.Callsign, (form, from) => form with { Callsign = from.Callsign }),
        new("rating", form => form.Rating, (form, from) => form with { Rating = from.Rating }),
        new("color", form => form.Color, (form, from) => form with { Color = from.Color }),
        new("enabled", form => form.Enabled, (form, from) => form with { Enabled = from.Enabled }),
        new("guideMin", form => AdminTvChannelDraft.ParseGuideMin(form.GuideMin), (form, from) => form with { GuideMin = from.GuideMin }),
        new("programKind", form => form.ProgramKind, (form, from) => form with { ProgramKind = from.ProgramKind }),
        new("screenLogo", form => form.ScreenLogo, (form, from) => form with { ScreenLogo = from.ScreenLogo }),
    ];

    /// <summary>Carries the form over to a newer record, field by field, and says what that did.</summary>
    private void CarryOver(AdminTvChannelRecord previous, AdminTvChannelRecord latest)
    {
        var before = AdminTvChannelDraft.Of(previous);
        var draft = Details;
        // A reset follows the latest source, not the old text. If already satisfied, let the field follow the server.
        if (draft.ResetName)
            draft = latest.Live is { NameOverridden: true } named
                ? draft with { Name = named.SourceName ?? draft.Name }
                : draft with { Name = before.Name, ResetName = false };
        if (draft.ResetNumber)
            draft = latest.Live is { NumberOverridden: true } numbered
                ? draft with { Number = SourceNumberForReset(numbered) ?? draft.Number }
                : draft with { Number = before.Number, ResetNumber = false };
        var details = AdminTvRebase.Of(draft, before, AdminTvChannelDraft.Of(latest), FormFields);
        Details = details.Next;
        var rule = Schedule?.Rebase(latest.ScheduleRule, IsAiring);
        var logo = Logo.Rebase(previous.LogoUrl, latest.LogoUrl);
        Logo = logo.Next;
        var screen = ScreenImage.Rebase(previous.OnScreenLogoUrl, latest.OnScreenLogoUrl);
        ScreenImage = screen.Next;
        // Memberships left alone follow the newer record too.
        Follow(latest.CollectionIds, saved: false);

        // The on-screen logo is one part of the page: its settings and its image.
        string? Named(IReadOnlyList<string> fields, bool screenToo, IReadOnlyList<string>? parts, bool logoToo)
        {
            var names = fields.Select(field => Text.T("channels.field." + field)).ToList();
            if (screenToo && !IsLive) names.Add(Text.T("channels.field.screenLogo"));
            names = [.. names.Distinct(StringComparer.Ordinal)];
            names.AddRange((parts ?? []).Distinct(StringComparer.Ordinal));
            if (logoToo) names.Add(Text.T("builder.save.partLogo"));
            return names.Count == 0 ? null : AppStrings.JoinList([.. names]);
        }
        var updated = Named(details.Updated, screen.Updated, rule?.Updated, logo.Updated);
        var kept = Named(details.Kept, screen.Kept, rule?.Kept, logo.Kept);
        var overwrites = Named(details.Overwrites, screen.Overwrites, rule?.Overwrites, logo.Overwrites);
        Reloaded = new(updated == null ? Text.T("conflict.reloaded.nothingUpdated") : Text.T("conflict.reloaded.updated", ("fields", updated)),
            kept == null ? null : Text.T("conflict.reloaded.kept", ("fields", kept)),
            overwrites == null ? null : Text.T("conflict.reloaded.overwrites", ("fields", overwrites)));
    }

    private void ResetTo(AdminTvChannelRecord channel)
    {
        Details = AdminTvChannelDraft.Of(channel);
        Logo = ScreenImage = AdminTvLogoDraft.Keep;
        Follow(channel.CollectionIds, saved: true);
        _nameError = _guideMinError = "";
        GuideMinShown++;
        if (channel.Live != null) Reloaded = null;
    }

    /// <summary>Takes an existing channel back to what is saved. The page of a new one is left in place of this.</summary>
    public void Discard()
    {
        if (!CanDiscard || Channel is not { } channel) return;
        Cancel(ref _saveLookup);
        Cancel(ref _picking);
        ResetTo(channel);
        Schedule?.Discard();
        _record!.ClearError();
        Raise();
        if (!IsLive) FocusAsked?.Invoke(AdminTvChannelFocus.Title);
    }

    // --- Delete --------------------------------------------------------------------------------------------

    /// <summary>A virtual channel that exists can be deleted. A live one would come back with the next refresh: it is turned off.</summary>
    public bool OffersDelete => Channel != null && !IsLive;
    /// <summary>A delete under a stale validator answers 412 and changes nothing.</summary>
    public bool CanDelete => OffersDelete && !IsDeleted && !HasConflict && !IsBusy && !PickingImage;
    public bool AskingDelete { get; private set; }
    public string DeleteTitle => Text.T("channels.deleteTitle", ("name", Channel?.Name ?? ""));
    /// <summary>Why the last try was refused, said in the question.</summary>
    public string? DeleteError { get; private set; }
    public bool IsDeleting => _deleting != null;
    /// <summary>The channel is gone: leave for the list, in place of this page.</summary>
    public bool IsDeleted { get; private set; }

    public void AskDelete()
    {
        if (!CanDelete || AskingDelete) return;
        AskingDelete = true;
        DeleteError = null;
        Raise();
    }

    /// <summary>The question stays while the delete runs, so that a refusal is said in it.</summary>
    public void CloseDelete()
    {
        if (!AskingDelete || IsDeleting) return;
        AskingDelete = false;
        DeleteError = null;
        Raise();
    }

    public async Task ConfirmDeleteAsync()
    {
        if (!AskingDelete || IsDeleting || !CanDelete || _record is not { Record: { } held } record) return;
        var deleting = _deleting = new object();
        DeleteError = null;
        Raise();
        MonitorAuthorityLease? lease = null;
        try
        {
            lease = _lifetime.CaptureAction();
            await _api.DeleteAsync(lease, held);
            if (!ReferenceEquals(_deleting, deleting)) return;
            AskingDelete = false;
            IsDeleted = true;
            Say(AdminTvToastKind.Success, Text.T("channels.deleted", ("name", held.Value.Name)));
        }
        catch (Exception) when (lease is not { IsCurrent: true }) { }
        catch (Exception error)
        {
            if (!ReferenceEquals(_deleting, deleting)) return;
            if (error is ApiException { StatusCode: 412 })
            {
                // Stale like any other write: the conflict offers the reload, after which Delete carries the current validator.
                AskingDelete = false;
                record.MarkConflict();
            }
            else DeleteError = Presentation.ErrorText(error);
        }
        finally
        {
            lease?.Dispose();
            if (ReferenceEquals(_deleting, deleting))
            {
                _deleting = null;
                Raise();
            }
        }
    }

    // --- After every change ------------------------------------------------------------------------------------

    private void OnSchedule() => Raise();

    private void AfterChange()
    {
        if (_record is not { } record) return;
        // What a save failed with is about the edits: once none is left, it is over.
        if (record.SaveFailed && !IsBusy && !IsDirty && Channel != null) record.ClearError();
        if (IsLive) return;
        if (Details.Number.Trim() != _numberAsked) AskNumbers(NumberWait);
        if (Schedule is not { } schedule) return;
        // A refusal of the rule is of the rule as it was sent.
        if (record.FieldErrors.Count > 0 && !IsBusy && _ruleSent != null && schedule.WriteBody()?.ToJsonString() != _ruleSent)
            record.ClearFieldErrors(member => IsRuleMember(member.StartsWith(RulePrefix, StringComparison.Ordinal) ? member[RulePrefix.Length..] : member));
        var refusals = Refusals.Where(pair => IsRuleMember(pair.Key)).ToDictionary(StringComparer.Ordinal);
        if (RuleEmptied) refusals.TryAdd("sources", Text.T("builder.save.needsPick"));
        var shown = string.Join('\n', refusals.Select(pair => pair.Key + "=" + pair.Value));
        if (shown != _refusalsShown)
        {
            _refusalsShown = shown;
            schedule.ShowRefusals(refusals);
        }
        if (IsBusy != _busyShown) schedule.SetBusy(_busyShown = IsBusy);
    }

    /// <summary>Creation establishes the address independently of the dirty guard for pending uploads.</summary>
    private void MoveWhenSaved()
    {
        if (_moved || _id != null || Channel is not { } channel) return;
        _moved = true;
        Moved?.Invoke(channel.Id);
    }

    private void Say(AdminTvToastKind kind, string message) => Toast?.Invoke(new(kind, message));
}
