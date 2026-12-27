using System.Text.Json.Nodes;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;
using Presentation = SiloPlayer.Core.Services.Admin.AdminTvSourceChannelsPresentation;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourceChannelsText;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>How a channel's guide is found: by the server at every refresh, picked by hand, or not at all.</summary>
public enum AdminTvGuideWay { Auto, Pick, Off }

/// <summary>A field of the editor that needs the keyboard.</summary>
public enum AdminTvSourceChannelField { Name, Number }

/// <summary>The guide inputs of the editor. The way, the source and the key describe one choice.</summary>
public sealed record AdminTvGuideInputs(AdminTvGuideWay Way, string GuideSourceId, string Key, long PlaceholderSeconds)
{
    /// <summary>
    /// What a stored mapping shows as. A pick starts from the guide source of the stored pick, or of the match while that source is on, else from
    /// the first guide source that is on.
    /// </summary>
    internal static AdminTvGuideInputs Of(AdminTvSourceChannel channel, IReadOnlyList<AdminTvSourceChannelsGuide> usable)
    {
        var guide = channel.Guide;
        var stored = guide.GuideSourceId is { } id && (guide.IsPicked || usable.Any(source => source.Id == id)) ? id : null;
        return new(guide.IsPicked ? AdminTvGuideWay.Pick : guide.IsOff ? AdminTvGuideWay.Off : AdminTvGuideWay.Auto,
            stored ?? (usable.Count > 0 ? usable[0].Id : ""), guide.IsPicked ? guide.ChannelKey ?? "" : "", guide.PlaceholderSeconds);
    }

    internal bool SameMapping(AdminTvGuideInputs other) => Way == other.Way && (Way != AdminTvGuideWay.Pick || (Key == other.Key && GuideSourceId == other.GuideSourceId));
}

/// <summary>
/// One live channel in its dialog (WebUI <c>ChannelEditDialog</c>): its name and number in the lineup, what its programs are, and where its guide
/// comes from. A name or a number set here stays through a refresh of the source. One thread, the page's.
/// <para>
/// When the channel changed while the dialog was open, the dialog stays: it reads the channel again, keeps what was typed, takes the newer value
/// of what was left alone, says what changed, and the next save carries the newer validator.
/// </para>
/// </summary>
public sealed class AdminTvSourceChannelEditor : IDisposable
{
    public const int MaxNameLength = 200;
    public const int MaxNumberLength = 12;
    private static readonly TimeSpan SearchWait = TimeSpan.FromMilliseconds(250);

    private readonly AdminTvGuideOffers _offers;
    private readonly string _sourceId;
    private readonly string _numberMode;
    private IReadOnlyList<AdminTvSourceChannelsGuide> _guides;
    private Dictionary<string, string> _refusals = new(StringComparer.Ordinal);
    private CancellationTokenSource? _typing;
    private string _query = "";
    private string? _error;
    private bool _disposed;

    /// <param name="numberMode">How the source numbers its channels: its own number is offered in <c>source</c> mode alone.</param>
    public AdminTvSourceChannelEditor(AdminTvGuideOffers offers, string sourceId, AdminTvSourceChannel channel, IReadOnlyList<AdminTvSourceChannelsGuide> guides, string numberMode)
    {
        _offers = offers;
        _sourceId = sourceId;
        _numberMode = numberMode;
        _guides = guides;
        Channel = channel;
        Name = channel.Name;
        Number = channel.Number ?? "";
        Kind = Presentation.KnownKind(channel.ProgramKind);
        Guide = AdminTvGuideInputs.Of(channel, UsableGuides);
        Suggested = new(offers, Raise, IsUsable);
        Search = new(offers, Raise);
    }

    public event Action? Changed;
    /// <summary>Everything that changed was written.</summary>
    public event Action? Saved;
    internal event Action<string>? Failed;
    public event Action<AdminTvSourceChannelField>? FocusAsked;

    /// <summary>The channel the inputs are compared with: as listed, then as last written from here or read again.</summary>
    public AdminTvSourceChannel Channel { get; private set; }
    public string Name { get; private set; }
    public string Number { get; private set; }
    /// <summary>One of <see cref="AdminTvSourceChannelsPresentation.ProgramKinds"/>.</summary>
    public string Kind { get; private set; }
    public AdminTvGuideInputs Guide { get; private set; }
    /// <summary>The search of the guide channels as it is typed.</summary>
    public string Typed { get; private set; } = "";

    public AdminTvGuideSuggested Suggested { get; }
    public AdminTvGuideSearch Search { get; }

    public string Title => Text.T("live.channel.title", ("name", Channel.Name));
    public string Description => Text.T("live.channel.description", ("source", Channel.SourceName ?? Channel.Name));

