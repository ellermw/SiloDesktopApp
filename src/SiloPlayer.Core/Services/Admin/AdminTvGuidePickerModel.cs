using SiloPlayer.Core.Models.Admin;
using Presentation = SiloPlayer.Core.Services.Admin.AdminTvSourceChannelsPresentation;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourceChannelsText;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>The channel a guide is picked for: its id, the validator its write needs, its name, and the guide it has.</summary>
public sealed record AdminTvGuideTarget(string ChannelId, string Etag, string Name, AdminTvGuideMapping Guide)
{
    public static AdminTvGuideTarget Of(AdminTvSourceChannel channel) => new(channel.ChannelId, channel.Etag, channel.Name, channel.Guide);
}

/// <summary>
/// One opening of the guide picker (WebUI <c>GuidePicker</c>): the guide channels the server suggests, best first, each mapped in one click, and a
/// search of the guides for one it did not suggest. A pick writes the channel's guide alone, under its validator. One thread, the page's.
/// <para>
/// It serves any page with a live channel: give it the channel, the guide sources, and hear <see cref="Written"/>. Make one for each opening, so
/// that a pick that lands after the picker was closed and opened again does not close the newer opening.
/// </para>
/// </summary>
public sealed class AdminTvGuidePickerModel : IDisposable
{
    private static readonly TimeSpan SearchWait = TimeSpan.FromMilliseconds(250);
    // Where the search looks, as last chosen: it stays for the next channel. Null is every guide.
    private static string? s_searchedGuide;

    private readonly AdminTvGuideOffers _offers;
    private CancellationTokenSource? _typing;
    private string? _chosenGuide = s_searchedGuide;
    private string _query = "";
    private bool _disposed;

    /// <param name="guides">Every guide source. Only those that are on are offered or searched: one that is off is never refreshed.</param>
    public AdminTvGuidePickerModel(AdminTvGuideOffers offers, AdminTvGuideTarget target, IReadOnlyList<AdminTvSourceChannelsGuide> guides)
    {
        _offers = offers;
        Target = target;
        Guides = Usable(guides);
        Suggested = new(offers, Raise, id => Guides.Any(guide => guide.Id == id));
        Search = new(offers, Raise);
    }

    public event Action? Changed;
    public event Action<AdminTvListToast>? Toast;
    /// <summary>The channel as it was written; null when a pick found it changed, so that it has to be read again.</summary>
    public event Action<AdminTvSourceChannel?>? Written;

    public AdminTvGuideTarget Target { get; private set; }
    /// <summary>The guide sources that are on.</summary>
    public IReadOnlyList<AdminTvSourceChannelsGuide> Guides { get; private set; }
    public AdminTvGuideSuggested Suggested { get; }
    public AdminTvGuideSearch Search { get; }

    public string Title => Text.T("live.suggest.title", ("name", Target.Name));
    /// <summary>With several guides each offer names its own, and the search can look in one.</summary>
    public bool HasSeveralGuides => Guides.Count > 1;
    public string GuideName(string id) => Guides.FirstOrDefault(guide => guide.Id == id)?.Name ?? id;

    /// <summary>The guide searched, or null for every one that is on.</summary>
    public string? SearchedGuide => Guides.Any(guide => guide.Id == _chosenGuide) ? _chosenGuide : null;
    public string Typed { get; private set; } = "";
    /// <summary>One list at a time: what a search finds takes the place of what is suggested.</summary>
    public bool IsSearching => Typed.Trim().Length > 0;
    /// <summary>The list on screen is not answered yet.</summary>
    public bool IsWaiting => IsSearching ? _query != Typed.Trim() || Search.IsPending : Suggested.IsPending;
    public IReadOnlyList<AdminTvGuideOffer> Offers => IsSearching ? Search.Offers : Suggested.Offers;

    /// <summary>A write is on its way: nothing else can be picked.</summary>
    public bool IsPicking { get; private set; }
    private bool _conflicted;
    public bool CanWrite => !_disposed && !IsPicking && !_conflicted && Guides.Count > 0;
    public string? Error { get; private set; }
    public bool OffersOff => !Target.Guide.IsOff;
    /// <summary>What was set by hand can be handed back.</summary>
    public bool OffersAuto => Target.Guide.IsOff || Target.Guide.IsPicked;

