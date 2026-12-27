using SiloPlayer.Core.Api;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>The Custom overlays group (official CustomOverlaysManager.tsx, #6447).</summary>
public sealed record AdminCustomOverlaysState
{
    /// <summary>The server offers custom overlays; until it says so the group does not exist.</summary>
    public bool Supported { get; init; }
    /// <summary>The rows of the last answered read; null before the first one.</summary>
    public IReadOnlyList<AdminCustomOverlay>? Items { get; init; }
    public bool Reading { get; init; }
    /// <summary>The last read failed. The group says so in place of the rows, with Retry.</summary>
    public bool Failed { get; init; }
    /// <summary>The row a change or delete is being sent for. Every row control waits for it.</summary>
    public string? PendingSlug { get; init; }
    /// <summary>What that change sets, so its control keeps showing the choice; null for a delete.</summary>
    public AdminCustomOverlayPatch? PendingPatch { get; init; }
}

public sealed partial class AdminAppearanceSettingsController
{
    private int _customOverlayRead;

    /// <summary>Raised after an acknowledged change or delete: the card overlay configuration is out of date.</summary>
    public event Action? CustomOverlaysWritten;
    /// <summary>A change or delete that failed, with what to tell the administrator.</summary>
    public event Action<string>? CustomOverlayFailed;
    /// <summary>The list read in progress. It runs beside the page's own load, which does not wait for it.</summary>
    public Task CustomOverlaysRead { get; private set; } = Task.CompletedTask;

    /// <summary>Starts the list as soon as the server has said it offers custom overlays, without holding the page back.</summary>
    private async Task OfferCustomOverlaysAsync(Task<(SettingsContractCapabilities? Value, Exception? Error)> capabilities)
    {
        MonitorAuthorityLease action;
        try { action = _lifetime.CaptureAction(); }
        catch (OperationCanceledException) { return; }
        using (action)
        {
            var (answer, _) = await capabilities.ConfigureAwait(false);
            if (answer?.OffersCustomCardOverlays != true)
            {
                Update(action, () => { _customOverlayRead++; _state = _state with { CustomOverlays = new() }; });
                return;
            }
            Update(action, () => _state = _state with { CustomOverlays = _state.CustomOverlays with { Supported = true } });
        }
        await ReadCustomOverlaysAsync().ConfigureAwait(false);
    }

    /// <summary>Reads the list again (the error box's Retry, and after every change).</summary>
    public Task RetryCustomOverlaysAsync() => CustomOverlaysRead = ReadCustomOverlaysAsync();

    private async Task ReadCustomOverlaysAsync()
    {
        MonitorAuthorityLease action;
        try { action = _lifetime.CaptureAction(); }
        catch (OperationCanceledException) { return; }
        using (action)
        {
            var read = 0;
            Update(action, () =>
            {
                var custom = _state.CustomOverlays;
                if (!custom.Supported) return;
                read = ++_customOverlayRead;
                // Rows on screen stay until the new answer; an error box without rows gives way to the loading line.
                _state = _state with { CustomOverlays = custom with { Reading = true, Failed = custom.Failed && custom.Items != null } };
            });
            if (read == 0) return;
            try
            {
                var items = await _api.GetCustomOverlaysAsync(action, action.Token).ConfigureAwait(false);
                Update(action, () =>
                {
                    if (read == _customOverlayRead)
                        _state = _state with { CustomOverlays = _state.CustomOverlays with { Items = items, Reading = false, Failed = false } };
                });
            }
            catch (OperationCanceledException) when (!action.IsCurrent) { }
            catch (Exception error)
            {
                Update(action, () =>
                {
                    if (read != _customOverlayRead) return;
                    _state = error is ApiException { StatusCode: 404 or 405 or 501 }
                        ? _state with { CustomOverlays = new() }
                        : _state with { CustomOverlays = _state.CustomOverlays with { Reading = false, Failed = true } };
                });
            }
        }
    }

    public Task<string?> UpdateCustomOverlayAsync(string slug, AdminCustomOverlayPatch patch) => WriteCustomOverlayAsync(slug, patch);

    public Task<string?> DeleteCustomOverlayAsync(AdminCustomOverlay confirmed) => WriteCustomOverlayAsync(confirmed.Slug, null, confirmed);

    /// <summary>
    /// One change or delete at a time, sent once under the row's entity tag: a second one sent meanwhile would carry a
    /// tag the first supersedes. Return any failure for the app to report even if the page has closed.
    /// </summary>
    private async Task<string?> WriteCustomOverlayAsync(string slug, AdminCustomOverlayPatch? patch, AdminCustomOverlay? confirmed = null)
    {
        // Admission requires the current page owner, but only loss of admin authority retires an admitted write.
        string? failure = null;
        MonitorAuthorityLease action;
        try { action = _authority.Capture(); }
        catch (OperationCanceledException) { return null; }
        using (action)
        {
            AdminCustomOverlay row;
            lock (_gate)
            {
                var custom = _state.CustomOverlays;
                if (_disposed || !_lifetime.IsCurrent(action) || !custom.Supported || custom.PendingSlug != null ||
                    custom.Items?.FirstOrDefault(item => item.Slug == slug) is not { } found) return null;
                row = found;
                // A read already on its way is older than this write.
                _customOverlayRead++;
                _state = _state with { CustomOverlays = custom with { PendingSlug = slug, PendingPatch = patch, Reading = false } };
            }
            Changed?.Invoke();
            try
            {
                // A refresh during confirmation must not authorize deleting a different revision.
                if (patch == null && row != confirmed) throw new InvalidOperationException("The confirmed overlay changed.");
                var etag = row.ETag;
                if (string.IsNullOrEmpty(etag))
                {
                    var detail = await _api.GetCustomOverlayAsync(action, slug, action.Token).ConfigureAwait(false);
                    if (patch == null && (detail with { ETag = etag }) != confirmed)
                        throw new InvalidOperationException("The confirmed overlay changed.");
                    etag = detail.ETag;
                }
                AdminCustomOverlay? updated = null;
                if (patch != null) updated = await _api.UpdateCustomOverlayAsync(action, slug, etag, patch, action.Token).ConfigureAwait(false);
                else await _api.DeleteCustomOverlayAsync(action, slug, etag, action.Token).ConfigureAwait(false);
                var current = false;
                Update(action, () =>
                {
                    current = true;
                    var items = _state.CustomOverlays.Items ?? [];
                    _state = _state with
                    {
                        CustomOverlays = _state.CustomOverlays with
                        {
                            PendingSlug = null,
                            PendingPatch = null,
                            Items = updated == null ? items.Where(item => item.Slug != slug).ToArray()
                                : items.Select(item => item.Slug == slug ? updated : item).ToArray(),
                        },
                    };
                });
                if (current) CustomOverlaysWritten?.Invoke();
            }
            catch (OperationCanceledException) when (!action.IsCurrent) { return null; }
            catch (Exception error)
            {
                if (!action.IsCurrent) return null;
                failure = AdminAppearanceApi.CustomOverlayErrorText(error, patch == null);
                var current = false;
                Update(action, () =>
                {
                    current = true;
                    _state = _state with { CustomOverlays = _state.CustomOverlays with { PendingSlug = null, PendingPatch = null } };
                });
                if (current) CustomOverlayFailed?.Invoke(failure);
            }
            // Only a still-open page needs a new list. The confirmation need not wait for it.
            if (_lifetime.IsCurrent(action)) _ = RetryCustomOverlaysAsync();
        }
        return failure;
    }
}
