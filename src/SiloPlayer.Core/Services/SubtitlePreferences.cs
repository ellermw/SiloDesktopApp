using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Settings;
using System.Text.Json;

namespace SiloPlayer.Core.Services;

public sealed record SubtitlePreferenceSnapshot(ApiRequestContext Context, SubtitleAppearance Appearance,
    string AppearanceSource, int OffsetMs, string OffsetSource, bool SupportsProfileTiming,
    bool SupportsBrightness = false, SubtitleBrightness? Brightness = null, string? BrightnessSource = null)
{
    public bool IsAppearanceCustomized => AppearanceSource != "default";
    /// <summary>100% for every range when the server has no brightness (older than revision 32) or has not answered for it.</summary>
    public SubtitleBrightness EffectiveBrightness => SupportsBrightness ? Brightness ?? SubtitleBrightness.Default : SubtitleBrightness.Default;
    /// <summary>The server answered for the key (official <c>isReady</c>).</summary>
    public bool IsBrightnessReady => SupportsBrightness && BrightnessSource != null;
    public bool IsBrightnessCustomized => IsBrightnessReady && BrightnessSource != "default";
    /// <summary>The value came from this device's own row, so edits go there (official <c>isDeviceOverride</c>).</summary>
    public bool IsBrightnessDeviceOverride => IsBrightnessReady && BrightnessSource == "profile_device";
}

/// <summary>A brightness value the server stored, and the row it now resolves from.</summary>
public sealed record SubtitleBrightnessResult(SubtitleBrightness Value, string Source);

/// <summary>Profile subtitle defaults, resolved for one captured account/device owner.</summary>
public sealed class SubtitlePreferences(SettingsApi api)
{
    // One SettingsApi owns these lanes. A reservation records explicit intent
    // before a player's debounce, while the gate covers HTTP plus shadow cleanup.
    private readonly object _writeLock = new();
    private readonly Dictionary<(ApiRequestContext Context, string Key), WriteLane> _writes = [];
    internal sealed class WriteLane { internal long Latest; internal readonly SemaphoreSlim Gate = new(1, 1); }
    public sealed class WriteIntent
    {
        internal WriteIntent(ApiRequestContext context, string key, WriteLane lane, long sequence)
            => (Context, Key, Lane, Sequence) = (context, key, lane, sequence);
        internal ApiRequestContext Context { get; }
        internal string Key { get; }
        internal WriteLane Lane { get; }
        internal long Sequence { get; }
    }
    private WriteIntent Reserve(ApiRequestContext context, string key)
    {
        EnsureCurrent(context, default);
        lock (_writeLock)
        {
            if (!_writes.TryGetValue((context, key), out var lane)) _writes[(context, key)] = lane = new();
            return new(context, key, lane, ++lane.Latest);
        }
    }
    public WriteIntent ReserveOffsetIntent(SubtitlePreferenceSnapshot snapshot) => Reserve(snapshot.Context, OffsetKey);
    public bool IsLatestIntent(WriteIntent intent)
    {
        lock (_writeLock) return intent.Sequence == intent.Lane.Latest && api.IsCurrentContext(intent.Context);
    }
    public async Task WaitForOffsetWritesAsync(WriteIntent intent, CancellationToken ct = default)
    {
        EnsureCurrent(intent.Context, ct);
        await intent.Lane.Gate.WaitAsync(ct);
        try { EnsureCurrent(intent.Context, ct); }
        finally { intent.Lane.Gate.Release(); }
    }
    private async Task<bool> MutateAsync(SubtitlePreferenceSnapshot snapshot, string key, Func<Task> write,
        CancellationToken ct, WriteIntent? intent = null)
    {
        EnsureCurrent(snapshot.Context, ct);
        intent ??= Reserve(snapshot.Context, key);
        if (intent.Context != snapshot.Context || intent.Key != key) throw new ArgumentException("Preference intent belongs to another owner or key.", nameof(intent));
        await intent.Lane.Gate.WaitAsync(ct);
        try
        {
            EnsureCurrent(snapshot.Context, ct);
            // A newer surface intent supersedes queued/debounced work. Once
            // dispatched, an accepted write is allowed to settle before the next.
            if (!IsLatestIntent(intent)) return false;
            await write();
            EnsureCurrent(snapshot.Context, ct);
            if (IsLatestIntent(intent)) Publish(snapshot.Context, key, ct);
            return true;
        }
        finally { intent.Lane.Gate.Release(); }
    }
    public const string AppearanceKey = "playback.subtitle_appearance";
    public const string OffsetKey = "player.subtitle_sync_ms";
    /// <summary>Settings contract revision 32 (official #5994).</summary>
    public const string BrightnessKey = "playback.subtitle_brightness";
    public const int BrightnessRevision = 32;
    public static int ClampOffset(int milliseconds) => Math.Clamp(milliseconds, -10000, 10000);

