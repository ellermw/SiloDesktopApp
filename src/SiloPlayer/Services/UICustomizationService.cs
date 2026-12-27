using System.Text.Json;
using SiloPlayer.Core.Api;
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

            var response = await settingsApi.GetContractEffectiveSettingsAsync(
                    context,
                    [
                        UICustomizationSettingKeys.PrimaryMenu,
                        UICustomizationSettingKeys.Shortcuts,
                        UICustomizationSettingKeys.CardPresentation,
                    ],
                    ct: cancellationToken)
                .ConfigureAwait(false);
            if (!IsCurrent(context, generation, writeEpoch)) return;
            var values = response.Settings.ToDictionary(entry => entry.Key, StringComparer.Ordinal);

            lock (_stateGate)
            {
                if (!IsCurrent(context, generation, writeEpoch)) return;
                CardPresentation = values.TryGetValue(UICustomizationSettingKeys.CardPresentation, out var cards)
                    ? ParseCardPresentation(cards.Value)
                    : CardPresentation.Default;
                CardPresentationSource = cards?.Source ?? "default";

                PrimaryMenu = values.TryGetValue(UICustomizationSettingKeys.PrimaryMenu, out var menu)
                    ? ParsePrimaryMenu(menu.Value)
                    : null;
                PrimaryMenuSource = menu?.Source ?? "default";

                Shortcuts = values.TryGetValue(UICustomizationSettingKeys.Shortcuts, out var shortcuts)
                    ? ParseShortcuts(shortcuts.Value)
                    : new NavigationShortcutDocument();

                IsSupported = true;
                IsUnavailable = false;
                _atomicShortcuts = capability.SupportsAtomicShortcuts;
                _acceptedIdentity = identity;
                _loaded = true;
                _loadedContext = context;
                _loadedGeneration = generation;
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
    private int _importingPins;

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
            var stored = await settingsApi.SetNavigationShortcutAsync(write.Owner, write.Item, write.Present, cancellationToken);
            lock (_stateGate)
            {
                if (_acceptedIdentity == write.Owner && stored.Value.ValueKind == JsonValueKind.Object)
                {
                    Shortcuts = ParseShortcuts(stored.Value);
                    // A read that started before this answer must not put the old list back.
                    Interlocked.Increment(ref _writeEpoch);
                }
            }
        }
        finally
        {
            lock (_stateGate) _shortcutWrites.Remove(write);
            done.SetResult();
            ShortcutsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Reads nav.shortcuts again after it changed elsewhere. A burst of requests is answered by one later read.</summary>
    public async Task RefreshShortcutsAsync(CancellationToken cancellationToken = default)
    {
        var request = Interlocked.Increment(ref _shortcutReadRequests);
        await _shortcutReadGate.WaitAsync(cancellationToken);
        try
        {
            if (request != Volatile.Read(ref _shortcutReadRequests) || !UsesShortcutPins) return;
            var context = settingsApi.CaptureContext();
            var identity = settingsApi.CaptureIdentityContext();
            var writeEpoch = Volatile.Read(ref _writeEpoch);
            var response = await settingsApi.GetContractEffectiveSettingsAsync(
                context, [UICustomizationSettingKeys.Shortcuts], ct: cancellationToken);
            var entry = response.Settings.FirstOrDefault(value => value.Key == UICustomizationSettingKeys.Shortcuts);
            lock (_stateGate)
            {
                if (entry == null || writeEpoch != Volatile.Read(ref _writeEpoch) || _acceptedIdentity != identity ||
                    !settingsApi.IsCurrentContext(context)) return;
                var shortcuts = ParseShortcuts(entry.Value);
                if (shortcuts.Items.Select(item => (item.SemanticKey, item.Label))
                    .SequenceEqual(Shortcuts.Items.Select(item => (item.SemanticKey, item.Label)))) return;
                Shortcuts = shortcuts;
            }
            ShortcutsChanged?.Invoke(this, EventArgs.Empty);
        }
        finally { _shortcutReadGate.Release(); }
    }

    /// <summary>
    /// Moves the pins this app saved to the retired ui.sidebar_pins into nav.shortcuts, once for a profile and only
    /// while nav.shortcuts holds no section or collection, so pins removed on the web do not come back.
    /// <paramref name="state"/> is null before the first look, false while an import is unfinished and true when done;
    /// <paramref name="record"/> keeps the new state. The old value is left as it is.
    /// </summary>
    public async Task ImportLegacySidebarPinsAsync(bool? state, Action<bool> record, CancellationToken cancellationToken = default)
    {
        if (state == true || IsUnavailable || !UsesShortcutPins) return;
        if (Interlocked.Exchange(ref _importingPins, 1) != 0) return;
        try
        {
            var context = settingsApi.CaptureContext();
            if (state == null && SidebarShortcutPins.HasPinEntry(PinShortcuts))
            {
                record(true);
                return;
            }
            string value;
            try { value = (await settingsApi.GetSettingAsync(context, "sidebar_pins", cancellationToken)).Value; }
            catch (ApiException ex) when (ex.StatusCode == 404) { value = ""; }
            if (!settingsApi.IsCurrentContext(context) || !UsesShortcutPins) return;
            var present = PinShortcuts.Select(item => item.SemanticKey).ToHashSet(StringComparer.Ordinal);
            var pins = SidebarShortcutPins.FromLegacy(value).Where(pin => !present.Contains(pin.SemanticKey)).ToList();
            if (pins.Count == 0)
            {
                record(true);
                return;
            }
            record(false);
            var complete = true;
            foreach (var write in pins.Select(pin => SetShortcutPresenceAsync(pin, true, cancellationToken)).ToList())
            {
                try { await write; }
                // A row the server refuses is refused again next time.
                catch (ApiException ex) when (ex.StatusCode is 400 or 422) { }
                catch (Exception) { complete = false; }
            }
            if (complete) record(true);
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
