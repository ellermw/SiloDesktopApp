using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.DependencyInjection;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.HistoryImport;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Models.Plugins;
using SiloPlayer.Core.Models.WatchProviders;
using SiloPlayer.Core.Services;
using SiloPlayer.Messaging;
using SiloPlayer.Services;
using SiloPlayer.Core.Localization;
using SiloPlayer.Helpers;
using static SiloPlayer.Core.Api.SubtitleSelectionSettings;

namespace SiloPlayer.ViewModels;

/// <summary>Represents a library with its playback preference overrides for display in the Libraries settings tab.</summary>
public partial class LibraryCardViewModel : ObservableObject
{
    private readonly SettingsApi _settingsApi;
    private readonly ApiIdentityContext _owner;
    private SettingsContractCapabilities? _subtitleCapabilities;
    // UI-thread only. Keep a queue alive across navigation only while it has work.
    private sealed class PreferenceEdits(LibraryCardViewModel card)
    {
        public LibraryCardViewModel Current = card;
        public readonly SemaphoreSlim Gate = new(1, 1);
        public readonly Dictionary<string, long> Pending = [];
        public Dictionary<string, string?> Confirmed = [];
        public readonly HashSet<string> Uncertain = [];
        public long Revision;
        public long LastReconciledVersion;
        public long LastFallbackReconciledVersion;
        public bool NeedsRead => Uncertain.Count != 0;
    }

    private static readonly Dictionary<(SettingsApi, ApiIdentityContext, int), PreferenceEdits> ActiveEdits = [];
    internal static long SettledVersion { get; private set; }
    internal static long ReconciledVersion { get; private set; }
    private readonly PreferenceEdits _edits;
    private readonly Action<int, bool> _visibilityChanged;
    private readonly Action<string> _showStatus;
    private readonly Action<string> _showError;
    private bool _suppressSave;

    internal static Dictionary<int, LibraryCardViewModel> CaptureReloadCards(SettingsApi api, ApiIdentityContext owner,
        IEnumerable<LibraryCardViewModel> cards)
    {
        // A queue from the previous page may retire before this load publishes.
        var previous = cards.Where(card => card._settingsApi == api && card._owner == owner)
            .ToDictionary(card => card.LibraryId);
        foreach (var edits in ActiveEdits.Values)
            if (edits.Current._settingsApi == api && edits.Current._owner == owner)
                previous[edits.Current.LibraryId] = edits.Current;
        return previous;
    }

    internal void RestoreReconciledPreferences(LibraryCardViewModel previous, long since)
    {
        var source = previous._edits;
        if (ActiveEdits.ContainsKey((_settingsApi, _owner, LibraryId))) return;
        foreach (var key in _edits.Uncertain.Except(source.Uncertain).ToArray())
        {
            if (key == FallbackMember)
            {
                if (source.LastFallbackReconciledVersion <= since || !source.Current.FallbackAvailable) continue;
                FallbackAvailable = true;
                FallbackSuggestions = source.Current.FallbackSuggestions;
            }
            else if (source.LastReconciledVersion <= since) continue;
            _edits.Confirmed[key] = source.Confirmed[key];
            _edits.Uncertain.Remove(key);
        }
        ShowConfirmed(_edits.Confirmed.Keys.Except(_edits.Uncertain));
    }

    /// <summary>Fired when the user toggles library visibility so the sidebar can update.</summary>
    public LibraryCardViewModel(Library library, LibraryPlaybackPreference? pref, SettingsApi settingsApi,
        bool enabled, Action<int, bool> visibilityChanged, Action<string> showStatus, Action<string> showError,
        int audioLanguageRevision = PlaybackAudioLanguage.OriginalByDefaultRevision, bool preferencesKnown = true,
        SettingsContractCapabilities? subtitleCapabilities = null, ContractEffectiveSettingEntry? fallback = null)
    {
        _settingsApi = settingsApi;
        _owner = settingsApi.CaptureIdentityContext();
        _visibilityChanged = visibilityChanged;
        _showStatus = showStatus;
        _showError = showError;

        LibraryId = library.Id;
        LibraryName = library.Name;
        LibraryType = library.Type;
        AudioLanguageRevision = audioLanguageRevision;
        _subtitleCapabilities = subtitleCapabilities;
        FallbackAvailable = fallback != null && SupportsFallback(subtitleCapabilities);
        FallbackSuggestions = LanguageSuggestions(fallback);

        _isEnabled = enabled;

        if (ActiveEdits.TryGetValue((_settingsApi, _owner, LibraryId), out var edits))
        {
            // The list response can predate an in-flight Reset or any queued field edit.
            _edits = edits;
            var previous = edits.Current;
            edits.Current = this;
            _audioOverride = previous._audioOverride;
            _subtitleLanguage = previous.SubtitleLanguage;
            _subtitleFallbackLanguage = previous.SubtitleFallbackLanguage;
            _subtitleMode = previous.SubtitleMode;
            _forcedSubtitles = previous.ForcedSubtitles;
            // Only an authoritative read of a field can retire its readback.
            // A pending edit masks the display, not the rollback baseline.
            foreach (var (key, value) in ReadPreferences(pref, fallback))
            {
                if (key == FallbackMember ? !FallbackAvailable : !preferencesKnown) continue;
                edits.Confirmed[key] = value;
                edits.Uncertain.Remove(key);
            }
        }
        else
        {
            _edits = new(this) { Confirmed = ReadPreferences(pref, fallback) };
            if (!preferencesKnown) _edits.Uncertain.UnionWith(_edits.Confirmed.Keys.Where(key => key != FallbackMember));
        }
        if (!SupportsFallback(subtitleCapabilities)) RetireFallback();
        else if (!FallbackAvailable) _edits.Uncertain.Add(FallbackMember);
        ShowConfirmed(_edits.Confirmed.Keys.Where(key => !_edits.Pending.ContainsKey(key) && !_edits.Uncertain.Contains(key)));
    }

    private static Dictionary<string, string?> ReadPreferences(LibraryPlaybackPreference? pref, ContractEffectiveSettingEntry? fallback) => new()
    {
        ["audio_language"] = pref?.AudioLanguage,
        ["subtitle_language"] = pref?.SubtitleLanguage switch { null => "", "" => "none", var tag => tag },
        [FallbackMember] = LibraryChoice(fallback),
        ["subtitle_mode"] = pref?.SubtitleMode ?? "",
        ["show_forced_subtitles"] = pref?.ShowForcedSubtitles switch { true => "on", false => "off", null => "" },
    };

    private void ShowConfirmed(IEnumerable<string> keys)
    {
        _suppressSave = true;
        try
        {
            foreach (var key in keys)
            {
                var value = _edits.Confirmed[key];
                switch (key)
                {
                    case "audio_language": SetProperty(ref _audioOverride, value, nameof(AudioLanguage)); break;
                    case "subtitle_language": SubtitleLanguage = value ?? ""; break;
                    case FallbackMember: SubtitleFallbackLanguage = value ?? ""; break;
                    case "subtitle_mode": SubtitleMode = value ?? ""; break;
                    case "show_forced_subtitles": ForcedSubtitles = value ?? ""; break;
                }
            }
        }
        finally { _suppressSave = false; }
        UpdateSummary();
    }

    public int AudioLanguageRevision { get; private set; }

    internal void UpdateAudioLanguageRevision(ApiIdentityContext owner, int revision)
    {
        if (_owner != owner || AudioLanguageRevision == revision) return;
        var previous = AudioLanguage;
        AudioLanguageRevision = revision;
        OnPropertyChanged(nameof(AudioLanguageRevision));
        if (previous != AudioLanguage) OnPropertyChanged(nameof(AudioLanguage));
        UpdateSummary();
    }

    public int LibraryId { get; }
    public string LibraryName { get; }
    public string LibraryType { get; }

    [ObservableProperty]
    private bool _isEnabled = true;

    partial void OnIsEnabledChanged(bool value)
    {
        if (!_suppressSave) _visibilityChanged(LibraryId, value);
    }

    public void SetEnabledFromOwner(bool value)
    {
        _suppressSave = true;
        IsEnabled = value;
        _suppressSave = false;
    }

    // Keep the list representation even for optimistic edits: null inherits,
    // while an empty string is a stored null whose label depends on the manifest.
    private string? _audioOverride;
    private static string? AudioOverride(string tag) => tag switch { "" => null, "none" => "", _ => tag };
    public string AudioLanguage
    {
        get => PlaybackAudioLanguage.LibraryValue(_audioOverride, AudioLanguageRevision);
        set
        {
            if (value == AudioLanguage) return;
            var tag = PlaybackAudioLanguage.LibraryTag(value);
            if (SetProperty(ref _audioOverride, AudioOverride(tag))) OnPrefChanged("audio_language", tag);
        }
    }

    [ObservableProperty]
    private string _subtitleLanguage = "";

    [ObservableProperty]
    private string _subtitleFallbackLanguage = "";

    public bool FallbackAvailable { get; private set; }
    public IReadOnlyList<string> FallbackSuggestions { get; private set; }
    internal bool PlaybackPreferencesKnown => !_edits.Uncertain.Contains("subtitle_language") &&
        !_edits.Uncertain.Contains("subtitle_mode");

    private void RetireFallback()
    {
        FallbackAvailable = false;
        FallbackSuggestions = [];
        _edits.Uncertain.Remove(FallbackMember);
        _edits.Confirmed[FallbackMember] = "";
        SubtitleFallbackLanguage = "";
    }

    internal bool UpdateSubtitleCapabilities(ApiIdentityContext owner, SettingsContractCapabilities capabilities)
    {
        if (_owner != owner || !IsCurrentPlaybackEditor) return false;
        var supported = SupportsFallback(_subtitleCapabilities);
        _subtitleCapabilities = capabilities;
        if (supported != SupportsFallback(capabilities))
        {
            if (supported) RetireFallback();
            else _edits.Uncertain.Add(FallbackMember);
            UpdateSummary();
            OnPropertyChanged(nameof(FallbackAvailable));
        }
        return SupportsFallback(capabilities) && !FallbackAvailable;
    }

    internal void ResolveFallback(ContractEffectiveSettingEntry fallback)
    {
        if (!IsCurrentPlaybackEditor || !SupportsFallback(_subtitleCapabilities)) return;
        FallbackSuggestions = LanguageSuggestions(fallback);
        FallbackAvailable = true;
        _edits.Confirmed[FallbackMember] = LibraryChoice(fallback);
        _edits.Uncertain.Remove(FallbackMember);
        if (!_edits.Pending.ContainsKey(FallbackMember)) ShowConfirmed([FallbackMember]);
        else UpdateSummary();
        OnPropertyChanged(nameof(FallbackAvailable));
    }

    [ObservableProperty]
    private string _subtitleMode = "";

    [ObservableProperty]
    private string _forcedSubtitles = "";

    [ObservableProperty]
    private bool _isExpanded;

    [ObservableProperty]
    private string _summaryText = AppStrings.Get("web.settings.library.summary.profileDefaults", fallback: "Uses profile defaults");

    [ObservableProperty]
    private bool _hasCustomOverrides;

    public bool IsAllDefaults =>
        !_edits.Uncertain.Contains(FallbackMember) && string.IsNullOrEmpty(AudioLanguage) &&
        string.IsNullOrEmpty(SubtitleLanguage) &&
        string.IsNullOrEmpty(SubtitleFallbackLanguage) &&
        string.IsNullOrEmpty(SubtitleMode) &&
        string.IsNullOrEmpty(ForcedSubtitles);

    /// <summary>Re-reads the summary in the current interface language.</summary>
    public void RefreshLocale() => UpdateSummary();

    private void UpdateSummary()
    {
        const string unverified = "Could not verify playback overrides. Reload settings to retry.";
        if (_edits.Uncertain.Any(key => key != FallbackMember))
        {
            HasCustomOverrides = false;
            SummaryText = unverified;
            return;
        }
        HasCustomOverrides = !IsAllDefaults;

        if (IsAllDefaults)
        {
            SummaryText = AppStrings.Get("web.settings.library.summary.profileDefaults");
            return;
        }

        var parts = new List<string>();
        if (!string.IsNullOrEmpty(AudioLanguage))
        {
            var language = AudioLanguage == "none" ? PlaybackAudioLanguage.UnsetLabel(AudioLanguageRevision) : GetLanguageName(AudioLanguage, spoken: true);
            parts.Add(AppStrings.Get("web.settings.library.summary.audio", new Dictionary<string, object?> { ["language"] = language }, $"Audio: {language}"));
        }
        if (!string.IsNullOrEmpty(SubtitleLanguage))
            parts.Add(AppStrings.Get("web.settings.library.summary.subtitles", new Dictionary<string, object?> { ["language"] = GetLanguageName(SubtitleLanguage) }, $"Subtitles: {GetLanguageName(SubtitleLanguage)}"));
        if (_edits.Uncertain.Contains(FallbackMember)) parts.Add(unverified);
        else if (!string.IsNullOrEmpty(SubtitleFallbackLanguage))
        {
            var language = SubtitleFallbackLanguage == "none" ? AppStrings.Get("settingsManifest.playback.subtitle_fallback_language.unsetLabel")
                : GetLanguageName(SubtitleFallbackLanguage);
            parts.Add(AppStrings.Get("web.settings.library.summary.fallbackSubtitles", new Dictionary<string, object?> { ["language"] = language }));
        }
        if (!string.IsNullOrEmpty(SubtitleMode))
            parts.Add(AppStrings.Get("web.settings.library.summary.behavior", new Dictionary<string, object?> { ["mode"] = SubtitleModeName(SubtitleMode) }, $"Behavior: {char.ToUpper(SubtitleMode[0]) + SubtitleMode[1..]}"));
        if (!string.IsNullOrEmpty(ForcedSubtitles))
            parts.Add(AppStrings.Get("web.settings.library.summary.forcedSubtitles", new Dictionary<string, object?>
            {
                ["value"] = AppStrings.Get(ForcedSubtitles == "on" ? "web.settings.library.on" : "web.settings.library.off"),
            }));

        SummaryText = parts.Count > 0 ? string.Join(" \u2022 ", parts) : AppStrings.Get("web.settings.library.summary.profileDefaults", fallback: "Uses profile defaults");
    }

    private static string SubtitleModeName(string mode) => mode switch
    {
        "auto" => AppStrings.Get("settingsManifest.playback.subtitle_mode.option.auto"),
        "always" => AppStrings.Get("settingsManifest.playback.subtitle_mode.option.always"),
        "off" => AppStrings.Get("settingsManifest.playback.subtitle_mode.option.off"),
        _ => char.ToUpper(mode[0]) + mode[1..],
    };

    private static string GetLanguageName(string code, bool spoken = false)
    {
        return code.Trim().ToLowerInvariant() switch
        {
            "" => AppStrings.Get("web.settings.library.profileDefault"),
            "original" or PlaybackAudioLanguage.Original => PlaybackAudioLanguage.OriginalLabel,
            "none" => AppStrings.Get("settingsManifest.playback.subtitle_language.unsetLabel"),
            _ => spoken ? MediaLanguageCatalog.Label(code) : SubtitleLanguageLabel(code),
        };
    }

    partial void OnSubtitleLanguageChanged(string value) => OnPrefChanged("subtitle_language", value);
    partial void OnSubtitleFallbackLanguageChanged(string value)
    {
        if (FallbackAvailable) OnPrefChanged(FallbackMember, value);
    }
    partial void OnSubtitleModeChanged(string value) => OnPrefChanged("subtitle_mode", value);
    partial void OnForcedSubtitlesChanged(string value) => OnPrefChanged("show_forced_subtitles", value);

    private void OnPrefChanged(string member, string value)
    {
        UpdateSummary();
        if (!_suppressSave)
            _ = SaveAsync(member, value);
    }

    internal bool IsCurrentPlaybackEditor => _edits.Current == this && _settingsApi.CaptureIdentityContext() == _owner;

    internal async Task WaitForPlaybackEditsAsync()
    {
        // SaveAsync rolls back rejected optimistic edits before releasing the gate.
        await _edits.Gate.WaitAsync();
        _edits.Gate.Release();
    }

    internal Task<bool> ChooseAlwaysOnAsync(SettingsRequestContext owner, string language) =>
        SaveAsync("subtitle_mode", "always", (owner, language));

    private async Task<bool> SaveAsync(string? member = null, string value = "",
        (SettingsRequestContext Owner, string Language)? pair = null)
    {
        if (!IsCurrentPlaybackEditor) return false;
        var identity = (_settingsApi, _owner, LibraryId);
        ActiveEdits[identity] = _edits;
        var revision = ++_edits.Revision;
        string[] changed = pair != null ? ["subtitle_language", "subtitle_mode"] :
            member == null ? [.. _edits.Confirmed.Keys] : [member];
        foreach (var key in changed) _edits.Pending[key] = revision;
        await _edits.Gate.WaitAsync();
        var saved = false;
        try
        {
            try
            {
                if (_settingsApi.CaptureIdentityContext() != _owner) return false;
                object? payload = value.Length == 0 ? null : member == "show_forced_subtitles" ? value == "on" : value;
                var current = _edits.Current;
                if (pair is { } selected)
                    await _settingsApi.SaveAlwaysOnSubtitlesAsync(selected.Owner, current._subtitleCapabilities, selected.Language, LibraryId);
                else if (member == FallbackMember)
                {
                    if (!SupportsFallback(current._subtitleCapabilities)) return false;
                    await _settingsApi.SaveLibrarySubtitleFallbackAsync(_owner, LibraryId, value, current._subtitleCapabilities);
                    if (!SupportsFallback(_edits.Current._subtitleCapabilities)) return false;
                }
                else
                    await _settingsApi.SaveLibraryPlaybackMemberAsync(_owner, LibraryId, member, payload);
                if (_settingsApi.CaptureIdentityContext() != _owner) return false;
                foreach (var key in changed)
                    _edits.Confirmed[key] = key switch
                    {
                        "audio_language" => AudioOverride(value),
                        "subtitle_language" when pair is { } chosen => chosen.Language,
                        _ => value,
                    };
                saved = true;
                _edits.Uncertain.ExceptWith(changed);
                if (SupportsFallback(_edits.Current._subtitleCapabilities) && !_edits.Current.FallbackAvailable)
                    _edits.Uncertain.Add(FallbackMember);
                if (pair != null) _edits.Current.ShowConfirmed(changed.Where(key => _edits.Pending[key] == revision));
                _settingsApi.NotifyLocalizedSettingChanged(member == null ? FallbackKey : $"playback.{member}");
                _edits.Current.UpdateSummary();
                _edits.Current._showStatus(member == null ? AppStrings.Get("web.settings.library.resetToProfileDefaults") : "Saved");
            }
            catch (Exception ex)
            {
                if (_settingsApi.CaptureIdentityContext() != _owner) return false;
                var refused = SettingSaveReconciler.IsDefinitiveRejection(ex);
                if (!refused)
                {
                    _edits.Uncertain.UnionWith(changed);
                    if (!SupportsFallback(_edits.Current._subtitleCapabilities)) _edits.Uncertain.Remove(FallbackMember);
                    _settingsApi.NotifyLocalizedSettingChanged(FallbackKey);
                }
                else _edits.Current.ShowConfirmed(changed.Where(key =>
                    _edits.Pending[key] == revision && !_edits.Uncertain.Contains(key)));
                _edits.Current._showError(refused ? $"Failed to save library prefs: {ex.DisplayMessage()}"
                    : $"Could not confirm the library change: {ex.DisplayMessage()}");
            }
            finally
            {
                foreach (var key in changed)
                    if (_edits.Pending[key] == revision) _edits.Pending.Remove(key);
                // Retry list reads that straddled the write. A reload started during
                // reconciliation can now confirm even the field whose reply was lost.
                SettledVersion++;
            }

            // A lost response can follow a commit. Only the last queued edit may
            // publish a readback; an edit during the GET will retry after its write.
            if (_edits.NeedsRead && revision == _edits.Revision) await ReconcileAsync(revision);
            return saved;
        }
        finally
        {
            if (revision == _edits.Revision) ActiveEdits.Remove(identity);
            _edits.Gate.Release();
        }
    }