    public bool IsSaving { get; private set; }
    /// <summary>A part of what was changed is written, whatever became of the rest.</summary>
    public bool HasWritten { get; private set; }
    /// <summary>The channel no longer exists.</summary>
    public bool IsGone { get; private set; }
    /// <summary>What someone else changed while the dialog was open, by name; null while nothing is known to have changed.</summary>
    public IReadOnlyList<string>? ChangedElsewhere { get; private set; }
    /// <summary>The line that names <see cref="ChangedElsewhere"/>, or null.</summary>
    public string? ChangedFieldsText => ChangedElsewhere is { Count: > 0 } fields ? Text.T("live.channel.changedFields", ("fields", AppStrings.JoinList([.. fields]))) : null;

    public string? NameError => _refusals.GetValueOrDefault("name");
    public string? NumberError => HasBadNumber ? Text.T("channels.field.numberInvalid") : _refusals.GetValueOrDefault("number");
    public string? KindError => _refusals.GetValueOrDefault("program_kind");
    /// <summary>What went wrong, unless a field says it.</summary>
    public string? Error => _refusals.ContainsKey("name") || _refusals.ContainsKey("number") ? null : _error;

    private string StoredNumber => Channel.Number ?? "";
    private string StoredKind => Presentation.KnownKind(Channel.ProgramKind);
    private AdminTvGuideInputs StoredGuide => AdminTvGuideInputs.Of(Channel, UsableGuides);
    private bool HasBadNumber => Presentation.IsBadNumber(Number, StoredNumber, Channel.SourceNumber);
    private bool HasNewIdentity => Name.Trim() != Channel.Name || Number.Trim() != StoredNumber || Kind != StoredKind;
    private bool HasNewGuide => !Guide.SameMapping(StoredGuide) || Guide.PlaceholderSeconds != StoredGuide.PlaceholderSeconds;
    public bool IsDirty => HasNewIdentity || HasNewGuide;
    public bool CanSave => !IsSaving && !IsGone && IsDirty;

    /// <summary>What is said of numbering in list order, or null.</summary>
    public string? ListOrderHint => _numberMode == "list_order" ? Text.T("live.channel.listOrderHint") : null;
    /// <summary>The number the source gives, where the source numbers its channels; null when it gives none.</summary>
    public string? SourceNumber => _numberMode == "source" && Channel.SourceNumber is { Length: > 0 } number ? number : null;
    /// <summary>The source's number, while another is typed; null when there is none to go back to.</summary>
    public string? OfferedNumber => SourceNumber is { } number && Number.Trim() != number ? number : null;

    // --- The guide ----------------------------------------------------------------

    /// <summary>The guide sources that are on: one that is off takes no pick.</summary>
    public IReadOnlyList<AdminTvSourceChannelsGuide> UsableGuides => [.. _guides.Where(guide => guide.Enabled)];
    /// <summary>
    /// The guide sources in the menu. The one a stored pick names stays listed while it is off, so that the pick shows where it points; it cannot
    /// be chosen again.
    /// </summary>
    public IReadOnlyList<AdminTvSourceChannelsGuide> ListedGuides =>
        [.. _guides.Where(guide => guide.Enabled || (Channel.Guide.IsPicked && guide.Id == Channel.Guide.GuideSourceId))];
    public bool CanPick => UsableGuides.Count > 0;
    /// <summary>Suggestions are offered at once for a channel with no guide, and before a search when one is picked by hand.</summary>
    public bool OffersSuggestions => CanPick && (!Channel.HasGuide || Guide.Way == AdminTvGuideWay.Pick);
    public bool IsPicked(AdminTvGuideOffer offer) => Guide.Way == AdminTvGuideWay.Pick && Guide.Key == offer.Key && Guide.GuideSourceId == offer.GuideSourceId;
    private bool IsUsable(string id) => _guides.Any(guide => guide.Enabled && guide.Id == id);
    public bool CanSearch => Guide.Way == AdminTvGuideWay.Pick && IsUsable(Guide.GuideSourceId);
    /// <summary>A search was sent: its result is shown under the box.</summary>
    public bool HasSearch => CanSearch && _query.Length > 0 && _query == Typed.Trim();
    private bool InvalidPick => Guide.Way == AdminTvGuideWay.Pick && (Guide.Key.Length == 0 || (!Guide.SameMapping(StoredGuide) && !CanSearch));
    public string SearchPlaceholder => Channel.GuideId ?? Channel.Name;

    /// <summary>Starts to read what the dialog offers.</summary>
    public void Open() => Look();

