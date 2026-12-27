using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Settings;
using SiloPlayer.Helpers;
using SiloPlayer.Services;

namespace SiloPlayer.Views;

/// <summary>
/// The badges the server defines, in a group of their own after the built-in ones (official CardOverlaySettings.tsx,
/// #6447). They are stored apart from the card document, and only what the profile changed is stored.
/// </summary>
public sealed partial class SettingsPage
{
    private CustomOverlayPreferences? _customOverlayDraft;
    private CancellationTokenSource? _customOverlaySaveCts;
    private Border? _customOverlayGroup;
    private TextBlock? _customOverlayCount;

    private Border? BuildCustomOverlayGroup()
    {
        (_customOverlayGroup, _customOverlayCount) = (null, null);
        if (!_cardOverlayService.SupportsCustomOverlays || _cardOverlayService.CustomOverlays.Count == 0) return null;
        _customOverlayDraft ??= _cardOverlayService.CustomPreferences;
        var stack = new StackPanel { Spacing = 0 };
        stack.Children.Add(new TextBlock { Text = L("web.settings.overlays.category.custom.title", "Custom"), FontSize = 18, FontWeight = FontWeights.SemiBold });
        stack.Children.Add(_customOverlayCount = new TextBlock
        {
            FontSize = 12, Margin = new Thickness(0, 3, 0, 12),
            Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
        });
        AutomationProperties.SetAutomationId(_customOverlayCount, "CustomOverlayCount");
        foreach (var definition in _cardOverlayService.CustomOverlays)
        {
            if (stack.Children.Count > 2) stack.Children.Add(new Border { Style = (Style)Resources["SettingsSeparator"] });
            OverlayItemConfig Read() => CardOverlayService.EditableCustomConfig(definition, _customOverlayDraft ?? _cardOverlayService.CustomPreferences);
            stack.Children.Add(BuildBadgeRow(new(definition.Id, definition.Name, HasIcon: false, HasValueImages: true, Read, config => UpdateCustomOverlay(definition, config)),
                definition.Description, hint: null, Read()));
        }
        UpdateCustomOverlayCount();
        return _customOverlayGroup = new Border { Style = (Style)Resources["SettingsGroupStyle"], Child = stack };
    }

    private void UpdateCustomOverlayCount()
    {
        if (_customOverlayCount is null) return;
        var draft = _customOverlayDraft ?? _cardOverlayService.CustomPreferences;
        var total = _cardOverlayService.CustomOverlays.Count;
        var on = _cardOverlayService.CustomOverlays.Count(definition => CardOverlayService.EditableCustomConfig(definition, draft).Enabled);
        _customOverlayCount.Text = on == 0 ? L("web.settings.cardOverlay.noneOn", "None on")
            : L("web.settings.cardOverlay.someOn", $"{on} of {total} on", Args(("on", on), ("total", total)));
    }

    private void UpdateCustomOverlay(CustomOverlayDefinition definition, OverlayItemConfig config)
    {
        if (!IsCurrentCardOverlayDraft() || !_cardOverlayService.CustomPreferencesAvailable) return;
        var draft = _customOverlayDraft ?? _cardOverlayService.CustomPreferences;
        if (CardOverlayService.EditableCustomConfig(definition, draft) == config) return;
        _customOverlayDraft = CardOverlayService.EditCustomConfig(definition, draft, config);
        UpdateCustomOverlayCount();
        var owner = _cardOverlayDraftOwner ?? _cardOverlayService.CaptureImageOwner();
        if (!_cardOverlayService.IsCurrentImageOwner(owner)) return;
        var cts = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _customOverlaySaveCts, cts);
        previous?.Cancel();
        previous?.Dispose();
        _ = SaveCustomOverlaysAfterDelayAsync(_customOverlayDraft, cts, owner);
    }

    private async Task SaveCustomOverlaysAfterDelayAsync(CustomOverlayPreferences snapshot, CancellationTokenSource ownerCts, ApiIdentityContext owner)
    {
        try
        {
            await Task.Delay(250, ownerCts.Token);
            if (!_cardOverlayService.IsCurrentImageOwner(owner)) return;
            await _cardOverlayService.SaveCustomAsync(snapshot, ownerCts.Token);
            if (ReferenceEquals(_customOverlaySaveCts, ownerCts)) ViewModel.StatusMessage = "Setting saved";
        }
        catch (OperationCanceledException) when (ownerCts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (ReferenceEquals(_customOverlaySaveCts, ownerCts)) ViewModel.ErrorMessage = ex.DisplayMessage();
        }
        finally
        {
            Interlocked.CompareExchange(ref _customOverlaySaveCts, null, ownerCts);
            ownerCts.Dispose();
        }
    }
}
