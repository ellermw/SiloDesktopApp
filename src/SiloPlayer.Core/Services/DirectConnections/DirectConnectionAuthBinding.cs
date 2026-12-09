using SiloPlayer.Core.Api;

namespace SiloPlayer.Core.Services.DirectConnections;

/// <summary>
/// Feeds <see cref="AuthService"/> changes to <see cref="DirectConnectionService"/>: sign-in and account change
/// (<see cref="AuthService.UserChanged"/>), session retirement (before auth is cleared or replaced) and profile change
/// (<see cref="AuthService.ProfileChanged"/>, which refetches the capability). Nothing creates this binding yet:
/// a later task wires it at start-up.
/// </summary>
public sealed class DirectConnectionAuthBinding : IDisposable
{
    private readonly AuthService _auth;
    private readonly DirectConnectionsApi _api;
    private readonly DirectConnectionService _service;
    private int _disposed;

    public DirectConnectionAuthBinding(AuthService auth, DirectConnectionsApi api, DirectConnectionService service)
    {
        _auth = auth;
        _api = api;
        _service = service;
        _auth.UserChanged += OnUserChanged;
        _auth.DirectConnectionSessionEnding += OnSessionEnding;
        _auth.ProfileChanged += OnProfileChanged;
        OnUserChanged();
    }

    private void OnUserChanged() => _auth.WithDirectConnectionSession(_service.SetAccount);

    private Task OnSessionEnding(DirectConnectionSession session, bool replacing)
        => _service.EndSessionAsync(session, _api.CaptureWithdrawal(session), replacing);

    private void OnProfileChanged() => _service.Refetch();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _auth.UserChanged -= OnUserChanged;
        _auth.DirectConnectionSessionEnding -= OnSessionEnding;
        _auth.ProfileChanged -= OnProfileChanged;
    }
}
