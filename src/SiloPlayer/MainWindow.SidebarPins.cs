using System.Text.Json;
using SiloPlayer.Core.Services;
using SiloPlayer.Views;

namespace SiloPlayer;

// Official sidebarPins.ts: where the server changes shortcuts one at a time, the pins are the section and collection
// entries of nav.shortcuts, shared with the web. Older servers keep ui.sidebar_pins (MainWindow.xaml.cs).
public sealed partial class MainWindow
{
    private void OnShortcutPinsChanged(object? sender, EventArgs e)
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => OnShortcutPinsChanged(sender, e));
            return;
        }
        if (!_windowClosed && ApplyShortcutPins()) QueueSidebarPublication();
    }

    /// <summary>Takes the pin list from the loaded shortcuts; true when it changed.</summary>
    private bool ApplyShortcutPins()
    {
        if (!CanExposeAuthenticatedNavigation || !_uiCustomizationService.UsesShortcutPins) return false;
        var pins = SidebarShortcutPins.Rows(_uiCustomizationService.PinShortcuts)
            .GroupBy(item => item.LibraryId!.Value.ToString())
            .ToDictionary(group => group.Key, group => group
                .Select(item => new SidebarPinRow { Type = item.Type, Id = SidebarShortcutPins.TargetId(item), Label = item.Label ?? "" })
                .ToList());
        static IEnumerable<(string, string, string, string)> Flat(Dictionary<string, List<SidebarPinRow>> map) =>
            map.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .SelectMany(pair => pair.Value.Select(pin => (pair.Key, pin.Type, pin.Id, pin.Label)));
        if (Flat(pins).SequenceEqual(Flat(_sidebarPins))) return false;
        _sidebarPins = pins;
        if (ContentFrame.Content is LibraryPage library) library.SyncCollectionPinStates();
        return true;
    }

    private async Task LoadShortcutPinsAsync(string shellKey, CancellationToken cancellationToken)
    {
        var context = _apiClient.CaptureContext();
        await _uiCustomizationService.EnsureLoadedAsync(cancellationToken);
        if (!_apiClient.IsCurrentContext(context) || !IsCurrentShellHydration(shellKey, cancellationToken)) return;
        // A failed values read leaves the pins to the next catch-up.
        _sidebarPinsReady = _uiCustomizationService.UsesShortcutPins && !_uiCustomizationService.IsUnavailable;
        if (!_sidebarPinsReady) return;
        ApplyShortcutPins();
        UpdateLibraryNavItems();
        await ImportSidebarPinsAsync(cancellationToken);
    }

    private async Task ImportSidebarPinsAsync(CancellationToken cancellationToken)
    {
        var identity = _apiClient.CaptureIdentityContext();
        var profile = identity.BaseUrl.TrimEnd('/') + "|" + identity.ProfileId;
        await _uiCustomizationService.ImportLegacySidebarPinsAsync(
            _settingsService.Load().SidebarPinImports.TryGetValue(profile, out var done) ? done : null,
            value =>
            {
                var settings = _settingsService.Load();
                settings.SidebarPinImports[profile] = value;
                _ = _settingsService.SaveInBackground(settings);
            },
            cancellationToken);
    }

    /// <summary>True for nav.shortcuts, false for ui.sidebar_pins. A write needs to know which.</summary>
    private async Task<bool> RequireShortcutPinModeAsync() =>
        await _uiCustomizationService.ReadShortcutPinModeAsync()
        ?? throw new InvalidOperationException("Silo could not tell where this server keeps sidebar pins.");

    private Task SetShortcutPinAsync(int libraryId, string pinType, string pinId, string label, bool present) =>
        _uiCustomizationService.SetShortcutPresenceAsync(
            SidebarShortcutPins.Shortcut(libraryId, pinType, pinId, label), present);

    // A pin made on the web or another device appears without reopening the app.
    private void NotifyShortcutPinsFromRealtime(string channel, string eventName, JsonElement data)
    {
        if (channel != "user_settings" || eventName != "user_settings.changed" || data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("key", out var key) || key.ValueKind != JsonValueKind.String ||
            key.GetString() != "nav.shortcuts" || !NotificationBelongsToSelectedProfile(data, _authService.SelectedProfileId))
            return;
        DispatcherQueue.TryEnqueue(RefreshShortcutPins);
    }

    private void RefreshShortcutPins()
    {
        if (_shellHydrationCts is not { IsCancellationRequested: false } owner) return;
        var token = owner.Token;
        _ = RunShellWorkAsync("sidebar_shortcuts", () => _uiCustomizationService.RefreshShortcutsAsync(token));
    }
}