    private async Task ReconcileAsync(long revision)
    {
        // A newer edit invalidates this read; a successful reload already resolved it.
        bool StillNeeded() => _settingsApi.CaptureIdentityContext() == _owner &&
            revision == _edits.Revision && _edits.NeedsRead;
        try
        {
            if (_edits.Uncertain.Any(key => key != FallbackMember))
            {
                var response = await _settingsApi.GetLibraryPlaybackPrefsAsync(_owner);
                if (!StillNeeded()) return;
                var pref = response.Preferences.SingleOrDefault(p => p.LibraryId == LibraryId);
                foreach (var (key, value) in ReadPreferences(pref, null))
                {
                    if (key == FallbackMember) continue;
                    _edits.Confirmed[key] = value;
                    _edits.Uncertain.Remove(key);
                }
                _edits.LastReconciledVersion = ++ReconciledVersion;
                _edits.Current.ShowConfirmed(_edits.Confirmed.Keys.Where(key => key != FallbackMember));
            }
            var capabilities = _edits.Current._subtitleCapabilities;
            if (_edits.Uncertain.Contains(FallbackMember) && SupportsFallback(capabilities))
            {
                var resolved = await _settingsApi.GetLibrarySubtitleFallbacksAsync(_settingsApi.CaptureContext(), capabilities, [LibraryId]);
                if (!StillNeeded() || !_edits.Uncertain.Contains(FallbackMember)) return;
                if (!resolved.TryGetValue(LibraryId, out var fallback))
                    throw new InvalidOperationException("The server did not return the library subtitle fallback.");
                _edits.LastFallbackReconciledVersion = ++ReconciledVersion;
                _edits.Current.ResolveFallback(fallback);
            }
        }
        catch (Exception ex)
        {
            if (!StillNeeded()) return;
            _edits.Current.UpdateSummary();
            _edits.Current._showError($"Could not verify library prefs: {ex.DisplayMessage()}");
        }
    }

    [RelayCommand]
    private void ResetToDefaults()
    {
        _suppressSave = true;
        AudioLanguage = "";
        SubtitleLanguage = "";
        SubtitleFallbackLanguage = "";
        SubtitleMode = "";
        ForcedSubtitles = "";
        _suppressSave = false;
        UpdateSummary();
        _ = SaveAsync();
    }

    [RelayCommand]
    private void ToggleExpanded()
    {
        IsExpanded = !IsExpanded;
    }
}

public partial class WatchProviderCardViewModel : ObservableObject
{
    private readonly WatchProviderSummary _summary;
    [ObservableProperty] private bool _settingsExpanded;
    [ObservableProperty] private string? _settingsError;

    public WatchProviderCardViewModel(WatchProviderSummary summary)
    {
        _summary = summary;
        ProviderKey = summary.Key;
    }

    public string ProviderKey { get; }
    public IReadOnlyList<SiloPlayer.Core.Models.Plugins.PluginConfigSchema> ConnectionSchemas => Connection?.ConnectionConfigSchema ?? _summary.ConnectionConfigSchema;
    public Dictionary<string, Dictionary<string, object?>> ConnectionConfigDraft { get; } = [];

    public string DisplayName =>
        Connection?.DisplayName
        ?? (!string.IsNullOrWhiteSpace(_summary.DisplayName) ? _summary.DisplayName : ProviderKey);

    public WatchProviderCapabilities Capabilities => Connection?.Capabilities ?? _summary.Capabilities;
    public bool Connected => Connection?.Connected == true;
    public bool CredentialsConfigured => Connection?.CredentialsConfigured == true;
    public string AuthMethod => Connection?.AuthMethod ?? WatchProviderAuthMethod.DeviceCode;
    public bool UsesApiKey => string.Equals(AuthMethod, WatchProviderAuthMethod.ApiKey, StringComparison.OrdinalIgnoreCase);

    [ObservableProperty]
    private WatchProviderConnection? _connection;

    [ObservableProperty]
    private WatchProviderSyncRun? _latestRun;

    [ObservableProperty]
    private WatchProviderDeviceAuthSession? _authSession;

    [ObservableProperty]
    private bool _apiKeyPromptVisible;

    [ObservableProperty]
    private string _apiKey = "";

    [ObservableProperty]
    private bool _isBusy;

    partial void OnConnectionChanged(WatchProviderConnection? value) => NotifyDerivedChanged();
    partial void OnAuthSessionChanged(WatchProviderDeviceAuthSession? value) => NotifyDerivedChanged();
    partial void OnApiKeyPromptVisibleChanged(bool value) => NotifyDerivedChanged();

    private void NotifyDerivedChanged()
    {
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(Capabilities));
        OnPropertyChanged(nameof(Connected));
        OnPropertyChanged(nameof(CredentialsConfigured));
        OnPropertyChanged(nameof(AuthMethod));
        OnPropertyChanged(nameof(UsesApiKey));
    }
}

public partial class SettingsViewModel : ObservableObject
{
    // Published only after an authoritative ui.title_art write or override reset.
    public static event EventHandler? TitleArtPreferenceChanged;
    [ObservableProperty] private bool _episodeSpoilersSupported;
    [ObservableProperty] private bool _hideUnwatchedEpisodeImages;
    [ObservableProperty] private bool _hideUnwatchedEpisodeOverviews;
    partial void OnHideUnwatchedEpisodeImagesChanged(bool value)
    { if (!_suppressSave && EpisodeSpoilersSupported) _ = SaveContractProfileSettingAsync("catalog.hide_unwatched_episode_images", value); }
    partial void OnHideUnwatchedEpisodeOverviewsChanged(bool value)
    { if (!_suppressSave && EpisodeSpoilersSupported) _ = SaveContractProfileSettingAsync("catalog.hide_unwatched_episode_overviews", value); }

    [ObservableProperty] private bool _meteredQualitySupported;
    [ObservableProperty] private string _meteredQuality = PlaybackQualityPreferences.DefaultMeteredQuality;
    [ObservableProperty] private string _meteredBitrate = "10000";

    [RelayCommand]
    private async Task SaveMeteredQualityAsync()
    {
        if (_suppressSave || !MeteredQualitySupported) return;
        await SaveContractProfileSettingAsync("playback.cellular_preferred_quality", MeteredQuality);
    }

    [RelayCommand]
    private async Task SaveMeteredBitrateAsync()
    {
        if (_suppressSave || !MeteredQualitySupported) return;
        await SaveContractProfileSettingAsync("playback.cellular_max_bitrate_kbps",
            int.TryParse(MeteredBitrate, out var value) ? value : (int?)null);
    }

    private (ApiIdentityContext Owner, int Revision)? _audioLanguageManifest;
    public int AudioLanguageRevision => _audioLanguageManifest is { } manifest &&
        manifest.Owner == _settingsApi.CaptureIdentityContext() ? manifest.Revision : 0;
    private const string PlaybackAudioLanguageSettingKey = PlaybackAudioLanguage.Key;
    private static readonly string[] ContractPlaybackSettingKeys =
    [
        "playback.preferred_quality",
        "playback.max_bitrate_kbps",
        PlaybackAudioLanguageSettingKey,
        "playback.subtitle_language",
        "playback.subtitle_mode",
        "playback.show_forced_subtitles",
        "catalog.metadata_language",
        "catalog.metadata_language_overrides",
        "catalog.show_advisory_age",
        "home.hide_watched_items",
        "ui.theme_music_enabled",
        "ui.theme_music_loop",
        "playback.auto_skip_intro",
        "playback.intro_skip_mode",
        "player.video_skip_back_seconds", "player.video_skip_forward_seconds",
        "player.audiobook_skip_back_seconds", "player.audiobook_skip_forward_seconds",
        "playback.auto_skip_credits",
        "playback.auto_skip_recap",
        NextUpPromptTiming.SettingKey,
        "playback.auto_play_next",
        "ui.next_up_mode",
    ];

    private readonly SettingsApi _settingsApi;
    private readonly CatalogApi _catalogApi;
    private readonly AuthApi _authApi;
    private readonly HistoryImportApi _historyImportApi;
    private readonly WatchProvidersApi _watchProvidersApi;
    private readonly AuthService _authService;
    private readonly ThemeService _themeService;
    private readonly SettingsService _settingsService;
    private readonly AccessibilityService _accessibilityService;
    private readonly Action<Uri> _openHistoryImportApproval;
    private Profile? _profile;
    private bool _suppressSave;

    public SettingsViewModel(SettingsApi settingsApi, CatalogApi catalogApi, AuthApi authApi,
        HistoryImportApi historyImportApi, WatchProvidersApi watchProvidersApi,
        AuthService authService, ThemeService themeService, SettingsService settingsService,
        AccessibilityService accessibilityService)
        : this(settingsApi, catalogApi, authApi, historyImportApi, watchProvidersApi, authService, themeService,
            settingsService, accessibilityService, uri =>
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }))
    {
    }

    public SettingsViewModel(SettingsApi settingsApi, CatalogApi catalogApi, AuthApi authApi,
        HistoryImportApi historyImportApi, WatchProvidersApi watchProvidersApi,
        AuthService authService, ThemeService themeService, SettingsService settingsService,
        AccessibilityService accessibilityService, Action<Uri> openHistoryImportApproval)
    {
        _settingsApi = settingsApi;
        _catalogApi = catalogApi;
        _authApi = authApi;
        _historyImportApi = historyImportApi;
        _watchProvidersApi = watchProvidersApi;
        _authService = authService;
        _themeService = themeService;
        _settingsService = settingsService;
        _accessibilityService = accessibilityService;
        _openHistoryImportApproval = openHistoryImportApproval ?? throw new ArgumentNullException(nameof(openHistoryImportApproval));
    }

    /// <summary>Theme service for populating theme list and applying themes.</summary>
    public ThemeService ThemeService => _themeService;

    // ===== Loading state =====
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChangeHomePreference))]
    private bool _isLoading;

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    private string? _statusMessage;

    // ===== Appearance =====
