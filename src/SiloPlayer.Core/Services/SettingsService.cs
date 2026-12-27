using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using SiloPlayer.Core.Models;

namespace SiloPlayer.Core.Services;

public class SettingsService
{
    public const double AudiobookRateMinimum = 0.5;
    public const double AudiobookRateMaximum = 3;
    public const double AudiobookRateStep = 0.05;
    private const int MaximumRememberedAudiobookRates = 50;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };

    private readonly string _filePath;
    private readonly object _lock = new();
    private AppSettings? _cached;
    private bool _savedBolderText;
    private long _textWeightRevision;
    private readonly object _fileLock = new();
    private long _snapshotRevision;
    private long _writtenRevision;
    // What one person chose or left here, by JSON name, as it stood when an administrator started viewing as an account.
    private JsonObject? _heldPersonal;
    private static readonly string[] PersonalSettings =
    [
        nameof(AppSettings.LastProfileId), nameof(AppSettings.LastAppLanguageOverride), nameof(AppSettings.HiddenLibraryIds),
        nameof(AppSettings.HomeBannerProfiles), nameof(AppSettings.LiveGuideProfiles), nameof(AppSettings.HomeOnNowPlaces),
        nameof(AppSettings.UiDateFormat), nameof(AppSettings.UiTimeFormat), nameof(AppSettings.UiTextScale),
        nameof(AppSettings.UiTextWeight), nameof(AppSettings.UiHighContrast),
    ];

    public event Action? TextWeightChanged;

    public SettingsService(string appDataDir)
    {
        Directory.CreateDirectory(appDataDir);
        _filePath = Path.Combine(appDataDir, "settings.json");
    }

    public AppSettings Load()
    {
        lock (_lock)
        {
            if (_cached != null)
                return _cached;

            if (!File.Exists(_filePath))
            {
                _cached = new AppSettings();
                return _cached;
            }
            try
            {
                var json = File.ReadAllText(_filePath);
                _cached = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
                RestoreMissingCollections(_cached);
                _savedBolderText = _cached.UiTextWeight == "strong";
            }
            catch (JsonException)
            {
                // A truncated or hand-damaged file must not stop every service
                // that reads preferences at startup. Keep it for diagnosis.
                QuarantineCorruptFile();
                _cached = new AppSettings();
            }
            return _cached;
        }
    }

    // A file can be valid JSON and still say "servers": null or hold a null entry (hand editing,
    // another tool). The serializer then replaces the collection the model starts with, and the
    // first reader at startup threw on every launch. Everything else the file says is kept.
    private static void RestoreMissingCollections(AppSettings settings)
    {
        settings.Servers ??= [];
        settings.Servers.RemoveAll(server => server is null);
        foreach (var server in settings.Servers)
        {
            server.Url ??= "";
            server.Name ??= "";
        }
        settings.HiddenLibraryIds ??= [];
        settings.HomeBannerProfiles ??= [];
        settings.HomeBannerProfiles.RemoveAll(key => key is null);
        settings.LiveGuideProfiles ??= [];
        settings.LiveGuideProfiles.RemoveAll(profile => profile?.Key is null);
        settings.HomeOnNowPlaces ??= [];
        foreach (var key in settings.HomeOnNowPlaces.Where(places => places.Value is null).Select(places => places.Key).ToList())
            settings.HomeOnNowPlaces.Remove(key);
        settings.ArtworkLadders ??= [];
        foreach (var key in settings.ArtworkLadders.Where(server => server.Value is not { SlotWidthParams: not null, Widths: not null }).Select(server => server.Key).ToList())
            settings.ArtworkLadders.Remove(key);
        settings.AudiobookPlaybackRates ??= [];
        foreach (var key in settings.AudiobookPlaybackRates.Where(rate => rate.Value is null).Select(rate => rate.Key).ToList())
            settings.AudiobookPlaybackRates.Remove(key);
        settings.TasteSeedDismissedProfileIds ??= [];
        settings.TasteSeedDismissedProfileIds.RemoveAll(id => id is null);
        settings.TasteSeedBannerDismissedProfileIds ??= [];
        settings.TasteSeedBannerDismissedProfileIds.RemoveAll(id => id is null);
        settings.AdminNavOpenTopics ??= [];
        settings.SidebarPinImports ??= [];
        settings.SidebarPinImportProgress ??= [];
        foreach (var progress in settings.SidebarPinImportProgress.Values)
            if (progress != null) progress.Excluded ??= [];
    }

    /// <summary>
    /// From here on the personal choices (last profile, language, text size and what each profile left on Home and Live) belong to
    /// the account an administrator is viewing as: they apply while the app runs and are never written. The file keeps the
    /// administrator's, so a restart finds those. Settings of this PC are saved as usual.
    /// </summary>
    public void HoldPersonalChoices()
    {
        lock (_lock)
        {
            if (_heldPersonal != null) return;
            var current = JsonSerializer.SerializeToNode(Load(), JsonOptions)!.AsObject();
            _heldPersonal = [];
            foreach (var name in PersonalSettings.Select(JsonNamingPolicy.CamelCase.ConvertName))
                _heldPersonal[name] = current[name]?.DeepClone();
        }
    }

    /// <summary>Puts the held choices back. True when they were held.</summary>
    public bool RestorePersonalChoices()
    {
        lock (_lock)
        {
            if (_heldPersonal is not { } held) return false;
            var kept = held.Deserialize<AppSettings>(JsonOptions)!;
            RestoreMissingCollections(kept);
            _heldPersonal = null;
            var settings = Load();
            foreach (var property in PersonalSettings.Select(name => typeof(AppSettings).GetProperty(name)!))
                property.SetValue(settings, property.GetValue(kept));
            return true;
        }
    }

    private string Serialize(AppSettings settings)
    {
        if (_heldPersonal is not { } held) return JsonSerializer.Serialize(settings, JsonOptions);
        var written = JsonSerializer.SerializeToNode(settings, JsonOptions)!.AsObject();
        foreach (var (name, value) in held) written[name] = value?.DeepClone();
        return written.ToJsonString(JsonOptions);
    }

    public void Save(AppSettings settings)
    {
        var (json, revision, bolderText, _) = TakeSnapshot(settings);
        if (!WriteIfNewest(json, revision)) return;

        bool weightChanged;
        lock (_lock)
            weightChanged = NoteSavedTextWeight(revision, bolderText);
        if (weightChanged) TextWeightChanged?.Invoke();
    }

    /// <summary>
    /// Saves like <see cref="Save"/>, but only takes the snapshot on the calling thread; the disk
    /// write and its flush run on a background thread. For frequent, low-stakes values (the player
    /// volume) changed from the UI thread. A later save always wins: an older snapshot that reaches
    /// the disk step after a newer one is dropped. The task fails if the write fails.
    /// </summary>
    public Task SaveInBackground(AppSettings settings)
    {
        var (json, revision, _, weightChanged) = TakeSnapshot(settings, noteTextWeight: true);
        if (weightChanged) TextWeightChanged?.Invoke();
        return Task.Run(() => WriteIfNewest(json, revision));
    }

    private (string Json, long Revision, bool BolderText, bool WeightChanged) TakeSnapshot(
        AppSettings settings, bool noteTextWeight = false)
    {
        lock (_lock)
        {
            _cached = settings;
            var json = Serialize(settings);
            var revision = ++_snapshotRevision;
            var bolderText = settings.UiTextWeight == "strong";
            return (json, revision, bolderText, noteTextWeight && NoteSavedTextWeight(revision, bolderText));
        }
    }

    // Called with _lock held. A synchronous write may finish after a newer snapshot has
    // already recorded its weight, including when that newer snapshot did not change it.
    private bool NoteSavedTextWeight(long revision, bool bolderText)
    {
        if (revision <= _textWeightRevision) return false;
        _textWeightRevision = revision;
        var changed = _savedBolderText != bolderText;
        _savedBolderText = bolderText;
        return changed;
    }

    // Snapshots are numbered in the order they were taken. The file lock is separate from the
    // cache lock so a reader on the UI thread never waits for a background flush.
    private bool WriteIfNewest(string json, long revision)
    {
        lock (_fileLock)
        {
            if (revision <= _writtenRevision) return false;
            WriteAtomically(json);
            _writtenRevision = revision;
            return true;
        }
    }

    // Write a complete sibling file, then rename over the original, so a crash
    // or power loss mid-save leaves either the old or the new settings intact.
    private void WriteAtomically(string json)
    {
        var temporary = _filePath + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        using (var writer = new StreamWriter(stream))
        {
            writer.Write(json);
            writer.Flush();
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, _filePath, overwrite: true);
    }

    private void QuarantineCorruptFile()
    {
        try { File.Move(_filePath, _filePath + ".corrupt", overwrite: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public void AddServer(string url, string name)
    {
        url = ServerUrlIdentity.Normalize(url);
        var settings = Load();
        if (settings.Servers.Any(s =>
                string.Equals(ServerUrlIdentity.Normalize(s.Url), url, StringComparison.OrdinalIgnoreCase)))
            return;
        settings.Servers.Add(new ServerEntry { Url = url, Name = name, LastUsed = DateTime.UtcNow });
        Save(settings);
    }

    public void RemoveServer(string url)
    {
        var normalized = ServerUrlIdentity.Normalize(url);
        var settings = Load();
        settings.Servers.RemoveAll(s =>
            string.Equals(ServerUrlIdentity.Normalize(s.Url), normalized, StringComparison.OrdinalIgnoreCase));
        HomeBannerHint.Forget(settings, normalized);
        Tv.LiveGuidePreferences.Forget(settings, normalized);
        HomeOnNow.HomeOnNowHint.Forget(settings, normalized);
        Save(settings);
    }

    public void UpdateLastUsed(string url)
    {
        var normalized = ServerUrlIdentity.Normalize(url);
        var settings = Load();
        var server = settings.Servers.FirstOrDefault(s =>
            string.Equals(ServerUrlIdentity.Normalize(s.Url), normalized, StringComparison.OrdinalIgnoreCase));
        if (server != null)
        {
            server.LastUsed = DateTime.UtcNow;
            Save(settings);
        }
    }

    public double GetAudiobookPlaybackRate(string? contentId)
    {
        if (string.IsNullOrWhiteSpace(contentId))
            return 1;

        lock (_lock)
        {
            var settings = Load();
            if (!settings.AudiobookPlaybackRates.TryGetValue(contentId, out var preference))
                return 1;
            return ClampAudiobookPlaybackRate(preference.Rate);
        }
    }

    public double RememberAudiobookPlaybackRate(string? contentId, double rate)
    {
        var clamped = ClampAudiobookPlaybackRate(rate);
        if (string.IsNullOrWhiteSpace(contentId))
            return clamped;

        lock (_lock)
        {
            var settings = Load();
            settings.AudiobookPlaybackRates[contentId] = new AudiobookRatePreference
            {
                Rate = clamped,
                LastUsedUtc = DateTime.UtcNow,
            };

            foreach (var staleId in settings.AudiobookPlaybackRates
                         .OrderByDescending(entry => entry.Value.LastUsedUtc)
                         .Skip(MaximumRememberedAudiobookRates)
                         .Select(entry => entry.Key)
                         .ToList())
            {
                settings.AudiobookPlaybackRates.Remove(staleId);
            }

            Save(settings);
        }
        return clamped;
    }

    public static double ClampAudiobookPlaybackRate(double rate)
    {
        if (!double.IsFinite(rate))
            return 1;
        var clamped = Math.Clamp(rate, AudiobookRateMinimum, AudiobookRateMaximum);
        return Math.Round(clamped / AudiobookRateStep, MidpointRounding.AwayFromZero) * AudiobookRateStep;
    }
}
