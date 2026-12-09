using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using SiloPlayer.Controls;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Settings;
using SiloPlayer.Helpers;

namespace SiloPlayer.Views;

/// <summary>
/// Language &amp; Subtitles: the Brightness section and the preview's range choice (official
/// <c>SubtitleAppearanceSettings</c>/<c>SubtitleBrightnessFields</c>, #5994). Nothing of it shows on a server that does
/// not offer <c>playback.subtitle_brightness</c>.
/// </summary>
public sealed partial class SettingsPage
{
    private SubtitleDynamicRange _subtitlePreviewRange = SubtitleDynamicRange.Sdr;
    private bool _syncingSubtitleBrightness;

    private NumberBox SubtitleBrightnessBox(SubtitleDynamicRange range) => range switch
    {
        SubtitleDynamicRange.Hdr => SubtitleBrightnessHdrBox,
        SubtitleDynamicRange.DolbyVision => SubtitleBrightnessDolbyVisionBox,
        _ => SubtitleBrightnessSdrBox,
    };

    private static string SubtitleRangeName(SubtitleDynamicRange range) => range switch
    {
        SubtitleDynamicRange.Hdr => L("web.settings.subtitlePanel.brightnessHdr", "HDR"),
        SubtitleDynamicRange.DolbyVision => L("web.settings.subtitlePanel.brightnessDolbyVision", "Dolby Vision"),
        _ => L("web.settings.subtitlePanel.brightnessSdr", "SDR"),
    };

    /// <summary>Visibility, enabled state, values and wording of everything brightness adds to the page.</summary>
    private void SyncSubtitleBrightnessControls()
    {
        var supported = ViewModel.SubtitleBrightnessSupported;
        SubtitleBrightnessGroup.Visibility = SubtitlePreviewRangeGroup.Visibility = supported ? Visibility.Visible : Visibility.Collapsed;
        // Official: "Save" covers appearance and brightness; an older server keeps "Save Appearance".
        SubtitleSaveButton.Content = supported ? L("common.save", "Save") : L("web.settings.subtitleAppearance.preview.save", "Save Appearance");
        if (!supported) return;
        SubtitleBrightnessDescriptionText.Text = SubtitleBrightnessDialog.DesktopPlaybackDescription;
        var editable = ViewModel.SubtitleBrightnessReady && ViewModel.SubtitlePreferencesLoaded && !ViewModel.IsSavingSubtitlePreferences;
        var draft = ViewModel.SubtitleBrightnessDraft;
        _syncingSubtitleBrightness = true;
        try
        {
            foreach (var range in SubtitleBrightness.Ranges)
            {
                var box = SubtitleBrightnessBox(range);
                box.IsEnabled = editable;
                if (box.Value != draft.For(range)) box.Value = draft.For(range);
            }
        }
        finally { _syncingSubtitleBrightness = false; }
        SubtitleBrightnessDeviceOnlyText.Visibility = ViewModel.SubtitleBrightnessDeviceOverride ? Visibility.Visible : Visibility.Collapsed;
        BuildSubtitlePreviewRangePills();
    }

    private void BuildSubtitlePreviewRangePills()
    {
        SubtitlePreviewRangePills.Children.Clear();
        foreach (var range in SubtitleBrightness.Ranges)
        {
            var pill = new ToggleButton
            {
                Content = SubtitleRangeName(range),
                IsChecked = range == _subtitlePreviewRange,
                Padding = new Thickness(12, 4, 12, 4),
                FontSize = 14,
                Tag = range,
            };
            RoundedBadge.SetRadius(pill, 999);
            AutomationProperties.SetName(pill, SubtitleRangeName(range));
            AutomationProperties.SetHelpText(pill, L("web.settings.subtitleAppearance.brightness.previewRange", "Preview range"));
            pill.Click += (_, _) =>
            {
                _subtitlePreviewRange = range;
                foreach (var other in SubtitlePreviewRangePills.Children.OfType<ToggleButton>())
                    other.IsChecked = other.Tag is SubtitleDynamicRange value && value == range;
                UpdateSubtitlePreview();
            };
            SubtitlePreviewRangePills.Children.Add(pill);
        }
    }

    private void SubtitleBrightness_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_syncingSubtitleBrightness || !ViewModel.SubtitleBrightnessReady) return;
        var range = sender == SubtitleBrightnessHdrBox ? SubtitleDynamicRange.Hdr
            : sender == SubtitleBrightnessDolbyVisionBox ? SubtitleDynamicRange.DolbyVision : SubtitleDynamicRange.Sdr;
        if (double.IsNaN(args.NewValue)) { sender.Value = ViewModel.SubtitleBrightnessDraft.For(range); return; }
        var percent = SubtitleBrightness.Clamp((int)Math.Round(args.NewValue));
        if (sender.Value != percent) { sender.Value = percent; return; }
        ViewModel.SetSubtitleBrightnessDraft(range, percent);
        UpdateSubtitlePreview();
    }

    /// <summary>CSS <c>brightness()</c> on a preview colour for the chosen preview range (official preview filter).</summary>
    private Windows.UI.Color DimSubtitlePreview(Windows.UI.Color color)
    {
        if (!ViewModel.SubtitleBrightnessSupported) return color;
        var percent = ViewModel.SubtitleBrightnessDraft.For(_subtitlePreviewRange);
        if (percent >= 100) return color;
        byte Channel(byte value) => (byte)Math.Round(value * percent / 100d, MidpointRounding.AwayFromZero);
        return Windows.UI.Color.FromArgb(color.A, Channel(color.R), Channel(color.G), Channel(color.B));
    }
}