[ObservableProperty]
    private string _dateFormat = "auto";

    [ObservableProperty]
    private string _timeFormat = "auto";

    [ObservableProperty]
    private string _textScale = "default";

    [ObservableProperty]
    private string _textWeight = "default";

    [ObservableProperty]
    private bool _highContrast;

    // ===== Playback =====
    [ObservableProperty]
    private string _qualityPreference = "";

    [ObservableProperty]
    private bool _autoSkipIntro;
    [ObservableProperty] private string _introSkipMode = "ask";
    [ObservableProperty] private int _videoSkipBackSeconds = 10;
    [ObservableProperty] private int _videoSkipForwardSeconds = 30;
    [ObservableProperty] private int _audiobookSkipBackSeconds = 10;
    [ObservableProperty] private int _audiobookSkipForwardSeconds = 30;
    [ObservableProperty] private bool _seekSettingsAvailable;
    [ObservableProperty] private string _seekSettingsStatus = "Checking seek settings compatibility…";
    private bool _suppressSeekSave;
    public int[] SeekIntervalChoices => SeekPreferences.Choices;
    public string[] IntroModeChoices => ["never", "ask", "always"];
    partial void OnIntroSkipModeChanged(string value)
    { if (!_suppressSave) _ = SaveContractProfileSettingAsync("playback.intro_skip_mode", value); }
    partial void OnVideoSkipBackSecondsChanged(int value) => SaveSeek(0, value);
    partial void OnVideoSkipForwardSecondsChanged(int value) => SaveSeek(1, value);
    partial void OnAudiobookSkipBackSecondsChanged(int value) => SaveSeek(2, value);
    partial void OnAudiobookSkipForwardSecondsChanged(int value) => SaveSeek(3, value);
    private async void SaveSeek(int index, int value)
    {
        if (_suppressSave || _suppressSeekSave || !SeekSettingsAvailable || !SeekPreferences.Choices.Contains(value)) return;
        var context = _settingsApi.CaptureContext();
        await SaveContractProfileSettingAsync(SeekPreferences.Keys[index], value);
        try
        {
            await ReloadSeekIntervalsAsync(context);
        }
        catch (Exception ex) { if (_settingsApi.IsCurrentContext(context)) ShowError($"Could not reload seek settings: {ex.DisplayMessage()}"); }
    }

    private async Task ReloadSeekIntervalsAsync(ApiRequestContext context)
    {
        var response = await _settingsApi.GetContractEffectiveSettingsAsync(context, SeekPreferences.Keys);
        if (!_settingsApi.IsCurrentContext(context)) return;
        var seeks = SeekPreferences.Read(response);
        _suppressSeekSave = true;
        try
        {
            VideoSkipBackSeconds = seeks.VideoBack; VideoSkipForwardSeconds = seeks.VideoForward;
            AudiobookSkipBackSeconds = seeks.AudiobookBack; AudiobookSkipForwardSeconds = seeks.AudiobookForward;
        }
        finally { _suppressSeekSave = false; }
    }
    [RelayCommand]
    private async Task ImportLegacySeekIntervalsAsync()
    {
        var context = _settingsApi.CaptureContext();
        var local = _settingsService.Load();
        string? savedKey = null;
        try
        {
            foreach (var (index, value) in new[] { (2, local.AudiobookSkipBackSeconds), (3, local.AudiobookSkipForwardSeconds) })
            {
                if (!_settingsApi.IsCurrentContext(context)) return;
                if (!SeekPreferences.Choices.Contains(value)) continue;
                await _settingsApi.SetContractSettingValueAsync(context, SeekPreferences.Keys[index], "profile", value);
                savedKey = SeekPreferences.Keys[index];
            }
            // Let the initial read finish before publishing the newly imported values.
            while (LoadCommand.ExecutionTask is { IsCompleted: false } load) await load;
            if (!_settingsApi.IsCurrentContext(context)) return;
            await ReloadSeekIntervalsAsync(context);
            if (!_settingsApi.IsCurrentContext(context)) return;
            ShowStatus("Imported this PC's audiobook intervals into the selected profile");
        }
        catch (Exception ex) { if (_settingsApi.IsCurrentContext(context)) ShowError($"Import stopped; an interval may already have been saved: {ex.DisplayMessage()}"); }
        finally { if (savedKey != null && _settingsApi.IsCurrentContext(context)) _settingsApi.NotifyLocalizedSettingChanged(savedKey); }
    }
    [ObservableProperty] private bool _showAdvisoryAge;
    [ObservableProperty] private bool _hideWatchedItems;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChangeHomePreference))]
    private bool _isSavingHomePreference;
    public bool CanChangeHomePreference => !IsLoading && !IsSavingHomePreference;
    [ObservableProperty] private bool _themeMusicEnabled;
    [ObservableProperty] private bool _themeMusicLoop;
    partial void OnThemeMusicEnabledChanged(bool value)
    { if (!_suppressSave) { if (!value) App.Services.GetService<ThemeMusicService>()?.Stop(); _ = SaveContractProfileSettingAsync("ui.theme_music_enabled", value); } }
    partial void OnThemeMusicLoopChanged(bool value)
    { if (!_suppressSave) _ = SaveContractProfileSettingAsync("ui.theme_music_loop", value); }
    partial void OnHideWatchedItemsChanged(bool oldValue, bool newValue)
    { if (!_suppressSave) _ = SaveHomePreferenceAsync(oldValue, newValue); }
    private async Task SaveHomePreferenceAsync(bool previous, bool value)
    {
        var context = _settingsApi.CaptureContext();
        IsSavingHomePreference = true;
        try
        {
            var saved = await SaveContractProfileSettingAsync("home.hide_watched_items", value);
            if (!saved && _settingsApi.IsCurrentContext(context))
            {
                _suppressSave = true;
                try { HideWatchedItems = previous; }
                finally { _suppressSave = false; }
            }
        }
        finally { IsSavingHomePreference = false; }
    }
    partial void OnShowAdvisoryAgeChanged(bool value)
    { if (!_suppressSave) _ = SaveContractProfileSettingAsync("catalog.show_advisory_age", value); }

    [ObservableProperty]
    private bool _autoSkipCredits;

    [ObservableProperty]
    private bool _autoSkipRecap;

    [ObservableProperty]
    private bool _autoPlayNext = true;

    /// <summary>Options for the client-local still-watching prompt; the index is the threshold.</summary>
    public IReadOnlyList<string> StillWatchingChoices { get; } = Enumerable
        .Range(StillWatchingThreshold.Minimum, StillWatchingThreshold.Maximum - StillWatchingThreshold.Minimum + 1)
        .Select(StillWatchingThreshold.ChoiceLabel).ToArray();

    /// <summary>
    /// `player.passout_threshold` (#3917): stored on this device only, never through
    /// the server settings API, and applied to the current viewing session at once.
    /// </summary>
    public int StillWatchingPrompt
    {
        get => StillWatchingThreshold.Normalize(_settingsService.Load().StillWatchingThreshold);
        set
        {
            if (value < StillWatchingThreshold.Minimum || value > StillWatchingThreshold.Maximum || value == StillWatchingPrompt) return;
            PlayerService? player = null;
            try { player = App.Services.GetService<PlayerService>(); }
            catch (InvalidOperationException) { /* Hosts without the app container save locally. */ }
            if (player != null) player.SetStillWatchingThreshold(value);
            else
            {
                var settings = _settingsService.Load();
                settings.StillWatchingThreshold = value;
                _settingsService.Save(settings);
            }
            OnPropertyChanged();
        }
    }

    [ObservableProperty]
    private string _maxPlaybackQuality = "";

    [ObservableProperty]
    private string _maxBitrateKbps = "";

    [ObservableProperty]
    private string _audioLanguage = "";

    [ObservableProperty]
    private string _preferredMetadataLanguage = "";

    private readonly SemaphoreSlim _metadataLanguageOverrideGuard = new(1, 1);
    private Dictionary<string, string> _metadataLanguageOverrides = new(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyDictionary<string, string> MetadataLanguageOverrides => _metadataLanguageOverrides;

    // ===== Libraries =====
    [ObservableProperty]
    private bool _libraryRestrictionsEnabled;

    [ObservableProperty]
    private string _allowedLibraryIdsText = "";

    public ObservableCollection<LibraryCardViewModel> LibraryCards { get; } = [];

    [ObservableProperty]
    private int _visibleLibraryCount;

    public int TotalLibraryCount => LibraryCards.Count;
    public bool HasSelectedProfile => !string.IsNullOrWhiteSpace(_authService.SelectedProfileId);
    public bool CanShowAllLibraries => TotalLibraryCount > 0 && VisibleLibraryCount < TotalLibraryCount;
    public bool CanHideAllLibraries => VisibleLibraryCount > 0;
    private HashSet<int> _disabledLibraryIds = [];

    // ===== Subtitles =====
    [ObservableProperty]
    private string _subtitleLanguage = "";

    [ObservableProperty]
    private string _subtitleMode = "";

    [ObservableProperty]
    private bool _showForcedSubtitles;

    // ===== Home Screen =====
    [ObservableProperty]
    private string _nextUpMode = "";

    [ObservableProperty]
    private string _sectionOverrides = "";

    private CancellationTokenSource? _libraryCardRead;
    private (ApiIdentityContext Owner, long Version, Dictionary<int, LibraryCardViewModel> Cards)? _pendingLibraryReload;

    public void CancelLibraryCardRead() => _libraryCardRead?.Cancel();

    // Repeated command executions join the current load. Only navigation cancels the library read.
    [RelayCommand]
    private Task LoadAsync() => LoadCommand.ExecutionTask is { IsCompleted: false } load ? load : LoadSettingsAsync();

    private async Task LoadSettingsAsync()
    {
        if (IsLoading) return;
        using var libraryRead = _libraryCardRead = new CancellationTokenSource();
        IsLoading = true;
        ErrorMessage = null;
        StatusMessage = null;

        try
        {
            _suppressSave = true;

            // A lost write can be reconciled and its queue retired during the profile request.
            var owner = _settingsApi.CaptureIdentityContext();
            var reloadStart = LibraryCardViewModel.ReconciledVersion;
            var reloadCards = LibraryCardViewModel.CaptureReloadCards(_settingsApi, owner, LibraryCards);

            // Load profile settings
            if (_subtitleEdit is { } edit) await edit.Task;
            var profileId = _authService.SelectedProfileId;
            if (!string.IsNullOrEmpty(profileId))
            {
                var profilesResponse = await _settingsApi.GetProfilesAsync();
                _profile = profilesResponse.Profiles.FirstOrDefault(p => p.Id == profileId);

                if (_profile != null)
                {
                    QualityPreference = PlaybackQualityPreferences.Normalize(_profile.QualityPreference);
                    AutoSkipIntro = _profile.AutoSkipIntro;
                    AutoSkipCredits = _profile.AutoSkipCredits;
                    AutoSkipRecap = _profile.AutoSkipRecap;
                    MaxPlaybackQuality = _profile.MaxPlaybackQuality;
                    AudioLanguage = PlaybackAudioLanguage.PickerValue(_profile.Language, AudioLanguageRevision);
                    PreferredMetadataLanguage = _profile.PreferredMetadataLanguage ?? "";
                    LibraryRestrictionsEnabled = _profile.LibraryRestrictionsEnabled;
                    AllowedLibraryIdsText = _profile.AllowedLibraryIds != null
                        ? string.Join(", ", _profile.AllowedLibraryIds)
                        : "";
                    SubtitleLanguage = _profile.SubtitleLanguage;
                    SubtitleMode = _profile.SubtitleMode;
                    ShowForcedSubtitles = _profile.ShowForcedSubtitles;
                }
            }

            // These settings live behind independent endpoints. The old serial chain
            // made opening Settings cost the sum of every network round trip and left
            // the page visibly filling in for several seconds. Load them concurrently,
            // while retaining the same per-setting fallback behavior.
            async Task LoadDateAsync()
            {
                try { DateFormat = NormalizeDateFormat((await _settingsApi.GetSettingAsync("ui.date_format")).Value); }
                catch { DateFormat = NormalizeDateFormat(_settingsService.Load().UiDateFormat); }
            }

            async Task LoadTimeAsync()
            {
                try { TimeFormat = NormalizeTimeFormat((await _settingsApi.GetSettingAsync("ui.time_format")).Value); }
                catch { TimeFormat = NormalizeTimeFormat(_settingsService.Load().UiTimeFormat); }
            }

            async Task LoadAccessibilityAsync()
            {
                try
                {
                    var accessibility = await _settingsApi.GetEffectiveSettingsAsync(AppearancePreferenceValues.AccessibilityKeys);
                    (TextScale, TextWeight, HighContrast) = AppearancePreferenceValues.Accessibility(accessibility);
                }
                catch
                {
                    var local = _settingsService.Load();
                    TextScale = local.UiTextScale;
                    TextWeight = local.UiTextWeight;
                    HighContrast = local.UiHighContrast;
                }
                _accessibilityService.Apply(TextScale, TextWeight, HighContrast);
            }

            async Task LoadAutoPlayAsync()
            {
                try
                {
                    var autoPlay = await _settingsApi.GetEffectiveSettingsAsync(["playback.auto_play_next"]);
                    AutoPlayNext = !string.Equals(autoPlay.Settings.FirstOrDefault()?.EffectiveValue, "false", StringComparison.OrdinalIgnoreCase);
                }
                catch { AutoPlayNext = true; }
            }

            async Task LoadSectionOverridesAsync()
            {
                try { SectionOverrides = System.Text.Json.JsonSerializer.Serialize((await _settingsApi.GetProfileSectionsAsync()).Overrides); }
                catch { SectionOverrides = ""; }
            }

            var playback = LoadContractPlaybackAsync();
            _pendingLibraryReload = (owner, reloadStart, reloadCards);
            await Task.WhenAll(
                LoadLibraryCardsAsync(libraryRead.Token, playback),
                _themeService.SyncFromServerAsync(),
                LoadDateAsync(),
                LoadTimeAsync(),
                LoadAccessibilityAsync(),
                LoadAutoPlayAsync(),
                playback,
                LoadSubtitleAppearanceAsync(),
                LoadSectionOverridesAsync());

            var localAppearance = _settingsService.Load();
            localAppearance.UiDateFormat = DateFormat;
            localAppearance.UiTimeFormat = TimeFormat;
            _settingsService.Save(localAppearance);

            _suppressSave = false;
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Failed to load settings: {ex.DisplayMessage()}";
            _suppressSave = false;
        }
        finally
        {
            _libraryCardRead = null;
            IsLoading = false;
        }
    }

    public async Task RefreshPlaybackSettingsSectionAsync(bool subtitles, CancellationToken ct)
    {
        if (IsLoading) return;
        IsLoading = true;
        _suppressSave = true;
        try
        {
            if (_subtitleEdit is { } edit) await edit.Task.WaitAsync(ct);
            var settings = LoadContractPlaybackAsync(playbackOnly: true, ct: ct);
            if (subtitles) await Task.WhenAll(settings, ReloadSubtitlePreferencesAsync(ct));
            else await settings;
        }
        finally
        {
            _suppressSave = false;
            IsLoading = false;
        }
    }

    private async Task LoadContractPlaybackAsync(bool playbackOnly = false, CancellationToken ct = default)
    {
        var promptOwner = _settingsApi.CaptureSettingsContext();
        var context = promptOwner.Request;
        var owner = _settingsApi.CaptureIdentityContext();
        var promptRead = ++_promptRead;
        NextUpPrompt = null;
        NextUpPreferenceLoaded = false;
        // A cancelled section refresh must not erase the last known selection.
        // Only reuse it within the same profile, device and request context.
        if (_subtitleSelectionOwner != promptOwner) ClearSubtitleSelection();
        try
        {
            SeekSettingsAvailable = false;
            SeekSettingsStatus = "Checking seek settings compatibility…";
            var capability = await _settingsApi.GetContractCapabilitiesAsync(context, ct);
            ct.ThrowIfCancellationRequested();
            if (!_settingsApi.IsCurrentSettingsContext(promptOwner)) return;
            _audioLanguageManifest = (owner, capability.ApiVersion == 1 ? capability.Revision : 0);
            var missingFallbacks = new List<LibraryCardViewModel>();
            foreach (var card in LibraryCards)
            {
                card.UpdateAudioLanguageRevision(owner, AudioLanguageRevision);
                if (card.UpdateSubtitleCapabilities(owner, capability)) missingFallbacks.Add(card);
            }
            if (playbackOnly && missingFallbacks.Count != 0)
            {
                // As on a full load, retry a snapshot that straddled a library write.
                Dictionary<int, ContractEffectiveSettingEntry>? resolved;
                long version;
                do
                {
                    version = LibraryCardViewModel.SettledVersion;
                    resolved = await ReadOptionalSubtitleFallbackAsync(
                        async () => await _settingsApi.GetLibrarySubtitleFallbacksAsync(context, capability,
                            missingFallbacks.Select(card => card.LibraryId), ct), ct);
                    ct.ThrowIfCancellationRequested();
                    if (!_settingsApi.IsCurrentSettingsContext(promptOwner)) return;
                } while (version != LibraryCardViewModel.SettledVersion);
                foreach (var card in missingFallbacks)
                    if (!card.FallbackAvailable && resolved?.TryGetValue(card.LibraryId, out var fallback) == true)
                        card.ResolveFallback(fallback);
            }
            AudioLanguage = PlaybackAudioLanguage.PickerValue(
                !playbackOnly && _profile != null ? _profile.Language : AudioLanguage, AudioLanguageRevision);
            var supported = capability.ApiVersion == 1 && capability.Revision >= 9 && capability.SupportsBatchedEffective && capability.SupportsIdempotentWrites;
            var keys = ContractPlaybackSettingKeys.Where(key =>
                (supported || !SeekPreferences.Keys.Contains(key)) &&
                (capability.Revision >= 7 || key != "playback.intro_skip_mode") &&
                (capability.Revision >= 3 || key != "catalog.metadata_language_overrides") &&
                (!playbackOnly || key.StartsWith("playback.", StringComparison.Ordinal) ||
                    key.StartsWith("catalog.metadata_language", StringComparison.Ordinal) ||
                    SeekPreferences.Keys.Contains(key) || key == "ui.next_up_mode")).ToArray();
            if (!playbackOnly)
            {
                EpisodeSpoilersSupported = capability.ApiVersion == 1 && capability.Revision >= 17 && capability.SupportsBatchedEffective;
                if (EpisodeSpoilersSupported) keys = [.. keys, "catalog.hide_unwatched_episode_images", "catalog.hide_unwatched_episode_overviews"];
            }
            MeteredQualitySupported = capability.ApiVersion == 1 && capability.Revision >= 20 && capability.SupportsBatchedEffective;
            if (MeteredQualitySupported) keys = [.. keys, "playback.cellular_preferred_quality", "playback.cellular_max_bitrate_kbps"];
            var supportsOff = NextUpPromptTiming.SupportsOff(capability);
            if (supportsOff) keys = [.. keys, NextUpPromptTiming.EnabledKey];
            await _settingsApi.PendingNextUpSave.WaitAsync(ct);
            // A rejected optional key must not take the existing settings down
            // with it. Resolve the two requests independently.
            var effectiveRead = _settingsApi.GetContractEffectiveSettingsAsync(context, keys, ct: ct);
            var fallbackRead = ReadProfileFallbackAsync(promptOwner, capability, ct);
            await Task.WhenAll(effectiveRead, fallbackRead);
            var response = await effectiveRead;
            ct.ThrowIfCancellationRequested();
            if (!_settingsApi.IsCurrentSettingsContext(promptOwner)) return;
            SeekSettingsAvailable = supported && SeekPreferences.Keys.All(key => response.Settings.Any(entry => entry.Key == key));
            SeekSettingsStatus = SeekSettingsAvailable ? "" : "This server does not support profile seek intervals.";
            var values = response.Settings.ToDictionary(setting => setting.Key, StringComparer.Ordinal);

            QualityPreference = PlaybackQualityPreferences.Normalize(ReadString(values, "playback.preferred_quality", "auto"));
            MaxBitrateKbps = ReadNullableNumber(values, "playback.max_bitrate_kbps");
            MeteredQuality = PlaybackQualityPreferences.Normalize(ReadString(values, "playback.cellular_preferred_quality", PlaybackQualityPreferences.DefaultMeteredQuality));
            MeteredBitrate = values.ContainsKey("playback.cellular_max_bitrate_kbps")
                ? ReadNullableNumber(values, "playback.cellular_max_bitrate_kbps") : "10000";
            AudioLanguage = PlaybackAudioLanguage.PickerValue(ReadNullableString(values, PlaybackAudioLanguageSettingKey), AudioLanguageRevision);
            SubtitleLanguage = ReadNullableString(values, "playback.subtitle_language");
            SubtitleMode = ReadString(values, "playback.subtitle_mode", "auto");
            ShowForcedSubtitles = ReadBool(values, "playback.show_forced_subtitles", true);
            PreferredMetadataLanguage = ReadNullableString(values, "catalog.metadata_language");
            _metadataLanguageOverrides = ReadStringMap(values, "catalog.metadata_language_overrides");
            OnPropertyChanged(nameof(MetadataLanguageOverrides));
            AutoSkipIntro = ReadBool(values, "playback.auto_skip_intro", AutoSkipIntro);
            IntroSkipMode = ReadString(values, "playback.intro_skip_mode", AutoSkipIntro ? "always" : "ask");
            var seeks = SeekPreferences.Read(response);
            VideoSkipBackSeconds = seeks.VideoBack; VideoSkipForwardSeconds = seeks.VideoForward;
            AudiobookSkipBackSeconds = seeks.AudiobookBack; AudiobookSkipForwardSeconds = seeks.AudiobookForward;
            if (!playbackOnly)
            {
                HideUnwatchedEpisodeImages = ReadBool(values, "catalog.hide_unwatched_episode_images", false);
                HideUnwatchedEpisodeOverviews = ReadBool(values, "catalog.hide_unwatched_episode_overviews", false);
                ShowAdvisoryAge = ReadBool(values, "catalog.show_advisory_age", false);
                HideWatchedItems = ReadBool(values, "home.hide_watched_items", false);
                ThemeMusicEnabled = ReadBool(values, "ui.theme_music_enabled", false);
                ThemeMusicLoop = ReadBool(values, "ui.theme_music_loop", false);
            }
            AutoSkipCredits = ReadBool(values, "playback.auto_skip_credits", AutoSkipCredits);
            AutoSkipRecap = ReadBool(values, "playback.auto_skip_recap", AutoSkipRecap);
            if (capability is { ApiVersion: 1, SupportsBatchedEffective: true, Revision: >= 1 })
                ApplyNextUpPrompt(promptRead, promptOwner, supportsOff, response);
            AutoPlayNext = ReadBool(values, "playback.auto_play_next", AutoPlayNext);
            _nextUpDeviceOverride = values.TryGetValue("ui.next_up_mode", out var nextUpEntry) && nextUpEntry.Source == "profile_device";
            NextUpMode = ReadString(values, "ui.next_up_mode",
                string.IsNullOrWhiteSpace(NextUpMode) ? "combined" : NextUpMode);
            ApplyResolvedNextUpPreference(nextUpEntry, context);
            ApplySubtitleSelection(promptOwner, capability, values, await fallbackRead);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            if (!_settingsApi.IsCurrentSettingsContext(promptOwner)) return;
            ClearSubtitleSelection();
            _subtitleSelectionOwner = promptOwner;
            SeekSettingsAvailable = false;
            MeteredQualitySupported = false;
            SeekSettingsStatus = "Could not check seek settings compatibility. Reload settings to retry.";
            if (playbackOnly && context.ProfileId is { } profileId)
            {
                try
                {
                    var profiles = await _settingsApi.GetProfilesAsync(ct);
                    ct.ThrowIfCancellationRequested();
                    var profile = profiles.Profiles.FirstOrDefault(item => item.Id == profileId);
                    if (profile == null || !_settingsApi.IsCurrentSettingsContext(promptOwner)) return;
                    QualityPreference = PlaybackQualityPreferences.Normalize(profile.QualityPreference);
                    AutoSkipCredits = profile.AutoSkipCredits;
                    AutoSkipRecap = profile.AutoSkipRecap;
                    AutoSkipIntro = profile.AutoSkipIntro;
                    IntroSkipMode = profile.AutoSkipIntro ? "always" : "ask";
                    AudioLanguage = PlaybackAudioLanguage.PickerValue(profile.Language, AudioLanguageRevision);
                    PreferredMetadataLanguage = profile.PreferredMetadataLanguage ?? "";
                    SubtitleLanguage = profile.SubtitleLanguage;
                    SubtitleMode = profile.SubtitleMode;
                    ShowForcedSubtitles = profile.ShowForcedSubtitles;
                    SubtitleLanguageKnown = true;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { /* Retain the last values if the fallback also fails. */ }
            }
            // Servers predating the typed settings contract still use
            // the profile/legacy values loaded above.
            if (!playbackOnly) SubtitleLanguageKnown = _profile != null;
        }
    }

    private async Task LoadLibraryCardsAsync(CancellationToken ct, Task playback)
    {
        var snapshot = _pendingLibraryReload;
        _pendingLibraryReload = null;
        var context = _settingsApi.CaptureContext();
        var owner = _settingsApi.CaptureIdentityContext();
        try
        {
            var reloadStart = LibraryCardViewModel.ReconciledVersion;
            var previous = LibraryCardViewModel.CaptureReloadCards(_settingsApi, owner, LibraryCards);
            if (snapshot is { } early && early.Owner == owner)
            {
                reloadStart = early.Version;
                // Keep newer cards and queues, filling in any that retired during the profile read.
                foreach (var (id, card) in early.Cards) previous.TryAdd(id, card);
            }
            var libraries = await _catalogApi.GetLibrariesAsync(ct, includeHidden: true);
            var disabledTask = ReadIdsAsync("disabled_library_ids");
            var orderTask = ReadIdsAsync("library_order");
            await Task.WhenAll(disabledTask, orderTask);
            var disabledIds = await disabledTask;
            var libraryOrder = await orderTask;

            async Task<List<int>> ReadIdsAsync(string key)
            {
                try { return ParseLibraryIds((await _settingsApi.GetSettingAsync(context, key, ct)).Value); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { return []; }
            }

            if (libraryOrder.Count > 0)
            {
                var positions = libraryOrder.Select((id, index) => (id, index)).ToDictionary(x => x.id, x => x.index);
                libraries = libraries.OrderBy(lib => positions.TryGetValue(lib.Id, out var index) ? index : int.MaxValue).ToList();
            }

            LibraryPlaybackPrefsResponse? prefsResponse;
            Dictionary<int, ContractEffectiveSettingEntry>? fallbackEntries = null;
            SettingsContractCapabilities? subtitleCapabilities = null;
            long version, reconciledVersion;
            do
            {
                // A save still pending at publication is joined by the replacement
                // card. If it settled during the read, fetch its committed result.
                version = LibraryCardViewModel.SettledVersion;
                reconciledVersion = LibraryCardViewModel.ReconciledVersion;
                try { prefsResponse = await _settingsApi.GetLibraryPlaybackPrefsAsync(owner, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { prefsResponse = null; }
                await playback.WaitAsync(ct);
                if (_subtitleSelectionOwner is { } subtitleOwner && subtitleOwner.Request == context)
                {
                    subtitleCapabilities = _subtitleSelectionCapabilities;
                    fallbackEntries = await ReadOptionalSubtitleFallbackAsync(
                        async () => await _settingsApi.GetLibrarySubtitleFallbacksAsync(context, subtitleCapabilities,
                            libraries.Select(library => library.Id), ct), ct);
                }
                // A successful list supersedes an earlier readback. A failed one must
                // retry if that readback confirmed the edits and retired their queue.
            } while ((version != LibraryCardViewModel.SettledVersion ||
                (prefsResponse?.Preferences == null && reconciledVersion != LibraryCardViewModel.ReconciledVersion)) &&
                _settingsApi.IsCurrentContext(context));

            ct.ThrowIfCancellationRequested();
            if (!_settingsApi.IsCurrentContext(context)) return;
            _disabledLibraryIds = disabledIds.ToHashSet();
            var prefsMap = new Dictionary<int, LibraryPlaybackPreference>();
            if (prefsResponse?.Preferences != null)
            {
                foreach (var p in prefsResponse.Preferences)
                    prefsMap[p.LibraryId] = p;
            }

            LibraryCards.Clear();
            foreach (var lib in libraries)
            {
                prefsMap.TryGetValue(lib.Id, out var pref);
                ContractEffectiveSettingEntry? fallback = null;
                fallbackEntries?.TryGetValue(lib.Id, out fallback);
                var card = new LibraryCardViewModel(lib, pref, _settingsApi,
                    !_disabledLibraryIds.Contains(lib.Id), OnLibraryVisibilityChanged, ShowStatus, ShowError,
                    AudioLanguageRevision, preferencesKnown: prefsResponse?.Preferences != null,
                    subtitleCapabilities, fallback);
                if ((prefsResponse?.Preferences == null || SupportsFallback(subtitleCapabilities) && fallback == null) &&
                    previous.TryGetValue(lib.Id, out var prior))
                    card.RestoreReconciledPreferences(prior, reloadStart);
                LibraryCards.Add(card);
            }
            UpdateLibraryCounts();
            OnPropertyChanged(nameof(TotalLibraryCount));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || !_settingsApi.IsCurrentContext(context)) { }
        catch (Exception ex)
        {
            // Non-fatal: the rest of settings still work
            if (_settingsApi.IsCurrentContext(context)) ErrorMessage = $"Failed to load libraries: {ex.DisplayMessage()}";
        }
    }

    private void ShowError(string message)
    {
        ErrorMessage = message;
    }

    // ===== Profile field save helpers =====

    partial void OnAutoSkipIntroChanged(bool value)
    {
        if (!_suppressSave) _ = SaveContractProfileSettingAsync("playback.auto_skip_intro", value);
    }

    partial void OnAutoSkipCreditsChanged(bool value)
    {
        if (!_suppressSave) _ = SaveContractProfileSettingAsync("playback.auto_skip_credits", value);
    }

    public async Task SetAccessibilityAsync(string? textScale = null, string? textWeight = null, bool? highContrast = null)
    {
        var owner = _settingsApi.CaptureIdentityContext();
        List<SettingSaveReconciler.Change> changes = [];
        // Register the whole batch before any write settles, so a re-read can't roll back a key still being saved.
        if (textScale != null)
        {
            var value = AppearancePreferenceValues.TextScale(textScale);
            changes.Add(_saves.Begin(owner, "ui_text_scale", value, TextScale));
            TextScale = value;
        }
        if (textWeight != null)
        {
            var value = AppearancePreferenceValues.TextWeight(textWeight);
            changes.Add(_saves.Begin(owner, "ui_text_weight", value, TextWeight));
            TextWeight = value;
        }
        if (highContrast.HasValue)
        {
            changes.Add(_saves.Begin(owner, "ui_high_contrast", highContrast.Value ? "true" : "false", HighContrast ? "true" : "false"));
            HighContrast = highContrast.Value;
        }

        _accessibilityService.Apply(TextScale, TextWeight, HighContrast);
        var reportedFailure = false;
        void ReportFailure(Exception failure)
        {
            if (reportedFailure) return;
            reportedFailure = true;
            ShowError($"Failed to save accessibility preference: {failure.DisplayMessage()}");
        }
        await Task.WhenAll(changes.Select(change => SaveAppearanceAsync(owner, change, ReportFailure)));
        if (!reportedFailure && _settingsApi.CaptureIdentityContext() == owner) ShowStatus("Accessibility preference saved");
    }

    // Official #5204: a refused save shows the last stored value at once if it is known. Otherwise wait for saves
    // to settle and read what the server holds. Never repaint another server or profile, or use a read that failed.
    private readonly SettingSaveReconciler _saves = new();

    private async Task<bool> SaveAppearanceAsync(ApiIdentityContext owner, SettingSaveReconciler.Change change, Action<Exception> reportFailure)
    {
        Exception? failure = null;
        try { await _settingsApi.PutSettingAsync(owner, change.Key, change.Value); }
        catch (Exception ex) { failure = ex; }
        var current = _settingsApi.CaptureIdentityContext();
        var settled = failure == null ? _saves.Succeeded(change, current) : _saves.Failed(change, failure, current);
        if (current == owner)
        {
            if (settled.Show is { } stored) ShowStoredAppearance(change.Key, stored);
            if (failure != null) reportFailure(failure);
        }
        if (settled.Reread) await ReconcileAppearanceAsync(current);
        return failure == null;
    }

    private void ShowStoredAppearance(string key, string stored)
    {
        switch (key)
        {
            case "ui_text_scale": TextScale = AppearancePreferenceValues.TextScale(stored); break;
            case "ui_text_weight": TextWeight = AppearancePreferenceValues.TextWeight(stored); break;
            case "ui_high_contrast": HighContrast = AppearancePreferenceValues.HighContrast(stored); break;
            case "ui.date_format":
            case "ui.time_format":
                var local = _settingsService.Load();
                if (key == "ui.date_format") { DateFormat = AppearancePreferenceValues.DateFormat(stored); local.UiDateFormat = DateFormat; }
                else { TimeFormat = AppearancePreferenceValues.TimeFormat(stored); local.UiTimeFormat = TimeFormat; }
                _settingsService.Save(local);
                return;
        }
        _accessibilityService.Apply(TextScale, TextWeight, HighContrast);
    }

    /// <summary>Reads the five stored preferences once no save is pending and shows them; a failed read changes nothing and is owed again.</summary>
    private async Task ReconcileAppearanceAsync(ApiIdentityContext owner)
    {
        while (true)
        {
            var request = _settingsApi.CaptureContext();
            if (_settingsApi.CaptureIdentityContext() != owner) return;
            if (_saves.BeginReread(owner) is not { } version) return;
            try
            {
                var accessibility = _settingsApi.GetEffectiveSettingsAsync(request, AppearancePreferenceValues.AccessibilityKeys);
                var date = _settingsApi.GetSettingAsync(request, "ui.date_format");
                var time = _settingsApi.GetSettingAsync(request, "ui.time_format");
                await Task.WhenAll(accessibility, date, time);
                if (_settingsApi.CaptureIdentityContext() != owner) return;
                // Retry stale answers, deferring again if a newer save is still pending.
                if (!_settingsApi.IsCurrentContext(request) || _saves.SaveVersion != version) continue;
                var (scale, weight, contrast) = AppearancePreferenceValues.Accessibility(accessibility.Result);
                (TextScale, TextWeight, HighContrast) = (scale, weight, contrast);
                _accessibilityService.Apply(TextScale, TextWeight, HighContrast);
                ShowStoredAppearance("ui.date_format", date.Result.Value);
                ShowStoredAppearance("ui.time_format", time.Result.Value);
            }
            catch (Exception)
            {
                if (_settingsApi.CaptureIdentityContext() != owner) return;
                if (!_settingsApi.IsCurrentContext(request)) continue;
                _saves.OweReread(owner);
            }
            return;
        }
    }

    private static List<int> ParseLibraryIds(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<List<int>>(json)?
                .Where(id => id > 0).Distinct().ToList() ?? [];
        }
        catch (System.Text.Json.JsonException) { return []; }
    }

    private void OnLibraryVisibilityChanged(int libraryId, bool enabled)
    {
        if (enabled) _disabledLibraryIds.Remove(libraryId);
        else _disabledLibraryIds.Add(libraryId);
        UpdateLibraryCounts();
        _ = SaveLibraryVisibilityAsync();
    }

    private void UpdateLibraryCounts()
    {
        VisibleLibraryCount = LibraryCards.Count(card => card.IsEnabled);
        OnPropertyChanged(nameof(CanShowAllLibraries));
        OnPropertyChanged(nameof(CanHideAllLibraries));
    }

    private async Task SaveLibraryVisibilityAsync()
    {
        try
        {
            var orderedDisabled = LibraryCards.Where(card => _disabledLibraryIds.Contains(card.LibraryId)).Select(card => card.LibraryId).ToList();
            var owner = _settingsApi.CaptureIdentityContext();
            await _settingsApi.PutSettingAsync(owner, "disabled_library_ids", System.Text.Json.JsonSerializer.Serialize(orderedDisabled));
            if (_settingsApi.CaptureIdentityContext() != owner) return;
            _catalogApi.InvalidateLibraryCache();

            // Keep the desktop navigation cache synchronized immediately; the
            // server value remains authoritative on the next settings load.
            var local = _settingsService.Load();
            local.HiddenLibraryIds = orderedDisabled;
            _settingsService.Save(local);
            ShowStatus("Library visibility saved");
        }
        catch (Exception ex) { ShowError($"Failed to update library visibility: {ex.DisplayMessage()}"); }
    }

    [RelayCommand]
    private void ShowAllLibraries()
    {
        _disabledLibraryIds.Clear();
        foreach (var card in LibraryCards) card.SetEnabledFromOwner(true);
        UpdateLibraryCounts();
        _ = SaveLibraryVisibilityAsync();
    }

    [RelayCommand]
    private void HideAllLibraries()
    {
        _disabledLibraryIds = LibraryCards.Select(card => card.LibraryId).ToHashSet();
        foreach (var card in LibraryCards) card.SetEnabledFromOwner(false);
        UpdateLibraryCounts();
        _ = SaveLibraryVisibilityAsync();
    }

    public async Task MoveLibraryAsync(int libraryId, int offset)
    {
        var oldIndex = LibraryCards.ToList().FindIndex(card => card.LibraryId == libraryId);
        var newIndex = Math.Clamp(oldIndex + offset, 0, LibraryCards.Count - 1);
        await MoveLibraryToAsync(libraryId, newIndex);
    }

    public async Task MoveLibraryToAsync(int libraryId, int newIndex)
    {
        var oldIndex = LibraryCards.ToList().FindIndex(card => card.LibraryId == libraryId);
        newIndex = Math.Clamp(newIndex, 0, LibraryCards.Count - 1);
        if (oldIndex < 0 || oldIndex == newIndex) return;

        LibraryCards.Move(oldIndex, newIndex);
        try
        {
            await _settingsApi.PutSettingAsync("library_order",
                System.Text.Json.JsonSerializer.Serialize(LibraryCards.Select(card => card.LibraryId)));
            ShowStatus("Library order saved");
        }
        catch (Exception ex)
        {
            LibraryCards.Move(newIndex, oldIndex);
            ShowError($"Failed to update library order: {ex.DisplayMessage()}");
        }
    }

    partial void OnAutoSkipRecapChanged(bool value)
    {
        if (!_suppressSave) _ = SaveContractProfileSettingAsync("playback.auto_skip_recap", value);
    }

    partial void OnAutoPlayNextChanged(bool value)
    {
        if (!_suppressSave) _ = SaveAutoPlayNextAsync(value);
    }

    private async Task SaveAutoPlayNextAsync(bool value)
    {
        var context = _settingsApi.CaptureContext();
        try
        {
            await _settingsApi.SetContractSettingValueAsync(context, "playback.auto_play_next", "profile", value);
            if (!_settingsApi.IsCurrentContext(context)) return;
            try { await _settingsApi.DeleteContractSettingValueAsync(context, "playback.auto_play_next", "profile_device"); }
            catch { }
            if (!_settingsApi.IsCurrentContext(context)) return;
            _settingsApi.NotifyLocalizedSettingChanged("playback.auto_play_next");
            ShowStatus("Auto-play preference saved");
        }
        catch (Exception ex)
        {
            if (_settingsApi.IsCurrentContext(context)) ErrorMessage = $"Failed to save auto-play preference: {ex.DisplayMessage()}";
        }
    }

    partial void OnLibraryRestrictionsEnabledChanged(bool value)
    {
        if (!_suppressSave) _ = SaveProfileFieldAsync("library_restrictions_enabled", value);
    }

    // ===== Commands for saving non-bool fields =====

    [RelayCommand]
    private async Task SaveQualityPreferenceAsync()
    {
        if (_suppressSave) return;
        await SaveContractProfileSettingAsync("playback.preferred_quality", QualityPreference);
    }

    [RelayCommand]
    private async Task SaveMaxBitrateKbpsAsync()
    {
        if (_suppressSave) return;
        if (int.TryParse(MaxBitrateKbps, out var bitrate))
            await SaveContractProfileSettingAsync("playback.max_bitrate_kbps", bitrate);
        else
            await ClearContractProfileSettingAsync("playback.max_bitrate_kbps");
    }

    [RelayCommand]
    private async Task SaveMaxPlaybackQualityAsync()
    {
        if (_suppressSave) return;
        await SaveProfileFieldAsync("max_playback_quality", MaxPlaybackQuality);
    }

    [RelayCommand]
    private async Task SaveAudioLanguageAsync()
    {
        if (_suppressSave) return;
        await SaveContractProfileSettingAsync(PlaybackAudioLanguageSettingKey,
            PlaybackAudioLanguage.PickerValue(AudioLanguage, AudioLanguageRevision) is { Length: > 0 } value ? value : null);
    }

    [RelayCommand]
    private async Task SavePreferredMetadataLanguageAsync()
    {
        if (_suppressSave) return;
        await SaveContractProfileSettingAsync("catalog.metadata_language",
            string.IsNullOrWhiteSpace(PreferredMetadataLanguage) ? null : PreferredMetadataLanguage);
    }

    public async Task SetMetadataLanguageOverrideAsync(string sourceLanguage, string? targetLanguage)
    {
        sourceLanguage = sourceLanguage.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(sourceLanguage) || sourceLanguage == "original") return;
        var context = _settingsApi.CaptureContext();
        await _metadataLanguageOverrideGuard.WaitAsync();
        try
        {
            if (!_settingsApi.IsCurrentContext(context)) return;
            // Serialize drafts so a later rejection cannot restore a draft
            // that an earlier failed request never persisted.
            var previous = new Dictionary<string, string>(_metadataLanguageOverrides, StringComparer.OrdinalIgnoreCase);
            var draft = new Dictionary<string, string>(previous, StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(targetLanguage)) draft.Remove(sourceLanguage);
            else draft[sourceLanguage] = targetLanguage.Trim().ToLowerInvariant();
            draft = draft.OrderBy(pair => MediaLanguageCatalog.Label(pair.Key), StringComparer.CurrentCultureIgnoreCase)
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
            _metadataLanguageOverrides = draft;
            OnPropertyChanged(nameof(MetadataLanguageOverrides));
            var saved = await SaveContractProfileSettingAsync("catalog.metadata_language_overrides", draft);
            if (!saved && _settingsApi.IsCurrentContext(context) && ReferenceEquals(_metadataLanguageOverrides, draft))
            {
                _metadataLanguageOverrides = previous;
                OnPropertyChanged(nameof(MetadataLanguageOverrides));
            }
        }
        finally { _metadataLanguageOverrideGuard.Release(); }
    }

    private async Task<bool> SaveContractProfileSettingAsync(string key, object? value)
    {
        var context = _settingsApi.CaptureContext();
        var saved = false;
        try
        {
            await _settingsApi.SetContractSettingValueAsync(context, key, "profile", value);
            saved = true;
            if (!_settingsApi.IsCurrentContext(context)) return true;
            await ClearSupportedDeviceOverrideAsync(context, key);
            if (!_settingsApi.IsCurrentContext(context)) return true;
            ShowStatus("Setting saved");
        }
        catch (Exception ex)
        {
            if (_settingsApi.IsCurrentContext(context)) ShowError(saved
                ? $"Profile setting saved, but the device override could not be cleared: {ex.DisplayMessage()}"
                : $"Failed to save setting: {ex.DisplayMessage()}");
        }
        finally { if (saved && _settingsApi.IsCurrentContext(context)) _settingsApi.NotifyLocalizedSettingChanged(key); }
        // A secondary cleanup failure cannot undo a committed profile value.
        return saved;
    }

    private async Task ClearContractProfileSettingAsync(string key)
    {
        var context = _settingsApi.CaptureContext();
        var deleted = false;
        try
        {
            await _settingsApi.DeleteContractSettingValueAsync(context, key, "profile");
            deleted = true;
            if (!_settingsApi.IsCurrentContext(context)) return;
            await ClearSupportedDeviceOverrideAsync(context, key);
            if (!_settingsApi.IsCurrentContext(context)) return;
            ShowStatus("Setting reset");
        }
        catch (Exception ex)
        {
            if (_settingsApi.IsCurrentContext(context)) ShowError($"Failed to reset setting: {ex.DisplayMessage()}");
        }
        finally { if (deleted && _settingsApi.IsCurrentContext(context)) _settingsApi.NotifyLocalizedSettingChanged(key); }
    }

    private static string ReadString(
        IReadOnlyDictionary<string, ContractEffectiveSettingEntry> values, string key, string fallback)
    {
        if (!values.TryGetValue(key, out var entry) || entry.Value.ValueKind != JsonValueKind.String)
            return fallback;
        return entry.Value.GetString() ?? fallback;
    }

    private async Task ClearSupportedDeviceOverrideAsync(ApiRequestContext context, string key)
    {
        if (!SeekPreferences.SupportsDeviceOverride(key)) return;
        try { await _settingsApi.DeleteContractSettingValueAsync(context, key, "profile_device"); }
        catch (ApiException ex) when (ex.StatusCode == 404) { }
    }

    private static string ReadNullableString(
        IReadOnlyDictionary<string, ContractEffectiveSettingEntry> values, string key)
        => values.TryGetValue(key, out var entry) && entry.Value.ValueKind == JsonValueKind.String
            ? entry.Value.GetString() ?? ""
            : "";

    private static string ReadNullableNumber(
        IReadOnlyDictionary<string, ContractEffectiveSettingEntry> values, string key)
        => values.TryGetValue(key, out var entry) && entry.Value.ValueKind == JsonValueKind.Number
            ? entry.Value.GetRawText()
            : "";

    private static bool ReadBool(
        IReadOnlyDictionary<string, ContractEffectiveSettingEntry> values, string key, bool fallback)
        => values.TryGetValue(key, out var entry) && entry.Value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? entry.Value.GetBoolean()
            : fallback;

    private static Dictionary<string, string> ReadStringMap(
        IReadOnlyDictionary<string, ContractEffectiveSettingEntry> values, string key)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!values.TryGetValue(key, out var entry) || entry.Value.ValueKind != JsonValueKind.Object)
            return result;

        foreach (var property in entry.Value.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.String) continue;
            var value = property.Value.GetString();
            if (!string.IsNullOrWhiteSpace(property.Name) && !string.IsNullOrWhiteSpace(value))
                result[property.Name.Trim().ToLowerInvariant()] = value.Trim().ToLowerInvariant();
        }
        return result;
    }

    private bool _nextUpDeviceOverride;
    [RelayCommand]
    private Task SaveNextUpModeAsync() => WriteNextUpPreferenceAsync(reset: false);

    private async Task SaveProfileFieldAsync(string field, object value)
    {
        var profileId = _authService.SelectedProfileId;
        if (string.IsNullOrEmpty(profileId)) return;

        try
        {
            var updates = new Dictionary<string, object> { [field] = value };
            await _settingsApi.UpdateProfileAsync(profileId, updates);
            ShowStatus($"Saved");
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Failed to save {field}: {ex.DisplayMessage()}";
        }
    }

    private void ShowStatus(string message)
    {
        StatusMessage = message;
        ErrorMessage = null;
    }

    // ===== Auth Sessions =====

    public ObservableCollection<AuthSession> Sessions { get; } = [];

    [ObservableProperty]
    private bool _isLoadingSessions;

    [RelayCommand]
    private async Task LoadSessionsAsync()
    {
        if (IsLoadingSessions) return;
        IsLoadingSessions = true;

        try
        {
            var response = await _authApi.GetSessionsAsync();
            Sessions.Clear();
            foreach (var session in response.Sessions)
            {
                Sessions.Add(session);
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Failed to load sessions: {ex.DisplayMessage()}";
        }
        finally
        {
            IsLoadingSessions = false;
        }
    }

    [RelayCommand]
    private async Task RevokeSessionAsync(string sessionId)
    {
        try
        {
            await _authApi.RevokeSessionAsync(sessionId);
            ShowStatus("Session revoked");
            await LoadSessionsAsync();
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Failed to revoke session: {ex.DisplayMessage()}";
        }
    }

    public async Task SetDateFormatAsync(string value)
    {
        var previous = DateFormat;
        DateFormat = NormalizeDateFormat(value);
        await SaveDateTimeFormatAsync("ui.date_format", DateFormat, previous, date: true);
    }

    public async Task SetTimeFormatAsync(string value)
    {
        var previous = TimeFormat;
        TimeFormat = NormalizeTimeFormat(value);
        await SaveDateTimeFormatAsync("ui.time_format", TimeFormat, previous, date: false);
    }

    private async Task SaveDateTimeFormatAsync(string key, string value, string previous, bool date)
    {
        var owner = _settingsApi.CaptureIdentityContext();
        var local = _settingsService.Load();
        if (date) local.UiDateFormat = value; else local.UiTimeFormat = value;
        _settingsService.Save(local);
        var change = _saves.Begin(owner, key, value, previous);
        if (await SaveAppearanceAsync(owner, change, failure => ShowError($"Failed to save date and time preference: {failure.DisplayMessage()}"))
            && _settingsApi.CaptureIdentityContext() == owner)
            ShowStatus("Date and time preference saved");
    }

    private static string NormalizeDateFormat(string? value) => AppearancePreferenceValues.DateFormat(value);

    private static string NormalizeTimeFormat(string? value) => AppearancePreferenceValues.TimeFormat(value);

    [RelayCommand]
    private Task ResetNextUpModeAsync() => WriteNextUpPreferenceAsync(reset: true);

    // ===== Watch Providers =====

    public ObservableCollection<WatchProviderCardViewModel> WatchProviderCards { get; } = [];

    [ObservableProperty]
    private bool _isLoadingWatchProviders;

    private long _watchProviderReadGeneration;

    public async Task LoadWatchProvidersAsync(CancellationToken ct = default)
    {
        var owner = ++_watchProviderReadGeneration;
        var context = _settingsApi.CaptureContext();
        bool Current() => !ct.IsCancellationRequested && owner == _watchProviderReadGeneration && _settingsApi.IsCurrentContext(context);
        IsLoadingWatchProviders = true;
        ErrorMessage = null;

        try
        {
            var providers = await _watchProvidersApi.GetProvidersAsync(ct);
            if (!Current()) return;
            var cards = providers.Providers.Select(provider => new WatchProviderCardViewModel(provider)).ToArray();
            WatchProviderCards.Clear();
            foreach (var card in cards) WatchProviderCards.Add(card);
            using var reads = new SemaphoreSlim(4);
            await Task.WhenAll(cards.Select(async card =>
            {
                await reads.WaitAsync(ct);
                try
                {
                    if (Current()) await LoadWatchProviderCardStateAsync(card, ct, Current);
                }
                finally { reads.Release(); }
            }));
        }
        catch (OperationCanceledException) when (!Current()) { }
        catch (Exception ex)
        {
            if (Current()) ErrorMessage = $"Failed to load watch providers: {ex.DisplayMessage()}";
        }
        finally
        {
            if (owner == _watchProviderReadGeneration) IsLoadingWatchProviders = false;
        }
    }

    private async Task LoadWatchProviderCardStateAsync(WatchProviderCardViewModel card, CancellationToken ct = default,
        Func<bool>? isCurrent = null)
    {
        bool Current() => !ct.IsCancellationRequested && isCurrent?.Invoke() != false;
        var wasBusy = card.IsBusy;
        card.IsBusy = true;
        try
        {
            var connection = await _watchProvidersApi.GetConnectionAsync(card.ProviderKey, ct);
            if (!Current()) return;
            card.Connection = connection;
            card.AuthSession = null;
            card.LatestRun = null;

            if (connection.Connected)
            {
                try
                {
                    var runs = await _watchProvidersApi.GetSyncRunsAsync(card.ProviderKey, ct);
                    if (Current()) card.LatestRun = runs.Runs.FirstOrDefault();
                }
                catch
                {
                    // Sync history is nice-to-have; the card remains usable.
                }
            }
        }
        catch (OperationCanceledException) when (!Current()) { }
        catch (Exception ex)
        {
            if (Current()) ErrorMessage = $"Failed to load {card.DisplayName}: {ex.DisplayMessage()}";
        }
        finally
        {
            // Each list load creates new card instances. Restore this card even if its read was retired.
            card.IsBusy = wasBusy;
        }
    }

    public async Task StartWatchProviderAuthAsync(WatchProviderCardViewModel card)
    {
        if (card.IsBusy) return;
        if (card.UsesApiKey)
        {
            card.ApiKeyPromptVisible = true;
            return;
        }

        card.IsBusy = true;
        ErrorMessage = null;

        try
        {
            card.AuthSession = await _watchProvidersApi.StartDeviceAuthAsync(card.ProviderKey);
            ShowStatus($"{card.DisplayName} activation started");
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Failed to start {card.DisplayName} activation: {ex.DisplayMessage()}";
        }
        finally
        {
            card.IsBusy = false;
        }
    }

    public async Task ConnectWatchProviderApiKeyAsync(WatchProviderCardViewModel card)
    {
        if (card.IsBusy) return;
        var apiKey = card.ApiKey.Trim();
        if (apiKey.Length == 0)
        {
            ErrorMessage = $"{card.DisplayName} API key is required.";
            return;
        }

        card.IsBusy = true;
        ErrorMessage = null;

        try
        {
            var connectionConfig = ProviderConnectionConfig.Build(card.ConnectionSchemas, card.ConnectionConfigDraft);
            card.Connection = await _watchProvidersApi.ConnectApiKeyAsync(card.ProviderKey, apiKey, connectionConfig);
            card.ApiKey = "";
            card.ConnectionConfigDraft.Clear();
            card.ApiKeyPromptVisible = false;
            await LoadWatchProviderRunsAsync(card);
            ShowStatus($"{card.DisplayName} connected");
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Failed to connect {card.DisplayName}: {ex.DisplayMessage()}";
        }
        finally
        {
            card.IsBusy = false;
        }
    }

    public async Task PollWatchProviderAuthAsync(WatchProviderCardViewModel card)
    {
        if (card.IsBusy || card.AuthSession == null) return;
        card.IsBusy = true;
        ErrorMessage = null;

        try
        {
            card.Connection = await _watchProvidersApi.PollDeviceAuthAsync(card.ProviderKey, card.AuthSession.Id);
            card.AuthSession = null;
            await LoadWatchProviderRunsAsync(card);
            ShowStatus($"{card.DisplayName} connected");
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Failed to finish {card.DisplayName} activation: {ex.DisplayMessage()}";
        }
        finally
        {
            card.IsBusy = false;
        }
    }

    public Task UpdateWatchProviderConnectionAsync(WatchProviderCardViewModel card, string field, bool value)
        => UpdateWatchProviderConnectionAsync(card, new Dictionary<string, object?> { [field] = value });

    public async Task UpdateWatchProviderConnectionAsync(WatchProviderCardViewModel card, IDictionary<string, object?> updates)
    {
        if (card.IsBusy) return;
        var context = _settingsApi.CaptureContext();
        card.IsBusy = true;
        ErrorMessage = null;

        try
        {
            var connection = await _watchProvidersApi.UpdateConnectionAsync(card.ProviderKey, updates);
            if (!_settingsApi.IsCurrentContext(context)) return;
            card.Connection = connection;
            card.SettingsError = null;
            ShowStatus($"{card.DisplayName} saved");
        }
        catch (Exception ex)
        {
            if (!_settingsApi.IsCurrentContext(context)) return;
            ErrorMessage = $"Failed to save {card.DisplayName}: {ex.DisplayMessage()}";
            card.SettingsExpanded = true;
            card.SettingsError = ErrorMessage;
            await LoadWatchProviderCardStateAsync(card);
        }
        finally
        {
            card.IsBusy = false;
        }
    }

    public async Task TriggerWatchProviderSyncAsync(WatchProviderCardViewModel card)
    {
        if (card.IsBusy) return;
        card.IsBusy = true;
        ErrorMessage = null;

        try
        {
            var response = await _watchProvidersApi.TriggerSyncAsync(card.ProviderKey);
            card.LatestRun = response.Run;
            await LoadWatchProviderCardStateAsync(card);
            ShowStatus($"{card.DisplayName} sync started");
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Failed to sync {card.DisplayName}: {ex.DisplayMessage()}";
        }
        finally
        {
            card.IsBusy = false;
        }
    }

    public async Task DeleteWatchProviderConnectionAsync(WatchProviderCardViewModel card)
    {
        if (card.IsBusy) return;
        card.IsBusy = true;
        ErrorMessage = null;

        try
        {
            await _watchProvidersApi.DeleteConnectionAsync(card.ProviderKey);
            await LoadWatchProviderCardStateAsync(card);
            ShowStatus($"{card.DisplayName} disconnected");
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Failed to disconnect {card.DisplayName}: {ex.DisplayMessage()}";
        }
        finally
        {
            card.IsBusy = false;
        }
    }

    private async Task LoadWatchProviderRunsAsync(WatchProviderCardViewModel card)
    {
        try
        {
            var runs = await _watchProvidersApi.GetSyncRunsAsync(card.ProviderKey);
            card.LatestRun = runs.Runs.FirstOrDefault();
        }
        catch
        {
            card.LatestRun = null;
        }
    }

    // ===== Subtitle Appearance =====
    // B55: model shape + defaults + JSON keys aligned with the webui
    // SubtitleAppearance type in web/src/lib/subtitleAppearance.ts so the
    // persisted `subtitle_appearance` user setting round-trips across both
    // clients. Keys are camelCase; opacity is an integer on a 0-100 scale
    // (NOT a 0-1 float); textOutline defaults to false and fontFamily
    // defaults to "sans-serif".

    [ObservableProperty]
    private string _subFontFamily = "sans-serif";

    [ObservableProperty]
    private string _subFontSize = "large";

    [ObservableProperty]
    private string _subFontColor = "#ffffff";
    [ObservableProperty] private int _subTextOpacity = 100;

    [ObservableProperty]
    private bool _subOutlineEnabled = false;

    [ObservableProperty]
    private string _subOutlineColor = "#000000";

    [ObservableProperty]
    private string _subBackgroundStyle = "shadow";

    /// <summary>Background opacity, 0-100 integer scale (matches webui).</summary>
    [ObservableProperty]
    private int _subBackgroundOpacity = 75;

    [ObservableProperty]
    private string _subBackgroundColor = "#000000";

    [ObservableProperty]
    private string _subPosition = "bottom";

    [ObservableProperty]
    private bool _hasSubtitleAppearanceDeviceOverride;

    private Core.Models.Settings.SubtitleAppearance _savedSubtitleAppearance = new();

    private SubtitlePreferenceSnapshot? _subtitlePreferences;
    [ObservableProperty] private bool _isSavingSubtitlePreferences;
    [ObservableProperty] private bool _subtitlePreferencesLoaded;
    [ObservableProperty] private int _subtitleOffsetMs;
    [ObservableProperty] private bool _supportsProfileSubtitleTiming;
    public SettingsApi SubtitleSettingsApi => _settingsApi;
    public string SubtitleTimingDescription => SupportsProfileSubtitleTiming
        ? "Shift every subtitle earlier or later for this profile on every device."
        : "This server saves subtitle timing for this device.";

    private Task LoadSubtitleAppearanceAsync() => ReloadSubtitlePreferencesAsync();
    public async Task ReloadSubtitlePreferencesAsync(CancellationToken ct = default)
    {
        var context = _settingsApi.CaptureContext();
        try
        {
            var state = await _settingsApi.Subtitles.LoadAsync(context, ct);
            ct.ThrowIfCancellationRequested();
            if (!_settingsApi.IsCurrentContext(context)) return;
            _subtitlePreferences = state;
            HasSubtitleAppearanceDeviceOverride = state.IsAppearanceCustomized;
            ApplySubtitleAppearanceDraft(state.Appearance, remember: true);
            SubtitleOffsetMs = state.OffsetMs;
            SupportsProfileSubtitleTiming = state.SupportsProfileTiming;
            OnPropertyChanged(nameof(SubtitleTimingDescription));
            SubtitlePreferencesLoaded = true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || !_settingsApi.IsCurrentContext(context)) { }
        catch (Exception ex)
        {
            if (!_settingsApi.IsCurrentContext(context)) return;
            SubtitlePreferencesLoaded = false;
            ErrorMessage = $"Could not load subtitle preferences: {ex.DisplayMessage()}";
        }
    }

    public async Task SetSubtitleOffsetAsync(int milliseconds, bool reset = false)
    {
        if (!SubtitlePreferencesLoaded || IsSavingSubtitlePreferences || _subtitlePreferences is not { } state) return;
        IsSavingSubtitlePreferences = true;
        try
        {
            if (reset) await _settingsApi.Subtitles.ResetOffsetAsync(state);
            else await _settingsApi.Subtitles.SaveOffsetAsync(state, milliseconds);
            if (!_settingsApi.IsCurrentContext(state.Context)) return;
            await ReloadSubtitlePreferencesAsync();
            if (_settingsApi.IsCurrentContext(state.Context)) ShowStatus("Subtitle offset saved");
        }
        catch (OperationCanceledException) when (!_settingsApi.IsCurrentContext(state.Context)) { }
        catch (Exception ex) { if (_settingsApi.IsCurrentContext(state.Context)) ErrorMessage = $"Failed to save subtitle offset: {ex.DisplayMessage()}"; }
        finally { IsSavingSubtitlePreferences = false; }
    }

    private Core.Models.Settings.SubtitleAppearance BuildSubtitleAppearanceDraft() => new()
    {
        FontFamily = SubFontFamily,
        FontSize = SubFontSize,
        FontColor = SubFontColor,
        TextOpacity = SubTextOpacity,
        TextOutline = SubOutlineEnabled,
        TextOutlineColor = SubOutlineColor,
        BackgroundStyle = SubBackgroundStyle,
        BackgroundOpacity = SubBackgroundOpacity,
        BackgroundColor = SubBackgroundColor,
        Position = SubPosition,
    };

    private void ApplySubtitleAppearanceDraft(Core.Models.Settings.SubtitleAppearance appearance, bool remember)
    {
        SubFontFamily = appearance.FontFamily;
        SubFontSize = appearance.FontSize;
        SubFontColor = appearance.FontColor;
        SubTextOpacity = appearance.TextOpacity;
        SubOutlineEnabled = appearance.TextOutline;
        SubOutlineColor = appearance.TextOutlineColor;
        SubBackgroundStyle = appearance.BackgroundStyle;
        SubBackgroundOpacity = appearance.BackgroundOpacity;
        SubBackgroundColor = appearance.BackgroundColor;
        SubPosition = appearance.Position;
        if (remember) _savedSubtitleAppearance = appearance.Clone();
    }

    [RelayCommand]
    private async Task SaveSubtitleAppearanceAsync()
    {
        if (IsSavingSubtitlePreferences || _subtitlePreferences is not { } state) return;
        IsSavingSubtitlePreferences = true;
        try
        {
            var brightness = HasSubtitleBrightnessChanges ? new Dictionary<Core.Models.Settings.SubtitleDynamicRange, int>(_subtitleBrightnessPatch) : null;
            // Official #5994: a brightness-only change does not store the appearance as a profile row.
            if (brightness == null || SubtitleAppearanceDraftChanged())
                await _settingsApi.Subtitles.SaveAppearanceAsync(state, BuildSubtitleAppearanceDraft());
            if (brightness != null)
            {
                await _settingsApi.Subtitles.SaveBrightnessAsync(state, brightness);
                if (_settingsApi.IsCurrentContext(state.Context)) ClearSubtitleBrightnessDraft();
            }
            if (!_settingsApi.IsCurrentContext(state.Context)) return;
            await ReloadSubtitlePreferencesAsync();
            if (_settingsApi.IsCurrentContext(state.Context)) ShowStatus("Subtitle appearance saved for this profile");
        }
        catch (OperationCanceledException) when (!_settingsApi.IsCurrentContext(state.Context)) { }
        catch (Exception ex) { if (_settingsApi.IsCurrentContext(state.Context)) ErrorMessage = $"Failed to save subtitle appearance: {ex.DisplayMessage()}"; }
        finally { IsSavingSubtitlePreferences = false; }
    }

    [RelayCommand]
    private void DiscardSubtitleAppearance()
    {
        ApplySubtitleAppearanceDraft(_savedSubtitleAppearance, remember: false);
        ClearSubtitleBrightnessDraft();
    }

    [RelayCommand]
    private async Task ResetSubtitleAppearanceAsync()
    {
        if (IsSavingSubtitlePreferences || _subtitlePreferences is not { } state || !CanResetSubtitlePreferences) return;
        IsSavingSubtitlePreferences = true;
        try
        {
            // Official #5994: each part is cleared only where it is customized; an older server resets as before.
            if (!state.SupportsBrightness || state.IsAppearanceCustomized) await _settingsApi.Subtitles.ResetAppearanceAsync(state);
            if (state.IsBrightnessCustomized) await _settingsApi.Subtitles.ResetBrightnessAsync(state);
            if (!_settingsApi.IsCurrentContext(state.Context)) return;
            ClearSubtitleBrightnessDraft();
            await ReloadSubtitlePreferencesAsync();
            if (_settingsApi.IsCurrentContext(state.Context)) ShowStatus(AppStrings.Get("web.settings.subtitleAppearance.resetDone"));
        }
        catch (OperationCanceledException) when (!_settingsApi.IsCurrentContext(state.Context)) { }
        catch (Exception ex) { if (_settingsApi.IsCurrentContext(state.Context)) ErrorMessage = $"Failed to reset subtitle appearance: {ex.DisplayMessage()}"; }
        finally { IsSavingSubtitlePreferences = false; }
    }

    // ===== Home Screen Sections =====

    public ObservableCollection<SettingsSectionEntry> HomeSections { get; } = [];
    private readonly HashSet<string> _removedSystemSectionIds = new(StringComparer.Ordinal);
    private List<RawSectionOverride> _rawHomeOverrides = [];
    private List<SettingsSectionEntry> _homeBaseline = [];
    private List<SettingsSectionEntry>? _pendingHomeRows;
    private HashSet<string> _pendingHomeRemoved = [];
    private Action<string>? _pendingHomeRefusal;
    private readonly HashSet<string> _homeTouchedIds = [];
    private TaskCompletionSource<bool>? _homeWriteCompletion;
    [ObservableProperty]
    private bool _isSavingHomeSections;

    [ObservableProperty]
    private string _selectedScope = "home";

    [ObservableProperty]
    private bool _isLoadingHomeSections;

    [ObservableProperty]
    private bool _canEditHomeSections;
    private readonly Dictionary<string, string> _homeOverrideIds = [];
    private ApiRequestContext? _homeSectionsContext;
    private long _homeLoadGeneration;
    public long HomeRowsRevision => _homeLoadGeneration;
    public SettingsSectionEntry? SavedHomeRow(string id) => _homeBaseline.FirstOrDefault(row => row.Id == id);
    public bool HomeRowsLoadedForCurrentScope => CanEditHomeSections && _homeSectionsContext.HasValue
        && _settingsApi.IsCurrentContext(_homeSectionsContext.Value) && GetSectionScope() == _loadedHomeScope;
    public Task WaitForHomeRowsWritesAsync() => Task.WhenAll(_homeWriteCompletion?.Task ?? Task.CompletedTask,
        _onNowWrite, _homeMove, ResetHomeSectionsCommand.ExecutionTask ?? Task.CompletedTask);
    private (string Scope, string? LibraryId) _loadedHomeScope;

    [ObservableProperty]
    private string? _homeSectionsEditStateMessage = "Loading saved section state before section changes are enabled.";

    [RelayCommand]
    private async Task LoadHomeSectionsAsync()
    {
        if (IsSavingHomeSections && _homeSectionsContext.HasValue && !_settingsApi.IsCurrentContext(_homeSectionsContext.Value))
            await WaitForHomeRowsWritesAsync();
        if (IsSavingHomeSections && _settingsApi.IsCurrentContext(_homeSectionsContext ?? default)) return;
        var generation = ++_homeLoadGeneration;
        var context = _settingsApi.CaptureContext();
        var requestedScope = GetSectionScope();
        if (_homeSectionsContext != context || requestedScope != _loadedHomeScope) _homeOverrideIds.Clear();
        IsLoadingHomeSections = true;
        CanEditHomeSections = false;
        HomeSectionsEditStateMessage = "Loading saved section state before section changes are enabled.";
        _onNowRows = [];
        HomeSections.Clear();
        try
        {
            var (scope, libraryId) = GetSectionScope();
            var settingsTask = _settingsApi.GetProfileSectionSettingsAsync(scope, libraryId);
            var overridesTask = _settingsApi.GetProfileSectionsAsync(scope, libraryId);
            var onNowTask = ReadHomeOnNowAsync(scope, context);
            await Task.WhenAll(settingsTask, overridesTask, onNowTask);
            if (generation != _homeLoadGeneration || !_settingsApi.IsCurrentContext(context) || GetSectionScope() != requestedScope) return;
            _homeSectionsContext = context; _loadedHomeScope = requestedScope;
            var response = settingsTask.Result;
            // Until the On Now rows are read, nothing on the page can change (official).
            var onNow = onNowTask.Result;
            CanEditHomeSections = !onNow.Failed;
            HomeSectionsEditStateMessage = onNow.Failed ? "Saved section state failed to load. Editing is disabled." : null;
            _onNowRows = onNow.Rows;
            HomeSections.Clear();
            foreach (var section in response.Sections.OrderBy(s => s.Position))
            {
                HomeSections.Add(section);
            }
            ApplyHomeOnNow(onNow);
            _homeBaseline = HomeSections.Select(HomeSectionWritePolicy.Snapshot).ToList();
            _rawHomeOverrides = overridesTask.Result.Overrides;
            RestoreConfirmedHomeRemovals();
        }
        catch (Exception ex)
        {
            if (generation != _homeLoadGeneration || !_settingsApi.IsCurrentContext(context)) return;
            ErrorMessage = $"Failed to load home sections: {ex.DisplayMessage()}";
            CanEditHomeSections = false;
            HomeSectionsEditStateMessage = "Saved section state failed to load. Editing is disabled.";
        }
        finally
        {
            if (generation == _homeLoadGeneration) IsLoadingHomeSections = false;
        }
    }

    private void RestoreConfirmedHomeRemovals()
    {
        _removedSystemSectionIds.Clear();
        foreach (var entry in _rawHomeOverrides.Where(o => o.Removed == true && !string.IsNullOrWhiteSpace(o.SectionId)))
            _removedSystemSectionIds.Add(entry.SectionId!);
    }

    /// <summary>
    /// The save of the Add or Edit row dialog, which waits for the server's answer. Null: the dialog can close (saved, or a
    /// failure that may still have landed, shown on the page as for any other save). Otherwise the server refused the row:
    /// the page's rows are back as they were and the text says why, for the dialog to show beside the draft.
    /// </summary>
    public async Task<string?> SaveHomeRowAsync(string? changedSectionId)
    {
        string? refusal = null;
        await QueueHomeSectionsSaveAsync(changedSectionId, message => refusal = message);
        return refusal;
    }

    /// <summary>
    /// Puts back the rows the server last confirmed, after a save it refused: nothing was stored, so nothing is read again
    /// and the page behind the dialog stays where it is.
    /// </summary>
    private void RestoreConfirmedHomeRows()
    {
        RestoreConfirmedHomeRemovals();
        for (var i = HomeSections.Count - 1; i >= 0; i--)
            if (_homeBaseline.All(row => row.Id != HomeSections[i].Id)) HomeSections.RemoveAt(i);
        for (var i = 0; i < _homeBaseline.Count; i++)
        {
            var confirmed = _homeBaseline[i];
            if (i >= HomeSections.Count) HomeSections.Add(HomeSectionWritePolicy.Snapshot(confirmed));
            else if (!SameHomeRow(HomeSections[i], confirmed)) HomeSections[i] = HomeSectionWritePolicy.Snapshot(confirmed);
        }
    }

    private static bool SameHomeRow(SettingsSectionEntry row, SettingsSectionEntry other)
        => row.Id == other.Id && row.SectionType == other.SectionType && row.Title == other.Title && row.Featured == other.Featured
            && row.ItemLimit == other.ItemLimit && row.Hidden == other.Hidden && row.Customized == other.Customized
            && HomeSectionWritePolicy.EqualConfig(row.Config, other.Config);

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task SaveHomeSectionsAsync(string? changedSectionId) => QueueHomeSectionsSaveAsync(changedSectionId, null);

    private async Task QueueHomeSectionsSaveAsync(string? changedSectionId, Action<string>? onRefused)
    {
        if (!CanEditHomeSections || _homeSectionsContext == null || !_settingsApi.IsCurrentContext(_homeSectionsContext.Value) || GetSectionScope() != _loadedHomeScope)
        { ErrorMessage = "Reload this layout before saving."; return; }
        _pendingHomeRows = HomeSections.Select(HomeSectionWritePolicy.Snapshot).ToList();
        _pendingHomeRemoved = new HashSet<string>(_removedSystemSectionIds);
        // A dialog can follow a pending page edit, but nothing may replace its snapshot or join
        // behind it, even if Cancel dismisses the popup before the server answers.
        _pendingHomeRefusal = onRefused;
        if (onRefused != null) CanEditHomeSections = false;
        if (changedSectionId != null) _homeTouchedIds.Add(changedSectionId);
        if (_homeWriteCompletion != null) { await _homeWriteCompletion.Task; return; }
        var completion = _homeWriteCompletion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var context = _homeSectionsContext.Value;
        var savedScope = _loadedHomeScope;
        IsSavingHomeSections = true;
        // The combined editor must not start a TV replacement against a pending section reconciliation.
        if (HomeOnNowOffered) CanEditHomeSections = false;
        ErrorMessage = null;
        string? failure = null;
        // Only a run of definite refusals can be rolled back without reading the page again.
        var refused = false;
        var mayHaveStored = false;
        try
        {
            // Only use a whole-page save when the server is known not to support listed_ids.
            bool scopedSave;
            try { scopedSave = await _settingsApi.SupportsScopedSectionSaveAsync(); }
            catch (Exception)
            {
                failure = AppStrings.Get("web.home.rows.draft.saveFailed", null, "Could not save your rows");
                return;
            }
            // Successful writes advance the edit baseline, but only a resolved read unmasks a hidden hero.
            var hiddenAtRead = _homeBaseline.Where(row => row.Hidden).Select(row => row.Id).ToHashSet(StringComparer.Ordinal);
            while (_pendingHomeRows != null && _settingsApi.IsCurrentContext(context) && GetSectionScope() == savedScope)
            {
                var snapshot = _pendingHomeRows;
                var removed = _pendingHomeRemoved;
                _pendingHomeRows = null;
                var listed = scopedSave ? HomeSectionWritePolicy.ListedIds(_homeBaseline, snapshot, _homeTouchedIds) : null;
                var overrides = HomeSectionWritePolicy.Build(snapshot, _rawHomeOverrides, removed, _homeOverrideIds,
                    baseline: _homeBaseline, listed: listed?.ToHashSet(StringComparer.Ordinal), hiddenAtRead: hiddenAtRead);
                try
                {
                    await _settingsApi.UpdateProfileSectionsAsync(new SaveOverridesRequest
                    { Scope = savedScope.Scope, LibraryId = savedScope.LibraryId, Overrides = overrides, ListedIds = listed });
                    if (savedScope.Scope == "home") OnNowStore?.NoteRowsWritten(context);
                    if (!_settingsApi.IsCurrentContext(context)) break;
                    var kept = listed == null ? new List<RawSectionOverride>() : HomeSectionWritePolicy.KeepUnlisted(_rawHomeOverrides, listed, overrides);
                    _rawHomeOverrides = kept.Concat(overrides.Select(row => new RawSectionOverride
                    {
                        Id = row.Id ?? "", SectionId = row.SectionId ?? "", Position = row.Position, Hidden = row.Hidden ?? false,
                        Removed = row.Removed ?? false, Title = row.Title ?? "", Featured = row.Featured, ItemLimit = row.ItemLimit,
                        Config = row.Config == null ? "" : System.Text.Json.JsonSerializer.Serialize(row.Config),
                        SectionType = row.SectionType ?? "", IsUserAdded = row.IsUserAdded ?? false,
                        UserSectionType = row.UserSectionType ?? "", UserTitle = row.UserTitle ?? "",
                        UserConfig = row.UserConfig == null ? "" : System.Text.Json.JsonSerializer.Serialize(row.UserConfig)
                    })).ToList();
                    _homeBaseline = snapshot;
                    failure = null;
                    refused = false;
                    mayHaveStored = true;
                    if (savedScope.Scope == "home") WeakReferenceMessenger.Default.Send(new MediaSurfaceChanged(MediaSurfaceChangeKind.HomeLayoutChanged, string.Empty));
                }
                catch (Exception ex)
                {
                    refused = HomeSectionWritePolicy.IsSaveRefusal(ex);
                    mayHaveStored |= !refused;
                    // A refusal shows the web's reason or none; any other failure keeps its own message.
                    var detail = refused ? HomeSectionWritePolicy.SaveRefusalReason(ex) : ex.DisplayMessage();
                    failure = detail == null
                        ? AppStrings.Get("web.home.rows.draft.saveFailed", null, "Could not save your rows")
                        : AppStrings.Get("web.home.rows.draft.saveFailedDetail", new Dictionary<string, object?> { ["detail"] = detail }, $"Could not save your rows: {detail}");
                }
            }
        }
        finally
        {
            var reportRefusal = refused ? _pendingHomeRefusal : null;
            _pendingHomeRefusal = null;
            _pendingHomeRows = null; _homeTouchedIds.Clear();
            _lastHomeSaveFailed = failure != null;
            // Hold page edits until the write has been reconciled with the server.
            if (_settingsApi.IsCurrentContext(context) && GetSectionScope() == savedScope) CanEditHomeSections = false;
            IsSavingHomeSections = false;
            try
            {
                if (_settingsApi.IsCurrentContext(context) && GetSectionScope() == savedScope)
                {
                    if (failure != null) reportRefusal?.Invoke(failure);
                    if (reportRefusal != null && !mayHaveStored)
                    {
                        // Editing first: the rows are built as the page can be used.
                        CanEditHomeSections = true;
                        RestoreConfirmedHomeRows();
                    }
                    else
                    {
                        await LoadHomeSectionsAsync();
                        if (failure == null) ShowStatus("Home rows saved");
                        else if (reportRefusal == null) ErrorMessage = failure;
                    }
                }
            }
            finally { _homeWriteCompletion = null; completion.TrySetResult(failure == null); }
        }
    }

    [RelayCommand]
    private async Task ResetHomeSectionsAsync()
    {
        if (!CanEditHomeSections || IsSavingHomeSections || _homeWriteCompletion != null) return;
        var context = _settingsApi.CaptureContext();
        IsSavingHomeSections = true; CanEditHomeSections = false;
        ErrorMessage = null;
        var (scope, libraryId) = GetSectionScope();
        try
        {
            var resetOnNow = HomeOnNowOffered && scope == "home";
            await _settingsApi.ResetProfileSectionsAsync(scope, libraryId);
            if (!_settingsApi.IsCurrentContext(context)) return;
            // The sections first, the On Now rows only once those are reset (official).
            var onNowFailed = false;
            if (resetOnNow && OnNowStore is { } store)
            {
                try { await store.Api.ResetRowsAsync(context); }
                catch (Exception ex) when (SiloPlayer.Core.Services.HomeOnNow.HomeOnNowApi.IsReadFailure(ex)) { onNowFailed = true; }
                if (!_settingsApi.IsCurrentContext(context)) return;
            }
            if (string.Equals(scope, "home", StringComparison.OrdinalIgnoreCase))
            {
                WeakReferenceMessenger.Default.Send(new MediaSurfaceChanged(
                    MediaSurfaceChangeKind.HomeLayoutChanged,
                    string.Empty));
            }
            if (onNowFailed)
                ErrorMessage = SiloPlayer.Core.Services.HomeOnNow.HomeOnNowText.T("web.settings.homeScreen.onNowResetFailed",
                    "Your other rows were reset, but your On Now rows were not. Try Reset again.");
            else ShowStatus("Sections reset to default");
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Failed to reset home sections: {ex.DisplayMessage()}";
        }
        finally
        {
            IsSavingHomeSections = false;
            if (scope == "home") OnNowStore?.NoteRowsWritten(context);
            if (_settingsApi.IsCurrentContext(context)) await LoadHomeSectionsAsync();
        }
    }

    public void ToggleSectionVisibility(SettingsSectionEntry section)
    {
        section.Hidden = !section.Hidden;
        // Trigger a change notification
        var idx = HomeSections.IndexOf(section);
        if (idx >= 0)
        {
            HomeSections.RemoveAt(idx);
            HomeSections.Insert(idx, section);
        }
    }

    public void RemoveSection(SettingsSectionEntry section)
    {
        if (!section.IsCustom) _removedSystemSectionIds.Add(section.Id);
        HomeSections.Remove(section);
    }

    public void AddHomeSection(SettingsSectionEntry section)
    {
        section.Position = HomeSections.Select(row => row.Position).DefaultIfEmpty(-1).Max() + 1;
        TakeHeroFor(section);
        HomeSections.Add(section);
    }

    /// <summary>
    /// Call before saving a row (official #6379): when it is the hero, the other rows lose it in the same save.
    /// </summary>
    public void TakeHeroFor(SettingsSectionEntry section)
    {
        foreach (var id in HomeSectionWritePolicy.TakeHero(HomeSections, section))
            _homeTouchedIds.Add(id);
    }

    private (string Scope, string? LibraryId) GetSectionScope()
    {
        if (SelectedScope.StartsWith("library:", StringComparison.OrdinalIgnoreCase))
            return ("library", SelectedScope[8..]);
        return ("home", null);
    }

    // ===== History Import =====
    // Full rebuild to match WebUI 2026-04-10:
    //   - Three source types: Emby (Connect|Saved), Plex (OAuth|Saved), Jellyfin (Direct)
    //   - Per-mode credential forms (matches HistoryImportSettings.tsx 998 lines)
    //   - Profile selector (import target)
    //   - Saved sources list (admin-configured servers, filtered by source type)
    //   - Live "active run" tracking via EventChannelClient subscription
    //   - Recent runs list populated from events + initial GET

    [ObservableProperty] private string _importSourceType = "emby";        // "emby" | "plex" | "jellyfin"
    [ObservableProperty] private string _importEmbyMode = "connect";       // "connect" | "direct" (only when the server supports it) | "saved"
    [ObservableProperty] private string _importPlexMode = "oauth";         // "oauth" | "saved"

    /// <summary>What an import run may rely on; null until read, or when the server has no capability endpoint.</summary>
    [ObservableProperty] private HistoryImportCapability? _importCapability;

    /// <summary>Find Servers needs a username and a password and waits while a request is out.</summary>
    public bool CanEmbyConnectLogin => !EmbyConnectLoginPending && !string.IsNullOrWhiteSpace(EmbyConnectUsername) && !string.IsNullOrEmpty(EmbyConnectPassword);

    partial void OnEmbyConnectUsernameChanged(string value) => OnPropertyChanged(nameof(CanEmbyConnectLogin));
    partial void OnEmbyConnectPasswordChanged(string value) => OnPropertyChanged(nameof(CanEmbyConnectLogin));
    partial void OnEmbyConnectLoginPendingChanged(bool value) => OnPropertyChanged(nameof(CanEmbyConnectLogin));

    /// <summary>The server confirms direct Emby server URLs. The Server URL mode is shown only then.</summary>
    public bool SupportsEmbyDirect => HistoryImportRules.SupportsEmbyDirect(ImportCapability);

    /// <summary>The Emby mode in effect: Server URL falls back to Connect when the server does not support it (any more).</summary>
    public string EffectiveImportEmbyMode => HistoryImportRules.EffectiveEmbyMode(ImportEmbyMode, SupportsEmbyDirect);

    partial void OnImportCapabilityChanged(HistoryImportCapability? value)
    {
        OnPropertyChanged(nameof(SupportsEmbyDirect));
        OnPropertyChanged(nameof(EffectiveImportEmbyMode));
        OnPropertyChanged(nameof(CanStartImport));
        OnPropertyChanged(nameof(ImportStartErrorShown));
        OnPropertyChanged(nameof(EmbyServerUrlInvalid));
    }

    // ----- Start error, scoped to the form it came from (official: shown while that form is, cleared on a switch once settled) -----
    [ObservableProperty] private string? _importStartError;
    private string? _importStartErrorScope;

    private string CurrentImportFormScope => HistoryImportRules.FormScope(ImportSourceType, EffectiveImportEmbyMode, ImportPlexMode);

    /// <summary>The start error, while the form it belongs to is the one shown.</summary>
    public string? ImportStartErrorShown => ImportStartError != null && _importStartErrorScope == CurrentImportFormScope ? ImportStartError : null;

    /// <summary>The Server URL field is flagged when a start failed and the address is not an http(s) address the server would take.</summary>
    public bool EmbyServerUrlInvalid => ImportStartErrorShown != null && ImportSourceType == "emby" && EffectiveImportEmbyMode == HistoryImportRules.EmbyDirect
        && !HistoryImportRules.IsValidHttpServerUrl(EmbyServerUrl);

    partial void OnImportStartErrorChanged(string? value) { OnPropertyChanged(nameof(ImportStartErrorShown)); OnPropertyChanged(nameof(EmbyServerUrlInvalid)); }

    private void ClearSettledStartError(string oldScope, string newScope)
    {
        if (!IsImporting && _importStartErrorScope == oldScope && newScope != oldScope) ImportStartError = null;
        OnPropertyChanged(nameof(ImportStartErrorShown));
        OnPropertyChanged(nameof(EmbyServerUrlInvalid));
    }

    // ----- Emby Server URL state (direct sign-in) -----
    [ObservableProperty] private string _embyServerUrl = "";
    [ObservableProperty] private string _embyDirectUsername = "";
    [ObservableProperty] private string _embyDirectPassword = "";

    /// <summary>Target profile the imported history will be attached to.</summary>
    [ObservableProperty] private string _importProfileId = "";

    public ObservableCollection<Core.Models.Auth.Profile> ImportProfiles { get; } = [];
    private ApiRequestContext? _importContext;
    private Dictionary<string, string> _importProfileNames = [];
    public bool CanImportForOthers => HistoryImportScope.CanTargetOthers(_authService.CurrentUser, _authService.SelectedProfile);
    public string ImportTargetName(HistoryImportRun run) => _importProfileNames.GetValueOrDefault(run.ProfileId)
        ?? HistoryImportScope.Label(run.ProfileId, ImportProfiles);

    // ----- Emby Connect state -----
    [ObservableProperty] private string _embyConnectUsername = "";
    [ObservableProperty] private string _embyConnectPassword = "";
    [ObservableProperty] private string? _embyConnectSessionId;
    [ObservableProperty] private bool _embyConnectLoginPending;
    public ObservableCollection<HistoryImportConnectServer> EmbyConnectServers { get; } = [];
    [ObservableProperty] private HistoryImportConnectServer? _selectedEmbyConnectServer;

    // ----- Emby Saved state -----
    [ObservableProperty] private HistoryImportSource? _selectedEmbySavedSource;
    [ObservableProperty] private string _embySavedUsername = "";
    [ObservableProperty] private string _embySavedPassword = "";

    // ----- Plex OAuth state -----
    [ObservableProperty] private string? _plexSessionId;
    [ObservableProperty] private string _plexAuthStatus = "";
    [ObservableProperty] private bool _plexAuthPending;
    [ObservableProperty] private string? _plexAuthError;
    public ObservableCollection<PlexServer> PlexOAuthServers { get; } = [];
    [ObservableProperty] private PlexServer? _selectedPlexOAuthServer;

    // ----- Plex Saved state -----
    [ObservableProperty] private HistoryImportSource? _selectedPlexSavedSource;
    [ObservableProperty] private string _plexSavedToken = "";

    // ----- Jellyfin Direct state -----
    [ObservableProperty] private string _jellyfinServerUrl = "";
    [ObservableProperty] private string _jellyfinUsername = "";
    [ObservableProperty] private string _jellyfinPassword = "";

    // ----- Saved sources (admin-configured servers, shared across Emby/Plex Saved modes) -----
    public ObservableCollection<HistoryImportSource> AllImportSources { get; } = [];
    public ObservableCollection<HistoryImportSource> EmbySavedSources { get; } = [];
    public ObservableCollection<HistoryImportSource> PlexSavedSources { get; } = [];
    [ObservableProperty] private bool _isLoadingImportSources;

    // ----- Runs / history -----
    /// <summary>Current / most-recent run shown in the summary card. Updated live
    /// via events as well as from the initial GET.</summary>
    [ObservableProperty] private HistoryImportRun? _displayRun;

    /// <summary>ID of the run the user explicitly selected from the history list.
    /// Overrides "most recent" for display purposes while set.</summary>
    [ObservableProperty] private string? _selectedRunId;

    public ObservableCollection<HistoryImportRun> ImportRuns { get; } = [];
    private readonly Dictionary<string, HistoryImportRun> _unconfirmedImportEvents = [];
    private sealed class ImportRunCheck
    {
        public bool Pending;
        public int Failures;
    }

    private readonly Dictionary<string, ImportRunCheck> _importRunChecks = [];
    // Retry-After belongs to the run, even after a check exhausts its automatic retries.
    private readonly System.Diagnostics.Stopwatch _importRunClock = System.Diagnostics.Stopwatch.StartNew();
    private readonly Dictionary<string, double> _importRunRetryAtMs = [];
    private ApiRequestContext? _importRunAuthority;
    private bool _reloadImportRuns;

    [ObservableProperty] private bool _isImporting;
    [ObservableProperty] private bool _isLoadingImportRuns;

    /// <summary>True while the EventChannelClient has an open WebSocket to /events/ws
    /// with a live history_import subscription.</summary>
    [ObservableProperty] private bool _importEventsConnected;

    /// <summary>Login to Emby Connect with the entered credentials. On success,
    /// populates <see cref="EmbyConnectServers"/> and selects the first server.</summary>
    [RelayCommand]
    private async Task EmbyConnectLoginAsync()
    {
        if (EmbyConnectLoginPending) return;
        EmbyConnectLoginPending = true;
        ErrorMessage = null;
        var context = _historyImportApi.CaptureIdentityContext();
        try
        {
            var response = await _historyImportApi.EmbyConnectLoginAsync(context, new EmbyConnectLoginRequest
            {
                Username = EmbyConnectUsername,
                Password = EmbyConnectPassword,
            });
            if (!_historyImportApi.IsCurrentIdentityContext(context)) return;
            EmbyConnectSessionId = response.ConnectSessionId;
            EmbyConnectServers.Clear();
            foreach (var server in response.Servers)
                EmbyConnectServers.Add(server);
            SelectedEmbyConnectServer = EmbyConnectServers.FirstOrDefault();
            ShowStatus($"Found {response.Servers.Count} Emby server(s)");
        }
        catch (Exception ex)
        {
            if (_historyImportApi.IsCurrentIdentityContext(context)) ErrorMessage = $"Emby Connect login failed: {ex.DisplayMessage()}";
        }
        finally
        {
            EmbyConnectLoginPending = false;
        }
    }

    /// <summary>Start the Plex OAuth PIN flow: create a pin, open the browser,
    /// then poll server for authentication up to ~2 minutes.</summary>
    [RelayCommand]
    private async Task PlexAuthStartAsync()
    {
        if (PlexAuthPending) return;
        PlexAuthPending = true;
        PlexAuthError = null;
        PlexAuthStatus = "Requesting PIN...";
        // Settings stays cached across profile and server changes; an approval
        // still pending then belongs to the previous account.
        var context = _historyImportApi.CaptureIdentityContext();
        // Official #6922: a failure before the browser opens failed to start the
        // sign-in, a later one failed to finish it.
        var approvalOpened = false;
        try
        {
            var pinResponse = await _historyImportApi.PlexAuthPinAsync(context);
            if (!_historyImportApi.IsCurrentIdentityContext(context)) { PlexAuthStatus = ""; return; }
            PlexSessionId = pinResponse.SessionId;
            PlexAuthStatus = $"Waiting for approval in browser (PIN: {pinResponse.PinCode})";

            if (!ExternalBrowserUrlPolicy.TryGetSafeUri(pinResponse.AuthUrl, out var approvalUri))
            {
                PlexAuthStatus = "";
                PlexAuthError = "The server returned an invalid Plex approval URL.";
                return;
            }

            _openHistoryImportApproval(approvalUri);
            approvalOpened = true;

            // Poll for completion every 2s for up to 2 minutes.
            for (int i = 0; i < 60; i++)
            {
                await Task.Delay(2000);
                if (!_historyImportApi.IsCurrentIdentityContext(context)) { PlexAuthStatus = ""; return; }
                var checkResponse = await _historyImportApi.PlexAuthCheckAsync(context, new PlexCheckRequest { SessionId = pinResponse.SessionId });
                if (!_historyImportApi.IsCurrentIdentityContext(context)) { PlexAuthStatus = ""; return; }
                if (checkResponse.Authenticated)
                {
                    PlexAuthStatus = "Connected";
                    PlexOAuthServers.Clear();
                    if (checkResponse.Servers != null)
                        foreach (var server in checkResponse.Servers)
                            PlexOAuthServers.Add(server);
                    SelectedPlexOAuthServer = PlexOAuthServers.FirstOrDefault();
                    return;
                }
            }
            PlexAuthStatus = "";
            PlexAuthError = "Timed out waiting for Plex approval. Try again.";
        }
        catch (Exception ex)
        {
            PlexAuthStatus = "";
            System.Diagnostics.Debug.WriteLine($"Plex sign-in failed: {ex}");
            if (_historyImportApi.IsCurrentIdentityContext(context))
                PlexAuthError = ApiProblemText.Failure(ex, approvalOpened
                    ? AppStrings.Get("web.settings.historyImport.plexError.finishFailed", fallback: "Failed to finish Plex sign-in")
                    : AppStrings.Get("web.settings.historyImport.plexError.startFailed", fallback: "Failed to start Plex sign-in"));
        }
        finally
        {
            PlexAuthPending = false;
        }
    }

    /// <summary>True when the Start Import button should be enabled for the
    /// current source + mode + profile selection. Mirrors the WebUI canStart
    /// logic in HistoryImportSettings.utils.ts.</summary>
    public bool CanStartImport
    {
        get
        {
            if (string.IsNullOrEmpty(ImportProfileId)) return false;
            return ImportSourceType switch
            {
                "emby" => EffectiveImportEmbyMode switch
                {
                    "connect" => !string.IsNullOrEmpty(EmbyConnectSessionId)
                                 && SelectedEmbyConnectServer != null,
                    "direct"  => HistoryImportRules.CanStartEmbyDirect(EmbyServerUrl, EmbyDirectUsername),
                    "saved"   => SelectedEmbySavedSource != null
                                 && !string.IsNullOrWhiteSpace(EmbySavedUsername)
                                 && !string.IsNullOrWhiteSpace(EmbySavedPassword),
                    _ => false,
                },
                "plex" => ImportPlexMode switch
                {
                    "oauth" => SelectedPlexOAuthServer != null,
                    "saved" => SelectedPlexSavedSource != null
                                && !string.IsNullOrWhiteSpace(PlexSavedToken),
                    _ => false,
                },
                "jellyfin" => !string.IsNullOrWhiteSpace(JellyfinServerUrl)
                              && !string.IsNullOrWhiteSpace(JellyfinUsername)
                              && !string.IsNullOrWhiteSpace(JellyfinPassword),
                _ => false,
            };
        }
    }

    // Re-raise CanStartImport when any of its dependencies change.
    partial void OnImportSourceTypeChanged(string oldValue, string newValue)
    {
        OnPropertyChanged(nameof(CanStartImport));
        ClearSettledStartError(HistoryImportRules.FormScope(oldValue, EffectiveImportEmbyMode, ImportPlexMode), CurrentImportFormScope);
    }
    partial void OnImportEmbyModeChanged(string oldValue, string newValue)
    {
        OnPropertyChanged(nameof(EffectiveImportEmbyMode));
        OnPropertyChanged(nameof(CanStartImport));
        ClearSettledStartError(HistoryImportRules.FormScope(ImportSourceType, HistoryImportRules.EffectiveEmbyMode(oldValue, SupportsEmbyDirect), ImportPlexMode), CurrentImportFormScope);
    }
    partial void OnImportPlexModeChanged(string oldValue, string newValue)
    {
        OnPropertyChanged(nameof(CanStartImport));
        ClearSettledStartError(HistoryImportRules.FormScope(ImportSourceType, EffectiveImportEmbyMode, oldValue), CurrentImportFormScope);
    }
    partial void OnEmbyServerUrlChanged(string value) { OnPropertyChanged(nameof(CanStartImport)); OnPropertyChanged(nameof(EmbyServerUrlInvalid)); }
    partial void OnEmbyDirectUsernameChanged(string value) => OnPropertyChanged(nameof(CanStartImport));
    partial void OnImportProfileIdChanged(string value) => OnPropertyChanged(nameof(CanStartImport));
    partial void OnEmbyConnectSessionIdChanged(string? value) => OnPropertyChanged(nameof(CanStartImport));
    partial void OnSelectedEmbyConnectServerChanged(HistoryImportConnectServer? value) => OnPropertyChanged(nameof(CanStartImport));
    partial void OnSelectedEmbySavedSourceChanged(HistoryImportSource? value) => OnPropertyChanged(nameof(CanStartImport));
    partial void OnEmbySavedUsernameChanged(string value) => OnPropertyChanged(nameof(CanStartImport));
    partial void OnEmbySavedPasswordChanged(string value) => OnPropertyChanged(nameof(CanStartImport));
    partial void OnSelectedPlexOAuthServerChanged(PlexServer? value) => OnPropertyChanged(nameof(CanStartImport));
    partial void OnSelectedPlexSavedSourceChanged(HistoryImportSource? value) => OnPropertyChanged(nameof(CanStartImport));
    partial void OnPlexSavedTokenChanged(string value) => OnPropertyChanged(nameof(CanStartImport));
    partial void OnJellyfinServerUrlChanged(string value) => OnPropertyChanged(nameof(CanStartImport));
    partial void OnJellyfinUsernameChanged(string value) => OnPropertyChanged(nameof(CanStartImport));
    partial void OnJellyfinPasswordChanged(string value) => OnPropertyChanged(nameof(CanStartImport));

    /// <summary>Kick off a new import run using the currently-configured source + mode.</summary>
    [RelayCommand]
    private async Task StartImportAsync()
    {
        if (IsImporting || !CanStartImport) return;
        var context = _historyImportApi.CaptureContext();
        var actor = _authService.SelectedProfile ?? new Profile { Id = _authService.SelectedProfileId ?? "" };
        var target = HistoryImportScope.Target(_authService.CurrentUser, actor, ImportProfileId);
        if (string.IsNullOrEmpty(target)) { ErrorMessage = "Select an acting profile before importing."; return; }
        IsImporting = true;
        ErrorMessage = null;
        var submitScope = CurrentImportFormScope;
        _importStartErrorScope = submitScope;
        ImportStartError = null;
        var submitted = (Direct: EmbyDirectPassword, Saved: EmbySavedPassword, Token: PlexSavedToken, Jellyfin: JellyfinPassword);
        try
        {
            var request = new CreateHistoryImportRunRequest
            {
                ProfileId = target,
                Source = ImportSourceType,
            };

            switch (ImportSourceType)
            {
                case "emby" when EffectiveImportEmbyMode == "connect":
                    request.ConnectSessionId = EmbyConnectSessionId;
                    request.ServerId = SelectedEmbyConnectServer?.ServerId;
                    break;

                case "emby" when EffectiveImportEmbyMode == "direct":
                    // Direct sign-in (official: emby_base_url, username and password; no Connect session and no saved source). Trim the address and
                    // the name, keep the password exactly as typed (an Emby account may have none).
                    request.EmbyBaseUrl = EmbyServerUrl.Trim();
                    request.Username = EmbyDirectUsername.Trim();
                    request.Password = EmbyDirectPassword;
                    break;

                case "emby" when EffectiveImportEmbyMode == "saved":
                    request.SourceId = SelectedEmbySavedSource?.Id;
                    request.Username = EmbySavedUsername;
                    request.Password = EmbySavedPassword;
                    break;

                case "plex" when ImportPlexMode == "oauth":
                    // Plex OAuth mode: WebUI sends plex_session_id + plex_server_id per the fresh source.
                    // The server then exchanges them for a local token.
                    request.PlexSessionId = PlexSessionId;
                    request.PlexServerId = SelectedPlexOAuthServer?.ClientIdentifier;
                    break;

                case "plex" when ImportPlexMode == "saved":
                    request.SourceId = SelectedPlexSavedSource?.Id;
                    request.PlexToken = PlexSavedToken;
                    break;

                case "jellyfin":
                    request.JellyfinBaseUrl = JellyfinServerUrl.Trim();
                    request.JellyfinUsername = JellyfinUsername;
                    request.JellyfinPassword = JellyfinPassword;
                    break;
            }

            var run = await HistoryImportStart.CreateAsync(_historyImportApi, request, consumedSession =>
            {
                if (EmbyConnectSessionId != consumedSession) return;
                EmbyConnectSessionId = null;
                SelectedEmbyConnectServer = null;
                EmbyConnectServers.Clear();
                EmbyConnectPassword = "";
            });

            if (!_historyImportApi.IsCurrentContext(context)) return;
            // Display the new run immediately, reusing its row if an event arrived first.
            SelectedRunId = run.Id;
            StoreImportRun(ConfirmImportRun(run));

            // The run took the credentials: clear them, but not what was typed since (a failed start keeps them for correction).
            if (EmbyDirectPassword == submitted.Direct) EmbyDirectPassword = "";
            if (EmbySavedPassword == submitted.Saved) EmbySavedPassword = "";
            if (PlexSavedToken == submitted.Token) PlexSavedToken = "";
            if (JellyfinPassword == submitted.Jellyfin) JellyfinPassword = "";
            ShowStatus("Import started");
        }
        catch (Exception ex)
        {
            if (_historyImportApi.IsCurrentContext(context))
            {
                var message = string.IsNullOrWhiteSpace(ex.DisplayMessage()) ? "Failed to start import" : ex.DisplayMessage();
                // At the form it came from; a request that fails after the admin left that form is told in the page's status line instead.
                if (submitScope == CurrentImportFormScope) ImportStartError = message;
                else ErrorMessage = $"Failed to start import: {message}";
            }
        }
        finally
        {
            IsImporting = false;
            foreach (var id in _unconfirmedImportEvents.Keys.Where(id => !_importRunChecks.ContainsKey(id)).ToArray())
                _unconfirmedImportEvents.Remove(id);
        }
    }

    private async Task ReadImportCapabilityAsync(ApiRequestContext context)
    {
        HistoryImportCapability? capability = null;
        try { capability = await _historyImportApi.GetCapabilityAsync(); }
        catch (Exception) { /* an older server, or a failed read: direct server URLs are not offered */ }
        if (_historyImportApi.IsCurrentContext(context)) ImportCapability = capability;
    }

    /// <summary>Load saved sources + recent runs + available profiles. Called when
    /// the Import tab is first shown.</summary>
    [RelayCommand]
    public async Task LoadImportTabAsync()
    {
        if (IsLoadingImportSources) return;
        var (context, authority) = _historyImportApi.CaptureRunContext();
        if (_importContext != context)
        {
            if (_importRunAuthority != authority)
            {
                _importRunAuthority = authority;
                _unconfirmedImportEvents.Clear();
                _importRunChecks.Clear();
                _importRunRetryAtMs.Clear();
                ImportRuns.Clear(); DisplayRun = null; SelectedRunId = null;
            }
            UpdateImportRunContext(context);
            ImportProfiles.Clear();
            ImportProfileId = _authService.SelectedProfileId ?? "";
            SelectedEmbySavedSource = null; SelectedPlexSavedSource = null;
            EmbyConnectSessionId = null; EmbyConnectServers.Clear();
            PlexSessionId = null; PlexOAuthServers.Clear();
            ImportCapability = null; ImportStartError = null;
            EmbyServerUrl = ""; EmbyDirectUsername = ""; EmbyDirectPassword = "";
        }
        IsLoadingImportSources = true;
        try
        {
            // Default target profile = currently-selected profile on AuthService
            if (string.IsNullOrEmpty(ImportProfileId) && !string.IsNullOrEmpty(_authService.SelectedProfileId))
                ImportProfileId = _authService.SelectedProfileId;

            // What the server supports (direct Emby server URLs). Read beside the saved sources; a failed read, or a server without it, means unsupported.
            var capabilityRead = ReadImportCapabilityAsync(context);

            // Fetch saved sources (admin-configured).
            try
            {
                var sources = await _historyImportApi.GetImportSourcesAsync();
                if (!_historyImportApi.IsCurrentContext(context)) return;
                AllImportSources.Clear();
                EmbySavedSources.Clear();
                PlexSavedSources.Clear();
                foreach (var s in sources)
                {
                    AllImportSources.Add(s);
                    if (s.SourceType == "emby") EmbySavedSources.Add(s);
                    else if (s.SourceType == "plex") PlexSavedSources.Add(s);
                }
                SelectedEmbySavedSource ??= EmbySavedSources.FirstOrDefault();
                SelectedPlexSavedSource ??= PlexSavedSources.FirstOrDefault();
            }
            catch (Exception ex)
            {
                if (_historyImportApi.IsCurrentContext(context)) ErrorMessage = $"Failed to load saved import sources: {ex.DisplayMessage()}";
            }

            await capabilityRead;
            if (!_historyImportApi.IsCurrentContext(context)) return;

            // Fetch the user's profiles for the import-target dropdown.
            try
            {
                var profilesResp = await _authApi.GetProfilesAsync();
                if (!_historyImportApi.IsCurrentContext(context)) return;
                _importProfileNames = profilesResp.Profiles.ToDictionary(p => p.Id, p => p.Name);
                ImportProfiles.Clear();
                foreach (var p in profilesResp.Profiles.Where(p => CanImportForOthers || p.Id == _authService.SelectedProfileId))
                    ImportProfiles.Add(p);
                if (!ImportProfiles.Any(p => p.Id == ImportProfileId)) ImportProfileId = _authService.SelectedProfileId ?? "";
            }
            catch { /* Non-fatal; dropdown will be empty */ }

            // Fetch recent runs.
            await LoadImportRunsAsync();
        }
        finally
        {
            IsLoadingImportSources = false;
        }
    }

    private ApiRequestContext? CurrentImportRunContext()
    {
        var (context, authority) = _historyImportApi.CaptureRunContext();
        if (_importRunAuthority != authority) return null;
        UpdateImportRunContext(context);
        return context;
    }

    private void UpdateImportRunContext(ApiRequestContext context)
    {
        if (_importContext == context) return;
        _importContext = context;
        // Transport catch-up retires reads, not their owner's retry deadlines or attempt counts.
        foreach (var (id, check) in _importRunChecks) _ = CheckImportRunAsync(context, id, check);
    }

    [RelayCommand]
    private async Task LoadImportRunsAsync()
    {
        if (CurrentImportRunContext() is not { } context) return;
        if (IsLoadingImportRuns)
        {
            // A reconnect may arrive while a pre-disconnect list is still in flight.
            _reloadImportRuns = true;
            return;
        }
        IsLoadingImportRuns = true;
        try
        {
            var atRequestStart = ImportRuns.ToDictionary(run => run.Id);
            if (DisplayRun is { } previousDisplay) atRequestStart.TryAdd(previousDisplay.Id, previousDisplay);
            var runs = await _historyImportApi.GetImportRunsAsync(context);
            if (_importContext != context || !_historyImportApi.IsCurrentContext(context)) return;
            var current = ImportRuns.ToDictionary(run => run.Id);
            var displayed = DisplayRun;
            if (displayed is not null) current.TryAdd(displayed.Id, displayed);
            // A response can predate a start or an event, or page past the selected row.
            var merged = current.Values.Where(run => run.Id == SelectedRunId || _importRunChecks.ContainsKey(run.Id) ||
                !ReferenceEquals(run, atRequestStart.GetValueOrDefault(run.Id))).ToDictionary(run => run.Id);
            foreach (var run in runs)
            {
                var latest = HistoryImportRun.Latest(current.GetValueOrDefault(run.Id), ConfirmImportRun(run),
                    atRequestStart.GetValueOrDefault(run.Id));
                merged[run.Id] = latest;
                if (NeedsImportRunCheck(latest, run)) ScheduleImportRunCheck(context, run.Id);
            }
            if (SelectedRunId is { } selected && atRequestStart.TryGetValue(selected, out var previous) &&
                !previous.IsTerminal && runs.All(run => run.Id != selected))
                ScheduleImportRunCheck(context, selected);
            ImportRuns.Clear();
            foreach (var run in merged.Values.OrderByDescending(CreatedTime)) ImportRuns.Add(run);
            DisplayRun = SelectedRunId is { } id ? merged.GetValueOrDefault(id) : ImportRuns.FirstOrDefault();
        }
        catch (Exception ex)
        {
            if (_historyImportApi.IsCurrentContext(context)) ErrorMessage = $"Failed to load import runs: {ex.DisplayMessage()}";
        }
        finally
        {
            IsLoadingImportRuns = false;
            if (_reloadImportRuns)
            {
                _reloadImportRuns = false;
                _ = LoadImportRunsAsync();
            }
        }
    }

    /// <summary>Merge a live event update for an import run into the view-model
    /// state — updates the recent-runs list and the currently-displayed run if
    /// it matches. Called from the EventChannelClient event handler in the page.</summary>
    public void ApplyImportRunUpdate(HistoryImportRun run)
    {
        if (CurrentImportRunContext() is not { } context ||
            string.IsNullOrEmpty(run.Id) || string.IsNullOrEmpty(run.ProfileId) || run.UserId <= 0 ||
            run.UserId.ToString(System.Globalization.CultureInfo.InvariantCulture) != _authService.CurrentUser?.Id ||
            (!CanImportForOthers && run.ProfileId != _authService.SelectedProfileId)) return;

        var current = FindImportRun(run.Id);
        if (current is null)
        {
            // Admin snapshots span accounts. Only a personal GET or POST can establish a row.
            var previous = _unconfirmedImportEvents.GetValueOrDefault(run.Id);
            if (previous != null && !SameOwner(previous, run)) return;
            _unconfirmedImportEvents[run.Id] = HistoryImportRun.Latest(previous, run);
            ScheduleImportRunCheck(context, run.Id);
            return;
        }
        if (!SameOwner(current, run)) return;
        run.Cancelable = current.Cancelable == true && !run.IsTerminal;
        var latest = StoreImportRun(run);
        if (NeedsImportRunCheck(latest, run)) ScheduleImportRunCheck(context, run.Id);
    }

    private static bool NeedsImportRunCheck(HistoryImportRun latest, HistoryImportRun incoming) =>
        !latest.IsTerminal && (latest.Status, incoming.Status) is ("running", "queued") or ("queued", "running");

    private static bool SameOwner(HistoryImportRun a, HistoryImportRun b) => a.UserId == b.UserId && a.ProfileId == b.ProfileId;

    private HistoryImportRun ConfirmImportRun(HistoryImportRun run)
    {
        if (!_unconfirmedImportEvents.Remove(run.Id, out var early) || !SameOwner(run, early)) return run;
        early.Cancelable = run.Cancelable == true && !early.IsTerminal;
        return HistoryImportRun.Latest(run, early);
    }

    private void ScheduleImportRunCheck(ApiRequestContext context, string id)
    {
        if (_importRunChecks.TryGetValue(id, out var check))
        {
            check.Pending = true;
            return;
        }
        check = new ImportRunCheck();
        _importRunChecks.Add(id, check);
        _ = CheckImportRunAsync(context, id, check);
    }

    private async Task CheckImportRunAsync(ApiRequestContext context, string id, ImportRunCheck check)
    {
        bool OwnsCheck() => ReferenceEquals(_importRunChecks.GetValueOrDefault(id), check);

        try
        {
            // Collapse a burst into one personal read. An event during the read gets a trailing check.
            do
            {
                // A retired request can extend the cooldown while its replacement is waiting.
                var nowMs = _importRunClock.Elapsed.TotalMilliseconds;
                var deadlineMs = Math.Max(nowMs + (250 << check.Failures), _importRunRetryAtMs.GetValueOrDefault(id));
                var remainingMs = deadlineMs - nowMs;
                do
                {
                    await Task.Delay((int)Math.Min(int.MaxValue, Math.Ceiling(remainingMs)));
                    if (!OwnsCheck() || CurrentImportRunContext() != context) return;
                    deadlineMs = Math.Max(deadlineMs, _importRunRetryAtMs.GetValueOrDefault(id));
                    remainingMs = deadlineMs - _importRunClock.Elapsed.TotalMilliseconds;
                } while (remainingMs > 0);
                _importRunRetryAtMs.Remove(id);
                var before = FindImportRun(id);
                if (before?.IsTerminal == true) return;
                check.Pending = false;
                HistoryImportRun run;
                try
                {
                    run = await _historyImportApi.GetImportRunAsync(context, id);
                }
                catch (Exception ex)
                {
                    if (!OwnsCheck() || CurrentImportRunContext() is not { } activeContext) return;
                    if (ex is ApiException { StatusCode: 429 or 503, RetryAfterSeconds: double seconds } &&
                        seconds > 0 && double.IsFinite(seconds))
                    {
                        var now = _importRunClock.Elapsed.TotalMilliseconds;
                        foreach (var (key, deadline) in _importRunRetryAtMs)
                            if (deadline <= now) _importRunRetryAtMs.Remove(key);
                        _importRunRetryAtMs[id] = Math.Max(_importRunRetryAtMs.GetValueOrDefault(id), now + seconds * 1000);
                    }
                    if (activeContext != context) return;
                    // Keep buffered events private through two retries. A new event always gets its trailing read.
                    if (!check.Pending && (check.Failures >= 2 ||
                        ex is ApiException { StatusCode: >= 400 and < 500 and not (408 or 429) })) return;
                    check.Failures = Math.Min(check.Failures + 1, 2);
                    check.Pending = true;
                    continue;
                }
                if (!OwnsCheck() || CurrentImportRunContext() != context || run.Id != id) return;
                check.Failures = 0;
                var current = FindImportRun(id);
                if (current?.IsTerminal == true) return;
                var owner = current ?? _unconfirmedImportEvents.GetValueOrDefault(id);
                if (owner == null || !SameOwner(owner, run)) return;
                var latest = StoreImportRun(ConfirmImportRun(run), before);
                if (latest.IsTerminal) return;
                if (NeedsImportRunCheck(latest, run)) check.Pending = true;
            } while (check.Pending);
        }
        catch (Exception) { /* Best effort: an unconfirmed event is not proof of access. */ }
        finally
        {
            // Catch-up may precede the UI snapshot. Leave the check and its buffered event
            // with the replacement task if the same authority has a newer transport.
            if (OwnsCheck() && (CurrentImportRunContext() is not { } active || active == context))
            {
                _importRunChecks.Remove(id);
                if (!IsImporting) _unconfirmedImportEvents.Remove(id);
            }
        }
    }

    private HistoryImportRun? FindImportRun(string id) => ImportRuns.FirstOrDefault(run => run.Id == id)
        ?? (DisplayRun?.Id == id ? DisplayRun : null);

    private static DateTimeOffset CreatedTime(HistoryImportRun run) =>
        DateTimeOffset.TryParse(run.CreatedAt, out var time) ? time : DateTimeOffset.MinValue;

    private HistoryImportRun StoreImportRun(HistoryImportRun incoming, HistoryImportRun? atRequestStart = null)
    {
        var current = FindImportRun(incoming.Id);
        var existingIdx = current == null ? -1 : ImportRuns.IndexOf(current);
        var latest = HistoryImportRun.Latest(current, incoming, atRequestStart);
        if (existingIdx < 0)
        {
            var created = CreatedTime(latest);
            ImportRuns.Insert(ImportRuns.TakeWhile(row => CreatedTime(row) > created).Count(), latest);
        }
        else if (!ReferenceEquals(current, latest)) ImportRuns[existingIdx] = latest;

        // Update display run when it's the one being tracked.
        if (SelectedRunId == latest.Id) DisplayRun = latest;
        else if (SelectedRunId == null && ImportRuns.Count > 0) DisplayRun = ImportRuns[0];
        return latest;
    }

    /// <summary>Manually pick a historical run from the list to show in the summary card.</summary>
    public void SelectRunForDisplay(HistoryImportRun run)
    {
        SelectedRunId = run.Id;
        DisplayRun = run;
    }

    // ===== Plugin Settings =====

    public ObservableCollection<PluginSettingsSummary> PluginSettingsList { get; } = [];

    /// <summary>Maps installation ID to current values for editing.</summary>
    public Dictionary<int, Dictionary<string, string>> PluginSettingsValues { get; } = new();

    [ObservableProperty]
    private bool _isLoadingPlugins;

    [RelayCommand]
    private async Task LoadPluginSettingsAsync()
    {
        if (IsLoadingPlugins) return;
        IsLoadingPlugins = true;
        try
        {
            var response = await _settingsApi.GetPluginSettingsListAsync();
            PluginSettingsList.Clear();
            PluginSettingsValues.Clear();
            foreach (var installation in response.Installations)
            {
                if (installation.UserConfigSchema.Count > 0)
                {
                    PluginSettingsList.Add(installation);
                    // Load existing values
                    try
                    {
                        var detail = await _settingsApi.GetPluginSettingsAsync(installation.Id);
                        PluginSettingsValues[installation.Id] = new Dictionary<string, string>(detail.Values);
                    }
                    catch
                    {
                        PluginSettingsValues[installation.Id] = new Dictionary<string, string>();
                    }
                }
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Failed to load plugin settings: {ex.DisplayMessage()}";
        }
        finally
        {
            IsLoadingPlugins = false;
        }
    }

    [RelayCommand]
    private async Task SavePluginSettingsAsync(int installationId)
    {
        try
        {
            if (PluginSettingsValues.TryGetValue(installationId, out var values))
            {
                await _settingsApi.UpdatePluginSettingsAsync(installationId, new UpdatePluginSettingsRequest { Values = values });
                ShowStatus("Plugin settings saved");
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Failed to save plugin settings: {ex.DisplayMessage()}";
        }
    }
}
