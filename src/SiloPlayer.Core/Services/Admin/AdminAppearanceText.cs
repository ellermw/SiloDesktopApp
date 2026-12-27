using SiloPlayer.Core.Localization;

namespace SiloPlayer.Core.Services.Admin;

public static class AdminAppearanceText
{
    private static readonly IReadOnlyDictionary<string, string> English = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["web.admin.common.brandingAssetField.previewAlt"] = "{label} preview",
        ["web.admin.common.brandingAssetField.remove"] = "Remove {label}",
        ["web.admin.common.brandingAssetField.replace"] = "Replace",
        ["web.admin.common.brandingAssetField.upload"] = "Upload",
        ["web.admin.common.brandingAssets.defaultCaption"] = "Default",
        ["web.admin.common.brandingAssets.faviconGuidance"] = "Square PNG, ICO, or SVG up to {size}. Stored exactly as uploaded — never resized or re-encoded.",
        ["web.admin.common.brandingAssets.loginBackgroundGuidance"] = "Wide photo, {px}px or wider. Stored as WebP capped at {px}px wide and shown cover-cropped, so keep the subject centered. PNG, JPEG, or WebP up to {size}.",
        ["web.admin.common.brandingAssets.markGuidance"] = "Square artwork, {px}×{px} or larger. Anything else is center-cropped to a square, then stored as WebP at exactly {px}×{px} — smaller art is upscaled. PNG, JPEG, or WebP up to {size}.",
        ["web.admin.common.brandingAssets.themeGradientCaption"] = "Theme gradient",
        ["web.admin.common.brandingAssets.wordmarkGuidance"] = "Wide artwork, {px}px or wider. Stored as WebP capped at {px}px wide; narrower images are not enlarged. PNG, JPEG, or WebP up to {size}.",
        ["web.admin.settings.appearance.badgeImages.group"] = "Badge images",
        ["web.admin.settings.appearance.colors.accent.custom"] = "Custom",
        ["web.admin.settings.appearance.colors.accent.customLabel"] = "Custom accent color",
        ["web.admin.settings.appearance.colors.accent.description"] = "Recolors buttons, focus outlines, and the sidebar.",
        ["web.admin.settings.appearance.colors.accent.label"] = "Accent color",
        ["web.admin.settings.appearance.colors.accent.themeDefault"] = "Theme default",
        ["web.admin.settings.appearance.colors.accent.useDefault"] = "Use theme default accent",
        ["web.admin.settings.appearance.colors.accent.usePreset"] = "Use accent {hex}",
        ["web.admin.settings.appearance.colors.group"] = "Colors",
        ["web.admin.settings.appearance.loading"] = "Loading...",
        ["web.admin.settings.appearance.logos.favicon.description"] = "Shown in the browser tab.",
        ["web.admin.settings.appearance.logos.favicon.label"] = "Favicon",
        ["web.admin.settings.appearance.logos.group"] = "Logos and icons",
        ["web.admin.settings.appearance.logos.loginBackground.description"] = "Shown on the sign-in and sign-up pages.",
        ["web.admin.settings.appearance.logos.loginBackground.label"] = "Sign-in background",
        ["web.admin.settings.appearance.logos.mark.description"] = "Shown in the collapsed sidebar and the installed app.",
        ["web.admin.settings.appearance.logos.mark.label"] = "Logo (icon)",
        ["web.admin.settings.appearance.logos.restartForUploads"] = "Restart the server to finish enabling image uploads.",
        ["web.admin.settings.appearance.logos.storageNeeded"] = "Set up local disk or S3 in Storage settings to upload images.",
        ["web.admin.settings.appearance.logos.wordmark.description"] = "Shown in the expanded sidebar.",
        ["web.admin.settings.appearance.logos.wordmark.label"] = "Logo (wordmark)",
        ["web.admin.settings.appearance.overlays.enabled.description"] = "Default for all profiles. Profiles that set their own preference keep it.",
        ["web.admin.settings.appearance.overlays.enabled.label"] = "Show badges on poster art",
        ["web.admin.settings.appearance.overlays.group"] = "Poster badges",
        ["web.admin.settings.appearance.overlays.images"] = "{label} images",
        ["web.admin.settings.appearance.overlays.position"] = "{label} position",
        ["web.admin.settings.appearance.overlays.preview"] = "Preview",
        ["web.admin.settings.appearance.overlays.restoreDefaults"] = "Restore defaults",
        ["web.admin.settings.appearance.overlays.show"] = "Show {label}",
        ["web.admin.settings.appearance.overlays.style.description"] = "Default for profiles that haven’t chosen their own.",
        ["web.admin.settings.appearance.overlays.style.label"] = "Badge style",
        ["web.admin.settings.appearance.restoreDialog.confirm"] = "Restore",
        ["web.admin.settings.appearance.restoreDialog.description"] = "Resets server-wide badge defaults to Silo’s built-in settings. Your main badge toggle stays unchanged, and nothing applies until you save.",
        ["web.admin.settings.appearance.restoreDialog.title"] = "Restore badge defaults",
        ["web.admin.settings.appearance.title"] = "Appearance",
        ["web.admin.settings.appearance.titlePages.group"] = "Title pages",
        ["web.admin.settings.appearance.titlePages.titleArt.description"] = "Default for all profiles. Individual profiles can still change it.",
        ["settingsManifest.ui.title_art.label"] = "Show title art",
        ["web.admin.settings.hooks.branding.removeFailed"] = "Failed to remove image",
        ["web.admin.settings.hooks.branding.uploadFailed"] = "Failed to upload image",
        ["web.settings.overlays.library.tooLarge"] = "Pick an image of 4 MB or less.",
        ["web.common.format.size.mb"] = "{size} MB",
        // Custom overlays (official #6447 at cd3a4e46d).
        ["web.admin.settings.appearance.customOverlays.deleteConfirm.confirm"] = "Delete",
        ["web.admin.settings.appearance.customOverlays.deleteConfirm.description"] = "This removes the custom overlay and its badge assignments from all cards. Uploaded images stay in the image library.",
        ["web.admin.settings.appearance.customOverlays.deleteConfirm.title"] = "Delete “{name}”?",
        ["web.admin.settings.appearance.customOverlays.deleteLabel"] = "Delete {name}",
        ["web.admin.settings.appearance.customOverlays.description"] = "Manage custom poster badges defined through the v2 API with an <code>admin:overlays</code> API key, backed by explicit title lists or collections and often kept in sync by external tools such as Kometa.",
        ["web.admin.settings.appearance.customOverlays.empty"] = "No custom overlays yet. Define them over the v2 API or connect a third-party overlay tool with an admin:overlays API key.",
        ["web.admin.settings.appearance.customOverlays.error.deleteFailed"] = "Failed to delete custom overlay.",
        ["web.admin.settings.appearance.customOverlays.error.updateFailed"] = "Failed to update custom overlay.",
        ["web.admin.settings.appearance.customOverlays.group"] = "Custom overlays",
        ["web.admin.settings.appearance.customOverlays.loading"] = "Loading custom overlays…",
        ["web.admin.settings.appearance.customOverlays.source.apiItems"] = "API · Explicit items",
        ["web.admin.settings.appearance.customOverlays.source.apiManaged"] = "API · {tool}",
        ["web.admin.settings.appearance.customOverlays.source.collection"] = "Collection",
        ["web.admin.settings.appearance.customOverlays.statusError.collectionDeleted"] = "Backing collection was deleted.",
        ["web.admin.settings.appearance.customOverlays.titleCount"] = "{count, plural, one {{count_text} title} other {{count_text} titles}}",
        ["web.common.ui.loadError.generic"] = "Something went wrong while loading it. Try again in a moment.",
    };

    public static string T(string key, params (string Name, object? Value)[] values)
    {
        var arguments = values.ToDictionary(value => value.Name, value => value.Value, StringComparer.Ordinal);
        return English.TryGetValue(key, out var pattern) ? AdminText.Format(pattern, arguments)
            : AppStrings.Get(key, arguments, fallback: AdminText.Pattern(key));
    }
}
