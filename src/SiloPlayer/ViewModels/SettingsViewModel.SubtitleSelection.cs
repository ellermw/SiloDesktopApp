using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using static SiloPlayer.Core.Api.SubtitleSelectionSettings;

namespace SiloPlayer.ViewModels;

public partial class SettingsViewModel
{
    private SettingsRequestContext? _subtitleSelectionOwner;
    private SettingsContractCapabilities? _subtitleSelectionCapabilities;
    private Dictionary<string, ContractEffectiveSettingEntry> _subtitleSelectionEntries = [];

    private void ClearSubtitleSelection()
    {
        _subtitleSelectionOwner = null;
        _subtitleSelectionCapabilities = null;
        _subtitleSelectionEntries = [];
        SubtitleFallbackLanguage = null;
        SubtitleLanguageKnown = false;
    }

    private string? _subtitleFallbackLanguage;
    public string? SubtitleFallbackLanguage
    {
        get => _subtitleFallbackLanguage;
        private set => SetProperty(ref _subtitleFallbackLanguage, value);
    }

    // Section reads take IsLoading before waiting, so a new edit cannot start
    // between the last write and publication of its values and source metadata.
    private TaskCompletionSource? _subtitleEdit;
    public bool SubtitleSelectionBusy => _subtitleEdit != null;
    private void FinishSubtitleEdit()
    {
        var edit = _subtitleEdit;
        _subtitleEdit = null;
        edit!.SetResult();
    }

    internal bool SubtitleLanguageKnown { get; private set; }
    internal bool CanEditSubtitleSelection => !IsLoading && !SubtitleSelectionBusy &&
        _subtitleSelectionOwner is { } owner && _settingsApi.IsCurrentSettingsContext(owner);

    internal IReadOnlyList<string> SubtitleSuggestions(string key) =>
        LanguageSuggestions(_subtitleSelectionEntries.GetValueOrDefault(key));

    private Task<ContractEffectiveSettingEntry?> ReadProfileFallbackAsync(
        SettingsRequestContext owner, SettingsContractCapabilities capabilities, CancellationToken ct) =>
        ReadOptionalSubtitleFallbackAsync(
            () => _settingsApi.GetProfileSubtitleFallbackAsync(owner.Request, capabilities, ct), ct);

    private void ApplySubtitleSelection(SettingsRequestContext owner, SettingsContractCapabilities capabilities,
        Dictionary<string, ContractEffectiveSettingEntry> resolved, ContractEffectiveSettingEntry? fallback)
    {
        if (!_settingsApi.IsCurrentSettingsContext(owner)) return;
        _subtitleSelectionOwner = owner;
        _subtitleSelectionCapabilities = capabilities;
        _subtitleSelectionEntries = resolved.Where(pair => pair.Key is LanguageKey or ModeKey or ForcedKey)
            .ToDictionary(pair => pair.Key, pair => pair.Value);
        if (fallback != null) _subtitleSelectionEntries[FallbackKey] = fallback;
        SubtitleFallbackLanguage = fallback == null ? null : ReadSubtitleTag(fallback);
        SubtitleLanguageKnown = resolved.ContainsKey(LanguageKey);
    }

    private static string ReadSubtitleTag(ContractEffectiveSettingEntry entry) =>
        entry.Value.ValueKind == System.Text.Json.JsonValueKind.String ? entry.Value.GetString() ?? "" : "";

    private static async Task<T?> ReadOptionalSubtitleFallbackAsync<T>(Func<Task<T?>> read, CancellationToken ct) where T : class
    {
        try { return await read(); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return null; }
        catch (ApiException) { return null; }
        catch (HttpRequestException) { return null; }
        catch (System.Text.Json.JsonException) { return null; }
    }

