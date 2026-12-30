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
    private readonly Dictionary<(ApiIdentityContext, bool, int), WrappedInvitationState> _states = [];

    public static WrappedInvitations For(SiloApiClient client) => Instances.GetValue(client, static value => new WrappedInvitations(WrappedApi.For(value)));

    /// <summary>The year the season is about today, or null outside it.</summary>
    public int? Season => WrappedSeason.YearFor(_now());

    public WrappedInvitationState StateOf(WrappedAccess access, bool server, int year)
    {
        lock (_gate) return _states.GetValueOrDefault((access.Identity, server, year));
    }

    /// <summary>Asks for the prompt. Any later call, and any failure, asks nothing again.</summary>
    public async Task<WrappedInvitationState> ClaimAsync(WrappedAccess access, bool server, int year)
    {
        var key = (access.Identity, server, year);
        lock (_gate)
        {
            if (_states.TryGetValue(key, out var known)) return known;
            if (Season != year || !access.HasProfile || !access.IsCurrent) return WrappedInvitationState.Unasked;
            _states[key] = WrappedInvitationState.Asking;
        }
        var won = false;
        try { won = await api.SendInvitationAsync(access, PathFor(server), year, _zone(), "claim").ConfigureAwait(false) == "prompt"; }
        catch (Exception error) when (error is ApiException or HttpRequestException or OperationCanceledException or System.Text.Json.JsonException or IOException or InvalidOperationException) { }
        lock (_gate)
        {
            // Opening the recap by hand meanwhile has already answered the invitation.
            if (_states[key] == WrappedInvitationState.Asking) _states[key] = won ? WrappedInvitationState.Prompt : WrappedInvitationState.Hidden;
            return _states[key];
        }
    }

    /// <summary>The viewer has answered the card.</summary>
    public void Hide(WrappedAccess access, bool server, int year)
    {
        lock (_gate) _states[(access.Identity, server, year)] = WrappedInvitationState.Hidden;
    }

    /// <summary>The recap was opened by hand in its season: no card for it any more. A failed save leaves the invitation for the next visit.</summary>
    public async Task DismissAsync(WrappedAccess access, bool server, int year)
    {
        Hide(access, server, year);
        if (Season != year) return;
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
