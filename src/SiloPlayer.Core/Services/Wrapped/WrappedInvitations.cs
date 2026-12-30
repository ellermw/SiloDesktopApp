using System.Runtime.CompilerServices;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Core.Services.Wrapped;

public enum WrappedInvitationState { Unasked, Asking, Prompt, Hidden }

/// <summary>
/// The seasonal invitation's one prompt per profile, edition and year (official <c>wrappedAccess.ts</c>). The server gives it out
/// once, so it is asked for at most once while the app runs, whatever becomes of the answer, and a prompt that was won is kept
/// until the viewer has seen it: Home may reload or be left meanwhile.
/// </summary>
public sealed class WrappedInvitations(WrappedApi api, Func<DateTime>? now = null, Func<string>? zone = null)
{
    private static readonly ConditionalWeakTable<SiloApiClient, WrappedInvitations> Instances = new();
    private readonly Func<DateTime> _now = now ?? (() => DateTime.Now);
    private readonly Func<string> _zone = zone ?? AdminInsightsRules.DetectTimezone;
    private readonly object _gate = new();
    // A profile switch retires request authority, but not the profile's one prompt in this session.
    private readonly record struct Key(string BaseUrl, long Session, string? Profile, bool Server, int Year);
    private static Key KeyFor(WrappedAccess access, bool server, int year) => new(access.Identity.BaseUrl,
        access.Identity.AuthenticationGeneration, access.Identity.ProfileId, server, year);
    private readonly Dictionary<Key, WrappedInvitationState> _states = [];

    public static WrappedInvitations For(SiloApiClient client) => Instances.GetValue(client, static value => new WrappedInvitations(WrappedApi.For(value)));

    /// <summary>The year the season is about today, or null outside it.</summary>
    public int? Season => WrappedSeason.YearFor(_now());
    public int CurrentYear => _now().Year;

    public WrappedInvitationState StateOf(WrappedAccess access, bool server, int year)
    {
        lock (_gate) return _states.GetValueOrDefault(KeyFor(access, server, year));
    }

    /// <summary>Asks for the prompt. Any later call, and any failure, asks nothing again.</summary>
    public async Task<WrappedInvitationState> ClaimAsync(WrappedAccess access, bool server, int year)
    {
        var key = KeyFor(access, server, year);
        lock (_gate)
        {
            if (Season != year || !access.HasProfile || !access.IsCurrent) return WrappedInvitationState.Unasked;
            if (_states.TryGetValue(key, out var known)) return known;
            _states[key] = WrappedInvitationState.Asking;
        }
        var won = false;
        try { won = await api.SendInvitationAsync(access, PathFor(server), year, _zone(), "claim").ConfigureAwait(false) == "prompt"; }
        catch (Exception error) when (error is ApiException or HttpRequestException or OperationCanceledException or System.Text.Json.JsonException or IOException or InvalidOperationException) { }
        lock (_gate)
        {
            // Opening the recap by hand meanwhile has already answered the invitation.
            if (_states[key] == WrappedInvitationState.Asking) _states[key] = won ? WrappedInvitationState.Prompt : WrappedInvitationState.Hidden;
            return access.IsCurrent ? _states[key] : WrappedInvitationState.Hidden;
        }
    }

    /// <summary>The viewer has answered the card.</summary>
    public void Hide(WrappedAccess access, bool server, int year)
    {
        lock (_gate)
            if (access.IsCurrent) _states[KeyFor(access, server, year)] = WrappedInvitationState.Hidden;
    }

    /// <summary>The recap was opened by hand in its season: no card for it any more. A failed save leaves the invitation for the next visit.</summary>
    public async Task DismissAsync(WrappedAccess access, bool server, int year)
    {
        if (Season != year || !access.IsCurrent) return;
        Hide(access, server, year);
        try { await api.SendInvitationAsync(access, PathFor(server), year, _zone(), "dismiss").ConfigureAwait(false); }
        catch (Exception error) when (error is ApiException or HttpRequestException or OperationCanceledException or System.Text.Json.JsonException or IOException or InvalidOperationException) { }
    }

    private static string PathFor(bool server) => server ? "/api/v2/admin/insights/wrapped/invitation" : WrappedApi.InvitationPath;
}

public enum WrappedOfferStep { Wait, Claim, Show, Done }

/// <summary>
/// When the card may be asked for and when it may be shown: both times only once the window has been quiet for two looks in a row,
/// and never outside the season.
/// </summary>
public sealed class WrappedOffer(WrappedInvitations invitations, WrappedAccess access, bool server, int year)
{
    private const int QuietLooks = 2;
    private int _quiet;

    public WrappedOfferStep Look(bool quiet)
    {
        if (!access.IsCurrent || invitations.Season != year) return WrappedOfferStep.Done;
        var state = invitations.StateOf(access, server, year);
        if (state == WrappedInvitationState.Hidden) return WrappedOfferStep.Done;
        _quiet = quiet && state != WrappedInvitationState.Asking ? _quiet + 1 : 0;
        if (_quiet < QuietLooks) return WrappedOfferStep.Wait;
        _quiet = 0;
        return state == WrappedInvitationState.Prompt ? WrappedOfferStep.Show : WrappedOfferStep.Claim;
    }
}