    /// <summary>Whether this is the guide channel the channel already uses.</summary>
    public bool IsCurrent(AdminTvGuideOffer offer) => offer.IsOf(Target.Guide);

    /// <summary>What an offer is marked with: that the channel has it, or why it is suggested. Good: more than a resemblance.</summary>
    public (string Text, bool Good)? BadgeOf(AdminTvGuideOffer offer) => IsCurrent(offer) ? (Text.T("live.suggest.current"), false)
        : Presentation.ReasonText(offer.Reason) is { } reason ? (reason, offer.Reason is "guide_id" or "same_name") : null;

    /// <summary>Starts to read. Opening the picker writes nothing.</summary>
    public void Open() => _ = Suggested.FollowAsync(Target.ChannelId);

    /// <summary>The channel or the guide sources as they are now: an open picker goes on with them.</summary>
    public void Follow(AdminTvGuideTarget target, IReadOnlyList<AdminTvSourceChannelsGuide> guides)
    {
        if (_disposed || target.ChannelId != Target.ChannelId) return;
        var usable = Usable(guides);
        if (target.Etag != Target.Etag) _conflicted = false;
        if (!usable.SequenceEqual(Guides)) _offers.MarkStale();
        Target = target;
        Guides = usable;
        Ask();
        _ = Suggested.FollowAsync(target.ChannelId);
        Raise();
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
        Ask();
    }

    /// <summary>Searches one guide, or every one with null. It stays so for the next channel.</summary>
    public void SearchIn(string? guideId)
    {
        s_searchedGuide = _chosenGuide = guideId;
        Ask();
        Raise();
    }

    private void Ask() => _ = Search.AskAsync(SearchedGuide is { } one ? [one] : [.. Guides.Select(guide => guide.Id)], _query);

    /// <summary>Maps the channel to a guide channel.</summary>
    public Task PickAsync(AdminTvGuideOffer offer)
    {
        if (IsWaiting || !Guides.Any(guide => guide.Id == offer.GuideSourceId) || !Offers.Contains(offer)
            || (IsSearching && SearchedGuide is { } id && id != offer.GuideSourceId)) return Task.CompletedTask;
        return WriteAsync(AdminTvGuideChoice.Pick(offer.GuideSourceId, offer.Key),
            Text.T("live.suggest.picked", ("name", Target.Name), ("guide", offer.Label)));
    }

    /// <summary>Leaves the channel without a guide, through every refresh.</summary>
    public Task PickNoneAsync() => WriteAsync(AdminTvGuideChoice.Off, Text.T("live.channel.saved"));

    /// <summary>Hands the channel back to automatic matching.</summary>
    public Task PickAutoAsync() => WriteAsync(AdminTvGuideChoice.Auto, Text.T("live.channel.saved"));

    private async Task WriteAsync(AdminTvGuideChoice choice, string said)
    {
        // Also a second press in the same moment.
        if (!CanWrite) return;
        using var write = AdminTvSourceChannelsController.CaptureWrite(_offers.Owner);
        if (write == null) return;
        var target = Target;
        IsPicking = true;
        Error = null;
        Raise();
        AdminTvSourceChannel? written = null;
        var heard = true;
        try
        {
            // The length of the empty slots stays as it is set.
            written = await _offers.Api.SetGuideAsync(write, target.ChannelId, target.Etag, choice);
            if (!write.IsCurrent) return;
            Toast?.Invoke(new(AdminTvToastKind.Success, said));
        }
        catch (Exception error)
        {
            if (!write.IsCurrent) return;
            heard = Presentation.IsConflict(error);
            _conflicted = heard && target.Etag == Target.Etag;
            Error = heard ? Text.T("live.suggest.changed") : AdminTvChannelsPresentation.ErrorText(error);
            if (_disposed) Toast?.Invoke(new(AdminTvToastKind.Error, Error));
        }
        finally { IsPicking = false; }
        if (heard) Written?.Invoke(written);
        Raise();
    }

    private static AdminTvSourceChannelsGuide[] Usable(IReadOnlyList<AdminTvSourceChannelsGuide> guides) => [.. guides.Where(guide => guide.Enabled)];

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

    /// <summary>The picker was closed. A write on its way still lands, and is still heard.</summary>
    public void Dispose()
    {
        _disposed = true;
        Cancel();
        Suggested.Dispose();
        Search.Dispose();
    }
}
