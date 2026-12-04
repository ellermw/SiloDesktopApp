using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Views.Dialogs;

public sealed partial class EditMetadataDialog
{
    private bool _observingWrite, _writeRefreshFailed, _updatingForm, _writeRefreshRequested;
    private Task<ItemMetadataWriteRegistry.Settlement>? _nextWriteSettlement;
    private readonly TextBlock _writeStatus = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
    private readonly Button _retryWriteRefresh = new() { Visibility = Visibility.Collapsed };
    private StackPanel? _writeNotice;
    private Action? _refreshImageSelection;
    private bool LocalWritePending => _pending || _imagePending || _uploadPending;
    private bool CanReadRequestedRefresh => _writeRefreshRequested && !LocalWritePending;
    private bool WritePending => LocalWritePending || _observingWrite || _writeRefreshFailed
        || _workspaceHost?._pending == true
        || _api.PendingWrites.IsPending(_identityOwner, _item.ContentId);

    private void RefreshWriteControls()
    {
        // Let the local write handler finish applying its readback before taking a newer snapshot.
        if (CanReadRequestedRefresh && !_observingWrite) _ = FollowPendingWritesAsync();
        _reset.IsEnabled = CanSubmitReset;
        _writeStatus.Text = AppStrings.Get(_writeRefreshFailed ? "web.common.ui.loadError.generic" : "web.item.dialog.saving");
        _retryWriteRefresh.Content = AppStrings.Get("common.retry");
        _retryWriteRefresh.Visibility = _writeRefreshFailed ? Visibility.Visible : Visibility.Collapsed;
        if (_writeNotice != null) _writeNotice.Visibility = WritePending ? Visibility.Visible : Visibility.Collapsed;
        foreach (var input in _textInputs.Values) input.IsReadOnly = WritePending;
        foreach (var input in _numberInputs.Values) input.IsEnabled = !WritePending;
        foreach (var input in _choiceInputs.Values) input.IsEnabled = !WritePending;
        foreach (var input in _tagInputs.Values) input.IsEnabled = !WritePending;
        foreach (var (_, button) in _lockButtons) button.IsEnabled = !WritePending;
        _refreshImageSelection?.Invoke();
        _inlineSeasonPicker?.RefreshWriteControls();
        foreach (var editor in _seasonEditors.Values) editor.RefreshWriteControls();
        _workspaceArtworkRefresh?.Invoke();
        _workspaceHost?._workspaceArtworkRefresh?.Invoke();
        RefreshSeasonBrowse();
        UpdateWorkspaceFooter();
    }

