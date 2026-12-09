using SiloPlayer.Core.Api;

namespace SiloPlayer.Core.Services.DirectConnections;

/// <summary>
/// Feeds <see cref="AuthService"/> changes to <see cref="DirectConnectionService"/>: sign-in and account change
/// (<see cref="AuthService.UserChanged"/>), sign-out (<see cref="AuthService.LoggedOut"/>) and profile change
/// (<see cref="AuthService.ProfileChanged"/>, which refetches the capability). A server change through
/// <see cref="SiloApiClient.SetBaseUrl"/> ends the session the service holds; its next request sees that, and the next sign-in
/// on the new server replaces the account. Nothing creates this binding yet: a later task wires it at start-up.
/// </summary>
public sealed class DirectConnectionAuthBinding : IDisposable
{
    private readonly AuthService _auth;
    private readonly IDirectConnectionsApi _api;
    private readonly DirectConnectionService _service;
    private int _disposed;

    public DirectConnectionAuthBinding(AuthService auth, IDirectConnectionsApi api, DirectConnectionService service)
    {
        _auth = auth;
        _api = api;
        _service = service;
        _auth.UserChanged += OnUserChanged;
        _auth.LoggedOut += OnLoggedOut;
        _auth.ProfileChanged += OnProfileChanged;
        OnUserChanged();
    }

    private void OnUserChanged()
    {
        // SetTokens raises this before the account is read; nothing changes until there is one.
        if (_auth.CurrentUser?.Id is not { Length: > 0 } accountId) return;
        if (_api.CaptureSession(accountId) is { } session) _service.SetAccount(session);
    }

    private void OnLoggedOut() => _ = _service.SignOutAsync();

    private void OnProfileChanged() => _service.Refetch();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _auth.UserChanged -= OnUserChanged;
        _auth.LoggedOut -= OnLoggedOut;
        _auth.ProfileChanged -= OnProfileChanged;
    }
}
