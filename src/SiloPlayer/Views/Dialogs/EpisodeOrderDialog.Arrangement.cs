using Microsoft.UI.Xaml.Automation;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;

namespace SiloPlayer.Views.Dialogs;

internal sealed partial class EpisodeOrderDialog
{
    private readonly Grid _arrangerHost = new() { Visibility = Visibility.Collapsed };
    private readonly ContentControl _arrangerToolbar = new() { Visibility = Visibility.Collapsed,
        HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private ApiResponse<AdminCustomSeasons>? _storedArrangement;
    private SeasonArrangementEditor? _arrangement;
    private SeasonArranger? _arrangeView;
    private EpisodeOrderChoice? _arrangementBasis;
    private EpisodeOrderChoice? _reopenStoredFrom;
    private string? _heldPreviewLayout;
    private bool _readingStored, _arrangeFailed, _startFresh;
    private bool CustomLayout => _state?.Draft.Layout == "custom";
    private bool ArrangementEdited => _arrangementBasis != null && _arrangement?.Edited == true;
    private bool ArrangementBusy => _arrangement == null || _arrangementBasis != _state?.FitBasis || _arrangeFailed;

    private void QueueArrangement()
    {
        if (!CustomLayout || !Open || !Current || _state == null) return;
        if (_storedArrangement == null)
        {
            if (!_readingStored && !_arrangeFailed) _ = ReadStoredArrangementAsync();
            return;
        }

        var basis = _state.FitBasis;
        if (_arrangementBasis == basis) return;
        var stored = _storedArrangement;
        var fresh = _startFresh || !SameBasis(stored.Body.Choice, basis);
        var source = fresh ? _fitCache.GetValueOrDefault(basis) : stored;
        if (source == null) return;
        _arrangementBasis = basis;
        _arrangement = new(source, fresh || _state.Saved.Choice.Layout != "custom");
        _arrangeView = new(this, _arrangement);
        _arrangerToolbar.Content = _arrangeView.Toolbar;
    }

    private static bool SameBasis(EpisodeOrderChoice first, EpisodeOrderChoice second)
        => first.Provider == second.Provider && first.OrderId == second.OrderId && first.FileOrder == second.FileOrder;

    private async Task ReadStoredArrangementAsync()
    {
        _readingStored = true;
        try
        {
            var stored = await _api.GetCustomSeasonsAsync(_client.CaptureContext(), _seriesId, ct: _lifetime.Token);
            if (!Open || !Current) return;
            _storedArrangement = stored;
            _arrangeFailed = stored == null;
            if (stored?.Body.Saved == true && CustomLayout && _state?.FitBasis == _reopenStoredFrom && !ArrangementEdited)
                _state!.OpenStoredArrangement(stored.Body.Choice);
        }
        catch (Exception) when (!Open || !Current) { }
        catch (Exception) { _arrangeFailed = true; }
        finally
        {
            _readingStored = false;
            _reopenStoredFrom = null;
            if (Open && Current)
            {
                QueueFits();
                QueueArrangement();
                Render();
            }
        }
    }

    private void RenderLayoutBody(EpisodeOrderEditorState state)
    {
        if (!CustomLayout)
        {
            _arrangeView?.Suspend();
            _arrangerHost.Visibility = Visibility.Collapsed;
            _arrangerToolbar.Visibility = Visibility.Collapsed;
            _previewHost.Visibility = Visibility.Visible;
            RenderPreview(state);
            return;
        }

        var failed = _arrangeFailed || ArrangementBusy && _fitsFailed && _storedArrangement != null;
        var held = _arrangeView == null && _heldPreviewLayout != null && !failed;
        _arrangerHost.Visibility = held ? Visibility.Collapsed : Visibility.Visible;
        _previewHost.Visibility = held ? Visibility.Visible : Visibility.Collapsed;
        if (held) RenderPreview(state, _heldPreviewLayout == "absolute", held: true);
        var showArranger = _arrangeView != null && !failed;
        if (showArranger)
        {
            var view = _arrangeView!;
            if (_arrangerHost.Children.Count != 1 || _arrangerHost.Children[0] != view)
            {
                _arrangerHost.Children.Clear();
                _arrangerHost.Children.Add(view);
            }
            var data = _arrangement!;
            var basis = data.Basis;
            var provider = basis.Provider.Length > 0 ? basis.Provider : data.Provider;
            var orderName = state.Saved.Providers.FirstOrDefault(p => p.Provider == provider)?
                .Orders.FirstOrDefault(order => order.Id == basis.OrderId)?.Name;
            view.Present(EpisodeOrderText.EpisodeOrderLabel(provider, basis.OrderId, orderName),
                _saving || ArrangementBusy || _confirming, visible: true);
        }
        else
        {
            _arrangerHost.Children.Clear();
            if (failed)
            {
                var error = Text(A("failed"), 14, muted: true);
                AutomationProperties.SetLiveSetting(error, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
                _arrangerHost.Children.Add(error);
            }
            else if (!held)
                _arrangerHost.Children.Add(new ProgressRing { IsActive = true, Width = 20, Height = 20,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(0, 20, 0, 0) });
        }
        _arrangerToolbar.Visibility = showArranger && _arrangeView!.Toolbar.Visibility == Visibility.Visible
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RenderArrangementCommands()
    {
        if (!CustomLayout || _confirming) return;
        IsPrimaryButtonEnabled = !_saving && !ArrangementBusy && _arrangement?.CanSave == true;
        _arrangerToolbar.Visibility = _arrangeView?.Toolbar.Visibility == Visibility.Visible
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RequestStartOver()
    {
        if (_saving || !Current || ArrangementBusy) return;
        if (ArrangementEdited) ConfirmDiscard(A("startOverBody"), StartOver);
        else StartOver();
    }

    private void StartOver()
    {
        if (_state == null || !Open || !Current || _saving) return;
        _startFresh = true;
        _arrangementBasis = null;
        _fitCache.Remove(_state.FitBasis);
        _askedForFits = null;
        QueueFits();
        QueueArrangement();
        Render();
        _arrangeView?.Focus("arranger-start-over");
    }

    private void BeforeSwitchToCustom(EpisodeOrderEditorState previous, EpisodeOrderEditorState next)
    {
        if (previous.Draft.Layout == "custom" || next.Draft.Layout != "custom") return;
        _heldPreviewLayout = previous.Draft.Layout;
        _arrangeFailed = false;
        if (_arrangeView != null || _startFresh) return;
        if (_storedArrangement?.Body is { Saved: true } stored)
            next.OpenStoredArrangement(stored.Choice);
        else if (_storedArrangement == null)
            _reopenStoredFrom = next.FitBasis;
    }

    private async Task RequestSaveAsync()
    {
        if (CustomLayout) { await ApplyAsync(); return; }
        if (ArrangementEdited)
        {
            ConfirmDiscard(A("startOverBody"), () => _ = ApplyAsync());
            return;
        }
        await ApplyAsync();
    }

    private void ConfirmDiscard(string body, Action? accept = null) =>
        Confirm(A("discardTitle"), body, A("discard"), A("keepEditing"), accept);

    private void Confirm(string title, string body, string accept, string cancel, Action? confirmed, Action? canceled = null)
    {
        _orderFlyout.Hide();
        _fileFlyout.Hide();
        if (canceled == null && XamlRoot is { } root &&
            Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(root) is Control focused)
            canceled = () => DispatcherQueue.TryEnqueue(() =>
            {
                if (focused.IsLoaded && focused.IsEnabled) focused.Focus(FocusState.Keyboard);
            });
        _decision = new(title, body, accept, cancel, confirmed, canceled);
        // The editor is about to collapse, including whichever command
        // opened the confirmation. Keep focus inside the same modal.
        EditorDialogPresentation.Descendants<Button>(this).FirstOrDefault(button => button.Name == "CloseButton")
            ?.Focus(FocusState.Keyboard);
        Render();
    }

    private void CancelDecision()
    {
        var restore = _decision?.Canceled;
        _decision = null;
        Render();
        restore?.Invoke();
    }

    private sealed record DialogDecision(string Title, string Body, string Accept, string Cancel, Action? Confirmed, Action? Canceled);
}
