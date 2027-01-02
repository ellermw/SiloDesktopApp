using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Core.Api;

public static class SubtitleSelectionSettings
{
    public const string LanguageKey = "playback.subtitle_language";
    public const string ModeKey = "playback.subtitle_mode";
    public const string ForcedKey = "playback.show_forced_subtitles";
    public const string FallbackMember = "subtitle_fallback_language";
    public const string FallbackKey = "playback." + FallbackMember;

    public static bool SupportsFallback(SettingsContractCapabilities? capabilities) =>
        capabilities is { ApiVersion: 1, Revision: >= 40, SupportsBatchedEffective: true };

    public static IReadOnlyList<string> LanguageSuggestions(ContractEffectiveSettingEntry? entry) =>
        entry?.SuggestedValues?.Where(SubtitleAutoSelect.IsConcreteLanguage).ToArray() ?? [];

    public static string SubtitleLanguageLabel(string tag)
    {
        var canonical = tag.Replace('_', '-');
        var exact = MediaLanguageCatalog.All.FirstOrDefault(language =>
            string.Equals(language.Code, canonical, StringComparison.OrdinalIgnoreCase));
        if (exact != null) return exact.Label;
        var label = MediaLanguageCatalog.Label(tag);
        return string.Equals(label, tag, StringComparison.OrdinalIgnoreCase) ? tag : $"{label} ({tag})";
    }

    public static bool NeedsLanguage(string mode, string? language) =>
        (mode is "auto" or "always") && !SubtitleAutoSelect.IsConcreteLanguage(language);

    public static bool LanguageUnused(string mode) => mode == "off";

    public static bool FallbackUnused(string mode, string? language) =>
        LanguageUnused(mode) || !SubtitleAutoSelect.IsConcreteLanguage(language);

    // The source identifies a stored library null, which looks identical to an
    // inherited null if only the effective JSON value is inspected.
    public static string LibraryChoice(ContractEffectiveSettingEntry? entry) =>
        entry is { Source: "profile_library" } ? NullOrTag(entry.Value) : "";

    private static string NullOrTag(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } tag ? tag : "none";
}

public partial class SettingsApi
{
    private sealed class LibrarySubtitleContexts
    {
        [JsonPropertyName("items")] public List<LibrarySubtitleContext> Items { get; set; } = [];
    }

    private sealed class LibrarySubtitleContext
    {
        [JsonPropertyName("context_id")] public string Id { get; set; } = "";
        [JsonPropertyName("settings")] public List<ContractEffectiveSettingEntry> Settings { get; set; } = [];
    }

    // A stored tag such as "und" still identifies an editable setting, not a missing response.
    private static bool ValidSubtitleFallback(ContractEffectiveSettingEntry? entry) =>
        entry is { Key: SubtitleSelectionSettings.FallbackKey } && !string.IsNullOrWhiteSpace(entry.Source) &&
        (entry.Value.ValueKind == JsonValueKind.Null || entry.Value.ValueKind == JsonValueKind.String &&
            entry.Value.GetString() is { } tag && MediaLanguageCatalog.IsLanguageTag(tag));

    public async Task<ContractEffectiveSettingEntry?> GetProfileSubtitleFallbackAsync(
        ApiRequestContext context, SettingsContractCapabilities? capabilities, CancellationToken ct = default)
    {
        if (!SubtitleSelectionSettings.SupportsFallback(capabilities)) return null;
        var result = await GetContractEffectiveSettingsAsync(context, [SubtitleSelectionSettings.FallbackKey], ct: ct);
        return result?.Settings?.FirstOrDefault(ValidSubtitleFallback);
    }

    public async Task<Dictionary<int, ContractEffectiveSettingEntry>> GetLibrarySubtitleFallbacksAsync(
        ApiRequestContext context, SettingsContractCapabilities? capabilities, IEnumerable<int> libraryIds,
        CancellationToken ct = default)
    {
        var result = new Dictionary<int, ContractEffectiveSettingEntry>();
        if (!SubtitleSelectionSettings.SupportsFallback(capabilities)) return result;
        foreach (var ids in libraryIds.Distinct().Chunk(100))
        {
            var contexts = ids.ToDictionary(id => id.ToString(CultureInfo.InvariantCulture));
            var response = await client.SendRequestAsync<LibrarySubtitleContexts>(context, HttpMethod.Post,
                "/api/v2/settings/values/effective", new
                {
                    keys = new[] { SubtitleSelectionSettings.FallbackKey },
                    contexts = contexts.Keys.Select(id => new { context_id = id, library_id = id }).ToArray(),
                }, ct);
            foreach (var entry in response?.Items ?? [])
                if (entry?.Id is { Length: > 0 } contextId && contexts.TryGetValue(contextId, out var id) &&
                    entry.Settings?.FirstOrDefault(ValidSubtitleFallback) is { } fallback &&
                    (fallback.LibraryId == null || fallback.LibraryId == id))
                    result[id] = fallback;
        }
        return result;
    }