    /// <summary>The guide sources as they are now.</summary>
    public void Follow(IReadOnlyList<AdminTvSourceChannelsGuide> guides)
    {
        if (_disposed || guides.SequenceEqual(_guides)) return;
        _guides = guides;
        if (!IsUsable(Guide.GuideSourceId) && !(Guide.Way == AdminTvGuideWay.Pick && Guide.SameMapping(StoredGuide)))
            Guide = Guide with { GuideSourceId = UsableGuides.FirstOrDefault()?.Id ?? "", Key = "" };
        _offers.MarkStale();
        RefreshOffers();
        Raise();
    }

    internal void RefreshOffers()
    {
        _suggesting = false;
        Look();
    }

    public void SetName(string text)
    {
        if (text == Name) return;
        Name = text;
        Forget("name");
        Raise();
    }

    public void SetNumber(string text)
    {
        if (text == Number) return;
        Number = text;
        Forget("number");
        Raise();
    }

    public void UseSourceNumber()
    {
        if (OfferedNumber is { } number) SetNumber(number);
    }

    public void SetKind(string kind)
    {
        if (kind == Kind) return;
        Kind = kind;
        Forget("program_kind");
        Raise();
    }

    public void SetWay(AdminTvGuideWay way)
    {
        if (way == Guide.Way || (way == AdminTvGuideWay.Pick && !CanPick)) return;
        _error = null;
        SetGuide(Guide with { Way = way });
    }

    /// <summary>Another guide source: a key belongs to its guide.</summary>
    public void SetGuideSource(string id)
    {
        if (IsUsable(id) && id != Guide.GuideSourceId) SetGuide(Guide with { GuideSourceId = id, Key = "" });
    }

    public void Pick(AdminTvGuideOffer offer)
    {
        if (!IsUsable(offer.GuideSourceId) || IsSaving || _disposed) return;
        if (offer.Reason == null && (!HasSearch || Search.IsPending || !Search.Offers.Contains(offer))) return;
        _error = null;
        SetGuide(Guide with { Way = AdminTvGuideWay.Pick, GuideSourceId = offer.GuideSourceId, Key = offer.Key });
    }

    public void SetPlaceholder(long seconds)
    {
        if (seconds != Guide.PlaceholderSeconds) SetGuide(Guide with { PlaceholderSeconds = seconds });
    }

    private void SetGuide(AdminTvGuideInputs guide)
    {
        Guide = guide;
        Raise();
        Look();
    }

    public void SetTyped(string text)
    {
        if (text == Typed) return;
        Typed = text;
        Cancel();
        Raise();
        if (Typed.Trim() != _query) _ = SearchWhenRestedAsync();
    }

    private async Task SearchWhenRestedAsync()
    {
        using var typing = new CancellationTokenSource();
        _typing = typing;
        try { await Task.Delay(SearchWait, _offers.Time, typing.Token); }
        catch (OperationCanceledException) { return; }
        finally { if (ReferenceEquals(_typing, typing)) _typing = null; }
        _query = Typed.Trim();
        Raise();
        Look();
    }

    private bool _suggesting;

    /// <summary>Reads the suggestions once they are offered, and searches the chosen guide: it lists thousands, so only a search of it is worth showing.</summary>
    private void Look()
    {
        if (_disposed) return;
        if (OffersSuggestions && !_suggesting)
        {
            _suggesting = true;
            _ = Suggested.FollowAsync(Channel.ChannelId);
        }
        _ = Search.AskAsync(CanSearch ? [Guide.GuideSourceId] : [], _query);
    }

    // --- Saving ---------------------------------------------------------------------

    /// <summary>
    /// Writes what changed: name, number and program type first, then the guide under the validator the first write answered. A rename that landed
    /// before the guide write failed is not sent again.
    /// </summary>
    public async Task SaveAsync()
    {
        if (_disposed || !CanSave || !_offers.Owner.IsCurrent) return;
        if (Name.Trim().Length == 0)
        {
            _refusals = new(StringComparer.Ordinal) { ["name"] = Text.T("live.field.nameRequired") };
            Raise();
            FocusAsked?.Invoke(AdminTvSourceChannelField.Name);
            return;
        }
        if (HasBadNumber)
        {
            FocusAsked?.Invoke(AdminTvSourceChannelField.Number);
            return;
        }
        if (InvalidPick)
        {
            _error = Text.T("live.mapping.pickOne");
            Raise();
            return;
        }
        using var write = AdminTvSourceChannelsController.CaptureWrite(_offers.Owner);
        if (write == null) return;
        IsSaving = true;
        _error = null;
        _refusals = new(StringComparer.Ordinal);
        Raise();
        var saved = false;
        try
        {
            if (HasNewIdentity) await WriteIdentityAsync(write);
            // A guide can have been turned off while the identity write was in flight.
            if (InvalidPick) _error = Text.T("live.mapping.pickOne");
            else if (HasNewGuide)
            {
                var choice = Guide.Way switch
                {
                    AdminTvGuideWay.Pick => AdminTvGuideChoice.Pick(Guide.GuideSourceId, Guide.Key),
                    AdminTvGuideWay.Off => AdminTvGuideChoice.Off,
                    _ => AdminTvGuideChoice.Auto,
                };
                await _offers.Api.SetGuideAsync(write, Channel.ChannelId, Channel.Etag, choice, Guide.PlaceholderSeconds);
            }
            saved = _error == null;
        }
        catch (Exception error)
        {
            if (!write.IsCurrent) return;
            if (!_disposed && Presentation.IsConflict(error)) await CarryOverAsync();
            else
            {
                _error = AdminTvChannelsPresentation.ErrorText(error);
                _refusals = new(Presentation.Refusals(error), StringComparer.Ordinal);
            }
        }
        finally { IsSaving = false; }
        if (!write.IsCurrent) return;
        if (saved) Saved?.Invoke();
        else if (_disposed) Failed?.Invoke(_error ?? Text.T("common.actionFailed"));
        else Raise();
    }

