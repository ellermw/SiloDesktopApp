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
    private bool _observingWrite, _writeRefreshFailed, _updatingForm, _reconcileAgain;
    private readonly TextBlock _writeStatus = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
    private readonly Button _retryWriteRefresh = new() { Visibility = Visibility.Collapsed };
    private StackPanel? _writeNotice;
    private Action? _refreshImageSelection;
    private bool WritePending => _pending || _imagePending || _uploadPending || _observingWrite || _writeRefreshFailed
        || _workspaceHost?._pending == true
        || _api.PendingWrites.IsPending(_identityOwner, _item.ContentId);

    private void RefreshWriteControls()
    {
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
        var pending = _api.PendingWrites.WaitForIdleAsync(owner, itemId, _lifetime.Token, LibraryId);
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => _ = FollowPendingWritesAsync(pending: pending));
            return;
        }
        _ = FollowPendingWritesAsync(pending: pending);
    }

    private async Task FollowPendingWritesAsync(bool retry = false, Task<MediaItemDetail?>? pending = null)
    {
        if (!CurrentOwner) return;
        if (_observingWrite) { _reconcileAgain = true; return; }
        if (!retry && pending == null && !_api.PendingWrites.IsPending(_identityOwner, _item.ContentId)) return;
        _observingWrite = true; _writeRefreshFailed = false; RefreshWriteControls();
        try
        {
            MediaItemDetail? refreshed;
            do
            {
                _reconcileAgain = false;
                refreshed = await (pending ?? _api.PendingWrites.WaitForIdleAsync(_identityOwner, _item.ContentId, _lifetime.Token, LibraryId));
                pending = null;
                if (!CurrentOwner) return;
                // Failed reconciliation or a write in another library requires our own detail read.
                if (refreshed == null)
                {
                    using var read = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                    read.CancelAfter(TimeSpan.FromSeconds(30));
                    refreshed = await App.Services.GetRequiredService<CatalogApi>().GetItemDetailAsync(_identityOwner, _item.ContentId, LibraryId, read.Token);
                }
                if (!CurrentOwner) return;
                RebaseItem(refreshed);
            } while (_reconcileAgain || _api.PendingWrites.IsPending(_identityOwner, _item.ContentId));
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

    private static string CustomTagsUnavailable => AppStrings.Get("web.item.editMetadata.customTagsUnavailable",
        fallback: "Custom tag editing is no longer available. Unsaved tag changes cannot be applied.");

    // The write observer can rebase before the initiating handler resumes. Only an accepted save
    // or reset accounts for this draft, not an unrelated pending refresh.
    private bool _customTagDraftHandled;

    private void RebaseItem(MediaItemDetail refreshed, bool tagSaveRefused = false)
    {
        var previousSeries = ResetSeriesId;
        _updatingForm = true;
        try
        {
            _state.Rebase(refreshed);
            if (refreshed.CustomTags == null && _tagInputs.Remove("custom_tags", out var tags))
            {
                var lostDraft = !_customTagDraftHandled && (tags.HasPending || !tags.Values.SequenceEqual(_item.CustomTags ?? [], StringComparer.Ordinal));
                tags.Retire();
                _labelBlocks.Remove("custom_tags");
                _customTagsGroup!.Children.Clear();
                var notice = new TextBlock { Text = CustomTagsUnavailable, TextWrapping = TextWrapping.Wrap };
                if (lostDraft)
                {
                    // Keep the warning above the command bar, outside every tab and scrolling section.
                    notice.Foreground = Brush("WarningBrush");
                    notice.Margin = new Thickness(16, 8, 16, 8);
                    Grid.SetRow(notice, _root.RowDefinitions.Count);
                    Grid.SetColumnSpan(notice, _root.ColumnDefinitions.Count);
                    _root.RowDefinitions.Add(new() { Height = GridLength.Auto });
                    _root.Children.Add(notice);
                    _customTagsGroup.Visibility = Visibility.Collapsed;
                    if (!tagSaveRefused) Toast().Error(CustomTagsUnavailable);
                }
                else _customTagsGroup.Children.Add(notice);
            }
            _item = refreshed;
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

    private async Task<MediaItemDetail?> RunOwnedWriteAsync(Func<CancellationToken, Task> write, string? targetId = null)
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
                var refreshed = await catalog.GetItemDetailAsync(owner, itemId, LibraryId, ct);
                if (!CurrentIdentity()) throw new OperationCanceledException(ct);
                return refreshed;
            }, _lifetime.Token, authority.Token, LibraryId);
        }
        finally
        {
            _client.ContextInvalidated -= RetireWrite;
            auth.UserChanged -= RetireWrite; auth.ProfileChanged -= RetireWrite; auth.LoggedOut -= RetireWrite;
        }
    }
}
