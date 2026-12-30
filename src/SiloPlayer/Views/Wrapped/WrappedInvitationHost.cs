using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services.Wrapped;
using SiloPlayer.Services;

namespace SiloPlayer.Views.WrappedStory;

/// <summary>What the invitation asks of the page and the window it waits in.</summary>
public sealed class WrappedInvitationPlace
{
    /// <summary>Server invitations share the launcher's authority for the lifetime of the capabilities answer.</summary>
    public WrappedAccess? Access { get; init; }
    /// <summary>Whether this profile may be invited at all (capability, introduction). A failure counts as no.</summary>
    public required Func<WrappedApi, WrappedAccess, CancellationToken, Task<bool>> MayInvite { get; init; }
    /// <summary>The page has its content and nothing lies over the window.</summary>
    public required Func<bool> Quiet { get; init; }
    /// <summary>Playback has taken the window.</summary>
    public required Func<bool> Playing { get; init; }
    public required Func<int, WrappedInvitationText> Text { get; init; }
    public required Func<WrappedApi, WrappedAccess, WrappedStorySource> Story { get; init; }
    public bool Server { get; init; }
}

/// <summary>
/// The seasonal invitation of one page (official <c>SeasonalWrapped.tsx</c>, <c>WrappedInvitation.tsx</c>). While its page is shown
/// in the season it waits for a quiet window, asks for the one prompt, waits again and shows the card. A prompt that could not be
/// shown is kept for the next visit.
/// </summary>
public sealed class WrappedInvitationHost
{
    private static readonly TimeSpan Look = TimeSpan.FromMilliseconds(500);
    private readonly FrameworkElement _page;
    private readonly WrappedInvitationPlace _place;
    private readonly DispatcherQueueTimer _timer;
    private CancellationTokenSource? _visit;
    private WrappedInvitations? _invitations;
    private WrappedAccess? _access;
    private WrappedOffer? _offer;
    private int _year;

    public WrappedInvitationHost(FrameworkElement page, WrappedInvitationPlace place)
    {
        (_page, _place) = (page, place);
        _timer = page.DispatcherQueue.CreateTimer();
        _timer.Tick += (_, _) => OnTick();
    }

    public WrappedOverlay? Card { get; private set; }
    public WrappedOverlay? Story { get; private set; }
    public bool IsWaiting => _visit != null;

    /// <summary>The page is shown and has its content.</summary>
    public void Start()
    {
        Stop();
        if (App.Services.GetService<SiloApiClient>() is not { } client) return;
        _invitations = WrappedSeasonal.For(client);
        var visit = _visit = new();
        if (Card is { } open && _invitations.Season != _year) open.Close();
        if (_invitations.Season is not { } year)
        {
            // The season may begin while the page stays open.
            var now = DateTime.Now;
            Wait(TimeSpan.FromSeconds(Math.Clamp((now.Date.AddDays(1) - now).TotalSeconds + 1, 1, 3600)));
            return;
        }
        var api = WrappedApi.For(client);
        var access = _place.Access ?? api.Capture();
        if (!access.HasProfile || !WrappedSeasonal.CanAnswer
            || _invitations.StateOf(access, _place.Server, year) == WrappedInvitationState.Hidden) return;
        _ = PrepareAsync(api, access, year, visit.Token);
    }

    /// <summary>The page is left. A card or a story that is open stays until the viewer closes it.</summary>
    public void Stop()
    {
        // An open card still needs the season and playback checks while its page is away.
        if (Card == null) _timer.Stop();
        _visit?.Cancel();
        _visit = null;
        _offer = null;
    }

    private async Task PrepareAsync(WrappedApi api, WrappedAccess access, int year, CancellationToken ct)
    {
        bool may;
        try { may = await _place.MayInvite(api, access, ct); }
        catch (Exception error) when (error is ApiException or HttpRequestException or OperationCanceledException or System.Text.Json.JsonException or IOException or InvalidOperationException) { return; }
        if (!may || ct.IsCancellationRequested || !access.IsCurrent) return;
        (_access, _year, _offer) = (access, year, new(_invitations!, access, _place.Server, year));
        Wait(Look);
    }

    private void Wait(TimeSpan time)
    {
        _timer.Interval = time;
        _timer.IsRepeating = _offer != null;
        _timer.Start();
    }

    private void OnTick()
    {
        if ((Card != null || _offer != null) && _invitations?.Season != _year)
        {
            Card?.Close();
            Stop();
            return;
        }
        if (Card is { IsOpen: true } card)
        {
            // Playback took the window: the card makes way and comes back when it is quiet again.
            if (_place.Playing()) { Card = null; card.Close(); }
            return;
        }
        if (_offer is not { } offer) { _timer.Stop(); if (_visit != null) Start(); return; }
        if (_access is not { } access || _invitations is not { } invitations) return;
        switch (offer.Look(_place.Quiet()))
        {
            case WrappedOfferStep.Claim:
                // Not bound to the visit: an answer that comes after the page was left is kept.
                _ = invitations.ClaimAsync(access, _place.Server, _year);
                break;
            case WrappedOfferStep.Show:
                Show(access, invitations);
                break;
            case WrappedOfferStep.Done:
                _timer.Stop();
                _offer = null;
                break;
        }
    }

    private void Show(WrappedAccess access, WrappedInvitations invitations)
    {
        if (_page.XamlRoot is not { } root) return;
        var year = _year;
        var card = new WrappedInvitationCard(() => _place.Text(year), _place.Server, 16 * (App.Services.GetService<AccessibilityService>()?.TextScaleFactor ?? 1));
        card.Fit(root.Size.Width, root.Size.Height);
        void Refit(XamlRoot sender, XamlRootChangedEventArgs args) => card.Fit(sender.Size.Width, sender.Size.Height);
        root.Changed += Refit;
        var overlay = Card = WrappedOverlay.Open(root, card, _place.Text(year).Title, access, dimmed: true, () => card.WatchButton, FirstControl);
        overlay.Closed += () =>
        {
            root.Changed -= Refit;
            // Playback, season expiry and loss of authority are not answers from the viewer.
            if (!ReferenceEquals(Card, overlay)) return;
            Card = null;
            if (access.IsCurrent && invitations.Season == year) invitations.Hide(access, _place.Server, year);
        };
        card.Later += overlay.Close;
        card.Watch += () =>
        {
            if (!ReferenceEquals(Card, overlay) || !overlay.IsOpen) return;
            if (!access.IsCurrent || invitations.Season != year) { overlay.Close(); Stop(); return; }
            var client = App.Services.GetRequiredService<SiloApiClient>();
            // The story first, so that the page does not show between the two.
            var story = Story = WrappedOverlay.OpenStory(root, _place.Story(WrappedApi.For(client), access), client, access, year, FirstControl);
            story.Closed += () => { if (ReferenceEquals(Story, story)) Story = null; };
            overlay.Close();
        };
    }

    private Control? FirstControl() => _page is { IsLoaded: true } ? Microsoft.UI.Xaml.Input.FocusManager.FindFirstFocusableElement(_page) as Control : null;
}