    private void MetadataWriteStarted(ApiIdentityContext owner, string itemId)
    {
        if (owner != _identityOwner || itemId != _item.ContentId) return;
        // Capture the shared task before posting to the dispatcher: even a
        // write that finishes before that post runs must reach this opening.
        var pending = _api.PendingWrites.PendingSettlement(owner, itemId);
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => _ = FollowPendingWritesAsync(pending: pending));
            return;
        }
        _ = FollowPendingWritesAsync(pending: pending);
    }

    private async Task FollowPendingWritesAsync(bool retry = false, Task<ItemMetadataWriteRegistry.Settlement>? pending = null)
    {
        if (!CurrentOwner) return;
        if (retry) _writeRefreshRequested = true;
        pending ??= _api.PendingWrites.PendingSettlement(_identityOwner, _item.ContentId);
        if (_observingWrite) { if (pending != null) _nextWriteSettlement = pending; return; }
        if (!CanReadRequestedRefresh && pending == null) return;
        var needsRetry = _writeRefreshFailed;
        _observingWrite = true; _writeRefreshFailed = false; RefreshWriteControls();
        try
        {
            do
            {
                _nextWriteSettlement = null;
                ItemMetadataWriteRegistry.Settlement settled = pending == null ? default : await pending.WaitAsync(_lifetime.Token);
                if (!CurrentOwner) return;
                var refreshed = settled.Detail;
                // A settlement can contain a snapshot taken before an explicit refresh was requested.
                // Consume the request only when starting a new read, so requests during it survive.
                if ((pending == null && CanReadRequestedRefresh) || (!_writeRefreshRequested && refreshed == null && settled.RequiresRefresh))
                {
                    _writeRefreshRequested = false;
                    using var read = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                    read.CancelAfter(TimeSpan.FromSeconds(30));
                    try { refreshed = await App.Services.GetRequiredService<CatalogApi>().GetItemDetailAsync(_identityOwner, _item.ContentId, read.Token); }
                    catch (Exception) when (CurrentOwner) { refreshed = null; needsRetry = true; }
                }
                if (!CurrentOwner) return;
                if (refreshed != null) { RebaseItem(refreshed); needsRetry = false; }
                var next = _api.PendingWrites.PendingSettlement(_identityOwner, _item.ContentId) ?? _nextWriteSettlement;
                // An overlapping reservation can notify us about the same settlement task.
                if (ReferenceEquals(next, pending)) next = null;
                if (next == null && !CanReadRequestedRefresh) break;
                pending = next;
            } while (true);
            _writeRefreshFailed = needsRetry;
        }
        catch (OperationCanceledException) when (!CurrentOwner) { }
        catch (Exception)
        {
            // Reconciliation is not the write outcome. Keep Retry visible without
            // reporting an already accepted Save/Apply/Reset as a failed write.
            _writeRefreshFailed = true;
        }
        finally { _observingWrite = false; RefreshWriteControls(); }
    }

    private void RebaseItem(MediaItemDetail refreshed)
    {
        var previousSeries = ResetSeriesId;
        _updatingForm = true;
        try
        {
            _unconfirmedLegacyArtworkLock = false;
            _state.Rebase(refreshed); _item = refreshed;
            foreach (var (key, input) in _textInputs) input.Text = _state.Fields[key]?.ToString() ?? "";
            foreach (var (key, input) in _numberInputs) input.Value = _state.Fields[key] is double value ? value : double.NaN;
            foreach (var (key, input) in _choiceInputs) input.SelectedItem = _state.Fields[key];
            foreach (var (key, input) in _tagInputs) input.SetValues((string[])_state.Fields[key]!);
            RefreshLocks();
        }
        finally { _updatingForm = false; }
        if (ResetSeriesId != previousSeries)
        {
            SetSeriesResetRefused(false);
            _ = LoadSeriesOrderAsync();
        }
        RefreshWorkspaceHero();
        _workspaceHost?.RefreshSeasonEditorTitle(this);
        _workspaceHost?.UpdateArtworkChild(refreshed);
        _workspaceArtworkRefresh?.Invoke();
        _activeSeasonEditor?._workspaceArtworkRefresh?.Invoke();
        RefreshSeasonBrowse();
    }

    private async Task<MediaItemDetail?> RunOwnedWriteAsync(Func<CancellationToken, Task> write, string? targetId = null,
        Func<CancellationToken, Task<MediaItemDetail?>>? preflight = null)
    {
        var owner = _identityOwner;
        var access = _client.CaptureContext().AccessGeneration;
        var itemId = targetId ?? _item.ContentId;
        var catalog = App.Services.GetRequiredService<CatalogApi>();
        var auth = App.Services.GetRequiredService<AuthService>();
        using var authority = new CancellationTokenSource();
        bool CurrentIdentity() => _client.IsCurrentIdentityContext(owner) && _client.CaptureContext().AccessGeneration == access
            && AuthorizationPolicy.CanCurateMetadata(auth);
        void RetireWrite() { if (!CurrentIdentity()) authority.Cancel(); }
        _client.ContextInvalidated += RetireWrite;
        auth.UserChanged += RetireWrite; auth.ProfileChanged += RetireWrite; auth.LoggedOut += RetireWrite;
        try
        {
            RetireWrite();
            return await _api.PendingWrites.RunAsync(owner, itemId, async ct =>
            {
                await write(ct);
                if (CurrentOwner)
                {
                    HasSaved = true;
                    if (_workspaceHost != null) _workspaceHost.HasSaved = true;
                }
                // Publish the committed write even if its reconciliation fails
                // or the initiating dialog has already closed.
                if (CurrentIdentity()) DispatcherQueue.TryEnqueue(() => { if (CurrentIdentity()) Changed(targetId); });
            }, async ct =>
            {
                if (!CurrentIdentity()) throw new OperationCanceledException(ct);
                var refreshed = await catalog.GetItemDetailAsync(owner, itemId, ct);
                if (!CurrentIdentity()) throw new OperationCanceledException(ct);
                return refreshed;
            }, _lifetime.Token, authority.Token, preflight);
        }
        finally
        {
            _client.ContextInvalidated -= RetireWrite;
            auth.UserChanged -= RetireWrite; auth.ProfileChanged -= RetireWrite; auth.LoggedOut -= RetireWrite;
        }
    }
}
