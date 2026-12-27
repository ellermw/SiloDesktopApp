using System.Text.Json;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models;
using SiloPlayer.Core.Models.Settings;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Services;

/// <summary>
/// Resolves Silo's revision-5 navigation/card contract for the native desktop
/// family. The service fails closed on older servers and keeps the server value
/// authoritative; callers only use native defaults when the contract says the
/// effective value is null.
/// </summary>
public sealed class UICustomizationService(SettingsApi settingsApi)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly object _stateGate = new();
    private long _loadedGeneration;
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private bool _loaded;
    private ApiRequestContext _loadedContext;
    private ApiIdentityContext _acceptedIdentity;
    private long _generation;
    private long _writeEpoch;

    public bool IsSupported { get; private set; }
    public bool IsUnavailable { get; private set; }
    public CardPresentation CardPresentation { get; private set; } = CardPresentation.Default;
    public string CardPresentationSource { get; private set; } = "default";
    public PrimaryMenuDocument? PrimaryMenu { get; private set; }
    public string PrimaryMenuSource { get; private set; } = "default";
    public NavigationShortcutDocument Shortcuts { get; private set; } = new();

    public event EventHandler? Changed;

    public void Invalidate()
    {
        lock (_stateGate)
        {
            Interlocked.Increment(ref _generation);
            _loaded = false;
        }
    }

    private bool IsCurrent(ApiRequestContext context, long generation) =>
        generation == Volatile.Read(ref _generation) && settingsApi.IsCurrentContext(context);

    private bool IsCurrent(ApiRequestContext context, long generation, long writeEpoch) =>
        writeEpoch == Volatile.Read(ref _writeEpoch) && IsCurrent(context, generation);

    public async Task EnsureLoadedAsync(CancellationToken cancellationToken = default)
    {
        if (IsLoadedForCurrentContext()) return;
        await RefreshAsync(settingsApi.CaptureContext(), Volatile.Read(ref _generation), cancellationToken,
            onlyIfNeeded: true).ConfigureAwait(false);
    }

    private bool IsLoadedForCurrentContext()
    {
        lock (_stateGate)
            return _loaded && _loadedGeneration == _generation && settingsApi.IsCurrentContext(_loadedContext);
    }

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
        => await RefreshAsync(settingsApi.CaptureContext(), Volatile.Read(ref _generation), cancellationToken).ConfigureAwait(false);

    /// <summary>Refresh only while the importing profile's captured authority is still current.</summary>
    public Task RefreshAsync(ApiRequestContext owner, CancellationToken cancellationToken = default)
        => RefreshAsync(owner, Volatile.Read(ref _generation), cancellationToken);

    private async Task RefreshAsync(ApiRequestContext context, long generation, CancellationToken cancellationToken,
        bool onlyIfNeeded = false)
    {
        var identity = settingsApi.CaptureIdentityContext();
        await _loadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        // Successful mutations retire older reads without retiring other writes.
        var writeEpoch = Volatile.Read(ref _writeEpoch);
        var capabilityReadSucceeded = false;
        try
        {
            if (!IsCurrent(context, generation, writeEpoch)) return;
            // Another caller may have completed the same load while this one waited.
            if (onlyIfNeeded && IsLoadedForCurrentContext()) return;
            var capability = await ReadCapabilities(identity, context, cancellationToken).ConfigureAwait(false);
            capabilityReadSucceeded = true;

            if (!IsCurrent(context, generation, writeEpoch)) return;
            if (!capability.SupportsRevision5Customization)
            {
                Reset(context, generation, writeEpoch, supported: false, unavailable: false);
                return;
            }

            while (true)
            {
                var sequence = Interlocked.Increment(ref _shortcutReadSequence);
                var response = await settingsApi.GetContractEffectiveSettingsAsync(
                    context,
                    [
                        UICustomizationSettingKeys.PrimaryMenu,
                        UICustomizationSettingKeys.Shortcuts,
                        UICustomizationSettingKeys.CardPresentation,
                    ], ct: cancellationToken).ConfigureAwait(false);
                var values = response.Settings.ToDictionary(entry => entry.Key, StringComparer.Ordinal);

                lock (_stateGate)
                {
                    if (!IsCurrent(context, generation, writeEpoch)) return;
                    // A write or a notification during initial loading needs a post-change snapshot.
                    // A newer shortcut-only read, however, already supplied one: keep its list.
                    if (sequence < _shortcutReadFloor) continue;
                    if (sequence > _publishedShortcutRead)
                    {
                        if (!values.TryGetValue(UICustomizationSettingKeys.Shortcuts, out var shortcuts) && capability.SupportsAtomicShortcuts)
                            throw new InvalidDataException("Silo did not return the shared shortcuts.");
                        Shortcuts = shortcuts == null ? new NavigationShortcutDocument() : ParseShortcuts(shortcuts.Value);
                        _publishedShortcutRead = sequence;
                    }
                    CardPresentation = values.TryGetValue(UICustomizationSettingKeys.CardPresentation, out var cards)
                        ? ParseCardPresentation(cards.Value)
                        : CardPresentation.Default;
                    CardPresentationSource = cards?.Source ?? "default";

                    PrimaryMenu = values.TryGetValue(UICustomizationSettingKeys.PrimaryMenu, out var menu)
                        ? ParsePrimaryMenu(menu.Value)
                        : null;
                    PrimaryMenuSource = menu?.Source ?? "default";

                    IsSupported = true;
                    IsUnavailable = false;
                    _atomicShortcuts = capability.SupportsAtomicShortcuts;
                    _acceptedIdentity = identity;
                    _loaded = true;
                    _loadedContext = context;
                    _loadedGeneration = generation;
                    break;
                }
            }
            Changed?.Invoke(this, EventArgs.Empty);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var missingCapability = !capabilityReadSucceeded && ex is ApiException { StatusCode: 404 or 405 };
            var retained = false;
            lock (_stateGate)
            {
                if (!IsCurrent(context, generation, writeEpoch)) return;
                if (!missingCapability && IsSupported && _acceptedIdentity == identity)
                {
                    // A transient replacement failure must not discard the
                    // accepted same-owner layout. Editing stays disabled, and
                    // EnsureLoadedAsync must still retry this request context.
                    IsUnavailable = true;
                    _loaded = false;
                    retained = true;
                }
            }
            if (retained) Changed?.Invoke(this, EventArgs.Empty);
            else Reset(context, generation, writeEpoch, supported: false, unavailable: !missingCapability);
        }
        finally
        {
            lock (_stateGate)
            {
                // A save preserves its accepted field, but retires this whole
                // batch. Other fields still need a current effective read.
                if (IsCurrent(context, generation) && writeEpoch != Volatile.Read(ref _writeEpoch))
                    _loaded = false;
            }
            _loadGate.Release();
        }
    }

    public async Task<bool> SaveCardPresentationAsync(
        CardPresentation presentation,
        CancellationToken cancellationToken = default)
    {
        var normalized = presentation.Normalize();
        var context = settingsApi.CaptureContext();
        var generation = Volatile.Read(ref _generation);
        await settingsApi.SetContractSettingValueAsync(
            context,
            UICustomizationSettingKeys.CardPresentation,
            "profile_client",
            normalized,
            ct: cancellationToken).ConfigureAwait(false);
        if (!IsCurrent(context, generation)) return false;
        lock (_stateGate)
        {
            if (!IsCurrent(context, generation)) return false;
            Interlocked.Increment(ref _writeEpoch);
            CardPresentation = normalized;
            CardPresentationSource = "profile_client";
            _loaded = true;
            _loadedContext = context;
            _loadedGeneration = generation;
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public async Task<bool> ResetCardPresentationAsync(CancellationToken cancellationToken = default)
    {
        var context = settingsApi.CaptureContext();
        var generation = Volatile.Read(ref _generation);
        await settingsApi.DeleteContractSettingValueAsync(
            context,
            UICustomizationSettingKeys.CardPresentation,
            "profile_client",
            ct: cancellationToken).ConfigureAwait(false);
        if (!IsCurrent(context, generation)) return false;
        lock (_stateGate)
        {
            if (!IsCurrent(context, generation)) return false;
            Interlocked.Increment(ref _writeEpoch);
            _loaded = false;
        }
        await RefreshAsync(context, generation, cancellationToken).ConfigureAwait(false);
        lock (_stateGate)
            return IsCurrent(context, generation) && _loaded &&
                _loadedContext == context && _loadedGeneration == generation && IsSupported && !IsUnavailable;
    }

    public async Task<bool> ClearDeviceOverrideAsync(string key, CancellationToken cancellationToken = default)
    {
        if (key is not (UICustomizationSettingKeys.CardPresentation or UICustomizationSettingKeys.PrimaryMenu))
            throw new ArgumentOutOfRangeException(nameof(key));
        var context = settingsApi.CaptureContext();
        var generation = Volatile.Read(ref _generation);
        await settingsApi.DeleteContractSettingValueAsync(
            context,
            key,
            "profile_device",
            ct: cancellationToken).ConfigureAwait(false);
        if (!IsCurrent(context, generation)) return false;
        lock (_stateGate)
        {
            if (!IsCurrent(context, generation)) return false;
            Interlocked.Increment(ref _writeEpoch);
            _loaded = false;
        }
        await RefreshAsync(context, generation, cancellationToken).ConfigureAwait(false);
        lock (_stateGate)
            return IsCurrent(context, generation) && _loaded &&
                _loadedContext == context && _loadedGeneration == generation && IsSupported && !IsUnavailable;
    }

    public async Task<bool> SavePrimaryMenuAsync(
        IEnumerable<PrimaryMenuItem> items,
        CancellationToken cancellationToken = default)
    {
        var validated = ValidatePrimaryMenu(items);
        var document = new PrimaryMenuDocument { Items = validated };
        var context = settingsApi.CaptureContext();
        var generation = Volatile.Read(ref _generation);
        await settingsApi.SetContractSettingValueAsync(
            context,
            UICustomizationSettingKeys.PrimaryMenu,
            "profile_client",
            document,
            ct: cancellationToken).ConfigureAwait(false);
        if (!IsCurrent(context, generation)) return false;
        lock (_stateGate)
        {
            if (!IsCurrent(context, generation)) return false;
            Interlocked.Increment(ref _writeEpoch);
            PrimaryMenu = document;
            PrimaryMenuSource = "profile_client";
            _loaded = true;
            _loadedContext = context;
            _loadedGeneration = generation;
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public async Task<bool> ResetPrimaryMenuAsync(CancellationToken cancellationToken = default)
    {
        var context = settingsApi.CaptureContext();
        var generation = Volatile.Read(ref _generation);
        await settingsApi.DeleteContractSettingValueAsync(
            context,
            UICustomizationSettingKeys.PrimaryMenu,
            "profile_client",
            ct: cancellationToken).ConfigureAwait(false);
        if (!IsCurrent(context, generation)) return false;
        lock (_stateGate)
        {
            if (!IsCurrent(context, generation)) return false;
            Interlocked.Increment(ref _writeEpoch);
            _loaded = false;
        }
        await RefreshAsync(context, generation, cancellationToken).ConfigureAwait(false);
        lock (_stateGate)
            return IsCurrent(context, generation) && _loaded &&
                _loadedContext == context && _loadedGeneration == generation && IsSupported && !IsUnavailable;
    }

    // ===== Sidebar pins (official sidebarPins.ts): the section and collection entries of nav.shortcuts =====

    private bool _atomicShortcuts;
    private (ApiIdentityContext Owner, Task<SettingsContractCapabilities> Read)? _capabilities;
    private readonly List<ShortcutWrite> _shortcutWrites = [];
    private (ApiIdentityContext Owner, Task Done)? _shortcutWriteTail;
    private readonly SemaphoreSlim _shortcutReadGate = new(1, 1);
    private long _shortcutReadRequests;
    // Full and pin-only reads share an ordering independent of card/menu saves.
    private long _shortcutReadSequence, _publishedShortcutRead, _shortcutReadFloor;
    private ApiIdentityContext? _reconcileAfterWrites;
    private int _importingPins;
    private (ApiIdentityContext Owner, SidebarPinImport Progress, Func<Task> Save)? _pinImport;

    private sealed class ShortcutWrite(ApiIdentityContext owner, PrimaryMenuItem item, bool present)
    {
        public ApiIdentityContext Owner { get; } = owner;
        public PrimaryMenuItem Item { get; } = item;
        public bool Present { get; } = present;
    }

    /// <summary>The pin list changed by itself: a write shown at once, its answer or rollback, or a change made elsewhere.</summary>
    public event EventHandler? ShortcutsChanged;

    /// <summary>
    /// Whether the loaded profile's pins are nav.shortcuts entries, changed one at a time (settings revision 5 and
    /// supports_atomic_shortcuts). Otherwise they stay in ui.sidebar_pins.
    /// </summary>
    public bool UsesShortcutPins
    {
        get
        {
            var identity = settingsApi.CaptureIdentityContext();
            lock (_stateGate) return IsSupported && _atomicShortcuts && _acceptedIdentity == identity;
        }
    }

    /// <summary>The shortcuts as the pins show them: the server's list with this app's unanswered writes applied.</summary>
    public IReadOnlyList<PrimaryMenuItem> PinShortcuts
    {
        get
        {
            var identity = settingsApi.CaptureIdentityContext();
            lock (_stateGate)
            {
                if (!IsSupported || !_atomicShortcuts || _acceptedIdentity != identity) return [];
                var items = Shortcuts.Items.ToList();
                foreach (var write in _shortcutWrites)
                    if (write.Owner == identity) items = SidebarShortcutPins.With(items, write.Item, write.Present);
                return items;
            }
        }
    }

    // A full load and the pin mode question share one capabilities read.
    private Task<SettingsContractCapabilities> ReadCapabilities(ApiIdentityContext identity, ApiRequestContext context,
        CancellationToken cancellationToken)
    {
        var read = settingsApi.GetContractCapabilitiesAsync(context, cancellationToken);
        lock (_stateGate) _capabilities = (identity, read);
        return read;
    }

    /// <summary>
    /// <see cref="UsesShortcutPins"/> as soon as the server's capabilities answer, without waiting for the settings
    /// values: false for an older server, null when it could not be asked.
    /// </summary>
    public async Task<bool?> ReadShortcutPinModeAsync(CancellationToken cancellationToken = default)
    {
        var identity = settingsApi.CaptureIdentityContext();
        var context = settingsApi.CaptureContext();
        Task<SettingsContractCapabilities>? read;
        lock (_stateGate)
            read = _capabilities is { } known && known.Owner == identity && !known.Read.IsFaulted && !known.Read.IsCanceled
                ? known.Read : null;
        try
        {
            var capability = await (read ?? ReadCapabilities(identity, context, cancellationToken))
                .WaitAsync(cancellationToken).ConfigureAwait(false);
            return capability.SupportsRevision5Customization && capability.SupportsAtomicShortcuts;
        }
        catch (ApiException ex) when (ex.StatusCode is 404 or 405) { return false; }
        catch (Exception) when (!cancellationToken.IsCancellationRequested) { return null; }
    }

    /// <summary>
    /// Adds or removes one shortcut. The list shows it at once, writes are sent in the order they were asked for, and
    /// a refused write is taken back out and thrown to its caller.
    /// </summary>
    public Task SetShortcutPresenceAsync(PrimaryMenuItem item, bool present, CancellationToken cancellationToken = default)
    {
        var owner = settingsApi.CaptureIdentityContext();
        var write = new ShortcutWrite(owner, item.Clone(), present);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task previous;
        lock (_stateGate)
        {
            previous = _shortcutWriteTail is { } tail && tail.Owner == owner ? tail.Done : Task.CompletedTask;
            _shortcutWriteTail = (owner, done.Task);
            _shortcutWrites.Add(write);
        }
        ShortcutsChanged?.Invoke(this, EventArgs.Empty);
        return SendShortcutWriteAsync(previous, write, done, cancellationToken);
    }

    // No ConfigureAwait(false): the change is announced on the caller's thread.
    private async Task SendShortcutWriteAsync(Task previous, ShortcutWrite write, TaskCompletionSource done,
        CancellationToken cancellationToken)
    {
        try
        {
            await previous;
            if (!settingsApi.CaptureIdentityContext().Equals(write.Owner))
                throw new OperationCanceledException("The sidebar pin action owner was retired.");
            long before;
            lock (_stateGate) before = _publishedShortcutRead;
            var stored = await settingsApi.SetNavigationShortcutAsync(write.Owner, write.Item, write.Present, cancellationToken);
            lock (_stateGate)
            {
                if (settingsApi.CaptureIdentityContext() == write.Owner)
                {
                    _shortcutReadFloor = Interlocked.Increment(ref _shortcutReadSequence);
                    if (_acceptedIdentity == write.Owner && _atomicShortcuts)
                    {
                        if (before == _publishedShortcutRead && stored.Value.ValueKind == JsonValueKind.Object)
                            Shortcuts = ParseShortcuts(stored.Value);
                        else
                        {
                            // The read may be newer than the PUT receipt. Preserve unrelated web edits
                            // and resolve the ordering with a fresh read once the queue drains.
                            Shortcuts = new() { Items = SidebarShortcutPins.With(Shortcuts.Items, write.Item, write.Present) };
                            _reconcileAfterWrites = write.Owner;
                        }
                    }
                }
            }
            await RetireImportKeysAsync(write.Owner, [write.Item]);
        }
        finally
        {
            bool reconcile;
            lock (_stateGate)
            {
                _shortcutWrites.Remove(write);
                reconcile = _reconcileAfterWrites == write.Owner && !_shortcutWrites.Any(w => w.Owner == write.Owner);
                if (reconcile) _reconcileAfterWrites = null;
            }
            done.SetResult();
            ShortcutsChanged?.Invoke(this, EventArgs.Empty);
            if (reconcile && settingsApi.CaptureIdentityContext() == write.Owner)
            {
                try { await RefreshShortcutsAsync(); }
                catch (Exception) { /* A failed catch-up does not undo an accepted write. */ }
            }
        }
    }

    /// <summary>Reads nav.shortcuts again after it changed elsewhere. A burst of requests is answered by one later read.</summary>
    public async Task RefreshShortcutsAsync(CancellationToken cancellationToken = default)
    {
        var context = settingsApi.CaptureContext();
        var identity = settingsApi.CaptureIdentityContext();
        lock (_stateGate)
        {
            if (!UsesShortcutPins)
            {
                _shortcutReadFloor = Interlocked.Increment(ref _shortcutReadSequence);
                return;
            }
        }
        var request = Interlocked.Increment(ref _shortcutReadRequests);
        await _shortcutReadGate.WaitAsync(cancellationToken);
        try
        {
            while (request == Volatile.Read(ref _shortcutReadRequests) && settingsApi.IsCurrentContext(context))
            {
                var sequence = Interlocked.Increment(ref _shortcutReadSequence);
                var response = await settingsApi.GetContractEffectiveSettingsAsync(
                    context, [UICustomizationSettingKeys.Shortcuts], ct: cancellationToken);
                var entry = response.Settings.FirstOrDefault(value => value.Key == UICustomizationSettingKeys.Shortcuts);
                lock (_stateGate)
                {
                    if (entry == null || _acceptedIdentity != identity || !UsesShortcutPins ||
                        !settingsApi.IsCurrentContext(context) || sequence < _publishedShortcutRead) return;
                    if (sequence < _shortcutReadFloor) continue;
                    _publishedShortcutRead = sequence;
                    var shortcuts = ParseShortcuts(entry.Value);
                    if (shortcuts.Items.Select(item => (item.SemanticKey, item.Label))
                        .SequenceEqual(Shortcuts.Items.Select(item => (item.SemanticKey, item.Label)))) return;
                    Shortcuts = shortcuts;
                }
                ShortcutsChanged?.Invoke(this, EventArgs.Empty);
                await RetireImportKeysAsync(identity, Shortcuts.Items);
                return;
            }
        }
        finally { _shortcutReadGate.Release(); }
    }

    // A confirmed destination (or an explicit unpin) is no longer eligible, even during the first legacy GET.
    private async Task RetireImportKeysAsync(ApiIdentityContext owner, IEnumerable<PrimaryMenuItem> items)
    {
        if (_pinImport is not { } import || import.Owner != owner) return;
        var changed = false;
        foreach (var item in items)
            changed |= import.Progress.Pending?.Remove(item.SemanticKey) ?? import.Progress.Excluded.Add(item.SemanticKey);
        if (!changed) return;
        try { await import.Save(); }
        catch (IOException) { /* Keep the acknowledged state in memory for the next checkpoint. */ }
        catch (UnauthorizedAccessException) { }
    }

    // Claim the legacy map BEFORE sending any item. A fresh desktop must not start again after the last
    // shared pin is removed. Only the claimant has the local journal needed to resume an interrupted move.
    private const string ImportBucket = "_desktop_imported_to_nav_shortcuts";

    private static string ImportProfile(ApiIdentityContext owner) => owner.BaseUrl.TrimEnd('/') + "|" + owner.ProfileId;

    private SidebarPinImport BeginPinImport(AppSettings local, Func<Task> save, ApiIdentityContext owner, string profile)
    {
        if (!local.SidebarPinImportProgress.TryGetValue(profile, out var progress) || progress == null)
        {
            progress = new SidebarPinImport();
            // Snapshot eligibility before any I/O. Never use the optimistic overlay for a durable decision.
            if (!local.SidebarPinImports.ContainsKey(profile) && SidebarShortcutPins.HasPinEntry(Shortcuts.Items))
                progress.Pending = [];
            local.SidebarPinImportProgress[profile] = progress;
        }
        _pinImport = (owner, progress, save);
        local.SidebarPinImports[profile] = false;
        return progress;
    }

    // A toggle can be the first successful load after startup failed. Record eligibility before
    // the app's own write can look like a pre-existing shared pin at the next catch-up.
    public async Task EnsureLoadedForPinToggleAsync(AppSettings local, Func<Task> save)
    {
        var context = settingsApi.CaptureContext();
        await EnsureLoadedAsync();
        if (!settingsApi.IsCurrentContext(context) || IsUnavailable || !UsesShortcutPins) return;
        var owner = settingsApi.CaptureIdentityContext();
        var profile = ImportProfile(owner);
        if (local.SidebarPinImports.GetValueOrDefault(profile)) return;
        BeginPinImport(local, save, owner, profile);
        try { await save(); }
        catch (IOException) { /* Keep eligibility in memory so the server toggle can proceed. */ }
        catch (UnauthorizedAccessException) { }
    }

    public async Task ImportLegacySidebarPinsAsync(AppSettings local, Func<Task> save, CancellationToken cancellationToken = default)
    {
        var context = settingsApi.CaptureContext();
        var owner = settingsApi.CaptureIdentityContext();
        var profile = ImportProfile(owner);
        bool Current() => !cancellationToken.IsCancellationRequested && settingsApi.IsCurrentContext(context) &&
            !IsUnavailable && UsesShortcutPins;
        if (!Current() || local.SidebarPinImports.GetValueOrDefault(profile)) return;
        if (Interlocked.Exchange(ref _importingPins, 1) != 0) return;
        try
        {
            var progress = BeginPinImport(local, save, owner, profile);
            await save();
            if (!Current()) return;

            async Task CompleteAsync()
            {
                _pinImport = null;
                local.SidebarPinImportProgress.Remove(profile);
                local.SidebarPinImports[profile] = true;
                await save();
            }

            async Task<string> ReadLegacyAsync() => (await settingsApi.GetSettingAsync(context, "sidebar_pins", cancellationToken)).Value;
            string value;
            try { value = await ReadLegacyAsync(); }
            catch (ApiException ex) when (ex.StatusCode == 404) { value = ""; }
            if (!Current()) return;
            var pins = SidebarShortcutPins.FromLegacy(value);
            if (pins.Count == 0)
            {
                await CompleteAsync();
                return;
            }

            // Older desktops round-trip empty buckets and display only numeric library keys. Preserve all
            // original members, including ones this version cannot parse. Recheck immediately before PUT;
            // the settings client exposes no atomic compare-and-set for this legacy document.
            var map = JsonNode.Parse(value)!.AsObject();
            var claim = ImportBucket + ":" + progress.Claim;
            if (!map.ContainsKey(claim))
            {
                if (map.Any(pair => pair.Key == ImportBucket || pair.Key.StartsWith(ImportBucket + ":", StringComparison.Ordinal)))
                {
                    await CompleteAsync();
                    return;
                }
                if (await ReadLegacyAsync() != value || !Current()) return;
                map[claim] = new JsonArray();
                await settingsApi.SetContractSettingValueAsync(context, "ui.sidebar_pins", "profile", map, ct: cancellationToken);
                if (!Current() || JsonNode.Parse(await ReadLegacyAsync()) is not JsonObject stored || !stored.ContainsKey(claim)) return;
                if (!Current()) return;
            }

            var pending = progress.Pending ??= pins.Where(pin => !progress.Excluded.Contains(pin.SemanticKey))
                .ToDictionary(pin => pin.SemanticKey, _ => 0, StringComparer.Ordinal);
            var available = pins.Select(pin => pin.SemanticKey).ToHashSet(StringComparer.Ordinal);
            foreach (var removed in pending.Keys.Where(key => !available.Contains(key)).ToList()) pending.Remove(removed);
            await save();
            foreach (var pin in pins)
            {
                var key = pin.SemanticKey;
                if (!pending.ContainsKey(key)) continue;
                Task previous;
                lock (_stateGate) previous = _shortcutWriteTail is { } tail && tail.Owner == owner ? tail.Done : Task.CompletedTask;
                await previous.WaitAsync(cancellationToken);
                if (!Current()) return;
                if (!pending.TryGetValue(key, out var failures)) continue;
                if (Shortcuts.Items.Any(item => item.SemanticKey == key)) pending.Remove(key);
                else
                {
                    try
                    {
                        await SetShortcutPresenceAsync(pin, true, cancellationToken);
                        // The write checkpoints successes, including explicit changes made outside this loop.
                        if (!pending.Remove(key)) continue;
                    }
                    catch (ApiException ex) when (ex.StatusCode is 400 or 422) { pending.Remove(key); }
                    catch (ApiException ex) when (ex.StatusCode == 409 && Current())
                    {
                        // One attempt per catch-up; a repeated conflict must not keep the migration alive forever.
                        if (pending.ContainsKey(key) && ++failures < 3) pending[key] = failures;
                        else pending.Remove(key);
                    }
                    catch (Exception) when (Current())
                    {
                        // A temporary outage is not a refusal of this item. Resume the saved list next pass.
                        return;
                    }
                }
                await save();
            }
            if (pending.Count == 0 && Current()) await CompleteAsync();
        }
        finally { Volatile.Write(ref _importingPins, 0); }
    }

    public static List<PrimaryMenuItem> DefaultDesktopMenu() =>
    [
        PrimaryMenuItem.Builtin("home"),
        PrimaryMenuItem.Builtin("for_you"),
        PrimaryMenuItem.Builtin("calendar"),
    ];

    /// <summary>The narrowest a grid card is drawn; the window-chosen columns decide the width above it.</summary>
    public const double MinimumGridCardWidth = 48;

    public int GetPosterColumnCount(double viewportWidth) => PosterColumnCount(CardPresentation.PosterSize, viewportWidth);

    /// <summary>Column count of a poster grid for a poster size ("compact", "standard", "large"). As the web's
    /// <c>cardGridClasses</c>, it follows the window's width (<see cref="Helpers.WebUiViewport"/>), not the
    /// grid's: an open sidebar narrows the cards, never the column count.</summary>
    public static int PosterColumnCount(string? posterSize, double viewportWidth) => posterSize switch
    {
        "compact" => viewportWidth >= 1280 ? 10 : viewportWidth >= 1024 ? 8 : viewportWidth >= 768 ? 6 : viewportWidth >= 640 ? 5 : 3,
        "large" => viewportWidth >= 1280 ? 6 : viewportWidth >= 1024 ? 5 : viewportWidth >= 768 ? 4 : viewportWidth >= 640 ? 3 : 2,
        _ => viewportWidth >= 1280 ? 8 : viewportWidth >= 1024 ? 7 : viewportWidth >= 768 ? 5 : viewportWidth >= 640 ? 4 : 3,
    };

    // Always reserve the complete series/title/episode metadata caption.
    public double CardCaptionHeight => 76;

    private void Reset(ApiRequestContext context, long generation, long writeEpoch, bool supported, bool unavailable)
    {
        lock (_stateGate)
        {
            if (!IsCurrent(context, generation, writeEpoch)) return;
            IsSupported = supported;
            IsUnavailable = unavailable;
            CardPresentation = CardPresentation.Default;
            CardPresentationSource = "default";
            PrimaryMenu = null;
            PrimaryMenuSource = "default";
            Shortcuts = new NavigationShortcutDocument();
            _atomicShortcuts = false;
            _loaded = !unavailable;
            _loadedContext = context;
            _loadedGeneration = generation;
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private static CardPresentation ParseCardPresentation(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) return CardPresentation.Default;
        try
        {
            return (JsonSerializer.Deserialize<CardPresentation>(value.GetRawText(), JsonOptions)
                    ?? CardPresentation.Default)
                .Normalize();
        }
        catch
        {
            return CardPresentation.Default;
        }
    }

    private static PrimaryMenuDocument? ParsePrimaryMenu(JsonElement value)
    {
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        try
        {
            var document = JsonSerializer.Deserialize<PrimaryMenuDocument>(value.GetRawText(), JsonOptions);
            return document is null ? null : new PrimaryMenuDocument
            {
                Items = ValidatePrimaryMenu(document.Items),
            };
        }
        catch
        {
            return null;
        }
    }

    private static NavigationShortcutDocument ParseShortcuts(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) return new NavigationShortcutDocument();
        try
        {
            var document = JsonSerializer.Deserialize<NavigationShortcutDocument>(value.GetRawText(), JsonOptions)
                ?? new NavigationShortcutDocument();
            document.Items = document.Items
                .Where(IsValidShortcut)
                .DistinctBy(item => item.SemanticKey, StringComparer.Ordinal)
                .Take(256)
                .Select(item => item.Clone())
                .ToList();
            return document;
        }
        catch
        {
            return new NavigationShortcutDocument();
        }
    }

    private static List<PrimaryMenuItem> ValidatePrimaryMenu(IEnumerable<PrimaryMenuItem> source)
    {
        var items = source
            .Where(IsValidPrimaryMenuItem)
            .DistinctBy(item => item.SemanticKey, StringComparer.Ordinal)
            .Take(64)
            .Select(item => item.Clone())
            .ToList();
        if (items.Count == 0 || items.Count(item => item.Type == "builtin" && item.Destination == "home") != 1)
            throw new InvalidOperationException("The primary menu must contain Home exactly once.");
        return items;
    }

    private static bool IsValidPrimaryMenuItem(PrimaryMenuItem item) => item.Type switch
    {
        "builtin" => item.Destination is "home" or "movies" or "series" or "music" or "audiobooks" or "for_you" or "calendar",
        _ => IsValidShortcut(item),
    };

    private static bool IsValidShortcut(PrimaryMenuItem item) => item.Type switch
    {
        "library" => item.LibraryId > 0 && HasLabel(item.Label),
        "section" => item.LibraryId > 0 && HasId(item.SectionId) && HasLabel(item.Label),
        "collection" => HasId(item.CollectionId) && HasLabel(item.Label) && (item.LibraryId is null or > 0),
        _ => false,
    };

    private static bool HasLabel(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 256;
    private static bool HasId(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 128;
}
