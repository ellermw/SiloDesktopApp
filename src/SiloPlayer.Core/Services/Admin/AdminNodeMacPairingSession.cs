using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>
/// One open Add a Mac dialog (official #6077 <c>useCreateNodePairing</c>, <c>useNodePairing</c>, <c>useRevokeNodePairing</c>): the pairing is created once, then read every
/// two seconds while it is pending, redeemed or failed, and can be cancelled while open. It runs under the page's lease and ends with the dialog: disposing it, the lease
/// retiring (sign-out, another server) or the page leaving stops every read, and an answer that arrives afterwards changes nothing.
/// The command and pairing text are never held here: they go to the reveal callback of the open dialog only.
/// </summary>
public sealed class AdminNodeMacPairingSession : IDisposable
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    private const string Refused = "The server refused this node action. Review permissions, capabilities and values before trying again.";
    // Native-only English: the web shows the transport error message itself, which has no fixed text. Nothing is retried; a pairing that was made anyway expires unused.
    internal const string NotCreated = "The pairing could not be created. Check the connection and try again.";
    internal const string NotCancelled = "The pairing could not be cancelled. Check the connection and try again.";
    private readonly AdminPlaybackAdministrationApi _api;
    private readonly MonitorAuthorityLease _owner;
    private readonly CancellationTokenSource _life;
    private readonly TimeSpan _interval;
    private readonly object _gate = new();
    private string? _id;
    private int _disposed;

    public AdminNodeMacPairingSession(AdminPlaybackAdministrationApi api, MonitorAuthorityLease owner, TimeSpan? interval = null)
    {
        _api = api; _owner = owner; _interval = interval ?? PollInterval;
        _life = CancellationTokenSource.CreateLinkedTokenSource(owner.Token);
    }

    /// <summary>Raised on any change; may be raised off the UI thread.</summary>
    public event Action? Changed;
    /// <summary>The node list changed on the server (created, confirmed or cancelled): the page reads it again.</summary>
    public event Action? NodesChanged;

    public bool Creating { get; private set; }
    public string? CreateError { get; private set; }
    /// <summary>The name the server stored for the node, for the confirmed sentence.</summary>
    public string? Name { get; private set; }
    public bool Created => _id != null;
    public AdminNodePairing? Pairing { get; private set; }
    public bool Revoking { get; private set; }
    public string? RevokeError { get; private set; }
    /// <summary>Until the first read the pairing counts as open, as on the web (state undefined).</summary>
    public bool IsOpen => Pairing == null || Pairing.IsOpen;
    private bool Live => Volatile.Read(ref _disposed) == 0 && !_life.IsCancellationRequested && _owner.IsCurrent;

    /// <summary>Sends the one create request. <paramref name="reveal"/> receives the answer only while this dialog is still open under the same authority.</summary>
    public async Task<bool> CreateAsync(AdminNodeMacPairingForm form, string? group, Action<AdminNodePairingCreated> reveal, AdminPlaybackNodesController? controller = null)
    {
        IReadOnlyDictionary<string, object?> body;
        lock (_gate)
        {
            if (!Live || Creating || _id != null || !form.CanCreate) return false;
            body = form.Body(group); Creating = true; CreateError = null;
        }
        Changed?.Invoke();
        var shown = false; var admitted = true;
        try
        {
            Task Send() => _api.CreatePairingAsync(_owner, body, created =>
            {
                if (!Live) return;
                lock (_gate) { _id = created.Id; Name = created.Name; Pairing = new AdminNodePairing { Id = created.Id, State = created.State, Name = created.Name, Failure = created.Failure }; }
                reveal(created); shown = true;
            }, _life.Token);
            if (controller == null) await Send().ConfigureAwait(false);
            else admitted = await controller.SendPairingAsync(_owner, Send).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!Live) { }
        catch (ApiException error) when (error.StatusCode is >= 400 and < 500 and not 408 or 501) { CreateError = AdminPlaybackNodeText.Reason(error, Refused); }
        catch (Exception error) when (error is not OutOfMemoryException) { CreateError = NotCreated; }
        finally { Creating = false; }
        if (!Live) return false;
        Changed?.Invoke();
        if (admitted) NodesChanged?.Invoke();
        if (shown) _ = PollAsync();
        return shown;
    }

    private async Task PollAsync()
    {
        var token = _life.Token; var id = _id!;
        while (Live)
        {
            try
            {
                var pairing = await _api.PairingAsync(_owner, id, token).ConfigureAwait(false);
                if (!Live) return;
                var confirmed = pairing.State == "confirmed" && Pairing?.State != "confirmed";
                Pairing = pairing; Changed?.Invoke();
                if (confirmed) NodesChanged?.Invoke();
                if (!pairing.IsOpen) return;
            }
            catch (OperationCanceledException) when (!Live) { return; }
            catch (Exception error) when (AdminPlaybackAdministrationApi.IsUnsupported(error) && Live) { return; }
            catch (Exception error) when (error is not OutOfMemoryException) { /* Like the web: a failed read keeps the last status and the next read follows. */ }
            try { await Task.Delay(_interval, token).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Cancel pairing, while it is open. Its outcome is read again at once.</summary>
    public async Task RevokeAsync()
    {
        string id;
        lock (_gate) { if (!Live || _id == null || Revoking || !IsOpen) return; id = _id; Revoking = true; RevokeError = null; }
        Changed?.Invoke();
        try
        {
            await _api.RevokePairingAsync(_owner, id, _life.Token).ConfigureAwait(false);
            var pairing = await _api.PairingAsync(_owner, id, _life.Token).ConfigureAwait(false);
            if (Live) Pairing = pairing;
        }
        catch (OperationCanceledException) when (!Live) { }
        catch (ApiException error) when (error.StatusCode is >= 400 and < 500 and not 408 or 501) { RevokeError = AdminPlaybackNodeText.Reason(error, Refused); }
        catch (Exception error) when (error is not OutOfMemoryException) { RevokeError = NotCancelled; }
        finally { Revoking = false; }
        if (!Live) return;
        Changed?.Invoke(); NodesChanged?.Invoke();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _life.Cancel(); } catch (ObjectDisposedException) { }
        _life.Dispose(); Changed = null; NodesChanged = null;
    }

    public override string ToString() => nameof(AdminNodeMacPairingSession);
}

/// <summary>The status line under an open pairing (official AddMacDialog PairingStatus).</summary>
public enum AdminNodeMacStatusKind { Waiting, Checking, Confirmed, Failed, Expired, Revoked }

public sealed record AdminNodeMacStatus(AdminNodeMacStatusKind Kind, string Text, string? Detail)
{
    public static AdminNodeMacStatus For(AdminNodePairing? pairing, string name)
    {
        static string T(string key, object? args = null) => AdminPlaybackAdministrationText.T("web.admin.nodes.addMac." + key, args);
        return pairing?.State switch
        {
            null or "pending" => new(AdminNodeMacStatusKind.Waiting, T("status.waiting"), null),
            "redeemed" => new(AdminNodeMacStatusKind.Checking, T("status.checking"), null),
            "confirmed" => new(AdminNodeMacStatusKind.Confirmed, T("status.confirmed", new { name = AdminPlaybackNodeText.Plain(name) }), null),
            "failed" => new(AdminNodeMacStatusKind.Failed, FailureText(pairing.Failure), T("status.retrying")),
            "expired" => new(AdminNodeMacStatusKind.Expired, T("status.expired"), null),
            _ => new(AdminNodeMacStatusKind.Revoked, T("status.revoked"), null),
        };
    }

    public static string FailureText(string? failure) => AdminPlaybackAdministrationText.T("web.admin.nodes.addMac.failure." + failure switch
    {
        "not_this_node" => "notThisNode",
        "address_taken" => "addressTaken",
        "address_not_allowed" => "addressNotAllowed",
        "no_videotoolbox" => "noVideoToolbox",
        "capabilities_unreadable" => "capabilitiesUnreadable",
        _ => "unreachable",
    });
}
