using Microsoft.UI.Xaml.Automation;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Settings;
using SiloPlayer.Core.Services;
using Windows.UI;

namespace SiloPlayer.Controls;

/// <summary>
/// The panel's Brightness section (official <c>SubtitleAppearancePanel</c>/<c>SubtitleAppearancePanelView</c>, #5994):
/// shown for the profile's own panel on a server that offers <c>playback.subtitle_brightness</c>. Each edit shows at once
/// in the preview and the player and is saved on its own, in order, to the row the value comes from.
/// </summary>
public sealed partial class SubtitleAppearanceDialog
{
    private SubtitleBrightness _brightness = SubtitleBrightness.Default;
    private int _brightnessWrites;

    /// <summary>The section belongs to the profile editor only; device and admin editors never show it.</summary>
    private bool BrightnessShown => LoadOverrideAsync is null && InitialValue is null && SaveOverrideAsync is null
        && _preferences is { SupportsBrightness: true };

    private NumberBox BrightnessBox(SubtitleDynamicRange range) => range switch
    {
        SubtitleDynamicRange.Hdr => BrightnessHdrBox,
        SubtitleDynamicRange.DolbyVision => BrightnessDolbyVisionBox,
        _ => BrightnessSdrBox,
    };

    private static string RangeLabel(SubtitleDynamicRange range) => range switch
    {
        SubtitleDynamicRange.Hdr => T("web.settings.subtitlePanel.brightnessHdr", "HDR"),
        SubtitleDynamicRange.DolbyVision => T("web.settings.subtitlePanel.brightnessDolbyVision", "Dolby Vision"),
        _ => T("web.settings.subtitlePanel.brightnessSdr", "SDR"),
    };

    private void RefreshBrightnessText()
    {
        BrightnessSectionText.Text = AppStrings.Uppercase(T("web.settings.subtitlePanel.brightness", "Brightness"));
        BrightnessDescriptionText.Text = T("web.settings.subtitlePanel.brightnessDescription",
            "Dims text, ASS, and PGS subtitles without making them transparent.");
        foreach (var range in SubtitleBrightness.Ranges)
        {
            var label = RangeLabel(range);
            AutomationProperties.SetName(BrightnessBox(range), label);
            (range switch
            {
                SubtitleDynamicRange.Hdr => BrightnessHdrLabel,
                SubtitleDynamicRange.DolbyVision => BrightnessDolbyVisionLabel,
                _ => BrightnessSdrLabel,
            }).Text = label;
        }
        var active = RangeLabel(_playerService.ActiveSubtitleDynamicRange);
        BrightnessRangeText.Text = AppStrings.Get("web.settings.subtitlePanel.brightnessActiveRange",
            new Dictionary<string, object?> { ["range"] = active }, "Playing in " + active);
    }

    /// <summary>Shows or hides the section and writes the current values into it without saving anything.</summary>
    private void SyncBrightness()
    {
        var shown = BrightnessShown;
        BrightnessSection.Visibility = BrightnessDivider.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        if (!shown) return;
        var wasLoading = _loading;
        _loading = true;
        try
        {
            foreach (var range in SubtitleBrightness.Ranges)
            {
                var box = BrightnessBox(range);
                box.Value = _brightness.For(range);
                // Official isReady: the ranges stay disabled until the server has answered for the key.
                box.IsEnabled = _preferences?.IsBrightnessReady == true;
            }
        }
        finally { _loading = wasLoading; }
        RefreshBrightnessText();
        UpdatePreview();
    }

    private void OnDynamicRangeChanged() => DispatcherQueue.TryEnqueue(() =>
    {
        if (_closed || !BrightnessShown) return;
        RefreshBrightnessText();
        UpdatePreview();
    });

    /// <summary>CSS <c>brightness()</c> on a preview colour, for the range the player is showing (official preview filter).</summary>
    private Color Dim(Color color)
    {
        if (!BrightnessShown) return color;
        var percent = _brightness.For(_playerService.ActiveSubtitleDynamicRange);
        if (percent >= 100) return color;
        byte Channel(byte value) => (byte)Math.Round(value * percent / 100d, MidpointRounding.AwayFromZero);
        return Color.FromArgb(color.A, Channel(color.R), Channel(color.G), Channel(color.B));
    }

    private void BrightnessChanged(NumberBox sender, NumberBoxValueChangedEventArgs e)
    {
        if (_loading || !_loaded || !IsOwnerCurrent || !BrightnessShown || _preferences is not { IsBrightnessReady: true } snapshot) return;
        var range = sender == BrightnessHdrBox ? SubtitleDynamicRange.Hdr
            : sender == BrightnessDolbyVisionBox ? SubtitleDynamicRange.DolbyVision : SubtitleDynamicRange.Sdr;
        if (double.IsNaN(e.NewValue)) { sender.Value = _brightness.For(range); return; }
        var value = SubtitleBrightness.Clamp((int)Math.Round(e.NewValue));
        if (sender.Value != value) { sender.Value = value; return; }
        if (_brightness.For(range) == value) return;
        _brightness = _brightness.With(range, value);
        UpdatePreview();
        if (CanApplyToPlayer) _playerService.ApplySubtitleBrightness(_brightness, _authority ?? _playerService.ActiveAuthority, _context);
        _ = SaveBrightnessAsync(snapshot, range, value);
    }

    private async Task SaveBrightnessAsync(SubtitlePreferenceSnapshot snapshot, SubtitleDynamicRange range, int value)
    {
        _brightnessWrites++;
        UpdateSaveStatus(() => T("web.admin.common.subtitleAppearanceDialog.saving", "Saving…"));
        try
        {
            var saved = await _settingsApi.Subtitles.SaveBrightnessAsync(snapshot, new Dictionary<SubtitleDynamicRange, int> { [range] = value });
            if (!IsOwnerCurrent) return;
            if (_preferences is { } current && current.Context == snapshot.Context)
                _preferences = current with { Brightness = saved.Value, BrightnessSource = saved.Source };
            CanReset = true; ResetButton.Visibility = Visibility.Visible;
            if (_brightnessWrites == 1) { _brightness = saved.Value; SyncBrightness(); }
            UpdateSaveStatus(() => T("web.settings.subtitleAppearance.saved", "Subtitle appearance saved"));
        }
        catch (OperationCanceledException) when (!IsOwnerCurrent) { }
        catch
        {
            if (!IsOwnerCurrent) return;
            // Official autosaved draft: a refused edit leaves the view; what the server holds shows again.
            if (_brightnessWrites == 1 && _preferences is { } current)
            {
                _brightness = current.EffectiveBrightness; SyncBrightness();
                if (CanApplyToPlayer) _playerService.ApplySubtitleBrightness(_brightness, _authority ?? _playerService.ActiveAuthority, _context);
            }
            UpdateSaveStatus(() => T("web.settings.subtitleAppearance.saveFailed", "Failed to save subtitle appearance"));
        }
        finally { _brightnessWrites--; }
    }
}
