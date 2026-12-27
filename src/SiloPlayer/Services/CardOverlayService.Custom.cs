using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Settings;

namespace SiloPlayer.Services;

/// <summary>
/// One server-defined badge this profile shows, resolved once per load so a card only looks up its own entries. A
/// badge that is nothing but its default image keeps it as a value image: that is how a picture replaces a whole badge.
/// </summary>
internal sealed class CustomCardBadge
{
    private readonly CustomOverlayDefinition _definition;
    private readonly CustomOverlayConfig _resolved;
    private readonly OverlayItemConfig _config;
    private readonly OverlayItemConfig? _imageOnly;

    internal CustomCardBadge(CustomOverlayDefinition definition, CustomOverlayConfig resolved, OverlayPosition position)
    {
        (_definition, _resolved, Position) = (definition, resolved, position);
        _config = new OverlayItemConfig(true, position, resolved.AccentColor, ShowIcon: false) { Image = resolved.Image, ValueImages = resolved.ValueImages };
        if (resolved.Image is { } image)
            _imageOnly = _config with { Image = null, ValueImages = new Dictionary<string, string> { ["match"] = image } };
    }

    internal string Id => _definition.Id;
    internal OverlayPosition Position { get; }

    /// <summary>What the badge draws on a title that carries <paramref name="entries"/>, or null when the title does not carry it.</summary>
    internal (string Text, string Key, OverlayItemConfig Config)? Match(IReadOnlyList<CustomOverlayCardEntry> entries) =>
        CustomCardOverlays.Match(_definition, _resolved, entries) is { } match
            ? (match.Text, match.Key, match.ImageOnly && _imageOnly is { } whole ? whole : _config) : null;
}

// Badges the server defines (official #6447). A server without them is never asked for the setting and never written to.
public partial class CardOverlayService
{
    public bool SupportsCustomOverlays { get; private set; }
    /// <summary>The server's badge definitions, in its order.</summary>
    public IReadOnlyList<CustomOverlayDefinition> CustomOverlays { get; private set; } = [];
    public CustomOverlayPreferences CustomPreferences { get; private set; } = CustomOverlayPreferences.Empty;
    /// <summary>False while the stored value is unknown: saving then would replace choices this app never saw.</summary>
    public bool CustomPreferencesAvailable { get; private set; }
    internal bool CanEditCustomOverlays { get; private set; }
    private bool _customWriteUncertain;
    public bool HasCustomOverride { get; private set; }
    /// <summary>The server-defined badges this profile shows, in drawing order.</summary>
    internal IReadOnlyList<CustomCardBadge> CustomBadges { get; private set; } = [];

    private void ApplyCustom(bool supported, IReadOnlyList<CustomOverlayDefinition>? definitions, ContractEffectiveSettingEntry? stored,
        bool reload = false, bool configRead = false)
    {
        SupportsCustomOverlays = supported;
        // On a same-owner reload each read can independently refresh what cards show.
        var keepOnFailure = reload && supported;
        if (!keepOnFailure || configRead) CustomOverlays = CustomCardOverlays.Usable(definitions);
        var value = stored?.Value ?? default;
        var preferencesRead = supported && (value.ValueKind == JsonValueKind.Null ||
            value.ValueKind == JsonValueKind.Object && (!value.TryGetProperty("version", out var version) ||
                version.ValueKind == JsonValueKind.Number && version.TryGetDecimal(out var number) && number == 1));
        if (!keepOnFailure || preferencesRead)
        {
            CustomPreferencesAvailable = preferencesRead;
            CustomPreferences = preferencesRead ? CustomOverlayPreferences.Parse(value) : CustomOverlayPreferences.Empty;
            _customWriteUncertain = false;
            HasCustomOverride = stored is not null && (stored.Source == "profile" || stored.Scope == "profile");
        }
        // Never prune or replace choices using a fallback or an incomplete definition list.
        CanEditCustomOverlays = configRead && preferencesRead && definitions?.Count == CustomOverlays.Count;
        ResolveCustomBadges();
    }