    public async Task SaveLibrarySubtitleFallbackAsync(ApiIdentityContext owner, int libraryId, string choice,
        SettingsContractCapabilities? capabilities, CancellationToken ct = default)
    {
        if (!SubtitleSelectionSettings.SupportsFallback(capabilities))
            throw new InvalidOperationException("The server does not support a fallback subtitle language.");
        if (choice is not ("" or "none") && !SubtitleAutoSelect.IsConcreteLanguage(choice))
            throw new ArgumentException("Choose a fallback subtitle language.", nameof(choice));
        var path = $"/api/v2/settings/values/{SubtitleSelectionSettings.FallbackKey}?scope=profile_library&library_id={libraryId}";
        if (choice.Length == 0)
        {
            try { await client.SendIdentityBoundNoContentAsync(owner, HttpMethod.Delete, path, null, ct); }
            catch (ApiException ex) when (ex.StatusCode == 404) { }
        }
        else
        {
            await client.SendIdentityBoundRequestAsync<ContractEffectiveSettingEntry>(owner, HttpMethod.Put, path,
                new Dictionary<string, object?> { ["value"] = choice == "none" ? null : choice }, ct);
        }
    }

    public async Task SaveAlwaysOnSubtitlesAsync(SettingsRequestContext owner, SettingsContractCapabilities? capabilities,
        string language, int? libraryId, bool clearDeviceLanguage = false, bool clearDeviceMode = false,
        CancellationToken ct = default)
    {
        if (!IsCurrentSettingsContext(owner) || owner.Request.ProfileId is not { Length: > 0 } profileId)
            throw new OperationCanceledException("The subtitle settings owner changed.", ct);
        if (!SubtitleAutoSelect.IsConcreteLanguage(language))
            throw new ArgumentException("Choose a subtitle language.", nameof(language));

        var request = owner.Request;
        if (capabilities is { ApiVersion: 1, SupportsBatchedWrites: true })
        {
            Dictionary<string, object?> Entry(string key)
            {
                var entry = new Dictionary<string, object?>
                {
                    ["key"] = key,
                    ["scope"] = libraryId.HasValue ? "profile_library" : "profile",
                    ["profile_id"] = profileId,
                };
                if (libraryId.HasValue) entry["library_id"] = libraryId.Value.ToString(CultureInfo.InvariantCulture);
                return entry;
            }

            var languageEntry = Entry(SubtitleSelectionSettings.LanguageKey);
            languageEntry["value"] = language;
            var modeEntry = Entry(SubtitleSelectionSettings.ModeKey);
            modeEntry["value"] = "always";
            var entries = new List<Dictionary<string, object?>> { languageEntry, modeEntry };
            void AddDeviceClear(string key)
            {
                var entry = Entry(key);
                entry["scope"] = "profile_device";
                if (!string.IsNullOrEmpty(owner.DeviceId)) entry["device_id"] = owner.DeviceId;
                entry["delete"] = true;
                entries.Add(entry);
            }
            if (!libraryId.HasValue && clearDeviceLanguage) AddDeviceClear(SubtitleSelectionSettings.LanguageKey);
            if (!libraryId.HasValue && clearDeviceMode) AddDeviceClear(SubtitleSelectionSettings.ModeKey);
            await client.SendNoContentRequestAsync(request, HttpMethod.Put, "/api/v2/settings/values/batch",
                new { entries }, ct);
            return;
        }

        // The older endpoints already accepted both fields together.
        var pair = new { subtitle_language = language, subtitle_mode = "always" };
        if (libraryId.HasValue)
        {
            await client.SendNoContentRequestAsync(request, HttpMethod.Patch, $"/api/v2/library-playback-prefs/{libraryId}", pair, ct);
            return;
        }

        await client.SendNoContentRequestAsync(request, HttpMethod.Patch,
            $"/api/v2/profiles/{Uri.EscapeDataString(profileId)}", pair, ct);
        try
        {
            if (clearDeviceLanguage) await ClearMissingSettingAsync(request, SubtitleSelectionSettings.LanguageKey, "profile_device", ct);
            if (clearDeviceMode) await ClearMissingSettingAsync(request, SubtitleSelectionSettings.ModeKey, "profile_device", ct);
        }
        catch (ApiException error)
        {
            // On the legacy route a refusal of the follow-up clear does not
            // mean the paired profile fields failed. The caller must read back.
            throw new InvalidOperationException("The profile was saved, but the device override could not be cleared.", error);
        }
    }
}