    private async Task WriteIdentityAsync(MonitorAuthorityLease write)
    {
        var (name, number) = (Name.Trim(), Number.Trim());
        var changes = new JsonObject();
        if (name != Channel.Name) changes["name"] = name;
        // A cleared number stays empty.
        if (number != StoredNumber) changes["number"] = number.Length > 0 ? number : null;
        if (Kind != StoredKind) changes["program_kind"] = Kind.Length > 0 ? Kind : null;
        var etag = await _offers.Api.EditAsync(write, Channel.ChannelId, Channel.Etag, changes);
        HasWritten = true;
        Channel = Channel with
        {
            Etag = etag ?? Channel.Etag, Name = name, Number = number.Length > 0 ? number : null, ProgramKind = Kind.Length > 0 ? Kind : null,
        };
    }

    /// <summary>After a write that found the channel changed: the channel as it is now, with what was typed kept.</summary>
    private async Task CarryOverAsync()
    {
        AdminTvSourceChannel? latest;
        try
        {
            // The change can have moved the channel off the page shown or out of its filters: it is asked for by its id alone.
            var page = await _offers.Api.PageAsync(_offers.Owner, _sourceId, AdminTvSourceChannelFilter.Everything, 1, channelId: Channel.ChannelId);
            latest = page.Items.FirstOrDefault(item => item.ChannelId == Channel.ChannelId);
        }
        catch (Exception error)
        {
            _error = AdminTvChannelsPresentation.ErrorText(error);
            return;
        }
        if (latest == null)
        {
            IsGone = true;
            return;
        }
        var previous = Channel;
        var (had, has) = (StoredGuide, AdminTvGuideInputs.Of(latest, UsableGuides));
        var changed = new List<string>();
        if (latest.Name != previous.Name) changed.Add(Text.T("live.field.name"));
        if ((latest.Number ?? "") != (previous.Number ?? "")) changed.Add(Text.T("live.channel.number"));
        if (latest.ProgramKind != previous.ProgramKind) changed.Add(Text.T("channels.field.programKind"));
        if (has != had) changed.Add(Text.T("live.mapping.legend"));
        if (latest.Enabled != previous.Enabled) changed.Add(Text.T("live.channel.onOff"));
        ChangedElsewhere = changed;
        // What was left alone takes the newer value; what was typed stays.
        if (Name.Trim() == previous.Name) Name = latest.Name;
        if (Number.Trim() == (previous.Number ?? "")) Number = latest.Number ?? "";
        if (Kind == Presentation.KnownKind(previous.ProgramKind)) Kind = Presentation.KnownKind(latest.ProgramKind);
        // The length of the empty slots can change on its own, although it is written with the mapping.
        Guide = (Guide.SameMapping(had) ? has : Guide) with { PlaceholderSeconds = Guide.PlaceholderSeconds == had.PlaceholderSeconds ? has.PlaceholderSeconds : Guide.PlaceholderSeconds };
        Channel = latest;
        Look();
    }

    /// <summary>Editing a field takes back what was said of it. The failure's own text goes with the last of them: it was only shown through its fields.</summary>
    private void Forget(string field)
    {
        if (_refusals.Remove(field) && _refusals.Count == 0) _error = null;
    }

    private void Raise()
    {
        if (!_disposed) Changed?.Invoke();
    }

    private void Cancel()
    {
        var typing = _typing;
        _typing = null;
        try { typing?.Cancel(); } catch (ObjectDisposedException) { }
    }

    /// <summary>The dialog was closed. A write on its way still lands.</summary>
    public void Dispose()
    {
        _disposed = true;
        Cancel();
        Suggested.Dispose();
        Search.Dispose();
    }
}