    private void ResolveCustomBadges() => CustomBadges = CustomOverlays.Count == 0 ? []
        : CustomCardOverlays.Shown(CustomOverlays, CustomPreferences, Images.Select(image => image.Ref).ToHashSet(StringComparer.Ordinal))
            .Select(badge => new CustomCardBadge(badge.Definition, badge.Config, DisplayPosition(ParsePosition(badge.Config.Position) ?? OverlayPosition.TopLeft))).ToArray();

    /// <summary>The badge's settings as the settings page edits them: the colour is the profile's own, null while it follows the server.</summary>
    internal static OverlayItemConfig EditableCustomConfig(CustomOverlayDefinition definition, CustomOverlayPreferences preferences)
    {
        var change = preferences.Items.GetValueOrDefault(definition.Id);
        var config = CustomCardOverlays.Resolve(definition, change);
        return new(config.Enabled, ParsePosition(config.Position) ?? OverlayPosition.TopLeft, change?.AccentColor?.Value, ShowIcon: false)
            { Image = config.Image, ValueImages = config.ValueImages };
    }

    internal static CustomOverlayPreferences EditCustomConfig(CustomOverlayDefinition definition, CustomOverlayPreferences preferences, OverlayItemConfig after)
    {
        static CustomOverlayConfig Plain(OverlayItemConfig config) => new(config.Enabled, FormatPosition(config.Position), config.AccentColor, config.Image, config.ValueImages);
        return preferences.With(definition.Id, CustomCardOverlays.Edit(definition, preferences.Items.GetValueOrDefault(definition.Id),
            Plain(EditableCustomConfig(definition, preferences)), Plain(after)));
    }

    public async Task SaveCustomAsync(CustomOverlayPreferences preferences, CancellationToken ct = default)
    {
        var owner = _settingsApi.CaptureOverlayImageOwner();
        var reset = Volatile.Read(ref _resetGeneration);
        await EnsureLoadedAsync(ct);
        await _initLock.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            var generation = Volatile.Read(ref _loadGeneration);
            var context = _settingsApi.CaptureContext();
            var definitions = CustomOverlays;
            if (reset != Volatile.Read(ref _resetGeneration) || !_initialized || _imageIdentity != owner || !_settingsApi.IsCurrentOverlayImageOwner(owner))
                throw new OperationCanceledException("Card overlay preferences changed. Reload before saving.", ct);
            if (!CanEditCustomOverlays)
                throw new InvalidOperationException("Your custom badge choices could not be loaded. Reload card overlay settings before saving.");
            var next = preferences.Prune(definitions.Select(definition => definition.Id).ToHashSet(StringComparer.Ordinal));
            var json = next.ToJson().ToJsonString();
            if (!_customWriteUncertain && HasCustomOverride && json == CustomPreferences.ToJson().ToJsonString()) return;
            if (generation != Volatile.Read(ref _loadGeneration))
                throw new OperationCanceledException("Card overlay preferences changed. Reload before saving.", ct);
            // A cancelled or lost response doesn't tell us whether the server applied the PUT.
            _customWriteUncertain = true;
            await _settingsApi.SetContractSettingValueAsync(context, CustomCardOverlays.SettingKey, "profile",
                JsonSerializer.Deserialize<JsonElement>(json), ct: ct);
            // A reload or another profile has taken over; what it reads is newer than this.
            if (generation != Volatile.Read(ref _loadGeneration) || !_settingsApi.IsCurrentOverlayImageOwner(owner)) return;
            CustomPreferences = next;
            _customWriteUncertain = false;
            HasCustomOverride = true;
            ResolveCustomBadges();
        }
        finally { _initLock.Release(); }
        Changed?.Invoke();
    }

    private (IReadOnlyList<OverlayLibraryImage> Library, Dictionary<string, double> Aspects)? _imageAspects;

    /// <summary>Width over height of a library image, so its place on a card is known before the image is read.</summary>
    internal double? ImageAspect(string? reference)
    {
        if (reference is null) return null;
        var library = Images;
        if (_imageAspects is not { } known || !ReferenceEquals(known.Library, library))
        {
            var aspects = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var image in library)
                if (image is { Width: > 0, Height: > 0 }) aspects[image.Ref] = (double)image.Width / image.Height;
            _imageAspects = known = (library, aspects);
        }
        return known.Aspects.TryGetValue(reference, out var aspect) ? aspect : null;
    }
}
