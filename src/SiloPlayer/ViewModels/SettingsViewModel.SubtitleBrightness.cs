using SiloPlayer.Core.Models.Settings;

namespace SiloPlayer.ViewModels;

/// <summary>
/// Language &amp; Subtitles Brightness section (official <c>SubtitleAppearanceSettings</c>, #5994). Edits are a local
/// patch over what the server resolved; Save sends only the changed ranges, Discard drops them.
/// </summary>
public partial class SettingsViewModel
{
    private readonly Dictionary<SubtitleDynamicRange, int> _subtitleBrightnessPatch = [];

    /// <summary>The server offers <c>playback.subtitle_brightness</c> (settings revision 32 or newer).</summary>
    public bool SubtitleBrightnessSupported => _subtitlePreferences?.SupportsBrightness == true;
    /// <summary>The server answered for the key, so its ranges can be edited and reset.</summary>
    public bool SubtitleBrightnessReady => _subtitlePreferences?.IsBrightnessReady == true;
    public bool SubtitleBrightnessCustomized => _subtitlePreferences?.IsBrightnessCustomized == true;
    /// <summary>This device has its own brightness row, so a change here updates that row only.</summary>
    public bool SubtitleBrightnessDeviceOverride => _subtitlePreferences?.IsBrightnessDeviceOverride == true;
    public SubtitleBrightness SavedSubtitleBrightness => _subtitlePreferences?.EffectiveBrightness ?? SubtitleBrightness.Default;
    public SubtitleBrightness SubtitleBrightnessDraft => SavedSubtitleBrightness.Apply(_subtitleBrightnessPatch);
    public bool HasSubtitleBrightnessChanges => SubtitleBrightnessSupported && _subtitleBrightnessPatch.Count > 0;
    /// <summary>Official <c>canReset</c>: nothing is reset before every value it would clear has loaded.</summary>
    public bool CanResetSubtitlePreferences => SubtitlePreferencesLoaded && (!SubtitleBrightnessSupported || SubtitleBrightnessReady);

    public void SetSubtitleBrightnessDraft(SubtitleDynamicRange range, int percent)
    {
        percent = SubtitleBrightness.Clamp(percent);
        if (percent == SavedSubtitleBrightness.For(range)) _subtitleBrightnessPatch.Remove(range);
        else _subtitleBrightnessPatch[range] = percent;
        OnPropertyChanged(nameof(SubtitleBrightnessDraft));
    }

    private void ClearSubtitleBrightnessDraft()
    {
        _subtitleBrightnessPatch.Clear();
        OnPropertyChanged(nameof(SubtitleBrightnessDraft));
    }

    private bool SubtitleAppearanceDraftChanged() => BuildSubtitleAppearanceDraft().ToJson() != _savedSubtitleAppearance.ToJson();
}