    /// <summary>
    /// Official <c>settingsCapabilitiesSupportKey</c>: the key is read and written only on API version 1 at revision 32 or
    /// newer with batched effective reads. An older server's closed schema refuses the key, so it is never sent there.
    /// </summary>
    public static bool SupportsBrightness(SettingsContractCapabilities? capabilities) =>
        capabilities is { ApiVersion: 1, SupportsBatchedEffective: true } && capabilities.Revision >= BrightnessRevision;

    public async Task<SubtitlePreferenceSnapshot> LoadAsync(ApiRequestContext context, CancellationToken ct = default)
    {
        SettingsContractCapabilities? capabilities;
        try { capabilities = await api.GetContractCapabilitiesAsync(context, ct); }
        catch (ApiException ex) when (ex.StatusCode == 404) { capabilities = null; }
        EnsureCurrent(context, ct);
        var brightness = SupportsBrightness(capabilities);
        string[] keys = brightness ? [AppearanceKey, OffsetKey, BrightnessKey] : [AppearanceKey, OffsetKey];
        var response = await api.GetContractEffectiveSettingsAsync(context, keys, ct: ct);
        EnsureCurrent(context, ct);
        return Read(context, response, capabilities is { ApiVersion: 1, Revision: >= 19 }, brightness);
    }

    public static SubtitlePreferenceSnapshot Read(ApiRequestContext context, ContractEffectiveSettingsResponse response,
        bool supportsProfileTiming, bool supportsBrightness = false)
    {
        var appearance = response.Settings.FirstOrDefault(entry => entry.Key == AppearanceKey);
        var offset = response.Settings.FirstOrDefault(entry => entry.Key == OffsetKey);
        var brightness = supportsBrightness ? response.Settings.FirstOrDefault(entry => entry.Key == BrightnessKey) : null;
        var milliseconds = offset?.Value.ValueKind == JsonValueKind.Number && offset.Value.TryGetInt32(out var value) ? ClampOffset(value) : 0;
        return new(context, SubtitleAppearance.Parse(appearance?.Value.GetRawText()), appearance?.Source ?? "default",
            milliseconds, offset?.Source ?? "default", supportsProfileTiming, supportsBrightness,
            brightness == null ? null : SubtitleBrightness.Parse(brightness.Value), brightness?.Source);
    }

    /// <summary>
    /// Saves the edited ranges (official <c>useSubtitleBrightnessSetting().save</c>). The PUT replaces the whole object and
    /// another client may have changed an untouched range, so the current value is read first. The server picks one whole
    /// row, so the edit goes to the row the effective value came from: a device with its own override keeps it (and its
    /// other ranges); otherwise the profile row. Settings and the player edit one document, so their changes run in order
    /// on one lane and none is dropped.
    /// </summary>
    public Task<SubtitleBrightnessResult> SaveBrightnessAsync(SubtitlePreferenceSnapshot snapshot,
        IReadOnlyDictionary<SubtitleDynamicRange, int> patch, CancellationToken ct = default)
    {
        if (!snapshot.SupportsBrightness) throw new InvalidOperationException("Subtitle brightness is unavailable");
        var edits = patch.ToDictionary(entry => entry.Key, entry => SubtitleBrightness.Clamp(entry.Value));
        return SerializeBrightnessAsync(snapshot.Context, async () =>
        {
            var read = await ReadEffectiveBrightnessAsync(snapshot.Context, ct);
            var scope = read.Source == "profile_device" ? "profile_device" : "profile";
            var next = SubtitleBrightness.Parse(read.Value).Apply(edits);
            await api.SetContractSettingValueAsync(snapshot.Context, BrightnessKey, scope, next.ToWire(), ct: ct);
            return new SubtitleBrightnessResult(next, scope);
        }, ct);
    }