    internal async Task<bool> ChangeProfileSubtitleModeAsync(string mode,
        Func<IReadOnlyList<string>, Func<string, Task<bool>>, Task> choose)
    {
        if (mode == SubtitleMode || !CanEditSubtitleSelection || _subtitleSelectionOwner is not { } owner) return false;
        _subtitleEdit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var language = mode == "always" ? await SubtitleLanguageBeyondDeviceAsync(owner) : null;
            if (!_settingsApi.IsCurrentSettingsContext(owner)) return false;
            if (mode == "always" && !SubtitleAutoSelect.IsConcreteLanguage(language))
            {
                var identity = _settingsApi.CaptureSettingsIdentityContext();
                Task<bool>? promptSave = null;
                try
                {
                    await choose(SubtitleSuggestions(LanguageKey), selected => promptSave =
                        _settingsApi.CaptureSettingsContext(identity) is { } current &&
                        current.Request.AccessGeneration == owner.Request.AccessGeneration
                            ? SaveProfileSubtitleSelectionAsync(current, ModeKey, mode, selected)
                            : Task.FromResult(false));
                }
                finally
                {
                    // Navigation can dismiss the prompt before its choice finishes saving.
                    if (promptSave != null) await promptSave;
                }
                return true;
            }
            return await SaveProfileSubtitleSelectionAsync(owner, ModeKey, mode);
        }
        finally { FinishSubtitleEdit(); }
    }

    internal async Task ChangeProfileSubtitleChoiceAsync(string key, object value)
    {
        if (!CanEditSubtitleSelection || _subtitleSelectionOwner is not { } owner) return;
        if (key is LanguageKey or FallbackKey &&
            (value is not string tag || tag.Length != 0 && !SubtitleAutoSelect.IsConcreteLanguage(tag))) return;
        if (key == FallbackKey && (SubtitleFallbackLanguage is null || !SupportsFallback(_subtitleSelectionCapabilities))) return;
        _subtitleEdit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try { await SaveProfileSubtitleSelectionAsync(owner, key, value); }
        finally { FinishSubtitleEdit(); }
    }

    private bool DeviceSubtitleOverride(string key, SettingsRequestContext owner) =>
        !_subtitleSelectionEntries.TryGetValue(key, out var entry) || string.IsNullOrEmpty(entry.Source) ||
        entry.Source == "profile_device" && (string.IsNullOrEmpty(entry.DeviceId) || entry.DeviceId == owner.DeviceId);

    private async Task<string?> SubtitleLanguageBeyondDeviceAsync(SettingsRequestContext owner)
    {
        if (!SubtitleLanguageKnown) return null;
        if (!DeviceSubtitleOverride(LanguageKey, owner) || string.IsNullOrEmpty(SubtitleLanguage)) return SubtitleLanguage;
        var stored = await ReadOptionalSubtitleFallbackAsync(
            async () => await _settingsApi.GetContractStoredSettingAsync(owner.Request, LanguageKey, "profile"), default);
        return stored == null ? null : ReadSubtitleTag(stored);
    }

    internal async Task<string?> LibrarySubtitleLanguageBeyondDeviceAsync(LibraryCardViewModel card, SettingsRequestContext owner)
    {
        await card.WaitForPlaybackEditsAsync();
        if (_subtitleEdit is { } edit) await edit.Task;
        if (!card.IsCurrentPlaybackEditor || !_settingsApi.IsCurrentSettingsContext(owner) ||
            !card.PlaybackPreferencesKnown || card.SubtitleLanguage == "none") return null;
        return card.SubtitleLanguage.Length == 0 ? await SubtitleLanguageBeyondDeviceAsync(owner) : card.SubtitleLanguage;
    }

    private async Task<bool> SaveProfileSubtitleSelectionAsync(SettingsRequestContext owner, string key, object value,
        string? chosenLanguage = null)
    {
        if (!_settingsApi.IsCurrentSettingsContext(owner)) return false;
        try
        {
            if (chosenLanguage != null)
                await _settingsApi.SaveAlwaysOnSubtitlesAsync(owner, _subtitleSelectionCapabilities, chosenLanguage, libraryId: null,
                    DeviceSubtitleOverride(LanguageKey, owner), DeviceSubtitleOverride(ModeKey, owner));
            else
                await _settingsApi.SaveProfileDefaultAsync(owner.Request, key, value is "" ? null : value,
                    DeviceSubtitleOverride(key, owner));
            if (!_settingsApi.IsCurrentSettingsContext(owner)) return false;
            if (chosenLanguage != null) Apply(LanguageKey, chosenLanguage);
            Apply(key, value);
            _settingsApi.NotifyLocalizedSettingChanged(key);
            ShowStatus("Setting saved");
            return true;
        }
        catch (Exception ex)
        {
            if (_settingsApi.IsCurrentSettingsContext(owner))
            {
                ShowError(AppStrings.Get("web.settings.subtitleAppearance.subtitleSettingSaveFailed") + ": " + ex.DisplayMessage());
                // A lost reply or failed override clear can follow a committed
                // value. Refresh all subtitle choices before another edit.
                if (!SettingSaveReconciler.IsDefinitiveRejection(ex) || chosenLanguage == null && DeviceSubtitleOverride(key, owner))
                {
                    try
                    {
                        var resolved = await _settingsApi.GetContractEffectiveSettingsAsync(owner.Request, [LanguageKey, ModeKey, ForcedKey]);
                        if (!_settingsApi.IsCurrentSettingsContext(owner)) return false;
                        var entries = resolved.Settings.ToDictionary(entry => entry.Key);
                        SubtitleLanguage = ReadNullableString(entries, LanguageKey);
                        SubtitleMode = ReadString(entries, ModeKey, "auto");
                        ShowForcedSubtitles = ReadBool(entries, ForcedKey, ShowForcedSubtitles);
                        var caps = _subtitleSelectionCapabilities;
                        if (caps != null)
                            ApplySubtitleSelection(owner, caps, entries, await ReadProfileFallbackAsync(owner, caps, default));
                    }
                    catch (Exception) { /* The error above already gives the user the failure. */ }
                    if (_settingsApi.IsCurrentSettingsContext(owner)) _settingsApi.NotifyLocalizedSettingChanged(key);
                }
            }
            return false;
        }

        void Apply(string setting, object selection)
        {
            if (setting == LanguageKey)
            {
                SubtitleLanguage = (string)selection;
                SubtitleLanguageKnown = true;
            }
            else if (setting == ModeKey) SubtitleMode = (string)selection;
            else if (setting == ForcedKey) ShowForcedSubtitles = (bool)selection;
            else SubtitleFallbackLanguage = (string)selection;
            // Keep suggestions while recording the scope that now owns the row.
            if (_subtitleSelectionEntries.TryGetValue(setting, out var entry)) entry.Source = "profile";
        }
    }
}
