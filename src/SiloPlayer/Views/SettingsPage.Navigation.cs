namespace SiloPlayer.Views;

// WebUI lib/userSettingsNav.ts at 67a8785c8b271515448c850ee64d6d7381841b92.
// The overview and the shell use the same icons and translated search vocabulary.
public sealed partial class SettingsPage
{
    internal static string SectionIcon(string tag) => tag switch
    {
        "Playback" => "play",
        "Subtitles" => "subtitles",
        "Devices" => "monitor-smartphone",
        "Interface" => "panel-top",
        "TitlePages" => "clapperboard",
        "Accessibility" => "eye",
        "HomeScreen" => "layout-dashboard",
        "Libraries" => "library",
        "Personalize" => "sparkles",
        "Requests" => "bookmark",
        "ConnectApps" => "plug",
        "ApiKeys" => "key-round",
        "WatchProviders" => "cloud",
        "WebhookSync" => "server",
        "HistoryImport" => "clock",
        "NotificationsSettings" => "bell",
        "YourData" => "arrow-down-up",
        "Profiles" => "users",
        "Account" => "key-round",
        "Sessions" => "shield-check",
        _ => "settings"
    };

    // Browser-only playback controls are absent on Desktop.
    private string[] SearchLabels(string tag) => tag switch
    {
        "Playback" =>
        [
            "web.settings.playback.title", "web.settings.nav.playback.description",
            "settingsManifest.playback.preferred_quality.label", "settingsManifest.playback.max_bitrate_kbps.label",
            "settingsManifest.playback.buffering_quality_mode.label", "web.settings.playbackConnection.speed",
            "settingsManifest.playback.intro_skip_mode.label", "settingsManifest.playback.show_marker_confidence.label",
            "settingsManifest.playback.show_marker_source.label", "settingsManifest.playback.auto_skip_recap.label",
            "settingsManifest.playback.auto_skip_credits.label", "settings.nextUp.title",
            "settingsManifest.playback.auto_play_next.label", "settingsManifest.player.passout_threshold.label",
            "web.settings.playback.seek.title", "web.settings.playback.seek.rewindInterval",
            "web.settings.playback.seek.forwardInterval", "web.settings.playback.legacy.title",
        ],
        "Subtitles" =>
        [
            "web.settings.subtitleAppearance.title", "web.settings.nav.subtitleAppearance.description",
            "web.settings.subtitleAppearance.language.spokenLabel", "web.settings.metadataLanguage.label",
            "web.settings.metadataLanguage.addException", "web.settings.subtitleAppearance.subtitles.languageLabel",
            "settingsManifest.playback.subtitle_fallback_language.label", "web.settings.subtitleAppearance.subtitles.behaviorLabel",
            "settingsManifest.playback.show_forced_subtitles.label", "web.settings.subtitleAppearance.preview.title",
            "web.settings.subtitleAppearance.preview.save", "web.settings.subtitleAppearance.preview.discard",
            "web.settings.subtitleAppearance.brightness.sdrLabel", "web.settings.subtitleAppearance.brightness.hdrLabel",
            "web.settings.subtitleAppearance.brightness.dolbyVisionLabel", "web.settings.subtitleAppearance.text.fontSize",
            "web.settings.subtitleAppearance.text.fontFamily", "web.settings.subtitleAppearance.text.fontColor",
            "web.settings.subtitleAppearance.text.opacity", "web.settings.subtitleAppearance.text.outline",
            "web.settings.subtitleAppearance.text.outlineColor", "web.settings.subtitleAppearance.background.style",
            "web.settings.subtitleAppearance.background.opacity", "web.settings.subtitleAppearance.background.color",
            "web.settings.subtitleAppearance.background.position", "web.settings.subtitleAppearance.timing.offset",
        ],
        "Devices" =>
        [
            "web.settings.device.title", "web.settings.nav.devices.description",
            "web.settings.profileLaunch.label", "web.settings.profileLaunch.remember",
            "web.settings.profileLaunch.ask", "web.settings.device.useProfileSettings",
            "web.settings.device.forget", "settingsManifest.playback.max_bitrate_kbps.label",
            "settingsManifest.player.hdr_enabled.label", "settingsManifest.player.dolby_vision_enabled.label",
            "settingsManifest.player.dv_profile7_hdr10_fallback.label", "settingsManifest.player.match_frame_rate.label",
            "settingsManifest.playback.preferred_quality.label", "settingsManifest.player.video_gravity.label",
            "settingsManifest.player.orientation_mode.label", "settingsManifest.playback.audio_language.label",
            "settingsManifest.ui.theme_music_enabled.label", "settingsManifest.player.audio_sync_ms.label",
            "settingsManifest.player.playback_speed.label", "settingsManifest.playback.subtitle_appearance.label",
            "settingsManifest.playback.subtitle_brightness.label", "settingsManifest.playback.subtitle_fallback_language.label",
            "settingsManifest.playback.subtitle_language.label", "settingsManifest.player.subtitle_sync_ms.label",
            "settingsManifest.playback.auto_play_next.label", "settingsManifest.playback.intro_skip_mode.label",
            "settingsManifest.player.sleep_timer_default_minutes.label", "settingsManifest.ui.title_art.label",
        ],
        "Interface" =>
        [
            "web.settings.interface.title", "web.settings.nav.interface.description",
            "web.settings.interface.preview.title", "web.settings.interface.postersTitle",
            "web.settings.interface.posterSize", "web.settings.cardOverlay.shortcutsTitle",
            "web.settings.cardOverlay.badgesTitle", "web.settings.cardOverlay.showBadges",
            "settingsManifest.ui.card_unstarted_episode_counts.label", "web.settings.cardOverlay.style",
            "web.settings.overlays.category.tech.title", "web.settings.overlays.category.ratings.title",
            "web.settings.overlays.category.metadata.title", "web.settings.overlays.category.ribbons.title",
            "web.settings.cardOverlay.adjust", "web.settings.nav.setting.corner",
            "web.settings.cardOverlay.color", "web.settings.cardOverlay.showIcon",
            "web.settings.interface.menuTitle", "web.settings.interface.addLink",
            "web.settings.resetButton.label",
        ],
        "TitlePages" =>
        [
            "web.settings.titlePages.title", "web.settings.nav.titlePages.description",
            "settingsManifest.ui.title_art.label", "web.settings.titleArt.allDevices",
            "settingsManifest.ui.theme_music_enabled.label", "settingsManifest.ui.theme_music_loop.label",
            "settingsManifest.catalog.hide_unwatched_episode_images.label", "settingsManifest.catalog.hide_unwatched_episode_overviews.label",
            "settingsManifest.catalog.show_advisory_age.label",
        ],
        "Accessibility" =>
        [
            "web.settings.accessibility.title", "web.settings.nav.accessibility.description",
            "web.settings.accessibility.appLanguage", "web.settings.accessibility.textSize",
            "web.settings.accessibility.textWeight", "web.settings.accessibility.contrast",
            "web.settings.accessibility.contrastHigh", "web.settings.accessibility.previewTitle",
            "web.settings.accessibility.dateTimeTitle", "web.settings.accessibility.dateFormat",
            "web.settings.accessibility.timeFormat",
        ],
        "HomeScreen" =>
        [
            "web.settings.homeScreen.title", "web.settings.nav.homeScreen.description",
            "web.settings.nav.setting.homeRows", "web.home.addRow.addRow",
            "web.settings.nav.setting.continueWatching", "web.settings.nav.setting.nextUp",
            "web.settings.nav.setting.recentlyAdded", "web.home.preferences.nextUpLabel",
            "web.home.preferences.newReleasesFirstLabel", "web.settings.homeScreen.export",
            "web.settings.homeScreen.import", "web.settings.nav.setting.resetHome",
            "web.home.preferences.hideWatchedLabel",
        ],
        "Libraries" =>
        [
            "web.settings.library.title", "web.settings.nav.libraries.description",
            "web.settings.library.rememberPages.label", "web.settings.nav.setting.libraryVisibility",
            "web.settings.library.visibleInNavigation", "web.settings.library.showAll",
            "web.settings.library.hideAll", "settingsManifest.ui.library_order.label",
            "web.settings.library.spokenLanguage", "web.settings.library.subtitleLanguage",
            "settingsManifest.playback.subtitle_fallback_language.label", "web.settings.library.subtitleBehavior",
            "web.settings.library.forcedSubtitles", "web.settings.nav.setting.playbackPreferences",
        ],
        "Personalize" =>
        [
            "web.settings.personalize.title", "web.settings.nav.personalize.description",
            "web.settings.personalize.refineTitle", "web.settings.nav.setting.tasteProfile",
            "web.settings.nav.setting.recommendations", "web.settings.notInterestedList.title",
            "web.settings.personalize.tourTitle",
        ],
        "Requests" =>
        [
            "web.settings.requests.title", "web.settings.nav.requests.description",
            "settingsManifest.requests.watchlist_auto_request.label",
        ],
        "ConnectApps" =>
        [
            "web.settings.connectApps.title", "web.settings.nav.connectApps.description",
            "web.settings.connectApps.appType.silo", "web.settings.connectApps.appType.jellyfin",
            "web.settings.connectApps.field.server", "web.settings.connectApps.field.username",
            "web.settings.connectApps.field.password", "web.settings.connectApps.profilePicker.title",
            "web.settings.connectApps.troubleshooting.title", "web.settings.connectApps.glance.title",
        ],
        "ApiKeys" when _apiKeysCanCreate =>
        [
            "web.settings.apiKeys.title", "web.settings.nav.apiKeys.description", "web.settings.apiKeys.createKey"
        ],
        "ApiKeys" =>
        [
            "web.settings.apiKeys.title", "web.settings.nav.apiKeys.description",
        ],
        "WatchProviders" =>
        [
            "web.settings.watchProviders.title", "web.settings.nav.watchProviders.description",
            "web.settings.watchProviders.stats.lastImported", "web.settings.watchProviders.stats.lastExported",
            "web.settings.watchProviders.stats.watched", "web.settings.watchProviders.stats.progress",
            "web.settings.watchProviders.stats.favorites", "web.settings.watchProviders.stats.watchlist",
            "web.settings.watchProviders.stats.ratings", "web.settings.watchProviders.stats.exported",
            "web.settings.watchProviders.toggle.importWatched.label", "web.settings.watchProviders.toggle.importProgress.label",
            "web.settings.watchProviders.toggle.exportWatched.label", "web.settings.nav.setting.sendUnwatched",
            "web.settings.watchProviders.toggle.favorites.label", "web.settings.watchProviders.toggle.favoriteRemovals.label",
            "web.settings.watchProviders.toggle.watchlist.label", "web.settings.watchProviders.toggle.watchlistOrder.label",
            "web.settings.watchProviders.toggle.importRatings.label", "web.settings.watchProviders.toggle.exportRatings.label",
            "web.settings.watchProviders.toggle.syncDropped.label", "web.settings.watchProviders.toggle.scrobble.label",
        ],
        "WebhookSync" =>
        [
            "web.settings.webhooks.title", "web.settings.nav.webhookSync.description",
            "web.settings.webhooks.add.title", "web.settings.webhooks.defaultProfile",
            "web.settings.webhooks.servers.title", "web.settings.webhooks.mapping.title",
            "web.settings.webhooks.deliveries.title", "web.settings.webhooks.detail.webhookUrl",
        ],
        "HistoryImport" =>
        [
            "web.settings.historyImport.title", "web.settings.nav.historyImport.description",
            "web.settings.historyImport.newImport.title", "web.settings.historyImport.importIntoProfile",
            "web.settings.historyImport.startImport", "web.settings.historyImport.latestImport.title",
            "web.settings.historyImport.history.title", "web.settings.historyImport.metric.fetched",
            "web.settings.historyImport.metric.matched", "web.settings.historyImport.metric.unmatched",
            "web.settings.historyImport.metric.skipped",
        ],
        "NotificationsSettings" =>
        [
            "web.settings.notifications.title", "web.settings.notifications.subtitle",
            "web.settings.notifications.episodes.title", "web.settings.notifications.reason.nextUp",
            "web.settings.notifications.push.title", "web.settings.notifications.email.title",
            "web.settings.notifications.email.deliverTo", "web.settings.notifications.frequency.label",
            "web.settings.nav.setting.digest", "web.settings.notifications.discord.title",
            "web.settings.notifications.webhooks.title", "web.settings.webhooks.detail.webhookUrl",
        ],
        "YourData" =>
        [
            "web.settings.yourData.title", "web.settings.yourData.subtitle",
            "web.settings.yourData.export.title", "web.settings.yourData.import.title",
            "web.settings.yourData.import.chooseFile",
        ],
        "Profiles" =>
        [
            "web.settings.profiles.title", "web.settings.nav.profiles.description",
            "web.settings.profiles.newProfile", "web.settings.nav.setting.profileName",
            "web.profiles.pin.label", "web.profiles.editor.kids",
            "web.profiles.editor.maxContentRating", "web.profiles.editor.maxAdvisoryAge",
            "web.profiles.editor.maxPlaybackQuality", "web.profiles.editor.restrictLibraries",
            "web.profiles.streams.heading", "web.settings.profiles.deleteTitle",
            "web.settings.nav.setting.primaryProfile",
        ],
        "Account" =>
        [
            "web.settings.account.title", "web.settings.nav.account.description",
            "web.settings.account.password.current", "web.settings.account.password.new",
            "web.settings.account.password.confirm", "web.settings.account.password.signOutOthers",
            "web.settings.account.password.change", "web.settings.accountSignIn.title",
            "web.settings.accountSignIn.connect", "web.settings.accountSignIn.disconnect",
        ],
        "Sessions" =>
        [
            "web.settings.nav.sessions.label", "web.settings.nav.sessions.description",
            "web.settings.sessions.current.title", "web.settings.sessions.others.title",
            "web.settings.appKeys.title",
        ],
        _ => []
    };
}