    /// <summary>Clears the profile row and this device's row, then reads what now applies (official <c>reset</c>).</summary>
    public Task<SubtitleBrightnessResult> ResetBrightnessAsync(SubtitlePreferenceSnapshot snapshot, CancellationToken ct = default)
    {
        if (!snapshot.SupportsBrightness) throw new InvalidOperationException("Subtitle brightness is unavailable");
        return SerializeBrightnessAsync(snapshot.Context, async () =>
        {
            await api.ResetProfileDefaultAsync(snapshot.Context, BrightnessKey, ct);
            EnsureCurrent(snapshot.Context, ct);
            var read = await ReadEffectiveBrightnessAsync(snapshot.Context, ct);
            return new SubtitleBrightnessResult(SubtitleBrightness.Parse(read.Value), read.Source);
        }, ct);
    }

    private async Task<ContractEffectiveSettingEntry> ReadEffectiveBrightnessAsync(ApiRequestContext context, CancellationToken ct)
    {
        var response = await api.GetContractEffectiveSettingsAsync(context, [BrightnessKey], ct: ct);
        EnsureCurrent(context, ct);
        return response.Settings.FirstOrDefault(entry => entry.Key == BrightnessKey)
            ?? throw new InvalidOperationException("Subtitle brightness has not loaded");
    }

    private async Task<T> SerializeBrightnessAsync<T>(ApiRequestContext context, Func<Task<T>> change, CancellationToken ct)
    {
        var intent = Reserve(context, BrightnessKey);
        await intent.Lane.Gate.WaitAsync(ct);
        try
        {
            EnsureCurrent(context, ct);
            var result = await change();
            EnsureCurrent(context, ct);
            Publish(context, BrightnessKey, ct);
            return result;
        }
        finally { intent.Lane.Gate.Release(); }
    }

    public async Task SaveAppearanceAsync(SubtitlePreferenceSnapshot snapshot, SubtitleAppearance value, CancellationToken ct = default)
    {
        EnsureCurrent(snapshot.Context, ct);
        using var document = JsonDocument.Parse(value.ToJson());
        await MutateAsync(snapshot, AppearanceKey, () => api.SaveProfileDefaultAsync(snapshot.Context, AppearanceKey,
            document.RootElement.Clone(), snapshot.AppearanceSource == "profile_device", ct), ct);
    }

    public async Task ResetAppearanceAsync(SubtitlePreferenceSnapshot snapshot, CancellationToken ct = default)
    {
        await MutateAsync(snapshot, AppearanceKey, () => api.ResetProfileDefaultAsync(snapshot.Context, AppearanceKey, ct), ct);
    }

    public Task<bool> SaveOffsetAsync(SubtitlePreferenceSnapshot snapshot, int milliseconds, CancellationToken ct = default, WriteIntent? intent = null)
    {
        return MutateAsync(snapshot, OffsetKey, () => snapshot.SupportsProfileTiming
            ? api.SaveProfileDefaultAsync(snapshot.Context, OffsetKey, ClampOffset(milliseconds), snapshot.OffsetSource == "profile_device", ct)
            : api.SetContractSettingValueAsync(snapshot.Context, OffsetKey, "profile_device", ClampOffset(milliseconds), ct: ct), ct, intent);
    }

    public async Task ResetOffsetAsync(SubtitlePreferenceSnapshot snapshot, CancellationToken ct = default)
    {
        await MutateAsync(snapshot, OffsetKey, async () =>
        {
            if (snapshot.SupportsProfileTiming) await api.ResetProfileDefaultAsync(snapshot.Context, OffsetKey, ct);
            else
            {
                try { await api.DeleteContractSettingValueAsync(snapshot.Context, OffsetKey, "profile_device", ct: ct); }
                catch (ApiException ex) when (ex.StatusCode == 404) { }
            }
        }, ct);
    }

    private void Publish(ApiRequestContext context, string key, CancellationToken ct)
    {
        EnsureCurrent(context, ct);
        api.NotifyLocalizedSettingChanged(key);
    }

    private void EnsureCurrent(ApiRequestContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!api.IsCurrentContext(context)) throw new OperationCanceledException("The subtitle preference owner changed.", ct);
    }
}
